using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace SignalGrid.Ampelum.Retrieval.Loaders;

/// <summary>Loads a PDF stream into one <see cref="Document"/> per page, with the lines in content order, using PdfPig (Apache-2.0).</summary>
[Experimental("AMPELUM_V09_PREVIEW")]
public sealed class PdfLoader : IDocumentLoader
{
    /// <inheritdoc />
    public async IAsyncEnumerable<Document> LoadAsync(
        Stream source,
        DocumentLoadContext context,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var activity = Diagnostics.Source.StartActivity("SignalGrid.Ampelum.loader.load");
        activity?.SetTag("SignalGrid.Ampelum.loader.kind", "pdf");

        if (context.MaxDocumentBytes is long limit && source.CanSeek && source.Length > limit)
        {
            throw new LoaderBudgetExceededException(limit, source.Length);
        }

        PdfDocument? doc = null;
        try
        {
            doc = PdfDocument.Open(source);
        }
        catch (Exception ex)
        {
            // Zero pages must mean a PDF without pages. A file that cannot be read is a failure the caller has to see.
            throw new InvalidDataException($"'{context.SourceUri ?? "the stream"}' is not a readable PDF: {ex.Message}", ex);
        }

        try
        {
            int pageNum = 0;
            foreach (var page in doc.GetPages())
            {
                pageNum++;
                ct.ThrowIfCancellationRequested();
                yield return PageDocument(context, pageNum, ContentOrderTextExtractor.GetText(page).ReplaceLineEndings("\n"));
                await Task.Yield();
            }
        }
        finally
        {
            doc.Dispose();
        }
    }

    /// <summary>Builds the document of one PDF page: the id is <c>{SourceUri}#page={page}</c> (or <c>page={page}</c> without a source uri) and the metadata holds <c>page</c> and, when there is a source uri, <c>source</c>. Shared by <see cref="PdfLoader"/> and <see cref="IsolatedPdfLoader"/> so both give the same documents for the same file.</summary>
    /// <param name="context">The load context; its <see cref="DocumentLoadContext.SourceUri"/> sets the id and the <c>source</c> metadata.</param>
    /// <param name="page">The page number, counted from 1.</param>
    /// <param name="text">The text of the page.</param>
    internal static Document PageDocument(DocumentLoadContext context, int page, string text)
    {
        var meta = new Dictionary<string, object?> { ["page"] = page };
        if (context.SourceUri is { } uri)
        {
            meta["source"] = uri;
        }

        return new Document(context.SourceUri is null ? $"page={page}" : $"{context.SourceUri}#page={page}", text, meta);
    }
}
