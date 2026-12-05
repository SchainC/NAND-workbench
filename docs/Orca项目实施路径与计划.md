# 个人工作台 · Orca 多代理项目实施路径与计划

> 文档性质：供 Orca 协调者拆解、派发、合并与验收项目任务的项目级实施计划。  
> 检查日期：2026-12-04。  
> 检查方式：对当前工作区做只读检查；本次只创建本文件，不修改、恢复、提交、删除或覆盖任何其他文件。  
> 重要说明：本文中的“现有实现”只表示“代码存在/静态可解析”，不等同于“已通过运行验收”。凡未实际执行的测试，本文不写成通过。

---

## 0. 结论摘要

### 0.1 一句话结论

当前项目是一个**已有可运行候选实现、但尚未完成统一验收和数据迁移收口**的 Windows 本地工作台：生产入口仍然只有 WinForms `app/Workbench.ps1`；`app/ui/index.html` 是带完整视觉和交互外观的**静态原型**，没有后端、没有 API 调用、没有任务持久化；仓库中的 Web 宿主 `app/WorkbenchWeb.ps1` 不存在。与此同时，工作区存在大量未提交改动，其中把状态目录从 `%LOCALAPPDATA%\PersonalWorkbench` 改成了项目下 `data\`，但没有迁移逻辑，这是当前最需要先确认、先处理的风险。

### 0.2 建议的默认路径（待用户确认，不是既定事实）

建议按以下顺序推进：

1. **先冻结基线**：保存当前未提交改动的补丁/副本和文件哈希，禁止任何 `reset/checkout/clean`。
2. **先处理数据目录与旧数据兼容**：在 UI 继续重构前，把状态位置、迁移和备份策略定下来。
3. **先在 WinForms 上收口现有业务与五页交互**：它是当前唯一真实入口，也是无浏览器环境的兜底。
4. **先建立可重复的自动化验收**：用隔离状态目录和合成样本形成回归基线。
5. **最后才做 Web UI 架构决策门**：若用户确认要走 `HttpListener + app/ui` 路线，再新增宿主和 API；否则保留 `app/ui` 作为设计参考或归档，不把两套 UI 同时当生产入口。

这个顺序的理由不是“Web 不好”，而是：当前 Web 路线**没有后端、没有接口契约实现、没有端到端测试**，在业务未验收前直接迁移，会把“业务是否正确”和“新前端是否等价”两个问题混在一起，无法定位回归。

### 0.3 本计划明确不做什么

- 不把本产品改造成 Orca 插件，也不把 Orca 变成运行时依赖。Orca 只承担协调、派发、合并和验收。
- 不假定 `app/ui/index.html` 已经是正式前端。
- 不假定 `Workbench.ps1` 的未提交重写已经完成或方向已确认。
- 不擅自决定 WinForms、Web UI 或 WPF 的最终架构。
- 不编造测试结果、性能数据、工期或完成百分比。
- 不在本计划阶段修改真实日志、真实 JSON、`data\` 或 `%LOCALAPPDATA%\PersonalWorkbench`。

---

## 1. 项目目标、范围与验收定义

### 1.1 产品目标

在公司的 Windows 电脑上提供一个**本地、零安装、可复制、无需管理员权限**的个人工作台，用于：

- 导入 NAND `session*.dat` 与测试 JSON，查看阶段进度、机台有效观测、剩余时间和预计结束时间（ETA）。
- 将确认过的 ETA 转为待办，并在后续日志出现可信新进度时更新截止时间。
- 按 Bake 温度、时间和累计条件创建取样提醒。
- 管理个人待办、Bake 提醒和 NAND 绑定待办，支持完成、归档、恢复、删除和到期提醒。
- 在统一日志目录中扫描已绑定测试的新 session，只有匹配、进度可信且能重算完整 ETA 时才更新待办。

### 1.2 本期范围

本期以 `docs/个人工作台首版实施计划.md` 的已落地能力为基线，范围包括：

- **PE Cycle 优先**：单次、循环、延时、同 Die 中断续跑、ETA 计算与绑定待办。
- **其他 NAND 流程的观测能力**：WBRD、SPRD、HTDR、Cross Temp 至少保留导入、阶段观测和缺证据时的“未知/仅观测”表达；是否开放 ETA 必须以真实配对回放证据为准。
- **Bake**：累计条件换算（阿伦尼乌斯）与预设/固定时长两种模式，取样提醒与待办复用。
- **待办与同步**：个人待办、NAND 绑定待办、Bake 提醒；本日/本周/逾期/全部筛选；归档；30 分钟同步。
- **本地状态与恢复**：状态文件、备份、损坏恢复、单实例。
- **启动与交付**：BAT 双击启动、UTF-8 编码、路径含中文/空格、执行策略与下载标记提示。
- **可重复验收**：静态检查、核心逻辑测试、UI 冒烟和人工走查证据。

### 1.3 明确不在本期范围（除非用户另行确认）

- 把产品做成 Orca 插件、云端服务、多人协作或远程 Web 服务。
- 让所有 NAND 流程都支持完整 ETA；没有真实样本和配对证据的流程不能“猜一个 ETA”。
- 引入 Python、Node.js、第三方 DLL、CDN、在线字体或自制 EXE。
- 修改机台日志或测试 JSON。
- 在没有用户确认的情况下重写业务公式、改变数据结构或删除旧数据。
- 把 `docs/个人工作台首版实施计划_修订版.md` 中的全部增强项默认纳入本期。该修订版中的托盘、提前预警、双时间字段、疑似停滞、完成通知、增量读取等，当前代码中未发现对应实现，应作为**待确认需求池**，不能当作已完成或默认必做。

### 1.4 完成定义

项目达到“可交付”至少需要同时满足：

1. 从 `启动个人工作台.bat` 双击可启动；第二实例被阻止；关闭后无残留工作台进程。
2. 五个页面可切换，关键操作可用：总览、NAND 计时、Bake 取样、待办、设置。
3. 旧状态数据在迁移后可见；无数据丢失；主文件损坏时可从备份恢复。
4. PE Cycle 的合成样本和真实样本回放有实际证据；其他流程明确标注“仅观测/未知”，不伪造 ETA。
5. Bake 两种模式、非法输入、编辑回填、逾期提示有实际验收记录。
6. 同步只在“匹配 + 可信新进度 + 完整 ETA”时更新；其他情况保留原值并说明原因。
7. 所有源日志和 JSON 只读；测试使用隔离状态目录，不污染真实数据。
8. 静态检查、核心测试、UI 冒烟可重复执行，并保留命令输出、marker JSON、截图或日志等证据。
9. `docs/使用说明.md` 与实际入口、数据位置、快捷键和限制一致。
10. 架构决策有书面记录；未选路线不被暗中启用。

### 1.5 需求来源与优先级

| 来源 | 作用 | 本计划处理方式 |
| --- | --- | --- |
| 当前工作区代码 | 事实基线 | 最高优先级；以实际代码和当前未提交改动为准 |
| `docs/使用说明.md` | 当前用户操作说明 | 与代码互相校验；发现冲突必须记录 |
| `docs/个人工作台首版实施计划.md` | 首版范围 | 作为本期主范围 |
| `docs/个人工作台首版实施计划_修订版.md` | 增强需求 | 作为待确认需求池，不默认全部纳入 |
| `docs/界面结构重整实施计划.md` | WinForms 视觉/布局重构方案 | 作为 WinForms 候选方案；其“单文件、不新增 .ps1”约束与 Web 方案冲突，需决策 |
| `docs/界面现代化升级方案.md` | Web UI 方案 | 作为可选架构方案；不是已确认方向 |
| `app/ui/index.html` | 视觉原型 | 设计参考/候选前端；当前不是生产实现 |

---

## 2. 只读检查证据与现状

### 2.1 检查方法

本次检查包括：

- `git status --porcelain`、`git log -1`、`git diff --stat`、`git diff` 片段；
- 文件清单、文件大小、行数；
- `System.Management.Automation.Language.Parser::ParseFile` 静态语法检查；
- 文件 BOM/编码检查；
- `Select-String` 检索入口、API、测试钩子、托盘、迁移等关键字；
- 只读查看 `%LOCALAPPDATA%\PersonalWorkbench` 与项目 `data\` 的存在性和任务计数；
- 只读查看 PowerShell 版本、执行策略、LanguageMode、Edge/Chrome 是否存在。

未执行：完整 UI 启动、真实业务回放、NAND 真实样本计算、Bake 运行验收、同步运行验收、Web 宿主验收。下文会明确区分。

### 2.2 仓库与未提交改动

事实：

- HEAD 只有一次提交：`0248bab init: 个人工作台首版`（2026-12-04 01:01:13 +0800）。
- 工作区不干净，存在以下未提交改动/未跟踪内容：
  - `M .gitignore`：新增 `data/` 忽略规则（`.gitignore:29`）。
  - `M app/TaskStore.ps1`：状态目录默认值改为项目下 `data`（`app/TaskStore.ps1:1-9`）。
  - `M app/Workbench.ps1`：大范围重写；`git diff --stat` 显示该文件约 `391` 行新增、`770` 行删除；HEAD 版本约 1691 行，当前约 1311 行。
  - `R docs/个人工作台首版实施计划.md`、`R docs/个人工作台首版实施计划_修订版.md`：从仓库根目录移动到 `docs/`。
  - `RM docs/使用说明.md`：移动并修改。
  - `M 启动个人工作台.bat`：提示文字中的文档路径改为 `docs\使用说明.md`。
  - `?? app/ui/`：未跟踪的 HTML 原型。
  - `?? docs/界面现代化升级方案.md`、`?? docs/界面结构重整实施计划.md`：未跟踪的新文档。
- 因此：**不能把当前工作区当成“已提交的稳定基线”**。任何实现前都必须先保存当前改动的补丁或副本；禁止 `git reset --hard`、`git checkout -- .`、`git clean -fd` 等会丢失未提交内容的操作。

### 2.3 关键文件与代码现状

| 文件 | 现状证据 | 结论 |
| --- | --- | --- |
| `app/Workbench.ps1` | 约 1311 行；`param([int]$AutoCloseSeconds, [string]$MarkerPath)`（第 3 行）；加载 `NandParser`、`NandTiming`、`TaskStore`、`BakeTiming`、`SessionSync`（第 12 行）；五页构建在 1185-1190 行；主窗口在 1113 行以后；冒烟钩子在 1255-1300 行 | WinForms 候选实现，未运行验收 |
| `app/TaskStore.ps1` | 186 行；默认状态目录项目 `data`（第 6-9 行）；`schemaVersion = 1`（第 13 行）；`Load-WbState` 只读主文件/备份（第 65-79 行）；`Save-WbState` 临时文件 + `File.Replace`（第 81-96 行） | 状态层候选实现；迁移缺失 |
| `app/SessionSync.ps1` | 106 行；`Invoke-WbSyncScan`（第 5 行）；递归枚举 `session*.dat`（第 21 行）；按长度 + 修改时间缓存（第 29-34 行）；只对已绑定任务重算（第 57-104 行） | 同步候选实现；全量扫描，无增量 ByteOffset |
| `app/NandParser.ps1` | 约 25 KB；`New-WbPlan`（第 75 行）、`Read-WbSession`（第 142 行）、`Find-WbSessionPlanPath`（第 193 行）、`Get-WbSessionRecords`（第 464 行） | 解析候选实现；本次仅静态解析 |
| `app/NandTiming.ps1` | 约 26 KB；`Get-WbTiming`（第 85-416 行）输出 `Status`、`Complete`、`Eta`、`Unknown`、`Diagnostics` 等 | 计时候选实现；公式和真实回放未在本轮验证 |
| `app/BakeTiming.ps1` | 66 行；`Get-BakeStage`（第 45-55 行）、`Get-BakeDue`（第 17-19 行）、`ConvertTo-BakeDuration`（第 57-65 行） | Bake 计算候选实现 |
| `app/BakePresets.json` | 约 1 KB，8 项预设 | 预设数据存在 |
| `app/ui/index.html` | 105,329 字节，约 2540 行；`meta charset="UTF-8"`；无 BOM；无 `fetch`/`/api`；`state` 为内置演示数据（约 1686-1732 行） | 静态原型，不可作为生产前端 |
| `启动个人工作台.bat` | 第 7 行检查执行策略和 Zone.Identifier；第 11 行启动 `app\Workbench.ps1` | 当前入口仍是 WinForms |
| `app/WorkbenchWeb.ps1` | 文件不存在 | Web 后端未开始 |
| 测试目录/CI | 未发现 `tests/`、`test/`、`spec/`、`.github/` 等 | 无自动化测试工程 |

### 2.4 业务能力完成度矩阵

状态标签说明：

- **代码存在/静态可解析**：文件存在且本次 AST 解析无错误，但没有运行验收。
- **候选实现/未验收**：代码路径和 UI 入口存在，但没有实际执行证据。
- **原型/不可投产**：只能看视觉和交互，没有真实数据、接口或持久化。
- **缺失/未开始**：未发现对应实现。
- **文档声明/未验证**：文档声称完成，但没有可复核的测试产物。

| 能力 | 证据 | 状态 |
| --- | --- | --- |
| BAT 启动 | `启动个人工作台.bat:7,11` | 代码存在；未运行验证 |
| 单实例互斥 | `Workbench.ps1:1113-1123` | 代码存在；未运行验证 |
| WinForms 五页骨架 | `Workbench.ps1:1185-1190`、`Build-Overview/Build-Nand/Build-Bake/Build-Todo/Build-Settings` | 候选实现/未验收 |
| 总览 KPI 与列表 | `Workbench.ps1:208-245,322-336` | 候选实现/未验收 |
| 待办 CRUD、筛选、归档 | `Workbench.ps1:342-475`；`TaskStore.ps1:98-186` | 候选实现/未验收 |
| Bake 双模式、预设、换算 | `Workbench.ps1:477-576`；`BakeTiming.ps1` | 候选实现/未验收 |
| NAND 多 session 计算 | `Workbench.ps1:715-832` | 候选实现/未验收 |
| 续跑段追加 | `Workbench.ps1:833-917` | 候选实现/未验收 |
| ETA 转待办 | `Workbench.ps1:918-976` | 候选实现/未验收 |
| 设置与目录检查 | `Workbench.ps1:979-1015` | 候选实现/未验收 |
| 到期提醒 | `Workbench.ps1:1017-1029` | 候选实现；只有底部通知条，无托盘/提前预警 |
| 30 分钟同步 | `Workbench.ps1:1031-1110,1216-1218`；`SessionSync.ps1` | 候选实现/未验收 |
| 状态文件备份/恢复 | `TaskStore.ps1:65-96` | 候选实现；迁移与回滚未验收 |
| `app/ui` 真实前端 | 无 `fetch`/API；内置 `state` | 原型/不可投产 |
| Web 宿主/API | 无 `WorkbenchWeb.ps1`；HTML 无 API 调用 | 缺失/未开始 |
| 托盘、提前预警、双时间字段、疑似停滞、完成通知、增量读取 | `Select-String` 未发现对应实现；修订版文档有描述 | 未实现（待确认是否纳入） |
| 自动化测试/CI | 未发现测试工程；仅 `Workbench.ps1:1255-1300` 的冒烟钩子 | 缺失/未开始 |

### 2.5 `app/ui/index.html` 的具体现状

事实：

- 文件约 2540 行，单文件，内联 CSS/JS/SVG；未发现外部 CDN、在线字体或图片外链。
- `meta charset="UTF-8"`，文件本身无 BOM；直接打开浏览器时依赖 meta，若由本地服务提供则必须发送正确 `charset`。
- `state` 是页面内置演示数据：约 7 条待办、2 条 session（`index.html:1686-1732`），包含演示用 ETA、阶段、Bake 条件和绑定信息。
- 未发现 `fetch`、`XMLHttpRequest`、`/api/` 调用；页面操作只修改内存中的 `state`。
- 主题只持久化到 `localStorage`（约 1756、2526 行），待办/session/设置没有持久化。
- `triggerManualSync()` 只改页面文字和弹出 toast（约 2486-2493 行）；`saveSettingsAndCheck()` 同样只是模拟（约 2495-2498 行）；`copyStatePath()` 只是复制写死的 `data\state.json`（约 2500-2503 行）。
- 视觉上覆盖五页、KPI、NAND 阶段表、Bake 双模式、待办分区、弹窗、主题切换等，明显是“高保真原型/设计验证物”，不是接入真实数据的成品。

结论：`app/ui` 可以作为**视觉和交互参考**，但不能作为“已完成前端”计入完成度；在架构未确认前，不应让 WinForms 和它同时成为生产入口。

### 2.6 数据现状与兼容风险

事实：

- 旧默认目录 `C:\Users\windows10\AppData\Local\PersonalWorkbench` 存在：
  - `state.json`：`schemaVersion=1`，`tasks=0`；
  - `state.backup.json`：`schemaVersion=1`，`tasks=1`，该任务为 Bake 类型、未完成、未归档、无 binding。
- 新默认目录 `F:\个人工作台\data` 存在，但当前为空。
- 当前 `TaskStore.ps1:6-9` 只读取 `Get-WbStateDir` 返回的目录；默认是项目 `data`，环境变量 `PERSONAL_WORKBENCH_STATE_DIR` 可覆盖。
- 当前 `docs/使用说明.md:98-100` 已改成项目 `data\state.json`。
- 旧的 `docs/个人工作台首版实施计划.md:84` 和 `_修订版.md:102` 仍写 `%LOCALAPPDATA%\PersonalWorkbench\state.json`。
- `.gitignore:29` 忽略 `data/`。

风险：按当前代码静态推断，直接启动会读取空的 `data`，不会自动读取旧的 `%LOCALAPPDATA%` 状态；旧备份中的那 1 条 Bake 任务不会出现在新界面。由于本轮没有启动验证，这应作为**高优先级待验证风险**，而不是已确认的用户数据丢失。必须先确认“迁移、忽略还是双读”，再继续 UI。

### 2.7 文档之间的冲突

| 冲突点 | 证据 | 影响 |
| --- | --- | --- |
| 状态目录 | 旧计划写 `%LOCALAPPDATA%`（首版计划第 84 行、修订版第 102 行）；当前代码和 `docs/使用说明.md:98-100` 写项目 `data` | 用户可能看不到旧任务；升级/复制包可能覆盖 `data` |
| UI 架构 | `docs/界面结构重整实施计划.md:21-29` 明确“继续 WinForms、不新增 `.ps1`、单文件维护”；`docs/界面现代化升级方案.md:73-76` 要求新增 `WorkbenchWeb.ps1`、改 BAT 启 Edge/Chrome | 两条路线互斥或至少需要明确先后顺序；当前未决策 |
| 完成度声明 | `docs/界面现代化升级方案.md:5` 声称 WinForms“已完成布局重整并通过多分辨率边界验收”；`docs/界面结构重整实施计划.md:157-170` 描述测试方案，但未发现测试脚本或结果 | 不能把文档声明当作验收证据 |
| 测试状态 | `docs/个人工作台首版实施计划.md:91` 明确“当前只编写用例，尚未实现或执行” | 与“已完成”类表述冲突；应以实际证据为准 |
| 修订版增强项 | 修订版文档要求托盘、提前预警、双时间、停滞告警等；当前代码静态检索未发现 | 需求范围未确认，不能默认全部纳入 |
| Orca 的角色 | `docs/界面现代化升级方案.md:102-110` 提到 Orca 双 Agent 实施；未说明是产品运行时还是开发协调工具 | 本计划按“开发协调工具”解释，需用户确认 |

### 2.8 本次实际执行的检查结果

以下是本次只读检查的**实际结果**，不是产品验收结果：

- 6 个 PowerShell 业务/UI 脚本的 AST 解析错误数均为 `0`：
  `Workbench.ps1`、`TaskStore.ps1`、`SessionSync.ps1`、`NandParser.ps1`、`NandTiming.ps1`、`BakeTiming.ps1`。
- 6 个 `.ps1` 文件均为 UTF-8 with BOM；`app/ui/index.html` 无 BOM 但有 `meta charset="UTF-8"`；`启动个人工作台.bat` 无 BOM。
- 当前 PowerShell 为 `5.1.19041.6575`；`LanguageMode=FullLanguage`；`Get-ExecutionPolicy=Unrestricted`。
- 本机存在 `msedge.exe`（Program Files (x86)）和 `chrome.exe`（Program Files）。这只说明当前机器有浏览器，不保证目标机器有，也不等于 Web 路线已验收。
- 未发现测试目录、测试脚本、CI 配置；未执行任何 UI 启动、核心业务回放或 Web API 测试。

### 2.9 事实、假设与未验证事项

**事实（本次直接观察/执行）**

- 当前入口是 WinForms；`app/ui` 未被 BAT 加载。
- `app/ui` 没有 API 调用和任务持久化。
- `WorkbenchWeb.ps1` 不存在。
- 当前状态目录代码指向项目 `data`；旧目录存在但未被当前代码读取。
- 未提交改动包含大范围 `Workbench.ps1` 重写。
- 6 个 `.ps1` 静态解析通过。
- 未发现自动化测试工程。

**假设（需要确认）**

- 目标用户是单人、本地 Windows 使用，不需要多用户/远程服务。
- 目标机器有 Windows PowerShell 5.1 和 .NET Framework WinForms。
- `docs/个人工作台首版实施计划.md` 是本期主范围，修订版是增强需求池。
- `app/ui` 是设计原型，不是未完成的生产前端。
- 真实 NAND 样本路径在当前环境可能不可用；本轮未做真实回放。
- Orca 是开发协调工具，不是产品运行时依赖。
- 用户会明确授权哪些未提交改动保留、哪些丢弃；本计划不替用户决定。

**未验证**

- 双击 BAT 是否在当前/目标机器正常启动。
- 五页布局在 1024×768、125% DPI、1320×860 下是否无裁切。
- NAND 真实日志、续跑、ETA、同步是否与文档一致。
- Bake 预设、累计换算、编辑回填是否完全正确。
- 状态文件损坏恢复和旧数据迁移是否安全。
- `app/ui` 在真实数据下是否可维护、是否有浏览器兼容问题。
- `HttpListener` 在目标机器/权限/安全软件下是否可用。

---

## 3. WinForms 与 `app/ui` 前端的关系及待决架构选择

### 3.1 当前关系

```text
启动个人工作台.bat
  └─ powershell.exe -NoProfile -STA -File app\Workbench.ps1
       ├─ WinForms 五页 UI
       ├─ NandParser / NandTiming
       ├─ TaskStore
       ├─ BakeTiming / BakePresets.json
       └─ SessionSync

