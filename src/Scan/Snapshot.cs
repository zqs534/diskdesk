using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.Serialization.Json;
using System.Threading;

namespace DiskDesk
{
    public sealed class Snapshot
    {
        public DateTime CapturedAt { get; set; }
        public string Windows { get; set; }
        public string Build { get; set; }
        public string Cpu { get; set; }
        public long MemoryBytes { get; set; }
        public string Architecture { get; set; }
        public List<VolumeInfo> Volumes { get; set; }
        public List<PhysicalDisk> Disks { get; set; }
        public bool DiskLayoutComplete { get; set; }
        public List<InstalledApp> Apps { get; set; }
        public List<string> Notes { get; set; }

        public Snapshot()
        {
            Volumes = new List<VolumeInfo>();
            Disks = new List<PhysicalDisk>();
            Apps = new List<InstalledApp>();
            Notes = new List<string>();
        }
    }

    public sealed class InstalledApp
    {
        public string Key { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string Publisher { get; set; }
        public string Location { get; set; }
    }

    public sealed class VolumeInfo
    {
        public string Root { get; set; }
        public string Label { get; set; }
        public string Format { get; set; }
        public long Total { get; set; }
        public long Free { get; set; }
        public double UsedPercent { get { return Total == 0 ? 0 : 100.0 * (Total - Free) / Total; } }
        public string Summary { get { return "剩余 " + Units.Size(Free) + " / " + Units.Size(Total); } }
    }

    public sealed class PhysicalDisk
    {
        public int Index { get; set; }
        public string Model { get; set; }
        public long Bytes { get; set; }
        public List<PartitionInfo> Partitions { get; set; }
        public PhysicalDisk() { Partitions = new List<PartitionInfo>(); }
    }

    public sealed class PartitionInfo
    {
        public int Index { get; set; }
        public string Type { get; set; }
        public long Offset { get; set; }
        public long Bytes { get; set; }
        public string Letters { get; set; }
    }

    internal static class Inventory
    {
        private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        public static List<VolumeInfo> Volumes(List<string> notes = null)
        {
            var volumes = new List<VolumeInfo>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    volumes.Add(new VolumeInfo
                    {
                        Root = drive.Name, Label = drive.VolumeLabel, Format = drive.DriveFormat,
                        Total = drive.TotalSize, Free = drive.TotalFreeSpace
                    });
                }
                catch (IOException) { if (notes != null) notes.Add("无法读取卷 " + drive.Name); }
                catch (UnauthorizedAccessException) { if (notes != null) notes.Add("无法访问卷 " + drive.Name); }
            }
            return volumes;
        }

        public static Snapshot Capture(CancellationToken token)
        {
            var result = new Snapshot
            {
                CapturedAt = DateTime.UtcNow,
                Windows = "Windows",
                Architecture = Environment.Is64BitOperatingSystem ? "64 位" : "32 位"
            };
            result.Volumes = Volumes(result.Notes);
            ReadWmi("SELECT Caption, BuildNumber, OSArchitecture FROM Win32_OperatingSystem", "Windows 版本", result, token, row =>
            {
                result.Windows = Text(row, "Caption");
                result.Build = Text(row, "BuildNumber");
                result.Architecture = Text(row, "OSArchitecture");
            });
            ReadWmi("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem", "物理内存", result, token,
                row => result.MemoryBytes = Number(row, "TotalPhysicalMemory"));
            var processors = new List<string>();
            ReadWmi("SELECT Name FROM Win32_Processor", "处理器", result, token, row => processors.Add(Text(row, "Name")));
            result.Cpu = String.Join("、", processors.Distinct());
            RecordDisks(result, token);
            result.Apps = ReadApps(token, result.Notes);
            result.Notes = result.Notes.Distinct().ToList();
            return result;
        }

        private static void RecordDisks(Snapshot result, CancellationToken token)
        {
            try
            {
                var disks = DiskLayout.ReadDisks(token);
                if (disks.Count != 0)
                {
                    result.Disks = disks.Select(disk => new PhysicalDisk
                    {
                        Index = disk.Number, Model = disk.Name, Bytes = disk.Bytes,
                        Partitions = disk.Partitions.Select(part => new PartitionInfo
                        {
                            Index = part.Number, Type = part.Type, Offset = part.Offset, Bytes = part.Bytes, Letters = part.Letters
                        }).ToList()
                    }).ToList();
                    result.DiskLayoutComplete = true;
                    return;
                }
            }
            catch (ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Runtime.InteropServices.COMException) { }
            result.Notes.Add("Windows 存储接口未返回完整布局。兼容查询可能遗漏保留分区。");
            ReadCompatibleDisks(result, token);
        }

