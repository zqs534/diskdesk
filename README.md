# DiskDesk（磁盘管家）

轻量、便携、以防误删为先的 Windows 磁盘分析、安全清理、软件迁移与分区管理工具。

- **零第三方依赖**：纯 C# + 中文 WPF 原生桌面界面，通过 `build.ps1` 直接调用 Windows 系统自带的 `.NET Framework 4.x` `csc.exe` 编译单文件 EXE，不依赖 NuGet 或重型构建链（根目录提供的 `DiskDesk.csproj` 仅用于 IDE 代码补全与跳转）。
- **便携与低权限**：清单固定 `asInvoker`，日常扫描、预览与环境快照无需管理员权限；本地快照与迁移记录统一保存在可执行文件同级的 `data/` 目录中。
- **只读预演与句柄级校验**：所有破坏性操作前均提供只读预览与明确确认，文件删除与目录切换基于 Win32 句柄与对象身份复核，防范 TOCTOU 竞态与路径劫持。

---

## 核心功能

### 1. C 盘 / 多卷磁盘扫描分析
- **多卷支持**：默认面向系统盘（读取 `SystemDrive`，缺省 `C:\`），支持切换扫描本机其他固定磁盘卷。
- **快速扫描与深度扫描**：
  - **快速扫描**（仅限系统盘）：聚焦当前用户目录、`Program Files`、`Program Files (x86)` 与 `ProgramData`。
  - **深度扫描**（支持所有可访问固定卷）：遍历卷内全部可读取目录，支持逐级目录钻取与返回上级、实时显示扫描进度并随时取消。
- **大文件与跳过项透明展示**：按逻辑大小排序汇总目录占用与 Top 100 大文件（支持一键在资源管理器定位）；所有因权限受限、读取失败或重解析点被跳过的路径均会在「跳过项」中统计并展示明细（列表展示前 250 条）。

### 2. 只读清理演练与安全清理
- **白名单清理范围**（所有类别默认不勾选）：
  - **用户临时文件**：`%LocalAppData%\Temp` 中最后修改超过 7 天的普通文件。
  - **Windows 应用错误报告**：`%LocalAppData%\Microsoft\Windows\WER\ReportArchive` 与 `ReportQueue` 中最后修改超过 7 天的普通文件。
  - **纯缓存**：仅识别 Chrome 与 Edge（`Default` 及 `Profile <数字>` 配置目录）下 `Cache\Cache_Data` 顶层目录中符合文件名规则与魔数文件头的网页缓存文件（`index`、`data_0`–`data_3`、16 位十六进制 Simple Cache 条目），且在对应浏览器进程运行时拒绝清理。
  - **当前卷回收站**：通过 Windows Shell（`IShellItem` / `IFileOperation`）枚举当前用户 SID 下的 `$R*` 普通文件，不清理回收站中的文件夹。
- **逐文件核对与只读预演（Dry Run）**：
  - 勾选类别进入「清理预览」后，可逐文件勾选或取消勾选。
  - 点击「仅预演」可在不删除任何文件、不消耗清理计划的前提下，重新核对勾选文件是否仍符合范围、文件身份与浏览器关闭条件；预演结果与跳过原因在当前会话的「预演记录」中保留最近 12 条。
- **单次确认与实测结果**：
  - 每份清理计划单次有效（防止重复执行），清理过程支持随时停止后续操作。
  - 清理前后实测所选卷的可用空间净变化，并展示实际删除数、跳过数与跳过原因。

### 3. 环境快照与对比
- 将本机当前状态保存为同级 `data\snapshots\snapshot-*.json`（先写入 `.pending` 再原子重命名），内容涵盖：
  - Windows 版本、Build 号、系统架构、CPU 与物理内存。
  - 本地固定卷容量、物理磁盘与分区布局（优先读取 `root\Microsoft\Windows\Storage` 完整布局，接口不可用时回退至 WMI 兼容查询并明确标注）。
  - 注册表 `HKLM` / `HKCU`（64 位与 32 位视图）下非 `SystemComponent` 的已登记桌面软件。
- 支持选择任意两份快照按时间顺序（较早 → 较新）对比，输出硬件、卷容量、磁盘/分区起始偏移与大小、以及软件增删、版本和安装路径变更，并避免把兼容查询模式漏采的保留分区误报为新增分区。

### 4. 通用分区工具
- **磁盘布局可视化与扩展诊断**：读取各物理磁盘（GPT / MBR）的分区边界与估算未分配间隙，判断系统盘是否具备右侧紧邻的直接扩展条件。
- **卷间容量划分预览（只读布局规划）**：选择同一物理盘上紧邻的两个 NTFS 卷并输入划出容量，直观对比当前布局、仅压缩划出卷后的布局（提示产生的未分配空间位于划出卷右侧，无法直接扩展给左侧接收卷）与目标布局，同时读取 Windows 压缩上限与分页文件占用影响。
- **单分区压缩与扩展**：通过原生 `MSFT_Partition.Resize` 调整联机、可写、非群集、无动态分区的 GPT 基本数据 NTFS 分区。扩展严格要求右侧紧邻未分配空间；压缩拦截启动分区及存在或无法确认分页文件的卷；所有调整均要求确认 BitLocker 未加密。
- **从未分配空间新建 NTFS 数据分区**：在 GPT 磁盘上选择至少 64 MiB、1 MiB 对齐的未分配区域及未占用的 `D:`–`Z:` 盘符；创建分区后二次核对分区 GUID、偏移、容量与盘符，仅在确认卷为空白（无已有文件系统）后才执行 NTFS 格式化。
- **更改数据分区盘符**：仅面向非启动、非系统、非隐藏、无分页文件且未启用 BitLocker 的普通 GPT NTFS 数据分区，通过 `Set-Partition` 变更盘符并复核结果。

### 5. 软件迁移（Store 应用 / 绿色软件 / 可逆 Win32 迁移）
- **Store 应用迁移**：调用 Windows `Appx` 模块读取可移除的 Store 签名主应用与已登记联机 `AppxVolume`；预览阶段冻结应用与目标卷标识，执行前复核状态未变化，通过 `Move-AppxPackage` 移动并校验新安装位置。
- **绿色软件复制**：先只读检查文件树、目标空间与 FAT32 单文件 4 GiB 上限；复制时写入目标父目录下的临时暂存目录 `.DiskDesk-<GUID>`，逐文件 `CopyFileExW` + SHA-256 校验并在整树二次复核通过后发布为目标目录，始终保留源目录；取消或出错时仅按对象身份安全清理自身暂存项。
- **可逆 Win32 软件迁移、迁移历史与回滚副本清理**：
  - 读取已登记 Win32 软件，生成只读预览并支持基于 SHA-256 的源目录只读校验（未登记安装目录的软件可手工填写路径，但仅支持预览与校验）。
  - 实际迁移复制并整树 SHA-256 校验后，在 `data\win32-migrations\<GUID>.json` 写入持久化记录，将原目录保留为同父目录下的 `.DiskDesk-<GUID>-backup` 回滚副本，并在原路径建立 NTFS 目录联接指向新位置；切换异常时自动尝试恢复原目录。
  - **迁移历史与回滚**：持久化展示所有迁移记录与实时核验状态（如 `已迁移`、`清理未完成`、`已回滚`、`副本已清理`、`原路径缺失`、`副本缺失`、`登记已变化` 等）；支持一键回滚（恢复原目录并保留目标目录，写入 `.json.restored` 标记）。
  - **两阶段回滚副本清理**：先弹出「确认软件可用」仅生成回滚副本的文件清单与实际分配空间（`AllocationSize`）预览，再经「永久删除回滚副本」二次确认才执行删除；删除前先将 `-backup` 重命名为 `-cleanup`，防止部分删除的副本被误用于回滚，中途中断可重新预览剩余内容继续清理，完成后写入 `.json.cleaned` 标记。

---

## 核心安全边界说明

以下安全约束均直接在源码中强制执行，而非仅靠界面提示：

1. **Win32 句柄级防 TOCTOU 删除**（[CleanupEngine.cs](src/Cleanup/CleanupEngine.cs)、[CopyObject.cs](src/Migration/CopyObject.cs)、[RecycleItems.cs](src/Cleanup/RecycleItems.cs)）
   - 预览阶段以 `FILE_FLAG_OPEN_REPARSE_POINT` 打开文件，采集卷序列号、128 位文件 ID（`FileIdInfo` / 文件索引）、文件大小、创建/写入/变更时间戳（`FileBasicInfo`）以及 `GetFinalPathNameByHandleW` 规范路径，并强制要求硬链接数为 `1`。
   - 执行删除时以**独占共享模式（`dwShareMode = 0`）**重新打开句柄，在**同一个句柄**上复核上述全部身份信息与（缓存文件的）魔数文件头无变化后，才通过 `SetFileInformationByHandle`（`FileDispositionInfo` / 只读副本 `FileDispositionInfoEx`）标记删除。预览后新增、被替换、内容或元数据改变、或正被占用的文件一律跳过，绝不使用基于路径的递归删除。
   - 回收站文件通过 `IShellItem` 捕获 PIDL 并核对文件身份，再以无递归、无提示、无关联项标志（`0x00803414`）调用 `IFileOperation` 逐项删除。
2. **严格跳过符号链接、重解析点与云盘占位符**（[DiskScanner.cs](src/Scan/DiskScanner.cs)、[CleanupEngine.cs](src/Cleanup/CleanupEngine.cs)、[PortableCopy.cs](src/Migration/PortableCopy.cs)）
   - 扫描器逐段核验路径属性，遇到 `FILE_ATTRIBUTE_REPARSE_POINT (0x400)`（符号链接、目录联接、OneDrive 等云盘占位符）直接跳过并计入「跳过项」，绝不跟随目录穿越。
   - 清理过滤明确排除 `Directory | ReparsePoint | Offline | System | ReadOnly | Device`；复制与回滚清理同样拦截 `ReparsePoint | Offline`，调用 `CopyFileExW` 时指定 `COPY_FILE_FAIL_IF_EXISTS | COPY_FILE_COPY_SYMLINK`。
3. **Win32 迁移限定 HKCU / LocalAppData 与 NTFS 双端校验**（[Win32Migration.cs](src/Migration/Win32Migration.cs)、[Win32Execution.cs](src/Migration/Win32Execution.cs)、[Win32BackupCleanup.cs](src/Migration/Win32BackupCleanup.cs)）
   - 实际迁移仅允许具有明确安装路径的 `CurrentUser`（HKCU）登记软件，且安装目录必须位于当前用户的 `%LocalAppData%` 内，禁止系统目录、共享程序目录、根目录及与其他安装登记重叠的路径。
   - 源盘与目标盘均强制为本机固定 **NTFS** 卷；通过 `Directory.GetAccessControl` 校验源目录、父目录及目标目录仅允许当前用户、`SYSTEM` 与 `Administrators` 拥有写/删/改权权限（拒绝共享写入目录）；执行前检测目标目录内无运行中的软件进程。
   - 目录重命名、NTFS 联接切换、回滚及副本删除全程绑定 48 位十六进制对象 Key，并通过 `PinDirectory` 持有目录句柄防中途替换。
4. **高危提权确认机制与参数白名单**（[app.manifest](src/Core/app.manifest)、[NativeToolsPage.cs](src/Ui/NativeToolsPage.cs)、[UiComponents.cs](src/Ui/UiComponents.cs)、[PartitionInput.cs](src/Partition/PartitionInput.cs)、[WindowsPowerShell.cs](src/Core/WindowsPowerShell.cs)）
   - 清单固定 `requestedExecutionLevel level="asInvoker"`，不默认申请管理员权限。
   - 非管理员状态下点击提权或分区执行按钮时，先弹出只读「将要执行的命令 / 变更摘要」确认对话框（默认焦点位于「取消」按钮），明文展示程序路径、启动动作及本次预览的分区操作详情，经用户主动点击「继续请求 UAC」后才通过 `runas` 打开管理员窗口，且要求在管理员窗口中**重新预览并再次确认**。
   - 所有 PowerShell 调用固定指向系统目录 `WindowsPowerShell\v1.0\powershell.exe`，使用 `-NoLogo -NoProfile -NonInteractive -EncodedCommand`，隔离 `PSModulePath` 并清除继承的 `DISKDESK_*` 环境变量；动态参数先经 `PartitionInput` / `StoreMigration` 正则与范围白名单校验，再以 `DISKDESK_*` 环境变量传参，禁止拼接进脚本文本；执行前再次复核管理员权限、磁盘/分区身份与偏移、分页文件及 BitLocker 未加密状态。

---

## 界面预览

界面截图预留存放于 `docs/screenshots/` 目录，后续补充截图后可直接在此展示：

| 页面 | 预留截图路径 | 说明 |
| --- | --- | --- |
| 总览与磁盘分析 | `docs/screenshots/overview-analysis.png` | 卷容量仪表盘、目录占用排序、Top 100 大文件与跳过项 |
| 清理预览与只读演练 | `docs/screenshots/cleanup-dry-run.png` | 逐文件勾选清单、仅预演结果与实测可用空间变化 |
| Win32 迁移与回滚历史 | `docs/screenshots/win32-migration.png` | Win32 预览校验、迁移历史状态与两阶段回滚副本清理 |
| 磁盘分区工具 | `docs/screenshots/partitions.png` | 物理磁盘布局条、单分区调整、新建/改盘符与卷间容量预览 |

> 仓库中的 [docs/prototype/index.html](docs/prototype/index.html) 保留了早期静态界面原型。

---

## 本地构建

### 环境要求
- Windows 10 / 11（内置 `.NET Framework 4.x` 与 `csc.exe`）
- 无需安装 Visual Studio、.NET SDK 或 NuGet

### 构建命令
在仓库根目录的 PowerShell 中执行：

```powershell
# 默认构建至 便携版\磁盘管家.exe（如程序正在运行请先关闭）
.\build.ps1

