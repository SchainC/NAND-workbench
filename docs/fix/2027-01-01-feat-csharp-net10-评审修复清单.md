# feat/csharp-net10 评审修复清单

2027-01-01 · 现行 · 对 `feat/csharp-net10`（HEAD `9c04d24`）相对 `main` 的创建 PR 前只读评审，列出合并前必须修复的风险、与旧版/文档不一致项、次要问题和待补测试。评审未改动代码、未运行构建/测试。

- 评审分支：`feat/csharp-net10`，HEAD `9c04d24848481b0babfc0c545e4a13ec56abbac5`，工作树 `F:\orca_workspaces\个人工作台\csharp-net10`
- 目标分支：`main`（`fde19dc165bec9edd9a08f76936ef3f9d8702850`）
- 合并关系：分支领先 `main` 61 个提交、落后 7 个；`git merge-tree --write-tree --name-only main HEAD` 通过，无冲突。合并后需重新构建并跑全量回归。
- 评审方式：4 个并行只读评审任务，覆盖用量存储/同步、切换/回退/外壳、NAND/DPPM/排期、UsedBlocks/用量界面/Todo/设置。
- 总体结论：**修复 P0 并处理 P1 后再考虑合并**。

## P0：合并前必须修

### 1. 远程源测试误报成功
- 位置：`src/Workbench.Core/Sync/RemoteSourceService.cs:193`
- 问题：`TestSource` 丢弃了 `Directory.EnumerateFiles` 的惰性结果，`try/catch` 实际没有执行 I/O；共享目录不可访问但 TCP 445 可达时仍返回 `Ok=true`（「共享目录可以访问」）。
- 影响：设置页远程源测试、`SettingsView.TestSourceAsync`、`SettingsRemoteController` 等调用方得到假绿；旧版 PS 的 `[void][Directory]::EnumerateFiles` 会真正枚举。
- 修复方向：强制执行一次枚举/属性探测（如 `.GetEnumerator().MoveNext()` 或 `Directory.GetFileSystemEntries` 取首项），并把目录不可访问/无权限映射为失败结果与可读信息。
- 需补测试：TCP 可达但本地或 UNC 路径不可访问时 `TestSource` 返回失败。

### 2. UsagePricing.json 未随发布打包
- 位置：`src/Workbench.Core/Usage/Storage/UsageStore.cs:267-270`
- 问题：`LoadPricing` 默认读 `AppContext.BaseDirectory/UsagePricing.json`，但新 `Workbench.Core.csproj` 未嵌入或复制该文件（只包含 `Bake/BakePresets.json`、`Usage/Sync/TraeExport.js`），`tools/publish-desktop.ps1` 必需文件清单也没有；唯一副本是老 `app/UsagePricing.json`。
- 影响：切换到 C# 后 Claude 用量全部无单价，旧版自定义价格丢失，与升级文档迁移说明不一致。
- 修复方向：把定价文件作为嵌入资源或 copy-to-output 资产加入新工程，并加入发布清单校验；明确旧版自定义价格迁移路径。
- 需补测试：默认定价路径能加载到内置价格；发布产物包含该文件且内容可读。

### 3. NAND 链计划解析回归
- 位置：`src/Workbench.Core/Nand/NandTimingEngine.cs:1150-1219`（相关：`NandViewModel.cs:191`；旧版对照 `app/WorkbenchWpf.ps1:2875-2950`）
- 问题：
  1. 后续 session 的 JSON 哈希与上一计划不同时，旧版会把 `Continue` 自动升级为 `NewSegment`；新版保持 `Continue` 导致用错计划解析，仅加诊断（:294），阶段列表/ETA 错误。
  2. 显式 `JsonPath`（:1165-1174）不检查文件是否存在、不回退；文件移动/换机后整链 `PlanError`。
  3. 找不到 session JSON 时（:1182-1197）直接静默使用 `selectedPlan`，未校验脚本文件名与主计划的对应关系（旧版会报错）。
  4. `SelectedJsonPath`（:1153）未像旧版 try/catch 保护，单个失效路径会拖垮整链。
  5. `BasePlan` 在 :1205 可能为 null（旧版快照始终有值）；`Plan` 在 :1204 对 `Continue` 段也赋值。
  6. `NandViewModel.cs:191` 持久化每段显式 JSON 路径，放大上述问题。
- 修复方向：与旧版 `NandChainCode` 逐条对齐：哈希变化自动升级 `NewSegment`；显式 JSON 仅在文件存在时采用并保留回退链；无 session JSON 时按旧版规则报错或回退主计划；加载 `SelectedJsonPath` 加保护；保证 `BasePlan` 有值。
- 需补测试：哈希变化自动升级、显式 per-segment JSON 缺失/过期回退、session 脚本名不匹配报错、损坏 `SelectedJsonPath` 不拖垮整链。

