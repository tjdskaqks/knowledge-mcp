using System.Net;
using System.Text;
using KnowledgeMcp.Collectors;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Tests;

public sealed class CollectorParserTests
{
    [Fact]
    public async Task HnAlgoliaCollector_ParsesFrontPageHitsWithDeterministicIdsAndUrlFallback()
    {
        const string json = """
        {
          "hits": [
            {
              "objectID": "42999111",
              "title": "SQLite FTS5 Trigram Indexing Deep Dive",
              "url": "https://example.com/fts5",
              "points": 312,
              "num_comments": 88,
              "created_at": "2026-12-06T01:00:00Z",
              "story_text": null
            },
            {
              "objectID": "42999222",
              "title": "Ask HN: Best local MCP servers for solo developers?",
              "url": null,
              "points": 150,
              "num_comments": 64,
              "created_at": "2026-12-06T02:00:00Z",
              "story_text": "Sharing my local setup."
            }
          ]
        }
        """;

        using var http = new HttpClient(new FakeHttpMessageHandler(_ => JsonResponse(json)));
        var collector = new HnAlgoliaCollector(http);

        var docs = await collector.CollectAsync();

        Assert.Equal(2, docs.Count);
        Assert.Equal("hn:42999111", docs[0].Id);
        Assert.Equal("hn", docs[0].Kind);
        Assert.Equal("https://example.com/fts5", docs[0].SourceUrl);
        Assert.True(docs[0].OneLineSummary.Length <= TextFormatting.MaxSummaryLength);

        Assert.Equal("hn:42999222", docs[1].Id);
        Assert.Equal("https://news.ycombinator.com/item?id=42999222", docs[1].SourceUrl);
        Assert.Contains("Sharing my local setup.", docs[1].BodyMd);
    }

    [Fact]
    public async Task GitHubSearchCollector_CollectsTrendsAndDeduplicatesSkills()
    {
        const string trendJson = """
        {
          "items": [
            {
              "full_name": "Acme/Awesome-DotNet11",
              "html_url": "https://github.com/Acme/Awesome-DotNet11",
              "description": "Ultra-fast .NET 11 native AOT starter kit",
              "stargazers_count": 540,
              "language": "C#",
              "topics": ["dotnet", "aot"],
              "created_at": "2026-12-04T10:00:00Z",
              "pushed_at": "2026-12-06T03:00:00Z"
            }
          ]
        }
        """;

        const string skillJson = """
        {
          "items": [
            {
              "full_name": "Org/Mcp-Agent-Skill",
              "html_url": "https://github.com/Org/Mcp-Agent-Skill",
              "description": "Reusable agent skills and MCP tools",
              "stargazers_count": 210,
              "language": "TypeScript",
              "topics": ["mcp", "agent-skills"],
              "created_at": "2026-11-20T00:00:00Z",
              "pushed_at": "2026-12-05T12:00:00Z"
            }
          ]
        }
        """;

        using var http = new HttpClient(new FakeHttpMessageHandler(req =>
        {
            var query = req.RequestUri?.Query ?? string.Empty;
            return query.Contains("created", StringComparison.OrdinalIgnoreCase)
                ? JsonResponse(trendJson)
                : JsonResponse(skillJson);
        }));

        var collector = new GitHubSearchCollector(http);
        var docs = await collector.CollectAsync();

        Assert.Equal(2, docs.Count);
        Assert.Contains(docs, d => d.Id == "gh:acme/awesome-dotnet11" && d.Kind == "trend");
        Assert.Single(docs, d => d.Id == "gh:org/mcp-agent-skill" && d.Kind == "skill");
    }

    [Fact]
    public async Task GitHubReleaseCollector_ParsesReleasesSkipsDraftsAndHandles404Gracefully()
    {
        const string releasesJson = """
        [
          {
            "tag_name": "v0.25.0",
            "name": "Gemini CLI v0.25.0",
            "html_url": "https://github.com/google-gemini/gemini-cli/releases/tag/v0.25.0",
            "draft": false,
            "published_at": "2026-12-05T08:00:00Z",
            "body": "## Highlights\n\nAdded faster MCP STDIO handshake and improved token limits."
          },
          {
            "tag_name": "v0.26.0-draft",
            "name": "Draft release",
            "html_url": "https://github.com/google-gemini/gemini-cli/releases/tag/v0.26.0-draft",
            "draft": true,
            "published_at": "2026-12-06T08:00:00Z",
            "body": "Work in progress"
          }
        ]
        """;

        using var http = new HttpClient(new FakeHttpMessageHandler(req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("google-gemini/gemini-cli", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(releasesJson);
            }

            if (path.Contains("modelcontextprotocol/specification", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return JsonResponse("[]");
        }));

        var collector = new GitHubReleaseCollector(http);
        var docs = await collector.CollectAsync();

        Assert.Single(docs);
        Assert.Equal("rel:google-gemini/gemini-cli@v0.25.0", docs[0].Id);
        Assert.Equal("release", docs[0].Kind);
        Assert.Contains("faster MCP STDIO handshake", docs[0].OneLineSummary);
    }

    [Fact]
    public async Task MarkdownNoteImporter_ImportsRecursivelyWithFrontmatterTagsAndDeterministicIds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-notes-{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempDir, "adr");
        Directory.CreateDirectory(subDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(subDir, "001-outdoor-caching.md"),
                """
                ---
                tags: outdoor, caching, sqlite
                ---
                # 공공 API 캐싱 전략

                에어코리아 일 500건 한도를 극복하기 위해 전국 60개 거점 배치 캐싱을 사용합니다.
                """,
                Encoding.UTF8);

            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "quick-tip.md"),
                "단순 메모 첫 줄입니다.\n두 번째 줄입니다.",
                Encoding.UTF8);

            var importer = new MarkdownNoteImporter();
            var docs = await importer.ImportDirectoryAsync(tempDir);

            Assert.Equal(2, docs.Count);

            var adr = Assert.Single(docs, d => d.Id == "note:adr-001-outdoor-caching");
            Assert.Equal("note", adr.Kind);
            Assert.Equal("공공 API 캐싱 전략", adr.Title);
            Assert.Equal("outdoor, caching, sqlite", adr.Tags);
            Assert.Contains("에어코리아 일 500건 한도", adr.OneLineSummary);

            var tip = Assert.Single(docs, d => d.Id == "note:quick-tip");
            Assert.Equal("quick-tip", tip.Title);
            Assert.Equal("단순 메모 첫 줄입니다.", tip.OneLineSummary);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
