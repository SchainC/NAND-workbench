# 个人工作台 C# 桌面版切换与回退操作手册

本手册面向正式发布验收与入口切换阶段的操作者，严格对齐 [轻量化迁移方案](个人工作台-CSharp-轻量化迁移方案.md) 第 4.2、5、6 节的隔离、互斥与回退底线。

> **当前默认状态**：未完成正式发布验收前，仓库根目录的 [启动个人工作台.bat](../../启动个人工作台.bat) 仍指向 PowerShell WPF 入口。本文档仅描述如何安全预览、切换与回退，不代表已完成正式切换。

## 1. 切换前检查清单

1. **确认运行时与工具链**：构建/发布需 `.NET 10 SDK`（例如 `DOTNET_ROOT=F:\dotnet`）；运行框架依赖包需目标机已安装对应 `.NET 10 Desktop Runtime`。若默认宿主启动异常，可设置环境变量 `WB_USE_DOTNET_HOST=1` 改由 `%DOTNET_ROOT%\dotnet.exe` 托管启动 `Workbench.Desktop.dll`。
2. **生成发布包与清单**（在仓库根目录执行）：
   ```powershell
   $env:DOTNET_ROOT = 'F:\dotnet'
   $env:NUGET_PACKAGES = 'F:\nuget\packages'
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\publish-desktop.ps1 -Configuration Release
   ```
   默认输出到仓库同级的 `<仓库目录名>.desktop-publish`，清单在旁边的 `<仓库目录名>.desktop-publish.manifest.json`。如自定义 `-OutputDir` 或 `-ManifestPath`，两者都必须在仓库和状态目录之外，且路径不能经过重解析点（如目录联接或符号链接）。清单不能放进发布目录；用自定义清单路径时，`Status`、`Preview` 和 `SwitchToCSharp` 也要传入 `-PublishManifestPath`（自定义包路径对应 `-PublishDir`）。
   确认输出 `PUBLISH_OK ... Mode=FrameworkDependent` 和 `MANIFEST_OK ...`。发布目录只能是新建、空目录或含有效所有权标记的旧发布目录。未带标记的旧版包请保留，另选新目录重发，不要补写标记或用新清单覆盖任意文件。发布包拒绝混入 `data\`、`*credential*`、`trae-browser-profile`、`*.lock`、`*.lock.info` 及原始 `usage.db`、`usage.db-wal`、`usage.db-shm`。
   发布目录与清单分别提交，不能跨两个路径作一次文件系统事务。若断电或强制终止后留下 `.wb-publish-*.previous` 或清单校验失败，先保留暂存目录，不要直接启动或切换；用新目录重新发布并通过 `Preview` 后再继续。
   发布清单还把 `UsagePricing.json`（发布目录根目录）列为必需产物，`Status`、`Preview`、`SwitchToCSharp` 都会核对其存在性、大小与 SHA-256。默认随包的是 `src\Workbench.Core\UsagePricing.json` 空覆盖模板（`"models": {}`，仅作本地自定义覆盖用，本身不预置上游估价）；模型单价键按**不区分大小写**匹配。
   - **旧版自定义单价迁移**：旧版 PowerShell 默认读取 `app\UsagePricing.json`，新版 C# 桌面版读取发布目录根目录的 `UsagePricing.json`。若你曾在 `app\UsagePricing.json` 的 `models` 中维护自定义单价，请在**运行 `publish-desktop.ps1` 之前**把这些 `models` 条目合并到 `src\Workbench.Core\UsagePricing.json`（或临时以 `app\UsagePricing.json` 覆盖该源文件）再发布，发布后可恢复源文件。这样自定义单价会随暂存目录一起进入发布包并写入清单哈希。
   - **不要发布后直接改写或删除发布目录内的 `UsagePricing.json`**：那样会触发 `UsagePricing.json` 的 SHA-256 不匹配，导致 `PUBLISH_READY=False` 并拒绝切换。调整价格后请重新执行发布并用 `-Mode Preview` 验证。`app\UsagePricing.json` 不会被发布、切换或回退修改，回退到旧版后旧版仍读取原文件。
3. **确认已通过全部切换硬门禁**：已按迁移方案 §5 与 §6 完成功能回归、Win11/RDP 量化性能对照、跨会话互斥演练以及至少一次含“新增 + 编辑 + 删除”的写后回退演练。
4. **确认旧进程与锁已清空**：关闭正在运行的工作台（含托盘驻留）及独立 TRAE 同步工具（`sync-trae-usage.ps1`、`compare-trae-usage.ps1`），检查以下状态均为 `FREE`：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 -Mode Status
   ```
