using System.IO.Compression;
using System.Text;
using SignalGrid.Ampelum.Retrieval.Loaders;
using Shouldly;
using Xunit;

namespace Ampelum.Tests.Retrieval;

public sealed class DocxLoaderTests
{
    private const string W = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";

    private static string Wrap(string body) => $"<w:document {W}><w:body>{body}</w:body></w:document>";

    private static string Paragraph(string runs) => $"<w:p>{runs}</w:p>";

    private static string Text(string text) => $"<w:r><w:t>{text}</w:t></w:r>";

    // A tiny fake .docx: a zip with one part holding the given XML. Fake text only.
    private static byte[] Docx(string documentXml, string part = "word/document.xml")
    {
        var packed = new MemoryStream();
        using (var zip = new ZipArchive(packed, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry(part).Open(), new UTF8Encoding(false));
            writer.Write(documentXml);
        }
        return packed.ToArray();
    }

    private static Task<IReadOnlyList<Document>> LoadAll(byte[] bytes, DocumentLoadContext context) =>
        LoadWith(bytes, context, TestContext.Current.CancellationToken);

    private static async Task<IReadOnlyList<Document>> LoadWith(byte[] bytes, DocumentLoadContext context, CancellationToken ct)
    {
        using var ms = new MemoryStream(bytes);
        var docs = new List<Document>();
        await foreach (var d in new DocxLoader().LoadAsync(ms, context, ct))
        {
            docs.Add(d);
        }
        return docs;
    }

    [Fact]
    public async Task Load_Docx_OneLinePerParagraph()
    {
        var body = Paragraph(Text("First") + "<w:r><w:br/></w:r>" + Text("second"))
            + Paragraph("<w:r><w:t>A</w:t><w:tab/><w:t>B</w:t></w:r>");

        var docs = await LoadAll(Docx(Wrap(body)), new DocumentLoadContext { SourceUri = "sop.docx" });

        docs.Count.ShouldBe(1);
        docs[0].Text.ShouldBe("First\nsecond\nA B");
        docs[0].Id.ShouldBe("sop.docx");
        docs[0].Metadata["source"].ShouldBe("sop.docx");
    }

    [Fact]
    public async Task Load_Docx_NoSourceUri_IdIsDocx()
    {
        var docs = await LoadAll(Docx(Wrap(Paragraph(Text("x")))), new DocumentLoadContext());

        docs[0].Id.ShouldBe("docx");
        docs[0].Metadata.ContainsKey("source").ShouldBeFalse();
    }

    [Fact]
    public async Task Load_Docx_NotAZip_Throws()
    {
        var ex = await Should.ThrowAsync<InvalidDataException>(
            () => LoadAll([1, 2, 3], new DocumentLoadContext { SourceUri = "sop.docx" }));

        ex.Message.ShouldContain("sop.docx");
    }

    [Fact]
    public async Task Load_Docx_NoDocumentPart_Throws()
    {
        var bytes = Docx(Wrap(Paragraph(Text("x"))), part: "word/other.xml");

        var ex = await Should.ThrowAsync<InvalidDataException>(
            () => LoadAll(bytes, new DocumentLoadContext { SourceUri = "sop.docx" }));

        ex.Message.ShouldContain("sop.docx");
    }

    [Theory]
    [InlineData("cut", "<w:document xmlns:w=\"urn:w\"><w:body><w:p><w:r><w:t>cut")]
    [InlineData("dtd", "<!DOCTYPE d [<!ENTITY e \"x\">]><w:document xmlns:w=\"urn:w\"><w:body/></w:document>")]
    public async Task Load_Docx_BadXmlOrDtd_Throws(string name, string xml)
    {
        name.ShouldNotBeEmpty();

        var ex = await Should.ThrowAsync<InvalidDataException>(
            () => LoadAll(Docx(xml), new DocumentLoadContext { SourceUri = "sop.docx" }));

        ex.Message.ShouldContain("sop.docx");
    }

    [Fact]
    public async Task Load_Docx_Unpacked_Over_Budget_Throws()
    {
        // 1 MB is the test's limit; the part below unpacks to about 2 MB and packs to a few KB.
        const int oneMegabyte = 1024 * 1024;
        var paragraph = Paragraph(Text("x"));
        var body = string.Concat(Enumerable.Repeat(paragraph, 2 * oneMegabyte / paragraph.Length));
        var bytes = Docx(Wrap(body));
        bytes.Length.ShouldBeLessThan(oneMegabyte);

        var ex = await Should.ThrowAsync<LoaderBudgetExceededException>(
            () => LoadAll(bytes, new DocumentLoadContext { MaxDocumentBytes = oneMegabyte }));

        ex.Limit.ShouldBe(oneMegabyte);
    }

    [Fact]
    public async Task Load_Docx_Seekable_Over_Budget_Throws()
    {
        var bytes = Docx(Wrap(Paragraph(Text("x"))));
        var limit = bytes.Length - 1;

        var ex = await Should.ThrowAsync<LoaderBudgetExceededException>(
            () => LoadAll(bytes, new DocumentLoadContext { MaxDocumentBytes = limit }));

        ex.Limit.ShouldBe(limit);
    }

    [Fact]
    public async Task Load_Docx_EmptyBody_GivesEmptyText()
    {
        var docs = await LoadAll(Docx(Wrap("")), new DocumentLoadContext());

        docs.Count.ShouldBe(1);
        docs[0].Text.ShouldBe("");
    }

    [Fact]
    public async Task Load_Docx_Cancelled_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            () => LoadWith(Docx(Wrap(Paragraph(Text("x")))), new DocumentLoadContext(), cts.Token));
    }
}
