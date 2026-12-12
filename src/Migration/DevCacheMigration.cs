using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace DiskDesk
{
    internal interface IUserEnvironmentStore
    {
        string Get(string name);
        void Set(string name, string value);
    }

    internal sealed class WindowsUserEnvironmentStore : IUserEnvironmentStore
    {
        public string Get(string name)
        {
            return Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        }

        public void Set(string name, string value)
        {
            Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User);
        }
    }

    internal sealed class DevCacheEnvironmentPaths
    {
        public string LocalAppData { get; set; }
        public string UserProfile { get; set; }

        public static DevCacheEnvironmentPaths FromEnvironment()
        {
            return new DevCacheEnvironmentPaths
            {
                LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
        }
    }

    internal sealed class DevCacheSpec
    {
        public readonly string ToolId;
        public readonly string ToolName;
        public readonly string EnvVar;
        public readonly string DefaultFolderName;
        public readonly string RelativeDefaultSubpath;
        public readonly bool UseLocalAppData;
        public readonly string Description;

        public DevCacheSpec(string toolId, string toolName, string envVar, string defaultFolderName,
            string relativeDefaultSubpath, bool useLocalAppData, string description)
        {
            ToolId = toolId;
            ToolName = toolName;
            EnvVar = envVar;
            DefaultFolderName = defaultFolderName;
            RelativeDefaultSubpath = relativeDefaultSubpath;
            UseLocalAppData = useLocalAppData;
            Description = description;
        }

        public string DisplayLabel
        {
            get { return ToolName + " (" + EnvVar + ")"; }
        }
    }

    internal sealed class DevCacheMigrationPlan
    {
        public readonly DevCacheSpec Spec;
        public readonly string Source;
        public readonly string TargetParent;
        public readonly string Destination;
        public readonly string PreviousValue;
        public readonly bool HadPreviousValue;
        public readonly long Bytes;
        public readonly int FileCount;
        public readonly long Available;
        public readonly string Block;
        internal readonly CopyPlan CopyPlan;

        public DevCacheMigrationPlan(DevCacheSpec spec, string source, string targetParent, string destination,
            bool hadPreviousValue, string previousValue, long bytes, int fileCount, long available,
            string block, CopyPlan copyPlan)
        {
            Spec = spec;
            Source = source;
            TargetParent = targetParent;
            Destination = destination;
            HadPreviousValue = hadPreviousValue;
            PreviousValue = previousValue;
            Bytes = bytes;
            FileCount = fileCount;
            Available = available;
            Block = block;
            CopyPlan = copyPlan;
        }
    }

    [DataContract]
    internal sealed class DevCacheMigrationReceipt
    {
        [DataMember] public string Id { get; private set; }
        [DataMember] public string ToolId { get; private set; }
        [DataMember] public string ToolName { get; private set; }
        [DataMember] public string EnvVar { get; private set; }
        [DataMember] public string PreviousValue { get; private set; }
        [DataMember] public bool HadPreviousValue { get; private set; }
        [DataMember] public string Source { get; private set; }
        [DataMember] public string Destination { get; private set; }
        [DataMember] public long Bytes { get; private set; }
        [DataMember] public int FileCount { get; private set; }
        [DataMember] public string MigratedAtUtc { get; private set; }
        [DataMember] public string Status { get; set; }
        [DataMember] public string RestoredAtUtc { get; set; }

        [IgnoreDataMember] public string ReceiptPath { get; internal set; }
        [IgnoreDataMember] public bool Superseded { get; internal set; }

        [IgnoreDataMember]
        public bool Restored
        {
            get
            {
                return !String.IsNullOrEmpty(RestoredAtUtc) ||
                    String.Equals(Status, "Restored", StringComparison.OrdinalIgnoreCase);
            }
        }

        [IgnoreDataMember] public bool CanRollback { get { return !Restored && !Superseded; } }
        [IgnoreDataMember] public string Size { get { return Units.Size(Bytes); } }
        [IgnoreDataMember]
        public string StatusLabel
        {
            get
            {
                if (Restored) return "已回滚环境变量";
                if (Superseded) return "已被后续配置覆盖（不可回滚）";
                return "已生效";
            }
        }
        [IgnoreDataMember] public string PreviousDisplay { get { return HadPreviousValue ? PreviousValue : "（原未设置）"; } }

        [IgnoreDataMember]
        public string MigratedLocalTime
        {
            get
            {
                DateTime parsed;
                if (!String.IsNullOrEmpty(MigratedAtUtc) &&
                    DateTime.TryParseExact(MigratedAtUtc, "o", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out parsed))
                    return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                return MigratedAtUtc ?? "";
            }
        }

        public DevCacheMigrationReceipt(string id, DevCacheMigrationPlan plan, string migratedAtUtc)
        {
            Id = id;
            ToolId = plan.Spec.ToolId;
            ToolName = plan.Spec.ToolName;
            EnvVar = plan.Spec.EnvVar;
            PreviousValue = plan.PreviousValue;
            HadPreviousValue = plan.HadPreviousValue;
            Source = plan.Source;
            Destination = plan.Destination;
            Bytes = plan.Bytes;
            FileCount = plan.FileCount;
            MigratedAtUtc = migratedAtUtc;
            Status = "Applied";
        }

        public override string ToString()
        {
            return ToolName + " (" + EnvVar + ") -> " + Destination;
        }
    }

    internal sealed class DevCacheMigration
    {
        private static readonly DevCacheSpec[] SupportedSpecs = new[]
        {
            new DevCacheSpec("pip", "pip 包缓存", "PIP_CACHE_DIR", "pip-cache", @"pip\Cache", true,
                "重定向 Python pip 下载缓存目录。请确认当前没有正在执行的 pip 安装任务。"),
            new DevCacheSpec("uv", "uv 包缓存", "UV_CACHE_DIR", "uv-cache", @"uv\cache", true,
                "重定向 Python uv 依赖与构建缓存目录。请确认当前没有运行中的 uv 进程。"),
            new DevCacheSpec("nuget", "NuGet 全局包缓存", "NUGET_PACKAGES", "nuget-packages", @".nuget\packages", false,
                "重定向 .NET NuGet 全局包目录。迁移后建议重启 Visual Studio / Rider 或终端。"),
            new DevCacheSpec("cargo", "Cargo 主目录", "CARGO_HOME", "cargo-home", ".cargo", false,
                "重定向 Rust Cargo 主目录（含 registry 与工具链配置）。迁移前请先停止 cargo 编译任务。"),
            new DevCacheSpec("gradle", "Gradle 用户目录", "GRADLE_USER_HOME", "gradle-home", ".gradle", false,
                "重定向 Gradle 用户目录与构建缓存。迁移前请先运行 gradle --stop 停止后台守护进程。")
        };

        private readonly string receiptsDirectory;
        private readonly IUserEnvironmentStore envStore;
        private readonly DevCacheEnvironmentPaths paths;
        private readonly Func<string, long> freeSpaceOverride;

        public DevCacheMigration(string receiptsDirectory, IUserEnvironmentStore envStore = null,
            DevCacheEnvironmentPaths paths = null, Func<string, long> freeSpaceOverride = null)
        {
            if (String.IsNullOrWhiteSpace(receiptsDirectory)) throw new ArgumentNullException("receiptsDirectory");
            this.receiptsDirectory = receiptsDirectory;
            this.envStore = envStore ?? new WindowsUserEnvironmentStore();
            this.paths = paths ?? DevCacheEnvironmentPaths.FromEnvironment();
            this.freeSpaceOverride = freeSpaceOverride;
        }

        public static IReadOnlyList<DevCacheSpec> Specs()
        {
            return SupportedSpecs;
        }

        public static DevCacheSpec FindSpec(string toolId)
        {
            if (String.IsNullOrWhiteSpace(toolId)) return null;
            return SupportedSpecs.FirstOrDefault(spec =>
                spec.ToolId.Equals(toolId.Trim(), StringComparison.OrdinalIgnoreCase) ||
                spec.EnvVar.Equals(toolId.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public string CurrentEnvValue(DevCacheSpec spec)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            var value = envStore.Get(spec.EnvVar);
            return String.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        public string DefaultSource(DevCacheSpec spec)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            var root = spec.UseLocalAppData ? paths.LocalAppData : paths.UserProfile;
            if (String.IsNullOrWhiteSpace(root)) return null;
            return Path.Combine(root, spec.RelativeDefaultSubpath);
        }

        public string ResolveSource(DevCacheSpec spec)
        {
            var current = CurrentEnvValue(spec);
            return current ?? DefaultSource(spec);
        }

        public DevCacheMigrationPlan Prepare(string toolId, string targetParent, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var spec = FindSpec(toolId);
            if (spec == null) throw new ArgumentException("不支持的开发缓存类型：" + toolId, "toolId");

            var previousValue = CurrentEnvValue(spec);
            bool hadPreviousValue = !String.IsNullOrEmpty(previousValue);
            var rawSource = hadPreviousValue ? previousValue : DefaultSource(spec);
            string source = rawSource ?? "";
            string normalizedParent = targetParent ?? "";
            string destination = "";

            try
            {
                if (String.IsNullOrWhiteSpace(rawSource))
                    return BlockedPlan(spec, "", normalizedParent, "", hadPreviousValue, previousValue, "无法确定当前缓存目录路径。");
                source = PortableCopy.LocalPath(rawSource);
                if (String.IsNullOrWhiteSpace(targetParent))
                    return BlockedPlan(spec, source, "", "", hadPreviousValue, previousValue, "请选择目标目录。");
                normalizedParent = PortableCopy.LocalPath(targetParent);
                destination = Path.Combine(normalizedParent, spec.DefaultFolderName);

                var targetRoot = Path.GetPathRoot(normalizedParent);
                var drive = new DriveInfo(targetRoot);
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    return BlockedPlan(spec, source, normalizedParent, destination, hadPreviousValue, previousValue, "目标位置必须位于本地固定磁盘。");

                if (PortableCopy.Within(source, normalizedParent) ||
                    PortableCopy.Within(source, destination) ||
                    PortableCopy.Within(destination, source))
                {
                    return BlockedPlan(spec, source, normalizedParent, destination, hadPreviousValue, previousValue, "源目录与目标目录不能重叠或互为父子目录。");
                }

                var copyPlan = PortableCopy.PrepareNamed(source, normalizedParent, spec.DefaultFolderName, token);
                long available = freeSpaceOverride != null ? freeSpaceOverride(targetRoot) : copyPlan.Available;
                bool isFat32 = drive.DriveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase);
                string block = ResolveBlock(copyPlan, available, freeSpaceOverride != null, isFat32);

                return new DevCacheMigrationPlan(spec, source, normalizedParent, copyPlan.Destination,
                    hadPreviousValue, previousValue, copyPlan.Bytes, copyPlan.FileCount, available, block, copyPlan);
            }
            catch (IOException error)
            {
                return BlockedPlan(spec, source, normalizedParent, destination, hadPreviousValue, previousValue, error.Message);
            }
        }

        public DevCacheMigrationReceipt Execute(DevCacheMigrationPlan plan, CancellationToken token, Action<string> progress = null)
        {
            token.ThrowIfCancellationRequested();
            if (plan == null) throw new ArgumentNullException("plan");
            if (plan.Block != null || plan.CopyPlan == null)
                throw new IOException(plan.Block ?? "当前迁移方案无法执行。");

            using (LockReceipts())
            {
                var targetRoot = Path.GetPathRoot(plan.TargetParent);
                var drive = new DriveInfo(targetRoot);
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    throw new IOException("目标位置必须位于本地固定磁盘。");
                if (PortableCopy.Within(plan.Source, plan.TargetParent) ||
                    PortableCopy.Within(plan.Source, plan.Destination) ||
                    PortableCopy.Within(plan.Destination, plan.Source))
                    throw new IOException("源目录与目标目录不能重叠或互为父子目录。");

                PortableCopy.Execute(plan.CopyPlan, token, progress);

                var id = Guid.NewGuid().ToString("N");
                var receiptPath = ReceiptPath(id);
                var receipt = new DevCacheMigrationReceipt(id, plan, DateTime.UtcNow.ToString("o"));
                receipt.ReceiptPath = receiptPath;

                WriteReceipt(receiptPath, receipt);
                try
                {
                    envStore.Set(plan.Spec.EnvVar, plan.Destination);
                }
                catch
                {
                    TryDelete(receiptPath);
                    throw;
                }
                return receipt;
            }
        }

        public IReadOnlyList<DevCacheMigrationReceipt> History()
        {
            if (!Directory.Exists(receiptsDirectory)) return new DevCacheMigrationReceipt[0];
            var list = new List<DevCacheMigrationReceipt>();
            foreach (var file in Directory.GetFiles(receiptsDirectory, "*.json"))
            {
                try
                {
                    var receipt = ReadReceipt(file);
                    if (receipt == null || String.IsNullOrWhiteSpace(receipt.EnvVar)) continue;
                    receipt.ReceiptPath = file;
                    if (File.Exists(RestoredMarkerPath(file)) && !receipt.Restored)
                        receipt.Status = "Restored";
                    receipt.Superseded = !receipt.Restored && !MatchesCurrentEnv(receipt);
                    list.Add(receipt);
                }
                catch (SerializationException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return list.OrderByDescending(item => item.MigratedAtUtc ?? "", StringComparer.Ordinal).ToArray();
        }

        public DevCacheMigrationReceipt Rollback(string receiptId)
        {
            if (String.IsNullOrWhiteSpace(receiptId)) throw new ArgumentNullException("receiptId");
            using (LockReceipts())
            {
                var path = FindReceiptPath(receiptId);
                if (path == null || !File.Exists(path))
                    throw new FileNotFoundException("找不到指定的开发缓存迁移回执。", receiptId);

                var receipt = ReadReceipt(path);
                if (receipt == null) throw new IOException("迁移回执文件已损坏。");
                receipt.ReceiptPath = path;

                var marker = RestoredMarkerPath(path);
                if (receipt.Restored || File.Exists(marker))
                    throw new InvalidOperationException("该迁移记录已回滚环境变量，不能重复回滚。");
                if (!MatchesCurrentEnv(receipt))
                {
                    receipt.Superseded = true;
                    throw new InvalidOperationException("当前环境变量 " + receipt.EnvVar + " 已被后续配置或手动修改覆盖，无法使用旧回执回滚。");
                }

                envStore.Set(receipt.EnvVar, receipt.HadPreviousValue ? receipt.PreviousValue : null);
                var nowUtc = DateTime.UtcNow.ToString("o");
                receipt.Status = "Restored";
                receipt.RestoredAtUtc = nowUtc;
                File.WriteAllText(marker, nowUtc, Encoding.UTF8);
                WriteReceipt(path, receipt);
                return receipt;
            }
        }

        internal static string ResolveBlock(CopyPlan copyPlan, long available, bool hasFreeSpaceOverride, bool isFat32)
        {
            if (copyPlan == null) return "无法生成复制方案。";
            if (!hasFreeSpaceOverride && copyPlan.Block != null) return copyPlan.Block;
            if (hasFreeSpaceOverride && copyPlan.Block != null &&
                !String.Equals(copyPlan.Block, "目标卷的可用空间小于待迁移缓存大小。", StringComparison.Ordinal))
                return copyPlan.Block;
            if (copyPlan.FileCount == 0) return "源目录中没有文件。";
            if (available < copyPlan.Bytes) return "目标卷的可用空间小于待迁移缓存大小。";
            if (isFat32 && copyPlan.Entries.Any(entry => entry.Bytes > UInt32.MaxValue))
                return "目标卷为 FAT32，源目录中有超过单文件大小上限的文件。";
            return null;
        }

        private bool MatchesCurrentEnv(DevCacheMigrationReceipt receipt)
        {
            if (receipt == null || String.IsNullOrWhiteSpace(receipt.EnvVar) || String.IsNullOrWhiteSpace(receipt.Destination))
                return false;
            var current = NormalizePathKey(envStore.Get(receipt.EnvVar));
            var expected = NormalizePathKey(receipt.Destination);
            return current != null && expected != null && String.Equals(current, expected, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizePathKey(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            var trimmed = value.Trim();
            try
            {
                var full = Path.GetFullPath(trimmed);
                return full.Length > 3 ? full.TrimEnd('\\') : full;
            }
            catch (ArgumentException) { return trimmed.TrimEnd('\\'); }
            catch (NotSupportedException) { return trimmed.TrimEnd('\\'); }
            catch (PathTooLongException) { return trimmed.TrimEnd('\\'); }
        }

        private static DevCacheMigrationPlan BlockedPlan(DevCacheSpec spec, string source, string targetParent,
            string destination, bool hadPreviousValue, string previousValue, string block)
        {
            return new DevCacheMigrationPlan(spec, source, targetParent, destination,
                hadPreviousValue, previousValue, 0, 0, 0, block, null);
        }

        private string ReceiptPath(string id)
        {
            return Path.Combine(receiptsDirectory, id + ".json");
        }

        private string FindReceiptPath(string receiptId)
        {
            var trimmed = receiptId.Trim();
            Guid guid;
            if (Guid.TryParse(trimmed, out guid))
            {
                var normalizedPath = ReceiptPath(guid.ToString("N"));
                if (File.Exists(normalizedPath)) return normalizedPath;
            }
            if (trimmed.IndexOfAny(new[] { '\\', '/', ':' }) >= 0)
                throw new ArgumentException("无效的回执编号。", "receiptId");
            var candidate = ReceiptPath(trimmed);
            return File.Exists(candidate) ? candidate : null;
        }

        private static string RestoredMarkerPath(string receiptPath)
        {
            return receiptPath + ".restored";
        }

        private FileStream LockReceipts()
        {
            Directory.CreateDirectory(receiptsDirectory);
            try
            {
                return new FileStream(Path.Combine(receiptsDirectory, "migration.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                throw new IOException("已有开发缓存迁移或回滚正在进行。");
            }
        }

        private static void WriteReceipt(string path, DevCacheMigrationReceipt receipt)
        {
            var serializer = new DataContractJsonSerializer(typeof(DevCacheMigrationReceipt));
            byte[] payload;
            using (var memory = new MemoryStream())
            {
                serializer.WriteObject(memory, receipt);
                payload = memory.ToArray();
            }
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, payload);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        private static DevCacheMigrationReceipt ReadReceipt(string path)
        {
            var serializer = new DataContractJsonSerializer(typeof(DevCacheMigrationReceipt));
            using (var stream = File.OpenRead(path))
                return (DevCacheMigrationReceipt)serializer.ReadObject(stream);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
