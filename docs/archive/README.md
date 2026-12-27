# 归档文档（过时，仅留底）

2026-12-13 按项目所有者要求，把不再与当前代码一致的文档移到这里，只作历史留底，不再维护。

| 文件 | 原位置 | 归档原因 |
| --- | --- | --- |
| 首版实施计划.md | docs/个人工作台首版实施计划.md | WinForms 四页首版方案；app/Workbench.ps1 已删除，现在是 WPF 六页工作台 |
| 首版实施计划_修订版.md | docs/个人工作台首版实施计划_修订版.md | 同上，WinForms 时代的修订版 |
| 界面结构重整实施计划.md | docs/upgrade/界面结构重整实施计划.md | 针对已删除的 app/Workbench.ps1 的布局重构计划，行号引用全部失效 |
| 界面现代化升级方案.md | docs/upgrade/界面现代化升级方案.md | 计划新增 app/WorkbenchWeb.ps1 + Edge --app 外壳，从未落地；界面最终用 WPF 实现 |
| skill-manager-standalone-tool.md | docs/upgrade/skill-manager-standalone-tool.md | 工具已在 tools/skill-manager/ 落地，文档属实施计划 |
| root-README.md | README.md | 原内容只有一个井号加空格，是空占位 |
| dppm_ui.md | docs/fix/dppm_ui.md | DPPM 首份 UI 施工稿，已被 main 的实际实现取代（4d9b555、405ded1）；批次表行高及汇总口径以代码为准 |
| dppm_ui1.md | docs/fix/dppm_ui1.md | 同一轮 DPPM UI 改版的另一份施工稿；配色、指标条与批次区已实现，添加按钮的最终位置见 405ded1 |
| dppm_ui_implementation.md | docs/fix/dppm_ui_implementation.md | 基于 4bb26da 的补充施工计划，已由 6e652b7、4d9b555、405ded1 的合并实现取代 |
| [nand_workbench_c_wpf.md](nand_workbench_c_wpf.md) | docs/upgrade/nand_workbench_c_wpf.md | 2026-12-26 归档。早期方案采用 .NET 8、从 DPPM 起步，未覆盖书签和 AI 用量。已由[八页迁移方案](../upgrade/个人工作台-CSharp-架构迁移方案.md)接替 |
| 2026-12-13-审计问题修复交接.md | docs/fix/2026-12-13-审计问题修复交接.md | 2026-12-27 归档。历史阶段性审计修复交接记录，相关改动均已合入 main |
| 2026-12-15-ai-usage-cc-switch-alignment.md | docs/fix/2026-12-15-ai-usage-cc-switch-alignment.md | 2026-12-27 归档。AI 用量 CC Switch 对齐阶段方案，已由 31aca35/45be30a/f2ea131 实现 |
| 2026-12-16-trae-connection-and-verification.md | docs/fix/2026-12-16-trae-connection-and-verification.md | 2026-12-27 归档。早期 TRAE 引导与核对记录，后续已由 f2ea131 新增直连同步与现行文档更新 |
| ai-usage-regression.md | docs/fix/ai-usage-regression.md | 2026-12-27 归档。2026-12-15 AI 用量回归阶段验收报告，留底备查 |
| cc-switch-usage-notice.md | docs/upgrade/cc-switch-usage-notice.md | 2026-12-27 归档。用量逻辑参考来源归属说明，集中留底（C# 迁移发布声明时仍需核对保留） |
| 卡片式工作台小方案.md | docs/upgrade/卡片式工作台小方案.md | 2026-12-27 归档。早期界面布局探索小方案，已不再作为后续架构依据 |
| 用量热力图方案.md | docs/upgrade/用量热力图方案.md | 2026-12-27 归档。热力图功能已在 app/wpf/UsageHeatmap.ps1 落地 |

现行文档见 docs/使用说明.md、docs/DESIGN.md、docs/测试与排查记录.md 和 docs/fix/。

文档分类与归档规则见 docs/README.md。
