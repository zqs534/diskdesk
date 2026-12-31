using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace DiskDesk
{
    internal sealed class BitLockerStatus
    {
        private bool seen;
        internal bool? Unencrypted { get; private set; }

        internal void Observe(object result, object conversion)
        {
            // A second row makes the volume mapping ambiguous, even if both say decrypted.
            var code = PartitionInput.StatusCode(conversion);
            Unencrypted = !seen && PartitionInput.StatusCode(result) == 0 && code <= 5 ? (bool?)(code == 0) : null;
            seen = true;
        }
    }

    internal sealed class PartitionResizeState
    {
        public string Letter, DiskId, PartitionId, DevicePath;
        public int DiskNumber, PartitionNumber;
        public long Offset, Bytes, AdjacentBytes;
        public long? Minimum, Maximum;
        public bool Eligible, Boot;
        public bool? Unencrypted, HasPaging;
    }

    internal sealed class PartitionResizePlan
    {
        public readonly string Letter, DiskId, PartitionId, DevicePath;
        public readonly int DiskNumber, PartitionNumber;
        public readonly long Offset, OriginalBytes, TargetBytes;
        public bool Extend { get { return TargetBytes > OriginalBytes; } }

        public string Describe()
        {
            return String.Format(CultureInfo.InvariantCulture,
                "磁盘 {0}  {1}\n设备 {2}\n分区 {3}  {4}  {5}\n起始偏移 {6} 字节\n当前容量 {7} 字节 → 目标容量 {8} 字节\n"
                + "MSFT_Partition.Resize(Size = {8})",
                DiskNumber, DiskId, DevicePath, PartitionNumber, PartitionId, Letter, Offset, OriginalBytes, TargetBytes);
        }

        private PartitionResizePlan(PartitionResizeState state, long target)
        {
            Letter = state.Letter;
            DiskId = state.DiskId;
            DevicePath = state.DevicePath;
            PartitionId = state.PartitionId;
            DiskNumber = state.DiskNumber;
            PartitionNumber = state.PartitionNumber;
            Offset = state.Offset;
            OriginalBytes = state.Bytes;
            TargetBytes = target;
        }

        public static PartitionResizePlan Create(PartitionResizeState state, long amount, bool extend)
        {
            if (state == null || !state.Eligible || String.IsNullOrEmpty(state.DiskId) ||
                String.IsNullOrEmpty(state.DevicePath) || String.IsNullOrEmpty(state.PartitionId))
                throw new InvalidOperationException("请选择联机、可写的 GPT 基本数据分区，文件系统须为 NTFS。");
            if (amount <= 0) throw new InvalidOperationException("请输入大于 0 的调整量。");
            if (extend && amount > state.AdjacentBytes)
                throw new InvalidOperationException("扩展空间必须在该分区右侧紧邻。其他位置的未分配空间无法使用。");
            if (state.Unencrypted != true)
                throw new InvalidOperationException("该卷已加密或无法确认 BitLocker 状态，当前无法执行调整。");
            if (!extend && (state.Boot || state.HasPaging != false))
                throw new InvalidOperationException("无法压缩 Windows 启动分区，或存在分页文件及其状态未确认。");
            if (!state.Minimum.HasValue || !state.Maximum.HasValue || state.Minimum <= 0 ||
                state.Minimum > state.Bytes || state.Maximum < state.Bytes)
                throw new InvalidOperationException("Windows 未返回可用的调整范围，请用管理员身份启动并重新读取。");
            long available = extend ? state.Maximum.Value - state.Bytes : state.Bytes - state.Minimum.Value;
            if (amount > available)
                throw new InvalidOperationException("超出 Windows 当前允许的调整量 " + Units.Size(available) + "。");
            var target = extend ? state.Bytes + amount : state.Bytes - amount;
            PartitionInput.Disk(state.DiskNumber, state.DiskId, state.DevicePath);
            PartitionInput.Partition(state.PartitionNumber, state.PartitionId, state.Letter);
            PartitionInput.Range(state.Offset, state.Bytes);
            PartitionInput.Range(state.Offset, target);
            return new PartitionResizePlan(state, target);
        }

        public void Verify(PartitionResizeState state)
        {
            if (state == null || state.DiskNumber != DiskNumber || state.PartitionNumber != PartitionNumber ||
                state.Offset != Offset || state.Bytes != OriginalBytes ||
                !Same(state.DiskId, DiskId) || !Same(state.DevicePath, DevicePath) || !Same(state.PartitionId, PartitionId) || !Same(state.Letter, Letter))
                throw new InvalidOperationException("分区身份或布局已变化，请重新预览。");
            Create(state, Math.Abs(TargetBytes - OriginalBytes), Extend);
        }

        internal void VerifyProviderRow(Func<string, object> field)
        {
            Guid type;
            if (field == null || !Same(field("Guid") as string, PartitionId) || !Same(field("DiskId") as string, DevicePath) ||
                !Same(Convert.ToString(field("DriveLetter"), CultureInfo.InvariantCulture).Trim('\0', ' ') + ":", Letter) ||
                !Guid.TryParse(field("GptType") as string, out type) || type != Guid.Parse(PartitionCommands.BasicData) ||
                !PartitionInput.MatchesNumber(field("DiskNumber"), DiskNumber) ||
                !PartitionInput.MatchesNumber(field("PartitionNumber"), PartitionNumber) ||
                !PartitionInput.MatchesNumber(field("TransitionState"), 1) ||
                !PartitionInput.MatchesNumber(field("Offset"), Offset) || !PartitionInput.MatchesNumber(field("Size"), OriginalBytes) ||
                !Object.Equals(field("IsOffline"), false) || !Object.Equals(field("IsReadOnly"), false) ||
                !Object.Equals(field("IsSystem"), false) || !Object.Equals(field("IsHidden"), false) ||
                !Object.Equals(field("IsShadowCopy"), false) || !Object.Equals(field("IsDAX"), false) ||
                (!Extend && !Object.Equals(field("IsBoot"), false)))
                throw new InvalidOperationException("Windows 返回的分区与确认的预览不一致。");
        }

        internal static void VerifyReturnCode(object result)
        {
            uint? code = PartitionInput.StatusCode(result);
            if (!code.HasValue) throw new InvalidOperationException("无法确认调整结果，请刷新磁盘布局核对，勿直接重试。");
            if (code != 0) throw new InvalidOperationException("Windows 调整操作返回代码 " + code + "。请刷新布局核对实际容量。");
        }

        internal long VerifyResult(IEnumerable<LayoutDisk> disks)
        {
            LayoutDisk disk;
            LayoutPartition part;
            if (!DiskLayout.FindPartition(disks, Letter, out disk, out part) || disk.Number != DiskNumber ||
                part.Number != PartitionNumber || !Same(disk.Identity, DiskId) || !Same(disk.DevicePath, DevicePath) ||
                !Same(part.Identity, PartitionId) || part.Offset != Offset || !Same(part.Letter, Letter))
                throw new InvalidOperationException("无法复核调整后的分区身份或布局，请刷新核对，勿直接重试。");
            if (part.Bytes != TargetBytes)
                throw new InvalidOperationException("实际容量 " + part.Bytes + " 字节与目标 " + TargetBytes +
                    " 字节不一致，请刷新布局核对，勿直接重试。");
            return part.Bytes;
        }

        internal static bool Same(string first, string second)
        {
            return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static partial class DiskLayout
    {
        public static bool IsElevated()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        public static PartitionResizeState ReadResizeState(string letter, CancellationToken token)
        {
            var disks = ReadDisks(token);
            LayoutDisk disk;
            LayoutPartition part;
            if (!FindPartition(disks, letter, out disk, out part)) throw new InvalidOperationException("无法唯一定位该盘符。");
            var root = DriveRoot(letter);
            var volume = Inventory.Volumes().FirstOrDefault(item => PartitionResizePlan.Same(item.Root, root));
            var state = new PartitionResizeState
            {
                Letter = root.TrimEnd('\\'), DiskNumber = disk.Number, PartitionNumber = part.Number, DiskId = disk.Identity,
                PartitionId = part.Identity, DevicePath = disk.DevicePath, Offset = part.Offset, Bytes = part.Bytes, Boot = part.Boot,
                AdjacentBytes = Adjacent(disk, part),
                Eligible = disk.Style == 2 && !disk.Clustered && part.BasicData && part.Stable && !part.Hidden && !part.System &&
                    !disk.Offline && !disk.ReadOnly && !part.Offline && !part.ReadOnly && !disk.Partitions.Any(item => item.Dynamic)
                    && volume != null && PartitionResizePlan.Same(volume.Format, "NTFS")
            };
            if (!state.Eligible) return state;
            var measurements = ReadMeasurements(disk, part, token);
            state.Minimum = measurements.Minimum;
            state.Maximum = measurements.Maximum;
            state.Unencrypted = ReadUnencrypted(state.Letter, token);
            state.HasPaging = measurements.Paging.Present;
            return state;
        }

        // Never invoke a mutating provider method before the query has proved uniqueness.
        internal static void WithUniqueRow<T>(IEnumerable<T> rows, Action<T> apply) where T : class, IDisposable
        {
            if (rows == null) throw new InvalidOperationException("Windows 未返回待调整的分区。");
            using (var enumerator = rows.GetEnumerator())
            {
                if (!enumerator.MoveNext()) throw new InvalidOperationException("待调整的分区已消失。");
                using (var row = enumerator.Current)
                {
                    if (enumerator.MoveNext())
                    {
                        using (enumerator.Current)
                            throw new InvalidOperationException("Windows 返回多个匹配分区，已停止操作。");
                    }
                    if (row == null) throw new InvalidOperationException("分区记录不完整，已停止操作。");
                    apply(row);
                }
            }
        }

        public static long Resize(PartitionResizePlan plan)
        {
            if (!IsElevated()) throw new InvalidOperationException("请用管理员身份启动后重新预览。");
            var token = CancellationToken.None;
            plan.Verify(ReadResizeState(plan.Letter, token));
            string query = "SELECT * FROM MSFT_Partition WHERE DiskNumber=" + plan.DiskNumber.ToString(CultureInfo.InvariantCulture)
                + " AND PartitionNumber=" + plan.PartitionNumber.ToString(CultureInfo.InvariantCulture);
            var options = new EnumerationOptions { Timeout = TimeSpan.FromSeconds(8), ReturnImmediately = true };
            using (var search = new ManagementObjectSearcher(new ManagementScope(Namespace), new ObjectQuery(query), options))
            using (var rows = search.Get())
                WithUniqueRow(rows.Cast<ManagementBaseObject>(), row =>
                {
                    plan.VerifyProviderRow(name => row[name]);
                    var instance = (ManagementObject)row;
                    using (var args = instance.GetMethodParameters("Resize"))
                    {
                        args["Size"] = (ulong)plan.TargetBytes;
                        using (var result = instance.InvokeMethod("Resize", args, null))
                            PartitionResizePlan.VerifyReturnCode(result == null ? null : result["ReturnValue"]);
                    }
                });
            return plan.VerifyResult(ReadDisks(token));
        }

        private static bool? ReadUnencrypted(string letter, CancellationToken token)
        {
            var status = new BitLockerStatus();
            try
            {
                var scope = new ManagementScope(@"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption");
                ReadRows(scope, "SELECT * FROM Win32_EncryptableVolume", token, row =>
                {
                    if (!PartitionResizePlan.Same(Convert.ToString(row["DriveLetter"]), letter)) return;
                    var instance = (ManagementObject)row;
                    using (var input = instance.GetMethodParameters("GetConversionStatus"))
                    {
                        input["PrecisionFactor"] = 0u;
                        using (var result = instance.InvokeMethod("GetConversionStatus", input, new InvokeMethodOptions(null, TimeSpan.FromSeconds(8))))
                        {
                            if (result == null) status.Observe(null, null);
                            else status.Observe(result["ReturnValue"], result["ConversionStatus"]);
                        }
                    }
                });
            }
            catch (ManagementException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (COMException) { return null; }
            return status.Unencrypted;
        }

    }
}
