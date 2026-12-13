using System.Collections.Concurrent;

namespace KnowledgeMcp.Storage;

public sealed class ReadCache(KnowledgeDb db, TimeSpan? ttl = null, int capacity = 512)
{
    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromSeconds(60);
    private readonly int _capacity = Math.Max(16, capacity);
    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private int _hitCount;

    internal int HitCount => Volatile.Read(ref _hitCount);

    public async Task<T> GetOrAddAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken ct = default)
    {
        var gen = await db.GetWriteGenerationAsync(ct);
        var nowTicks = DateTime.UtcNow.Ticks;

        if (_entries.TryGetValue(key, out var existing)
            && existing.WriteGen == gen
            && nowTicks - existing.StoredUtcTicks <= _ttl.Ticks
            && existing.Value is T typed)
        {
            Interlocked.Increment(ref _hitCount);
            return typed;
        }

        var created = await factory(ct);

        if (_entries.Count >= _capacity)
        {
            _entries.Clear();
        }

        _entries[key] = new CacheEntry(gen, DateTime.UtcNow.Ticks, created);
        return created;
    }

    private sealed record CacheEntry(long WriteGen, long StoredUtcTicks, object? Value);
}
