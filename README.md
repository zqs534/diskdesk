<div align="center">

# DiskDesk（磁盘管家）

零第三方依赖、~640 KB 单文件便携的 Windows 磁盘分析、安全清理与可控迁移工具（C# + WPF）。

<h3><a href="https://github.com/zqs534/diskdesk/releases/latest">👉 前往 Releases 下载最新版</a></h3>

</div>

---

## 📦 快速下载

无需配置环境，前往 [GitHub Releases](https://github.com/zqs534/diskdesk/releases/latest) 的 Assets 区域按需求下载即可：

| 版本 | 推荐文件 | 体积 | 适用场景 |
| :--- | :--- | :--- | :--- |
| **Windows（绿色便携版）** | `DiskDesk-vX.Y.Z.exe` | `~640 KB` | 单文件免安装，双击直接运行，数据存同级 `data\` 目录 |
| **Windows（安装版）** | `DiskDesk-vX.Y.Z-Setup.exe` | `~2.2 MB` | 标准安装向导，自动创建快捷方式与卸载入口，数据存 `%LocalAppData%\DiskDesk\data\` |
| **校验文件** | `SHA256SUMS.txt` | `~180 B` | 核验上述可执行文件与 GitHub Actions 构建产物一致 |

<details>
<summary>💡 首次启动弹出「Windows 已保护你的电脑 / 未知发布者」提示？（点此展开解决方法）</summary>

- 本项目为独立开源构建，暂未购置商业代码签名证书。若 SmartScreen 拦截，点击弹窗左侧「**更多信息**」→「**仍要运行**」（或右键属性勾选「**解除锁定**」）。
- 运行前建议用 `SHA256SUMS.txt` 核对文件校验值；若从绿色便携版切换为安装版，可在总览页点击「**导入便携版数据**」无覆盖迁移旧回执、快照与审计记录（同步展示同名冲突及失败明细）。

</details>

---

## 核心功能

- **磁盘分析**：系统盘快速扫描与多卷深度扫描、轻量目录树逐层下钻（占比基准切换与跳过项透明展示）、Top 100 大文件 7 类自动归类与筛选。
- **只读诊断**：空间大户统计（休眠/分页文件、WSL2/Docker `.vhdx`、开发缓存、微信/QQ 数据）、Windows 已知用户文件夹原生迁移引导、WMI 与 NVMe 原始日志 SMART 健康检测（受限环境优雅降级，绝不误报“健康”）。
- **安全清理**：Temp、WER、Chromium/Electron 缓存（进程与魔数双检）、用户态 GPU 着色器缓存、当前卷回收站，以及 3 阶段 SHA-256 重复文件去重（折叠硬链接，每组强制至少保留 1 份）。
- **构建产物治理**：6 大生态（Node.js、前端、Rust/Maven、.NET、Gradle、Python `.venv/pyvenv.cfg`）父目录特征校验、向上溯源项目聚合与按体积双视图、Rust `target\release` 与交叉编译 release 保留、Git 跟踪与 split-index 拦截，以及预演锁定清单搜索/展开与逐文件排除。
- **可控迁移与分区**：Store 应用、HKCU/`%LocalAppData%` 可逆 Win32 迁移（NTFS 联接与两阶段备份清理）、5 类开发缓存用户级环境变量迁移与回滚，配合 GPT 通用分区工具、按需 UAC 提权与环境快照空间增量追踪。
- **审计与报告**：本地原子化清理审计日志（`cleanup-audit.json` 近 200 条记录），支持一键导出默认用户名脱敏的 Markdown / 零外链单文件 HTML 诊断报告。

---

## 安全边界与刻意不做的事

1. **句柄级防 TOCTOU 与无穿透遍历**：`OpenReparsePoint` + `FileIdInfo` 独占句柄校验删除，全流程绝不穿透符号链接、重解析点与云盘占位符。
2. **Fail-Closed 迁移保护**：当迁移记录被占用/损坏或 Git 索引不可核实时自动阻断危险清理操作，绝不静默降级放行。
3. **清理前强制预演锁定清单**：严格遵守“所见即所删”，绝不删除预演后新建的文件，永久硬编码跳过 `.git`、`.env`、`.env.*` 与 `.ssh`。
4. **刻意不做高危系统改动**：不做在线移动分区起始扇区或合并非相邻分区，不强迁 `Program Files` / `HKLM` 全局软件与系统核心目录。
5. **刻意不做隐私与常驻侵入**：不代改微信/QQ 加密数据库，不修改未知注册表或外壳路径，不做开机自启或后台常驻定时清理。

---

## 开发构建与目录结构

依赖 Windows 10 / 11 内置 `.NET Framework 4.x` `csc.exe`，无需 NuGet 或第三方库（根目录 `DiskDesk.csproj` 仅用于 IDE 代码补全与跳转，桌面界面运行截图预留于 `docs/screenshots/`）：

```powershell
.\build.ps1                                                                   # 编译便携版单文件 EXE -> 便携版\磁盘管家.exe
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\FixtureChecks.ps1  # 运行离线隔离夹具回归测试
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\LiveChecks.ps1 -Program .\便携版\磁盘管家.exe  # 桌面 UI 自动化实测
```

<details>
<summary>📁 展开查看源码目录结构</summary>

```text
.
├── build.ps1                    # 官方发布与测试宿主构建入口（调用系统 csc.exe）
├── installer/                   # Windows 安装版脚本（DiskDesk.iss、installed.marker）
├── DiskDesk.csproj              # 轻量 IDE 项目文件（仅代码补全与跳转，非发布构建）
├── src/
│   ├── Core/                    # 入口与平台基础（Program.cs、AppDataPaths.cs、PortableDataImporter.cs、AssemblyInfo.cs、app.manifest、ExplorerLaunch.cs、WindowsPowerShell.cs）
│   ├── Scan/                    # 只读扫描、诊断与健康（DiskScanner.cs、LargeFileClassifier.cs、DiskHealthMonitor.cs、NvmeHealth.cs、DiskLayout.cs、Snapshot.cs、SpaceDiagnostics.cs、DiagnosticReportExporter.cs）
│   ├── Cleanup/                 # 安全清理、查重、构建产物清理、Git 索引校验与审计日志（CleanupEngine.cs、DuplicateFinder.cs、BuildArtifactCleaner.cs、GitIndexReader.cs、CleanupAuditLog.cs、ChromiumCache.cs、GpuShaderCache.cs、RecycleItems.cs）
│   ├── Migration/               # Store / Win32 / 绿色 / 开发缓存迁移与 Fail-Closed 保护（StoreMigration.cs、Win32*.cs、DevCacheMigration.cs、DirectoryProtection.cs、MigrationJunction.cs、PortableCopy.cs、CopyObject.cs）
│   ├── Partition/               # 分区命令、白名单参数与预览规划（PartitionCommands.cs、PartitionInput.cs、PartitionResize.cs、TransferPlan.cs）
│   └── Ui/                      # WPF 界面与页面模块（Window.xaml、Workspace.cs、UiComponents.cs、ToolsPages.cs、DiskHealthPage.cs、DuplicateFinderPage.cs、BuildArtifactsPage.cs、CleanupAuditPage.cs 及各 *Page.cs）
├── tests/
│   ├── FixtureChecks.ps1        # 无头离线夹具测试入口（CI 运行）
│   ├── ReadOnlyChecks.cs        # 扫描、分类、SMART、空间大户、快照、报告与便携数据导入校验
│   ├── ExpansionChecks.cs       # 分区规划/模拟命令、Store、Win32 与开发缓存迁移校验
│   ├── CleanupChecks.cs         # 防 TOCTOU 删除、缓存清理、重复文件与构建产物清理校验
│   ├── LiveChecks.ps1           # 基于 UIAutomation 的 WPF 桌面自动化测试
│   ├── CleanupUiHost.cs         # Fixture UI 测试隔离宿主入口
│   └── RecycleChecks.cs         # Windows Shell 回收站集成测试
├── docs/                        # 静态原型（docs/prototype/）与预留截图目录（docs/screenshots/）
├── .github/workflows/ci.yml     # GitHub Actions 构建、无头测试与 Tag 自动发布工作流
└── LICENSE                      # MIT License
```

</details>

---

本项目基于 [MIT License](LICENSE) 开源。
