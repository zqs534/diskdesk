using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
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
            new Workspace(window, Path.Combine(root, "data", "snapshots"), scanner,
                drive => new CleanupEngine(scanner, drive, sources, false, Path.Combine(root, "FakeLocalAppData"), name => false), token =>
            {
                token.ThrowIfCancellationRequested();
                return new[]
                {
                    new InstalledApp { Key = "CurrentUser|win32-test", Name = "测试 Win32 软件", Version = "1.0", Location = Path.Combine(root, "Win32 Installed") }
                };
            }, new Win32Migration(Path.Combine(root, "data", "win32-migrations"), root, path => { }));
            app.Run(window);
        }
    }
}
