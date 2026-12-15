using System.Globalization;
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

            if (!inFence && PipeToShellRegex().IsMatch(trimmed.ToString()))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"\b(?:curl|wget)\b[^\r\n|]*\|\s*(?:ba|z)?sh\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PipeToShellRegex();
}
