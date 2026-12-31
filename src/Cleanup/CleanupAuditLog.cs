using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;

namespace DiskDesk
{
    [DataContract]
    internal sealed class CleanupAuditEntry
    {
        [DataMember] public string Id { get; set; }
        [DataMember] public string TimestampUtc { get; set; }
        [DataMember] public string Module { get; set; }
        [DataMember] public string Target { get; set; }
        [DataMember] public int DeletedDirectoryCount { get; set; }
        [DataMember] public int DeletedItemCount { get; set; }
        [DataMember] public int DeletedCount { get; set; }
        [DataMember] public int SkippedCount { get; set; }
        [DataMember] public int NotProcessedCount { get; set; }
        [DataMember] public int NotProcessedDirectoryCount { get; set; }
        [DataMember] public long FreedBytes { get; set; }
        [DataMember] public long DeletedBytes { get; set; }
        [DataMember] public long? FreeSpaceDeltaBytes { get; set; }
        [DataMember] public bool Cancelled { get; set; }
        [DataMember] public List<string> Details { get; set; }

        [IgnoreDataMember]
        public string LocalTimeText
        {
            get
            {
                DateTime parsed;
                if (!String.IsNullOrEmpty(TimestampUtc) &&
                    DateTime.TryParseExact(TimestampUtc, "o", CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out parsed))
                {
                    return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
                return TimestampUtc ?? "";
            }
        }

        [IgnoreDataMember]
        public string DeletedSizeText
        {
            get
            {
                long value = DeletedBytes > 0 ? DeletedBytes : FreedBytes;
                return Units.Size(Math.Max(0L, value));
            }
        }

        [IgnoreDataMember]
        public string FreeSpaceDeltaText
        {
            get
            {
                if (!FreeSpaceDeltaBytes.HasValue) return "未知";
                return Units.SignedSize(FreeSpaceDeltaBytes.Value);
            }
        }

        [IgnoreDataMember]
        public string FreedSize
        {
            get { return DeletedSizeText; }
        }

        [IgnoreDataMember]
        public string StatusText
        {
            get
            {
                if (NotProcessedCount > 0 || NotProcessedDirectoryCount > 0)
                {
                    if (!Cancelled) return "已中断";
                }
                if (Cancelled) return "已中途停止";
                if (SkippedCount > 0) return "部分跳过";
                return "已完成";
            }
        }

        [IgnoreDataMember]
        public string SummaryCounts
        {
            get
            {
                if (DeletedDirectoryCount > 0 || DeletedItemCount > 0)
                    return "删 " + DeletedCount + " 文件 / " + DeletedDirectoryCount + " 目录 · 完成 " +
                        DeletedItemCount + " 项 / 跳 " + SkippedCount;
                return "删 " + DeletedCount.ToString("N0", CultureInfo.InvariantCulture) +
                    " / 跳 " + SkippedCount.ToString("N0", CultureInfo.InvariantCulture);
            }
        }
    }

    [DataContract]
    internal sealed class CleanupAuditDocument
    {
        [DataMember] public int SchemaVersion { get; set; }
        [DataMember] public List<CleanupAuditEntry> Entries { get; set; }

        public CleanupAuditDocument()
        {
            SchemaVersion = 1;
            Entries = new List<CleanupAuditEntry>();
        }
    }

    internal sealed class CleanupAuditLog
    {
        public const int MaxEntries = 200;
        internal const int MaxDocumentBytes = 16 * 1024 * 1024;
        private const int MaxDetailsPerEntry = 50;
        private const int LockRetryCount = 15;
        private const int LockRetryDelayMs = 40;

        public string FilePath { get; private set; }

        public CleanupAuditLog(string filePath)
        {
            if (String.IsNullOrWhiteSpace(filePath)) throw new ArgumentNullException("filePath");
            FilePath = Path.GetFullPath(filePath);
        }

