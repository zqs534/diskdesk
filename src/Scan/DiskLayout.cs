using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;

namespace DiskDesk
{
    internal sealed class LayoutDisk
    {
        public int Number;
        public long Bytes;
        public long? LargestFree;
        public int Style;
        public bool Offline;
        public bool ReadOnly;
        public bool Clustered;
        public string Name;
        public string Identity, DevicePath;
        public readonly List<LayoutPartition> Partitions = new List<LayoutPartition>();
        public string StyleName { get { return Style == 2 ? "GPT" : Style == 1 ? "MBR" : "未初始化"; } }
    }

    internal sealed class LayoutPartition
    {
        public int Number;
        public string Letter;
        public string Letters;
        public string[] AccessPaths = new string[0];
        public string Type;
        public long Offset;
        public long Bytes;
        public bool Offline;
        public bool ReadOnly;
        public bool Dynamic;
        public string Identity;
        public bool Boot, System, Hidden, BasicData, Stable;
        public string Label { get { return String.IsNullOrEmpty(Letter) ? Type : Letter; } }

        public bool HasDrive(string root)
        {
            return root != null && (String.Equals(DiskLayout.DriveRoot(Letter), root, StringComparison.OrdinalIgnoreCase) ||
                AccessPaths.Any(path => String.Equals(DiskLayout.DriveRoot(path), root, StringComparison.OrdinalIgnoreCase)));
        }
    }

    internal sealed class LayoutSegment
    {
        public long Offset;
        public long Bytes;
        public LayoutPartition Partition;
        public bool IsGap { get { return Partition == null; } }
        public string Label { get { return IsGap ? "未分配" : Partition.Label; } }
    }

    internal enum ExtensionState { Unknown, Blocked, Supported }

    internal sealed class ExtensionAdvice
    {
        public ExtensionState State;
        public string Detail;
    }

    internal sealed class LayoutView
    {
        public readonly List<LayoutDisk> Disks = new List<LayoutDisk>();
        public readonly List<VolumeInfo> Volumes = new List<VolumeInfo>();
        public readonly List<string> Notes = new List<string>();
        public ExtensionAdvice SystemExtension;
        public DateTime ReadAt;

        public VolumeInfo Volume(string drive)
        {
            var root = DiskLayout.DriveRoot(drive);
            if (root == null) return null;
            VolumeInfo match = null;
            foreach (var volume in Volumes)
            {
                if (volume == null) return null;
                if (!String.Equals(DiskLayout.DriveRoot(volume.Root), root, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null) return null;
                match = volume;
            }
            return match;
        }
    }

    internal sealed class PagingStatus
    {
        public bool? Active, Configured;
        public long? Allocated;
        public long? ConfiguredInitialBytes;
        public bool? Present
        {
            get
            {
                if (Active == true || Configured == true) return true;
                return Active == false && Configured == false ? (bool?)false : null;
            }
        }
    }

    internal enum PagingWmiSettingState
    {
        Failed,
        Empty,
        Matched,
        OtherVolumesOnly,
        Indeterminate
    }

    internal sealed class PagingRawRecord
    {
        public string Name;
        public object SizeRaw;
    }

    internal sealed class PartitionMeasurements
    {
        public long? Minimum, Maximum;
        public PagingStatus Paging = new PagingStatus();
    }

    internal static partial class DiskLayout
    {
        private const long MinimumGap = 2L * 1024 * 1024;
        private const long MaxSafeMegabytes = Int64.MaxValue / 1048576L;
        private const string Namespace = @"\\.\root\Microsoft\Windows\Storage";
        private static readonly Dictionary<string, string> GptTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "c12a7328-f81f-11d2-ba4b-00a0c93ec93b", "EFI 系统分区" },
            { "e3c9e316-0b5c-4db8-817d-f92df00215ae", "Microsoft 保留分区" },
            { "de94bba4-06d1-4d40-a16a-bfd50179d6ac", "Windows 恢复分区" },
            { "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", "基本数据分区" },
            { "5808c8aa-7e8f-42e0-85d2-e1e90434cfb3", "动态磁盘元数据" },
            { "af9b60a0-1431-4f62-bc68-3311714a69ad", "动态磁盘数据" }
        };