### 4. 切换脚本备份后失败的中间态卡死
- 位置：`tools/switch-workbench-entry.ps1:492-493`（相关：`:288-293`、`:355-360`）
- 问题：备份目录在替换入口 BAT 之前即提交；若写入失败或断电，入口仍是 PowerShell，但备份非空。用同一 `-BackupDir` 重试被 `Assert-EmptyBackupDir` 拒绝，`RollbackToPs` 又因“当前入口不是 CSharp”拒绝，无法自动恢复；运行手册只写了发布残留。
- 修复方向：让失败路径可自愈（例如失败时回滚/清理本次暂存，或在重试时识别“备份已存在但入口未切换”状态并继续/覆盖），并把该场景写入手册。
- 需补测试：在备份提交后、入口替换前注入失败，验证重试/回退可用且不丢原入口。

### 5. Usage 查询错误状态永久粘滞
- 位置：`src/Workbench.Desktop/Features/Usage/UsageViewModel.cs:184-220`
- 问题：`effectiveStatus` 取 `errorStatus ?? status`；`ApplyPageResult` 只在 `ErrorStatus != null` 时写 `Status`；后续 `QueryPage` 又把旧错误串当作 `status` 传入，成功恢复查询仍显示旧错误，直到 Claude 扫描或 TRAE 同步覆盖。
- 修复方向：成功查询必须清除 `ErrorStatus` 并写回正常状态。
- 需补测试：`FetchPageAsync` 先失败后成功的状态恢复。

### 6. 校准弹窗拒绝官方「日期+重置」文本
- 位置：`src/Workbench.Desktop/Dialogs/DialogUsageCalibrationWindow.xaml.cs:123-128`
- 问题：`ResetText` 以数字开头时若无法 `TryParseDate` 就被拒绝；官方导入保存的是 `report.ResetDate + 重置`（`UsageStore.cs:780`，如 `2026/12/16 重置`），弹窗也预填该值，打开后不改直接保存必失败，尽管错误文案允许描述文本。
- 修复方向：允许“日期 + 重置/描述”形式（解析/校验日期部分后保留说明文本），或与 `UsageStore` 的存储格式保持一致。
- 需补测试：官方格式及数字开头的描述文本可保存。

### 7. UsedBlocks 说明页内容重复
- 位置：`src/Workbench.Desktop/Features/UsedBlocks/UsedBlocksViewModel.cs:530-562`（相关：`UsedBlocksService.cs:215-292`）
- 问题：`BuildNotes` 自行拼接标题/扫描/任务/帮助段后又追加 `plan.Notes`（其中已含同样内容与帮助），每次解析成功后「校验通过」、扫描摘要、每任务块和处理规则出现两遍。
- 修复方向：只由一处生成说明（保留 `plan.Notes` 或仅生成头部/尾部）。
- 需补测试：说明文本中“校验通过/扫描摘要/处理规则”各只出现一次。

## P1：与旧版/文档不一致（补齐功能或修正文档）

- **`Ctrl+N` 新建待办缺失** — `src/Workbench.Desktop/Shell/MainWindow.xaml.cs:562-641` 无 `Key.N` 处理；旧版 `app/WorkbenchWpf.ps1:5256-5259` 有；`docs/使用说明.md:20` 承诺该快捷键。修复：补快捷键与测试，或删掉文档承诺。
- **`F5` 不重算 NAND** — `MainWindow.xaml.cs:411-422` 走 `NandView.RefreshPage`（`Features/Nand/NandView.xaml.cs:162-169`），只重绘不调用重算；文档 :20 与旧版（`WorkbenchWpf.ps1:5261-5264`）都按重算处理。修复：NAND 页 F5 触发 `StartRecalcAsync` 并加测试，或改文档。
- **启动时不检查日志目录** — `MainWindow.xaml.cs:169-171,1360-1364,907-940` 只启间隔定时器（默认 30 分钟）；文档 :127 说打开即检查；旧版 `WorkbenchWpf.ps1:5044` 启动即扫描。修复：启动触发一次检查并测试，或改文档。
- **托盘菜单缩水** — `MainWindow.xaml.cs:703-729` 仅打开/立即检查/主题/静音/退出；`docs/使用说明.md:142` 承诺快速跳转、弹窗/闪烁/关闭到托盘开关、打开目录、重启。修复：补齐菜单或收窄文档。
- **重解析点祖先拒绝** — `src/Workbench.Core/Usage/Storage/ClaudeUsageScanner.cs:578-588`（及 :619-636,647-658,203-213）：`~/.claude` 经 junction/符号链接迁移的用户会得到 0 条且提示“目录缺失或不可用”（旧版只拒绝最终根与条目本身；测试已断言新行为）。需确认是否有意加固，或放宽并修正提示。
- **解析中不响应取消** — `NandTimingEngine.cs:1081-1124,1159-1160` + `NandSessionParser.cs:520-526`：开始解析/计时后不再检查 `CancellationToken`，反复重算或关窗后大日志解析仍在后台跑完，可能叠加占用。
- **绑定任务匹配区分大小写** — `src/Workbench.Desktop/Features/Nand/NandViewModel.cs:160-179` 用 `StringComparison.Ordinal`，旧版不区分大小写；路径仅大小写不同时会重复创建绑定的 NAND 任务。
- **Todo 纯排序触发集合 Reset** — `src/Workbench.Desktop/Features/Todo/TodoViewModel.cs:70-116` + `src/Workbench.Core/TaskGrid/TaskRowSync.cs:99-140`：仅改变排序时新增/删除为 0，落入 `BatchReset/ReplaceAll` 触发 `Reset`，虚拟化 DataGrid 重建行容器（与 :141 注释相悖）；现有 500 行测试同时改搜索和排序，未覆盖纯排序。

