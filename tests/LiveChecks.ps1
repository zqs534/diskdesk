param([Parameter(Mandatory=$true)][string]$Program, [switch]$Expansion, [switch]$CleanupFixture, [switch]$PartitionPreview, [switch]$CacheFixture, [switch]$CachePreview, [switch]$DryRunFixture, [switch]$NativePreview, [switch]$Win32PreviewFixture, [switch]$GeneralPartitionPreview, [switch]$ScanTargetFixture, [switch]$ElevationPreview, [switch]$Win32ExecutionFixture, [switch]$Win32BackupCleanupFixture)

$ErrorActionPreference = 'Stop'
$configuredSystemDrive = ([string]$env:SystemDrive).Trim()
$systemLetter = if ($configuredSystemDrive -match '^[a-z]:[\\/]?$') { $configuredSystemDrive.ToUpperInvariant().Substring(0, 2) } else { 'C:' }
$systemName = $systemLetter.Substring(0, 1) + ' 盘'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = Join-Path $env:TEMP ('DiskDeskLive-' + [Guid]::NewGuid().ToString('N'))
$process = $null
$createdRoot = $false

function Wait-Until([scriptblock]$Check, [string]$Label, [int]$Seconds = 30) {
    $timeout = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        if ($process.HasExited) { throw "Windows app exited while checking $Label." }
        $result = $null
        try { $result = & $Check }
        catch {
            $errorCause = $_.Exception
            while ($errorCause -and $errorCause -isnot [System.Windows.Automation.ElementNotAvailableException]) {
                $errorCause = $errorCause.InnerException
            }
            if (-not $errorCause) { throw }
        }
        if ($result) { return $result }
        Start-Sleep -Milliseconds 175
    } while ([DateTime]::UtcNow -lt $timeout)
    throw "Timed out checking $Label."
}

function Find-Control([string]$Name, [System.Windows.Automation.ControlType]$ControlType) {
    $property = [System.Windows.Automation.AutomationElement]::NameProperty
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $Name)
    if ($ControlType) {
        $type = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $ControlType)
        $condition = [System.Windows.Automation.AndCondition]::new($condition, $type)
    }
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Invoke-Control([string]$Name) {
    $control = Wait-Until { $item = Find-Control $Name; if ($item -and $item.Current.IsEnabled) { $item } } $Name
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Set-Field([string]$Name, [string]$Value) {
    $control = Wait-Until { Find-Control $Name ([System.Windows.Automation.ControlType]::Edit) } $Name
    $control.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Value)
}

function Get-Checkbox([string]$Name) {
    $control = Wait-Until { Find-Control $Name ([System.Windows.Automation.ControlType]::CheckBox) } $Name
    $control.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
}

function Select-Option([string]$Combo, [string]$Option) {
    $control = Wait-Until { Find-Control $Combo ([System.Windows.Automation.ControlType]::ComboBox) } $Combo
    $dropdown = $control.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $dropdown.Expand()
    $name = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Option)
    $selectable = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
    $condition = [System.Windows.Automation.AndCondition]::new($name, $selectable)
    $item = Wait-Until { $control.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition) } "option for $Combo"
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    try { if ($dropdown.Current.ExpandCollapseState -eq 'Expanded') { $dropdown.Collapse() } }
    catch [System.Windows.Automation.ElementNotAvailableException] { }
}

function Snapshot-Files {
    $directory = Join-Path $root 'data/snapshots'
    if (Test-Path -LiteralPath $directory) { Get-ChildItem -LiteralPath $directory -Filter 'snapshot-*.json' }
}

function Write-TestCacheBlock([string]$Directory, [byte]$Index) {
    $file = Join-Path $Directory "data_$Index"
    $entrySize = switch ($Index) { 0 { 36 } 1 { 256 } 2 { 1024 } default { 4096 } }
    $maxEntries = 16
    $bytes = [byte[]]::new(8192 + $maxEntries * $entrySize)
    [Array]::Copy([BitConverter]::GetBytes([uint32]3238316739), $bytes, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]131072), 0, $bytes, 4, 4)
    $bytes[8] = $Index
    [Array]::Copy([BitConverter]::GetBytes([int32]$entrySize), 0, $bytes, 12, 4)
    [Array]::Copy([BitConverter]::GetBytes([int32]$maxEntries), 0, $bytes, 20, 4)
    [IO.File]::WriteAllBytes($file, $bytes)
    $file
}

