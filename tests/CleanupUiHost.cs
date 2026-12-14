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
    }
}
