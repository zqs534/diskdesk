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
        public ulong DeltaMagnitude
        {
            get
            {
                return AfterBytes >= BeforeBytes
                    ? unchecked((ulong)(AfterBytes - BeforeBytes))
                    : unchecked((ulong)(BeforeBytes - AfterBytes));
            }
        }
        public long DeltaBytes { get { return Kind == DirectoryDeltaKind.Matched ? unchecked(AfterBytes - BeforeBytes) : 0; } }
        public long DeltaFiles { get { return Kind == DirectoryDeltaKind.Matched ? unchecked(AfterFiles - BeforeFiles) : 0; } }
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
                if (AfterBytes > BeforeBytes) return "+" + Units.Size(DeltaMagnitude);
                if (AfterBytes < BeforeBytes) return "−" + Units.Size(DeltaMagnitude);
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
                string sign = AfterBytes > BeforeBytes ? "+" : AfterBytes < BeforeBytes ? "−" : "";
                return sign + DeltaMagnitude.ToString("N0") + " 字节（原 "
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

        internal sealed class RawAppRegistration
        {
            public string Hive { get; set; }
            public string View { get; set; }
            public string Id { get; set; }
            public string Name { get; set; }
            public string Publisher { get; set; }
            public string Version { get; set; }
            public string Location { get; set; }
        }

        internal static List<InstalledApp> MergeApps(IEnumerable<RawAppRegistration> rawEntries)
        {
            var apps = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
            var seenMirrors = new Dictionary<string, List<InstalledApp>>(StringComparer.OrdinalIgnoreCase);
            if (rawEntries == null) return new List<InstalledApp>();

            foreach (var raw in rawEntries)
            {
                if (raw == null) continue;
                var name = (raw.Name ?? "").Trim();
                if (name.Length == 0) continue;
                var publisher = (raw.Publisher ?? "").Trim();
                var version = (raw.Version ?? "").Trim();
                var location = (raw.Location ?? "").Trim();
                var view = String.IsNullOrWhiteSpace(raw.View) ? "Default" : raw.View.Trim();
                var hive = (raw.Hive ?? "").Trim();
                var id = raw.Id ?? "";
                var fullKey = hive + "|" + view + "|" + id;
                var mirrorKey = hive + "|" + id;
                var normLoc = Win32MigrationPlan.Normalize(location) ?? location;

                if (apps.ContainsKey(fullKey) && (location.Length == 0 || apps[fullKey].Location.Length != 0))
                    continue;

                List<InstalledApp> siblings;
                if (seenMirrors.TryGetValue(mirrorKey, out siblings))
                {
                    bool isExactMirror = siblings.Any(existing =>
                        !String.Equals(existing.Key, fullKey, StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(existing.Name ?? "", name, StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(existing.Publisher ?? "", publisher, StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(existing.Version ?? "", version, StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(Win32MigrationPlan.Normalize(existing.Location) ?? (existing.Location ?? ""), normLoc, StringComparison.OrdinalIgnoreCase));
                    if (isExactMirror) continue;
                }

                var entry = new InstalledApp
                {
                    Key = fullKey, Name = name, Publisher = publisher,
                    Version = version, Location = location
                };
                apps[fullKey] = entry;
                if (!seenMirrors.TryGetValue(mirrorKey, out siblings))
                {
                    siblings = new List<InstalledApp>();
                    seenMirrors[mirrorKey] = siblings;
                }
                siblings.RemoveAll(existing => String.Equals(existing.Key, fullKey, StringComparison.OrdinalIgnoreCase));
                siblings.Add(entry);
            }

            return apps.Values.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(app => app.Key).ToList();
        }

        public static List<InstalledApp> ReadApps(CancellationToken token, List<string> notes = null)
        {
            var raw = new List<RawAppRegistration>();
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
                                    raw.Add(new RawAppRegistration
                                    {
                                        Hive = hive.ToString(),
                                        View = view.ToString(),
                                        Id = id,
                                        Name = name,
                                        Publisher = Convert.ToString(app.GetValue("Publisher")).Trim(),
                                        Version = Convert.ToString(app.GetValue("DisplayVersion")).Trim(),
                                        Location = Convert.ToString(app.GetValue("InstallLocation")).Trim()
                                    });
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
            return MergeApps(raw);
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
            if (scan == null || scan.Stale || scan.Tree == null || String.IsNullOrWhiteSpace(scan.Root) || String.IsNullOrWhiteSpace(targetDrive))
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
            return DirectoryQuery.Top(root, minBytes, maxDepth, maxCount).Select(item => new DirectorySummary
            {
                Path = item.Node.Path, Bytes = item.Node.TotalBytes, FileCount = item.Node.TotalFileCount, Depth = item.Depth
            }).ToList();
        }

        public string[] Files()
        {
            var folder = Path.GetFullPath(Folder);
            using (var guard = LocalDataGuard.TryPinDirectory(folder))
            {
                if (guard == null) return new string[0];
                return Directory.GetFiles(folder, "snapshot-*.json")
                    .Where(file => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(path => path, StringComparer.Ordinal).ToArray();
            }
        }

        private const int MaxSnapshotBytes = 32 * 1024 * 1024;

        public string Save(Snapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException("snapshot");
            var folder = Path.GetFullPath(Folder);
            var stem = "snapshot-" + snapshot.CapturedAt.ToUniversalTime().ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var draft = Path.Combine(folder, stem + ".pending");
            var final = Path.Combine(folder, stem + ".json");
            using (LocalDataGuard.PinParents(final, true))
            using (var stream = new FileStream(draft, FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.Modify,
                FileShare.None, 4096, FileOptions.None))
            {
                try
                {
                    new DataContractJsonSerializer(typeof(Snapshot)).WriteObject(stream, snapshot);
                    if (stream.Length > MaxSnapshotBytes) throw new InvalidDataException("快照文件过大，未保存。");
                    stream.Flush(true);
                    CopyObject.PublishReceipt(stream, draft, final);
                }
                catch
                {
                    CopyObject.DiscardStagedReceipt(stream, draft);
                    throw;
                }
            }
            return final;
        }

        public Snapshot Load(string file)
        {
            var full = Path.GetFullPath(file);
            using (LocalDataGuard.PinParents(full, false))
            using (var stream = FileIdentity.OpenLocalDataRead(full))
            {
                if (stream.Length > MaxSnapshotBytes) throw new InvalidDataException("这个快照文件过大。");
                var snapshot = (Snapshot)new DataContractJsonSerializer(typeof(Snapshot)).ReadObject(stream);
                if (snapshot == null || snapshot.Apps == null || snapshot.Volumes == null || snapshot.Disks == null || snapshot.Notes == null)
                    throw new InvalidDataException("快照格式无效。");
                var volumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var apps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var disks = new HashSet<int>();
                if (snapshot.Volumes.Any(v => v == null || String.IsNullOrWhiteSpace(v.Root) || !volumes.Add(VolumeKey(v))) ||
                    snapshot.Apps.Any(a => a == null || String.IsNullOrWhiteSpace(a.Key) || !apps.Add(a.Key)) ||
                    snapshot.Disks.Any(d => d == null || !disks.Add(d.Index) || d.Partitions == null ||
                        d.Partitions.Any(part => part == null)) ||
                    (snapshot.Directories != null && snapshot.Directories.Any(d => d == null)))
                    throw new InvalidDataException("快照存在缺失的记录、无效的分区列表或重复的标识。");
                if (snapshot.MemoryBytes < 0 ||
                    snapshot.Volumes.Any(v => v.Total < 0 || v.Free < 0) ||
                    snapshot.Disks.Any(d => d.Bytes < 0 || d.Partitions.Any(part => part.Bytes < 0 || part.Offset < 0)) ||
                    (snapshot.Directories != null && snapshot.Directories.Any(d => d.Bytes < 0 || d.FileCount < 0 || d.Depth < 0)))
                    throw new InvalidDataException("快照包含非法负数容量或计数。");
                if (snapshot.Volumes.Any(v => v.Free > v.Total))
                    throw new InvalidDataException("快照中的卷剩余空间超过总容量。");
                return snapshot;
            }
        }

        private static string VolumeKey(VolumeInfo volume)
        {
            return DiskLayout.DriveRoot(volume.Root) ?? volume.Root;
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
            CompareSize(diff.GeneralChanges, "物理内存", before.MemoryBytes, after.MemoryBytes);

            var oldVolumes = before.Volumes.ToDictionary(VolumeKey, StringComparer.OrdinalIgnoreCase);
            foreach (var volume in after.Volumes.OrderBy(v => v.Root))
            {
                var key = VolumeKey(volume);
                VolumeInfo previous;
                if (!oldVolumes.TryGetValue(key, out previous)) diff.VolumeChanges.Add("新增卷 · " + key);
                else
                {
                    CompareSize(diff.VolumeChanges, key + " 总容量", previous.Total, volume.Total);
                    CompareSize(diff.VolumeChanges, key + " 剩余空间", previous.Free, volume.Free);
                    oldVolumes.Remove(key);
                }
            }
            foreach (var root in oldVolumes.Keys.OrderBy(root => root)) diff.VolumeChanges.Add("移除卷 · " + root);

            var diskChanges = new List<string>();
            CompareDisks(diskChanges, before, after);
            diff.GeneralChanges.AddRange(diskChanges);

            var oldApps = before.Apps.ToDictionary(app => app.Key, StringComparer.OrdinalIgnoreCase);
            var matchedPairs = new List<Tuple<InstalledApp, InstalledApp, bool>>();
            var unmatchedAfter = new List<InstalledApp>();

            // Phase 1: exact stable Key matching (order-independent)
            foreach (var app in after.Apps)
            {
                InstalledApp previous;
                if (oldApps.TryGetValue(app.Key, out previous))
                {
                    oldApps.Remove(previous.Key);
                    matchedPairs.Add(Tuple.Create(previous, app, true));
                }
                else
                {
                    unmatchedAfter.Add(app);
                }
            }

            // Phase 1.5: unique cross-version 2-part <-> 3-part key matching on unmatched leftovers only
            unmatchedAfter.Sort((a, b) => String.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            var afterPhase15 = new List<InstalledApp>();
            foreach (var app in unmatchedAfter)
            {
                var keyMatches = oldApps.Values
                    .Where(old => KeysCrossVersionMatch(old.Key, app.Key))
                    .Take(2)
                    .ToArray();
                if (keyMatches.Length == 1 &&
                    unmatchedAfter.Count(other => KeysCrossVersionMatch(keyMatches[0].Key, other.Key)) == 1)
                {
                    oldApps.Remove(keyMatches[0].Key);
                    matchedPairs.Add(Tuple.Create(keyMatches[0], app, true));
                }
                else
                {
                    afterPhase15.Add(app);
                }
            }
            unmatchedAfter = afterPhase15;

            // Phase 2: unique Name + Publisher fallback on unmatched leftovers only
            unmatchedAfter.Sort((a, b) =>
            {
                int byName = String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                if (byName != 0) return byName;
                int byPub = String.Compare(a.Publisher, b.Publisher, StringComparison.OrdinalIgnoreCase);
                if (byPub != 0) return byPub;
                return String.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
            });
            var addedApps = new List<InstalledApp>();
            foreach (var app in unmatchedAfter)
            {
                var matches = oldApps.Values
                    .Where(old => String.Equals(old.Name, app.Name, StringComparison.Ordinal) &&
                        String.Equals(old.Publisher, app.Publisher, StringComparison.Ordinal))
                    .Take(2)
                    .ToArray();
                if (matches.Length == 1 &&
                    unmatchedAfter.Count(other => String.Equals(other.Name, app.Name, StringComparison.Ordinal) &&
                        String.Equals(other.Publisher, app.Publisher, StringComparison.Ordinal)) == 1)
                {
                    oldApps.Remove(matches[0].Key);
                    matchedPairs.Add(Tuple.Create(matches[0], app, false));
                }
                else
                {
                    addedApps.Add(app);
                }
            }

            matchedPairs.Sort((a, b) =>
            {
                int byName = String.Compare(a.Item2.Name, b.Item2.Name, StringComparison.OrdinalIgnoreCase);
                if (byName != 0) return byName;
                return String.Compare(a.Item2.Key, b.Item2.Key, StringComparison.OrdinalIgnoreCase);
            });
            foreach (var pair in matchedPairs)
            {
                var previous = pair.Item1;
                var app = pair.Item2;
                if (pair.Item3 && !String.Equals(previous.Name, app.Name, StringComparison.Ordinal))
                    Change(diff.AppChanges, app.Key + " 软件名称", previous.Name, app.Name);
                Change(diff.AppChanges, app.Name + " 版本", previous.Version, app.Version);
                Change(diff.AppChanges, app.Name + " 安装路径", previous.Location, app.Location);
            }

            addedApps.Sort((a, b) =>
            {
                int byName = String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                if (byName != 0) return byName;
                return String.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
            });
            foreach (var app in addedApps) diff.AppChanges.Add("新增软件 · " + app.Name);

            foreach (var app in oldApps.Values
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
                diff.AppChanges.Add("移除软件 · " + app.Name);

            var systemHeaderCount = diff.GeneralChanges.Count - diskChanges.Count;
            for (int i = 0; i < systemHeaderCount; i++) diff.AllChanges.Add(diff.GeneralChanges[i]);
            diff.AllChanges.AddRange(diff.VolumeChanges);
            diff.AllChanges.AddRange(diskChanges);
            diff.AllChanges.AddRange(diff.AppChanges);

            CompareDirectories(diff, before, after);
            return diff;
        }

        private static bool KeysCrossVersionMatch(string keyA, string keyB)
        {
            string hiveA, viewA, idA;
            string hiveB, viewB, idB;
            if (!Win32MigrationPlan.TrySplitAppKey(keyA, out hiveA, out viewA, out idA) ||
                !Win32MigrationPlan.TrySplitAppKey(keyB, out hiveB, out viewB, out idB))
                return false;
            if ((viewA == null) == (viewB == null)) return false;
            return String.Equals(hiveA, hiveB, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(idA, idB, StringComparison.OrdinalIgnoreCase);
        }

        internal static void CompareDirectories(SnapshotDiff diff, Snapshot before, Snapshot after)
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

            foreach (var kv in currentMap)
            {
                var pathKey = kv.Key;
                var current = kv.Value;
                DirectorySummary prior;
                if (!priorMap.TryGetValue(pathKey, out prior))
                {
                    if (current.Bytes > 0)
                    {
                        diff.AddedLargeDirectories.Add(new DirectoryDelta
                        {
                            Path = pathKey,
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
                priorMap.Remove(pathKey);
                if (current.Bytes == prior.Bytes) continue;
                var entry = new DirectoryDelta
                {
                    Path = pathKey,
                    Kind = DirectoryDeltaKind.Matched,
                    BeforeBytes = prior.Bytes,
                    AfterBytes = current.Bytes,
                    BeforeFiles = prior.FileCount,
                    AfterFiles = current.FileCount,
                    Depth = current.Depth
                };
                if (current.Bytes > prior.Bytes) diff.SurgingDirectories.Add(entry);
                else diff.ShrunkDirectories.Add(entry);
            }

            foreach (var kv in priorMap)
            {
                var removed = kv.Value;
                if (removed.Bytes <= 0) continue;
                diff.ExitedLargeDirectories.Add(new DirectoryDelta
                {
                    Path = kv.Key,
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
                int cmp = b.DeltaMagnitude.CompareTo(a.DeltaMagnitude);
                return cmp != 0 ? cmp : String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            diff.AddedLargeDirectories.Sort((a, b) =>
            {
                int cmp = b.AfterBytes.CompareTo(a.AfterBytes);
                return cmp != 0 ? cmp : String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            diff.ShrunkDirectories.Sort((a, b) =>
            {
                int cmp = b.DeltaMagnitude.CompareTo(a.DeltaMagnitude);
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
                var key = NormalizeDirectoryPath(item.Path);
                if (String.IsNullOrEmpty(key)) continue;
                if (!map.ContainsKey(key)) map[key] = item;
            }
            return map;
        }

        internal static string NormalizeDirectoryPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return "";
            var normalized = path.Trim().Replace('/', '\\');
            while (normalized.IndexOf("\\\\", StringComparison.Ordinal) >= 0)
            {
                if (normalized.StartsWith("\\\\", StringComparison.Ordinal))
                {
                    var tail = normalized.Substring(2);
                    while (tail.IndexOf("\\\\", StringComparison.Ordinal) >= 0)
                        tail = tail.Replace("\\\\", "\\");
                    normalized = "\\\\" + tail;
                    break;
                }
                normalized = normalized.Replace("\\\\", "\\");
            }
            var rootCandidate = normalized.TrimEnd('\\');
            if (rootCandidate.Length == 2 && Char.IsLetter(rootCandidate[0]) && rootCandidate[1] == ':')
                return rootCandidate.ToUpperInvariant() + "\\";
            return rootCandidate;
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
                // A drive letter can be reassigned while both physical extents stay put.
                MatchPartitions(removed, added, matches, (first, second) => first.Bytes > 0
                    && first.Offset == second.Offset && first.Bytes == second.Bytes);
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

        private static void CompareSize(List<string> lines, string label, long before, long after)
        {
            if (before == after) return;
            var from = Units.Size(before);
            var to = Units.Size(after);
            if (from == to) lines.Add(label + " · " + from + "（" + Units.SignedSize(after - before) + "）");
            else Change(lines, label, from, to);
        }

        private static void Change(List<string> lines, string label, string before, string after)
        {
            if (before != after) lines.Add(label + " · " + Known(before) + " → " + Known(after));
        }

        public static string Known(string value) { return String.IsNullOrWhiteSpace(value) ? "未知" : value; }
    }
}
