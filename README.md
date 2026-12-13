# DiskDesk（磁盘管家）

轻量、便携、以防误删为先的 Windows 磁盘分析、只读诊断、安全清理、软件与缓存迁移及分区管理工具。

- **零第三方依赖**：纯 C# 5 + 中文 WPF 原生桌面界面，通过 `build.ps1` 直接调用 Windows 系统自带的 `.NET Framework 4.x` `csc.exe` 编译单文件 EXE，不依赖 NuGet 或重型构建链（根目录 [DiskDesk.csproj](DiskDesk.csproj) 仅用于 IDE 代码补全与跳转）。
- **便携与双模式运行**：清单固定 `asInvoker`，日常扫描、只读诊断、预览与环境快照无需管理员权限；支持**绿色便携模式**（数据保存在程序同级 `data\` 目录）与**已安装模式**（检测到 `installed.marker` 或位于受限程序目录时自动路由至 `%LocalAppData%\DiskDesk\data\`），总览页实时展示当前模式与数据目录。
- **只读预演与句柄级校验**：所有破坏性操作前均提供只读预览与明确确认，文件删除与目录切换基于 Win32 句柄与对象身份复核，防范 TOCTOU 竞态与路径劫持。

---

## 下载与版本选择

GitHub Releases 每次发版同步提供两种发行形态（附带统一 `SHA256SUMS.txt` 校验文件）：

| 版本形态 | 文件名示例 | 适用场景与特点 | 数据目录位置 |
| :--- | :--- | :--- | :--- |
| **绿色便携版** | `DiskDesk-vX.Y.Z.exe` | **开箱即用、免安装**；可放 U 盘或任意自建文件夹，随取随走，不写注册表 | 可执行文件同级 `data\` |
| **Windows 安装版** | `DiskDesk-vX.Y.Z-Setup.exe` | 基于 Inno Setup，支持“仅当前用户安装（无需管理员，写入 `%LocalAppData%\Programs\DiskDesk`）”或“为所有用户安装（写入 `Program Files\DiskDesk`）”；自动创建开始菜单项与可选桌面快捷方式，支持在 Windows“设置 → 应用”标准卸载 | `%LocalAppData%\DiskDesk\data\` |

> **下载与安全提示**：目前安装包未购买商业代码签名证书，Windows SmartScreen 首次运行若弹出蓝屏拦截提醒，请先核对官方发布的 `SHA256SUMS.txt` 校验值一致后，点击「**更多信息 → 仍要运行**」；曾使用过绿色便携版的安装版用户可在「总览」页点击「**导入便携版数据**」，安全恢复旧迁移回执与审计记录（不覆盖当前已有文件并列出同名冲突跳过明细；若个别文件被占用会保留已导入项并明确列出失败原因）。

> **卸载安全设计**：Windows 安装版卸载时仅清理安装目录与快捷方式，**刻意保留** `%LocalAppData%\DiskDesk\data\`，防止误删 Win32/开发缓存迁移回执、环境快照与清理审计日志；若已全部回滚且确认不再需要，可按卸载结束弹窗提示手动删除。

## 核心功能

### 1. 磁盘分析（多卷扫描、大文件与目录树逐层下钻）
- **多卷支持**：默认面向系统盘（读取 `SystemDrive`，缺省 `C:\`），支持切换扫描本机其他固定磁盘卷。
- **快速扫描与深度扫描**：
  - **快速扫描**（仅限系统盘）：聚焦当前用户目录、`Program Files`、`Program Files (x86)` 与 `ProgramData`。
  - **深度扫描**（支持所有可访问固定卷）：遍历卷内全部可读取目录，实时显示扫描进度并支持随时取消。
- **「目录占用」轻量目录树下钻**：在单次 `FindFirstFileExW` 遍历过程中顺带聚合各级目录的自身与递归体积及文件数（叶节点零空列表分配，跳过且不将无权限子目录残留为 `0 B` 假节点），按体积降序展示当前层级子目录，支持面包屑导航、返回上级、在资源管理器打开当前/选中目录，以及按“当前目录 / 扫描根”切换占比基准。
- **Top 100 大文件分类筛选与跳过项透明展示**：按逻辑大小排序展示 Top 100 大文件，并基于 `LargeFileClassifier` 按扩展名（忽略大小写）自动归类为 7 大类别（视频与媒体、镜像与压缩包、虚拟磁盘与容器、安装包与程序、日志与临时/备份、数据库与模型、其他文件），顶部提供分类占比汇总条与可点击筛选胶囊，表格新增「类别」列，支持双击、右键及按钮在资源管理器定位；所有因权限受限、读取失败或重解析点/云占位符被跳过的路径均会在「跳过项」中统计并展示明细（列表展示前 250 条）。

### 2. 「空间大户」只读诊断与已知用户文件夹迁移引导
100% 只读统计与建议展示，**绝不**对识别结果执行自动删除、移动或注册表修改：
- **系统占用大文件**：仅读取体积并提示安全处理方式（如系统盘 `hiberfil.sys` 提示 `powercfg /h off`，`pagefile.sys` 展示实际大小与系统虚拟内存位置）。
- **Docker / WSL2 虚拟磁盘**：在常见 Docker / WSL 数据目录轻量查找 `*.vhdx`，提示 `wsl --shutdown` 配合磁盘压缩。
- **常见开发包缓存**：按默认路径及环境变量覆盖检测 `npm`、`pnpm`、`pip`、`uv`、`NuGet`、`Gradle`、`Cargo` 缓存体积，提示官方清理命令或跳转环境变量迁移向导。
- **高频聊天软件数据**：仅统计微信（`WeChat Files`）、企业微信（`WXWork`）、QQ（`Tencent Files`）默认文档路径体积并提示在软件设置内迁移存储位置。
- **Windows 已知用户文件夹**：通过 `SHGetKnownFolderPath`（`KF_FLAG_DONT_VERIFY`）识别 `Downloads`、`Documents`、`Pictures`、`Videos` 是否仍位于系统盘并统计逻辑体积（遇到自身或祖先为重解析点/云占位符时跳过读取并标明原因），展示“右键文件夹 → 属性 → 位置 → 移动”原生安全迁移引导与「打开文件夹」快捷按钮。

### 3. 只读清理演练与安全清理
所有清理类别**默认不勾选**，均走同一条只读预览 → `DryRun` 演练 → 一次性 `CleanupPlan` → 句柄级校验删除安全管线：
- **用户临时文件**：`%LocalAppData%\Temp` 中最后修改超过 7 天的普通文件。
- **Windows 应用错误报告**：`%LocalAppData%\Microsoft\Windows\WER\ReportArchive` 与 `ReportQueue` 中最后修改超过 7 天的普通文件。
- **纯缓存（Chromium 浏览器）**：仅识别 Chrome 与 Edge（`Default` 及 `Profile <数字>` 配置目录）下 `Cache\Cache_Data` 顶层目录中符合文件名规则与魔数文件头的网页缓存文件（`index`、`data_0`–`data_3`、16 位十六进制 Simple Cache 条目），浏览器进程运行时拒绝清理。
- **Electron 应用缓存**：覆盖 VS Code、Discord、Slack、Obsidian、飞书（含 `Feishu`、`Lark`、`LarkShell` 进程检测）漫游数据目录中的 `Cache\Cache_Data`、`Cache`、`Code Cache\js`、`Code Cache\wasm`、`GPUCache`，严格校验进程未运行与缓存魔数，不触碰设置、聊天记录或扩展目录。
- **用户态 GPU 着色器缓存**：免提权识别 `%LocalAppData%` 下 DirectX（`D3DSCache`）、NVIDIA（`DXCache`、`GLCache`）、AMD（`DxCache`、`GLCache`）与 Intel（`ShaderCache`）顶层超过 7 天的 `.bin`、`.nv`、`.toc` 普通文件，自动跳过正被占用的文件。
- **当前卷回收站**：通过 Windows Shell（`IShellItem` / `IFileOperation`）枚举当前用户 SID 下的 `$R*` 普通文件，不清理回收站中的文件夹。
- **逐文件核对、只读预演与单次确认**：进入「清理预览」可逐文件勾选；点击「仅预演」在不删文件、不消耗计划的前提下复核对象身份与进程状态（「预演记录」保留最近 12 条）；实际清理前后实测卷可用空间净变化。

### 4. 环境快照与空间增量追踪
- 将本机当前状态保存为同级 `data\snapshots\snapshot-*.json`（先写入 `.pending` 再原子重命名），内容涵盖 Windows 版本、Build 号、CPU 与物理内存、固定卷容量、物理磁盘与分区布局（优先读取 `root\Microsoft\Windows\Storage`，不可用时回退 WMI 兼容查询并标注）以及 `HKLM` / `HKCU` 非 `SystemComponent` 已登记桌面软件。
- **目录摘要采集与向下兼容**：保存快照时若已有对应目标卷的有效扫描树则直接复用，也支持勾选同步采集前 3 层、体积 `>= 10 MiB` 的 Top 200 目录摘要；读取缺失目录摘要字段的旧版快照 JSON 时平滑降级为仅对比卷与软件差异。
- **精确差值与跨阈值/Top 200 诚实标注**：选择任意两份快照对比时，联动展示硬件、卷容量、软件增删/版本变动与目录空间增量：
  - 仅对**前后两份快照同时收录**的目录计算精确 `DeltaBytes`，归入「体积暴涨 TOP 目录」与「明显缩减目录」；
  - 仅在后一份快照出现的目录标为「新进入前 200」，仅在前一份出现的标为「移出前 200（本次未收录）」。排名下降、低于门槛、扫描范围变化或删除都可能导致未收录。单侧收录的目录只显示已知体积。

### 5. 软件与开发缓存迁移（Store / 绿色软件 / 可逆 Win32 / 环境变量重定向）
- **Store 应用迁移**：调用 Windows `Appx` 模块读取可移除的 Store 签名主应用与已登记联机 `AppxVolume`；预览冻结应用与目标卷标识，执行前复核状态再调用 `Move-AppxPackage` 移动并核验位置。
- **绿色软件复制**：先只读检查文件树、目标空间与 FAT32 单文件 4 GiB 上限；复制写入目标父目录下的 `.DiskDesk-<GUID>` 暂存目录，逐文件 `CopyFileExW` + SHA-256 校验通过后发布为目标目录，始终保留源目录。
- **可逆 Win32 软件迁移、历史与两阶段备份清理**：
  - 新迁移记录保存原目录的 SHA-256 内容指纹。回滚要求备份完整，永久清理还要求目标内容与迁移时一致。软件更新或生成新文件后可能无法自动清理。旧记录缺少指纹时保留历史和文件，需手动核对。
  - 切换期间取消操作时，程序核对原安装路径和副本，确认安全后将副本保留在目标父目录的 `.DiskDesk-<id>-pending` 中，允许重新预览并重试。
  - 仅允许具有明确安装路径的 `CurrentUser`（`HKCU`）且位于 `%LocalAppData%` 内的软件执行实际迁移（其余软件与手工填写路径仅限只读预览校验）；双端强制本机固定 NTFS 卷并校验目录访问控制列表与进程关闭。
  - 复制并整树 SHA-256 校验后，在 `data\win32-migrations\<GUID>.json` 持久化回执，原目录重命名为 `.DiskDesk-<GUID>-backup` 回滚副本，并在原路径建立 NTFS 目录联接；支持一键回滚（确认弹窗清晰展示原路径与保留的目标目录，明确提示回滚不会合并目标侧新增配置数据）与两阶段副本清理（先确认可用并预览实际分配空间 `AllocationSize`，再二次确认将 `-backup` 重命名为 `-cleanup` 并逐项核对删除）。
- **开发缓存「环境变量迁移」向导**：
  - 支持基于用户级环境变量（`EnvironmentVariableTarget.User`）重定向 5 类常见开发缓存（不硬建目录联接）：`pip`（`PIP_CACHE_DIR`）、`uv`（`UV_CACHE_DIR`）、`NuGet`（`NUGET_PACKAGES`）、`Cargo`（`CARGO_HOME`）、`Gradle`（`GRADLE_USER_HOME`）。
  - **迁移前后校验**。检查源目录、磁盘空间和路径重叠情况。复制前、发布副本前、写入回执和环境变量前都会核对当前配置。若写入失败且能确认副本归属、内容和原配置均未变化，程序会把副本保留在同级的 `.DiskDesk-<id>-pending` 目录，腾出原目标供重新预览和重试。无法确认时保留现场并提示核对。
  - **迁移历史与回滚**。回执保存在 `data\dev-cache-migrations\`。回滚前检查工具和环境变量白名单、回执编号、源路径和原配置，拒绝用过期回执覆盖后续配置。通过独占创建的临时文件提交 `.restored` 标记，重新加载历史时从标记读取回滚时间。若提交失败，先核对当前配置再尝试补偿。

### 6. 通用分区工具与按需 UAC 提权
- **磁盘布局可视化与扩展诊断**：展示各物理磁盘（GPT / MBR）的分区边界与估算未分配间隙，判断系统盘是否满足右侧紧邻扩展条件。
- **卷间容量划分预览（只读）**：选择同一物理盘上相邻的两个 NTFS 卷预览划出容量对前后布局及微软压缩上限、分页文件的影响。
- **单分区压缩与扩展 / 新建 NTFS 分区 / 更改盘符**：基于原生 Storage PowerShell（`MSFT_Partition.Resize`、`New-Partition`、`Format-Volume`、`Set-Partition`）执行 GPT 基本数据 NTFS 分区操作，严格校验联机/非群集/非动态/无 BitLocker 加密/无启动或分页文件冲突，新建格式化前二次核对分区 GUID、偏移与空白卷状态；新建分区执行结果清晰区分为「未创建」「已创建、未格式化」「结果未确认」「已完成」四态提示，防止建区或复核异常时误导重复创建。

### 7. 一键导出脱敏只读诊断报告（Markdown / HTML）
- 在「总览」与「磁盘分析」页提供 100% 本地只读导出入口（支持 `.md` 与零外链单文件 `.html`），汇总 8 大区块（生成时间与卷容量、磁盘分区布局、目录占用 Top 列表、大文件 Top 20 及分类分布摘要、空间大户与已知用户文件夹状态、清理预览/演练摘要、最近两次快照差异与 `DirectoryNotice` 范围提示、磁盘健康 SMART 检测结果），未采集区块如实标注“尚未……”降级提示。
- **默认开启路径脱敏**：内置 HTML 字符防注入转义与用户名替换，默认将路径中的当前用户名片段（兼容 `C:\Users\<name>\` 及大小写变体）及同机其他用户账号路径（`X:\Users\<Account>\`）替换为 `<USER>`；面对自定义 `UserProfile`（如 `D:\Profiles\<name>\Desktop`）保留原盘符与父目录前缀，仅替换用户名段（输出 `D:\Profiles\<USER>\Desktop`）。

### 8. 磁盘健康只读检测（SMART / WMI）
- 通过 Windows WMI 获取磁盘型号、容量、接口、存储状态和设备支持的可靠性指标。单个设备无法提供关联数据时，仍展示已获取的基础信息。
- 对能通过唯一标识、容量和总线类型匹配到设备号的 NVMe 磁盘，使用 Windows 存储属性查询只读获取 SMART 健康日志，补充温度、通电小时数、预计寿命已用比例及关键警告。无需安装额外驱动或修改系统权限。指标可用性取决于设备和驱动。
- **受限环境优雅降级**：在 `asInvoker` 普通权限、USB 外置桥接芯片、RAID 或虚拟机环境中若无法获取有效可靠性指标（或控制器仅返回全 null 空计数器、或仅读取到温度而缺少其余健康信号），状态明确归为「未知」并附带 `DegradedReason` 降级原因与备份建议，**绝不误报“健康”**。

### 9. 用户目录重复文件查找与安全去重
- **敏感目录与环境密钥硬性拦截**：仅允许扫描普通个人数据目录（如下载、文档、照片、项目资料），在校验与遍历双端硬性拦截盘符根目录、重解析点/云占位符、`Windows`、`Program Files`、`Program Files (x86)`、`ProgramData`、`$Recycle.Bin`、`System Volume Information`、用户 `AppData` 目录，以及 `.env` / `.env.*` / `.ssh` 等敏感配置文件与目录。
- **三阶段查重管线**：按可配最小阈值（默认 1 MiB，可选 1 / 10 / 50 / 100 MiB）跳过 0 字节、非普通文件与重解析点/云占位符，按精确文件大小分组 → 读取 `FileIdInfo` 折叠同一物理文件的 NTFS 硬链接（绝不将硬链接误判为重复副本）→ 对超过 128 KiB 文件先经 `CreateFile(..., FILE_FLAG_OPEN_REPARSE_POINT)` 句柄做首尾 64 KiB 采样剪枝再流式计算全量 SHA-256（并前后复核文件身份），按可释放空间降序排列结果。
- **选择与预演**。查重会排除带有 NTFS 附加数据流或无法确认流信息的文件。智能预选仅作用于已展开的组。多处硬链接的文件禁止勾选，预计可释放空间只计入可删除的副本。更改勾选后，旧预演结果立即失效。
- **保留副本保护**。预演和实际删除时，程序都会核验至少一份未勾选副本的身份和 SHA-256，并在处理整组期间锁定该副本。无法锁定并核验时跳过整组。程序在独占句柄上再次核对待删文件的身份和内容，支持中途取消并返回已删除统计。

### 10. 开发构建产物安全清理（安全版图形化 npkill）
- **六大生态父目录特征文件强校验**：面向个人工作区目录扫描常见构建与依赖产物，缺对应父目录特征文件一律不匹配，不误伤普通业务目录：
  - **Node.js 依赖**：`node_modules`（父目录须存在 `package.json`）；
  - **前端构建产物**：`dist`、`.next`、`.nuxt`（父目录须存在 `package.json`）；
  - **Rust / Maven 构建**：`target`（父目录须存在 `Cargo.toml` 或 `pom.xml`）；
  - **.NET 构建**：`bin`、`obj`（父目录须存在 `*.csproj`、`*.fsproj`、`*.vbproj` 或 `*.sln`）；
  - **Gradle 构建**：`build`、`.gradle`（父目录须存在 `build.gradle`、`build.gradle.kts`、`settings.gradle` 或 `settings.gradle.kts`）；
  - **Python 环境与缓存**：`.venv`、`venv`（父目录须存在 `pyproject.toml`、`requirements.txt`、`setup.py` 或 `Pipfile`，且 `.venv` / `venv` 目录内须存在普通文件 `pyvenv.cfg` 锚点）、`__pycache__`（父目录须存在 `*.py` 或上述 Python 特征文件）。
- **向上溯源项目聚合与双视图切换**：命中产物目录后在扫描根边界内按“最近 `.git` → 最外层项目特征目录 → 直接父目录”自动向上归集同一项目的多处产物，提供「项目聚合视图」与「按体积列表」双视图切换；所有分页、筛选与视图切换均即时清理隐藏勾选项并作废旧预演，严格坚持“所见即所删”。
- **嵌套产物折叠与抗干扰源码活跃度**：命中某个产物目录（如 `project/node_modules`）即作为整体统计体积与文件数，不把其内部嵌套 `node_modules` 重复列为独立条目；活跃度计算仅统计项目内真实源码文件（`.cs`、`.ts`、`.rs`、`.py` 等白名单扩展名，跳过产物目录、隐藏目录与重解析点）及 `.git/HEAD`、`.git/index` 的最新修改时间，避免编辑配置或打包产物掩盖长期沉睡项目，支持按全部 / >7 天 / >30 天（默认）/ >90 天未活跃筛选。
- **Rust `target\release` 与交叉编译保留开关**：扫描与清理 Rust `target`（即使同时存在 `Cargo.toml` 与 `pom.xml`）时支持勾选保留 `target\release` 及第二层交叉编译目录 `target\<triple>\release`（排除 `debug`/`doc`/`package`/`tmp` 及 `.` 开头目录；DryRun 与可清理预估自动扣除 `release` 体积），仅清理调试构建内容；若同时遇到部分被占用文件或嵌套联接被跳过，自动重测并刷新剩余可清理体积。
- **Git 跟踪文件防护与强制复用预演锁定清单**：通过纯 C# `.git/index`（v2/v3，兼容目录及 Worktree/Submodule 引用文件）解析 Git 跟踪列表，任何包含受版本控制文件的构建目录直接标记“不可删除”并全阶段阻断；若检测到 split-index（`link` 扩展）或不支持的 index 版本/读取异常，严格按 Fail-Closed 禁止删除；无论是否处于 Git 仓库，所有 `dist`、`build`、`bin`、`obj` 通用构建目录一律显示黄色人工确认提示并在「全选可见项 / 全选本项目」中默认跳过（仅高确定性专有目录支持自动全选）。`Prepare` 阶段移至后台可取消执行并锁定待删 `FileIdentity` 清单，「仅预演」卡片支持在全量已锁定文件中按关键字搜索、分批展开与逐文件取消勾选排除（取消勾选的文件及其祖先目录将被完整保留），执行删除时严格直接消费最近一次匹配的「仅预演」锁定清单，绝不重扫删除预览后新建的文件。
- **绝不穿透联接点与 `.git` / `.env` / `.ssh` 永久禁区**：禁止扫描盘符根目录、系统/AppData 敏感目录，以及硬编码永久禁区 `.git`、`.env`、`.env.*`、`.ssh` 目录与文件；扫描与清理均不穿透任何重解析点/目录联接（如 `pnpm` / `npm link` 产生的内部联接点）与云占位符；句柄级自底向上安全删除自动跳过多硬链接（`Links > 1`）与被占用文件，支持 DryRun 只读演练、执行期切页/关窗保护与中途取消。

### 11. 原子化本地清理审计日志
- 在「常规清理」「重复文件」与「构建产物」三大清理引擎执行后自动记录清理审计条目（时间、模块、目标范围、已删除数、跳过/未处理数、释放字节数、取消状态与明细），按时间倒序最多保留最新 200 条。
- 持久化位于便携同级 `data\cleanup-audit.json`，写入过程带同目录文件锁重试、临时文件与原子替换（`File.Replace` / `File.Move`）；读取时若所在目录为只读权限无法创建 `.lock` 文件，在确保目标与父目录非重解析点后自动回退只读共享打开；审计日志读写失败仅提示非阻断警告，绝不中断主清理流程。
- 在「更多工具 → 清理审计」中提供历史记录查看、刷新与一键清空界面。

---

## 核心安全边界与刻意不做的事

### 源码级强制安全边界
1. **Win32 句柄级防 TOCTOU 删除、Fail-Closed 迁移保护与重复文件/构建产物防护**（[CleanupEngine.cs](src/Cleanup/CleanupEngine.cs)、[DuplicateFinder.cs](src/Cleanup/DuplicateFinder.cs)、[BuildArtifactCleaner.cs](src/Cleanup/BuildArtifactCleaner.cs)、[DirectoryProtection.cs](src/Migration/DirectoryProtection.cs)、[CopyObject.cs](src/Migration/CopyObject.cs)、[RecycleItems.cs](src/Cleanup/RecycleItems.cs)）
   - 预览阶段以 `FILE_FLAG_OPEN_REPARSE_POINT` 采集卷序列号、128 位 `FileIdInfo`、逻辑/时间戳元数据及 `GetFinalPathNameByHandleW` 规范路径，强制要求硬链接数为 `1`。
   - **Fail-Closed 迁移保护**：当 `data\win32-migrations\` 或 `data\dev-cache-migrations\` 下的迁移保护记录文件被独占锁定、JSON 损坏或含非法字段时，`DirectoryProtection.Read` 返回不可核实状态，清理引擎、重复文件与构建产物清理在扫描/预览、准备、DryRun 及逐项执行前均强制阻断危险删除操作，防止误删已迁移软件或缓存目录。
   - 重复文件查重通过 `FileIdInfo` 折叠硬链接避免误删唯一实体，并在采样与全量 SHA-256 哈希时全程持有已校验 `SafeFileHandle`，执行时锁定至少 1 份未勾选保留副本；构建产物清理自底向上句柄级删除时跳过嵌套联接点、`Links > 1` 文件与 `.git` 目录。
   - 删除时以独占模式（`dwShareMode = 0`）重开句柄并在同句柄上复核上述身份与缓存魔数，无变化后才调用 `SetFileInformationByHandle`（`FileDispositionInfo` / `FileDispositionInfoEx`）删除。
2. **严格跳过符号链接、重解析点与云盘占位符**（[DiskScanner.cs](src/Scan/DiskScanner.cs)、[SpaceDiagnostics.cs](src/Scan/SpaceDiagnostics.cs)、[PortableCopy.cs](src/Migration/PortableCopy.cs)）
   - 扫描、诊断与复制均检测 `ReparsePoint (0x400)` 与云盘脱机/占位属性（`0x1000 | 0x40000 | 0x400000`），避免目录穿越或触发 OneDrive 等云文件远程回拉。
3. **Win32 与开发缓存迁移双重校验**（[Win32Migration.cs](src/Migration/Win32Migration.cs)、[Win32Execution.cs](src/Migration/Win32Execution.cs)、[DevCacheMigration.cs](src/Migration/DevCacheMigration.cs)）
   - Win32 实际迁移限制 `HKCU` + `%LocalAppData%` + 双端本地 NTFS + ACL 私有写权限核验；开发缓存迁移额外强制环境变量预览前后 TOCTOU 双检、5 项白名单回执结构校验及 `.restored` 原子提交补偿。
4. **按需 UAC 提权确认与 PowerShell 参数白名单**（[app.manifest](src/Core/app.manifest)、[NativeToolsPage.cs](src/Ui/NativeToolsPage.cs)、[PartitionInput.cs](src/Partition/PartitionInput.cs)、[WindowsPowerShell.cs](src/Core/WindowsPowerShell.cs)）
   - 默认以 `asInvoker` 运行；提权前展示只读变更摘要（默认焦点在取消），且要求管理员窗口内重新预览并二次确认；PowerShell 固定系统路径、`-EncodedCommand` 与 `DISKDESK_*` 环境变量隔离传参。

### 刻意不做的事
- **不做在线移动分区起始扇区或合并非相邻分区**：不绕过 Windows 原生限制强行移动系统分区/恢复分区来跨越未分配间隙，避免引发系统无法启动或不可逆分区表损坏。
- **不强迁 `Program Files` / `HKLM` 全局软件**：不支持迁移受权限保护的系统级安装目录、服务或共享驱动组件，也不替用户强改注册表卸载入口。
- **不自动删改微信/QQ 加密数据库**：不识别也不处理聊天软件私有加密消息库或账号登录态目录，仅提供只读体积统计并引导在软件自身设置内迁移。
- **不做注册表清理与强改外壳路径**：不清理未知“注册表垃圾”，也不替用户强改 Windows 壳文件夹（Downloads/Documents 等）注册表键值，仅引导系统自带「属性 → 位置 → 移动」。
- **不做常驻后台服务或静默定时清理**：无开机自启、无系统托盘守护进程、无静默自动删文件，坚持绿色便携、随开随用、每次改动均可预演与复核。

---

## 界面预览

界面截图目录预留于 `docs/screenshots/`（当前仓库暂未放入图片文件，以下为后续补充真实运行截图的约定路径说明）：

- `docs/screenshots/overview-analysis.png` — 总览仪表盘、目录占用下钻、Top 100 大文件分类筛选与一键导出只读报告
- `docs/screenshots/diagnostics-folders.png` — 「空间大户」只读诊断与 Windows 已知用户文件夹原生迁移引导
- `docs/screenshots/cleanup-dry-run.png` — 清理预览分类（含 Electron / GPU 缓存）、逐文件勾选与 DryRun 只读演练结果
- `docs/screenshots/duplicate-finder.png` — 个人目录重复文件三阶段查重、智能预选与安全去重演练
- `docs/screenshots/build-artifacts.png` — 开发构建产物项目聚合双视图、Rust release 保留与无穿透安全清理
- `docs/screenshots/cleanup-audit.png` — 本地原子化清理审计日志（近 200 条执行明细查看与清空）
- `docs/screenshots/disk-health.png` — 磁盘 SMART 健康只读检测卡片与受限环境降级提示
- `docs/screenshots/migration-devcache.png` — Win32 可逆迁移与开发缓存环境变量迁移 / 回滚历史
- `docs/screenshots/snapshots-partitions.png` — 环境快照目录增量追踪与物理磁盘分区布局

> 仓库中的 [docs/prototype/index.html](docs/prototype/index.html) 保留了早期静态界面原型。

---

## 本地构建

### 环境要求
- Windows 10 / 11（内置 `.NET Framework 4.x` 与 `csc.exe`）
- 无需安装 Visual Studio、.NET SDK 或 NuGet

### 构建命令
在仓库根目录的 PowerShell 中执行：

```powershell
# 1. 构建单文件便携版至 便携版\磁盘管家.exe（如程序正在运行请先关闭）
.\build.ps1

