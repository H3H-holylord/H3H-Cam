using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace S8Cam;

public sealed record OtaReleaseInfo(
    string Tag,
    string Version,
    string Title,
    string Notes,
    string HtmlUrl,
    string? PortableName,
    string? PortableUrl,
    long PortableSize,
    string? ApkName,
    string? ApkUrl,
    long ApkSize,
    string? Sha256SumsUrl
);

/// <summary>
/// OTA-обновления Windows-клиента и Android APK через GitHub Releases с обязательной проверкой SHA256.
/// Разрешает скачивание только с официальных доменов GitHub репозитория H3H-holylord/H3H-Cam.
/// </summary>
public static class OtaUpdater {
    public const string ReleasesLatestApi = "https://api.github.com/repos/H3H-holylord/H3H-Cam/releases/latest";
    private const string TrustedRepoPrefix = "https://github.com/H3H-holylord/H3H-Cam/";
    private const string TrustedObjectsPrefix = "https://objects.githubusercontent.com/";
    private const string TrustedReleaseAssetsPrefix = "https://release-assets.githubusercontent.com/";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient() {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("H3HCam-Windows-OTA");
        return client;
    }

    public static string CurrentVersion() {
        try {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe)) {
                var fv = FileVersionInfo.GetVersionInfo(exe).FileVersion;
                if (!string.IsNullOrWhiteSpace(fv) && ParseVersion(fv) is { } v)
                    return $"{v.Major}.{v.Minor}.{v.Patch}";
            }
        } catch { }
        var av = Assembly.GetExecutingAssembly().GetName().Version;
        return av != null ? $"{av.Major}.{av.Minor}.{av.Build}" : "5.0.5";
    }

    public static (int Major, int Minor, int Patch)? ParseVersion(string raw) {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = raw.Trim().TrimStart('v', 'V');
        var m = Regex.Match(cleaned, @"^(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups[1].Value, out var major)) return null;
        if (!int.TryParse(m.Groups[2].Value, out var minor)) return null;
        var patch = m.Groups[3].Success && int.TryParse(m.Groups[3].Value, out var p) ? p : 0;
        return (major, minor, patch);
    }

    public static bool IsNewerVersion(string current, string candidate) {
        var cur = ParseVersion(current);
        var next = ParseVersion(candidate);
        if (cur == null || next == null) return false;
        if (next.Value.Major != cur.Value.Major) return next.Value.Major > cur.Value.Major;
        if (next.Value.Minor != cur.Value.Minor) return next.Value.Minor > cur.Value.Minor;
        return next.Value.Patch > cur.Value.Patch;
    }

    public static bool IsTrustedDownloadUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && (
            url.StartsWith(TrustedRepoPrefix, StringComparison.Ordinal) ||
            url.StartsWith(TrustedObjectsPrefix, StringComparison.Ordinal) ||
            url.StartsWith(TrustedReleaseAssetsPrefix, StringComparison.Ordinal)
        );

    public static string? ParseSha256Sums(string content, string fileName) {
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(fileName)) return null;
        var target = fileName.Trim();
        foreach (var rawLine in content.Split('\n')) {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var m = Regex.Match(line, @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
            if (!m.Success) continue;
            var hash = m.Groups[1].Value.ToLowerInvariant();
            var name = Path.GetFileName(m.Groups[2].Value.Trim().Replace('\\', '/'));
            if (name.Equals(target, StringComparison.OrdinalIgnoreCase)) return hash;
        }
        return null;
    }

    public static OtaReleaseInfo? ParseReleaseJson(string rawJson) {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)
            return null;
        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString()?.Trim() ?? "" : "";
        if (tag.Length == 0) return null;
        var version = tag.TrimStart('v', 'V');
        var title = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString()?.Trim() ?? tag : tag;
        if (string.IsNullOrWhiteSpace(title)) title = tag;
        var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl)
            ? urlEl.GetString() ?? "https://github.com/H3H-holylord/H3H-Cam/releases"
            : "https://github.com/H3H-holylord/H3H-Cam/releases";

        string? portableName = null, portableUrl = null, apkName = null, apkUrl = null, sumsUrl = null;
        long portableSize = 0, apkSize = 0;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array) {
            foreach (var asset in assets.EnumerateArray()) {
                var name = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                var dl = asset.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? "" : "";
                var size = asset.TryGetProperty("size", out var asz) && asz.TryGetInt64(out var sz) ? sz : 0;
                if (!IsTrustedDownloadUrl(dl)) continue;
                if (name.EndsWith("-Portable.zip", StringComparison.OrdinalIgnoreCase)) {
                    portableName = name; portableUrl = dl; portableSize = size;
                } else if (name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) {
                    apkName = name; apkUrl = dl; apkSize = size;
                } else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) {
                    sumsUrl = dl;
                }
            }
        }

        if (portableUrl == null && apkUrl == null) return null;
        return new OtaReleaseInfo(tag, version, title, notes, htmlUrl,
            portableName, portableUrl, portableSize, apkName, apkUrl, apkSize, sumsUrl);
    }

    public static async Task<OtaReleaseInfo?> CheckLatestAsync(CancellationToken ct = default) {
        using var resp = await SendTrustedGetAsync(ReleasesLatestApi, accept: "application/vnd.github+json", ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        return ParseReleaseJson(json);
    }

    public static async Task<string> DownloadAndVerifyAssetAsync(
        string assetName,
        string assetUrl,
        long expectedSize,
        string? sha256SumsUrl,
        string destDir,
        IProgress<int>? progress,
        CancellationToken ct) {
        if (!IsTrustedDownloadUrl(assetUrl))
            throw new InvalidOperationException("Untrusted release download URL.");
        if (string.IsNullOrWhiteSpace(sha256SumsUrl) || !IsTrustedDownloadUrl(sha256SumsUrl))
            throw new InvalidDataException("SHA256SUMS.txt is missing in the release; update aborted for security.");

        using var sumsResp = await SendTrustedGetAsync(sha256SumsUrl, accept: null, ct);
        var sumsText = await sumsResp.Content.ReadAsStringAsync(ct);
        var expectedSha = ParseSha256Sums(sumsText, assetName)
            ?? throw new InvalidDataException($"SHA256 checksum for {assetName} was not found in SHA256SUMS.txt.");

        Directory.CreateDirectory(destDir);
        var destPath = Path.Combine(destDir, Path.GetFileName(assetName));
        var tempPath = destPath + ".part";
        if (File.Exists(tempPath)) File.Delete(tempPath);

        using (var resp = await SendTrustedGetAsync(assetUrl, accept: null, ct, HttpCompletionOption.ResponseHeadersRead)) {
            var total = resp.Content.Headers.ContentLength ?? expectedSize;
            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true)) {
                var buffer = new byte[65536];
                long downloaded = 0;
                int lastPct = -1;
                while (true) {
                    var read = await netStream.ReadAsync(buffer, ct);
                    if (read <= 0) break;
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.AppendData(buffer, 0, read);
                    downloaded += read;
                    if (total > 0) {
                        var pct = (int)Math.Clamp(downloaded * 100L / total, 0, 100);
                        if (pct != lastPct) {
                            lastPct = pct;
                            progress?.Report(pct);
                        }
                    }
                }
            }
            var actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!actualSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase)) {
                try { File.Delete(tempPath); } catch { }
                throw new InvalidDataException($"SHA256 mismatch for {assetName}: file is corrupted or modified.");
            }
        }

        if (File.Exists(destPath)) File.Delete(destPath);
        File.Move(tempPath, destPath);
        progress?.Report(100);
        return destPath;
    }

    public static void LaunchWindowsSelfUpdate(string verifiedZipPath, string targetAppDir) {
        var stageRoot = Path.Combine(Path.GetTempPath(), "H3HCam-OTA-" + Guid.NewGuid().ToString("N")[..8]);
        var extractDir = Path.Combine(stageRoot, "extracted");
        Directory.CreateDirectory(extractDir);
        ExtractZipSafely(verifiedZipPath, extractDir);

        var targetFull = Path.GetFullPath(targetAppDir).TrimEnd('\\');
        var exePath = Path.Combine(targetFull, "H3HCam Receiver.exe");
        var currentPid = Environment.ProcessId;
        var scriptPath = Path.Combine(stageRoot, "apply-update.cmd");

        // Безопасное обновление: ждём выхода текущего процесса, синхронизируем файлы Portable,
        // удаляем старые H3H-Cam-*.apk, запускаем обновлённый EXE и чистим временную папку.
        var script = $@"@echo off
chcp 65001 >nul
set ""PID={currentPid}""
set ""SRC={extractDir}""
set ""DST={targetFull}""
for /L %%i in (1,1,30) do (
    tasklist /FI ""PID eq %PID%"" 2>nul | find ""%PID%"" >nul
    if errorlevel 1 goto copyfiles
    ping -n 2 127.0.0.1 >nul
)
:copyfiles
del /Q ""%DST%\H3H-Cam-*.apk"" 2>nul
robocopy ""%SRC%"" ""%DST%"" /E /IS /IT /R:5 /W:1 /NFL /NDL /NJH /NJS /NC /NS >nul
if exist ""{exePath}"" start """" ""{exePath}""
rd /S /Q ""{stageRoot}"" 2>nul
";
        File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"") {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        });
    }

    private static void ExtractZipSafely(string zipPath, string destinationDir) {
        var fullDest = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries) {
            var destPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!destPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Blocked unsafe ZIP path traversal: " + entry.FullName);
            if (string.IsNullOrEmpty(entry.Name)) {
                Directory.CreateDirectory(destPath);
            } else {
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
            }
        }
    }

    private static async Task<HttpResponseMessage> SendTrustedGetAsync(
        string initialUrl,
        string? accept,
        CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead) {
        var current = initialUrl;
        for (var hop = 0; hop < 5; hop++) {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            if (!string.IsNullOrWhiteSpace(accept)) req.Headers.Accept.ParseAdd(accept);
            var resp = await Http.SendAsync(req, completion, ct);
            var code = (int)resp.StatusCode;
            if (code is >= 301 and <= 303 or 307 or 308) {
                var loc = resp.Headers.Location?.ToString();
                resp.Dispose();
                if (string.IsNullOrWhiteSpace(loc))
                    throw new HttpRequestException($"Empty redirect Location (HTTP {code}).");
                if (!IsTrustedDownloadUrl(loc) && !loc.StartsWith("https://api.github.com/", StringComparison.Ordinal))
                    throw new InvalidOperationException("Blocked redirect to untrusted host: " + loc);
                current = loc;
                continue;
            }
            if (!resp.IsSuccessStatusCode) {
                var status = (int)resp.StatusCode;
                resp.Dispose();
                throw new HttpRequestException($"GitHub HTTP {status}");
            }
            return resp;
        }
        throw new HttpRequestException("Too many redirects while contacting GitHub Releases.");
    }
}
