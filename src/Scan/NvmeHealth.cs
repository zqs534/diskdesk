using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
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
            if (number < 0 || disk == null) return;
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

        // A century of continuous operation is already beyond the age of any supported drive.
        internal static long? ValidHours(long? value)
        {
            return value.HasValue && value.Value >= 0 && value.Value <= 100L * 366 * 24 ? value : null;
        }

        internal static bool Parse(byte[] data, int count, DiskHealthInfo disk)
        {
            if (disk == null || data == null || count < Header + Page || count > data.Length ||
                BitConverter.ToInt32(data, 0) != Header || BitConverter.ToInt32(data, 4) != Header ||
                BitConverter.ToInt32(data, 8) != 3 || BitConverter.ToInt32(data, 12) != 2 ||
                BitConverter.ToInt32(data, 16) != 2) return false;
            int offset = BitConverter.ToInt32(data, 24), length = BitConverter.ToInt32(data, 28);
            if (offset < Header - 8 || length < Page || offset > count - 8 - length) return false;
            int start = 8 + offset;

            byte criticalWarning = data[start];
            int kelvin = BitConverter.ToUInt16(data, start + 1);
            byte availableSpare = data[start + 3];
            byte availableSpareThreshold = data[start + 4];
            int nvmeWear = data[start + 5];

            // Validate core NVMe SMART/Health spec bounds and require non-zero core telemetry fields
            // so logs with zeroed telemetry + non-zero trailing reserved bytes are rejected.
            bool temperatureValid = kelvin >= 200 && kelvin <= 450;
            bool spareValid = availableSpare <= 100 && availableSpareThreshold <= 100;
            bool hasActiveIndicator = criticalWarning != 0 || availableSpare != 0 || nvmeWear != 0 ||
                temperatureValid ||
                AnyNonZero(data, start + 32, 16) || AnyNonZero(data, start + 48, 16) ||
                AnyNonZero(data, start + 112, 16) || AnyNonZero(data, start + 128, 16) ||
                AnyNonZero(data, start + 160, 16);
            if (!hasActiveIndicator) return false;

            // A missing sensor must not discard independent failure or valid high-temperature signals.
            var telemetryWarnings = new List<string>();
            int celsius = kelvin - 273;
            int? wmiTemp = disk.TemperatureCelsius;
            bool lowSpare = spareValid && availableSpare < availableSpareThreshold;
            bool highTemp = temperatureValid && celsius >= 65;
            bool temperatureCrossing = temperatureValid && wmiTemp.HasValue && (celsius >= 65) != (wmiTemp.Value >= 65);
            bool temperatureConflict = temperatureValid && wmiTemp.HasValue &&
                (temperatureCrossing || Math.Abs((long)celsius - wmiTemp.Value) >= 15);
            if (!temperatureValid || !spareValid)
            {
                if (!temperatureValid && !spareValid)
                    telemetryWarnings.Add("NVMe 温度和备用空间数据无效，请复核硬盘健康状态");
                else if (!temperatureValid)
                    telemetryWarnings.Add("NVMe 温度数据无效，请复核硬盘健康状态");
                else
                    telemetryWarnings.Add("NVMe 备用空间数据无效，请复核硬盘健康状态");
                if (criticalWarning == 0 && nvmeWear < 90 && !lowSpare &&
                    !highTemp && !temperatureConflict && !AnyNonZero(data, start + 160, 16)) return false;
            }
            if (lowSpare)
                telemetryWarnings.Add("NVMe 可用备用空间 " + availableSpare + "% 低于阈值 " + availableSpareThreshold + "%");
            // Power On Hours is an unsigned 128-bit counter. Never truncate or wrap it.
            ulong hoursLow = BitConverter.ToUInt64(data, start + 128);
            ulong hoursHigh = BitConverter.ToUInt64(data, start + 136);
            long? nvmeHours = hoursHigh == 0 && hoursLow <= (ulong)Int64.MaxValue ? ValidHours((long)hoursLow) : null;
            if (!nvmeHours.HasValue) telemetryWarnings.Add("NVMe 通电时间异常，已忽略");

            // Media and Data Integrity Errors is an unsigned 128-bit counter at bytes 160..175.
            ulong mediaLow = BitConverter.ToUInt64(data, start + 160);
            ulong mediaHigh = BitConverter.ToUInt64(data, start + 168);
            long nvmeMediaErrors = (mediaHigh != 0 || mediaLow > (ulong)Int64.MaxValue) ? Int64.MaxValue : (long)mediaLow;

            long? wmiHours = ValidHours(disk.PowerOnHours);
            disk.PowerOnHours = wmiHours;
            int? wmiWear = disk.WearPercent;

            var conflicts = new List<string>();
            bool crossesLimit = wmiWear.HasValue && (wmiWear.Value >= 90) != (nvmeWear >= 90);
            if (crossesLimit && wmiWear.Value >= 90)
                telemetryWarnings.Add("WMI 磨损度已达 " + wmiWear.Value + "%，与 NVMe 警戒状态不一致");
            if (wmiWear.HasValue && (crossesLimit || (wmiWear.Value == 0 && nvmeWear >= 10) || Math.Abs(nvmeWear - wmiWear.Value) >= 20))
            {
                conflicts.Add("磨损度 WMI " + wmiWear.Value.ToString(CultureInfo.InvariantCulture) +
                    "% vs NVMe " + nvmeWear.ToString(CultureInfo.InvariantCulture) + "%");
            }
            if (wmiHours.HasValue && nvmeHours.HasValue &&
                ((wmiHours.Value == 0 && nvmeHours.Value >= 24) ||
                 (Math.Abs((decimal)nvmeHours.Value - wmiHours.Value) >= 100m &&
                  Math.Abs((decimal)nvmeHours.Value - wmiHours.Value) * 100m >= Math.Max(wmiHours.Value, nvmeHours.Value) * 20m)))
            {
                conflicts.Add("通电时长 WMI " + wmiHours.Value.ToString("N0", CultureInfo.InvariantCulture) +
                    "h vs NVMe " + nvmeHours.Value.ToString("N0", CultureInfo.InvariantCulture) + "h");
            }
            if (temperatureCrossing && wmiTemp.Value >= 65)
                telemetryWarnings.Add("WMI 温度达到 " + wmiTemp.Value + "°C，与 NVMe 高温警戒状态不一致");
            if (temperatureConflict)
            {
                conflicts.Add("温度 WMI " + wmiTemp.Value.ToString(CultureInfo.InvariantCulture) +
                    "°C vs NVMe " + celsius.ToString(CultureInfo.InvariantCulture) + "°C");
            }

            // Prefer validated NVMe raw telemetry over WMI counters when both exist.
            if (temperatureValid) disk.TemperatureCelsius = celsius;
            if (nvmeHours.HasValue) disk.PowerOnHours = nvmeHours.Value;
            disk.WearPercent = nvmeWear;
            disk.MediaErrors = nvmeMediaErrors;
            disk.NvmeWarning = criticalWarning;
            disk.TelemetryWarnings.Clear();
            for (int i = 0; i < telemetryWarnings.Count; i++)
                disk.AddTelemetryWarning(telemetryWarnings[i]);
            disk.HasReliabilityCounter = DiskHealthMonitor.HasValidReliabilityMetric(disk);
            if (conflicts.Count > 0)
            {
                disk.DataSourceNote = "检测到 WMI 与 NVMe 原始日志数据冲突（" +
                    String.Join("；", conflicts.ToArray()) + "），已优先采用 NVMe 原始日志。";
            }
            return true;
        }

        private static bool AnyNonZero(byte[] data, int offset, int length)
        {
            for (int i = 0; i < length; i++)
                if (data[offset + i] != 0) return true;
            return false;
        }
    }
}
