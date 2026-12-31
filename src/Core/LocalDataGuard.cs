using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace DiskDesk
{
    // Pin existing parent directories against rename while using a path-based atomic publish.
    internal sealed class LocalDataGuard : IDisposable
    {
        private readonly Stack<SafeFileHandle> pinned = new Stack<SafeFileHandle>();

        internal static LocalDataGuard PinParents(string file, bool create)
        {
            if (DiskScanner.LocalScanPath(file) != file || String.IsNullOrEmpty(file) || file.Length <= 3)
                throw new IOException("数据文件路径不是规范本地路径。");
            var guard = new LocalDataGuard();
            try
            {
                int offset = 3;
                while ((offset = file.IndexOf('\\', offset)) >= 0)
                {
                    string parent = file.Substring(0, offset++);
                    uint attributes;
                    try { attributes = CopyObject.GetRawAttributes(parent); }
                    catch (FileNotFoundException)
                    {
                        if (!create) throw;
                        Directory.CreateDirectory(parent);
                        attributes = CopyObject.GetRawAttributes(parent);
                    }
                    catch (DirectoryNotFoundException)
                    {
                        if (!create) throw;
                        Directory.CreateDirectory(parent);
                        attributes = CopyObject.GetRawAttributes(parent);
                    }
                    if ((attributes & (0x400U | 0x1000U | 0x40000U | 0x400000U | 0x10U)) != 0x10U)
                        throw new IOException("数据目录是链接、云占位或非常规目录。");
                    var handle = CopyObject.PinDirectory(parent);
                    guard.pinned.Push(handle);
                    if (!FileIdentity.DirectoryStreamsSafe(handle)) throw new IOException("数据目录含附加流或无法核实。");
                }
                return guard;
            }
            catch
            {
                guard.Dispose();
                throw;
            }
        }

        // Only a missing component is an empty history. Unsafe or inaccessible paths must block writes.
        internal static LocalDataGuard TryPinDirectory(string directory)
        {
            if (String.IsNullOrEmpty(directory) || DiskScanner.LocalScanPath(directory) != directory)
                throw new IOException("数据目录路径无效。");
            try { return PinParents(Path.Combine(directory, ".probe"), false); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        // Callers hold the parent directory. Access errors and stale entries are not absence.
        internal static FileStream OpenOptionalRead(string file)
        {
            uint attributes;
            try { attributes = CopyObject.GetRawAttributes(file); }
            catch (FileNotFoundException) { return null; }
            if (!CleanupAttributes.ArtifactFile(attributes))
                throw new IOException("数据文件不是普通本地文件：" + file);
            return FileIdentity.OpenLocalDataRead(file);
        }

        internal static LocalDataGuard AcquireLock(string file)
        {
            var guard = PinParents(file, true);
            try
            {
                guard.pinned.Push(FileIdentity.OpenLocalLock(file));
                return guard;
            }
            catch
            {
                guard.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            while (pinned.Count != 0) pinned.Pop().Dispose();
        }
    }
}
