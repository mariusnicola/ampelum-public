using System.Threading;
using System.Threading.Tasks;
using SignalGrid.Ampelum.Exceptions;
using SignalGrid.Ampelum.Retry;
using Shouldly;
using Xunit;

public sealed class RetryProgressTests
{
    // Returns the given scores one per call; a call past the end fails the test.
    static Func<double> Sequence(List<double> calls, params double[] scores) => () =>
    {
        calls.Add(0);
        if (calls.Count > scores.Length) throw new InvalidOperationException("Score called more often than expected");
        return scores[calls.Count - 1];
    };

    [Fact]
    public async Task FailsTwiceWithRisingScores_ThenPasses_ReturnsResult_ReasonSucceeded_ScoreNotCalledOnSuccess()
    {
        var calls = new List<double>();
        int count = 0;
        var module = new RetryModule<int>(
            (_, _) =>
            {
                count++;
                if (count < 3) throw new AssertionFailedException($"fail-{count}");
                return Task.FromResult(42);
            },
            new RetryProgress(Sequence(calls, 1, 2), Patience: 3));

        var result = await module.ForwardAsync(TestContext.Current.CancellationToken);

        result.ShouldBe(42);
        count.ShouldBe(3);
        calls.Count.ShouldBe(2);
        module.Progress.ShouldNotBeNull();
        module.Progress!.StopReason.ShouldBe(RetryStopReason.Succeeded);
        module.Progress.AttemptsUsed.ShouldBe(3);
        module.Progress.BestAttempt.ShouldBe(1);
        module.Progress.BestScore.ShouldBe(2);
    }

    [Fact]
    public async Task EqualScores_Patience3_StopsAfter4Attempts_NoProgress_BestAttempt0_ThrowsLastException()
    {
        int count = 0;
        var module = new RetryModule<int>(
            (_, _) => { count++; throw new AssertionFailedException($"attempt-{count - 1}"); },
            new RetryProgress(() => 1.0, Patience: 3));

        var ex = await Should.ThrowAsync<AssertionFailedException>(
            () => module.ForwardAsync(TestContext.Current.CancellationToken));

        count.ShouldBe(4);
        ex.Message.ShouldBe("attempt-3");
        module.Progress.ShouldNotBeNull();
        module.Progress!.StopReason.ShouldBe(RetryStopReason.NoProgress);
        module.Progress.BestAttempt.ShouldBe(0);
        module.Progress.AttemptsUsed.ShouldBe(4);
    }

    [Fact]
    public async Task EqualScores_Patience1_StopsAfter2Attempts_NoProgress()
    {
        int count = 0;
        var module = new RetryModule<int>(
            (_, _) => { count++; throw new SuggestionException("hint"); },
            new RetryProgress(() => 1.0, Patience: 1));

        await Should.ThrowAsync<SuggestionException>(
            () => module.ForwardAsync(TestContext.Current.CancellationToken));

        count.ShouldBe(2);
        module.Progress!.StopReason.ShouldBe(RetryStopReason.NoProgress);
        module.Progress.AttemptsUsed.ShouldBe(2);
    }

    [Fact]
    public async Task OnBest_RunsAfterTheAttemptThatSetTheBest_BeforeTheNextAttemptStarts()
    {
        var events = new List<string>();
        int count = 0;
        var calls = new List<double>();
        var score = Sequence(calls, 1, 2);
        var module = new RetryModule<int>(
            (_, _) =>
            {
                events.Add($"attempt-{count}");
                count++;
                if (count < 3) throw new AssertionFailedException("fail");
                return Task.FromResult(1);
            },
            new RetryProgress(
                () => { events.Add("score"); return score(); },
                Patience: 3,
                OnBest: () => events.Add("best")));

        await module.ForwardAsync(TestContext.Current.CancellationToken);

        events.ShouldBe(new[]
        {
            "attempt-0", "score", "best",
            "attempt-1", "score", "best",
            "attempt-2",
        });
    }

    [Fact]
    public async Task OnBest_NextAttemptReadsTheDraftTheCallerCopied_WorseDraftDoesNotReplaceIt()
    {
        string draft = "";
        string best = "";
        var seenAtStart = new List<string>();
        var scores = new Queue<double>(new[] { 5.0, 1.0 });
        int count = 0;
        var module = new RetryModule<int>(
            (_, _) =>
            {
                seenAtStart.Add(best);
                draft = $"draft-{count}";
                count++;
                if (count < 3) throw new AssertionFailedException("fail");
                return Task.FromResult(1);
            },
            new RetryProgress(
                () => scores.Dequeue(),
                Patience: 3,
                OnBest: () => best = draft));

        await module.ForwardAsync(TestContext.Current.CancellationToken);

        // Attempt 0 scored 5 (best, copied). Attempt 1 started with it and scored 1 (worse, not copied).
        // Attempt 2 starts with the draft of attempt 0 still held.
        seenAtStart.ShouldBe(new[] { "", "draft-0", "draft-0" });
        best.ShouldBe("draft-0");
    }

