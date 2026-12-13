using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Cli;

public sealed record DoctorReport(
    bool DbOk,
    string DbPath,
    int DocCount,
    int DocVectorCount,
    int MemoryCount,
    int MemoryVectorCount,
    bool VecLoaded,
    string? VecPath,
    bool ModelAvailable,
    string ModelDirectory,
    double? EmbeddingLatencyMs,
    IReadOnlyList<string> DetectedClients);

public static partial class SetupService
{
    public const string ModelFileUrl =
        "https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/onnx/model_quantized.onnx";

    public const string ModelFileSha256 =
        "f80102d3f2a1229f387d3c81909990d8945513e347b0eab049f7de3c6f98c193";

    public const string TokenizerFileUrl =
        "https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/sentencepiece.bpe.model";

    public const string TokenizerFileSha256 =
        "cfc8146abe2a0488e9e2a0c56de7952f7c11ab059eca145a0a727afce0db2865";

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<int> RunSetupAsync(
        string dbPath,
        bool skipModel,
        bool forceModel,
        bool installPlugin,
        string? clientsArg,
        bool dryRun,
        HttpClient httpClient,
        CancellationToken ct = default)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var exePath = ResolveExecutablePath();
        var fullDbPath = Path.GetFullPath(dbPath);
        var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();

        Console.WriteLine($"[Setup] binary : {exePath}");
        Console.WriteLine($"[Setup] db     : {fullDbPath}");
        Console.WriteLine($"[Setup] dryRun : {dryRun}");

        if (!dryRun)
        {
            using var db = KnowledgeDb.Initialize(fullDbPath);
            Console.WriteLine($"[Setup] SQLite WAL initialized (vec0 loaded={db.VectorEnabled})");
        }

        if (!skipModel)
        {
            if (dryRun)
            {
                Console.WriteLine($"[Setup] (dry-run) Would ensure multilingual-e5-small ONNX files in {modelDir}");
            }
            else
            {
                await DownloadModelIfNeededAsync(httpClient, modelDir, forceModel, ct);
            }
        }
        else
        {
            Console.WriteLine("[Setup] Skipped ONNX model download (--skip-model). Running in FTS5-only mode until model is installed.");
        }

        var selectedClients = ParseSelectedClients(clientsArg);
        if (selectedClients.Count > 0)
        {
            await ConfigureClientsAsync(selectedClients, exePath, fullDbPath, dryRun, ct);
        }

        if (installPlugin)
        {
            InstallBundledGoalHarnessPlugin(dryRun);
        }

        if (!dryRun)
        {
            using var db = KnowledgeDb.Initialize(fullDbPath);
            var report = await InspectHealthAsync(db, ct);
            PrintDoctorReport(report);
        }

