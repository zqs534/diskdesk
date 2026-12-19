using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace DiskDesk
{
    [DataContract]
    internal sealed class Win32MigrationReceipt
    {
        [DataMember] public Guid Id { get; private set; }
        [DataMember] public string AppKey { get; private set; }
        [DataMember] internal string Fingerprint { get; private set; }
        [DataMember] internal string Version { get; private set; }
        [DataMember] internal string Publisher { get; private set; }
        [DataMember] public string Name { get; private set; }
        [DataMember] public string Source { get; private set; }
        [DataMember] public string Destination { get; private set; }
        [DataMember] internal string SourceKey { get; private set; }
        [DataMember] internal string DestinationKey { get; private set; }
        [DataMember] internal string LinkKey { get; private set; }
        public string Backup { get { return WorkPath(Source, Id, "-backup"); } }
        internal string CleaningBackup { get { return WorkPath(Source, Id, "-cleanup"); } }
        public bool CleanupStarted { get; internal set; }
        public string Status { get; internal set; }
        public bool CanRollback { get; internal set; }
        public bool CanClean { get; internal set; }
        public string RollbackLabel { get { return CanRollback ? "可回滚" : "不可回滚"; } }
        internal string ParkedLink { get { return WorkPath(Source, Id, "-link"); } }

        public Win32MigrationReceipt(Guid id, Win32MigrationPlan plan, string destinationKey, string linkKey)
        {
            Id = id;
            AppKey = plan.AppKey;
            Name = plan.AppName;
            Fingerprint = plan.Fingerprint;
            Version = plan.Version;
            Publisher = plan.Publisher;
            Source = plan.Source;
            Destination = plan.Destination;
            SourceKey = plan.SourceKey;
            DestinationKey = destinationKey;
            LinkKey = linkKey;
        }

        internal static string WorkPath(string source, Guid id, string suffix)
        {
            return Path.Combine(Path.GetDirectoryName(source), ".DiskDesk-" + id.ToString("N") + suffix);
        }

        public override string ToString() { return Name + " · " + Source; }
    }

    internal sealed partial class Win32Migration
    {
        private readonly string journal, sourceScope;
        private readonly Action<string> requireClosed;
        private readonly Action beforeLink;

        public Win32Migration(string journal, string sourceScope, Action<string> requireClosed = null, Action beforeLink = null)
        {
            this.journal = journal;
            this.sourceScope = sourceScope;
            this.requireClosed = requireClosed ?? RequireClosedApp;
            this.beforeLink = beforeLink;
        }

        public string ExecutionBlock(Win32MigrationPlan plan)
        {
            if (plan.Block != null) return plan.Block;
            if (plan.UsesManualPath || !IsCurrentUser(plan.AppKey))
                return "实际迁移仅支持具有明确安装路径的当前用户软件。";
            if (!InSourceScope(plan.Source))
                return "实际迁移需要软件位于当前用户的本地应用数据目录中。";
            return DirectoryProtection.MigrationBlock(sourceScope, plan.Source, plan.Destination);
        }

        public Win32MigrationReceipt Execute(Win32MigrationPlan plan, Func<CancellationToken, IReadOnlyList<InstalledApp>> apps,
            CancellationToken token, Action<string> progress)
        {
            token.ThrowIfCancellationRequested();
            var blocked = ExecutionBlock(plan);
            if (blocked != null) throw new IOException(blocked);
            RequireNtfs(plan.Source);
            RequireNtfs(plan.Destination);
            using (LockJournal())
            {
                var parent = Path.GetDirectoryName(plan.Source);
                RequirePrivateDirectory(parent);
                RequirePrivateDirectory(plan.Source);
                RequirePrivateDirectory(Path.GetDirectoryName(plan.Destination));
                requireClosed(plan.Source);
                plan.Verify(apps(token), token);
                var park = PortableCopy.ExecuteWithRecovery(plan.CopyLayout, token, progress, null);
                try
                {
                    return SwitchInstallation(plan, apps, token, progress);
                }
                catch (OperationCanceledException error)
                {
                    var pending = Path.Combine(Path.GetDirectoryName(plan.Destination), ".DiskDesk-" + Guid.NewGuid().ToString("N") + "-pending");
                    try
                    {
                        plan.CheckRoots();
                        plan.VerifyTree(plan.Source, true, CancellationToken.None);
                        if (park == null) throw new IOException("无法核实目标身份。");
                        park(pending);
                    }
                    catch (Exception failure)
                    {
                        throw new IOException("已取消，目标副本需人工核对：" + plan.Destination + " · " + failure.Message, error);
                    }
                    throw new OperationCanceledException("已取消，可重新预览并重试。副本保留在 " + pending, error);
                }
            }
        }

        private Win32MigrationReceipt SwitchInstallation(Win32MigrationPlan plan,
            Func<CancellationToken, IReadOnlyList<InstalledApp>> apps, CancellationToken token, Action<string> progress)
        {
                var destinationKey = CopyObject.ReadPath(plan.Destination, true).Key;
                RequirePrivateDirectory(plan.Destination);
                plan.VerifyTree(plan.Destination, false, token);
                plan.VerifyTree(plan.Source, true, token);
                plan.CheckRoots();
                plan.VerifyRegistration(apps(token));
                requireClosed(plan.Source);
                requireClosed(plan.Destination);

                var id = Guid.NewGuid();
                var parked = Win32MigrationReceipt.WorkPath(plan.Source, id, "-link");
                MigrationJunction.Create(parked, plan.Destination);
                var linkKey = CopyObject.ReadJunctionKey(parked, plan.Destination);
                var receipt = new Win32MigrationReceipt(id, plan, destinationKey, linkKey);
                try
                {
                    CheckRegistration(receipt, apps(token));
                    Save(receipt);
                }
                catch
                {
                    CopyObject.RemoveOwnedJunction(parked, linkKey, plan.Destination);
                    throw;
                }
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (progress != null) progress("正在切换安装路径…");
                    token.ThrowIfCancellationRequested();
                    CheckDestination(receipt);
                    CopyObject.RenameOwnedDirectory(receipt.Source, receipt.Backup, receipt.SourceKey);
                    if (beforeLink != null) beforeLink();
                    plan.VerifyTree(receipt.Backup, true, token);
                    plan.VerifyTree(receipt.Destination, false, token);
                    token.ThrowIfCancellationRequested();
                    CheckDestination(receipt);
                    CopyObject.RenameOwnedDirectory(receipt.ParkedLink, receipt.Source, receipt.LinkKey, receipt.Destination);
                    if (CopyObject.ReadJunctionKey(receipt.Source, receipt.Destination) != receipt.LinkKey)
                        throw new IOException("切换后的安装路径无法复核。");
                    CheckDestination(receipt);
                    return receipt;
                }
                catch (Exception error)
                {
                    try
                    {
                        try { Restore(receipt); }
                        finally { CopyObject.RemoveOwnedJunction(receipt.ParkedLink, receipt.LinkKey, receipt.Destination); }
                        MarkOutcome(receipt, ".restored");
                    }
                    catch (Exception restoreError)
                    {
                        throw new IOException("自动回滚受阻。请保留恢复记录及原目录副本 " + receipt.Backup + "。"
                            + restoreError.Message + " · " + error.Message, error);
                    }
                    if (error is OperationCanceledException) throw;
                    throw new IOException("迁移失败，原安装路径已恢复。目标副本保留在 " + receipt.Destination + "。 " + error.Message, error);
                }
        }

        public IReadOnlyList<Win32MigrationReceipt> List()
        {
            return ReadReceipts(true);
        }

        internal IReadOnlyList<Win32MigrationReceipt> ReadReceipts(bool backupsOnly)
        {
            return ReadReceiptsCore(backupsOnly, false);
        }

        internal IReadOnlyList<Win32MigrationReceipt> ReadProtectedReceipts()
        {
            return ReadReceiptsCore(false, true);
        }

        internal IReadOnlyList<string> DescribeActiveDriveReferences(char driveLetter)
        {
            char targetDrive = Char.ToUpperInvariant(driveLetter);
            var hits = new List<string>();
            foreach (var item in ReadProtectedReceipts())
            {
                var path = RecordPath(item.Id);
                bool hasRestored = Exists(path + ".restored");
                bool hasCleaned = Exists(path + ".cleaned");
                bool hasBackup = Exists(item.Backup);
                bool hasCleaning = Exists(item.CleaningBackup);
                bool hasParked = Exists(item.ParkedLink);
                bool sourceIsReparse = IsExistingReparsePoint(item.Source);
                bool legacyRestored = !hasRestored && !hasCleaned && !hasBackup && !hasCleaning && !hasParked && !sourceIsReparse &&
                    IsLegacyRestoredWithoutMarker(item);
                if ((hasRestored || legacyRestored) && !hasCleaned && !hasBackup && !hasCleaning && !hasParked && !sourceIsReparse)
                    continue;

                string state;
                if (hasRestored && hasCleaned) state = "状态冲突";
                else if (hasBackup && hasCleaning) state = "副本冲突";
                else if (hasCleaning) state = "清理未完成";
                else if (hasParked) state = "迁移/回滚未完成";
                else if (hasCleaned) state = "已迁移（副本已清理）";
                else if (hasBackup) state = "已迁移（含未清理副本）";
                else state = "迁移状态待核对";

                var referenced = new List<string>();
                if (PathOnDrive(item.Destination, targetDrive)) referenced.Add("目标目录");
                if (PathOnDrive(item.Source, targetDrive) && (sourceIsReparse || hasBackup || hasCleaning || hasParked || hasCleaned))
                    referenced.Add("原路径/联接");
                if (hasBackup && PathOnDrive(item.Backup, targetDrive)) referenced.Add("回滚副本");
                if (hasCleaning && PathOnDrive(item.CleaningBackup, targetDrive)) referenced.Add("清理中副本");
                if (hasParked && PathOnDrive(item.ParkedLink, targetDrive)) referenced.Add("临时联接");
                if (referenced.Count > 0)
                    hits.Add(item.Name + "（" + state + " · " + String.Join("/", referenced.ToArray()) + "）");
            }
            return hits;
        }

        private static bool PathOnDrive(string path, char driveLetter)
        {
            return !String.IsNullOrWhiteSpace(path) && path.Length >= 2 && path[1] == ':' &&
                Char.ToUpperInvariant(path[0]) == driveLetter;
        }

        private static bool IsExistingReparsePoint(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return false;
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch (ArgumentException) { return false; }
        }

        private IReadOnlyList<Win32MigrationReceipt> ReadReceiptsCore(bool backupsOnly, bool strict)
        {
            if (strict)
            {
                if (!ProbeDirectoryExists(journal)) return new Win32MigrationReceipt[0];
            }
            else if (!Directory.Exists(journal))
            {
                return new Win32MigrationReceipt[0];
            }
            CopyObject.ReadPath(journal, true);
            var results = new List<Win32MigrationReceipt>();
            foreach (var file in new DirectoryInfo(journal).EnumerateFiles("*.json").OrderByDescending(entry => entry.LastWriteTimeUtc))
            {
                Guid id;
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out id))
                {
                    if (strict) throw new IOException("存在无法识别或已损坏的迁移记录文件：" + file.Name);
                    continue;
                }
                try
                {
                    var receipt = Read(id);
                    if (backupsOnly)
                    {
                        receipt.CleanupStarted = Exists(receipt.CleaningBackup);
                        if (!receipt.CleanupStarted && !Exists(receipt.Backup)) continue;
                    }
                    results.Add(receipt);
                }
                catch (SerializationException ex)
                {
                    if (strict) throw new IOException("迁移记录文件损坏：" + file.Name, ex);
                }
                catch (System.Xml.XmlException ex)
                {
                    if (strict) throw new IOException("迁移记录文件损坏：" + file.Name, ex);
                }
                catch (IOException)
                {
                    if (strict) throw;
                }
                catch (UnauthorizedAccessException)
                {
                    if (strict) throw;
                }
            }
            return results;
        }

        private static bool ProbeDirectoryExists(string dir)
        {
            try
            {
                var attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("迁移记录目录包含重解析点：" + dir);
                if ((attrs & FileAttributes.Directory) == 0)
                    throw new IOException("迁移记录路径不是有效目录：" + dir);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        public IReadOnlyList<Win32MigrationReceipt> History(Func<CancellationToken, IReadOnlyList<InstalledApp>> apps, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var records = ReadReceipts(false);
            if (records.Count == 0) return records;
            var installed = apps(token);
            foreach (var item in records)
            {
                token.ThrowIfCancellationRequested();
                try { item.Status = InspectHistory(item, installed, token); }
                catch (IOException) { item.Status = "无法核实"; }
                catch (UnauthorizedAccessException) { item.Status = "无权核实"; }
            }
            return records;
        }

        private static void VerifyContent(Win32MigrationReceipt item, string folder, CancellationToken token,
            bool allowLegacyInternalHardLinks, out bool hasInternalHardLinks)
        {
            if (String.IsNullOrEmpty(item.Fingerprint))
                throw new IOException("目录内容与迁移时不一致或缺少原始指纹，已停止操作：" + folder);
            Dictionary<string, PortableCopy.ReadStamp> stamps;
            if (allowLegacyInternalHardLinks)
            {
                stamps = PortableCopy.ReadTreeStampsForLegacyBackup(folder, token, out hasInternalHardLinks);
            }
            else
            {
                stamps = PortableCopy.ReadTreeStamps(folder, token);
                hasInternalHardLinks = false;
            }
            if (PortableCopy.Fingerprint(stamps) != item.Fingerprint)
                throw new IOException("目录内容与迁移时不一致或缺少原始指纹，已停止操作：" + folder);
        }

        private static bool IsLegacyRestoredWithoutMarker(Win32MigrationReceipt item)
        {
            if (item == null || String.IsNullOrEmpty(item.SourceKey)) return false;
            if (Exists(item.Backup) || Exists(item.CleaningBackup) || Exists(item.ParkedLink)) return false;
            if (!Exists(item.Source) || IsExistingReparsePoint(item.Source)) return false;
            try { return CopyObject.ReadPath(item.Source, true).Key == item.SourceKey; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private string InspectHistory(Win32MigrationReceipt item, IReadOnlyList<InstalledApp> installed, CancellationToken token)
        {
            var path = RecordPath(item.Id);
            if (Exists(path + ".restored"))
                return Exists(path + ".cleaned") ? "状态冲突，无法核实" : "已回滚";
            if (Exists(path + ".cleaned")) return "副本已清理";
            var backup = Exists(item.Backup);
            item.CleanupStarted = Exists(item.CleaningBackup);
            if (!backup && !item.CleanupStarted)
            {
                // Legacy receipts lack a completion marker. A missing backup alone proves no outcome.
                if (Exists(item.ParkedLink) && CopyObject.ReadJunctionKey(item.ParkedLink, item.Destination) == item.LinkKey)
                    return "已回滚";
                if (IsLegacyRestoredWithoutMarker(item)) return "已回滚";
                return "副本缺失";
            }
            if (backup && item.CleanupStarted) return "副本冲突";
            if (String.IsNullOrEmpty(item.Fingerprint)) return "旧记录缺少内容指纹，请手动核对";
            try { CheckRegistration(item, installed); }
            catch (IOException) { return "登记已变化"; }
            RequirePrivateDirectory(Path.GetDirectoryName(item.Source));
            var folder = backup ? item.Backup : item.CleaningBackup;
            if (CopyObject.ReadPath(folder, true).Key != item.SourceKey) return "副本已变化";
            bool backupHasHardLinks = false;
            if (backup)
            {
                try { VerifyContent(item, folder, token, true, out backupHasHardLinks); }
                catch (IOException) { return "副本内容异常"; }
            }
            else
            {
                try { ReadBackup(folder, item.SourceKey, token); }
                catch (IOException) { return "副本内容异常"; }
                catch (UnauthorizedAccessException) { return "副本无权访问"; }
            }
            if (!Exists(item.Source))
            {
                item.CanRollback = backup;
                return "原路径缺失";
            }
            if (Exists(item.ParkedLink) || CopyObject.ReadJunctionKey(item.Source, item.Destination) != item.LinkKey)
                return "原路径异常";
            item.CanRollback = backup;
            try
            {
                if (!Exists(item.Destination)) return "目标目录缺失";
                CheckDestination(item);
                bool destIgnored;
                VerifyContent(item, item.Destination, token, false, out destIgnored);
            }
            catch (IOException) { return "目标目录异常"; }
            catch (UnauthorizedAccessException) { return "目标目录无权访问"; }
            if (backupHasHardLinks)
            {
                item.CanClean = false;
                return "已迁移（含旧版内部硬链接，仅支持回滚）";
            }
            item.CanClean = true;
            return backup ? "已迁移" : "清理未完成";
        }

        // Keep the original receipt immutable. A history write failure must not undo a completed operation.
        private void MarkOutcome(Win32MigrationReceipt item, string suffix)
        {
            try
            {
                using (new FileStream(RecordPath(item.Id) + suffix, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Rollback(Win32MigrationReceipt receipt, Func<CancellationToken, IReadOnlyList<InstalledApp>> apps, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using (LockJournal())
            {
                var saved = Read(receipt.Id);
                CheckRegistration(saved, apps(token));
                if (Exists(saved.CleaningBackup))
                    throw new IOException("回滚副本已进入永久清理，不能再用于恢复软件。");
                RequirePrivateDirectory(Path.GetDirectoryName(saved.Source));
                requireClosed(saved.Source);
                requireClosed(saved.Destination);
                token.ThrowIfCancellationRequested();
                bool backupHasHardLinks;
                if (Exists(saved.Backup)) VerifyContent(saved, saved.Backup, token, true, out backupHasHardLinks);
                token.ThrowIfCancellationRequested();
                Restore(saved);
                MarkOutcome(saved, ".restored");
                CopyObject.RemoveOwnedJunction(saved.ParkedLink, saved.LinkKey, saved.Destination);
            }
        }

        private static void CheckRegistration(Win32MigrationReceipt receipt, IReadOnlyList<InstalledApp> installed)
        {
            var matches = installed.Where(app => Win32MigrationPlan.MatchesAppKey(app.Key, receipt.AppKey)).Take(2).ToArray();
            string matchKey = matches.Length == 1 ? matches[0].Key : receipt.AppKey;
            Win32MigrationPlan.CheckSourceScope(installed, matchKey, receipt.Source);
            Win32MigrationPlan.CheckConflicts(installed, matchKey, receipt.Destination,
                receipt.Backup, receipt.CleaningBackup, receipt.ParkedLink);
            if (matches.Length != 1 || String.IsNullOrEmpty(receipt.Fingerprint) ||
                matches[0].Name != receipt.Name || matches[0].Version != receipt.Version ||
                matches[0].Publisher != receipt.Publisher || !SamePath(Win32MigrationPlan.Normalize(matches[0].Location), receipt.Source))
                throw new IOException("当前安装登记与迁移记录不一致。");
        }

        private static void Restore(Win32MigrationReceipt receipt)
        {
            if (!Exists(receipt.Backup))
            {
                if (Exists(receipt.Source) && CopyObject.ReadPath(receipt.Source, true).Key == receipt.SourceKey) return;
                throw new IOException("找不到原安装目录的回滚副本。");
            }
            if (CopyObject.ReadPath(receipt.Backup, true).Key != receipt.SourceKey)
                throw new IOException("原目录副本身份已改变。");
            bool removedLink = false;
            if (Exists(receipt.Source))
            {
                CopyObject.RenameOwnedDirectory(receipt.Source, receipt.ParkedLink, receipt.LinkKey, receipt.Destination);
                removedLink = true;
            }
            try { CopyObject.RenameOwnedDirectory(receipt.Backup, receipt.Source, receipt.SourceKey); }
            catch (IOException)
            {
                if (removedLink && !Exists(receipt.Source))
                {
                    try
                    {
                        CheckDestination(receipt);
                        CopyObject.RenameOwnedDirectory(receipt.ParkedLink, receipt.Source, receipt.LinkKey, receipt.Destination);
                    }
                    catch (IOException) { }
                }
                throw;
            }
        }

        private static void CheckDestination(Win32MigrationReceipt receipt)
        {
            if (CopyObject.ReadPath(receipt.Destination, true).Key != receipt.DestinationKey)
                throw new IOException("迁移目标身份已改变。");
        }

        private FileStream LockJournal()
        {
            Directory.CreateDirectory(journal);
            CopyObject.ReadPath(journal, true);
            var path = Path.Combine(journal, "migration.lock");
            if (Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("迁移记录锁路径不安全。");
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private void Save(Win32MigrationReceipt receipt)
        {
            string final = RecordPath(receipt.Id);
            string temp = final + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = new FileStream(temp, FileMode.CreateNew,
                FileSystemRights.Modify, FileShare.None, 4096, FileOptions.None))
            {
                try
                {
                    new DataContractJsonSerializer(typeof(Win32MigrationReceipt)).WriteObject(file, receipt);
                    file.Flush(true);
                    file.Position = 0;
                    var check = ReadReceipt(receipt.Id, file);
                    if (check.AppKey != receipt.AppKey || check.Fingerprint != receipt.Fingerprint ||
                        check.Source != receipt.Source || check.Destination != receipt.Destination ||
                        check.SourceKey != receipt.SourceKey || check.DestinationKey != receipt.DestinationKey ||
                        check.LinkKey != receipt.LinkKey)
                        throw new IOException("迁移记录回读不一致。");
                    CopyObject.PublishReceipt(file, temp, final);
                }
                catch
                {
                    CopyObject.DiscardStagedReceipt(file, temp);
                    throw;
                }
            }
        }

        private Win32MigrationReceipt Read(Guid id)
        {
            var record = RecordPath(id);
            if ((File.GetAttributes(record) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("迁移记录路径不安全。");
            using (var file = File.OpenRead(record)) return ReadReceipt(id, file);
        }

        internal Win32MigrationReceipt ReadReceipt(Guid id, Stream file)
        {
            if (file.Length > 65536) throw new IOException("迁移记录无效。");
            var receipt = (Win32MigrationReceipt)new DataContractJsonSerializer(typeof(Win32MigrationReceipt)).ReadObject(file);
            if (receipt == null || receipt.Id != id || !IsCurrentUser(receipt.AppKey) || !InSourceScope(receipt.Source)
                || !SamePath(Win32MigrationPlan.Normalize(receipt.Source), receipt.Source)
                || String.IsNullOrEmpty(receipt.Destination) || !SamePath(Win32MigrationPlan.Normalize(receipt.Destination), receipt.Destination)
                || !ValidKey(receipt.SourceKey) || !ValidKey(receipt.DestinationKey) || !ValidKey(receipt.LinkKey))
                throw new IOException("迁移记录无效。");
            return receipt;
        }

        private string RecordPath(Guid id) { return Path.Combine(journal, id.ToString("N") + ".json"); }
        private bool InSourceScope(string source)
        {
            return !String.IsNullOrWhiteSpace(sourceScope) && !String.IsNullOrWhiteSpace(source) &&
                !SamePath(sourceScope, source) && PortableCopy.Within(sourceScope, source) &&
                !PortableCopy.Within(journal, source) && !PortableCopy.Within(source, journal);
        }

        private static bool IsCurrentUser(string key) { return key != null && key.StartsWith("CurrentUser|", StringComparison.OrdinalIgnoreCase); }
        private static bool ValidKey(string key) { return key != null && key.Length == 48 && key.All(Uri.IsHexDigit); }
        private static bool SamePath(string left, string right) { return String.Equals(left, right, StringComparison.OrdinalIgnoreCase); }

        internal static bool MatchesImportedOutcome(Win32MigrationReceipt item, bool cleaned)
        {
            if (Exists(item.Backup) || Exists(item.CleaningBackup) || Exists(item.ParkedLink)) return false;
            if (!Exists(item.Source) || (cleaned && !Exists(item.Destination))) return false;
            if (!cleaned) return CopyObject.ReadPath(item.Source, true).Key == item.SourceKey;
            return CopyObject.ReadJunctionKey(item.Source, item.Destination) == item.LinkKey &&
                CopyObject.ReadPath(item.Destination, true).Key == item.DestinationKey;
        }

        private static bool Exists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static void RequireNtfs(string path)
        {
            var drive = new DriveInfo(Path.GetPathRoot(path));
            if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException("实际迁移要求源盘和目标盘均为本机 NTFS 固定卷。");
        }

        private static void RequirePrivateDirectory(string path)
        {
            CopyObject.ReadPath(path, true);
            var security = Directory.GetAccessControl(path, AccessControlSections.Owner | AccessControlSections.Access);
            using (var user = WindowsIdentity.GetCurrent())
            {
                var allowed = new[] { user.User, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) };
                var owner = (SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier));
                var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
                const FileSystemRights change = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                    FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
                if (!allowed.Contains(owner) || rules.Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                    (rule.FileSystemRights & change) != 0 && !allowed.Contains((SecurityIdentifier)rule.IdentityReference) &&
                    !((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.CreatorOwnerSid)))
                    throw new IOException("目录具有共享写入权限。请选择当前用户专用目录：" + path);
            }
        }

        private static void RequireClosedApp(string folder)
        {
            foreach (var process in Process.GetProcesses())
                using (process)
                {
                    string image;
                    try { image = process.MainModule == null ? null : process.MainModule.FileName; }
                    catch (Win32Exception) { continue; }
                    catch (InvalidOperationException) { continue; }
                    if (image != null && PortableCopy.Within(folder, image))
                        throw new IOException("请先关闭该软件及其后台进程：" + process.ProcessName);
                }
        }
    }
}
