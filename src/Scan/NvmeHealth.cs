using Microsoft.Win32.SafeHandles;
using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DiskDesk
{
    internal static class NvmeHealth
    {
        private const int Header = 48, Page = 512;
        private const uint QueryProperty = 0x002D1400;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share,
            IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] query,
            int queryLength, [Out] byte[] result, int capacity, out int returned, IntPtr overlapped);

        internal static void Read(int number, DiskHealthInfo disk)
        {
            if (number < 0) return;
            // No data access, only IOCTL_STORAGE_QUERY_PROPERTY. Try device then adapter scope.
            using (var handle = CreateFile(@"\\.\PhysicalDrive" + number.ToString(CultureInfo.InvariantCulture),
                0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (handle.IsInvalid) return;
                foreach (byte property in new byte[] { 50, 49 })
                {
                    var request = new byte[Header + Page];
                    request[0] = property;
                    request[8] = 3;   // ProtocolTypeNvme
                    request[12] = 2;  // NVMeDataTypeLogPage
                    request[16] = 2;  // SMART / Health Information
                    request[24] = Header - 8;
                    Buffer.BlockCopy(BitConverter.GetBytes(Page), 0, request, 28, 4);
                    var result = new byte[request.Length];
                    int returned;
                    if (DeviceIoControl(handle, QueryProperty, request, request.Length, result, result.Length,
                        out returned, IntPtr.Zero) && Parse(result, returned, disk)) return;
                }
            }
        }

        internal static bool Parse(byte[] data, int count, DiskHealthInfo disk)
        {
            if (data == null || count < Header + Page || count > data.Length ||
                BitConverter.ToInt32(data, 0) != Header || BitConverter.ToInt32(data, 4) != Header ||
                BitConverter.ToInt32(data, 8) != 3 || BitConverter.ToInt32(data, 12) != 2 ||
                BitConverter.ToInt32(data, 16) != 2) return false;
            int offset = BitConverter.ToInt32(data, 24), length = BitConverter.ToInt32(data, 28);
            if (offset < Header - 8 || length < Page || offset > count - 8 - length) return false;
            int start = 8 + offset;
            bool meaningful = false;
            for (int i = 0; i < Page; i++)
                if (data[start+i] != 0 && data[start+i] != 255) { meaningful = true; break; }
            if (!meaningful) return false;

            int celsius = BitConverter.ToUInt16(data, start + 1) - 273;
            if (celsius > 0 && celsius < 150 && !disk.TemperatureCelsius.HasValue)
                disk.TemperatureCelsius = celsius;
            // Power On Hours is an unsigned 128-bit counter. Never truncate or wrap it.
            long hours = BitConverter.ToInt64(data, start + 128);
            if (hours >= 0 && BitConverter.ToUInt64(data, start + 136) == 0 && !disk.PowerOnHours.HasValue)
                disk.PowerOnHours = hours;
            if (!disk.WearPercent.HasValue) disk.WearPercent = data[start + 5];
            disk.NvmeWarning = data[start];
            disk.HasReliabilityCounter = DiskHealthMonitor.HasValidReliabilityMetric(disk);
            return true;
        }
    }
}
