# WorkbenchWpf.ps1 逐页拆分重构方案

针对问题：`app/WorkbenchWpf.ps1` 单文件 5086 行、231 个函数，除 Usage 外六个页面（Overview/Todo/Dppm/Bake/Nand/Settings）的初始化、事件绑定与业务更新全部内联在入口脚本中，与外壳基础设施、同步编排、通知与启动管线混杂，跨页 `$script:` 状态互访无边界，文件成为所有页面功能迭代的唯一热点。

本方案基于对当前代码的逐函数核对（所有行号以当前 5086 行版本为准），给出可直接执行、逐页可回滚、外部行为不变的拆分路径。

---

# 1. 问题

## 1.1 拆分模式已建立但未跟进，架构演进不均衡

项目内部其实已经有成熟的按页拆分路径，只是走到了一半：

- XAML 已按页拆分：6 个独立 XAML 位于 `app/wpf/Page*.xaml`，由 `Ensure-PageLoaded`（4408 行起）按需装载并提取控件到 `$script:Ui`。
- 懒加载钩子已完整：`Ensure-PageLoaded` 的白名单为 `@('Nand', 'Bake', 'Todo', 'Settings', 'Dppm', 'Usage')`，加载顺序为「按页依赖模块 → （仅 Usage）dot-source 支持脚本 → 装载 XAML 并提取控件 → 置 `$script:PagesLoaded[$PageName] = $true` → 调对应 `Initialize-*`」。
- 共享作用域脚本已有多个稳定范例：`app/wpf` 下已有 `UsageSupport.ps1`（Usage 页接入层，25 个 `script:` 前缀函数，由 `Ensure-PageLoaded` 按需 dot-source）、`TestSupport.ps1`（测试/截图路径条件 dot-source）、`NotifySupport.ps1`（`Initialize-Notifications` 内 dot-source，154-171 行）、`TraeSync.ps1` 等。它们都不建模块隔离，直接 dot-source 与主脚本共享 `$script:` 作用域，函数统一以 `script:` 前缀定义。（注：`UsagePresentation.ps1` 由 `UsageSupport.ps1` 用 `New-Module` 包装加载，属于另一种机制，本次不照搬。）

但 `Ensure-PageLoaded` 的模块加载分支里只有 Usage 一个 dot-source 接入层分支：Nand/Bake/Dppm 只按需加载了后端计算模块（`NandParser`、`NandTiming`、`BakeTiming`、`DppmCore`），Todo/Settings 连依赖模块分支都没有，六页接入层继续全部写在主脚本里。同一仓库两种做法并存，后续新需求（例如 Dppm 页）自然继续往主脚本堆，拆分模式半途而废。

## 1.2 单文件承载六页接入层，迭代热点高度集中

经逐函数核对，六页接入层并不只在上游指出的 689-3991 区段，而是散布在多个区段（例如 `Initialize-Nand` 在 4705 行之前的 4537 行附近、`Initialize-Todo` 在 4705 行，都在 `Ensure-PageLoaded` 之后）：

| 页面 | 主要接入层函数群 | 当前大致行段（按函数定义行号） |
| --- | --- | --- |
| Overview（常驻首页） | `Update-OverviewSectionCollapse`、`New-OverviewRow`、`Update-Overview` | 742-772、1035-1117 |
| Todo | 任务操作与撤销（约 773-1034）、筛选与 Todo 更新群（1118-1298）、任务弹窗（1532-1816）、`Initialize-Todo`（4705-4776） | 分散在 4 个区段 |
| Dppm | 34 个函数：`Update-Dppm*` 系列、行/单元格编辑、汇总、Excel 读写、`Initialize-Dppm` | 1817-2398（含 Initialize 在 2305 附近） |
| Bake | `Set-BakeMode`（2389）、`Update-Bake`（2399-2458）、`Load-Bake`（2460-2492）、`Save-BakeReminder`（2493-2518）、`Initialize-Bake`（2519-2642） | 2389-2642 |
| Nand | 计时输入/结果视图/重算、文件夹扫描、`Initialize-Nand`（约 4537 起）等；另有绑定键辅助在 383-394 附近 | 383-394、2643-3430、4521-4704 |
| Settings | 数据源编辑器、同步周期、RDP 导出/命令、根目录编辑器、`Update-Settings`、`Save-SettingsRoot`、`Save-SettingsPlanRoot`、`Initialize-Settings`（3842） | 3431-3990 |

