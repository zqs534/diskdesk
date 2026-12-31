using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace DiskDesk
{
    internal static class RecycleItems
    {
        private static readonly Guid FolderId = new Guid("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");
        private static readonly Guid EnumHandler = new Guid("94F60519-2850-4924-AA5A-D15E84868039");
        private static readonly Guid FileOperationClass = new Guid("3AD05575-8857-4850-9277-11B85BDB8E09");
        private const uint FileSystemPath = 0x80058000;
        private const uint ParsingPath = 0x80028000;
        // Silent, no prompts, no connected items, no recursion and no copy hooks.
        private const uint OperationFlags = 0x00803414;

        public static int Collect(CleanupSource source, CancellationToken token, List<CleanupFile> files)
        {
            token.ThrowIfCancellationRequested();
            string prefix;
            using (var user = WindowsIdentity.GetCurrent())
            {
                if (user.User == null) throw new IOException("无法识别当前 Windows 用户。");
                prefix = Path.Combine(source.Path, user.User.Value).TrimEnd('\\') + "\\";
            }
            IShellItem folder = null;
            IEnumShellItems enumeration = null;
            int skipped = 0;
            try
            {
                var folderId = FolderId;
                Guid interfaceId = typeof(IShellItem).GUID;
                Check(SHGetKnownFolderItem(ref folderId, 0, IntPtr.Zero, ref interfaceId, out folder));
                if (folder == null) throw new IOException("Windows 未返回回收站目录。");
                var binding = EnumHandler;
                var enumId = typeof(IEnumShellItems).GUID;
                Check(folder.BindToHandler(IntPtr.Zero, ref binding, ref enumId, out enumeration));
                if (enumeration == null) throw new IOException("Windows 未返回回收站枚举器。");
                for (;;)
                {
                    token.ThrowIfCancellationRequested();
                    IShellItem item = null;
                    try
                    {
                        uint received;
                        int hr = enumeration.Next(1, out item, out received);
                        Check(hr);
                        if (received == 0 || item == null) break;
                        var path = Name(item, FileSystemPath) ?? Name(item, ParsingPath);
                        if (path == null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var stored = path.Substring(prefix.Length);
                        if (stored.Length <= 2 || !stored.StartsWith("$R", StringComparison.OrdinalIgnoreCase) ||
                            stored.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || DiskScanner.LocalScanPath(path) != path)
                        {
                            skipped++;
                            continue;
                        }
                        FileIdentity identity;
                        var id = FileIdentity.Read(path, out identity) ? CaptureId(item) : null;
                        if (id == null)
                        {
                            skipped++;
                            continue;
                        }
                        var display = Name(item, 0) ?? stored;
                        int separator = display.LastIndexOf('\\');
                        var label = separator < 0 ? display : display.Substring(separator + 1);
                        var location = separator < 0 ? source.Name : source.Name + " · " + display;
                        files.Add(new CleanupFile(source, label, path, identity, id, location));
                    }
                    finally { Release(item); }
                }
            }
            finally
            {
                try { Release(enumeration); }
                finally { Release(folder); }
            }
            return skipped;
        }

        internal static bool ValidIdentifier(byte[] bytes)
        {
            // A nonempty ITEMIDLIST has length-prefixed SHITEMIDs and exactly one final null USHORT.
            if (bytes == null || bytes.Length < 5 || bytes.Length > 65536) return false;
            int offset = 0;
            while (offset <= bytes.Length - 2)
            {
                int size = bytes[offset] | (bytes[offset + 1] << 8);
                if (size == 0) return offset > 0 && offset == bytes.Length - 2;
                if (size < 3 || size > bytes.Length - offset - 2) return false;
                offset += size;
            }
            return false;
        }

        public static string Delete(CleanupFile file, Func<string> check, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (file == null || check == null) return "回收站清理参数无效";
            var captured = file.RecycleId;
            if (!ValidIdentifier(captured)) return "回收站标识已损坏";
            FileIdentity identity;
            if (!FileIdentity.Read(file.Path, out identity) || !identity.Matches(file.Identity)) return "回收站文件已变化或无法读取";
            var id = Marshal.AllocCoTaskMem(captured.Length);
            IShellItem item = null;
            IFileOperation operation = null;
            try
            {
                Marshal.Copy(captured, 0, id, captured.Length);
                Guid interfaceId = typeof(IShellItem).GUID;
                Check(SHCreateItemFromIDList(id, ref interfaceId, out item));
                if (item == null) return "无法核实 Windows 回收站项目";
                var path = Name(item, FileSystemPath) ?? Name(item, ParsingPath);
                if (!String.Equals(path, file.Path, StringComparison.Ordinal)) return "Windows 返回的回收站位置已变化";
                operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(FileOperationClass, true));
                Check(operation.SetOperationFlags(OperationFlags));
                Check(operation.DeleteItem(item, IntPtr.Zero));
                var blocked = check();
                if (blocked != null) return blocked;
                if (!FileIdentity.Read(file.Path, out identity) || !identity.Matches(file.Identity))
                    return "回收站文件已变化或无法读取";
                token.ThrowIfCancellationRequested();
                Check(operation.PerformOperations());
                bool aborted;
                Check(operation.GetAnyOperationsAborted(out aborted));
                if (aborted) return "Windows 跳过了此回收站文件";
                try { File.GetAttributes(file.Path); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                return "Windows 未确认删除此回收站文件";
            }
            finally
            {
                try { Release(operation); }
                finally
                {
                    try { Release(item); }
                    finally { Marshal.FreeCoTaskMem(id); }
                }
            }
        }

        private static string Name(IShellItem item, uint format)
        {
            IntPtr pointer;
            int hr = item.GetDisplayName(format, out pointer);
            try { return hr < 0 || pointer == IntPtr.Zero ? null : Marshal.PtrToStringUni(pointer); }
            finally { if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer); }
        }

        private static byte[] CaptureId(IShellItem item)
        {
            IntPtr pointer;
            int hr = SHGetIDListFromObject(item, out pointer);
            try
            {
                if (hr < 0 || pointer == IntPtr.Zero) return null;
                uint size = ILGetSize(pointer);
                if (size < 2 || size > 65536) return null;
                var id = new byte[size];
                Marshal.Copy(pointer, id, 0, id.Length);
                return ValidIdentifier(id) ? id : null;
            }
            finally { if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer); }
        }

        private static void Check(int hr) { if (hr < 0) throw new COMException("Windows 外壳操作未完成。", hr); }
        private static void Release(object item) { if (item != null) Marshal.ReleaseComObject(item); }

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderItem(ref Guid folder, uint flags, IntPtr token, ref Guid iid, out IShellItem item);
        [DllImport("shell32.dll")]
        private static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out IntPtr id);
        [DllImport("shell32.dll")]
        private static extern uint ILGetSize(IntPtr id);
        [DllImport("shell32.dll")]
        private static extern int SHCreateItemFromIDList(IntPtr id, ref Guid iid, out IShellItem item);

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IEnumShellItems enumeration);
            [PreserveSig] int GetParent(out IShellItem parent);
            [PreserveSig] int GetDisplayName(uint format, out IntPtr name);
        }

        [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumShellItems
        {
            [PreserveSig] int Next(uint amount, out IShellItem item, out uint received);
        }

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation
        {
            [PreserveSig] int Advise(IntPtr sink, out uint cookie);
            [PreserveSig] int Unadvise(uint cookie);
            [PreserveSig] int SetOperationFlags(uint flags);
            [PreserveSig] int SetProgressMessage(IntPtr text);
            [PreserveSig] int SetProgressDialog(IntPtr dialog);
            [PreserveSig] int SetProperties(IntPtr properties);
            [PreserveSig] int SetOwnerWindow(IntPtr hwnd);
            [PreserveSig] int ApplyPropertiesToItem(IntPtr item);
            [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
            [PreserveSig] int RenameItem(IntPtr item, IntPtr name, IntPtr sink);
            [PreserveSig] int RenameItems(IntPtr items, IntPtr name);
            [PreserveSig] int MoveItem(IntPtr item, IntPtr destination, IntPtr name, IntPtr sink);
            [PreserveSig] int MoveItems(IntPtr items, IntPtr destination);
            [PreserveSig] int CopyItem(IntPtr item, IntPtr destination, IntPtr name, IntPtr sink);
            [PreserveSig] int CopyItems(IntPtr items, IntPtr destination);
            [PreserveSig] int DeleteItem(IShellItem item, IntPtr sink);
            [PreserveSig] int DeleteItems(IntPtr items);
            [PreserveSig] int NewItem(IntPtr destination, uint attributes, IntPtr name, IntPtr template, IntPtr sink);
            [PreserveSig] int PerformOperations();
            [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
        }
    }
}
