using Microsoft.Win32.SafeHandles;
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

        private readonly HashSet<string> trackedFiles;
        private readonly Dictionary<string, string> trackedDirSamples;

        private GitIndexSnapshot(string repoRoot, string gitDirectory, bool hasGit, string unverifiableReason,
            HashSet<string> trackedFiles, Dictionary<string, string> trackedDirSamples)
        {
            RepoRoot = repoRoot;
            GitDirectory = gitDirectory;
            HasGit = hasGit;
            UnverifiableReason = unverifiableReason;
            this.trackedFiles = trackedFiles ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            this.trackedDirSamples = trackedDirSamples ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public static GitIndexSnapshot None()
        {
            return new GitIndexSnapshot(null, null, false, null, null, null);
        }

        public static GitIndexSnapshot EmptyVerified(string repoRoot, string gitDirectory)
        {
            return new GitIndexSnapshot(repoRoot, gitDirectory, true, null, null, null);
        }

        public static GitIndexSnapshot Unverifiable(string repoRoot, string reason)
        {
            return new GitIndexSnapshot(repoRoot, null, true,
                String.IsNullOrWhiteSpace(reason) ? "无法核实 .git/index 状态，为防止误删受版本控制文件已禁止删除。" : reason,
                null, null);
        }

        public string CheckArtifactBlock(string artifactPath)
        {
            if (!HasGit) return null;
            if (IsUnverifiable) return UnverifiableReason;
            if (String.IsNullOrWhiteSpace(artifactPath)) return null;

            var norm = artifactPath.TrimEnd('\\');
            string sample;
            if (trackedDirSamples.TryGetValue(norm, out sample))
                return "包含受版本控制文件（不可删除）：" + sample;
            if (trackedFiles.Contains(norm))
                return "路径本身为 Git 跟踪文件（不可删除）：" + norm;

            var prefix = norm + "\\";
            foreach (var file in trackedFiles)
            {
                if (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return "包含受版本控制文件（不可删除）：" + file;
            }
            return null;
        }

        internal static GitIndexSnapshot Verified(string repoRoot, string gitDirectory,
            HashSet<string> trackedFiles, Dictionary<string, string> trackedDirSamples)
        {
            return new GitIndexSnapshot(repoRoot, gitDirectory, true, null, trackedFiles, trackedDirSamples);
        }
    }

    internal static class GitIndexReader
    {
        private const uint InvalidAttributes = 0xffffffff;
        private const uint DirectoryAttribute = 0x10;
        private const uint HiddenOrSystemOrDevice = 0x4 | 0x40;
        private const uint LinkOrCloudAttributes = 0x400 | 0x1000 | 0x40000 | 0x400000;
        private const uint ReadAttributes = 0x80;
        private const uint ReadData = 0x1;
        private const uint ShareAll = 7;
        private const uint OpenExisting = 3;
        private const uint OpenReparsePoint = 0x00200000;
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
            if (String.IsNullOrWhiteSpace(path)) return null;
            var full = Path.GetFullPath(path);
            return full.Length > 3 ? full.TrimEnd('\\') : full;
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
            if (String.IsNullOrWhiteSpace(startDir)) return repos;
            string cursor;
            try
            {
                cursor = NormalizeRepoRoot(startDir);
            }
            catch (Exception)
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
                var parent = Path.GetDirectoryName(cursor);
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
            var dotGit = Path.Combine(normalizedRepo, ".git");
            uint attrs = GetFileAttributes(@"\\?\" + dotGit);
            if (attrs == InvalidAttributes) return false;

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
                if (String.IsNullOrWhiteSpace(pointerText))
                {
                    error = "无法安全解析 .git 引用文件（内容为空），已禁止删除";
                    return false;
                }

                string firstLine = null;
                using (var reader = new StringReader(pointerText))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length > 0)
                        {
                            firstLine = trimmed;
                            break;
                        }
                    }
                }

                if (firstLine == null || !firstLine.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    error = "无法安全解析 .git 引用文件（缺少 gitdir 指令），已禁止删除";
                    return false;
                }

                var rawTarget = firstLine.Substring("gitdir:".Length).Trim().Replace('/', '\\');
                if (String.IsNullOrWhiteSpace(rawTarget))
                {
                    error = "无法安全解析 .git 引用文件（gitdir 路径为空），已禁止删除";
                    return false;
                }

                var resolved = Path.IsPathRooted(rawTarget)
                    ? Path.GetFullPath(rawTarget)
                    : Path.GetFullPath(Path.Combine(normalizedRepo, rawTarget));
                resolved = resolved.TrimEnd('\\');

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

        public static GitIndexSnapshot ReadForRepo(string repoRoot)
        {
            if (String.IsNullOrWhiteSpace(repoRoot)) return GitIndexSnapshot.None();
            var normalizedRepo = NormalizeRepoRoot(repoRoot);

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
                var data = ReadPlainFileBytes(indexPath, MaxGitIndexBytes);
                return ParseIndexBytes(normalizedRepo, gitDir, data);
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
            var repoPrefix = RepoPrefix(normalizedRepo);
            var trackedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var trackedDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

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

                if (actualNameLen > 0)
                {
                    var relGit = Encoding.UTF8.GetString(data, nameStart, actualNameLen);
                    var relWin = relGit.Replace('/', '\\').TrimStart('\\');
                    if (relWin.Length > 0)
                    {
                        var full = Path.Combine(normalizedRepo, relWin);
                        trackedFiles.Add(full);

                        var dir = Path.GetDirectoryName(full);
                        while (!String.IsNullOrEmpty(dir) &&
                            dir.Length >= repoPrefix.Length &&
                            dir.StartsWith(repoPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            var normDir = NormalizeRepoRoot(dir);
                            if (!trackedDirs.ContainsKey(normDir))
                                trackedDirs[normDir] = relWin;
                            var next = Path.GetDirectoryName(normDir);
                            if (String.IsNullOrEmpty(next) || String.Equals(next, normDir, StringComparison.OrdinalIgnoreCase))
                                break;
                            dir = next;
                        }
                    }
                }

                int entryBytesNoNul = (nameStart + actualNameLen) - entryStart;
                int paddedLen = (entryBytesNoNul + 8) & ~7;
                if (entryStart + paddedLen > entriesEnd)
                    return GitIndexSnapshot.Unverifiable(normalizedRepo, ".git/index 条目对齐边界超出范围，已禁止删除");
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

            return GitIndexSnapshot.Verified(normalizedRepo, gitDir, trackedFiles, trackedDirs);
        }

        private static string ReadPlainFileUtf8(string path, int maxBytes)
        {
            var bytes = ReadPlainFileBytes(path, maxBytes);
            return Encoding.UTF8.GetString(bytes);
        }

        private static byte[] ReadPlainFileBytes(string path, int maxBytes)
        {
            using (var handle = CreateFile(@"\\?\" + path, ReadAttributes | ReadData, ShareAll,
                IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                    throw new IOException("无法打开文件（错误 " + Marshal.GetLastWin32Error() + "）");

                ByHandle info;
                if (!GetFileInformationByHandle(handle, out info))
                    throw new IOException("无法核实文件属性");
                if ((info.Attributes & (DirectoryAttribute | LinkOrCloudAttributes | HiddenOrSystemOrDevice)) != 0)
                    throw new IOException("文件包含重解析点或非普通文件属性");

                long size = ((long)info.SizeHigh << 32) | info.SizeLow;
                if (size > maxBytes)
                    throw new IOException("文件体积超过安全解析上限");

                using (var stream = new FileStream(handle, FileAccess.Read, 8192, false))
                {
                    var buffer = new byte[(int)size];
                    int readTotal = 0;
                    while (readTotal < buffer.Length)
                    {
                        int n = stream.Read(buffer, readTotal, buffer.Length - readTotal);
                        if (n <= 0) break;
                        readTotal += n;
                    }
                    if (readTotal != buffer.Length)
                        throw new IOException("读取文件内容不完整");
                    return buffer;
                }
            }
        }

        private static bool IsPlainDirectoryHierarchy(string dirPath)
        {
            if (String.IsNullOrWhiteSpace(dirPath)) return false;
            var cursor = NormalizeRepoRoot(dirPath);
            while (!String.IsNullOrEmpty(cursor))
            {
                uint attrs = GetFileAttributes(@"\\?\" + cursor);
                if (attrs == InvalidAttributes || (attrs & LinkOrCloudAttributes) != 0 || (attrs & DirectoryAttribute) == 0)
                    return false;
                if (cursor.Length <= 3) break;
                var parent = Path.GetDirectoryName(cursor);
                if (String.IsNullOrEmpty(parent) || String.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                    break;
                cursor = NormalizeRepoRoot(parent);
            }
            return true;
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

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandle
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandle data);
    }
}
