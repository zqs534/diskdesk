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
        public readonly string ExpectedEnvValue;
        public readonly bool HadExpectedEnvValue;
        public readonly long Bytes;
        public readonly int FileCount;
        public readonly long Available;
        public readonly string Block;
        internal readonly CopyPlan CopyPlan;

        public string EnvVar
        {
            get { return Spec != null ? Spec.EnvVar : null; }
        }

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
            ExpectedEnvValue = previousValue;
            HadExpectedEnvValue = hadPreviousValue;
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
        [IgnoreDataMember] public bool Invalid { get; internal set; }
        [IgnoreDataMember] public bool RestoredDirectoryMissing { get; internal set; }
        [IgnoreDataMember] public string RollbackWarning { get; internal set; }

        [IgnoreDataMember]
        public bool Restored
        {
            get
            {
                return !String.IsNullOrEmpty(RestoredAtUtc) ||
                    String.Equals(Status, "Restored", StringComparison.OrdinalIgnoreCase);
            }
        }

        [IgnoreDataMember] public bool CanRollback { get { return !Invalid && !Restored && !Superseded; } }
        [IgnoreDataMember] public string Size { get { return Units.Size(Bytes); } }
        [IgnoreDataMember]
        public string StatusLabel
        {
            get
            {
                if (Invalid) return "回执无效（不可回滚）";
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
        private readonly Action<string, string> commitRestoredMarker;

        public DevCacheMigration(string receiptsDirectory, IUserEnvironmentStore envStore = null,
            DevCacheEnvironmentPaths paths = null, Func<string, long> freeSpaceOverride = null,
            Action<string, string> commitRestoredMarker = null)
        {
            if (String.IsNullOrWhiteSpace(receiptsDirectory)) throw new ArgumentNullException("receiptsDirectory");
            this.receiptsDirectory = receiptsDirectory;
            this.envStore = envStore ?? new WindowsUserEnvironmentStore();
            this.paths = paths ?? DevCacheEnvironmentPaths.FromEnvironment();
            this.freeSpaceOverride = freeSpaceOverride;
            this.commitRestoredMarker = commitRestoredMarker ?? DefaultCommitRestoredMarker;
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
            return String.IsNullOrEmpty(value) ? null : value;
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
                if (hadPreviousValue && !ValidPreviousPath(previousValue, source))
                    return BlockedPlan(spec, source, normalizedParent, "", true, previousValue, "当前环境变量路径无法安全恢复，请先核对路径。");
                if (String.IsNullOrWhiteSpace(targetParent))
                    return BlockedPlan(spec, source, "", "", hadPreviousValue, previousValue, "请选择目标目录。");
                normalizedParent = PortableCopy.LocalPath(targetParent);
                destination = Path.Combine(normalizedParent, spec.DefaultFolderName);
                var conflict = DirectoryProtection.MigrationBlock(paths.LocalAppData, source, destination);
                if (conflict != null) return BlockedPlan(spec, source, normalizedParent, destination, hadPreviousValue, previousValue, conflict);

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
            if (plan.Block != null || plan.CopyPlan == null || plan.Spec == null)
                throw new IOException(plan.Block ?? "当前迁移方案无法执行。");

            using (LockReceipts())
            {
                var conflict = DirectoryProtection.MigrationBlock(paths.LocalAppData, plan.Source, plan.Destination);
                if (conflict != null) throw new IOException(conflict);
                var targetRoot = Path.GetPathRoot(plan.TargetParent);
                var drive = new DriveInfo(targetRoot);
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    throw new IOException("目标位置必须位于本地固定磁盘。");
                if (PortableCopy.Within(plan.Source, plan.TargetParent) ||
                    PortableCopy.Within(plan.Source, plan.Destination) ||
                    PortableCopy.Within(plan.Destination, plan.Source))
                    throw new IOException("源目录与目标目录不能重叠或互为父子目录。");

                if (!MatchesExpectedEnv(plan))
                    throw new InvalidOperationException("环境变量在预览后已被修改，请重新预览。");

                var id = Guid.NewGuid().ToString("N");
                var receiptPath = ReceiptPath(id);
                var receipt = new DevCacheMigrationReceipt(id, plan, DateTime.UtcNow.ToString("o"));
                receipt.ReceiptPath = receiptPath;

                // Check while the copy is still staged, so a conflict uses the verified staging cleanup.
                var parkCopy = PortableCopy.ExecuteWithRecovery(plan.CopyPlan, token, progress, () => RequireUnchanged(plan));
                CopyObject? written = null;
                try
                {
                    RequireUnchanged(plan);
                    written = WriteReceipt(receiptPath, receipt);
                    RequireUnchanged(plan);
                    envStore.Set(plan.Spec.EnvVar, plan.Destination);
                }
                catch (Exception error)
                {
                    var location = plan.Destination;
                    string recoveryNote = "请核对环境变量和目标目录后再重试";
                    try
                    {
                        // A store may throw after committing. Never move a live cache or lose its receipt.
                        if (!MatchesCurrentEnv(receipt))
                        {
                            if (written.HasValue) RemoveCreatedFile(receiptPath, written.Value);
                            if (parkCopy != null && MatchesExpectedEnv(plan))
                            {
                                var pending = Path.Combine(plan.TargetParent, ".DiskDesk-" + id + "-pending");
                                parkCopy(pending);
                                location = pending;
                                recoveryNote = "原目标位置已空出，可重新预览并重试";
                            }
                        }
                    }
                    catch (Exception recoveryError)
                    {
                        recoveryNote = "未能安全隔离副本，请人工核对：" + recoveryError.Message;
                    }
                    throw new IOException(error.Message + "。副本保留在 " + location + "。" + recoveryNote + "。", error);
                }
                return receipt;
            }
        }

        internal IReadOnlyList<DevCacheMigrationReceipt> ReadProtectedReceipts()
        {
            if (!ProbeDirectoryExists(receiptsDirectory)) return new DevCacheMigrationReceipt[0];
            CopyObject.ReadPath(receiptsDirectory, true);
            var list = new List<DevCacheMigrationReceipt>();
            foreach (var file in Directory.GetFiles(receiptsDirectory, "*.json"))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("开发缓存迁移记录路径不安全：" + file);
                DevCacheMigrationReceipt receipt;
                try
                {
                    receipt = ReadReceipt(file);
                }
                catch (SerializationException ex)
                {
                    throw new IOException("开发缓存迁移记录已损坏：" + Path.GetFileName(file), ex);
                }
                catch (System.Xml.XmlException ex)
                {
                    throw new IOException("开发缓存迁移记录已损坏：" + Path.GetFileName(file), ex);
                }
                DevCacheSpec matchedSpec;
                if (receipt == null || !TryMatchWhitelistedSpec(receipt, file, out matchedSpec))
                    throw new IOException("开发缓存迁移记录未通过校验：" + Path.GetFileName(file));
                var marker = RestoredMarkerPath(file);
                if (File.Exists(marker))
                {
                    if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("开发缓存回滚标记路径不安全：" + marker);
                    continue;
                }
                if (receipt.Restored) continue;
                list.Add(receipt);
            }
            return list;
        }

        internal IReadOnlyList<string> DescribeActiveDriveReferences(char driveLetter)
        {
            char targetDrive = Char.ToUpperInvariant(driveLetter);
            var hits = new List<string>();
            foreach (var item in ReadProtectedReceipts())
            {
                if (IsPathOnDrive(item.Destination, targetDrive))
                    hits.Add("开发缓存 " + item.ToolName + "（" + item.EnvVar + " -> " + item.Destination + "）");
                if (item.HadPreviousValue && !String.IsNullOrWhiteSpace(item.PreviousValue))
                {
                    var prevPath = item.PreviousValue.Trim().Trim('"');
                    if (IsPathOnDrive(prevPath, targetDrive))
                        hits.Add("开发缓存 " + item.ToolName + "（回滚原环境变量 " + item.EnvVar + " -> " + prevPath + "）");
                }
                if (!String.IsNullOrWhiteSpace(item.Source))
                {
                    var srcPath = item.Source.Trim().Trim('"');
                    if (IsPathOnDrive(srcPath, targetDrive))
                        hits.Add("开发缓存 " + item.ToolName + "（原缓存目录 " + srcPath + "）");
                }
            }
            for (int i = 0; i < SupportedSpecs.Length; i++)
            {
                var spec = SupportedSpecs[i];
                var current = envStore.Get(spec.EnvVar);
                if (!String.IsNullOrWhiteSpace(current))
                {
                    var trimmed = current.Trim().Trim('"');
                    if (IsPathOnDrive(trimmed, targetDrive))
                    {
                        var desc = "开发缓存环境变量 " + spec.EnvVar + " -> " + trimmed;
                        if (!hits.Any(h => String.Equals(h, desc, StringComparison.OrdinalIgnoreCase)) &&
                            !hits.Any(h => h.IndexOf(spec.EnvVar, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            hits.Add(desc);
                        }
                    }
                }
            }
            return hits;
        }

        private static bool IsPathOnDrive(string path, char driveLetter)
        {
            return !String.IsNullOrWhiteSpace(path) && path.Length >= 2 && path[1] == ':' &&
                Char.ToUpperInvariant(path[0]) == driveLetter;
        }

        private static bool ProbeDirectoryExists(string dir)
        {
            try
            {
                var attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("开发缓存迁移记录目录包含重解析点：" + dir);
                if ((attrs & FileAttributes.Directory) == 0)
                    throw new IOException("开发缓存迁移记录路径不是有效目录：" + dir);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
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
                    if (receipt == null) continue;
                    receipt.ReceiptPath = file;
                    DevCacheSpec matchedSpec;
                    if (!TryMatchWhitelistedSpec(receipt, file, out matchedSpec))
                    {
                        receipt.Invalid = true;
                        receipt.Superseded = false;
                    }
                    else
                    {
                        var marker = RestoredMarkerPath(file);
                        if (File.Exists(marker))
                        {
                            receipt.Status = "Restored";
                            if (String.IsNullOrEmpty(receipt.RestoredAtUtc))
                                receipt.RestoredAtUtc = ReadRestoredTime(marker);
                        }
                        receipt.Superseded = !receipt.Restored && !MatchesCurrentEnv(receipt);
                    }
                    list.Add(receipt);
                }
                catch (SerializationException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return list.OrderByDescending(item => item.MigratedAtUtc ?? "", StringComparer.Ordinal).ToArray();
        }

        public DevCacheMigrationReceipt Rollback(string receiptId, DevCacheMigrationReceipt confirmed)
        {
            if (String.IsNullOrWhiteSpace(receiptId)) throw new ArgumentNullException("receiptId");
            using (LockReceipts())
            {
                var path = FindReceiptPath(receiptId);
                if (path == null || !File.Exists(path))
                    throw new FileNotFoundException("找不到指定的开发缓存迁移回执。", receiptId);

                DevCacheMigrationReceipt receipt;
                try
                {
                    receipt = ReadReceipt(path);
                }
                catch (SerializationException error)
                {
                    throw new InvalidOperationException("迁移回执文件格式损坏或已篡改，拒绝回滚。", error);
                }

                DevCacheSpec matchedSpec;
                if (receipt == null || !TryMatchWhitelistedSpec(receipt, path, out matchedSpec))
                    throw new InvalidOperationException("迁移回执未通过白名单或结构校验，拒绝回滚。");
                if (confirmed == null || !confirmed.CanRollback || receipt.Id != confirmed.Id || receipt.ToolId != confirmed.ToolId ||
                    receipt.EnvVar != confirmed.EnvVar || receipt.Source != confirmed.Source ||
                    receipt.Destination != confirmed.Destination || receipt.HadPreviousValue != confirmed.HadPreviousValue ||
                    receipt.PreviousValue != confirmed.PreviousValue)
                    throw new InvalidOperationException("迁移记录与确认内容不一致，请刷新后重新确认。");
                receipt.ReceiptPath = path;

                var marker = RestoredMarkerPath(path);
                if (receipt.Restored || File.Exists(marker))
                    throw new InvalidOperationException("该迁移记录已回滚环境变量，不能重复回滚。");
                if (!MatchesCurrentEnv(receipt))
                {
                    receipt.Superseded = true;
                    throw new InvalidOperationException("当前环境变量 " + matchedSpec.EnvVar + " 已被后续配置或手动修改覆盖，无法使用旧回执回滚。");
                }

                var nowUtc = DateTime.UtcNow.ToString("o");
                var previous = receipt.HadPreviousValue ? receipt.PreviousValue : null;
                var tempMarker = TemporaryPath(marker);
                var stamp = WriteNew(tempMarker, Encoding.UTF8.GetBytes(nowUtc));
                try
                {
                    if (!MatchesCurrentEnv(receipt))
                        throw new InvalidOperationException("环境变量已变化，请刷新迁移历史。");
                    try { envStore.Set(matchedSpec.EnvVar, previous); }
                    catch (Exception writeError)
                    {
                        string actual;
                        try { actual = envStore.Get(matchedSpec.EnvVar); }
                        catch (Exception readError)
                        {
                            throw new IOException("环境变量回滚结果未确认，无法回读：" + readError.Message, writeError);
                        }
                        if (!String.Equals(actual, previous, StringComparison.Ordinal))
                            throw new IOException(String.Equals(actual, receipt.Destination, StringComparison.OrdinalIgnoreCase)
                                ? "环境变量仍为迁移值，未回滚，可重试。"
                                : "环境变量已被外部修改，回滚结果未确认，已保留当前配置。", writeError);
                        // The store reported an error after committing. Finish the normal marker transaction.
                    }
                }
                catch
                {
                    RemoveCreatedFile(tempMarker, stamp);
                    throw;
                }

                try
                {
                    commitRestoredMarker(tempMarker, marker);
                }
                catch (Exception commitError)
                {
                    RemoveCreatedFile(tempMarker, stamp);
                    if (!String.Equals(envStore.Get(matchedSpec.EnvVar), previous, StringComparison.Ordinal))
                        throw new IOException("提交回滚标记失败，环境变量已再次变化，已保留当前配置。请刷新迁移历史。", commitError);
                    try
                    {
                        envStore.Set(matchedSpec.EnvVar, receipt.Destination);
                    }
                    catch (Exception compError)
                    {
                        throw new IOException(
                            "提交回滚标记失败（" + commitError.Message + "），且补偿恢复环境变量 " +
                            matchedSpec.EnvVar + " = " + receipt.Destination + " 失败（" + compError.Message +
                            "）；当前环境变量可能已回滚但回执尚未标记。", commitError);
                    }
                    throw new IOException(
                        "提交回滚标记失败，已将环境变量 " + matchedSpec.EnvVar + " 补偿恢复为 " +
                        receipt.Destination + "（当前回执仍未标记为已回滚）：" + commitError.Message, commitError);
                }

                // The committed marker is authoritative. Keep the original migration receipt immutable.
                receipt.Status = "Restored";
                receipt.RestoredAtUtc = nowUtc;
                var restoredPath = receipt.HadPreviousValue && !String.IsNullOrWhiteSpace(receipt.PreviousValue)
                    ? receipt.PreviousValue
                    : receipt.Source;
                if (!String.IsNullOrWhiteSpace(restoredPath) && !Directory.Exists(restoredPath))
                {
                    receipt.RestoredDirectoryMissing = true;
                    receipt.RollbackWarning = "环境变量已恢复，但原缓存目录当前不存在：" + restoredPath +
                        "，后续运行开发工具时可能重建目录或报错，请确认目录状态。";
                }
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

        private void RequireUnchanged(DevCacheMigrationPlan plan)
        {
            if (!MatchesExpectedEnv(plan))
                throw new InvalidOperationException("复制期间环境变量 " + plan.EnvVar + " 已被修改，已保留用户新配置，请重新预览。");
        }

        private bool MatchesExpectedEnv(DevCacheMigrationPlan plan)
        {
            if (plan == null || plan.Spec == null || String.IsNullOrWhiteSpace(plan.EnvVar))
                return false;
            var raw = envStore.Get(plan.EnvVar);
            var current = raw;
            bool hasCurrent = !String.IsNullOrEmpty(current);
            return hasCurrent == plan.HadExpectedEnvValue &&
                (!hasCurrent || String.Equals(current, plan.ExpectedEnvValue, StringComparison.Ordinal));
        }

        internal static DevCacheMigrationReceipt ValidateImport(Stream stream, string fileName)
        {
            var receipt = (DevCacheMigrationReceipt)new DataContractJsonSerializer(typeof(DevCacheMigrationReceipt)).ReadObject(stream);
            DevCacheSpec matched;
            if (!TryMatchWhitelistedSpec(receipt, fileName, out matched))
                throw new IOException("开发缓存迁移记录未通过校验。");
            return receipt;
        }

        private static bool TryMatchWhitelistedSpec(DevCacheMigrationReceipt receipt, string filePath, out DevCacheSpec matchedSpec)
        {
            matchedSpec = null;
            if (receipt == null ||
                String.IsNullOrWhiteSpace(receipt.ToolId) ||
                String.IsNullOrWhiteSpace(receipt.EnvVar) ||
                String.IsNullOrWhiteSpace(receipt.Id) ||
                String.IsNullOrWhiteSpace(filePath))
                return false;

            var toolId = receipt.ToolId;
            var envVar = receipt.EnvVar;
            DevCacheSpec candidate = null;
            foreach (var spec in SupportedSpecs)
            {
                if (String.Equals(spec.ToolId, toolId, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(spec.EnvVar, envVar, StringComparison.Ordinal))
                {
                    candidate = spec;
                    break;
                }
            }
            if (candidate == null) return false;

            var trimmedId = receipt.Id.Trim();
            Guid receiptGuid;
            if (!Guid.TryParse(trimmedId, out receiptGuid)) return false;

            var stem = Path.GetFileNameWithoutExtension(filePath);
            if (String.IsNullOrWhiteSpace(stem) ||
                !String.Equals(stem, trimmedId, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!IsValidLocalAbsolutePath(receipt.Destination) || !IsValidLocalAbsolutePath(receipt.Source)) return false;
            if (receipt.HadPreviousValue ? !ValidPreviousPath(receipt.PreviousValue, receipt.Source)
                                         : !String.IsNullOrEmpty(receipt.PreviousValue)) return false;

            matchedSpec = candidate;
            return true;
        }

        private static bool ValidPreviousPath(string value, string source)
        {
            return IsValidLocalAbsolutePath(value) && value == value.Trim() &&
                String.Equals(NormalizePathKey(value), NormalizePathKey(source), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsValidLocalAbsolutePath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return false;
            if (path != path.Trim()) return false;
            var trimmed = path;
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
                return false;
            if (trimmed.Length < 3) return false;
            char drive = trimmed[0];
            bool isAsciiLetter = (drive >= 'A' && drive <= 'Z') || (drive >= 'a' && drive <= 'z');
            if (!isAsciiLetter || trimmed[1] != ':' || (trimmed[2] != '\\' && trimmed[2] != '/'))
                return false;
            var invalidChars = Path.GetInvalidFileNameChars();
            var segments = trimmed.Substring(3).Split(new[] { '\\', '/' });
            foreach (var segment in segments)
            {
                var trimmedSegment = segment.Trim();
                if (trimmedSegment == "." || trimmedSegment == ".." || segment.IndexOfAny(invalidChars) >= 0 ||
                    segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
                    return false;
            }
            try
            {
                var normalized = Path.GetFullPath(trimmed.Replace('/', '\\'));
                return normalized.TrimEnd('\\').Length > 3;
            }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        private static void DefaultCommitRestoredMarker(string tempPath, string targetPath)
        {
            File.Move(tempPath, targetPath);
        }

        private bool MatchesCurrentEnv(DevCacheMigrationReceipt receipt)
        {
            if (receipt == null || String.IsNullOrWhiteSpace(receipt.EnvVar) || String.IsNullOrWhiteSpace(receipt.Destination))
                return false;
            var raw = envStore.Get(receipt.EnvVar);
            if (!IsValidLocalAbsolutePath(raw)) return false;
            var current = NormalizePathKey(raw);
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

        private static string ReadRestoredTime(string marker)
        {
            // The marker still blocks repeated rollback if its timestamp is missing or unreadable.
            try
            {
                using (var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    CopyObject.ReadStream(stream, marker);
                    if (stream.Length > 128) return null;
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        var text = reader.ReadToEnd().Trim();
                        DateTime timestamp;
                        return DateTime.TryParseExact(text, "o", System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out timestamp) &&
                            timestamp.Kind == DateTimeKind.Utc ? text : null;
                    }
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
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

        private static CopyObject WriteReceipt(string path, DevCacheMigrationReceipt receipt)
        {
            var serializer = new DataContractJsonSerializer(typeof(DevCacheMigrationReceipt));
            byte[] payload;
            using (var memory = new MemoryStream())
            {
                serializer.WriteObject(memory, receipt);
                payload = memory.ToArray();
            }
            var temp = TemporaryPath(path);
            var stamp = WriteNew(temp, payload);
            try { File.Move(temp, path); }
            catch
            {
                RemoveCreatedFile(temp, stamp);
                throw;
            }
            return VerifyCreatedFile(path, stamp, payload);
        }

        private static string TemporaryPath(string path)
        {
            return path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        }

        private static CopyObject WriteNew(string path, byte[] payload)
        {
            CopyObject stamp;
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush(true);
                stamp = CopyObject.ReadStream(stream, path);
            }
            return VerifyCreatedFile(path, stamp, payload);
        }

        private static CopyObject VerifyCreatedFile(string path, CopyObject stamp, byte[] payload)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var current = CopyObject.ReadStream(stream, path);
                if (!current.SameObject(stamp) || stream.Length != payload.Length)
                    throw new IOException("迁移记录文件已被替换：" + path);
                foreach (byte value in payload)
                    if (stream.ReadByte() != value) throw new IOException("迁移记录内容已改变：" + path);
                return current;
            }
        }

        private static DevCacheMigrationReceipt ReadReceipt(string path)
        {
            var serializer = new DataContractJsonSerializer(typeof(DevCacheMigrationReceipt));
            using (var stream = File.OpenRead(path))
                return (DevCacheMigrationReceipt)serializer.ReadObject(stream);
        }

        private static void RemoveCreatedFile(string path, CopyObject stamp)
        {
            try { CopyObject.RemoveOwned(path, false, stamp, stamp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
