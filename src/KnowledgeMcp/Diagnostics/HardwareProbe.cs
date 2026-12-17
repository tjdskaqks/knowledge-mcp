using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text.RegularExpressions;
using KnowledgeMcp.Security;

namespace KnowledgeMcp.Diagnostics;

public sealed record OnnxTuningRecommendation(
    int IntraOpNumThreads,
    int InterOpNumThreads,
    int BatchMaxParallelism,
    bool OverriddenByEnv);

public sealed record HardwareProfile(
    int LogicalCores,
    string Architecture,
    string OsDescription,
    IReadOnlyList<string> SimdCapabilities,
    long TotalRamMb,
    long AvailableRamMb,
    long FreeDiskMb,
    bool IsAppleSilicon,
    OnnxTuningRecommendation OnnxTuning);

public sealed record EmbeddingFitEntry(
    string Profile,
    int Dimensions,
    int DiskMb,
    int EstimatedPeakRssMb,
    double EstimatedWarmLatencyMs,
    bool IsMeasuredLatency,
    string FitLevel,
    bool IsActive,
    bool IsSupportedNow,
    string Notes);

public sealed record SkillHygieneIssue(
    string SkillPath,
    string Severity,
    string Rule,
    string Message);

public sealed record SkillHygieneReport(
    int SkillsScanned,
    bool Passed,
    IReadOnlyList<SkillHygieneIssue> Issues);

public sealed record LocalLlmProbeReport(
    bool Detected,
    string? Runtime,
    string? ExecutablePath,
    IReadOnlyList<string> InstalledModels,
    string? RecommendedModel,
    bool HostBlocked,
    string StatusMessage,
    bool VisionCapable = false);

public sealed record LocalOcrProbeReport(
    bool Available,
    string? Engine,
    string StatusMessage);

public static class HardwareProbe
{
    public const string OnnxThreadsEnvVar = "KNOWLEDGE_MCP_ONNX_THREADS";
    private const long BytesPerMb = 1024L * 1024L;

    public static HardwareProfile Detect(string? diskProbeDirectory = null, long? ramMbOverride = null)
    {
        var cores = Math.Max(1, Environment.ProcessorCount);
        var arch = RuntimeInformation.ProcessArchitecture;
        var isAppleSilicon = OperatingSystem.IsMacOS() && arch == Architecture.Arm64;
        var simd = DetectSimdCapabilities();

        var (totalRamMb, availRamMb) = ramMbOverride is > 0
            ? (ramMbOverride.Value, (long)Math.Round(ramMbOverride.Value * 0.70))
            : DetectMemoryMb();

        var freeDiskMb = DetectFreeDiskMb(diskProbeDirectory);
        var tuning = RecommendOnnxConfig(cores, availRamMb);

        return new HardwareProfile(
            LogicalCores: cores,
            Architecture: arch.ToString(),
            OsDescription: RuntimeInformation.OSDescription.Trim(),
            SimdCapabilities: simd,
            TotalRamMb: totalRamMb,
            AvailableRamMb: availRamMb,
            FreeDiskMb: freeDiskMb,
            IsAppleSilicon: isAppleSilicon,
            OnnxTuning: tuning);
    }

