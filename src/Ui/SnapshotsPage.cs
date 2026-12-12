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
        private List<string> differences;

        private void Snapshots()
        {
            var actions = new WrapPanel();
            actions.Children.Add(ui.Button(captureOperation == null ? "记录当前环境" : "正在记录环境…", Capture, primary: true, available: captureOperation == null));
            actions.Children.Add(ui.Button("打开快照目录", () =>
            {
                try { Process.Start("explorer.exe", "\"" + store.Folder + "\""); }
                catch (Exception ex) { MessageBox.Show(window, ex.Message, "无法打开快照目录"); }
            }, available: Directory.Exists(store.Folder)));
            Heading("环境快照", "记录系统、硬件、磁盘分区和已登记的桌面软件。快照保存在程序旁的 data 文件夹。", actions);
            if (!String.IsNullOrEmpty(snapshotStatus)) AddNote(snapshotStatus);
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
            differences = null;
        }

        private void RenderComparison(StackPanel panel)
        {
            panel.Children.Clear();
            if (!String.IsNullOrEmpty(comparisonStatus))
                panel.Children.Add(ui.Card(ui.Text(comparisonStatus, 13, ui.BlueInk), notice: true));
            if (differences != null)
            {
                var changes = new StackPanel();
                changes.Children.Add(ui.Text("对比结果 · " + differences.Count + " 项变化", 17, ui.Ink, true));
                if (differences.Count != 0) changes.Children.Add(ui.List(differences, 200));
                panel.Children.Add(ui.Card(changes));
            }
        }

        private void RenderSnapshot(Snapshot snapshot)
        {
            var system = new StackPanel();
            system.Children.Add(ui.Text("系统与硬件", 17, ui.Ink, true));
            ui.LabelIn(system, snapshot.Windows + " · " + SnapshotStore.Known(snapshot.Build) + " · " + snapshot.Architecture, 14, ui.Ink, new Thickness(0, 8, 0, 0));
            system.Children.Add(ui.Text("处理器  " + SnapshotStore.Known(snapshot.Cpu), 13, ui.Muted));
            system.Children.Add(ui.Text("物理内存  " + (snapshot.MemoryBytes == 0 ? "未知" : Units.Size(snapshot.MemoryBytes)), 13, ui.Muted));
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

    }
}
