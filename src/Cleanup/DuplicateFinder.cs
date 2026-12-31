using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DiskDesk
{
    internal sealed class DuplicatePathEnvironment
    {
        public string WindowsDir { get; set; }
        public string ProgramFiles { get; set; }
        public string ProgramFilesX86 { get; set; }
        public string ProgramData { get; set; }
        public string UserProfile { get; set; }
        public string LocalAppData { get; set; }
        public string RoamingAppData { get; set; }
        public string RecycleBinDir { get; set; }
        public string SystemVolumeInformationDir { get; set; }
        public bool BlockGenericUsersAppData { get; set; }

        public DuplicatePathEnvironment()
        {
            BlockGenericUsersAppData = true;
        }

        public static DuplicatePathEnvironment FromSystem()
        {
            return new DuplicatePathEnvironment
            {
                WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                ProgramFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                RoamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                BlockGenericUsersAppData = true
            };
        }
    }

    internal sealed class DuplicateFileEntry
    {
        public string GroupHash { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
        public long Bytes { get; set; }
        public DateTime LastWriteUtc { get; set; }
        public bool CanDelete { get; set; }
        public bool Selected { get; set; }
        internal FileIdentity Identity;
        internal byte[] Sha256Bytes;

        public string Size { get { return Units.Size(Bytes); } }
        public string ModifiedText { get { return LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); } }
        public string Note { get { return CanDelete ? "" : "存在多处硬链接（安全保留）"; } }
    }

    internal sealed class DuplicateGroup
    {
        public string HashHex { get; set; }
        public long FileBytes { get; set; }
        public readonly List<DuplicateFileEntry> Entries = new List<DuplicateFileEntry>();

        public string ShortHash { get { return !String.IsNullOrEmpty(HashHex) && HashHex.Length > 12 ? HashHex.Substring(0, 12) : (HashHex ?? ""); } }
        public string FileSize { get { return Units.Size(FileBytes); } }
        public int Count { get { return Entries.Count; } }
        public decimal ReclaimableBytes
        {
            get { return (decimal)FileBytes * Math.Max(0, Math.Min(Entries.Count - 1, Entries.Count(e => e.CanDelete))); }
        }
        public string ReclaimableSize { get { return Units.TotalSize(ReclaimableBytes); } }
        public int SelectedCount { get { return Entries.Count(entry => entry.Selected); } }
        public int KeptCount { get { return Entries.Count(entry => !entry.Selected); } }
    }

    internal sealed class DuplicateScanResult
    {
        internal Func<DirectoryProtection> Protection;
        internal DuplicatePathEnvironment Environment;
        public string Root { get; set; }
        public string DriveRoot { get; set; }
        public long MinBytes { get; set; }
        public DateTime CompletedAt { get; set; }
        public long ScannedFiles { get; set; }
        public int SkippedHardLinks { get; set; }
        public int SkippedLinksOrCloud { get; set; }
        public int SkippedProtected { get; set; }
        public int SkippedErrors { get; set; }
        public readonly List<DuplicateGroup> Groups = new List<DuplicateGroup>();

        public decimal MaxReclaimableBytes { get { return Groups.Sum(g => g.ReclaimableBytes); } }
        public int SelectedCount { get { return Groups.Sum(g => g.SelectedCount); } }
        public decimal SelectedBytes { get { return Groups.Sum(g => g.Entries.Where(e => e.Selected).Sum(e => (decimal)e.Bytes)); } }
    }

    internal sealed class DuplicatePlan
    {
        private int consumed;
        public readonly DuplicateScanResult Scan;
        public readonly IReadOnlyList<DuplicateFileEntry> Files;
        internal readonly IReadOnlyList<DuplicateFileEntry> OriginalSelected;
        private readonly Dictionary<DuplicateFileEntry, Target> targets = new Dictionary<DuplicateFileEntry, Target>();
        private readonly string root;

        internal sealed class Target
        {
            internal readonly string Path;
            internal readonly string GroupHash;
            internal readonly FileIdentity Identity;

            internal Target(DuplicateFileEntry file)
            {
                Path = file.Path;
                GroupHash = file.GroupHash;
                Identity = file.Identity;
            }
        }

        internal Target TargetFor(DuplicateFileEntry entry)
        {
            return targets[entry];
        }

        internal bool InScope(string path)
        {
            return root == Scan.Root && !String.IsNullOrEmpty(root) && root.Length > 3 &&
                DiskScanner.LocalScanPath(path) == path && DiskScanner.IsWithin(root, path) &&
                DuplicateFinder.ProtectedReason(path, Scan.Environment) == null;
        }

        internal bool MatchesTarget(DuplicateFileEntry entry, byte[] digest)
        {
            var expected = targets[entry];
            return entry.CanDelete && expected.Path == entry.Path && expected.GroupHash == entry.GroupHash &&
                entry.Bytes == expected.Identity.Bytes && expected.Identity.Matches(entry.Identity) &&
                entry.Sha256Bytes != null && digest != null && entry.Sha256Bytes.SequenceEqual(digest) &&
                InScope(expected.Path);
        }
        public readonly long Bytes;

        internal DuplicatePlan(DuplicateScanResult scan, List<DuplicateFileEntry> files,
            IEnumerable<DuplicateFileEntry> originalSelected = null)
        {
            Scan = scan;
            Files = new List<DuplicateFileEntry>(files).AsReadOnly();
            OriginalSelected = new List<DuplicateFileEntry>(originalSelected ?? files).AsReadOnly();
            root = scan.Root;
            long bytes = 0;
            foreach (var file in Files)
            {
                if (file == null) throw new InvalidDataException("重复文件清单包含空项。");
                bytes = DiskScanner.AddBytes(bytes, file.Bytes);
                targets.Add(file, new Target(file));
            }
            Bytes = bytes;
        }

        public void Consume()
        {
            if (Interlocked.Exchange(ref consumed, 1) != 0)
                throw new InvalidOperationException("此去重清理计划仅限执行一次，请重新预览或扫描。");
        }
    }

    internal sealed class DuplicateDryRunResult
    {
        public DateTime CompletedAt { get; private set; }
        public int Selected { get; private set; }
        public int Eligible { get; private set; }
        public int Skipped { get { return Selected - Eligible; } }
        public long EligibleBytes { get; private set; }
        public readonly IReadOnlyList<DuplicateFileEntry> EligibleFiles;
        public readonly DuplicatePlan ExecutionPlan;
        public readonly IReadOnlyList<string> Details;

        private readonly HashSet<DuplicateFileEntry> previewed;

        public bool MatchesSelection(DuplicateScanResult scan)
        {
            return previewed.SetEquals(scan.Groups.SelectMany(g => g.Entries).Where(e => e.Selected));
        }

        public DuplicateDryRunResult(DuplicatePlan plan, int eligible, long eligibleBytes, List<string> details)
            : this(plan, null, eligible, eligibleBytes, details)
        {
        }

        public DuplicateDryRunResult(DuplicatePlan plan, List<DuplicateFileEntry> eligibleFiles, long eligibleBytes, List<string> details)
        {
            CompletedAt = DateTime.Now;
            previewed = new HashSet<DuplicateFileEntry>(plan.Files);
            Selected = previewed.Count;
            var verifiedList = eligibleFiles != null ? new List<DuplicateFileEntry>(eligibleFiles) : new List<DuplicateFileEntry>();
            EligibleFiles = verifiedList.AsReadOnly();
            Eligible = verifiedList.Count;
            EligibleBytes = eligibleBytes;
            ExecutionPlan = verifiedList.Count > 0 ? new DuplicatePlan(plan.Scan, verifiedList, plan.OriginalSelected) : null;
            Details = details.AsReadOnly();
        }

        private DuplicateDryRunResult(DuplicatePlan plan, List<DuplicateFileEntry> eligibleFiles, int eligible, long eligibleBytes, List<string> details)
        {
            CompletedAt = DateTime.Now;
            previewed = new HashSet<DuplicateFileEntry>(plan.Files);
            Selected = previewed.Count;
            var verifiedList = eligibleFiles != null ? new List<DuplicateFileEntry>(eligibleFiles) : new List<DuplicateFileEntry>();
            EligibleFiles = verifiedList.AsReadOnly();
            Eligible = eligible;
            EligibleBytes = eligibleBytes;
            ExecutionPlan = verifiedList.Count > 0 ? new DuplicatePlan(plan.Scan, verifiedList, plan.OriginalSelected) : null;
            Details = details.AsReadOnly();
        }
    }

    internal sealed class DuplicateDeleteOutcome
    {
        public long? FreeBefore;
        public long? FreeAfter;
        public int Deleted;
        public int Skipped;
        public int NotProcessed;
        public bool Cancelled;
        public long DeletedBytes;
        public string Failure;
        public string AuditWarning;
        public readonly List<string> Details = new List<string>();
    }

    internal static class DuplicateFinder
    {
        public const long DefaultMinBytes = 1048576L;
        private const int EdgeSampleBytes = 65536;
        private const int StreamChunkBytes = 65536;
        private const uint DirectoryAttribute = 0x10;
        private const uint LinkOrCloudAttributes = 0x400 | 0x1000 | 0x40000 | 0x400000;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        private sealed class Candidate
        {
            public string Name;
            public string Path;
            public long Bytes;
            public DateTime LastWriteUtc;
            public FileIdentity Identity;
            public uint Links;
            public byte[] FullSha256;
            public string FullHex;
        }

        public static string ValidateScanRoot(string folderPath, DuplicatePathEnvironment env = null)
        {
            if (String.IsNullOrWhiteSpace(folderPath))
                throw new IOException("请选择要查重的个人文件夹。");
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            var normalized = DiskScanner.LocalScanPath(folderPath);
            if (normalized == null) throw new IOException("请选择规范的本机绝对路径。");
            // Retain the fixed/removable volume check without sending the long suffix to Path.GetFullPath.
            PortableCopy.LocalPath(normalized.Substring(0, 3));
            if (normalized.Length <= 3)
                throw new IOException("严禁直接扫描磁盘根目录（如 " + normalized + "），请选择具体的个人资料目录（如下载、文档、照片、项目目录）。");

            var reason = ProtectedReason(normalized, activeEnv);
            if (reason != null)
                throw new IOException("拒绝扫描受保护目录：" + reason);

            if (!ReachablePlainDirectory(normalized))
                throw new IOException("目录不存在、无法访问或包含重解析点/云盘占位符：" + normalized);

            return normalized;
        }

        public static DuplicateScanResult Scan(string folderPath, long minBytes, CancellationToken token,
            Action<string> progress = null, DuplicatePathEnvironment env = null, Func<DirectoryProtection> protection = null)
        {
            token.ThrowIfCancellationRequested();
            if (minBytes <= 0) throw new ArgumentOutOfRangeException("minBytes", "最小文件阈值必须大于 0 字节。");
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            var root = ValidateScanRoot(folderPath, activeEnv);
            var guarded = DirectoryProtection.ReadVerified(protection);
            if (guarded.Contains(root)) throw new IOException("迁移或回滚目录禁止查重。");
            var result = new DuplicateScanResult
            {
                Protection = protection,
                Environment = activeEnv,
                Root = root,
                DriveRoot = root.Substring(0, 3),
                MinBytes = minBytes
            };

            // Stage 1: Safe traversal + group by exact file size.
            var bySize = new Dictionary<long, List<Candidate>>();
            var folders = new Stack<string>();
            folders.Push(root);
            while (folders.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var folder = folders.Pop();
                if (progress != null) progress("正在扫描目录  " + folder);

                VisitDirectory(folder, result, token, (entry, entryPath) =>
                {
                    if (IsHardcodedSensitiveName(entry.Name))
                    {
                        result.SkippedProtected++;
                        return;
                    }
                    if (entry.IsDirectory)
                    {
                        if (guarded.Contains(entryPath) || ProtectedReason(entryPath, activeEnv) != null)
                            result.SkippedProtected++;
                        else
                            folders.Push(entryPath);
                        return;
                    }

                    if (!CleanupAttributes.Ordinary(entry.Attributes)) return;
                    long length = entry.Length;
                    result.ScannedFiles++;
                    if (length <= 0 || length < minBytes) return;

                    List<Candidate> bucket;
                    if (!bySize.TryGetValue(length, out bucket))
                    {
                        bucket = new List<Candidate>();
                        bySize[length] = bucket;
                    }
                    bucket.Add(new Candidate
                    {
                        Name = entry.Name,
                        Path = entryPath,
                        Bytes = length,
                        LastWriteUtc = FileTimeUtc(entry.WriteLow, entry.WriteHigh)
                    });
                });
            }

            // Stage 2: Read FileIdInfo per same-size bucket and collapse hard links to the same physical file.
            var physicalBuckets = new List<List<Candidate>>();
            foreach (var bucket in bySize.Values)
            {
                token.ThrowIfCancellationRequested();
                if (bucket.Count < 2) continue;
                if (progress != null) progress("正在核对硬链接与文件身份（" + Units.Size(bucket[0].Bytes) + "）");

                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                var distinct = new List<Candidate>(bucket.Count);
                foreach (var candidate in bucket)
                {
                    token.ThrowIfCancellationRequested();
                    string physicalKey;
                    uint links;
                    FileIdentity identity;
                    if (!FileIdentity.TryReadPhysical(candidate.Path, out physicalKey, out links, out identity) ||
                        identity.Bytes != candidate.Bytes)
                    {
                        result.SkippedErrors++;
                        continue;
                    }
                    if (!seenKeys.Add(physicalKey))
                    {
                        result.SkippedHardLinks++;
                        continue;
                    }
                    candidate.Identity = identity;
                    candidate.Links = links;
                    distinct.Add(candidate);
                }

                if (distinct.Count >= 2)
                    physicalBuckets.Add(distinct);
            }

            // Stage 3: Edge sample hash pruning (first/last 64 KiB) followed by verified full SHA-256.
            foreach (var bucket in physicalBuckets)
            {
                token.ThrowIfCancellationRequested();
                long size = bucket[0].Bytes;
                if (progress != null) progress("正在校验文件内容哈希（" + Units.Size(size) + "）");

                var bySample = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
                foreach (var candidate in bucket)
                {
                    token.ThrowIfCancellationRequested();
                    byte[] sampleOrFull;
                    bool isFull;
                    if (!TryComputeSampleOrFullHash(candidate.Path, candidate.Identity, out sampleOrFull, out isFull, token))
                    {
                        result.SkippedErrors++;
                        continue;
                    }
                    string sampleHex = ToHex(sampleOrFull);
                    if (isFull)
                    {
                        candidate.FullSha256 = sampleOrFull;
                        candidate.FullHex = sampleHex;
                    }
                    List<Candidate> sub;
                    if (!bySample.TryGetValue(sampleHex, out sub))
                    {
                        sub = new List<Candidate>();
                        bySample[sampleHex] = sub;
                    }
                    sub.Add(candidate);
                }

                foreach (var sampleBucket in bySample.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if (sampleBucket.Count < 2) continue;

                    var byFullHash = new Dictionary<string, DuplicateGroup>(StringComparer.Ordinal);
                    foreach (var candidate in sampleBucket)
                    {
                        token.ThrowIfCancellationRequested();
                        if (candidate.FullSha256 == null)
                        {
                            byte[] fullBytes;
                            if (!TryComputeFullHash(candidate.Path, candidate.Identity, out fullBytes, token))
                            {
                                result.SkippedErrors++;
                                continue;
                            }
                            candidate.FullSha256 = fullBytes;
                            candidate.FullHex = ToHex(fullBytes);
                        }

                        DuplicateGroup group;
                        if (!byFullHash.TryGetValue(candidate.FullHex, out group))
                        {
                            group = new DuplicateGroup { HashHex = candidate.FullHex, FileBytes = candidate.Bytes };
                            byFullHash[candidate.FullHex] = group;
                        }
                        group.Entries.Add(new DuplicateFileEntry
                        {
                            GroupHash = candidate.FullHex,
                            Name = candidate.Name,
                            Path = candidate.Path,
                            Bytes = candidate.Bytes,
                            LastWriteUtc = candidate.LastWriteUtc,
                            CanDelete = candidate.Links == 1,
                            Selected = false,
                            Identity = candidate.Identity,
                            Sha256Bytes = candidate.FullSha256
                        });
                    }

                    foreach (var group in byFullHash.Values)
                    {
                        if (group.Entries.Count < 2 || !group.Entries.Any(e => e.CanDelete)) continue;
                        group.Entries.Sort((a, b) =>
                        {
                            int byTime = a.LastWriteUtc.CompareTo(b.LastWriteUtc);
                            if (byTime != 0) return byTime;
                            int byLen = a.Path.Length.CompareTo(b.Path.Length);
                            return byLen != 0 ? byLen : String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
                        });
                        result.Groups.Add(group);
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            result.Groups.Sort((a, b) =>
            {
                int byReclaim = b.ReclaimableBytes.CompareTo(a.ReclaimableBytes);
                if (byReclaim != 0) return byReclaim;
                int byFile = b.FileBytes.CompareTo(a.FileBytes);
                return byFile != 0 ? byFile : String.Compare(a.HashHex, b.HashHex, StringComparison.Ordinal);
            });
            token.ThrowIfCancellationRequested();
            result.CompletedAt = DateTime.Now;
            return result;
        }

        public static void ApplySmartSelection(DuplicateScanResult scan, bool keepEarliest, int maxGroups = Int32.MaxValue)
        {
            if (scan == null) return;
            int limit = Math.Max(0, maxGroups);
            for (int i = 0; i < scan.Groups.Count; i++)
            {
                var group = scan.Groups[i];
                if (i >= limit || group.Entries.Count < 2)
                {
                    foreach (var entry in group.Entries)
                        entry.Selected = false;
                    continue;
                }
                DuplicateFileEntry keeper = group.Entries
                    .OrderBy(e => e.CanDelete ? 1 : 0)
                    .ThenBy(e => keepEarliest ? e.LastWriteUtc.Ticks : (long)e.Path.Length)
                    .ThenBy(e => e.Path.Length)
                    .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                    .First();
                foreach (var entry in group.Entries)
                    entry.Selected = entry != keeper && entry.CanDelete;
            }
        }

        public static void ClearSelection(DuplicateScanResult scan)
        {
            if (scan == null) return;
            foreach (var group in scan.Groups)
                foreach (var entry in group.Entries)
                    entry.Selected = false;
        }

        public static DuplicatePlan Prepare(DuplicateScanResult scan, IEnumerable<DuplicateFileEntry> selected)
        {
            if (scan == null) throw new ArgumentNullException("scan");
            if (selected == null) throw new ArgumentNullException("selected");
            var guarded = DirectoryProtection.ReadVerified(scan.Protection);

            var list = selected.Where(entry => entry != null).ToList();
            if (list.Count == 0)
                throw new InvalidOperationException("请至少勾选 1 个需要清理的重复文件副本。");

            var knownEntries = new HashSet<DuplicateFileEntry>();
            foreach (var group in scan.Groups)
                foreach (var entry in group.Entries)
                    knownEntries.Add(entry);

            var selectedSet = new HashSet<DuplicateFileEntry>();
            foreach (var item in list)
            {
                if (!knownEntries.Contains(item))
                    throw new InvalidOperationException("所选文件不属于当前查重扫描结果，请重新扫描。");
                if (guarded.Contains(item.Path) || !DiskScanner.IsWithin(scan.Root, item.Path) ||
                    ProtectedReason(item.Path, scan.Environment) != null)
                    throw new IOException("所选文件位于受保护的迁移或安全禁区目录，禁止删除：" + item.Path);
                if (!item.CanDelete)
                    throw new InvalidOperationException("所选文件存在多处硬链接，禁止删除：" + item.Path);
                if (!selectedSet.Add(item))
                    throw new InvalidOperationException("存在重复选择的条目：" + item.Path);
            }

            EnforceKeepOnePerGroup(scan, selectedSet);
            return new DuplicatePlan(scan, list);
        }

        public static DuplicateDryRunResult DryRun(DuplicatePlan plan, CancellationToken token)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            var eligibleFiles = new List<DuplicateFileEntry>();
            long bytes = 0;
            var details = new List<string>();
            ProcessGroups(plan, token, false, null, (file, problem) =>
            {
                if (problem != null) details.Add(file.Path + "：" + problem);
                else
                {
                    eligibleFiles.Add(file);
                    bytes += file.Bytes;
                }
            });
            return new DuplicateDryRunResult(plan, eligibleFiles, bytes, details);
        }

        public static DuplicateDeleteOutcome Execute(DuplicatePlan plan, CancellationToken token, Action<string> progress = null, CleanupAuditLog auditLog = null)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            DirectoryProtection.ReadVerified(plan.Scan.Protection);
            plan.Consume();
            var outcome = new DuplicateDeleteOutcome { FreeBefore = ReadFreeSpace(plan.Scan.DriveRoot) };
            try
            {
                ProcessGroups(plan, token, true, progress, (file, problem) =>
                {
                    if (problem == null)
                    {
                        outcome.Deleted++;
                        outcome.DeletedBytes += plan.TargetFor(file).Identity.Bytes;
                    }
                    else
                    {
                        outcome.Skipped++;
                        outcome.Details.Add(plan.TargetFor(file).Path + "：" + problem);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                outcome.Cancelled = true;
                outcome.NotProcessed = plan.Files.Count - outcome.Deleted - outcome.Skipped;
            }
            catch (IOException error) { outcome.Failure = error.Message; }
            catch (UnauthorizedAccessException error) { outcome.Failure = error.Message; }
            finally
            {
                if (outcome.Failure != null)
                {
                    outcome.NotProcessed = plan.Files.Count - outcome.Deleted - outcome.Skipped;
                    outcome.Details.Insert(0, "已停止：" + outcome.Failure);
                }
                outcome.FreeAfter = ReadFreeSpace(plan.Scan.DriveRoot);
                if (auditLog != null)
                {
                    outcome.AuditWarning = auditLog.TryAppend(new CleanupAuditEntry
                    {
                        Module = "重复文件去重",
                        Target = plan.Scan.Root,
                        DeletedCount = outcome.Deleted,
                        SkippedCount = outcome.Skipped,
                        NotProcessedCount = outcome.NotProcessed,
                        DeletedBytes = outcome.DeletedBytes,
                        FreedBytes = outcome.DeletedBytes,
                        FreeSpaceDeltaBytes = (outcome.FreeBefore.HasValue && outcome.FreeAfter.HasValue)
                            ? (long?)(outcome.FreeAfter.Value - outcome.FreeBefore.Value)
                            : null,
                        Cancelled = outcome.Cancelled,
                        Details = outcome.Details
                    });
                }
            }
            return outcome;
        }

        private static void ProcessGroups(DuplicatePlan plan, CancellationToken token, bool delete,
            Action<string> progress, Action<DuplicateFileEntry, string> record)
        {
            token.ThrowIfCancellationRequested();
            var guarded = DirectoryProtection.ReadVerified(plan.Scan.Protection);
            var selected = new HashSet<DuplicateFileEntry>(plan.OriginalSelected);
            foreach (var item in plan.Files) selected.Add(item);
            EnforceKeepOnePerGroup(plan.Scan, selected);
            var groups = plan.Scan.Groups.ToDictionary(g => g.HashHex, StringComparer.Ordinal);
            foreach (var batch in plan.Files.GroupBy(e => plan.TargetFor(e).GroupHash, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                DuplicateGroup group;
                var firstDigest = batch.First().Sha256Bytes;
                var digest = firstDigest == null ? null : (byte[])firstDigest.Clone();
                bool valid = digest != null && digest.Length == 32 && ToHex(digest) == batch.Key &&
                    batch.All(e => e.Sha256Bytes != null && e.Sha256Bytes.SequenceEqual(digest));
                using (var keeper = valid && groups.TryGetValue(batch.Key, out group)
                    ? PinKeeper(plan, group, selected, digest, guarded, token) : null)
                {
                    foreach (var file in batch)
                    {
                        token.ThrowIfCancellationRequested();
                        var target = plan.TargetFor(file);
                        if (guarded.Contains(target.Path) || !plan.MatchesTarget(file, digest))
                        {
                            record(file, "迁移、回滚或安全禁区受保护");
                            continue;
                        }
                        if (keeper == null)
                        {
                            record(file, "无法锁定并验证任何保留副本，已跳过整组");
                            continue;
                        }
                        if (progress != null) progress("正在安全删除重复副本  " + target.Path);
                        token.ThrowIfCancellationRequested();
                        if (!plan.MatchesTarget(file, digest))
                        {
                            record(file, "预演后清理目标发生变化，已安全保留");
                            continue;
                        }
                        record(file, delete
                            ? FileIdentity.DeleteVerified(target.Path, target.Identity, digest, token, () =>
                            {
                                var reason = DirectoryProtection.BeforeDelete(plan.Scan.Protection, target.Path, token);
                                if (reason != null) return reason;
                                return plan.MatchesTarget(file, digest) ? null : "预演后清理目标发生变化，已安全保留";
                            })
                            : FileIdentity.VerifyUnchanged(target.Path, target.Identity, digest, token));
                    }
                }
            }
        }

        private static IDisposable PinKeeper(DuplicatePlan plan, DuplicateGroup group, HashSet<DuplicateFileEntry> selected,
            byte[] digest, DirectoryProtection guarded, CancellationToken token)
        {
            foreach (var entry in group.Entries)
            {
                if (entry == null || selected.Contains(entry) || guarded.Contains(entry.Path) || !plan.InScope(entry.Path)) continue;
                var keeper = FileIdentity.PinVerifiedKeeper(entry.Path, entry.Identity, digest, token);
                if (keeper != null) return keeper;
            }
            return null;
        }

        private static void EnforceKeepOnePerGroup(DuplicateScanResult scan, HashSet<DuplicateFileEntry> selectedSet)
        {
            foreach (var group in scan.Groups)
            {
                if (!group.Entries.Any(entry => selectedSet.Contains(entry))) continue;
                int kept = group.Entries.Count(entry => !selectedSet.Contains(entry));
                if (kept < 1)
                {
                    throw new InvalidOperationException("重复组（" + group.ShortHash + "）至少必须保留 1 份副本，已拦截全选删除操作。");
                }
            }
        }

        internal static bool IsHardcodedSensitiveName(string name)
        {
            if (String.IsNullOrWhiteSpace(name)) return false;
            var trimmed = name.Trim();
            return String.Equals(trimmed, ".git", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(trimmed, ".ssh", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(trimmed, ".env", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(".env.", StringComparison.OrdinalIgnoreCase);
        }

        internal static string SensitiveSegmentReason(string normalizedPath)
        {
            if (String.IsNullOrWhiteSpace(normalizedPath)) return null;
            var parts = normalizedPath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (String.Equals(part, ".git", StringComparison.OrdinalIgnoreCase))
                    return "Git 版本控制元数据安全禁区 (.git)";
                if (String.Equals(part, ".ssh", StringComparison.OrdinalIgnoreCase))
                    return "SSH 密钥安全禁区 (.ssh)";
                if (String.Equals(part, ".env", StringComparison.OrdinalIgnoreCase) ||
                    part.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
                    return "环境变量凭证文件 (.env)";
            }
            return null;
        }

        internal static string ProtectedReason(string normalizedPath, DuplicatePathEnvironment env)
        {
            normalizedPath = DiskScanner.LocalScanPath(normalizedPath);
            if (normalizedPath == null || env == null) return "无法核实本地路径或受保护目录";
            var sensitive = SensitiveSegmentReason(normalizedPath);
            if (sensitive != null) return sensitive;
            var drive = normalizedPath.Substring(0, 3);
            if (!String.IsNullOrEmpty(drive))
            {
                var fixedDirs = new[]
                {
                    new[] { Path.Combine(drive, "Windows"), "Windows 系统目录" },
                    new[] { Path.Combine(drive, "Program Files"), "Program Files 程序目录" },
                    new[] { Path.Combine(drive, "Program Files (x86)"), "Program Files (x86) 程序目录" },
                    new[] { Path.Combine(drive, "ProgramData"), "ProgramData 数据目录" },
                    new[] { Path.Combine(drive, "$Recycle.Bin"), "系统回收站目录 ($Recycle.Bin)" },
                    new[] { Path.Combine(drive, "System Volume Information"), "System Volume Information 卷元数据目录" }
                };
                foreach (var pair in fixedDirs)
                {
                    if (IsSameOrChild(normalizedPath, pair[0])) return pair[1];
                }
            }

            var envDirs = new[]
            {
                new[] { env.WindowsDir, "Windows 系统目录" },
                new[] { env.ProgramFiles, "Program Files 程序目录" },
                new[] { env.ProgramFilesX86, "Program Files (x86) 程序目录" },
                new[] { env.ProgramData, "ProgramData 数据目录" },
                new[] { env.LocalAppData, "用户 AppData\\Local 应用数据目录" },
                new[] { env.RoamingAppData, "用户 AppData\\Roaming 应用数据目录" },
                new[] { env.RecycleBinDir, "系统回收站目录 ($Recycle.Bin)" },
                new[] { env.SystemVolumeInformationDir, "System Volume Information 卷元数据目录" },
                new[] { String.IsNullOrWhiteSpace(env.UserProfile) ? null : Path.Combine(env.UserProfile, "AppData"), "用户 AppData 目录" }
            };
            foreach (var pair in envDirs)
            {
                if (!String.IsNullOrWhiteSpace(pair[0]) && IsSameOrChild(normalizedPath, pair[0]))
                    return pair[1];
            }

            if (env.BlockGenericUsersAppData)
            {
                var rest = normalizedPath.Length > 3 ? normalizedPath.Substring(3) : "";
                var parts = rest.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 &&
                    String.Equals(parts[0], "Users", StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(parts[2], "AppData", StringComparison.OrdinalIgnoreCase))
                {
                    return "用户 AppData 应用数据目录";
                }
            }

            return null;
        }

        private static bool IsSameOrChild(string candidate, string blockedRoot)
        {
            var root = DiskScanner.LocalScanPath(blockedRoot);
            return root == null || PortableCopy.Within(root, candidate);
        }

        internal static bool ReachablePlainDirectory(string path)
        {
            return DiskScanner.LocalDirectoryChain(path);
        }

        private static void VisitDirectory(string folder, DuplicateScanResult result, CancellationToken token, Action<FindData, string> yieldEntry)
        {
            token.ThrowIfCancellationRequested();
            var safety = new ScanResult();
            using (var pin = DiskScanner.PinReachableDirectory(folder, safety))
            {
                if (pin == null)
                {
                    result.SkippedErrors += safety.ErrorCount;
                    result.SkippedLinksOrCloud += safety.LinkCount;
                    return;
                }
                VisitPinnedDirectory(folder, result, token, yieldEntry);
            }
        }

        private static void VisitPinnedDirectory(string folder, DuplicateScanResult result, CancellationToken token, Action<FindData, string> yieldEntry)
        {
            token.ThrowIfCancellationRequested();
            var prefix = folder.EndsWith("\\") ? folder : folder + "\\";
            FindData entry;
            var handle = FindFirstFileEx(@"\\?\" + prefix + "*", 1, out entry, 0, IntPtr.Zero, 2);
            int last = Marshal.GetLastWin32Error();
            if (handle == InvalidHandle && last == 87)
            {
                handle = FindFirstFileEx(@"\\?\" + prefix + "*", 1, out entry, 0, IntPtr.Zero, 0);
                last = Marshal.GetLastWin32Error();
            }
            if (handle == InvalidHandle)
            {
                result.SkippedErrors++;
                return;
            }
            try
            {
                do
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Name == "." || entry.Name == "..") continue;
                    if (entry.IsUnsafeLinkOrCloud) result.SkippedLinksOrCloud++;
                    else yieldEntry(entry, prefix + entry.Name);
                } while (FindNextFile(handle, out entry));
                last = Marshal.GetLastWin32Error();
                if (last != 18) result.SkippedErrors++;
            }
            finally { FindClose(handle); }
        }

        private static bool TryComputeSampleOrFullHash(string path, FileIdentity expected, out byte[] digest, out bool isFull, CancellationToken token)
        {
            digest = null;
            isFull = false;
            try
            {
                if (expected.Bytes <= EdgeSampleBytes * 2L)
                {
                    isFull = true;
                    return TryComputeFullHash(path, expected, out digest, token);
                }
                using (var stream = FileIdentity.OpenVerifiedReadStream(path, expected))
                {
                    if (stream == null || stream.Length != expected.Bytes) return false;
                    var head = new byte[EdgeSampleBytes];
                    var tail = new byte[EdgeSampleBytes];
                    if (!ReadExact(stream, head, EdgeSampleBytes, token)) return false;
                    stream.Seek(expected.Bytes - EdgeSampleBytes, SeekOrigin.Begin);
                    if (!ReadExact(stream, tail, EdgeSampleBytes, token)) return false;

                    FileIdentity after;
                    uint links;
                    string key;
                    if (!FileIdentity.TryReadPhysical(path, out key, out links, out after) || !after.Matches(expected))
                        return false;

                    using (var sha = SHA256.Create())
                    {
                        sha.TransformBlock(head, 0, head.Length, null, 0);
                        sha.TransformFinalBlock(tail, 0, tail.Length);
                        digest = sha.Hash;
                        return digest != null;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool TryComputeFullHash(string path, FileIdentity expected, out byte[] digest, CancellationToken token)
        {
            digest = null;
            try
            {
                using (var stream = FileIdentity.OpenVerifiedReadStream(path, expected))
                {
                    if (stream == null || stream.Length != expected.Bytes) return false;
                    var buffer = new byte[StreamChunkBytes];
                    using (var sha = SHA256.Create())
                    {
                        int read;
                        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            sha.TransformBlock(buffer, 0, read, null, 0);
                        }
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                        digest = sha.Hash;
                    }
                    FileIdentity after;
                    uint links;
                    string key;
                    if (digest == null || !FileIdentity.TryReadPhysical(path, out key, out links, out after) || !after.Matches(expected))
                    {
                        digest = null;
                        return false;
                    }
                    return true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool ReadExact(Stream stream, byte[] buffer, int count, CancellationToken token)
        {
            int offset = 0;
            while (offset < count)
            {
                token.ThrowIfCancellationRequested();
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static long? ReadFreeSpace(string driveRoot)
        {
            if (String.IsNullOrWhiteSpace(driveRoot)) return null;
            try { return new DriveInfo(driveRoot).TotalFreeSpace; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static DateTime FileTimeUtc(uint low, uint high)
        {
            long fileTime = ((long)high << 32) | low;
            return fileTime > 0 ? DateTime.FromFileTimeUtc(fileTime) : DateTime.MinValue;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FindData
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow, Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
            public bool IsDirectory { get { return (Attributes & DirectoryAttribute) != 0; } }
            public bool IsUnsafeLinkOrCloud { get { return (Attributes & LinkOrCloudAttributes) != 0; } }
            public long Length { get { return ((long)SizeHigh << 32) | SizeLow; } }
        }

        [DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileEx(string path, int level, out FindData data, int operation, IntPtr filter, int flags);
        [DllImport("kernel32.dll", EntryPoint = "FindNextFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFile(IntPtr handle, out FindData data);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr handle);
    }
}
