using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;

namespace DiskDesk
{
    [DataContract]
    internal sealed class StoreApp
    {
        [DataMember] public string Name { get; set; }
        [DataMember] public string FullName { get; set; }
        [DataMember] public string Location { get; set; }
        public override string ToString() { return Name; }
    }

    [DataContract]
    internal sealed class StoreVolume
    {
        [DataMember] public string Id { get; set; }
        [DataMember] public string Store { get; set; }
        public override string ToString() { return Store; }
    }

    [DataContract]
    internal sealed class StoreInventory
    {
        [DataMember] public StoreApp[] Apps { get; set; }
        [DataMember] public StoreVolume[] Volumes { get; set; }
    }

    internal sealed class StoreMovePlan
    {
        public readonly string AppName, FullName, OriginalLocation, TargetId, TargetStore;

        private StoreMovePlan(StoreApp app, StoreVolume target)
        {
            AppName = app.Name;
            FullName = app.FullName;
            OriginalLocation = app.Location;
            TargetId = target.Id;
            TargetStore = target.Store;
        }

        public static StoreMovePlan Create(StoreApp app, StoreVolume target)
        {
            if (app == null || target == null || String.IsNullOrWhiteSpace(app.FullName) ||
                String.IsNullOrWhiteSpace(app.Location) || String.IsNullOrWhiteSpace(target.Id) || String.IsNullOrWhiteSpace(target.Store))
                throw new InvalidOperationException("请选择应用和 Windows 已注册的目标卷。");
            if (String.Equals(Path.GetPathRoot(app.Location), Path.GetPathRoot(target.Store), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择不同于当前安装位置的目标卷。");
            return new StoreMovePlan(app, target);
        }
    }

    internal static class StoreMigration
    {
        private const string Setup = @"
$ErrorActionPreference = 'Stop'
$WarningPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
Import-Module (Join-Path $PSHOME 'Modules\Appx\Appx.psd1')
function Get-MoveCandidates {
    Get-AppxPackage -PackageTypeFilter Main | Where-Object {
        $_.SignatureKind -eq 'Store' -and -not $_.NonRemovable -and $_.InstallLocation
    }
}
";

        public static StoreInventory Read()
        {
            var json = Invoke(@"
$result = @{
    Apps = @(Get-MoveCandidates | Sort-Object Name | ForEach-Object {
        @{ Name = $_.Name; FullName = $_.PackageFullName; Location = $_.InstallLocation }
    })
    Volumes = @(Get-AppxVolume | Where-Object { -not $_.IsOffline -and $_.PackageStorePath } | ForEach-Object {
        @{ Id = [string]$_.Name; Store = $_.PackageStorePath }
    })
}
$result | ConvertTo-Json -Depth 4 -Compress
", readOnly: true);
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                return (StoreInventory)new DataContractJsonSerializer(typeof(StoreInventory)).ReadObject(stream);
        }

        public static string Move(StoreMovePlan plan)
        {
            return Invoke("$full = " + Literal(plan.FullName) + "\n$source = " + Literal(plan.OriginalLocation)
                + "\n$volumeId = " + Literal(plan.TargetId) + "\n$store = " + Literal(plan.TargetStore) + @"
$app = @(Get-MoveCandidates | Where-Object { $_.PackageFullName -eq $full -and $_.InstallLocation -eq $source })
$volume = @(Get-AppxVolume | Where-Object { -not $_.IsOffline -and $_.Name -eq $volumeId -and $_.PackageStorePath -eq $store })
if ($app.Count -ne 1 -or $volume.Count -ne 1 -or [IO.Path]::GetPathRoot($source) -eq [IO.Path]::GetPathRoot($store)) {
    throw '应用或目标卷已变化，请重新读取并预览。'
}
Move-AppxPackage -Package $app[0].PackageFullName -Volume $volume[0] -Confirm:$false -ErrorAction Stop | Out-Null
$current = @(Get-AppxPackage -Volume $volume[0] -PackageTypeFilter Main | Where-Object { $_.PackageFullName -eq $full })
if ($current.Count -ne 1 -or -not $current[0].InstallLocation -or [IO.Path]::GetPathRoot($current[0].InstallLocation) -ne [IO.Path]::GetPathRoot($store)) {
    throw 'Windows 未返回可复核的目标位置，请重新读取应用清单。'
}
$current[0].InstallLocation
", readOnly: false);
        }

        private static string Literal(string value)
        {
            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
            return "[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + payload + "'))";
        }

        private static string Invoke(string script, bool readOnly)
        {
            string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(Setup + script));
            var start = new ProcessStartInfo(powershell, "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + encoded)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            using (var process = Process.Start(start))
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                if (readOnly && !process.WaitForExit(30000))
                {
                    if (!process.HasExited) process.Kill();
                    throw new TimeoutException("Windows 应用清单读取超时。");
                }
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    string message = error.Result.Trim();
                    if (message.Length > 1500) message = message.Substring(0, 1500);
                    throw new InvalidOperationException("Windows 应用管理返回错误（" + process.ExitCode + "）。 " + message);
                }
                return output.Result.Trim();
            }
        }
    }
}