    public static OnnxTuningRecommendation RecommendOnnxConfig(
        int logicalCores,
        long availableRamMb,
        string? envThreadsOverride = null)
    {
        var cores = Math.Max(1, logicalCores);
        var rawEnv = envThreadsOverride ?? Environment.GetEnvironmentVariable(OnnxThreadsEnvVar);

        int intra;
        var overridden = false;
        if (!string.IsNullOrWhiteSpace(rawEnv)
            && int.TryParse(rawEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            intra = Math.Clamp(parsed, 1, cores);
            overridden = true;
        }
        else if ((availableRamMb > 0 && availableRamMb < 1024) || cores <= 2)
        {
            intra = 1;
        }
        else if (cores >= 12)
        {
            intra = Math.Min(6, cores / 2);
        }
        else
        {
            intra = Math.Clamp(cores / 2, 2, 4);
        }

        var batchParallel = cores <= 2 || (availableRamMb > 0 && availableRamMb < 1536)
            ? 1
            : Math.Clamp(cores / 4, 2, 4);

        return new OnnxTuningRecommendation(
            IntraOpNumThreads: intra,
            InterOpNumThreads: 1,
            BatchMaxParallelism: batchParallel,
            OverriddenByEnv: overridden);
    }

    private static IReadOnlyList<string> DetectSimdCapabilities()
    {
        var caps = new List<string>(4);
        if (Avx512F.IsSupported)
        {
            caps.Add("AVX-512");
        }

        if (AvxVnni.IsSupported)
        {
            caps.Add("AVX-VNNI");
        }

        if (Avx2.IsSupported)
        {
            caps.Add("AVX2");
        }
        else if (Sse42.IsSupported)
        {
            caps.Add("SSE4.2");
        }

        if (Dp.IsSupported)
        {
            caps.Add("ARM64-DP");
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            caps.Add("NEON");
        }

        if (caps.Count == 0)
        {
            caps.Add("Scalar");
        }

        return caps;
    }

    private static (long TotalMb, long AvailableMb) DetectMemoryMb()
    {
        if (OperatingSystem.IsWindows() && TryReadWindowsMemoryMb(out var winTotal, out var winAvail))
        {
            return (winTotal, winAvail);
        }

        if (OperatingSystem.IsLinux() && TryReadLinuxMemoryMb(out var linTotal, out var linAvail))
        {
            return (linTotal, linAvail);
        }

        var gcInfo = GC.GetGCMemoryInfo();
        var totalMb = Math.Max(0L, gcInfo.TotalAvailableMemoryBytes / BytesPerMb);
        var loadMb = Math.Max(0L, gcInfo.MemoryLoadBytes / BytesPerMb);
        var availMb = totalMb > 0
            ? Math.Max(0L, totalMb - Math.Min(totalMb, loadMb))
            : 0L;
        return (totalMb, availMb);
    }

    private static bool TryReadWindowsMemoryMb(out long totalMb, out long availMb)
    {
        totalMb = 0;
        availMb = 0;
        try
        {
            var status = new MemoryStatusEx { DwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status))
            {
                return false;
            }

            totalMb = (long)(status.UllTotalPhys / (ulong)BytesPerMb);
            availMb = (long)(status.UllAvailPhys / (ulong)BytesPerMb);
            return totalMb > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryReadLinuxMemoryMb(out long totalMb, out long availMb)
    {
        totalMb = 0;
        availMb = 0;
        try
        {
            if (!File.Exists("/proc/meminfo"))
            {
                return false;
            }

            long memTotalKb = 0;
            long memAvailKb = 0;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                {
                    memTotalKb = ParseMemInfoKb(line);
                }
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                {
                    memAvailKb = ParseMemInfoKb(line);
                }
            }

            if (memTotalKb <= 0)
            {
                return false;
            }

            totalMb = memTotalKb / 1024;
            availMb = memAvailKb > 0 ? memAvailKb / 1024 : (long)(totalMb * 0.6);

            // Respect Linux cgroup v2 container memory ceiling when present
            if (File.Exists("/sys/fs/cgroup/memory.max"))
            {
                var maxText = File.ReadAllText("/sys/fs/cgroup/memory.max").Trim();
                if (long.TryParse(maxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxBytes) && maxBytes > 0)
                {
                    var cgTotalMb = maxBytes / BytesPerMb;
                    if (cgTotalMb > 0 && cgTotalMb < totalMb)
                    {
                        totalMb = cgTotalMb;
                        if (File.Exists("/sys/fs/cgroup/memory.current"))
                        {
                            var curText = File.ReadAllText("/sys/fs/cgroup/memory.current").Trim();
                            if (long.TryParse(curText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var curBytes) && curBytes >= 0)
                            {
                                var cgAvailMb = Math.Max(0L, (maxBytes - curBytes) / BytesPerMb);
                                availMb = Math.Min(availMb, cgAvailMb);
                            }
                        }
                        else
                        {
                            availMb = Math.Min(availMb, totalMb);
                        }
                    }
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static long ParseMemInfoKb(string line)
    {
        var colonIdx = line.IndexOf(':');
        if (colonIdx < 0)
        {
            return 0;
        }

        var parts = line[(colonIdx + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb)
            ? kb
            : 0;
    }

    private static long DetectFreeDiskMb(string? directoryPath)
    {
        try
        {
            var probe = string.IsNullOrWhiteSpace(directoryPath)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : Path.GetFullPath(directoryPath);
            var root = Path.GetPathRoot(probe);
            if (string.IsNullOrWhiteSpace(root))
            {
                return -1;
            }

            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace / BytesPerMb;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static readonly string[] PreferredLocalSummarizerModels =
    [
        "qwen3.5:4b",
        "qwen3.5:2b",
        "qwen2.5:3b",
        "qwen2.5-coder:3b",
        "qwen3:4b",
        "gemma3:4b",
        "llama3.2:3b",
        "phi4-mini",
        "gemma4:e2b",
        "gemma3n:e2b",
        "qwen3:1.7b",
        "qwen2.5:1.5b",
        "qwen2.5-coder:1.5b",
        "qwen3.5:0.8b",
        "gemma3:1b",
        "llama3.2:1b",
        "qwen3:0.6b"
    ];

    private static readonly string[] PreferredVisionModels =
    [
        "qwen3.5:4b",
        "qwen3.5:2b",
        "gemma4:e2b",
        "gemma3:4b",
        "qwen2.5vl:3b",
        "qwen2.5-vl:3b",
        "llama3.2-vision",
        "minicpm-v",
        "llava",
        "moondream",
        "qwen3.5:9b",
        "gemma4:e4b",
        "qwen2.5vl:7b"
    ];

    private static readonly string[] KnownVisionModelPrefixes =
    [
        "qwen3.5",
        "gemma4",
        "gemma3:4b",
        "gemma3:12b",
        "gemma3:27b",
        "gemma3n",
        "qwen2.5vl",
        "qwen2.5-vl",
        "qwen3-vl",
        "llama3.2-vision",
        "minicpm-v",
        "llava",
        "moondream",
        "granite3.2-vision",
        "pixtral"
    ];

    private static readonly string[] EmbeddingModelKeywords =
    [
        "embed",
        "minilm",
        "bge-",
        "e5-",
        "paraphrase",
        "rerank"
    ];

    internal static bool IsEmbeddingOnlyModelName(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return true;
        }

        foreach (var kw in EmbeddingModelKeywords)
        {
            if (modelName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsKnownVisionModelName(string modelName)
    {
        if (IsEmbeddingOnlyModelName(modelName))
        {
            return false;
        }

        var trimmed = modelName.Trim();
        foreach (var prefix in KnownVisionModelPrefixes)
        {
            if (string.Equals(trimmed, prefix, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(prefix + ":", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? SelectRecommendedVisionModel(
        IReadOnlyList<(string Name, double SizeGb)> models,
        long availableRamMb)
    {
        if (models.Count == 0)
        {
            return null;
        }

        var maxSizeGb = availableRamMb > 0 && availableRamMb < 4096 ? 3.5 : 8.5;

        foreach (var preferred in PreferredVisionModels)
        {
            foreach (var (name, sizeGb) in models)
            {
                if (!IsKnownVisionModelName(name))
                {
                    continue;
                }

                if (sizeGb > 0 && sizeGb > maxSizeGb)
                {
                    continue;
                }

                if (string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(preferred + ":", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(preferred + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }
        }

        string? smallestName = null;
        var smallestSize = double.MaxValue;
        foreach (var (name, sizeGb) in models)
        {
            if (!IsKnownVisionModelName(name))
            {
                continue;
            }

            if (sizeGb > 0 && sizeGb <= maxSizeGb && sizeGb < smallestSize)
            {
                smallestSize = sizeGb;
                smallestName = name;
            }
            else if (sizeGb <= 0 && smallestName is null)
            {
                smallestName = name;
            }
        }

        return smallestName;
    }

    public static bool IsLoopbackOllamaHost(string? rawHost)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return true;
        }

        var trimmed = rawHost.Trim();
        var candidate = trimmed.Contains("://", StringComparison.Ordinal)
            ? trimmed
            : "http://" + trimmed;

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return IPAddress.IsLoopback(ip)
                || ip.Equals(IPAddress.Any)
                || ip.Equals(IPAddress.IPv6Any);
        }

        return false;
    }

    public static LocalLlmProbeReport DetectLocalLlm(
        long availableRamMb,
        string? ollamaHostOverride = null,
        string? pathEnvOverride = null,
        Func<string, string?>? runOllamaList = null)
    {
        var rawHost = ollamaHostOverride ?? Environment.GetEnvironmentVariable("OLLAMA_HOST");
        var hostLoopback = IsLoopbackOllamaHost(rawHost);

        var (runtime, exePath) = FindLocalLlmRuntime(pathEnvOverride);
        if (runtime is null || exePath is null)
        {
            return new LocalLlmProbeReport(
                Detected: false,
                Runtime: null,
                ExecutablePath: null,
                InstalledModels: [],
                RecommendedModel: null,
                HostBlocked: false,
                StatusMessage: "NOT FOUND (optional: install Ollama + e.g. 'ollama pull qwen3.5:4b' for local auto-summarization)");
        }

        if (string.Equals(runtime, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            if (!hostLoopback)
            {
                return new LocalLlmProbeReport(
                    Detected: true,
                    Runtime: "ollama",
                    ExecutablePath: exePath,
                    InstalledModels: [],
                    RecommendedModel: null,
                    HostBlocked: true,
                    StatusMessage: "BLOCKED (non-loopback OLLAMA_HOST detected — fail-closed for zero-telemetry safety)");
            }

            var listOutput = runOllamaList is not null
                ? runOllamaList(exePath)
                : RunLocalCliCommand(exePath, "list", timeoutMs: 2000);
            var parsed = ParseOllamaListOutput(listOutput);
            var names = parsed.Select(static m => m.Name).ToArray();
            var recommended = SelectRecommendedLocalModel(parsed, availableRamMb);
            var visionModel = SelectRecommendedVisionModel(parsed, availableRamMb);
            var visionCapable = (recommended is not null && IsKnownVisionModelName(recommended)) || visionModel is not null;

            if (recommended is not null)
            {
                var visionTag = visionCapable ? " [vision]" : string.Empty;
                return new LocalLlmProbeReport(
                    Detected: true,
                    Runtime: "ollama",
                    ExecutablePath: exePath,
                    InstalledModels: names,
                    RecommendedModel: recommended,
                    HostBlocked: false,
                    StatusMessage: $"READY (ollama: {recommended}{visionTag} — enable via 'goal_guard.py config --set localSummarizer=ollama --set localLlmModel={recommended}')",
                    VisionCapable: visionCapable);
            }

            return new LocalLlmProbeReport(
                Detected: true,
                Runtime: "ollama",
                ExecutablePath: exePath,
                InstalledModels: names,
                RecommendedModel: null,
                HostBlocked: false,
                StatusMessage: names.Length == 0
                    ? "INSTALLED (ollama found, no lightweight model pulled yet — run 'ollama pull qwen3.5:4b')"
                    : $"INSTALLED (ollama found with {names.Length} model(s), none <= 4.5 GB chat-capable — run 'ollama pull qwen3.5:4b')",
                VisionCapable: visionCapable);
        }

        return new LocalLlmProbeReport(
            Detected: true,
            Runtime: runtime,
            ExecutablePath: exePath,
            InstalledModels: [],
            RecommendedModel: null,
            HostBlocked: false,
            StatusMessage: $"DETECTED ({runtime} at {exePath}; automatic hook summarization currently targets Ollama CLI)");
    }

    internal static List<(string Name, double SizeGb)> ListOllamaModels(string ollamaExePath)
        => ParseOllamaListOutput(RunLocalCliCommand(ollamaExePath, "list", timeoutMs: 2500));

    internal static List<(string Name, double SizeGb)> ParseOllamaListOutput(string? output)
    {
        var result = new List<(string Name, double SizeGb)>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return result;
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("NAME", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 1)
            {
                continue;
            }

            var name = tokens[0].Trim();
            if (name.Length == 0)
            {
                continue;
            }

            double sizeGb = 0;
            for (var i = 1; i + 1 < tokens.Length; i++)
            {
                if (double.TryParse(tokens[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    var unit = tokens[i + 1].ToUpperInvariant();
                    if (unit == "GB")
                    {
                        sizeGb = num;
                        break;
                    }

                    if (unit == "MB")
                    {
                        sizeGb = num / 1024.0;
                        break;
                    }
                }
            }

            result.Add((name, sizeGb));
        }

        return result;
    }

    internal static string? SelectRecommendedLocalModel(
        IReadOnlyList<(string Name, double SizeGb)> models,
        long availableRamMb)
    {
        if (models.Count == 0)
        {
            return null;
        }

        var maxSizeGb = availableRamMb > 0 && availableRamMb < 4096 ? 2.5 : 4.5;

        foreach (var preferred in PreferredLocalSummarizerModels)
        {
            foreach (var (name, sizeGb) in models)
            {
                if (IsEmbeddingOnlyModelName(name))
                {
                    continue;
                }

                if (sizeGb > 0 && sizeGb > maxSizeGb)
                {
                    continue;
                }

                if (string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(preferred + ":", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(preferred + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }
        }

        string? smallestName = null;
        var smallestSize = double.MaxValue;
        foreach (var (name, sizeGb) in models)
        {
            if (IsEmbeddingOnlyModelName(name))
            {
                continue;
            }

            if (sizeGb > 0 && sizeGb <= maxSizeGb && sizeGb < smallestSize)
            {
                smallestSize = sizeGb;
                smallestName = name;
            }
        }

        return smallestName;
    }

    internal static string? FindOllamaExecutablePath(string? pathEnvOverride = null)
    {
        var (runtime, exePath) = FindLocalLlmRuntime(pathEnvOverride);
        return string.Equals(runtime, "ollama", StringComparison.OrdinalIgnoreCase) ? exePath : null;
    }

    internal static string? FindTesseractExecutablePath(string? pathEnvOverride = null)
    {
        var pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];

        foreach (var dir in dirs)
        {
            foreach (var ext in exts)
            {
                var full = Path.Combine(dir, "tesseract" + ext);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        if (OperatingSystem.IsWindows() && pathEnvOverride is null)
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(pf))
            {
                var cand = Path.Combine(pf, "Tesseract-OCR", "tesseract.exe");
                if (File.Exists(cand))
                {
                    return cand;
                }
            }
        }

        return null;
    }

    public static LocalOcrProbeReport DetectLocalOcr(string? pathEnvOverride = null)
    {
        if (pathEnvOverride is null)
        {
            if (OperatingSystem.IsWindows())
            {
                var psPath = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                if (File.Exists(psPath))
                {
                    return new LocalOcrProbeReport(
                        Available: true,
                        Engine: "windows-ocr",
                        StatusMessage: "READY (Windows.Media.Ocr built-in — zero LLM required)");
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (File.Exists("/usr/bin/osascript"))
                {
                    return new LocalOcrProbeReport(
                        Available: true,
                        Engine: "macos-vision",
                        StatusMessage: "READY (Apple Vision built-in via osascript — zero LLM required)");
                }
            }
        }

        var tesseractPath = FindTesseractExecutablePath(pathEnvOverride);
        if (!string.IsNullOrWhiteSpace(tesseractPath))
        {
            return new LocalOcrProbeReport(
                Available: true,
                Engine: "tesseract",
                StatusMessage: $"READY (tesseract at {tesseractPath} — zero LLM required)");
        }

        return new LocalOcrProbeReport(
            Available: false,
            Engine: null,
            StatusMessage: "NOT FOUND (optional: install tesseract-ocr for offline image/scanned-PDF OCR)");
    }

    internal static (string? Runtime, string? ExecutablePath) FindLocalLlmRuntime(string? pathEnvOverride = null)
    {
        var pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        (string Runtime, string BaseName)[] candidates =
        [
            ("ollama", "ollama"),
            ("llama-cli", "llama-cli"),
            ("lmstudio", "lms"),
            ("foundry", "foundry")
        ];

        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];

        foreach (var (runtime, baseName) in candidates)
        {
            foreach (var dir in dirs)
            {
                foreach (var ext in exts)
                {
                    var full = Path.Combine(dir, baseName + ext);
                    if (File.Exists(full))
                    {
                        return (runtime, full);
                    }
                }
            }

            if (OperatingSystem.IsWindows()
                && pathEnvOverride is null
                && string.Equals(runtime, "ollama", StringComparison.OrdinalIgnoreCase))
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    var fallback = Path.Combine(localAppData, "Programs", "Ollama", "ollama.exe");
                    if (File.Exists(fallback))
                    {
                        return ("ollama", fallback);
                    }
                }
            }
        }

        return (null, null);
    }

    private static string? RunLocalCliCommand(string executablePath, string arguments, int timeoutMs)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start())
            {
                return null;
            }

            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(timeoutMs))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Ignore best-effort cleanup failure.
                }

                return null;
            }

            return proc.ExitCode == 0 ? output : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint DwLength;
        public uint DwMemoryLoad;
        public ulong UllTotalPhys;
        public ulong UllAvailPhys;
        public ulong UllTotalPageFile;
        public ulong UllAvailPageFile;
        public ulong UllTotalVirtual;
        public ulong UllAvailVirtual;
        public ulong UllAvailExtendedVirtual;
    }

#pragma warning disable SYSLIB1054 // Keep AllowUnsafeBlocks disabled for clean single-file builds
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
#pragma warning restore SYSLIB1054
}

public static class EmbeddingFitEvaluator
{
    private readonly record struct ModelSpec(
        string Profile,
        int Dimensions,
        int DiskMb,
        int EstPeakRssMb,
        double BaseWarmLatencyMs,
        bool SupportedNow,
        string Notes);

    private static readonly ModelSpec[] Catalog =
    [
        new("FTS5-only", 0, 0, 25, 0.5, true, "lexical trigram (--skip-model)"),
        new("multilingual-e5-small", 384, 123, 350, 18.0, true, "default INT8 ONNX"),
        new("EmbeddingGemma-300M", 768, 300, 650, 45.0, false, "future / MRL 384d"),
        new("Qwen3-Embedding-0.6B", 1024, 600, 1200, 95.0, false, "future / MRL 384d"),
        new("BGE-M3", 1024, 580, 1500, 125.0, false, "future")
    ];

    public static double ComputeSidecarBudgetMb(HardwareProfile hw)
        => Math.Round(Math.Max(0.0, Math.Min(hw.AvailableRamMb * 0.40, hw.TotalRamMb * 0.25)), 1);

    public static IReadOnlyList<EmbeddingFitEntry> Evaluate(
        HardwareProfile hw,
        bool activeModelAvailable,
        double? measuredWarmLatencyMs)
    {
        var sidecarBudgetMb = ComputeSidecarBudgetMb(hw);
        var simdMult = ResolveSimdMultiplier(hw.SimdCapabilities);
        var calFactor = measuredWarmLatencyMs is > 0
            ? Math.Clamp(measuredWarmLatencyMs.Value / (18.0 * simdMult), 0.4, 4.0)
            : 1.0;

        var results = new EmbeddingFitEntry[Catalog.Length];
        for (var i = 0; i < Catalog.Length; i++)
        {
            var spec = Catalog[i];
            var isFtsOnly = spec.Dimensions == 0;
            var isActive = isFtsOnly
                ? !activeModelAvailable
                : spec.SupportedNow && activeModelAvailable;

            var isMeasured = !isFtsOnly && spec.SupportedNow && measuredWarmLatencyMs is > 0;
            var latencyMs = isFtsOnly
                ? spec.BaseWarmLatencyMs
                : isMeasured
                    ? Math.Round(measuredWarmLatencyMs!.Value, 1)
                    : Math.Round(spec.BaseWarmLatencyMs * simdMult * calFactor, 1);

            var fit = ClassifyFit(spec, hw, sidecarBudgetMb, simdMult, latencyMs, isActive);
            results[i] = new EmbeddingFitEntry(
                Profile: spec.Profile,
                Dimensions: spec.Dimensions,
                DiskMb: spec.DiskMb,
                EstimatedPeakRssMb: spec.EstPeakRssMb,
                EstimatedWarmLatencyMs: latencyMs,
                IsMeasuredLatency: isMeasured,
                FitLevel: fit,
                IsActive: isActive,
                IsSupportedNow: spec.SupportedNow,
                Notes: spec.Notes);
        }

        return results;
    }

    public static string RecommendProfile(IReadOnlyList<EmbeddingFitEntry> matrix)
    {
        var e5 = matrix.FirstOrDefault(static e => string.Equals(e.Profile, "multilingual-e5-small", StringComparison.Ordinal));
        return e5 is not null && !string.Equals(e5.FitLevel, "TooLarge", StringComparison.Ordinal)
            ? "multilingual-e5-small"
            : "FTS5-only";
    }

    private static double ResolveSimdMultiplier(IReadOnlyList<string> caps)
    {
        if (caps.Contains("AVX-VNNI", StringComparer.OrdinalIgnoreCase)
            || caps.Contains("AVX-512", StringComparer.OrdinalIgnoreCase)
            || caps.Contains("ARM64-DP", StringComparer.OrdinalIgnoreCase))
        {
            return 0.75;
        }

        if (caps.Contains("AVX2", StringComparer.OrdinalIgnoreCase)
            || caps.Contains("NEON", StringComparer.OrdinalIgnoreCase))
        {
            return 1.0;
        }

        return 2.2;
    }

    private static string ClassifyFit(
        ModelSpec spec,
        HardwareProfile hw,
        double sidecarBudgetMb,
        double simdMult,
        double estLatencyMs,
        bool isActive)
    {
        if (spec.Dimensions == 0)
        {
            return "Perfect";
        }

        var ramKnown = hw.AvailableRamMb > 0;
        if (ramKnown && (spec.EstPeakRssMb > hw.AvailableRamMb * 0.60 || hw.AvailableRamMb < 1024))
        {
            return "TooLarge";
        }

        if (hw.FreeDiskMb >= 0 && spec.DiskMb > 0 && !isActive && hw.FreeDiskMb < spec.DiskMb * 1.5)
        {
            return "TooLarge";
        }

        if ((ramKnown && spec.EstPeakRssMb > sidecarBudgetMb * 0.80) || simdMult > 1.5 || estLatencyMs > 150.0)
        {
            return "Tight";
        }

        if ((!ramKnown || spec.EstPeakRssMb <= sidecarBudgetMb * 0.50) && simdMult <= 1.0 && estLatencyMs <= 50.0)
        {
            return "Perfect";
        }

        return "Good";
    }
}

public static partial class SkillHygieneScanner
{
    public static SkillHygieneReport ScanSkillsDirectory(string? skillsRootOverride = null)
    {
        var root = ResolveSkillsDirectory(skillsRootOverride);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            return new SkillHygieneReport(0, Passed: true, []);
        }

        var skillFiles = Directory.EnumerateFiles(root, "SKILL.md", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var issues = new List<SkillHygieneIssue>();
        foreach (var file in skillFiles)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            string content;
            try
            {
                content = File.ReadAllText(file);
            }
            catch (IOException ex)
            {
                issues.Add(new SkillHygieneIssue(rel, "error", "unreadable", ex.Message));
                continue;
            }

            if (!HasValidFrontmatter(content))
            {
                issues.Add(new SkillHygieneIssue(rel, "error", "frontmatter", "Missing YAML frontmatter with required 'name:' and 'description:' fields."));
            }

            var secret = ContentSecurityGuard.DetectSecret(content);
            if (secret is not null)
            {
                issues.Add(new SkillHygieneIssue(rel, "error", "secret", $"Detected embedded secret pattern ({secret})."));
            }

            if (ContentSecurityGuard.HasInvisibleSpoofingChars(content))
            {
                issues.Add(new SkillHygieneIssue(rel, "error", "bidi_spoofing", "Detected invisible/BiDi Unicode spoofing characters."));
            }

            if (ContainsUnfencedPipeToShell(content))
            {
                issues.Add(new SkillHygieneIssue(rel, "warning", "pipe_to_shell", "Detected unquoted curl/wget pipe-to-shell instruction outside fenced code blocks."));
            }
        }

        var passed = issues.All(static i => !string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase));
        return new SkillHygieneReport(skillFiles.Length, passed, issues);
    }

    private static string? ResolveSkillsDirectory(string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return Path.GetFullPath(overrideDir);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var installed = Path.Combine(home, ".gemini", "config", "plugins", "solo-goal-harness", "skills");
        if (Directory.Exists(installed))
        {
            return installed;
        }

        var bundled = Path.Combine(AppContext.BaseDirectory, "plugins", "solo-goal-harness", "skills");
        return Directory.Exists(bundled) ? bundled : null;
    }

    private static bool HasValidFrontmatter(string content)
    {
        var trimmed = content.TrimStart('\uFEFF');
        if (!trimmed.StartsWith("---", StringComparison.Ordinal))
        {
            return false;
        }

        var hasName = false;
        var hasDesc = false;
        var lineIndex = 0;

        foreach (var rawLine in trimmed.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (lineIndex == 0)
            {
                lineIndex++;
                if (!line.SequenceEqual("---".AsSpan()))
                {
                    return false;
                }

                continue;
            }

            lineIndex++;
            if (line.SequenceEqual("---".AsSpan()))
            {
                return hasName && hasDesc;
            }

            if (line.StartsWith("name:".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                hasName = true;
            }
            else if (line.StartsWith("description:".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                hasDesc = true;
            }
        }

        return false;
    }

    private static bool ContainsUnfencedPipeToShell(string content)
    {
        var inFence = false;
        foreach (var rawLine in content.AsSpan().EnumerateLines())
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```".AsSpan(), StringComparison.Ordinal)
                || trimmed.StartsWith("~~~".AsSpan(), StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (!inFence && PipeToShellRegex().IsMatch(trimmed))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"\b(?:curl|wget)\b[^\r\n|]*\|\s*(?:ba|z)?sh\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PipeToShellRegex();
}