## P2：次要问题/清理

- 定价模型查找改为区分大小写：`UsageStore.cs:273,300,1414`（旧版不区分；价格文件大小写不一致时对应行无单价）。
- 同日取消选择丢失：`UsageViewModel.cs:96-104` + `UsageHeatmapRenderer.cs:78-82`（旧版点已选中的单日会清空选择）。
- 图表重复 Y 轴刻度：`UsageChartRenderer.cs:16-26` + `UsagePresentationEngine.cs:540-580`（全零/全空序列出现 `0,1,1` 之类重复标签；旧版去重）。
- DPPM 文件状态消息不清理：`DppmViewModel.cs:85-89` + `DppmView.xaml.cs:227-230,258-259`（脏编辑后仍显示“已保存/已加载”）。
- Todo `MovedCount` 重复计数：`TodoViewModel.cs:137-170`（两行交换报 moved=2 而 MinMoves=1，仅诊断）。
- TRAE 响应超时异常未转译：`src/Workbench.Core/Usage/Sync/TraeSyncService.cs:785`（抛原始 `TaskCanceledException`）。
- 旧版 PS 实例探测缺失：`tools/switch-workbench-entry.ps1:406-413`（旧版持共享互斥量，`Status` 仍报 `LOCK_WORKBENCH=FREE`；手册 :52 已披露）。
- 退出码文档不一致：`switch-workbench-entry.ps1:414-417` 发布互斥量被占时退出 1，运行手册 :101 写 `2=锁占用拒绝`。
- 崩溃残留不清理：`switch-workbench-entry.ps1:99-116,295-317`（`.wb-launcher-<guid>.tmp`、`.wb-cutover-<id>.stage` 不清理也未写入手册）。

## 待补测试清单

- **用量/同步**：`TestSource` 不可访问真实路径；默认定价路径与发布资产；定价键大小写；重解析点 `.claude`；自动浏览器同步 `shouldDownload=false` 与导出校验；`UsageDatabaseBackup` 中途失败清理。
- **切换/外壳**：备份提交后失败的恢复；删除文件与仅敏感项变更的回退；发布/切换拒绝 `data/`、`*credential*`、`usage.db-wal/-shm`、`*.lock.info` 的注入测试；切换后 BAT 重复实例退出码 5 端到端；发布互斥量竞争；`verify-cutover-rollback.ps1` 主流程和 `bench-csharp-full.ps1`；`tests/wpf/cutover-entry-test.ps1` 加入 `tests/wpf/README.md`/手册；启动自动同步、Ctrl+N、F5 重算 NAND、托盘菜单桌面测试。
- **NAND/DPPM/排期**：JSON 哈希变化自动 `NewSegment`；显式 JSON 缺失/脚本名不匹配回退与报错；损坏 `SelectedJsonPath`；解析中取消；`FindBoundTask` 大小写；脏编辑后清空 `DppmFileMessage`。
- **用量界面/UsedBlocks/Todo**：查询先失败后成功状态；同日取消选择；Y 轴标签去重；官方及数字开头 `ResetText`；UsedBlocks 说明页单次出现/旧版布局；方法 0 ZIP 条目/data descriptor/CRC 不匹配/篡改 Excel 校验；Todo 纯排序零 Reset；交换 `MovedCount`；重复/空 ID。

## 验收步骤

1. 按 P0 逐项修复并补对应测试。
2. 在 `feat/csharp-net10` 上执行全量构建与测试（C# 自动化测试 + `tests/wpf/` 回归脚本；本次评审未运行构建/测试）。
3. 合并 `main`（或先融合 `main` 的 7 个提交）后再跑一次完整构建/测试，确认 `app/` 旧版与 `src/` 新版并存时无回归。
4. 按 `docs/upgrade/个人工作台-CSharp-切换与回退操作手册.md` 复跑预览、切换、回退演练（含写后回退拒绝与 `-ForceDataChanged`）。