        public string TryAppend(CleanupAuditEntry entry)
        {
            if (entry == null) return null;
            try
            {
                using (LocalDataGuard.PinParents(FilePath, true))
                using (AcquireLock())
                {
                    FileIdentity? before = ReadTargetIdentity();
                    var normalized = NormalizeEntry(entry);
                    string archive = null;
                    List<CleanupAuditEntry> list;
                    try { list = ReadCore(FileShare.Read); }
                    catch (Exception error)
                    {
                        if (!(error is SerializationException || error is System.Xml.XmlException ||
                            error is InvalidDataContractException)) throw;
                        VerifyTargetUnchanged(before);
                        archive = FilePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
                            + "-" + Guid.NewGuid().ToString("N") + ".bak";
                        File.Move(FilePath, archive);
                        before = null;
                        list = new List<CleanupAuditEntry>();
                    }
                    list.Insert(0, normalized);
                    list.Sort((a, b) => String.Compare(b.TimestampUtc ?? "", a.TimestampUtc ?? "", StringComparison.Ordinal));
                    if (list.Count > MaxEntries)
                        list.RemoveRange(MaxEntries, list.Count - MaxEntries);
                    WriteAtomicCore(list, before);
                    if (archive != null) return "原清理日志损坏，已归档至 " + archive;
                }
                return null;
            }
            catch (Exception error)
            {
                return "清理审计日志写入失败（不影响主清理结果）：" + error.Message;
            }
        }

        public IReadOnlyList<CleanupAuditEntry> TryRead(out string warning)
        {
            warning = null;
            try
            {
                using (LocalDataGuard.PinParents(FilePath, false))
                    return ReadPinned();
            }
            catch (FileNotFoundException) { return new CleanupAuditEntry[0]; }
            catch (DirectoryNotFoundException) { return new CleanupAuditEntry[0]; }
            catch (Exception error)
            {
                warning = "读取清理审计日志失败：" + error.Message;
                return new CleanupAuditEntry[0];
            }
        }

        private IReadOnlyList<CleanupAuditEntry> ReadPinned()
        {
            if (!ReadTargetIdentity().HasValue) return new CleanupAuditEntry[0];
            List<CleanupAuditEntry> list;
            IDisposable lockStream = null;
            try
            {
                lockStream = AcquireLock();
            }
            catch (UnauthorizedAccessException)
            {
                lockStream = null;
            }
            if (lockStream != null)
            {
                using (lockStream)
                {
                    list = ReadCore(FileShare.Read);
                }
            }
            else
            {
                list = ReadCore(FileShare.ReadWrite);
            }
            list.Sort((a, b) => String.Compare(b.TimestampUtc ?? "", a.TimestampUtc ?? "", StringComparison.Ordinal));
            if (list.Count > MaxEntries)
                list.RemoveRange(MaxEntries, list.Count - MaxEntries);
            return list.AsReadOnly();
        }

        public string TryClear()
        {
            try
            {
                using (LocalDataGuard.PinParents(FilePath, true))
                using (AcquireLock())
                {
                    // Validate the format before explicitly clearing an existing document.
                    FileIdentity? before = ReadTargetIdentity();
                    ReadCore(FileShare.Read);
                    WriteAtomicCore(new List<CleanupAuditEntry>(), before);
                }
                return null;
            }
            catch (Exception error)
            {
                return "清空清理审计日志失败：" + error.Message;
            }
        }

        private void VerifyTargetUnchanged(FileIdentity? before)
        {
            var current = ReadTargetIdentity();
            if (before.HasValue != current.HasValue || (before.HasValue && !before.Value.Matches(current.Value)))
                throw new IOException("清理日志在写入期间发生变化，已保留当前文件。");
        }

        private FileIdentity? ReadTargetIdentity()
        {
            uint attrs;
            try { attrs = CopyObject.GetRawAttributes(FilePath); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            if (!CleanupAttributes.ArtifactFile(attrs)) throw new IOException("审计日志不是普通本地文件。");
            FileIdentity id;
            long allocated;
            if (!FileIdentity.ReadLocalAllocation(FilePath, out id, out allocated))
                throw new IOException("无法核实审计日志的路径、链接或数据流。");
            return id;
        }

        private IDisposable AcquireLock()
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return FileIdentity.OpenLocalLock(FilePath + ".lock"); }
                catch (IOException error)
                {
                    var native = error.InnerException as System.ComponentModel.Win32Exception;
                    if (native == null || (native.NativeErrorCode != 32 && native.NativeErrorCode != 33) ||
                        attempt >= LockRetryCount - 1) throw;
                    Thread.Sleep(LockRetryDelayMs);
                }
            }
        }

