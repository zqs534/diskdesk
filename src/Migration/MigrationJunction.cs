using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskDesk
{
    internal static class MigrationJunction
    {
        private const uint MountPoint = 0xa0000003;
        private const uint SetReparse = 0x000900a4;
        private const uint GetReparse = 0x000900a8;
        private const int MaxReparseBytes = 16 * 1024;

        public static void Create(string path, string target)
        {
            if (String.IsNullOrEmpty(target) || target.Length <= 3 || DiskScanner.LocalScanPath(target) != target ||
                String.IsNullOrEmpty(path) || DiskScanner.LocalScanPath(path) != path || DiskScanner.IsWithin(target, path))
                throw new IOException("联接路径和目标必须为互不嵌套的本地目录。");
            var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
            var display = Encoding.Unicode.GetBytes(target);
            int dataSize = 20 + substitute.Length + display.Length;
            if (dataSize > MaxReparseBytes || Encoding.Unicode.GetString(display) != target)
                throw new IOException("迁移目标超过联接数据上限或包含无效字符。");
            using (LocalDataGuard.PinParents(path, false))
            using (var destination = LocalDataGuard.TryPinDirectory(target))
            {
                if (destination == null) throw new IOException("无法核实迁移联接目标。");
                var data = new byte[dataSize];
                Buffer.BlockCopy(BitConverter.GetBytes(MountPoint), 0, data, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes((ushort)(data.Length - 8)), 0, data, 4, 2);
                Buffer.BlockCopy(BitConverter.GetBytes((ushort)substitute.Length), 0, data, 10, 2);
                Buffer.BlockCopy(BitConverter.GetBytes((ushort)(substitute.Length + 2)), 0, data, 12, 2);
                Buffer.BlockCopy(BitConverter.GetBytes((ushort)display.Length), 0, data, 14, 2);
                Buffer.BlockCopy(substitute, 0, data, 16, substitute.Length);
                Buffer.BlockCopy(display, 0, data, 18 + substitute.Length, display.Length);
                if (!CreateDirectory(@"\\?\" + path, IntPtr.Zero)) throw Failure("无法创建迁移链接目录");
                using (var handle = OpenDirectory(@"\\?\" + path, 0x40000080, 0, IntPtr.Zero, 3, 0x02300000, IntPtr.Zero))
                {
                    uint returned;
                    if (!CopyObject.IsPlainDirectoryAt(handle, path)) throw new IOException("迁移链接目录的身份无法确认。");
                    if (!Control(handle, SetReparse, data, (uint)data.Length, null, 0, out returned, IntPtr.Zero))
                        throw Failure("无法建立 NTFS 目录联接");
                }
            }
        }

        internal static bool PointsTo(SafeFileHandle handle, string target)
        {
            var data = new byte[MaxReparseBytes];
            uint returned;
            if (!Control(handle, GetReparse, null, 0, data, (uint)data.Length, out returned, IntPtr.Zero) ||
                returned < 16 || BitConverter.ToUInt32(data, 0) != MountPoint) return false;
            int offset = 16 + BitConverter.ToUInt16(data, 8);
            int length = BitConverter.ToUInt16(data, 10);
            if (length % 2 != 0 || offset + length > returned) return false;
            return Encoding.Unicode.GetString(data, offset, length).Equals(@"\??\" + target, StringComparison.OrdinalIgnoreCase);
        }

        private static IOException Failure(string text)
        {
            return new IOException(text + " · " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateDirectory(string path, IntPtr attributes);
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        private static extern bool Control(SafeFileHandle handle, uint code, byte[] input, uint inputSize,
            [Out] byte[] output, uint outputSize, out uint returned, IntPtr overlapped);
    }
}