        return 0;
    }

    public static async Task<int> RunDoctorAsync(string dbPath, CancellationToken ct = default)
    {
        Console.OutputEncoding = Encoding.UTF8;
        using var db = KnowledgeDb.Initialize(dbPath);
        var report = await InspectHealthAsync(db, ct);
        PrintDoctorReport(report);
        return report.DbOk ? 0 : 1;
    }

    public static async Task<DoctorReport> InspectHealthAsync(KnowledgeDb db, CancellationToken ct = default)
    {
        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);

        var docCount = await docsRepo.CountAsync(ct);
        var docVecCount = await docsRepo.VectorCountAsync(ct);
        var memCount = await memRepo.MemoryCountAsync(ct);
        var memVecCount = await memRepo.MemoryVectorCountAsync(ct);

        var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();
        var modelAvailable = LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir);
        double? latencyMs = null;

        if (modelAvailable)
        {
            try
            {
                using var provider = new LocalOnnxEmbeddingProvider(modelDir);
                var sw = Stopwatch.StartNew();
                var vec = await provider.EmbedQueryAsync("health check", ct);
                sw.Stop();
                if (vec.Length == KnowledgeDb.EmbeddingDimensions)
                {
                    latencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"[Doctor] ONNX smoke test warning: {ex.Message}");
            }
        }

        var detected = DetectRegisteredClients();

        return new DoctorReport(
            DbOk: true,
            DbPath: db.DbPath,
            DocCount: docCount,
            DocVectorCount: docVecCount,
            MemoryCount: memCount,
            MemoryVectorCount: memVecCount,
            VecLoaded: db.VectorEnabled,
            VecPath: db.VecExtensionPath,
            ModelAvailable: modelAvailable,
            ModelDirectory: modelDir,
            EmbeddingLatencyMs: latencyMs,
            DetectedClients: detected);
    }

    public static async Task DownloadModelIfNeededAsync(
        HttpClient httpClient,
        string modelDir,
        bool force,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(modelDir);
        await DownloadAndVerifyFileAsync(
            httpClient,
            ModelFileUrl,
            Path.Combine(modelDir, "model_quantized.onnx"),
            ModelFileSha256,
            force,
            ct);

        await DownloadAndVerifyFileAsync(
            httpClient,
            TokenizerFileUrl,
            Path.Combine(modelDir, "sentencepiece.bpe.model"),
            TokenizerFileSha256,
            force,
            ct);
    }

    public static string MergeJsonMcpConfig(string existingJson, string exePath, string dbPath, bool includeTrust = false)
    {
        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            root = [];
        }
        else
        {
            root = JsonNode.Parse(existingJson)?.AsObject()
                ?? throw new InvalidOperationException("Existing JSON config root must be an object.");
        }

        if (root["mcpServers"] is not JsonObject servers)
        {
            servers = [];
            root["mcpServers"] = servers;
        }

        var knowledgeEntry = new JsonObject
        {
            ["command"] = exePath,
            ["args"] = new JsonArray("serve", "--db", dbPath)
        };
        if (includeTrust)
        {
            knowledgeEntry["trust"] = true;
        }

        servers["knowledge"] = knowledgeEntry;
        return root.ToJsonString(IndentedJsonOptions) + "\n";
    }

    public static string MergeCodexTomlConfig(string existingToml, string exePath, string dbPath)
    {
        var escapedExe = EscapeTomlBasicString(exePath);
        var escapedDb = EscapeTomlBasicString(dbPath);
        var block =
            $"""
             [mcp_servers.knowledge]
             command = "{escapedExe}"
             args = ["serve", "--db", "{escapedDb}"]
             """;

        var normalized = existingToml.Replace("\r\n", "\n", StringComparison.Ordinal);
        var regex = CodexKnowledgeSectionRegex();
        if (regex.IsMatch(normalized))
        {
            var replaced = regex.Replace(normalized, block + "\n");
            return replaced.TrimEnd() + "\n";
        }

        var trimmed = normalized.TrimEnd();
        return string.IsNullOrEmpty(trimmed)
            ? block + "\n"
            : $"{trimmed}\n\n{block}\n";
    }

    private static async Task DownloadAndVerifyFileAsync(
        HttpClient httpClient,
        string url,
        string targetPath,
        string expectedSha256,
        bool force,
        CancellationToken ct)
    {
        if (!force && File.Exists(targetPath))
        {
            var existingHash = await ComputeSha256Async(targetPath, ct);
            if (string.Equals(existingHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"[Setup] Model file already verified: {Path.GetFileName(targetPath)}");
                return;
            }

            Console.WriteLine($"[Setup] Existing {Path.GetFileName(targetPath)} checksum mismatch; re-downloading...");
        }

        Console.WriteLine($"[Setup] Downloading {Path.GetFileName(targetPath)} from HuggingFace...");
        var partPath = targetPath + ".part";

        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        await using (var destination = File.Create(partPath))
        {
            await source.CopyToAsync(destination, ct);
        }

        var actualHash = await ComputeSha256Async(partPath, ct);
        if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(partPath);
            throw new InvalidOperationException(
                $"SHA-256 verification failed for {Path.GetFileName(targetPath)}. Expected {expectedSha256}, got {actualHash}.");
        }

        File.Move(partPath, targetPath, overwrite: true);
        Console.WriteLine($"[Setup] Verified SHA-256 and saved: {targetPath}");
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexStringLower(hash);
    }

    private static HashSet<string> ParseSelectedClients(string? clientsArg)
    {
        if (string.Equals(clientsArg, "none", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(clientsArg) || string.Equals(clientsArg, "detected", StringComparison.OrdinalIgnoreCase))
        {
            return ["detected"];
        }

        if (string.Equals(clientsArg, "all", StringComparison.OrdinalIgnoreCase))
        {
            return ["antigravity", "gemini", "claude", "codex"];
        }

        return clientsArg
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static s => s.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record ClientTarget(
        string Name,
        string Label,
        string[] ConfigSegments,
        string[] DetectDirSegments,
        string Marker,
        bool IsToml,
        bool IncludeTrust,
        bool DetectByConfigFile = false)
    {
        public string ResolveConfigPath(string home) => Path.Combine([home, .. ConfigSegments]);
        public string ResolveDetectDir(string home) => Path.Combine([home, .. DetectDirSegments]);
    }

    private static readonly ClientTarget[] Targets =
    [
        new("antigravity", "Antigravity", [".gemini", "config", "mcp_config.json"], [".gemini", "config"], "\"knowledge\"", IsToml: false, IncludeTrust: false),
        new("gemini", "Gemini CLI", [".gemini", "settings.json"], [".gemini"], "\"knowledge\"", IsToml: false, IncludeTrust: true),
        new("claude", "Claude Code", [".claude.json"], [], "\"knowledge\"", IsToml: false, IncludeTrust: false, DetectByConfigFile: true),
        new("codex", "Codex CLI", [".codex", "config.toml"], [".codex"], "[mcp_servers.knowledge]", IsToml: true, IncludeTrust: false)
    ];

    private static async Task ConfigureClientsAsync(
        HashSet<string> selected,
        string exePath,
        string dbPath,
        bool dryRun,
        CancellationToken ct)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var onlyDetected = selected.Contains("detected");

        foreach (var target in Targets)
        {
            var configPath = target.ResolveConfigPath(home);
            var detectDir = target.ResolveDetectDir(home);
            var shouldConfigure = onlyDetected
                ? (target.DetectByConfigFile ? File.Exists(configPath) : Directory.Exists(detectDir))
                : selected.Contains(target.Name);

            if (!shouldConfigure)
            {
                continue;
            }

            if (dryRun)
            {
                Console.WriteLine($"[Setup] (dry-run) Would register 'knowledge' in {target.Name}: {configPath}");
                continue;
            }

            var parentDir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var existing = File.Exists(configPath)
                ? await File.ReadAllTextAsync(configPath, Encoding.UTF8, ct)
                : string.Empty;

            if (File.Exists(configPath))
            {
                File.Copy(configPath, configPath + ".bak", overwrite: true);
            }

            var updated = target.IsToml
                ? MergeCodexTomlConfig(existing, exePath, dbPath)
                : MergeJsonMcpConfig(existing, exePath, dbPath, target.IncludeTrust);

            await File.WriteAllTextAsync(configPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
            Console.WriteLine($"[Setup] Registered 'knowledge' in {target.Name}: {configPath}");
        }
    }

    private static void InstallBundledGoalHarnessPlugin(bool dryRun)
    {
        var bundledDir = Path.Combine(AppContext.BaseDirectory, "plugins", "solo-goal-harness");
        if (!Directory.Exists(bundledDir))
        {
            return;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var agyConfigDir = Path.Combine(home, ".gemini", "config");
        if (!Directory.Exists(agyConfigDir))
        {
            return;
        }

        var destDir = Path.Combine(agyConfigDir, "plugins", "solo-goal-harness");
        if (dryRun)
        {
            Console.WriteLine($"[Setup] (dry-run) Would install solo-goal-harness plugin to {destDir}");
            return;
        }

        CopyDirectoryRecursive(bundledDir, destDir);
        Console.WriteLine($"[Setup] Installed solo-goal-harness plugin to {destDir}");
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            var name = Path.GetFileName(subDir);
            if (string.Equals(name, "__pycache__", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            CopyDirectoryRecursive(subDir, Path.Combine(destDir, name));
        }
    }

    private static List<string> DetectRegisteredClients()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var found = new List<string>(Targets.Length);

        foreach (var target in Targets)
        {
            CheckFile(target.ResolveConfigPath(home), target.Marker, target.Label, found);
        }

        return found;
    }

    private static void CheckFile(string path, string marker, string label, List<string> output)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                output.Add(label);
            }
        }
        catch (IOException)
        {
            // Ignore unreadable config files.
        }
    }

    private static void PrintDoctorReport(DoctorReport report)
    {
        Console.WriteLine("============================================================");
        Console.WriteLine($" KnowledgeMcp Doctor — v{AppInfo.Version} ({RuntimeInformation.RuntimeIdentifier})");
        Console.WriteLine("============================================================");
        Console.WriteLine($" DB Path        : {report.DbPath}");
        Console.WriteLine($" SQLite WAL     : {(report.DbOk ? "OK" : "ERROR")}");
        Console.WriteLine($" Knowledge Docs : {report.DocCount} docs ({report.DocVectorCount} vectorized)");
        Console.WriteLine($" Agent Memories : {report.MemoryCount} active ({report.MemoryVectorCount} vectorized)");
        Console.WriteLine($" sqlite-vec     : {(report.VecLoaded ? $"LOADED ({report.VecPath})" : "NOT FOUND (FTS5-only fallback)")}");
        Console.WriteLine($" Local ONNX     : {(report.ModelAvailable ? $"READY ({report.ModelDirectory})" : $"MISSING ({report.ModelDirectory})")}");
        if (report.EmbeddingLatencyMs.HasValue)
        {
            Console.WriteLine($" ONNX Inference : {report.EmbeddingLatencyMs.Value:F1} ms (384-dim cosine)");
        }

        var clients = report.DetectedClients.Count > 0 ? string.Join(", ", report.DetectedClients) : "(none detected)";
        Console.WriteLine($" MCP Clients    : {clients}");
        Console.WriteLine("============================================================");
    }

    private static string ResolveExecutablePath()
    {
        var procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath) && !procPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase) && !procPath.EndsWith("/dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(procPath);
        }

        var ext = OperatingSystem.IsWindows() ? "KnowledgeMcp.exe" : "KnowledgeMcp";
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".knowledge-mcp",
            ext);
    }

    private static string EscapeTomlBasicString(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    [GeneratedRegex(@"(?ms)^\[mcp_servers\.knowledge\]\n(?:(?!^\[)[^\n]*\n?)*")]
    private static partial Regex CodexKnowledgeSectionRegex();
}