        private List<CleanupAuditEntry> ReadCore(FileShare share)
        {
            if (!ReadTargetIdentity().HasValue) return new List<CleanupAuditEntry>();
            using (var stream = FileIdentity.OpenLocalDataRead(FilePath, share))
            {
                if (stream.Length == 0) throw new SerializationException("清理日志为空。");
                if (stream.Length > MaxDocumentBytes)
                    throw new InvalidDataException("清理日志超过 16 MiB，已保留原文件。");
                var serializer = new DataContractJsonSerializer(typeof(CleanupAuditDocument));
                var doc = (CleanupAuditDocument)serializer.ReadObject(stream);
                if (doc != null && doc.SchemaVersion != 1)
                    throw new InvalidDataException("无法识别清理日志版本，已保留原文件。");
                if (doc == null || doc.Entries == null) throw new SerializationException("清理日志缺少记录。");
                var clean = new List<CleanupAuditEntry>(doc.Entries.Count);
                foreach (var item in doc.Entries)
                {
                    if (item == null) continue;
                    if (item.Details == null) item.Details = new List<string>();
                    clean.Add(item);
                }
                return clean;
            }
        }

        private void WriteAtomicCore(List<CleanupAuditEntry> entries, FileIdentity? before)
        {
            var doc = new CleanupAuditDocument
            {
                SchemaVersion = 1,
                Entries = entries ?? new List<CleanupAuditEntry>()
            };
            byte[] payload;
            using (var memory = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(CleanupAuditDocument)).WriteObject(memory, doc);
                if (memory.Length > MaxDocumentBytes)
                    throw new InvalidDataException("写入后清理日志将超过 16 MiB，已保留原文件。");
                payload = memory.ToArray();
            }

            var tempPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            CopyObject created;
            using (var stream = new FileStream(tempPath, FileMode.CreateNew,
                System.Security.AccessControl.FileSystemRights.Modify, FileShare.None, 4096, FileOptions.None))
            {
                try
                {
                    created = CopyObject.ReadStream(stream, tempPath);
                    if (created.Links != 1 || !FileIdentity.SingleStream(stream.SafeFileHandle))
                        throw new IOException("无法核实审计日志临时文件。");
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush(true);
                }
                catch
                {
                    CopyObject.DiscardStagedReceipt(stream, tempPath);
                    throw;
                }
            }
            try
            {
                VerifyTargetUnchanged(before);
                var staged = CopyObject.ReadPath(tempPath, false);
                FileIdentity id;
                long allocated;
                if (!staged.SameObject(created) || !FileIdentity.ReadLocalAllocation(tempPath, out id, out allocated) ||
                    id.Bytes != payload.Length) throw new IOException("审计日志临时文件发生变化。");
                // Keep ReplaceFile's destination permissions and atomic metadata handling.
                if (before.HasValue) File.Replace(tempPath, FilePath, null, true);
                else File.Move(tempPath, FilePath);
            }
            catch
            {
                CopyObject.DiscardOwnedDraft(tempPath, created);
                throw;
            }
        }

        private static CleanupAuditEntry NormalizeEntry(CleanupAuditEntry entry)
        {
            var details = new List<string>();
            if (entry.Details != null)
            {
                for (int i = 0; i < entry.Details.Count && details.Count < MaxDetailsPerEntry; i++)
                {
                    if (!String.IsNullOrWhiteSpace(entry.Details[i]))
                        details.Add(entry.Details[i]);
                }
            }
            return new CleanupAuditEntry
            {
                Id = String.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id,
                TimestampUtc = String.IsNullOrWhiteSpace(entry.TimestampUtc)
                    ? DateTime.UtcNow.ToString("o")
                    : entry.TimestampUtc,
                Module = entry.Module ?? "安全清理",
                Target = entry.Target ?? "",
                DeletedDirectoryCount = Math.Max(0, entry.DeletedDirectoryCount),
                DeletedItemCount = Math.Max(0, entry.DeletedItemCount),
                DeletedCount = Math.Max(0, entry.DeletedCount),
                SkippedCount = Math.Max(0, entry.SkippedCount),
                NotProcessedCount = Math.Max(0, entry.NotProcessedCount),
                NotProcessedDirectoryCount = Math.Max(0, entry.NotProcessedDirectoryCount),
                DeletedBytes = Math.Max(0L, entry.DeletedBytes),
                FreedBytes = Math.Max(0L, entry.FreedBytes > 0 ? entry.FreedBytes : entry.DeletedBytes),
                FreeSpaceDeltaBytes = entry.FreeSpaceDeltaBytes,
                Cancelled = entry.Cancelled,
                Details = details
            };
        }
    }
}
