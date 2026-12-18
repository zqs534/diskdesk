using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DiskDesk
{
    internal static class DevToolCache
    {
        public const string Category = "dev-tool-cache";
        public const string Title = "开发工具纯缓存";
        public const string UiCategory = "开发缓存";
        public const string Rule = "VS Code C/C++ 预编译头缓存（vscode-cpptools\\ipch，仅 .ipch / .pch / mmap_address.bin 等可自动重建文件，无需提权并跳过占用文件）。";

        public static IEnumerable<CleanupSource> Sources(string drive, string local)
        {
            if (String.IsNullOrWhiteSpace(local)) yield break;
            var root = Path.GetFullPath(local);
            if (!String.Equals(Path.GetPathRoot(root), drive, StringComparison.OrdinalIgnoreCase)) yield break;
            yield return new CleanupSource(Category, "VS Code C/C++ 预编译头缓存", Path.Combine(root, @"Microsoft\vscode-cpptools\ipch"),
                null, CleanupSourceKind.DevToolCache);
        }

        internal static bool AllowedInSource(string sourceRoot, string filePath)
        {
            if (String.IsNullOrWhiteSpace(sourceRoot) || String.IsNullOrWhiteSpace(filePath)) return false;
            var root = Path.GetFullPath(sourceRoot).TrimEnd('\\');
            var full = Path.GetFullPath(filePath);
            if (!full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            var name = Path.GetFileName(full);
            if (String.Equals(name, "mmap_address.bin", StringComparison.OrdinalIgnoreCase)) return true;
            var ext = Path.GetExtension(full);
            return ext.Equals(".ipch", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".pch", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static class UpdaterCache
    {
        public const string Category = "updater-cache";
        public const string Title = "应用更新安装包缓存";
        public const string UiCategory = "需人工核对";
        public const string Rule = "扫描 %LOCALAPPDATA%\\*-updater 下的已下载安装包（.exe、.msi、.nupkg、.7z 等，自动跳过 rollback/backup/pending/staging 等暂存与回滚目录）。仅在确认对应软件已完成更新后再勾选清理。";

        public static IEnumerable<CleanupSource> Sources(DiskScanner scanner, string drive, string local, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(local)) yield break;
            var root = Path.GetFullPath(local);
            if (!String.Equals(Path.GetPathRoot(root), drive, StringComparison.OrdinalIgnoreCase)) yield break;
            foreach (var folder in (scanner ?? new DiskScanner()).ChildFolders(drive, root, token))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(folder);
                if (!IsUpdaterFolderName(name)) continue;
                yield return new CleanupSource(Category, name + " 更新缓存", folder, null, CleanupSourceKind.UpdaterCache);
            }
        }

        internal static bool IsUpdaterFolderName(string name)
        {
            return !String.IsNullOrEmpty(name) && name.Length > 8 &&
                name.EndsWith("-updater", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsAllowedDirectory(string drive, string local, string directoryPath)
        {
            if (String.IsNullOrWhiteSpace(local) || String.IsNullOrWhiteSpace(directoryPath)) return false;
            try
            {
                var localRoot = Path.GetFullPath(local).TrimEnd('\\');
                var full = Path.GetFullPath(directoryPath).TrimEnd('\\');
                if (!String.Equals(Path.GetPathRoot(localRoot), drive, StringComparison.OrdinalIgnoreCase)) return false;
                var parent = Path.GetDirectoryName(full);
                if (parent == null || !String.Equals(parent.TrimEnd('\\'), localRoot, StringComparison.OrdinalIgnoreCase)) return false;
                if (!IsUpdaterFolderName(Path.GetFileName(full))) return false;
                var attrs = (uint)File.GetAttributes(full);
                const uint excluded = (uint)(FileAttributes.ReparsePoint | FileAttributes.Offline) | 0x40000U | 0x400000U;
                return (attrs & (uint)FileAttributes.Directory) != 0 && (attrs & excluded) == 0;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
        }

        internal static bool AllowedInSource(string sourceRoot, string filePath)
        {
            if (String.IsNullOrWhiteSpace(sourceRoot) || String.IsNullOrWhiteSpace(filePath)) return false;
            var root = Path.GetFullPath(sourceRoot).TrimEnd('\\');
            var full = Path.GetFullPath(filePath);
            if (!full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            var dir = Path.GetDirectoryName(full);
            if (!String.IsNullOrEmpty(dir))
            {
                dir = dir.TrimEnd('\\');
                if (dir.Length > root.Length + 1 && dir.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    var segments = dir.Substring(root.Length + 1).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < segments.Length; i++)
                    {
                        var seg = segments[i];
                        if (seg.StartsWith(".", StringComparison.Ordinal) ||
                            String.Equals(seg, "rollback", StringComparison.OrdinalIgnoreCase) ||
                            String.Equals(seg, "backup", StringComparison.OrdinalIgnoreCase) ||
                            String.Equals(seg, "pending", StringComparison.OrdinalIgnoreCase) ||
                            String.Equals(seg, "staging", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                }
            }
            var ext = Path.GetExtension(full);
            return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".nupkg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".7z", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".msix", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".blockmap", StringComparison.OrdinalIgnoreCase);
        }
    }
}