（口径说明：表中为页面接入层——初始化、事件绑定与页面刷新逻辑，不含外壳主题/导航/状态栏、同步编排与启动管线；行段为近似区间，函数归属以 3.2 的判定规则为准。）

直接后果：

- 位置不表达归属。`Initialize-Nand` 与 `Initialize-Todo` 在 4500-4776 行，而它们对应的页面逻辑主体在 2643-3430、1118-1298 行，同一页代码被 `Ensure-PageLoaded` 截成两段。
- 热点高度集中。任何一页的小改动都要在这份 5086 行文件里定位、评审、合并；多页并行迭代时冲突与回滚成本同步放大，且文件会随每个页面需求继续线性膨胀。

## 1.3 跨页状态与交叉调用混杂，改动牵连他页

六页与外壳共享同一个 `$script:` 作用域（`$script:State`、`$script:Nand`、`$script:Bake`、`$script:Ui`、`$script:UiDirty` 等），页面之间没有代码边界。已核实的典型交叉点：

- `Bind-EtaTask`（3079-3139 一带）：一个函数同时读 Nand 计时结果、写 Todo 任务表 `$script:State.tasks` 并落盘、调 `Update-NandBindActions` 刷新 Nand 按钮、调 `Request-TaskUiRefresh` 标脏 Overview/Todo，最后调 `Show-BoundTodo $saved[0]` 跳到 Todo 并定位。Nand 与 Todo 的实现细节在这里直接交织。
- `Load-Bake` 跨页调用：被 Todo 网格双击/右键（1360、4724 行附近）、任务打开流程（1768 行）、Todo 页按钮（4721-4726 行）直接调用。
- `Set-TodoFilter` 多源调用：调用方分布在 shell KPI 卡（4458 行）、提醒横幅（4479 行）、Bake 保存提醒（2512 行）、任务保存 `Save-Task`（1782 行）以及 `Show-BoundTodo` 等位置。
- 窗口关闭与托盘回调跨生命周期：`Add_Closed`（约 4996-5016 行）直接调用 `Stop-NandFolderScan`、`Stop-NandJobs`；托盘通知初始化（154-171 行）在启动期就把 `${function:Confirm-NandCompletion}`（定义在 178 行）作为函数引用传给 `NotifySupport`。

这些耦合本身在共享作用域下都能跑，但正是"页面接入层一旦搬走就必须先想清楚调用时序"的地方，也是评审时"改 A 页怕牵连 B 页"的根源。

---

# 2. 收益

## 2.1 主脚本显著瘦身，评审与回滚粒度变细

按 3.3 的一期迁移范围（五个懒加载页 Todo/Dppm/Bake/Nand/Settings）估算，迁出接入层代码合计约 2300 行、约 86 个函数：

- 主脚本从 5086 行降至约 2800 行，函数从 231 个降至约 145 个（估算口径：迁出行数按 1.2 区段减去留在主脚本的门面与协调函数计算，另加约 15 行注册代码； Overview 可选迁移再减约 110 行）。
- 若二期再把任务操作与任务弹窗抽为启动期加载的 `TaskUiSupport.ps1`（约 600-690 行），主脚本可进一步降到约 2100 行。
- 每个页面的改动落到独立文件，按"一页一提交"推进时，评审只看单页 diff，出问题可按页独立回滚，不必在巨型文件中摘 hunk。

## 2.2 页面边界显性化，跨页影响面一眼可查

- 每页接入层有唯一归宿文件 `Page*Support.ps1`，`Initialize-*`、`Update-*`、事件绑定集中一处；不再出现"初始化在 4537 行、更新在 2800 行"的断裂。
- 跨页依赖被规则收敛到两类显式位置：门面入口（保留主脚本、自带 `Ensure-PageLoaded`）与绑定协调簇（`Bind-EtaTask` 等，保留主脚本）。排查"改 Nand 会不会影响 Todo"时，看门面 + 协调簇即可，不用全文猜调用链。

## 2.3 完全复用既有模式，不引入新机制

- 沿用 `UsageSupport.ps1` / `TestSupport.ps1` 已验证的「`script:` 前缀函数 + dot-source 共享 `$script:` 作用域」模式：不引入事件总线、不改模块边界、不改函数名、不改任何调用点参数。
- 拆分后函数体逐字搬移（仅函数定义加 `script:` 前缀），外部行为不变；测试体系（`tests/wpf`）无需为适应新接口而改写。

## 2.4 懒加载收益扩展到接入层，新页面有唯一模板

