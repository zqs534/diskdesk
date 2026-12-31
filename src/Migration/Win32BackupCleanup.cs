using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DiskDesk
{
    internal sealed class Win32BackupEntry
    {
        public string Relative { get; private set; }
        public string Kind { get { return Directory ? "目录" : "文件"; } }
        public long Bytes { get; private set; }
        public string Size { get { return Directory ? "—" : Units.Size(Bytes); } }
        public string ExactSize { get { return Directory ? "" : Bytes.ToString("N0") + " 字节"; } }
        internal readonly bool Directory;
        internal readonly CopyObject Stamp;

        public Win32BackupEntry(string relative, bool directory, CopyObject stamp, long bytes)
        {
            Relative = relative;
            Directory = directory;
            Stamp = stamp;
            Bytes = bytes;
        }
    }

    internal sealed class Win32BackupCleanupPlan
    {
        private int used;
        internal readonly Win32Migration Owner;
        public readonly Win32MigrationReceipt Receipt;
        public readonly string Folder;
        public readonly IReadOnlyList<Win32BackupEntry> Entries;
        public readonly int FileCount;
        public readonly long AllocatedBytes;

        internal Win32BackupCleanupPlan(Win32Migration owner, Win32MigrationReceipt receipt, string folder, List<Win32BackupEntry> entries)
        {
            Owner = owner;
            Receipt = receipt;
            Folder = folder;
            Entries = entries.AsReadOnly();
            FileCount = entries.Count(entry => !entry.Directory);
            AllocatedBytes = entries.Sum(entry => entry.Bytes);
        }

        internal void Consume()
        {
            if (Interlocked.Exchange(ref used, 1) != 0)
                throw new InvalidOperationException("此回滚副本预览已使用，请重新预览。");
        }
    }

    internal sealed class Win32BackupCleanupResult
    {
        public int DeletedFiles, DeletedDirectories;
        public long? FreeSpaceChange;
        public string RemainingFolder, Problem;
        public bool Completed { get { return Problem == null; } }
    }

    internal sealed partial class Win32Migration
    {
        public Win32BackupCleanupPlan PreviewBackupCleanup(Win32MigrationReceipt receipt,
            Func<CancellationToken, IReadOnlyList<InstalledApp>> apps, bool usableConfirmed, CancellationToken token)
        {
            if (!usableConfirmed) throw new InvalidOperationException("请先确认软件能在迁移后正常使用。");
            token.ThrowIfCancellationRequested();
            using (LockJournal())
            using (PinConfirmed(receipt))
            {
                var saved = receipt;
                var folder = CheckCleanupScope(saved, apps(token));
                using (CopyObject.PinDirectory(saved.Source, saved.LinkKey, saved.Destination))
                using (CopyObject.PinDirectory(saved.Destination, saved.DestinationKey))
                {
                    var entries = ReadBackup(folder, saved.SourceKey, token);
                    VerifyCopies(saved, folder, token);
                    token.ThrowIfCancellationRequested();
                    return new Win32BackupCleanupPlan(this, saved, folder, entries);
                }
            }
        }

        public Win32BackupCleanupResult CleanBackup(Win32BackupCleanupPlan plan,
            Func<CancellationToken, IReadOnlyList<InstalledApp>> apps, bool deletionConfirmed, CancellationToken token)
        {
            if (!deletionConfirmed || plan == null || plan.Owner != this)
                throw new InvalidOperationException("请核对本次回滚副本预览并确认永久删除。");
            token.ThrowIfCancellationRequested();
            using (LockJournal())
            using (PinConfirmed(plan.Receipt))
            {
                var saved = plan.Receipt;
                var folder = CheckCleanupScope(saved, apps(token));
                if (!SamePath(folder, plan.Folder)) throw new IOException("回滚副本的清理状态已变化，请重新预览。");
                using (CopyObject.PinDirectory(saved.Source, saved.LinkKey, saved.Destination))
                using (CopyObject.PinDirectory(saved.Destination, saved.DestinationKey))
                {
                    var current = ReadBackup(folder, saved.SourceKey, token).ToDictionary(entry => entry.Relative, StringComparer.Ordinal);
                    if (current.Count != plan.Entries.Count || plan.Entries.Any(entry =>
                    {
                        Win32BackupEntry existing;
                        return !current.TryGetValue(entry.Relative, out existing) || entry.Directory != existing.Directory ||
                            entry.Bytes != existing.Bytes || !entry.Stamp.SameRevision(existing.Stamp);
                    }))
                        throw new IOException("回滚副本在预览后发生变化，未删除任何文件。请重新预览。");
                    token.ThrowIfCancellationRequested();
                    var live = VerifyCopies(saved, folder, token);
                    token.ThrowIfCancellationRequested();
                    plan.Consume();
                    return DeleteBackup(plan, saved, folder, token, live);
                }
            }
        }

        private string CheckCleanupScope(Win32MigrationReceipt receipt, IReadOnlyList<InstalledApp> installed)
        {
            CheckRegistration(receipt, installed);
            RequirePending(receipt);
            RequirePrivateDirectory(Path.GetDirectoryName(receipt.Source));
            var backup = Exists(receipt.Backup);
            var cleaning = Exists(receipt.CleaningBackup);
            if (backup == cleaning)
                throw new IOException("无法唯一确认要清理的回滚副本。");
            var folder = backup ? receipt.Backup : receipt.CleaningBackup;
            if (PortableCopy.Within(folder, receipt.Destination) || PortableCopy.Within(receipt.Destination, folder) ||
                PortableCopy.Within(folder, journal) || PortableCopy.Within(journal, folder))
                throw new IOException("回滚副本目录与迁移目标或记录目录重叠。");
            RequireNtfs(folder);
            return folder;
        }

        private static List<Win32BackupEntry> ReadBackup(string folder, string key, CancellationToken token)
        {
            var entries = new List<Win32BackupEntry>();
            var pending = new Stack<string>();
            pending.Push(folder);
            using (CopyObject.PinDirectory(folder, key))
            {
                long rootAllocated;
                CopyObject.ReadBackupEntry(folder, true, out rootAllocated);
                while (pending.Count != 0)
                {
                    token.ThrowIfCancellationRequested();
                    var parent = pending.Pop();
                    DiskScanner.VisitCompleteDirectory(parent, token, (path, directory) =>
                    {
                        if (!DiskScanner.IsWithin(folder, path) || DiskScanner.LocalScanPath(path) != path)
                            throw new IOException("目录清单超出回滚副本范围。");
                        long allocated;
                        var stamp = CopyObject.ReadBackupEntry(path, directory, out allocated);
                        entries.Add(new Win32BackupEntry(path.Substring(folder.Length + 1), directory, stamp, allocated));
                        if (directory) pending.Push(path);
                    });
                }
            }
            return entries.OrderBy(entry => entry.Relative, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static Dictionary<string, PortableCopy.ReadStamp> VerifyCopies(Win32MigrationReceipt saved, string folder, CancellationToken token)
        {
            var live = PortableCopy.ReadTreeStamps(saved.Destination, token);
            var backup = PortableCopy.ReadTreeStamps(folder, token);
            if (PortableCopy.Fingerprint(live) != saved.Fingerprint ||
                (SamePath(folder, saved.Backup) && backup.Count != live.Count) ||
                backup.Any(pair => !live.ContainsKey(pair.Key) || !pair.Value.SameContent(live[pair.Key])))
                throw new IOException("目标或备份内容与迁移时不一致，已停止清理。");
            return live;
        }

        private Win32BackupCleanupResult DeleteBackup(Win32BackupCleanupPlan plan, Win32MigrationReceipt saved, string folder,
            CancellationToken token, Dictionary<string, PortableCopy.ReadStamp> live)
        {
            var result = new Win32BackupCleanupResult { RemainingFolder = folder };
            var before = ReadFreeSpace(folder);
            var moved = false;
            try
            {
                token.ThrowIfCancellationRequested();
                if (SamePath(folder, saved.Backup))
                {
                    // Retire this backup before deleting any approved entry so rollback cannot restore a partial tree.
                    CopyObject.RenameOwnedDirectory(folder, saved.CleaningBackup, saved.SourceKey);
                    moved = true;
                    result.RemainingFolder = folder = saved.CleaningBackup;
                }
                long ignored;
                CopyObject root;
                using (CopyObject.PinDirectory(folder, saved.SourceKey))
                {
                    root = CopyObject.ReadBackupEntry(folder, true, out ignored);
                    foreach (var entry in plan.Entries.OrderByDescending(item => item.Relative.Length))
                    {
                        token.ThrowIfCancellationRequested();
                        var path = Path.Combine(folder, entry.Relative);
                        var counterpart = Path.Combine(saved.Destination, entry.Relative);
                        PortableCopy.ReadStamp expected;
                        if (!live.TryGetValue(entry.Relative, out expected) || expected.IsFile == entry.Directory ||
                            !DiskScanner.LocalDirectoryChain(DiskScanner.LocalParent(counterpart)))
                            throw new IOException("无法核实当前使用的副本，已停止清理：" + counterpart);
                        using (var file = entry.Directory ? null : FileIdentity.OpenLocalDataRead(counterpart))
                        using (var directory = entry.Directory ? CopyObject.PinDirectory(counterpart, expected.Identity.Key) : null)
                        {
                            CopyObject current;
                            if (file != null) current = CopyObject.ReadStream(file, counterpart);
                            else if (!CopyObject.ReadHandle(directory, true, out current) || !FileIdentity.DirectoryStreamsSafe(directory))
                                throw new IOException("现用目录已变化，已停止清理：" + counterpart);
                            if (!expected.IsRevision(current) || !CopyObject.RemoveBackupEntry(path, entry.Directory, entry.Stamp, token))
                                throw new IOException("文件被占用、身份已变化或目录仍有内容，已停止清理：" + path);
                        }
                        if (entry.Directory) result.DeletedDirectories++;
                        else result.DeletedFiles++;
                    }
                }
                token.ThrowIfCancellationRequested();
                if (!CopyObject.RemoveBackupEntry(folder, true, root, token))
                    throw new IOException("仍有内容或无法核对回滚副本根目录。剩余内容已保留。");
                result.RemainingFolder = null;
                MarkOutcome(saved, ".cleaned");
            }
            catch (OperationCanceledException)
            {
                result.Problem = "清理已停止。";
            }
            catch (IOException error) { result.Problem = error.Message; }
            catch (UnauthorizedAccessException error) { result.Problem = error.Message; }

            if (!result.Completed && moved && result.DeletedFiles == 0 && result.DeletedDirectories == 0)
            {
                try
                {
                    CopyObject.RenameOwnedDirectory(folder, saved.Backup, saved.SourceKey);
                    result.RemainingFolder = saved.Backup;
                }
                catch (IOException error) { result.Problem += " " + error.Message; }
                catch (UnauthorizedAccessException error) { result.Problem += " " + error.Message; }
            }
            result.FreeSpaceChange = ReadFreeSpace(folder) - before;
            return result;
        }

        private static long? ReadFreeSpace(string folder)
        {
            try { return new DriveInfo(Path.GetPathRoot(folder)).TotalFreeSpace; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }
}
