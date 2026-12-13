namespace KnowledgeMcp.Storage;

public static class RankFusion
{
    public const double DefaultK = 60.0;

    public static IReadOnlyList<T> Fuse<T>(
        IReadOnlyList<T> lexical,
        IReadOnlyList<T> semantic,
        Func<T, string> idSelector,
        Func<T, string> tieBreakDescSelector,
        int limit,
        Func<T, double>? boost = null,
        double k = DefaultK)
    {
        if (limit <= 0)
        {
            return [];
        }

        if (lexical.Count == 0 && semantic.Count == 0)
        {
            return [];
        }

        var scores = new Dictionary<string, (T Item, double Score)>(lexical.Count + semantic.Count, StringComparer.Ordinal);

        for (var i = 0; i < lexical.Count; i++)
        {
            var item = lexical[i];
            var id = idSelector(item);
            var rrf = 1.0 / (k + i + 1);
            scores[id] = (item, rrf);
        }

        for (var i = 0; i < semantic.Count; i++)
        {
            var item = semantic[i];
            var id = idSelector(item);
            var rrf = 1.0 / (k + i + 1);
            scores[id] = scores.TryGetValue(id, out var existing)
                ? (existing.Item, existing.Score + rrf)
                : (item, rrf);
        }

        if (boost is not null)
        {
            foreach (var key in scores.Keys.ToArray())
            {
                var entry = scores[key];
                var extra = boost(entry.Item);
                if (extra != 0.0)
                {
                    scores[key] = (entry.Item, entry.Score + extra);
                }
            }
        }

        return
        [
            .. scores.Values
                .OrderByDescending(static x => x.Score)
                .ThenByDescending(x => tieBreakDescSelector(x.Item), StringComparer.Ordinal)
                .Take(limit)
                .Select(static x => x.Item)
        ];
    }
}