app/ui/index.html
  └─ 独立静态原型：内置演示 state、无后端、无 API、无持久化
       （当前未被 BAT 加载，也不被 Workbench.ps1 引用）
```

结论：两者目前**没有运行时关系**。`app/ui` 不是 WinForms 的 WebView，也不是本地服务的前端；它只是一个可单独打开的设计原型。

### 3.2 三种可选架构路线

#### 路线 A：WinForms 作为唯一生产界面

- 保留 `app/Workbench.ps1` 作为入口。
- `app/ui/index.html` 只作为设计参考或归档，不接入生产。
- 优先完成数据迁移、五页行为、自动化验收和文档。
- 优点：风险最低、与当前代码和零依赖约束一致、无浏览器/端口/令牌/进程生命周期问题。
- 缺点：视觉上限受 WinForms 限制；如果用户明确不能接受当前视觉，后续仍需 Web/WPF。
- 适用：优先保证“能用、稳定、可交付”，或目标机器浏览器/安全策略不确定。

#### 路线 B：WinForms 保留兜底，新增本地 Web 宿主 + `app/ui`

- 新增 `app/WorkbenchWeb.ps1`，用 `HttpListener` 仅监听 `127.0.0.1`。
- `app/ui/index.html` 从演示数据切换到真实 REST API。
- BAT 优先启动 Web + Edge/Chrome `--app`；失败时回退 `Workbench.ps1`。
- 优点：视觉和交互上限更高；保留 WinForms 兜底；同一套业务脚本可复用。
- 缺点：需要新增宿主、API、令牌、心跳、端口、进程清理、浏览器检测、前端状态管理和端到端测试；复杂度和回归面显著增加。
- 适用：用户确认视觉现代化是硬需求，且目标机器有 Edge/Chrome、允许本地回环监听。

#### 路线 C：Web 作为唯一生产界面，逐步退役 WinForms

- 在路线 B 稳定后，删除或冻结 WinForms 入口。
- 优点：长期只维护一套 UI。
- 缺点：当前没有 Web 后端和测试，直接退役 WinForms 会失去唯一可用兜底；不符合“先可用再美化”的稳健顺序。
- 适用：路线 B 已通过完整验收，且用户明确不再需要无浏览器兜底。

### 3.3 对比（定性，不做无依据工期估算）

| 维度 | A：WinForms | B：Web + WinForms 兜底 | C：仅 Web |
| --- | --- | --- | --- |
| 当前代码可复用 | 高 | 中高（业务脚本可复用，UI 重写） | 中 |
| 当前可交付风险 | 低 | 中高 | 高 |
| 视觉上限 | 中 | 高 | 高 |
| 新增运行时依赖 | 无 | 浏览器 + 本地 HTTP | 浏览器 + 本地 HTTP |
| 安全/进程复杂度 | 低 | 中高 | 中高 |
| 自动化测试难度 | 中（WinForms 冒烟 + marker） | 高（API + 浏览器 E2E） | 高 |
| 无浏览器环境 | 可用 | 可回退 WinForms | 不可用 |
| 与现有“零安装/零 CDN”约束 | 一致 | 可做到离线，但需新增宿主 | 可做到离线，但需新增宿主 |
| 适合作为第一期 | 是 | 否，建议作为决策门后的可选阶段 | 否 |

### 3.4 建议的决策门

建议把架构选择做成一个**显式门禁**，而不是在实现中默默切换：

- **Gate G1（M3 之后）**：WinForms 基线是否已通过核心验收？
  - 未通过：不启动 Web 迁移，先修业务/数据。
  - 通过：进入 G2。
- **Gate G2（用户决策）**：是否确认 Web 视觉现代化是本期必须交付？
  - 否：路线 A，`app/ui` 归档为设计参考。
  - 是：路线 B，先做宿主/API 契约，再改前端；WinForms 保留至少一个发布周期。
- **Gate G3（Web 验收后）**：是否退役 WinForms？
  - 只有 Web 端到端、启动兜底、数据兼容、无浏览器场景说明都通过，才讨论路线 C。

在 G2 未确认前，`app/ui` 不应被 BAT 引用，也不应被当作“已完成前端”写入验收。

### 3.5 为什么不建议现在直接开始 Web

- `WorkbenchWeb.ps1` 不存在，API 契约只在文档里，没有实现。
- `app/ui` 没有 `fetch`/API 调用，所有数据是内置 mock；接真实数据不是“小改”，而是完整的数据层、错误处理、加载态、并发和持久化适配。
- 当前业务层没有自动化回归基线；Web 重写会把业务缺陷和前端缺陷混在一起。
- 当前工作区还有未提交的大范围 WinForms 重写；同时开两条 UI 线会造成文件所有权冲突和合并风险。
- 目标机器的 Edge/Chrome、HttpListener 权限、安全软件策略尚未验证；不能把当前机器的存在性检查当作目标机保证。

---

## 4. 执行前必须确认的问题

### 4.1 必须确认（P0，未确认不应进入实现）

| ID | 问题 | 为什么必须先确认 | 建议默认（待用户拍板） |
| --- | --- | --- | --- |
| DEC-01 | 本期最终架构选 A、B 还是 C？ | 决定是否新增 Web 宿主、是否改 BAT、是否重写前端 | 先 A 收口，G2 再决定是否 B |
| DEC-02 | 状态目录最终放哪里？是否迁移旧 `%LOCALAPPDATA%`？ | 当前代码已改到 `data`，旧数据存在但不会被读取；这是用户可见的数据风险 | 双读 + 首次迁移确认 + 备份；或明确维持旧目录 |
| DEC-03 | 以哪份需求文档为准？首版计划、修订版、界面现代化方案分别是什么优先级？ | 修订版含大量未实现增强项，默认全做会失控 | 首版为主，修订版为需求池，界面方案为可选 |
| DEC-04 | 当前未提交的 `Workbench.ps1` 重写是“要保留的正式方向”还是“实验性改动”？ | 决定后续是在其上修，还是先回退/另起分支；不能用 reset 丢失用户工作 | 先原样保留并打补丁快照，再由用户确认 |
| DEC-05 | `app/ui/index.html` 是设计原型、待接生产的前端，还是仅演示？ | 决定是否投入 API/前端适配，避免把 mock 当成品 | 视为设计原型，暂不接入 |
| DEC-06 | 发布包是否包含 `data\`？升级/复制时如何处理用户状态？ | `.gitignore` 忽略 `data`，但用户可能直接复制整个文件夹；升级可能覆盖数据 | 发布包不带真实数据；升级前备份并显式迁移 |
| DEC-07 | 是否允许 Orca 代理创建分支/提交/合并？ | 当前工作区有未提交改动，误操作会丢失工作 | 本阶段只改工作区、不提交；由协调者统一授权 |
| DEC-08 | 目标机器的 PowerShell 策略、LanguageMode、浏览器情况是否与当前机器一致？ | 当前机器是 Unrestricted + FullLanguage + 有 Edge/Chrome；目标机未必 | 以目标机实测为准；启动前置检查保留 |

### 4.2 可后置确认（P1/P2）

- 是否需要修订版中的托盘、提前预警、双时间字段、疑似停滞、完成通知、增量读取。
- 是否需要 WBRD/SPRD/HTDR/Cross Temp 的完整 ETA，还是只保留观测。
- 是否有可用的真实 NAND 样本路径和配对 JSON；是否允许在测试中只读引用。
- 是否需要多语言、暗色主题、打印/导出、开机自启。
- 是否需要把 `app/ui` 纳入版本控制，还是仅作为临时设计文件。
- 是否接受在 `tests/` 下新增测试脚本和合成 fixture。
- 是否需要保留 `%LOCALAPPDATA%` 作为兼容读取路径，或只做一次性迁移。

### 4.3 其他合理解释（不要自行强定）

1. **`app/ui/index.html` 可能是“设计交接物”**：先由设计/评审确认视觉，再决定是否接生产；当前证据更支持“原型”，但没有用户确认。
2. **状态目录改动可能是“可携带部署”的有意设计**：把 `data` 跟项目一起复制，便于换机；但当前缺少迁移和升级覆盖保护，不能仅凭代码判断意图。
3. **`Workbench.ps1` 大改可能是“视觉重构 + 行为修正”的混合**：diff 不只是样式，还改了总览列、默认筛选、冒烟字段等；不能把它当成纯视觉改动。
4. **两份 UI 文档可能不是互斥，而是“先 WinForms、后 Web”的先后方案**：`界面结构重整` 先解决 WinForms 上限，`界面现代化` 再评估 Web；需要用户确认是否这个顺序。
5. **文档中的“已完成/已验收”可能指“代码写完”而非“用户验收通过”**：目前没有测试产物，不能按“已验收”对待。
6. **Orca 可能指具体 IDE 的协调机制，也可能只是泛化的多代理编排概念**：本计划只使用“协调者/执行者/验收者”语义，不依赖具体产品 API。

---

## 5. 分阶段路线、依赖与里程碑

### 5.1 总览

```text
M0 基线冻结
  ↓
