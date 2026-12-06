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
        var serverExe = Path.Combine(AppContext.BaseDirectory, "KnowledgeMcp.exe");
        Assert.True(File.Exists(serverExe), $"Expected KnowledgeMcp.exe at {serverExe}");

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "knowledge-test",
            Command = serverExe,
            Arguments = ["serve", "--db", _dbPath]
        });

        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        var toolNames = tools.Select(static t => t.Name).OrderBy(static n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            ["add_note", "get_architecture_note", "get_item", "get_recent", "search_tech_radar"],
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

        var recentResult = await client.CallToolAsync(
            "get_recent",
            new Dictionary<string, object?>
            {
                ["since_days"] = 7,
                ["limit"] = 5
            });
        Assert.Contains("note:로컬-knowledge-mcp-stdio-검증", ExtractText(recentResult));
    }

    private static string ExtractText(CallToolResult result)
        => string.Join(
            "\n",
            result.Content.OfType<TextContentBlock>().Select(static c => c.Text));
}
