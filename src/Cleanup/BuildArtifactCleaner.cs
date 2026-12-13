using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DiskDesk
{
    internal sealed class BuildArtifactEntry
    {
        public string Category { get; set; }
        public string Name { get; set; }
        public string ProjectName { get; set; }
        public string ProjectDir { get; set; }
        public string ProjectRoot { get; set; }
        public string ProjectRootName { get; set; }
        public string RelativeArtifactPath { get; set; }
        public string Path { get; set; }
        public string MarkerFile { get; set; }
        public bool IsRustCargoTarget { get; set; }
        public bool RustReleaseExists { get; set; }
        public long TotalBytesRaw { get; set; }
        public int TotalFileCountRaw { get; set; }
        public long RustReleaseBytes { get; set; }
        public int RustReleaseFileCount { get; set; }
        public long Bytes { get; set; }
        public int FileCount { get; set; }
        public int DirectoryCount { get; set; }
        public DateTime ArtifactLastWriteUtc { get; set; }
        public DateTime ProjectLastActiveUtc { get; set; }
        public bool Selected { get; set; }
        internal string DirectoryKey { get; set; }

        public bool HasRustRelease
        {
            get { return IsRustCargoTarget && (RustReleaseExists || RustReleaseBytes > 0 || RustReleaseFileCount > 0); }
        }

        public string Size { get { return Units.Size(Bytes); } }
        public string RustReleaseSize { get { return Units.Size(RustReleaseBytes); } }
        public string Title
        {
            get
            {
                if (!String.IsNullOrEmpty(ProjectRootName) && !String.IsNullOrEmpty(RelativeArtifactPath))
                    return ProjectRootName + " / " + RelativeArtifactPath;
                return (ProjectName ?? "") + " / " + (Name ?? "");
            }
        }
        public string LastActiveText
        {
            get { return ProjectLastActiveUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
        }

        public long EffectiveBytes(bool keepRustRelease)
        {
            if (keepRustRelease && IsRustCargoTarget)
            {
                long cleanable = TotalBytesRaw - RustReleaseBytes;
                return cleanable > 0 ? cleanable : 0L;
            }
            return TotalBytesRaw > 0 ? TotalBytesRaw : Bytes;
        }

        public int EffectiveFileCount(bool keepRustRelease)
        {
            if (keepRustRelease && IsRustCargoTarget)
            {
                int cleanable = TotalFileCountRaw - RustReleaseFileCount;
                return cleanable > 0 ? cleanable : 0;
            }
            return TotalFileCountRaw > 0 ? TotalFileCountRaw : FileCount;
        }

        public void ApplyKeepRustRelease(bool keepRustRelease)
        {
            Bytes = EffectiveBytes(keepRustRelease);
            FileCount = EffectiveFileCount(keepRustRelease);
        }
    }

    internal sealed class BuildArtifactProjectGroup
    {
        public string ProjectRoot { get; set; }
        public string ProjectName { get; set; }
        public DateTime ProjectLastActiveUtc { get; set; }
        public readonly List<BuildArtifactEntry> Artifacts = new List<BuildArtifactEntry>();

        public long TotalBytes { get { return Artifacts.Sum(item => item.Bytes); } }
        public int TotalFileCount { get { return Artifacts.Sum(item => item.FileCount); } }
        public string TotalSize { get { return Units.Size(TotalBytes); } }
        public int SelectedCount { get { return Artifacts.Count(item => item.Selected); } }
        public string LastActiveText
        {
            get { return ProjectLastActiveUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
        }
    }

    internal sealed class BuildArtifactScanResult
    {
        internal Func<DirectoryProtection> Protection;
        internal DuplicatePathEnvironment Env;
        public string Root { get; set; }
        public string DriveRoot { get; set; }
        public bool KeepRustRelease { get; set; }
        public DateTime CompletedAt { get; set; }
        public DateTime CompletedAtUtc { get; set; }
        public int ScannedDirectories { get; set; }
        public int SkippedLinksOrCloud { get; set; }
        public int SkippedProtected { get; set; }
        public int SkippedErrors { get; set; }
        public readonly List<BuildArtifactEntry> Items = new List<BuildArtifactEntry>();
        public readonly List<BuildArtifactProjectGroup> Projects = new List<BuildArtifactProjectGroup>();

        public long TotalBytes { get { return Items.Sum(item => item.Bytes); } }

        public void ApplyKeepRustRelease(bool keepRustRelease)
        {
            KeepRustRelease = keepRustRelease;
            for (int i = 0; i < Items.Count; i++)
                Items[i].ApplyKeepRustRelease(keepRustRelease);
            Items.Sort((a, b) =>
            {
                int byBytes = b.Bytes.CompareTo(a.Bytes);
                if (byBytes != 0) return byBytes;
                return String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            RebuildProjects();
        }

        public void RebuildProjects()
        {
            Projects.Clear();
            Projects.AddRange(BuildArtifactCleaner.GroupByProject(Items));
        }
    }

    internal sealed class BuildArtifactPlan
    {
        private int consumed;
        public readonly BuildArtifactScanResult Scan;
        public readonly IReadOnlyList<BuildArtifactEntry> Items;
        public readonly bool KeepRustRelease;
        public readonly long Bytes;

        internal BuildArtifactPlan(BuildArtifactScanResult scan, List<BuildArtifactEntry> items, bool keepRustRelease)
        {
            Scan = scan;
            KeepRustRelease = keepRustRelease;
            Items = new List<BuildArtifactEntry>(items).AsReadOnly();
            Bytes = Items.Sum(item => item.EffectiveBytes(keepRustRelease));
        }

        public void Consume()
        {
            if (Interlocked.Exchange(ref consumed, 1) != 0)
                throw new InvalidOperationException("此构建产物清理计划仅限执行一次，请重新预览或扫描。");
        }
    }

    internal sealed class BuildArtifactDryRunResult
    {
        public DateTime CompletedAt { get; private set; }
        public int Selected { get; private set; }
        public int Eligible { get; private set; }
        public int Skipped { get { return Selected - Eligible; } }
        public long EligibleBytes { get; private set; }
        public readonly IReadOnlyList<string> Details;

        private readonly HashSet<BuildArtifactEntry> previewed;

        public bool MatchesSelection(BuildArtifactScanResult scan)
        {
            if (scan == null) return false;
            return previewed.SetEquals(scan.Items.Where(item => item.Selected));
        }

        public BuildArtifactDryRunResult(BuildArtifactPlan plan, int eligible, long eligibleBytes, List<string> details)
        {
            CompletedAt = DateTime.Now;
            previewed = new HashSet<BuildArtifactEntry>(plan.Items);
            Selected = previewed.Count;
            Eligible = eligible;
            EligibleBytes = eligibleBytes;
            Details = details.AsReadOnly();
        }
    }

    internal sealed class BuildArtifactRemainingSnapshot
    {
        public long TotalBytesRaw;
        public int TotalFileCountRaw;
        public int DirectoryCount;
        public bool HasRustRelease;
        public long RustReleaseBytes;
        public int RustReleaseFileCount;
    }

    internal sealed class BuildArtifactDeleteOutcome
    {
        public long? FreeBefore;
        public long? FreeAfter;
        public int DeletedItems;
        public int SkippedItems;
        public int NotProcessed;
        public int DeletedFiles;
        public int SkippedFiles;
        public int DeletedDirectories;
        public int PreservedRustReleaseCount;
        public bool Cancelled;
        public long DeletedBytes;
        public string AuditWarning;
        public readonly List<string> DeletedItemPaths = new List<string>();
        public readonly List<string> PreservedItemPaths = new List<string>();
        public readonly Dictionary<string, BuildArtifactRemainingSnapshot> RemainingItems =
            new Dictionary<string, BuildArtifactRemainingSnapshot>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Details = new List<string>();
    }

    internal static class BuildArtifactCleaner
    {
        public const string AllCategories = "全部";

        private const int MaxSourceFilesPerProject = 50000;
        private const uint InvalidAttributes = 0xffffffff;
        private const uint DirectoryAttribute = 0x10;
        private const uint ReadOnlyAttribute = 0x1;
        private const uint HiddenOrSystemFileSkip = 0x4 | 0x40; // System | Device
        private const uint LinkOrCloudAttributes = 0x400 | 0x1000 | 0x40000 | 0x400000;
        private const uint ReadAttributes = 0x80;
        private const uint DeleteAccess = 0x10000;
        private const uint OpenExisting = 3;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint BackupSemantics = 0x02000000;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        private static readonly HashSet<string> SourceExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".fs", ".vb", ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs",
            ".rs", ".py", ".java", ".kt", ".kts", ".go", ".c", ".cc", ".cpp", ".cxx",
            ".h", ".hh", ".hpp", ".hxx", ".vue", ".svelte", ".sql", ".xaml",
            ".swift", ".rb", ".php", ".scala", ".dart", ".lua", ".sh", ".ps1",
            ".css", ".scss", ".less", ".html"
        };

        private static readonly HashSet<string> StandardArtifactNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", "dist", ".next", ".nuxt", "target", "bin", "obj",
            "build", ".gradle", ".venv", "venv", "__pycache__"
        };

        private sealed class ParentMarkers
        {
            public string PackageJson;
            public string RustOrMaven;
            public string DotNetProject;
            public string GradleMarker;
            public string PythonEnvMarker;
            public string PythonSourceFile;

            public bool HasAnyProjectMarker
            {
                get
                {
                    return PackageJson != null || RustOrMaven != null || DotNetProject != null ||
                        GradleMarker != null || PythonEnvMarker != null;
                }
            }

            public void Observe(string fileName)
            {
                if (String.IsNullOrEmpty(fileName)) return;
                if (PackageJson == null && EqualsIgnoreCase(fileName, "package.json"))
                    PackageJson = fileName;
                if (RustOrMaven == null && (EqualsIgnoreCase(fileName, "Cargo.toml") || EqualsIgnoreCase(fileName, "pom.xml")))
                    RustOrMaven = fileName;
                if (DotNetProject == null &&
                    (fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                     fileName.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ||
                     fileName.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) ||
                     fileName.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)))
                    DotNetProject = fileName;
                if (GradleMarker == null &&
                    (EqualsIgnoreCase(fileName, "build.gradle") ||
                     EqualsIgnoreCase(fileName, "build.gradle.kts") ||
                     EqualsIgnoreCase(fileName, "settings.gradle") ||
                     EqualsIgnoreCase(fileName, "settings.gradle.kts")))
                    GradleMarker = fileName;
                if (PythonEnvMarker == null &&
                    (EqualsIgnoreCase(fileName, "pyproject.toml") ||
                     EqualsIgnoreCase(fileName, "requirements.txt") ||
                     EqualsIgnoreCase(fileName, "setup.py") ||
                     EqualsIgnoreCase(fileName, "Pipfile")))
                    PythonEnvMarker = fileName;
                if (PythonSourceFile == null && fileName.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                    PythonSourceFile = fileName;
            }
        }

        private sealed class SubdirCandidate
        {
            public string Name;
            public string Path;
            public DateTime WriteUtc;
        }

        private sealed class FolderFrame
        {
            public string Path;
            public DateTime WriteUtc;
        }

        private sealed class DeleteDirFrame
        {
            public string Path;
            public bool Expanded;
            public bool HasSkippedChildren;
            public bool HasIntentionalPreserve;
            public readonly List<string> Files = new List<string>();
        }

        public static string ValidateScanRoot(string folderPath, DuplicatePathEnvironment env = null)
        {
            if (String.IsNullOrWhiteSpace(folderPath))
                throw new IOException("请选择要扫描构建产物的工作区目录。");
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            var normalized = DuplicateFinder.ValidateScanRoot(folderPath, activeEnv);
            if (ContainsGitSegment(normalized))
                throw new IOException("禁止扫描 .git 仓库目录：" + normalized);
            return normalized;
        }

        public static BuildArtifactScanResult Scan(string folderPath, CancellationToken token,
            Action<string> progress = null, DuplicatePathEnvironment env = null, Func<DirectoryProtection> protection = null,
            bool keepRustRelease = false)
        {
            token.ThrowIfCancellationRequested();
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            var root = ValidateScanRoot(folderPath, activeEnv);
            var guarded = DuplicateFinder.ReadVerifiedProtection(protection);
            if (guarded.Contains(root))
                throw new IOException("迁移或回滚目录禁止扫描构建产物。");

            var result = new BuildArtifactScanResult
            {
                Protection = protection,
                Env = activeEnv,
                Root = root,
                DriveRoot = Path.GetPathRoot(root),
                KeepRustRelease = keepRustRelease
            };

            var sourceActivityCache = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            var markerPresenceCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            var stack = new Stack<FolderFrame>();
            stack.Push(new FolderFrame { Path = root, WriteUtc = SafeDirectoryWriteUtc(root) });

            while (stack.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var current = stack.Pop();
                var folder = current.Path;
                if (!DirectorySafe(folder, result)) continue;
                if (guarded.Contains(folder) || DuplicateFinder.ProtectedReason(folder, activeEnv) != null || ContainsGitSegment(folder))
                {
                    result.SkippedProtected++;
                    continue;
                }

                result.ScannedDirectories++;
                if (progress != null) progress("正在扫描工作区  " + folder);

                var markers = new ParentMarkers();
                var subdirs = new List<SubdirCandidate>();
                var parentTopWriteUtc = DateTime.MinValue;
                string gitPath = null;

                VisitDirectory(folder, result, token, (entry, entryPath) =>
                {
                    if (DuplicateFinder.IsHardcodedSensitiveName(entry.Name))
                    {
                        result.SkippedProtected++;
                        return;
                    }
                    var writeUtc = FileTimeUtc(entry.WriteLow, entry.WriteHigh);
                    if (entry.IsDirectory)
                    {
                        if (EqualsIgnoreCase(entry.Name, ".git"))
                        {
                            gitPath = entryPath;
                            return;
                        }
                        if (guarded.Contains(entryPath) || DuplicateFinder.ProtectedReason(entryPath, activeEnv) != null)
                        {
                            result.SkippedProtected++;
                            return;
                        }
                        subdirs.Add(new SubdirCandidate { Name = entry.Name, Path = entryPath, WriteUtc = writeUtc });
                        return;
                    }

                    if (!IsSafeMarkerFile(entry.Attributes)) return;
                    if (writeUtc > parentTopWriteUtc) parentTopWriteUtc = writeUtc;
                    markers.Observe(entry.Name);
                });

                markerPresenceCache[folder] = markers.HasAnyProjectMarker;

                if (gitPath != null)
                {
                    var gitActive = ReadGitActivityUtc(gitPath);
                    if (gitActive > parentTopWriteUtc) parentTopWriteUtc = gitActive;
                }

                var projectName = LeafName(folder);

                for (int i = 0; i < subdirs.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var sub = subdirs[i];
                    string category;
                    string markerFile;
                    if (TryMatchArtifact(sub.Name, markers, out category, out markerFile))
                    {
                        if (!DirectorySafe(sub.Path, result)) continue;
                        if (IsVirtualEnvName(sub.Name) && !HasPlainPyvenvCfg(sub.Path)) continue;

                        string dirKey;
                        try
                        {
                            dirKey = CopyObject.ReadPath(sub.Path, true).Key;
                        }
                        catch (IOException)
                        {
                            result.SkippedErrors++;
                            continue;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            result.SkippedErrors++;
                            continue;
                        }

                        if (progress != null) progress("正在统计产物大小  " + sub.Path);
                        bool isRustTarget = EqualsIgnoreCase(sub.Name, "target") && EqualsIgnoreCase(markerFile, "Cargo.toml");
                        long rawBytes;
                        int rawFiles;
                        int dirCount;
                        bool rustReleaseExists;
                        long rustReleaseBytes;
                        int rustReleaseFiles;
                        DateTime maxArtifactWriteUtc;
                        MeasureArtifact(sub.Path, sub.WriteUtc, isRustTarget, guarded, activeEnv, result, token,
                            out rawBytes, out rawFiles, out dirCount, out rustReleaseExists,
                            out rustReleaseBytes, out rustReleaseFiles, out maxArtifactWriteUtc);

                        var projectRoot = ResolveProjectRoot(folder, root, markerPresenceCache);
                        DateTime sourceAndGitUtc;
                        if (!sourceActivityCache.TryGetValue(projectRoot, out sourceAndGitUtc))
                        {
                            sourceAndGitUtc = ComputeProjectSourceActivityUtc(projectRoot, guarded, activeEnv, token);
                            sourceActivityCache[projectRoot] = sourceAndGitUtc;
                        }

                        DateTime lastActive;
                        if (sourceAndGitUtc > DateTime.MinValue)
                        {
                            lastActive = sourceAndGitUtc;
                        }
                        else
                        {
                            lastActive = maxArtifactWriteUtc;
                            if (parentTopWriteUtc > lastActive) lastActive = parentTopWriteUtc;
                            if (sub.WriteUtc > lastActive) lastActive = sub.WriteUtc;
                        }

                        var entry = new BuildArtifactEntry
                        {
                            Category = category,
                            Name = sub.Name,
                            ProjectName = projectName,
                            ProjectDir = folder,
                            ProjectRoot = projectRoot,
                            ProjectRootName = LeafName(projectRoot),
                            RelativeArtifactPath = MakeRelativePath(projectRoot, sub.Path),
                            Path = sub.Path,
                            MarkerFile = markerFile,
                            IsRustCargoTarget = isRustTarget,
                            RustReleaseExists = rustReleaseExists,
                            TotalBytesRaw = rawBytes,
                            TotalFileCountRaw = rawFiles,
                            RustReleaseBytes = rustReleaseBytes,
                            RustReleaseFileCount = rustReleaseFiles,
                            DirectoryCount = dirCount,
                            ArtifactLastWriteUtc = maxArtifactWriteUtc > sub.WriteUtc ? maxArtifactWriteUtc : sub.WriteUtc,
                            ProjectLastActiveUtc = lastActive,
                            Selected = false,
                            DirectoryKey = dirKey
                        };
                        entry.ApplyKeepRustRelease(keepRustRelease);
                        result.Items.Add(entry);
                    }
                    else
                    {
                        stack.Push(new FolderFrame { Path = sub.Path, WriteUtc = sub.WriteUtc });
                    }
                }
            }

            result.ApplyKeepRustRelease(keepRustRelease);
            result.CompletedAtUtc = DateTime.UtcNow;
            result.CompletedAt = DateTime.Now;
            return result;
        }

        public static List<BuildArtifactProjectGroup> GroupByProject(IEnumerable<BuildArtifactEntry> items)
        {
            var groups = new List<BuildArtifactProjectGroup>();
            if (items == null) return groups;
            var byRoot = new Dictionary<string, BuildArtifactProjectGroup>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in items)
            {
                if (item == null) continue;
                var rootKey = String.IsNullOrEmpty(item.ProjectRoot) ? (item.ProjectDir ?? item.Path) : item.ProjectRoot;
                BuildArtifactProjectGroup group;
                if (!byRoot.TryGetValue(rootKey, out group))
                {
                    group = new BuildArtifactProjectGroup
                    {
                        ProjectRoot = rootKey,
                        ProjectName = String.IsNullOrEmpty(item.ProjectRootName) ? LeafName(rootKey) : item.ProjectRootName,
                        ProjectLastActiveUtc = item.ProjectLastActiveUtc
                    };
                    byRoot[rootKey] = group;
                    groups.Add(group);
                }
                if (item.ProjectLastActiveUtc > group.ProjectLastActiveUtc)
                    group.ProjectLastActiveUtc = item.ProjectLastActiveUtc;
                group.Artifacts.Add(item);
            }

            foreach (var group in groups)
            {
                group.Artifacts.Sort((a, b) =>
                {
                    int byBytes = b.Bytes.CompareTo(a.Bytes);
                    if (byBytes != 0) return byBytes;
                    return String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
                });
            }

            groups.Sort((a, b) =>
            {
                int byBytes = b.TotalBytes.CompareTo(a.TotalBytes);
                if (byBytes != 0) return byBytes;
                return String.Compare(a.ProjectRoot, b.ProjectRoot, StringComparison.OrdinalIgnoreCase);
            });
            return groups;
        }

        public static bool MatchesStaleDays(BuildArtifactEntry entry, int minStaleDays, DateTime referenceUtc)
        {
            if (entry == null) return false;
            if (minStaleDays <= 0) return true;
            return entry.ProjectLastActiveUtc <= referenceUtc.AddDays(-minStaleDays);
        }

        public static int StaleDays(BuildArtifactEntry entry, DateTime referenceUtc)
        {
            if (entry == null || entry.ProjectLastActiveUtc == DateTime.MinValue) return 0;
            var days = (int)(referenceUtc - entry.ProjectLastActiveUtc).TotalDays;
            return days > 0 ? days : 0;
        }

        public static BuildArtifactPlan Prepare(BuildArtifactScanResult scan, IEnumerable<BuildArtifactEntry> selected, bool? keepRustRelease = null)
        {
            if (scan == null) throw new ArgumentNullException("scan");
            if (selected == null) throw new ArgumentNullException("selected");
            var guarded = DuplicateFinder.ReadVerifiedProtection(scan.Protection);
            bool effectiveKeepRelease = keepRustRelease.HasValue ? keepRustRelease.Value : scan.KeepRustRelease;

            var list = selected.Where(item => item != null).ToList();
            if (list.Count == 0)
                throw new InvalidOperationException("请至少勾选 1 个需要清理的构建产物目录。");

            var known = new HashSet<BuildArtifactEntry>(scan.Items);
            var seen = new HashSet<BuildArtifactEntry>();
            foreach (var item in list)
            {
                if (!known.Contains(item))
                    throw new InvalidOperationException("所选构建产物不属于当前扫描结果，请重新扫描。");
                if (!seen.Add(item))
                    throw new InvalidOperationException("存在重复选择的构建产物：" + item.Path);

                var block = ValidateEntryStillSafe(item, guarded, scan.Env);
                if (block != null)
                    throw new IOException(block + "：" + item.Path);
            }

            return new BuildArtifactPlan(scan, list, effectiveKeepRelease);
        }

        public static BuildArtifactDryRunResult DryRun(BuildArtifactPlan plan, CancellationToken token)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            token.ThrowIfCancellationRequested();
            var guarded = DuplicateFinder.ReadVerifiedProtection(plan.Scan.Protection);

            int eligible = 0;
            long eligibleBytes = 0;
            var details = new List<string>();
            foreach (var item in plan.Items)
            {
                token.ThrowIfCancellationRequested();
                var block = ValidateEntryStillSafe(item, guarded, plan.Scan.Env);
                if (block == null)
                {
                    eligible++;
                    eligibleBytes += item.EffectiveBytes(plan.KeepRustRelease);
                    if (plan.KeepRustRelease && item.HasRustRelease && details.Count < 100)
                        details.Add("已设置保留 target\\release（约 " + item.RustReleaseSize + "） · " + item.Path);
                }
                else if (details.Count < 100)
                {
                    details.Add(block + " · " + item.Path);
                }
            }
            return new BuildArtifactDryRunResult(plan, eligible, eligibleBytes, details);
        }

        public static BuildArtifactDeleteOutcome Execute(BuildArtifactPlan plan, CancellationToken token,
            Action<string> progress = null, CleanupAuditLog auditLog = null)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            var guarded = DuplicateFinder.ReadVerifiedProtection(plan.Scan.Protection);
            plan.Consume();

            var outcome = new BuildArtifactDeleteOutcome { FreeBefore = ReadFreeSpace(plan.Scan.DriveRoot) };

            for (int i = 0; i < plan.Items.Count; i++)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    guarded = DuplicateFinder.ReadVerifiedProtection(plan.Scan.Protection);
                    var item = plan.Items[i];
                    var block = ValidateEntryStillSafe(item, guarded, plan.Scan.Env);
                    if (block != null)
                    {
                        outcome.SkippedItems++;
                        AddDetail(outcome.Details, block + " · " + item.Path);
                        continue;
                    }

                    if (progress != null) progress("正在安全清理构建产物  " + item.Path);
                    bool preserveRelease = plan.KeepRustRelease && item.IsRustCargoTarget;
                    DeleteArtifactTree(item.Path, preserveRelease, item.IsRustCargoTarget, guarded, plan.Scan.Env, outcome, token);
                }
                catch (OperationCanceledException)
                {
                    outcome.Cancelled = true;
                    outcome.NotProcessed = plan.Items.Count - i;
                    if (i < plan.Items.Count)
                    {
                        var partial = TryMeasureRemainingSnapshot(plan.Items[i].Path, plan.Items[i].IsRustCargoTarget, guarded, plan.Scan.Env);
                        if (partial != null) outcome.RemainingItems[plan.Items[i].Path] = partial;
                    }
                    break;
                }
            }

            outcome.FreeAfter = ReadFreeSpace(plan.Scan.DriveRoot);
            if (auditLog != null)
            {
                outcome.AuditWarning = auditLog.TryAppend(new CleanupAuditEntry
                {
                    Module = "构建产物安全清理",
                    Target = plan.Scan.Root,
                    DeletedCount = outcome.DeletedItems,
                    SkippedCount = outcome.SkippedItems,
                    NotProcessedCount = outcome.NotProcessed,
                    FreedBytes = outcome.DeletedBytes,
                    Cancelled = outcome.Cancelled,
                    Details = outcome.Details
                });
            }
            return outcome;
        }

        private static string ResolveProjectRoot(string artifactParentDir, string scanRoot, Dictionary<string, bool> markerPresenceCache)
        {
            var chain = new List<string>();
            var cursor = PortableCopy.LocalPath(artifactParentDir);
            var normalizedRoot = PortableCopy.LocalPath(scanRoot);
            while (!String.IsNullOrEmpty(cursor) && PortableCopy.Within(normalizedRoot, cursor))
            {
                chain.Add(cursor);
                if (EqualsIgnoreCase(cursor, normalizedRoot)) break;
                var parent = Path.GetDirectoryName(cursor);
                if (String.IsNullOrEmpty(parent) || EqualsIgnoreCase(parent, cursor)) break;
                cursor = parent;
            }

            if (chain.Count == 0) return artifactParentDir;

            for (int i = 0; i < chain.Count; i++)
            {
                if (PlainDirectoryExists(Path.Combine(chain[i], ".git")))
                    return chain[i];
            }

            for (int i = chain.Count - 1; i >= 0; i--)
            {
                bool hasMarker;
                if (!markerPresenceCache.TryGetValue(chain[i], out hasMarker))
                {
                    hasMarker = DirectoryHasAnyProjectMarker(chain[i]);
                    markerPresenceCache[chain[i]] = hasMarker;
                }
                if (hasMarker) return chain[i];
            }

            return artifactParentDir;
        }

        private static bool DirectoryHasAnyProjectMarker(string dir)
        {
            var markers = ReadParentMarkers(dir);
            return markers != null && markers.HasAnyProjectMarker;
        }

        private static DateTime ComputeProjectSourceActivityUtc(string projectRoot, DirectoryProtection guarded,
            DuplicatePathEnvironment env, CancellationToken token)
        {
            var latest = ReadGitActivityUtc(Path.Combine(projectRoot, ".git"));
            int visitedFiles = 0;
            var stack = new Stack<string>();
            stack.Push(projectRoot);

            while (stack.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                if (visitedFiles >= MaxSourceFilesPerProject) break;
                var current = stack.Pop();
                if (!PlainDirectoryExists(current)) continue;
                if (guarded.Contains(current) || DuplicateFinder.ProtectedReason(current, env) != null) continue;

                var prefix = current.EndsWith("\\", StringComparison.Ordinal) ? current : current + "\\";
                FindData entry;
                var handle = FindFirstFileEx(@"\\?\" + prefix + "*", 1, out entry, 0, IntPtr.Zero, 2);
                if (handle == InvalidHandle && Marshal.GetLastWin32Error() == 87)
                    handle = FindFirstFileEx(@"\\?\" + prefix + "*", 1, out entry, 0, IntPtr.Zero, 0);
                if (handle == InvalidHandle) continue;

                try
                {
                    do
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.Name == "." || entry.Name == "..") continue;
                        if (entry.IsUnsafeLinkOrCloud) continue;
                        if (DuplicateFinder.IsHardcodedSensitiveName(entry.Name)) continue;

                        var entryPath = prefix + entry.Name;
                        if (entry.IsDirectory)
                        {
                            if (entry.Name.StartsWith(".", StringComparison.Ordinal) ||
                                StandardArtifactNames.Contains(entry.Name) ||
                                guarded.Contains(entryPath) ||
                                DuplicateFinder.ProtectedReason(entryPath, env) != null)
                            {
                                continue;
                            }
                            stack.Push(entryPath);
                            continue;
                        }

                        if (!IsSafeMarkerFile(entry.Attributes)) continue;
                        visitedFiles++;
                        if (IsSourceFileExtension(entry.Name))
                        {
                            var writeUtc = FileTimeUtc(entry.WriteLow, entry.WriteHigh);
                            if (writeUtc > latest) latest = writeUtc;
                        }
                        if (visitedFiles >= MaxSourceFilesPerProject) break;
                    } while (FindNextFile(handle, out entry));
                }
                finally { FindClose(handle); }
            }

            return latest;
        }

        private static bool IsSourceFileExtension(string fileName)
        {
            var ext = Path.GetExtension(fileName);
            return !String.IsNullOrEmpty(ext) && SourceExtensions.Contains(ext);
        }

        private static string ValidateEntryStillSafe(BuildArtifactEntry item, DirectoryProtection guarded, DuplicatePathEnvironment env)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.Path) || String.IsNullOrWhiteSpace(item.ProjectDir))
                return "构建产物路径无效";
            if (guarded.Contains(item.Path) || guarded.Contains(item.ProjectDir) ||
                (!String.IsNullOrEmpty(item.ProjectRoot) && guarded.Contains(item.ProjectRoot)))
                return "位于受保护的迁移或回滚目录";
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            if (ContainsGitSegment(item.Path) ||
                DuplicateFinder.ProtectedReason(item.Path, activeEnv) != null ||
                DuplicateFinder.ProtectedReason(item.ProjectDir, activeEnv) != null)
                return "位于受保护的系统、应用数据或安全禁区目录";
            if (!PlainDirectoryExists(item.Path) || !PlainDirectoryExists(item.ProjectDir))
                return "目录已不存在或包含重解析点/云盘占位符";
            try
            {
                var currentKey = CopyObject.ReadPath(item.Path, true).Key;
                if (!String.IsNullOrEmpty(item.DirectoryKey) && currentKey != item.DirectoryKey)
                    return "构建产物目录身份在扫描后已发生变化";
            }
            catch (IOException)
            {
                return "无法核实构建产物目录身份";
            }
            catch (UnauthorizedAccessException)
            {
                return "无权访问构建产物目录";
            }
            if (!VerifyParentMarker(item.ProjectDir, item.Name))
                return "父目录不再存在对应的项目特征文件";
            if (IsVirtualEnvName(item.Name) && !HasPlainPyvenvCfg(item.Path))
                return "虚拟环境目录缺少有效的 pyvenv.cfg 标识文件";
            return null;
        }

        private static ParentMarkers ReadParentMarkers(string projectDir)
        {
            var markers = new ParentMarkers();
            var prefix = projectDir.EndsWith("\\", StringComparison.Ordinal) ? projectDir : projectDir + "\\";
            FindData entry;
            var handle = FindFirstFileEx(@"\\?\" + prefix + "*", 1, out entry, 0, IntPtr.Zero, 2);
            if (handle == InvalidHandle && Marshal.GetLastWin32Error() == 87)
                handle = FindFirstFileEx(@"\\?\" + prefix + "*", 1, out entry, 0, IntPtr.Zero, 0);
            if (handle == InvalidHandle) return null;
            try
            {
                do
                {
                    if (entry.Name == "." || entry.Name == ".." || entry.IsDirectory) continue;
                    if (DuplicateFinder.IsHardcodedSensitiveName(entry.Name)) continue;
                    if (!IsSafeMarkerFile(entry.Attributes)) continue;
                    markers.Observe(entry.Name);
                } while (FindNextFile(handle, out entry));
            }
            finally { FindClose(handle); }
            return markers;
        }

        private static bool VerifyParentMarker(string projectDir, string artifactName)
        {
            var markers = ReadParentMarkers(projectDir);
            if (markers == null) return false;
            string category;
            string marker;
            return TryMatchArtifact(artifactName, markers, out category, out marker);
        }

        private static bool HasPlainPyvenvCfg(string venvDir)
        {
            var cfgPath = Path.Combine(venvDir, "pyvenv.cfg");
            FindData entry;
            var handle = FindFirstFileEx(@"\\?\" + cfgPath, 1, out entry, 0, IntPtr.Zero, 2);
            if (handle == InvalidHandle && Marshal.GetLastWin32Error() == 87)
                handle = FindFirstFileEx(@"\\?\" + cfgPath, 1, out entry, 0, IntPtr.Zero, 0);
            if (handle == InvalidHandle) return false;
            try
            {
                return !entry.IsDirectory && !entry.IsUnsafeLinkOrCloud && IsSafeMarkerFile(entry.Attributes);
            }
            finally { FindClose(handle); }
        }

        private static bool IsVirtualEnvName(string artifactName)
        {
            return EqualsIgnoreCase(artifactName, ".venv") || EqualsIgnoreCase(artifactName, "venv");
        }

        private static bool TryMatchArtifact(string artifactName, ParentMarkers markers, out string category, out string markerFile)
        {
            category = null;
            markerFile = null;
            if (String.IsNullOrEmpty(artifactName) || markers == null) return false;

            if (EqualsIgnoreCase(artifactName, "node_modules"))
            {
                if (markers.PackageJson != null)
                {
                    category = "Node.js 依赖";
                    markerFile = markers.PackageJson;
                    return true;
                }
                return false;
            }
            if (EqualsIgnoreCase(artifactName, "dist") || EqualsIgnoreCase(artifactName, ".next") || EqualsIgnoreCase(artifactName, ".nuxt"))
            {
                if (markers.PackageJson != null)
                {
                    category = "前端构建产物";
                    markerFile = markers.PackageJson;
                    return true;
                }
                return false;
            }
            if (EqualsIgnoreCase(artifactName, "target"))
            {
                if (markers.RustOrMaven != null)
                {
                    category = "Rust / Maven 构建";
                    markerFile = markers.RustOrMaven;
                    return true;
                }
                return false;
            }
            if (EqualsIgnoreCase(artifactName, "bin") || EqualsIgnoreCase(artifactName, "obj"))
            {
                if (markers.DotNetProject != null)
                {
                    category = ".NET 构建";
                    markerFile = markers.DotNetProject;
                    return true;
                }
                return false;
            }
            if (EqualsIgnoreCase(artifactName, "build") || EqualsIgnoreCase(artifactName, ".gradle"))
            {
                if (markers.GradleMarker != null)
                {
                    category = "Gradle 构建";
                    markerFile = markers.GradleMarker;
                    return true;
                }
                return false;
            }
            if (IsVirtualEnvName(artifactName))
            {
                if (markers.PythonEnvMarker != null)
                {
                    category = "Python 环境与缓存";
                    markerFile = markers.PythonEnvMarker;
                    return true;
                }
                return false;
            }
            if (EqualsIgnoreCase(artifactName, "__pycache__"))
            {
                var found = markers.PythonEnvMarker ?? markers.PythonSourceFile;
                if (found != null)
                {
                    category = "Python 环境与缓存";
                    markerFile = found;
                    return true;
                }
                return false;
            }
            return false;
        }

        private static void MeasureArtifact(string artifactPath, DateTime rootWriteUtc, bool isRustCargoTarget,
            DirectoryProtection guarded, DuplicatePathEnvironment env, BuildArtifactScanResult result, CancellationToken token,
            out long bytes, out int fileCount, out int dirCount, out bool rustReleaseExists,
            out long rustReleaseBytes, out int rustReleaseFiles, out DateTime maxWriteUtc)
        {
            long localBytes = 0;
            int localFiles = 0;
            int localDirs = 0;
            bool localReleaseExists = false;
            long localReleaseBytes = 0;
            int localReleaseFiles = 0;
            DateTime localMaxWriteUtc = rootWriteUtc;

            var releaseRoot = isRustCargoTarget ? Path.Combine(artifactPath, "release") : null;
            var stack = new Stack<string>();
            stack.Push(artifactPath);
            while (stack.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var current = stack.Pop();
                bool isRoot = EqualsIgnoreCase(current, artifactPath);
                if (!isRoot)
                {
                    if (!DirectorySafe(current, result)) continue;
                    if (guarded.Contains(current) || DuplicateFinder.ProtectedReason(current, env) != null)
                    {
                        result.SkippedProtected++;
                        continue;
                    }
                    localDirs++;
                }

                bool inRelease = releaseRoot != null && PortableCopy.Within(releaseRoot, current);
                if (inRelease) localReleaseExists = true;

                VisitDirectory(current, result, token, (entry, entryPath) =>
                {
                    if (DuplicateFinder.IsHardcodedSensitiveName(entry.Name))
                    {
                        result.SkippedProtected++;
                        return;
                    }
                    if (entry.IsDirectory)
                    {
                        if (EqualsIgnoreCase(entry.Name, ".git") ||
                            guarded.Contains(entryPath) ||
                            DuplicateFinder.ProtectedReason(entryPath, env) != null)
                        {
                            result.SkippedProtected++;
                            return;
                        }
                        stack.Push(entryPath);
                        return;
                    }

                    if ((entry.Attributes & HiddenOrSystemFileSkip) != 0) return;
                    localFiles++;
                    localBytes += entry.Length;
                    if (inRelease)
                    {
                        localReleaseFiles++;
                        localReleaseBytes += entry.Length;
                    }
                    var writeUtc = FileTimeUtc(entry.WriteLow, entry.WriteHigh);
                    if (writeUtc > localMaxWriteUtc) localMaxWriteUtc = writeUtc;
                });
            }

            bytes = localBytes;
            fileCount = localFiles;
            dirCount = localDirs;
            rustReleaseExists = localReleaseExists;
            rustReleaseBytes = localReleaseBytes;
            rustReleaseFiles = localReleaseFiles;
            maxWriteUtc = localMaxWriteUtc;
        }

        private static BuildArtifactRemainingSnapshot TryMeasureRemainingSnapshot(string rootPath, bool isRustCargoTarget,
            DirectoryProtection guarded, DuplicatePathEnvironment env)
        {
            if (String.IsNullOrWhiteSpace(rootPath) || !PlainDirectoryExists(rootPath)) return null;
            try
            {
                long bytes;
                int files;
                int dirs;
                bool hasRel;
                long relBytes;
                int relFiles;
                DateTime maxWrite;
                MeasureArtifact(rootPath, DateTime.MinValue, isRustCargoTarget, guarded, env ?? DuplicatePathEnvironment.FromSystem(),
                    new BuildArtifactScanResult(), CancellationToken.None,
                    out bytes, out files, out dirs, out hasRel, out relBytes, out relFiles, out maxWrite);
                return new BuildArtifactRemainingSnapshot
                {
                    TotalBytesRaw = bytes,
                    TotalFileCountRaw = files,
                    DirectoryCount = dirs,
                    HasRustRelease = hasRel,
                    RustReleaseBytes = relBytes,
                    RustReleaseFileCount = relFiles
                };
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static void DeleteArtifactTree(string rootPath, bool preserveRustRelease, bool isRustCargoTarget, DirectoryProtection guarded,
            DuplicatePathEnvironment env, BuildArtifactDeleteOutcome outcome, CancellationToken token)
        {
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            var stack = new Stack<DeleteDirFrame>();
            stack.Push(new DeleteDirFrame { Path = rootPath });
            bool rootDeleted = false;
            bool rootOnlyPreservedRelease = false;
            bool rootHadPreservedRelease = false;

            while (stack.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var frame = stack.Peek();
                if (!frame.Expanded)
                {
                    frame.Expanded = true;
                    if (!PlainDirectoryExists(frame.Path))
                    {
                        frame.HasSkippedChildren = true;
                        outcome.SkippedFiles++;
                        AddDetail(outcome.Details, "跳过重解析点或不可访问目录 · " + frame.Path);
                        if (stack.Count > 1) MarkParentSkipped(stack, frame);
                        stack.Pop();
                        continue;
                    }

                    var prefix = frame.Path.EndsWith("\\", StringComparison.Ordinal) ? frame.Path : frame.Path + "\\";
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
                        frame.HasSkippedChildren = true;
                        outcome.SkippedFiles++;
                        AddDetail(outcome.Details, "无法枚举目录（错误 " + last + "） · " + frame.Path);
                        continue;
                    }

                    bool isRootFrame = EqualsIgnoreCase(frame.Path, rootPath);
                    var subdirs = new List<string>();
                    try
                    {
                        do
                        {
                            token.ThrowIfCancellationRequested();
                            if (entry.Name == "." || entry.Name == "..") continue;
                            var entryPath = prefix + entry.Name;

                            if (entry.IsUnsafeLinkOrCloud)
                            {
                                frame.HasSkippedChildren = true;
                                outcome.SkippedFiles++;
                                AddDetail(outcome.Details, "安全跳过重解析点/云占位符 · " + entryPath);
                                continue;
                            }
                            if (EqualsIgnoreCase(entry.Name, ".git") ||
                                DuplicateFinder.IsHardcodedSensitiveName(entry.Name) ||
                                guarded.Contains(entryPath) ||
                                DuplicateFinder.ProtectedReason(entryPath, activeEnv) != null)
                            {
                                frame.HasSkippedChildren = true;
                                outcome.SkippedFiles++;
                                AddDetail(outcome.Details, "安全跳过受保护路径 · " + entryPath);
                                continue;
                            }
                            if (isRootFrame && preserveRustRelease && entry.IsDirectory && EqualsIgnoreCase(entry.Name, "release"))
                            {
                                frame.HasIntentionalPreserve = true;
                                rootHadPreservedRelease = true;
                                outcome.PreservedRustReleaseCount++;
                                AddDetail(outcome.Details, "已按设置保留 Rust 发布产物目录 · " + entryPath);
                                continue;
                            }

                            if (entry.IsDirectory) subdirs.Add(entryPath);
                            else frame.Files.Add(entryPath);
                        } while (FindNextFile(handle, out entry));
                        last = Marshal.GetLastWin32Error();
                        if (last != 18) frame.HasSkippedChildren = true;
                    }
                    finally { FindClose(handle); }

                    for (int i = 0; i < subdirs.Count; i++)
                        stack.Push(new DeleteDirFrame { Path = subdirs[i] });
                    continue;
                }

                for (int i = 0; i < frame.Files.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    long deletedBytes;
                    string reason;
                    if (DeletePlainFileByHandle(frame.Files[i], out deletedBytes, out reason))
                    {
                        outcome.DeletedFiles++;
                        outcome.DeletedBytes += deletedBytes;
                    }
                    else
                    {
                        frame.HasSkippedChildren = true;
                        outcome.SkippedFiles++;
                        AddDetail(outcome.Details, (reason ?? "跳过文件") + " · " + frame.Files[i]);
                    }
                }

                stack.Pop();
                if (frame.HasSkippedChildren)
                {
                    if (stack.Count > 0) stack.Peek().HasSkippedChildren = true;
                }
                else if (frame.HasIntentionalPreserve)
                {
                    if (stack.Count > 0) stack.Peek().HasIntentionalPreserve = true;
                    else rootOnlyPreservedRelease = true;
                }
                else
                {
                    token.ThrowIfCancellationRequested();
                    string dirReason;
                    if (DeleteEmptyPlainDirectoryByHandle(frame.Path, out dirReason))
                    {
                        if (stack.Count == 0) rootDeleted = true;
                        else outcome.DeletedDirectories++;
                    }
                    else
                    {
                        if (stack.Count > 0) stack.Peek().HasSkippedChildren = true;
                        AddDetail(outcome.Details, (dirReason ?? "保留目录") + " · " + frame.Path);
                    }
                }
            }

            if (rootDeleted)
            {
                outcome.DeletedItems++;
                outcome.DeletedItemPaths.Add(rootPath);
            }
            else if (rootOnlyPreservedRelease)
            {
                outcome.DeletedItems++;
                outcome.PreservedItemPaths.Add(rootPath);
                var rem = TryMeasureRemainingSnapshot(rootPath, isRustCargoTarget, guarded, activeEnv);
                if (rem != null) outcome.RemainingItems[rootPath] = rem;
                AddDetail(outcome.Details, "已清理 Rust 调试产物并完整保留 target\\release · " + rootPath);
            }
            else
            {
                outcome.SkippedItems++;
                var rem = TryMeasureRemainingSnapshot(rootPath, isRustCargoTarget, guarded, activeEnv);
                if (rem != null) outcome.RemainingItems[rootPath] = rem;
                AddDetail(outcome.Details, rootHadPreservedRelease
                    ? "部分文件或受保护项已安全跳过，已保留 target\\release 及未删目录 · " + rootPath
                    : "部分文件或受保护项已安全跳过，目录已保留 · " + rootPath);
            }
        }

        private static void MarkParentSkipped(Stack<DeleteDirFrame> stack, DeleteDirFrame top)
        {
            foreach (var item in stack)
            {
                if (!ReferenceEquals(item, top))
                {
                    item.HasSkippedChildren = true;
                    break;
                }
            }
        }

        private static bool DeletePlainFileByHandle(string path, out long bytes, out string reason)
        {
            bytes = 0;
            reason = null;
            using (var handle = CreateFile(@"\\?\" + path, ReadAttributes | DeleteAccess, 0,
                IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    reason = Reason(Marshal.GetLastWin32Error());
                    return false;
                }
                ByHandle data;
                if (!GetFileInformationByHandle(handle, out data))
                {
                    reason = "无法核实文件属性";
                    return false;
                }
                if ((data.Attributes & (DirectoryAttribute | LinkOrCloudAttributes | HiddenOrSystemFileSkip)) != 0)
                {
                    reason = "存在重解析点、云占位符或系统属性，已安全跳过";
                    return false;
                }
                if (data.Links != 1)
                {
                    reason = "存在多处硬链接，安全保留";
                    return false;
                }
                if (!MatchesExactFinalPath(handle, path))
                {
                    reason = "句柄最终路径与目标不一致，已跳过";
                    return false;
                }

                bytes = ((long)data.SizeHigh << 32) | data.SizeLow;
                if (!DeleteByHandleDisposition(handle, data.Attributes))
                {
                    reason = Reason(Marshal.GetLastWin32Error());
                    return false;
                }
                return true;
            }
        }

        private static bool DeleteEmptyPlainDirectoryByHandle(string path, out string reason)
        {
            reason = null;
            using (var handle = CreateFile(@"\\?\" + path, ReadAttributes | DeleteAccess, 0,
                IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    reason = Reason(Marshal.GetLastWin32Error());
                    return false;
                }
                ByHandle data;
                if (!GetFileInformationByHandle(handle, out data) ||
                    (data.Attributes & DirectoryAttribute) == 0 ||
                    (data.Attributes & LinkOrCloudAttributes) != 0)
                {
                    reason = "目录存在重解析点或属性异常，已保留";
                    return false;
                }
                if (!MatchesExactFinalPath(handle, path))
                {
                    reason = "目录句柄最终路径与目标不一致，已保留";
                    return false;
                }
                if (!DeleteByHandleDisposition(handle, data.Attributes))
                {
                    reason = Reason(Marshal.GetLastWin32Error());
                    return false;
                }
                return true;
            }
        }

        private static bool DeleteByHandleDisposition(SafeFileHandle handle, uint attrs)
        {
            if ((attrs & ReadOnlyAttribute) != 0)
            {
                uint disposition = 0x11;
                return SetDispositionEx(handle, 21, ref disposition, 4);
            }
            byte remove = 1;
            return SetDisposition(handle, 4, ref remove, 1);
        }

        private static bool MatchesExactFinalPath(SafeFileHandle handle, string path)
        {
            var name = new StringBuilder(512);
            uint length = GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            if (length >= name.Capacity && length <= 32768)
            {
                name.EnsureCapacity((int)length + 1);
                length = GetFinalPathNameByHandle(handle, name, name.Capacity, 0);
            }
            return length != 0 && length < name.Capacity &&
                name.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase);
        }

        private static DateTime ReadGitActivityUtc(string gitDirPath)
        {
            DateTime latest = DateTime.MinValue;
            if (!PlainDirectoryExists(gitDirPath)) return latest;
            foreach (var name in new[] { "HEAD", "index" })
            {
                var candidate = Path.Combine(gitDirPath, name);
                FindData entry;
                var handle = FindFirstFileEx(@"\\?\" + candidate, 1, out entry, 0, IntPtr.Zero, 2);
                if (handle == InvalidHandle && Marshal.GetLastWin32Error() == 87)
                    handle = FindFirstFileEx(@"\\?\" + candidate, 1, out entry, 0, IntPtr.Zero, 0);
                if (handle == InvalidHandle) continue;
                try
                {
                    if (!entry.IsDirectory && IsSafeMarkerFile(entry.Attributes))
                    {
                        var writeUtc = FileTimeUtc(entry.WriteLow, entry.WriteHigh);
                        if (writeUtc > latest) latest = writeUtc;
                    }
                }
                finally { FindClose(handle); }
            }
            return latest;
        }

        private static DateTime SafeDirectoryWriteUtc(string path)
        {
            var trimmed = path.TrimEnd('\\');
            if (trimmed.Length <= 3) return DateTime.MinValue;
            FindData entry;
            var handle = FindFirstFileEx(@"\\?\" + trimmed, 1, out entry, 0, IntPtr.Zero, 2);
            if (handle == InvalidHandle && Marshal.GetLastWin32Error() == 87)
                handle = FindFirstFileEx(@"\\?\" + trimmed, 1, out entry, 0, IntPtr.Zero, 0);
            if (handle == InvalidHandle) return DateTime.MinValue;
            try
            {
                return entry.IsDirectory && !entry.IsUnsafeLinkOrCloud ? FileTimeUtc(entry.WriteLow, entry.WriteHigh) : DateTime.MinValue;
            }
            finally { FindClose(handle); }
        }

        private static string LeafName(string path)
        {
            if (String.IsNullOrEmpty(path)) return "";
            var trimmed = path.TrimEnd('\\');
            var name = Path.GetFileName(trimmed);
            return String.IsNullOrEmpty(name) ? trimmed : name;
        }

        private static string MakeRelativePath(string rootDir, string childPath)
        {
            if (String.IsNullOrEmpty(rootDir) || String.IsNullOrEmpty(childPath)) return childPath ?? "";
            var normalizedRoot = rootDir.TrimEnd('\\');
            if (childPath.StartsWith(normalizedRoot + "\\", StringComparison.OrdinalIgnoreCase))
                return childPath.Substring(normalizedRoot.Length + 1);
            return LeafName(childPath);
        }

        private static bool ContainsGitSegment(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return false;
            var parts = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
                if (EqualsIgnoreCase(parts[i], ".git")) return true;
            return false;
        }

        private static bool IsSafeMarkerFile(uint attrs)
        {
            return (attrs & (DirectoryAttribute | LinkOrCloudAttributes | HiddenOrSystemFileSkip)) == 0;
        }

        private static bool PlainDirectoryExists(string path)
        {
            uint attrs = GetFileAttributes(@"\\?\" + path);
            if (attrs == InvalidAttributes) return false;
            if ((attrs & LinkOrCloudAttributes) != 0) return false;
            return (attrs & DirectoryAttribute) != 0;
        }

        private static bool DirectorySafe(string path, BuildArtifactScanResult result)
        {
            uint attrs = GetFileAttributes(@"\\?\" + path);
            if (attrs == InvalidAttributes)
            {
                result.SkippedErrors++;
                return false;
            }
            if ((attrs & LinkOrCloudAttributes) != 0)
            {
                result.SkippedLinksOrCloud++;
                return false;
            }
            return (attrs & DirectoryAttribute) != 0;
        }

        private static void VisitDirectory(string folder, BuildArtifactScanResult result, CancellationToken token, Action<FindData, string> yieldEntry)
        {
            var prefix = folder.EndsWith("\\", StringComparison.Ordinal) ? folder : folder + "\\";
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

        private static void AddDetail(List<string> details, string text)
        {
            if (details != null && details.Count < 200) details.Add(text);
        }

        private static string Reason(int error)
        {
            if (error == 2 || error == 3) return "目标已不存在";
            if (error == 32 || error == 33) return "文件或目录正被占用";
            if (error == 5 || error == 1314) return "权限不足或文件受保护";
            if (error == 145) return "目录仍有跳过或受保护项，已保留";
            return "Windows 跳过（错误 " + error + "）";
        }

        private static long? ReadFreeSpace(string driveRoot)
        {
            if (String.IsNullOrWhiteSpace(driveRoot)) return null;
            try { return new DriveInfo(driveRoot).TotalFreeSpace; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static bool EqualsIgnoreCase(string left, string right)
        {
            return String.Equals(left, right, StringComparison.OrdinalIgnoreCase);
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

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandle
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileEx(string path, int level, out FindData data, int operation, IntPtr filter, int flags);
        [DllImport("kernel32.dll", EntryPoint = "FindNextFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFile(IntPtr handle, out FindData data);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr handle);
        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandle data);
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int capacity, uint flags);
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        private static extern bool SetDisposition(SafeFileHandle file, int infoClass, ref byte info, uint size);
        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        private static extern bool SetDispositionEx(SafeFileHandle file, int infoClass, ref uint info, uint size);
    }
}
