using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;

namespace Workbench.Tests.Desktop;

internal sealed class M4UsageStore : IUsageStore
{
    internal List<UsageQueryRequest> Queries { get; } = new();
    internal UsageSettingsData Settings { get; set; } = new() { RefreshOnVisible = false, AutoTrae = false };
    internal string? SettingsPath { get; private set; }
    internal TraeQuotaSnapshot? Quota { get; private set; }
    internal TraeReportPayload? Report { get; private set; }
    internal int ScanSaves { get; private set; }

    public void InitializeDb(string dbPath) { }
    public void SaveClaudeScan(string dbPath, IReadOnlyList<UsageEventRecord> rows,
        IReadOnlyDictionary<string, UsageCursorState> cursors) => ScanSaves++;
    public Dictionary<string, UsageCursorState> GetCursors(string dbPath) => new();
    public Dictionary<string, UsagePricingEntry> LoadPricing(string? pricingPath = null) => new();
    public UsageViewData GetClaudeView(string dbPath, UsageQueryRequest query, DateTimeOffset now) => Query(query, false);
    public UsageViewData GetTraeView(string dbPath, UsageQueryRequest query, DateTimeOffset now) => Query(query, true);
    public void SaveTraeSnapshot(string dbPath, TraeQuotaSnapshot snapshot) => Quota = snapshot;
    public TraeQuotaSnapshot? GetLatestTraeSnapshot(string dbPath) => Quota;
    public TraeReportPayload? GetTraeReport(string dbPath) => Report;
    public void SaveTraeReport(string dbPath, TraeReportPayload report, bool skipSnapshot = false) => Report = report;
    public TraeReportPayload ReadTraeWorkbook(string xlsxPath) => new();
    public UsageSettingsData LoadSettings(string settingsPath) => Settings;

    public void SaveSettings(string settingsPath, UsageSettingsData settings)
    {
        Settings = settings;
        SettingsPath = settingsPath;
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings), new UTF8Encoding(false));
    }

    private UsageViewData Query(UsageQueryRequest request, bool trae)
    {
        Queries.Add(new UsageQueryRequest
        {
            App = request.App, Range = request.Range, Model = request.Model, Search = request.Search,
            Page = request.Page, PageSize = request.PageSize, SelectionStart = request.SelectionStart,
            SelectionEnd = request.SelectionEnd
        });

        string[] models = trae ? new[] { "trae-a", "trae-b" } : new[] { "claude-a", "claude-b" };
        var rows = Enumerable.Range(1, 46).Select(i => new UsageDetailRow
        {
            Id = i.ToString(CultureInfo.InvariantCulture), Model = models[i % models.Length],
            TimestampUtc = new DateTime(2026, 12, 1, 0, i, 0, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
            TotalTokens = i + 20, CostUsd = trae ? null : i / 10m, RequestCount = i, CacheHitRate = 0.25m
        }).Where(row => request.Model == null || request.Model == row.Model)
          .Where(row => string.IsNullOrEmpty(request.Search) || row.Model.Contains(request.Search, StringComparison.Ordinal))
          .ToList();

        return new UsageViewData
        {
            Range = request.Range, IsTrae = trae, Page = request.Page, PageSize = request.PageSize,
            Rows = rows.Skip((request.Page - 1) * request.PageSize).Take(request.PageSize).ToList(),
            TotalRows = rows.Count,
            Models = rows.GroupBy(row => row.Model).Select(group => new UsageModelStats
                { Model = group.Key, Records = group.Count(), TotalTokens = group.Sum(row => row.TotalTokens) }).ToList(),
            ModelOptions = models.ToList(),
            Series = new List<UsageSeriesPoint> { new() { Label = "12-01", TotalTokens = 108, CostUsd = 2.5m,
                RequestCount = 8, CacheHitRate = 0.25m, CacheReadTokens = 12, BillableTokens = 67 } }
        };
    }
}

internal sealed class M4ClaudeScanner : IClaudeUsageScanner
{
    private int _scans;
    internal int Scans => Volatile.Read(ref _scans);
    internal string? LastRoot { get; private set; }
    public string GetDefaultRoot() => "default-projects";
    public UsageEventRecord? ParseUsageLine(string line) => null;

