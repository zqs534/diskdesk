param([Parameter(Mandatory=$true)][string]$Program, [switch]$Expansion, [switch]$CleanupFixture, [switch]$PartitionPreview, [switch]$CacheFixture, [switch]$CachePreview, [switch]$DryRunFixture, [switch]$NativePreview, [switch]$Win32PreviewFixture, [switch]$GeneralPartitionPreview)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = Join-Path $env:TEMP ('DiskDeskLive-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$exe = Join-Path $root 'DiskDesk.exe'
Copy-Item -LiteralPath $Program -Destination $exe
$process = Start-Process -FilePath $exe -ArgumentList ('"' + $root + '"') -WindowStyle Hidden -PassThru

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
    if ($dropdown.Current.ExpandCollapseState -eq 'Expanded') { $dropdown.Collapse() }
}

function Snapshot-Files {
    $directory = Join-Path $root 'data/snapshots'
    if (Test-Path -LiteralPath $directory) { Get-ChildItem -LiteralPath $directory -Filter 'snapshot-*.json' }
}

function Write-TestCacheBlock([string]$Directory, [byte]$Index) {
    $file = Join-Path $Directory "data_$Index"
    $bytes = [byte[]]::new(8192)
    [Array]::Copy([BitConverter]::GetBytes([uint32]3238316739), $bytes, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]131072), 0, $bytes, 4, 4)
    $bytes[8] = $Index
    [IO.File]::WriteAllBytes($file, $bytes)
    $file
}

function Open-CleaningOptions {
    Invoke-Control '扫描 C 盘'
    $null = Wait-Until { $button = Find-Control '深度扫描'; if ($button -and $button.Current.IsEnabled) { $button } } 'cache scan' 60
    Invoke-Control '可清理项'
}

