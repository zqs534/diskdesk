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
            if (args.Length == 2 && args[1] == "--navigation")
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                try { workspace.CheckNavigation(root); }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(root, "failure.txt"), ex.ToString());
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length == 2 && args[1] == "--duplicate-scope")
            {
                workspace.CheckDuplicateScope(root);
                return;
            }
            if (args.Length == 2 && args[1] == "--p2-ui")
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                try { workspace.CheckP2Ui(root); }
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
            Show("环境快照");
            if (headerSubtitle == null || !headerSubtitle.Text.Contains(snapDir))
                throw new Exception("The snapshot page must show the configured snapshot folder.");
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

            Console.WriteLine("PASS: P2/Round-3 UI checks (BUG-11, BUG-19, BUG-20, NEW-04, NEW-07, NEW-09).");
        }
    }
}
