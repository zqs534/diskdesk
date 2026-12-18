#ifndef AppVersion
  #define AppVersion "1.3.8"
#endif
#define DashPos Pos("-", AppVersion)
#if DashPos > 0
  #define AppNumericVersion Copy(AppVersion, 1, DashPos - 1)
#else
  #define AppNumericVersion AppVersion
#endif
#ifndef SourceExe
  #define SourceExe "..\便携版\磁盘管家.exe"
#endif
#ifndef OutputDir
  #define OutputDir "..\release-assets"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "DiskDesk-v" + AppVersion + "-Setup"
#endif

[Setup]
AppId={{B7D2A1F4-6C8E-4A92-9E15-3F8C4D2B7A10}
AppName=磁盘管家 (DiskDesk)
AppVerName=磁盘管家 {#AppVersion}
AppVersion={#AppVersion}
VersionInfoVersion={#AppNumericVersion}.0
AppPublisher=zqs534
AppPublisherURL=https://github.com/zqs534/diskdesk
AppSupportURL=https://github.com/zqs534/diskdesk/issues
DefaultDirName={autopf}\DiskDesk
DefaultGroupName=磁盘管家
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64
UninstallDisplayName=磁盘管家 (DiskDesk)
SetupIconFile=..\assets\DiskDesk.ico
UninstallDisplayIcon={app}\磁盘管家.exe
LicenseFile=..\LICENSE

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式 (Create a desktop shortcut)"; GroupDescription: "附加任务 (Additional tasks):"

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "磁盘管家.exe"; Flags: ignoreversion
Source: "installed.marker"; DestDir: "{app}"; DestName: "installed.marker"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\磁盘管家"; Filename: "{app}\磁盘管家.exe"
Name: "{autodesktop}\磁盘管家"; Filename: "{app}\磁盘管家.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\磁盘管家.exe"; Description: "立即启动磁盘管家 (Launch DiskDesk)"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    DataDir := ExpandConstant('{localappdata}\DiskDesk\data');
    if DirExists(DataDir) then
    begin
      MsgBox(
        '磁盘管家主程序已卸载。' + #13#10 + #13#10 +
        '为防止误删 Win32/开发缓存迁移回执、环境快照及清理审计日志，用户数据目录已刻意保留：' + #13#10 +
        DataDir + #13#10 + #13#10 +
        '如确认所有迁移均已还原且不再需要这些记录，可手动删除上述目录。',
        mbInformation, MB_OK);
    end;
  end;
end;
