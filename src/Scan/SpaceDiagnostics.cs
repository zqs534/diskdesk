using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DiskDesk
{
    internal enum SpaceHogCategory
    {
        SystemFile,
        VirtualDisk,
        DevCache,
        ChatData
    }

    internal sealed class SpaceHogItem
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public long Bytes { get; set; }
        public long FileCount { get; set; }
        public bool IsDirectory { get; set; }
        public SpaceHogCategory Category { get; set; }
        public string CategoryLabel { get; set; }
        public string BadgeTheme { get; set; }
        public string Advice { get; set; }
        public string SuggestedCommand { get; set; }
        public int SkippedLinks { get; set; }
        public int SkippedErrors { get; set; }
        public string Size { get { return Units.Size(Bytes); } }
        public string ExactSize { get { return Bytes.ToString("N0") + " 字节"; } }
    }

    internal sealed class SpaceDiagnosticsReport
    {
        public string VolumeRoot { get; set; }
        public DateTime CompletedAt { get; set; }
        public readonly List<SpaceHogItem> Items = new List<SpaceHogItem>();
        public int SkippedLinks;
        public int SkippedErrors;
        public long TotalBytes
        {
            get
            {
                // A cache override may point inside another reported directory.
                var prefixes = Items.Where(item => item.IsDirectory).Select(item => item.Path + "\\").ToArray();
                return Items.Where(item => !prefixes.Any(prefix =>
                    item.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).Sum(item => item.Bytes);
            }
        }
    }

    internal sealed class SpaceDiagnosticPaths
    {
        public string SystemDriveRoot { get; set; }
        public string UserProfile { get; set; }
        public string LocalAppData { get; set; }
        public string AppData { get; set; }
        public string CommonAppData { get; set; }
        public string Documents { get; set; }
        public string NpmCache { get; set; }
        public string PnpmStore { get; set; }
        public string PipCache { get; set; }
        public string UvCache { get; set; }
        public string NugetPackages { get; set; }
        public string GradleHome { get; set; }
        public string CargoHome { get; set; }

        public static SpaceDiagnosticPaths FromEnvironment()
        {
            return new SpaceDiagnosticPaths
            {
                SystemDriveRoot = DiskLayout.SystemDriveRoot(Environment.GetEnvironmentVariable("SystemDrive")),
                UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                CommonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                NpmCache = FirstEnv("NPM_CONFIG_CACHE", "npm_config_cache"),
                PnpmStore = FirstEnv("PNPM_STORE_DIR", "npm_config_store_dir"),
                PipCache = Environment.GetEnvironmentVariable("PIP_CACHE_DIR"),
                UvCache = Environment.GetEnvironmentVariable("UV_CACHE_DIR"),
                NugetPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES"),
                GradleHome = Environment.GetEnvironmentVariable("GRADLE_USER_HOME"),
                CargoHome = Environment.GetEnvironmentVariable("CARGO_HOME")
            };
        }

        private static string FirstEnv(params string[] names)
        {
            foreach (var name in names)
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!String.IsNullOrWhiteSpace(value)) return value.Trim();
            }
            return null;
        }
    }

    internal static class SpaceDiagnostics
    {
        private const uint InvalidAttributes = 0xffffffff;
        private const uint DirectoryAttribute = 0x10;
        private const uint ReparsePointAttribute = 0x400;
        // Skip offline and cloud Files-On-Demand placeholders to avoid triggering remote recalls.
        private const uint CloudPlaceholderAttributes = 0x1000 | 0x40000 | 0x400000;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        public static SpaceDiagnosticsReport Inspect(string volumeRoot, CancellationToken token, Action<string> progress = null)
        {
            return Inspect(volumeRoot, SpaceDiagnosticPaths.FromEnvironment(), token, progress);
        }

        public static SpaceDiagnosticsReport Inspect(string volumeRoot, SpaceDiagnosticPaths paths, CancellationToken token, Action<string> progress = null)
        {
            token.ThrowIfCancellationRequested();
            var normalizedRoot = NormalizeRoot(volumeRoot);
            var report = new SpaceDiagnosticsReport { VolumeRoot = normalizedRoot };
            if (paths == null || String.IsNullOrEmpty(normalizedRoot))
            {
                report.CompletedAt = DateTime.Now;
                return report;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CheckSystemFiles(normalizedRoot, paths, report, seen, token, progress);
            CheckVirtualDisks(normalizedRoot, paths, report, seen, token, progress);
            CheckDevCaches(normalizedRoot, paths, report, seen, token, progress);
            CheckChatData(normalizedRoot, paths, report, seen, token, progress);

            token.ThrowIfCancellationRequested();
            report.Items.Sort((a, b) =>
            {
                int sizeCompare = b.Bytes.CompareTo(a.Bytes);
                return sizeCompare != 0 ? sizeCompare : String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            report.CompletedAt = DateTime.Now;
            return report;
        }

        private static void CheckSystemFiles(string root, SpaceDiagnosticPaths paths, SpaceDiagnosticsReport report,
            HashSet<string> seen, CancellationToken token, Action<string> progress)
        {
            var systemRoot = NormalizeRoot(paths.SystemDriveRoot);
            if (!String.IsNullOrEmpty(systemRoot) && String.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase))
            {
                InspectSystemFile(root, Path.Combine(root, "hiberfil.sys"), "系统休眠文件 (hiberfil.sys)",
                    "Windows 休眠与快速启动使用的系统保留文件。如不需要休眠功能，可在管理员终端执行下方命令关闭休眠以释放空间（关闭后将无法使用休眠）。",
                    "powercfg /h off", report, seen, token, progress);
            }
            InspectSystemFile(root, Path.Combine(root, "pagefile.sys"), "Windows 页面文件 (pagefile.sys)",
                "Windows 虚拟内存分页文件，由系统内核独占使用，请勿手动删除。如需调整大小或迁移到其他磁盘，请在「系统属性 → 高级 → 性能设置 → 虚拟内存」中修改并重启生效。",
                null, report, seen, token, progress);
        }

        private static void CheckVirtualDisks(string root, SpaceDiagnosticPaths paths, SpaceDiagnosticsReport report,
            HashSet<string> seen, CancellationToken token, Action<string> progress)
        {
            var found = new List<SpaceHogItem>();
            if (!String.IsNullOrWhiteSpace(paths.LocalAppData))
            {
                FindVhdx(root, Path.Combine(paths.LocalAppData, @"Docker\wsl"), 3, "Docker Desktop 虚拟磁盘", found, report, seen, token, progress);
                FindVhdx(root, Path.Combine(paths.LocalAppData, "wsl"), 2, "WSL2 虚拟磁盘", found, report, seen, token, progress);
                FindPackageVhdx(root, Path.Combine(paths.LocalAppData, "Packages"), found, report, seen, token, progress);
            }
            if (!String.IsNullOrWhiteSpace(paths.CommonAppData))
            {
                FindVhdx(root, Path.Combine(paths.CommonAppData, "DockerDesktop"), 3, "Docker Desktop 数据磁盘", found, report, seen, token, progress);
                FindVhdx(root, Path.Combine(paths.CommonAppData, "Docker"), 2, "Docker 虚拟磁盘", found, report, seen, token, progress);
            }
            if (!String.IsNullOrWhiteSpace(paths.UserProfile))
            {
                FindVhdx(root, Path.Combine(paths.UserProfile, ".wsl"), 2, "WSL2 虚拟磁盘", found, report, seen, token, progress);
            }
            report.Items.AddRange(found);
        }

        private static void FindPackageVhdx(string root, string packagesRoot, List<SpaceHogItem> found,
            SpaceDiagnosticsReport report, HashSet<string> seen, CancellationToken token, Action<string> progress)
        {
            var normalized = SafeTargetPath(root, packagesRoot);
            if (normalized == null) return;
            var stats = new TraversalStats();
            if (!ReachableDirectory(normalized, stats, true))
            {
                Accumulate(report, stats);
                return;
            }
            Report(progress, "WSL2 发行版虚拟磁盘");
            Visit(normalized, stats, token, (entry, path) =>
            {
                if (!entry.IsDirectory) return;
                var localState = Path.Combine(path, "LocalState");
                FindVhdx(root, localState, 1, "WSL2 发行版虚拟磁盘 (" + ShortPackageLabel(entry.Name) + ")", found, report, seen, token, null);
            });
            Accumulate(report, stats);
        }

        private static string ShortPackageLabel(string folderName)
        {
            if (String.IsNullOrWhiteSpace(folderName)) return "WSL";
            int underscore = folderName.IndexOf('_');
            var name = underscore > 0 ? folderName.Substring(0, underscore) : folderName;
            return name.Length > 36 ? name.Substring(0, 36) : name;
        }

        private static void FindVhdx(string root, string startFolder, int maxDepth, string label, List<SpaceHogItem> found,
            SpaceDiagnosticsReport report, HashSet<string> seen, CancellationToken token, Action<string> progress)
        {
            var normalized = SafeTargetPath(root, startFolder);
            if (normalized == null) return;
            var stats = new TraversalStats();
            if (!ReachableDirectory(normalized, stats, true))
            {
                Accumulate(report, stats);
                return;
            }
            Report(progress, label);
            var pending = new Stack<FolderDepth>();
            pending.Push(new FolderDepth(normalized, 0));
            while (pending.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var current = pending.Pop();
                if (!DirectorySafe(current.Path, stats, false)) continue;
                Visit(current.Path, stats, token, (entry, path) =>
                {
                    if (entry.IsDirectory)
                    {
                        if (current.Depth < maxDepth) pending.Push(new FolderDepth(path, current.Depth + 1));
                        return;
                    }
                    if (!entry.Name.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) || entry.Length <= 0) return;
                    if (!seen.Add(path)) return;
                    found.Add(new SpaceHogItem
                    {
                        Name = label + " · " + entry.Name,
                        Path = path,
                        Bytes = entry.Length,
                        FileCount = 1,
                        IsDirectory = false,
                        Category = SpaceHogCategory.VirtualDisk,
                        CategoryLabel = "虚拟磁盘",
                        BadgeTheme = "BadgeWarning",
                        Advice = "WSL2 / Docker 虚拟磁盘（.vhdx）在内部清理后不会自动收缩宿主机体积。请先执行 wsl --shutdown 并退出 Docker Desktop，再在管理员终端通过 Optimize-VHD 或 diskpart（select vdisk → attach vdisk readonly → compact vdisk → detach vdisk）压缩回收空间，切勿在运行中直接删改 .vhdx 文件。",
                        SuggestedCommand = "wsl --shutdown"
                    });
                });
            }
            Accumulate(report, stats);
        }

        private static void CheckDevCaches(string root, SpaceDiagnosticPaths paths, SpaceDiagnosticsReport report,
            HashSet<string> seen, CancellationToken token, Action<string> progress)
        {
            var npmPaths = new List<string>();
            if (!String.IsNullOrWhiteSpace(paths.NpmCache)) npmPaths.Add(paths.NpmCache);
            if (!String.IsNullOrWhiteSpace(paths.LocalAppData)) npmPaths.Add(Path.Combine(paths.LocalAppData, "npm-cache"));
            if (!String.IsNullOrWhiteSpace(paths.AppData)) npmPaths.Add(Path.Combine(paths.AppData, "npm-cache"));
            foreach (var path in npmPaths)
            {
                InspectDirectory(root, path, "npm 包缓存", SpaceHogCategory.DevCache, "开发缓存", "BadgeInfo",
                    "npm 下载的包缓存目录。确认没有正在进行的构建后，可执行 npm 官方命令清理缓存，后续按需重新下载。",
                    "npm cache clean --force", report, seen, token, progress);
            }

            var pnpmPaths = new List<string>();
            if (!String.IsNullOrWhiteSpace(paths.PnpmStore)) pnpmPaths.Add(paths.PnpmStore);
            if (!String.IsNullOrWhiteSpace(paths.LocalAppData))
            {
                pnpmPaths.Add(Path.Combine(paths.LocalAppData, @"pnpm\store"));
                pnpmPaths.Add(Path.Combine(paths.LocalAppData, "pnpm-store"));
            }
            if (!String.IsNullOrWhiteSpace(paths.UserProfile)) pnpmPaths.Add(Path.Combine(paths.UserProfile, ".pnpm-store"));
            pnpmPaths.Add(Path.Combine(root, ".pnpm-store"));
            foreach (var path in pnpmPaths)
            {
                InspectDirectory(root, path, "pnpm 全局包存储", SpaceHogCategory.DevCache, "开发缓存", "BadgeInfo",
                    "pnpm 内容寻址存储通过硬链接供各项目复用，请勿直接手工删除目录以免破坏已有项目的 node_modules。建议运行官方命令安全回收未被引用的包。",
                    "pnpm store prune", report, seen, token, progress);
            }

            var pipPaths = new List<string>();
            if (!String.IsNullOrWhiteSpace(paths.PipCache)) pipPaths.Add(paths.PipCache);
            if (!String.IsNullOrWhiteSpace(paths.LocalAppData)) pipPaths.Add(Path.Combine(paths.LocalAppData, @"pip\Cache"));
            foreach (var path in pipPaths)
            {
                InspectDirectory(root, path, "pip 包缓存", SpaceHogCategory.DevCache, "开发缓存", "BadgeInfo",
                    "Python pip 下载的 wheel 与源码包缓存。确认无安装任务后，可使用 pip 官方命令安全清理。",
                    "pip cache purge", report, seen, token, progress);
            }

            var uvPaths = new List<string>();
            if (!String.IsNullOrWhiteSpace(paths.UvCache)) uvPaths.Add(paths.UvCache);
            if (!String.IsNullOrWhiteSpace(paths.LocalAppData)) uvPaths.Add(Path.Combine(paths.LocalAppData, @"uv\cache"));
            foreach (var path in uvPaths)
            {
                InspectDirectory(root, path, "uv 包缓存", SpaceHogCategory.DevCache, "开发缓存", "BadgeInfo",
                    "Python uv 工具的依赖与构建缓存。确认无运行中的 uv 任务后，可执行 uv 官方命令清理。",
                    "uv cache clean", report, seen, token, progress);
            }

            var nugetPaths = new List<string>();
            if (!String.IsNullOrWhiteSpace(paths.NugetPackages)) nugetPaths.Add(paths.NugetPackages);
            if (!String.IsNullOrWhiteSpace(paths.UserProfile)) nugetPaths.Add(Path.Combine(paths.UserProfile, @".nuget\packages"));
            foreach (var path in nugetPaths)
            {
                InspectDirectory(root, path, "NuGet 全局包缓存", SpaceHogCategory.DevCache, "开发缓存", "BadgeInfo",
                    ".NET / NuGet 本地包缓存。清理后下次编译项目会自动重新拉取依赖，建议使用 dotnet CLI 清理。",
                    "dotnet nuget locals all --clear", report, seen, token, progress);
            }

            var gradlePaths = new List<string>();
            var gradleHome = SafeTargetPath(root, paths.GradleHome);
            if (gradleHome != null) gradlePaths.Add(Path.Combine(gradleHome, "caches"));
            if (!String.IsNullOrWhiteSpace(paths.UserProfile)) gradlePaths.Add(Path.Combine(paths.UserProfile, @".gradle\caches"));
            foreach (var path in gradlePaths)
            {
                InspectDirectory(root, path, "Gradle 构建与依赖缓存", SpaceHogCategory.DevCache, "开发缓存", "BadgeInfo",
                    "Gradle 下载的依赖与构建缓存。清理前请先停止后台守护进程（gradle --stop），也可配置环境变量 GRADLE_USER_HOME 将缓存迁至其他磁盘。",
                    "gradle --stop", report, seen, token, progress);
            }

            var cargoPaths = new List<string>();
            var cargoHome = SafeTargetPath(root, paths.CargoHome);
            if (cargoHome != null) cargoPaths.Add(Path.Combine(cargoHome, "registry"));
            if (!String.IsNullOrWhiteSpace(paths.UserProfile)) cargoPaths.Add(Path.Combine(paths.UserProfile, @".cargo\registry"));
            foreach (var path in cargoPaths)
            {
                InspectDirectory(root, path, "Cargo Registry 缓存", SpaceHogCategory.DevCache, "开发缓存", "BadgeInfo",
                    "Rust Cargo 的 crate 索引与源码缓存（不含 .cargo\\bin 已安装工具）。确认无编译任务后可按需清理旧缓存，或通过环境变量 CARGO_HOME 迁至其他磁盘。",
                    null, report, seen, token, progress);
            }
        }

        private static void CheckChatData(string root, SpaceDiagnosticPaths paths, SpaceDiagnosticsReport report,
            HashSet<string> seen, CancellationToken token, Action<string> progress)
        {
            if (String.IsNullOrWhiteSpace(paths.Documents)) return;

            InspectDirectory(root, Path.Combine(paths.Documents, "WeChat Files"), "微信本地数据 (WeChat Files)",
                SpaceHogCategory.ChatData, "聊天数据", "BadgeNeutral",
                "微信聊天记录、图片与接收文件目录，请勿直接删除。建议在微信「设置 → 文件管理 → 更改」中将存储路径迁移到其他磁盘，或在微信内使用存储空间管理清理过期文件。",
                null, report, seen, token, progress);

            InspectDirectory(root, Path.Combine(paths.Documents, "xwechat_files"), "微信本地数据 (xwechat_files)",
                SpaceHogCategory.ChatData, "聊天数据", "BadgeNeutral",
                "微信 4.x 聊天记录、图片与接收文件目录，请勿直接删除。建议在微信「设置 → 文件管理」中迁移存储位置或使用内置存储空间管理清理。",
                null, report, seen, token, progress);

            InspectDirectory(root, Path.Combine(paths.Documents, "Tencent Files"), "QQ / TIM 本地数据 (Tencent Files)",
                SpaceHogCategory.ChatData, "聊天数据", "BadgeNeutral",
                "QQ / TIM 聊天记录与接收文件目录，请勿直接删除。建议在软件「设置 → 文件管理 → 更改目录」迁移存储位置，或通过内置存储空间管理清理缓存。",
                null, report, seen, token, progress);

            InspectDirectory(root, Path.Combine(paths.Documents, "WXWork"), "企业微信本地数据 (WXWork)",
                SpaceHogCategory.ChatData, "聊天数据", "BadgeNeutral",
                "企业微信本地聊天与工作文件目录，请勿直接删除。建议在企业微信「设置 → 文档/文件管理」中更改文件存储位置。",
                null, report, seen, token, progress);
        }

        private static void InspectSystemFile(string root, string filePath, string name, string advice, string command,
            SpaceDiagnosticsReport report, HashSet<string> seen, CancellationToken token, Action<string> progress)
        {
            token.ThrowIfCancellationRequested();
            var normalized = SafeTargetPath(root, filePath);
            if (normalized == null || !seen.Add(normalized)) return;
            var parent = Path.GetDirectoryName(normalized);
            var stats = new TraversalStats();
            if (String.IsNullOrEmpty(parent) || !ReachableDirectory(parent, stats, true))
            {
                Accumulate(report, stats);
                return;
            }
            Report(progress, name);
            FindData entry;
            var handle = FindFirstFileEx(NativePath(normalized), 1, out entry, 0, IntPtr.Zero, 0);
            if (handle == InvalidHandle)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != 2 && error != 3) stats.Errors++;
                Accumulate(report, stats);
                return;
            }
            try
            {
                if (entry.IsUnsafeLinkOrCloud)
                {
                    stats.Links++;
                    Accumulate(report, stats);
                    return;
                }
                if (entry.IsDirectory || entry.Length <= 0) return;
                report.Items.Add(new SpaceHogItem
                {
                    Name = name,
                    Path = normalized,
                    Bytes = entry.Length,
                    FileCount = 1,
                    IsDirectory = false,
                    Category = SpaceHogCategory.SystemFile,
                    CategoryLabel = "系统文件",
                    BadgeTheme = "BadgeWarning",
                    Advice = advice,
                    SuggestedCommand = command
                });
            }
            finally { FindClose(handle); }
        }

        private static void InspectDirectory(string root, string directoryPath, string name, SpaceHogCategory category,
            string categoryLabel, string badgeTheme, string advice, string command,
            SpaceDiagnosticsReport report, HashSet<string> seen, CancellationToken token, Action<string> progress)
        {
            token.ThrowIfCancellationRequested();
            var normalized = SafeTargetPath(root, directoryPath);
            if (normalized == null || !seen.Add(normalized)) return;
            var stats = new TraversalStats();
            if (!ReachableDirectory(normalized, stats, true))
            {
                Accumulate(report, stats);
                return;
            }
            Report(progress, name);
            long bytes = 0;
            long files = 0;
            var remaining = new Stack<string>();
            remaining.Push(normalized);
            while (remaining.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var folder = remaining.Pop();
                if (!DirectorySafe(folder, stats, false)) continue;
                Visit(folder, stats, token, (entry, path) =>
                {
                    if (entry.IsDirectory) remaining.Push(path);
                    else
                    {
                        bytes += entry.Length;
                        files++;
                    }
                });
            }
            Accumulate(report, stats);
            if (bytes <= 0 && files == 0) return;
            report.Items.Add(new SpaceHogItem
            {
                Name = name,
                Path = normalized,
                Bytes = bytes,
                FileCount = files,
                IsDirectory = true,
                Category = category,
                CategoryLabel = categoryLabel,
                BadgeTheme = badgeTheme,
                Advice = advice,
                SuggestedCommand = command,
                SkippedLinks = stats.Links,
                SkippedErrors = stats.Errors
            });
        }

        private static void Visit(string folder, TraversalStats stats, CancellationToken token, Action<FindData, string> yieldEntry)
        {
            token.ThrowIfCancellationRequested();
            FindData entry;
            var prefix = folder.TrimEnd('\\') + "\\";
            var handle = FindFirstFileEx(NativePath(prefix + "*"), 1, out entry, 0, IntPtr.Zero, 2);
            int last = Marshal.GetLastWin32Error();
            if (handle == InvalidHandle && last == 87)
            {
                handle = FindFirstFileEx(NativePath(prefix + "*"), 1, out entry, 0, IntPtr.Zero, 0);
                last = Marshal.GetLastWin32Error();
            }
            if (handle == InvalidHandle)
            {
                if (last != 2 && last != 3) stats.Errors++;
                return;
            }
            try
            {
                do
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Name == "." || entry.Name == "..") continue;
                    if (entry.IsUnsafeLinkOrCloud) stats.Links++;
                    else yieldEntry(entry, prefix + entry.Name);
                } while (FindNextFile(handle, out entry));
                last = Marshal.GetLastWin32Error();
                if (last != 18) stats.Errors++;
            }
            finally { FindClose(handle); }
        }

        private static bool ReachableDirectory(string path, TraversalStats stats, bool missingIsNormal)
        {
            var normalized = Path.GetFullPath(path);
            var root = Path.GetPathRoot(normalized);
            if (!DirectorySafe(root, stats, false)) return false;
            var cursor = root;
            foreach (var segment in normalized.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                cursor = Path.Combine(cursor, segment);
                if (!DirectorySafe(cursor, stats, missingIsNormal)) return false;
            }
            return true;
        }

        private static bool DirectorySafe(string path, TraversalStats stats, bool missingIsNormal)
        {
            uint attributes = GetFileAttributes(NativePath(path));
            if (attributes == InvalidAttributes)
            {
                int error = Marshal.GetLastWin32Error();
                if (!(missingIsNormal && (error == 2 || error == 3))) stats.Errors++;
                return false;
            }
            if ((attributes & (ReparsePointAttribute | CloudPlaceholderAttributes)) != 0)
            {
                stats.Links++;
                return false;
            }
            if ((attributes & DirectoryAttribute) != 0) return true;
            if (!missingIsNormal) stats.Errors++;
            return false;
        }

        private static string NormalizeRoot(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var full = Path.GetFullPath(path.Trim());
                return full.Length > 3 ? full.TrimEnd('\\') : full;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        private static string SafeTargetPath(string root, string candidate)
        {
            if (String.IsNullOrWhiteSpace(candidate)) return null;
            try
            {
                candidate = candidate.Trim();
                if (candidate.Length < 3 || candidate[1] != ':' || (candidate[2] != '\\' && candidate[2] != '/'))
                    return null;
                var normalized = Path.GetFullPath(candidate).TrimEnd('\\');
                var prefix = root.TrimEnd('\\') + "\\";
                if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
                return normalized;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        private static void Accumulate(SpaceDiagnosticsReport report, TraversalStats stats)
        {
            report.SkippedLinks += stats.Links;
            report.SkippedErrors += stats.Errors;
        }

        private static void Report(Action<string> progress, string text)
        {
            if (progress != null) progress(text);
        }

        private sealed class TraversalStats
        {
            public int Links;
            public int Errors;
        }

        private sealed class FolderDepth
        {
            public readonly string Path;
            public readonly int Depth;
            public FolderDepth(string path, int depth)
            {
                Path = path;
                Depth = depth;
            }
        }

        private static string NativePath(string path) { return @"\\?\" + path; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FindData
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow, Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateName;
            public bool IsDirectory { get { return (Attributes & DirectoryAttribute) != 0; } }
            public bool IsUnsafeLinkOrCloud { get { return (Attributes & (ReparsePointAttribute | CloudPlaceholderAttributes)) != 0; } }
            public long Length { get { return ((long)SizeHigh << 32) | SizeLow; } }
        }

        [DllImport("kernel32.dll", EntryPoint = "FindFirstFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileEx(string path, int level, out FindData data, int operation, IntPtr filter, int flags);
        [DllImport("kernel32.dll", EntryPoint = "FindNextFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFile(IntPtr handle, out FindData data);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr handle);
        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);
    }
}
