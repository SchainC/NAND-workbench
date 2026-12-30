# 个人工作台 C# 桌面版切换与回退操作手册

本手册面向正式发布验收与入口切换阶段的操作者，严格对齐 [轻量化迁移方案](个人工作台-CSharp-轻量化迁移方案.md) 第 4.2、5、6 节的隔离、互斥与回退底线。

> **当前默认状态**：未完成正式发布验收前，仓库根目录的 [启动个人工作台.bat](../../启动个人工作台.bat) 仍指向 PowerShell WPF 入口。本文档仅描述如何安全预览、切换与回退，不代表已完成正式切换。

## 1. 切换前检查清单

1. **确认运行时与工具链**：构建/发布需 `.NET 10 SDK`（例如 `DOTNET_ROOT=F:\dotnet`）；运行框架依赖包需目标机已安装对应 `.NET 10 Desktop Runtime`。若默认宿主启动异常，可设置环境变量 `WB_USE_DOTNET_HOST=1` 改由 `%DOTNET_ROOT%\dotnet.exe` 托管启动 `Workbench.Desktop.dll`。
2. **生成发布包与清单（清单置于输出目录之外）**：
   ```powershell
   $env:DOTNET_ROOT = 'F:\dotnet'
   $env:NUGET_PACKAGES = 'F:\nuget\packages'
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\publish-desktop.ps1 `
     -Configuration Release `
     -OutputDir dist\workbench-desktop `
     -ManifestPath tmp\publish-manifest.json
   ```
   确认终端输出 `PUBLISH_OK ... Mode=FrameworkDependent` 且 `MANIFEST_OK ...`。发布脚本会自动拒绝 `data\`、`trae-credentials.json`、`trae-browser-profile`、`*credential*`、`*.lock` 与 `usage.db` 混入产物。
3. **确认已通过全部切换硬门禁**：已按迁移方案 §5 与 §6 完成功能回归、Win11/RDP 量化性能对照、跨会话互斥演练以及至少一次含“新增 + 编辑 + 删除”的写后回退演练。
4. **确认旧进程与锁已清空**：关闭正在运行的工作台（含托盘驻留）及独立 TRAE 同步工具（`sync-trae-usage.ps1`、`compare-trae-usage.ps1`），检查以下状态均为 `FREE`：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 -Mode Status
   ```
5. **规划备份目录**：`switch-workbench-entry.ps1` 默认将入口备份与数据哈希清单写入 `tmp\cutover-backup`（已被 `.gitignore` 忽略）。正式切换建议显式指定位于 `tmp\` 之外的持久化目录（如 `-BackupDir F:\wb-cutover-backup`），避免误清理。

## 2. 隔离预览（不触碰正式入口与 `data\`）

切换前先校验产物并执行隔离预览：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 -Mode Preview
```

按输出提示运行 `dist\workbench-desktop\启动新版工作台-预览.bat`（或直接带 `--state-dir "%TEMP%\wb-cs-preview"` 启动）。预览期间：
- 仅使用 `%TEMP%\wb-cs-preview` 隔离目录，不会修改 `启动个人工作台.bat` 与正式 `data\`；
- **严禁把生产环境的 `usage\trae-credentials.json` 或 `usage\trae-browser-profile` 复制进预览目录演练**。

## 3. 单一入口切换

1. 再次确认 `Status` 输出 `ENTRY_TARGET=PowerShell`、`LOCK_WORKBENCH=FREE`、`LOCK_TRAE_SYNC=FREE`、`PUBLISH_READY=True`。
2. 执行切换（正式切换建议显式指定 `-BackupDir`）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 `
     -Mode SwitchToCSharp `
     -BackupDir F:\wb-cutover-backup
   ```
