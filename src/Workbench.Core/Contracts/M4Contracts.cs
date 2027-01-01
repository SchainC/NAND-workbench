using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace Workbench.Core.Contracts
{
    #region UsedBlocks Contracts

    public sealed class UsedBlockValidationException : Exception
    {
        public UsedBlockValidationException(string message)
            : base(message)
        {
        }

        public UsedBlockValidationException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    public sealed class UsedBlockScriptEntry
    {
        public UsedBlockScriptEntry()
        {
        }

        public UsedBlockScriptEntry(string path, string dieText)
        {
            Path = path ?? string.Empty;
            DieText = dieText ?? string.Empty;
        }

        public string Path { get; set; } = string.Empty;
        public string DieText { get; set; } = string.Empty;
    }

    public sealed class UsedBlockJobRow : INotifyPropertyChanged
    {
        private string _dies = string.Empty;
        private string _state = "待解析";
        private int _index;

        public UsedBlockJobRow(string id, string path)
        {
            Id = id ?? string.Empty;
            Path = path ?? string.Empty;
        }

        public string Id { get; }
        public string Path { get; }
        public string FileName => System.IO.Path.GetFileName(Path);

        public int Index
        {
            get => _index;
            set
            {
                if (_index != value)
                {
                    _index = value;
                    OnPropertyChanged(nameof(Index));
                }
            }
        }

        public string Dies
        {
            get => _dies;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_dies, next, StringComparison.Ordinal))
                {
                    _dies = next;
                    OnPropertyChanged(nameof(Dies));
                    OnPropertyChanged(nameof(DiesDisplay));
                }
            }
        }

        public string DiesDisplay => string.IsNullOrEmpty(_dies) ? "未设置" : _dies;

        public string State
        {
            get => _state;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_state, next, StringComparison.Ordinal))
                {
                    _state = next;
                    OnPropertyChanged(nameof(State));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public sealed class UsedBlockCaseRow
    {
        public string SourceScript { get; set; } = string.Empty;
        public string CaseName { get; set; } = string.Empty;
        public string Dies { get; set; } = string.Empty;
        public string CeText { get; set; } = string.Empty;
        public int BlockCount { get; set; }
        public string Blocks { get; set; } = string.Empty;
    }

    public sealed class UsedBlockChangeItem
    {
        public long Ce { get; init; }
        public long Die { get; init; }
        public string CeLabel { get; init; } = string.Empty;
        public int BeforeCount { get; init; }
        public int RequestedCount { get; init; }
        public int OverlapCount { get; init; }
        public string OverlapText { get; init; } = "—";
        public int AddedCount { get; init; }
        public int AfterCount { get; init; }
        public int Duplicates { get; init; }
        public IReadOnlyList<long> BeforeBlocks { get; init; } = Array.Empty<long>();
        public IReadOnlyList<long> RequestedBlocks { get; init; } = Array.Empty<long>();
        public IReadOnlyList<long> AddedBlocks { get; init; } = Array.Empty<long>();
        public IReadOnlyList<long> AfterBlocks { get; init; } = Array.Empty<long>();
        public IReadOnlyList<int> SourceScriptIndexes { get; init; } = Array.Empty<int>();
    }

    public sealed class UsedBlockColorGroupItem
    {
        public string Label { get; init; } = string.Empty;
        public string Color { get; init; } = string.Empty;
        public string ColorHex { get; init; } = string.Empty;
        public long Count { get; init; }
        public string SummaryText { get; init; } = string.Empty;
        public IReadOnlyList<string> CeDieLines { get; init; } = Array.Empty<string>();
    }

    public sealed class UsedBlockAnalysisResult
    {
        public string Version { get; init; } = string.Empty;
        public string ExcelPath { get; init; } = string.Empty;
        public string ExcelHash { get; init; } = string.Empty;
        public string? JsonPath { get; init; }
        public string? JsonHash { get; init; }
        public bool ColorByScript { get; init; }
        public bool ColorByPath { get; init; }
        public int DataSourceCount { get; init; }
        public long CsvCount { get; init; }
        public long MatchedCsvCount { get; init; }
        public long SkippedCsvCount { get; init; }
        public IReadOnlyList<string> SkippedCsvExamples { get; init; } = Array.Empty<string>();
        public int ScriptJobCount { get; init; }
        public int ValidCaseCount { get; init; }
        public IReadOnlyList<UsedBlockChangeItem> Changes { get; init; } = Array.Empty<UsedBlockChangeItem>();
        public IReadOnlyList<UsedBlockCaseRow> CaseRows { get; init; } = Array.Empty<UsedBlockCaseRow>();
        public IReadOnlyList<UsedBlockColorGroupItem> ColorGroups { get; init; } = Array.Empty<UsedBlockColorGroupItem>();
        public IReadOnlyList<string> JobStatuses { get; init; } = Array.Empty<string>();
        public string? HighlightColor { get; init; }
        public long TotalAdded { get; init; }
        public long TotalOverlap { get; init; }
        public long TotalDuplicates { get; init; }
        public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
        public object? OpaquePlan { get; init; }
    }

    public interface IUsedBlocksService
    {
        string Version { get; }
        string[] Palette { get; }
        long[] ParseDies(string text);
        string Compact(IEnumerable<long> values);
        string GetHelpText();
        Task<UsedBlockAnalysisResult> AnalyzeManyAsync(
            string excelPath,
            IReadOnlyList<UsedBlockScriptEntry> entries,
            IReadOnlyList<string> dataPaths,
            bool colorByScript,
            bool colorByPath,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default);
        Task<string> ExportPlanAsync(
            UsedBlockAnalysisResult plan,
            string destination,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default);
        Task<string[]> FilterDropAsync(
            IReadOnlyList<string> paths,
            string kind,
            CancellationToken cancellationToken = default);
    }

    #endregion

    #region Usage Storage, Scanner & TRAE Sync Contracts

    public static class UsageRangeNames
    {
        public const string Today = "today";
        public const string Days7 = "7d";
        public const string Days30 = "30d";
        public const string Heatmap = "heatmap";
    }

    public static class UsageAppNames
    {
        public const string All = "all";
        public const string Claude = "claude";
        public const string Trae = "trae";
    }

    public static class UsageMetricKeys
    {
        public const string Tokens = "tokens";
        public const string Cost = "cost";
        public const string Requests = "requests";
        public const string HitRate = "hitRate";
    }

    public sealed class UsageEventRecord
    {
        public string Id { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public bool SessionIdKnown { get; set; }
        public string TimestampUtc { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long? CacheWriteTokens { get; set; }
        public long? CacheReadTokens { get; set; }
        public long? CacheWrite1hTokens { get; set; }
        public string? StopReason { get; set; }
        public bool CacheBreakdownKnown { get; set; }
        public bool IsFinal { get; set; }
    }

    public sealed class UsageCursorState
    {
        public int CanonicalVersion { get; set; }
        public long Offset { get; set; }
        public long Size { get; set; }
        public long MtimeUtcTicks { get; set; }
        public string Boundary { get; set; } = string.Empty;
        public long UpdatedUtcTicks { get; set; }
    }

    public sealed class UsagePricingEntry
    {
        public decimal? Input { get; set; }
        public decimal? Output { get; set; }
        public decimal? CacheWrite { get; set; }
        public decimal? CacheRead { get; set; }
        public decimal? CacheWrite1h { get; set; }
    }

    public sealed class UsageSummaryMetrics
    {
        public decimal? CostUsd { get; set; }
        public long? RequestCount { get; set; }
        public long Records { get; set; }
        public long? TotalTokens { get; set; }
        public decimal? BillableTokens { get; set; }
        public long? OfficialTokens { get; set; }
        public long? InputTokens { get; set; }
        public long? OutputTokens { get; set; }
        public long? CacheWriteTokens { get; set; }
        public long? CacheReadTokens { get; set; }
        public decimal? CacheHitRate { get; set; }
        public int UnpricedCount { get; set; }
    }

    public sealed class UsageSeriesPoint
    {
        public string Label { get; set; } = string.Empty;
        public decimal? CostUsd { get; set; }
        public long? RequestCount { get; set; }
        public long? Records { get; set; }
        public long? TotalTokens { get; set; }
        public decimal? BillableTokens { get; set; }
        public long? CacheReadTokens { get; set; }
        public decimal? CacheHitRate { get; set; }
        public bool OutsideRange { get; set; }
    }

    public sealed class UsageModelStats
    {
        public string Model { get; set; } = string.Empty;
        public decimal? CostUsd { get; set; }
        public long? RequestCount { get; set; }
        public long Records { get; set; }
        public long? TotalTokens { get; set; }
        public decimal? BillableTokens { get; set; }
        public long? OfficialTokens { get; set; }
        public long? InputTokens { get; set; }
        public long? OutputTokens { get; set; }
        public long? CacheWriteTokens { get; set; }
        public long? CacheReadTokens { get; set; }
        public decimal? CacheHitRate { get; set; }
    }

    public sealed class UsageDetailRow
    {
        public string? Id { get; set; }
        public string TimestampUtc { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string? Client { get; set; }
        public string? Source { get; set; }
        public decimal? CostUsd { get; set; }
        public long? RequestCount { get; set; }
        public long Records { get; set; }
        public long? TotalTokens { get; set; }
        public decimal? BillableTokens { get; set; }
        public long? OfficialTokens { get; set; }
        public long? InputTokens { get; set; }
        public long? OutputTokens { get; set; }
        public long? CacheWriteTokens { get; set; }
        public long? CacheReadTokens { get; set; }
        public decimal? CacheHitRate { get; set; }
        public string? StopReason { get; set; }
    }

    public sealed class UsageQueryRequest
    {
        public string Range { get; set; } = UsageRangeNames.Today;
        public string App { get; set; } = UsageAppNames.All;
        public string? Model { get; set; }
        public string Search { get; set; } = string.Empty;
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
        public DateTime? SelectionStart { get; set; }
        public DateTime? SelectionEnd { get; set; }
        public string? PricingPath { get; set; }
    }

    public sealed class TraeQuotaSnapshot
    {
        public string CapturedUtc { get; set; } = string.Empty;
        public string? Unit { get; set; }
        public string? Total { get; set; }
        public string? Used { get; set; }
        public string? PeriodStart { get; set; }
        public string? PeriodEnd { get; set; }
        public string? ResetText { get; set; }
        public string Source { get; set; } = "manual";
    }

    public sealed class TraeBillingModelItem
    {
        public string Model { get; set; } = string.Empty;
        public string Used { get; set; } = string.Empty;
    }

    public sealed class TraeReportRow
    {
        public string TimestampUtc { get; set; } = string.Empty;
        public string? Id { get; set; }
        public string Model { get; set; } = string.Empty;
        public string? Client { get; set; }
        public string? Source { get; set; }
        public long TotalTokens { get; set; }
        public long? RequestCount { get; set; }
        public long? InputTokens { get; set; }
        public long? OutputTokens { get; set; }
        public long? CacheReadTokens { get; set; }
        public long? CacheWriteTokens { get; set; }
        public string? OriginalTokens { get; set; }
        public string? OriginalInput { get; set; }
        public string? OriginalOutput { get; set; }
        public string? OriginalRead { get; set; }
        public string? OriginalWrite { get; set; }
    }

    public sealed class TraeReportPayload
    {
        public string? CapturedUtc { get; set; }
        public string? Unit { get; set; }
        public decimal? Used { get; set; }
        public decimal? Total { get; set; }
        public string? PeriodStart { get; set; }
        public string? PeriodEnd { get; set; }
        public string? ResetDate { get; set; }
        public long? CueTokens { get; set; }
        public List<TraeBillingModelItem> Models { get; set; } = new List<TraeBillingModelItem>();
        public List<Dictionary<string, object?>> Overage { get; set; } = new List<Dictionary<string, object?>>();
        public Dictionary<string, object?>? OveragePanel { get; set; }
        public Dictionary<string, object?>? EnterprisePanel { get; set; }
        public string? ExportedUtc { get; set; }
        public string? Date { get; set; }
        public string? Signature { get; set; }
        public string? SyncSource { get; set; }
        public List<Dictionary<string, string?>> Periods { get; set; } = new List<Dictionary<string, string?>>();
        public List<Dictionary<string, string?>> Limits { get; set; } = new List<Dictionary<string, string?>>();
        public List<TraeReportRow> Rows { get; set; } = new List<TraeReportRow>();
        public bool SkipSnapshot { get; set; }
    }

    public sealed class UsageViewData
    {
        public bool IsTrae { get; set; }
        public string Range { get; set; } = UsageRangeNames.Today;
        public UsageSummaryMetrics Summary { get; set; } = new UsageSummaryMetrics();
        public List<UsageSeriesPoint> Series { get; set; } = new List<UsageSeriesPoint>();
        public List<UsageModelStats> Models { get; set; } = new List<UsageModelStats>();
        public List<UsageDetailRow> Rows { get; set; } = new List<UsageDetailRow>();
        public List<string> ModelOptions { get; set; } = new List<string>();
        public int TotalRows { get; set; }
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
        public string? ExportedUtc { get; set; }
        public List<TraeBillingModelItem> BillingModels { get; set; } = new List<TraeBillingModelItem>();
        public List<Dictionary<string, object?>> Overage { get; set; } = new List<Dictionary<string, object?>>();
        public long? CueTokens { get; set; }
        public List<Dictionary<string, string?>> Periods { get; set; } = new List<Dictionary<string, string?>>();
        public List<Dictionary<string, string?>> Limits { get; set; } = new List<Dictionary<string, string?>>();
        public Dictionary<string, object?>? OveragePanel { get; set; }
        public Dictionary<string, object?>? EnterprisePanel { get; set; }
    }

    public sealed class UsageClaudeScanResult
    {
        public List<UsageEventRecord> Rows { get; set; } = new List<UsageEventRecord>();
        public Dictionary<string, UsageCursorState> Cursors { get; set; } = new Dictionary<string, UsageCursorState>(StringComparer.Ordinal);
        public int Files { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
        public bool Available { get; set; }
    }

    public sealed class TraeCredentialSummary
    {
        public string BaseUrl { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string UpdatedUtc { get; set; } = string.Empty;
    }

    public sealed class TraeCredentials
    {
        public string BaseUrl { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string UpdatedUtc { get; set; } = string.Empty;
    }

    public sealed class TraeSyncResult
    {
        public bool NeedsLogin { get; set; }
        public bool Downloaded { get; set; }
        public string SyncMode { get; set; } = string.Empty;
        public int RowCount { get; set; }
        public long TotalTokens { get; set; }
        public decimal? BillableTokens { get; set; }
        public long? Calls { get; set; }
        public decimal? Used { get; set; }
        public decimal? Total { get; set; }
        public List<TraeBillingModelItem> Models { get; set; } = new List<TraeBillingModelItem>();
    }

    public sealed class UsageSettingsData
    {
        public string Root { get; set; } = string.Empty;
        public bool RefreshOnVisible { get; set; } = true;
        public bool AutoTrae { get; set; } = true;
    }

    public interface IUsageStore
    {
        void InitializeDb(string dbPath);
        void SaveClaudeScan(string dbPath, IReadOnlyList<UsageEventRecord> rows, IReadOnlyDictionary<string, UsageCursorState> cursors);
        Dictionary<string, UsageCursorState> GetCursors(string dbPath);
        Dictionary<string, UsagePricingEntry> LoadPricing(string? pricingPath = null);
        UsageViewData GetClaudeView(string dbPath, UsageQueryRequest query, DateTimeOffset now);
        void SaveTraeSnapshot(string dbPath, TraeQuotaSnapshot snapshot);
        TraeQuotaSnapshot? GetLatestTraeSnapshot(string dbPath);
        TraeReportPayload? GetTraeReport(string dbPath);
        void SaveTraeReport(string dbPath, TraeReportPayload report, bool skipSnapshot = false);
        UsageViewData GetTraeView(string dbPath, UsageQueryRequest query, DateTimeOffset now);
        TraeReportPayload ReadTraeWorkbook(string xlsxPath);
        UsageSettingsData LoadSettings(string settingsPath);
        bool IsTraeAutoCheckEnabled(string settingsPath) => LoadSettings(settingsPath).AutoTrae;
        void SaveSettings(string settingsPath, UsageSettingsData settings);
    }

    public interface IClaudeUsageScanner
    {
        string GetDefaultRoot();
        UsageEventRecord? ParseUsageLine(string line);
        UsageClaudeScanResult Scan(string root, IReadOnlyDictionary<string, UsageCursorState> cursors, CancellationToken cancellationToken = default);
    }

    public interface ITraeCredentialStore
    {
        string GetCredentialPath(string dbPath);
        string ResolveBaseUrl(string? baseUrl);
        void SaveCredentials(string dbPath, string email, string password, string? baseUrl = null);
        TraeCredentials? LoadCredentials(string dbPath);
        TraeCredentialSummary? GetCredentialSummary(string dbPath);
        bool HasCredentials(string dbPath);
        void RemoveCredentials(string dbPath);
    }

    public interface ITraeSyncService
    {
        Task<TraeSyncResult> SyncApiAsync(
            string dbPath,
            bool automatic = false,
            string? email = null,
            string? password = null,
            string? baseUrl = null,
            DateTimeOffset? now = null,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default);
        Task<TraeSyncResult> SyncBrowserAsync(
            string dbPath,
            bool automatic = false,
            bool interactive = false,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default);
        TraeReportPayload ParsePageText(string pageText);
    }

    #endregion

    #region Usage Presentation & Heatmap Contracts

    public sealed class UsageChartBarItem
    {
        public string Label { get; set; } = string.Empty;
        public double? Value { get; set; }
        public double HeightRatio { get; set; }
        public bool IsUnknown { get; set; }
        public bool OutsideRange { get; set; }
        public string Tooltip { get; set; } = string.Empty;
        public string AxisLabel { get; set; } = string.Empty;
    }

    public sealed class UsageHeatmapCellItem
    {
        public int Index { get; set; }
        public int Row { get; set; }
        public int Column { get; set; }
        public DateTime Date { get; set; }
        public double Intensity { get; set; }
        public bool IsVisible { get; set; }
        public bool IsEnabled { get; set; } = true;
        public bool IsUnknown { get; set; }
        public bool IsSelected { get; set; }
        public string Tooltip { get; set; } = string.Empty;
        public string AutomationName { get; set; } = string.Empty;
    }

    public sealed class UsageHeatmapMonthLabel
    {
        public string Text { get; set; } = string.Empty;
        public int Column { get; set; }
        public int ColumnSpan { get; set; } = 3;
    }

    public sealed class UsageHeatmapViewModelData
    {
        public string Title { get; set; } = string.Empty;
        public bool IsVisible { get; set; }
        public string EmptyText { get; set; } = string.Empty;
        public bool HasUnknown { get; set; }
        public DateTime? FirstDate { get; set; }
        public List<UsageHeatmapMonthLabel> MonthLabels { get; set; } = new List<UsageHeatmapMonthLabel>();
        public List<UsageHeatmapCellItem> Cells { get; set; } = new List<UsageHeatmapCellItem>();
        public string SelectionLabel { get; set; } = string.Empty;
        public bool ShowClearButton { get; set; }
    }

    public sealed class UsageKpiCardData
    {
        public string MetricKey { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string PrimaryValue { get; set; } = "—";
        public string SecondaryText { get; set; } = string.Empty;
        public bool IsSelected { get; set; }
        public bool IsVisible { get; set; } = true;
    }

    public sealed class UsageQuotaBannerData
    {
        public bool IsVisible { get; set; }
        public string SummaryText { get; set; } = string.Empty;
        public string DetailText { get; set; } = string.Empty;
        public double ProgressRatio { get; set; }
        public string ResetText { get; set; } = string.Empty;
        public bool HasQuota { get; set; }
        public string Tone { get; set; } = "Neutral";
    }

    public sealed class UsageDetailSectionData
    {
        public string Title { get; set; } = string.Empty;
        public List<string> Lines { get; set; } = new List<string>();
    }

    public sealed class UsageFormattedDetailRow
    {
        public string Id { get; set; } = string.Empty;
        public string TimeText { get; set; } = string.Empty;
        public string TimeFull { get; set; } = string.Empty;
        public string TimestampUtc { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string Client { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string InputText { get; set; } = "—";
        public string OutputText { get; set; } = "—";
        public string CacheWriteText { get; set; } = "—";
        public string CacheReadText { get; set; } = "—";
        public string TotalTokensText { get; set; } = "—";
        public string BillableTokensText { get; set; } = "—";
        public string CostText { get; set; } = "—";
        public string CacheHitRateText { get; set; } = "—";
        public string RequestCountText { get; set; } = "—";
        public string StopReason { get; set; } = string.Empty;
        public long SortTotalTokens { get; set; }
        public decimal SortCost { get; set; }
        public UsageDetailRow RawRow { get; set; } = new UsageDetailRow();
    }

    public sealed class UsageFormattedModelRow
    {
        public string Model { get; set; } = string.Empty;
        public string RequestCountText { get; set; } = "—";
        public string RecordsText { get; set; } = "—";
        public string TotalTokensText { get; set; } = "—";
        public string BillableTokensText { get; set; } = "—";
        public string InputText { get; set; } = "—";
        public string OutputText { get; set; } = "—";
        public string CacheWriteText { get; set; } = "—";
        public string CacheReadText { get; set; } = "—";
        public string CostText { get; set; } = "—";
        public string CacheHitRateText { get; set; } = "—";
        public long SortTotalTokens { get; set; }
        public decimal SortCost { get; set; }
        public UsageModelStats RawStats { get; set; } = new UsageModelStats();
    }

    public sealed class UsagePresentationSnapshot
    {
        public string Range { get; set; } = UsageRangeNames.Today;
        public string App { get; set; } = UsageAppNames.All;
        public string MetricKey { get; set; } = UsageMetricKeys.Tokens;
        public string RangeLabel { get; set; } = string.Empty;
        public string ModelLabel { get; set; } = string.Empty;
        public string ChartTitle { get; set; } = string.Empty;
        public string ChartEmptyText { get; set; } = string.Empty;
        public bool ShowChart { get; set; }
        public bool ShowHeatmap { get; set; }
        public List<UsageKpiCardData> KpiCards { get; set; } = new List<UsageKpiCardData>();
        public string SubInputText { get; set; } = "—";
        public string SubOutputText { get; set; } = "—";
        public string SubCacheWriteText { get; set; } = "—";
        public string SubCacheReadText { get; set; } = "—";
        public UsageQuotaBannerData QuotaBanner { get; set; } = new UsageQuotaBannerData();
        public List<UsageChartBarItem> ChartBars { get; set; } = new List<UsageChartBarItem>();
        public List<string> ChartYAxisLabels { get; set; } = new List<string>();
        public UsageHeatmapViewModelData Heatmap { get; set; } = new UsageHeatmapViewModelData();
        public List<UsageFormattedModelRow> ModelRows { get; set; } = new List<UsageFormattedModelRow>();
        public List<UsageFormattedDetailRow> DetailRows { get; set; } = new List<UsageFormattedDetailRow>();
        public List<string> ModelOptions { get; set; } = new List<string>();
        public int TotalRows { get; set; }
        public int Page { get; set; } = 1;
        public int TotalPages { get; set; } = 1;
        public int PageSize { get; set; } = 20;
        public string PageSummaryText { get; set; } = string.Empty;
        public string SyncLabelText { get; set; } = string.Empty;
        public string StatusText { get; set; } = string.Empty;
    }

    public interface IUsagePresentationEngine
    {
        string FormatNumber(long? value);
        string FormatCompact(double? value);
        string FormatBillable(decimal? value);
        string FormatQuotaNumber(decimal? value);
        string FormatCost(decimal? costUsd);
        string FormatCostShort(decimal? costUsd);
        string FormatHitRate(decimal? hitRate);
        string GetMetricField(string app, string metricKey);
        string GetMetricLabel(string app, string metricKey);
        string GetTraeStepText(string step);
        int ComputeTotalPages(int totalRows, int pageSize);
        UsagePresentationSnapshot BuildPresentation(
            UsageViewData? data,
            TraeQuotaSnapshot? quota,
            UsageQueryRequest query,
            string metricKey,
            DateTimeOffset? syncAt,
            string statusText,
            bool busy,
            string traeState,
            DateTimeOffset now);
        UsageHeatmapViewModelData BuildHeatmap(
            UsageViewData? data,
            string app,
            string metricKey,
            DateTime? selectionStart,
            DateTime? selectionEnd,
            bool busy);
        IReadOnlyList<UsageDetailSectionData> BuildRowDetailSections(UsageDetailRow row, bool isTrae);
    }

    #endregion
}
