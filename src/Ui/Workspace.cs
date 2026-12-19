using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using Forms = System.Windows.Forms;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        internal static readonly string Drive = DiskLayout.SystemDriveRoot(Environment.GetEnvironmentVariable("SystemDrive"));
        private const string AnalysisPage = "磁盘分析";
        private readonly Window window;
        private readonly Border rootBorder;
        private readonly StackPanel content;
        private readonly StackPanel navigation;
        private readonly ScrollViewer viewport;
        private readonly TextBlock headerTitle;
        private readonly TextBlock headerSubtitle;
        private readonly TextBlock runtimeBadgeText;
        private readonly TextBlock sidebarSubtitle;
        private readonly TextBlock maximizeGlyph;
        private Button maximizeButton;
        private readonly DiskScanner scanner;
        private readonly Func<string, CleanupEngine> cleanupForDrive;
        private string scanDrive = Drive;
        private readonly Stack<ScanResult> parents = new Stack<ScanResult>();
        private List<VolumeInfo> volumes = new List<VolumeInfo>();
        private string page = "总览";
        private string tab = "按目录";
        private ScanResult current;
        private ScanResult lastDriveScan;
        private int scanGeneration;
        private CleanupPreview cleanup;
        private string cleanupBlockError;
        private CancellationTokenSource scanOperation;
        private string scanStatus = "";
        private TextBlock scanStatusLabel;
        private string largeFileCategoryFilter = LargeFileClassifier.All;
        private int tempCleanupDays = 7;
        private bool refreshingCleanup;
        private int cleanupRefreshSeq;
        private CancellationTokenSource cleanupRefreshOp;
        private bool closed;

        private readonly UiComponents ui;
        private readonly Func<DirectoryProtection> migrationProtection;
        private readonly CleanupAuditLog auditLog;
        private readonly string dataDirectory;
        private readonly bool installedMode;
        private readonly string runtimeModeLabel;
        private bool portableImporting;
        private string portableImportStatus = "";
        private bool portableImportDanger;
        private IReadOnlyList<string> portableImportConflicts;
        private IReadOnlyList<string> portableImportFailures;

        public Workspace(Window window, string snapshots, DiskScanner scanner, Func<string, CleanupEngine> cleanupForDrive = null,
            Func<CancellationToken, IReadOnlyList<InstalledApp>> readWin32Apps = null, Win32Migration win32Migration = null,
            Func<string, CancellationToken, Action<string>, SpaceDiagnosticsReport> inspectSpace = null,
            DevCacheMigration devCacheMigration = null, IDiskHealthProvider diskHealthProvider = null, CleanupAuditLog auditLog = null,
            AppDataLocation appDataLocation = null)
        {
            this.window = window;
            ui = new UiComponents(window);
            this.scanner = scanner;
            this.inspectSpace = inspectSpace ?? SpaceDiagnostics.Inspect;
            this.readWin32Apps = readWin32Apps ?? (token => Inventory.ReadApps(token));
            var localApps = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var snapshotDir = System.IO.Path.GetDirectoryName(snapshots);
            this.dataDirectory = snapshotDir;
            this.installedMode = appDataLocation != null && appDataLocation.IsInstalledMode;
            this.runtimeModeLabel = appDataLocation != null ? appDataLocation.ModeLabel : AppDataPaths.PortableModeLabel;
            this.win32Migration = win32Migration ?? new Win32Migration(System.IO.Path.Combine(snapshotDir, "win32-migrations"), localApps);
            this.devCacheMigration = devCacheMigration ?? new DevCacheMigration(System.IO.Path.Combine(snapshotDir, "dev-cache-migrations"));
            this.auditLog = auditLog ?? new CleanupAuditLog(System.IO.Path.Combine(snapshotDir, "cleanup-audit.json"));
            migrationProtection = () => DirectoryProtection.Read(this.win32Migration, this.devCacheMigration, snapshotDir);
            this.cleanupForDrive = cleanupForDrive ?? (root => CleanupEngine.ForDrive(scanner, root, migrationProtection, this.auditLog));
            cleanupEngine = this.cleanupForDrive(scanDrive);
            this.diskHealthProvider = diskHealthProvider ?? new WmiDiskHealthProvider();
            store = new SnapshotStore(snapshots);
            content = (StackPanel)window.FindName("Content");
            navigation = (StackPanel)window.FindName("Navigation");
            viewport = (ScrollViewer)window.FindName("Viewport");
            rootBorder = window.FindName("RootBorder") as Border;
            headerTitle = window.FindName("HeaderTitle") as TextBlock;
            headerSubtitle = window.FindName("HeaderSubtitle") as TextBlock;
            runtimeBadgeText = window.FindName("RuntimeBadgeText") as TextBlock;
            sidebarSubtitle = window.FindName("SidebarSubtitle") as TextBlock;
            maximizeGlyph = window.FindName("MaximizeGlyph") as TextBlock;
            if (runtimeBadgeText != null)
                runtimeBadgeText.Text = "●  本机数据 · " + (this.installedMode ? "安装版" : "便携版");
            if (sidebarSubtitle != null)
                sidebarSubtitle.Text = this.installedMode ? "Windows 安装版" : "Windows 便携版";
            ApplyWindowAndSidebarIcons();
            InitializeWindowChrome();
            window.Closing += CancelCopyBeforeClosing;
            window.Closing += CancelCleanupBeforeClosing;
            window.Closing += (sender, args) => { if (nativeApplying || win32Applying || devCacheApplying || duplicateDeleting || artifactDeleting) args.Cancel = true; };
            window.Closed += (sender, args) =>
            {
                closed = true;
                if (scanOperation != null) scanOperation.Cancel();
                if (captureOperation != null) captureOperation.Cancel();
                if (migrationOperation != null) migrationOperation.Cancel();
                if (layoutOperation != null) layoutOperation.Cancel();
                if (cleanupOperation != null) cleanupOperation.Cancel();
                if (win32Operation != null) win32Operation.Cancel();
                if (devCacheOperation != null) devCacheOperation.Cancel();
                if (diagnosticsOperation != null) diagnosticsOperation.Cancel();
                if (healthOperation != null) healthOperation.Cancel();
                if (duplicateOperation != null) duplicateOperation.Cancel();
                if (artifactOperation != null) artifactOperation.Cancel();
                cleanupRefreshSeq++;
                refreshingCleanup = false;
                if (cleanupRefreshOp != null) cleanupRefreshOp.Cancel();
            };
            Render();
            window.Loaded += async (sender, args) =>
            {
                try { volumes = await Task.Run(() => Inventory.Volumes()); }
                catch (Exception ex) { scanStatus = "读取容量失败：" + ex.Message; }
                if (!closed) Render();
            };
        }

        private void ApplyWindowAndSidebarIcons()
        {
            var appIcon = UiComponents.LoadAppIcon();
            if (appIcon == null) return;
            window.Icon = appIcon;
            var logoImage = window.FindName("SidebarLogoImage") as Image;
            if (logoImage != null)
            {
                logoImage.Source = appIcon;
                logoImage.Visibility = Visibility.Visible;
                var fallback = window.FindName("SidebarLogoFallback") as Border;
                if (fallback != null) fallback.Visibility = Visibility.Collapsed;
            }
        }

        private void InitializeWindowChrome()
        {
            if (rootBorder == null) return;
            var chrome = new WindowChrome
            {
                CaptionHeight = 48,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(1),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            };
            WindowChrome.SetWindowChrome(window, chrome);

            var minBtn = window.FindName("MinimizeButton") as Button;
            if (minBtn != null)
            {
                WindowChrome.SetIsHitTestVisibleInChrome(minBtn, true);
                minBtn.Click += (sender, args) => window.WindowState = WindowState.Minimized;
            }
            maximizeButton = window.FindName("MaximizeButton") as Button;
            if (maximizeButton != null)
            {
                WindowChrome.SetIsHitTestVisibleInChrome(maximizeButton, true);
                maximizeButton.Click += (sender, args) =>
                    window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }
            var closeBtn = window.FindName("CloseButton") as Button;
            if (closeBtn != null)
            {
                WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
                closeBtn.Click += (sender, args) => window.Close();
            }
            if (headerSubtitle != null)
                WindowChrome.SetIsHitTestVisibleInChrome(headerSubtitle, true);

            window.StateChanged += (sender, args) => UpdateChromeMaximizeState();
            UpdateChromeMaximizeState();
        }

        private void UpdateChromeMaximizeState()
        {
            if (rootBorder == null) return;
            bool maximized = window.WindowState == WindowState.Maximized;
            if (maximized)
            {
                double padX = Math.Max(7.0, SystemParameters.WindowResizeBorderThickness.Left + SystemParameters.FixedFrameVerticalBorderWidth);
                double padY = Math.Max(7.0, SystemParameters.WindowResizeBorderThickness.Top + SystemParameters.FixedFrameHorizontalBorderHeight);
                rootBorder.Padding = new Thickness(padX, padY, padX, padY);
            }
            else
            {
                rootBorder.Padding = new Thickness(0);
            }
            if (maximizeGlyph != null) maximizeGlyph.Text = maximized ? "\uE923" : "\uE922";
            if (maximizeButton != null) maximizeButton.ToolTip = maximized ? "还原" : "最大化";
        }

        private VolumeInfo ScanVolume { get { return volumes.FirstOrDefault(volume => volume.Root.Equals(scanDrive, StringComparison.OrdinalIgnoreCase)); } }
        private string ScanDriveName { get { return DiskLayout.DriveName(scanDrive); } }
        private bool ScanIsSystem { get { return scanDrive.Equals(Drive, StringComparison.OrdinalIgnoreCase); } }

        private void SelectScanDrive(string root)
        {
            if (!NativeIdle || root == null || root.Equals(scanDrive, StringComparison.OrdinalIgnoreCase)) return;
            var engine = cleanupForDrive(root);
            scanDrive = root;
            cleanupEngine = engine;
            current = lastDriveScan = null;
            parents.Clear();
            cleanup = null;
            cleanupBlockError = null;
            cleanupPlan = null;
            cleanupChoices = null;
            rehearsal = null;
            rehearsalStatus = null;
            cleanupOutcome = null;
            var previousRefresh = cleanupRefreshOp;
            cleanupRefreshOp = null;
            cleanupRefreshSeq++;
            refreshingCleanup = false;
            if (previousRefresh != null) previousRefresh.Cancel();
            var previousDiagnostics = diagnosticsOperation;
            diagnosticsOperation = null;
            if (previousDiagnostics != null) previousDiagnostics.Cancel();
            diagnosticsReport = null;
            diagnosticsStatus = "";
            diagnosticsNotice = "";
            treeNode = null;
            largeFileCategoryFilter = LargeFileClassifier.All;
            treeVisibleLimit = 100;
            scanStatus = "";
            Render();
            StartDiagnosticsIfNeeded();
        }

        private void Show(string target, string resultTab = null)
        {
            if (cleaning || nativeApplying || win32Applying || devCacheApplying || duplicateDeleting || artifactDeleting) return;
            if (page == "清理预览" && target != page)
            {
                if (cleanupOperation != null) cleanupOperation.Cancel();
                cleanupPlan = null;
                cleanupChoices = null;
                rehearsal = null;
                rehearsalStatus = null;
            }
            page = target;
            if (resultTab != null) tab = resultTab;
            if (target == "环境快照" && activeSnapshot == null) LoadLatest();
            if (target == "清理审计") LoadCleanupAudit(render: false);
            viewport.ScrollToTop();
            Render();
            StartDiagnosticsIfNeeded();
            if (target == "磁盘分区" && layout == null && layoutOperation == null) LoadLayout();
            if (target == "磁盘健康" && healthReport == null && healthOperation == null) LoadDiskHealth();
        }

        private void Render()
        {
            content.Children.Clear();
            navigation.Children.Clear();
            scanStatusLabel = null;
            if (headerTitle != null) headerTitle.Text = page;
            if (headerSubtitle != null)
            {
                headerSubtitle.Text = "";
                headerSubtitle.ToolTip = null;
            }
            ui.LabelIn(navigation, "工作台", 11, ui.Muted, new Thickness(12, 0, 0, 6));
            Nav("总览", "\uE80F", () => Show("总览"), page == "总览");
            Nav(AnalysisPage, "\uE9D2", () => Show(AnalysisPage), page == AnalysisPage || page == "清理预览" || page == "清理结果");
            ui.LabelIn(navigation, "更多工具", 11, ui.Muted, new Thickness(12, 20, 0, 6));
            Nav("环境快照", "\uE9F5", () => Show("环境快照"), page == "环境快照");
            Nav("软件迁移", "\uE8AB", () => Show("软件迁移"), page == "软件迁移");
            Nav("重复文件", "\uE8C8", () => Show("重复文件"), page == "重复文件");
            Nav("构建产物", "\uE74C", () => Show("构建产物"), page == "构建产物");
            Nav("清理审计", "\uE81C", () => Show("清理审计"), page == "清理审计");
            Nav("磁盘健康", "\uE95E", () => Show("磁盘健康"), page == "磁盘健康");
            Nav("磁盘分区", "\uEDA2", () => Show("磁盘分区"), page == "磁盘分区");

            if (page == "总览") Overview();
            else if (page == AnalysisPage) Analysis();
            else if (page == "清理预览") Confirm();
            else if (page == "清理结果") CleanupResult();
            else if (page == "环境快照") Snapshots();
            else if (page == "软件迁移") Migration();
            else if (page == "重复文件") DuplicateFinderView();
            else if (page == "构建产物") BuildArtifactsView();
            else if (page == "清理审计") CleanupAuditView();
            else if (page == "磁盘健康") DiskHealth();
            else Partitions();
        }

        private void Nav(string label, string glyph, Action action, bool active)
        {
            var button = ui.Button(label, action, "Nav", available: !cleaning && !nativeApplying && !win32Applying && !devCacheApplying && !duplicateDeleting && !artifactDeleting);
            AutomationProperties.SetName(button, label);
            if (active) AutomationProperties.SetItemStatus(button, "当前页面");
            var row = new DockPanel();
            var indicator = new Border
            {
                Width = 3, Height = 18, CornerRadius = new CornerRadius(2), Background = active ? ui.Blue : Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0)
            };
            DockPanel.SetDock(indicator, Dock.Left);
            row.Children.Add(indicator);
            var icon = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 15,
                Foreground = active ? ui.Blue : ui.Brush("SecondaryInk"),
                Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(ui.Text(label, 14, active ? ui.BlueInk : ui.Ink, active));
            button.Content = row;
            if (active) button.Background = ui.Pale;
            navigation.Children.Add(button);
        }

        private void Overview()
        {
            Heading("总览", "查看所选卷的容量、占用来源和可清理项目。");
            var drive = ScanVolume;
            var hero = new Grid();
            hero.ColumnDefinitions.Add(new ColumnDefinition());
            hero.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
            var left = new StackPanel();
            left.Children.Add(ui.Text("本地磁盘 (" + scanDrive.TrimEnd('\\') + ")", 16, ui.Ink, true));
            var free = ui.Text(drive == null ? "等待读取" : Units.Size(drive.Free), drive == null ? 26 : 34, drive == null ? ui.Muted : ui.Ink, true);
            free.Margin = new Thickness(0, 10, 0, 0);
            left.Children.Add(free);
            left.Children.Add(ui.Text("剩余空间", 13, ui.Brush("HeroSubtitle")));
            ui.LabelIn(left, drive == null ? "正在读取卷容量信息…" : "已用 " + Units.Size(drive.Total - drive.Free) + " / 共 " + Units.Size(drive.Total), 12, ui.Brush("HeroDetail"), new Thickness(0, 4, 0, 0));
            var buttons = ui.Actions();
            buttons.Children.Add(ui.Button("扫描 " + ScanDriveName, () => StartScan(scanDrive, ScanIsSystem, false), primary: true, available: drive != null && NativeIdle));
            var prior = ui.Button("查看分析", () => Show(AnalysisPage));
            prior.Margin = new Thickness(0);
            buttons.Children.Add(prior);
            left.Children.Add(buttons);
            hero.Children.Add(left);
            var gauge = ui.Gauge(drive == null ? (double?)null : drive.UsedPercent);
            Grid.SetColumn(gauge, 1);
            hero.Children.Add(gauge);
            var heroCard = ui.Card(hero);
            heroCard.Background = ui.HeroBackground();
            heroCard.BorderBrush = ui.Brush("HeroBorder");

            var preview = new StackPanel();
            preview.Children.Add(ui.Pill("清理预览", "BadgeInfo"));
            ui.LabelIn(preview, "预计可清理", 16, ui.Ink, new Thickness(0, 10, 0, 4), true);
            if (cleanup == null)
            {
                var emptyFree = ui.Text("等待扫描", 26, ui.Muted, true);
                emptyFree.Margin = new Thickness(0, 2, 0, 0);
                preview.Children.Add(emptyFree);
                ui.LabelIn(preview, "扫描后可评估临时文件、缓存与回收站体积。", 12, ui.Muted, new Thickness(0, 6, 0, 14));
            }
            else
            {
                preview.Children.Add(ui.Text(Units.Size(cleanup.Items.Sum(item => item.Bytes)), 32, ui.Ink, true));
                ui.LabelIn(preview, cleanup.Items.Count(item => item.Count > 0) + " 类候选项目，可逐项勾选查看。", 13, ui.Muted, new Thickness(0, 6, 0, 14));
            }
            preview.Children.Add(ui.Button("查看可清理项", () => Show(AnalysisPage, "可清理项")));
            Pair(heroCard, ui.Card(preview));

            var sizes = new StackPanel();
            sizes.Children.Add(ui.Text(ScanDriveName + " 空间构成", 16, ui.Ink, true));
            if (lastDriveScan == null)
            {
                var emptyBox = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 26, 0, 22)
                };
                emptyBox.Children.Add(new Border
                {
                    Width = 44, Height = 44, CornerRadius = new CornerRadius(12),
                    Background = ui.Pale, HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 10),
                    Child = new TextBlock
                    {
                        Text = "\uE9D2", FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        FontSize = 20, Foreground = ui.Blue,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    }
                });
                var emptyHint = ui.Text("完成一次扫描后，展示目录大小与空间占用排序", 13, ui.Muted);
                emptyHint.TextAlignment = TextAlignment.Center;
                emptyBox.Children.Add(emptyHint);
                sizes.Children.Add(emptyBox);
            }
            else
            {
                var measured = lastDriveScan.Rows.Sum(row => row.Bytes);
                ui.LabelIn(sizes, lastDriveScan.Mode + " · 已统计 " + Units.Size(measured) + " 文件大小", 12, ui.Muted, new Thickness(0, 4, 0, 8));
                foreach (var row in lastDriveScan.Rows.Take(5)) ui.BarRow(sizes, row.Name, row.Size, measured == 0 ? 0 : row.Bytes * 100.0 / measured);
            }

            var disks = new StackPanel();
            disks.Children.Add(ui.Text("本机磁盘", 16, ui.Ink, true));
            if (volumes.Count == 0)
            {
                ui.LabelIn(disks, "正在读取或未检测到本地固定卷。", 13, ui.Muted, new Thickness(0, 14, 0, 0));
            }
            else
            {
                ui.LabelIn(disks, "点击磁盘行可切换当前分析与诊断的目标卷", 12, ui.Muted, new Thickness(0, 4, 0, 6));
                foreach (var volume in volumes)
                {
                    var targetRoot = volume.Root;
                    bool isSelected = targetRoot.Equals(scanDrive, StringComparison.OrdinalIgnoreCase);
                    var label = targetRoot.Substring(0, 2) + "  " + (String.IsNullOrWhiteSpace(volume.Label) ? "本地磁盘" : volume.Label);

                    var diskRowContent = new DockPanel();
                    var activeBar = new Border
                    {
                        Width = 3, Height = 26, CornerRadius = new CornerRadius(2),
                        Background = isSelected ? ui.Blue : Brushes.Transparent,
                        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0)
                    };
                    DockPanel.SetDock(activeBar, Dock.Left);
                    diskRowContent.Children.Add(activeBar);

                    var metrics = new StackPanel();
                    var headerLine = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
                    var summaryText = ui.Text(volume.Summary, 11, ui.Muted);
                    DockPanel.SetDock(summaryText, Dock.Right);
                    headerLine.Children.Add(summaryText);
                    headerLine.Children.Add(ui.Text(label, 13, isSelected ? ui.BlueInk : ui.Ink, true));
                    metrics.Children.Add(headerLine);
                    metrics.Children.Add(new ProgressBar
                    {
                        Minimum = 0, Maximum = 100, Value = Math.Max(0, Math.Min(100, volume.UsedPercent)), Height = 7,
                        Background = ui.Brush("BarTrack"), Foreground = ui.UsageBrush(volume.UsedPercent),
                        BorderThickness = new Thickness(0), IsHitTestVisible = false
                    });
                    diskRowContent.Children.Add(metrics);

                    var diskRow = new Border
                    {
                        Background = isSelected ? ui.Pale : Brushes.Transparent,
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(8, 8, 10, 8),
                        Margin = new Thickness(0, 4, 0, 0),
                        Cursor = Cursors.Hand,
                        ToolTip = "切换到 " + targetRoot + " · " + volume.Summary,
                        Child = diskRowContent
                    };
                    if (!isSelected)
                    {
                        diskRow.MouseEnter += (sender, args) => diskRow.Background = ui.Brush("SurfaceHover");
                        diskRow.MouseLeave += (sender, args) => diskRow.Background = Brushes.Transparent;
                    }
                    diskRow.MouseLeftButtonUp += (sender, args) => SelectScanDrive(targetRoot);
                    disks.Children.Add(diskRow);
                }
            }

            Pair(ui.Card(sizes), ui.Card(disks));
            PairEqual(DiagnosticExportCard(compact: true), RuntimeModeCard(compact: true));
            if (!String.IsNullOrEmpty(scanStatus)) AddNote(scanStatus);
            if (lastDriveScan != null) content.Children.Add(ui.Text("最近扫描   " + lastDriveScan.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss"), 12, ui.Muted));
        }

        private Border RuntimeModeCard(bool compact = false)
        {
            var panel = new StackPanel();
            var header = new DockPanel();
            bool hasDataDir = !String.IsNullOrEmpty(dataDirectory) && Directory.Exists(dataDirectory);
            if (!compact)
            {
                var actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                if (installedMode)
                {
                    var importBtn = ui.Button(portableImporting ? "正在导入…" : "导入便携版数据", ImportPortableData,
                        available: NativeIdle && !portableImporting);
                    importBtn.Margin = new Thickness(0, 0, 8, 0);
                    actions.Children.Add(importBtn);
                }
                actions.Children.Add(ui.Button("打开数据目录", () => OpenFolderPath(dataDirectory), available: hasDataDir));
                DockPanel.SetDock(actions, Dock.Right);
                header.Children.Add(actions);
            }

            var titleRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            var modePill = ui.Pill(runtimeModeLabel, installedMode ? "BadgeSuccess" : "BadgeInfo");
            modePill.Margin = new Thickness(0, 0, 9, 0);
            titleRow.Children.Add(modePill);
            titleRow.Children.Add(ui.Text("运行模式与本地数据", compact ? 15 : 16, ui.Ink, true));
            header.Children.Add(titleRow);
            panel.Children.Add(header);

            var dirLabel = ui.Text("数据目录：" + dataDirectory + (hasDataDir ? "" : "（首次保存时创建）"), 12, ui.Muted);
            dirLabel.Margin = new Thickness(0, 8, 0, 0);
            dirLabel.TextWrapping = TextWrapping.NoWrap;
            dirLabel.TextTrimming = TextTrimming.CharacterEllipsis;
            dirLabel.ToolTip = installedMode
                ? "已安装模式：快照、迁移回执与审计日志保存在 " + dataDirectory + "；曾使用便携版可导入旧记录。"
                : "绿色便携模式：所有快照、迁移回执与清理审计日志均保存在程序同级 " + dataDirectory + "。";
            panel.Children.Add(dirLabel);

            if (!compact)
            {
                ui.LabelIn(panel, installedMode
                    ? "检测到安装标记或受保护系统程序目录，数据保存在当前用户的 AppData\\Local\\DiskDesk\\data 目录中。若此前曾使用绿色便携版执行过软件或缓存迁移，建议点击右侧「导入便携版数据」恢复回滚历史与目录保护。"
                    : "当前为免安装便携运行，快照、Win32/开发缓存迁移回执及清理审计日志全部保存在程序同级 data 目录中。",
                    12, ui.Muted, new Thickness(0, 4, 0, 0));
            }
            else
            {
                ui.LabelIn(panel, installedMode
                    ? "受保护安装模式，可从旧便携版导入历史回执。"
                    : "免安装单文件运行，快照、回执与审计全部存同级目录。",
                    12, ui.Muted, new Thickness(0, 4, 0, 0));
                var compactActions = ui.Actions();
                compactActions.Margin = new Thickness(0, 10, 0, 0);
                if (installedMode)
                {
                    compactActions.Children.Add(ui.Button(portableImporting ? "正在导入…" : "导入便携版数据", ImportPortableData,
                        available: NativeIdle && !portableImporting));
                }
                var openDirBtn = ui.Button("打开数据目录", () => OpenFolderPath(dataDirectory), available: hasDataDir);
                openDirBtn.Margin = new Thickness(0);
                compactActions.Children.Add(openDirBtn);
                panel.Children.Add(compactActions);
            }

            if (!String.IsNullOrEmpty(portableImportStatus))
                ui.LabelIn(panel, portableImportStatus, 12, portableImportDanger ? ui.Brush("Danger") : ui.BlueInk, new Thickness(0, 8, 0, 0), true);
            if (portableImportConflicts != null && portableImportConflicts.Count > 0)
            {
                int conflictTotal = portableImportConflicts.Count;
                ui.LabelIn(panel, "同名冲突已跳过明细（共 " + conflictTotal + " 项" +
                    (conflictTotal > 20 ? "，仅展示前 20 项" : "") + "）：",
                    12, ui.Muted, new Thickness(0, 6, 0, 4));
                panel.Children.Add(ui.List(portableImportConflicts.Take(20).ToList(), 120));
            }
            if (portableImportFailures != null && portableImportFailures.Count > 0)
            {
                ui.LabelIn(panel, "导入失败明细：", 12, ui.Muted, new Thickness(0, 6, 0, 4));
                panel.Children.Add(ui.List(portableImportFailures, 120));
            }
            var card = ui.Card(panel);
            if (compact) card.Padding = new Thickness(16);
            return card;
        }

        private async void ImportPortableData()
        {
            if (!NativeIdle || portableImporting) return;
            string selected = null;
            using (var picker = new Forms.FolderBrowserDialog
            {
                Description = "请选择原绿色便携版根目录或旧 data 文件夹（仅安全复制且不覆盖当前已有文件）",
                ShowNewFolderButton = false
            })
            {
                var handle = new WindowInteropHelper(window).Handle;
                if (picker.ShowDialog(new NativeOwner(handle)) != Forms.DialogResult.OK) return;
                selected = picker.SelectedPath;
            }
            if (String.IsNullOrWhiteSpace(selected)) return;

            portableImporting = true;
            portableImportDanger = false;
            portableImportConflicts = null;
            portableImportFailures = null;
            portableImportStatus = "正在安全检查并导入便携版数据目录…";
            Render();
            try
            {
                var result = await Task.Run(() => PortableDataImporter.Import(selected, dataDirectory));
                activeSnapshot = null;
                comparisonDiff = null;
                auditEntries = null;
                win32Receipts = null;
                devCacheReceipts = null;
                portableImportConflicts = result.ConflictItems.Count > 0
                    ? new List<string>(result.ConflictItems).AsReadOnly()
                    : null;
                if (result.FailedItems.Count > 0)
                {
                    portableImportDanger = true;
                    portableImportFailures = result.FailedItems.AsReadOnly();
                    portableImportStatus = "导入部分完成（原目录已保留）：已成功导入 " + result.CopiedFiles +
                        " 项，跳过冲突 " + result.SkippedConflicts + " 项，失败 " + result.FailedItems.Count + " 项，请核对迁移历史。";
                }
                else
                {
                    portableImportDanger = false;
                    portableImportFailures = null;
                    portableImportStatus = "便携版数据导入完成（原目录已保留）：新增导入 " + result.CopiedFiles +
                        " 项，跳过同名冲突 " + result.SkippedConflicts + " 项，跳过不安全项 " + result.SkippedUnsafe + " 项。";
                }
            }
            catch (Exception error)
            {
                portableImportConflicts = null;
                portableImportFailures = null;
                portableImportDanger = true;
                portableImportStatus = "导入便携版数据失败：" + error.Message;
            }
            finally
            {
                portableImporting = false;
                if (!closed) Render();
            }
        }

        private void Analysis()
        {
            var actions = new WrapPanel();
            bool idle = NativeIdle && ScanVolume != null;
            actions.Children.Add(ui.Button("快速扫描", () => StartScan(scanDrive, true, false), available: idle && ScanIsSystem));
            actions.Children.Add(ui.Button("深度扫描", () => StartScan(scanDrive, false, false), primary: true, available: idle));
            actions.Children.Add(ui.Button("导出诊断报告", ExportDiagnosticReport, available: NativeIdle));
            Heading(AnalysisPage, "按目录或大文件查找占用。先核对清理预览，再确认删除。", actions);
            var summary = new StackPanel();
            var drive = VolumePick("扫描目标盘", volumes.Select(item => item.Root.TrimEnd('\\')), scanDrive.TrimEnd('\\'), NativeIdle);
            drive.SelectionChanged += (sender, args) => SelectScanDrive(DiskLayout.DriveRoot(drive.SelectedItem as string));
            summary.Children.Add(ui.WithLabel("扫描目标盘", drive));
            var volume = ScanVolume;
            ui.LabelIn(summary, volume == null ? "尚未读取到 " + ScanDriveName + "容量"
                : ScanDriveName + "  已用 " + Units.Size(volume.Total - volume.Free) + "  ·  剩余 " + Units.Size(volume.Free),
                17, ui.Ink, new Thickness(0, 8, 0, 0), true);
            if (lastDriveScan != null)
                ui.LabelIn(summary, lastDriveScan.Mode + " · " + lastDriveScan.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss") + " · " + lastDriveScan.FileCount.ToString("N0") + " 个文件", 13, ui.Muted, new Thickness(0, 5, 0, 0));
            content.Children.Add(ui.Card(summary));
            if (scanOperation != null)
            {
                var scanning = new DockPanel();
                var cancel = ui.Button("取消扫描", () => scanOperation.Cancel());
                DockPanel.SetDock(cancel, Dock.Right);
                scanning.Children.Add(cancel);
                scanStatusLabel = ui.Text(scanStatus, 13, ui.BlueInk);
                scanStatusLabel.VerticalAlignment = VerticalAlignment.Center;
                scanning.Children.Add(scanStatusLabel);
                content.Children.Add(ui.Card(scanning, ui.Pale));
            }
            else if (!String.IsNullOrEmpty(scanStatus)) AddNote(scanStatus);

            var panel = new StackPanel();
            var options = new WrapPanel { Margin = new Thickness(0, 0, 0, 13) };
            foreach (var name in new[] { "按目录", "目录占用", "大文件", "空间大户", "可清理项", "跳过项", "预演记录" })
            {
                var selectedTab = name;
                var pick = ui.Button(name, () =>
                {
                    tab = selectedTab;
                    Render();
                    StartDiagnosticsIfNeeded();
                }, primary: tab == name);
                options.Children.Add(pick);
            }
            panel.Children.Add(options);
            if (tab == "可清理项") CleanupTab(panel);
            else if (tab == "目录占用") DirectoryTreeTab(panel);
            else if (tab == "空间大户") DiagnosticsTab(panel);
            else if (tab == "预演记录") RehearsalTab(panel);
            else if (tab == "按目录") FolderTab(panel);
            else if (tab == "大文件") LargeTab(panel);
            else SkippedTab(panel);
            content.Children.Add(ui.Card(panel));
            content.Children.Add(DiagnosticExportCard());
        }

        private void FolderTab(StackPanel panel)
        {
            if (current == null)
            {
                panel.Children.Add(ui.Text(ScanIsSystem
                    ? "快速扫描覆盖系统盘上的当前用户目录和常见程序目录。深度扫描遍历所选卷上可读取的目录。"
                    : "深度扫描遍历所选卷上可读取的目录。", 14, ui.Muted));
                return;
            }
            panel.Children.Add(ui.Text(current.Root, 15, ui.Ink, true));
            var measured = current.Rows.Sum(row => row.Bytes);
            ui.LabelIn(panel, "统计 " + Units.Size(measured) + "（" + measured.ToString("N0") + " 字节） · 按文件逻辑大小排序。硬链接可能重复，压缩、磁盘元数据和未读目录会造成与卷已用空间的差异。", 12, ui.Muted, new Thickness(0, 3, 0, 12));
            if (parents.Count != 0)
                panel.Children.Add(ui.Button("返回上一级", () => { current = parents.Pop(); largeFileCategoryFilter = LargeFileClassifier.All; Render(); }, available: scanOperation == null));
            var table = ui.Table(current.Rows, "项目", "Name", "文件大小", "Size", "文件数", "Count", "完整路径", "Path");
            panel.Children.Add(table);
            var open = ui.Button("展开所选目录", () => OpenFolder(table.SelectedItem as SizeRow), available: false);
            table.SelectionChanged += (sender, args) =>
            {
                var selected = table.SelectedItem as SizeRow;
                open.IsEnabled = scanOperation == null && migrationOperation == null && cleanupOperation == null && selected != null && selected.Folder;
            };
            table.MouseDoubleClick += (sender, args) =>
            {
                if (ItemsControl.ContainerFromElement(table, args.OriginalSource as DependencyObject) is DataGridRow)
                    OpenFolder(table.SelectedItem as SizeRow);
            };
            var actions = ui.Actions();
            actions.Children.Add(open);
            panel.Children.Add(actions);
        }

        private void LargeTab(StackPanel panel)
        {
            if (current == null) { panel.Children.Add(ui.Text("请先扫描所选卷。", 14, ui.Muted)); return; }
            if (current.LargeFiles.Count == 0)
            {
                panel.Children.Add(ui.Text("当前扫描范围内未发现文件。", 14, ui.Muted));
                return;
            }

            var summaries = LargeFileClassifier.Summarize(current.LargeFiles);
            long totalBytes = summaries.Sum(s => s.Bytes);
            if (!String.Equals(largeFileCategoryFilter, LargeFileClassifier.All, StringComparison.Ordinal) &&
                !summaries.Any(s => String.Equals(s.Category, largeFileCategoryFilter, StringComparison.Ordinal)))
            {
                largeFileCategoryFilter = LargeFileClassifier.All;
            }

            ui.LabelIn(panel, "当前扫描范围内最大的 " + current.LargeFiles.Count + " 个文件（合计 " + Units.Size(totalBytes) + "），按扩展名只读分类并按逻辑大小排序。",
                13, ui.Muted, new Thickness(0, 0, 0, 10));

            var summaryBox = new Border
            {
                Background = ui.Brush("NavigationSurface"),
                BorderBrush = ui.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 10)
            };
            var summaryStack = new StackPanel();
            summaryStack.Children.Add(ui.Text("Top " + current.LargeFiles.Count + " 大文件分类分布", 13, ui.Ink, true));
            foreach (var item in summaries)
            {
                ui.BarRow(summaryStack, item.Category + " · " + item.Count + " 个", item.Size + " · " + item.ShareText, item.SharePercent);
            }
            summaryBox.Child = summaryStack;
            panel.Children.Add(summaryBox);

            var filterBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            var allBtn = ui.Button("全部 (" + current.LargeFiles.Count + ")", () =>
            {
                if (largeFileCategoryFilter == LargeFileClassifier.All) return;
                largeFileCategoryFilter = LargeFileClassifier.All;
                Render();
            }, primary: largeFileCategoryFilter == LargeFileClassifier.All);
            allBtn.Padding = new Thickness(10, 5, 10, 5);
            allBtn.MinHeight = 30;
            allBtn.Margin = new Thickness(0, 0, 8, 6);
            filterBar.Children.Add(allBtn);

            foreach (var summary in summaries)
            {
                var targetCategory = summary.Category;
                var pillBtn = ui.Button(summary.Category + " (" + summary.Count + " · " + summary.Size + ")", () =>
                {
                    if (largeFileCategoryFilter == targetCategory) return;
                    largeFileCategoryFilter = targetCategory;
                    Render();
                }, primary: largeFileCategoryFilter == targetCategory);
                pillBtn.Padding = new Thickness(10, 5, 10, 5);
                pillBtn.MinHeight = 30;
                pillBtn.Margin = new Thickness(0, 0, 8, 6);
                filterBar.Children.Add(pillBtn);
            }
            panel.Children.Add(filterBar);

            var filtered = LargeFileClassifier.Filter(current.LargeFiles, largeFileCategoryFilter);
            var table = ui.Table(filtered, "文件", "Name", "类别", "Category", "文件大小", "Size", "完整路径", "Path");
            var menu = new ContextMenu();
            var locateItem = new MenuItem { Header = "在资源管理器中定位" };
            locateItem.Click += (sender, args) => LocateLargeFile(table.SelectedItem as SizeRow);
            menu.Items.Add(locateItem);
            table.ContextMenu = menu;
            table.MouseDoubleClick += (sender, args) =>
            {
                if (ItemsControl.ContainerFromElement(table, args.OriginalSource as DependencyObject) is DataGridRow)
                    LocateLargeFile(table.SelectedItem as SizeRow);
            };
            panel.Children.Add(table);
            var open = ui.Button("在资源管理器中定位", () => LocateLargeFile(table.SelectedItem as SizeRow), available: false);
            table.SelectionChanged += (sender, args) => open.IsEnabled = table.SelectedItem != null;
            var actions = ui.Actions();
            actions.Children.Add(open);
            panel.Children.Add(actions);
        }

        private void LocateLargeFile(SizeRow row)
        {
            if (row == null || String.IsNullOrWhiteSpace(row.Path)) return;
            try { OpenExplorer(row.Path, true); }
            catch (Exception ex) { MessageBox.Show(window, ex.Message, "无法打开文件位置"); }
        }

        private void SkippedTab(StackPanel panel)
        {
            if (current == null) { panel.Children.Add(ui.Text("请先扫描所选卷。", 14, ui.Muted)); return; }
            ui.LabelIn(panel, "无法读取 " + current.ErrorCount + " 处 · 链接或云占位 " + current.LinkCount + " 处"
                + (current.ErrorCount + current.LinkCount > current.Skipped.Count ? " · 显示前 " + current.Skipped.Count + " 条" : ""), 14, ui.Muted, new Thickness(0, 0, 0, 9));
            if (current.Skipped.Count != 0) panel.Children.Add(ui.List(current.Skipped, 320));
        }

        private void CleanupTab(StackPanel panel)
        {
            if (cleanup == null)
            {
                if (!String.IsNullOrEmpty(cleanupBlockError))
                {
                    var warn = new StackPanel();
                    var head = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                    var pill = ui.Pill("清理保护已暂停", "BadgeDanger");
                    pill.Margin = new Thickness(0, 0, 8, 0);
                    head.Children.Add(pill);
                    head.Children.Add(ui.Text("迁移保护记录无法核实，已阻断可清理项预览与删除", 15, ui.Ink, true));
                    warn.Children.Add(head);
                    ui.LabelIn(warn, cleanupBlockError, 13, ui.Brush("Danger"), new Thickness(0, 8, 0, 0), true);
                    ui.LabelIn(warn, "请先排查或修复迁移记录目录中的损坏或被占用 JSON 文件后再重新扫描。", 12, ui.Muted, new Thickness(0, 6, 0, 0));
                    panel.Children.Add(ui.Card(warn));
                    return;
                }
                panel.Children.Add(ui.Text("完成扫描后，将显示所选卷内符合规则的清理候选项。", 14, ui.Muted));
                return;
            }
            ui.LabelIn(panel, "勾选需要清理的类别，下一步可逐个核对文件。此处显示的是逻辑大小。", 13, ui.Muted, new Thickness(0, 0, 0, 10));
            var cleanupBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 12) };
            var tempLabel = ui.Text("%TEMP% 时间门槛：", 13, ui.Ink, true);
            tempLabel.VerticalAlignment = VerticalAlignment.Center;
            tempLabel.Margin = new Thickness(0, 0, 6, 4);
            cleanupBar.Children.Add(tempLabel);
            var btn7Days = ui.Button("7 天前（默认）", () => ChangeTempCleanupDays(7), primary: tempCleanupDays == 7, available: !refreshingCleanup && NativeIdle);
            btn7Days.Padding = new Thickness(10, 5, 10, 5);
            btn7Days.MinHeight = 30;
            btn7Days.Margin = new Thickness(0, 0, 6, 4);
            cleanupBar.Children.Add(btn7Days);
            var btn1Day = ui.Button("1 天前", () => ChangeTempCleanupDays(1), primary: tempCleanupDays == 1, available: !refreshingCleanup && NativeIdle);
            btn1Day.Padding = new Thickness(10, 5, 10, 5);
            btn1Day.MinHeight = 30;
            btn1Day.Margin = new Thickness(0, 0, 14, 4);
            cleanupBar.Children.Add(btn1Day);
            var pickSafeBtn = ui.Button("勾选推荐纯缓存", () =>
            {
                foreach (var entry in cleanup.Items)
                    if (entry.Count > 0 && entry.IsRecommendedPureCache)
                        entry.Picked = true;
                Render();
            }, available: !refreshingCleanup && NativeIdle && cleanup.Items.Any(entry => entry.Count > 0 && entry.IsRecommendedPureCache));
            pickSafeBtn.Padding = new Thickness(10, 5, 10, 5);
            pickSafeBtn.MinHeight = 30;
            pickSafeBtn.Margin = new Thickness(0, 0, 6, 4);
            cleanupBar.Children.Add(pickSafeBtn);
            var clearBtn = ui.Button("取消全选", () =>
            {
                foreach (var entry in cleanup.Items) entry.Picked = false;
                Render();
            }, available: !refreshingCleanup && NativeIdle && cleanup.Items.Any(entry => entry.Picked));
            clearBtn.Padding = new Thickness(10, 5, 10, 5);
            clearBtn.MinHeight = 30;
            clearBtn.Margin = new Thickness(0, 0, 0, 4);
            cleanupBar.Children.Add(clearBtn);
            panel.Children.Add(cleanupBar);
            if (refreshingCleanup)
                ui.LabelIn(panel, "正在按 " + tempCleanupDays + " 天门槛重新统计可清理项…", 13, ui.BlueInk, new Thickness(0, 0, 0, 8), true);
            foreach (var item in cleanup.Items)
            {
                var box = new CheckBox { IsChecked = item.Picked, IsEnabled = item.Count > 0 && !refreshingCleanup, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 11, 0) };
                AutomationProperties.SetName(box, item.Name);
                var detail = new StackPanel();
                var titleLine = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                if (!String.IsNullOrEmpty(item.Category))
                {
                    var badgeTheme = item.RequiresManualReview ? "BadgeWarning" : (item.Id == GpuShaderCache.Category ? "BadgeNeutral" : "BadgeInfo");
                    var pill = ui.Pill(item.Category, badgeTheme);
                    pill.Margin = new Thickness(0, 0, 8, 0);
                    pill.VerticalAlignment = VerticalAlignment.Center;
                    titleLine.Children.Add(pill);
                }
                var itemTitle = ui.Text(item.Name, 14, ui.Ink, true);
                itemTitle.VerticalAlignment = VerticalAlignment.Center;
                titleLine.Children.Add(itemTitle);
                detail.Children.Add(titleLine);
                detail.Children.Add(ui.Text(String.IsNullOrEmpty(item.Path) ? item.Rule : item.Path + "\n" + item.Rule, 12, ui.Muted));
                if (item.RequiresManualReview)
                    ui.LabelIn(detail, "默认不勾选 · 请先确认对应软件已完成更新再勾选", 12, ui.Brush("BadgeWarningText"), new Thickness(0, 3, 0, 0), true);
                panel.Children.Add(ui.DetailRow(box, detail, ui.Text(item.Size + " · " + item.Count.ToString("N0") + " 项", 13, ui.Ink, true)));
                box.Checked += (sender, args) => { item.Picked = true; UpdatePicked(panel); };
                box.Unchecked += (sender, args) => { item.Picked = false; UpdatePicked(panel); };
            }
            foreach (var note in cleanup.Notes) ui.LabelIn(panel, note, 12, ui.Muted, new Thickness(0, 6, 0, 2));
            if (!cleanup.Items.Any(item => item.Count > 0)) panel.Children.Add(ui.Text("在本次范围和规则内未发现可预览的项目。", 14, ui.Muted));
            var footer = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 12, 0, 0) };
            var view = ui.Button("预览清理", PrepareCleanup, primary: true);
            DockPanel.SetDock(view, Dock.Right);
            footer.Children.Add(view);
            var count = ui.Text("", 13, ui.BlueInk, true);
            count.VerticalAlignment = VerticalAlignment.Center;
            footer.Children.Add(count);
            panel.Tag = new Tuple<TextBlock, Button, Button>(count, view, clearBtn);
            panel.Children.Add(footer);
            UpdatePicked(panel);
        }

        private async void ChangeTempCleanupDays(int days)
        {
            if (tempCleanupDays == days || !NativeIdle || cleanupEngine == null || refreshingCleanup) return;
            var engine = cleanupEngine;
            var previousDays = tempCleanupDays;
            var seq = ++cleanupRefreshSeq;
            var operation = new CancellationTokenSource();
            cleanupRefreshOp = operation;
            tempCleanupDays = days;
            refreshingCleanup = true;
            cleanupPlan = null;
            cleanupChoices = null;
            rehearsal = null;
            rehearsalStatus = null;
            Render();
            try
            {
                var refreshed = await Task.Run(() => engine.Preview(operation.Token, days));
                operation.Token.ThrowIfCancellationRequested();
                if (!closed && seq == cleanupRefreshSeq && cleanupEngine == engine)
                {
                    cleanup = refreshed;
                    cleanupBlockError = null;
                }
            }
            catch (OperationCanceledException)
            {
                if (!closed && seq == cleanupRefreshSeq && cleanupEngine == engine)
                    tempCleanupDays = previousDays;
            }
            catch (IOException error)
            {
                if (!closed && seq == cleanupRefreshSeq && cleanupEngine == engine)
                {
                    cleanup = null;
                    cleanupBlockError = error.Message;
                }
            }
            catch (Exception error)
            {
                if (!closed && seq == cleanupRefreshSeq && cleanupEngine == engine)
                {
                    tempCleanupDays = previousDays;
                    scanStatus = "刷新可清理项失败：" + error.Message;
                }
            }
            finally
            {
                if (cleanupRefreshOp == operation) cleanupRefreshOp = null;
                operation.Dispose();
                if (seq == cleanupRefreshSeq) refreshingCleanup = false;
                if (!closed && seq == cleanupRefreshSeq) Render();
            }
        }

        private void UpdatePicked(StackPanel panel)
        {
            var controls = panel.Tag as Tuple<TextBlock, Button, Button>;
            if (controls == null) return;
            var picked = cleanup.Items.Where(item => item.Picked && item.Count > 0).ToArray();
            controls.Item1.Text = "已选 " + picked.Length + " 类 · 文件大小合计 " + Units.Size(picked.Sum(item => item.Bytes));
            controls.Item2.IsEnabled = picked.Length != 0 && NativeIdle && !refreshingCleanup;
            controls.Item3.IsEnabled = !refreshingCleanup && NativeIdle && cleanup.Items.Any(item => item.Picked);
        }

        private async void StartScan(string path, bool quick, bool drill)
        {
            if (!NativeIdle || ScanVolume == null || (quick && !ScanIsSystem)) return;
            var engine = cleanupEngine;
            var operation = new CancellationTokenSource();
            int expectedGeneration = ++scanGeneration;
            var expectedDrive = NormalizeDriveRoot(scanDrive);
            scanOperation = operation;
            scanStatus = quick ? "正在扫描常用目录…" : "正在读取目录…";
            if (!drill) { page = AnalysisPage; tab = "按目录"; }
            viewport.ScrollToTop();
            Render();
            var progress = new Progress<string>(folder =>
            {
                if (scanOperation != operation || scanGeneration != expectedGeneration) return;
                scanStatus = "正在读取  " + folder;
                if (scanStatusLabel != null) scanStatusLabel.Text = scanStatus;
            });
            try
            {
                var outcome = await Task.Run(() =>
                {
                    var token = operation.Token;
                    Action<string> report = ((IProgress<string>)progress).Report;
                    var result = scanner.Scan(path, quick ? scanner.QuickFolders() : null, token, report);
                    CleanupPreview preview = null;
                    string previewError = null;
                    if (!drill)
                    {
                        try { preview = engine.Preview(token, tempCleanupDays); }
                        catch (IOException error) { previewError = error.Message; }
                    }
                    token.ThrowIfCancellationRequested();
                    var refreshedVolumes = Inventory.Volumes();
                    return Tuple.Create(result, preview, refreshedVolumes, previewError);
                });
                operation.Token.ThrowIfCancellationRequested();
                if (scanGeneration != expectedGeneration || scanOperation != operation ||
                    !String.Equals(NormalizeDriveRoot(scanDrive), expectedDrive, StringComparison.OrdinalIgnoreCase))
                    return;
                if (outcome.Item1.CompletedAt == default(DateTime)) throw new IOException("扫描位置不可访问。");
                volumes = outcome.Item3;
                if (drill && current != null) parents.Push(current);
                else
                {
                    parents.Clear();
                    lastDriveScan = outcome.Item1;
                    cleanup = outcome.Item2;
                    cleanupBlockError = outcome.Item4;
                    treeNode = outcome.Item1.Tree;
                    treeVisibleLimit = 100;
                }
                current = outcome.Item1;
                largeFileCategoryFilter = LargeFileClassifier.All;
                scanStatus = "扫描完成 · 跳过 " + current.ErrorCount + " 处无法读取的位置和 " + current.LinkCount + " 处链接或云占位。";
            }
            catch (OperationCanceledException)
            {
                if (scanGeneration == expectedGeneration) scanStatus = "扫描已取消。";
            }
            catch (Exception ex)
            {
                if (scanGeneration == expectedGeneration) scanStatus = "扫描未完成：" + ex.Message;
            }
            finally
            {
                if (scanOperation == operation) scanOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private void OpenFolder(SizeRow row)
        {
            if (row != null && row.Folder && scanOperation == null) StartScan(row.Path, false, true);
        }

        private void Heading(string title, string subtitle, FrameworkElement action = null)
        {
            if (headerTitle != null) headerTitle.Text = title ?? "";
            if (headerSubtitle != null)
            {
                headerSubtitle.Text = subtitle ?? "";
                headerSubtitle.ToolTip = String.IsNullOrWhiteSpace(subtitle) ? null : subtitle;
            }
            if (action != null)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
                action.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(action, Dock.Right);
                row.Children.Add(action);
                row.Children.Add(new Border());
                content.Children.Add(row);
            }
        }

        private void PairEqual(Border left, Border right)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(right, 2);
            grid.Children.Add(left);
            grid.Children.Add(right);
            content.Children.Add(grid);
        }

        private void Pair(Border left, Border right)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.75, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 248 });
            Grid.SetColumn(right, 2);
            grid.Children.Add(left);
            grid.Children.Add(right);
            content.Children.Add(grid);
        }

        private static string NormalizeDriveRoot(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return null;
            var root = DiskLayout.DriveRoot(path);
            if (!String.IsNullOrEmpty(root)) return root;
            try
            {
                var pathRoot = System.IO.Path.GetPathRoot(path);
                return String.IsNullOrWhiteSpace(pathRoot) ? null : (DiskLayout.DriveRoot(pathRoot) ?? pathRoot);
            }
            catch (ArgumentException) { return null; }
        }

        private static bool DriveMatches(string candidatePath, string normalizedAffected)
        {
            if (String.IsNullOrEmpty(normalizedAffected)) return true;
            var normalizedCandidate = NormalizeDriveRoot(candidatePath);
            return String.Equals(normalizedCandidate, normalizedAffected, StringComparison.OrdinalIgnoreCase);
        }

        internal void InvalidateDriveScanCache(string affectedDrive)
        {
            var normalizedAffected = NormalizeDriveRoot(affectedDrive);
            if (lastDriveScan != null && DriveMatches(lastDriveScan.Root, normalizedAffected))
            {
                lastDriveScan.Stale = true;
                lastDriveScan = null;
            }
            if (current != null && DriveMatches(current.Root, normalizedAffected))
            {
                current.Stale = true;
                current = null;
                parents.Clear();
                treeNode = null;
            }
            if (treeNode != null && DriveMatches(treeNode.Path, normalizedAffected))
            {
                treeNode = null;
            }
            if (DriveMatches(scanDrive, normalizedAffected))
            {
                scanGeneration++;
                var activeScan = scanOperation;
                if (activeScan != null)
                {
                    try { activeScan.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        internal static string ResolveActiveScanDrive(string currentScanDrive, IList<VolumeInfo> latestVolumes, string systemDrive)
        {
            var normalizedCurrent = DiskLayout.DriveRoot(currentScanDrive) ?? currentScanDrive;
            var normalizedSystem = DiskLayout.DriveRoot(systemDrive) ?? systemDrive;
            if (latestVolumes != null && latestVolumes.Count > 0)
            {
                if (!String.IsNullOrEmpty(normalizedCurrent))
                {
                    for (int i = 0; i < latestVolumes.Count; i++)
                    {
                        var v = latestVolumes[i];
                        if (v == null || String.IsNullOrWhiteSpace(v.Root)) continue;
                        var vRoot = DiskLayout.DriveRoot(v.Root) ?? v.Root;
                        if (String.Equals(vRoot, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                            return v.Root;
                    }
                }
                if (!String.IsNullOrEmpty(normalizedSystem))
                {
                    for (int i = 0; i < latestVolumes.Count; i++)
                    {
                        var v = latestVolumes[i];
                        if (v == null || String.IsNullOrWhiteSpace(v.Root)) continue;
                        var vRoot = DiskLayout.DriveRoot(v.Root) ?? v.Root;
                        if (String.Equals(vRoot, normalizedSystem, StringComparison.OrdinalIgnoreCase))
                            return v.Root;
                    }
                }
                for (int i = 0; i < latestVolumes.Count; i++)
                {
                    var v = latestVolumes[i];
                    if (v != null && !String.IsNullOrWhiteSpace(v.Root))
                        return v.Root;
                }
            }
            return !String.IsNullOrEmpty(normalizedSystem) ? normalizedSystem : currentScanDrive;
        }

        internal void ApplyRefreshedVolumes(List<VolumeInfo> refreshedVolumes, bool invalidateScanCache)
        {
            if (refreshedVolumes != null)
                volumes = refreshedVolumes;
            var nextDrive = ResolveActiveScanDrive(scanDrive, volumes, Drive);
            var nextNorm = DiskLayout.DriveRoot(nextDrive) ?? nextDrive;
            var curNorm = DiskLayout.DriveRoot(scanDrive) ?? scanDrive;
            bool driveChanged = !String.IsNullOrEmpty(nextNorm) &&
                !String.Equals(nextNorm, curNorm, StringComparison.OrdinalIgnoreCase);
            if (driveChanged)
            {
                scanDrive = nextDrive;
                cleanupEngine = cleanupForDrive(scanDrive);
            }
            if (invalidateScanCache || driveChanged)
            {
                scanGeneration++;
                var activeScan = scanOperation;
                if (activeScan != null)
                {
                    try { activeScan.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
                if (lastDriveScan != null) lastDriveScan.Stale = true;
                if (current != null) current.Stale = true;
                current = lastDriveScan = null;
                parents.Clear();
                treeNode = null;
                cleanup = null;
                cleanupBlockError = null;
                cleanupPlan = null;
                cleanupChoices = null;
                rehearsal = null;
                rehearsalStatus = null;
                cleanupOutcome = null;
                var previousRefresh = cleanupRefreshOp;
                cleanupRefreshOp = null;
                cleanupRefreshSeq++;
                refreshingCleanup = false;
                if (previousRefresh != null) previousRefresh.Cancel();
                var previousDiagnostics = diagnosticsOperation;
                diagnosticsOperation = null;
                if (previousDiagnostics != null) previousDiagnostics.Cancel();
                diagnosticsReport = null;
                diagnosticsStatus = "";
            }
        }

        private void AddNote(string message)
        {
            var text = ui.Text(message, 13, ui.BlueInk);
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            content.Children.Add(ui.Card(text, notice: true));
        }

    }
}
