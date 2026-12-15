using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace KnowledgeMcp.Tests;

public sealed class StdioServerEndToEndTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public StdioServerEndToEndTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "knowledge.sqlite");
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempDir))
        {
            return;
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Ignore transient cleanup race on Windows.
        }
    }

    [Fact]
    public async Task StdioServer_ExposesAllFiveTools_AndCompletesTwoStageLookupEndToEnd()
    {
        var exeName = OperatingSystem.IsWindows() ? "KnowledgeMcp.exe" : "KnowledgeMcp";
        var serverExe = Path.Combine(AppContext.BaseDirectory, exeName);
        var serverDll = Path.Combine(AppContext.BaseDirectory, "KnowledgeMcp.dll");

        string command;
        IList<string> arguments;
        if (File.Exists(serverExe))
        {
            command = serverExe;
            arguments = ["serve", "--db", _dbPath];
        }
        else
        {
            Assert.True(File.Exists(serverDll), $"Expected {exeName} or KnowledgeMcp.dll at {AppContext.BaseDirectory}");
            command = "dotnet";
            arguments = [serverDll, "serve", "--db", _dbPath];
        }

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "knowledge-test",
            Command = command,
            Arguments = arguments
        });

        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        var toolNames = tools.Select(static t => t.Name).OrderBy(static n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            [
                "add_note",
                "forget",
                "get_architecture_note",
                "get_item",
                "get_project_context",
                "get_recent",
                "recall",
                "remember",
                "search_tech_radar"
            ],
            toolNames);

        var addResult = await client.CallToolAsync(
            "add_note",
            new Dictionary<string, object?>
            {
                ["title"] = "로컬 Knowledge MCP STDIO 검증",
                ["body_md"] = "# STDIO 검증\n\n## 핵심 원칙\n\n표준 출력에는 JSON-RPC 프레임만 전송하고 로그는 stderr로 분리합니다.\n\n## 부가 메모\n\n이 섹션은 발췌 시 제외되어야 합니다.",
                ["tags"] = "adr,mcp,stdio"
            });

        var addText = ExtractText(addResult);
        Assert.Contains("note:로컬-knowledge-mcp-stdio-검증", addText);

        var searchResult = await client.CallToolAsync(
            "search_tech_radar",
            new Dictionary<string, object?>
            {
                ["query"] = "검증",
                ["limit"] = 5
            });

        var searchText = ExtractText(searchResult);
        Assert.Contains("note:로컬-knowledge-mcp-stdio-검증", searchText);
        Assert.DoesNotContain("bodyMd", searchText, StringComparison.OrdinalIgnoreCase);

        var archResult = await client.CallToolAsync(
            "get_architecture_note",
            new Dictionary<string, object?>
            {
                ["topic"] = "STDIO"
            });
        Assert.Contains("note:로컬-knowledge-mcp-stdio-검증", ExtractText(archResult));

        var itemResult = await client.CallToolAsync(
            "get_item",
            new Dictionary<string, object?>
            {
                ["id"] = "note:로컬-knowledge-mcp-stdio-검증",
                ["section"] = "핵심 원칙"
            });

        var itemText = ExtractText(itemResult);
        using var itemJson = JsonDocument.Parse(itemText);
        Assert.True(itemJson.RootElement.GetProperty("found").GetBoolean());
        var bodyMd = itemJson.RootElement.GetProperty("bodyMd").GetString();
        Assert.Contains("표준 출력에는 JSON-RPC 프레임만 전송", bodyMd);
        Assert.DoesNotContain("이 섹션은 발췌 시 제외", bodyMd);
        var headings = itemJson.RootElement.GetProperty("headings").EnumerateArray().Select(static e => e.GetString() ?? string.Empty).ToArray();
        Assert.Equal(["핵심 원칙", "부가 메모"], headings);

        var itemQueryResult = await client.CallToolAsync(
            "get_item",
            new Dictionary<string, object?>
            {
                ["id"] = "note:로컬-knowledge-mcp-stdio-검증",
                ["query"] = "JSON-RPC stderr"
            });
        var itemQueryText = ExtractText(itemQueryResult);
        Assert.Contains("JSON-RPC 프레임만 전송", itemQueryText);
        Assert.Contains("extracted", itemQueryText);

        var recentResult = await client.CallToolAsync(
            "get_recent",
            new Dictionary<string, object?>
            {
                ["since_days"] = 7,
                ["limit"] = 5
            });
        Assert.Contains("note:로컬-knowledge-mcp-stdio-검증", ExtractText(recentResult));

        var rememberResult = await client.CallToolAsync(
            "remember",
            new Dictionary<string, object?>
            {
                ["fact"] = "멀티 에이전트 간 작업 인계는 get_project_context로 조회한다.",
                ["category"] = "handoff",
                ["project"] = "demo-app"
            });
        var rememberText = ExtractText(rememberResult);
        Assert.DoesNotContain(":null", rememberText, StringComparison.Ordinal);
        using var rememberJson = JsonDocument.Parse(rememberText);
        var memoryId = rememberJson.RootElement.GetProperty("memory").GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(memoryId));

        var contextResult = await client.CallToolAsync(
            "get_project_context",
            new Dictionary<string, object?>
            {
                ["project"] = "demo-app"
            });
        Assert.Contains("get_project_context로 조회한다", ExtractText(contextResult));

        var recallResult = await client.CallToolAsync(
            "recall",
            new Dictionary<string, object?>
            {
                ["query"] = "작업 인계",
                ["project"] = "demo-app"
            });
        Assert.Contains(memoryId!, ExtractText(recallResult));

        var timelineResult = await client.CallToolAsync(
            "recall",
            new Dictionary<string, object?>
            {
                ["query"] = "",
                ["around_id"] = memoryId!,
                ["limit"] = 5
            });
        Assert.Contains(memoryId!, ExtractText(timelineResult));

        var forgetResult = await client.CallToolAsync(
            "forget",
            new Dictionary<string, object?>
            {
                ["id"] = memoryId!
            });
        Assert.Contains("\"deleted\":true", ExtractText(forgetResult));

        var cp1 = await client.CallToolAsync(
            "remember",
            new Dictionary<string, object?>
            {
                ["fact"] = "Slice 1/2 완료, 다음은 Slice 2 구현",
                ["category"] = "checkpoint",
                ["project"] = "demo-app",
                ["slot"] = "active-goal"
            });
        Assert.Contains("\"id\":\"mem:demo-app:checkpoint:active-goal\"", ExtractText(cp1));

        var cp2 = await client.CallToolAsync(
            "remember",
            new Dictionary<string, object?>
            {
                ["fact"] = "Slice 2/2 완료, dotnet test 통과",
                ["category"] = "checkpoint",
                ["project"] = "demo-app",
                ["slot"] = "active-goal"
            });
        var cp2Text = ExtractText(cp2);
        Assert.Contains("\"status\":\"updated_slot\"", cp2Text);
        Assert.Contains("\"id\":\"mem:demo-app:checkpoint:active-goal\"", cp2Text);

        var cpContext = await client.CallToolAsync(
            "get_project_context",
            new Dictionary<string, object?>
            {
                ["project"] = "demo-app"
            });
        var cpContextText = ExtractText(cpContext);
        Assert.Contains("\"activeCheckpoints\"", cpContextText);
        Assert.Contains("Slice 2/2 완료", cpContextText);

        var cpForget = await client.CallToolAsync(
            "forget",
            new Dictionary<string, object?>
            {
                ["id"] = "mem:demo-app:checkpoint:active-goal"
            });
        Assert.Contains("\"deleted\":true", ExtractText(cpForget));

        // S4 & v2.2: Verify MCP Prompts (3 prompts) & Resource Templates (2 templates + ReadResource)
        var prompts = await client.ListPromptsAsync();
        var promptNames = prompts.Select(static p => p.Name).OrderBy(static n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(["capture_decision", "lean_review", "session_bootstrap"], promptNames);

        var bootstrap = await client.GetPromptAsync(
            "session_bootstrap",
            new Dictionary<string, object?> { ["project"] = "demo-app" });
        Assert.Contains("get_project_context", bootstrap.Messages[0].Content is TextContentBlock tb ? tb.Text : string.Empty);

        var leanReview = await client.GetPromptAsync(
            "lean_review",
            new Dictionary<string, object?> { ["project"] = "demo-app", ["scope"] = "HEAD~1" });
        var leanReviewText = leanReview.Messages[0].Content is TextContentBlock ltb ? ltb.Text : string.Empty;
        Assert.Contains("[PROVEN]", leanReviewText);
        Assert.Contains("[HYPOTHESIS]", leanReviewText);

        var resourceTemplates = await client.ListResourceTemplatesAsync();
        var templateUris = resourceTemplates.Select(static r => r.UriTemplate).OrderBy(static u => u, StringComparer.Ordinal).ToArray();
        Assert.Equal(["knowledge://context/{project}", "knowledge://item/{id}"], templateUris);

        var itemRes = await client.ReadResourceAsync($"knowledge://item/{Uri.EscapeDataString("note:로컬-knowledge-mcp-stdio-검증")}");
        var itemResText = Assert.IsType<TextResourceContents>(Assert.Single(itemRes.Contents)).Text;
        Assert.Contains("표준 출력에는 JSON-RPC 프레임만 전송", itemResText);

        var ctxRes = await client.ReadResourceAsync("knowledge://context/demo-app");
        var ctxResText = Assert.IsType<TextResourceContents>(Assert.Single(ctxRes.Contents)).Text;
        Assert.Contains("\"project\":\"demo-app\"", ctxResText);

        var staticResources = await client.ListResourcesAsync();
        Assert.Contains(staticResources, r => r.Uri == "knowledge://stats");

        var statsRes = await client.ReadResourceAsync("knowledge://stats");
        var statsText = Assert.IsType<TextResourceContents>(Assert.Single(statsRes.Contents)).Text;
        using var statsJson = JsonDocument.Parse(statsText);
        Assert.Equal(2, statsJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.True(statsJson.RootElement.GetProperty("estimatedTokensSaved").GetInt64() >= 0);
    }

    private static string ExtractText(CallToolResult result)
        => string.Join(
            "\n",
            result.Content.OfType<TextContentBlock>().Select(static c => c.Text));
}
