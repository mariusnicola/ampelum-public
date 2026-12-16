using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SignalGrid.Ampelum.Retrieval.Loaders;
using Ampelum.Tests.Retrieval.Fixtures;
using Shouldly;
using Xunit;
using static Ampelum.Tests.Retrieval.Fixtures.HostilePdfs;

namespace Ampelum.Tests.Retrieval;

/// <summary>
/// Plan 0029: the PDF read in a child process. Each case but one starts a real child, the test worker
/// program of tests/Ampelum.Retrieval.PdfWorker, which the project reference copies to the test output.
/// </summary>
public sealed class IsolatedPdfLoaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Worker = Path.Combine(AppContext.BaseDirectory, "Ampelum.Retrieval.PdfWorker.dll");

    private static IsolatedPdfOptions Defaults => new() { WorkerAssembly = Worker };

    private static async Task<List<Document>> ReadAsync(byte[] pdf, IsolatedPdfOptions options, string? uri = null, CancellationToken? ct = null)
    {
        using var stream = new MemoryStream(pdf);
        var docs = new List<Document>();
        await foreach (var d in new IsolatedPdfLoader(options).LoadAsync(stream, new DocumentLoadContext { SourceUri = uri }, ct ?? Ct))
        {
            docs.Add(d);
        }

        return docs;
    }

    private static async Task<List<Document>> PdfLoaderReadAsync(byte[] pdf, string? uri)
    {
        using var stream = new MemoryStream(pdf);
        var docs = new List<Document>();
        await foreach (var d in new PdfLoader().LoadAsync(stream, new DocumentLoadContext { SourceUri = uri }, Ct))
        {
            docs.Add(d);
        }

        return docs;
    }

    private static Task<InvalidDataException> RefusedAsync(byte[] pdf, IsolatedPdfOptions options) =>
        Should.ThrowAsync<InvalidDataException>(() => ReadAsync(pdf, options));

    [Fact]
    public async Task A_good_PDF_gives_one_document_per_page_equal_to_PdfLoader()
    {
        var pdf = PdfTestFixtures.Build("Find the order.", "Pay the refund.");

        var isolated = await ReadAsync(pdf, Defaults, "orders.pdf");
        var direct = await PdfLoaderReadAsync(pdf, "orders.pdf");

        isolated.Count.ShouldBe(2);
        isolated.Select(d => d.Id).ShouldBe(direct.Select(d => d.Id));
        isolated.Select(d => d.Text).ShouldBe(direct.Select(d => d.Text));
        isolated.Select(d => d.Metadata["page"]).ShouldBe(direct.Select(d => d.Metadata["page"]));
        isolated.Select(d => d.Metadata["source"]).ShouldBe(direct.Select(d => d.Metadata["source"]));
        isolated[0].Text.ShouldBe("Find the order.");
    }

    [Fact]
    public async Task The_worker_entry_writes_the_pages_of_the_input()
    {
        using var input = new MemoryStream(PdfTestFixtures.Build("Find the order.", "Pay the refund."));
        using var output = new MemoryStream();

        var exit = await IsolatedPdfLoader.RunWorkerAsync(input, output);

        exit.ShouldBe(0);
        JsonSerializer.Deserialize<string[]>(output.ToArray()).ShouldBe(["Find the order.", "Pay the refund."]);
    }

    [Fact]
    public async Task Garbage_is_InvalidDataException_with_a_reason()
    {
        var ex = await RefusedAsync(Encoding.UTF8.GetBytes("this is plain text"), Defaults);

        ex.Message.ShouldContain("not a readable PDF");
    }

    [Fact]
    public async Task A_PDF_past_the_heap_limit_is_refused_with_the_limit_in_the_reason()
    {
        var ex = await RefusedAsync(PackedBlanks(600), Defaults);

        ex.Message.ShouldContain("256 MB");
    }

    // The review's two files that ended the server. A stack of 8 MB (the Linux default) reads 100,000 nested dictionaries
    // and a page tree 20,000 levels deep without an overflow; only the 1 MB stack of Windows ends on them. So the page tree
    // is 100,000 levels deep (it overflows 8 MB and 16 MB too), and the nested dictionaries are tried on Windows only.
    [Fact]
    public async Task A_stack_overflow_ends_the_child_only()
    {
        byte[][] files = OperatingSystem.IsWindows() ? [NestedDictionaries(100000), DeepPageTree(100000)] : [DeepPageTree(100000)];
        foreach (var pdf in files)
        {
            var ex = await RefusedAsync(pdf, Defaults);

            ex.Message.ShouldContain("reader");
        }

        // The test process lives, and the next read works.
        (await ReadAsync(PdfTestFixtures.Build("Find the order."), Defaults)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_read_over_the_time_limit_is_refused()
    {
        var ex = await RefusedAsync(PdfTestFixtures.Build("Do it."), Defaults with { TimeLimit = TimeSpan.FromMilliseconds(1) });

        ex.Message.ShouldContain("more than");
    }

    [Fact]
    public async Task MaxCharacters_cuts_one_character_over()
    {
        var pdf = PdfTestFixtures.Build("Find the order.");

        var cut = await ReadAsync(pdf, Defaults with { MaxCharacters = 14 });
        var whole = await ReadAsync(pdf, Defaults with { MaxCharacters = 15 });

        cut.Single().Text.ShouldBe("Find the order");
        whole.Single().Text.ShouldBe("Find the order.");
    }

    [Fact]
    public async Task A_PDF_without_pages_gives_no_documents()
    {
        var pdf = RawPdf(Ascii("<</Type/Catalog/Pages 2 0 R>>"), Ascii("<</Type/Pages/Kids[]/Count 0>>"));

        (await ReadAsync(pdf, Defaults)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_source_over_the_byte_budget_starts_no_child()
    {
        // A child start would give InvalidDataException (no such worker), not this exception.
        var options = new IsolatedPdfOptions { WorkerAssembly = Path.Combine(AppContext.BaseDirectory, "no-such-worker.dll") };
        using var stream = new MemoryStream(PdfTestFixtures.Build("X"));

        await Should.ThrowAsync<LoaderBudgetExceededException>(async () =>
        {
            await foreach (var _ in new IsolatedPdfLoader(options).LoadAsync(stream, new DocumentLoadContext { MaxDocumentBytes = 1 }, Ct))
            {
            }
        });
    }

    // The worker writes its process id to the file named by PDFWORKER_PIDFILE; the child inherits the variable.
    [Fact]
    public async Task A_cancel_kills_the_child_and_is_not_an_invalid_file()
    {
        var pidFile = Path.Combine(AppContext.BaseDirectory, $"pdfworker-{Guid.NewGuid():N}.pid");
        Environment.SetEnvironmentVariable("PDFWORKER_PIDFILE", pidFile);
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var read = ReadAsync(PackedBlanks(600), Defaults, ct: cancel.Token);

            var pid = await WaitForPidAsync(pidFile, read);
            await cancel.CancelAsync();
            var ex = await Record.ExceptionAsync(() => read);

            pid.ShouldNotBeNull("the worker wrote no process id before the read ended");
            ex.ShouldBeAssignableTo<OperationCanceledException>();
            HasExited(pid.Value).ShouldBeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PDFWORKER_PIDFILE", null);
            File.Delete(pidFile);
        }
    }

    private static async Task<int?> WaitForPidAsync(string pidFile, Task read)
    {
        for (var waited = 0; waited < 15_000 && !read.IsCompleted; waited += 25)
        {
            if (File.Exists(pidFile) && int.TryParse(await ReadPidFileAsync(pidFile), out var pid))
            {
                return pid;
            }

            await Task.Delay(25, Ct);
        }

        return null;
    }

    private static async Task<string> ReadPidFileAsync(string pidFile)
    {
        try
        {
            return (await File.ReadAllTextAsync(pidFile, Ct)).Trim();
        }
        catch (IOException)
        {
            return ""; // the worker has the file open for its write: ask again
        }
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var child = Process.GetProcessById(pid);
            return child.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (ArgumentException)
        {
            return true; // no process has that id any more
        }
    }

    [Fact]
    public async Task A_missing_worker_is_a_named_error_not_a_hang()
    {
        var options = new IsolatedPdfOptions { WorkerAssembly = Path.Combine(AppContext.BaseDirectory, "no-such-worker.dll") };
        var clock = Stopwatch.StartNew();

        var ex = await RefusedAsync(PdfTestFixtures.Build("X"), options);

        ex.Message.ShouldNotBeNullOrWhiteSpace();
        clock.Elapsed.ShouldBeLessThan(options.TimeLimit);
    }

    [Fact]
    public async Task A_large_PDF_does_not_deadlock_the_pipes()
    {
        // Far more than a pipe buffer in and out; letters that do not pack, so the file stays large.
        var random = new Random(136);
        var pages = Enumerable.Range(0, 3000)
            .Select(i => $"Page {i} " + new string(Enumerable.Range(0, 700).Select(_ => (char)('a' + random.Next(26))).ToArray()))
            .ToArray();
        var pdf = PdfTestFixtures.Build(pages);
        pdf.Length.ShouldBeGreaterThan(1024 * 1024);

        var docs = await ReadAsync(pdf, Defaults with { TimeLimit = TimeSpan.FromMinutes(2) });

        docs.Count.ShouldBe(3000);
        docs[2999].Text.ShouldStartWith("Page 2999 ");
    }
}
