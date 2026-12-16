using SignalGrid.Ampelum;
using SignalGrid.Ampelum.Exceptions;
using SignalGrid.Ampelum.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

/// <summary>
/// Plan 0035: the provider's finish reason (of the last reply) on the TraceRecord.
/// </summary>
[Collection(ActivityListenerCollection.Name)]
public sealed class TraceRecordFinishReasonTests
{
    [Signature("Answer concisely.")]
    public sealed record Qa : ISignature
    {
        [Input]  public required string Question { get; init; }
        [Output] public string Answer { get; init; } = "";
    }

    sealed class ScriptedChat(ChatResponse response) : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("scripted");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
            Task.FromResult(response);
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Streaming client: a field chunk that carries the finish reason, then a usage chunk after it that carries none.</summary>
    sealed class FinishThenUsageStreamingChatClient(string answer, ChatFinishReason finish, UsageDetails usage) : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("FinishThenUsageStreamingChatClient");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var adapter = new ChatAdapter();
            var meta = SignatureMetadataCache.For<Qa>();
            var dict = new Dictionary<string, object?> { ["Answer"] = answer };
            var wire = ((ITestableAdapter)adapter).FormatResponse(meta, dict).Text!;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, wire) { FinishReason = finish };
            await Task.Yield();
            var usageUpdate = new ChatResponseUpdate(ChatRole.Assistant, "");
            usageUpdate.Contents.Add(new UsageContent(usage));
            yield return usageUpdate;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    static AmpelumContext Ctx(IChatClient chat, ITraceSink sink) =>
        new(chat, new ChatAdapter(), sink, NullLoggerFactory.Instance);

    static ChatResponse Reply(string text, ChatFinishReason? finish) =>
        new(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = finish };

    static AIFunction EchoTool() => AIFunctionFactory.Create((string input) => $"echoed:{input}", "echo", "Echo a string.");

    static ChatResponse ToolCall(ChatFinishReason? finish)
    {
        var message = new ChatMessage(ChatRole.Assistant, "");
        message.Contents.Add(new FunctionCallContent("c1", "echo", new Dictionary<string, object?> { ["input"] = "x" }));
        return new ChatResponse(message) { FinishReason = finish };
    }

    [Fact]
    public async Task The_normal_reply_gives_Stop_on_the_trace()
    {
        var sink = new InMemoryTraceSink();
        var predict = new Predict<Qa>(Ctx(new ScriptedChat(Reply("[[ ## Answer ## ]]\nParis", ChatFinishReason.Stop)), sink));

        await predict.ForwardAsync(new Qa { Question = "Capital of France?" }, ct: TestContext.Current.CancellationToken);

        var record = sink.Records.ShouldHaveSingleItem();
        record.FinishReason.ShouldNotBeNull();
        record.FinishReason.Value.ShouldBe(ChatFinishReason.Stop);
    }

    [Fact]
    public async Task A_react_run_keeps_the_last_calls_finish_reason()
    {
        var chat = new FakeChatClient()
            .EnqueueRaw(ToolCall(ChatFinishReason.ToolCalls))
            .EnqueueRaw(Reply("final_answer: done", ChatFinishReason.Stop));
        var sink = new InMemoryTraceSink();
        var react = new ReAct<Qa>(Ctx(chat, sink), tools: [EchoTool()]);

        await react.ForwardAsync(new Qa { Question = "?" }, ct: TestContext.Current.CancellationToken);

        var record = sink.Records.ShouldHaveSingleItem();
        record.FinishReason.ShouldNotBeNull();
        record.FinishReason.Value.ShouldBe(ChatFinishReason.Stop);
    }

    [Fact]
    public async Task A_reply_with_no_finish_reason_gives_null()
    {
        var sink = new InMemoryTraceSink();
        var predict = new Predict<Qa>(Ctx(new ScriptedChat(Reply("[[ ## Answer ## ]]\nParis", null)), sink));

        await predict.ForwardAsync(new Qa { Question = "?" }, ct: TestContext.Current.CancellationToken);

        sink.Records.ShouldHaveSingleItem().FinishReason.ShouldBeNull();
    }

    [Fact]
    public async Task A_reply_cut_at_the_length_limit_gives_Length()
    {
        var sink = new InMemoryTraceSink();
        var predict = new Predict<Qa>(Ctx(new ScriptedChat(Reply("[[ ## Answer ## ]]\nPar", ChatFinishReason.Length)), sink));

        await predict.ForwardAsync(new Qa { Question = "?" }, ct: TestContext.Current.CancellationToken);

        var record = sink.Records.ShouldHaveSingleItem();
        record.FinishReason.ShouldNotBeNull();
        record.FinishReason.Value.ShouldBe(ChatFinishReason.Length);
    }

    [Fact]
    public async Task A_streamed_reply_gives_the_last_updates_finish_reason()
    {
        var usage = new UsageDetails { InputTokenCount = 7, OutputTokenCount = 3 };
        var chat = new FinishThenUsageStreamingChatClient("Rome", ChatFinishReason.Stop, usage);
        var sink = new InMemoryTraceSink();
        var predict = new Predict<Qa>(Ctx(chat, sink));

        await foreach (var _ in predict.StreamAsync(new Qa { Question = "?" }, ct: TestContext.Current.CancellationToken)) { }

        var record = sink.Records.ShouldHaveSingleItem();
        record.FinishReason.ShouldNotBeNull();
        record.FinishReason.Value.ShouldBe(ChatFinishReason.Stop);
    }

    [Fact]
    public async Task A_cut_reply_with_a_parse_failure_keeps_Length_on_the_error_record()
    {
        var sink = new InMemoryTraceSink();
        var predict = new Predict<Qa>(Ctx(new ScriptedChat(Reply("no markers here", ChatFinishReason.Length)), sink));

        await Should.ThrowAsync<AdapterParseException>(() =>
            predict.ForwardAsync(new Qa { Question = "?" }, ct: TestContext.Current.CancellationToken));

        var record = sink.Records.ShouldHaveSingleItem();
        record.Error.ShouldBeOfType<AdapterParseException>();
        record.FinishReason.ShouldNotBeNull();
        record.FinishReason.Value.ShouldBe(ChatFinishReason.Length);
    }
}
