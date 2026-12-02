using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace S8Cam;

public sealed record DiagnosticUploadResult(
    bool Ok,
    bool UploadedToCloud,
    string LocalPath,
    int SizeBytes,
    string DeviceModel,
    string Message
);

/// <summary>
/// Сбор и безопасная отправка обезличенного Camera2/CamX/CHI-профиля разработчику (на Google Drive
/// через Google Apps Script вебхук). Поддерживает как быстрый 1-клик дамп (Camera2 + dumpsys media.camera),
/// так и безопасный захват профиля штатной камеры в 4K60 / 60 FPS (только отфильтрованный CamX/CHI logcat,
/// без packages.txt, серийников, IP-адресов и чужих системных сообщений).
/// </summary>
public static class DiagnosticUploader {
    // Публичный URL веб-приложения Google Apps Script (сохраняет обезличенные дампы в Google Drive H3H-Cam-Diagnostics)
    public const string DefaultWebhookUrl = "https://script.google.com/macros/s/AKfycbyiXWDK6HZVrEtmeGojtgNwIOOHB5bXMjyrwe-WVYxitiXx2zp14KlLx_aUKpFZFwKh5g/exec";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static readonly string[] CameraLogPatterns = [
        "S8Cam", "createSession", "streams=", "sessionType", "GetMatchingUsecase",
        "Session_parameters", "session_parameters", "FindBestSensorMode", "SelectedMode",
        "PROFILE_PREVIEW_FPS", "Failed to match", "failed to configure", "configureStreams",
        "configure_streams", "operation_mode", "operationMode", "usecase", "Usecase",
        "CHI", "CamX", "QCamera", "mm-camera", "camera.provider", "CameraProvider",
        "Camera3", "CameraDevice", "sensor mode", "sensorMode", "aeFpsRange",
        "targetFpsRange", "frameDuration", "frame_rate", "SkipPattern", "AsusMode",
        "OPSubMode", "StreamConfiguration", "stream configuration", "IFE", "RDI"
    ];

    public static bool IsCloudConfigured(string? overrideUrl = null) {
        var url = ResolveEndpoint(overrideUrl);
        return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveEndpoint(string? overrideUrl = null) {
        if (!string.IsNullOrWhiteSpace(overrideUrl)) return overrideUrl.Trim();
        var env = Environment.GetEnvironmentVariable("H3HCAM_DIAG_WEBHOOK");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        return DefaultWebhookUrl.Trim();
    }

    public static string SanitizeLogLine(string line) {
        if (string.IsNullOrEmpty(line)) return "";
        var s = Regex.Replace(line, @"\b\d{1,3}(?:\.\d{1,3}){3}(?::\d+)?\b", "<ip>");
        s = Regex.Replace(s, @"[A-Za-z]:\\Users\\[^\\/\s]+", @"C:\Users\<user>", RegexOptions.IgnoreCase);
        return s;
    }

    public static bool MatchesCameraLogFilter(string line) {
        if (string.IsNullOrWhiteSpace(line)) return false;
        foreach (var p in CameraLogPatterns) {
            if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string[] FilterCameraLogLines(IEnumerable<string> rawLines, int maxLines = 1500) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var raw in rawLines) {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || !MatchesCameraLogFilter(trimmed)) continue;
            var clean = SanitizeLogLine(trimmed);
            if (seen.Add(clean)) {
                result.Add(clean);
                if (result.Count >= maxLines) break;
            }
        }
        return result.ToArray();
    }

    public static string ExtractSafeCameraServiceDump(string rawDump, int maxChars = 60_000) {
        if (string.IsNullOrWhiteSpace(rawDump)) return "";
        var sb = new StringBuilder();
        foreach (var raw in rawDump.Split('\n')) {
            var line = SanitizeLogLine(raw.TrimEnd('\r'));
            if (sb.Length + line.Length + 1 > maxChars) {
                sb.AppendLine("... [truncated for size limit]");
                break;
            }
            sb.AppendLine(line);
        }
        return sb.ToString().Trim();
    }

