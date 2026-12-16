using Shouldly;
using SignalGrid.Ampelum.Agent.Synthesis;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Synthesis;

/// <summary>
/// The pure point checks of plan 0008 (step 2, cases P1 to P13): sentences, folding, ids, and what CheckPoints keeps or drops.
/// No model and no network. The ids below were hashed outside the code (SHA-256 of "document|folded sentence", first 8 hex digits).
/// </summary>
public sealed class OpenPointChecksTests
{
    const string Sop =
        "1. Refunds above the limit need approval.\n" +
        "2. The manager approves the refund.\n" +
        "3. Refunds are paid within 30 days.\n" +
        "4. A damaged item is refunded. Send a confirmation mail to the customer.";

    const string ApiText = "refunds.create POST /refunds | about: A refund is accepted for 14 days.";

    // Curly apostrophe (U+2019) and en dash (U+2013), written as escapes so the file stays plain text.
    const string SopWord = "1. Send the customer\u2019s own message to support \u2013 same day.";
    const string WordSentence = "Send the customer\u2019s own message to support \u2013 same day.";

    const string LimitSentence = "Refunds above the limit need approval.";
    const string IdLimit = "p-93f50457";
    const string IdManager = "p-f9b9f8a2";
    const string IdPaid = "p-8eb42965";
    const string IdDamaged = "p-ad434c41";
    const string IdMail = "p-7dd143ec";
    const string IdWord = "p-749a1d4d";
    const string IdLimitEdited = "p-a60fc532";

    static readonly SourceDocument SopDoc = new("sop.md", Sop);
    static readonly SourceDocument ApiDoc = new("api", ApiText);
    static readonly DiscoveryOptions Options = new();

    static OpenPointDraft Gap(string document, string quote, string question = "What is the limit?") =>
        new(OpenPointKind.Gap, [new SourcePlace(document, quote)], null, question);

    static (IReadOnlyList<OpenPoint> Keep, IReadOnlyList<DroppedPoint> Dropped) Check(
        IReadOnlyList<SourceDocument> documents, params OpenPointDraft[] drafts) =>
        OpenPointChecks.CheckPoints(drafts, documents, [], Options);

    static OpenPoint LimitPoint() =>
        new(IdLimit, OpenPointKind.Gap, [new SourcePlace("sop.md", LimitSentence)], null, "What is the limit?");

    // ---- P1 to P3, P13: happy ---------------------------------------------------------------------------------

    [Fact]
    public void P1_Segments_RemoveListMarkersAndSplitAtSentenceEndsAndPipes()
    {
        OpenPointChecks.Segments(Sop).ShouldBe(
        [
            LimitSentence, "The manager approves the refund.", "Refunds are paid within 30 days.",
            "A damaged item is refunded.", "Send a confirmation mail to the customer.",
        ]);
        OpenPointChecks.Segments(ApiText).ShouldBe(["refunds.create POST /refunds", "about: A refund is accepted for 14 days."]);
    }

    [Fact]
    public void P1_CheckPoints_QuoteWithOtherCaseAndDoubleSpace_IsWidenedToItsSentenceWithThePinnedId()
    {
        var (keep, dropped) = Check([SopDoc], Gap("sop.md", "Above The  Limit"));

        dropped.ShouldBeEmpty();
        var point = keep.Single();
        point.Id.ShouldBe(IdLimit);
        point.Places.ShouldBe([new SourcePlace("sop.md", LimitSentence)]);
    }

    [Fact]
    public void P2_CheckPoints_TwoQuotesOfOneSentence_GiveTheSameId()
    {
        var first = Check([SopDoc], Gap("sop.md", "above the limit")).Keep.Single();
        var second = Check([SopDoc], Gap("sop.md", "Refunds above the limit need approval")).Keep.Single();

        first.Id.ShouldBe(IdLimit);
        second.Id.ShouldBe(first.Id);
    }

    [Fact]
    public void P3_CheckPoints_ARuleInsertedAbove_KeepsEveryId()
    {
        var shifted = new SourceDocument("sop.md", "0. Greet the customer.\n" + Sop);

        var (keep, dropped) = Check([shifted],
            Gap("sop.md", "above the limit"), Gap("sop.md", "manager approves"),
            Gap("sop.md", "30 days"), Gap("sop.md", "damaged item"));

        dropped.ShouldBeEmpty();
        keep.Select(p => p.Id).ShouldBe([IdLimit, IdManager, IdPaid, IdDamaged]);
    }

