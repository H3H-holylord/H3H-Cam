using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace H3HCam.Setup {
    /// <summary>
    /// Графический интерфейс умного установщика H3H Cam в тёмном стиле Cine Rig (RU/EN).
    /// </summary>
    public sealed class SetupWindow : Window {
        private static readonly SolidColorBrush BgBrush = BrushOf(13, 21, 33);
        private static readonly SolidColorBrush CardBrush = BrushOf(20, 32, 51);
        private static readonly SolidColorBrush InputBrush = BrushOf(10, 17, 28);
        private static readonly SolidColorBrush BorderBrushCol = BrushOf(38, 56, 82);
        private static readonly SolidColorBrush AccentBrush = BrushOf(70, 223, 181);
        private static readonly SolidColorBrush AccentDarkText = BrushOf(8, 17, 27);
        private static readonly SolidColorBrush TextPrimary = BrushOf(231, 240, 255);
        private static readonly SolidColorBrush TextSecondary = BrushOf(148, 168, 198);
        private static readonly SolidColorBrush OkGreen = BrushOf(92, 232, 168);
        private static readonly SolidColorBrush WarnAmber = BrushOf(245, 190, 92);

        private readonly string manifestOverride;
        private bool isRu;
        private UpdateManifest manifest;
        private List<ModulePlanItem> currentPlan = new List<ModulePlanItem>();
        private readonly Dictionary<string, bool> userSelectionOverrides = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource activeInstallCts;
        private CancellationTokenSource scanCts;
        private readonly DispatcherTimer pathDebounceTimer;
        private bool busy;

        // Элементы интерфейса
        private TextBlock titleText;
        private TextBlock versionBadgeText;
        private TextBlock subtitleText;
        private Button langButton;
        private TextBlock folderHeaderText;
        private TextBox folderBox;
        private Button browseButton;
        private Button rescanButton;
        private TextBlock modulesHeaderText;
        private StackPanel modulesListPanel;
        private TextBlock deltaSummaryText;
        private CheckBox desktopShortcutCheck;
        private CheckBox startMenuShortcutCheck;
        private CheckBox adbInstallCheck;
        private CheckBox launchAfterCheck;
        private TextBlock statusText;
        private ProgressBar progressBar;
        private TextBox logBox;
        private Button launchNowButton;
        private Button cancelButton;
        private Button installButton;

        public SetupWindow(string initialDir, string manifestOverride, bool isRu) {
            this.manifestOverride = manifestOverride;
            this.isRu = isRu;

            Title = "H3H Cam · Smart Installer";
            Width = 700;
            Height = 680;
            MinWidth = 620;
            MinHeight = 580;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = BgBrush;
            Foreground = TextPrimary;
            FontFamily = new FontFamily("Segoe UI");

            pathDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            pathDebounceTimer.Tick += (_, _) => {
                pathDebounceTimer.Stop();
                _ = RescanFolderAsync();
            };

            BuildUi(initialDir);
            ApplyLanguage();

            Loaded += async (_, _) => await LoadManifestAndScanAsync();
            Closing += (_, e) => {
                if (busy && activeInstallCts != null) {
                    activeInstallCts.Cancel();
                }
            };
        }

        private void BuildUi(string initialDir) {
            var root = new Grid { Margin = new Thickness(20) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Install Dir
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Modules
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Options
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Progress + Log
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Footer buttons

            // 1. Шапка
            var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel();
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            titleText = new TextBlock {
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            };
            var badgeBorder = new Border {
                Background = BrushOf(22, 54, 58),
                BorderBrush = AccentBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 2, 9, 2),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            versionBadgeText = new TextBlock {
                Text = "...",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentBrush
            };
            badgeBorder.Child = versionBadgeText;
            titleRow.Children.Add(titleText);
            titleRow.Children.Add(badgeBorder);

            subtitleText = new TextBlock {
                FontSize = 12,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            titleStack.Children.Add(titleRow);
            titleStack.Children.Add(subtitleText);

            var topRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            langButton = MakeSecondaryButton("EN");
            langButton.Margin = new Thickness(8, 0, 0, 0);
            langButton.Click += (_, _) => {
                isRu = !isRu;
                ApplyLanguage();
                RenderModulesList();
                UpdateActionState();
            };
            var ghBtn = MakeSecondaryButton("GitHub");
            ghBtn.Margin = new Thickness(8, 0, 0, 0);
            ghBtn.Click += (_, _) => {
                try { Process.Start(new ProcessStartInfo("https://github.com/H3H-holylord/H3H-Cam/releases") { UseShellExecute = true }); } catch { }
            };
            topRight.Children.Add(langButton);
            topRight.Children.Add(ghBtn);

            Grid.SetColumn(titleStack, 0);
            Grid.SetColumn(topRight, 1);
            headerGrid.Children.Add(titleStack);
            headerGrid.Children.Add(topRight);
            Grid.SetRow(headerGrid, 0);
            root.Children.Add(headerGrid);

            // 2. Карточка папки установки
            var folderCard = MakeCard(new Thickness(0, 0, 0, 12));
            var folderStack = new StackPanel();
            folderHeaderText = new TextBlock {
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 0, 0, 6)
            };
            var folderRow = new Grid();
            folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            folderBox = new TextBox {
                Text = initialDir,
                Background = InputBrush,
                Foreground = TextPrimary,
                BorderBrush = BorderBrushCol,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            folderBox.TextChanged += (_, _) => {
                if (!busy && manifest != null) {
                    pathDebounceTimer.Stop();
                    pathDebounceTimer.Start();
                }
            };
            browseButton = MakeSecondaryButton("...");
            browseButton.Margin = new Thickness(8, 0, 0, 0);
            browseButton.Click += BrowseFolder_Click;

            rescanButton = MakeSecondaryButton("↻");
            rescanButton.Margin = new Thickness(6, 0, 0, 0);
            rescanButton.Click += async (_, _) => await RescanFolderAsync();

            Grid.SetColumn(folderBox, 0);
            Grid.SetColumn(browseButton, 1);
            Grid.SetColumn(rescanButton, 2);
            folderRow.Children.Add(folderBox);
            folderRow.Children.Add(browseButton);
            folderRow.Children.Add(rescanButton);
            folderStack.Children.Add(folderHeaderText);
            folderStack.Children.Add(folderRow);
            folderCard.Child = folderStack;
            Grid.SetRow(folderCard, 1);
            root.Children.Add(folderCard);

            // 3. Карточка модулей
            var modulesCard = MakeCard(new Thickness(0, 0, 0, 12));
            var modGrid = new Grid();
            modGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            modGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            modGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            modulesHeaderText = new TextBlock {
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 0, 0, 8)
            };
            modulesListPanel = new StackPanel();
            var scroll = new ScrollViewer {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = modulesListPanel,
                Margin = new Thickness(0, 0, 0, 8)
            };
            deltaSummaryText = new TextBlock {
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentBrush,
                TextWrapping = TextWrapping.Wrap
            };

            Grid.SetRow(modulesHeaderText, 0);
            Grid.SetRow(scroll, 1);
            Grid.SetRow(deltaSummaryText, 2);
            modGrid.Children.Add(modulesHeaderText);
            modGrid.Children.Add(scroll);
            modGrid.Children.Add(deltaSummaryText);
            modulesCard.Child = modGrid;
            Grid.SetRow(modulesCard, 2);
            root.Children.Add(modulesCard);

            // 4. Карточка опций
            var optionsCard = MakeCard(new Thickness(0, 0, 0, 12));
            var optWrap = new WrapPanel();
            desktopShortcutCheck = MakeOptionCheck(true);
            startMenuShortcutCheck = MakeOptionCheck(true);
            adbInstallCheck = MakeOptionCheck(false);
            launchAfterCheck = MakeOptionCheck(true);
            optWrap.Children.Add(desktopShortcutCheck);
            optWrap.Children.Add(startMenuShortcutCheck);
            optWrap.Children.Add(adbInstallCheck);
            optWrap.Children.Add(launchAfterCheck);
            optionsCard.Child = optWrap;
            Grid.SetRow(optionsCard, 3);
            root.Children.Add(optionsCard);

            // 5. Прогресс и компактный журнал
            var progStack = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            statusText = new TextBlock {
                FontSize = 12,
                Foreground = TextPrimary,
                Margin = new Thickness(0, 0, 0, 5),
                TextWrapping = TextWrapping.Wrap
            };
            progressBar = new ProgressBar {
                Height = 10,
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Background = InputBrush,
                BorderBrush = BorderBrushCol,
                Foreground = AccentBrush,
                Margin = new Thickness(0, 0, 0, 8)
            };
            logBox = new TextBox {
                IsReadOnly = true,
                Height = 68,
                Background = InputBrush,
                Foreground = TextSecondary,
                BorderBrush = BorderBrushCol,
                BorderThickness = new Thickness(1),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Padding = new Thickness(6),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                TextWrapping = TextWrapping.Wrap
            };
            progStack.Children.Add(statusText);
            progStack.Children.Add(progressBar);
            progStack.Children.Add(logBox);
            Grid.SetRow(progStack, 4);
            root.Children.Add(progStack);

            // 6. Кнопки внизу
            var footer = new Grid();
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            launchNowButton = MakeSecondaryButton("▶");
            launchNowButton.Visibility = Visibility.Collapsed;
            launchNowButton.Click += (_, _) => LaunchInstalledApp();

            cancelButton = MakeSecondaryButton("Cancel");
            cancelButton.Margin = new Thickness(0, 0, 8, 0);
            cancelButton.Click += CancelOrClose_Click;

            installButton = new Button {
                Background = AccentBrush,
                Foreground = AccentDarkText,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(18, 9, 18, 9),
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Cursor = System.Windows.Input.Cursors.Hand,
                IsEnabled = false
            };
            installButton.Click += InstallButton_Click;

            Grid.SetColumn(launchNowButton, 0);
            Grid.SetColumn(cancelButton, 2);
            Grid.SetColumn(installButton, 3);
            footer.Children.Add(launchNowButton);
            footer.Children.Add(cancelButton);
            footer.Children.Add(installButton);
            Grid.SetRow(footer, 5);
            root.Children.Add(footer);

            Content = root;
        }

        private void ApplyLanguage() {
            Title = isRu ? "H3H Cam · Умный установщик" : "H3H Cam · Smart Installer";
            titleText.Text = isRu ? "H3H Cam · Умный установщик" : "H3H Cam · Smart Installer";
            subtitleText.Text = isRu
                ? "Проверяет файлы по SHA256 и загружает только недостающие или обновившиеся модули."
                : "Verifies local files with SHA256 and downloads only missing or updated modules.";
            langButton.Content = isRu ? "EN" : "RU";
            folderHeaderText.Text = isRu ? "Папка установки или обновления:" : "Install or update folder:";
            browseButton.Content = isRu ? "Обзор..." : "Browse...";
            rescanButton.Content = isRu ? "Проверить" : "Scan";
            modulesHeaderText.Text = isRu ? "Модули H3H Cam:" : "H3H Cam Modules:";
            desktopShortcutCheck.Content = isRu ? "Ярлык на рабочем столе" : "Desktop shortcut";
            startMenuShortcutCheck.Content = isRu ? "Ярлык в меню «Пуск»" : "Start Menu shortcut";
            adbInstallCheck.Content = isRu ? "Установить APK на телефон (ADB)" : "Install APK on connected phone (ADB)";
            launchAfterCheck.Content = isRu ? "Запустить H3H Cam после установки" : "Launch H3H Cam after install";
            launchNowButton.Content = isRu ? "▶ Запустить H3H Cam" : "▶ Launch H3H Cam";
            cancelButton.Content = busy
                ? (isRu ? "Отмена" : "Cancel")
                : (isRu ? "Закрыть" : "Close");
        }

        private async Task LoadManifestAndScanAsync() {
            SetBusyState(true);
            statusText.Text = isRu
                ? "Подключение к GitHub Releases и загрузка манифеста..."
                : "Connecting to GitHub Releases and loading manifest...";
            progressBar.IsIndeterminate = true;
            AppendLog(isRu ? "Загрузка update-manifest.json..." : "Loading update-manifest.json...");

            try {
                manifest = await ManifestEngine.LoadManifestAsync(manifestOverride, CancellationToken.None);
                versionBadgeText.Text = "v" + manifest.Version;
                AppendLog(isRu
                    ? $"Манифест получен: H3H Cam {manifest.Version} ({manifest.Modules.Count} модулей)."
                    : $"Manifest loaded: H3H Cam {manifest.Version} ({manifest.Modules.Count} modules).");
                progressBar.IsIndeterminate = false;
                SetBusyState(false);
                await RescanFolderAsync();
            } catch (Exception ex) {
                progressBar.IsIndeterminate = false;
                SetBusyState(false);
                statusText.Text = (isRu ? "Ошибка загрузки манифеста: " : "Failed to load manifest: ") + ex.Message;
                AppendLog("❌ " + ex.Message);
                deltaSummaryText.Text = isRu
                    ? "Проверьте подключение к интернету или нажмите «Проверить» повторно."
                    : "Check your internet connection and click Scan to retry.";
            }
        }

        private async Task RescanFolderAsync() {
            if (manifest == null) {
                await LoadManifestAndScanAsync();
                return;
            }

            scanCts?.Cancel();
            scanCts = new CancellationTokenSource();
            var ct = scanCts.Token;
            var dir = folderBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(dir)) return;

            statusText.Text = isRu
                ? "Проверка установленных файлов (SHA256)..."
                : "Verifying installed files (SHA256)...";

            try {
                var plan = await Task.Run(() => ManifestEngine.BuildPlan(manifest, dir), ct);
                if (ct.IsCancellationRequested) return;

                foreach (var item in plan) {
                    if (!item.Module.Required && userSelectionOverrides.TryGetValue(item.Module.Id, out var manual)) {
                        item.Selected = manual;
                    }
                }

                currentPlan = plan;
                RenderModulesList();
                UpdateActionState();
            } catch (OperationCanceledException) { }
            catch (Exception ex) {
                statusText.Text = (isRu ? "Ошибка проверки папки: " : "Folder scan error: ") + ex.Message;
            }
        }

        private void RenderModulesList() {
            modulesListPanel.Children.Clear();
            foreach (var item in currentPlan) {
                var mod = item.Module;
                var rowBorder = new Border {
                    Background = InputBrush,
                    BorderBrush = BorderBrushCol,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, 6)
                };

                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel();
                var cb = new CheckBox {
                    IsChecked = item.Selected,
                    IsEnabled = !mod.Required && !busy,
                    Foreground = TextPrimary,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Content = isRu ? mod.NameRu : mod.NameEn
                };
                cb.Checked += (_, _) => {
                    item.Selected = true;
                    userSelectionOverrides[mod.Id] = true;
                    RenderModulesList();
                    UpdateActionState();
                };
                cb.Unchecked += (_, _) => {
                    item.Selected = false;
                    userSelectionOverrides[mod.Id] = false;
                    RenderModulesList();
                    UpdateActionState();
                };

                var desc = new TextBlock {
                    Text = isRu ? mod.DescRu : mod.DescEn,
                    FontSize = 11,
                    Foreground = TextSecondary,
                    Margin = new Thickness(22, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                };
                left.Children.Add(cb);
                left.Children.Add(desc);

                var statusLabel = new TextBlock {
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(12, 0, 0, 0)
                };
                if (!item.Selected) {
                    statusLabel.Text = isRu ? $"Пропущен ({ManifestEngine.FormatBytes(mod.Size)})" : $"Skipped ({ManifestEngine.FormatBytes(mod.Size)})";
                    statusLabel.Foreground = TextSecondary;
                } else if (item.State == ModuleLocalState.UpToDate) {
                    statusLabel.Text = isRu ? "✔ Актуален (пропуск)" : "✔ Up to date (skip)";
                    statusLabel.Foreground = OkGreen;
                } else if (item.State == ModuleLocalState.OutdatedOrDamaged) {
                    statusLabel.Text = isRu
                        ? $"⚡ Обновить · {ManifestEngine.FormatBytes(mod.Size)}"
                        : $"⚡ Update · {ManifestEngine.FormatBytes(mod.Size)}";
                    statusLabel.Foreground = WarnAmber;
                } else {
                    statusLabel.Text = isRu
                        ? $"⬇ Скачать · {ManifestEngine.FormatBytes(mod.Size)}"
                        : $"⬇ Download · {ManifestEngine.FormatBytes(mod.Size)}";
                    statusLabel.Foreground = AccentBrush;
                }

                Grid.SetColumn(left, 0);
                Grid.SetColumn(statusLabel, 1);
                g.Children.Add(left);
                g.Children.Add(statusLabel);
                rowBorder.Child = g;
                modulesListPanel.Children.Add(rowBorder);
            }
        }

        private void UpdateActionState() {
            var dir = folderBox.Text.Trim();
            var exeExists = !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "H3HCam Receiver.exe"));
            launchNowButton.Visibility = exeExists && !busy ? Visibility.Visible : Visibility.Collapsed;

            if (manifest == null || currentPlan.Count == 0) {
                installButton.IsEnabled = false;
                installButton.Content = isRu ? "Загрузка..." : "Loading...";
                return;
            }

            var selected = currentPlan.Where(p => p.Selected).ToList();
            var toDownload = currentPlan.Where(p => p.NeedsDownload).ToList();
            var skippedUpToDate = selected.Count(p => p.State == ModuleLocalState.UpToDate);
            long totalSelectedBytes = selected.Sum(p => p.Module.Size);
            long downloadBytes = toDownload.Sum(p => p.Module.Size);

            if (toDownload.Count == 0) {
                deltaSummaryText.Foreground = OkGreen;
                deltaSummaryText.Text = isRu
                    ? $"✔ Все выбранные модули ({selected.Count}) уже актуальны и прошли проверку SHA256. Ничего скачивать не нужно!"
                    : $"✔ All {selected.Count} selected modules are already up to date (SHA256 verified). Nothing to download!";
                statusText.Text = isRu ? "Готово к запуску." : "Ready to launch.";
                installButton.Content = isRu ? "▶ Запустить H3H Cam" : "▶ Launch H3H Cam";
                installButton.IsEnabled = !busy && exeExists;
                return;
            }

            deltaSummaryText.Foreground = AccentBrush;
            if (skippedUpToDate > 0) {
                deltaSummaryText.Text = isRu
                    ? $"⚡ Умное обновление: к загрузке {ManifestEngine.FormatBytes(downloadBytes)} из {ManifestEngine.FormatBytes(totalSelectedBytes)} ({skippedUpToDate} модулей уже актуальны и будут пропущены)."
                    : $"⚡ Smart delta: downloading {ManifestEngine.FormatBytes(downloadBytes)} of {ManifestEngine.FormatBytes(totalSelectedBytes)} ({skippedUpToDate} modules already up to date and skipped).";
                installButton.Content = isRu
                    ? $"⚡ Обновить ({ManifestEngine.FormatBytes(downloadBytes)})"
                    : $"⚡ Update ({ManifestEngine.FormatBytes(downloadBytes)})";
            } else {
                deltaSummaryText.Text = isRu
                    ? $"К загрузке: {ManifestEngine.FormatBytes(downloadBytes)} ({toDownload.Count} модулей). Будущие обновления программы займут ~1.5 МБ."
                    : $"Download size: {ManifestEngine.FormatBytes(downloadBytes)} ({toDownload.Count} modules). Future updates will only download ~1.5 MB.";
                installButton.Content = isRu
                    ? $"⬇ Установить ({ManifestEngine.FormatBytes(downloadBytes)})"
                    : $"⬇ Install ({ManifestEngine.FormatBytes(downloadBytes)})";
            }

            statusText.Text = isRu ? "Готово к установке выбранных модулей." : "Ready to install selected modules.";
            installButton.IsEnabled = !busy;
        }

        private async void InstallButton_Click(object sender, RoutedEventArgs e) {
            if (busy || manifest == null) return;

            var dir = folderBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(dir)) return;

            // Если всё уже актуально, главная кнопка просто запускает приложение
            if (!currentPlan.Any(p => p.NeedsDownload)) {
                LaunchInstalledApp();
                return;
            }

            // Проверяем, не запущен ли H3HCam Receiver.exe в этой папке
            var running = ManifestEngine.FindRunningReceiverProcesses(dir);
            if (running.Count > 0) {
                var ask = MessageBox.Show(
                    this,
                    isRu
                        ? "Обнаружен запущенный H3H Cam в выбранной папке.\nЗакрыть его автоматически и продолжить обновление?"
                        : "H3H Cam is currently running from this folder.\nClose it automatically and continue updating?",
                    Title,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (ask != MessageBoxResult.Yes) {
                    foreach (var p in running) p.Dispose();
                    return;
                }
                ManifestEngine.StopProcesses(running);
                await Task.Delay(400);
            }

            SetBusyState(true);
            activeInstallCts = new CancellationTokenSource();
            var ct = activeInstallCts.Token;
            progressBar.IsIndeterminate = false;
            progressBar.Value = 0;

            var progress = new Progress<InstallProgress>(p => {
                progressBar.Value = p.OverallPercent;
                if (!string.IsNullOrWhiteSpace(p.StatusText)) statusText.Text = p.StatusText;
                if (!string.IsNullOrWhiteSpace(p.LogLine)) AppendLog(p.LogLine);
            });

            try {
                await ManifestEngine.ExecutePlanAsync(manifest, currentPlan, dir, isRu, progress, ct);

                var exePath = Path.Combine(dir, "H3HCam Receiver.exe");
                var iconPath = Path.Combine(dir, "app.ico");
                if (desktopShortcutCheck.IsChecked == true && File.Exists(exePath)) {
                    var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "H3H Cam.lnk");
                    ManifestEngine.CreateShortcut(desktopLnk, exePath, dir, iconPath, "H3H Cam — Android Camera Receiver");
                    AppendLog(isRu ? "✔ Ярлык создан на рабочем столе." : "✔ Desktop shortcut created.");
                }
                if (startMenuShortcutCheck.IsChecked == true && File.Exists(exePath)) {
                    var startLnk = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                        "H3H Cam",
                        "H3H Cam.lnk");
                    ManifestEngine.CreateShortcut(startLnk, exePath, dir, iconPath, "H3H Cam — Android Camera Receiver");
                    AppendLog(isRu ? "✔ Ярлык создан в меню «Пуск»." : "✔ Start Menu shortcut created.");
                }

                var apkMod = currentPlan.FirstOrDefault(p => p.Module.Id == "apk" && p.Selected);
                if (adbInstallCheck.IsChecked == true && apkMod != null) {
                    statusText.Text = isRu ? "Установка APK на телефон по ADB..." : "Installing APK on phone via ADB...";
                    var adbResult = await ManifestEngine.TryInstallApkViaAdbAsync(dir, apkMod.Module.FileName, isRu, ct);
                    AppendLog("📱 " + adbResult);
                }

                SetBusyState(false);
                await RescanFolderAsync();

                if (launchAfterCheck.IsChecked == true && File.Exists(exePath)) {
                    LaunchInstalledApp();
                    Close();
                } else {
                    MessageBox.Show(
                        this,
                        isRu
                            ? $"H3H Cam {manifest.Version} успешно установлена в:\n{dir}"
                            : $"H3H Cam {manifest.Version} has been installed to:\n{dir}",
                        Title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            } catch (OperationCanceledException) {
                AppendLog(isRu ? "⚠ Установка отменена пользователем." : "⚠ Installation cancelled by user.");
                statusText.Text = isRu ? "Отменено." : "Cancelled.";
                SetBusyState(false);
                await RescanFolderAsync();
            } catch (Exception ex) {
                AppendLog("❌ " + ex.Message);
                statusText.Text = (isRu ? "Ошибка: " : "Error: ") + ex.Message;
                SetBusyState(false);
                MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
                await RescanFolderAsync();
            } finally {
                activeInstallCts?.Dispose();
                activeInstallCts = null;
            }
        }

        private void BrowseFolder_Click(object sender, RoutedEventArgs e) {
            using (var dlg = new WinForms.FolderBrowserDialog {
                Description = isRu ? "Выберите папку для установки или обновления H3H Cam" : "Select install or update folder for H3H Cam",
                SelectedPath = Directory.Exists(folderBox.Text) ? folderBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ShowNewFolderButton = true
            }) {
                if (dlg.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath)) {
                    folderBox.Text = dlg.SelectedPath;
                }
            }
        }

        private void CancelOrClose_Click(object sender, RoutedEventArgs e) {
            if (busy && activeInstallCts != null) {
                activeInstallCts.Cancel();
            } else {
                Close();
            }
        }

        private void LaunchInstalledApp() {
            var dir = folderBox.Text.Trim();
            var exe = Path.Combine(dir, "H3HCam Receiver.exe");
            if (!File.Exists(exe)) return;
            try {
                Process.Start(new ProcessStartInfo(exe) {
                    WorkingDirectory = dir,
                    UseShellExecute = true
                });
            } catch (Exception ex) {
                MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SetBusyState(bool value) {
            busy = value;
            folderBox.IsEnabled = !value;
            browseButton.IsEnabled = !value;
            rescanButton.IsEnabled = !value;
            desktopShortcutCheck.IsEnabled = !value;
            startMenuShortcutCheck.IsEnabled = !value;
            adbInstallCheck.IsEnabled = !value;
            launchAfterCheck.IsEnabled = !value;
            installButton.IsEnabled = !value && manifest != null;
            cancelButton.Content = value
                ? (isRu ? "Отмена" : "Cancel")
                : (isRu ? "Закрыть" : "Close");
            RenderModulesList();
        }

        private void AppendLog(string line) {
            if (string.IsNullOrWhiteSpace(line)) return;
            var stamp = DateTime.Now.ToString("HH:mm:ss");
            logBox.AppendText($"[{stamp}] {line}{Environment.NewLine}");
            logBox.ScrollToEnd();
        }

        private static Border MakeCard(Thickness margin) => new Border {
            Background = CardBrush,
            BorderBrush = BorderBrushCol,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Margin = margin
        };

        private static Button MakeSecondaryButton(string text) => new Button {
            Content = text,
            Background = InputBrush,
            Foreground = TextPrimary,
            BorderBrush = BorderBrushCol,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6, 12, 6),
            FontSize = 12,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        private static CheckBox MakeOptionCheck(bool isChecked) => new CheckBox {
            IsChecked = isChecked,
            Foreground = TextPrimary,
            FontSize = 12,
            Margin = new Thickness(0, 2, 18, 2)
        };

        private static SolidColorBrush BrushOf(byte r, byte g, byte b) {
            var br = new SolidColorBrush(Color.FromRgb(r, g, b));
            br.Freeze();
            return br;
        }
    }
}