        public static string DriveRoot(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim().Replace('/', '\\');
            if ((value.Length != 2 && value.Length != 3) || value[1] != ':' || (value.Length == 3 && value[2] != '\\'))
                return null;
            char letter = Char.ToUpperInvariant(value[0]);
            return letter >= 'A' && letter <= 'Z' ? letter + @":\" : null;
        }

        public static string SystemDriveRoot(string value) { return DriveRoot(value) ?? @"C:\"; }

        public static string DriveName(string drive) { return drive.TrimEnd('\\', ':') + " 盘"; }

        public static bool FindPartition(IEnumerable<LayoutDisk> disks, string drive, out LayoutDisk disk, out LayoutPartition partition)
        {
            var root = DriveRoot(drive);
            disk = null;
            partition = null;
            if (root == null || disks == null) return false;
            LayoutDisk candidate = null;
            LayoutPartition match = null;
            foreach (var item in disks)
            {
                if (item == null) return false;
                foreach (var part in item.Partitions)
                {
                    if (part == null || part.AccessPaths == null) return false;
                    if (!part.HasDrive(root)) continue;
                    if (match != null) return false;
                    candidate = item;
                    match = part;
                }
            }
            if (match == null || !ValidExtents(candidate)) return false;
            disk = candidate;
            partition = match;
            return true;
        }

        public static List<LayoutDisk> ReadDisks(CancellationToken token)
        {
            var disks = new List<LayoutDisk>();
            var scope = new ManagementScope(Namespace);
            ReadRows(scope, "SELECT Number,FriendlyName,UniqueId,Path,Size,PartitionStyle,LargestFreeExtent,IsOffline,IsReadOnly,IsClustered FROM MSFT_Disk", token, row =>
            {
                disks.Add(new LayoutDisk
                {
                    Number = Int(row, "Number"), Name = Convert.ToString(row["FriendlyName"]), Bytes = Long(row, "Size"),
                    Identity = Convert.ToString(row["UniqueId"]), DevicePath = Convert.ToString(row["Path"]),
                    Style = Int(row, "PartitionStyle"), LargestFree = row["LargestFreeExtent"] == null ? (long?)null : Long(row, "LargestFreeExtent"),
                    Offline = Bool(row, "IsOffline"), ReadOnly = Bool(row, "IsReadOnly"), Clustered = Bool(row, "IsClustered")
                });
            });
            var diskMap = disks.ToDictionary(disk => disk.Number);
            ReadRows(scope, "SELECT * FROM MSFT_Partition", token, row =>
            {
                LayoutDisk disk;
                if (!diskMap.TryGetValue(Int(row, "DiskNumber"), out disk)) return;
                var letter = Convert.ToString(row["DriveLetter"]).Trim('\0', ' ');
                var paths = (row["AccessPaths"] as string[]) ?? new string[0];
                var letters = paths.Where(path => path != null && path.Length == 3 && path[1] == ':' && path[2] == '\\')
                    .Select(path => path.Substring(0, 2).ToUpperInvariant()).ToList();
                if (letter.Length != 0) letters.Insert(0, letter + ":");
                var gpt = Convert.ToString(row["GptType"]).Trim('{', '}');
                var mbr = Int(row, "MbrType");
                string type;
                if (disk.Style == 2)
                {
                    if (!GptTypes.TryGetValue(gpt, out type)) type = "其他 GPT 分区";
                }
                else type = mbr == 0x27 ? "Windows 恢复分区" : mbr == 0x42 ? "动态磁盘分区" : "MBR 分区";
                var part = new LayoutPartition
                {
                    Number = Int(row, "PartitionNumber"), Letter = letters.FirstOrDefault(),
                    AccessPaths = paths,
                    Letters = String.Join(", ", letters.Distinct(StringComparer.OrdinalIgnoreCase)),
                    Identity = Convert.ToString(row["Guid"]), BasicData = gpt.Equals("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", StringComparison.OrdinalIgnoreCase),
                    Boot = Bool(row, "IsBoot"), System = Bool(row, "IsSystem"), Hidden = Bool(row, "IsHidden"),
                    Stable = Int(row, "TransitionState") == 1 && !Bool(row, "IsShadowCopy") && !Bool(row, "IsDAX"),
                    Type = type, Offset = Long(row, "Offset"), Bytes = Long(row, "Size"), ReadOnly = Bool(row, "IsReadOnly"),
                    Offline = Bool(row, "IsOffline"), Dynamic = mbr == 0x42 || type.StartsWith("动态磁盘", StringComparison.Ordinal)
                };
                disk.Partitions.Add(part);
            });
            disks.Sort((a, b) => a.Number.CompareTo(b.Number));
            foreach (var disk in disks) disk.Partitions.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            return disks;
        }

        public static LayoutView Read(string systemDrive, CancellationToken token)
        {
            var view = new LayoutView();
            view.Volumes.AddRange(Inventory.Volumes());
            view.Disks.AddRange(ReadDisks(token));
            LayoutDisk disk;
            LayoutPartition part;
            FindPartition(view.Disks, systemDrive, out disk, out part);
            var volume = view.Volume(systemDrive);
            var format = volume == null ? null : volume.Format;
            var advice = Assess(disk, part, format, null);
            if (part != null && advice.State == ExtensionState.Unknown && Adjacent(disk, part) >= MinimumGap)
            {
                var supported = ReadSupportedSizes(disk, part, token).Maximum;
                if (!supported.HasValue) view.Notes.Add("Windows 未返回 " + DriveName(systemDrive) + "可扩展上限。可在系统磁盘管理中进一步核对。");
                advice = Assess(disk, part, format, supported);
            }
            view.SystemExtension = advice;
            view.ReadAt = DateTime.Now;
            return view;
        }

        public static PartitionMeasurements ReadMeasurements(LayoutDisk disk, LayoutPartition partition, CancellationToken token)
        {
            var result = ReadSupportedSizes(disk, partition, token);
            var paths = partition.AccessPaths.Concat(new[] { DriveRoot(partition.Letter) }).Where(path => !String.IsNullOrWhiteSpace(path));
            result.Paging = ReadPaging(paths.ToArray(), token);
            return result;
        }

        private static PartitionMeasurements ReadSupportedSizes(LayoutDisk disk, LayoutPartition partition, CancellationToken token)
        {
            var result = new PartitionMeasurements();
            try
            {
                ReadRows(new ManagementScope(Namespace), "SELECT * FROM MSFT_Partition WHERE DiskNumber=" + disk.Number.ToString(CultureInfo.InvariantCulture)
                    + " AND PartitionNumber=" + partition.Number.ToString(CultureInfo.InvariantCulture), token, row =>
                {
                    var instance = (ManagementObject)row;
                    using (var size = instance.InvokeMethod("GetSupportedSize", null, new InvokeMethodOptions(null, TimeSpan.FromSeconds(8))))
                    {
                        if (size == null || PartitionInput.StatusCode(size["ReturnValue"]) != 0) return;
                        if (size["SizeMin"] != null) result.Minimum = Long(size, "SizeMin");
                        if (size["SizeMax"] != null) result.Maximum = Long(size, "SizeMax");
                    }
                });
            }
            catch (ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
            return result;
        }

        internal static bool TryMegabytesToBytes(long mb, out long bytes)
        {
            bytes = 0;
            if (mb <= 0 || mb > MaxSafeMegabytes) return false;
            bytes = mb * 1048576L;
            return true;
        }

        internal static bool TrySafeAdd(long current, long add, out long sum)
        {
            sum = 0;
            if (current < 0 || add < 0 || current > Int64.MaxValue - add) return false;
            sum = current + add;
            return true;
        }

        internal static bool TryConvertInt64(object raw, out long value)
        {
            value = 0;
            if (raw == null || raw == DBNull.Value) return false;
            try
            {
                value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                return true;
            }
            catch (FormatException) { return false; }
            catch (OverflowException) { return false; }
            catch (InvalidCastException) { return false; }
        }

        internal static bool TryNormalizePageFilePath(string raw, out string normalized, out bool isAutoManaged)
        {
            normalized = null;
            isAutoManaged = false;
            if (String.IsNullOrWhiteSpace(raw)) return false;

            var trimmed = raw.Trim();
            if (trimmed.StartsWith("\"", StringComparison.Ordinal) || trimmed.EndsWith("\"", StringComparison.Ordinal))
            {
                if (trimmed.Length < 2 || !trimmed.StartsWith("\"", StringComparison.Ordinal) || !trimmed.EndsWith("\"", StringComparison.Ordinal))
                    return false;
                trimmed = trimmed.Substring(1, trimmed.Length - 2).Trim();
            }
            if (trimmed.Length == 0 || trimmed.IndexOf('"') >= 0) return false;

            trimmed = trimmed.Replace('/', '\\');
            if (String.Equals(trimmed, @"?:\pagefile.sys", StringComparison.OrdinalIgnoreCase))
            {
                normalized = @"?:\pagefile.sys";
                isAutoManaged = true;
                return true;
            }

            if (trimmed.Length < 3 || trimmed[1] != ':' || trimmed[2] != '\\') return false;
            char drive = trimmed[0];
            if (!((drive >= 'A' && drive <= 'Z') || (drive >= 'a' && drive <= 'z'))) return false;
            if (trimmed.IndexOf('?') >= 0 || trimmed.IndexOf('*') >= 0) return false;

            string full;
            try { full = Path.GetFullPath(trimmed); }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }

            if (!String.Equals(Path.GetFileName(full), "pagefile.sys", StringComparison.OrdinalIgnoreCase))
                return false;
            normalized = full;
            return true;
        }

        internal static bool TryParseRegistryPagingEntry(string line, out string normalizedPath, out bool isAutoManaged, out long? initialBytes)
        {
            normalizedPath = null;
            isAutoManaged = false;
            initialBytes = null;
            if (String.IsNullOrWhiteSpace(line)) return false;

            var s = line.Trim();
            string rawPath;
            string rest;
            if (s[0] == '"')
            {
                int close = s.IndexOf('"', 1);
                if (close <= 1) return false;
                if (close + 1 < s.Length && !Char.IsWhiteSpace(s[close + 1])) return false;
                rawPath = s.Substring(0, close + 1);
                rest = close + 1 < s.Length ? s.Substring(close + 1).Trim() : "";
            }
            else
            {
                int ws = -1;
                for (int i = 0; i < s.Length; i++)
                {
                    if (Char.IsWhiteSpace(s[i])) { ws = i; break; }
                }
                rawPath = ws >= 0 ? s.Substring(0, ws) : s;
                rest = ws >= 0 ? s.Substring(ws + 1).Trim() : "";
            }

            if (!TryNormalizePageFilePath(rawPath, out normalizedPath, out isAutoManaged))
                return false;

            if (String.IsNullOrEmpty(rest)) return true;
            var tokens = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length != 2) return false;

            long minMb;
            long maxMb;
            if (!Int64.TryParse(tokens[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out minMb) ||
                !Int64.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out maxMb) ||
                minMb < 0 || maxMb < 0)
                return false;

            if (minMb > 0)
            {
                long bytes;
                if (!TryMegabytesToBytes(minMb, out bytes)) return false;
                initialBytes = bytes;
            }
            if (maxMb > MaxSafeMegabytes) return false;
            return true;
        }