        private static void ReadCompatibleDisks(Snapshot result, CancellationToken token)
        {
            ReadWmi("SELECT Index, Model, Size FROM Win32_DiskDrive", "物理磁盘", result, token, row =>
                result.Disks.Add(new PhysicalDisk { Index = (int)Number(row, "Index"), Model = Text(row, "Model"), Bytes = Number(row, "Size") }));
            var letters = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            ReadWmi("SELECT Antecedent, Dependent FROM Win32_LogicalDiskToPartition", "分区与盘符关联", result, token, row =>
            {
                var partitionId = RefId(Text(row, "Antecedent"));
                List<string> linked;
                if (!letters.TryGetValue(partitionId, out linked)) letters[partitionId] = linked = new List<string>();
                linked.Add(RefId(Text(row, "Dependent")));
            });
            ReadWmi("SELECT DeviceID, DiskIndex, Index, Size, StartingOffset, Type FROM Win32_DiskPartition", "分区布局", result, token, row =>
            {
                var diskIndex = Number(row, "DiskIndex");
                var disk = result.Disks.FirstOrDefault(d => d.Index == diskIndex);
                if (disk == null)
                {
                    disk = new PhysicalDisk { Index = (int)diskIndex, Model = "型号未知" };
                    result.Disks.Add(disk);
                }
                List<string> linked;
                disk.Partitions.Add(new PartitionInfo
                {
                    Index = (int)Number(row, "Index"), Type = Text(row, "Type"), Offset = Number(row, "StartingOffset"),
                    Bytes = Number(row, "Size"), Letters = letters.TryGetValue(Text(row, "DeviceID"), out linked) ? String.Join(", ", linked) : ""
                });
            });
            result.Disks = result.Disks.OrderBy(disk => disk.Index).ToList();
            foreach (var disk in result.Disks) disk.Partitions = disk.Partitions.OrderBy(partition => partition.Offset).ToList();
        }

