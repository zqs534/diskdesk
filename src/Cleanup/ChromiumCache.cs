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
        public const string ElectronCategory = "electron-cache";
        public const string ElectronTitle = "Electron 应用缓存";
        public const string ElectronRule = "VS Code、Discord、Slack、Obsidian、飞书等 Electron 应用的 Cache / Code Cache / GPUCache 可再生缓存。仅列出校验通过的缓存文件，清理前请关闭对应应用。";

        private sealed class ElectronAppSpec
        {
            public readonly string Folder, Title, Processes, ProcessLabel;
            public ElectronAppSpec(string folder, string title, string processes, string processLabel)
            {
                Folder = folder;
                Title = title;
                Processes = processes;
                ProcessLabel = processLabel;
            }
        }

        private static readonly ElectronAppSpec[] ElectronApps = new[]
        {
            new ElectronAppSpec("Code", "VS Code 缓存", "Code", "VS Code"),
            new ElectronAppSpec("discord", "Discord 缓存", "Discord", "Discord"),
            new ElectronAppSpec("Slack", "Slack 缓存", "slack", "Slack"),
            new ElectronAppSpec("obsidian", "Obsidian 缓存", "Obsidian", "Obsidian"),
            new ElectronAppSpec("Feishu", "飞书缓存", "Feishu|Lark", "飞书"),
            new ElectronAppSpec("Lark", "Lark 缓存", "Lark|Feishu", "Lark"),
            new ElectronAppSpec("LarkShell", "飞书内核缓存", "Feishu|Lark|LarkShell", "飞书")
        };

        private static readonly string[] ElectronCacheSubfolders = new[]
        {
            @"Cache\Cache_Data",
            "Cache",
            @"Code Cache\js",
            @"Code Cache\wasm",
            "GPUCache"
        };

        public static IEnumerable<CleanupSource> Sources(DiskScanner scanner, string drive, string local, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(local)) yield break;
            foreach (var path in BrowserSources(scanner, drive, Path.Combine(local, @"Google\Chrome\User Data"), "Chrome 网页缓存", "chrome", token))
                yield return path;
            foreach (var path in BrowserSources(scanner, drive, Path.Combine(local, @"Microsoft\Edge\User Data"), "Edge 网页缓存", "msedge", token))
                yield return path;
        }

        public static IEnumerable<CleanupSource> ElectronSources(string drive, string roaming, CancellationToken token,
            bool includeMissing = false)
        {
            if (String.IsNullOrWhiteSpace(roaming)) yield break;
            foreach (var app in ElectronApps)
            {
                token.ThrowIfCancellationRequested();
                var appRoot = Path.Combine(roaming, app.Folder);
                if (!includeMissing && !DirectoryExistsOnDrive(drive, appRoot)) continue;
                foreach (var sub in ElectronCacheSubfolders)
                {
                    token.ThrowIfCancellationRequested();
                    var cachePath = Path.Combine(appRoot, sub);
                    yield return new CleanupSource(ElectronCategory, app.Title, cachePath, app.Processes,
                        CleanupSourceKind.ElectronCache, app.ProcessLabel);
                }
            }
        }

        private static bool DirectoryExistsOnDrive(string drive, string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (!String.Equals(Path.GetPathRoot(full), drive, StringComparison.OrdinalIgnoreCase)) return false;
                var attrs = File.GetAttributes(full);
                return (attrs & FileAttributes.Directory) != 0 && (attrs & FileAttributes.ReparsePoint) == 0;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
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
