using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using SignalGrid.Ampelum;
using SignalGrid.Ampelum.Testing;
using Xunit;

[Collection(ActivityListenerCollection.Name)]
public sealed class ReActTraceUsageTests
{
    [Signature("")] public sealed record QA : ISignature
    {
        [Input] public required string Question { get; init; }
        [Output] public string Answer { get; init; } = "";
    }

    static AIFunction EchoTool() => AIFunctionFactory.Create((string input) => $"echoed:{input}", "echo", "Echo a string.");

    static ChatResponse ToolCall(UsageDetails? usage, object? raw)
    {
        var message = new ChatMessage(ChatRole.Assistant, "");
        message.Contents.Add(new FunctionCallContent("c1", "echo", new Dictionary<string, object?> { ["input"] = "x" }));
        return new ChatResponse(message) { Usage = usage, ModelId = "model-a", RawRepresentation = raw };
    }

    static ChatResponse Answer(UsageDetails? usage, object? raw) =>
        new(new ChatMessage(ChatRole.Assistant, "final_answer: done")) { Usage = usage, ModelId = "model-a", RawRepresentation = raw };

    static (ReAct<QA> React, InMemoryTraceSink Sink) Build(FakeChatClient chat)
    {
        var sink = new InMemoryTraceSink();
        var ctx = new AmpelumContext(chat, new ChatAdapter(), sink, NullLoggerFactory.Instance);
        return (new ReAct<QA>(ctx, tools: [EchoTool()]), sink);
    }

    [Fact]
    public async Task A_react_call_records_the_usage_of_its_model_calls()
    {
        var chat = new FakeChatClient()
            .EnqueueRaw(ToolCall(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 }, new object()))
            .EnqueueRaw(Answer(new UsageDetails { InputTokenCount = 20, OutputTokenCount = 7, TotalTokenCount = 27 }, new object()));
        var (react, sink) = Build(chat);

        var prediction = await react.ForwardAsync(new QA { Question = "?" }, ct: TestContext.Current.CancellationToken);

        var record = sink.Records.ShouldHaveSingleItem();
        record.ShouldBeSameAs(prediction.Trace);
        record.Usage.ShouldNotBeNull();
        record.Usage.InputTokenCount.ShouldBe(30);
        record.Usage.OutputTokenCount.ShouldBe(12);
        record.Usage.TotalTokenCount.ShouldBe(42);
        record.ModelId.ShouldBe("model-a");
        // Two replies carry two provider objects and a charged cost sits in one reply: none is passed on, so no cost is read as the whole.
        record.ProviderResponse.ShouldBeNull();
    }

    [Fact]
    public async Task A_react_call_with_one_model_call_keeps_that_reply_as_its_provider_response()
    {
        var provider = new object();
        var chat = new FakeChatClient()
            .EnqueueRaw(Answer(new UsageDetails { InputTokenCount = 4, OutputTokenCount = 2, TotalTokenCount = 6 }, provider));
        var (react, sink) = Build(chat);

        await react.ForwardAsync(new QA { Question = "?" }, ct: TestContext.Current.CancellationToken);

        var record = sink.Records.ShouldHaveSingleItem();
        record.Usage!.InputTokenCount.ShouldBe(4);
        record.Usage.OutputTokenCount.ShouldBe(2);
        record.ModelId.ShouldBe("model-a");
        record.ProviderResponse.ShouldBeSameAs(provider);
    }

    [Fact]
    public async Task A_react_call_whose_client_returns_no_usage_has_none()
    {
        var chat = new FakeChatClient().EnqueueRaw(ToolCall(null, null)).EnqueueRaw(Answer(null, null));
        var (react, sink) = Build(chat);

        await react.ForwardAsync(new QA { Question = "?" }, ct: TestContext.Current.CancellationToken);

        var record = sink.Records.ShouldHaveSingleItem();
        record.Usage.ShouldBeNull();
        record.ProviderResponse.ShouldBeNull();
    }
}
