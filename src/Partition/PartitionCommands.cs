using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace DiskDesk
{
    internal sealed class PartitionGap
    {
        public const long MiB = 1024L * 1024;
        public const long Minimum = 64 * MiB;
        public readonly int DiskNumber;
        public readonly string DiskId, DevicePath;
        public readonly long Offset, Capacity;
        private readonly string diskName;

        private PartitionGap(LayoutDisk disk, long offset, long capacity)
        {
            DiskNumber = disk.Number;
            DiskId = disk.Identity;
            DevicePath = disk.DevicePath;
            Offset = offset;
            Capacity = capacity;
            diskName = disk.Name;
        }

        public static List<PartitionGap> Options(IEnumerable<LayoutDisk> disks)
        {
            var result = new List<PartitionGap>();
            if (disks == null) return result;
            var numbers = new HashSet<int>();
            foreach (var disk in disks)
            {
                if (disk == null || disk.Number < 0 || !numbers.Add(disk.Number)) return new List<PartitionGap>();
                if (!DiskLayout.ValidExtents(disk) || disk.Style != 2 || disk.Offline || disk.ReadOnly || disk.Clustered || !disk.LargestFree.HasValue ||
                    disk.LargestFree.Value < Minimum || String.IsNullOrWhiteSpace(disk.Identity) || String.IsNullOrWhiteSpace(disk.DevicePath)
                    || disk.Partitions.Any(part => part.Dynamic))
                    continue;
                long end = MiB;
                foreach (var part in disk.Partitions.OrderBy(part => part.Offset))
                {
                    AddGap(result, disk, end, part.Offset);
                    end = Math.Max(end, part.Offset + part.Bytes);
                }
                AddGap(result, disk, end, disk.Bytes - MiB);
            }
            return result;
        }

        private static void AddGap(List<PartitionGap> result, LayoutDisk disk, long start, long end)
        {
            if (end - start < Minimum) return;
            long startAligned = start + (MiB - start % MiB) % MiB;
            long size = Math.Min(end - startAligned, disk.LargestFree.Value);
            size -= size % MiB;
            if (size >= Minimum) result.Add(new PartitionGap(disk, startAligned, size));
        }

        public override string ToString()
        {
            return "磁盘 " + DiskNumber + " · " + diskName + " · " + Units.Size(Capacity) + " 可用 · 起点 " + Units.Size(Offset);
        }
    }

    internal sealed class NewDataPartitionPlan
    {
        public readonly PartitionGap Gap;
        public readonly long Bytes;
        public readonly char Letter;

        private NewDataPartitionPlan(PartitionGap gap, long bytes, char letter)
        {
            Gap = gap;
            Bytes = bytes;
            Letter = letter;
        }

        public static NewDataPartitionPlan Create(PartitionGap gap, long bytes, char letter, IEnumerable<char> available)
        {
            if (gap == null || bytes < PartitionGap.Minimum || bytes > gap.Capacity || bytes % PartitionGap.MiB != 0)
                throw new InvalidOperationException("容量必须为整 MiB，至少 64 MiB，并且不超过所选未分配区域。");
            PartitionInput.Disk(gap.DiskNumber, gap.DiskId, gap.DevicePath);
            PartitionInput.Range(gap.Offset, bytes);
            PartitionCommands.CheckLetter(letter, available);
            return new NewDataPartitionPlan(gap, bytes, letter);
        }

        public void Verify(IEnumerable<LayoutDisk> disks, IEnumerable<char> available)
        {
            PartitionCommands.CheckLetter(Letter, available);
            if (!PartitionGap.Options(disks).Any(option => option.DiskNumber == Gap.DiskNumber &&
                PartitionResizePlan.Same(option.DiskId, Gap.DiskId) && PartitionResizePlan.Same(option.DevicePath, Gap.DevicePath) &&
                option.Offset == Gap.Offset && option.Capacity == Gap.Capacity))
                throw new InvalidOperationException("磁盘或未分配区域已变化，请刷新布局并重新预览。");
        }
    }

    internal sealed class ChangeDriveLetterPlan
    {
        public readonly int DiskNumber, PartitionNumber;
        public readonly string DiskId, DevicePath, PartitionId, OriginalLetter;
        public readonly long Offset, Bytes;
        public readonly char Letter;
        private readonly Func<string, string> volumeUsageBlock;

        private ChangeDriveLetterPlan(PartitionResizeState state, char letter, Func<string, string> volumeUsageBlock)
        {
            DiskNumber = state.DiskNumber;
            PartitionNumber = state.PartitionNumber;
            DiskId = state.DiskId;
            DevicePath = state.DevicePath;
            PartitionId = state.PartitionId;
            OriginalLetter = state.Letter;
            Offset = state.Offset;
            Bytes = state.Bytes;
            Letter = letter;
            this.volumeUsageBlock = volumeUsageBlock;
        }

        public static ChangeDriveLetterPlan Create(PartitionResizeState state, char letter, IEnumerable<char> available,
            Func<string, string> volumeUsageBlock = null)
        {
            if (state == null || !state.Eligible || state.Boot || String.IsNullOrEmpty(state.DiskId)
                || String.IsNullOrEmpty(state.DevicePath) || String.IsNullOrEmpty(state.PartitionId))
                throw new InvalidOperationException("请选择联机、可写的普通 GPT、NTFS 数据分区。");
            if (state.Unencrypted != true || state.HasPaging != false)
                throw new InvalidOperationException("更改盘符需要确认卷未加密且没有分页文件。");
            PartitionInput.Disk(state.DiskNumber, state.DiskId, state.DevicePath);
            PartitionInput.Partition(state.PartitionNumber, state.PartitionId, state.Letter);
            PartitionInput.Range(state.Offset, state.Bytes);
            PartitionCommands.CheckLetter(letter, available);
            if (letter == state.Letter[0]) throw new InvalidOperationException("新旧盘符必须不同。");
            if (volumeUsageBlock != null)
            {
                var blocked = volumeUsageBlock(state.Letter);
                if (!String.IsNullOrEmpty(blocked)) throw new InvalidOperationException(blocked);
            }
            return new ChangeDriveLetterPlan(state, letter, volumeUsageBlock);
        }

        public void Verify(PartitionResizeState state, IEnumerable<char> available)
        {
            if (state == null || state.DiskNumber != DiskNumber || state.PartitionNumber != PartitionNumber
                || state.Offset != Offset || state.Bytes != Bytes || !PartitionResizePlan.Same(state.DiskId, DiskId)
                || !PartitionResizePlan.Same(state.DevicePath, DevicePath) || !PartitionResizePlan.Same(state.PartitionId, PartitionId)
                || !PartitionResizePlan.Same(state.Letter, OriginalLetter))
                throw new InvalidOperationException("分区或原盘符已变化，请重新预览。");
            Create(state, Letter, available, volumeUsageBlock);
        }
    }

    internal enum PartitionCreateStage
    {
        NotCreated,
        CreatedUnformatted,
        Unconfirmed,
        FormatUnconfirmed,
        Completed
    }

    internal sealed class PartitionCreateResult
    {
        public PartitionCreateStage Stage { get; set; }
        public string StageLabel { get; set; }
        public string Message { get; set; }
    }

    internal static class PartitionCommands
    {
        private const string StorageModule = "Import-Module (Join-Path $PSHOME 'Modules\\CimCmdlets\\CimCmdlets.psd1')\n" +
            "Import-Module (Join-Path $PSHOME 'Modules\\Storage\\Storage.psd1')\n";
        internal const string BasicData = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}";
        private const string NewVolumeLabel = "Data";

        public static char[] AvailableLetters(IEnumerable<LayoutDisk> disks)
        {
            return AvailableLetters(disks, DriveInfo.GetDrives().Select(drive => drive.Name));
        }

        internal static char[] AvailableLetters(IEnumerable<LayoutDisk> disks, IEnumerable<string> mounted)
        {
            if (disks == null || mounted == null) return new char[0];
            var used = new HashSet<char>();
            foreach (var name in mounted)
            {
                var root = DiskLayout.DriveRoot(name);
                if (root == null) return new char[0];
                used.Add(root[0]);
            }
            var numbers = new HashSet<int>();
            foreach (var disk in disks)
            {
                if (disk == null || disk.Number < 0 || !numbers.Add(disk.Number)) return new char[0];
                foreach (var part in disk.Partitions)
                {
                    if (part == null || part.AccessPaths == null) return new char[0];
                    if (!String.IsNullOrEmpty(part.Letter))
                    {
                        var primary = DiskLayout.DriveRoot(part.Letter);
                        if (primary == null) return new char[0];
                        used.Add(primary[0]);
                    }
                    foreach (var path in part.AccessPaths)
                    {
                        var root = DiskLayout.DriveRoot(path);
                        if (root != null) used.Add(root[0]);
                    }
                }
            }
            return Enumerable.Range('D', 'Z' - 'D' + 1).Select(code => (char)code).Where(letter => !used.Contains(letter)).ToArray();
        }

        internal static void CheckLetter(char letter, IEnumerable<char> available)
        {
            if (letter < 'D' || letter > 'Z' || available == null || !available.Contains(letter))
                throw new InvalidOperationException("请选择当前未占用的 D 至 Z 盘符。");
        }

        private const string CreatedUnformattedMarker = "[DISKDESK_STAGE:CREATED_UNFORMATTED]";
        private const string FormatMarker = "[DISKDESK_STAGE:FORMAT_UNCONFIRMED]";
        private const string UnconfirmedMarker = "[DISKDESK_STAGE:UNCONFIRMED]";

        public static void Create(NewDataPartitionPlan plan)
        {
            var result = CreateWithResult(plan);
            if (result.Stage != PartitionCreateStage.Completed)
                throw new InvalidOperationException(result.Message);
        }

        public static PartitionCreateResult CreateWithResult(NewDataPartitionPlan plan)
        {
            bool dispatched = false;
            try
            {
                EnsureElevated();
                var disks = DiskLayout.ReadDisks(CancellationToken.None);
                plan.Verify(disks, AvailableLetters(disks));
                var parameters = CreationParameters(plan);
                dispatched = true;
                var result = WindowsPowerShell.Run(StorageModule + CreationScript +
                    "\n[Console]::Write('DISKDESK_CREATE_CONFIRMED')", parameters: parameters);
                if (result != "DISKDESK_CREATE_CONFIRMED")
                    return InterpretCreateFailure(plan.Letter, UnconfirmedMarker + "未收到最终确认。");
                return new PartitionCreateResult
                {
                    Stage = PartitionCreateStage.Completed,
                    StageLabel = "已完成",
                    Message = "状态：已完成 — Windows 已确认新建并格式化 " + plan.Letter + ": NTFS 数据分区。"
                };
            }
            catch (Exception error)
            {
                return InterpretCreateFailure(plan.Letter, error.Message, dispatched);
            }
        }

        internal static PartitionCreateResult InterpretCreateFailure(char letter, string errorMessage, bool dispatched = true)
        {
            const string notCreated = "[DISKDESK_STAGE:NOT_CREATED]";
            var raw = errorMessage ?? "";
            if (dispatched && raw.IndexOf(notCreated, StringComparison.Ordinal) < 0 &&
                raw.IndexOf(CreatedUnformattedMarker, StringComparison.Ordinal) < 0 &&
                raw.IndexOf(FormatMarker, StringComparison.Ordinal) < 0 &&
                raw.IndexOf(UnconfirmedMarker, StringComparison.Ordinal) < 0)
                raw = UnconfirmedMarker + raw;
            raw = raw.Replace(notCreated, "");
            int formatIdx = raw.IndexOf(FormatMarker, StringComparison.Ordinal);
            if (formatIdx >= 0)
                return new PartitionCreateResult
                {
                    Stage = PartitionCreateStage.FormatUnconfirmed,
                    StageLabel = "格式化结果未确认",
                    Message = "格式化结果未确认，请刷新卷状态，切勿重复创建或格式化。" +
                        raw.Substring(formatIdx + FormatMarker.Length).Trim()
                };
            int unconfirmedIdx = raw.IndexOf(UnconfirmedMarker, StringComparison.Ordinal);
            if (unconfirmedIdx >= 0)
            {
                var detail = raw.Substring(unconfirmedIdx + UnconfirmedMarker.Length).Trim();
                return new PartitionCreateResult
                {
                    Stage = PartitionCreateStage.Unconfirmed,
                    StageLabel = "创建结果未确认",
                    Message = "状态：结果未确认 — 操作可能已部分生效但结果未确认，请先刷新磁盘布局核对，切勿直接重复创建" +
                        (detail.Length > 0 ? "（" + detail + "）" : "") + "。"
                };
            }
            int idx = raw.IndexOf(CreatedUnformattedMarker, StringComparison.Ordinal);
            if (idx >= 0)
            {
                var detail = raw.Substring(idx + CreatedUnformattedMarker.Length).Trim();
                return new PartitionCreateResult
                {
                    Stage = PartitionCreateStage.CreatedUnformatted,
                    StageLabel = "已创建、未格式化",
                    Message = "状态：已创建、未格式化 — Windows 已在磁盘新建 " + letter + ": 分区，但格式化未完成" +
                        (detail.Length > 0 ? "（" + detail + "）" : "") + "。切勿重复点击新建，请核对刷新后的磁盘布局。"
                };
            }
            var trimmed = raw.Trim();
            return new PartitionCreateResult
            {
                Stage = PartitionCreateStage.NotCreated,
                StageLabel = "未创建",
                Message = "状态：未创建 — 新建 " + letter + ": 分区未执行" +
                    (trimmed.Length > 0 ? "（" + trimmed + "）" : "") + "。"
            };
        }

        public static void ChangeLetter(ChangeDriveLetterPlan plan)
        {
            EnsureElevated();
            var disks = DiskLayout.ReadDisks(CancellationToken.None);
            plan.Verify(DiskLayout.ReadResizeState(plan.OriginalLetter, CancellationToken.None), AvailableLetters(disks));
            WindowsPowerShell.Run(StorageModule + LetterScript, parameters: LetterParameters(plan));
        }

        private static void EnsureElevated()
        {
            if (!DiskLayout.IsElevated()) throw new InvalidOperationException("请用管理员身份启动后重新预览。");
        }

        private static Dictionary<string, string> Parameters(int number, string id, string path, char letter, long offset, long bytes)
        {
            PartitionInput.Disk(number, id, path);
            PartitionInput.Range(offset, bytes);
            CheckLetter(letter, new[] { letter });
            return new Dictionary<string, string>
            {
                { "DISKDESK_DISK_NUMBER", number.ToString(CultureInfo.InvariantCulture) },
                { "DISKDESK_DISK_ID", id },
                { "DISKDESK_DEVICE_PATH", path },
                { "DISKDESK_LETTER", letter.ToString() },
                { "DISKDESK_OFFSET", offset.ToString(CultureInfo.InvariantCulture) },
                { "DISKDESK_BYTES", bytes.ToString(CultureInfo.InvariantCulture) }
            };
        }

        internal static IReadOnlyDictionary<string, string> CreationParameters(NewDataPartitionPlan plan)
        {
            PartitionInput.Label(NewVolumeLabel);
            if (plan.Gap.Offset < PartitionGap.MiB || plan.Gap.Offset % PartitionGap.MiB != 0 ||
                plan.Bytes < PartitionGap.Minimum || plan.Bytes % PartitionGap.MiB != 0 || plan.Bytes > plan.Gap.Capacity)
                throw new InvalidOperationException("新分区的偏移和容量必须处于预览的对齐范围内。");
            var values = Parameters(plan.Gap.DiskNumber, plan.Gap.DiskId, plan.Gap.DevicePath, plan.Letter, plan.Gap.Offset, plan.Bytes);
            values.Add("DISKDESK_VOLUME_LABEL", NewVolumeLabel);
            return values;
        }

        internal static IReadOnlyDictionary<string, string> LetterParameters(ChangeDriveLetterPlan plan)
        {
            PartitionInput.Partition(plan.PartitionNumber, plan.PartitionId, plan.OriginalLetter);
            if (plan.OriginalLetter[0] == plan.Letter) throw new InvalidOperationException("新旧盘符必须不同。");
            var values = Parameters(plan.DiskNumber, plan.DiskId, plan.DevicePath, plan.Letter, plan.Offset, plan.Bytes);
            values.Add("DISKDESK_PARTITION_NUMBER", plan.PartitionNumber.ToString(CultureInfo.InvariantCulture));
            values.Add("DISKDESK_PARTITION_ID", Guid.Parse(plan.PartitionId).ToString("B"));
            values.Add("DISKDESK_OLD_LETTER", plan.OriginalLetter[0].ToString());
            return values;
        }

        public static string Describe(NewDataPartitionPlan plan)
        {
            var values = CreationParameters(plan);
            return DiskSummary(values) + "\nNew-Partition（GPT 基本数据分区，1 MiB 对齐）\n"
                + "起始偏移 " + values["DISKDESK_OFFSET"] + " 字节，容量 " + values["DISKDESK_BYTES"] + " 字节，盘符 " + plan.Letter + ":\n"
                + "Format-Volume（仅对本次新建并确认空白的卷执行）\nNTFS，卷标 " + values["DISKDESK_VOLUME_LABEL"];
        }

        public static string Describe(ChangeDriveLetterPlan plan)
        {
            var values = LetterParameters(plan);
            return DiskSummary(values) + "\n分区 " + values["DISKDESK_PARTITION_NUMBER"] + "  " + values["DISKDESK_PARTITION_ID"]
                + "\n起始偏移 " + values["DISKDESK_OFFSET"] + " 字节，容量 " + values["DISKDESK_BYTES"] + " 字节\n"
                + "Set-Partition  " + plan.OriginalLetter + " → " + plan.Letter + ":";
        }

        private static string DiskSummary(IReadOnlyDictionary<string, string> values)
        {
            return "磁盘 " + values["DISKDESK_DISK_NUMBER"] + "  " + values["DISKDESK_DISK_ID"] + "\n设备 " + values["DISKDESK_DEVICE_PATH"];
        }

        private const string Header = @"
$diskNumber = [uint32]::Parse($env:DISKDESK_DISK_NUMBER, [Globalization.CultureInfo]::InvariantCulture)
$diskId = $env:DISKDESK_DISK_ID
$devicePath = $env:DISKDESK_DEVICE_PATH
$letter = [char]$env:DISKDESK_LETTER
$start = [uint64]::Parse($env:DISKDESK_OFFSET, [Globalization.CultureInfo]::InvariantCulture)
$length = [uint64]::Parse($env:DISKDESK_BYTES, [Globalization.CultureInfo]::InvariantCulture)
$basicData = '" + BasicData + @"'
$disks = @(Get-Disk -UniqueId $diskId)
if ($disks.Count -ne 1) { throw 'Windows 无法唯一确认目标磁盘。' }
$disk = $disks[0]
function Assert-ClearFlags($item, [string[]]$flags) {
    foreach ($flag in $flags) {
        $value = $item.$flag
        if ($value -isnot [bool] -or $value) { throw ('磁盘或分区状态不允许操作，或无法核实：' + $flag) }
    }
}
function Assert-DataPartition($item) {
    Assert-ClearFlags $item @('IsBoot','IsSystem','IsHidden','IsReadOnly','IsOffline','IsShadowCopy','IsDAX')
    if ($item.DiskNumber -ne $diskNumber -or $item.TransitionState -ne 1) { throw '分区不在目标磁盘上或当前状态不稳定。' }
}
if ($disk.Number -ne $diskNumber -or $disk.UniqueId -ne $diskId -or $disk.Path -ne $devicePath -or $disk.PartitionStyle -ne 'GPT') {
    throw '目标磁盘的身份或状态已变化。'
}
Assert-ClearFlags $disk @('IsReadOnly','IsOffline','IsClustered')
function Assert-FreeLetter {
    if (@((Get-PSDrive -PSProvider FileSystem).Name) -contains $letter) { throw '目标盘符已被占用。' }
    foreach ($p in @(Get-Partition)) {
        if ($p.DriveLetter -eq $letter -or @($p.AccessPaths) -contains ([string]$letter + ':\')) { throw '目标盘符已被挂载。' }
    }
}
Assert-FreeLetter
";

        internal const string CreationScript = "try {\n" + Header + @"
$end = $start + $length
if ($disk.NumberOfPartitions -eq 0) { $prior = @(Get-Partition | Where-Object DiskNumber -eq $diskNumber) }
else { $prior = @(Get-Partition -DiskNumber $disk.Number) }
if ($prior.Count -ne $disk.NumberOfPartitions -or $disk.LargestFreeExtent -lt $length -or $end -gt ($disk.Size - 1MB)) {
    throw '所选区域已不满足新建分区条件。'
}
$ids = [Collections.Generic.HashSet[guid]]::new()
$last = 0
foreach ($p in ($prior | Sort-Object Offset)) {
    $id = [guid]$p.Guid
    if ($id -eq [guid]::Empty -or -not $ids.Add($id) -or $p.DiskNumber -ne $diskNumber -or $p.DiskId -ne $devicePath -or
        $null -eq $p.Offset -or $p.Offset -lt $last -or $p.Size -le 0 -or $p.Offset -gt $disk.Size -or
        $p.Size -gt ($disk.Size - $p.Offset)) { throw '已有分区记录无效或范围重叠。' }
    $last = $p.Offset + $p.Size
    if ($p.Offset -lt $end -and $last -gt $start) { throw '所选区域已被占用。' }
}
} catch { throw ('[DISKDESK_STAGE:NOT_CREATED] ' + $_.Exception.Message) }
try {
    $created = @(New-Partition -InputObject $disk -Offset $start -Alignment 1MB -Size $length -GptType $basicData -DriveLetter $letter)
} catch { throw ('[DISKDESK_STAGE:UNCONFIRMED] ' + $_.Exception.Message) }
$newId = [guid]::Empty
if ($created.Count -ne 1 -or -not [guid]::TryParse([string]$created[0].Guid, [ref]$newId) -or
    $newId -eq [guid]::Empty -or $ids.Contains($newId)) {
    throw '[DISKDESK_STAGE:UNCONFIRMED] 无法核对 Windows 新建的分区。请刷新磁盘布局核对。'
}
$formatSubmitted = $false
try {
    $newPartition = @(Get-Partition -DiskNumber $disk.Number | Where-Object { [guid]$_.Guid -eq $newId })
    if ($newPartition.Count -ne 1 -or $newPartition[0].DiskId -ne $devicePath -or $newPartition[0].Offset -ne $start -or
        $newPartition[0].Size -ne $length -or $newPartition[0].GptType -ne $basicData -or $newPartition[0].DriveLetter -ne $letter) {
        throw '新分区与预览不符，未格式化。请刷新磁盘布局核对。'
    }
    Assert-DataPartition $newPartition[0]
    $newVolume = @(Get-Volume -Partition $newPartition[0])
    if ($newVolume.Count -ne 1 -or $newVolume[0].DriveLetter -ne $letter -or
        (-not [string]$newVolume[0].FileSystem -and -not [string]$newVolume[0].FileSystemType) -or
        [string]$newVolume[0].FileSystem -notin @('', 'RAW', 'Unknown') -or
        [string]$newVolume[0].FileSystemType -notin @('', 'RAW', 'Unknown')) {
        throw '无法确认新建分区仍为空白，已停止格式化。'
    }
    $formatSubmitted = $true
    Format-Volume -InputObject $newVolume[0] -FileSystem NTFS -NewFileSystemLabel $env:DISKDESK_VOLUME_LABEL -Confirm:$false | Out-Null
    $formatted = @(Get-Volume -Partition $newPartition[0])
    if ($formatted.Count -ne 1 -or $formatted[0].DriveLetter -ne $letter -or $formatted[0].FileSystem -ne 'NTFS') {
        throw 'Windows 未返回可核对的格式化结果。请刷新磁盘布局。'
    }
} catch {
    $msg = $_.Exception.Message
    if ($formatSubmitted) { throw ('[DISKDESK_STAGE:FORMAT_UNCONFIRMED] ' + $msg) }
    throw ('[DISKDESK_STAGE:CREATED_UNFORMATTED] ' + $msg)
}
";

        internal const string LetterScript = Header + @"
$partNumber = [uint32]::Parse($env:DISKDESK_PARTITION_NUMBER, [Globalization.CultureInfo]::InvariantCulture)
$partId = [guid]$env:DISKDESK_PARTITION_ID
$oldLetter = $env:DISKDESK_OLD_LETTER
function Get-ConfirmedPartition([char]$expectedLetter) {
    $partition = @(Get-Partition -DiskNumber $disk.Number -PartitionNumber $partNumber)
    if ($partition.Count -ne 1) { throw 'Windows 无法唯一确认待调整分区。' }
    $item = $partition[0]
    if ([guid]$item.Guid -ne $partId -or $item.DiskId -ne $devicePath -or $item.DriveLetter -ne $expectedLetter -or
        $item.Offset -ne $start -or $item.Size -ne $length -or $item.GptType -ne $basicData -or
        $item.PartitionNumber -ne $partNumber) { throw '分区与确认的预览不一致。' }
    Assert-DataPartition $item
    return $item
}
Get-ConfirmedPartition $oldLetter | Out-Null
$paging = @(Get-CimInstance -ClassName Win32_PageFileUsage) + @(Get-CimInstance -ClassName Win32_PageFileSetting)
foreach ($entry in $paging) {
    $name = ([string]$entry.Name).Trim().Replace('/', '\')
    if ($name -notmatch '\A[A-Za-z]:\\(?:[^\\:*?]+\\)*pagefile\.sys\z' -or $name.Substring(0,1) -eq $oldLetter) {
        throw '分页文件位置无法确认或引用了原盘符。'
    }
}
$volumes = @(Get-CimInstance -Namespace 'root/CIMV2/Security/MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume |
    Where-Object DriveLetter -eq ($oldLetter + ':'))
if ($volumes.Count -ne 1) { throw '无法在执行前确认 BitLocker 状态。' }
$conversion = @(Invoke-CimMethod -InputObject $volumes[0] -MethodName GetConversionStatus -Arguments @{PrecisionFactor=[uint32]0})
if ($conversion.Count -ne 1 -or
    ($conversion[0].ReturnValue -isnot [uint32] -and $conversion[0].ReturnValue -isnot [int]) -or
    ($conversion[0].ConversionStatus -isnot [uint32] -and $conversion[0].ConversionStatus -isnot [int]) -or
    $conversion[0].ReturnValue -ne 0 -or $conversion[0].ConversionStatus -ne 0) {
    throw '该卷的 BitLocker 状态不允许更改盘符。'
}
Assert-FreeLetter
$current = Get-ConfirmedPartition $oldLetter
Set-Partition -InputObject $current -NewDriveLetter $letter -Confirm:$false
try { Get-ConfirmedPartition $letter | Out-Null }
catch { throw 'Windows 未能复核更改后的分区及盘符，请刷新布局核对，勿直接重试。' }
";
    }
}