# 2. 构建用于 Fixture UI 自动化测试的隔离宿主 便携版\CleanupUiHost.exe
.\build.ps1 -CleanupUiHost

# 3. 指定自定义文件名输出
.\build.ps1 -OutputName 'DiskDesk-local.exe'
```

构建脚本会严格以 `csc.exe` 递归收集 `src\` 下所有 `.cs` 源码（C# 5 语法），嵌入 `src/Ui/Window.xaml` 为 `DiskDesk.Window.xaml`，并应用 `src/Core/app.manifest`。

> **IDE 开发提示**：根目录 [DiskDesk.csproj](DiskDesk.csproj) 仅用于 Visual Studio、Rider 或 VS Code（C# Dev Kit）的代码补全与跳转，**发布构建请始终使用 `.\build.ps1`**。

> **双模式本地数据目录**：`AppDataPaths.ResolveDataDirectory` 自动判断当前运行形态——绿色便携版（无 `installed.marker` 且不在 `Program Files` / `Program Files (x86)` / `%LocalAppData%\Programs` 下）保存在程序同级 `data\`；Windows 安装版保存在 `%LocalAppData%\DiskDesk\data\`。其下包含 `snapshots\`（环境快照）、`win32-migrations\`（Win32 迁移回执）、`dev-cache-migrations\`（开发缓存环境变量迁移回执）与 `cleanup-audit.json`（清理审计日志）。迁移或备份前请保留该目录，且切勿将包含本机路径与软件清单的 `data\` 提交到公开仓库。

---

## 测试运行方式

仓库测试分为**无头隔离夹具测试**、**桌面 UI 自动化测试**与**回收站集成测试**三类：

### 1. 隔离夹具测试（`tests/FixtureChecks.ps1`，推荐本地与 CI 使用）
在 `%TEMP%\DiskDeskFixture-*` 独立临时 NTFS 目录中自动编译并串行运行 `ReadOnlyChecks`、`ExpansionChecks`、`CleanupChecks`，使用临时文件、模拟软件登记、内存环境变量存储（`MemoryEnvironmentStore`）与模拟 Storage PowerShell 命令，**不触碰真实已安装软件、本机环境变量、用户文件或真实磁盘分区**，运行结束后自动清理临时目录：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\tests\FixtureChecks.ps1
if ($LASTEXITCODE) { throw 'FixtureChecks failed' }
```

