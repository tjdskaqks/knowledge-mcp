using System.Collections.Concurrent;
using System.Diagnostics;

namespace KnowledgeMcp.Storage;

public sealed record ReadCacheStats(
    long Hits,
    long Misses,
    double HitRate,
    int EntryCount,
    long EstimatedCharsSaved,
    long EstimatedTokensSaved);

public sealed class ReadCache(KnowledgeDb db, TimeSpan? ttl = null, int capacity = 512)
{
    private readonly long _ttlTimestampTicks = Math.Max(
        1L,
        (long)Math.Ceiling((ttl ?? TimeSpan.FromSeconds(60)).TotalSeconds * Stopwatch.Frequency));
    private readonly int _capacity = Math.Max(16, capacity);
    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private long _hitCount;
    private long _missCount;
    private long _estimatedCharsSaved;

    internal int HitCount => (int)Volatile.Read(ref _hitCount);

    public void RecordCharsSaved(long chars)
    {
        if (chars > 0)
        {
            Interlocked.Add(ref _estimatedCharsSaved, chars);
        }
    }

    public ReadCacheStats GetStats()
    {
        var hits = Volatile.Read(ref _hitCount);
        var misses = Volatile.Read(ref _missCount);
        var total = hits + misses;
        var hitRate = total > 0 ? Math.Round((double)hits / total, 4) : 0.0;
        var charsSaved = Volatile.Read(ref _estimatedCharsSaved);
        return new ReadCacheStats(
            Hits: hits,
            Misses: misses,
            HitRate: hitRate,
            EntryCount: _entries.Count,
            EstimatedCharsSaved: charsSaved,
            EstimatedTokensSaved: charsSaved > 0 ? (charsSaved + 2) / 3 : 0);
    }

    public ValueTask<T> GetOrAddAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken ct = default,
        Func<long>? writeGenProvider = null)
    {
        var gen = writeGenProvider is not null ? writeGenProvider() : db.GetWriteGenerationFast();
        var nowTs = Stopwatch.GetTimestamp();

        if (_entries.TryGetValue(key, out var existing)
            && existing.WriteGen == gen
            && nowTs - existing.StoredTimestamp <= _ttlTimestampTicks
            && existing.Value is T typed)
        {
            Interlocked.Increment(ref _hitCount);
            return new ValueTask<T>(typed);
        }

        return GetOrAddSlowAsync(key, gen, factory, ct);
    }

    private async ValueTask<T> GetOrAddSlowAsync<T>(
        string key,
        long initialGen,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _missCount);
        var created = await factory(ct);
        var nowTs = Stopwatch.GetTimestamp();

        if (_entries.Count >= _capacity)
        {
            EvictStaleOrOldest(nowTs);
        }

        // Prevent a slow reader from overwriting an entry stored by a newer write generation.
        if (_entries.TryGetValue(key, out var current) && current.WriteGen > initialGen)
        {
            return created;
        }

        _entries[key] = new CacheEntry(initialGen, nowTs, created);
        return created;
    }

    private void EvictStaleOrOldest(long nowTs)
    {
        // 1. Remove TTL-expired entries first without wiping hot entries.
        foreach (var kv in _entries)
        {
            if (nowTs - kv.Value.StoredTimestamp > _ttlTimestampTicks)
            {
                _entries.TryRemove(kv.Key, out _);
            }
        }

        if (_entries.Count < _capacity)
        {
            return;
        }

        // 2. Evict oldest 25% by StoredTimestamp so hot cache stays warm.
        var toEvict = Math.Max(1, _capacity / 4);
        var snapshot = _entries.ToArray();
        Array.Sort(snapshot, static (a, b) => a.Value.StoredTimestamp.CompareTo(b.Value.StoredTimestamp));
        var limit = Math.Min(toEvict, snapshot.Length);
        for (var i = 0; i < limit; i++)
        {
            _entries.TryRemove(snapshot[i].Key, out _);
        }
    }

    private sealed record CacheEntry(long WriteGen, long StoredTimestamp, object? Value);
}
