using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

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
        private const uint InvalidFileAttributes = 0xffffffffU;
        private const uint DirectoryAttribute = (uint)FileAttributes.Directory;
        private const uint UnsafeAttributesMask = (uint)(FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline);
        private const uint CloudPlaceholderMask = 0x1000U | 0x40000U | 0x400000U;
        private const uint GenericReadAccess = 0x80000000U;
        private const uint ShareRead = 1U;
        private const uint OpenExisting = 3U;
        private const uint OpenReparsePoint = 0x00200000U;
        private static readonly string[] AllowedSubdirectories = new[]
        {
            "snapshots",
            "win32-migrations",
            "dev-cache-migrations"
        };

        public static PortableDataImportResult Import(string selectedFolder, string targetDataDirectory,
            IUserEnvironmentStore environment = null)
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
            {
                EnsureNearestExistingAncestorSafe(normTarget, "当前目标数据目录");
                Directory.CreateDirectory(normTarget);
            }

            var result = new PortableDataImportResult
            {
                SourceDataDirectory = sourceDataDir,
                TargetDataDirectory = normTarget
            };
            var importedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var conflictSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

                // Publish status markers only for receipts accepted in this import.
                Array.Sort(srcFiles, StringComparer.OrdinalIgnoreCase);
                var names = new HashSet<string>(srcFiles, StringComparer.OrdinalIgnoreCase);
                foreach (var srcFile in srcFiles)
                {
                    var name = Path.GetFileName(srcFile);
                    if (ShouldSkipTransientFile(name)) continue;
                    var label = subName + "\\" + name;
                    bool migration = subName != "snapshots";
                    if (migration && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                        names.Contains(srcFile + ".cleaned") && names.Contains(srcFile + ".restored"))
                    {
                        result.SkippedUnsafe++;
                        result.Details.Add("迁移标记互斥，已跳过整组记录：" + label);
                        continue;
                    }
                    if (migration && !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        var extension = Path.GetExtension(name).ToLowerInvariant();
                        var baseLabel = Path.ChangeExtension(label, null);
                        if ((extension != ".cleaned" && extension != ".restored") ||
                            !baseLabel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        {
                            result.SkippedUnsafe++;
                            result.Details.Add("已跳过无对应新记录的标记或未知文件：" + label);
                            continue;
                        }
                        if (conflictSet.Contains(baseLabel) || importedSet.Contains(baseLabel))
                        {
                            if (TryCompleteMarker(srcFile, Path.Combine(dstSub, name), extension, environment, result, label))
                                continue;
                            result.SkippedConflicts++;
                            result.ConflictItems.Add(label);
                            conflictSet.Add(label);
                            result.Details.Add("无法核实迁移状态或标记冲突，已跳过伴随标记：" + label);
                            continue;
                        }
                        result.SkippedUnsafe++;
                        result.Details.Add("已跳过无对应记录的标记：" + label);
                        continue;
                    }
                    CopyPlainFileIfAbsent(srcFile, Path.Combine(dstSub, name), label, result, importedSet, conflictSet,
                        migration && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                }
            }

            var srcAudit = Path.Combine(sourceDataDir, "cleanup-audit.json");
            if (File.Exists(srcAudit))
                CopyPlainFileIfAbsent(srcAudit, Path.Combine(normTarget, "cleanup-audit.json"), "cleanup-audit.json", result, importedSet, conflictSet);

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

        private static void CopyPlainFileIfAbsent(string srcFile, string dstFile, string relativeLabel, PortableDataImportResult result,
            HashSet<string> importedSet, HashSet<string> conflictSet, bool receipt = false)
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
                conflictSet.Add(relativeLabel);
                result.Details.Add("保留当前已有同名文件（未覆盖）：" + dstFile);
                return;
            }
            try
            {
                if (receipt) ImportReceipt(srcFile, dstFile);
                else CopySafePlainFile(srcFile, dstFile);
                result.CopiedFiles++;
                result.ImportedItems.Add(relativeLabel);
                importedSet.Add(relativeLabel);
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

        private static FileStream OpenPlainReadStream(string source, bool exclusive = false)
        {
            var handle = CreateFile(@"\\?\" + source, GenericReadAccess, exclusive ? 0U : ShareRead, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 5) throw new UnauthorizedAccessException("无权访问源文件：" + source);
                throw new IOException("无法安全打开源文件（错误 " + err + "）：" + source);
            }
            try
            {
                ByHandle info;
                if (!GetFileInformationByHandle(handle, out info))
                    throw new IOException("无法核实源文件句柄属性：" + source);
                if ((info.Attributes & (DirectoryAttribute | UnsafeAttributesMask | CloudPlaceholderMask)) != 0)
                    throw new IOException("源文件包含重解析点、云占位符或非常规文件属性：" + source);

                var stream = new FileStream(handle, FileAccess.Read, 4096, false);
                try
                {
                    CopyObject.ReadStream(stream, source);
                    return stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static bool Absent(string path)
        {
            try { File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
        }

        private static bool TryCompleteMarker(string source, string target, string extension,
            IUserEnvironmentStore environment, PortableDataImportResult result, string label)
        {
            string oldRecord = Path.ChangeExtension(source, null);
            string localRecord = Path.ChangeExtension(target, null);
            string opposite = extension == ".cleaned" ? ".restored" : ".cleaned";
            try
            {
                if (!IsSafeRegularFile(source) || !IsSafeRegularFile(oldRecord) || !IsSafeRegularFile(localRecord) ||
                    !Absent(target) || !Absent(oldRecord + opposite) || !Absent(localRecord + opposite)) return false;
                using (var original = OpenPlainReadStream(oldRecord))
                using (var local = OpenPlainReadStream(localRecord, true))
                {
                    if (original.Length == 0 || original.Length > 65536 || original.Length != local.Length) return false;
                    for (long i = 0; i < original.Length; i++)
                        if (original.ReadByte() != local.ReadByte()) return false;
                    local.Position = 0;
                    Guid id;
                    if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(localRecord), "N", out id)) return false;
                    string folder = Path.GetDirectoryName(localRecord);
                    Func<bool> matches;
                    if (Path.GetFileName(folder) == "win32-migrations")
                    {
                        var item = new Win32Migration(folder, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
                            .ReadReceipt(id, local);
                        matches = () => Win32Migration.MatchesImportedOutcome(item, extension == ".cleaned");
                    }
                    else
                    {
                        if (extension != ".restored") return false;
                        var item = DevCacheMigration.ValidateImport(local, localRecord);
                        var store = environment ?? new WindowsUserEnvironmentStore();
                        matches = () => String.Equals(store.Get(item.EnvVar),
                            item.HadPreviousValue ? item.PreviousValue : null, StringComparison.Ordinal);
                    }
                    if (!matches()) return false;
                    CopySafePlainFile(source, target, () =>
                    {
                        if (!Absent(oldRecord + opposite) || !Absent(localRecord + opposite) || !matches())
                            throw new IOException("回执状态已变化，未补写标记。");
                    });
                }
                result.CopiedFiles++;
                result.ImportedItems.Add(label);
                return true;
            }
            catch (Exception error)
            {
                result.FailedItems.Add(label + "：无法核实或补齐状态标记：" + error.Message);
                return true;
            }
        }

        private static void CopySafePlainFile(string source, string target, Action beforePublish = null)
        {
            var folder = Path.GetDirectoryName(target);
            EnsureSafeDirectory(folder, "目标目录");
            var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            using (var input = OpenPlainReadStream(source))
            {
                input.Position = 0;
                using (var output = new FileStream(temp, FileMode.CreateNew,
                    System.Security.AccessControl.FileSystemRights.Modify,
                    FileShare.None, 4096, FileOptions.None))
                {
                    try
                    {
                        input.CopyTo(output);
                        output.Flush(true);
                        if (beforePublish != null) beforePublish();
                        CopyObject.PublishReceipt(output, temp, target);
                    }
                    catch
                    {
                        CopyObject.DiscardStagedReceipt(output, temp);
                        throw;
                    }
                }
            }
        }

        private static void ImportReceipt(string source, string target)
        {
            var folder = Path.GetDirectoryName(target);
            EnsureSafeDirectory(folder, "目标迁移记录目录");
            var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            using (var input = OpenPlainReadStream(source))
            {
                Guid id;
                if (input.Length > 65536 || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(target), "N", out id))
                    throw new IOException("迁移记录大小或文件名无效。");
                try
                {
                    if (Path.GetFileName(folder) == "win32-migrations")
                        new Win32Migration(folder, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
                            .ReadReceipt(id, input);
                    else DevCacheMigration.ValidateImport(input, target);
                }
                catch (Exception error)
                {
                    throw new IOException("迁移记录未通过校验：" + error.Message, error);
                }
                // Copy from the same pinned handle that was validated.
                input.Position = 0;
                using (var output = new FileStream(temp, FileMode.CreateNew,
                    System.Security.AccessControl.FileSystemRights.Modify,
                    FileShare.None, 4096, FileOptions.None))
                {
                    try
                    {
                        input.CopyTo(output);
                        output.Flush(true);
                        CopyObject.PublishReceipt(output, temp, target);
                    }
                    catch
                    {
                        CopyObject.DiscardStagedReceipt(output, temp);
                        throw;
                    }
                }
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
                uint attrs = GetFileAttributes(@"\\?\" + path);
                if (attrs == InvalidFileAttributes) return false;
                if ((attrs & DirectoryAttribute) == 0) return false;
                if ((attrs & UnsafeAttributesMask) != 0) return false;
                if ((attrs & CloudPlaceholderMask) != 0) return false;
                return true;
            }
            catch (ArgumentException) { return false; }
        }

        private static bool IsSafeRegularFile(string path)
        {
            try
            {
                uint attrs = GetFileAttributes(@"\\?\" + path);
                if (attrs == InvalidFileAttributes) return false;
                if ((attrs & DirectoryAttribute) != 0) return false;
                if ((attrs & UnsafeAttributesMask) != 0) return false;
                if ((attrs & CloudPlaceholderMask) != 0) return false;
                return true;
            }
            catch (ArgumentException) { return false; }
        }

        private static void EnsureNearestExistingAncestorSafe(string path, string label)
        {
            var cursor = NormalizeDirectoryPath(path);
            while (!String.IsNullOrEmpty(cursor) && cursor.Length > 3)
            {
                if (Directory.Exists(cursor))
                {
                    EnsureSafeDirectory(cursor, label);
                    return;
                }
                var parent = Path.GetDirectoryName(cursor);
                if (String.IsNullOrEmpty(parent) || String.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                    break;
                cursor = parent.TrimEnd('\\');
            }
        }

        private static void EnsureSafeDirectory(string path, string label)
        {
            var cursor = NormalizeDirectoryPath(path);
            if (!Directory.Exists(cursor))
                throw new IOException(label + "不存在：" + path);
            while (!String.IsNullOrEmpty(cursor) && cursor.Length > 3)
            {
                uint attrs = GetFileAttributes(@"\\?\" + cursor);
                if (attrs == InvalidFileAttributes || (attrs & DirectoryAttribute) == 0)
                    throw new IOException(label + "或其祖先目录无法访问或不是普通目录：" + cursor);
                if ((attrs & UnsafeAttributesMask) != 0 || (attrs & CloudPlaceholderMask) != 0)
                    throw new IOException(label + "或其祖先目录包含重解析点或云盘占位属性，出于安全已拒绝操作：" + cursor);
                var parent = Path.GetDirectoryName(cursor);
                if (String.IsNullOrEmpty(parent) || String.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                    break;
                cursor = parent.TrimEnd('\\');
            }
        }

        private static string NormalizeDirectoryPath(string value)
        {
            var full = Path.GetFullPath(value.Trim().Replace('/', '\\'));
            return full.Length > 3 ? full.TrimEnd('\\') : full;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandle
        {
            public uint Attributes;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandle info);
    }
}
