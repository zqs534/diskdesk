using System;
using System.IO;

namespace DiskDesk
{
    internal static class ExplorerLaunch
    {
        public static string FormatArguments(string path, bool select = false)
        {
            var target = DiskScanner.LocalScanPath(path);
            if (target == null) throw new IOException("目标必须是有效的本地绝对路径。");

            int trailing = 0;
            for (int i = target.Length - 1; i >= 0 && target[i] == '\\'; i--)
                trailing++;

            var quoted = "\"" + target + (trailing > 0 ? new string('\\', trailing) : "") + "\"";
            return select ? "/select," + quoted : quoted;
        }
    }
}
