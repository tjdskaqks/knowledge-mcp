using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using KnowledgeMcp.Diagnostics;

namespace KnowledgeMcp.Ingestion;

internal sealed record VisionDescriptionResult(
    bool Succeeded,
    string? ModelUsed,
    string? Markdown,
    string? Warning = null);

internal static partial class LocalVisionDescriber
{
    public const int DefaultTimeoutMs = 120_000;

    private const string VisionPromptTemplate =
        "Analyze this image for a local developer knowledge base. Keep total output concise (under 200 words); omit decorative filler. Output Markdown with two sections:\n" +
        "## Visual Summary\n(1-3 bullets describing the diagram, UI, chart, or screenshot)\n" +
        "## Extracted Text\n(Preserve key visible text, labels, numbers, error messages, and names verbatim in the original language.)\n" +
        "Image: ";

    public static async Task<VisionDescriptionResult> DescribeImageAsync(
        string imagePath,
        string? explicitModel = null,
        string? ollamaHostOverride = null,
        string? pathEnvOverride = null,
        Func<string, string, CancellationToken, Task<string?>>? visionRunner = null,
        int timeoutMs = DefaultTimeoutMs,
        CancellationToken ct = default)
    {
        var rawHost = ollamaHostOverride ?? Environment.GetEnvironmentVariable("OLLAMA_HOST");
        if (!HardwareProbe.IsLoopbackOllamaHost(rawHost))
        {
            return new VisionDescriptionResult(
                Succeeded: false,
                ModelUsed: null,
                Markdown: null,
                Warning: "Local vision blocked: non-loopback OLLAMA_HOST detected (fail-closed for zero-telemetry safety).");
        }

        if (!string.IsNullOrWhiteSpace(explicitModel) && !ValidModelNameRegex().IsMatch(explicitModel.Trim()))
        {
            return new VisionDescriptionResult(
                Succeeded: false,
                ModelUsed: null,
                Markdown: null,
                Warning: $"Invalid local vision model name '{explicitModel}'.");
        }

        if (visionRunner is not null)
        {
            var runnerModel = string.IsNullOrWhiteSpace(explicitModel) ? "qwen3.5:4b" : explicitModel.Trim();
            var rawOut = await visionRunner(runnerModel, imagePath, ct);
            var cleanedOut = CleanVisionOutput(rawOut);
            return string.IsNullOrWhiteSpace(cleanedOut)
                ? new VisionDescriptionResult(false, runnerModel, null, "Local vision runner returned empty output.")
                : new VisionDescriptionResult(true, runnerModel, cleanedOut);
        }

        var ollamaExe = HardwareProbe.FindOllamaExecutablePath(pathEnvOverride);
        if (string.IsNullOrWhiteSpace(ollamaExe))
        {
            return new VisionDescriptionResult(
                Succeeded: false,
                ModelUsed: null,
                Markdown: null,
                Warning: "Ollama CLI not found (install Ollama + 'ollama pull qwen3.5:4b' for local --vision image indexing).");
        }

        var model = explicitModel?.Trim();
        if (string.IsNullOrEmpty(model))
        {
            var hw = HardwareProbe.Detect();
            var installed = HardwareProbe.ListOllamaModels(ollamaExe);
            model = HardwareProbe.SelectRecommendedVisionModel(installed, hw.AvailableRamMb);
            if (string.IsNullOrEmpty(model))
            {
                return new VisionDescriptionResult(
                    Succeeded: false,
                    ModelUsed: null,
                    Markdown: null,
                    Warning: "No vision-capable Ollama model found (run 'ollama pull qwen3.5:4b' or pass --vision-model <name>).");
            }
        }

        var fullPath = Path.GetFullPath(imagePath);
        string? tempCopyPath = null;
        try
        {
            var effectivePath = fullPath;
            if (NeedsTempSafePath(fullPath))
            {
                var ext = Path.GetExtension(fullPath);
                if (string.IsNullOrWhiteSpace(ext))
                {
                    ext = ".png";
                }

                var safeTemp = Path.Combine(Path.GetTempPath(), $"kmcp_v_{Guid.NewGuid():N}{ext}");
                if (!NeedsTempSafePath(safeTemp))
                {
                    File.Copy(fullPath, safeTemp, overwrite: true);
                    tempCopyPath = safeTemp;
                    effectivePath = safeTemp;
                }
            }

            // Forward slashes avoid Windows backslash escape collisions (e.g. \t, \n) inside ollama run prompt parsing.
            var promptImagePath = effectivePath.Replace('\\', '/');
            var prompt = VisionPromptTemplate + promptImagePath;

            var (exitCode, stdout, stderr) = await RunOllamaVisionProcessAsync(ollamaExe, model, prompt, timeoutMs, ct);
            if (exitCode != 0)
            {
                var errSnippet = CleanAnsi(stderr).Trim();
                if (errSnippet.Length > 200)
                {
                    errSnippet = errSnippet[..200] + "...";
                }

                return new VisionDescriptionResult(
                    Succeeded: false,
                    ModelUsed: model,
                    Markdown: null,
                    Warning: $"Ollama vision failed for '{Path.GetFileName(imagePath)}' (exit={exitCode}): {errSnippet}");
            }

            var cleaned = CleanVisionOutput(stdout);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                return new VisionDescriptionResult(
                    Succeeded: false,
                    ModelUsed: model,
                    Markdown: null,
                    Warning: $"Ollama vision returned empty output for '{Path.GetFileName(imagePath)}'.");
            }

            return new VisionDescriptionResult(Succeeded: true, ModelUsed: model, Markdown: cleaned);
        }
        finally
        {
            if (tempCopyPath is not null)
            {
                try
                {
                    File.Delete(tempCopyPath);
                }
                catch (IOException)
                {
                    // Ignore transient cleanup failure.
                }
            }
        }
    }

    internal static string CleanVisionOutput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = CleanAnsi(raw);
        text = ThinkBlockRegex().Replace(text, string.Empty);
        text = UnclosedThinkBlockRegex().Replace(text, string.Empty);
        return text.Trim();
    }

    private static string CleanAnsi(string text)
        => string.IsNullOrEmpty(text) ? string.Empty : AnsiEscapeRegex().Replace(text, string.Empty);

    private static bool NeedsTempSafePath(string path)
    {
        foreach (var ch in path)
        {
            if (char.IsWhiteSpace(ch) || ch > 127)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunOllamaVisionProcessAsync(
        string ollamaExe,
        string model,
        string prompt,
        int timeoutMs,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ollamaExe,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--think=false");
        psi.ArgumentList.Add("--nowordwrap");
        psi.ArgumentList.Add("--keepalive");
        psi.ArgumentList.Add("5m");
        psi.ArgumentList.Add(model);
        psi.ArgumentList.Add(prompt);

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            return (-1, string.Empty, "Failed to start ollama process.");
        }

        // Critical on Windows: close stdin immediately so ollama run never waits for interactive EOF.
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillTree(proc);
            return (-2, string.Empty, $"Timed out after {timeoutMs / 1000}s.");
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return (proc.ExitCode, stdout, stderr);
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // Ignore best-effort kill failures.
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidModelNameRegex();

    [GeneratedRegex(@"<think\b[^>]*>[\s\S]*?</think>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThinkBlockRegex();

    [GeneratedRegex(@"<think\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnclosedThinkBlockRegex();

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapeRegex();
}
