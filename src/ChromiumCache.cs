using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace DiskDesk
{
    internal enum CacheFormat { None, BlockIndex, BlockData, SimpleEntry }

    internal static class ChromiumCache
    {
        public const string Category = "pure-cache";
        public const string Title = "纯缓存";
        public const string Rule = "Chrome、Edge 的网页缓存。只列出能识别格式的文件，清理前请关闭对应浏览器。";

        public static IEnumerable<CleanupSource> Sources(DiskScanner scanner, string drive, string local, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(local)) yield break;
            foreach (var path in BrowserSources(scanner, drive, Path.Combine(local, @"Google\Chrome\User Data"), "Chrome 网页缓存", "chrome", token))
                yield return path;
            foreach (var path in BrowserSources(scanner, drive, Path.Combine(local, @"Microsoft\Edge\User Data"), "Edge 网页缓存", "msedge", token))
                yield return path;
        }

        private static IEnumerable<CleanupSource> BrowserSources(DiskScanner scanner, string drive, string userData, string title,
            string process, CancellationToken token)
        {
            foreach (var folder in scanner.ChildFolders(drive, userData, token))
            {
                var profile = Path.GetFileName(folder);
                if (!String.Equals(profile, "Default", StringComparison.OrdinalIgnoreCase) &&
                    !(profile.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) &&
                      profile.Length > 8 && profile.Skip(8).All(character => character >= '0' && character <= '9'))) continue;
                yield return new CleanupSource(Category, title, Path.Combine(folder, "Cache", "Cache_Data"), process);
            }
        }

        public static CacheFormat Format(string path)
        {
            string name = Path.GetFileName(path);
            if (String.Equals(name, "index", StringComparison.OrdinalIgnoreCase)) return CacheFormat.BlockIndex;
            if (name.Length == 6 && name.StartsWith("data_", StringComparison.OrdinalIgnoreCase) &&
                name[5] >= '0' && name[5] <= '3') return CacheFormat.BlockData;
            if (name.Length == 18 && name[16] == '_' && (name[17] == '0' || name[17] == '1') &&
                name.Take(16).All(Uri.IsHexDigit)) return CacheFormat.SimpleEntry;
            return CacheFormat.None;
        }

        public static bool Verify(CacheFormat format, string path, long length, byte[] header)
        {
            if (format == CacheFormat.SimpleEntry) return length >= 24 && BitConverter.ToUInt64(header, 0) == 0xfcfb6d1ba7725c30UL;
            uint magic = BitConverter.ToUInt32(header, 0);
            uint version = BitConverter.ToUInt32(header, 4);
            if (format == CacheFormat.BlockIndex)
                return length >= 256 && magic == 0xc103cac3U && (version == 0x20000 || version == 0x20001 || version == 0x30000);
            if (format == CacheFormat.BlockData)
                return length >= 8192 && magic == 0xc104cac3U && (version == 0x20000 || version == 0x30000)
                    && BitConverter.ToUInt16(header, 8) == Path.GetFileName(path)[5] - '0';
            return false;
        }

        public static bool IsBrowserRunning(string name)
        {
            var processes = Process.GetProcessesByName(name);
            try { return processes.Length != 0; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }
}
