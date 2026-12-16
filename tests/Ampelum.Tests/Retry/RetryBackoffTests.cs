using SignalGrid.Ampelum.Hooks;
using SignalGrid.Ampelum.Retry;
using Shouldly;
using Xunit;

namespace Ampelum.Tests.Retry;

public sealed class RetryBackoffTests
{
    static readonly TimeSpan Base = TimeSpan.FromMilliseconds(100);
    static readonly TimeSpan Max = TimeSpan.FromMilliseconds(1000);

    [Fact]
    public void The_first_attempt_gives_the_base_plus_jitter_below_the_base()
    {
        var delay = RetryBackoff.Delay(1, Base, Max, new Random(1));

        delay.ShouldBeGreaterThanOrEqualTo(Base);
        delay.ShouldBeLessThan(Base * 2);
        // the jitter is a whole number of ms drawn as Next(0, baseMs)
        delay.ShouldBe(TimeSpan.FromMilliseconds(100 + new Random(1).Next(0, 100)));
    }

    [Fact]
    public void Each_next_attempt_doubles_until_the_cap()
    {
        long[] floors = [100, 200, 400, 800, 1000, 1000];
        var mirror = new Random(7);
        var rng = new Random(7);

        for (int attempt = 1; attempt <= floors.Length; attempt++)
        {
            var delay = RetryBackoff.Delay(attempt, Base, Max, rng);

            delay.ShouldBe(TimeSpan.FromMilliseconds(floors[attempt - 1] + mirror.Next(0, 100)));
            delay.TotalMilliseconds.ShouldBeGreaterThanOrEqualTo(floors[attempt - 1]);
            delay.TotalMilliseconds.ShouldBeLessThan(floors[attempt - 1] + 100);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void An_attempt_below_1_throws(int attempt)
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => RetryBackoff.Delay(attempt, Base, Max, new Random(1)));
    }

    [Fact]
    public void A_huge_attempt_gives_the_cap_plus_jitter()
    {
        var delay = RetryBackoff.Delay(int.MaxValue, Base, Max, new Random(3));

        delay.ShouldBeGreaterThanOrEqualTo(Max);
        delay.ShouldBeLessThan(Max + Base);
        delay.ShouldBe(TimeSpan.FromMilliseconds(1000 + new Random(3).Next(0, 100)));
    }

    [Fact]
    public void The_same_seed_gives_the_same_series()
    {
        var a = new Random(42);
        var b = new Random(42);

        // attempts 1 to 8 run across the doubling and past the cap at attempt 5
        for (int attempt = 1; attempt <= 8; attempt++)
            RetryBackoff.Delay(attempt, Base, Max, a).ShouldBe(RetryBackoff.Delay(attempt, Base, Max, b));
    }

    [Fact]
    public async Task RetryHook_next_delay_ms_equals_the_functions_value_for_the_same_seed()
    {
        var baseDelay = TimeSpan.FromMilliseconds(100);
        var maxDelay = TimeSpan.FromMilliseconds(300); // attempt 3 reaches the cap
        var hook = new RetryHook(maxAttempts: 10, baseDelay: baseDelay, maxDelay: maxDelay, rng: new Random(9));
        var mirror = new Random(9);
        var ctx = new HookContext { ModuleName = "Predict", Inputs = new Dictionary<string, object?>() };

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            await hook.OnErrorAsync(ctx, new Exception("boom"), TestContext.Current.CancellationToken);

            long expected = (long)RetryBackoff.Delay(attempt, baseDelay, maxDelay, mirror).TotalMilliseconds;
            Convert.ToInt64(ctx.Metadata["retry.next_delay_ms"]).ShouldBe(expected);
        }
    }
}
