using Microsoft.Extensions.AI;
using Shouldly;
using SignalGrid.Ampelum.Agent.Synthesis;
using SignalGrid.Ampelum.Testing;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Tests.Synthesis;

/// <summary>
/// Document workflow discovery of plan 0008 (step 3, cases D1 to D18): one model call per attempt gives the workflow and every
/// open point, the checks retry a bad reply, a reply with only malformed points is the fallback, and the module counts the real
/// calls. A scripted FakeChatClient answers; no network. The ids were hashed outside the code, as in OpenPointChecksTests;
/// the contradiction id is SHA-256 of "api|about: a refund is accepted for 14 days.\nsop.md|refunds are paid within 30 days.".
/// </summary>
public sealed class DocumentWorkflowDiscoveryTests
{
    const string Sop =
        "1. Refunds above the limit need approval.\n" +
        "2. The manager approves the refund.\n" +
        "3. Refunds are paid within 30 days.\n" +
        "4. A damaged item is refunded. Send a confirmation mail to the customer.";

    const string ApiText = "refunds.create POST /refunds | about: A refund is accepted for 14 days.";

    const string LimitSentence = "Refunds above the limit need approval.";
    const string ManagerSentence = "The manager approves the refund.";
    const string PaidSentence = "Refunds are paid within 30 days.";
    const string ApiSentence = "about: A refund is accepted for 14 days.";
    const string DamagedSentence = "A damaged item is refunded.";

    // Curly apostrophe (U+2019) and en dash (U+2013), written as escapes so the file stays plain text.
    const string SopWord = "1. Send the customer\u2019s own message to support \u2013 same day.";
    const string WordSentence = "Send the customer\u2019s own message to support \u2013 same day.";

    const string IdLimit = "p-93f50457";
    const string IdManager = "p-f9b9f8a2";
    const string IdContradiction = "p-893c64b1";
    const string IdDamaged = "p-ad434c41";
    const string IdWord = "p-8acc3799";

    const string BadQuote = "refund window of nine days";
    const string NoSteps = "id: wf\nversion: 1.0.0\nsteps: []\n";

    static readonly SourceDocument SopDoc = new("sop.md", Sop);
    static readonly SourceDocument ApiDoc = new("api", ApiText);
    static readonly SourceDocument[] Documents = [SopDoc, ApiDoc];

    static readonly OpenPoint LimitPoint = new(IdLimit, OpenPointKind.Gap, [new SourcePlace("sop.md", LimitSentence)], null, "What is the limit?");
    static readonly OpenPoint ManagerPoint = new(IdManager, OpenPointKind.Gap, [new SourcePlace("sop.md", ManagerSentence)], null, "Who is the manager?");
    static readonly OpenPoint ContradictionPoint = new(IdContradiction, OpenPointKind.Contradiction,
        [new SourcePlace("sop.md", PaidSentence), new SourcePlace("api", ApiSentence)], null, "Is a refund paid within 30 or 14 days?");
    static readonly OpenPoint DamagedPoint = new(IdDamaged, OpenPointKind.Gap, [new SourcePlace("sop.md", DamagedSentence)], null, "What if the parcel is lost?");

    // The four planted gaps of the refunds scenario, quoted with spans that lie in one sentence each.
    static readonly OpenPointDraft LimitDraft = Gap("sop.md", "Above the limit", "What is the limit?");
    static readonly OpenPointDraft ManagerDraft = Gap("sop.md", "The manager approves", "Who is the manager?");
    static readonly OpenPointDraft ContradictionDraft = new(OpenPointKind.Contradiction,
        [new SourcePlace("sop.md", "paid within 30 days"), new SourcePlace("api", "accepted for 14 days")], null,
        "Is a refund paid within 30 or 14 days?");
    static readonly OpenPointDraft DamagedDraft = Gap("sop.md", "damaged item is refunded", "What if the parcel is lost?");
    static readonly OpenPointDraft BadDraft = Gap("sop.md", BadQuote, "How long is the window?");
    static readonly OpenPointDraft[] Planted = [LimitDraft, ManagerDraft, ContradictionDraft, DamagedDraft];

    static OpenPointDraft Gap(string document, string quote, string question) =>
        new(OpenPointKind.Gap, [new SourcePlace(document, quote)], null, question);

