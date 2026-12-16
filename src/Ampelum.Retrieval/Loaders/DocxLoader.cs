using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;

namespace SignalGrid.Ampelum.Retrieval.Loaders;

/// <summary>Loads the main text of a .docx into one document, one line per paragraph.</summary>
[Experimental("AMPELUM_V09_PREVIEW")]
public sealed class DocxLoader : IDocumentLoader
{
    private const string MainPart = "word/document.xml";

    /// <inheritdoc />
    public async IAsyncEnumerable<Document> LoadAsync(
        Stream source,
        DocumentLoadContext context,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var activity = Diagnostics.Source.StartActivity("SignalGrid.Ampelum.loader.load");
        activity?.SetTag("SignalGrid.Ampelum.loader.kind", "docx");
        ct.ThrowIfCancellationRequested();

        var text = ReadText(source, context, ct);
        var meta = new Dictionary<string, object?>();
        if (context.SourceUri is { } uri)
        {
            meta["source"] = uri;
        }
        yield return new Document(context.SourceUri ?? "docx", text, meta);
        await Task.Yield();
    }

    private static string ReadText(Stream source, DocumentLoadContext context, CancellationToken ct)
    {
        try
        {
            using var zip = new ZipArchive(ByteBudgetStream.Guard(source, context.MaxDocumentBytes), ZipArchiveMode.Read);
            var part = zip.GetEntry(MainPart) ?? throw new InvalidDataException($"it has no {MainPart}");
            // The unpacked bytes are counted while they are read; the size the zip states is not trusted.
            using var unpacked = ByteBudgetStream.Guard(part.Open(), context.MaxDocumentBytes);
            using var xml = XmlReader.Create(unpacked, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            return Paragraphs(xml, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException)
        {
            throw new InvalidDataException($"'{context.SourceUri ?? "the stream"}' is not a readable Word document: {ex.Message}", ex);
        }
    }

    // Read as a stream of XML nodes, so no tree is built.
    private static string Paragraphs(XmlReader xml, CancellationToken ct)
    {
        var text = new StringBuilder();
        var inText = false;
        while (xml.Read())
        {
            switch (xml.NodeType)
            {
                case XmlNodeType.Element when xml.LocalName == "t":
                    inText = !xml.IsEmptyElement;
                    break;
                case XmlNodeType.Element when xml.LocalName is "br" or "cr":
                    text.Append('\n');
                    break;
                case XmlNodeType.Element when xml.LocalName == "tab":
                    text.Append(' ');
                    break;
                case XmlNodeType.EndElement when xml.LocalName == "t":
                    inText = false;
                    break;
                case XmlNodeType.EndElement when xml.LocalName == "p":
                    text.Append('\n');
                    ct.ThrowIfCancellationRequested();
                    break;
                case XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when inText:
                    text.Append(xml.Value);
                    break;
            }
        }
        return text.ToString().TrimEnd('\n');
    }
}

/// <summary>A read-through stream that refuses to give more bytes than its limit, whatever size the source states.</summary>
internal sealed class ByteBudgetStream(Stream inner, long limit) : Stream
{
    private long _read;

    /// <summary>The stream to read under the limit: the source itself when it states a length (checked here), else a counting wrapper.</summary>
    public static Stream Guard(Stream source, long? limit)
    {
        if (limit is not { } max)
        {
            return source;
        }
        if (!source.CanSeek)
        {
            return new ByteBudgetStream(source, max);
        }
        return source.Length > max ? throw new LoaderBudgetExceededException(max, source.Length) : source;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        Count(await inner.ReadAsync(buffer, ct).ConfigureAwait(false));

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }
        base.Dispose(disposing);
    }

    private int Count(int read)
    {
        _read += read;
        return _read > limit ? throw new LoaderBudgetExceededException(limit, _read) : read;
    }
}
