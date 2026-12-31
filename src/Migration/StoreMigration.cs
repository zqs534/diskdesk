using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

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
            if (app == null || target == null || String.IsNullOrWhiteSpace(app.Name) || String.IsNullOrWhiteSpace(app.FullName) ||
                String.IsNullOrWhiteSpace(app.Location) || String.IsNullOrWhiteSpace(target.Id) || String.IsNullOrWhiteSpace(target.Store))
                throw new InvalidOperationException("请选择应用和 Windows 已注册的目标卷。");
            StoreMigration.Validate(app.FullName, app.Location, target.Id, target.Store);
            if (Char.ToUpperInvariant(app.Location[0]) == Char.ToUpperInvariant(target.Store[0]))
                throw new InvalidOperationException("请选择不同于当前安装位置的目标卷。");
            return new StoreMovePlan(app, target);
        }
    }

    internal static class StoreMigration
    {
        private static readonly Regex PackageName = new Regex(
            @"\A[A-Za-z0-9.-]{1,50}_(?:[0-9]{1,5}\.){3}[0-9]{1,5}_(?:x86|x64|arm|arm64|neutral|x86a64)_[A-Za-z0-9.~\-]{0,30}_[a-z0-9]{13}\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex VolumeId = new Regex(
            @"\A(?:\\\\\?\\Volume)?\{[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\}\\?\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        internal static void Validate(string package, string source, string volume, string store)
        {
            if (String.IsNullOrEmpty(package) || String.IsNullOrEmpty(volume) || !PackageName.IsMatch(package) ||
                !VolumeId.IsMatch(volume) || !LocalDirectoryPath(source) || !LocalDirectoryPath(store))
                throw new InvalidOperationException("应用标识、目标卷标识或安装路径不符合 Windows 应用管理要求。");
        }

        private static bool LocalDirectoryPath(string path)
        {
            if (String.IsNullOrEmpty(path) || path.Length > 1024 || path.IndexOf('/') >= 0 || path.Any(Char.IsControl))
                return false;
            var normalized = DiskScanner.LocalScanPath(path);
            return normalized != null && normalized.Length > 3 && (path == normalized || path == normalized + "\\");
        }

        private const string Setup = @"
Import-Module (Join-Path $PSHOME 'Modules\Appx\Appx.psd1')
function Get-MoveCandidates {
    Get-AppxPackage -PackageTypeFilter Main | Where-Object {
        $_.SignatureKind -eq 'Store' -and -not $_.NonRemovable -and $_.InstallLocation
    }
}
";

        public static StoreInventory Read()
        {
            var json = WindowsPowerShell.Run(Setup + @"
$result = @{
    Apps = @(Get-MoveCandidates | Sort-Object Name | ForEach-Object {
        @{ Name = $_.Name; FullName = $_.PackageFullName; Location = $_.InstallLocation }
    })
    Volumes = @(Get-AppxVolume | Where-Object { -not $_.IsOffline -and $_.PackageStorePath } | ForEach-Object {
        @{ Id = [string]$_.Name; Store = $_.PackageStorePath }
    })
}
$result | ConvertTo-Json -Depth 4 -Compress
", 30000);
            return ParseInventory(json);
        }

        internal static StoreInventory ParseInventory(string json)
        {
            if (String.IsNullOrWhiteSpace(json)) throw new InvalidDataException("Windows 未返回应用清单。");
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                var result = (StoreInventory)new DataContractJsonSerializer(typeof(StoreInventory)).ReadObject(stream);
                if (result == null || result.Apps == null || result.Volumes == null ||
                    result.Apps.Any(app => app == null || String.IsNullOrWhiteSpace(app.Name) ||
                        String.IsNullOrWhiteSpace(app.FullName) || String.IsNullOrWhiteSpace(app.Location)) ||
                    result.Volumes.Any(volume => volume == null || String.IsNullOrWhiteSpace(volume.Id) ||
                        String.IsNullOrWhiteSpace(volume.Store)))
                    throw new InvalidDataException("Windows 返回的商店应用或卷清单不完整，请重新读取。");
                return result;
            }
        }

        public static string Move(StoreMovePlan plan)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            Validate(plan.FullName, plan.OriginalLocation, plan.TargetId, plan.TargetStore);
            return WindowsPowerShell.Run(Setup + @"
$full = $env:DISKDESK_PACKAGE
$source = $env:DISKDESK_SOURCE
$volumeId = $env:DISKDESK_STORE_VOLUME
$store = $env:DISKDESK_STORE_PATH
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
", parameters: new Dictionary<string, string>
            {
                { "DISKDESK_PACKAGE", plan.FullName }, { "DISKDESK_SOURCE", plan.OriginalLocation },
                { "DISKDESK_STORE_VOLUME", plan.TargetId }, { "DISKDESK_STORE_PATH", plan.TargetStore }
            });
        }
    }
}
