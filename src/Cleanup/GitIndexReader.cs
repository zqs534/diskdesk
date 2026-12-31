using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskDesk
{
    internal sealed class GitIndexSnapshot
    {
        public string RepoRoot { get; private set; }
        public string GitDirectory { get; private set; }
        public bool HasGit { get; private set; }
        public string UnverifiableReason { get; private set; }
        public bool IsUnverifiable { get { return !String.IsNullOrEmpty(UnverifiableReason); } }

        // Store each relative name once, even when thousands of directories share a long absolute prefix.
        private readonly string[] trackedFiles;

        private GitIndexSnapshot(string repoRoot, string gitDirectory, bool hasGit, string unverifiableReason,
            string[] trackedFiles)
        {
            RepoRoot = repoRoot;
            GitDirectory = gitDirectory;
            HasGit = hasGit;
            UnverifiableReason = unverifiableReason;
            this.trackedFiles = trackedFiles ?? new string[0];
        }

        public static GitIndexSnapshot None()
        {
            return new GitIndexSnapshot(null, null, false, null, null);
        }

        public static GitIndexSnapshot EmptyVerified(string repoRoot, string gitDirectory)
        {
            return new GitIndexSnapshot(repoRoot, gitDirectory, true, null, null);
        }

        public static GitIndexSnapshot Unverifiable(string repoRoot, string reason)
        {
            return new GitIndexSnapshot(repoRoot, null, true,
                String.IsNullOrWhiteSpace(reason) ? "无法核实 .git/index 状态，为防止误删受版本控制文件已禁止删除。" : reason,
                null);
        }

        public string CheckArtifactBlock(string artifactPath)
        {
            if (!HasGit) return null;
            if (IsUnverifiable) return UnverifiableReason;
            var norm = DiskScanner.LocalScanPath(artifactPath);
            if (norm == null || !DiskScanner.IsWithin(RepoRoot, norm))
                return "无法确认构建目录位于本仓库范围内，已禁止删除";
            var relative = norm.Substring(RepoRoot.TrimEnd('\\').Length + 1);
            var comparer = StringComparer.OrdinalIgnoreCase;
            if (Array.BinarySearch(trackedFiles, relative, comparer) >= 0)
                return "路径本身为 Git 跟踪文件（不可删除）：" + norm;
            var prefix = relative + "\\";
            int index = Array.BinarySearch(trackedFiles, prefix, comparer);
            if (index < 0) index = ~index;
            if (index < trackedFiles.Length && trackedFiles[index].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return "包含受版本控制文件（不可删除）：" + trackedFiles[index];
            return null;
        }

        internal static GitIndexSnapshot Verified(string repoRoot, string gitDirectory, string[] trackedFiles)
        {
            Array.Sort(trackedFiles, StringComparer.OrdinalIgnoreCase);
            return new GitIndexSnapshot(repoRoot, gitDirectory, true, null, trackedFiles);
        }
    }

    internal static class GitIndexReader
    {
        private const uint InvalidAttributes = 0xffffffff;
        private const uint DirectoryAttribute = 0x10;
        private const uint HiddenOrSystemOrDevice = 0x4 | 0x40;
        private const uint LinkOrCloudAttributes = 0x400 | 0x1000 | 0x40000 | 0x400000;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private const int MaxGitPointerBytes = 8192;
        private const int MaxGitIndexBytes = 128 * 1024 * 1024;

        public static bool HasPlainGitEntry(string dir)
        {
            if (String.IsNullOrWhiteSpace(dir)) return false;
            var dotGit = Path.Combine(dir, ".git");
            uint attrs = GetFileAttributes(@"\\?\" + dotGit);
            if (attrs == InvalidAttributes) return false;
            if ((attrs & LinkOrCloudAttributes) != 0) return false;
            return true;
        }

        internal static string NormalizeRepoRoot(string path)
        {
            return DiskScanner.LocalScanPath(path);
        }

        private static string RepoPrefix(string normalizedRepo)
        {
            return normalizedRepo.EndsWith("\\", StringComparison.Ordinal) ? normalizedRepo : normalizedRepo + "\\";
        }

        public static string FindEnclosingRepoRoot(string startDir)
        {
            string traversalError;
            var repos = FindAllEnclosingRepoRoots(startDir, out traversalError);
            if (!String.IsNullOrEmpty(traversalError)) return null;
            return repos.Count > 0 ? repos[0] : null;
        }

        public static List<string> FindAllEnclosingRepoRoots(string startDir, out string traversalError)
        {
            return FindAllEnclosingRepoRootsCore(startDir, path => GetFileAttributes(@"\\?\" + path),
                () => Marshal.GetLastWin32Error(), out traversalError);
        }

        internal static List<string> FindAllEnclosingRepoRootsCore(string startDir,
            Func<string, uint> getAttrs, Func<int> getLastError, out string traversalError)
        {
            traversalError = null;
            var repos = new List<string>();
            var cursor = NormalizeRepoRoot(startDir);
            if (cursor == null)
            {
                traversalError = "无法规范化目录路径以核实外层 Git 仓库状态，已按安全策略禁止删除";
                return repos;
            }

            while (!String.IsNullOrEmpty(cursor))
            {
                uint curAttrs = getAttrs(cursor);
                if (curAttrs == InvalidAttributes || (curAttrs & LinkOrCloudAttributes) != 0 || (curAttrs & DirectoryAttribute) == 0)
                {
                    traversalError = "无法安全遍历祖先目录核实外层 Git 仓库状态：" + cursor;
                    return repos;
                }

                var dotGit = Path.Combine(cursor, ".git");
                uint gitAttrs = getAttrs(dotGit);
                if (gitAttrs != InvalidAttributes)
                {
                    repos.Add(cursor);
                }
                else
                {
                    int err = getLastError();
                    if (err != 2 && err != 3)
                    {
                        traversalError = "无法确认祖先目录是否存在 Git 仓库（错误 " + err + "）：" + cursor;
                        return repos;
                    }
                }

                if (cursor.Length <= 3) break;
                var parent = DiskScanner.LocalParent(cursor);
                if (String.IsNullOrEmpty(parent) || String.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                    break;
                cursor = NormalizeRepoRoot(parent);
            }
            return repos;
        }

        public static bool TryResolveGitDirectory(string repoRoot, out string gitDir, out string error)
        {
            gitDir = null;
            error = null;
            if (String.IsNullOrWhiteSpace(repoRoot)) return false;

            var normalizedRepo = NormalizeRepoRoot(repoRoot);
            if (normalizedRepo == null || !DiskScanner.LocalDirectoryChain(normalizedRepo))
            {
                error = "Git 仓库根路径无效或包含链接，已禁止删除";
                return false;
            }
            var dotGit = Path.Combine(normalizedRepo, ".git");
            uint attrs = GetFileAttributes(@"\\?\" + dotGit);
            if (attrs == InvalidAttributes)
            {
                int code = Marshal.GetLastWin32Error();
                if (code != 2) error = "无法核实 .git 的状态（错误 " + code + "），已禁止删除";
                return false;
            }

            if ((attrs & LinkOrCloudAttributes) != 0)
            {
                error = "Git 目录或引用文件包含重解析点或云占位符，已按安全策略禁止删除";
                return false;
            }

            if ((attrs & DirectoryAttribute) != 0)
            {
                gitDir = dotGit;
                return true;
            }

            if ((attrs & HiddenOrSystemOrDevice) != 0)
            {
                error = "Git 引用文件属性异常，已禁止删除";
                return false;
            }

            try
            {
                var pointerText = ReadPlainFileUtf8(dotGit, MaxGitPointerBytes);
                var resolved = ResolvePointerPath(normalizedRepo, pointerText);
                if (resolved == null)
                {
                    error = "无法安全解析 .git 引用文件的本地 gitdir 路径，已禁止删除";
                    return false;
                }

                PortableCopy.LocalPath(resolved.Substring(0, 3));
                if (!IsPlainDirectoryHierarchy(resolved))
                {
                    error = "无法安全访问 .git 引用指向的 gitdir 目录，已禁止删除";
                    return false;
                }

                gitDir = resolved;
                return true;
            }
            catch (IOException)
            {
                error = "无法安全读取 .git 引用文件（Worktree/Submodule），已禁止删除";
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                error = "无权读取 .git 引用文件，已禁止删除";
                return false;
            }
            catch (ArgumentException)
            {
                error = "无法安全解析 .git 引用路径，已禁止删除";
                return false;
            }
        }

        internal static bool IndexUncontended(string path)
        {
            if (String.IsNullOrEmpty(path) || DiskScanner.LocalScanPath(path) != path) return false;
            uint attrs = GetFileAttributes(@"\\?\" + path + ".lock");
            return attrs == InvalidAttributes && Marshal.GetLastWin32Error() == 2;
        }

        public static GitIndexSnapshot ReadForRepo(string repoRoot)
        {
            var normalizedRepo = NormalizeRepoRoot(repoRoot);
            if (normalizedRepo == null) return GitIndexSnapshot.Unverifiable(repoRoot, "仓库根路径无效，已禁止删除");

            string gitDir;
            string resolveError;
            if (!TryResolveGitDirectory(normalizedRepo, out gitDir, out resolveError))
            {
                if (!String.IsNullOrEmpty(resolveError))
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, resolveError);
                return GitIndexSnapshot.None();
            }

            var indexPath = Path.Combine(gitDir, "index");
            uint attrs = GetFileAttributes(@"\\?\" + indexPath);
            if (attrs == InvalidAttributes)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 2 || err == 3)
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, "Git 索引缺失，无法确认受跟踪文件，已禁止删除");
                return GitIndexSnapshot.Unverifiable(normalizedRepo,
                    "无法检查 .git/index（错误 " + err + "），为防止误删受版本控制文件已禁止删除");
            }

            if ((attrs & (DirectoryAttribute | LinkOrCloudAttributes | HiddenOrSystemOrDevice)) != 0)
            {
                return GitIndexSnapshot.Unverifiable(normalizedRepo,
                    "无法安全读取 .git/index（存在重解析点、云占位符或异常属性），已禁止删除");
            }

            try
            {
                if (!IndexUncontended(indexPath))
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, "Git 索引锁存在或无法核实，已禁止删除");
                var data = ReadPlainFileBytes(indexPath, MaxGitIndexBytes);
                var snapshot = ParseIndexBytes(normalizedRepo, gitDir, data);
                return IndexUncontended(indexPath) ? snapshot :
                    GitIndexSnapshot.Unverifiable(normalizedRepo, "读取过程中出现 Git 索引锁，已禁止删除");
            }
            catch (IOException error)
            {
                return GitIndexSnapshot.Unverifiable(normalizedRepo,
                    "无法读取 .git/index：" + error.Message + "，为防止误删受版本控制文件已禁止删除");
            }
            catch (UnauthorizedAccessException)
            {
                return GitIndexSnapshot.Unverifiable(normalizedRepo,
                    "无权读取 .git/index，为防止误删受版本控制文件已禁止删除");
            }
        }

        internal static GitIndexSnapshot ParseIndexBytes(string repoRoot, string gitDir, byte[] data)
        {
            if (data == null || data.Length < 32)
                return GitIndexSnapshot.Unverifiable(repoRoot, ".git/index 文件内容过短或已损坏，已禁止删除");

            if (data[0] != (byte)'D' || data[1] != (byte)'I' || data[2] != (byte)'R' || data[3] != (byte)'C')
                return GitIndexSnapshot.Unverifiable(repoRoot, ".git/index 文件头无效，已禁止删除");

            uint version = ReadUInt32BigEndian(data, 4);
            if (version != 2 && version != 3)
            {
                return GitIndexSnapshot.Unverifiable(repoRoot,
                    "当前 .git/index 版本（v" + version + "）不受支持，为防止误删受版本控制文件已禁止删除");
            }

            uint entryCount = ReadUInt32BigEndian(data, 8);
            int entriesEnd = data.Length - 20;
            try
            {
                using (var sha = System.Security.Cryptography.SHA1.Create())
                {
                    var digest = sha.ComputeHash(data, 0, entriesEnd);
                    for (int i = 0; i < digest.Length; i++)
                        if (digest[i] != data[entriesEnd + i])
                            return GitIndexSnapshot.Unverifiable(repoRoot, "Git 索引校验失败或摘要格式不支持，已禁止删除");
                }
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return GitIndexSnapshot.Unverifiable(repoRoot, "无法校验 Git 索引，已禁止删除");
            }
            if ((long)entryCount * 64L > entriesEnd - 12L)
                return GitIndexSnapshot.Unverifiable(repoRoot, ".git/index 条目数量异常或文件已截断，已禁止删除");

            var normalizedRepo = NormalizeRepoRoot(repoRoot);
            if (normalizedRepo == null) return GitIndexSnapshot.Unverifiable(repoRoot, "仓库根路径无效，已禁止删除");
            var repoPrefix = RepoPrefix(normalizedRepo);
            var trackedFiles = new string[(int)entryCount];

            int offset = 12;
            for (uint i = 0; i < entryCount; i++)
            {
                int entryStart = offset;
                if (entryStart + 62 > entriesEnd)
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 条目数据不完整，已禁止删除");

                ushort flags = ReadUInt16BigEndian(data, entryStart + 60);
                int nameLen = flags & 0x0FFF;
                bool extended = (flags & 0x4000) != 0;

                int nameStart;
                if (extended)
                {
                    if (version == 2)
                        return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index v2 包含无效扩展标志，已禁止删除");
                    if (entryStart + 64 > entriesEnd)
                        return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index v3 扩展条目截断，已禁止删除");
                    nameStart = entryStart + 64;
                }
                else
                {
                    nameStart = entryStart + 62;
                }

                int actualNameLen;
                if (nameLen < 0x0FFF)
                {
                    if (nameStart + nameLen >= entriesEnd || data[nameStart + nameLen] != 0)
                        return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 条目路径格式异常，已禁止删除");
                    actualNameLen = nameLen;
                }
                else
                {
                    int scan = nameStart;
                    while (scan < entriesEnd && data[scan] != 0) scan++;
                    if (scan >= entriesEnd)
                        return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 长路径条目缺少结束符，已禁止删除");
                    actualNameLen = scan - nameStart;
                }

                if (actualNameLen == 0 || actualNameLen > 4 * 32760 ||
                    (nameLen == 0x0FFF && actualNameLen < 0x0FFF))
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 条目路径长度异常，已禁止删除");
                string relGit;
                try { relGit = StrictUtf8.GetString(data, nameStart, actualNameLen); }
                catch (DecoderFallbackException)
                {
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, "无法无损解码 Git 跟踪路径，已禁止删除");
                }
                var relWin = relGit.Replace('/', '\\');
                var full = repoPrefix + relWin;
                if (relGit.IndexOf('\\') >= 0 || DiskScanner.LocalScanPath(full) != full ||
                    (full + "\\").IndexOf(@"\.git\", StringComparison.OrdinalIgnoreCase) >= 0)
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 含不明确的跟踪路径，已禁止删除");
                trackedFiles[i] = relWin;

                int entryBytesNoNul = (nameStart + actualNameLen) - entryStart;
                int paddedLen = (entryBytesNoNul + 8) & ~7;
                if (entryStart + paddedLen > entriesEnd)
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 条目对齐边界超出范围，已禁止删除");
                for (int pad = nameStart + actualNameLen; pad < entryStart + paddedLen; pad++)
                    if (data[pad] != 0) return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 条目填充损坏，已禁止删除");
                offset = entryStart + paddedLen;
            }

            while (offset < entriesEnd)
            {
                if (offset + 8 > entriesEnd)
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 扩展区头部不完整，已禁止删除");

                byte b0 = data[offset];
                byte b1 = data[offset + 1];
                byte b2 = data[offset + 2];
                byte b3 = data[offset + 3];
                if (b0 == 0x6C && b1 == 0x69 && b2 == 0x6E && b3 == 0x6B)
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, "检测到 Git split-index，无法完整核实受版本控制文件，已禁止删除");

                if (b0 < 'A' || b0 > 'Z')
                {
                    var sig = new String(new[]
                    {
                        b0 >= 0x20 && b0 <= 0x7E ? (char)b0 : '?',
                        b1 >= 0x20 && b1 <= 0x7E ? (char)b1 : '?',
                        b2 >= 0x20 && b2 <= 0x7E ? (char)b2 : '?',
                        b3 >= 0x20 && b3 <= 0x7E ? (char)b3 : '?'
                    });
                    return GitIndexSnapshot.Unverifiable(normalizedRepo,
                        "检测到强制性或无效的 Git 索引扩展（" + sig + "），无法完整核实受版本控制文件，已禁止删除");
                }

                uint extSize = ReadUInt32BigEndian(data, offset + 4);
                long nextOffset = (long)offset + 8L + extSize;
                if (nextOffset > entriesEnd)
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 扩展区长度越界或已损坏，已禁止删除");
                offset = (int)nextOffset;
            }

            return GitIndexSnapshot.Verified(normalizedRepo, gitDir, trackedFiles);
        }

        private static string ReadPlainFileUtf8(string path, int maxBytes)
        {
            var bytes = ReadPlainFileBytes(path, maxBytes);
            return StrictUtf8.GetString(bytes);
        }

        private static byte[] ReadPlainFileBytes(string path, int maxBytes)
        {
            using (var pin = DiskScanner.PinReachableDirectory(DiskScanner.LocalParent(path), new ScanResult()))
            {
                if (pin == null) throw new IOException("Git 文件的父目录不可核实。");
                using (var stream = FileIdentity.OpenLocalDataRead(path))
                {
                    var size = stream.Length;
                    if (size < 0 || size > maxBytes) throw new IOException("文件体积超过安全解析上限");
                    var buffer = new byte[(int)size];
                    int readTotal = 0;
                    while (readTotal < buffer.Length)
                    {
                        int n = stream.Read(buffer, readTotal, buffer.Length - readTotal);
                        if (n <= 0) throw new IOException("读取文件内容不完整");
                        readTotal += n;
                    }
                    return buffer;
                }
            }
        }

        internal static string ResolvePointerPath(string repoRoot, string text)
        {
            const string directive = "gitdir: ";
            var parent = NormalizeRepoRoot(repoRoot);
            if (parent == null || String.IsNullOrEmpty(text) || !text.StartsWith(directive, StringComparison.Ordinal))
                return null;
            string target = text.Substring(directive.Length).TrimEnd('\r', '\n').Replace('/', '\\');
            if (target.Length == 0 || target != target.Trim() || target[0] == '\\') return null;
            if (target.Length >= 2 && target[1] == ':')
            {
                var absolute = DiskScanner.LocalScanPath(target);
                return absolute != null && absolute.Length > 3 ? absolute : null;
            }

            // Resolve worktree-relative "../" prefixes without drive-relative or current-directory expansion.
            while (target.StartsWith(".\\", StringComparison.Ordinal) || target.StartsWith("..\\", StringComparison.Ordinal))
            {
                if (target[1] == '.')
                {
                    parent = DiskScanner.LocalParent(parent);
                    if (parent == null) return null;
                    target = target.Substring(3);
                }
                else target = target.Substring(2);
            }
            if (target.Length == 0) return null;
            return DiskScanner.LocalScanPath(RepoPrefix(parent) + target);
        }

        private static bool IsPlainDirectoryHierarchy(string dirPath)
        {
            return DiskScanner.LocalDirectoryChain(dirPath);
        }

        private static uint ReadUInt32BigEndian(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24) |
                   ((uint)data[offset + 1] << 16) |
                   ((uint)data[offset + 2] << 8) |
                   (uint)data[offset + 3];
        }

        private static ushort ReadUInt16BigEndian(byte[] data, int offset)
        {
            return (ushort)(((uint)data[offset] << 8) | (uint)data[offset + 1]);
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);
    }
}
