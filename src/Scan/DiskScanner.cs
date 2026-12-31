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
        // Only mixed folders need an array. Drop recursive buckets once consumed by the parent.
        private CategoryWeights direct;
        private long[] mixedSubtree;
        public string DominantCategory { get; private set; }

        internal void AddType(string name, long bytes)
        {
            if (bytes > 0) direct.Add(LargeFileClassifier.Classify(name), bytes);
        }

        internal long DirectWeight(int index) { return direct.Weight(index); }

        internal void FinishTypes()
        {
            if (children == null)
            {
                DominantCategory = direct.Dominant;
                mixedSubtree = direct.Mixed;
                return;
            }
            var total = new CategoryWeights();
            total.Merge(direct.Mixed, direct.Dominant, SelfBytes);
            foreach (var child in children)
            {
                total.Merge(child.mixedSubtree, child.DominantCategory, child.TotalBytes);
                child.mixedSubtree = null;
            }
            DominantCategory = total.Dominant;
            if (Parent != null) mixedSubtree = total.Mixed;
        }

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
                return bySize != 0 ? bySize : DirectoryQuery.CompareName(a, b);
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

        // Aggregated logical sizes may exceed UInt64, e.g. overlapping sparse-file entries.
        public static string TotalSize(decimal bytes)
        {
            if (bytes >= 0 && bytes <= UInt64.MaxValue) return Size((ulong)bytes);
            return (bytes / 1099511627776m).ToString("N1") + " TiB";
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
            root = LocalScanPath(root);
            if (root == null) { Skip(result, result.Root, 123, false); return result; }
            result.Root = root;
            if (!Reachable(root, result, false)) return result;
            var rootNode = new DirectoryNode { Name = DirectoryDisplayName(root), Path = root };
            if (quickFolders != null)
            {
                var covered = new List<string>();
                foreach (var folder in quickFolders.Where(f => !String.IsNullOrWhiteSpace(f))
                    .Select(LocalScanPath).Where(f => f != null && f.Length > 3)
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
                        rootNode.AddType(entry.Name, entry.Length);
                        rootNode.SelfBytes = AddBytes(rootNode.SelfBytes, entry.Length);
                        rootNode.SelfFileCount++;
                        AddFile(entry, path, rootFiles, result);
                    }
                }, deferFileName: true);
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
                measurement.Bytes = AddBytes(measurement.Bytes, entry.Length);
                measurement.Count++;
                if (eligible != null) eligible(filePath);
            };
            if (topLevelOnly) Visit(path, scan, token, inspect);
            else Walk(path, scan, token, inspect);
            if (scan.ErrorCount != 0 || scan.LinkCount != 0)
                measurement.Note = "跳过 " + scan.ErrorCount + " 个无法读取的位置和 " + scan.LinkCount + " 个链接。";
            return measurement;
        }

        internal List<string> CollectExpiredEmptyDirectories(string root, string path, DateTime cutoffUtc, CancellationToken token, Func<string, bool> allow)
        {
            token.ThrowIfCancellationRequested();
            var emptyDirs = new List<string>();
            var scan = new ScanResult();
            if (!IsWithin(root, path) || !Reachable(path, scan, true)) return emptyDirs;
            var rootDir = LocalScanPath(path);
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
                long beforeIssues = (long)scan.ErrorCount + scan.LinkCount;
                int childEntries = 0;
                bool visited = Visit(folder, scan, token, (entry, entryPath) =>
                {
                    childEntries = 1; // Only emptiness matters.
                    if (entry.IsDirectory) pending.Push(new KeyValuePair<string, FindData>(entryPath, entry));
                });
                if (!isRoot && visited && childEntries == 0 && (long)scan.ErrorCount + scan.LinkCount == beforeIssues &&
                    scan.ErrorCount < Int32.MaxValue && scan.LinkCount < Int32.MaxValue &&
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
            var name = trimmed.Substring(trimmed.LastIndexOf('\\') + 1);
            return String.IsNullOrEmpty(name) ? trimmed : name;
        }

        private static bool WalkTree(DirectoryNode rootNode, SizeRow bucket, ScanResult result, CancellationToken token)
        {
            var remaining = new Stack<DirectoryNode>();
            var visited = new List<DirectoryNode>();
            var pendingChildren = new List<DirectoryNode>();
            remaining.Push(rootNode);
            while (remaining.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var node = remaining.Pop();
                if (!DirectorySafe(node.Path, result, false)) continue;
                pendingChildren.Clear();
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
                        node.AddType(entry.Name, entry.Length);
                        selfBytes = AddBytes(selfBytes, entry.Length);
                        selfFiles++;
                        AddFile(entry, path, bucket, result);
                    }
                }, deferFileName: true)) continue;

                node.SelfBytes = AddBytes(node.SelfBytes, selfBytes);
                node.SelfFileCount += selfFiles;
                if (node != rootNode && node.Parent != null)
                    node.Parent.AddChild(node);
                visited.Add(node);
                for (int i = 0; i < pendingChildren.Count; i++)
                    remaining.Push(pendingChildren[i]);
            }
            for (int i = visited.Count - 1; i >= 0; i--)
            {
                token.ThrowIfCancellationRequested();
                FinalizeNode(visited[i]);
            }
            return visited.Count != 0;
        }

        internal static long AddBytes(long total, long amount)
        {
            if (amount < 0 || total < 0 || amount > Int64.MaxValue - total)
                throw new IOException("文件逻辑大小超出统计范围，已停止本次扫描。");
            return total + amount;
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
                totalBytes = AddBytes(totalBytes, child.TotalBytes);
                totalFiles = checked(totalFiles + child.TotalFileCount);
                totalDirs = checked(totalDirs + 1 + child.SubdirectoryCount);
            }
            node.TotalBytes = totalBytes;
            node.TotalFileCount = totalFiles;
            node.SubdirectoryCount = totalDirs;
            node.FinishTypes();
            node.SortChildren();
        }

        private static void AddFile(FindData entry, string prefix, SizeRow bucket, ScanResult result)
        {
            bucket.Bytes = AddBytes(bucket.Bytes, entry.Length);
            bucket.Count++;
            result.FileCount++;
            var top = result.LargeFiles;
            if (top.Count == LargeFileLimit && top[top.Count - 1].Bytes >= entry.Length) return;
            var row = new SizeRow { Name = entry.Name, Path = prefix + entry.Name, Bytes = entry.Length, Count = 1 };
            int lo = 0, hi = top.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (top[mid].Bytes >= row.Bytes) lo = mid + 1;
                else hi = mid;
            }
            top.Insert(lo, row);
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

        private static bool Visit(string folder, ScanResult result, CancellationToken token, Action<FindData, string> yieldEntry, bool deferFileName = false, bool stopAtFirst = false)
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
                    if (entry.IsLink) Skip(result, prefix + entry.Name, 0, true);
                    else yieldEntry(entry, deferFileName && !entry.IsDirectory ? prefix : prefix + entry.Name);
                    if (stopAtFirst) return true;
                } while (FindNextFile(handle, out entry));
                last = Marshal.GetLastWin32Error();
                if (last != 18) Skip(result, folder, last, false);
                return true;
            }
            finally { FindClose(handle); }
        }

        internal static void VisitCompleteDirectory(string path, CancellationToken token, Action<string, bool> visit)
        {
            token.ThrowIfCancellationRequested();
            var scan = new ScanResult();
            using (var pin = PinReachableDirectory(path, scan))
            {
                if (pin == null || !Visit(path, scan, token, (entry, item) => visit(item, entry.IsDirectory)) ||
                    scan.LinkCount != 0 || scan.ErrorCount != 0)
                    throw new IOException("无法完整枚举本地目录，遇到链接、占位文件或访问错误：" + path);
            }
            token.ThrowIfCancellationRequested();
        }

        internal static uint LocalAttributes(string path)
        {
            if (String.IsNullOrEmpty(path) || LocalScanPath(path) != path) throw new IOException("无法核实本地路径。");
            uint raw = GetFileAttributes(NativePath(path));
            if (raw != InvalidAttributes) return raw;
            int code = Marshal.GetLastWin32Error();
            if (code == 2) throw new FileNotFoundException("文件不存在。", path);
            if (code == 3) throw new DirectoryNotFoundException("目录不存在：" + path);
            if (code == 5) throw new UnauthorizedAccessException("无权读取文件属性：" + path);
            throw new IOException("无法读取文件属性：" + path, new System.ComponentModel.Win32Exception(code));
        }

        internal static bool IsEmptyLocalDirectory(string path)
        {
            var result = new ScanResult();
            if (!Reachable(path, result, false)) return false;
            bool found = false;
            return Visit(path, result, CancellationToken.None, (entry, file) => found = true, stopAtFirst: true) &&
                !found && result.LinkCount == 0 && result.ErrorCount == 0;
        }

        internal static string LocalParent(string path)
        {
            var full = LocalScanPath(path);
            if (full == null || full.Length <= 3) return null;
            int end = full.LastIndexOf('\\');
            return full.Substring(0, Math.Max(3, end));
        }

        internal static bool IsWithin(string root, string path)
        {
            var parent = LocalScanPath(root);
            var target = LocalScanPath(path);
            return parent != null && target != null &&
                target.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        // Native enumeration uses the extended-length prefix. Only pass unambiguous DOS paths:
        // Framework Path.GetFullPath can both reject long paths and normalize away unsafe components.
        internal static string LocalScanPath(string path)
        {
            if (String.IsNullOrEmpty(path) || path.Length < 3 || path.Length > 32760 || path[1] != ':' ||
                !(path[0] >= 'A' && path[0] <= 'Z' || path[0] >= 'a' && path[0] <= 'z')) return null;
            path = path.Replace('/', '\\');
            if (path[2] != '\\') return null;
            path = path.TrimEnd('\\');
            if (path.Length == 2) return path + "\\";
            int start = 3;
            for (int i = start; i <= path.Length; i++)
            {
                if (i == path.Length || path[i] == '\\')
                {
                    if (i == start || i - start > 255 || path[i - 1] == '.' || path[i - 1] == ' ') return null;
                    start = i + 1;
                }
                else if (path[i] < ' ' || ":*?\"<>|".IndexOf(path[i]) >= 0) return null;
            }
            return path;
        }

        internal static bool LocalDirectoryChain(string path)
        {
            return !String.IsNullOrEmpty(path) && path.Length >= 3 && path[1] == ':' &&
                Reachable(path, new ScanResult(), true) && FileIdentity.IsPlainDirectory(path);
        }

        internal static IDisposable PinReachableDirectory(string path, ScanResult result)
        {
            if (!Reachable(path, result, false)) return null;
            try
            {
                var handle = CopyObject.PinDirectory(path);
                bool verified = false;
                try
                {
                    verified = FileIdentity.DirectoryStreamsSafe(handle);
                    if (verified) return handle;
                }
                finally { if (!verified) handle.Dispose(); }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Skip(result, path, 5, false);
            return null;
        }

        private static bool Reachable(string path, ScanResult result, bool missingIsNormal)
        {
            var normalized = LocalScanPath(path);
            if (normalized == null) { Skip(result, path, 123, false); return false; }
            var root = normalized.Substring(0, 3);
            if (!DirectorySafe(root, result, false)) return false;
            var cursor = root;
            foreach (var segment in normalized.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                cursor = cursor.TrimEnd('\\') + "\\" + segment;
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
            if (link)
            {
                if (result.LinkCount < Int32.MaxValue) result.LinkCount++;
            }
            else if (result.ErrorCount < Int32.MaxValue) result.ErrorCount++;
            if (result.Skipped.Count >= 250) return;
            var reason = link ? "链接或云占位" : error == 5 ? "访问受限" : "无法读取（" + error + "）";
            result.Skipped.Add(reason + "  ·  " + path);
        }

        private static string NativePath(string path) { return @"\\?\" + path.Replace('/', '\\'); }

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
