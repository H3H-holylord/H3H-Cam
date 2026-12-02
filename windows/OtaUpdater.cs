using System.Diagnostics;
using System.Globalization;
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
    string? Sha256SumsUrl,
    string? ManifestUrl = null
);

public sealed record OtaVerifyFile(string Path, string Sha256);

public sealed record OtaModuleInfo(
    string Id,
    string NameRu,
    string NameEn,
    bool Required,
    bool DefaultSelected,
    bool IsRawFile,
    string TargetPath,
    string CleanupPattern,
    string Version,
    string FileName,
    string Url,
    long Size,
    string Sha256,
    IReadOnlyList<OtaVerifyFile> VerifyFiles
);

public sealed record OtaManifest(
    int SchemaVersion,
    string Version,
    string Tag,
    string DepsTag,
    IReadOnlyList<OtaModuleInfo> Modules
);

public sealed record OtaUpdatePlan(
    OtaManifest Manifest,
    IReadOnlyList<OtaModuleInfo> ModulesToDownload,
    IReadOnlyList<OtaModuleInfo> UpToDateModules,
    long DownloadBytes,
    long TotalBytes
);

/// <summary>
/// OTA-обновления Windows-клиента и Android APK через GitHub Releases с обязательной проверкой SHA256.
/// Поддерживает умные дифференциальные обновления по update-manifest.json (загружаются только изменившиеся модули)
/// и сохраняет фоллбэк на полный Portable.zip для обратной совместимости.
/// </summary>
public static class OtaUpdater {
    public const string ReleasesLatestApi = "https://api.github.com/repos/H3H-holylord/H3H-Cam/releases/latest";
    public const string InstalledStateFileName = ".h3h-installed.json";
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

