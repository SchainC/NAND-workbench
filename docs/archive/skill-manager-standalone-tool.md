# Skill 管理工具（独立版）实施方案

## 一、概述

在 `d:\个人工作台\tools\skill-manager\` 下新建一个**独立**的 Skill 管理小工具：沿用主工作台的 Windows PowerShell 5.1 + WPF XAML 脚本模式（免编译、免安装），效仿 GitHub `xingkongliang/skills-manager` 的核心概念做最小化实现：

- **中央技能库（Library）**：把本地 Skill 收进一个统一目录管理；
- **Agent 全局工作区**：查看/增删各 Agent 全局 skill 目录中的 Skill；
- **项目工作区**：为每个注册项目单独配置其项目级 skill 目录（核心需求）；
- **同步方式**：仅 Copy 复制模式（教程推荐、Windows 下无需管理员权限）。

本阶段**不修改主工作台任何文件**，独立开发 + 独立测试；验证通过后未来再考虑并入主工作台。

## 二、现状分析（已探明事实）

| 事项 | 结论 |
|---|---|
| 主工作台技术栈 | PS 5.1 + WPF XAML 脚本应用，入口 [启动个人工作台.bat](file:///d:/个人工作台/启动个人工作台.bat) → [WorkbenchWpf.ps1](file:///d:/个人工作台/app/WorkbenchWpf.ps1)，代码后置风格（`$script:` 状态 + 函数），非 MVVM |
| 状态存储模式 | [TaskStore.ps1](file:///d:/个人工作台/app/TaskStore.ps1)：JSON + 备份恢复 + 临时文件原子替换 + UTF-8 无 BOM 写入；环境变量覆盖状态目录供测试隔离 |
| 主题资源 | [Controls.xaml](file:///d:/个人工作台/app/wpf/Controls.xaml)（35KB 画刷/控件样式资源字典），MainWindow 通过 MergedDictionaries 引用 |
| 测试约定 | [run-smoke.ps1](file:///d:/个人工作台/tests/wpf/run-smoke.ps1)：临时状态目录 + `WB_SMOKE` 环境变量驱动用例 + `AutoCloseSeconds` 自动关窗 + marker.json 断言 + results.json + 失败退出码 1 |
| Skill 格式 | 每个 Skill 一个文件夹，内含 `SKILL.md`（YAML frontmatter：`name`、`description`）+ 可选 scripts 等附属文件 |
| Trae CN 全局 skill | `C:\Users\schain.chang\.trae-cn\skills\`（现有 htdr-plot、fbb-esf-block-table 等 12+ 个） |
| Trae CN 项目级 skill | `<项目根>\.trae\skills\<skill-name>\`（已由 builtin skill-creator 的 SKILL.md 确认） |
| 本机其他 Agent | `~\.codex\skills\` 存在（仅 .system）；`~\.claude\skills`、`~\.cursor\skills` 不存在 |
| Trae 内部配置 | `~\.trae-cn\skill-config.json` 含 disabledSkills/managedSkills —— **本工具 v1 不触碰** |
| 运行环境 | 无 dotnet SDK；Python 3.10.9 可用（`py`）；PowerShell 5.1 可用 |
| 编码教训 | PS 5.1 读取含中文的 .ps1 需要 UTF-8 **带 BOM**（主工作台曾修复此问题） |

### 参考项目概念映射（skills-manager → 本工具最小版）

| skills-manager 概念 | 本工具 v1 |
|---|---|
| Unified skill library（中央库） | ✅ `library\` 目录 + 本地文件夹导入 + 从 Agent 目录"收入库" |
| Global Workspace（Agent 全局） | ✅ 按 Agent 查看真实目录内容，从库添加 / 移除 |
| Project Workspace（项目级） | ✅ 注册项目路径 + Agent，管理 `<项目>\.trae\skills` |
| Multi-tool sync（Copy/Symlink） | ✅ 仅 Copy；Symlink 不做 |
| Custom tools（自定义 Agent 路径） | ✅ 内置 4 个 Agent 定义 + 自定义 Agent |
| 部署状态徽标 / 冲突保护 | ✅ 简化版：显示每个 Skill 已部署到哪些目标；覆盖非本工具部署的目录前必须确认 |
| Presets / Tags / Marketplace / Git backup / CLI / 更新追踪 | ❌ v1 不做（用户明确"不要求功能很多"） |

## 三、目录结构

```
d:\个人工作台\tools\skill-manager\
├── 启动Skill管理.bat            # 启动器（仿主工作台 bat，简化：无旧版回退）
├── SkillManagerWpf.ps1          # WPF 入口 + 代码后置（STA、XamlReader、smoke 钩子）
├── SkillStore.ps1               # 状态 JSON 读写（仿 TaskStore 合同）
├── SkillCore.ps1                # 纯逻辑：解析/导入/部署/移除/扫描/状态比对（无 UI 依赖）
├── wpf\
│   ├── MainWindow.xaml          # 主窗口（4 页导航）
│   ├── Controls.xaml            # 主题资源字典（从 app\wpf\Controls.xaml 复制，保持工具自包含）
│   └── Dialogs.xaml             # 对话框：Skill 多选选择器、SKILL.md 预览、添加项目/Agent
├── data\                        # state.json + state.backup.json（运行时生成）
├── library\                     # 中央技能库（运行时生成，每 Skill 一个子文件夹）
└── tests\
    ├── run-logic-tests.ps1      # 纯逻辑测试（无 UI）
    ├── run-smoke.ps1            # WPF 冒烟测试
    └── fixtures\
        ├── hello-skill\SKILL.md     # 假测试 Skill（仿教程 smoke test）
        └── second-skill\SKILL.md    # 第二个假 Skill（测多选/批量）