    // A workflow with one tool step whose input holds the given value, and optionally one escalate step.
    static string Yaml(string within = "30d", bool escalate = false) =>
        "id: wf\nversion: 1.0.0\nsteps:\n  - id: check\n    kind: tool\n    tool: refunds.create\n    inputs:\n      within: \"" + within + "\"\n"
        + (escalate ? "  - id: human_exception\n    kind: escalate\n    inputs: { reason: \"A person decides\" }\n" : "");

    static DiscoverWorkflow Reply(string yaml, params OpenPointDraft[] points) => new() { WorkflowYaml = yaml, OpenPoints = points };

    static FakeChatClient Script(params DiscoverWorkflow[] replies)
    {
        var chat = new FakeChatClient();
        foreach (var reply in replies) chat.EnqueueOutputs(reply, new JsonAdapter());
        return chat;
    }

    static DocumentWorkflowDiscovery Discovery(IChatClient chat, int attempts = 3, Func<string, string>? normalize = null) =>
        new(chat, NullTraceSink.Instance, new DiscoveryOptions(attempts, Normalize: normalize));

    static DiscoveryRequest Request(IReadOnlyList<SourceDocument> documents, IReadOnlyList<PointAnswer>? answers = null, bool askNewPoints = true) =>
        new(documents, "Write steps as YAML.", answers, askNewPoints);

    static PointAnswer Answer(OpenPoint point, string text, bool humanDecides = false) => new(point, text, humanDecides);

    static string Prompt(FakeChatClient chat, int call) =>
        string.Join("\n", chat.RecordedCalls[call].Messages.Select(m => m.Text));

    // ---- D1, D2, D3, D8, D16: happy ---------------------------------------------------------------------------

    [Fact]
    public async Task D1_PlantedGaps_AreRetriedOnceForTheBadQuoteAndReturnedAsFourPointsWithPinnedIds()
    {
        var chat = Script(Reply(Yaml(), [.. Planted, BadDraft, Gap("sop.md", "limit need approval", "In which currency?")]), Reply(Yaml(), Planted));

        var result = await Discovery(chat).DiscoverAsync(Request(Documents));

        result.Outcome.ShouldBe(DiscoveryOutcome.NeedsAnswers);
        result.OpenPoints.Select(p => p.Id).ShouldBe([IdLimit, IdManager, IdContradiction, IdDamaged]);
        result.OpenPoints[2].Kind.ShouldBe(OpenPointKind.Contradiction);
        result.Dropped.ShouldBeEmpty();
        result.Yaml.ShouldNotBeNull();
        result.ModelCalls.ShouldBe(2);
        chat.RecordedCalls.Count.ShouldBe(2);
        Prompt(chat, 1).ShouldContain(BadQuote);
        Prompt(chat, 0).ShouldNotContain(BadQuote);
    }

    [Fact]
    public async Task D2_RerunWithAnswers_AsksNothingAndSendsQuestionSentenceAndAnswerButNoId()
    {
        PointAnswer[] answers =
        [
            Answer(LimitPoint, "500"), Answer(ManagerPoint, "the shift lead"),
            Answer(ContradictionPoint, "14 days"), Answer(DamagedPoint, "send the mail"),
        ];
        var chat = Script(Reply(Yaml("500")));

        var result = await Discovery(chat).DiscoverAsync(Request(Documents, answers, askNewPoints: false));

        result.Outcome.ShouldBe(DiscoveryOutcome.Ready);
        result.OpenPoints.ShouldBeEmpty();
        result.ModelCalls.ShouldBe(1);
        var prompt = Prompt(chat, 0);
        foreach (var answer in answers)
        {
            prompt.ShouldContain(answer.Point.Question);
            prompt.ShouldContain(answer.Text);
            prompt.ShouldNotContain(answer.Point.Id);
            foreach (var place in answer.Point.Places) prompt.ShouldContain(place.Quote);
        }
    }

    [Fact]
    public async Task D3_HumanDecidesAnswer_SendsItsQuestionAndTheEscalateRuleAndIsReadyWithAnEscalateStep()
    {
        var chat = Script(Reply(Yaml(escalate: true)));

        var result = await Discovery(chat).DiscoverAsync(
            Request(Documents, [Answer(LimitPoint, "", humanDecides: true)], askNewPoints: false));

        result.Outcome.ShouldBe(DiscoveryOutcome.Ready);
        var prompt = Prompt(chat, 0);
        prompt.ShouldContain(LimitPoint.Question);
        prompt.ShouldContain("escalate", Case.Insensitive);
    }

