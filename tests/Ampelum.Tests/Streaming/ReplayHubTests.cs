using Shouldly;
using SignalGrid.Ampelum.Streaming;
using Xunit;

namespace Ampelum.Tests.Streaming;

public sealed class ReplayHubTests
{
    private sealed record Item(long Seq, int N = 0);

    // A cancel racing a publish is a timing race, so the cancel test repeats it; 50 rounds gave the lock check enough chances to fail without the lock.
    private const int Rounds = 50;

    // The publisher signals after this many publishes, so the cancel always lands while it is still publishing.
    private const int PublishesBeforeCancel = 10;

    // Marks the last item, so the steady subscriber knows when to stop reading.
    private const int EndMarker = -1;

    // A hang fails the test instead of blocking the run.
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

    private static async Task<List<Item>> ReadAsync(IAsyncEnumerable<Item> stream, int count, CancellationToken ct)
    {
        var items = new List<Item>();
        await foreach (var item in stream.WithCancellation(ct))
        {
            items.Add(item);
            if (items.Count == count)
            {
                break;
            }
        }

        return items;
    }

    private static void Publish(ReplayHub<Item> hub, int count, int from = 1)
    {
        for (var i = 0; i < count; i++)
        {
            var n = from + i;
            hub.Publish(seq => new Item(seq, n));
        }
    }

    [Fact]
    public async Task A_late_subscriber_gets_the_history_then_live_items_in_seq_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = new ReplayHub<Item>();
        Publish(hub, 3);

        var reading = ReadAsync(hub.SubscribeAsync(ct), 5, ct);
        Publish(hub, 2, from: 4);
        var items = await reading;