```

- 状态目录默认 `<工具目录>\data`，可用环境变量 `SM_STATE_DIR` 覆盖（测试隔离，仿 `PERSONAL_WORKBENCH_STATE_DIR`）。
- 中央库默认 `<工具目录>\library`，设置页可改路径。
- 工具完全自包含：不 dot-source 主工作台任何脚本；主题 Controls.xaml 用**复制**而非引用，避免对主工作台产生依赖。

## 四、数据模型（state.json，schemaVersion 1）

```json
{
  "schemaVersion": 1,
  "settings": { "libraryDir": null, "syncMode": "copy" },
  "agents": [
    { "id": "trae-cn", "name": "Trae CN", "builtin": true,
      "globalDir": "%USERPROFILE%\\.trae-cn\\skills",
      "projectSubdir": ".trae\\skills", "enabled": true }
  ],
  "projects": [
    { "id": "<guid N>", "name": "个人工作台", "root": "d:\\个人工作台", "agentId": "trae-cn" }
  ],
  "deployments": [
    { "skill": "hello-skill", "scope": "agent", "targetId": "trae-cn",
      "path": "<目标完整路径>", "hash": "<部署时内容哈希>", "deployedAt": "<ISO时间>" }
  ],
  "lastUpdated": 0
}
```

- `settings.libraryDir` 为 null 时用默认 `<工具目录>\library`。
- 内置 Agent 定义（硬编码默认值，路径可在设置页覆盖）：
  - Trae CN：全局 `%USERPROFILE%\.trae-cn\skills`，项目子目录 `.trae\skills`
  - Claude Code：全局 `%USERPROFILE%\.claude\skills`，项目子目录 `.claude\skills`
  - Codex：全局 `%USERPROFILE%\.codex\skills`，项目子目录 `.codex\skills`
  - Cursor：全局 `%USERPROFILE%\.cursor\skills`，项目子目录 `.cursor\skills`
  - 自定义 Agent：用户填名称 + 全局目录 + 项目子目录（可空，空则该项目 Agent 不支持项目级配置）
- 库中 Skill 的元数据（name/description/来源）**不存 state**，每次扫描 library 目录实时解析 SKILL.md 得到（仿 skills-manager "元数据可从文件重建"思路，避免双份数据不一致）。
- `deployments` 只记录"本工具部署出去的副本"，用于：覆盖保护、移除保护、部署状态徽标、内容漂移检测。

## 五、逐文件实现细节

### 1. SkillStore.ps1（状态读写）

仿 [TaskStore.ps1](file:///d:/个人工作台/app/TaskStore.ps1) 的合同实现：
- `Get-SmStateDir`：`SM_STATE_DIR` 环境变量优先，否则 `<工具目录>\data`；
- `New-SmState`：上述 schema 默认值（agents 预置 4 个内置定义）；
- `ConvertTo-SmHashtable` / `Update-SmStateDefaults`：JSON→哈希表递归转换、缺字段补默认、结构校验；
- `Load-SmState`：主文件损坏时自动回退 state.backup.json 并标记 Recovered；
- `Save-SmState`：tmp 写入 → `File.Replace` 原子替换 + 备份，UTF-8 无 BOM；
- `Find-SmAgent` / `Find-SmProject` / `Get-SmDeployment` / `Set-SmDeployment` / `Remove-SmDeployment`：deployments 增删查（按 skill+scope+targetId 唯一）。

### 2. SkillCore.ps1（纯逻辑，可脱离 UI 测试）

- `Read-SkillMeta($skillDir)`：读 SKILL.md，用正则提取 frontmatter 的 `name`/`description`（支持带引号/不带引号值；不引入 YAML 模块）；无 SKILL.md 返回 null（导入时拒收）；无 frontmatter 时 name 回退为文件夹名、description 为空。
- `Get-SkillHash($skillDir)`：对目录内所有文件（**排除 `__pycache__`**）按相对路径排序后拼接"路径+内容SHA256"再求总 SHA256，用于漂移检测。
- `Import-SmSkill($srcDir, $libraryDir)`：校验 SKILL.md 存在 → 复制到 `library\<文件夹名>`（排除 `__pycache__`）；库中同名已存在时返回冲突错误（UI 提示，不静默覆盖）；返回导入结果对象。
- `Get-SmLibrarySkills($libraryDir)`：扫描库目录，逐个 Read-SkillMeta，返回列表（name、description、dir、hash）。
- `Get-SmTargetSkills($targetDir, $state, $scope, $targetId)`：扫描目标目录真实内容（含非本工具安装的外部 Skill），每项标注：`tracked`（deployments 有记录）、`drift`（tracked 但当前 hash ≠ 部署时 hash）、`inLibrary`（库中有同名）。目录不存在返回空列表。
- `Deploy-SmSkill($libraryDir, $skillName, $targetDir, $state, $scope, $targetId, [switch]$Force)`：
  - 目标已存在且 tracked → 直接覆盖（视为更新），刷新 hash/时间；
  - 目标已存在且非 tracked → 不加 Force 时返回 `TARGET_CONFLICT`（UI 弹确认后才 Force 覆盖）；
  - 目标不存在 → 复制（排除 `__pycache__`）+ 写 deployment 记录。
- `Remove-SmSkill($targetDir, $skillName, $state, $scope, $targetId)`：删除目标文件夹 + 删 deployment 记录（UI 层负责先弹确认）。
- `Resolve-SmProjectDir($project, $agent)`：`Join-Path $project.root $agent.projectSubdir`；projectSubdir 为空返回 null。
- `Get-SmSkillTargets($skillName, $state)`：汇总该 Skill 的所有 deployment（供库页面"已部署到"列显示）。

### 3. SkillManagerWpf.ps1（入口 + 代码后置）

仿 [WorkbenchWpf.ps1](file:///d:/个人工作台/app/WorkbenchWpf.ps1) 模式：
- `param([int]$AutoCloseSeconds = 0, [string]$MarkerPath = '')`；
- STA 检查、`Add-Type PresentationFramework`、`XamlReader.Load` 加载 wpf 下三个 XAML（Controls.xaml 作为 MergedDictionaries 由 MainWindow.xaml 相对引用）；
- dot-source SkillStore.ps1、SkillCore.ps1；`$script:State`、`$script:Ui`、`$script:CurrentPage` 等状态哈希表；
- 单实例 Mutex（仿主工作台，退出码 5）；初始化失败退出码 4；error.log 写状态目录；
- 页面切换函数 `Show-SmPage('Library'|'Agent'|'Project'|'Settings')`，左侧导航按钮高亮；
- 各页刷新函数只读扫描目录 + 渲染列表（DataGrid 或 ItemsControl），所有写操作走 SkillCore → Save-State → 刷新；
- 文件夹选择用 `System.Windows.Forms.FolderBrowserDialog`（Add-Type System.Windows.Forms）；
- **Smoke 钩子**（仿主工作台）：环境变量 `SM_SMOKE` 指定用例、`SM_WPF_DIAG` 诊断日志；ContentRendered 后按用例自动执行动作（切页/导入/部署/添加项目等），写 marker.json（Page、Pages=4、SmokeError、ErrorLog 及用例断言字段），`AutoCloseSeconds` 定时关窗；
- 所有 .ps1 保存为 **UTF-8 带 BOM**（PS 5.1 中文兼容）。

### 4. wpf\MainWindow.xaml（4 页）

窗口约 1100x720，自定义标题栏（仿主工作台 WindowChrome 模式，简化为 标题+最小化/最大化/关闭），左侧竖排导航 4 项，右侧内容区 Grid 内 4 个页面容器切换可见性。主题画刷/按钮样式全部来自复制的 Controls.xaml（Light 主题即可，v1 不做深色切换）。

- **技能库页**：工具栏（导入本地 Skill / 从 Agent 收入库 / 刷新 / 预览 / 删除 / 部署到…）+ DataGrid（列：名称、描述、来源路径、已部署目标数）。"部署到…"打开目标选择对话框（内置+自定义 Agent 全局、已注册项目，多选 CheckBox）。"从 Agent 收入库"= 选 Agent → 列出其全局目录 Skill → 多选导入。
- **Agent 全局页**：顶部 Agent 下拉框 + 全局目录路径显示 + "打开目录"按钮；DataGrid（名称、描述、状态徽标：库中已有 / 外部安装 / 内容已变更）；按钮：从库添加（多选选择器）、移除、收入库。
- **项目配置页**：左侧项目列表 + "添加项目"按钮（对话框：名称、根目录浏览、Agent 下拉）；右侧显示项目 skill 目录完整路径 + DataGrid（名称、描述、状态）+ 按钮：从库添加（多选）、移除、打开目录。未注册项目时显示引导空态。
- **设置页**：中央库目录（显示+更改）、数据目录（只读显示）、Agent 列表（DataGrid：名称、全局目录、项目子目录、启用；支持编辑路径、添加自定义 Agent、删除自定义 Agent）、同步模式只读显示"Copy（复制）"。

### 5. wpf\Dialogs.xaml

- Skill 多选选择器（搜索框 + CheckBox 列表 + 全选/清空 + 确定/取消），库→目标添加、Agent→库收入共用；
- SKILL.md 预览（只读 TextBox，等宽字体，滚动）；
- 添加/编辑项目、添加/编辑 Agent 表单；
- 确认类操作（覆盖外部 Skill、移除、删库）用 MessageBox 即可，不做自定义确认框。

### 6. 启动Skill管理.bat

仿主工作台 bat 简化版：执行策略 Restricted 检查（退出码 2 提示）、Zone.Identifier 检查（退出码 3 提示）、`powershell -NoProfile -STA -WindowStyle Hidden -File SkillManagerWpf.ps1 %*`、失败 pause 提示。无旧版回退。bat 内中文提示用 `chcp 65001` + UTF-8 编码保存。

### 7. tests\fixtures

- `hello-skill\SKILL.md`：frontmatter name=hello-skill + description，正文一句话（仿教程假 Skill）；
- `second-skill\SKILL.md`：同结构不同名；
- 另在测试脚本内动态生成带 `scripts\__pycache__` 的 fixture 变体，验证排除逻辑。

### 8. tests\run-logic-tests.ps1（无 UI）

临时目录（`$env:TEMP\sm-logic-<时间戳>`）内建假库、假 Agent 目录、假项目目录，dot-source SkillStore/SkillCore，逐用例断言：
1. frontmatter 解析（正常/带引号/缺失回退/无 SKILL.md 拒收）；
2. 导入入库（文件齐全、`__pycache__` 排除、同名冲突报错）；
3. 部署到假目标（文件存在、hash 一致、deployment 记录正确）；
4. 库内容修改后重部署（drift 检出 → 覆盖更新 → drift 消除）；
5. 非 tracked 目标冲突（无 Force 返回 TARGET_CONFLICT，Force 后覆盖）；
6. 移除部署（目录删除、记录删除）；
7. 项目目录解析（`.trae\skills` 拼接、projectSubdir 为空返回 null）；
8. 目标扫描含外部 Skill 标注；
9. state 保存/读取往返一致 + 主文件损坏从备份恢复；
10. Agent 路径覆盖与自定义 Agent 增删。
输出 results.json + 汇总表 + `FAILED=n`，失败 exit 1（仿 run-smoke.ps1 输出约定）。

### 9. tests\run-smoke.ps1（WPF）

仿 [run-smoke.ps1](file:///d:/个人工作台/tests/wpf/run-smoke.ps1)：每用例独立临时 `SM_STATE_DIR` + 假 Agent 目录（**绝不指向真实 `~\.trae-cn\skills`**），`SM_SMOKE` 驱动，`AutoCloseSeconds 2`，marker.json 断言：
- `Library` / `Agent` / `Project` / `Settings`：四页加载，Pages=4，SmokeError/ErrorLog 为空；
- `Import`：自动导入 fixtures\hello-skill → 断言库列表行数=1、library 目录文件存在；
- `Deploy`：导入后自动部署到临时假 Agent 目录 → 断言目标文件存在、deployment 记录=1、库页"已部署"计数=1；
- `ProjectCfg`：自动注册临时假项目（Agent=自定义指向临时目录）→ 从库添加 hello-skill → 断言 `<假项目>\.trae\skills\hello-skill\SKILL.md` 存在；再移除 → 断言目录消失；
- `Recovery`：写坏 state.json 留备份 → 断言 Recovered=true。
输出 results.json，失败 exit 1。

## 六、安全规则（硬约束）

1. 自动化测试只写临时目录，**绝不写真实 Agent 目录**；真实 Trae 目录仅在用户于 UI 中显式操作时才写入。
2. 部署覆盖非本工具部署的同名目录前必须弹确认（TARGET_CONFLICT）；移除目标 Skill、删除库 Skill 均弹确认。
3. 删除库中 Skill 不影响已部署副本；移除部署不影响库。
4. v1 不修改 `skill-config.json`、plugins、builtin_skills 等 Trae 内部配置；不做 Symlink；不联网。
5. 不修改主工作台（app\、data\、tests\、docs\、根 bat）任何文件。

## 七、实施顺序

1. 建目录骨架；复制 `app\wpf\Controls.xaml` → `tools\skill-manager\wpf\Controls.xaml`；写 fixtures；
2. SkillStore.ps1；
3. SkillCore.ps1；
4. run-logic-tests.ps1 → 运行至全绿；
5. MainWindow.xaml + Dialogs.xaml + SkillManagerWpf.ps1（含 smoke 钩子）+ 启动 bat；
6. run-smoke.ps1 → 运行至全绿；
7. 手动启动一次验证四页交互（用假 Skill + 临时自定义 Agent 目录做一轮教程式 smoke：导入→部署→验证文件→移除），确认真实 Trae 目录只读扫描正常显示现有 12+ Skill。

## 八、假设与决策

- **技术栈选 PS 5.1 + WPF**：与主工作台一致（"在这个基础上"），未来并入成本最低；本机无 dotnet SDK，排除 C# 编译方案。
- **仅 Copy 模式**：教程明确推荐首轮用 Copy；Windows symlink 需特权，v1 不做。
- **内置 4 Agent + 自定义**：Trae CN 已验证；Claude/Codex/Cursor 仅预置路径定义（目录不存在时页面显示空态），满足"不同 agent"扩展。
- **元数据实时扫描不入库**：避免 state 与文件双份数据漂移。
- **v1 范围外**：Presets、标签、市场/Git 安装、Git 备份、更新追踪、CLI、Trae 启用/禁用配置、深色主题、主工作台集成。
- 工具界面语言为中文；.ps1 全部 UTF-8 带 BOM。

## 九、验证清单

- [ ] `powershell -NoProfile -File tools\skill-manager\tests\run-logic-tests.ps1` → FAILED=0；
- [ ] `powershell -NoProfile -File tools\skill-manager\tests\run-smoke.ps1` → FAILED=0（6 用例）；
- [ ] 双击 `启动Skill管理.bat` 正常开窗，四页可切换；
- [ ] Agent 全局页选 Trae CN 能只读列出现有真实 Skill（htdr-plot 等）；
- [ ] 手动 smoke：导入 hello-skill → 部署到临时自定义 Agent → 文件验证 → 移除 → 全程不触碰真实 Trae 目录；
- [ ] 主工作台 `git status`/文件清单确认 app\、data\、tests\ 无任何改动。