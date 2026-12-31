using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;

namespace DiskDesk
{
    internal enum DiskHealthLevel
    {
        Healthy,
        Warning,
        Critical,
        Unknown
    }

    internal sealed class DiskHealthInfo
    {
        public string DeviceId { get; set; }
        public string FriendlyName { get; set; }
        public string BusType { get; set; }
        public string MediaType { get; set; }
        public long SizeBytes { get; set; }
        public int? PhysicalHealthStatus { get; set; }
        public bool HasSeriousOperationalError { get; set; }
        public bool? PredictFailure { get; set; }
        public byte? NvmeWarning { get; set; }
        public int? TemperatureCelsius { get; set; }
        public long? PowerOnHours { get; set; }
        public int? WearPercent { get; set; }
        public long? ReadErrorsTotal { get; set; }
        public long? WriteErrorsTotal { get; set; }
        public long? MediaErrors { get; set; }
        public bool HasReliabilityCounter { get; set; }
        public string DegradedReason { get; set; }
        internal readonly List<string> TelemetryWarnings = new List<string>();
        internal string TelemetryWarning
        {
            get { return TelemetryWarnings.Count == 0 ? null : String.Join("；", TelemetryWarnings.ToArray()); }
            set
            {
                TelemetryWarnings.Clear();
                AddTelemetryWarning(value);
            }
        }
        public string DataSourceNote { get; set; }

        internal void AddTelemetryWarning(string message)
        {
            if (String.IsNullOrWhiteSpace(message)) return;
            var cleaned = message.Trim().TrimEnd('。', '；', ';');
            if (cleaned.Length == 0) return;
            for (int i = 0; i < TelemetryWarnings.Count; i++)
            {
                if (String.Equals(TelemetryWarnings[i], cleaned, StringComparison.Ordinal))
                    return;
            }
            TelemetryWarnings.Add(cleaned);
        }

        public DiskHealthLevel Level { get; set; }
        public readonly List<string> RiskReasons = new List<string>();
        public string Advice { get; set; }

        public string Size { get { return SizeBytes > 0 ? Units.Size(SizeBytes) : "未知"; } }

        public string StatusLabel
        {
            get
            {
                if (Level == DiskHealthLevel.Critical) return "异常";
                if (Level == DiskHealthLevel.Warning) return "警告";
                if (Level == DiskHealthLevel.Healthy) return "健康";
                return "未知";
            }
        }

        public string BadgeTheme
        {
            get
            {
                if (Level == DiskHealthLevel.Critical) return "BadgeDanger";
                if (Level == DiskHealthLevel.Warning) return "BadgeWarning";
                if (Level == DiskHealthLevel.Healthy) return "BadgeSuccess";
                return "BadgeNeutral";
            }
        }

        public string TemperatureDisplay
        {
            get { return TemperatureCelsius.HasValue ? TemperatureCelsius.Value.ToString(CultureInfo.InvariantCulture) + " °C" : "不支持/未知"; }
        }

        public string PowerOnDisplay
        {
            get
            {
                if (!PowerOnHours.HasValue) return "不支持/未知";
                long hours = PowerOnHours.Value;
                long days = hours / 24;
                return hours.ToString("N0", CultureInfo.InvariantCulture) + " 小时" +
                    (days > 0 ? "（约 " + days.ToString("N0", CultureInfo.InvariantCulture) + " 天）" : "");
            }
        }

        public string WearDisplay
        {
            get { return WearPercent.HasValue ? WearPercent.Value.ToString(CultureInfo.InvariantCulture) + "%" : "不支持/未知"; }
        }

        public string ErrorsDisplay
        {
            get
            {
                if (!ReadErrorsTotal.HasValue && !WriteErrorsTotal.HasValue) return "不支持/未知";
                string readText = ReadErrorsTotal.HasValue ? ReadErrorsTotal.Value.ToString("N0", CultureInfo.InvariantCulture) : "—";
                string writeText = WriteErrorsTotal.HasValue ? WriteErrorsTotal.Value.ToString("N0", CultureInfo.InvariantCulture) : "—";
                return "读 " + readText + " / 写 " + writeText;
            }
        }

        public string MediaErrorsDisplay
        {
            get { return MediaErrors.HasValue ? MediaErrors.Value.ToString("N0", CultureInfo.InvariantCulture) : "不支持/未知"; }
        }