    public UsageClaudeScanResult Scan(string root, IReadOnlyDictionary<string, UsageCursorState> cursors,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastRoot = root;
        Interlocked.Increment(ref _scans);
        return new UsageClaudeScanResult { Available = true };
    }
}

internal sealed class M4TraeCredentials : ITraeCredentialStore
{
    private TraeCredentials? _saved;
    internal int Saves { get; private set; }
    public string GetCredentialPath(string dbPath) => dbPath + ".credentials";
    public string ResolveBaseUrl(string? baseUrl) => baseUrl ?? "https://example.test";
    public bool HasCredentials(string dbPath) => _saved != null;
    public TraeCredentials? LoadCredentials(string dbPath) => _saved;
    public void RemoveCredentials(string dbPath) => _saved = null;
    public TraeCredentialSummary? GetCredentialSummary(string dbPath) => _saved is { } saved
        ? new TraeCredentialSummary { BaseUrl = saved.BaseUrl, Email = saved.Email } : null;

    public void SaveCredentials(string dbPath, string email, string password, string? baseUrl = null)
    {
        Saves++;
        _saved = new TraeCredentials { Email = email, Password = password, BaseUrl = ResolveBaseUrl(baseUrl) };
    }
}

internal sealed class M4TraeSync : ITraeSyncService
{
    internal List<Call> Calls { get; } = new();
    internal Func<Call, Task<TraeSyncResult>> Run { get; set; } = _ =>
        Task.FromResult(new TraeSyncResult { Downloaded = true, RowCount = 5, Calls = 2, TotalTokens = 83 });

    public Task<TraeSyncResult> SyncApiAsync(string dbPath, bool automatic = false, string? email = null,
        string? password = null, string? baseUrl = null, DateTimeOffset? now = null, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default) => Invoke(new Call(true, automatic, false, email, password, progress, cancellationToken));

    public Task<TraeSyncResult> SyncBrowserAsync(string dbPath, bool automatic = false, bool interactive = false,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
        Invoke(new Call(false, automatic, interactive, null, null, progress, cancellationToken));

    public TraeReportPayload ParsePageText(string pageText) => new();

    private Task<TraeSyncResult> Invoke(Call call)
    {
        Calls.Add(call);
        return Run(call);
    }

    internal sealed record Call(bool IsApi, bool IsAutomatic, bool IsInteractive, string? Email,
        string? Password, IProgress<string>? Progress, CancellationToken Cancellation);
}

internal sealed class M4UsagePresentation : IUsagePresentationEngine
{
    private static readonly string[] Keys = { "tokens", "cost", "requests", "hitRate" };
    internal static readonly DateTime HeatmapStart = new(2025, 12, 29);
    internal int HeatmapBuilds { get; private set; }

