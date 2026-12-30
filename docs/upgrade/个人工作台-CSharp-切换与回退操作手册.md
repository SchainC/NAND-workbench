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

仅在输出 `PREVIEW_READY=True` 后按提示运行发布目录中的 `启动新版工作台-预览.bat`（或直接带 `--state-dir "%TEMP%\wb-cs-preview"` 启动）。校验要求清单、程序 EXE/DLL、runtimeconfig、deps、字体许可证及发布标记齐全；磁盘文件必须与清单逐项匹配，且无清单外文件。实际预览启动可在隔离目录初始化状态。预览期间：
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
   - 切换和回退在状态扫描前独占获取 `.workbench.lock` 和 `usage\trae-sync.lock`，直到入口替换和操作结束。任一锁占用即拒绝。操作互斥可阻止其他切换或回退同时执行，但**不会阻止不获取 `.workbench.lock` 的旧版入口**；整个操作期间不得启动旧版。
   - 将根目录 `启动个人工作台.bat` 原子替换为无 BOM UTF-8 启动脚本，默认调用 `Workbench.Desktop.exe --state-dir "%WB_APP%data" --expect-existing-data %*`。设置 `WB_USE_DOTNET_HOST=1` 时，`dotnet.exe Workbench.Desktop.dll` 分支传入相同的参数。正式状态目录或必需文件缺失时，入口报告缺失路径并返回 `6`，不会创建空状态目录。重复实例退出码 `5` 归为 `exit /b 0`。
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
| 工作台目录锁 | `data\.workbench.lock` | 新版运行期独占持有（`FileShare.None`，退出自动删除）；持有期间禁止切换或回退 |
| 用量同步锁 | `data\usage\trae-sync.lock` | TRAE 直连、浏览器导出及独立同步工具共用；持有期间禁止切换或回退 |
| 敏感凭证（禁拷贝） | `data\usage\trae-credentials.json` | 仅含 `CurrentUser` DPAPI 凭据；发布包与入口备份严禁读取或复制 |
| 浏览器配置（禁拷贝） | `data\usage\trae-browser-profile\` | 严禁进入发布包、预览目录与入口备份 |
| `switch-workbench-entry.ps1` 退出码 | `0` / `1` / `2` / `3` | `0`=成功；`1`=产物/备份/状态错误；`2`=锁占用拒绝；`3`=切换后 `data\` 已变更且未传 `-ForceDataChanged` |
| 切换后的正式 BAT 退出码 | `6` | 正式状态目录或必需状态文件缺失，启动已拒绝 |
