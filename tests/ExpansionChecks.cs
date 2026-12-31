using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DiskDesk;

internal static class ExpansionChecks
{
    private const long MiB = 1024L * 1024;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Expect<T>(Action action, string message) where T : Exception
    {
        ExpectAndReturn<T>(action, message);
    }

    private static T ExpectAndReturn<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        throw new Exception(message);
    }

    public static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message + Environment.NewLine + error.StackTrace);
            return 1;
        }
    }

    private static void StagedCopyOwnership(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "staged-identity")).FullName;
        var path = Path.Combine(folder, "draft.bin");
        var alternative = Path.Combine(folder, "keep.bin");
        File.WriteAllText(path, "draft");
        var stamp = CopyObject.ReadPath(path, false);
        Require(CreateTestHardLink(alternative, path, IntPtr.Zero), "Create late shared draft.");
        Require(!CopyObject.RemoveOwned(path, false, stamp, null) && File.ReadAllText(path) == "draft" &&
            File.ReadAllText(alternative) == "draft", "Rollback removed a shared staging entry.");
        File.Delete(alternative);
        WriteDirectoryAds(path + ":Note", "external-data");
        Require(!CopyObject.RemoveOwned(path, false, stamp, null) && ReadDirectoryAds(path + ":Note") == "external-data",
            "Rollback removed a draft with new named data.");
        DeleteDirectoryAds(path + ":Note");
        Require(CopyObject.RemoveOwned(path, false, stamp, null), "Plain draft rollback failed.");
        var dir = CopyObject.ReadPath(folder, true);
        WriteDirectoryAds(folder + ":Note", "directory-data");
        Require(!CopyObject.RemoveOwned(folder, true, dir, null) && ReadDirectoryAds(folder + ":Note") == "directory-data",
            "Rollback removed a staging folder with named data.");
        DeleteDirectoryAds(folder + ":Note");
        Require(CopyObject.RemoveOwned(folder, true, dir, null) && !Directory.Exists(folder), "Plain staging folder rollback failed.");
        CopyObject ignored;
        Require(!CopyObject.ReadHandle(null, false, out ignored), "Null handle was considered valid.");
        Console.WriteLine("PASS: HARDEN staging rollback rejects late hardlinks and file or folder streams.");
    }

    private static void MigrationStreamBoundary(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "stream-source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "stream-target")).FullName;
        var empty = Directory.CreateDirectory(Path.Combine(folder, "empty")).FullName;
        var file = Path.Combine(folder, "module.txt");
        File.WriteAllText(file, "ordinary");
        foreach (var path in new[] { folder, empty, file })
        {
            WriteDirectoryAds(path + ":More", "must-preserve");
            Expect<IOException>(() => PortableCopy.Prepare(folder, target, CancellationToken.None),
                "An additional stream entered the copy plan.");
            Require(ReadDirectoryAds(path + ":More") == "must-preserve", "Preview damaged alternate stream.");
            DeleteDirectoryAds(path + ":More");
        }
        var plan = PortableCopy.Prepare(folder, target, CancellationToken.None);
        int reads = 0;
        CopyObject.TestOnContentRead = () => reads++;
        try
        {
            Expect<IOException>(() => PortableCopy.Execute(plan, CancellationToken.None,
                message => WriteDirectoryAds(file + ":Late", "added")), "Late stream accepted.");
            Require(reads == 0 && ReadDirectoryAds(file + ":Late") == "added" &&
                !Directory.EnumerateFileSystemEntries(target).Any(), "Late stream triggered copy or leaked staging.");
        }
        finally { CopyObject.TestOnContentRead = null; }
        var draft = Path.Combine(target, "draft");
        var final = Path.Combine(target, "record");
        File.WriteAllText(draft, "draft");
        WriteDirectoryAds(draft + ":Other", "kept");
        using (var stream = new FileStream(draft, FileMode.Open, System.Security.AccessControl.FileSystemRights.Modify,
            FileShare.None, 4096, FileOptions.None))
            Expect<IOException>(() => CopyObject.PublishReceipt(stream, draft, final), "Multi-stream receipt appeared.");
        Require(!File.Exists(final) && ReadDirectoryAds(draft + ":Other") == "kept", "Receipt data changed.");
        Console.WriteLine("PASS: HARDEN migration preview, late source and receipt streams are blocked before content reads.");
    }

    private static void FrozenCopyPlan(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "plan-source")).FullName;
        string parent = Directory.CreateDirectory(Path.Combine(root, "plan-parent")).FullName;
        File.WriteAllText(Path.Combine(source, "copy.txt"), "original");
        string destination = Path.Combine(parent, "copy");
        foreach (var name in new[] { @"..\sibling", "child/deeper", "copy:stream", "copy.", ".", "..", destination })
            Expect<IOException>(() => PortableCopy.PrepareNamed(source, parent, name, CancellationToken.None),
                "Ambiguous copy destination name accepted.");
        var list = new System.Collections.Generic.List<CopyEntry> { new CopyEntry("copy.txt", false, 8, DateTime.UtcNow) };
        var plan = new CopyPlan(source, parent, destination, list, 4096L, null);
        list.Clear();
        Require(plan.Entries.Count == 1 && plan.FileCount == 1 && plan.Bytes == 8, "Copy plan changed with caller list.");
        Expect<NotSupportedException>(() => ((System.Collections.Generic.IList<CopyEntry>)plan.Entries).Clear(),
            "Copy plan should not expose writable entries.");
        foreach (var relative in new[] { @"..\out", @"\absolute", "other:fork", "a//b", @"a\.\b" })
        {
            list.Clear();
            list.Add(new CopyEntry(relative, false, 1, DateTime.UtcNow));
            Expect<IOException>(() => new CopyPlan(source, parent, destination, list, 4096L, null),
                "Invalid plan item accepted.");
        }
        list.Clear();
        list.Add(new CopyEntry("first", false, Int64.MaxValue, DateTime.UtcNow));
        list.Add(new CopyEntry("second", false, 1, DateTime.UtcNow));
        Expect<IOException>(() => new CopyPlan(source, parent, destination, list, 4096L, null), "Copy plan bytes wrapped.");
        Require(!Directory.EnumerateFileSystemEntries(parent).Any(), "Preview wrote files.");
        Console.WriteLine("PASS: HARDEN copy plan frozen entries, direct destination, anchored names and overflow.");
    }

    private static void StagingCallbackChanges(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "callback-src")).FullName;
        File.WriteAllText(Path.Combine(source, "keep.bin"), "data");
        string target = Directory.CreateDirectory(Path.Combine(root, "callback-target")).FullName;
        string outside = Directory.CreateDirectory(Path.Combine(root, "callback-other")).FullName;
        var plan = PortableCopy.Prepare(source, target, CancellationToken.None);
        string stage = null;
        try
        {
            Expect<IOException>(() => PortableCopy.Execute(plan, CancellationToken.None, message =>
            {
                stage = Directory.GetDirectories(target, ".DiskDesk-*").Single();
                Directory.Delete(stage);
                MigrationJunction.Create(stage, outside);
            }), "Stage replaced by link in progress callback.");
            Require(stage != null && !Directory.EnumerateFileSystemEntries(outside).Any() &&
                !Directory.Exists(plan.Destination), "Copy wrote through a staging junction.");
        }
        finally { if (stage != null && Directory.Exists(stage)) Directory.Delete(stage); }
        string injected = null;
        Expect<IOException>(() => PortableCopy.Execute(plan, CancellationToken.None, null, () =>
        {
            stage = Directory.GetDirectories(target, ".DiskDesk-*").Single();
            injected = Path.Combine(stage, "keep.bin");
            File.WriteAllText(injected, "unrelated");
        }), "Late edit was published.");
        Require(injected != null && File.ReadAllText(injected) == "unrelated" && !Directory.Exists(plan.Destination) &&
            File.ReadAllText(Path.Combine(source, "keep.bin")) == "data", "Stage mutation was published or removed.");
        Console.WriteLine("PASS: HARDEN staging junction and pre-publication edit rejected before write or publication.");
    }

    private static void MigrationRevision(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "revision-src")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(root, "revision-target")).FullName;
        string file = Path.Combine(source, "source.bin");
        File.WriteAllText(file, "one");
        DateTime write = File.GetLastWriteTimeUtc(file);
        foreach (var when in new[] { "before", "progress", "publish" })
        {
            var plan = PortableCopy.Prepare(source, target, CancellationToken.None);
            Action change = () =>
            {
                File.Move(file, Path.Combine(root, "retained-" + when));
                File.WriteAllText(file, "two");
                File.SetLastWriteTimeUtc(file, write);
            };
            if (when == "before") change();
            Expect<IOException>(() => PortableCopy.Execute(plan, CancellationToken.None,
                message => { if (when == "progress") change(); }, () => { if (when == "publish") change(); }),
                "Same-length same-time source replacement was published.");
            Require(File.ReadAllText(file) == "two" && !Directory.EnumerateFileSystemEntries(target).Any(),
                "Replacement damaged source or leaked staging.");
        }
        var last = PortableCopy.Prepare(source, target, CancellationToken.None);
        Directory.Move(target, target + "-before");
        Directory.CreateDirectory(target);
        Expect<IOException>(() => PortableCopy.Execute(last, CancellationToken.None, null), "Replaced target parent accepted.");
        Require(!Directory.EnumerateFileSystemEntries(target).Any(), "Replaced destination was modified.");
        Console.WriteLine("PASS: HARDEN migration source revisions at three boundaries and replaced destination parent.");
    }

    private static void JunctionBoundaryChecks(string root)
    {
        var parent = Directory.CreateDirectory(Path.Combine(root, "junction-parent")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "junction-data")).FullName;
        var link = Path.Combine(parent, "pending");
        var huge = target + String.Concat(Enumerable.Repeat("\\" + new string('a', 120), 36));
        Expect<IOException>(() => MigrationJunction.Create(link, huge), "Oversized reparse target accepted.");
        Expect<IOException>(() => MigrationJunction.Create(link, Path.Combine(root, "missing-target")), "Missing target accepted.");
        Expect<IOException>(() => MigrationJunction.Create(link, parent), "Looping junction accepted.");
        WriteDirectoryAds(target + ":Other", "keep");
        Expect<IOException>(() => MigrationJunction.Create(link, target), "Multi-stream target allowed.");
        DeleteDirectoryAds(target + ":Other");
        Require(!Directory.Exists(link), "Failed preflight created a link folder.");
        MigrationJunction.Create(link, target);
        try
        {
            var sibling = Directory.CreateDirectory(Path.Combine(root, "junction-sibling")).FullName;
            Expect<IOException>(() => MigrationJunction.Create(Path.Combine(link, "unwanted"), sibling),
                "Junction was created under a redirected parent.");
            Require(!Directory.Exists(Path.Combine(target, "unwanted")) && CopyObject.ReadJunctionKey(link, target).Length == 48,
                "Created a directory under a reparse point or lost the original junction.");
        }
        finally { Directory.Delete(link); }
        Console.WriteLine("PASS: HARDEN migration junction preflight blocks redirected parents, loops, ADS and oversize targets.");
    }

    private static void ImportPinnedDirectoryChecks(string root)
    {
        var source = Path.Combine(root, "pin-import-src");
        var target = Path.Combine(root, "pin-import-dst");
        var snapshots = Directory.CreateDirectory(Path.Combine(source, "snapshots")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(target, "snapshots")).FullName;
        File.WriteAllText(Path.Combine(snapshots, "sample.json"), "{}");
        foreach (string folder in new[] { snapshots, destination })
        {
            WriteDirectoryAds(folder + ":Extra", "keep");
            try
            {
                var result = PortableDataImporter.Import(source, target);
                Require(result.FailedItems.Count == 1 && result.CopiedFiles == 0 &&
                    Directory.GetFiles(destination).Length == 0, "Import accepted a directory stream.");
            }
            finally { DeleteDirectoryAds(folder + ":Extra"); }
        }
        Require(PortableDataImporter.Import(source, target).CopiedFiles == 1, "Safe import did not recover.");
        Directory.Move(destination, destination + "-after");
        Console.WriteLine("PASS: HARDEN portable import pins both directories and releases all handles.");
    }

    private static void PowerShellTimeoutChecks(string root)
    {
        Expect<ArgumentOutOfRangeException>(() => WindowsPowerShell.Run("exit 0", -2),
            "Invalid timeout was not rejected before launch.");
        Expect<TimeoutException>(() => WindowsPowerShell.Run("[Threading.Thread]::Sleep(3000)", 100),
            "A delayed fixture did not time out.");
        Require(WindowsPowerShell.Run("[Console]::Write('ok')", 10000) == "ok",
            "Query failed after a timeout.");
        Console.WriteLine("PASS: HARDEN simulated query timeout, invalid duration and subsequent query.");
    }

    private static void Run(string[] args)
    {
        var root = args[0];
        PowerShellTimeoutChecks(root);
        ImportPinnedDirectoryChecks(root);
        JunctionBoundaryChecks(root);
        MigrationRevision(root);
        StagingCallbackChanges(root);
        FrozenCopyPlan(root);
        MigrationStreamBoundary(root);
        StagedCopyOwnership(root);
        var source = Path.Combine(root, "Portable");
        var destination = Path.Combine(root, "Target");
        var cancelTarget = Path.Combine(root, "CancelTarget");
        Directory.CreateDirectory(destination);
        Directory.CreateDirectory(cancelTarget);
        Directory.CreateDirectory(Path.Combine(source, "Empty"));
        File.WriteAllText(Path.Combine(source, "settings.ini"), "keep");
        File.WriteAllBytes(Path.Combine(source, "helper.exe"), new byte[] { 1, 0, 2, 3 });
        var cancelPlan = PortableCopy.Prepare(source, cancelTarget, CancellationToken.None);
        using (var cts = new CancellationTokenSource())
        {
            int reportedFiles = 0;
            Expect<OperationCanceledException>(() => PortableCopy.Execute(cancelPlan, cts.Token, message =>
            {
                if (++reportedFiles == 2) cts.Cancel();
            }), "Cancel must stop copying after a file has already been staged.");
            Require(!Directory.Exists(cancelPlan.Destination) && !Directory.EnumerateFileSystemEntries(cancelTarget).Any(), "Cancel must leave no published or staging folder.");
        }
        var plan = PortableCopy.Prepare(source, destination, CancellationToken.None);
        Require(plan.FileCount == 2 && plan.Bytes == 8, "Preview should include exact byte and file counts.");
        Expect<IOException>(() => PortableCopy.Prepare(source, Path.Combine(source, "Empty"), CancellationToken.None), "Destination inside source must be rejected.");
        PortableCopy.Execute(plan, CancellationToken.None, null);
        Require(File.ReadAllText(Path.Combine(plan.Destination, "settings.ini")) == "keep", "Verified destination must contain the original bytes.");
        Require(File.Exists(Path.Combine(source, "settings.ini")) && Directory.Exists(Path.Combine(plan.Destination, "Empty")), "Keep the original and copy empty directories.");
        Expect<IOException>(() => PortableCopy.Execute(plan, CancellationToken.None, null), "Existing destination must not be overwritten.");
        MigrationStagingChecks(source, root);
        var changed = PortableCopy.Prepare(source, cancelTarget, CancellationToken.None);
        File.WriteAllText(Path.Combine(source, "settings.ini"), "changed");
        Expect<IOException>(() => PortableCopy.Execute(changed, CancellationToken.None, null), "A changed source must be previewed again.");
        if (args.Length > 1)
        {
            Expect<IOException>(() => PortableCopy.Prepare(args[1], cancelTarget, CancellationToken.None), "Source directory junction must be rejected.");
            Expect<IOException>(() => PortableCopy.Prepare(source, args[1], CancellationToken.None), "Destination directory junction must be rejected.");
        }

        var c = new LayoutPartition { Letter = "C:", Offset = MiB, Bytes = 100 * MiB };
        var d = new LayoutPartition { Letter = "D:", Offset = 101 * MiB, Bytes = 50 * MiB };
        var disk = new LayoutDisk { Bytes = 256 * MiB, Style = 2, LargestFree = 105 * MiB, Partitions = { c, d } };
        Require(DiskLayout.Assess(disk, c, "NTFS", null).State == ExtensionState.Blocked, "Free space behind D: is not contiguous with C:.");
        Require(DiskLayout.Segments(disk).Any(s => s.IsGap && s.Bytes == 105 * MiB), "Layout must show a gap after the final partition.");
        d.Offset += 32 * MiB;
        Require(DiskLayout.Assess(disk, c, "NTFS", null).State == ExtensionState.Unknown, "A geometric gap alone must not be called Windows-confirmed.");
        Require(DiskLayout.Assess(disk, c, "NTFS", c.Bytes + 32 * MiB).State == ExtensionState.Supported, "The provider can confirm the available adjacent gap.");
        Require(DiskLayout.Assess(disk, c, "FAT32", 200 * MiB).State == ExtensionState.Blocked, "FAT32 must not be reported as eligible.");
        disk.ReadOnly = true;
        Require(DiskLayout.Assess(disk, c, "NTFS", 200 * MiB).State == ExtensionState.Blocked, "A read-only disk cannot be extended.");
        TransferPreview();
        Require(DiskLayout.SystemDriveRoot(" m: ") == @"M:\" && DiskLayout.SystemDriveRoot(@"n:\") == @"N:\" &&
            DiskLayout.SystemDriveRoot(null) == @"C:\" && DiskLayout.SystemDriveRoot(@"N:\Data") == @"C:\",
            "The system root must follow a valid SystemDrive value and reject non-root paths.");
        ResizeChecks();
        StoreMoveChecks();
        Win32PreviewChecks(root, args.Length > 1 ? args[1] : null);
        Win32ExecutionChecks(root);
        FailClosedProtectionChecks(root);
        DevCacheMigrationChecks(root);
        CloudRecallMigrationChecks(root);
        P1MigrationAndPartitionChecks(root);
        Round3MigrationChecks(root);
        GeneralPartitionChecks();
        Console.WriteLine("PASS: partition resize bounds, adjacent space, encryption and paging gates, stale partition rejection, and frozen Store move preview.");
        Console.WriteLine("PASS: portable copy preview, cancellation, verified copy, collision protection, source integrity, junctions, and partition extension checks.");
    }

    private static void FailClosedProtectionChecks(string root)
    {
        var fixture = Path.Combine(root, "fail-closed-protection");
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(identity.User);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            Directory.CreateDirectory(fixture, security);
        }

        var scope = Directory.CreateDirectory(Path.Combine(fixture, "LocalScope")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(fixture, "MigratedTarget")).FullName;
        var original = Directory.CreateDirectory(Path.Combine(scope, "ProtectedApp")).FullName;
        var appPayload = Path.Combine(original, "app.dat");
        File.WriteAllText(appPayload, "protected app payload");
        File.SetLastWriteTimeUtc(appPayload, DateTime.UtcNow.AddDays(-12));

        var app = new InstalledApp { Key = "CurrentUser|fail-closed-app", Name = "ProtectedApp", Version = "1.0", Location = original };
        var appsArray = new[] { app };
        Func<CancellationToken, System.Collections.Generic.IReadOnlyList<InstalledApp>> apps = t => appsArray;

        var journal = Path.Combine(fixture, "win32-migrations");
        var cachesDir = Path.Combine(fixture, "dev-cache-migrations");
        var snapshotDir = Path.Combine(fixture, "data");
        Directory.CreateDirectory(snapshotDir);
        var win32 = new Win32Migration(journal, scope, p => { });
        var devCaches = new DevCacheMigration(cachesDir, new MemoryEnvironmentStore());

        var win32Plan = Win32MigrationPlan.Create(appsArray, app.Key, "", target, CancellationToken.None);
        var win32Receipt = win32.Execute(win32Plan, apps, CancellationToken.None, null);
        var receiptJson = Path.Combine(journal, win32Receipt.Id.ToString("N") + ".json");
        var originalRecord = File.ReadAllBytes(receiptJson);
        bool collision = false;
        try
        {
            typeof(Win32Migration).GetMethod("Save", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).Invoke(win32, new object[] { win32Receipt });
        }
        catch (System.Reflection.TargetInvocationException ex) { collision = ex.InnerException is IOException; }
        Require(collision && File.ReadAllBytes(receiptJson).SequenceEqual(originalRecord) &&
            Directory.GetFiles(journal, "*.tmp").Length == 0, "Atomic receipt publication overwrote a record or leaked staging.");
        Console.WriteLine("PASS: 08 Win32 receipt collision and staged cleanup.");
        var portable = Directory.CreateDirectory(Path.Combine(fixture, "portable", "win32-migrations")).FullName;
        var name = Path.GetFileName(receiptJson);
        File.Copy(receiptJson, Path.Combine(portable, name));
        File.WriteAllText(Path.Combine(portable, name + ".cleaned"), "");
        var imported = PortableDataImporter.Import(Path.GetDirectoryName(portable), snapshotDir);
        Require(imported.CopiedFiles == 1 && imported.SkippedConflicts == 1 && imported.FailedItems.Count == 0 &&
            !File.Exists(Path.Combine(snapshotDir, "win32-migrations", name + ".cleaned")) &&
            new Win32Migration(Path.Combine(snapshotDir, "win32-migrations"), scope).ReadProtectedReceipts().Count == 1,
            "A live backup must prevent importing a cleaned marker even on first import.");
        File.WriteAllText(Path.Combine(portable, name + ".restored"), "");
        var conflictData = Path.Combine(fixture, "contradictory");
        var conflicts = PortableDataImporter.Import(Path.GetDirectoryName(portable), conflictData);
        Require(conflicts.CopiedFiles == 0 && conflicts.SkippedUnsafe == 3 &&
            Directory.GetFiles(Path.Combine(conflictData, "win32-migrations")).Length == 0,
            "Conflicting markers must block the entire group.");
        Require(new Win32Migration(portable, scope).History(apps, CancellationToken.None).Single().Status.Contains("冲突"),
            "Contradictory history must not report a successful rollback.");
        Console.WriteLine("PASS: fresh import and history reject contradictory outcomes.");
        var migratedAppFile = Path.Combine(win32Receipt.Destination, "app.dat");
        var backupAppFile = Path.Combine(win32Receipt.Backup, "app.dat");
        File.SetLastWriteTimeUtc(migratedAppFile, DateTime.UtcNow.AddDays(-12));

        var staleDir = Directory.CreateDirectory(Path.Combine(fixture, "CleanupTemp")).FullName;
        var staleFile = Path.Combine(staleDir, "stale.tmp");
        File.WriteAllBytes(staleFile, new byte[256]);
        File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddDays(-12));

        var dupDir = Directory.CreateDirectory(Path.Combine(fixture, "Duplicates")).FullName;
        var dupPayload = new byte[1024];
        for (int i = 0; i < dupPayload.Length; i++) dupPayload[i] = (byte)(i & 0xff);
        var dup1 = Path.Combine(dupDir, "dup1.bin");
        var dup2 = Path.Combine(dupDir, "dup2.bin");
        File.WriteAllBytes(dup1, dupPayload);
        File.WriteAllBytes(dup2, dupPayload);
        File.SetLastWriteTimeUtc(dup1, DateTime.UtcNow.AddDays(-3));
        File.SetLastWriteTimeUtc(dup2, DateTime.UtcNow.AddDays(-1));

        var artifactWorkspace = Directory.CreateDirectory(Path.Combine(fixture, "ArtifactWorkspace")).FullName;
        var artifactProj = Directory.CreateDirectory(Path.Combine(artifactWorkspace, "demo-web")).FullName;
        File.WriteAllText(Path.Combine(artifactProj, "package.json"), "{}");
        var artifactModules = Directory.CreateDirectory(Path.Combine(artifactProj, "node_modules")).FullName;
        var artifactLib = Path.Combine(artifactModules, "index.js");
        File.WriteAllBytes(artifactLib, new byte[512]);
        File.SetLastWriteTimeUtc(artifactLib, DateTime.UtcNow.AddDays(-45));

        Func<DirectoryProtection> readProtection = () => DirectoryProtection.Read(win32, devCaches, snapshotDir);
        var cleanup = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(fixture),
            new[]
            {
                new CleanupSource("stale", "MockStale", staleDir),
                new CleanupSource("appdir", "MockApp", win32Receipt.Destination)
            },
            false, protection: readProtection);
        var dupEnv = new DuplicatePathEnvironment { BlockGenericUsersAppData = false };

        // Baseline healthy state: migrated destination is skipped, stale file is selectable.
        var basePolicy = readProtection();
        Require(!basePolicy.IsUnverifiable, "Healthy migration records must yield a verified DirectoryProtection.");
        var basePreview = cleanup.Preview(CancellationToken.None);
        Require(basePreview.Items.Any(i => i.Id == "stale" && i.Count == 1) &&
            !basePreview.Items.Any(i => i.Id == "appdir"),
            "Verified protection must protect migrated app files while allowing normal cleanup preview.");

        // 1. Exclusive lock on Win32 receipt JSON must force Fail-Closed across Scan/Preview/Prepare.
        using (File.Open(receiptJson, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var lockedPolicy = readProtection();
            Require(lockedPolicy.IsUnverifiable && lockedPolicy.Contains(staleFile),
                "Locked migration receipt must mark DirectoryProtection unverifiable and fail-closed on Contains().");
            Expect<IOException>(() => cleanup.Preview(CancellationToken.None),
                "CleanupEngine.Preview must block when Win32 receipt is exclusively locked.");
            Expect<IOException>(() => cleanup.Prepare(new[] { "stale", "appdir" }, CancellationToken.None),
                "CleanupEngine.Prepare must block when Win32 receipt is exclusively locked.");
            Expect<IOException>(() => DuplicateFinder.Scan(dupDir, 512, CancellationToken.None, null, dupEnv, readProtection),
                "DuplicateFinder.Scan must block when Win32 receipt is exclusively locked.");
            Expect<IOException>(() => BuildArtifactCleaner.Scan(artifactWorkspace, CancellationToken.None, null, dupEnv, readProtection),
                "BuildArtifactCleaner.Scan must block when Win32 receipt is exclusively locked.");
        }
        Require(File.Exists(migratedAppFile) && File.Exists(backupAppFile) && File.Exists(staleFile),
            "Locked receipt checks must leave all files untouched.");

        // 2. Corrupted JSON in Win32 receipt must force Fail-Closed across Scan/Preview/Prepare.
        var savedWin32Json = File.ReadAllText(receiptJson);
        try
        {
            File.WriteAllText(receiptJson, "{corrupt-win32-json");
            Require(readProtection().IsUnverifiable, "Corrupted Win32 receipt must mark protection unverifiable.");
            Expect<IOException>(() => cleanup.Preview(CancellationToken.None),
                "CleanupEngine.Preview must block on corrupted Win32 receipt JSON.");
            Expect<IOException>(() => cleanup.Prepare(new[] { "stale", "appdir" }, CancellationToken.None),
                "CleanupEngine.Prepare must block on corrupted Win32 receipt JSON.");
            Expect<IOException>(() => DuplicateFinder.Scan(dupDir, 512, CancellationToken.None, null, dupEnv, readProtection),
                "DuplicateFinder.Scan must block on corrupted Win32 receipt JSON.");
            Expect<IOException>(() => BuildArtifactCleaner.Scan(artifactWorkspace, CancellationToken.None, null, dupEnv, readProtection),
                "BuildArtifactCleaner.Scan must block on corrupted Win32 receipt JSON.");
        }
        finally
        {
            File.WriteAllText(receiptJson, savedWin32Json);
        }

        // 3. Corrupted JSON in DevCache receipt directory must also force Fail-Closed.
        Directory.CreateDirectory(cachesDir);
        var badCacheReceipt = Path.Combine(cachesDir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(badCacheReceipt, "{corrupt-dev-cache-json");
        try
        {
            Require(readProtection().IsUnverifiable, "Corrupted dev-cache receipt must mark protection unverifiable.");
            Expect<IOException>(() => cleanup.Preview(CancellationToken.None),
                "CleanupEngine.Preview must block on corrupted dev-cache receipt JSON.");
            Expect<IOException>(() => DuplicateFinder.Scan(dupDir, 512, CancellationToken.None, null, dupEnv, readProtection),
                "DuplicateFinder.Scan must block on corrupted dev-cache receipt JSON.");
            Expect<IOException>(() => BuildArtifactCleaner.Scan(artifactWorkspace, CancellationToken.None, null, dupEnv, readProtection),
                "BuildArtifactCleaner.Scan must block on corrupted dev-cache receipt JSON.");
        }
        finally
        {
            File.Delete(badCacheReceipt);
        }

        // 4. Late lock or corruption AFTER Preview/Scan must block Prepare/DryRun/Execute and preserve every file.
        var validCleanupPlan = cleanup.Prepare(new[] { "stale" }, CancellationToken.None);
        var validDupScan = DuplicateFinder.Scan(dupDir, 512, CancellationToken.None, null, dupEnv, readProtection);
        var dupCandidate = validDupScan.Groups.Single().Entries.Single(e => e.Path == dup2);
        var validDupPlanForLateLock = DuplicateFinder.Prepare(validDupScan, new[] { dupCandidate });
        var validDupPlanForLateCorrupt = DuplicateFinder.Prepare(validDupScan, new[] { dupCandidate });
        var validArtifactScan = BuildArtifactCleaner.Scan(artifactWorkspace, CancellationToken.None, null, dupEnv, readProtection);
        var validArtifactPlan = BuildArtifactCleaner.Prepare(validArtifactScan, validArtifactScan.Items);

        using (File.Open(receiptJson, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Expect<IOException>(() => DuplicateFinder.Prepare(validDupScan, new[] { dupCandidate }),
                "DuplicateFinder.Prepare must re-check protection and fail-closed when receipt becomes locked.");
            Expect<IOException>(() => DuplicateFinder.DryRun(validDupPlanForLateLock, CancellationToken.None),
                "DuplicateFinder.DryRun must fail-closed when receipt becomes locked after Prepare.");
            Expect<IOException>(() => DuplicateFinder.Execute(validDupPlanForLateLock, CancellationToken.None),
                "DuplicateFinder.Execute must fail-closed without deleting any file when receipt becomes locked after Prepare.");
            Expect<IOException>(() => cleanup.DryRun(validCleanupPlan, validCleanupPlan.Files, CancellationToken.None),
                "CleanupEngine.DryRun must fail-closed when receipt becomes locked after Prepare.");
            Expect<IOException>(() => cleanup.Execute(validCleanupPlan, CancellationToken.None, null, validCleanupPlan.Files),
                "CleanupEngine.Execute must fail-closed without deleting any file when receipt becomes locked after Prepare.");
            Expect<IOException>(() => BuildArtifactCleaner.Prepare(validArtifactScan, validArtifactScan.Items),
                "BuildArtifactCleaner.Prepare must fail-closed when receipt becomes locked.");
            Expect<IOException>(() => BuildArtifactCleaner.DryRun(validArtifactPlan, CancellationToken.None),
                "BuildArtifactCleaner.DryRun must fail-closed when receipt becomes locked.");
            Expect<IOException>(() => BuildArtifactCleaner.Execute(validArtifactPlan, CancellationToken.None),
                "BuildArtifactCleaner.Execute must fail-closed without deleting any file when receipt becomes locked.");
        }

        File.WriteAllText(badCacheReceipt, "{late-corruption");
        try
        {
            Expect<IOException>(() => DuplicateFinder.Execute(validDupPlanForLateCorrupt, CancellationToken.None),
                "DuplicateFinder.Execute must block when dev-cache receipt becomes corrupted after Prepare.");
            Expect<IOException>(() => BuildArtifactCleaner.Execute(validArtifactPlan, CancellationToken.None),
                "BuildArtifactCleaner.Execute must block when dev-cache receipt becomes corrupted after Prepare.");
        }
        finally
        {
            File.Delete(badCacheReceipt);
        }

        Require(File.Exists(dup1) && File.Exists(dup2) && File.Exists(staleFile) &&
            File.Exists(artifactLib) && File.Exists(migratedAppFile) && File.Exists(backupAppFile),
            "All fail-closed blocks must preserve software files, cleanup files, build artifacts, and duplicate candidates.");
        win32.Rollback(win32Receipt, apps, CancellationToken.None);
        File.Delete(Path.Combine(portable, name + ".cleaned"));
        var freshData = Path.Combine(fixture, "fresh-restored");
        Require(PortableDataImporter.Import(Path.GetDirectoryName(portable), freshData).CopiedFiles == 2 &&
            File.Exists(Path.Combine(freshData, "win32-migrations", name + ".restored")), "Valid fresh marker lost.");
        var retryRoot = Directory.CreateDirectory(Path.Combine(fixture, "retry-import")).FullName;
        var retryJournal = Directory.CreateDirectory(Path.Combine(retryRoot, "win32-migrations")).FullName;
        var retryData = Path.Combine(fixture, "retry-data");
        var retryRecord = Path.Combine(retryJournal, name);
        var localRecord = Path.Combine(retryData, "win32-migrations", name);
        File.Copy(receiptJson, retryRecord);
        File.WriteAllText(retryRecord + ".restored", "");
        using (File.Open(retryRecord + ".restored", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var incomplete = PortableDataImporter.Import(retryRoot, retryData);
            Require(incomplete.CopiedFiles == 1 && incomplete.FailedItems.Count == 1, "Expected incomplete marker import.");
        }
        File.WriteAllText(localRecord + ".cleaned", "");
        Require(PortableDataImporter.Import(retryRoot, retryData).CopiedFiles == 0, "Mutually exclusive marker accepted.");
        File.Delete(localRecord + ".cleaned");
        File.AppendAllText(localRecord, " ");
        Require(PortableDataImporter.Import(retryRoot, retryData).CopiedFiles == 0, "Different receipt accepted.");
        File.WriteAllBytes(localRecord, originalRecord);
        Require(PortableDataImporter.Import(retryRoot, retryData).CopiedFiles == 1 && File.Exists(localRecord + ".restored") &&
            PortableDataImporter.Import(retryRoot, retryData).CopiedFiles == 0, "Matching marker retry not idempotent.");
        Console.WriteLine("PASS: 07 matching receipt marker retry and conflicts.");
        Console.WriteLine("PASS: fail-closed migration protection blocks locked or corrupted records across scan, preview, dry-run, and execution.");
    }

    private static void Win32ExecutionChecks(string root)
    {
        var fixture = Path.Combine(root, "migration execution");
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(identity.User);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            Directory.CreateDirectory(fixture, security);
        }
        var target = Directory.CreateDirectory(Path.Combine(fixture, "target")).FullName;
        var original = Directory.CreateDirectory(Path.Combine(fixture, "app")).FullName;
        var payload = Path.Combine(original, "app.dat");
        File.WriteAllText(payload, "approved test data");
        var app = new InstalledApp { Key = "CurrentUser|test-fixture", Name = "Test application", Version = "1", Location = original };
        var registration = new[] { app };
        var journal = Path.Combine(fixture, "journal");
        Func<CancellationToken, System.Collections.Generic.IReadOnlyList<InstalledApp>> apps = token => registration;
        var migration = new Win32Migration(journal, fixture, path => { });
        var temp = Directory.CreateDirectory(Path.Combine(fixture, "Temp")).FullName;
        var unsafePlan = Win32MigrationPlan.Create(registration, app.Key, "", temp, CancellationToken.None);
        Expect<IOException>(() => migration.Execute(unsafePlan, apps, CancellationToken.None, null),
            "Temporary cleanup directories must not receive an installation.");
        Require(!Directory.Exists(unsafePlan.Destination) &&
            DirectoryProtection.MigrationBlock(fixture, Path.Combine(temp, "source"), target) != null,
            "Block both source and target in cleanup areas.");
        var conflict = new InstalledApp { Key = "CurrentUser|other-target", Name = "Other", Location = target };
        Expect<IOException>(() => Win32MigrationPlan.Create(new[] { app, conflict }, app.Key, "", target, CancellationToken.None),
            "Reject a destination inside another registered application.");
        File.SetLastWriteTimeUtc(payload, DateTime.UtcNow.AddDays(-12));
        var plan = Win32MigrationPlan.Create(registration, app.Key, "", target, CancellationToken.None);
        var winLock = Path.Combine(Directory.CreateDirectory(journal).FullName, "migration.lock");
        var lockSource = Path.Combine(fixture, "shared-lock.dat");
        File.WriteAllText(lockSource, "shared");
        Require(CreateTestHardLink(winLock, lockSource, IntPtr.Zero), "Create shared lock file.");
        Expect<IOException>(() => migration.Execute(plan, apps, CancellationToken.None, null), "Shared journal lock allowed.");
        Require(File.ReadAllText(lockSource) == "shared" && !Directory.Exists(plan.Destination), "Changed data under unsafe lock.");
        File.Delete(winLock);
        using (LocalDataGuard.AcquireLock(winLock))
        {
            Expect<IOException>(() => Directory.Move(journal, journal + "-renamed"), "Journal was not pinned.");
            Expect<IOException>(() => migration.Execute(plan, apps, CancellationToken.None, null), "Parallel migration allowed.");
        }
        var receipt = migration.Execute(plan, apps, CancellationToken.None, null);
        Require(File.GetAttributes(original).HasFlag(FileAttributes.ReparsePoint) && File.ReadAllText(payload) == "approved test data",
            "Cutover must preserve the opening path and use a junction.");
        var restarted = new Win32Migration(journal, fixture, path => { });
        var journalEntry = Path.Combine(journal, receipt.Id.ToString("N") + ".json");
        WriteDirectoryAds(journalEntry + ":Side", "keep");
        Expect<IOException>(() => restarted.ReadProtectedReceipts(), "Unexpected stream on Win32 receipt was accepted.");
        Expect<IOException>(() => restarted.Rollback(receipt, apps, CancellationToken.None), "Rollback used a multi-stream receipt.");
        Require(restarted.List().Count == 0 && ReadDirectoryAds(journalEntry + ":Side") == "keep", "Invalid receipt remained actionable.");
        DeleteDirectoryAds(journalEntry + ":Side");
        var journalAlias = Path.Combine(fixture, "record-alias.json");
        Require(CreateTestHardLink(journalAlias, journalEntry, IntPtr.Zero), "Create linked journal entry.");
        Expect<IOException>(() => restarted.ReadProtectedReceipts(), "Shared Win32 receipt was accepted.");
        File.Delete(journalAlias);
        var aliasParent = Path.Combine(root, "journal-parent-link");
        MigrationJunction.Create(aliasParent, fixture);
        try
        {
            var redirected = new Win32Migration(Path.Combine(aliasParent, "journal"), fixture, path => { });
            Expect<IOException>(() => redirected.ReadProtectedReceipts(), "History followed a junction ancestor.");
            Expect<IOException>(() => redirected.List(), "UI followed a junction ancestor.");
        }
        finally { Directory.Delete(aliasParent); }
        Console.WriteLine("PASS: HARDEN Win32 receipt reads reject ADS, hard links and redirected parent directories.");
        var saved = restarted.List().Single();
        var active = restarted.History(apps, CancellationToken.None).Single();
        Require(active.Name == app.Name && active.Source == original && active.Destination == receipt.Destination &&
            active.Status == "已迁移" && active.CanRollback && active.CanClean, "Active history must identify both paths and actions.");
        foreach (var incomplete in new InstalledApp[][] { null, new[] { app, null }, new[] { app, new InstalledApp() }, new[] { app, app } })
        {
            Expect<IOException>(() => Win32MigrationPlan.Create(incomplete, app.Key, "", target, CancellationToken.None),
                "Invalid inventory was accepted for a migration preview.");
            var disabled = restarted.History(token => incomplete, CancellationToken.None).Single();
            Require(!disabled.CanRollback && !disabled.CanClean && disabled.Status == "登记已变化",
                "Incomplete installation data enabled migration actions.");
            Expect<IOException>(() => restarted.Rollback(saved, token => incomplete, CancellationToken.None),
                "Incomplete inventory used for rollback.");
        }
        string badHive, badView, badId;
        Require(!Win32MigrationPlan.TrySplitAppKey("CurrentUser|Registry64|", out badHive, out badView, out badId) &&
            !Win32MigrationPlan.TrySplitAppKey("CurrentUser|", out badHive, out badView, out badId), "Empty app ID accepted.");
        Console.WriteLine("PASS: HARDEN null, partial and ambiguous inventory cannot authorize migration actions.");
        var invalid = restarted.History(token => new InstalledApp[0], CancellationToken.None).Single();
        Require(!invalid.CanRollback && !invalid.CanClean, "Missing registration must disable history actions.");
        var lateApproval = restarted.PreviewBackupCleanup(saved, apps, true, CancellationToken.None);
        var oldJournal = File.ReadAllText(journalEntry);
        var altered = oldJournal.Replace("Test application", "Changed title");
        Require(oldJournal != altered, "No stored app name to replace.");
        File.WriteAllText(journalEntry, altered);
        app.Name = "Changed title";
        Expect<IOException>(() => restarted.PreviewBackupCleanup(saved, apps, true, CancellationToken.None),
            "Stale confirmation used for backup preview.");
        Expect<IOException>(() => restarted.CleanBackup(lateApproval, apps, true, CancellationToken.None),
            "Replaced receipt permitted backup cleanup.");
        Expect<IOException>(() => restarted.Rollback(saved, apps, CancellationToken.None), "Stale confirmation used for rollback.");
        File.WriteAllText(journalEntry, oldJournal);
        app.Name = saved.Name;
        bool pinnedForPreview = false;
        restarted.PreviewBackupCleanup(saved, token =>
        {
            Expect<IOException>(() => File.WriteAllText(journalEntry, altered), "Receipt not pinned during registration check.");
            pinnedForPreview = true;
            return registration;
        }, true, CancellationToken.None);
        Require(pinnedForPreview && File.ReadAllText(journalEntry) == oldJournal, "Receipt mutated after confirmation.");
        Console.WriteLine("PASS: HARDEN Win32 confirmation matches the whole receipt and holds its read handle during use.");
        var conflictingMarker = journalEntry + ".restored";
        File.WriteAllText(conflictingMarker, "");
        Require(restarted.History(apps, CancellationToken.None).Single().Status.Contains("冲突") && restarted.List().Count == 0,
            "Outcome marker hid a still present backup.");
        Expect<IOException>(() => restarted.CleanBackup(lateApproval, apps, true, CancellationToken.None),
            "Late terminal marker allowed deletion.");
        Expect<IOException>(() => restarted.Rollback(saved, apps, CancellationToken.None), "Conflicting rollback allowed.");
        Require(Directory.Exists(saved.Backup) && File.Exists(payload), "Conflict changed live data.");
        File.Delete(conflictingMarker);
        var approval = restarted.PreviewBackupCleanup(saved, apps, true, CancellationToken.None);
        foreach (var path in new[] { saved.Backup, saved.CleaningBackup, saved.Destination, Path.Combine(saved.Destination, "child") })
        {
            conflict.Location = path;
            Expect<IOException>(() => restarted.CleanBackup(approval, token => new[] { app, conflict }, true, CancellationToken.None),
                "A late overlapping registration must stop backup cleanup.");
            Expect<IOException>(() => restarted.Rollback(saved, token => new[] { app, conflict }, CancellationToken.None),
                "A late overlapping registration must stop rollback.");
        }
        var fakeCaches = new DevCacheMigration(Path.Combine(fixture, "empty-cache-records"), new MemoryEnvironmentStore());
        bool loadRecords = false;
        Func<DirectoryProtection> policy = () => loadRecords
            ? DirectoryProtection.Read(restarted, fakeCaches, journal) : new DirectoryProtection();
        var cleanupEngine = new CleanupEngine(new DiskScanner(), Path.GetPathRoot(fixture),
            new[] { new CleanupSource("temp", "Mock cleanup", fixture) }, false, protection: policy);
        var candidates = cleanupEngine.Prepare(new[] { "temp" }, CancellationToken.None);
        Require(candidates.Files.Count == 1 && candidates.Files.Single().Path == Path.Combine(saved.Destination, "app.dat"),
            "Without records, reserved backup names must still be protected.");
        loadRecords = true;
        Require(cleanupEngine.Prepare(new[] { "temp" }, CancellationToken.None).Files.Count == 0 &&
            cleanupEngine.DryRun(candidates, candidates.Files, CancellationToken.None).Eligible == 0 &&
            cleanupEngine.Execute(candidates, CancellationToken.None, null, candidates.Files).Deleted == 0 &&
            File.Exists(payload) && File.Exists(Path.Combine(saved.Backup, "app.dat")),
            "Re-read records after preview and preserve both copies.");
        Console.WriteLine("PASS: migration and cleanup share directory exclusions and reject conflicting registrations.");
        var liveFile = Path.Combine(receipt.Destination, "app.dat");
        var oldFile = Path.Combine(receipt.Backup, "app.dat");
        File.Delete(liveFile);
        Expect<IOException>(() => restarted.CleanBackup(approval, apps, true, CancellationToken.None), "Lost live file must protect backup.");
        File.WriteAllText(liveFile, "new test data");
        Expect<IOException>(() => restarted.CleanBackup(approval, apps, true, CancellationToken.None), "Changed live file must protect backup.");
        var changedLive = restarted.History(apps, CancellationToken.None).Single();
        Require(changedLive.CanRollback && !changedLive.CanClean && File.ReadAllText(payload) == "new test data" &&
            File.ReadAllText(oldFile) == "approved test data", "A changed destination only permits recovery.");
        File.Delete(oldFile);
        Require(!restarted.History(apps, CancellationToken.None).Single().CanRollback, "Empty backup cannot roll back.");
        Expect<IOException>(() => restarted.Rollback(saved, apps, CancellationToken.None), "Missing backup content.");
        File.WriteAllText(oldFile, "modified test data");
        Expect<IOException>(() => restarted.Rollback(saved, apps, CancellationToken.None), "Changed backup content.");
        File.WriteAllText(oldFile, "approved test data");
        app.Version = "2";
        Expect<IOException>(() => restarted.Rollback(saved, apps, CancellationToken.None), "Changed version.");
        app.Version = "1";
        var otherApp = new InstalledApp { Key = "CurrentUser|other", Location = original };
        Expect<IOException>(() => restarted.Rollback(saved, token => new[] { app, otherApp }, CancellationToken.None), "Shared registration.");
        Require(File.ReadAllText(payload) == "new test data", "Blocked rollbacks must leave live path alone.");
        restarted.Rollback(saved, apps, CancellationToken.None);
        Require(!File.GetAttributes(original).HasFlag(FileAttributes.ReparsePoint) && File.ReadAllText(payload) == "approved test data" &&
            File.ReadAllText(Path.Combine(receipt.Destination, "app.dat")) == "new test data",
            "Rollback must recover the original directory and retain newer destination data.");
        Require(!Directory.EnumerateFileSystemEntries(fixture, ".DiskDesk-*-link").Any(),
            "Manual rollback must remove its parked junction.");
        restarted.Rollback(saved, apps, CancellationToken.None);

        var fallback = Directory.CreateDirectory(Path.Combine(fixture, "fail-target")).FullName;
        var failingPlan = Win32MigrationPlan.Create(registration, app.Key, "", fallback, CancellationToken.None);
        var failing = new Win32Migration(journal, fixture, path => { }, () => { throw new IOException("fixture switch failure"); });
        Expect<IOException>(() => failing.Execute(failingPlan, apps, CancellationToken.None, null), "An error after the first rename must be reported.");
        Require(!File.GetAttributes(original).HasFlag(FileAttributes.ReparsePoint) && File.ReadAllText(payload) == "approved test data",
            "Cutover failure must automatically restore the original path.");
        Require(!Directory.EnumerateFileSystemEntries(fixture, ".DiskDesk-*-link").Any(),
            "Automatic rollback must remove the parked junction.");

        var collisionTarget = Directory.CreateDirectory(Path.Combine(fixture, "collision-target")).FullName;
        var collisionPlan = Win32MigrationPlan.Create(registration, app.Key, "", collisionTarget, CancellationToken.None);
        var collision = new Win32Migration(journal, fixture, path => { }, () =>
        {
            Directory.CreateDirectory(original);
            File.WriteAllText(Path.Combine(original, "outside.dat"), "replacement fixture");
            throw new IOException("fixture source replacement");
        });
        Expect<IOException>(() => collision.Execute(collisionPlan, apps, CancellationToken.None, null),
            "Cutover must report when an outside directory blocks rollback.");
        var interrupted = restarted.List().Single();
        Require(File.ReadAllText(Path.Combine(original, "outside.dat")) == "replacement fixture" &&
            File.ReadAllText(Path.Combine(interrupted.Backup, "app.dat")) == "approved test data",
            "Interrupted rollback must preserve both the outside directory and the original backup.");
        File.Delete(Path.Combine(original, "outside.dat"));
        Directory.Delete(original);
        restarted.Rollback(interrupted, apps, CancellationToken.None);
        Require(File.ReadAllText(payload) == "approved test data", "A new process must be able to resume an interrupted rollback.");

        var changedTarget = Directory.CreateDirectory(Path.Combine(fixture, "changed-target")).FullName;
        var changedPlan = Win32MigrationPlan.Create(registration, app.Key, "", changedTarget, CancellationToken.None);
        var changedDuringSwitch = new Win32Migration(journal, fixture, path => { }, () =>
            File.WriteAllText(Path.Combine(changedPlan.Destination, "app.dat"), "changed after copying"));
        Expect<IOException>(() => changedDuringSwitch.Execute(changedPlan, apps, CancellationToken.None, null),
            "A changed target must not become the active installation.");
        Require(File.ReadAllText(payload) == "approved test data" && !File.GetAttributes(original).HasFlag(FileAttributes.ReparsePoint),
            "A changed target must restore the original source directory.");

        var cancelledTarget = Directory.CreateDirectory(Path.Combine(fixture, "cancel-target")).FullName;
        var cancelledPlan = Win32MigrationPlan.Create(registration, app.Key, "", cancelledTarget, CancellationToken.None);
        Expect<OperationCanceledException>(() => migration.Execute(cancelledPlan, apps, new CancellationToken(true), null),
            "Cancellation before cutover must leave the installation alone.");
        Require(!Directory.Exists(cancelledPlan.Destination), "An already cancelled migration must not publish a target.");
        var blocked = new Win32Migration(journal, fixture, path => { throw new IOException("fixture software in use"); });
        Expect<IOException>(() => blocked.Execute(cancelledPlan, apps, CancellationToken.None, null), "Running software must prevent cutover.");
        Require(!Directory.Exists(cancelledPlan.Destination), "An occupied installation must not be published.");
        using (var stop = new CancellationTokenSource())
        {
            Expect<OperationCanceledException>(() => migration.Execute(cancelledPlan, apps, stop.Token, message =>
            {
                if (Directory.EnumerateFileSystemEntries(fixture, ".DiskDesk-*-link").Any()) stop.Cancel();
            }), "Cancellation after junction creation must interrupt cutover.");
        }
        using (var stop = new CancellationTokenSource())
        {
            var stopTarget = Directory.CreateDirectory(Path.Combine(fixture, "cancel-after-rename")).FullName;
            var stopPlan = Win32MigrationPlan.Create(registration, app.Key, "", stopTarget, CancellationToken.None);
            var stopping = new Win32Migration(journal, fixture, path => { }, () => stop.Cancel());
            Expect<OperationCanceledException>(() => stopping.Execute(stopPlan, apps, stop.Token, null),
                "Cancellation after the first rename must roll back cutover.");
        }
        Require(!Directory.EnumerateFileSystemEntries(fixture, ".DiskDesk-*-link").Any() &&
            File.ReadAllText(payload) == "approved test data", "Late cancellation must restore the original and remove only its link.");

        Require(!Directory.Exists(cancelledPlan.Destination) && Directory.GetDirectories(cancelledTarget, ".DiskDesk-*-pending").Length == 1,
            "Late cancellation must park only the verified copy.");
        var retryPlan = Win32MigrationPlan.Create(registration, app.Key, "", cancelledTarget, CancellationToken.None);
        var retried = migration.Execute(retryPlan, apps, CancellationToken.None, null);
        migration.Rollback(retried, apps, CancellationToken.None);
        Console.WriteLine("PASS: live loss, backup integrity, registration drift and late cancellation retry.");
        var lostTarget = Directory.CreateDirectory(Path.Combine(fixture, "lost-target")).FullName;
        var lostPlan = Win32MigrationPlan.Create(registration, app.Key, "", lostTarget, CancellationToken.None);
        var lost = migration.Execute(lostPlan, apps, CancellationToken.None, null);
        File.Delete(Path.Combine(lost.Destination, "app.dat"));
        Directory.Delete(lost.Destination);
        var recoverable = restarted.History(apps, CancellationToken.None).Single(record => record.Id == lost.Id);
        Require(recoverable.Status == "目标目录缺失" && recoverable.CanRollback && !recoverable.CanClean,
            "A missing destination must preserve rollback and block cleanup.");
        restarted.Rollback(recoverable, apps, CancellationToken.None);
        Require(File.ReadAllText(payload) == "approved test data" && !Directory.Exists(lost.Destination) &&
            !Directory.EnumerateFileSystemEntries(fixture, ".DiskDesk-*-link").Any(),
            "Rollback must remove a dangling junction without recreating its destination.");

        // Reproduce the pre-fix on-disk layout: parked link and restored directory, no outcome marker.
        var legacyTarget = Directory.CreateDirectory(Path.Combine(fixture, "legacy-target")).FullName;
        var oldPlan = Win32MigrationPlan.Create(registration, app.Key, "", legacyTarget, CancellationToken.None);
        var oldReceipt = migration.Execute(oldPlan, apps, CancellationToken.None, null);
        CopyObject.RenameOwnedDirectory(original, oldReceipt.ParkedLink, oldReceipt.LinkKey, oldReceipt.Destination);
        CopyObject.RenameOwnedDirectory(oldReceipt.Backup, original, oldReceipt.SourceKey);
        var cleanupTarget = Directory.CreateDirectory(Path.Combine(fixture, "cleanup-target")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(original, "details")).FullName;
        File.WriteAllBytes(Path.Combine(nested, "allocated.dat"), new byte[64 * 1024]);
        var cleanupPlan = Win32MigrationPlan.Create(registration, app.Key, "", cleanupTarget, CancellationToken.None);
        var toClean = migration.Execute(cleanupPlan, apps, CancellationToken.None, null);
        var outside = Path.Combine(fixture, "outside.dat");
        File.WriteAllText(outside, "keep outside");
        Expect<InvalidOperationException>(() => migration.PreviewBackupCleanup(toClean, apps, false, CancellationToken.None),
            "Usability confirmation must precede backup preview.");
        var preview = migration.PreviewBackupCleanup(toClean, apps, true, CancellationToken.None);
        Require(preview.FileCount == 2 && preview.AllocatedBytes >= 65536 &&
            preview.Entries.Any(entry => entry.Relative == @"details\allocated.dat"),
            "The backup preview must report the exact files and their allocated size.");
        var backupFile = Path.Combine(toClean.Backup, "app.dat");
        Expect<InvalidOperationException>(() => migration.CleanBackup(preview, apps, false, CancellationToken.None),
            "Cleanup must require a separate deletion confirmation.");
        var createdLater = Path.Combine(toClean.Backup, "extra.dat");
        File.WriteAllText(createdLater, "created after preview");
        Expect<IOException>(() => migration.CleanBackup(preview, apps, true, CancellationToken.None),
            "A stale preview must be rejected before retiring the backup.");
        Require(File.Exists(backupFile) && File.Exists(createdLater), "Rejecting stale scope must leave the backup intact.");
        File.Delete(createdLater);
        var staleCopy = migration.PreviewBackupCleanup(toClean, apps, true, CancellationToken.None);
        var originalWrite = File.GetLastWriteTimeUtc(backupFile);
        File.WriteAllText(backupFile, "modified test data");
        File.SetLastWriteTimeUtc(backupFile, originalWrite);
        Expect<IOException>(() => migration.CleanBackup(staleCopy, apps, true, CancellationToken.None),
            "Even a same-size file edit with the original timestamp must invalidate the approval.");
        Require(File.ReadAllText(backupFile) == "modified test data", "A file edited since preview must be preserved.");
        File.WriteAllText(backupFile, "approved test data");
        var junction = Path.Combine(toClean.Backup, "unexpected-link");
        MigrationJunction.Create(junction, toClean.Destination);
        Expect<IOException>(() => migration.PreviewBackupCleanup(toClean, apps, true, CancellationToken.None),
            "The preview must refuse a junction in the backup tree.");
        Directory.Delete(junction);
        var beforeReplacement = migration.PreviewBackupCleanup(toClean, apps, true, CancellationToken.None);
        Directory.Move(toClean.Destination, toClean.Destination + "-old");
        Directory.CreateDirectory(toClean.Destination);
        var replaced = restarted.History(apps, CancellationToken.None).Single(record => record.Id == toClean.Id);
        Require(replaced.Status == "目标目录异常" && replaced.CanRollback && !replaced.CanClean,
            "Replacement destination must not block recovery from an intact backup.");
        Expect<IOException>(() => migration.CleanBackup(beforeReplacement, apps, true, CancellationToken.None),
            "A different active destination must never authorize deleting the only original.");
        Require(File.Exists(backupFile), "Changing the active destination must preserve the backup.");
        Directory.Delete(toClean.Destination);
        Directory.Move(toClean.Destination + "-old", toClean.Destination);
        using (var cancel = new CancellationTokenSource())
        {
            var pendingApproval = migration.PreviewBackupCleanup(toClean, apps, true, CancellationToken.None);
            try
            {
                CopyObject.TestAttributeOverride = name =>
                {
                    if (name.StartsWith(toClean.CleaningBackup + "\\", StringComparison.OrdinalIgnoreCase))
                        cancel.Cancel();
                    return null;
                };
                var stoppedBeforeDelete = migration.CleanBackup(pendingApproval, apps, true, cancel.Token);
                Require(cancel.IsCancellationRequested && !stoppedBeforeDelete.Completed &&
                    stoppedBeforeDelete.DeletedFiles == 0 && stoppedBeforeDelete.DeletedDirectories == 0 &&
                    stoppedBeforeDelete.RemainingFolder == toClean.Backup && File.Exists(backupFile) &&
                    File.Exists(Path.Combine(toClean.Backup, @"details\allocated.dat")) && !Directory.Exists(toClean.CleaningBackup),
                    "Cancellation inside backup handle verification must preserve the first file and restore the backup.");
            }
            finally { CopyObject.TestAttributeOverride = null; }
        }
        Console.WriteLine("PASS: HARDEN backup cancellation in final identity check preserves and restores the entire backup.");
        var ready = migration.PreviewBackupCleanup(toClean, apps, true, CancellationToken.None);
        var cleanup = migration.CleanBackup(ready, apps, true, CancellationToken.None);
        Require(cleanup.Completed && cleanup.DeletedFiles == 2 && !Directory.Exists(toClean.Backup) &&
            File.ReadAllText(payload) == "approved test data" && File.ReadAllText(outside) == "keep outside" &&
            File.Exists(Path.Combine(toClean.Destination, @"details\allocated.dat")),
            "Confirmed cleanup must remove only the backup and must not alter the active destination.");
        Require(!migration.List().Any(record => record.Id == toClean.Id), "A removed backup must no longer appear as restorable.");
        var history = new Win32Migration(journal, fixture, path => { }).History(apps, CancellationToken.None);
        var restored = history.Single(record => record.Id == saved.Id);
        var cleaned = history.Single(record => record.Id == toClean.Id);
        Require(restored.Status == "已回滚" && !restored.CanRollback && !restored.CanClean &&
            cleaned.Status == "副本已清理" && !cleaned.CanRollback && !cleaned.CanClean &&
            restored.Destination != cleaned.Destination, "Repeated migrations must have distinct persistent outcomes.");
        Require(restarted.History(apps, CancellationToken.None).Single(record => record.Id == oldReceipt.Id).Status == "已回滚",
            "A legacy rollback must remain identifiable after migrating the same app again.");
        Expect<IOException>(() => CopyObject.RemoveOwnedJunction(oldReceipt.ParkedLink, saved.LinkKey, oldReceipt.Destination),
            "A different link identity must prevent removal.");
        Expect<IOException>(() => CopyObject.RemoveOwnedJunction(oldReceipt.ParkedLink, oldReceipt.LinkKey, saved.Destination),
            "A different junction target must prevent removal.");
        Require(CopyObject.ReadJunctionKey(oldReceipt.ParkedLink, oldReceipt.Destination) == oldReceipt.LinkKey,
            "Rejected junction removal must leave the original link intact.");
        CopyObject.RemoveOwnedJunction(oldReceipt.ParkedLink, oldReceipt.LinkKey, oldReceipt.Destination);
        Console.WriteLine("PASS: parked link ownership, rollback after destination loss, replacement and late cancellation.");
        File.Delete(Path.Combine(journal, toClean.Id.ToString("N") + ".json.cleaned"));
        var legacy = restarted.History(apps, CancellationToken.None).Single(record => record.Id == toClean.Id);
        Require(legacy.Status == "副本缺失" && !legacy.CanRollback && !legacy.CanClean, "Missing legacy backup must not imply confirmed cleanup.");
        Expect<IOException>(() => migration.Rollback(toClean, apps, CancellationToken.None), "A cleaned backup cannot be restored.");

        var pendingSource = Directory.CreateDirectory(Path.Combine(fixture, "pending-app")).FullName;
        var pendingTarget = Directory.CreateDirectory(Path.Combine(fixture, "pending-target")).FullName;
        File.WriteAllText(Path.Combine(pendingSource, "remove-this-approved-payload-first.dat"), "approved");
        File.WriteAllText(Path.Combine(pendingSource, "lock.dat"), "locked fixture");
        var pendingApp = new InstalledApp { Key = "CurrentUser|pending-fixture", Name = "Pending fixture", Location = pendingSource };
        Func<CancellationToken, System.Collections.Generic.IReadOnlyList<InstalledApp>> pendingApps = token => new[] { pendingApp };
        var pendingPlan = Win32MigrationPlan.Create(pendingApps(CancellationToken.None), pendingApp.Key, "", pendingTarget, CancellationToken.None);
        var pending = migration.Execute(pendingPlan, pendingApps, CancellationToken.None, null);
        CopyObject.RenameOwnedDirectory(pending.Backup, pending.CleaningBackup, pending.SourceKey);
        Win32BackupCleanupResult stopped;
        using (File.Open(Path.Combine(pending.CleaningBackup, "lock.dat"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var pendingPreview = migration.PreviewBackupCleanup(pending, pendingApps, true, CancellationToken.None);
            stopped = migration.CleanBackup(pendingPreview, pendingApps, true, CancellationToken.None);
        }
        Require(!stopped.Completed && stopped.DeletedFiles == 1 && !Directory.Exists(pending.Backup) &&
            File.Exists(Path.Combine(stopped.RemainingFolder, "lock.dat")), "A partial cleanup must preserve locked files and retire the rollback backup.");
        var interruptedCleanup = restarted.List().Single(record => record.Id == pending.Id);
        Require(interruptedCleanup.CleanupStarted, "Incomplete cleanup must remain recoverable as cleanup after restarting.");
        var partial = restarted.History(pendingApps, CancellationToken.None).Single(record => record.Id == pending.Id);
        Require(partial.Status == "清理未完成" && !partial.CanRollback && partial.CanClean, "Interrupted cleanup must allow only cleanup.");
        Expect<IOException>(() => restarted.Rollback(interruptedCleanup, pendingApps, CancellationToken.None),
            "Rolling back from a partially deleted backup must be blocked.");
        var resume = restarted.PreviewBackupCleanup(interruptedCleanup, pendingApps, true, CancellationToken.None);
        Require(resume.FileCount == 1 && restarted.CleanBackup(resume, pendingApps, true, CancellationToken.None).Completed &&
            File.ReadAllText(Path.Combine(pendingSource, "lock.dat")) == "locked fixture",
            "Retry must preview and delete only the remaining backup files and preserve the live app.");
        Require(restarted.History(pendingApps, CancellationToken.None).Single(record => record.Id == pending.Id).Status == "副本已清理",
            "A successful retry must finalize history.");
        Console.WriteLine("PASS: Win32 history, registration checks, repeated migrations, rollback, legacy records, interrupted and completed cleanup.");
        Console.WriteLine("PASS: actual Win32 migration of fixture files, persisted rollback, post-rename failure recovery, and cancellation.");
        Console.WriteLine("PASS: separate backup cleanup confirmations, preview size, stale/new data and junction protection, and verified deletion.");
        Win32BackupAdsChecks(fixture);
    }

    private static void Win32BackupAdsChecks(string fixture)
    {
        var adsRoot = Directory.CreateDirectory(Path.Combine(fixture, "win32-ads-check")).FullName;
        var adsJournal = Directory.CreateDirectory(Path.Combine(adsRoot, "journal")).FullName;
        var adsSource = Directory.CreateDirectory(Path.Combine(adsRoot, "source-app")).FullName;
        var adsTarget = Directory.CreateDirectory(Path.Combine(adsRoot, "target")).FullName;
        var emptySub = Directory.CreateDirectory(Path.Combine(adsSource, "empty-subdirectory")).FullName;
        var payload = Path.Combine(adsSource, "payload.dat");
        File.WriteAllText(payload, "win32 ads payload");

        var app = new InstalledApp { Key = "CurrentUser|win32-ads", Name = "ADS Fixture", Location = adsSource };
        Func<CancellationToken, System.Collections.Generic.IReadOnlyList<InstalledApp>> apps = token => new[] { app };
        var migration = new Win32Migration(adsJournal, adsRoot, path => { });
        var plan = Win32MigrationPlan.Create(apps(CancellationToken.None), app.Key, "", adsTarget, CancellationToken.None);
        var receipt = migration.Execute(plan, apps, CancellationToken.None, null);
        var backupEmptySub = Path.Combine(receipt.Backup, "empty-subdirectory");

        // 1. Directory ADS on backup root must block preview and preserve ADS byte-for-byte.
        var rootAds = receipt.Backup + ":FixtureAds";
        WriteDirectoryAds(rootAds, "root-ads-payload");
        Expect<IOException>(() => migration.PreviewBackupCleanup(receipt, apps, true, CancellationToken.None),
            "PreviewBackupCleanup must reject named ADS on backup root directory.");
        Require(ReadDirectoryAds(rootAds) == "root-ads-payload" && Directory.Exists(receipt.Backup),
            "Rejected root directory ADS must remain intact.");
        DeleteDirectoryAds(rootAds);

        // 2. Directory ADS on an empty subdirectory inside backup must block preview and preserve ADS byte-for-byte.
        var subAds = backupEmptySub + ":FixtureAds";
        WriteDirectoryAds(subAds, "subdir-ads-payload");
        Expect<IOException>(() => migration.PreviewBackupCleanup(receipt, apps, true, CancellationToken.None),
            "PreviewBackupCleanup must reject named ADS on empty subdirectory in backup.");
        Require(ReadDirectoryAds(subAds) == "subdir-ads-payload" && Directory.Exists(backupEmptySub),
            "Rejected subdirectory ADS must remain intact.");
        DeleteDirectoryAds(subAds);

        // 3. Post-preview late ADS on backup directory must block CleanBackup and preserve ADS byte-for-byte.
        var cleanPreview = migration.PreviewBackupCleanup(receipt, apps, true, CancellationToken.None);
        WriteDirectoryAds(subAds, "late-ads-payload");
        Expect<IOException>(() => migration.CleanBackup(cleanPreview, apps, true, CancellationToken.None),
            "Post-preview directory ADS must block CleanBackup.");
        Require(ReadDirectoryAds(subAds) == "late-ads-payload" && Directory.Exists(backupEmptySub),
            "Post-preview directory ADS must preserve directory and ADS.");
        DeleteDirectoryAds(subAds);
        var lateRootPreview = migration.PreviewBackupCleanup(receipt, apps, true, CancellationToken.None);
        WriteDirectoryAds(rootAds, "late-root-ads");
        Expect<IOException>(() => migration.CleanBackup(lateRootPreview, apps, true, CancellationToken.None),
            "Post-preview root directory ADS must block CleanBackup.");
        Require(ReadDirectoryAds(rootAds) == "late-root-ads" && Directory.Exists(receipt.Backup),
            "Post-preview root directory ADS must preserve backup root and ADS.");
        DeleteDirectoryAds(rootAds);

        var replacedDirectoryPreview = migration.PreviewBackupCleanup(receipt, apps, true, CancellationToken.None);
        string activeEmpty = Path.Combine(receipt.Destination, "empty-subdirectory");
        bool exchanged = false;
        try
        {
            CopyObject.TestAttributeOverride = current =>
            {
                if (!exchanged && current == receipt.CleaningBackup)
                {
                    Directory.Move(activeEmpty, activeEmpty + "-retained");
                    Directory.CreateDirectory(activeEmpty);
                    exchanged = true;
                }
                return null;
            };
            var blocked = migration.CleanBackup(replacedDirectoryPreview, apps, true, CancellationToken.None);
            Require(exchanged && !blocked.Completed && blocked.DeletedFiles == 0 && blocked.DeletedDirectories == 0 &&
                Directory.Exists(backupEmptySub) && Directory.Exists(activeEmpty + "-retained"),
                "Replacing the live empty directory allowed the corresponding backup to be deleted.");
        }
        finally
        {
            CopyObject.TestAttributeOverride = null;
            if (exchanged)
            {
                Directory.Delete(activeEmpty);
                Directory.Move(activeEmpty + "-retained", activeEmpty);
            }
        }
        Console.WriteLine("PASS: HARDEN backup cleanup pins the live counterpart, including empty directories.");
        var finalPreview = migration.PreviewBackupCleanup(receipt, apps, true, CancellationToken.None);
        Require(migration.CleanBackup(finalPreview, apps, true, CancellationToken.None).Completed && !Directory.Exists(receipt.Backup),
            "Backup without ADS should clean up normally.");
        Console.WriteLine("PASS: Win32 backup cleanup blocks directory ADS on root, empty subdir, and post-preview changes.");
    }

    private static void WriteDirectoryAds(string streamPath, string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        using (var handle = CreateStreamFile(@"\\?\" + streamPath, 0x40000000U, 0, IntPtr.Zero, 4, 0x02000000U, IntPtr.Zero))
        {
            if (handle.IsInvalid) throw new IOException("Unable to create ADS: " + streamPath);
            using (var fs = new FileStream(handle, FileAccess.Write, 1024, false))
                fs.Write(bytes, 0, bytes.Length);
        }
    }

    private static string ReadDirectoryAds(string streamPath)
    {
        using (var handle = CreateStreamFile(@"\\?\" + streamPath, 0x80000000U, 7, IntPtr.Zero, 3, 0x02000000U, IntPtr.Zero))
        {
            if (handle.IsInvalid) throw new IOException("Unable to open ADS: " + streamPath);
            using (var fs = new FileStream(handle, FileAccess.Read, 1024, false))
            using (var sr = new StreamReader(fs, System.Text.Encoding.UTF8))
                return sr.ReadToEnd();
        }
    }

    private static void DeleteDirectoryAds(string streamPath)
    {
        if (!DeleteStreamFile(@"\\?\" + streamPath))
            throw new IOException("Unable to delete ADS: " + streamPath);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateStreamFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "DeleteFileW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteStreamFile(string path);

    private static void GeneralPartitionChecks()
    {
        var disk = new LayoutDisk
        {
            Number = 1, Identity = "disk-fixture", DevicePath = @"\\?\SCSI#device-fixture", Bytes = 500 * MiB, Style = 2, LargestFree = 100 * MiB,
            Partitions = { new LayoutPartition { Identity = "already", Offset = MiB, Bytes = 100 * MiB } }
        };
        var gap = PartitionGap.Options(new[] { disk }).Single();
        Require(gap.Offset == 101 * MiB && gap.Capacity == 100 * MiB, "A creation target must be aligned and bounded by the reported free extent.");
        disk.Partitions[0].Letter = "F:";
        disk.Partitions[0].AccessPaths = new[] { @"F:\", @"h:\", @"C:\mount\folder" };
        var available = PartitionCommands.AvailableLetters(new[] { disk }, new[] { @"D:\", @"e:\" });
        Require(!available.Intersect(new[] { 'D', 'E', 'F', 'H' }).Any() && available.Contains('G'),
            "Mounted drive or secondary access path was offered as a free letter.");
        Require(!PartitionCommands.AvailableLetters(new[] { disk, null }, new string[0]).Any() &&
            !PartitionCommands.AvailableLetters(new[] { disk }, null).Any() && !PartitionGap.Options(null).Any(),
            "Missing inventory supplied a writable option.");
        Expect<InvalidOperationException>(() => PartitionCommands.CheckLetter('G', null), "Missing letter inventory accepted.");
        var plan = NewDataPartitionPlan.Create(gap, 80 * MiB, 'G', new[] { 'G' });
        Expect<InvalidOperationException>(() => plan.Verify(new[] { disk, disk }, new[] { 'G' }), "Duplicate disk number verified.");
        Console.WriteLine("PASS: HARDEN secondary mounted drive letters, missing inventory and duplicate disk numbers.");
        plan.Verify(new[] { disk }, new[] { 'G' });
        Expect<InvalidOperationException>(() => plan.Verify(new[] { disk }, new[] { 'H' }), "A newly occupied letter must invalidate creation.");
        disk.Partitions.Add(new LayoutPartition { Identity = "new", Offset = 130 * MiB, Bytes = 50 * MiB });
        Expect<InvalidOperationException>(() => plan.Verify(new[] { disk }, new[] { 'G' }), "Never create a partition over changed allocation.");
        disk.Partitions.RemoveAt(1);
        Expect<InvalidOperationException>(() => NewDataPartitionPlan.Create(gap, 101 * MiB, 'G', new[] { 'G' }), "A size beyond the chosen extent must be rejected.");
        var partition = new PartitionResizeState
        {
            DiskNumber = 1, PartitionNumber = 2, DiskId = "disk-fixture", DevicePath = @"\\?\SCSI#device-fixture", PartitionId = "{72db293b-7b20-4449-8ec0-29852655a498}", Letter = "F:",
            Offset = MiB, Bytes = 100 * MiB, Eligible = true, Unencrypted = true, HasPaging = false
        };
        var letter = ChangeDriveLetterPlan.Create(partition, 'G', new[] { 'G' });
        letter.Verify(partition, new[] { 'G' });
        partition.Boot = true;
        Expect<InvalidOperationException>(() => letter.Verify(partition, new[] { 'G' }), "Boot volumes must keep their drive letters.");
        partition.Boot = false;
        partition.HasPaging = true;
        Expect<InvalidOperationException>(() => letter.Verify(partition, new[] { 'G' }), "Do not change the letter of a data volume with a pagefile.");
        VerifyPartitionCommands(plan, letter);
        Console.WriteLine("PASS: general partition plans bind disk identities, reject changed allocations, and protect boot/paging drive letters.");
    }

    private static void VerifyPartitionCommands(NewDataPartitionPlan create, ChangeDriveLetterPlan change)
    {
        const string fakeStorage = @"
$script:steps = @()
$script:letterChecks = 0
$script:mode = $scenario
$script:diskFixture = [pscustomobject]@{ Number=1; Path='\\?\SCSI#device-fixture'; UniqueId='disk-fixture'; PartitionStyle='GPT'; Size=500MB; LargestFreeExtent=100MB; NumberOfPartitions=1; IsReadOnly=$false; IsOffline=$false; IsClustered=$false }
if ($script:mode -eq 'disk-unknown') { $script:diskFixture.IsReadOnly=$null }
$script:existing = [pscustomobject]@{ Guid='{72db293b-7b20-4449-8ec0-29852655a498}'; DiskId='\\?\SCSI#device-fixture'; Offset=1MB; Size=100MB; DriveLetter='F';
    GptType='{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}'; TransitionState=1; DiskNumber=1; PartitionNumber=2;
    IsBoot=$false; IsSystem=$false; IsHidden=$false; IsReadOnly=$false; IsOffline=$false; IsShadowCopy=$false; IsDAX=$false }
if ($script:mode -eq 'partition-unknown') { $script:existing.IsSystem=$null }
if ($script:mode -eq 'partition-renumbered') { $script:existing.PartitionNumber=8 }
if ($script:mode -eq 'prior-missing-offset') { $script:existing.Offset=$null }
$script:fresh = $null
$script:currentVolume = $null
function Get-Disk { param($UniqueId) if ($UniqueId -ne 'disk-fixture') { throw 'Unexpected disk' }; $script:diskFixture }
function Get-PSDrive {
    param($PSProvider)
    $script:letterChecks++
    if ($script:mode -eq 'occupied' -or ($script:mode -eq 'late-letter' -and $script:letterChecks -gt 1)) { [pscustomobject]@{Name='G'} }
}
function Get-Partition {
    param($DiskNumber, $PartitionNumber, $ErrorAction)
    if ($script:mode -eq 'overlap' -and $null -ne $DiskNumber) {
        [pscustomobject]@{ Guid='unexpected'; Offset=150MB; Size=50MB; DriveLetter='X' }
    }
    $script:existing
    if ($null -ne $script:fresh) { $script:fresh }
}
function New-Partition {
    param($InputObject, $Offset, $Alignment, $Size, $GptType, $DriveLetter)
    if ($InputObject -ne $script:diskFixture -or $Offset -ne 101MB -or $Alignment -ne 1MB -or $Size -ne 80MB -or $DriveLetter -ne 'G') {
        throw 'Incorrect new-partition parameters'
    }
    $script:steps += 'create'
    if ($script:mode -eq 'create-error') { throw 'create failed after submission' }
    $script:fresh = [pscustomobject]@{ Guid='{32580d0a-702e-4b52-bb29-6dd8b737fb2b}'; DiskId='\\?\SCSI#device-fixture'; Offset=$Offset; Size=$Size; GptType=$GptType; DriveLetter='G';
        DiskNumber=1; PartitionNumber=3; TransitionState=1; IsBoot=$false; IsSystem=$false; IsHidden=$false;
        IsReadOnly=$false; IsOffline=$false; IsShadowCopy=$false; IsDAX=$false }
    if ($script:mode -eq 'hidden-new') { $script:fresh.IsHidden=$true }
    if ($script:mode -eq 'reuse-guid') { $script:fresh.Guid=$script:existing.Guid.Trim('{}') }
    $script:currentVolume = [pscustomobject]@{ DriveLetter='G'; FileSystem=''; FileSystemType='Unknown' }
    if ($script:mode -eq 'already-formatted') { $script:currentVolume.FileSystem = 'NTFS' }
    if ($script:mode -eq 'missing-volume-info') { $script:currentVolume.FileSystemType = $null }
    $script:fresh
}
function Get-Volume {
    param($Partition)
    if ($Partition.Guid -ne '{32580d0a-702e-4b52-bb29-6dd8b737fb2b}') { throw 'Queried an existing volume' }
    if ($script:mode -eq 'query-error' -and $script:currentVolume.FileSystem -eq 'NTFS') { throw 'query failed' }
    $script:currentVolume
}
function Format-Volume {
    [CmdletBinding(SupportsShouldProcess=$true)]
    param($InputObject, $FileSystem, $NewFileSystemLabel)
    if ($InputObject -ne $script:currentVolume -or $InputObject.FileSystem -ne '' -or $InputObject.DriveLetter -ne 'G' -or
        $FileSystem -ne 'NTFS' -or $NewFileSystemLabel -ne 'Data') {
        throw 'Formatting was not limited to the expected new raw volume'
    }
    $script:steps += 'format'
    if ($script:mode -eq 'format-error') { throw 'format error' }
    $script:currentVolume.FileSystem = 'NTFS'
}
function Get-CimInstance {
    param($Namespace, $ClassName)
    if ($script:mode -eq 'paging' -and $ClassName -eq 'Win32_PageFileUsage') { [pscustomobject]@{Name='F:\pagefile.sys'} }
    if ($ClassName -eq 'Win32_PageFileSetting') {
        if ($script:mode -eq 'auto-paging') { [pscustomobject]@{Name='?:\pagefile.sys'} }
        if ($script:mode -eq 'other-paging') { [pscustomobject]@{Name='D:\pagefile.sys'} }
        if ($script:mode -eq 'slash-paging') { [pscustomobject]@{Name='f:/pagefile.sys'} }
    }
    if ($ClassName -eq 'Win32_EncryptableVolume') { [pscustomobject]@{DriveLetter='F:'} }
}
function Invoke-CimMethod {
    param($InputObject, $MethodName, $Arguments)
    if ($MethodName -ne 'GetConversionStatus' -or $InputObject.DriveLetter -ne 'F:') { throw 'Unexpected encryption query' }
    if ($script:mode -eq 'late-offset') { $script:existing.Offset=5MB }
    if ($script:mode -eq 'malformed-encryption') { [pscustomobject]@{ ReturnValue=$false; ConversionStatus=$false }; return }
    if ($script:mode -eq 'duplicate-encryption') { [pscustomobject]@{ ReturnValue=0; ConversionStatus=0 } }
    [pscustomobject]@{ReturnValue=[uint32]0; ConversionStatus=[uint32]($script:mode -eq 'encrypted')}
}
function Set-Partition {
    [CmdletBinding(SupportsShouldProcess=$true)]
    param($InputObject, $NewDriveLetter)
    if ($InputObject -ne $script:existing -or $InputObject.DriveLetter -ne 'F' -or $NewDriveLetter -ne 'G') {
        throw 'Letter operation did not receive the approved partition'
    }
    $script:steps += 'change'
    $InputObject.DriveLetter = $NewDriveLetter
    if ($script:mode -eq 'wrong-post') { $InputObject.Size=1MB }
}
";
        var creating = PartitionCommands.CreationParameters(create);
        var changing = PartitionCommands.LetterParameters(change);
        var errors = CheckPartitionScripts(fakeStorage, PartitionCommands.CreationScript, creating,
            new Dictionary<string, string>
            {
                { "normal", "ok:create,format" }, { "overlap", "blocked:" }, { "already-formatted", "blocked:create" },
                { "occupied", "blocked:" }, { "disk-unknown", "blocked:" }, { "hidden-new", "blocked:create" },
                { "prior-missing-offset", "blocked:" }, { "missing-volume-info", "blocked:create" },
                { "reuse-guid", "blocked:create" }, { "create-error", "blocked:create" },
                { "format-error", "blocked:create,format" }, { "query-error", "blocked:create,format" },
                { "retry-normal", "ok:create,format" }
            });
        Require(PartitionCommands.InterpretCreateFailure('G', errors["reuse-guid"]).Stage == PartitionCreateStage.Unconfirmed &&
            errors["reuse-guid"].Contains("无法核对 Windows 新建的分区"),
            "GUID reuse in a different spelling must stop before the volume query.");
        Console.WriteLine("PASS: HARDEN creation rejects missing extents, reused partition IDs and absent volume metadata.");
        var notCreated = PartitionCommands.InterpretCreateFailure('G', "所选区域已不满足新建分区条件。", false);
        foreach (var broken in new[] { "", "échec", "[DISKDESK_STAGE:FORMAT_UNCONF", "[DISKDESK_STAGE:OTHER]" })
            Require(PartitionCommands.InterpretCreateFailure('G', broken).Stage == PartitionCreateStage.Unconfirmed,
                "Dispatched but unrecognized failure must remain unconfirmed.");
        Require(PartitionCommands.InterpretCreateFailure('G', "[DISKDESK_STAGE:NOT_CREATED] stopped").Stage ==
            PartitionCreateStage.NotCreated, "Explicit pre-create failure must remain recognizable.");
        Console.WriteLine("PASS: truncated and localized partition failures.");
        var createdUnformatted = PartitionCommands.InterpretCreateFailure('G', "[DISKDESK_STAGE:CREATED_UNFORMATTED] 无法确认新建分区仍为空白，已停止格式化。");
        var unconfirmed = PartitionCommands.InterpretCreateFailure('G', "[DISKDESK_STAGE:UNCONFIRMED] Windows 未返回可核对的格式化结果。");
        Require(notCreated.Stage == PartitionCreateStage.NotCreated && notCreated.StageLabel == "未创建" &&
            createdUnformatted.Stage == PartitionCreateStage.CreatedUnformatted && createdUnformatted.StageLabel == "已创建、未格式化" &&
            unconfirmed.Stage == PartitionCreateStage.Unconfirmed && unconfirmed.StageLabel == "创建结果未确认" &&
            unconfirmed.Message.Contains("切勿直接重复创建") &&
            PartitionCommands.CreationScript.Contains("[DISKDESK_STAGE:UNCONFIRMED]"),
            "Partition creation failures must clearly distinguish NotCreated, CreatedUnformatted, and Unconfirmed.");
        foreach (var mode in new[] { "create-error", "already-formatted", "format-error", "query-error" })
        {
            string message = errors[mode];
            var expectedStage = mode == "create-error" ? PartitionCreateStage.Unconfirmed :
                mode == "already-formatted" ? PartitionCreateStage.CreatedUnformatted : PartitionCreateStage.FormatUnconfirmed;
            Require(PartitionCommands.InterpretCreateFailure('G', message).Stage == expectedStage,
                "Incorrect simulated partition failure stage: " + mode + " " + message);
        }
        Console.WriteLine("PASS: 10 partition submission and post-format read failures.");
        CheckPartitionScripts(fakeStorage, PartitionCommands.LetterScript, changing, new Dictionary<string, string>
        {
            { "normal", "ok:change" }, { "paging", "blocked:" }, { "late-letter", "blocked:" },
            { "late-offset", "blocked:" }, { "slash-paging", "blocked:" }, { "auto-paging", "blocked:" },
            { "other-paging", "ok:change" }, { "wrong-post", "blocked:change" }, { "encrypted", "blocked:" },
            { "malformed-encryption", "blocked:" }, { "duplicate-encryption", "blocked:" },
            { "partition-unknown", "blocked:" }, { "partition-renumbered", "blocked:" }, { "retry-normal", "ok:change" }
        });
        Console.WriteLine("PASS: HARDEN missing disk or partition flags, hidden new partitions and renumbering block commands.");
        Console.WriteLine("PASS: HARDEN drive-letter changes recheck late occupancy, paging, layout and post-change identity.");
        Console.WriteLine("PASS: HARDEN each simulated partition batch resets its Storage state after failures.");
        foreach (object invalid in new object[] { null, DBNull.Value, false, "", "0", 0.0, -1, UInt32.MaxValue })
        {
            var result = new BitLockerStatus();
            result.Observe(invalid, 0);
            var conversion = new BitLockerStatus();
            conversion.Observe(0, invalid);
            Require(!result.Unencrypted.HasValue && !conversion.Unencrypted.HasValue, "Unexpected conversion result was trusted.");
        }
        var duplicate = new BitLockerStatus();
        duplicate.Observe(0U, 0U);
        Require(duplicate.Unencrypted == true, "Single decrypted result missing.");
        duplicate.Observe(0U, 0U);
        Require(!duplicate.Unencrypted.HasValue, "Two matching volumes treated as one.");
        var encrypted = new BitLockerStatus();
        encrypted.Observe(0, 1);
        Require(encrypted.Unencrypted == false, "Encrypted state lost.");
        Console.WriteLine("PASS: HARDEN unknown, malformed and duplicate BitLocker results block simulated partition actions.");
        Require(PartitionCommands.Describe(create).Contains(creating["DISKDESK_BYTES"]) &&
            PartitionCommands.Describe(change).Contains(changing["DISKDESK_PARTITION_ID"]), "Confirmation details must describe the validated command inputs.");
        Require(!PartitionCommands.CreationScript.Contains(creating["DISKDESK_DISK_ID"]), "Disk identifiers must remain outside the fixed script.");
        Expect<InvalidOperationException>(() => PartitionInput.Disk(-1, create.Gap.DiskId, create.Gap.DevicePath), "Reject a negative disk number.");
        Expect<InvalidOperationException>(() => PartitionInput.Disk(1, "id';bad", create.Gap.DevicePath), "Reject script characters in disk identifiers.");
        Expect<InvalidOperationException>(() => PartitionInput.Disk(1, create.Gap.DiskId, @"C:\sample"), "Reject a file path as a device path.");
        Expect<InvalidOperationException>(() => PartitionInput.Partition(2, "not-a-guid", "F:"), "Reject malformed GUIDs.");
        Expect<InvalidOperationException>(() => PartitionInput.Partition(2, change.PartitionId, "FA:"), "Reject malformed source letters.");
        Expect<InvalidOperationException>(() => PartitionInput.Range(Int64.MaxValue, 1), "Reject overflowing end offsets.");
        Expect<InvalidOperationException>(() => PartitionInput.Label("Data;bad"), "Reject script punctuation in volume labels.");
        PartitionInput.Label("数据盘");
        PartitionInput.Label("工作资料_2026");
        PartitionInput.Label("\uD842\uDFB7盘");
        Expect<InvalidOperationException>(() => PartitionInput.Label("\uD842盘"), "Reject unpaired high surrogate in volume label.");
        Expect<InvalidOperationException>(() => PartitionInput.Label(new string('a', 31) + "\uD842\uDFB7"), "Reject surrogate-pair labels exceeding 32 UTF-16 code units.");
        Expect<InvalidOperationException>(() => PartitionInput.Label(new string('数', 33)), "Reject volume labels longer than 32 characters.");
        Expect<InvalidOperationException>(() => PartitionInput.Label("数据$bad"), "Reject shell metacharacters with Chinese labels.");
        Expect<InvalidOperationException>(() => PartitionInput.Label(" 数据盘"), "Reject leading spaces in volume label.");
        Expect<InvalidOperationException>(() => PartitionInput.Label("数据盘 "), "Reject trailing spaces in volume label.");
        var value = "literal ' ; $()";
        var echoed = WindowsPowerShell.Run("[Console]::Write($env:DISKDESK_TEST)", 10000,
            new System.Collections.Generic.Dictionary<string, string> { { "DISKDESK_TEST", value } });
        Require(echoed == value, "Environment arguments must round-trip as data.");
        Console.WriteLine("PASS: native command scripts tested with simulated Storage commands only; format targets only the new raw fixture.");
    }

    private static IDictionary<string, string> CheckPartitionScripts(string fixture, string script,
        IReadOnlyDictionary<string, string> parameters, IDictionary<string, string> expected)
    {
        // Each case gets a new local scope and freshly initialized simulated storage.
        var values = parameters.ToDictionary(pair => pair.Key, pair => pair.Value);
        values.Add("DISKDESK_FIXTURE_MODES", String.Join(",", expected.Keys));
        var output = WindowsPowerShell.Run(@"
foreach ($scenario in $env:DISKDESK_FIXTURE_MODES.Split(',')) {
    & {
" + fixture + @"
        $message = ''
        try {
" + script + @"
            $outcome = 'ok'
        } catch {
            $outcome = 'blocked'
            $message = $_.Exception.Message
        }
        $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($message))
        [Console]::WriteLine($scenario + '|' + $outcome + ':' + ($script:steps -join ',') + '|' + $encoded)
    }
}
", 20000, values);
        var messages = new Dictionary<string, string>();
        foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|');
            Require(parts.Length == 3 && expected.ContainsKey(parts[0]), "Unexpected simulation output: " + line);
            var message = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]));
            Require(parts[1] == expected[parts[0]], "Simulated partition script failed for " + parts[0] + ": " + parts[1] + " " + message);
            Require(parts[1].StartsWith("blocked:", StringComparison.Ordinal) == (message.Length != 0),
                "Missing or unexpected exception for " + parts[0]);
            messages.Add(parts[0], message);
        }
        Require(messages.Count == expected.Count, "Missing partition scenario.");
        return messages;
    }

    private static void Win32PreviewChecks(string root, string junction)
    {
        var installed = Path.Combine(root, "Installed Win32 Fixture");
        var target = Path.Combine(root, "Win32 Target");
        Directory.CreateDirectory(Path.Combine(installed, "empty"));
        Directory.CreateDirectory(target);
        var file = Path.Combine(installed, "sample.exe");
        File.WriteAllText(file, "test data only");
        var app = new InstalledApp { Key = "fixture", Name = "Win32 Fixture", Version = "1.0", Location = installed };
        var apps = new[] { app };
        var plan = Win32MigrationPlan.Create(apps, app.Key, "", target, CancellationToken.None);
        Require(plan.FileCount == 1 && plan.Bytes == new FileInfo(file).Length &&
            plan.Destination == Path.Combine(target, Path.GetFileName(installed)), "Win32 preview must describe exactly the selected installation.");
        plan.Verify(apps, CancellationToken.None);
        Require(!Directory.EnumerateFileSystemEntries(target).Any() && File.ReadAllText(file) == "test data only",
            "Preview and verification must leave source content and target untouched.");
        Expect<OperationCanceledException>(() => plan.Verify(apps, new CancellationToken(true)), "Win32 validation must honor cancellation.");
        Expect<IOException>(() => Win32MigrationPlan.Create(apps, app.Key, root, target, CancellationToken.None),
            "An override cannot replace a registered installation path.");
        Expect<IOException>(() => Win32MigrationPlan.Create(apps, app.Key, "", Path.Combine(installed, "empty"), CancellationToken.None),
            "A target nested under the installation must be rejected.");
        Directory.CreateDirectory(plan.Destination);
        Expect<IOException>(() => plan.Verify(apps, CancellationToken.None), "A target created after preview must block verification.");
        Directory.Delete(plan.Destination);
        app.Version = "2.0";
        Expect<IOException>(() => plan.Verify(apps, CancellationToken.None), "Changing the installation record must invalidate verification.");
        app.Version = "1.0";
        var timestamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "fake data only");
        File.SetLastWriteTimeUtc(file, timestamp);
        Expect<IOException>(() => plan.Verify(apps, CancellationToken.None), "Same-length source content changed after preview must be rejected.");
        var shared = new InstalledApp { Key = "shared", Name = "Other app", Location = installed };
        Expect<IOException>(() => Win32MigrationPlan.Create(new[] { app, shared }, app.Key, "", target, CancellationToken.None),
            "An overlapping registration must be blocked.");
        app.Location = "";
        var manual = Win32MigrationPlan.Create(apps, app.Key, installed, target, CancellationToken.None);
        Require(manual.UsesManualPath, "Missing registration should allow only an explicit installation folder.");
        manual.Verify(apps, CancellationToken.None);
        if (junction != null)
            Expect<IOException>(() => Win32MigrationPlan.Create(apps, app.Key, junction, target, CancellationToken.None),
                "An explicit path through a junction must be rejected.");
        Console.WriteLine("PASS: Win32 read-only preview and verification, registration and source changes, shared folders, and target collision.");
    }

    private static void StoreMoveChecks()
    {
        var app = new StoreApp { Name = "Example.App", FullName = "Example.App_1.0.0.0_x64__abcdefghijk12", Location = @"C:\Program Files\WindowsApps\Example.App" };
        var same = new StoreVolume { Id = @"\\?\Volume{365f6063-018f-4f30-b49a-1c9bd7814375}", Store = @"C:\Program Files\WindowsApps" };
        var target = new StoreVolume { Id = @"\\?\Volume{e87d19a2-e439-4f49-80a7-3982afa0388a}", Store = @"D:\WindowsApps" };
        Expect<InvalidOperationException>(() => StoreMovePlan.Create(app, same), "Moving back onto the source volume must be rejected.");
        foreach (var invalid in new[] { null, "", "null", "{}", "{\"Apps\":[null],\"Volumes\":[]}",
            "{\"Apps\":[],\"Volumes\":[{}]}" })
            Expect<InvalidDataException>(() => StoreMigration.ParseInventory(invalid), "Incomplete Store inventory accepted.");
        var empty = StoreMigration.ParseInventory("{\"Apps\":[],\"Volumes\":[]}");
        Require(empty.Apps.Length == 0 && empty.Volumes.Length == 0, "Empty Store inventory is valid.");
        foreach (var invalid in new[] { null, @"D:\\", @"D:\stage.\apps", @"D:\apps:temp", @"D:\a\..\b", @"D:\apps\\" })
            Expect<InvalidOperationException>(() => StoreMigration.Validate(app.FullName, app.Location, target.Id, invalid),
                "Unsafe Store target accepted.");
        StoreMigration.Validate(app.FullName, app.Location, target.Id, @"D:\apps\" + new string('x', 160) + "\\" + new string('y', 160));
        Console.WriteLine("PASS: HARDEN Store inventory separates missing records from empty lists and rejects ambiguous paths.");
        var plan = StoreMovePlan.Create(app, target);
        Require(plan.FullName == app.FullName && plan.OriginalLocation == app.Location &&
            plan.TargetId == target.Id && plan.TargetStore == target.Store, "The preview must freeze app and volume identity.");
        app.Location = @"E:\WindowsApps\Example.App";
        target.Store = @"E:\WindowsApps";
        Require(plan.OriginalLocation.StartsWith(@"C:\") && plan.TargetStore == @"D:\WindowsApps",
            "Changing items after preview must not alter the approved move.");
    }

    private static void ResizeChecks()
    {
        var state = new PartitionResizeState
        {
            DiskId = "disk-A", DevicePath = @"\\?\SCSI#device-A", PartitionId = "{a2cd5d52-ef00-4b08-925a-5999cb4b697d}", DiskNumber = 0, PartitionNumber = 4,
            Letter = "F:", Offset = 200 * MiB, Bytes = 100 * MiB, Minimum = 60 * MiB, Maximum = 150 * MiB,
            AdjacentBytes = 50 * MiB, Eligible = true, Unencrypted = true, HasPaging = false
        };
        int invoked = 0;
        var firstRow = new MemoryStream();
        var secondRow = new MemoryStream();
        Expect<InvalidOperationException>(() => DiskLayout.WithUniqueRow(new[] { firstRow, secondRow }, row => invoked++),
            "Duplicate resize rows reached the command.");
        Expect<InvalidOperationException>(() => DiskLayout.WithUniqueRow(new MemoryStream[0], row => invoked++),
            "Empty resize result reached the command.");
        Expect<InvalidOperationException>(() => DiskLayout.WithUniqueRow(new MemoryStream[] { null }, row => invoked++),
            "Missing row reached the command.");
        Require(invoked == 0 && !firstRow.CanRead && !secondRow.CanRead, "Duplicate rows used or leaked.");
        var oneRow = new MemoryStream();
        DiskLayout.WithUniqueRow(new[] { oneRow }, row => { Require(row.CanRead, "Disposed too soon."); invoked++; });
        var exceptionRow = new MemoryStream();
        Expect<IOException>(() => DiskLayout.WithUniqueRow(new[] { exceptionRow }, row => { throw new IOException(); }),
            "Expected simulated resize failure.");
        Require(invoked == 1 && !oneRow.CanRead && !exceptionRow.CanRead, "Result handles must close on success and failure.");
        Console.WriteLine("PASS: HARDEN resize checks the entire unique match before invoking and releases every acquired row.");
        var shrink = PartitionResizePlan.Create(state, 20 * MiB, false);
        var extend = PartitionResizePlan.Create(state, 30 * MiB, true);
        Require(extend.Describe().Contains("MSFT_Partition.Resize(Size = 136314880)"),
            "Resize confirmation must describe the exact native target size.");
        Require(shrink.TargetBytes == 80 * MiB && extend.TargetBytes == 130 * MiB, "Preview must calculate exact target sizes.");
        shrink.Verify(state);
        var rowData = new System.Collections.Generic.Dictionary<string, object>
        {
            { "Guid", state.PartitionId }, { "DiskId", state.DevicePath }, { "GptType", PartitionCommands.BasicData },
            { "DiskNumber", 0U }, { "PartitionNumber", 4U }, { "DriveLetter", 'F' }, { "TransitionState", (ushort)1 },
            { "Offset", (ulong)state.Offset }, { "Size", (ulong)state.Bytes }, { "IsBoot", false },
            { "IsOffline", false }, { "IsReadOnly", false }, { "IsSystem", false }, { "IsHidden", false },
            { "IsShadowCopy", false }, { "IsDAX", false }
        };
        shrink.VerifyProviderRow(name => rowData[name]);
        foreach (string key in rowData.Keys)
            Expect<InvalidOperationException>(() => shrink.VerifyProviderRow(name => key == name ? null : rowData[name]),
                "Missing partition field was trusted: " + key);
        foreach (object wrong in new object[] { "0", 0.0, false, UInt64.MaxValue, 1U })
            Expect<InvalidOperationException>(() => shrink.VerifyProviderRow(name => name == "DiskNumber" ? wrong : rowData[name]),
                "Wrong number was coerced to the approved disk.");
        rowData["IsBoot"] = true;
        Expect<InvalidOperationException>(() => shrink.VerifyProviderRow(name => rowData[name]), "Boot flag changed before shrink.");
        extend.VerifyProviderRow(name => rowData[name]);
        Console.WriteLine("PASS: HARDEN final resize provider check rejects missing fields and coerced disk identities.");
        Expect<InvalidOperationException>(() => PartitionResizePlan.Create(state, 41 * MiB, false), "Windows minimum must be respected.");
        PartitionResizePlan.VerifyReturnCode(0U);
        foreach (object code in new object[] { null, DBNull.Value, "0", false, -1, 4096U, UInt32.MaxValue })
            Expect<InvalidOperationException>(() => PartitionResizePlan.VerifyReturnCode(code), "Unknown resize code accepted.");
        var observed = new LayoutPartition { Number = state.PartitionNumber, Identity = state.PartitionId, Letter = "F:",
            Offset = state.Offset, Bytes = shrink.TargetBytes };
        var after = new LayoutDisk { Number = state.DiskNumber, Identity = state.DiskId, DevicePath = state.DevicePath,
            Bytes = 500 * MiB, Partitions = { observed } };
        Require(shrink.VerifyResult(new[] { after }) == shrink.TargetBytes, "Verified resize result rejected.");
        observed.Bytes -= 1;
        Expect<InvalidOperationException>(() => shrink.VerifyResult(new[] { after }), "Wrong final resize capacity accepted.");
        observed.Bytes = shrink.TargetBytes;
        observed.Offset += MiB;
        Expect<InvalidOperationException>(() => shrink.VerifyResult(new[] { after }), "Moved partition accepted after resize.");
        observed.Offset = state.Offset;
        after.DevicePath += "-new";
        Expect<InvalidOperationException>(() => shrink.VerifyResult(new[] { after }), "Replaced disk accepted after resize.");
        Console.WriteLine("PASS: HARDEN resize outcome requires success code, matching device, partition, offset and target bytes.");
        state.AdjacentBytes = 0;
        Expect<InvalidOperationException>(() => extend.Verify(state), "Space elsewhere on the disk cannot count as contiguous.");
        state.HasPaging = true;
        Expect<InvalidOperationException>(() => shrink.Verify(state), "Paging state must be rechecked when applying.");
        state.HasPaging = false;
        state.Unencrypted = null;
        Expect<InvalidOperationException>(() => shrink.Verify(state), "Unknown encryption status must block the resize.");
        state.Unencrypted = true;
        state.PartitionId = "replacement";
        Expect<InvalidOperationException>(() => shrink.Verify(state), "A different partition must invalidate an approved preview.");
        state.PartitionId = "{a2cd5d52-ef00-4b08-925a-5999cb4b697d}";
        state.Bytes = 101 * MiB;
        Expect<InvalidOperationException>(() => shrink.Verify(state), "A changed size must invalidate an approved preview.");
    }

    private static void MigrationStagingChecks(string source, string root)
    {
        var tamperTarget = Path.Combine(root, "TamperTarget");
        Directory.CreateDirectory(tamperTarget);
        var tamper = PortableCopy.Prepare(source, tamperTarget, CancellationToken.None);
        int callbacks = 0;
        Expect<IOException>(() => PortableCopy.Execute(tamper, CancellationToken.None, message =>
        {
            if (++callbacks != 2) return;
            var stage = Directory.GetDirectories(tamperTarget, ".DiskDesk-*").Single();
            File.WriteAllText(Directory.GetFiles(stage).Single(), "changed after per-file verification");
        }), "Publishing an altered staging payload must fail.");
        Require(!Directory.Exists(tamper.Destination), "An altered stage must be rejected before publication.");

        var replacedTarget = Path.Combine(root, "ReplacedTarget");
        Directory.CreateDirectory(replacedTarget);
        var replaced = PortableCopy.Prepare(source, replacedTarget, CancellationToken.None);
        callbacks = 0;
        string replacement = null;
        using (var cancel = new CancellationTokenSource())
        {
            try
            {
                PortableCopy.Execute(replaced, cancel.Token, message =>
                {
                    if (++callbacks != 2) return;
                    var stage = Directory.GetDirectories(replacedTarget, ".DiskDesk-*").Single();
                    replacement = Directory.GetFiles(stage).Single();
                    File.Move(replacement, Path.Combine(root, "moved-from-staging"));
                    File.WriteAllText(replacement, "external file at reused path");
                    cancel.Cancel();
                });
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
        Require(replacement != null && File.Exists(replacement) && File.ReadAllText(replacement) == "external file at reused path",
            "Cancel must preserve a replacement file even if it occupies a path created by migration.");
        Require(!Directory.Exists(replaced.Destination), "Cancellation must not publish the stage.");
        var zeroSource = Path.Combine(root, "ZeroByte");
        Directory.CreateDirectory(zeroSource);
        File.WriteAllBytes(Path.Combine(zeroSource, "empty.bin"), new byte[0]);
        Directory.CreateDirectory(Path.Combine(zeroSource, "Nested"));
        var zero = PortableCopy.Prepare(zeroSource, replacedTarget, CancellationToken.None);
        PortableCopy.Execute(zero, CancellationToken.None, null);
        Require(new FileInfo(Path.Combine(zero.Destination, "empty.bin")).Length == 0, "An empty file should transfer and verify successfully.");
    }

    private static void TransferPreview()
    {
        long g = 1024 * MiB;
        var c = new LayoutPartition { Letter = "M:", Offset = MiB, Bytes = 200 * g };
        var f = new LayoutPartition { Letter = "R:", Offset = MiB + 200 * g, Bytes = 100 * g };
        var d = new LayoutPartition { Letter = "J:", Offset = MiB + 300 * g, Bytes = 600 * g };
        var view = new LayoutView
        {
            Disks = { new LayoutDisk { Number = 0, Style = 2, Bytes = MiB + 900 * g, Partitions = { c, f, d } } },
            Volumes =
            {
                new VolumeInfo { Root = @"M:\", Format = "NTFS", Total = 200 * g, Free = 80 * g },
                new VolumeInfo { Root = @"R:\", Format = "NTFS", Total = 100 * g, Free = 76 * g }
            }
        };
        Require(TransferPlan.Create(null, "M:", "R:", g).Error != null && TransferPlan.SuggestedGiB(null, "R:") == 0,
            "Missing layout must not imply available space.");
        view.Volumes.Add(new VolumeInfo { Root = "r:", Format = "NTFS", Total = 100 * g, Free = 12 * g });
        Require(TransferPlan.Create(view, "M:", "R:", g).Error != null, "Duplicated donor root accepted.");
        view.Volumes.RemoveAt(2);
        view.Volumes[0].Free = Int64.MaxValue;
        Require(TransferPlan.Create(view, "M:", "R:", g).Error != null, "Impossible target free bytes wrapped.");
        view.Volumes[0].Free = 80 * g;
        view.Volumes[1].Free = Int64.MinValue;
        Require(TransferPlan.SuggestedGiB(view, "R:") == 0 && TransferPlan.Create(view, "M:", "R:", g).Error != null,
            "Negative donor space wrapped into a suggestion.");
        view.Volumes[1].Free = g;
        Require(TransferPlan.SuggestedGiB(view, "R:") == 0, "Exactly 1 GiB free should not suggest consuming all space.");
        view.Volumes[1].Free = 76 * g;
        view.Volumes[1].Total = 101 * g;
        Require(TransferPlan.Create(view, "M:", "R:", g).Error != null, "Out-of-layout volume accepted.");
        view.Volumes[1].Total = 100 * g;
        Require(TransferPlan.SuggestedGiB(view, "R:") == 30, "Valid suggestion changed.");
        Console.WriteLine("PASS: HARDEN transfer preview rejects ambiguous volumes and invalid free-space arithmetic.");
        var info = new PartitionMeasurements { Minimum = 80 * g, Paging = new PagingStatus { Active = true, Allocated = 24 * g } };
        var plan = TransferPlan.Create(view, "m:", @"r:\", 30 * g);
        plan.ApplyMeasurements(info);
        Require(plan.Error == null && plan.TargetCap == 230 * g && plan.DonorCap == 70 * g, "A transfer preview must conserve partition capacities.");
        Require(plan.TargetFree == 110 * g && plan.DonorFree == 46 * g, "Remaining-space estimates must use the corresponding starting volume.");
        Require(plan.TargetFreeDeltaWithPageFile == 6 * g, "Moving the same pagefile to C must reduce the free-space gain, not the capacity gain.");
        Require(plan.ShrinkLimit == 20 * g && plan.Amount > plan.ShrinkLimit && plan.HasPageFile == true, "Separate the Windows shrink cap and active pagefile from the desired layout.");
        Require(plan.ShrinkOnly.Single(segment => segment.IsGap).Offset == f.Offset + f.Bytes - 30 * g && plan.ShrinkOnly[0].Bytes == c.Bytes,
            "Shrinking F from its end cannot extend C.");
        Require(plan.Target.Single(segment => segment.Label == "R:").Offset == f.Offset + 30 * g, "The donor begins after the expanded recipient.");
        Require(plan.Target.Single(segment => segment.Label == "J:").Offset == d.Offset && f.Bytes == 100 * g,
            "The preview should preserve other offsets and leave the original layout intact.");
        Require(TransferPlan.Create(view, "M:", "R:", 77 * g).Error != null, "A request above donor free space should fail.");
        Require(TransferPlan.Create(view, "M:", "R:", 0).Error != null, "A zero-sized transfer should fail.");
        Require(TransferPlan.Create(view, "M:", "R:", -g).Error != null, "A negative transfer should fail.");
        Require(TransferPlan.Create(view, "M:", "M:", g).Error != null, "The same volume cannot both donate and receive.");
        Require(!TransferPlan.Create(view, "M:", "R:", 30 * g).ShrinkLimit.HasValue, "An unreadable shrink limit must remain unknown.");
        Require(DiskLayout.PageFileOnVolume(@"r:\pagefile.sys", new[] { @"R:\" }) &&
            !DiskLayout.PageFileOnVolume(@"M:\pagefile.sys", new[] { @"R:\" }), "Pagefile paths must match only the requested volume.");
        Require(new PagingStatus { Active = null, Configured = true }.Present == true &&
            new PagingStatus { Active = false, Configured = null }.Present == null &&
            new PagingStatus { Active = false, Configured = false }.Present == false,
            "Resize needs to distinguish configured, unknown and absent pagefile states.");
        var unmeasuredPlan = TransferPlan.Create(view, "m:", @"r:\", 30 * g);
        unmeasuredPlan.ApplyMeasurements(new PartitionMeasurements
        {
            Minimum = 80 * g,
            Paging = new PagingStatus { Active = true, Allocated = null, Configured = true, ConfiguredInitialBytes = 8 * g }
        });
        Require(!unmeasuredPlan.PageFileBytes.HasValue && !unmeasuredPlan.TargetFreeDeltaWithPageFile.HasValue &&
            unmeasuredPlan.ConfiguredPageFileBytes == 8 * g,
            "Configured initial pagefile size must never be mixed into exact free-space delta.");
        info.Paging.Allocated = 900 * g;
        Require(plan.PageFileBytes == 24 * g && plan.TargetFreeDeltaWithPageFile == 6 * g,
            "A provider update changed the previous paging snapshot.");
        plan.ApplyMeasurements(info);
        Require(plan.HasPageFile == true && !plan.TargetFreeDeltaWithPageFile.HasValue,
            "Impossible page file size used as an exact delta.");
        plan.ApplyMeasurements(new PartitionMeasurements { Minimum = 80 * g, Maximum = 90 * g, Paging = null });
        Require(!plan.ShrinkLimit.HasValue && plan.Paging.Present == null && !plan.PageFileBytes.HasValue,
            "Contradictory sizes or missing paging reused a previous result.");
        plan.ApplyMeasurements(null);
        Require(plan.Paging.Present == null && plan.ShrinkLimit == null && !TransferPlan.Create(null, null, null, 0).HasPageFile.HasValue,
            "Absent measurements must remain unknown.");
        Console.WriteLine("PASS: HARDEN transfer estimates snapshot paging status and forget stale or invalid measurements.");
        view.Disks[0].Partitions.Remove(f);
        view.Disks.Add(new LayoutDisk { Number = 1, Style = 2, Bytes = 128 * g, Partitions = { f } });
        Require(TransferPlan.Create(view, "M:", "R:", 30 * g).Error != null, "A transfer across physical disks is invalid.");
    }

    private sealed class MemoryEnvironmentStore : IUserEnvironmentStore
    {
        public bool RejectRead;
        public Action<string, string> BeforeSet;
        public Action<string> BeforeGet;
        public readonly System.Collections.Generic.Dictionary<string, string> Values =
            new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string Get(string name)
        {
            if (RejectRead) throw new IOException("fixture read failed");
            if (BeforeGet != null) BeforeGet(name);
            string value;
            return Values.TryGetValue(name, out value) ? value : null;
        }

        public void Set(string name, string value)
        {
            if (BeforeSet != null) BeforeSet(name, value);
            if (String.IsNullOrEmpty(value)) Values.Remove(name);
            else Values[name] = value;
        }
    }

    private static void DevCacheMigrationChecks(string root)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(root, "dev-cache-migration")).FullName;
        var localApp = Directory.CreateDirectory(Path.Combine(fixture, "LocalAppData")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(fixture, "UserProfile")).FullName;
        var targetRoot = Directory.CreateDirectory(Path.Combine(fixture, "MovedCaches")).FullName;
        var receiptsDir = Path.Combine(fixture, "receipts");
        var env = new MemoryEnvironmentStore();
        var paths = new DevCacheEnvironmentPaths { LocalAppData = localApp, UserProfile = profile };

        // 1. Overlapping path and low space pre-checks + junction blocking.
        var pipSource = Directory.CreateDirectory(Path.Combine(localApp, @"pip\Cache")).FullName;
        var pipWheel = Path.Combine(pipSource, "demo.whl");
        File.WriteAllBytes(pipWheel, new byte[256]);
        var overlapSub = Directory.CreateDirectory(Path.Combine(pipSource, "sub")).FullName;

        var lowSpaceMigrator = new DevCacheMigration(receiptsDir, env, paths, drive => 100);
        var lowSpacePlan = lowSpaceMigrator.Prepare("pip", targetRoot, CancellationToken.None);
        Require(lowSpacePlan.Block != null && lowSpacePlan.Block.Contains("可用空间"),
            "Prepare must block migration when target volume free space is smaller than cache size.");
        Expect<IOException>(() => lowSpaceMigrator.Execute(lowSpacePlan, CancellationToken.None),
            "Execute must reject blocked low-space plan.");

        var migrator = new DevCacheMigration(receiptsDir, env, paths);
        var overlapInsideSource = migrator.Prepare("pip", overlapSub, CancellationToken.None);
        Require(overlapInsideSource.Block != null, "Prepare must block target inside source.");

        var parentContainsSource = Directory.CreateDirectory(Path.Combine(fixture, "pip-parent")).FullName;
        var nestedSourceParent = Directory.CreateDirectory(Path.Combine(parentContainsSource, "pip-cache")).FullName;
        var nestedPip = Directory.CreateDirectory(Path.Combine(nestedSourceParent, "inner")).FullName;
        File.WriteAllBytes(Path.Combine(nestedPip, "a.bin"), new byte[16]);
        env.Set("PIP_CACHE_DIR", nestedPip);
        var overlapTargetEqualsOrContains = migrator.Prepare("pip", parentContainsSource, CancellationToken.None);
        Require(overlapTargetEqualsOrContains.Block != null, "Prepare must block overlapping destination containing source.");
        env.Set("PIP_CACHE_DIR", null);

        var uvSourceJunction = Path.Combine(localApp, @"uv\cache");
        Directory.CreateDirectory(Path.GetDirectoryName(uvSourceJunction));
        MigrationJunction.Create(uvSourceJunction, pipSource);
        try
        {
            var junctionPlan = migrator.Prepare("uv", targetRoot, CancellationToken.None);
            Require(junctionPlan.Block != null, "Prepare must block when cache source itself is a reparse point.");
        }
        finally
        {
            if (Directory.Exists(uvSourceJunction)) Directory.Delete(uvSourceJunction);
        }

        // 2. End-to-end copy, receipt persistence, env var write, rollback clearing previously unset var, duplicate rollback block.
        var pipPlan = migrator.Prepare("pip", targetRoot, CancellationToken.None);
        Require(pipPlan.Block == null && !pipPlan.HadPreviousValue && pipPlan.FileCount == 1 && pipPlan.Bytes == 256,
            "Valid pip plan should pass pre-checks with no prior env var.");
        var devLock = Path.Combine(Directory.CreateDirectory(receiptsDir).FullName, "migration.lock");
        File.WriteAllText(devLock, "lock");
        WriteDirectoryAds(devLock + ":Secret", "kept");
        Expect<IOException>(() => migrator.Execute(pipPlan, CancellationToken.None), "Multi-stream cache lock allowed.");
        Require(env.Get("PIP_CACHE_DIR") == null && ReadDirectoryAds(devLock + ":Secret") == "kept" &&
            !Directory.Exists(pipPlan.Destination), "Unsafe lock permitted cache migration.");
        DeleteDirectoryAds(devLock + ":Secret");
        Console.WriteLine("PASS: HARDEN both migration locks reject shared or multi-stream files and pin the journal.");
        var pipReceipt = migrator.Execute(pipPlan, CancellationToken.None);
        Require(!pipReceipt.Restored && pipReceipt.EnvVar == "PIP_CACHE_DIR" && !pipReceipt.HadPreviousValue &&
            File.Exists(pipWheel) && File.Exists(Path.Combine(pipReceipt.Destination, "demo.whl")) &&
            env.Get("PIP_CACHE_DIR") == pipReceipt.Destination && File.Exists(pipReceipt.ReceiptPath),
            "Execute must copy+verify files, preserve source directory, persist receipt, and write user env var.");

        WriteDirectoryAds(pipReceipt.ReceiptPath + ":cache", "side");
        Expect<IOException>(() => migrator.ReadProtectedReceipts(), "Cache receipt with ADS skipped by protection.");
        Expect<IOException>(() => migrator.Rollback(pipReceipt.Id, pipReceipt), "Rollback accepted a receipt with ADS.");
        Require(migrator.History().Count == 0 && env.Get("PIP_CACHE_DIR") == pipReceipt.Destination,
            "Unsafe receipt was actionable or modified configuration.");
        DeleteDirectoryAds(pipReceipt.ReceiptPath + ":cache");
        var intactCacheRecord = File.ReadAllBytes(pipReceipt.ReceiptPath);
        File.AppendAllText(pipReceipt.ReceiptPath, new string(' ', 65537));
        Expect<IOException>(() => migrator.ReadProtectedReceipts(), "Overlong valid receipt accepted.");
        Require(migrator.History().Count == 0, "Overlong cache receipt remained actionable.");
        File.WriteAllBytes(pipReceipt.ReceiptPath, intactCacheRecord);
        WriteDirectoryAds(receiptsDir + ":unexpected", "directory");
        Expect<IOException>(() => migrator.ReadProtectedReceipts(), "Cache history trusted a multi-stream directory.");
        DeleteDirectoryAds(receiptsDir + ":unexpected");
        Console.WriteLine("PASS: HARDEN cache receipt length and single-stream file and parent directory validation.");
        var history = migrator.History();
        Require(history.Count == 1 && history[0].Id == pipReceipt.Id && !history[0].Restored,
            "History must list applied migration receipt.");

        var rolledBack = migrator.Rollback(pipReceipt.Id, pipReceipt);
        Require(rolledBack.Restored && !rolledBack.RestoredDirectoryMissing && String.IsNullOrEmpty(rolledBack.RollbackWarning) &&
            env.Get("PIP_CACHE_DIR") == null && !env.Values.ContainsKey("PIP_CACHE_DIR") &&
            Directory.Exists(pipSource) && Directory.Exists(pipReceipt.Destination),
            "Rollback must clear previously unset env var and keep both source and copied destination folders without missing-dir warnings.");
        Expect<InvalidOperationException>(() => migrator.Rollback(pipReceipt.Id, pipReceipt),
            "Duplicate rollback of pip receipt must be rejected.");

        // 3. Rollback restoring an existing prior env value (GRADLE_USER_HOME).
        var customGradlePrev = Directory.CreateDirectory(Path.Combine(fixture, "ExistingGradleHome")).FullName;
        var gradleJar = Path.Combine(customGradlePrev, "dep.jar");
        File.WriteAllBytes(gradleJar, new byte[128]);
        env.Set("GRADLE_USER_HOME", customGradlePrev);

        var gradlePlan = migrator.Prepare("gradle", targetRoot, CancellationToken.None);
        Require(gradlePlan.Block == null && gradlePlan.HadPreviousValue && gradlePlan.PreviousValue == customGradlePrev,
            "Prepare must record existing user env var value before migration.");
        var gradleReceipt = migrator.Execute(gradlePlan, CancellationToken.None);
        Require(env.Get("GRADLE_USER_HOME") == gradleReceipt.Destination &&
            File.Exists(Path.Combine(gradleReceipt.Destination, "dep.jar")),
            "Execute must update GRADLE_USER_HOME to migrated copy.");

        var originalJson = File.ReadAllText(gradleReceipt.ReceiptPath);
        var displayed = migrator.History().Single(item => item.Id == gradleReceipt.Id);
        var replacedJson = originalJson.Replace("ExistingGradleHome", "AnotherGradleHome");
        File.WriteAllText(gradleReceipt.ReceiptPath, replacedJson);
        Expect<InvalidOperationException>(() => migrator.Rollback(displayed.Id, displayed), "Changed receipt after confirmation.");
        Require(env.Get("GRADLE_USER_HOME") == displayed.Destination, "Changed receipt must not alter configuration.");
        File.WriteAllText(gradleReceipt.ReceiptPath, originalJson);
        var oldField = "\"PreviousValue\":" + JsonStringOrNull(customGradlePrev);
        Require(originalJson.Contains(oldField), "Fixture must target the actual previous value.");
        foreach (var forged in new[] {
            originalJson.Replace(oldField, "\"PreviousValue\":\"relative\""),
            originalJson.Replace(oldField, "\"PreviousValue\":" + JsonStringOrNull(targetRoot)),
            originalJson.Replace("\"HadPreviousValue\":true", "\"HadPreviousValue\":false") })
        {
            File.WriteAllText(gradleReceipt.ReceiptPath, forged);
            Require(migrator.History().Any(r => r.Id == gradleReceipt.Id && r.Invalid && !r.CanRollback),
                "Invalid previous values must disable rollback.");
            Expect<InvalidOperationException>(() => migrator.Rollback(gradleReceipt.Id, gradleReceipt), "Reject forged previous value.");
            Require(env.Get("GRADLE_USER_HOME") == gradleReceipt.Destination, "Never write a forged previous value.");
        }
        File.WriteAllText(gradleReceipt.ReceiptPath, originalJson);
        var restoredGradle = migrator.Rollback(gradleReceipt.Id, gradleReceipt);
        Require(restoredGradle.Restored && env.Get("GRADLE_USER_HOME") == customGradlePrev,
            "Rollback must restore the prior user env var value verbatim.");
        Expect<InvalidOperationException>(() => migrator.Rollback(gradleReceipt.Id, gradleReceipt),
            "Duplicate rollback of gradle receipt must be rejected.");

        // 4. Secondary migration and manual env override must block stale receipts from overwriting current env value.
        var cargoSource = Directory.CreateDirectory(Path.Combine(profile, ".cargo")).FullName;
        File.WriteAllBytes(Path.Combine(cargoSource, "config.toml"), new byte[64]);
        var cargoStage1 = Directory.CreateDirectory(Path.Combine(fixture, "CargoStage1")).FullName;
        var cargoStage2 = Directory.CreateDirectory(Path.Combine(fixture, "CargoStage2")).FullName;

        var cargoPlan1 = migrator.Prepare("cargo", cargoStage1, CancellationToken.None);
        var cargoReceipt1 = migrator.Execute(cargoPlan1, CancellationToken.None);
        var cargoPlan2 = migrator.Prepare("cargo", cargoStage2, CancellationToken.None);
        var cargoReceipt2 = migrator.Execute(cargoPlan2, CancellationToken.None);

        var secondHistory = migrator.History();
        var latestCargo = secondHistory.Single(r => r.Id == cargoReceipt2.Id);
        var olderCargo = secondHistory.Single(r => r.Id == cargoReceipt1.Id);
        Require(latestCargo.CanRollback && !latestCargo.Superseded &&
            !olderCargo.CanRollback && olderCargo.Superseded && olderCargo.StatusLabel.Contains("已被后续配置覆盖"),
            "Older receipt must be marked superseded when a second migration updates CARGO_HOME.");
        Expect<InvalidOperationException>(() => migrator.Rollback(cargoReceipt1.Id, cargoReceipt1),
            "Rolling back a superseded receipt must be rejected.");
        Require(env.Get("CARGO_HOME") == cargoReceipt2.Destination,
            "Rejected superseded rollback must leave current CARGO_HOME untouched.");

        env.Set("CARGO_HOME", Path.Combine(fixture, "ManualCargoOverride"));
        var manualHistory = migrator.History();
        Require(manualHistory.Single(r => r.Id == cargoReceipt2.Id).Superseded &&
            !manualHistory.Single(r => r.Id == cargoReceipt2.Id).CanRollback,
            "Manually changing env var must mark active receipt as superseded.");
        Expect<InvalidOperationException>(() => migrator.Rollback(cargoReceipt2.Id, cargoReceipt2),
            "Rollback must reject when env var was manually changed to another path.");

        // Restore CARGO_HOME back to cargoReceipt2.Destination, roll back receipt2, then receipt1 becomes current and can roll back.
        env.Set("CARGO_HOME", cargoReceipt2.Destination);
        migrator.Rollback(cargoReceipt2.Id, cargoReceipt2);
        Require(env.Get("CARGO_HOME") == cargoReceipt1.Destination,
            "Rolling back latest cargo migration must restore stage1 destination.");
        migrator.Rollback(cargoReceipt1.Id, cargoReceipt1);
        Require(env.Get("CARGO_HOME") == null,
            "Once latest cargo migration rolled back, prior receipt becomes active and can roll back cleanly.");

        // 5. ResolveBlock priority: CopyPlan.Block must not be overwritten by empty-folder error.
        var customBlockedCopy = new CopyPlan(cargoSource, cargoStage1, Path.Combine(cargoStage1, "cargo-home"),
            new System.Collections.Generic.List<CopyEntry>(), 1024L * 1024, "特定阻断原因");
        Require(DevCacheMigration.ResolveBlock(customBlockedCopy, 1024L * 1024, false, false) == "特定阻断原因",
            "ResolveBlock must preserve CopyPlan.Block instead of overwriting it with FileCount == 0.");
        var emptyCopy = new CopyPlan(cargoSource, cargoStage1, Path.Combine(cargoStage1, "cargo-home"),
            new System.Collections.Generic.List<CopyEntry>(), 1024L * 1024, null);
        Require(DevCacheMigration.ResolveBlock(emptyCopy, 1024L * 1024, false, false) == "源目录中没有文件。",
            "ResolveBlock must report empty folder when no earlier CopyPlan.Block exists.");

        Require(migrator.History().Count == 4 && migrator.History().All(r => r.Restored),
            "All completed rollback receipts should remain auditable in History.");

        // 6. TOCTOU double-check: post-preview env modification blocks Execute().
        var toctouDir = Directory.CreateDirectory(Path.Combine(fixture, "toctou-checks")).FullName;
        var toctouReceiptsDir = Path.Combine(toctouDir, "receipts");
        var toctouTarget = Directory.CreateDirectory(Path.Combine(toctouDir, "Moved")).FullName;
        var toctouEnv = new MemoryEnvironmentStore();
        var toctouMigrator = new DevCacheMigration(toctouReceiptsDir, toctouEnv, paths);
        var uvSource = Directory.CreateDirectory(Path.Combine(localApp, @"uv\cache")).FullName;
        File.WriteAllBytes(Path.Combine(uvSource, "uv-data.bin"), new byte[96]);

        var staleUvPlan = toctouMigrator.Prepare("uv", toctouTarget, CancellationToken.None);
        Require(staleUvPlan.Block == null && !staleUvPlan.HadExpectedEnvValue && staleUvPlan.EnvVar == "UV_CACHE_DIR",
            "Prepare must record ExpectedEnvValue and HadExpectedEnvValue for TOCTOU validation.");
        var userModifiedUv = Path.Combine(toctouDir, "UserModifiedUv");
        toctouEnv.Set("UV_CACHE_DIR", userModifiedUv);
        var preCopyEx = ExpectAndReturn<InvalidOperationException>(
            () => toctouMigrator.Execute(staleUvPlan, CancellationToken.None),
            "Post-preview env modification must block Execute().");
        Require(preCopyEx.Message.Contains("重新预览"),
            "Post-preview env modification exception must instruct user to re-preview.");
        Require(!Directory.Exists(staleUvPlan.Destination) && toctouMigrator.History().Count == 0 &&
            toctouEnv.Get("UV_CACHE_DIR") == userModifiedUv,
            "Blocked post-preview Execute() must not create destination, write receipt, or overwrite env var.");

        // 7. TOCTOU double-check: concurrent env modification during PortableCopy.Execute aborts before receipt/env write.
        toctouEnv.Set("UV_CACHE_DIR", null);
        var concurrentUvPlan = toctouMigrator.Prepare("uv", toctouTarget, CancellationToken.None);
        var concurrentValue = Path.Combine(toctouDir, "ConcurrentUserUv");
        var duringCopyEx = ExpectAndReturn<InvalidOperationException>(
            () => toctouMigrator.Execute(concurrentUvPlan, CancellationToken.None, msg => toctouEnv.Set("UV_CACHE_DIR", concurrentValue)),
            "Concurrent env modification during copy must block Execute().");
        Require(duringCopyEx.Message.Contains("复制期间") || duringCopyEx.Message.Contains("已被修改"),
            "Concurrent env modification exception must explain the aborted write.");
        Require(toctouEnv.Get("UV_CACHE_DIR") == concurrentValue &&
            toctouMigrator.History().Count == 0 &&
            (!Directory.Exists(toctouReceiptsDir) || Directory.GetFiles(toctouReceiptsDir, "*.json").Length == 0),
            "Concurrent env modification must preserve user's value and write no receipt JSON.");

        Require(!Directory.Exists(concurrentUvPlan.Destination), "Concurrent edit must not occupy the target.");
        toctouEnv.Set("UV_CACHE_DIR", null);
        using (var lateStop = new CancellationTokenSource())
        {
            var lateCancelPlan = toctouMigrator.Prepare("uv", toctouTarget, CancellationToken.None);
            toctouEnv.BeforeGet = name =>
            {
                if (Directory.GetFiles(toctouReceiptsDir, "*.json").Length != 0) lateStop.Cancel();
            };
            try
            {
                var canceled = ExpectAndReturn<OperationCanceledException>(() => toctouMigrator.Execute(lateCancelPlan, lateStop.Token),
                    "Late cancellation still wrote the UV environment.");
                var pendingCopy = Directory.GetDirectories(toctouTarget, ".DiskDesk-*-pending").Single();
                Require(canceled.CancellationToken == lateStop.Token && canceled.Message.Contains(pendingCopy) &&
                    File.Exists(Path.Combine(pendingCopy, "uv-data.bin")) && !Directory.Exists(lateCancelPlan.Destination) &&
                    toctouEnv.Get("UV_CACHE_DIR") == null && toctouMigrator.History().Count == 0,
                    "Late cancellation left a receipt, changed configuration or lost the verified copy.");
            }
            finally { toctouEnv.BeforeGet = null; }
        }
        Console.WriteLine("PASS: HARDEN cancellation between cache receipt and environment commit parks the copy for recovery.");
        var retry = toctouMigrator.Prepare("uv", toctouTarget, CancellationToken.None);
        int protectedWrites = 0;
        toctouEnv.BeforeSet = (key, value) =>
        {
            string confirmedPath = Directory.GetFiles(toctouReceiptsDir, "*.json").Single();
            Expect<IOException>(() =>
            {
                using (File.Open(confirmedPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
            }, "Cache receipt was writable during the configuration change.");
            protectedWrites++;
        };
        try
        {
            var retryReceipt = toctouMigrator.Execute(retry, CancellationToken.None);
            Require(retryReceipt.Destination == concurrentUvPlan.Destination,
                "After conflict, retry must work at the same destination.");
            Require(toctouMigrator.Rollback(retryReceipt.Id, retryReceipt).Restored && protectedWrites == 2 &&
                toctouEnv.Get("UV_CACHE_DIR") == null, "Configuration changes proceeded without pinning the receipt.");
        }
        finally { toctouEnv.BeforeSet = null; }
        Console.WriteLine("PASS: HARDEN cache receipts stay read-locked through migration and rollback configuration writes.");

        // 8. Tampered / non-whitelist JSON receipts must be flagged Invalid in History() and rejected by Rollback().
        var tamperDir = Directory.CreateDirectory(Path.Combine(fixture, "tamper-checks")).FullName;
        var tamperReceiptsDir = Directory.CreateDirectory(Path.Combine(tamperDir, "receipts")).FullName;
        var tamperEnv = new MemoryEnvironmentStore();
        var forgedDest = Path.Combine(tamperDir, "ForgedTarget");
        tamperEnv.Set("PATH", forgedDest);
        tamperEnv.Set("CARGO_HOME", forgedDest);
        tamperEnv.Set("PIP_CACHE_DIR", forgedDest);
        var tamperMigrator = new DevCacheMigration(tamperReceiptsDir, tamperEnv, paths);

        var idNonWhitelist = Guid.NewGuid().ToString("N");
        var idMismatchPair = Guid.NewGuid().ToString("N");
        var idNullTool = Guid.NewGuid().ToString("N");
        var idNullEnv = Guid.NewGuid().ToString("N");
        var idGuidMismatch = Guid.NewGuid().ToString("N");
        var idRelativeDest = Guid.NewGuid().ToString("N");
        var idUncDest = Guid.NewGuid().ToString("N");
        var idDriveRootDest = Guid.NewGuid().ToString("N");
        var idTraversalMid = Guid.NewGuid().ToString("N");
        var idTraversalEnd = Guid.NewGuid().ToString("N");
        var guidFormatMismatch = Guid.NewGuid();
        var idGuidFormatFile = guidFormatMismatch.ToString("D");
        var idGuidFormatJson = guidFormatMismatch.ToString("N");
        var idMalformed = Guid.NewGuid().ToString("N");

        WriteForgedReceipt(tamperReceiptsDir, idNonWhitelist, idNonWhitelist, "pip", "PATH", forgedDest);
        WriteForgedReceipt(tamperReceiptsDir, idMismatchPair, idMismatchPair, "pip", "CARGO_HOME", forgedDest);
        WriteForgedReceipt(tamperReceiptsDir, idNullTool, idNullTool, null, "PIP_CACHE_DIR", forgedDest);
        WriteForgedReceipt(tamperReceiptsDir, idNullEnv, idNullEnv, "pip", null, forgedDest);
        WriteForgedReceipt(tamperReceiptsDir, idGuidMismatch, Guid.NewGuid().ToString("N"), "pip", "PIP_CACHE_DIR", forgedDest);
        WriteForgedReceipt(tamperReceiptsDir, idRelativeDest, idRelativeDest, "pip", "PIP_CACHE_DIR", @"relative\cache");
        WriteForgedReceipt(tamperReceiptsDir, idUncDest, idUncDest, "pip", "PIP_CACHE_DIR", @"\\server\share\cache");
        WriteForgedReceipt(tamperReceiptsDir, idDriveRootDest, idDriveRootDest, "pip", "PIP_CACHE_DIR", @"C:\");
        WriteForgedReceipt(tamperReceiptsDir, idTraversalMid, idTraversalMid, "pip", "PIP_CACHE_DIR", @"C:\foo\..\bar");
        WriteForgedReceipt(tamperReceiptsDir, idTraversalEnd, idTraversalEnd, "pip", "PIP_CACHE_DIR", @"C:\foo\bar\..");
        WriteForgedReceipt(tamperReceiptsDir, idGuidFormatFile, idGuidFormatJson, "pip", "PIP_CACHE_DIR", forgedDest);
        File.WriteAllText(Path.Combine(tamperReceiptsDir, idMalformed + ".json"), "{not-valid-json");

        var tamperHistory = tamperMigrator.History();
        Require(tamperHistory.Count == 11,
            "All 11 deserializable tampered receipts must remain visible in History(), got " + tamperHistory.Count);
        foreach (var item in tamperHistory)
        {
            Require(item.Invalid && !item.CanRollback && item.StatusLabel == "回执无效（不可回滚）",
                "Invalid receipt " + item.Id + " must be marked Invalid, non-rollbackable, and carry invalid status label.");
        }

        foreach (var badId in new[] { idNonWhitelist, idMismatchPair, idNullTool, idNullEnv, idGuidMismatch, idRelativeDest, idUncDest, idDriveRootDest, idTraversalMid, idTraversalEnd, idGuidFormatFile, idMalformed })
        {
            Expect<InvalidOperationException>(() => tamperMigrator.Rollback(badId, null),
                "Rollback must reject tampered or invalid receipt " + badId);
        }
        Require(tamperEnv.Get("PATH") == forgedDest &&
            tamperEnv.Get("CARGO_HOME") == forgedDest &&
            tamperEnv.Get("PIP_CACHE_DIR") == forgedDest,
            "Rejected tampered rollbacks must never modify PATH, CARGO_HOME, or PIP_CACHE_DIR.");

        // 9. .restored marker commit failure compensation and subsequent clean rollback.
        var compDir = Directory.CreateDirectory(Path.Combine(fixture, "comp-checks")).FullName;
        var compReceiptsDir = Path.Combine(compDir, "receipts");
        var compTarget = Directory.CreateDirectory(Path.Combine(compDir, "Moved")).FullName;
        var compEnv = new MemoryEnvironmentStore();
        var prevNuget = Path.Combine(compDir, "OriginalNuget");
        var nugetSource = Directory.CreateDirectory(prevNuget).FullName;
        File.WriteAllBytes(Path.Combine(nugetSource, "pkg.nupkg"), new byte[48]);
        compEnv.Set("NUGET_PACKAGES", prevNuget);

        var failingMigrator = new DevCacheMigration(compReceiptsDir, compEnv, paths, null, (tmp, target) =>
        {
            throw new IOException("simulated marker commit failure");
        });
        var nugetPlan = failingMigrator.Prepare("nuget", compTarget, CancellationToken.None);
        var nugetReceipt = failingMigrator.Execute(nugetPlan, CancellationToken.None);
        Require(compEnv.Get("NUGET_PACKAGES") == nugetReceipt.Destination,
            "Execute must update NUGET_PACKAGES before compensation test.");

        var commitEx = ExpectAndReturn<IOException>(
            () => failingMigrator.Rollback(nugetReceipt.Id, nugetReceipt),
            "Marker commit failure must propagate IOException.");
        Require(commitEx.Message.Contains("补偿恢复") &&
            commitEx.Message.Contains(nugetReceipt.EnvVar) &&
            commitEx.Message.Contains(nugetReceipt.Destination),
            "Marker commit IOException must report compensation state and destination.");
        Require(compEnv.Get("NUGET_PACKAGES") == nugetReceipt.Destination,
            "Failed marker commit must compensate NUGET_PACKAGES back to receipt.Destination.");
        Require(!File.Exists(nugetReceipt.ReceiptPath + ".restored") &&
            Directory.GetFiles(compReceiptsDir, "*.tmp").Length == 0,
            "Failed marker commit must leave neither .restored nor .restored.tmp behind.");

        var compHistory = failingMigrator.History();
        Require(compHistory.Count == 1 && !compHistory[0].Restored && compHistory[0].CanRollback,
            "After compensated marker failure, receipt must remain un-restored and rollbackable.");

        var livePublisher = new DevCacheMigration(compReceiptsDir, compEnv, paths);
        string replacedMarker = null;
        compEnv.BeforeSet = (key, value) =>
        {
            if (value != prevNuget) return;
            replacedMarker = Directory.GetFiles(compReceiptsDir, "*.tmp").Single();
            File.Move(replacedMarker, replacedMarker + ".saved");
            File.WriteAllText(replacedMarker, "foreign marker");
        };
        try
        {
            Expect<IOException>(() => livePublisher.Rollback(nugetReceipt.Id, nugetReceipt),
                "A swapped marker was published.");
        }
        finally { compEnv.BeforeSet = null; }
        Require(!File.Exists(nugetReceipt.ReceiptPath + ".restored") && compEnv.Get("NUGET_PACKAGES") == nugetReceipt.Destination &&
            File.ReadAllText(replacedMarker) == "foreign marker" && File.Exists(replacedMarker + ".saved"),
            "Swapped marker was published or removed, or compensation failed.");
        File.Delete(replacedMarker);
        File.Delete(replacedMarker + ".saved");
        Console.WriteLine("PASS: HARDEN developer cache marker publication verifies the staged identity by handle.");
        string replacedTemp = null;
        var manual = Path.Combine(compDir, "manual");
        var concurrentRollback = new DevCacheMigration(compReceiptsDir, compEnv, paths, null, (tmp, target) =>
        {
            compEnv.Set("NUGET_PACKAGES", manual);
            File.Move(tmp, tmp + ".saved");
            File.WriteAllText(tmp, "foreign");
            replacedTemp = tmp;
            throw new IOException("simulated commit failure");
        });
        Expect<IOException>(() => concurrentRollback.Rollback(nugetReceipt.Id, nugetReceipt), "Report concurrent marker failure.");
        Require(compEnv.Get("NUGET_PACKAGES") == manual && File.ReadAllText(replacedTemp) == "foreign",
            "Compensation must preserve external env changes and replaced temp files.");
        compEnv.Set("NUGET_PACKAGES", nugetReceipt.Destination);
        var reservedTemp = nugetReceipt.ReceiptPath + ".restored.tmp";
        File.WriteAllText(reservedTemp, "reserved");
        Directory.CreateDirectory(nugetReceipt.ReceiptPath + ".tmp");
        var initialReceipt = File.ReadAllText(nugetReceipt.ReceiptPath);
        var recoveryMigrator = new DevCacheMigration(compReceiptsDir, compEnv, paths);
        var recoveredReceipt = recoveryMigrator.Rollback(nugetReceipt.Id, nugetReceipt);
        Require(File.ReadAllText(reservedTemp) == "reserved" && initialReceipt == File.ReadAllText(nugetReceipt.ReceiptPath)
            && recoveryMigrator.History()[0].Restored, "Committed marker suffices without overwriting existing files.");
        Require(recoveredReceipt.Restored && compEnv.Get("NUGET_PACKAGES") == prevNuget &&
            File.Exists(nugetReceipt.ReceiptPath + ".restored"),
            "Normal DevCacheMigration instance must cleanly complete Rollback() after prior compensated failure.");
        var reloaded = new DevCacheMigration(compReceiptsDir, compEnv, paths).History().Single();
        Require(!String.IsNullOrEmpty(recoveredReceipt.RestoredAtUtc) &&
            reloaded.RestoredAtUtc == recoveredReceipt.RestoredAtUtc && !reloaded.CanRollback,
            "Reloading history must retain the exact UTC rollback time from the committed marker.");
        File.WriteAllText(nugetReceipt.ReceiptPath + ".restored", "invalid timestamp");
        var damaged = recoveryMigrator.History().Single();
        Require(damaged.Restored && !damaged.CanRollback && damaged.RestoredAtUtc == null,
            "A damaged timestamp must not hide the record or permit repeat rollback.");

        foreach (string mode in new[] { "restored", "unchanged", "external", "unknown" })
        {
            var work = Directory.CreateDirectory(Path.Combine(fixture, "rollback-" + mode)).FullName;
            var srcCache = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
            var dstCache = Directory.CreateDirectory(Path.Combine(work, "target")).FullName;
            File.WriteAllText(Path.Combine(srcCache, "payload"), "data");
            var store = new MemoryEnvironmentStore();
            store.Set("PIP_CACHE_DIR", srcCache);
            var instance = new DevCacheMigration(Path.Combine(work, "receipts"), store, paths);
            var moved = instance.Execute(instance.Prepare("pip", dstCache, CancellationToken.None), CancellationToken.None);
            store.BeforeSet = (key, value) =>
            {
                if (mode == "restored") store.Values[key] = value;
                if (mode == "external") store.Values[key] = work;
                if (mode == "unknown") store.RejectRead = true;
                throw new IOException("fixture late failure");
            };
            if (mode == "restored")
            {
                Require(instance.Rollback(moved.Id, moved).Restored && instance.History().Single().Restored,
                    "Committed rollback lost marker.");
                var from = Directory.CreateDirectory(Path.Combine(work, "portable", "dev-cache-migrations")).FullName;
                var destination = Path.Combine(work, "installed");
                string receiptName = Path.GetFileName(moved.ReceiptPath);
                File.Copy(moved.ReceiptPath, Path.Combine(from, receiptName));
                Require(PortableDataImporter.Import(Path.GetDirectoryName(from), destination, store).CopiedFiles == 1,
                    "Dev receipt fixture import.");
                File.Copy(moved.ReceiptPath + ".restored", Path.Combine(from, receiptName + ".restored"));
                store.Values[moved.EnvVar] = moved.Destination;
                Require(PortableDataImporter.Import(Path.GetDirectoryName(from), destination, store).CopiedFiles == 0,
                    "Active cache must not receive a restored marker.");
                store.Values[moved.EnvVar] = srcCache;
                Require(PortableDataImporter.Import(Path.GetDirectoryName(from), destination, store).CopiedFiles == 1,
                    "Verified restored cache marker must be recoverable.");
            }
            else
            {
                var failure = ExpectAndReturn<IOException>(() => instance.Rollback(moved.Id, moved), "Must surface failure.");
                store.RejectRead = false;
                Require(failure.Message.Contains(mode == "external" ? "外部" : mode == "unknown" ? "无法回读" : "迁移值") &&
                    !instance.History().Single().Restored, "Incorrect rollback status: " + mode);
            }
        }
        Console.WriteLine("PASS: 09 rollback late errors and four readback states.");
        DevCachePublishFailureChecks(fixture, paths);

        // 10. Rollback when original directory was moved/deleted emits a clear warning while still restoring env var.
        var missingOrigDir = Directory.CreateDirectory(Path.Combine(fixture, "DeletedOriginalUv")).FullName;
        File.WriteAllBytes(Path.Combine(missingOrigDir, "uv.bin"), new byte[64]);
        var missingOrigTarget = Directory.CreateDirectory(Path.Combine(fixture, "MissingOrigTarget")).FullName;
        var missingEnv = new MemoryEnvironmentStore();
        missingEnv.Set("UV_CACHE_DIR", missingOrigDir);
        var missingMigrator = new DevCacheMigration(Path.Combine(fixture, "missing-orig-receipts"), missingEnv, paths);
        var missingPlan = missingMigrator.Prepare("uv", missingOrigTarget, CancellationToken.None);
        var missingReceipt = missingMigrator.Execute(missingPlan, CancellationToken.None);
        Directory.Delete(missingOrigDir, true);
        var missingRolled = missingMigrator.Rollback(missingReceipt.Id, missingReceipt);
        Require(missingRolled.Restored && missingEnv.Get("UV_CACHE_DIR") == missingOrigDir &&
            missingRolled.RestoredDirectoryMissing && !String.IsNullOrEmpty(missingRolled.RollbackWarning) &&
            missingRolled.RollbackWarning.Contains(missingOrigDir) && missingRolled.RollbackWarning.Contains("不存在"),
            "Rollback to a deleted original directory must restore env var and surface a clear missing-directory warning.");

        // 11. ReadProtectedReceipts must skip rolled-back records with .restored marker, and PortableCopy gates trailing/non-ASCII bounds.
        var protDir = Directory.CreateDirectory(Path.Combine(fixture, "prot-after-rollback")).FullName;
        var protSrc = Directory.CreateDirectory(Path.Combine(protDir, "uv-src")).FullName;
        File.WriteAllBytes(Path.Combine(protSrc, "pkg.bin"), new byte[64]);
        var protDestParent = Directory.CreateDirectory(Path.Combine(protDir, "uv-dest")).FullName;
        var protReceipts = Path.Combine(protDir, "receipts");
        var protEnv = new MemoryEnvironmentStore();
        protEnv.Set("UV_CACHE_DIR", protSrc);
        var protMigrator = new DevCacheMigration(protReceipts, protEnv, paths);
        var protPlan = protMigrator.Prepare("uv", protDestParent, CancellationToken.None);
        var protReceipt = protMigrator.Execute(protPlan, CancellationToken.None);
        var protDataDir = Path.Combine(protDir, "data");
        Require(protMigrator.ReadProtectedReceipts().Count == 1 &&
            DirectoryProtection.Read(null, protMigrator, protDataDir).Contains(protSrc) &&
            DirectoryProtection.Read(null, protMigrator, protDataDir).Contains(protReceipt.Destination),
            "Active DevCacheMigration receipt must protect both Source and Destination.");
        var fakeMarker = protReceipt.ReceiptPath + ".restored";
        File.WriteAllText(fakeMarker, "unknown");
        Require(DirectoryProtection.Read(null, protMigrator, protDataDir).IsUnverifiable &&
            !protMigrator.History().Single().CanRollback, "Corrupt rollback marker released cache protection.");
        File.WriteAllText(fakeMarker, DateTime.UtcNow.ToString("o"));
        Require(protMigrator.ReadProtectedReceipts().Count == 1 && protMigrator.History().Single().Invalid,
            "Restored marker overrode a still active cache path.");
        WriteDirectoryAds(fakeMarker + ":Other", "extra");
        Expect<IOException>(() => protMigrator.ReadProtectedReceipts(), "Unsafe marker released cache protection.");
        Expect<IOException>(() => protMigrator.Rollback(protReceipt.Id, protReceipt), "Unverified marker allowed rollback.");
        Require(protEnv.Get("UV_CACHE_DIR") == protReceipt.Destination, "Unsafe marker changed cache settings.");
        DeleteDirectoryAds(fakeMarker + ":Other");
        File.Delete(fakeMarker);
        Console.WriteLine("PASS: HARDEN cache rollback markers cannot override an active environment or silently release protection.");
        protMigrator.Rollback(protReceipt.Id, protReceipt);
        Require(protMigrator.ReadProtectedReceipts().Count == 0 &&
            !DirectoryProtection.Read(null, protMigrator, protDataDir).Contains(protSrc) &&
            !DirectoryProtection.Read(null, protMigrator, protDataDir).Contains(protReceipt.Destination),
            "Rolled-back DevCacheMigration receipt (.restored) must no longer lock original or destination directories.");

        Require(PortableCopy.Within(@"C:\SampleRoot\", @"C:\SampleRoot") &&
            PortableCopy.Within(@"C:\SampleRoot\", @"C:\SampleRoot\sub\file.txt") &&
            !PortableCopy.Within(@"C:\SampleRoot\", @"C:\SampleRoot2\file.txt"),
            "PortableCopy.Within must normalize trailing backslashes safely.");
        Expect<IOException>(() => PortableCopy.LocalPath(@"中:\NonAsciiDrive\test"),
            "PortableCopy.LocalPath must reject non-ASCII drive letters.");

        Console.WriteLine("PASS: isolated dev-cache migration enforces overlap/space/reparse gates, copies+verifies, persists receipts, and rolls back env vars safely.");
    }

    private static void DevCachePublishFailureChecks(string fixture, DevCacheEnvironmentPaths paths)
    {
        foreach (var mode in new[] { "retry", "replaced", "foreign", "committed", "concurrent" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(fixture, "publish-" + mode)).FullName;
            var source = Directory.CreateDirectory(Path.Combine(dir, "source")).FullName;
            var target = Directory.CreateDirectory(Path.Combine(dir, "target")).FullName;
            File.WriteAllText(Path.Combine(source, "payload"), "original");
            var env = new MemoryEnvironmentStore();
            env.Set("PIP_CACHE_DIR", source);
            var migration = new DevCacheMigration(Path.Combine(dir, "receipts"), env, paths);
            var plan = migration.Prepare("pip", target, CancellationToken.None);
            var manual = Path.Combine(dir, "manual");
            env.BeforeSet = (name, destination) =>
            {
                if (mode == "replaced")
                {
                    Directory.Move(destination, destination + ".saved");
                    Directory.CreateDirectory(destination);
                }
                if (mode == "replaced" || mode == "foreign")
                    File.WriteAllText(Path.Combine(destination, "external"), "preserve");
                if (mode == "committed") env.Values[name] = destination;
                if (mode == "concurrent") env.Values[name] = manual;
                throw new IOException("Simulated late write failure.");
            };
            var failure = ExpectAndReturn<IOException>(() => migration.Execute(plan, CancellationToken.None),
                "A failed configuration commit must be reported.");
            env.BeforeSet = null;
            Require(File.ReadAllText(Path.Combine(source, "payload")) == "original", "Keep original cache.");
            var pending = Directory.GetDirectories(target, ".DiskDesk-*-pending");
            if (mode == "retry")
            {
                Require(!Directory.Exists(plan.Destination) && pending.Length == 1 && failure.Message.Contains(pending[0]) &&
                    File.ReadAllText(Path.Combine(pending[0], "payload")) == "original" &&
                    env.Get(plan.EnvVar) == source && migration.History().Count == 0, "Park only the verified unused copy.");
                var retryPlan = migration.Prepare("pip", target, CancellationToken.None);
                var result = migration.Execute(retryPlan, CancellationToken.None);
                Require(result.Destination == plan.Destination && env.Get(plan.EnvVar) == result.Destination &&
                    migration.History().Single().CanRollback && Directory.Exists(pending[0]), "Retry at the same path without losing the parked copy.");
                continue;
            }
            Require(pending.Length == 0 && Directory.Exists(plan.Destination), "Do not move an uncertain or active target.");
            if (mode == "committed")
                Require(env.Get(plan.EnvVar) == plan.Destination && migration.History().Single().CanRollback,
                    "Keep the live destination and its receipt if a setter throws after writing.");
            else if (mode == "concurrent")
                Require(env.Get(plan.EnvVar) == manual, "Do not overwrite a concurrent edit.");
            else
                Require(File.ReadAllText(Path.Combine(plan.Destination, "external")) == "preserve",
                    "Do not alter a replacement directory or newly added files.");
        }
        Console.WriteLine("PASS: late cache publication failures, safe retry, changed targets, live destinations and rollback timestamps.");
    }

    private static void WriteForgedReceipt(string receiptsDir, string fileStem, string id, string toolId, string envVar, string destination)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("{");
        sb.Append("\"Id\":").Append(JsonStringOrNull(id)).Append(",");
        sb.Append("\"ToolId\":").Append(JsonStringOrNull(toolId)).Append(",");
        sb.Append("\"ToolName\":\"forged\",");
        sb.Append("\"EnvVar\":").Append(JsonStringOrNull(envVar)).Append(",");
        sb.Append("\"PreviousValue\":null,");
        sb.Append("\"HadPreviousValue\":false,");
        sb.Append("\"Source\":\"C:\\\\forged-src\",");
        sb.Append("\"Destination\":").Append(JsonStringOrNull(destination)).Append(",");
        sb.Append("\"Bytes\":64,");
        sb.Append("\"FileCount\":1,");
        sb.Append("\"MigratedAtUtc\":\"2026-12-12T00:00:00.0000000Z\",");
        sb.Append("\"Status\":\"Applied\",");
        sb.Append("\"RestoredAtUtc\":null");
        sb.Append("}");
        File.WriteAllText(Path.Combine(receiptsDir, fileStem + ".json"), sb.ToString());
    }

    private static void CloudRecallMigrationChecks(string root)
    {
        var work = Directory.CreateDirectory(Path.Combine(root, "CloudRecallChecks")).FullName;
        var dstRoot = Directory.CreateDirectory(Path.Combine(work, "Targets")).FullName;
        var srcDir = Directory.CreateDirectory(Path.Combine(work, "AppSource")).FullName;
        var srcSub = Directory.CreateDirectory(Path.Combine(srcDir, "Sub")).FullName;
        var srcFile = Path.Combine(srcSub, "payload.bin");
        File.WriteAllBytes(srcFile, new byte[] { 10, 20, 30, 40 });

        var backupDir = Directory.CreateDirectory(Path.Combine(work, "BackupDir")).FullName;
        var backupSub = Directory.CreateDirectory(Path.Combine(backupDir, "Nested")).FullName;
        var backupFile = Path.Combine(backupSub, "old.dat");
        File.WriteAllBytes(backupFile, new byte[] { 1, 2, 3, 4 });

        uint[] masks = new uint[] { 0x40000U, 0x400000U, 0x440000U };
        int contentReads = 0;
        CopyObject.TestOnContentRead = () => Interlocked.Increment(ref contentReads);
        try
        {
            foreach (uint mask in masks)
            {
                // 1. Source file carries cloud recall attribute during Prepare -> zero content reads.
                Interlocked.Exchange(ref contentReads, 0);
                CopyObject.TestAttributeOverride = p => String.Equals(p, srcFile, StringComparison.OrdinalIgnoreCase) ? (uint?)mask : null;
                Expect<IOException>(() => PortableCopy.Prepare(srcDir, dstRoot, CancellationToken.None),
                    "NEW-05: Prepare must reject file with cloud recall attribute 0x" + mask.ToString("X"));
                Require(Interlocked.CompareExchange(ref contentReads, 0, 0) == 0, "NEW-05: File attribute rejection must occur with 0 content reads.");

                // 2. Source directory carries cloud recall attribute -> Prepare and ReadPlainDirectoryNoAds must reject with 0 reads.
                CopyObject.TestAttributeOverride = p => String.Equals(p, srcSub, StringComparison.OrdinalIgnoreCase) ? (uint?)mask : null;
                Expect<IOException>(() => PortableCopy.Prepare(srcDir, dstRoot, CancellationToken.None),
                    "NEW-05: Prepare must reject directory with cloud recall attribute 0x" + mask.ToString("X"));
                Expect<IOException>(() => CopyObject.ReadPlainDirectoryNoAds(srcSub),
                    "NEW-05: ReadPlainDirectoryNoAds must reject directory with cloud recall attribute 0x" + mask.ToString("X"));
                Require(Interlocked.CompareExchange(ref contentReads, 0, 0) == 0, "NEW-05: Directory rejection must trigger 0 content reads.");

                // 3. Post-preview mutation: Prepare succeeds clean, then cloud recall attribute appears before Execute.
                CopyObject.TestAttributeOverride = null;
                var plan = PortableCopy.Prepare(srcDir, Directory.CreateDirectory(Path.Combine(dstRoot, "Run-" + mask.ToString("X"))).FullName,
                    CancellationToken.None);
                Interlocked.Exchange(ref contentReads, 0);
                CopyObject.TestAttributeOverride = p => String.Equals(p, srcFile, StringComparison.OrdinalIgnoreCase) ? (uint?)mask : null;
                Expect<IOException>(() => PortableCopy.Execute(plan, CancellationToken.None, null),
                    "NEW-05: Post-preview cloud attribute flip must stop Execute cleanly.");
                Require(Interlocked.CompareExchange(ref contentReads, 0, 0) == 0 && !Directory.Exists(plan.Destination),
                    "NEW-05: Post-preview cloud recall flip must leave destination clean with 0 content reads.");

                // 4. Backup verification and deletion reject cloud recall attributes on both backup file and directory.
                CopyObject.TestAttributeOverride = null;
                long alloc;
                var cleanFileStamp = CopyObject.ReadBackupEntry(backupFile, false, out alloc);
                var cleanDirStamp = CopyObject.ReadBackupEntry(backupSub, true, out alloc);

                CopyObject.TestAttributeOverride = p => String.Equals(p, backupFile, StringComparison.OrdinalIgnoreCase) ? (uint?)mask : null;
                Expect<IOException>(() => CopyObject.ReadBackupEntry(backupFile, false, out alloc),
                    "NEW-05: ReadBackupEntry must reject cloud-recalled backup file.");
                Require(!CopyObject.RemoveBackupEntry(backupFile, false, cleanFileStamp) && File.Exists(backupFile),
                    "NEW-05: RemoveBackupEntry must refuse deleting cloud-recalled backup file.");

                CopyObject.TestAttributeOverride = p => String.Equals(p, backupSub, StringComparison.OrdinalIgnoreCase) ? (uint?)mask : null;
                Expect<IOException>(() => CopyObject.ReadBackupEntry(backupSub, true, out alloc),
                    "NEW-05: ReadBackupEntry must reject cloud-recalled backup directory.");
                Require(!CopyObject.RemoveBackupEntry(backupSub, true, cleanDirStamp) && Directory.Exists(backupSub),
                    "NEW-05: RemoveBackupEntry must refuse deleting cloud-recalled backup directory.");
            }
        }
        finally
        {
            CopyObject.TestAttributeOverride = null;
            CopyObject.TestOnContentRead = null;
        }
        Console.WriteLine("PASS: NEW-05 cloud recall attributes (0x40000/0x400000/combined) blocked across copy, directory, post-preview, and backup checks with 0 reads.");
    }

    private sealed class P1MemoryEnvStore : IUserEnvironmentStore
    {
        private readonly System.Collections.Generic.Dictionary<string, string> values =
            new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string Get(string name)
        {
            string value;
            return values.TryGetValue(name, out value) ? value : null;
        }

        public void Set(string name, string value)
        {
            if (value == null) values.Remove(name);
            else values[name] = value;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateTestHardLink(string newPath, string existingPath, IntPtr security);

    private static void P1MigrationAndPartitionChecks(string root)
    {
        var work = Path.Combine(root, "P1MigrationChecks");
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(identity.User);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            Directory.CreateDirectory(work, security);
        }

        // BUG-05: PortableCopy & Win32Migration reject hardlinked files (intra-dir, external, and post-preview), and History matches CanClean.
        var b5Dst = Directory.CreateDirectory(Path.Combine(work, "B5Target")).FullName;
        var b5Intra = Directory.CreateDirectory(Path.Combine(work, "B5Intra")).FullName;
        var b5IntraA = Path.Combine(b5Intra, "a.dat");
        File.WriteAllText(b5IntraA, "shared intra");
        var b5IntraB = Path.Combine(b5Intra, "b.dat");
        Require(CreateTestHardLink(b5IntraB, b5IntraA, IntPtr.Zero), "Create intra-dir hardlink fixture.");
        Expect<IOException>(() => PortableCopy.Prepare(b5Intra, b5Dst, CancellationToken.None),
            "BUG-05: Intra-directory hardlink must be rejected at Prepare.");
        Require(File.Exists(b5IntraA) && File.Exists(b5IntraB), "BUG-05: Intra-dir originals must stay intact.");

        var b5ExtOutside = Directory.CreateDirectory(Path.Combine(work, "B5Outside")).FullName;
        var b5ExtOutsideFile = Path.Combine(b5ExtOutside, "outside.dat");
        File.WriteAllText(b5ExtOutsideFile, "shared outside");
        var b5ExtSrc = Directory.CreateDirectory(Path.Combine(work, "B5ExtSrc")).FullName;
        var b5ExtLink = Path.Combine(b5ExtSrc, "inside.dat");
        Require(CreateTestHardLink(b5ExtLink, b5ExtOutsideFile, IntPtr.Zero), "Create external hardlink fixture.");
        Expect<IOException>(() => PortableCopy.Prepare(b5ExtSrc, b5Dst, CancellationToken.None),
            "BUG-05: External shared hardlink must be rejected at Prepare.");
        Require(File.Exists(b5ExtOutsideFile) && File.Exists(b5ExtLink), "BUG-05: External hardlink originals must stay intact.");

        // Post-preview hardlink added before Execute must also be rejected without creating destination.
        var b5LateSrc = Directory.CreateDirectory(Path.Combine(work, "B5LateSrc")).FullName;
        var b5LateFile = Path.Combine(b5LateSrc, "app.bin");
        File.WriteAllText(b5LateFile, "clean at preview");
        var b5LatePlan = PortableCopy.Prepare(b5LateSrc, b5Dst, CancellationToken.None);
        var b5LateExternalLink = Path.Combine(b5ExtOutside, "late-link.bin");
        Require(CreateTestHardLink(b5LateExternalLink, b5LateFile, IntPtr.Zero), "Create post-preview hardlink.");
        Expect<IOException>(() => PortableCopy.Execute(b5LatePlan, CancellationToken.None, null),
            "BUG-05: Post-preview hardlink must be rejected before publishing destination.");
        Require(!Directory.Exists(b5LatePlan.Destination) && File.Exists(b5LateFile) && File.Exists(b5LateExternalLink),
            "BUG-05: Failed post-preview hardlink migration must leave destination absent and source intact.");

        // Backup containing hardlink must report CanClean == false in History (consistent with PreviewBackupCleanup).
        var b5Scope = Directory.CreateDirectory(Path.Combine(work, "B5Scope")).FullName;
        var b5AppDir = Directory.CreateDirectory(Path.Combine(b5Scope, "LinkApp")).FullName;
        var b5AppFile = Path.Combine(b5AppDir, "data.bin");
        File.WriteAllText(b5AppFile, "payload");
        var b5App = new InstalledApp { Key = "CurrentUser|Registry64|b5-link-app", Name = "LinkApp", Version = "1.0", Location = b5AppDir };
        var b5Apps = new[] { b5App };
        var b5Journal = Path.Combine(work, "b5-journal");
        var b5Mig = new Win32Migration(b5Journal, b5Scope, p => { });
        var b5WinPlan = Win32MigrationPlan.Create(b5Apps, b5App.Key, null, b5Dst, CancellationToken.None);
        var b5Receipt = b5Mig.Execute(b5WinPlan, t => b5Apps, CancellationToken.None, null);
        Directory.Move(b5Receipt.Backup, b5Receipt.CleaningBackup);
        var b5ExtraHardlink = Path.Combine(b5ExtOutside, "backup-hl.bin");
        Require(CreateTestHardLink(b5ExtraHardlink, Path.Combine(b5Receipt.CleaningBackup, "data.bin"), IntPtr.Zero),
            "Create hardlink to cleaning backup file.");
        var b5Hist = b5Mig.History(t => b5Apps, CancellationToken.None).Single();
        Require(!b5Hist.CanClean && b5Hist.Status == "副本内容异常",
            "BUG-05: CleaningBackup containing a hardlink must report CanClean=false consistent with PreviewBackupCleanup.");
        Console.WriteLine("PASS: BUG-05 hardlink rejection across intra-dir, external, post-preview, and backup cleanup history.");

        // BUG-06: Drive letter change blocked when active Win32 migration / backup / dev-cache env references target drive.
        var b6Part = new PartitionResizeState
        {
            DiskNumber = 2,
            PartitionNumber = 1,
            DiskId = "disk-b6",
            DevicePath = @"\\?\scsi#disk#b6",
            PartitionId = "{11111111-2222-3333-4444-555555555555}",
            Letter = "D:",
            Offset = 1024L * 1024,
            Bytes = 1024L * 1024 * 1024,
            Eligible = true,
            Boot = false,
            Unencrypted = true,
            HasPaging = false
        };
        Expect<InvalidOperationException>(() => ChangeDriveLetterPlan.Create(b6Part, 'E', new[] { 'E' },
            letter => "盘符 " + letter + " 被活跃迁移占用"), "BUG-06: ChangeDriveLetterPlan.Create must fail-closed on active reference.");
        bool b6VerifyFlag = false;
        var b6Plan = ChangeDriveLetterPlan.Create(b6Part, 'E', new[] { 'E' },
            letter => b6VerifyFlag ? "盘符 " + letter + " 在执行前被占用" : null);
        b6VerifyFlag = true;
        Expect<InvalidOperationException>(() => b6Plan.Verify(b6Part, new[] { 'E' }),
            "BUG-06: ChangeDriveLetterPlan.Verify must re-check volume usage before execution.");

        var b6Journal = Directory.CreateDirectory(Path.Combine(work, "b6-win32-journal")).FullName;
        var b6CacheDir = Directory.CreateDirectory(Path.Combine(work, "b6-dev-caches")).FullName;
        var b6Env = new P1MemoryEnvStore();
        var b6Win32 = new Win32Migration(b6Journal, b5Scope, p => { });
        var b6Caches = new DevCacheMigration(b6CacheDir, b6Env);
        string testDrive = Path.GetPathRoot(work).Substring(0, 2);
        char testDriveChar = testDrive[0];

        // Case 1: active Win32 receipt pointing to testDrive destination (backup present).
        var b6Id = Guid.NewGuid();
        var b6Src = Directory.CreateDirectory(Path.Combine(b5Scope, "B6Src")).FullName;
        var b6Dst = Directory.CreateDirectory(Path.Combine(work, "B6Dst")).FullName;
        var b6Backup = Win32MigrationReceipt.WorkPath(b6Src, b6Id, "-backup");
        Directory.CreateDirectory(b6Backup);
        var b6ReceiptPath = Path.Combine(b6Journal, b6Id.ToString("N") + ".json");
        var hex48a = new string('A', 48);
        var hex48b = new string('B', 48);
        var hex48c = new string('C', 48);
        var b6Json = "{\"Id\":\"" + b6Id.ToString("D") + "\",\"AppKey\":\"CurrentUser|Registry64|b6-app\",\"Fingerprint\":\"fp\",\"Version\":\"1\",\"Publisher\":\"p\",\"Name\":\"B6App\",\"Source\":" +
            JsonStringOrNull(b6Src) + ",\"Destination\":" + JsonStringOrNull(b6Dst) + ",\"SourceKey\":\"" + hex48a + "\",\"DestinationKey\":\"" + hex48b + "\",\"LinkKey\":\"" + hex48c + "\"}";
        File.WriteAllText(b6ReceiptPath, b6Json);
        var b6Block1 = DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches);
        Require(b6Block1 != null && b6Block1.Contains("B6App"),
            "BUG-06: Active migration with backup on target drive must block drive-letter change.");

        // Case 2: cleaned backup (.cleaned marker, live destination remains on target drive).
        Directory.Delete(b6Backup);
        File.WriteAllText(b6ReceiptPath + ".cleaned", "");
        var b6Block2 = DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches);
        Require(b6Block2 != null && b6Block2.Contains("B6App") && b6Block2.Contains("副本已清理"),
            "BUG-06: Cleaned migration with live destination on target drive must still block drive-letter change.");

        // Case 3: interrupted cleanup / parked link.
        File.Delete(b6ReceiptPath + ".cleaned");
        var b6Cleaning = Win32MigrationReceipt.WorkPath(b6Src, b6Id, "-cleanup");
        Directory.CreateDirectory(b6Cleaning);
        var b6Block3 = DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches);
        Require(b6Block3 != null && b6Block3.Contains("B6App") && b6Block3.Contains("清理未完成"),
            "BUG-06: Interrupted cleanup backup on target drive must block drive-letter change.");
        Directory.Delete(b6Cleaning);

        // Case 4: completed rollback (.restored marker, no backup/cleaning/parked/reparse).
        File.WriteAllText(b6ReceiptPath + ".restored", "");
        Require(DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches) == null,
            "BUG-06: Fully rolled-back migration must no longer block drive-letter change.");

        WriteDirectoryAds(b6ReceiptPath + ".restored:unknown", "keep");
        Require(DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches) != null,
            "An untrusted migration marker released the drive letter.");
        DeleteDirectoryAds(b6ReceiptPath + ".restored:unknown");
        File.WriteAllText(b6ReceiptPath + ".restored", "corrupt");
        Require(DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches) != null,
            "A corrupt migration marker released the drive letter.");
        File.WriteAllText(b6ReceiptPath + ".restored", "");
        Console.WriteLine("PASS: HARDEN conflicting Win32 outcomes and unsafe markers block cleanup, rollback and drive changes.");

        // Case 5: DevCache env var pointing to target drive -> blocked; cleared -> allowed.
        b6Env.Set("PIP_CACHE_DIR", testDriveChar + @":\DevCaches\pip");
        Require(DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches) != null,
            "BUG-06: Active dev-cache env var on target drive must block drive-letter change.");
        b6Env.Set("PIP_CACHE_DIR", null);
        Require(DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches) == null,
            "BUG-06: Clearing dev-cache env var allows drive-letter change.");

        // Case 6: Corrupted receipt JSON -> Fail-Closed blocked.
        File.WriteAllText(Path.Combine(b6Journal, "bad-receipt.json"), "{broken");
        Require(DirectoryProtection.DriveLetterChangeBlock(testDrive, b6Win32, b6Caches) != null,
            "BUG-06: Corrupted receipt must fail-closed and block drive-letter change.");
        Console.WriteLine("PASS: BUG-06 drive-letter change blocked by active migrations, uncleaned/cleaned backups, interrupted states, dev caches, and corrupt receipts.");

        // BUG-07: Distinct 64/32-bit uninstall subkeys with same hive & id stay separate and trigger overlap checks; exact mirrors deduplicate.
        var b7Apps = Inventory.MergeApps(new[]
        {
            new Inventory.RawAppRegistration { Hive = "LocalMachine", View = "Registry64", Id = "DualApp", Name = "DualApp", Publisher = "Acme", Version = "1.0", Location = @"C:\Apps\Dual64" },
            new Inventory.RawAppRegistration { Hive = "LocalMachine", View = "Registry32", Id = "DualApp", Name = "DualApp", Publisher = "Acme", Version = "1.0", Location = @"C:\Apps\Dual32" },
            new Inventory.RawAppRegistration { Hive = "CurrentUser", View = "Registry64", Id = "MirrorApp", Name = "MirrorApp", Publisher = "Acme", Version = "2.0", Location = @"C:\Apps\Mirror" },
            new Inventory.RawAppRegistration { Hive = "CurrentUser", View = "Registry32", Id = "MirrorApp", Name = "MirrorApp", Publisher = "Acme", Version = "2.0", Location = @"C:\Apps\Mirror\" }
        });
        Require(b7Apps.Count == 3 &&
            b7Apps.Any(a => a.Key == "LocalMachine|Registry64|DualApp" && a.Location == @"C:\Apps\Dual64") &&
            b7Apps.Any(a => a.Key == "LocalMachine|Registry32|DualApp" && a.Location == @"C:\Apps\Dual32") &&
            b7Apps.Count(a => a.Name == "MirrorApp") == 1,
            "BUG-07: Different 64/32-bit InstallLocations must both be retained while exact mirror duplicates collapse to one.");
        Expect<IOException>(() => Win32MigrationPlan.CheckConflicts(b7Apps, "LocalMachine|Registry64|DualApp", @"C:\Apps\Dual32\sub"),
            "BUG-07: Conflict check must catch overlapping 32-bit sibling installation directory.");
        Require(Win32MigrationPlan.MatchesAppKey("CurrentUser|Registry64|MirrorApp", "CurrentUser|MirrorApp") &&
            !Win32MigrationPlan.MatchesAppKey("LocalMachine|Registry64|DualApp", "CurrentUser|DualApp"),
            "BUG-07: Legacy 2-part receipt key must match unique 3-part key in the same hive.");
        Console.WriteLine("PASS: BUG-07 uninstall view-aware keys preserve 64/32-bit siblings, deduplicate exact mirrors, and block overlap.");
    }

    private static void Round3MigrationChecks(string root)
    {
        var work = Path.Combine(root, "Round3MigrationChecks");
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(identity.User);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity.User,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            Directory.CreateDirectory(work, security);
        }

        // NEW-02 / BUG-05: Legacy backup with pre-existing internal hardlinks can safely roll back,
        // but cannot be permanently cleaned, rejects external hardlinks & tampering, and new migrations still reject hardlinks.
        var n2Journal = Directory.CreateDirectory(Path.Combine(work, "n2-journal")).FullName;
        var n2Src = Directory.CreateDirectory(Path.Combine(work, "n2-app")).FullName;
        var n2Dst = Directory.CreateDirectory(Path.Combine(work, "n2-dst")).FullName;
        File.WriteAllText(Path.Combine(n2Src, "a.dat"), "legacy-hardlink-content");
        var n2App = new InstalledApp { Key = "CurrentUser|Registry64|LegacyHL", Name = "LegacyHL", Publisher = "Acme", Version = "1.0", Location = n2Src };
        var n2Apps = new[] { n2App };
        var n2Mig = new Win32Migration(n2Journal, work, path => { });
        var n2Plan = Win32MigrationPlan.Create(n2Apps, n2App.Key, "", n2Dst, CancellationToken.None);
        var n2Receipt = n2Mig.Execute(n2Plan, token => n2Apps, CancellationToken.None, null);

        // Turn backup into a legacy internal-hardlink backup (a.dat <-> b.dat) and mirror independent b.dat in Destination.
        var bkpA = Path.Combine(n2Receipt.Backup, "a.dat");
        var bkpB = Path.Combine(n2Receipt.Backup, "b.dat");
        Require(CreateTestHardLink(bkpB, bkpA, IntPtr.Zero), "Create internal backup hardlink.");
        File.WriteAllText(Path.Combine(n2Receipt.Destination, "b.dat"), "legacy-hardlink-content");
        bool hasHl;
        var legacyStamps = PortableCopy.ReadTreeStampsForLegacyBackup(n2Receipt.Backup, CancellationToken.None, out hasHl);
        Require(hasHl, "Legacy backup reader must detect internal hardlinks.");
        string legacyFp = PortableCopy.Fingerprint(legacyStamps);
        var receiptJsonPath = Path.Combine(n2Journal, n2Receipt.Id.ToString("N") + ".json");
        var legacyJson = "{" +
            "\"Id\":\"" + n2Receipt.Id.ToString("D") + "\"," +
            "\"AppKey\":" + JsonStringOrNull(n2Receipt.AppKey) + "," +
            "\"Fingerprint\":" + JsonStringOrNull(legacyFp) + "," +
            "\"Version\":" + JsonStringOrNull(n2Receipt.Version) + "," +
            "\"Publisher\":" + JsonStringOrNull(n2Receipt.Publisher) + "," +
            "\"Name\":" + JsonStringOrNull(n2Receipt.Name) + "," +
            "\"Source\":" + JsonStringOrNull(n2Receipt.Source) + "," +
            "\"Destination\":" + JsonStringOrNull(n2Receipt.Destination) + "," +
            "\"SourceKey\":" + JsonStringOrNull(n2Receipt.SourceKey) + "," +
            "\"DestinationKey\":" + JsonStringOrNull(n2Receipt.DestinationKey) + "," +
            "\"LinkKey\":" + JsonStringOrNull(n2Receipt.LinkKey) + "}";
        File.WriteAllText(receiptJsonPath, legacyJson);

        var hist = n2Mig.History(token => n2Apps, CancellationToken.None).Single();
        Require(hist.CanRollback && !hist.CanClean && hist.Status.Contains("旧版内部硬链接"),
            "NEW-02: Legacy internal hardlink backup must allow rollback while blocking permanent cleanup.");
        Expect<IOException>(() => n2Mig.PreviewBackupCleanup(hist, token => n2Apps, true, CancellationToken.None),
            "NEW-02: Permanent backup cleanup must still reject multi-hardlink backup.");

        // External hardlink added to backup -> must block rollback!
        var extLink = Path.Combine(work, "n2-external-link.dat");
        Require(CreateTestHardLink(extLink, bkpA, IntPtr.Zero), "Create external link to backup file.");
        var histExt = n2Mig.History(token => n2Apps, CancellationToken.None).Single();
        Require(!histExt.CanRollback, "NEW-02: External hardlink must block rollback in History.");
        Expect<IOException>(() => n2Mig.Rollback(histExt, token => n2Apps, CancellationToken.None),
            "NEW-02: External hardlink must block Rollback().");
        File.Delete(extLink);

        // Tampered content inside backup -> must block rollback!
        File.WriteAllText(bkpA, "tampered");
        Expect<IOException>(() => n2Mig.Rollback(hist, token => n2Apps, CancellationToken.None),
            "NEW-02: Tampered backup content must block Rollback().");
        File.WriteAllText(bkpA, "legacy-hardlink-content");

        // Restored clean internal hardlink backup -> Rollback succeeds!
        n2Mig.Rollback(hist, token => n2Apps, CancellationToken.None);
        Require(File.Exists(Path.Combine(n2Src, "a.dat")) && File.Exists(Path.Combine(n2Src, "b.dat")) &&
            !Directory.Exists(n2Receipt.Backup),
            "NEW-02: Clean legacy internal-hardlink backup must roll back successfully.");
        Console.WriteLine("PASS: NEW-02/BUG-05 legacy internal hardlink backup rolls back safely while keeping new migrations and cleanup strict.");

        // NEW-03 / BUG-07: Win32 unique legacy 2-part receipt with '|' matches; ambiguous multi-view blocks.
        var uniquePipe = new[] { new InstalledApp { Key = "CurrentUser|Registry64|Foo|Bar", Name = "P", Publisher = "A", Version = "1", Location = @"C:\P1" } };
        Require(uniquePipe.Count(a => Win32MigrationPlan.MatchesAppKey(a.Key, "CurrentUser|Foo|Bar")) == 1,
            "NEW-03: Unique 3-part key with '|' in ID must match legacy 2-part receipt.");
        var ambigPipe = new[]
        {
            new InstalledApp { Key = "CurrentUser|Registry64|Foo|Bar", Name = "P", Publisher = "A", Version = "1", Location = @"C:\P64" },
            new InstalledApp { Key = "CurrentUser|Registry32|Foo|Bar", Name = "P", Publisher = "A", Version = "1", Location = @"C:\P32" }
        };
        Require(ambigPipe.Count(a => Win32MigrationPlan.MatchesAppKey(a.Key, "CurrentUser|Foo|Bar")) == 2,
            "NEW-03: Ambiguous multi-view match must return 2 candidates so callers Fail-Closed.");
        Console.WriteLine("PASS: NEW-03/BUG-07 Win32 legacy receipt matching handles unique '|' ID and flags ambiguous multi-view.");

        // BUG-06 remaining branch: DevCache rollback origin drive (PreviousValue & Source) blocks source drive letter change,
        // and legacy Win32 receipt without .restored marker aligns History and DriveLetterChangeBlock.
        char srcDriveChar = Char.ToUpperInvariant(Path.GetPathRoot(work)[0]);
        string srcDrive = srcDriveChar + @":\";
        char fakeDstDriveChar = srcDriveChar == 'Z' ? 'Y' : 'Z';
        string fakeDstDrive = fakeDstDriveChar + @":\";
        var b6DevDir = Directory.CreateDirectory(Path.Combine(work, "b6-dev-receipts")).FullName;
        var b6DevEnv = new P1MemoryEnvStore();
        var b6DevPaths = new DevCacheEnvironmentPaths { LocalAppData = work, UserProfile = work };
        var b6Dev = new DevCacheMigration(b6DevDir, b6DevEnv, b6DevPaths);
        var b6Rid = Guid.NewGuid().ToString("N");
        var b6OriginJson = "{" +
            "\"Id\":\"" + b6Rid + "\"," +
            "\"ToolId\":\"pip\",\"ToolName\":\"pip\",\"EnvVar\":\"PIP_CACHE_DIR\"," +
            "\"PreviousValue\":" + JsonStringOrNull(srcDrive + @"OldCache\pip") + "," +
            "\"HadPreviousValue\":true," +
            "\"Source\":" + JsonStringOrNull(srcDrive + @"SrcCache\pip") + "," +
            "\"Destination\":" + JsonStringOrNull(fakeDstDrive + @"NewCache\pip") + "," +
            "\"Bytes\":128,\"FileCount\":1,\"Status\":\"Active\"}";
        File.WriteAllText(Path.Combine(b6DevDir, b6Rid + ".json"), b6OriginJson);
        Require(DirectoryProtection.DriveLetterChangeBlock(srcDrive, null, b6Dev) != null,
            "BUG-06: Source drive change must be blocked by DevCache receipt PreviousValue/Source.");
        Require(DirectoryProtection.DriveLetterChangeBlock(fakeDstDrive, null, b6Dev) != null,
            "BUG-06: Target drive change must be blocked by DevCache receipt Destination.");

        // Legacy Win32 receipt without .restored marker: after rollback deletes .restored marker,
        // backup/cleaning/parked are absent and Source identity matches -> both History & DriveLetterChangeBlock agree it's restored.
        var restoredMarker = Path.Combine(n2Journal, n2Receipt.Id.ToString("N") + ".restored");
        if (File.Exists(restoredMarker)) File.Delete(restoredMarker);
        var legacyHist = n2Mig.History(token => n2Apps, CancellationToken.None).Single();
        Require(legacyHist.Status == "已回滚", "BUG-06: Legacy receipt without .restored must inspect as 已回滚.");
        Require(DirectoryProtection.DriveLetterChangeBlock(srcDrive, n2Mig, null) == null,
            "BUG-06: Fully restored legacy Win32 receipt without .restored must not block source drive.");
        Console.WriteLine("PASS: BUG-06 DevCache source/target origin drive protection and legacy restored receipt consistency.");
    }

    private static string JsonStringOrNull(string value)
    {
        if (value == null) return "null";
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