        private static bool PathOnVolumeNormalized(string normalizedPageFile, IEnumerable<string> paths)
        {
            if (String.IsNullOrEmpty(normalizedPageFile) || paths == null) return false;
            foreach (var path in paths)
            {
                if (String.IsNullOrWhiteSpace(path)) continue;
                var prefix = path.Trim().Replace('/', '\\').TrimEnd('\\') + "\\";
                if (normalizedPageFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        internal static bool PageFileOnVolume(string name, IEnumerable<string> paths)
        {
            string normalized;
            bool isAutoManaged;
            if (!TryNormalizePageFilePath(name, out normalized, out isAutoManaged) || isAutoManaged)
                return false;
            return PathOnVolumeNormalized(normalized, paths);
        }

        private static PagingStatus ReadPaging(string[] paths, CancellationToken token)
        {
            if (paths == null || paths.Length == 0) return new PagingStatus();
            var scope = new ManagementScope(@"\\.\root\cimv2");

            bool usageFailed = false;
            var usageRows = new List<PagingRawRecord>();
            try
            {
                ReadRows(scope, "SELECT Name,AllocatedBaseSize FROM Win32_PageFileUsage", token, row =>
                    usageRows.Add(new PagingRawRecord
                    {
                        Name = SafeRawString(row, "Name"),
                        SizeRaw = SafeRawObject(row, "AllocatedBaseSize")
                    }));
            }
            catch (ManagementException) { usageFailed = true; }
            catch (UnauthorizedAccessException) { usageFailed = true; }
            catch (COMException) { usageFailed = true; }

            bool settingFailed = false;
            var settingRows = new List<PagingRawRecord>();
            try
            {
                ReadRows(scope, "SELECT Name,InitialSize FROM Win32_PageFileSetting", token, row =>
                    settingRows.Add(new PagingRawRecord
                    {
                        Name = SafeRawString(row, "Name"),
                        SizeRaw = SafeRawObject(row, "InitialSize")
                    }));
            }
            catch (ManagementException) { settingFailed = true; }
            catch (UnauthorizedAccessException) { settingFailed = true; }
            catch (COMException) { settingFailed = true; }

            var registryValues = TryReadRegistryPagingValues();
            return EvaluatePagingEvidence(usageFailed, usageRows, settingFailed, settingRows, registryValues, paths);
        }

        internal static PagingStatus EvaluatePagingEvidence(bool usageFailed, IEnumerable<PagingRawRecord> usageRows,
            bool settingFailed, IEnumerable<PagingRawRecord> settingRows, string[] registryValues, string[] paths)
        {
            var paging = new PagingStatus();
            if (paths == null || paths.Length == 0) return paging;

            var usageByPath = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
            bool usageAnyMatched = false;
            bool usageAnyInvalid = false;
            bool usageValueBroken = false;

            if (!usageFailed && usageRows != null)
            {
                foreach (var row in usageRows)
                {
                    if (row == null) continue;
                    string norm;
                    bool autoManaged;
                    if (!TryNormalizePageFilePath(row.Name, out norm, out autoManaged))
                    {
                        usageAnyInvalid = true;
                        continue;
                    }
                    if (autoManaged || !PathOnVolumeNormalized(norm, paths)) continue;

                    usageAnyMatched = true;
                    long mb;
                    long rowBytes = 0;
                    bool validSize = TryConvertInt64(row.SizeRaw, out mb) && TryMegabytesToBytes(mb, out rowBytes);

                    long? existing;
                    if (usageByPath.TryGetValue(norm, out existing))
                    {
                        if (!validSize || !existing.HasValue || existing.Value != rowBytes)
                        {
                            usageByPath[norm] = null;
                            usageValueBroken = true;
                        }
                    }
                    else
                    {
                        usageByPath[norm] = validSize ? (long?)rowBytes : null;
                        if (!validSize) usageValueBroken = true;
                    }
                }
            }

            if (usageFailed)
            {
                paging.Active = null;
                paging.Allocated = null;
            }
            else if (usageAnyMatched)
            {
                paging.Active = true;
                if (usageValueBroken)
                {
                    paging.Allocated = null;
                }
                else
                {
                    long totalAllocated = 0;
                    bool sumOk = true;
                    foreach (var val in usageByPath.Values)
                    {
                        long next;
                        if (!val.HasValue || !TrySafeAdd(totalAllocated, val.Value, out next))
                        {
                            sumOk = false;
                            break;
                        }
                        totalAllocated = next;
                    }
                    paging.Allocated = sumOk && totalAllocated > 0 ? (long?)totalAllocated : null;
                }
            }
            else if (usageAnyInvalid)
            {
                paging.Active = null;
                paging.Allocated = null;
            }
            else
            {
                paging.Active = false;
                paging.Allocated = null;
            }

            var settingByPath = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
            bool settingValueBroken = false;
            var settingState = ClassifySettingRows(settingFailed, settingRows, paths, settingByPath, out settingValueBroken);

            long? wmiInitialBytes = null;
            if (settingState == PagingWmiSettingState.Matched && !settingValueBroken && settingByPath.Count > 0)
            {
                long totalInit = 0;
                bool anyInit = false;
                bool initOk = true;
                foreach (var val in settingByPath.Values)
                {
                    if (!val.HasValue) continue;
                    anyInit = true;
                    long next;
                    if (!TrySafeAdd(totalInit, val.Value, out next))
                    {
                        initOk = false;
                        break;
                    }
                    totalInit = next;
                }
                if (initOk && anyInit && totalInit > 0) wmiInitialBytes = totalInit;
            }

            long? regInitialBytes;
            var regResult = ParseConfiguredPagingFromRegistryValues(registryValues, paths, out regInitialBytes);

            if (settingState == PagingWmiSettingState.Empty)
                paging.Configured = regResult;
            else if (settingState == PagingWmiSettingState.Failed || settingState == PagingWmiSettingState.Indeterminate)
                paging.Configured = regResult == true ? (bool?)true : null;
            else if (settingState == PagingWmiSettingState.Matched)
                paging.Configured = regResult == false ? (bool?)null : true;
            else if (settingState == PagingWmiSettingState.OtherVolumesOnly)
                paging.Configured = regResult == false ? (bool?)false : null;

            if (paging.Configured == true)
                paging.ConfiguredInitialBytes = wmiInitialBytes ?? regInitialBytes;

            return paging;
        }

        private static PagingWmiSettingState ClassifySettingRows(bool settingFailed, IEnumerable<PagingRawRecord> settingRows,
            string[] paths, Dictionary<string, long?> settingByPath, out bool initialValueBroken)
        {
            initialValueBroken = false;
            if (settingFailed) return PagingWmiSettingState.Failed;
            if (settingRows == null) return PagingWmiSettingState.Empty;

            bool anyRow = false;
            bool anyInvalid = false;
            bool anyAuto = false;
            bool anyMatched = false;
            bool anyOther = false;

            foreach (var row in settingRows)
            {
                if (row == null) continue;
                anyRow = true;
                string norm;
                bool autoManaged;
                if (!TryNormalizePageFilePath(row.Name, out norm, out autoManaged))
                {
                    anyInvalid = true;
                    continue;
                }
                if (autoManaged)
                {
                    anyAuto = true;
                    continue;
                }
                if (!PathOnVolumeNormalized(norm, paths))
                {
                    anyOther = true;
                    continue;
                }

                anyMatched = true;
                long mb;
                long rowBytes = 0;
                bool validPositive = false;
                bool validNumber = TryConvertInt64(row.SizeRaw, out mb) && mb >= 0;
                if (validNumber && mb > 0)
                    validPositive = TryMegabytesToBytes(mb, out rowBytes);
                else if (validNumber && mb == 0)
                    validPositive = false;

                bool overflowOrBad = row.SizeRaw != null && row.SizeRaw != DBNull.Value &&
                    (!validNumber || (mb > 0 && !validPositive));

                long? existing;
                if (settingByPath.TryGetValue(norm, out existing))
                {
                    long? candidate = validPositive ? (long?)rowBytes : null;
                    if (overflowOrBad || existing != candidate)
                    {
                        settingByPath[norm] = null;
                        initialValueBroken = true;
                    }
                }
                else
                {
                    if (overflowOrBad) initialValueBroken = true;
                    settingByPath[norm] = validPositive ? (long?)rowBytes : null;
                }
            }

            if (anyInvalid || anyAuto) return PagingWmiSettingState.Indeterminate;
            if (!anyRow) return PagingWmiSettingState.Empty;
            if (anyMatched) return PagingWmiSettingState.Matched;
            if (anyOther) return PagingWmiSettingState.OtherVolumesOnly;
            return PagingWmiSettingState.Empty;
        }

        private static string[] TryReadRegistryPagingValues()
        {
            try
            {
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", false))
                {
                    if (key == null) return null;
                    return key.GetValue("PagingFiles") as string[];
                }
            }
            catch (SecurityException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (IOException) { return null; }
        }

        internal static bool? ParseConfiguredPagingFromRegistryValues(string[] values, string[] paths)
        {
            long? ignoredInitial;
            return ParseConfiguredPagingFromRegistryValues(values, paths, out ignoredInitial);
        }

        internal static bool? ParseConfiguredPagingFromRegistryValues(string[] values, string[] paths, out long? configuredInitialBytes)
        {
            configuredInitialBytes = null;
            if (values == null || paths == null || paths.Length == 0) return null;

            bool sawAutoManaged = false;
            bool sawInvalidLine = false;
            bool sawExplicitOther = false;
            var matchedByPath = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
            bool initialBroken = false;

            for (int i = 0; i < values.Length; i++)
            {
                var line = values[i];
                if (String.IsNullOrWhiteSpace(line)) continue;

                string norm;
                bool autoManaged;
                long? entryInit;
                if (!TryParseRegistryPagingEntry(line, out norm, out autoManaged, out entryInit))
                {
                    sawInvalidLine = true;
                    continue;
                }
                if (autoManaged)
                {
                    sawAutoManaged = true;
                    continue;
                }
                if (!PathOnVolumeNormalized(norm, paths))
                {
                    sawExplicitOther = true;
                    continue;
                }

                long? existing;
                if (matchedByPath.TryGetValue(norm, out existing))
                {
                    if (existing != entryInit)
                    {
                        matchedByPath[norm] = null;
                        initialBroken = true;
                    }
                }
                else
                {
                    matchedByPath[norm] = entryInit;
                }
            }

            if (matchedByPath.Count > 0)
            {
                if (!initialBroken)
                {
                    long total = 0;
                    bool anyInit = false;
                    bool ok = true;
                    foreach (var val in matchedByPath.Values)
                    {
                        if (!val.HasValue) continue;
                        anyInit = true;
                        long next;
                        if (!TrySafeAdd(total, val.Value, out next)) { ok = false; break; }
                        total = next;
                    }
                    if (ok && anyInit && total > 0) configuredInitialBytes = total;
                }
                return true;
            }

            if (sawAutoManaged || sawInvalidLine) return null;
            return sawExplicitOther ? (bool?)false : null;
        }

        internal static bool ValidExtents(LayoutDisk disk)
        {
            if (disk == null || disk.Bytes <= 0 || disk.LargestFree < 0 || disk.LargestFree > disk.Bytes ||
                disk.Partitions.Any(p => p == null)) return false;
            long end = 0;
            foreach (var part in disk.Partitions.OrderBy(p => p.Offset))
            {
                // Validate by subtraction before adding offset and size, including on malformed provider data.
                if (part.Offset < end || part.Bytes <= 0 || part.Bytes > disk.Bytes - part.Offset) return false;
                end = part.Offset + part.Bytes;
            }
            return true;
        }

        public static List<LayoutSegment> Segments(LayoutDisk disk)
        {
            var segments = new List<LayoutSegment>();
            if (!ValidExtents(disk)) return segments;
            long end = 0;
            foreach (var part in disk.Partitions.OrderBy(partition => partition.Offset))
            {
                var gap = part.Offset - end;
                if (gap >= MinimumGap && disk.LargestFree.HasValue && disk.LargestFree.Value >= MinimumGap)
                    segments.Add(new LayoutSegment { Offset = end, Bytes = Math.Min(gap, disk.LargestFree.Value) });
                segments.Add(new LayoutSegment { Offset = part.Offset, Bytes = part.Bytes, Partition = part });
                end = Math.Max(end, part.Offset + part.Bytes);
            }
            var trailing = disk.Bytes - end;
            if (trailing >= MinimumGap && disk.LargestFree.HasValue && disk.LargestFree.Value >= MinimumGap)
                segments.Add(new LayoutSegment { Offset = end, Bytes = Math.Min(trailing, disk.LargestFree.Value) });
            return segments;
        }

        public static ExtensionAdvice Assess(LayoutDisk disk, LayoutPartition partition, string format, long? maximum)
        {
            if (disk == null || partition == null)
                return Advice(ExtensionState.Unknown, "Windows 未返回所选卷与物理分区的对应关系。");
            if (!ValidExtents(disk) || !disk.Partitions.Contains(partition))
                return Advice(ExtensionState.Unknown, "分区范围缺失、重叠或超出磁盘，无法判断相邻空间。");
            var found = partition.Label + " 位于磁盘 " + disk.Number + "。";
            if (disk.Offline || disk.ReadOnly || partition.Offline || partition.ReadOnly)
                return Advice(ExtensionState.Blocked, found + " 磁盘或分区处于脱机或只读状态。");
            if (!String.IsNullOrWhiteSpace(format) && !format.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && !format.Equals("ReFS", StringComparison.OrdinalIgnoreCase))
                return Advice(ExtensionState.Blocked, found + " 文件系统为 " + format + "，Windows 磁盘管理要求 NTFS 或 ReFS。");
            if (disk.Partitions.Any(part => part.Dynamic) || (disk.Style != 1 && disk.Style != 2))
                return Advice(ExtensionState.Unknown, found + " 当前布局不适用基本磁盘判断。");
            var adjacent = Adjacent(disk, partition);
            if (maximum.HasValue && maximum.Value <= partition.Bytes)
                return Advice(ExtensionState.Blocked, found + " Windows 返回的最大分区大小等于或小于当前大小。");
            if (maximum.HasValue && maximum.Value - partition.Bytes > adjacent)
                return Advice(ExtensionState.Unknown, found + " Windows 返回的上限超出右侧相邻空间，需重新核对布局。");
            if (maximum.HasValue && !String.IsNullOrWhiteSpace(format))
                return Advice(ExtensionState.Supported, found + " Windows 查询显示可扩展约 " + Units.Size(maximum.Value - partition.Bytes) + "，请在磁盘管理复核。");
            if (adjacent < MinimumGap || (disk.LargestFree.HasValue && disk.LargestFree.Value < MinimumGap))
            {
                var next = NextPartition(disk, partition);
                var reason = next == null ? "" : "右侧紧接 " + next.Label + "。";
                return Advice(ExtensionState.Blocked, found + " " + reason + "未发现可供直接扩展的相邻未分配空间。");
            }
            return Advice(ExtensionState.Unknown, found + " 右侧检测到约 " + Units.Size(adjacent) + " 的间隙，可用上限需要 Windows 确认。");
        }

        private static ExtensionAdvice Advice(ExtensionState state, string message)
        {
            return new ExtensionAdvice { State = state, Detail = message };
        }

        private static LayoutPartition NextPartition(LayoutDisk disk, LayoutPartition partition)
        {
            return disk.Partitions.Where(part => part != partition && part.Offset >= partition.Offset).OrderBy(part => part.Offset).FirstOrDefault();
        }

        private static long Adjacent(LayoutDisk disk, LayoutPartition partition)
        {
            var next = NextPartition(disk, partition);
            return (next == null ? disk.Bytes : next.Offset) - (partition.Offset + partition.Bytes);
        }

        private static void ReadRows(ManagementScope scope, string query, CancellationToken token, Action<ManagementBaseObject> read)
        {
            token.ThrowIfCancellationRequested();
            var options = new EnumerationOptions { Timeout = TimeSpan.FromSeconds(8), ReturnImmediately = true };
            using (var search = new ManagementObjectSearcher(scope, new ObjectQuery(query), options))
            using (var rows = search.Get())
                foreach (ManagementBaseObject row in rows)
                    using (row) { token.ThrowIfCancellationRequested(); read(row); }
        }

        private static int Int(ManagementBaseObject row, string name) { return Convert.ToInt32(row[name], CultureInfo.InvariantCulture); }
        private static long Long(ManagementBaseObject row, string name) { return Convert.ToInt64(row[name], CultureInfo.InvariantCulture); }
        private static bool Bool(ManagementBaseObject row, string name) { return Convert.ToBoolean(row[name], CultureInfo.InvariantCulture); }
        private static object SafeRawObject(ManagementBaseObject row, string name)
        {
            try { return row[name]; }
            catch (ManagementException) { return null; }
            catch (COMException) { return null; }
        }
        private static string SafeRawString(ManagementBaseObject row, string name)
        {
            var raw = SafeRawObject(row, name);
            return raw == null ? null : Convert.ToString(raw, CultureInfo.InvariantCulture);
        }
    }
}