        items.Select(e => e.Seq).ShouldBe([1L, 2, 3, 4, 5]);
        items.Select(e => e.N).ShouldBe([1, 2, 3, 4, 5]);
        hub.History.Count.ShouldBe(5);
    }

    [Fact]
    public async Task Two_subscribers_both_get_everything()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = new ReplayHub<Item>();
        var first = ReadAsync(hub.SubscribeAsync(ct), 4, ct);
        var second = ReadAsync(hub.SubscribeAsync(ct), 4, ct);
        Publish(hub, 4);

        (await first).Select(e => e.Seq).ShouldBe([1L, 2, 3, 4]);
        (await second).Select(e => e.Seq).ShouldBe([1L, 2, 3, 4]);
    }

    [Fact]
    public async Task Cancelling_one_subscriber_does_not_block_publish_or_the_other_subscriber()
    {
        var ct = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(HangTimeout);
        for (var round = 0; round < Rounds; round++)
        {
            var hub = new ReplayHub<Item>();
            using var cancelFirst = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            hub.Publish(seq => new Item(seq));

            var steady = Task.Run(async () =>
            {
                var items = new List<Item>();
                await foreach (var item in hub.SubscribeAsync(deadline.Token))
                {
                    if (item.N == EndMarker)
                    {
                        break;
                    }

                    items.Add(item);
                }

                return items;
            }, deadline.Token);
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var leaving = Task.Run(async () =>
            {
                try
                {
                    await foreach (var _ in hub.SubscribeAsync(cancelFirst.Token))
                    {
                        seen.TrySetResult();
                    }
                }
                catch (OperationCanceledException)
                {
                    // The subscriber leaves by cancelling; that is what the test is about.
                }
            }, deadline.Token);
            await seen.Task.WaitAsync(deadline.Token);

            // The publisher keeps publishing until the cancelled subscriber has left, so the cancel overlaps the publishes.
            var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var publisher = Task.Run(() =>
            {
                Publish(hub, PublishesBeforeCancel);
                publishing.SetResult();
                while (!leaving.IsCompleted)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    hub.Publish(seq => new Item(seq));
                }

                hub.Publish(seq => new Item(seq, EndMarker));
            }, deadline.Token);
            await publishing.Task.WaitAsync(deadline.Token);
            await cancelFirst.CancelAsync();
            await leaving;
            await publisher;

            var received = await steady;
            received.Select(e => e.Seq).ShouldBe(Enumerable.Range(1, received.Count).Select(i => (long)i));
            received.ShouldBe(hub.History.SkipLast(1));
            hub.SubscriberCount.ShouldBe(0);
        }
    }

    // Design: a cancelled reader must leave at its next item even when its queue is never empty (a hot publisher). Waiting for a
    // real publisher to outrun the reader is a race, so the test builds that state directly and with no timing: the reader is
    // parked inside the live loop after one item, a bounded backlog is queued behind it, then the token is cancelled. The next
    // read must throw at once. Without the per-item check the reader hands out the whole backlog first, which is the same
    // defect a hot publisher causes (the queue never drains, so the cancel is never seen), but the backlog is bounded, so the
    // failing run ends in milliseconds instead of waiting on a deadline. The 2 s limit only turns a hang into a failure.
    [Fact]
    public async Task A_cancelled_subscriber_with_a_backlog_leaves_at_its_next_item()
    {
        const int backlog = 10_000;
        var ct = TestContext.Current.CancellationToken;
        var hub = new ReplayHub<Item>();
        using var cancelFirst = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var reader = hub.SubscribeAsync(cancelFirst.Token).GetAsyncEnumerator(cancelFirst.Token);

        // The first read registers the subscriber before it waits, so the item below is queued for it.
        var firstRead = reader.MoveNextAsync();
        hub.SubscriberCount.ShouldBe(1);
        hub.Publish(seq => new Item(seq));
        (await firstRead).ShouldBeTrue();

        // The reader now sits at a yield inside the live loop with an empty queue; the backlog lands behind it.
        Publish(hub, backlog);
        await cancelFirst.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await reader.MoveNextAsync())
            .WaitAsync(TimeSpan.FromSeconds(2), ct);
    }

    [Fact]
    public void Publish_with_a_null_make_throws_ArgumentNullException()
    {
        var hub = new ReplayHub<Item>();

        Should.Throw<ArgumentNullException>(() => hub.Publish(null!));
        hub.History.ShouldBeEmpty();
    }

    [Fact]
    public void A_make_that_throws_stores_nothing_gives_that_exception_and_the_next_publish_works()
    {
        var hub = new ReplayHub<Item>();
        var failure = new InvalidOperationException("make failed");

        Should.Throw<InvalidOperationException>(() => hub.Publish(_ => throw failure)).ShouldBeSameAs(failure);
        hub.History.ShouldBeEmpty();

        var next = hub.Publish(seq => new Item(seq));

        // The number taken by the failed call is skipped.
        next.Seq.ShouldBe(2);
        hub.History.ShouldBe([next]);
    }

    [Fact]
    public async Task A_subscriber_whose_token_is_cancelled_before_the_first_read_gets_OperationCanceledException_and_is_not_counted()
    {
        var hub = new ReplayHub<Item>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in hub.SubscribeAsync(cancelled.Token))
            {
                // Nothing is expected to arrive.
            }
        });

        hub.SubscriberCount.ShouldBe(0);
    }

    [Fact]
    public async Task Reset_keeps_a_live_subscriber_and_restarts_the_numbering_at_1()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = new ReplayHub<Item>();
        var live = ReadAsync(hub.SubscribeAsync(ct), 3, ct);
        Publish(hub, 2);

        hub.Reset();
        hub.History.ShouldBeEmpty();
        hub.SubscriberCount.ShouldBe(1);
        hub.Publish(seq => new Item(seq));

        (await live).Select(e => e.Seq).ShouldBe([1L, 2, 1]);
        var late = await ReadAsync(hub.SubscribeAsync(ct), 1, ct);
        late.Select(e => e.Seq).ShouldBe([1L]);
        hub.History.Count.ShouldBe(1);
    }

    [Fact]
    public void Forward_adds_an_item_unchanged_and_takes_no_number()
    {
        var hub = new ReplayHub<Item>();
        var foreign = new Item(99);

        hub.Forward(foreign);
        var own = hub.Publish(seq => new Item(seq));

        own.Seq.ShouldBe(1);
        hub.History.ShouldBe([foreign, own]);
    }

    [Fact]
    public async Task Leaving_the_loop_removes_the_subscriber()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = new ReplayHub<Item>();
        Publish(hub, 3);

        var items = await ReadAsync(hub.SubscribeAsync(ct), 2, ct);

        items.Count.ShouldBe(2);
        hub.SubscriberCount.ShouldBe(0);
    }

    [Fact]
    public async Task Subscribing_while_four_threads_publish_gives_every_item_once_in_history_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = new ReplayHub<Item>();
        const int threads = 4;
        const int perThread = 250;
        using var go = new ManualResetEventSlim();
        var publishers = Enumerable.Range(0, threads)
            .Select(_ => Task.Run(() =>
            {
                go.Wait(ct);
                Publish(hub, perThread);
            }, ct))
            .ToArray();

        go.Set();
        var reading = ReadAsync(hub.SubscribeAsync(ct), threads * perThread, ct);
        await Task.WhenAll(publishers);
        var items = await reading;

        items.Select(e => e.Seq).ShouldBe(Enumerable.Range(1, threads * perThread).Select(i => (long)i));
        items.ShouldBe(hub.History);
    }
}