- 五个懒加载页的初始化与事件绑定函数不再在启动时解析执行，减少启动期要定义的函数数量，冷启动脚本体积也随之下降。
- 新页面接入方式固化为唯一模板：`Page*.xaml` + `Page*Support.ps1` + `Ensure-PageLoaded` 注册一项，与仓库既有 XAML 按页拆分对齐，消除"有的页进主脚本、有的页进 Support"的双轨制。

---

# 3. 方案

## 3.1 总体结构与模块边界

总体思路：沿 `Ensure-PageLoaded` 按页钩子，参照 `UsageSupport.ps1` 模式，把五页懒加载接入层（外加可选的 Overview）抽为 `app/wpf/Page*Support.ps1`；门面函数、跨页绑定协调簇、刷新中枢、同步编排、通知与启动管线显式留在主脚本。

拆分前（现状）：

```mermaid
flowchart TB
    subgraph main["WorkbenchWpf.ps1 5086 行"]
        shell["外壳 主题 导航 状态栏 通知 启动管线"]
        sync["同步编排 Complete-SyncScan"]
        pages["六页接入层内联 初始化 事件绑定 刷新"]
    end
    xaml["Page*.xaml 已拆分"]
    back["后端模块 TaskStore NandParser BakeTiming DppmCore"]
    usage["UsageSupport.ps1 已按页 dot-source"]
    main --> xaml
    main --> back
    main --> usage
```

拆分后（目标）：

```mermaid
flowchart TB
    subgraph main["WorkbenchWpf.ps1 约 2800 行 外壳与协调层"]
        shell["外壳 主题 导航 状态栏 通知 启动管线"]
        coord["协调层 门面函数 绑定簇 任务操作与弹窗 刷新中枢"]
        sync["同步编排 Complete-SyncScan"]
        loader["Ensure-PageLoaded 注册各页 Support"]
    end
    pset["PageSettingsSupport.ps1"]
    pbk["PageBakeSupport.ps1"]
    pdp["PageDppmSupport.ps1"]
    pnd["PageNandSupport.ps1"]
    ptd["PageTodoSupport.ps1"]
    xaml["Page*.xaml 已拆分"]
    back["后端模块 TaskStore NandParser BakeTiming DppmCore"]
    usage["UsageSupport.ps1 既有"]
    loader --> pset
    loader --> pbk
    loader --> pdp
    loader --> pnd
    loader --> ptd
    loader --> usage
    main --> xaml
    main --> back
    style pset fill:#c8e6c9
    style pbk fill:#c8e6c9
    style pdp fill:#c8e6c9
    style pnd fill:#c8e6c9
    style ptd fill:#c8e6c9
```

两张图对比可见：XAML、后端计算模块、`UsageSupport.ps1` 的位置完全不动；变化只是把原先内联在 `WorkbenchWpf.ps1` 里的五页接入层（绿色节点）搬到独立脚本，并在 `Ensure-PageLoaded` 中各加一行 dot-source；外壳、协调层与同步编排仍在主脚本中承接原有跨页调用。

## 3.2 页面接入层规范与函数归属判定规则

规范四条（与 `UsageSupport.ps1` 一致）：

1. 文件位置与命名：`app/wpf/Page{页面名}Support.ps1`，与 `Page{页面名}.xaml` 对应，如 `PageSettingsSupport.ps1`、`PageTodoSupport.ps1`。
2. 函数前缀：文件内所有函数用 `function script:函数名` 定义（沿用主脚本同名函数名），通过 `. (Join-Path $script:WpfDir 'PageXxxSupport.ps1')` dot-source 后函数落到脚本作用域，主脚本原调用点零改动。
3. 编码：含中文注释的 `.ps1` 必须是 UTF-8 with BOM（工作台 PS 5.1 硬约束，`tests/wpf/encoding-lint.ps1` 强制检查）。文件头用一行注释写明"XX 页接入层；与 UsageSupport.ps1 相同，dot-source 后共享主脚本作用域"。
4. 逻辑零改动：函数体逐字搬移，不改 `$script:` 变量名、不改事件绑定代码、不改守卫条件。如确需让某个主脚本调用点先加载页面，用显式 `Ensure-PageLoaded '<页>'`，不新增静默吞错的 try/catch。

归属判定规则（按优先级从上到下匹配，每个函数只归一处）：

