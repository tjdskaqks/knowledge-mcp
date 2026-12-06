using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Collectors;

public sealed class GitHubSearchCollector(HttpClient httpClient)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<KnowledgeDocument>> CollectAsync(
        Action<string>? warn = null,
        CancellationToken ct = default)
    {
        var sevenDaysAgo = DateTimeOffset.UtcNow.AddDays(-7).ToString("yyyy-MM-dd");
        var queries = new (string Kind, string Url)[]
        {
            ("trend", $"https://api.github.com/search/repositories?q={Uri.EscapeDataString($"created:>{sevenDaysAgo}")}&sort=stars&order=desc&per_page=15"),
            ("skill", $"https://api.github.com/search/repositories?q={Uri.EscapeDataString("topic:mcp")}&sort=updated&order=desc&per_page=15"),
            ("skill", $"https://api.github.com/search/repositories?q={Uri.EscapeDataString("topic:agent-skills")}&sort=updated&order=desc&per_page=15")
        };

        var byId = new Dictionary<string, KnowledgeDocument>(StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;

        foreach (var (kind, url) in queries)
        {
            using var request = CreateGitHubRequest(url);
            using var response = await httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                warn?.Invoke($"GitHub search ({kind}) returned {(int)response.StatusCode} for {url}");
                continue;
            }

            var payload = await response.Content.ReadFromJsonAsync<GitHubSearchResponse>(JsonOptions, ct);
            if (payload?.Items is null)
            {
                continue;
            }

            foreach (var repo in payload.Items)
            {
                if (string.IsNullOrWhiteSpace(repo.FullName))
                {
                    continue;
                }

                var fullName = repo.FullName.Trim();
                var id = $"gh:{fullName.ToLowerInvariant()}";
                if (byId.ContainsKey(id))
                {
                    continue;
                }

                var fallbackDesc = $"{fullName} ({repo.Language ?? "Unknown"}, ★{repo.StargazersCount})";
                var summary = TextFormatting.NormalizeSummary(repo.Description, fallbackDesc);

                var tagParts = new List<string> { kind };
                if (!string.IsNullOrWhiteSpace(repo.Language))
                {
                    tagParts.Add(repo.Language.Trim().ToLowerInvariant());
                }

                if (repo.Topics is not null)
                {
                    foreach (var topic in repo.Topics.Where(static t => !string.IsNullOrWhiteSpace(t)).Take(6))
                    {
                        var normalized = topic.Trim().ToLowerInvariant();
                        if (!tagParts.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                        {
                            tagParts.Add(normalized);
                        }
                    }
                }

                var publishedAt = repo.PushedAt ?? repo.CreatedAt ?? now;
                var body = new StringBuilder();
                body.AppendLine($"# {fullName}");
                body.AppendLine();
                if (!string.IsNullOrWhiteSpace(repo.Description))
                {
                    body.AppendLine(repo.Description.Trim());
                    body.AppendLine();
                }

                body.AppendLine($"- **Stars:** {repo.StargazersCount}");
                body.AppendLine($"- **Language:** {repo.Language ?? "Unknown"}");
                body.AppendLine($"- **URL:** {repo.HtmlUrl}");
                if (repo.Topics is { Count: > 0 })
                {
                    body.AppendLine($"- **Topics:** {string.Join(", ", repo.Topics)}");
                }

                byId[id] = new KnowledgeDocument(
                    Id: id,
                    Kind: kind,
                    Title: fullName,
                    SourceUrl: repo.HtmlUrl,
                    PublishedAt: publishedAt,
                    OneLineSummary: summary,
                    Tags: string.Join(",", tagParts),
                    BodyMd: body.ToString().TrimEnd(),
                    CollectedAt: now);
            }
        }

        return byId.Values.ToList();
    }

    internal static HttpRequestMessage CreateGitHubRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("KnowledgeMcp/1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN")
            ?? Environment.GetEnvironmentVariable("GITHUB_PAT");
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        }

        return request;
    }

    private sealed record GitHubSearchResponse(
        [property: JsonPropertyName("items")] List<GitHubRepoItem>? Items);

    private sealed record GitHubRepoItem(
        [property: JsonPropertyName("full_name")] string? FullName,
        [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("stargazers_count")] int StargazersCount,
        [property: JsonPropertyName("language")] string? Language,
        [property: JsonPropertyName("topics")] List<string>? Topics,
        [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
        [property: JsonPropertyName("pushed_at")] DateTimeOffset? PushedAt);
}
