using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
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
        public string Type;
        public long Offset;
        public long Bytes;
        public bool Offline;
        public bool ReadOnly;
        public bool Dynamic;
        public string Identity;
        public bool Boot, System, Hidden, BasicData, Stable;
        public string Label { get { return String.IsNullOrEmpty(Letter) ? Type : Letter; } }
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
        public ExtensionAdvice CDrive;
        public long? FMinimumBytes;
        public bool? FPageFile;
        public long? FPageFileBytes;
        public DateTime ReadAt;
    }

    internal static partial class DiskLayout
    {
        private const long MinimumGap = 2L * 1024 * 1024;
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

        public static LayoutView Read(CancellationToken token)
        {
            var view = new LayoutView();
            var scope = new ManagementScope(Namespace);
            view.Volumes.AddRange(Inventory.Volumes());
            view.Disks.AddRange(ReadDisks(token));
            var cDisk = view.Disks.FirstOrDefault(disk => disk.Partitions.Any(part => part.Letter == "C:"));
            var cPart = cDisk == null ? null : cDisk.Partitions.First(part => part.Letter == "C:");
            var cVolume = view.Volumes.FirstOrDefault(volume => volume.Root.Equals(@"C:\", StringComparison.OrdinalIgnoreCase));
            var format = cVolume == null ? null : cVolume.Format;
            var advice = Assess(cDisk, cPart, format, null);
            if (cPart != null && advice.State == ExtensionState.Unknown && Adjacent(cDisk, cPart) >= MinimumGap)
            {
                var supported = SupportedSizes(scope, cDisk, cPart, token).Item2;
                if (!supported.HasValue) view.Notes.Add("Windows 未返回 C 盘可扩展上限。可在系统磁盘管理中进一步核对。");
                advice = Assess(cDisk, cPart, format, supported);
            }
            view.CDrive = advice;
            var fPart = cDisk == null ? null : cDisk.Partitions.FirstOrDefault(part => part.Letter == "F:");
            if (fPart != null)
            {
                view.FMinimumBytes = SupportedSizes(scope, cDisk, fPart, token).Item1;
                ReadFPageFile(view, token);
            }
            view.ReadAt = DateTime.Now;
            return view;
        }

        private static Tuple<long?, long?> SupportedSizes(ManagementScope scope, LayoutDisk disk, LayoutPartition partition, CancellationToken token)
        {
            long? minimum = null, maximum = null;
            try
            {
                ReadRows(scope, "SELECT * FROM MSFT_Partition WHERE DiskNumber=" + disk.Number.ToString(CultureInfo.InvariantCulture)
                    + " AND PartitionNumber=" + partition.Number.ToString(CultureInfo.InvariantCulture), token, row =>
                {
                    var instance = (ManagementObject)row;
                    using (var size = instance.InvokeMethod("GetSupportedSize", null, new InvokeMethodOptions(null, TimeSpan.FromSeconds(8))))
                    {
                        if (size == null || Int(size, "ReturnValue") != 0) return;
                        if (size["SizeMin"] != null) minimum = Long(size, "SizeMin");
                        if (size["SizeMax"] != null) maximum = Long(size, "SizeMax");
                    }
                });
            }
            catch (ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
            return Tuple.Create(minimum, maximum);
        }

        private static void ReadFPageFile(LayoutView view, CancellationToken token)
        {
            bool found = false;
            long? allocated = 0;
            try
            {
                ReadRows(new ManagementScope(@"\\.\root\cimv2"), "SELECT Name,AllocatedBaseSize FROM Win32_PageFileUsage", token, row =>
                {
                    var name = Convert.ToString(row["Name"]);
                    if (!name.StartsWith(@"F:\", StringComparison.OrdinalIgnoreCase)) return;
                    found = true;
                    var size = Long(row, "AllocatedBaseSize");
                    if (size <= 0) allocated = null;
                    else allocated += size * 1024L * 1024;
                });
                view.FPageFile = found;
                view.FPageFileBytes = allocated;
            }
            catch (ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (COMException) { }
        }

        public static List<LayoutSegment> Segments(LayoutDisk disk)
        {
            var segments = new List<LayoutSegment>();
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
                return Advice(ExtensionState.Unknown, "Windows 未返回 C 盘与物理分区的对应关系。");
            var found = "C: 位于磁盘 " + disk.Number + "。";
            if (disk.Offline || disk.ReadOnly || partition.Offline || partition.ReadOnly)
                return Advice(ExtensionState.Blocked, found + " 磁盘或分区处于脱机或只读状态。");
            if (!String.IsNullOrWhiteSpace(format) && !format.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && !format.Equals("ReFS", StringComparison.OrdinalIgnoreCase))
                return Advice(ExtensionState.Blocked, found + " 文件系统为 " + format + "，Windows 磁盘管理要求 NTFS 或 ReFS。");
            if (disk.Partitions.Any(part => part.Dynamic) || (disk.Style != 1 && disk.Style != 2))
                return Advice(ExtensionState.Unknown, found + " 当前布局不适用基本磁盘判断。");
            var adjacent = Adjacent(disk, partition);
            if (maximum.HasValue && maximum.Value <= partition.Bytes)
                return Advice(ExtensionState.Blocked, found + " Windows 返回的最大分区大小等于或小于当前大小。");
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
    }
}
