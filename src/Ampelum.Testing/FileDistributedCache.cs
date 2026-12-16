using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using SignalGrid.Ampelum;

namespace SignalGrid.Ampelum.Testing;

/// <summary>
/// A simple file-based <see cref="IDistributedCache"/> that persists cache entries
/// as JSON files in a directory. Survives process restarts, enabling cross-session
/// cache sharing for E2E tests.
/// </summary>
public sealed class FileDistributedCache : IDistributedCache
{
    private readonly string _directory;

    /// <summary>Test seam: runs after the temporary file is written and before it replaces the entry.</summary>
    internal Action? BeforeSwap { get; set; }

    /// <summary>
    /// Creates a file-backed cache in <paramref name="directory"/>.
    /// The directory is created if it doesn't exist.
    /// </summary>
    public FileDistributedCache(string directory)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        System.IO.Directory.CreateDirectory(_directory);
        E2ETrace.Log($"FileDistributedCache CTOR directory={_directory}");
    }

    /// <inheritdoc/>
    public byte[]? Get(string key) => GetAsync(key).GetAwaiter().GetResult();

    /// <inheritdoc/>
    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        var path = KeyToPath(key);
        E2ETrace.Log($"GET {key} -> path={path}");

        if (!File.Exists(path))
        {
            E2ETrace.Log($"  MISS (file not found)");
            return null;
        }

        var entry = await ReadEntryAsync(path, token).ConfigureAwait(false);

        // Check expiry (absolute)
        if (entry.AbsoluteExpiration is DateTimeOffset exp && exp <= DateTimeOffset.UtcNow)
        {
            E2ETrace.Log($"  EXPIRED (absolute {exp})");
            SafeDelete(path);
            return null;
        }

        // Check sliding expiry
        if (entry.LastAccessed is DateTimeOffset last && entry.SlidingExpiration is TimeSpan sliding)
        {
            if (last + sliding <= DateTimeOffset.UtcNow)
            {
                E2ETrace.Log($"  EXPIRED (sliding {last}+{sliding})");
                SafeDelete(path);
                return null;
            }
            // Touch to extend sliding window
            entry.LastAccessed = DateTimeOffset.UtcNow;
            await WriteEntryAsync(path, entry, token).ConfigureAwait(false);
        }

        E2ETrace.Log($"  HIT (len={entry.Value.Length})");
        return Convert.FromBase64String(entry.Value);
    }

    /// <inheritdoc/>
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        => SetAsync(key, value, options).GetAwaiter().GetResult();

    /// <inheritdoc/>
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options,
        CancellationToken token = default)
    {
        var entry = new CacheEntry
        {
            Value = Convert.ToBase64String(value),
            AbsoluteExpiration = options.AbsoluteExpiration,
            SlidingExpiration = options.SlidingExpiration,
            LastAccessed = DateTimeOffset.UtcNow,
        };
        var path = KeyToPath(key);
        E2ETrace.Log($"SET {key} -> {path} (valuelen={value.Length})");
        return WriteEntryAsync(path, entry, token);
    }

    /// <inheritdoc/>
    public void Refresh(string key) => RefreshAsync(key).GetAwaiter().GetResult();

    /// <inheritdoc/>
    public async Task RefreshAsync(string key, CancellationToken token = default)
    {
        var path = KeyToPath(key);
        if (!File.Exists(path)) return;

        var entry = await ReadEntryAsync(path, token).ConfigureAwait(false);
        entry.LastAccessed = DateTimeOffset.UtcNow;
        await WriteEntryAsync(path, entry, token).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Remove(string key) => RemoveAsync(key).GetAwaiter().GetResult();

    /// <inheritdoc/>
    public Task RemoveAsync(string key, CancellationToken token = default)
    {
        SafeDelete(KeyToPath(key));
        return Task.CompletedTask;
    }

    private string KeyToPath(string key)
    {
        // Sanitize key for filesystem
        var safe = string.Join("_", key.Split(Path.GetInvalidFileNameChars()));
        return Path.Combine(_directory, safe + ".json");
    }

    // A damaged entry is an error, not a miss: it throws and names the file. It is not deleted here.
    private static async Task<CacheEntry> ReadEntryAsync(string path, CancellationToken token)
    {
        var json = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
        CacheEntry? entry;
        try
        {
            entry = JsonSerializer.Deserialize<CacheEntry>(json);
        }
        catch (JsonException ex)
        {
            E2ETrace.Log($"  DAMAGED (json) {path}: {ex.Message}");
            throw new InvalidDataException($"Cache entry '{path}' is damaged (not valid JSON).", ex);
        }
        if (entry is null)
        {
            E2ETrace.Log($"  DAMAGED (null) {path}");
            throw new InvalidDataException($"Cache entry '{path}' is damaged (empty entry).");
        }
        return entry;
    }

    // Write to a temporary file, then move it over the target: a write that dies before the move leaves the old entry whole.
    private async Task WriteEntryAsync(string path, CacheEntry entry, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(entry);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        E2ETrace.Log($"  WRITE {path} via {temp} ({json.Length} chars)");
        try
        {
            await File.WriteAllTextAsync(temp, json, token).ConfigureAwait(false);
            BeforeSwap?.Invoke();
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp); // nothing left after a successful move; removes the temporary file after a failure
        }
    }

    private static void SafeDelete(string path)
    {
        try { File.Delete(path); } catch { /* best-effort */ }
    }

    private sealed class CacheEntry
    {
        public string Value { get; set; } = "";
        public DateTimeOffset? AbsoluteExpiration { get; set; }
        public TimeSpan? SlidingExpiration { get; set; }
        public DateTimeOffset? LastAccessed { get; set; }
    }
}