> `tests/FixtureChecks.ps1` 会递归收集 `src\` 下除 `src/Ui/`、`src/Core/Program.cs`、`src/Core/AssemblyInfo.cs` 外的全部非界面业务 `.cs` 文件参与编译与检验。

### 2. 桌面 UI 自动化测试（`tests/LiveChecks.ps1`）
通过 Windows `UIAutomationClient` 启动并操控真实 WPF 窗口，**必须在交互式 Windows 桌面会话中运行**（不适用于无头 CI Runner）：

```powershell
# 先通过构建脚本生成隔离 UI 测试宿主 便携版\CleanupUiHost.exe
.\build.ps1 -CleanupUiHost

# 在交互式桌面中运行 Fixture 隔离 UI 用例（例如 Win32 迁移、清理预演、缓存等）
foreach ($mode in 'Win32PreviewFixture', 'Win32ExecutionFixture', 'Win32BackupCleanupFixture') {
    & powershell.exe -NoProfile -File .\tests\LiveChecks.ps1 -Program .\便携版\CleanupUiHost.exe "-$mode"
    if ($LASTEXITCODE) { throw "Failed test $mode" }
}
```

- **真机只读实测模式**（默认流程，或 `-Expansion`、`-PartitionPreview`、`-NativePreview`、`-GeneralPartitionPreview`、`-ElevationPreview`、`-CachePreview`）：直接面向正式版 `便携版\磁盘管家.exe`，读取本机布局或生成环境快照（不执行真实分区写入或 UAC 提权）。

> `LiveChecks.ps1` 会在 `%TEMP%` 下保留独立的 `DiskDeskLive-*` 测试目录（Win32 用例中可能包含目录联接），人工清理前请先核实目录归属与链接目标。

### 3. 回收站 Shell 集成测试（`tests/RecycleChecks.cs`）
直接向当前系统盘的真实 Windows 回收站写入临时测试文件，验证 `IShellItem` / `IFileOperation` 仅删除已勾选文件并保留预览后新增的回收站项目。由于依赖真实回收站状态与桌面 Shell 环境，未包含在无头 CI 中。

---

## 目录结构

```text
.
├── build.ps1                    # 官方发布与测试宿主构建入口（调用系统 .NET Framework 4.x csc.exe）
├── installer/                   # Windows 可选安装版脚本（DiskDesk.iss、installed.marker）
├── DiskDesk.csproj              # 轻量 IDE 项目文件（仅用于代码补全与跳转，不用于发布构建）
├── src/
│   ├── Core/                    # 入口与平台基础（Program.cs、AppDataPaths.cs、PortableDataImporter.cs、AssemblyInfo.cs、app.manifest、ExplorerLaunch.cs、WindowsPowerShell.cs）
│   ├── Scan/                    # 只读扫描、诊断与健康（DiskScanner.cs、LargeFileClassifier.cs、DiskHealthMonitor.cs、NvmeHealth.cs、DiskLayout.cs、Snapshot.cs、SpaceDiagnostics.cs、DiagnosticReportExporter.cs）
│   ├── Cleanup/                 # 句柄级安全清理、查重、构建产物清理、Git 索引校验与审计日志（CleanupEngine.cs、DuplicateFinder.cs、BuildArtifactCleaner.cs、GitIndexReader.cs、CleanupAuditLog.cs、ChromiumCache.cs、GpuShaderCache.cs、RecycleItems.cs）
│   ├── Migration/               # Store / Win32 / 绿色 / 开发缓存迁移与 Fail-Closed 保护（StoreMigration.cs、Win32*.cs、DevCacheMigration.cs、DirectoryProtection.cs、MigrationJunction.cs、PortableCopy.cs、CopyObject.cs）
│   ├── Partition/               # 分区命令、白名单参数与预览规划（PartitionCommands.cs、PartitionInput.cs、PartitionResize.cs、TransferPlan.cs）
│   └── Ui/                      # WPF 界面与页面拆分（Window.xaml、Workspace.cs、UiComponents.cs、ToolsPages.cs、DiskHealthPage.cs、DuplicateFinderPage.cs、BuildArtifactsPage.cs、CleanupAuditPage.cs 及各业务 *Page.cs）
├── tests/
│   ├── FixtureChecks.ps1        # 无头离线夹具测试入口（CI 运行项）
│   ├── ReadOnlyChecks.cs        # 扫描、目录树、大文件分类、磁盘健康、空间大户、已知用户目录、快照增量与脱敏报告导出校验
│   ├── ExpansionChecks.cs       # 分区规划/模拟命令、Store、Win32 与开发缓存迁移全流程及 Fail-Closed/TOCTOU/白名单/补偿校验
│   ├── CleanupChecks.cs         # 防 TOCTOU 删除、Chromium/Electron/GPU 缓存、重复文件去重与构建产物安全清理校验
│   ├── LiveChecks.ps1           # 基于 UIAutomation 的 WPF 桌面自动化测试
│   ├── CleanupUiHost.cs         # 专供 Fixture UI 测试使用的隔离宿主入口
│   └── RecycleChecks.cs         # Windows Shell 回收站集成测试
├── docs/                        # 静态原型（docs/prototype/）与预留截图目录（docs/screenshots/）
├── .github/workflows/ci.yml     # GitHub Actions 构建、无头测试与 Tag 自动发布工作流
└── LICENSE                      # MIT License
```

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
