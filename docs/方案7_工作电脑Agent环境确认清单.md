# 方案 7（内网远程拉取测试机 Session）— 工作电脑 Agent 环境确认清单

## 背景说明（供工作电脑 Agent 阅读）
「个人工作台」是一款运行在 Windows 10/11（Windows PowerShell 5.1 + WPF）上的本地工具，用于解析 NAND 测试机生成的 `session*.dat` 日志与 `.json` 脚本并自动计算 ETA。

现计划新增 **方案 7：内网远程自动拉取 Session 并更新到本地解析**。因为本方案尚未在公司内网实测，需要您在**公司内网工作电脑**上，针对 **1 台典型测试机** 执行只读排查并填写文末的确认表。

> **安全红线**：
> - 全程仅执行**只读检测**，不要修改任何系统注册表、组策略、共享配置或测试机文件；
> - 返回结果时**禁止包含任何明文密码**或敏感真实路径（目录结构可脱敏）。

---

## 需要核实的 5 项内容

### 1. 网络端口与通道可达性
从工作电脑到一台典型测试机 IP，测试以下端口（超时 1000 ms）哪些处于开放状态：
- **TCP `445`**（SMB 文件共享 — 首选无感后台拉取通道）
- **TCP `3389`**（RDP 远程桌面 — 仅用于确认纯 RDP 连通性，注意 RDP 本身无后台拉文件 API）
- **TCP `5985` / `5986`**（WinRM / PowerShell Remoting — 若 445 被封时的兜底）
- **TCP `22`**（OpenSSH / SFTP — 备选兜底）
- 同时确认：到测试机 IP 是**内网直连**，还是经过 VPN / 代理 / 堡垒机？

### 2. 域环境与共享访问权限
- 工作电脑与测试机是 **公司 AD 域环境** 还是 **工作组（Workgroup）**？
- 平时远程桌面登录测试机使用的账号是 **域账号** 还是 **测试机本地账号**（是否为管理员）？
- 使用该账号尝试访问管理共享（如 `\\<测试机IP>\D$` 或 `\\<测试机IP>\C$`）是否成功？若失败，请记录具体 Windows 错误码：
  - `错误 5`：拒绝访问（常见于工作组下非内置管理员受 UAC 远程限制 `LocalAccountTokenFilterPolicy` 拦截）
  - `错误 53 / 67`：找不到网络路径或共享名
  - `错误 1326`：用户名或密码错误
  - `错误 1219`：已存在到同一主机的其他账号连接冲突
- 如果管理共享不可用，测试机上**是否允许**将存放 `session*.dat` 的目录设成一个**普通只读共享文件夹**（例如 `\\<测试机IP>\NandLogs`）？

### 3. 测试机实时写入时的文件锁验证（关键）
- 在测试机**正在运行测试、实时写入 `session*.dat`** 的情况下，从工作电脑尝试以只读共享流（`FileMode.Open, FileAccess.Read, FileShare.ReadWrite | Delete`）读取该文件并拷贝到本机 `%TEMP%`，确认：
  - 是**可以无冲突读取拷贝**，还是报文件被独占锁定（`FileShare.None`，必须等测试停止才能读取）？

### 4. 远程目录结构、文件规模与 JSON 脚本位置
- 典型测试机上 `session*.dat` 的存放路径样例（可脱敏，如 `D:\TestLogs\<Lot>\<Die>\session*.dat`）与子目录深度；
- 日常大概需要同时监测**几台测试机**？每台目录下大约有多少个 `session*.dat`、单个文件一般多大（KB / MB）？
- 对应的测试 `.json` 脚本是**放在测试机同一目录里需要一起拉取**，还是**已经在工作电脑本地的 JSON 目录（`planRoot`）**里？

### 5. Windows 已存凭据与终端安全软件（EDR / DLP）限制
- 用 `cmdkey /list` 检查平时远程桌面是否已在 Windows 凭据管理器里保存了 `TERMSRV/<IP>` 或 `<IP>` 凭据（仅确认目标名是否存在，勿输出凭据内容）；
- 公司杀毒 / EDR / DLP 软件是否会拦截 PowerShell 后台通过 SMB（`WNetAddConnection2W` / UNC 共享）定时只读拉取内网 `.dat` 文件？

---

## 附：可直接执行的只读自检脚本（PowerShell）

```powershell
# 请将 $TargetIP 替换为一台实际测试机 IP；$SampleRemoteFile 可选填一个正在写入的远程 session*.dat UNC 路径
$TargetIP = '10.x.x.x'
$SampleRemoteFile = ''  # 例如 "\\$TargetIP\D$\TestLogs\session100000.dat"

Write-Host '=== 1. 本机域/工作组信息 ==='
(Get-CimInstance Win32_ComputerSystem) | Select-Object Domain, PartOfDomain | Format-Table -AutoSize

Write-Host '=== 2. 端口快速探测 (1000ms 超时) ==='
foreach ($p in 445, 3389, 5985, 5986, 22) {
    $c = New-Object System.Net.Sockets.TcpClient
    $ok = $false
    $sw = [Diagnostics.Stopwatch]::StartNew()
    try {
        $ar = $c.BeginConnect($TargetIP, $p, $null, $null)
        if ($ar.AsyncWaitHandle.WaitOne(1000, $false)) { $c.EndConnect($ar); $ok = $true }
    } catch { } finally { $c.Close(); $sw.Stop() }
    [pscustomobject]@{ IP = $TargetIP; Port = $p; Open = $ok; ElapsedMs = $sw.ElapsedMilliseconds }
}

Write-Host '=== 3. 本机已存 Windows 凭据目标名（不含密码） ==='
cmdkey /list | Select-String -Pattern ([regex]::Escape($TargetIP))

if ($SampleRemoteFile) {
    Write-Host '=== 4. 共享只读流读取测试（验证实时写入文件是否可拷贝） ==='
    try {
        $fs = [System.IO.File]::Open($SampleRemoteFile, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
        try {
            $buf = New-Object byte[] ([Math]::Min(4096, [int]$fs.Length))
            $read = $fs.Read($buf, 0, $buf.Length)
            Write-Host "READ_OK: Length=$($fs.Length) FirstReadBytes=$read"
        } finally { $fs.Dispose() }
    } catch {
        Write-Host "READ_FAILED: $($_.Exception.Message)"
    }
}
```

---

## 返回结果模板（请工作电脑 Agent 填写后返回）

| 核对项 | 实测结论 | 备注 / 错误码 |
| :--- | :--- | :--- |
| 1. 端口可达性 | 445: □通 □不通；3389: □通 □不通；5985: □通 □不通；22: □通 □不通 | 是否经过 VPN/代理： |
| 2. 域与共享权限 | □AD域 □工作组；账号类型：□域账号 □本地管理员 □普通账号；`C$/D$`：□可用 □报错；普通只读共享：□允许新建 □不允许 | 错误码（如有）： |
| 3. 写入中文件锁 | □可无冲突共享读取拷贝 □独占锁失败 | 测试软件名（可选）： |
| 4. 目录规模与 JSON | 测试机台数：__ 台；单机 session 约 __ 个、单文件约 __ MB；JSON：□已在本地 □需随远程一起拉 | 脱敏路径示例： |
| 5. 凭据与安全软件 | Windows 凭据管理器：□有 `TERMSRV/<IP>` □有 `<IP>` □无；EDR/杀毒拦截：□无 □有拦截 | 补充说明： |