| 优先级 | 判定条件 | 归宿 | 已核实的例子 |
| --- | --- | --- | --- |
| 1 | 函数首行带 `Ensure-PageLoaded`（门面入口，页面未加载也会被外部直接调用） | 主脚本门面 | `Set-TodoFilter`（1119）、`Select-TodoRow`（1126）、`Set-BakeMode`（2391）、`Load-Bake`（2461）、`Start-NandRecalc`（2940）、`Open-Binding`（3141）、`Add-NandSessions`（3388）；`Show-Page`（630）本就在主脚本 |
| 2 | 启动期或跨生命周期以函数引用绑定的回调，或窗口关闭期无条件调用的清理函数 | 主脚本（或移出后调用点补 `Get-Command` 守卫，见下） | `Confirm-NandCompletion`（定义在 178 行，启动期传给托盘 `ConfirmCompletionAction`，必须留主脚本）；`Stop-NandJobs`/`Stop-NandFolderScan`（推荐移入 PageNandSupport，关闭处理器补守卫） |
| 3 | 同时读写两页以上业务状态、或协调跨页流程的函数 | 主脚本协调层 | `Bind-EtaTask` 及 ETA 绑定簇、`Save-NewEtaTasks`/`New-EtaTaskFromTiming`/`Update-EtaTaskFromTiming`、`Show-BoundTodo`、`Show-EtaDialog`、`Show-TaskDialog`、`Save-Task`、刷新中枢 `Invoke-WbFlushUiDirty` |
| 4 | 被常驻首页 Overview 的共享网格/快捷键直接调用、且不经 `Ensure-PageLoaded` 的函数 | 主脚本（二期可整体抽启动期加载的 `TaskUiSupport.ps1`） | `Toggle-Task`、`Invoke-TaskCheckToggle`、`Save-Task`、`Remove-TasksWithConfirm` 等任务操作与弹窗群 |
| 5 | 只被本页控件事件、本页 `Update-*`、本页 `Initialize-*` 调用，或由已加载路径（`CurrentPage` 守卫 / `PagesLoaded` 守卫 / 门面之后 / 导航之后）调用 | 对应 `Page*Support.ps1` | `Update-DppmCalculator`、`Update-Bake`、`Save-BakeReminder`、`Update-Settings`、`Initialize-Settings`、`Initialize-Bake`、`Initialize-Dppm` |

为什么规则 1 最关键（拆分最核心的坑）：如果函数自身首行是 `Ensure-PageLoaded 'Todo'`，它的作用就是在页面未加载时也能被外部安全调用。一旦把这个门面函数本身搬进 `PageTodoSupport.ps1`，外部在页面未加载时调用它就会在函数查找阶段失败——它再也没机会执行自己的第一行 `Ensure-PageLoaded`。所以门面函数留在主脚本、由它在首行触发加载页面脚本，天然解决了所有"未加载先调用"的路径。

门面之后的主脚本函数（如 `Save-Task` 调 `Set-TodoFilter`）因此完全不用改：

```powershell
# 现状（1782-1783 行，Save-Task 新建分支）——拆分后原样保留即可
Set-TodoFilter 'All'   # 门面留在主脚本：内部首行 Ensure-PageLoaded 'Todo' -> 加载 PageTodoSupport.ps1 -> Update-Todo
Select-TodoRow $t      # 同上：门面自带 Ensure-PageLoaded 'Todo'，再用已就绪的 $script:Ui.TodoGrid 定位
```

## 3.3 按页迁移清单、顺序与标准五步流程

按自包含程度与风险从低到高排序，严格一页一提交、一页一验证，上一页回归全绿再动下一页：

