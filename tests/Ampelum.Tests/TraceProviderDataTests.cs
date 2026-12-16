using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using SignalGrid.Ampelum;
using SignalGrid.Ampelum.Exceptions;
using SignalGrid.Ampelum.Hooks;
using SignalGrid.Ampelum.Testing;
using Xunit;

namespace Ampelum.Tests;

/// <summary>The trace of a call carries the model id and the provider's own reply object (the reply may hold the billed cost).</summary>
public sealed class TraceProviderDataTests
{
    [Signature("")]
    public sealed record Sig : ISignature
    {
        [Input] public required string Q { get; init; }
        [Output] public string A { get; init; } = "";
    }

    const string GoodReply = "[[ ## A ## ]]\nok\n[[ ## completed ## ]]";

    sealed class ShortCircuitHook : IHook
    {
        public int Order => 0;
        public ValueTask OnBeforeAsync(HookContext c, CancellationToken ct)
        {
            c.Outputs = new Dictionary<string, object?> { ["A"] = "cached" };
            return default;
        }
        public ValueTask OnAfterAsync(HookContext c, CancellationToken ct) => default;
        public ValueTask OnErrorAsync(HookContext c, Exception e, CancellationToken ct) => default;
    }

    /// <summary>A streaming client that yields the given updates, for a stream whose model id and raw object are set.</summary>
    sealed class StreamingStub(params ChatResponseUpdate[] updates) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("This stub only streams.");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in updates)
            {
                await Task.Yield();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    static ChatResponse Reply(string text, string? modelId, object? raw) =>
        new(new ChatMessage(ChatRole.Assistant, text)) { ModelId = modelId, RawRepresentation = raw };

    static (Predict<Sig> Predict, InMemoryTraceSink Sink) Make(IChatClient chat, params IHook[] hooks)
    {
        var sink = new InMemoryTraceSink();
        var context = new AmpelumContext(chat, new ChatAdapter(), sink, NullLoggerFactory.Instance)
        {
            Hooks = hooks.Length == 0 ? null : hooks,
        };
        return (new Predict<Sig>(context), sink);
    }

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static ChatResponseUpdate Text(string text, string? modelId = null) =>
        new(ChatRole.Assistant, text) { ModelId = modelId };

    static ChatResponseUpdate UsageWith(object raw) =>
        new(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = 2, OutputTokenCount = 3 })])
        {
            RawRepresentation = raw,
        };

    // happy

    [Fact]
    public async Task Forward_trace_carries_model_id_and_raw()
    {
        var raw = new object();
        var chat = new FakeChatClient().EnqueueRaw(Reply(GoodReply, "model-1", raw));
        var (predict, sink) = Make(chat);

        var result = await predict.ForwardAsync(new Sig { Q = "?" }, ct: Ct);

        result.Trace.ModelId.ShouldBe("model-1");
        result.Trace.ProviderResponse.ShouldBeSameAs(raw);
        sink.Records.Single().ModelId.ShouldBe("model-1");
        sink.Records.Single().ProviderResponse.ShouldBeSameAs(raw);
    }

    [Fact]
    public async Task Stream_trace_carries_them()
    {
        var raw = new object();
        var chat = new StreamingStub(Text("[[ ## A ## ]]\nok", "model-1"), UsageWith(raw));
        var (predict, sink) = Make(chat);

        await foreach (var _ in predict.StreamAsync(new Sig { Q = "?" }, ct: Ct)) { }

        sink.Records.Single().Error.ShouldBeNull();
        sink.Records.Single().ModelId.ShouldBe("model-1");
        sink.Records.Single().ProviderResponse.ShouldBeSameAs(raw);
    }

    // negative

    [Fact]
    public async Task A_failed_call_has_none()
    {
        var chat = new FakeChatClient().EnqueueError(new InvalidOperationException("provider down"));
        var (predict, sink) = Make(chat);

        await Should.ThrowAsync<LmCallException>(() => predict.ForwardAsync(new Sig { Q = "?" }, ct: Ct));

        var trace = sink.Records.Single();
        trace.Error.ShouldNotBeNull();
        trace.ModelId.ShouldBeNull();
        trace.ProviderResponse.ShouldBeNull();
    }

    [Fact]
    public async Task A_reply_that_does_not_parse_keeps_them()
    {
        var raw = new object();
        var chat = new FakeChatClient().EnqueueRaw(Reply("hello", "m1", raw));
        var (predict, sink) = Make(chat);

        await Should.ThrowAsync<AdapterParseException>(() => predict.ForwardAsync(new Sig { Q = "?" }, ct: Ct));

        var trace = sink.Records.Single();
        trace.Error.ShouldBeOfType<AdapterParseException>();
        trace.ModelId.ShouldBe("m1");
        trace.ProviderResponse.ShouldBeSameAs(raw);
    }

    [Fact]
    public async Task A_stream_that_does_not_parse_keeps_them()
    {
        var raw = new object();
        var chat = new StreamingStub(Text("no markers here", "m1"), UsageWith(raw));
        var (predict, sink) = Make(chat);

        await Should.ThrowAsync<AdapterParseException>(async () =>
        {
            await foreach (var _ in predict.StreamAsync(new Sig { Q = "?" }, ct: Ct)) { }
        });

        var trace = sink.Records.Single();
        trace.Error.ShouldBeOfType<AdapterParseException>();
        trace.ModelId.ShouldBe("m1");
        trace.ProviderResponse.ShouldBeSameAs(raw);
    }

    // edge

    [Fact]
    public async Task A_reply_without_them_has_nulls()
    {
        var chat = new FakeChatClient().EnqueueText(GoodReply);
        var (predict, sink) = Make(chat);

        await predict.ForwardAsync(new Sig { Q = "?" }, ct: Ct);

        sink.Records.Single().ModelId.ShouldBeNull();
        sink.Records.Single().ProviderResponse.ShouldBeNull();
    }

    [Fact]
    public async Task A_hook_short_circuit_has_nulls()
    {
        var (predict, sink) = Make(new FakeChatClient(), new ShortCircuitHook());

        await predict.ForwardAsync(new Sig { Q = "?" }, ct: Ct);

        sink.Records.Single().ModelId.ShouldBeNull();
        sink.Records.Single().ProviderResponse.ShouldBeNull();
    }

    // corner

    [Fact]
    public async Task A_retry_trace_holds_the_last_reply()
    {
        var first = new object();
        var second = new object();
        var chat = new FakeChatClient()
            .EnqueueRaw(Reply("garbage no marker", "m1", first))
            .EnqueueRaw(Reply(GoodReply, "m2", second));
        var (predict, sink) = Make(chat, new RetryHook(maxRecoveryAttempts: 1));

        await predict.ForwardAsync(new Sig { Q = "?" }, ct: Ct);

        var trace = sink.Records.Single();
        trace.ModelId.ShouldBe("m2");
        trace.ProviderResponse.ShouldBeSameAs(second);
    }
}