        public string PredictFailureDisplay
        {
            get
            {
                if (!PredictFailure.HasValue) return "未获取到";
                return PredictFailure.Value ? "预警失败" : "正常";
            }
        }
    }

    internal sealed class DiskHealthReport
    {
        public DateTime CheckedAt { get; set; }
        public readonly List<DiskHealthInfo> Disks = new List<DiskHealthInfo>();
        public string Notice { get; set; }

        public DiskHealthReport()
        {
            CheckedAt = DateTime.Now;
        }
    }

    internal interface IDiskHealthProvider
    {
        DiskHealthReport Read(CancellationToken token);
    }

    internal sealed class WmiDiskHealthProvider : IDiskHealthProvider
    {
        private const string StorageNamespace = @"\\.\root\Microsoft\Windows\Storage";
        private const string WmiNamespace = @"\\.\root\WMI";
        private const string CimNamespace = @"\\.\root\cimv2";

        public DiskHealthReport Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var report = new DiskHealthReport { CheckedAt = DateTime.Now };
            var pnpByIndex = ReadDiskPnpIds(token);
            token.ThrowIfCancellationRequested();
            string wmiSmartNote;
            var predictMap = ReadWmiPredictFailures(token, out wmiSmartNote);
            token.ThrowIfCancellationRequested();
            var numbers = ReadDiskNumbers(token);
            token.ThrowIfCancellationRequested();

            try
            {
                var scope = new ManagementScope(StorageNamespace);
                using (var searcher = new ManagementObjectSearcher(scope,
                    // Projected rows can lack the WMI instance path required by GetRelated.
                    new ObjectQuery("SELECT * FROM MSFT_PhysicalDisk")))
                using (var rows = searcher.Get())
                {
                    foreach (ManagementBaseObject row in rows)
                    {
                        using (row)
                        {
                            token.ThrowIfCancellationRequested();
                            var disk = BuildDiskInfo(row, numbers, pnpByIndex, predictMap, wmiSmartNote, token);
                            report.Disks.Add(disk);
                        }
                    }
                }
            }
            catch (ManagementException ex)
            {
                report.Notice = DescribeWmiFailure("读取 Windows 存储物理磁盘健康状态失败", ex);
            }
            catch (UnauthorizedAccessException)
            {
                report.Notice = "当前以普通用户权限（asInvoker）运行，读取存储健康接口权限受限。";
            }
            catch (COMException ex)
            {
                report.Notice = "调用存储管理 WMI 组件失败：" + ex.Message;
            }

            if (report.Disks.Count == 0 && String.IsNullOrEmpty(report.Notice))
                report.Notice = "当前环境未返回可用物理磁盘健康记录（可能处于受限虚拟机环境）。";
            else if (!String.IsNullOrEmpty(wmiSmartNote) && String.IsNullOrEmpty(report.Notice) &&
                report.Disks.Any(d => !d.HasReliabilityCounter))
                report.Notice = wmiSmartNote;

            token.ThrowIfCancellationRequested();
            report.Disks.Sort((a, b) => CompareDeviceIds(a.DeviceId, b.DeviceId));
            return report;
        }

