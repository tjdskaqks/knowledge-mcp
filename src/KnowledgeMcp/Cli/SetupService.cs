using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KnowledgeMcp.Diagnostics;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Security;
using KnowledgeMcp.Serialization;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Cli;

public sealed record DoctorFixResult(
    int OrphanDocVectorsRemoved,
    int OrphanMemoryVectorsRemoved,
    bool FtsRebuilt,
    bool WalCheckpointed,
    bool Optimized,
    bool Vacuumed);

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
    IReadOnlyList<string> DetectedClients,
    double? ColdLoadLatencyMs = null,
    double? WarmLatencyMs = null,
    HardwareProfile? Hardware = null,
    double SidecarRamBudgetMb = 0,
    IReadOnlyList<EmbeddingFitEntry>? EmbeddingFit = null,
    string? RecommendedProfile = null,
    SkillHygieneReport? SkillHygiene = null,
    long WalBytes = 0,
    int OrphanDocVectors = 0,
    int OrphanMemoryVectors = 0,
    int SchemaVersion = 0,
    DoctorFixResult? FixApplied = null,
    LocalLlmProbeReport? LocalLlm = null,
    LocalOcrProbeReport? LocalOcr = null);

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

    private static readonly JsonSerializerOptions DoctorJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = KnowledgeJsonContext.Default
    };

    public static async Task<int> RunSetupAsync(
        string dbPath,
        bool skipModel,
        bool forceModel,
        bool installPlugin,
        string? clientsArg,
        bool dryRun,
        HttpClient httpClient,
        string? profile = null,
        long? ramMbOverride = null,
        CancellationToken ct = default)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var exePath = ResolveExecutablePath();
        var fullDbPath = Path.GetFullPath(dbPath);
        var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();

        var normalizedProfile = NormalizeProfile(profile);
        if (normalizedProfile == "fts5")
        {
            skipModel = true;
        }

        var hw = HardwareProbe.Detect(modelDir, ramMbOverride);
        var modelAlreadyAvailable = LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir);
        var fitMatrix = EmbeddingFitEvaluator.Evaluate(hw, modelAlreadyAvailable, measuredWarmLatencyMs: null);
        var e5Fit = fitMatrix.First(static e => string.Equals(e.Profile, "multilingual-e5-small", StringComparison.Ordinal));

        Console.WriteLine($"[Setup] binary  : {exePath}");
        Console.WriteLine($"[Setup] db      : {fullDbPath}");
        Console.WriteLine($"[Setup] profile : {normalizedProfile} (hardware={hw.LogicalCores}c, availRam={hw.AvailableRamMb} MB, e5Fit={e5Fit.FitLevel})");
        Console.WriteLine($"[Setup] dryRun  : {dryRun}");

        KnowledgeDb? setupDb = null;
        try
        {
            if (!dryRun)
            {
                setupDb = KnowledgeDb.Initialize(fullDbPath);
                Console.WriteLine($"[Setup] SQLite WAL initialized (vec0 loaded={setupDb.VectorEnabled})");
            }

            if (!skipModel)
            {
                if (hw.FreeDiskMb >= 0 && hw.FreeDiskMb < 250 && !modelAlreadyAvailable)
                {
                    Console.Error.WriteLine($"[Setup] Insufficient free disk space ({hw.FreeDiskMb} MB available, >= 250 MB required for multilingual-e5-small). Re-run with '--skip-model' or '--profile=fts5'.");
                    return 1;
                }

                if (string.Equals(e5Fit.FitLevel, "TooLarge", StringComparison.Ordinal))
                {
                    if (normalizedProfile == "auto")
                    {
                        Console.WriteLine($"[Setup] Low RAM/resources detected ({hw.AvailableRamMb} MB avail) — auto-selecting FTS5-only profile (--profile=auto).");
                        skipModel = true;
                    }
                    else
                    {
                        Console.WriteLine($"[Setup][Warn] Host has limited available RAM ({hw.AvailableRamMb} MB) — multilingual-e5-small (~350 MB RSS) may swap. Consider '--skip-model' or '--profile=auto'.");
                    }
                }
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
                Console.WriteLine("[Setup] Skipped ONNX model download (--skip-model / FTS5-only). Running in FTS5-only mode until model is installed.");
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

            if (!dryRun && setupDb is not null)
            {
                var report = await InspectHealthAsync(setupDb, ramMbOverride: ramMbOverride, ct: ct);
                PrintDoctorReport(report);
            }

            return 0;
        }
        finally
        {
            setupDb?.Dispose();
        }
    }

    public static async Task<int> RunDoctorAsync(
        string dbPath,
        bool jsonOutput = false,
        long? ramMbOverride = null,
        bool fix = false,
        bool vacuum = false,
        CancellationToken ct = default)
    {
        Console.OutputEncoding = Encoding.UTF8;
        using var db = KnowledgeDb.Initialize(dbPath);
        DoctorFixResult? fixResult = null;
        if (fix || vacuum)
        {
            fixResult = await RunDoctorFixAsync(db, vacuum, ct);
        }

        var report = await InspectHealthAsync(db, ramMbOverride: ramMbOverride, fixApplied: fixResult, ct: ct);
        if (jsonOutput)
        {
            Console.WriteLine(FormatDoctorReportJson(report));
        }
        else
        {
            PrintDoctorReport(report);
        }

        return report.DbOk ? 0 : 1;
    }

    public static async Task<DoctorFixResult> RunDoctorFixAsync(
        KnowledgeDb db,
        bool vacuum = false,
        CancellationToken ct = default)
    {
        var orphanDocs = 0;
        var orphanMems = 0;

        await using (var conn = db.OpenConnection(loadVec: db.VectorEnabled))
        {
            using (var tx = conn.BeginTransaction(deferred: false))
            {
                if (db.VectorEnabled)
                {
                    await using (var delDocVec = conn.CreateCommand())
                    {
                        delDocVec.Transaction = tx;
                        delDocVec.CommandText = "DELETE FROM knowledge_vec WHERE doc_rowid NOT IN (SELECT rowid FROM knowledge_docs);";
                        orphanDocs = await delDocVec.ExecuteNonQueryAsync(ct);
                    }

                    await using (var delMemVec = conn.CreateCommand())
                    {
                        delMemVec.Transaction = tx;
                        delMemVec.CommandText = "DELETE FROM agent_memories_vec WHERE mem_rowid NOT IN (SELECT rowid FROM agent_memories WHERE valid_to IS NULL);";
                        orphanMems = await delMemVec.ExecuteNonQueryAsync(ct);
                    }

                    if (orphanDocs > 0 || orphanMems > 0)
                    {
                        await KnowledgeDb.IncrementWriteGenerationAsync(conn, tx, ct);
                    }
                }

                await using (var rebuildCmd = conn.CreateCommand())
                {
                    rebuildCmd.Transaction = tx;
                    rebuildCmd.CommandText = """
                        INSERT INTO knowledge_fts(knowledge_fts) VALUES('rebuild');
                        INSERT INTO knowledge_fts_tok(knowledge_fts_tok) VALUES('rebuild');
                        INSERT INTO agent_memories_fts(agent_memories_fts) VALUES('rebuild');
                        INSERT INTO agent_memories_fts_tok(agent_memories_fts_tok) VALUES('rebuild');
                        """;
                    await rebuildCmd.ExecuteNonQueryAsync(ct);
                }

                tx.Commit();
            }

            await using (var maintCmd = conn.CreateCommand())
            {
                maintCmd.CommandText = """
                    PRAGMA wal_checkpoint(TRUNCATE);
                    PRAGMA optimize;
                    """;
                await maintCmd.ExecuteNonQueryAsync(ct);
            }
        }

        var vacuumed = false;
        if (vacuum)
        {
            db.ReleaseGenConnectionForMaintenance();
            await using var vacConn = db.OpenConnection(loadVec: false);
            await using var vacCmd = vacConn.CreateCommand();
            vacCmd.CommandText = """
                VACUUM;
                PRAGMA wal_checkpoint(TRUNCATE);
                """;
            await vacCmd.ExecuteNonQueryAsync(ct);
            vacuumed = true;
        }

        return new DoctorFixResult(
            OrphanDocVectorsRemoved: orphanDocs,
            OrphanMemoryVectorsRemoved: orphanMems,
            FtsRebuilt: true,
            WalCheckpointed: true,
            Optimized: true,
            Vacuumed: vacuumed);
    }

    public static string FormatDoctorReportJson(DoctorReport report)
        => JsonSerializer.Serialize(report, DoctorJsonOptions);

    public static async Task<DoctorReport> InspectHealthAsync(
        KnowledgeDb db,
        long? ramMbOverride = null,
        string? skillsRootOverride = null,
        DoctorFixResult? fixApplied = null,
        CancellationToken ct = default)
    {
        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);

        var docCount = await docsRepo.CountAsync(ct);
        var docVecCount = await docsRepo.VectorCountAsync(ct);
        var memCount = await memRepo.MemoryCountAsync(ct);
        var memVecCount = await memRepo.MemoryVectorCountAsync(ct);
        var (orphanDocVectors, orphanMemoryVectors) = await CountOrphanVectorsAsync(db, ct);
        var walBytes = db.GetWalFileBytes();
        var schemaVersion = db.GetSchemaVersion();

        var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();
        var modelAvailable = LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir);
        double? coldLoadMs = null;
        double? warmLatencyMs = null;

        if (modelAvailable)
        {
            try
            {
                using var provider = new LocalOnnxEmbeddingProvider(modelDir);
                var coldSw = Stopwatch.StartNew();
                await provider.WarmupAsync(ct);
                coldSw.Stop();
                coldLoadMs = Math.Round(coldSw.Elapsed.TotalMilliseconds, 1);

                string[] warmQueries = ["health check query", "sqlite wal index", "한국어 시맨틱 검색"];
                var samples = new List<double>(warmQueries.Length);
                foreach (var q in warmQueries)
                {
                    var sw = Stopwatch.StartNew();
                    var vec = await provider.EmbedQueryAsync(q, ct);
                    sw.Stop();
                    if (vec.Length == KnowledgeDb.EmbeddingDimensions)
                    {
                        samples.Add(sw.Elapsed.TotalMilliseconds);
                    }
                }

                if (samples.Count > 0)
                {
                    samples.Sort();
                    warmLatencyMs = Math.Round(samples[samples.Count / 2], 1);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"[Doctor] ONNX smoke test warning: {ex.Message}");
            }
        }

        var hardware = HardwareProbe.Detect(modelDir, ramMbOverride);
        var sidecarBudgetMb = EmbeddingFitEvaluator.ComputeSidecarBudgetMb(hardware);
        var fitMatrix = EmbeddingFitEvaluator.Evaluate(hardware, modelAvailable, warmLatencyMs);
        var recommendedProfile = EmbeddingFitEvaluator.RecommendProfile(fitMatrix);
        var skillHygiene = SkillHygieneScanner.ScanSkillsDirectory(skillsRootOverride);
        var detected = DetectRegisteredClients();
        var localLlm = HardwareProbe.DetectLocalLlm(hardware.AvailableRamMb);
        var localOcr = HardwareProbe.DetectLocalOcr();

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
            EmbeddingLatencyMs: warmLatencyMs ?? coldLoadMs,
            DetectedClients: detected,
            ColdLoadLatencyMs: coldLoadMs,
            WarmLatencyMs: warmLatencyMs,
            Hardware: hardware,
            SidecarRamBudgetMb: sidecarBudgetMb,
            EmbeddingFit: fitMatrix,
            RecommendedProfile: recommendedProfile,
            SkillHygiene: skillHygiene,
            WalBytes: walBytes,
            OrphanDocVectors: orphanDocVectors,
            OrphanMemoryVectors: orphanMemoryVectors,
            SchemaVersion: schemaVersion,
            FixApplied: fixApplied,
            LocalLlm: localLlm,
            LocalOcr: localOcr);
    }

    private static async Task<(int OrphanDocs, int OrphanMemories)> CountOrphanVectorsAsync(KnowledgeDb db, CancellationToken ct)
    {
        if (!db.VectorEnabled)
        {
            return (0, 0);
        }

        await using var conn = db.OpenConnection(loadVec: true);
        int orphanDocs;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM knowledge_vec WHERE doc_rowid NOT IN (SELECT rowid FROM knowledge_docs);";
            orphanDocs = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        int orphanMems;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM agent_memories_vec WHERE mem_rowid NOT IN (SELECT rowid FROM agent_memories WHERE valid_to IS NULL);";
            orphanMems = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        return (orphanDocs, orphanMems);
    }

    private static string NormalizeProfile(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
        {
            return "e5-small";
        }

        var normalized = profile.Trim().ToLowerInvariant();
        return normalized switch
        {
            "auto" or "fts5" or "e5-small" => normalized,
            _ => throw new ArgumentException($"Invalid profile '{profile}'. Expected: auto, fts5, or e5-small.", nameof(profile))
        };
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

        ContentSecurityGuard.ValidateHttpsExternalUri(new Uri(url));

        Console.WriteLine($"[Setup] Downloading {Path.GetFileName(targetPath)} from HuggingFace...");
        var partPath = targetPath + ".part";

        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        ContentSecurityGuard.ValidateHttpsExternalUri(response.RequestMessage?.RequestUri);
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
        Console.WriteLine("======================================================================");
        Console.WriteLine($" KnowledgeMcp Doctor — v{AppInfo.Version} ({RuntimeInformation.RuntimeIdentifier})");
        Console.WriteLine("======================================================================");
        if (report.Hardware is { } hw)
        {
            var simd = string.Join(", ", hw.SimdCapabilities);
            var ramText = hw.TotalRamMb > 0
                ? $"{hw.AvailableRamMb / 1024.0:F1} GB avail / {hw.TotalRamMb / 1024.0:F1} GB total"
                : "(unknown)";
            var diskText = hw.FreeDiskMb >= 0 ? $"{hw.FreeDiskMb / 1024.0:F1} GB free" : "(unknown)";
            Console.WriteLine($" Hardware       : {hw.LogicalCores} logical cores | {hw.Architecture} ({simd})");
            Console.WriteLine($" Memory / Disk  : {ramText} | {diskText}");
            Console.WriteLine($" ONNX Tuning    : intra_op={hw.OnnxTuning.IntraOpNumThreads}, inter_op={hw.OnnxTuning.InterOpNumThreads}, batch_parallel={hw.OnnxTuning.BatchMaxParallelism}{(hw.OnnxTuning.OverriddenByEnv ? " (env)" : "")}");
        }

        Console.WriteLine($" DB Path        : {report.DbPath}");
        Console.WriteLine($" SQLite WAL     : {(report.DbOk ? "OK" : "ERROR")} (schema v{report.SchemaVersion}, WAL {report.WalBytes / 1024.0:F1} KB)");
        Console.WriteLine($" Knowledge Docs : {report.DocCount} docs ({report.DocVectorCount} vectorized, {report.OrphanDocVectors} orphan vec)");
        Console.WriteLine($" Agent Memories : {report.MemoryCount} active ({report.MemoryVectorCount} vectorized, {report.OrphanMemoryVectors} orphan vec)");
        if (report.FixApplied is { } fix)
        {
            Console.WriteLine($" Maintenance    : removed_orphan_vec={fix.OrphanDocVectorsRemoved + fix.OrphanMemoryVectorsRemoved}, fts_rebuilt={fix.FtsRebuilt}, wal_truncated={fix.WalCheckpointed}, optimized={fix.Optimized}, vacuumed={fix.Vacuumed}");
        }
        Console.WriteLine($" sqlite-vec     : {(report.VecLoaded ? $"LOADED ({report.VecPath})" : "NOT FOUND (FTS5-only fallback)")}");
        Console.WriteLine($" Local ONNX     : {(report.ModelAvailable ? $"READY ({report.ModelDirectory})" : $"MISSING ({report.ModelDirectory})")}");
        if (report.ColdLoadLatencyMs.HasValue || report.WarmLatencyMs.HasValue)
        {
            var cold = report.ColdLoadLatencyMs.HasValue ? $"{report.ColdLoadLatencyMs.Value:F1} ms" : "n/a";
            var warm = report.WarmLatencyMs.HasValue ? $"✓ {report.WarmLatencyMs.Value:F1} ms" : "n/a";
            Console.WriteLine($" ONNX Latency   : cold={cold} | warm median={warm} (384-dim cosine)");
        }

        if (report.SkillHygiene is { } hygiene)
        {
            var status = hygiene.Passed ? "PASS" : "FAIL";
            Console.WriteLine($" Skill Hygiene  : {status} ({hygiene.SkillsScanned} skills scanned, {hygiene.Issues.Count} issues)");
            foreach (var issue in hygiene.Issues)
            {
                Console.WriteLine($"   - [{issue.Severity}] {issue.SkillPath} ({issue.Rule}): {issue.Message}");
            }
        }

        var clients = report.DetectedClients.Count > 0 ? string.Join(", ", report.DetectedClients) : "(none detected)";
        Console.WriteLine($" MCP Clients    : {clients}");
        if (report.LocalLlm is { } localLlm)
        {
            Console.WriteLine($" Local LLM      : {localLlm.StatusMessage}");
        }

        if (report.LocalOcr is { } localOcr)
        {
            Console.WriteLine($" Local OCR      : {localOcr.StatusMessage}");
        }

        Console.WriteLine(" Import Formats : .md, .txt, .pdf (+scanned OCR), .xlsx, .csv/.tsv, .docx, .pptx, .svg, images (--ocr | --vision)");

        if (report.EmbeddingFit is { Count: > 0 } matrix)
        {
            Console.WriteLine("----------------------------------------------------------------------");
            Console.WriteLine($" Embedding Fit Matrix (Sidecar RAM budget: {report.SidecarRamBudgetMb / 1024.0:F2} GB)");
            Console.WriteLine($" {"Profile",-23} {"Dim",5} {"Disk",7} {"Est RSS",8} {"Latency",11}  {"Fit",-9} Status");
            foreach (var entry in matrix)
            {
                var dimStr = entry.Dimensions == 0 ? "-" : entry.Dimensions.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var latPrefix = entry.IsMeasuredLatency ? "✓" : "~";
                var latStr = $"{latPrefix} {entry.EstimatedWarmLatencyMs:F1} ms";
                var status = entry.IsActive
                    ? "[ACTIVE]"
                    : entry.IsSupportedNow ? "(supported)" : $"({entry.Notes})";
                Console.WriteLine($" {entry.Profile,-23} {dimStr,5} {entry.DiskMb,4} MB {entry.EstimatedPeakRssMb,5} MB {latStr,11}  {entry.FitLevel,-9} {status}");
            }

            if (!string.IsNullOrWhiteSpace(report.RecommendedProfile))
            {
                Console.WriteLine($" Recommendation : {report.RecommendedProfile}");
            }
        }

        Console.WriteLine("======================================================================");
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
