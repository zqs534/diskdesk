using System;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Xml;

namespace DiskDesk
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            using (var stream = typeof(Program).Assembly.GetManifestResourceStream("DiskDesk.Window.xaml"))
            using (var reader = XmlReader.Create(stream))
            {
                var window = (Window)XamlReader.Load(reader);
                var scanner = new DiskScanner();
                new Workspace(window, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "snapshots"),
                    scanner, CleanupEngine.ForDrive(scanner, Workspace.Drive));
                app.Run(window);
            }
        }
    }
}
