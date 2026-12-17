using System.Diagnostics;
using System.Text;
using KnowledgeMcp.Diagnostics;

namespace KnowledgeMcp.Ingestion;

public sealed record OcrExtractResult(
    bool Succeeded,
    string? Engine,
    string? Text,
    string? Warning = null);

internal static class LocalOcrEngine
{
    public const int DefaultTimeoutMs = 30_000;

    // Fixed PowerShell script reading image path strictly from KMCP_OCR_IMAGE env var (zero script injection).
    private const string WindowsWinRtOcrScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        $imgPath = $env:KMCP_OCR_IMAGE
        if ([string]::IsNullOrWhiteSpace($imgPath) -or -not (Test-Path -LiteralPath $imgPath)) {
            [Console]::Error.WriteLine('Image path not found.')
            exit 2
        }
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
        $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType=WindowsRuntime]
        $null = [Windows.Storage.StorageFile, Windows.Foundation, ContentType=WindowsRuntime]
        $null = [Windows.Globalization.Language, Windows.Foundation, ContentType=WindowsRuntime]

        $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() |
            Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]

        function Await-WinRt($op, $resultType) {
            $task = $asTaskGeneric.MakeGenericMethod($resultType).Invoke($null, @($op))
            $task.Wait()
            return $task.Result
        }

        $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
        if ($null -eq $engine) {
            $langs = [Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages
            if ($langs -and $langs.Count -gt 0) {
                $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($langs[0])
            }
        }
        if ($null -eq $engine) {
            [Console]::Error.WriteLine('No Windows OCR language pack available.')
            exit 3
        }

        $stream = $null
        $bitmap = $null
        try {
            $file = Await-WinRt ([Windows.Storage.StorageFile]::GetFileFromPathAsync($imgPath)) ([Windows.Storage.StorageFile])
            $stream = Await-WinRt ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
            $decoder = Await-WinRt ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
            $bitmap = Await-WinRt ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
            $result = Await-WinRt ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
            if ($null -ne $result -and $null -ne $result.Lines) {
                foreach ($line in $result.Lines) {
                    if (-not [string]::IsNullOrWhiteSpace($line.Text)) {
                        [Console]::Out.WriteLine($line.Text)
                    }
                }
            }
        }
        finally {
            if ($null -ne $bitmap) { $bitmap.Dispose() }
            if ($null -ne $stream) { $stream.Dispose() }
        }
        """;

    private static readonly string WindowsWinRtOcrEncodedCommand =
        Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsWinRtOcrScript));

    // Fixed macOS JXA Vision script returning joined OCR lines to stdout (NOT console.log which writes to stderr).
    private const string MacOsJxaVisionScript = """
        ObjC.import("AppKit");
        ObjC.import("Vision");
        function run(argv) {
            if (!argv || argv.length === 0) { return ""; }
            var url = $.NSURL.fileURLWithPath(argv[0]);
            var image = $.NSImage.alloc.initWithContentsOfURL(url);
            if (!image) { throw new Error("Failed to load image"); }
            var tiff = image.TIFFRepresentation;
            if (!tiff) { throw new Error("Failed to create TIFF representation"); }
            var handler = $.VNImageRequestHandler.alloc.initWithDataOptions(tiff, $.NSDictionary.dictionary);
            var req = $.VNRecognizeTextRequest.alloc.init;
            req.recognitionLevel = $.VNRequestTextRecognitionLevelAccurate;
            req.usesLanguageCorrection = true;
            if (typeof req.automaticallyDetectsLanguage !== "undefined") {
                req.automaticallyDetectsLanguage = true;
            } else {
                req.recognitionLanguages = $(["ko-KR", "en-US"]);
            }
            var ok = handler.performRequestsError($.NSArray.arrayWithObject(req), null);
            if (!ok) { throw new Error("Vision OCR request failed"); }
            var results = req.results;
            var out = [];
            for (var i = 0; i < results.count; i++) {
                var obs = results.objectAtIndex(i);
                var cands = obs.topCandidates(1);
                if (cands.count > 0) {
                    out.push(cands.objectAtIndex(0).string.js);
                }
            }
            return out.join("\n");
        }
        """;

    public static async Task<OcrExtractResult> ExtractTextAsync(
        string imagePath,
        string? pathEnvOverride = null,
        Func<string, CancellationToken, Task<OcrExtractResult>>? ocrRunner = null,
        bool skipOsNative = false,
        int timeoutMs = DefaultTimeoutMs,
        CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(imagePath);
        if (!File.Exists(fullPath))
        {
            return new OcrExtractResult(false, null, null, $"Image file not found: {imagePath}");
        }

        if (ocrRunner is not null)
        {
            var custom = await ocrRunner(fullPath, ct);
            var clean = NormalizeOcrText(custom.Text);
            return custom.Succeeded && !string.IsNullOrWhiteSpace(clean)
                ? custom with { Text = clean }
                : new OcrExtractResult(false, custom.Engine, null, custom.Warning ?? "OCR runner returned no text.");
        }

        string? osWarning = null;
        if (!skipOsNative)
        {
            if (OperatingSystem.IsWindows())
            {
                var winResult = await RunWindowsWinRtOcrAsync(fullPath, timeoutMs, ct);
                if (winResult.Succeeded)
                {
                    return winResult;
                }

                osWarning = winResult.Warning;
            }
            else if (OperatingSystem.IsMacOS())
            {
                var macResult = await RunMacOsVisionOcrAsync(fullPath, timeoutMs, ct);
                if (macResult.Succeeded)
                {
                    return macResult;
                }

                osWarning = macResult.Warning;
            }
        }

        var tessResult = await RunTesseractOcrAsync(fullPath, pathEnvOverride, timeoutMs, ct);
        if (tessResult.Succeeded)
        {
            return tessResult;
        }

        return new OcrExtractResult(
            Succeeded: false,
            Engine: null,
            Text: null,
            Warning: osWarning ?? tessResult.Warning ?? "No local OCR engine available.");
    }

    private static async Task<OcrExtractResult> RunWindowsWinRtOcrAsync(
        string fullImagePath,
        int timeoutMs,
        CancellationToken ct)
    {
        var psPath = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(psPath))
        {
            return new OcrExtractResult(false, "windows-ocr", null, "Windows PowerShell 5.1 not found for built-in Windows.Media.Ocr.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = psPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(WindowsWinRtOcrEncodedCommand);
        psi.Environment["KMCP_OCR_IMAGE"] = fullImagePath;

        var (exitCode, stdout, stderr) = await RunProcessAsync(psi, timeoutMs, ct);
        if (exitCode != 0)
        {
            var err = TruncateWarning(stderr);
            return new OcrExtractResult(false, "windows-ocr", null, $"Windows.Media.Ocr failed (exit={exitCode}): {err}");
        }

        var cleaned = NormalizeOcrText(stdout);
        return string.IsNullOrWhiteSpace(cleaned)
            ? new OcrExtractResult(false, "windows-ocr", null, "Windows.Media.Ocr detected no readable text in image.")
            : new OcrExtractResult(true, "windows-ocr", cleaned);
    }

    private static async Task<OcrExtractResult> RunMacOsVisionOcrAsync(
        string fullImagePath,
        int timeoutMs,
        CancellationToken ct)
    {
        const string osascriptPath = "/usr/bin/osascript";
        if (!File.Exists(osascriptPath))
        {
            return new OcrExtractResult(false, "macos-vision", null, "macOS osascript not found for Apple Vision OCR.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = osascriptPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-l");
        psi.ArgumentList.Add("JavaScript");
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(MacOsJxaVisionScript);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(fullImagePath);

        var (exitCode, stdout, stderr) = await RunProcessAsync(psi, timeoutMs, ct);
        if (exitCode != 0)
        {
            return new OcrExtractResult(false, "macos-vision", null, $"Apple Vision OCR failed (exit={exitCode}): {TruncateWarning(stderr)}");
        }

        var cleaned = NormalizeOcrText(stdout);
        return string.IsNullOrWhiteSpace(cleaned)
            ? new OcrExtractResult(false, "macos-vision", null, "Apple Vision OCR detected no readable text in image.")
            : new OcrExtractResult(true, "macos-vision", cleaned);
    }

    private static async Task<OcrExtractResult> RunTesseractOcrAsync(
        string fullImagePath,
        string? pathEnvOverride,
        int timeoutMs,
        CancellationToken ct)
    {
        var tessPath = HardwareProbe.FindTesseractExecutablePath(pathEnvOverride);
        if (string.IsNullOrWhiteSpace(tessPath))
        {
            return new OcrExtractResult(false, null, null, "No local OCR engine found (install tesseract-ocr on Linux, or use Windows/macOS built-in OCR).");
        }

        var langArg = await DetectTesseractLanguageArgAsync(tessPath, ct);

        var psi = new ProcessStartInfo
        {
            FileName = tessPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(fullImagePath);
        psi.ArgumentList.Add("stdout");
        if (!string.IsNullOrEmpty(langArg))
        {
            psi.ArgumentList.Add("-l");
            psi.ArgumentList.Add(langArg);
        }

        psi.ArgumentList.Add("--psm");
        psi.ArgumentList.Add("6");

        var (exitCode, stdout, stderr) = await RunProcessAsync(psi, timeoutMs, ct);
        if (exitCode != 0)
        {
            return new OcrExtractResult(false, "tesseract", null, $"tesseract OCR failed (exit={exitCode}): {TruncateWarning(stderr)}");
        }

        var cleaned = NormalizeOcrText(stdout);
        return string.IsNullOrWhiteSpace(cleaned)
            ? new OcrExtractResult(false, "tesseract", null, "tesseract detected no readable text in image.")
            : new OcrExtractResult(true, "tesseract", cleaned);
    }

    private static async Task<string?> DetectTesseractLanguageArgAsync(string tessPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = tessPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--list-langs");

        var (exitCode, stdout, _) = await RunProcessAsync(psi, timeoutMs: 3_000, ct);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var langs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length > 0 && !trimmed.Contains(' ', StringComparison.Ordinal))
            {
                langs.Add(trimmed);
            }
        }

        if (langs.Contains("kor") && langs.Contains("eng"))
        {
            return "kor+eng";
        }

        if (langs.Contains("eng"))
        {
            return "eng";
        }

        if (langs.Contains("kor"))
        {
            return "kor";
        }

        return null;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        ProcessStartInfo psi,
        int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                return (-1, string.Empty, "Failed to start OCR process.");
            }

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

            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, string.Empty, ex.Message);
        }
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
            // Ignore best-effort cleanup failure.
        }
    }

    private static string NormalizeOcrText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var sb = new StringBuilder(normalized.Length);
        var blankStreak = 0;

        foreach (var rawLine in normalized.AsSpan().EnumerateLines())
        {
            var trimmed = rawLine.Trim();
            if (trimmed.IsEmpty)
            {
                blankStreak++;
                if (blankStreak <= 1 && sb.Length > 0)
                {
                    sb.Append('\n');
                }

                continue;
            }

            blankStreak = 0;
            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }

            sb.Append(trimmed);
        }

        return sb.ToString().Trim();
    }

    private static string TruncateWarning(string? text)
    {
        var trimmed = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return trimmed.Length <= 200 ? trimmed : trimmed[..200] + "...";
    }
}