| 顺序 | 页面与目标文件 | 移入页面脚本的函数（当前位置参考） | 留在主脚本的相关函数 | 预计迁出量 |
| --- | --- | --- | --- | --- |
| 1 | Settings → `PageSettingsSupport.ps1` | 3431-3990 区段 19 个函数：`Get-SettingsSourceRows`、`Select-SettingsSourceRow`、`Clear-SettingsSourceEditor`、`Get-SettingsSourceEditorInput`、`Save-SettingsSource`、`Set-SettingsSourceCredential`、`Remove-SettingsSource`、`Save-SettingsSyncMinutes`、`Update-SettingsRdpHint`、`Export-SettingsRdpFile`、`Copy-SettingsRdpCommand`、`Get-SettingsRootRows`、`Add-SettingsRoot`、`Remove-SettingsRoot`、`Open-SettingsRoot`、`Update-Settings`、`Save-SettingsRoot`、`Save-SettingsPlanRoot`、`Initialize-Settings` | 无（全部可移） | 约 560 行 / 19 函数 |
| 2 | Bake → `PageBakeSupport.ps1` | `Update-Bake`（2399-2458）、`Save-BakeReminder`（2493-2518）、`Initialize-Bake`（2519-2642） | `Set-BakeMode`（门面）、`Load-Bake`（门面） | 约 210 行 / 3 函数 |
| 3 | Dppm → `PageDppmSupport.ps1` | 1817-2398 的 34 个 Dppm 函数整体迁入（含 `Initialize-Dppm` 约 2305 行、`Update-DppmCalculator`、`Complete-DppmEdit`、`Update-DppmRecordConfidence`、`Save-DppmRecords`、`Open-DppmRecords` 等） | 无（Show-Page 离开 Dppm 分支保留在主脚本调用即可，见下方安全性说明） | 约 580 行 / 34 函数 |
| 4 | Nand → `PageNandSupport.ps1` | 2643-2938 与 2944-3078、3158-3386 中非绑定簇部分、3389-3430、4521-4704 中的 Nand 页面实现：Nand 会话/结果/重算视图刷新（`Update-NandView` 等）、文件夹导入准备与扫描管理、`Stop-NandJobs`、`Stop-NandFolderScan`、`Initialize-Nand` | 门面 `Start-NandRecalc`、`Open-Binding`、`Add-NandSessions`；绑定簇 `Bind-EtaTask`、`Show-BoundTodo`、`New-EtaTaskFromTiming`、`Update-EtaTaskFromTiming` 等；回调 `Confirm-NandCompletion`；`Update-NandBindActions`（被 `Bind-EtaTask` 在 Nand 上下文调用，若 `Show-Page` 之外也可能在未加载时调用则一并留主脚本，由实施第 2 步核对） | 约 700 行 / 约 25 函数 |
| 5 | Todo → `PageTodoSupport.ps1` | `Update-TodoTagFilterOptions`（1136）、`Get-TodoBucketTasks`（1164）、`Update-Todo`（1196-1260）、`Update-TodoActions`（1261 起）、`Initialize-Todo`（4705-4776） | 门面 `Set-TodoFilter`、`Select-TodoRow`；任务操作/撤销/弹窗群（773-1034、1299-1440、1532-1816）与 `Save-Task`（调用 `Show-TaskDialog` 等，一期整体留主脚本） | 约 230 行 / 5 函数 |
| 6（可选） | Overview → `PageOverviewSupport.ps1` | `Update-OverviewSectionCollapse`、`New-OverviewRow`、`Update-Overview`（742-772、1035-1117） | 由于 Overview 是常驻首页（不在 `Ensure-PageLoaded` 白名单），不能靠懒加载注册；若迁移，改在启动管线加载模块的位置 dot-source（必须早于首次 `Update-Overview` 与任何网格事件绑定） | 约 110 行 / 3 函数 |

Overview 为什么建议放到最后（或不做）：Overview 常驻首页，没有懒加载收益，只是文件归属整理；收益与上述 5 页不在一个量级。若做，务必在启动管线首次渲染前完成 dot-source，并检查测试路径（`TestSupport.ps1` 截图前刷新 Overview）的加载顺序。

Dppm 离开钩子的安全性（`Show-Page` 628-629 行）：

```powershell
# Show-Page 中的现状代码（拆分后不用改）
if ($script:CurrentPage -eq 'Dppm' -and $Name -ne 'Dppm') {
    [void](Complete-DppmEdit); Update-DppmRecordConfidence
}
```

只有用户之前进入过 Dppm（`CurrentPage` 曾为 `'Dppm'`）才会走到这里，而进入 Dppm 必经 `Show-Page` → `Ensure-PageLoaded 'Dppm'` → dot-source `PageDppmSupport.ps1`，因此两个函数必然已定义。守卫顺序不能改（保持先 `Ensure-PageLoaded` 再进入后续分支的现状）。

每页固定执行五步流程：

1. 建新文件：创建 `app/wpf/PageXxxSupport.ps1`（UTF-8 with BOM，含中文文件头说明）。
2. 先核调用点再剪切：对每个准备移出的函数用 Grep 在 `app/` 下查全部调用点，对照 3.2 归属表确认属于规则 5；若发现新的未加载调用路径（例如某个协调函数会在目标页未加载时调用它），把该函数留在主脚本或在其调用点补 `Ensure-PageLoaded '<页>'`，不要为了迁出而硬搬。确认后逐字剪切函数体，仅把定义改为 `function script:名称`。
3. 在 `Ensure-PageLoaded` 注册 dot-source（见 3.4 代码）。
4. 立即验证：运行 `tests/wpf/encoding-lint.ps1`（退出码必须 0）+ 该页专属回归（见第 4 节）。若失败，用 `git` 按单页提交回滚，不影响其他已迁页面。
5. 单独提交：commit message 注明 `refactor(wpf): 拆分 XX 页接入层到 PageXxxSupport.ps1`，说明"纯函数搬移，逻辑未改"。

