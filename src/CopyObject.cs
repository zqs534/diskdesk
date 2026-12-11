using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskDesk
{
    internal struct CopyObject
    {
        private const uint ReadAttributes = 0x80;
        private const uint DeleteAccess = 0x10000;
        private const uint OpenExisting = 3;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint BackupSemantics = 0x02000000;
        private const uint ReadOnly = (uint)FileAttributes.ReadOnly;
        private const uint NotPlain = (uint)(FileAttributes.ReparsePoint | FileAttributes.Offline);

        private Identity identity;
        private long created, written, changed, bytes;
        private uint attributes;
        private uint links;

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
            result = default(CopyObject);
            ByHandle info;
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info) || (info.Attributes & NotPlain) != 0
                || ((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory) return false;
            Identity id;
            if (!GetFileInformationByHandleEx(handle, 18, out id, Marshal.SizeOf(typeof(Identity))))
                id = new Identity { Volume = info.Volume, Low = ((ulong)info.IndexHigh << 32) | info.IndexLow };
            if ((id.Low | id.High) == 0) return false;
            Basic basic;
            GetBasic(handle, 0, out basic, Marshal.SizeOf(typeof(Basic)));
            result = new CopyObject
            {
                identity = id, created = ((long)info.CreationHigh << 32) | info.CreationLow,
                written = ((long)info.WriteHigh << 32) | info.WriteLow, changed = basic.Change,
                bytes = ((long)info.SizeHigh << 32) | info.SizeLow, attributes = info.Attributes, links = info.Links
            };
            return true;
        }

        public static CopyObject ReadPath(string path, bool directory)
        {
            using (var handle = Open(path, ReadAttributes, 7))
            {
                CopyObject stamp;
                if (ReadHandle(handle, directory, out stamp) && HasPath(handle, path)) return stamp;
            }
            throw new IOException("无法核对临时复制对象：" + path);
        }

        public static CopyObject ReadStream(FileStream stream, string path)
        {
            CopyObject stamp;
            if (ReadHandle(stream.SafeFileHandle, false, out stamp) && HasPath(stream.SafeFileHandle, path)) return stamp;
            throw new IOException("无法核对临时复制文件：" + path);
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
                if (!ReadHandle(handle, directory, out now) || !HasPath(handle, path) ||
                    !now.SameObject(createdObject) || (revision.HasValue && !now.SameRevision(revision.Value))) return false;
                if ((now.attributes & ReadOnly) != 0)
                {
                    uint disposition = 0x11; // Delete this handle's object, including a read-only copy.
                    return SetDispositionEx(handle, 21, ref disposition, 4);
                }
                byte remove = 1;
                return SetDisposition(handle, 4, ref remove, 1);
            }
        }

        private static SafeFileHandle Open(string path, uint access, uint share)
        {
            return CreateFile(@"\\?\" + path, access, share, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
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

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandle info);
        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out Identity id, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool GetBasic(SafeFileHandle file, int kind, out Basic info, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int capacity, uint flags);
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle")]
        private static extern bool SetDisposition(SafeFileHandle file, int kind, ref byte flags, uint size);
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle")]
        private static extern bool SetDispositionEx(SafeFileHandle file, int kind, ref uint flags, uint size);
    }
}
