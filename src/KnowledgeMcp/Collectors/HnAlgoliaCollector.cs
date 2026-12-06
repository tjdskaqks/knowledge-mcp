using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Collectors;

public sealed class HnAlgoliaCollector(HttpClient httpClient)
{
    private const string Endpoint = "https://hn.algolia.com/api/v1/search?tags=front_page&hitsPerPage=30";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<KnowledgeDocument>> CollectAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.UserAgent.ParseAdd("KnowledgeMcp/1.0");

        using var response = await httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<AlgoliaResponse>(JsonOptions, ct);
        if (payload?.Hits is null || payload.Hits.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.UtcNow;
        var results = new List<KnowledgeDocument>(payload.Hits.Count);

        foreach (var hit in payload.Hits)
        {
            if (string.IsNullOrWhiteSpace(hit.ObjectId) || string.IsNullOrWhiteSpace(hit.Title))
            {
                continue;
            }

            var hnLink = $"https://news.ycombinator.com/item?id={hit.ObjectId}";
            var sourceUrl = string.IsNullOrWhiteSpace(hit.Url) ? hnLink : hit.Url.Trim();
            var title = TextFormatting.CollapseWhitespace(hit.Title);
            var points = hit.Points ?? 0;
            var comments = hit.NumComments ?? 0;
            var publishedAt = hit.CreatedAt ?? now;

            var summary = TextFormatting.NormalizeSummary(
                $"{title} (HN {points}pts, {comments} comments)",
                title);

            var body = new StringBuilder();
            body.AppendLine($"# {title}");
            body.AppendLine();
            body.AppendLine($"- **HN Points:** {points} | **Comments:** {comments}");
            body.AppendLine($"- **Discussion:** {hnLink}");
            if (!string.Equals(sourceUrl, hnLink, StringComparison.OrdinalIgnoreCase))
            {
                body.AppendLine($"- **Article URL:** {sourceUrl}");
            }

            if (!string.IsNullOrWhiteSpace(hit.StoryText))
            {
                body.AppendLine();
                body.AppendLine(hit.StoryText.Trim());
            }

            results.Add(new KnowledgeDocument(
                Id: $"hn:{hit.ObjectId.Trim()}",
                Kind: "hn",
                Title: title,
                SourceUrl: sourceUrl,
                PublishedAt: publishedAt,
                OneLineSummary: summary,
                Tags: "hn,front_page",
                BodyMd: body.ToString().TrimEnd(),
                CollectedAt: now));
        }

        return results;
    }

    private sealed record AlgoliaResponse(
        [property: JsonPropertyName("hits")] List<AlgoliaHit>? Hits);

    private sealed record AlgoliaHit(
        [property: JsonPropertyName("objectID")] string? ObjectId,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("points")] int? Points,
        [property: JsonPropertyName("num_comments")] int? NumComments,
        [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("story_text")] string? StoryText);
}