# 或指定自定义文件名，避免覆盖现有可执行文件
.\build.ps1 -OutputName 'DiskDesk-local.exe'
```

构建脚本会递归收集 `src/` 下所有 `.cs` 源码，将 `src/Ui/Window.xaml` 嵌入为 `DiskDesk.Window.xaml`，并应用 `src/Core/app.manifest`。

> **IDE 开发提示**：根目录的 [DiskDesk.csproj](DiskDesk.csproj) 仅用于 Visual Studio、Rider 或 VS Code（C# Dev Kit）提供代码补全与跳转，**发布构建请始终使用 `.\build.ps1`**。

> 便携运行时，快照保存在 `便携版\data\snapshots`，Win32 迁移记录保存在 `便携版\data\win32-migrations`。移动程序目录时请一并保留 `data` 文件夹，且切勿将包含本机路径与软件清单的 `data` 目录提交到公开仓库。

---

## 测试运行方式

仓库测试分为**无头隔离夹具测试**、**桌面 UI 自动化测试**与**回收站集成测试**三类，请按场景选用：

### 1. 隔离夹具测试（`tests/FixtureChecks.ps1`，推荐本地与 CI 使用）
在 `%TEMP%\DiskDeskFixture-*` 独立临时 NTFS 目录中自动编译并串行运行 `ReadOnlyChecks`、`ExpansionChecks`、`CleanupChecks`，使用临时文件、模拟软件登记与模拟 Storage PowerShell 命令，**不触碰真实已安装软件、用户文件或真实磁盘分区**，运行结束后自动清理临时目录：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\FixtureChecks.ps1
if ($LASTEXITCODE) { throw 'FixtureChecks failed' }
```

