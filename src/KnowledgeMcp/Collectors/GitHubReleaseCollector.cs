using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Collectors;

public sealed class GitHubReleaseCollector(HttpClient httpClient, IReadOnlyList<string>? repositories = null)
{
    public static readonly IReadOnlyList<string> DefaultRepositories =
    [
        "modelcontextprotocol/specification",
        "google-gemini/gemini-cli",
        "heygen-com/hyperframes",
        "remotion-dev/remotion"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IReadOnlyList<string> _repositories = repositories ?? DefaultRepositories;

    public async Task<IReadOnlyList<KnowledgeDocument>> CollectAsync(
        Action<string>? warn = null,
        CancellationToken ct = default)
    {
        var results = new List<KnowledgeDocument>();
        var now = DateTimeOffset.UtcNow;

        foreach (var repo in _repositories)
        {
            var url = $"https://api.github.com/repos/{repo}/releases?per_page=5";
            using var request = GitHubSearchCollector.CreateGitHubRequest(url);
            using var response = await httpClient.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                warn?.Invoke($"GitHub releases for {repo} returned {(int)response.StatusCode}");
                continue;
            }

            var releases = await response.Content.ReadFromJsonAsync<List<GitHubReleaseItem>>(JsonOptions, ct);
            if (releases is null || releases.Count == 0)
            {
                continue;
            }

            foreach (var release in releases)
            {
                if (release.Draft || string.IsNullOrWhiteSpace(release.TagName))
                {
                    continue;
                }

                var tag = release.TagName.Trim();
                var title = string.IsNullOrWhiteSpace(release.Name)
                    ? $"{repo} {tag}"
                    : $"{repo} {TextFormatting.CollapseWhitespace(release.Name)}";

                var summary = TextFormatting.ExtractSummaryFromMarkdown(release.Body, title);
                var publishedAt = release.PublishedAt ?? release.CreatedAt ?? now;

                var body = new StringBuilder();
                body.AppendLine($"# {title}");
                body.AppendLine();
                if (!string.IsNullOrWhiteSpace(release.HtmlUrl))
                {
                    body.AppendLine($"- **Release URL:** {release.HtmlUrl}");
                    body.AppendLine();
                }

                if (!string.IsNullOrWhiteSpace(release.Body))
                {
                    body.AppendLine(release.Body.Trim());
                }

                results.Add(new KnowledgeDocument(
                    Id: $"rel:{repo.ToLowerInvariant()}@{tag.ToLowerInvariant()}",
                    Kind: "release",
                    Title: title,
                    SourceUrl: release.HtmlUrl,
                    PublishedAt: publishedAt,
                    OneLineSummary: summary,
                    Tags: $"release,{repo.Split('/').Last().ToLowerInvariant()}",
                    BodyMd: body.ToString().TrimEnd(),
                    CollectedAt: now));
            }
        }

        return results;
    }

    private sealed record GitHubReleaseItem(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
        [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("body")] string? Body);
}