    [Fact]
    public async Task D8_AnsweredSentenceAskedAgainWithAnotherQuote_IsDroppedAsAlreadyAnsweredWithoutARetry()
    {
        var again = Gap("sop.md", "Refunds above the limit need approval", "Is the limit 500 or 1000?");
        var chat = Script(Reply(Yaml("500"), again));

        var result = await Discovery(chat).DiscoverAsync(
            Request(Documents, [Answer(LimitPoint, "500")], askNewPoints: false));

        result.Outcome.ShouldBe(DiscoveryOutcome.Ready);
        result.OpenPoints.ShouldBeEmpty();
        result.Dropped.Single().Why.Kind.ShouldBe(DiscoveryProblemKind.AlreadyAnswered);
        result.ModelCalls.ShouldBe(1);
    }

    [Fact]
    public async Task D16_CurlySop_IsFoundByAStraightQuoteOnTheFirstAttempt()
    {
        var chat = Script(Reply(Yaml(), Gap("sop.md", "customer's own message to support - same day", "To whom?")));

        var result = await Discovery(chat).DiscoverAsync(Request([new SourceDocument("sop.md", SopWord)]));

        result.Outcome.ShouldBe(DiscoveryOutcome.NeedsAnswers);
        var point = result.OpenPoints.Single();
        point.Id.ShouldBe(IdWord);
        point.Places.ShouldBe([new SourcePlace("sop.md", WordSentence)]);
        result.ModelCalls.ShouldBe(1);
    }

    // ---- D1b, D1c, D4, D5, D6, D12, D13, D17: negative --------------------------------------------------------

    [Fact]
    public async Task D1b_BadPointRepeated_NeedsAnswersWithTheFourGoodPointsAndTheDropReported()
    {
        var chat = Script(Reply(Yaml(), [.. Planted, BadDraft]), Reply(Yaml(), [.. Planted, BadDraft]));

        var result = await Discovery(chat, attempts: 2).DiscoverAsync(Request(Documents));

        result.Outcome.ShouldBe(DiscoveryOutcome.NeedsAnswers);
        result.OpenPoints.Select(p => p.Id).ShouldBe([IdLimit, IdManager, IdContradiction, IdDamaged]);
        result.Dropped.ShouldAllBe(d => d.Why.Kind == DiscoveryProblemKind.QuoteNotFound);
        result.Dropped.Select(d => d.Draft.Places[0].Quote).Distinct().ShouldBe([BadQuote]);
        result.ModelCalls.ShouldBe(2);
    }

    [Fact]
    public async Task D1c_SecondReplyDoesNotCompile_ReturnsTheFirstReplyAsNeedsAnswersNotFailed()
    {
        var chat = Script(Reply(Yaml(), [.. Planted, BadDraft]), Reply(NoSteps, Planted));

        var result = await Discovery(chat, attempts: 2).DiscoverAsync(Request(Documents));

        result.Outcome.ShouldBe(DiscoveryOutcome.NeedsAnswers);
        result.OpenPoints.Select(p => p.Id).ShouldBe([IdLimit, IdManager, IdContradiction, IdDamaged]);
        result.Yaml.ShouldBe(Yaml());
        result.Dropped.Select(d => d.Draft.Places[0].Quote).Distinct().ShouldBe([BadQuote]);
        result.ModelCalls.ShouldBe(2);
    }

    [Fact]
    public async Task D4_NewValidPointOnEveryCallAfterAnswers_FailsWithAskedAfterAnswersAndNoException()
    {
        var chat = Script(Reply(Yaml(), ManagerDraft), Reply(Yaml(), ManagerDraft));

        var result = await Discovery(chat, attempts: 2).DiscoverAsync(
            Request(Documents, [Answer(LimitPoint, "500")], askNewPoints: false));

        result.Outcome.ShouldBe(DiscoveryOutcome.Failed);
        result.ModelCalls.ShouldBe(2);
        result.Problems.Select(p => p.Kind).ShouldContain(DiscoveryProblemKind.AskedAfterAnswers);
        result.Yaml.ShouldBeNull();
        result.OpenPoints.ShouldBeEmpty();
    }

