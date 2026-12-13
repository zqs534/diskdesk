using System;
using System.IO;

namespace DiskDesk
{
    internal sealed class AppDataLocation
    {
        public string DataDirectory { get; private set; }
        public bool IsInstalledMode { get; private set; }
        public string ModeLabel
        {
            get { return IsInstalledMode ? AppDataPaths.InstalledModeLabel : AppDataPaths.PortableModeLabel; }
        }
        public string SnapshotsDirectory
        {
            get { return Path.Combine(DataDirectory, "snapshots"); }
        }

        public AppDataLocation(string dataDirectory, bool isInstalledMode)
        {
            DataDirectory = dataDirectory;
            IsInstalledMode = isInstalledMode;
        }
    }

    internal static class AppDataPaths
    {
        public const string InstalledMarkerFileName = "installed.marker";
        public const string PortableModeLabel = "绿色便携模式";
        public const string InstalledModeLabel = "已安装模式";

        public static string ResolveDataDirectory(string baseDir, string localAppData, string programFiles, string programFilesX86)
        {
            return Resolve(baseDir, localAppData, programFiles, programFilesX86).DataDirectory;
        }

        public static AppDataLocation Resolve(string baseDir, string localAppData, string programFiles, string programFilesX86,
            Func<string, bool> markerExists = null)
        {
            var normBase = NormalizeDir(baseDir);
            var checkMarker = markerExists ?? File.Exists;
            bool hasMarker = !String.IsNullOrEmpty(normBase) &&
                SafeMarkerExists(checkMarker, Path.Combine(normBase, InstalledMarkerFileName));

            string normLocal = NormalizeDir(localAppData);
            string localPrograms = String.IsNullOrEmpty(normLocal) ? null : Path.Combine(normLocal, "Programs");
            bool inInstallDir = !String.IsNullOrEmpty(normBase) &&
                (IsWithin(programFiles, normBase) ||
                 IsWithin(programFilesX86, normBase) ||
                 IsWithin(localPrograms, normBase));

            if ((hasMarker || inInstallDir) && !String.IsNullOrEmpty(normLocal))
                return new AppDataLocation(Path.Combine(normLocal, "DiskDesk", "data"), true);

            return new AppDataLocation(String.IsNullOrEmpty(normBase) ? "data" : Path.Combine(normBase, "data"), false);
        }

        public static AppDataLocation ResolveCurrent()
        {
            return Resolve(
                AppDomain.CurrentDomain.BaseDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        }

        private static bool SafeMarkerExists(Func<string, bool> checkMarker, string path)
        {
            try { return checkMarker(path); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool IsWithin(string root, string candidate)
        {
            var normRoot = NormalizeDir(root);
            if (String.IsNullOrEmpty(normRoot) || String.IsNullOrEmpty(candidate)) return false;
            return PortableCopy.Within(normRoot, candidate);
        }

        private static string NormalizeDir(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return "";
            var trimmed = path.Trim().Replace('/', '\\');
            try { trimmed = Path.GetFullPath(trimmed); }
            catch (ArgumentException) { }
            catch (IOException) { }
            return trimmed.Length > 3 ? trimmed.TrimEnd('\\') : trimmed;
        }
    }
}
