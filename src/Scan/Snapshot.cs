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
        public string DirectoryRoot { get; set; }
        public string DirectoryScanMode { get; set; }
        public List<DirectorySummary> Directories { get; set; }

        public Snapshot()
        {
            Volumes = new List<VolumeInfo>();
            Disks = new List<PhysicalDisk>();
            Apps = new List<InstalledApp>();
            Notes = new List<string>();
        }
    }

    public sealed class DirectorySummary
    {
        public string Path { get; set; }
        public long Bytes { get; set; }
        public long FileCount { get; set; }
        public int Depth { get; set; }
    }

    internal enum DirectoryDeltaKind
    {
        Matched = 0,
        EnteredTopList = 1,
        ExitedTopList = 2
    }

    internal sealed class DirectoryDelta
    {
        public string Path { get; set; }
        public DirectoryDeltaKind Kind { get; set; }
        public long BeforeBytes { get; set; }
        public long AfterBytes { get; set; }
        public long BeforeFiles { get; set; }
        public long AfterFiles { get; set; }
        public int Depth { get; set; }
        public long DeltaBytes { get { return Kind == DirectoryDeltaKind.Matched ? AfterBytes - BeforeBytes : 0; } }
        public long DeltaFiles { get { return Kind == DirectoryDeltaKind.Matched ? AfterFiles - BeforeFiles : 0; } }
        public string BeforeSize
        {
            get
            {
                if (Kind == DirectoryDeltaKind.EnteredTopList) return "未收录/低于门槛";
                return Units.Size(BeforeBytes);
            }
        }
        public string AfterSize
        {
            get
            {
                if (Kind == DirectoryDeltaKind.ExitedTopList) return "未收录/低于门槛";
                return Units.Size(AfterBytes);
            }
        }
        public string SignedDelta
        {
            get
            {
                if (Kind == DirectoryDeltaKind.EnteredTopList) return "新进入前 200（原体积未收录/低于门槛）";
                if (Kind == DirectoryDeltaKind.ExitedTopList) return "移出前 200（本次未收录）";
                long delta = DeltaBytes;
                if (delta > 0) return "+" + Units.Size(delta);
                if (delta < 0) return "−" + Units.Size(-delta);
                return "0 B";
            }
        }
        public string ExactDelta
        {
            get
            {
                if (Kind == DirectoryDeltaKind.EnteredTopList)
                    return "新进入前 200（原体积未收录/低于门槛，现 " + AfterBytes.ToString("N0") + " 字节）";
                if (Kind == DirectoryDeltaKind.ExitedTopList)
                    return "移出前 200（本次未收录，原 " + BeforeBytes.ToString("N0") + " 字节）";
                long delta = DeltaBytes;
                string sign = delta > 0 ? "+" : delta < 0 ? "−" : "";
                return sign + Math.Abs(delta).ToString("N0") + " 字节（原 "
                    + BeforeBytes.ToString("N0") + " → 现 " + AfterBytes.ToString("N0") + "）";
            }
        }
    }

    internal sealed class SnapshotDiff
    {
        public readonly List<string> GeneralChanges = new List<string>();
        public readonly List<string> VolumeChanges = new List<string>();
        public readonly List<string> AppChanges = new List<string>();
        public readonly List<string> AllChanges = new List<string>();
        public readonly List<DirectoryDelta> SurgingDirectories = new List<DirectoryDelta>();
        public readonly List<DirectoryDelta> AddedLargeDirectories = new List<DirectoryDelta>();
        public readonly List<DirectoryDelta> ShrunkDirectories = new List<DirectoryDelta>();
        public readonly List<DirectoryDelta> ExitedLargeDirectories = new List<DirectoryDelta>();
        public bool HasDirectorySummaries;
        public string DirectoryNotice;
        public string DirectoryRoot;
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
            return Capture(token, null, false, null, null);
        }

        public static Snapshot Capture(CancellationToken token, ScanResult existingScan,
            bool collectDirectoriesIfMissing = false, string targetDrive = null, DiskScanner scanner = null)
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
            CaptureDirectorySummary(result, existingScan, collectDirectoriesIfMissing, targetDrive, scanner, token);
            result.Notes = result.Notes.Distinct().ToList();
            return result;
        }

        private static void CaptureDirectorySummary(Snapshot result, ScanResult existingScan,
            bool collectDirectoriesIfMissing, string targetDrive, DiskScanner scanner, CancellationToken token)
        {
            var systemDrive = DiskLayout.SystemDriveRoot(Environment.GetEnvironmentVariable("SystemDrive"));
            var desiredRoot = DiskLayout.DriveRoot(targetDrive) ?? systemDrive;
            ScanResult source = SnapshotStore.CanReuseScan(existingScan, desiredRoot) ? existingScan : null;
            if (source == null && collectDirectoriesIfMissing)
            {
                try
                {
                    var engine = scanner ?? new DiskScanner();
                    bool isSystem = String.Equals(desiredRoot, systemDrive, StringComparison.OrdinalIgnoreCase);
                    source = engine.Scan(desiredRoot, isSystem ? engine.QuickFolders() : null, token, null);
                }
                catch (OperationCanceledException) { throw; }
                catch (IOException error) { result.Notes.Add("目录摘要采集未完成：" + error.Message); }
                catch (UnauthorizedAccessException) { result.Notes.Add("当前权限未能完成目录摘要采集。"); }
            }
            if (source == null || source.Tree == null) return;
            result.DirectoryRoot = source.Root;
            result.DirectoryScanMode = source.Mode;
            result.Directories = SnapshotStore.SummarizeTree(source.Tree);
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
        public const long DefaultMinDirectoryBytes = 10L * 1024 * 1024;
        public const int DefaultMaxDirectoryDepth = 3;
        public const int DefaultMaxDirectoryCount = 200;
        public readonly string Folder;

        public SnapshotStore(string folder) { Folder = folder; }

        public static bool CanReuseScan(ScanResult scan, string targetDrive)
        {
            if (scan == null || scan.Tree == null || String.IsNullOrWhiteSpace(scan.Root) || String.IsNullOrWhiteSpace(targetDrive))
                return false;
            var scanRoot = NormalizeDirectoryRoot(scan.Root);
            var desiredRoot = NormalizeDirectoryRoot(targetDrive);
            return !String.IsNullOrEmpty(scanRoot) && String.Equals(scanRoot, desiredRoot, StringComparison.OrdinalIgnoreCase);
        }

        public static List<DirectorySummary> SummarizeTree(DirectoryNode root,
            long minBytes = DefaultMinDirectoryBytes,
            int maxDepth = DefaultMaxDirectoryDepth,
            int maxCount = DefaultMaxDirectoryCount)
        {
            if (root == null) return null;
            var collected = new List<DirectorySummary>();
            if (maxDepth <= 0 || maxCount <= 0) return collected;

            var pending = new Stack<Tuple<DirectoryNode, int>>();
            var rootChildren = root.Children;
            for (int i = rootChildren.Count - 1; i >= 0; i--)
                pending.Push(Tuple.Create(rootChildren[i], 1));

            while (pending.Count != 0)
            {
                var item = pending.Pop();
                var node = item.Item1;
                int depth = item.Item2;
                if (node.TotalBytes >= minBytes)
                {
                    collected.Add(new DirectorySummary
                    {
                        Path = node.Path,
                        Bytes = node.TotalBytes,
                        FileCount = node.TotalFileCount,
                        Depth = depth
                    });
                }
                if (depth < maxDepth)
                {
                    var sub = node.Children;
                    for (int i = sub.Count - 1; i >= 0; i--)
                        pending.Push(Tuple.Create(sub[i], depth + 1));
                }
            }

            return collected
                .OrderByDescending(entry => entry.Bytes)
                .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
                .Take(maxCount)
                .ToList();
        }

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
                var volumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var apps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var disks = new HashSet<int>();
                if (snapshot.Volumes.Any(v => v == null || String.IsNullOrWhiteSpace(v.Root) || !volumes.Add(v.Root)) ||
                    snapshot.Apps.Any(a => a == null || String.IsNullOrWhiteSpace(a.Key) || !apps.Add(a.Key)) ||
                    snapshot.Disks.Any(d => d == null || !disks.Add(d.Index) || d.Partitions == null ||
                        d.Partitions.Any(part => part == null)) ||
                    (snapshot.Directories != null && snapshot.Directories.Any(d => d == null)))
                    throw new InvalidDataException("快照存在缺失的记录、无效的分区列表或重复的标识。");
                return snapshot;
            }
        }

        public static List<string> Compare(Snapshot before, Snapshot after)
        {
            return CompareDetailed(before, after).AllChanges;
        }

        public static SnapshotDiff CompareDetailed(Snapshot before, Snapshot after)
        {
            var diff = new SnapshotDiff();
            Change(diff.GeneralChanges, "Windows", before.Windows + " " + before.Build, after.Windows + " " + after.Build);
            Change(diff.GeneralChanges, "处理器", before.Cpu, after.Cpu);
            if (before.MemoryBytes != after.MemoryBytes)
                Change(diff.GeneralChanges, "物理内存", Units.Size(before.MemoryBytes), Units.Size(after.MemoryBytes));

            var oldVolumes = before.Volumes.ToDictionary(volume => volume.Root, StringComparer.OrdinalIgnoreCase);
            foreach (var volume in after.Volumes.OrderBy(v => v.Root))
            {
                VolumeInfo previous;
                if (!oldVolumes.TryGetValue(volume.Root, out previous)) diff.VolumeChanges.Add("新增卷 · " + volume.Root);
                else
                {
                    Change(diff.VolumeChanges, volume.Root + " 总容量", Units.Size(previous.Total), Units.Size(volume.Total), previous.Total != volume.Total);
                    Change(diff.VolumeChanges, volume.Root + " 剩余空间", Units.Size(previous.Free), Units.Size(volume.Free), previous.Free != volume.Free);
                    oldVolumes.Remove(volume.Root);
                }
            }
            foreach (var root in oldVolumes.Keys.OrderBy(root => root)) diff.VolumeChanges.Add("移除卷 · " + root);

            var diskChanges = new List<string>();
            CompareDisks(diskChanges, before, after);
            diff.GeneralChanges.AddRange(diskChanges);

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
                if (previous == null) diff.AppChanges.Add("新增软件 · " + app.Name);
                else
                {
                    Change(diff.AppChanges, app.Name + " 版本", previous.Version, app.Version);
                    Change(diff.AppChanges, app.Name + " 安装路径", previous.Location, app.Location);
                    oldApps.Remove(previous.Key);
                }
            }
            foreach (var app in oldApps.Values.OrderBy(app => app.Name)) diff.AppChanges.Add("移除软件 · " + app.Name);

            var systemHeaderCount = diff.GeneralChanges.Count - diskChanges.Count;
            for (int i = 0; i < systemHeaderCount; i++) diff.AllChanges.Add(diff.GeneralChanges[i]);
            diff.AllChanges.AddRange(diff.VolumeChanges);
            diff.AllChanges.AddRange(diskChanges);
            diff.AllChanges.AddRange(diff.AppChanges);

            CompareDirectories(diff, before, after);
            return diff;
        }

        private static void CompareDirectories(SnapshotDiff diff, Snapshot before, Snapshot after)
        {
            if (before.Directories == null || after.Directories == null)
            {
                diff.HasDirectorySummaries = false;
                diff.DirectoryNotice = "旧版快照不含目录摘要，仅展示卷与软件差异。";
                return;
            }
            var beforeRoot = NormalizeDirectoryRoot(before.DirectoryRoot);
            var afterRoot = NormalizeDirectoryRoot(after.DirectoryRoot);
            if (!String.IsNullOrEmpty(beforeRoot) && !String.IsNullOrEmpty(afterRoot) &&
                !String.Equals(beforeRoot, afterRoot, StringComparison.OrdinalIgnoreCase))
            {
                diff.HasDirectorySummaries = false;
                diff.DirectoryNotice = "两份快照的目录摘要分属不同位置（" + beforeRoot + " / " + afterRoot + "），仅展示卷与软件差异。";
                return;
            }

            diff.HasDirectorySummaries = true;
            diff.DirectoryRoot = !String.IsNullOrEmpty(afterRoot) ? afterRoot : beforeRoot;
            if (!String.IsNullOrWhiteSpace(before.DirectoryScanMode) && !String.IsNullOrWhiteSpace(after.DirectoryScanMode) &&
                !String.Equals(before.DirectoryScanMode, after.DirectoryScanMode, StringComparison.Ordinal))
            {
                diff.DirectoryNotice = "两份快照的目录扫描范围不同（" + before.DirectoryScanMode + " → " + after.DirectoryScanMode + "），增减结果仅供参考。";
            }

            var priorMap = BuildDirectoryMap(before.Directories);
            var currentMap = BuildDirectoryMap(after.Directories);

            foreach (var current in currentMap.Values)
            {
                DirectorySummary prior;
                if (!priorMap.TryGetValue(current.Path, out prior))
                {
                    if (current.Bytes > 0)
                    {
                        diff.AddedLargeDirectories.Add(new DirectoryDelta
                        {
                            Path = current.Path,
                            Kind = DirectoryDeltaKind.EnteredTopList,
                            BeforeBytes = 0,
                            AfterBytes = current.Bytes,
                            BeforeFiles = 0,
                            AfterFiles = current.FileCount,
                            Depth = current.Depth
                        });
                    }
                    continue;
                }
                priorMap.Remove(current.Path);
                long delta = current.Bytes - prior.Bytes;
                if (delta == 0) continue;
                var entry = new DirectoryDelta
                {
                    Path = current.Path,
                    Kind = DirectoryDeltaKind.Matched,
                    BeforeBytes = prior.Bytes,
                    AfterBytes = current.Bytes,
                    BeforeFiles = prior.FileCount,
                    AfterFiles = current.FileCount,
                    Depth = current.Depth
                };
                if (delta > 0) diff.SurgingDirectories.Add(entry);
                else diff.ShrunkDirectories.Add(entry);
            }

            foreach (var removed in priorMap.Values)
            {
                if (removed.Bytes <= 0) continue;
                diff.ExitedLargeDirectories.Add(new DirectoryDelta
                {
                    Path = removed.Path,
                    Kind = DirectoryDeltaKind.ExitedTopList,
                    BeforeBytes = removed.Bytes,
                    AfterBytes = 0,
                    BeforeFiles = removed.FileCount,
                    AfterFiles = 0,
                    Depth = removed.Depth
                });
            }

            diff.SurgingDirectories.Sort((a, b) =>
            {
                int cmp = b.DeltaBytes.CompareTo(a.DeltaBytes);
                return cmp != 0 ? cmp : String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            diff.AddedLargeDirectories.Sort((a, b) =>
            {
                int cmp = b.AfterBytes.CompareTo(a.AfterBytes);
                return cmp != 0 ? cmp : String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            diff.ShrunkDirectories.Sort((a, b) =>
            {
                int cmp = Math.Abs(b.DeltaBytes).CompareTo(Math.Abs(a.DeltaBytes));
                return cmp != 0 ? cmp : String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            diff.ExitedLargeDirectories.Sort((a, b) =>
            {
                int cmp = b.BeforeBytes.CompareTo(a.BeforeBytes);
                return cmp != 0 ? cmp : String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
        }

        private static Dictionary<string, DirectorySummary> BuildDirectoryMap(IEnumerable<DirectorySummary> items)
        {
            var map = new Dictionary<string, DirectorySummary>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (item == null || String.IsNullOrWhiteSpace(item.Path)) continue;
                var key = item.Path.Trim();
                if (!map.ContainsKey(key)) map[key] = item;
            }
            return map;
        }

        private static string NormalizeDirectoryRoot(string root)
        {
            if (String.IsNullOrWhiteSpace(root)) return "";
            return DiskLayout.DriveRoot(root) ?? root.Trim().TrimEnd('\\');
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
