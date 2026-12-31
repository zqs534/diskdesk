using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DiskDesk
{
    internal sealed class Win32MigrationPlan
    {
        private readonly string appKey, appName, version, publisher, registeredPath;
        private readonly CopyPlan layout;
        private readonly CopyObject sourceRoot, targetParent;
        private readonly Dictionary<string, PortableCopy.ReadStamp> entries;
        public string Source { get { return layout.Source; } }
        public string Destination { get { return layout.Destination; } }
        public long Bytes { get { return layout.Bytes; } }
        public int FileCount { get { return layout.FileCount; } }
        public int DirectoryCount { get { return layout.Entries.Count - layout.FileCount; } }
        public long Available { get { return layout.Available; } }
        public string Block { get { return layout.Block; } }
        public bool UsesManualPath { get { return String.IsNullOrWhiteSpace(registeredPath); } }
        internal string AppKey { get { return appKey; } }
        internal string AppName { get { return appName; } }
        internal string Version { get { return version; } }
        internal string Publisher { get { return publisher; } }
        internal string Fingerprint { get { return PortableCopy.Fingerprint(entries); } }
        internal CopyPlan CopyLayout { get { return layout; } }
        internal string SourceKey { get { return sourceRoot.Key; } }

        private Win32MigrationPlan(InstalledApp app, CopyPlan plan, CancellationToken token)
        {
            appKey = app.Key;
            appName = app.Name;
            version = app.Version;
            publisher = app.Publisher;
            registeredPath = app.Location ?? "";
            layout = plan;
            sourceRoot = CopyObject.ReadPath(Source, true);
            targetParent = CopyObject.ReadPath(plan.Parent, true);
            if (Block == null) entries = PortableCopy.ReadSourceStamps(plan, token);
            CheckRoots();
            if (Block == null) PortableCopy.ConfirmDestination(plan);
        }

        public static Win32MigrationPlan Create(IReadOnlyList<InstalledApp> apps, string key, string manualSource, string target, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var app = FindApp(apps, key);
            var registered = Normalize(app.Location);
            if (!String.IsNullOrWhiteSpace(app.Location) && registered == null)
                throw new IOException("安装登记未提供有效的本地目录。");
            if (registered != null && !String.IsNullOrWhiteSpace(manualSource) &&
                !SamePath(registered, PortableCopy.LocalPath(manualSource)))
                throw new IOException("已登记安装目录，请使用该目录生成预览。");
            var source = PortableCopy.LocalPath(registered ?? manualSource);
            CheckSourceScope(apps, app.Key, source);
            var layout = PortableCopy.Prepare(source, target, token);
            CheckConflicts(apps, app.Key, layout.Destination);
            return new Win32MigrationPlan(app, layout, token);
        }

        public void Verify(IReadOnlyList<InstalledApp> apps, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Block != null) throw new IOException(Block);
            VerifyRegistration(apps);
            CheckRoots();
            var current = PortableCopy.Prepare(Source, layout.Parent, token);
            if (current.Block != null) throw new IOException(current.Block);
            VerifyTree(Source, true, token);
            CheckRoots();
            PortableCopy.ConfirmDestination(current);
        }

        internal void VerifyRegistration(IReadOnlyList<InstalledApp> apps)
        {
            var app = FindApp(apps, appKey);
            if (app.Name != appName || app.Version != version || app.Publisher != publisher ||
                !SamePath(app.Location ?? "", registeredPath))
                throw new IOException("安装登记已变化，请重新读取软件并生成预览。");
            CheckSourceScope(apps, appKey, Source);
            CheckConflicts(apps, appKey, Destination);
        }

        internal void VerifyTree(string root, bool sameFiles, CancellationToken token)
        {
            var fresh = PortableCopy.ReadTreeStamps(root, token);
            if (entries.Count != fresh.Count) throw new IOException("文件或目录清单已变化，请重新生成预览。");
            foreach (var saved in entries)
            {
                token.ThrowIfCancellationRequested();
                PortableCopy.ReadStamp now;
                if (!fresh.TryGetValue(saved.Key, out now) || !(sameFiles ? saved.Value.Matches(now) : saved.Value.SameContent(now)))
                    throw new IOException("安装目录内容已变化，请重新生成预览：" + saved.Key);
            }
        }

        internal void CheckRoots()
        {
            if (!sourceRoot.SameObject(CopyObject.ReadPath(Source, true)) ||
                !targetParent.SameObject(CopyObject.ReadPath(layout.Parent, true)))
                throw new IOException("安装目录或目标父目录已被替换，请重新生成预览。");
        }

        internal static bool TrySplitAppKey(string key, out string hive, out string view, out string id)
        {
            hive = null;
            view = null;
            id = null;
            if (String.IsNullOrEmpty(key)) return false;
            int first = key.IndexOf('|');
            if (first <= 0) return false;
            hive = key.Substring(0, first);
            string rest = key.Substring(first + 1);
            int second = rest.IndexOf('|');
            if (second > 0)
            {
                string candidateView = rest.Substring(0, second);
                if (String.Equals(candidateView, "Registry64", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(candidateView, "Registry32", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(candidateView, "Default", StringComparison.OrdinalIgnoreCase))
                {
                    view = candidateView;
                    id = rest.Substring(second + 1);
                    return !String.IsNullOrWhiteSpace(id);
                }
            }
            id = rest;
            return !String.IsNullOrWhiteSpace(id);
        }

        internal static bool MatchesAppKey(string appKey, string expectedKey)
        {
            if (String.IsNullOrEmpty(appKey) || String.IsNullOrEmpty(expectedKey)) return false;
            if (String.Equals(appKey, expectedKey, StringComparison.OrdinalIgnoreCase)) return true;
            // Backwards compatibility for legacy 2-part receipts (hive|id) against 3-part keys (hive|view|id),
            // recognizing only explicit registry view tokens so IDs containing '|' or trailing spaces stay intact.
            string appHive, appView, appId;
            string expHive, expView, expId;
            if (!TrySplitAppKey(appKey, out appHive, out appView, out appId) ||
                !TrySplitAppKey(expectedKey, out expHive, out expView, out expId))
                return false;
            if (expView != null || appView == null) return false;
            return String.Equals(appHive, expHive, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(appId, expId, StringComparison.OrdinalIgnoreCase);
        }

        internal static InstalledApp FindApp(IReadOnlyList<InstalledApp> apps, string key)
        {
            if (apps == null || String.IsNullOrWhiteSpace(key) ||
                apps.Any(item => item == null || String.IsNullOrWhiteSpace(item.Key)))
                throw new IOException("软件安装登记不完整，请重新读取软件列表。");
            var matching = apps.Where(app => MatchesAppKey(app.Key, key)).Take(2).ToArray();
            if (matching.Length != 1) throw new IOException("无法唯一确认软件安装登记，请重新读取软件列表。");
            return matching[0];
        }

        internal static void CheckSourceScope(IReadOnlyList<InstalledApp> apps, string key, string source)
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!String.IsNullOrEmpty(windows) && PortableCopy.Within(windows, source))
                throw new IOException("请选择单个软件的目录。Windows 系统目录不适用。");
            var shared = new[] { Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86 };
            if (shared.Select(folder => Environment.GetFolderPath(folder)).Where(path => path.Length != 0)
                .Any(path => PortableCopy.Within(path, source)))
                throw new IOException("请选择单个软件的目录。共享程序目录不适用。");
            var roots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData };
            if (roots.Any(folder => SamePath(Environment.GetFolderPath(folder), source)) || SamePath(Path.GetTempPath().TrimEnd('\\'), source))
                throw new IOException("请选择单个软件的目录。系统、用户或临时文件根目录不适用。");
            CheckConflicts(apps, key, source);
        }

        internal static void CheckConflicts(IReadOnlyList<InstalledApp> apps, string key, params string[] folders)
        {
            foreach (var other in apps.Where(app => !SamePath(app.Key, key)))
            {
                var path = Normalize(other.Location);
                if (path != null && path.Length > 3 && folders.Any(folder => PortableCopy.Within(path, folder) || PortableCopy.Within(folder, path)))
                    throw new IOException("目录范围与另一项安装登记重叠：" + other.Name);
            }
        }

        internal static string Normalize(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            value = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"')).Replace('/', '\\');
            if (value.Length < 3 || !Char.IsLetter(value[0]) || value[1] != ':' || value[2] != '\\') return null;
            try { return Path.GetFullPath(value).TrimEnd('\\'); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        private static bool SamePath(string first, string second)
        {
            return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }
    }
}
