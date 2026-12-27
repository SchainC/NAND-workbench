# AI 用量与个人工作台全量回归验收报告

## 1. 验收结论与基线标识

- **总体结论**：**PASS（带已知视觉瑕疵与非阻断待优化项说明；未触发阻塞性功能失败）**
- **被测基线 Commit**：`4ddfc9f`（`4ddfc9f2d753f31c216556ff20f3a4472c6b568b`，`feat(wpf): add local AI usage and refine date controls`）
- **叠加未提交改动**：工作树共 13 个已修改文件（`git diff --stat`：`+181 / -21`）：
  - 应用源码：`app/UsageClaude.ps1`、`app/UsageStore.ps1`、`app/wpf/PageUsage.xaml`、`app/wpf/TestSupport.ps1`、`app/wpf/UsagePresentation.ps1`、`app/wpf/UsageSupport.ps1`
  - 测试脚本：`tests/wpf/dppm-ui-test.ps1`、`tests/wpf/run-bat.ps1`、`tests/wpf/run-smoke.ps1`、`tests/wpf/usage-claude-test.ps1`、`tests/wpf/usage-integration-test.ps1`、`tests/wpf/usage-store-test.ps1`、`tests/wpf/usage-view-test.ps1`
- **工作树完整性签名（96 项）**：
  - 最终运行前签名 `%TEMP%\wb-full-regression-final-20261213-114243\signature-before.json` 与运行后签名 `signature-after.json` 完全一致（96 项：95 个 `git ls-files --cached --others --exclude-standard` 文件 + 1 个 `.git` worktree 指针文件），且 `git diff --check` 退出码为 `0`；独立复核当前工作树全部 95 个文件 SHA256 哈希与 `signature-before.json` 零偏差。
  - **时间线说明**：本报告文件 `docs/fix/ai-usage-regression.md` 为验收完成后新增落盘（且是本只读验收唯一允许的仓库写入），**自然晚于上述 96 项已签名测试证据**。

---

## 2. 原始证据目录与摘要哈希

| 产物 / 目录 | 路径（环境变量相对） | SHA256 摘要 |
|---|---|---|
| 最终全量回归根目录 | `%TEMP%\wb-full-regression-final-20261213-114243` | — |
| 回归矩阵 `matrix.json` | `%TEMP%\wb-full-regression-final-20261213-114243\matrix.json` | `8A0D2F4767C82624A507B6015CD1D82526DB4DACCEE6E8308603A4CC27B592CF` |
| 运行前签名 `signature-before.json` | `%TEMP%\wb-full-regression-final-20261213-114243\signature-before.json` | `AA1858724BF4A740016B70E0AFDCAF15F961D11BC29CA1B0A4F39829651EA47E` |
| 运行后签名 `signature-after.json` | `%TEMP%\wb-full-regression-final-20261213-114243\signature-after.json` | `AA1858724BF4A740016B70E0AFDCAF15F961D11BC29CA1B0A4F39829651EA47E` |
| 汇总 `summary.json` | `%TEMP%\wb-full-regression-final-20261213-114243\summary.json` | `4FADBD074EF86A8010C23DC6AEBC8F031367F952811B601675B66B1C3363B2B7` |
| 执行器 `runner.ps1` | `%TEMP%\wb-full-regression-final-20261213-114243\runner.ps1` | `9337E7EBAC14426ED87A7440F22B04D971C51EF884991A0AE3858E0D8931EB11` |
| 首次运行（保留缺陷记录） | `%TEMP%\wb-full-regression-20261213-113808` | — |
| AI 用量集成截图与结果 | `%TEMP%\wb-usage-integration-724f440ce6a64da5ab13f1421e42633c\screenshots` | — |
| AI 用量视图单测截图 | `%TEMP%\wb-usage-view-2a76b288b2e04eb59601a8927cb17e1e` | — |
| 补充定向合成检查（分页/折叠/清理） | `%TEMP%\wb-usage-targeted-7b5b82142b454608bf6615f9a3398e7b`（实际位于 `%APPDATA%\orca\acp-temp\antigravity\run-FbvpAH\wb-usage-targeted-7b5b82142b454608bf6615f9a3398e7b`） | — |
| NEON R3 只读复审报告 | `%APPDATA%\orca\chat-scratch\de98269da61067729abc6f96acb3867c\usage-code-review-r3.md` | — |

### 执行缺陷与交接记录

