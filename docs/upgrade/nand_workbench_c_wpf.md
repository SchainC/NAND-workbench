# NAND-workbench 切换 C# + WPF 架构与迁移方案

## 1. 结论摘要

**结论：非常必要，且当前是迁移性价比最高的窗口期。**

`NAND-workbench` 的界面层本身已经基于 WPF 构建，并积累了完整的 XAML 布局、控件样式、内置字体（HarmonyOS Sans SC）与图标资产。目前真正限制项目演进的是底层的 PowerShell 驱动方式。继续在脚本层堆叠功能，维护成本与排错成本将呈指数级上升；现在切换到编译型 **C# + WPF（MVVM）**，既能复用 70%–80% 的现有界面资产，又能彻底解决单文件膨胀、跨线程卡顿、后台资源占用和测试体系沉重的问题。

---

## 2. 现状诊断：为什么该切 C# 了？

从当前仓库结构来看，项目已经明显触及「PowerShell + 动态加载 XAML」的工程天花板：

1. **入口控制脚本严重膨胀**
   * `app/WorkbenchWpf.ps1` 单文件已达 **244 KB**，将页面导航、状态同步、控件事件和 UI 刷新全部耦合在一起。缺乏编译期类型检查与 IDE 重构支持，后续哪怕调整单个页面（如 DPPM 页面重构），改动面和回归风险都很高。
2. **为弥补脚本短板付出了高昂的周边架构税**
   * `app/wpf/NotifySupport.ps1`（51 KB）和 `app/wpf/TestSupport.ps1`（75 KB）体量庞大，测试目录中还专门维护了 `background-resources-test.ps1`（21 KB）与 `bg-resource-opt-test.ps1`（11 KB）。这是在 PowerShell 中处理 WPF 跨线程（STA/Runspace）、托盘/通知互操作与后台资源优化的典型额外开销。
3. **核心计算与 I/O 逻辑已超出脚本舒适区**
   * `NandParser.ps1`（36 KB）、`NandTiming.ps1`（30 KB）、`DppmWorkbook.ps1`（29 KB）、`SessionSync.ps1`（29 KB）、`SessionRemote.ps1`（23 KB）合计超过 150 KB。迁移到 C# 后，在文件解析、Excel 读写、异步并发以及异常处理上的稳定性和性能都会有数量级提升。
4. **UI 资产复用率高，切换成本可控**
   * `app/wpf/` 目录下已有 `MainWindow.xaml`、`Controls.xaml`（52 KB）、`Dialogs.xaml` 以及 5 个独立页面 XAML（`PageBake`、`PageDppm`、`PageNand`、`PageSettings`、`PageTodo`），无需更换 UI 框架即可平滑过渡。

---

## 3. 迁移前必须确认的环境前提

原方案采用 `启动个人工作台.bat` + PowerShell，通常是为了满足办公电脑或 RDP 远程环境（对应 `tools/sync-to-rdp.ps1`）的免安装、零编译依赖需求。正式切换前需先确认以下两点：

### 3.1 目标机器是否允许运行自编译的无签名 `.exe`？
* **允许运行（推荐）**：直接采用完整的 C# + WPF 桌面程序。
* **严格拦截未知 `.exe`（极端受限环境）**：退一步采用混合方案——将核心业务逻辑抽离为 C# 类库（DLL）或通过 `Add-Type` 加载，仅保留极薄的 `.ps1` 启动壳。

### 3.2 运行时选型：`.NET 8` vs `.NET Framework 4.8`

| 维度 | `.NET 8 (WPF)`（首选） | `.NET Framework 4.8 (WPF)`（备选） |
| :--- | :--- | :--- |
| **语言与生态** | 支持 C# 12、`CommunityToolkit.Mvvm` 源生成器及最新 NuGet 生态 | 语法与新库支持受限，生态逐步停滞 |
| **分发方式** | 单文件自包含发布（Self-Contained，约 60–80 MB），无需预装 Runtime | Win10/11 原生自带，产物仅数 MB，开箱即跑 |
| **适用场景** | 绝大多数团队与个人长期演进项目 | 机器严禁安装 Runtime 且对 RDP 同步包体积极度敏感 |

---

## 4. C# + WPF 目标架构设计