## 3.4 Ensure-PageLoaded 注册改法

现状（4412-4418 行一带）：

```powershell
switch ($PageName) {
    'Nand' { Ensure-ModuleLoaded @('NandParser', 'NandTiming') }
    # Bake 页的 Update-Bake 会用到 NandTiming 的 Format-WbDuration，故一并按需加载（不再拉入 NandParser）。
    'Bake' { Ensure-ModuleLoaded @('NandTiming', 'BakeTiming'); Ensure-BakePresetsLoaded }
    'Dppm' { Ensure-ModuleLoaded @('DppmCore') }
    'Usage' { . (Join-Path $script:WpfDir 'UsageSupport.ps1') }
}
```

拆分后（dot-source 放在 XAML 加载和 `$script:PagesLoaded[$PageName] = $true` 之前，保证标记为真时函数已就绪）：

```powershell
switch ($PageName) {
    'Nand' { Ensure-ModuleLoaded @('NandParser', 'NandTiming'); . (Join-Path $script:WpfDir 'PageNandSupport.ps1') }
    # Bake 页的 Update-Bake 会用到 NandTiming 的 Format-WbDuration，故一并按需加载（不再拉入 NandParser）。
    'Bake' { Ensure-ModuleLoaded @('NandTiming', 'BakeTiming'); . (Join-Path $script:WpfDir 'PageBakeSupport.ps1'); Ensure-BakePresetsLoaded }
    'Dppm' { Ensure-ModuleLoaded @('DppmCore'); . (Join-Path $script:WpfDir 'PageDppmSupport.ps1') }
    'Todo' { . (Join-Path $script:WpfDir 'PageTodoSupport.ps1') }
    'Settings' { . (Join-Path $script:WpfDir 'PageSettingsSupport.ps1') }
    'Usage' { . (Join-Path $script:WpfDir 'UsageSupport.ps1') }
}
```

注意保持 `Ensure-PageLoaded` 既有的幂等结构：`if ($script:PagesLoaded[$PageName]) { return }` 在最前，保证重复进入已加载页不会重复 dot-source（重复 dot-source 会重定义函数，虽然大多无害，但避免无意义开销）。

页面脚本文件骨架示例（`PageSettingsSupport.ps1`）：

```powershell
# Settings 页接入层：数据源/根目录编辑器、RDP 导出与页面刷新。
# 约定同 UsageSupport.ps1：以 script: 前缀定义函数，由 Ensure-PageLoaded dot-source 后与主脚本共享作用域。
function script:Update-Settings {
    # 函数体自 WorkbenchWpf.ps1 逐字迁入（保留原有 PagesLoaded 守卫）
}

function script:Initialize-Settings {
    # 函数体自 WorkbenchWpf.ps1 逐字迁入（含全部控件事件绑定）
}
```

## 3.5 跨页协调点与收尾守卫的处理

这部分专门解决 1.3 的混杂问题：不强行把所有跨页代码塞进某一页，而是让"跨页的留中间、单页的进页面"。