1. **首次运行签名缺漏**：`%TEMP%\wb-full-regression-20261213-113808` 同样全部 23 项 PASS（exit 0），但其 `runner.ps1` 调用 `git ls-files` 时未带 `-c core.quotepath=false`，导致 10 个中文文件名仓库文件返回八进制转义路径并被 `Test-Path` 跳过（另不含 `.git` 文件，共仅 85 项）。该缺陷证据原样保留；最终以 `wb-full-regression-final-20261213-114243`（96 项完整文件枚举）为准。
2. **日志文件名覆盖与编码异常（已独立复核底层 JSON）**：
   - `tests/wpf/run-smoke.ps1` 与 `tools/skill-manager/tests/run-smoke.ps1` 同名，导致后者的 `run-smoke.stdout.log` 覆盖了前者；已直接核对 `%TEMP%\wb-full-regression-final-20261213-114243\temp-run-smoke\run-20261213-114354\results.json`（13 个场景全部 `Passed=true`、`Pages=7`）。
   - `notify-test.stdout.log`、`prop1-ux-test.stdout.log`、`todo-features-test.stdout.log`、`ui-test.stdout.log` 因被测子进程未设置 `[Console]::OutputEncoding = UTF8` 而出现 GB2312→UTF-8 解码替换符；已逐一核对退出码 `0` 与对应结构化 UTF-8 结果（`ui-results.json` 25/25 通过、`notify-results.json` 全部通过）。
   - `runner.ps1` 的正则 `param` 提取对带前导注释或嵌套括号的少数脚本未追加 `-Repo` / `-TempRoot` 参数，相关脚本已通过 `$PSScriptRoot` 定位当前工作树并在隔离 `%TEMP%` 目录独立运行。
3. **配额中断交接**：原执行器在 23 项套跑及产物落盘完成后触发配额上限，未完成日志/截图/签名复核与 `worker_done`；本次由接管验证者补齐全部复核、AI 用量截图目视检查、缺失交互定向补测与报告输出。

---

## 3. 全量 23 项测试矩阵与结果

隔离环境：`PERSONAL_WORKBENCH_STATE_DIR=%TEMP%\wb-full-regression-final-20261213-114243\state`、`CLAUDE_CONFIG_DIR=%TEMP%\wb-full-regression-final-20261213-114243\projects`，清理测试模式环境变量；WinPS 5.1 串行执行，全部 23 项（枚举 `tests/wpf/*.ps1` 排除 `seed.ps1` 共 21 项 + `tools/skill-manager/tests/*.ps1` 共 2 项）均 **PASS（exit 0）**：

| # | 类别 | 脚本 | 关键参数 / 模式 | 结果 | 退出码 | 耗时(s) | 关键断言摘要 |
|---|---|---|---|---|---:|---:|---|
| 1 | WPF 逻辑 | `tests/wpf/encoding-lint.ps1` | 默认 `-Repo` 解析当前树 | PASS | 0 | 1.8 | 63 个文件编码规范通过 |
| 2 | WPF 逻辑 | `tests/wpf/usage-claude-test.ps1` | 合成 JSONL | PASS | 0 | 0.6 | 增量游标、去重、legacy/v1/v2→v3 重放 |
| 3 | WPF 逻辑 | `tests/wpf/usage-store-test.ps1` | 合成 SQLite + 定价夹具 | PASS | 0 | 0.8 | 定价/未定价、同输出缓存补全、防降级、分页 |
| 4 | WPF 逻辑 | `tests/wpf/task-model-test.ps1` | 独立数据层 | PASS | 0 | 0.4 | `PASS=99 FAILED=0` |
| 5 | WPF 逻辑 | `tests/wpf/dppm-core-test.ps1` | 数值计算 | PASS | 0 | 0.7 | `131 passed, 0 failed` |
| 6 | WPF 逻辑 | `tests/wpf/dppm-workbook-test.ps1` | 流式 Excel | PASS | 0 | 0.6 | `PASS=54 FAILED=0` |
| 7 | WPF 逻辑 | `tests/wpf/remote-sync-test.ps1` | 合成远端镜像 | PASS | 0 | 8.5 | `Pass=108 Fail=0` |
| 8 | WPF 逻辑 | `tests/wpf/background-resources-test.ps1` | 后台同步资源 | PASS | 0 | 1.6 | `44 isolated checks` |
| 9 | Skill Manager | `tools/skill-manager/tests/run-logic-tests.ps1` | 10 个逻辑用例 | PASS | 0 | 0.6 | 10/10 通过，`FAILED=0` |
| 10 | WPF UI | `tests/wpf/usage-view-test.ps1` | `-STA -Repo <worktree>` | PASS | 0 | 2.2 | 布局、查询回调、双标签独立列显隐、抽屉、截图 |
| 11 | WPF UI | `tests/wpf/usage-integration-test.ps1` | `-Repo <worktree>` | PASS | 0 | 6.6 | 首进导入、零新增刷新、校准、深色对比度≥4.5:1、7 页路由 |
| 12 | WPF UI | `tests/wpf/bg-resource-opt-test.ps1` | `-Repo <worktree>` | PASS | 0 | 2.5 | `Passed: 31 Failed: 0` |
| 13 | WPF UI | `tests/wpf/dppm-ui-test.ps1` | `-STA -Repo <worktree>` | PASS | 0 | 4.7 | `DPPM WPF checks passed: 23` |
| 14 | WPF UI | `tests/wpf/font-test.ps1` | `-STA -Repo <worktree>` | PASS | 0 | 0.9 | Medium (500) / Regular (400) 字形校验 |
| 15 | WPF UI | `tests/wpf/nand-multi-folder-test.ps1` | `-STA -Repo <worktree> -TempRoot ...` | PASS | 0 | 12.1 | `15/15` 通过 |
| 16 | WPF UI | `tests/wpf/notify-test.ps1` | `-STA -Repo <worktree> -TempRoot ...` | PASS | 0 | 7.5 | `FAILED=0`（44 项托盘与提醒检查） |
| 17 | WPF UI | `tests/wpf/prop1-ux-test.ps1` | `-STA` | PASS | 0 | 9.1 | `FAILED=0`（26 项总览撤销/自动归档检查） |
| 18 | WPF UI | `tests/wpf/run-bat.ps1` | `-Repo <worktree> -TempRoot ...` | PASS | 0 | 9.4 | 4/4（默认、弃用参数、中文空格路径、初始化失败） |
| 19 | WPF UI | `tests/wpf/run-smoke.ps1` | `-STA -Repo <worktree> -TempRoot ...` | PASS | 0 | 55.9 | 13/13 场景通过（`results.json` 验证，`Pages=7`） |
| 20 | WPF UI | `tests/wpf/theme-test.ps1` | `-STA -Repo <worktree> -TempRoot ...` | PASS | 0 | 4.9 | `1060x680` & `1320x860` Light→Dark→Light `FAILED=0` |
| 21 | WPF UI | `tests/wpf/todo-features-test.ps1` | `-STA` | PASS | 0 | 8.6 | `FAILED=0`（30 项待办交互检查） |
| 22 | WPF UI | `tests/wpf/ui-test.ps1` | `-STA -Repo <worktree> -TempRoot ...` | PASS | 0 | 49.9 | `ui-results.json` 25/25 通过，`FAILED=0` |
| 23 | Skill Manager | `tools/skill-manager/tests/run-smoke.ps1` | 8 个 WPF 冒烟场景 | PASS | 0 | 24.9 | 8/8 通过，`FAILED=0` |
| 补测 | WPF UI 定向 | 临时合成 harness（未改仓库） | `-STA -Repo <worktree>` | PASS | 0 | <2 | `UsagePageNext/Prev/First`、`UsageChartToggle`、`Stop-WbUsageSupport` |

