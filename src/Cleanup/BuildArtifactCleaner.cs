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
        public bool HasGitRepo { get; set; }
        public bool RequiresManualReview { get; set; }
        public string ManualReviewNotice { get; set; }
        public string BlockReason { get; set; }
        public bool Selected { get; set; }
        internal string DirectoryKey { get; set; }

        public bool CanDelete { get { return String.IsNullOrEmpty(BlockReason); } }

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
            get { return ProjectLastActiveUtc == DateTime.MinValue ? "未知" : ProjectLastActiveUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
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

        public decimal TotalBytes { get { return Artifacts.Where(item => item.CanDelete).Sum(item => (decimal)item.Bytes); } }
        public long TotalFileCount { get { return Artifacts.Where(item => item.CanDelete).Sum(item => (long)item.FileCount); } }
        public int CleanableItemCount { get { return Artifacts.Count(item => item.CanDelete); } }
        public string TotalSize { get { return Units.TotalSize(TotalBytes); } }
        public int SelectedCount { get { return Artifacts.Count(item => item.Selected); } }
        public string LastActiveText
        {
            get { return ProjectLastActiveUtc == DateTime.MinValue ? "未知" : ProjectLastActiveUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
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

        public decimal TotalBytes { get { return Items.Where(item => item.CanDelete).Sum(item => (decimal)item.Bytes); } }
        public int CleanableItemCount { get { return Items.Count(item => item.CanDelete); } }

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

    internal sealed class LockedArtifactFile
    {
        public string Path;
        public string RelativePath;
        public FileIdentity Identity;
        public bool Excluded;
        public bool EligibleAtDryRun = true;
        internal LockedArtifactItem MarkerOwner;
        public bool Active
        {
            get
            {
                if (Excluded || !EligibleAtDryRun) return false;
                return MarkerOwner == null || (MarkerOwner.SkippedAtPrepare == 0 &&
                    MarkerOwner.Files.All(f => !f.Excluded && f.EligibleAtDryRun));
            }
        }
        public string SizeDisplay { get { return Units.Size(Identity.Bytes); } }
    }

    internal sealed class LockedArtifactItem
    {
        public BuildArtifactEntry Entry;
        public bool PreserveRustRelease;
        public CopyObject ProjectDirStamp;
        public readonly List<LockedArtifactFile> Files = new List<LockedArtifactFile>();
        public readonly Dictionary<string, CopyObject> Markers = new Dictionary<string, CopyObject>();
        public readonly Dictionary<string, string> DirectoryKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> DirectoriesBottomUp = new List<string>();
        public readonly List<string> PreservedReleaseDirs = new List<string>();
        public readonly HashSet<string> PreservedAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public int SkippedAtPrepare;
        public bool EligibleAtDryRun = true;
        public bool EmptyOnly
        {
            get { return EligibleAtDryRun && Files.Count == 0 && SkippedAtPrepare == 0 &&
                PreservedReleaseDirs.Count == 0 && DirectoriesBottomUp.Count > 0; }
        }
        public bool Actionable { get { return EmptyOnly || (EligibleAtDryRun && Files.Any(f => f.Active)); } }
        public readonly List<string> PrepareNotes = new List<string>();
    }

    internal sealed class BuildArtifactPlan
    {
        private const int Ready = 0, Consumed = 1, Reviewing = 2, Interrupted = 3;
        private int state;
        private readonly List<LockedArtifactFile> sortedLockedFiles;
        public readonly BuildArtifactScanResult Scan;
        public readonly IReadOnlyList<BuildArtifactEntry> Items;
        internal readonly IReadOnlyList<LockedArtifactItem> LockedItems;
        public readonly bool KeepRustRelease;
        public readonly int LockedFileCount;
        public readonly long Bytes;

        public int ActiveLockedFileCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < sortedLockedFiles.Count; i++)
                {
                    if (sortedLockedFiles[i].Active) count++;
                }
                return count;
            }
        }

        public long ActiveLockedBytes
        {
            get
            {
                long total = 0;
                for (int i = 0; i < sortedLockedFiles.Count; i++)
                {
                    if (sortedLockedFiles[i].Active) total += sortedLockedFiles[i].Identity.Bytes;
                }
                return total;
            }
        }

        public int ExcludedLockedFileCount
        {
            get { return sortedLockedFiles.Count(f => f.Excluded); }
        }

        public string[] EmptyDirectories
        {
            get { return LockedItems.Where(i => i.EmptyOnly).SelectMany(i => i.DirectoriesBottomUp).ToArray(); }
        }
        public string EmptySummary
        {
            get
            {
                var paths = EmptyDirectories;
                return paths.Length == 0 ? "" : "待删空目录 " + paths.Length + " 个：" + Environment.NewLine +
                    String.Join(Environment.NewLine, paths);
            }
        }

        public bool HasAnyActionableItem
        {
            get
            {
                for (int i = 0; i < LockedItems.Count; i++)
                {
                    var item = LockedItems[i];
                    if (item.Actionable)
                        return true;
                }
                return false;
            }
        }

        internal BuildArtifactPlan(BuildArtifactScanResult scan, List<LockedArtifactItem> lockedItems, bool keepRustRelease)
        {
            Scan = scan;
            KeepRustRelease = keepRustRelease;
            LockedItems = new List<LockedArtifactItem>(lockedItems).AsReadOnly();
            Items = lockedItems.Select(x => x.Entry).ToList().AsReadOnly();
            var rootPrefix = (scan != null && !String.IsNullOrEmpty(scan.Root))
                ? scan.Root.TrimEnd('\\') + "\\"
                : null;
            long total = 0;
            int fileCount = 0;
            for (int i = 0; i < lockedItems.Count; i++)
            {
                if (lockedItems[i].Files.Count > Int32.MaxValue - fileCount) throw new IOException("构建产物清单过大，请缩小范围。");
                fileCount += lockedItems[i].Files.Count;
            }

            sortedLockedFiles = new List<LockedArtifactFile>(fileCount);
            for (int i = 0; i < lockedItems.Count; i++)
            {
                var files = lockedItems[i].Files;
                for (int j = 0; j < files.Count; j++)
                {
                    var f = files[j];
                    f.RelativePath = (rootPrefix != null && f.Path != null && f.Path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        ? f.Path.Substring(rootPrefix.Length)
                        : f.Path;
                    sortedLockedFiles.Add(f);
                    if (f.Identity.Bytes < 0 || f.Identity.Bytes > Int64.MaxValue - total)
                        throw new IOException("构建产物大小超出可核实范围，请缩小选择。");
                    total += f.Identity.Bytes;
                }
            }

            sortedLockedFiles.Sort((a, b) =>
            {
                int byBytes = b.Identity.Bytes.CompareTo(a.Identity.Bytes);
                if (byBytes != 0) return byBytes;
                return String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });

            LockedFileCount = fileCount;
            Bytes = total;
        }

        internal void BeginReview()
        {
            int prior = Volatile.Read(ref state);
            if ((prior != Ready && prior != Interrupted) ||
                Interlocked.CompareExchange(ref state, Reviewing, prior) != prior)
                throw new InvalidOperationException("此计划正在预演或已经执行，请重新预览。");
        }

        internal void EndReview(bool completed)
        {
            if (!completed)
            {
                foreach (var item in LockedItems)
                {
                    item.EligibleAtDryRun = false;
                    foreach (var file in item.Files) file.EligibleAtDryRun = false;
                }
            }
            Volatile.Write(ref state, completed ? Ready : Interrupted);
        }

        public void Consume()
        {
            if (Interlocked.CompareExchange(ref state, Consumed, Ready) != Ready)
                throw new InvalidOperationException("此构建产物清理计划已使用或预演未完成，请重新预览或扫描。");
        }

        public IReadOnlyList<LockedArtifactFile> SearchLockedFiles(string query, int limit, out int totalMatched)
        {
            var trimmed = query == null ? "" : query.Trim();
            bool hasQuery = !String.IsNullOrEmpty(trimmed);
            var matched = new List<LockedArtifactFile>(limit > 0 ? Math.Min(limit, sortedLockedFiles.Count) : 0);
            int total = 0;
            for (int i = 0; i < sortedLockedFiles.Count; i++)
            {
                var f = sortedLockedFiles[i];
                if (hasQuery)
                {
                    bool hitRel = f.RelativePath != null && f.RelativePath.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool hitFull = !hitRel && f.Path != null && f.Path.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!hitRel && !hitFull) continue;
                }
                total++;
                if (limit > 0 && matched.Count < limit)
                    matched.Add(f);
            }
            totalMatched = total;
            return matched.AsReadOnly();
        }

        public IReadOnlyList<string> LockedFilePreviewLines(int maxItems, out int extraCount)
        {
            int totalMatched;
            var hits = SearchLockedFiles(null, maxItems, out totalMatched);
            var lines = new List<string>(hits.Count);
            for (int i = 0; i < hits.Count; i++)
                lines.Add(hits[i].SizeDisplay + "  ·  " + hits[i].RelativePath);
            extraCount = Math.Max(0, totalMatched - lines.Count);
            return lines.AsReadOnly();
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
        public int NotProcessedFiles;
        public int NotProcessedDirectories;
        public int DeletedFiles;
        public int SkippedFiles;
        public int DeletedDirectories;
        public int PreservedRustReleaseCount;
        public bool Cancelled;
        public string Failure;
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

        private const int MaxScannedFilesPerProject = 200000;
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

        private static readonly HashSet<string> ExcludedRustTargetLevel1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "debug", "release", "doc", "package", "tmp"
        };

        private static readonly HashSet<string> GenericArtifactNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dist", "build", "bin", "obj"
        };

        public static bool IsAutoSelectable(BuildArtifactEntry entry)
        {
            return entry != null && entry.CanDelete && !entry.RequiresManualReview;
        }

        public static void ApplyDefaultSelection(IEnumerable<BuildArtifactEntry> allItems, IEnumerable<BuildArtifactEntry> visibleItems)
        {
            if (allItems == null) return;
            var visibleSet = new HashSet<BuildArtifactEntry>(
                (visibleItems ?? new BuildArtifactEntry[0]).Where(IsAutoSelectable));
            foreach (var item in allItems)
            {
                if (item != null) item.Selected = visibleSet.Contains(item);
            }
        }

        internal sealed class ParentMarkers
        {
            public string PackageJson;
            public string CargoToml;
            public string PomXml;
            public string DotNetProject;
            public string GradleMarker;
            public string PythonEnvMarker;
            public string PythonSourceFile;
            public bool HasUnverifiedCargoToml;
            public bool EnumerationIncomplete;

            public bool HasCargoToml { get { return CargoToml != null; } }
            public bool HasPomXml { get { return PomXml != null; } }
            public bool IsPotentialRustProject { get { return HasCargoToml || HasUnverifiedCargoToml || EnumerationIncomplete; } }

            public bool HasAnyProjectMarker
            {
                get
                {
                    return PackageJson != null || CargoToml != null || PomXml != null || DotNetProject != null ||
                        GradleMarker != null || PythonEnvMarker != null;
                }
            }

            public void Observe(string fileName)
            {
                if (String.IsNullOrEmpty(fileName)) return;
                if (PackageJson == null && EqualsIgnoreCase(fileName, "package.json"))
                    PackageJson = fileName;
                if (CargoToml == null && EqualsIgnoreCase(fileName, "Cargo.toml"))
                    CargoToml = fileName;
                if (PomXml == null && EqualsIgnoreCase(fileName, "pom.xml"))
                    PomXml = fileName;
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

        private sealed class SnapshotDirFrame
        {
            public string Path;
            public bool Expanded;
        }

        private sealed class FolderFrame
        {
            public string Path;
            public DateTime WriteUtc;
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
            var guarded = DirectoryProtection.ReadVerified(protection);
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
            var gitIndexCache = new Dictionary<string, GitIndexSnapshot>(StringComparer.OrdinalIgnoreCase);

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
                bool hasGitEntryHere = false;

                bool dirEnumComplete = VisitDirectory(folder, result, token, (entry, entryPath) =>
                {
                    if (DuplicateFinder.IsHardcodedSensitiveName(entry.Name))
                    {
                        result.SkippedProtected++;
                        return;
                    }
                    var writeUtc = FileTimeUtc(entry.WriteLow, entry.WriteHigh);
                    if (EqualsIgnoreCase(entry.Name, ".git"))
                    {
                        hasGitEntryHere = true;
                        return;
                    }
                    if (entry.IsDirectory)
                    {
                        if (guarded.Contains(entryPath) || DuplicateFinder.ProtectedReason(entryPath, activeEnv) != null)
                        {
                            result.SkippedProtected++;
                            return;
                        }
                        subdirs.Add(new SubdirCandidate { Name = entry.Name, Path = entryPath, WriteUtc = writeUtc });
                        return;
                    }

                    if (!IsSafeMarkerFile(entry.Attributes))
                    {
                        if (EqualsIgnoreCase(entry.Name, "Cargo.toml"))
                            markers.HasUnverifiedCargoToml = true;
                        return;
                    }
                    if (writeUtc > parentTopWriteUtc) parentTopWriteUtc = writeUtc;
                    markers.Observe(entry.Name);
                }, (unsafeEntry, unsafePath) =>
                {
                    if (!unsafeEntry.IsDirectory && EqualsIgnoreCase(unsafeEntry.Name, "Cargo.toml"))
                        markers.HasUnverifiedCargoToml = true;
                });
                if (!dirEnumComplete)
                    markers.EnumerationIncomplete = true;

                markerPresenceCache[folder] = markers.HasAnyProjectMarker;

                if (hasGitEntryHere)
                {
                    var gitActive = ReadGitActivityUtc(folder);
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
                        bool isRustTarget = EqualsIgnoreCase(sub.Name, "target") && markers.IsPotentialRustProject;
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

                        string gitTraversalError;
                        var repoRoots = GitIndexReader.FindAllEnclosingRepoRoots(folder, out gitTraversalError);
                        bool hasGitRepo = repoRoots.Count > 0;
                        var gitBlock = gitTraversalError;
                        if (gitBlock == null)
                        {
                            for (int r = 0; r < repoRoots.Count; r++)
                            {
                                gitBlock = CheckGitBlockForRepo(repoRoots[r], sub.Path, gitIndexCache);
                                if (gitBlock != null) break;
                            }
                        }
                        bool requiresManualReview = GenericArtifactNames.Contains(sub.Name);
                        string manualNotice = !requiresManualReview ? null : (hasGitRepo
                            ? "通用构建目录，请预演核对文件清单确认不含未提交手写文件"
                            : "非 Git 项目通用目录，请预演核对文件清单确认不含手写文件");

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
                            HasGitRepo = hasGitRepo,
                            RequiresManualReview = requiresManualReview,
                            ManualReviewNotice = manualNotice,
                            BlockReason = gitBlock,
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
            if (entry.ProjectLastActiveUtc == DateTime.MinValue || entry.ProjectLastActiveUtc >= referenceUtc) return false;
            return (referenceUtc - entry.ProjectLastActiveUtc).Days >= minStaleDays;
        }

        public static int StaleDays(BuildArtifactEntry entry, DateTime referenceUtc)
        {
            if (entry == null || entry.ProjectLastActiveUtc == DateTime.MinValue) return 0;
            var days = (int)(referenceUtc - entry.ProjectLastActiveUtc).TotalDays;
            return days > 0 ? days : 0;
        }

        public static BuildArtifactPlan Prepare(BuildArtifactScanResult scan, IEnumerable<BuildArtifactEntry> selected,
            bool? keepRustRelease = null, CancellationToken token = default(CancellationToken))
        {
            if (scan == null) throw new ArgumentNullException("scan");
            if (selected == null) throw new ArgumentNullException("selected");
            token.ThrowIfCancellationRequested();
            var guarded = DirectoryProtection.ReadVerified(scan.Protection);
            bool effectiveKeepRelease = keepRustRelease.HasValue ? keepRustRelease.Value : scan.KeepRustRelease;

            var list = selected.Where(item => item != null).ToList();
            if (list.Count == 0)
                throw new InvalidOperationException("请至少勾选 1 个需要清理的构建产物目录。");

            var known = new HashSet<BuildArtifactEntry>(scan.Items);
            var seen = new HashSet<BuildArtifactEntry>();
            var gitCache = new Dictionary<string, GitIndexSnapshot>(StringComparer.OrdinalIgnoreCase);
            var lockedItems = new List<LockedArtifactItem>(list.Count);
            foreach (var item in list)
            {
                token.ThrowIfCancellationRequested();
                if (!known.Contains(item))
                    throw new InvalidOperationException("所选构建产物不属于当前扫描结果，请重新扫描。");
                if (!seen.Add(item))
                    throw new InvalidOperationException("存在重复选择的构建产物：" + item.Path);

                var block = ValidateEntryStillSafe(item, guarded, scan.Env, gitCache);
                if (block != null)
                    throw new IOException(block + "：" + item.Path);

                bool preserveRelease = effectiveKeepRelease && item.IsRustCargoTarget;
                lockedItems.Add(SnapshotArtifactTree(item, preserveRelease, guarded, scan.Env, token));
            }

            return new BuildArtifactPlan(scan, lockedItems, effectiveKeepRelease);
        }

        public static BuildArtifactDryRunResult DryRun(BuildArtifactPlan plan, CancellationToken token)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            token.ThrowIfCancellationRequested();
            var guarded = DirectoryProtection.ReadVerified(plan.Scan.Protection);
            plan.BeginReview();
            bool completed = false;
            try
            {
                var result = ReviewLockedItems(plan, token, guarded);
                token.ThrowIfCancellationRequested();
                completed = true;
                return result;
            }
            finally { plan.EndReview(completed); }
        }

        private static BuildArtifactDryRunResult ReviewLockedItems(BuildArtifactPlan plan, CancellationToken token,
            DirectoryProtection guarded)
        {
            var gitCache = new Dictionary<string, GitIndexSnapshot>(StringComparer.OrdinalIgnoreCase);

            int eligible = 0;
            long eligibleBytes = 0;
            var details = new List<string>();
            foreach (var locked in plan.LockedItems)
            {
                token.ThrowIfCancellationRequested();
                var item = locked.Entry;
                var block = ValidateEntryStillSafe(item, guarded, plan.Scan.Env, gitCache);
                foreach (var note in locked.PrepareNotes.Take(100 - details.Count)) details.Add(note);
                if (block == null && locked.Files.Count != 0 && !locked.Files.Any(f => f.MarkerOwner != null))
                {
                    foreach (var dir in locked.DirectoriesBottomUp)
                    {
                        token.ThrowIfCancellationRequested();
                        if (DirectoryStreamsSafe(dir)) continue;
                        block = "目录含附加数据流或无法核实，已保留";
                        break;
                    }
                }
                if (block == null && locked.Files.Count == 0 && HasUnplannedEntries(locked, guarded, token))
                    block = "目录内容、保护状态或数据流已变化，请重新扫描";
                locked.EligibleAtDryRun = block == null;
                foreach (var f in locked.Files) f.EligibleAtDryRun = block == null;
                if (block == null)
                {
                    int changedFiles = 0;
                    for (int i = 0; i < locked.Files.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var file = locked.Files[i];
                        var reason = guarded.Contains(file.Path) ? "迁移或回滚目录受保护" :
                            CheckAncestors(locked, Path.GetDirectoryName(file.Path)) ??
                            FileIdentity.VerifyArtifactUnchanged(file.Path, file.Identity);
                        if (reason == null && file.MarkerOwner != null && HasUnplannedEntries(locked, guarded, token))
                            reason = "虚拟环境出现未预演的内容，保留标识";
                        file.EligibleAtDryRun = reason == null;
                        if (reason != null)
                        {
                            changedFiles++;
                            if (details.Count < 100)
                                details.Add(reason + " · " + file.Path);
                        }
                    }

                    if (locked.Actionable) eligible++;
                    eligibleBytes += locked.Files.Where(f => f.Active).Sum(f => f.Identity.Bytes);
                    if (locked.PreserveRustRelease && locked.PreservedReleaseDirs.Count > 0 && details.Count < 100)
                        details.Add("已设置保留 Rust release（" + locked.PreservedReleaseDirs.Count + " 处，约 " + item.RustReleaseSize + "） · " + item.Path);
                    if (changedFiles > 0 && details.Count < 100)
                        details.Add("预览后有 " + changedFiles + " 个已锁定文件发生变化，执行时将跳过 · " + item.Path);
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
            var guarded = DirectoryProtection.ReadVerified(plan.Scan.Protection);
            plan.Consume();

            var outcome = new BuildArtifactDeleteOutcome { FreeBefore = ReadFreeSpace(plan.Scan.DriveRoot) };

            int i = 0;
            ArtifactItemProgress itemProgress = null;
            try
            {
                for (; i < plan.LockedItems.Count; i++)
                {
                    itemProgress = new ArtifactItemProgress();
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        guarded = DirectoryProtection.ReadVerified(plan.Scan.Protection);
                        var locked = plan.LockedItems[i];
                        var item = locked.Entry;
                        if (!locked.Actionable)
                        {
                            outcome.SkippedItems++;
                            var remExcluded = TryMeasureRemainingSnapshot(item.Path, item.IsRustCargoTarget, guarded, plan.Scan.Env);
                            if (remExcluded != null) outcome.RemainingItems[item.Path] = remExcluded;
                            AddDetail(outcome.Details, "没有可执行的文件或空目录，已跳过 · " + item.Path);
                            continue;
                        }
                        var gitCache = new Dictionary<string, GitIndexSnapshot>(StringComparer.OrdinalIgnoreCase);
                        var block = ValidateEntryStillSafe(item, guarded, plan.Scan.Env, gitCache);
                        if (block != null)
                        {
                            outcome.SkippedItems++;
                            AddDetail(outcome.Details, block + " · " + item.Path);
                            continue;
                        }

                        if (progress != null) progress("正在安全清理构建产物  " + item.Path);
                        token.ThrowIfCancellationRequested();
                        // A callback may have changed the project, Git index or migration records.
                        guarded = DirectoryProtection.ReadVerified(plan.Scan.Protection);
                        var revision = GitRevision(item.ProjectDir);
                        block = ValidateEntryStillSafe(item, guarded, plan.Scan.Env, null);
                        if (revision == null || block != null)
                        {
                            outcome.SkippedItems++;
                            AddDetail(outcome.Details, (block ?? "无法核实 Git 索引") + " · " + item.Path);
                            continue;
                        }
                        DeleteLockedArtifactItem(locked, guarded, plan.Scan, revision, outcome, itemProgress, token);
                    }
                    catch (OperationCanceledException)
                    {
                        outcome.Cancelled = true;
                        outcome.NotProcessed = plan.LockedItems.Count - i;
                        int remFiles;
                        int remDirs;
                        ComputeRemainingUnprocessed(plan.LockedItems, i, itemProgress, out remFiles, out remDirs);
                        outcome.NotProcessedFiles = remFiles;
                        outcome.NotProcessedDirectories = remDirs;
                        if (i < plan.LockedItems.Count)
                        {
                            var cancelledItem = plan.LockedItems[i].Entry;
                            var partial = TryMeasureRemainingSnapshot(cancelledItem.Path, cancelledItem.IsRustCargoTarget, guarded, plan.Scan.Env);
                            if (partial != null) outcome.RemainingItems[cancelledItem.Path] = partial;
                        }
                        break;
                    }
                }
            }
            catch (IOException error)
            {
                outcome.Failure = error.Message;
            }
            catch (UnauthorizedAccessException error)
            {
                outcome.Failure = error.Message;
            }
            finally
            {
                if (outcome.Failure != null)
                {
                    outcome.NotProcessed = plan.LockedItems.Count - i;
                    int remFiles;
                    int remDirs;
                    ComputeRemainingUnprocessed(plan.LockedItems, i, itemProgress, out remFiles, out remDirs);
                    outcome.NotProcessedFiles = remFiles;
                    outcome.NotProcessedDirectories = remDirs;
                    outcome.Details.Insert(0, "已停止：" + outcome.Failure);
                    if (i < plan.LockedItems.Count)
                    {
                        var item = plan.LockedItems[i].Entry;
                        var rem = TryMeasureRemainingSnapshot(item.Path, item.IsRustCargoTarget, guarded, plan.Scan.Env);
                        if (rem != null) outcome.RemainingItems[item.Path] = rem;
                    }
                }
                outcome.FreeAfter = ReadFreeSpace(plan.Scan.DriveRoot);
                if (auditLog != null)
                {
                    outcome.AuditWarning = auditLog.TryAppend(new CleanupAuditEntry
                    {
                        Module = "构建产物安全清理",
                        Target = plan.Scan.Root,
                        DeletedCount = outcome.DeletedFiles,
                        DeletedDirectoryCount = outcome.DeletedDirectories + outcome.DeletedItemPaths.Count,
                        DeletedItemCount = outcome.DeletedItems,
                        SkippedCount = outcome.SkippedItems,
                        NotProcessedCount = outcome.NotProcessedFiles,
                        NotProcessedDirectoryCount = outcome.NotProcessedDirectories,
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
                if (GitIndexReader.HasPlainGitEntry(chain[i]))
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
            var latest = ReadGitActivityUtc(projectRoot);
            int scannedFiles = 0;
            int sourceFiles = 0;
            var queue = new Queue<string>();
            queue.Enqueue(projectRoot);

            while (queue.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                if (scannedFiles >= MaxScannedFilesPerProject || sourceFiles >= MaxSourceFilesPerProject) break;
                var current = queue.Dequeue();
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
                            queue.Enqueue(entryPath);
                            continue;
                        }

                        if (!IsSafeMarkerFile(entry.Attributes)) continue;
                        scannedFiles++;
                        if (IsSourceFileExtension(entry.Name))
                        {
                            sourceFiles++;
                            var writeUtc = FileTimeUtc(entry.WriteLow, entry.WriteHigh);
                            if (writeUtc > latest) latest = writeUtc;
                        }
                        if (scannedFiles >= MaxScannedFilesPerProject || sourceFiles >= MaxSourceFilesPerProject) break;
                    } while (FindNextFile(handle, out entry));
                }
                finally { FindClose(handle); }
            }

            return latest;
        }

        private static string CheckGitBlockForArtifact(string projectDir, string artifactPath, Dictionary<string, GitIndexSnapshot> gitCache)
        {
            string traversalError;
            var repoRoots = GitIndexReader.FindAllEnclosingRepoRoots(projectDir, out traversalError);
            if (!String.IsNullOrEmpty(traversalError)) return traversalError;
            for (int i = 0; i < repoRoots.Count; i++)
            {
                var block = CheckGitBlockForRepo(repoRoots[i], artifactPath, gitCache);
                if (block != null) return block;
            }
            return null;
        }

        private static string CheckGitBlockForRepo(string repoRoot, string artifactPath, Dictionary<string, GitIndexSnapshot> gitCache)
        {
            if (String.IsNullOrEmpty(repoRoot)) return null;

            GitIndexSnapshot snapshot;
            if (gitCache == null || !gitCache.TryGetValue(repoRoot, out snapshot))
            {
                snapshot = GitIndexReader.ReadForRepo(repoRoot);
                if (gitCache != null) gitCache[repoRoot] = snapshot;
            }
            if (snapshot == null || !snapshot.HasGit) return "无法再确认已发现的 Git 仓库，已禁止删除";
            return snapshot.CheckArtifactBlock(artifactPath);
        }

        private static bool IsSourceFileExtension(string fileName)
        {
            var ext = Path.GetExtension(fileName);
            return !String.IsNullOrEmpty(ext) && SourceExtensions.Contains(ext);
        }

        private static string ValidateEntryStillSafe(BuildArtifactEntry item, DirectoryProtection guarded,
            DuplicatePathEnvironment env, Dictionary<string, GitIndexSnapshot> gitCache)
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
            string gitTraversalError;
            var repoRoots = GitIndexReader.FindAllEnclosingRepoRoots(item.ProjectDir, out gitTraversalError);
            if (!String.IsNullOrEmpty(gitTraversalError))
                return gitTraversalError;
            if (item.HasGitRepo && repoRoots.Count == 0)
                return "无法再定位原 Git 仓库";
            var markerBlock = VerifyParentMarkerUnchanged(item);
            if (markerBlock != null)
                return markerBlock;
            if (IsVirtualEnvName(item.Name) && !HasPlainPyvenvCfg(item.Path))
                return "虚拟环境目录缺少有效的 pyvenv.cfg 标识文件";
            for (int i = 0; i < repoRoots.Count; i++)
            {
                var gitBlock = CheckGitBlockForRepo(repoRoots[i], item.Path, gitCache);
                if (gitBlock != null)
                    return gitBlock;
            }
            return null;
        }

        internal static Func<string, ParentMarkers> TestParentMarkerReader { get; set; }

        private static ParentMarkers ReadParentMarkers(string projectDir)
        {
            if (TestParentMarkerReader != null)
                return TestParentMarkerReader(projectDir);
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
                    if (EqualsIgnoreCase(entry.Name, "Cargo.toml") &&
                        (!IsSafeMarkerFile(entry.Attributes) || entry.IsUnsafeLinkOrCloud))
                    {
                        markers.HasUnverifiedCargoToml = true;
                        continue;
                    }
                    if (!IsSafeMarkerFile(entry.Attributes)) continue;
                    markers.Observe(entry.Name);
                } while (FindNextFile(handle, out entry));
                int lastError = Marshal.GetLastWin32Error();
                if (lastError != 18) return null;
            }
            finally { FindClose(handle); }
            return markers;
        }

        private static string VerifyParentMarkerUnchanged(BuildArtifactEntry item)
        {
            var markers = ReadParentMarkers(item.ProjectDir);
            if (markers == null) return "无法完整核实父目录项目特征文件，已停止清理";
            string category;
            string marker;
            if (!TryMatchArtifact(item.Name, markers, out category, out marker))
                return "父目录不再存在对应的项目特征文件";
            bool currentIsRustTarget = EqualsIgnoreCase(item.Name, "target") && markers.IsPotentialRustProject;
            if (currentIsRustTarget != item.IsRustCargoTarget ||
                !String.Equals(category, item.Category, StringComparison.Ordinal) ||
                !String.Equals(marker, item.MarkerFile, StringComparison.OrdinalIgnoreCase))
            {
                return "父目录项目类型或特征文件在扫描后已变化，请重新扫描";
            }
            return null;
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
                if (markers.HasCargoToml && markers.HasPomXml)
                {
                    category = "Rust / Maven 构建";
                    markerFile = "Cargo.toml + pom.xml";
                    return true;
                }
                if (markers.HasUnverifiedCargoToml && markers.HasPomXml)
                {
                    category = "Rust / Maven 构建";
                    markerFile = "Cargo.toml(未核实) + pom.xml";
                    return true;
                }
                if (markers.HasCargoToml)
                {
                    category = "Rust / Maven 构建";
                    markerFile = markers.CargoToml;
                    return true;
                }
                if (markers.HasPomXml)
                {
                    category = "Rust / Maven 构建";
                    markerFile = markers.PomXml;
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

        private static bool IsRustTripleDirName(string name)
        {
            return !String.IsNullOrWhiteSpace(name) &&
                !name.StartsWith(".", StringComparison.Ordinal) &&
                !ExcludedRustTargetLevel1.Contains(name);
        }

        internal static bool IsRustReleaseDirectory(string targetRoot, string dirPath)
        {
            if (String.IsNullOrWhiteSpace(targetRoot) || String.IsNullOrWhiteSpace(dirPath)) return false;
            var root = targetRoot.TrimEnd('\\');
            var dir = dirPath.TrimEnd('\\');
            if (!dir.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            var rel = dir.Substring(root.Length + 1);
            if (EqualsIgnoreCase(rel, "release")) return true;
            int slash = rel.IndexOf('\\');
            if (slash <= 0 || rel.IndexOf('\\', slash + 1) >= 0) return false;
            var triple = rel.Substring(0, slash);
            var leaf = rel.Substring(slash + 1);
            return IsRustTripleDirName(triple) && EqualsIgnoreCase(leaf, "release");
        }

        internal static bool IsInsideRustRelease(string targetRoot, string path)
        {
            if (String.IsNullOrWhiteSpace(targetRoot) || String.IsNullOrWhiteSpace(path)) return false;
            var root = targetRoot.TrimEnd('\\');
            var p = path.TrimEnd('\\');
            if (!p.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            var rel = p.Substring(root.Length + 1);
            if (EqualsIgnoreCase(rel, "release") || rel.StartsWith("release\\", StringComparison.OrdinalIgnoreCase))
                return true;
            int slash = rel.IndexOf('\\');
            if (slash <= 0) return false;
            var triple = rel.Substring(0, slash);
            if (!IsRustTripleDirName(triple)) return false;
            var rest = rel.Substring(slash + 1);
            return EqualsIgnoreCase(rest, "release") || rest.StartsWith("release\\", StringComparison.OrdinalIgnoreCase);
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

            var stack = new Stack<string>();
            stack.Push(artifactPath);
            while (stack.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var current = stack.Pop();
                if (HasRepositoryOrUnknown(current)) { result.SkippedProtected++; continue; }
                bool isRoot = EqualsIgnoreCase(current, artifactPath);
                if (!isRoot)
                {
                    if (!DirectorySafe(current, result)) continue;
                    if (guarded.Contains(current) || DuplicateFinder.ProtectedReason(current, env) != null)
                    {
                        result.SkippedProtected++;
                        continue;
                    }
                    if (localDirs == Int32.MaxValue) throw new IOException("构建产物目录数量超出范围。");
                    localDirs++;
                }

                bool inRelease = isRustCargoTarget && IsInsideRustRelease(artifactPath, current);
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
                    if (localFiles == Int32.MaxValue || entry.Length < 0 || entry.Length > Int64.MaxValue - localBytes)
                        throw new IOException("构建产物数量或大小超出可核实范围。");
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

        private static LockedArtifactItem SnapshotArtifactTree(BuildArtifactEntry item, bool preserveRustRelease,
            DirectoryProtection guarded, DuplicatePathEnvironment env, CancellationToken token)
        {
            var locked = new LockedArtifactItem
            {
                Entry = item,
                PreserveRustRelease = preserveRustRelease,
                ProjectDirStamp = CopyObject.ReadPath(item.ProjectDir, true)
            };
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            var rootPath = item.Path.TrimEnd('\\');
            string[] markerNames = item.MarkerFile == "Cargo.toml + pom.xml"
                ? new[] { "Cargo.toml", "pom.xml" }
                : item.MarkerFile == "Cargo.toml(未核实) + pom.xml"
                    ? new[] { "pom.xml" }
                    : new[] { item.MarkerFile };
            foreach (var name in markerNames)
            {
                string markerPath = Path.Combine(item.ProjectDir, name);
                locked.Markers.Add(markerPath, CopyObject.ReadPath(markerPath, false));
            }
            var stack = new Stack<SnapshotDirFrame>();
            stack.Push(new SnapshotDirFrame { Path = rootPath });

            while (stack.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var frame = stack.Peek();
                if (!frame.Expanded)
                {
                    frame.Expanded = true;
                    if (!PlainDirectoryExists(frame.Path) || HasRepositoryOrUnknown(frame.Path))
                    {
                        locked.SkippedAtPrepare++;
                        AddDetail(locked.PrepareNotes, "跳过嵌套仓库、重解析点或不可访问目录 · " + frame.Path);
                        stack.Pop();
                        continue;
                    }

                    if (!DirectoryStreamsSafe(frame.Path))
                    {
                        locked.SkippedAtPrepare++;
                        AddDetail(locked.PrepareNotes, "目录含附加数据流或无法核实，已保留 · " + frame.Path);
                        stack.Pop();
                        continue;
                    }
                    locked.DirectoryKeys.Add(frame.Path, CopyObject.ReadPath(frame.Path, true).Key);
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
                        locked.SkippedAtPrepare++;
                        AddDetail(locked.PrepareNotes, "无法枚举目录（错误 " + last + "） · " + frame.Path);
                        stack.Pop();
                        continue;
                    }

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
                                locked.SkippedAtPrepare++;
                                AddDetail(locked.PrepareNotes, "安全跳过重解析点/云占位符 · " + entryPath);
                                continue;
                            }
                            if (EqualsIgnoreCase(entry.Name, ".git") ||
                                DuplicateFinder.IsHardcodedSensitiveName(entry.Name) ||
                                guarded.Contains(entryPath) ||
                                DuplicateFinder.ProtectedReason(entryPath, activeEnv) != null)
                            {
                                locked.SkippedAtPrepare++;
                                AddDetail(locked.PrepareNotes, "安全跳过受保护路径 · " + entryPath);
                                continue;
                            }
                            if (entry.IsDirectory)
                            {
                                if (preserveRustRelease && IsRustReleaseDirectory(rootPath, entryPath))
                                {
                                    locked.PreservedReleaseDirs.Add(entryPath);
                                    AddPreservedAncestors(locked.PreservedAncestors, rootPath, frame.Path);
                                    AddDetail(locked.PrepareNotes, "已锁定保留 Rust 发布产物目录 · " + entryPath);
                                    continue;
                                }
                                subdirs.Add(entryPath);
                                continue;
                            }

                            if ((entry.Attributes & HiddenOrSystemFileSkip) != 0)
                            {
                                locked.SkippedAtPrepare++;
                                continue;
                            }

                            FileIdentity identity;
                            uint links;
                            string fileReason;
                            if (FileIdentity.TryReadArtifact(entryPath, out identity, out links, out fileReason))
                            {
                                locked.Files.Add(new LockedArtifactFile { Path = entryPath, Identity = identity });
                            }
                            else
                            {
                                locked.SkippedAtPrepare++;
                                AddDetail(locked.PrepareNotes, (fileReason ?? "跳过文件") + " · " + entryPath);
                            }
                        } while (FindNextFile(handle, out entry));
                        last = Marshal.GetLastWin32Error();
                        if (last != 18)
                        {
                            locked.SkippedAtPrepare++;
                            AddDetail(locked.PrepareNotes, "枚举目录未完整结束（错误 " + last + "） · " + frame.Path);
                        }
                    }
                    finally { FindClose(handle); }

                    for (int i = 0; i < subdirs.Count; i++)
                        stack.Push(new SnapshotDirFrame { Path = subdirs[i] });
                    continue;
                }

                stack.Pop();
                locked.DirectoriesBottomUp.Add(frame.Path);
            }

            // Keep the virtual environment marker until other files have been processed.
            if (IsVirtualEnvName(item.Name))
            {
                var cfg = locked.Files.Find(f => EqualsIgnoreCase(f.Path, Path.Combine(rootPath, "pyvenv.cfg")));
                if (cfg != null) cfg.MarkerOwner = locked;
            }
            return locked;
        }

        private static void AddPreservedAncestors(HashSet<string> set, string rootPath, string leafAncestor)
        {
            var normRoot = rootPath.TrimEnd('\\');
            var cursor = String.IsNullOrEmpty(leafAncestor) ? normRoot : leafAncestor.TrimEnd('\\');
            while (!String.IsNullOrEmpty(cursor))
            {
                set.Add(cursor);
                if (EqualsIgnoreCase(cursor, normRoot)) break;
                var parent = Path.GetDirectoryName(cursor);
                if (String.IsNullOrEmpty(parent) || EqualsIgnoreCase(parent, cursor)) break;
                cursor = parent.TrimEnd('\\');
            }
        }

        private static bool HasRepositoryOrUnknown(string path)
        {
            uint attrs = GetFileAttributes(@"\\?\" + Path.Combine(path, ".git"));
            return attrs != UInt32.MaxValue || Marshal.GetLastWin32Error() != 2;
        }

        // Read every enclosing repo index once per item. Reject replacement, new/removed repo, or mutation during deletion.
        private static Func<bool> GitRevision(string project)
        {
            string traversalError;
            var repos = GitIndexReader.FindAllEnclosingRepoRoots(project, out traversalError);
            if (!String.IsNullOrEmpty(traversalError)) return null;
            if (repos.Count == 0)
            {
                return () =>
                {
                    string curErr;
                    var currentRepos = GitIndexReader.FindAllEnclosingRepoRoots(project, out curErr);
                    return String.IsNullOrEmpty(curErr) && currentRepos.Count == 0;
                };
            }

            var snapshots = new List<Tuple<string, string, string, FileIdentity>>(repos.Count);
            for (int i = 0; i < repos.Count; i++)
            {
                string repo = repos[i];
                string git, error;
                if (!GitIndexReader.TryResolveGitDirectory(repo, out git, out error)) return null;
                string index = Path.Combine(git, "index");
                FileIdentity id;
                long allocated;
                if (!GitIndexReader.IndexUncontended(index) ||
                    !FileIdentity.ReadLocalAllocation(index, out id, out allocated)) return null;
                snapshots.Add(Tuple.Create(repo, git, index, id));
            }

            return () =>
            {
                string curErr;
                var currentRepos = GitIndexReader.FindAllEnclosingRepoRoots(project, out curErr);
                if (!String.IsNullOrEmpty(curErr) || currentRepos.Count != snapshots.Count) return false;
                for (int i = 0; i < snapshots.Count; i++)
                {
                    var expected = snapshots[i];
                    if (!EqualsIgnoreCase(expected.Item1, currentRepos[i])) return false;
                    string currentGit, reason;
                    if (!GitIndexReader.TryResolveGitDirectory(expected.Item1, out currentGit, out reason) ||
                        !EqualsIgnoreCase(expected.Item2, currentGit)) return false;
                    FileIdentity id;
                    long allocated;
                    if (!GitIndexReader.IndexUncontended(expected.Item3) ||
                        !FileIdentity.ReadLocalAllocation(expected.Item3, out id, out allocated) ||
                        !expected.Item4.Matches(id)) return false;
                }
                return true;
            };
        }

        private static string CheckAncestors(LockedArtifactItem item, string parent)
        {
            while (parent != null && item.DirectoryKeys.ContainsKey(parent))
            {
                if (HasRepositoryOrUnknown(parent) || CopyObject.ReadPath(parent, true).Key != item.DirectoryKeys[parent])
                    return "目录已变化或存在嵌套 Git 仓库";
                parent = Path.GetDirectoryName(parent);
            }
            return null;
        }

        private static string CheckFinal(LockedArtifactItem item, BuildArtifactScanResult scan, Func<bool> revision,
            string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var entry = item.Entry;
            bool directory = item.DirectoryKeys.ContainsKey(path);
            var problem = CheckAncestors(item, Path.GetDirectoryName(path));
            if (problem != null) return problem;
            if (directory && HasRepositoryOrUnknown(path)) return "Git 状态已变化";
            foreach (var marker in item.Markers)
                if (!marker.Value.SameRevision(CopyObject.ReadPath(marker.Key, false)))
                    return "项目标识在预演后已变化";
            if (!item.ProjectDirStamp.SameRevision(CopyObject.ReadPath(entry.ProjectDir, true)))
            {
                var changedMarker = VerifyParentMarkerUnchanged(entry);
                if (changedMarker != null) return changedMarker;
            }
            if (!directory && IsVirtualEnvName(entry.Name) && !HasPlainPyvenvCfg(entry.Path))
                return "虚拟环境标识已变化";
            var blocked = DirectoryProtection.BeforeDelete(scan.Protection, path, token);
            if (blocked != null) return blocked;
            bool current = revision();
            token.ThrowIfCancellationRequested();
            return current ? null : "Git 状态已变化";
        }

        private static bool HasUnplannedEntries(LockedArtifactItem item, DirectoryProtection guarded, CancellationToken token)
        {
            var known = new HashSet<string>(item.Files.Select(f => f.Path), StringComparer.Ordinal);
            known.UnionWith(item.DirectoryKeys.Keys);
            try
            {
                foreach (var dir in item.DirectoriesBottomUp)
                {
                    token.ThrowIfCancellationRequested();
                    if (guarded.Contains(dir) || !DirectoryStreamsSafe(dir) ||
                        CopyObject.ReadPath(dir, true).Key != item.DirectoryKeys[dir] ||
                        Directory.EnumerateFileSystemEntries(dir).Any(p => !known.Contains(p))) return true;
                }
                return false;
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }

        private static string VerifyLastMarker(string root, string marker)
        {
            try
            {
                if (!DirectoryStreamsSafe(root)) return "虚拟环境目录数据流无法核实，保留 pyvenv.cfg";
                var entries = Directory.GetFileSystemEntries(root);
                if (entries.Length == 1 && String.Equals(entries[0], marker, StringComparison.Ordinal)) return null;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return "虚拟环境仍有内容或无法核实，保留 pyvenv.cfg";
        }

        private sealed class ArtifactItemProgress
        {
            public int FileIndex;
            public bool MarkerDeferred;
            public bool MarkerHandled;
            public int DirIndex;
        }

        private static HashSet<string> BuildEffectivePreservedAncestors(LockedArtifactItem locked)
        {
            var preserved = new HashSet<string>(locked.PreservedAncestors, StringComparer.OrdinalIgnoreCase);
            var rootPath = locked.Entry.Path.TrimEnd('\\');
            for (int i = 0; i < locked.Files.Count; i++)
            {
                var f = locked.Files[i];
                if (f.Excluded)
                    AddPreservedAncestors(preserved, rootPath, Path.GetDirectoryName(f.Path));
            }
            return preserved;
        }

        private static void ComputeRemainingUnprocessed(IReadOnlyList<LockedArtifactItem> items, int currentIndex,
            ArtifactItemProgress currentProgress, out int remainingFiles, out int remainingDirs)
        {
            remainingFiles = 0;
            remainingDirs = 0;
            if (items == null) return;
            for (int idx = currentIndex; idx < items.Count; idx++)
            {
                var locked = items[idx];
                if (!locked.Actionable) continue;
                var rootPath = locked.Entry.Path.TrimEnd('\\');
                var preserved = BuildEffectivePreservedAncestors(locked);
                int startFile = (idx == currentIndex && currentProgress != null) ? currentProgress.FileIndex : 0;
                int startDir = (idx == currentIndex && currentProgress != null) ? currentProgress.DirIndex : 0;
                for (int f = startFile; f < locked.Files.Count; f++)
                {
                    var lockedFile = locked.Files[f];
                    if (!lockedFile.Excluded && lockedFile.Active)
                        remainingFiles++;
                }
                if (idx == currentIndex && currentProgress != null && currentProgress.MarkerDeferred &&
                    !currentProgress.MarkerHandled && !preserved.Contains(rootPath))
                {
                    remainingFiles++;
                }
                for (int d = startDir; d < locked.DirectoriesBottomUp.Count; d++)
                {
                    if (!preserved.Contains(locked.DirectoriesBottomUp[d]))
                        remainingDirs++;
                }
            }
        }

        private static void DeleteLockedArtifactItem(LockedArtifactItem locked, DirectoryProtection guarded,
            BuildArtifactScanResult scan, Func<bool> revision, BuildArtifactDeleteOutcome outcome,
            ArtifactItemProgress itemProgress, CancellationToken token)
        {
            var env = scan.Env;
            var rootPath = locked.Entry.Path.TrimEnd('\\');
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            bool hadSkipped = locked.SkippedAtPrepare > 0;
            int excludedFiles = 0;
            LockedArtifactFile marker = null;
            var effectivePreservedAncestors = BuildEffectivePreservedAncestors(locked);
            outcome.SkippedFiles += locked.SkippedAtPrepare;
            for (int i = 0; i < locked.PrepareNotes.Count; i++)
                AddDetail(outcome.Details, locked.PrepareNotes[i]);
            outcome.PreservedRustReleaseCount += locked.PreservedReleaseDirs.Count;

            for (int i = 0; i < locked.Files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var lockedFile = locked.Files[i];
                if (lockedFile.Excluded)
                {
                    excludedFiles++;
                    AddDetail(outcome.Details, "已按用户排除保留文件 · " + lockedFile.Path);
                    itemProgress.FileIndex = i + 1;
                    continue;
                }
                if (!lockedFile.Active)
                {
                    hadSkipped = true;
                    outcome.SkippedFiles++;
                    AddDetail(outcome.Details, "预演未通过或标识受保护，已保留 · " + lockedFile.Path);
                    itemProgress.FileIndex = i + 1;
                    continue;
                }
                if (lockedFile.MarkerOwner != null)
                {
                    marker = lockedFile;
                    itemProgress.MarkerDeferred = true;
                    itemProgress.FileIndex = i + 1;
                    continue;
                }
                long deletedBytes;
                string reason = FileIdentity.DeleteArtifactVerified(lockedFile.Path, lockedFile.Identity, out deletedBytes,
                    () => CheckFinal(locked, scan, revision, lockedFile.Path, token));
                if (reason == null)
                {
                    outcome.DeletedFiles++;
                    outcome.DeletedBytes += deletedBytes;
                }
                else
                {
                    hadSkipped = true;
                    outcome.SkippedFiles++;
                    AddDetail(outcome.Details, reason + " · " + lockedFile.Path);
                }
                itemProgress.FileIndex = i + 1;
            }

            bool rootDeleted = false;
            bool hadUnremovedNonRelease = false;
            for (int i = 0; i < locked.DirectoriesBottomUp.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var dirPath = locked.DirectoriesBottomUp[i];
                if (effectivePreservedAncestors.Contains(dirPath))
                {
                    itemProgress.DirIndex = i + 1;
                    continue;
                }

                if (marker != null && EqualsIgnoreCase(dirPath, rootPath))
                {
                    long bytes = 0;
                    string problem = hadSkipped || hadUnremovedNonRelease || excludedFiles > 0
                        ? "虚拟环境清理不完整，保留标识"
                        : FileIdentity.DeleteArtifactVerified(marker.Path, marker.Identity, out bytes,
                            () => CheckFinal(locked, scan, revision, marker.Path, token) ?? VerifyLastMarker(rootPath, marker.Path));
                    itemProgress.MarkerHandled = true;
                    if (problem != null)
                    {
                        hadSkipped = true;
                        outcome.SkippedFiles++;
                        AddDetail(outcome.Details, problem + " · " + marker.Path);
                        itemProgress.DirIndex = i + 1;
                        continue;
                    }
                    outcome.DeletedFiles++;
                    outcome.DeletedBytes += bytes;
                }
                string dirReason;
                if (DeleteEmptyPlainDirectoryByHandle(dirPath, locked.DirectoryKeys[dirPath],
                    () => CheckFinal(locked, scan, revision, dirPath, token), out dirReason))
                {
                    if (locked.EmptyOnly) AddDetail(outcome.Details, "已删除空目录 · " + dirPath);
                    if (EqualsIgnoreCase(dirPath, rootPath)) rootDeleted = true;
                    else outcome.DeletedDirectories++;
                }
                else
                {
                    hadUnremovedNonRelease = true;
                    AddDetail(outcome.Details, (dirReason ?? "保留目录") + " · " + dirPath);
                }
                itemProgress.DirIndex = i + 1;
            }

            if (rootDeleted)
            {
                outcome.DeletedItems++;
                outcome.DeletedItemPaths.Add(locked.Entry.Path);
            }
            else
            {
                var rem = TryMeasureRemainingSnapshot(locked.Entry.Path, locked.Entry.IsRustCargoTarget, guarded, activeEnv);
                bool hasCleanableRemaining = rem != null &&
                    (locked.PreserveRustRelease
                        ? rem.TotalFileCountRaw > rem.RustReleaseFileCount || rem.TotalBytesRaw > rem.RustReleaseBytes
                        : rem.TotalFileCountRaw > 0 || rem.TotalBytesRaw > 0);
                if (excludedFiles > 0)
                {
                    outcome.SkippedItems++;
                    if (rem != null) outcome.RemainingItems[locked.Entry.Path] = rem;
                    AddDetail(outcome.Details, "已按用户排除保留 " + excludedFiles + " 个文件及其所在目录 · " + locked.Entry.Path);
                }
                else if (!hadSkipped && !hadUnremovedNonRelease && locked.PreservedReleaseDirs.Count > 0 && !hasCleanableRemaining)
                {
                    outcome.DeletedItems++;
                    outcome.PreservedItemPaths.Add(locked.Entry.Path);
                    if (rem != null) outcome.RemainingItems[locked.Entry.Path] = rem;
                    AddDetail(outcome.Details, "已清理 Rust 调试产物并完整保留 release 产物 · " + locked.Entry.Path);
                }
                else
                {
                    outcome.SkippedItems++;
                    if (rem != null) outcome.RemainingItems[locked.Entry.Path] = rem;
                    AddDetail(outcome.Details, locked.PreservedReleaseDirs.Count > 0
                        ? "部分或预览后新增文件已安全跳过，已保留 release 及未删目录 · " + locked.Entry.Path
                        : "部分或预览后新增文件已安全跳过，目录已保留 · " + locked.Entry.Path);
                }
            }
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

        // Directories have no default data stream. Require a successful, empty FileStreamInformation result.
        private static bool DirectoryStreamsSafe(SafeFileHandle handle)
        {
            IoStatusBlock status;
            var buffer = new byte[512];
            return NtQueryInformationFile(handle, out status, buffer, buffer.Length, 22) == 0 &&
                status.Information == UIntPtr.Zero;
        }

        private static bool DirectoryStreamsSafe(string path)
        {
            using (var handle = CreateFile(@"\\?\" + path, ReadAttributes, 7, IntPtr.Zero, OpenExisting,
                OpenReparsePoint | BackupSemantics, IntPtr.Zero))
                return !handle.IsInvalid && DirectoryStreamsSafe(handle);
        }

        private static bool DeleteEmptyPlainDirectoryByHandle(string path, string expectedKey, Func<string> check, out string reason)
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
                CopyObject current;
                if (!CopyObject.ReadHandle(handle, true, out current) || current.Key != expectedKey)
                {
                    reason = "目录已被替换，已保留";
                    return false;
                }
                reason = check();
                if (reason != null) return false;
                if (!DirectoryStreamsSafe(handle))
                {
                    reason = "目录含附加数据流或无法核实，已保留";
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

        private static DateTime ReadGitActivityUtc(string projectRoot)
        {
            DateTime latest = DateTime.MinValue;
            string gitDirPath;
            string ignored;
            if (!GitIndexReader.TryResolveGitDirectory(projectRoot, out gitDirPath, out ignored))
                return latest;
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

        private static bool VisitDirectory(string folder, BuildArtifactScanResult result, CancellationToken token,
            Action<FindData, string> yieldEntry, Action<FindData, string> onUnsafeEntry = null)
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
                return false;
            }
            try
            {
                do
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Name == "." || entry.Name == "..") continue;
                    if (entry.IsUnsafeLinkOrCloud)
                    {
                        result.SkippedLinksOrCloud++;
                        if (onUnsafeEntry != null) onUnsafeEntry(entry, prefix + entry.Name);
                    }
                    else yieldEntry(entry, prefix + entry.Name);
                } while (FindNextFile(handle, out entry));
                last = Marshal.GetLastWin32Error();
                if (last != 18)
                {
                    result.SkippedErrors++;
                    return false;
                }
                return true;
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