    public static async Task<DiagnosticUploadResult> CollectAndUploadAsync(
        Settings settings,
        string? configuredAdbPath,
        string recentLogText,
        string? endpointOverride = null,
        CancellationToken ct = default) {
        var (androidDump, cameraProps, dumpsysCamera, deviceModel) =
            await TryCollectAndroidDumpAsync(configuredAdbPath, ct);

        var recentLines = recentLogText
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => SanitizeLogLine(l.Trim()))
            .Where(l => l.Length > 0)
            .TakeLast(60)
            .ToArray();

        var envelope = new Dictionary<string, object?> {
            ["schemaVersion"] = 2,
            ["source"] = "windows-client",
            ["collectedAt"] = DateTimeOffset.Now.ToString("o"),
            ["windows"] = new Dictionary<string, object?> {
                ["receiverVersion"] = OtaUpdater.CurrentVersion(),
                ["os"] = Environment.OSVersion.VersionString,
                ["transport"] = settings.Transport,
                ["cameraApi"] = settings.EffectiveCameraApi,
                ["codec"] = settings.Codec,
                ["resolution"] = $"{settings.Width}x{settings.Height}",
                ["fps"] = settings.Fps,
                ["bitrateMbps"] = settings.BitrateMbps,
                ["virtualCamera"] = settings.VirtualCamera,
                ["spoutOutput"] = settings.SpoutOutput,
                ["recentLogTail"] = recentLines
            },
            ["cameraProps"] = cameraProps,
            ["androidDump"] = androidDump,
            ["dumpsysMediaCamera"] = string.IsNullOrEmpty(dumpsysCamera) ? null : dumpsysCamera
        };

