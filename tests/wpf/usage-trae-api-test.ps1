param([string]$Repo = (Join-Path $PSScriptRoot '..\..'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

function Assert-TraeApi($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

$repoPath = [IO.Path]::GetFullPath($Repo)
$testDir = Join-Path ([IO.Path]::GetTempPath()) ('wb-trae-api-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($testDir)
$dbPath = Join-Path $testDir 'usage.db'

try {
    . (Join-Path $repoPath 'app\UsageStore.ps1')
    . (Join-Path $repoPath 'app\UsageTraeStore.ps1')
    . (Join-Path $repoPath 'app\UsageTraeApi.ps1')

    # 1. Windows DPAPI 凭据加密存储与明文防泄露校验
    Assert-TraeApi (-not (Test-WbTraeCredentials $dbPath)) '初始不应存在已保存凭据'
    $secret = 'SuperSecret#Trae2026!'
    Save-WbTraeCredentials -DbPath $dbPath -Email 'alice@corp.example' -Password $secret
    Assert-TraeApi (Test-WbTraeCredentials $dbPath) '保存后应检测到已配置凭据'
    $credPath = Get-WbTraeCredentialPath $dbPath
    $rawJson = [IO.File]::ReadAllText($credPath, [Text.Encoding]::UTF8)
    Assert-TraeApi ($rawJson.IndexOf($secret, [StringComparison]::Ordinal) -lt 0) '凭据文件不得包含明文密码'
    $loaded = Get-WbTraeCredentials $dbPath
    Assert-TraeApi ($loaded.Email -ceq 'alice@corp.example' -and $loaded.Password -ceq $secret -and $loaded.BaseUrl -ceq 'https://console.enterprise.trae.cn') 'DPAPI 解密后的凭据不匹配'

    $badUrlRejected = $false
    try { Save-WbTraeCredentials -DbPath $dbPath -Email 'a@b.com' -Password 'pw' -BaseUrl 'http://insecure.example' }
    catch { $badUrlRejected = $_.Exception.Message -match 'HTTPS' }
    Assert-TraeApi $badUrlRejected '非 HTTPS 服务地址必须被拒绝'

    # 1b. 超长年份 Set-Cookie（如 58992 年，超过 .NET DateTime.MaxValue 9999）不得被静默丢弃；过期 Cookie 应被忽略
    $jar = New-Object System.Net.CookieContainer
    $loginUri = [Uri]'https://console.enterprise.trae.cn/trae/gtm/tob/api/v1/account/login'
    $detailUri = [Uri]'https://console.enterprise.trae.cn/trae/gtm/tob/api/v1/config/get_user_token_usage_detail'
    Import-WbTraeSetCookieHeaders -SetCookieHeaders @(
        'X-Cloudide-Tob-Session=tok_test_value; expires=Tue, 11 Sep 58992 17:41:02 GMT; domain=console.enterprise.trae.cn; path=/; HttpOnly; secure; SameSite=Lax',
        'sessionid=; Path=/; Expires=Thu, 01 Jan 1970 00:00:01 GMT; Max-Age=0; HttpOnly; SameSite=Lax'
    ) -RequestUri $loginUri -Cookies $jar
    $matchedCookies = $jar.GetCookies($detailUri)
    Assert-TraeApi ($matchedCookies.Count -eq 1 -and $matchedCookies[0].Name -ceq 'X-Cloudide-Tob-Session' -and $matchedCookies[0].Value -ceq 'tok_test_value') '超长年份 Cookie 未被正确导入 CookieContainer'

    # 2. 接口明细字段映射：问答折前/折后/空值、CUE 同秒无 ID 保留、调用次数不混入 CUE
    $now = [datetimeoffset]::new(2026, 12, 24, 10, 0, 0, [timespan]::FromHours(8))
    $tsToday = $now.AddHours(-1).ToUnixTimeSeconds()
    $tsOld = $now.AddDays(-5).ToUnixTimeSeconds()
    $mockItems = @(
        [pscustomobject]@{
            request_time = $tsToday; session_id = 'sid-qa-1'; scene = 'chat'; app = 'TRAE IDE'
            display_name = 'Claude-4-Sonnet'; model_name = 'claude-4-sonnet'; billing_source = '基础用量'
            tokens_usage = 201; discounted_tokens_usage = 100; input_tokens = 180; output_tokens = 21
            cache_input_tokens = 160; cache_storage_tokens = '-'; model_call_count = 3
        },
        [pscustomobject]@{
            request_time = $tsToday; session_id = ''; scene = 'cue'; app = 'TRAE IDE'
            display_name = 'CUE-Model'; tokens_usage = 30; model_call_count = 5
        },
        [pscustomobject]@{
            request_time = $tsToday; session_id = $null; scene = 'cue'; app = 'TRAE IDE'
            display_name = 'CUE-Model'; tokens_usage = 45; model_call_count = 2
        },
        [pscustomobject]@{
            request_time = $tsOld; session_id = 'sid-qa-2'; scene = 'chat'; app = 'TRAE CLI'
            display_name = 'GPT-5'; tokens_usage = 400; discounted_tokens_usage = 200
            input_tokens = 300; output_tokens = 100; cache_input_tokens = $null; cache_storage_tokens = $null; model_call_count = 4
        }
    )
    $conv = ConvertFrom-WbTraeApiItems -Items $mockItems
    Assert-TraeApi ($conv.Rows.Count -eq 4 -and $conv.CueTokens -eq 75) ("明细转换行数或 CUE 汇总异常: count=$($conv.Rows.Count) cue=$($conv.CueTokens)")
    Assert-TraeApi ($conv.Rows[1].Source -eq 'CUE 补全' -and $null -eq $conv.Rows[1].RequestCount -and $conv.Rows[2].Source -eq 'CUE 补全') 'CUE 补全行未保留或误填调用次数'
    Assert-TraeApi ($conv.Rows[0].OriginalTokens -eq '201' -and $conv.Rows[0].TotalTokens -eq 100 -and $null -eq $conv.Rows[0].CacheWriteTokens) '问答折前/折后或空缓存写入字段错误'

    # 3. 完整纯 HTTP 同步（零浏览器）+ 保留已有套餐额度快照
    Save-WbUsageTraeSnapshot -DbPath $dbPath -Snapshot @{
        CapturedUtc = '2026-12-20T00:00:00Z'; Unit = '元'; Total = [decimal]300; Used = [decimal]42.5
        PeriodStart = '2026-12-01'; PeriodEnd = '2026-12-31'; ResetText = '2027-01-01 重置'; Source = 'manual'
    }
    $script:apiPosts = New-Object System.Collections.ArrayList
    $script:mockLoginCode = 0
    function Invoke-WbTraeApiPost([string]$Url, $Body, [System.Net.CookieContainer]$Cookies, [int]$TimeoutMs = 30000) {
        [void]$script:apiPosts.Add([pscustomobject]@{ Url = $Url; Body = $Body })
        if ($Url -like '*/account/login') {
            return [pscustomobject]@{ code = $script:mockLoginCode; message = $(if ($script:mockLoginCode -eq 0) { 'ok' } else { '密码错误' }) }
        }
        if ($Url -like '*/get_user_token_usage_detail') {
            Assert-TraeApi (($Body.end_time - $Body.start_time) -le (30L * 86400000L)) '查询窗口超过 30 天上限'
            return [pscustomobject]@{ code = 0; items = $mockItems }
        }
        throw ('Unexpected URL: ' + $Url)
    }

    $syncResult = Invoke-WbTraeApiSync -DbPath $dbPath -Now $now
    Assert-TraeApi ($syncResult.SyncMode -eq 'api' -and $syncResult.Downloaded -and $syncResult.RowCount -eq 4) 'API 同步返回结果异常'
    Assert-TraeApi ($syncResult.TotalTokens -eq 676 -and $syncResult.BillableTokens -eq 338 -and $syncResult.Calls -eq 7) ("API 汇总口径异常: total=$($syncResult.TotalTokens) billable=$($syncResult.BillableTokens) calls=$($syncResult.Calls)")
    Assert-TraeApi ($script:apiPosts.Count -eq 2 -and $script:apiPosts[0].Url -like '*/account/login' -and $script:apiPosts[1].Url -like '*/get_user_token_usage_detail') '未按登录+拉取两步调用接口'

    $quotaAfter = Get-WbUsageTraeSnapshot -DbPath $dbPath
    Assert-TraeApi ($null -ne $quotaAfter -and [decimal]$quotaAfter.Used -eq [decimal]42.5 -and [decimal]$quotaAfter.Total -eq [decimal]300 -and $quotaAfter.Source -eq 'manual') 'API 同步覆盖了已有的套餐额度快照'

    $view30 = Get-WbTraeView $dbPath @{ Range = '30d'; Page = 1; PageSize = 20 } $now
    Assert-TraeApi ($view30.Summary.TotalTokens -eq 676 -and $view30.Summary.BillableTokens -eq 338 -and $view30.Summary.RequestCount -eq 7 -and $view30.Rows.Count -eq 4 -and $view30.CueTokens -eq 75) 'Get-WbTraeView 读取 API 同步数据异常'
    $viewToday = Get-WbTraeView $dbPath @{ Range = 'today'; Page = 1; PageSize = 20 } $now
    Assert-TraeApi ($viewToday.Summary.TotalTokens -eq 276 -and $viewToday.Summary.BillableTokens -eq 138 -and $viewToday.Summary.RequestCount -eq 3 -and $viewToday.Rows.Count -eq 3) '当天视图统计异常'

    # 登录失败时报错且不覆盖已有明细
    $script:mockLoginCode = 40101
    $loginFailed = $false
    try { [void](Invoke-WbTraeApiSync -DbPath $dbPath -Now $now) }
    catch { $loginFailed = $_.Exception.Message -match '重新登录' -and $_.Exception.Message -match '密码错误' }
    Assert-TraeApi $loginFailed '登录失败未返回明确提示'
    Assert-TraeApi ((Get-WbTraeReport $dbPath).rows.Count -eq 4) '登录失败不应清空已有明细'

    # 4. WPF 引导面板与设置抽屉直连交互测试（零浏览器）
    $script:WpfDir = (Get-Item -LiteralPath (Join-Path $repoPath 'app\wpf')).FullName
    . (Join-Path $script:WpfDir 'WpfResources.ps1')
    Initialize-WbAppResources -WpfDir $script:WpfDir -Theme 'Light'
    $script:StateDir = Join-Path $testDir 'wpf-state'
    $script:IsAutomatedRun = $false
    $script:CurrentPage = 'Usage'
    $script:Closed = $false
    . (Join-Path $script:WpfDir 'TraeSync.ps1')
    . (Join-Path $script:WpfDir 'UsageSupport.ps1')
    function Test-WbUiVisible { return $true }
    function Start-WbUsageQuery { $script:apiUiQueries++ }

    $ctx = New-Object System.Windows.Markup.ParserContext
    $ctx.BaseUri = [Uri]::new($script:WpfDir + '\', [UriKind]::Absolute)
    $s = [IO.File]::OpenRead((Join-Path $script:WpfDir 'PageUsage.xaml'))
    try { $root = [Windows.Markup.XamlReader]::Load($s, $ctx) } finally { $s.Dispose() }
    $window = New-Object Windows.Window
    $window.Width = 960; $window.Height = 700; $window.Content = $root; $window.ShowActivated = $false; $window.ShowInTaskbar = $false
    try {
        Initialize-WbAppResources -WpfDir $script:WpfDir -Theme 'Light'
        $window.Show()
        Initialize-WbTraeBackground
        Initialize-WbUsageSupport $root
        $script:Usage.View.App = $script:Usage.App = 'trae'
        $root.FindName('UsageAppTrae').IsChecked = $true

        # 隔离 mock worker 目录，模拟零浏览器 API 同步
        $mockRoot = Join-Path $testDir 'mock-app'
        $script:WpfDir = Join-Path $mockRoot 'wpf'
        [void][IO.Directory]::CreateDirectory($script:WpfDir)
        [IO.File]::WriteAllText((Join-Path $mockRoot 'UsageStore.ps1'), '', (New-Object Text.UTF8Encoding($false)))
        $apiStub = @'
function Invoke-WbTraeApiSync($DbPath, [switch]$Automatic, $Progress) {
    $Progress.Step = 'ApiFetch'
    Start-Sleep -Milliseconds 60
    $Progress.Step = 'Save'
    return @{ NeedsLogin = $false; Downloaded = $true; SyncMode = 'api'; RowCount = 4; TotalTokens = 676L; BillableTokens = 338; Calls = 7 }
}
'@
        [IO.File]::WriteAllText((Join-Path $mockRoot 'UsageTraeApi.ps1'), $apiStub, (New-Object Text.UTF8Encoding($true)))

        Show-WbTraeGuide 'Intro'
        $window.UpdateLayout()
        Assert-TraeApi ($root.FindName('TraeDirectLogin').Visibility -eq 'Visible') 'Intro 面板未显示免浏览器直连表单'
        $root.FindName('TraeGuideEmail').Text = 'bob@corp.example'
        $root.FindName('TraeGuidePassword').Password = 'BobPass#2026'
        $root.FindName('TraeGuideApiSync').RaiseEvent((New-Object Windows.RoutedEventArgs([Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
        $window.UpdateLayout()
        Assert-TraeApi ($script:TraeJob -and $script:TraeJob.UseApi -and $root.FindName('TraeSteps').Children.Count -eq 3 -and $root.FindName('TraeAddress').Visibility -eq 'Collapsed') '点击直连同步未走 3 步纯 API 流程'
        $deadline = [datetime]::UtcNow.AddSeconds(8)
        while ($script:TraeJob -and [datetime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 30
            Invoke-WbTraeTick
        }
        $window.UpdateLayout()
        Assert-TraeApi ($script:TraeMode -eq 'Done' -and $root.FindName('TraeRows').Text -eq '4' -and $root.FindName('TraeTokens').Text -eq '676') 'API 直连完成后未展示正确汇总'
        Hide-WbTraeGuide

        # 设置抽屉显示已保存邮箱并支持清除凭据
        Show-WbUsageSettings
        $window.UpdateLayout()
        Assert-TraeApi ($root.FindName('TraeSettingsEmail').Text -ceq 'bob@corp.example' -and $root.FindName('TraeSettingsClearCred').IsEnabled -and $root.FindName('TraeSettingsCredStatus').Text -match 'bob@corp.example') '设置抽屉未展示已保存直连凭据'
        $root.FindName('TraeSettingsClearCred').RaiseEvent((New-Object Windows.RoutedEventArgs([Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
        $window.UpdateLayout()
        Assert-TraeApi (-not (Test-WbTraeCredentials $script:Usage.DbPath) -and -not $root.FindName('TraeSettingsClearCred').IsEnabled) '清除凭据失败'
        Close-WbUsageSettingsSheet
    } finally {
        Stop-WbTraeBackground
        Stop-WbUsageSupport
        $window.Close()
    }

    Remove-WbTraeCredentials $dbPath
    Assert-TraeApi (-not (Test-WbTraeCredentials $dbPath)) '删除凭据文件失败'
    Write-Output 'TRAE zero-browser HTTP API sync tests passed: DPAPI encryption, field mapping, CUE preservation, quota preservation, login error handling, and WPF direct-login UI.'
} finally {
    if ([IO.Directory]::Exists($testDir)) {
        try { [IO.Directory]::Delete($testDir, $true) } catch { }
    }
}
