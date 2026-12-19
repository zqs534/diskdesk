using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DiskDesk
{
    internal sealed class SizeRow
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public long Bytes { get; set; }
        public long Count { get; set; }
        public bool Folder { get; set; }
        public string Size { get { return Units.Size(Bytes); } }
        public string ExactSize { get { return Bytes.ToString("N0") + " 字节"; } }
        public string Category { get { return Folder ? "目录" : LargeFileClassifier.Classify(Path ?? Name); } }
    }

    internal sealed class DirectoryNode
    {
        private static readonly IReadOnlyList<DirectoryNode> EmptyChildren = new DirectoryNode[0];
        private List<DirectoryNode> children;

        public string Name { get; set; }
        public string Path { get; set; }
        public DirectoryNode Parent { get; set; }
        public long SelfBytes;
        public long SelfFileCount;
        public long TotalBytes;
        public long TotalFileCount;
        public int SubdirectoryCount;
        public IReadOnlyList<DirectoryNode> Children { get { return children == null ? EmptyChildren : (IReadOnlyList<DirectoryNode>)children; } }
        public string Size { get { return Units.Size(TotalBytes); } }
        public string ExactSize { get { return TotalBytes.ToString("N0") + " 字节"; } }

        internal void AddChild(DirectoryNode child)
        {
            if (children == null) children = new List<DirectoryNode>();
            children.Add(child);
        }

        internal void SortChildren()
        {
            if (children == null || children.Count <= 1) return;
            children.Sort((a, b) =>
            {
                int bySize = b.TotalBytes.CompareTo(a.TotalBytes);
                return bySize != 0 ? bySize : String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
        }
    }

    internal sealed class ScanResult
    {
        public readonly List<SizeRow> Rows = new List<SizeRow>();
        public readonly List<SizeRow> LargeFiles = new List<SizeRow>();
        public readonly List<string> Skipped = new List<string>();
        public DirectoryNode Tree;
        public long FileCount;
        public int ErrorCount;
        public int LinkCount;
        public string Root;
        public string Mode;
        public DateTime CompletedAt;
        public bool Stale;
    }

    internal sealed class CleanupItem
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Category { get; set; }
        public string Path { get; set; }
        public long Bytes { get; set; }
        public long Count { get; set; }
        public string Rule { get; set; }
        public bool Picked { get; set; }
        public bool RequiresManualReview { get; set; }
        public bool IsRecommendedPureCache { get; set; }
        public string Size { get { return Units.Size(Bytes); } }
    }

    internal sealed class CleanupPreview
    {
        private int tempAgeDays = 7;
        public readonly List<CleanupItem> Items = new List<CleanupItem>();
        public readonly List<string> Notes = new List<string>();
        public int TempAgeDays { get { return tempAgeDays; } set { tempAgeDays = value; } }
    }

    internal static class Units
    {
        public static string Size(long bytes)
        {
            return bytes < 0 ? "−" + Size(UnsignedMagnitude(bytes)) : Size((ulong)bytes);
        }

        public static string Size(ulong bytes)
        {
            var units = new[] { "B", "KiB", "MiB", "GiB", "TiB" };
            double amount = bytes;
            int unit = 0;
            while (amount >= 1024 && unit < units.Length - 1)
            {
                amount /= 1024;
                unit++;
            }
            return amount.ToString(unit == 0 ? "N0" : "N1") + " " + units[unit];
        }

        public static ulong UnsignedMagnitude(long delta)
        {
            return delta < 0 ? (ulong)(-(delta + 1)) + 1UL : (ulong)delta;
        }

        public static string SignedSize(long delta)
        {
            string sign = delta < 0 ? "−" : delta > 0 ? "+" : "";
            return sign + Size(UnsignedMagnitude(delta));
        }
    }

    internal sealed class DiskScanner
    {
        private const int LargeFileLimit = 100;
        private const uint InvalidAttributes = 0xffffffff;
        // Skip reparse points, offline files, and cloud Files-On-Demand placeholders.
        private const uint LinkOrCloudAttributes = 0x400 | 0x1000 | 0x40000 | 0x400000;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        public ScanResult Scan(string root, string[] quickFolders, CancellationToken token, Action<string> progress)
        {
            token.ThrowIfCancellationRequested();
            var result = new ScanResult { Root = root, Mode = quickFolders == null ? "完整目录扫描" : "快速扫描" };
            if (!Reachable(root, result, false)) return result;
            var rootNode = new DirectoryNode { Name = DirectoryDisplayName(root), Path = root };
            if (quickFolders != null)
            {
                var covered = new List<string>();
                foreach (var folder in quickFolders.Where(f => !String.IsNullOrWhiteSpace(f))
                    .Select(f => Path.GetFullPath(f).TrimEnd('\\')).Where(f => f.Length > 2)
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f.Length))
                {
                    token.ThrowIfCancellationRequested();
                    if (covered.Any(parent => IsWithin(parent, folder))) continue;
                    if (IsWithin(root, folder) && Reachable(folder, result, true))
                    {
                        AddFolder(folder, rootNode, result, token, progress);
                        covered.Add(folder);
                    }
                }
            }
            else
            {
                var rootFiles = new SizeRow { Name = "根目录文件", Path = root };
                Visit(root, result, token, (entry, path) =>
                {
                    if (entry.IsDirectory) AddFolder(path, rootNode, result, token, progress);
                    else
                    {
                        rootNode.SelfBytes += entry.Length;
                        rootNode.SelfFileCount++;
                        AddFile(entry, path, rootFiles, result);
                    }
                });
                if (rootFiles.Count != 0) result.Rows.Add(rootFiles);
            }
            token.ThrowIfCancellationRequested();
            FinalizeNode(rootNode);
            result.Tree = rootNode;
            result.Rows.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            result.LargeFiles.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            result.CompletedAt = DateTime.Now;
            return result;
        }

        public string[] QuickFolders()
        {
            return new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            };
        }

        internal static RecycleInfo QueryRecycleBin(string root)
        {
            var bin = new RecycleInfo { StructSize = Marshal.SizeOf(typeof(RecycleInfo)) };
            if (SHQueryRecycleBin(root, ref bin) != 0) bin.Size = bin.ItemCount = -1;
            return bin;
        }

        internal CandidateMeasurement MeasureCandidate(string root, string path, DateTime cutoffUtc, CancellationToken token,
            Action<string> eligible = null, bool topLevelOnly = false, Func<string, bool> constructCandidate = null,
            Action<string> skipped = null)
        {
            token.ThrowIfCancellationRequested();
            var scan = new ScanResult();
            var measurement = new CandidateMeasurement();
            if (!IsWithin(root, path))
            {
                measurement.Note = "目录位于所选卷的扫描范围之外。";
                return measurement;
            }
            if (!Reachable(path, scan, true))
            {
                if (scan.Skipped.Count > 0) measurement.Note = String.Join("；", scan.Skipped);
                return measurement;
            }
            long cutoff = cutoffUtc.ToFileTimeUtc();
            Action<FindData, string> inspect = (entry, filePath) =>
            {
                if (entry.IsDirectory) return;
                if (entry.LastWrite > cutoff || !CleanupAttributes.Ordinary(entry.Attributes))
                {
                    if (skipped != null) skipped(filePath);
                    return;
                }
                if (constructCandidate != null && !constructCandidate(filePath)) return;
                measurement.Bytes += entry.Length;
                measurement.Count++;
                if (eligible != null) eligible(filePath);
            };
            if (topLevelOnly) Visit(path, scan, token, inspect);
            else Walk(path, scan, token, inspect);
            if (scan.ErrorCount + scan.LinkCount > 0)
                measurement.Note = "跳过 " + scan.ErrorCount + " 个无法读取的位置和 " + scan.LinkCount + " 个链接。";
            return measurement;
        }

        internal List<string> CollectExpiredEmptyDirectories(string root, string path, DateTime cutoffUtc, CancellationToken token, Func<string, bool> allow)
        {
            token.ThrowIfCancellationRequested();
            var emptyDirs = new List<string>();
            var scan = new ScanResult();
            if (!IsWithin(root, path) || !Reachable(path, scan, true)) return emptyDirs;
            var rootDir = Path.GetFullPath(path).TrimEnd('\\');
            long cutoff = cutoffUtc.ToFileTimeUtc();
            const uint disallowedDirAttrs = (uint)(FileAttributes.ReadOnly | FileAttributes.System) | LinkOrCloudAttributes;
            var pending = new Stack<KeyValuePair<string, FindData>>();
            pending.Push(new KeyValuePair<string, FindData>(rootDir, default(FindData)));
            while (pending.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var current = pending.Pop();
                var folder = current.Key;
                bool isRoot = String.Equals(folder, rootDir, StringComparison.OrdinalIgnoreCase);
                if (!isRoot && !DirectorySafe(folder, scan, false)) continue;
                int beforeIssues = scan.ErrorCount + scan.LinkCount;
                int childEntries = 0;
                bool visited = Visit(folder, scan, token, (entry, entryPath) =>
                {
                    childEntries++;
                    if (entry.IsDirectory) pending.Push(new KeyValuePair<string, FindData>(entryPath, entry));
                });
                if (!isRoot && visited && childEntries == 0 && scan.ErrorCount + scan.LinkCount == beforeIssues &&
                    current.Value.LastWrite <= cutoff && (current.Value.Attributes & disallowedDirAttrs) == 0 &&
                    (allow == null || allow(folder)))
                {
                    emptyDirs.Add(folder);
                }
            }
            emptyDirs.Sort((a, b) => b.Length.CompareTo(a.Length));
            return emptyDirs;
        }

        internal List<string> ChildFolders(string root, string parent, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var paths = new List<string>();
            var scan = new ScanResult();
            if (IsWithin(root, parent) && Reachable(parent, scan, true))
                Visit(parent, scan, token, (entry, path) => { if (entry.IsDirectory) paths.Add(path); });
            return paths;
        }

        private static void AddFolder(string folder, DirectoryNode parent, ScanResult result, CancellationToken token, Action<string> progress)
        {
            if (progress != null) progress(folder);
            var row = new SizeRow { Name = DirectoryDisplayName(folder), Path = folder, Folder = true };
            var node = new DirectoryNode { Name = row.Name, Path = folder, Parent = parent };
            if (WalkTree(node, row, result, token))
                parent.AddChild(node);
            result.Rows.Add(row);
        }

        private static string DirectoryDisplayName(string path)
        {
            if (String.IsNullOrEmpty(path)) return "";
            var trimmed = path.TrimEnd('\\');
            var name = Path.GetFileName(trimmed);
            return String.IsNullOrEmpty(name) ? trimmed : name;
        }

        private static bool WalkTree(DirectoryNode rootNode, SizeRow bucket, ScanResult result, CancellationToken token)
        {
            var remaining = new Stack<DirectoryNode>();
            var visited = new List<DirectoryNode>();
            remaining.Push(rootNode);
            while (remaining.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var node = remaining.Pop();
                if (!DirectorySafe(node.Path, result, false)) continue;
                var pendingChildren = new List<DirectoryNode>();
                long selfBytes = 0;
                long selfFiles = 0;
                if (!Visit(node.Path, result, token, (entry, path) =>
                {
                    if (entry.IsDirectory)
                    {
                        pendingChildren.Add(new DirectoryNode { Name = entry.Name, Path = path, Parent = node });
                    }
                    else
                    {
                        selfBytes += entry.Length;
                        selfFiles++;
                        AddFile(entry, path, bucket, result);
                    }
                })) continue;

                node.SelfBytes += selfBytes;
                node.SelfFileCount += selfFiles;
                if (node != rootNode && node.Parent != null)
                    node.Parent.AddChild(node);
                visited.Add(node);
                for (int i = 0; i < pendingChildren.Count; i++)
                    remaining.Push(pendingChildren[i]);
            }
            for (int i = visited.Count - 1; i >= 0; i--)
                FinalizeNode(visited[i]);
            return visited.Count != 0;
        }

        private static void FinalizeNode(DirectoryNode node)
        {
            long totalBytes = node.SelfBytes;
            long totalFiles = node.SelfFileCount;
            int totalDirs = 0;
            var list = node.Children;
            for (int i = 0; i < list.Count; i++)
            {
                var child = list[i];
                totalBytes += child.TotalBytes;
                totalFiles += child.TotalFileCount;
                totalDirs += 1 + child.SubdirectoryCount;
            }
            node.TotalBytes = totalBytes;
            node.TotalFileCount = totalFiles;
            node.SubdirectoryCount = totalDirs;
            node.SortChildren();
        }

        private static void AddFile(FindData entry, string path, SizeRow bucket, ScanResult result)
        {
            bucket.Bytes += entry.Length;
            bucket.Count++;
            result.FileCount++;
            var top = result.LargeFiles;
            if (top.Count == LargeFileLimit && top[top.Count - 1].Bytes >= entry.Length) return;
            var row = new SizeRow { Name = entry.Name, Path = path, Bytes = entry.Length, Count = 1 };
            int at = top.FindIndex(existing => existing.Bytes < row.Bytes);
            if (at < 0) top.Add(row); else top.Insert(at, row);
            if (top.Count > LargeFileLimit) top.RemoveAt(LargeFileLimit);
        }

        private static void Walk(string root, ScanResult result, CancellationToken token, Action<FindData, string> file)
        {
            var remaining = new Stack<string>();
            remaining.Push(root);
            while (remaining.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var folder = remaining.Pop();
                if (!DirectorySafe(folder, result, false)) continue;
                Visit(folder, result, token, (entry, path) =>
                {
                    if (entry.IsDirectory) remaining.Push(path);
                    else file(entry, path);
                });
            }
        }

        private static bool Visit(string folder, ScanResult result, CancellationToken token, Action<FindData, string> yieldEntry)
        {
            token.ThrowIfCancellationRequested();
            FindData entry;
            var prefix = folder.TrimEnd('\\') + "\\";
            var handle = FindFirstFileEx(NativePath(prefix + "*"), 1, out entry, 0, IntPtr.Zero, 2);
            int last = Marshal.GetLastWin32Error();
            if (handle == InvalidHandle && last == 87)
            {
                handle = FindFirstFileEx(NativePath(prefix + "*"), 1, out entry, 0, IntPtr.Zero, 0);
                last = Marshal.GetLastWin32Error();
            }
            if (handle == InvalidHandle)
            {
                if (last != 2) Skip(result, folder, last, false);
                return last == 2;
            }
            try
            {
                do
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Name == "." || entry.Name == "..") continue;
                    string path = prefix + entry.Name;
                    if (entry.IsLink) Skip(result, path, 0, true);
                    else yieldEntry(entry, path);
                } while (FindNextFile(handle, out entry));
                last = Marshal.GetLastWin32Error();
                if (last != 18) Skip(result, folder, last, false);
                return true;
            }
            finally { FindClose(handle); }
        }

        private static bool IsWithin(string root, string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return false;
            return Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static bool Reachable(string path, ScanResult result, bool missingIsNormal)
        {
            var normalized = Path.GetFullPath(path);
            var root = Path.GetPathRoot(normalized);
            if (!DirectorySafe(root, result, false)) return false;
            var cursor = root;
            foreach (var segment in normalized.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                cursor = Path.Combine(cursor, segment);
                if (!DirectorySafe(cursor, result, missingIsNormal)) return false;
            }
            return true;
        }

        private static bool DirectorySafe(string path, ScanResult result, bool missingIsNormal)
        {
            uint attributes = GetFileAttributes(NativePath(path));
            if (attributes == InvalidAttributes)
            {
                int error = Marshal.GetLastWin32Error();
                if (!(missingIsNormal && (error == 2 || error == 3))) Skip(result, path, error, false);
                return false;
            }
            if ((attributes & LinkOrCloudAttributes) != 0)
            {
                Skip(result, path, 0, true);
                return false;
            }
            if ((attributes & 0x10) != 0) return true;
            Skip(result, path, 267, false);
            return false;
        }

        private static void Skip(ScanResult result, string path, int error, bool link)
        {
            if (link) result.LinkCount++;
            else result.ErrorCount++;
            if (result.Skipped.Count >= 250) return;
            var reason = link ? "链接或云占位" : error == 5 ? "访问受限" : "无法读取（" + error + "）";
            result.Skipped.Add(reason + "  ·  " + path);
        }

        private static string NativePath(string path) { return @"\\?\" + path; }

        internal sealed class CandidateMeasurement
        {
            public long Bytes;
            public long Count;
            public string Note;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FindData
        {
            public uint Attributes;
            public long LastWrite { get { return ((long)WriteHigh << 32) | WriteLow; } }
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow, Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
            public bool IsDirectory { get { return (Attributes & 0x10) != 0; } }
            public bool IsLink { get { return (Attributes & LinkOrCloudAttributes) != 0; } }
            public long Length { get { return ((long)SizeHigh << 32) | SizeLow; } }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        internal struct RecycleInfo
        {
            public int StructSize;
            public long Size;
            public long ItemCount;
        }

        [DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileEx(string path, int level, out FindData data, int operation, IntPtr filter, int flags);
        [DllImport("kernel32.dll", EntryPoint = "FindNextFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFile(IntPtr handle, out FindData data);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr handle);
        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);
        [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBin(string root, ref RecycleInfo results);
    }
}
