namespace SignalGrid.Ampelum.Retry;

/// <summary>
/// Progress option of <see cref="RetryModule{TOut}"/>: after each failed attempt the module reads a score,
/// keeps the count of attempts without improvement and stops at <paramref name="Patience"/>.
/// </summary>
/// <param name="Score">Reads the score of the attempt that just failed from the caller's state. Higher is better. Called once per failed attempt, never on success.</param>
/// <param name="Patience">Attempts without a strictly higher score after which the run stops. Must be >= 1.</param>
/// <param name="OnBest">Called at once when an attempt sets a new best score, so the caller can keep that attempt's draft.</param>
public sealed record RetryProgress(Func<double> Score, int Patience, Action? OnBest = null);

/// <summary>Why a run of <see cref="RetryModule{TOut}"/> with a <see cref="RetryProgress"/> ended.</summary>
public enum RetryStopReason
{
    /// <summary>The program delegate returned a result.</summary>
    Succeeded,

    /// <summary>The patience count of attempts without a higher score was reached.</summary>
    NoProgress,
}

/// <summary>State of a run of <see cref="RetryModule{TOut}"/>, updated after every attempt.</summary>
/// <param name="BestAttempt">Index of the attempt with the best score, or -1 when no score was read.</param>
/// <param name="BestScore">Best score so far, or NaN when no score was read.</param>
/// <param name="StopReason">Why the run ended, or null while it runs or when it ended on an explicit attempt limit.</param>
/// <param name="AttemptsUsed">Attempts finished so far.</param>
public sealed record RetryProgressReport(int BestAttempt, double BestScore, RetryStopReason? StopReason, int AttemptsUsed);
