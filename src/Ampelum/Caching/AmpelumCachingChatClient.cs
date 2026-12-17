using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;

namespace SignalGrid.Ampelum.Caching;

/// <summary>
/// Subclass of MEAI's <see cref="DistributedCachingChatClient"/> that keys each request with
/// <see cref="TokenCache.BuildKey"/>. Annotates cache-hit responses via
/// <c>ChatResponse.AdditionalProperties["SignalGrid.Ampelum.cache_hit"] = true</c>.
/// </summary>
/// <remarks>
/// The key covers the whole request (see <see cref="TokenCache.BuildKey"/>), plus the client's default
/// model id and provider address, and the stream flag. A request the key cannot represent throws
/// <see cref="NotSupportedException"/>. An empty, cut-off or filtered answer, or a failed call, is not stored.
/// </remarks>
public class AmpelumCachingChatClient : DistributedCachingChatClient
{
    const byte UnitSep = 0x1F; // field separator within the hash buffer

    /// <summary>
    /// Initialises a new <see cref="AmpelumCachingChatClient"/> that wraps <paramref name="innerClient"/>
    /// and persists serialised responses in <paramref name="storage"/>.
    /// </summary>
    /// <param name="innerClient">The downstream <see cref="IChatClient"/> to delegate cache misses to.</param>
    /// <param name="storage">The <see cref="IDistributedCache"/> backing store.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="innerClient"/> or <paramref name="storage"/> is <see langword="null"/>.</exception>
    public AmpelumCachingChatClient(IChatClient innerClient, IDistributedCache storage)
        : base(innerClient, storage)
    {
        // Null validation for both parameters is performed by the base constructor chain.
        // ArgumentNullException for innerClient: thrown by DelegatingChatClient.
        // ArgumentNullException for storage: thrown by DistributedCachingChatClient.
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Spec Â§4.7.1 mentions an explicit <c>"stream"</c> discriminator written at the end of the hash
    /// buffer. This is intentionally omitted here: MEAI's <c>CachingChatClient</c> already provides
    /// the discriminator by passing a boxed <see langword="true"/> (streaming) or <see langword="false"/>
    /// (non-streaming) as the first element of <paramref name="additionalValues"/> when it invokes this
    /// method, so the <c>foreach (var v in additionalValues)</c> loop below naturally includes it in the
    /// SHA-256 input. Adding a redundant <c>"stream"</c> field would produce a different key from what
    /// the base class expects, breaking cross-call cache sharing.
    /// </remarks>
    protected override string GetCacheKey(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        params ReadOnlySpan<object?> additionalValues)
    {
        if (!TokenCache.IsCacheable(options))
            throw new NotSupportedException(
                "Request cannot be cached: it carries RawRepresentationFactory, a ContinuationToken or " +
                "AllowBackgroundResponses, which the cache key cannot represent.");

        var metadata = GetService(typeof(ChatClientMetadata)) as ChatClientMetadata;
        if (string.IsNullOrEmpty(options?.ModelId) && string.IsNullOrEmpty(metadata?.DefaultModelId))
            throw new NotSupportedException(
                "Request cannot be cached: neither the request (ModelId) nor the client (default model id) names a model, " +
                "so two models could share one key.");

        using var buf = new System.IO.MemoryStream();
        WriteField(buf, Utf8(TokenCache.BuildKey(messages, options)));       // the whole request
        WriteField(buf, Utf8(metadata?.DefaultModelId ?? ""));               // client default model id
        WriteField(buf, Utf8(metadata?.ProviderUri?.ToString() ?? ""));      // server address
        foreach (var v in additionalValues)
            WriteField(buf, Utf8(v?.ToString() ?? "null")); // includes MEAI's stream/non-stream discriminator

        return Convert.ToHexStringLower(SHA256.HashData(buf.ToArray()));
    }

    /// <summary>Stores a response only when it is a real answer (see <see cref="IsStorable"/>).</summary>
    protected override Task WriteCacheAsync(string key, ChatResponse value, CancellationToken cancellationToken) =>
        IsStorable(value)
            ? base.WriteCacheAsync(key, value, cancellationToken)
            : SkipStore(key, value.FinishReason);

    /// <summary>Stores streamed updates only when the coalesced answer is a real answer.</summary>
    protected override Task WriteCacheStreamingAsync(
        string key, IReadOnlyList<ChatResponseUpdate> updates, CancellationToken cancellationToken)
    {
        var response = updates.ToChatResponse();
        return IsStorable(response)
            ? base.WriteCacheStreamingAsync(key, updates, cancellationToken)
            : SkipStore(key, response.FinishReason);
    }

    // An answer is stored when it has text or a tool call, and was not cut off or filtered.
    static bool IsStorable(ChatResponse response) =>
        response.FinishReason != ChatFinishReason.Length
        && response.FinishReason != ChatFinishReason.ContentFilter
        && (!string.IsNullOrWhiteSpace(response.Text)
            || response.Messages.Any(m => m.Contents.Any(c => c is FunctionCallContent)));

    static Task SkipStore(string key, ChatFinishReason? reason)
    {
        E2ETrace.Log($"NOT STORED (bad answer, finish={reason?.Value ?? "none"}) key={key[..Math.Min(8, key.Length)]}...");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reads a cached response by key. If a hit is found, stamps
    /// <c>AdditionalProperties["SignalGrid.Ampelum.cache_hit"] = true</c> before returning.
    /// </summary>
    protected override async Task<ChatResponse?> ReadCacheAsync(string key, CancellationToken cancellationToken)
    {
        var response = await base.ReadCacheAsync(key, cancellationToken).ConfigureAwait(false);
        if (response is not null)
        {
            E2ETrace.Log($"CACHE HIT (non-streaming) key={key[..Math.Min(8, key.Length)]}...");
            (response.AdditionalProperties ??= new AdditionalPropertiesDictionary())["SignalGrid.Ampelum.cache_hit"] = true;
        }
        else
            E2ETrace.Log($"CACHE MISS (non-streaming) key={key[..Math.Min(8, key.Length)]}...");
        return response;
    }

    /// <summary>
    /// Reads cached streaming updates by key. If a hit is found, stamps
    /// <c>AdditionalProperties["SignalGrid.Ampelum.cache_hit"] = true</c> on the first update before returning.
    /// </summary>
    protected override async Task<IReadOnlyList<ChatResponseUpdate>?> ReadCacheStreamingAsync(
        string key, CancellationToken cancellationToken)
    {
        var updates = await base.ReadCacheStreamingAsync(key, cancellationToken).ConfigureAwait(false);
        if (updates is not null && updates.Count > 0)
        {
            E2ETrace.Log($"CACHE HIT (streaming) key={key[..Math.Min(8, key.Length)]}...");
            (updates[0].AdditionalProperties ??= new AdditionalPropertiesDictionary())["SignalGrid.Ampelum.cache_hit"] = true;
        }
        else
            E2ETrace.Log($"CACHE MISS (streaming) key={key[..Math.Min(8, key.Length)]}...");
        return updates;
    }

    // ---- private helpers -----------------------------------------------------------------------

    static void WriteField(System.IO.MemoryStream s, byte[] bytes)
    {
        s.Write(bytes);
        s.WriteByte(UnitSep);
    }

    static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

}