    public static string FormatBytes(long bytes) {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024L * 1024L) return string.Format(CultureInfo.InvariantCulture, "{0:F1} KB", bytes / 1024.0);
        return string.Format(CultureInfo.InvariantCulture, "{0:F1} MB", bytes / (1024.0 * 1024.0));
    }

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

        string? portableName = null, portableUrl = null, apkName = null, apkUrl = null, sumsUrl = null, manifestUrl = null;
        long portableSize = 0, apkSize = 0;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array) {
            foreach (var asset in assets.EnumerateArray()) {
                var name = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                var dl = asset.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? "" : "";
                var size = asset.TryGetProperty("size", out var asz) && asz.TryGetInt64(out var sz) ? sz : 0;
                if (!IsTrustedDownloadUrl(dl)) continue;
                if (name.Equals("update-manifest.json", StringComparison.OrdinalIgnoreCase)) {
                    manifestUrl = dl;
                } else if (name.EndsWith("-Portable.zip", StringComparison.OrdinalIgnoreCase)) {
                    portableName = name; portableUrl = dl; portableSize = size;
                } else if (name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) {
                    apkName = name; apkUrl = dl; apkSize = size;
                } else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) {
                    sumsUrl = dl;
                }
            }
        }

        if (portableUrl == null && apkUrl == null && manifestUrl == null) return null;
        return new OtaReleaseInfo(tag, version, title, notes, htmlUrl,
            portableName, portableUrl, portableSize, apkName, apkUrl, apkSize, sumsUrl, manifestUrl);
    }

    public static OtaManifest? ParseManifestJson(string rawJson) {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        var schema = root.TryGetProperty("schemaVersion", out var scEl) && scEl.TryGetInt32(out var sc) ? sc : 0;
        var version = root.TryGetProperty("version", out var vEl) ? vEl.GetString()?.Trim() ?? "" : "";
        var tag = root.TryGetProperty("tag", out var tEl) ? tEl.GetString()?.Trim() ?? "" : "";
        var depsTag = root.TryGetProperty("depsTag", out var dtEl) ? dtEl.GetString()?.Trim() ?? "" : "";
        if (schema != 1 || version.Length == 0) return null;

        var modules = new List<OtaModuleInfo>();
        if (root.TryGetProperty("modules", out var modsEl) && modsEl.ValueKind == JsonValueKind.Array) {
            foreach (var m in modsEl.EnumerateArray()) {
                var id = GetStr(m, "id");
                var fileName = GetStr(m, "fileName");
                var url = GetStr(m, "url");
                var sha256 = GetStr(m, "sha256").ToLowerInvariant();
                if (id.Length == 0 || fileName.Length == 0 || sha256.Length != 64 || !IsTrustedDownloadUrl(url))
                    continue;

                var verifyFiles = new List<OtaVerifyFile>();
                if (m.TryGetProperty("verifyFiles", out var vfEl) && vfEl.ValueKind == JsonValueKind.Array) {
                    foreach (var vf in vfEl.EnumerateArray()) {
                        var p = GetStr(vf, "path");
                        var h = GetStr(vf, "sha256").ToLowerInvariant();
                        if (p.Length > 0 && h.Length == 64) verifyFiles.Add(new OtaVerifyFile(p, h));
                    }
                }

                modules.Add(new OtaModuleInfo(
                    Id: id,
                    NameRu: GetStr(m, "nameRu"),
                    NameEn: GetStr(m, "nameEn"),
                    Required: GetBool(m, "required"),
                    DefaultSelected: GetBool(m, "defaultSelected"),
                    IsRawFile: GetBool(m, "isRawFile"),
                    TargetPath: GetStr(m, "targetPath"),
                    CleanupPattern: GetStr(m, "cleanupPattern"),
                    Version: GetStr(m, "version"),
                    FileName: fileName,
                    Url: url,
                    Size: GetLong(m, "size"),
                    Sha256: sha256,
                    VerifyFiles: verifyFiles
                ));
            }
        }

        return modules.Count > 0 ? new OtaManifest(schema, version, tag, depsTag, modules) : null;
    }

    public static async Task<OtaManifest?> FetchManifestAsync(string manifestUrl, CancellationToken ct = default) {
        if (!IsTrustedDownloadUrl(manifestUrl))
            throw new InvalidOperationException("Untrusted update-manifest.json URL.");
        using var resp = await SendTrustedGetAsync(manifestUrl, accept: null, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        return ParseManifestJson(json);
    }

    /// <summary>
    /// Вычисляет минимальную дельту модулей для обновления целевой папки Windows-клиента.
    /// Проверяет реальный SHA256 каждого контрольного файла на диске + .h3h-installed.json.
    /// </summary>
    public static OtaUpdatePlan PlanModularUpdate(
        OtaManifest manifest,
        string targetDir,
        bool includeApk = false,
        ISet<string>? optionalIncludeIds = null) {
        var installedArchives = ReadInstalledArchiveHashes(targetDir);
        var toDownload = new List<OtaModuleInfo>();
        var upToDate = new List<OtaModuleInfo>();

        foreach (var mod in manifest.Modules) {
            if (mod.Id.Equals("apk", StringComparison.OrdinalIgnoreCase) && !includeApk) continue;

            // Для необязательных модулей (например ai, ffplay) проверяем, установлены ли они уже локально
            if (!mod.Required) {
                var explicitlyRequested = optionalIncludeIds != null && optionalIncludeIds.Contains(mod.Id);
                var presentLocally = installedArchives.ContainsKey(mod.Id) || HasAnyVerifyFileOnDisk(mod, targetDir);
                if (!explicitlyRequested && !presentLocally) continue;
            }

            if (IsModuleUpToDate(mod, targetDir, installedArchives)) {
                upToDate.Add(mod);
            } else {
                toDownload.Add(mod);
            }
        }

        var dlBytes = toDownload.Sum(m => Math.Max(0L, m.Size));
        var totalBytes = dlBytes + upToDate.Sum(m => Math.Max(0L, m.Size));
        return new OtaUpdatePlan(manifest, toDownload, upToDate, dlBytes, totalBytes);
    }

    private static bool HasAnyVerifyFileOnDisk(OtaModuleInfo mod, string targetDir) {
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir)) return false;
        foreach (var vf in mod.VerifyFiles) {
            var full = ResolveSafeChildPath(targetDir, vf.Path);
            if (File.Exists(full)) return true;
        }
        return false;
    }

    private static bool IsModuleUpToDate(
        OtaModuleInfo mod,
        string targetDir,
        Dictionary<string, string> installedArchives) {
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir)) return false;
        if (mod.VerifyFiles.Count == 0) {
            return installedArchives.TryGetValue(mod.Id, out var recorded) &&
                   recorded.Equals(mod.Sha256, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var vf in mod.VerifyFiles) {
            var full = ResolveSafeChildPath(targetDir, vf.Path);
            if (!File.Exists(full)) return false;
            var actual = ComputeFileSha256(full);
            if (!actual.Equals(vf.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        }

        if (installedArchives.TryGetValue(mod.Id, out var recHash) &&
            !string.IsNullOrWhiteSpace(recHash) &&
            !recHash.Equals(mod.Sha256, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        return true;
    }

    private static Dictionary<string, string> ReadInstalledArchiveHashes(string targetDir) {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try {
            var statePath = Path.Combine(targetDir, InstalledStateFileName);
            if (!File.Exists(statePath)) return result;
            using var doc = JsonDocument.Parse(File.ReadAllText(statePath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("modules", out var modsEl) && modsEl.ValueKind == JsonValueKind.Object) {
                foreach (var prop in modsEl.EnumerateObject()) {
                    var sha = GetStr(prop.Value, "archiveSha256").ToLowerInvariant();
                    if (sha.Length == 64) result[prop.Name] = sha;
                }
            }
        } catch { }
        return result;
    }

    public static string ComputeFileSha256(string path) {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    public static async Task<OtaReleaseInfo?> CheckLatestAsync(CancellationToken ct = default) {
        using var resp = await SendTrustedGetAsync(ReleasesLatestApi, accept: "application/vnd.github+json", ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        return ParseReleaseJson(json);
    }

    public static async Task<string> DownloadVerifiedModuleAsync(
        OtaModuleInfo module,
        string destDir,
        IProgress<long>? bytesProgress,
        CancellationToken ct) {
        if (!IsTrustedDownloadUrl(module.Url))
            throw new InvalidOperationException("Untrusted module download URL.");
        if (module.Sha256.Length != 64)
            throw new InvalidDataException($"Missing SHA256 checksum for module {module.Id}.");

        Directory.CreateDirectory(destDir);
        var destPath = Path.Combine(destDir, Path.GetFileName(module.FileName));
        var tempPath = destPath + ".part";
        if (File.Exists(tempPath)) File.Delete(tempPath);

        using (var resp = await SendTrustedGetAsync(module.Url, accept: null, ct, HttpCompletionOption.ResponseHeadersRead)) {
            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true)) {
                var buffer = new byte[65536];
                long downloaded = 0;
                long lastReported = 0;
                while (true) {
                    var read = await netStream.ReadAsync(buffer, ct);
                    if (read <= 0) break;
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.AppendData(buffer, 0, read);
                    downloaded += read;
                    if (downloaded - lastReported >= 131072 || downloaded == module.Size) {
                        lastReported = downloaded;
                        bytesProgress?.Report(downloaded);
                    }
                }
                bytesProgress?.Report(downloaded);
            }
            var actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!actualSha.Equals(module.Sha256, StringComparison.OrdinalIgnoreCase)) {
                try { File.Delete(tempPath); } catch { }
                throw new InvalidDataException($"SHA256 mismatch for {module.FileName}: file is corrupted or modified.");
            }
        }

        if (File.Exists(destPath)) File.Delete(destPath);
        File.Move(tempPath, destPath);
        return destPath;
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

    public static void LaunchModularSelfUpdate(
        OtaUpdatePlan plan,
        IReadOnlyList<(OtaModuleInfo Module, string LocalFilePath)> verifiedModules,
        string targetAppDir) {
        var stageRoot = Path.Combine(Path.GetTempPath(), "H3HCam-OTA-" + Guid.NewGuid().ToString("N")[..8]);
        var extractDir = Path.Combine(stageRoot, "extracted");
        Directory.CreateDirectory(extractDir);

        var cleanupPatterns = new List<string>();
        foreach (var (mod, localPath) in verifiedModules) {
            if (!string.IsNullOrWhiteSpace(mod.CleanupPattern)) {
                var pat = Path.GetFileName(mod.CleanupPattern);
                if (!string.IsNullOrWhiteSpace(pat)) cleanupPatterns.Add(pat);
            }
            if (mod.IsRawFile) {
                var rel = string.IsNullOrWhiteSpace(mod.TargetPath) ? mod.FileName : mod.TargetPath;
                var dst = ResolveSafeChildPath(extractDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(localPath, dst, overwrite: true);
            } else {
                ExtractZipSafely(localPath, extractDir);
            }
        }

        // Сохраняем актуальное состояние модулей в .h3h-installed.json внутри staging-папки
        var mergedModules = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ReadInstalledArchiveHashes(targetAppDir)) {
            mergedModules[kv.Key] = new { version = "", archiveSha256 = kv.Value };
        }
        foreach (var m in plan.UpToDateModules) {
            mergedModules[m.Id] = new { version = m.Version, archiveSha256 = m.Sha256 };
        }
        foreach (var (m, _) in verifiedModules) {
            mergedModules[m.Id] = new { version = m.Version, archiveSha256 = m.Sha256 };
        }
        var stateJson = JsonSerializer.Serialize(new {
            version = plan.Manifest.Version,
            updatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            modules = mergedModules
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(extractDir, InstalledStateFileName), stateJson, new UTF8Encoding(false));

        LaunchCopyAndRestartScript(stageRoot, extractDir, targetAppDir, cleanupPatterns);
    }

    public static void LaunchWindowsSelfUpdate(string verifiedZipPath, string targetAppDir) {
        var stageRoot = Path.Combine(Path.GetTempPath(), "H3HCam-OTA-" + Guid.NewGuid().ToString("N")[..8]);
        var extractDir = Path.Combine(stageRoot, "extracted");
        Directory.CreateDirectory(extractDir);
        ExtractZipSafely(verifiedZipPath, extractDir);
        LaunchCopyAndRestartScript(stageRoot, extractDir, targetAppDir, ["H3H-Cam-*.apk"]);
    }

    private static void LaunchCopyAndRestartScript(
        string stageRoot,
        string extractDir,
        string targetAppDir,
        IReadOnlyList<string> cleanupPatterns) {
        var targetFull = Path.GetFullPath(targetAppDir).TrimEnd('\\');
        var exePath = Path.Combine(targetFull, "H3HCam Receiver.exe");
        var currentPid = Environment.ProcessId;
        var scriptPath = Path.Combine(stageRoot, "apply-update.cmd");

        var cleanupLines = new StringBuilder();
        foreach (var pat in cleanupPatterns.Distinct(StringComparer.OrdinalIgnoreCase)) {
            cleanupLines.AppendLine($"del /Q \"%DST%\\{pat}\" 2>nul");
        }

        // Безопасное обновление: ждём выхода текущего процесса, копируем только изменённые файлы
        // (не затрагивая нетронутые tools/ и models/), запускаем обновлённый EXE и чистим temp.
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
{cleanupLines}robocopy ""%SRC%"" ""%DST%"" /E /IS /IT /R:5 /W:1 /NFL /NDL /NJH /NJS /NC /NS >nul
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

    private static string ResolveSafeChildPath(string rootDir, string relativePath) {
        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Blocked unsafe path outside install directory: " + relativePath);
        return combined;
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
        for (var hop = 0; hop < 6; hop++) {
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

    private static string GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() ?? "" : "";

    private static bool GetBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;

    private static long GetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt64(out var n) ? n : 0L;
}
