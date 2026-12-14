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
        // A cleanup candidate is a plain, writable, locally present file.
        public static bool Ordinary(uint attrs)
        {
            const FileAttributes excluded = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
                | FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.Device;
            return (attrs & (uint)excluded) == 0;
        }

        public static bool ArtifactFile(uint attrs)
        {
            const uint excluded = (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline
                | FileAttributes.System | FileAttributes.Device) | 0x40000U | 0x400000U;
            return (attrs & excluded) == 0;
        }
    }

    internal enum CleanupSourceKind
    {
        StandardFolder,
        BrowserCache,
        ElectronCache,
        GpuShaderCache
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
            if (Kind == CleanupSourceKind.GpuShaderCache)
                return GpuShaderCache.Allowed(file) && String.Equals(System.IO.Path.GetDirectoryName(file), Path, StringComparison.OrdinalIgnoreCase);
            return IsCache ? String.Equals(System.IO.Path.GetDirectoryName(file), Path, StringComparison.OrdinalIgnoreCase)
                : file.StartsWith(Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed class CleanupFile
    {
        public readonly CleanupSource Source;
        public readonly FileIdentity Identity;
        public readonly byte[] RecycleId;
        public string Name { get; private set; }
        public string Path { get; private set; }
        public string Location { get; private set; }
        public string Group { get { return Source.Name; } }
        public long Bytes { get { return Identity.Bytes; } }
        public string Size { get { return Units.Size(Bytes); } }
        public string ExactSize { get { return Bytes.ToString("N0") + " 字节"; } }

        public CleanupFile(CleanupSource source, string name, string path, FileIdentity identity, byte[] recycleId, string location = null)
        {
            Source = source;
            Name = name;
            Path = path;
            Location = location ?? path;
            Identity = identity;
            RecycleId = recycleId;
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

        public CleanupPlan(CleanupEngine engine, List<CleanupFile> files, List<string> notes, int excluded)
        {
            Engine = engine;
            Files = new List<CleanupFile>(files).AsReadOnly();
            Notes = new List<string>(notes).AsReadOnly();
            Excluded = excluded;
            Bytes = Files.Sum(file => file.Bytes);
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
        public int Skipped;
        public int NotProcessed;
        public bool Cancelled;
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

        public CleanupPreview Preview(CancellationToken token)
        {
            var protectedPaths = DirectoryProtection.ReadVerified(protection);
            var preview = new CleanupPreview();
            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var source in sources)
            {
                var summary = scanner.MeasureCandidate(drive, source.Path, cutoff, token, constructCandidate: path =>
                {
                    FileIdentity ignored;
                    return !protectedPaths.Contains(path) && FileIdentity.Read(path, out ignored);
                });
                if (summary.Note != null) preview.Notes.Add(source.Name + "：" + summary.Note);
                if (summary.Count != 0)
                    preview.Items.Add(new CleanupItem
                    {
                        Id = source.Id, Name = source.Name, Category = "系统与临时", Path = source.Path, Count = summary.Count,
                        Bytes = summary.Bytes, Rule = "最后修改超过 7 天的普通文件"
                    });
            }
            if (!String.IsNullOrWhiteSpace(localCaches))
            {
                var group = new CleanupItem
                {
                    Id = ChromiumCache.Category, Name = ChromiumCache.Title, Category = "浏览器缓存", Rule = ChromiumCache.Rule
                };
                MeasureVerifiedCacheGroup(CacheSources(token), group, preview.Notes, token, protectedPaths);
                preview.Items.Add(group);

                var gpu = new CleanupItem
                {
                    Id = GpuShaderCache.Category, Name = GpuShaderCache.Title, Category = "GPU 缓存", Rule = GpuShaderCache.Rule
                };
                foreach (var source in GpuSources())
                {
                    var summary = scanner.MeasureCandidate(drive, source.Path, cutoff, token, topLevelOnly: true, constructCandidate: path =>
                    {
                        FileIdentity ignored;
                        return !protectedPaths.Contains(path) && source.Contains(path) && FileIdentity.Read(path, out ignored, CacheFormat.None);
                    });
                    gpu.Count += summary.Count;
                    gpu.Bytes += summary.Bytes;
                    if (summary.Note != null) preview.Notes.Add(source.Name + "：" + summary.Note);
                }
                if (gpu.Count != 0) preview.Items.Add(gpu);
            }
            if (!String.IsNullOrWhiteSpace(roamingCaches))
            {
                var electron = new CleanupItem
                {
                    Id = ChromiumCache.ElectronCategory, Name = ChromiumCache.ElectronTitle,
                    Category = "应用缓存", Rule = ChromiumCache.ElectronRule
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

        private void MeasureVerifiedCacheGroup(IEnumerable<CleanupSource> cacheSources, CleanupItem group, List<string> notes, CancellationToken token, DirectoryProtection protectedPaths)
        {
            foreach (var source in cacheSources)
            {
                var summary = scanner.MeasureCandidate(drive, source.Path, DateTime.UtcNow, token, topLevelOnly: true,
                    constructCandidate: path =>
                    {
                        var format = ChromiumCache.Format(path);
                        FileIdentity ignored;
                        return !protectedPaths.Contains(path) && format != CacheFormat.None && FileIdentity.Read(path, out ignored, format);
                    });
                group.Count += summary.Count;
                group.Bytes += summary.Bytes;
                if (summary.Note != null) notes.Add(source.Name + "：" + summary.Note);
            }
        }

        public CleanupPlan Prepare(IEnumerable<string> selected, CancellationToken token)
        {
            var protectedPaths = DirectoryProtection.ReadVerified(protection);
            var wanted = new HashSet<string>(selected, StringComparer.Ordinal);
            var files = new List<CleanupFile>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var notes = new List<string>();
            int excluded = 0;
            var cutoff = DateTime.UtcNow.AddDays(-7);
            var selectedSources = sources.Where(source => wanted.Contains(source.Id));
            if (wanted.Contains(ChromiumCache.Category)) selectedSources = selectedSources.Concat(CacheSources(token));
            if (wanted.Contains(ChromiumCache.ElectronCategory)) selectedSources = selectedSources.Concat(ElectronCacheSources(token));
            if (wanted.Contains(GpuShaderCache.Category)) selectedSources = selectedSources.Concat(GpuSources());
            foreach (var source in selectedSources)
            {
                var deadline = source.IsCache ? DateTime.UtcNow : cutoff;
                var deadlineFileTime = deadline.ToFileTimeUtc();
                var summary = scanner.MeasureCandidate(drive, source.Path, deadline, token, path =>
                {
                    var format = source.IsCache ? ChromiumCache.Format(path) : CacheFormat.None;
                    FileIdentity identity;
                    if (protectedPaths.Contains(path) || !source.Contains(path) || (source.IsCache && format == CacheFormat.None)
                        || !FileIdentity.Read(path, out identity, format) || identity.Write > deadlineFileTime)
                    {
                        excluded++;
                        return;
                    }
                    if (seen.Add(path)) files.Add(new CleanupFile(source, System.IO.Path.GetFileName(path), path, identity, null));
                }, topLevelOnly: source.IsCache || source.Kind == CleanupSourceKind.GpuShaderCache, constructCandidate: source.IsCache
                    ? (Func<string, bool>)(path => ChromiumCache.Format(path) != CacheFormat.None) : null);
                if (summary.Note != null) notes.Add(source.Name + "：" + summary.Note);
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
            var ordered = files.OrderBy(file => file.Group, StringComparer.CurrentCulture).ThenBy(file => file.Path, StringComparer.Ordinal).ToList();
            return new CleanupPlan(this, ordered, notes, excluded);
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
            var caches = CurrentCaches(files, token);
            var details = new List<string>();
            int eligible = 0;
            long bytes = 0;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                CacheFormat format;
                var reason = CheckScope(file, caches, protectedPaths, out format);
                FileIdentity current;
                if (reason == null && (!FileIdentity.Read(file.Path, out current, format) || !current.Matches(file.Identity)))
                    reason = "文件已变化或无法完成只读核对";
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
            var files = ApprovedFiles(plan, approved);
            DirectoryProtection.ReadVerified(protection);
            plan.Consume();
            var result = new CleanupOutcome { FreeBefore = FreeSpace() };
            try
            {
                var protectedPaths = DirectoryProtection.ReadVerified(protection);
                var caches = CurrentCaches(files, token);
                for (int i = 0; i < files.Count; i++)
                {
                    if (token.IsCancellationRequested)
                    {
                        result.Cancelled = true;
                        result.NotProcessed = files.Count - i;
                        break;
                    }
                    var file = files[i];
                    string message;
                    try
                    {
                        message = DeleteApproved(file, caches, protectedPaths);
                    }
                    catch (COMException error) { message = "Windows 回收站操作失败（0x" + error.ErrorCode.ToString("X8") + "）"; }
                    catch (IOException error) { message = error.Message; }
                    catch (UnauthorizedAccessException) { message = "访问被拒绝"; }
                    if (message == null)
                    {
                        result.Deleted++;
                        result.DeletedBytes += file.Bytes;
                    }
                    else
                    {
                        result.Skipped++;
                        if (result.Details.Count < 250)
                            result.Details.Add(message + " · " + (file.RecycleId == null ? file.Path : file.Group + " / " + file.Name));
                    }
                    if (progress != null && ((i + 1) % 64 == 0 || i + 1 == files.Count)) progress(i + 1, files.Count);
                }
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
                result.NotProcessed = files.Count - result.Deleted - result.Skipped;
            }
            finally { result.FreeAfter = FreeSpace(); }
            if (auditLog != null)
            {
                result.AuditWarning = auditLog.TryAppend(new CleanupAuditEntry
                {
                    Module = "常规安全清理",
                    Target = drive,
                    DeletedCount = result.Deleted,
                    SkippedCount = result.Skipped,
                    NotProcessedCount = result.NotProcessed,
                    FreedBytes = result.DeletedBytes,
                    Cancelled = result.Cancelled,
                    Details = result.Details
                });
            }
            return result;
        }

        private string DeleteApproved(CleanupFile file, List<CleanupSource> caches, DirectoryProtection protectedPaths)
        {
            CacheFormat format;
            var reason = CheckScope(file, caches, protectedPaths, out format);
            if (reason != null) return reason;
            Func<string> check = () => DirectoryProtection.BeforeDelete(protection, file.Path);
            return file.RecycleId != null ? (check() ?? RecycleItems.Delete(file)) : FileIdentity.Delete(file, format, check);
        }

        private string CheckScope(CleanupFile file, List<CleanupSource> caches, DirectoryProtection protectedPaths, out CacheFormat format)
        {
            format = CacheFormat.None;
            if (protectedPaths.Contains(file.Path)) return "迁移或回滚目录受保护";
            if (!String.Equals(Path.GetPathRoot(file.Path), drive, StringComparison.OrdinalIgnoreCase) || !file.Source.Contains(file.Path))
                return "文件已超出本次清理范围";
            if (file.RecycleId != null)
                return file.Source == recycle ? null : "回收站项目不在本次清理范围";
            if (file.Source.Kind == CleanupSourceKind.GpuShaderCache)
            {
                return GpuSources().Any(gpu => String.Equals(gpu.Path, file.Source.Path, StringComparison.OrdinalIgnoreCase))
                    ? null : "着色器缓存目录已不在允许清理的范围内";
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
            return ChromiumCache.ElectronSources(drive, roamingCaches, token);
        }

        private IEnumerable<CleanupSource> GpuSources()
        {
            return GpuShaderCache.Sources(drive, localCaches);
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
        private const uint ShareAll = 7;
        private const uint OpenExisting = 3;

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
            uint access = ReadAttributes | (format == CacheFormat.None ? 0 : ReadData);
            using (var handle = CreateFile(NativePath(path), access, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
                return Inspect(handle, path, out identity) && SingleStream(handle) && IsCacheFile(handle, format, path, identity.Bytes);
        }

        public static bool TryReadPhysical(string path, out string physicalKey, out uint links, out FileIdentity identity)
        {
            physicalKey = null;
            links = 0;
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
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
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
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
            using (var handle = CreateFile(NativePath(path), ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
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
            using (var handle = CreateFile(NativePath(path), ReadAttributes | DeleteAccess, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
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
            var handle = CreateFile(NativePath(path), ReadAttributes | ReadData, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }
            FileIdentity current;
            uint links;
            if (!InspectWithLinks(handle, path, false, out current, out links) || !current.Matches(expected))
            {
                handle.Dispose();
                return null;
            }
            return new FileStream(handle, FileAccess.Read, 65536, false);
        }

        // Only readers may share this handle. Keep it open through the entire group's deletions.
        public static SafeFileHandle PinVerifiedKeeper(string path, FileIdentity expected, byte[] digest, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (digest == null || digest.Length != 32) return null;
            var handle = CreateFile(NativePath(path), ReadAttributes | ReadData, (uint)FileShare.Read,
                IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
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
            uint access = ReadAttributes | (expectedSha256 != null ? ReadData : 0);
            using (var handle = CreateFile(NativePath(path), access, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid) return Reason(Marshal.GetLastWin32Error());
                FileIdentity current;
                if (!Inspect(handle, path, out current) || !current.Matches(expected))
                    return "路径或文件自扫描后已变化";
                if (expectedSha256 != null && !VerifyHandleSha256(handle, expectedSha256, token))
                    return "文件内容自扫描后已变化";
            }
            return null;
        }

        public static string DeleteVerified(string path, FileIdentity expected, byte[] expectedSha256, CancellationToken token, Func<string> check)
        {
            token.ThrowIfCancellationRequested();
            uint access = ReadAttributes | DeleteAccess | (expectedSha256 != null ? ReadData : 0);
            using (var handle = CreateFile(NativePath(path), access, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid) return Reason(Marshal.GetLastWin32Error());
                FileIdentity current;
                if (!Inspect(handle, path, out current) || !current.Matches(expected))
                    return "路径或文件自预览后已变化";
                if (expectedSha256 != null && !VerifyHandleSha256(handle, expectedSha256, token))
                    return "文件内容已变化或读取失败";
                token.ThrowIfCancellationRequested();
                var stop = check();
                if (stop != null) return stop;
                byte delete = 1;
                if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
                    return Reason(Marshal.GetLastWin32Error());
            }
            return null;
        }

        public static string Delete(CleanupFile file, CacheFormat format, Func<string> check)
        {
            uint access = ReadAttributes | DeleteAccess | (format == CacheFormat.None ? 0 : ReadData);
            using (var handle = CreateFile(NativePath(file.Path), access, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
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

        public bool Matches(FileIdentity other)
        {
            return id == other.id && highId == other.highId && volume == other.volume && Bytes == other.Bytes && Write == other.Write
                && creation == other.creation && change == other.change;
        }

        private static bool IsCacheFile(SafeFileHandle handle, CacheFormat format, string path, long size)
        {
            if (format == CacheFormat.None) return true;
            var header = new byte[12];
            uint read;
            return ReadFile(handle, header, (uint)header.Length, out read, IntPtr.Zero) && read == header.Length
                && ChromiumCache.Verify(format, path, size, header);
        }

        // FILE_STREAM_INFO: require exactly the unnamed data stream. Fail closed on unsupported volumes.
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        private static extern bool StreamInfo(SafeFileHandle handle, int kind, [Out] byte[] buffer, int size);

        internal static bool SingleStream(SafeFileHandle handle)
        {
            var data = new byte[512];
            return StreamInfo(handle, 7, data, data.Length) && BitConverter.ToInt32(data, 0) == 0 &&
                BitConverter.ToInt32(data, 4) == 14 && Encoding.Unicode.GetString(data, 24, 14) == "::$DATA";
        }

        private static bool VerifyHandleSha256(SafeFileHandle handle, byte[] expectedSha256, CancellationToken token)
        {
            if (expectedSha256 == null) return true;
            if (!SingleStream(handle)) return false;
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