5. **规划备份目录**：默认使用 `tmp\cutover-backup`（已被 `.gitignore` 忽略）。正式切换请在持久化位置为**每次切换**指定新的空目录（如 `-BackupDir F:\wb-cutovers\release-01`），与状态和发布目录分开。回退使用该次切换的同一目录，不要复用或编辑历史备份。

## 2. 隔离预览（不触碰正式入口与 `data\`）

切换前先校验产物并执行隔离预览：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 -Mode Preview
```

`Preview` 与 `SwitchToCSharp` 均要求正式状态目录已存在，其中的 `state.json`、`links.json` 和 `usage\usage.db` 均须为普通文件，路径不得经过重解析点。发现缺失或无效路径时，脚本输出 `PREVIEW_READY=False`、列出问题路径并退出，且不会创建目录、锁文件或改写入口。

仅在输出 `PREVIEW_READY=True` 后按提示运行发布目录中的 `启动新版工作台-预览.bat`（或直接带 `--state-dir "%TEMP%\wb-cs-preview"` 启动）。校验要求清单、程序 EXE/DLL、runtimeconfig、deps、字体许可证（`Assets\Fonts\LICENSE.txt`）、`UsagePricing.json` 及发布标记齐全；磁盘文件必须与清单逐项匹配，且无清单外文件。实际预览启动可在隔离目录初始化状态。预览期间：
- 仅使用 `%TEMP%\wb-cs-preview` 隔离目录，不会修改 `启动个人工作台.bat` 与正式 `data\`；
- **严禁把生产环境的 `usage\trae-credentials.json` 或 `usage\trae-browser-profile` 复制进预览目录演练**。

## 3. 单一入口切换

1. 再次确认 `Status` 输出 `ENTRY_TARGET=PowerShell`、`LOCK_WORKBENCH=FREE`、`LOCK_TRAE_SYNC=FREE`、`PUBLISH_READY=True`。
2. 执行切换（正式切换建议显式指定 `-BackupDir`）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 `
     -Mode SwitchToCSharp `
     -BackupDir F:\wb-cutovers\release-01
   ```
3. 脚本执行的行为：
   - 校验发布清单与全部产物。将原入口、`data-manifest.json`、`backup-meta.json` 作为一组暂存并原子移入备份目录。元数据记录切换 ID、仓库和状态路径，以及原入口、新入口、基线和发布清单的 SHA-256；
   - 状态基线仅记录普通文件（包括 `usage.db`）的相对路径、大小和 SHA-256，不复制状态文件。扫描在目录层跳过 `*credential*`、`trae-browser-profile`、`*.lock`、`*.lock.info`，只记录跳过项的路径和原因；遇到重解析点即拒绝，不跟随链接；
   - 切换和回退在状态扫描前独占获取 `.workbench.lock` 和 `usage\trae-sync.lock`，直到入口替换和操作结束。任一文件锁被占用或无法独占即拒绝（退出码 `2`）。操作互斥（`Cutover` 互斥量）可阻止其他切换或回退同时执行（重复进入同样返回 `2`），但**不会阻止不获取 `.workbench.lock` 的旧版入口**：旧版 PowerShell 工作台只持有会话内 `Local\PersonalWorkbench_*` 单实例互斥量，本工具**不探测该互斥量也不枚举旧版进程**。`Status` 显示 `LOCK_WORKBENCH=FREE` 仅表示 `.workbench.lock` 文件此刻可独占打开（强杀残留但未锁住的空文件也显示 `FREE`），**不代表没有旧版 PowerShell 进程在运行**；`LOCK_TRAE_SYNC=FREE` 同理只反映 `usage\trae-sync.lock` 文件锁状态。整个操作期间不得启动旧版。
   - 将根目录 `启动个人工作台.bat` 原子替换为无 BOM UTF-8 启动脚本，默认调用 `Workbench.Desktop.exe --state-dir "%WB_APP%data" --expect-existing-data %*`。设置 `WB_USE_DOTNET_HOST=1` 时，`dotnet.exe Workbench.Desktop.dll` 分支传入相同的参数。正式状态目录或必需文件缺失时，入口报告缺失路径并返回 `6`，不会创建空状态目录。重复实例退出码 `5` 归为 `exit /b 0`。
   - 若备份已原子提交但紧随的入口原子替换失败，且确认当前入口仍是本轮切换前的原 PowerShell 内容、备份 `cutoverId` 属于本轮切换，脚本会自动清理本次未生效的 `$BackupDir` 并返回退出码 `1`；清理后可直接用同一 `-BackupDir` 重试。若入口在极窄窗口内已变更，则保留备份不删除以便回退。若断电或强杀导致未能执行这段清理，请按第 6.2 节排查处理。
