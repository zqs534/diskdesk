using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DiskDesk
{
    internal enum CacheFormat { None, BlockIndex, BlockData, SimpleEntry, BlockExternal }

    internal static class ChromiumCache
    {
        public const string Category = "pure-cache";
        public const string Title = "纯缓存";
        public const string Rule = "Chrome、Edge 的网页缓存、JS/WASM 代码缓存与 GPU 缓存。只列出校验通过的缓存文件，清理前请关闭对应浏览器。";
        public const string ElectronCategory = "electron-cache";
        public const string ElectronTitle = "Electron 应用缓存";
        public const string ElectronRule = "VS Code、Discord、Slack、Obsidian、飞书等 Electron 应用的 Cache / Code Cache / CachedData / GPUCache 可再生缓存。仅列出校验通过的缓存文件，清理前请关闭对应应用。";

        private sealed class ElectronAppSpec
        {
            public readonly string Folder, Title, Processes, ProcessLabel;
            public ElectronAppSpec(string folder, string title, string processes, string processLabel)
            {
                Folder = folder;
                Title = title;
                Processes = processes;
                ProcessLabel = processLabel;
            }
        }

        private static readonly ElectronAppSpec[] ElectronApps = new[]
        {
            new ElectronAppSpec("Code", "VS Code 缓存", "Code", "VS Code"),
            new ElectronAppSpec("discord", "Discord 缓存", "Discord", "Discord"),
            new ElectronAppSpec("Slack", "Slack 缓存", "slack", "Slack"),
            new ElectronAppSpec("obsidian", "Obsidian 缓存", "Obsidian", "Obsidian"),
            new ElectronAppSpec("Feishu", "飞书缓存", "Feishu|Lark", "飞书"),
            new ElectronAppSpec("Lark", "Lark 缓存", "Lark|Feishu", "Lark"),
            new ElectronAppSpec("LarkShell", "飞书内核缓存", "Feishu|Lark|LarkShell", "飞书")
        };

        private static readonly string[] BrowserCacheSubfolders = new[]
        {
            @"Cache\Cache_Data",
            @"Code Cache\js",
            @"Code Cache\wasm",
            "GPUCache"
        };

        private static readonly string[] ElectronCacheSubfolders = new[]
        {
            @"Cache\Cache_Data",
            "Cache",
            @"Code Cache\js",
            @"Code Cache\wasm",
            "GPUCache"
        };

        public static IEnumerable<CleanupSource> Sources(DiskScanner scanner, string drive, string local, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(local)) yield break;
            foreach (var path in BrowserSources(scanner, drive, Path.Combine(local, @"Google\Chrome\User Data"), "Chrome 网页缓存", "chrome", token))
                yield return path;
            foreach (var path in BrowserSources(scanner, drive, Path.Combine(local, @"Microsoft\Edge\User Data"), "Edge 网页缓存", "msedge", token))
                yield return path;
        }

        public static IEnumerable<CleanupSource> ElectronSources(string drive, string roaming, CancellationToken token,
            bool includeMissing = false, DiskScanner scanner = null)
        {
            if (String.IsNullOrWhiteSpace(roaming)) yield break;
            foreach (var app in ElectronApps)
            {
                token.ThrowIfCancellationRequested();
                var appRoot = Path.Combine(roaming, app.Folder);
                if (!includeMissing && !DirectoryExistsOnDrive(drive, appRoot)) continue;
                foreach (var sub in ElectronCacheSubfolders)
                {
                    token.ThrowIfCancellationRequested();
                    var cachePath = Path.Combine(appRoot, sub);
                    yield return new CleanupSource(ElectronCategory, app.Title, cachePath, app.Processes,
                        CleanupSourceKind.ElectronCache, app.ProcessLabel);
                }
                if (String.Equals(app.Folder, "Code", StringComparison.OrdinalIgnoreCase))
                {
                    var cachedData = Path.Combine(appRoot, "CachedData");
                    if (includeMissing)
                    {
                        yield return new CleanupSource(ElectronCategory, app.Title, cachedData, app.Processes,
                            CleanupSourceKind.ElectronCache, app.ProcessLabel);
                    }
                    else if (DirectoryExistsOnDrive(drive, cachedData))
                    {
                        foreach (var verDir in (scanner ?? new DiskScanner()).ChildFolders(drive, cachedData, token))
                        {
                            token.ThrowIfCancellationRequested();
                            yield return new CleanupSource(ElectronCategory, app.Title, verDir, app.Processes,
                                CleanupSourceKind.ElectronCache, app.ProcessLabel);
                            var jsDir = Path.Combine(verDir, @"chrome\js");
                            if (DirectoryExistsOnDrive(drive, jsDir))
                                yield return new CleanupSource(ElectronCategory, app.Title, jsDir, app.Processes,
                                    CleanupSourceKind.ElectronCache, app.ProcessLabel);
                            var wasmDir = Path.Combine(verDir, @"chrome\wasm");
                            if (DirectoryExistsOnDrive(drive, wasmDir))
                                yield return new CleanupSource(ElectronCategory, app.Title, wasmDir, app.Processes,
                                    CleanupSourceKind.ElectronCache, app.ProcessLabel);
                        }
                    }
                }
            }
        }

        private static bool DirectoryExistsOnDrive(string drive, string path)
        {
            return DiskScanner.IsWithin(drive, path) && DiskScanner.LocalDirectoryChain(path);
        }

        private static IEnumerable<CleanupSource> BrowserSources(DiskScanner scanner, string drive, string userData, string title,
            string process, CancellationToken token)
        {
            foreach (var folder in scanner.ChildFolders(drive, userData, token))
            {
                var profile = Path.GetFileName(folder);
                if (!String.Equals(profile, "Default", StringComparison.OrdinalIgnoreCase) &&
                    !(profile.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) &&
                      profile.Length > 8 && profile.Skip(8).All(character => character >= '0' && character <= '9'))) continue;
                foreach (var sub in BrowserCacheSubfolders)
                {
                    token.ThrowIfCancellationRequested();
                    yield return new CleanupSource(Category, title, Path.Combine(folder, sub), process);
                }
            }
        }

        public static CacheFormat Format(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return CacheFormat.None;
            string name = Path.GetFileName(path);
            if (String.Equals(name, "index", StringComparison.OrdinalIgnoreCase)) return CacheFormat.BlockIndex;
            if (name.Length == 6 && name.StartsWith("data_", StringComparison.OrdinalIgnoreCase) &&
                name[5] >= '0' && name[5] <= '3') return CacheFormat.BlockData;
            if (name.Length == 18 && name[16] == '_' && (name[17] == '0' || name[17] == '1') &&
                name.Take(16).All(Uri.IsHexDigit)) return CacheFormat.SimpleEntry;
            if (name.Length == 8 && name.StartsWith("f_", StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(name.Substring(2), "000000", StringComparison.Ordinal) &&
                name.Skip(2).All(Uri.IsHexDigit)) return CacheFormat.BlockExternal;
            return CacheFormat.None;
        }

        internal sealed class BlockCacheOwnership
        {
            public readonly string Directory;
            public readonly FileIdentity IndexIdentity;
            public readonly Dictionary<string, FileIdentity> BlockIdentities;
            public readonly HashSet<string> ReferencedExternals;
            public readonly bool ExcludedRankings;

            public BlockCacheOwnership(string directory, FileIdentity indexIdentity,
                Dictionary<string, FileIdentity> blockIdentities, HashSet<string> referencedExternals, bool excludedRankings)
            {
                Directory = directory;
                IndexIdentity = indexIdentity;
                BlockIdentities = blockIdentities;
                ReferencedExternals = referencedExternals;
                ExcludedRankings = excludedRankings;
            }

            public bool ContainsExternal(string filePath)
            {
                if (String.IsNullOrWhiteSpace(filePath) || String.IsNullOrEmpty(Directory) ||
                    ReferencedExternals == null || Format(filePath) != CacheFormat.BlockExternal) return false;
                int split = filePath.LastIndexOf('\\');
                if (split < 3 || !String.Equals(filePath.Substring(0, split), Directory.TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase)) return false;
                return ReferencedExternals.Contains(filePath.Substring(split + 1));
            }

            public bool VerifyUnchanged()
            {
                return VerifyUnchanged(null);
            }

            public bool VerifyUnchanged(HashSet<string> expectedDeletedBlocks)
            {
                if (!DiskScanner.LocalDirectoryChain(Directory)) return false;
                for (int number = 0; number <= 3; number++)
                {
                    if (number == 0 && ExcludedRankings) continue;
                    string optional = Path.Combine(Directory, "data_" + number);
                    if (!BlockIdentities.ContainsKey(optional) && !ConfirmPathAbsent(optional)) return false;
                }
                FileIdentity currentIndex;
                if (!FileIdentity.Read(Path.Combine(Directory, "index"), out currentIndex, CacheFormat.BlockIndex) ||
                    !currentIndex.Matches(IndexIdentity))
                    return false;
                foreach (var kv in BlockIdentities)
                {
                    if (expectedDeletedBlocks != null && expectedDeletedBlocks.Contains(kv.Key))
                    {
                        if (!ConfirmPathAbsent(kv.Key)) return false;
                        continue;
                    }
                    FileIdentity currentBlock;
                    if (!FileIdentity.Read(kv.Key, out currentBlock, CacheFormat.BlockData) ||
                        !currentBlock.Matches(kv.Value))
                        return false;
                }
                return true;
            }

            internal static bool ConfirmPathAbsent(string path)
            {
                if (String.IsNullOrEmpty(path) || DiskScanner.LocalScanPath(path) != path) return false;
                string full = @"\\?\" + path;
                uint attrs = GetFileAttributesNative(full);
                if (attrs != 0xFFFFFFFFU) return false;
                int err = Marshal.GetLastWin32Error();
                return err == 2; // ERROR_FILE_NOT_FOUND only. Losing the parent cannot establish ownership.
            }

            [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern uint GetFileAttributesNative(string path);
        }

        public static bool HasVerifiedBlockIndex(string directory)
        {
            BlockCacheOwnership ignored;
            return TryReadBlockOwnership(directory, out ignored);
        }

        public static bool TryReadBlockOwnership(string directory, out BlockCacheOwnership ownership)
        {
            ownership = null;
            if (!DiskScanner.LocalDirectoryChain(directory)) return false;
            var indexPath = Path.Combine(directory, "index");
            byte[] idxBytes;
            FileIdentity idxId;
            if (!FileIdentity.TryReadBytesVerified(indexPath, CacheFormat.BlockIndex, 64 * 1024 * 1024, out idxBytes, out idxId))
                return false;
            if (idxBytes.Length < 368) return false;
            int numEntries = BitConverter.ToInt32(idxBytes, 8);
            int lastFile = BitConverter.ToInt32(idxBytes, 16);
            int tableLen = BitConverter.ToInt32(idxBytes, 28);
            if (numEntries < 0 || lastFile < 0 || tableLen < 16 || (tableLen & (tableLen - 1)) != 0)
                return false;
            if (368L + (long)tableLen * 4L > idxBytes.Length) return false;

            var blockIdentities = new Dictionary<string, FileIdentity>(StringComparer.OrdinalIgnoreCase);
            // data_0 stores rankings, not EntryStore chains. Preserve an unverified rankings file and its index.
            var rankings = Path.Combine(directory, "data_0");
            bool excludedRankings = false;
            if (!BlockCacheOwnership.ConfirmPathAbsent(rankings))
            {
                FileIdentity rankingId;
                if (FileIdentity.Read(rankings, out rankingId, CacheFormat.BlockData))
                    blockIdentities.Add(rankings, rankingId);
                else excludedRankings = true;
            }
            var blockBuffers = new Dictionary<int, byte[]>();
            int entryCapacity = 0;
            for (int n = 1; n <= 3; n++)
            {
                var blockPath = Path.Combine(directory, "data_" + n);
                if (BlockCacheOwnership.ConfirmPathAbsent(blockPath))
                {
                    if (n == 1) return false;
                    continue;
                }
                byte[] hdr;
                FileIdentity blockId;
                if (!FileIdentity.TryReadHeaderVerified(blockPath, CacheFormat.BlockData, 32, out hdr, out blockId))
                    return false;
                short thisFile = BitConverter.ToInt16(hdr, 8);
                int entrySize = BitConverter.ToInt32(hdr, 12);
                int blockEntries = BitConverter.ToInt32(hdr, 16);
                int maxEntries = BitConverter.ToInt32(hdr, 20);
                if (thisFile != n || entrySize <= 0 || blockEntries < 0 || maxEntries <= 0) return false;
                if (n == 1)
                {
                    if (entrySize != 256 || numEntries > blockEntries) return false;
                    entryCapacity = maxEntries;
                }
                blockIdentities[blockPath] = blockId;
                if (entrySize == 256)
                {
                    byte[] fullBlock;
                    FileIdentity fullId;
                    if (!FileIdentity.TryReadBytesVerified(blockPath, CacheFormat.BlockData, 128 * 1024 * 1024, out fullBlock, out fullId) ||
                        !fullId.Matches(blockId))
                        return false;
                    blockBuffers[n] = fullBlock;
                }
            }
            if (!blockBuffers.ContainsKey(1)) return false;

            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // EntryStore may occupy one to four adjacent blocks. No two chains can own the same block.
            var visited = new bool[entryCapacity];
            int steps = 0;
            for (int i = 0; i < tableLen; i++)
            {
                uint addr = BitConverter.ToUInt32(idxBytes, 368 + i * 4);
                while (addr != 0)
                {
                    if (++steps > numEntries || (addr & 0xFC000000U) != 0xA0000000U) return false;
                    int fileNum = (int)((addr >> 16) & 0xFF);
                    byte[] buf;
                    if (!blockBuffers.TryGetValue(fileNum, out buf)) return false;
                    int block = (int)(addr & 0xFFFF);
                    int span = 1 + (int)((addr >> 24) & 3);
                    if (block + span > entryCapacity) return false;
                    for (int part = block; part < block + span; part++)
                    {
                        if (visited[part]) return false;
                        visited[part] = true;
                    }
                    long off = 8192L + (long)block * 256L;
                    if (off + span * 256L > buf.Length) return false;

                    CollectExternalFileName(BitConverter.ToUInt32(buf, (int)off + 0x24), lastFile, referenced);
                    CollectExternalFileName(BitConverter.ToUInt32(buf, (int)off + 0x38), lastFile, referenced);
                    CollectExternalFileName(BitConverter.ToUInt32(buf, (int)off + 0x3C), lastFile, referenced);
                    CollectExternalFileName(BitConverter.ToUInt32(buf, (int)off + 0x40), lastFile, referenced);
                    CollectExternalFileName(BitConverter.ToUInt32(buf, (int)off + 0x44), lastFile, referenced);

                    addr = BitConverter.ToUInt32(buf, (int)off + 4);
                }
            }
            if (steps != numEntries) return false;
            ownership = new BlockCacheOwnership(directory, idxId, blockIdentities, referenced, excludedRankings);
            return true;
        }

        private static void CollectExternalFileName(uint addr, int lastFile, HashSet<string> referenced)
        {
            if ((addr & 0xFF000000U) != 0x80000000U) return;
            uint fileNumber = addr & 0x00FFFFFFU;
            if (fileNumber == 0) return;
            if (fileNumber > (uint)lastFile) return;
            referenced.Add("f_" + fileNumber.ToString("x6"));
        }

        internal static bool IsBlockCacheFormat(CacheFormat format)
        {
            return format == CacheFormat.BlockIndex || format == CacheFormat.BlockData || format == CacheFormat.BlockExternal;
        }

        public static int HeaderLength(CacheFormat format)
        {
            if (format == CacheFormat.SimpleEntry) return 24;
            if (format == CacheFormat.BlockIndex || format == CacheFormat.BlockData) return 32;
            return 0;
        }

        public static bool Verify(CacheFormat format, string path, long length, byte[] header)
        {
            if (header == null || Format(path) != format) return false;
            if (format == CacheFormat.SimpleEntry)
                return header.Length >= 24 && length >= 24 && BitConverter.ToUInt64(header, 0) == 0xfcfb6d1ba7725c30UL;
            if (header.Length < 32) return false;
            uint magic = BitConverter.ToUInt32(header, 0);
            uint version = BitConverter.ToUInt32(header, 4);
            if (format == CacheFormat.BlockIndex)
            {
                if (length < 368 || magic != 0xc103cac3U || (version != 0x20000 && version != 0x20001 && version != 0x30000))
                    return false;
                int numEntries = BitConverter.ToInt32(header, 8);
                int lastFile = BitConverter.ToInt32(header, 16);
                int tableLen = BitConverter.ToInt32(header, 28);
                return numEntries >= 0 && lastFile >= 0 && tableLen >= 16 && (tableLen & (tableLen - 1)) == 0 &&
                    368L + (long)tableLen * 4L <= length;
            }
            if (format == CacheFormat.BlockData)
            {
                if (length < 8192 || magic != 0xc104cac3U || (version != 0x20000 && version != 0x30000))
                    return false;
                string name = Path.GetFileName(path);
                if (String.IsNullOrEmpty(name) || name.Length != 6) return false;
                int expectedNum = name[5] - '0';
                int expectedEntrySize = ExpectedBlockEntrySize(expectedNum);
                if (expectedEntrySize <= 0) return false;
                short thisFile = BitConverter.ToInt16(header, 8);
                int entrySize = BitConverter.ToInt32(header, 12);
                int blockEntries = BitConverter.ToInt32(header, 16);
                int maxEntries = BitConverter.ToInt32(header, 20);
                // The header has an 80-byte fixed part and a one-bit-per-block allocation map.
                return thisFile == expectedNum && entrySize == expectedEntrySize && blockEntries >= 0 &&
                    maxEntries > 0 && maxEntries <= (8192 - 80) * 8 && blockEntries <= maxEntries &&
                    8192L + (long)blockEntries * entrySize <= length;
            }
            return false;
        }

        private static int ExpectedBlockEntrySize(int num)
        {
            if (num == 0) return 36;
            if (num == 1) return 256;
            if (num == 2) return 1024;
            if (num == 3) return 4096;
            return 0;
        }

        public static bool IsBrowserRunning(string name)
        {
            var processes = Process.GetProcessesByName(name);
            try { return processes.Length != 0; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }
}
