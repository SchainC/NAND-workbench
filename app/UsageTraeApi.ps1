# TRAE 企业版纯 HTTP 直连同步（零浏览器）：使用 Windows DPAPI（CurrentUser）加密保存本机凭据，
# 复用官方个人用量接口 /trae/gtm/tob/api/v1/account/login 与 /config/get_user_token_usage_detail。

function Get-WbTraeCredentialPath([string]$DbPath) {
    return Join-Path (Split-Path -Parent $DbPath) 'trae-credentials.json'
}

function Get-WbTraeDpapiEntropy {
    return [Text.Encoding]::UTF8.GetBytes('PersonalWorkbench:TraeCredentials:v1')
}

function Protect-WbTraeSecret([string]$PlainText) {
    if ([string]::IsNullOrEmpty($PlainText)) { return '' }
    Add-Type -AssemblyName System.Security
    $bytes = [Text.Encoding]::UTF8.GetBytes($PlainText)
    $protected = [System.Security.Cryptography.ProtectedData]::Protect(
        $bytes, (Get-WbTraeDpapiEntropy), [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    return [Convert]::ToBase64String($protected)
}

function Unprotect-WbTraeSecret([string]$ProtectedBase64) {
    if ([string]::IsNullOrEmpty($ProtectedBase64)) { return '' }
    Add-Type -AssemblyName System.Security
    $protected = [Convert]::FromBase64String($ProtectedBase64)
    $bytes = [System.Security.Cryptography.ProtectedData]::Unprotect(
        $protected, (Get-WbTraeDpapiEntropy), [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    return [Text.Encoding]::UTF8.GetString($bytes)
}

function Resolve-WbTraeApiBaseUrl([string]$BaseUrl) {
    $value = if ($BaseUrl) { $BaseUrl.Trim().TrimEnd('/') } else { 'https://console.enterprise.trae.cn' }
    $uri = $null
    if (-not [Uri]::TryCreate($value, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or -not $uri.Host) {
        throw 'TRAE 服务地址必须为有效的 HTTPS 网址。'
    }
    return $value
}

function Save-WbTraeCredentials([string]$DbPath, [string]$Email, [string]$Password, [string]$BaseUrl = 'https://console.enterprise.trae.cn') {
    $cleanEmail = if ($Email) { $Email.Trim() } else { '' }
    if (-not $cleanEmail) { throw '请输入 TRAE 登录邮箱。' }
    if ([string]::IsNullOrEmpty($Password)) { throw '请输入 TRAE 登录密码。' }
    $cleanBase = Resolve-WbTraeApiBaseUrl $BaseUrl
    $path = Get-WbTraeCredentialPath $DbPath
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $path))
    $payload = [ordered]@{
        baseUrl           = $cleanBase
        email             = $cleanEmail
        protectedPassword = (Protect-WbTraeSecret $Password)
        updatedUtc        = [datetimeoffset]::UtcNow.ToString('o')
    }
    $json = ConvertTo-Json -InputObject $payload -Depth 3
    $tmp = $path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($tmp, $json, (New-Object Text.UTF8Encoding($false)))
    try {
        if ([IO.File]::Exists($path)) { [IO.File]::Replace($tmp, $path, [NullString]::Value) }
        else { [IO.File]::Move($tmp, $path) }
    } finally {
        if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) }
    }
}

function Get-WbTraeCredentials([string]$DbPath) {
    $path = Get-WbTraeCredentialPath $DbPath
    if (-not [IO.File]::Exists($path)) { return $null }
    $raw = [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8) | ConvertFrom-Json
    if (-not $raw -or -not $raw.email -or -not $raw.protectedPassword) { return $null }
    $password = ''
    try { $password = Unprotect-WbTraeSecret ([string]$raw.protectedPassword) }
    catch { throw '本机保存的 TRAE 凭据无法解密（可能更换了 Windows 用户），请重新输入账号密码。' }
    if ([string]::IsNullOrEmpty($password)) { return $null }
    return [pscustomobject]@{
        BaseUrl    = (Resolve-WbTraeApiBaseUrl ([string]$raw.baseUrl))
        Email      = ([string]$raw.email).Trim()
        Password   = $password
        UpdatedUtc = [string]$raw.updatedUtc
    }
}

function Get-WbTraeCredentialSummary([string]$DbPath) {
    $path = Get-WbTraeCredentialPath $DbPath
    if (-not [IO.File]::Exists($path)) { return $null }
    try {
        $raw = [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8) | ConvertFrom-Json
        if (-not $raw -or -not $raw.email -or -not $raw.protectedPassword) { return $null }
        return [pscustomobject]@{
            BaseUrl    = if ($raw.baseUrl) { [string]$raw.baseUrl } else { 'https://console.enterprise.trae.cn' }
            Email      = ([string]$raw.email).Trim()
            UpdatedUtc = [string]$raw.updatedUtc
        }
    } catch { return $null }
}

function Test-WbTraeCredentials([string]$DbPath) {
    return ($null -ne (Get-WbTraeCredentialSummary $DbPath))
}

function Remove-WbTraeCredentials([string]$DbPath) {
    $path = Get-WbTraeCredentialPath $DbPath
    if ([IO.File]::Exists($path)) { [IO.File]::Delete($path) }
}

function Set-WbTraeApiStep($Progress, [string]$Step) {
    if ($null -eq $Progress) { return }
    [Threading.Monitor]::Enter($Progress.SyncRoot)
    try {
        if ($Progress.Cancel) { throw '已取消同步' }
        if ($Step) { $Progress.Step = $Step }
    } finally { [Threading.Monitor]::Exit($Progress.SyncRoot) }
}

function Import-WbTraeSetCookieHeaders([string[]]$SetCookieHeaders, [Uri]$RequestUri, [System.Net.CookieContainer]$Cookies) {
    if (-not $SetCookieHeaders -or $null -eq $Cookies) { return }
    $nowUtc = [datetimeoffset]::UtcNow
    foreach ($header in @($SetCookieHeaders)) {
        if (-not $header) { continue }
        $parts = @($header -split ';')
        if ($parts.Count -eq 0) { continue }
        $pair = $parts[0] -split '=', 2
        if ($pair.Count -ne 2) { continue }
        $name = $pair[0].Trim()
        $value = $pair[1].Trim()
        if (-not $name) { continue }

        $domain = $RequestUri.Host
        $path = '/'
        $expired = $false
        for ($i = 1; $i -lt $parts.Count; $i++) {
            $attr = $parts[$i].Trim()
            if (-not $attr) { continue }
            $kv = $attr -split '=', 2
            $attrName = $kv[0].Trim().ToLowerInvariant()
            $attrVal = if ($kv.Count -eq 2) { $kv[1].Trim() } else { '' }
            switch ($attrName) {
                'domain' {
                    $cleanDom = $attrVal.TrimStart('.')
                    if ($cleanDom -and ($RequestUri.Host -ieq $cleanDom -or $RequestUri.Host.EndsWith('.' + $cleanDom, [StringComparison]::OrdinalIgnoreCase))) {
                        $domain = $cleanDom
                    }
                }
                'path' {
                    if ($attrVal) { $path = $attrVal }
                }
                'max-age' {
                    $maxAge = 0L
                    if ([long]::TryParse($attrVal, [ref]$maxAge) -and $maxAge -le 0) { $expired = $true }
                }
                'expires' {
                    # 服务端可能返回超长年份（如 58992，超过 .NET DateTime.MaxValue 9999）；
                    # .NET CookieContainer 会因此静默丢弃该 Cookie，这里只对明确已过期的年份判失效。
                    $yearMatch = [regex]::Match($attrVal, '\b(\d{4,5})\b')
                    if ($yearMatch.Success) {
                        $year = [int]$yearMatch.Groups[1].Value
                        if ($year -lt 9999) {
                            $parsedDate = [datetimeoffset]::MinValue
                            if ([datetimeoffset]::TryParse($attrVal, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$parsedDate)) {
                                if ($parsedDate -le $nowUtc) { $expired = $true }
                            }
                        }
                    }
                }
            }
        }
        if ($expired -or [string]::IsNullOrEmpty($value)) { continue }
        try {
            $cookie = New-Object System.Net.Cookie($name, $value, $path, $domain)
            $Cookies.Add($cookie)
        } catch { }
    }
}

function Import-WbTraeResponseCookies([System.Net.HttpWebResponse]$Response, [Uri]$RequestUri, [System.Net.CookieContainer]$Cookies) {
    if ($null -eq $Response -or $null -eq $Cookies) { return }
    $rawHeaders = $Response.Headers.GetValues('Set-Cookie')
    if (-not $rawHeaders) { return }
    Import-WbTraeSetCookieHeaders -SetCookieHeaders $rawHeaders -RequestUri $RequestUri -Cookies $Cookies
}

function Invoke-WbTraeApiPost([string]$Url, $Body, [System.Net.CookieContainer]$Cookies, [int]$TimeoutMs = 30000) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $request = [System.Net.HttpWebRequest]::Create($Url)
    $request.Method = 'POST'
    $request.ContentType = 'application/json; charset=utf-8'
    $request.Accept = 'application/json'
    $request.Timeout = $TimeoutMs
    $request.ReadWriteTimeout = $TimeoutMs
    $request.CookieContainer = $Cookies
    $request.UserAgent = 'PersonalWorkbench/1.0'
    $json = ConvertTo-Json -InputObject $Body -Compress -Depth 8
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $request.ContentLength = $bytes.Length
    $reqStream = $request.GetRequestStream()
    try { $reqStream.Write($bytes, 0, $bytes.Length) } finally { $reqStream.Dispose() }
    try {
        $response = $request.GetResponse()
    } catch [System.Net.WebException] {
        $errResp = $_.Exception.Response
        if ($errResp) {
            try {
                $statusCode = [int]$errResp.StatusCode
                $errReader = New-Object IO.StreamReader($errResp.GetResponseStream(), [Text.Encoding]::UTF8)
                try { $errBody = $errReader.ReadToEnd() } finally { $errReader.Dispose() }
                if ($errBody) {
                    try {
                        $parsed = $errBody | ConvertFrom-Json
                        if ($parsed.message) { throw ("TRAE 接口返回错误（HTTP $statusCode）：" + [string]$parsed.message) }
                    } catch {
                        if ($_.Exception.Message -like 'TRAE 接口返回错误*') { throw }
                    }
                }
                throw "TRAE 接口请求失败（HTTP $statusCode）。"
            } finally { $errResp.Dispose() }
        }
        throw ('无法连接 TRAE 接口：' + $_.Exception.Message)
    }
    try {
        Import-WbTraeResponseCookies -Response $response -RequestUri $request.RequestUri -Cookies $Cookies
        $reader = New-Object IO.StreamReader($response.GetResponseStream(), [Text.Encoding]::UTF8)
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $response.Dispose() }
    if (-not $text) { throw 'TRAE 接口返回空响应。' }
    try { return ($text | ConvertFrom-Json) }
    catch { throw 'TRAE 接口返回了无法解析的数据格式。' }
}

