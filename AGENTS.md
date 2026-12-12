# 个人工作台 - 协作者规则（Agent / 人工通用）

本项目运行在 **Windows PowerShell 5.1**（不是 pwsh 7）。PS 5.1 的很多默认行为依赖机器代码页（中文 Windows 为 GB2312），
曾多次因此在测试里出现乱码/解析失败。下面的规则是硬约束，`tests/wpf/encoding-lint.ps1` 会自动检查。

## 编码规则

1. **读写文本/JSON 一律显式 UTF-8**：用 `[IO.File]::ReadAllText($p, [Text.Encoding]::UTF8)` 与
   `[IO.File]::WriteAllText($p, $s, (New-Object Text.UTF8Encoding($false)))`。
   禁止裸 `Get-Content` / `Set-Content` / `Add-Content` / `Out-File`（必须带 `-Encoding`），禁止用 `>` / `*>` 重定向写文件。
2. **禁止 `[Text.Encoding]::Default`**（它是机器 ANSI 代码页）。确需 ANSI/GBK 夹具时写 `[Text.Encoding]::GetEncoding(936)`；
   刻意沿用 ANSI 行为的少数位置，在该行末尾加 `# encoding-lint: allow (原因)`。
3. **捕获 BAT / 外部进程输出**：BAT 内部用 `chcp 65001` 输出 UTF-8，测试里必须用 `System.Diagnostics.ProcessStartInfo`
   并显式设置 `StandardOutputEncoding`/`StandardErrorEncoding = UTF8`、关闭 stdin（参考 `tests/wpf/run-bat.ps1` 的 `Invoke-BatCapture`）。
   仅作证据、不会被解析的日志可用 `*> $log` 并加 `# encoding-lint: allow`。
4. **文件编码分工**：含中文（任何非 ASCII）的 `.ps1` 必须是 **UTF-8 with BOM**（否则 PS 5.1 按 ANSI 解析会乱码）；
   `.json` / `.xaml` / `.bat` / `.md` 用 **UTF-8（无 BOM 优先）**。编辑后请确认没有丢失 `.ps1` 的 BOM。

## 提交前必跑

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\wpf\encoding-lint.ps1
```

退出码必须为 0。新增/修改任何 `.ps1` 后都要跑；它也是 `tests/wpf/README.md` 里的常规回归项。

## 文档分类

`docs\` 里的文档按用途分四类：修 bug、回归、审计问题和对已有功能的改进放 `docs\fix\`；新功能、新需求和架构迁移方案放 `docs\upgrade\`；其余现行文档（使用说明、设计规范、测试与排查记录）放 `docs\` 根目录；已过时的文档放 `docs\archive\` 并在 `docs\archive\README.md` 登记原位置和原因。判断顺序和归档规则见 `docs\README.md`。
