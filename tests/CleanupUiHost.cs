using System;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml;
using DiskDesk;

internal static class CleanupUiHost
{
    [STAThread]
    private static void Main(string[] args)
    {
        var root = Path.GetFullPath(args[0]);
        if (!String.Equals(Path.GetDirectoryName(root), Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(root).StartsWith("DiskDeskLive-", StringComparison.Ordinal))
            throw new InvalidOperationException("The UI test requires its own temporary fixture directory.");
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        using (var stream = typeof(CleanupUiHost).Assembly.GetManifestResourceStream("DiskDesk.Window.xaml"))
        using (var reader = XmlReader.Create(stream))
        {
            var window = (Window)XamlReader.Load(reader);
            var scanner = new DiskScanner();
            var sources = new[]
            {
                new CleanupSource("fixtureA", "待选测试目录", Path.Combine(root, "CandidateA")),
                new CleanupSource("fixtureB", "不选测试目录", Path.Combine(root, "CandidateB"))
            };
            int diagnosticRuns = 0;
            var nextDriveStarted = new ManualResetEventSlim();
            var workspace = new Workspace(window, Path.Combine(root, "data", "snapshots"), scanner,
                drive => new CleanupEngine(scanner, drive, sources, false, Path.Combine(root, "FakeLocalAppData"), name => false), token =>
            {
                token.ThrowIfCancellationRequested();
                return new[]
                {
                    new InstalledApp { Key = "CurrentUser|win32-test", Name = "测试 Win32 软件", Version = "1.0", Location = Path.Combine(root, "Win32 Installed") }
                };
            }, new Win32Migration(Path.Combine(root, "data", "win32-migrations"), root, path => { }),
            (drive, token, progress) =>
            {
                // Hold the first worker past cancellation until the new drive starts.
                if (Interlocked.Increment(ref diagnosticRuns) == 1)
                {
                    progress("等待切换测试盘");
                    if (!nextDriveStarted.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("切盘时未取消旧诊断。");
                }
                nextDriveStarted.Set();
                var result = new SpaceDiagnosticsReport { VolumeRoot = drive, CompletedAt = DateTime.Now };
                result.Items.Add(new SpaceHogItem
                {
                    Name = "测试诊断 " + drive, Path = root, IsDirectory = true, CategoryLabel = "测试",
                    BadgeTheme = "BadgeInfo", Advice = "模拟诊断"
                });
                return result;
            });
            if (args.Length == 2 && (args[1] == "--navigation" || args[1] == "--treemap" || args[1] == "--vhdx" || args[1] == "--packages" || args[1] == "--trends" || args[1] == "--tree" ||
                args[1] == "--p2-ui" || args[1] == "--duplicate-scope"))
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                try
                {
                    if (args[1] == "--treemap") workspace.CheckSpaceMap(root);
                    else if (args[1] == "--vhdx") workspace.CheckVirtualDisk(root);
                    else if (args[1] == "--packages") workspace.CheckPackageCache(root);
                    else if (args[1] == "--trends") workspace.CheckHistory(root);
                    else if (args[1] == "--tree") workspace.CheckTreeSearch(root);
                    else if (args[1] == "--p2-ui") workspace.CheckP2Ui(root);
                    else if (args[1] == "--duplicate-scope") workspace.CheckDuplicateScope(root);
                    else workspace.CheckNavigation(root);
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(root, "failure.txt"), ex.ToString());
                    Environment.ExitCode = 1;
                }
                return;
            }
            app.Run(window);
        }
    }
}

