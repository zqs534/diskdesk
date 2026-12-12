using System;
using System.IO;

namespace DiskDesk
{
    internal static class ExplorerLaunch
    {
        public static string FormatArguments(string path, bool select = false)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new IOException("目标路径不能为空。");
            var target = path.Trim();
            var trimmed = target.TrimEnd('\\');
            if (trimmed.Length == 2 && Char.IsLetter(trimmed[0]) && trimmed[1] == ':')
                target = trimmed + "\\";
            else if (trimmed.Length > 0)
                target = trimmed;

            int trailing = 0;
            for (int i = target.Length - 1; i >= 0 && target[i] == '\\'; i--)
                trailing++;

            var quoted = "\"" + target + (trailing > 0 ? new string('\\', trailing) : "") + "\"";
            return select ? "/select," + quoted : quoted;
        }
    }
}
