using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KnowledgeMcp.Collectors;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

var parsed = ParseArguments(args);

if (parsed.ShowHelp)
{
    PrintUsage();
    return 0;
}

return parsed.Command switch
{
    "serve" => await RunServeAsync(parsed.DbPath),
    "collect" => await RunCollectAsync(parsed.DbPath),
    "import-notes" => await RunImportNotesAsync(parsed.DbPath, parsed.TargetDirectory),
    _ => UnknownCommand(parsed.Command)
};

static async Task<int> RunServeAsync(string dbPath)
{
    using var db = KnowledgeDb.Initialize(dbPath);
    var repository = new KnowledgeRepository(db);

    var builder = Host.CreateEmptyApplicationBuilder(settings: null);
    builder.Logging.AddConsole(options =>
    {
        options.LogToStandardErrorThreshold = LogLevel.Trace;
    });
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    var toolJsonOptions = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    builder.Services.AddSingleton(db);
    builder.Services.AddSingleton(repository);
    builder.Services
        .AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation
            {
                Name = "knowledge-mcp",
                Version = "1.0.0"
            };
        })
        .WithStdioServerTransport()
        .WithTools<KnowledgeTools>(toolJsonOptions);

    await builder.Build().RunAsync();
    return 0;
}

static async Task<int> RunCollectAsync(string dbPath)
{
    Console.OutputEncoding = Encoding.UTF8;
    using var db = KnowledgeDb.Initialize(dbPath);
    var repository = new KnowledgeRepository(db);

    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
    var allDocs = new List<KnowledgeDocument>();
    var succeededSources = 0;

    try
    {
        var hnDocs = await new HnAlgoliaCollector(http).CollectAsync();
        allDocs.AddRange(hnDocs);
        succeededSources++;
        Console.WriteLine($"[HN Algolia] collected {hnDocs.Count} items");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[HN Algolia] failed: {ex.Message}");
    }

    try
    {
        var ghDocs = await new GitHubSearchCollector(http).CollectAsync(msg => Console.Error.WriteLine($"[GitHub Search] {msg}"));
        allDocs.AddRange(ghDocs);
        succeededSources++;
        Console.WriteLine($"[GitHub Search] collected {ghDocs.Count} items");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[GitHub Search] failed: {ex.Message}");
    }

    try
    {
        var releaseDocs = await new GitHubReleaseCollector(http).CollectAsync(msg => Console.Error.WriteLine($"[GitHub Releases] {msg}"));
        allDocs.AddRange(releaseDocs);
        succeededSources++;
        Console.WriteLine($"[GitHub Releases] collected {releaseDocs.Count} items");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[GitHub Releases] failed: {ex.Message}");
    }

    if (allDocs.Count > 0)
    {
        await repository.UpsertBatchAsync(allDocs);
    }

    var totalCount = await repository.CountAsync();
    var byKind = await repository.CountByKindAsync();
    var breakdown = string.Join(", ", byKind.Select(static kv => $"{kv.Key}={kv.Value}"));

    Console.WriteLine($"[Summary] upserted={allDocs.Count}, db_total={totalCount} ({breakdown}), db={db.DbPath}");
    return succeededSources > 0 ? 0 : 1;
}

static async Task<int> RunImportNotesAsync(string dbPath, string? targetDirectory)
{
    Console.OutputEncoding = Encoding.UTF8;
    if (string.IsNullOrWhiteSpace(targetDirectory))
    {
        Console.Error.WriteLine("Missing directory path. Usage: KnowledgeMcp import-notes <dir> [--db <path>]");
        return 1;
    }

    using var db = KnowledgeDb.Initialize(dbPath);
    var repository = new KnowledgeRepository(db);
    var importer = new MarkdownNoteImporter();

    var notes = await importer.ImportDirectoryAsync(targetDirectory);
    if (notes.Count > 0)
    {
        await repository.UpsertBatchAsync(notes);
    }

    var totalCount = await repository.CountAsync();
    Console.WriteLine($"[Import Notes] imported={notes.Count}, db_total={totalCount}, dir={Path.GetFullPath(targetDirectory)}, db={db.DbPath}");
    return 0;
}

static int UnknownCommand(string? command)
{
    Console.Error.WriteLine($"Unknown command: '{command}'");
    PrintUsage();
    return 1;
}

static void PrintUsage()
{
    Console.WriteLine("""
        Usage:
          KnowledgeMcp serve [--db <path>]
          KnowledgeMcp collect [--db <path>]
          KnowledgeMcp import-notes <dir> [--db <path>]

        Default DB path:
          %USERPROFILE%\.knowledge-mcp\knowledge.sqlite (or KNOWLEDGE_MCP_DB env var)
        """);
}

static ParsedCli ParseArguments(string[] cliArgs)
{
    string? command = null;
    string? dbPath = null;
    string? targetDir = null;
    var showHelp = false;

    for (var i = 0; i < cliArgs.Length; i++)
    {
        var arg = cliArgs[i];
        if (arg is "--help" or "-h")
        {
            showHelp = true;
            continue;
        }

        if (arg == "--db" && i + 1 < cliArgs.Length)
        {
            dbPath = cliArgs[++i];
            continue;
        }

        if (arg.StartsWith("--db=", StringComparison.Ordinal))
        {
            dbPath = arg["--db=".Length..];
            continue;
        }

        if (command is null)
        {
            command = arg.ToLowerInvariant();
        }
        else if (targetDir is null)
        {
            targetDir = arg;
        }
    }

    if (command is null && !showHelp)
    {
        if (Console.IsInputRedirected)
        {
            command = "serve";
        }
        else
        {
            showHelp = true;
        }
    }

    dbPath ??= Environment.GetEnvironmentVariable("KNOWLEDGE_MCP_DB");
    if (string.IsNullOrWhiteSpace(dbPath))
    {
        dbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".knowledge-mcp",
            "knowledge.sqlite");
    }

    return new ParsedCli(command, dbPath, targetDir, showHelp);
}

internal sealed record ParsedCli(string? Command, string DbPath, string? TargetDirectory, bool ShowHelp);