重构的核心不是把 244 KB 的 `WorkbenchWpf.ps1` 逐行翻译成 `MainWindow.xaml.cs`，而是将其拆解为标准的 **分层架构 + MVVM**。

### 4.1 推荐技术选型
* **UI 框架**：`.NET 8` + `WPF`（复用现有 `Controls.xaml`，也可按需引入 `WPF-UI` 补强 Fluent Design 现代组件）
* **MVVM 框架**：`CommunityToolkit.Mvvm`（使用 `[ObservableProperty]`、`[RelayCommand]` 消除样板代码）
* **统计计算**：`MathNet.Numerics`（例如 DPPM 单侧上限可直接用 `ChiSquared.InvCDF` 对齐 Garwood 泊松置信区间）
* **Excel 读写**：`MiniExcel`（流式低内存，适合大文件静态值读写）或 `ClosedXML`（适合需要带样式/表头导出的 `.xlsx`）
* **托盘与通知**：`H.NotifyIcon.Wpf` / `Hardcodet.NotifyIcon.Wpf` + `Microsoft.Toolkit.Uwp.Notifications`
* **工程绘图（面向后续扩展）**：`ScottPlot 5`（支持十万级数据点流畅缩放）
* **单元测试**：`xUnit`

### 4.2 目标项目结构

```text
NandWorkbench.sln
├── src/
│   ├── NandWorkbench.Core/              # 纯业务逻辑与模型（零 WPF 依赖，单测毫秒级执行）
│   │   ├── Dppm/                        # <- DppmCore.ps1, DppmWorkbook.ps1
│   │   ├── Nand/                        # <- NandParser.ps1, NandTiming.ps1
│   │   ├── Bake/                        # <- BakeTiming.ps1, BakePresets.json
│   │   ├── Tasks/                       # <- TaskStore.ps1
│   │   └── Sync/                        # <- SessionRemote.ps1, SessionSync.ps1
│   │
│   └── NandWorkbench.App/               # WPF 桌面端壳层
│       ├── Assets/                      # <- HarmonyOS_Sans_SC_*.ttf, app.ico
│       ├── Resources/                   # <- Controls.xaml, Dialogs.xaml（拆分为 Theme + ControlStyles）
│       ├── ViewModels/                  # 彻底拆分并替代 WorkbenchWpf.ps1
│       │   ├── MainViewModel.cs         # 导航切换、全局状态、主题管理
│       │   ├── DppmViewModel.cs
│       │   ├── NandViewModel.cs
│       │   ├── BakeViewModel.cs
│       │   ├── TodoViewModel.cs
│       │   └── SettingsViewModel.cs
│       ├── Views/                       # <- MainWindow.xaml + 5 个 Page*.xaml（转为 UserControl）
│       ├── Converters/                  # 状态徽章颜色、数字格式化转换器
│       └── Services/                    # 弹窗服务、文件对话框、系统托盘通知（<- NotifySupport.ps1）
│
└── tests/
    └── NandWorkbench.Core.Tests/        # 直接复用 tests/wpf/fixtures/ 中的 .json 与 .dat 样本
```

### 4.3 现有文件迁移映射表

| 现有文件 | C# + WPF 落地方案 | 核心收益 |
| :--- | :--- | :--- |
| `WorkbenchWpf.ps1` (244 KB) | 拆分为 `MainViewModel` + 5 个 `PageViewModel` | 消除手动 `FindName()` 和事件绑定，改用 `{Binding}` 与 `[RelayCommand]` 自动联动 |
| `app/wpf/*.xaml` | 增加 `x:Class`，页面改为 `UserControl` 编译进 BAML | 启动更快，IDE 支持实时设计预览与绑定校验 |
| `DppmCore.ps1` + `DppmWorkbook.ps1` | C# 计算服务 + `ClosedXML` / `MiniExcel` | 告别手拼 XML，代码量大幅精简，具备强类型校验 |
| `NandParser.ps1` + `NandTiming.ps1` | 流式读取 + `async Task` 后台解析 | 大目录与多份 `.dat` 解析零卡顿，支持 `CancellationToken` 随时取消 |
| `SessionRemote.ps1` + `SessionSync.ps1` | `PeriodicTimer` + `async/await` 后台服务 | 替代 PowerShell 脆弱的 Runspace 轮询，显著降低内存与 CPU 占用 |
| `NotifySupport.ps1` (51 KB) | NuGet 托盘与通知库 | 数十行 C# 替代上千行 Win32 互操作脚本 |
| `tests/wpf/*-test.ps1` & `fixtures/` | 保留全部 `fixtures`，用 `xUnit` 移植核心断言 | 摆脱 75 KB 的 `TestSupport.ps1`，`dotnet test` 秒级跑完全部回归 |