---

## 4. AI 用量专项核查与截图目视结果

### 4.1 自动化断言核查

- **首进后台导入 & 零新增重同步 & 空闲定时器**：`usage-integration-test.ps1` 与 `usage-test-result.json` 实测首进导入合成 `usage-fixture.jsonl`（`RequestCount=1`、`Id=integration-first-visit`）；再次触发同步后 `LastRowsImported=0`、`LastScanStatus="扫描完成；读取 1 个来源文件，新增/更新 0 条"`、`LastScanSuccessUtc` 非空，且 `TimerEnabled=false`、`ActiveJob=false`、`QueuedJobs=0`。
- **完整快照防覆盖与 v3 重放**：`usage-store-test.ps1` 与 `usage-claude-test.ps1` 覆盖暂存行不覆盖已定稿行、同输出未知缓存补全而不篡改胜出者字段、已知行防降级及冲突计数拒绝、`CanonicalVersion=3` 升级重放。
- **按小时聚合、模型筛选、请求 ID 查询、分页与模型下钻**：`usage-store-test.ps1` 覆盖本地 24 小时桶、模型筛选聚合、请求 ID 查询与 SQL 分页偏移；`usage-view-test.ps1` 覆盖日期/应用/模型/搜索筛选、模型汇总 Tab 切换、双击模型下钻回明细、详情抽屉及双标签独立列显隐；补充定向合成 harness 实测 `UsagePageNext`/`UsagePagePrev`/`UsagePageFirst` 按钮分页、趋势折叠切换与 `Stop-WbUsageSupport` 资源清理。
- **TRAE 手工额度、未知显示与官方入口**：`usage-integration-test.ps1` 实测手工校准写入 `usage.db`（`Source=manual`、`Unit=fixture units`、`Total=25`、`Used=7`）、非有限数/科学计数法拒绝与 `0.4` 解析，且深色校准/设置弹窗 9 项控件 WCAG 对比度在 `8.52`–`14.88`（均 ≥ 4.5:1）。`usage-view-test.ps1` 实测缺失汇总与 TRAE 模式显示 `—`（不显示假 0）、官方入口按钮可见且触发回调；`UsageSupport.ps1:376-378` 静态核对 `Open-WbUsageOfficial` 仅在真实点击时调用 `Start-Process`，本次未实际打开浏览器。
- **关闭/恢复与现有功能**：`run-smoke.ps1`（13 项，`Pages=7`）、`ui-test.ps1`（25 项）、`notify-test.ps1`（44 项含托盘隐藏/恢复）全绿。