    [Fact]
    public async Task SmallStepImprovement_For12Attempts_NoCountStopsIt()
    {
        int count = 0;
        int attemptScores = 0;
        var module = new RetryModule<int>(
            (_, _) =>
            {
                count++;
                if (count <= 12) throw new AssertionFailedException("fail");
                return Task.FromResult(7);
            },
            new RetryProgress(() => 0.001 * attemptScores++, Patience: 2));

        var result = await module.ForwardAsync(TestContext.Current.CancellationToken);

        result.ShouldBe(7);
        count.ShouldBe(13);
        module.Progress!.StopReason.ShouldBe(RetryStopReason.Succeeded);
        module.Progress.BestAttempt.ShouldBe(11);
    }

    [Fact]
    public async Task FirstScore_AlwaysCountsAsTheBest_EvenWhenNegative()
    {
        int bestCalls = 0;
        var module = new RetryModule<int>(
            (_, _) => throw new AssertionFailedException("fail"),
            new RetryProgress(() => -100.0, Patience: 1, OnBest: () => bestCalls++));

        await Should.ThrowAsync<AssertionFailedException>(
            () => module.ForwardAsync(TestContext.Current.CancellationToken));

        bestCalls.ShouldBe(1);
        module.Progress!.BestAttempt.ShouldBe(0);
        module.Progress.BestScore.ShouldBe(-100.0);
    }

    [Fact]
    public async Task ExplicitMaxAttempts_EndsTheRun_AttemptsUsedReported()
    {
        int count = 0;
        int attemptScores = 0;
        var module = new RetryModule<int>(
            (_, _) => { count++; throw new AssertionFailedException($"attempt-{count - 1}"); },
            new RetryProgress(() => attemptScores++, Patience: 10),
            maxAttempts: 5);

        var ex = await Should.ThrowAsync<AssertionFailedException>(
            () => module.ForwardAsync(TestContext.Current.CancellationToken));

        count.ShouldBe(5);
        ex.Message.ShouldBe("attempt-4");
        module.Progress!.AttemptsUsed.ShouldBe(5);
    }

    [Fact]
    public async Task CancellationToken_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var module = new RetryModule<int>(
            (_, t) => { t.ThrowIfCancellationRequested(); return Task.FromResult(1); },
            new RetryProgress(() => 1.0, Patience: 3));

        await Should.ThrowAsync<OperationCanceledException>(() => module.ForwardAsync(cts.Token));
    }

    [Fact]
    public async Task ScoreThatThrows_Propagates()
    {
        var module = new RetryModule<int>(
            (_, _) => throw new AssertionFailedException("fail"),
            new RetryProgress(() => throw new InvalidOperationException("score broke"), Patience: 3));

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => module.ForwardAsync(TestContext.Current.CancellationToken));

        ex.Message.ShouldBe("score broke");
    }

    [Fact]
    public async Task Progress_IsReadableInsideTheDelegate()
    {
        RetryModule<int>? module = null;
        double? bestSeen = null;
        int? attemptsSeen = null;
        int count = 0;
        var scores = new Queue<double>(new[] { 3.0, 4.0 });
        module = new RetryModule<int>(
            (_, _) =>
            {
                count++;
                if (count == 3)
                {
                    bestSeen = module!.Progress!.BestScore;
                    attemptsSeen = module.Progress.AttemptsUsed;
                    return Task.FromResult(1);
                }
                throw new AssertionFailedException("fail");
            },
            new RetryProgress(() => scores.Dequeue(), Patience: 3));

        await module.ForwardAsync(TestContext.Current.CancellationToken);

        bestSeen.ShouldBe(4.0);
        attemptsSeen.ShouldBe(2);
    }

    [Fact]
    public void Constructor_PatienceBelow1_Throws()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new RetryModule<int>(
                (_, _) => Task.FromResult(1),
                new RetryProgress(() => 1.0, Patience: 0)));
    }

    [Fact]
    public void Constructor_NullProgram_Throws()
    {
        Should.Throw<ArgumentNullException>(() =>
            new RetryModule<int>(null!, new RetryProgress(() => 1.0, Patience: 3)));
    }

    [Fact]
    public void Constructor_NullScore_Throws()
    {
        Should.Throw<ArgumentNullException>(() =>
            new RetryModule<int>(
                (_, _) => Task.FromResult(1),
                new RetryProgress(null!, Patience: 3)));
    }

    [Fact]
    public async Task OldConstructor_StillStopsAt3Attempts_ByDefault()
    {
        int count = 0;
        var module = new RetryModule<int>(
            (_, _) => { count++; throw new AssertionFailedException("fail"); });

        await Should.ThrowAsync<AssertionFailedException>(
            () => module.ForwardAsync(TestContext.Current.CancellationToken));

        count.ShouldBe(3);
    }
}