    [Fact]
    public async Task D5_YamlThatNeverCompiles_FailsWithTheCompilerTextAndNoYamlAndNoPoints()
    {
        var chat = Script(Reply(NoSteps, LimitDraft), Reply(NoSteps, LimitDraft));

        var result = await Discovery(chat, attempts: 2).DiscoverAsync(Request(Documents));

        result.Outcome.ShouldBe(DiscoveryOutcome.Failed);
        result.ModelCalls.ShouldBe(2);
        result.Yaml.ShouldBeNull();
        result.OpenPoints.ShouldBeEmpty();
        var problem = result.Problems.First(p => p.Kind == DiscoveryProblemKind.InvalidYaml);
        problem.Detail.ShouldContain("at least one step");
    }

    [Fact]
    public async Task D6_NoDocumentsOrARepeatedOrBlankName_ThrowsArgumentExceptionWithoutAModelCall()
    {
        var chat = new FakeChatClient();
        var discovery = Discovery(chat);
        DiscoveryRequest[] bad = [Request([]), Request([SopDoc, SopDoc]), Request([new SourceDocument("  ", "text")])];

        foreach (var request in bad)
            await Should.ThrowAsync<ArgumentException>(() => discovery.DiscoverAsync(request));

        chat.RecordedCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task D12_YamlUsesFiveThousandForAnAnswerOfFiveHundred_FailsWithNumberNotInSources()
    {
        var chat = Script(Reply(Yaml("5000")), Reply(Yaml("5000")));

        var result = await Discovery(chat, attempts: 2).DiscoverAsync(
            Request(Documents, [Answer(LimitPoint, "500")], askNewPoints: false));

        result.Outcome.ShouldBe(DiscoveryOutcome.Failed);
        result.ModelCalls.ShouldBe(2);
        result.Problems.Select(p => p.Kind).ShouldContain(DiscoveryProblemKind.NumberNotInSources);
    }

    [Fact]
    public async Task D13_HumanDecidesAnswerAndNoEscalateStep_FailsWithEscalateMissing()
    {
        var chat = Script(Reply(Yaml()), Reply(Yaml()));

        var result = await Discovery(chat, attempts: 2).DiscoverAsync(
            Request(Documents, [Answer(LimitPoint, "", humanDecides: true)], askNewPoints: false));

        result.Outcome.ShouldBe(DiscoveryOutcome.Failed);
        result.ModelCalls.ShouldBe(2);
        result.Problems.Select(p => p.Kind).ShouldContain(DiscoveryProblemKind.EscalateMissing);
    }

    [Fact]
    public async Task D17_ReplyThatFailedTheNumberCheck_IsNeverTheFallback()
    {
        // Reply 1: its only point is malformed (so no point is left) and its YAML invents 750. Reply 2 does not compile.
        var chat = Script(Reply(Yaml("750"), BadDraft), Reply(NoSteps));

        var result = await Discovery(chat, attempts: 2).DiscoverAsync(Request(Documents));

        result.Outcome.ShouldBe(DiscoveryOutcome.Failed);
        result.Yaml.ShouldBeNull();
        result.OpenPoints.ShouldBeEmpty();
        result.ModelCalls.ShouldBe(2);
    }

    [Fact]
    public async Task D18_SignatureText_PointsToTheRulesForOpenPoints()
    {
        var chat = Script(Reply(Yaml()));

        await Discovery(chat).DiscoverAsync(Request(Documents));

        var prompt = Prompt(chat, 0);
        prompt.ShouldNotContain("List every other open point in OpenPoints.");
        prompt.ShouldContain("OpenPoints (only the points the Rules ask for; empty when none is left)");
    }

    [Fact]
    public async Task SignatureText_SaysAStepHasOneBranch()
    {
        var chat = Script(Reply(Yaml()));

        await Discovery(chat).DiscoverAsync(Request(Documents));

        var prompt = Prompt(chat, 0);
        prompt.ShouldContain("A step may be the target of at most one branch");
        prompt.ShouldContain("copy it, one copy per branch");
    }

    // ---- D7, D9, D14: edge ------------------------------------------------------------------------------------

    [Fact]
    public async Task D7_CleanDocuments_AreReadyInOneCallWithTheTraceRead()
    {
        var reply = Reply(Yaml()) with { Trace = ["1: check"] };
        var chat = Script(reply);

        var result = await Discovery(chat).DiscoverAsync(Request(Documents));

        result.Outcome.ShouldBe(DiscoveryOutcome.Ready);
        result.OpenPoints.ShouldBeEmpty();
        result.Yaml.ShouldBe(Yaml());
        result.ModelCalls.ShouldBe(1);
        var line = result.Trace.Single();
        line.Step.ShouldBe("1");
        line.StepIds.ShouldBe(["check"]);
    }

    [Fact]
    public async Task D9_AnswerWhoseSentenceIsGone_IsNotInThePrompt()
    {
        var edited = new SourceDocument("sop.md", "1. The manager approves the refund.\n2. Refunds are paid within 30 days.");
        var gone = Answer(LimitPoint, "limit 500 euro");
        var chat = Script(Reply(Yaml()));

        var result = await Discovery(chat).DiscoverAsync(Request([edited, ApiDoc], [gone], askNewPoints: false));

        result.Outcome.ShouldBe(DiscoveryOutcome.Ready);
        var prompt = Prompt(chat, 0);
        prompt.ShouldNotContain("limit 500 euro");
        prompt.ShouldNotContain(LimitPoint.Question);
        prompt.ShouldNotContain("Refunds above the limit need approval");
    }

    [Fact]
    public async Task D14_InventedNumberInTheDraftOfANeedsAnswersReply_IsNotCheckedAndNotRetried()
    {
        var chat = Script(Reply(Yaml("750"), LimitDraft));

        var result = await Discovery(chat).DiscoverAsync(Request(Documents));

        result.Outcome.ShouldBe(DiscoveryOutcome.NeedsAnswers);
        result.OpenPoints.Single().Id.ShouldBe(IdLimit);
        result.ModelCalls.ShouldBe(1);
    }

    // ---- Retry shows the model its own reply ------------------------------------------------------------------

    const string WholeYamlAsk = "whole corrected YAML";

    [Fact]
    public async Task A_retry_shows_the_model_its_previous_reply()
    {
        var chat = Script(Reply(NoSteps + "# first-reply-marker\n"), Reply(Yaml()));

        await Discovery(chat).DiscoverAsync(Request(Documents));

        Prompt(chat, 0).ShouldNotContain("first-reply-marker");
        var retry = Prompt(chat, 1);
        retry.ShouldContain("first-reply-marker");
        retry.ShouldContain(WholeYamlAsk);
        retry.ShouldContain("at least one step");
    }

    [Fact]
    public async Task A_third_attempt_carries_only_the_newest_reply()
    {
        var chat = Script(
            Reply(NoSteps + "# first-reply-marker\n"), Reply(NoSteps + "# second-reply-marker\n"), Reply(Yaml()));

        await Discovery(chat).DiscoverAsync(Request(Documents));

        var third = Prompt(chat, 2);
        third.ShouldContain("second-reply-marker");
        third.ShouldNotContain("first-reply-marker");
        third.Split(WholeYamlAsk).Length.ShouldBe(2);
    }

    // ---- D10, D11, D15: corner --------------------------------------------------------------------------------

    [Fact]
    public async Task D10_TokenCancelledDuringTheLoop_LeavesAsOperationCanceledAndGivesNoFailedResult()
    {
        using var cts = new CancellationTokenSource();
        var discovery = Discovery(new CancellingChat(cts));

        await Should.ThrowAsync<OperationCanceledException>(() => discovery.DiscoverAsync(Request(Documents), cts.Token));
    }

    [Fact]
    public async Task D11_InvalidYamlAndABadPointInOneReply_CostOneRetryWithBothReasonsAndNoPointLost()
    {
        var chat = Script(Reply(NoSteps, LimitDraft, BadDraft), Reply(Yaml(), LimitDraft, ManagerDraft));

        var result = await Discovery(chat).DiscoverAsync(Request(Documents));

        result.Outcome.ShouldBe(DiscoveryOutcome.NeedsAnswers);
        result.OpenPoints.Select(p => p.Id).ShouldBe([IdLimit, IdManager]);
        result.ModelCalls.ShouldBe(2);
        var retry = Prompt(chat, 1);
        retry.ShouldContain("at least one step");
        retry.ShouldContain(BadQuote);
    }

    [Fact]
    public async Task D15_NormalizeThatThrows_LeavesTheExceptionAndIsNotRetried()
    {
        var chat = Script(Reply(Yaml()), Reply(Yaml()));
        var discovery = Discovery(chat, normalize: _ => throw new InvalidOperationException("normalize failed"));

        await Should.ThrowAsync<InvalidOperationException>(() => discovery.DiscoverAsync(Request(Documents)));

        chat.RecordedCalls.Count.ShouldBe(1);
    }

    // A chat client that cancels the caller's token on its first call, as a person pressing stop would.
    sealed class CancellingChat(CancellationTokenSource cts) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "never read")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
