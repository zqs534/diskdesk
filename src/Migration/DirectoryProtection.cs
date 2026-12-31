using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DiskDesk
{
    internal sealed class ProtectionFailureException : IOException
    {
        public ProtectionFailureException(string message) : base(message) { }
        public ProtectionFailureException(string message, Exception inner) : base(message, inner) { }
    }

    // A snapshot is rebuilt at scan, rehearsal and execution boundaries.
    internal sealed class DirectoryProtection
    {
        private readonly HashSet<string> roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal string UnverifiableReason { get; private set; }
        internal bool IsUnverifiable { get { return !String.IsNullOrEmpty(UnverifiableReason); } }

        internal DirectoryProtection(IEnumerable<string> paths = null, string unverifiableReason = null)
        {
            UnverifiableReason = unverifiableReason;
            if (paths == null) return;
            foreach (var path in paths)
            {
                if (String.IsNullOrWhiteSpace(path)) continue;
                var normalized = DiskScanner.LocalScanPath(path);
                if (normalized == null)
                {
                    UnverifiableReason = "迁移保护记录包含无法确认的本地路径，已暂停删除操作。";
                    return;
                }
                roots.Add(normalized.TrimEnd('\\'));
            }
        }

        internal static DirectoryProtection Unverifiable(string reason = null)
        {
            return new DirectoryProtection(null, String.IsNullOrWhiteSpace(reason)
                ? "迁移保护记录无法核实（文件被占用或已损坏），已暂停删除操作以防误删软件文件。"
                : reason);
        }

        internal void RequireVerified()
        {
            if (IsUnverifiable) throw new ProtectionFailureException(UnverifiableReason);
        }

        internal static DirectoryProtection ReadVerified(Func<DirectoryProtection> protection)
        {
            if (protection == null) return new DirectoryProtection();
            DirectoryProtection guarded;
            try
            {
                guarded = protection();
            }
            catch (Exception error)
            {
                throw new ProtectionFailureException("迁移保护记录无法核实（文件被占用或已损坏），已暂停删除操作以防误删软件文件：" + error.Message, error);
            }
            if (guarded == null)
                throw new ProtectionFailureException("迁移保护记录无法核实（保护状态为空），已暂停删除操作以防误删软件文件。");
            guarded.RequireVerified();
            return guarded;
        }

        internal static DirectoryProtection Read(Win32Migration win32, DevCacheMigration caches, string data)
        {
            try
            {
                var paths = new List<string> { data };
                if (win32 != null)
                {
                    foreach (var item in win32.ReadProtectedReceipts())
                        paths.AddRange(new[] { item.Source, item.Destination, item.Backup, item.CleaningBackup, item.ParkedLink });
                }
                if (caches != null)
                {
                    foreach (var item in caches.ReadProtectedReceipts())
                        if (!item.Invalid) paths.AddRange(new[] { item.Source, item.Destination });
                }
                return new DirectoryProtection(paths);
            }
            catch (Exception error)
            {
                return Unverifiable("迁移保护记录无法核实（文件被占用或已损坏），已暂停删除操作以防误删软件文件：" + error.Message);
            }
        }

        // Run after progress callbacks and expensive identity/hash checks, while the delete handle is held.
        internal static string BeforeDelete(Func<DirectoryProtection> read, string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var protectedPath = ReadVerified(read).Contains(path);
            token.ThrowIfCancellationRequested();
            return protectedPath ? "迁移或回滚目录受保护" : null;
        }

        internal static string DriveLetterChangeBlock(string driveLetter, Win32Migration win32, DevCacheMigration caches)
        {
            if (String.IsNullOrWhiteSpace(driveLetter)) return "无法确认待修改的原盘符。";
            char drive = Char.ToUpperInvariant(driveLetter.Trim()[0]);
            if (drive < 'A' || drive > 'Z') return "无法确认待修改的原盘符。";
            var refs = new List<string>();
            try
            {
                if (win32 != null) refs.AddRange(win32.DescribeActiveDriveReferences(drive));
                if (caches != null) refs.AddRange(caches.DescribeActiveDriveReferences(drive));
            }
            catch (Exception error)
            {
                return "无法核实迁移或开发缓存保护记录，已阻止更改盘符 " + drive + ":：" + error.Message;
            }
            if (refs.Count > 0)
            {
                return "盘符 " + drive + ": 仍被活跃迁移关系或开发缓存引用，已阻止更改盘符（请先回滚或清理对应迁移）：" +
                    String.Join("；", refs.ToArray());
            }
            return null;
        }

        internal bool Contains(string path)
        {
            if (IsUnverifiable) return true;
            string normalized = DiskScanner.LocalScanPath(path);
            if (normalized == null) return true;
            // Also cover unfinished copies and backups without a readable receipt.
            if (normalized.IndexOf(@"\.DiskDesk-", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            // Compare a whole path component, including drive roots, without MAX_PATH-limited parent walks.
            foreach (var root in roots)
                if (normalized.Length >= root.Length &&
                    (normalized.Length == root.Length || normalized[root.Length] == '\\') &&
                    normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static IEnumerable<CleanupSource> StandardSources(string local)
        {
            if (String.IsNullOrWhiteSpace(local)) yield break;
            yield return new CleanupSource("temp", "用户临时文件", Path.Combine(local, "Temp"));
            var wer = Path.Combine(local, "Microsoft", "Windows", "WER");
            yield return new CleanupSource("archive", "已归档的应用错误报告", Path.Combine(wer, "ReportArchive"));
            yield return new CleanupSource("queue", "待处理的应用错误报告", Path.Combine(wer, "ReportQueue"));
        }

        internal static string MigrationBlock(string local, params string[] paths)
        {
            if (String.IsNullOrWhiteSpace(local)) return "无法核实缓存目录范围。";
            var unsafeRoots = StandardSources(local)
                .Concat(GpuShaderCache.Sources(Path.GetPathRoot(local), local))
                .Concat(DevToolCache.Sources(Path.GetPathRoot(local), local))
                .Select(source => source.Path).ToList();
            unsafeRoots.Add(Path.Combine(local, @"Google\Chrome\User Data"));
            unsafeRoots.Add(Path.Combine(local, @"Microsoft\Edge\User Data"));
            if (String.Equals(local, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                StringComparison.OrdinalIgnoreCase))
            {
                unsafeRoots.Add(Path.GetTempPath().TrimEnd('\\'));
                var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!String.IsNullOrWhiteSpace(roaming))
                    unsafeRoots.AddRange(ChromiumCache.ElectronSources(Path.GetPathRoot(roaming), roaming,
                        CancellationToken.None, includeMissing: true).Select(source => source.Path));
            }
            var normalizedLocal = Path.GetFullPath(local).TrimEnd('\\');
            foreach (var path in paths)
            {
                if (path.IndexOf(@"\.DiskDesk-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    unsafeRoots.Any(root => PortableCopy.Within(root, path) || PortableCopy.Within(path, root)))
                    return "迁移路径与临时文件、缓存或迁移工作目录重叠：" + path;
                if (PortableCopy.Within(normalizedLocal, path))
                {
                    var normalizedPath = Path.GetFullPath(path).TrimEnd('\\');
                    if (normalizedPath.Length > normalizedLocal.Length + 1)
                    {
                        var rel = normalizedPath.Substring(normalizedLocal.Length + 1);
                        int slash = rel.IndexOf('\\');
                        var topSegment = slash >= 0 ? rel.Substring(0, slash) : rel;
                        if (UpdaterCache.IsUpdaterFolderName(topSegment))
                            return "迁移路径与临时文件、缓存或迁移工作目录重叠：" + path;
                    }
                }
            }
            return null;
        }
    }
}