4. 切换后运行 `-Mode Status` 核对 `ENTRY_TARGET=CSharp` 且 `BACKUP_EXISTS=True`（注意 `Status` 仍需获取 `Publish` 互斥量但不获取 `Cutover` 互斥量与状态文件锁），并再次人工确认**跨会话旧版 PowerShell 进程与独立同步工具进程均已退出**（不能只看 `LOCK_WORKBENCH=FREE`）后再开放正式数据写入。

## 4. 观察期核对项

切换后保留原始入口备份，至少覆盖以下场景后再评估退役旧入口：
- **跨日提醒与 NAND 完成去重**：隔日启动及定时轮询不出现重复提醒或历史记录误删；
- **自动同步与并发互斥**：TRAE 直连/浏览器导出与外部同步工具共享 `data\usage\trae-sync.lock`，不发生并发覆盖；
- **本地与 RDP 重连**：Win11 本地、RDP 及本地转远程重连均无空白窗，字体、双主题与托盘双击唤醒正常；
- **单实例唤醒与退出清理**：重复双击入口正确唤醒现有窗口并静默返回 `0`（吞并退出码 `5`），彻底退出后无残留进程与 `.workbench.lock`。

## 5. 回退流程（严格区分是否已写入新数据）

### 场景 A：尚未写入正式新数据（1 分钟快速回退）

