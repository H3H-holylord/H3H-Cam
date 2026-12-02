using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace H3HCam.Setup {
    public sealed class VerifyFileEntry {
        public string Path { get; set; } = "";
        public string Sha256 { get; set; } = "";
    }

    public sealed class ModuleInfo {
        public string Id { get; set; } = "";
        public string NameRu { get; set; } = "";
        public string NameEn { get; set; } = "";
        public string DescRu { get; set; } = "";
        public string DescEn { get; set; } = "";
        public bool Required { get; set; }
        public bool DefaultSelected { get; set; }
        public bool IsRawFile { get; set; }
        public string TargetPath { get; set; } = "";
        public string CleanupPattern { get; set; } = "";
        public string Version { get; set; } = "";
        public string FileName { get; set; } = "";
        public string Url { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
        public List<VerifyFileEntry> VerifyFiles { get; set; } = new List<VerifyFileEntry>();
    }

    public sealed class UpdateManifest {
        public int SchemaVersion { get; set; }
        public string Version { get; set; } = "";
        public string Tag { get; set; } = "";
        public string DepsTag { get; set; } = "";
        public List<ModuleInfo> Modules { get; set; } = new List<ModuleInfo>();
        public string LocalSourceDir { get; set; } = "";
    }

    public enum ModuleLocalState {
        Missing,
        OutdatedOrDamaged,
        UpToDate
    }

    public sealed class ModulePlanItem {
        public ModuleInfo Module { get; set; }
        public ModuleLocalState State { get; set; }
        public bool Selected { get; set; }
        public bool NeedsDownload => Selected && State != ModuleLocalState.UpToDate;
    }

    public sealed class InstalledModuleRecord {
        public string Version { get; set; } = "";
        public string ArchiveSha256 { get; set; } = "";
    }

    public sealed class InstalledState {
        public string Version { get; set; } = "";
        public string UpdatedUtc { get; set; } = "";
        public Dictionary<string, InstalledModuleRecord> Modules { get; set; } =
            new Dictionary<string, InstalledModuleRecord>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class InstallProgress {
        public int OverallPercent { get; set; }
        public string StatusText { get; set; } = "";
        public string LogLine { get; set; } = "";
    }

    /// <summary>
    /// Ядро умного установщика: загрузка update-manifest.json, проверка SHA256 локальных файлов,
    /// вычисление дельты модулей, безопасное скачивание и распаковка только изменившихся частей.
    /// </summary>
    public static class ManifestEngine {
        public const string DefaultManifestUrl =
            "https://github.com/H3H-holylord/H3H-Cam/releases/latest/download/update-manifest.json";
        public const string ReleasesLatestApi =
            "https://api.github.com/repos/H3H-holylord/H3H-Cam/releases/latest";

        private const string TrustedRepoPrefix = "https://github.com/H3H-holylord/H3H-Cam/";
        private const string TrustedObjectsPrefix = "https://objects.githubusercontent.com/";
        private const string TrustedReleaseAssetsPrefix = "https://release-assets.githubusercontent.com/";
        private const string TrustedApiPrefix = "https://api.github.com/repos/H3H-holylord/H3H-Cam/";
        public const string InstalledStateFile = ".h3h-installed.json";
        private const string RegistryKeyPath = @"Software\H3HCam";

        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient() {
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("H3HCam-SmartSetup/5.0.5");
            return client;
        }

        public static bool IsTrustedUrl(string url) {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return url.StartsWith(TrustedRepoPrefix, StringComparison.Ordinal) ||
                   url.StartsWith(TrustedObjectsPrefix, StringComparison.Ordinal) ||
                   url.StartsWith(TrustedReleaseAssetsPrefix, StringComparison.Ordinal) ||
                   url.StartsWith(TrustedApiPrefix, StringComparison.Ordinal);
        }

        public static string DetectDefaultInstallDir() {
            try {
                // 1. Если установщик запущен прямо из папки уже установленной H3H Cam — обновляем её
                var exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                if (File.Exists(Path.Combine(exeDir, "H3HCam Receiver.exe")) ||
                    File.Exists(Path.Combine(exeDir, InstalledStateFile))) {
                    return exeDir;
                }
            } catch { }

            try {
                // 2. Проверяем ранее сохранённый путь установки в реестре текущего пользователя
                using (var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath)) {
                    var regDir = key?.GetValue("InstallDir") as string;
                    if (!string.IsNullOrWhiteSpace(regDir) && Directory.Exists(regDir)) {
                        return Path.GetFullPath(regDir);
                    }
                }
            } catch { }

            // 3. Папка по умолчанию без прав администратора
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "H3HCam");
        }

        public static void SaveInstallRegistry(string targetDir, string version) {
            try {
                var fullDir = Path.GetFullPath(targetDir).TrimEnd('\\');
                using (var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath)) {
                    key?.SetValue("InstallDir", fullDir);
                    key?.SetValue("Version", version ?? "");
                }

                // Регистрируем запись в «Установленные приложения» текущего пользователя (HKCU)
                using (var uninst = Registry.CurrentUser.CreateSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\H3HCam")) {
                    if (uninst != null) {
                        uninst.SetValue("DisplayName", "H3H Cam");
                        uninst.SetValue("DisplayVersion", version ?? "");
                        uninst.SetValue("Publisher", "H3H-holylord");
                        uninst.SetValue("InstallLocation", fullDir);
                        var icon = Path.Combine(fullDir, "app.ico");
                        if (File.Exists(icon)) uninst.SetValue("DisplayIcon", icon);
                        uninst.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    }
                }
            } catch { }
        }

        public static async Task<UpdateManifest> LoadManifestAsync(string manifestOverride, CancellationToken ct) {
            if (!string.IsNullOrWhiteSpace(manifestOverride)) {
                if (File.Exists(manifestOverride)) {
                    var fullPath = Path.GetFullPath(manifestOverride);
                    var raw = File.ReadAllText(fullPath, Encoding.UTF8);
                    var parsed = ParseManifestJson(raw);
                    parsed.LocalSourceDir = Path.GetDirectoryName(fullPath) ?? "";
                    return parsed;
                }

                if (!IsTrustedUrl(manifestOverride)) {
                    throw new InvalidOperationException("Untrusted manifest URL: " + manifestOverride);
                }

                using (var resp = await SendTrustedGetAsync(manifestOverride, null, ct)) {
                    var raw = await resp.Content.ReadAsStringAsync();
                    return ParseManifestJson(raw);
                }
            }

            // Основной безлимитный путь GitHub Releases latest/download/update-manifest.json
            try {
                using (var resp = await SendTrustedGetAsync(DefaultManifestUrl, null, ct)) {
                    var raw = await resp.Content.ReadAsStringAsync();
                    return ParseManifestJson(raw);
                }
            } catch (Exception primaryEx) {
                // Резервный поиск через GitHub Releases API (на случай временного кеша latest redirect)
                try {
                    using (var apiResp = await SendTrustedGetAsync(ReleasesLatestApi, "application/vnd.github+json", ct)) {
                        var apiJson = await apiResp.Content.ReadAsStringAsync();
                        var manifestUrl = ExtractManifestAssetUrlFromReleaseApi(apiJson);
                        if (!string.IsNullOrWhiteSpace(manifestUrl) && IsTrustedUrl(manifestUrl)) {
                            using (var mResp = await SendTrustedGetAsync(manifestUrl, null, ct)) {
                                var raw = await mResp.Content.ReadAsStringAsync();
                                return ParseManifestJson(raw);
                            }
                        }
                    }
                } catch { }

                throw new InvalidOperationException(
                    "Не удалось загрузить update-manifest.json с GitHub Releases: " + primaryEx.Message, primaryEx);
            }
        }

        private static string ExtractManifestAssetUrlFromReleaseApi(string apiJson) {
            var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var root = ser.DeserializeObject(apiJson) as Dictionary<string, object>;
            if (root == null || !root.TryGetValue("assets", out var assetsObj)) return null;
            var assets = assetsObj as object[];
            if (assets == null) return null;
            foreach (var item in assets) {
                var dict = item as Dictionary<string, object>;
                if (dict == null) continue;
                var name = GetString(dict, "name");
                var dl = GetString(dict, "browser_download_url");
                if (string.Equals(name, "update-manifest.json", StringComparison.OrdinalIgnoreCase) && IsTrustedUrl(dl)) {
                    return dl;
                }
            }
            return null;
        }

        public static UpdateManifest ParseManifestJson(string json) {
            var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var root = ser.DeserializeObject(json) as Dictionary<string, object>;
            if (root == null) throw new InvalidDataException("Invalid update-manifest.json format.");

            var manifest = new UpdateManifest {
                SchemaVersion = GetInt(root, "schemaVersion"),
                Version = GetString(root, "version"),
                Tag = GetString(root, "tag"),
                DepsTag = GetString(root, "depsTag")
            };

            if (manifest.SchemaVersion != 1 || string.IsNullOrWhiteSpace(manifest.Version)) {
                throw new InvalidDataException("Unsupported update-manifest.json schemaVersion or missing version.");
            }

            if (root.TryGetValue("modules", out var modsObj) && modsObj is object[] modsArr) {
                foreach (var obj in modsArr) {
                    var d = obj as Dictionary<string, object>;
                    if (d == null) continue;
                    var mod = new ModuleInfo {
                        Id = GetString(d, "id"),
                        NameRu = GetString(d, "nameRu"),
                        NameEn = GetString(d, "nameEn"),
                        DescRu = GetString(d, "descRu"),
                        DescEn = GetString(d, "descEn"),
                        Required = GetBool(d, "required"),
                        DefaultSelected = GetBool(d, "defaultSelected"),
                        IsRawFile = GetBool(d, "isRawFile"),
                        TargetPath = GetString(d, "targetPath"),
                        CleanupPattern = GetString(d, "cleanupPattern"),
                        Version = GetString(d, "version"),
                        FileName = GetString(d, "fileName"),
                        Url = GetString(d, "url"),
                        Size = GetLong(d, "size"),
                        Sha256 = GetString(d, "sha256").ToLowerInvariant()
                    };

                    if (d.TryGetValue("verifyFiles", out var vfObj) && vfObj is object[] vfArr) {
                        foreach (var vItem in vfArr) {
                            var vd = vItem as Dictionary<string, object>;
                            if (vd == null) continue;
                            mod.VerifyFiles.Add(new VerifyFileEntry {
                                Path = GetString(vd, "path"),
                                Sha256 = GetString(vd, "sha256").ToLowerInvariant()
                            });
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(mod.Id) && !string.IsNullOrWhiteSpace(mod.FileName) && mod.Sha256.Length == 64) {
                        manifest.Modules.Add(mod);
                    }
                }
            }

            if (manifest.Modules.Count == 0) {
                throw new InvalidDataException("Manifest contains no valid modules.");
            }

            return manifest;
        }

        public static InstalledState LoadInstalledState(string targetDir) {
            var state = new InstalledState();
            try {
                var path = Path.Combine(targetDir, InstalledStateFile);
                if (!File.Exists(path)) return state;
                var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = ser.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
                if (root == null) return state;
                state.Version = GetString(root, "version");
                state.UpdatedUtc = GetString(root, "updatedUtc");
                if (root.TryGetValue("modules", out var modsObj) && modsObj is Dictionary<string, object> modsDict) {
                    foreach (var kv in modsDict) {
                        if (kv.Value is Dictionary<string, object> rec) {
                            state.Modules[kv.Key] = new InstalledModuleRecord {
                                Version = GetString(rec, "version"),
                                ArchiveSha256 = GetString(rec, "archiveSha256").ToLowerInvariant()
                            };
                        }
                    }
                }
            } catch { }
            return state;
        }

        public static void SaveInstalledState(string targetDir, InstalledState state) {
            Directory.CreateDirectory(targetDir);
            var payload = new Dictionary<string, object> {
                ["version"] = state.Version,
                ["updatedUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["modules"] = state.Modules.ToDictionary(
                    kv => kv.Key,
                    kv => (object)new Dictionary<string, object> {
                        ["version"] = kv.Value.Version,
                        ["archiveSha256"] = kv.Value.ArchiveSha256
                    })
            };
            var ser = new JavaScriptSerializer();
            File.WriteAllText(Path.Combine(targetDir, InstalledStateFile), ser.Serialize(payload), new UTF8Encoding(false));
        }

        public static ModuleLocalState EvaluateModuleState(ModuleInfo module, string targetDir, InstalledState installedState) {
            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir)) {
                return ModuleLocalState.Missing;
            }

            if (module.VerifyFiles.Count == 0) {
                return installedState.Modules.TryGetValue(module.Id, out var r) &&
                       string.Equals(r.ArchiveSha256, module.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? ModuleLocalState.UpToDate
                    : ModuleLocalState.Missing;
            }

            int existingCount = 0;
            int matchedCount = 0;
            foreach (var vf in module.VerifyFiles) {
                var localPath = ResolveSafePath(targetDir, vf.Path);
                if (!File.Exists(localPath)) continue;
                existingCount++;
                var actualSha = ComputeFileSha256(localPath);
                if (string.Equals(actualSha, vf.Sha256, StringComparison.OrdinalIgnoreCase)) {
                    matchedCount++;
                }
            }

            if (existingCount == 0) return ModuleLocalState.Missing;
            if (matchedCount != module.VerifyFiles.Count) return ModuleLocalState.OutdatedOrDamaged;

            // Если ранее уже устанавливалось умным установщиком, сверяем также archiveSha256
            // (ловит обновление вспомогательных файлов внутри того же модуля)
            if (installedState.Modules.TryGetValue(module.Id, out var installedRec) &&
                !string.IsNullOrWhiteSpace(installedRec.ArchiveSha256) &&
                !string.Equals(installedRec.ArchiveSha256, module.Sha256, StringComparison.OrdinalIgnoreCase)) {
                return ModuleLocalState.OutdatedOrDamaged;
            }

            return ModuleLocalState.UpToDate;
        }

        public static List<ModulePlanItem> BuildPlan(UpdateManifest manifest, string targetDir, ISet<string> explicitSelection = null) {
            var installedState = LoadInstalledState(targetDir);
            var list = new List<ModulePlanItem>();
            foreach (var mod in manifest.Modules) {
                var state = EvaluateModuleState(mod, targetDir, installedState);
                bool selected;
                if (mod.Required) {
                    selected = true;
                } else if (explicitSelection != null) {
                    selected = explicitSelection.Contains(mod.Id);
                } else {
                    // Если опциональный модуль уже стоит в целевой папке (например ffplay), сохраняем его выбранным
                    selected = mod.DefaultSelected || state != ModuleLocalState.Missing;
                }
                list.Add(new ModulePlanItem {
                    Module = mod,
                    State = state,
                    Selected = selected
                });
            }
            return list;
        }

        public static List<Process> FindRunningReceiverProcesses(string targetDir) {
            var result = new List<Process>();
            var fullTarget = Path.GetFullPath(targetDir).TrimEnd('\\') + "\\";
            foreach (var proc in Process.GetProcessesByName("H3HCam Receiver")) {
                try {
                    var exePath = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exePath) &&
                        exePath.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase)) {
                        result.Add(proc);
                    } else {
                        proc.Dispose();
                    }
                } catch {
                    proc.Dispose();
                }
            }
            return result;
        }

        public static void StopProcesses(List<Process> processes) {
            foreach (var p in processes) {
                try {
                    if (!p.HasExited) {
                        p.CloseMainWindow();
                        if (!p.WaitForExit(3500)) {
                            p.Kill();
                            p.WaitForExit(3000);
                        }
                    }
                } catch { }
                finally { p.Dispose(); }
            }
        }

        public static async Task ExecutePlanAsync(
            UpdateManifest manifest,
            List<ModulePlanItem> plan,
            string targetDir,
            bool isRu,
            IProgress<InstallProgress> progress,
            CancellationToken ct) {
            var fullTarget = Path.GetFullPath(targetDir).TrimEnd('\\');
            Directory.CreateDirectory(fullTarget);

            var toInstall = plan.Where(p => p.NeedsDownload).ToList();
            var installedState = LoadInstalledState(fullTarget);
            long totalBytes = Math.Max(1L, toInstall.Sum(p => Math.Max(1L, p.Module.Size)));
            long completedBytes = 0;

            var tempRoot = Path.Combine(Path.GetTempPath(), "H3HCam-Setup-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tempRoot);

            try {
                for (int i = 0; i < toInstall.Count; i++) {
                    ct.ThrowIfCancellationRequested();
                    var mod = toInstall[i].Module;
                    var modTitle = isRu ? mod.NameRu : mod.NameEn;
                    var modSize = Math.Max(1L, mod.Size);

                    progress?.Report(new InstallProgress {
                        OverallPercent = (int)Math.Min(99, completedBytes * 100L / totalBytes),
                        StatusText = isRu
                            ? $"[{i + 1}/{toInstall.Count}] Загрузка: {modTitle} ({FormatBytes(mod.Size)})..."
                            : $"[{i + 1}/{toInstall.Count}] Downloading: {modTitle} ({FormatBytes(mod.Size)})...",
                        LogLine = $"⬇ {mod.FileName} ({FormatBytes(mod.Size)})"
                    });

                    var localArtifact = Path.Combine(tempRoot, Path.GetFileName(mod.FileName));
                    await AcquireVerifiedModuleAsync(manifest, mod, localArtifact, downloadedForModule => {
                        var overall = (int)Math.Min(99, (completedBytes + Math.Min(downloadedForModule, modSize)) * 100L / totalBytes);
                        var modPct = (int)Math.Min(100, downloadedForModule * 100L / modSize);
                        progress?.Report(new InstallProgress {
                            OverallPercent = overall,
                            StatusText = isRu
                                ? $"[{i + 1}/{toInstall.Count}] {modTitle}: {modPct}% ({FormatBytes(downloadedForModule)} / {FormatBytes(mod.Size)})"
                                : $"[{i + 1}/{toInstall.Count}] {modTitle}: {modPct}% ({FormatBytes(downloadedForModule)} / {FormatBytes(mod.Size)})"
                        });
                    }, ct);

                    progress?.Report(new InstallProgress {
                        OverallPercent = (int)Math.Min(99, (completedBytes + modSize) * 100L / totalBytes),
                        StatusText = isRu
                            ? $"[{i + 1}/{toInstall.Count}] Проверка SHA256 OK — установка {modTitle}..."
                            : $"[{i + 1}/{toInstall.Count}] SHA256 OK — installing {modTitle}...",
                        LogLine = $"✔ SHA256 OK · {mod.FileName}"
                    });

                    ApplyVerifiedModule(mod, localArtifact, fullTarget);

                    installedState.Modules[mod.Id] = new InstalledModuleRecord {
                        Version = mod.Version,
                        ArchiveSha256 = mod.Sha256
                    };
                    completedBytes += modSize;

                    // Удаляем временный скачанный архив сразу после распаковки, чтобы экономить место на диске
                    try { File.Delete(localArtifact); } catch { }
                }

                // Также фиксируем уже актуальные выбранные модули, чтобы .h3h-installed.json был полным
                foreach (var item in plan.Where(p => p.Selected && p.State == ModuleLocalState.UpToDate)) {
                    installedState.Modules[item.Module.Id] = new InstalledModuleRecord {
                        Version = item.Module.Version,
                        ArchiveSha256 = item.Module.Sha256
                    };
                }

                installedState.Version = manifest.Version;
                SaveInstalledState(fullTarget, installedState);
                SaveInstallRegistry(fullTarget, manifest.Version);

                progress?.Report(new InstallProgress {
                    OverallPercent = 100,
                    StatusText = isRu
                        ? $"Готово! H3H Cam {manifest.Version} успешно установлена."
                        : $"Done! H3H Cam {manifest.Version} is installed and up to date.",
                    LogLine = isRu
                        ? $"✅ Установка H3H Cam {manifest.Version} завершена."
                        : $"✅ H3H Cam {manifest.Version} installation completed."
                });
            } finally {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        private static async Task AcquireVerifiedModuleAsync(
            UpdateManifest manifest,
            ModuleInfo mod,
            string destPath,
            Action<long> onBytesProgress,
            CancellationToken ct) {
            // 1. В локальном офлайн-режиме (--manifest <file>) ищем пакет рядом с манифестом или в ../<depsTag>/
            if (!string.IsNullOrWhiteSpace(manifest.LocalSourceDir)) {
                var candidates = new[] {
                    Path.Combine(manifest.LocalSourceDir, mod.FileName),
                    Path.Combine(manifest.LocalSourceDir, "..", manifest.DepsTag ?? "deps-v1", mod.FileName)
                };
                foreach (var c in candidates) {
                    if (File.Exists(c)) {
                        File.Copy(c, destPath, overwrite: true);
                        var shaLocal = ComputeFileSha256(destPath);
                        if (!string.Equals(shaLocal, mod.Sha256, StringComparison.OrdinalIgnoreCase)) {
                            File.Delete(destPath);
                            throw new InvalidDataException($"SHA256 mismatch for local module {mod.FileName}.");
                        }
                        onBytesProgress?.Invoke(new FileInfo(destPath).Length);
                        return;
                    }
                }
            }

            // 2. Обычный режим: скачивание строго с доверенных доменов GitHub с потоковой проверкой SHA256
            if (!IsTrustedUrl(mod.Url)) {
                throw new InvalidOperationException("Blocked untrusted module download URL: " + mod.Url);
            }

            using (var resp = await SendTrustedGetAsync(mod.Url, null, ct, HttpCompletionOption.ResponseHeadersRead))
            using (var netStream = await resp.Content.ReadAsStreamAsync())
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true)) {
                var buffer = new byte[65536];
                long totalRead = 0;
                long lastReported = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0) {
                    await fs.WriteAsync(buffer, 0, read, ct);
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    totalRead += read;
                    if (totalRead - lastReported >= 262144 || totalRead == mod.Size) {
                        lastReported = totalRead;
                        onBytesProgress?.Invoke(totalRead);
                    }
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var actualSha = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                if (!string.Equals(actualSha, mod.Sha256, StringComparison.OrdinalIgnoreCase)) {
                    fs.Close();
                    try { File.Delete(destPath); } catch { }
                    throw new InvalidDataException(
                        $"SHA256 mismatch for {mod.FileName}: expected {mod.Sha256.Substring(0, 12)}, got {actualSha.Substring(0, 12)}.");
                }
                onBytesProgress?.Invoke(totalRead);
            }
        }

        private static void ApplyVerifiedModule(ModuleInfo mod, string artifactPath, string targetDir) {
            if (!string.IsNullOrWhiteSpace(mod.CleanupPattern)) {
                var safePattern = Path.GetFileName(mod.CleanupPattern);
                if (!string.IsNullOrWhiteSpace(safePattern)) {
                    foreach (var oldFile in Directory.EnumerateFiles(targetDir, safePattern, SearchOption.TopDirectoryOnly)) {
                        try { File.Delete(oldFile); } catch { }
                    }
                }
            }

            if (mod.IsRawFile) {
                var relTarget = string.IsNullOrWhiteSpace(mod.TargetPath) ? mod.FileName : mod.TargetPath;
                var finalPath = ResolveSafePath(targetDir, relTarget);
                Directory.CreateDirectory(Path.GetDirectoryName(finalPath));
                File.Copy(artifactPath, finalPath, overwrite: true);
                return;
            }

            var fullDest = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            using (var archive = ZipFile.OpenRead(artifactPath)) {
                foreach (var entry in archive.Entries) {
                    var destPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
                    if (!destPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase)) {
                        throw new InvalidDataException("Blocked unsafe ZIP path traversal: " + entry.FullName);
                    }
                    if (string.IsNullOrEmpty(entry.Name)) {
                        Directory.CreateDirectory(destPath);
                    } else {
                        Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                        entry.ExtractToFile(destPath, overwrite: true);
                    }
                }
            }
        }

        public static void CreateShortcut(string shortcutPath, string targetExe, string workingDir, string iconPath, string description) {
            Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath));
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            var shell = Activator.CreateInstance(shellType);
            try {
                var shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                var scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
                if (File.Exists(iconPath)) {
                    scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { iconPath });
                }
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            } finally {
                try { System.Runtime.InteropServices.Marshal.ReleaseComObject(shell); } catch { }
            }
        }

        public static async Task<string> TryInstallApkViaAdbAsync(string targetDir, string apkFileName, bool isRu, CancellationToken ct) {
            var adbPath = Path.Combine(targetDir, "tools", "adb.exe");
            var apkPath = Path.Combine(targetDir, apkFileName);
            if (!File.Exists(adbPath) || !File.Exists(apkPath)) {
                return isRu ? "APK сохранён в папке программы." : "APK saved in the install folder.";
            }

            try {
                var devicesOut = await RunProcessTextAsync(adbPath, "devices", ct);
                string serial = null;
                foreach (var line in devicesOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Skip(1)) {
                    var parts = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && string.Equals(parts[1], "device", StringComparison.OrdinalIgnoreCase)) {
                        serial = parts[0];
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(serial)) {
                    return isRu
                        ? "Телефон по USB (ADB) не подключён — APK сохранён в папке программы."
                        : "No USB ADB phone connected — APK saved in the install folder.";
                }

                var installOut = await RunProcessTextAsync(adbPath, $"-s \"{serial}\" install -r -g \"{apkPath}\"", ct);
                if (installOut.IndexOf("Success", StringComparison.OrdinalIgnoreCase) >= 0) {
                    return isRu
                        ? $"APK успешно установлен на телефон ({serial})."
                        : $"APK installed on phone ({serial}).";
                }

                return isRu
                    ? $"Не удалось установить APK автоматически ({serial}): подтвердите установку на экране телефона или установите через QR Wi-Fi."
                    : $"Automatic APK install on {serial} was not confirmed: unlock the phone or install via Wi-Fi QR.";
            } catch (Exception ex) {
                return isRu ? "ADB-установка пропущена: " + ex.Message : "ADB install skipped: " + ex.Message;
            }
        }

        private static async Task<string> RunProcessTextAsync(string fileName, string arguments, CancellationToken ct) {
            var psi = new ProcessStartInfo(fileName, arguments) {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var proc = Process.Start(psi)) {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                await Task.Run(() => {
                    while (!proc.WaitForExit(150)) {
                        if (ct.IsCancellationRequested) {
                            try { proc.Kill(); } catch { }
                            ct.ThrowIfCancellationRequested();
                        }
                    }
                }, ct);
                return (await stdoutTask) + "\n" + (await stderrTask);
            }
        }

        public static string ComputeFileSha256(string path) {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path)) {
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
        }

        public static string ResolveSafePath(string rootDir, string relativePath) {
            var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException("Blocked unsafe path outside install directory: " + relativePath);
            }
            return combined;
        }

        public static string FormatBytes(long bytes) {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024L * 1024L) return string.Format(CultureInfo.InvariantCulture, "{0:F1} KB", bytes / 1024.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:F1} MB", bytes / (1024.0 * 1024.0));
        }

        private static async Task<HttpResponseMessage> SendTrustedGetAsync(
            string initialUrl,
            string accept,
            CancellationToken ct,
            HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead) {
            var current = initialUrl;
            for (int hop = 0; hop < 6; hop++) {
                using (var req = new HttpRequestMessage(HttpMethod.Get, current)) {
                    if (!string.IsNullOrWhiteSpace(accept)) req.Headers.Accept.ParseAdd(accept);
                    var resp = await Http.SendAsync(req, completion, ct);
                    var code = (int)resp.StatusCode;
                    if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308) {
                        var loc = resp.Headers.Location?.ToString();
                        resp.Dispose();
                        if (string.IsNullOrWhiteSpace(loc)) {
                            throw new HttpRequestException($"Empty redirect Location (HTTP {code}).");
                        }
                        if (!IsTrustedUrl(loc)) {
                            throw new InvalidOperationException("Blocked redirect to untrusted host: " + loc);
                        }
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
            }
            throw new HttpRequestException("Too many redirects while contacting GitHub Releases.");
        }

        private static string GetString(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : "";

        private static int GetInt(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var v) && v != null ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : 0;

        private static long GetLong(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var v) && v != null ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0L;

        private static bool GetBool(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var v) && v != null && Convert.ToBoolean(v, CultureInfo.InvariantCulture);
    }
}
