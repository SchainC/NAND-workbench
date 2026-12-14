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

现行文档见 docs/使用说明.md、docs/DESIGN.md、docs/测试与排查记录.md 和 docs/fix/。

文档分类与归档规则见 docs/README.md。