1. 完全退出 C# 工作台与相关同步进程，确保无进程持锁。
2. 执行回退（传入切换时使用的同一 `-BackupDir`）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 `
     -Mode RollbackToPs `
     -BackupDir F:\wb-cutovers\release-01
   ```
3. 脚本自动校验锁状态、备份 SHA-256 及当前 `data\` 与 `data-manifest.json` 是否一致；无变化则**逐字节原子恢复**原 `启动个人工作台.bat`，并输出 `ROLLBACK_OK Target=PowerShell`。

### 场景 B：已产生正式新数据（写后安全回退）

若切换后状态目录中任意普通业务文件发生新增、修改或删除，不带参数的 `RollbackToPs` 会**主动拒绝**（退出码 `3`），避免盲目回退造成数据覆盖或兼容性损坏。请按迁移方案 §6 和以下流程处理：

1. **停写并释放锁**：完全退出新版工作台、旧版入口和同步工具，确认 `.workbench.lock` 与 `usage\trae-sync.lock` 均已释放，暂停自动同步，直到完成快照。
2. **制作过滤后的最新业务数据快照**：在独立、访问受限、非发布目录中，仅复制演练所需的普通业务文件。逐层筛选并跳过所有重解析点、`*credential*`、`trae-browser-profile`、`*.lock`、`*.lock.info`、`*.tmp`，以及 `*.db`、`*.db-wal`、`*.db-shm`、`*.db-journal`，包括原始 `usage.db`、`usage.db-wal`、`usage.db-shm`。`CurrentUser` DPAPI 保护的 TRAE 凭据、浏览器会话和 Cookie 留在原用户环境，不进入快照、演练目录或发布包。**严禁用切换前备份覆盖新数据。**
3. **独立副本验证兼容**：在过滤快照的独立副本中核验书签、待办、Bake、DPPM/NAND 的读写一致性，不把演练变更写回正式状态。如果必须验证 AI 用量库，先获得数据所有者批准，保持工作台与同步进程停写，再用 SQLite Online Backup API（如可信 SQLite CLI 的 `.backup`）从只读打开的源库生成一致性快照。对目标库运行 `PRAGMA integrity_check;`（结果应为 `ok`），只把核准的快照副本放入隔离演练目录 `usage\usage.db`。不得用文件复制替代数据库备份，也不得把库或快照打入发布包。没有批准或快照校验失败时，不用生产库继续演练。
4. **人工确认差异**：如发现结构损坏或格式差异，按稳定 ID 与三方差异逐项核对增删改、提醒 `shown` 记录与游标，由所有者确认取舍。
5. **仅切回入口脚本**：完成上述保全与验证后，显式附加 `-ForceDataChanged` 恢复入口（该参数**不会修改或覆盖 `data\`**）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 `
     -Mode RollbackToPs `
     -BackupDir F:\wb-cutovers\release-01 `
     -ForceDataChanged
   ```

## 6. 锁文件、凭证与退出码速查

| 项目 | 路径 / 值 | 说明 |
| --- | --- | --- |
| 工作台目录锁 | `data\.workbench.lock` | 新版运行期独占持有（`FileShare.None`，退出自动删除）；文件被独占打开期间禁止切换或回退。强杀后残留的空文件若可独占打开，`Status` 仍显示 `LOCK_WORKBENCH=FREE`，切换/回退会在自身持有锁期间复用并在结束时清理自建锁文件 |
| 用量同步锁 | `data\usage\trae-sync.lock` | TRAE 直连、浏览器导出及独立同步工具共用；文件被独占打开期间禁止切换或回退；`FREE` 同样只代表文件锁未占用，不代替进程排查 |
| 切换互斥量 | `Global\PersonalWorkbench.Cutover.*`（按仓库路径哈希） | 仅 `SwitchToCSharp` 与 `RollbackToPs` 获取，防止并发切换/回退；被占用时退出码 `2` |
| 发布互斥量 | `Global\PersonalWorkbench.Publish.*`（按发布目录路径哈希） | `Status`、`Preview`、`SwitchToCSharp` 与发布脚本获取；被占用时输出拒绝信息并退出码 `2`。`RollbackToPs` 不获取发布互斥量，避免发布占用阻碍紧急回退 |
| 旧版 PS 进程探测限制 | `Local\PersonalWorkbench_*`（旧版会话内互斥量） | 旧版入口**不获取 `.workbench.lock`**，切换工具也不探测旧版互斥量或进程列表；`LOCK_WORKBENCH=FREE` 不等于旧版已退出，切换前后都必须人工确认跨会话旧版工作台与独立同步工具已全部退出 |
| 敏感凭证（禁拷贝） | `data\usage\trae-credentials.json` | 仅含 `CurrentUser` DPAPI 凭据；发布包与入口备份严禁读取或复制 |
| 浏览器配置（禁拷贝） | `data\usage\trae-browser-profile\` | 严禁进入发布包、预览目录与入口备份 |
| `switch-workbench-entry.ps1` 退出码 | `0` / `1` / `2` / `3` | `0`=成功；`1`=路径/产物/备份/状态错误（含发布或备份哈希不符、重复切换、备份目录非空、入口状态不符等）；`2`=锁或互斥量占用拒绝（`.workbench.lock`、`trae-sync.lock` 无法独占，或对应模式下 `Cutover`/`Publish` 互斥量被占用）；`3`=切换后 `data\` 已变更且未传 `-ForceDataChanged`（仅 `RollbackToPs`） |
| 切换后的正式 BAT 退出码 | `6` | 正式状态目录或必需状态文件缺失，启动已拒绝 |

### 6.1 第 3 节与第 6 节锁及退出码口径核对

- **探测边界一致**：第 3 节与上表一致——文件锁只能发现 `.workbench.lock` 与 `trae-sync.lock` 被独占持有；旧版 PowerShell 工作台不持 `.workbench.lock`，因此 `Status` 的 `LOCK_WORKBENCH=FREE` 不能作为旧版已退出的依据。
- **退出码一致**：`.workbench.lock` 或 `trae-sync.lock` 被占用、同一仓库已有切换/回退在进行（`Cutover` 互斥量占用）、以及发布目录正在被发布或状态/预览检查占用（`Publish` 互斥量占用）时，`switch-workbench-entry.ps1` 一律输出「拒绝执行」并返回 `2`，不会落入 `1`；其余参数、路径、重解析点、发布清单/文件 SHA-256（含 `UsagePricing.json`）、备份身份与状态基线错误返回 `1`。

### 6.2 断电/强杀残留排查与安全清理

`switch-workbench-entry.ps1` 在正常运行失败时会清理自身临时文件，并自动回滚「已提交备份但未替换入口」的本次备份；只有断电、`Stop-Process -Force` 或蓝屏重启绕过 `catch`/`finally` 时才可能留下下列残留。排查与清理前，必须先退出工作台和同步工具，并确认**没有任何 `switch-workbench-entry.ps1` 或 `publish-desktop.ps1` 正在运行**。

1. **`.wb-launcher-<guid>.tmp`（位于仓库根目录，与 `启动个人工作台.bat` 同目录）**
   - 成因：入口原子替换写入临时文件后、`File.Replace` 之前被强杀或断电。它不会被 `Status`、`Preview` 或回退当作正式入口执行。
   - 排查：先运行 `Status` 并直接读取 `启动个人工作台.bat` 确认真实入口指向（不要只看文件名猜测）。确认真实入口与预期一致后，这些 `.tmp` 只是无主副本。
   - 清理：仅删除仓库根目录下的 `.wb-launcher-*.tmp` 普通文件，切勿删除或改名 `启动个人工作台.bat` 本身，切勿触碰 `data\`。

2. **`.wb-cutover-<cutoverId>.stage`（位于 `-BackupDir` 的父目录）**
   - 成因：备份在暂存目录组装完成后、移动到 `$BackupDir` 之前被强杀或断电。它位于 `$BackupDir` 之外，不会导致 `Assert-EmptyBackupDir` 报「备份目录非空」；用同一 `-BackupDir` 重试会生成新的切换 ID 与新暂存名，旧 `.stage` 不会被复用。
   - 清理：确认其中没有正在被打开的文件后，按精确路径删除这些 `.wb-cutover-*.stage` 目录（删除前检查目录及其内部不含 `ReparsePoint` 重解析点，不要把联接目标误删）。

3. **`$BackupDir` 已存在且非空，但切换未完成**
   - 成因：备份已从 `.stage` 移入 `$BackupDir` 之后、入口替换完成之前断电或强杀。此时重试同一 `-BackupDir` 会被 `Assert-EmptyBackupDir` 以退出码 `1` 拒绝（`备份目录非空`），而 `RollbackToPs` 会因当前入口仍是 PowerShell 而拒绝——这是防止覆盖历史备份的设计。
   - **切勿在入口已是 `CSharp` 时删除或移走备份**：若 `Status` 显示 `ENTRY_TARGET=CSharp`（入口已替换，只是没来得及输出 `SWITCH_OK`），该备份是正式回退依据，应保留并按第 4、5 节观察或回退。
   - 仅当确认**入口未切换**时按下述安全流程处理：
     1. 运行 `-Mode Status` 确认 `ENTRY_TARGET=PowerShell`；
     2. 校验 `启动个人工作台.bat` 的 SHA-256 等于 `backup-meta.json` 中的 `originalBatSha256`，且 `.bak` 备份文件 SHA-256 也等于该值（证明原入口逐字节未变、备份完整）；
     3. 推荐先把该未生效的备份目录**重命名移开保留**（例如改为 `<BackupDir>.uncommitted-<日期>`，同卷改名是原子操作且不丢证据；确认无保留价值后再手工删除），而不是直接删除；或者为新一次切换指定一个全新的 `-BackupDir`。
     4. 注意：完成过一次「切换 + 回退」的历史备份目录，即使当前入口也恰好恢复为原 PowerShell 内容，也会被刻意拒绝复用，请为下一次正式切换另建新目录。

参考检查与清理命令（PowerShell 5.1，把路径换成实际操作使用的路径后执行）：

```powershell
$repo = 'F:\path\to\个人工作台'
$backupDir = 'F:\wb-cutovers\release-01'
$bat = Join-Path $repo '启动个人工作台.bat'