namespace DiskDesk
{
    internal sealed partial class Workspace
    {
        private static System.Collections.Generic.IEnumerable<T> FixtureControls<T>(DependencyObject parent) where T : DependencyObject
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                if (child is T) yield return (T)child;
                foreach (var nested in FixtureControls<T>(child)) yield return nested;
            }
        }

        private Button FixtureButton(string label)
        {
            return FixtureControls<Button>(content).Single(b => Object.Equals(b.Content, label));
        }

        private void ClickFixtureButton(string label)
        {
            var button = FixtureButton(label);
            if (!button.IsEnabled) throw new Exception("Disabled: " + label);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        internal void CheckVirtualDisk(string root)
        {
            volumes.Add(new VolumeInfo { Root = scanDrive, Total = 100, Free = 50 });
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, @"Docker\wsl\data")).FullName, "ext4.vhdx");
            File.WriteAllBytes(path, new byte[8192]);
            diagnosticsReport = SpaceDiagnostics.Inspect(root, new SpaceDiagnosticPaths { LocalAppData = root }, CancellationToken.None);
            Show(AnalysisPage, "空间大户");
            if (!FixtureControls<TextBlock>(content).Any(t => t.Text.Contains("宿主机已分配") && t.Text.Contains("逻辑大小")) ||
                !FixtureControls<TextBlock>(content).Any(t => t.Text.Contains("Optimize-VHD") && t.Text.Contains("-Confirm")))
                throw new Exception("Missing allocation or compact command.");
            File.WriteAllBytes(path, new byte[8193]);
            ClickFixtureButton("复制压缩命令");
            if (!diagnosticsNotice.Contains("未复制")) throw new Exception("Stale disk copied a command.");
        }

        internal void CheckSpaceMap(string root)
        {
            volumes.Add(new VolumeInfo { Root = scanDrive, Total = 100, Free = 50 });
            Show(AnalysisPage, "空间地图");
            if (FixtureControls<SpaceMapView>(content).Any()) throw new Exception("Unexpected pre-scan map.");
            var folder = Directory.CreateDirectory(Path.Combine(root, "map-child")).FullName;
            File.WriteAllBytes(Path.Combine(folder, "archive.zip"), new byte[256]);
            File.WriteAllBytes(Path.Combine(root, "test.mp4"), new byte[128]);
            current = lastDriveScan = scanner.Scan(root, null, CancellationToken.None, null);
            ClickFixtureButton("空间地图");
            var view = FixtureControls<SpaceMapView>(content).Single();
            view.Measure(new Size(720, 360));
            view.Arrange(new Rect(0, 0, 720, 360));
            if (view.Tiles.Count != 2 || view.ByType || System.Windows.Media.VisualTreeHelper.GetChildrenCount(view) != 2 ||
                !(System.Windows.Media.VisualTreeHelper.GetChild(view, 0) is System.Windows.Media.DrawingVisual))
                throw new Exception("Map must use a bounded DrawingVisual tree.");
            var point = new Point(10, 10);
            view.HoverAt(point);
            if (!view.ToolTip.ToString().Contains(folder) || !view.ToolTip.ToString().Contains("%"))
                throw new Exception("No path/percentage on hover.");
            var probe = new SpaceMapView(treeNode, true, null, (path, select) =>
            {
                if (path != folder || !select) throw new Exception("Wrong Explorer target.");
                folder = null;
            }, hint => { });
            probe.Measure(new Size(720, 360));
            probe.Arrange(new Rect(0, 0, 720, 360));
            probe.Activate(point, true);
            if (folder != null) throw new Exception("Missing context action.");
            view.Activate(point, false);
            if (treeNode.Name != "map-child") throw new Exception("Map did not drill into a leaf.");
            ClickFixtureButton("按类型着色");
            view = FixtureControls<SpaceMapView>(content).Single();
            view.Measure(new Size(300, 360));
            view.Arrange(new Rect(0, 0, 300, 360));
            if (!view.ByType || view.Tiles.Single().Category != LargeFileClassifier.ArchivesAndImages)
                throw new Exception("Type switch lost directory.");
            ClickFixtureButton(current.Tree.Name);
            if (treeNode != current.Tree) throw new Exception("Breadcrumb did not return.");
            ClickFixtureButton("查看目录明细");
            if (tab != "目录占用") throw new Exception("Map details navigation.");
        }

        private static void PumpUntil(Func<bool> done)
        {
            var until = DateTime.UtcNow.AddSeconds(15);
            while (!done() && DateTime.UtcNow < until)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            if (!done()) throw new TimeoutException("UI operation did not finish.");
        }

        internal void CheckPackageCache(string root)
        {
            volumes.Add(new VolumeInfo { Root = scanDrive, Total = 100, Free = 50 });
            var folder = Directory.CreateDirectory(Path.Combine(root, @"Yarn\Cache")).FullName;
            string file = Path.Combine(folder, "cache.bin");
            File.WriteAllBytes(file, new byte[1024]);
            diagnosticsReport = SpaceDiagnostics.Inspect(root, new SpaceDiagnosticPaths { LocalAppData = root }, CancellationToken.None);
            Show(AnalysisPage, "包管理器缓存");
            var check = FixtureControls<CheckBox>(content).Single(c => Object.Equals(c.ToolTip, folder));
            if (check.IsChecked != false || FixtureButton("安全预览所选缓存").IsEnabled) throw new Exception("Unsafe default.");
            check.IsChecked = true;
            ClickFixtureButton("安全预览所选缓存");
            PumpUntil(() => diagnosticsOperation == null);
            if (!FixtureButton("复制清理命令").IsEnabled || !File.Exists(file) ||
                !FixtureControls<TextBlock>(content).Any(t => t.Text == "yarn cache clean") ||
                FixtureControls<Button>(content).Any(b => b.Content.ToString().Contains("删除")))
                throw new Exception("Package preview is incomplete or destructive.");
            ClickFixtureButton("取消全选");
            if (FixtureButton("安全预览所选缓存").IsEnabled || FixtureControls<Button>(content).Any(b => Object.Equals(b.Content, "复制清理命令")))
                throw new Exception("Package preview did not reset.");
        }

        internal void CheckHistory(string root)
        {
            volumes.Add(new VolumeInfo { Root = scanDrive, Total = 100, Free = 50 });
            for (int i = 0; i < 3; i++)
            {
                var snap = new Snapshot
                {
                    CapturedAt = new DateTime(2026, 3, i + 1, 0, 0, 0, DateTimeKind.Utc),
                    Volumes = { new VolumeInfo { Root = scanDrive, Total = 1024, Free = 500 - i } },
                    DirectoryRoot = scanDrive, DirectoryScanMode = "quick",
                    Directories = new System.Collections.Generic.List<DirectorySummary>
                    {
                        new DirectorySummary { Path = scanDrive + "Example", Bytes = 30 + i }
                    }
                };
                store.Save(snap);
            }
            File.WriteAllText(Path.Combine(store.Folder, "snapshot-z.json"), "broken");
            Show("环境快照");
            PumpUntil(() => historyOperation == null);
            if (headerSubtitle == null || !headerSubtitle.Text.Contains(store.Folder))
                throw new Exception("The snapshot page must show the configured snapshot folder.");
            var chart = FixtureControls<CapacityChart>(content).Single();
            chart.Measure(new Size(420, 190));
            chart.Arrange(new Rect(0, 0, 420, 190));
            if (chart.HintAt(0) == null || !chart.HintAt(0).Contains("524 B") || !chart.HintAt(420).Contains("526 B") ||
                history.Skipped != 1 || activeSnapshot == null || activeSnapshot.CapturedAt.Day != 3 ||
                !FixtureControls<TextBlock>(content).Any(t => t.Text == SnapshotHistory.GrowthTitle))
                throw new Exception("History trend, tooltip, fallback or Top 5 missing.");
            var data = BuildDiagnosticReportData();
            if (data.SnapshotDiff == null || data.History.Samples.Count != 3 || data.SnapshotLoadWarning == null)
                throw new Exception("Report lost valid older snapshots.");
        }

        internal void CheckTreeSearch(string root)
        {
            volumes.Add(new VolumeInfo { Root = scanDrive, Total = 100, Free = 50 });
            var model = new DirectoryNode { Name = "top", Path = root };
            string longPath = root + "\\" + new String('p', 280);
            for (int i = 0; i < 100003; i++)
            {
                var node = new DirectoryNode { Name = i == 0 ? "unique" : "folder" + i, Path = i == 0 ? longPath : root + "\\" + i,
                    Parent = model, TotalBytes = 100003 - i, TotalFileCount = 1, SelfBytes = 100003 - i, SelfFileCount = 1 };
                model.AddChild(node);
                model.TotalBytes += node.TotalBytes;
            }
            current = lastDriveScan = new ScanResult { Root = root, Tree = model };
            Show(AnalysisPage, "目录占用");
            Func<int> rowCount = () => FixtureControls<Button>(content).Count(b => Object.Equals(b.Content, "进入下级目录"));
            if (rowCount() != TreePageSize || !FixtureControls<TextBlock>(content).Any(t => Object.Equals(t.ToolTip, longPath)))
                throw new Exception("Page bound or full tooltip missing.");
            ClickFixtureButton("下一页");
            if (rowCount() != TreePageSize || !FixtureButton("上一页").IsEnabled) throw new Exception("Rows accumulate across pages.");
            ClickFixtureButton("上一页");
            content.Measure(new Size(620, Double.PositiveInfinity));
            content.Arrange(new Rect(0, 0, 620, content.DesiredSize.Height));
            if (treeSearchBox.ActualWidth > 620 || treeSearchBox.ActualWidth <= 0) throw new Exception("Narrow layout failed.");
            treeSearchBox.Text = "folder";
            treeSearchBox.Text = "none-found";
            PumpUntil(() => treeQuery == null);
            if (rowCount() != 0 || !FixtureControls<TextBlock>(content).Any(t => t.Text.StartsWith("未找到匹配目录")))
                throw new Exception("Stale query or no empty state.");
            treeSearchBox.Text = "UNIQUE";
            PumpUntil(() => treeQuery == null);
            if (rowCount() != 1 || !TreeShortcut(System.Windows.Input.Key.F, System.Windows.Input.ModifierKeys.Control) ||
                treeSearchBox.SelectedText != "UNIQUE") throw new Exception("Ctrl+F did not focus/select search.");
            if (!TreeShortcut(System.Windows.Input.Key.Escape, System.Windows.Input.ModifierKeys.None) || treeSearchBox.Text != "" ||
                rowCount() != TreePageSize) throw new Exception("Esc did not clear search.");
            treeSearchBox.Text = "UNIQUE";
            PumpUntil(() => treeQuery == null);
            ClickFixtureButton("进入下级目录");
            if (treeNode.Name != "unique" || !TreeShortcut(System.Windows.Input.Key.Escape, System.Windows.Input.ModifierKeys.None) ||
                treeNode != model) throw new Exception("Leaf navigation or Esc up failed.");
            treeSearchBox.Text = "pending";
            ClickFixtureButton("空间地图");
            if (treeQuery != null || treeSearchBox != null) throw new Exception("Detached search retained.");
        }

        internal void CheckNavigation(string root)
        {
            volumes.Add(new VolumeInfo { Root = scanDrive, Total = 100, Free = 50 });
            Func<bool> enabled = () => FixtureControls<Button>(content)
                .Single(b => Object.Equals(b.Content, "扫描 " + ScanDriveName)).IsEnabled;
            foreach (var artifacts in new[] { true, false })
            {
                page = artifacts ? "构建产物" : "重复文件";
                artifactRoot = duplicateRoot = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
                if (artifacts) StartArtifactScan(); else StartDuplicateScan();
                Show("总览");
                if (enabled()) throw new Exception("Expected a pending scan.");
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!NativeIdle && DateTime.UtcNow < deadline)
                {
                    var frame = new DispatcherFrame();
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                        new Action(() => frame.Continue = false));
                    Dispatcher.PushFrame(frame);
                }
                if (!enabled()) throw new Exception("Overview did not recover after background task.");
            }
        }

        internal void CheckDuplicateScope(string root)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
            foreach (var name in new[] { "a.bin", "b.bin" })
                File.WriteAllBytes(Path.Combine(dir, name), new byte[1048576]);
            page = "重复文件";
            foreach (bool changePath in new[] { true, false })
            {
                duplicateRoot = dir;
                duplicateScan = DuplicateFinder.Scan(dir, duplicateMinBytes, CancellationToken.None, null,
                    new DuplicatePathEnvironment { BlockGenericUsersAppData = false });
                DuplicateFinder.ApplySmartSelection(duplicateScan, true);
                var selected = duplicateScan.Groups.Single().Entries.Where(e => e.Selected);
                duplicateDryRun = DuplicateFinder.DryRun(DuplicateFinder.Prepare(duplicateScan, selected), CancellationToken.None);
                Render();
                Func<bool> canDelete = () => FixtureControls<Button>(content)
                    .Any(b => Object.Equals(b.Content, "确认删除所选副本") && b.IsEnabled);
                if (!canDelete()) throw new Exception("Fixture did not start with an enabled delete button.");
                if (changePath) FixtureControls<TextBox>(content).Single(x => x.Text == dir).Text = root;
                else FixtureControls<ComboBox>(content).First().SelectedIndex = 2;
                if (duplicateScan != null || duplicateDryRun != null || canDelete())
                    throw new Exception("Stale duplicate selection after changing scan scope.");
            }
        }

        internal void CheckP2Ui(string root)
        {
            // BUG-11: InvalidateDriveScanCache clears matching drive scan and marks it Stale; leaves other drives intact.
            var cScan = new ScanResult
            {
                Root = @"C:\",
                Mode = "快速扫描",
                Tree = new DirectoryNode { Name = @"C:\", Path = @"C:\", TotalBytes = 1024 }
            };
            lastDriveScan = cScan;
            InvalidateDriveScanCache(@"D:\");
            if (lastDriveScan != cScan || cScan.Stale || !SnapshotStore.CanReuseScan(lastDriveScan, @"C:\"))
                throw new Exception("BUG-11: Unrelated drive invalidation must keep C: scan reusable.");
            InvalidateDriveScanCache(@"c:/");
            if (lastDriveScan != null || !cScan.Stale || SnapshotStore.CanReuseScan(cScan, @"C:\"))
                throw new Exception("BUG-11: Matching drive invalidation must mark scan Stale and clear cache.");

            // BUG-20: ResolveActiveScanDrive unit assertions.
            var volList = new[]
            {
                new VolumeInfo { Root = @"C:\", Total = 100, Free = 50 },
                new VolumeInfo { Root = @"E:\", Total = 200, Free = 120 }
            };
            if (!String.Equals(ResolveActiveScanDrive(@"E:\", volList, @"C:\"), @"E:\", StringComparison.OrdinalIgnoreCase))
                throw new Exception("BUG-20: Existing scanDrive E: should be retained.");
            if (!String.Equals(ResolveActiveScanDrive(@"D:\", volList, @"C:\"), @"C:\", StringComparison.OrdinalIgnoreCase))
                throw new Exception("BUG-20: Disappeared scanDrive D: should fall back to systemDrive C:.");
            var noSysVols = new[] { new VolumeInfo { Root = @"F:\", Total = 100, Free = 50 } };
            if (!String.Equals(ResolveActiveScanDrive(@"D:\", noSysVols, @"C:\"), @"F:\", StringComparison.OrdinalIgnoreCase))
                throw new Exception("BUG-20: When both scanDrive and systemDrive disappear, fall back to first available volume.");

            // BUG-20: ApplyRefreshedVolumes updates volumes, switches disappeared scanDrive, clears stale caches & report data.
            volumes = new System.Collections.Generic.List<VolumeInfo>
            {
                new VolumeInfo { Root = @"C:\", Total = 100, Free = 50 },
                new VolumeInfo { Root = @"D:\", Total = 200, Free = 80 }
            };
            scanDrive = @"D:\";
            var dScan = new ScanResult
            {
                Root = @"D:\",
                Mode = "完整目录扫描",
                Tree = new DirectoryNode { Name = @"D:\", Path = @"D:\", TotalBytes = 999 }
            };
            current = lastDriveScan = dScan;
            diagnosticsReport = new SpaceDiagnosticsReport { VolumeRoot = @"D:\" };
            ApplyRefreshedVolumes(new System.Collections.Generic.List<VolumeInfo>
            {
                new VolumeInfo { Root = @"C:\", Total = 100, Free = 50 },
                new VolumeInfo { Root = @"E:\", Total = 200, Free = 120 }
            }, false);
            if (!String.Equals(scanDrive, @"C:\", StringComparison.OrdinalIgnoreCase) || !dScan.Stale ||
                lastDriveScan != null || current != null || diagnosticsReport != null ||
                !volumes.Any(v => v.Root == @"E:\"))
                throw new Exception("BUG-20: Drive letter change D:->E: must switch scanDrive and invalidate stale caches.");
            var reportData = BuildDiagnosticReportData();
            if (!String.Equals(reportData.TargetDrive, @"C:\", StringComparison.OrdinalIgnoreCase) ||
                reportData.Scan != null || !reportData.Volumes.Any(v => v.Root == @"E:\"))
                throw new Exception("BUG-20: BuildDiagnosticReportData must reflect refreshed volumes and cleared stale scan.");

            ApplyRefreshedVolumes(new System.Collections.Generic.List<VolumeInfo>
            {
                null, new VolumeInfo(), new VolumeInfo { Root = @"Z:\child" },
                new VolumeInfo { Root = @"F:\", Total = 50, Free = 51 },
                new VolumeInfo { Root = "c:", Total = 100, Free = 40 },
                new VolumeInfo { Root = @"C:\", Total = 200, Free = 80 }
            }, false);
            if (volumes.Count != 1 || ScanVolume == null || ScanVolume.Root != @"C:\" || ScanVolume.Total != 100)
                throw new Exception("Refresh must omit malformed rows and normalize duplicate drive roots.");

            // Explicit invalidateScanCache (resize / new partition) clears cache even when drive letter stays C:.
            var cScan2 = new ScanResult { Root = @"C:\", Mode = "快速扫描", Tree = new DirectoryNode { Name = @"C:\", Path = @"C:\", TotalBytes = 500 } };
            current = lastDriveScan = cScan2;
            ApplyRefreshedVolumes(new System.Collections.Generic.List<VolumeInfo>
            {
                new VolumeInfo { Root = @"C:\", Total = 150, Free = 90 }
            }, true);
            if (!cScan2.Stale || lastDriveScan != null || current != null || volumes.Single().Total != 150)
                throw new Exception("BUG-20: Resize/partition refresh must update volumes and invalidate scan cache.");

            // BUG-19: Background operation completion/failure/cancel while on another page must re-render and restore interactivity.
            // RunWin32Check gates NativeIdle; previously its finally only called Render() when page == "软件迁移".
            foreach (var mode in new[] { "ok", "fail", "cancel" })
            {
                page = "软件迁移";
                var task = RunWin32Check("模拟后台只读操作", async token =>
                {
                    await System.Threading.Tasks.Task.Delay(60, token);
                    if (mode == "fail") throw new InvalidOperationException("模拟失败");
                    if (mode == "cancel") throw new OperationCanceledException(token);
                    return "模拟完成";
                });
                Show("总览");
                if (NativeIdle) throw new Exception("BUG-19 (" + mode + "): Expected NativeIdle == false while Win32 read runs.");
                var scanBtnWhileBusy = FixtureControls<Button>(content).Single(b => Object.Equals(b.Content, "扫描 " + ScanDriveName));
                if (scanBtnWhileBusy.IsEnabled) throw new Exception("BUG-19 (" + mode + "): Overview button should be disabled while busy.");
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!task.IsCompleted && DateTime.UtcNow < deadline)
                {
                    var frame = new DispatcherFrame();
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                        new Action(() => frame.Continue = false));
                    Dispatcher.PushFrame(frame);
                }
                // Let the async continuation run on Dispatcher
                for (int pump = 0; pump < 5; pump++)
                {
                    var frame = new DispatcherFrame();
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                        new Action(() => frame.Continue = false));
                    Dispatcher.PushFrame(frame);
                }
                if (!task.IsCompleted || !NativeIdle) throw new Exception("BUG-19 (" + mode + "): Background check did not finish cleanly.");
                var scanBtn = FixtureControls<Button>(content).Single(b => Object.Equals(b.Content, "扫描 " + ScanDriveName));
                if (!scanBtn.IsEnabled) throw new Exception("BUG-19 (" + mode + "): Overview button not re-enabled after cross-page completion.");
            }

            // NEW-04: Starting a new DryRun invalidates previous valid duplicateDryRun even when Prepare throws.
            var n4Dir = Directory.CreateDirectory(Path.Combine(root, "new04-" + Guid.NewGuid().ToString("N"))).FullName;
            foreach (var name in new[] { "x.bin", "y.bin" })
                File.WriteAllBytes(Path.Combine(n4Dir, name), new byte[1048576]);
            page = "重复文件";
            duplicateRoot = n4Dir;
            duplicateScan = DuplicateFinder.Scan(n4Dir, duplicateMinBytes, CancellationToken.None, null,
                new DuplicatePathEnvironment { BlockGenericUsersAppData = false });
            DuplicateFinder.ApplySmartSelection(duplicateScan, true);
            var n4Sel = duplicateScan.Groups.Single().Entries.Where(e => e.Selected);
            duplicateDryRun = DuplicateFinder.DryRun(DuplicateFinder.Prepare(duplicateScan, n4Sel), CancellationToken.None);
            Render();
            Func<bool> dupDeleteEnabled = () => FixtureControls<Button>(content)
                .Any(b => Object.Equals(b.Content, "确认删除所选副本") && b.IsEnabled);
            if (!dupDeleteEnabled()) throw new Exception("NEW-04: Expected delete button enabled before invalid re-dryrun.");
            foreach (var e in duplicateScan.Groups.Single().Entries) e.Selected = true; // Force Prepare exception
            RunDuplicateDryRun();
            if (duplicateDryRun != null || dupDeleteEnabled())
                throw new Exception("NEW-04: Failing Prepare in new DryRun must clear stale plan and disable delete button.");

            // NEW-07: Negative snapshot JSON in store must degrade SnapshotDiff gracefully without blocking report export.
            var snapDir = Directory.CreateDirectory(Path.Combine(root, "data", "snapshots")).FullName;
            var okSnap = new Snapshot { CapturedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), Windows = "Windows 11" };
            var badSnap = new Snapshot
            {
                CapturedAt = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc),
                Windows = "Windows 11",
                Volumes = { new VolumeInfo { Root = @"C:\", Total = -10, Free = 1 } }
            };
            using (var fs = File.Create(Path.Combine(snapDir, "snapshot-20261201-000000-ok.json")))
                new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(Snapshot)).WriteObject(fs, okSnap);
            using (var fs = File.Create(Path.Combine(snapDir, "snapshot-20261202-000000-bad.json")))
                new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(Snapshot)).WriteObject(fs, badSnap);
            var n7Data = BuildDiagnosticReportData();
            if (String.IsNullOrEmpty(n7Data.SnapshotLoadWarning))
                throw new Exception("NEW-07: Invalid negative snapshot must populate SnapshotLoadWarning.");
            var n7Md = DiagnosticReportExporter.ToMarkdown(n7Data, new DiagnosticExportOptions());
            var n7Html = DiagnosticReportExporter.ToHtml(n7Data, new DiagnosticExportOptions());
            if (!n7Md.Contains(n7Data.SnapshotLoadWarning) || !n7Html.Contains(n7Data.SnapshotLoadWarning))
                throw new Exception("NEW-07: Both Markdown and HTML must export normally with degraded snapshot notice.");

            // NEW-09 + BUG-11: layoutOperation gates NativeIdle; InvalidateDriveScanCache clears current & treeNode and bumps scanGeneration.
            layoutOperation = new CancellationTokenSource();
            try
            {
                if (NativeIdle) throw new Exception("NEW-09: layoutOperation must make NativeIdle false.");
            }
            finally
            {
                layoutOperation.Dispose();
                layoutOperation = null;
            }
            var srcScan = new ScanResult
            {
                Root = @"C:\",
                Mode = "快速扫描",
                Tree = new DirectoryNode { Name = @"C:\", Path = @"C:\", TotalBytes = 123 }
            };
            lastDriveScan = current = srcScan;
            treeNode = srcScan.Tree;
            using (var running = new CancellationTokenSource())
            using (var query = new CancellationTokenSource())
            using (var inspect = new CancellationTokenSource())
            using (var refresh = new CancellationTokenSource())
            {
                var parent = new ScanResult { Root = @"C:\Apps" };
                parents.Push(parent);
                treeTerm = "stale";
                treeFilter = 2;
                scanOperation = running;
                treeQuery = query;
                diagnosticsOperation = inspect;
                cleanupRefreshOp = refresh;
                diagnosticsReport = new SpaceDiagnosticsReport { VolumeRoot = @"C:\" };
                InvalidateDriveScanCache(@"D:\" + new string('x', 320));
                if (running.IsCancellationRequested || query.IsCancellationRequested || inspect.IsCancellationRequested ||
                    refresh.IsCancellationRequested || parents.Count == 0) throw new Exception("Unrelated long path invalidated active work.");
                InvalidateDriveScanCache(@"C:\" + new string('x', 320));
                if (!running.IsCancellationRequested || !query.IsCancellationRequested || !inspect.IsCancellationRequested ||
                    !refresh.IsCancellationRequested || diagnosticsReport != null || treeQuery != null || treeTerm != "" ||
                    treeFilter != 0 || parents.Count != 0 || !parent.Stale || !srcScan.Stale)
                    throw new Exception("Long path invalidation left stale operations, parent results or diagnostics.");
                scanOperation = null;
            }
            srcScan.Stale = false;
            lastDriveScan = current = srcScan;
            treeNode = srcScan.Tree;
            int genBefore = scanGeneration;
            InvalidateDriveScanCache(@"C:\Apps\MyApp");
            if (!srcScan.Stale || lastDriveScan != null || current != null || treeNode != null || scanGeneration == genBefore)
                throw new Exception("BUG-11/NEW-09: InvalidateDriveScanCache must clear lastDriveScan, current, treeNode and bump generation.");
            // Unrelated drive invalidation must keep active scan intact.
            var keepScan = new ScanResult
            {
                Root = @"C:\",
                Mode = "快速扫描",
                Tree = new DirectoryNode { Name = @"C:\", Path = @"C:\", TotalBytes = 456 }
            };
            lastDriveScan = current = keepScan;
            treeNode = keepScan.Tree;
            int genKeep = scanGeneration;
            InvalidateDriveScanCache(@"E:\Other\Target");
            if (keepScan.Stale || lastDriveScan != keepScan || current != keepScan || treeNode != keepScan.Tree || scanGeneration != genKeep)
                throw new Exception("BUG-11/NEW-09: Invalidating unrelated drive E: must not disturb C: scan or treeNode.");

            var failure = RunDriveWrite<int>(() => { throw new IOException("simulated partial write"); },
                @"D:\Other", @"C:\Changed", @"c:\Another");
            PumpUntil(() => failure.IsCompleted);
            if (!failure.IsFaulted || !(failure.Exception.GetBaseException() is IOException) || !keepScan.Stale ||
                scanGeneration != genKeep + 1 || lastDriveScan != null || treeNode != null)
                throw new Exception("Partial write retained stale cache or lost the exception.");
            var cancelledScan = lastDriveScan = new ScanResult { Root = @"C:\" };
            var cancel = RunDriveWrite<int>(() => { throw new OperationCanceledException(); }, @"C:\Partial");
            PumpUntil(() => cancel.IsCompleted);
            if (!cancel.IsCanceled || !cancelledScan.Stale || lastDriveScan != null)
                throw new Exception("Cancelled write retained stale data.");
            Console.WriteLine("PASS: P2/Round-3 UI checks (BUG-11, BUG-19, BUG-20, NEW-04, NEW-07, NEW-09).");
        }
    }
}
