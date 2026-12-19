using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace DiskDesk
{
    internal sealed class CopyEntry
    {
        public readonly string Relative;
        public readonly bool IsFolder;
        public readonly long Bytes;
        public readonly DateTime Changed;

        public CopyEntry(string relative, bool folder, long bytes, DateTime changed)
        {
            Relative = relative;
            IsFolder = folder;
            Bytes = bytes;
            Changed = changed;
        }
    }

    internal sealed class CopyPlan
    {
        public readonly string Source;
        public readonly string Parent;
        public readonly string Destination;
        public readonly long Bytes;
        public readonly int FileCount;
        public readonly long Available;
        public readonly string Block;
        internal readonly List<CopyEntry> Entries;

        public CopyPlan(string source, string parent, string destination, List<CopyEntry> entries, DriveInfo drive)
        {
            Source = source;
            Parent = parent;
            Destination = destination;
            Entries = entries;
            Bytes = entries.Sum(entry => entry.Bytes);
            FileCount = entries.Count(entry => !entry.IsFolder);
            Available = drive.AvailableFreeSpace;
            if (FileCount == 0) Block = "源目录中没有文件。";
            else if (Available < Bytes) Block = "目标卷的可用空间小于待复制文件大小。";
            else if (drive.DriveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase) && entries.Any(entry => entry.Bytes > UInt32.MaxValue))
                Block = "目标卷为 FAT32，源目录中有超过单文件大小上限的文件。";
        }

        internal CopyPlan(string source, string parent, string destination, List<CopyEntry> entries, long available, string block)
        {
            Source = source;
            Parent = parent;
            Destination = destination;
            Entries = entries ?? new List<CopyEntry>();
            Bytes = Entries.Sum(entry => entry.Bytes);
            FileCount = Entries.Count(entry => !entry.IsFolder);
            Available = available;
            Block = block;
        }
    }

    internal static class PortableCopy
    {
        private const uint UnsafeAttributes = (uint)(FileAttributes.ReparsePoint | FileAttributes.Offline) | 0x40000U | 0x400000U;
        private const int ChunkSize = 256 * 1024;
        private const uint CopyFailIfExists = 0x1;
        private const uint CopySymlink = 0x800;
        private const uint ProgressStop = 2;

        private sealed class StagedEntry
        {
            public readonly string Relative;
            public readonly bool Directory;
            public CopyObject? Created;
            public CopyObject? Verified;
            public byte[] Digest;

            public StagedEntry(string relative, bool directory)
            {
                Relative = relative;
                Directory = directory;
            }
        }

        public static CopyPlan Prepare(string source, string targetParent, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            source = LocalPath(source);
            targetParent = LocalPath(targetParent);
            if (source.Length <= 3) throw new IOException("请选择软件文件夹。");
            if (Within(source, targetParent)) throw new IOException("目标位置不能位于源文件夹内。");
            return PrepareTo(source, Path.Combine(targetParent, Path.GetFileName(source)), targetParent, token);
        }

        internal static CopyPlan PrepareNamed(string source, string targetParent, string destinationName, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            source = LocalPath(source);
            targetParent = LocalPath(targetParent);
            if (source.Length <= 3) throw new IOException("请选择软件文件夹。");
            if (String.IsNullOrWhiteSpace(destinationName)) throw new IOException("目标目录名称无效。");
            var destination = Path.Combine(targetParent, destinationName);
            if (Within(source, targetParent) || Within(source, destination) || Within(destination, source))
                throw new IOException("源目录与目标位置不能重叠或互为父子目录。");
            return PrepareTo(source, destination, targetParent, token);
        }

        private static CopyPlan PrepareTo(string source, string destination, string targetParent, CancellationToken token)
        {
            RequireDirectory(source);
            RequireDirectory(targetParent);
            RequireAbsent(destination);
            var entries = ReadTree(source, token);
            return new CopyPlan(source, targetParent, destination, entries, new DriveInfo(Path.GetPathRoot(targetParent)));
        }

        internal sealed class ReadStamp
        {
            private readonly CopyObject identity;
            private readonly byte[] digest;

            public ReadStamp(CopyObject identity, byte[] digest)
            {
                this.identity = identity;
                this.digest = digest;
            }

            internal CopyObject Identity { get { return identity; } }
            internal bool IsFile { get { return digest != null; } }

            internal bool IsRevision(CopyObject stamp) { return identity.SameRevision(stamp); }

            internal void WriteContent(BinaryWriter writer)
            {
                writer.Write(digest != null);
                if (digest != null) writer.Write(digest);
            }

            public bool Matches(ReadStamp other)
            {
                if (digest == null) return other.digest == null && identity.SameObject(other.identity);
                return other.digest != null && identity.SameRevision(other.identity) && digest.SequenceEqual(other.digest);
            }

            public bool SameContent(ReadStamp other)
            {
                if (digest == null) return other.digest == null;
                return other.digest != null && digest.SequenceEqual(other.digest);
            }
        }

        internal static string Fingerprint(Dictionary<string, ReadStamp> stamps)
        {
            using (var sha = SHA256.Create())
            using (var sink = new CryptoStream(System.IO.Stream.Null, sha, CryptoStreamMode.Write))
            using (var writer = new BinaryWriter(sink))
            {
                foreach (var item in stamps.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.Write(item.Key);
                    item.Value.WriteContent(writer);
                }
                writer.Flush();
                sink.FlushFinalBlock();
                return Convert.ToBase64String(sha.Hash);
            }
        }

        internal static Dictionary<string, ReadStamp> ReadSourceStamps(CopyPlan plan, CancellationToken token)
        {
            bool ignored;
            return ReadStamps(plan.Source, plan.Entries, token, false, out ignored);
        }

        internal static Dictionary<string, ReadStamp> ReadTreeStamps(string folder, CancellationToken token)
        {
            bool ignored;
            return ReadStamps(folder, ReadTree(folder, token, false), token, false, out ignored);
        }

        internal static Dictionary<string, ReadStamp> ReadTreeStampsForLegacyBackup(string folder, CancellationToken token, out bool hasInternalHardLinks)
        {
            return ReadStamps(folder, ReadTree(folder, token, true), token, true, out hasInternalHardLinks);
        }

        private static Dictionary<string, ReadStamp> ReadStamps(string root, List<CopyEntry> entries, CancellationToken token,
            bool allowInternalHardLinks, out bool hasInternalHardLinks)
        {
            hasInternalHardLinks = false;
            CopyObject.ReadPlainDirectoryNoAds(root);
            var stamps = new Dictionary<string, ReadStamp>(StringComparer.Ordinal);
            var bytes = new byte[ChunkSize];
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.Combine(root, entry.Relative);
                if (entry.IsFolder)
                {
                    stamps.Add(entry.Relative, new ReadStamp(CopyObject.ReadPlainDirectoryNoAds(path), null));
                    continue;
                }
                RequireDirectory(Path.GetDirectoryName(path));
                PlainAttributes(path);
                using (var stream = Stream(path))
                {
                    var before = CopyObject.ReadStream(stream, path);
                    if (before.Links == 0)
                        throw new IOException("文件硬链接计数无效：" + path);
                    if (!allowInternalHardLinks && before.Links != 1)
                        throw new IOException("文件存在多处硬链接，无法安全迁移或核验：" + path);
                    if (!FileIdentity.SingleStream(stream.SafeFileHandle))
                        throw new IOException("文件存在附加数据流或无法核实：" + path);
                    if (stream.Length != entry.Bytes || File.GetLastWriteTimeUtc(path) != entry.Changed)
                        throw new IOException("读取时文件已变化：" + entry.Relative);
                    var digest = Hash(stream, token, bytes);
                    if (!before.SameRevision(CopyObject.ReadStream(stream, path)))
                        throw new IOException("读取时文件已变化：" + entry.Relative);
                    stamps.Add(entry.Relative, new ReadStamp(before, digest));
                }
            }
            if (allowInternalHardLinks)
            {
                var internalCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var kv in stamps)
                {
                    if (!kv.Value.IsFile) continue;
                    string key = kv.Value.Identity.Key;
                    int count;
                    internalCounts.TryGetValue(key, out count);
                    internalCounts[key] = count + 1;
                }
                foreach (var kv in stamps)
                {
                    if (!kv.Value.IsFile) continue;
                    uint links = kv.Value.Identity.Links;
                    int internalCount = internalCounts[kv.Value.Identity.Key];
                    if (links == 0 || links > (uint)internalCount)
                        throw new IOException("备份包含指向目录外部的硬链接，已阻止回滚：" + kv.Key);
                    if (links != (uint)internalCount)
                        throw new IOException("备份文件硬链接计数异常，已阻止回滚：" + kv.Key);
                    if (links > 1)
                        hasInternalHardLinks = true;
                }
            }
            ConfirmSource(root, entries, token, allowInternalHardLinks);
            return stamps;
        }

        public static void Execute(CopyPlan plan, CancellationToken token, Action<string> report, Action beforePublish = null)
        {
            ExecuteWithRecovery(plan, token, report, beforePublish);
        }

        // Return a guarded rename for callers that need to commit configuration after publishing.
        internal static Action<string> ExecuteWithRecovery(CopyPlan plan, CancellationToken token,
            Action<string> report, Action beforePublish)
        {
            token.ThrowIfCancellationRequested();
            if (plan.Block != null) throw new IOException(plan.Block);
            RequireDirectory(plan.Source);
            var drive = ConfirmDestination(plan);
            ConfirmSource(plan, token);

            var stage = Path.Combine(plan.Parent, ".DiskDesk-" + Guid.NewGuid().ToString("N"));
            var root = CreateStageDirectory(stage, "");
            bool stableIds = drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ||
                drive.DriveFormat.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
            var staged = new Dictionary<string, StagedEntry>(StringComparer.Ordinal);
            bool published = false;
            try
            {
                var bytes = new byte[ChunkSize];
                int copied = 0;
                foreach (var entry in plan.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    var destination = Path.Combine(stage, entry.Relative);
                    var parent = Path.GetDirectoryName(entry.Relative);
                    var parentEntry = String.IsNullOrEmpty(parent) ? root : staged[parent];
                    if (!CopyObject.ReadPath(Path.GetDirectoryName(destination), true).SameObject(parentEntry.Created.Value))
                        throw new IOException("临时目录在复制期间已被替换：" + Path.GetDirectoryName(destination));
                    if (entry.IsFolder)
                    {
                        staged.Add(entry.Relative, CreateStageDirectory(destination, entry.Relative));
                        continue;
                    }
                    if (report != null && (copied % 32 == 0 || copied + 1 == plan.FileCount))
                        report("正在复制和校验 " + (copied + 1) + " / " + plan.FileCount + " · " + entry.Relative);
                    token.ThrowIfCancellationRequested();
                    RequireAbsent(destination);
                    var pending = new StagedEntry(entry.Relative, false);
                    staged.Add(entry.Relative, pending);
                    CopyAndVerify(Path.Combine(plan.Source, entry.Relative), destination, entry, pending, token, bytes);
                    copied++;
                }
                ConfirmSource(plan, token);
                VerifyStage(stage, root, staged, true, true, token);
                token.ThrowIfCancellationRequested();
                if (beforePublish != null) beforePublish();
                token.ThrowIfCancellationRequested();
                Directory.Move(stage, plan.Destination);
                published = true;
                // Re-check the published tree before reporting success. A late outside change is
                // reported without attempting to delete or replace anything in the published directory.
                VerifyStage(plan.Destination, root, staged, stableIds, !stableIds, CancellationToken.None);
                if (!stableIds) return null;
                return recoveryPath =>
                {
                    VerifyStage(plan.Destination, root, staged, true, false, CancellationToken.None);
                    if (beforePublish != null) beforePublish();
                    CopyObject.RenameOwnedDirectory(plan.Destination, recoveryPath, root.Created.Value.Key);
                };
            }
            catch (Exception error)
            {
                if (published)
                    throw new IOException("目标目录已生成，但最终校验未通过，请核对：" + plan.Destination + " · " + error.Message, error);
                if (!stableIds || !RemoveTemporary(stage, root, staged.Values))
                    throw new IOException(error.Message + "。已保留无法确认归属的临时内容：" + stage, error);
                throw;
            }
        }

        private static void ConfirmSource(CopyPlan plan, CancellationToken token)
        {
            ConfirmSource(plan.Source, plan.Entries, token);
        }

        private static void ConfirmSource(string root, List<CopyEntry> entries, CancellationToken token, bool allowHardLinks = false)
        {
            var latest = ReadTree(root, token, allowHardLinks).ToDictionary(entry => entry.Relative, StringComparer.Ordinal);
            if (latest.Count != entries.Count) throw new IOException("源目录已发生变化，请重新检查。");
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                CopyEntry actual;
                if (!latest.TryGetValue(entry.Relative, out actual) || actual.IsFolder != entry.IsFolder ||
                    actual.Bytes != entry.Bytes || actual.Changed != entry.Changed)
                    throw new IOException("源目录已发生变化，请重新检查：" + entry.Relative);
            }
        }

        internal static DriveInfo ConfirmDestination(CopyPlan plan)
        {
            RequireDirectory(plan.Parent);
            RequireAbsent(plan.Destination);
            var drive = new DriveInfo(Path.GetPathRoot(plan.Parent));
            if (drive.AvailableFreeSpace < plan.Bytes) throw new IOException("目标卷可用空间已不足。请重新检查。");
            return drive;
        }

        private static List<CopyEntry> ReadTree(string root, CancellationToken token)
        {
            return ReadTree(root, token, false);
        }

        private static List<CopyEntry> ReadTree(string root, CancellationToken token, bool allowHardLinks)
        {
            var entries = new List<CopyEntry>();
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var current = pending.Pop();
                RequireDirectory(current);
                foreach (var item in Directory.EnumerateFileSystemEntries(current))
                {
                    token.ThrowIfCancellationRequested();
                    var attributes = PlainAttributes(item);
                    var relative = item.Substring(root.Length + 1);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        entries.Add(new CopyEntry(relative, true, 0, Directory.GetLastWriteTimeUtc(item)));
                        pending.Push(item);
                    }
                    else
                    {
                        var stamp = CopyObject.ReadPath(item, false);
                        if (stamp.Links == 0)
                            throw new IOException("文件硬链接计数无效：" + item);
                        if (!allowHardLinks && stamp.Links != 1)
                            throw new IOException("目录包含多处硬链接文件，无法安全迁移：" + item);
                        var info = new FileInfo(item);
                        entries.Add(new CopyEntry(relative, false, info.Length, info.LastWriteTimeUtc));
                    }
                }
            }
            return entries;
        }

        private static void CopyAndVerify(string source, string destination, CopyEntry entry, StagedEntry stage, CancellationToken token, byte[] bytes)
        {
            RequireDirectory(Path.GetDirectoryName(source));
            PlainAttributes(source);
            using (var input = Stream(source))
            {
                var sourceStamp = CopyObject.ReadStream(input, source);
                if (sourceStamp.Links != 1)
                    throw new IOException("源文件存在多处硬链接，无法安全迁移：" + entry.Relative);
                if (input.Length != entry.Bytes || File.GetLastWriteTimeUtc(source) != entry.Changed)
                    throw new IOException("源文件已发生变化，请重新检查：" + entry.Relative);
                CopyProgress onCopy = (total, transferred, streamSize, streamTransferred, stream, reason, from, to, state) =>
                {
                    if (!stage.Created.HasValue)
                        using (var handle = new SafeFileHandle(to, false))
                        {
                            CopyObject stamp;
                            if (CopyObject.ReadHandle(handle, false, out stamp)) stage.Created = stamp;
                        }
                    return token.IsCancellationRequested ? ProgressStop : 0;
                };
                CopyObject.NotifyTestContentRead();
                if (!CopyFileEx(NativePath(source), NativePath(destination), onCopy, IntPtr.Zero, IntPtr.Zero, CopyFailIfExists | CopySymlink))
                {
                    int code = Marshal.GetLastWin32Error();
                    token.ThrowIfCancellationRequested();
                    throw new IOException("无法复制 " + entry.Relative + "：" + new Win32Exception(code).Message);
                }
                PlainAttributes(destination);
                using (var output = Stream(destination))
                {
                    var identity = CopyObject.ReadStream(output, destination);
                    if (identity.Links != 1)
                        throw new IOException("目标文件存在多处硬链接：" + entry.Relative);
                    if (!stage.Created.HasValue || !identity.SameObject(stage.Created.Value))
                        throw new IOException("无法确认本次复制的目标文件：" + entry.Relative);
                    stage.Digest = Hash(input, token, bytes);
                    if (input.Length != output.Length)
                        throw new IOException("文件内容校验失败：" + entry.Relative);
                    stage.Verified = identity;
                }
            }
        }

        private static StagedEntry CreateStageDirectory(string path, string relative)
        {
            CreateNewDirectory(path);
            return new StagedEntry(relative, true) { Created = CopyObject.ReadPath(path, true) };
        }

        private static void VerifyStage(string folder, StagedEntry root, Dictionary<string, StagedEntry> staged,
            bool sameIdentity, bool hashFiles, CancellationToken token)
        {
            if (sameIdentity && !CopyObject.ReadPath(folder, true).SameObject(root.Created.Value))
                throw new IOException("临时目录已被替换：" + folder);
            var entries = ReadTree(folder, token);
            if (entries.Count != staged.Count)
                throw new IOException("目标文件清单在复制期间已发生变化。");
            var bytes = hashFiles ? new byte[ChunkSize] : null;
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                StagedEntry expected;
                var path = Path.Combine(folder, entry.Relative);
                if (!staged.TryGetValue(entry.Relative, out expected) || entry.IsFolder != expected.Directory)
                    throw new IOException("目标项目在复制期间已发生变化：" + entry.Relative);
                if (hashFiles && !entry.IsFolder)
                {
                    using (var stream = Stream(path))
                    {
                        var now = CopyObject.ReadStream(stream, path);
                        if ((sameIdentity && !now.SameRevision(expected.Verified.Value)) ||
                            !expected.Digest.SequenceEqual(Hash(stream, token, bytes)))
                            throw new IOException("目标文件的内容在校验后已发生变化：" + entry.Relative);
                    }
                }
                else if (sameIdentity)
                {
                    var now = CopyObject.ReadPath(path, entry.IsFolder);
                    if (!(entry.IsFolder ? now.SameObject(expected.Created.Value) : now.SameRevision(expected.Verified.Value)))
                        throw new IOException("目标项目在校验后已发生变化：" + entry.Relative);
                }
            }
        }

        private static FileStream Stream(string path)
        {
            return CopyObject.OpenVerifiedReadStream(path, ChunkSize);
        }

        private static byte[] Hash(Stream stream, CancellationToken token, byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                int count;
                while ((count = stream.Read(bytes, 0, bytes.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    sha.TransformBlock(bytes, 0, count, bytes, 0);
                }
                sha.TransformFinalBlock(bytes, 0, 0);
                return sha.Hash;
            }
        }

        private static bool RemoveTemporary(string folder, StagedEntry root, IEnumerable<StagedEntry> entries)
        {
            try { if (!CopyObject.ReadPath(folder, true).SameObject(root.Created.Value)) return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            bool allRemoved = true;
            foreach (var entry in entries.OrderByDescending(item => item.Relative.Length).Concat(new[] { root }))
            {
                try
                {
                    var path = Path.Combine(folder, entry.Relative);
                    RequireDirectory(Path.GetDirectoryName(path));
                    if (!entry.Created.HasValue || !CopyObject.RemoveOwned(path, entry.Directory, entry.Created.Value, entry.Verified))
                        allRemoved = false;
                }
                catch (IOException) { allRemoved = false; }
                catch (UnauthorizedAccessException) { allRemoved = false; }
            }
            return allRemoved;
        }

        internal static string LocalPath(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) throw new IOException("请选择一个本地路径。");
            value = value.Trim().Replace('/', '\\');
            bool asciiLetter = value.Length >= 1 &&
                ((value[0] >= 'A' && value[0] <= 'Z') || (value[0] >= 'a' && value[0] <= 'z'));
            if (value.Length < 3 || !asciiLetter || value[1] != ':' || value[2] != '\\')
                throw new IOException("请选择带盘符的本地绝对路径。");
            var path = Path.GetFullPath(value);
            var drive = new DriveInfo(Path.GetPathRoot(path));
            if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable)
                throw new IOException("请选择可访问的本机磁盘或可移动卷。");
            return path.Length > 3 ? path.TrimEnd('\\') : path;
        }

        internal static bool Within(string directory, string path)
        {
            if (String.IsNullOrWhiteSpace(directory) || String.IsNullOrWhiteSpace(path)) return false;
            var normDir = directory.TrimEnd('\\');
            var normPath = path.TrimEnd('\\');
            return normPath.Equals(normDir, StringComparison.OrdinalIgnoreCase) ||
                normPath.StartsWith(normDir + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static void RequireDirectory(string path)
        {
            var part = Path.GetPathRoot(path);
            if ((PlainAttributes(part) & FileAttributes.Directory) == 0) throw new IOException("无法读取卷：" + part);
            foreach (var name in path.Substring(part.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                part = Path.Combine(part, name);
                if ((PlainAttributes(part) & FileAttributes.Directory) == 0) throw new IOException("请选择有效目录：" + part);
            }
        }

        private static FileAttributes PlainAttributes(string path)
        {
            uint attributes = CopyObject.GetRawAttributes(path);
            if ((attributes & UnsafeAttributes) != 0) throw new IOException("遇到目录链接、云占位符或离线文件，无法完整复制：" + path);
            return (FileAttributes)attributes;
        }

        private static void RequireAbsent(string path)
        {
            try { File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            throw new IOException("目标已存在，请选择其他位置：" + path);
        }

        private static void CreateNewDirectory(string path)
        {
            if (CreateDirectory(NativePath(path), IntPtr.Zero)) return;
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            throw new IOException("无法创建目标目录：" + path + " · " + error.Message, error);
        }

        private static string NativePath(string path) { return @"\\?\" + path; }

        private delegate uint CopyProgress(long total, long transferred, long streamSize, long streamTransferred,
            uint stream, uint reason, IntPtr source, IntPtr destination, IntPtr context);

        [DllImport("kernel32.dll", EntryPoint = "CopyFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CopyFileEx(string source, string destination, CopyProgress callback, IntPtr context, IntPtr cancel, uint flags);

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectory(string path, IntPtr security);
    }
}
