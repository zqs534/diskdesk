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
        public string Path { get; set; }
        public string MarkerFile { get; set; }
        public long Bytes { get; set; }
        public int FileCount { get; set; }
        public int DirectoryCount { get; set; }
        public DateTime ArtifactLastWriteUtc { get; set; }
        public DateTime ProjectLastActiveUtc { get; set; }
        public bool Selected { get; set; }
        internal string DirectoryKey { get; set; }

        public string Size { get { return Units.Size(Bytes); } }
        public string Title { get { return (ProjectName ?? "") + " / " + (Name ?? ""); } }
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
        public DateTime CompletedAt { get; set; }
        public DateTime CompletedAtUtc { get; set; }
        public int ScannedDirectories { get; set; }
        public int SkippedLinksOrCloud { get; set; }
        public int SkippedProtected { get; set; }
        public int SkippedErrors { get; set; }
        public readonly List<BuildArtifactEntry> Items = new List<BuildArtifactEntry>();

        public long TotalBytes { get { return Items.Sum(item => item.Bytes); } }
    }

    internal sealed class BuildArtifactPlan
    {
        private int consumed;
        public readonly BuildArtifactScanResult Scan;
        public readonly IReadOnlyList<BuildArtifactEntry> Items;
        public readonly long Bytes;

        internal BuildArtifactPlan(BuildArtifactScanResult scan, List<BuildArtifactEntry> items)
        {
            Scan = scan;
            Items = new List<BuildArtifactEntry>(items).AsReadOnly();
            Bytes = Items.Sum(item => item.Bytes);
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
        public bool Cancelled;
        public long DeletedBytes;
        public readonly List<string> DeletedItemPaths = new List<string>();
        public readonly List<string> Details = new List<string>();
    }

    internal static class BuildArtifactCleaner
    {
        public const string AllCategories = "全部";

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

        private sealed class ParentMarkers
        {
            public string PackageJson;
            public string RustOrMaven;
            public string DotNetProject;
            public string GradleMarker;
            public string PythonEnvMarker;
            public string PythonSourceFile;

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
            Action<string> progress = null, DuplicatePathEnvironment env = null, Func<DirectoryProtection> protection = null)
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
                DriveRoot = Path.GetPathRoot(root)
            };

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

                if (gitPath != null)
                {
                    var gitActive = ReadGitActivityUtc(gitPath);
                    if (gitActive > parentTopWriteUtc) parentTopWriteUtc = gitActive;
                }

                var projectName = Path.GetFileName(folder.TrimEnd('\\'));
                if (String.IsNullOrEmpty(projectName)) projectName = folder;

                for (int i = 0; i < subdirs.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var sub = subdirs[i];
                    string category;
                    string markerFile;
                    if (TryMatchArtifact(sub.Name, markers, out category, out markerFile))
                    {
                        if (!DirectorySafe(sub.Path, result)) continue;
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
                        long bytes;
                        int fileCount;
                        int dirCount;
                        DateTime maxArtifactWriteUtc;
                        MeasureArtifact(sub.Path, sub.WriteUtc, guarded, activeEnv, result, token,
                            out bytes, out fileCount, out dirCount, out maxArtifactWriteUtc);

                        var lastActive = maxArtifactWriteUtc;
                        if (parentTopWriteUtc > lastActive) lastActive = parentTopWriteUtc;
                        if (sub.WriteUtc > lastActive) lastActive = sub.WriteUtc;

                        result.Items.Add(new BuildArtifactEntry
                        {
                            Category = category,
                            Name = sub.Name,
                            ProjectName = projectName,
                            ProjectDir = folder,
                            Path = sub.Path,
                            MarkerFile = markerFile,
                            Bytes = bytes,
                            FileCount = fileCount,
                            DirectoryCount = dirCount,
                            ArtifactLastWriteUtc = maxArtifactWriteUtc > sub.WriteUtc ? maxArtifactWriteUtc : sub.WriteUtc,
                            ProjectLastActiveUtc = lastActive,
                            Selected = false,
                            DirectoryKey = dirKey
                        });
                    }
                    else
                    {
                        stack.Push(new FolderFrame { Path = sub.Path, WriteUtc = sub.WriteUtc });
                    }
                }
            }

            result.Items.Sort((a, b) =>
            {
                int byBytes = b.Bytes.CompareTo(a.Bytes);
                if (byBytes != 0) return byBytes;
                return String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            result.CompletedAtUtc = DateTime.UtcNow;
            result.CompletedAt = DateTime.Now;
            return result;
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

        public static BuildArtifactPlan Prepare(BuildArtifactScanResult scan, IEnumerable<BuildArtifactEntry> selected)
        {
            if (scan == null) throw new ArgumentNullException("scan");
            if (selected == null) throw new ArgumentNullException("selected");
            var guarded = DuplicateFinder.ReadVerifiedProtection(scan.Protection);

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

            return new BuildArtifactPlan(scan, list);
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
                    eligibleBytes += item.Bytes;
                }
                else if (details.Count < 100)
                {
                    details.Add(block + " · " + item.Path);
                }
            }
            return new BuildArtifactDryRunResult(plan, eligible, eligibleBytes, details);
        }

        public static BuildArtifactDeleteOutcome Execute(BuildArtifactPlan plan, CancellationToken token, Action<string> progress = null)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            var guarded = DuplicateFinder.ReadVerifiedProtection(plan.Scan.Protection);
            plan.Consume();

            var outcome = new BuildArtifactDeleteOutcome { FreeBefore = ReadFreeSpace(plan.Scan.DriveRoot) };
            guarded = DuplicateFinder.ReadVerifiedProtection(plan.Scan.Protection);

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
                    DeleteArtifactTree(item.Path, guarded, plan.Scan.Env, outcome, token);
                }
                catch (OperationCanceledException)
                {
                    outcome.Cancelled = true;
                    outcome.NotProcessed = plan.Items.Count - i;
                    break;
                }
            }

            outcome.FreeAfter = ReadFreeSpace(plan.Scan.DriveRoot);
            return outcome;
        }

        private static string ValidateEntryStillSafe(BuildArtifactEntry item, DirectoryProtection guarded, DuplicatePathEnvironment env)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.Path) || String.IsNullOrWhiteSpace(item.ProjectDir))
                return "构建产物路径无效";
            if (guarded.Contains(item.Path) || guarded.Contains(item.ProjectDir))
                return "位于受保护的迁移或回滚目录";
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            if (ContainsGitSegment(item.Path) ||
                DuplicateFinder.ProtectedReason(item.Path, activeEnv) != null ||
                DuplicateFinder.ProtectedReason(item.ProjectDir, activeEnv) != null)
                return "位于受保护的系统、应用数据或 .git 目录";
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
            return null;
        }

        private static bool VerifyParentMarker(string projectDir, string artifactName)
        {
            var markers = new ParentMarkers();
            var prefix = projectDir.EndsWith("\\", StringComparison.Ordinal) ? projectDir : projectDir + "\\";
            FindData entry;
            var handle = FindFirstFileEx(@"\\?\" + prefix + "*", 1, out entry, 0, IntPtr.Zero, 2);
            int last = Marshal.GetLastWin32Error();
            if (handle == InvalidHandle && last == 87)
                handle = FindFirstFileEx(@"\\?\" + prefix + "*", 1, out entry, 0, IntPtr.Zero, 0);
            if (handle == InvalidHandle) return false;
            try
            {
                do
                {
                    if (entry.Name == "." || entry.Name == ".." || entry.IsDirectory) continue;
                    if (!IsSafeMarkerFile(entry.Attributes)) continue;
                    markers.Observe(entry.Name);
                    string category;
                    string marker;
                    if (TryMatchArtifact(artifactName, markers, out category, out marker))
                        return true;
                } while (FindNextFile(handle, out entry));
            }
            finally { FindClose(handle); }
            return false;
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
            if (EqualsIgnoreCase(artifactName, ".venv") || EqualsIgnoreCase(artifactName, "venv"))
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

        private static void MeasureArtifact(string artifactPath, DateTime rootWriteUtc, DirectoryProtection guarded,
            DuplicatePathEnvironment env, BuildArtifactScanResult result, CancellationToken token,
            out long bytes, out int fileCount, out int dirCount, out DateTime maxWriteUtc)
        {
            long localBytes = 0;
            int localFiles = 0;
            dirCount = 0;
            DateTime localMaxWriteUtc = rootWriteUtc;

            var stack = new Stack<string>();
            stack.Push(artifactPath);
            while (stack.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var current = stack.Pop();
                if (!String.Equals(current, artifactPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (!DirectorySafe(current, result)) continue;
                    if (guarded.Contains(current) || DuplicateFinder.ProtectedReason(current, env) != null)
                    {
                        result.SkippedProtected++;
                        continue;
                    }
                    dirCount++;
                }

                VisitDirectory(current, result, token, (entry, entryPath) =>
                {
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
                    var writeUtc = FileTimeUtc(entry.WriteLow, entry.WriteHigh);
                    if (writeUtc > localMaxWriteUtc) localMaxWriteUtc = writeUtc;
                });
            }

            bytes = localBytes;
            fileCount = localFiles;
            maxWriteUtc = localMaxWriteUtc;
        }

        private static void DeleteArtifactTree(string rootPath, DirectoryProtection guarded, DuplicatePathEnvironment env,
            BuildArtifactDeleteOutcome outcome, CancellationToken token)
        {
            var activeEnv = env ?? DuplicatePathEnvironment.FromSystem();
            var stack = new Stack<DeleteDirFrame>();
            stack.Push(new DeleteDirFrame { Path = rootPath });
            bool rootDeleted = false;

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
                                guarded.Contains(entryPath) ||
                                DuplicateFinder.ProtectedReason(entryPath, activeEnv) != null)
                            {
                                frame.HasSkippedChildren = true;
                                outcome.SkippedFiles++;
                                AddDetail(outcome.Details, "安全跳过受保护路径 · " + entryPath);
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
            else
            {
                outcome.SkippedItems++;
                AddDetail(outcome.Details, "部分文件或嵌套联接已安全跳过，目录已保留 · " + rootPath);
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
                uint disposition = 0x11; // FILE_DISPOSITION_DELETE | FILE_DISPOSITION_IGNORE_READONLY_ATTRIBUTE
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
