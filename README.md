<div align="center">

# DiskDesk（磁盘管家）

轻量、安全、可验证的 Windows 磁盘分析、缓存清理与可控迁移工具（C# + WPF / 零第三方依赖）

[![Latest Release](https://img.shields.io/github/v/release/zqs534/diskdesk)](https://github.com/zqs534/diskdesk/releases/latest)
[![CI Status](https://img.shields.io/github/actions/workflow/status/zqs534/diskdesk/ci.yml?label=CI)](https://github.com/zqs534/diskdesk/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D6)
[![License](https://img.shields.io/github/license/zqs534/diskdesk)](LICENSE)

<h3><a href="https://github.com/zqs534/diskdesk/releases/latest">👉 前往 Releases 下载最新版</a></h3>

</div>

---

## 📦 快速下载

无需配置开发环境，前往 [GitHub Releases](https://github.com/zqs534/diskdesk/releases/latest) 的 Assets 区域按需下载即可：

| 版本 | 推荐文件 | 体积 | 适用场景 |
| :--- | :--- | :--- | :--- |
| **Windows（绿色便携版）** | `DiskDesk-vX.Y.Z.exe` | `~640 KB` | 单文件免安装，双击直接运行，数据存同级 `data\` 目录 |
| **Windows（安装版）** | `DiskDesk-vX.Y.Z-Setup.exe` | `~2.2 MB` | 标准安装向导，自动创建快捷方式与卸载入口，数据存 `%LocalAppData%\DiskDesk\data\` |
| **校验文件** | `SHA256SUMS.txt` | `~180 B` | 核验上述可执行文件与 GitHub Actions 构建产物一致 |

<details>
<summary>💡 首次启动弹出「Windows 已保护你的电脑 / 未知发布者」提示？（点此展开解决方法）</summary>

- 本项目为独立开源构建，暂未购置商业代码签名证书。若触发 Windows SmartScreen 拦截，请点击弹窗左侧「**更多信息**」→「**仍要运行**」（或右键属性勾选「**解除锁定**」）。
- 下载后建议执行 `Get-FileHash .\DiskDesk-vX.Y.Z.exe -Algorithm SHA256` 与 `SHA256SUMS.txt` 比对校验。
- **便携版切换安装版**：可在安装版「总览」页点击「**导入便携版数据**」，无覆盖迁移旧回执、快照与审计记录（同步展示同名冲突及失败明细，保留原目录）。
- **卸载安全保留**：卸载安装版时仅删除程序文件与快捷方式，刻意保留 `%LocalAppData%\DiskDesk\data\`，避免误删历史迁移回执。

</details>

---

## ⚡ 为什么选择 DiskDesk？

- **极致轻量**：纯 C# 5 + 原生 WPF 调用 Windows 系统自带 `.NET Framework 4.x`，单文件便携版仅 `~640 KB`，双击秒开，无 Electron / WebView2 内存负担。
- **默认低权限**：程序清单固定 `asInvoker` 普通权限启动，日常扫描、诊断、清理预览与快照零 UAC 弹窗；仅分区变更或 Store 迁移时按需提权，并提前明文展示确认参数。
- **内核级防误删**：采用 `FILE_FLAG_OPEN_REPARSE_POINT` + `FileIdInfo` 独占句柄复核路径与硬链接计数（`Links == 1`）防范 TOCTOU 竞态，全流程严禁穿透符号链接、目录联接（Junction）与 OneDrive 云占位符。
- **Fail-Closed 保护与预演锁单**：所有清理与构建产物删除必须先经只读预演锁定精确文件清单，绝不删除预演后新建的文件；迁移保护回执损坏/被锁或 Git 索引不可核实时强制停删。
- **可追溯、可回滚**：Win32 迁移与开发缓存环境变量迁移均持久化回执并支持一键回滚，全部清理操作原子写入本地审计日志，便于核对与复盘。

---

## 🧭 核心功能详解

### 1. 磁盘空间分析与大文件分类

- **多卷高速长路径扫描**：默认面向系统盘（读取 `SystemDrive`），支持切换扫描本机其他固定 NTFS 卷，提供「快速扫描」与「深度扫描」并可随时取消。
- **轻量目录树逐层下钻**：在单次 `FindFirstFileExW` 遍历过程中同步聚合各级目录体积与文件数，支持面包屑导航、返回上级、按当前目录或扫描根切换占比基准。
- **Top 100 大文件 7 类自动分类**：基于 `LargeFileClassifier` 按扩展名自动归入视频媒体、镜像压缩包、虚拟磁盘、安装包、日志备份、数据库模型与其他文件，支持分类胶囊一键筛选与资源管理器定位。
- **跳过项透明汇总**：因权限受限、读取失败或重解析点 / 云盘占位符被跳过的目录均单独统计并展示明细（列表展示前 250 条）。

### 2. 「空间大户」只读诊断与 SMART 健康检测

- **高占用来源只读识别**：统计系统盘 `hiberfil.sys` / `pagefile.sys`、WSL2 / Docker 虚拟磁盘（`*.vhdx`）、常见开发包缓存与微信 / 企业微信 / QQ 默认数据目录，仅展示路径、体积与安全处理建议。
- **已知用户文件夹原生引导**：通过 `SHGetKnownFolderPath` 检测 `Downloads`、`Documents`、`Pictures`、`Videos` 是否仍滞留系统盘（跳过重解析点与云占位符），引导通过系统「属性 → 位置 → 移动」搬迁。
- **WMI + NVMe 原始日志交叉采集**：读取磁盘型号、接口、温度、通电小时数、磨损度与读写错误，直接解析 NVMe `MediaErrors` 并在 WMI 与 NVMe 数据矛盾时保留原始日志与冲突提示。
- **受限环境优雅降级**：在普通权限、USB 外置盒或虚拟机中缺失有效遥测（或仅返回全 null 空计数器 / 单一温度）时状态明确归为「未知」并附降级原因，绝不误报“健康”。

### 3. 安全缓存清理与 SHA-256 重复文件去重

- **高确定性缓存双检清理**：覆盖用户 `Temp`（>7 天）、`WER`、当前卷回收站、Chrome / Edge 与常见 Electron 应用（VS Code、Discord、Slack、Obsidian、飞书等）缓存，核验进程未运行及缓存魔数头；用户态 GPU 着色器缓存跳过被占用文件。
- **三阶段 SHA-256 重复文件查重**：面向个人数据目录（硬性拦截盘符根目录、系统目录、`AppData`、`.git`、`.env`、`.ssh`），按体积分组 → `FileIdInfo` 折叠硬链接 → 排除附加数据流并经首尾 64 KiB 采样与全量 SHA-256 核验。
- **强约束每组至少保留 1 份**：智能预选仅作用于当前已展开分组，预演与执行阶段均核验并锁定至少一份未勾选保留副本；支持中途取消并及时移除已删除条目。

### 4. 开发构建产物治理（安全版图形化 npkill）

- **六大生态父目录强校验**：覆盖 Node.js（`node_modules`）、前端（`dist`/`.next`/`.nuxt`）、Rust/Maven（`target`）、.NET（`bin`/`obj`）、Gradle（`build`/`.gradle`）及 Python（`.venv`/`venv` 须含 `pyvenv.cfg`、`__pycache__`），缺特征文件一律不匹配，并折叠嵌套 `node_modules`。
- **向上溯源项目聚合与抗干扰活跃度**：在扫描根边界内自动归集同一仓库的多处产物，支持「项目聚合视图」与「按体积列表」双视图切换；仅统计白名单真实源码扩展名及 `.git` 时间计算陈旧天数。
- **Rust `target\release` 与交叉编译保留**：默认保留 `target\release` 与第二层 `target\<triple>\release` 产物（DryRun 与可清理预估自动扣减），仅清理调试构建文件。
- **Git 跟踪与 split-index Fail-Closed 拦截**：解析 `.git/index`（v2/v3，兼容 Worktree），包含受版本控制文件或检测到 split-index（`link` 扩展）时全阶段禁止删除；`dist`、`build`、`bin`、`obj` 通用目录默认要求人工核对、不参与自动全选。
- **预演清单搜索、分批展开与逐文件排除**：后台可取消 `Prepare` 锁定精确文件列表；「仅预演」卡片支持在全量锁定文件中按关键字搜索、分批展开与取消勾选排除（连带保留祖先目录），执行时严格复用当前预演清单。

### 5. 可控迁移、通用分区与环境快照

- **Store 与绿色复制迁移**：支持 `Appx` 卷查询与 `Move-AppxPackage` 迁移；绿色复制先写 `.DiskDesk-<GUID>` 暂存目录，经 `CopyFileExW` + SHA-256 校验后发布，始终保留源目录。
- **可逆 Win32 迁移与回滚清理**：限定 `HKCU` + `%LocalAppData%` + 双端本地 NTFS + ACL 私有权限核验；整树校验后保留 `-backup` 副本并建 NTFS 联接，支持一键回滚与两阶段清理备份。
- **开发缓存环境变量迁移**：支持 `pip`、`uv`、`NuGet`、`Cargo`、`Gradle` 重定向用户环境变量，执行复制前/写入前双重 TOCTOU 校验、5 项白名单回执核对与 `.restored` 原子提交补偿。
- **通用分区工具与环境快照追踪**：支持 GPT/MBR 磁盘布局查看、相邻 NTFS 卷划容预览、单分区调整/新建格式化（未创建 / 已创建未格式化 / 结果未确认 / 已完成四态反馈）与改盘符；支持双快照对比硬件、软件增删与目录增量（双边精确差值 + 单边跨阈值诚实标注）。

### 6. 本地清理审计与脱敏诊断报告

- **原子化本地清理审计日志**：常规清理、重复文件与构建产物清理后自动记录执行明细至 `data\cleanup-audit.json`（文件锁 + 原子替换，最多保留 200 条，只读目录自动安全回退），提供「清理审计」查看与清空页。
- **一键导出脱敏只读诊断报告**：在总览与磁盘分析页导出 Markdown 或零外链单文件 HTML（8 大区块汇总、未采集区块诚实标注、HTML 字符防注入转义），默认保留盘符与父目录仅将用户名替换为 `<USER>`。

---

## 🛡️ 安全边界：我们做什么，以及刻意不做什么

| ✅ DiskDesk 坚持的做法 | 🚫 刻意不做的高危红线 |
| :--- | :--- |
| 独占句柄复核 `FileIdInfo`、规范路径与 `Links == 1`，防范 TOCTOU 竞态 | 不做无句柄校验的暴力递归删除，不删除多硬链接（`Links > 1`）文件 |
| 检测并跳过符号链接、目录联接（Junction）与 OneDrive 云占位符 | 绝不穿透任何外部联接点（如 `pnpm` / `npm link`），不触发云盘回拉 |
| 严格遵循 **Fail-Closed**：迁移回执或 Git 索引无法核实时立即停删 | 绝不吞掉锁文件或损坏 JSON 异常并当成“无保护目录”放行 |
| 清理与构建产物删除必须先经只读预演锁定清单，支持逐文件搜索排除 | 绝不删除预演后新建文件，永久拦截 `.git`、`.env`、`.env.*` 与 `.ssh` |
| 限定 `HKCU` + `%LocalAppData%` 可逆迁移，引导系统原生移动用户文件夹 | 不强迁 `Program Files` / `HKLM` 软件，不在线移动分区起始扇区或合并非相邻分区 |
| 默认 `asInvoker` 低权限随开随用，仅清理完成后原子写一条本地审计记录 | 不代改微信/QQ 加密数据库，不做注册表清理、开机自启或后台常驻 |

---

## 🛠️ 本地构建、测试与源码结构

仅依赖 Windows 10 / 11 系统自带 `.NET Framework 4.x` `csc.exe`，无需安装 Visual Studio、.NET SDK 或 NuGet（根目录 [DiskDesk.csproj](DiskDesk.csproj) 仅用于 IDE 代码补全与跳转；桌面界面运行截图预留于 `docs/screenshots/`）：

- **双模式数据目录**：绿色便携版写入同级 `data\`；Windows 安装版自动路由至 `%LocalAppData%\DiskDesk\data\`（保存 `snapshots\`、`win32-migrations\`、`dev-cache-migrations\` 与 `cleanup-audit.json`）。
- **常用构建与测试命令**：

```powershell
.\build.ps1                                                                   # 编译单文件便携版 -> 便携版\磁盘管家.exe
.\build.ps1 -CleanupUiHost                                                    # 编译 UI 自动化隔离测试宿主 -> 便携版\CleanupUiHost.exe
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\FixtureChecks.ps1  # 运行离线隔离夹具回归测试（CI 运行项）
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\LiveChecks.ps1 -Program .\便携版\磁盘管家.exe  # 交互式桌面 UI 自动化实测
```

<details>
<summary>📁 展开查看源码目录结构</summary>

```text
.
├── build.ps1                    # 官方发布与测试宿主构建入口（调用系统 csc.exe）
├── installer/                   # Windows 安装版 Inno Setup 脚本（DiskDesk.iss、installed.marker）
├── DiskDesk.csproj              # 轻量 IDE 项目文件（仅代码补全与跳转，不用于发布构建）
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
