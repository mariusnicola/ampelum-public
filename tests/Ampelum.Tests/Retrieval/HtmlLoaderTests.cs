using System.IO.Compression;
using System.Text;
using SignalGrid.Ampelum.Retrieval.Loaders;
using Shouldly;
using Xunit;

namespace Ampelum.Tests.Retrieval;

public sealed class HtmlLoaderTests
{
    private static Stream Of(string html) => new MemoryStream(Encoding.UTF8.GetBytes(html));

    [Fact]
    public async Task Load_StripsScriptAndStyle()
    {
        var html = "<html><head><style>x{}</style></head><body><script>bad()</script><h1>Title</h1><p>Body</p></body></html>";
        var sut = new HtmlLoader();
        var docs = new List<Document>();
        await foreach (var d in sut.LoadAsync(Of(html), new DocumentLoadContext { SourceUri = "p.html" }, TestContext.Current.CancellationToken))
        {
            docs.Add(d);
        }
        docs.Count.ShouldBe(1);
        docs[0].Text.ShouldContain("Title");
        docs[0].Text.ShouldContain("Body");
        docs[0].Text.ShouldNotContain("bad()");
        docs[0].Text.ShouldNotContain("x{}");
        docs[0].Metadata["source"].ShouldBe("p.html");
        docs[0].Id.ShouldBe("p.html");
    }

    [Fact]
    public async Task Load_PreservesHeadingsAsMetadata()
    {
        var html = "<html><body><h1>Hi</h1><h2>Sub</h2></body></html>";
        var sut = new HtmlLoader();
        Document? doc = null;
        await foreach (var d in sut.LoadAsync(Of(html), new DocumentLoadContext(), TestContext.Current.CancellationToken))
        {
            doc = d;
            break;
        }
        var headings = (IReadOnlyList<string>)doc!.Metadata["headings"]!;
        headings.ShouldBe(["Hi", "Sub"]);
    }