        private static void ReadWmi(string query, string label, Snapshot result, CancellationToken token, Action<ManagementBaseObject> read)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var options = new EnumerationOptions { Timeout = TimeSpan.FromSeconds(8), ReturnImmediately = true };
                using (var search = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\cimv2"), new ObjectQuery(query), options))
                using (var rows = search.Get())
                {
                    foreach (ManagementBaseObject row in rows)
                    {
                        using (row)
                        {
                            token.ThrowIfCancellationRequested();
                            read(row);
                        }
                    }
                }
            }
            catch (ManagementException) { result.Notes.Add("Windows 未返回" + label + "。"); }
            catch (UnauthorizedAccessException) { result.Notes.Add("当前用户无法读取" + label + "。"); }
            catch (System.Runtime.InteropServices.COMException) { result.Notes.Add("系统查询未能完成：" + label + "。"); }
        }

        public static List<InstalledApp> ReadApps(CancellationToken token, List<string> notes = null)
        {
            var apps = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
            var views = Environment.Is64BitOperatingSystem
                ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
                : new[] { RegistryView.Default };
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var view in views)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
                    using (var root = baseKey.OpenSubKey(Uninstall, false))
                    {
                        if (root == null) continue;
                        foreach (var id in root.GetSubKeyNames())
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                using (var app = root.OpenSubKey(id, false))
                                {
                                    if (app == null || Object.Equals(app.GetValue("SystemComponent"), 1)) continue;
                                    var name = Convert.ToString(app.GetValue("DisplayName")).Trim();
                                    if (name.Length == 0) continue;
                                    var publisher = Convert.ToString(app.GetValue("Publisher")).Trim();
                                    var key = hive + "|" + id;
                                    var location = Convert.ToString(app.GetValue("InstallLocation")).Trim();
                                    if (apps.ContainsKey(key) && (location.Length == 0 || apps[key].Location.Length != 0)) continue;
                                    apps[key] = new InstalledApp
                                    {
                                        Key = key, Name = name, Publisher = publisher,
                                        Version = Convert.ToString(app.GetValue("DisplayVersion")).Trim(), Location = location
                                    };
                                }
                            }
                            catch (UnauthorizedAccessException) { if (notes != null) notes.Add("有一条软件登记因权限无法读取。"); }
                            catch (System.Security.SecurityException) { if (notes != null) notes.Add("有一条软件登记因权限无法读取。"); }
                        }
                    }
                }
                catch (UnauthorizedAccessException) { if (notes != null) notes.Add("部分软件登记范围无法读取。"); }
                catch (System.Security.SecurityException) { if (notes != null) notes.Add("部分软件登记范围无法读取。"); }
            }
            return apps.Values.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(app => app.Key).ToList();
        }

        private static string Text(ManagementBaseObject row, string field) { return Convert.ToString(row[field]).Trim(); }
        private static long Number(ManagementBaseObject row, string field) { return Convert.ToInt64(row[field]); }

        private static string RefId(string path)
        {
            int start = path.IndexOf("DeviceID=", StringComparison.OrdinalIgnoreCase);
            return start < 0 ? "" : path.Substring(start + 9).Trim('"');
        }
    }

    internal sealed class SnapshotStore
    {
        public readonly string Folder;

        public SnapshotStore(string folder) { Folder = folder; }

        public string[] Files()
        {
            return Directory.Exists(Folder) ? Directory.GetFiles(Folder, "snapshot-*.json").OrderByDescending(path => path).ToArray() : new string[0];
        }

        public string Save(Snapshot snapshot)
        {
            Directory.CreateDirectory(Folder);
            var stem = "snapshot-" + snapshot.CapturedAt.ToUniversalTime().ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var draft = Path.Combine(Folder, stem + ".pending");
            var final = Path.Combine(Folder, stem + ".json");
            using (var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                new DataContractJsonSerializer(typeof(Snapshot)).WriteObject(stream, snapshot);
                stream.Flush(true);
            }
            File.Move(draft, final);
            return final;
        }

        public Snapshot Load(string file)
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > 32 * 1024 * 1024) throw new InvalidDataException("这个快照文件过大。");
                var snapshot = (Snapshot)new DataContractJsonSerializer(typeof(Snapshot)).ReadObject(stream);
                if (snapshot == null || snapshot.Apps == null || snapshot.Volumes == null || snapshot.Disks == null || snapshot.Notes == null)
                    throw new InvalidDataException("快照格式无效。");
                return snapshot;
            }
        }

        public static List<string> Compare(Snapshot before, Snapshot after)
        {
            var lines = new List<string>();
            Change(lines, "Windows", before.Windows + " " + before.Build, after.Windows + " " + after.Build);
            Change(lines, "处理器", before.Cpu, after.Cpu);
            if (before.MemoryBytes != after.MemoryBytes) Change(lines, "物理内存", Units.Size(before.MemoryBytes), Units.Size(after.MemoryBytes));
            var oldVolumes = before.Volumes.ToDictionary(volume => volume.Root, StringComparer.OrdinalIgnoreCase);
            foreach (var volume in after.Volumes.OrderBy(v => v.Root))
            {
                VolumeInfo previous;
                if (!oldVolumes.TryGetValue(volume.Root, out previous)) lines.Add("新增卷 · " + volume.Root);
                else
                {
                    Change(lines, volume.Root + " 总容量", Units.Size(previous.Total), Units.Size(volume.Total), previous.Total != volume.Total);
                    Change(lines, volume.Root + " 剩余空间", Units.Size(previous.Free), Units.Size(volume.Free), previous.Free != volume.Free);
                    oldVolumes.Remove(volume.Root);
                }
            }
            foreach (var root in oldVolumes.Keys.OrderBy(root => root)) lines.Add("移除卷 · " + root);
            CompareDisks(lines, before, after);
            var oldApps = before.Apps.ToDictionary(app => app.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var app in after.Apps)
            {
                InstalledApp previous;
                if (!oldApps.TryGetValue(app.Key, out previous))
                {
                    var matches = oldApps.Values.Where(old => old.Name == app.Name && old.Publisher == app.Publisher).Take(2).ToArray();
                    if (matches.Length == 1 && after.Apps.Count(other => other.Name == app.Name && other.Publisher == app.Publisher) == 1)
                        previous = matches[0];
                }
                if (previous == null) lines.Add("新增软件 · " + app.Name);
                else
                {
                    Change(lines, app.Name + " 版本", previous.Version, app.Version);
                    Change(lines, app.Name + " 安装路径", previous.Location, app.Location);
                    oldApps.Remove(previous.Key);
                }
            }
            foreach (var app in oldApps.Values.OrderBy(app => app.Name)) lines.Add("移除软件 · " + app.Name);
            return lines;
        }

        private static void CompareDisks(List<string> lines, Snapshot before, Snapshot after)
        {
            bool sameProvider = before.DiskLayoutComplete == after.DiskLayoutComplete;
            var previous = before.Disks.ToDictionary(disk => disk.Index);
            foreach (var device in after.Disks.OrderBy(disk => disk.Index))
            {
                PhysicalDisk old;
                string label = "磁盘 " + device.Index;
                if (!previous.TryGetValue(device.Index, out old))
                {
                    lines.Add("新增" + label + " · " + Known(device.Model));
                    continue;
                }
                previous.Remove(device.Index);
                if (sameProvider)
                {
                    Change(lines, label + " 型号", old.Model, device.Model);
                    Change(lines, label + " 总容量", Bytes(old.Bytes), Bytes(device.Bytes));
                }
                var removed = new List<PartitionInfo>(old.Partitions);
                var added = new List<PartitionInfo>(device.Partitions);
                var matches = new List<Tuple<PartitionInfo, PartitionInfo>>();
                MatchPartitions(removed, added, matches, (first, second) => !String.IsNullOrEmpty(first.Letters)
                    && String.Equals(first.Letters, second.Letters, StringComparison.OrdinalIgnoreCase));
                MatchPartitions(removed, added, matches, (first, second) => first.Offset == second.Offset);
                if (sameProvider)
                    MatchPartitions(removed, added, matches, (first, second) => first.Index == second.Index
                        && first.Type == second.Type && first.Letters == second.Letters);
                foreach (var pair in matches.OrderBy(pair => pair.Item2.Offset))
                {
                    var first = pair.Item1;
                    var second = pair.Item2;
                    string partition = label + " " + PartitionLabel(second);
                    Change(lines, partition + " 起始位置", Bytes(first.Offset), Bytes(second.Offset));
                    Change(lines, partition + " 容量", Bytes(first.Bytes), Bytes(second.Bytes));
                    Change(lines, partition + " 盘符", first.Letters, second.Letters);
                    if (sameProvider) Change(lines, partition + " 类型", first.Type, second.Type);
                }
                foreach (var partition in added)
                    lines.Add((before.DiskLayoutComplete || sameProvider ? "新增分区 · " : "较早快照未记录 · ") + label + " " + PartitionLabel(partition));
                foreach (var partition in removed)
                    lines.Add((after.DiskLayoutComplete || sameProvider ? "移除分区 · " : "较新快照未记录 · ") + label + " " + PartitionLabel(partition));
            }
            foreach (var disk in previous.Values.OrderBy(disk => disk.Index))
                lines.Add("移除磁盘 " + disk.Index + " · " + Known(disk.Model));
        }

        private static void MatchPartitions(List<PartitionInfo> before, List<PartitionInfo> after,
            List<Tuple<PartitionInfo, PartitionInfo>> matches, Func<PartitionInfo, PartitionInfo, bool> match)
        {
            foreach (var current in after.ToArray())
            {
                var prior = before.FirstOrDefault(candidate => match(candidate, current));
                if (prior == null) continue;
                matches.Add(Tuple.Create(prior, current));
                before.Remove(prior);
                after.Remove(current);
            }
        }

        private static string PartitionLabel(PartitionInfo partition)
        {
            return String.IsNullOrWhiteSpace(partition.Letters) ? "分区 " + partition.Index + "（" + Known(partition.Type) + "）" : partition.Letters;
        }

        private static string Bytes(long size) { return size.ToString("N0") + " 字节"; }

        private static void Change(List<string> lines, string label, string before, string after, bool rawDiff = false)
        {
            if (before != after || rawDiff) lines.Add(label + " · " + Known(before) + " → " + Known(after));
        }

        public static string Known(string value) { return String.IsNullOrWhiteSpace(value) ? "未知" : value; }
    }
}