    [Fact]
    public void P13_CheckPoints_StraightQuoteFindsCurlyApostropheAndEnDash_AndKeepsTheDocumentsText()
    {
        var word = new SourceDocument("sop-word.md", SopWord);

        var straight = Check([word], Gap("sop-word.md", "customer's own message to support - same day")).Keep.Single();
        var curly = Check([word], Gap("sop-word.md", "customer\u2019s own message")).Keep.Single();

        straight.Places.ShouldBe([new SourcePlace("sop-word.md", WordSentence)]);
        straight.Id.ShouldBe(IdWord);
        curly.Id.ShouldBe(straight.Id);
    }

    // ---- P4, P5: negative -------------------------------------------------------------------------------------

    [Fact]
    public void P4_CheckPoints_BadPoints_AreDroppedWithTheirReasonAndTheGoodOneStays()
    {
        var absent = Gap("sop.md", "lost parcel");
        var unknownDocument = Gap("faq", "above the limit");
        var noPlace = new OpenPointDraft(OpenPointKind.Gap, [], null, "What is the limit?");
        var blankQuestion = Gap("sop.md", "above the limit", "  ");
        var good = Gap("sop.md", "manager approves", "Who is the manager?");

        var (keep, dropped) = Check([SopDoc], absent, unknownDocument, noPlace, blankQuestion, good);

        keep.Select(p => p.Id).ShouldBe([IdManager]);
        dropped.Select(d => d.Why.Kind).ShouldBe(
        [
            DiscoveryProblemKind.QuoteNotFound, DiscoveryProblemKind.BadPoint,
            DiscoveryProblemKind.BadPoint, DiscoveryProblemKind.BadPoint,
        ]);
        dropped.Select(d => d.Draft).ShouldBe([absent, unknownDocument, noPlace, blankQuestion]);
    }

    [Fact]
    public void P5_CheckPoints_ContradictionWithoutTwoDocuments_IsDropped_AndOneWithTwoIsKept()
    {
        var onePlace = new OpenPointDraft(OpenPointKind.Contradiction, [new("sop.md", "30 days")], null, "Which is right?");
        var oneDocument = new OpenPointDraft(OpenPointKind.Contradiction,
            [new("sop.md", "above the limit"), new("sop.md", "30 days")], null, "Which is right?");
        var twoDocuments = new OpenPointDraft(OpenPointKind.Contradiction,
            [new("sop.md", "30 days"), new("api", "14 days")], null, "30 or 14 days?");

        var (keep, dropped) = Check([SopDoc, ApiDoc], onePlace, oneDocument, twoDocuments);

        dropped.Select(d => d.Why.Kind).ShouldBe(
            [DiscoveryProblemKind.ContradictionNeedsTwoDocuments, DiscoveryProblemKind.ContradictionNeedsTwoDocuments]);
        var kept = keep.Single();
        kept.Kind.ShouldBe(OpenPointKind.Contradiction);
        kept.Places.Select(p => p.Document).ShouldBe(["sop.md", "api"]);
    }

    // ---- P6 to P9: edge ---------------------------------------------------------------------------------------

    [Fact]
    public void P6_CheckPoints_TwoDraftsOnOneSentence_BecomeOnePointWithJoinedQuestions()
    {
        var (keep, dropped) = Check([SopDoc],
            Gap("sop.md", "The manager approves", "Who approves?"),
            Gap("sop.md", "approves the refund", "Up to which amount?"));

        dropped.ShouldBeEmpty();
        var point = keep.Single();
        point.Id.ShouldBe(IdManager);
        point.Question.ShouldBe("Who approves? Up to which amount?");
    }

    [Fact]
    public void P7_CheckPoints_QuoteInSeveralSentences_OneSentence_AndAcrossTwo()
    {
        var (keep, dropped) = Check([SopDoc],
            Gap("sop.md", "refund"), Gap("sop.md", "customer"), Gap("sop.md", "damaged item is refunded. Send"));

        keep.Select(p => p.Id).ShouldBe([IdMail]);
        dropped.Select(d => d.Why.Kind).ShouldBe([DiscoveryProblemKind.QuoteNotUnique, DiscoveryProblemKind.QuoteTooBroad]);
    }

    [Fact]
    public void P8_CheckPoints_ASentenceOf400CharactersIsAccepted_And401IsTooBroad()
    {
        var at400 = "B" + new string('b', 398) + ".";
        var at401 = "C" + new string('c', 399) + ".";
        at400.Length.ShouldBe(400);
        at401.Length.ShouldBe(401);
        var document = new SourceDocument("sop.md", $"1. {at400}\n2. {at401}");

        var (keep, dropped) = Check([document], Gap("sop.md", "bbbbbbbb"), Gap("sop.md", "cccccccc"));

        keep.Single().Places.Single().Quote.ShouldBe(at400);
        dropped.Single().Why.Kind.ShouldBe(DiscoveryProblemKind.QuoteTooBroad);
    }

