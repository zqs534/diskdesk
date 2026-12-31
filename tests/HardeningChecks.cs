using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using DiskDesk;

internal static partial class ReadOnlyChecks
{
    private static void BoundedTop(string root)
    {
        var model = new DirectoryNode();
        var random = new Random(677);
        for (int i = 0; i < 100001; i++)
        {
            var node = new DirectoryNode { TotalBytes = random.Next(1000), Path = "item-" + i };
            model.AddChild(node);
            if (i % 1000 == 0) node.AddChild(new DirectoryNode { Path = node.Path + "/leaf", TotalBytes = 1100 });
        }
        var expected = model.Children.OrderByDescending(n => n.TotalBytes).ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase).Take(30);
        Require(DirectoryQuery.Top(model, 1, 1, 30).Select(x => x.Node).SequenceEqual(expected) &&
            SnapshotStore.SummarizeTree(model, 1, 2, 30).All(x => x.Depth == 2 && x.Bytes == 1100) &&
            DirectoryQuery.Top(model, 1101, 4, 8).Count() == 0, "Bounded top directories differ from full ranking.");
        Console.WriteLine("PASS: HARDEN bounded Top N, exact tie order, depth and threshold on 100001 siblings.");
    }

    private static void HealthDeviceOrder(string root)
    {
        var ids = new[] { "10", "2", "1X", "02", "4294967295", null, "-1", "1x" };
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            foreach (var locale in new[] { "en-US", "tr-TR", "ar-SA" })
            {
                Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo(locale);
                var sorted = (string[])ids.Clone();
                Array.Sort(sorted, WmiDiskHealthProvider.CompareDeviceIds);
                Require(sorted[0] == "02" && sorted[1] == "2" && sorted[2] == "10" && sorted[3] == "4294967295",
                    "Numeric disk order depends on culture or input.");
                for (int i = 0; i < sorted.Length; i++)
                    for (int j = i; j < sorted.Length; j++)
                        Require(WmiDiskHealthProvider.CompareDeviceIds(sorted[i], sorted[j]) <= 0, "Non-transitive disk order.");
            }
        }
        finally { Thread.CurrentThread.CurrentCulture = previous; }
        Console.WriteLine("PASS: HARDEN numeric and opaque disk IDs have a transitive order in three cultures.");
    }

    private sealed class CancelAtReturn : IDiskHealthProvider
    {
        internal CancellationTokenSource Source;
        public DiskHealthReport Read(CancellationToken token)
        {
            Source.Cancel();
            return new DiskHealthReport();
        }
    }

    private static void MissingHealthRecord(string root)
    {
        var original = new DiskHealthReport { Notice = "partial" };
        original.Disks.Add(null);
        original.Disks.Add(new DiskHealthInfo { PredictFailure = true });
        var filtered = DiskHealthMonitor.Inspect(CancellationToken.None, new FakeDiskHealthProvider(original));
        Require(filtered.Disks.Single().Level == DiskHealthLevel.Critical && filtered.Notice.Contains("partial") &&
            filtered.Notice.Contains("跳过"), "A null disk hid valid alerts or degraded notice.");
        var data = new DiagnosticReportData { DiskHealth = filtered };
        Require(DiagnosticReportExporter.ToMarkdown(data).Contains("partial") &&
            DiagnosticReportExporter.ToHtml(data).Contains("partial"), "Health notice lost during export.");
        var page = new byte[560];
        page[0] = page[4] = 48;
        page[8] = 3;
        page[12] = page[16] = page[29] = 2;
        page[24] = 40;
        page[48] = 1;
        Require(!NvmeHealth.Parse(page, page.Length, null), "Missing telemetry destination.");
        Console.WriteLine("PASS: HARDEN missing health record retains notices and valid failure alerts.");
    }

    private static void ExtentBoundaries(string root)
    {
        const long unit = 1048576L;
        var first = new LayoutPartition { Letter = "R:", Offset = unit, Bytes = 100 * unit };
        var second = new LayoutPartition { Letter = "S:", Offset = 110 * unit, Bytes = 100 * unit };
        var disk = new LayoutDisk { Style = 2, Identity = "id", DevicePath = "device", Bytes = 600 * unit,
            LargestFree = 300 * unit, Partitions = { second, first } };
        Require(DiskLayout.ValidExtents(disk) && PartitionGap.Options(new[] { disk }).Count == 1 &&
            DiskLayout.Assess(disk, first, "NTFS", 120 * unit).State != ExtensionState.Supported, "Contradictory Windows maximum.");
        foreach (long offset in new[] { Int64.MaxValue - 1, 90 * unit, -1L, 590 * unit })
        {
            second.Offset = offset;
            LayoutDisk selected;
            LayoutPartition part;
            Require(!DiskLayout.ValidExtents(disk) && !DiskLayout.Segments(disk).Any() &&
                !PartitionGap.Options(new[] { disk }).Any() &&
                !DiskLayout.FindPartition(new[] { disk }, "R:", out selected, out part) && selected == null && part == null &&
                DiskLayout.Assess(disk, first, "NTFS", 110 * unit).State == ExtensionState.Unknown,
                "Invalid or overlapping range exposed free space or an editable partition.");
        }
        Console.WriteLine("PASS: HARDEN overlapping, overflowing and invalid partition ranges fail closed.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateLongDirectory(string path, IntPtr security);
    [DllImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool RemoveLongDirectory(string path);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateLongFixture(string path, uint access,
        uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    private static void LongScan(string root)
    {
        var parent = Directory.CreateDirectory(Path.Combine(root, "longscan")).FullName;
        string first = parent + "\\" + new String('a', 144);
        string second = first + "\\" + new String('b', 146);
        const string prefix = @"\\?\";
        Require(CreateLongDirectory(prefix + first, IntPtr.Zero), "First fixture directory.");
        try
        {
            Require(CreateLongDirectory(prefix + second, IntPtr.Zero), "Extended fixture directory.");
            try
            {
                string file = second + @"\sample.zip";
                using (var handle = CreateLongFixture(prefix + file, 0x40000000U, 7, IntPtr.Zero, 1, 0x04000000U, IntPtr.Zero))
                {
                    Require(!handle.IsInvalid && second.Length > 260, "Extended fixture file.");
                    var scanner = new DiskScanner();
                    var full = scanner.Scan(second, null, CancellationToken.None, null);
                    var quick = scanner.Scan(parent, new[] { second }, CancellationToken.None, null);
                    Require(full.FileCount == 1 && full.Tree.Name == new String('b', 146) &&
                        full.LargeFiles.Single().Path == file && quick.Tree.Children.Single().Path == second &&
                        scanner.ChildFolders(parent, first, CancellationToken.None).Single() == second, "Extended scan path lost.");
                }
            }
            finally { Require(RemoveLongDirectory(prefix + second), "Extended child cleanup."); }
        }
        finally { Require(RemoveLongDirectory(prefix + first), "Extended parent cleanup."); }
        foreach (string bad in new[] { @"\\server\drive", @"\\?\C:\data", @"C:\a\..\x", @"C:\a:stream", @"C:\a.\b", "C:relative", null })
            Require(DiskScanner.LocalScanPath(bad) == null, "Ambiguous path was accepted.");
        Console.WriteLine("PASS: HARDEN >260 native full and quick roots, direct child selection, invalid path rejection.");
    }

    private static void LogicalSizeBounds(string root)
    {
        Require(DiskScanner.AddBytes(Int64.MaxValue - 1, 1) == Int64.MaxValue, "Valid maximum was rejected.");
        foreach (var value in new[] { 1L, -1L, Int64.MinValue })
        {
            try { DiskScanner.AddBytes(Int64.MaxValue, value); throw new Exception("Invalid file length accepted."); }
            catch (IOException) { }
        }
        var node = new DirectoryNode();
        node.AddType("one.iso", Int64.MaxValue);
        node.AddType("two.mp4", 1);
        try { node.AddType("three.iso", 1); throw new Exception("Category size wrapped."); }
        catch (IOException) { }
        Console.WriteLine("PASS: HARDEN exact Int64 scan limit, negative lengths and mixed category overflow.");
    }

    private static void DiagnosticSubtotal(string root)
    {
        var diag = new SpaceDiagnosticsReport();
        diag.Items.Add(new SpaceHogItem { Path = @"C:\cache\", Bytes = Int64.MaxValue, IsDirectory = true });
        diag.Items.Add(new SpaceHogItem { Path = @"c:\CACHE", Bytes = Int64.MaxValue, IsDirectory = true });
        diag.Items.Add(new SpaceHogItem { Path = @"C:\cache\sub", Bytes = 11 });
        diag.Items.Add(new SpaceHogItem { Path = @"C:\cache-other", Bytes = Int64.MaxValue });
        decimal expected = Int64.MaxValue * 2m;
        var report = new DiagnosticReportData { SpaceDiagnostics = diag };
        Require(diag.TotalBytes == expected && DiagnosticReportExporter.ToHtml(report).Contains(Units.TotalSize(expected)) &&
            DiagnosticReportExporter.ToMarkdown(report).Contains(Units.TotalSize(expected)), "Logical total overflow or duplicate prefix.");
        Console.WriteLine("PASS: HARDEN diagnostic totals de-duplicate parent paths without overflow.");
    }

    private static void StaleArtifactDates(string root)
    {
        var entry = new BuildArtifactEntry();
        var now = new DateTime(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc);
        Require(!BuildArtifactCleaner.MatchesStaleDays(entry, 30, now) && entry.LastActiveText == "未知" &&
            BuildArtifactCleaner.MatchesStaleDays(entry, 0, now), "Unknown activity entered a stale-only filter.");
        entry.ProjectLastActiveUtc = now.AddDays(-30);
        Require(BuildArtifactCleaner.MatchesStaleDays(entry, 30, now) &&
            !BuildArtifactCleaner.MatchesStaleDays(entry, Int32.MaxValue, now) &&
            !BuildArtifactCleaner.MatchesStaleDays(entry, 30, now.AddTicks(-1)) &&
            !BuildArtifactCleaner.MatchesStaleDays(entry, 1, DateTime.MinValue), "Stale threshold overflow or rounding.");
        Console.WriteLine("PASS: HARDEN unknown and future activity, exact 30 days, maximum stale threshold.");
    }

    private static void InterruptedArtifactReview(string root)
    {
        var scan = new BuildArtifactScanResult { Root = root };
        var entry = new BuildArtifactEntry { Path = root };
        var locked = new LockedArtifactItem { Entry = entry };
        locked.Files.Add(new LockedArtifactFile { Path = Path.Combine(root, "model") });
        var plan = new BuildArtifactPlan(scan, new System.Collections.Generic.List<LockedArtifactItem> { locked }, false);
        using (var op = new CancellationTokenSource())
        {
            scan.Protection = () => { op.Cancel(); return new DirectoryProtection(); };
            try { BuildArtifactCleaner.DryRun(plan, op.Token); throw new Exception("Review did not cancel."); }
            catch (OperationCanceledException) { }
        }
        Require(!plan.HasAnyActionableItem && plan.ActiveLockedFileCount == 0, "Incomplete review left actionable files.");
        try { plan.Consume(); throw new Exception("Canceled review was consumable."); }
        catch (InvalidOperationException) { }
        plan.BeginReview();
        try
        {
            try { plan.Consume(); throw new Exception("Executing concurrently with preview."); }
            catch (InvalidOperationException) { }
            try { plan.BeginReview(); throw new Exception("Second concurrent preview."); }
            catch (InvalidOperationException) { }
        }
        finally { plan.EndReview(false); }
        Console.WriteLine("PASS: HARDEN interrupted build review and competing operations invalidate execution.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
    private static extern bool LinkAuditFixture(string name, string existing, IntPtr security);

    private static void GuardAuditData(string root)
    {
        string outside = Directory.CreateDirectory(Path.Combine(root, "audit-guard-out")).FullName;
        string link = Path.Combine(root, "audit-guard-link");
        var entry = new CleanupAuditEntry { Module = "fixture" };
        string warning;
        MigrationJunction.Create(link, outside);
        try
        {
            var bad = new CleanupAuditLog(Path.Combine(link, "missing", "audit.json"));
            Require(bad.TryAppend(entry) != null && bad.TryClear() != null &&
                bad.TryRead(out warning).Count == 0 && warning != null &&
                !Directory.EnumerateFileSystemEntries(outside).Any(), "Audit followed an ancestor junction.");
        }
        finally { Directory.Delete(link); }
        string target = Path.Combine(outside, "audit.json");
        var log = new CleanupAuditLog(target);
        string seed = Path.Combine(outside, "keep.txt");
        File.WriteAllText(seed, "keep");
        Require(LinkAuditFixture(target + ".lock", seed, IntPtr.Zero), "Audit lock hardlink setup.");
        Require(log.TryAppend(entry) != null && !File.Exists(target) && File.ReadAllText(seed) == "keep",
            "Audit used a shared lock object.");
        File.Delete(target + ".lock");
        Require(log.TryAppend(entry) == null, "Safe audit write failed.");
        string original = File.ReadAllText(target);
        File.SetAttributes(target, FileAttributes.Offline);
        try
        {
            Require(log.TryClear() != null && log.TryAppend(entry) != null &&
                log.TryRead(out warning).Count == 0 && warning != null, "Offline audit was used.");
        }
        finally { File.SetAttributes(target, FileAttributes.Normal); }
        Require(File.ReadAllText(target) == original && log.TryRead(out warning).Count == 1 &&
            warning == null, "Blocked audit operations changed data or left locked handles.");
        Console.WriteLine("PASS: HARDEN audit ancestor junction, hardlinked lock, offline target and handle release.");
    }

    private static void GuardAuditFormat(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "audit-format")).FullName;
        string path = Path.Combine(folder, "future.json");
        string future = "{\"SchemaVersion\":2,\"Entries\":[],\"Additional\":\"retained\"}";
        File.WriteAllText(path, future);
        var log = new CleanupAuditLog(path);
        string warning;
        Require(log.TryRead(out warning).Count == 0 && warning != null &&
            log.TryAppend(new CleanupAuditEntry()) != null && log.TryClear() != null &&
            File.ReadAllText(path) == future, "Unknown audit format was silently rewritten.");
        using (var file = new FileStream(path, FileMode.Create, FileAccess.Write))
            file.SetLength(CleanupAuditLog.MaxDocumentBytes + 1L);
        Require(log.TryRead(out warning).Count == 0 && warning != null &&
            log.TryAppend(new CleanupAuditEntry()) != null && log.TryClear() != null &&
            new FileInfo(path).Length == CleanupAuditLog.MaxDocumentBytes + 1L &&
            Directory.GetFiles(folder, "*.bak").Length == 0 && Directory.GetFiles(folder, "*.tmp").Length == 0,
            "Oversize audit was parsed, archived or overwritten.");
        Console.WriteLine("PASS: HARDEN unsupported and excessive audit documents preserved without replacement.");
    }

    private static void AuditAtomicFailure(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "audit-atomic")).FullName;
        string draft = Path.Combine(folder, "collision.tmp");
        File.WriteAllText(draft, "created");
        var owned = CopyObject.ReadPath(draft, false);
        File.Move(draft, draft + ".moved");
        File.WriteAllText(draft, "new");
        CopyObject.DiscardOwnedDraft(draft, owned);
        Require(File.ReadAllText(draft) == "new", "Replaced temp file must survive draft rollback.");
        File.Delete(draft);
        string path = Path.Combine(folder, "state.json");
        var log = new CleanupAuditLog(path);
        Require(log.TryAppend(new CleanupAuditEntry { Module = "first" }) == null, "Seed audit failed.");
        string original = File.ReadAllText(path);
        using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Require(log.TryAppend(new CleanupAuditEntry()) != null && File.ReadAllText(path) == original &&
                Directory.GetFiles(folder, "*.tmp").Length == 0, "Failed publish leaked its draft or damaged audit.");
        }
        bool changed = false;
        try
        {
            CopyObject.TestAttributeOverride = delegate(string p)
            {
                if (!changed && p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    changed = true;
                    File.WriteAllText(path, original + " ");
                }
                return null;
            };
            Require(log.TryClear() != null && changed && File.ReadAllText(path) == original + " " &&
                Directory.GetFiles(folder, "*.tmp").Length == 0, "Stale clear overwrote a concurrent revision.");
        }
        finally { CopyObject.TestAttributeOverride = null; }
        Console.WriteLine("PASS: HARDEN audit collision retention, rollback and concurrent revision checks.");
    }

    private static void ProtectionBoundaries(string root)
    {
        string deep = root + "\\" + new string('a', 140) + "\\" + new string('b', 140);
        var guarded = new DirectoryProtection(new[] { deep + "\\" });
        Require(!guarded.IsUnverifiable && guarded.Contains(deep) &&
            guarded.Contains(deep.ToUpperInvariant() + @"\part\file.tmp") &&
            guarded.Contains(deep.Replace('\\', '/') + "/item") &&
            !guarded.Contains(deep + @"-other\file.tmp"), "Extended protected directory boundary mismatch.");
        Require(new DirectoryProtection(new[] { Path.GetPathRoot(root) }).Contains(deep),
            "Drive root must cover all child paths.");
        var none = new DirectoryProtection();
        Require(none.Contains(null) && none.Contains("") && none.Contains(root + @"\..\other") &&
            none.Contains(root + "/.DiskDesk-work/item") && !none.Contains(deep) &&
            new DirectoryProtection(new[] { @"X:relative" }).IsUnverifiable,
            "Ambiguous candidate, protection record or work directory not guarded.");
        Console.WriteLine("PASS: HARDEN protected drive roots, >260 paths, separator aliases and sibling boundaries.");
    }

    [DllImport("kernel32.dll", EntryPoint = "SetFileTime", SetLastError = true)]
    private static extern bool SetFixtureTime(Microsoft.Win32.SafeHandles.SafeFileHandle file, IntPtr created,
        IntPtr accessed, ref long written);

    private static void LongCleanup(string root)
    {
        string temp = Directory.CreateDirectory(Path.Combine(root, "long-cleanup")).FullName;
        string a = temp + "\\" + new string('c', 180);
        string b = a + "\\" + new string('d', 180);
        string path = b + "\\" + new string('e', 144) + ".tmp";
        var source = new CleanupSource("temp", "Mock", temp);
        Require(source.Contains(path) && !source.Contains(temp + @"\..\other.tmp") &&
            !source.Contains(temp + @"2\item.tmp") && !source.Contains(null) &&
            !source.Contains(temp + @"\a.tmp:note"), "Unsafe cleanup source boundary.");
        const string prefix = @"\\?\";
        Require(CreateLongDirectory(prefix + a, IntPtr.Zero), "Create first cleanup folder.");
        bool completed = false;
        try
        {
            Require(CreateLongDirectory(prefix + b, IntPtr.Zero) && DiskScanner.IsEmptyLocalDirectory(b),
                "Extended folder was not confirmed empty.");
            using (var handle = CreateLongFixture(prefix + path, 0x40000000U, 0, IntPtr.Zero, 1, 0x80U, IntPtr.Zero))
            {
                Require(!handle.IsInvalid && path.Length > 512, "Extended cleanup file creation failed.");
                using (var file = new FileStream(handle, FileAccess.Write))
                {
                    file.WriteByte(17);
                    file.Flush(true);
                    long old = DateTime.UtcNow.AddDays(-11).ToFileTimeUtc();
                    Require(SetFixtureTime(handle, IntPtr.Zero, IntPtr.Zero, ref old), "Set long file time.");
                }
            }
            var scanner = new DiskScanner();
            var engine = new CleanupEngine(scanner, Path.GetPathRoot(root), new[] { source }, false);
            Require(!DiskScanner.IsEmptyLocalDirectory(b) && engine.Preview(CancellationToken.None).Items.Single().Bytes == 1,
                "Extended file missing from preview.");
            var plan = engine.Prepare(new[] { "temp" }, CancellationToken.None);
            Require(plan.Files.Single().Path == path && plan.TempAncestorKeys.Count == 2 &&
                engine.DryRun(plan, plan.Files, CancellationToken.None).EligibleBytes == 1, "Extended cleanup rehearsal failed.");
            var outcome = engine.Execute(plan, CancellationToken.None, null, plan.Files);
            Require(outcome.DeletedBytes == 1 && outcome.Deleted == 1 && outcome.DeletedDirectories == 2 &&
                outcome.Failure == null && DiskScanner.IsEmptyLocalDirectory(temp), "Extended cleanup leaked a directory or miscounted.");
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                FileIdentity left;
                long removed;
                if (FileIdentity.Read(path, out left)) FileIdentity.DeleteArtifactVerified(path, left, out removed, () => null);
                RemoveLongDirectory(prefix + b);
                RemoveLongDirectory(prefix + a);
            }
        }
        Console.WriteLine("PASS: HARDEN >512 cleanup preview, rehearsal, verified delete, ancestor removal and scope.");
    }

    private static void SpecialCacheScopes(string root)
    {
        string deep = root + "\\" + new string('x', 175) + "\\" + new string('y', 168);
        string shader = deep + @"\D3DSCache";
        string tool = deep + @"\Microsoft\vscode-cpptools\ipch";
        string updater = deep + @"\sample-updater";
        Require(GpuShaderCache.AllowedInSource(shader, shader + @"\a.bin") &&
            GpuShaderCache.AllowedInSource(shader, shader + @"\abcdef1234567890\a.dxcache") &&
            !GpuShaderCache.AllowedInSource(shader, shader + @"\abcdef1234567890\a.bin") &&
            !GpuShaderCache.AllowedInSource(shader, shader + @"\..\D3DSCache\a.bin") &&
            !GpuShaderCache.Allowed(null), "GPU vendor scope or extended path mismatch.");
        Require(DevToolCache.AllowedInSource(tool, tool + @"\ver\header.ipch") &&
            !DevToolCache.AllowedInSource(tool, tool + @"\ver\bad.bin:copy.pch") &&
            !DevToolCache.AllowedInSource(tool, tool + @"-other\header.ipch"), "Development cache boundary.");
        Require(UpdaterCache.AllowedInSource(updater, updater + @"\ver\update.msix") &&
            !UpdaterCache.AllowedInSource(updater, updater + @"\ver\rollback\update.exe") &&
            !UpdaterCache.AllowedInSource(updater, updater + @"\ver\.keep\update.msi") &&
            !UpdaterCache.AllowedInSource(updater, updater + @"\pending\..\update.exe"), "Updater rollback scope.");
        string target = Directory.CreateDirectory(Path.Combine(root, "updater-actual")).FullName;
        string direct = Directory.CreateDirectory(Path.Combine(target, "app-updater")).FullName;
        string link = Path.Combine(root, "updater-alias");
        MigrationJunction.Create(link, target);
        try
        {
            string drive = Path.GetPathRoot(root);
            Require(UpdaterCache.IsAllowedDirectory(drive, target, direct) &&
                !UpdaterCache.IsAllowedDirectory(drive, link, Path.Combine(link, "app-updater")),
                "Updater accepted a junction ancestor.");
        }
        finally { Directory.Delete(link); }
        Console.WriteLine("PASS: HARDEN extended shader, tool and updater whitelist, staging exclusions and link parent.");
    }

    private static void BoundCleanupTotals(string root)
    {
        var category = new CleanupItem { Count = Int64.MaxValue - 1, Bytes = Int64.MaxValue - 1 };
        CleanupEngine.AddMeasurement(category, new DiskScanner.CandidateMeasurement { Count = 1, Bytes = 1 });
        foreach (var extra in new[] {
            new DiskScanner.CandidateMeasurement { Count = 1 },
            new DiskScanner.CandidateMeasurement { Bytes = 1 },
            new DiskScanner.CandidateMeasurement { Bytes = -1 } })
        {
            try { CleanupEngine.AddMeasurement(category, extra); throw new Exception("Overflowing cache preview accepted."); }
            catch (IOException) { }
            Require(category.Count == Int64.MaxValue && category.Bytes == Int64.MaxValue, "Category partially changed.");
        }
        var source = new CleanupSource("mock", "Mock", root);
        var items = new System.Collections.Generic.List<CleanupFile>();
        var notes = new System.Collections.Generic.List<string>();
        items.Add(new CleanupFile(source, "large", Path.Combine(root, "large"), new FileIdentity { Bytes = Int64.MaxValue }, null));
        Require(new CleanupPlan(null, items, notes, 0).Bytes == Int64.MaxValue, "Exact cleanup plan boundary rejected.");
        items.Add(new CleanupFile(source, "extra", Path.Combine(root, "extra"), new FileIdentity { Bytes = 1 }, null));
        try { new CleanupPlan(null, items, notes, 0); throw new Exception("Overflowing plan accepted."); }
        catch (IOException) { }
        items.Clear();
        items.Add(null);
        try { new CleanupPlan(null, items, notes, 0); throw new Exception("Null cleanup candidate accepted."); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS: HARDEN cleanup count and byte overflow blocked before selection without partial totals.");
    }

    private static void DuplicateTotals(string root)
    {
        var scan = new DuplicateScanResult();
        var group = new DuplicateGroup { FileBytes = Int64.MaxValue };
        scan.Groups.Add(group);
        for (int i = 0; i < 5; i++)
            group.Entries.Add(new DuplicateFileEntry { CanDelete = i < 3, Bytes = Int64.MaxValue, Selected = i < 3 });
        decimal expected = 3m * Int64.MaxValue;
        Require(group.ReclaimableBytes == expected && group.ReclaimableSize == Units.TotalSize(expected) &&
            scan.MaxReclaimableBytes == expected && scan.SelectedBytes == expected && scan.SelectedCount == 3,
            "Duplicate bytes wrapped or included hard-linked entries.");
        try
        {
            new DuplicatePlan(scan, group.Entries.Take(3).ToList());
            throw new Exception("Overflowing duplicate plan accepted.");
        }
        catch (IOException) { }
        Require(new DuplicatePlan(scan, group.Entries.Take(1).ToList()).Bytes == Int64.MaxValue,
            "Duplicate plan rejected valid maximum.");
        Console.WriteLine("PASS: HARDEN duplicate display totals above UInt64 and bounded executable selection.");
    }

    private static void LongDuplicateRoot(string root)
    {
        string top = Directory.CreateDirectory(Path.Combine(root, "long-dupes")).FullName;
        string a = top + "\\" + new string('u', 148);
        string b = a + "\\" + new string('w', 148);
        const string prefix = @"\\?\";
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };
        Require(CreateLongDirectory(prefix + a, IntPtr.Zero), "Create extended duplicate source.");
        try
        {
            Require(CreateLongDirectory(prefix + b, IntPtr.Zero), "Create extended duplicate root.");
            try
            {
                env.ProgramData = a;
                Require(DuplicateFinder.ProtectedReason(b, env) != null &&
                    DuplicateFinder.ProtectedReason(a + "-sibling", env) == null, "Long path protected prefix.");
                try { DuplicateFinder.ValidateScanRoot(b, env); throw new Exception("Protected long root accepted."); }
                catch (IOException) { }
                env.ProgramData = null;
                using (var x = CreateLongFixture(prefix + b + @"\x.bin", 0x40000000U, 7, IntPtr.Zero, 1, 0x04000000U, IntPtr.Zero))
                using (var y = CreateLongFixture(prefix + b + @"\y.bin", 0x40000000U, 7, IntPtr.Zero, 1, 0x04000000U, IntPtr.Zero))
                using (var sx = new FileStream(x, FileAccess.Write))
                using (var sy = new FileStream(y, FileAccess.Write))
                {
                    sx.WriteByte(23); sx.Flush(true);
                    sy.WriteByte(23); sy.Flush(true);
                    var scan = DuplicateFinder.Scan(b, 1, CancellationToken.None, null, env);
                    Require(scan.Root == b && scan.Groups.Count == 1 && scan.Groups[0].Count == 2,
                        "Duplicate hash traversal did not preserve an extended root.");
                }
            }
            finally { Require(RemoveLongDirectory(prefix + b), "Clean long duplicate root."); }
        }
        finally { Require(RemoveLongDirectory(prefix + a), "Clean long duplicate folder."); }
        Console.WriteLine("PASS: HARDEN long duplicate roots, protected ancestor matching and native content hashing.");
    }

    private static void DuplicateTargetBinding(string root)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "duplicate-targets")).FullName;
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };
        string keep = Path.Combine(dir, "a.bin");
        string chosen = Path.Combine(dir, "b.bin");
        string unchosen = Path.Combine(dir, "c.bin");
        string outside = Path.Combine(root, "outside-copy.bin");
        foreach (var path in new[] { keep, chosen, unchosen, outside }) File.WriteAllBytes(path, new byte[1024]);
        foreach (var scenario in new[] { "before", "callback", "final", "digest", "scope" })
        {
            var scan = DuplicateFinder.Scan(dir, 1, CancellationToken.None, null, env);
            var target = scan.Groups.Single().Entries.Single(x => x.Path == chosen);
            target.Selected = true;
            var dry = DuplicateFinder.DryRun(DuplicateFinder.Prepare(scan, new[] { target }), CancellationToken.None);
            Require(dry.Eligible == 1 && dry.ExecutionPlan != null, "No valid duplicate target.");
            Action substitute = () =>
            {
                target.Path = unchosen;
                Require(FileIdentity.Read(unchosen, out target.Identity), "Missing substitute.");
            };
            int calls = 0;
            if (scenario == "before") substitute();
            if (scenario == "scope") scan.Root = root;
            if (scenario == "final")
                scan.Protection = () =>
                {
                    if (++calls == 3) substitute();
                    return new DirectoryProtection();
                };
            var result = DuplicateFinder.Execute(dry.ExecutionPlan, CancellationToken.None, message =>
            {
                if (scenario == "callback") substitute();
                if (scenario == "digest") target.Sha256Bytes[0] ^= 1;
            });
            Require(result.Deleted == 0 && result.Skipped == 1 && File.Exists(keep) && File.Exists(chosen) &&
                File.Exists(unchosen), "Duplicate approval changed during " + scenario);
        }
        var altered = DuplicateFinder.Scan(dir, 1, CancellationToken.None, null, env);
        var forged = altered.Groups.Single().Entries.First();
        forged.Path = outside;
        Require(FileIdentity.Read(outside, out forged.Identity), "Missing outside fixture.");
        try { DuplicateFinder.Prepare(altered, new[] { forged }); throw new Exception("Approved outside original root."); }
        catch (IOException) { }
        Require(File.Exists(outside), "Out-of-scope file was changed.");
        Console.WriteLine("PASS: HARDEN duplicate targets bound across callbacks, scope and in-place digest changes.");
    }

    private static void DuplicateScanCallback(string root)
    {
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };
        string dir = Directory.CreateDirectory(Path.Combine(root, "scan-redirect")).FullName;
        string child = Directory.CreateDirectory(Path.Combine(dir, "child")).FullName;
        string elsewhere = Directory.CreateDirectory(Path.Combine(root, "scan-redirect-outside")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "keep.txt"), "unrelated fixture");
        bool changed = false;
        try
        {
            var scan = DuplicateFinder.Scan(dir, 1, CancellationToken.None, message =>
            {
                if (message.EndsWith(child, StringComparison.Ordinal))
                {
                    Directory.Delete(child);
                    MigrationJunction.Create(child, elsewhere);
                    changed = true;
                }
            }, env);
            Require(changed && scan.SkippedLinksOrCloud == 1 && scan.ScannedFiles == 0,
                "Duplicate traversal followed a directory changed by progress.");
        }
        finally { if (changed) Directory.Delete(child); }
        using (var source = new CancellationTokenSource())
        {
            try
            {
                DuplicateFinder.Scan(dir, 1, source.Token, message => source.Cancel(), env);
                throw new Exception("Last empty directory lost cancellation.");
            }
            catch (OperationCanceledException error) { Require(error.CancellationToken == source.Token, "Wrong scan token."); }
        }
        Directory.Delete(dir);
        Console.WriteLine("PASS: HARDEN duplicate traversal revalidates after progress and honors empty-root cancellation.");
    }

    private static void GitFileVerification(string root)
    {
        string repo = Directory.CreateDirectory(Path.Combine(root, "index-files")).FullName;
        string git = Directory.CreateDirectory(Path.Combine(repo, ".git")).FullName;
        string path = Path.Combine(git, "index");
        string link = Path.Combine(repo, "other");
        CleanupChecks.WriteGitIndexV2(path, "dist/a.js");
        Require(!GitIndexReader.ReadForRepo(repo).IsUnverifiable, "Ordinary fixture index rejected.");
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            Require(GitIndexReader.ReadForRepo(repo).IsUnverifiable, "Writable index accepted.");
        Require(LinkAuditFixture(link, path, IntPtr.Zero), "Git index link setup.");
        Require(GitIndexReader.ReadForRepo(repo).IsUnverifiable, "Hardlinked Git metadata accepted.");
        File.Delete(link);
        using (var named = CreateLongFixture(@"\\?\" + path + ":note", 0x40000000U, 7, IntPtr.Zero, 1, 0x80U, IntPtr.Zero))
        {
            Require(!named.IsInvalid, "Create index named stream.");
            using (var stream = new FileStream(named, FileAccess.Write)) stream.WriteByte(7);
        }
        Require(GitIndexReader.ReadForRepo(repo).IsUnverifiable, "Index with a named stream accepted.");
        using (var exclusive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Require(exclusive.Length > 0, "Index handle retained after refusal.");
        Console.WriteLine("PASS: HARDEN Git index writer sharing, hardlinks, named stream and early handle release.");
    }

    private static void GitPathValidation(string root)
    {
        string repo = Directory.CreateDirectory(Path.Combine(root, "git-entries")).FullName;
        string git = Directory.CreateDirectory(Path.Combine(repo, ".git")).FullName;
        string path = Path.Combine(git, "index");
        foreach (var invalid in new[] { "", "/abs", "a//b", "dist/", "dist/../a", "a/./b", "d:/a", "mod/.GiT/file", "bad./name", "file:stream" })
        {
            CleanupChecks.WriteGitIndexV2(path, invalid);
            Require(GitIndexReader.ReadForRepo(repo).IsUnverifiable, "Malformed index path accepted: " + invalid);
        }
        foreach (var at in new[] { 74, 75, 83 })
        {
            CleanupChecks.WriteGitIndexV2(path, "a/b");
            byte[] data = File.ReadAllBytes(path);
            data[at] = at == 74 ? (byte)0xff : at == 75 ? (byte)'\\' : (byte)1;
            using (var sha = System.Security.Cryptography.SHA1.Create())
                Array.Copy(sha.ComputeHash(data, 0, data.Length - 20), 0, data, data.Length - 20, 20);
            Require(GitIndexReader.ParseIndexBytes(repo, git, data).IsUnverifiable, "Invalid index bytes accepted.");
        }
        string deep = "dist/" + String.Join("/", Enumerable.Repeat(new string('文', 100), 15)) + "/a.txt";
        CleanupChecks.WriteGitIndexV2(path, deep);
        var snapshot = GitIndexReader.ReadForRepo(repo);
        Require(!snapshot.IsUnverifiable && snapshot.CheckArtifactBlock(Path.Combine(repo, "dist")) != null &&
            snapshot.CheckArtifactBlock(repo + "\\" + deep) != null &&
            snapshot.CheckArtifactBlock(Path.Combine(repo, "dist-other")) == null &&
            snapshot.CheckArtifactBlock(repo + @"\dist\..\other") != null &&
            snapshot.CheckArtifactBlock(null) != null,
            "Long valid UTF-8 path, same-prefix sibling or malformed artifact boundary.");
        Console.WriteLine("PASS: HARDEN Git relative paths, UTF-8 and padding, >4095 byte Chinese names and scope.");
    }

    private static void GitIndexLookup(string root)
    {
        string repo = Directory.CreateDirectory(Path.Combine(root, "indexed-lookup")).FullName;
        string dir = Directory.CreateDirectory(Path.Combine(repo, ".git")).FullName;
        string path = Path.Combine(dir, "index");
        string[] names = Enumerable.Range(0, 100001)
            .Select(i => "Mod-" + (100000 - i).ToString("D6", System.Globalization.CultureInfo.InvariantCulture) +
                "/output/子目录/code.js").ToArray();
        CleanupChecks.WriteGitIndexV2(path, names);
        var snap = GitIndexReader.ReadForRepo(repo);
        Require(!snap.IsUnverifiable, "Large Git index could not be read.");
        for (int i = 0; i <= 100000; i += 20)
        {
            string module = repo + "\\mod-" + i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            Require(snap.CheckArtifactBlock(module) != null && snap.CheckArtifactBlock(module + @"\OUTPUT") != null &&
                snap.CheckArtifactBlock(module + @"\output\子目录\code.js") != null &&
                snap.CheckArtifactBlock(module + @"\out") == null && snap.CheckArtifactBlock(module + "-old") == null,
                "Sorted Git path lookup returned the wrong ancestor or sibling.");
        }
        Console.WriteLine("PASS: HARDEN 100001 unsorted Git paths with 25005 exact, prefix and negative lookups.");
    }

    private static void GitPointerPaths(string root)
    {
        string parent = Directory.CreateDirectory(Path.Combine(root, "git-worktrees")).FullName;
        string store = Directory.CreateDirectory(Path.Combine(parent, "local store")).FullName;
        string repo = Directory.CreateDirectory(Path.Combine(parent, "project")).FullName;
        string pointer = Path.Combine(repo, ".git");
        CleanupChecks.WriteGitIndexV2(Path.Combine(store, "index"), "dist/kept.txt");
        foreach (string location in new[] { "../local store", @".\..\local store", store.Replace('\\', '/') })
        {
            File.WriteAllText(pointer, "gitdir: " + location + "\r\n");
            var snap = GitIndexReader.ReadForRepo(repo);
            Require(!snap.IsUnverifiable && snap.GitDirectory == store &&
                snap.CheckArtifactBlock(Path.Combine(repo, "dist")) != null, "Valid worktree pointer lost.");
        }
        foreach (var target in new[] { "C:relative", @"\rooted", @"\\server\share", @"\\?\C:\store",
            "../local store\nother", "../local store\n gitdir: ./empty", "../local store ", "../local store:stream",
            "../local store/../local store", "../local store\0", "  ../local store", "missing/../store" })
            Require(GitIndexReader.ResolvePointerPath(repo, "gitdir: " + target) == null, "Ambiguous gitdir accepted.");
        Require(GitIndexReader.ResolvePointerPath(@"D:\work", "gitdir: ../../store") == null, "Crossed a drive root.");
        File.WriteAllText(pointer, "gitdir: ../local store\ngitdir: ./elsewhere");
        Require(GitIndexReader.ReadForRepo(repo).IsUnverifiable, "Multiple pointer directives accepted.");
        Console.WriteLine("PASS: HARDEN relative Git worktrees, local pointers, extra directives and invalid roots.");
    }

    private static void GitIndexReservation(string root)
    {
        string repo = Directory.CreateDirectory(Path.Combine(root, "busy-index")).FullName;
        string dir = Directory.CreateDirectory(Path.Combine(repo, ".git")).FullName;
        string index = Path.Combine(dir, "index");
        CleanupChecks.WriteGitIndexV2(index);
        string pending = index + ".lock";
        File.WriteAllText(pending, "busy");
        Require(GitIndexReader.ReadForRepo(repo).IsUnverifiable && !GitIndexReader.IndexUncontended(index),
            "In-progress Git update ignored.");
        File.Delete(pending);
        string modules = Directory.CreateDirectory(Path.Combine(repo, "node_modules")).FullName;
        string kept = Path.Combine(modules, "module.js");
        File.WriteAllText(Path.Combine(repo, "package.json"), "{}");
        File.WriteAllText(kept, "module");
        var env = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };
        var scan = BuildArtifactCleaner.Scan(repo, CancellationToken.None, null, env);
        var plan = BuildArtifactCleaner.Prepare(scan, scan.Items, false);
        Require(BuildArtifactCleaner.DryRun(plan, CancellationToken.None).Eligible == 1, "Safe Git fixture not eligible.");
        int checks = 0;
        scan.Protection = () =>
        {
            if (++checks == 4) File.WriteAllText(pending, "pending");
            return new DirectoryProtection();
        };
        var result = BuildArtifactCleaner.Execute(plan, CancellationToken.None);
        Require(checks >= 4 && result.DeletedFiles == 0 && File.ReadAllText(kept) == "module" &&
            File.ReadAllText(pending) == "pending", "Git lock appearing at last callback did not stop deletion.");
        Console.WriteLine("PASS: HARDEN Git index lock blocks cleanup at scan and after final callback.");
    }

    private static void RecycleIdentifier(string root)
    {
        var bytes = new byte[] { 3, 0, 12, 4, 0, 23, 7, 0, 0 };
        Require(RecycleItems.ValidIdentifier(bytes), "Valid multi-component identifier rejected.");
        var source = new CleanupSource("mock", "mock", root);
        var record = new CleanupFile(source, "model", Path.Combine(root, "model"), new FileIdentity(), bytes);
        bytes[0] = 0;
        var copy = record.RecycleId;
        copy[3] = 0;
        Require(record.IsRecycleItem && RecycleItems.ValidIdentifier(record.RecycleId), "Recycle ID was mutable.");
        foreach (var invalid in new byte[][] { null, new byte[0], new byte[65537], new byte[] { 0, 0 },
            new byte[] { 1, 0, 0, 0, 0 }, new byte[] { 3, 0, 1, 0, 1 },
            new byte[] { 6, 0, 1, 0, 0 }, new byte[] { 3, 0, 1, 0, 0, 8 }, bytes, copy })
            Require(!RecycleItems.ValidIdentifier(invalid), "Invalid recycle ID accepted.");
        Console.WriteLine("PASS: HARDEN isolated ITEMIDLIST validation and immutable captured identifiers, no Shell calls.");
    }

    private static void ExtendedCopyTree(string root)
    {
        string top = Directory.CreateDirectory(Path.Combine(root, "long-copy")).FullName;
        string level = top + "\\" + new string('a', 145);
        string deep = level + "\\" + new string('b', 145);
        string source = deep + @"\input";
        string parent = deep + @"\target";
        string nestedName = new string('n', 180);
        string nested = source + "\\" + nestedName;
        string destination = parent + @"\input";
        string published = destination + "\\" + nestedName;
        string input = nested + @"\payload.dat";
        string output = published + @"\payload.dat";
        const string prefix = @"\\?\";
        try
        {
            foreach (var directory in new[] { level, deep, source, parent, nested })
                Require(CreateLongDirectory(prefix + directory, IntPtr.Zero), "Create long migration folder.");
            using (var handle = CreateLongFixture(prefix + input, 0x40000000U, 0, IntPtr.Zero, 1, 0x80U, IntPtr.Zero))
            using (var data = new FileStream(handle, FileAccess.Write))
            {
                data.WriteByte(53);
                data.WriteByte(67);
            }
            var plan = PortableCopy.Prepare(source, parent, CancellationToken.None);
            Require(input.Length > 512 && plan.FileCount == 1 && plan.Bytes == 2 && plan.Destination == destination,
                "Long copy plan did not resolve correctly.");
            PortableCopy.Execute(plan, CancellationToken.None, null);
            using (var stream = FileIdentity.OpenLocalDataRead(output))
                Require(stream.ReadByte() == 53 && stream.ReadByte() == 67 && stream.ReadByte() == -1,
                    "Long published copy content mismatch.");
            Require(PortableCopy.Fingerprint(PortableCopy.ReadTreeStamps(source, CancellationToken.None)) ==
                PortableCopy.Fingerprint(PortableCopy.ReadTreeStamps(destination, CancellationToken.None)),
                "Long copy source and destination trees differ.");
        }
        finally
        {
            foreach (var file in new[] { output, input })
            {
                FileIdentity identity;
                long bytes;
                if (FileIdentity.Read(file, out identity))
                    Require(FileIdentity.DeleteArtifactVerified(file, identity, out bytes, () => null) == null,
                        "Remove extended copy fixture.");
            }
            foreach (var folder in new[] { published, destination, nested, parent, source, deep, level })
                RemoveLongDirectory(prefix + folder);
            Require(DiskScanner.IsEmptyLocalDirectory(top), "Extended copy fixture left a file or folder.");
        }
        Console.WriteLine("PASS: HARDEN native migration preview, copy, verify, publish and re-read above 512 chars.");
    }

    private static void ArtifactSummaryBounds(string root)
    {
        var scan = new BuildArtifactScanResult { Root = root };
        var group = new BuildArtifactProjectGroup();
        var item = new LockedArtifactItem { Entry = new BuildArtifactEntry() };
        for (int i = 0; i < 3; i++)
        {
            var entry = new BuildArtifactEntry { Bytes = Int64.MaxValue, FileCount = Int32.MaxValue };
            scan.Items.Add(entry);
            group.Artifacts.Add(entry);
            item.Files.Add(new LockedArtifactFile { Identity = new FileIdentity { Bytes = entry.Bytes } });
        }
        Require(group.TotalBytes == 3m * Int64.MaxValue && group.TotalBytes == scan.TotalBytes &&
            group.TotalFileCount == 3L * Int32.MaxValue && group.TotalSize == Units.TotalSize(scan.TotalBytes),
            "Build artifact project totals overflowed.");
        try
        {
            new BuildArtifactPlan(scan, new System.Collections.Generic.List<LockedArtifactItem> { item }, false);
            throw new Exception("Unsafe oversized artifact plan accepted.");
        }
        catch (IOException) { }
        Console.WriteLine("PASS: HARDEN artifact totals stay exact and oversized delete plans fail before execution.");
    }

    private static void SnapshotPublishGuard(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "snapshot-storage")).FullName;
        var store = new SnapshotStore(Path.Combine(folder, "data"));
        var record = new Snapshot { CapturedAt = DateTime.UtcNow, Windows = "fixture" };
        var good = store.Save(record);
        var link = Path.Combine(root, "snapshot-link");
        MigrationJunction.Create(link, folder);
        try
        {
            var unsafeStore = new SnapshotStore(Path.Combine(link, "data"));
            try { unsafeStore.Save(record); throw new Exception("Published to redirected storage."); }
            catch (IOException) { }
            try { unsafeStore.Load(Path.Combine(link, "data", Path.GetFileName(good))); throw new Exception("Read via redirected parent."); }
            catch (IOException) { }
        }
        finally { Directory.Delete(link); }
        try
        {
            CopyObject.TestAttributeOverride = path => path.EndsWith(".pending", StringComparison.Ordinal) ? (uint?)0x1000U : null;
            try { store.Save(record); throw new Exception("Unverified draft published."); }
            catch (IOException) { }
        }
        finally { CopyObject.TestAttributeOverride = null; }
        Require(Directory.GetFiles(store.Folder).Single() == good && store.Load(good).Windows == "fixture",
            "Failed snapshot publication leaked a draft or changed the original.");
        Console.WriteLine("PASS: HARDEN snapshot writes reject redirected ancestors and remove unpublished drafts by handle.");
    }

    private static void ExplorerArgumentChecks(string root)
    {
        foreach (var invalid in new[] { null, "", "C:", @"..\item", @"C:\a\..\b", @"\\server\share",
            @"C:\folder"" /select,", "C:\\line\nbreak", @"C:\item:stream" })
        {
            bool rejected = false;
            try { ExplorerLaunch.FormatArguments(invalid, true); }
            catch (IOException) { rejected = true; }
            Require(rejected, "Invalid explorer path accepted.");
        }
        Require(ExplorerLaunch.FormatArguments(@"D:\目录\a, b", true) == "/select,\"D:\\目录\\a, b\"",
            "Explorer select arguments changed.");
        Console.WriteLine("PASS: HARDEN Explorer accepts only local absolute paths, including spaces and commas.");
    }

    private static void RunHardening(string root)
    {
        ExplorerArgumentChecks(root);
        SnapshotPublishGuard(root);
        ArtifactSummaryBounds(root);
        ExtendedCopyTree(root);
        RecycleIdentifier(root);
        GitIndexReservation(root);
        GitPointerPaths(root);
        GitIndexLookup(root);
        GitPathValidation(root);
        GitFileVerification(root);
        DuplicateScanCallback(root);
        DuplicateTargetBinding(root);
        LongDuplicateRoot(root);
        DuplicateTotals(root);
        BoundCleanupTotals(root);
        SpecialCacheScopes(root);
        LongCleanup(root);
        ProtectionBoundaries(root);
        AuditAtomicFailure(root);
        GuardAuditFormat(root);
        GuardAuditData(root);
        InterruptedArtifactReview(root);
        StaleArtifactDates(root);
        DiagnosticSubtotal(root);
        LogicalSizeBounds(root);
        LongScan(root);
        ExtentBoundaries(root);
        MissingHealthRecord(root);
        using (var source = new CancellationTokenSource())
        {
            try
            {
                DiskHealthMonitor.Inspect(source.Token, new CancelAtReturn { Source = source });
                throw new Exception("Empty provider result lost cancellation.");
            }
            catch (OperationCanceledException error) { Require(error.CancellationToken == source.Token, "Wrong cancel token."); }
        }
        Console.WriteLine("PASS: HARDEN provider cancellation survives last empty health result.");
        HealthDeviceOrder(root);
        BoundedTop(root);
        var report = new DiagnosticReportData { Scan = new ScanResult(), CleanupPreview = new CleanupPreview() };
        foreach (var name in new[] { "one.zip", "two.zip", "three.zip", "four.iso", "five.mp4" })
        {
            report.Scan.LargeFiles.Add(new SizeRow { Name = name, Path = Path.Combine(root, name), Bytes = Int64.MaxValue });
            report.CleanupPreview.Items.Add(new CleanupItem { Name = name, Bytes = Int64.MaxValue });
        }
        var groups = LargeFileClassifier.Summarize(report.Scan.LargeFiles);
        Require(groups[0].Bytes == 4m * Int64.MaxValue && groups[0].SharePercent == 80 && groups[1].SharePercent == 20,
            "Large totals wrapped or changed category shares.");
        var total = Units.TotalSize(5m * Int64.MaxValue);
        Require(DiagnosticReportExporter.ToMarkdown(report).Contains(total) &&
            DiagnosticReportExporter.ToHtml(report).Contains(total), "Aggregate overflow in report.");
        Console.WriteLine("PASS: HARDEN large file and cleanup totals above UInt64 in both report formats.");
    }
}
