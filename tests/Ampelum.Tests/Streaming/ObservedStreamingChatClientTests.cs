using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using SignalGrid.Ampelum;
using SignalGrid.Ampelum.Streaming;
using Xunit;

namespace Ampelum.Tests.Streaming;

/// <summary>Tests of <see cref="ObservedStreamingChatClient"/>: a whole-reply call answered by a stream, with a stub client and no model.</summary>
public sealed class ObservedStreamingChatClientTests
{
    [Signature("")]
    public sealed record Sig : ISignature
    {
        [Input] public required string Q { get; init; }
        [Output] public string A { get; init; } = "";
    }

    /// <summary>A client that streams what a script yields; it records whether its enumerator was disposed.</summary>
    sealed class StubClient(Func<IEnumerable<ChatMessage>, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> script) : IChatClient
    {
        public bool Disposed { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The decorator must stream, not make a whole call.");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                await foreach (var update in script(messages, cancellationToken).WithCancellation(cancellationToken))
                    yield return update;
            }
            finally { Disposed = true; }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    static StubClient Yielding(params ChatResponseUpdate[] updates) => new((_, ct) => Replay(updates, ct));

    static async IAsyncEnumerable<ChatResponseUpdate> Replay(
        ChatResponseUpdate[] updates, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var update in updates)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return update;
        }
    }

    static ChatResponseUpdate Part(string text) => new(ChatRole.Assistant, text);

    static ChatResponseUpdate Last(string text) => new(ChatRole.Assistant, text) { FinishReason = ChatFinishReason.Stop };

    static readonly ChatMessage[] Ask = [new(ChatRole.User, "hi")];

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    // happy

    [Fact]
    public async Task Reports_each_update_and_returns_the_whole_reply()
    {
        var reported = new List<string>();
        var client = new ObservedStreamingChatClient(Yielding(Part("a"), Last("b")), (update, _) =>
        {
            reported.Add(update.Text);
            return default;
        });

        var reply = await client.GetResponseAsync(Ask, cancellationToken: Ct);

        reported.ShouldBe(["a", "b"]);
        reply.Text.ShouldBe("ab");
    }

    [Fact]
    public async Task Predict_parses_a_streamed_reply_with_JsonAdapter()
    {
        var chat = new ObservedStreamingChatClient(Yielding(Part("{\"A\":\"Par"), Last("is\"}")), (_, _) => default);
        var context = new AmpelumContext(chat, new JsonAdapter(), NullTraceSink.Instance, NullLoggerFactory.Instance);

        var result = await new Predict<Sig>(context).ForwardAsync(new Sig { Q = "?" }, ct: Ct);

        result.Value.A.ShouldBe("Paris");
    }

    [Fact]
    public async Task Keeps_reasoning_usage_model_id_and_the_raw_usage_object()
    {
        var raw = new object();
        var reasoning = new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("thinking")]);
        var answer = new ChatResponseUpdate(ChatRole.Assistant, "done") { ModelId = "model-1" };
        var usage = new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 4 })])
        {
            FinishReason = ChatFinishReason.Stop,
            RawRepresentation = raw,
        };
        var client = new ObservedStreamingChatClient(Yielding(reasoning, answer, usage), (_, _) => default);

        var reply = await client.GetResponseAsync(Ask, cancellationToken: Ct);

        reply.Text.ShouldBe("done");
        reply.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Single().Text.ShouldBe("thinking");
        reply.Usage!.InputTokenCount.ShouldBe(3);
        reply.Usage.OutputTokenCount.ShouldBe(4);
        reply.ModelId.ShouldBe("model-1");
        reply.RawRepresentation.ShouldBeSameAs(raw);
    }

    // negative

    [Fact]
    public void A_null_callback_is_refused()
    {
        Should.Throw<ArgumentNullException>(() => new ObservedStreamingChatClient(Yielding(), null!));
    }

    [Fact]
    public async Task A_stream_without_a_finish_reason_throws()
    {
        var reported = new List<string>();
        var client = new ObservedStreamingChatClient(Yielding(Part("{")), (update, _) =>
        {
            reported.Add(update.Text);
            return default;
        });

        var error = await Should.ThrowAsync<IOException>(() => client.GetResponseAsync(Ask, cancellationToken: Ct));

        error.Message.ShouldContain("ended before the answer was complete");
        reported.ShouldBe(["{"]);
    }

    [Fact]
    public async Task A_timeout_that_is_not_the_callers_becomes_IOException()
    {
        var stub = new StubClient((_, _) => Throwing(new TaskCanceledException("timeout")));
        var client = new ObservedStreamingChatClient(stub, (_, _) => default);

        var error = await Should.ThrowAsync<IOException>(() => client.GetResponseAsync(Ask, cancellationToken: Ct));

        error.Message.ShouldContain("timeout");
    }

    [Fact]
    public async Task An_inner_error_mid_stream_is_rethrown_after_the_reported_updates()
    {
        var failure = new InvalidOperationException("provider failed");
        var stub = new StubClient((_, ct) => ThenThrow(Part("a"), failure, ct));
        var reported = new List<string>();
        var client = new ObservedStreamingChatClient(stub, (update, _) =>
        {
            reported.Add(update.Text);
            return default;
        });

        var error = await Should.ThrowAsync<InvalidOperationException>(() => client.GetResponseAsync(Ask, cancellationToken: Ct));

        error.ShouldBeSameAs(failure);
        reported.ShouldBe(["a"]);
    }

    [Fact]
    public async Task A_callback_that_throws_stops_the_stream()
    {
        var pulled = 0;
        var stub = new StubClient((_, ct) => Counting(() => pulled++, ct, Part("a"), Part("b"), Last("c")));
        var failure = new InvalidOperationException("callback failed");
        var client = new ObservedStreamingChatClient(stub, (_, _) => throw failure);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => client.GetResponseAsync(Ask, cancellationToken: Ct));

        error.ShouldBeSameAs(failure);
        pulled.ShouldBe(1);
        stub.Disposed.ShouldBeTrue();
    }

    // edge

    [Fact]
    public async Task Cancel_between_updates_is_a_cancel()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var client = new ObservedStreamingChatClient(Yielding(Part("a"), Part("b"), Last("c")), (_, _) =>
        {
            source.Cancel();
            return default;
        });

        await Should.ThrowAsync<OperationCanceledException>(() => client.GetResponseAsync(Ask, cancellationToken: source.Token));
    }

    [Fact]
    public async Task A_cancel_thrown_by_the_callback_is_not_translated()
    {
        var thrown = new OperationCanceledException("from the callback");
        var client = new ObservedStreamingChatClient(Yielding(Part("a"), Last("b")), (_, _) => throw thrown);

        // Record.ExceptionAsync awaits the task; Should.ThrowAsync would swap a canceled task's exception for a TaskCanceledException.
        var error = await Record.ExceptionAsync(() => client.GetResponseAsync(Ask, cancellationToken: Ct));

        error.ShouldBeSameAs(thrown);
    }

    [Fact]
    public async Task No_update_at_all_throws()
    {
        var client = new ObservedStreamingChatClient(Yielding(), (_, _) => default);

        await Should.ThrowAsync<IOException>(() => client.GetResponseAsync(Ask, cancellationToken: Ct));
    }

    // corner

    [Fact]
    public async Task An_async_callback_is_awaited_before_the_next_update()
    {
        var busy = false;
        var overlapped = false;
        var stub = new StubClient((_, ct) => Counting(() => overlapped |= busy, ct, Part("a"), Part("b"), Last("c")));
        var client = new ObservedStreamingChatClient(stub, async (_, _) =>
        {
            busy = true;
            await Task.Yield();
            await Task.Yield();
            busy = false;
        });

        await client.GetResponseAsync(Ask, cancellationToken: Ct);

        overlapped.ShouldBeFalse();
    }

    [Fact]
    public async Task Two_calls_at_once_do_not_mix()
    {
        var stub = new StubClient((messages, ct) =>
        {
            var word = messages.Single().Text;
            return Replay([Part(word + "1"), Part(word + "2"), Last(word + "3")], ct);
        });
        var client = new ObservedStreamingChatClient(stub, (_, _) => default);

        var both = await Task.WhenAll(
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], cancellationToken: Ct),
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "y")], cancellationToken: Ct));

        both[0].Text.ShouldBe("x1x2x3");
        both[1].Text.ShouldBe("y1y2y3");
    }

    static async IAsyncEnumerable<ChatResponseUpdate> Throwing(Exception error)
    {
        await Task.Yield();
        if (error is not null) throw error;
        yield break; // an async iterator needs a yield statement
    }

    static async IAsyncEnumerable<ChatResponseUpdate> ThenThrow(
        ChatResponseUpdate first, Exception error, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        yield return first;
        ct.ThrowIfCancellationRequested();
        throw error;
    }

    /// <summary>
    /// Calls <paramref name="onPull"/> each time the consumer asks for the next update. It has no await of its own, so
    /// a consumer that does not wait for its callback is seen: the pull then runs before the callback's continuation.
    /// </summary>
    static async IAsyncEnumerable<ChatResponseUpdate> Counting(
        Action onPull, [EnumeratorCancellation] CancellationToken ct, params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            ct.ThrowIfCancellationRequested();
            onPull();
            yield return update;
        }
        await Task.CompletedTask;
    }
}