    [Fact]
    public void P8_CheckPoints_SixteenValidPointsInOneReply_AreAllKept()
    {
        var lines = Enumerable.Range(1, 16).Select(i => $"{i}. The rule gamma{i:00} needs a decision.");
        var document = new SourceDocument("sop.md", string.Join("\n", lines));
        var drafts = Enumerable.Range(1, 16).Select(i => Gap("sop.md", $"gamma{i:00}", $"Question {i}?")).ToArray();

        var (keep, dropped) = Check([document], drafts);

        dropped.ShouldBeEmpty();
        keep.Count.ShouldBe(16);
        keep.Select(p => p.Id).Distinct().Count().ShouldBe(16);
    }

    [Fact]
    public void P9_CheckPoints_ADraftOnAnAnsweredSentence_IsDroppedAsAlreadyAnswered()
    {
        var draft = Gap("sop.md", "Refunds above the limit need approval", "Who sets the limit?");

        var (keep, dropped) = OpenPointChecks.CheckPoints([draft], [SopDoc], [new PointAnswer(LimitPoint(), "500")], Options);

        keep.ShouldBeEmpty();
        var drop = dropped.Single();
        drop.Why.Kind.ShouldBe(DiscoveryProblemKind.AlreadyAnswered);
        drop.Draft.Question.ShouldBe("Who sets the limit?");
    }

    // ---- P10 to P12: corner -----------------------------------------------------------------------------------

    [Theory]
    [InlineData("\uFB01nal check")]   // the ligature "fi" is not folded (known limit, pinned)
    [InlineData("\uFF46inal check")]  // a full-width letter is not folded (known limit, pinned)
    public void P10_CheckPoints_LigatureAndFullWidthLetter_AreNotFolded(string quote)
    {
        var document = new SourceDocument("sop.md", "1. The final check is plain.");

        var (keep, dropped) = Check([document], Gap("sop.md", quote));

        keep.ShouldBeEmpty();
        dropped.Single().Why.Kind.ShouldBe(DiscoveryProblemKind.QuoteNotFound);
    }

    [Signature("Reply with the open points.")]
    internal sealed record PointsReply : ISignature
    {
        [Input] public required string Text { get; init; }
        [Output] public List<OpenPointDraft> Points { get; init; } = [];
    }

    [Fact]
    public void P11_AListOfOpenPointDrafts_RoundTripsThroughJsonAdapter()
    {
        var adapter = new JsonAdapter();
        var meta = SignatureMetadataCache.For<PointsReply>();
        var written = new List<OpenPointDraft>
        {
            new(OpenPointKind.Gap, [new("sop.md", "above the limit")], "step_1", "What is the limit?"),
            new(OpenPointKind.Contradiction, [new("sop.md", "30 days"), new("api", "14 days")], null, "Which is right?"),
        };

        var response = adapter.FormatResponse(meta, new Dictionary<string, object?> { ["Points"] = written });
        var read = (List<OpenPointDraft>)adapter.Parse(meta, response)["Points"]!;

        read.Count.ShouldBe(2);
        for (var i = 0; i < written.Count; i++)
        {
            read[i].Kind.ShouldBe(written[i].Kind);
            read[i].StepId.ShouldBe(written[i].StepId);
            read[i].Question.ShouldBe(written[i].Question);
            read[i].Places.ShouldBe(written[i].Places);
        }
    }

    [Fact]
    public void P12_AnEditedSentence_IsANewPointAndItsOldAnswerIsNotInTheAnswersText()
    {
        var edited = new SourceDocument("sop.md", Sop.Replace("need approval", "are refused"));
        var answers = new[] { new PointAnswer(LimitPoint(), "500") };

        var (keep, dropped) = OpenPointChecks.CheckPoints([Gap("sop.md", "above the limit")], [edited], answers, Options);

        dropped.ShouldBeEmpty();
        keep.Single().Id.ShouldBe(IdLimitEdited);
        var text = OpenPointChecks.AnswersText(answers, [edited]);
        text.ShouldNotContain("500");
        text.ShouldNotContain("What is the limit?");
    }

    [Fact]
    public void P12_AnswersText_ShowsQuestionSentenceDocumentAndAnswer_NeverTheId()
    {
        var text = OpenPointChecks.AnswersText([new PointAnswer(LimitPoint(), "500")], [SopDoc]);

        text.ShouldNotContain(IdLimit);
        var question = text.IndexOf("What is the limit?", StringComparison.Ordinal);
        var sentence = text.IndexOf(LimitSentence, StringComparison.Ordinal);
        var answer = text.IndexOf("500", StringComparison.Ordinal);
        text.ShouldContain("sop.md");
        question.ShouldBeGreaterThanOrEqualTo(0);
        sentence.ShouldBeGreaterThan(question);
        answer.ShouldBeGreaterThan(sentence);
    }
}
