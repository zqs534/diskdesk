using System;
using System.Collections.Generic;
using System.IO;

namespace DiskDesk
{
    internal sealed class CacheReview
    {
        internal long Bytes, Files;
        internal int Skipped;
        internal bool Consistent;
    }

    // Deliberately separate from CleanupSource. No package directory can enter the delete plan.
    internal sealed class PackageCache
    {
        internal readonly string Manager, Title, Path, Advice, Command, Migration;

        private PackageCache(string manager, string title, string path, string advice, string command, string migration)
        {
            Manager = manager;
            Title = title;
            Path = path;
            Advice = advice;
            Command = command;
            Migration = migration;
        }

        internal static IEnumerable<PackageCache> Catalog(string root, SpaceDiagnosticPaths p)
        {
            var result = new List<PackageCache>();
            Add(result, p.LocalAppData, @"pip\Cache", "pip", "pip 包缓存",
                "先用 py -m pip cache dir 核对当前解释器的缓存位置。清理后需要重新下载。", "py -m pip cache purge", p.PipCache, "pip");
            Add(result, p.LocalAppData, @"uv\cache", "uv", "uv 包缓存",
                "先用 uv cache dir 核对路径。prune 会移除未使用缓存和集中存放的项目环境，后续可能需要重建。", "uv cache prune", p.UvCache, "uv");
            foreach (var home in new[] { p.LocalAppData, p.AppData })
                Add(result, home, "npm-cache", "npm", "npm 包缓存",
                    "用 npm config get cache 核对位置。通常只需 npm cache verify，确需腾出空间时再清空。", "npm cache clean --force", p.NpmCache);
            const string pnpmAdvice = "用 pnpm store path 核对当前存储。项目可能共享硬链接，只由 pnpm 回收未引用的包。";
            Add(result, p.LocalAppData, @"pnpm\store", "pnpm", "pnpm 全局包存储", pnpmAdvice, "pnpm store prune", p.PnpmStore);
            Add(result, p.LocalAppData, "pnpm-store", "pnpm", "pnpm 旧版存储", pnpmAdvice, "pnpm store prune", p.PnpmStore);
            foreach (var home in new[] { p.UserProfile, root })
                Add(result, home, ".pnpm-store", "pnpm", "pnpm 旧版存储", pnpmAdvice, "pnpm store prune", p.PnpmStore);
            Add(result, p.LocalAppData, @"Yarn\Cache", "yarn", "Yarn Classic 全局缓存",
                "仅适用于 Yarn 1。先用 yarn cache dir 核对。新版同名命令可能清理项目缓存。", "yarn cache clean", p.YarnCache);
            Add(result, p.UserProfile, @".yarn\berry\cache", "yarn", "Yarn Modern 全局镜像",
                "仅适用于支持 --mirror 的 Yarn。先用 yarn config get globalFolder 核对，不操作项目的 .yarn/cache。", "yarn cache clean --mirror", p.YarnCache);
            Add(result, p.UserProfile, @".nuget\packages", "nuget", "NuGet 全局包缓存",
                "先用 dotnet nuget locals global-packages --list 核对。确认私有源和离线包可恢复。", "dotnet nuget locals global-packages --clear", p.NugetPackages, "nuget");
            Add(result, p.UserProfile, @".cargo\registry", "cargo", "Cargo Registry 缓存",
                "注册表可能包含离线构建所需的源码。由 Cargo 自动回收。cargo clean 只清项目产物，不适合此目录。", null, null, "cargo");
            Add(result, p.UserProfile, @".m2\repository", "maven", "Maven 本地仓库",
                "可能包含仅本地安装的构件。先备份，在可信项目中核对 settings.xml 与依赖清单。此命令针对项目依赖并会重新解析，不能保证释放空间。",
                "mvn dependency:purge-local-repository", null);
            Add(result, p.UserProfile, @".gradle\caches", "gradle", "Gradle 构建与依赖缓存",
                "Gradle 定期回收旧缓存。先核对 GRADLE_USER_HOME，必要时自行执行 gradle --stop。停止守护进程不会清空缓存。",
                null, null, "gradle");
            return result;
        }

        private static void Add(List<PackageCache> list, string home, string suffix, string manager, string title,
            string advice, string command, string configured, string migration = null)
        {
            if (String.IsNullOrWhiteSpace(home) || home.Length < 3 || home[1] != ':' || home[2] != '\\' ||
                home.IndexOf(':', 2) >= 0 || home.IndexOf('/') >= 0) return;
            string path = home.TrimEnd('\\') + "\\" + suffix;
            foreach (var segment in path.Substring(3).Split('\\'))
                if (segment.Length == 0 || segment.EndsWith(".", StringComparison.Ordinal) ||
                    segment.EndsWith(" ", StringComparison.Ordinal)) return;
            // An environment variable must never expand the allowlist to an arbitrary folder.
            if (!String.IsNullOrWhiteSpace(configured) && !String.Equals(configured.TrimEnd('\\'), path, StringComparison.OrdinalIgnoreCase))
            {
                advice += " 环境变量另有指定，已停用命令复制。";
                command = null;
            }
            list.Add(new PackageCache(manager, title, path, advice, command, migration));
        }
    }
}
