using System;
using System.Collections.Generic;
using System.IO;

namespace DiskDesk
{
    internal sealed class PortableDataImportResult
    {
        public string SourceDataDirectory { get; set; }
        public string TargetDataDirectory { get; set; }
        public int CopiedFiles { get; set; }
        public int SkippedConflicts { get; set; }
        public int SkippedUnsafe { get; set; }
        public readonly List<string> ImportedItems = new List<string>();
        public readonly List<string> ConflictItems = new List<string>();
        public readonly List<string> FailedItems = new List<string>();
        public readonly List<string> Details = new List<string>();
    }

    internal static class PortableDataImporter
    {
        private const FileAttributes UnsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline;
        private const uint CloudPlaceholderMask = 0x1000U | 0x40000U | 0x400000U;
        private static readonly string[] AllowedSubdirectories = new[]
        {
            "snapshots",
            "win32-migrations",
            "dev-cache-migrations"
        };

        public static PortableDataImportResult Import(string selectedFolder, string targetDataDirectory)
        {
            if (String.IsNullOrWhiteSpace(selectedFolder))
                throw new IOException("请选择包含旧便携版数据目录（data\\）的文件夹。");
            if (String.IsNullOrWhiteSpace(targetDataDirectory))
                throw new IOException("当前安装版数据目录无效。");

            var normSelected = NormalizeDirectoryPath(selectedFolder);
            EnsureSafeDirectory(normSelected, "所选源目录");

            var sourceDataDir = ResolveSourceDataDirectory(normSelected);
            var normTarget = NormalizeDirectoryPath(targetDataDirectory);

            if (PortableCopy.Within(sourceDataDir, normTarget) || PortableCopy.Within(normTarget, sourceDataDir))
                throw new IOException("所选源数据目录与当前数据目录相同或重叠，无需导入。");

            if (Directory.Exists(normTarget))
                EnsureSafeDirectory(normTarget, "当前目标数据目录");
            else
                Directory.CreateDirectory(normTarget);

            var result = new PortableDataImportResult
            {
                SourceDataDirectory = sourceDataDir,
                TargetDataDirectory = normTarget
            };

            for (int i = 0; i < AllowedSubdirectories.Length; i++)
            {
                var subName = AllowedSubdirectories[i];
                var srcSub = Path.Combine(sourceDataDir, subName);
                if (!Directory.Exists(srcSub)) continue;
                if (!IsSafeDirectory(srcSub))
                {
                    result.SkippedUnsafe++;
                    result.Details.Add("安全跳过非普通/重解析点目录：" + srcSub);
                    continue;
                }

                var dstSub = Path.Combine(normTarget, subName);
                string[] srcFiles;
                try
                {
                    if (Directory.Exists(dstSub))
                        EnsureSafeDirectory(dstSub, "目标子目录");
                    else
                        Directory.CreateDirectory(dstSub);
                    srcFiles = Directory.GetFiles(srcSub);
                }
                catch (IOException ex)
                {
                    result.FailedItems.Add(subName + "：" + ex.Message);
                    continue;
                }
                catch (UnauthorizedAccessException ex)
                {
                    result.FailedItems.Add(subName + "：" + ex.Message);
                    continue;
                }

                foreach (var srcFile in srcFiles)
                {
                    var name = Path.GetFileName(srcFile);
                    if (ShouldSkipTransientFile(name)) continue;
                    CopyPlainFileIfAbsent(srcFile, Path.Combine(dstSub, name), subName + "\\" + name, result);
                }
            }

            var srcAudit = Path.Combine(sourceDataDir, "cleanup-audit.json");
            if (File.Exists(srcAudit))
                CopyPlainFileIfAbsent(srcAudit, Path.Combine(normTarget, "cleanup-audit.json"), "cleanup-audit.json", result);

            return result;
        }

        private static string ResolveSourceDataDirectory(string normSelected)
        {
            var nestedData = Path.Combine(normSelected, "data");
            if (Directory.Exists(nestedData))
            {
                EnsureSafeDirectory(nestedData, "便携版 data 目录");
                if (HasAnyKnownData(nestedData)) return nestedData;
            }

            if (HasAnyKnownData(normSelected))
                return normSelected;

            throw new IOException("在所选目录中未检测到 DiskDesk 便携版数据（snapshots、win32-migrations、dev-cache-migrations 或 cleanup-audit.json）。");
        }

        private static bool HasAnyKnownData(string dataDir)
        {
            for (int i = 0; i < AllowedSubdirectories.Length; i++)
            {
                if (Directory.Exists(Path.Combine(dataDir, AllowedSubdirectories[i])))
                    return true;
            }
            return File.Exists(Path.Combine(dataDir, "cleanup-audit.json"));
        }

        private static void CopyPlainFileIfAbsent(string srcFile, string dstFile, string relativeLabel, PortableDataImportResult result)
        {
            if (!IsSafeRegularFile(srcFile))
            {
                result.SkippedUnsafe++;
                result.Details.Add("安全跳过重解析点或异常文件：" + srcFile);
                return;
            }
            if (File.Exists(dstFile) || Directory.Exists(dstFile))
            {
                result.SkippedConflicts++;
                result.ConflictItems.Add(relativeLabel);
                result.Details.Add("保留当前已有同名文件（未覆盖）：" + dstFile);
                return;
            }
            try
            {
                File.Copy(srcFile, dstFile, false);
                result.CopiedFiles++;
                result.ImportedItems.Add(relativeLabel);
            }
            catch (IOException ex)
            {
                result.FailedItems.Add(relativeLabel + "：" + ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                result.FailedItems.Add(relativeLabel + "：" + ex.Message);
            }
        }

        private static bool ShouldSkipTransientFile(string fileName)
        {
            if (String.IsNullOrEmpty(fileName)) return true;
            return fileName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".pending", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSafeDirectory(string path)
        {
            try
            {
                uint attrs = (uint)File.GetAttributes(path);
                if ((attrs & (uint)FileAttributes.Directory) == 0) return false;
                if ((attrs & (uint)UnsafeAttributes) != 0) return false;
                if ((attrs & CloudPlaceholderMask) != 0) return false;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool IsSafeRegularFile(string path)
        {
            try
            {
                uint attrs = (uint)File.GetAttributes(path);
                if ((attrs & (uint)FileAttributes.Directory) != 0) return false;
                if ((attrs & (uint)UnsafeAttributes) != 0) return false;
                if ((attrs & CloudPlaceholderMask) != 0) return false;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void EnsureSafeDirectory(string path, string label)
        {
            if (!Directory.Exists(path))
                throw new IOException(label + "不存在：" + path);
            uint attrs = (uint)File.GetAttributes(path);
            if ((attrs & (uint)UnsafeAttributes) != 0 || (attrs & CloudPlaceholderMask) != 0)
                throw new IOException(label + "包含重解析点或云盘占位属性，出于安全已拒绝操作：" + path);
        }

        private static string NormalizeDirectoryPath(string value)
        {
            var full = Path.GetFullPath(value.Trim().Replace('/', '\\'));
            return full.Length > 3 ? full.TrimEnd('\\') : full;
        }
    }
}
