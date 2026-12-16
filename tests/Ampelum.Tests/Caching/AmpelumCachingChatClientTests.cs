using SignalGrid.Ampelum.Caching;
using SignalGrid.Ampelum.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Ampelum.Tests.Caching;

/// <summary>Exposes protected <c>GetCacheKey</c> for branch-coverage testing.</summary>
file sealed class ExposedCachingClient(IChatClient inner, IDistributedCache cache)
    : AmpelumCachingChatClient(inner, cache)
{
    public string CallGetCacheKey(IEnumerable<ChatMessage> messages, ChatOptions? options,
        params ReadOnlySpan<object?> additionalValues)
        => GetCacheKey(messages, options, additionalValues);
}

/// <summary>Reports a fixed provider address and default model id, as a real client does.</summary>
internal sealed class MetadataChatClient(IChatClient inner, ChatClientMetadata metadata) : DelegatingChatClient(inner)
{
    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? metadata : base.GetService(serviceType, serviceKey);

    /// <summary>A client that names a default model id, so requests without ModelId can be keyed.</summary>
    public static IChatClient WithModel(IChatClient inner) =>
        new MetadataChatClient(inner, new ChatClientMetadata("fake", new Uri("https://fake.invalid/"), "fake-model"));
}

public sealed class AmpelumCachingChatClientTests
{
    static IDistributedCache MemCache() =>
        new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));

    // â”€â”€ Verbatim plan tests â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Fact]
    public async Task SecondIdenticalCall_IsCacheHit_AnnotatesResponse()
    {
        var inner = new FakeChatClient()
            .EnqueueText("hello")
            .EnqueueText("should-not-be-used");
        var cache = MemCache();
        var cached = new AmpelumCachingChatClient(WithModel(inner), cache);
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var opts = new ChatOptions { Temperature = 0, ModelId = "m", MaxOutputTokens = 100 };
        var ct = TestContext.Current.CancellationToken;

        var first = await cached.GetResponseAsync(msgs, opts, ct);
        // On a miss, AdditionalProperties must NOT have the cache-hit key
        (first.AdditionalProperties?.ContainsKey("SignalGrid.Ampelum.cache_hit") ?? false).ShouldBeFalse();
        var second = await cached.GetResponseAsync(msgs, opts, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task DifferentTemperature_ProducesDifferentKey()
    {
        var inner = new FakeChatClient().EnqueueText("t0").EnqueueText("t07");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var ct = TestContext.Current.CancellationToken;
        await cached.GetResponseAsync(msgs, new ChatOptions { Temperature = 0 }, ct);
        await cached.GetResponseAsync(msgs, new ChatOptions { Temperature = 0.7f }, ct);
        inner.RecordedCalls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Same_request_twice_is_one_inner_call()
    {
        var fake = new FakeChatClient().EnqueueText("a").EnqueueText("unused");
        var cache = MemCache();
        var ct = TestContext.Current.CancellationToken;

        await RunAsync(fake, cache, Request("same"), ct);
        await RunAsync(fake, cache, Request("same"), ct);
        fake.RecordedCalls.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("tool result")]
    [InlineData("seed")]
    [InlineData("reasoning option")]
    [InlineData("model id")]
    [InlineData("client default model")]
    [InlineData("server address")]
    public async Task Key_covers_the_whole_request(string change)
    {
        var fake = new FakeChatClient().EnqueueText("a").EnqueueText("b");
        var cache = MemCache();
        var ct = TestContext.Current.CancellationToken;

        await RunAsync(fake, cache, Request("same"), ct);
        await RunAsync(fake, cache, Request(change), ct);
        fake.RecordedCalls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Unkeyable_request_throws()
    {
        var fake = new FakeChatClient().EnqueueText("should-not-be-used");
        var cached = new AmpelumCachingChatClient(WithModel(fake), MemCache());
        var opts = new ChatOptions { RawRepresentationFactory = _ => null };
        var ct = TestContext.Current.CancellationToken;

        var ex = await Should.ThrowAsync<NotSupportedException>(
            () => cached.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], opts, ct));
        ex.Message.ShouldContain("RawRepresentationFactory");
        fake.RecordedCalls.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("length")]
    [InlineData("content filter")]
    [InlineData("failed call")]
    public async Task Bad_answer_is_not_stored(string kind)
    {
        var fake = new FakeChatClient();
        switch (kind)
        {
            case "empty": fake.EnqueueText(""); break;
            case "length": fake.EnqueueRaw(Cut(ChatFinishReason.Length)); break;
            case "content filter": fake.EnqueueRaw(Cut(ChatFinishReason.ContentFilter)); break;
            case "failed call": fake.EnqueueError(new HttpRequestException("boom")); break;
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
        fake.EnqueueText("good");
        var cached = new AmpelumCachingChatClient(WithModel(fake), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var ct = TestContext.Current.CancellationToken;

        if (kind == "failed call")
            await Should.ThrowAsync<HttpRequestException>(() => cached.GetResponseAsync(msgs, null, ct));
        else
            await cached.GetResponseAsync(msgs, null, ct);

        var second = await cached.GetResponseAsync(msgs, null, ct);
        second.Text.ShouldBe("good");
        (second.AdditionalProperties?.ContainsKey("SignalGrid.Ampelum.cache_hit") ?? false).ShouldBeFalse();
        var third = await cached.GetResponseAsync(msgs, null, ct);
        third.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        fake.RecordedCalls.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bad_streamed_answer_is_not_stored(bool coalesce)
    {
        var fake = new FakeChatClient().EnqueueStreamingChunks("").EnqueueStreamingChunks("good");
        var cached = new AmpelumCachingChatClient(WithModel(fake), MemCache()) { CoalesceStreamingUpdates = coalesce };
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var ct = TestContext.Current.CancellationToken;

        await foreach (var _ in cached.GetStreamingResponseAsync(msgs, null, ct)) { }
        var second = new List<ChatResponseUpdate>();
        await foreach (var u in cached.GetStreamingResponseAsync(msgs, null, ct))
            second.Add(u);
        second.Any(u => u.AdditionalProperties?.ContainsKey("SignalGrid.Ampelum.cache_hit") == true).ShouldBeFalse();
        fake.RecordedCalls.Count.ShouldBe(2);
    }

    // ── Request helpers ─────────────────────────────────────────────────────

    static IChatClient WithModel(IChatClient inner) => MetadataChatClient.WithModel(inner);

    [Fact]
    public async Task No_model_known_anywhere_throws()
    {
        var fake = new FakeChatClient().EnqueueText("should-not-be-used");
        var cached = new AmpelumCachingChatClient(fake, MemCache());
        var ct = TestContext.Current.CancellationToken;

        var ex = await Should.ThrowAsync<NotSupportedException>(
            () => cached.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], null, ct));
        ex.Message.ShouldContain("model");
        fake.RecordedCalls.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Model_known_only_in_options_is_keyed()
    {
        var fake = new FakeChatClient().EnqueueText("a");
        var noDefault = new MetadataChatClient(fake, new ChatClientMetadata("fake", new Uri("https://fake.invalid/"), null));
        var cached = new AmpelumCachingChatClient(noDefault, MemCache());
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "m" }, ct);
        fake.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Model_known_only_from_client_is_keyed()
    {
        var fake = new FakeChatClient().EnqueueText("a");
        var cached = new AmpelumCachingChatClient(WithModel(fake), MemCache());
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], null, ct);
        fake.RecordedCalls.Count.ShouldBe(1);
    }

    static ChatResponse Cut(ChatFinishReason reason) =>
        new(new ChatMessage(ChatRole.Assistant, "cut")) { FinishReason = reason };

    static AIFunction Tool(string name) => AIFunctionFactory.Create(Lookup, name, "Looks up a fact");

    static string Lookup(string query) => query;

    static IList<ChatMessage> Turn(string toolResult) =>
    [
        new ChatMessage(ChatRole.User, "x"),
        new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "lookup", new Dictionary<string, object?> { ["query"] = "x" })]),
        new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", toolResult)]),
    ];

    // "same" is the base request; every other name changes exactly one part of it.
    static (IList<ChatMessage> Messages, ChatOptions Options, ChatClientMetadata Meta) Request(string change)
    {
        var options = new ChatOptions
        {
            Temperature = 0,
            ModelId = change == "model id" ? "m2" : "m",
            MaxOutputTokens = 100,
            Seed = change == "seed" ? 2 : 1,
            Tools = [Tool(change == "tool" ? "search" : "lookup")],
            Reasoning = new ReasoningOptions
            {
                Effort = change == "reasoning option" ? ReasoningEffort.High : ReasoningEffort.Low,
            },
        };
        var server = change == "server address" ? "https://server-b.invalid/" : "https://server-a.invalid/";
        var model = change == "client default model" ? "other-model" : "default-model";
        return (Turn(change == "tool result" ? "r2" : "r1"), options, new ChatClientMetadata("fake", new Uri(server), model));
    }

    static Task RunAsync(FakeChatClient fake, IDistributedCache cache,
        (IList<ChatMessage> Messages, ChatOptions Options, ChatClientMetadata Meta) request, CancellationToken ct) =>
        new AmpelumCachingChatClient(new MetadataChatClient(fake, request.Meta), cache)
            .GetResponseAsync(request.Messages, request.Options, ct);

    [Fact]
    public async Task Ctor_NullCache_Throws()
    {
        var inner = new FakeChatClient();
        Should.Throw<ArgumentNullException>(() => new AmpelumCachingChatClient(inner, null!));
        await Task.CompletedTask;
    }

    // â”€â”€ Coverage branch tests â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Fact]
    public async Task NullOptions_DoesNotThrow_AndCachesCorrectly()
    {
        var inner = new FakeChatClient().EnqueueText("a").EnqueueText("b");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "hello") };
        var ct = TestContext.Current.CancellationToken;

        var first = await cached.GetResponseAsync(msgs, null, ct);
        first.ShouldNotBeNull();
        var second = await cached.GetResponseAsync(msgs, null, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task NullModelId_And_NullTemperature_And_NullMaxTokens_IsKeyStable()
    {
        // Options where all nullable fields are null â€” key must still be stable
        var inner = new FakeChatClient().EnqueueText("r1").EnqueueText("r2");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "y") };
        var opts = new ChatOptions(); // ModelId=null, Temperature=null, MaxOutputTokens=null
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, opts, ct);
        var second = await cached.GetResponseAsync(msgs, opts, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ResponseFormat_Json_WithSchema_IsKeyStable()
    {
        var schema = System.Text.Json.JsonDocument.Parse("""{"type":"string"}""").RootElement;
        var rf = ChatResponseFormat.ForJsonSchema(schema, "name", "desc");

        var inner = new FakeChatClient().EnqueueText("s1").EnqueueText("s2");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "q") };
        var opts = new ChatOptions { ResponseFormat = rf };
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, opts, ct);
        var second = await cached.GetResponseAsync(msgs, opts, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ResponseFormat_Json_NoSchema_ProducesStableKey()
    {
        // ChatResponseFormat.Json creates a ChatResponseFormatJson with Schema=null
        var rf = ChatResponseFormat.Json;

        var inner = new FakeChatClient().EnqueueText("j1").EnqueueText("j2");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "q") };
        var opts = new ChatOptions { ResponseFormat = rf };
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, opts, ct);
        var second = await cached.GetResponseAsync(msgs, opts, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ResponseFormat_Text_ProducesStableKey()
    {
        var rf = ChatResponseFormat.Text;

        var inner = new FakeChatClient().EnqueueText("t1").EnqueueText("t2");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "q") };
        var opts = new ChatOptions { ResponseFormat = rf };
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, opts, ct);
        var second = await cached.GetResponseAsync(msgs, opts, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SystemMessages_AreIncludedInKey_ProduceDifferentKeysWhenDifferent()
    {
        var inner = new FakeChatClient().EnqueueText("a").EnqueueText("b");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var ct = TestContext.Current.CancellationToken;

        var msgs1 = new[] { new ChatMessage(ChatRole.System, "be helpful"), new ChatMessage(ChatRole.User, "hi") };
        var msgs2 = new[] { new ChatMessage(ChatRole.System, "be rude"), new ChatMessage(ChatRole.User, "hi") };

        await cached.GetResponseAsync(msgs1, null, ct);
        await cached.GetResponseAsync(msgs2, null, ct);
        // Different system messages => different key => two backend calls
        inner.RecordedCalls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SystemMessages_SameSystem_SameKey()
    {
        var inner = new FakeChatClient().EnqueueText("a").EnqueueText("miss");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var ct = TestContext.Current.CancellationToken;

        var msgs1 = new[] { new ChatMessage(ChatRole.System, "be helpful"), new ChatMessage(ChatRole.User, "hi") };
        var msgs2 = new[] { new ChatMessage(ChatRole.System, "be helpful"), new ChatMessage(ChatRole.User, "hi") };

        await cached.GetResponseAsync(msgs1, null, ct);
        var second = await cached.GetResponseAsync(msgs2, null, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task NoSystemMessages_OnlyUser_Works()
    {
        var inner = new FakeChatClient().EnqueueText("r").EnqueueText("miss");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "just a user msg") };
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, null, ct);
        var second = await cached.GetResponseAsync(msgs, null, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task MaxOutputTokens_Set_IsIncludedInKey()
    {
        // Different max token counts -> different keys
        var inner = new FakeChatClient().EnqueueText("a").EnqueueText("b");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, new ChatOptions { MaxOutputTokens = 50 }, ct);
        await cached.GetResponseAsync(msgs, new ChatOptions { MaxOutputTokens = 200 }, ct);
        inner.RecordedCalls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CoalesceStreamingUpdates_AffectsAdditionalValuesSpan_KeyIsStable()
    {
        // additionalValues span (which includes CoalesceStreamingUpdates=False by default) must
        // produce the same key on repeated calls â€” verifies the additionalValues foreach path is exercised.
        var inner = new FakeChatClient().EnqueueText("a").EnqueueText("miss");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, null, ct);
        var second = await cached.GetResponseAsync(msgs, null, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ResponseFormat_Json_WithSchema_DifferentSchemas_ProduceDifferentKeys()
    {
        var schema1 = System.Text.Json.JsonDocument.Parse("""{"type":"string"}""").RootElement;
        var schema2 = System.Text.Json.JsonDocument.Parse("""{"type":"number"}""").RootElement;

        var inner = new FakeChatClient().EnqueueText("a").EnqueueText("b");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema1) }, ct);
        await cached.GetResponseAsync(msgs, new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema2) }, ct);
        inner.RecordedCalls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ModelId_DifferentValues_ProduceDifferentKeys()
    {
        var inner = new FakeChatClient().EnqueueText("a").EnqueueText("b");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var ct = TestContext.Current.CancellationToken;

        await cached.GetResponseAsync(msgs, new ChatOptions { ModelId = "model-a" }, ct);
        await cached.GetResponseAsync(msgs, new ChatOptions { ModelId = "model-b" }, ct);
        inner.RecordedCalls.Count.ShouldBe(2);
    }

    [Fact]
    public void GetCacheKey_NullAdditionalValue_DoesNotThrow_KeyIsStable()
    {
        // Exercises the `v?.ToString() ?? "null"` null-value branch in the additionalValues loop
        var inner = new FakeChatClient();
        var client = new ExposedCachingClient(WithModel(inner), MemCache());
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };

        // Pass a span that contains a null element
        var key1 = client.CallGetCacheKey(msgs, null, [null]);
        var key2 = client.CallGetCacheKey(msgs, null, [null]);
        key1.ShouldBe(key2);
        key1.Length.ShouldBe(64); // SHA256 hex = 64 chars
    }

    [Fact]
    public async Task Messages_AsIEnumerable_NonList_IsHandled()
    {
        // Exercises the `messages as IList<ChatMessage> ?? messages.ToList()` fallback branch
        var inner = new FakeChatClient().EnqueueText("a").EnqueueText("miss");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache());
        var ct = TestContext.Current.CancellationToken;

        // Pass a non-IList IEnumerable<ChatMessage>
        static IEnumerable<ChatMessage> AsEnumerable()
        {
            yield return new ChatMessage(ChatRole.User, "hello");
        }

        await cached.GetResponseAsync(AsEnumerable(), null, ct);
        var second = await cached.GetResponseAsync(AsEnumerable(), null, ct);
        second.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    // C2 â€” streaming cache hit (CoalesceStreamingUpdates=true, default) annotates an update
    [Fact]
    public async Task StreamingSecondIdenticalCall_IsCacheHit_AnnotatesFirstUpdate()
    {
        var inner = new FakeChatClient()
            .EnqueueStreamingChunks("[[ ## A ## ]]\nParis")
            .EnqueueStreamingChunks("should-not-be-used");
        var cache = MemCache();
        var cached = new AmpelumCachingChatClient(WithModel(inner), cache);
        // Default CoalesceStreamingUpdates=true: ReadCacheAsync path is used for streaming cache hits
        var msgs = new[] { new ChatMessage(ChatRole.User, "x") };
        var opts = new ChatOptions { Temperature = 0, ModelId = "m", MaxOutputTokens = 100 };
        var ct = TestContext.Current.CancellationToken;

        // First call â€” cache miss
        var firstUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in cached.GetStreamingResponseAsync(msgs, opts, ct))
            firstUpdates.Add(u);
        (firstUpdates.Any(u => u.AdditionalProperties?.ContainsKey("SignalGrid.Ampelum.cache_hit") == true)).ShouldBeFalse();

        // Second call â€” cache hit; SignalGrid.Ampelum.cache_hit is carried by one of the updates
        var secondUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in cached.GetStreamingResponseAsync(msgs, opts, ct))
            secondUpdates.Add(u);
        secondUpdates.Count.ShouldBeGreaterThan(0);
        var hitUpdate = secondUpdates.FirstOrDefault(u => u.AdditionalProperties?.ContainsKey("SignalGrid.Ampelum.cache_hit") == true);
        hitUpdate.ShouldNotBeNull();
        hitUpdate!.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    // C2 â€” streaming cache hit (CoalesceStreamingUpdates=false) exercises ReadCacheStreamingAsync override
    [Fact]
    public async Task StreamingSecondIdenticalCall_CoalesceOff_IsCacheHit_AnnotatesFirstUpdate()
    {
        var inner = new FakeChatClient()
            .EnqueueStreamingChunks("[[ ## A ## ]]\nMadrid")
            .EnqueueStreamingChunks("should-not-be-used");
        var cache = MemCache();
        var cached = new AmpelumCachingChatClient(WithModel(inner), cache)
        {
            CoalesceStreamingUpdates = false  // forces ReadCacheStreamingAsync path
        };
        var msgs = new[] { new ChatMessage(ChatRole.User, "q2") };
        var opts = new ChatOptions { Temperature = 0 };
        var ct = TestContext.Current.CancellationToken;

        // First call â€” cache miss; populates cache via WriteCacheStreamingAsync
        await foreach (var u in cached.GetStreamingResponseAsync(msgs, opts, ct)) { }

        // Second call â€” cache hit via ReadCacheStreamingAsync
        var secondUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in cached.GetStreamingResponseAsync(msgs, opts, ct))
            secondUpdates.Add(u);
        secondUpdates.Count.ShouldBeGreaterThan(0);
        var hitUpdate = secondUpdates.FirstOrDefault(u => u.AdditionalProperties?.ContainsKey("SignalGrid.Ampelum.cache_hit") == true);
        hitUpdate.ShouldNotBeNull();
        hitUpdate!.AdditionalProperties!["SignalGrid.Ampelum.cache_hit"].ShouldBe(true);
        inner.RecordedCalls.Count.ShouldBe(1);
    }

    // C2 â€” streaming cache miss does NOT annotate updates
    [Fact]
    public async Task StreamingFirstCall_IsCacheMiss_DoesNotAnnotateUpdates()
    {
        var inner = new FakeChatClient()
            .EnqueueStreamingChunks("[[ ## A ## ]]\nLondon");
        var cached = new AmpelumCachingChatClient(WithModel(inner), MemCache())
        {
            CoalesceStreamingUpdates = false  // ensures ReadCacheStreamingAsync miss path is exercised
        };
        var msgs = new[] { new ChatMessage(ChatRole.User, "q") };
        var ct = TestContext.Current.CancellationToken;

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in cached.GetStreamingResponseAsync(msgs, null, ct))
            updates.Add(u);
        updates.Any(u => u.AdditionalProperties?.ContainsKey("SignalGrid.Ampelum.cache_hit") == true).ShouldBeFalse();
        inner.RecordedCalls.Count.ShouldBe(1);
    }

}