| 协调点 | 现状位置 | 处理方案 | 原因 |
| --- | --- | --- | --- |
| 跨页刷新中枢 `Invoke-WbFlushUiDirty` / `Request-WbUiRefresh` / `Request-TaskUiRefresh` | 66-100 行 | 原样留主脚本 | 只调 Overview/Todo/Settings 的 `Update-*`，且仅当 `CurrentPage -eq $page` 才刷新；当前页必然是已加载页，守卫天然成立 |
| 定时器与刷新守卫 | 535 行 `if ($script:PagesLoaded['Bake']) { Update-Bake }`；`Update-Todo` 1197-1198 行 | 原样保留 | `PagesLoaded[$Page]` 在 dot-source 之后才置位，标记为真蕴含页面函数已定义 |
| `Bind-EtaTask` 与 ETA 绑定簇 | 3079-3139 等（约 2643-2665、3016-3157 区间的绑定相关函数） | 整体留主脚本协调层；若内部调用了移入 `PageNandSupport` 的非门面函数，在该函数开头显式加 `Ensure-PageLoaded 'Nand'` | 同时操作 Nand 计时与 Todo 任务表，不属于任何单页；显式加载一行即可替代原先"函数天然都在"的隐式假设 |
| `Show-BoundTodo` 托盘定位 | 传给 `NotifySupport` 的 `-LocateAction` | 留主脚本，保持先 `Show-Page 'Todo'` 再筛选定位的现有顺序 | 托盘可在任意页点击定位，先导航即可保证 Todo 接入层已加载 |
| `Confirm-NandCompletion` | 178 行定义，160 行以 `${function:Confirm-NandCompletion}` 传给托盘 | 必须留主脚本（若其内部调用 Nand 页内部函数，函数体开头加 `Ensure-PageLoaded 'Nand'`） | 启动时即按名取函数引用；若函数在页面脚本里，启动期 `${function:...}` 取值为空，托盘回调失效 |
| `Stop-NandJobs` / `Stop-NandFolderScan` | 在 Nand 区定义，在 `Add_Closed` 直接调用 | 移入 `PageNandSupport.ps1`，关闭处理器补 `Get-Command` 守卫（照抄现有 `Stop-WbUsageSupport` 写法） | 窗口关闭时 Nand 页可能从未加载，不应为了关窗清理而触发整个页面加载 |

关闭处理器的最小改动（与现有 Usage 清理完全同款写法）：

现状：

```powershell
try { Stop-NandFolderScan } catch { }
# ... Stop-SyncScan / Stop-WbTraeBackground / Stop-WbUsageSupport（已带 Get-Command 守卫） ...
try { Stop-NandJobs } catch { }
```

改为：

```powershell
if (Get-Command Stop-NandFolderScan -ErrorAction SilentlyContinue) { try { Stop-NandFolderScan } catch { } }
# ... Stop-SyncScan / Stop-WbTraeBackground / Stop-WbUsageSupport 保持原样 ...
if (Get-Command Stop-NandJobs -ErrorAction SilentlyContinue) { try { Stop-NandJobs } catch { } }
```

权衡说明：不采用"所有跨页函数都加 `Get-Command` 判断"的粗放做法——那会把加载遗漏变成静默不刷新（用户看到旧数据却不报错）。本方案只在窗口关闭清理这类"允许不做"的场景用 `Get-Command`；业务路径一律用「门面自带加载」或「显式 `Ensure-PageLoaded`」，宁可显式加载也不静默跳过。

---

# 4. 回归范围

## 4.1 验证原则与测试隔离约定

- 外部行为零变化验收：以 `tests/wpf` 既有冒烟、UIAutomation、主题与截图回归为准，测试使用隔离临时状态目录（`PERSONAL_WORKBENCH_STATE_DIR` 指向 `$env:TEMP` 下独立目录）和 `seed.ps1` 合成数据，不读写用户真实 `data` 目录（运行方式与隔离细节见 `tests/wpf/README.md`）。
- 编码硬门禁：每拆一页都跑 `tests/wpf/encoding-lint.ps1`，退出码必须为 0；确认新建 `Page*Support.ps1` 带 BOM。
- 逐页专属回归对照：

| 迁移页 | 必跑测试 | 重点覆盖的外部行为 |
| --- | --- | --- |
| 1 Settings | `run-smoke.ps1`、`ui-test.ps1`、`theme-test.ps1` | 设置页数据源/根目录编辑保存、同步周期保存、主题持久化、设置刷新在页面可见时生效 |
| 2 Bake | `ui-test.ps1`（Bake 保存与回填场景）、`run-smoke.ps1` | Bake 模式切换与参数联动重算（`Update-Bake`）、提醒保存（`Save-BakeReminder`）、从 Todo 双击回填 Bake（走 `Load-Bake` 门面） |
| 3 Dppm | `dppm-ui-test.ps1`、`run-smoke.ps1`（`dppm` / `dppm-ui` 场景） | Dppm 初始化、编辑/批量录入、汇总与置信度、Excel 读写、离开 Dppm 页时的 `Complete-DppmEdit` 提交 |
| 4 Nand | `nand-multi-folder-test.ps1`、`ui-test.ps1`（NAND 转待办、续跑、ETA 确认）、`run-smoke.ps1` | 多文件夹导入与扫描取消、重算与结果视图、绑定/一键绑定 ETA 到 Todo（跨页 `Bind-EtaTask`）、扫描中直接关窗清理 |
| 5 Todo | `todo-features-test.ps1`、`prop1-ux-test.ps1`、`ui-test.ps1` | 新建/编辑/搜索/勾选/快捷键、筛选切换（走 `Set-TodoFilter` 门面）、归档、标签筛选、导航角标与刷新 |
| 6 Overview（可选） | `run-smoke.ps1`、`ui-test.ps1`、`theme-test.ps1` 及截图清单校验 | 首页 KPI/分组折叠/行刷新、启动即渲染、双尺寸截图布局 |

