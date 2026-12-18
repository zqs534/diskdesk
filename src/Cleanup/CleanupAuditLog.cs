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
                EnsureSafeTargetPath();
                EnsureParentDirectory();
                using (AcquireLock())
                {
                    var normalized = NormalizeEntry(entry);
                    string archive = null;
                    List<CleanupAuditEntry> list;
                    try { list = ReadCore(FileShare.Read); }
                    catch (Exception error)
                    {
                        if (!(error is SerializationException || error is System.Xml.XmlException ||
                            error is InvalidDataContractException)) throw;
                        EnsureSafeTargetPath();
                        archive = FilePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
                            + "-" + Guid.NewGuid().ToString("N") + ".bak";
                        File.Move(FilePath, archive);
                        list = new List<CleanupAuditEntry>();
                    }
                    list.Insert(0, normalized);
                    list.Sort((a, b) => String.Compare(b.TimestampUtc ?? "", a.TimestampUtc ?? "", StringComparison.Ordinal));
                    if (list.Count > MaxEntries)
                        list.RemoveRange(MaxEntries, list.Count - MaxEntries);
                    WriteAtomicCore(list);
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
                if (Directory.Exists(FilePath))
                {
                    warning = "清理审计日志路径被目录占用：" + FilePath;
                    return new CleanupAuditEntry[0];
                }
                if (!File.Exists(FilePath))
                    return new CleanupAuditEntry[0];
                EnsureSafeTargetPath();
                List<CleanupAuditEntry> list;
                FileStream lockStream = null;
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
            catch (Exception error)
            {
                warning = "读取清理审计日志失败：" + error.Message;
                return new CleanupAuditEntry[0];
            }
        }

        public string TryClear()
        {
            try
            {
                EnsureSafeTargetPath();
                EnsureParentDirectory();
                using (AcquireLock())
                {
                    WriteAtomicCore(new List<CleanupAuditEntry>());
                }
                return null;
            }
            catch (Exception error)
            {
                return "清空清理审计日志失败：" + error.Message;
            }
        }

        private void EnsureSafeTargetPath()
        {
            if (Directory.Exists(FilePath))
                throw new IOException("审计日志路径为已存在的目录：" + FilePath);
            if (File.Exists(FilePath) && (File.GetAttributes(FilePath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("审计日志路径不能为重解析点：" + FilePath);
            var parent = Path.GetDirectoryName(FilePath);
            if (!String.IsNullOrEmpty(parent) && Directory.Exists(parent) &&
                (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("审计日志父目录不能为重解析点：" + parent);
        }

        private void EnsureParentDirectory()
        {
            var parent = Path.GetDirectoryName(FilePath);
            if (String.IsNullOrEmpty(parent)) return;
            if (File.Exists(parent))
                throw new IOException("审计日志父路径为文件：" + parent);
            if (!Directory.Exists(parent))
                Directory.CreateDirectory(parent);
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("审计日志父目录不能为重解析点：" + parent);
        }

        private FileStream AcquireLock()
        {
            var lockPath = FilePath + ".lock";
            for (int attempt = 0; attempt < LockRetryCount; attempt++)
            {
                try
                {
                    return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    if (attempt == LockRetryCount - 1) throw;
                    Thread.Sleep(LockRetryDelayMs);
                }
            }
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private List<CleanupAuditEntry> ReadCore(FileShare share)
        {
            if (!File.Exists(FilePath)) return new List<CleanupAuditEntry>();
            using (var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, share))
            {
                if (stream.Length == 0) throw new SerializationException("清理日志为空。");
                var serializer = new DataContractJsonSerializer(typeof(CleanupAuditDocument));
                var doc = (CleanupAuditDocument)serializer.ReadObject(stream);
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

        private void WriteAtomicCore(List<CleanupAuditEntry> entries)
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
                payload = memory.ToArray();
            }

            var tempPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool moved = false;
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush(true);
                }
                if (File.Exists(FilePath))
                {
                    File.Replace(tempPath, FilePath, null, true);
                }
                else
                {
                    File.Move(tempPath, FilePath);
                }
                moved = true;
            }
            finally
            {
                if (!moved && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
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
