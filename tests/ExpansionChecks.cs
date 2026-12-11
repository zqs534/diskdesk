using System;
using System.IO;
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
        try { action(); }
        catch (T) { return; }
        throw new Exception(message);
    }

    public static void Main(string[] args)
    {
        var root = args[0];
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
        ResizeChecks();
        StoreMoveChecks();
        Console.WriteLine("PASS: partition resize bounds, adjacent space, encryption and paging gates, stale partition rejection, and frozen Store move preview.");
        Console.WriteLine("PASS: portable copy preview, cancellation, verified copy, collision protection, source integrity, junctions, and partition extension checks.");
    }

    private static void StoreMoveChecks()
    {
        var app = new StoreApp { Name = "Example.App", FullName = "Example.App_1.0.0.0_x64__sample", Location = @"C:\Program Files\WindowsApps\Example.App" };
        var same = new StoreVolume { Id = "system", Store = @"C:\Program Files\WindowsApps" };
        var target = new StoreVolume { Id = "other", Store = @"D:\WindowsApps" };
        Expect<InvalidOperationException>(() => StoreMovePlan.Create(app, same), "Moving back onto the source volume must be rejected.");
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
            DiskId = "disk-A", DevicePath = "device-A", PartitionId = "partition-A", DiskNumber = 0, PartitionNumber = 4,
            Letter = "F:", Offset = 200 * MiB, Bytes = 100 * MiB, Minimum = 60 * MiB, Maximum = 150 * MiB,
            AdjacentBytes = 50 * MiB, Eligible = true, Unencrypted = true, HasPaging = false
        };
        var shrink = PartitionResizePlan.Create(state, 20 * MiB, false);
        var extend = PartitionResizePlan.Create(state, 30 * MiB, true);
        Require(shrink.TargetBytes == 80 * MiB && extend.TargetBytes == 130 * MiB, "Preview must calculate exact target sizes.");
        shrink.Verify(state);
        Expect<InvalidOperationException>(() => PartitionResizePlan.Create(state, 41 * MiB, false), "Windows minimum must be respected.");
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
        state.PartitionId = "partition-A";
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
        var c = new LayoutPartition { Letter = "C:", Offset = MiB, Bytes = 200 * g };
        var f = new LayoutPartition { Letter = "F:", Offset = MiB + 200 * g, Bytes = 100 * g };
        var d = new LayoutPartition { Letter = "D:", Offset = MiB + 300 * g, Bytes = 600 * g };
        var view = new LayoutView
        {
            Disks = { new LayoutDisk { Number = 0, Style = 2, Bytes = MiB + 900 * g, Partitions = { c, f, d } } },
            Volumes =
            {
                new VolumeInfo { Root = @"C:\", Format = "NTFS", Total = 200 * g, Free = 80 * g },
                new VolumeInfo { Root = @"F:\", Format = "NTFS", Total = 100 * g, Free = 76 * g }
            },
            FMinimumBytes = 80 * g, FPageFile = true, FPageFileBytes = 24 * g
        };
        var plan = TransferPlan.Create(view, 30 * g);
        Require(plan.Error == null && plan.TargetCap == 230 * g && plan.DonorCap == 70 * g, "A transfer preview must conserve partition capacities.");
        Require(plan.TargetFree == 110 * g && plan.DonorFree == 46 * g, "Remaining-space estimates must use the corresponding starting volume.");
        Require(plan.TargetFreeDeltaWithPageFile == 6 * g, "Moving the same pagefile to C must reduce the free-space gain, not the capacity gain.");
        Require(plan.ShrinkLimit == 20 * g && plan.Amount > plan.ShrinkLimit && plan.HasPageFile == true, "Separate the Windows shrink cap and active pagefile from the desired layout.");
        Require(plan.ShrinkOnly.Single(segment => segment.IsGap).Offset == f.Offset + f.Bytes - 30 * g && plan.ShrinkOnly[0].Bytes == c.Bytes,
            "Shrinking F from its end cannot extend C.");
        Require(plan.Target.Single(segment => segment.Label == "F:").Offset == f.Offset + 30 * g, "Target F begins after the expanded C.");
        Require(plan.Target.Single(segment => segment.Label == "D:").Offset == d.Offset && f.Bytes == 100 * g,
            "The preview should preserve other offsets and leave the original layout intact.");
        Require(TransferPlan.Create(view, 77 * g).Error != null, "A request above donor free space should fail.");
        Require(TransferPlan.Create(view, 0).Error != null, "A zero-sized transfer should fail.");
        Require(TransferPlan.Create(view, -g).Error != null, "A negative transfer should fail.");
        view.FMinimumBytes = null;
        Require(!TransferPlan.Create(view, 30 * g).ShrinkLimit.HasValue, "An unreadable shrink limit must remain unknown.");
        view.Disks[0].Partitions.Remove(f);
        view.Disks.Add(new LayoutDisk { Number = 1, Style = 2, Bytes = 128 * g, Partitions = { f } });
        Require(TransferPlan.Create(view, 30 * g).Error != null, "A transfer across physical disks is invalid.");
    }
}