    public string FormatNumber(long? value) => value?.ToString("N0", CultureInfo.InvariantCulture) ?? "—";
    public string FormatCompact(double? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "—";
    public string FormatBillable(decimal? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "—";
    public string FormatQuotaNumber(decimal? value) => FormatBillable(value);
    public string FormatCost(decimal? costUsd) => costUsd?.ToString("C2", CultureInfo.GetCultureInfo("en-US")) ?? "—";
    public string FormatCostShort(decimal? costUsd) => FormatCost(costUsd);
    public string FormatHitRate(decimal? hitRate) => hitRate?.ToString("P0", CultureInfo.InvariantCulture) ?? "—";
    public string GetMetricField(string app, string metricKey) => metricKey;
    public string GetMetricLabel(string app, string metricKey) => $"{app}/{metricKey}";
    public string GetTraeStepText(string step) => $"步骤 {step}";
    public int ComputeTotalPages(int totalRows, int pageSize) => Math.Max(1, (int)Math.Ceiling((double)totalRows / pageSize));

    public UsagePresentationSnapshot BuildPresentation(UsageViewData? data, TraeQuotaSnapshot? quota,
        UsageQueryRequest query, string metricKey, DateTimeOffset? syncAt, string statusText, bool busy,
        string traeState, DateTimeOffset now)
    {
        var result = new UsagePresentationSnapshot
        {
            App = query.App, Range = query.Range, MetricKey = metricKey, Page = query.Page, PageSize = query.PageSize,
            RangeLabel = query.Range, ModelLabel = query.Model ?? "全部模型", ChartTitle = GetMetricLabel(query.App, metricKey),
            ShowChart = query.Range != UsageRangeNames.Heatmap, ShowHeatmap = query.Range == UsageRangeNames.Heatmap,
            ChartYAxisLabels = new List<string> { "100", "50", "0" }, SubInputText = "12", SubOutputText = "3",
            StatusText = statusText, QuotaBanner = new UsageQuotaBannerData
            {
                IsVisible = query.App != UsageAppNames.Claude, HasQuota = quota?.Total != null && quota.Used != null,
                SummaryText = quota == null ? string.Empty : $"{quota.Used} / {quota.Total}", ResetText = quota?.ResetText ?? ""
            },
            KpiCards = Keys.Select(key => new UsageKpiCardData
                { MetricKey = key, Label = key, PrimaryValue = key == metricKey ? "10" : "—", IsSelected = key == metricKey }).ToList()
        };
        if (data == null) return result;
        result.TotalRows = data.TotalRows;
        result.TotalPages = ComputeTotalPages(data.TotalRows, query.PageSize);
        result.ModelOptions = data.ModelOptions;
        result.ModelRows = data.Models.Select(item => new UsageFormattedModelRow
            { Model = item.Model, TotalTokensText = FormatNumber(item.TotalTokens), RawStats = item }).ToList();
        result.DetailRows = data.Rows.Select(item => new UsageFormattedDetailRow
        {
            Id = item.Id ?? "", TimeText = item.TimestampUtc[11..16], Model = item.Model, RawRow = item,
            TotalTokensText = FormatNumber(item.TotalTokens), SortTotalTokens = item.TotalTokens ?? 0
        }).ToList();
        if (result.ShowChart)
        {
            result.ChartBars = data.Series.Select(point => new UsageChartBarItem
            {
                Label = point.Label, AxisLabel = point.Label, Tooltip = $"{query.App}/{metricKey} {point.Label}",
                HeightRatio = metricKey == UsageMetricKeys.HitRate ? 0.25 : 0.75
            }).ToList();
        }
        return result;
    }

    public UsageHeatmapViewModelData BuildHeatmap(UsageViewData? data, string app, string metricKey,
        DateTime? selectionStart, DateTime? selectionEnd, bool busy)
    {
        HeatmapBuilds++;
        var result = new UsageHeatmapViewModelData
        {
            Title = "用量热力图", IsVisible = true, EmptyText = "当前没有热力图数据"
        };
        if (data?.Series.Count is not > 0) return result;
        result.HasUnknown = true;
        result.FirstDate = HeatmapStart;
        result.MonthLabels.Add(new UsageHeatmapMonthLabel { Text = "1月", Column = 1, ColumnSpan = 3 });
        result.ShowClearButton = selectionStart.HasValue;
        result.SelectionLabel = selectionStart.HasValue ? $"{selectionStart:MM-dd} ～ {selectionEnd:MM-dd}" : "选择日期";
        for (int i = 0; i < 371; i++)
        {
            DateTime day = HeatmapStart.AddDays(i);
            bool enabled = app != UsageAppNames.Trae || i >= 341;
            result.Cells.Add(new UsageHeatmapCellItem
            {
                Index = i, Row = i % 7, Column = i / 7, Date = day, IsVisible = true, IsEnabled = enabled, IsUnknown = i == 350,
                IsSelected = day >= selectionStart && day <= selectionEnd, Intensity = enabled ? 0.33 : 0,
                Tooltip = enabled ? $"{day:yyyy-MM-dd} · {metricKey}" : "不在近 30 天导出范围",
                AutomationName = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            });
        }
        return result;
    }

    public IReadOnlyList<UsageDetailSectionData> BuildRowDetailSections(UsageDetailRow row, bool isTrae) =>
        new[] { new UsageDetailSectionData { Title = "明细分项", Lines = { $"模型 {row.Model}", $"记录 {row.Id}" } } };
}

internal sealed class M4UsageDialogs : IUsageDialogService
{
    internal TraeQuotaSnapshot? NextQuota { get; set; }
    internal TraeQuotaSnapshot? Current { get; private set; }
    internal Window? Owner { get; private set; }

    public TraeQuotaSnapshot? ShowCalibrationDialog(Window? owner, TraeQuotaSnapshot? current)
    {
        Owner = owner;
        Current = current;
        return NextQuota;
    }
}
