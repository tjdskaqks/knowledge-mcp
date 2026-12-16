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
        if (limit <= 0 || (lexical.Count == 0 && semantic.Count == 0))
        {
            return [];
        }

        var scores = new Dictionary<string, (T Item, double Score)>(lexical.Count + semantic.Count, StringComparer.Ordinal);

        for (var i = 0; i < lexical.Count; i++)
        {
            var item = lexical[i];
            var id = idSelector(item);
            scores[id] = (item, 1.0 / (k + i + 1));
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

        return SortTopLimit(scores, tieBreakDescSelector, limit, boost);
    }

    public static IReadOnlyList<T> FuseMany<T>(
        IReadOnlyList<IReadOnlyList<T>> rankedLists,
        Func<T, string> idSelector,
        Func<T, string> tieBreakDescSelector,
        int limit,
        double k = DefaultK)
    {
        if (limit <= 0 || rankedLists.Count == 0)
        {
            return [];
        }

        var totalEstimate = 0;
        for (var i = 0; i < rankedLists.Count; i++)
        {
            totalEstimate += rankedLists[i].Count;
        }

        if (totalEstimate == 0)
        {
            return [];
        }

        var scores = new Dictionary<string, (T Item, double Score)>(totalEstimate, StringComparer.Ordinal);
        for (var l = 0; l < rankedLists.Count; l++)
        {
            var list = rankedLists[l];
            for (var r = 0; r < list.Count; r++)
            {
                var item = list[r];
                var id = idSelector(item);
                var rrf = 1.0 / (k + r + 1);
                scores[id] = scores.TryGetValue(id, out var existing)
                    ? (existing.Item, existing.Score + rrf)
                    : (item, rrf);
            }
        }

        return SortTopLimit(scores, tieBreakDescSelector, limit, boost: null);
    }

    public static IReadOnlyList<T> MergeUnique<T>(
        IReadOnlyList<T> primary,
        IReadOnlyList<T> secondary,
        Func<T, string> idSelector,
        int limit)
    {
        if (limit <= 0)
        {
            return [];
        }

        if (primary.Count == 0 && secondary.Count == 0)
        {
            return [];
        }

        var merged = new List<T>(Math.Min(limit, primary.Count + secondary.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < primary.Count && merged.Count < limit; i++)
        {
            var item = primary[i];
            if (seen.Add(idSelector(item)))
            {
                merged.Add(item);
            }
        }

        for (var i = 0; i < secondary.Count && merged.Count < limit; i++)
        {
            var item = secondary[i];
            if (seen.Add(idSelector(item)))
            {
                merged.Add(item);
            }
        }

        return merged;
    }

    private static T[] SortTopLimit<T>(
        Dictionary<string, (T Item, double Score)> scores,
        Func<T, string> tieBreakDescSelector,
        int limit,
        Func<T, double>? boost)
    {
        var count = scores.Count;
        if (count == 0)
        {
            return [];
        }

        var ranked = new (T Item, double Score, string TieBreak)[count];
        var idx = 0;
        foreach (var entry in scores.Values)
        {
            var score = boost is null ? entry.Score : entry.Score + boost(entry.Item);
            ranked[idx++] = (entry.Item, score, tieBreakDescSelector(entry.Item));
        }

        Array.Sort(ranked, static (a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : StringComparer.Ordinal.Compare(b.TieBreak, a.TieBreak);
        });

        var take = Math.Min(limit, count);
        var result = new T[take];
        for (var i = 0; i < take; i++)
        {
            result[i] = ranked[i].Item;
        }

        return result;
    }
}
