# 个人工作台 WPF 测试资产

这些脚本只使用隔离的临时状态目录和合成 session/JSON，不读取或修改用户的真实 `data` 目录。全部命令在 Windows PowerShell 5.1（Windows PowerShell）下运行。

## 快速命令

```powershell
$repo = 'F:\个人工作台'
$temp = Join-Path $env:TEMP 'wb-wpf-tests'

# NAND 工作量、换块、续跑、手填剩余时间及同步缓存升级
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\nand-workload-test.ps1')

# DPPM 公式和 Excel 流式读写（不启动 WPF 或 Excel）
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\dppm-core-test.ps1')
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\dppm-workbook-test.ps1')

# DPPM 页面、表格虚拟化和批次加载／另存／更新
powershell.exe -NoProfile -STA -File (Join-Path $repo 'tests\wpf\dppm-ui-test.ps1')

# Block 清单（Used Block List 1.4.1 内置引擎）：核心规则/OOXML 保留/标色/扫描/防护，以及真实窗口 UI 回归
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\usedblocks-core-test.ps1') -Repo $repo
powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\usedblocks-ui-test.ps1') -Repo $repo
# 可选压力回归。分析 32 个 Die × 20,000 个 Block，记录耗时和托管堆增量，验证导出中途取消、旧文件保留及较小批次重试回读
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File (Join-Path $repo 'tests\wpf\usedblocks-core-test.ps1') -Repo $repo -Stress

# AI 用量 Claude JSONL 增量解析、本地 SQLite 存储和 WPF 呈现
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\usage-claude-test.ps1')
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\usage-store-test.ps1')
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\usage-trae-browser-test.ps1')
powershell.exe -NoProfile -STA -File (Join-Path $repo 'tests\wpf\usage-trae-api-test.ps1')
powershell.exe -NoProfile -STA -File (Join-Path $repo 'tests\wpf\usage-view-test.ps1')
# TRAE 连接面板和接口对账。只用临时目录和合成数据，无须联网。
powershell.exe -NoProfile -STA -File (Join-Path $repo 'tests\wpf\trae-guide-test.ps1')
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\trae-comparison-test.ps1')

# AI 用量集成：隔离的 Claude 和 TRAE 数据、热力图日期下钻、Bake 日历、双主题双尺寸
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\usage-integration-test.ps1') -Repo $repo

# 九个页面和其他隔离冒烟场景：Block 清单、DPPM、归档、勾选、单/多 session、手填预计时长等
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\run-smoke.ps1') -Repo $repo -TempRoot $temp

# 实际 WPF 窗口的 UIAutomation 交互：新建/编辑、搜索、Bake 保存与回填、主题持久化、勾选、快捷键、NAND 转待办、续跑和 ETA 确认
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\ui-test.ps1') -Repo $repo -TempRoot $temp

# BAT 默认 WPF、WinForms 参数弃用提示、中文含空格路径、WPF 初始化失败提示
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\run-bat.ps1') -Repo $repo -TempRoot $temp

# 诊断文字主题回归：有诊断内容时浅→深→浅，两种尺寸，像素计数与结果保留断言
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\theme-test.ps1') -Repo $repo -TempRoot $temp

# 检查标题和正文的实际字形是否来自工作台随附的 Medium 和 Regular 字体文件
powershell.exe -NoProfile -STA -File (Join-Path $repo 'tests\wpf\font-test.ps1') -Repo $repo

# 编码静态检查（Windows PowerShell 5.1 陷阱：裸 Get-Content/重定向、[Encoding]::Default、无 BOM 中文脚本）；规则见仓库根 AGENTS.md
powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\encoding-lint.ps1') -Repo $repo
```

每个脚本都会打印证据目录，并在同目录写入 `results.json`、`ui-results.json` 或 `bat-results.json`；失败时退出码为 `1`。

## 启动任务与首次打开页面的延迟

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File tests\wpf\startup-tasks-test.ps1
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File tests\wpf\background-resources-test.ps1
```

第一条用正式 DispatcherTimer 和模拟的窗口状态、通知、同步及保存操作，检查最小化和隐藏状态下的任务顺序、失败退避、五条到期提醒的去重，以及关窗清理。第二条覆盖真实窗口关闭和提醒持久化失败重试。

以下命令各启动一个隔离的工作台进程，使用 30 条任务、30 条书签及空用量配置。第一条跳过预热，按导航顺序直接打开各页。第二条等首帧后的空闲队列完成，再首次打开。两者都统计点击到 WPF 渲染前回调的时间，另列首屏时间和空闲准备时间。用量同步与远端探测的完成时间不计入首帧。

```powershell
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File tools\bench-workbench-nav.ps1 -RenderMode SoftwareOnly -Quick
powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File tools\bench-workbench-nav.ps1 -RenderMode SoftwareOnly -Quick -AfterIdle
```

正常启动默认开启空闲预热。可在启动前将当前进程的 `WB_DISABLE_IDLE_PRELOAD` 环境变量设为 `1` 对照体感。测试 `-AfterIdle` 前需取消该变量。最小化或隐藏主窗口只暂停页面预热，通知、提醒和同步继续执行。预热完成以队列排空为准，保留 15 秒超时和页面状态断言。Block 清单维持按需加载，两种模式均计入首次打开和复访。待办超过 100 条未归档任务时只准备控件，避免在空闲回调中一次性对大型列表做筛选排序。

## 双尺寸双主题截图

```powershell
$repo = 'F:\个人工作台'
$temp = Join-Path $env:TEMP ('wb-wpf-shot-' + [guid]::NewGuid().ToString('N'))
$state = Join-Path $temp 'state'
$shots = Join-Path $temp 'shots'
& powershell.exe -NoProfile -File (Join-Path $repo 'tests\wpf\seed.ps1') -StateDir $state
$env:PERSONAL_WORKBENCH_STATE_DIR = $state
$fixtures = Join-Path $repo 'tests\wpf\fixtures'
$env:WB_SMOKE = 'Nand|' + (Join-Path $fixtures 'multi-session100000.dat') + ';' + (Join-Path $fixtures 'multi-session120000.dat') + '|' + (Join-Path $fixtures 'QA PE Multi.json')
& powershell.exe -NoProfile -STA -File (Join-Path $repo 'app\WorkbenchWpf.ps1') -ScreenshotDir $shots
```

生成 `Light/Dark × 1060×680/1320×860 × 九个页面` 共 36 张主界面 PNG、每个尺寸/主题各 1 张 Bake 固定模式 PNG（共 4 张），以及 6 张弹窗 PNG；`capture-manifest.json` 记录每张图的主题、请求尺寸、实际逻辑尺寸、像素尺寸和从当前窗口 `PresentationSource.CompositionTarget.TransformToDevice` 读取的 `DpiX/DpiY`（不再硬编码 96）。

## 隔离约定

- `seed.ps1 -StateDir <临时目录>` 生成合成待办、Bake 提醒和 NAND 绑定，不会写入仓库 `data`。
- 验证启动、主题和弹窗时始终设置 `PERSONAL_WORKBENCH_STATE_DIR`，不要指向真实数据目录。
- `WB_WPF_DIAG` 只用于测试时把初始化/界面异常写入指定日志并抑制错误弹窗；正常使用不设置。
- `WB_SMOKE` 只用于冒烟场景，格式为 `页面|session 路径|JSON 路径|动作`，动作为 `archive`、`click`、`estimate`、`remote`、`dppm` 或 `dppm-ui`。
- 测试机需要 Windows PowerShell 5.1 和桌面会话；125% DPI、真实 Explorer、系统剪贴板和真实机台日志仍需在目标机补测。