# 1) 仅清理仓库根目录下的 .wb-launcher-*.tmp 普通文件（先列出确认）
Get-ChildItem -LiteralPath $repo -Filter '.wb-launcher-*.tmp' -File -Force
foreach ($item in @(Get-ChildItem -LiteralPath $repo -Filter '.wb-launcher-*.tmp' -File -Force)) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "拒绝处理重解析点：$($item.FullName)" }
    [IO.File]::Delete($item.FullName)
}

# 2) 若确认入口仍是原 PowerShell 且备份完整，先将未生效备份重命名保留（不直接删除）
if ([IO.Directory]::Exists($backupDir)) {
    $meta = [IO.File]::ReadAllText((Join-Path $backupDir 'backup-meta.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json
    $batSha = (Get-FileHash -LiteralPath $bat -Algorithm SHA256).Hash
    $bakSha = (Get-FileHash -LiteralPath (Join-Path $backupDir '启动个人工作台.bat.bak') -Algorithm SHA256).Hash
    if ($batSha -cne $meta.originalBatSha256 -or $bakSha -cne $meta.originalBatSha256) {
        throw '入口已变更或与备份不一致：停止清理，保留备份并按手册回退！'
    }
    [IO.Directory]::Move($backupDir, "$backupDir.uncommitted-$(Get-Date -Format 'yyyyMMddHHmmss')")
}
```

### 6.3 隔离回归验证

仓库提供隔离测试 `tests/wpf/cutover-entry-test.ps1`（全部产物、伪仓库、状态与备份均放在 `%TEMP%\wb-cutover-test-*`，不触碰仓库入口与 `data\`），覆盖真实发布清单校验、`UsagePricing.json` 必需文件、锁占用退出码 `2`（含 `Publish` 互斥量）、写前/写后回退、以及备份提交后入口替换失败的自动清理与重试。可执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\wpf\cutover-entry-test.ps1
```
