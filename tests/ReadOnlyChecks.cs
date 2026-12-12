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

    public static int Main(string[] args)
    {
        try { Run(args[0]); return 0; }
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
        SpaceDiagnosticsChecks(Path.GetDirectoryName(root));
        DirectoryTreeChecks(Path.GetDirectoryName(root));
        Console.WriteLine("PASS: full and quick size totals, junction, stale file preview, cancellation, and snapshot round trip/diff.");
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

        foreach (var dir in new[] { dockerDiskDir, wslPkgDir, npmDir, pnpmDir, pipDir, uvDir, nugetDir, cargoDir, wechatDir, qqDir, appData, commonAppData })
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

        var npmJunction = Path.Combine(npmDir, "linked-outside");
        var dockerJunction = Path.Combine(localAppData, "Docker", "wsl", "linked-vm");
        var wxWorkJunction = Path.Combine(documents, "WXWork");
        MigrationJunction.Create(npmJunction, outside);
        MigrationJunction.Create(dockerJunction, outside);
        MigrationJunction.Create(wxWorkJunction, outside);
        try
        {
            var paths = new SpaceDiagnosticPaths
            {
                SystemDriveRoot = diagRoot,
                UserProfile = userProfile,
                LocalAppData = localAppData,
                AppData = appData,
                CommonAppData = commonAppData,
                Documents = documents,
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

            Require(report.Items.Any(item => item.Path.Equals(dockerVhdx, StringComparison.OrdinalIgnoreCase) && item.Bytes == 200 && item.SuggestedCommand == "wsl --shutdown"),
                "Docker VHDX must be detected with wsl --shutdown guidance.");
            Require(report.Items.Any(item => item.Path.Equals(ubuntuVhdx, StringComparison.OrdinalIgnoreCase) && item.Bytes == 120),
                "WSL2 Packages LocalState VHDX must be detected.");
            Require(!report.Items.Any(item => item.Path.IndexOf("outside.vhdx", StringComparison.OrdinalIgnoreCase) >= 0),
                "VHDX discovery must never follow directory junctions.");

            var npmItems = report.Items.Where(item => item.Path.Equals(npmDir, StringComparison.OrdinalIgnoreCase)).ToArray();
            Require(npmItems.Length == 1 && npmItems[0].Bytes == 150 && npmItems[0].SkippedLinks >= 1,
                "npm cache must be deduplicated, exclude junction targets, and count skipped links.");
            var pipItem = report.Items.Single(item => item.Path.Equals(pipDir, StringComparison.OrdinalIgnoreCase));
            Require(pipItem.Bytes == 80 && pipItem.SkippedLinks >= 1,
                "pip cache must skip offline cloud placeholder files without counting them.");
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
            Require(report.SkippedLinks >= 4, "All encountered junctions and offline placeholders must be counted.");

            var nestedCache = Directory.CreateDirectory(Path.Combine(npmDir, "nested")).FullName;
            File.WriteAllBytes(Path.Combine(nestedCache, "cache.bin"), new byte[19]);
            paths.PipCache = nestedCache;
            var nestedReport = SpaceDiagnostics.Inspect(diagRoot, paths, CancellationToken.None);
            long nestedDelta = nestedReport.TotalBytes - report.TotalBytes;
            paths.PipCache = null;

            for (int i = 0; i < 12; i++)
                File.WriteAllBytes(Path.Combine(dockerDiskDir, "extra-" + i + ".vhdx"), new byte[7]);
            var manyDisks = SpaceDiagnostics.Inspect(diagRoot, paths, CancellationToken.None);
            long diskDelta = manyDisks.TotalBytes - report.TotalBytes - 19;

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
                nonSystem.Items.Any(item => item.Path.Equals(page, StringComparison.OrdinalIgnoreCase)),
                "hiberfil.sys should only be diagnosed on the configured system volume.");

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
            foreach (var link in new[] { npmJunction, dockerJunction, wxWorkJunction })
                if (Directory.Exists(link)) Directory.Delete(link);
            if (File.Exists(offlinePlaceholder))
                File.SetAttributes(offlinePlaceholder, FileAttributes.Normal);
        }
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
        foreach (var dir in new[] { outside, subSmall, deep, beta, empty })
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

        var cloudFile = Path.Combine(alpha, "cloud.bin");
        File.WriteAllBytes(cloudFile, new byte[500]);
        File.SetAttributes(cloudFile, File.GetAttributes(cloudFile) | FileAttributes.Offline);

        var junction = Path.Combine(alpha, "LinkedOutside");
        MigrationJunction.Create(junction, outside);
        try
        {
            var scanner = new DiskScanner();
            var full = scanner.Scan(treeRoot, null, CancellationToken.None, null);
            Require(full.Tree != null && full.Tree.Parent == null, "ScanResult.Tree must provide a root DirectoryNode.");
            Require(full.Tree.SelfBytes == 11 && full.Tree.SelfFileCount == 1,
                "Root node must track direct root files separately.");
            Require(full.Tree.TotalBytes == 211 && full.Tree.TotalFileCount == 8 && full.Tree.SubdirectoryCount == 6,
                "Root node must aggregate recursive bytes, files, and subdirectories while skipping junctions and offline placeholders.");
            Require(full.Rows.Sum(r => r.Bytes) == full.Tree.TotalBytes,
                "Tree total bytes must match existing ScanResult.Rows total.");
            Require(full.LinkCount >= 2, "Junction and offline placeholder must be counted in LinkCount.");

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
                "Nested children under Alpha must be sorted descending and exclude the junction.");

            var subBigNode = alphaNode.Children[0];
            Require(subBigNode.Parent == alphaNode && subBigNode.SelfBytes == 40 && subBigNode.SelfFileCount == 1 &&
                subBigNode.TotalBytes == 125 && subBigNode.TotalFileCount == 3 && subBigNode.SubdirectoryCount == 1,
                "SubBig node must combine direct and Deep totals.");

            var deepNode = subBigNode.Children.Single();
            Require(deepNode.Name == "Deep" && deepNode.Parent == subBigNode && deepNode.SelfBytes == 85 &&
                deepNode.SelfFileCount == 2 && deepNode.TotalBytes == 85 && deepNode.TotalFileCount == 2 &&
                deepNode.SubdirectoryCount == 0 && deepNode.Children.Count == 0,
                "Leaf Deep node must reflect accurate totals and parent chain.");

            var quick = scanner.Scan(treeRoot, new[] { alpha, beta }, CancellationToken.None, null);
            Require(quick.Tree != null && quick.Tree.TotalBytes == 200 && quick.Tree.TotalFileCount == 7 &&
                quick.Tree.Children.Count == 2 && quick.Tree.Children[0].Name == "Alpha" &&
                quick.Tree.Children[0].Children[0].Children[0].Name == "Deep",
                "Quick scan must also build a drillable directory tree for selected folders.");

            Console.WriteLine("PASS: directory tree aggregates nested sizes, file counts, sorting, and skips junctions and cloud placeholders.");
        }
        finally
        {
            if (Directory.Exists(junction)) Directory.Delete(junction);
            if (File.Exists(cloudFile)) File.SetAttributes(cloudFile, FileAttributes.Normal);
        }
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