        internal static int CompareDeviceIds(string a, string b)
        {
            // Mixing numeric and lexical comparisons pairwise makes "2", "10", "1X" cyclic.
            ulong n, m;
            bool left = UInt64.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out n);
            bool right = UInt64.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out m);
            if (left != right) return left ? -1 : 1;
            if (left && n != m) return n.CompareTo(m);
            return String.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static Dictionary<string, int> ReadDiskNumbers(CancellationToken token)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var query = new ManagementObjectSearcher(StorageNamespace, "SELECT * FROM MSFT_Disk"))
                using (var rows = query.Get())
                foreach (ManagementBaseObject row in rows)
                using (row)
                {
                    token.ThrowIfCancellationRequested();
                    var key = Identity(row);
                    int? number = NullableInt(row, "Number");
                    if (key != null && number.HasValue && number.Value >= 0)
                        result[key] = result.ContainsKey(key) ? -1 : number.Value;
                }
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
            catch (InvalidOperationException) { }
            result.Clear();
            return result;
        }

        private static string Identity(ManagementBaseObject row)
        {
            var id = SafeText(row, "UniqueId");
            var size = SafeLong(row, "Size");
            if (id.Length == 0 || size <= 0) return null;
            return NullableInt(row, "BusType") + "|" + size + "|" + id;
        }

        private static DiskHealthInfo BuildDiskInfo(ManagementBaseObject row, Dictionary<string, int> numbers,
            Dictionary<string, string> pnpByIndex, Dictionary<string, bool> predictMap, string wmiSmartNote, CancellationToken token)
        {
            var deviceId = SafeText(row, "DeviceId");
            var friendly = SafeText(row, "FriendlyName");
            var model = SafeText(row, "Model");
            var name = !String.IsNullOrWhiteSpace(friendly) ? friendly : (!String.IsNullOrWhiteSpace(model) ? model : "物理磁盘 " + deviceId);

            var info = new DiskHealthInfo
            {
                DeviceId = deviceId,
                FriendlyName = name,
                BusType = FormatBusType(NullableInt(row, "BusType")),
                MediaType = FormatMediaType(NullableInt(row, "MediaType")),
                SizeBytes = SafeLong(row, "Size"),
                PhysicalHealthStatus = NullableInt(row, "HealthStatus"),
                HasSeriousOperationalError = HasSeriousOpStatus(SafeUShortArray(row, "OperationalStatus"))
            };

            string pnpId;
            bool predict;
            int number = -1;
            var key = Identity(row);
            bool mapped = key != null && numbers.TryGetValue(key, out number) && number >= 0;
            if (mapped && pnpByIndex.TryGetValue(number.ToString(CultureInfo.InvariantCulture), out pnpId) &&
                TryMatchPredictFailure(pnpId, predictMap, out predict))
            {
                info.PredictFailure = predict;
            }

            string counterError = null;
            var diskObj = row as ManagementObject;
            if (diskObj != null)
            {
                try
                {
                    if (diskObj.Path == null || !diskObj.Path.IsInstance)
                        throw new InvalidOperationException();
                    using (var counters = diskObj.GetRelated("MSFT_StorageReliabilityCounter"))
                    {
                        foreach (ManagementBaseObject counter in counters)
                        {
                            using (counter)
                            {
                                var temp = NullableInt(counter, "Temperature");
                                if (temp.HasValue && temp.Value > 0 && temp.Value < 150)
                                    info.TemperatureCelsius = temp.Value;
                                info.PowerOnHours = NvmeHealth.ValidHours(NullableLong(counter, "PowerOnHours"));
                                var wear = NullableInt(counter, "Wear");
                                if (wear.HasValue && wear.Value >= 0 && wear.Value <= 100)
                                    info.WearPercent = wear.Value;
                                info.ReadErrorsTotal = NullableLong(counter, "ReadErrorsTotal") ?? NullableLong(counter, "ReadErrorsUncorrected");
                                info.WriteErrorsTotal = NullableLong(counter, "WriteErrorsTotal") ?? NullableLong(counter, "WriteErrorsUncorrected");
                                info.HasReliabilityCounter = DiskHealthMonitor.HasValidReliabilityMetric(info);
                                break;
                            }
                        }
                    }
                    if (!info.HasReliabilityCounter)
                        counterError = "Windows 未返回详细可靠性指标，可能受当前权限、驱动或设备支持限制。";
                }
                catch (InvalidOperationException)
                {
                    counterError = "Windows 未提供可用于关联查询的磁盘实例，已保留基础信息。";
                }
                catch (ManagementException ex)
                {
                    counterError = DescribeWmiFailure("无法读取可靠性计数器", ex);
                }
                catch (UnauthorizedAccessException)
                {
                    counterError = "权限不足，无法读取存储可靠性计数器。";
                }
                catch (COMException ex)
                {
                    counterError = "存储可靠性接口调用失败：" + ex.Message;
                }
            }

            token.ThrowIfCancellationRequested();
            if (mapped && info.BusType == "NVMe") NvmeHealth.Read(number, info);
            if (!info.HasReliabilityCounter && !info.PredictFailure.HasValue)
            {
                if (!String.IsNullOrEmpty(counterError))
                    info.DegradedReason = counterError + (String.IsNullOrEmpty(wmiSmartNote) ? "" : " " + wmiSmartNote);
                else if (!String.IsNullOrEmpty(wmiSmartNote))
                    info.DegradedReason = wmiSmartNote;
                else
                    info.DegradedReason = "未能读取此磁盘的 SMART 可靠性数据。";
            }
            else if (String.Equals(info.BusType, "USB", StringComparison.OrdinalIgnoreCase) && !info.TemperatureCelsius.HasValue && !info.PowerOnHours.HasValue)
            {
                info.DegradedReason = "USB 外置桥接芯片可能未透传完整 SMART 属性，已展示可用状态。";
            }

            DiskHealthMonitor.Evaluate(info);
            return info;
        }

        private static Dictionary<string, string> ReadDiskPnpIds(CancellationToken token)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var scope = new ManagementScope(CimNamespace);
                using (var searcher = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT Index,PNPDeviceID FROM Win32_DiskDrive")))
                using (var rows = searcher.Get())
                {
                    foreach (ManagementBaseObject row in rows)
                    {
                        using (row)
                        {
                            token.ThrowIfCancellationRequested();
                            var idx = SafeText(row, "Index");
                            var pnp = SafeText(row, "PNPDeviceID");
                            if (!String.IsNullOrEmpty(idx) && !String.IsNullOrEmpty(pnp) && !map.ContainsKey(idx))
                                map[idx] = pnp;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
            return map;
        }

        private static Dictionary<string, bool> ReadWmiPredictFailures(CancellationToken token, out string note)
        {
            note = null;
            var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var scope = new ManagementScope(WmiNamespace);
                using (var searcher = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT InstanceName,PredictFailure FROM MSStorageDriver_FailurePredictStatus")))
                using (var rows = searcher.Get())
                {
                    foreach (ManagementBaseObject row in rows)
                    {
                        using (row)
                        {
                            token.ThrowIfCancellationRequested();
                            var instance = SafeText(row, "InstanceName");
                            var raw = SafeProperty(row, "PredictFailure");
                            if (!String.IsNullOrEmpty(instance) && raw != null)
                                map[instance] = Convert.ToBoolean(raw);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (ManagementException ex)
            {
                note = DescribeWmiFailure("root\\WMI SMART 状态读取受限或不支持", ex);
            }
            catch (UnauthorizedAccessException)
            {
                note = "普通权限下 root\\WMI SMART 接口访问受限，已降级读取。";
            }
            catch (COMException)
            {
                note = "root\\WMI SMART 接口不可用，已降级读取。";
            }
            return map;
        }

        internal static bool TryMatchPredictFailure(string pnpId, IDictionary<string, bool> predictMap, out bool predict)
        {
            predict = false;
            if (String.IsNullOrWhiteSpace(pnpId) || predictMap == null || predictMap.Count == 0) return false;
            string normPnp = pnpId.Trim();
            int matchCount = 0;
            bool matchedValue = false;
            foreach (var pair in predictMap)
            {
                string key = pair.Key == null ? "" : pair.Key.Trim();
                if (key.Length == 0) continue;
                if (String.Equals(key, normPnp, StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(StripWmiInstanceSuffix(key), normPnp, StringComparison.OrdinalIgnoreCase))
                {
                    matchCount++;
                    matchedValue = pair.Value;
                }
            }
            if (matchCount != 1) return false;
            predict = matchedValue;
            return true;
        }

        internal static string StripWmiInstanceSuffix(string instanceName)
        {
            if (String.IsNullOrWhiteSpace(instanceName)) return "";
            string trimmed = instanceName.Trim();
            int underscore = trimmed.LastIndexOf('_');
            if (underscore <= 0 || underscore >= trimmed.Length - 1) return trimmed;
            for (int i = underscore + 1; i < trimmed.Length; i++)
            {
                if (trimmed[i] < '0' || trimmed[i] > '9') return trimmed;
            }
            return trimmed.Substring(0, underscore);
        }

        private static string DescribeWmiFailure(string prefix, ManagementException ex)
        {
            if (ex.ErrorCode == ManagementStatus.AccessDenied)
                return prefix + "（当前普通权限受限，建议以管理员或硬件支持的控制器查询）。";
            if (ex.ErrorCode == ManagementStatus.NotSupported || ex.ErrorCode == ManagementStatus.InvalidClass ||
                ex.ErrorCode == ManagementStatus.InvalidNamespace)
                return prefix + "（设备、驱动或虚拟化环境不支持该接口）。";
            return prefix + "（" + ex.Message + "）。";
        }

        private static string FormatBusType(int? busType)
        {
            if (!busType.HasValue) return "未知";
            switch (busType.Value)
            {
                case 1: return "SCSI";
                case 3: return "ATA";
                case 7: return "USB";
                case 8: return "RAID";
                case 9: return "iSCSI";
                case 10: return "SAS";
                case 11: return "SATA";
                case 12: return "SD";
                case 13: return "MMC";
                case 14:
                case 15: return "虚拟磁盘";
                case 16: return "Storage Spaces";
                case 17: return "NVMe";
                default: return "其他 (" + busType.Value + ")";
            }
        }

        private static string FormatMediaType(int? mediaType)
        {
            if (!mediaType.HasValue) return "未知";
            switch (mediaType.Value)
            {
                case 3: return "HDD";
                case 4: return "SSD";
                case 5: return "SCM";
                default: return "未知";
            }
        }

        private static bool HasSeriousOpStatus(ushort[] statuses)
        {
            if (statuses == null) return false;
            foreach (var status in statuses)
            {
                if (status == 6 || status == 7 || status == 14) return true;
            }
            return false;
        }

        private static object SafeProperty(ManagementBaseObject row, string property)
        {
            try { return row[property]; }
            catch (ManagementException) { return null; }
            catch (COMException) { return null; }
        }

        private static string SafeText(ManagementBaseObject row, string property)
        {
            var raw = SafeProperty(row, property);
            return raw == null ? "" : Convert.ToString(raw).Trim();
        }

        private static long SafeLong(ManagementBaseObject row, string property)
        {
            var val = NullableLong(row, property);
            return val.HasValue ? val.Value : 0L;
        }

        private static int? NullableInt(ManagementBaseObject row, string property)
        {
            var raw = SafeProperty(row, property);
            if (raw == null) return null;
            try { return Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
            catch (OverflowException) { return null; }
            catch (FormatException) { return null; }
            catch (InvalidCastException) { return null; }
        }

        private static long? NullableLong(ManagementBaseObject row, string property)
        {
            var raw = SafeProperty(row, property);
            if (raw == null) return null;
            try { return Convert.ToInt64(raw, CultureInfo.InvariantCulture); }
            catch (OverflowException) { return null; }
            catch (FormatException) { return null; }
            catch (InvalidCastException) { return null; }
        }

        private static ushort[] SafeUShortArray(ManagementBaseObject row, string property)
        {
            var raw = SafeProperty(row, property);
            return raw as ushort[];
        }
    }

    internal static class DiskHealthMonitor
    {
        public static DiskHealthReport Inspect(CancellationToken token, IDiskHealthProvider provider = null)
        {
            token.ThrowIfCancellationRequested();
            var activeProvider = provider ?? new WmiDiskHealthProvider();
            var report = activeProvider.Read(token) ?? new DiskHealthReport { Notice = "检测未返回磁盘健康数据。" };
            token.ThrowIfCancellationRequested();
            if (report.Disks.RemoveAll(d => d == null) != 0)
                report.Notice = (String.IsNullOrWhiteSpace(report.Notice) ? "" : report.Notice + " ") + "已跳过无效的磁盘健康记录。";
            foreach (var disk in report.Disks)
            {
                token.ThrowIfCancellationRequested();
                Evaluate(disk);
            }
            token.ThrowIfCancellationRequested();
            return report;
        }

        internal static bool HasValidReliabilityMetric(DiskHealthInfo info)
        {
            return info != null && (info.TemperatureCelsius.HasValue || info.PowerOnHours.HasValue ||
                info.WearPercent.HasValue || info.ReadErrorsTotal.HasValue || info.WriteErrorsTotal.HasValue ||
                info.MediaErrors.HasValue);
        }

        public static void Evaluate(DiskHealthInfo info)
        {
            if (info == null) return;
            info.RiskReasons.Clear();

            var criticalReasons = new List<string>();
            if (info.NvmeWarning.GetValueOrDefault() != 0)
                criticalReasons.Add("NVMe 关键警告标志 0x" + info.NvmeWarning.Value.ToString("X2"));
            if (info.PredictFailure == true)
                criticalReasons.Add("SMART 预测故障标志（PredictFailure）为异常");
            if (info.PhysicalHealthStatus == 2)
                criticalReasons.Add("Windows 存储子系统报告磁盘不健康（Unhealthy）");
            if (info.HasSeriousOperationalError)
                criticalReasons.Add("磁盘运行状态报告严重硬件/IO 错误");

            var warningReasons = new List<string>();
            for (int i = 0; i < info.TelemetryWarnings.Count; i++)
                warningReasons.Add(info.TelemetryWarnings[i]);
            if (info.PhysicalHealthStatus == 1)
                warningReasons.Add("Windows 存储子系统报告磁盘状态警告（Warning）");
            if (info.WearPercent.HasValue && info.WearPercent.Value >= 90)
                warningReasons.Add("固态硬盘磨损度已达 " + info.WearPercent.Value.ToString(CultureInfo.InvariantCulture) + "%（>= 90%）");
            if (info.TemperatureCelsius.HasValue && info.TemperatureCelsius.Value >= 65)
                warningReasons.Add("当前温度偏高：" + info.TemperatureCelsius.Value.ToString(CultureInfo.InvariantCulture) + " °C（>= 65°C）");
            if (info.ReadErrorsTotal.HasValue && info.ReadErrorsTotal.Value > 0)
                warningReasons.Add("检测到未修正/累计读取错误（" + info.ReadErrorsTotal.Value.ToString("N0", CultureInfo.InvariantCulture) + "）");
            if (info.WriteErrorsTotal.HasValue && info.WriteErrorsTotal.Value > 0)
                warningReasons.Add("检测到未修正/累计写入错误（" + info.WriteErrorsTotal.Value.ToString("N0", CultureInfo.InvariantCulture) + "）");
            if (info.MediaErrors.HasValue && info.MediaErrors.Value > 0)
                warningReasons.Add("检测到介质与数据完整性错误（" + info.MediaErrors.Value.ToString("N0", CultureInfo.InvariantCulture) + "），建议备份数据并持续观察");

            if (criticalReasons.Count > 0)
            {
                info.Level = DiskHealthLevel.Critical;
                info.RiskReasons.AddRange(criticalReasons);
                info.RiskReasons.AddRange(warningReasons);
                info.Advice = "检测到严重硬件健康预警！请立即停止大流量写入并尽快将重要数据完整备份到其他安全存储介质。";
                return;
            }

            if (warningReasons.Count > 0)
            {
                info.Level = DiskHealthLevel.Warning;
                info.RiskReasons.AddRange(warningReasons);
                info.Advice = "存在健康风险信号，建议改善散热、持续复查错误/磨损变化，并提前备份重要文件。";
                return;
            }

            bool hasNonTempMetric = info.PowerOnHours.HasValue || info.WearPercent.HasValue ||
                info.ReadErrorsTotal.HasValue || info.WriteErrorsTotal.HasValue || info.MediaErrors.HasValue;
            bool hasOnlyTemperature = info.TemperatureCelsius.HasValue && !hasNonTempMetric;
            bool hasPhysicalHealthOk = info.PhysicalHealthStatus.HasValue && info.PhysicalHealthStatus.Value == 0;
            if (hasOnlyTemperature && !info.PredictFailure.HasValue && !hasPhysicalHealthOk)
            {
                info.Level = DiskHealthLevel.Unknown;
                info.DegradedReason = "已读取温度（" + info.TemperatureCelsius.Value.ToString(CultureInfo.InvariantCulture) +
                    "°C），缺少其他健康信号，整体健康未知。";
                info.Advice = "仅获取到温度数据，缺少 SMART 预测状态、磨损度、通电时长及错误计数，无法确认磁盘底层物理健康，重要数据建议定期备份。";
                return;
            }

            bool hasValidCounter = info.HasReliabilityCounter && HasValidReliabilityMetric(info);
            if (!hasValidCounter && !info.PredictFailure.HasValue)
            {
                info.HasReliabilityCounter = false;
                info.Level = DiskHealthLevel.Unknown;
                if (String.IsNullOrEmpty(info.DegradedReason))
                    info.DegradedReason = "无法获取有效健康数据（未能获取有效的 SMART 可靠性计数器或预测标志），无法确认磁盘底层物理健康状态。";
                info.Advice = "当前环境权限受限或硬件未透传 SMART 指标（如 USB 外置盘/虚拟机），不代表磁盘绝对健康，重要数据建议定期备份。";
                return;
            }

            if (info.PhysicalHealthStatus == 0 || info.PredictFailure == false || hasValidCounter)
            {
                info.Level = DiskHealthLevel.Healthy;
                info.Advice = "未发现明显健康风险，常规保持重要数据定期备份习惯即可。";
                return;
            }

            info.Level = DiskHealthLevel.Unknown;
            info.DegradedReason = "磁盘健康状态未明。";
            info.Advice = "重要数据请保持定期备份。";
        }
    }
}