> **开发提示**：`tests/FixtureChecks.ps1` 会自动递归收集 `src/` 下除 `src/Ui/`、`src/Core/Program.cs`、`src/Core/AssemblyInfo.cs` 外的全部非界面业务 `.cs` 文件参与测试编译。

### 2. 桌面 UI 自动化测试（`tests/LiveChecks.ps1`）
通过 Windows `UIAutomationClient` 启动并操控真实 WPF 窗口，**必须在交互式 Windows 桌面会话中运行**（不适用于无头 CI Runner），包含两类模式：

- **Fixture 隔离模式**（`-Win32PreviewFixture`、`-Win32ExecutionFixture`、`-Win32BackupCleanupFixture`、`-CleanupFixture`、`-DryRunFixture`、`-CacheFixture`、`-ScanTargetFixture`）：必须先编译专用测试宿主 `tests/CleanupUiHost.cs`（注入隔离的临时目录、模拟软件登记与迁移目录），再将生成的 `CleanupUiHost.exe` 传入 `LiveChecks.ps1`：

```powershell
$ErrorActionPreference = 'Stop'
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
$runtime = Join-Path $env:WINDIR "Microsoft.NET/$framework/v4.0.30319"
$compiler = Join-Path $runtime 'csc.exe'
$references = @(
    'System.Xaml.dll', 'System.Management.dll', 'System.Runtime.Serialization.dll',
    'System.Windows.Forms.dll', 'WPF/PresentationFramework.dll',
    'WPF/PresentationCore.dll', 'WPF/WindowsBase.dll'
) | ForEach-Object { '/reference:' + (Join-Path $runtime $_) }
$sources = Get-ChildItem -LiteralPath src -Filter '*.cs' -Recurse -File | Sort-Object FullName | Select-Object -ExpandProperty FullName
$view = (Resolve-Path src/Ui/Window.xaml).Path
$hostSource = (Resolve-Path tests/CleanupUiHost.cs).Path
$testFolder = Join-Path $env:TEMP ('DiskDeskUiHost-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testFolder | Out-Null
$testExe = Join-Path $testFolder 'CleanupUiHost.exe'
& $compiler /nologo /utf8output /codepage:65001 /target:winexe /main:CleanupUiHost "/out:$testExe" "/resource:$view,DiskDesk.Window.xaml" $references $sources $hostSource
if ($LASTEXITCODE) { throw 'CleanupUiHost compilation failed' }

foreach ($mode in 'Win32PreviewFixture', 'Win32ExecutionFixture', 'Win32BackupCleanupFixture') {
    & powershell.exe -NoProfile -File .\tests\LiveChecks.ps1 -Program $testExe "-$mode"
    if ($LASTEXITCODE) { throw "Failed test $mode" }
}
```