---

## 5. 典型页面落地：精简版 DPPM 页面

以精简后的 DPPM 计算界面为例，切换到 C# + WPF 后的数据流与交互实现要点如下：

1. **顶部参数与滑块双向实时联动**
   * `DppmViewModel` 中定义 `[ObservableProperty]` 属性 `TargetDppm` 与 `ConfidenceLevel`，输入框与 `Slider` 双向绑定至同一属性。
   * 在自动生成的 `OnTargetDppmChanged` / `OnConfidenceLevelChanged` 钩子中触发重算，**单批次结果条**与**零不良抽样大数字（如 `≥ 18,326`）**即时刷新。
2. **零不良抽样状态切换**
   * 根据 `TargetDppm` 是否有效进行条件渲染：未填写时显示空态提示，填写有效值后切换为「建议抽样数 + 目标 DPPM + 允许不良数」结构化卡片，避免空态与结果态并存。
3. **批次记录表与底部累计汇总**
   * `DataGrid` 绑定 `ObservableCollection<BatchRowViewModel>`，行内修改 `检验总数` 或 `不良数` 时，自动重算该行 `不良率 / DPPM / 单侧上限 / 点估计判定`，并通知父 ViewModel 更新底部汇总栏（`总检验数 / 总不良数 / 综合 DPPM / 达标率`）。
   * 汇总口径统一采用**加权综合值**（$\text{总不良数} / \text{总检验数} \times 10^6$），确保工程统计严谨性。
4. **视觉组件封装**
   * **点估计判定列**：在 `DataGridTemplateColumn` 中使用圆角 `Border` + `DataTrigger`，根据判定状态切换浅绿「合格」与浅黄「超标」胶囊徽章。
   * **行首勾选与行尾操作列**：增加行级 `IsSelected` 布尔属性支持批量删除；操作列绑定 `EditRowCommand` 与 `DeleteRowCommand` 图标按钮，与原有的双击/F2 原地编辑保持一致。

---

## 6. 渐进式迁移路线图

建议在现有仓库中新建独立分支或 `dotnet/` 目录，按依赖从简到繁分 4 个阶段推进，确保每阶段均可独立编译与验证：

### Phase 1：搭建主壳 + 跑通 DPPM 垂直切片（最快见效）
* 创建 `.NET 8` WPF 解决方案，迁入 `HarmonyOS_Sans_SC` 字体、`app.ico`、`Controls.xaml` 与 `MainWindow.xaml` 跑通主框架。
* 按精简版效果图实现 `DppmCore`、`DppmWorkbook` 与 `PageDppm`。
* 使用现有 `dppm-core-test.ps1` 与 `dppm-workbook-test.ps1` 中的用例做数值 100% 对齐。

### Phase 2：迁移本地轻量模块
* 按 `PageBake`（`BakeTiming.ps1` 仅 4 KB，体量最小）→ `PageTodo`（`TaskStore.ps1`）的顺序迁移。
* 补齐通用弹窗服务（`Dialogs.xaml`）与本地 JSON 配置持久化（`PageSettings`）。

### Phase 3：迁移核心重模块（NAND 解析 + 远程同步）
* 迁入 `NandParser`、`NandTiming` 与 `SessionRemote`、`SessionSync`。
* 将 `tests/wpf/fixtures/` 中的 `QA PE *.json` 和 `*.dat` 直接接入 `xUnit` 作为回归测试集，确保解析与时序计算结果与原脚本完全一致。

### Phase 4：收尾与外围工具整理
* 使用 NuGet 库替换 `NotifySupport.ps1` 的系统托盘与通知能力。
* 评估 `tools/skill-manager/`（独立且体量仅 48 KB）：等主工作台稳定后，再决定是复用同一套 `Controls.xaml` 编译为独立小工具，还是保持现状。