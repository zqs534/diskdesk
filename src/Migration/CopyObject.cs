using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DiskDesk
{
    internal struct CopyObject
    {
        private const uint ReadAttributes = 0x80;
        private const uint GenericRead = 0x80000000;
        private const uint DeleteAccess = 0x10000;
        private const uint OpenExisting = 3;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint OpenNoRecall = 0x00100000;
        private const uint BackupSemantics = 0x02000000;
        private const uint SequentialScan = 0x08000000;
        private const uint ReadOnly = (uint)FileAttributes.ReadOnly;
        private const uint CloudRecallAttributes = 0x40000U | 0x400000U;
        private const uint NotPlain = (uint)(FileAttributes.ReparsePoint | FileAttributes.Offline) | CloudRecallAttributes;

        internal static Func<string, uint?> TestAttributeOverride { get; set; }
        internal static Action TestOnContentRead { get; set; }

        internal static void NotifyTestContentRead()
        {
            var hook = TestOnContentRead;
            if (hook != null) hook();
        }

        private Identity identity;
        private long created, written, changed, bytes;
        private uint attributes;
        private uint links;

        public string Key { get { return identity.Volume.ToString("X16") + identity.High.ToString("X16") + identity.Low.ToString("X16"); } }
        internal uint Links { get { return links; } }
        internal long ByteLength { get { return bytes; } }
        internal DateTime LastWriteUtc
        {
            get
            {
                try { return DateTime.FromFileTimeUtc(written); }
                catch (ArgumentOutOfRangeException error) { throw new IOException("文件时间超出可验证范围。", error); }
            }
        }

        public bool SameObject(CopyObject other)
        {
            return identity.Volume == other.identity.Volume && identity.Low == other.identity.Low && identity.High == other.identity.High;
        }

        public bool SameRevision(CopyObject other)
        {
            return SameObject(other) && created == other.created && written == other.written && changed == other.changed &&
                bytes == other.bytes && attributes == other.attributes && links == other.links;
        }

        public static bool ReadHandle(SafeFileHandle handle, bool directory, out CopyObject result)
        {
            return ReadHandle(handle, directory, false, out result, null);
        }

        private static bool ReadHandle(SafeFileHandle handle, bool directory, bool junction, out CopyObject result, string path = null)
        {
            result = default(CopyObject);
            ByHandle info;
            if (handle == null || handle.IsClosed || handle.IsInvalid || !GetFileInformationByHandle(handle, out info)) return false;
            uint attrs = info.Attributes;
            var attrHook = TestAttributeOverride;
            if (path != null && attrHook != null)
                attrs |= attrHook(path) ?? 0U;
            if ((attrs & NotPlain) != (junction ? (uint)FileAttributes.ReparsePoint : 0)
                || ((attrs & (uint)FileAttributes.Directory) != 0) != directory) return false;
            Identity id;
            if (!GetFileInformationByHandleEx(handle, 18, out id, Marshal.SizeOf(typeof(Identity))))
                id = new Identity { Volume = info.Volume, Low = ((ulong)info.IndexHigh << 32) | info.IndexLow };
            if ((id.Low | id.High) == 0) return false;
            Basic basic;
            if (!GetBasic(handle, 0, out basic, Marshal.SizeOf(typeof(Basic)))) return false;
            result = new CopyObject
            {
                identity = id, created = ((long)info.CreationHigh << 32) | info.CreationLow,
                written = ((long)info.WriteHigh << 32) | info.WriteLow, changed = basic.Change,
                bytes = ((long)info.SizeHigh << 32) | info.SizeLow, attributes = info.Attributes, links = info.Links
            };
            return true;
        }

        public static CopyObject ReadPath(string path, bool directory, bool verifyStreams = false)
        {
            using (var handle = Open(path, ReadAttributes, 7))
            {
                CopyObject stamp;
                if (ReadHandle(handle, directory, false, out stamp, path) && HasPath(handle, path))
                {
                    if (verifyStreams && !(directory ? FileIdentity.DirectoryStreamsSafe(handle) : FileIdentity.SingleStream(handle)))
                        throw new IOException("复制对象含附加数据流或无法核实：" + path);
                    return stamp;
                }
            }
            throw new IOException("无法核对临时复制对象：" + path);
        }

        public static CopyObject ReadStream(FileStream stream, string path)
        {
            CopyObject stamp;
            if (ReadHandle(stream.SafeFileHandle, false, false, out stamp, path) && HasPath(stream.SafeFileHandle, path)) return stamp;
            throw new IOException("无法核对临时复制文件：" + path);
        }

        internal static FileStream OpenVerifiedReadStream(string path, int bufferSize)
        {
            var handle = CreateFile(@"\\?\" + path, GenericRead | ReadAttributes, 1, IntPtr.Zero,
                OpenExisting, OpenReparsePoint | OpenNoRecall | SequentialScan, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int code = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException("无法读取文件：" + path, new System.ComponentModel.Win32Exception(code));
            }
            try
            {
                CopyObject stamp;
                if (!ReadHandle(handle, false, false, out stamp, path) || !HasPath(handle, path))
                    throw new IOException("遇到目录链接、云占位符或非常规文件，无法完整复制：" + path);
                if (!FileIdentity.SingleStream(handle))
                    throw new IOException("读取前检测到附加数据流或无法核实：" + path);
                NotifyTestContentRead();
                return new FileStream(handle, FileAccess.Read, bufferSize, false);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal static uint GetRawAttributes(string path)
        {
            uint raw = DiskScanner.LocalAttributes(path);
            var attrHook = TestAttributeOverride;
            if (attrHook != null)
                raw |= attrHook(path) ?? 0U;
            return raw;
        }

        public static string ReadJunctionKey(string path, string target)
        {
            using (var handle = Open(path, ReadAttributes, 7))
                return ReadOwnedDirectory(handle, path, target).Key;
        }

        internal static SafeFileHandle PinDirectory(string path, string key = null, string junctionTarget = null)
        {
            var handle = Open(path, ReadAttributes, 3);
            try
            {
                var owned = ReadOwnedDirectory(handle, path, junctionTarget);
                if (key != null && owned.Key != key)
                    throw new IOException("目录身份已改变：" + path);
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal static CopyObject ReadPlainDirectoryNoAds(string path)
        {
            using (var handle = Open(path, ReadAttributes, 7))
            {
                CopyObject stamp;
                if (!ReadHandle(handle, true, false, out stamp, path) || !HasPath(handle, path))
                    throw new IOException("无法核对迁移目录：" + path);
                if (!FileIdentity.DirectoryStreamsSafe(handle))
                    throw new IOException("目录存在附加数据流或无法核实：" + path);
                return stamp;
            }
        }

        internal static CopyObject ReadBackupEntry(string path, bool directory, out long allocated)
        {
            allocated = 0;
            using (var handle = Open(path, ReadAttributes, 7))
            {
                CopyObject stamp;
                if (!ReadHandle(handle, directory, false, out stamp, path) || !HasPath(handle, path) ||
                    (!directory && (stamp.links != 1 || stamp.changed <= 0)))
                    throw new IOException("无法确认回滚副本中的普通文件或目录：" + path);
                if (directory ? !FileIdentity.DirectoryStreamsSafe(handle) : !FileIdentity.SingleStream(handle))
                    throw new IOException((directory ? "目录" : "文件") + "存在附加数据流或无法核实：" + path);
                if (!directory)
                {
                    Standard standard;
                    if (!GetStandard(handle, 1, out standard, Marshal.SizeOf(typeof(Standard))) ||
                        standard.DeletePending != 0 || standard.Links != 1 || standard.Allocated < 0)
                        throw new IOException("无法读取文件实际分配的空间：" + path);
                    allocated = standard.Allocated;
                }
                return stamp;
            }
        }

        internal static bool RemoveBackupEntry(string path, bool directory, CopyObject approved,
            CancellationToken token = default(CancellationToken))
        {
            token.ThrowIfCancellationRequested();
            using (var handle = Open(path, ReadAttributes | DeleteAccess, 0))
            {
                CopyObject now;
                if (!ReadHandle(handle, directory, false, out now, path) || !HasPath(handle, path) ||
                    !(directory ? FileIdentity.DirectoryStreamsSafe(handle) : FileIdentity.SingleStream(handle)) ||
                    !(directory ? now.SameObject(approved) : now.links == 1 && now.SameRevision(approved)))
                    return false;
                token.ThrowIfCancellationRequested();
                return DeleteOnClose(handle, now.attributes);
            }
        }

        internal static bool IsPlainDirectoryAt(SafeFileHandle handle, string path)
        {
            CopyObject identity;
            return ReadHandle(handle, true, false, out identity, path) && HasPath(handle, path) && FileIdentity.DirectoryStreamsSafe(handle);
        }

        public static void RenameOwnedDirectory(string source, string destination, string key, string junctionTarget = null)
        {
            var parent = DiskScanner.LocalParent(source);
            if (parent == null || DiskScanner.LocalScanPath(source) != source || DiskScanner.LocalScanPath(destination) != destination ||
                !String.Equals(parent, DiskScanner.LocalParent(destination), StringComparison.OrdinalIgnoreCase))
                throw new IOException("只能在同一父目录内切换迁移对象。");
            using (var parentHandle = Open(parent, ReadAttributes, 3))
            using (var handle = Open(source, ReadAttributes | DeleteAccess, 3))
            {
                ReadOwnedDirectory(parentHandle, parent, null);
                if (ReadOwnedDirectory(handle, source, junctionTarget).Key != key ||
                    (junctionTarget == null && !FileIdentity.DirectoryStreamsSafe(handle)))
                    throw new IOException("待切换的目录身份已改变：" + source);
                RenameHandle(handle, source, destination);
            }
        }

        internal static void DiscardStagedReceipt(FileStream stream, string path)
        {
            CopyObject current;
            var handle = stream.SafeFileHandle;
            if (ReadHandle(handle, false, out current) && HasPath(handle, path) &&
                current.links == 1 && FileIdentity.SingleStream(handle))
                DeleteOnClose(handle, current.attributes);
        }

        internal static void DiscardOwnedDraft(string path, CopyObject created)
        {
            using (var handle = Open(path, ReadAttributes | DeleteAccess, 0))
            {
                CopyObject current;
                if (ReadHandle(handle, false, false, out current, path) && HasPath(handle, path) &&
                    current.SameObject(created) && current.links == 1 && FileIdentity.SingleStream(handle))
                    DeleteOnClose(handle, current.attributes);
            }
        }

        internal static void PublishReceipt(FileStream stream, string source, string destination)
        {
            var created = ReadStream(stream, source);
            if (created.Links != 1 || !FileIdentity.SingleStream(stream.SafeFileHandle))
                throw new IOException("迁移记录包含多个链接、附加数据流或无法核实。");
            RequireSiblings(source, destination);
            RenameHandle(stream.SafeFileHandle, source, destination);
        }

        internal static void PublishDraft(string source, string destination, CopyObject expected)
        {
            RequireSiblings(source, destination);
            using (var handle = Open(source, ReadAttributes | DeleteAccess, 0))
            {
                CopyObject current;
                if (!ReadHandle(handle, false, false, out current, source) || !HasPath(handle, source) ||
                    current.links != 1 || !FileIdentity.SingleStream(handle) || !current.SameRevision(expected))
                    throw new IOException("临时记录已被替换或修改，未发布：" + source);
                RenameHandle(handle, source, destination);
            }
        }

        private static void RequireSiblings(string source, string destination)
        {
            var parent = DiskScanner.LocalParent(source);
            if (parent == null || DiskScanner.LocalScanPath(source) != source || DiskScanner.LocalScanPath(destination) != destination ||
                !String.Equals(parent, DiskScanner.LocalParent(destination), StringComparison.OrdinalIgnoreCase))
                throw new IOException("迁移记录目录发生变化。");
        }

        private static void RenameHandle(SafeFileHandle handle, string source, string destination)
        {
            var name = Encoding.Unicode.GetBytes(@"\\?\" + destination);
            int lengthOffset = 2 * IntPtr.Size;
            int nameOffset = lengthOffset + sizeof(uint);
            var info = new byte[nameOffset + name.Length];
            Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, info, lengthOffset, sizeof(uint));
            Buffer.BlockCopy(name, 0, info, nameOffset, name.Length);
            if (!RenameByHandle(handle, 3, info, (uint)info.Length))
                throw new IOException("无法重命名 " + source + " · " + new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        private static CopyObject ReadOwnedDirectory(SafeFileHandle handle, string path, string junctionTarget)
        {
            CopyObject info;
            if (!ReadHandle(handle, true, junctionTarget != null, out info, path) || !HasPath(handle, path) ||
                (junctionTarget != null && (!FileIdentity.DirectoryStreamsSafe(handle) || !MigrationJunction.PointsTo(handle, junctionTarget))))
                throw new IOException("无法核对迁移目录：" + path);
            return info;
        }

        internal static void RemoveOwnedJunction(string path, string key, string target)
        {
            using (PinDirectory(Path.GetDirectoryName(path)))
            using (var handle = Open(path, ReadAttributes | DeleteAccess, 0))
            {
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 2 || error == 3) return;
                    throw new IOException("无法打开临时联接：" + path);
                }
                var link = ReadOwnedDirectory(handle, path, target);
                if (link.Key != key || !DeleteOnClose(handle, link.attributes))
                    throw new IOException("临时联接身份已变化或无法删除：" + path);
            }
        }

        public static bool RemoveOwned(string path, bool directory, CopyObject createdObject, CopyObject? revision)
        {
            using (var handle = Open(path, ReadAttributes | DeleteAccess, 0))
            {
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    return error == 2 || error == 3;
                }
                CopyObject now;
                if (!ReadHandle(handle, directory, false, out now, path) || !HasPath(handle, path) ||
                    !now.SameObject(createdObject) || (revision.HasValue && !now.SameRevision(revision.Value))) return false;
                if (directory ? !FileIdentity.DirectoryStreamsSafe(handle) :
                    now.links != 1 || !FileIdentity.SingleStream(handle)) return false;
                return DeleteOnClose(handle, now.attributes);
            }
        }

        private static bool DeleteOnClose(SafeFileHandle handle, uint attrs)
        {
            if ((attrs & ReadOnly) != 0)
            {
                uint disposition = 0x11;
                return SetDispositionEx(handle, 21, ref disposition, 4);
            }
            byte remove = 1;
            return SetDisposition(handle, 4, ref remove, 1);
        }

        private static SafeFileHandle Open(string path, uint access, uint share)
        {
            return CreateFile(@"\\?\" + path, access, share, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall | BackupSemantics, IntPtr.Zero);
        }

        private static bool HasPath(SafeFileHandle handle, string path)
        {
            var name = new StringBuilder(512);
            uint length = GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            if (length >= name.Capacity && length <= 32768)
            {
                name.EnsureCapacity((int)length + 1);
                length = GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            }
            return length != 0 && length < name.Capacity && name.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandle
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Identity { public ulong Volume, Low, High; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Basic
        {
            public long Creation, Access, Write, Change;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Standard
        {
            public long Allocated, EndOfFile;
            public uint Links;
            public byte DeletePending, Directory;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandle info);
        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out Identity id, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool GetBasic(SafeFileHandle file, int kind, out Basic info, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool GetStandard(SafeFileHandle file, int kind, out Standard info, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int capacity, uint flags);
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle")]
        private static extern bool SetDisposition(SafeFileHandle file, int kind, ref byte flags, uint size);
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle")]
        private static extern bool SetDispositionEx(SafeFileHandle file, int kind, ref uint flags, uint size);
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        private static extern bool RenameByHandle(SafeFileHandle file, int kind, byte[] info, uint size);
    }
}