function Write-TestCacheIndex([string]$Directory, [uint32]$ExternalNumber) {
    $d1 = Join-Path $Directory 'data_1'
    $d1Bytes = [byte[]]::new(8192 + 16 * 256)
    [Array]::Copy([BitConverter]::GetBytes([uint32]0xC104CAC3), $d1Bytes, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]0x00020000), 0, $d1Bytes, 4, 4)
    [Array]::Copy([BitConverter]::GetBytes([int16]1), 0, $d1Bytes, 8, 2)
    [Array]::Copy([BitConverter]::GetBytes([int32]256), 0, $d1Bytes, 12, 4)
    [Array]::Copy([BitConverter]::GetBytes([int32]1), 0, $d1Bytes, 16, 4)
    [Array]::Copy([BitConverter]::GetBytes([int32]16), 0, $d1Bytes, 20, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32](0x80000000 -bor ($ExternalNumber -band 0x00FFFFFF))), 0, $d1Bytes, 8192 + 0x38, 4)
    [IO.File]::WriteAllBytes($d1, $d1Bytes)

    $idx = Join-Path $Directory 'index'
    $idxBytes = [byte[]]::new(368 + 16 * 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]0xC103CAC3), $idxBytes, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]0x00030000), 0, $idxBytes, 4, 4)
    [Array]::Copy([BitConverter]::GetBytes([int32]1), 0, $idxBytes, 8, 4)
    [Array]::Copy([BitConverter]::GetBytes([int32]$ExternalNumber), 0, $idxBytes, 16, 4)
    [Array]::Copy([BitConverter]::GetBytes([int32]16), 0, $idxBytes, 28, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]0xA0010000), 0, $idxBytes, 368, 4)
    [IO.File]::WriteAllBytes($idx, $idxBytes)
    $d1
}

function Open-CleaningOptions {
    Invoke-Control "扫描 $systemName"
    $null = Wait-Until { $button = Find-Control '深度扫描'; if ($button -and $button.Current.IsEnabled) { $button } } 'cache scan' 60
    Invoke-Control '可清理项'
}

function Assert-MigrationHistory([string]$Status, [bool]$Active) {
    $label = if ($Active) { '可回滚' } else { '不可回滚' }
    $expected = "测试 Win32 软件 · $Status · $label`n原路径  $source`n新路径  $target\Win32 Installed"
    $null = Wait-Until { Find-Control $expected } "migration history $Status"
    foreach ($action in '回滚 Win32 迁移','清理回滚副本') {
        $button = Find-Control $action ([System.Windows.Automation.ControlType]::Button)
        if (!$button -or $button.Current.IsEnabled -ne $Active) { throw "Wrong action state for $action after $Status" }
    }
}

function Read-Partitions {
    Get-CimInstance -Namespace root/Microsoft/Windows/Storage -ClassName MSFT_Partition
}