    [Fact]
    public async Task Load_MalformedHtml_DoesNotThrow_ReturnsBestEffort()
    {
        var html = "<html<body><p>partial";
        var sut = new HtmlLoader();
        var docs = new List<Document>();
        await foreach (var d in sut.LoadAsync(Of(html), new DocumentLoadContext(), TestContext.Current.CancellationToken))
        {
            docs.Add(d);
        }
        docs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Load_NoSourceUri_IdIsHtml()
    {
        var sut = new HtmlLoader();
        Document? d = null;
        await foreach (var doc in sut.LoadAsync(Of("<p>x</p>"), new DocumentLoadContext(), TestContext.Current.CancellationToken))
        {
            d = doc;
            break;
        }
        d!.Id.ShouldBe("html");
    }

    // 5 MB is the SOP sample's upload limit per file; 20 s is that sample's time limit for reading a PDF.
    private const int FiveMegabytes = 5 * 1024 * 1024;
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(20);

    private static async Task<IReadOnlyList<Document>> LoadAll(Stream source, DocumentLoadContext context)
    {
        var docs = new List<Document>();
        await foreach (var d in new HtmlLoader().LoadAsync(source, context, TestContext.Current.CancellationToken))
        {
            docs.Add(d);
        }
        return docs;
    }

    private static async Task<string> TextOf(string html)
    {
        var docs = await LoadAll(Of(html), new DocumentLoadContext());
        docs.Count.ShouldBe(1);
        return docs[0].Text;
    }

    // A stream that cannot seek: the gzip reader gives the bytes back without a length.
    private static Stream NonSeekable(string html)
    {
        var packed = new MemoryStream();
        using (var zip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zip.Write(Encoding.UTF8.GetBytes(html));
        }
        packed.Position = 0;
        return new GZipStream(packed, CompressionMode.Decompress);
    }

    private static async Task<string> TextOfWithinTimeLimit(string unit)
    {
        var html = string.Concat(Enumerable.Repeat(unit, FiveMegabytes / unit.Length));
        return await Task.Run(() => TextOf(html)).WaitAsync(TimeLimit, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Load_BlocksAndBr_GiveLines()
    {
        var html = "<html><head><title>Sop</title><script>var x = 1;</script></head>"
            + "<body><h1>Rules</h1><p>File it.<br>Sign it.</p><div>Date it.</div></body></html>";

        var text = await TextOf(html);

        text.Split('\n').ShouldBe(["Rules", "File it.", "Sign it.", "Date it."]);
        text.ShouldNotContain("var x");
        text.ShouldNotContain("Sop");
    }

    [Fact]
    public async Task Load_Html_Over_Budget_Throws()
    {
        var html = "<p>this is longer than ten bytes</p>";

        await Should.ThrowAsync<LoaderBudgetExceededException>(
            () => LoadAll(NonSeekable(html), new DocumentLoadContext { MaxDocumentBytes = 10 }));
    }

    [Fact]
    public async Task Load_Html_Seekable_Over_Budget_Throws()
    {
        var html = "<p>this is longer than ten bytes</p>";

        var ex = await Should.ThrowAsync<LoaderBudgetExceededException>(
            () => LoadAll(Of(html), new DocumentLoadContext { MaxDocumentBytes = 10 }));

        ex.Limit.ShouldBe(10);
    }

    [Fact]
    public async Task Load_Html_LessThanSignThatIsNoTag_StaysText()
    {
        var text = await TextOf("a < b <p>c");

        text.Split('\n').ShouldBe(["a < b", "c"]);
    }

    [Fact]
    public async Task Load_Html_Noscript_IsDropped()
    {
        var text = await TextOf("<p>before</p><noscript>hidden</noscript><p>after</p>");

        text.Split('\n').ShouldBe(["before", "after"]);
    }

    [Fact]
    public async Task Load_Html_TableCellsAndPre()
    {
        var html = "<table><tr><td>a</td><td>b</td></tr></table><pre>one\ntwo</pre>";

        var text = await TextOf(html);

        text.Split('\n').ShouldBe(["a b", "one", "two"]);
    }

    [Fact]
    public async Task Load_Html_ByteOrderMarkWinsOverMetaCharset()
    {
        var html = "<html><head><meta charset=\"windows-1252\"></head><body><p>café Ünï</p></body></html>";
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(html)).ToArray();

        var docs = await LoadAll(new MemoryStream(bytes), new DocumentLoadContext());

        docs[0].Text.ShouldBe("café Ünï");
    }

    [Fact]
    public async Task Load_Html_Crlf_KeepsEachLine()
    {
        var html = "<p>one</p>\r\n<p>two</p>\r\n<pre>a\r\nb</pre>";

        var text = await TextOf(html);

        text.ShouldNotContain("\r");
        text.Split('\n').ShouldBe(["one", "two", "a", "b"]);
    }

    [Fact]
    public async Task Load_Html_Empty_GivesEmptyText()
    {
        var docs = await LoadAll(Of(""), new DocumentLoadContext());

        docs.Count.ShouldBe(1);
        docs[0].Text.ShouldBe("");
    }

    [Fact]
    public async Task Load_Html_FiveMegabytesNested_InTime()
    {
        var text = await TextOfWithinTimeLimit("<div>");

        text.ShouldBe("");
    }

    [Fact]
    public async Task Load_Html_FiveMegabytesFlat_InTime()
    {
        var text = await TextOfWithinTimeLimit("<p>x");

        text.Split('\n').Length.ShouldBe(FiveMegabytes / "<p>x".Length);
    }

    [Fact]
    public async Task Load_Html_FiveMegabytesUnclosed_InTime()
    {
        (await TextOfWithinTimeLimit("<b>x<p>")).ShouldContain("x");
        (await TextOfWithinTimeLimit("<a ")).ShouldNotBeNull();
    }
}
