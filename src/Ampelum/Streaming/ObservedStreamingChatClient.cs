using Microsoft.Extensions.AI;

namespace SignalGrid.Ampelum.Streaming;

/// <summary>
/// Answers a whole-reply call (<c>GetResponseAsync</c>) by streaming it from the wrapped client, reporting each update to a
/// callback as it arrives, and returns the updates joined into one <see cref="ChatResponse"/>. Any module that takes an
/// <see cref="IChatClient"/> then parses a streamed reply as it would a whole one, and the caller still sees every part.
/// </summary>
/// <remarks>
/// The reply carries the reasoning, usage and model id of the updates. Its <see cref="ChatResponse.RawRepresentation"/> is the
/// provider object of the last update that holds a <see cref="UsageContent"/>, because some providers put the billed cost there.
/// The call has no time or size limit of its own: the wrapped client's timeout and the caller's token bound it, and all updates
/// are held until the end. Streaming calls pass through unchanged, and a wrapped client that cannot stream throws its own
/// exception. Wrap a client once and share it: calls at once do not mix.
/// </remarks>
/// <param name="inner">The client to stream from. It must support streaming.</param>
/// <param name="onUpdate">Called once per update, in order, and awaited before the next update is read. An exception it throws
/// ends the call unchanged and disposes the stream.</param>
/// <exception cref="ArgumentNullException"><paramref name="inner"/> or <paramref name="onUpdate"/> is null.</exception>
public sealed class ObservedStreamingChatClient(
    IChatClient inner,
    Func<ChatResponseUpdate, CancellationToken, ValueTask> onUpdate) : DelegatingChatClient(inner)
{
    readonly Func<ChatResponseUpdate, CancellationToken, ValueTask> _onUpdate =
        onUpdate ?? throw new ArgumentNullException(nameof(onUpdate));

    /// <summary>Streams from the wrapped client, reports each update, and returns the updates joined into one reply.</summary>
    /// <param name="messages">The messages to send.</param>
    /// <param name="options">The request options, or null.</param>
    /// <param name="cancellationToken">Cancels the call; the call then throws <see cref="OperationCanceledException"/>.</param>
    /// <returns>The whole reply.</returns>
    /// <exception cref="IOException">The stream ended with no finish reason or with no update, or the wrapped client's own
    /// timeout cancelled it while the caller's token was not cancelled.</exception>
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        var finished = false;
        var hasUsage = false;
        object? usageRaw = null;

        await using var stream = base.GetStreamingResponseAsync(messages, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await stream.MoveNextAsync().ConfigureAwait(false))
                    break;
            }
            // A cancel the caller did not ask for is the SDK's own timeout: say so as an I/O failure, not as a cancel.
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException($"The model stream stopped: {ex.Message}", ex);
            }

            var update = stream.Current;
            updates.Add(update);
            finished |= update.FinishReason is not null;
            if (update.Contents.OfType<UsageContent>().Any())
            {
                hasUsage = true;
                usageRaw = update.RawRepresentation;
            }
            await _onUpdate(update, cancellationToken).ConfigureAwait(false);
        }

        if (!finished)
            throw new IOException("The model stream ended before the answer was complete.");

        var response = updates.ToChatResponse();
        if (hasUsage)
            response.RawRepresentation = usageRaw;
        return response;
    }
}