DEC-01/02/03/04/05（用户决策）
  ↓
M1 数据与兼容层
  ↓
M2 WinForms 行为收口
  ↓
M3 自动化与 UI 验收
  ↓
G1/G2 架构决策门
  ├─ 路线 A：M5 交付（Web 归档）
  └─ 路线 B：M4 Web 宿主/API/前端 → M5 交付
```

原则：

- 每个里程碑以**证据门槛**结束，不以日期结束。
- 数据层先于 UI；测试基线先于 Web 重写；WinForms 先于可选 Web。
- 任何阶段都不允许代理擅自提交、重置或覆盖未提交改动。

### 5.2 Phase 0：基线冻结与证据化（只读为主）

**目标**：在任何代码修改前，确保当前工作区可恢复、可对比、可审计。

**任务**

- P0-01 基线快照：记录 `git status`、`git diff`、未跟踪文件清单、关键文件 SHA256；将补丁/副本保存到仓库外的证据目录（例如 `%TEMP%\wb-baseline-<timestamp>`），不修改仓库内容。
- P0-02 现状审计：按本文第 2 节复核文件、入口、数据、文档冲突；产出证据索引。
- P0-03 需求归属：把首版、修订版、界面方案、界面结构方案分别标注“本期/需求池/参考”。
- P0-04 验收矩阵：把本文第 9 节测试项映射到具体文件、fixture、执行命令和证据格式。
- P0-05 架构决策单：整理 DEC-01～DEC-08，等待用户确认。

**产物**

- 基线证据目录（仓库外）。
- `docs/` 内的决策记录（后续经用户批准再创建/修改）。
- 测试矩阵与 fixture 设计。

**退出条件（M0）**

- 当前未提交改动有可恢复副本。
- 用户对 DEC-01～DEC-05 至少给出明确答复。
- 没有人把“文档声称完成”当作验收通过。

**禁止**

- 不执行 `git reset --hard`、`git checkout -- .`、`git clean -fd`。
- 不删除 `app/ui`、不改 `TaskStore.ps1`、不改 BAT。
- 不读取/复制真实日志到仓库。

### 5.3 Phase 1：数据模型与旧数据兼容

**目标**：在 UI 继续改动前，把“数据在哪里、旧数据怎么办、坏了怎么恢复”定下来。

**候选任务**

- P1-01 状态目录策略实现（仅 `app/TaskStore.ps1`）：
  - 明确默认目录；
  - 若选择迁移：首次运行检测旧 `%LOCALAPPDATA%\PersonalWorkbench`，备份后导入；
  - 若新旧都存在：不自动合并，给出计数/时间戳并要求确认；
  - 保留 `PERSONAL_WORKBENCH_STATE_DIR` 测试覆盖；
  - 不改变现有任务字段语义。
- P1-02 状态 schema 兼容：
  - `schemaVersion` 升级策略；
  - 旧任务缺 `archived`、`autoSync`、`binding`、`bake`、`source` 等字段的默认值；
  - `NandEta` 缺 binding 时不要静默生成伪 ETA。
- P1-03 保存/恢复加固：
  - 主文件损坏 → 备份恢复；
  - 备份也损坏 → 不静默清空，给出明确错误；
  - 保存失败回滚；
  - 评估 `File.Replace` 失败分支是否会覆盖最后一份有效备份（`TaskStore.ps1:88-95`）。
- P1-04 迁移测试（仅 `tests/`）：旧目录、新目录、双目录、损坏、只读、权限失败、环境变量覆盖。
- P1-05 文档更新（仅 `docs/使用说明.md`）：数据位置、迁移步骤、备份/恢复、升级注意。

**依赖**：DEC-02、DEC-04。

**退出条件（M1）**

- 旧状态能被读取或明确提示导入，不出现“静默空列表”。
- 新旧同时存在时不自动覆盖。
- 主文件损坏可从备份恢复；备份损坏有明确提示。
- 迁移测试有实际输出；真实 `data`/旧目录未被测试污染。
- 文档与实际路径一致。

### 5.4 Phase 2：WinForms 行为收口

**目标**：在不改变已验证业务语义的前提下，让当前唯一生产入口可用、可验收。

**任务**

- P2-01 五页交互审计（只读）：逐页核对按钮、事件、空状态、错误提示、键盘快捷键。
- P2-02 Workbench UI 修复（仅 `app/Workbench.ps1`，单写者）：
  - 清理重构残留（例如 `Set-TodoFilter` 对 `$script:Ui.TodoFilter` 的引用；`Build-Todo` 并未设置该控件，当前是死路径，见 `Workbench.ps1:344`）；
  - 核对五页布局在最小窗口/125% DPI 下无裁切；
  - 总览、待办、NAND、Bake、设置的关键操作可用；
  - 错误只记录/提示，不弹系统调试框。
- P2-03 核心缺陷修复（按证据，仅对应文件）：只在测试或审计能复现时修改 `NandParser.ps1`、`NandTiming.ps1`、`SessionSync.ps1`、`BakeTiming.ps1`；不得借 UI 任务顺手改公式。
- P2-04 启动加固（仅 `启动个人工作台.bat`）：执行策略、Zone.Identifier、路径含中文/空格、错误码、文档路径。
- P2-05 行为验收（只读 + 测试）：按第 9 节执行并记录。

**依赖**：M1 完成；DEC-04 确认当前 Workbench 重写保留。

**退出条件（M2）**

- 五页可切换，关键按钮/表格/弹窗无异常。
- 新建、编辑、完成、归档、恢复、删除可用。
- NAND 多 session、续跑、ETA 转待办可用（以合成样本为准；真实样本另记）。
- Bake 双模式、非法输入、编辑回填可用。
- 设置保存/检查/目录不可达提示可用。
- `error.log` 无未处理异常；关闭后无残留进程。

### 5.5 Phase 3：自动化与 UI 验收基线

**目标**：把“能跑一次”变成“可重复验证”。

**任务**

- P3-01 静态检查脚本（`tests/`）：AST、BOM、HTML charset、BAT 入口、禁止外链、关键文件存在性。
- P3-02 核心逻辑测试（`tests/`）：NAND 合成 JSON/session、Bake 预设/换算、TaskStore 迁移/恢复、SessionSync 保留原值。
- P3-03 WinForms 冒烟（`tests/`）：隔离状态目录 + `-AutoCloseSeconds` + `-MarkerPath` + `WB_SMOKE`，断言 marker 字段。
- P3-04 人工 UI 走查：1024×768、1366×768 @125%、1320×860；五页截图和操作记录。
- P3-05 文档/验收报告：记录实际命令、输出、截图、失败项。

**依赖**：M2；测试 fixture 可在 M2 期间并行设计，但合并前必须通过。

**退出条件（M3）**

- 静态检查、核心测试、UI 冒烟可在隔离环境重复执行。
- 每个失败都有原因和复现步骤；未执行项明确标注“未执行”。
- 证据包含 marker JSON、命令输出、截图路径、版本/提交/补丁哈希。
- 没有任何“凭感觉通过”。

### 5.6 Phase 4：架构决策门与可选 Web 路线

**目标**：在 WinForms 基线通过后，决定是否进入 Web；若进入，按契约逐步落地。

**Gate G1**：M3 是否通过？未通过则不进入 Web。

**Gate G2**：用户是否确认 Web 为必须？否则路线 A，`app/ui` 归档。

**若路线 B，任务：**

- P4-01 API 契约冻结：`GET /api/state`、任务 CRUD、NAND calc、Bake calc、sync、settings、dialog、open-path、heartbeat；定义请求/响应、错误码、时间格式、空值语义。
- P4-02 宿主 `app/WorkbenchWeb.ps1`（仅该文件）：`HttpListener` 仅绑 `127.0.0.1`，随机端口/令牌，STA 对话框，进程生命周期，异常日志。
- P4-03 API 测试（`tests/`）：无令牌 401、有令牌 200、任务 CRUD、NAND/Bake、sync、设置、心跳退出。
- P4-04 前端适配（仅 `app/ui/index.html`）：移除内置 mock，接入 API，加载/错误/空状态，保留现有视觉。
- P4-05 启动与兜底（仅 BAT）：优先 Edge/Chrome，失败回退 WinForms；不产生僵尸进程。
- P4-06 端到端与安全验收：浏览器 E2E、关窗退出、端口冲突、令牌错误、目录不可达、二次启动。
- P4-07 文档：Web 模式、数据位置、故障回退。

**依赖**：M3、DEC-01、DEC-05、DEC-07、DEC-08。

**退出条件（M4，仅路线 B）**

- API 测试和浏览器 E2E 通过。
- 关闭浏览器后宿主退出；异常时回退 WinForms 可用。
- 数据和业务行为与 WinForms 基线一致；不修改源日志/JSON。
- 没有把 `app/ui` 的 mock 数据带入生产。

### 5.7 Phase 5：交付、文档与回滚演练

**目标**：让用户能复制、启动、迁移、恢复，并能回退。

**任务**

- P5-01 使用说明与故障排查：启动、数据位置、迁移、备份、快捷键、限制、无浏览器场景。
- P5-02 发布检查：文件清单、编码、无真实数据、无日志、无临时文件、无 secrets。
- P5-03 回滚演练：状态备份恢复、Web 回退 WinForms、单任务回退。
- P5-04 最终独立验收：Verifier 按验收矩阵复核，不接受实现者自证。

**退出条件（M5）**

- 用户按说明可从干净目录启动。
- 旧数据迁移/恢复可复现。
- 所有未通过项有明确记录，不隐藏在文档里。
- 回滚步骤经过实际演练。

### 5.8 阶段顺序与技术选择的理由

| 顺序/选择 | 理由 |
| --- | --- |
| 基线冻结先于编码 | 工作区有大量未提交改动；先有可恢复副本，才能安全比较和回滚 |
| 数据层先于 UI | 当前状态目录已改但无迁移；UI 继续改会把数据问题藏到交互后面 |
| WinForms 先于 Web | 它是当前唯一真实入口和兜底；先保证可用，再讨论视觉上限 |
| 测试基线先于 Web 重写 | 没有业务 oracle，Web 适配无法证明“等价”，只会把缺陷复制到新前端 |
| Web 作为显式决策门 | 目前只有原型，没有宿主/API；直接开工会把未确认方向当成既定事实 |
| 业务模块默认只读 | `NandParser`/`NandTiming` 等包含领域规则，当前没有完整回归；不能借 UI 任务顺手重写 |
| 单写者维护 `Workbench.ps1` | 该文件约 1311 行、大量事件闭包；并行编辑冲突成本高 |
| 不引入外部依赖 | 现有 BAT/PowerShell/WinForms 约束明确；新增 Node/Python/第三方包会破坏零安装承诺 |
| 不提供工期 | 没有历史 velocity 和完整测试数据；任何日期/人日都是无依据估算 |

---

## 6. 并行任务、文件写入边界与集成顺序

### 6.1 文件所有权矩阵

| 文件/目录 | 所有者 | 规则 |
| --- | --- | --- |
| `app/NandParser.ps1` | core-parser owner | 默认只读；只有带复现证据的核心任务可改 |
| `app/NandTiming.ps1` | core-timing owner | 默认只读；公式变更必须独立评审 + 回归 |
| `app/TaskStore.ps1` | data owner | 只允许数据/迁移任务修改；单写者 |
| `app/SessionSync.ps1` | sync owner | 只允许同步任务修改；单写者 |
| `app/BakeTiming.ps1` | bake owner | 只允许 Bake 计算任务修改 |
| `app/BakePresets.json` | bake owner | 预设变更需确认；不追溯改已保存提醒 |
| `app/Workbench.ps1` | winforms-ui owner | 单写者；所有 WinForms UI 改动串行 |
| `app/WorkbenchWeb.ps1` | web-host owner | 路线 B 才创建；仅该 owner 修改 |
| `app/ui/index.html` | web-ui owner | 路线 B 才接生产；WinForms 任务不得改 |
| `启动个人工作台.bat` | startup owner | 只允许启动/兜底任务修改 |
| `docs/使用说明.md` | docs owner | 行为确定后更新；不提前写“已完成” |
| `tests/` | test owner | 只放测试/fixture；不得改产品代码 |
| `data/` | 用户数据 | 不提交、不覆盖、不作为 fixture；测试用临时目录 |
| `.gitignore` | coordinator | 只做必要规则；不扩大忽略范围掩盖文件 |

### 6.2 可并行批次

**Batch 0（只读，完全可并行）**

- P0-01 基线快照
- P0-02 现状审计
- P0-03 需求归属
- P0-04 验收矩阵
- P0-05 决策单

**Batch 1（数据层，串行实现 + 并行验证）**

- P1-01/P1-02/P1-03 由同一 data owner 串行修改 `TaskStore.ps1`。
- P1-04 测试作者可并行写测试，但不得改 `TaskStore.ps1`。
- P1-05 文档在实现稳定后写。

**Batch 2（WinForms，单写者 + 并行只读审计）**

- P2-01 审计可并行（只读）。
- P2-02 `Workbench.ps1` 只能一个实现者写；其他代理只提交 diff 建议，不直接改。
- P2-03 核心修复按文件拆开，可与 UI 任务并行，但不得同时改同一文件。
- P2-04 BAT 可与 UI 并行，前提是入口参数不变。
- P2-05 验收在合并后执行。

**Batch 3（测试，多文件可并行）**

- P3-01 静态检查、P3-02 核心测试、P3-03 UI 冒烟、P3-04 人工走查可并行。
- 但 P3-03 依赖 P2 的可启动构建；可在 P2 后期开始编写，合并前必须重跑。

**Batch 4（Web，契约先行）**

- P4-01 契约冻结后，P4-02 宿主与 P4-04 前端可以并行。
- P4-03 API 测试在宿主可用后并行。
- P4-05 BAT 在宿主和兜底都可用后改。
- P4-06 最终 E2E 必须串行在集成后执行。

### 6.3 集成顺序

```text
1. 基线快照/决策
2. TaskStore + 迁移测试
3. 核心模块修复（仅必要时）+ 核心测试
4. Workbench.ps1（单写者）
5. BAT 启动
6. 文档
7. 全量回归
8. （可选）Web 契约 → 宿主 → 前端 → 启动兜底 → E2E
9. 交付验收
```

硬规则：

- 数据层未定，不合并 UI 数据绑定改动。
- `Workbench.ps1` 未合并，不更新使用说明的界面描述。
- Web 宿主/API 未通过，不改 BAT 默认入口。
- `app/ui` 未接真实 API，不把它写进“生产入口”。
- 文档最后写，内容以实际行为为准。

### 6.4 冲突处理

- 同一文件同一时间只允许一个写者；其他任务必须以 patch/建议形式提交。
- 冲突时协调者先判断是否同一语义；不允许“为了合并方便”随手改业务逻辑。
- 若发现越界修改（改了未授权文件），停止该任务，保留证据，回退该任务自己的改动，不碰其他代理的工作。
- 合并前检查 `git diff --name-only` 是否完全落在写范围内。
- 绝不在未提交工作区上执行破坏性 Git 命令。

---

## 7. 业务功能与旧数据兼容

### 7.1 不可破坏的业务契约

在没有新证据前，以下语义视为**稳定契约**：

- 源日志、测试 JSON 只读；不写回、不改时间戳。
- NAND 同 Die 才能合并；不同 Die 不得合并。
- 循环速率只取同 Die 实测检查点；没有证据时显示“未知/仅观测”，不猜。
- 续跑必须区分“继续原计划”和“新脚本段”；换脚本不能沿用旧目标扣减。
- 只有完整 ETA 才能创建/更新绑定待办；未知项不能伪造 ETA。
- 同步只有在“绑定匹配 + 新有效进度 + 可重算完整 ETA”时才更新；否则保留原值并写原因。
- Bake 预设按整数分钟触发；已保存提醒不被后续预设修改追溯改期。
- Bake 不绑定 session，日志同步不得改取样时间。
- 旧已完成事项默认视为已归档（`TaskStore.ps1:57-58`），不能静默删除。
- 手工修改绑定待办截止时间后，自动同步默认停用（当前 UI 的 `Save-Task` 行为）；是否保留该规则需测试确认。

### 7.2 状态模型（当前代码）

`app/TaskStore.ps1` 的 `schemaVersion = 1`，状态包含：

- `settings`：`logRoot`、`syncMinutes`、`lastSessionDir`、`lastJsonDir`。
- `tasks`：`id`、`title`、`due`、`kind`、`notes`、`done`、`completedAt`、`archived`、`archivedAt`、`created`、`binding`、`bake`、`autoSync`、`lastAutoUpdate`、`source`。
- `shown`：提醒去重记录。
- `lastSync`、`lastSyncOk`、`lastUpdated`、`syncMessages`。

任务类型：

- `Manual`：个人待办。
- `NandEta`：绑定 NAND 测试；`binding` 包含 Die、脚本、计划路径/哈希、segments、lastEventTime、eta、pending。
- `Bake`：Bake 提醒；`bake` 包含样品、放入时间、温度、条件、分钟、标签，累计模式还有 `stage`。

兼容规则：

- 旧任务缺字段时补默认值，但不得改变已有值。
- `NandEta` 缺 binding 时，当前代码会转成 `Manual`（`TaskStore.ps1:60`）。这是兼容行为，但需在迁移测试中明确，避免用户误以为绑定还在。
- 未知字段不应被丢弃；`ConvertTo-WbHashtable` 会保留对象属性，但保存时以当前结构序列化，需要测试确认。
- 时间用 `DateTimeOffset` 的 `o` 格式保存；读取用 InvariantCulture + RoundtripKind。不要改成无时区的本地字符串。

### 7.3 状态目录迁移方案（待确认）

当前事实是“代码已改到 `data`，但没有迁移”。可选方案：

#### 方案 D1：恢复旧目录为默认

- 默认仍为 `%LOCALAPPDATA%\PersonalWorkbench`。
- 优点：与旧计划/旧数据一致；脚本包升级不覆盖数据。
- 缺点：不符合当前 `docs/使用说明.md` 和 `.gitignore` 的新方向；可携带性弱。

#### 方案 D2：项目 `data` 为默认，一次性迁移

- 首次运行检测旧目录；若新目录无状态且旧目录有状态，提示/导入。
- 优点：符合当前代码和便携部署方向。
- 缺点：复制/升级整个项目时可能覆盖 `data`；必须加“发布包不带数据”和“升级前备份”规则。

#### 方案 D3：可配置状态目录 + 双读兼容（建议优先评估）

- 默认项目 `data`，但设置中允许改状态目录；启动时若默认目录为空且旧目录存在，提示导入。
- 或首次运行只读旧目录，显示“发现旧数据”，由用户确认后复制到新目录；不自动删除旧数据。
- 优点：兼顾便携和旧数据；可回滚。
- 缺点：实现和测试成本高于 D1/D2；需要明确“当前使用哪个目录”的 UI。

建议：**先确认用户想要“便携”还是“稳定升级”**。如果没有明确要求，D1 风险最低；如果确认要项目内 `data`，至少采用 D2 + 显式迁移/备份，不能保持当前“静默换目录”。

### 7.4 迁移验收用例

| ID | 场景 | 预期 |
| --- | --- | --- |
| DM-01 | 旧目录有状态，新 `data` 不存在 | 启动时发现旧数据；提示/导入；旧文件保留；导入后可看到任务 |
| DM-02 | 旧目录有状态，新 `data` 已存在且非空 | 不自动覆盖；显示两边任务数/时间；要求用户选择；先备份 |
| DM-03 | 只有新 `data` | 正常加载，不提示迁移 |
| DM-04 | 新主文件损坏，备份有效 | 自动恢复备份并提示；不静默空列表 |
| DM-05 | 新主文件和备份都损坏 | 明确错误；不覆盖原文件；允许用户手动恢复 |
| DM-06 | 旧任务缺 `archived`/`autoSync`/`source` | 补默认值；任务仍可见；不丢失标题/截止/备注 |
| DM-07 | 旧 `NandEta` 缺 binding | 明确转为 Manual 或提示；不能生成伪 ETA/伪绑定 |
| DM-08 | 状态目录只读/无权限 | 保存失败有提示；不丢内存数据；不覆盖旧文件 |
| DM-09 | `PERSONAL_WORKBENCH_STATE_DIR` 指向临时目录 | 测试完全隔离；不读写真实 `data`/旧目录 |
| DM-10 | 迁移后回滚 | 恢复旧目录副本即可回到迁移前；新目录不破坏旧目录 |

### 7.5 备份、恢复与回滚

- 迁移前必须备份旧目录和新目录（若存在）。
- 备份文件带时间戳；不要只保留一个覆盖式备份。
- 保存状态时保留上一份有效备份；主文件损坏可恢复。
- 若迁移失败：保持旧目录不变，删除/隔离新目录的半成品，报告错误。
- 若用户选择“从空开始”：也要保留旧目录，不删除；在文档中说明如何恢复。
- 发布包不带真实 `data`；用户复制整个文件夹时，升级前先备份。
- 任何代理不得用真实 `data` 做测试 fixture。

### 7.6 业务范围边界

- **本期必须**：首版计划中的 PE、Bake、待办、同步、设置、启动。
- **本期保留观测**：WBRD/SPRD/HTDR/Cross Temp 的导入和观测；没有证据不开放 ETA。
- **需求池**：修订版中的托盘、提前预警、双时间、停滞、完成通知、增量读取、拖拽、模板库、一键入炉等；逐项确认后再排期。
- **可选架构**：Web UI；只在 G2 通过后进入。
- **不做**：未确认的公式改写、全流程 ETA 承诺、云端/多人、外部依赖。

---

## 8. Windows、编码与启动约束

### 8.1 运行环境

- 目标：Windows + Windows PowerShell 5.1 + .NET Framework 自带的 WinForms。
- 当前机器实测：PowerShell `5.1.19041.6575`，`LanguageMode=FullLanguage`，执行策略 `Unrestricted`。
- 但目标机器可能不同：不能把当前机器的 `Unrestricted` 当作产品要求；BAT 仍要处理 `Restricted` 和 Zone.Identifier。
- 不要求管理员权限；不安装 Python/Node/第三方运行时；不编译 EXE。
- 不使用 `Add-Type -TypeDefinition` 动态编译 C# 作为界面基础；如确需，必须单独评审安全策略影响。
- 目标分辨率至少覆盖 1024×768 和 125% DPI；窗口尺寸按工作区自适应（当前代码 `Workbench.ps1:1125-1130`）。

### 8.2 编码

- `.ps1`：UTF-8 with BOM。当前 6 个脚本均符合；修改后必须保持，否则 Windows PowerShell 5.1 可能读错中文。
- `.bat`：当前无 BOM；错误提示使用 `chcp 65001`。修改时避免引入 BOM 导致 `@echo off` 前面出现乱码命令。
- `app/ui/index.html`：UTF-8，`meta charset="UTF-8"`；若由 HTTP 提供，响应头必须带 `charset=utf-8`。
- 路径含中文、空格、括号：BAT 用引号；PowerShell 用 `-LiteralPath`；不要拼接未转义路径。
- JSON 读写：UTF-8 无 BOM 写出；读取兼容 BOM；时间用 InvariantCulture。
- 不使用依赖系统代码页的字符串比较/编码转换。

### 8.3 启动

- BAT 通过 `%~dp0` 定位项目，使用系统 `powershell.exe`。
- 启动参数：`-NoProfile -STA -WindowStyle Hidden -File app\Workbench.ps1`（当前第 11 行）。
- 前置检查：执行策略、`app\*.ps1` 的 Zone.Identifier；不绕过策略。
- 单实例：`Local\PersonalWorkbench_<hash>` 互斥锁（`Workbench.ps1:1113-1123`）。
- 关闭：停止计时器、停止同步任务、释放互斥锁；不留下后台 PowerShell。
- 定时器：UI 2 秒、同步 30 分钟；同步禁止重叠（`Workbench.ps1:1205-1218`）。
- 错误：界面异常写 `error.log` 并提示，不弹系统调试框。

### 8.4 若选 Web 路线的附加约束

- `HttpListener` 只绑 `127.0.0.1`，不绑 `0.0.0.0`；随机端口；随机令牌。
- 所有 `/api/*` 请求校验 `X-Wb-Token`；拒绝无令牌/错误令牌。
- 不加载 CDN/在线字体；`app/ui` 单文件离线可用。
- Edge/Chrome 检测与 `--app` 启动；找不到浏览器时回退 WinForms。
- 独立浏览器 profile；关闭页面/心跳超时后宿主退出；异常退出有清理。
- 端口冲突、防火墙、安全软件、代理设置都要有错误提示和回退。
- 不把 Web 服务暴露到局域网；不记录令牌到日志。
- API 输入必须校验路径、类型、范围；文件对话框只能在 STA 线程调用。

### 8.5 禁止项

- 不修改/删除源日志、测试 JSON、用户 `data`。
- 不把真实数据、备份、日志提交到 Git。
- 不通过注册表/计划任务/服务绕过执行策略。
- 不引入需要管理员权限的安装步骤。
- 不在测试中伪造“通过”；未执行就写“未执行”。
- 不在未授权情况下提交、合并、重置或清理工作区。

---

## 9. 可重复的自动化与 UI 验收

### 9.1 测试分层

```text
L1 静态检查：文件存在、AST、BOM、HTML charset、BAT 入口、无外链
L2 核心逻辑：NandParser/NandTiming、BakeTiming、TaskStore、SessionSync
L3 UI 冒烟：隔离状态 + AutoCloseSeconds + MarkerPath + WB_SMOKE
L4 人工 UI：分辨率/DPI/交互/视觉/错误提示
L5（可选）Web API + 浏览器 E2E
```

### 9.2 静态检查

建议脚本：`tests/Invoke-StaticChecks.ps1`（未来创建）。

检查项：

- 6 个 `.ps1` 存在且 AST 解析错误为 0。
- `.ps1` 前 3 字节为 `EF BB BF`。
- `app/ui/index.html` 有 `<meta charset="UTF-8">`，且没有外部 `http(s)` 资源。
- `启动个人工作台.bat` 仍引用存在的入口；若 Web 路线，检查兜底分支。
- `app/WorkbenchWeb.ps1` 是否存在与路线一致（路线 A 不应存在生产引用；路线 B 必须存在）。
- `app/ui/index.html` 不含 `fetch`/API 调用时，不能声称“已接入真实数据”。
- `data/` 不被测试写入；测试使用 `PERSONAL_WORKBENCH_STATE_DIR`。

### 9.3 核心逻辑测试

建议 fixture：

- `tests/fixtures/nand/`：合成 JSON + `session*.dat`，覆盖：
  - 单 session PE 循环；
  - 多 session 独立计算；
  - 同 Die 续跑（继续原计划/新脚本段）；
  - cycle 归零/回退 → 待确认；
  - 未知单次阶段 → 无完整 ETA；
  - 末行残缺 → 忽略；
  - Block 不匹配 → 不生成 ETA。
- `tests/fixtures/bake/`：8 项预设、累计换算、跨日/跨周、非法输入。
- `tests/fixtures/state/`：旧 schema、缺字段、损坏主文件、有效备份、双目录。
- `tests/fixtures/sync/`：已绑定任务、未绑定任务、未变化、新进度、配置变更、目录不可达。

断言来源：现有文档中的 ND/TD/SY/BK/ST 用例可作为基线，但必须在测试中写出具体输入/输出；不能只引用文档标题。

### 9.4 WinForms UI 冒烟

当前脚本已有钩子：

- `-AutoCloseSeconds`：自动关闭（`Workbench.ps1:1248-1253`）。
- `-MarkerPath`：关闭时写 JSON（`Workbench.ps1:1230-1244`）。
- `WB_SMOKE`：格式 `页面|session路径;...|JSON路径|archive|click`（`Workbench.ps1:1255-1300`）。

建议执行方式（示例，实际路径用变量）：

```powershell
$env:PERSONAL_WORKBENCH_STATE_DIR = Join-Path $env:TEMP ('wb-smoke-' + [guid]::NewGuid())
$marker = Join-Path $env:TEMP 'wb-marker.json'
$env:WB_SMOKE = 'Overview|<session1>;<session2>|<plan.json>|archive'
$p = Start-Process powershell.exe -ArgumentList @(
  '-NoProfile','-STA','-File', (Join-Path $PWD 'app\Workbench.ps1'),
  '-AutoCloseSeconds','5','-MarkerPath',$marker
) -PassThru -Wait
$info = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json
```

断言至少包括：

- `Pages = 5`；`Page` 为请求页面。
- `SmokeError` 为空；`ErrorLog` 为空。
- `StateDir` 指向临时目录，不是真实 `data`。
- `NandResultCount`、`NandItems`、`NandResultDies`、`NandSelectionDies` 与 fixture 预期一致。
- `TodoRows`、`OvRows`、`OvBindRows` 与 fixture 预期一致。
- `ArchiveTest` 的初始/完成/归档/恢复计数符合预期。
- `ClickDone`/`ClickCell` 在 click 场景下符合预期。
- 进程退出码为 0，关闭后无残留 `Workbench.ps1` 进程。

注意：这些是**待执行**的验收设计，不是已通过结果。当前没有 `tests/` 脚本，不能声称已运行。

### 9.5 人工 UI 验收

至少覆盖：

| 场景 | 检查 |
| --- | --- |
| 启动 | 双击 BAT；无控制台窗口残留；第二实例提示；关闭后进程退出 |
| 分辨率 | 1024×768、1366×768 @125%、1320×860；无按钮/表格裁切 |
| 总览 | KPI 数字、优先处理、测试提醒、点击跳转、双击打开 |
| NAND | 多 session、选中联动、阶段表、诊断折叠、手填预估、重新计算 |
| 续跑 | 继续原计划/新脚本段、并排差异、绑定更新 |
| Bake | 双模式、预设、累计扣除、非法输入、编辑回填、非工作时段提示 |
| 待办 | 全部/本日/本周/逾期、搜索、完成、归档、恢复、删除确认 |
| 设置 | 目录选择、保存并检查、目录不可达、打开数据目录、复制路径 |
| 提醒 | 到期提示一次、关闭期间不弹、重开补报 |
| 数据 | 主文件损坏恢复、备份提示、迁移提示 |

证据：截图、操作步骤、期望/实际、错误日志。不能只写“看起来正常”。

### 9.6 Web 路线验收（仅路线 B）

- `GET /api/state` 返回任务/设置/预设/同步状态，字段与契约一致。
- 无令牌/错误令牌返回 401；只监听 127.0.0.1。
- 任务 CRUD、完成/归档/恢复、自动同步开关。
- `POST /api/nand/calc` 与 WinForms 对同一 fixture 结果一致。
- `POST /api/bake/calc` 与 `BakeTiming` 结果一致。
- `POST /api/sync/run` 只更新可信完整 ETA；未知保留原值。
- 文件/目录对话框在 STA 线程可用；路径含中文/空格。
- 心跳超时/页面关闭后宿主退出；端口冲突有提示；找不到 Edge/Chrome 回退 WinForms。
- 浏览器 E2E 覆盖五页和关键弹窗；截图 1060×680、1320×860，浅色/暗色（若主题保留）。

### 9.7 证据与报告规则

每项验收必须记录：

- 执行日期/操作者/任务 ID。
- 基线提交或补丁哈希。
- 命令、输入 fixture、环境（PowerShell 版本、状态目录、DPI）。
- 实际输出摘要/截图路径/marker JSON 路径。
- 通过/失败/阻塞；失败附复现步骤。
- 未执行项写“未执行”，不得写“通过”。

### 9.8 当前测试状态（重要）

- **已执行**：6 个 `.ps1` 的 AST 静态解析，结果 0 错误；BOM/编码检查；文件/数据只读检查。
- **未执行**：UI 启动、NAND 真实/合成计算、Bake 运行、同步运行、迁移、Web API、浏览器 E2E。
- 因此当前不能声称“功能已完成”或“验收通过”；只能说“代码存在且静态可解析”。

---

## 10. 风险、回滚与发布

### 10.1 风险表

| 风险 | 影响 | 触发信号 | 缓解 | 回滚 |
| --- | --- | --- | --- | --- |
| 未提交改动丢失 | 高 | 误执行 reset/checkout/clean | 先做补丁/副本；禁止破坏性 Git | 从基线副本恢复 |
| 旧数据静默不显示 | 高 | 新 `data` 为空、旧目录有任务 | 迁移/双读；启动提示 | 恢复旧目录/备份 |
| 迁移覆盖旧数据 | 高 | 新旧目录同时存在 | 不自动合并；先备份；显式确认 | 恢复迁移前备份 |
| 文档声称完成但未验收 | 高 | 无测试产物 | 以证据为准；未执行写未执行 | 不适用（纠正文档） |
| WinForms 重写回归 | 高 | 页面异常/布局裁切/事件崩溃 | 单写者；冒烟；截图；error.log | 回退该任务提交/补丁 |
| Web 路线失控 | 高 | 宿主/API 未测试就改 BAT | G1/G2 门禁；WinForms 兜底 | BAT 切回 WinForms |
| 业务公式被顺手改 | 高 | diff 触及核心模块 | 默认只读；独立任务 + 回归 | 回退核心文件改动 |
| 同步误改 ETA | 高 | 未知项/配置变更仍更新 | 只完整 ETA 更新；测试 | 恢复状态备份 |
| PowerShell 编码错误 | 中 | 中文乱码/解析失败 | UTF-8 BOM 检查；固定编码 | 恢复文件编码 |
| 启动被策略/标记拦截 | 中 | Restricted/Zone.Identifier | 前置检查；文档；不绕过 | 用户解除锁定/联系 IT |
| 浏览器/端口/安全软件 | 中 | Web 启动失败 | 检测 + 回退；不绑公网 | 切回 WinForms |
| 大日志/UNC 卡顿 | 中 | UI 等待、同步重叠 | 异步/禁止重叠；性能样本 | 取消扫描/保留原 ETA |
| 单实例/僵尸进程 | 中 | 第二实例/关闭残留 | 互斥锁；FormClosed 清理 | 手动结束进程并修复 |
| 范围蔓延到全 NAND 流程 | 中 | 无证据也承诺 ETA | 首版范围；证据门槛 | 回到观测模式 |
| 数据/隐私泄露 | 高 | `data` 被提交/打包 | `.gitignore`；发布检查 | 移除文件；轮换敏感信息 |

### 10.2 回滚策略

- **代码回滚**：按任务/阶段回退，不整体重置；保留其他代理和用户的未提交工作。
- **数据回滚**：迁移前备份旧/新目录；失败时恢复备份，删除半成品新目录；旧目录始终保留。
- **UI 回滚**：Web 失败时 BAT 切回 `Workbench.ps1`；WinForms 保留至少一个发布周期。
- **功能回滚**：用配置/开关隔离新路径；默认关闭，验收后开启。
- **文档回滚**：文档随行为回退，不保留“已完成”的错误声明。

### 10.3 发布检查

- 发布包不含 `data/`、`error.log`、真实日志、测试临时文件、secrets。
- 6 个 `.ps1` 为 UTF-8 BOM；HTML charset 正确；BAT 无 BOM。
- 入口、回退、数据位置、迁移说明一致。
- 静态/核心/UI 验收证据齐全。
- 用户数据备份步骤明确。
- 回滚步骤实际演练过。

---

## 11. Orca 派发包模板

### 11.1 通用模板

```markdown
# 任务包

- task_id: <唯一 ID，例如 P1-DATA-01>
- title: <简短标题>
- owner: <implementer / verifier / docs / coordinator>
- priority: <P0 / P1 / P2>
- depends_on: <任务 ID 列表>
- objective: <一句话目标，可验证>
- context: <为什么做；引用文档/代码路径>
- inputs:
  - <文件/样例/接口/决策 ID>
- read_only:
  - <允许读取但不能修改的路径>
- write_scope:
  - <只允许修改的文件/目录>
- forbidden:
  - <明确禁止的文件/操作>
- constraints:
  - <编码/Windows/零依赖/数据安全/不提交等>
- deliverables:
  - <代码/测试/文档/证据>
- acceptance:
  - command: <可复现命令>
    expected: <可观察结果>
  - manual: <人工检查项>
- evidence:
  - <marker JSON/截图/日志/哈希/命令输出>
- report:
  - <按汇报模板填写>
- stop_conditions:
  - <发现越界/数据风险/基线不明时停止并报告>
```

### 11.2 示例：数据迁移任务

```markdown
# 任务包

- task_id: P1-DATA-01
- title: 状态目录兼容与旧数据迁移
- owner: implementer-data
- priority: P0
- depends_on: [P0-01, DEC-02, DEC-04]
- objective: 在不丢失旧数据的前提下，明确并实现状态目录策略。
- context: 当前 TaskStore 默认项目 data；旧 LOCALAPPDATA 状态存在但不会被读取。
- inputs:
  - app/TaskStore.ps1
  - docs/使用说明.md
  - DEC-02 决策记录
  - tests/fixtures/state/（待创建）
- read_only:
  - app/Workbench.ps1
  - app/Nand*.ps1
  - 真实 data/ 与 %LOCALAPPDATA%/PersonalWorkbench
- write_scope:
  - app/TaskStore.ps1
  - tests/（仅新增迁移测试）
- forbidden:
  - 修改真实用户数据
  - 修改 Workbench.ps1
  - git reset/checkout/clean
  - 提交/合并
- constraints:
  - 保持 schemaVersion 兼容
  - UTF-8 BOM
  - 测试使用 PERSONAL_WORKBENCH_STATE_DIR
- deliverables:
  - 迁移/双读实现
  - DM-01..DM-10 测试
  - 迁移说明
- acceptance:
  - command: powershell -NoProfile -File tests/Invoke-StateMigrationTests.ps1
    expected: 全部通过；真实 data 未变化
  - manual: 旧状态可导入；双目录不覆盖；损坏可恢复
- evidence:
  - 测试输出
  - 迁移前后文件哈希
  - 临时目录路径
- report:
  - 按 11.4 模板
- stop_conditions:
  - 发现旧状态包含无法识别的结构
  - 需要改变现有任务字段语义
  - 测试会触碰真实数据
```

### 11.3 协调者合并检查表

- [ ] 任务 ID、所有者、依赖与实际一致。
- [ ] `git diff --name-only` 完全落在 `write_scope` 内。
- [ ] 没有修改 `data/`、真实日志、真实 JSON、用户旧状态。
- [ ] 没有越界修改核心业务文件。
- [ ] `.ps1` 仍为 UTF-8 BOM；HTML charset 正确。
- [ ] 静态检查通过；核心/UI 测试在合并后的树上重跑。
- [ ] 证据可复现，未执行项明确标注。
- [ ] 文档与实际行为一致。
- [ ] 记录基线/合并哈希和回滚方式。
- [ ] 独立 Verifier 复核，不由实现者自证。

### 11.4 汇报模板

```markdown
任务：<task_id / title>
状态：完成 / 部分完成 / 阻塞
基线：<commit 或 patch 哈希>
修改文件：<列表；声明未修改其他文件>
执行命令：<命令 + 关键输出>
验收结果：<通过/失败/未执行；逐项对应 acceptance>
证据路径：<marker/截图/日志/测试输出>
偏差与风险：<与任务包的差异；未决问题>
待确认：<需要用户/协调者决定的事项>
建议下一步：<一个明确动作>
```

汇报规则：

- 不写“应该可以”“看起来正常”；写实际观察。
- 失败必须附复现步骤和最小输入。
- 如果发现其他合理解释或架构冲突，写入“待确认”，不要自行拍板。
- 如果任务触碰数据风险，立即停止并报告。

---

## 12. 下一步建议

1. **用户先回答 DEC-01～DEC-05**，尤其是：
   - 本期是否只做 WinForms；
   - 状态目录用旧位置、项目 `data`，还是可配置 + 迁移；
   - 当前未提交的 `Workbench.ps1` 是否保留；
   - `app/ui` 是原型还是待接生产；
   - 首版/修订版/界面方案的主次。
2. **协调者执行 P0 基线快照**：保存当前 diff/未跟踪文件副本，记录哈希；不做任何破坏性 Git 操作。
3. **优先派发 P1-DATA-01**：先解决旧数据与新 `data` 的关系；在数据层未定前，不继续扩大 UI 改动。
4. **并行派发只读审计**：五页交互审计、需求归属、验收矩阵、文档冲突清单；这些任务不写产品代码。
5. **M2 后再建立测试基线**：不要等 Web 开始才写测试；WinForms 的 marker/隔离状态是最小可行 oracle。
6. **G2 未确认前不创建 `WorkbenchWeb.ps1`、不改 BAT 默认入口**；`app/ui` 保持原型状态。
7. **每个阶段结束由独立 Verifier 验收**；协调者只合并有证据的任务。

---

## 13. 待确认事项汇总

| ID | 待确认 | 当前证据/影响 | 建议 |
| --- | --- | --- | --- |
| Q1 | 最终架构 A/B/C？ | 当前只有 WinForms 生产入口；Web 无宿主/API | 先 A，G2 再定 B |
| Q2 | 状态目录最终方案？ | 代码已改 `data`；旧 `%LOCALAPPDATA%` 有数据但未读 | 先迁移/双读，不能静默换目录 |
| Q3 | 当前未提交 `Workbench.ps1` 是否保留？ | 大范围重写；无测试证据 | 先快照，再由用户确认 |
| Q4 | `app/ui` 的定位？ | 无 API、无持久化、内置 mock | 视为原型；暂不接生产 |
| Q5 | 哪份需求文档为准？ | 首版/修订版/界面方案范围不同 | 首版为主，修订版为需求池 |
| Q6 | 修订版增强项是否本期做？ | 代码未发现托盘/预警/双时间/停滞等 | 逐项确认，不默认全做 |
| Q7 | 发布包是否带 `data`？ | `.gitignore` 忽略 `data`；用户可能复制整个文件夹 | 不带真实数据；升级先备份 |
| Q8 | Orca 是否允许提交/合并？ | 当前工作区脏；误操作风险高 | 本阶段不提交，由协调者授权 |
| Q9 | 目标机 PowerShell/浏览器环境？ | 当前机器 Unrestricted/FullLanguage/有 Edge+Chrome | 目标机实测；保留回退 |
| Q10 | 真实 NAND 样本是否可用？ | 本轮未回放；文档引用外部路径 | 只读引用；不可用则合成样本 + 标注未验证 |

---

## 附录 A：证据索引（本次只读检查）

| 证据 | 位置/命令 | 观察 |
| --- | --- | --- |
| 提交基线 | `git log -1` | `0248bab init: 个人工作台首版` |
| 工作区状态 | `git status --porcelain` | 多个 M/R/RM/??，未提交 |
| 改动规模 | `git diff --stat` | `Workbench.ps1` 约 +391/-770；`TaskStore.ps1` +4/-2；BAT +2/-2 |
| 当前行数 | `(Get-Content app\Workbench.ps1).Count` | 1311 |
| HEAD 行数 | `git show HEAD:app/Workbench.ps1` | 约 1691 |
| 入口 | `启动个人工作台.bat:11` | 启动 `app\Workbench.ps1` |
| 状态目录 | `app/TaskStore.ps1:6-9` | 默认项目 `data`，env 可覆盖 |
| 旧数据 | `Test-Path $env:LOCALAPPDATA\PersonalWorkbench` | 存在；state 0 任务，backup 1 个 Bake 任务 |
| 新数据 | `Test-Path .\data` | 存在但为空 |
| `.gitignore` | `.gitignore:29` | `data/` |
| 静态解析 | `Parser::ParseFile` 6 个脚本 | 0 错误 |
| BOM | 读取前 3 字节 | 6 个 `.ps1` 均为 UTF-8 BOM；HTML/BAT 无 BOM |
| HTML 原型 | `app/ui/index.html:1686-1732` | 内置 7 条待办、2 个 session 的 mock state |
| 无 API | `Select-String -Pattern 'fetch\(|/api/' app/ui/index.html` | 0 匹配 |
| 模拟同步 | `app/ui/index.html:2486-2503` | 只改文字/toast，无真实调用 |
| Web 宿主 | `Test-Path app\WorkbenchWeb.ps1` | 不存在 |
| 测试工程 | 递归查找 test/spec/CI | 未发现 |
| 环境 | `$PSVersionTable`、`Get-ExecutionPolicy`、`LanguageMode` | 5.1 / Unrestricted / FullLanguage |
| 浏览器 | 检查 Edge/Chrome 路径 | 当前机器均存在（不代表目标机） |

## 附录 B：现有文档与代码的对应关系

| 文档 | 内容 | 与当前代码的关系 |
| --- | --- | --- |
| `docs/使用说明.md` | 五页操作、NAND、Bake、待办、数据位置 | 与当前 WinForms 五页和数据 `data` 方向一致；需运行验证 |
| `docs/个人工作台首版实施计划.md` | 首版范围、技术选型、验收用例 | 当前实现的主要需求来源；其中旧数据路径与当前代码冲突 |
| `docs/个人工作台首版实施计划_修订版.md` | 托盘、预警、双时间、停滞等增强 | 多数未在当前代码中发现，应作为需求池 |
| `docs/界面结构重整实施计划.md` | WinForms 单文件视觉/布局重构 | 当前 `Workbench.ps1` 有对应风格痕迹；未验收 |
| `docs/界面现代化升级方案.md` | Web UI、HttpListener、Edge `--app` | `WorkbenchWeb.ps1` 不存在；`app/ui` 是原型；属于可选路线 B |
| `app/ui/index.html` | 高保真视觉/交互原型 | 不是生产前端；无 API/持久化 |

---

## 附录 C：Orca 全项目任务图（建议）

```text
P0-01 基线快照 ─┐
P0-02 现状审计 ─┼─→ DEC 决策 ─→ P1-DATA-01 ─→ P1-DATA-02 测试
P0-03 需求归属 ─┤                     │
P0-04 验收矩阵 ─┘                     ↓
                                P2-01 UI 审计（只读）
                                     ↓
                                P2-02 Workbench 修复（单写者）
                                     ↓
                                P2-03 核心修复（按证据，分文件）
                                     ↓
                                P3-01 静态检查
                                P3-02 核心测试
                                P3-03 UI 冒烟
                                P3-04 人工走查
                                     ↓
                                G1/G2 架构门
                                  ├─ A → P5 文档/交付
                                  └─ B → P4-01 契约 → P4-02 宿主/API
                                                     → P4-03 API 测试
                                                     → P4-04 前端适配
                                                     → P4-05 BAT 兜底
                                                     → P4-06 E2E → P5
```

说明：该图是任务依赖，不是时间计划；实际并行度由协调者按文件所有权和证据门槛控制。
