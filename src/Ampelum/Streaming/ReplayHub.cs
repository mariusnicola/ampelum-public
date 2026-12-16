using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace SignalGrid.Ampelum.Streaming;

/// <summary>
/// Keeps every item in order and fans each out to its subscribers. A subscriber gets the history first, then live items,
/// through its own unbounded channel, so a slow or cancelled subscriber never holds up <see cref="Publish"/>.
/// </summary>
/// <remarks>
/// History and each subscriber queue are unbounded, nothing is persisted, and the stream never completes by itself.
/// The hub works in one process. It is safe to call from any thread.
/// </remarks>
/// <typeparam name="T">The item. The hub gives it its number through <see cref="Publish"/> and otherwise does not look at it.</typeparam>
public sealed class ReplayHub<T>
{
    private readonly object _gate = new();
    private readonly List<T> _history = [];
    private readonly List<Channel<T>> _subscribers = [];
    private long _seq;

    /// <summary>A snapshot of every item added so far.</summary>
    public IReadOnlyList<T> History
    {
        get
        {
            lock (_gate)
            {
                return _history.ToArray();
            }
        }
    }

    /// <summary>The number of subscribers that have started reading and not yet left.</summary>
    public int SubscriberCount
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count;
            }
        }
    }

    /// <summary>Adds one item with the next number, counted from 1, and hands it to every subscriber.</summary>
    /// <param name="make">
    /// Builds the item from its number. It runs while the hub holds its lock, so it should only build the item
    /// and not wait on other threads. A call to the hub from the same thread inside it does not block.
    /// If it throws, nothing is stored and its number is skipped.
    /// </param>
    /// <returns>The item that was added.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="make"/> is null.</exception>
    public T Publish(Func<long, T> make)
    {
        ArgumentNullException.ThrowIfNull(make);
        lock (_gate)
        {
            var item = make(++_seq);
            Forward(item);
            return item;
        }
    }

    /// <summary>Adds an item that was already numbered elsewhere, unchanged, and hands it to every subscriber. It takes no number from this hub.</summary>
    /// <param name="item">The item to add.</param>
    public void Forward(T item)
    {
        lock (_gate)
        {
            _history.Add(item);
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryWrite(item);
            }
        }
    }

    /// <summary>Forgets the history and starts numbering from 1 again. Subscribers stay and get what is added next.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _history.Clear();
            _seq = 0;
        }
    }

    /// <summary>
    /// The history, then live items as they are added. The subscriber is registered at the first read and removed
    /// when the caller stops reading or the token is cancelled.
    /// </summary>
    /// <param name="ct">Cancelling it ends the read with <see cref="OperationCanceledException"/>.</param>
    /// <returns>The items in the order they were added.</returns>
    public async IAsyncEnumerable<T> SubscribeAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });
        T[] replay;
        lock (_gate)
        {
            // History and registration happen under one lock, so no item is missed or seen twice.
            replay = _history.ToArray();
            _subscribers.Add(channel);
        }

        try
        {
            foreach (var past in replay)
            {
                ct.ThrowIfCancellationRequested();
                yield return past;
            }

            await foreach (var live in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // ReadAllAsync checks the token only when the queue is empty, so a backlog would keep a cancelled reader going.
                ct.ThrowIfCancellationRequested();
                yield return live;
            }
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(channel);
            }

            channel.Writer.TryComplete();
        }
    }
}
