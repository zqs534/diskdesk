<div align="center">

# DiskDesk（磁盘管家）

在 Windows 上查看目录占用、比较容量变化，预览要清理的文件，管理软件和开发缓存迁移。

[![Latest Release](https://img.shields.io/github/v/release/zqs534/diskdesk)](https://github.com/zqs534/diskdesk/releases/latest)
[![CI Status](https://img.shields.io/github/actions/workflow/status/zqs534/diskdesk/ci.yml?label=CI)](https://github.com/zqs534/diskdesk/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D6)
[![License](https://img.shields.io/github/license/zqs534/diskdesk)](LICENSE)

<h3><a href="https://github.com/zqs534/diskdesk/releases/latest">👉 前往 Releases 下载最新版</a></h3>

</div>

---

## 下载 v1.4.0

在 Windows 10 或 11 上，选择下面任一版本即可。两种版本功能相同，保存快照、迁移回执和清理记录的位置不同。

| 下载 | 使用方式 | 数据目录 |
| --- | --- | --- |
| [便携版 DiskDesk-v1.4.0.exe](https://github.com/zqs534/diskdesk/releases/download/v1.4.0/DiskDesk-v1.4.0.exe) | 放到有写入权限的普通文件夹，双击运行 | 程序同级 `data\` |
| [安装包 DiskDesk-v1.4.0-Setup.exe](https://github.com/zqs534/diskdesk/releases/download/v1.4.0/DiskDesk-v1.4.0-Setup.exe) | 按向导安装，提供快捷方式和卸载入口 | `%LocalAppData%\DiskDesk\data\` |

**下载校验**　从[发布页](https://github.com/zqs534/diskdesk/releases/tag/v1.4.0)下载 [SHA256SUMS.txt](https://github.com/zqs534/diskdesk/releases/download/v1.4.0/SHA256SUMS.txt)。在下载目录打开 PowerShell，运行与所下载文件对应的命令，按文件名逐项比对。程序没有商业代码签名。如果来源不明或校验值不一致，请勿运行。

```powershell
Get-FileHash .\DiskDesk-v1.4.0.exe -Algorithm SHA256
Get-FileHash .\DiskDesk-v1.4.0-Setup.exe -Algorithm SHA256
```

**从便携版切换到安装版**　打开安装版「总览 → 导入便携版数据」，选择旧程序目录或其中的 `data\`。导入会保留原文件，跳过同名冲突并列出失败项。如果曾迁移软件或缓存，请先核对回执。卸载安装版时会保留用户数据目录。

## v1.4.0 新功能

### 从空间地图找到占用最大的目录

打开「磁盘分析」，选择卷后运行「深度扫描」。如果只想先看系统盘上的当前用户目录和常见程序目录，可以用「快速扫描」。

- **空间地图**　矩形面积表示占用大小。可按体积或类型着色，直接文件按类型汇总，极小项合并显示。悬停查看路径和占比，单击目录进入下一级，点击面包屑返回。右键可在资源管理器中定位。
- **目录占用**　按 `Ctrl+F` 搜索名称或路径片段，用容量门槛和排序缩小范围。按 `Esc` 清空搜索或返回上级。目录列表分页显示，长路径可悬停查看。
- **大文件与跳过项**　可按类型筛选扫描结果中最大的 100 个文件。若统计值低于预期，可在「跳过项」查看权限不足、重解析点和云占位文件等原因。

### 区分虚拟磁盘大小和宿主机占用

在「磁盘分析 → 空间大户」点击「开始只读诊断」。对常见位置的 WSL2 和 Docker `.vhdx` 文件，DiskDesk 分别显示逻辑大小和可核实的宿主机实际占用。两者的差值不能用来估算可释放空间。

「复制压缩命令」会再次核对文件。DiskDesk 不执行压缩命令，也不会停止 WSL 或 Docker。手动处理前请备份重要数据，确认磁盘已脱机且环境支持该命令。

### 核对开发包缓存

「磁盘分析 → 包管理器缓存」检查 pip、uv、npm、pnpm、Yarn、NuGet、Cargo、Maven 和 Gradle 的常见固定目录。自定义位置不会自动加入。共享硬链接可能导致逻辑大小重复计算。

所有目录默认不勾选。手动勾选后点击「安全预览所选缓存」可核对文件，预览不会删除缓存。执行复制的命令前，请用对应工具确认实际缓存路径和版本。Cargo、Gradle 提供自动回收说明。

### 查看最近 30 份有效快照的容量趋势

「环境快照」按采集时间整理记录，跳过损坏、不可读或时间重复的快照。选定卷有可比的目录摘要时，「增长最快 Top 5」和「释放最多 Top 5」按同卷、同扫描方式的首尾净变化排序。

只有两端都记录的目录才参与排名。父目录可能已经包含子目录的变化，不能把各项直接相加。Markdown 和单文件 HTML 诊断报告均包含趋势数据与目录排名。

## 其他功能

### 磁盘健康与常见占用

- 检查系统盘上的休眠文件、分页文件、常见聊天数据目录和已知用户文件夹，为下载、文档、图片和视频目录提供 Windows 原生移动指引。
- 结合 WMI 与 NVMe 日志展示型号、温度、通电时间和错误信息。数据不足时显示「未知」，数据冲突时提示核对原始记录。

### 缓存清理与重复文件

- 检查用户临时文件、Windows 错误报告、当前卷回收站、支持的 Chromium / Electron 应用缓存和 GPU 着色器缓存。清理前查看预演清单。
- 查重先按大小分组，按文件标识折叠硬链接，再进行首尾采样和完整 SHA-256 校验。每组至少保留一份，智能预选仅作用于已展开的分组。
- 「清理审计」可查看和清空本地记录。`data\cleanup-audit.json` 最多保留 200 条。审计记录不能用于恢复已删除的文件。

### 开发构建产物

- 结合项目特征识别 Node.js、前端、Rust、Maven、.NET、Gradle 和 Python 产物。可按项目聚合或按体积查看，搜索预演清单并逐个排除文件。
- `dist`、`build`、`bin`、`obj` 等通用目录需要人工核对。Rust 默认保留 `target\release` 和 `target\<triple>\release`。
- 检查 Git 索引和受跟踪文件。遇到不支持的 split-index 或无法核实的索引时，阻止相应清理。

### 软件与缓存迁移

| 方式 | 适用范围与限制 |
| --- | --- |
| Store 应用 | 查询 Appx 卷，通过 `Move-AppxPackage` 迁移支持的应用 |
| 绿色软件复制 | 写入暂存目录，校验 SHA-256 后发布，保留源目录 |
| Win32 软件 | 限定当前用户注册、位于 `%LocalAppData%` 且满足本地 NTFS 和权限要求的软件。迁移后保留备份和回执，可回滚或单独清理备份 |
| 开发缓存 | 支持 pip、uv、NuGet、Cargo 和 Gradle 的用户环境变量迁移与还原 |

### 分区与诊断报告

- 查看 GPT / MBR 布局，预览相邻 NTFS 卷的容量调整，支持单分区调整、新建与格式化、修改盘符。请先备份数据。执行前检查目标、容量和 BitLocker 状态。
- 对比快照中的硬件、软件与目录变化。从「总览」或「磁盘分析」导出 Markdown 或 HTML 报告。默认脱敏会替换用户名，但盘符、目录名等信息仍可能可见，分享前请检查内容。

## 操作边界

程序以 `asInvoker` 启动。日常扫描和预览无需主动提权，涉及分区变更等操作时会请求相应权限。

清理前先预演，执行时按清单复核文件句柄、路径、链接数和数据流。遇到重解析点、云占位文件或无法验证的迁移保护记录时，相关操作会跳过或停止。构建产物删除不经过回收站，确认前请核对清单。

## 本地构建与测试

程序使用 C# 5 和 WPF。正式构建入口是 [build.ps1](build.ps1)，调用 Windows 自带的 .NET Framework 4.x `csc.exe`，无需 NuGet 或 .NET SDK。[DiskDesk.csproj](DiskDesk.csproj) 用于 IDE 浏览代码。

在仓库根目录打开 PowerShell，依次运行以下命令。

```powershell
.\build.ps1
.\build.ps1 -CleanupUiHost
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\FixtureChecks.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\HeadlessChecks.ps1
```

两个构建分别生成 `便携版\磁盘管家.exe` 和 `便携版\CleanupUiHost.exe`。后者仅用于测试。无头检查覆盖导航、空间地图、虚拟磁盘、包管理器缓存、快照趋势、目录树、界面状态和查重范围。

如需验证大目录扫描，可追加以下测试。它会在隔离临时目录创建 100,100 个小文件，校验统计结果与大文件排名，结束后清理夹具。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\FixtureChecks.ps1 -LargeTree
```

[GitHub Actions](.github/workflows/ci.yml) 在 Windows 上构建两个程序并运行 `FixtureChecks.ps1`。版本标签通过检查后，工作流使用 [Inno Setup](installer/DiskDesk.iss) 打包安装版，并将两个可执行文件和 `SHA256SUMS.txt` 上传至 GitHub Release。

<details>
<summary>源码与测试目录</summary>

| 目录 | 内容 |
| --- | --- |
| [src/Core](src/Core) | 启动、版本、数据目录与便携版导入 |
| [src/Scan](src/Scan) | 扫描、空间地图布局、空间诊断、磁盘健康、快照和报告 |
| [src/Cleanup](src/Cleanup) | 缓存、查重、构建产物、Git 索引与审计 |
| [src/Migration](src/Migration) | 迁移、保护记录和备份处理 |
| [src/Partition](src/Partition) | 分区预览、参数核验与命令 |
| [src/Ui](src/Ui) | WPF 页面、目录搜索、空间地图和趋势图 |
| [tests](tests) | 隔离夹具、无头检查和单独的桌面集成测试 |

</details>

本项目采用 [MIT License](LICENSE)。
