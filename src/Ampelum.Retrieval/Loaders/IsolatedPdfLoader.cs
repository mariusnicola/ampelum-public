using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace SignalGrid.Ampelum.Retrieval.Loaders;

/// <summary>The limits and the worker program of <see cref="IsolatedPdfLoader"/>.</summary>
[Experimental("AMPELUM_V09_PREVIEW")]
public sealed record IsolatedPdfOptions
{
    /// <summary>Heap limit of the child process in bytes. Default 256 MB.</summary>
    public long MaxHeapBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Longest time one read may take before the child is ended. Default 20 s.</summary>
    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The output is cut at this many characters; null = no cut.</summary>
    public int? MaxCharacters { get; init; }

    /// <summary>Path of the assembly started as the worker. Default: the entry assembly of the host.</summary>
    public string WorkerAssembly { get; init; } = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "";

    /// <summary>The argument that makes the host's <c>Program</c> call <see cref="IsolatedPdfLoader.RunWorkerAsync"/>. Default <c>read-pdf</c>.</summary>
    public string WorkerCommand { get; init; } = "read-pdf";
}

/// <summary>Loads a PDF stream like <see cref="PdfLoader"/>, but reads it in a child process that has a heap limit and a time limit.</summary>
[Experimental("AMPELUM_V09_PREVIEW")]
public sealed class IsolatedPdfLoader : IDocumentLoader
{
    private readonly IsolatedPdfOptions _options;

    /// <summary>Creates the loader with the given options, or the defaults.</summary>
    public IsolatedPdfLoader(IsolatedPdfOptions? options = null) => _options = options ?? new IsolatedPdfOptions();

    private const int Mb = 1024 * 1024;
    private const int Refused = 2; // the exit code when standard output holds the reason instead of the pages
    private const string HeapVariable = "DOTNET_GCHeapHardLimit"; // the runtime reads its value as hexadecimal

    /// <inheritdoc />
    public async IAsyncEnumerable<Document> LoadAsync(
        Stream source,
        DocumentLoadContext context,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (context.MaxDocumentBytes is long limit && source.CanSeek && source.Length > limit)
        {
            throw new LoaderBudgetExceededException(limit, source.Length);
        }

        var data = new MemoryStream();
        await source.CopyToAsync(data, ct);
        var pages = await ReadPagesAsync(data.GetBuffer().AsMemory(0, (int)data.Length), ct);

        var left = _options.MaxCharacters ?? int.MaxValue;
        for (var i = 0; i < pages.Length && left > 0; i++)
        {
            var text = pages[i].Length > left ? pages[i][..left] : pages[i];
            left -= text.Length;
            yield return PdfLoader.PageDocument(context, i + 1, text);
        }
    }

    /// <summary>The worker side: reads a PDF from <paramref name="input"/> and writes its pages to <paramref name="output"/> as one UTF-8 JSON array of strings; the exit code is 2 when the output holds a reason instead.</summary>
    public static async Task<int> RunWorkerAsync(Stream input, Stream output)
    {
        // The PDF library goes on after some errors and gives no text; running out of memory is noticed as it is thrown.
        var outOfMemory = false;
        void Watch(object? _, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e) => outOfMemory |= e.Exception is OutOfMemoryException;
        AppDomain.CurrentDomain.FirstChanceException += Watch;
        byte[] answer;
        var exit = 0;
        try
        {
            var data = new MemoryStream();
            await input.CopyToAsync(data);
            data.Position = 0;
            var pages = new List<string>();
            await foreach (var page in new PdfLoader().LoadAsync(data, new DocumentLoadContext()))
            {
                pages.Add(page.Text);
            }

            answer = JsonSerializer.SerializeToUtf8Bytes(pages);
        }
        catch (Exception ex)
        {
            (exit, answer) = (Refused, Encoding.UTF8.GetBytes(ex.Message));
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= Watch;
        }

        if (outOfMemory)
        {
            (exit, answer) = (Refused, Encoding.UTF8.GetBytes(OutOfMemoryReason()));
        }

        await output.WriteAsync(answer);
        return exit;
    }

    // Names the limit the parent set for this child; the parent writes it in hexadecimal.
    private static string OutOfMemoryReason() =>
        long.TryParse(Environment.GetEnvironmentVariable(HeapVariable), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bytes)
            ? $"it needs more than {bytes / Mb} MB of memory to read"
            : "it needs more memory than the limit allows to read";

    // The parent: starts the child, judges how it ended, gives the pages or throws InvalidDataException with the reason.
    private async Task<string[]> ReadPagesAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Dotnet(), ["exec", _options.WorkerAssembly, _options.WorkerCommand])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        start.Environment[HeapVariable] = _options.MaxHeapBytes.ToString("X", CultureInfo.InvariantCulture);
        var limit = _options.TimeLimit;
        using var child = Process.Start(start)!;
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(limit);
        // Ending the process closes its pipes, which ends every wait below.
        using var end = time.Token.Register(() => child.Kill(entireProcessTree: true));
        var output = child.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errors = ReadErrorsAsync(child);
        try
        {
            await child.StandardInput.BaseStream.WriteAsync(data, time.Token);
            child.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The child ended before it had the whole file; how it ended says why.
        }

        var text = await output;
        await errors;
        await child.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return child.ExitCode switch
        {
            0 => Pages(text),
            _ when time.IsCancellationRequested => throw new InvalidDataException($"it takes more than {limit.TotalSeconds} s to read"),
            Refused => throw new InvalidDataException(text),
            _ => throw new InvalidDataException("the PDF reader stopped on it (it crashed or ran out of memory)"),
        };
    }

    private static string[] Pages(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("the PDF worker did not answer with pages (does the host call RunWorkerAsync for its worker command?)", ex);
        }
    }

    // The runtime names a stack overflow before the process ends, and Windows can then hold that process for its crash
    // report until the time limit is over: the child is ended at that line. The long trace after it is read away, so the
    // child is never stuck writing it.
    private static async Task ReadErrorsAsync(Process child)
    {
        if ((await child.StandardError.ReadLineAsync())?.StartsWith("Stack overflow", StringComparison.Ordinal) == true)
        {
            child.Kill(entireProcessTree: true);
        }

        await child.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    // The dotnet that runs this program when it is one, else the one on the path (a test host, or the program's own exe).
    private static string Dotnet() =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath! : "dotnet";
}