try {
    $handle = Wait-Until { $process.Refresh(); if ($process.MainWindowHandle -ne [IntPtr]::Zero) { $process.MainWindowHandle } } 'window'
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
    if ($GeneralPartitionPreview) {
        Invoke-Control '磁盘分区'
        $null = Wait-Until { Find-Control '从未分配空间新建分区' } 'general partition creation controls'
        $null = Wait-Until { Find-Control '更改数据分区盘符' } 'general drive-letter controls'
        $used = @([IO.DriveInfo]::GetDrives() | ForEach-Object Name)
        $empty = 68..90 | ForEach-Object { ([char]$_).ToString() + ':' } | Where-Object { $used -notcontains ($_ + '\') } | Select-Object -First 1
        if (!$empty) { throw 'The read-only drive-letter test requires an available letter.' }
        Select-Option '原盘符' 'F:'
        Select-Option '目标盘符' $empty
        Invoke-Control '预览更改盘符'
        $null = Wait-Until { Find-Control '更改盘符需要确认卷未加密且没有分页文件。' } 'protect live paging drive'
        if (Find-Control '确认更改盘符' ([System.Windows.Automation.ControlType]::Button)) { throw 'A protected data partition has an apply button.' }
        Write-Output 'PASS: general partition controls appear independently of the F-to-C preview; drive-letter preview protects the live paging volume.'
        return
    }
    if ($Win32PreviewFixture) {
        $source = Join-Path $root 'Win32 Installed'
        $target = Join-Path $root 'Win32 Destination'
        New-Item -ItemType Directory -Path $source,$target | Out-Null
        $file = Join-Path $source 'fake-app.exe'
        [IO.File]::WriteAllText($file, 'test data only')
        Invoke-Control '软件迁移'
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
        [IO.File]::WriteAllText($file, 'fake data only')
        Invoke-Control '校验 Win32 预览'
        $null = Wait-Until { Find-Control 'Win32 检查未通过 · 安装目录内容已变化，请重新生成预览：fake-app.exe' } 'Win32 modified-file rejection'
        if (@(Get-ChildItem $target -Force).Count) { throw 'Win32 preview created a target.' }
        Write-Output 'PASS: Win32 UI lists fixture software, previews and verifies by reading only, and blocks changed content.'
        return
    }
    if ($NativePreview) {
        Invoke-Control '磁盘分区'
        $null = Wait-Until { Find-Control '调整单个分区' } 'partition adjustment UI'
        Select-Option '要调整的盘符' 'C:'
        Select-Option '调整方式' '扩展'
        Invoke-Control '核对调整方案'
        $null = Wait-Until {
            $texts = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
            $texts | Where-Object { $_.Current.Name.StartsWith('扩展空间必须在该分区右侧紧邻。') } | Select-Object -First 1
        } 'noncontiguous space blocked'
        if (Find-Control '确认扩展') { throw 'An invalid layout offers a resize confirmation.' }
        Select-Option '要调整的盘符' 'F:'
        Select-Option '调整方式' '压缩'
        Invoke-Control '核对调整方案'
        $null = Wait-Until {
            $texts = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
            $texts | Where-Object { $_.Current.Name.Contains('分页文件 存在') } | Select-Object -First 1
        } 'active page file on F'
        if (Find-Control '确认压缩') { throw 'A volume with an active page file offers a shrink confirmation.' }
        Invoke-Control '软件迁移'
        Invoke-Control '读取商店应用'
        $null = Wait-Until { Find-Control '商店应用' ([System.Windows.Automation.ControlType]::ComboBox) } 'Windows Store inventory'
        $localApp = Get-AppxPackage -PackageTypeFilter Main | Where-Object {
            -not $_.NonRemovable -and $_.SignatureKind -eq 'Store' -and $_.InstallLocation -like 'C:\*'
        } | Sort-Object Name | Select-Object -First 1
        $target = Get-AppxVolume | Where-Object { -not $_.IsOffline -and $_.PackageStorePath -like 'D:\*' } | Select-Object -First 1
        if (!$localApp -or !$target) { throw 'This live test requires a Store app on C: and a registered application volume on D:.' }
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
            $remove = Write-TestCacheBlock $dir 0
            $keep = Write-TestCacheBlock $dir 1
            $replace = Write-TestCacheBlock $dir 2
            $unknown = Join-Path $dir 'data_3'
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
            if (Find-Control 'data_3' ([System.Windows.Automation.ControlType]::CheckBox)) { throw 'Invalid signature appeared in preview.' }
            (Get-Checkbox 'data_1').Toggle()
            Move-Item -LiteralPath $replace -Destination (Join-Path $root 'previewed-cache-block.dat')
            $null = Write-TestCacheBlock $dir 2
            Invoke-Control '确认清理'
            $null = Wait-Until { Find-Control 'C 盘实际可用空间变化' } 'cache cleanup result'
            if ((Test-Path -LiteralPath $remove) -or -not (Test-Path -LiteralPath $keep) -or
                -not (Test-Path -LiteralPath $replace) -or -not (Test-Path -LiteralPath $unknown)) {
                throw 'Cache confirmation deleted a file outside the still-checked and unchanged set.'
            }
            Write-Output 'PASS: native cache confirmation deletes only explicitly checked and still-identical Cache_Data fixture files.'
        } else {
            Invoke-Control '返回选择'
            Write-Output 'PASS: released EXE shows an unchecked pure-cache category after a live C: scan and can preview recognized files without deleting them.'
        }
        return
    }
    if ($PartitionPreview) {
        Invoke-Control '磁盘分区'
        $null = Wait-Until { Find-Control 'C 盘容量  200.0 GiB → 230.0 GiB（+30.0 GiB）' } 'default F-to-C preview'
        $null = Wait-Until { Find-Control '目标布局（移动或重建 F 盘后）' } 'target preview geometry'
        $null = Wait-Until { Find-Control '橙色空间在 F 盘右侧。只压缩 F 盘，C 盘增加 0 GiB。' } 'native shrink limitation'
        $null = Wait-Until { Find-Control 'F 盘上有正在使用的 Windows 分页文件，实际调整前需要处理。' } 'active F page file'
        $null = Wait-Until { Find-Control '若把同样大小的分页文件（24.0 GiB）移到 C 盘，C 盘预计可用空间比现在增加 6.0 GiB。' } 'page-file effect on usable space'
        Set-Field '划出容量 GiB' '20'
        Invoke-Control '更新预览'
        $null = Wait-Until { Find-Control 'C 盘容量  200.0 GiB → 220.0 GiB（+20.0 GiB）' } 'updated preview size'
        Set-Field '划出容量 GiB' '0'
        Invoke-Control '更新预览'
        $null = Wait-Until { Find-Control '请输入大于 0 的整 GiB 数。' } 'invalid transfer size'
        Write-Output 'PASS: live read-only F-to-C preview, 30 and 20 GiB, native limitation, active F page file and input validation.'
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
        Invoke-Control '扫描 C 盘'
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
        $null = Wait-Until { Find-Control 'C 盘实际可用空间变化' } 'cleanup result'
        if (Test-Path -LiteralPath $remove) { throw 'The approved file was not deleted.' }
        foreach ($file in $keep,$outside,$late) {
            if (-not (Test-Path -LiteralPath $file)) { throw 'An unselected or newly added file was removed.' }
        }
        Write-Output 'PASS: native UI preview and confirmation, per-file checkbox, only selected deletion, measured result.'
        return
    }
    if ($Expansion) {
        Invoke-Control '磁盘分区'
        $null = Wait-Until { Find-Control 'C 盘扩展条件' } 'real partition layout'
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
    Invoke-Control '扫描 C 盘'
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
    if (-not ($snapshot.Disks.Partitions.Letters -contains 'C:')) { throw 'No physical partition linked to C:.' }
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
    if (-not $process.HasExited) {
        if (-not $process.CloseMainWindow()) { Stop-Process -Id $process.Id }
    }
}
