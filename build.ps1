param([string]$OutputName = '磁盘管家.exe', [switch]$CleanupUiHost)

$ErrorActionPreference = 'Stop'
if ([IO.Path]::GetFileName($OutputName) -ne $OutputName -or [IO.Path]::GetExtension($OutputName) -ne '.exe') {
    throw 'Choose an EXE file name without a directory.'
}
$runtimeFolder = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$runtime = Join-Path $env:WINDIR "Microsoft.NET/$runtimeFolder/v4.0.30319"
$compiler = Join-Path $runtime 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'The Windows .NET Framework C# compiler was not found.'
}
$output = Join-Path $PSScriptRoot '便携版'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$program = Join-Path $output $OutputName
$references = 'System.Xaml.dll', 'System.Management.dll', 'System.Runtime.Serialization.dll', 'System.Windows.Forms.dll' | ForEach-Object {
    "/reference:$(Join-Path $runtime $_)"
}
$references += 'PresentationFramework.dll', 'PresentationCore.dll', 'WindowsBase.dll' | ForEach-Object {
    "/reference:$(Join-Path (Join-Path $runtime 'WPF') $_)"
}
$sources = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' -Recurse -File | Sort-Object FullName | Select-Object -ExpandProperty FullName
$view = Join-Path $PSScriptRoot 'src/Ui/Window.xaml'
$manifest = Join-Path $PSScriptRoot 'src/Core/app.manifest'
$icon = Join-Path $PSScriptRoot 'assets/DiskDesk.ico'
$iconPng = Join-Path $PSScriptRoot 'assets/DiskDesk.png'
if (-not (Test-Path -LiteralPath $icon)) { throw "Icon not found: $icon" }
if (-not (Test-Path -LiteralPath $iconPng)) { throw "Icon PNG not found: $iconPng" }
$entryPoint = @()
if ($CleanupUiHost) {
    $program = Join-Path $output 'CleanupUiHost.exe'
    $sources += Join-Path $PSScriptRoot 'tests/CleanupUiHost.cs'
    $entryPoint = @('/main:CleanupUiHost')
}
& $compiler /nologo /codepage:65001 /utf8output /target:winexe /platform:anycpu /optimize+ "/out:$program" "/win32icon:$icon" "/resource:$view,DiskDesk.Window.xaml" "/resource:$iconPng,DiskDesk.Assets.DiskDesk.png" "/win32manifest:$manifest" $entryPoint $references $sources
if ($LASTEXITCODE) { throw "Compilation failed (exit $LASTEXITCODE)." }
Get-Item -LiteralPath $program
