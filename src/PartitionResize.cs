using System;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace DiskDesk
{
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
            return new PartitionResizePlan(state, extend ? state.Bytes + amount : state.Bytes - amount);
        }

        public void Verify(PartitionResizeState state)
        {
            if (state == null || state.DiskNumber != DiskNumber || state.PartitionNumber != PartitionNumber ||
                state.Offset != Offset || state.Bytes != OriginalBytes ||
                !Same(state.DiskId, DiskId) || !Same(state.DevicePath, DevicePath) || !Same(state.PartitionId, PartitionId) || !Same(state.Letter, Letter))
                throw new InvalidOperationException("分区身份或布局已变化，请重新预览。");
            Create(state, Math.Abs(TargetBytes - OriginalBytes), Extend);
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
            var disksWithLetter = disks.Where(candidate => candidate.Partitions.Any(item => PartitionResizePlan.Same(item.Letter, letter))).ToArray();
            if (disksWithLetter.Length != 1) throw new InvalidOperationException("无法唯一定位该盘符。");
            var disk = disksWithLetter[0];
            var part = disk.Partitions.Single(candidate => PartitionResizePlan.Same(candidate.Letter, letter));
            var volume = Inventory.Volumes().FirstOrDefault(item => PartitionResizePlan.Same(item.Root, letter + "\\"));
            var state = new PartitionResizeState
            {
                Letter = letter, DiskNumber = disk.Number, PartitionNumber = part.Number, DiskId = disk.Identity,
                PartitionId = part.Identity, DevicePath = disk.DevicePath, Offset = part.Offset, Bytes = part.Bytes, Boot = part.Boot,
                AdjacentBytes = Adjacent(disk, part),
                Eligible = disk.Style == 2 && !disk.Clustered && part.BasicData && part.Stable && !part.Hidden && !part.System &&
                    !disk.Offline && !disk.ReadOnly && !part.Offline && !part.ReadOnly && !disk.Partitions.Any(item => item.Dynamic)
                    && volume != null && PartitionResizePlan.Same(volume.Format, "NTFS")
            };
            if (!state.Eligible) return state;
            var bounds = SupportedSizes(new ManagementScope(Namespace), disk, part, token);
            state.Minimum = bounds.Item1;
            state.Maximum = bounds.Item2;
            state.Unencrypted = ReadUnencrypted(letter, token);
            state.HasPaging = ReadPagingForResize(letter, token);
            return state;
        }

        public static long Resize(PartitionResizePlan plan)
        {
            if (!IsElevated()) throw new InvalidOperationException("请用管理员身份启动后重新预览。");
            var token = CancellationToken.None;
            plan.Verify(ReadResizeState(plan.Letter, token));
            bool found = false;
            ReadRows(new ManagementScope(Namespace), "SELECT * FROM MSFT_Partition WHERE DiskNumber=" +
                plan.DiskNumber.ToString(CultureInfo.InvariantCulture) + " AND PartitionNumber=" + plan.PartitionNumber.ToString(CultureInfo.InvariantCulture), token, row =>
            {
                if (found || !PartitionResizePlan.Same(Convert.ToString(row["Guid"]), plan.PartitionId)
                    || !PartitionResizePlan.Same(Convert.ToString(row["DiskId"]), plan.DevicePath)
                    || !PartitionResizePlan.Same(Convert.ToString(row["DriveLetter"]).Trim('\0', ' ') + ":", plan.Letter)
                    || Int(row, "TransitionState") != 1 || Bool(row, "IsOffline") || Bool(row, "IsReadOnly")
                    || Long(row, "Offset") != plan.Offset || Long(row, "Size") != plan.OriginalBytes)
                    throw new InvalidOperationException("Windows 返回的分区与确认的预览不一致。");
                found = true;
                var instance = (ManagementObject)row;
                using (var args = instance.GetMethodParameters("Resize"))
                {
                    args["Size"] = (ulong)plan.TargetBytes;
                    using (var result = instance.InvokeMethod("Resize", args, null))
                    {
                        if (result == null) throw new InvalidOperationException("Windows 未返回调整结果。请刷新磁盘布局核对。");
                        int code = Int(result, "ReturnValue");
                        if (code != 0) throw new InvalidOperationException("Windows 调整操作返回代码 " + code + "。请刷新布局核对实际容量。");
                    }
                }
            });
            if (!found) throw new InvalidOperationException("待调整的分区已消失。");
            var actual = ReadDisks(token).Where(disk => disk.Number == plan.DiskNumber && PartitionResizePlan.Same(disk.Identity, plan.DiskId))
                .SelectMany(disk => disk.Partitions).SingleOrDefault(part => PartitionResizePlan.Same(part.Identity, plan.PartitionId));
            if (actual == null) throw new InvalidOperationException("无法复核调整后的分区容量。请刷新磁盘布局。");
            return actual.Bytes;
        }

        private static bool? ReadUnencrypted(string letter, CancellationToken token)
        {
            bool? unencrypted = null;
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
                            if (result != null && Int(result, "ReturnValue") == 0 && result["ConversionStatus"] != null)
                                unencrypted = Int(result, "ConversionStatus") == 0;
                    }
                });
            }
            catch (ManagementException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (COMException) { return null; }
            return unencrypted;
        }

        private static bool? ReadPagingForResize(string letter, CancellationToken token)
        {
            bool found = false;
            string root = letter + "\\";
            try
            {
                var scope = new ManagementScope(@"\\.\root\cimv2");
                Action<ManagementBaseObject> check = row => found |= Convert.ToString(row["Name"]).StartsWith(root, StringComparison.OrdinalIgnoreCase);
                ReadRows(scope, "SELECT Name FROM Win32_PageFileUsage", token, check);
                if (found) return true;
                ReadRows(scope, "SELECT Name FROM Win32_PageFileSetting", token, check);
            }
            catch (ManagementException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (COMException) { return null; }
            return found;
        }
    }
}
