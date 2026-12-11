using System;
using System.IO;
using System.Linq;
using System.Threading;
using DiskDesk;

internal static class ReadOnlyChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Main(string[] args)
    {
        var root = args[0];
        var scanner = new DiskScanner();
        var complete = scanner.Scan(root, null, CancellationToken.None, null);
        Require(complete.Rows.Sum(r => r.Bytes) == 31, "Whole-tree totals must include root files and nested files once.");
        Require(complete.Rows.First().Name == "Temp" && complete.LargeFiles.First().Bytes == 17,
            "Directory and large-file rows must be sorted by size.");
        Require(complete.LinkCount == 1, "A junction must be reported and skipped.");
        var quick = scanner.Scan(root, new[] { Path.Combine(root, "Temp") }, CancellationToken.None, null);
        Require(quick.Rows.Count == 1 && quick.Rows[0].Bytes == 22, "Quick scan must honor the chosen scope.");
        var candidate = scanner.MeasureCandidate(root, Path.Combine(root, "Temp"), DateTime.UtcNow.AddDays(-7), CancellationToken.None);
        Require(candidate.Bytes == 17 && candidate.Count == 1, "Preview must only include stale files.");
        Require(File.Exists(Path.Combine(root, "Temp", "Nested", "old.bin")), "Preview must leave files intact.");
        Require(scanner.MeasureCandidate(root, Path.Combine(root, "Link"), DateTime.UtcNow, CancellationToken.None).Bytes == 0,
            "Preview must not follow a junction passed directly.");
        var canceled = new CancellationToken(true);
        try
        {
            scanner.Scan(root, null, canceled, null);
            throw new Exception("Canceled scan returned results.");
        }
        catch (OperationCanceledException) { }
        var settings = Path.Combine(root, "SnapshotStore");
        var before = new Snapshot { CapturedAt = DateTime.UtcNow.AddMinutes(-1), Windows = "Windows", Apps = { new InstalledApp { Key = "test1", Name = "测试应用", Version = "1" } } };
        var after = new Snapshot { CapturedAt = DateTime.UtcNow, Windows = "Windows", Apps = { new InstalledApp { Key = "test1", Name = "测试应用", Version = "2" } } };
        var store = new SnapshotStore(settings);
        var path = store.Save(before);
        Require(store.Load(path).Apps[0].Name == "测试应用", "Snapshot round trip must preserve Unicode data.");
        Require(SnapshotStore.Compare(before, after).Any(s => s.Contains("1 → 2")), "Comparison must report software version changes.");
        var previousDisk = SnapshotWithPartition(4096);
        var relocatedDisk = SnapshotWithPartition(8192);
        Require(SnapshotStore.Compare(previousDisk, relocatedDisk).Any(line => line.Contains("F:") && line.Contains("起始位置")),
            "Moving a partition without changing its capacity must appear in a comparison.");
        relocatedDisk.DiskLayoutComplete = true;
        relocatedDisk.Disks[0].Partitions.Add(new PartitionInfo { Index = 9, Offset = 65536, Bytes = 16384, Type = "Microsoft 保留分区" });
        Require(SnapshotStore.Compare(previousDisk, relocatedDisk).Any(line => line.Contains("较早快照未记录") && line.Contains("Microsoft 保留分区")),
            "A partition omitted by the older compatibility provider should not be presented as newly created.");
        Console.WriteLine("PASS: full and quick size totals, junction, stale file preview, cancellation, and snapshot round trip/diff.");
    }

    private static Snapshot SnapshotWithPartition(long offset)
    {
        var snapshot = new Snapshot();
        snapshot.Disks.Add(new PhysicalDisk
        {
            Index = 0, Bytes = 1L << 30, Model = "Test disk",
            Partitions = { new PartitionInfo { Index = 1, Offset = offset, Bytes = 8192, Letters = "F:", Type = "基本数据分区" } }
        });
        return snapshot;
    }
}
