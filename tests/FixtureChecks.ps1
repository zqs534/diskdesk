param([switch]$LargeTree)

$ErrorActionPreference = 'Stop'
$base = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $env:TEMP).Path)
$testRoot = Join-Path $base ('DiskDeskFixture-' + [Guid]::NewGuid().ToString('N'))
$fixture = Join-Path $testRoot 'tree'
$target = Join-Path $testRoot 'outside'
$nested = Join-Path $fixture 'Temp/Nested'
$createdRoot = $false
try {
    New-Item -ItemType Directory -Path $nested,$target -Force | Out-Null
    $createdRoot = $true
    [IO.File]::WriteAllBytes((Join-Path $fixture 'root.bin'), [byte[]]::new(9))
    [IO.File]::WriteAllBytes((Join-Path $nested 'old.bin'), [byte[]]::new(17))
    [IO.File]::WriteAllBytes((Join-Path $fixture 'Temp/young.bin'), [byte[]]::new(5))
    [IO.File]::WriteAllBytes((Join-Path $target 'outside.bin'), [byte[]]::new(51))
    (Get-Item -LiteralPath (Join-Path $nested 'old.bin')).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-10)
    New-Item -ItemType Junction -Path (Join-Path $fixture 'Link') -Target $target | Out-Null

    $vhdFixture = New-Item -ItemType Directory -Path (Join-Path $testRoot 'vd-fixture/wsl/distro')
    $vhdAds = Join-Path $vhdFixture.FullName 'extra.vhdx'
    [IO.File]::WriteAllBytes($vhdAds, [byte[]]::new(1024))
    Set-Content -LiteralPath $vhdAds -Stream Metadata -Value 'unchanged'

    $workspace = Split-Path -Parent $PSScriptRoot
    $srcRoot = Join-Path $workspace 'src'
    $uiRoot = (Join-Path $srcRoot 'Ui') + [IO.Path]::DirectorySeparatorChar
    $excludedSources = @(
        (Join-Path $srcRoot 'Core/Program.cs'),
        (Join-Path $srcRoot 'Core/AssemblyInfo.cs')
    ) | ForEach-Object { [IO.Path]::GetFullPath($_) }
    $appSources = Get-ChildItem -LiteralPath $srcRoot -Filter '*.cs' -Recurse -File |
        Where-Object {
            -not $_.FullName.StartsWith($uiRoot, [StringComparison]::OrdinalIgnoreCase) -and
            $excludedSources -notcontains $_.FullName
        } |
        Sort-Object FullName |
        Select-Object -ExpandProperty FullName
    $testSources = @('tests/ReadOnlyChecks.cs', 'tests/HardeningChecks.cs', 'tests/ExpansionChecks.cs', 'tests/CleanupChecks.cs') |
        ForEach-Object { Join-Path $workspace $_ }
    $sources = @($appSources) + @($testSources)
    $runtime = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
    $compiler = Join-Path $env:WINDIR "Microsoft.NET/$runtime/v4.0.30319/csc.exe"
    foreach ($entry in 'ReadOnlyChecks', 'ExpansionChecks', 'CleanupChecks') {
        $checkExe = Join-Path $testRoot "$entry.exe"
        & $compiler /nologo /utf8output /codepage:65001 /target:exe /r:System.Management.dll /r:System.Runtime.Serialization.dll "/main:$entry" "/out:$checkExe" $sources
        if ($LASTEXITCODE) { throw "Test compilation failed (exit $LASTEXITCODE)." }
        if ($entry -eq 'ReadOnlyChecks') {
            if ($LargeTree) { & $checkExe $fixture --large-tree } else { & $checkExe $fixture }
            if ((Get-Content -LiteralPath $vhdAds -Stream Metadata) -ne 'unchanged') { throw 'Lost VHDX stream' }
        }
        elseif ($entry -eq 'ExpansionChecks') { & $checkExe $testRoot (Join-Path $fixture 'Link') }
        else {
            $streams = New-Item -ItemType Directory -Path (Join-Path $testRoot 'stream-check')
            foreach ($name in 'plain.bin','annotated.bin') {
                [IO.File]::WriteAllBytes((Join-Path $streams.FullName $name), [byte[]]::new(4096))
            }
            $annotated = Join-Path $streams.FullName 'annotated.bin'
            Set-Content -LiteralPath $annotated -Stream FixtureNote -Value 'unique'
            $gpuDir = New-Item -ItemType Directory -Path (Join-Path $testRoot 'D3DSCache')
            $gpu = Join-Path $gpuDir.FullName 'note.bin'
            [IO.File]::WriteAllBytes($gpu, [byte[]]::new(128))
            Set-Content -LiteralPath $gpu -Stream FixtureNote -Value 'unique'
            [IO.File]::SetLastWriteTimeUtc($gpu, [DateTime]::UtcNow.AddDays(-12))
            & $checkExe $testRoot
            if ((Get-Content -LiteralPath $gpu -Stream FixtureNote) -ne 'unique') { throw 'Lost GPU named stream' }
            if ((Get-Content -LiteralPath $annotated -Stream FixtureNote) -ne 'unique') { throw 'Lost named stream' }
        }
        if ($LASTEXITCODE) { throw "Fixture tests failed (exit $LASTEXITCODE)." }
    }
} finally {
    if ($createdRoot -and (Test-Path -LiteralPath $testRoot)) {
        $resolved = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $testRoot).Path)
        if ((Split-Path -Parent $resolved) -eq $base -and (Split-Path -Leaf $resolved) -match '^DiskDeskFixture-[a-f0-9]{32}$') {
            $link = Join-Path $fixture 'Link'
            if (Test-Path -LiteralPath $link) { [IO.Directory]::Delete($link) }
            Get-ChildItem -LiteralPath $resolved -Directory -Recurse -Force -ErrorAction Stop |
                Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 } |
                Sort-Object { $_.FullName.Length } -Descending |
                ForEach-Object { [IO.Directory]::Delete($_.FullName) }
            Remove-Item -LiteralPath $resolved -Recurse -Force
            if (Test-Path -LiteralPath $resolved) {
                throw "FixtureChecks cleanup failed: residual directory remains at $resolved"
            }
        }
    }
}
