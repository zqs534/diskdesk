using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private readonly SnapshotStore store;
        private CancellationTokenSource captureOperation;
        private string snapshotStatus = "";
        private string activeSnapshotPath;
        private string baselinePath;
        private Snapshot activeSnapshot;
        private string comparisonStatus = "";
        private SnapshotDiff comparisonDiff;
        private bool captureWithQuickDirectories;

        private void Snapshots()
        {
            var actions = new WrapPanel();
            actions.Children.Add(ui.Button(captureOperation == null ? "记录当前环境" : "正在记录环境…", Capture, primary: true, available: captureOperation == null));
            actions.Children.Add(ui.Button("打开快照目录", () =>
            {
                try { OpenExplorer(store.Folder); }
                catch (Exception ex) { MessageBox.Show(window, ex.Message, "无法打开快照目录"); }
            }, available: Directory.Exists(store.Folder)));
            Heading("环境快照", "记录系统、硬件、磁盘分区和已登记的桌面软件。快照目录为 " + store.Folder, actions);
            if (!String.IsNullOrEmpty(snapshotStatus)) AddNote(snapshotStatus);

            var captureOption = new StackPanel();
            var hasReusableTree = SnapshotStore.CanReuseScan(lastDriveScan, scanDrive);
            if (hasReusableTree)
            {
                captureOption.Children.Add(ui.Text("保存快照时将直接复用当前已完成的「" + lastDriveScan.Root + "」"
                    + lastDriveScan.Mode + "目录摘要（前 3 层、≥ 10 MiB 的 Top 200 目录），无需重复扫描。", 13, ui.BlueInk));
            }
            else
            {
                var box = new CheckBox
                {
                    Content = ScanIsSystem
                        ? "未扫描时同步采集" + ScanDriveName + "快速目录摘要（前 3 层 ≥ 10 MiB 目录，用于后续空间增量追踪）"
                        : "未扫描时同步采集" + ScanDriveName + "目录摘要（前 3 层 ≥ 10 MiB 目录，用于后续空间增量追踪）",
                    IsChecked = captureWithQuickDirectories,
                    IsEnabled = captureOperation == null,
                    FontSize = 13,
                    Foreground = ui.Ink
                };
                box.Checked += (sender, args) => { captureWithQuickDirectories = true; };
                box.Unchecked += (sender, args) => { captureWithQuickDirectories = false; };
                captureOption.Children.Add(box);
            }
            content.Children.Add(ui.Card(captureOption));

            var files = SnapshotFiles();
            if (files.Length == 0)
            {
                content.Children.Add(ui.Card(ui.Text("暂无快照。点击「记录当前环境」保存第一份记录。", 14, ui.Muted)));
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
            var compare = ui.Button("对比两份快照", () =>
            {
                var item = baseline.SelectedItem as SnapshotChoice;
                if (item == null || activeSnapshot == null) return;
                baselinePath = item.Path;
                ResetComparison();
                try
                {
                    var old = store.Load(item.Path);
                    comparisonDiff = old.CapturedAt <= activeSnapshot.CapturedAt
                        ? SnapshotStore.CompareDetailed(old, activeSnapshot)
                        : SnapshotStore.CompareDetailed(activeSnapshot, old);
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
            controls.Children.Add(ui.WithLabel("当前查看", active));
            controls.Children.Add(ui.WithLabel("对比基准", baseline));
            compare.VerticalAlignment = VerticalAlignment.Bottom;
            controls.Children.Add(compare);
            selectors.Children.Add(controls);
            content.Children.Add(ui.Card(selectors));
            content.Children.Add(comparison);
            RenderComparison(comparison);
            if (activeSnapshot != null) RenderSnapshot(activeSnapshot);
        }

        private void ResetComparison()
        {
            comparisonStatus = "";
            comparisonDiff = null;
        }

        private void RenderComparison(StackPanel panel)
        {
            panel.Children.Clear();
            if (!String.IsNullOrEmpty(comparisonStatus))
                panel.Children.Add(ui.Card(ui.Text(comparisonStatus, 13, ui.BlueInk), notice: true));
            if (comparisonDiff == null) return;

            var changes = new StackPanel();
            changes.Children.Add(ui.Text("对比结果 · " + comparisonDiff.AllChanges.Count + " 项变化", 17, ui.Ink, true));
            ui.LabelIn(changes, "卷容量变化 " + comparisonDiff.VolumeChanges.Count + " 项 · 软件增删与变更 "
                + comparisonDiff.AppChanges.Count + " 项 · 系统/分区变化 " + comparisonDiff.GeneralChanges.Count + " 项",
                12, ui.Muted, new Thickness(0, 4, 0, 6));
            if (comparisonDiff.AllChanges.Count != 0) changes.Children.Add(ui.List(comparisonDiff.AllChanges, 200));
            panel.Children.Add(ui.Card(changes));

            var tracking = new StackPanel();
            tracking.Children.Add(ui.Text("空间增量追踪", 17, ui.Ink, true));
            if (!comparisonDiff.HasDirectorySummaries)
            {
                ui.LabelIn(tracking, comparisonDiff.DirectoryNotice ?? "旧版快照不含目录摘要，仅展示卷与软件差异。",
                    13, ui.Muted, new Thickness(0, 6, 0, 0));
                panel.Children.Add(ui.Card(tracking));
                return;
            }

            var headerText = "目标位置  " + (String.IsNullOrEmpty(comparisonDiff.DirectoryRoot) ? "系统盘" : comparisonDiff.DirectoryRoot)
                + " · 体积暴涨 " + comparisonDiff.SurgingDirectories.Count
                + " 项 · 新进入前 200 " + comparisonDiff.AddedLargeDirectories.Count
                + " 项 · 明显缩减 " + comparisonDiff.ShrunkDirectories.Count
                + " 项 · 移出前 200 " + comparisonDiff.ExitedLargeDirectories.Count + " 项";
            ui.LabelIn(tracking, headerText, 13, ui.Muted, new Thickness(0, 4, 0, 0));
            ui.LabelIn(tracking, "统计口径：快照仅记录前 3 层、体积 ≥ 10 MiB 的 Top 200 目录。仅对前后同时收录的目录计算精确净变化；单侧收录目录标注为「新进入前 200」或「移出前 200」，排名下降、低于门槛、扫描范围变化或删除都可能导致未收录。",
                12, ui.Muted, new Thickness(0, 4, 0, 0));
            if (!String.IsNullOrEmpty(comparisonDiff.DirectoryNotice))
                ui.LabelIn(tracking, comparisonDiff.DirectoryNotice, 12, ui.BlueInk, new Thickness(0, 4, 0, 0));

            if (comparisonDiff.SurgingDirectories.Count == 0 &&
                comparisonDiff.AddedLargeDirectories.Count == 0 &&
                comparisonDiff.ShrunkDirectories.Count == 0 &&
                comparisonDiff.ExitedLargeDirectories.Count == 0)
            {
                ui.LabelIn(tracking, "两份快照记录的大目录（前 3 层 ≥ 10 MiB）未发现体积增减变化。", 13, ui.Muted, new Thickness(0, 8, 0, 0));
                panel.Children.Add(ui.Card(tracking));
                return;
            }

            AddDeltaGroup(tracking, "体积暴涨 TOP 目录", comparisonDiff.SurgingDirectories);
            AddDeltaGroup(tracking, "新进入前 200 目录（原体积未收录/低于门槛）", comparisonDiff.AddedLargeDirectories);
            AddDeltaGroup(tracking, "明显缩减目录", comparisonDiff.ShrunkDirectories);
            AddDeltaGroup(tracking, "移出前 200 目录（本次未收录）", comparisonDiff.ExitedLargeDirectories);
            panel.Children.Add(ui.Card(tracking));
        }

        private void AddDeltaGroup(StackPanel parent, string title, List<DirectoryDelta> items)
        {
            if (items == null || items.Count == 0) return;
            const int maxRows = 20;
            var shown = items.Take(maxRows).ToList();
            ui.LabelIn(parent, title + (items.Count > maxRows ? "（显示前 " + maxRows + " / 共 " + items.Count + " 项）" : "（" + items.Count + " 项）"),
                14, ui.Ink, new Thickness(0, 12, 0, 6), true);
            var grid = ui.Table(shown, "目录路径", "Path", "原体积", "BeforeSize", "现体积", "AfterSize", "净变化", "SignedDelta");
            grid.MaxHeight = 220;
            parent.Children.Add(grid);
            var open = ui.Button("打开所选目录", () =>
            {
                var selected = grid.SelectedItem as DirectoryDelta;
                if (selected == null) return;
                if (!Directory.Exists(selected.Path))
                {
                    MessageBox.Show(window, "目录当前已不存在或已被移动：\n" + selected.Path, "无法打开目录",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                OpenFolderPath(selected.Path);
            }, available: false);
            grid.SelectionChanged += (sender, args) => open.IsEnabled = grid.SelectedItem != null;
            var actions = ui.Actions();
            actions.Children.Add(open);
            parent.Children.Add(actions);
        }

        private void RenderSnapshot(Snapshot snapshot)
        {
            var system = new StackPanel();
            system.Children.Add(ui.Text("系统与硬件", 17, ui.Ink, true));
            ui.LabelIn(system, snapshot.Windows + " · " + SnapshotStore.Known(snapshot.Build) + " · " + snapshot.Architecture, 14, ui.Ink, new Thickness(0, 8, 0, 0));
            system.Children.Add(ui.Text("处理器  " + SnapshotStore.Known(snapshot.Cpu), 13, ui.Muted));
            system.Children.Add(ui.Text("物理内存  " + (snapshot.MemoryBytes == 0 ? "未知" : Units.Size(snapshot.MemoryBytes)), 13, ui.Muted));
            if (snapshot.Directories != null)
            {
                system.Children.Add(ui.Text("目录摘要  " + (String.IsNullOrEmpty(snapshot.DirectoryRoot) ? "本机" : snapshot.DirectoryRoot)
                    + "（" + (String.IsNullOrEmpty(snapshot.DirectoryScanMode) ? "目录扫描" : snapshot.DirectoryScanMode) + " · "
                    + snapshot.Directories.Count + " 个 ≥ 10 MiB 目录）", 13, ui.Muted));
            }
            else
            {
                system.Children.Add(ui.Text("目录摘要  未采集（旧版快照或记录时未包含目录扫描）", 13, ui.Muted));
            }
            foreach (var note in snapshot.Notes) ui.LabelIn(system, note, 12, ui.Muted, new Thickness(0, 4, 0, 0));
            var logical = new StackPanel();
            logical.Children.Add(ui.Text("卷容量", 17, ui.Ink, true));
            foreach (var volume in snapshot.Volumes) ui.BarRow(logical, volume.Root + " " + volume.Format, volume.Summary, volume.UsedPercent);
            Pair(ui.Card(system), ui.Card(logical));
            var disks = new StackPanel();
            disks.Children.Add(ui.Text("物理磁盘与分区", 17, ui.Ink, true));
            foreach (var disk in snapshot.Disks)
            {
                ui.LabelIn(disks, "磁盘 " + disk.Index + " · " + disk.Model + (disk.Bytes > 0 ? " · " + Units.Size(disk.Bytes) : ""), 14, ui.Ink, new Thickness(0, 8, 0, 2), true);
                foreach (var partition in disk.Partitions)
                    disks.Children.Add(ui.Text("分区 " + partition.Index + "   " + (String.IsNullOrEmpty(partition.Letters) ? "无盘符" : partition.Letters) + "   ·   " + Units.Size(partition.Bytes) + "   ·   " + partition.Type, 13, ui.Muted));
            }
            if (snapshot.Disks.Count == 0) disks.Children.Add(ui.Text("未读取到物理磁盘信息。", 13, ui.Muted));
            content.Children.Add(ui.Card(disks));
            var apps = new StackPanel();
            apps.Children.Add(ui.Text("已登记桌面软件 · " + snapshot.Apps.Count + " 项", 17, ui.Ink, true));
            ui.LabelIn(apps, "来自 Windows 卸载登记。软件未登记安装位置时显示未知。", 12, ui.Muted, new Thickness(0, 4, 0, 9));
            apps.Children.Add(ui.Table(snapshot.Apps.Select(app => new { app.Name, Version = SnapshotStore.Known(app.Version), Location = SnapshotStore.Known(app.Location), Publisher = SnapshotStore.Known(app.Publisher) }),
                "软件", "Name", "版本", "Version", "发布者", "Publisher", "安装路径", "Location"));
            content.Children.Add(ui.Card(apps));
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
            var reusableScan = SnapshotStore.CanReuseScan(lastDriveScan, scanDrive) ? lastDriveScan : null;
            var collectOnDemand = captureWithQuickDirectories;
            var targetDrive = scanDrive;
            try
            {
                var captured = await Task.Run(() =>
                {
                    var snapshot = Inventory.Capture(operation.Token, reusableScan, collectOnDemand, targetDrive, scanner);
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

    }
}
