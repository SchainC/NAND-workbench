using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Usage.Storage;

namespace Workbench.Core.Usage.Sync
{
    public sealed class TraeSyncService : ITraeSyncService
    {
        internal const string TraeExportResourceName = "Workbench.Core.Usage.Sync.TraeExport.js";

        private const string UsagePageUrl = "https://console.enterprise.trae.cn/personal/usage?usageTab=usage";
        private const string UsagePagePrefix = "https://console.enterprise.trae.cn/personal/usage";
        private const long MaxWindowMs = 29L * 86400000L + 86000000L;
        private const long FallbackWindowMs = 29L * 86400000L;
        private const uint AssocFlagRemapRunDll = 0x1000;
        private const uint AssocStrExecutable = 2;

        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static readonly Regex CookieYearRegex = new Regex(@"\b(\d{4,5})\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex QuotaRegex = new Regex(@"总用量\s*[￥¥]\s*([\d,.]+)\s*\|\s*[￥¥]\s*([\d,.]+)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex PeriodRegex = new Regex(@"模型消耗统计区间：([^，\r\n]+)，席位额度将于\s*([^\s]+)\s*重置", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex PeriodSplitRegex = new Regex(@"\s+至\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex ModelLineRegex = new Regex(@"(?m)^\s*([^\r\n￥¥]+?)\s*[￥¥]\s*([\d,.]+)\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex CueTotalRegex = new Regex(@"CUE 总消耗\s*([\d,]+)\s*Token", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex DigitsOnlyRegex = new Regex(@"\A\d+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex LoginUrlRegex = new Regex(@"/login|/auth|/sso", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private readonly IUsageStore _store;
        private readonly ITraeCredentialStore _credentialStore;
        private readonly HttpMessageHandler? _httpMessageHandler;

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int AssocQueryStringW(
            uint flags,
            uint query,
            string association,
            string verb,
            StringBuilder? output,
            ref uint length);

        public TraeSyncService(IUsageStore store, ITraeCredentialStore credentialStore)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        }

        public TraeSyncService(
            IUsageStore store,
            ITraeCredentialStore credentialStore,
            HttpMessageHandler httpMessageHandler)
            : this(store, credentialStore)
        {
            _httpMessageHandler = httpMessageHandler ?? throw new ArgumentNullException(nameof(httpMessageHandler));
        }

        public async Task<TraeSyncResult> SyncApiAsync(
            string dbPath,
            bool automatic = false,
            string? email = null,
            string? password = null,
            string? baseUrl = null,
            DateTimeOffset? now = null,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("ApiLogin");

            TraeCredentials? creds;
            if (!string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(password))
            {
                creds = new TraeCredentials
                {
                    BaseUrl = _credentialStore.ResolveBaseUrl(baseUrl),
                    Email = email.Trim(),
                    Password = password
                };
            }
            else
            {
                creds = _credentialStore.LoadCredentials(dbPath);
            }

            if (creds == null)
            {
                if (automatic)
                {
                    throw new InvalidOperationException("未配置 TRAE 账号密码，无法自动同步。");
                }

                return new TraeSyncResult { NeedsLogin = true };
            }

            using FileStream lockStream = AcquireSyncLock(dbPath);
            var cookies = new CookieContainer();

            using HttpClientHandler? ownedHandler = _httpMessageHandler == null
                ? new HttpClientHandler { UseCookies = false }
                : null;
            using var httpClient = new HttpClient(
                _httpMessageHandler ?? ownedHandler!,
                disposeHandler: false);

            string loginUrl = creds.BaseUrl + "/trae/gtm/tob/api/v1/account/login";
            using (JsonDocument loginResp = await PostJsonAsync(
                httpClient,
                loginUrl,
                new Dictionary<string, object?>
                {
                    ["Email"] = creds.Email,
                    ["Password"] = creds.Password
                },
                cookies,
                TimeSpan.FromSeconds(30),
                cancellationToken).ConfigureAwait(false))
            {
                if (!IsApiSuccess(loginResp.RootElement))
                {
                    string message = GetApiMessage(loginResp.RootElement) ?? "邮箱或密码错误，或账号不支持密码直登";
                    throw new InvalidOperationException($"TRAE 登录失败（需要重新登录）：{message}");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("ApiFetch");

            DateTimeOffset beijingNow = (now ?? DateTimeOffset.Now).ToOffset(UsageStore.BeijingOffset);
            DateTime today = beijingNow.Date;
            var startDto = new DateTimeOffset(today.AddDays(-29), UsageStore.BeijingOffset);
            long endMs = beijingNow.ToUnixTimeMilliseconds();
            // Keep end - start strictly inside the API's 30-day ceiling.
            long startMs = Math.Max(startDto.ToUnixTimeMilliseconds(), endMs - MaxWindowMs);
            string detailUrl = creds.BaseUrl + "/trae/gtm/tob/api/v1/config/get_user_token_usage_detail";

            JsonDocument detailResp = await PostJsonAsync(
                httpClient,
                detailUrl,
                new Dictionary<string, object?>
                {
                    ["start_time"] = startMs,
                    ["end_time"] = endMs
                },
                cookies,
                TimeSpan.FromSeconds(60),
                cancellationToken).ConfigureAwait(false);

            try
            {
                if (!IsApiSuccess(detailResp.RootElement))
                {
                    long fallbackStartMs = endMs - FallbackWindowMs;
                    if (fallbackStartMs > startMs)
                    {
                        detailResp.Dispose();
                        detailResp = await PostJsonAsync(
                            httpClient,
                            detailUrl,
                            new Dictionary<string, object?>
                            {
                                ["start_time"] = fallbackStartMs,
                                ["end_time"] = endMs
                            },
                            cookies,
                            TimeSpan.FromSeconds(60),
                            cancellationToken).ConfigureAwait(false);
                    }
                }

                if (!IsApiSuccess(detailResp.RootElement))
                {
                    string message = GetApiMessage(detailResp.RootElement) ?? "未知接口错误";
                    throw new InvalidOperationException($"查询 TRAE 用量明细失败：{message}");
                }

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report("Save");

                JsonElement itemsElement = default;
                bool hasItems = detailResp.RootElement.TryGetProperty("items", out itemsElement)
                    && itemsElement.ValueKind == JsonValueKind.Array;
                (List<TraeReportRow> rows, long? cueTokens) = hasItems
                    ? ConvertFromApiItems(itemsElement)
                    : (new List<TraeReportRow>(), null);

                string todayStr = today.ToString("yyyy-MM-dd", Invariant);
                string exportedUtc = DateTimeOffset.UtcNow.ToString("o", Invariant);

                long totalTokens = 0L;
                long? calls = null;
                foreach (TraeReportRow row in rows)
                {
                    totalTokens += UsageStore.GetActualTokens(row);
                    if (row.RequestCount.HasValue)
                    {
                        calls = (calls ?? 0L) + row.RequestCount.Value;
                    }
                }

                decimal? billableTokens = UsageStore.GetBillableTokens(totalTokens);
                string sigRaw = $"api|{todayStr}|{rows.Count}|{totalTokens}|{calls}";
                string signature = Convert.ToBase64String(SHA256.HashData(StrictUtf8.GetBytes(sigRaw)));

                TraeReportPayload? existing = _store.GetTraeReport(dbPath);
                var payload = new TraeReportPayload
                {
                    Used = existing?.Used,
                    Total = existing?.Total,
                    PeriodStart = existing?.PeriodStart,
                    PeriodEnd = existing?.PeriodEnd,
                    ResetDate = existing?.ResetDate,
                    CueTokens = cueTokens ?? existing?.CueTokens,
                    Models = existing?.Models ?? new List<TraeBillingModelItem>(),
                    Overage = existing?.Overage ?? new List<Dictionary<string, object?>>(),
                    OveragePanel = existing?.OveragePanel,
                    EnterprisePanel = existing?.EnterprisePanel,
                    ExportedUtc = exportedUtc,
                    Date = todayStr,
                    Signature = signature,
                    SyncSource = "api",
                    Periods = existing?.Periods ?? new List<Dictionary<string, string?>>(),
                    Limits = existing?.Limits ?? new List<Dictionary<string, string?>>(),
                    Rows = rows,
                    SkipSnapshot = true
                };

                _store.SaveTraeReport(dbPath, payload, skipSnapshot: true);

                return new TraeSyncResult
                {
                    NeedsLogin = false,
                    Downloaded = true,
                    SyncMode = "api",
                    RowCount = rows.Count,
                    TotalTokens = totalTokens,
                    BillableTokens = billableTokens,
                    Calls = calls,
                    Used = payload.Used,
                    Total = payload.Total,
                    Models = payload.Models
                };
            }
            finally
            {
                detailResp.Dispose();
            }
        }

        public async Task<TraeSyncResult> SyncBrowserAsync(
            string dbPath,
            bool automatic = false,
            bool interactive = false,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (automatic && interactive)
            {
                throw new InvalidOperationException("后台检查不能打开登录窗口。");
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(interactive ? "Open" : "Check");

            string fullDbPath = Path.GetFullPath(dbPath);
            string usageDir = Path.GetDirectoryName(fullDbPath)
                ?? throw new ArgumentException("DbPath must include a directory.", nameof(dbPath));
            using FileStream lockStream = AcquireSyncLock(fullDbPath);
            string browserPath = ResolveDefaultBrowserPath();
            string profileDir = Path.Combine(
                usageDir,
                "trae-browser-profile",
                Path.GetFileNameWithoutExtension(browserPath));
            Directory.CreateDirectory(profileDir);

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            string? devToolsBase = null;

            try
            {
                PageReadResult? pageData = null;
                if (!interactive)
                {
                    devToolsBase = await OpenBrowserWindowAsync(httpClient, browserPath, profileDir, visible: false, cancellationToken).ConfigureAwait(false);
                    pageData = await WaitForPageDataAsync(httpClient, devToolsBase, visible: false, progress, cancellationToken).ConfigureAwait(false);
                }

                if (pageData == null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (automatic)
                    {
                        throw new InvalidOperationException("TRAE 需要重新登录，请点击同步。");
                    }

                    if (progress != null && !interactive)
                    {
                        return new TraeSyncResult { NeedsLogin = true };
                    }

                    if (devToolsBase != null)
                    {
                        await CloseBrowserWindowAsync(httpClient, devToolsBase).ConfigureAwait(false);
                    }

                    devToolsBase = await OpenBrowserWindowAsync(httpClient, browserPath, profileDir, visible: true, cancellationToken).ConfigureAwait(false);
                    progress?.Report("Login");
                    pageData = await WaitForPageDataAsync(httpClient, devToolsBase, visible: true, progress, cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("等待登录超时。请重新打开专用窗口，登录后进入「个人用量 → 用量管理」。");
                }

                progress?.Report("Select");
                TraeReportPayload quota = pageData.Quota;
                JsonElement pageInfo = await InvokePageActionAsync(pageData.PageWsUrl, "select", 0, cancellationToken).ConfigureAwait(false);

                string? overageText = ReadOptionalString(pageInfo, "overage");
                string? enterpriseText = ReadOptionalString(pageInfo, "enterprise");
                string firstRow = ReadOptionalString(pageInfo, "first") ?? string.Empty;

                quota.OveragePanel = overageText != null
                    ? new Dictionary<string, object?>(StringComparer.Ordinal) { ["text"] = overageText }
                    : null;
                quota.EnterprisePanel = enterpriseText != null
                    ? new Dictionary<string, object?>(StringComparer.Ordinal) { ["text"] = enterpriseText }
                    : null;

                string modelUsageJson = JsonSerializer.Serialize(quota.Models);
                string sigRaw = $"{firstRow}|{quota.Used}|{quota.PeriodStart}|{quota.CueTokens}|{quota.Total}|{modelUsageJson}";
                string signature = Convert.ToBase64String(SHA256.HashData(StrictUtf8.GetBytes(sigRaw)));

                TraeReportPayload? existing = _store.GetTraeReport(fullDbPath);
                string today = DateTimeOffset.UtcNow.ToOffset(UsageStore.BeijingOffset).ToString("yyyy-MM-dd", Invariant);

                bool existingOverageMatch = string.Equals(GetPanelText(existing?.OveragePanel), overageText, StringComparison.Ordinal);
                bool existingEnterpriseMatch = string.Equals(GetPanelText(existing?.EnterprisePanel), enterpriseText, StringComparison.Ordinal);

                bool shouldDownload = !automatic
                    || existing == null
                    || !string.Equals(existing.Signature, signature, StringComparison.Ordinal)
                    || !string.Equals(existing.Date, today, StringComparison.Ordinal)
                    || !existingOverageMatch
                    || !existingEnterpriseMatch;

                TraeReportPayload report = existing ?? new TraeReportPayload();
                if (shouldDownload)
                {
                    progress?.Report("Export");
                    string activeDevToolsBase = devToolsBase
                        ?? throw new InvalidOperationException("浏览器连接地址无效。");
                    report = await DownloadAndReadExportAsync(httpClient, activeDevToolsBase, pageData.PageWsUrl, progress, cancellationToken).ConfigureAwait(false);
                    report.Signature = signature;
                    report.Date = today;
                }

                var overage = new List<Dictionary<string, object?>>();
                foreach (Dictionary<string, string?> period in report.Periods)
                {
                    overage.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["period"] = period.TryGetValue("周期", out string? p) ? p : null,
                        ["amount"] = period.TryGetValue("超额会话金额消耗", out string? a) ? a : null,
                        ["tokens"] = period.TryGetValue("超额会话Token消耗", out string? t) ? t : null
                    });
                }

                report.Unit = "元";
                report.Used = quota.Used;
                report.Total = quota.Total;
                report.PeriodStart = quota.PeriodStart;
                report.PeriodEnd = quota.PeriodEnd;
                report.ResetDate = quota.ResetDate;
                report.CueTokens = quota.CueTokens;
                report.Models = quota.Models;
                report.Overage = overage;
                report.OveragePanel = quota.OveragePanel;
                report.EnterprisePanel = quota.EnterprisePanel;
                report.SyncSource = "browser";
                report.SkipSnapshot = false;

                progress?.Report("Save");
                _store.SaveTraeReport(fullDbPath, report, skipSnapshot: false);

                long totalTokens = 0L;
                long? calls = null;
                foreach (TraeReportRow row in report.Rows)
                {
                    totalTokens += UsageStore.GetActualTokens(row);
                    if (row.RequestCount.HasValue)
                    {
                        calls = (calls ?? 0L) + row.RequestCount.Value;
                    }
                }

                return new TraeSyncResult
                {
                    NeedsLogin = false,
                    Downloaded = shouldDownload,
                    SyncMode = "browser",
                    RowCount = report.Rows.Count,
                    TotalTokens = totalTokens,
                    BillableTokens = UsageStore.GetBillableTokens(totalTokens),
                    Calls = calls,
                    Used = report.Used,
                    Total = report.Total,
                    Models = report.Models
                };
            }
            finally
            {
                if (devToolsBase != null)
                {
                    await CloseBrowserWindowAsync(httpClient, devToolsBase).ConfigureAwait(false);
                }
            }
        }

        public TraeReportPayload ParsePageText(string pageText)
        {
            if (string.IsNullOrEmpty(pageText))
            {
                throw new InvalidOperationException("未识别到官方用量及周期，请检查账号和页面。");
            }

            Match quota = QuotaRegex.Match(pageText);
            Match period = PeriodRegex.Match(pageText);
            if (!quota.Success || !period.Success)
            {
                throw new InvalidOperationException("未识别到官方用量及周期，请检查账号和页面。");
            }

            string[] parts = PeriodSplitRegex.Split(period.Groups[1].Value);
            if (parts.Length != 2)
            {
                throw new InvalidOperationException("官方页面周期格式发生变化。");
            }

            string section = pageText.Substring(quota.Index + quota.Length);
            int end = section.IndexOf("CUE 用量", StringComparison.Ordinal);
            if (end < 0)
            {
                throw new InvalidOperationException("未找到官方页面的模型列表边界。");
            }

            var models = new List<TraeBillingModelItem>();
            foreach (Match match in ModelLineRegex.Matches(section.Substring(0, end)))
            {
                models.Add(new TraeBillingModelItem
                {
                    Model = match.Groups[1].Value.Trim(),
                    Used = match.Groups[2].Value.Replace(",", string.Empty, StringComparison.Ordinal)
                });
            }

            Match cue = CueTotalRegex.Match(pageText);
            long? cueTokens = cue.Success
                ? long.Parse(cue.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Integer, Invariant)
                : null;

            return new TraeReportPayload
            {
                Unit = "元",
                Used = decimal.Parse(quota.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Number, Invariant),
                Total = decimal.Parse(quota.Groups[2].Value.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Number, Invariant),
                PeriodStart = parts[0],
                PeriodEnd = parts[1],
                ResetDate = period.Groups[2].Value,
                Models = models,
                CueTokens = cueTokens
            };
        }

        internal static FileStream AcquireSyncLock(string dbPath)
        {
            string fullDbPath = Path.GetFullPath(dbPath);
            string usageDir = Path.GetDirectoryName(fullDbPath)
                ?? throw new ArgumentException("DbPath must include a directory.", nameof(dbPath));
            Directory.CreateDirectory(usageDir);
            string lockPath = Path.Combine(usageDir, "trae-sync.lock");
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }

        internal static void ImportSetCookieHeaders(
            IEnumerable<string>? setCookieHeaders,
            Uri requestUri,
            CookieContainer cookies,
            DateTimeOffset? nowUtc = null)
        {
            if (setCookieHeaders == null || cookies == null)
            {
                return;
            }

            DateTimeOffset currentUtc = nowUtc ?? DateTimeOffset.UtcNow;
            foreach (string header in setCookieHeaders)
            {
                if (string.IsNullOrEmpty(header))
                {
                    continue;
                }

                string[] parts = header.Split(';');
                if (parts.Length == 0)
                {
                    continue;
                }

                string[] pair = parts[0].Split('=', 2);
                if (pair.Length != 2)
                {
                    continue;
                }

                string name = pair[0].Trim();
                string value = pair[1].Trim();
                if (name.Length == 0)
                {
                    continue;
                }

                string domain = requestUri.Host;
                string path = "/";
                bool expired = false;

                for (int i = 1; i < parts.Length; i++)
                {
                    string attr = parts[i].Trim();
                    if (attr.Length == 0)
                    {
                        continue;
                    }

                    string[] kv = attr.Split('=', 2);
                    string attrName = kv[0].Trim().ToLowerInvariant();
                    string attrVal = kv.Length == 2 ? kv[1].Trim() : string.Empty;

                    switch (attrName)
                    {
                        case "domain":
                            string cleanDom = attrVal.TrimStart('.');
                            if (cleanDom.Length > 0 &&
                                (string.Equals(requestUri.Host, cleanDom, StringComparison.OrdinalIgnoreCase) ||
                                 requestUri.Host.EndsWith("." + cleanDom, StringComparison.OrdinalIgnoreCase)))
                            {
                                domain = cleanDom;
                            }

                            break;
                        case "path":
                            if (attrVal.Length > 0)
                            {
                                path = attrVal;
                            }

                            break;
                        case "max-age":
                            if (long.TryParse(attrVal, NumberStyles.Integer, Invariant, out long maxAge) && maxAge <= 0)
                            {
                                expired = true;
                            }

                            break;
                        case "expires":
                            // Servers may return far-future years (e.g. 58992) exceeding DateTime.MaxValue (9999).
                            // Do not let CookieContainer silently drop them; only expire years < 9999 that are in the past.
                            Match yearMatch = CookieYearRegex.Match(attrVal);
                            if (yearMatch.Success &&
                                int.TryParse(yearMatch.Groups[1].Value, NumberStyles.Integer, Invariant, out int year) &&
                                year < 9999 &&
                                DateTimeOffset.TryParse(attrVal, Invariant, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsedDate) &&
                                parsedDate <= currentUtc)
                            {
                                expired = true;
                            }

                            break;
                    }
                }

                if (expired || string.IsNullOrEmpty(value))
                {
                    continue;
                }

                try
                {
                    cookies.Add(new Cookie(name, value, path, domain));
                }
                catch (CookieException)
                {
                    // Ignore malformed cookie attributes.
                }
            }
        }

        internal static (List<TraeReportRow> Rows, long? CueTokens) ConvertFromApiItems(JsonElement items)
        {
            var rows = new List<TraeReportRow>();
            long cueSum = 0L;
            bool hasCue = false;

            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                long? reqTime = ReadNullableLong(item, "request_time");
                if (!reqTime.HasValue || reqTime.Value <= 0)
                {
                    continue;
                }

                DateTimeOffset dto = DateTimeOffset.FromUnixTimeSeconds(reqTime.Value);
                string scene = (ReadOptionalString(item, "scene") ?? string.Empty).Trim().ToLowerInvariant();
                bool isCue = string.Equals(scene, "cue", StringComparison.Ordinal);

                string? displayName = CleanToken(ReadOptionalString(item, "display_name"));
                string? modelName = CleanToken(ReadOptionalString(item, "model_name"));
                string model = displayName ?? modelName ?? (isCue ? "CUE" : "unknown");

                long? tokensUsage = ReadNullableLong(item, "tokens_usage");
                long? discountedTokens = ReadNullableLong(item, "discounted_tokens_usage");
                long? inputTokens = ReadNullableLong(item, "input_tokens");
                long? outputTokens = ReadNullableLong(item, "output_tokens");
                long? cacheRead = ReadNullableLong(item, "cache_input_tokens");
                long? cacheWrite = ReadNullableLong(item, "cache_storage_tokens");

                if (!tokensUsage.HasValue)
                {
                    if (discountedTokens.HasValue)
                    {
                        tokensUsage = discountedTokens;
                    }
                    else if (inputTokens.HasValue || outputTokens.HasValue)
                    {
                        tokensUsage = (inputTokens ?? 0L) + (outputTokens ?? 0L);
                    }
                    else
                    {
                        continue;
                    }
                }

                string? sid = CleanToken(ReadOptionalString(item, "session_id"));
                string? client = CleanToken(ReadOptionalString(item, "app"));

                if (isCue)
                {
                    hasCue = true;
                    cueSum += tokensUsage.Value;
                    rows.Add(new TraeReportRow
                    {
                        TimestampUtc = UsageStore.ConvertToUtcString(dto),
                        Id = sid,
                        Model = model,
                        Client = client,
                        Source = "CUE 补全",
                        TotalTokens = tokensUsage.Value,
                        RequestCount = null,
                        InputTokens = inputTokens,
                        OutputTokens = outputTokens,
                        CacheReadTokens = cacheRead,
                        CacheWriteTokens = cacheWrite
                    });
                }
                else
                {
                    long? callCount = ReadNullableLong(item, "model_call_count");
                    string? billingSource = CleanToken(ReadOptionalString(item, "billing_source"));
                    string? rawSource = CleanToken(ReadOptionalString(item, "source"));
                    string source = billingSource ?? rawSource ?? "基础用量";
                    long officialTotal = discountedTokens ?? tokensUsage.Value;

                    rows.Add(new TraeReportRow
                    {
                        TimestampUtc = UsageStore.ConvertToUtcString(dto),
                        Id = sid,
                        Model = model,
                        Client = client,
                        Source = source,
                        TotalTokens = officialTotal,
                        RequestCount = callCount,
                        InputTokens = inputTokens,
                        OutputTokens = outputTokens,
                        CacheReadTokens = cacheRead,
                        CacheWriteTokens = cacheWrite,
                        OriginalTokens = tokensUsage.Value.ToString(Invariant),
                        OriginalInput = inputTokens?.ToString(Invariant),
                        OriginalOutput = outputTokens?.ToString(Invariant),
                        OriginalRead = cacheRead?.ToString(Invariant),
                        OriginalWrite = cacheWrite?.ToString(Invariant)
                    });
                }
            }

            return (rows, hasCue ? cueSum : null);
        }

        internal static string LoadTraeExportScript()
        {
            using Stream? stream = typeof(TraeSyncService).Assembly.GetManifestResourceStream(TraeExportResourceName);
            if (stream == null)
            {
                throw new InvalidOperationException($"Embedded resource missing: {TraeExportResourceName}");
            }

            using var reader = new StreamReader(stream, StrictUtf8);
            return reader.ReadToEnd().Trim();
        }

        internal static Uri ValidateDevToolsWebSocketUrl(string webSocketUrl)
        {
            if (string.IsNullOrWhiteSpace(webSocketUrl) ||
                !Uri.TryCreate(webSocketUrl, UriKind.Absolute, out Uri? uri) ||
                !string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("浏览器连接地址无效。");
            }

            return uri;
        }

        private static async Task<JsonDocument> PostJsonAsync(
            HttpClient httpClient,
            string url,
            Dictionary<string, object?> body,
            CookieContainer cookies,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var uri = new Uri(url);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.ParseAdd("PersonalWorkbench/1.0");

            string cookieHeader = cookies.GetCookieHeader(uri);
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }

            string jsonBody = JsonSerializer.Serialize(body);
            request.Content = new StringContent(jsonBody, StrictUtf8, "application/json");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            HttpResponseMessage response;
            try
            {
                response = await httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("无法连接 TRAE 接口：请求超时。");
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException("无法连接 TRAE 接口：" + ex.Message, ex);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException("无法连接 TRAE 接口：" + ex.Message, ex);
            }

            using (response)
            {
                if (response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies))
                {
                    ImportSetCookieHeaders(setCookies, uri, cookies);
                }

                string text;
                try
                {
                    text = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException("无法连接 TRAE 接口：请求超时。");
                }
                catch (HttpRequestException ex)
                {
                    throw new InvalidOperationException("无法连接 TRAE 接口：" + ex.Message, ex);
                }
                catch (IOException ex)
                {
                    throw new InvalidOperationException("无法连接 TRAE 接口：" + ex.Message, ex);
                }
                if (!response.IsSuccessStatusCode)
                {
                    int statusCode = (int)response.StatusCode;
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        try
                        {
                            using JsonDocument errDoc = JsonDocument.Parse(text);
                            string? message = GetApiMessage(errDoc.RootElement);
                            if (!string.IsNullOrWhiteSpace(message))
                            {
                                throw new InvalidOperationException($"TRAE 接口返回错误（HTTP {statusCode}）：{message}");
                            }
                        }
                        catch (JsonException)
                        {
                            // Fall through to generic status error.
                        }
                    }

                    throw new InvalidOperationException($"TRAE 接口请求失败（HTTP {statusCode}）。");
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    throw new InvalidOperationException("TRAE 接口返回空响应。");
                }

                try
                {
                    return JsonDocument.Parse(text);
                }
                catch (JsonException ex)
                {
                    throw new InvalidOperationException("TRAE 接口返回了无法解析的数据格式。", ex);
                }
            }
        }

        private static string ResolveDefaultBrowserPath()
        {
            uint length = 0;
            _ = AssocQueryStringW(AssocFlagRemapRunDll, AssocStrExecutable, "https", "open", null, ref length);
            if (length == 0)
            {
                throw new InvalidOperationException("无法读取 Windows 的默认 HTTPS 浏览器，请检查系统默认应用设置。");
            }

            var buffer = new StringBuilder((int)length);
            int status = AssocQueryStringW(AssocFlagRemapRunDll, AssocStrExecutable, "https", "open", buffer, ref length);
            string path = buffer.ToString();
            if (status != 0 || !File.Exists(path))
            {
                throw new InvalidOperationException("找不到 Windows 默认浏览器的程序文件。");
            }

            string fileName = Path.GetFileName(path);
            if (!string.Equals(fileName, "chrome.exe", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(fileName, "msedge.exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("当前默认浏览器暂不支持自动同步。可点击「查看官方用量」并手工录入，或将 Chrome 或 Edge 设为默认浏览器。");
            }

            return path;
        }

        private sealed class PageReadResult
        {
            public string PageWsUrl { get; init; } = string.Empty;
            public TraeReportPayload Quota { get; init; } = new TraeReportPayload();
        }

        private static async Task<string> OpenBrowserWindowAsync(
            HttpClient httpClient,
            string browserPath,
            string profileDir,
            bool visible,
            CancellationToken cancellationToken)
        {
            string portFile = Path.Combine(profileDir, "DevToolsActivePort");
            string? port = null;
            if (File.Exists(portFile))
            {
                try
                {
                    string[] lines = File.ReadAllLines(portFile, StrictUtf8);
                    if (lines.Length >= 2 && DigitsOnlyRegex.IsMatch(lines[0]))
                    {
                        string candidate = lines[0];
                        string versionJson = await httpClient.GetStringAsync($"http://127.0.0.1:{candidate}/json/version", cancellationToken).ConfigureAwait(false);
                        using JsonDocument versionDoc = JsonDocument.Parse(versionJson);
                        string? ws = ReadOptionalString(versionDoc.RootElement, "webSocketDebuggerUrl");
                        if (string.Equals(ws, $"ws://127.0.0.1:{candidate}{lines[1]}", StringComparison.Ordinal))
                        {
                            port = candidate;
                        }
                    }
                }
                catch
                {
                    // Stale port file; fall through to launching a new browser window.
                }
            }

            if (port == null)
            {
                if (File.Exists(portFile))
                {
                    File.Delete(portFile);
                }

                var psi = new ProcessStartInfo
                {
                    FileName = browserPath,
                    UseShellExecute = false,
                    CreateNoWindow = !visible
                };
                psi.ArgumentList.Add("--remote-debugging-port=0");
                psi.ArgumentList.Add("--user-data-dir=" + profileDir);
                psi.ArgumentList.Add("--no-first-run");
                psi.ArgumentList.Add("--disable-extensions");
                psi.ArgumentList.Add("--new-window");
                if (!visible)
                {
                    psi.ArgumentList.Add("--headless=new");
                    psi.ArgumentList.Add("--window-size=1680,1100");
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                }

                psi.ArgumentList.Add(UsagePageUrl);

                Process.Start(psi);

                for (int i = 0; i < 40 && port == null; i++)
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                    if (File.Exists(portFile))
                    {
                        try
                        {
                            string[] lines = File.ReadAllLines(portFile, StrictUtf8);
                            if (lines.Length > 0 && DigitsOnlyRegex.IsMatch(lines[0]))
                            {
                                port = lines[0];
                            }
                        }
                        catch
                        {
                            // Retry while browser writes the port file.
                        }
                    }
                }

                if (port == null)
                {
                    throw new InvalidOperationException("浏览器启动失败，请关闭工作台用量登录窗口后重试。");
                }
            }

            return $"http://127.0.0.1:{port}";
        }

        private static async Task CloseBrowserWindowAsync(HttpClient httpClient, string devToolsBase)
        {
            try
            {
                string versionJson = await httpClient.GetStringAsync(devToolsBase + "/json/version").ConfigureAwait(false);
                using JsonDocument versionDoc = JsonDocument.Parse(versionJson);
                string? wsUrl = ReadOptionalString(versionDoc.RootElement, "webSocketDebuggerUrl");
                if (!string.IsNullOrEmpty(wsUrl))
                {
                    try
                    {
                        _ = await InvokeDevToolsAsync(wsUrl, "Browser.close", new Dictionary<string, object?>(), null, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Browser may close socket before reply arrives.
                    }

                    DateTime deadline = DateTime.UtcNow.AddSeconds(3);
                    while (DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                        string currentJson = await httpClient.GetStringAsync(devToolsBase + "/json/version").ConfigureAwait(false);
                        using JsonDocument currentDoc = JsonDocument.Parse(currentJson);
                        string? currentWs = ReadOptionalString(currentDoc.RootElement, "webSocketDebuggerUrl");
                        if (!string.Equals(currentWs, wsUrl, StringComparison.Ordinal))
                        {
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Endpoint stopped as expected.
            }
        }

        private async Task<PageReadResult?> WaitForPageDataAsync(
            HttpClient httpClient,
            string devToolsBase,
            bool visible,
            IProgress<string>? progress,
            CancellationToken cancellationToken)
        {
            int limit = visible ? 150 : 22;
            const string expression = "JSON.stringify({url:location.href,text:document.querySelector(\"main\")?.innerText || \"\"})";

            for (int attempt = 0; attempt < limit; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string listJson;
                try
                {
                    listJson = await httpClient.GetStringAsync(devToolsBase + "/json/list", cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("用量登录窗口已关闭或浏览器连接失败，请重新点击同步。", ex);
                }

                string? pageWsUrl = null;
                bool sawLogin = false;
                using (JsonDocument listDoc = JsonDocument.Parse(listJson))
                {
                    if (listDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement target in listDoc.RootElement.EnumerateArray())
                        {
                            string? url = ReadOptionalString(target, "url");
                            string? type = ReadOptionalString(target, "type");
                            if (url != null && LoginUrlRegex.IsMatch(url))
                            {
                                sawLogin = true;
                            }

                            if (pageWsUrl == null &&
                                string.Equals(type, "page", StringComparison.Ordinal) &&
                                url != null &&
                                url.StartsWith(UsagePagePrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                pageWsUrl = ReadOptionalString(target, "webSocketDebuggerUrl");
                            }
                        }
                    }
                }

                if (!visible && sawLogin)
                {
                    progress?.Report("Login");
                    return null;
                }

                if (visible)
                {
                    if (pageWsUrl != null) progress?.Report("Page");
                    else if (sawLogin) progress?.Report("Login");
                    else progress?.Report("Navigate");
                }

                if (pageWsUrl != null)
                {
                    string? text = null;
                    try
                    {
                        JsonElement evalResult = await InvokeDevToolsAsync(
                            pageWsUrl,
                            "Runtime.evaluate",
                            new Dictionary<string, object?>
                            {
                                ["expression"] = expression,
                                ["returnByValue"] = true
                            },
                            existingSocket: null,
                            cancellationToken).ConfigureAwait(false);

                        if (evalResult.TryGetProperty("result", out JsonElement innerResult))
                        {
                            string? bodyJson = ReadOptionalString(innerResult, "value");
                            if (!string.IsNullOrEmpty(bodyJson))
                            {
                                using JsonDocument bodyDoc = JsonDocument.Parse(bodyJson);
                                string? bodyUrl = ReadOptionalString(bodyDoc.RootElement, "url");
                                text = ReadOptionalString(bodyDoc.RootElement, "text");
                                if (bodyUrl != null &&
                                    bodyUrl.StartsWith(UsagePagePrefix, StringComparison.OrdinalIgnoreCase) &&
                                    text != null &&
                                    text.Contains("总用量", StringComparison.Ordinal) &&
                                    text.Contains("CUE 总消耗", StringComparison.Ordinal))
                                {
                                    return new PageReadResult
                                    {
                                        PageWsUrl = pageWsUrl,
                                        Quota = ParsePageText(text)
                                    };
                                }
                            }
                        }
                    }
                    catch when (text == null || !text.Contains("总用量", StringComparison.Ordinal))
                    {
                        // Page still navigating or rendering.
                    }
                }

                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }

        private static async Task<JsonElement> InvokePageActionAsync(
            string pageWsUrl,
            string action,
            long since,
            CancellationToken cancellationToken)
        {
            string code = LoadTraeExportScript();
            string expression = $"{code}('{action}',{since}).catch(e=>({{failure:e.message}}))";
            JsonElement reply = await InvokeDevToolsAsync(
                pageWsUrl,
                "Runtime.evaluate",
                new Dictionary<string, object?>
                {
                    ["expression"] = expression,
                    ["returnByValue"] = true,
                    ["awaitPromise"] = true,
                    ["userGesture"] = true
                },
                existingSocket: null,
                cancellationToken).ConfigureAwait(false);

            if (reply.TryGetProperty("exceptionDetails", out _) ||
                !reply.TryGetProperty("result", out JsonElement resultObj) ||
                !resultObj.TryGetProperty("value", out JsonElement valueEl) ||
                valueEl.ValueKind == JsonValueKind.Null)
            {
                throw new InvalidOperationException("无法操作 TRAE 用量管理页。");
            }

            if (valueEl.ValueKind == JsonValueKind.Object)
            {
                string? failure = ReadOptionalString(valueEl, "failure");
                if (!string.IsNullOrEmpty(failure))
                {
                    throw new InvalidOperationException(failure);
                }
            }

            return valueEl.Clone();
        }

        private async Task<TraeReportPayload> DownloadAndReadExportAsync(
            HttpClient httpClient,
            string devToolsBase,
            string pageWsUrl,
            IProgress<string>? progress,
            CancellationToken cancellationToken)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "wb-trae-export-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            using var connection = new ClientWebSocket();
            try
            {
                string versionJson = await httpClient.GetStringAsync(devToolsBase + "/json/version", cancellationToken).ConfigureAwait(false);
                using JsonDocument versionDoc = JsonDocument.Parse(versionJson);
                string browserWsUrl = ReadOptionalString(versionDoc.RootElement, "webSocketDebuggerUrl")
                    ?? throw new InvalidOperationException("浏览器连接地址无效。");

                _ = await InvokeDevToolsAsync(
                    browserWsUrl,
                    "Browser.setDownloadBehavior",
                    new Dictionary<string, object?>
                    {
                        ["behavior"] = "allow",
                        ["downloadPath"] = tempDir
                    },
                    connection,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report("Export");
                JsonElement requestedEl = await InvokePageActionAsync(pageWsUrl, "export", 0, cancellationToken).ConfigureAwait(false);
                long requested = requestedEl.ValueKind == JsonValueKind.Number
                    ? requestedEl.GetInt64()
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                DateTime deadline = DateTime.UtcNow.AddMinutes(4);
                bool downloading = false;
                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!downloading)
                    {
                        for (int i = 0; i < 20; i++)
                        {
                            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        }

                        JsonElement pollEl = await InvokePageActionAsync(pageWsUrl, "poll", requested, cancellationToken).ConfigureAwait(false);
                        downloading = pollEl.ValueKind == JsonValueKind.String &&
                            string.Equals(pollEl.GetString(), "downloading", StringComparison.Ordinal);
                        continue;
                    }

                    progress?.Report("Download");
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    string[] files = Directory.GetFiles(tempDir, "*.xlsx");
                    if (files.Length > 0)
                    {
                        string filePath = files[0];
                        string fileName = Path.GetFileName(filePath);
                        DateTime today = DateTimeOffset.UtcNow.ToOffset(UsageStore.BeijingOffset).Date;
                        string prefix = $"个人用量明细_{today.AddDays(-29):yyyy-MM-dd}_{today:yyyy-MM-dd}_";
                        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) ||
                            !fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException("导出文件日期范围不匹配。");
                        }

                        return _store.ReadTraeWorkbook(filePath);
                    }
                }

                throw new InvalidOperationException("TRAE 生成明细超时，已保留上次数据。");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    foreach (string file in Directory.GetFiles(tempDir))
                    {
                        try { File.Delete(file); } catch { }
                    }

                    try { Directory.Delete(tempDir); } catch { }
                }
            }
        }

        private static async Task<JsonElement> InvokeDevToolsAsync(
            string webSocketUrl,
            string method,
            Dictionary<string, object?> parameters,
            ClientWebSocket? existingSocket,
            CancellationToken cancellationToken)
        {
            Uri uri = ValidateDevToolsWebSocketUrl(webSocketUrl);
            ClientWebSocket socket = existingSocket ?? new ClientWebSocket();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                if (socket.State != WebSocketState.Open)
                {
                    await socket.ConnectAsync(uri, timeoutCts.Token).ConfigureAwait(false);
                }

                string requestJson = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["id"] = 1,
                    ["method"] = method,
                    ["params"] = parameters
                });
                byte[] sendBytes = StrictUtf8.GetBytes(requestJson);
                await socket.SendAsync(new ArraySegment<byte>(sendBytes), WebSocketMessageType.Text, endOfMessage: true, timeoutCts.Token).ConfigureAwait(false);

                byte[] recvBuffer = new byte[65536];
                while (true)
                {
                    using var messageStream = new MemoryStream();
                    WebSocketReceiveResult received;
                    do
                    {
                        received = await socket.ReceiveAsync(new ArraySegment<byte>(recvBuffer), timeoutCts.Token).ConfigureAwait(false);
                        if (received.MessageType == WebSocketMessageType.Close)
                        {
                            throw new InvalidOperationException("浏览器连接已关闭。");
                        }

                        messageStream.Write(recvBuffer, 0, received.Count);
                    }
                    while (!received.EndOfMessage);

                    string responseText = StrictUtf8.GetString(messageStream.ToArray());
                    using JsonDocument doc = JsonDocument.Parse(responseText);
                    if (doc.RootElement.TryGetProperty("id", out JsonElement idEl) &&
                        idEl.ValueKind == JsonValueKind.Number &&
                        idEl.TryGetInt32(out int id) &&
                        id == 1)
                    {
                        if (doc.RootElement.TryGetProperty("error", out _))
                        {
                            throw new InvalidOperationException("浏览器读取页面失败。");
                        }

                        return doc.RootElement.TryGetProperty("result", out JsonElement resultEl)
                            ? resultEl.Clone()
                            : default;
                    }
                }
            }
            finally
            {
                if (existingSocket == null)
                {
                    socket.Dispose();
                }
            }
        }

        private static bool IsApiSuccess(JsonElement root)
        {
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("code", out JsonElement codeEl) &&
                codeEl.ValueKind == JsonValueKind.Number &&
                codeEl.TryGetInt32(out int code) &&
                code == 0;
        }

        private static string? GetApiMessage(JsonElement root)
        {
            return root.ValueKind == JsonValueKind.Object ? CleanToken(ReadOptionalString(root, "message")) : null;
        }

        private static string? ReadOptionalString(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object ||
                !obj.TryGetProperty(name, out JsonElement el) ||
                el.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            return el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
        }

        private static string? CleanToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            string trimmed = value.Trim();
            return trimmed == "-" ? null : trimmed;
        }

        private static long? ReadNullableLong(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out long l))
                {
                    return l;
                }

                if (el.TryGetDecimal(out decimal d))
                {
                    return (long)decimal.Truncate(d);
                }

                return null;
            }

            if (el.ValueKind == JsonValueKind.String)
            {
                string? text = CleanToken(el.GetString());
                if (text == null)
                {
                    return null;
                }

                if (long.TryParse(text, NumberStyles.Integer, Invariant, out long parsed))
                {
                    return parsed;
                }

                if (decimal.TryParse(text, NumberStyles.Number, Invariant, out decimal dec))
                {
                    return (long)decimal.Truncate(dec);
                }
            }

            return null;
        }

        private static string? GetPanelText(Dictionary<string, object?>? panel)
        {
            if (panel == null)
            {
                return null;
            }

            return panel.TryGetValue("text", out object? val) ? Convert.ToString(val, Invariant) : null;
        }
    }
}
