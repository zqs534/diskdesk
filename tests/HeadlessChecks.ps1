$ErrorActionPreference = 'Stop'
$base = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$exe = Join-Path (Split-Path -Parent $PSScriptRoot) '便携版\CleanupUiHost.exe'

function Clear-HeadlessFixture([string]$folder) {
    $resolved = (Resolve-Path -LiteralPath $folder).Path
    if ($resolved -ne $folder -or ($resolved -ne $root -and !$resolved.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) -or
        ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected fixture path.'
    }
    foreach ($item in Get-ChildItem -LiteralPath $folder -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected fixture link.' }
        if ($item.PSIsContainer) { Clear-HeadlessFixture $item.FullName }
        else { Remove-Item -LiteralPath $item.FullName -Force }
    }
    [IO.Directory]::Delete($folder, $false)
}

foreach ($mode in 'navigation', 'treemap', 'vhdx', 'packages', 'trends', 'tree', 'p2-ui', 'duplicate-scope') {
    $root = Join-Path $base ('DiskDeskLive-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root -ErrorAction Stop | Out-Null
    try {
        $proc = Start-Process -FilePath $exe -WindowStyle Hidden -ArgumentList @(('"' + $root + '"'), ('--' + $mode)) -PassThru -Wait
        $errorFile = Join-Path $root 'failure.txt'
        if (Test-Path -LiteralPath $errorFile) { throw (Get-Content -LiteralPath $errorFile -Raw -Encoding UTF8) }
        if ($proc.ExitCode -ne 0) { throw "UI --$mode exited $($proc.ExitCode)" }
        Write-Output "PASS: UI --$mode exit=0"
    } finally {
        if ((Split-Path -Parent $root) -ne $base -or (Split-Path -Leaf $root) -notmatch '^DiskDeskLive-[a-f0-9]{32}$') {
            throw 'Unexpected fixture root.'
        }
        Clear-HeadlessFixture $root
        if (Test-Path -LiteralPath $root) { throw 'UI fixture cleanup failed.' }
    }
}