function Get-OwnedDialog([string]$Title) {
    if (-not ('DiskDeskTestWindow' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class DiskDeskTestWindow {
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    public static extern IntPtr Find(IntPtr windowClass, string title);
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
'@
    }
    Wait-Until {
        $ownedHandle = [DiskDeskTestWindow]::Find([IntPtr]::Zero, $Title)
        [uint32]$ownerId = 0
        if ($ownedHandle -ne [IntPtr]::Zero) {
            $null = [DiskDeskTestWindow]::GetWindowThreadProcessId($ownedHandle, [ref]$ownerId)
            if ($ownerId -eq $process.Id) { [System.Windows.Automation.AutomationElement]::FromHandle($ownedHandle) }
        }
    } $Title
}

function Read-PagingVolumes {
    Get-CimInstance -ClassName Win32_PageFileUsage | ForEach-Object { [IO.Path]::GetPathRoot($_.Name).TrimEnd('\') } | Select-Object -Unique
}

function Find-PagingDataPartition($Partitions, $PagingVolumes) {
    $Partitions | Where-Object { "$($_.DriveLetter):" -in $PagingVolumes -and -not ($_.IsBoot -or $_.IsSystem -or $_.IsHidden -or $_.IsOffline -or $_.IsReadOnly) -and
        $_.TransitionState -eq 1 -and $_.GptType -eq '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}' } | Select-Object -First 1
}

function Format-Size([long]$Bytes) {
    if ($Bytes -ge 1TB) { return '{0:N1} TiB' -f ($Bytes / 1TB) }
    if ($Bytes -ge 1GB) { return '{0:N1} GiB' -f ($Bytes / 1GB) }
    if ($Bytes -ge 1MB) { return '{0:N1} MiB' -f ($Bytes / 1MB) }
    if ($Bytes -ge 1KB) { return '{0:N1} KiB' -f ($Bytes / 1KB) }
    return '{0:N0} B' -f $Bytes
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $createdRoot = $true
    $exe = Join-Path $root 'DiskDesk.exe'
    Copy-Item -LiteralPath $Program -Destination $exe
    $process = Start-Process -FilePath $exe -ArgumentList ('"' + $root + '"') -WindowStyle Hidden -PassThru
    $handle = Wait-Until { $process.Refresh(); if ($process.MainWindowHandle -ne [IntPtr]::Zero) { $process.MainWindowHandle } } 'window'
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    if ($ElevationPreview) {
        Invoke-Control '磁盘分区'
        Invoke-Control '以管理员身份启动'
        $dialog = Get-OwnedDialog '请求管理员权限'
        $owner = $window
        $window = $dialog
        $field = Wait-Until {
            Find-Control '将要执行的命令 / 变更摘要' ([System.Windows.Automation.ControlType]::Edit)
        } 'plain-text elevation summary'
        $value = $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current
        if (!$value.IsReadOnly -or !$value.Value.Contains($exe) -or !$value.Value.Contains('启动动作：打开程序。')) {
            throw 'The elevation dialog does not expose the exact launch path and planned action.'
        }
        Invoke-Control '取消'
        $null = Wait-Until { [DiskDeskTestWindow]::Find([IntPtr]::Zero, '请求管理员权限') -eq [IntPtr]::Zero } 'cancel before UAC'
        $window = $owner
        Write-Output 'PASS: pre-UAC dialog shows a read-only summary and cancels without requesting elevation.'
        return
    }
    if ($ScanTargetFixture) {
        $a = Join-Path $root 'CandidateA'
        New-Item -ItemType Directory -Path $a | Out-Null
        $file = Join-Path $a 'scan-target-fixture.bin'
        [IO.File]::WriteAllText($file, 'fixture only')
        (Get-Item -LiteralPath $file).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-10)
        Open-CleaningOptions
        (Get-Checkbox '待选测试目录').Toggle()
        $other = [IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq 'Fixed' -and $_.IsReady -and $_.Name.TrimEnd('\') -ne $systemLetter } | Select-Object -First 1
        if (!$other) { throw 'The scan target check needs a second accessible fixed volume.' }
        Select-Option '扫描目标盘' $other.Name.TrimEnd('\')
        $null = Wait-Until { Find-Control '完成扫描后，将显示所选卷内符合规则的清理候选项。' } 'clear old cleanup selection'
        $scan = Find-Control '深度扫描' ([System.Windows.Automation.ControlType]::Button)
        $quick = Find-Control '快速扫描' ([System.Windows.Automation.ControlType]::Button)
        if (!$scan.Current.IsEnabled -or $quick.Current.IsEnabled) { throw 'Use deep scan on a secondary volume.' }
        Select-Option '扫描目标盘' $systemLetter
        $null = Wait-Until { Find-Control '完成扫描后，将显示所选卷内符合规则的清理候选项。' } 'no stale selection after switching back'
        if ((Get-Content -LiteralPath $file -Raw) -ne 'fixture only') { throw 'Switching scan targets changed the fixture.' }
        Invoke-Control '空间大户'
        $null = Wait-Until { Find-Control '正在只读检测  等待切换测试盘…' } 'first diagnostics worker started'
        Select-Option '扫描目标盘' $other.Name.TrimEnd('\')
        $null = Wait-Until { Find-Control ('测试诊断 ' + $other.Name) } 'automatic diagnostics on new drive' 12
        if (Find-Control '取消诊断') { throw 'Stale diagnostics cancellation button after switch.' }
        Invoke-Control '按目录'
        Select-Option '扫描目标盘' $systemLetter
        Invoke-Control '空间大户'
        $null = Wait-Until { Find-Control ('测试诊断 ' + $systemLetter + '\') } 'diagnostics after returning to tab'
        Write-Output 'PASS: changing drives detaches the old diagnostics worker and automatically diagnoses the selected drive.'
        Write-Output 'PASS: system volume is the default, secondary volume is selectable, and switching discards stale cleanup selections.'
        return
    }
    if ($GeneralPartitionPreview) {
        Invoke-Control '磁盘分区'
        $null = Wait-Until { Find-Control '从未分配空间新建分区' } 'general partition creation controls'
        $null = Wait-Until { Find-Control '更改数据分区盘符' } 'general drive-letter controls'
        $used = @([IO.DriveInfo]::GetDrives() | ForEach-Object Name)
        $empty = 68..90 | ForEach-Object { ([char]$_).ToString() + ':' } | Where-Object { $used -notcontains ($_ + '\') } | Select-Object -First 1
        $pagingPartition = Find-PagingDataPartition (Read-Partitions) (Read-PagingVolumes)
        if ($empty -and $pagingPartition) {
            Select-Option '原盘符' "$($pagingPartition.DriveLetter):"
            Select-Option '目标盘符' $empty
            Invoke-Control '预览更改盘符'
            $null = Wait-Until { Find-Control '更改盘符需要确认卷未加密且没有分页文件。' } 'protect live paging drive'
            if (Find-Control '确认更改盘符' ([System.Windows.Automation.ControlType]::Button)) { throw 'A protected data partition has an apply button.' }
            Write-Output 'PASS: drive-letter preview protects the live paging volume.'
        }
        Write-Output 'PASS: general partition controls appear independently of the transfer preview.'
        return
    }
    if ($Win32PreviewFixture -or $Win32ExecutionFixture -or $Win32BackupCleanupFixture) {
        if ($Win32ExecutionFixture -or $Win32BackupCleanupFixture) {
            $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
            $security = [Security.AccessControl.DirectorySecurity]::new()
            $security.SetAccessRuleProtection($true, $false)
            $security.SetOwner($sid)
            $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
            $security.AddAccessRule($rule)
            Set-Acl -LiteralPath $root -AclObject $security
        }
        $source = Join-Path $root 'Win32 Installed'
        $target = Join-Path $root 'Win32 Destination'
        New-Item -ItemType Directory -Path $source,$target | Out-Null
        $file = Join-Path $source 'fake-app.exe'
        [IO.File]::WriteAllText($file, 'test data only')
        Invoke-Control '软件迁移'
        Invoke-Control '迁移历史'
        $null = Wait-Until { Find-Control '暂无 Win32 迁移记录。' } 'empty migration history'
        Invoke-Control '读取 Win32 软件'
        Select-Option '已安装的 Win32 软件' '测试 Win32 软件 1.0'
        Set-Field 'Win32 目标父目录' $target
        Invoke-Control '生成 Win32 预览'
        $null = Wait-Until { Find-Control 'Win32 迁移预览已生成。' } 'Win32 preview'
        Invoke-Control '校验 Win32 预览'
        $null = Wait-Until { Find-Control 'Win32 只读校验通过。' } 'Win32 read-only validation'
        if ((Get-Content -LiteralPath $file -Raw) -ne 'test data only' -or @(Get-ChildItem $target -Force).Count) {
            throw 'Win32 validation modified the source or target fixture.'
        }
        if ($Win32ExecutionFixture -or $Win32BackupCleanupFixture) {
            Invoke-Control '执行 Win32 迁移'
            $owner = $window
            $window = Get-OwnedDialog '确认 Win32 迁移'
            Invoke-Control '开始迁移'
            $window = $owner
            $null = Wait-Until { Find-Control '回滚 Win32 迁移' ([System.Windows.Automation.ControlType]::Button) } 'verified Win32 migration'
            $destination = Join-Path $target 'Win32 Installed/fake-app.exe'
            Assert-MigrationHistory '已迁移' $true
            if (-not ((Get-Item -LiteralPath $source).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Get-Content -LiteralPath $destination -Raw) -ne 'test data only') { throw 'Execution did not switch the fixture installation path.' }
            if ($Win32BackupCleanupFixture) {
                $backup = @(Get-ChildItem -LiteralPath $root -Directory -Force -Filter '.DiskDesk-*-backup')
                if ($backup.Count -ne 1) { throw 'Expected a single temporary rollback directory.' }
                $backupFile = Join-Path $backup[0].FullName 'fake-app.exe'
                Invoke-Control '清理回滚副本'
                $window = Get-OwnedDialog '确认软件可用'
                Invoke-Control '取消'
                $null = Wait-Until { [DiskDeskTestWindow]::Find([IntPtr]::Zero, '确认软件可用') -eq [IntPtr]::Zero } 'cancel usability confirmation'
                $window = $owner
                if ((Find-Control '回滚副本清理预览') -or !(Test-Path -LiteralPath $backupFile)) {
                    throw 'Canceling the first confirmation must leave the fixture intact without showing a preview.'
                }
                Invoke-Control '清理回滚副本'
                $window = Get-OwnedDialog '确认软件可用'
                Invoke-Control '已验证可用，预览清理'
                $window = $owner
                $null = Wait-Until { Find-Control '回滚副本清理预览' } 'backup cleanup preview'
                if (!(Test-Path -LiteralPath $backupFile)) { throw 'Preview removed a backup file.' }
                Invoke-Control '确认永久删除副本'
                $window = Get-OwnedDialog '永久删除回滚副本'
                Invoke-Control '取消'
                $null = Wait-Until { [DiskDeskTestWindow]::Find([IntPtr]::Zero, '永久删除回滚副本') -eq [IntPtr]::Zero } 'cancel deletion confirmation'
                $window = $owner
                if (!(Test-Path -LiteralPath $backupFile)) { throw 'Canceling the second confirmation removed a backup file.' }
                Invoke-Control '确认永久删除副本'
                $window = Get-OwnedDialog '永久删除回滚副本'
                Invoke-Control '永久删除'
                $window = $owner
                Assert-MigrationHistory '副本已清理' $false
                Invoke-Control '刷新迁移历史'
                $null = Wait-Until { Find-Control '已读取 Win32 迁移历史。' } 'history refresh'
                Assert-MigrationHistory '副本已清理' $false
                if ((Test-Path -LiteralPath $backup[0].FullName) -or (Get-Content -LiteralPath $destination -Raw) -ne 'test data only' -or
                    (Get-Content -LiteralPath $file -Raw) -ne 'test data only') { throw 'Backup cleanup changed the fixture app or failed to remove the approved backup.' }
                Write-Output 'PASS: both Win32 cleanup confirmation cancellations preserve the fixture, and confirmed cleanup deletes only its backup.'
                return
            }
            Invoke-Control '回滚 Win32 迁移'
            $window = Get-OwnedDialog '确认 Win32 迁移回滚'
            Invoke-Control '恢复原目录'
            $window = $owner
            $null = Wait-Until { Find-Control 'Win32 回滚完成。目标目录已保留。' } 'Win32 rollback'
            Assert-MigrationHistory '已回滚' $false
            if (((Get-Item -LiteralPath $source).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Get-Content -LiteralPath $file -Raw) -ne 'test data only' -or !(Test-Path -LiteralPath $destination)) {
                throw 'Win32 rollback should restore the original directory and preserve the target copy.'
            }
            Write-Output 'PASS: Win32 WPF migration and rollback change only the isolated fixture installation.'
            return
        }
        [IO.File]::WriteAllText($file, 'fake data only')
        Invoke-Control '校验 Win32 预览'
        $null = Wait-Until { Find-Control 'Win32 操作未完成 · 安装目录内容已变化，请重新生成预览：fake-app.exe' } 'Win32 modified-file rejection'
        if (@(Get-ChildItem $target -Force).Count) { throw 'Win32 preview created a target.' }
        Write-Output 'PASS: Win32 UI lists fixture software, previews and verifies by reading only, and blocks changed content.'
        return
    }
    if ($NativePreview) {
        Invoke-Control '磁盘分区'
        $null = Wait-Until { Find-Control '调整单个分区' } 'partition adjustment UI'
        $parts = @(Read-Partitions)
        $systemPart = $parts | Where-Object { "$($_.DriveLetter):" -eq $systemLetter } | Select-Object -First 1
        if ($systemPart -and ($parts | Where-Object { $_.DiskNumber -eq $systemPart.DiskNumber -and $_.Offset -eq ($systemPart.Offset + $systemPart.Size) })) {
            Select-Option '要调整的盘符' $systemLetter
            Select-Option '调整方式' '扩展'
            Invoke-Control '核对调整方案'
            $null = Wait-Until {
                $texts = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
                $texts | Where-Object { $_.Current.Name.StartsWith('扩展空间必须在该分区右侧紧邻。') } | Select-Object -First 1
            } 'noncontiguous space blocked'
            if (Find-Control '确认扩展') { throw 'An invalid layout offers a resize confirmation.' }
        }
        $pagingPartition = Find-PagingDataPartition $parts (Read-PagingVolumes)
        if ($pagingPartition) {
            Select-Option '要调整的盘符' "$($pagingPartition.DriveLetter):"
            Select-Option '调整方式' '压缩'
            Invoke-Control '核对调整方案'
            $null = Wait-Until {
                $texts = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
                $texts | Where-Object { $_.Current.Name.Contains('分页文件 存在') } | Select-Object -First 1
            } 'active page file on selected data partition'
            if (Find-Control '确认压缩') { throw 'A volume with an active page file offers a shrink confirmation.' }
        }
        Invoke-Control '软件迁移'
        Invoke-Control '读取商店应用'
        $null = Wait-Until { Find-Control '商店应用' ([System.Windows.Automation.ControlType]::ComboBox) } 'Windows Store inventory'
        $targets = @(Get-AppxVolume | Where-Object { -not $_.IsOffline -and $_.PackageStorePath })
        $target = $null
        $localApp = Get-AppxPackage -PackageTypeFilter Main | Where-Object {
            if ($_.NonRemovable -or $_.SignatureKind -ne 'Store' -or !$_.InstallLocation) { return $false }
            $sourceRoot = [IO.Path]::GetPathRoot($_.InstallLocation)
            @($targets | Where-Object { [IO.Path]::GetPathRoot($_.PackageStorePath) -ne $sourceRoot }).Count -ne 0
        } | Sort-Object Name | Select-Object -First 1
        if (!$localApp) { Write-Output 'PASS: read-only partition and Store inventory checks; no cross-volume Store candidate available.'; return }
        $target = $targets | Where-Object { [IO.Path]::GetPathRoot($_.PackageStorePath) -ne [IO.Path]::GetPathRoot($localApp.InstallLocation) } | Select-Object -First 1
        Select-Option '商店应用' $localApp.Name
        Select-Option '目标应用卷' $target.PackageStorePath
        Invoke-Control '预览应用迁移'
        $null = Wait-Until { Find-Control '确认移动应用' ([System.Windows.Automation.ControlType]::Button) } 'approved store move preview'
        $stillInstalled = Get-AppxPackage -Name $localApp.Name | Where-Object PackageFullName -eq $localApp.PackageFullName
        if ($stillInstalled.InstallLocation -ne $localApp.InstallLocation) { throw 'Preview changed the installed application location.' }
        Write-Output 'PASS: native previews block noncontiguous expansion and shrink with paging, and preserve the Store app install location.'
        return
    }
    if ($CacheFixture -or $CachePreview) {
        if ($CacheFixture) {
            $dir = Join-Path $root 'FakeLocalAppData/Google/Chrome/User Data/Default/Cache/Cache_Data'
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
            $keep = Write-TestCacheIndex $dir 1
            $remove = Write-TestCacheBlock $dir 0
            $replace = Join-Path $dir 'f_000001'
            [IO.File]::WriteAllBytes($replace, [byte[]]::new(1024))
            $unknown = Join-Path $dir 'f_000099'
            [IO.File]::WriteAllText($unknown, 'not a valid cache file')
        }
        Open-CleaningOptions
        $toggle = Get-Checkbox '纯缓存'
        if ($toggle.Current.ToggleState -ne 'Off') { throw 'Pure cache is preselected.' }
        if ((Find-Control '预览清理').Current.IsEnabled) { throw 'Preview is enabled without a checked category.' }
        $toggle.Toggle()
        Invoke-Control '预览清理'
        $null = Wait-Until {
            $button = Find-Control '确认清理'
            if ($button -and $button.Current.IsEnabled) { $button }
        } 'pure cache approval screen'
        if ($CacheFixture) {
            if (Find-Control 'f_000099' ([System.Windows.Automation.ControlType]::CheckBox)) { throw 'Unowned external file appeared in preview.' }
            (Get-Checkbox 'data_1').Toggle()
            Move-Item -LiteralPath $replace -Destination (Join-Path $root 'previewed-cache-block.dat')
            [IO.File]::WriteAllBytes($replace, [byte[]]::new(2048))
            Invoke-Control '确认清理'
            $null = Wait-Until { Find-Control "${systemName}实际可用空间变化" } 'cache cleanup result'
            if ((Test-Path -LiteralPath $remove) -or -not (Test-Path -LiteralPath $keep) -or
                -not (Test-Path -LiteralPath $replace) -or -not (Test-Path -LiteralPath $unknown) -or
                -not (Test-Path -LiteralPath (Join-Path $dir 'index'))) {
                throw 'Cache confirmation deleted a file outside the still-checked and unchanged set.'
            }
            Write-Output 'PASS: native cache confirmation deletes only explicitly checked and still-identical Cache_Data fixture files.'
        } else {
            Invoke-Control '返回选择'
            Write-Output 'PASS: released EXE shows an unchecked pure-cache category after scanning the system volume and previews recognized files without deleting them.'
        }
        return
    }
    if ($PartitionPreview) {
        Invoke-Control '磁盘分区'
        $null = Wait-Until { Find-Control "${systemName}扩展条件" } 'system volume extension card'
        $parts = @(Read-Partitions)
        $ntfs = @(Get-Volume | Where-Object { $_.DriveLetter -and $_.FileSystem -eq 'NTFS' })
        $eligible = @($parts | Where-Object { $_.DriveLetter -in $ntfs.DriveLetter -and -not ($_.IsReadOnly -or $_.IsOffline) })
        $pair = foreach ($receiver in $eligible) {
            $following = $eligible | Where-Object { $_.DiskNumber -eq $receiver.DiskNumber -and $_.Offset -eq ($receiver.Offset + $receiver.Size) } | Select-Object -First 1
            if ($following -and ($ntfs | Where-Object { $_.DriveLetter -eq $following.DriveLetter -and $_.SizeRemaining -gt 2GB })) {
                [pscustomobject]@{Receiver = $receiver; Donor = $following}
                break
            }
        }
        if (!$pair) { Write-Output 'PASS: only read the live layout; no eligible adjacent pair for the transfer preview.'; return }
        $receiverName = "$($pair.Receiver.DriveLetter) 盘"
        $donorName = "$($pair.Donor.DriveLetter) 盘"
        Select-Option '接收卷' "$($pair.Receiver.DriveLetter):"
        Select-Option '划出卷' "$($pair.Donor.DriveLetter):"
        foreach ($size in 1,2) {
            Set-Field '划出容量 GiB' "$size"
            Invoke-Control '更新预览'
            $expected = "${receiverName}容量  $(Format-Size $pair.Receiver.Size) → $(Format-Size ($pair.Receiver.Size + $size * 1GB))（+$(Format-Size ($size * 1GB))）"
            $null = Wait-Until { Find-Control $expected } 'transfer capacity'
        }
        $null = Wait-Until { Find-Control "目标布局（移动或重建 ${donorName}后）" } 'target preview geometry'
        $null = Wait-Until { Find-Control "橙色空间在 ${donorName}右侧。只压缩 $donorName，${receiverName}增加 0 GiB。" } 'native shrink limitation'
        if ("$($pair.Donor.DriveLetter):" -in @(Read-PagingVolumes)) {
            $null = Wait-Until { Find-Control "${donorName}上有正在使用的 Windows 分页文件，实际调整前需要处理。" } 'active donor page file'
        }
        Set-Field '划出容量 GiB' '0'
        Invoke-Control '更新预览'
        $null = Wait-Until { Find-Control '请输入大于 0 的整 GiB 数。' } 'invalid transfer size'
        Write-Output 'PASS: selected volume pair produces a read-only transfer preview with editable size and the native adjacency limit.'
        return
    }
    if ($CleanupFixture -or $DryRunFixture) {
        $a = Join-Path $root 'CandidateA'
        $b = Join-Path $root 'CandidateB'
        New-Item -ItemType Directory -Path $a,$b | Out-Null
        $remove = Join-Path $a 'remove.bin'
        $keep = Join-Path $a 'keep.bin'
        $outside = Join-Path $b 'unselected.bin'
        $late = Join-Path $a 'added-after-preview.bin'
        foreach ($file in $remove,$keep,$outside) {
            [IO.File]::WriteAllBytes($file,[byte[]]::new(65536))
            (Get-Item -LiteralPath $file).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-10)
        }
        Invoke-Control "扫描 $systemName"
        $null = Wait-Until { $button = Find-Control '深度扫描'; if ($button -and $button.Current.IsEnabled) { $button } } 'fixture scan' 60
        Invoke-Control '可清理项'
        if ((Get-Checkbox '不选测试目录').Current.ToggleState -ne 'Off') { throw 'Cleanup categories should start unchecked.' }
        (Get-Checkbox '待选测试目录').Toggle()
        Invoke-Control '预览清理'
        $null = Wait-Until { Find-Control '确认清理' } 'approval page'
        if (-not (Test-Path -LiteralPath $remove)) { throw 'Opening the preview deleted a file.' }
        (Get-Checkbox 'keep.bin').Toggle()
        [IO.File]::WriteAllBytes($late,[byte[]]::new(4096))
        (Get-Item -LiteralPath $late).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-10)
        if ($DryRunFixture) {
            Invoke-Control '仅预演'
            $null = Wait-Until { Find-Control '预演完成 · 勾选 1 个，通过 1 个，跳过 0 个' } 'dry run of selected file'
            (Get-Checkbox 'keep.bin').Toggle()
            $null = Wait-Until { Find-Control '勾选已变化，可重新预演。' } 'old result cleared after changing selection'
            [IO.File]::AppendAllText($keep, 'changed after preview')
            Invoke-Control '仅预演'
            $null = Wait-Until { Find-Control '预演完成 · 勾选 2 个，通过 1 个，跳过 1 个' } 'dry run detecting changed file'
            Invoke-Control '返回选择'
            Invoke-Control '预演记录'
            $null = Wait-Until { Find-Control '预演完成 · 勾选 2 个，通过 1 个，跳过 1 个' } 'session history after leaving preview'
            $null = Wait-Until { Find-Control ('文件已变化或无法完成只读核对 · ' + $keep) } 'reason recorded for changed file'
            foreach ($file in $remove,$keep,$outside,$late) {
                if (-not (Test-Path -LiteralPath $file)) { throw 'A read-only rehearsal removed a fixture file.' }
            }
            Write-Output 'PASS: native dry run honors selection, detects change, keeps all files, and retains session records.'
            return
        }
        Invoke-Control '确认清理'
        $null = Wait-Until { Find-Control "${systemName}实际可用空间变化" } 'cleanup result'
        if (Test-Path -LiteralPath $remove) { throw 'The approved file was not deleted.' }
        foreach ($file in $keep,$outside,$late) {
            if (-not (Test-Path -LiteralPath $file)) { throw 'An unselected or newly added file was removed.' }
        }
        Write-Output 'PASS: native UI preview and confirmation, per-file checkbox, only selected deletion, measured result.'
        return
    }
    if ($Expansion) {
        Invoke-Control '磁盘分区'
        $null = Wait-Until { Find-Control "${systemName}扩展条件" } 'real partition layout'
        $null = Wait-Until { Find-Control '打开磁盘管理' } 'system disk management entry'
        $advice = @('当前无法直接扩展','Windows 查询支持扩展','需要在磁盘管理中确认') | Where-Object { Find-Control $_ }
        if (-not $advice) { throw 'No read-only extension advice.' }
        $source = Join-Path $root 'Test Portable'
        $parent = Join-Path $root 'New Location'
        New-Item -ItemType Directory -Path (Join-Path $source 'Empty'),$parent -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $source 'settings.ini'),'content for verification')
        Invoke-Control '软件迁移'
        Set-Field '绿色软件目录' $source
        Set-Field '目标父目录' $parent
        Invoke-Control '检查迁移方案'
        $null = Wait-Until { Find-Control '迁移预览' } 'portable copy preview'
        if (Test-Path -LiteralPath (Join-Path $parent 'Test Portable')) { throw 'Preview must not copy files.' }
        Invoke-Control '复制并校验'
        $null = Wait-Until { Find-Control '复制和校验完成' } 'portable copy completion'
        $target = Join-Path $parent 'Test Portable'
        $file = 'settings.ini'
        if ((Get-FileHash -LiteralPath (Join-Path $source $file)).Hash -ne (Get-FileHash -LiteralPath (Join-Path $target $file)).Hash) {
            throw 'Copied file did not have the same content.'
        }
        if (-not (Test-Path -LiteralPath (Join-Path $target 'Empty'))) { throw 'Empty directory was not copied.' }
        Write-Output ('PASS: read-only live partition layout and extension advice ({0}), native migration preview, verified copy, and preserved original.' -f ($advice -join ', '))
        return
    }
    Invoke-Control "扫描 $systemName"
    $null = Wait-Until { $button = Find-Control '深度扫描'; if ($button -and $button.Current.IsEnabled) { $button } } 'quick scan completion' 60
    Invoke-Control '可清理项'
    if (Find-Control '用户临时文件' ([System.Windows.Automation.ControlType]::CheckBox)) {
        (Get-Checkbox '用户临时文件').Toggle()
        Invoke-Control '预览清理'
        $null = Wait-Until { Find-Control '返回选择' } 'cleanup preview'
        Invoke-Control '返回选择'
        Write-Output 'PASS: live quick scan and selectable cleanup preview.'
    } else {
        Write-Output 'PASS: live quick scan. No initially selected candidates; full preview requires an eligible item.'
    }
    Invoke-Control '深度扫描'
    Invoke-Control '取消扫描'
    $null = Wait-Until { Find-Control '扫描已取消。' } 'cancel'
    Invoke-Control '深度扫描'
    $null = Wait-Until { $button = Find-Control '深度扫描'; if ($button -and $button.Current.IsEnabled) { $button } } 'deep scan completion' 120
    Invoke-Control '跳过项'
    Write-Output 'PASS: live deep scan, cancellation, and skipped-items view.'
    Invoke-Control '环境快照'
    Invoke-Control '记录当前环境'
    $first = Wait-Until { Snapshot-Files | Select-Object -First 1 } 'first live snapshot file' 60
    $snapshot = Get-Content -LiteralPath $first.FullName -Raw -Encoding utf8 | ConvertFrom-Json
    if (-not $snapshot.Windows -or -not $snapshot.Build -or -not $snapshot.Cpu -or $snapshot.MemoryBytes -le 0) { throw 'Missing live OS/hardware values.' }
    if (-not $snapshot.Volumes -or -not $snapshot.Disks -or -not $snapshot.Apps) { throw 'Missing live inventory data.' }
    if (-not ($snapshot.Disks.Partitions.Letters -split ', ' -contains $systemLetter)) { throw 'No physical partition records the system drive.' }
    $nativePartitions = @(Get-CimInstance -Namespace 'root/Microsoft/Windows/Storage' -ClassName MSFT_Partition)
    if ($nativePartitions.Count -gt 0) {
        if (-not $snapshot.DiskLayoutComplete) { throw 'Windows Storage was available but the snapshot used the compatibility layout.' }
        foreach ($partition in $nativePartitions) {
            $disk = $snapshot.Disks | Where-Object Index -eq $partition.DiskNumber
            if (-not ($disk.Partitions | Where-Object { $_.Offset -eq $partition.Offset -and $_.Bytes -eq $partition.Size })) {
                throw ('Snapshot omitted partition {0} on disk {1}.' -f $partition.PartitionNumber,$partition.DiskNumber)
            }
        }
    }
    Invoke-Control '记录当前环境'
    $null = Wait-Until { if (@(Snapshot-Files).Count -ge 2) { $true } } 'second live snapshot file' 60
    Invoke-Control '对比两份快照'
    $null = Wait-Until { Find-Control '对比方向：较早快照 → 较新快照。' } 'snapshot comparison'
    Write-Output ('PASS: 2 live snapshots, {0} physical disks, {1} partitions, {2} registered desktop apps, and snapshot comparison.' -f $snapshot.Disks.Count,@($snapshot.Disks.Partitions).Count,$snapshot.Apps.Count)
    $process.Refresh()
    Write-Output ('Working set after the live workflow: {0:N1} MiB.' -f ($process.WorkingSet64 / 1MB))
} finally {
    $cleanupFailures = [System.Collections.Generic.List[string]]::new()
    $hostStillRunning = $false
    if ($process -and -not $process.HasExited) {
        $null = $process.CloseMainWindow()
        if (-not $process.WaitForExit(5000)) {
            try { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } catch {}
            if (-not $process.WaitForExit(5000)) {
                $hostStillRunning = $true
                $cleanupFailures.Add("Failed to stop test host process ($($process.Id)).")
            }
        }
    }
    if ($createdRoot -and (Test-Path -LiteralPath $root)) {
        $base = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $env:TEMP).Path)
        $resolved = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $root).Path)
        if ((Split-Path -Parent $resolved) -eq $base -and (Split-Path -Leaf $resolved) -match '^DiskDeskLive-[a-f0-9]{32}$') {
            if ($hostStillRunning) {
                $residual = @($resolved) + @(Get-ChildItem -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
                $cleanupFailures.Add("Residual test directory preserved while host is still running:`n" + ($residual -join "`n"))
            } else {
                try {
                    Get-ChildItem -LiteralPath $resolved -Directory -Recurse -Force -ErrorAction Stop |
                        Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 } |
                        Sort-Object { $_.FullName.Length } -Descending |
                        ForEach-Object { [IO.Directory]::Delete($_.FullName) }
                    Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction Stop
                } catch {
                    $cleanupFailures.Add("LiveChecks cleanup error: $($_.Exception.Message)")
                }
                if (Test-Path -LiteralPath $resolved) {
                    $residual = @($resolved) + @(Get-ChildItem -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
                    $cleanupFailures.Add("LiveChecks cleanup failed; residual paths remain:`n" + ($residual -join "`n"))
                }
            }
        }
    }
    if ($cleanupFailures.Count -gt 0) {
        throw ($cleanupFailures -join "`n")
    }
}