- **真机实测模式**（不带开关的默认流程，或 `-Expansion`、`-PartitionPreview`、`-NativePreview`、`-GeneralPartitionPreview`、`-ElevationPreview`、`-CachePreview`）：直接面向正式版 EXE，在桌面会话中读取本机真实磁盘分区布局、Store 应用清单或生成本机环境快照（均保持只读/预演，不执行分区写入或 UAC 提权）。

> `LiveChecks.ps1` 会在 `%TEMP%` 下保留独立的 `DiskDeskLive-*` 测试目录（Win32 用例中可能包含目录联接），人工清理前请先核实目录归属与链接目标。

### 3. 回收站 Shell 集成测试（`tests/RecycleChecks.cs`）
直接向当前系统盘的真实 Windows 回收站写入临时测试文件，验证 `IShellItem` / `IFileOperation` 仅删除已勾选文件并保留预览后新增的回收站项目。由于依赖真实回收站状态与桌面 Shell 环境，未包含在无头 CI 中。

---

## 目录结构

```text
.
├── build.ps1                    # 官方发布构建入口：调用系统 .NET Framework 4.x csc.exe 编译单文件 EXE
├── DiskDesk.csproj              # 轻量 IDE 项目文件（仅用于代码补全与跳转，不用于发布构建）
├── src/
│   ├── Core/                    # 入口 Program.cs、AssemblyInfo.cs、app.manifest、WindowsPowerShell.cs
│   ├── Scan/                    # DiskScanner.cs、DiskLayout.cs、Snapshot.cs
│   ├── Cleanup/                 # CleanupEngine.cs、ChromiumCache.cs、RecycleItems.cs
│   ├── Migration/               # Store / Win32 迁移、联接、绿色复制与对象校验
│   ├── Partition/               # PartitionCommands.cs、PartitionInput.cs、PartitionResize.cs、TransferPlan.cs
│   └── Ui/                      # Window.xaml、Workspace.cs、UiComponents.cs 及各 *Page.cs / ToolsPages.cs
├── tests/
│   ├── FixtureChecks.ps1        # 无头离线夹具测试入口（CI 运行项）
│   ├── ReadOnlyChecks.cs        # 扫描、联接跳过、预演与快照对比校验
│   ├── ExpansionChecks.cs       # 绿色复制、分区规划/模拟命令、Store 与 Win32 迁移全流程校验
│   ├── CleanupChecks.cs         # 防 TOCTOU 删除、纯缓存校验与浏览器运行态拦截
│   ├── LiveChecks.ps1           # 基于 UIAutomation 的 WPF 桌面自动化测试
│   ├── CleanupUiHost.cs         # 专供 Fixture UI 测试使用的隔离宿主入口
│   └── RecycleChecks.cs         # Windows Shell 回收站集成测试
├── docs/                        # 原型与交接文档（预留 docs/screenshots/ 截图目录）
├── .github/workflows/ci.yml     # GitHub Actions 构建、无头测试与 Tag 自动发布工作流
└── LICENSE                      # MIT License
```

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
