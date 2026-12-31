using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DiskDesk
{
    internal static class CleanupAttributes
    {
        private const uint CloudRecallAttributes = 0x40000U | 0x400000U;

        // A cleanup candidate is a plain, writable, locally present file.
        public static bool Ordinary(uint attrs)
        {
            const uint excluded = (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
                | FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.Device) | CloudRecallAttributes;
            return (attrs & excluded) == 0;
        }

        public static bool ArtifactFile(uint attrs)
        {
            const uint excluded = (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
                | FileAttributes.System | FileAttributes.Device) | CloudRecallAttributes;
            return (attrs & excluded) == 0;
        }
    }

    internal enum CleanupSourceKind
    {
        StandardFolder,
        BrowserCache,
        ElectronCache,
        GpuShaderCache,
        DevToolCache,
        UpdaterCache
    }

    internal sealed class CleanupSource
    {
        public readonly string Id;
        public readonly string Name;
        public readonly string Path;
        public readonly string Browser;
        public readonly CleanupSourceKind Kind;
        public readonly string ProcessLabel;
        public bool IsCache { get { return Kind == CleanupSourceKind.BrowserCache || Kind == CleanupSourceKind.ElectronCache; } }
        public bool RequiresManualReview { get { return Kind == CleanupSourceKind.UpdaterCache; } }

        public CleanupSource(string id, string name, string path, string browser = null,
            CleanupSourceKind kind = CleanupSourceKind.StandardFolder, string processLabel = null)
        {
            Id = id;
            Name = name;
            Path = path;
            Browser = browser;
            Kind = (kind == CleanupSourceKind.StandardFolder && browser != null) ? CleanupSourceKind.BrowserCache : kind;
            ProcessLabel = processLabel;
        }

        public bool Contains(string file)
        {
            if (String.IsNullOrEmpty(file) || DiskScanner.LocalScanPath(file) != file ||
                !DiskScanner.IsWithin(Path, file)) return false;
            if (Kind == CleanupSourceKind.GpuShaderCache)
                return GpuShaderCache.AllowedInSource(Path, file);
            if (Kind == CleanupSourceKind.DevToolCache)
                return DevToolCache.AllowedInSource(Path, file);
            if (Kind == CleanupSourceKind.UpdaterCache)
                return UpdaterCache.AllowedInSource(Path, file);
            return !IsCache || String.Equals(DiskScanner.LocalParent(file), DiskScanner.LocalScanPath(Path),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class CleanupFile
    {
        public readonly CleanupSource Source;
        public readonly FileIdentity Identity;
        private readonly byte[] recycleId;
        public bool IsRecycleItem { get { return recycleId != null; } }
        internal byte[] RecycleId { get { return recycleId == null ? null : (byte[])recycleId.Clone(); } }
        public readonly bool IsDirectory;
        internal readonly string DirectoryKey;
        public string Name { get; private set; }
        public string Path { get; private set; }
        public string Location { get; private set; }
        public string Group { get { return Source.Name; } }
        public bool RequiresManualReview { get { return Source != null && Source.RequiresManualReview; } }
        public long Bytes { get { return IsDirectory ? 0L : Identity.Bytes; } }
        public string Size { get { return IsDirectory ? "空目录" : Units.Size(Bytes); } }
        public string ExactSize { get { return IsDirectory ? "0 字节（空目录）" : Bytes.ToString("N0") + " 字节"; } }

        public CleanupFile(CleanupSource source, string name, string path, FileIdentity identity, byte[] recycleId,
            string location = null, bool isDirectory = false, string directoryKey = null)
        {
            Source = source;
            Name = name;
            Path = path;
            Location = location ?? path;
            Identity = identity;
            this.recycleId = recycleId == null ? null : (byte[])recycleId.Clone();
            IsDirectory = isDirectory;
            DirectoryKey = directoryKey;
        }
    }

    internal sealed class CleanupPlan
    {
        private int started;
        public readonly CleanupEngine Engine;
        public readonly IReadOnlyList<CleanupFile> Files;
        public readonly IReadOnlyList<string> Notes;
        public readonly int Excluded;
        public readonly long Bytes;
        public readonly int TempAgeDays;
        internal readonly long TempCutoffFileTime;
        internal readonly string TempSourcePath;
        internal readonly Dictionary<string, string> TempAncestorKeys;
        internal readonly Dictionary<string, ChromiumCache.BlockCacheOwnership> BlockOwnerships;
        internal readonly HashSet<string> ExcludedCacheDirs;

        public CleanupPlan(CleanupEngine engine, List<CleanupFile> files, List<string> notes, int excluded,
            int tempAgeDays = 7, string tempSourcePath = null, long tempCutoffFileTime = 0,
            Dictionary<string, string> tempAncestorKeys = null,
            Dictionary<string, ChromiumCache.BlockCacheOwnership> blockOwnerships = null,
            HashSet<string> excludedCacheDirs = null)
        {
            Engine = engine;
            Files = new List<CleanupFile>(files).AsReadOnly();
            Notes = new List<string>(notes).AsReadOnly();
            Excluded = excluded;
            // Validate the maximum possible selection before rehearsal or any destructive operation.
            long bytes = 0;
            foreach (var file in Files)
            {
                if (file == null || file.Source == null || String.IsNullOrEmpty(file.Path))
                    throw new InvalidDataException("清理预览包含无效的候选项。");
                bytes = DiskScanner.AddBytes(bytes, file.Bytes);
            }
            Bytes = bytes;
            TempAgeDays = tempAgeDays;
            TempSourcePath = tempSourcePath;
            TempCutoffFileTime = tempCutoffFileTime;
            TempAncestorKeys = tempAncestorKeys ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            BlockOwnerships = blockOwnerships ?? new Dictionary<string, ChromiumCache.BlockCacheOwnership>(StringComparer.OrdinalIgnoreCase);
            ExcludedCacheDirs = excludedCacheDirs ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        public void Consume()
        {
            if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("此清理预览已使用，请重新预览。");
        }
    }

    internal sealed class CleanupOutcome
    {
        public long? FreeBefore;
        public long? FreeAfter;
        public int Deleted;
        public int DeletedDirectories;
        public int Skipped;
        public int NotProcessed;
        public int NotProcessedDirectories;
        public bool Cancelled;
        public string Failure;
        public long DeletedBytes;
        public string AuditWarning;
        public readonly List<string> Details = new List<string>();
    }

    internal sealed class CleanupRehearsal
    {
        public DateTime CompletedAt { get; private set; }
        public string Drive { get; private set; }
        public int Selected { get; private set; }
        public int Eligible { get; private set; }
        public readonly long EligibleBytes;
        public readonly IReadOnlyList<string> Details;
        public int Skipped { get { return Selected - Eligible; } }

        public CleanupRehearsal(string drive, int selected, int eligible, long eligibleBytes, List<string> details)
        {
            CompletedAt = DateTime.Now;
            Drive = drive.TrimEnd('\\');
            Selected = selected;
            Eligible = eligible;
            EligibleBytes = eligibleBytes;
            Details = details.AsReadOnly();
        }
    }

    internal sealed class CleanupEngine
    {
        private readonly DiskScanner scanner;
        private readonly Func<DirectoryProtection> protection;
        private readonly string drive;
        private readonly CleanupSource[] sources;
        private readonly CleanupSource recycle;
        private readonly string localCaches;
        private readonly string roamingCaches;
        private readonly Func<string, bool> browserRunning;
        private readonly CleanupAuditLog auditLog;

        public CleanupEngine(DiskScanner scanner, string drive, IEnumerable<CleanupSource> sources, bool includeRecycle,
            string localCaches = null, Func<string, bool> browserRunning = null, string roamingCaches = null,
            Func<DirectoryProtection> protection = null, CleanupAuditLog auditLog = null)
        {
            this.scanner = scanner;
            this.protection = protection ?? (() => new DirectoryProtection());
            this.drive = drive;
            this.sources = sources.ToArray();
            this.localCaches = localCaches;
            this.roamingCaches = roamingCaches;
            this.browserRunning = browserRunning ?? ChromiumCache.IsBrowserRunning;
            this.auditLog = auditLog;
            if (includeRecycle) recycle = new CleanupSource("recycle", DiskLayout.DriveName(drive) + "回收站", Path.Combine(drive, "$Recycle.Bin"));
        }

        public static CleanupEngine ForDrive(DiskScanner scanner, string drive, Func<DirectoryProtection> protection = null, CleanupAuditLog auditLog = null)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!String.IsNullOrWhiteSpace(local) && !String.Equals(Path.GetPathRoot(local), drive, StringComparison.OrdinalIgnoreCase))
                local = null;
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!String.IsNullOrWhiteSpace(roaming) && !String.Equals(Path.GetPathRoot(roaming), drive, StringComparison.OrdinalIgnoreCase))
                roaming = null;
            return new CleanupEngine(scanner, drive, DirectoryProtection.StandardSources(local), true, local, null, roaming, protection, auditLog);
        }

        public CleanupPreview Preview(CancellationToken token, int tempAgeDays = 7)
        {
            if (tempAgeDays < 1) throw new ArgumentOutOfRangeException("tempAgeDays");
            var protectedPaths = DirectoryProtection.ReadVerified(protection);
            var preview = new CleanupPreview { TempAgeDays = tempAgeDays };
            var cutoff = DateTime.UtcNow.AddDays(-7);
            var tempCutoff = DateTime.UtcNow.AddDays(-tempAgeDays);
            var tempCutoffFileTime = tempCutoff.ToFileTimeUtc();
            foreach (var source in sources)
            {
                bool isTemp = String.Equals(source.Id, "temp", StringComparison.Ordinal);
                var sourceCutoff = isTemp ? tempCutoff : cutoff;
                var summary = scanner.MeasureCandidate(drive, source.Path, sourceCutoff, token, constructCandidate: path =>
                {
                    FileIdentity ignored;
                    return !protectedPaths.Contains(path) && source.Contains(path) && FileIdentity.Read(path, out ignored);
                });
                long emptyDirCount = 0;
                if (isTemp)
                {
                    foreach (var dir in scanner.CollectExpiredEmptyDirectories(drive, source.Path, sourceCutoff, token,
                        candidate => !protectedPaths.Contains(candidate)))
                    {
                        string ignoredKey;
                        long dirWrite;
                        if (FileIdentity.TryReadSafeEmptyDirectory(dir, out ignoredKey, out dirWrite) && dirWrite <= tempCutoffFileTime)
                            emptyDirCount++;
                    }
                }
                if (summary.Note != null) preview.Notes.Add(source.Name + "：" + summary.Note);
                if (summary.Count > Int64.MaxValue - emptyDirCount) throw new IOException("清理项数量超出统计范围。");
                if (summary.Count + emptyDirCount != 0)
                    preview.Items.Add(new CleanupItem
                    {
                        Id = source.Id, Name = source.Name, Category = "系统与临时", Path = source.Path, Count = summary.Count + emptyDirCount,
                        Bytes = summary.Bytes, Rule = isTemp
                            ? "最后修改超过 " + tempAgeDays + " 天的普通文件与过期空子目录（预览后可逐项核对）"
                            : "最后修改超过 7 天的普通文件"
                    });
            }
            if (!String.IsNullOrWhiteSpace(localCaches))
            {
                var group = new CleanupItem
                {
                    Id = ChromiumCache.Category, Name = ChromiumCache.Title, Category = "浏览器缓存", Rule = ChromiumCache.Rule,
                    IsRecommendedPureCache = true
                };
                MeasureVerifiedCacheGroup(CacheSources(token), group, preview.Notes, token, protectedPaths);
                preview.Items.Add(group);

                var gpu = new CleanupItem
                {
                    Id = GpuShaderCache.Category, Name = GpuShaderCache.Title, Category = "GPU 缓存", Rule = GpuShaderCache.Rule,
                    IsRecommendedPureCache = true
                };
                foreach (var source in GpuSources())
                {
                    var summary = scanner.MeasureCandidate(drive, source.Path, DateTime.UtcNow, token, topLevelOnly: false, constructCandidate: path =>
                    {
                        FileIdentity ignored;
                        return !protectedPaths.Contains(path) && source.Contains(path) && FileIdentity.Read(path, out ignored, CacheFormat.None);
                    });
                    AddMeasurement(gpu, summary);
                    if (summary.Note != null) preview.Notes.Add(source.Name + "：" + summary.Note);
                }
                if (gpu.Count != 0) preview.Items.Add(gpu);

                var devTools = new CleanupItem
                {
                    Id = DevToolCache.Category, Name = DevToolCache.Title, Category = DevToolCache.UiCategory, Rule = DevToolCache.Rule,
                    Picked = false, RequiresManualReview = false, IsRecommendedPureCache = true
                };
                foreach (var source in DevToolSources())
                {
                    var summary = scanner.MeasureCandidate(drive, source.Path, DateTime.UtcNow, token, topLevelOnly: false, constructCandidate: path =>
                    {
                        FileIdentity ignored;
                        return !protectedPaths.Contains(path) && source.Contains(path) && FileIdentity.Read(path, out ignored, CacheFormat.None);
                    });
                    AddMeasurement(devTools, summary);
                    if (summary.Note != null) preview.Notes.Add(source.Name + "：" + summary.Note);
                }
                if (devTools.Count != 0) preview.Items.Add(devTools);

                var updaters = new CleanupItem
                {
                    Id = UpdaterCache.Category, Name = UpdaterCache.Title, Category = UpdaterCache.UiCategory, Rule = UpdaterCache.Rule,
                    Picked = false, RequiresManualReview = true, IsRecommendedPureCache = false
                };
                foreach (var source in UpdaterSources(token))
                {
                    var summary = scanner.MeasureCandidate(drive, source.Path, DateTime.UtcNow, token, topLevelOnly: false, constructCandidate: path =>
                    {
                        FileIdentity ignored;
                        return !protectedPaths.Contains(path) && source.Contains(path) && FileIdentity.Read(path, out ignored, CacheFormat.None);
                    });
                    AddMeasurement(updaters, summary);
                    if (summary.Note != null) preview.Notes.Add(source.Name + "：" + summary.Note);
                }
                if (updaters.Count != 0) preview.Items.Add(updaters);
            }
            if (!String.IsNullOrWhiteSpace(roamingCaches))
            {
                var electron = new CleanupItem
                {
                    Id = ChromiumCache.ElectronCategory, Name = ChromiumCache.ElectronTitle,
                    Category = "应用缓存", Rule = ChromiumCache.ElectronRule, IsRecommendedPureCache = true
                };
                MeasureVerifiedCacheGroup(ElectronCacheSources(token), electron, preview.Notes, token, protectedPaths);
                if (electron.Count != 0) preview.Items.Add(electron);
            }
            token.ThrowIfCancellationRequested();
            if (recycle != null)
            {
                var bin = DiskScanner.QueryRecycleBin(drive);
                if (bin.ItemCount > 0)
                    preview.Items.Add(new CleanupItem
                    {
                        Id = recycle.Id, Name = recycle.Name, Category = "回收站", Path = recycle.Path, Count = bin.ItemCount, Bytes = bin.Size,
                        Rule = "Windows 统计，确认时复核普通文件。回收站中的文件夹不在本次清理范围内。"
                    });
                else if (bin.ItemCount < 0) preview.Notes.Add("Windows 未提供 " + DiskLayout.DriveName(drive) + "回收站统计。");
            }
            return preview;
        }

        internal static void AddMeasurement(CleanupItem group, DiskScanner.CandidateMeasurement measurement)
        {
            if (measurement.Count < 0 || group.Count < 0 || measurement.Count > Int64.MaxValue - group.Count)
                throw new IOException("缓存文件数量超出统计范围，已停止预览。");
            var bytes = DiskScanner.AddBytes(group.Bytes, measurement.Bytes);
            group.Count += measurement.Count;
            group.Bytes = bytes;
        }

        private void MeasureVerifiedCacheGroup(IEnumerable<CleanupSource> cacheSources, CleanupItem group, List<string> notes, CancellationToken token, DirectoryProtection protectedPaths)
        {
            foreach (var source in cacheSources)
            {
                ChromiumCache.BlockCacheOwnership ownership;
                bool hasOwnership = ChromiumCache.TryReadBlockOwnership(source.Path, out ownership);
                var summary = scanner.MeasureCandidate(drive, source.Path, DateTime.UtcNow, token, topLevelOnly: true,
                    constructCandidate: path =>
                    {
                        var format = ChromiumCache.Format(path);
                        if (format == CacheFormat.None) return false;
                        if (ChromiumCache.IsBlockCacheFormat(format))
                        {
                            if (!hasOwnership) return false;
                            if (format == CacheFormat.BlockExternal && !ownership.ContainsExternal(path)) return false;
                        }
                        FileIdentity ignored;
                        return !protectedPaths.Contains(path) && FileIdentity.Read(path, out ignored, format);
                    });
                AddMeasurement(group, summary);
                if (summary.Note != null) notes.Add(source.Name + "：" + summary.Note);
            }
        }

        public CleanupPlan Prepare(IEnumerable<string> selected, CancellationToken token, int tempAgeDays = 7)
        {
            if (tempAgeDays < 1) throw new ArgumentOutOfRangeException("tempAgeDays");
            var protectedPaths = DirectoryProtection.ReadVerified(protection);
            var wanted = new HashSet<string>(selected, StringComparer.Ordinal);
            var files = new List<CleanupFile>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var notes = new List<string>();
            int excluded = 0;
            var cutoff = DateTime.UtcNow.AddDays(-7);
            var tempCutoff = DateTime.UtcNow.AddDays(-tempAgeDays);
            var tempCutoffFileTime = tempCutoff.ToFileTimeUtc();
            var tempAncestorKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var blockOwnerships = new Dictionary<string, ChromiumCache.BlockCacheOwnership>(StringComparer.OrdinalIgnoreCase);
            var excludedCacheDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selectedSources = sources.Where(source => wanted.Contains(source.Id));
            if (wanted.Contains(ChromiumCache.Category)) selectedSources = selectedSources.Concat(CacheSources(token));
            if (wanted.Contains(ChromiumCache.ElectronCategory)) selectedSources = selectedSources.Concat(ElectronCacheSources(token));
            if (wanted.Contains(GpuShaderCache.Category)) selectedSources = selectedSources.Concat(GpuSources());
            if (wanted.Contains(DevToolCache.Category)) selectedSources = selectedSources.Concat(DevToolSources());
            if (wanted.Contains(UpdaterCache.Category)) selectedSources = selectedSources.Concat(UpdaterSources(token));
            foreach (var source in selectedSources)
            {
                bool isImmediate = source.IsCache || source.Kind == CleanupSourceKind.GpuShaderCache ||
                    source.Kind == CleanupSourceKind.DevToolCache || source.Kind == CleanupSourceKind.UpdaterCache;
                bool isTempSource = String.Equals(source.Id, "temp", StringComparison.Ordinal);
                var deadline = isImmediate ? DateTime.UtcNow : (isTempSource ? tempCutoff : cutoff);
                var deadlineFileTime = deadline.ToFileTimeUtc();
                ChromiumCache.BlockCacheOwnership ownership = null;
                bool hasOwnership = source.IsCache && ChromiumCache.TryReadBlockOwnership(source.Path, out ownership);
                if (hasOwnership && ownership != null)
                {
                    blockOwnerships[source.Path] = ownership;
                    if (ownership.ExcludedRankings) excludedCacheDirs.Add(source.Path);
                }
                var summary = scanner.MeasureCandidate(drive, source.Path, deadline, token, path =>
                {
                    var format = source.IsCache ? ChromiumCache.Format(path) : CacheFormat.None;
                    FileIdentity identity;
                    if (protectedPaths.Contains(path) || !source.Contains(path) ||
                        (source.IsCache && !IsAllowedCacheFormat(format, hasOwnership, ownership, path)) ||
                        !FileIdentity.Read(path, out identity, format) || identity.Write > deadlineFileTime)
                    {
                        if (source.IsCache && IsAssociatedCacheFormat(format, hasOwnership, ownership, path))
                            excludedCacheDirs.Add(source.Path);
                        excluded++;
                        return;
                    }
                    if (seen.Add(path))
                    {
                        files.Add(new CleanupFile(source, System.IO.Path.GetFileName(path), path, identity, null));
                        if (isTempSource) CaptureTempAncestorKeys(source.Path, path, protectedPaths, tempAncestorKeys);
                    }
                }, topLevelOnly: source.IsCache, constructCandidate: source.IsCache
                    ? (Func<string, bool>)(path =>
                    {
                        var format = ChromiumCache.Format(path);
                        return IsAllowedCacheFormat(format, hasOwnership, ownership, path);
                    })
                    : null,
                    skipped: !source.IsCache ? (Action<string>)null : path =>
                    {
                        var format = ChromiumCache.Format(path);
                        if (IsAssociatedCacheFormat(format, hasOwnership, ownership, path))
                        {
                            excluded++;
                            excludedCacheDirs.Add(source.Path);
                        }
                    });
                if (source.IsCache && hasOwnership && summary.Note != null)
                    excludedCacheDirs.Add(source.Path);
                if (summary.Note != null) notes.Add(source.Name + "：" + summary.Note);
            }
            string tempSourcePath = null;
            var tempSource = sources.FirstOrDefault(source => String.Equals(source.Id, "temp", StringComparison.Ordinal));
            if (wanted.Contains("temp") && tempSource != null)
            {
                tempSourcePath = tempSource.Path;
                foreach (var dir in scanner.CollectExpiredEmptyDirectories(drive, tempSourcePath, tempCutoff, token,
                    candidate => !protectedPaths.Contains(candidate)))
                {
                    string key;
                    long dirWrite;
                    if (!FileIdentity.TryReadSafeEmptyDirectory(dir, out key, out dirWrite) || dirWrite > tempCutoffFileTime)
                    {
                        excluded++;
                        continue;
                    }
                    if (seen.Add("DIR:" + dir))
                    {
                        var dirName = System.IO.Path.GetFileName(dir.TrimEnd('\\'));
                        files.Add(new CleanupFile(tempSource, dirName + "（空目录）", dir,
                            new FileIdentity { Write = dirWrite }, null, dir, true, key));
                    }
                }
            }
            if (recycle != null && wanted.Contains(recycle.Id))
            {
                try
                {
                    excluded += RecycleItems.Collect(recycle, token, files);
                }
                catch (COMException error) { notes.Add("Windows 未能读取回收站文件清单（0x" + error.ErrorCode.ToString("X8") + "）。"); }
                catch (IOException error) { notes.Add("回收站清单读取失败：" + error.Message); }
            }
            token.ThrowIfCancellationRequested();
            var ordered = files
                .OrderBy(file => file.IsDirectory ? 1 : 0)
                .ThenBy(file => file.IsDirectory ? -file.Path.Length : 0)
                .ThenBy(file => file.Group, StringComparer.CurrentCulture)
                .ThenBy(file => CacheOrderRank(file))
                .ThenBy(file => file.Path, StringComparer.Ordinal)
                .ToList();
            return new CleanupPlan(this, ordered, notes, excluded, tempAgeDays, tempSourcePath, tempCutoffFileTime, tempAncestorKeys, blockOwnerships, excludedCacheDirs);
        }

        private static bool IsAllowedCacheFormat(CacheFormat format, bool hasOwnership,
            ChromiumCache.BlockCacheOwnership ownership, string path)
        {
            if (format == CacheFormat.None) return false;
            if (!ChromiumCache.IsBlockCacheFormat(format)) return true;
            if (!hasOwnership || ownership == null) return false;
            if (format == CacheFormat.BlockData) return ownership.BlockIdentities.ContainsKey(path);
            return format != CacheFormat.BlockExternal || ownership.ContainsExternal(path);
        }

        private static bool IsAssociatedCacheFormat(CacheFormat format, bool hasOwnership,
            ChromiumCache.BlockCacheOwnership ownership, string path)
        {
            if (format == CacheFormat.SimpleEntry) return true;
            if (!hasOwnership || ownership == null) return false;
            if (format == CacheFormat.BlockData || format == CacheFormat.BlockIndex) return true;
            return format == CacheFormat.BlockExternal && ownership.ContainsExternal(path);
        }

        private static void CaptureTempAncestorKeys(string tempSourcePath, string filePath, DirectoryProtection protectedPaths,
            Dictionary<string, string> ancestorKeys)
        {
            if (String.IsNullOrWhiteSpace(tempSourcePath) || String.IsNullOrWhiteSpace(filePath)) return;
            var tempRootNorm = DiskScanner.LocalScanPath(tempSourcePath).TrimEnd('\\');
            var dir = DiskScanner.LocalParent(filePath);
            while (!String.IsNullOrEmpty(dir))
            {
                dir = dir.TrimEnd('\\');
                if (String.Equals(dir, tempRootNorm, StringComparison.OrdinalIgnoreCase) ||
                    !dir.StartsWith(tempRootNorm + "\\", StringComparison.OrdinalIgnoreCase))
                    break;
                if (!ancestorKeys.ContainsKey(dir) && !protectedPaths.Contains(dir))
                {
                    string key;
                    if (FileIdentity.TryReadSafeEmptyDirectoryKey(dir, out key)) ancestorKeys[dir] = key;
                }
                dir = DiskScanner.LocalParent(dir);
            }
        }

        private static int CacheOrderRank(CleanupFile file)
        {
            if (file.IsDirectory || !file.Source.IsCache) return 0;
            var fmt = ChromiumCache.Format(file.Path);
            if (fmt == CacheFormat.BlockExternal) return 0;
            if (fmt == CacheFormat.BlockIndex) return 2;
            return 1;
        }

        private static bool IsCacheNonIndex(CleanupFile file)
        {
            return !file.IsDirectory && file.Source.IsCache && ChromiumCache.Format(file.Path) != CacheFormat.BlockIndex;
        }

        private static Dictionary<string, int> CountNonIndexByDirectory(IEnumerable<CleanupFile> items)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (!IsCacheNonIndex(item)) continue;
                int count;
                map.TryGetValue(item.Source.Path, out count);
                map[item.Source.Path] = count + 1;
            }
            return map;
        }

        private static bool VerifyBlockOwnership(CleanupPlan plan, string sourceDir,
            HashSet<string> failedOwnershipDirs, HashSet<string> deletedSelfBlocks)
        {
            if (failedOwnershipDirs.Contains(sourceDir)) return false;
            ChromiumCache.BlockCacheOwnership own;
            bool ok = plan.BlockOwnerships != null && plan.BlockOwnerships.TryGetValue(sourceDir, out own) &&
                own != null && own.VerifyUnchanged(deletedSelfBlocks);
            if (!ok) failedOwnershipDirs.Add(sourceDir);
            return ok;
        }

        private List<CleanupFile> ApprovedFiles(CleanupPlan plan, IEnumerable<CleanupFile> approved)
        {
            if (approved == null) throw new ArgumentNullException("approved");
            if (plan.Engine != this) throw new InvalidOperationException("清理预览与当前磁盘不匹配。");
            var marked = new HashSet<CleanupFile>(approved);
            var files = plan.Files.Where(marked.Contains).ToList();
            if (files.Count == 0 || files.Count != marked.Count) throw new InvalidOperationException("清理范围必须来自本次预览中明确勾选的文件。");
            return files;
        }

        public CleanupRehearsal DryRun(CleanupPlan plan, IEnumerable<CleanupFile> approved, CancellationToken token)
        {
            var files = ApprovedFiles(plan, approved);
            token.ThrowIfCancellationRequested();
            var protectedPaths = DirectoryProtection.ReadVerified(protection);
            var totalNonIndex = CountNonIndexByDirectory(plan.Files);
            var approvedNonIndex = CountNonIndexByDirectory(files);
            var dryFailedNonIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var failedOwnershipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var caches = CurrentCaches(files, token);
            var details = new List<string>();
            int eligible = 0;
            long bytes = 0;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                string reason;
                if (file.IsDirectory)
                {
                    if (protectedPaths.Contains(file.Path)) reason = "迁移或回滚目录受保护";
                    else if (!DiskScanner.IsWithin(drive, file.Path) || !file.Source.Contains(file.Path))
                        reason = "目录已超出本次清理范围";
                    else reason = FileIdentity.VerifySafeEmptyDirectory(file.Path, file.DirectoryKey, plan.TempCutoffFileTime);
                }
                else
                {
                    CacheFormat format;
                    reason = CheckScope(file, caches, protectedPaths, out format);
                    if (reason == null && ChromiumCache.IsBlockCacheFormat(format))
                    {
                        ChromiumCache.BlockCacheOwnership own = null;
                        bool hasOwn = plan.BlockOwnerships != null && plan.BlockOwnerships.TryGetValue(file.Source.Path, out own) && own != null;
                        if (!hasOwn ||
                            (format == CacheFormat.BlockExternal && !own.ContainsExternal(file.Path)) ||
                            !VerifyBlockOwnership(plan, file.Source.Path, failedOwnershipDirs, null))
                            reason = "缓存索引或块文件已变化，无法确认缓存归属";
                    }
                    if (reason == null && format == CacheFormat.BlockIndex)
                    {
                        int tot, app, fail;
                        totalNonIndex.TryGetValue(file.Source.Path, out tot);
                        approvedNonIndex.TryGetValue(file.Source.Path, out app);
                        dryFailedNonIndex.TryGetValue(file.Source.Path, out fail);
                        if ((plan.ExcludedCacheDirs != null && plan.ExcludedCacheDirs.Contains(file.Source.Path)) ||
                            app != tot || fail != 0)
                            reason = "该缓存目录仍有未勾选、排除或跳过的关联文件，已保留缓存索引";
                    }
                    FileIdentity current;
                    if (reason == null && (!FileIdentity.Read(file.Path, out current, format) || !current.Matches(file.Identity)))
                        reason = "文件已变化或无法完成只读核对";
                    if (reason != null && IsCacheNonIndex(file))
                    {
                        int prev;
                        dryFailedNonIndex.TryGetValue(file.Source.Path, out prev);
                        dryFailedNonIndex[file.Source.Path] = prev + 1;
                    }
                }
                if (reason == null)
                {
                    eligible++;
                    bytes += file.Bytes;
                }
                else if (details.Count < 100)
                    details.Add(reason + " · " + file.Location);
            }
            token.ThrowIfCancellationRequested();
            return new CleanupRehearsal(drive, files.Count, eligible, bytes, details);
        }

        public CleanupOutcome Execute(CleanupPlan plan, CancellationToken token, Action<int, int> progress, IEnumerable<CleanupFile> approved)
        {
            var items = ApprovedFiles(plan, approved);
            DirectoryProtection.ReadVerified(protection);
            plan.Consume();
            var result = new CleanupOutcome { FreeBefore = FreeSpace() };
            var approvedFiles = items.Where(item => !item.IsDirectory).ToList();
            var approvedDirs = items.Where(item => item.IsDirectory).OrderByDescending(item => item.Path.Length).ToList();
            var totalNonIndex = CountNonIndexByDirectory(plan.Files);
            var approvedNonIndex = CountNonIndexByDirectory(approvedFiles);
            var deletedNonIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var failedNonIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var failedOwnershipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deletedSelfBlocks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var emptiedTempAncestors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var deletedDirPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int fileProcessed = 0;
            int dirProcessed = 0;
            List<KeyValuePair<string, string>> pendingAncestors = null;
            int ancestorProcessed = 0;

            try
            {
                var protectedPaths = DirectoryProtection.ReadVerified(protection);
                var caches = CurrentCaches(approvedFiles, token);
                for (int i = 0; i < approvedFiles.Count; i++)
                {
                    if (token.IsCancellationRequested)
                    {
                        result.Cancelled = true;
                        break;
                    }
                    var file = approvedFiles[i];
                    string message = null;
                    CacheFormat format = CacheFormat.None;
                    try
                    {
                        message = CheckScope(file, caches, protectedPaths, out format);
                        if (message == null && ChromiumCache.IsBlockCacheFormat(format))
                        {
                            ChromiumCache.BlockCacheOwnership own = null;
                            bool hasOwn = plan.BlockOwnerships != null && plan.BlockOwnerships.TryGetValue(file.Source.Path, out own) && own != null;
                            if (!hasOwn ||
                                (format == CacheFormat.BlockExternal && !own.ContainsExternal(file.Path)) ||
                                !VerifyBlockOwnership(plan, file.Source.Path, failedOwnershipDirs, deletedSelfBlocks))
                                message = "缓存索引或块文件已变化，无法确认缓存归属";
                        }
                        if (message == null && format == CacheFormat.BlockIndex)
                        {
                            int tot, app, del, fail;
                            totalNonIndex.TryGetValue(file.Source.Path, out tot);
                            approvedNonIndex.TryGetValue(file.Source.Path, out app);
                            deletedNonIndex.TryGetValue(file.Source.Path, out del);
                            failedNonIndex.TryGetValue(file.Source.Path, out fail);
                            if ((plan.ExcludedCacheDirs != null && plan.ExcludedCacheDirs.Contains(file.Source.Path)) ||
                                app != tot || fail != 0 || del != tot)
                                message = "该缓存目录仍有未勾选、排除或跳过的关联文件，已保留缓存索引";
                        }
                        if (message == null)
                        {
                            Func<string> check = () => DirectoryProtection.BeforeDelete(protection, file.Path, token);
                            message = file.IsRecycleItem ? RecycleItems.Delete(file, check, token) : FileIdentity.Delete(file, format, check);
                        }
                    }
                    catch (ProtectionFailureException) { throw; }
                    catch (COMException error) { message = "Windows 回收站操作失败（0x" + error.ErrorCode.ToString("X8") + "）"; }
                    catch (IOException error) { message = error.Message; }
                    catch (UnauthorizedAccessException) { message = "访问被拒绝"; }

                    fileProcessed++;
                    if (message == null)
                    {
                        result.Deleted++;
                        result.DeletedBytes += file.Bytes;
                        if (format == CacheFormat.BlockData) deletedSelfBlocks.Add(file.Path);
                        if (IsCacheNonIndex(file))
                        {
                            int prevDel;
                            deletedNonIndex.TryGetValue(file.Source.Path, out prevDel);
                            deletedNonIndex[file.Source.Path] = prevDel + 1;
                        }
                        if (String.Equals(file.Source.Id, "temp", StringComparison.Ordinal) && !String.IsNullOrWhiteSpace(plan.TempSourcePath))
                        {
                            var tempRootNorm = DiskScanner.LocalScanPath(plan.TempSourcePath).TrimEnd('\\');
                            var dir = DiskScanner.LocalParent(file.Path);
                            while (!String.IsNullOrEmpty(dir))
                            {
                                dir = dir.TrimEnd('\\');
                                if (String.Equals(dir, tempRootNorm, StringComparison.OrdinalIgnoreCase) ||
                                    !dir.StartsWith(tempRootNorm + "\\", StringComparison.OrdinalIgnoreCase))
                                    break;
                                string ancestorKey;
                                if (plan.TempAncestorKeys.TryGetValue(dir, out ancestorKey) && !String.IsNullOrEmpty(ancestorKey))
                                    emptiedTempAncestors[dir] = ancestorKey;
                                dir = DiskScanner.LocalParent(dir);
                            }
                        }
                    }
                    else
                    {
                        result.Skipped++;
                        if (IsCacheNonIndex(file))
                        {
                            int prevFail;
                            failedNonIndex.TryGetValue(file.Source.Path, out prevFail);
                            failedNonIndex[file.Source.Path] = prevFail + 1;
                        }
                        if (result.Details.Count < 250)
                            result.Details.Add(message + " · " + (!file.IsRecycleItem ? file.Path : file.Group + " / " + file.Name));
                    }
                    if (progress != null && (i == 0 || (i + 1) % 64 == 0 || i + 1 == approvedFiles.Count)) progress(i + 1, approvedFiles.Count);
                }

                if (!result.Cancelled && approvedDirs.Count > 0)
                {
                    for (int j = 0; j < approvedDirs.Count; j++)
                    {
                        if (token.IsCancellationRequested)
                        {
                            result.Cancelled = true;
                            break;
                        }
                        var dirItem = approvedDirs[j];
                        var latestProtection = DirectoryProtection.ReadVerified(protection);
                        string reason = null;
                        bool deletedDir = false;
                        if (latestProtection.Contains(dirItem.Path))
                            reason = "迁移或回滚目录受保护";
                        else if (!DiskScanner.IsWithin(drive, dirItem.Path) ||
                            !dirItem.Source.Contains(dirItem.Path))
                            reason = "目录已超出本次清理范围";
                        else
                        {
                            deletedDir = FileIdentity.DeleteEmptyDirectoryByHandle(dirItem.Path, dirItem.DirectoryKey,
                                plan.TempCutoffFileTime, () => DirectoryProtection.BeforeDelete(protection, dirItem.Path, token), out reason);
                        }
                        dirProcessed++;
                        if (deletedDir)
                        {
                            result.DeletedDirectories++;
                            deletedDirPaths.Add(dirItem.Path);
                        }
                        else
                        {
                            result.Skipped++;
                            if (result.Details.Count < 250 && !String.IsNullOrEmpty(reason))
                                result.Details.Add(reason + " · " + dirItem.Path);
                        }
                    }
                }

                if (!result.Cancelled && emptiedTempAncestors.Count > 0 && !String.IsNullOrWhiteSpace(plan.TempSourcePath))
                {
                    pendingAncestors = emptiedTempAncestors
                        .Where(kv => !deletedDirPaths.Contains(kv.Key))
                        .OrderByDescending(kv => kv.Key.Length)
                        .ToList();
                    for (int k = 0; k < pendingAncestors.Count; k++)
                    {
                        if (token.IsCancellationRequested)
                        {
                            result.Cancelled = true;
                            break;
                        }
                        var kv = pendingAncestors[k];
                        var latestProtection = DirectoryProtection.ReadVerified(protection);
                        if (latestProtection.Contains(kv.Key))
                        {
                            ancestorProcessed++;
                            continue;
                        }
                        string reason;
                        if (FileIdentity.DeleteEmptyDirectoryByHandle(kv.Key, kv.Value, null,
                            () => DirectoryProtection.BeforeDelete(protection, kv.Key, token), out reason))
                        {
                            result.DeletedDirectories++;
                            deletedDirPaths.Add(kv.Key);
                        }
                        ancestorProcessed++;
                    }
                }

                if (result.Cancelled)
                {
                    result.NotProcessed = approvedFiles.Count - fileProcessed;
                    result.NotProcessedDirectories = CountRemainingDirectories(approvedDirs, dirProcessed, emptiedTempAncestors,
                        pendingAncestors, ancestorProcessed, deletedDirPaths);
                }
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
                result.NotProcessed = approvedFiles.Count - fileProcessed;
                result.NotProcessedDirectories = CountRemainingDirectories(approvedDirs, dirProcessed, emptiedTempAncestors,
                    pendingAncestors, ancestorProcessed, deletedDirPaths);
            }
            catch (ProtectionFailureException error)
            {
                result.Failure = error.Message;
                result.NotProcessed = approvedFiles.Count - fileProcessed;
                result.NotProcessedDirectories = CountRemainingDirectories(approvedDirs, dirProcessed, emptiedTempAncestors,
                    pendingAncestors, ancestorProcessed, deletedDirPaths);
                result.Details.Insert(0, "已停止：" + result.Failure);
            }
            finally
            {
                result.FreeAfter = FreeSpace();
                long? netDelta = (result.FreeBefore.HasValue && result.FreeAfter.HasValue)
                    ? (long?)(result.FreeAfter.Value - result.FreeBefore.Value)
                    : null;
                if (auditLog != null)
                {
                    try
                    {
                        result.AuditWarning = auditLog.TryAppend(new CleanupAuditEntry
                        {
                            Module = "常规安全清理",
                            Target = drive,
                            DeletedDirectoryCount = result.DeletedDirectories,
                            DeletedCount = result.Deleted,
                            SkippedCount = result.Skipped,
                            NotProcessedCount = result.NotProcessed,
                            NotProcessedDirectoryCount = result.NotProcessedDirectories,
                            DeletedBytes = result.DeletedBytes,
                            FreedBytes = result.DeletedBytes,
                            FreeSpaceDeltaBytes = netDelta,
                            Cancelled = result.Cancelled,
                            Details = result.Details
                        });
                    }
                    catch (Exception auditError)
                    {
                        result.AuditWarning = "审计日志写入失败：" + auditError.Message;
                    }
                }
            }
            return result;
        }

        private static int CountRemainingDirectories(List<CleanupFile> approvedDirs, int dirProcessed,
            Dictionary<string, string> emptiedTempAncestors, List<KeyValuePair<string, string>> pendingAncestors,
            int ancestorProcessed, HashSet<string> deletedDirPaths)
        {
            int remainingExplicit = Math.Max(0, approvedDirs.Count - dirProcessed);
            int remainingAncestors;
            if (pendingAncestors != null)
                remainingAncestors = Math.Max(0, pendingAncestors.Count - ancestorProcessed);
            else
                remainingAncestors = emptiedTempAncestors.Count(kv => !deletedDirPaths.Contains(kv.Key));
            return remainingExplicit + remainingAncestors;
        }

        private string CheckScope(CleanupFile file, List<CleanupSource> caches, DirectoryProtection protectedPaths, out CacheFormat format)
        {
            format = CacheFormat.None;
            if (protectedPaths.Contains(file.Path)) return "迁移或回滚目录受保护";
            if (!DiskScanner.IsWithin(drive, file.Path) || !file.Source.Contains(file.Path))
                return "文件已超出本次清理范围";
            if (file.IsRecycleItem)
                return file.Source == recycle && RecycleItems.ValidIdentifier(file.RecycleId)
                    ? null : "回收站标识无效或不在本次清理范围";
            if (file.Source.Kind == CleanupSourceKind.GpuShaderCache)
            {
                return GpuSources().Any(gpu => String.Equals(gpu.Path, file.Source.Path, StringComparison.OrdinalIgnoreCase))
                    ? null : "着色器缓存目录已不在允许清理的范围内";
            }
            if (file.Source.Kind == CleanupSourceKind.DevToolCache)
            {
                return DevToolSources().Any(dev => String.Equals(dev.Path, file.Source.Path, StringComparison.OrdinalIgnoreCase))
                    ? null : "开发工具缓存目录已不在允许清理的范围内";
            }
            if (file.Source.Kind == CleanupSourceKind.UpdaterCache)
            {
                return UpdaterCache.IsAllowedDirectory(drive, localCaches, file.Source.Path)
                    ? null : "更新安装包目录已不在允许清理的范围内";
            }
            if (!file.Source.IsCache)
                return sources.Contains(file.Source) ? null : "文件来源不在本次清理范围";
            if (!caches.Any(cache => cache.Kind == file.Source.Kind && cache.Browser == file.Source.Browser &&
                String.Equals(cache.Path, file.Source.Path, StringComparison.OrdinalIgnoreCase)))
                return "缓存目录已不在允许清理的范围内";
            format = ChromiumCache.Format(file.Path);
            if (format == CacheFormat.None) return "文件名不符合已知缓存格式";
            try
            {
                var processes = (file.Source.Browser ?? "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var processName in processes)
                {
                    if (browserRunning(processName))
                    {
                        return file.Source.Kind == CleanupSourceKind.BrowserCache
                            ? "浏览器正在运行，请关闭后再清理对应缓存"
                            : (file.Source.ProcessLabel ?? processName) + " 正在运行，请关闭后再清理对应缓存";
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return file.Source.Kind == CleanupSourceKind.BrowserCache ? "无法确认浏览器是否已关闭" : "无法确认应用是否已关闭";
            }
            catch (InvalidOperationException)
            {
                return file.Source.Kind == CleanupSourceKind.BrowserCache ? "无法确认浏览器是否已关闭" : "无法确认应用是否已关闭";
            }
            return null;
        }

        private List<CleanupSource> CurrentCaches(List<CleanupFile> files, CancellationToken token)
        {
            var result = new List<CleanupSource>();
            if (token.IsCancellationRequested) return result;
            if (files.Any(file => file.Source.Kind == CleanupSourceKind.BrowserCache))
                result.AddRange(CacheSources(token));
            if (files.Any(file => file.Source.Kind == CleanupSourceKind.ElectronCache))
                result.AddRange(ElectronCacheSources(token));
            return result;
        }

        private IEnumerable<CleanupSource> CacheSources(CancellationToken token)
        {
            return ChromiumCache.Sources(scanner, drive, localCaches, token);
        }

        private IEnumerable<CleanupSource> ElectronCacheSources(CancellationToken token)
        {
            return ChromiumCache.ElectronSources(drive, roamingCaches, token, scanner: scanner);
        }

        private IEnumerable<CleanupSource> GpuSources()
        {
            return GpuShaderCache.Sources(drive, localCaches);
        }

        private IEnumerable<CleanupSource> DevToolSources()
        {
            return DevToolCache.Sources(drive, localCaches);
        }

        private IEnumerable<CleanupSource> UpdaterSources(CancellationToken token)
        {
            return UpdaterCache.Sources(scanner, drive, localCaches, token);
        }

        private long? FreeSpace()
        {
            try { return new DriveInfo(drive).TotalFreeSpace; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }

    internal struct FileIdentity
    {
        private const uint ReadAttributes = 0x80;
        private const uint ReadData = 0x1;
        private const uint DeleteAccess = 0x10000;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint OpenNoRecall = 0x00100000;
        private const uint BackupSemantics = 0x02000000;
        private const uint ShareAll = 7;
        private const uint OpenExisting = 3;
        private const uint ExcludedDirAttributes = (uint)(FileAttributes.ReparsePoint | FileAttributes.Offline
            | FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.Device) | 0x40000U | 0x400000U;

        public long Bytes;
        public long Write;
        private long change;
        private long creation;
        private ulong volume, id, highId;

        private uint attributes;

        public string PhysicalKey
        {
            get { return volume.ToString("x") + ":" + highId.ToString("x") + ":" + id.ToString("x"); }
        }

        public static bool Read(string path, out FileIdentity identity, CacheFormat format = CacheFormat.None)
        {
            bool needsHeader = format != CacheFormat.None && format != CacheFormat.BlockExternal;
            uint access = ReadAttributes | (needsHeader ? ReadData : 0);
            using (var handle = CreateFile(NativePath(path), access, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
                return Inspect(handle, path, out identity) && SingleStream(handle) && IsCacheFile(handle, format, path, identity.Bytes);
        }

        public static bool TryReadPhysical(string path, out string physicalKey, out uint links, out FileIdentity identity)
        {
            physicalKey = null;
            links = 0;
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (!InspectWithLinks(handle, path, false, out identity, out links) || !SingleStream(handle)) return false;
                physicalKey = identity.PhysicalKey;
                return true;
            }
        }

        public static bool TryReadArtifact(string path, out FileIdentity identity, out uint links, out string reason)
        {
            identity = default(FileIdentity);
            links = 0;
            reason = null;
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    reason = Reason(Marshal.GetLastWin32Error());
                    return false;
                }
                if (!InspectWithLinks(handle, path, false, out identity, out links, true))
                {
                    reason = "存在重解析点、云占位符或路径异常，已安全跳过";
                    return false;
                }
                if (links != 1)
                {
                    reason = "存在多处硬链接，安全保留";
                    return false;
                }
                if (!SingleStream(handle))
                {
                    reason = "存在附加数据流或无法确认文件流";
                    return false;
                }
                return true;
            }
        }

        public static string VerifyArtifactUnchanged(string path, FileIdentity expected)
        {
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (handle.IsInvalid) return Reason(Marshal.GetLastWin32Error());
                FileIdentity current;
                uint links;
                if (!InspectWithLinks(handle, path, true, out current, out links, true) || !current.Matches(expected))
                    return "文件身份或内容在预览后已发生变化";
                if (!SingleStream(handle)) return "存在附加数据流或无法确认文件流";
                return null;
            }
        }

        public static string DeleteArtifactVerified(string path, FileIdentity expected, out long deletedBytes, Func<string> check)
        {
            deletedBytes = 0;
            using (var handle = CreateFile(NativePath(path), ReadAttributes | DeleteAccess, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (handle.IsInvalid) return Reason(Marshal.GetLastWin32Error());
                FileIdentity current;
                uint links;
                if (!InspectWithLinks(handle, path, true, out current, out links, true) || !current.Matches(expected))
                    return "文件自预览后已变化或存在多处硬链接，已安全跳过";
                var block = check();
                if (block != null) return block;
                if (!SingleStream(handle)) return "存在附加数据流或无法确认文件流";
                deletedBytes = current.Bytes;
                if ((current.attributes & (uint)FileAttributes.ReadOnly) != 0)
                {
                    uint disposition = 0x11;
                    if (!SetDispositionEx(handle, 21, ref disposition, 4))
                        return Reason(Marshal.GetLastWin32Error());
                    return null;
                }
                byte delete = 1;
                if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
                    return Reason(Marshal.GetLastWin32Error());
                return null;
            }
        }

        public static FileStream OpenVerifiedReadStream(string path, FileIdentity expected)
        {
            var handle = CreateFile(NativePath(path), ReadAttributes | ReadData, ShareAll, IntPtr.Zero,
                OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero);
            bool transferred = false;
            try
            {
                FileIdentity current;
                uint links;
                if (!InspectWithLinks(handle, path, false, out current, out links) ||
                    !current.Matches(expected) || !SingleStream(handle)) return null;
                var stream = new FileStream(handle, FileAccess.Read, 65536, false);
                transferred = true;
                return stream;
            }
            finally
            {
                if (!transferred) handle.Dispose();
            }
        }

        // Only readers may share this handle. Keep it open through the entire group's deletions.
        public static SafeFileHandle PinVerifiedKeeper(string path, FileIdentity expected, byte[] digest, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (digest == null || digest.Length != 32) return null;
            var handle = CreateFile(NativePath(path), ReadAttributes | ReadData, (uint)FileShare.Read,
                IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero);
            bool pinned = false;
            try
            {
                FileIdentity current;
                uint links;
                if (!InspectWithLinks(handle, path, false, out current, out links) || !current.Matches(expected) ||
                    !VerifyHandleSha256(handle, digest, token)) return null;
                pinned = true;
                return handle;
            }
            finally
            {
                if (!pinned) handle.Dispose();
            }
        }

        public static string VerifyUnchanged(string path, FileIdentity expected, byte[] expectedSha256, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (expectedSha256 == null || expectedSha256.Length != 32) return "缺少有效的重复文件摘要";
            uint access = ReadAttributes | ReadData;
            using (var handle = CreateFile(NativePath(path), access, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (handle.IsInvalid) return Reason(Marshal.GetLastWin32Error());
                FileIdentity current;
                if (!Inspect(handle, path, out current) || !current.Matches(expected))
                    return "路径或文件自扫描后已变化";
                if (!VerifyHandleSha256(handle, expectedSha256, token))
                    return "文件内容自扫描后已变化";
            }
            return null;
        }

        public static string DeleteVerified(string path, FileIdentity expected, byte[] expectedSha256, CancellationToken token, Func<string> check)
        {
            token.ThrowIfCancellationRequested();
            if (expectedSha256 == null || expectedSha256.Length != 32) return "缺少有效的重复文件摘要";
            uint access = ReadAttributes | DeleteAccess | ReadData;
            using (var handle = CreateFile(NativePath(path), access, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (handle.IsInvalid) return Reason(Marshal.GetLastWin32Error());
                FileIdentity current;
                if (!Inspect(handle, path, out current) || !current.Matches(expected))
                    return "路径或文件自预览后已变化";
                if (!VerifyHandleSha256(handle, expectedSha256, token))
                    return "文件内容已变化或读取失败";
                token.ThrowIfCancellationRequested();
                var stop = check();
                token.ThrowIfCancellationRequested();
                if (stop != null) return stop;
                byte delete = 1;
                if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
                    return Reason(Marshal.GetLastWin32Error());
            }
            return null;
        }

        public static string Delete(CleanupFile file, CacheFormat format, Func<string> check)
        {
            bool needsHeader = format != CacheFormat.None && format != CacheFormat.BlockExternal;
            uint access = ReadAttributes | DeleteAccess | (needsHeader ? ReadData : 0);
            using (var handle = CreateFile(NativePath(file.Path), access, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                FileIdentity current;
                if (handle.IsInvalid) return Reason(Marshal.GetLastWin32Error());
                if (!Inspect(handle, file.Path, out current) || !current.Matches(file.Identity))
                    return "路径或文件自预览后已变化";
                if (!SingleStream(handle)) return "存在附加数据流或无法确认文件流";
                if (!IsCacheFile(handle, format, file.Path, current.Bytes))
                    return "文件头已变化或无法确认是缓存";
                var stop = check();
                if (stop != null) return stop;
                byte delete = 1;
                if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
                    return Reason(Marshal.GetLastWin32Error());
            }
            return null;
        }

        internal static bool TryReadBytesVerified(string path, CacheFormat format, int maxBytes, out byte[] data, out FileIdentity identity)
        {
            data = null;
            identity = default(FileIdentity);
            using (var handle = CreateFile(NativePath(path), ReadAttributes | ReadData, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (!Inspect(handle, path, out identity) || !SingleStream(handle)) return false;
                if (identity.Bytes <= 0 || identity.Bytes > maxBytes) return false;
                var buffer = new byte[(int)identity.Bytes];
                int offset = 0;
                while (offset < buffer.Length)
                {
                    uint toRead = (uint)Math.Min(65536, buffer.Length - offset);
                    uint read;
                    if (!ReadFile(handle, buffer, offset, toRead, out read, IntPtr.Zero)) return false;
                    if (read == 0) break;
                    offset += (int)read;
                }
                if (offset != buffer.Length) return false;
                if (format != CacheFormat.None && format != CacheFormat.BlockExternal)
                {
                    int minBytes = ChromiumCache.HeaderLength(format);
                    if (buffer.Length < minBytes || !ChromiumCache.Verify(format, path, identity.Bytes, buffer)) return false;
                }
                FileIdentity after;
                if (!Inspect(handle, path, out after) || !after.Matches(identity)) return false;
                data = buffer;
                return true;
            }
        }

        internal static bool TryReadHeaderVerified(string path, CacheFormat format, int headerBytes, out byte[] header, out FileIdentity identity)
        {
            header = null;
            identity = default(FileIdentity);
            using (var handle = CreateFile(NativePath(path), ReadAttributes | ReadData, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (!Inspect(handle, path, out identity) || !SingleStream(handle)) return false;
                if (identity.Bytes < headerBytes || headerBytes <= 0) return false;
                var buffer = new byte[headerBytes];
                int offset = 0;
                while (offset < buffer.Length)
                {
                    uint read;
                    if (!ReadFile(handle, buffer, offset, (uint)(buffer.Length - offset), out read, IntPtr.Zero)) return false;
                    if (read == 0) break;
                    offset += (int)read;
                }
                if (offset != buffer.Length) return false;
                if (format != CacheFormat.None && format != CacheFormat.BlockExternal)
                {
                    int minBytes = ChromiumCache.HeaderLength(format);
                    if (buffer.Length < minBytes || !ChromiumCache.Verify(format, path, identity.Bytes, buffer)) return false;
                }
                FileIdentity after;
                if (!Inspect(handle, path, out after) || !after.Matches(identity)) return false;
                header = buffer;
                return true;
            }
        }

        internal static bool IsPlainDirectory(string path)
        {
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting,
                OpenReparsePoint | BackupSemantics | OpenNoRecall, IntPtr.Zero))
            {
                CopyObject stamp;
                return CopyObject.ReadHandle(handle, true, out stamp) && ExactFinalPath(handle, path) && DirectoryStreamsSafe(handle);
            }
        }

        internal static bool TryReadSafeEmptyDirectoryKey(string path, out string key)
        {
            long ignoredWrite;
            return TryReadSafeEmptyDirectory(path, out key, out ignoredWrite);
        }

        internal static bool TryReadSafeEmptyDirectory(string path, out string key, out long lastWriteFileTime)
        {
            key = null;
            lastWriteFileTime = 0;
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics | OpenNoRecall, IntPtr.Zero))
            {
                ByHandle data;
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out data)) return false;
                if ((data.Attributes & (uint)FileAttributes.Directory) == 0 || (data.Attributes & ExcludedDirAttributes) != 0) return false;
                if (!ExactFinalPath(handle, path) || !DirectoryStreamsSafe(handle)) return false;
                BasicInfo basic;
                if (!GetFileInformationByHandleEx(handle, 0, out basic, Marshal.SizeOf(typeof(BasicInfo)))) return false;
                CopyObject current;
                if (!CopyObject.ReadHandle(handle, true, out current)) return false;
                key = current.Key;
                lastWriteFileTime = basic.Write;
                return !String.IsNullOrEmpty(key);
            }
        }

        internal static string VerifySafeEmptyDirectory(string path, string expectedKey, long maxLastWriteFileTime)
        {
            if (String.IsNullOrEmpty(expectedKey)) return "缺少目录身份标识，已跳过";
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics | OpenNoRecall, IntPtr.Zero))
            {
                ByHandle data;
                if (handle.IsInvalid) return Reason(Marshal.GetLastWin32Error());
                if (!GetFileInformationByHandle(handle, out data) ||
                    (data.Attributes & (uint)FileAttributes.Directory) == 0 ||
                    (data.Attributes & ExcludedDirAttributes) != 0)
                    return "目录属性异常或存在链接，已安全保留";
                if (!ExactFinalPath(handle, path)) return "目录路径与预期不一致，已安全保留";
                if (!DirectoryStreamsSafe(handle)) return "目录存在附加数据流或无法核实，已安全保留";
                BasicInfo basic;
                if (!GetFileInformationByHandleEx(handle, 0, out basic, Marshal.SizeOf(typeof(BasicInfo))) || basic.Write > maxLastWriteFileTime)
                    return "目录在预览后被修改，已安全保留";
                CopyObject current;
                if (!CopyObject.ReadHandle(handle, true, out current) || current.Key != expectedKey)
                    return "目录身份已变化，已安全保留";
                if (!DiskScanner.IsEmptyLocalDirectory(path)) return "目录内已存在内容或无法确认目录为空，已安全保留";
            }
            return null;
        }

        internal static bool DeleteEmptyDirectoryByHandle(string path, string expectedKey, long? maxLastWriteFileTime, Func<string> check, out string reason)
        {
            reason = null;
            if (String.IsNullOrEmpty(expectedKey))
            {
                reason = "缺少目录身份标识，已安全跳过";
                return false;
            }
            using (var handle = CreateFile(NativePath(path), ReadAttributes | DeleteAccess, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics | OpenNoRecall, IntPtr.Zero))
            {
                ByHandle data;
                if (handle.IsInvalid)
                {
                    reason = Reason(Marshal.GetLastWin32Error());
                    return false;
                }
                if (!GetFileInformationByHandle(handle, out data) ||
                    (data.Attributes & (uint)FileAttributes.Directory) == 0 ||
                    (data.Attributes & ExcludedDirAttributes) != 0)
                {
                    reason = "目录属性异常或存在链接，已安全跳过";
                    return false;
                }
                if (!ExactFinalPath(handle, path))
                {
                    reason = "目录路径与预期不一致，已安全跳过";
                    return false;
                }
                if (!DirectoryStreamsSafe(handle))
                {
                    reason = "目录存在附加数据流或无法核实，已安全跳过";
                    return false;
                }
                BasicInfo basic;
                if (!GetFileInformationByHandleEx(handle, 0, out basic, Marshal.SizeOf(typeof(BasicInfo))) ||
                    (maxLastWriteFileTime.HasValue && basic.Write > maxLastWriteFileTime.Value))
                {
                    reason = "目录在预览后被修改，已安全跳过";
                    return false;
                }
                CopyObject current;
                if (!CopyObject.ReadHandle(handle, true, out current) || current.Key != expectedKey)
                {
                    reason = "目录身份已变化，已安全跳过";
                    return false;
                }
                var stop = check != null ? check() : null;
                if (stop != null)
                {
                    reason = stop;
                    return false;
                }
                byte delete = 1;
                if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
                {
                    reason = Reason(Marshal.GetLastWin32Error());
                    return false;
                }
                return true;
            }
        }

        private static bool ExactFinalPath(SafeFileHandle handle, string path)
        {
            var name = new StringBuilder(512);
            uint length = GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            if (length >= name.Capacity && length <= 32768)
            {
                name.EnsureCapacity((int)length + 1);
                length = GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            }
            return length > 0 && length < name.Capacity &&
                name.ToString().Equals(NativePath(path), StringComparison.OrdinalIgnoreCase);
        }

        public bool Matches(FileIdentity other)
        {
            return id == other.id && highId == other.highId && volume == other.volume && Bytes == other.Bytes && Write == other.Write
                && creation == other.creation && change == other.change;
        }

        private static bool IsCacheFile(SafeFileHandle handle, CacheFormat format, string path, long size)
        {
            if (format == CacheFormat.None || format == CacheFormat.BlockExternal) return true;
            var header = new byte[ChromiumCache.HeaderLength(format)];
            uint read;
            return ReadFile(handle, header, (uint)header.Length, out read, IntPtr.Zero) && read == header.Length
                && ChromiumCache.Verify(format, path, size, header);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatusBlock
        {
            public IntPtr Status;
            public UIntPtr Information;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationFile(SafeFileHandle handle, out IoStatusBlock status,
            [Out] byte[] buffer, int length, int informationClass);

        internal static bool DirectoryStreamsSafe(SafeFileHandle handle)
        {
            IoStatusBlock status;
            var buffer = new byte[512];
            return NtQueryInformationFile(handle, out status, buffer, buffer.Length, 22) == 0 &&
                status.Information == UIntPtr.Zero;
        }

        private static bool ReadFile(SafeFileHandle file, byte[] buffer, int offset, uint count, out uint read, IntPtr overlapped)
        {
            if (offset == 0) return ReadFile(file, buffer, count, out read, overlapped);
            var chunk = new byte[count];
            bool ok = ReadFile(file, chunk, count, out read, overlapped);
            if (ok && read > 0) Buffer.BlockCopy(chunk, 0, buffer, offset, (int)read);
            return ok;
        }

        // FILE_STREAM_INFO: require exactly the unnamed data stream. Fail closed on unsupported volumes.
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool StreamInfo(SafeFileHandle handle, int kind, [Out] byte[] buffer, int size);

        internal static bool SingleStream(SafeFileHandle handle)
        {
            long ignored;
            return SingleStream(handle, out ignored);
        }

        private static bool SingleStream(SafeFileHandle handle, out long allocated)
        {
            allocated = 0;
            var data = new byte[512];
            if (!StreamInfo(handle, 7, data, data.Length) || BitConverter.ToInt32(data, 0) != 0 ||
                BitConverter.ToInt32(data, 4) != 14 || Encoding.Unicode.GetString(data, 24, 14) != "::$DATA") return false;
            // FILE_STREAM_INFO.StreamAllocationSize, not EndOfFile. No second path-based query.
            allocated = BitConverter.ToInt64(data, 16);
            return allocated >= 0;
        }

        internal static SafeFileHandle OpenLocalLock(string path)
        {
            try
            {
                if (!CleanupAttributes.Ordinary(CopyObject.GetRawAttributes(path)))
                    throw new IOException("日志锁不是普通可写本地文件。");
            }
            catch (FileNotFoundException) { }
            var handle = CreateFile(NativePath(path), 0xC0000000U, 0, IntPtr.Zero, 4, OpenReparsePoint | OpenNoRecall, IntPtr.Zero);
            try
            {
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 5) throw new UnauthorizedAccessException("没有写入日志锁的权限。");
                    throw new IOException("无法取得日志锁。", new System.ComponentModel.Win32Exception(error));
                }
                FileIdentity identity;
                if (!Inspect(handle, path, out identity) || !SingleStream(handle))
                    throw new IOException("无法核实日志锁的路径、链接或数据流。");
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal static FileStream OpenLocalDataRead(string path, FileShare sharing = FileShare.Read)
        {
            var handle = CreateFile(NativePath(path), ReadAttributes | ReadData, (uint)sharing, IntPtr.Zero, OpenExisting,
                OpenReparsePoint | OpenNoRecall, IntPtr.Zero);
            try
            {
                FileIdentity identity;
                uint links;
                if (!InspectWithLinks(handle, path, true, out identity, out links, true) || !SingleStream(handle))
                    throw new IOException("无法核实本地数据文件的路径、链接或数据流。");
                return new FileStream(handle, FileAccess.Read, 65536, false);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal static bool ReadLocalAllocation(string path, out FileIdentity identity, out long allocated)
        {
            allocated = 0;
            uint links;
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting,
                OpenReparsePoint | OpenNoRecall, IntPtr.Zero))
            {
                if (!InspectWithLinks(handle, path, true, out identity, out links, true) ||
                    identity.Bytes < 0 || !SingleStream(handle, out allocated)) return false;
                if ((identity.attributes & (uint)(FileAttributes.SparseFile | FileAttributes.Compressed)) != 0)
                {
                    // FILE_COMPRESSION_INFO reports the physical bytes of sparse/compressed streams.
                    var compression = new byte[16];
                    if (!StreamInfo(handle, 8, compression, compression.Length)) return false;
                    allocated = BitConverter.ToInt64(compression, 0);
                }
                return allocated >= 0;
            }
        }

        private static bool VerifyHandleSha256(SafeFileHandle handle, byte[] expectedSha256, CancellationToken token)
        {
            if (expectedSha256 == null || expectedSha256.Length != 32 || !SingleStream(handle)) return false;
            var buffer = new byte[65536];
            using (var sha = SHA256.Create())
            {
                uint read;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ReadFile(handle, buffer, (uint)buffer.Length, out read, IntPtr.Zero)) return false;
                    if (read == 0) break;
                    sha.TransformBlock(buffer, 0, (int)read, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                var actual = sha.Hash;
                if (actual == null || actual.Length != expectedSha256.Length) return false;
                for (int i = 0; i < actual.Length; i++)
                    if (actual[i] != expectedSha256[i]) return false;
                return true;
            }
        }

        private static bool Inspect(SafeFileHandle handle, string path, out FileIdentity info)
        {
            uint links;
            return InspectWithLinks(handle, path, true, out info, out links);
        }

        private static bool InspectWithLinks(SafeFileHandle handle, string path, bool requireSingleLink, out FileIdentity info, out uint links, bool allowReadOnly = false)
        {
            info = default(FileIdentity);
            links = 0;
            if (handle.IsInvalid) return false;
            ByHandle data;
            BasicInfo basic;
            if (!GetFileInformationByHandle(handle, out data)) return false;
            if (!(allowReadOnly ? CleanupAttributes.ArtifactFile(data.Attributes) : CleanupAttributes.Ordinary(data.Attributes)))
                return false;
            links = data.Links;
            if (requireSingleLink && data.Links != 1) return false;
            if (!GetFileInformationByHandleEx(handle, 0, out basic, Marshal.SizeOf(typeof(BasicInfo)))) return false;
            var name = new StringBuilder(512);
            uint length = GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            if (length >= name.Capacity && length <= 32768)
            {
                name.EnsureCapacity((int)length + 1);
                length = GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            }
            if (length == 0 || length >= name.Capacity || !name.ToString().Equals(NativePath(path), StringComparison.OrdinalIgnoreCase)) return false;
            NativeId identifier;
            if (!GetFileId(handle, 18, out identifier, Marshal.SizeOf(typeof(NativeId))))
                identifier = new NativeId { Volume = data.Volume, Low = ((ulong)data.IndexHigh << 32) | data.IndexLow };
            info = new FileIdentity
            {
                Bytes = ((long)data.SizeHigh << 32) | data.SizeLow,
                Write = basic.Write, creation = basic.Creation, change = basic.Change,
                volume = identifier.Volume, id = identifier.Low, highId = identifier.High,
                attributes = data.Attributes
            };
            return (info.id | info.highId) != 0;
        }

        private static string Reason(int error)
        {
            if (error == 2 || error == 3) return "文件已不存在";
            if (error == 32 || error == 33) return "文件正被占用";
            if (error == 5 || error == 1314) return "权限不足或文件受保护";
            return "Windows 跳过此文件（" + error + "）";
        }

        private static string NativePath(string path) { return @"\\?\" + path; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandle
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            public long Creation, Access, Write, Change;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeId { public ulong Volume, Low, High; }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandle data);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out BasicInfo data, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        private static extern bool GetFileId(SafeFileHandle file, int infoClass, out NativeId data, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] data, uint count, out uint read, IntPtr overlapped);
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int capacity, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte info, uint size);
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        private static extern bool SetDispositionEx(SafeFileHandle file, int infoClass, ref uint info, uint size);
    }
}