        return await SaveAndMaybeUploadAsync(envelope, deviceModel, "camera-dump", endpointOverride, ct);
    }

    /// <summary>
    /// Безопасный аналог CameraLog.bat: очищает logcat, слушает ТОЛЬКО отфильтрованные строки CamX/CHI
    /// во время короткой записи в штатной камере (например 4K 60 FPS), снимает dumpsys media.camera
    /// и camera_dump, не сохраняя packages.txt, серийники и чужой сырой logcat_full.txt.
    /// </summary>
    public static async Task<DiagnosticUploadResult> CaptureStockCameraSessionAndUploadAsync(
        Settings settings,
        string? configuredAdbPath,
        Func<Task> waitForUserRecordingAsync,
        string? endpointOverride = null,
        CancellationToken ct = default) {
        var adbPath = ToolPaths.Find("adb.exe", configuredAdbPath ?? "");
        var serial = await FindFirstAuthorizedSerialAsync(adbPath, ct)
            ?? throw new InvalidOperationException("No authorized Android phone connected via USB ADB.");

        // 1. Очищаем буфер logcat перед запуском штатной камеры
        await RunProcessTextAsync(adbPath, ["-s", serial, "logcat", "-b", "all", "-c"], ct);

        // 2. Запускаем чтение logcat в отдельный дочерний процесс и на лету фильтруем только CamX/CHI/Camera строки
        var captured = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var captureLock = new object();

        var psi = new ProcessStartInfo(adbPath) {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("logcat");
        psi.ArgumentList.Add("-b");
        psi.ArgumentList.Add("all");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("threadtime");

        using var logcatProc = Process.Start(psi) ?? throw new IOException("Failed to start adb logcat.");
        using var logcatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var readTask = Task.Run(async () => {
            try {
                while (!logcatCts.IsCancellationRequested) {
                    var line = await logcatProc.StandardOutput.ReadLineAsync(logcatCts.Token);
                    if (line == null) break;
                    if (!MatchesCameraLogFilter(line)) continue;
                    var clean = SanitizeLogLine(line.Trim());
                    lock (captureLock) {
                        if (captured.Count < 1500 && seen.Add(clean)) {
                            captured.Add(clean);
                        }
                    }
                }
            } catch { }
        }, CancellationToken.None);

        try {
            // Ждём, пока пользователь запишет 5–10 сек видео в штатной камере и нажмёт «Готово»
            await waitForUserRecordingAsync();
        } finally {
            logcatCts.Cancel();
            try { if (!logcatProc.HasExited) logcatProc.Kill(entireProcessTree: true); } catch { }
            try { await readTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }

        // 3. Сразу после записи забираем dumpsys media.camera (там след только что закрытой сессии 4K60),
        //    безопасный getprop и camera_dump
        var (androidDump, cameraProps, dumpsysCamera, deviceModel) =
            await TryCollectAndroidDumpAsync(adbPath, ct, serial);

        string[] filteredLines;
        lock (captureLock) { filteredLines = captured.ToArray(); }

        var envelope = new Dictionary<string, object?> {
            ["schemaVersion"] = 2,
            ["source"] = "stock-cam-4k60",
            ["collectedAt"] = DateTimeOffset.Now.ToString("o"),
            ["windows"] = new Dictionary<string, object?> {
                ["receiverVersion"] = OtaUpdater.CurrentVersion(),
                ["os"] = Environment.OSVersion.VersionString
            },
            ["cameraProps"] = cameraProps,
            ["androidDump"] = androidDump,
            ["dumpsysMediaCamera"] = string.IsNullOrEmpty(dumpsysCamera) ? null : dumpsysCamera,
            ["stockCameraFilteredLog"] = filteredLines
        };

        return await SaveAndMaybeUploadAsync(envelope, deviceModel, "stock-cam-profile", endpointOverride, ct);
    }

    private static async Task<DiagnosticUploadResult> SaveAndMaybeUploadAsync(
        Dictionary<string, object?> envelope,
        string deviceModel,
        string filePrefix,
        string? endpointOverride,
        CancellationToken ct) {
        var prettyJson = JsonSerializer.Serialize(envelope, new JsonSerializerOptions { WriteIndented = true });
        var compactJson = JsonSerializer.Serialize(envelope, new JsonSerializerOptions { WriteIndented = false });
        var localBytes = Encoding.UTF8.GetBytes(prettyJson);
        var uploadBytes = Encoding.UTF8.GetBytes(compactJson);

        var diagDir = Path.Combine(Settings.DataDir, "diagnostics");
        Directory.CreateDirectory(diagDir);
        var safeModel = Regex.Replace(deviceModel, @"[^A-Za-z0-9._-]", "_").Trim('_');
        if (string.IsNullOrEmpty(safeModel)) safeModel = "pc-only";
        var filePath = Path.Combine(diagDir, $"{filePrefix}-{safeModel}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        await File.WriteAllBytesAsync(filePath, localBytes, ct);

        var endpoint = ResolveEndpoint(endpointOverride);
        if (!IsCloudConfigured(endpoint)) {
            return new DiagnosticUploadResult(
                Ok: true,
                UploadedToCloud: false,
                LocalPath: filePath,
                SizeBytes: localBytes.Length,
                DeviceModel: deviceModel,
                Message: $"Saved locally ({Math.Max(1, localBytes.Length / 1024)} KB)"
            );
        }

        // Google Apps Script корректно принимает text/plain и отвечает 302 -> GET на echo JSON.
        using var content = new ByteArrayContent(uploadBytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
        using var resp = await Http.PostAsync(endpoint, content, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Upload server returned HTTP {(int)resp.StatusCode}");

        var ok = true;
        if (!string.IsNullOrWhiteSpace(respBody)) {
            try {
                using var doc = JsonDocument.Parse(respBody);
                if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False) {
                    ok = false;
                }
            } catch { }
        }
        if (!ok) throw new IOException("Upload server rejected payload: " + respBody[..Math.Min(respBody.Length, 160)]);

        return new DiagnosticUploadResult(
            Ok: true,
            UploadedToCloud: true,
            LocalPath: filePath,
            SizeBytes: uploadBytes.Length,
            DeviceModel: deviceModel,
            Message: $"Uploaded ({Math.Max(1, uploadBytes.Length / 1024)} KB)"
        );
    }

    private static async Task<string?> FindFirstAuthorizedSerialAsync(string adbPath, CancellationToken ct) {
        var devicesOut = await RunProcessTextAsync(adbPath, ["devices"], ct);
        foreach (var raw in devicesOut.Split('\n')) {
            var m = Regex.Match(raw.Trim(), @"^(\S+)\s+device$");
            if (m.Success) return m.Groups[1].Value;
        }
        return null;
    }

    private static async Task<(JsonElement? Dump, Dictionary<string, string> CameraProps, string DumpsysCamera, string Model)>
        TryCollectAndroidDumpAsync(string? configuredAdbPath, CancellationToken ct, string? fixedSerial = null) {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string adbPath;
        try { adbPath = ToolPaths.Find("adb.exe", configuredAdbPath ?? ""); }
        catch { return (null, props, "", "pc-only"); }

        var serial = fixedSerial ?? await FindFirstAuthorizedSerialAsync(adbPath, ct);
        if (serial == null) return (null, props, "", "pc-only");

        var rawProps = await RunProcessTextAsync(adbPath, ["-s", serial, "shell", "getprop"], ct);
        var allowRx = new Regex(
            @"^(ro\.product\.(manufacturer|brand|model|device)$|ro\.board\.platform$|ro\.hardware$|ro\.soc\.|ro\.build\.version\.(release|sdk)$|ro\.mediatek\.platform$|ro\.vendor\.qti\.soc|.*(camera|camx|[\._]chi([\._]|$)))",
            RegexOptions.IgnoreCase);
        var denyRx = new Regex(
            @"(serial|imei|meid|macaddr|wifi|wlan|bluetooth|token|secret|password|account|email|persist\.sys\.timezone)",
            RegexOptions.IgnoreCase);
        foreach (var raw in rawProps.Split('\n')) {
            var m = Regex.Match(raw.Trim(), @"^\[([^\]]+)\]:\s*\[(.*)\]$");
            if (!m.Success) continue;
            var k = m.Groups[1].Value.Trim();
            var v = m.Groups[2].Value.Trim();
            if (allowRx.IsMatch(k) && !denyRx.IsMatch(k)) props[k] = v;
        }
        var model = props.TryGetValue("ro.product.model", out var mod) && !string.IsNullOrWhiteSpace(mod) ? mod : "android";

        var rawDumpsys = await RunProcessTextAsync(adbPath, ["-s", serial, "shell", "dumpsys", "media.camera"], ct);
        var safeDumpsys = ExtractSafeCameraServiceDump(rawDumpsys);

        var callOut = await RunProcessTextAsync(adbPath,
            ["-s", serial, "shell", "content", "call", "--uri", "content://com.h3h.s8cam.capabilities", "--method", "camera_dump"], ct);
        var dataMatch = Regex.Match(callOut, @"data=([A-Za-z0-9+/=]+)");
        if (dataMatch.Success) {
            try {
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(dataMatch.Groups[1].Value));
                using var doc = JsonDocument.Parse(json);
                return (doc.RootElement.Clone(), props, safeDumpsys, model);
            } catch { }
        }
        return (null, props, safeDumpsys, model);
    }

    private static async Task<string> RunProcessTextAsync(string exe, string[] args, CancellationToken ct) {
        var psi = new ProcessStartInfo(exe) {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p == null) return "";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
        var stdoutTask = p.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = p.StandardError.ReadToEndAsync(timeoutCts.Token);
        try {
            await p.WaitForExitAsync(timeoutCts.Token);
            return await stdoutTask + "\n" + await stderrTask;
        } catch {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            return "";
        }
    }
}
