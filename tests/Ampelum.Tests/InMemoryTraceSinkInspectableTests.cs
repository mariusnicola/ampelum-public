using SignalGrid.Ampelum;
using SignalGrid.Ampelum.Usage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Ampelum.Tests;

public sealed class InMemoryTraceSinkInspectableTests
{
    static TraceRecord Rec(string id) => new(Guid.NewGuid(), id, typeof(object),
        new Dictionary<string, object?>(), new Dictionary<string, object?>(),
        Array.Empty<ChatMessage>(), "", null, TimeSpan.Zero, null,
        new Dictionary<string, object?>());

    [Fact]
    public void GetRecent_ReturnsLastN_InChronologicalOrder()
    {
        var s = new InMemoryTraceSink();
        IInspectableSink inspectable = s;
        s.Write(Rec("a"));
        s.Write(Rec("b"));
        s.Write(Rec("c"));
        var r = inspectable.GetRecent(2);
        r.Count.ShouldBe(2);
        r[0].ModuleName.ShouldBe("b");
        r[1].ModuleName.ShouldBe("c");
    }

    [Fact]
    public void GetRecent_ZeroOrNegative_ReturnsEmpty()
    {
        var s = new InMemoryTraceSink();
        s.Write(Rec("a"));
        ((IInspectableSink)s).GetRecent(0).ShouldBeEmpty();
        ((IInspectableSink)s).GetRecent(-1).ShouldBeEmpty();
    }

    [Fact]
    public void GetRecent_N_GT_Available_ReturnsAll()
    {
        var s = new InMemoryTraceSink();
        s.Write(Rec("a"));
        ((IInspectableSink)s).GetRecent(99).Count.ShouldBe(1);
    }

    [Signature("Answer.")]
    public sealed record Qa : ISignature
    {
        [Input]  public required string Question { get; init; }
        [Output] public string Answer { get; init; } = "";
    }

    sealed class ScriptedChat : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("scripted");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "[[ ## Answer ## ]]\nok")));
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public void Listener_GetsEveryRecord_SameInstances_AndRecordsHoldsThem()
    {
        var seen = new List<TraceRecord>();
        var s = new InMemoryTraceSink(seen.Add);
        var a = Rec("a");
        var b = Rec("b");
        s.Write(a);
        s.Write(b);
        seen.Count.ShouldBe(2);
        seen[0].ShouldBeSameAs(a);
        seen[1].ShouldBeSameAs(b);
        s.Records.Count.ShouldBe(2);
        s.Records[0].ShouldBeSameAs(a);
        s.Records[1].ShouldBeSameAs(b);
    }

    [Fact]
    public void Listener_RunsAfterTheRecordIsStored()
    {
        InMemoryTraceSink? s = null;
        var countInside = -1;
        s = new InMemoryTraceSink(_ => countInside = s!.Records.Count);
        s.Write(Rec("a"));
        countInside.ShouldBe(1);
    }

    [Fact]
    public void NullListener_ThrowsArgumentNullException()
    {
        Should.Throw<ArgumentNullException>(() => new InMemoryTraceSink(null!));
    }

    [Fact]
    public void Listener_ThatThrows_KeepsTheRecord_AndReachesTheCaller()
    {
        var s = new InMemoryTraceSink(_ => throw new InvalidOperationException("listener"));
        Should.Throw<InvalidOperationException>(() => s.Write(Rec("a")));
        s.Records.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Listener_ThatThrows_InsidePredict_LeavesTheCallSuccessful_AndTheRecordStored()
    {
        var s = new InMemoryTraceSink(_ => throw new InvalidOperationException("listener"));
        var ctx = new AmpelumContext(new ScriptedChat(), new ChatAdapter(), s, NullLoggerFactory.Instance);
        var predict = new Predict<Qa>(ctx);
        var r = await predict.ForwardAsync(new Qa { Question = "?" }, ct: TestContext.Current.CancellationToken);
        r.Value.Answer.ShouldBe("ok");
        s.Records.Count.ShouldBe(1);
    }

    [Fact]
    public void Clear_DoesNotCallTheListener()
    {
        var calls = 0;
        var s = new InMemoryTraceSink(_ => calls++);
        s.Write(Rec("a"));
        s.Clear();
        calls.ShouldBe(1);
        s.Records.ShouldBeEmpty();
    }

    [Fact]
    public void ParallelWrites_GiveOneCallAndOneRecordEach()
    {
        const int writes = 100;  // the plan's corner case: 100 parallel writes
        var calls = 0;
        var s = new InMemoryTraceSink(_ => Interlocked.Increment(ref calls));
        Parallel.For(0, writes, i => s.Write(Rec(i.ToString())));
        calls.ShouldBe(writes);
        s.Records.Count.ShouldBe(writes);
    }
}
