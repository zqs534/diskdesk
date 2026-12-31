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

    public static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().FullName + ": " + error.Message + Environment.NewLine + error.StackTrace);
            return 1;
        }
    }

    private static void Run(string[] args)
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
        using (var denied = FileIdentity.OpenVerifiedReadStream(adsFile, observed))
            Require(denied == null, "Duplicate content must not be opened when a named stream exists.");
        using (var exclusive = new FileStream(adsFile, FileMode.Open, FileAccess.Read, FileShare.None))
            Require(exclusive.Length == observed.Bytes, "Rejected duplicate stream leaked a handle.");
        var noDigest = OldFile(root, "unverified-digest.bin");
        FileIdentity ordinary;
        Require(FileIdentity.Read(noDigest, out ordinary) &&
            FileIdentity.VerifyUnchanged(noDigest, ordinary, null, CancellationToken.None) != null &&
            FileIdentity.DeleteVerified(noDigest, ordinary, null, CancellationToken.None, () => null) != null &&
            FileIdentity.DeleteVerified(noDigest, ordinary, new byte[31], CancellationToken.None, () => null) != null &&
            File.Exists(noDigest), "Duplicate actions need a complete digest.");
        Console.WriteLine("PASS: HARDEN duplicate stream handle check, release and mandatory digest.");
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
        CoverageUpgradeChecks(root);
        ReviewAuditRegressionChecks(root);
        DuplicateFinderChecks(root);
        BuildArtifactCleanerChecks(root);
        RepoSlimEnhancementChecks(root);
        BuildArtifactV121Checks(root);
        AuditRegressionChecks(root);
        FinalGuardChecks(root);
        SecondReviewRegressionChecks(root);
        P1ReviewChecks(root);
        P2CleanupChecks(root);
        Round3CleanupChecks(root);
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
        WriteChromiumBlockCache(cache, 1);
        var current = WriteCacheBlock(cache, 0);
        var changed = WriteExternalCacheEntry(cache, "f_000001");
        WriteChromiumBlockCache(edge);
        var allowedEdge = WriteCacheBlock(edge, 0);
        var foreignProfile = WriteCacheBlock(invalid, 0);
        var outside = WriteCacheBlock(profile, 0);
        var linkTarget = WriteCacheBlock(root, 3);
        var hardLink = Path.Combine(invalid, "data_3");
        Require(CreateHardLink(hardLink, linkTarget, IntPtr.Zero), "The fixture should include a hard link to data outside the allowed cache.");
        var spoof = Path.Combine(cache, "data_2_other");
        var raw = Path.Combine(cache, "f_000002");
        var cookies = Path.Combine(profile, "Cookies");
        foreach (var path in new[] { spoof, raw, cookies }) File.WriteAllText(path, "distinct data, not an identified cache block");
        bool chromeRunning = true;
        var engine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root), new CleanupSource[0], false, local, name => chromeRunning && name == "chrome");
        var preview = engine.Preview(CancellationToken.None);
        var item = preview.Items.Single(entry => entry.Name == "纯缓存");
        Require(!item.Picked && item.Count == 7, "Recognized fresh Chrome and Edge entries should appear in one unchecked cache category.");
        var plan = engine.Prepare(new[] { item.Id }, CancellationToken.None);
        Require(plan.Files.Select(file => file.Path).OrderBy(path => path)
            .SequenceEqual(new[]
            {
                current, changed, Path.Combine(cache, "data_1"), Path.Combine(cache, "index"),
                allowedEdge, Path.Combine(edge, "data_1"), Path.Combine(edge, "index")
            }.OrderBy(path => path)),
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
        Require(rehearsal.Eligible == 3 && rehearsal.Skipped == 4 && rehearsal.Details.All(detail => detail.Contains("浏览器正在运行"))
            && new[] { current, changed, allowedEdge }.All(File.Exists), "Dry run should report running browsers and preserve every cache file.");
        var first = engine.Execute(plan, CancellationToken.None, null, plan.Files.Where(file => file.Path == current));
        Require(first.Deleted == 0 && first.Skipped == 1 && File.Exists(current), "Cache of a running browser should be left untouched.");
        chromeRunning = false;
        var secondPlan = engine.Prepare(new[] { item.Id }, CancellationToken.None);
        File.Move(changed, changed + "-old");
        WriteExternalCacheEntry(cache, "f_000001", 2048);
        var second = engine.Execute(secondPlan, CancellationToken.None, null, secondPlan.Files.Where(file => !file.Path.StartsWith(edge + "\\", StringComparison.OrdinalIgnoreCase)));
        Require(second.Deleted == 2 && second.Skipped == 2 && !File.Exists(current) && !File.Exists(Path.Combine(cache, "data_1")) &&
            File.Exists(changed) && File.Exists(Path.Combine(cache, "index")),
            "Only explicitly approved, still-identical cache files should be deleted and BlockIndex must be preserved.");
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

        WriteChromiumBlockCache(codeCache);
        var codeData = WriteCacheBlock(codeCache, 0);
        var simpleJs = WriteSimpleCacheEntry(codeJs, "0123456789abcdef_0");
        WriteChromiumBlockCache(discordGpu);
        var discordData = Path.Combine(discordGpu, "data_1");
        WriteChromiumBlockCache(feishuCache);
        var feishuData = WriteCacheBlock(feishuCache, 2);
        WriteChromiumBlockCache(larkShellCache);
        var larkShellData = WriteCacheBlock(larkShellCache, 0);
        var outsideBlock = WriteCacheBlock(outside, 3);
        var hardLink = Path.Combine(obsidianCache, "data_3");
        Require(CreateHardLink(hardLink, outsideBlock, IntPtr.Zero), "Electron fixture should include a hard link.");
        var fakeCache = Path.Combine(obsidianCache, "f_000099");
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
            Require(!item.Picked && item.Category == "应用缓存" && item.Count == 12,
                "Electron cache category must aggregate valid caches across supported apps and stay unchecked.");

            var plan = engine.Prepare(new[] { item.Id }, CancellationToken.None);
            Require(plan.Files.Select(file => file.Path).OrderBy(p => p)
                .SequenceEqual(new[]
                {
                    codeData, Path.Combine(codeCache, "data_1"), Path.Combine(codeCache, "index"),
                    simpleJs,
                    discordData, Path.Combine(discordGpu, "index"),
                    feishuData, Path.Combine(feishuCache, "data_1"), Path.Combine(feishuCache, "index"),
                    larkShellData, Path.Combine(larkShellCache, "data_1"), Path.Combine(larkShellCache, "index")
                }.OrderBy(p => p)),
                "Electron plan must exclude User settings, non-cache files, hard links, and junction targets.");

            var dry = engine.DryRun(plan, plan.Files, CancellationToken.None);
            Require(dry.Eligible == 2 && dry.Skipped == 10 &&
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
            var approved = secondPlan.Files.Where(f => !f.Path.StartsWith(discordGpu + "\\", StringComparison.OrdinalIgnoreCase)).ToArray();
            var outcome = engine.Execute(secondPlan, CancellationToken.None, null, approved);
            Require(outcome.Deleted == 10 && outcome.Skipped == 0 &&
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
        var nvGlHex = Path.Combine(local, @"NVIDIA\GLCache\c3d8fdacc93e0a263187650907cc5516\8663045b1c2d654c");
        var amdDx = Path.Combine(local, @"AMD\DxCache");
        var amdBase = Path.Combine(local, "AMD");
        var outside = Path.Combine(root, "GpuOutside");
        foreach (var dir in new[] { d3d, nvDx, nvGlHex, amdDx, amdBase, outside })
            Directory.CreateDirectory(dir);

        var oldD3d = OldFile(d3d, "old.bin", 512);
        var textFile = OldFile(d3d, "report.txt", 512);
        var nestedFile = OldFile(Directory.CreateDirectory(Path.Combine(d3d, "other")).FullName, "nested.bin", 512);
        var nestedHexD3d = OldFile(Directory.CreateDirectory(Path.Combine(d3d, "1933c870be838b51")).FullName, "shader.dxcache", 512);
        var lockedD3d = OldFile(d3d, "locked.bin", 256);
        var youngD3d = Path.Combine(d3d, "young.bin");
        File.WriteAllBytes(youngD3d, new byte[128]);
        var oldNv = OldFile(nvDx, "shader.nv", 1024);
        var freshNvph = Path.Combine(nvDx, "fresh.nvph");
        File.WriteAllBytes(freshNvph, new byte[2048]);
        var nvGlToc = OldFile(nvGlHex, "gl.toc", 640);
        var tamperedAmd = OldFile(amdDx, "amd.bin", 300);
        var outsideShader = OldFile(outside, "outside.bin", 2048);
        var hardLink = Path.Combine(nvDx, "hardlink.nv");
        Require(CreateHardLink(hardLink, outsideShader, IntPtr.Zero), "GPU fixture should include a hard link.");

        var amdGlJunction = Path.Combine(amdBase, "GLCache");
        MigrationJunction.Create(amdGlJunction, outside);
        try
        {
            var engine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root), new CleanupSource[0], false,
                local, name => false);
            var preview = engine.Preview(CancellationToken.None);
            var gpuItem = preview.Items.Single(entry => entry.Id == GpuShaderCache.Category);
            Require(!gpuItem.Picked && gpuItem.Category == "GPU 缓存" && gpuItem.Count == 8,
                "GPU shader cache must include .nvph/.dxcache/hex-subdir shader files regardless of 7d age across allowlisted folders.");

            var expectedPaths = new[] { oldD3d, lockedD3d, youngD3d, nestedHexD3d, oldNv, freshNvph, nvGlToc, tamperedAmd }.OrderBy(p => p).ToArray();
            var plan = engine.Prepare(new[] { gpuItem.Id }, CancellationToken.None);
            Require(plan.Files.Select(f => f.Path).OrderBy(p => p).SequenceEqual(expectedPaths),
                "GPU plan must exclude non-hex subdirectories, hard links, and junction targets.");

            File.AppendAllText(tamperedAmd, "mutated");
            var dry = engine.DryRun(plan, plan.Files, CancellationToken.None);
            Require(dry.Eligible == 7 && dry.Skipped == 1 && expectedPaths.All(File.Exists),
                "GPU DryRun must flag tampered file and preserve all files.");

            CleanupOutcome outcome;
            using (File.Open(lockedD3d, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                outcome = engine.Execute(plan, CancellationToken.None, null,
                    plan.Files.Where(f => f.Path != oldNv));
            }
            Require(outcome.Deleted == 5 && outcome.Skipped == 2 &&
                new[] { oldD3d, youngD3d, nestedHexD3d, freshNvph, nvGlToc }.All(p => !File.Exists(p)),
                "GPU cleanup must delete approved unchanged unlocked shader cache files including fresh .nvph and hex-subdir entries.");
            Require(new[] { textFile, nestedFile, lockedD3d, oldNv, tamperedAmd, hardLink, outsideShader }.All(File.Exists),
                "Locked, unchecked, tampered, non-hex nested, hard-linked, and junction-outside files must remain.");
            Console.WriteLine("PASS: GPU shader caches cover .nvph/.dxcache/hex subdirs, DryRun, lock/tamper skipping, and link protection.");
        }
        finally
        {
            if (Directory.Exists(amdGlJunction)) Directory.Delete(amdGlJunction);
        }
    }

    private static void CoverageUpgradeChecks(string root)
    {
        var drive = Path.GetPathRoot(root);
        var scanner = new DiskScanner();

        // 1. Browser caches: >10 files without truncation + BlockExternal (f_XXXXXX) + Code Cache + GPUCache across profiles.
        var browserLocal = Path.Combine(root, "CoverageBrowserLocal");
        var chromeCache = Directory.CreateDirectory(Path.Combine(browserLocal, @"Google\Chrome\User Data\Default\Cache\Cache_Data")).FullName;
        var chromeJs = Directory.CreateDirectory(Path.Combine(browserLocal, @"Google\Chrome\User Data\Default\Code Cache\js")).FullName;
        var edgeGpu = Directory.CreateDirectory(Path.Combine(browserLocal, @"Microsoft\Edge\User Data\Profile 2\GPUCache")).FullName;
        var edgeUnindexed = Directory.CreateDirectory(Path.Combine(browserLocal, @"Microsoft\Edge\User Data\Profile 2\Cache\Cache_Data")).FullName;

        WriteChromiumBlockCache(chromeCache, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
        WriteCacheBlock(chromeCache, 0);
        WriteCacheBlock(chromeCache, 2);
        WriteCacheBlock(chromeCache, 3);
        for (int i = 1; i <= 15; i++) WriteExternalCacheEntry(chromeCache, "f_" + i.ToString("x6"));
        var zeroExternal = WriteExternalCacheEntry(chromeCache, "f_000000");
        var badExternal = WriteExternalCacheEntry(chromeCache, "f_zzzzzz");

        for (int i = 1; i <= 12; i++) WriteSimpleCacheEntry(chromeJs, i.ToString("x16") + "_0");
        var decoyJs = Path.Combine(chromeJs, "keep.js");
        File.WriteAllText(decoyJs, "keep");

        WriteChromiumBlockCache(edgeGpu, 0x1a);
        WriteExternalCacheEntry(edgeGpu, "f_00001a");
        var decoyGpu = Path.Combine(edgeGpu, "readme.txt");
        File.WriteAllText(decoyGpu, "keep");

        // Edge Profile 2 Cache_Data lacks a valid BlockIndex, so f_000001 there must be ignored.
        var unindexedExternal = WriteExternalCacheEntry(edgeUnindexed, "f_000001");

        var browserEngine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, browserLocal, name => false);
        var browserPreview = browserEngine.Preview(CancellationToken.None);
        var pureItem = browserPreview.Items.Single(entry => entry.Id == ChromiumCache.Category);
        Require(pureItem.Count == 35 && !pureItem.Picked,
            "Browser preview must return all 35 verified files across Cache_Data/Code Cache/GPUCache without 10-item truncation.");
        var browserPlan = browserEngine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
        Require(browserPlan.Files.Count == 35, "Browser plan must include all 35 verified files.");
        int extPos = browserPlan.Files.ToList().FindIndex(f => f.Path == Path.Combine(chromeCache, "f_000001"));
        int idxPos = browserPlan.Files.ToList().FindIndex(f => f.Path == Path.Combine(chromeCache, "index"));
        Require(extPos >= 0 && idxPos > extPos, "BlockExternal f_* entries must be scheduled before BlockIndex index.");
        var browserOutcome = browserEngine.Execute(browserPlan, CancellationToken.None, null, browserPlan.Files);
        Require(browserOutcome.Deleted == 35 && browserOutcome.Skipped == 0,
            "All 35 browser cache files should delete cleanly.");
        Require(new[] { zeroExternal, badExternal, decoyJs, decoyGpu, unindexedExternal }.All(File.Exists),
            "Invalid externals, non-cache files, and unindexed f_* files must remain.");

        // 2. Electron caches: >10 files + Code\CachedData\<hash>\chrome\js & wasm.
        var roaming = Path.Combine(root, "CoverageElectronRoaming");
        var codeCache = Directory.CreateDirectory(Path.Combine(roaming, @"Code\Cache\Cache_Data")).FullName;
        var codeCachedJs = Directory.CreateDirectory(Path.Combine(roaming, @"Code\CachedData\04c0d99f4fb0d8afe6ce4f0c58e31e183ac3e4b1\chrome\js")).FullName;
        var codeCachedWasm = Directory.CreateDirectory(Path.Combine(roaming, @"Code\CachedData\04c0d99f4fb0d8afe6ce4f0c58e31e183ac3e4b1\chrome\wasm")).FullName;
        var codeUser = Directory.CreateDirectory(Path.Combine(roaming, @"Code\User")).FullName;
        WriteChromiumBlockCache(codeCache, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12);
        for (int i = 1; i <= 12; i++) WriteExternalCacheEntry(codeCache, "f_" + i.ToString("x6"));
        for (int i = 1; i <= 6; i++) WriteSimpleCacheEntry(codeCachedJs, (0x100 + i).ToString("x16") + "_0");
        for (int i = 1; i <= 2; i++) WriteSimpleCacheEntry(codeCachedWasm, (0x200 + i).ToString("x16") + "_1");
        var keepCachedTxt = Path.Combine(codeCachedJs, "keep.txt");
        File.WriteAllText(keepCachedTxt, "keep");
        var codeSettings = Path.Combine(codeUser, "settings.json");
        File.WriteAllText(codeSettings, "{}");

        bool codeRunning = true;
        var electronEngine = new CleanupEngine(scanner, drive, new CleanupSource[0], false,
            null, name => codeRunning && String.Equals(name, "Code", StringComparison.OrdinalIgnoreCase), roaming);
        var electronPreview = electronEngine.Preview(CancellationToken.None);
        var electronItem = electronPreview.Items.Single(entry => entry.Id == ChromiumCache.ElectronCategory);
        Require(electronItem.Count == 22 && !electronItem.Picked,
            "Electron preview must include all 22 verified files across Cache_Data f_* and Code\\CachedData.");
        var electronPlan = electronEngine.Prepare(new[] { ChromiumCache.ElectronCategory }, CancellationToken.None);
        Require(electronPlan.Files.Count == 22, "Electron plan must include all 22 files.");
        var electronDry = electronEngine.DryRun(electronPlan, electronPlan.Files, CancellationToken.None);
        Require(electronDry.Eligible == 0 && electronDry.Skipped == 22, "Running Code must block all 22 files.");
        codeRunning = false;
        var electronOutcome = electronEngine.Execute(electronPlan, CancellationToken.None, null, electronPlan.Files);
        Require(electronOutcome.Deleted == 22 && electronOutcome.Skipped == 0 &&
            File.Exists(keepCachedTxt) && File.Exists(codeSettings),
            "Stopped Code must allow deleting all 22 verified Electron cache files while preserving user settings.");

        // 3. DevToolCache (vscode-cpptools\ipch) & UpdaterCache (*-updater default unchecked + RequiresManualReview).
        var toolsLocal = Path.Combine(root, "CoverageToolsLocal");
        var outsideTools = Directory.CreateDirectory(Path.Combine(root, "CoverageToolsOutside")).FullName;
        var ipchDir = Directory.CreateDirectory(Path.Combine(toolsLocal, @"Microsoft\vscode-cpptools\ipch\abc123")).FullName;
        var ipchFile = Path.Combine(ipchDir, "proj.ipch");
        var mmapFile = Path.Combine(ipchDir, "mmap_address.bin");
        var decoyCpp = Path.Combine(ipchDir, "source.cpp");
        File.WriteAllBytes(ipchFile, new byte[2048]);
        File.WriteAllBytes(mmapFile, new byte[512]);
        File.WriteAllText(decoyCpp, "int main(){}");
        var outsideIpch = Path.Combine(outsideTools, "shared.ipch");
        File.WriteAllBytes(outsideIpch, new byte[1024]);
        var linkedIpch = Path.Combine(ipchDir, "linked.ipch");
        Require(CreateHardLink(linkedIpch, outsideIpch, IntPtr.Zero), "Tools fixture should include a hard link.");
        var ipchJunction = Path.Combine(toolsLocal, @"Microsoft\vscode-cpptools\ipch\linkdir");
        MigrationJunction.Create(ipchJunction, outsideTools);

        var updaterPending = Directory.CreateDirectory(Path.Combine(toolsLocal, @"antigravity-updater\pending")).FullName;
        var updaterRollback = Directory.CreateDirectory(Path.Combine(toolsLocal, @"antigravity-updater\rollback")).FullName;
        var updaterBackup = Directory.CreateDirectory(Path.Combine(toolsLocal, @"antigravity-updater\backup")).FullName;
        var updaterStaging = Directory.CreateDirectory(Path.Combine(toolsLocal, @"antigravity-updater\staging")).FullName;
        var updater1Root = Path.Combine(toolsLocal, "antigravity-updater");
        var updater2 = Directory.CreateDirectory(Path.Combine(toolsLocal, "@deepseek-aidsh-desktop-updater")).FullName;
        var normalApp = Directory.CreateDirectory(Path.Combine(toolsLocal, "NormalApp")).FullName;
        var updExe1 = Path.Combine(updater1Root, "installer.exe");
        var updPendingExe = Path.Combine(updaterPending, "Antigravity-x64.exe");
        var updRollbackExe = Path.Combine(updaterRollback, "rollback.exe");
        var updBackupMsi = Path.Combine(updaterBackup, "prev.msi");
        var updStagingNupkg = Path.Combine(updaterStaging, "stage.nupkg");
        var updJson = Path.Combine(updater1Root, "update-info.json");
        var updNupkg = Path.Combine(updater2, "pkg.nupkg");
        var updExe2 = Path.Combine(updater2, "installer.exe");
        var normalExe = Path.Combine(normalApp, "installer.exe");
        File.WriteAllBytes(updExe1, new byte[4096]);
        File.WriteAllBytes(updPendingExe, new byte[4096]);
        File.WriteAllBytes(updRollbackExe, new byte[4096]);
        File.WriteAllBytes(updBackupMsi, new byte[4096]);
        File.WriteAllBytes(updStagingNupkg, new byte[4096]);
        File.WriteAllText(updJson, "{}");
        File.WriteAllBytes(updNupkg, new byte[2048]);
        File.WriteAllBytes(updExe2, new byte[2048]);
        File.WriteAllBytes(normalExe, new byte[4096]);
        var updaterJunction = Path.Combine(toolsLocal, "linked-updater");
        MigrationJunction.Create(updaterJunction, outsideTools);
        try
        {
            var toolsEngine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, toolsLocal, name => false);
            var toolsPreview = toolsEngine.Preview(CancellationToken.None);
            var devItem = toolsPreview.Items.Single(entry => entry.Id == DevToolCache.Category);
            var updItem = toolsPreview.Items.Single(entry => entry.Id == UpdaterCache.Category);
            Require(devItem.Count == 2 && !devItem.Picked && !devItem.RequiresManualReview && devItem.IsRecommendedPureCache,
                "DevToolCache must count .ipch and mmap_address.bin while excluding .cpp and links.");
            Require(updItem.Count == 3 && !updItem.Picked && updItem.RequiresManualReview && !updItem.IsRecommendedPureCache && updItem.Category == "需人工核对",
                "UpdaterCache must stay unchecked, require manual review, and exclude rollback/backup/pending/staging/json/NormalApp/junctions.");
            var toolsPlan = toolsEngine.Prepare(new[] { DevToolCache.Category, UpdaterCache.Category }, CancellationToken.None);
            Require(toolsPlan.Files.Count == 5 &&
                toolsPlan.Files.Count(f => f.RequiresManualReview) == 3 &&
                toolsPlan.Files.Count(f => !f.RequiresManualReview) == 2,
                "DevTool + Updater plan should contain all 5 verified files with manual-review flag on updater items.");
            var toolsOut = toolsEngine.Execute(toolsPlan, CancellationToken.None, null, toolsPlan.Files);
            Require(toolsOut.Deleted == 5 && !File.Exists(ipchFile) && !File.Exists(mmapFile) &&
                !File.Exists(updExe1) && !File.Exists(updExe2) && !File.Exists(updNupkg),
                "DevTool and approved updater files must delete safely.");
            Require(new[] { decoyCpp, linkedIpch, updJson, updPendingExe, updRollbackExe, updBackupMsi, updStagingNupkg, normalExe, outsideIpch }.All(File.Exists),
                "Decoys, hardlinks, pending/rollback/backup/staging packages, NormalApp, and outside files must remain intact.");
        }
        finally
        {
            if (Directory.Exists(ipchJunction)) Directory.Delete(ipchJunction);
            if (Directory.Exists(updaterJunction)) Directory.Delete(updaterJunction);
        }

        // 4. %TEMP% threshold switch (7d vs 1d) & safe empty expired subdirectory cleanup.
        var tempBase = Directory.CreateDirectory(Path.Combine(root, "CoverageTemp")).FullName;
        var oldDir = Directory.CreateDirectory(Path.Combine(tempBase, "old-dir")).FullName;
        var midDir = Directory.CreateDirectory(Path.Combine(tempBase, "mid-dir")).FullName;
        var freshDir = Directory.CreateDirectory(Path.Combine(tempBase, "fresh-dir")).FullName;
        var staleEmptyDir = Directory.CreateDirectory(Path.Combine(tempBase, "stale-empty-dir")).FullName;
        var youngEmptyDir = Directory.CreateDirectory(Path.Combine(tempBase, "young-empty-dir")).FullName;
        var tempOutside = Directory.CreateDirectory(Path.Combine(root, "CoverageTempOutside")).FullName;

        var oldTempFile = OldFile(oldDir, "old.tmp", 512);
        var midTempFile = Path.Combine(midDir, "two-day.tmp");
        File.WriteAllBytes(midTempFile, new byte[1024]);
        File.SetLastWriteTimeUtc(midTempFile, DateTime.UtcNow.AddDays(-2));
        var freshTempFile = Path.Combine(freshDir, "now.tmp");
        File.WriteAllBytes(freshTempFile, new byte[256]);
        var outsideTempFile = OldFile(tempOutside, "outside.tmp", 512);
        Directory.SetLastWriteTimeUtc(staleEmptyDir, DateTime.UtcNow.AddDays(-10));
        var tempJunction = Path.Combine(tempBase, "linked-dir");
        MigrationJunction.Create(tempJunction, tempOutside);
        try
        {
            var tempEngine = new CleanupEngine(scanner, drive,
                new[] { new CleanupSource("temp", "用户临时文件", tempBase) }, false);
            var prev7 = tempEngine.Preview(CancellationToken.None, 7);
            var prev1 = tempEngine.Preview(CancellationToken.None, 1);
            Require(prev7.TempAgeDays == 7 && prev7.Items.Single(i => i.Id == "temp").Count == 2,
                "7-day TEMP preview should include 10-day file and 10-day empty dir.");
            Require(prev1.TempAgeDays == 1 && prev1.Items.Single(i => i.Id == "temp").Count == 3,
                "1-day TEMP preview should include 10-day file, 2-day file, and 10-day empty dir.");
            var tempPlan = tempEngine.Prepare(new[] { "temp" }, CancellationToken.None, 1);
            Require(tempPlan.Files.Count == 3 && tempPlan.Files.Count(f => f.IsDirectory) == 1,
                "1-day TEMP plan should contain 2 files + 1 explicit expired empty directory.");
            var tempOutcome = tempEngine.Execute(tempPlan, CancellationToken.None, null, tempPlan.Files);
            Require(tempOutcome.Deleted == 2 && tempOutcome.DeletedDirectories == 3 &&
                !File.Exists(oldTempFile) && !File.Exists(midTempFile) &&
                !Directory.Exists(oldDir) && !Directory.Exists(midDir) && !Directory.Exists(staleEmptyDir) &&
                Directory.Exists(tempBase) && Directory.Exists(youngEmptyDir) &&
                File.Exists(freshTempFile) && File.Exists(outsideTempFile),
                "1-day TEMP execution must delete 2 files and 3 empty expired dirs while keeping fresh, young empty, root, and junction targets.");
        }
        finally
        {
            if (Directory.Exists(tempJunction)) Directory.Delete(tempJunction);
        }
        Console.WriteLine("PASS: browser/Electron non-truncation, Code\\CachedData, vscode-cpptools\\ipch, *-updater manual-review gate, and TEMP 1d/7d + empty-dir cleanup.");
    }

    private static void ReviewAuditRegressionChecks(string root)
    {
        var drive = Path.GetPathRoot(root);
        var scanner = new DiskScanner();

        // BUG-02 & BUG-03 & BUG-07 & BUG-09: Empty TEMP dir visibility, explicit opt-in, expectedKey check, mtime recheck, cancel accounting.
        var tempBugRoot = Directory.CreateDirectory(Path.Combine(root, "ReviewTemp")).FullName;
        var onlyEmpty = Directory.CreateDirectory(Path.Combine(tempBugRoot, "only-empty")).FullName;
        Directory.SetLastWriteTimeUtc(onlyEmpty, DateTime.UtcNow.AddDays(-10));
        var onlyEmptyEngine = new CleanupEngine(scanner, drive, new[] { new CleanupSource("temp", "用户临时文件", tempBugRoot) }, false);
        var onlyEmptyPrev = onlyEmptyEngine.Preview(CancellationToken.None, 7);
        Require(onlyEmptyPrev.Items.Single(i => i.Id == "temp").Count == 1 && !onlyEmptyPrev.Items.Single(i => i.Id == "temp").IsRecommendedPureCache,
            "BUG-02: TEMP with only expired empty dirs must still appear in preview and never be marked recommended pure cache.");

        var fileSubDir = Directory.CreateDirectory(Path.Combine(tempBugRoot, "file-sub")).FullName;
        var tempLockedFile = OldFile(fileSubDir, "locked.tmp", 256);
        var tempCleanFile = OldFile(fileSubDir, "clean.tmp", 256);
        var unapprovedEmpty = Directory.CreateDirectory(Path.Combine(tempBugRoot, "unapproved-empty")).FullName;
        var touchedEmpty = Directory.CreateDirectory(Path.Combine(tempBugRoot, "touched-empty")).FullName;
        var cancelEmpty1 = Directory.CreateDirectory(Path.Combine(tempBugRoot, "cancel-empty-1")).FullName;
        var cancelEmpty2 = Directory.CreateDirectory(Path.Combine(tempBugRoot, "cancel-empty-2")).FullName;
        foreach (var d in new[] { onlyEmpty, unapprovedEmpty, touchedEmpty, cancelEmpty1, cancelEmpty2 })
            Directory.SetLastWriteTimeUtc(d, DateTime.UtcNow.AddDays(-10));

        // BUG-02: Approving only locked file (and skipping it) or unapproved empty dir must NOT delete unapproved/onlyEmpty.
        var splitPlan = onlyEmptyEngine.Prepare(new[] { "temp" }, CancellationToken.None, 7);
        var lockedOnlyApproved = splitPlan.Files.Where(f => f.Path == tempLockedFile).ToArray();
        using (File.Open(tempLockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var splitOut = onlyEmptyEngine.Execute(splitPlan, CancellationToken.None, null, lockedOnlyApproved);
            Require(splitOut.Deleted == 0 && splitOut.Skipped == 1 && splitOut.DeletedDirectories == 0 &&
                Directory.Exists(onlyEmpty) && Directory.Exists(unapprovedEmpty),
                "BUG-02: Locked/skipped file approval must not delete any unapproved empty directory.");
        }

        // BUG-07: Expired empty directory touched after Prepare must be skipped in DryRun and Execute.
        var mtimePlan = onlyEmptyEngine.Prepare(new[] { "temp" }, CancellationToken.None, 7);
        Directory.SetLastWriteTimeUtc(touchedEmpty, DateTime.UtcNow);
        var mtimeDry = onlyEmptyEngine.DryRun(mtimePlan, mtimePlan.Files.Where(f => f.Path == touchedEmpty), CancellationToken.None);
        Require(mtimeDry.Eligible == 0 && mtimeDry.Skipped == 1 && mtimeDry.Details.Any(d => d.Contains("修改")),
            "BUG-07: DryRun must reject an empty dir whose mtime became newer after Prepare.");
        var mtimeExec = onlyEmptyEngine.Execute(mtimePlan, CancellationToken.None, null, mtimePlan.Files.Where(f => f.Path == touchedEmpty));
        Require(mtimeExec.DeletedDirectories == 0 && mtimeExec.Skipped == 1 && Directory.Exists(touchedEmpty),
            "BUG-07: Execute must preserve empty dir modified after Prepare.");

        // BUG-03: Null/empty or mismatched expectedKey must refuse deleting empty directory; identity replacement must be skipped.
        string keyReason;
        Require(!FileIdentity.DeleteEmptyDirectoryByHandle(onlyEmpty, null, null, null, out keyReason) &&
            !FileIdentity.DeleteEmptyDirectoryByHandle(onlyEmpty, "", null, null, out keyReason) &&
            !FileIdentity.DeleteEmptyDirectoryByHandle(onlyEmpty, "WRONG_KEY", null, null, out keyReason) &&
            Directory.Exists(onlyEmpty),
            "BUG-03: DeleteEmptyDirectoryByHandle must refuse missing or mismatched expectedKey.");
        var replacePlan = onlyEmptyEngine.Prepare(new[] { "temp" }, CancellationToken.None, 7);
        Directory.Delete(onlyEmpty);
        Directory.CreateDirectory(onlyEmpty);
        Directory.SetLastWriteTimeUtc(onlyEmpty, DateTime.UtcNow.AddDays(-10));
        var replaceExec = onlyEmptyEngine.Execute(replacePlan, CancellationToken.None, null, replacePlan.Files.Where(f => f.Path == onlyEmpty));
        Require(replaceExec.DeletedDirectories == 0 && replaceExec.Skipped == 1 && Directory.Exists(onlyEmpty),
            "BUG-03: Recreated same-named empty directory with a different CopyObject.Key must not be deleted.");

        // BUG-09: Cancellation right after file deletion before directory loop must mark Cancelled=true and report NotProcessedDirectories.
        var cancelAuditLog = new CleanupAuditLog(Path.Combine(root, "review-audit.json"));
        var cancelEngine = new CleanupEngine(scanner, drive, new[] { new CleanupSource("temp", "用户临时文件", tempBugRoot) },
            false, auditLog: cancelAuditLog);
        var cancelPlan = cancelEngine.Prepare(new[] { "temp" }, CancellationToken.None, 7);
        var cancelCts = new CancellationTokenSource();
        var cancelApproved = cancelPlan.Files.Where(f => f.Path == tempCleanFile || f.Path == cancelEmpty1 || f.Path == cancelEmpty2).ToArray();
        var cancelOut = cancelEngine.Execute(cancelPlan, cancelCts.Token, (done, total) => cancelCts.Cancel(), cancelApproved);
        string auditWarn;
        var cancelEntry = cancelAuditLog.TryRead(out auditWarn).First();
        Require(cancelOut.Cancelled && cancelOut.Deleted == 1 && cancelOut.NotProcessedDirectories == 3 &&
            Directory.Exists(cancelEmpty1) && Directory.Exists(cancelEmpty2) && Directory.Exists(fileSubDir) &&
            cancelEntry.Cancelled && cancelEntry.NotProcessedDirectoryCount == 3,
            "BUG-09/NEW-06: Cancelling before directory deletion must set Cancelled=true, count exact NotProcessedDirectories (2 explicit + 1 ancestor), and log it.");

        // BUG-05 & BUG-06: Chromium EntryStore external ownership verification & partial cleanup index preservation.
        var cacheBugLocal = Path.Combine(root, "ReviewCacheLocal");
        var cacheA = Directory.CreateDirectory(Path.Combine(cacheBugLocal, @"Google\Chrome\User Data\Default\Cache\Cache_Data")).FullName;
        var cacheB = Directory.CreateDirectory(Path.Combine(cacheBugLocal, @"Microsoft\Edge\User Data\Default\Cache\Cache_Data")).FullName;
        WriteChromiumBlockCache(cacheA, 1);
        WriteCacheBlock(cacheA, 0);
        var ownedExtA = WriteExternalCacheEntry(cacheA, "f_000001");
        var unownedExtA = WriteExternalCacheEntry(cacheA, "f_000099");
        WriteChromiumBlockCache(cacheB, 2);
        var ownedExtB = WriteExternalCacheEntry(cacheB, "f_000002");

        var chromeEngine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, cacheBugLocal, name => false);
        var cachePrev = chromeEngine.Preview(CancellationToken.None);
        var cacheItem = cachePrev.Items.Single(i => i.Id == ChromiumCache.Category);
        Require(cacheItem.Count == 7 && cacheItem.IsRecommendedPureCache,
            "BUG-05: Owned externals count while unowned f_000099 must be excluded.");
        var cachePlan = chromeEngine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
        Require(cachePlan.Files.Count == 7 && !cachePlan.Files.Any(f => f.Path == unownedExtA),
            "BUG-05: Prepare must exclude unreferenced external cache file f_000099.");

        // BUG-06: Partial selection on cacheA (leave cacheA\data_0 unchecked) + full selection on cacheB -> cacheA\index preserved, cacheB\index deleted.
        var partialSelected = cachePlan.Files.Where(f => f.Path != Path.Combine(cacheA, "data_0")).ToArray();
        var partialDry = chromeEngine.DryRun(cachePlan, partialSelected, CancellationToken.None);
        Require(partialDry.Skipped == 1 && partialDry.Details.Any(d => d.Contains("保留缓存索引")),
            "BUG-06: DryRun must flag preserving BlockIndex on partial directory selection.");
        var partialExec = chromeEngine.Execute(cachePlan, CancellationToken.None, null, partialSelected);
        Require(partialExec.Deleted == 5 && partialExec.Skipped == 1 &&
            File.Exists(Path.Combine(cacheA, "index")) && File.Exists(Path.Combine(cacheA, "data_0")) && File.Exists(unownedExtA) &&
            !File.Exists(ownedExtA) && !File.Exists(Path.Combine(cacheB, "index")) && !File.Exists(ownedExtB),
            "BUG-06: Partial cleanup preserves cacheA index while full cleanup deletes cacheB index independently.");

        // BUG-05: Late block modification invalidates external ownership before execution.
        var tamperCache = Directory.CreateDirectory(Path.Combine(cacheBugLocal, @"Google\Chrome\User Data\Profile 4\Cache\Cache_Data")).FullName;
        WriteChromiumBlockCache(tamperCache, 5);
        var tamperExt = WriteExternalCacheEntry(tamperCache, "f_000005");
        var tamperPlan = chromeEngine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
        File.WriteAllBytes(Path.Combine(tamperCache, "data_1"), new byte[128]);
        var tamperExec = chromeEngine.Execute(tamperPlan, CancellationToken.None, null, tamperPlan.Files);
        Require(File.Exists(tamperExt) && File.Exists(Path.Combine(tamperCache, "index")),
            "BUG-05: Corrupted or changed data_1 after Prepare must block external file deletion and preserve index.");

        // BUG-08 & BUG-15: Mid-run protection failure preserves partial count + writes audit log; audit distinguishes DeletedBytes vs FreeSpaceDeltaBytes.
        var bug08Dir = Directory.CreateDirectory(Path.Combine(root, "Bug08Src")).FullName;
        var b8File1 = OldFile(bug08Dir, "first.tmp", 512);
        var b8File2 = OldFile(bug08Dir, "second.tmp", 512);
        int protCalls = 0;
        Func<DirectoryProtection> midFailProt = () =>
        {
            protCalls++;
            return protCalls <= 4
                ? new DirectoryProtection()
                : DirectoryProtection.Unverifiable("模拟中途保护记录被锁定");
        };
        var b8Log = new CleanupAuditLog(Path.Combine(root, "bug08-audit.json"));
        var b8Engine = new CleanupEngine(scanner, drive, new[] { new CleanupSource("b8", "B8", bug08Dir) },
            false, protection: midFailProt, auditLog: b8Log);
        var b8Plan = b8Engine.Prepare(new[] { "b8" }, CancellationToken.None);
        var b8Out = b8Engine.Execute(b8Plan, CancellationToken.None, null, b8Plan.Files);
        var b8Entry = b8Log.TryRead(out auditWarn).First();
        Require(b8Out.Deleted == 1 && b8Out.NotProcessed == 1 && !String.IsNullOrEmpty(b8Out.Failure) &&
            b8Out.Failure.Contains("模拟中途保护记录被锁定") && !File.Exists(b8File1) && File.Exists(b8File2) &&
            b8Entry.DeletedCount == 1 && b8Entry.NotProcessedCount == 1 && b8Entry.DeletedBytes == 512,
            "BUG-08: Mid-run protection failure must stop safely, preserve Deleted/NotProcessed, populate Failure, and write audit entry.");

        var b8DoubleDir = Directory.CreateDirectory(Path.Combine(root, "Bug08DoubleSrc")).FullName;
        OldFile(b8DoubleDir, "a.tmp", 128);
        OldFile(b8DoubleDir, "b.tmp", 128);
        var b8BrokenAuditDir = Directory.CreateDirectory(Path.Combine(root, "Bug08BrokenAuditDir")).FullName;
        int protCalls2 = 0;
        var b8DoubleEngine = new CleanupEngine(scanner, drive, new[] { new CleanupSource("b8d", "B8D", b8DoubleDir) },
            false, protection: () => (++protCalls2 <= 4 ? new DirectoryProtection() : DirectoryProtection.Unverifiable("模拟双重异常保护中止")),
            auditLog: new CleanupAuditLog(b8BrokenAuditDir));
        var b8DoublePlan = b8DoubleEngine.Prepare(new[] { "b8d" }, CancellationToken.None);
        var b8DoubleOut = b8DoubleEngine.Execute(b8DoublePlan, CancellationToken.None, null, b8DoublePlan.Files);
        Require(b8DoubleOut.Deleted == 1 && b8DoubleOut.NotProcessed == 1 &&
            !String.IsNullOrEmpty(b8DoubleOut.Failure) && b8DoubleOut.Failure.Contains("模拟双重异常保护中止") &&
            !String.IsNullOrEmpty(b8DoubleOut.AuditWarning),
            "BUG-08: Broken audit log must not mask original protection Failure or partial Deleted count.");

        var negAudit = new CleanupAuditEntry
        {
            Module = "测试", Target = "C:\\", DeletedCount = 1, DeletedBytes = 2048, FreedBytes = 2048, FreeSpaceDeltaBytes = -512
        };
        var nullAudit = new CleanupAuditEntry
        {
            Module = "测试", Target = "C:\\", DeletedCount = 1, DeletedBytes = 2048, FreedBytes = 2048, FreeSpaceDeltaBytes = null
        };
        Require(negAudit.DeletedSizeText == Units.Size(2048) && negAudit.FreeSpaceDeltaText == "−" + Units.Size(512) &&
            nullAudit.FreeSpaceDeltaText == "未知",
            "BUG-15: Audit entry must separate DeletedBytes from FreeSpaceDeltaBytes including negative and unknown deltas.");

        // BUG-10, BUG-12 & BUG-14: Recommended pure cache allowlist, strict GPU path rules, and cloud recall file attributes.
        var bug10Local = Path.Combine(root, "Bug10Local");
        var b10Temp = Directory.CreateDirectory(Path.Combine(bug10Local, "Temp")).FullName;
        var b10Wer = Directory.CreateDirectory(Path.Combine(bug10Local, @"Microsoft\Windows\WER\ReportArchive")).FullName;
        OldFile(b10Temp, "a.tmp", 64);
        OldFile(b10Wer, "a.wer", 64);
        var b10D3dDate = Directory.CreateDirectory(Path.Combine(bug10Local, @"D3DSCache\20261218")).FullName;
        var b10D3dGood = Directory.CreateDirectory(Path.Combine(bug10Local, @"D3DSCache\1933c870be838b51")).FullName;
        var b10NvDx = Directory.CreateDirectory(Path.Combine(bug10Local, @"NVIDIA\DXCache")).FullName;
        var b10NvDate = Directory.CreateDirectory(Path.Combine(b10NvDx, "20261218")).FullName;
        var b10AmdDx = Directory.CreateDirectory(Path.Combine(bug10Local, @"AMD\DxCache")).FullName;
        var badCacheFile1 = OldFile(b10D3dDate, "bad.dxcache", 64);
        var badCacheFile2 = OldFile(Path.Combine(bug10Local, "D3DSCache"), "plain.cache", 64);
        var badCacheFile3 = OldFile(b10NvDate, "nested.nvph", 64);
        var badCacheFile4 = OldFile(b10AmdDx, "generic.cache", 64);
        var goodGpu1 = OldFile(b10D3dGood, "ok.dxcache", 64);
        var goodGpu2 = OldFile(b10NvDx, "ok.nvph", 64);

        var b10Engine = new CleanupEngine(scanner, drive, DirectoryProtection.StandardSources(bug10Local), false, bug10Local, name => false);
        var b10Prev = b10Engine.Preview(CancellationToken.None);
        Require(!b10Prev.Items.Single(i => i.Id == "temp").IsRecommendedPureCache &&
            !b10Prev.Items.Single(i => i.Id == "archive").IsRecommendedPureCache &&
            b10Prev.Items.Single(i => i.Id == GpuShaderCache.Category).IsRecommendedPureCache &&
            b10Prev.Items.Single(i => i.Id == ChromiumCache.Category).IsRecommendedPureCache,
            "BUG-10: Recommended pure cache flag must exclude Temp and WER error reports.");
        Require(b10Prev.Items.Single(i => i.Id == GpuShaderCache.Category).Count == 2,
            "BUG-12: GPU shader cache must reject date folders and .cache files.");
        var b10GpuPlan = b10Engine.Prepare(new[] { GpuShaderCache.Category }, CancellationToken.None);
        Require(b10GpuPlan.Files.Select(f => f.Path).OrderBy(p => p).SequenceEqual(new[] { goodGpu1, goodGpu2 }.OrderBy(p => p)) &&
            File.Exists(badCacheFile1) && File.Exists(badCacheFile2) && File.Exists(badCacheFile3) && File.Exists(badCacheFile4),
            "BUG-12: GPU Prepare must select only strict vendor shader paths.");

        Require(!CleanupAttributes.Ordinary(0x40000U) && !CleanupAttributes.Ordinary(0x400000U) &&
            !CleanupAttributes.Ordinary((uint)FileAttributes.Offline),
            "BUG-14: CleanupAttributes.Ordinary must reject RECALL_ON_OPEN, RECALL_ON_DATA_ACCESS, and Offline.");

        Console.WriteLine("PASS: audit regressions BUG-02,03,05,06,07,08,09,10,11,12,14,15 verified cleanly.");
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
        Require(groupA.Artifacts.Count == 2 && groupA.TotalBytes == 0 && groupA.Artifacts.Sum(a => a.Bytes) == 2048 &&
            groupB.Artifacts.Count == 2 && groupB.TotalBytes == 1536,
            "Monorepo sub-artifacts must aggregate to a single BuildArtifactProjectGroup (cleanable-only TotalBytes).");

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

    private static void SecondReviewRegressionChecks(string root)
    {
        var drive = Path.GetPathRoot(root);
        var scanner = new DiskScanner();

        // NEW-01: Corrupted BlockIndex/EntryStore chains must fail-closed (no partial ownership).
        var n1Base = Directory.CreateDirectory(Path.Combine(root, "New01Chains")).FullName;
        var n1Valid = Directory.CreateDirectory(Path.Combine(n1Base, @"Google\Chrome\User Data\Default\Cache\Cache_Data")).FullName;
        var n1Trunc = Directory.CreateDirectory(Path.Combine(n1Base, @"Google\Chrome\User Data\Profile 1\Cache\Cache_Data")).FullName;
        var n1Type = Directory.CreateDirectory(Path.Combine(n1Base, @"Google\Chrome\User Data\Profile 2\Cache\Cache_Data")).FullName;
        var n1Oob = Directory.CreateDirectory(Path.Combine(n1Base, @"Google\Chrome\User Data\Profile 3\Cache\Cache_Data")).FullName;
        var n1Cycle = Directory.CreateDirectory(Path.Combine(n1Base, @"Google\Chrome\User Data\Profile 4\Cache\Cache_Data")).FullName;

        WriteChromiumBlockCache(n1Valid, 1, 2);
        WriteExternalCacheEntry(n1Valid, "f_000001");
        WriteExternalCacheEntry(n1Valid, "f_000002");

        // Truncated chain: entry 0 references missing data_2 block
        WriteChromiumBlockCache(n1Trunc, 1);
        var truncD1 = File.ReadAllBytes(Path.Combine(n1Trunc, "data_1"));
        Buffer.BlockCopy(BitConverter.GetBytes(0xA0020000U), 0, truncD1, 8192 + 4, 4);
        File.WriteAllBytes(Path.Combine(n1Trunc, "data_1"), truncD1);
        WriteExternalCacheEntry(n1Trunc, "f_000001");

        // Invalid block type: entry 0 next pointer has 0xB0010000U
        WriteChromiumBlockCache(n1Type, 1);
        var typeD1 = File.ReadAllBytes(Path.Combine(n1Type, "data_1"));
        Buffer.BlockCopy(BitConverter.GetBytes(0xB0010000U), 0, typeD1, 8192 + 4, 4);
        File.WriteAllBytes(Path.Combine(n1Type, "data_1"), typeD1);
        WriteExternalCacheEntry(n1Type, "f_000001");

        // Out-of-bounds offset: 0xA00100FFU beyond data_1 length
        WriteChromiumBlockCache(n1Oob, 1);
        var oobD1 = File.ReadAllBytes(Path.Combine(n1Oob, "data_1"));
        Buffer.BlockCopy(BitConverter.GetBytes(0xA00100FFU), 0, oobD1, 8192 + 4, 4);
        File.WriteAllBytes(Path.Combine(n1Oob, "data_1"), oobD1);
        WriteExternalCacheEntry(n1Oob, "f_000001");

        // Cyclic chain: entry 0 -> entry 1 -> entry 0
        WriteChromiumBlockCache(n1Cycle, 1, 2);
        var cycD1 = File.ReadAllBytes(Path.Combine(n1Cycle, "data_1"));
        Buffer.BlockCopy(BitConverter.GetBytes(0xA0010000U), 0, cycD1, 8192 + 256 + 4, 4);
        File.WriteAllBytes(Path.Combine(n1Cycle, "data_1"), cycD1);
        WriteExternalCacheEntry(n1Cycle, "f_000001");
        WriteExternalCacheEntry(n1Cycle, "f_000002");

        ChromiumCache.BlockCacheOwnership own;
        Require(ChromiumCache.TryReadBlockOwnership(n1Valid, out own) &&
            own.ContainsExternal(Path.Combine(n1Valid, "f_000001")) &&
            own.ContainsExternal(Path.Combine(n1Valid, "f_000002")),
            "NEW-01: Valid EntryStore chain must resolve ownership.");
        Require(!own.ContainsExternal(Path.Combine(n1Valid + "-other", "f_000001")) &&
            !own.ContainsExternal(Path.Combine(n1Valid, "nested", "f_000001")) &&
            !own.ContainsExternal("f_000001") && !own.ContainsExternal(null) &&
            ChromiumCache.Format(null) == CacheFormat.None && ChromiumCache.Format("bad\0path") == CacheFormat.None &&
            !ChromiumCache.Verify(CacheFormat.BlockIndex, Path.Combine(n1Valid, "other"), 432, File.ReadAllBytes(Path.Combine(n1Valid, "index"))),
            "A valid Chromium header or external basename must not prove ownership in an unrelated directory.");
        Console.WriteLine("PASS: HARDEN Chromium external ownership requires an exact parent and valid file name.");
        var bounds = Directory.CreateDirectory(Path.Combine(root, "cache-counts")).FullName;
        foreach (var bad in new[] { "low", "high", "missing", "reserved", "overlap", "short", "capacity", "negative" })
        {
            WriteChromiumBlockCache(bounds, 1, 2);
            string index = Path.Combine(bounds, "index");
            string data = Path.Combine(bounds, "data_1");
            var idx = File.ReadAllBytes(index);
            var block = File.ReadAllBytes(data);
            switch (bad)
            {
                case "low": idx[8] = 1; break;
                case "high": idx[8] = 3; break;
                case "missing": Array.Clear(block, 8192 + 4, 4); break;
                case "reserved": idx[371] = 0xA4; break;
                case "overlap": idx[371] = 0xA1; break;
                case "short": block[8192 + 7] = 0xA3; Array.Resize(ref block, 8192 + 2 * 256); break;
                case "capacity": Array.Copy(BitConverter.GetBytes(Int32.MaxValue), 0, block, 20, 4); break;
                case "negative": Array.Copy(BitConverter.GetBytes(-1), 0, block, 16, 4); break;
            }
            File.WriteAllBytes(index, idx);
            File.WriteAllBytes(data, block);
            Require(!ChromiumCache.HasVerifiedBlockIndex(bounds), "Invalid EntryStore accepted: " + bad);
        }
        WriteChromiumBlockCache(bounds, 1);
        var goodIndex = Path.Combine(bounds, "index");
        var wide = File.ReadAllBytes(goodIndex);
        wide[371] = 0xA3;
        File.WriteAllBytes(goodIndex, wide);
        Require(ChromiumCache.HasVerifiedBlockIndex(bounds), "Valid four-block EntryStore was rejected.");
        Console.WriteLine("PASS: HARDEN Chromium chain counts, capacity, reserved bits and multi-block coverage.");
        var later = WriteCacheBlock(n1Valid, 2);
        Require(!own.VerifyUnchanged(), "A newly created optional data block invalidates ownership.");
        File.Delete(later);
        Directory.CreateDirectory(later);
        Require(!ChromiumCache.HasVerifiedBlockIndex(n1Valid), "A directory cannot count as an absent data block.");
        Directory.Delete(later);
        string cacheAlias = Path.Combine(n1Base, "Alias");
        MigrationJunction.Create(cacheAlias, n1Valid);
        try
        {
            Require(!ChromiumCache.HasVerifiedBlockIndex(cacheAlias) && own.VerifyUnchanged(),
                "A linked cache directory is unsafe, original must stay valid.");
        }
        finally { Directory.Delete(cacheAlias); }
        Require(!ChromiumCache.HasVerifiedBlockIndex("bad\0dir") &&
            !ChromiumCache.BlockCacheOwnership.ConfirmPathAbsent(Path.Combine(n1Base, "missing", "data_3")),
            "Invalid path or absent parent must not prove block absence.");
        Console.WriteLine("PASS: HARDEN cache directory chain, optional block creation and exact absence check.");
        Require(!ChromiumCache.TryReadBlockOwnership(n1Trunc, out own) &&
            !ChromiumCache.TryReadBlockOwnership(n1Type, out own) &&
            !ChromiumCache.TryReadBlockOwnership(n1Oob, out own) &&
            !ChromiumCache.TryReadBlockOwnership(n1Cycle, out own),
            "NEW-01: Truncated, invalid-type, OOB, and cyclic EntryStore chains must fail-closed.");

        var n1Engine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, n1Base, name => false);
        var n1Plan = n1Engine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
        Require(n1Plan.Files.All(f => f.Source.Path == n1Valid) && n1Plan.Files.Count == 4,
            "NEW-01: Corrupted chain dirs must be completely rejected without affecting valid dir.");
        var n1Exec = n1Engine.Execute(n1Plan, CancellationToken.None, null, n1Plan.Files);
        Require(n1Exec.Deleted == 4 && !File.Exists(Path.Combine(n1Valid, "index")) &&
            File.Exists(Path.Combine(n1Trunc, "f_000001")) && File.Exists(Path.Combine(n1Cycle, "f_000001")) &&
            File.Exists(Path.Combine(n1Oob, "index")) && File.Exists(Path.Combine(n1Type, "index")),
            "NEW-01: Clean dir deletes while all malformed chain dirs remain completely untouched.");

        // NEW-02: Mid-batch ownership mutation must stop remaining externals and index in mutated dir only.
        var n2Base = Directory.CreateDirectory(Path.Combine(root, "New02MidMutate")).FullName;
        var n2DirA = Directory.CreateDirectory(Path.Combine(n2Base, @"Google\Chrome\User Data\Default\Cache\Cache_Data")).FullName;
        var n2DirB = Directory.CreateDirectory(Path.Combine(n2Base, @"Microsoft\Edge\User Data\Default\Cache\Cache_Data")).FullName;
        WriteChromiumBlockCache(n2DirA, 1, 2);
        var n2ExtA1 = WriteExternalCacheEntry(n2DirA, "f_000001");
        var n2ExtA2 = WriteExternalCacheEntry(n2DirA, "f_000002");
        WriteChromiumBlockCache(n2DirB, 3);
        var n2ExtB = WriteExternalCacheEntry(n2DirB, "f_000003");
        var n2Engine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, n2Base, name => false);
        var n2Plan = n2Engine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
        bool mutatedA = false;
        var n2Out = n2Engine.Execute(n2Plan, CancellationToken.None, (done, total) =>
        {
            if (!mutatedA && done == 1)
            {
                mutatedA = true;
                File.WriteAllBytes(Path.Combine(n2DirA, "index"), new byte[64]);
            }
        }, n2Plan.Files);
        Require(mutatedA && !File.Exists(n2ExtA1) && File.Exists(n2ExtA2) &&
            File.Exists(Path.Combine(n2DirA, "data_1")) && File.Exists(Path.Combine(n2DirA, "index")) &&
            n2Out.Details.Any(d => d.Contains("缓存索引或块文件已变化")) &&
            !File.Exists(n2ExtB) && !File.Exists(Path.Combine(n2DirB, "data_1")) && !File.Exists(Path.Combine(n2DirB, "index")),
            "NEW-02: Mid-batch index mutation must preserve remaining dirA files/index and still complete dirB.");

        // NEW-02 recreated block file: after data_1 is deleted in-batch, recreating data_1 at same path must halt data_2 and index.
        var n2RecBase = Directory.CreateDirectory(Path.Combine(root, "New02RecreatedBlock")).FullName;
        var n2RecDir = Directory.CreateDirectory(Path.Combine(n2RecBase, @"Google\Chrome\User Data\Default\Cache\Cache_Data")).FullName;
        var n2CleanDir = Directory.CreateDirectory(Path.Combine(n2RecBase, @"Microsoft\Edge\User Data\Default\Cache\Cache_Data")).FullName;
        WriteChromiumBlockCache(n2RecDir);
        var n2RecData2 = WriteCacheBlock(n2RecDir, 2);
        WriteChromiumBlockCache(n2CleanDir);
        var n2RecEngine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, n2RecBase, name => false);
        var n2RecPlan = n2RecEngine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
        bool recreatedData1 = false;
        var n2RecOut = n2RecEngine.Execute(n2RecPlan, CancellationToken.None, (done, total) =>
        {
            if (!recreatedData1 && done == 1)
            {
                recreatedData1 = true;
                WriteCacheBlock(n2RecDir, 1);
            }
        }, n2RecPlan.Files);
        Require(recreatedData1 && File.Exists(Path.Combine(n2RecDir, "data_1")) &&
            File.Exists(n2RecData2) && File.Exists(Path.Combine(n2RecDir, "index")) &&
            n2RecOut.Details.Any(d => d.Contains("缓存索引或块文件已变化")) &&
            !File.Exists(Path.Combine(n2CleanDir, "data_1")) && !File.Exists(Path.Combine(n2CleanDir, "index")),
            "NEW-02: Recreated data_1 after in-batch deletion must fail ownership check, keep data_2/index, and still clean independent dir.");

        // NEW-03: Excluded associated file during Prepare must preserve dir index in both DryRun and Execute.
        foreach (bool existing in new[] { false, true })
        {
            var local = Path.Combine(root, "rankings-" + existing);
            var dir = Directory.CreateDirectory(Path.Combine(local, @"Google\Chrome\User Data\Default\Cache\Cache_Data")).FullName;
            WriteChromiumBlockCache(dir);
            if (existing) WriteCacheBlock(dir, 0);
            var engine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, local, name => false);
            var plan = engine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
            Require(plan.Files.Count == (existing ? 3 : 2), "Ranking block selection mismatch.");
            if (!existing) WriteCacheBlock(dir, 0);
            var result = engine.Execute(plan, CancellationToken.None, (done, total) =>
            {
                if (existing && done == 1) WriteCacheBlock(dir, 0);
            }, plan.Files);
            Require(result.Deleted == (existing ? 1 : 0) && result.Skipped == 2 &&
                File.Exists(Path.Combine(dir, "index")) && File.Exists(Path.Combine(dir, "data_1")) &&
                File.Exists(Path.Combine(dir, "data_0")), "New or recreated data_0 did not stop cache deletion.");
        }
        Console.WriteLine("PASS: HARDEN Chromium new or recreated ranking blocks preserve index and entry data.");

        var n3Base = Directory.CreateDirectory(Path.Combine(root, "New03Excluded")).FullName;
        var n3RoDir = Directory.CreateDirectory(Path.Combine(n3Base, @"Google\Chrome\User Data\Default\Cache\Cache_Data")).FullName;
        var n3BadHdrDir = Directory.CreateDirectory(Path.Combine(n3Base, @"Google\Chrome\User Data\Profile 1\Cache\Cache_Data")).FullName;
        var n3CleanDir = Directory.CreateDirectory(Path.Combine(n3Base, @"Microsoft\Edge\User Data\Default\Cache\Cache_Data")).FullName;
        WriteChromiumBlockCache(n3RoDir, 1);
        WriteExternalCacheEntry(n3RoDir, "f_000001");
        var n3RoData0 = WriteCacheBlock(n3RoDir, 0);
        File.SetAttributes(n3RoData0, FileAttributes.ReadOnly);
        WriteChromiumBlockCache(n3BadHdrDir, 1);
        WriteExternalCacheEntry(n3BadHdrDir, "f_000001");
        var n3CorruptData0 = Path.Combine(n3BadHdrDir, "data_0");
        File.WriteAllBytes(n3CorruptData0, new byte[8192]);
        WriteChromiumBlockCache(n3CleanDir, 2);
        WriteExternalCacheEntry(n3CleanDir, "f_000002");
        try
        {
            var n3Engine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, n3Base, name => false);
            var n3Plan = n3Engine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
            var n3Dry = n3Engine.DryRun(n3Plan, n3Plan.Files, CancellationToken.None);
            Require(n3Dry.Skipped == 2 && n3Dry.Details.Count(d => d.Contains("保留缓存索引")) == 2,
                "NEW-03: DryRun must report preserving BlockIndex when any associated file was excluded in Prepare.");
            var n3Exec = n3Engine.Execute(n3Plan, CancellationToken.None, null, n3Plan.Files);
            Require(n3Exec.Skipped == 2 && File.Exists(Path.Combine(n3RoDir, "index")) && File.Exists(n3RoData0) &&
                File.Exists(Path.Combine(n3BadHdrDir, "index")) && File.Exists(n3CorruptData0) &&
                !File.Exists(Path.Combine(n3CleanDir, "index")) && !File.Exists(Path.Combine(n3CleanDir, "f_000002")),
                "NEW-03: Execute must preserve BlockIndex in dirs with Prepare exclusions while deleting clean dir completely.");
        }
        finally
        {
            if (File.Exists(n3RoData0)) File.SetAttributes(n3RoData0, FileAttributes.Normal);
        }

        // NEW-04: Reject BlockIndex and BlockData together when ownership fails; SimpleCache stays unaffected.
        var n4Base = Directory.CreateDirectory(Path.Combine(root, "New04BlockAll")).FullName;
        var n4MissingD1 = Directory.CreateDirectory(Path.Combine(n4Base, @"Google\Chrome\User Data\Default\Cache\Cache_Data")).FullName;
        var n4TruncIdx = Directory.CreateDirectory(Path.Combine(n4Base, @"Google\Chrome\User Data\Profile 1\Cache\Cache_Data")).FullName;
        var n4BadEntrySize = Directory.CreateDirectory(Path.Combine(n4Base, @"Google\Chrome\User Data\Profile 2\Cache\Cache_Data")).FullName;
        var n4Simple = Directory.CreateDirectory(Path.Combine(n4Base, @"Google\Chrome\User Data\Default\Code Cache\js")).FullName;

        WriteChromiumBlockCache(n4MissingD1);
        WriteCacheBlock(n4MissingD1, 0);
        File.Delete(Path.Combine(n4MissingD1, "data_1"));

        WriteChromiumBlockCache(n4TruncIdx);
        var idxBytes = new byte[384];
        Buffer.BlockCopy(BitConverter.GetBytes(0xC103CAC3U), 0, idxBytes, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(0x00030000U), 0, idxBytes, 4, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(64), 0, idxBytes, 28, 4);
        File.WriteAllBytes(Path.Combine(n4TruncIdx, "index"), idxBytes);

        WriteChromiumBlockCache(n4BadEntrySize);
        var badD1 = File.ReadAllBytes(Path.Combine(n4BadEntrySize, "data_1"));
        Buffer.BlockCopy(BitConverter.GetBytes(512), 0, badD1, 12, 4);
        File.WriteAllBytes(Path.Combine(n4BadEntrySize, "data_1"), badD1);

        var n4SimpleFile = WriteSimpleCacheEntry(n4Simple, "abcdef0123456789_0");

        var n4Engine = new CleanupEngine(scanner, drive, new CleanupSource[0], false, n4Base, name => false);
        var n4Prev = n4Engine.Preview(CancellationToken.None);
        var n4Item = n4Prev.Items.Single(i => i.Id == ChromiumCache.Category);
        Require(n4Item.Count == 1, "NEW-04: Preview must include only SimpleCache entry and reject all broken block dirs.");
        var n4Plan = n4Engine.Prepare(new[] { ChromiumCache.Category }, CancellationToken.None);
        Require(n4Plan.Files.Count == 1 && n4Plan.Files[0].Path == n4SimpleFile,
            "NEW-04: Prepare must exclude all BlockIndex and BlockData when ownership fails.");
        var n4Out = n4Engine.Execute(n4Plan, CancellationToken.None, null, n4Plan.Files);
        Require(n4Out.Deleted == 1 && !File.Exists(n4SimpleFile) &&
            File.Exists(Path.Combine(n4MissingD1, "index")) && File.Exists(Path.Combine(n4MissingD1, "data_0")) &&
            File.Exists(Path.Combine(n4TruncIdx, "index")) && File.Exists(Path.Combine(n4TruncIdx, "data_1")) &&
            File.Exists(Path.Combine(n4BadEntrySize, "index")) && File.Exists(Path.Combine(n4BadEntrySize, "data_1")),
            "NEW-04: SimpleCache cleans normally while missing-data_1, truncated-index, and bad-entrySize block files remain.");

        // NEW-06: Exact NotProcessedDirectories when ProtectionFailureException throws inside DeleteEmptyDirectoryByHandle BeforeDelete.
        var n6SingleRoot = Directory.CreateDirectory(Path.Combine(root, "New06Single")).FullName;
        var n6SingleSub = Directory.CreateDirectory(Path.Combine(n6SingleRoot, "only-anc")).FullName;
        OldFile(n6SingleSub, "f.tmp", 128);
        int sCalls = 0;
        var sAudit = new CleanupAuditLog(Path.Combine(root, "n6-single-audit.json"));
        var n6SingleEngine = new CleanupEngine(scanner, drive, new[] { new CleanupSource("temp", "用户临时文件", n6SingleRoot) },
            false, protection: () => { sCalls++; return sCalls == 6 ? DirectoryProtection.Unverifiable("单祖先最后检查锁定") : new DirectoryProtection(); },
            auditLog: sAudit);
        var n6SinglePlan = n6SingleEngine.Prepare(new[] { "temp" }, CancellationToken.None, 7);
        var n6SingleOut = n6SingleEngine.Execute(n6SinglePlan, CancellationToken.None, null, n6SinglePlan.Files);
        string n6Warn;
        var sEntry = sAudit.TryRead(out n6Warn).First();
        Require(!String.IsNullOrEmpty(n6SingleOut.Failure) && !n6SingleOut.Cancelled &&
            n6SingleOut.Deleted == 1 && n6SingleOut.DeletedDirectories == 0 &&
            n6SingleOut.NotProcessed == 0 && n6SingleOut.NotProcessedDirectories == 1 &&
            sEntry.NotProcessedDirectoryCount == 1 && Directory.Exists(n6SingleSub),
            "NEW-06: Single ancestor failure inside BeforeDelete must count 1 NotProcessedDirectory.");

        var n6MultiRoot = Directory.CreateDirectory(Path.Combine(root, "New06Multi")).FullName;
        var n6Outer = Directory.CreateDirectory(Path.Combine(n6MultiRoot, "outer")).FullName;
        var n6Inner = Directory.CreateDirectory(Path.Combine(n6Outer, "inner")).FullName;
        OldFile(n6Inner, "f.tmp", 128);
        int mCalls = 0;
        var mAudit = new CleanupAuditLog(Path.Combine(root, "n6-multi-audit.json"));
        // Call sequence: 1=Prepare, 2=Execute entry, 3=Execute loop Start, 4=file BeforeDelete, 5=inner ReadVerified, 6=inner BeforeDelete, 7=outer ReadVerified, 8=outer BeforeDelete
        var n6MultiEngine = new CleanupEngine(scanner, drive, new[] { new CleanupSource("temp", "用户临时文件", n6MultiRoot) },
            false, protection: () => { mCalls++; return mCalls == 8 ? DirectoryProtection.Unverifiable("多祖先外层BeforeDelete锁定") : new DirectoryProtection(); },
            auditLog: mAudit);
        var n6MultiPlan = n6MultiEngine.Prepare(new[] { "temp" }, CancellationToken.None, 7);
        var n6MultiOut = n6MultiEngine.Execute(n6MultiPlan, CancellationToken.None, null, n6MultiPlan.Files);
        var mEntry = mAudit.TryRead(out n6Warn).First();
        Require(!String.IsNullOrEmpty(n6MultiOut.Failure) && !n6MultiOut.Cancelled &&
            n6MultiOut.DeletedDirectories == 1 && n6MultiOut.NotProcessedDirectories == 1 &&
            mEntry.NotProcessedDirectoryCount == 1 && !Directory.Exists(n6Inner) && Directory.Exists(n6Outer),
            "NEW-06: Multi-ancestor failure on outer BeforeDelete after inner deletion must count remaining outer directory accurately.");

        // NEW-07: Safe Int64.MinValue formatting without OverflowException.
        var deltaNull = new CleanupAuditEntry { FreeSpaceDeltaBytes = null };
        var deltaZero = new CleanupAuditEntry { FreeSpaceDeltaBytes = 0L };
        var deltaPos = new CleanupAuditEntry { FreeSpaceDeltaBytes = 512L };
        var deltaNeg = new CleanupAuditEntry { FreeSpaceDeltaBytes = -512L };
        var deltaMax = new CleanupAuditEntry { FreeSpaceDeltaBytes = long.MaxValue };
        var deltaMin = new CleanupAuditEntry { FreeSpaceDeltaBytes = long.MinValue };
        Require(deltaNull.FreeSpaceDeltaText == "未知" &&
            deltaZero.FreeSpaceDeltaText == "0 B" &&
            deltaPos.FreeSpaceDeltaText == "+512 B" &&
            deltaNeg.FreeSpaceDeltaText == "−512 B" &&
            deltaMax.FreeSpaceDeltaText.StartsWith("+") &&
            deltaMin.FreeSpaceDeltaText.StartsWith("−") &&
            Units.SignedSize(long.MinValue).StartsWith("−"),
            "NEW-07: FreeSpaceDeltaText must format null/0/+512/-512/MaxValue/MinValue safely without OverflowException.");

        // BUG-15 completion: True v1.3.7 legacy JSON round-trip with v1.3.8+ append.
        var v137Path = Path.Combine(root, "v137-legacy-audit.json");
        var v137Json = "{\"SchemaVersion\":1,\"Entries\":[{\"Id\":\"legacy-137\",\"TimestampUtc\":\"2026-12-01T00:00:00.0000000Z\",\"Module\":\"安全清理\",\"Target\":\"C:\\\\\\\\\",\"DeletedDirectoryCount\":1,\"DeletedItemCount\":1,\"DeletedCount\":2,\"SkippedCount\":0,\"NotProcessedCount\":0,\"FreedBytes\":2048,\"Cancelled\":false,\"Details\":[\"legacy ok\"]}]}";
        File.WriteAllText(v137Path, v137Json);
        var v137Log = new CleanupAuditLog(v137Path);
        string v137Warn;
        var initialLegacy = v137Log.TryRead(out v137Warn);
        Require(String.IsNullOrEmpty(v137Warn) && initialLegacy.Count == 1 &&
            initialLegacy[0].DeletedBytes == 0 && initialLegacy[0].FreedBytes == 2048 &&
            initialLegacy[0].DeletedSizeText == "2.0 KiB" && initialLegacy[0].FreeSpaceDeltaText == "未知",
            "BUG-15: Reading real v1.3.7 JSON must map legacy FreedBytes cleanly and show 未知 for FreeSpaceDeltaText.");
        string appendWarn = v137Log.TryAppend(new CleanupAuditEntry
        {
            Id = "new-138",
            TimestampUtc = "2026-12-18T12:00:00.0000000Z",
            Module = "重复文件",
            Target = "D:\\Data",
            DeletedCount = 3,
            DeletedBytes = 4096,
            FreedBytes = 4096,
            FreeSpaceDeltaBytes = long.MinValue
        });
        Require(String.IsNullOrEmpty(appendWarn),
            "BUG-15: Appending a v1.3.8+ audit entry after v1.3.7 legacy file must succeed.");
        var roundTrip = v137Log.TryRead(out v137Warn);
        Require(String.IsNullOrEmpty(v137Warn) && roundTrip.Count == 2 &&
            roundTrip[0].Id == "new-138" && roundTrip[0].DeletedBytes == 4096 && roundTrip[0].FreeSpaceDeltaBytes == long.MinValue &&
            roundTrip[1].Id == "legacy-137" && roundTrip[1].DeletedSizeText == "2.0 KiB" && roundTrip[1].FreeSpaceDeltaText == "未知",
            "BUG-15: Re-reading after append must preserve both legacy v1.3.7 entry and new v1.3.8+ entry without overflow.");

        Console.WriteLine("PASS: second-round audit fixes (NEW-01..04, NEW-06..07, and v1.3.7 audit round-trip) verified.");
    }

    private static void P1ReviewChecks(string root)
    {
        var drive = Path.GetPathRoot(root);
        var env = new DuplicatePathEnvironment
        {
            WindowsDir = Path.Combine(root, "FakeWin"),
            ProgramFiles = Path.Combine(root, "FakePF"),
            ProgramFilesX86 = Path.Combine(root, "FakePF86"),
            ProgramData = Path.Combine(root, "FakePD"),
            UserProfile = Path.Combine(root, "FakeUser"),
            LocalAppData = Path.Combine(root, "FakeLocal"),
            RoamingAppData = Path.Combine(root, "FakeRoaming"),
            BlockGenericUsersAppData = false
        };

        // BUG-01: DuplicateFinder must hard-block .git directories, .GIT, nested .git\index, worktree .git files, and forged plans.
        var gitSandbox = Directory.CreateDirectory(Path.Combine(root, "Bug01Git")).FullName;
        var gitRepo = Directory.CreateDirectory(Path.Combine(gitSandbox, "repo")).FullName;
        var dotGitDir = Directory.CreateDirectory(Path.Combine(gitRepo, ".git")).FullName;
        var gitIndex = Path.Combine(dotGitDir, "index");
        File.WriteAllBytes(gitIndex, new byte[4096]);
        var gitIndexDup = Path.Combine(gitSandbox, "copy-of-index.bin");
        File.WriteAllBytes(gitIndexDup, new byte[4096]);

        var worktree = Directory.CreateDirectory(Path.Combine(gitSandbox, "wt")).FullName;
        var worktreeGitFile = Path.Combine(worktree, ".git");
        var gitPointerContent = System.Text.Encoding.UTF8.GetBytes("gitdir: ../repo/.git/worktrees/wt\n" + new string(' ', 128));
        File.WriteAllBytes(worktreeGitFile, gitPointerContent);
        var worktreeDup = Path.Combine(gitSandbox, "wt-copy.txt");
        File.WriteAllBytes(worktreeDup, gitPointerContent);

        Require(DuplicateFinder.IsHardcodedSensitiveName(".git") && DuplicateFinder.IsHardcodedSensitiveName(".GIT"),
            "BUG-01: IsHardcodedSensitiveName must block .git case-insensitively.");
        Require(DuplicateFinder.SensitiveSegmentReason(@"D:\proj\.git\index") != null &&
            DuplicateFinder.SensitiveSegmentReason(@"D:\proj\.GIT\HEAD") != null &&
            DuplicateFinder.SensitiveSegmentReason(@"D:\wt\.git") != null,
            "BUG-01: SensitiveSegmentReason must block any .git path segment.");

        bool blockedGitRoot = false;
        try { DuplicateFinder.ValidateScanRoot(dotGitDir, env); }
        catch (IOException) { blockedGitRoot = true; }
        Require(blockedGitRoot, "BUG-01: ValidateScanRoot must reject .git directory directly.");

        var upperGitDir = Directory.CreateDirectory(Path.Combine(gitSandbox, "upper", ".GIT")).FullName;
        bool blockedUpperGit = false;
        try { DuplicateFinder.ValidateScanRoot(upperGitDir, env); }
        catch (IOException) { blockedUpperGit = true; }
        Require(blockedUpperGit, "BUG-01: ValidateScanRoot must reject .GIT directory directly.");

        var gitScan = DuplicateFinder.Scan(gitSandbox, 1, CancellationToken.None, null, env);
        Require(!gitScan.Groups.SelectMany(g => g.Entries).Any(e =>
            String.Equals(e.Path, gitIndex, StringComparison.OrdinalIgnoreCase) ||
            String.Equals(e.Path, worktreeGitFile, StringComparison.OrdinalIgnoreCase)),
            "BUG-01: Scan must exclude nested .git\\index and worktree .git files.");

        // Forged scan referencing .git\index and worktree .git file must still be blocked by Prepare/DryRun/Execute.
        foreach (var protectedTarget in new[] { new { Path = gitIndex, Keep = gitIndexDup, Bytes = 4096L },
                                                new { Path = worktreeGitFile, Keep = worktreeDup, Bytes = (long)gitPointerContent.Length } })
        {
            FileIdentity pid = default(FileIdentity), kid = default(FileIdentity);
            uint pl, kl;
            string pr, kr;
            Require(FileIdentity.TryReadArtifact(protectedTarget.Path, out pid, out pl, out pr) &&
                FileIdentity.TryReadArtifact(protectedTarget.Keep, out kid, out kl, out kr),
                "BUG-01 fixture files must be readable.");
            byte[] sha;
            using (var s = System.Security.Cryptography.SHA256.Create())
                sha = s.ComputeHash(File.ReadAllBytes(protectedTarget.Path));
            var hex = BitConverter.ToString(sha).Replace("-", "").ToLowerInvariant();
            var forgedScan = new DuplicateScanResult { Root = gitSandbox, DriveRoot = drive, MinBytes = 1 };
            var forgedTarget = new DuplicateFileEntry
            {
                Name = Path.GetFileName(protectedTarget.Path),
                Path = protectedTarget.Path,
                Bytes = protectedTarget.Bytes,
                GroupHash = hex,
                Sha256Bytes = sha,
                Identity = pid,
                CanDelete = true,
                Selected = true
            };
            var forgedKeep = new DuplicateFileEntry
            {
                Name = Path.GetFileName(protectedTarget.Keep),
                Path = protectedTarget.Keep,
                Bytes = protectedTarget.Bytes,
                GroupHash = hex,
                Sha256Bytes = sha,
                Identity = kid,
                CanDelete = true,
                Selected = false
            };
            var fg = new DuplicateGroup { HashHex = hex, FileBytes = protectedTarget.Bytes };
            fg.Entries.Add(forgedTarget);
            fg.Entries.Add(forgedKeep);
            forgedScan.Groups.Add(fg);

            bool prepareBlocked = false;
            try { DuplicateFinder.Prepare(forgedScan, new[] { forgedTarget }); }
            catch (IOException) { prepareBlocked = true; }
            Require(prepareBlocked && File.Exists(protectedTarget.Path),
                "BUG-01: Prepare must block forged .git target.");

            var forgedPlan = new DuplicatePlan(forgedScan, new System.Collections.Generic.List<DuplicateFileEntry> { forgedTarget });
            var forgedDry = DuplicateFinder.DryRun(forgedPlan, CancellationToken.None);
            Require(forgedDry.Eligible == 0 && forgedDry.Skipped == 1 && forgedDry.ExecutionPlan == null,
                "BUG-01: DryRun must skip forged .git target.");
            var forgedExec = DuplicateFinder.Execute(forgedPlan, CancellationToken.None);
            Require(forgedExec.Deleted == 0 && forgedExec.Skipped == 1 && File.Exists(protectedTarget.Path),
                "BUG-01: Execute must refuse deleting forged .git target.");
        }
        Console.WriteLine("PASS: BUG-01 DuplicateFinder hard-blocks .git, .GIT, nested .git\\index, worktree .git files, and forged plans.");

        // BUG-02: DuplicateFinder Execute locks strictly to DryRun Eligible set (unlocked-later file stays untouched until re-DryRun).
        var b2Root = Directory.CreateDirectory(Path.Combine(root, "Bug02DryRunLock")).FullName;
        var b2Payload = new byte[2048];
        for (int i = 0; i < b2Payload.Length; i++) b2Payload[i] = (byte)(i % 251);
        var b2Keep = Path.Combine(b2Root, "a-keep.bin");
        var b2Eligible = Path.Combine(b2Root, "b-eligible.bin");
        var b2Locked = Path.Combine(b2Root, "c-locked.bin");
        File.WriteAllBytes(b2Keep, b2Payload);
        File.WriteAllBytes(b2Eligible, b2Payload);
        File.WriteAllBytes(b2Locked, b2Payload);

        var b2Scan = DuplicateFinder.Scan(b2Root, 1024, CancellationToken.None, null, env);
        var b2Entries = b2Scan.Groups.Single().Entries;
        foreach (var entry in b2Entries)
            entry.Selected = !String.Equals(entry.Path, b2Keep, StringComparison.OrdinalIgnoreCase);

        DuplicateDryRunResult b2Dry;
        using (File.Open(b2Locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var b2Prep = DuplicateFinder.Prepare(b2Scan, b2Entries.Where(e => e.Selected));
            b2Dry = DuplicateFinder.DryRun(b2Prep, CancellationToken.None);
        }
        Require(b2Dry.Selected == 2 && b2Dry.Eligible == 1 && b2Dry.Skipped == 1 &&
            b2Dry.ExecutionPlan != null && b2Dry.ExecutionPlan.Files.Count == 1 &&
            b2Dry.ExecutionPlan.Files[0].Path == b2Eligible,
            "BUG-02: DryRun must lock ExecutionPlan strictly to the single eligible file.");
        // Even after b2Locked is unlocked, running the old DryRun ExecutionPlan must NOT touch b2Locked.
        var b2Exec1 = DuplicateFinder.Execute(b2Dry.ExecutionPlan, CancellationToken.None);
        Require(b2Exec1.Deleted == 1 && b2Exec1.Skipped == 0 &&
            !File.Exists(b2Eligible) && File.Exists(b2Locked) && File.Exists(b2Keep),
            "BUG-02: Executing locked DryRun plan must never delete a file that was skipped at DryRun even if later unlocked.");

        // After re-previewing, b2Locked becomes eligible and can be removed safely.
        var b2Scan2 = DuplicateFinder.Scan(b2Root, 1024, CancellationToken.None, null, env);
        var b2Target2 = b2Scan2.Groups.Single().Entries.Single(e => e.Path == b2Locked);
        b2Target2.Selected = true;
        var b2Dry2 = DuplicateFinder.DryRun(DuplicateFinder.Prepare(b2Scan2, new[] { b2Target2 }), CancellationToken.None);
        Require(b2Dry2.Eligible == 1 && b2Dry2.ExecutionPlan != null, "BUG-02: Re-running DryRun after unlock must include the file.");
        var b2Exec2 = DuplicateFinder.Execute(b2Dry2.ExecutionPlan, CancellationToken.None);
        Require(b2Exec2.Deleted == 1 && !File.Exists(b2Locked) && File.Exists(b2Keep),
            "BUG-02: Re-previewed plan deletes the newly eligible copy while preserving the keeper.");
        Console.WriteLine("PASS: BUG-02 DuplicateFinder ExecutionPlan locks strictly to DryRun eligible set.");

        // BUG-03: BuildArtifactCleaner checks ALL enclosing Git repos up to drive root (including nested, worktree, broken parent).
        var b3Root = Directory.CreateDirectory(Path.Combine(root, "Bug03AllRepos")).FullName;
        var b3Outer = Directory.CreateDirectory(Path.Combine(b3Root, "outer")).FullName;
        var b3OuterGit = Directory.CreateDirectory(Path.Combine(b3Outer, ".git")).FullName;
        var b3Inner = Directory.CreateDirectory(Path.Combine(b3Outer, "sub")).FullName;
        var b3InnerGit = Directory.CreateDirectory(Path.Combine(b3Inner, ".git")).FullName;
        File.WriteAllText(Path.Combine(b3Inner, "package.json"), "{}");
        var b3Dist = Directory.CreateDirectory(Path.Combine(b3Inner, "dist")).FullName;
        File.WriteAllBytes(Path.Combine(b3Dist, "keep.js"), new byte[128]);
        WriteGitIndexV2(Path.Combine(b3OuterGit, "index"), "sub/dist/keep.js");
        WriteGitIndexV2(Path.Combine(b3InnerGit, "index")); // inner does NOT track it!

        var b3Scan = BuildArtifactCleaner.Scan(b3Outer, CancellationToken.None, null, env);
        var b3Item = b3Scan.Items.Single(i => i.Path == b3Dist);
        Require(!b3Item.CanDelete && b3Item.BlockReason.Contains("keep.js"),
            "BUG-03: Outer repo tracking must block deletion even when inner repo does not track it.");

        // Both outer and inner track -> still blocked.
        WriteGitIndexV2(Path.Combine(b3InnerGit, "index"), "dist/keep.js");
        var b3BothScan = BuildArtifactCleaner.Scan(b3Outer, CancellationToken.None, null, env);
        Require(!b3BothScan.Items.Single(i => i.Path == b3Dist).CanDelete,
            "BUG-03: Tracking in both outer and inner repos must remain blocked.");

        // Broken parent .git (corrupt index) with clean inner repo -> Fail-Closed blocked.
        WriteGitIndexV2(Path.Combine(b3InnerGit, "index"));
        File.WriteAllText(Path.Combine(b3OuterGit, "index"), "corrupt-index");
        var b3BrokenScan = BuildArtifactCleaner.Scan(b3Outer, CancellationToken.None, null, env);
        Require(!b3BrokenScan.Items.Single(i => i.Path == b3Dist).CanDelete,
            "BUG-03: Corrupted outer .git/index must fail-closed even when inner repo is valid.");

        // Submodule / worktree pointer file with outer repo tracking -> blocked.
        WriteGitIndexV2(Path.Combine(b3OuterGit, "index"), "wt/dist/keep.js");
        var b3Wt = Directory.CreateDirectory(Path.Combine(b3Outer, "wt")).FullName;
        var b3WtRealGit = Directory.CreateDirectory(Path.Combine(b3Root, "wt-real-git")).FullName;
        WriteGitIndexV2(Path.Combine(b3WtRealGit, "index"));
        File.WriteAllText(Path.Combine(b3Wt, ".git"), "gitdir: " + b3WtRealGit.Replace('\\', '/'));
        File.WriteAllText(Path.Combine(b3Wt, "package.json"), "{}");
        var b3WtDist = Directory.CreateDirectory(Path.Combine(b3Wt, "dist")).FullName;
        File.WriteAllBytes(Path.Combine(b3WtDist, "keep.js"), new byte[64]);
        var b3WtScan = BuildArtifactCleaner.Scan(b3Outer, CancellationToken.None, null, env);
        Require(!b3WtScan.Items.Single(i => i.Path == b3WtDist).CanDelete,
            "BUG-03: Worktree/submodule inner repo must not shadow outer repo tracking.");

        // Simulated drive-root repo (D:\.git) check via FindAllEnclosingRepoRootsCore + ParseIndexBytes.
        string simErr;
        var simRepos = GitIndexReader.FindAllEnclosingRepoRootsCore(@"D:\proj\app",
            p =>
            {
                if (String.Equals(p, @"D:\.git", StringComparison.OrdinalIgnoreCase)) return 0x10U;
                if (String.Equals(p, @"D:\proj\app\.git", StringComparison.OrdinalIgnoreCase)) return 0x10U;
                if (p.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) return 0xFFFFFFFFU;
                return 0x10U;
            },
            () => 2, out simErr);
        Require(String.IsNullOrEmpty(simErr) && simRepos.Count == 2 &&
            String.Equals(simRepos[0], @"D:\proj\app", StringComparison.OrdinalIgnoreCase) &&
            String.Equals(simRepos[1], @"D:\", StringComparison.OrdinalIgnoreCase),
            "BUG-03: FindAllEnclosingRepoRootsCore must include drive root repo D:\\.");
        var simIdxPath = Path.Combine(b3Root, "drive-root.idx");
        WriteGitIndexV2(simIdxPath, "proj/app/dist/keep.js");
        var simSnap = GitIndexReader.ParseIndexBytes(@"D:\", @"D:\.git", File.ReadAllBytes(simIdxPath));
        Require(simSnap.CheckArtifactBlock(@"D:\proj\app\dist") != null,
            "BUG-03: Drive-root GitIndexSnapshot must block tracked artifact under D:\\proj\\app\\dist.");
        Console.WriteLine("PASS: BUG-03 BuildArtifactCleaner checks all enclosing Git repos including drive root, nested, worktree, and corrupt parent.");

        // BUG-04: Adding Cargo.toml after Maven scan invalidates old plan across Prepare/DryRun/Execute and preserves release dirs.
        var b4Root = Directory.CreateDirectory(Path.Combine(root, "Bug04MarkerChange")).FullName;
        var b4Proj = Directory.CreateDirectory(Path.Combine(b4Root, "hybrid")).FullName;
        File.WriteAllText(Path.Combine(b4Proj, "pom.xml"), "<project/>");
        var b4Target = Directory.CreateDirectory(Path.Combine(b4Proj, "target")).FullName;
        var b4Debug = Directory.CreateDirectory(Path.Combine(b4Target, "debug")).FullName;
        var b4Release = Directory.CreateDirectory(Path.Combine(b4Target, "release")).FullName;
        var b4CrossRelease = Directory.CreateDirectory(Path.Combine(b4Target, @"wasm32-unknown-unknown\release")).FullName;
        var b4DebugFile = Path.Combine(b4Debug, "app.tmp");
        var b4ReleaseFile = Path.Combine(b4Release, "app.exe");
        var b4CrossFile = Path.Combine(b4CrossRelease, "app.wasm");
        File.WriteAllBytes(b4DebugFile, new byte[256]);
        File.WriteAllBytes(b4ReleaseFile, new byte[512]);
        File.WriteAllBytes(b4CrossFile, new byte[256]);

        var b4Scan = BuildArtifactCleaner.Scan(b4Root, CancellationToken.None, null, env, keepRustRelease: true);
        var b4Entry = b4Scan.Items.Single(i => i.Path == b4Target);
        Require(!b4Entry.IsRustCargoTarget, "BUG-04 fixture starts as Maven-only target.");

        // Prepare while still Maven-only, then add Cargo.toml before DryRun/Execute.
        var b4Plan = BuildArtifactCleaner.Prepare(b4Scan, new[] { b4Entry }, keepRustRelease: true);
        var b4Cargo = Path.Combine(b4Proj, "Cargo.toml");
        File.WriteAllText(b4Cargo, "[package]\nname=\"hybrid\"");

        bool b4PrepBlocked = false;
        try { BuildArtifactCleaner.Prepare(b4Scan, new[] { b4Entry }, keepRustRelease: true); }
        catch (IOException ex) { b4PrepBlocked = ex.Message.Contains("项目类型") || ex.Message.Contains("特征文件"); }
        Require(b4PrepBlocked, "BUG-04: Prepare must reject stale Maven scan after Cargo.toml is added.");

        var b4Dry = BuildArtifactCleaner.DryRun(b4Plan, CancellationToken.None);
        Require(b4Dry.Eligible == 0 && b4Dry.Skipped == 1 && b4Dry.Details.Any(d => d.Contains("项目类型") || d.Contains("特征文件")),
            "BUG-04: DryRun must invalidate plan after Cargo.toml is added.");
        var b4Exec = BuildArtifactCleaner.Execute(b4Plan, CancellationToken.None);
        Require(b4Exec.DeletedFiles == 0 && b4Exec.SkippedItems == 1 &&
            File.Exists(b4DebugFile) && File.Exists(b4ReleaseFile) && File.Exists(b4CrossFile),
            "BUG-04: Execute must skip stale plan and preserve target\\release and cross-compile release dirs.");
        Console.WriteLine("PASS: BUG-04 project-type/Cargo.toml mutation invalidates stale plans and preserves Rust release outputs.");
    }

    private static void P2CleanupChecks(string root)
    {
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };

        // BUG-17: TotalBytes / TotalFileCount must count ONLY CanDelete == true artifacts.
        var b17Root = Directory.CreateDirectory(Path.Combine(root, "bug17-totals")).FullName;
        var b17Proj = Directory.CreateDirectory(Path.Combine(b17Root, "proj")).FullName;
        Directory.CreateDirectory(Path.Combine(b17Proj, ".git"));
        File.WriteAllText(Path.Combine(b17Proj, "package.json"), "{}");
        var b17Nm = Directory.CreateDirectory(Path.Combine(b17Proj, "node_modules")).FullName;
        File.WriteAllBytes(Path.Combine(b17Nm, "lib.js"), new byte[1024]);
        var b17Dist = Directory.CreateDirectory(Path.Combine(b17Proj, "dist")).FullName;
        File.WriteAllBytes(Path.Combine(b17Dist, "tracked.js"), new byte[4096]);
        // All protected (both tracked)
        WriteGitIndexV2(Path.Combine(b17Proj, ".git", "index"), "node_modules/lib.js", "dist/tracked.js");
        var scanAllProtected = BuildArtifactCleaner.Scan(b17Root, CancellationToken.None, null, env);
        Require(scanAllProtected.Items.Count == 2 && scanAllProtected.Items.All(i => !i.CanDelete) &&
            scanAllProtected.TotalBytes == 0 && scanAllProtected.CleanableItemCount == 0 &&
            scanAllProtected.Projects.Single().TotalBytes == 0 && scanAllProtected.Projects.Single().TotalFileCount == 0,
            "BUG-17: All-protected scan must report TotalBytes == 0.");
        // Partial (node_modules cleanable, dist tracked)
        WriteGitIndexV2(Path.Combine(b17Proj, ".git", "index"), "dist/tracked.js");
        var scanPartial = BuildArtifactCleaner.Scan(b17Root, CancellationToken.None, null, env);
        Require(scanPartial.Items.Count == 2 && scanPartial.CleanableItemCount == 1 &&
            scanPartial.TotalBytes == 1024 &&
            scanPartial.Projects.Single().TotalBytes == 1024 &&
            scanPartial.Projects.Single().TotalFileCount == 1,
            "BUG-17: Partial-protected scan must count only CanDelete == true bytes/files.");
        // All cleanable
        WriteGitIndexV2(Path.Combine(b17Proj, ".git", "index"));
        var scanAllClean = BuildArtifactCleaner.Scan(b17Root, CancellationToken.None, null, env);
        Require(scanAllClean.CleanableItemCount == 2 && scanAllClean.TotalBytes == 5120 &&
            scanAllClean.Projects.Single().TotalBytes == 5120 &&
            scanAllClean.Projects.Single().TotalFileCount == 2,
            "BUG-17: All-cleanable scan must sum every cleanable artifact.");
        Console.WriteLine("PASS: BUG-17 cleanable TotalBytes/TotalFileCount excludes protected artifacts.");

        // BUG-18: Audit NotProcessedCount / NotProcessedDirectoryCount must report exact file & dir counts.
        // Case A: Single artifact directory cancelled mid-file (3 active files + 1 root dir + 1 subdir)
        var b18SingleRoot = Directory.CreateDirectory(Path.Combine(root, "bug18-single")).FullName;
        var b18SingleProj = Directory.CreateDirectory(Path.Combine(b18SingleRoot, "app")).FullName;
        File.WriteAllText(Path.Combine(b18SingleProj, "package.json"), "{}");
        var b18SingleNm = Directory.CreateDirectory(Path.Combine(b18SingleProj, "node_modules")).FullName;
        var b18SingleSub = Directory.CreateDirectory(Path.Combine(b18SingleNm, "pkg")).FullName;
        File.WriteAllBytes(Path.Combine(b18SingleNm, "a.js"), new byte[100]);
        File.WriteAllBytes(Path.Combine(b18SingleNm, "b.js"), new byte[100]);
        File.WriteAllBytes(Path.Combine(b18SingleSub, "c.js"), new byte[100]);

        var singleScan = BuildArtifactCleaner.Scan(b18SingleRoot, CancellationToken.None, null, env);
        var singleCts = new CancellationTokenSource();
        int singleProtCalls = 0;
        singleScan.Protection = () =>
        {
            singleProtCalls++;
            // Wait until the first deletion is observable, then cancel before the second one.
            if (Directory.GetFiles(b18SingleNm, "*.js", SearchOption.AllDirectories).Length == 2)
                singleCts.Cancel();
            return new DirectoryProtection();
        };
        var singlePlan = BuildArtifactCleaner.Prepare(singleScan, singleScan.Items, false);
        singleProtCalls = 0;
        var singleAudit = new CleanupAuditLog(Path.Combine(b18SingleRoot, "audit-single.json"));
        var singleOut = BuildArtifactCleaner.Execute(singlePlan, singleCts.Token, null, singleAudit);
        string auditWarn;
        var singleEntry = singleAudit.TryRead(out auditWarn).Single();
        Require(singleProtCalls >= 5 && singleOut.Cancelled && singleOut.DeletedFiles == 1 &&
            singleOut.NotProcessedFiles == 2 && singleOut.NotProcessedDirectories == 2 &&
            singleEntry.NotProcessedCount == 2 && singleEntry.NotProcessedDirectoryCount == 2,
            "BUG-18A: Single-dir mid-cancel must audit 2 unprocessed files and 2 unprocessed dirs (got files=" +
            singleOut.NotProcessedFiles + ", dirs=" + singleOut.NotProcessedDirectories + ", deleted=" + singleOut.DeletedFiles + ").");

        using (var stop = new CancellationTokenSource())
        {
            int calls = 0;
            singleScan = BuildArtifactCleaner.Scan(b18SingleRoot, CancellationToken.None, null, env);
            var first = BuildArtifactCleaner.Prepare(singleScan, singleScan.Items, false);
            singleScan.Protection = () =>
            {
                if (++calls == 4) stop.Cancel();
                return new DirectoryProtection();
            };
            var none = BuildArtifactCleaner.Execute(first, stop.Token);
            Require(calls == 4 && none.Cancelled && none.DeletedFiles == 0 && none.NotProcessedFiles == 2 &&
                Directory.GetFiles(b18SingleNm, "*.js", SearchOption.AllDirectories).Length == 2,
                "Cancellation during first final artifact check must prevent the first deletion.");
        }
        using (var stop = new CancellationTokenSource())
        {
            int calls = 0;
            string temp = Directory.CreateDirectory(Path.Combine(root, "cancel-last-check")).FullName;
            string pending = OldFile(temp, "pending.tmp");
            var engine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(root),
                new[] { new CleanupSource("temp", "Mock", temp) }, false, protection: () =>
                {
                    if (++calls == 3) stop.Cancel();
                    return new DirectoryProtection();
                });
            var pendingPlan = engine.Prepare(new[] { "temp" }, CancellationToken.None);
            calls = 0;
            var none = engine.Execute(pendingPlan, stop.Token, null, pendingPlan.Files);
            Require(calls == 3 && none.Cancelled && none.Deleted == 0 && none.NotProcessed == 1 &&
                File.Exists(pending), "Cancellation in the last protection callback deleted a file.");
        }
        Console.WriteLine("PASS: HARDEN cancellation inside final protection checks stops the pending deletion.");

        // Case B: Multi-dir cancelled before second item
        var b18MultiRoot = Directory.CreateDirectory(Path.Combine(root, "bug18-multi")).FullName;
        var b18P1 = Directory.CreateDirectory(Path.Combine(b18MultiRoot, "p1")).FullName;
        var b18P2 = Directory.CreateDirectory(Path.Combine(b18MultiRoot, "p2")).FullName;
        File.WriteAllText(Path.Combine(b18P1, "package.json"), "{}");
        File.WriteAllText(Path.Combine(b18P2, "package.json"), "{}");
        var b18Nm1 = Directory.CreateDirectory(Path.Combine(b18P1, "node_modules")).FullName;
        File.WriteAllBytes(Path.Combine(b18Nm1, "one.js"), new byte[500]);
        var b18Nm2 = Directory.CreateDirectory(Path.Combine(b18P2, "node_modules")).FullName;
        var b18Nm2Sub = Directory.CreateDirectory(Path.Combine(b18Nm2, "sub")).FullName;
        File.WriteAllBytes(Path.Combine(b18Nm2, "two.js"), new byte[120]);
        File.WriteAllBytes(Path.Combine(b18Nm2Sub, "three.js"), new byte[120]);
        var multiScan = BuildArtifactCleaner.Scan(b18MultiRoot, CancellationToken.None, null, env);
        var multiCts = new CancellationTokenSource();
        int multiProg = 0;
        multiScan.Protection = () => new DirectoryProtection();
        var multiPlan = BuildArtifactCleaner.Prepare(multiScan, multiScan.Items, false);
        var multiAudit = new CleanupAuditLog(Path.Combine(b18MultiRoot, "audit-multi.json"));
        var multiOut = BuildArtifactCleaner.Execute(multiPlan, multiCts.Token, msg =>
        {
            if (++multiProg == 2) multiCts.Cancel();
        }, multiAudit);
        var multiEntry = multiAudit.TryRead(out auditWarn).Single();
        Require(multiOut.Cancelled && multiOut.DeletedItems == 1 &&
            multiOut.NotProcessed == 1 &&
            multiOut.NotProcessedFiles == 2 && multiOut.NotProcessedDirectories == 2 &&
            multiEntry.NotProcessedCount == 2 && multiEntry.NotProcessedDirectoryCount == 2,
            "BUG-18B: Multi-dir cancel before 2nd item must audit 2 remaining files and 2 dirs (got files=" +
            multiOut.NotProcessedFiles + ", dirs=" + multiOut.NotProcessedDirectories + ").");

        // Case C: Mid-run failure via protection error records exact remaining files & dirs.
        var b18FailRoot = Directory.CreateDirectory(Path.Combine(root, "bug18-fail")).FullName;
        var b18FP = Directory.CreateDirectory(Path.Combine(b18FailRoot, "fp")).FullName;
        File.WriteAllText(Path.Combine(b18FP, "package.json"), "{}");
        var b18FNm = Directory.CreateDirectory(Path.Combine(b18FP, "node_modules")).FullName;
        File.WriteAllBytes(Path.Combine(b18FNm, "f1.js"), new byte[80]);
        File.WriteAllBytes(Path.Combine(b18FNm, "f2.js"), new byte[80]);
        var failScan = BuildArtifactCleaner.Scan(b18FailRoot, CancellationToken.None, null, env);
        int failCalls = 0;
        failScan.Protection = () => new DirectoryProtection();
        var failPlan = BuildArtifactCleaner.Prepare(failScan, failScan.Items, false);
        failScan.Protection = () => (++failCalls >= 5
            ? DirectoryProtection.Unverifiable("模拟构建产物清理中途保护失败")
            : new DirectoryProtection());
        var failAudit = new CleanupAuditLog(Path.Combine(b18FailRoot, "audit-fail.json"));
        var failOut = BuildArtifactCleaner.Execute(failPlan, CancellationToken.None, null, failAudit);
        var failEntry = failAudit.TryRead(out auditWarn).Single();
        Require(!String.IsNullOrEmpty(failOut.Failure) && failOut.DeletedFiles == 1 &&
            failOut.NotProcessedFiles == 1 && failOut.NotProcessedDirectories == 1 &&
            failEntry.NotProcessedCount == 1 && failEntry.NotProcessedDirectoryCount == 1,
            "BUG-18C: Mid-run failure must audit 1 unprocessed file and 1 unprocessed dir (got files=" +
            failOut.NotProcessedFiles + ", dirs=" + failOut.NotProcessedDirectories + ").");
        Console.WriteLine("PASS: BUG-18 build artifact audit records exact unprocessed files and directories on cancel/failure.");
    }

    private static void Round3CleanupChecks(string root)
    {
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };

        // NEW-01 / BUG-02: Selected-but-skipped duplicate entry B must NEVER substitute for designated keeper A.
        var n1Dir = Directory.CreateDirectory(Path.Combine(root, "new01-abcd")).FullName;
        var payload = new byte[1024 * 1024];
        for (int i = 0; i < payload.Length; i += 4096) payload[i] = (byte)(i / 4096);
        var pathA = Path.Combine(n1Dir, "A.bin");
        var pathB = Path.Combine(n1Dir, "B.bin");
        var pathC = Path.Combine(n1Dir, "C.bin");
        var pathD = Path.Combine(n1Dir, "D.bin");
        foreach (var p in new[] { pathA, pathB, pathC, pathD }) File.WriteAllBytes(p, payload);

        var scan = DuplicateFinder.Scan(n1Dir, 512, CancellationToken.None, null, env);
        var grp = scan.Groups.Single();
        var entA = grp.Entries.Single(e => String.Equals(e.Path, pathA, StringComparison.OrdinalIgnoreCase));
        var entB = grp.Entries.Single(e => String.Equals(e.Path, pathB, StringComparison.OrdinalIgnoreCase));
        var entC = grp.Entries.Single(e => String.Equals(e.Path, pathC, StringComparison.OrdinalIgnoreCase));
        var entD = grp.Entries.Single(e => String.Equals(e.Path, pathD, StringComparison.OrdinalIgnoreCase));
        entA.Selected = false;
        entB.Selected = entC.Selected = entD.Selected = true;

        DuplicateDryRunResult dry;
        using (new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var prep = DuplicateFinder.Prepare(scan, new[] { entB, entC, entD });
            dry = DuplicateFinder.DryRun(prep, CancellationToken.None);
            Require(dry.Eligible == 2 && dry.Skipped == 1 && dry.ExecutionPlan != null &&
                !dry.ExecutionPlan.Files.Contains(entB),
                "NEW-01: DryRun must lock C & D and skip locked B.");
        }

        // Release B and lock A exclusively -> B must NOT be promoted to keeper!
        using (new FileStream(pathA, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var execBlocked = DuplicateFinder.Execute(dry.ExecutionPlan, CancellationToken.None);
            Require(execBlocked.Deleted == 0 && execBlocked.Skipped == 2 &&
                File.Exists(pathA) && File.Exists(pathB) && File.Exists(pathC) && File.Exists(pathD),
                "NEW-01: When designated keeper A is locked, skipped-but-selected B must NOT substitute as keeper.");
        }

        // Release A -> fresh plan deletes only C & D, keeps A & B intact.
        var prep2 = DuplicateFinder.Prepare(scan, new[] { entB, entC, entD });
        using (new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var dry2 = DuplicateFinder.DryRun(prep2, CancellationToken.None);
            var execOk = DuplicateFinder.Execute(dry2.ExecutionPlan, CancellationToken.None);
            Require(execOk.Deleted == 2 && File.Exists(pathA) && File.Exists(pathB) &&
                !File.Exists(pathC) && !File.Exists(pathD),
                "NEW-01: When A is available again, only pre-verified C & D are deleted.");
        }
        Console.WriteLine("PASS: NEW-01/BUG-02 skipped selected duplicate B never substitutes for designated keeper A.");

        // BUG-04 remaining branch: pom.xml + System Cargo.toml, Offline Cargo.toml, and marker enumeration failure.
        var b4SysRoot = Directory.CreateDirectory(Path.Combine(root, "bug04-sys")).FullName;
        var b4SysProj = Directory.CreateDirectory(Path.Combine(b4SysRoot, "proj")).FullName;
        File.WriteAllText(Path.Combine(b4SysProj, "pom.xml"), "<project/>");
        var b4SysCargo = Path.Combine(b4SysProj, "Cargo.toml");
        File.WriteAllText(b4SysCargo, "[package]\nname=\"sys\"");
        File.SetAttributes(b4SysCargo, FileAttributes.System);
        var b4SysTarget = Directory.CreateDirectory(Path.Combine(b4SysProj, "target")).FullName;
        var b4SysDebug = Path.Combine(Directory.CreateDirectory(Path.Combine(b4SysTarget, "debug")).FullName, "d.bin");
        var b4SysRel = Path.Combine(Directory.CreateDirectory(Path.Combine(b4SysTarget, "release")).FullName, "r.bin");
        var b4SysCross = Path.Combine(Directory.CreateDirectory(Path.Combine(b4SysTarget, "x86_64-pc-windows-msvc", "release")).FullName, "cr.bin");
        File.WriteAllBytes(b4SysDebug, new byte[64]);
        File.WriteAllBytes(b4SysRel, new byte[64]);
        File.WriteAllBytes(b4SysCross, new byte[64]);
        var sysScan = BuildArtifactCleaner.Scan(b4SysRoot, CancellationToken.None, null, env, keepRustRelease: true);
        var sysEntry = sysScan.Items.Single(i => i.Path == b4SysTarget);
        Require(sysEntry.IsRustCargoTarget, "BUG-04: pom.xml + System Cargo.toml must be treated as potential Rust target.");
        var sysPlan = BuildArtifactCleaner.Prepare(sysScan, new[] { sysEntry }, true);
        var sysOut = BuildArtifactCleaner.Execute(sysPlan, CancellationToken.None);
        Require(!File.Exists(b4SysDebug) && File.Exists(b4SysRel) && File.Exists(b4SysCross),
            "BUG-04: System-attributed Cargo.toml must preserve both release and cross-compile release dirs.");
        File.SetAttributes(b4SysCargo, FileAttributes.Normal);

        // Offline Cargo.toml check (skip gracefully only if filesystem refuses Offline attribute).
        var b4OffRoot = Directory.CreateDirectory(Path.Combine(root, "bug04-offline")).FullName;
        var b4OffProj = Directory.CreateDirectory(Path.Combine(b4OffRoot, "proj")).FullName;
        File.WriteAllText(Path.Combine(b4OffProj, "pom.xml"), "<project/>");
        var b4OffCargo = Path.Combine(b4OffProj, "Cargo.toml");
        File.WriteAllText(b4OffCargo, "[package]\nname=\"off\"");
        bool offlineApplied = false;
        try
        {
            File.SetAttributes(b4OffCargo, FileAttributes.Offline);
            offlineApplied = (File.GetAttributes(b4OffCargo) & FileAttributes.Offline) != 0;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (offlineApplied)
        {
            var b4OffTarget = Directory.CreateDirectory(Path.Combine(b4OffProj, "target")).FullName;
            var b4OffRel = Path.Combine(Directory.CreateDirectory(Path.Combine(b4OffTarget, "release")).FullName, "r.bin");
            File.WriteAllBytes(b4OffRel, new byte[64]);
            var offScan = BuildArtifactCleaner.Scan(b4OffRoot, CancellationToken.None, null, env, keepRustRelease: true);
            var offEntry = offScan.Items.Single(i => i.Path == b4OffTarget);
            Require(offEntry.IsRustCargoTarget, "BUG-04: Offline Cargo.toml must preserve Rust release protection.");
            var offPlan = BuildArtifactCleaner.Prepare(offScan, new[] { offEntry }, true);
            BuildArtifactCleaner.Execute(offPlan, CancellationToken.None);
            Require(File.Exists(b4OffRel), "BUG-04: Offline Cargo.toml release output must survive cleanup.");
            File.SetAttributes(b4OffCargo, FileAttributes.Normal);
        }

        // Enumeration failure in ReadParentMarkers must Fail-Closed and preserve release dirs.
        var b4EnumRoot = Directory.CreateDirectory(Path.Combine(root, "bug04-enumfail")).FullName;
        var b4EnumProj = Directory.CreateDirectory(Path.Combine(b4EnumRoot, "proj")).FullName;
        File.WriteAllText(Path.Combine(b4EnumProj, "pom.xml"), "<project/>");
        var b4EnumTarget = Directory.CreateDirectory(Path.Combine(b4EnumProj, "target")).FullName;
        var b4EnumRel = Path.Combine(Directory.CreateDirectory(Path.Combine(b4EnumTarget, "release")).FullName, "r.bin");
        File.WriteAllBytes(b4EnumRel, new byte[64]);
        var enumScan = BuildArtifactCleaner.Scan(b4EnumRoot, CancellationToken.None, null, env, keepRustRelease: true);
        var enumEntry = enumScan.Items.Single(i => i.Path == b4EnumTarget);
        var enumPlan = BuildArtifactCleaner.Prepare(enumScan, new[] { enumEntry }, true);
        // Unrelated plain file added must NOT block cleanup.
        File.WriteAllText(Path.Combine(b4EnumProj, "unrelated.txt"), "hello");
        var enumDryOk = BuildArtifactCleaner.DryRun(enumPlan, CancellationToken.None);
        Require(enumDryOk.Eligible == 1, "BUG-04: Adding unrelated plain file must not block Maven target cleanup.");
        try
        {
            BuildArtifactCleaner.TestParentMarkerReader = dir => null;
            var enumDryFail = BuildArtifactCleaner.DryRun(enumPlan, CancellationToken.None);
            var enumExecFail = BuildArtifactCleaner.Execute(enumPlan, CancellationToken.None);
            Require(enumDryFail.Eligible == 0 && enumExecFail.DeletedFiles == 0 && File.Exists(b4EnumRel),
                "BUG-04: Marker enumeration failure must Fail-Closed and preserve target/release.");
        }
        finally
        {
            BuildArtifactCleaner.TestParentMarkerReader = null;
        }
        Console.WriteLine("PASS: BUG-04 unverified Cargo.toml (System/Offline) and marker enumeration failure preserve release outputs.");
    }

    internal static void WriteGitIndexV2(string indexPath, params string[] trackedRelPaths)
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

    private static void WriteChromiumBlockCache(string directory, params uint[] externalFileNumbers)
    {
        int count = externalFileNumbers == null ? 0 : externalFileNumbers.Length;
        int maxEntries = Math.Max(16, count);
        uint lastFile = 0;
        for (int i = 0; i < count; i++)
            if (externalFileNumbers[i] > lastFile) lastFile = externalFileNumbers[i];

        var data1 = new byte[8192 + maxEntries * 256];
        Buffer.BlockCopy(BitConverter.GetBytes(0xC104CAC3U), 0, data1, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(0x00020000U), 0, data1, 4, 4);
        Buffer.BlockCopy(BitConverter.GetBytes((short)1), 0, data1, 8, 2);
        Buffer.BlockCopy(BitConverter.GetBytes(256), 0, data1, 12, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(count), 0, data1, 16, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(maxEntries), 0, data1, 20, 4);
        for (int i = 0; i < count; i++)
        {
            int off = 8192 + i * 256;
            if (i + 1 < count)
                Buffer.BlockCopy(BitConverter.GetBytes(0xA0010000U | (uint)(i + 1)), 0, data1, off + 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(0x80000000U | (externalFileNumbers[i] & 0x00FFFFFFU)), 0, data1, off + 0x38, 4);
        }
        File.WriteAllBytes(Path.Combine(directory, "data_1"), data1);

        var idx = new byte[368 + 16 * 4];
        Buffer.BlockCopy(BitConverter.GetBytes(0xC103CAC3U), 0, idx, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(0x00030000U), 0, idx, 4, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(count), 0, idx, 8, 4);
        Buffer.BlockCopy(BitConverter.GetBytes((int)lastFile), 0, idx, 16, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(16), 0, idx, 28, 4);
        if (count > 0)
            Buffer.BlockCopy(BitConverter.GetBytes(0xA0010000U), 0, idx, 368, 4);
        File.WriteAllBytes(Path.Combine(directory, "index"), idx);
    }

    private static string WriteExternalCacheEntry(string directory, string name, int length = 4096)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, new byte[length]);
        return path;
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
        int entrySize = number == 0 ? 36 : (number == 1 ? 256 : (number == 2 ? 1024 : 4096));
        Buffer.BlockCopy(BitConverter.GetBytes(entrySize), 0, bytes, 12, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(16), 0, bytes, 20, 4);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string existing, IntPtr security);
}
