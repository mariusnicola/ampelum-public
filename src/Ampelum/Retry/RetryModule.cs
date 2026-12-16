using System.Diagnostics;
using SignalGrid.Ampelum.Exceptions;

namespace SignalGrid.Ampelum.Retry;

/// <summary>
/// Wraps a program delegate. On <see cref="AssertionFailedException"/> or <see cref="SuggestionException"/>,
/// retries up to <c>maxAttempts - 1</c> additional times, accumulating suggestion text into a feedback
/// list passed into each subsequent attempt.
/// </summary>
/// <remarks>
/// <b>Scope limit (Â§5.2.3):</b> this module does NOT implement upstream backtracking â€”
/// individual sub-modules inside the program delegate are NOT re-run independently. The entire
/// delegate is re-invoked as a whole. See spec Â§5.2.3 for rationale.
/// </remarks>
/// <typeparam name="TOut">The return type of the wrapped program delegate.</typeparam>
public sealed class RetryModule<TOut>
{
    readonly Func<IReadOnlyList<string>, CancellationToken, Task<TOut>> _program;
    readonly int _maxAttempts;
    readonly RetryProgress? _progress;

    /// <summary>
    /// State of the current or last run, updated after every attempt; readable inside the program delegate.
    /// Null before the first attempt has finished.
    /// </summary>
    public RetryProgressReport? Progress { get; private set; }

    /// <summary>
    /// Initializes a new <see cref="RetryModule{TOut}"/>.
    /// </summary>
    /// <param name="program">The delegate to invoke on each attempt. Receives accumulated feedback strings and a cancellation token.</param>
    /// <param name="maxAttempts">Maximum number of invocations. Must be >= 1. Default is 3.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="program"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maxAttempts"/> is less than 1.</exception>
    public RetryModule(
        Func<IReadOnlyList<string>, CancellationToken, Task<TOut>> program,
        int maxAttempts = 3)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts), "must be >= 1");
        _program = program;
        _maxAttempts = maxAttempts;
    }

    /// <summary>
    /// Initializes a new <see cref="RetryModule{TOut}"/> that stops on lack of progress instead of a count.
    /// </summary>
    /// <param name="program">The delegate to invoke on each attempt. Receives accumulated feedback strings and a cancellation token.</param>
    /// <param name="progress">Score, patience and best-draft callback. See <see cref="RetryProgress"/>.</param>
    /// <param name="maxAttempts">Optional limit of invocations. Must be >= 1. Null means no count limit.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="program"/>, <paramref name="progress"/> or its Score is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when Patience or <paramref name="maxAttempts"/> is less than 1.</exception>
    public RetryModule(
        Func<IReadOnlyList<string>, CancellationToken, Task<TOut>> program,
        RetryProgress progress,
        int? maxAttempts = null)
        : this(program, maxAttempts ?? int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(progress.Score);
        if (progress.Patience < 1) throw new ArgumentOutOfRangeException(nameof(progress), "Patience must be >= 1");
        _progress = progress;
    }

    /// <summary>
    /// Executes the wrapped program, retrying on <see cref="AssertionFailedException"/> or <see cref="SuggestionException"/>
    /// up to the configured maximum number of attempts.
    /// </summary>
    /// <param name="ct">Cancellation token propagated to each attempt.</param>
    /// <returns>The first successful result from the program delegate.</returns>
    /// <exception cref="AssertionFailedException">Propagated after all attempts are exhausted.</exception>
    /// <exception cref="SuggestionException">Propagated after all attempts are exhausted.</exception>
    public async Task<TOut> ForwardAsync(CancellationToken ct = default)
    {
        var feedback = new List<string>();
        Exception? last = null;
        var bestAttempt = -1;
        var bestScore = double.NaN;
        var withoutImprovement = 0;
        Progress = null;
        for (var attempt = 0; attempt < _maxAttempts; attempt++)
        {
            using var activity = Diagnostics.Source.StartActivity("SignalGrid.Ampelum.retry.attempt");
            activity?.SetTag("retry.attempt_index", attempt);

            Diagnostics.RetryAttempts.Add(1);

            try
            {
                var result = await _program(feedback, ct).ConfigureAwait(false);
                Diagnostics.RetrySucceededOnAttempt.Record(attempt);
                if (_progress is not null)
                    Progress = new RetryProgressReport(bestAttempt, bestScore, RetryStopReason.Succeeded, attempt + 1);
                return MergeAttemptIndex(result, attempt);
            }
            catch (AssertionFailedException ex)
            {
                activity?.SetTag("retry.reason", "assertion");
                last = ex;
                feedback.Add($"## Feedback from previous attempt (attempt {attempt + 1})\n{ex.Message}");
            }
            catch (SuggestionException ex)
            {
                activity?.SetTag("retry.reason", "suggestion");
                last = ex;
                feedback.Add($"## Feedback from previous attempt (attempt {attempt + 1})\n{ex.Suggestion}");
            }

            if (_progress is null) continue;
            var score = _progress.Score();
            var improved = bestAttempt < 0 || score > bestScore;
            if (improved) { bestAttempt = attempt; bestScore = score; withoutImprovement = 0; }
            else withoutImprovement++;
            var stop = withoutImprovement >= _progress.Patience;
            Progress = new RetryProgressReport(bestAttempt, bestScore, stop ? RetryStopReason.NoProgress : null, attempt + 1);
            if (improved) _progress.OnBest?.Invoke();
            if (stop) break;
        }
        // All attempts exhausted â€” the last exception is assertion/suggestion.
        throw last!;
    }

    static TOut MergeAttemptIndex(TOut result, int attempt)
    {
        // If TOut is Prediction<T>, merge the attempt index into Trace.Metadata.
        if (result is null) return result!;
        var type = result.GetType();
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Prediction<>)) return result;

        var traceProp = type.GetProperty("Trace")!;
        var trace = (TraceRecord)traceProp.GetValue(result)!;
        var newMeta = new Dictionary<string, object?>(trace.Metadata)
        {
            [TraceKeys.RetryAttempt] = attempt,
        };
        var newTrace = trace with { Metadata = newMeta };
        // Use the record's generated Clone + init on Trace via `with`; requires reflection on the
        // generic Prediction<T> record's `with` clone method.
        var clonedResult = typeof(RetryModule<TOut>)
            .GetMethod(nameof(CloneWithTrace), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(type.GetGenericArguments()[0])
            .Invoke(null, new object?[] { result, newTrace });
        return (TOut)clonedResult!;
    }

    static Prediction<T> CloneWithTrace<T>(Prediction<T> p, TraceRecord newTrace) =>
        p with { Trace = newTrace };
}

/// <summary>Extension methods for building a <see cref="RetryModule{TOut}"/> from a program delegate.</summary>
public static class RetryModuleExtensions
{
    /// <summary>Builds a feedback-aware retry wrapper: the delegate receives accumulated feedback strings.</summary>
    public static RetryModule<TOut> WithRetry<TOut>(
        this Func<IReadOnlyList<string>, CancellationToken, Task<TOut>> program,
        int maxAttempts = 3) =>
        new(program, maxAttempts);

    /// <summary>Builds a feedback-free retry wrapper: the delegate ignores feedback.</summary>
    public static RetryModule<TOut> WithRetry<TOut>(
        this Func<CancellationToken, Task<TOut>> program,
        int maxAttempts = 3) =>
        new((_, ct) => program(ct), maxAttempts);
}