3. 脚本执行的行为：
   - 原子备份原 `启动个人工作台.bat` 为 `启动个人工作台.bat.bak`，并在 `backup-meta.json` 记录原文件 SHA-256 与大小；
   - 生成切换前 `data\` 文件哈希清单 `data-manifest.json`；**只记录普通业务文件的相对路径、大小与 SHA-256，绝不复制或读取 `trae-credentials.json`、`trae-browser-profile` 等敏感内容**，并在输出中显式提示跳过数量；
   - 若 `data\.workbench.lock` 或 `data\usage\trae-sync.lock` 被占用，或当前入口已为 `CSharp`，脚本直接拒绝并保留现状（避免覆盖原始 PowerShell 备份）；
   - 将根目录 `启动个人工作台.bat` 原子替换为无 BOM UTF-8 启动脚本，默认调用 `Workbench.Desktop.exe --state-dir "%WB_APP%data" %*`（支持 `WB_USE_DOTNET_HOST=1` 回退至 `dotnet.exe Workbench.Desktop.dll`），并将重复实例退出码 `5` 正常归为 `exit /b 0`。
4. 切换后运行 `-Mode Status` 核对 `ENTRY_TARGET=CSharp` 且 `BACKUP_EXISTS=True`，并确认**跨会话旧版 PowerShell 进程均已退出**后再开放正式数据写入。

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
     -BackupDir F:\wb-cutover-backup
   ```
3. 脚本自动校验锁状态、备份 SHA-256 及当前 `data\` 与 `data-manifest.json` 是否一致；无变化则**逐字节原子恢复**原 `启动个人工作台.bat`，并输出 `ROLLBACK_OK Target=PowerShell`。

### 场景 B：已产生正式新数据（写后安全回退）

若切换后 `data\` 中任意普通业务文件发生新增、修改或删除，不带参数的 `RollbackToPs` 会**主动拒绝**（退出码 `3`），避免盲目回退造成数据覆盖或兼容性损坏。请按以下 §6 流程处理：

1. **停写并释放锁**：完全退出新版工作台及同步工具，确认 `data\.workbench.lock` 与 `data\usage\trae-sync.lock` 均已释放。
2. **保全切换后最新快照**：完整复制一份**切换后的最新 `data\`** 作为安全快照。**严禁用切换前备份覆盖新数据！**
3. **独立副本验证兼容**：在隔离副本中使用旧版 PowerShell 工作台打开最新快照，核验书签、待办、Bake、DPPM/NAND 及 AI 用量库的读写一致性（若存在超出旧版写能力的扩展字段，不得假设无损写回）。
4. **人工确认差异**：如发现结构损坏或格式差异，按稳定 ID 与三方差异逐项核对增删改、提醒 `shown` 记录与游标，由所有者确认取舍。
5. **仅切回入口脚本**：完成上述保全与验证后，显式附加 `-ForceDataChanged` 恢复入口（该参数**不会修改或覆盖 `data\`**）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\switch-workbench-entry.ps1 `
     -Mode RollbackToPs `
     -BackupDir F:\wb-cutover-backup `
     -ForceDataChanged
   ```

## 6. 锁文件、凭证与退出码速查

| 项目 | 路径 / 值 | 说明 |
| --- | --- | --- |
| 工作台目录锁 | `data\.workbench.lock` | 新版运行期独占持有（`FileShare.None`，退出自动删除）；持有期间禁止切换或回退 |
| 用量同步锁 | `data\usage\trae-sync.lock` | TRAE 直连、浏览器导出及独立同步工具共用；持有期间禁止切换或回退 |
| 敏感凭证（禁拷贝） | `data\usage\trae-credentials.json` | 仅含 `CurrentUser` DPAPI 凭据；发布包与入口备份严禁读取或复制 |
| 浏览器配置（禁拷贝） | `data\usage\trae-browser-profile\` | 严禁进入发布包、预览目录与入口备份 |
| `switch-workbench-entry.ps1` 退出码 | `0` / `1` / `2` / `3` | `0`=成功；`1`=产物/备份/状态错误；`2`=锁占用拒绝；`3`=切换后 `data\` 已变更且未传 `-ForceDataChanged` |
