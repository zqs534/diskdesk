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
using System.Windows.Media;
using System.Windows.Shapes;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        internal const string Drive = @"C:\";
        private readonly Window window;
        private readonly StackPanel content;
        private readonly StackPanel navigation;
        private readonly ScrollViewer viewport;
        private readonly TextBlock breadcrumb;
        private readonly SnapshotStore store;
        private readonly DiskScanner scanner;
        private readonly Stack<ScanResult> parents = new Stack<ScanResult>();
        private List<VolumeInfo> volumes = new List<VolumeInfo>();
        private string page = "总览";
        private string tab = "按目录";
        private ScanResult current;
        private ScanResult lastDriveScan;
        private CleanupPreview cleanup;
        private CancellationTokenSource scanOperation;
        private CancellationTokenSource captureOperation;
        private string scanStatus = "";
        private string snapshotStatus = "";
        private TextBlock scanStatusLabel;
        private string activeSnapshotPath;
        private string baselinePath;
        private Snapshot activeSnapshot;
        private string comparisonStatus = "";
        private List<string> differences;
        private bool closed;

        private static readonly Brush Ink = BrushOf("#152339");
        private static readonly Brush Muted = BrushOf("#52627A");
        private static readonly Brush White = Brushes.White;
        private static readonly Brush Line = BrushOf("#E2E8F1");
        private static readonly Brush Blue = BrushOf("#245BD7");
        private static readonly Brush BlueInk = BrushOf("#1B49B0");
        private static readonly Brush Pale = BrushOf("#EAF1FF");

        public Workspace(Window window, string snapshots, DiskScanner scanner, CleanupEngine cleanupEngine,
            Func<CancellationToken, IReadOnlyList<InstalledApp>> readWin32Apps = null)
        {
            this.window = window;
            this.scanner = scanner;
            this.cleanupEngine = cleanupEngine;
            this.readWin32Apps = readWin32Apps ?? (token => Inventory.ReadApps(token));
            store = new SnapshotStore(snapshots);
            content = (StackPanel)window.FindName("Content");
            navigation = (StackPanel)window.FindName("Navigation");
            viewport = (ScrollViewer)window.FindName("Viewport");
            breadcrumb = (TextBlock)window.FindName("Breadcrumb");
            window.Closing += CancelCopyBeforeClosing;
            window.Closing += CancelCleanupBeforeClosing;
            window.Closing += (sender, args) => { if (nativeApplying) args.Cancel = true; };
            window.Closed += (sender, args) =>
            {
                closed = true;
                if (scanOperation != null) scanOperation.Cancel();
                if (captureOperation != null) captureOperation.Cancel();
                if (migrationOperation != null) migrationOperation.Cancel();
                if (layoutOperation != null) layoutOperation.Cancel();
                if (cleanupOperation != null) cleanupOperation.Cancel();
                if (win32Operation != null) win32Operation.Cancel();
            };
            Render();
            window.Loaded += async (sender, args) =>
            {
                try { volumes = await Task.Run(() => Inventory.Volumes()); }
                catch (Exception ex) { scanStatus = "读取容量失败：" + ex.Message; }
                if (!closed) Render();
            };
        }

        private VolumeInfo SystemVolume { get { return volumes.FirstOrDefault(volume => String.Equals(volume.Root, Drive, StringComparison.OrdinalIgnoreCase)); } }

        private void Show(string target, string resultTab = null)
        {
            if (cleaning || nativeApplying) return;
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
            viewport.ScrollToTop();
            Render();
            if (target == "磁盘分区" && layout == null && layoutOperation == null) LoadLayout();
        }

        private void Render()
        {
            content.Children.Clear();
            navigation.Children.Clear();
            scanStatusLabel = null;
            breadcrumb.Text = "工作台  ›  " + page;
            LabelIn(navigation, "工作台", 11, Muted, new Thickness(12, 0, 0, 6));
            Nav("总览", "\uE80F", () => Show("总览"), page == "总览");
            Nav("C 盘分析", "\uE9D2", () => Show("C 盘分析"), page == "C 盘分析" || page == "清理预览" || page == "清理结果");
            LabelIn(navigation, "更多工具", 11, Muted, new Thickness(12, 23, 0, 6));
            Nav("环境快照", "\uE9F5", () => Show("环境快照"), page == "环境快照");
            Nav("软件迁移", "\uE8AB", () => Show("软件迁移"), page == "软件迁移");
            Nav("磁盘分区", "\uEDA2", () => Show("磁盘分区"), page == "磁盘分区");

            if (page == "总览") Overview();
            else if (page == "C 盘分析") Analysis();
            else if (page == "清理预览") Confirm();
            else if (page == "清理结果") CleanupResult();
            else if (page == "环境快照") Snapshots();
            else if (page == "软件迁移") Migration();
            else Partitions();
        }

        private void Nav(string label, string glyph, Action action, bool active)
        {
            var button = Button(label, action, "Nav", available: !cleaning && !nativeApplying);
            AutomationProperties.SetName(button, label);
            if (active) AutomationProperties.SetItemStatus(button, "当前页面");
            var row = new DockPanel();
            var indicator = new Border
            {
                Width = 3, Height = 18, CornerRadius = new CornerRadius(2), Background = active ? Blue : Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0)
            };
            DockPanel.SetDock(indicator, Dock.Left);
            row.Children.Add(indicator);
            var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 15, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(Text(label, 14, active ? BlueInk : Ink, active));
            button.Content = row;
            if (active) button.Background = Pale;
            navigation.Children.Add(button);
        }

        private void Overview()
        {
            Heading("总览", "查看 C 盘容量、占用来源和可清理项目。");
            var drive = SystemVolume;
            var hero = new Grid();
            hero.ColumnDefinitions.Add(new ColumnDefinition());
            hero.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(156) });
            var left = new StackPanel();
            left.Children.Add(Text("本地磁盘 (C:)", 17, White, true));
            var free = Text(drive == null ? "—" : Units.Size(drive.Free), 44, White, true);
            free.Margin = new Thickness(0, 11, 0, 0);
            left.Children.Add(free);
            left.Children.Add(Text("剩余空间", 13, BrushOf("#DEE9FF")));
            LabelIn(left, drive == null ? "等待读取卷容量" : "已用 " + Units.Size(drive.Total - drive.Free) + " / 共 " + Units.Size(drive.Total), 12, BrushOf("#C9DBFB"), new Thickness(0, 5, 0, 0));
            var buttons = Actions();
            buttons.Children.Add(Button("扫描 C 盘", () => StartScan(Drive, true, false), available: drive != null && scanOperation == null && migrationOperation == null && cleanupOperation == null));
            var prior = Button("查看分析", () => Show("C 盘分析"));
            prior.Background = BrushOf("#264A85");
            prior.Foreground = White;
            prior.BorderBrush = BrushOf("#5F81BC");
            buttons.Children.Add(prior);
            left.Children.Add(buttons);
            hero.Children.Add(left);
            var gauge = Gauge(drive == null ? (double?)null : drive.UsedPercent);
            Grid.SetColumn(gauge, 1);
            hero.Children.Add(gauge);
            var heroCard = Card(hero);
            heroCard.Background = new LinearGradientBrush(ColorOf("#10274E"), ColorOf("#1B4691"), 24);
            heroCard.BorderBrush = BrushOf("#153875");

            var preview = new StackPanel();
            preview.Children.Add(Pill("清理预览", "#EAF1FF", "#24539D"));
            LabelIn(preview, "预计可清理", 17, Ink, new Thickness(0, 12, 0, 3), true);
            preview.Children.Add(Text(cleanup == null ? "—" : Units.Size(cleanup.Items.Sum(item => item.Bytes)), 34, Ink, true));
            LabelIn(preview, cleanup == null ? "扫描 C 盘后可查看项目、路径和估算大小。" : cleanup.Items.Count(item => item.Count > 0) + " 类候选项目，可逐项勾选查看。", 13, Muted, new Thickness(0, 7, 0, 13));
            preview.Children.Add(Button("查看可清理项", () => Show("C 盘分析", "可清理项")));
            Pair(heroCard, Card(preview));

            var sizes = new StackPanel();
            sizes.Children.Add(Text("C 盘空间构成", 17, Ink, true));
            if (lastDriveScan == null) LabelIn(sizes, "完成一次扫描后显示目录大小和占用排序。", 13, Muted, new Thickness(0, 13, 0, 0));
            else
            {
                var measured = lastDriveScan.Rows.Sum(row => row.Bytes);
                LabelIn(sizes, lastDriveScan.Mode + " · 已统计 " + Units.Size(measured) + " 文件大小", 12, Muted, new Thickness(0, 4, 0, 7));
                foreach (var row in lastDriveScan.Rows.Take(5)) BarRow(sizes, row.Name, row.Size, measured == 0 ? 0 : row.Bytes * 100.0 / measured);
            }
            var disks = new StackPanel();
            disks.Children.Add(Text("本机磁盘", 17, Ink, true));
            if (volumes.Count == 0) LabelIn(disks, "尚未读取到本地固定卷。", 13, Muted, new Thickness(0, 13, 0, 0));
            foreach (var volume in volumes)
            {
                var label = volume.Root.Substring(0, 2) + "  " + (String.IsNullOrWhiteSpace(volume.Label) ? "本地磁盘" : volume.Label);
                BarRow(disks, label, volume.Summary, volume.UsedPercent);
            }
            Pair(Card(sizes), Card(disks));
            if (!String.IsNullOrEmpty(scanStatus)) AddNote(scanStatus);
            if (lastDriveScan != null) content.Children.Add(Text("最近扫描   " + lastDriveScan.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss"), 12, Muted));
        }

        private void Analysis()
        {
            var actions = new WrapPanel();
            bool idle = scanOperation == null && SystemVolume != null && migrationOperation == null && cleanupOperation == null;
            actions.Children.Add(Button("快速扫描", () => StartScan(Drive, true, false), available: idle));
            actions.Children.Add(Button("深度扫描", () => StartScan(Drive, false, false), primary: true, available: idle));
            Heading("C 盘分析", "按目录或大文件查找占用。先核对清理预览，再确认删除。", actions);
            var summary = new StackPanel();
            var volume = SystemVolume;
            summary.Children.Add(Text(volume == null ? "尚未读取到 C 盘容量" : "本地磁盘 (C:)     已用 " + Units.Size(volume.Total - volume.Free) + "     剩余 " + Units.Size(volume.Free), 17, Ink, true));
            if (lastDriveScan != null)
                LabelIn(summary, lastDriveScan.Mode + " · " + lastDriveScan.CompletedAt.ToString("yyyy-MM-dd HH:mm:ss") + " · " + lastDriveScan.FileCount.ToString("N0") + " 个文件", 13, Muted, new Thickness(0, 5, 0, 0));
            content.Children.Add(Card(summary));
            if (scanOperation != null)
            {
                var scanning = new DockPanel();
                var cancel = Button("取消扫描", () => scanOperation.Cancel());
                DockPanel.SetDock(cancel, Dock.Right);
                scanning.Children.Add(cancel);
                scanStatusLabel = Text(scanStatus, 13, BlueInk);
                scanStatusLabel.VerticalAlignment = VerticalAlignment.Center;
                scanning.Children.Add(scanStatusLabel);
                content.Children.Add(Card(scanning, Pale));
            }
            else if (!String.IsNullOrEmpty(scanStatus)) AddNote(scanStatus);

            var panel = new StackPanel();
            var options = new WrapPanel { Margin = new Thickness(0, 0, 0, 13) };
            foreach (var name in new[] { "按目录", "大文件", "可清理项", "跳过项", "预演记录" })
            {
                var selectedTab = name;
                var pick = Button(name, () => { tab = selectedTab; Render(); }, primary: tab == name);
                options.Children.Add(pick);
            }
            panel.Children.Add(options);
            if (tab == "可清理项") CleanupTab(panel);
            else if (tab == "预演记录") RehearsalTab(panel);
            else if (tab == "按目录") FolderTab(panel);
            else if (tab == "大文件") LargeTab(panel);
            else SkippedTab(panel);
            content.Children.Add(Card(panel));
        }

        private void FolderTab(StackPanel panel)
        {
            if (current == null)
            {
                panel.Children.Add(Text("快速扫描覆盖当前用户目录、Program Files 和 ProgramData。深度扫描遍历 C 盘上当前权限可读取的目录。", 14, Muted));
                return;
            }
            panel.Children.Add(Text(current.Root, 15, Ink, true));
            var measured = current.Rows.Sum(row => row.Bytes);
            LabelIn(panel, "统计 " + Units.Size(measured) + "（" + measured.ToString("N0") + " 字节） · 按文件逻辑大小排序。硬链接可能重复，压缩、磁盘元数据和未读目录会造成与卷已用空间的差异。", 12, Muted, new Thickness(0, 3, 0, 12));
            if (parents.Count != 0)
                panel.Children.Add(Button("返回上一级", () => { current = parents.Pop(); Render(); }, available: scanOperation == null));
            var table = Table(current.Rows, "项目", "Name", "文件大小", "Size", "文件数", "Count", "完整路径", "Path");
            panel.Children.Add(table);
            var open = Button("展开所选目录", () => OpenFolder(table.SelectedItem as SizeRow), available: false);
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
            var actions = Actions();
            actions.Children.Add(open);
            panel.Children.Add(actions);
        }

        private void LargeTab(StackPanel panel)
        {
            if (current == null) { panel.Children.Add(Text("请先扫描 C 盘。", 14, Muted)); return; }
            LabelIn(panel, "当前扫描范围内最大的 " + current.LargeFiles.Count + " 个文件，按逻辑大小排序。", 13, Muted, new Thickness(0, 0, 0, 10));
            var table = Table(current.LargeFiles, "文件", "Name", "文件大小", "Size", "完整路径", "Path");
            panel.Children.Add(table);
            var open = Button("在资源管理器中定位", () =>
            {
                var row = table.SelectedItem as SizeRow;
                if (row == null) return;
                try { Process.Start("explorer.exe", "/select,\"" + row.Path + "\""); }
                catch (Exception ex) { MessageBox.Show(window, ex.Message, "无法打开文件位置"); }
            }, available: false);
            table.SelectionChanged += (sender, args) => open.IsEnabled = table.SelectedItem != null;
            var actions = Actions();
            actions.Children.Add(open);
            panel.Children.Add(actions);
        }

        private void SkippedTab(StackPanel panel)
        {
            if (current == null) { panel.Children.Add(Text("请先扫描 C 盘。", 14, Muted)); return; }
            LabelIn(panel, "无法读取 " + current.ErrorCount + " 处 · 链接或云占位 " + current.LinkCount + " 处"
                + (current.ErrorCount + current.LinkCount > current.Skipped.Count ? " · 显示前 " + current.Skipped.Count + " 条" : ""), 14, Muted, new Thickness(0, 0, 0, 9));
            if (current.Skipped.Count != 0) panel.Children.Add(List(current.Skipped, 320));
        }

        private void CleanupTab(StackPanel panel)
        {
            if (cleanup == null)
            {
                panel.Children.Add(Text("完成一次 C 盘扫描后，将显示过期临时文件、错误报告、纯缓存和 C 盘回收站。", 14, Muted));
                return;
            }
            LabelIn(panel, "勾选需要清理的类别，下一步可逐个核对文件。此处显示的是逻辑大小。", 13, Muted, new Thickness(0, 0, 0, 12));
            foreach (var item in cleanup.Items)
            {
                var box = new CheckBox { IsChecked = item.Picked, IsEnabled = item.Count > 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 11, 0) };
                AutomationProperties.SetName(box, item.Name);
                var detail = new StackPanel();
                detail.Children.Add(Text(item.Name, 14, Ink, true));
                detail.Children.Add(Text(String.IsNullOrEmpty(item.Path) ? item.Rule : item.Path + "\n" + item.Rule, 12, Muted));
                panel.Children.Add(DetailRow(box, detail, Text(item.Size + " · " + item.Count.ToString("N0") + " 项", 13, Ink, true)));
                box.Checked += (sender, args) => { item.Picked = true; UpdatePicked(panel); };
                box.Unchecked += (sender, args) => { item.Picked = false; UpdatePicked(panel); };
            }
            foreach (var note in cleanup.Notes) LabelIn(panel, note, 12, Muted, new Thickness(0, 6, 0, 2));
            if (!cleanup.Items.Any(item => item.Count > 0)) panel.Children.Add(Text("在本次范围和规则内未发现可预览的项目。", 14, Muted));
            var footer = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 12, 0, 0) };
            var view = Button("预览清理", PrepareCleanup, primary: true);
            DockPanel.SetDock(view, Dock.Right);
            footer.Children.Add(view);
            var count = Text("", 13, BlueInk, true);
            count.VerticalAlignment = VerticalAlignment.Center;
            footer.Children.Add(count);
            panel.Tag = new Tuple<TextBlock, Button>(count, view);
            panel.Children.Add(footer);
            UpdatePicked(panel);
        }

        private void UpdatePicked(StackPanel panel)
        {
            var controls = panel.Tag as Tuple<TextBlock, Button>;
            if (controls == null) return;
            var picked = cleanup.Items.Where(item => item.Picked && item.Count > 0).ToArray();
            controls.Item1.Text = "已选 " + picked.Length + " 类 · 文件大小合计 " + Units.Size(picked.Sum(item => item.Bytes));
            controls.Item2.IsEnabled = picked.Length != 0 && scanOperation == null && migrationOperation == null && cleanupOperation == null;
        }

        private async void StartScan(string path, bool quick, bool drill)
        {
            if (scanOperation != null || migrationOperation != null || cleanupOperation != null || SystemVolume == null) return;
            var operation = new CancellationTokenSource();
            scanOperation = operation;
            scanStatus = quick ? "正在扫描常用目录…" : "正在读取目录…";
            if (!drill) { page = "C 盘分析"; tab = "按目录"; }
            viewport.ScrollToTop();
            Render();
            var progress = new Progress<string>(folder =>
            {
                if (scanOperation != operation) return;
                scanStatus = "正在读取  " + folder;
                if (scanStatusLabel != null) scanStatusLabel.Text = scanStatus;
            });
            try
            {
                var outcome = await Task.Run(() =>
                {
                    var token = operation.Token;
                    Action<string> report = ((IProgress<string>)progress).Report;
                    var result = scanner.Scan(path, quick ? scanner.QuickFolders(Drive) : null, token, report);
                    var preview = drill ? null : cleanupEngine.Preview(token);
                    token.ThrowIfCancellationRequested();
                    var refreshedVolumes = Inventory.Volumes();
                    return Tuple.Create(result, preview, refreshedVolumes);
                });
                operation.Token.ThrowIfCancellationRequested();
                if (outcome.Item1.CompletedAt == default(DateTime)) throw new IOException("扫描位置不可访问。");
                volumes = outcome.Item3;
                if (drill && current != null) parents.Push(current);
                else
                {
                    parents.Clear();
                    lastDriveScan = outcome.Item1;
                    cleanup = outcome.Item2;
                }
                current = outcome.Item1;
                scanStatus = "扫描完成 · 跳过 " + current.ErrorCount + " 处无法读取的位置和 " + current.LinkCount + " 处链接或云占位。";
            }
            catch (OperationCanceledException) { scanStatus = "扫描已取消。"; }
            catch (Exception ex) { scanStatus = "扫描未完成：" + ex.Message; }
            finally
            {
                scanOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private void OpenFolder(SizeRow row)
        {
            if (row != null && row.Folder && scanOperation == null) StartScan(row.Path, false, true);
        }

        private void Snapshots()
        {
            var actions = new WrapPanel();
            actions.Children.Add(Button(captureOperation == null ? "记录当前环境" : "正在记录环境…", Capture, primary: true, available: captureOperation == null));
            actions.Children.Add(Button("打开快照目录", () =>
            {
                try { Process.Start("explorer.exe", "\"" + store.Folder + "\""); }
                catch (Exception ex) { MessageBox.Show(window, ex.Message, "无法打开快照目录"); }
            }, available: Directory.Exists(store.Folder)));
            Heading("环境快照", "记录系统、硬件、磁盘分区和已登记的桌面软件。快照保存在程序旁的 data 文件夹。", actions);
            if (!String.IsNullOrEmpty(snapshotStatus)) AddNote(snapshotStatus);
            var files = SnapshotFiles();
            if (files.Length == 0)
            {
                content.Children.Add(Card(Text("暂无快照。点击「记录当前环境」保存第一份记录。", 14, Muted)));
                return;
            }
            var selectors = new StackPanel();
            var controls = new WrapPanel();
            var active = SnapshotPicker(files, activeSnapshotPath, "查看快照");
            var baseline = SnapshotPicker(files, baselinePath, "对比基准");
            var comparison = new StackPanel();
            active.SelectionChanged += (sender, args) =>
            {
                var item = active.SelectedItem as SnapshotChoice;
                if (item != null) { LoadSnapshot(item.Path); ResetComparison(); Render(); }
            };
            var compare = Button("对比两份快照", () =>
            {
                var item = baseline.SelectedItem as SnapshotChoice;
                if (item == null || activeSnapshot == null) return;
                baselinePath = item.Path;
                ResetComparison();
                try
                {
                    var old = store.Load(item.Path);
                    differences = old.CapturedAt <= activeSnapshot.CapturedAt ? SnapshotStore.Compare(old, activeSnapshot) : SnapshotStore.Compare(activeSnapshot, old);
                    comparisonStatus = "对比方向：较早快照 → 较新快照。";
                }
                catch (Exception ex) { comparisonStatus = "对比失败：" + ex.Message; }
                RenderComparison(comparison);
            }, available: baseline.SelectedItem != null && baselinePath != activeSnapshotPath && activeSnapshot != null);
            baseline.SelectionChanged += (sender, args) =>
            {
                var item = baseline.SelectedItem as SnapshotChoice;
                baselinePath = item == null ? null : item.Path;
                ResetComparison();
                RenderComparison(comparison);
                compare.IsEnabled = item != null && item.Path != activeSnapshotPath && activeSnapshot != null;
            };
            controls.Children.Add(WithLabel("当前查看", active));
            controls.Children.Add(WithLabel("对比基准", baseline));
            compare.VerticalAlignment = VerticalAlignment.Bottom;
            controls.Children.Add(compare);
            selectors.Children.Add(controls);
            content.Children.Add(Card(selectors));
            content.Children.Add(comparison);
            RenderComparison(comparison);
            if (activeSnapshot != null) RenderSnapshot(activeSnapshot);
        }

        private void ResetComparison()
        {
            comparisonStatus = "";
            differences = null;
        }

        private void RenderComparison(StackPanel panel)
        {
            panel.Children.Clear();
            if (!String.IsNullOrEmpty(comparisonStatus))
                panel.Children.Add(Card(Text(comparisonStatus, 13, BlueInk), Pale, 11));
            if (differences != null)
            {
                var changes = new StackPanel();
                changes.Children.Add(Text("对比结果 · " + differences.Count + " 项变化", 17, Ink, true));
                if (differences.Count != 0) changes.Children.Add(List(differences, 200));
                panel.Children.Add(Card(changes));
            }
        }

        private void RenderSnapshot(Snapshot snapshot)
        {
            var system = new StackPanel();
            system.Children.Add(Text("系统与硬件", 17, Ink, true));
            LabelIn(system, snapshot.Windows + " · " + SnapshotStore.Known(snapshot.Build) + " · " + snapshot.Architecture, 14, Ink, new Thickness(0, 8, 0, 0));
            system.Children.Add(Text("处理器  " + SnapshotStore.Known(snapshot.Cpu), 13, Muted));
            system.Children.Add(Text("物理内存  " + (snapshot.MemoryBytes == 0 ? "未知" : Units.Size(snapshot.MemoryBytes)), 13, Muted));
            foreach (var note in snapshot.Notes) LabelIn(system, note, 12, Muted, new Thickness(0, 4, 0, 0));
            var logical = new StackPanel();
            logical.Children.Add(Text("卷容量", 17, Ink, true));
            foreach (var volume in snapshot.Volumes) BarRow(logical, volume.Root + " " + volume.Format, volume.Summary, volume.UsedPercent);
            Pair(Card(system), Card(logical));
            var disks = new StackPanel();
            disks.Children.Add(Text("物理磁盘与分区", 17, Ink, true));
            foreach (var disk in snapshot.Disks)
            {
                LabelIn(disks, "磁盘 " + disk.Index + " · " + disk.Model + (disk.Bytes > 0 ? " · " + Units.Size(disk.Bytes) : ""), 14, Ink, new Thickness(0, 8, 0, 2), true);
                foreach (var partition in disk.Partitions)
                    disks.Children.Add(Text("分区 " + partition.Index + "   " + (String.IsNullOrEmpty(partition.Letters) ? "无盘符" : partition.Letters) + "   ·   " + Units.Size(partition.Bytes) + "   ·   " + partition.Type, 13, Muted));
            }
            if (snapshot.Disks.Count == 0) disks.Children.Add(Text("未读取到物理磁盘信息。", 13, Muted));
            content.Children.Add(Card(disks));
            var apps = new StackPanel();
            apps.Children.Add(Text("已登记桌面软件 · " + snapshot.Apps.Count + " 项", 17, Ink, true));
            LabelIn(apps, "来自 Windows 卸载登记。软件未登记安装位置时显示未知。", 12, Muted, new Thickness(0, 4, 0, 9));
            apps.Children.Add(Table(snapshot.Apps.Select(app => new { app.Name, Version = SnapshotStore.Known(app.Version), Location = SnapshotStore.Known(app.Location), Publisher = SnapshotStore.Known(app.Publisher) }),
                "软件", "Name", "版本", "Version", "发布者", "Publisher", "安装路径", "Location"));
            content.Children.Add(Card(apps));
        }

        private async void Capture()
        {
            if (captureOperation != null) return;
            var operation = new CancellationTokenSource();
            captureOperation = operation;
            page = "环境快照";
            snapshotStatus = "正在读取系统、磁盘和软件信息…";
            viewport.ScrollToTop();
            Render();
            try
            {
                var captured = await Task.Run(() =>
                {
                    var snapshot = Inventory.Capture(operation.Token);
                    operation.Token.ThrowIfCancellationRequested();
                    return Tuple.Create(snapshot, store.Save(snapshot));
                });
                activeSnapshot = captured.Item1;
                activeSnapshotPath = captured.Item2;
                ResetComparison();
                baselinePath = SnapshotFiles().FirstOrDefault(file => file != activeSnapshotPath);
                snapshotStatus = "已保存本地快照 · " + activeSnapshot.CapturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch (OperationCanceledException) { snapshotStatus = "记录已取消。"; }
            catch (Exception ex) { snapshotStatus = "快照保存失败：" + ex.Message; }
            finally
            {
                captureOperation = null;
                operation.Dispose();
                if (!closed) Render();
            }
        }

        private string[] SnapshotFiles()
        {
            try { return store.Files(); }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        private void LoadLatest()
        {
            var files = SnapshotFiles();
            if (files.Length == 0) return;
            LoadSnapshot(files[0]);
            baselinePath = files.Skip(1).FirstOrDefault();
        }

        private void LoadSnapshot(string path)
        {
            activeSnapshotPath = path;
            try
            {
                activeSnapshot = store.Load(path);
                snapshotStatus = "";
            }
            catch (Exception ex)
            {
                activeSnapshot = null;
                snapshotStatus = "读取快照失败：" + ex.Message;
            }
        }

        private static ComboBox SnapshotPicker(string[] files, string path, string label)
        {
            var choices = files.Select(file => new SnapshotChoice(file)).ToList();
            var selector = new ComboBox { MinWidth = 185, Height = 37, ItemsSource = choices, DisplayMemberPath = "Label" };
            selector.SelectedItem = choices.FirstOrDefault(choice => choice.Path == path);
            AutomationProperties.SetName(selector, label);
            return selector;
        }

        private sealed class SnapshotChoice
        {
            public string Path { get; private set; }
            public string Label { get; private set; }
            public SnapshotChoice(string path)
            {
                Path = path;
                var name = System.IO.Path.GetFileNameWithoutExtension(path);
                DateTime captured;
                Label = name.Length >= 28 && DateTime.TryParseExact(name.Substring(9, 19), "yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out captured)
                    ? captured.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : name;
            }
        }

        private void Heading(string title, string subtitle, FrameworkElement action = null)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 20) };
            if (action != null)
            {
                action.VerticalAlignment = VerticalAlignment.Center;
                action.Margin = new Thickness(12, 0, 0, 0);
                DockPanel.SetDock(action, Dock.Right);
                row.Children.Add(action);
            }
            var text = new StackPanel();
            text.Children.Add(Text(title, 31, Ink, true));
            LabelIn(text, subtitle, 13, Muted, new Thickness(0, 5, 0, 0));
            row.Children.Add(text);
            content.Children.Add(row);
        }

        private void Pair(Border left, Border right)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.75, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 238 });
            Grid.SetColumn(right, 2);
            grid.Children.Add(left);
            grid.Children.Add(right);
            content.Children.Add(grid);
        }

        private void AddNote(string message)
        {
            var text = Text(message, 13, BlueInk);
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            content.Children.Add(Card(text, Pale, 11));
        }

        private static Grid Gauge(double? used)
        {
            const double center = 70;
            const double radius = 61;
            var grid = new Grid { Width = 140, Height = 140, VerticalAlignment = VerticalAlignment.Center };
            grid.Children.Add(new Ellipse { Width = radius * 2, Height = radius * 2, StrokeThickness = 9, Stroke = BrushOf("#426CAB") });
            if (used.GetValueOrDefault() >= 99.95)
                grid.Children.Add(new Ellipse { Width = radius * 2, Height = radius * 2, StrokeThickness = 9, Stroke = BrushOf("#91B9FF") });
            else if (used.GetValueOrDefault() > 0)
            {
                var angle = used.Value / 100 * 2 * Math.PI;
                var figure = new PathFigure { StartPoint = new Point(center, center - radius) };
                figure.Segments.Add(new ArcSegment(new Point(center + radius * Math.Sin(angle), center - radius * Math.Cos(angle)),
                    new Size(radius, radius), 0, used.Value > 50, SweepDirection.Clockwise, true));
                var geometry = new PathGeometry(); geometry.Figures.Add(figure);
                grid.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = geometry, Stroke = BrushOf("#91B9FF"), StrokeThickness = 9,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
                });
            }
            var text = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Text(used.HasValue ? used.Value.ToString("0") + "%" : "—", 32, White, true));
            text.Children.Add(Text("已使用", 12, BrushOf("#CCDCFC")));
            foreach (TextBlock line in text.Children) line.TextAlignment = TextAlignment.Center;
            grid.Children.Add(text);
            return grid;
        }

        private static void BarRow(StackPanel parent, string label, string size, double percentage)
        {
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 2) };
            var right = Text(size, 11, Muted);
            DockPanel.SetDock(right, Dock.Right);
            line.Children.Add(right);
            line.Children.Add(Text(label, 12, Ink, true));
            parent.Children.Add(line);
            parent.Children.Add(new ProgressBar
            {
                Minimum = 0, Maximum = 100, Value = Math.Max(0, Math.Min(100, percentage)), Height = 6,
                Background = BrushOf("#EAF0F8"), Foreground = Blue, BorderThickness = new Thickness(0), IsHitTestVisible = false
            });
        }

        private Button Button(string label, Action action, string style = "Action", bool primary = false, bool available = true)
        {
            var button = new Button { Content = label, Style = (Style)window.FindResource(style), IsEnabled = available && action != null };
            if (style != "Nav") button.Margin = new Thickness(0, 0, 7, 0);
            if (primary) { button.Background = Blue; button.BorderBrush = Blue; button.Foreground = White; }
            if (action != null) button.Click += (sender, args) => action();
            return button;
        }

        private static Border Card(UIElement child, Brush background = null, double padding = 18)
        {
            return new Border
            {
                Background = background ?? White, BorderBrush = Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(15), Padding = new Thickness(padding), Margin = new Thickness(0, 0, 0, 15), Child = child
            };
        }

        private static StackPanel WithLabel(string label, FrameworkElement control)
        {
            var group = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            LabelIn(group, label, 12, Muted, new Thickness(0, 0, 0, 5));
            group.Children.Add(control);
            return group;
        }

        private static Border DetailRow(UIElement leading, FrameworkElement center, FrameworkElement trailing)
        {
            var line = new DockPanel();
            trailing.VerticalAlignment = VerticalAlignment.Center;
            trailing.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(trailing, Dock.Right);
            line.Children.Add(trailing);
            if (leading != null) { DockPanel.SetDock(leading, Dock.Left); line.Children.Add(leading); }
            line.Children.Add(center);
            return new Border { Child = line, BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 9, 0, 9) };
        }

        private static DataGrid Table(System.Collections.IEnumerable items, params string[] columns)
        {
            var grid = new DataGrid { ItemsSource = items, MaxHeight = 412 };
            for (int i = 0; i < columns.Length; i += 2)
            {
                bool size = columns[i + 1] == "Size";
                bool count = columns[i + 1] == "Count";
                bool path = columns[i + 1] == "Path" || columns[i + 1] == "Location";
                var binding = new Binding(columns[i + 1]) { Mode = BindingMode.OneWay };
                if (count) binding.StringFormat = "N0";
                var cells = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
                if (size)
                    cells.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding("ExactSize")));
                else if (path)
                    cells.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(columns[i + 1])));
                grid.Columns.Add(new DataGridTextColumn
                {
                    Header = columns[i], Binding = binding, ElementStyle = size || path ? cells : DataGridTextColumn.DefaultElementStyle,
                    SortMemberPath = size ? "Bytes" : columns[i + 1],
                    Width = size || count ? new DataGridLength(100) : new DataGridLength(path ? 2 : 1, DataGridLengthUnitType.Star)
                });
            }
            return grid;
        }

        private static ListBox List(IEnumerable<string> lines, double height)
        {
            var box = new ListBox { ItemsSource = lines, MaxHeight = height, Margin = new Thickness(0, 6, 0, 0), BorderBrush = Line, FontSize = 12 };
            ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
            return box;
        }

        private static Border Pill(string label, string background, string foreground)
        {
            return new Border { Child = Text(label, 11, BrushOf(foreground), true), Background = BrushOf(background),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Left };
        }

        private static WrapPanel Actions() { return new WrapPanel { Margin = new Thickness(0, 12, 0, 0) }; }

        private static TextBlock Text(string text, double size, Brush brush, bool bold = false)
        {
            return new TextBlock { Text = text, FontSize = size, Foreground = brush, TextWrapping = TextWrapping.Wrap,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        }

        private static void LabelIn(Panel panel, string text, double size, Brush brush, Thickness margin, bool bold = false)
        {
            var element = Text(text, size, brush, bold);
            element.Margin = margin;
            panel.Children.Add(element);
        }

        private static Color ColorOf(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }
        private static Brush BrushOf(string hex) { var brush = new SolidColorBrush(ColorOf(hex)); brush.Freeze(); return brush; }
    }
}
