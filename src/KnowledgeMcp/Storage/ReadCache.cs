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
        CancellationToken ct = default)
    {
        var gen = db.GetWriteGenerationFast();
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

        if (_entries.Count >= _capacity)
        {
            _entries.Clear();
        }

        _entries[key] = new CacheEntry(initialGen, Stopwatch.GetTimestamp(), created);
        return created;
    }

    private sealed record CacheEntry(long WriteGen, long StoredTimestamp, object? Value);
}
