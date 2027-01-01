using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using DiskDesk;

internal static partial class ReadOnlyChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static int Main(string[] args)
    {
        try
        {
            Run(args[0]);
            if (args.Length == 2 && args[1] == "--large-tree") LargeTreeChecks(Path.GetDirectoryName(args[0]));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            return 1;
        }
    }

    private static void Run(string root)
    {
        var scanner = new DiskScanner();
        var complete = scanner.Scan(root, null, CancellationToken.None, null);
        Require(complete.Rows.Sum(r => r.Bytes) == 31, "Whole-tree totals must include root files and nested files once.");
        Require(complete.Rows.First().Name == "Temp" && complete.LargeFiles.First().Bytes == 17,
            "Directory and large-file rows must be sorted by size.");
        Require(complete.LinkCount == 1, "A junction must be reported and skipped.");
        var quick = scanner.Scan(root, new[] { Path.Combine(root, "Temp") }, CancellationToken.None, null);
        Require(quick.Rows.Count == 1 && quick.Rows[0].Bytes == 22, "Quick scan must honor the chosen scope.");
        var overlap = scanner.Scan(root, new[] { Path.Combine(root, "Temp", "Nested"), Path.Combine(root, "Temp") },
            CancellationToken.None, null);
        Require(overlap.FileCount == quick.FileCount && overlap.Tree.TotalBytes == 22 && overlap.Rows.Count == 1,
            "Nested quick roots counted twice.");
        Console.WriteLine("PASS: overlapping quick scan roots.");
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
        var invalid = Path.Combine(root, "invalid-snapshot.json");
        foreach (var sample in new[] {
            new Snapshot { Volumes = { null } }, new Snapshot { Apps = { null } },
            new Snapshot { Disks = { null } }, new Snapshot { Disks = { new PhysicalDisk { Partitions = null } } },
            new Snapshot { Disks = { new PhysicalDisk { Partitions = { null } } } },
            new Snapshot { Volumes = { new VolumeInfo { Root = "D:" }, new VolumeInfo { Root = "d:" } } },
            new Snapshot { Volumes = { new VolumeInfo { Root = @"D:\" }, new VolumeInfo { Root = "d:/" } } },
            new Snapshot { Volumes = { new VolumeInfo { Root = @"D:\", Total = 100, Free = 101 } } },
            new Snapshot { Apps = { new InstalledApp { Key = "abc" }, new InstalledApp { Key = "ABC" } } },
            new Snapshot { Disks = { new PhysicalDisk(), new PhysicalDisk() } } })
        {
            sample.CapturedAt = DateTime.UtcNow;
            using (var output = File.Create(invalid))
                new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(Snapshot)).WriteObject(output, sample);
            try { store.Load(invalid); throw new Exception("Broken snapshot reached UI."); }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS: invalid snapshot rows, partitions and duplicate comparison keys.");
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
        SnapshotSizeChecks();
        PartitionLetterChecks();
        SpaceDiagnosticsChecks(Path.GetDirectoryName(root));
        VhdxChecks(Path.GetDirectoryName(root));
        PackageChecks(Path.GetDirectoryName(root));
        ExplorerArgumentChecks();
        DirectoryTreeChecks(Path.GetDirectoryName(root));
        SpaceMapChecks(Path.GetDirectoryName(root));
        DirectoryQueryChecks();
        RunHardening(Path.GetDirectoryName(root));
        SnapshotDirectoryDiffChecks(Path.GetDirectoryName(root));
        HistoryChecks(Path.GetDirectoryName(root));
        DiagnosticReportExporterChecks(Path.GetDirectoryName(root));
        LargeFileClassifierChecks();
        DiskHealthMonitorChecks();
        AppDataPathsChecks(Path.GetDirectoryName(root));
        P1ReadOnlyChecks();
        P2ReadOnlyChecks(Path.GetDirectoryName(root));
        Console.WriteLine("PASS: full and quick size totals, junction, stale file preview, cancellation, and snapshot round trip/diff.");
    }

    private static void SnapshotSizeChecks()
    {
        const long gib = 1L << 30;
        var before = new Snapshot
        {
            MemoryBytes = 16 * gib,
            Volumes = { new VolumeInfo { Root = @"C:\", Total = 512 * gib, Free = 100 * gib } }
        };
        var after = new Snapshot
        {
            MemoryBytes = 16 * gib + 1,
            Volumes = { new VolumeInfo { Root = @"C:\", Total = 512 * gib + 4096, Free = 100 * gib - (1 << 20) } }
        };
        var diff = SnapshotStore.CompareDetailed(before, after);
        Require(diff.VolumeChanges.Any(s => s.Contains("剩余空间") && s.Contains(Units.SignedSize(-(1 << 20)))) &&
            diff.VolumeChanges.Any(s => s.Contains("总容量") && s.Contains(Units.SignedSize(4096))),
            "Volume changes smaller than display precision must show their direction and size.");
        Require(diff.GeneralChanges.Single().Contains(Units.SignedSize(1)) && diff.AllChanges.Count == 3,
            "A memory change must not disappear when rounded sizes match.");
        var report = new DiagnosticReportData { SnapshotBefore = before, SnapshotAfter = after };
        var options = new DiagnosticExportOptions();
        foreach (var text in new[] { DiagnosticReportExporter.ToMarkdown(report, options), DiagnosticReportExporter.ToHtml(report, options) })
            Require(text.Contains(Units.SignedSize(-(1 << 20))) && text.Contains(Units.SignedSize(4096)) &&
                text.Contains(Units.SignedSize(1)), "Exported snapshot changes must retain signed sizes.");
        Require(SnapshotStore.Compare(before, before).Count == 0, "Equal raw sizes must stay silent.");
        after.Volumes[0].Free = 90 * gib;
        Require(SnapshotStore.Compare(before, after).Any(s => s.Contains(Units.Size(100 * gib) + " → " + Units.Size(90 * gib))),
            "Distinct rounded sizes should retain the before/after display.");
        Console.WriteLine("PASS: small volume and memory changes survive rounding.");
    }

    private static void PartitionLetterChecks()
    {
        var before = SnapshotWithPartition(4096);
        var after = SnapshotWithPartition(4096);
        before.Disks[0].Partitions.Add(new PartitionInfo { Index = 2, Offset = 16384, Bytes = 4096, Letters = "G:" });
        after.Disks[0].Partitions[0].Letters = "G:";
        after.Disks[0].Partitions.Insert(0, new PartitionInfo { Index = 2, Offset = 16384, Bytes = 4096, Letters = "F:" });
        var changes = SnapshotStore.Compare(before, after);
        Require(changes.Count == 2 && changes.Any(s => s.Contains("盘符 · F: → G:")) &&
            changes.Any(s => s.Contains("盘符 · G: → F:")),
            "A letter swap on unchanged partitions must not look like moves or resizes.");
        Console.WriteLine("PASS: partition letter swaps preserve physical layout.");
    }

    private static void DirectoryQueryChecks()
    {
        var root = new DirectoryNode { Path = @"D:\model" };
        const int count = 100003;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            string name = "item-" + i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var item = new DirectoryNode { Name = name, Path = root.Path + "\\" + name, Parent = root,
                TotalBytes = i * 19L % count, TotalFileCount = count - i };
            root.AddChild(item);
            root.TotalBytes += item.TotalBytes;
        }
        root.SortChildren();
        var token = CancellationToken.None;
        Require(Object.ReferenceEquals(DirectoryQuery.Run(root, "", 0, DirectoryOrder.Largest, true, token), root.Children),
            "Default order should not clone the child list.");
        var byName = DirectoryQuery.Run(root, null, 0, DirectoryOrder.Name, false, token);
        Require(byName[0].Name == "item-000000" && byName.Last().Name == "item-100002" &&
            root.Children[0].TotalBytes == count - 1, "100k sort or source mutated.");
        var filtered = DirectoryQuery.Run(root, "ITEM-100", 0, DirectoryOrder.Files, false, token);
        Require(filtered.Count == 3 && filtered[0].TotalFileCount == 3, "File count order or case insensitive search.");
        var small = DirectoryQuery.Run(root, "", 99999, DirectoryOrder.Smallest, false, token);
        Require(small.Count == 4 && small.First().TotalBytes == 99999, "Size filtering or ascending order.");
        var parent = root.Children[0];
        var nested = new DirectoryNode { Name = "x", Path = parent.Path + @"\x", Parent = parent, TotalBytes = 1 };
        parent.AddChild(nested);
        Require(DirectoryQuery.Run(root, parent.Name + "/X", 0, DirectoryOrder.Largest, true, token).Single() == nested &&
            DirectoryQuery.Run(root, "x", 0, DirectoryOrder.Largest, false, token).Count == 0, "Recursive path search escaped depth.");
        var map = SpaceMap.Layout(root, 1200, 800);
        Require(map.Count <= 241 && map.Sum(t => t.Bytes) == root.TotalBytes, "Large tree map allocation or area.");
        try { DirectoryQuery.Run(root, "item", 0, DirectoryOrder.Files, true, new CancellationToken(true)); throw new Exception("Query ignored cancellation."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS: PERF 100003 model nodes, sorted views, bounded map, depth, filtering, cancel ({0} ms).", watch.ElapsedMilliseconds);
    }

    private static void LargeTreeChecks(string testRoot)
    {
        string folder = Directory.CreateDirectory(Path.Combine(testRoot, "scale")).FullName;
        const int count = 100100;
        for (int dir = 0; dir < 100; dir++)
        {
            string sub = Directory.CreateDirectory(Path.Combine(folder, "group-" + dir)).FullName;
            for (int i = 0; i < 1001; i++)
                File.WriteAllBytes(Path.Combine(sub, i + (i % 2 == 0 ? ".log" : ".mkv")), new byte[i % 101 + 1]);
        }
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var result = new DiskScanner().Scan(folder, null, CancellationToken.None, null);
        timer.Stop();
        Require(result.FileCount == count && result.ErrorCount == 0 && result.Tree.TotalFileCount == count &&
            result.Tree.Children.Count == 100 && result.Tree.TotalBytes == 100L * Enumerable.Range(0, 1001).Sum(i => i % 101 + 1) &&
            result.LargeFiles.Count == 100 && result.LargeFiles.All(r => r.Bytes == 101 && File.Exists(r.Path)),
            "Large tree full scan totals or bounded Top 100 are wrong.");
        Console.WriteLine("PASS: PERF 100100 actual isolated files scanned ({0} ms), Top 100 paths verified.", timer.ElapsedMilliseconds);
    }

    private static void SpaceMapChecks(string baseDir)
    {
        var dir = Directory.CreateDirectory(Path.Combine(baseDir, "map")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(dir, "nested")).FullName;
        File.WriteAllBytes(Path.Combine(dir, "movie.mp4"), new byte[70]);
        File.WriteAllBytes(Path.Combine(folder, "copy.iso"), new byte[55]);
        File.WriteAllBytes(Path.Combine(folder, "more.ZIP"), new byte[50]);
        File.WriteAllBytes(Path.Combine(folder, "file.log"), new byte[5]);
        var root = new DiskScanner().Scan(dir, null, CancellationToken.None, null).Tree;
        var map = SpaceMap.Layout(root, 800, 600);
        Require(map.Count == 2 && map[0].Directory == root.Children[0] && map[0].Bytes == 110 &&
            map[1].Bytes == 70 && map[1].Directory == null && map[1].Category == LargeFileClassifier.VideoAndMedia &&
            root.DominantCategory == LargeFileClassifier.ArchivesAndImages && map[0].Category == root.DominantCategory &&
            SpaceMap.Layout(root.Children[0], 500, 500).Count == 2, "Treemap must aggregate recursive types and conserve direct files.");
        Require(FileIdentity.IsPlainDirectory(dir) && !FileIdentity.IsPlainDirectory(Path.Combine(baseDir, "tree", "Link")),
            "Explorer target must be a plain directory.");
        Console.WriteLine("PASS: TREEMAP recursive dominant categories, direct files and safe target.");

        var random = new Random(1729);
        for (int trial = 0; trial < 50; trial++)
        {
            var parent = new DirectoryNode();
            for (int i = 0; i <= trial * 3; i++)
            {
                long bytes = random.Next(1, 1000000);
                parent.AddChild(new DirectoryNode { Name = i.ToString(), TotalBytes = bytes });
                parent.TotalBytes += bytes;
            }
            parent.SortChildren();
            double w = random.Next(120, 1600), h = random.Next(80, 900);
            var tiles = SpaceMap.Layout(parent, w, h);
            Require(Math.Abs(tiles.Sum(t => t.Area) - w * h) < 0.001, "Treemap area lost.");
            for (int i = 0; i < tiles.Count; i++)
            {
                var a = tiles[i];
                Require(a.Width > 0 && a.Height > 0 && a.X >= 0 && a.Y >= 0 && a.X + a.Width <= w + 0.001 &&
                    a.Y + a.Height <= h + 0.001 && Math.Abs(a.Area - a.Share * w * h) < 0.001, "Tile bounds or area.");
                for (int j = 0; j < i; j++)
                {
                    var b = tiles[j];
                    Require(a.X + a.Width <= b.X + 0.001 || b.X + b.Width <= a.X + 0.001 ||
                        a.Y + a.Height <= b.Y + 0.001 || b.Y + b.Height <= a.Y + 0.001, "Treemap overlap.");
                }
            }
        }
        Console.WriteLine("PASS: TREEMAP 50 deterministic area, overlap and aspect-ratio layouts.");
        var equal = new DirectoryNode { TotalBytes = 4 };
        for (int i = 0; i < 4; i++) equal.AddChild(new DirectoryNode { TotalBytes = 1 });
        Require(SpaceMap.Layout(equal, 200, 200).All(t => t.Width == 100 && t.Height == 100), "Four equal squares.");
        equal.AddChild(new DirectoryNode { TotalBytes = 1000000 });
        equal.TotalBytes += 1000000;
        equal.SortChildren();
        var reduced = SpaceMap.Layout(equal, 400, 320);
        Require(reduced.Count == 2 && reduced[1].Directory == null && reduced[1].Bytes == 4 &&
            SpaceMap.Layout(equal, Double.NaN, 100).Count == 0 && SpaceMap.Layout(equal, 0, 100).Count == 0 &&
            SpaceMap.Layout(new DirectoryNode(), 10, 10).Count == 0, "Tiny items, invalid dimensions or empty input.");
        Console.WriteLine("PASS: TREEMAP squares, tiny item grouping and empty layouts.");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint code,
        IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);

    private static void HistoryChecks(string testRoot)
    {
        var store = new SnapshotStore(Path.Combine(testRoot, "history"));
        DateTime start = new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 4; i++)
        {
            var snap = new Snapshot
            {
                CapturedAt = start.AddDays(i), DirectoryRoot = @"C:\", DirectoryScanMode = i == 1 ? "quick" : "full",
                Directories = new System.Collections.Generic.List<DirectorySummary>(),
                Volumes = { new VolumeInfo { Root = i == 3 ? @"C:\" : "c:", Total = 1200, Free = 700 - 100 * i } }
            };
            for (int j = 1; j <= 7; j++)
            {
                snap.Directories.Add(new DirectorySummary { Path = @"C:\Users\trendUser\Large&" + j, Bytes = 100 + i * j });
                snap.Directories.Add(new DirectorySummary { Path = @"C:\Small" + j, Bytes = 100 - i * j });
            }
            snap.Directories.Add(new DirectorySummary { Path = @"C:\OneSide" + i, Bytes = Int64.MaxValue });
            string file = store.Save(snap);
            File.Move(file, Path.Combine(store.Folder, "snapshot-" + (9 - i) + ".json"));
        }
        File.WriteAllText(Path.Combine(store.Folder, "snapshot-z.json"), "{bad");
        File.Copy(Path.Combine(store.Folder, "snapshot-8.json"), Path.Combine(store.Folder, "snapshot-tie.json"));
        store.Save(new Snapshot { CapturedAt = start.AddDays(5), Volumes = { new VolumeInfo { Root = "C:", Total = 1, Free = 5 } } });
        var result = SnapshotHistory.Read(store, @"C:\", CancellationToken.None);
        Require(result.Samples.Count == 4 && result.Samples[0].Used == 500 && result.Samples[3].Used == 800 &&
            result.Skipped == 3 && result.Previous.CapturedAt == start.AddDays(2) && result.Latest.CapturedAt == start.AddDays(3),
            "History must sort by capture time, skip invalid records and de-duplicate times.");
        var changes = SnapshotStore.CompareDetailed(result.Previous, result.Latest).VolumeChanges;
        Require(changes.Count == 1 && changes[0].Contains("剩余空间") && changes[0].Contains("500 B → 400 B"),
            "History and snapshot comparison must recognize the same drive across root spellings.");
        Require(result.Scope.Contains("3 期") && result.Growth.Count == 5 && result.Released.Count == 5 &&
            result.Growth[0].DeltaBytes == 21 && result.Released[0].DeltaBytes == -21 &&
            result.Growth.Last().DeltaBytes == 9 && !result.Growth.Any(d => d.Path.Contains("OneSide")), "History rank or scope mismatch.");
        Console.WriteLine("PASS: TREND capture time order, damaged files, mixed modes, duplicates, Top 5 and missing paths.");
        var opts = new DiagnosticExportOptions { RedactUserPaths = true, UserNameOverride = "trendUser" };
        var data = new DiagnosticReportData { History = result, SnapshotBefore = result.Previous, SnapshotAfter = result.Latest,
            SnapshotLoadWarning = result.Warning };
        var md = DiagnosticReportExporter.ToMarkdown(data, opts);
        var html = DiagnosticReportExporter.ToHtml(data, opts);
        foreach (string report in new[] { md, html })
            Require(report.Contains(SnapshotHistory.GrowthTitle) && report.Contains(SnapshotHistory.ReleasedTitle) &&
                report.Contains(result.Warning) && report.Contains("800 B") && !report.Contains("trendUser"), "Missing trend data or private path leaked.");
        Require(html.Contains("Large&amp;7") && html.Contains("<polyline") && !html.Contains("Large&7"), "History HTML escaping or vector chart.");
        var another = SnapshotHistory.Read(store, "D:", CancellationToken.None);
        Require(another.Samples.Count == 0 && another.Growth.Count == 0, "Different drive mixed into history.");
        try { SnapshotHistory.Read(store, "C:", new CancellationToken(true)); throw new Exception("No history cancellation."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS: TREND report redaction, escaping, vector export, wrong drive and cancellation.");
        for (int i = 10; i < 41; i++)
            store.Save(new Snapshot { CapturedAt = start.AddDays(i), Volumes = { new VolumeInfo { Root = "C:", Total = 100, Free = 1 } } });
        result = SnapshotHistory.Read(store, "C:", CancellationToken.None);
        Require(result.Samples.Count == SnapshotHistory.Limit && result.Samples.First().At == start.AddDays(11) &&
            result.Released.Count == 0, "Trend window or legacy snapshots.");
        Console.WriteLine("PASS: TREND bounded 30-snapshot window, legacy records with no directory summary.");
    }

    private static void PackageChecks(string testRoot)
    {
        var dir = Directory.CreateDirectory(Path.Combine(testRoot, "packages")).FullName;
        var home = Path.Combine(dir, "profile");
        var local = Path.Combine(home, "Local");
        var paths = new SpaceDiagnosticPaths { UserProfile = home, LocalAppData = local };
        foreach (var suffix in new[] { @"Local\pip\Cache", @"Local\uv\cache", @"Local\npm-cache", @"Local\pnpm\store",
            @"Local\Yarn\Cache", @".nuget\packages", @".cargo\registry", @".m2\repository", @".gradle\caches",
            @".yarn\berry\cache", @".cargo\bin", @".m2\settings", @"work\.yarn\cache", @"work\node_modules", "secret" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(home, suffix)).FullName;
            File.WriteAllBytes(Path.Combine(folder, "data.bin"), new byte[71]);
        }
        var report = SpaceDiagnostics.Inspect(dir, paths, CancellationToken.None);
        var items = report.Items.Where(i => i.Cache != null).ToList();
        Require(items.Count == 10 && items.Select(i => i.Cache.Manager).Distinct().Count() == 9 &&
            items.All(i => i.Bytes == 71 && i.FileCount == 1 && !i.ReviewSelected && i.Review == null) &&
            report.TotalBytes == 710 && items.Count(i => i.Cache.Manager == "yarn") == 2, "Package path allowlist or defaults.");
        Require(items.Single(i => i.Cache.Manager == "nuget").SuggestedCommand.Contains("global-packages") &&
            items.Single(i => i.Cache.Manager == "maven").SuggestedCommand.Contains("purge-local-repository") &&
            items.Where(i => i.Cache.Manager == "cargo" || i.Cache.Manager == "gradle").All(i => i.Cache.Command == null),
            "Only tool-appropriate commands may be suggested.");
        paths.PipCache = paths.NpmCache = paths.YarnCache = Path.Combine(home, "secret");
        paths.GradleHome = paths.CargoHome = home;
        var overridden = SpaceDiagnostics.Inspect(dir, paths, CancellationToken.None);
        Require(overridden.Items.Count == 10 && !overridden.Items.Any(i => i.Path.Contains("secret")) &&
            overridden.Items.Where(i => i.Cache.Manager == "pip" || i.Cache.Manager == "yarn" || i.Cache.Manager == "npm")
                .All(i => i.Cache.Command == null), "Arbitrary environment roots must not expand the allowlist.");
        Console.WriteLine("PASS: DEV-CACHE nine managers, two Yarn layouts, narrow commands, default off, override rejection.");
        var pip = items.Single(i => i.Cache.Manager == "pip");
        var result = SpaceDiagnostics.PreviewPackage(pip, new DirectoryProtection(), CancellationToken.None);
        Require(result.Consistent && result.Files == 1 && result.Bytes == 71 && File.Exists(Path.Combine(pip.Path, "data.bin")),
            "Preview changed data or missed a verified file.");
        Require(!SpaceDiagnostics.PreviewPackage(pip, new DirectoryProtection(new[] { pip.Path }), CancellationToken.None).Consistent,
            "Protected directory appeared in preview.");
        try { SpaceDiagnostics.PreviewPackage(pip, new DirectoryProtection(), new CancellationToken(true)); throw new Exception("Missing preview cancellation."); }
        catch (OperationCanceledException) { }
        var link = Path.Combine(pip.Path, "external");
        MigrationJunction.Create(link, Path.Combine(home, "secret"));
        try
        {
            var guarded = SpaceDiagnostics.PreviewPackage(pip, new DirectoryProtection(), CancellationToken.None);
            Require(!guarded.Consistent && guarded.Bytes == 71 && guarded.Skipped == 1, "Linked cache must block command.");
        }
        finally { Directory.Delete(link); }
        File.WriteAllBytes(Path.Combine(pip.Path, "new.bin"), new byte[17]);
        Require(!SpaceDiagnostics.PreviewPackage(pip, new DirectoryProtection(), CancellationToken.None).Consistent,
            "Changed cache must require fresh review.");
        pip.Path = Path.Combine(home, "secret");
        try { SpaceDiagnostics.PreviewPackage(pip, new DirectoryProtection(), CancellationToken.None); throw new Exception("Forged root accepted."); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS: DEV-CACHE handle preview, protected, stale, linked, canceled and forged paths.");
    }

    private static void VhdxChecks(string testRoot)
    {
        var dir = Path.Combine(testRoot, "vd-fixture");
        var folder = Path.Combine(dir, "wsl", "distro");
        var disk = Path.Combine(folder, "Dev's disk.VHDX");
        const long length = (5L << 30) + 1024;
        using (var stream = File.Create(disk))
        {
            uint returned;
            Require(DeviceIoControl(stream.SafeFileHandle, 0x900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero),
                "Expected NTFS sparse support in isolated fixture.");
            stream.SetLength(length);
            var block = Enumerable.Repeat((byte)42, 65536).ToArray();
            stream.Write(block, 0, block.Length);
            stream.Flush(true);
        }
        var offline = Path.Combine(folder, "placeholder.vhdx");
        File.WriteAllBytes(offline, new byte[8192]);
        File.SetAttributes(offline, FileAttributes.Offline);
        File.WriteAllBytes(Path.Combine(dir, "not-discovered.vhdx"), new byte[8192]);
        var paths = new SpaceDiagnosticPaths { LocalAppData = dir };
        var report = SpaceDiagnostics.Inspect(dir, paths, CancellationToken.None);
        var item = report.Items.Single(x => x.Category == SpaceHogCategory.VirtualDisk);
        Require(item.Path == disk && item.Bytes == length && item.AllocatedBytes > 0 && item.AllocatedBytes < 1024 * 1024 &&
            report.SkippedErrors > 0 && report.SkippedLinks > 0 && item.DiskStillMatches(), "Sparse allocation, ADS or offline handling: " + item.Bytes + "/" + item.AllocatedBytes + " errors=" + report.SkippedErrors + " links=" + report.SkippedLinks + " stale=" + !item.DiskStillMatches());
        Console.WriteLine("PASS: VHDX >4 GiB sparse allocation vs length, offline, ADS and scope.");
        Require(item.SuggestedCommand == "Optimize-VHD -Path '" + disk.Replace("'", "''") + "' -Mode Prezeroed -Confirm" &&
            !item.SuggestedCommand.Contains("shutdown") && !item.SuggestedCommand.Contains("docker") &&
            item.Advice.Contains("备份"), "Unescaped or unsafe command.");
        foreach (string unsafePath in new[] { @"C:\x[0].vhdx", "C:\\x\n.vhdx", @"C:\x’;.vhdx", @"\\bad\vm.vhdx",
            @"C:\..\vm.vhdx", @"C:\vm.vhdx:other.vhdx", @"C:\vm.iso", @"C:\vm.\a.vhdx" })
            Require(SpaceDiagnostics.CompactCommand(unsafePath) == null, "Unsafe command path.");
        File.WriteAllBytes(disk, new byte[42]);
        Require(!item.DiskStillMatches(), "Changed disk must invalidate command.");
        Console.WriteLine("PASS: VHDX PowerShell quoting, no shutdown, stale disk rejection.");
    }

    private static void SpaceDiagnosticsChecks(string testRoot)
    {
        var diagRoot = Path.Combine(testRoot, "diag-volume");
        var outside = Path.Combine(testRoot, "diag-outside");
        var userProfile = Path.Combine(diagRoot, "Users", "Dev");
        var localAppData = Path.Combine(userProfile, "AppData", "Local");
        var appData = Path.Combine(userProfile, "AppData", "Roaming");
        var commonAppData = Path.Combine(diagRoot, "ProgramData");
        var documents = Path.Combine(userProfile, "Documents");

        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(diagRoot);
        var outsideHuge = Path.Combine(outside, "huge.bin");
        var outsideVhdx = Path.Combine(outside, "outside.vhdx");
        File.WriteAllBytes(outsideHuge, new byte[4096]);
        File.WriteAllBytes(outsideVhdx, new byte[2048]);

        var hiber = Path.Combine(diagRoot, "hiberfil.sys");
        var page = Path.Combine(diagRoot, "pagefile.sys");
        File.WriteAllBytes(hiber, new byte[64]);
        File.WriteAllBytes(page, new byte[96]);

        var dockerDiskDir = Path.Combine(localAppData, "Docker", "wsl", "disk");
        var wslPkgDir = Path.Combine(localAppData, "Packages", "CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc", "LocalState");
        var npmDir = Path.Combine(localAppData, "npm-cache");
        var pnpmDir = Path.Combine(localAppData, "pnpm", "store");
        var pipDir = Path.Combine(localAppData, "pip", "Cache");
        var uvDir = Path.Combine(localAppData, "uv", "cache");
        var nugetDir = Path.Combine(userProfile, ".nuget", "packages");
        var cargoDir = Path.Combine(userProfile, ".cargo", "registry");
        var wechatDir = Path.Combine(documents, "WeChat Files", "wxid_demo");
        var qqDir = Path.Combine(documents, "Tencent Files", "10001");
        var downloads = Path.Combine(userProfile, "Downloads");
        var pictures = Path.Combine(userProfile, "Pictures");

        foreach (var dir in new[] { dockerDiskDir, wslPkgDir, npmDir, pnpmDir, pipDir, uvDir, nugetDir, cargoDir, wechatDir, qqDir, downloads, pictures, appData, commonAppData })
            Directory.CreateDirectory(dir);

        var dockerVhdx = Path.Combine(dockerDiskDir, "docker_data.vhdx");
        var ubuntuVhdx = Path.Combine(wslPkgDir, "ext4.vhdx");
        File.WriteAllBytes(dockerVhdx, new byte[200]);
        File.WriteAllBytes(ubuntuVhdx, new byte[120]);
        File.WriteAllBytes(Path.Combine(npmDir, "pkg.tgz"), new byte[150]);
        File.WriteAllBytes(Path.Combine(pnpmDir, "v3.bin"), new byte[70]);
        File.WriteAllBytes(Path.Combine(pipDir, "wheel.whl"), new byte[80]);
        var offlinePlaceholder = Path.Combine(pipDir, "cloud-only.whl");
        File.WriteAllBytes(offlinePlaceholder, new byte[500]);
        File.SetAttributes(offlinePlaceholder, File.GetAttributes(offlinePlaceholder) | FileAttributes.Offline);
        File.WriteAllBytes(Path.Combine(uvDir, "uv.bin"), new byte[45]);
        File.WriteAllBytes(Path.Combine(nugetDir, "pkg.nupkg"), new byte[110]);
        File.WriteAllBytes(Path.Combine(cargoDir, "crate.crate"), new byte[55]);
        File.WriteAllBytes(Path.Combine(wechatDir, "msg.db"), new byte[300]);
        File.WriteAllBytes(Path.Combine(qqDir, "chat.db"), new byte[180]);
        File.WriteAllBytes(Path.Combine(downloads, "installer.iso"), new byte[410]);
        var downloadsCloud = Path.Combine(downloads, "cloud-archive.zip");
        File.WriteAllBytes(downloadsCloud, new byte[900]);
        File.SetAttributes(downloadsCloud, File.GetAttributes(downloadsCloud) | FileAttributes.Offline);
        File.WriteAllBytes(Path.Combine(pictures, "photo.png"), new byte[125]);

        var npmJunction = Path.Combine(npmDir, "linked-outside");
        var dockerJunction = Path.Combine(localAppData, "Docker", "wsl", "linked-vm");
        var wxWorkJunction = Path.Combine(documents, "WXWork");
        var downloadsJunction = Path.Combine(downloads, "linked-drop");
        var videosJunction = Path.Combine(userProfile, "Videos");
        MigrationJunction.Create(npmJunction, outside);
        MigrationJunction.Create(dockerJunction, outside);
        MigrationJunction.Create(wxWorkJunction, outside);
        MigrationJunction.Create(downloadsJunction, outside);
        MigrationJunction.Create(videosJunction, outside);
        try
        {
            var paths = new SpaceDiagnosticPaths
            {
                SystemDriveRoot = diagRoot,
                UserProfile = userProfile,
                LocalAppData = localAppData,
                AppData = appData,
                CommonAppData = commonAppData,
                Downloads = downloads,
                Documents = documents,
                Pictures = pictures,
                Videos = videosJunction,
                NpmCache = npmDir
            };
            var report = SpaceDiagnostics.Inspect(diagRoot, paths, CancellationToken.None);
            Require(report.Items.Count == 12, "Expected 12 matched space hogs (absent Gradle and linked WXWork must be skipped), got " + report.Items.Count);
            for (int i = 1; i < report.Items.Count; i++)
                Require(report.Items[i - 1].Bytes >= report.Items[i].Bytes, "Space diagnostic items must be sorted descending by size.");

            var hiberItem = report.Items.Single(item => item.Path.Equals(hiber, StringComparison.OrdinalIgnoreCase));
            Require(hiberItem.Bytes == 64 && hiberItem.CategoryLabel == "系统文件" && hiberItem.SuggestedCommand == "powercfg /h off",
                "Hibernation file diagnostic must report exact size and powercfg advice.");
            var pageItem = report.Items.Single(item => item.Path.Equals(page, StringComparison.OrdinalIgnoreCase));
            Require(pageItem.Bytes == 96 && pageItem.CategoryLabel == "系统文件" && pageItem.SuggestedCommand == null,
                "Pagefile diagnostic must report exact size without destructive CLI command.");

            Require(report.Items.Any(item => item.Path.Equals(dockerVhdx, StringComparison.OrdinalIgnoreCase) && item.Bytes == 200 &&
                item.Advice.Contains("wsl --shutdown") && item.SuggestedCommand == SpaceDiagnostics.CompactCommand(dockerVhdx) &&
                item.AllocatedBytes.HasValue && item.DiskStillMatches()),
                "Docker VHDX must be detected with wsl --shutdown guidance.");
            Require(report.Items.Any(item => item.Path.Equals(ubuntuVhdx, StringComparison.OrdinalIgnoreCase) && item.Bytes == 120),
                "WSL2 Packages LocalState VHDX must be detected.");
            Require(!report.Items.Any(item => item.Path.IndexOf("outside.vhdx", StringComparison.OrdinalIgnoreCase) >= 0),
                "VHDX discovery must never follow directory junctions.");

            var npmItems = report.Items.Where(item => item.Path.Equals(npmDir, StringComparison.OrdinalIgnoreCase)).ToArray();
            Require(npmItems.Length == 1 && npmItems[0].Bytes == 150 && npmItems[0].SkippedLinks >= 1,
                "npm cache must be deduplicated, exclude junction targets, and count skipped links.");
            var pipItem = report.Items.Single(item => item.Path.Equals(pipDir, StringComparison.OrdinalIgnoreCase));
            Require(pipItem.Bytes == 80 && pipItem.SkippedLinks >= 1 && pipItem.EnvToolId == "pip",
                "pip cache must skip offline cloud placeholder files and expose env tool ID.");
            Require(!report.Items.Any(item => item.Name.Contains("Gradle")), "Missing cache folders must be skipped.");
            var gradle = Directory.CreateDirectory(Path.Combine(userProfile, ".gradle", "caches")).FullName;
            File.WriteAllText(Path.Combine(gradle, "fixture.bin"), "test");
            var gradleItem = SpaceDiagnostics.Inspect(diagRoot, paths, CancellationToken.None).Items.Single(item => item.Path == gradle);
            Require(gradleItem.SuggestedCommand == null && gradleItem.Advice.Contains("gradle --stop") &&
                gradleItem.Advice.Contains("GRADLE_USER_HOME"), "Stopping Gradle must only appear as a prerequisite.");
            File.Delete(Path.Combine(gradle, "fixture.bin"));

            var wechatItem = report.Items.Single(item => item.Path.Equals(Path.Combine(documents, "WeChat Files"), StringComparison.OrdinalIgnoreCase));
            Require(wechatItem.Bytes == 300 && wechatItem.CategoryLabel == "聊天数据" && wechatItem.Advice.Contains("设置") && wechatItem.SuggestedCommand == null,
                "WeChat diagnostic must report size and in-app migration guidance.");
            Require(!report.Items.Any(item => item.Path.Equals(wxWorkJunction, StringComparison.OrdinalIgnoreCase)),
                "A root directory that is itself a junction must be skipped.");
            Require(report.SkippedLinks >= 6, "All encountered junctions and offline placeholders must be counted.");

            // Known user folder diagnostics checks.
            Require(report.UserFolders.Count == 4, "All 4 known user folders should be reported on system drive fixture.");
            var dlFolder = report.UserFolders.Single(f => f.Id == "downloads");
            Require(dlFolder.OnSystemDrive && !dlFolder.SkippedAsLink && dlFolder.Bytes == 410 && dlFolder.SkippedLinks >= 2 &&
                dlFolder.Advice.Contains("位置"),
                "Downloads known folder must sum non-cloud local files, skip junction/offline items, and provide native relocation guidance.");
            var docFolder = report.UserFolders.Single(f => f.Id == "documents");
            Require(docFolder.OnSystemDrive && !docFolder.SkippedAsLink && docFolder.Bytes == 480,
                "Documents known folder must count local subdirectories while skipping WXWork junction.");
            var picFolder = report.UserFolders.Single(f => f.Id == "pictures");
            Require(picFolder.OnSystemDrive && picFolder.Bytes == 125,
                "Pictures known folder must report exact file bytes.");
            var vidFolder = report.UserFolders.Single(f => f.Id == "videos");
            Require(vidFolder.OnSystemDrive && vidFolder.SkippedAsLink && vidFolder.Bytes == 0,
                "Junctioned Videos known folder must be flagged SkippedAsLink with 0 bytes.");

            paths.Pictures = @"Z:\RedirectedPictures";
            var movedReport = SpaceDiagnostics.Inspect(diagRoot, paths, CancellationToken.None);
            var movedPic = movedReport.UserFolders.Single(f => f.Id == "pictures");
            Require(!movedPic.OnSystemDrive && movedPic.Bytes == 0,
                "Known user folder already off system drive must not scan target drive or mark OnSystemDrive.");
            paths.Pictures = pictures;

            var nestedCache = Directory.CreateDirectory(Path.Combine(npmDir, "nested")).FullName;
            File.WriteAllBytes(Path.Combine(nestedCache, "cache.bin"), new byte[19]);
            paths.PipCache = nestedCache;
            var nestedReport = SpaceDiagnostics.Inspect(diagRoot, paths, CancellationToken.None);
            decimal nestedDelta = nestedReport.TotalBytes - report.TotalBytes;
            paths.PipCache = null;

            for (int i = 0; i < 12; i++)
                File.WriteAllBytes(Path.Combine(dockerDiskDir, "extra-" + i + ".vhdx"), new byte[7]);
            var manyDisks = SpaceDiagnostics.Inspect(diagRoot, paths, CancellationToken.None);
            decimal diskDelta = manyDisks.TotalBytes - report.TotalBytes - 19;

            var originalDirectory = Environment.CurrentDirectory;
            int relativeMatches;
            try
            {
                Environment.CurrentDirectory = diagRoot;
                var relative = new SpaceDiagnosticPaths { NpmCache = "." + Path.DirectorySeparatorChar + "ProgramData" };
                File.WriteAllBytes(Path.Combine(commonAppData, "unrelated.bin"), new byte[10]);
                relativeMatches = SpaceDiagnostics.Inspect(diagRoot, relative, CancellationToken.None).Items
                    .Count(item => item.Category == SpaceHogCategory.DevCache);
            }
            finally { Environment.CurrentDirectory = originalDirectory; }
            Require(nestedDelta == 19 && diskDelta == 84 && relativeMatches == 0,
                "Expected nested delta 19, VHDX delta 84, relative cache matches 0. Got " +
                nestedDelta + ", " + diskDelta + ", " + relativeMatches);

            // Non-system volume should not report hiberfil.sys as the Windows hibernation file.
            paths.SystemDriveRoot = @"Z:\";
            var nonSystem = SpaceDiagnostics.Inspect(diagRoot, paths, CancellationToken.None);
            Require(!nonSystem.Items.Any(item => item.Path.Equals(hiber, StringComparison.OrdinalIgnoreCase)) &&
                nonSystem.Items.Any(item => item.Path.Equals(page, StringComparison.OrdinalIgnoreCase)) &&
                nonSystem.UserFolders.Count == 0,
                "hiberfil.sys and known user folders should only be diagnosed on the configured system volume.");

            bool canceled = false;
            try { SpaceDiagnostics.Inspect(diagRoot, paths, new CancellationToken(true)); }
            catch (OperationCanceledException) { canceled = true; }
            Require(canceled, "Space diagnostics must honor cancellation.");

            Require(new FileInfo(outsideHuge).Length == 4096 && new FileInfo(outsideVhdx).Length == 2048 &&
                new FileInfo(hiber).Length == 64 && new FileInfo(offlinePlaceholder).Length == 500,
                "Read-only space diagnostics must leave every file untouched.");
            Console.WriteLine("PASS: read-only space diagnostics detect system files, VHDX, dev caches, chat data, and skip junctions and offline placeholders.");
        }
        finally
        {
            foreach (var link in new[] { npmJunction, dockerJunction, wxWorkJunction, downloadsJunction, videosJunction })
                if (Directory.Exists(link)) Directory.Delete(link);
            foreach (var placeholder in new[] { offlinePlaceholder, downloadsCloud })
                if (File.Exists(placeholder))
                    File.SetAttributes(placeholder, FileAttributes.Normal);
        }
    }

    private static void ExplorerArgumentChecks()
    {
        Require(ExplorerLaunch.FormatArguments(@"C:\") == "\"C:\\\\\"", "Root drive must escape trailing backslash.");
        Require(ExplorerLaunch.FormatArguments(@"C:\\\") == "\"C:\\\\\"", "Root drive with extra slashes must normalize.");
        Require(ExplorerLaunch.FormatArguments(@"C:\Users\Dev\") == "\"C:\\Users\\Dev\"", "Non-root path must trim trailing backslash.");
        Require(ExplorerLaunch.FormatArguments(@"C:\Users\Dev", true) == "/select,\"C:\\Users\\Dev\"", "Select mode must prefix /select,.");
        Require(ExplorerLaunch.FormatArguments(@"C:\", true) == "/select,\"C:\\\\\"", "Select mode on drive root must still escape backslash.");
        Console.WriteLine("PASS: ExplorerLaunch escapes drive root trailing backslashes for Windows argv parsing.");
    }

    private static void DirectoryTreeChecks(string testRoot)
    {
        var treeRoot = Path.Combine(testRoot, "tree-drill-fixture");
        var outside = Path.Combine(testRoot, "tree-drill-outside");
        var alpha = Path.Combine(treeRoot, "Alpha");
        var subSmall = Path.Combine(alpha, "SubSmall");
        var subBig = Path.Combine(alpha, "SubBig");
        var deep = Path.Combine(subBig, "Deep");
        var beta = Path.Combine(treeRoot, "Beta");
        var empty = Path.Combine(treeRoot, "EmptyDir");
        var offlineDir = Path.Combine(alpha, "OfflineFolder");
        var deniedDir = Path.Combine(alpha, "DeniedFolder");
        foreach (var dir in new[] { outside, subSmall, deep, beta, empty, offlineDir, deniedDir })
            Directory.CreateDirectory(dir);

        File.WriteAllBytes(Path.Combine(outside, "outside-huge.bin"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(treeRoot, "root.bin"), new byte[11]);
        File.WriteAllBytes(Path.Combine(alpha, "a-direct.bin"), new byte[10]);
        File.WriteAllBytes(Path.Combine(subSmall, "s1.bin"), new byte[15]);
        File.WriteAllBytes(Path.Combine(subBig, "b1.bin"), new byte[40]);
        File.WriteAllBytes(Path.Combine(deep, "d1.bin"), new byte[60]);
        File.WriteAllBytes(Path.Combine(deep, "d2.bin"), new byte[25]);
        File.WriteAllBytes(Path.Combine(beta, "x1.bin"), new byte[30]);
        File.WriteAllBytes(Path.Combine(beta, "x2.bin"), new byte[20]);
        File.WriteAllBytes(Path.Combine(offlineDir, "hidden.bin"), new byte[777]);
        File.WriteAllBytes(Path.Combine(deniedDir, "secret.bin"), new byte[888]);

        var cloudFile = Path.Combine(alpha, "cloud.bin");
        File.WriteAllBytes(cloudFile, new byte[500]);
        File.SetAttributes(cloudFile, File.GetAttributes(cloudFile) | FileAttributes.Offline);
        File.SetAttributes(offlineDir, File.GetAttributes(offlineDir) | FileAttributes.Offline);

        bool aclApplied = false;
        var junction = Path.Combine(alpha, "LinkedOutside");
        MigrationJunction.Create(junction, outside);
        try
        {
            using (var current = WindowsIdentity.GetCurrent())
            {
                var deniedSecurity = new DirectorySecurity();
                deniedSecurity.SetAccessRuleProtection(true, false);
                deniedSecurity.SetOwner(current.User);
                deniedSecurity.AddAccessRule(new FileSystemAccessRule(current.User, FileSystemRights.ListDirectory,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
                deniedSecurity.AddAccessRule(new FileSystemAccessRule(current.User,
                    FileSystemRights.FullControl & ~FileSystemRights.ListDirectory,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(deniedDir, deniedSecurity);
                aclApplied = true;
            }

            var scanner = new DiskScanner();
            var full = scanner.Scan(treeRoot, null, CancellationToken.None, null);
            Require(full.Tree != null && full.Tree.Parent == null, "ScanResult.Tree must provide a root DirectoryNode.");
            Require(full.Tree.SelfBytes == 11 && full.Tree.SelfFileCount == 1,
                "Root node must track direct root files separately.");
            Require(full.Tree.TotalBytes == 211 && full.Tree.TotalFileCount == 8 && full.Tree.SubdirectoryCount == 6,
                "Root node must aggregate recursive bytes, files, and subdirectories while skipping unreadable/offline/junction dirs.");
            Require(full.Rows.Sum(r => r.Bytes) == full.Tree.TotalBytes,
                "Tree total bytes must match existing ScanResult.Rows total.");
            Require(full.LinkCount >= 3, "Junction, offline file, and offline directory must be counted in LinkCount.");
            Require(full.ErrorCount >= 1, "Access-denied directory must be counted in ErrorCount.");

            Require(full.Tree.Children.Count == 3 &&
                full.Tree.Children[0].Name == "Alpha" && full.Tree.Children[0].TotalBytes == 150 &&
                full.Tree.Children[1].Name == "Beta" && full.Tree.Children[1].TotalBytes == 50 &&
                full.Tree.Children[2].Name == "EmptyDir" && full.Tree.Children[2].TotalBytes == 0,
                "Top-level tree children must be sorted descending by TotalBytes.");

            var alphaNode = full.Tree.Children[0];
            Require(alphaNode.Parent == full.Tree && alphaNode.SelfBytes == 10 && alphaNode.SelfFileCount == 1 &&
                alphaNode.TotalBytes == 150 && alphaNode.TotalFileCount == 5 && alphaNode.SubdirectoryCount == 3,
                "Alpha node must aggregate self and nested totals without double counting.");
            Require(alphaNode.Children.Count == 2 &&
                alphaNode.Children[0].Name == "SubBig" && alphaNode.Children[0].TotalBytes == 125 &&
                alphaNode.Children[1].Name == "SubSmall" && alphaNode.Children[1].TotalBytes == 15,
                "Nested children under Alpha must exclude junction, offline directory, and denied directory.");

            var subBigNode = alphaNode.Children[0];
            Require(subBigNode.Parent == alphaNode && subBigNode.SelfBytes == 40 && subBigNode.SelfFileCount == 1 &&
                subBigNode.TotalBytes == 125 && subBigNode.TotalFileCount == 3 && subBigNode.SubdirectoryCount == 1,
                "SubBig node must combine direct and Deep totals.");

            var deepNode = subBigNode.Children.Single();
            var emptyNode = full.Tree.Children[2];
            Require(deepNode.Name == "Deep" && deepNode.Parent == subBigNode && deepNode.SelfBytes == 85 &&
                deepNode.SelfFileCount == 2 && deepNode.TotalBytes == 85 && deepNode.TotalFileCount == 2 &&
                deepNode.SubdirectoryCount == 0 && deepNode.Children.Count == 0,
                "Leaf Deep node must reflect accurate totals and parent chain.");
            Require(Object.ReferenceEquals(deepNode.Children, emptyNode.Children),
                "Leaf DirectoryNode instances must share the static empty children collection.");

            var quick = scanner.Scan(treeRoot, new[] { alpha, beta }, CancellationToken.None, null);
            Require(quick.Tree != null && quick.Tree.TotalBytes == 200 && quick.Tree.TotalFileCount == 7 &&
                quick.Tree.Children.Count == 2 && quick.Tree.Children[0].Name == "Alpha" &&
                quick.Tree.Children[0].Children[0].Children[0].Name == "Deep",
                "Quick scan must also build a drillable directory tree for selected folders.");

            Console.WriteLine("PASS: directory tree aggregates nested sizes, shares leaf lists, drops skipped/denied dirs, and skips junctions.");
        }
        finally
        {
            if (aclApplied)
            {
                using (var current = WindowsIdentity.GetCurrent())
                {
                    var restore = new DirectorySecurity();
                    restore.SetAccessRuleProtection(false, false);
                    restore.SetOwner(current.User);
                    restore.AddAccessRule(new FileSystemAccessRule(current.User, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                    Directory.SetAccessControl(deniedDir, restore);
                }
                var secretFile = Path.Combine(deniedDir, "secret.bin");
                if (File.Exists(secretFile)) File.Delete(secretFile);
                if (Directory.Exists(deniedDir)) Directory.Delete(deniedDir);
            }
            if (Directory.Exists(junction)) Directory.Delete(junction);
            if (Directory.Exists(offlineDir)) File.SetAttributes(offlineDir, FileAttributes.Directory);
            if (File.Exists(cloudFile)) File.SetAttributes(cloudFile, FileAttributes.Normal);
        }
    }

    private static void SnapshotDirectoryDiffChecks(string testRoot)
    {
        var treeRoot = new DirectoryNode { Name = @"C:", Path = @"C:\" };
        var d1 = new DirectoryNode { Name = "BigA", Path = @"C:\BigA", Parent = treeRoot, TotalBytes = 100, TotalFileCount = 4 };
        var d1Child = new DirectoryNode { Name = "Cache", Path = @"C:\BigA\Cache", Parent = d1, TotalBytes = 60, TotalFileCount = 2 };
        var d1GrandChild = new DirectoryNode { Name = "L3", Path = @"C:\BigA\Cache\L3", Parent = d1Child, TotalBytes = 50, TotalFileCount = 1 };
        var d1TooDeep = new DirectoryNode { Name = "L4", Path = @"C:\BigA\Cache\L3\L4", Parent = d1GrandChild, TotalBytes = 40, TotalFileCount = 1 };
        var d2 = new DirectoryNode { Name = "SmallB", Path = @"C:\SmallB", Parent = treeRoot, TotalBytes = 15, TotalFileCount = 1 };
        d1GrandChild.AddChild(d1TooDeep);
        d1Child.AddChild(d1GrandChild);
        d1.AddChild(d1Child);
        treeRoot.AddChild(d1);
        treeRoot.AddChild(d2);

        var summary = SnapshotStore.SummarizeTree(treeRoot, minBytes: 30, maxDepth: 3, maxCount: 3);
        Require(summary.Count == 3 &&
            summary[0].Path == @"C:\BigA" && summary[0].Depth == 1 && summary[0].Bytes == 100 &&
            summary[1].Path == @"C:\BigA\Cache" && summary[1].Depth == 2 &&
            summary[2].Path == @"C:\BigA\Cache\L3" && summary[2].Depth == 3,
            "SummarizeTree must filter by minBytes, respect maxDepth=3, and sort descending.");

        var storeDir = Path.Combine(testRoot, "snapshot-diff-store");
        var store = new SnapshotStore(storeDir);

        var before = new Snapshot
        {
            CapturedAt = DateTime.UtcNow.AddHours(-1),
            Windows = "Windows 11",
            DirectoryRoot = @"C:\",
            DirectoryScanMode = "快速扫描",
            Volumes = { new VolumeInfo { Root = @"C:\", Format = "NTFS", Total = 1000, Free = 400 } },
            Apps = { new InstalledApp { Key = "a1", Name = "AppOne", Version = "1.0" } },
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"C:\SurgeSmall", Bytes = 200, FileCount = 2, Depth = 1 },
                new DirectorySummary { Path = @"C:\SurgeLarge", Bytes = 300, FileCount = 3, Depth = 1 },
                new DirectorySummary { Path = @"C:\Shrunk", Bytes = 500, FileCount = 5, Depth = 1 },
                new DirectorySummary { Path = @"C:\Removed", Bytes = 250, FileCount = 2, Depth = 1 },
                new DirectorySummary { Path = @"C:\Unchanged", Bytes = 100, FileCount = 1, Depth = 1 }
            }
        };
        var after = new Snapshot
        {
            CapturedAt = DateTime.UtcNow,
            Windows = "Windows 11",
            DirectoryRoot = @"C:\",
            DirectoryScanMode = "快速扫描",
            Volumes = { new VolumeInfo { Root = @"C:\", Format = "NTFS", Total = 1000, Free = 250 } },
            Apps =
            {
                new InstalledApp { Key = "a1", Name = "AppOne", Version = "2.0" },
                new InstalledApp { Key = "a2", Name = "AppTwo", Version = "1.0" }
            },
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"C:\SurgeSmall", Bytes = 280, FileCount = 4, Depth = 1 },
                new DirectorySummary { Path = @"C:\SurgeLarge", Bytes = 600, FileCount = 8, Depth = 1 },
                new DirectorySummary { Path = @"C:\Shrunk", Bytes = 150, FileCount = 2, Depth = 1 },
                new DirectorySummary { Path = @"C:\Added", Bytes = 420, FileCount = 6, Depth = 1 },
                new DirectorySummary { Path = @"C:\Unchanged", Bytes = 100, FileCount = 1, Depth = 1 }
            }
        };

        var beforePath = store.Save(before);
        var afterPath = store.Save(after);
        var loadedBefore = store.Load(beforePath);
        var loadedAfter = store.Load(afterPath);
        Require(loadedAfter.Directories != null && loadedAfter.Directories.Count == 5 &&
            loadedAfter.DirectoryRoot == @"C:\" && loadedAfter.DirectoryScanMode == "快速扫描",
            "Snapshot round trip must preserve directory summaries and metadata.");

        var diff = SnapshotStore.CompareDetailed(loadedBefore, loadedAfter);
        Require(diff.HasDirectorySummaries && diff.DirectoryRoot == @"C:\", "Diff must enable directory tracking for matching roots.");
        Require(diff.VolumeChanges.Any(line => line.Contains("剩余空间")) &&
            diff.AppChanges.Any(line => line.Contains("新增软件 · AppTwo")),
            "Diff must preserve volume and software changes.");
        Require(diff.SurgingDirectories.Count == 2 &&
            diff.SurgingDirectories[0].Path == @"C:\SurgeLarge" && diff.SurgingDirectories[0].DeltaBytes == 300 &&
            diff.SurgingDirectories[1].Path == @"C:\SurgeSmall" && diff.SurgingDirectories[1].DeltaBytes == 80,
            "Surging directories must sort by DeltaBytes descending.");
        Require(diff.AddedLargeDirectories.Count == 1 &&
            diff.AddedLargeDirectories[0].Path == @"C:\Added" && diff.AddedLargeDirectories[0].AfterBytes == 420,
            "Added large directories must capture new entries.");
        Require(diff.ShrunkDirectories.Count == 1 &&
            diff.ShrunkDirectories[0].Path == @"C:\Shrunk" && diff.ShrunkDirectories[0].DeltaBytes == -350,
            "Shrunk directories must only include directories present in both snapshots with reduced size.");
        Require(diff.ExitedLargeDirectories.Count == 1 &&
            diff.ExitedLargeDirectories[0].Path == @"C:\Removed" &&
            diff.ExitedLargeDirectories[0].BeforeBytes == 250 &&
            diff.ExitedLargeDirectories[0].DeltaBytes == 0 &&
            diff.ExitedLargeDirectories[0].AfterSize == "未收录/低于门槛" &&
            diff.ExitedLargeDirectories[0].SignedDelta.Contains("移出前 200"),
            "Exited large directories must capture directories present only in before without faking a negative delta.");

        // R3: Threshold crossing (9 MiB -> 11 MiB) and Top-200 eviction (1 GiB) must not report fake +11 MiB / -1 GiB deltas.
        var r3Before = new Snapshot
        {
            CapturedAt = DateTime.UtcNow.AddMinutes(-10),
            DirectoryRoot = @"C:\",
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"C:\EvictedTop200", Bytes = 1024L * 1024 * 1024, FileCount = 100, Depth = 1 }
            }
        };
        var r3After = new Snapshot
        {
            CapturedAt = DateTime.UtcNow,
            DirectoryRoot = @"C:\",
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"C:\CrossedThreshold", Bytes = 11L * 1024 * 1024, FileCount = 12, Depth = 1 }
            }
        };
        var r3Diff = SnapshotStore.CompareDetailed(r3Before, r3After);
        Require(r3Diff.SurgingDirectories.Count == 0 && r3Diff.ShrunkDirectories.Count == 0,
            "Single-side directory entries must not appear in SurgingDirectories or ShrunkDirectories.");
        Require(r3Diff.AddedLargeDirectories.Count == 1 &&
            r3Diff.AddedLargeDirectories[0].Path == @"C:\CrossedThreshold" &&
            r3Diff.AddedLargeDirectories[0].DeltaBytes == 0 &&
            r3Diff.AddedLargeDirectories[0].BeforeSize != "0 B" &&
            r3Diff.AddedLargeDirectories[0].AfterSize == "11.0 MiB" &&
            r3Diff.AddedLargeDirectories[0].SignedDelta.Contains("新进入前 200") &&
            !r3Diff.AddedLargeDirectories[0].SignedDelta.Contains("+11"),
            "Threshold-crossing directory must report actual after size and EnteredTopList label without fake +11 MiB delta.");
        Require(r3Diff.ExitedLargeDirectories.Count == 1 &&
            r3Diff.ExitedLargeDirectories[0].Path == @"C:\EvictedTop200" &&
            r3Diff.ExitedLargeDirectories[0].DeltaBytes == 0 &&
            r3Diff.ExitedLargeDirectories[0].BeforeSize == "1.0 GiB" &&
            r3Diff.ExitedLargeDirectories[0].AfterSize != "0 B" &&
            r3Diff.ExitedLargeDirectories[0].SignedDelta.Contains("移出前 200（本次未收录）") &&
            !r3Diff.ExitedLargeDirectories[0].SignedDelta.Contains("-1") &&
            !r3Diff.ExitedLargeDirectories[0].SignedDelta.Contains("−1"),
            "Evicted Top-200 directory must report actual before size and ExitedTopList label without fake -1 GiB delta.");

        var r3Report = new DiagnosticReportData
        {
            TargetDrive = @"C:\",
            SnapshotBefore = r3Before,
            SnapshotAfter = r3After,
            SnapshotDiff = r3Diff
        };
        var r3Md = DiagnosticReportExporter.ToMarkdown(r3Report, new DiagnosticExportOptions { RedactUserPaths = false });
        var r3Html = DiagnosticReportExporter.ToHtml(r3Report, new DiagnosticExportOptions { RedactUserPaths = false });
        Require(r3Md.Contains("新进入前 200") && r3Md.Contains("本次未收录") && !r3Md.Contains("已删除或低于门槛") &&
            r3Md.Contains("11.0 MiB") && r3Md.Contains("1.0 GiB") &&
            !r3Md.Contains("+11.0 MiB") && !r3Md.Contains("-1.0 GiB") && !r3Md.Contains("−1.0 GiB"),
            "Markdown report must display entry/exit labels and actual sizes without fake +/- deltas.");
        Require(r3Html.Contains("新进入前 200") && r3Html.Contains("本次未收录") && !r3Html.Contains("已删除或低于门槛") &&
            r3Html.Contains("11.0 MiB") && r3Html.Contains("1.0 GiB") &&
            !r3Html.Contains("+11.0 MiB") && !r3Html.Contains("-1.0 GiB") && !r3Html.Contains("−1.0 GiB"),
            "HTML report must display entry/exit labels and actual sizes without fake +/- deltas.");

        // Legacy snapshot JSON without Directories / DirectoryRoot / DirectoryScanMode must deserialize smoothly.
        var legacyJsonPath = Path.Combine(storeDir, "snapshot-20261201-000000-000-legacy01.json");
        File.WriteAllText(legacyJsonPath,
            "{\"Apps\":[{\"Key\":\"a1\",\"Location\":\"\",\"Name\":\"AppOne\",\"Publisher\":\"\",\"Version\":\"1.0\"}]," +
            "\"Architecture\":\"64 位\",\"Build\":\"26100\",\"CapturedAt\":\"\\/Date(1796083200000)\\/\"," +
            "\"Cpu\":\"TestCPU\",\"DiskLayoutComplete\":true,\"Disks\":[],\"MemoryBytes\":1024," +
            "\"Notes\":[],\"Volumes\":[{\"Format\":\"NTFS\",\"Free\":400,\"Label\":\"\",\"Root\":\"C:\\\\\",\"Total\":1000}],\"Windows\":\"Windows 11\"}");
        var legacy = store.Load(legacyJsonPath);
        Require(legacy.Directories == null && legacy.DirectoryRoot == null && legacy.Volumes.Count == 1,
            "Legacy snapshot JSON without directory fields must load cleanly.");
        var legacyDiff = SnapshotStore.CompareDetailed(legacy, loadedAfter);
        Require(!legacyDiff.HasDirectorySummaries && legacyDiff.DirectoryNotice.Contains("旧版快照不含目录摘要"),
            "Comparing against a legacy snapshot must gracefully degrade with an explicit notice.");
        Require(legacyDiff.VolumeChanges.Any(line => line.Contains("剩余空间")),
            "Degraded comparison must still report volume differences.");

        var scanForC = new ScanResult { Root = @"C:\", Tree = treeRoot };
        Require(SnapshotStore.CanReuseScan(scanForC, @"c:"), "CanReuseScan must match normalized drive roots.");
        Require(!SnapshotStore.CanReuseScan(scanForC, @"D:\"), "CanReuseScan must reject a different target drive.");
        Require(!SnapshotStore.CanReuseScan(new ScanResult { Root = @"C:\" }, @"C:\"), "CanReuseScan must require a non-null Tree.");

        Console.WriteLine("PASS: snapshot directory summaries, space-delta tracking, and legacy JSON compatibility.");
    }

    private static void DiagnosticReportExporterChecks(string testRoot)
    {
        var optsRedacted = new DiagnosticExportOptions { RedactUserPaths = true, UserNameOverride = "AliceDev" };
        var optsRaw = new DiagnosticExportOptions { RedactUserPaths = false, UserNameOverride = "AliceDev" };

        // 1. Unscanned / empty fallback checks + standalone HTML without external URLs.
        var emptyReport = new DiagnosticReportData { TargetDrive = @"C:\" };
        var emptyMd = DiagnosticReportExporter.ToMarkdown(emptyReport, optsRedacted);
        var emptyHtml = DiagnosticReportExporter.ToHtml(emptyReport, optsRedacted);
        Require(emptyMd.Contains("尚未读取本机固定卷容量信息") &&
            emptyMd.Contains("尚未读取磁盘分区布局") &&
            emptyMd.Contains("尚未执行磁盘扫描") &&
            emptyMd.Contains("尚未执行「空间大户」只读诊断") &&
            emptyMd.Contains("尚未生成清理预览或只读演练记录") &&
            emptyMd.Contains("本地少于两份环境快照"),
            "Empty markdown report must annotate every unscanned section honestly.");
        Require(emptyHtml.StartsWith("<!DOCTYPE html>") && emptyHtml.Contains("<meta charset=\"utf-8\">") &&
            emptyHtml.Contains("<style>") &&
            emptyHtml.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
            emptyHtml.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0 &&
            emptyHtml.Contains("尚未执行磁盘扫描"),
            "Empty HTML report must be self-contained with fallback notices and zero external links.");

        // 2. Populated report with special HTML chars and mixed-case usernames.
        var rootNode = new DirectoryNode { Name = @"C:\", Path = @"C:\", TotalBytes = 1024L * 1024 * 500, TotalFileCount = 20 };
        var childNode = new DirectoryNode
        {
            Name = "Projects", Path = @"C:\Users\AliceDev\Projects", Parent = rootNode,
            TotalBytes = 1024L * 1024 * 300, TotalFileCount = 12
        };
        var specialNode = new DirectoryNode
        {
            Name = "<script>&\"dir\"", Path = @"c:\users\alicedev\<script>&""dir""", Parent = rootNode,
            TotalBytes = 1024L * 1024 * 120, TotalFileCount = 5
        };
        rootNode.AddChild(childNode);
        rootNode.AddChild(specialNode);

        var scan = new ScanResult
        {
            Root = @"C:\", Mode = "快速扫描", CompletedAt = new DateTime(2026, 12, 12, 21, 0, 0),
            FileCount = 20, Tree = rootNode
        };
        scan.LargeFiles.Add(new SizeRow
        {
            Name = "<script>alert(1)</script> & \"quote\".iso",
            Path = @"C:\Users\AliceDev\Downloads\<script>alert(1)</script> & ""quote"".iso",
            Bytes = 1024L * 1024 * 250
        });

        var layout = new LayoutView { ReadAt = new DateTime(2026, 12, 12, 21, 1, 0) };
        layout.SystemExtension = new ExtensionAdvice { State = ExtensionState.Supported, Detail = "可向右侧相邻未分配空间扩展" };
        var disk = new LayoutDisk { Number = 0, Style = 2, Bytes = 500L << 30, Name = "NVMe <Disk> & Test" };
        disk.Partitions.Add(new LayoutPartition { Number = 1, Letter = "C:", Type = "基本数据分区", Offset = 0, Bytes = 400L << 30 });
        layout.Disks.Add(disk);

        var diag = new SpaceDiagnosticsReport { VolumeRoot = @"C:\", CompletedAt = new DateTime(2026, 12, 12, 21, 2, 0) };
        diag.Items.Add(new SpaceHogItem
        {
            Name = "pip 包缓存", Path = @"C:\Users\AliceDev\AppData\Local\pip\Cache",
            Bytes = 1024L * 1024 * 80, FileCount = 10, IsDirectory = true,
            CategoryLabel = "开发缓存", Advice = "可通过环境变量迁移。", SuggestedCommand = "pip cache purge"
        });
        diag.UserFolders.Add(new KnownUserFolderItem
        {
            Id = "downloads", Name = "下载 (Downloads)", Path = @"c:\users\alicedev\Downloads",
            OnSystemDrive = true, Bytes = 1024L * 1024 * 90, FileCount = 4, Advice = "右键属性移动。"
        });

        var cleanupPreview = new CleanupPreview();
        cleanupPreview.Items.Add(new CleanupItem
        {
            Id = "pip", Name = "用户临时目录", Category = "系统临时文件",
            Path = @"C:\Users\AliceDev\AppData\Local\Temp", Bytes = 1024L * 1024 * 40, Count = 6
        });
        var rehearsal = new CleanupRehearsal(@"C:\", 6, 5, 1024L * 1024 * 35,
            new System.Collections.Generic.List<string> { @"已跳过正被占用文件 C:\Users\AliceDev\lock.tmp" });

        var snapBefore = new Snapshot
        {
            CapturedAt = DateTime.UtcNow.AddDays(-1),
            Volumes = { new VolumeInfo { Root = @"C:\", Total = 500L << 30, Free = 120L << 30 } },
            Apps = { new InstalledApp { Key = "k1", Name = "OldTool", Version = "1.0" } },
            DirectoryRoot = @"C:\",
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"C:\Users\AliceDev\AppData", Bytes = 100L << 20, FileCount = 10, Depth = 2 }
            }
        };
        var snapAfter = new Snapshot
        {
            CapturedAt = DateTime.UtcNow,
            Volumes = { new VolumeInfo { Root = @"C:\", Total = 500L << 30, Free = 100L << 30 } },
            Apps =
            {
                new InstalledApp { Key = "k1", Name = "OldTool", Version = "1.0" },
                new InstalledApp { Key = "k2", Name = "<script>alert(1)</script> & \"quote\"", Version = "2.0" }
            },
            DirectoryRoot = @"C:\",
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"C:\Users\AliceDev\AppData", Bytes = 260L << 20, FileCount = 25, Depth = 2 }
            }
        };

        var fullReport = new DiagnosticReportData
        {
            GeneratedAt = new DateTime(2026, 12, 12, 21, 5, 0),
            TargetDrive = @"C:\",
            Volumes = new[] { new VolumeInfo { Root = @"C:\", Label = "System", Format = "NTFS", Total = 500L << 30, Free = 100L << 30 } },
            Layout = layout,
            Scan = scan,
            SpaceDiagnostics = diag,
            CleanupPreview = cleanupPreview,
            LatestRehearsal = rehearsal,
            SnapshotBefore = snapBefore,
            SnapshotAfter = snapAfter
        };

        var redactedMd = DiagnosticReportExporter.ToMarkdown(fullReport, optsRedacted);
        Require(redactedMd.IndexOf("AliceDev", StringComparison.OrdinalIgnoreCase) < 0 &&
            redactedMd.Contains(@"C:\Users\<USER>\Projects") &&
            redactedMd.Contains(@"c:\users\<USER>\Downloads") &&
            redactedMd.Contains(@"NVMe \<Disk\> \& Test") &&
            redactedMd.Contains("pip cache purge") &&
            redactedMd.Contains(@"C:\Users\<USER>\AppData\Local\Temp") &&
            redactedMd.Contains("新增软件"),
            "Redacted Markdown report must replace all user path variants with <USER> and include all sections.");

        var redactedHtml = DiagnosticReportExporter.ToHtml(fullReport, optsRedacted);
        Require(redactedHtml.IndexOf("AliceDev", StringComparison.OrdinalIgnoreCase) < 0 &&
            !redactedHtml.Contains("<script>") &&
            redactedHtml.Contains("&lt;USER&gt;") &&
            redactedHtml.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; &quot;quote&quot;") &&
            redactedHtml.Contains("NVMe &lt;Disk&gt; &amp; Test"),
            "Redacted HTML report must escape special characters and mask user names.");

        var rawMd = DiagnosticReportExporter.ToMarkdown(fullReport, optsRaw);
        var rawHtml = DiagnosticReportExporter.ToHtml(fullReport, optsRaw);
        Require(rawMd.Contains("AliceDev") && rawHtml.Contains("AliceDev"),
            "Unredacted exports must preserve original user folder paths when requested.");

        var exportDir = Path.Combine(testRoot, "exported-reports");
        var mdFile = Path.Combine(exportDir, "diag.md");
        var htmlFile = Path.Combine(exportDir, "diag.html");
        DiagnosticReportExporter.ExportToFile(mdFile, fullReport, optsRedacted);
        DiagnosticReportExporter.ExportToFile(htmlFile, fullReport, optsRedacted);
        Require(File.Exists(mdFile) && File.Exists(htmlFile) &&
            File.ReadAllText(mdFile).Contains("# DiskDesk 只读磁盘诊断报告") &&
            File.ReadAllText(htmlFile).Contains("<!DOCTYPE html>"),
            "ExportToFile must write UTF-8 Markdown and HTML reports to disk.");

        // 3. R4: SnapshotDiff.DirectoryNotice must be output in both Markdown and HTML (escaped + redacted) when HasDirectorySummaries is true.
        var noticeOpts = new DiagnosticExportOptions
        {
            RedactUserPaths = true,
            UserProfileOverride = @"D:\Profiles\ExampleUser\"
        };
        var noticeBefore = new Snapshot
        {
            CapturedAt = DateTime.UtcNow.AddHours(-2),
            DirectoryRoot = @"C:\",
            DirectoryScanMode = "快速扫描",
            Directories = new System.Collections.Generic.List<DirectorySummary>()
        };
        var noticeAfter = new Snapshot
        {
            CapturedAt = DateTime.UtcNow,
            DirectoryRoot = @"C:\",
            DirectoryScanMode = "完整目录扫描",
            Directories = new System.Collections.Generic.List<DirectorySummary>()
        };
        var noticeDiff = new SnapshotDiff
        {
            HasDirectorySummaries = true,
            DirectoryRoot = @"C:\",
            DirectoryNotice = @"扫描范围不同：<script>& D:\Profiles\ExampleUser\Desktop"
        };
        var noticeReport = new DiagnosticReportData
        {
            TargetDrive = @"C:\",
            SnapshotBefore = noticeBefore,
            SnapshotAfter = noticeAfter,
            SnapshotDiff = noticeDiff
        };
        var edgeScan = new ScanResult { Root = @"C:\Users\Alice Smith", Tree = new DirectoryNode() };
        edgeScan.LargeFiles.Add(new SizeRow { Name = "sample[1](x).txt", Path = @"D:\test\sample[1](x).txt", Bytes = 90000000 });
        var edgeReport = new DiagnosticReportData { Scan = edgeScan };
        var edgeMd = DiagnosticReportExporter.ToMarkdown(edgeReport, noticeOpts);
        Require(edgeMd.Contains(@"C:\Users\<USER>") && !edgeMd.Contains("Smith") &&
            !DiagnosticReportExporter.ToHtml(edgeReport, noticeOpts).Contains("Smith") &&
            edgeMd.Contains(@"sample\[1\](x).txt"), "Profile leaf leaked or Markdown label not escaped.");
        Console.WriteLine("PASS: spaced profile leaf in both exports and literal Markdown file labels.");
        var noticeMd = DiagnosticReportExporter.ToMarkdown(noticeReport, noticeOpts);
        var noticeHtml = DiagnosticReportExporter.ToHtml(noticeReport, noticeOpts);
        Require(noticeMd.Contains("- 目录对比提示：") &&
            noticeMd.Contains(@"D:\\Profiles\\\<USER\>\\Desktop") &&
            noticeMd.IndexOf("ExampleUser", StringComparison.OrdinalIgnoreCase) < 0,
            "Markdown report must output redacted DirectoryNotice when HasDirectorySummaries is true.");
        Require(!noticeHtml.Contains("<script>") &&
            noticeHtml.Contains("&lt;script&gt;&amp;") &&
            noticeHtml.Contains(@"D:\Profiles\&lt;USER&gt;\Desktop") &&
            noticeHtml.IndexOf("ExampleUser", StringComparison.OrdinalIgnoreCase) < 0,
            "HTML report must output HTML-escaped and redacted DirectoryNotice when HasDirectorySummaries is true.");

        // 4. R4: Custom UserProfileOverride redaction preserves drive/parent prefix, handles mixed slashes, and avoids partial username matches.
        Require(DiagnosticReportExporter.RedactText(@"D:\Profiles\ExampleUser\Desktop", noticeOpts) == @"D:\Profiles\<USER>\Desktop",
            "Custom UserProfileOverride must redact only the leaf username segment while preserving drive and parent prefix.");
        Require(DiagnosticReportExporter.RedactText(@"d:/profiles/exampleuser/Desktop", noticeOpts) == @"d:/profiles/<USER>/Desktop",
            "Custom UserProfileOverride must redact case-insensitively with forward slashes.");
        Require(DiagnosticReportExporter.RedactText(@"C:\Users\ExampleUser\Documents", noticeOpts) == @"C:\Users\<USER>\Documents",
            "Custom UserProfileOverride must remain compatible with standard Users folder paths.");
        Require(DiagnosticReportExporter.RedactText(@"D:\Profiles\ExampleUser2\Desktop", noticeOpts) == @"D:\Profiles\ExampleUser2\Desktop",
            "Custom UserProfileOverride must not partially redact longer folder names such as ExampleUser2.");
        Require(DiagnosticReportExporter.RedactText(@"C:\Users\AnotherAccount\Desktop", noticeOpts) == @"C:\Users\<USER>\Desktop" &&
            DiagnosticReportExporter.RedactText(@"D:\Users\Other User\Documents", noticeOpts) == @"D:\Users\<USER>\Documents" &&
            DiagnosticReportExporter.RedactText(@"C:\Users\Public\Documents", noticeOpts) == @"C:\Users\Public\Documents",
            "Generic X:\\Users\\<Account>\\ redaction must mask other local accounts while preserving Public and custom prefixes.");

        Console.WriteLine("PASS: read-only diagnostic report exporter produces Markdown/HTML, escapes HTML characters, and toggles username redaction.");
    }

    private static void LargeFileClassifierChecks()
    {
        // 1. Extension classification (case-insensitive & fallback edge cases).
        Require(LargeFileClassifier.Classify(@"C:\Users\Alice\Videos\CLIP.MP4") == LargeFileClassifier.VideoAndMedia, "Uppercase .MP4 must classify as video/media.");
        Require(LargeFileClassifier.Classify(@"C:\Music\track.flac") == LargeFileClassifier.VideoAndMedia, ".flac must classify as video/media.");
        Require(LargeFileClassifier.Classify(@"D:\ISOs\win11.ISO") == LargeFileClassifier.ArchivesAndImages, ".ISO must classify as archive/image.");
        Require(LargeFileClassifier.Classify(@"D:\Backups\pkg.tgz") == LargeFileClassifier.ArchivesAndImages, ".tgz must classify as archive/image.");
        Require(LargeFileClassifier.Classify(@"C:\VM\ubuntu.VHDX") == LargeFileClassifier.VirtualDisks, ".VHDX must classify as virtual disk.");
        Require(LargeFileClassifier.Classify(@"D:\VM\disk.qcow2") == LargeFileClassifier.VirtualDisks, ".qcow2 must classify as virtual disk.");
        Require(LargeFileClassifier.Classify(@"C:\Downloads\setup.MSI") == LargeFileClassifier.InstallersAndApps, ".MSI must classify as installer/app.");
        Require(LargeFileClassifier.Classify(@"C:\Downloads\app.msix") == LargeFileClassifier.InstallersAndApps, ".msix must classify as installer/app.");
        Require(LargeFileClassifier.Classify(@"C:\Logs\trace.ETL") == LargeFileClassifier.LogsAndTemp, ".ETL must classify as log/temp.");
        Require(LargeFileClassifier.Classify(@"C:\Logs\crash.dmp") == LargeFileClassifier.LogsAndTemp, ".dmp must classify as log/temp.");
        Require(LargeFileClassifier.Classify(@"D:\Models\qwen.GGUF") == LargeFileClassifier.DatabasesAndModels, ".GGUF must classify as database/model.");
        Require(LargeFileClassifier.Classify(@"D:\Models\weights.SafeTensors") == LargeFileClassifier.DatabasesAndModels, ".SafeTensors must classify as database/model.");
        Require(LargeFileClassifier.Classify(@"D:\Models\model.onnx") == LargeFileClassifier.DatabasesAndModels, ".onnx must classify as database/model.");
        Require(LargeFileClassifier.Classify(@"D:\Firmware\bios.bin") == LargeFileClassifier.Other, "Generic .bin must fall back to Other instead of database/model.");
        Require(LargeFileClassifier.Classify(@"D:\Video\stream.ts") == LargeFileClassifier.VideoAndMedia, ".ts must stay classified as video/media.");
        Require(LargeFileClassifier.Classify(@"C:\folder.mp4\README") == LargeFileClassifier.Other, "File without extension under dotted folder must fall back to Other.");
        Require(LargeFileClassifier.Classify(@"C:\temp\trailingdot.") == LargeFileClassifier.Other, "Trailing dot filename must fall back to Other.");
        Require(LargeFileClassifier.Classify(@"C:\temp\unknown.xyz") == LargeFileClassifier.Other, "Unknown extension must fall back to Other.");
        Require(LargeFileClassifier.Classify("") == LargeFileClassifier.Other && LargeFileClassifier.Classify(null) == LargeFileClassifier.Other,
            "Null or empty paths must fall back cleanly to Other.");

        // 2. Summarize sorting, shares, and Filter accuracy.
        var sampleFiles = new[]
        {
            new SizeRow { Name = "movie.mkv", Path = @"C:\Users\AliceDev\Videos\movie.mkv", Bytes = 500 },
            new SizeRow { Name = "llm.gguf", Path = @"C:\Users\AliceDev\Models\llm.gguf", Bytes = 300 },
            new SizeRow { Name = "weights.pt", Path = @"C:\Users\AliceDev\Models\weights.pt", Bytes = 100 },
            new SizeRow { Name = "README", Path = @"C:\Users\AliceDev\README", Bytes = 100 }
        };
        Require(sampleFiles[0].Category == LargeFileClassifier.VideoAndMedia && sampleFiles[3].Category == LargeFileClassifier.Other,
            "SizeRow.Category must expose classified category name.");

        var summaries = LargeFileClassifier.Summarize(sampleFiles);
        Require(summaries.Count == 3 &&
            summaries[0].Category == LargeFileClassifier.VideoAndMedia && summaries[0].Count == 1 && summaries[0].Bytes == 500 && Math.Abs(summaries[0].SharePercent - 50.0) < 0.01 &&
            summaries[1].Category == LargeFileClassifier.DatabasesAndModels && summaries[1].Count == 2 && summaries[1].Bytes == 400 && Math.Abs(summaries[1].SharePercent - 40.0) < 0.01 &&
            summaries[2].Category == LargeFileClassifier.Other && summaries[2].Count == 1 && summaries[2].Bytes == 100 && Math.Abs(summaries[2].SharePercent - 10.0) < 0.01,
            "Summarize must group by category, compute shares accurately, and sort descending by total bytes.");

        Require(LargeFileClassifier.Filter(sampleFiles, LargeFileClassifier.All).Count == 4 &&
            LargeFileClassifier.Filter(sampleFiles, LargeFileClassifier.DatabasesAndModels).Count == 2,
            "Filter must support All and single-category filtering.");

        // 3. Diagnostic report integration includes Large File category summary in Markdown & HTML.
        var scan = new ScanResult { Root = @"C:\", Mode = "快速扫描", CompletedAt = new DateTime(2026, 12, 13, 16, 0, 0), FileCount = 4 };
        scan.LargeFiles.AddRange(sampleFiles);
        var reportData = new DiagnosticReportData { TargetDrive = @"C:\", Scan = scan };
        var opts = new DiagnosticExportOptions { RedactUserPaths = true, UserNameOverride = "AliceDev" };
        var md = DiagnosticReportExporter.ToMarkdown(reportData, opts);
        var html = DiagnosticReportExporter.ToHtml(reportData, opts);
        Require(md.Contains("### 大文件明细") && md.Contains("大文件分类分布摘要") && md.Contains("视频与媒体") && md.Contains("数据库与模型") && md.Contains("50.0%") && md.Contains("40.0%"),
            "Markdown report must include large-file heading, classification distribution summary and file categories.");
        Require(html.Contains("大文件分类分布摘要") && html.Contains("视频与媒体") && html.Contains("数据库与模型") && html.Contains("50.0%") && html.Contains("40.0%"),
            "HTML report must include large-file classification distribution summary and file categories.");

        Console.WriteLine("PASS: large file classifier categorizes extensions, summarizes shares descending, filters categories, and exports report summaries.");
    }

    private sealed class FakeDiskHealthProvider : IDiskHealthProvider
    {
        private readonly DiskHealthReport report;
        public FakeDiskHealthProvider(DiskHealthReport report) { this.report = report; }
        public DiskHealthReport Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return report;
        }
    }

    private static void DiskHealthMonitorChecks()
    {
        var page = new byte[560];
        page[0] = page[4] = 48;
        page[8] = 3;
        page[12] = page[16] = 2;
        page[24] = 40;
        page[29] = 2;
        var nv = new DiskHealthInfo();
        Require(!NvmeHealth.Parse(page, page.Length, nv), "Reject an empty SMART page.");
        page[49] = 52;
        page[50] = 1;
        page[53] = 1;
        Buffer.BlockCopy(BitConverter.GetBytes(1851L), 0, page, 176, 8);
        Require(!NvmeHealth.Parse(page, 559, nv), "Reject truncated health log.");
        page[24] = 41;
        Require(!NvmeHealth.Parse(page, 560, nv), "Reject out-of-range offset.");
        page[24] = 40;
        Require(NvmeHealth.Parse(page, 560, nv) && nv.TemperatureCelsius == 35 &&
            nv.WearPercent == 1 && nv.PowerOnHours == 1851 && nv.NvmeWarning == 0, "Decode NVMe health log.");
        page[48] = 4;
        page[184] = 1;
        var critical = new DiskHealthInfo { TemperatureCelsius = 42 };
        Require(NvmeHealth.Parse(page, 560, critical) && critical.TemperatureCelsius == 35 &&
            !critical.PowerOnHours.HasValue, "Prefer valid NVMe telemetry over WMI and reject overflowing hour counts.");
        DiskHealthMonitor.Evaluate(critical);
        Require(critical.Level == DiskHealthLevel.Critical, "NVMe critical warning must take precedence.");
        Console.WriteLine("PASS: NVMe SMART data, length, offset, overflow and critical warnings.");

        // 1. WMI 0h / 0% vs NVMe 1,851h / 98%: NVMe must win and emit conflict notice.
        var conflictPage = new byte[560];
        conflictPage[0] = conflictPage[4] = 48;
        conflictPage[8] = 3;
        conflictPage[12] = conflictPage[16] = 2;
        conflictPage[24] = 40;
        conflictPage[29] = 2;
        conflictPage[49] = 52;
        conflictPage[50] = 1; // 308K = 35C
        conflictPage[51] = 100; // Available Spare = 100%
        conflictPage[53] = 98;  // Percentage Used = 98%
        Buffer.BlockCopy(BitConverter.GetBytes(1851L), 0, conflictPage, 176, 8);
        var conflictDisk = new DiskHealthInfo
        {
            DeviceId = "7", FriendlyName = "Conflict NVMe SSD", BusType = "NVMe", MediaType = "SSD",
            SizeBytes = 512L << 30, PhysicalHealthStatus = 0,
            TemperatureCelsius = 35, PowerOnHours = 0, WearPercent = 0, HasReliabilityCounter = true
        };
        Require(NvmeHealth.Parse(conflictPage, 560, conflictDisk), "Valid NVMe page must parse cleanly.");
        DiskHealthMonitor.Evaluate(conflictDisk);
        Require(conflictDisk.PowerOnHours == 1851 && conflictDisk.WearPercent == 98 &&
            conflictDisk.Level == DiskHealthLevel.Warning &&
            conflictDisk.RiskReasons.Any(r => r.Contains("98%")) &&
            !String.IsNullOrEmpty(conflictDisk.DataSourceNote) &&
            conflictDisk.DataSourceNote.Contains("检测到 WMI 与 NVMe 原始日志数据冲突") &&
            conflictDisk.DataSourceNote.Contains("已优先采用 NVMe 原始日志"),
            "NVMe raw telemetry (1851h, 98%) must override WMI zeroes, trigger wear Warning, and record data-source conflict.");

        // 2. Exact multi-disk matching must not confuse DEMO-DISK-1 with DEMO-DISK-10 regardless of order.
        var mapOrderA = new System.Collections.Generic.Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        mapOrderA["DEMO-DISK-10_0"] = true;
        mapOrderA["DEMO-DISK-1_0"] = false;
        var mapOrderB = new System.Collections.Generic.Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        mapOrderB["DEMO-DISK-1_0"] = false;
        mapOrderB["DEMO-DISK-10_0"] = true;
        bool pred1, pred10;
        Require(WmiDiskHealthProvider.TryMatchPredictFailure("DEMO-DISK-1", mapOrderA, out pred1) && !pred1 &&
            WmiDiskHealthProvider.TryMatchPredictFailure("DEMO-DISK-10", mapOrderA, out pred10) && pred10 &&
            WmiDiskHealthProvider.TryMatchPredictFailure("DEMO-DISK-1", mapOrderB, out pred1) && !pred1 &&
            WmiDiskHealthProvider.TryMatchPredictFailure("DEMO-DISK-10", mapOrderB, out pred10) && pred10,
            "Multi-disk PredictFailure matching must isolate DEMO-DISK-1 from DEMO-DISK-10 in any enumeration order.");
        var only10 = new System.Collections.Generic.Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        only10["DEMO-DISK-10_0"] = true;
        bool missingPred;
        Require(!WmiDiskHealthProvider.TryMatchPredictFailure("DEMO-DISK-1", only10, out missingPred),
            "DEMO-DISK-1 must remain unmatched (null) when only DEMO-DISK-10_0 exists.");
        var ambiguous = new System.Collections.Generic.Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        ambiguous["DEMO-DISK-1_0"] = false;
        ambiguous["DEMO-DISK-1_1"] = true;
        bool ambPred;
        Require(!WmiDiskHealthProvider.TryMatchPredictFailure("DEMO-DISK-1", ambiguous, out ambPred),
            "Ambiguous multiple WMI instances for the same disk must remain unmatched.");

        // 3. NVMe Media and Data Integrity Errors (offset 160..175): MediaErrors = 9 triggers Warning (not Critical), plus saturation.
        var sensorPage = (byte[])conflictPage.Clone();
        sensorPage[48] = 4;
        sensorPage[49] = sensorPage[50] = 0;
        var sensor = new DiskHealthInfo { PredictFailure = false };
        Require(NvmeHealth.Parse(sensorPage, 560, sensor) && !sensor.TemperatureCelsius.HasValue &&
            sensor.NvmeWarning == 4, "Invalid temperature must not suppress critical warnings.");
        DiskHealthMonitor.Evaluate(sensor);
        Require(sensor.Level == DiskHealthLevel.Critical, "Critical warning outranks fallback status.");
        var wearPage = (byte[])conflictPage.Clone();
        wearPage[53] = 85;
        var crossing = new DiskHealthInfo { WearPercent = 95 };
        Require(NvmeHealth.Parse(wearPage, 560, crossing), "Wear crossing log.");
        DiskHealthMonitor.Evaluate(crossing);
        Require(crossing.Level == DiskHealthLevel.Warning && crossing.WearPercent == 85 &&
            crossing.DataSourceNote.Contains("95%"), "Threshold conflict must remain visible.");
        wearPage[51] = 2;
        wearPage[52] = 10;
        var spare = new DiskHealthInfo();
        Require(NvmeHealth.Parse(wearPage, 560, spare), "Spare log.");
        DiskHealthMonitor.Evaluate(spare);
        Require(spare.Level == DiskHealthLevel.Warning, "Low spare without critical bit.");
        Console.WriteLine("PASS: independent NVMe sensor, critical bit, threshold disagreement and low spare.");
        var tempPage = (byte[])conflictPage.Clone();
        tempPage[53] = 1;
        Buffer.BlockCopy(BitConverter.GetBytes((ushort)333), 0, tempPage, 49, 2);
        var hot = new DiskHealthInfo { TemperatureCelsius = 70 };
        Require(NvmeHealth.Parse(tempPage, 560, hot), "Temperature log");
        DiskHealthMonitor.Evaluate(hot);
        Require(hot.Level == DiskHealthLevel.Warning && hot.DataSourceNote.Contains("70"), "Temperature crossing missed.");
        Console.WriteLine("PASS: 11 temperature threshold conflict.");
        var invalidHours = new DiskHealthInfo { PowerOnHours = -1 };
        Buffer.BlockCopy(BitConverter.GetBytes(100000000000000000L), 0, tempPage, 176, 8);
        Require(NvmeHealth.Parse(tempPage, 560, invalidHours) && !invalidHours.PowerOnHours.HasValue &&
            invalidHours.TelemetryWarning.Contains("通电"), "Implausible hours survived.");
        var validHours = new DiskHealthInfo { PowerOnHours = 1000 };
        Buffer.BlockCopy(BitConverter.GetBytes(1250L), 0, tempPage, 176, 8);
        Require(NvmeHealth.Parse(tempPage, 560, validHours) && validHours.DataSourceNote.Contains("通电"), "20 percent boundary.");
        Console.WriteLine("PASS: 14 invalid hours and decimal comparison.");

        // Multiple simultaneous SMART/NVMe alerts must accumulate cleanly with explicit separators and without overwriting or hiding warnings.
        var multiAlertPage = (byte[])conflictPage.Clone();
        multiAlertPage[49] = 0; multiAlertPage[50] = 0; // invalid temperature
        multiAlertPage[51] = 3; // available spare 3%
        multiAlertPage[52] = 10; // threshold 10%
        multiAlertPage[53] = 85; // nvme wear 85%
        Buffer.BlockCopy(BitConverter.GetBytes(100000000000000000L), 0, multiAlertPage, 176, 8); // overflowing hours
        Buffer.BlockCopy(BitConverter.GetBytes(4UL), 0, multiAlertPage, 48 + 160, 8); // media errors 4
        var multiAlertDisk = new DiskHealthInfo
        {
            DeviceId = "12", FriendlyName = "Multi-Alert NVMe", BusType = "NVMe", MediaType = "SSD",
            WearPercent = 95, TemperatureCelsius = 70
        };
        Require(NvmeHealth.Parse(multiAlertPage, 560, multiAlertDisk) &&
            multiAlertDisk.TelemetryWarnings.Count == 4 &&
            multiAlertDisk.TelemetryWarning.Contains("NVMe 温度数据无效") &&
            multiAlertDisk.TelemetryWarning.Contains("NVMe 可用备用空间 3% 低于阈值 10%") &&
            multiAlertDisk.TelemetryWarning.Contains("NVMe 通电时间异常，已忽略") &&
            multiAlertDisk.TelemetryWarning.Contains("WMI 磨损度已达 95%") &&
            multiAlertDisk.TelemetryWarning.Contains("；") &&
            !multiAlertDisk.TelemetryWarning.Contains("。NVMe"),
            "Simultaneous NVMe/WMI telemetry warnings must all be preserved with clear separators.");
        // Now also trigger WMI wear cross-limit (>= 90% vs 85%) using valid temperature + low spare + bad hours.
        multiAlertPage[49] = 52; multiAlertPage[50] = 1; // 35C valid
        var multiCrossDisk = new DiskHealthInfo
        {
            DeviceId = "13", FriendlyName = "Multi-Cross NVMe", BusType = "NVMe", MediaType = "SSD",
            WearPercent = 95, TemperatureCelsius = 70
        };
        Require(NvmeHealth.Parse(multiAlertPage, 560, multiCrossDisk) &&
            multiCrossDisk.TelemetryWarnings.Count == 4 &&
            multiCrossDisk.TelemetryWarning.Contains("WMI 磨损度已达 95%") &&
            multiCrossDisk.TelemetryWarning.Contains("WMI 温度达到 70°C") &&
            multiCrossDisk.TelemetryWarning.Contains("NVMe 可用备用空间 3% 低于阈值 10%") &&
            multiCrossDisk.TelemetryWarning.Contains("NVMe 通电时间异常，已忽略"),
            "All four concurrent NVMe/WMI threshold and telemetry warnings must accumulate without overwrite or string gluing.");
        DiskHealthMonitor.Evaluate(multiCrossDisk);
        Require(multiCrossDisk.Level == DiskHealthLevel.Warning &&
            multiCrossDisk.RiskReasons.Count == 5 &&
            multiCrossDisk.RiskReasons.Any(r => r.Contains("介质与数据完整性错误") && r.Contains("4")),
            "Evaluate must expose every concurrent warning reason individually.");
        multiCrossDisk.NvmeWarning = 4;
        DiskHealthMonitor.Evaluate(multiCrossDisk);
        Require(multiCrossDisk.Level == DiskHealthLevel.Critical &&
            multiCrossDisk.RiskReasons.Any(r => r.Contains("NVMe 关键警告标志 0x04")) &&
            multiCrossDisk.RiskReasons.Any(r => r.Contains("NVMe 可用备用空间 3%")) &&
            multiCrossDisk.RiskReasons.Any(r => r.Contains("介质与数据完整性错误")),
            "Critical SMART alert must preserve concurrent warning reasons alongside critical failures.");

        // Pagefile WMI/registry unified evidence, deduplication, overflow, and ?: semantics checks.
        PagingEvidenceChecks();
        var mediaPage = new byte[560];
        mediaPage[0] = mediaPage[4] = 48;
        mediaPage[8] = 3;
        mediaPage[12] = mediaPage[16] = 2;
        mediaPage[24] = 40;
        mediaPage[29] = 2;
        mediaPage[49] = 57;
        mediaPage[50] = 1; // 313K = 40C
        mediaPage[51] = 100;
        mediaPage[53] = 5;
        Buffer.BlockCopy(BitConverter.GetBytes(9UL), 0, mediaPage, 48 + 160, 8);
        var mediaDisk = new DiskHealthInfo { DeviceId = "8", FriendlyName = "MediaError NVMe", BusType = "NVMe", MediaType = "SSD" };
        Require(NvmeHealth.Parse(mediaPage, 560, mediaDisk) && mediaDisk.MediaErrors == 9 && mediaDisk.MediaErrorsDisplay == "9",
            "NVMe MediaErrors=9 at byte offset 160..175 must be decoded accurately.");
        DiskHealthMonitor.Evaluate(mediaDisk);
        Require(mediaDisk.Level == DiskHealthLevel.Warning &&
            mediaDisk.RiskReasons.Any(r => r.Contains("介质与数据完整性错误") && r.Contains("9")),
            "Non-zero MediaErrors must elevate health level to Warning (not Critical).");
        Buffer.BlockCopy(BitConverter.GetBytes(1UL), 0, mediaPage, 48 + 168, 8);
        var satMediaDisk = new DiskHealthInfo { BusType = "NVMe" };
        Require(NvmeHealth.Parse(mediaPage, 560, satMediaDisk) && satMediaDisk.MediaErrors == Int64.MaxValue,
            "Non-zero upper 64 bits of MediaErrors must saturate cleanly to Int64.MaxValue.");

        // 4. Invalid 512-byte NVMe logs: zero core telemetry + non-zero trailing reserved bytes, or out-of-range temp/spare -> Unknown.
        var bogusTailPage = new byte[560];
        bogusTailPage[0] = bogusTailPage[4] = 48;
        bogusTailPage[8] = 3;
        bogusTailPage[12] = bogusTailPage[16] = 2;
        bogusTailPage[24] = 40;
        bogusTailPage[29] = 2;
        bogusTailPage[48 + 510] = 0xAA;
        bogusTailPage[48 + 511] = 0x55;
        var bogusDisk = new DiskHealthInfo { DeviceId = "9", FriendlyName = "Bogus Tail NVMe", BusType = "NVMe", MediaType = "SSD" };
        Require(!NvmeHealth.Parse(bogusTailPage, 560, bogusDisk) &&
            !bogusDisk.TemperatureCelsius.HasValue && !bogusDisk.PowerOnHours.HasValue &&
            !bogusDisk.WearPercent.HasValue && !bogusDisk.MediaErrors.HasValue,
            "NVMe log with zeroed telemetry fields and non-zero trailing reserved bytes must be rejected.");
        DiskHealthMonitor.Evaluate(bogusDisk);
        Require(bogusDisk.Level == DiskHealthLevel.Unknown && bogusDisk.DegradedReason.Contains("无法获取有效健康数据"),
            "Rejected NVMe log without other counters must evaluate as Unknown.");

        bogusTailPage[49] = 100; bogusTailPage[50] = 0; bogusTailPage[51] = 100; // 100K out of range
        Require(!NvmeHealth.Parse(bogusTailPage, 560, new DiskHealthInfo()), "Reject below-range NVMe Kelvin temperature (100K).");
        Buffer.BlockCopy(BitConverter.GetBytes((ushort)310), 0, bogusTailPage, 49, 2);
        bogusTailPage[51] = 101; // AvailableSpare > 100
        Require(!NvmeHealth.Parse(bogusTailPage, 560, new DiskHealthInfo()), "Reject out-of-range AvailableSpare (> 100%).");
        var mockReport = new DiskHealthReport
        {
            CheckedAt = new DateTime(2026, 12, 13, 16, 15, 0),
            Notice = "测试提示：<script>&\"safe\""
        };
        mockReport.Disks.Add(new DiskHealthInfo
        {
            DeviceId = "0", FriendlyName = "Samsung SSD 980", BusType = "NVMe", MediaType = "SSD",
            SizeBytes = 1000L << 30, PhysicalHealthStatus = 0, PredictFailure = false,
            TemperatureCelsius = 38, PowerOnHours = 1200, WearPercent = 8,
            ReadErrorsTotal = 0, WriteErrorsTotal = 0, HasReliabilityCounter = true
        });
        mockReport.Disks.Add(new DiskHealthInfo
        {
            DeviceId = "1", FriendlyName = "Hot Worn SSD", BusType = "NVMe", MediaType = "SSD",
            SizeBytes = 500L << 30, PhysicalHealthStatus = 0,
            TemperatureCelsius = 68, PowerOnHours = 8000, WearPercent = 92,
            ReadErrorsTotal = 0, WriteErrorsTotal = 0, HasReliabilityCounter = true
        });
        mockReport.Disks.Add(new DiskHealthInfo
        {
            DeviceId = "2", FriendlyName = "ReadError HDD", BusType = "SATA", MediaType = "HDD",
            SizeBytes = 2000L << 30, PhysicalHealthStatus = 0,
            TemperatureCelsius = 41, ReadErrorsTotal = 3, WriteErrorsTotal = 0, HasReliabilityCounter = true
        });
        mockReport.Disks.Add(new DiskHealthInfo
        {
            DeviceId = "3", FriendlyName = "Failing <Disk> & Test", BusType = "SATA", MediaType = "HDD",
            SizeBytes = 1000L << 30, PhysicalHealthStatus = 0, PredictFailure = true,
            TemperatureCelsius = 44, HasReliabilityCounter = true
        });
        mockReport.Disks.Add(new DiskHealthInfo
        {
            DeviceId = "4", FriendlyName = "USB Enclosure Drive", BusType = "USB", MediaType = "未知",
            SizeBytes = 512L << 30, PhysicalHealthStatus = 0, HasReliabilityCounter = false,
            DegradedReason = "权限不足或 USB 外置盒不支持 SMART 计数器"
        });
        mockReport.Disks.Add(new DiskHealthInfo
        {
            DeviceId = "5", FriendlyName = "VM Empty Counter Drive", BusType = "SCSI", MediaType = "未知",
            SizeBytes = 256L << 30, PhysicalHealthStatus = 0, HasReliabilityCounter = true,
            PredictFailure = null
        });

        var evaluated = DiskHealthMonitor.Inspect(CancellationToken.None, new FakeDiskHealthProvider(mockReport));
        Require(evaluated.Disks[0].Level == DiskHealthLevel.Healthy && evaluated.Disks[0].StatusLabel == "健康" &&
            evaluated.Disks[0].TemperatureDisplay == "38 °C" && evaluated.Disks[0].WearDisplay == "8%",
            "Healthy NVMe SSD with normal telemetry must evaluate as Healthy.");
        Require(evaluated.Disks[1].Level == DiskHealthLevel.Warning && evaluated.Disks[1].StatusLabel == "警告" &&
            evaluated.Disks[1].RiskReasons.Any(r => r.Contains("68 °C")) &&
            evaluated.Disks[1].RiskReasons.Any(r => r.Contains("92%")),
            "High temperature (>= 65C) and high wear (>= 90%) must evaluate as Warning with explicit reasons.");
        Require(evaluated.Disks[2].Level == DiskHealthLevel.Warning &&
            evaluated.Disks[2].RiskReasons.Any(r => r.Contains("读取错误")),
            "Non-zero read errors must elevate disk to Warning.");
        Require(evaluated.Disks[3].Level == DiskHealthLevel.Critical && evaluated.Disks[3].StatusLabel == "异常" &&
            evaluated.Disks[3].Advice.Contains("备份"),
            "PredictFailure == true must evaluate as Critical with urgent backup advice.");
        Require(evaluated.Disks[4].Level == DiskHealthLevel.Unknown && evaluated.Disks[4].StatusLabel == "未知" &&
            evaluated.Disks[4].DegradedReason.Contains("USB"),
            "Degraded drive without SMART counters must evaluate as Unknown and never misreport Healthy.");
        Require(evaluated.Disks[5].Level == DiskHealthLevel.Unknown && evaluated.Disks[5].StatusLabel == "未知",
            "Empty counter object with all null metrics must evaluate as Unknown instead of Healthy.");

        var tempOnlyNull = new DiskHealthInfo
        {
            DeviceId = "10", FriendlyName = "Temp Only NullHealth", BusType = "SATA", MediaType = "SSD",
            TemperatureCelsius = 38, HasReliabilityCounter = true
        };
        DiskHealthMonitor.Evaluate(tempOnlyNull);
        Require(tempOnlyNull.Level == DiskHealthLevel.Unknown &&
            tempOnlyNull.DegradedReason.Contains("已读取温度（38°C），缺少其他健康信号，整体健康未知"),
            "Disk with only temperature and missing PhysicalHealthStatus/PredictFailure must evaluate as Unknown.");

        var tempOnlyUnknownStatus = new DiskHealthInfo
        {
            DeviceId = "11", FriendlyName = "Temp Only UnknownHealth", BusType = "USB", MediaType = "SSD",
            PhysicalHealthStatus = 5, TemperatureCelsius = 40, HasReliabilityCounter = true
        };
        DiskHealthMonitor.Evaluate(tempOnlyUnknownStatus);
        Require(tempOnlyUnknownStatus.Level == DiskHealthLevel.Unknown &&
            tempOnlyUnknownStatus.DegradedReason.Contains("已读取温度（40°C），缺少其他健康信号，整体健康未知"),
            "Disk with only temperature and Unknown PhysicalHealthStatus (5) must evaluate as Unknown.");

        var canceled = false;
        try { DiskHealthMonitor.Inspect(new CancellationToken(true), new FakeDiskHealthProvider(mockReport)); }
        catch (OperationCanceledException) { canceled = true; }
        Require(canceled, "DiskHealthMonitor must honor cancellation.");

        // Unscanned DiskHealth == null fallback + populated Markdown/HTML export checks.
        var emptyMd = DiagnosticReportExporter.ToMarkdown(new DiagnosticReportData { TargetDrive = @"C:\" });
        var emptyHtml = DiagnosticReportExporter.ToHtml(new DiagnosticReportData { TargetDrive = @"C:\" });
        Require(emptyMd.Contains("## 8. 磁盘健康（SMART）") && emptyMd.Contains("尚未执行磁盘健康（SMART）只读检测") &&
            emptyHtml.Contains("8. 磁盘健康（SMART）") && emptyHtml.Contains("尚未执行磁盘健康（SMART）只读检测"),
            "Unscanned report must annotate missing disk health check clearly.");

        var populatedData = new DiagnosticReportData { TargetDrive = @"C:\", DiskHealth = evaluated };
        populatedData.DiskHealth.Disks.Add(conflictDisk);
        populatedData.DiskHealth.Disks.Add(mediaDisk);
        var md = DiagnosticReportExporter.ToMarkdown(populatedData);
        var html = DiagnosticReportExporter.ToHtml(populatedData);
        Require(md.Contains("Samsung SSD 980") && md.Contains("Hot Worn SSD") && md.Contains("USB Enclosure Drive") &&
            md.Contains("异常") && md.Contains("未知") && md.Contains("38 °C") && md.Contains("92%") &&
            md.Contains("介质错误") && md.Contains("Conflict NVMe SSD") && md.Contains("检测到 WMI 与 NVMe 原始日志数据冲突"),
            "Markdown report must export all disk health summaries, media errors, conflict notes, and risk states.");
        Require(!html.Contains("<script>") && html.Contains("&lt;script&gt;&amp;&quot;safe&quot;") &&
            html.Contains("Failing &lt;Disk&gt; &amp; Test") && html.Contains("Samsung SSD 980") &&
            html.Contains("介质错误") && html.Contains("检测到 WMI 与 NVMe 原始日志数据冲突") &&
            html.Contains("pill-danger") && html.Contains("pill-warn") && html.Contains("pill-neutral"),
            "HTML report must escape special chars in disk health entries and render status badges, media errors, and conflict notes.");

        Console.WriteLine("PASS: disk SMART health monitor evaluates Healthy/Warning/Critical/Unknown degradation and exports report sections.");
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

    private static void AppDataPathsChecks(string testRoot)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(testRoot, "app-data-paths")).FullName;
        var portableDir = Directory.CreateDirectory(Path.Combine(sandbox, "PortableApp")).FullName;
        var markedDir = Directory.CreateDirectory(Path.Combine(sandbox, "InstalledMarkedApp")).FullName;
        File.WriteAllText(Path.Combine(markedDir, AppDataPaths.InstalledMarkerFileName), "");

        var fakeLocalAppData = Path.Combine(sandbox, "Users", "Demo", "AppData", "Local");
        var fakePf = @"C:\Program Files";
        var fakePf86 = @"C:\Program Files (x86)";
        var expectedInstalledData = Path.Combine(fakeLocalAppData, "DiskDesk", "data");

        // 1. Plain directory without installed.marker -> portable mode (<baseDir>\data).
        var portableLoc = AppDataPaths.Resolve(portableDir, fakeLocalAppData, fakePf, fakePf86);
        Require(!portableLoc.IsInstalledMode && portableLoc.ModeLabel == "绿色便携模式" &&
            String.Equals(portableLoc.DataDirectory, Path.Combine(portableDir, "data"), StringComparison.OrdinalIgnoreCase) &&
            String.Equals(AppDataPaths.ResolveDataDirectory(portableDir, fakeLocalAppData, fakePf, fakePf86),
                Path.Combine(portableDir, "data"), StringComparison.OrdinalIgnoreCase),
            "Plain directory without installed.marker must stay in portable mode under <baseDir>\\data.");

        // 2. Directory with installed.marker -> installed mode (%LocalAppData%\DiskDesk\data).
        var markedLoc = AppDataPaths.Resolve(markedDir, fakeLocalAppData, fakePf, fakePf86);
        Require(markedLoc.IsInstalledMode && markedLoc.ModeLabel == "已安装模式" &&
            String.Equals(markedLoc.DataDirectory, expectedInstalledData, StringComparison.OrdinalIgnoreCase) &&
            String.Equals(markedLoc.SnapshotsDirectory, Path.Combine(expectedInstalledData, "snapshots"), StringComparison.OrdinalIgnoreCase),
            "Directory containing installed.marker must route to LocalAppData\\DiskDesk\\data.");

        // 3. Program Files / Program Files (x86) / LocalAppData\Programs -> installed mode even without marker.
        foreach (var installBase in new[]
        {
            @"C:\Program Files\DiskDesk",
            @"C:\Program Files (x86)\DiskDesk",
            Path.Combine(fakeLocalAppData, "Programs", "DiskDesk")
        })
        {
            var loc = AppDataPaths.Resolve(installBase, fakeLocalAppData, fakePf, fakePf86, _ => false);
            Require(loc.IsInstalledMode && String.Equals(loc.DataDirectory, expectedInstalledData, StringComparison.OrdinalIgnoreCase),
                "Managed program location must activate installed mode: " + installBase);
        }

        // 4. Sibling prefix path (e.g. C:\Program Files Extra\DiskDesk) must NOT trigger installed mode.
        var siblingDir = @"C:\Program Files Extra\DiskDesk";
        var siblingLoc = AppDataPaths.Resolve(siblingDir, fakeLocalAppData, fakePf, fakePf86, _ => false);
        Require(!siblingLoc.IsInstalledMode &&
            String.Equals(siblingLoc.DataDirectory, Path.Combine(siblingDir, "data"), StringComparison.OrdinalIgnoreCase),
            "Sibling directory prefix must stay in portable mode.");

        Console.WriteLine("PASS: dual-mode data directory resolves portable vs installed (marker, Program Files, LocalAppData\\Programs) accurately.");
        PortableDataImporterChecks(testRoot);
    }

    private static void PortableDataImporterChecks(string testRoot)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(testRoot, "portable-import-checks")).FullName;
        var oldPortable = Directory.CreateDirectory(Path.Combine(sandbox, "OldPortable")).FullName;
        var oldData = Directory.CreateDirectory(Path.Combine(oldPortable, "data")).FullName;
        var oldSnap = Directory.CreateDirectory(Path.Combine(oldData, "snapshots")).FullName;
        var oldWin32 = Directory.CreateDirectory(Path.Combine(oldData, "win32-migrations")).FullName;
        var oldDev = Directory.CreateDirectory(Path.Combine(oldData, "dev-cache-migrations")).FullName;

        File.WriteAllText(Path.Combine(oldSnap, "s1.json"), "old-s1");
        File.WriteAllText(Path.Combine(oldSnap, "s2.json"), "old-s2");
        File.WriteAllText(Path.Combine(oldWin32, "r1.json"), "{\"Id\":\"r1\"}");
        File.WriteAllText(Path.Combine(oldWin32, "r1.json.cleaned"), "cleaned");
        File.WriteAllText(Path.Combine(oldWin32, "r1.json.lock"), "transient");
        File.WriteAllText(Path.Combine(oldDev, "d1.json"), "{\"Id\":\"d1\"}");
        File.WriteAllText(Path.Combine(oldDev, "d1.json.restored"), "restored");
        File.WriteAllText(Path.Combine(oldData, "cleanup-audit.json"), "{\"SchemaVersion\":1}");

        var installedData = Directory.CreateDirectory(Path.Combine(sandbox, "InstalledData")).FullName;
        var dstSnap = Directory.CreateDirectory(Path.Combine(installedData, "snapshots")).FullName;
        var conflictPath = Path.Combine(dstSnap, "s1.json");
        File.WriteAllText(conflictPath, "existing-keep");

        var broken = Path.Combine(oldWin32, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(broken, "{");
        var imported = PortableDataImporter.Import(oldPortable, installedData);
        Require(!File.Exists(Path.Combine(installedData, "win32-migrations", Path.GetFileName(broken))) &&
            File.Exists(broken), "A malformed receipt must not be published.");
        Require(imported.CopiedFiles == 2 && imported.SkippedConflicts == 1 && imported.SkippedUnsafe == 2 &&
            imported.ImportedItems.Count == 2 && imported.FailedItems.Count == 3 &&
            imported.ConflictItems.Count == 1 && imported.ConflictItems[0] == @"snapshots\s1.json" &&
            File.ReadAllText(conflictPath) == "existing-keep" &&
            File.ReadAllText(Path.Combine(dstSnap, "s2.json")) == "old-s2" &&
            !File.Exists(Path.Combine(installedData, "win32-migrations", "r1.json.cleaned")) &&
            !File.Exists(Path.Combine(installedData, "win32-migrations", "r1.json.lock")) &&
            !File.Exists(Path.Combine(installedData, "dev-cache-migrations", "d1.json.restored")) &&
            File.Exists(Path.Combine(installedData, "cleanup-audit.json")) &&
            File.Exists(Path.Combine(oldSnap, "s2.json")),
            "PortableDataImporter must reject invalid receipts and orphan markers, skip transient locks, preserve existing target conflicts, and leave source intact.");

        var outside = Directory.CreateDirectory(Path.Combine(sandbox, "OutsideTarget")).FullName;
        var linkSrc = Path.Combine(sandbox, "LinkedOldData");
        MigrationJunction.Create(linkSrc, oldData);
        try
        {
            bool linkBlocked = false;
            try { PortableDataImporter.Import(linkSrc, installedData); }
            catch (IOException) { linkBlocked = true; }
            Require(linkBlocked, "PortableDataImporter must reject reparse-point source folders.");
        }
        finally
        {
            if (Directory.Exists(linkSrc)) Directory.Delete(linkSrc);
        }

        bool selfBlocked = false;
        try { PortableDataImporter.Import(installedData, installedData); }
        catch (IOException) { selfBlocked = true; }
        Require(selfBlocked, "PortableDataImporter must reject importing from the same/overlapping data directory.");

        // Partial-failure transparency: one locked file must be reported in FailedItems while remaining files still import.
        var partialSrcRoot = Directory.CreateDirectory(Path.Combine(sandbox, "PartialPortable")).FullName;
        var partialSrcData = Directory.CreateDirectory(Path.Combine(partialSrcRoot, "data")).FullName;
        var partialSrcSnap = Directory.CreateDirectory(Path.Combine(partialSrcData, "snapshots")).FullName;
        var okSnap = Path.Combine(partialSrcSnap, "ok.json");
        var lockedSnap = Path.Combine(partialSrcSnap, "locked.json");
        File.WriteAllText(okSnap, "ok-content");
        File.WriteAllText(lockedSnap, "locked-content");
        var partialDst = Directory.CreateDirectory(Path.Combine(sandbox, "PartialInstalled")).FullName;
        PortableDataImportResult partialResult;
        using (var exclusiveLock = new FileStream(lockedSnap, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            partialResult = PortableDataImporter.Import(partialSrcRoot, partialDst);
        }
        Require(partialResult.CopiedFiles == 1 &&
            partialResult.ImportedItems.Count == 1 && partialResult.ImportedItems[0] == @"snapshots\ok.json" &&
            partialResult.FailedItems.Count == 1 && partialResult.FailedItems[0].Contains("locked.json") &&
            File.ReadAllText(Path.Combine(partialDst, "snapshots", "ok.json")) == "ok-content" &&
            !File.Exists(Path.Combine(partialDst, "snapshots", "locked.json")),
            "PortableDataImporter must surface locked files in FailedItems while completing all readable items.");

        // v1.3.5: case-insensitive marker matching + conflicted receipt companion marker counted as conflict (not SkippedUnsafe) + ancestor junction check.
        var caseSrcRoot = Directory.CreateDirectory(Path.Combine(sandbox, "CasePortable")).FullName;
        var caseSrcData = Directory.CreateDirectory(Path.Combine(caseSrcRoot, "data")).FullName;
        var caseSrcWin32 = Directory.CreateDirectory(Path.Combine(caseSrcData, "win32-migrations")).FullName;
        var caseDstData = Directory.CreateDirectory(Path.Combine(sandbox, "CaseInstalled")).FullName;
        var caseDstWin32 = Directory.CreateDirectory(Path.Combine(caseDstData, "win32-migrations")).FullName;

        var localApps = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var hexKey = new string('A', 48);
        Func<Guid, string, string, string> buildWin32ReceiptJson = (id, srcName, dstName) =>
            "{" +
            "\"Id\":\"" + id.ToString("D") + "\"," +
            "\"AppKey\":\"CurrentUser|TestApp\"," +
            "\"Fingerprint\":\"fp\"," +
            "\"Version\":\"1.0\"," +
            "\"Publisher\":\"Test\"," +
            "\"Name\":\"" + srcName + "\"," +
            "\"Source\":\"" + Path.Combine(localApps, srcName).Replace("\\", "\\\\") + "\"," +
            "\"Destination\":\"" + Path.Combine(sandbox, dstName).Replace("\\", "\\\\") + "\"," +
            "\"SourceKey\":\"" + hexKey + "\"," +
            "\"DestinationKey\":\"" + hexKey + "\"," +
            "\"LinkKey\":\"" + hexKey + "\"," +
            "\"CleanupStarted\":false," +
            "\"Status\":\"Done\"," +
            "\"CanRollback\":true," +
            "\"CanClean\":false" +
            "}";

        var guidA = Guid.NewGuid();
        var guidB = Guid.NewGuid();
        File.WriteAllText(Path.Combine(caseSrcWin32, guidA.ToString("N") + ".json"),
            buildWin32ReceiptJson(guidA, "DiskDeskCaseImportA", "ImportDstA"));
        File.WriteAllText(Path.Combine(caseSrcWin32, guidA.ToString("N") + ".JSON.cleaned"), "cleaned");

        var receiptBJson = buildWin32ReceiptJson(guidB, "DiskDeskCaseImportB", "ImportDstB");
        File.WriteAllText(Path.Combine(caseSrcWin32, guidB.ToString("N") + ".json"), receiptBJson);
        File.WriteAllText(Path.Combine(caseSrcWin32, guidB.ToString("N") + ".json.cleaned"), "cleaned");
        File.WriteAllText(Path.Combine(caseDstWin32, guidB.ToString("N") + ".json"), receiptBJson);

        var caseResult = PortableDataImporter.Import(caseSrcRoot, caseDstData);
        Require(caseResult.CopiedFiles == 1 && caseResult.SkippedConflicts == 3 && caseResult.SkippedUnsafe == 0 &&
            caseResult.FailedItems.Count == 0 &&
            File.Exists(Path.Combine(caseDstWin32, guidA.ToString("N") + ".json")) &&
            !File.Exists(Path.Combine(caseDstWin32, guidA.ToString("N") + ".JSON.cleaned")) &&
            caseResult.ConflictItems.Any(x => String.Equals(x, @"win32-migrations\" + guidB.ToString("N") + ".json", StringComparison.OrdinalIgnoreCase)) &&
            caseResult.ConflictItems.Any(x => String.Equals(x, @"win32-migrations\" + guidB.ToString("N") + ".json.cleaned", StringComparison.OrdinalIgnoreCase)),
            "Case variants must not bypass current-state validation of a new receipt marker.");

        var ancestorReal = Directory.CreateDirectory(Path.Combine(sandbox, "AncestorReal")).FullName;
        Directory.CreateDirectory(Path.Combine(ancestorReal, "snapshots"));
        var ancestorLink = Path.Combine(sandbox, "AncestorJunction");
        MigrationJunction.Create(ancestorLink, ancestorReal);
        try
        {
            bool ancestorBlocked = false;
            try { PortableDataImporter.Import(Path.Combine(ancestorLink, "snapshots"), installedData); }
            catch (IOException) { ancestorBlocked = true; }
            Require(ancestorBlocked, "PortableDataImporter must reject source paths traversing an ancestor reparse point.");
        }
        finally
        {
            if (Directory.Exists(ancestorLink)) Directory.Delete(ancestorLink);
        }

        Console.WriteLine("PASS: safe portable data importer preserves conflicts, reports partial failures, skips unsafe items, and blocks reparse/self sources.");
    }

    private static void PagingEvidenceChecks()
    {
        var cPaths = new[] { @"C:\" };
        var dPaths = new[] { @"D:\" };

        // 1. WMI empty setting must still fall back to registry PagingFiles.
        var wmiEmptyRegC = DiskLayout.EvaluatePagingEvidence(
            false, new PagingRawRecord[0],
            false, new PagingRawRecord[0],
            new[] { @"C:\pagefile.sys 4096 8192" }, cPaths);
        Require(wmiEmptyRegC.Active == false && wmiEmptyRegC.Configured == true &&
            wmiEmptyRegC.ConfiguredInitialBytes == 4096L * 1048576L && !wmiEmptyRegC.Allocated.HasValue,
            "Empty WMI PageFileSetting must fall back to registry and keep ConfiguredInitialBytes separate from Allocated.");

        var wmiEmptyRegOther = DiskLayout.EvaluatePagingEvidence(
            false, new PagingRawRecord[0],
            false, new PagingRawRecord[0],
            new[] { @"C:\pagefile.sys 4096 8192" }, dPaths);
        Require(wmiEmptyRegOther.Active == false && wmiEmptyRegOther.Configured == false && wmiEmptyRegOther.Present == false,
            "Empty WMI + explicit other-volume registry config must yield Configured == false.");

        // 2. WMI vs Registry conflict must remain Fail-Closed (null).
        var conflictPaging = DiskLayout.EvaluatePagingEvidence(
            false, new PagingRawRecord[0],
            false, new[] { new PagingRawRecord { Name = @"D:\pagefile.sys", SizeRaw = 2048 } },
            new[] { @"C:\pagefile.sys 4096 8192" }, cPaths);
        Require(conflictPaging.Configured == null && conflictPaging.Present == null,
            "Disagreement between WMI setting and registry PagingFiles must stay unknown (null) for PartitionResize safety.");

        // 3. Quoted path, unmatched quote, invalid text, non-pagefile path, and ?: auto-managed.
        Require(DiskLayout.PageFileOnVolume("\"C:\\pagefile.sys\"", cPaths) &&
            !DiskLayout.PageFileOnVolume("\"C:\\pagefile.sys", cPaths) &&
            !DiskLayout.PageFileOnVolume(@"C:\temp.txt", cPaths) &&
            !DiskLayout.PageFileOnVolume(@"?:\pagefile.sys", cPaths),
            "PageFileOnVolume must accept paired quotes, reject unmatched quotes, reject non-pagefile paths like C:\\temp.txt, and never match ?:\\pagefile.sys.");

        Require(DiskLayout.ParseConfiguredPagingFromRegistryValues(new[] { "\"C:\\pagefile.sys\" 2048 4096" }, cPaths) == true &&
            DiskLayout.ParseConfiguredPagingFromRegistryValues(new[] { "\"C:\\pagefile.sys 2048 4096" }, cPaths) == null &&
            DiskLayout.ParseConfiguredPagingFromRegistryValues(new[] { "garbage unparseable line" }, cPaths) == null &&
            DiskLayout.ParseConfiguredPagingFromRegistryValues(new[] { @"C:\temp.txt 100 200" }, cPaths) == null &&
            DiskLayout.ParseConfiguredPagingFromRegistryValues(new[] { @"?:\pagefile.sys" }, cPaths) == null,
            "Registry parser must handle paired quotes and return null on unmatched quotes, garbage lines, non-pagefile files, and ?:\\pagefile.sys.");

        // 4. Duplicate WMI usage records deduplicated; InitialSize never treated as Allocated; oversized MB overflow guarded.
        var dedupPaging = DiskLayout.EvaluatePagingEvidence(
            false,
            new[]
            {
                new PagingRawRecord { Name = @"C:\pagefile.sys", SizeRaw = 1024 },
                new PagingRawRecord { Name = "\"c:/pagefile.sys\"", SizeRaw = 1024 }
            },
            false,
            new[]
            {
                new PagingRawRecord { Name = @"C:\pagefile.sys", SizeRaw = 2048 }
            },
            new[] { @"C:\pagefile.sys 2048 4096" },
            cPaths);
        Require(dedupPaging.Active == true && dedupPaging.Allocated == 1024L * 1048576L &&
            dedupPaging.Configured == true && dedupPaging.ConfiguredInitialBytes == 2048L * 1048576L,
            "Duplicate WMI usage rows for the same path must deduplicate without doubling Allocated.");

        long overflowMb = (Int64.MaxValue / 1048576L) + 1L;
        var overflowPaging = DiskLayout.EvaluatePagingEvidence(
            false,
            new[] { new PagingRawRecord { Name = @"C:\pagefile.sys", SizeRaw = overflowMb } },
            false,
            new[] { new PagingRawRecord { Name = @"C:\pagefile.sys", SizeRaw = 4096 } },
            new[] { @"C:\pagefile.sys 4096 8192" },
            cPaths);
        Require(overflowPaging.Active == true && !overflowPaging.Allocated.HasValue &&
            overflowPaging.ConfiguredInitialBytes == 4096L * 1048576L,
            "Overflowing WMI AllocatedBaseSize must degrade Allocated to null instead of overflowing or substituting InitialSize.");

        Require(DiskLayout.ParseConfiguredPagingFromRegistryValues(new[] { @"C:\pagefile.sys " + overflowMb + " " + overflowMb }, cPaths) == null,
            "Overflowing registry megabyte values must safely return null.");

        // 5. SpaceDiagnostics fallback never assigns ?:\pagefile.sys to C:\ and separates InitialSize from AllocatedBytes.
        var autoDiag = SpaceDiagnostics.ResolvePageFileFallback(@"C:\pagefile.sys", null, null, new[] { @"?:\pagefile.sys" });
        Require(!autoDiag.FoundOnVolume && autoDiag.AutoManagedUnknownVolume && !autoDiag.AllocatedBytes.HasValue,
            "Auto-managed ?:\\pagefile.sys must not be attributed to C:\\ in SpaceDiagnostics.");

        var initOnlyDiag = SpaceDiagnostics.ResolvePageFileFallback(
            @"C:\pagefile.sys",
            new PagingRawRecord[0],
            new[] { new PagingRawRecord { Name = @"C:\pagefile.sys", SizeRaw = 4096 } },
            new[] { @"C:\pagefile.sys 4096 8192" });
        Require(initOnlyDiag.FoundOnVolume && !initOnlyDiag.AllocatedBytes.HasValue &&
            initOnlyDiag.ConfiguredInitialBytes == 4096L * 1048576L,
            "InitialSize alone must populate ConfiguredInitialBytes without fabricating AllocatedBytes.");

        Console.WriteLine("PASS: unified pagefile parsing, deduplication, overflow protection, and ?: auto-managed semantics.");
    }

    private static void P1ReadOnlyChecks()
    {
        // BUG-08: Out-of-range NVMe AvailableSpare (101 / 255) must NOT discard independent valid high-temperature or conflict alerts.
        byte[] spareValues = new byte[] { 101, 255 };
        int[] tempsC = new int[] { 64, 65, 70 };
        foreach (byte badSpare in spareValues)
        {
            foreach (int nvmeC in tempsC)
            {
                var page = new byte[560];
                page[0] = page[4] = 48;
                page[8] = 3;
                page[12] = page[16] = 2;
                page[24] = 40;
                page[29] = 2;
                ushort kelvin = (ushort)(nvmeC + 273);
                Buffer.BlockCopy(BitConverter.GetBytes(kelvin), 0, page, 49, 2);
                page[51] = badSpare; // invalid spare > 100
                page[52] = 10;
                page[53] = 5;
                Buffer.BlockCopy(BitConverter.GetBytes(500UL), 0, page, 48 + 128, 8);

                var disk = new DiskHealthInfo
                {
                    DeviceId = "0",
                    FriendlyName = "NVMe Test",
                    BusType = "NVMe",
                    MediaType = "SSD",
                    TemperatureCelsius = 35,
                    PhysicalHealthStatus = 0
                };
                Require(NvmeHealth.Parse(page, 560, disk),
                    "BUG-08: Valid NVMe temperature (" + nvmeC + "°C) with bad spare (" + badSpare + ") must still parse.");
                DiskHealthMonitor.Evaluate(disk);
                Require(disk.Level == DiskHealthLevel.Warning &&
                    disk.TemperatureCelsius == nvmeC &&
                    !String.IsNullOrEmpty(disk.DataSourceNote) &&
                    disk.DataSourceNote.Contains("35°C") &&
                    disk.DataSourceNote.Contains(nvmeC + "°C") &&
                    disk.TelemetryWarning.Contains("备用空间"),
                    "BUG-08: Bad spare (" + badSpare + ") + NVMe " + nvmeC + "°C vs WMI 35°C must evaluate Warning and preserve conflict note.");
            }
        }
        Console.WriteLine("PASS: BUG-08 invalid NVMe spare (101/255) preserves valid high-temperature warnings and WMI conflicts.");

        // BUG-09: Redact non-standard custom user profile directories including 8.3 short aliases, spaces, mixed case/slashes, and snapshot app paths.
        var customOpts = new DiagnosticExportOptions
        {
            RedactUserPaths = true,
            UserProfileOverride = @"R:\Profiles\AliceWander"
        };
        var customSample = @"R:\Profiles\AliceWander\docs\a.txt | r:/profiles/ALICEW~1/bin/x.exe | R:\Profiles\alicew~2\cache";
        var customRedacted = DiagnosticReportExporter.RedactText(customSample, customOpts);
        Require(customRedacted.IndexOf("AliceWander", StringComparison.OrdinalIgnoreCase) < 0 &&
            customRedacted.IndexOf("ALICEW~1", StringComparison.OrdinalIgnoreCase) < 0 &&
            customRedacted.IndexOf("alicew~2", StringComparison.OrdinalIgnoreCase) < 0,
            "BUG-09: Custom profile and 8.3 short aliases must be redacted regardless of case or slash direction.");

        var spacedOpts = new DiagnosticExportOptions
        {
            RedactUserPaths = true,
            UserProfileOverride = @"D:\Custom Profiles\Alice Wander"
        };
        var spacedSample = @"D:\Custom Profiles\Alice Wander\App\tool.exe | d:/CUSTOM~1/ALICEW~1/app.exe | C:\Users\ALICEW~1\file.log | C:\Users\Alice Wander\file.log";
        var spacedRedacted = DiagnosticReportExporter.RedactText(spacedSample, spacedOpts);
        Require(spacedRedacted.IndexOf("Alice Wander", StringComparison.OrdinalIgnoreCase) < 0 &&
            spacedRedacted.IndexOf("ALICEW~1", StringComparison.OrdinalIgnoreCase) < 0,
            "BUG-09: Spaced custom parent/leaf and short aliases must be redacted.");

        // Legacy snapshot install location leakage check across both Markdown and HTML exports.
        var snapBefore = new Snapshot
        {
            CapturedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Windows = "Windows 11",
            Apps = { new InstalledApp { Key = "CurrentUser|Registry64|old-app", Name = "OldApp", Version = "1.0", Location = @"R:\Profiles\ALICEW~1\App\app.exe" } }
        };
        var snapAfter = new Snapshot
        {
            CapturedAt = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc),
            Windows = "Windows 11"
        };
        var reportData = new DiagnosticReportData
        {
            TargetDrive = @"R:\",
            SnapshotBefore = snapBefore,
            SnapshotAfter = snapAfter,
            SnapshotDiff = SnapshotStore.CompareDetailed(snapBefore, snapAfter)
        };
        reportData.Scan = new ScanResult
        {
            Root = @"R:\Profiles\ALICEW~1",
            Mode = "快速扫描",
            LargeFiles = { new SizeRow { Name = "dump.bin", Path = @"R:\Profiles\ALICEW~1\App\app.exe", Bytes = 1024 } }
        };
        var md = DiagnosticReportExporter.ToMarkdown(reportData, customOpts);
        var html = DiagnosticReportExporter.ToHtml(reportData, customOpts);
        Require(md.IndexOf("ALICEW~1", StringComparison.OrdinalIgnoreCase) < 0 &&
            md.IndexOf("AliceWander", StringComparison.OrdinalIgnoreCase) < 0 &&
            html.IndexOf("ALICEW~1", StringComparison.OrdinalIgnoreCase) < 0 &&
            html.IndexOf("AliceWander", StringComparison.OrdinalIgnoreCase) < 0,
            "BUG-09: Markdown and HTML reports must redact custom profile short aliases in scan and snapshot paths.");
        Console.WriteLine("PASS: BUG-09 diagnostic redaction covers standard, custom, spaced, mixed-case/slash, and 8.3 short profile aliases.");
    }

    private static void P2ReadOnlyChecks(string testRoot)
    {
        // BUG-11: Stale scan result must never be reused by SnapshotStore or Inventory.Capture.
        var freshScan = new ScanResult
        {
            Root = @"C:\",
            Mode = "快速扫描",
            Tree = new DirectoryNode { Name = @"C:\", Path = @"C:\", TotalBytes = 50L * 1024 * 1024, TotalFileCount = 10 }
        };
        Require(SnapshotStore.CanReuseScan(freshScan, @"C:\"), "BUG-11: Fresh scan must be reusable.");
        freshScan.Stale = true;
        Require(!SnapshotStore.CanReuseScan(freshScan, @"C:\"), "BUG-11: Stale scan must NOT be reusable.");
        Console.WriteLine("PASS: BUG-11 stale scan tree is excluded from snapshot reuse.");

        // BUG-12: SnapshotStore.Load rejects negative counts/sizes; CompareDetailed diff & sort are overflow-safe.
        var negDir = Directory.CreateDirectory(Path.Combine(testRoot, "p2-neg-snapshots")).FullName;
        var negStore = new SnapshotStore(negDir);
        var negSamples = new[]
        {
            new Snapshot { MemoryBytes = -1 },
            new Snapshot { Volumes = { new VolumeInfo { Root = @"C:\", Total = -1, Free = 10 } } },
            new Snapshot { Volumes = { new VolumeInfo { Root = @"C:\", Total = 100, Free = -5 } } },
            new Snapshot { Disks = { new PhysicalDisk { Index = 0, Bytes = -10 } } },
            new Snapshot { Disks = { new PhysicalDisk { Index = 0, Bytes = 100, Partitions = { new PartitionInfo { Index = 1, Bytes = -1 } } } } },
            new Snapshot { Disks = { new PhysicalDisk { Index = 0, Bytes = 100, Partitions = { new PartitionInfo { Index = 1, Offset = -1, Bytes = 10 } } } } },
            new Snapshot { Directories = new System.Collections.Generic.List<DirectorySummary> { new DirectorySummary { Path = @"C:\A", Bytes = -1, FileCount = 1, Depth = 1 } } },
            new Snapshot { Directories = new System.Collections.Generic.List<DirectorySummary> { new DirectorySummary { Path = @"C:\A", Bytes = 100, FileCount = -2, Depth = 1 } } },
            new Snapshot { Directories = new System.Collections.Generic.List<DirectorySummary> { new DirectorySummary { Path = @"C:\A", Bytes = 100, FileCount = 1, Depth = -1 } } }
        };
        for (int s = 0; s < negSamples.Length; s++)
        {
            negSamples[s].CapturedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var badFile = Path.Combine(negDir, "bad-" + s + ".json");
            using (var stream = new FileStream(badFile, FileMode.Create, FileAccess.Write, FileShare.None))
                new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(Snapshot)).WriteObject(stream, negSamples[s]);
            bool rejected = false;
            try { negStore.Load(badFile); }
            catch (InvalidDataException) { rejected = true; }
            Require(rejected, "BUG-12: Negative snapshot sample #" + s + " must be rejected on Load.");
        }

        var extremeBefore = new Snapshot
        {
            DirectoryRoot = @"C:\",
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"C:\MaxSurge", Bytes = long.MinValue, FileCount = 1, Depth = 1 },
                new DirectorySummary { Path = @"C:\SmallSurge", Bytes = 10, FileCount = 1, Depth = 1 },
                new DirectorySummary { Path = @"C:\MaxShrink", Bytes = long.MaxValue, FileCount = 1, Depth = 1 },
                new DirectorySummary { Path = @"C:\SmallShrink", Bytes = 500, FileCount = 1, Depth = 1 }
            }
        };
        var extremeAfter = new Snapshot
        {
            DirectoryRoot = @"C:\",
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"C:\MaxSurge", Bytes = long.MaxValue, FileCount = 1, Depth = 1 },
                new DirectorySummary { Path = @"C:\SmallSurge", Bytes = 100, FileCount = 1, Depth = 1 },
                new DirectorySummary { Path = @"C:\MaxShrink", Bytes = long.MinValue, FileCount = 1, Depth = 1 },
                new DirectorySummary { Path = @"C:\SmallShrink", Bytes = 100, FileCount = 1, Depth = 1 }
            }
        };
        var extremeDiff = SnapshotStore.CompareDetailed(extremeBefore, extremeAfter);
        var originalCulture = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            foreach (var cultureName in new[] { "zh-CN", "en-US", "de-DE", "fr-FR" })
            {
                var culture = System.Globalization.CultureInfo.GetCultureInfo(cultureName);
                System.Threading.Thread.CurrentThread.CurrentCulture = culture;
                string expectedExact = ulong.MaxValue.ToString("N0", culture);
                Require(extremeDiff.SurgingDirectories.Count == 2 &&
                    extremeDiff.SurgingDirectories[0].Path == @"C:\MaxSurge" &&
                    extremeDiff.SurgingDirectories[0].DeltaMagnitude == ulong.MaxValue &&
                    extremeDiff.SurgingDirectories[0].SignedDelta.StartsWith("+") &&
                    extremeDiff.ShrunkDirectories.Count == 2 &&
                    extremeDiff.ShrunkDirectories[0].Path == @"C:\MaxShrink" &&
                    extremeDiff.ShrunkDirectories[0].DeltaMagnitude == ulong.MaxValue &&
                    extremeDiff.ShrunkDirectories[0].SignedDelta.StartsWith("−") &&
                    extremeDiff.ShrunkDirectories[0].ExactDelta.Contains(expectedExact),
                    "NEW-08/BUG-12: Extreme directory deltas must compute and format cleanly under " + cultureName + ".");
            }
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = originalCulture;
        }
        Console.WriteLine("PASS: BUG-12/NEW-08 negative snapshot fields rejected and extreme deltas are overflow-safe across zh-CN/en-US/de-DE/fr-FR.");

        // BUG-13: Directory path normalization must be consistent for matching and output.
        var normBefore = new Snapshot
        {
            DirectoryRoot = @"C:\",
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"  C:\Temp\Logs  ", Bytes = 20L * 1024 * 1024, FileCount = 3, Depth = 2 }
            }
        };
        var normAfter = new Snapshot
        {
            DirectoryRoot = @"c:/",
            Directories = new System.Collections.Generic.List<DirectorySummary>
            {
                new DirectorySummary { Path = @"c:/temp/logs\\", Bytes = 40L * 1024 * 1024, FileCount = 5, Depth = 2 }
            }
        };
        var normDiff = SnapshotStore.CompareDetailed(normBefore, normAfter);
        Require(normDiff.HasDirectorySummaries &&
            normDiff.AddedLargeDirectories.Count == 0 &&
            normDiff.ExitedLargeDirectories.Count == 0 &&
            normDiff.SurgingDirectories.Count == 1 &&
            normDiff.SurgingDirectories[0].Kind == DirectoryDeltaKind.Matched &&
            normDiff.SurgingDirectories[0].DeltaBytes == 20L * 1024 * 1024,
            "BUG-13: Paths differing only by whitespace, slashes, trailing backslashes, or case must match.");
        Console.WriteLine("PASS: BUG-13 directory path normalization matches consistently across whitespace/slashes/case.");

        // BUG-14: Two-phase app matching must be order-independent and never steal a Key-matched app.
        var k1Old = new InstalledApp { Key = "K1", Name = "SharedName", Publisher = "PubA", Version = "1.0", Location = @"C:\A" };
        var k2Old = new InstalledApp { Key = "K2", Name = "OldName", Publisher = "PubB", Version = "2.0", Location = @"C:\B" };
        var k1New = new InstalledApp { Key = "K1", Name = "SharedName", Publisher = "PubA", Version = "1.1", Location = @"C:\A" };
        var k3New = new InstalledApp { Key = "K3", Name = "SharedName", Publisher = "PubA", Version = "9.0", Location = @"C:\C" };
        var k2NewRenamed = new InstalledApp { Key = "K2", Name = "NewName", Publisher = "PubB", Version = "2.1", Location = @"C:\B" };

        var ord1Before = new Snapshot { Apps = { k1Old, k2Old } };
        var ord1After = new Snapshot { Apps = { k3New, k1New, k2NewRenamed } };
        var ord2Before = new Snapshot { Apps = { k2Old, k1Old } };
        var ord2After = new Snapshot { Apps = { k2NewRenamed, k1New, k3New } };
        var ordDiff1 = SnapshotStore.CompareDetailed(ord1Before, ord1After);
        var ordDiff2 = SnapshotStore.CompareDetailed(ord2Before, ord2After);
        Require(ordDiff1.AppChanges.SequenceEqual(ordDiff2.AppChanges),
            "BUG-14: App matching must be independent of input list order.");
        Require(ordDiff1.AppChanges.Any(c => c.Contains("SharedName 版本") && c.Contains("1.0 → 1.1")) &&
            ordDiff1.AppChanges.Any(c => c == "新增软件 · SharedName") &&
            !ordDiff1.AppChanges.Any(c => c.StartsWith("移除软件")) &&
            ordDiff1.AppChanges.Any(c => c.Contains("K2 软件名称") && c.Contains("OldName → NewName")) &&
            ordDiff1.AppChanges.Any(c => c.Contains("NewName 版本") && c.Contains("2.0 → 2.1")),
            "BUG-14: Phase 1 Key matching must prevent K3 from stealing K1, and same-Key rename must be tracked cleanly.");
        Console.WriteLine("PASS: BUG-14 two-phase app matching is order-independent and preserves Key-matched renames.");

        // BUG-15 & BUG-16: GeneralChanges exported in Markdown & HTML; MdCell escapes '&' safely.
        var genBefore = new Snapshot
        {
            CapturedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Windows = "Windows 11",
            Build = "22631",
            Cpu = "CPU A & B",
            MemoryBytes = 16L * 1024 * 1024 * 1024
        };
        var genAfter = new Snapshot
        {
            CapturedAt = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc),
            Windows = "Windows 11",
            Build = "26100",
            Cpu = "CPU A & B",
            MemoryBytes = 32L * 1024 * 1024 * 1024
        };
        var genDiff = SnapshotStore.CompareDetailed(genBefore, genAfter);
        Require(genDiff.GeneralChanges.Count >= 2, "BUG-15 fixture must produce GeneralChanges.");
        var p2Report = new DiagnosticReportData
        {
            TargetDrive = @"C:\",
            SnapshotBefore = genBefore,
            SnapshotAfter = genAfter,
            SnapshotDiff = genDiff,
            Scan = new ScanResult
            {
                Root = @"C:\",
                Mode = "快速扫描",
                LargeFiles =
                {
                    new SizeRow { Name = "a&amp;b&#65;`_|\n<x>.log", Path = @"C:\Logs\a&amp;b&#65;`_|\n<x>.log", Bytes = 2048 }
                }
            }
        };
        var exportOpts = new DiagnosticExportOptions { RedactUserPaths = true };
        var p2Md = DiagnosticReportExporter.ToMarkdown(p2Report, exportOpts);
        var p2Html = DiagnosticReportExporter.ToHtml(p2Report, exportOpts);
        Require(p2Md.Contains("### 系统、硬件与分区变化") && p2Md.Contains("Windows 11 22631 → Windows 11 26100") && p2Md.Contains("物理内存") &&
            p2Html.Contains("<h3>系统、硬件与分区变化</h3>") && p2Html.Contains("Windows 11 22631 → Windows 11 26100") && p2Html.Contains("物理内存"),
            "BUG-15: Markdown and HTML reports must export SnapshotDiff.GeneralChanges.");
        Require(p2Md.Contains(@"\&amp;") && p2Md.Contains(@"\&#65;") && p2Md.Contains(@"\`") &&
            p2Md.Contains(@"\_") && p2Md.Contains(@"\|") && p2Md.Contains(@"\<x\>"),
            "BUG-16: MdCell must escape '&', entities, backticks, underscores, pipes, and angle brackets.");
        Console.WriteLine("PASS: BUG-15 GeneralChanges exported in Markdown/HTML and BUG-16 MdCell escapes '&' safely.");

        // NEW-03 / BUG-07: Preserve raw registry IDs (pipe '|' and trailing spaces) and view-aware matching.
        var rawPipeAndSpace = Inventory.MergeApps(new[]
        {
            new Inventory.RawAppRegistration { Hive = "CurrentUser", View = "Registry64", Id = "Foo|Bar", Name = "PipeApp", Publisher = "P", Version = "1.0", Location = @"C:\Pipe" },
            new Inventory.RawAppRegistration { Hive = "CurrentUser", View = "Registry64", Id = "Key0", Name = "SpaceApp0", Publisher = "P", Version = "1.0", Location = @"C:\S0" },
            new Inventory.RawAppRegistration { Hive = "CurrentUser", View = "Registry64", Id = "Key0 ", Name = "SpaceApp1", Publisher = "P", Version = "1.0", Location = @"C:\S1" }
        });
        Require(rawPipeAndSpace.Count == 3 &&
            rawPipeAndSpace.Any(a => a.Key == "CurrentUser|Registry64|Foo|Bar") &&
            rawPipeAndSpace.Any(a => a.Key == "CurrentUser|Registry64|Key0") &&
            rawPipeAndSpace.Any(a => a.Key == "CurrentUser|Registry64|Key0 "),
            "NEW-03: MergeApps must preserve raw registry IDs containing '|' and trailing spaces.");
        Require(Win32MigrationPlan.MatchesAppKey("CurrentUser|Registry64|Foo|Bar", "CurrentUser|Foo|Bar") &&
            !Win32MigrationPlan.MatchesAppKey("CurrentUser|Registry64|Key0 ", "CurrentUser|Key0") &&
            Win32MigrationPlan.MatchesAppKey("CurrentUser|Registry64|Key0 ", "CurrentUser|Key0 ") &&
            !Win32MigrationPlan.MatchesAppKey("CurrentUser|Registry64|Key0", "CurrentUser|Registry32|Key0"),
            "NEW-03: MatchesAppKey must parse explicit view tokens and preserve '|' and trailing spaces.");
        Console.WriteLine("PASS: NEW-03/BUG-07 raw registry IDs with '|' and trailing spaces preserved.");

        // NEW-05: Cross-version 2-part <-> 3-part key matching (order-independent, 0 false add/remove).
        var cvOld1 = new InstalledApp { Key = "LocalMachine|Key0", Name = "SameApp", Publisher = "SamePub", Version = "1.0", Location = @"C:\App1" };
        var cvOld2 = new InstalledApp { Key = "LocalMachine|Key1", Name = "SameApp", Publisher = "SamePub", Version = "2.0", Location = @"C:\App2" };
        var cvNew1 = new InstalledApp { Key = "LocalMachine|Registry64|Key0", Name = "SameApp", Publisher = "SamePub", Version = "1.0", Location = @"C:\App1" };
        var cvNew2 = new InstalledApp { Key = "LocalMachine|Registry64|Key1", Name = "SameApp", Publisher = "SamePub", Version = "2.0", Location = @"C:\App2" };
        var cvDiffA = SnapshotStore.CompareDetailed(
            new Snapshot { Apps = { cvOld1, cvOld2 } },
            new Snapshot { Apps = { cvNew1, cvNew2 } });
        var cvDiffB = SnapshotStore.CompareDetailed(
            new Snapshot { Apps = { cvOld2, cvOld1 } },
            new Snapshot { Apps = { cvNew2, cvNew1 } });
        Require(cvDiffA.AppChanges.Count == 0 && cvDiffB.AppChanges.Count == 0,
            "NEW-05: Cross-version 2-part vs 3-part keys must match uniquely with 0 false changes regardless of order.");
        Console.WriteLine("PASS: NEW-05 cross-version 2-part <-> 3-part snapshot app matching.");

        // BUG-08 remaining branch: AvailableSpare = 0/1/255 + SpareThreshold = 255 + valid temp 64/65/70C + WMI 35C.
        foreach (byte spareVal in new byte[] { 0, 1, 255 })
        foreach (int tempC in new[] { 64, 65, 70 })
        {
            var nvPage = new byte[560];
            nvPage[0] = nvPage[4] = 48;
            nvPage[8] = 3;
            nvPage[12] = nvPage[16] = 2;
            nvPage[24] = 40;
            nvPage[29] = 2;
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)(tempC + 273)), 0, nvPage, 48 + 1, 2);
            nvPage[48 + 3] = spareVal;
            nvPage[48 + 4] = 255;
            var d = new DiskHealthInfo { DeviceId = "1", FriendlyName = "TempTest", BusType = "NVMe", MediaType = "SSD", TemperatureCelsius = 35 };
            Require(NvmeHealth.Parse(nvPage, 560, d),
                "BUG-08: Valid temp " + tempC + "C with spare=" + spareVal + " threshold=255 must not be dropped.");
            DiskHealthMonitor.Evaluate(d);
            Require(d.Level != DiskHealthLevel.Healthy && d.TemperatureCelsius == tempC &&
                d.TelemetryWarnings.Any(w => w.Contains("备用空间")),
                "BUG-08: Temp " + tempC + "C with invalid spare/threshold must never evaluate as Healthy.");
        }
        var allZeroNv = new byte[560];
        allZeroNv[0] = allZeroNv[4] = 48; allZeroNv[8] = 3; allZeroNv[12] = allZeroNv[16] = 2; allZeroNv[24] = 40; allZeroNv[29] = 2;
        Require(!NvmeHealth.Parse(allZeroNv, 560, new DiskHealthInfo()), "BUG-08: All-zero NVMe log must remain rejected.");
        Console.WriteLine("PASS: BUG-08 valid NVMe high temperature preserved with spare=0/1/255 and threshold=255.");

        // NEW-06 / BUG-09: Strict Windows 8.3 short-name regex (dotted names + reject >8-char fake tilde dirs).
        var dotOpts = new DiagnosticExportOptions { RedactUserPaths = true, UserProfileOverride = @"D:\Profiles\Alice.Wander" };
        var dotSample = @"D:\Profiles\Alice.Wander\a.log | D:\Profiles\ALICEW~1\a.log | D:\Profiles\ALICE~1.WAN\a.log | D:\Profiles\ALICEW~123456789\keep.log | D:\Profiles\ALICE~23456789\keep.log";
        var dotRedacted = DiagnosticReportExporter.RedactText(dotSample, dotOpts);
        Require(dotRedacted.Contains(@"D:\Profiles\<USER>\a.log") &&
            dotRedacted.IndexOf("ALICEW~1\\", StringComparison.OrdinalIgnoreCase) < 0 &&
            dotRedacted.IndexOf("ALICE~1.WAN", StringComparison.OrdinalIgnoreCase) < 0 &&
            dotRedacted.Contains(@"D:\Profiles\ALICEW~123456789\keep.log") &&
            dotRedacted.Contains(@"D:\Profiles\ALICE~23456789\keep.log"),
            "NEW-06: Dotted 8.3 alias must be redacted while non-8.3 long tilde dirs remain untouched.");
        var dotReport = new DiagnosticReportData
        {
            TargetDrive = @"D:\",
            Scan = new ScanResult { Root = @"D:\Profiles\ALICE~1.WAN", Mode = "快速扫描", LargeFiles = { new SizeRow { Name = "f.bin", Path = @"D:\Profiles\ALICEW~123456789\f.bin", Bytes = 100 } } }
        };
        var dotMd = DiagnosticReportExporter.ToMarkdown(dotReport, dotOpts);
        var dotHtml = DiagnosticReportExporter.ToHtml(dotReport, dotOpts);
        Require(dotMd.IndexOf("ALICE~1.WAN", StringComparison.OrdinalIgnoreCase) < 0 &&
            dotHtml.IndexOf("ALICE~1.WAN", StringComparison.OrdinalIgnoreCase) < 0 &&
            dotMd.Contains(@"ALICEW~123456789") && dotHtml.Contains(@"ALICEW~123456789"),
            "NEW-06: Markdown and HTML exports must redact dotted 8.3 alias and preserve non-8.3 dirs.");
        Console.WriteLine("PASS: NEW-06/BUG-09 strict Windows 8.3 regex redacts dotted/short names without matching long tilde dirs.");

        // NEW-07: SnapshotLoadWarning rendered cleanly in Markdown and HTML when snapshot load fails.
        var warnReport = new DiagnosticReportData { TargetDrive = @"C:\", SnapshotLoadWarning = "模拟负数快照已跳过" };
        Require(DiagnosticReportExporter.ToMarkdown(warnReport, exportOpts).Contains("模拟负数快照已跳过") &&
            DiagnosticReportExporter.ToHtml(warnReport, exportOpts).Contains("模拟负数快照已跳过"),
            "NEW-07: Report exports must display SnapshotLoadWarning when snapshot comparison degrades.");
        Console.WriteLine("PASS: NEW-07 SnapshotLoadWarning degrades section 7 cleanly in Markdown and HTML.");
    }
}
