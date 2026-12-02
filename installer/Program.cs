using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows;

namespace H3HCam.Setup {
    internal static class Program {
        [STAThread]
        private static int Main(string[] args) {
            // Обязательно для .NET Framework 4.8 в Windows 10/11: включаем TLS 1.2 и TLS 1.3 для GitHub HTTPS.
            ServicePointManager.SecurityProtocol =
                SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;

            string targetDir = null;
            string manifestArg = null;
            string modulesArg = null;
            string langArg = null;
            bool silent = false;
            bool checkOnly = false;
            bool noLaunch = false;

            for (int i = 0; i < args.Length; i++) {
                var a = args[i];
                if (a.Equals("--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
                    targetDir = args[++i];
                } else if (a.Equals("--manifest", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
                    manifestArg = args[++i];
                } else if (a.Equals("--modules", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
                    modulesArg = args[++i];
                } else if (a.Equals("--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
                    langArg = args[++i];
                } else if (a.Equals("--silent", StringComparison.OrdinalIgnoreCase)) {
                    silent = true;
                } else if (a.Equals("--check", StringComparison.OrdinalIgnoreCase)) {
                    checkOnly = true;
                } else if (a.Equals("--no-launch", StringComparison.OrdinalIgnoreCase)) {
                    noLaunch = true;
                }
            }

            if (string.IsNullOrWhiteSpace(targetDir)) {
                targetDir = ManifestEngine.DetectDefaultInstallDir();
            }

            bool isRu = !string.IsNullOrWhiteSpace(langArg)
                ? langArg.StartsWith("ru", StringComparison.OrdinalIgnoreCase)
                : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase);

            if (checkOnly || silent) {
                return RunHeadless(targetDir, manifestArg, modulesArg, checkOnly, noLaunch, isRu);
            }

            var app = new Application();
            var win = new SetupWindow(targetDir, manifestArg, isRu);
            app.Run(win);
            return 0;
        }

        private static int RunHeadless(
            string targetDir,
            string manifestArg,
            string modulesArg,
            bool checkOnly,
            bool noLaunch,
            bool isRu) {
            try {
                var manifest = ManifestEngine.LoadManifestAsync(manifestArg, CancellationToken.None).GetAwaiter().GetResult();
                ISet<string> explicitModules = null;
                if (!string.IsNullOrWhiteSpace(modulesArg)) {
                    explicitModules = new HashSet<string>(
                        modulesArg.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()),
                        StringComparer.OrdinalIgnoreCase);
                }

                var plan = ManifestEngine.BuildPlan(manifest, targetDir, explicitModules);
                var toDownload = plan.Where(p => p.NeedsDownload).ToList();
                var summary = new StringBuilder();
                summary.AppendLine($"H3H Cam {manifest.Version} -> {targetDir}");
                foreach (var item in plan) {
                    summary.AppendLine($"  [{item.Module.Id}] selected={item.Selected} state={item.State} size={item.Module.Size}");
                }
                summary.AppendLine($"DOWNLOAD_COUNT={toDownload.Count} DOWNLOAD_BYTES={toDownload.Sum(p => p.Module.Size)}");
                Console.Write(summary.ToString());

                if (checkOnly) return 0;

                var running = ManifestEngine.FindRunningReceiverProcesses(targetDir);
                if (running.Count > 0) ManifestEngine.StopProcesses(running);

                var progress = new Progress<InstallProgress>(p => {
                    if (!string.IsNullOrWhiteSpace(p.LogLine)) Console.WriteLine(p.LogLine);
                });
                ManifestEngine.ExecutePlanAsync(manifest, plan, targetDir, isRu, progress, CancellationToken.None)
                    .GetAwaiter().GetResult();

                if (!noLaunch) {
                    var exe = Path.Combine(targetDir, "H3HCam Receiver.exe");
                    if (File.Exists(exe)) {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) {
                            WorkingDirectory = targetDir,
                            UseShellExecute = true
                        });
                    }
                }
                return 0;
            } catch (Exception ex) {
                Console.Error.WriteLine("ERROR: " + ex);
                return 1;
            }
        }
    }
}