全量回归参考命令（在 `d:\个人工作台` 下用 Windows PowerShell 5.1 执行；遵循仓库编码规则，不用裸 `>` 重定向写文件）：

```powershell
$repo = 'd:\个人工作台'
$temp = Join-Path $env:TEMP 'wb-wpf-tests'
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\encoding-lint.ps1')
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\run-smoke.ps1') -Repo $repo -TempRoot $temp
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\ui-test.ps1') -Repo $repo -TempRoot $temp
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\theme-test.ps1') -Repo $repo -TempRoot $temp
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\dppm-ui-test.ps1') -Repo $repo -TempRoot $temp
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\nand-multi-folder-test.ps1') -Repo $repo -TempRoot $temp
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\todo-features-test.ps1') -Repo $repo -TempRoot $temp
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\prop1-ux-test.ps1') -Repo $repo -TempRoot $temp
```

（具体脚本参数以 `tests/wpf/README.md` 与各脚本 `param(...)` 声明为准；若某脚本不接 `-TempRoot`，按其自身参数传隔离目录。）

## 4.2 边界场景清单（拆分特有风险，需逐条人工或自动化确认）

1. 页面从未打开时的后台刷新与角标：启动后不点任何导航，触发一次后台同步完成，等待脏标记刷新。预期：Todo/Settings/Bake/Nand 从未加载不报错，侧栏角标照常更新；随后首次进入各页，页面数据为最新（走 `UiDirty` 补刷）。
2. Overview 未进 Todo 直接新建任务：停留在 Overview 首页按新建快捷键创建任务 → 触发 `Save-Task` → `Set-TodoFilter 'All'`、`Select-TodoRow`。预期：`Set-TodoFilter` 门面自动 `Ensure-PageLoaded 'Todo'`，首次创建即完成 Todo 懒加载并选中新建行，无 `CommandNotFoundException`、无空控件异常。
3. 跨页跳转入口全覆盖：shell KPI 卡/提醒横幅跳 Todo 筛选、Todo 双击 Bake 任务跳 Bake 回填、Todo 跳转绑定 NAND 来源（`Open-Binding` 门面）、托盘点击定位任务（`Show-BoundTodo`）→ 在未事先打开目标页的情况下逐项触发一次。
4. 托盘 ETA 完成确认回调：通过 `WB_NOTIFY_TEST` 路径或既有通知测试触发 `ConfirmCompletionAction` → 确认 `${function:Confirm-NandCompletion}` 在启动期非空、回调能正常执行（Nand 页未打开时按方案先 `Ensure-PageLoaded 'Nand'` 或走门面）。
5. 扫描中/重算中直接关闭窗口：分别在「从未打开 Nand」「已打开 Nand 并启动文件夹扫描」「正在后台重算」三种状态下关窗，确认 `Get-Command` 守卫生效、进程正常退出、无错误弹窗、后台 Runspace 不悬挂。
6. 重复往返导航与重复 dot-source 防护：连续多次在六页间来回切换，确认 `Ensure-PageLoaded` 幂等返回，事件处理器不重复绑定（表现为一次点击只触发一次操作，例如 Bake 保存不弹两次确认、Dppm 按钮不重复执行）。
7. 主题与双尺寸截图回归：运行主题回归与截图流程，核对生成的界面 PNG 数量与 `capture-manifest.json` 的尺寸/DPI 记录与拆分前一致，确认页面 XAML 控件名与 `$script:Ui` 提取无遗漏。

## 4.3 实施顺序小结与回滚策略

- 推荐落地顺序：Settings → Bake → Dppm → Nand → Todo（Overview 作为可选收尾）。前 3 页自包含度最高，用它们先把注册模式与验证流程跑顺；Nand 与 Todo 跨页耦合多，放在团队已熟悉流程后再做。
- 每次提交前检查项：`PageXxxSupport.ps1` 为 UTF-8 BOM、函数均为 `script:` 前缀、`Ensure-PageLoaded` 已注册、`encoding-lint.ps1` 退出码 0、对应页测试全绿。
- 回滚方式：一页一个 commit，任意一页出问题单独 `git revert` 该页提交即可恢复内联实现，其它已拆页面不受影响。
