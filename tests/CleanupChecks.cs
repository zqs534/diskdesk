using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using DiskDesk;

internal static class CleanupChecks
{
    private static void Require(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    private static string OldFile(string parent, string filename, int length = 128)
    {
        var file = Path.Combine(parent, filename);
        File.WriteAllBytes(file, new byte[length]);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-10));
        return file;
    }

    public static void Main(string[] args)
    {
        var root = args[0];
        DirectorySafetyChecks(root);
        var streams = DuplicateFinder.Scan(Path.Combine(root, "stream-check"), 512, CancellationToken.None,
            null, new DuplicatePathEnvironment { BlockGenericUsersAppData = false });
        Require(streams.ScannedFiles == 2 && streams.Groups.Count == 0, "Named streams must prevent duplicate deletion.");
        FileIdentity observed;
        uint links;
        string why;
        Require(!FileIdentity.TryReadArtifact(Path.Combine(root, "stream-check", "annotated.bin"), out observed, out links, out why)
            && why.Contains("数据流"), "Artifact ADS must be rejected.");
        var adsFile = Path.Combine(root, "stream-check", "annotated.bin");
        long removedBytes;
        Require(FileIdentity.VerifyArtifactUnchanged(adsFile, observed).Contains("数据流") &&
            FileIdentity.DeleteArtifactVerified(adsFile, observed, out removedBytes, () => null).Contains("数据流") &&
            removedBytes == 0 && File.Exists(adsFile), "Dry-run and handle deletion must independently reject ADS.");
        Console.WriteLine("PASS: 01 artifact named stream protection.");
        Console.WriteLine("PASS: duplicate scan excludes files with independent named streams.");
        var guardedEngine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root),
            new[] { new CleanupSource("temp", "Mock", Path.Combine(root, "D3DSCache")) }, false, root, name => false);
        Require(guardedEngine.Prepare(new[] { "temp", GpuShaderCache.Category }, CancellationToken.None).Files.Count == 0,
            "Both GPU and ordinary cleanup must preserve files with named streams.");
        Require(!guardedEngine.Preview(CancellationToken.None).Items.Any(x => x.Id == "temp" || x.Id == GpuShaderCache.Category),
            "Files with additional streams must not inflate the cleanup preview.");
        var guardedDir = Directory.CreateDirectory(Path.Combine(root, "guarded-duplicates")).FullName;
        var active = Directory.CreateDirectory(Path.Combine(guardedDir, "live")).FullName;
        var protectedFile = OldFile(active, "app.dat", 4096);
        OldFile(guardedDir, "other.dat", 4096);
        var policy = new DirectoryProtection();
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };
        var scan = DuplicateFinder.Scan(guardedDir, 512, CancellationToken.None, null, env, () => policy);
        var candidate = scan.Groups.Single().Entries.Single(e => e.Path == protectedFile);
        var removal = DuplicateFinder.Prepare(scan, new[] { candidate });
        var removalForUnverifiable = DuplicateFinder.Prepare(scan, new[] { candidate });
        policy = new DirectoryProtection(new[] { active });
        Require(DuplicateFinder.DryRun(removal, CancellationToken.None).Eligible == 0 &&
            DuplicateFinder.Execute(removal, CancellationToken.None).Deleted == 0 && File.Exists(protectedFile) &&
            DuplicateFinder.Scan(guardedDir, 512, CancellationToken.None, null, env, () => policy).Groups.Count == 0,
            "Duplicate cleanup must skip newly protected directories.");

        policy = DirectoryProtection.Unverifiable("模拟迁移记录被占用，无法核实保护范围");
        bool scanBlocked = false, prepBlocked = false, dryBlocked = false, execBlocked = false;
        try { DuplicateFinder.Scan(guardedDir, 512, CancellationToken.None, null, env, () => policy); }
        catch (IOException) { scanBlocked = true; }
        try { DuplicateFinder.Prepare(scan, new[] { candidate }); }
        catch (IOException) { prepBlocked = true; }
        try { DuplicateFinder.DryRun(removalForUnverifiable, CancellationToken.None); }
        catch (IOException) { dryBlocked = true; }
        try { DuplicateFinder.Execute(removalForUnverifiable, CancellationToken.None); }
        catch (IOException) { execBlocked = true; }
        Require(scanBlocked && prepBlocked && dryBlocked && execBlocked && File.Exists(protectedFile),
            "Unverifiable protection policy must fail-closed across Scan, Prepare, DryRun, and Execute.");
        Console.WriteLine("PASS: named stream cleanup exclusions and migration-aware duplicate scanning and deletion.");
        var picked = new CleanupSource("test1", "Selected", Path.Combine(root, "Selected"));
        var ignored = new CleanupSource("test2", "Unselected", Path.Combine(root, "Unselected"));
        Directory.CreateDirectory(picked.Path);
        Directory.CreateDirectory(ignored.Path);
        var delete = OldFile(picked.Path, "delete.bin", 2 * 1024 * 1024);
        var replace = OldFile(picked.Path, "replace.bin");
        var replaceDate = File.GetLastWriteTimeUtc(replace);
        var locked = OldFile(picked.Path, "locked.bin");
        var modified = OldFile(picked.Path, "modified.bin");
        var uncheckedFile = OldFile(picked.Path, "unchecked.bin");
        var untouched = OldFile(ignored.Path, "untouched.bin");
        var recent = Path.Combine(picked.Path, "newer.bin");
        File.WriteAllText(recent, "young");
        var engine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root), new[] { picked, ignored }, false);
        var plan = engine.Prepare(new[] { picked.Id }, CancellationToken.None);
        Require(plan.Files.Count == 5, "Only the selected category and its eligible files should enter the plan.");
        var actualRoot = Path.GetPathRoot(root);
        var alternateRoot = actualRoot.Equals(@"Z:\", StringComparison.OrdinalIgnoreCase) ? @"Y:\" : @"Z:\";
        var otherEngine = new CleanupEngine(new DiskScanner(), alternateRoot, new[] { picked }, false);
        bool rejected = false;
        try { otherEngine.Execute(plan, CancellationToken.None, null, plan.Files); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected && plan.Files.All(file => File.Exists(file.Path)), "Switching drive engines cannot authorize a previous volume's cleanup plan.");
        Require(File.Exists(delete), "Preview should not delete anything.");
        File.Move(replace, replace + ".old");
        File.WriteAllBytes(replace, new byte[128]);
        File.SetLastWriteTimeUtc(replace, replaceDate);
        File.AppendAllText(modified, "changed");
        var added = OldFile(picked.Path, "added-after-preview.bin");
        var checkFiles = plan.Files.Where(file => file.Path != uncheckedFile && file.Path != locked).ToArray();
        var rehearsal = engine.DryRun(plan, checkFiles, CancellationToken.None);
        Require(rehearsal.Drive == actualRoot.TrimEnd('\\') && rehearsal.Selected == 3 && rehearsal.Eligible == 1 && rehearsal.Skipped == 2
            && rehearsal.EligibleBytes == 2 * 1024 * 1024, "Dry run must count only approved, unchanged files.");
        Require(rehearsal.Details.Count == 2 && new[] { delete, replace, modified, added, uncheckedFile }.All(File.Exists),
            "Dry run must report changes without removing any files or consuming the plan.");
        bool rehearsalCancelled = false;
        try { engine.DryRun(plan, checkFiles, new CancellationToken(true)); }
        catch (OperationCanceledException) { rehearsalCancelled = true; }
        Require(rehearsalCancelled && File.Exists(delete), "Cancellation should leave the approved files and plan intact.");
        CleanupOutcome result;
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = engine.Execute(plan, CancellationToken.None, null, plan.Files.Where(file => file.Path != uncheckedFile));
        Require(result.Deleted == 1 && result.Skipped == 3 && result.DeletedBytes == 2 * 1024 * 1024,
            "Only the originally approved and unchanged file should be counted as deleted.");
        Require(result.FreeBefore.HasValue && result.FreeAfter.HasValue, "Actual volume free space should be measured on both sides.");
        Require(!File.Exists(delete) && new[] { replace, locked, modified, untouched, recent, added, uncheckedFile }.All(File.Exists),
            "Replacement, locked, modified, unselected, recent and newly added files should remain.");
        try
        {
            engine.Execute(plan, CancellationToken.None, null, plan.Files);
            throw new Exception("A cleanup plan must not be usable twice.");
        }
        catch (InvalidOperationException) { }
        var cancelled = engine.Prepare(new[] { ignored.Id }, CancellationToken.None);
        var stopped = engine.Execute(cancelled, new CancellationToken(true), null, cancelled.Files);
        Require(stopped.Cancelled && stopped.Deleted == 0 && File.Exists(untouched), "Cancel should leave pending files alone.");
        BrowserCacheChecks(root);
        ElectronCacheChecks(root);
        GpuShaderCacheChecks(root);
        DuplicateFinderChecks(root);
        BuildArtifactCleanerChecks(root);
        RepoSlimEnhancementChecks(root);
        BuildArtifactV121Checks(root);
        AuditRegressionChecks(root);
        FinalGuardChecks(root);
        Console.WriteLine("PASS: dry run keeps all files, ignores unapproved files, reports changed files, and leaves the plan usable.");
        Console.WriteLine("PASS: immutable selection, no preview writes, replacements, modified/locked files, exact deletion counts, free-space readings, cancellation, plan single use.");
    }

    private static void BrowserCacheChecks(string root)
    {
        var local = Path.Combine(root, "FakeLocalAppData");
        var profile = Path.Combine(local, @"Google\Chrome\User Data\Default");
        var cache = Path.Combine(profile, @"Cache\Cache_Data");
        var edge = Path.Combine(local, @"Microsoft\Edge\User Data\Profile 3\Cache\Cache_Data");
        var invalid = Path.Combine(local, @"Microsoft\Edge\User Data\Profile backup\Cache\Cache_Data");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(edge);
        Directory.CreateDirectory(invalid);
        var current = WriteCacheBlock(cache, 0);
        var changed = WriteCacheBlock(cache, 1);
        var allowedEdge = WriteCacheBlock(edge, 0);
        var foreignProfile = WriteCacheBlock(invalid, 0);
        var outside = WriteCacheBlock(profile, 0);
        var linkTarget = WriteCacheBlock(root, 3);
        var hardLink = Path.Combine(cache, "data_3");
        Require(CreateHardLink(hardLink, linkTarget, IntPtr.Zero), "The fixture should include a hard link to data outside the allowed cache.");
        var spoof = Path.Combine(cache, "data_2");
        var raw = Path.Combine(cache, "f_000001");
        var cookies = Path.Combine(profile, "Cookies");
        foreach (var path in new[] { spoof, raw, cookies }) File.WriteAllText(path, "distinct data, not an identified cache block");
        bool chromeRunning = true;
        var engine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root), new CleanupSource[0], false, local, name => chromeRunning && name == "chrome");
        var preview = engine.Preview(CancellationToken.None);
        var item = preview.Items.Single(entry => entry.Name == "纯缓存");
        Require(!item.Picked && item.Count == 3, "Recognized fresh Chrome and Edge entries should appear in one unchecked cache category.");
        var plan = engine.Prepare(new[] { item.Id }, CancellationToken.None);
        Require(plan.Files.Select(file => file.Path).OrderBy(path => path)
            .SequenceEqual(new[] { current, changed, allowedEdge }.OrderBy(path => path)),
            "The cache plan must exclude unrecognized content and paths even if a candidate name looks plausible.");
        try
        {
            engine.Execute(plan, CancellationToken.None, null, null);
            throw new Exception("Deletion should require an explicit list of checked files.");
        }
        catch (ArgumentNullException) { }
        var reference = plan.Files[0];
        var foreign = new CleanupFile(reference.Source, reference.Name, foreignProfile, reference.Identity, null);
        bool rejected = false;
        try { engine.Execute(plan, CancellationToken.None, null, new[] { foreign }); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "Approval should not be transferable to a different file.");
        rejected = false;
        try { engine.DryRun(plan, new[] { foreign }, CancellationToken.None); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "Rehearsal should also reject approval from outside the plan.");
        var rehearsal = engine.DryRun(plan, plan.Files, CancellationToken.None);
        Require(rehearsal.Eligible == 1 && rehearsal.Skipped == 2 && rehearsal.Details.All(detail => detail.Contains("浏览器正在运行"))
            && new[] { current, changed, allowedEdge }.All(File.Exists), "Dry run should report running browsers and preserve every cache file.");
        var first = engine.Execute(plan, CancellationToken.None, null, plan.Files.Where(file => file.Path == current));
        Require(first.Deleted == 0 && first.Skipped == 1 && File.Exists(current), "Cache of a running browser should be left untouched.");
        chromeRunning = false;
        var secondPlan = engine.Prepare(new[] { item.Id }, CancellationToken.None);
        File.Move(changed, changed + "-old");
        WriteCacheBlock(cache, 1);
        var second = engine.Execute(secondPlan, CancellationToken.None, null, secondPlan.Files.Where(file => file.Path != allowedEdge));
        Require(second.Deleted == 1 && second.Skipped == 1 && !File.Exists(current),
            "Only explicitly approved, still-identical cache files should be deleted.");
        Require(new[] { changed, allowedEdge, foreignProfile, outside, spoof, raw, cookies, hardLink, linkTarget }.All(File.Exists), "User data, unchecked, replaced, linked and unrecognized files must remain.");
        Console.WriteLine("PASS: unchecked cache category, allowlisted directories and headers, running browser, explicit selection and replacement protection.");
    }

    private static void ElectronCacheChecks(string root)
    {
        var roaming = Path.Combine(root, "FakeRoamingAppData");
        var codeRoot = Path.Combine(roaming, "Code");
        var codeCache = Path.Combine(codeRoot, @"Cache\Cache_Data");
        var codeJs = Path.Combine(codeRoot, @"Code Cache\js");
        var codeUser = Path.Combine(codeRoot, "User");
        var discordGpu = Path.Combine(roaming, @"discord\GPUCache");
        var feishuCache = Path.Combine(roaming, @"Feishu\Cache\Cache_Data");
        var larkShellCache = Path.Combine(roaming, @"LarkShell\Cache\Cache_Data");
        var obsidianCache = Path.Combine(roaming, @"obsidian\Cache\Cache_Data");
        var outside = Path.Combine(root, "ElectronOutside");
        foreach (var dir in new[] { codeCache, codeJs, codeUser, discordGpu, feishuCache, larkShellCache, obsidianCache, outside })
            Directory.CreateDirectory(dir);

        var codeData = WriteCacheBlock(codeCache, 0);
        var simpleJs = WriteSimpleCacheEntry(codeJs, "0123456789abcdef_0");
        var discordData = WriteCacheBlock(discordGpu, 1);
        var feishuData = WriteCacheBlock(feishuCache, 2);
        var larkShellData = WriteCacheBlock(larkShellCache, 0);
        var outsideBlock = WriteCacheBlock(outside, 3);
        var hardLink = Path.Combine(codeCache, "data_3");
        Require(CreateHardLink(hardLink, outsideBlock, IntPtr.Zero), "Electron fixture should include a hard link.");
        var fakeCache = Path.Combine(codeCache, "data_1");
        var randomJs = Path.Combine(codeJs, "random.js");
        var userSettings = Path.Combine(codeUser, "settings.json");
        File.WriteAllText(fakeCache, "not a valid cache block");
        File.WriteAllText(randomJs, "console.log('keep');");
        File.WriteAllText(userSettings, "{\"editor.fontSize\":14}");

        var linkedCacheDir = Path.Combine(roaming, @"obsidian\GPUCache");
        MigrationJunction.Create(linkedCacheDir, outside);
        try
        {
            var running = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Code", "Feishu" };
            var engine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root), new CleanupSource[0], false,
                null, proc => running.Contains(proc), roaming);

            var preview = engine.Preview(CancellationToken.None);
            var item = preview.Items.Single(entry => entry.Id == ChromiumCache.ElectronCategory);
            Require(!item.Picked && item.Category == "应用缓存" && item.Count == 5,
                "Electron cache category must aggregate valid caches across supported apps and stay unchecked.");

            var plan = engine.Prepare(new[] { item.Id }, CancellationToken.None);
            Require(plan.Files.Select(file => file.Path).OrderBy(p => p)
                .SequenceEqual(new[] { codeData, simpleJs, discordData, feishuData, larkShellData }.OrderBy(p => p)),
                "Electron plan must exclude User settings, non-cache files, hard links, and junction targets.");

            var dry = engine.DryRun(plan, plan.Files, CancellationToken.None);
            Require(dry.Eligible == 1 && dry.Skipped == 4 &&
                dry.Details.All(d => d.Contains("正在运行")) &&
                new[] { codeData, simpleJs, discordData, feishuData, larkShellData }.All(File.Exists),
                "DryRun must flag running Electron apps without touching files.");

            var blockedRun = engine.Execute(plan, CancellationToken.None, null, new[] { plan.Files.First(f => f.Path == codeData) });
            Require(blockedRun.Deleted == 0 && blockedRun.Skipped == 1 && File.Exists(codeData),
                "Running Electron app must block deletion of its cache.");

            // Only LarkShell process running must still block LarkShell cache deletion.
            running.Clear();
            running.Add("LarkShell");
            var larkPlan = engine.Prepare(new[] { item.Id }, CancellationToken.None);
            var larkBlocked = engine.Execute(larkPlan, CancellationToken.None, null, new[] { larkPlan.Files.First(f => f.Path == larkShellData) });
            Require(larkBlocked.Deleted == 0 && larkBlocked.Skipped == 1 && File.Exists(larkShellData),
                "Running LarkShell process must block LarkShell cache deletion.");

            running.Clear();
            var secondPlan = engine.Prepare(new[] { item.Id }, CancellationToken.None);
            var approved = secondPlan.Files.Where(f => f.Path == codeData || f.Path == simpleJs || f.Path == feishuData || f.Path == larkShellData).ToArray();
            var outcome = engine.Execute(secondPlan, CancellationToken.None, null, approved);
            Require(outcome.Deleted == 4 && outcome.Skipped == 0 &&
                !File.Exists(codeData) && !File.Exists(simpleJs) && !File.Exists(feishuData) && !File.Exists(larkShellData),
                "Closed Electron apps must allow verified cache deletion.");
            Require(new[] { discordData, fakeCache, randomJs, userSettings, hardLink, outsideBlock }.All(File.Exists),
                "Unchecked caches, user settings, non-cache files, hard links, and outside files must remain intact.");
            Console.WriteLine("PASS: Electron caches enforce process checks, magic headers, DryRun, and protect settings/links.");
        }
        finally
        {
            if (Directory.Exists(linkedCacheDir)) Directory.Delete(linkedCacheDir);
        }
    }

    private static void GpuShaderCacheChecks(string root)
    {
        var local = Path.Combine(root, "FakeGpuLocalAppData");
        var d3d = Path.Combine(local, "D3DSCache");
        var nvDx = Path.Combine(local, @"NVIDIA\DXCache");
        var amdDx = Path.Combine(local, @"AMD\DxCache");
        var outside = Path.Combine(root, "GpuOutside");
        foreach (var dir in new[] { d3d, nvDx, amdDx, outside })
            Directory.CreateDirectory(dir);

        var oldD3d = OldFile(d3d, "old.bin", 512);
        var textFile = OldFile(d3d, "report.txt", 512);
        var nestedFile = OldFile(Directory.CreateDirectory(Path.Combine(d3d, "other")).FullName, "nested.bin", 512);
        var lockedD3d = OldFile(d3d, "locked.bin", 256);
        var youngD3d = Path.Combine(d3d, "young.bin");
        File.WriteAllBytes(youngD3d, new byte[128]);
        var oldNv = OldFile(nvDx, "shader.nv", 1024);
        var tamperedAmd = OldFile(amdDx, "amd.bin", 300);
        var outsideShader = OldFile(outside, "outside.bin", 2048);
        var hardLink = Path.Combine(nvDx, "hardlink.nv");
        Require(CreateHardLink(hardLink, outsideShader, IntPtr.Zero), "GPU fixture should include a hard link.");

        var nvGlJunction = Path.Combine(local, @"NVIDIA\GLCache");
        MigrationJunction.Create(nvGlJunction, outside);
        try
        {
            var engine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root), new CleanupSource[0], false,
                local, name => false);
            var preview = engine.Preview(CancellationToken.None);
            var gpuItem = preview.Items.Single(entry => entry.Id == GpuShaderCache.Category);
            Require(!gpuItem.Picked && gpuItem.Category == "GPU 缓存" && gpuItem.Count == 4,
                "GPU shader cache must include only stale ordinary files across allowlisted folders.");

            var plan = engine.Prepare(new[] { gpuItem.Id }, CancellationToken.None);
            Require(plan.Files.Select(f => f.Path).OrderBy(p => p)
                .SequenceEqual(new[] { oldD3d, lockedD3d, oldNv, tamperedAmd }.OrderBy(p => p)),
                "GPU plan must exclude fresh files, hard links, and junction targets.");

            File.AppendAllText(tamperedAmd, "mutated");
            var dry = engine.DryRun(plan, plan.Files, CancellationToken.None);
            Require(dry.Eligible == 3 && dry.Skipped == 1 &&
                new[] { oldD3d, lockedD3d, oldNv, tamperedAmd }.All(File.Exists),
                "GPU DryRun must flag tampered file and preserve all files.");

            CleanupOutcome outcome;
            using (File.Open(lockedD3d, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                outcome = engine.Execute(plan, CancellationToken.None, null,
                    plan.Files.Where(f => f.Path != oldNv));
            }
            Require(outcome.Deleted == 1 && outcome.Skipped == 2 && !File.Exists(oldD3d),
                "GPU cleanup must delete only approved unchanged unlocked shader cache files.");
            Require(new[] { textFile, nestedFile, lockedD3d, youngD3d, oldNv, tamperedAmd, hardLink, outsideShader }.All(File.Exists),
                "Locked, fresh, unchecked, tampered, hard-linked, and junction-outside files must remain.");
            Console.WriteLine("PASS: GPU shader caches enforce 7-day cutoff, DryRun, lock/tamper skipping, and link protection.");
        }
        finally
        {
            if (Directory.Exists(nvGlJunction)) Directory.Delete(nvGlJunction);
        }
    }

    private static void BuildArtifactCleanerChecks(string root)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(root, "artifact-sandbox")).FullName;
        var env = new DuplicatePathEnvironment
        {
            WindowsDir = Path.Combine(sandbox, "Win"),
            ProgramFiles = Path.Combine(sandbox, "PF"),
            ProgramFilesX86 = Path.Combine(sandbox, "PF86"),
            ProgramData = Path.Combine(sandbox, "PD"),
            UserProfile = Path.Combine(sandbox, "User"),
            LocalAppData = Path.Combine(sandbox, @"User\AppData\Local"),
            RoamingAppData = Path.Combine(sandbox, @"User\AppData\Roaming"),
            BlockGenericUsersAppData = false
        };
        var workspace = Directory.CreateDirectory(Path.Combine(sandbox, "Workspace")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(sandbox, "Outside")).FullName;
        var winDir = Directory.CreateDirectory(env.WindowsDir).FullName;
        var appDataDir = Directory.CreateDirectory(env.LocalAppData).FullName;

        // 1. Sensitive roots and Fail-Closed protection block all stages.
        foreach (var blockedRoot in new[] { Path.GetPathRoot(root), winDir, appDataDir })
        {
            bool rejected = false;
            try { BuildArtifactCleaner.Scan(blockedRoot, CancellationToken.None, null, env); }
            catch (IOException) { rejected = true; }
            Require(rejected, "BuildArtifactCleaner must reject protected root: " + blockedRoot);
        }
        bool sysAppDataRejected = false;
        try { BuildArtifactCleaner.Scan(root, CancellationToken.None); }
        catch (IOException) { sysAppDataRejected = true; }
        Require(sysAppDataRejected, "Default environment must reject generic Users\\*\\AppData paths.");
        bool failClosedScan = false;
        try
        {
            BuildArtifactCleaner.Scan(workspace, CancellationToken.None, null, env,
                () => DirectoryProtection.Unverifiable("模拟迁移记录锁定"));
        }
        catch (IOException) { failClosedScan = true; }
        Require(failClosedScan, "Unverifiable protection must block BuildArtifactCleaner.Scan.");

        // 2. Build fixture projects with markers, unmarked decoys, .git freshness, nested node_modules, junctions, and hardlinks.
        var oldUtc = DateTime.UtcNow.AddDays(-60);
        var freshUtc = DateTime.UtcNow.AddDays(-1);

        // Stale Node project with nested node_modules + Junction to outside + hardlink to outside.
        var staleNodeProj = Directory.CreateDirectory(Path.Combine(workspace, "stale-node")).FullName;
        var pkgJson = Path.Combine(staleNodeProj, "package.json");
        File.WriteAllText(pkgJson, "{\"name\":\"stale-node\"}");
        var staleNodeModules = Directory.CreateDirectory(Path.Combine(staleNodeProj, "node_modules")).FullName;
        var nodeMain = Path.Combine(staleNodeModules, "main.js");
        File.WriteAllBytes(nodeMain, new byte[2048]);
        var nestedModules = Directory.CreateDirectory(Path.Combine(staleNodeModules, @"pkg\node_modules")).FullName;
        var nodeNested = Path.Combine(nestedModules, "deep.js");
        File.WriteAllBytes(nodeNested, new byte[1024]);
        var outsideKeep = Path.Combine(outside, "external-keep.txt");
        File.WriteAllText(outsideKeep, "do-not-delete-via-junction");
        var outsideLinkSeed = Path.Combine(outside, "hardlink-seed.bin");
        File.WriteAllBytes(outsideLinkSeed, new byte[512]);
        var hardLinkedInside = Path.Combine(staleNodeModules, "linked.bin");
        Require(CreateHardLink(hardLinkedInside, outsideLinkSeed, IntPtr.Zero), "Fixture must create hardlink inside artifact.");
        var innerJunction = Path.Combine(staleNodeModules, ".pnpm-link");
        MigrationJunction.Create(innerJunction, outside);

        try
        {
            var staleNodeDist = Directory.CreateDirectory(Path.Combine(staleNodeProj, "dist")).FullName;
            var distBundle = Path.Combine(staleNodeDist, "bundle.js");
            File.WriteAllBytes(distBundle, new byte[1536]);

            // Set stale timestamps on stale-node after all plain files are created.
            foreach (var f in new[] { pkgJson, nodeMain, nodeNested, distBundle, hardLinkedInside, outsideLinkSeed })
                File.SetLastWriteTimeUtc(f, oldUtc);
            Directory.SetLastWriteTimeUtc(nestedModules, oldUtc);
            Directory.SetLastWriteTimeUtc(staleNodeModules, oldUtc);
            Directory.SetLastWriteTimeUtc(staleNodeDist, oldUtc);
            Directory.SetLastWriteTimeUtc(staleNodeProj, oldUtc);

            // Active Node project: old node_modules, fresh package.json -> NOT stale for >30d.
            var activeNodeProj = Directory.CreateDirectory(Path.Combine(workspace, "active-node")).FullName;
            var activePkg = Path.Combine(activeNodeProj, "package.json");
            File.WriteAllText(activePkg, "{\"name\":\"active-node\"}");
            var activeModules = Directory.CreateDirectory(Path.Combine(activeNodeProj, "node_modules")).FullName;
            var activeJs = Path.Combine(activeModules, "index.js");
            File.WriteAllBytes(activeJs, new byte[1024]);
            File.SetLastWriteTimeUtc(activeJs, oldUtc);
            Directory.SetLastWriteTimeUtc(activeModules, oldUtc);
            File.SetLastWriteTimeUtc(activePkg, freshUtc);

            // Active Gradle project: old build, fresh .git/index -> NOT stale for >30d and .git is never listed.
            var gitGradleProj = Directory.CreateDirectory(Path.Combine(workspace, "git-gradle")).FullName;
            var gradleKts = Path.Combine(gitGradleProj, "build.gradle.kts");
            File.WriteAllText(gradleKts, "plugins { java }");
            var gradleBuild = Directory.CreateDirectory(Path.Combine(gitGradleProj, "build")).FullName;
            var gradleJar = Path.Combine(gradleBuild, "app.jar");
            File.WriteAllBytes(gradleJar, new byte[4096]);
            var gitDir = Directory.CreateDirectory(Path.Combine(gitGradleProj, ".git")).FullName;
            var gitIndex = Path.Combine(gitDir, "index");
            WriteGitIndexV2(gitIndex, "build.gradle.kts");
            File.SetLastWriteTimeUtc(gradleKts, oldUtc);
            File.SetLastWriteTimeUtc(gradleJar, oldUtc);
            Directory.SetLastWriteTimeUtc(gradleBuild, oldUtc);
            File.SetLastWriteTimeUtc(gitIndex, freshUtc);

            // Stale Rust + .NET + Python projects.
            var rustProj = Directory.CreateDirectory(Path.Combine(workspace, "stale-rust")).FullName;
            var cargoToml = Path.Combine(rustProj, "Cargo.toml");
            File.WriteAllText(cargoToml, "[package]\nname = \"demo\"");
            var rustTarget = Directory.CreateDirectory(Path.Combine(rustProj, "target")).FullName;
            var rustBin = Path.Combine(rustTarget, "demo.rlib");
            File.WriteAllBytes(rustBin, new byte[2560]);
            File.SetLastWriteTimeUtc(cargoToml, oldUtc);
            File.SetLastWriteTimeUtc(rustBin, oldUtc);
            Directory.SetLastWriteTimeUtc(rustTarget, oldUtc);

            var dotnetProj = Directory.CreateDirectory(Path.Combine(workspace, "stale-dotnet")).FullName;
            var csproj = Path.Combine(dotnetProj, "App.csproj");
            File.WriteAllText(csproj, "<Project/>");
            var objDir = Directory.CreateDirectory(Path.Combine(dotnetProj, "obj")).FullName;
            var objFile = Path.Combine(objDir, "app.pdb");
            File.WriteAllBytes(objFile, new byte[512]);
            File.SetLastWriteTimeUtc(csproj, oldUtc);
            File.SetLastWriteTimeUtc(objFile, oldUtc);
            Directory.SetLastWriteTimeUtc(objDir, oldUtc);

            var pyProj = Directory.CreateDirectory(Path.Combine(workspace, "stale-py")).FullName;
            var pyproject = Path.Combine(pyProj, "pyproject.toml");
            File.WriteAllText(pyproject, "[project]\nname=\"demo\"");
            var venvDir = Directory.CreateDirectory(Path.Combine(pyProj, ".venv")).FullName;
            var venvCfg = Path.Combine(venvDir, "pyvenv.cfg");
            File.WriteAllText(venvCfg, "home = C:\\Python311\n");
            var venvFile = Path.Combine(venvDir, "site.py");
            File.WriteAllBytes(venvFile, new byte[256]);
            File.SetLastWriteTimeUtc(pyproject, oldUtc);
            File.SetLastWriteTimeUtc(venvCfg, oldUtc);
            File.SetLastWriteTimeUtc(venvFile, oldUtc);
            Directory.SetLastWriteTimeUtc(venvDir, oldUtc);

            // Unmarked plain directories with same names MUST NOT match.
            var plainProj = Directory.CreateDirectory(Path.Combine(workspace, "plain-assets")).FullName;
            foreach (var decoy in new[] { "build", "bin", "dist", "node_modules", "target" })
            {
                var d = Directory.CreateDirectory(Path.Combine(plainProj, decoy)).FullName;
                var f = Path.Combine(d, "keep.txt");
                File.WriteAllText(f, "user asset without marker");
                File.SetLastWriteTimeUtc(f, oldUtc);
                Directory.SetLastWriteTimeUtc(d, oldUtc);
            }

            // Scan workspace.
            var policy = new DirectoryProtection();
            var scan = BuildArtifactCleaner.Scan(workspace, CancellationToken.None, null, env, () => policy);
            Require(scan.Items.Count == 7, "Expected 7 matched artifact entries across Node/Rust/.NET/Gradle/Python, got " + scan.Items.Count);
            Require(!scan.Items.Any(i => i.ProjectDir == plainProj), "Unmarked directories must never be matched.");
            Require(!scan.Items.Any(i => i.Path == nestedModules), "Nested node_modules must be folded into outer node_modules, not listed separately.");
            Require(!scan.Items.Any(i => i.Path.IndexOf(".git", StringComparison.OrdinalIgnoreCase) >= 0), ".git must never appear.");
            Require(!scan.Items.Any(i => i.Path.StartsWith(outside, StringComparison.OrdinalIgnoreCase)), "Must never traverse outside junction targets.");

            var nodeEntry = scan.Items.Single(i => i.Path == staleNodeModules);
            Require(nodeEntry.Category == "Node.js 依赖" && nodeEntry.MarkerFile == "package.json" &&
                nodeEntry.Bytes == 2048 + 1024 + 512 && nodeEntry.FileCount == 3 && scan.SkippedLinksOrCloud >= 1,
                "node_modules must aggregate plain + nested files while skipping junction outside file.");

            // Check stale (>30d) filter respects active package.json & active .git/index.
            var refUtc = scan.CompletedAtUtc;
            var activeNodeEntry = scan.Items.Single(i => i.Path == activeModules);
            var gitGradleEntry = scan.Items.Single(i => i.Path == gradleBuild);
            var rustEntry = scan.Items.Single(i => i.Path == rustTarget);
            Require(!BuildArtifactCleaner.MatchesStaleDays(activeNodeEntry, 30, refUtc) &&
                !BuildArtifactCleaner.MatchesStaleDays(gitGradleEntry, 30, refUtc) &&
                BuildArtifactCleaner.MatchesStaleDays(nodeEntry, 30, refUtc) &&
                BuildArtifactCleaner.MatchesStaleDays(rustEntry, 30, refUtc),
                "Active package.json or .git/index must keep projects out of >30d stale filter.");

            // 3. DryRun keeps everything and leaves plan usable; Fail-Closed blocks Prepare/DryRun/Execute.
            var distEntry = scan.Items.Single(i => i.Path == staleNodeDist);
            var cleanPlan = BuildArtifactCleaner.Prepare(scan, new[] { distEntry, rustEntry, nodeEntry });
            var dry = BuildArtifactCleaner.DryRun(cleanPlan, CancellationToken.None);
            Require(dry.Eligible == 3 && dry.Skipped == 0 && File.Exists(distBundle) && File.Exists(rustBin),
                "DryRun must verify all 3 eligible artifacts without deleting files.");

            policy = DirectoryProtection.Unverifiable("模拟记录被占用");
            bool prepFail = false, dryFail = false, execFail = false;
            try { BuildArtifactCleaner.Prepare(scan, new[] { objDir == null ? null : scan.Items.Single(i => i.Path == objDir) }); }
            catch (IOException) { prepFail = true; }
            try { BuildArtifactCleaner.DryRun(cleanPlan, CancellationToken.None); }
            catch (IOException) { dryFail = true; }
            try { BuildArtifactCleaner.Execute(cleanPlan, CancellationToken.None); }
            catch (IOException) { execFail = true; }
            Require(prepFail && dryFail && execFail && File.Exists(distBundle) && File.Exists(rustBin),
                "Unverifiable policy must block Prepare, DryRun, and Execute without consuming or deleting.");
            policy = new DirectoryProtection();

            // 4. Execute safe deletion: removes dist & target cleanly, deletes plain files inside node_modules while sparing junction & hardlink targets!
            var outcome = BuildArtifactCleaner.Execute(cleanPlan, CancellationToken.None);
            Require(outcome.DeletedItems == 2 && outcome.SkippedItems == 1 &&
                outcome.DeletedFiles == 4 && outcome.SkippedFiles >= 2 &&
                !Directory.Exists(staleNodeDist) && !Directory.Exists(rustTarget) &&
                File.Exists(pkgJson) && File.Exists(cargoToml) && File.Exists(gitIndex) &&
                File.Exists(outsideKeep) && File.Exists(outsideLinkSeed) && File.Exists(hardLinkedInside) &&
                !File.Exists(nodeMain) && !File.Exists(nodeNested) &&
                outcome.FreeBefore.HasValue && outcome.FreeAfter.HasValue,
                "Execute must remove plain artifact trees, keep project markers & .git, and never cross nested junctions or delete hardlinks.");

            bool secondUseBlocked = false;
            try { BuildArtifactCleaner.Execute(cleanPlan, CancellationToken.None); }
            catch (InvalidOperationException) { secondUseBlocked = true; }
            Require(secondUseBlocked, "BuildArtifactPlan must be single-use.");

            // 5. Mid-execution cancellation preserves partial stats and NotProcessed count.
            var objEntry = scan.Items.Single(i => i.Path == objDir);
            var venvEntry = scan.Items.Single(i => i.Path == venvDir);
            var cancelPlan = BuildArtifactCleaner.Prepare(scan, new[] { objEntry, venvEntry });
            using (var cts = new CancellationTokenSource())
            {
                int calls = 0;
                var cancelOutcome = BuildArtifactCleaner.Execute(cancelPlan, cts.Token, msg =>
                {
                    calls++;
                    if (calls == 2) cts.Cancel();
                });
                Require(cancelOutcome.Cancelled && cancelOutcome.DeletedItems == 1 && cancelOutcome.NotProcessed == 1 &&
                    !Directory.Exists(objDir) && Directory.Exists(venvDir),
                    "Mid-execution cancellation must report DeletedItems=1, Cancelled=true, NotProcessed=1.");
            }

            // 6. Mid-batch Fail-Closed re-check halts before deleting the next artifact if protection becomes unverifiable.
            var midPlan = BuildArtifactCleaner.Prepare(scan, new[] { venvEntry, gitGradleEntry });
            var halted = BuildArtifactCleaner.Execute(midPlan, CancellationToken.None, msg =>
                policy = DirectoryProtection.Unverifiable("模拟批量清理期间迁移记录被占用"));
            Require(halted.Failure != null && halted.DeletedFiles == 0 && halted.NotProcessed == 2 &&
                File.Exists(venvFile) && File.Exists(venvCfg) && File.Exists(gradleJar),
                "Mid-batch protection failure must stop immediately and preserve both artifacts.");

            Console.WriteLine("PASS: build artifact cleaner enforces Fail-Closed guards, marker checks, freshness, junction/hardlink isolation, DryRun, cancellation, and safe deletion.");
        }
        finally
        {
            if (Directory.Exists(innerJunction)) Directory.Delete(innerJunction);
        }
    }

    private static void RepoSlimEnhancementChecks(string root)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(root, "reposlim-enhancements")).FullName;
        var env = new DuplicatePathEnvironment
        {
            WindowsDir = Path.Combine(sandbox, "Win"),
            ProgramFiles = Path.Combine(sandbox, "PF"),
            ProgramFilesX86 = Path.Combine(sandbox, "PF86"),
            ProgramData = Path.Combine(sandbox, "PD"),
            UserProfile = Path.Combine(sandbox, "User"),
            LocalAppData = Path.Combine(sandbox, @"User\AppData\Local"),
            RoamingAppData = Path.Combine(sandbox, @"User\AppData\Roaming"),
            BlockGenericUsersAppData = false
        };
        var ws = Directory.CreateDirectory(Path.Combine(sandbox, "Work")).FullName;
        var oldUtc = DateTime.UtcNow.AddDays(-60);
        var freshUtc = DateTime.UtcNow.AddDays(-1);

        // 1. Upward project aggregation (.git monorepo & .git-less monorepo) + anti-noise source activity.
        var monoA = Directory.CreateDirectory(Path.Combine(ws, "mono-git-app")).FullName;
        Directory.CreateDirectory(Path.Combine(monoA, ".git"));
        var monoAPkg = Path.Combine(monoA, "package.json");
        File.WriteAllText(monoAPkg, "{}");
        var monoAModules = Directory.CreateDirectory(Path.Combine(monoA, "node_modules")).FullName;
        File.WriteAllBytes(Path.Combine(monoAModules, "a.js"), new byte[1024]);
        var monoATauri = Directory.CreateDirectory(Path.Combine(monoA, "src-tauri")).FullName;
        File.WriteAllText(Path.Combine(monoATauri, "Cargo.toml"), "[package]\nname=\"t\"");
        var monoATarget = Directory.CreateDirectory(Path.Combine(monoATauri, "target")).FullName;
        File.WriteAllBytes(Path.Combine(monoATarget, "a.rlib"), new byte[1024]);
        var monoASrc = Directory.CreateDirectory(Path.Combine(monoA, "src")).FullName;
        var monoASourceRs = Path.Combine(monoASrc, "app.rs");
        File.WriteAllText(monoASourceRs, "fn main() {}");
        foreach (var f in new[] { monoAPkg, Path.Combine(monoAModules, "a.js"), Path.Combine(monoATauri, "Cargo.toml"), Path.Combine(monoATarget, "a.rlib") })
            File.SetLastWriteTimeUtc(f, oldUtc);
        File.SetLastWriteTimeUtc(monoASourceRs, freshUtc);

        var monoB = Directory.CreateDirectory(Path.Combine(ws, "mono-marker-app")).FullName;
        var monoBPkg = Path.Combine(monoB, "package.json");
        File.WriteAllText(monoBPkg, "{}");
        var monoBModules = Directory.CreateDirectory(Path.Combine(monoB, "node_modules")).FullName;
        File.WriteAllBytes(Path.Combine(monoBModules, "b.js"), new byte[1024]);
        var monoBRust = Directory.CreateDirectory(Path.Combine(monoB, "rust-core")).FullName;
        File.WriteAllText(Path.Combine(monoBRust, "Cargo.toml"), "[package]\nname=\"b\"");
        var monoBTarget = Directory.CreateDirectory(Path.Combine(monoBRust, "target")).FullName;
        File.WriteAllBytes(Path.Combine(monoBTarget, "b.rlib"), new byte[512]);
        var monoBSrc = Directory.CreateDirectory(Path.Combine(monoB, "src")).FullName;
        var monoBTs = Path.Combine(monoBSrc, "index.ts");
        File.WriteAllText(monoBTs, "export const x = 1;");
        foreach (var f in new[] { Path.Combine(monoBModules, "b.js"), Path.Combine(monoBRust, "Cargo.toml"), Path.Combine(monoBTarget, "b.rlib"), monoBTs })
            File.SetLastWriteTimeUtc(f, oldUtc);
        // Edit only package.json on monoB -> real source src/index.ts is still 60d old, so monoB remains stale!
        File.SetLastWriteTimeUtc(monoBPkg, freshUtc);

        // 2. .venv pyvenv.cfg anchor check (missing cfg vs present cfg).
        var pyNoCfg = Directory.CreateDirectory(Path.Combine(ws, "py-no-cfg")).FullName;
        File.WriteAllText(Path.Combine(pyNoCfg, "pyproject.toml"), "[project]");
        var venvNoCfg = Directory.CreateDirectory(Path.Combine(pyNoCfg, ".venv")).FullName;
        File.WriteAllBytes(Path.Combine(venvNoCfg, "fake.py"), new byte[512]);

        var pyWithCfg = Directory.CreateDirectory(Path.Combine(ws, "py-with-cfg")).FullName;
        File.WriteAllText(Path.Combine(pyWithCfg, "pyproject.toml"), "[project]");
        var venvWithCfg = Directory.CreateDirectory(Path.Combine(pyWithCfg, ".venv")).FullName;
        var venvCfgFile = Path.Combine(venvWithCfg, "pyvenv.cfg");
        File.WriteAllText(venvCfgFile, "home = C:\\Python\n");
        File.WriteAllBytes(Path.Combine(venvWithCfg, "lib.py"), new byte[512]);

        // 3. Rust target/release preservation fixture.
        var rustRelProj = Directory.CreateDirectory(Path.Combine(ws, "rust-release-app")).FullName;
        File.WriteAllText(Path.Combine(rustRelProj, "Cargo.toml"), "[package]\nname=\"rel\"");
        var rustRelTarget = Directory.CreateDirectory(Path.Combine(rustRelProj, "target")).FullName;
        var releaseDir = Directory.CreateDirectory(Path.Combine(rustRelTarget, "release")).FullName;
        var debugDir = Directory.CreateDirectory(Path.Combine(rustRelTarget, "debug")).FullName;
        var releaseExe = Path.Combine(releaseDir, "app.exe");
        var debugObj = Path.Combine(debugDir, "dbg.obj");
        File.WriteAllBytes(releaseExe, new byte[4096]);
        File.WriteAllBytes(debugObj, new byte[2048]);
        File.SetLastWriteTimeUtc(releaseExe, oldUtc);
        File.SetLastWriteTimeUtc(debugObj, oldUtc);

        // 4. Hardcoded .env and .ssh protection inside an artifact directory.
        var envProj = Directory.CreateDirectory(Path.Combine(ws, "sensitive-proj")).FullName;
        File.WriteAllText(Path.Combine(envProj, "package.json"), "{}");
        var envModules = Directory.CreateDirectory(Path.Combine(envProj, "node_modules")).FullName;
        var normalJs = Path.Combine(envModules, "ok.js");
        var dotEnv = Path.Combine(envModules, ".env");
        var dotEnvLocal = Path.Combine(envModules, ".env.local");
        var dotSshDir = Directory.CreateDirectory(Path.Combine(envModules, ".ssh")).FullName;
        var sshKey = Path.Combine(dotSshDir, "id_rsa");
        File.WriteAllBytes(normalJs, new byte[1024]);
        File.WriteAllText(dotEnv, "SECRET=123");
        File.WriteAllText(dotEnvLocal, "TOKEN=456");
        File.WriteAllText(sshKey, "PRIVATE KEY");

        // Verify direct scanning of .ssh or .env fails in both BuildArtifactCleaner and DuplicateFinder.
        var topSsh = Directory.CreateDirectory(Path.Combine(ws, ".ssh")).FullName;
        var blockedSshArtifact = false;
        try { BuildArtifactCleaner.Scan(topSsh, CancellationToken.None, null, env); }
        catch (IOException) { blockedSshArtifact = true; }
        var blockedSshDup = false;
        try { DuplicateFinder.Scan(topSsh, 512, CancellationToken.None, null, env); }
        catch (IOException) { blockedSshDup = true; }
        Require(blockedSshArtifact && blockedSshDup, "Both BuildArtifactCleaner and DuplicateFinder must reject scanning .ssh root.");

        var scan = BuildArtifactCleaner.Scan(ws, CancellationToken.None, null, env, keepRustRelease: true);

        // Assert aggregation (monoA and monoB each collapse to 1 group).
        var groupA = scan.Projects.Single(g => g.ProjectRoot == monoA);
        var groupB = scan.Projects.Single(g => g.ProjectRoot == monoB);
        Require(groupA.Artifacts.All(a => !a.CanDelete), "Missing index must block every monorepo artifact.");
        Console.WriteLine("PASS: 02 missing Git index blocks cleanup.");
        Require(groupA.Artifacts.Count == 2 && groupA.TotalBytes == 2048 &&
            groupB.Artifacts.Count == 2 && groupB.TotalBytes == 1536,
            "Monorepo sub-artifacts must aggregate to a single BuildArtifactProjectGroup.");

        // Assert anti-noise source activity.
        Require(groupA.Artifacts.All(a => !BuildArtifactCleaner.MatchesStaleDays(a, 30, scan.CompletedAtUtc)) &&
            groupB.Artifacts.All(a => BuildArtifactCleaner.MatchesStaleDays(a, 30, scan.CompletedAtUtc)),
            "Recent src/app.rs keeps monoA active while editing package.json alone must not mask 60d-old src/index.ts.");

        // Assert pyvenv.cfg anchor.
        Require(!scan.Items.Any(i => i.Path == venvNoCfg) && scan.Items.Any(i => i.Path == venvWithCfg),
            "Only .venv containing pyvenv.cfg may match.");
        File.Delete(venvCfgFile);
        var missingCfgPlan = false;
        try { BuildArtifactCleaner.Prepare(scan, new[] { scan.Items.Single(i => i.Path == venvWithCfg) }); }
        catch (IOException) { missingCfgPlan = true; }
        Require(missingCfgPlan, "Deleting pyvenv.cfg after scan must block Prepare.");

        // Assert KeepRustRelease calculations + DryRun + Execute preserving target/release.
        var rustRelEntry = scan.Items.Single(i => i.Path == rustRelTarget);
        Require(rustRelEntry.HasRustRelease && rustRelEntry.TotalBytesRaw == 6144 &&
            rustRelEntry.RustReleaseBytes == 4096 && rustRelEntry.Bytes == 2048,
            "KeepRustRelease must subtract release bytes from cleanable Bytes.");
        var rustPlan = BuildArtifactCleaner.Prepare(scan, new[] { rustRelEntry }, keepRustRelease: true);
        var rustDry = BuildArtifactCleaner.DryRun(rustPlan, CancellationToken.None);
        Require(rustDry.Eligible == 1 && rustDry.EligibleBytes == 2048, "Rust DryRun must estimate only non-release bytes.");

        // Assert .env / .ssh exclusion inside BuildArtifactCleaner.
        var envEntry = scan.Items.Single(i => i.Path == envModules);
        Require(envEntry.Bytes == 1024 && envEntry.FileCount == 1,
            "BuildArtifactCleaner must exclude .env, .env.* and .ssh from artifact counts.");
        var envPlan = BuildArtifactCleaner.Prepare(scan, new[] { envEntry });

        // 5. Permanent .env / .ssh protection inside DuplicateFinder.
        var dupRoot = Directory.CreateDirectory(Path.Combine(ws, "dup-sensitive")).FullName;
        var payload = new byte[1024];
        for (int i = 0; i < payload.Length; i++) payload[i] = 0x5A;
        var dupA = Path.Combine(dupRoot, "a.bin");
        var dupB = Path.Combine(dupRoot, "b.bin");
        var subDup1 = Directory.CreateDirectory(Path.Combine(dupRoot, "sub1")).FullName;
        var subDup2 = Directory.CreateDirectory(Path.Combine(dupRoot, "sub2")).FullName;
        File.WriteAllBytes(dupA, payload);
        File.WriteAllBytes(dupB, payload);
        File.WriteAllBytes(Path.Combine(subDup1, ".env"), payload);
        File.WriteAllBytes(Path.Combine(subDup2, ".env"), payload);
        File.WriteAllBytes(Path.Combine(subDup1, ".env.production"), payload);
        File.WriteAllBytes(Path.Combine(subDup2, ".env.production"), payload);
        var dupSsh1 = Directory.CreateDirectory(Path.Combine(subDup1, ".ssh")).FullName;
        var dupSsh2 = Directory.CreateDirectory(Path.Combine(subDup2, ".ssh")).FullName;
        File.WriteAllBytes(Path.Combine(dupSsh1, "config"), payload);
        File.WriteAllBytes(Path.Combine(dupSsh2, "config"), payload);

        var dupScan = DuplicateFinder.Scan(dupRoot, 512, CancellationToken.None, null, env);
        Require(dupScan.Groups.Count == 1 && dupScan.Groups.Single().Entries.Count == 2 &&
            dupScan.SkippedProtected >= 6,
            "DuplicateFinder must ignore .env, .env.* and .ssh files/folders.");

        // 6. Execute across BuildArtifactCleaner, DuplicateFinder, and CleanupEngine + CleanupAuditLog checks.
        var auditDir = Directory.CreateDirectory(Path.Combine(sandbox, "audit-data")).FullName;
        var auditPath = Path.Combine(auditDir, "cleanup-audit.json");
        var auditLog = new CleanupAuditLog(auditPath);

        var rustOutcome = BuildArtifactCleaner.Execute(rustPlan, CancellationToken.None, null, auditLog);
        Require(rustOutcome.DeletedItems == 1 && rustOutcome.PreservedRustReleaseCount == 1 &&
            rustOutcome.DeletedBytes == 2048 && !File.Exists(debugObj) &&
            File.Exists(releaseExe) && Directory.Exists(rustRelTarget) && rustOutcome.AuditWarning == null,
            "Execute with KeepRustRelease must delete debug files, preserve target\\release, and log audit entry.");

        var envOutcome = BuildArtifactCleaner.Execute(envPlan, CancellationToken.None, null, auditLog);
        Require(!File.Exists(normalJs) && File.Exists(dotEnv) && File.Exists(dotEnvLocal) && File.Exists(sshKey),
            "BuildArtifactCleaner must clean ordinary files while preserving .env, .env.* and .ssh.");

        var dupPlan = DuplicateFinder.Prepare(dupScan, new[] { dupScan.Groups.Single().Entries.Single(e => e.Path == dupB) });
        var dupOutcome = DuplicateFinder.Execute(dupPlan, CancellationToken.None, null, auditLog);
        Require(dupOutcome.Deleted == 1 && dupOutcome.AuditWarning == null, "DuplicateFinder must write audit log.");

        var cleanupDir = Directory.CreateDirectory(Path.Combine(sandbox, "cleanup-audit-src")).FullName;
        var staleCleanup = OldFile(cleanupDir, "old.tmp", 512);
        var cleanEngine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root),
            new[] { new CleanupSource("tmp", "Tmp", cleanupDir) }, false, auditLog: auditLog);
        var cPlan = cleanEngine.Prepare(new[] { "tmp" }, CancellationToken.None);
        var cOutcome = cleanEngine.Execute(cPlan, CancellationToken.None, null, cPlan.Files);
        Require(cOutcome.Deleted == 1 && !File.Exists(staleCleanup) && cOutcome.AuditWarning == null,
            "CleanupEngine must write audit log.");

        string readWarn;
        var entries = auditLog.TryRead(out readWarn);
        Require(readWarn == null && entries.Count == 4 &&
            entries[0].Module == "常规安全清理" && entries[1].Module == "重复文件去重" &&
            entries[2].Module == "构建产物安全清理" &&
            Directory.GetFiles(auditDir, "*.tmp").Length == 0,
            "CleanupAuditLog must preserve reverse chronological entries cleanly without leftover .tmp files.");

        // 200-entry retention cap & clear.
        var capLog = new CleanupAuditLog(Path.Combine(auditDir, "cap-audit.json"));
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 215; i++)
        {
            Require(capLog.TryAppend(new CleanupAuditEntry
            {
                Id = i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                TimestampUtc = baseTime.AddMinutes(i).ToString("o"),
                Module = "测试",
                Target = "T" + i,
                DeletedCount = 1,
                FreedBytes = 100
            }) == null, "Cap test append must succeed.");
        }
        var capped = capLog.TryRead(out readWarn);
        Require(readWarn == null && capped.Count == CleanupAuditLog.MaxEntries && capped[0].Target == "T214" &&
            capped[199].Target == "T15",
            "CleanupAuditLog must retain strictly the newest 200 entries.");
        Require(capLog.TryClear() == null && capLog.TryRead(out readWarn).Count == 0 && readWarn == null,
            "TryClear must reset audit log cleanly.");

        // Non-blocking failure when audit path cannot be written (path is an existing directory).
        var brokenAuditDir = Directory.CreateDirectory(Path.Combine(sandbox, "audit-blocked-dir")).FullName;
        var brokenLog = new CleanupAuditLog(brokenAuditDir);
        var resilientFile = OldFile(cleanupDir, "still-clean.tmp", 256);
        var resilientEngine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root),
            new[] { new CleanupSource("tmp", "Tmp", cleanupDir) }, false, auditLog: brokenLog);
        var rPlan = resilientEngine.Prepare(new[] { "tmp" }, CancellationToken.None);
        var rOutcome = resilientEngine.Execute(rPlan, CancellationToken.None, null, rPlan.Files);
        Require(rOutcome.Deleted == 1 && !File.Exists(resilientFile) && !String.IsNullOrEmpty(rOutcome.AuditWarning),
            "Audit write failure must warn non-blockingly without halting or failing primary cleanup.");

        // 7. Rust target partial cleanup with BOTH preserved target\release AND skipped locked file + nested junction.
        var partialWs = Directory.CreateDirectory(Path.Combine(sandbox, "rust-partial-ws")).FullName;
        var partialProj = Directory.CreateDirectory(Path.Combine(partialWs, "rust-partial")).FullName;
        File.WriteAllText(Path.Combine(partialProj, "Cargo.toml"), "[package]\nname=\"partial\"");
        var partialSrc = Directory.CreateDirectory(Path.Combine(partialProj, "src")).FullName;
        var partialLib = Path.Combine(partialSrc, "lib.rs");
        File.WriteAllText(partialLib, "pub fn hi() {}");
        File.SetLastWriteTimeUtc(partialLib, oldUtc);
        var partialTarget = Directory.CreateDirectory(Path.Combine(partialProj, "target")).FullName;
        var partialRelDir = Directory.CreateDirectory(Path.Combine(partialTarget, "release")).FullName;
        var partialDbgDir = Directory.CreateDirectory(Path.Combine(partialTarget, "debug")).FullName;
        var partialRelExe = Path.Combine(partialRelDir, "app.exe");
        var partialCleanObj = Path.Combine(partialDbgDir, "cleanable.obj");
        var partialLockedObj = Path.Combine(partialDbgDir, "locked.obj");
        File.WriteAllBytes(partialRelExe, new byte[4096]);
        File.WriteAllBytes(partialCleanObj, new byte[2048]);
        File.WriteAllBytes(partialLockedObj, new byte[1024]);
        File.SetLastWriteTimeUtc(partialRelExe, oldUtc);
        File.SetLastWriteTimeUtc(partialCleanObj, oldUtc);
        File.SetLastWriteTimeUtc(partialLockedObj, oldUtc);

        var partialOutside = Directory.CreateDirectory(Path.Combine(sandbox, "rust-partial-outside")).FullName;
        var partialOutsideFile = Path.Combine(partialOutside, "outside.txt");
        File.WriteAllText(partialOutsideFile, "keep-outside");
        var partialLink = Path.Combine(partialDbgDir, "ext-link");
        MigrationJunction.Create(partialLink, partialOutside);
        try
        {
            var partialScan = BuildArtifactCleaner.Scan(partialWs, CancellationToken.None, null, env, keepRustRelease: true);
            var partialEntry = partialScan.Items.Single(i => i.Path == partialTarget);
            Require(partialEntry.TotalBytesRaw == 7168 && partialEntry.RustReleaseBytes == 4096 && partialEntry.Bytes == 3072,
                "Partial Rust fixture must count release (4096) + debug (3072) while skipping nested junction.");
            var partialPlan = BuildArtifactCleaner.Prepare(partialScan, new[] { partialEntry }, keepRustRelease: true);

            BuildArtifactDeleteOutcome partialOutcome;
            using (var lockHandle = new FileStream(partialLockedObj, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                partialOutcome = BuildArtifactCleaner.Execute(partialPlan, CancellationToken.None, null, auditLog);
            }
            BuildArtifactRemainingSnapshot rem;
            Require(File.Exists(partialRelExe) && !File.Exists(partialCleanObj) && File.Exists(partialLockedObj) &&
                File.Exists(partialOutsideFile) &&
                partialOutcome.PreservedRustReleaseCount == 1 && partialOutcome.SkippedItems == 1 &&
                partialOutcome.SkippedFiles >= 2 && partialOutcome.DeletedBytes == 2048 &&
                partialOutcome.RemainingItems.TryGetValue(partialTarget, out rem) &&
                rem.HasRustRelease && rem.TotalBytesRaw == 5120 && rem.RustReleaseBytes == 4096 &&
                (rem.TotalBytesRaw - rem.RustReleaseBytes) == 1024,
                "Partial Rust target with both preserved release and skipped locked/junction items must report exact remaining cleanable bytes.");
        }
        finally
        {
            if (Directory.Exists(partialLink)) Directory.Delete(partialLink);
        }

        // 8. CleanupAuditLog read-only directory fallback when .lock cannot be created.
        var roDir = Directory.CreateDirectory(Path.Combine(sandbox, "ro-audit")).FullName;
        var roPath = Path.Combine(roDir, "cleanup-audit.json");
        var roLog = new CleanupAuditLog(roPath);
        Require(roLog.TryAppend(new CleanupAuditEntry
        {
            Id = "ro1",
            TimestampUtc = baseTime.ToString("o"),
            Module = "只读回退测试",
            Target = "T-RO",
            DeletedCount = 1,
            FreedBytes = 123
        }) == null, "Initial write to ro-audit must succeed.");
        var roLockFile = roPath + ".lock";
        if (File.Exists(roLockFile)) File.Delete(roLockFile);

        bool roAclApplied = false;
        using (var current = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var roSecurity = new System.Security.AccessControl.DirectorySecurity();
            roSecurity.SetAccessRuleProtection(true, false);
            roSecurity.SetOwner(current.User);
            roSecurity.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                current.User,
                System.Security.AccessControl.FileSystemRights.CreateFiles,
                System.Security.AccessControl.InheritanceFlags.None,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Deny));
            roSecurity.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                current.User,
                System.Security.AccessControl.FileSystemRights.FullControl &
                    ~System.Security.AccessControl.FileSystemRights.CreateFiles,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                    System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
            Directory.SetAccessControl(roDir, roSecurity);
            roAclApplied = true;
        }
        try
        {
            var roEntries = roLog.TryRead(out readWarn);
            Require(readWarn == null && roEntries.Count == 1 && roEntries[0].Target == "T-RO" && !File.Exists(roLockFile),
                "CleanupAuditLog.TryRead must fall back to read-only open when directory denies lock file creation.");
        }
        finally
        {
            if (roAclApplied)
            {
                using (var current = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    var restoreSec = new System.Security.AccessControl.DirectorySecurity();
                    restoreSec.SetAccessRuleProtection(false, false);
                    restoreSec.SetOwner(current.User);
                    restoreSec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        current.User,
                        System.Security.AccessControl.FileSystemRights.FullControl,
                        System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                            System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                        System.Security.AccessControl.PropagationFlags.None,
                        System.Security.AccessControl.AccessControlType.Allow));
                    Directory.SetAccessControl(roDir, restoreSec);
                }
            }
        }

        Console.WriteLine("PASS: project grouping, source activity, pyvenv.cfg anchor, Rust target\\release preservation, .env/.ssh block, and atomic CleanupAuditLog.");
    }

    private static void DuplicateFinderChecks(string root)
    {
        var dupRoot = Directory.CreateDirectory(Path.Combine(root, "DuplicateChecks")).FullName;
        var winDir = Directory.CreateDirectory(Path.Combine(dupRoot, "Windows")).FullName;
        var progDir = Directory.CreateDirectory(Path.Combine(dupRoot, "Program Files")).FullName;
        var prog86Dir = Directory.CreateDirectory(Path.Combine(dupRoot, "Program Files (x86)")).FullName;
        var progDataDir = Directory.CreateDirectory(Path.Combine(dupRoot, "ProgramData")).FullName;
        var recycleDir = Directory.CreateDirectory(Path.Combine(dupRoot, "$Recycle.Bin")).FullName;
        var sviDir = Directory.CreateDirectory(Path.Combine(dupRoot, "System Volume Information")).FullName;
        var userHome = Directory.CreateDirectory(Path.Combine(dupRoot, "Users", "DemoUser")).FullName;
        var appDataDir = Directory.CreateDirectory(Path.Combine(userHome, "AppData")).FullName;
        var localAppDir = Directory.CreateDirectory(Path.Combine(appDataDir, "Local")).FullName;
        var roamingAppDir = Directory.CreateDirectory(Path.Combine(appDataDir, "Roaming")).FullName;
        var appSubDir = Directory.CreateDirectory(Path.Combine(localAppDir, "SubApp")).FullName;
        var docsDir = Directory.CreateDirectory(Path.Combine(userHome, "Documents")).FullName;

        var testEnv = new DuplicatePathEnvironment
        {
            WindowsDir = winDir,
            ProgramFiles = progDir,
            ProgramFilesX86 = prog86Dir,
            ProgramData = progDataDir,
            UserProfile = userHome,
            LocalAppData = localAppDir,
            RoamingAppData = roamingAppDir,
            RecycleBinDir = recycleDir,
            SystemVolumeInformationDir = sviDir,
            BlockGenericUsersAppData = false
        };

        // 1. Blocked system/root/AppData paths and junction root rejection.
        var outside = Directory.CreateDirectory(Path.Combine(dupRoot, "OutsideTarget")).FullName;
        var junctionRoot = Path.Combine(userHome, "LinkedPhotos");
        MigrationJunction.Create(junctionRoot, outside);
        try
        {
            foreach (var forbidden in new[]
            {
                Path.GetPathRoot(root), winDir, progDir, prog86Dir, progDataDir,
                recycleDir, sviDir, appDataDir, localAppDir, roamingAppDir, appSubDir, junctionRoot
            })
            {
                bool blocked = false;
                try { DuplicateFinder.ValidateScanRoot(forbidden, testEnv); }
                catch (IOException) { blocked = true; }
                Require(blocked, "DuplicateFinder must reject forbidden or linked root: " + forbidden);
            }

            // Also verify production-style Users\*\AppData pattern rejection.
            bool genericAppDataBlocked = false;
            try { DuplicateFinder.ValidateScanRoot(@"C:\Users\SomeUser\AppData\Local", new DuplicatePathEnvironment { BlockGenericUsersAppData = true }); }
            catch (IOException) { genericAppDataBlocked = true; }
            Require(genericAppDataBlocked, "Generic C:\\Users\\*\\AppData paths must be blocked by default.");

            // 2. Three-stage SHA-256 deduplication across nested folders, middle-byte collision differentiation, hard-link deduplication, and junction/offline skip.
            var folderA = Directory.CreateDirectory(Path.Combine(docsDir, "Photos", "2026")).FullName;
            var folderB = Directory.CreateDirectory(Path.Combine(docsDir, "Backup")).FullName;
            var folderSmall = Directory.CreateDirectory(Path.Combine(docsDir, "Small")).FullName;

            var bigPayload1 = new byte[160 * 1024];
            var bigPayload2 = new byte[160 * 1024];
            for (int i = 0; i < bigPayload1.Length; i++)
            {
                byte v = (byte)((i * 31 + 7) & 0xFF);
                bigPayload1[i] = v;
                bigPayload2[i] = v;
            }
            // Differ ONLY in the middle beyond the 64 KiB edge samples!
            bigPayload2[80 * 1024] ^= 0x5A;

            var dupBigA = Path.Combine(folderA, "video.bin");
            var dupBigB = Path.Combine(folderB, "video-copy.bin");
            var dupBigC = Path.Combine(folderSmall, "video-third.bin");
            var sameEdgeDiffMiddle = Path.Combine(folderB, "different-middle.bin");
            File.WriteAllBytes(dupBigA, bigPayload1);
            File.WriteAllBytes(dupBigB, bigPayload1);
            File.WriteAllBytes(dupBigC, bigPayload1);
            File.WriteAllBytes(sameEdgeDiffMiddle, bigPayload2);
            File.SetLastWriteTimeUtc(dupBigA, DateTime.UtcNow.AddDays(-5));
            File.SetLastWriteTimeUtc(dupBigB, DateTime.UtcNow.AddDays(-3));
            File.SetLastWriteTimeUtc(dupBigC, DateTime.UtcNow.AddDays(-1));

            var smallDupA = Path.Combine(folderA, "doc.txt");
            var smallDupB = Path.Combine(folderB, "doc-dup.txt");
            var medBytes = new byte[2048];
            for (int i = 0; i < medBytes.Length; i++) medBytes[i] = (byte)(i % 97);
            File.WriteAllBytes(smallDupA, medBytes);
            File.WriteAllBytes(smallDupB, medBytes);
            File.SetLastWriteTimeUtc(smallDupA, DateTime.UtcNow.AddDays(-4));
            File.SetLastWriteTimeUtc(smallDupB, DateTime.UtcNow.AddDays(-2));

            // Hard link pair must collapse into 1 physical file and NOT appear as a duplicate group.
            var hardOrig = Path.Combine(folderA, "hardlink-only.dat");
            var hardClone = Path.Combine(folderB, "hardlink-clone.dat");
            var hardBytes = new byte[4096];
            for (int i = 0; i < hardBytes.Length; i++) hardBytes[i] = 0x7E;
            File.WriteAllBytes(hardOrig, hardBytes);
            Require(CreateHardLink(hardClone, hardOrig, IntPtr.Zero), "Fixture must create NTFS hard link.");

            // Offline placeholder, zero-byte, and junction inside scan root must be skipped safely.
            var zeroA = Path.Combine(folderA, "empty1.txt");
            var zeroB = Path.Combine(folderB, "empty2.txt");
            File.WriteAllBytes(zeroA, new byte[0]);
            File.WriteAllBytes(zeroB, new byte[0]);
            var offlineDup = Path.Combine(folderA, "cloud.bin");
            File.WriteAllBytes(offlineDup, medBytes);
            File.SetAttributes(offlineDup, File.GetAttributes(offlineDup) | FileAttributes.Offline);
            var dupOutside = Path.Combine(outside, "leak.bin");
            File.WriteAllBytes(dupOutside, bigPayload1);
            var nestedJunction = Path.Combine(folderA, "linked-outside");
            MigrationJunction.Create(nestedJunction, outside);

            try
            {
                var scan = DuplicateFinder.Scan(docsDir, 512, CancellationToken.None, null, testEnv);
                Require(scan.SkippedHardLinks >= 1 && scan.SkippedLinksOrCloud >= 2,
                    "Scan must collapse hard links and skip junction/offline files.");
                Require(scan.Groups.Count == 2,
                    "Expected exactly 2 duplicate groups (big x3, med x2), excluding hard link, zero-byte, and middle-different file. Got " + scan.Groups.Count);
                Require(scan.Groups[0].FileBytes == bigPayload1.Length && scan.Groups[0].Entries.Count == 3 &&
                    scan.Groups[0].ReclaimableBytes == bigPayload1.Length * 2L &&
                    scan.Groups[1].FileBytes == medBytes.Length && scan.Groups[1].Entries.Count == 2 &&
                    !scan.Groups.Any(g => g.Entries.Any(e => e.Path == sameEdgeDiffMiddle || e.Path == hardOrig || e.Path == hardClone || e.Path == dupOutside)),
                    "Groups must sort by reclaimable bytes descending, exclude middle-differing/hardlink/junction files, and find all 3+2 copies.");

                // 3. Visible-group limit for ApplySmartSelection & selecting all files in any group blocked by Prepare().
                DuplicateFinder.ApplySmartSelection(scan, true, 1);
                Require(scan.Groups[0].Entries.Any(e => e.Selected) &&
                    scan.Groups[1].Entries.All(e => !e.Selected),
                    "ApplySmartSelection with maxGroups=1 must only select inside visible groups and clear hidden groups.");

                var bigGroup = scan.Groups[0];
                bool allSelectedBlocked = false;
                try { DuplicateFinder.Prepare(scan, bigGroup.Entries); }
                catch (InvalidOperationException) { allSelectedBlocked = true; }
                Require(allSelectedBlocked, "Prepare must reject selecting all copies in a duplicate group.");

                // 4. Smart selection keeps earliest copy per group and DryRun protects tampered files.
                DuplicateFinder.ApplySmartSelection(scan, true);
                Require(!bigGroup.Entries.First(e => e.Path == dupBigA).Selected &&
                    bigGroup.Entries.Count(e => e.Selected) == 2 &&
                    !scan.Groups[1].Entries.First(e => e.Path == smallDupA).Selected &&
                    scan.Groups[1].Entries.First(e => e.Path == smallDupB).Selected,
                    "ApplySmartSelection(keepEarliest:true) must keep oldest file in each group.");

                var selected = scan.Groups.SelectMany(g => g.Entries.Where(e => e.Selected)).ToList();
                var plan = DuplicateFinder.Prepare(scan, selected);

                // Mutate dupBigC to simulate TOCTOU modification after scan.
                File.WriteAllBytes(dupBigC, bigPayload2);
                var dry = DuplicateFinder.DryRun(plan, CancellationToken.None);
                Require(dry.MatchesSelection(scan), "Unchanged selection should retain the preview.");
                var selectedEntry = bigGroup.Entries.First(e => e.Selected);
                var keptEntry = bigGroup.Entries.First(e => !e.Selected);
                selectedEntry.Selected = false;
                Require(!dry.MatchesSelection(scan), "Unchecking must invalidate the preview.");
                keptEntry.Selected = true;
                Require(!dry.MatchesSelection(scan), "Swapping equal-size entries must invalidate the preview.");
                keptEntry.Selected = false;
                selectedEntry.Selected = true;
                Require(dry.Selected == 3 && dry.Eligible == 2 && dry.Skipped == 1 &&
                    new[] { dupBigA, dupBigB, dupBigC, smallDupA, smallDupB }.All(File.Exists),
                    "DryRun must flag tampered duplicate without deleting any file and keep plan usable.");

                // 5. Safe handle-level execution deletes only verified unchanged selected copies and blocks reuse.
                var outcome = DuplicateFinder.Execute(plan, CancellationToken.None);
                Require(outcome.Deleted == 2 && outcome.Skipped == 1 &&
                    outcome.DeletedBytes == bigPayload1.Length + medBytes.Length &&
                    File.Exists(dupBigA) && File.Exists(smallDupA) && File.Exists(dupBigC) &&
                    !File.Exists(dupBigB) && !File.Exists(smallDupB) &&
                    File.Exists(hardOrig) && File.Exists(hardClone) && File.Exists(dupOutside),
                    "Execute must delete only verified selected duplicates, keep earliest copy + tampered copy + hard links, and measure deleted bytes.");

                bool reusedBlocked = false;
                try { DuplicateFinder.Execute(plan, CancellationToken.None); }
                catch (InvalidOperationException) { reusedBlocked = true; }
                Require(reusedBlocked, "DuplicatePlan must be strictly single-use.");

                // 6. Mid-delete cancellation returns deleted stats + Cancelled=true + NotProcessed, and hardlinked entries (CanDelete=false) are rejected by Prepare.
                var cancelDir = Directory.CreateDirectory(Path.Combine(docsDir, "CancelGroup")).FullName;
                var cPayload = new byte[1024];
                for (int i = 0; i < cPayload.Length; i++) cPayload[i] = (byte)(255 - (i % 64));
                var cKeep = Path.Combine(cancelDir, "keep.dat");
                var cDel1 = Path.Combine(cancelDir, "del1.dat");
                var cDel2 = Path.Combine(cancelDir, "del2.dat");
                File.WriteAllBytes(cKeep, cPayload);
                File.WriteAllBytes(cDel1, cPayload);
                File.WriteAllBytes(cDel2, cPayload);
                File.SetLastWriteTimeUtc(cKeep, DateTime.UtcNow.AddDays(-3));
                File.SetLastWriteTimeUtc(cDel1, DateTime.UtcNow.AddDays(-2));
                File.SetLastWriteTimeUtc(cDel2, DateTime.UtcNow.AddDays(-1));

                var hardExtDir = Directory.CreateDirectory(Path.Combine(docsDir, "LinkedAndCopy")).FullName;
                var linkPayload = new byte[768];
                for (int i = 0; i < linkPayload.Length; i++) linkPayload[i] = 0x33;
                var outsideSeed = Path.Combine(outside, "ext-seed.bin");
                File.WriteAllBytes(outsideSeed, linkPayload);
                var insideLinked = Path.Combine(hardExtDir, "inside-linked.bin");
                var insidePlain = Path.Combine(hardExtDir, "inside-plain.bin");
                Require(CreateHardLink(insideLinked, outsideSeed, IntPtr.Zero), "Fixture must create hard link to outside seed.");
                File.WriteAllBytes(insidePlain, linkPayload);
                var secondSeed = Path.Combine(outside, "second-seed.bin");
                File.WriteAllBytes(secondSeed, linkPayload);
                Require(CreateHardLink(Path.Combine(hardExtDir, "second-linked.bin"), secondSeed, IntPtr.Zero),
                    "Need two distinct protected physical files for the estimate.");

                var scan2 = DuplicateFinder.Scan(docsDir, 512, CancellationToken.None, null, testEnv);
                var linkedGroup = scan2.Groups.Single(g => g.FileBytes == linkPayload.Length);
                Require(linkedGroup.Count == 3 && linkedGroup.ReclaimableBytes == linkPayload.Length,
                    "Two protected physical files and one plain copy can reclaim only one copy.");
                var protectedLinkedEntry = linkedGroup.Entries.Single(e => e.Path == insideLinked);
                var plainLinkedGroupEntry = linkedGroup.Entries.Single(e => e.Path == insidePlain);
                Require(!protectedLinkedEntry.CanDelete && plainLinkedGroupEntry.CanDelete,
                    "Hard-linked entry (Links > 1) must be marked CanDelete=false while plain duplicate remains CanDelete=true.");
                bool hardLinkedRejected = false;
                try { DuplicateFinder.Prepare(scan2, new[] { protectedLinkedEntry }); }
                catch (InvalidOperationException) { hardLinkedRejected = true; }
                Require(hardLinkedRejected, "Prepare must explicitly reject selecting an entry with Links > 1 (CanDelete=false).");
                var linkedPlan = DuplicateFinder.Prepare(scan2, new[] { plainLinkedGroupEntry });
                Require(DuplicateFinder.Execute(linkedPlan, CancellationToken.None).Deleted == 1 &&
                    File.Exists(insideLinked) && File.Exists(secondSeed), "Hard links may be verified keepers, never deletion targets.");

                var cancelGroup = scan2.Groups.Single(g => g.FileBytes == cPayload.Length);
                var cancelSelected = cancelGroup.Entries.Where(e => e.Path == cDel1 || e.Path == cDel2).ToList();
                var cancelPlan = DuplicateFinder.Prepare(scan2, cancelSelected);
                using (var cts = new CancellationTokenSource())
                {
                    int stepCount = 0;
                    var cancelOutcome = DuplicateFinder.Execute(cancelPlan, cts.Token, msg =>
                    {
                        stepCount++;
                        if (stepCount == 2) cts.Cancel();
                    });
                    Require(cancelOutcome.Cancelled && cancelOutcome.Deleted == 1 && cancelOutcome.NotProcessed == 1 &&
                        cancelOutcome.DeletedBytes == cPayload.Length &&
                        File.Exists(cKeep) && !File.Exists(cDel1) && File.Exists(cDel2),
                        "Mid-execution cancellation must preserve partial Deleted count, DeletedBytes, Cancelled=true, and NotProcessed count.");
                }

                DuplicateKeeperChecks(docsDir, testEnv);
                Console.WriteLine("PASS: duplicate finder enforces protected roots, 3-stage SHA-256, hardlink exclusion, >=1 kept invariant, DryRun, cancellation stats, and verified deletion.");
            }
            finally
            {
                if (Directory.Exists(nestedJunction)) Directory.Delete(nestedJunction);
                if (File.Exists(offlineDup)) File.SetAttributes(offlineDup, FileAttributes.Normal);
            }
        }
        finally
        {
            if (Directory.Exists(junctionRoot)) Directory.Delete(junctionRoot);
        }
    }

    private static void DuplicateKeeperChecks(string root, DuplicatePathEnvironment env)
    {
        foreach (var mode in new[] { "missing", "changed", "replaced", "late", "locked", "fallback", "pinned" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "keeper-" + mode)).FullName;
            var keep = Path.Combine(dir, "keep.bin");
            var candidate = Path.Combine(dir, "candidate.bin");
            var alternate = Path.Combine(dir, "alternate.bin");
            var data = new byte[4096];
            File.WriteAllBytes(keep, data);
            File.WriteAllBytes(candidate, data);
            if (mode == "fallback") File.WriteAllBytes(alternate, data);
            var scan = DuplicateFinder.Scan(dir, 512, CancellationToken.None, null, env);
            var entries = scan.Groups.Single().Entries;
            var plan = DuplicateFinder.Prepare(scan, entries.Where(e => e.Path == candidate));
            if (mode == "missing" || mode == "fallback") File.Delete(keep);
            if (mode == "changed") File.WriteAllBytes(keep, Enumerable.Repeat((byte)1, data.Length).ToArray());
            if (mode == "replaced")
            {
                File.Move(keep, keep + ".old");
                File.WriteAllBytes(keep, data);
            }
            bool canDelete = mode == "fallback" || mode == "pinned";
            using (var busy = mode == "locked" ? File.Open(keep, FileMode.Open, FileAccess.Write, FileShare.ReadWrite) : null)
            {
                var rehearsal = DuplicateFinder.DryRun(plan, CancellationToken.None);
                Require(rehearsal.Eligible == (canDelete || mode == "late" ? 1 : 0) && File.Exists(candidate),
                    "Dry run must verify an independent keeper: " + mode);
                if (mode == "late") File.Delete(keep);
                bool locked = false;
                var result = DuplicateFinder.Execute(plan, CancellationToken.None, line =>
                {
                    if (mode != "pinned") return;
                    try { File.WriteAllText(keep, "changed"); }
                    catch (IOException) { locked = true; }
                });
                Require(result.Deleted == (canDelete ? 1 : 0) && result.Skipped == (canDelete ? 0 : 1) &&
                    (canDelete ? !File.Exists(candidate) : File.ReadAllBytes(candidate).SequenceEqual(data)),
                    "Deletion must preserve a verified copy: " + mode);
                if (mode == "pinned")
                    Require(locked && File.ReadAllBytes(keep).SequenceEqual(data), "Keeper must stay locked during deletion.");
            }
        }
        Console.WriteLine("PASS: keeper loss, mutation, replacement, late loss, writer exclusion, fallback and pinning.");
    }

    private static void AuditRegressionChecks(string root)
    {
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };
        var token = CancellationToken.None;
        foreach (string mode in new[] { "late", "exclude", "changed", "complete", "partial" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "venv-" + mode)).FullName;
            File.WriteAllText(Path.Combine(folder, "pyproject.toml"), "[project]");
            var venv = Directory.CreateDirectory(Path.Combine(folder, ".venv")).FullName;
            var lib = Directory.CreateDirectory(Path.Combine(venv, "Lib")).FullName;
            var cfg = Path.Combine(venv, "pyvenv.cfg");
            var first = Path.Combine(lib, "first.py");
            var other = Path.Combine(lib, "other.py");
            File.WriteAllText(cfg, "home=fixture");
            File.WriteAllText(first, "old");
            File.WriteAllText(other, "data");
            var scan = BuildArtifactCleaner.Scan(folder, token, null, env, () =>
                mode == "partial" && Directory.GetFiles(lib).Length == 1 ?
                DirectoryProtection.Unverifiable("fixture stop") : new DirectoryProtection());
            var plan = BuildArtifactCleaner.Prepare(scan, scan.Items);
            if (mode == "changed") File.WriteAllText(first, "replacement");
            var dry = BuildArtifactCleaner.DryRun(plan, token);
            if (mode == "late") File.WriteAllText(Path.Combine(lib, "new.py"), "keep");
            if (mode == "exclude") plan.LockedItems.Single().Files.Single(f => f.Path == first).Excluded = true;
            if (mode == "changed" || mode == "exclude")
                Require(plan.ActiveLockedFileCount == 1 && plan.ActiveLockedBytes == 4 &&
                    (mode != "changed" || dry.EligibleBytes == 4), "Exclude invalid files and retained cfg from totals.");
            var log = new CleanupAuditLog(Path.Combine(folder, "audit.json"));
            var outcome = BuildArtifactCleaner.Execute(plan, token, null, log);
            if (mode == "complete") Require(!Directory.Exists(venv), "Complete cleanup must remove cfg last.");
            else Require(File.Exists(cfg), "Must preserve pyvenv.cfg: " + mode);
            if (mode == "late") Require(File.Exists(Path.Combine(lib, "new.py")), "Late file deleted.");
            if (mode == "partial")
            {
                string warning;
                var audit = log.TryRead(out warning).Single();
                Require(outcome.DeletedFiles == 1 && outcome.Failure != null && audit.DeletedCount == 1 &&
                    audit.Details.Any(d => d.Contains("fixture stop")) && outcome.RemainingItems.ContainsKey(venv),
                    "Interrupted artifact cleanup must retain the audit and remaining tree.");
            }
        }
        Console.WriteLine("PASS: 04 late venv additions and complete cleanup.");
        Console.WriteLine("PASS: 05 eligibility and marker accounting.");
        var dup = Directory.CreateDirectory(Path.Combine(root, "audit-dup")).FullName;
        foreach (var name in new[] { "a", "b", "c" }) File.WriteAllBytes(Path.Combine(dup, name), new byte[4096]);
        var duplicates = DuplicateFinder.Scan(dup, 512, token, null, env, () =>
            Directory.GetFiles(dup).Length < 3 ? DirectoryProtection.Unverifiable("dup stop") : new DirectoryProtection());
        var dupLog = new CleanupAuditLog(Path.Combine(root, "dup-audit.json"));
        var deleted = DuplicateFinder.Execute(DuplicateFinder.Prepare(duplicates, duplicates.Groups.Single().Entries.Take(2)),
            token, null, dupLog);
        string note;
        var entry = dupLog.TryRead(out note).Single();
        Require(deleted.Deleted == 1 && deleted.NotProcessed == 1 && deleted.Failure != null &&
            entry.DeletedCount == 1 && entry.Details.Any(d => d.Contains("dup stop")), "Lost interrupted duplicate audit.");
        Console.WriteLine("PASS: 06 both cleaners audit partial deletion and stop.");
        var path = Path.Combine(root, "broken-audit.json");
        var broken = new CleanupAuditLog(path);
        File.WriteAllText(path, "{broken");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Require(broken.TryAppend(new CleanupAuditEntry { Module = "blocked" }) != null &&
                File.ReadAllText(path) == "{broken", "Failed archive must not overwrite.");
        Require(broken.TryAppend(new CleanupAuditEntry { Module = "new" }) != null &&
            File.ReadAllText(Directory.GetFiles(root, "broken-audit.json.corrupt-*.bak").Single()) == "{broken" &&
            broken.TryRead(out note).Single().Module == "new", "Corrupt archive missing.");
        Console.WriteLine("PASS: 12 atomic audit archive and blocked archive.");
    }

    private static void FinalGuardChecks(string root)
    {
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };
        var token = CancellationToken.None;
        foreach (var mode in new[] { "repo", "worktree", "lateRepo", "lateGit", "marker", "newMarker", "protect", "swap", "exclude" })
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, "guard-" + mode)).FullName;
            var project = Directory.CreateDirectory(Path.Combine(workspace, "app")).FullName;
            var mods = Directory.CreateDirectory(Path.Combine(project, "node_modules")).FullName;
            var pkg = Directory.CreateDirectory(Path.Combine(mods, "pkg")).FullName;
            var file = Path.Combine(pkg, "source.js");
            var marker = Path.Combine(project, "package.json");
            File.WriteAllText(marker, "{}");
            File.WriteAllText(file, "source");
            File.WriteAllText(Path.Combine(mods, "clean.js"), "abc");
            var git = Path.Combine(pkg, ".git");
            if (mode == "repo") WriteGitIndexV2(Path.Combine(Directory.CreateDirectory(git).FullName, "index"), "source.js");
            if (mode == "worktree") File.WriteAllText(git, "gitdir: ../unavailable");
            var policy = new DirectoryProtection();
            var scan = BuildArtifactCleaner.Scan(workspace, token, null, env, () => policy);
            var plan = BuildArtifactCleaner.Prepare(scan, new[] { scan.Items.Single(i => i.Path == mods) });
            if (mode == "exclude") plan.LockedItems.Single().Files.Single(f => f.Path == file).Excluded = true;
            if (mode == "repo" || mode == "worktree" || mode == "exclude")
                Require(BuildArtifactCleaner.DryRun(plan, token).EligibleBytes == 3, "Incorrect preview " + mode);
            if (mode == "protect") policy = new DirectoryProtection(new[] { pkg });
            if (mode == "swap") { Directory.Move(pkg, pkg + "-old"); Directory.CreateDirectory(pkg); }
            BuildArtifactCleaner.Execute(plan, token, message =>
            {
                if (mode == "lateRepo") Directory.CreateDirectory(git);
                if (mode == "lateGit") WriteGitIndexV2(Path.Combine(Directory.CreateDirectory(Path.Combine(project, ".git")).FullName, "index"), "node_modules/pkg/source.js");
                if (mode == "marker") File.Delete(marker);
                if (mode == "newMarker") File.WriteAllText(marker, "changed");
            });
            Require(Directory.Exists(pkg) && (mode == "swap" ? File.Exists(Path.Combine(pkg + "-old", "source.js")) :
                File.Exists(file)), "Deleted protected data " + mode);
        }
        var dup = Directory.CreateDirectory(Path.Combine(root, "late-dup")).FullName;
        foreach (var f in new[] { "a", "b", "c" }) File.WriteAllBytes(Path.Combine(dup, f), new byte[4096]);
        var current = new DirectoryProtection();
        var found = DuplicateFinder.Scan(dup, 512, token, null, env, () => current);
        var selected = found.Groups.Single().Entries.Take(2).ToList();
        var result = DuplicateFinder.Execute(DuplicateFinder.Prepare(found, selected), token,
            msg => current = new DirectoryProtection(new[] { dup }));
        Require(result.Deleted == 0 && Directory.GetFiles(dup).Length == 3, "Must refresh protection after progress.");
        Console.WriteLine("PASS: nested Git, late tracking, project marker, migration changes, directory replacement and exclusions.");
    }

    private static void BuildArtifactV121Checks(string root)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(root, "v121-artifact-checks")).FullName;
        var env = new DuplicatePathEnvironment
        {
            WindowsDir = Path.Combine(sandbox, "Win"),
            ProgramFiles = Path.Combine(sandbox, "PF"),
            ProgramFilesX86 = Path.Combine(sandbox, "PF86"),
            ProgramData = Path.Combine(sandbox, "PD"),
            UserProfile = Path.Combine(sandbox, "User"),
            LocalAppData = Path.Combine(sandbox, @"User\AppData\Local"),
            RoamingAppData = Path.Combine(sandbox, @"User\AppData\Roaming"),
            BlockGenericUsersAppData = false
        };
        var ws = Directory.CreateDirectory(Path.Combine(sandbox, "Work")).FullName;
        var oldUtc = DateTime.UtcNow.AddDays(-60);

        // 1a. Standard .git/index (v2) blocks artifact dirs containing tracked files while allowing untracked artifact dirs.
        var gitRepo = Directory.CreateDirectory(Path.Combine(ws, "tracked-repo")).FullName;
        var gitDotDir = Directory.CreateDirectory(Path.Combine(gitRepo, ".git")).FullName;
        WriteGitIndexV2(Path.Combine(gitDotDir, "index"), "dist/app.js", "sub/bin/run.sh");
        var corrupt = File.ReadAllBytes(Path.Combine(gitDotDir, "index"));
        corrupt[74] ^= 1;
        Require(GitIndexReader.ParseIndexBytes(gitRepo, gitDotDir, corrupt).IsUnverifiable, "Damaged index accepted.");
        Require(GitIndexReader.ParseIndexBytes(gitRepo, gitDotDir, corrupt.Concat(new byte[12]).ToArray()).IsUnverifiable,
            "Unknown digest accepted.");
        Console.WriteLine("PASS: 03 Git checksum mismatch and unsupported digest.");
        File.WriteAllText(Path.Combine(gitRepo, "package.json"), "{}");
        var trackedDist = Directory.CreateDirectory(Path.Combine(gitRepo, "dist")).FullName;
        var trackedAppJs = Path.Combine(trackedDist, "app.js");
        File.WriteAllText(trackedAppJs, "console.log('hand-written');");
        File.WriteAllBytes(Path.Combine(trackedDist, "bundle.js"), new byte[1024]);
        var subDotNet = Directory.CreateDirectory(Path.Combine(gitRepo, "sub")).FullName;
        File.WriteAllText(Path.Combine(subDotNet, "Tool.csproj"), "<Project/>");
        var trackedBin = Directory.CreateDirectory(Path.Combine(subDotNet, "bin")).FullName;
        File.WriteAllText(Path.Combine(trackedBin, "run.sh"), "#!/bin/sh\n");
        var subFrontend = Directory.CreateDirectory(Path.Combine(gitRepo, "frontend")).FullName;
        File.WriteAllText(Path.Combine(subFrontend, "package.json"), "{}");
        var untrackedDist = Directory.CreateDirectory(Path.Combine(subFrontend, "dist")).FullName;
        File.WriteAllBytes(Path.Combine(untrackedDist, "chunk.js"), new byte[512]);

        // 1b. Git worktree .git text file (gitdir:) blocks tracked dist/.
        var externalGitStore = Directory.CreateDirectory(Path.Combine(sandbox, "external-git-store", "wt1")).FullName;
        WriteGitIndexV2(Path.Combine(externalGitStore, "index"), "dist/wt.js");
        var wtRepo = Directory.CreateDirectory(Path.Combine(ws, "worktree-repo")).FullName;
        File.WriteAllText(Path.Combine(wtRepo, ".git"), "gitdir: ..\\..\\external-git-store\\wt1\n");
        File.WriteAllText(Path.Combine(wtRepo, "package.json"), "{}");
        var wtDist = Directory.CreateDirectory(Path.Combine(wtRepo, "dist")).FullName;
        File.WriteAllText(Path.Combine(wtDist, "wt.js"), "console.log('wt');");

        // 1c. Unsupported .git/index v4 triggers Fail-Closed block.
        var v4Repo = Directory.CreateDirectory(Path.Combine(ws, "v4-repo")).FullName;
        var v4Git = Directory.CreateDirectory(Path.Combine(v4Repo, ".git")).FullName;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(new byte[] { (byte)'D', (byte)'I', (byte)'R', (byte)'C' });
            WriteUInt32BigEndian(bw, 4);
            WriteUInt32BigEndian(bw, 0);
            using (var sha = System.Security.Cryptography.SHA1.Create()) bw.Write(sha.ComputeHash(ms.ToArray()));
            File.WriteAllBytes(Path.Combine(v4Git, "index"), ms.ToArray());
        }
        File.WriteAllText(Path.Combine(v4Repo, "package.json"), "{}");
        var v4Dist = Directory.CreateDirectory(Path.Combine(v4Repo, "dist")).FullName;
        File.WriteAllBytes(Path.Combine(v4Dist, "out.js"), new byte[256]);

        var gitScan = BuildArtifactCleaner.Scan(ws, CancellationToken.None, null, env);
        var eTrackedDist = gitScan.Items.Single(i => i.Path == trackedDist);
        var eTrackedBin = gitScan.Items.Single(i => i.Path == trackedBin);
        var eUntrackedDist = gitScan.Items.Single(i => i.Path == untrackedDist);
        var eWtDist = gitScan.Items.Single(i => i.Path == wtDist);
        var eV4Dist = gitScan.Items.Single(i => i.Path == v4Dist);

        Require(!eTrackedDist.CanDelete && eTrackedDist.BlockReason.Contains("包含受版本控制文件") &&
            !eTrackedBin.CanDelete && eTrackedBin.BlockReason.Contains("包含受版本控制文件") &&
            eUntrackedDist.CanDelete && !eWtDist.CanDelete && eWtDist.BlockReason.Contains("包含受版本控制文件") &&
            !eV4Dist.CanDelete && eV4Dist.BlockReason.Contains("不受支持"),
            "BuildArtifactCleaner must block Git-tracked artifacts (dir & worktree) and fail-closed on unsupported .git/index v4 while allowing untracked sub-artifacts.");

        foreach (var blocked in new[] { eTrackedDist, eTrackedBin, eWtDist, eV4Dist })
        {
            bool prepBlocked = false;
            try { BuildArtifactCleaner.Prepare(gitScan, new[] { blocked }); }
            catch (IOException) { prepBlocked = true; }
            Require(prepBlocked, "Prepare must reject blocked Git artifact: " + blocked.Path);
        }

        // 2. Post-Prepare newly created files inside an approved artifact directory must NEVER be deleted by Execute.
        var postWs = Directory.CreateDirectory(Path.Combine(sandbox, "PostPrepareWork")).FullName;
        var postProj = Directory.CreateDirectory(Path.Combine(postWs, "snap-proj")).FullName;
        File.WriteAllText(Path.Combine(postProj, "package.json"), "{}");
        var postMods = Directory.CreateDirectory(Path.Combine(postProj, "node_modules")).FullName;
        var postSub = Directory.CreateDirectory(Path.Combine(postMods, "sub")).FullName;
        var lockedA = Path.Combine(postMods, "old-a.js");
        var lockedB = Path.Combine(postSub, "old-b.js");
        File.WriteAllBytes(lockedA, new byte[1024]);
        File.WriteAllBytes(lockedB, new byte[512]);
        File.SetLastWriteTimeUtc(lockedA, oldUtc);
        File.SetLastWriteTimeUtc(lockedB, oldUtc);

        var postScan = BuildArtifactCleaner.Scan(postWs, CancellationToken.None, null, env);
        var postEntry = postScan.Items.Single(i => i.Path == postMods);
        var postPlan = BuildArtifactCleaner.Prepare(postScan, new[] { postEntry });
        int extraPreviewCount;
        var limitedPreview = postPlan.LockedFilePreviewLines(1, out extraPreviewCount);
        Require(postPlan.LockedFileCount == 2 && limitedPreview.Count == 1 &&
            limitedPreview[0].Contains("old-a.js") && extraPreviewCount == 1,
            "BuildArtifactPlan must record exact LockedFileCount and sort LockedFilePreviewLines descending by size.");
        var postDry = BuildArtifactCleaner.DryRun(postPlan, CancellationToken.None);
        Require(postDry.Eligible == 1 && postDry.EligibleBytes == 1536, "DryRun must verify locked files at Prepare size.");

        var newAfterPreviewSub = Path.Combine(postSub, "new-after-preview.txt");
        var newAfterPreviewRoot = Path.Combine(postMods, "new-root.txt");
        File.WriteAllText(newAfterPreviewSub, "written-after-preview");
        File.WriteAllText(newAfterPreviewRoot, "written-root-after-preview");

        var postOutcome = BuildArtifactCleaner.Execute(postPlan, CancellationToken.None);
        BuildArtifactRemainingSnapshot postRem;
        Require(!File.Exists(lockedA) && !File.Exists(lockedB) &&
            File.Exists(newAfterPreviewSub) && File.Exists(newAfterPreviewRoot) &&
            postOutcome.DeletedFiles == 2 && postOutcome.DeletedBytes == 1536 &&
            postOutcome.SkippedItems == 1 &&
            postOutcome.RemainingItems.TryGetValue(postMods, out postRem) && postRem.TotalFileCountRaw == 2,
            "Execute must delete ONLY files locked during Prepare and never delete files written after preview.");

        // 3. Rust cross-compilation target\<triple>\release + Cargo.toml/pom.xml coexistence + target\doc\release non-triple.
        var rustWs = Directory.CreateDirectory(Path.Combine(sandbox, "RustCrossWork")).FullName;
        var dualProj = Directory.CreateDirectory(Path.Combine(rustWs, "dual-rust-maven")).FullName;
        File.WriteAllText(Path.Combine(dualProj, "Cargo.toml"), "[package]\nname=\"dual\"");
        File.WriteAllText(Path.Combine(dualProj, "pom.xml"), "<project/>");
        var dualTarget = Directory.CreateDirectory(Path.Combine(dualProj, "target")).FullName;
        var hostRelease = Path.Combine(Directory.CreateDirectory(Path.Combine(dualTarget, "release")).FullName, "host.exe");
        var wasmRelease = Path.Combine(Directory.CreateDirectory(Path.Combine(dualTarget, "wasm32-unknown-unknown", "release")).FullName, "app.wasm");
        var hostDebug = Path.Combine(Directory.CreateDirectory(Path.Combine(dualTarget, "debug")).FullName, "host.obj");
        var wasmDebug = Path.Combine(Directory.CreateDirectory(Path.Combine(dualTarget, "wasm32-unknown-unknown", "debug")).FullName, "app.obj");
        var docRelease = Path.Combine(Directory.CreateDirectory(Path.Combine(dualTarget, "doc", "release")).FullName, "index.html");
        File.WriteAllBytes(hostRelease, new byte[2048]);
        File.WriteAllBytes(wasmRelease, new byte[4096]);
        File.WriteAllBytes(hostDebug, new byte[1024]);
        File.WriteAllBytes(wasmDebug, new byte[512]);
        File.WriteAllBytes(docRelease, new byte[256]);
        foreach (var f in new[] { hostRelease, wasmRelease, hostDebug, wasmDebug, docRelease })
            File.SetLastWriteTimeUtc(f, oldUtc);

        var rustScan = BuildArtifactCleaner.Scan(rustWs, CancellationToken.None, null, env, keepRustRelease: true);
        var dualEntry = rustScan.Items.Single(i => i.Path == dualTarget);
        Require(dualEntry.IsRustCargoTarget && dualEntry.MarkerFile == "Cargo.toml + pom.xml" &&
            dualEntry.RustReleaseBytes == 6144 && dualEntry.Bytes == 1792,
            "Cargo.toml + pom.xml coexistence must preserve Rust target protection and include cross-compile target\\<triple>\\release while excluding target\\doc\\release.");

        var dualPlan = BuildArtifactCleaner.Prepare(rustScan, new[] { dualEntry }, keepRustRelease: true);
        var dualDry = BuildArtifactCleaner.DryRun(dualPlan, CancellationToken.None);
        Require(dualDry.Eligible == 1 && dualDry.EligibleBytes == 1792,
            "DryRun with cross-compile release must estimate 1792 cleanable bytes.");

        var dualOutcome = BuildArtifactCleaner.Execute(dualPlan, CancellationToken.None);
        BuildArtifactRemainingSnapshot dualRem;
        Require(dualOutcome.DeletedItems == 1 && dualOutcome.PreservedRustReleaseCount == 2 &&
            dualOutcome.DeletedBytes == 1792 &&
            File.Exists(hostRelease) && File.Exists(wasmRelease) &&
            !File.Exists(hostDebug) && !File.Exists(wasmDebug) && !File.Exists(docRelease) &&
            dualOutcome.RemainingItems.TryGetValue(dualTarget, out dualRem) &&
            dualRem.TotalBytesRaw == 6144 && dualRem.RustReleaseBytes == 6144,
            "Execute must preserve both target\\release and target\\wasm32-unknown-unknown\\release while removing debug and doc artifacts.");

        // 4. CleanupEngine NTFS case-insensitive path matching (lowercase drive letter & mismatched folder case).
        var caseParent = Directory.CreateDirectory(Path.Combine(sandbox, "CaseParent")).FullName;
        var caseTarget = Directory.CreateDirectory(Path.Combine(caseParent, "MixedCaseCache")).FullName;
        var staleCaseFile = OldFile(caseTarget, "old-case.tmp", 512);
        var mismatchedCaseSource = Char.ToLowerInvariant(caseParent[0]) +
            caseTarget.Substring(1).Replace("MixedCaseCache", "mixedcasecache");
        var caseEngine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root),
            new[] { new CleanupSource("case", "CaseTmp", mismatchedCaseSource) }, false);
        var casePreview = caseEngine.Preview(CancellationToken.None);
        Require(casePreview.Items.Single().Count == 1, "CleanupEngine must inspect paths case-insensitively on NTFS.");
        var casePlan = caseEngine.Prepare(new[] { "case" }, CancellationToken.None);
        var caseDry = caseEngine.DryRun(casePlan, casePlan.Files, CancellationToken.None);
        var caseOutcome = caseEngine.Execute(casePlan, CancellationToken.None, null, casePlan.Files);
        Require(caseDry.Eligible == 1 && caseOutcome.Deleted == 1 && !File.Exists(staleCaseFile),
            "CleanupEngine DryRun and Execute must succeed even when CleanupSource uses different drive/folder casing.");

        // 5. Git split-index ("link" extension) triggers Fail-Closed Unverifiable while standard "TREE" extension passes.
        var splitRepo = Directory.CreateDirectory(Path.Combine(ws, "split-index-repo")).FullName;
        var splitGit = Directory.CreateDirectory(Path.Combine(splitRepo, ".git")).FullName;
        WriteGitIndexV2WithExtension(Path.Combine(splitGit, "index"), new[] { "src/keep.ts" }, "link", new byte[8]);
        File.WriteAllText(Path.Combine(splitRepo, "package.json"), "{}");
        var splitDist = Directory.CreateDirectory(Path.Combine(splitRepo, "dist")).FullName;
        File.WriteAllBytes(Path.Combine(splitDist, "bundle.js"), new byte[256]);
        var splitSnapshot = GitIndexReader.ReadForRepo(splitRepo);
        Require(splitSnapshot.IsUnverifiable && splitSnapshot.UnverifiableReason.Contains("split-index"),
            "GitIndexReader must mark split-index ('link' extension) as Unverifiable.");

        var treeRepo = Directory.CreateDirectory(Path.Combine(ws, "tree-ext-repo")).FullName;
        var treeGit = Directory.CreateDirectory(Path.Combine(treeRepo, ".git")).FullName;
        WriteGitIndexV2WithExtension(Path.Combine(treeGit, "index"), new[] { "src/keep.ts" }, "TREE", new byte[6]);
        File.WriteAllText(Path.Combine(treeRepo, "package.json"), "{}");
        var treeDist = Directory.CreateDirectory(Path.Combine(treeRepo, "dist")).FullName;
        File.WriteAllBytes(Path.Combine(treeDist, "out.js"), new byte[256]);

        // 6. Non-Git generic directories (dist, build, bin, obj) require manual review and are skipped by default auto-selection.
        var nonGitRoot = Directory.CreateDirectory(Path.Combine(sandbox, "NonGitWorkspace")).FullName;
        var nonGitProj = Directory.CreateDirectory(Path.Combine(nonGitRoot, "plain-app")).FullName;
        File.WriteAllText(Path.Combine(nonGitProj, "package.json"), "{}");
        File.WriteAllText(Path.Combine(nonGitProj, "App.csproj"), "<Project/>");
        var ngModules = Directory.CreateDirectory(Path.Combine(nonGitProj, "node_modules")).FullName;
        var ngDist = Directory.CreateDirectory(Path.Combine(nonGitProj, "dist")).FullName;
        var ngBin = Directory.CreateDirectory(Path.Combine(nonGitProj, "bin")).FullName;
        var ngObj = Directory.CreateDirectory(Path.Combine(nonGitProj, "obj")).FullName;
        File.WriteAllBytes(Path.Combine(ngModules, "mod.js"), new byte[512]);
        File.WriteAllBytes(Path.Combine(ngDist, "app.js"), new byte[512]);
        File.WriteAllBytes(Path.Combine(ngBin, "app.dll"), new byte[512]);
        File.WriteAllBytes(Path.Combine(ngObj, "app.pdb"), new byte[512]);

        var splitAndTreeScan = BuildArtifactCleaner.Scan(ws, CancellationToken.None, null, env);
        var splitEntry = splitAndTreeScan.Items.Single(i => i.Path == splitDist);
        var treeEntry = splitAndTreeScan.Items.Single(i => i.Path == treeDist);
        Require(!splitEntry.CanDelete && splitEntry.BlockReason.Contains("split-index") &&
            treeEntry.CanDelete && treeEntry.HasGitRepo && treeEntry.RequiresManualReview &&
            treeEntry.ManualReviewNotice.Contains("通用构建目录"),
            "BuildArtifactCleaner must block split-index repos while flagging untracked generic dist even inside verified Git repos.");
        bool splitPrepBlocked = false;
        try { BuildArtifactCleaner.Prepare(splitAndTreeScan, new[] { splitEntry }); }
        catch (IOException) { splitPrepBlocked = true; }
        Require(splitPrepBlocked, "Prepare must block split-index artifact.");

        var ngScan = BuildArtifactCleaner.Scan(nonGitRoot, CancellationToken.None, null, env);
        var eNgMod = ngScan.Items.Single(i => i.Path == ngModules);
        var eNgDist = ngScan.Items.Single(i => i.Path == ngDist);
        var eNgBin = ngScan.Items.Single(i => i.Path == ngBin);
        var eNgObj = ngScan.Items.Single(i => i.Path == ngObj);
        Require(!eNgMod.RequiresManualReview && eNgMod.CanDelete &&
            eNgDist.RequiresManualReview && eNgDist.CanDelete && eNgDist.ManualReviewNotice.Contains("非 Git 项目通用目录") &&
            eNgBin.RequiresManualReview && eNgObj.RequiresManualReview,
            "Non-Git generic dirs (dist/bin/obj) must require manual review while node_modules remains auto-selectable.");
        BuildArtifactCleaner.ApplyDefaultSelection(ngScan.Items, ngScan.Items);
        Require(eNgMod.Selected && !eNgDist.Selected && !eNgBin.Selected && !eNgObj.Selected,
            "ApplyDefaultSelection must select node_modules and leave non-Git dist/bin/obj unchecked.");
        BuildArtifactCleaner.ApplyDefaultSelection(splitAndTreeScan.Items, new[] { treeEntry });
        Require(!treeEntry.Selected,
            "Untracked generic dist inside a Git repo must NOT be auto-selected by ApplyDefaultSelection.");

        // Manually checking the generic Git dist allows Prepare + DryRun (with exact file preview) + Execute.
        treeEntry.Selected = true;
        var treePlan = BuildArtifactCleaner.Prepare(splitAndTreeScan, new[] { treeEntry });
        int treeExtra;
        var treePreview = treePlan.LockedFilePreviewLines(50, out treeExtra);
        Require(treePlan.LockedFileCount == 1 && treeExtra == 0 && treePreview.Count == 1 && treePreview[0].Contains("out.js"),
            "LockedFilePreviewLines must expose concrete file paths for manual review.");
        var treeDry = BuildArtifactCleaner.DryRun(treePlan, CancellationToken.None);
        var treeOutcome = BuildArtifactCleaner.Execute(treePlan, CancellationToken.None);
        Require(treeDry.Eligible == 1 && treeOutcome.DeletedItems == 1 && !Directory.Exists(treeDist),
            "Manually selected generic dist inside verified Git repo must preview and delete cleanly.");

        // 7. v1.3.3: searchable locked files + per-file exclusion preserves excluded files & ancestors, and all-excluded deletes 0.
        var exWs = Directory.CreateDirectory(Path.Combine(sandbox, "ExcludeSearchWork")).FullName;
        var exProj = Directory.CreateDirectory(Path.Combine(exWs, "ex-proj")).FullName;
        File.WriteAllText(Path.Combine(exProj, "package.json"), "{}");
        var exMods = Directory.CreateDirectory(Path.Combine(exProj, "node_modules")).FullName;
        var exNested = Directory.CreateDirectory(Path.Combine(exMods, "nested")).FullName;
        var exBig = Path.Combine(exMods, "big.js");
        var exOther = Path.Combine(exMods, "other.js");
        var exKeep = Path.Combine(exNested, "keep-me.sh");
        File.WriteAllBytes(exBig, new byte[4096]);
        File.WriteAllBytes(exOther, new byte[256]);
        File.WriteAllBytes(exKeep, new byte[64]);
        foreach (var f in new[] { exBig, exOther, exKeep })
            File.SetLastWriteTimeUtc(f, oldUtc);

        var exScan = BuildArtifactCleaner.Scan(exWs, CancellationToken.None, null, env);
        var exEntry = exScan.Items.Single(i => i.Path == exMods);
        var exPlan = BuildArtifactCleaner.Prepare(exScan, new[] { exEntry });
        int searchTotal;
        var searchHits = exPlan.SearchLockedFiles("keep-me", 50, out searchTotal);
        Require(exPlan.LockedFileCount == 3 && searchTotal == 1 && searchHits.Count == 1 &&
            searchHits[0].Path == exKeep && searchHits[0].RelativePath.Contains("keep-me.sh"),
            "SearchLockedFiles must match small files beyond any top-N cap by keyword.");

        searchHits[0].Excluded = true;
        Require(exPlan.ActiveLockedFileCount == 2 && exPlan.ExcludedLockedFileCount == 1 && exPlan.ActiveLockedBytes == 4352,
            "Excluding a locked file must update ActiveLockedFileCount and ActiveLockedBytes dynamically.");

        var exOutcome = BuildArtifactCleaner.Execute(exPlan, CancellationToken.None);
        Require(!File.Exists(exBig) && !File.Exists(exOther) &&
            File.Exists(exKeep) && Directory.Exists(exNested) && Directory.Exists(exMods) &&
            exOutcome.DeletedFiles == 2 && exOutcome.DeletedBytes == 4352 && exOutcome.SkippedItems == 1,
            "Execute must preserve user-excluded files and their ancestor directories while deleting remaining active locked files.");

        // Rescan remaining item with only keep-me.sh, exclude all locked files, and confirm Execute deletes nothing.
        var allExScan = BuildArtifactCleaner.Scan(exWs, CancellationToken.None, null, env);
        var allExEntry = allExScan.Items.Single(i => i.Path == exMods);
        var allExPlan = BuildArtifactCleaner.Prepare(allExScan, new[] { allExEntry });
        int allTotal;
        var allHits = allExPlan.SearchLockedFiles("", 50, out allTotal);
        Require(allTotal == 1 && allHits.Count == 1, "Remaining item should contain 1 locked file.");
        allHits[0].Excluded = true;
        Require(allExPlan.ActiveLockedFileCount == 0 && allExPlan.ActiveLockedBytes == 0,
            "Excluding all locked files must report 0 active files and bytes.");
        var allExOutcome = BuildArtifactCleaner.Execute(allExPlan, CancellationToken.None);
        Require(allExOutcome.DeletedFiles == 0 && allExOutcome.DeletedItems == 0 &&
            allExOutcome.SkippedItems == 1 && File.Exists(exKeep),
            "Execute with all locked files excluded must skip the item, delete zero files, and preserve disk state.");

        // 8. v1.3.5: mandatory lowercase Git index extension ('sdir') must fail-closed.
        var sdirWs = Directory.CreateDirectory(Path.Combine(sandbox, "SdirWork")).FullName;
        var sdirRepo = Directory.CreateDirectory(Path.Combine(sdirWs, "sdir-repo")).FullName;
        var sdirGit = Directory.CreateDirectory(Path.Combine(sdirRepo, ".git")).FullName;
        WriteGitIndexV2WithExtension(Path.Combine(sdirGit, "index"), new string[0], "sdir", new byte[4]);
        File.WriteAllText(Path.Combine(sdirRepo, "package.json"), "{}");
        var sdirDist = Directory.CreateDirectory(Path.Combine(sdirRepo, "dist")).FullName;
        File.WriteAllBytes(Path.Combine(sdirDist, "out.js"), new byte[128]);
        var invalidExt = Path.Combine(root, "invalid-ext.bin");
        WriteGitIndexV2WithExtension(invalidExt, new string[0], "1ABC", new byte[0]);
        Require(GitIndexReader.ParseIndexBytes(sdirRepo, sdirGit, File.ReadAllBytes(invalidExt)).IsUnverifiable,
            "Non-uppercase unknown extension accepted.");
        Console.WriteLine("PASS: invalid extension signature with valid checksum.");
        var sdirSnapshot = GitIndexReader.ReadForRepo(sdirRepo);
        Require(sdirSnapshot.IsUnverifiable && sdirSnapshot.UnverifiableReason.Contains("sdir"),
            "GitIndexReader must fail-closed on mandatory lowercase extension 'sdir'.");
        var sdirScan = BuildArtifactCleaner.Scan(sdirWs, CancellationToken.None, null, env);
        var sdirEntry = sdirScan.Items.Single(i => i.Path == sdirDist);
        Require(!sdirEntry.CanDelete && sdirEntry.BlockReason.Contains("sdir"),
            "BuildArtifactCleaner must block artifacts in repos using mandatory lowercase git index extension.");
        bool sdirPrepBlocked = false;
        try { BuildArtifactCleaner.Prepare(sdirScan, new[] { sdirEntry }); }
        catch (IOException) { sdirPrepBlocked = true; }
        Require(sdirPrepBlocked, "Prepare must reject artifact with mandatory lowercase git index extension.");

        // 9. v1.3.5: partial .venv deletion due to locked file must preserve pyvenv.cfg so dir stays identifiable.
        var venvWs = Directory.CreateDirectory(Path.Combine(sandbox, "VenvPartialWork")).FullName;
        var venvProj = Directory.CreateDirectory(Path.Combine(venvWs, "py-proj")).FullName;
        File.WriteAllText(Path.Combine(venvProj, "pyproject.toml"), "[project]\nname='demo'");
        var venvDir = Directory.CreateDirectory(Path.Combine(venvProj, ".venv")).FullName;
        var venvLib = Directory.CreateDirectory(Path.Combine(venvDir, "Lib")).FullName;
        var venvCfg = Path.Combine(venvDir, "pyvenv.cfg");
        var venvLocked = Path.Combine(venvLib, "locked.pyc");
        var venvCleanable = Path.Combine(venvLib, "cleanable.pyc");
        File.WriteAllText(venvCfg, "home = C:\\Python\n");
        File.WriteAllBytes(venvLocked, new byte[512]);
        File.WriteAllBytes(venvCleanable, new byte[1024]);
        foreach (var f in new[] { venvCfg, venvLocked, venvCleanable })
            File.SetLastWriteTimeUtc(f, oldUtc);

        var venvScan = BuildArtifactCleaner.Scan(venvWs, CancellationToken.None, null, env);
        var venvEntry = venvScan.Items.Single(i => i.Path == venvDir);
        var venvPlan = BuildArtifactCleaner.Prepare(venvScan, new[] { venvEntry });
        BuildArtifactDeleteOutcome venvOutcome;
        using (var lockStream = new FileStream(venvLocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            venvOutcome = BuildArtifactCleaner.Execute(venvPlan, CancellationToken.None);
        }
        Require(!File.Exists(venvCleanable) && File.Exists(venvLocked) &&
            File.Exists(venvCfg) && Directory.Exists(venvDir) &&
            venvOutcome.DeletedFiles == 1 && venvOutcome.SkippedItems == 1,
            "Partial .venv deletion with a locked file must delete unlocked files while preserving pyvenv.cfg.");

        // 10. v1.3.5: selecting an all-excluded non-empty artifact together with an empty artifact must still delete the empty one.
        var mixWs = Directory.CreateDirectory(Path.Combine(sandbox, "MixedExcludedEmptyWork")).FullName;
        var mixNonEmptyProj = Directory.CreateDirectory(Path.Combine(mixWs, "non-empty-proj")).FullName;
        File.WriteAllText(Path.Combine(mixNonEmptyProj, "package.json"), "{}");
        var mixNonEmptyMods = Directory.CreateDirectory(Path.Combine(mixNonEmptyProj, "node_modules")).FullName;
        var mixKeepJs = Path.Combine(mixNonEmptyMods, "keep.js");
        File.WriteAllBytes(mixKeepJs, new byte[256]);
        File.SetLastWriteTimeUtc(mixKeepJs, oldUtc);

        var mixEmptyProj = Directory.CreateDirectory(Path.Combine(mixWs, "empty-proj")).FullName;
        File.WriteAllText(Path.Combine(mixEmptyProj, "package.json"), "{}");
        var mixEmptyMods = Directory.CreateDirectory(Path.Combine(mixEmptyProj, "node_modules")).FullName;

        var mixScan = BuildArtifactCleaner.Scan(mixWs, CancellationToken.None, null, env);
        var mixEntryFull = mixScan.Items.Single(i => i.Path == mixNonEmptyMods);
        var mixEntryEmpty = mixScan.Items.Single(i => i.Path == mixEmptyMods);
        var mixPlan = BuildArtifactCleaner.Prepare(mixScan, new[] { mixEntryFull, mixEntryEmpty });
        int mixMatched;
        var mixHits = mixPlan.SearchLockedFiles("keep.js", 50, out mixMatched);
        Require(mixMatched == 1 && mixHits.Count == 1, "Mixed plan must contain keep.js.");
        mixHits[0].Excluded = true;
        Require(mixPlan.ActiveLockedFileCount == 0 && mixPlan.HasAnyActionableItem,
            "Mixed plan with empty dir and all-excluded non-empty dir must remain actionable.");
        Require(mixPlan.EmptyDirectories.SequenceEqual(new[] { mixEmptyMods }) &&
            mixPlan.EmptySummary.Contains(mixEmptyMods) && !mixPlan.EmptySummary.Contains(mixNonEmptyMods) &&
            !allExPlan.HasAnyActionableItem, "Only actionable empty directories may be listed.");
        Console.WriteLine("PASS: 13 empty-only confirmation list and action state.");
        var mixOutcome = BuildArtifactCleaner.Execute(mixPlan, CancellationToken.None);
        Require(File.Exists(mixKeepJs) && Directory.Exists(mixNonEmptyMods) && !Directory.Exists(mixEmptyMods) &&
            mixOutcome.DeletedFiles == 0 && mixOutcome.DeletedItems == 1 && mixOutcome.SkippedItems == 1,
            "Execute must clean selected empty artifact dirs while skipping all-excluded non-empty dirs.");

        Console.WriteLine("PASS: v1.2.1 Git index guard, post-prepare locked file protection, Rust cross-compile release preservation, and CleanupEngine case-insensitivity.");
        Console.WriteLine("PASS: v1.3.2 generic-dir manual review, DryRun locked file preview, and Git split-index Fail-Closed guard.");
        Console.WriteLine("PASS: v1.3.3 searchable DryRun locked file exclusion and all-excluded no-op protection.");
        Console.WriteLine("PASS: v1.3.5 mandatory Git extension 'sdir' guard, partial .venv pyvenv.cfg preservation, and mixed empty/excluded handling.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenTestStream(string name,
        uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    private static void DirectorySafetyChecks(string root)
    {
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };
        var token = CancellationToken.None;
        foreach (var mode in new[] { "before", "preview", "late", "added", "protected", "audit" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "dir-" + mode)).FullName;
            bool python = mode == "protected";
            File.WriteAllText(Path.Combine(folder, python ? "pyproject.toml" : "package.json"), "{}");
            string dir = Directory.CreateDirectory(Path.Combine(folder, python ? ".venv" : "node_modules")).FullName;
            var lib = Path.Combine(dir, "Lib");
            if (python)
            {
                Directory.CreateDirectory(lib);
                File.WriteAllText(Path.Combine(dir, "pyvenv.cfg"), "home=fixture");
            }
            Action addStream = () =>
            {
                using (var handle = OpenTestStream(dir + ":FixtureNote", 0x40000000, 0, IntPtr.Zero, 1, 0x02000000, IntPtr.Zero))
                {
                    Require(!handle.IsInvalid, "Cannot create directory stream: " + Marshal.GetLastWin32Error());
                    using (var stream = new FileStream(handle, FileAccess.Write)) stream.WriteByte(42);
                }
            };
            bool guarded = false;
            var scan = BuildArtifactCleaner.Scan(folder, token, null, env, () => guarded
                ? new DirectoryProtection(new[] { lib }) : new DirectoryProtection());
            if (mode == "before") addStream();
            var plan = BuildArtifactCleaner.Prepare(scan, scan.Items);
            if (mode == "preview") addStream();
            if (mode == "added") File.WriteAllText(Path.Combine(dir, "late.txt"), "new");
            guarded = python;
            var dry = BuildArtifactCleaner.DryRun(plan, token);
            Require(dry.EligibleBytes == 0 && plan.HasAnyActionableItem == (mode == "audit" || mode == "late"),
                "Incorrect directory or marker eligibility: " + mode);
            if (mode == "before") Require(dry.Details.Any(line => line.Contains("数据流")), "Missing stream warning.");
            if (mode == "late") addStream();
            var log = new CleanupAuditLog(Path.Combine(folder, "audit.json"));
            var result = BuildArtifactCleaner.Execute(plan, token, null, log);
            if (mode == "audit")
            {
                string warning;
                var row = log.TryRead(out warning).Single();
                Require(!Directory.Exists(dir) && row.DeletedDirectoryCount == 1 && row.DeletedItemCount == 1 &&
                    row.Details.Any(line => line.Contains(dir)), "Missing empty directory audit.");
            }
            else Require(Directory.Exists(dir) && result.DeletedItems == 0 &&
                (!python || File.Exists(Path.Combine(dir, "pyvenv.cfg"))), "Unsafe directory removal: " + mode);
        }
        Console.WriteLine("PASS: directory streams at prepare, preview and execution, stale empty trees, protected venv and audit.");
    }

    private static void WriteGitIndexV2(string indexPath, params string[] trackedRelPaths)
    {
        WriteGitIndexV2WithExtension(indexPath, trackedRelPaths, null, null);
    }

    private static void WriteGitIndexV2WithExtension(string indexPath, string[] trackedRelPaths, string extSignature, byte[] extPayload)
    {
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(new byte[] { (byte)'D', (byte)'I', (byte)'R', (byte)'C' });
            WriteUInt32BigEndian(bw, 2);
            WriteUInt32BigEndian(bw, (uint)(trackedRelPaths == null ? 0 : trackedRelPaths.Length));
            if (trackedRelPaths != null)
            {
                foreach (var rel in trackedRelPaths)
                {
                    var nameBytes = System.Text.Encoding.UTF8.GetBytes(rel.Replace('\\', '/'));
                    for (int z = 0; z < 60; z++) bw.Write((byte)0);
                    ushort flags = (ushort)Math.Min(nameBytes.Length, 0x0FFF);
                    WriteUInt16BigEndian(bw, flags);
                    bw.Write(nameBytes);
                    int lenNoNul = 62 + nameBytes.Length;
                    int padded = (lenNoNul + 8) & ~7;
                    for (int pad = lenNoNul; pad < padded; pad++) bw.Write((byte)0);
                }
            }
            if (!String.IsNullOrEmpty(extSignature))
            {
                var sig = System.Text.Encoding.ASCII.GetBytes(extSignature);
                var payload = extPayload ?? new byte[0];
                bw.Write(sig, 0, 4);
                WriteUInt32BigEndian(bw, (uint)payload.Length);
                if (payload.Length > 0) bw.Write(payload);
            }
            using (var sha = System.Security.Cryptography.SHA1.Create()) bw.Write(sha.ComputeHash(ms.ToArray()));
            File.WriteAllBytes(indexPath, ms.ToArray());
        }
    }

    private static void WriteUInt32BigEndian(BinaryWriter bw, uint value)
    {
        bw.Write((byte)((value >> 24) & 0xFF));
        bw.Write((byte)((value >> 16) & 0xFF));
        bw.Write((byte)((value >> 8) & 0xFF));
        bw.Write((byte)(value & 0xFF));
    }

    private static void WriteUInt16BigEndian(BinaryWriter bw, ushort value)
    {
        bw.Write((byte)((value >> 8) & 0xFF));
        bw.Write((byte)(value & 0xFF));
    }

    private static string WriteSimpleCacheEntry(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        var bytes = new byte[24];
        Buffer.BlockCopy(BitConverter.GetBytes(0xfcfb6d1ba7725c30UL), 0, bytes, 0, 8);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string WriteCacheBlock(string directory, byte number)
    {
        var path = Path.Combine(directory, "data_" + number);
        var bytes = new byte[8192];
        Buffer.BlockCopy(BitConverter.GetBytes(0xC104CAC3U), 0, bytes, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(0x00020000U), 0, bytes, 4, 4);
        bytes[8] = number;
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string existing, IntPtr security);
}