function ConvertTo-WbTraeApiNullableLong($Value) {
    if ($null -eq $Value) { return $null }
    $text = ([string]$Value).Trim()
    if ($text -eq '' -or $text -eq '-') { return $null }
    $parsed = [long]0
    if ([long]::TryParse($text, [Globalization.NumberStyles]::Integer, [Globalization.CultureInfo]::InvariantCulture, [ref]$parsed)) {
        return $parsed
    }
    $dec = [decimal]0
    if ([decimal]::TryParse($text, [Globalization.NumberStyles]::Number, [Globalization.CultureInfo]::InvariantCulture, [ref]$dec)) {
        return [long][Math]::Truncate($dec)
    }
    return $null
}

function Get-WbTraeApiField($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    if ($Object -is [System.Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $null
    }
    $prop = $Object.PSObject.Properties[$Name]
    if ($prop) { return $prop.Value }
    return $null
}

function ConvertFrom-WbTraeApiItems([object[]]$Items) {
    $rows = New-Object 'System.Collections.Generic.List[object]'
    $cueSum = [long]0
    $hasCue = $false
    foreach ($item in @($Items)) {
        if ($null -eq $item) { continue }
        $reqTime = ConvertTo-WbTraeApiNullableLong (Get-WbTraeApiField $item 'request_time')
        if ($null -eq $reqTime -or $reqTime -le 0) { continue }
        $dto = [datetimeoffset]::FromUnixTimeSeconds($reqTime)
        $sceneRaw = Get-WbTraeApiField $item 'scene'
        $scene = if ($null -ne $sceneRaw) { ([string]$sceneRaw).Trim().ToLowerInvariant() } else { '' }
        $isCue = ($scene -eq 'cue')

        $displayName = Get-WbTraeApiField $item 'display_name'
        $modelName = Get-WbTraeApiField $item 'model_name'
        $model = if ($displayName -and ([string]$displayName).Trim() -ne '-' -and ([string]$displayName).Trim() -ne '') {
            ([string]$displayName).Trim()
        } elseif ($modelName -and ([string]$modelName).Trim() -ne '-' -and ([string]$modelName).Trim() -ne '') {
            ([string]$modelName).Trim()
        } elseif ($isCue) {
            'CUE'
        } else {
            'unknown'
        }

        $tokensUsage = ConvertTo-WbTraeApiNullableLong (Get-WbTraeApiField $item 'tokens_usage')
        $discountedTokens = ConvertTo-WbTraeApiNullableLong (Get-WbTraeApiField $item 'discounted_tokens_usage')
        $inputTokens = ConvertTo-WbTraeApiNullableLong (Get-WbTraeApiField $item 'input_tokens')
        $outputTokens = ConvertTo-WbTraeApiNullableLong (Get-WbTraeApiField $item 'output_tokens')
        $cacheRead = ConvertTo-WbTraeApiNullableLong (Get-WbTraeApiField $item 'cache_input_tokens')
        $cacheWrite = ConvertTo-WbTraeApiNullableLong (Get-WbTraeApiField $item 'cache_storage_tokens')

        if ($null -eq $tokensUsage) {
            if ($null -ne $discountedTokens) { $tokensUsage = $discountedTokens }
            elseif ($null -ne $inputTokens -or $null -ne $outputTokens) {
                $tokensUsage = ([long]$inputTokens) + ([long]$outputTokens)
            } else { continue }
        }

        $sidRaw = Get-WbTraeApiField $item 'session_id'
        $sid = if ($null -ne $sidRaw -and ([string]$sidRaw).Trim() -ne '' -and ([string]$sidRaw).Trim() -ne '-') { ([string]$sidRaw).Trim() } else { $null }
        $appRaw = Get-WbTraeApiField $item 'app'
        $client = if ($null -ne $appRaw -and ([string]$appRaw).Trim() -ne '' -and ([string]$appRaw).Trim() -ne '-') { ([string]$appRaw).Trim() } else { $null }

        if ($isCue) {
            $hasCue = $true
            $cueSum += [long]$tokensUsage
            $rows.Add([ordered]@{
                TimestampUtc     = ConvertTo-WbUsageUtc $dto
                Id               = $sid
                Model            = $model
                Client           = $client
                Source           = 'CUE 补全'
                TotalTokens      = [long]$tokensUsage
                RequestCount     = $null
                InputTokens      = $inputTokens
                OutputTokens     = $outputTokens
                CacheReadTokens  = $cacheRead
                CacheWriteTokens = $cacheWrite
                OriginalTokens   = $null
                OriginalInput    = $null
                OriginalOutput   = $null
                OriginalRead     = $null
                OriginalWrite    = $null
            })
        } else {
            $callCount = ConvertTo-WbTraeApiNullableLong (Get-WbTraeApiField $item 'model_call_count')
            $billingSource = Get-WbTraeApiField $item 'billing_source'
            $srcRaw = Get-WbTraeApiField $item 'source'
            $source = if ($billingSource -and ([string]$billingSource).Trim() -ne '' -and ([string]$billingSource).Trim() -ne '-') {
                ([string]$billingSource).Trim()
            } elseif ($srcRaw -and ([string]$srcRaw).Trim() -ne '' -and ([string]$srcRaw).Trim() -ne '-') {
                ([string]$srcRaw).Trim()
            } else {
                '基础用量'
            }
            $officialTotal = if ($null -ne $discountedTokens) { [long]$discountedTokens } else { [long]$tokensUsage }
            $rows.Add([ordered]@{
                TimestampUtc     = ConvertTo-WbUsageUtc $dto
                Id               = $sid
                Model            = $model
                Client           = $client
                Source           = $source
                TotalTokens      = $officialTotal
                RequestCount     = $callCount
                InputTokens      = $inputTokens
                OutputTokens     = $outputTokens
                CacheReadTokens  = $cacheRead
                CacheWriteTokens = $cacheWrite
                OriginalTokens   = [string]$tokensUsage
                OriginalInput    = $(if ($null -ne $inputTokens) { [string]$inputTokens } else { $null })
                OriginalOutput   = $(if ($null -ne $outputTokens) { [string]$outputTokens } else { $null })
                OriginalRead     = $(if ($null -ne $cacheRead) { [string]$cacheRead } else { $null })
                OriginalWrite    = $(if ($null -ne $cacheWrite) { [string]$cacheWrite } else { $null })
            })
        }
    }
    return @{
        Rows      = $rows.ToArray()
        CueTokens = $(if ($hasCue) { $cueSum } else { $null })
    }
}

function Invoke-WbTraeApiSync(
    [string]$DbPath,
    [switch]$Automatic,
    $Progress = $null,
    [string]$Email = '',
    [string]$Password = '',
    [string]$BaseUrl = '',
    [datetimeoffset]$Now = [datetimeoffset]::Now
) {
    Set-WbTraeApiStep $Progress 'ApiLogin'
    $creds = $null
    if ($Email -and $Password) {
        $creds = [pscustomobject]@{
            BaseUrl  = (Resolve-WbTraeApiBaseUrl $BaseUrl)
            Email    = $Email.Trim()
            Password = $Password
        }
    } else {
        $creds = Get-WbTraeCredentials $DbPath
    }
    if (-not $creds) {
        if ($Automatic) { throw '未配置 TRAE 账号密码，无法自动同步。' }
        return @{ NeedsLogin = $true }
    }

    $usageDir = Split-Path -Parent $DbPath
    [void][IO.Directory]::CreateDirectory($usageDir)
    $lock = [IO.File]::Open((Join-Path $usageDir 'trae-sync.lock'), 'OpenOrCreate', 'Write', 'None')
    try {
        $cookies = New-Object System.Net.CookieContainer
        $loginUrl = $creds.BaseUrl + '/trae/gtm/tob/api/v1/account/login'
        $loginResp = Invoke-WbTraeApiPost -Url $loginUrl -Body @{ Email = $creds.Email; Password = $creds.Password } -Cookies $cookies -TimeoutMs 30000
        if ($null -eq $loginResp -or $loginResp.code -ne 0) {
            $msg = if ($loginResp -and $loginResp.message) { [string]$loginResp.message } else { '邮箱或密码错误，或账号不支持密码直登' }
            throw ("TRAE 登录失败（需要重新登录）：$msg")
        }

        Set-WbTraeApiStep $Progress 'ApiFetch'
        $zone = [timespan]::FromHours(8)
        $beijingNow = $Now.ToOffset($zone)
        $today = $beijingNow.Date
        $startDto = [datetimeoffset]::new($today.AddDays(-29), $zone)
        $endMs = $beijingNow.ToUnixTimeMilliseconds()
        # 接口时间窗口上限 30 天，保证 end - start 严格在 30 天以内。
        $maxWindowMs = 29L * 86400000L + 86000000L
        $startMs = [Math]::Max($startDto.ToUnixTimeMilliseconds(), $endMs - $maxWindowMs)
        $detailUrl = $creds.BaseUrl + '/trae/gtm/tob/api/v1/config/get_user_token_usage_detail'
        $detailResp = Invoke-WbTraeApiPost -Url $detailUrl -Body @{ start_time = $startMs; end_time = $endMs } -Cookies $cookies -TimeoutMs 60000
        if ($null -eq $detailResp -or $detailResp.code -ne 0) {
            # 若服务端对边界更严，自动回退到 29 天整窗重试一次。
            $fallbackStartMs = $endMs - 29L * 86400000L
            if ($fallbackStartMs -gt $startMs) {
                $detailResp = Invoke-WbTraeApiPost -Url $detailUrl -Body @{ start_time = $fallbackStartMs; end_time = $endMs } -Cookies $cookies -TimeoutMs 60000
            }
        }
        if ($null -eq $detailResp -or $detailResp.code -ne 0) {
            $msg = if ($detailResp -and $detailResp.message) { [string]$detailResp.message } else { '未知接口错误' }
            throw ("查询 TRAE 用量明细失败：$msg")
        }

        Set-WbTraeApiStep $Progress 'Save'
        . (Join-Path $PSScriptRoot 'UsageTraeStore.ps1')
        $items = @($detailResp.items)
        $converted = ConvertFrom-WbTraeApiItems -Items $items
        $rows = @($converted.Rows)
        $todayStr = $today.ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
        $exportedUtc = [datetimeoffset]::UtcNow.ToString('o')

        $totalTokens = 0L
        $calls = $null
        foreach ($row in $rows) {
            $totalTokens += (Get-WbTraeActualTokens $row)
            if ($null -ne $row.RequestCount) { $calls = [long]$calls + [long]$row.RequestCount }
        }
        $billableTokens = Get-WbTraeBillableTokens $totalTokens

        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            $sigRaw = "api|$todayStr|$($rows.Count)|$totalTokens|$calls"
            $signature = [Convert]::ToBase64String($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($sigRaw)))
        } finally { $sha.Dispose() }

        $existing = Get-WbTraeReport $DbPath
        $report = @{
            rows        = $rows
            periods     = $(if ($existing -and $existing.periods) { $existing.periods } else { @() })
            limits      = $(if ($existing -and $existing.limits) { $existing.limits } else { @() })
            exportedUtc = $exportedUtc
            date        = $todayStr
            signature   = $signature
            syncSource  = 'api'
        }
        $quota = @{
            Used            = $(if ($existing) { $existing.used } else { $null })
            Total           = $(if ($existing) { $existing.total } else { $null })
            PeriodStart     = $(if ($existing) { $existing.periodStart } else { $null })
            PeriodEnd       = $(if ($existing) { $existing.periodEnd } else { $null })
            ResetDate       = $(if ($existing) { $existing.resetDate } else { $null })
            CueTokens       = $(if ($null -ne $converted.CueTokens) { $converted.CueTokens } elseif ($existing) { $existing.cueTokens } else { $null })
            Models          = $(if ($existing -and $existing.models) { $existing.models } else { @() })
            Overage         = $(if ($existing -and $existing.overage) { $existing.overage } else { @() })
            OveragePanel    = $(if ($existing) { $existing.overagePanel } else { $null })
            EnterprisePanel = $(if ($existing) { $existing.enterprisePanel } else { $null })
            SkipSnapshot    = $true
        }
        Save-WbTraeReport $DbPath $report $quota

        return @{
            NeedsLogin     = $false
            Downloaded     = $true
            SyncMode       = 'api'
            RowCount       = $rows.Count
            TotalTokens    = $totalTokens
            BillableTokens = $billableTokens
            Calls          = $calls
            Used           = $quota.Used
            Total          = $quota.Total
            Models         = $quota.Models
        }
    } finally {
        $lock.Dispose()
    }
}
