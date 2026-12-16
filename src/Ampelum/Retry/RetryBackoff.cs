namespace SignalGrid.Ampelum.Retry;

/// <summary>
/// The wait before a retry: doubles with each failed try, is capped, and carries a whole-millisecond jitter.
/// </summary>
public static class RetryBackoff
{
    /// <summary>
    /// Returns the wait before the next try: <paramref name="baseDelay"/> doubled once per earlier failed try,
    /// capped at <paramref name="maxDelay"/>, plus an integer jitter of 0 up to (not including) the base in ms.
    /// </summary>
    /// <param name="attempt">The number of the failed try, starting at 1 for the first failure.</param>
    /// <param name="baseDelay">The wait after the first failure, before jitter.</param>
    /// <param name="maxDelay">The cap for the doubled wait, before jitter.</param>
    /// <param name="rng">The source of the jitter; <see cref="Random.Shared"/> when null. <see cref="Random"/> is not thread-safe, so a caller that shares one instance locks around the call.</param>
    /// <returns>The wait in whole milliseconds, at most <see cref="int.MaxValue"/> ms.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="attempt"/> is below 1.</exception>
    public static TimeSpan Delay(int attempt, TimeSpan baseDelay, TimeSpan maxDelay, Random? rng = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        rng ??= Random.Shared;

        long baseMs = (long)baseDelay.TotalMilliseconds;
        long maxMs = (long)maxDelay.TotalMilliseconds;
        long shifted = baseMs;
        for (int i = 1; i < attempt && shifted < maxMs; i++) shifted *= 2;
        if (shifted > maxMs) shifted = maxMs;
        int jitter = rng.Next(0, (int)Math.Max(1, baseMs));
        int total = (int)Math.Min(int.MaxValue, shifted + jitter);
        return TimeSpan.FromMilliseconds(total);
    }
}