### 4.2 截图目视检查（区别于“文件存在性检查”）

已通过图像工具实际查看 4 张集成截图（`Light-1020x740-Usage.png`、`Dark-1020x740-Usage.png`、`Light-1320x860-Usage.png`、`Dark-1320x860-Usage.png`，来自 `capture-manifest.json` 96 DPI）与 3 张视图单测截图（`usage-light-1020.png`、`usage-dark-1320.png`、`usage-small-900.png`）：

1. **主题与基础控件**：Light/Dark 两套主题与两档窗口尺寸下背景、文字、按钮（`同步`、`查看官方用量`、`手工录入`、`列显示 ▾`）、KPI 卡片（`—`、`1`、`31`、`13.6%`）、列显示下拉菜单 8 项选项（`usage-dark-1320.png` / `usage-small-900.png`）与分页栏均清晰可辨。
2. **如实记录的视觉瑕疵（非本次任务范围未改码）**：
   - **UTC 时间戳列右端截断**：`PageUsage.xaml:84` 的 `时间 (UTC)` 列宽为 `145`，在全部 4 张集成截图中 `2026-12-13T03:43:01.49...` 末尾均被裁切。
   - **24 小时趋势图横向溢出**：`00:00`–`23:00` 柱图在 `1020x740`（约 `16:` 处）和 `1320x860`（约 `22:` 处）均出现水平滚动条溢出。
   - **侧栏 `AI 用量` 图标框空白**：`Controls.xaml:430-457` 缺少 `Tag="Usage"` 图标触发器，4 张集成截图左侧导航栏 `AI 用量` 图标方块均为空白。
   - **部分集成截图抓拍时机为过渡态**：`Dark-1020x740-Usage.png`、`Light-1320x860-Usage.png`、`Dark-1320x860-Usage.png` 右上角状态显示 `查询中...`（`Light-1020x740-Usage.png` 显示 `扫描完成；读取 1 个来源文件，新增/更新 1 条`）。
   - **视图单测截图中 `模型` 列窄缩截断**：`usage-light-1020.png`、`usage-dark-1320.png`、`usage-small-900.png` 中 `模型` 列因 `UsagePresentation.ps1:353` 重建 `*` 列未设置 `MinWidth` 而被缩窄，仅显示 `cla`。

---

## 5. NEON R3 复审结论区分（阻塞项 vs 可选优化）

依据 `usage-code-review-r3.md`：
- **GO 阻塞项（0 项）**：R2 的 B1–B4（7 页 `Pages` 契约、列显隐菜单与跨标签独立性、深色弹窗对比度与小数校验、同输出缓存补全与 `CanonicalVersion=3` 重放）均已修复并经本轮回归验证通过。
- **可选非阻塞表现/清理项（后续可单独立项优化，不阻断本轮验收）**：
  1. `UsagePresentation.ps1:16,244`：TRAE 手工小数额度（如 `0.4`）存储精确但横幅展示仍按 `N0` 取整显示。
  2. `PageUsage.xaml:104-106`：最小窗口高度下展开趋势图时 `UsageColumnOptions` 贴底较紧，后续可按需包裹 `ScrollViewer`。
  3. 视觉瑕疵 5 项中的时间列宽度、24h 柱图宽度自适应、侧栏 `Usage` 图标与动态重建列 `MinWidth`。
  4. `UsageClaude.ps1:215` 单次扫描同 `Id` 同 `IsFinal` 同 `OutputTokens` 扫描内 tie-break 与 `TestSupport.ps1:817` 条件等低优清理。

---

## 6. 未自动通过范围与决策留存项（非配额中断遗留）

1. **未包含在本轮自动通过范围（需目标环境人工补充）**：
   - 真实 Claude / CC Switch / TRAE 账号本地目录与在线控制台打开。
   - 真实远端共享 / RDP 映射环境。
   - `125% DPI` 物理缩放显示实测（本轮仅在 `96 DPI` 桌面会话实测）。
2. **属于范围边界 / 工程决策而非缺测的项目**：
   - `Controls.xaml` 日期样式已合入基线 `4ddfc9f`。
   - 热力图功能仍按决策保留在存在冲突的 Draft PR #5（`SchainC/用量展示 -> SchainC/Trae用量统计`），本轮未解决冲突、未合并，也未发布其模拟用量。
   - 当前 13 个最终修复文件仍在本地工作树中保持未暂存、未提交、未推送状态（按只读验收约束未改动）。
