using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Usage;

public sealed class UsageViewModel
{
    private readonly IUsageStore _store;
    private readonly IClaudeUsageScanner _scanner;
    private readonly IUsagePresentationEngine _presentation;
    private readonly SemaphoreSlim _storeGate = new(1, 1);
    private bool _dbInitialized;
    private long _settingsVersion;
    private UsageViewData? _data;
    private DateTime? _anchor;

    internal UsageViewModel(IUsageStore store, IClaudeUsageScanner scanner,
        IUsagePresentationEngine presentation, string stateDir, bool automated)
    {
        _store = store;
        _scanner = scanner;
        _presentation = presentation;
        IsAutomatedRun = automated;
        var paths = new UsagePaths(stateDir);
        DbPath = paths.DbPath;
        SettingsPath = paths.SettingsPath;
        BrowserProfilePath = paths.BrowserProfilePath;
        Settings = new UsageSettingsData();
    }

    internal string DbPath { get; }
    internal string SettingsPath { get; }
    internal string BrowserProfilePath { get; }
    internal bool IsAutomatedRun { get; }
    internal UsageSettingsData Settings { get; private set; }
    internal bool SettingsLoaded { get; private set; }
    internal bool HasLoadedData { get; private set; }
    internal UsagePresentationSnapshot Snapshot { get; private set; } = new();
    internal TraeQuotaSnapshot? Quota { get; private set; }
    internal DateTimeOffset? SyncAt { get; set; }
    internal string Status { get; set; } = string.Empty;
    internal bool Busy { get; set; }
    internal string TraeState { get; set; } = "Idle";
    internal string TableTab { get; private set; } = "rows";
    internal string MetricKey { get; set; } = UsageMetricKeys.Tokens;
    internal UsageQueryRequest Query { get; } = new();
    internal int ModelPage { get; set; } = 1;
    internal bool IsModels => TableTab == "models";
    internal bool IsTrae => Query.App == UsageAppNames.Trae;
    internal int TotalItems => IsModels ? Snapshot.ModelRows.Count : Snapshot.TotalRows;
    internal int TotalPages => Math.Max(1, IsModels
        ? _presentation.ComputeTotalPages(TotalItems, Query.PageSize) : Snapshot.TotalPages);
    internal int CurrentPage => IsModels ? ModelPage : Query.Page;
    internal UsageFormattedDetailRow? SelectedRow { get; set; }
    internal ObservableCollection<UsageColumnOption> Columns { get; } = new()
    {
        new("TotalTokens", "总 Token", "TotalTokensText", true, "SortTotalTokens"),
        new("Cost", "成本 · USD", "CostText", true, "SortCost"),
        new("Requests", "请求数", "RequestCountText", true),
        new("Input", "输入", "InputText", true),
        new("Output", "输出", "OutputText", true),
        new("CacheWrite", "缓存写入", "CacheWriteText", false),
        new("CacheRead", "缓存命中", "CacheReadText", true),
        new("CacheHitRate", "命中率", "CacheHitRateText", false)
    };

    public BatchObservableCollection<UsageFormattedDetailRow> DetailRows { get; } = new();
    public BatchObservableCollection<UsageFormattedModelRow> ModelRows { get; } = new();

    internal void SetApp(string app)
    {
        Query.App = app;
        Query.Model = null;
        ResetPages();
        SetSelection(null, false);
    }

    internal void SetRange(string range)
    {
        Query.Range = range;
        Query.Model = null;
        ResetPages();
        SetSelection(null, false);
    }

    internal void SetTableTab(string tab) => TableTab = tab;

    internal void ResetPages() => Query.Page = ModelPage = 1;

    internal void SetSelection(DateTime? date, bool extend)
    {
        date = date?.Date;
        if (!date.HasValue || (!extend && Query.SelectionStart == date && Query.SelectionEnd == date))
        {
            _anchor = null;
            Query.SelectionStart = null;
            Query.SelectionEnd = null;
        }
        else
        {
            if (!extend || !_anchor.HasValue)
                _anchor = date;
            Query.SelectionStart = _anchor < date ? _anchor : date;
            Query.SelectionEnd = _anchor > date ? _anchor : date;
        }
        ResetPages();
    }

    internal UsageQueryRequest SnapshotQuery() => new()
    {
        Range = Query.Range,
        App = Query.App,
        Model = Query.Model,
        Search = Query.Search,
        Page = Query.Page,
        PageSize = Query.PageSize,
        SelectionStart = Query.SelectionStart,
        SelectionEnd = Query.SelectionEnd,
        PricingPath = Query.PricingPath
    };

    internal long GetSettingsVersion() => _settingsVersion;

    internal Task<UsagePageLoadResult> FetchPageAsync(
        UsageQueryRequest query, string metricKey, DateTimeOffset? syncAt, string status,
        bool busy, string traeState, bool loadSettings, long settingsVersion, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            UsageSettingsData? loadedSettings = null;
            bool settingsAttempted = false;
            string? initError = null;
            UsageViewData? data = null;
            TraeQuotaSnapshot? quota = null;
            string? queryError = null;
            DateTimeOffset now = DateTimeOffset.Now;

            _storeGate.Wait(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    EnsureDbInitializedCore();
                }
                catch (Exception) when (!(cancellationToken.IsCancellationRequested))
                {
                    initError = "无法打开本地用量数据。";
                }

                if (loadSettings)
                {
                    settingsAttempted = true;
                    try { loadedSettings = _store.LoadSettings(SettingsPath); }
                    catch (Exception) { initError ??= "无法打开本地用量数据。"; }
                }

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    data = query.App == UsageAppNames.Trae
                        ? _store.GetTraeView(DbPath, query, now)
                        : _store.GetClaudeView(DbPath, query, now);
                    int lastPage = Math.Max(1, _presentation.ComputeTotalPages(data.TotalRows, query.PageSize));
                    if (query.Page > lastPage)
                    {
                        query.Page = lastPage;
                        data = query.App == UsageAppNames.Trae
                            ? _store.GetTraeView(DbPath, query, now)
                            : _store.GetClaudeView(DbPath, query, now);
                    }
                    quota = _store.GetLatestTraeSnapshot(DbPath);
                }
                catch (Exception)
                {
                    data = null;
                    quota = null;
                    queryError = "无法读取本地用量数据。";
                }
            }
            finally
            {
                _storeGate.Release();
            }

            cancellationToken.ThrowIfCancellationRequested();
            string? errorStatus = queryError ?? initError;
            string normalStatus = IsPageQueryErrorStatus(status) ? string.Empty : status;
            string effectiveStatus = errorStatus ?? normalStatus;
            UsagePresentationSnapshot snapshot = _presentation.BuildPresentation(
                data, quota, query, metricKey, syncAt, effectiveStatus, busy, traeState, now);
            int effectivePage = Math.Clamp(snapshot.Page, 1, Math.Max(1, snapshot.TotalPages));

            return new UsagePageLoadResult
            {
                Data = data,
                Quota = quota,
                Snapshot = snapshot,
                Page = effectivePage,
                Settings = loadedSettings,
                LoadSettingsAttempted = settingsAttempted,
                SettingsVersion = settingsVersion,
                CapturedStatus = status,
                EffectiveStatus = effectiveStatus,
                ErrorStatus = errorStatus,
                MetricKey = metricKey,
                Busy = busy,
                TraeState = traeState,
                SyncAt = syncAt
            };
        }, CancellationToken.None);
    }

    internal bool ApplyPageResult(UsagePageLoadResult result)
    {
        bool settingsReadyBefore = SettingsLoaded;
        if (result.Settings != null && result.SettingsVersion == _settingsVersion)
            Settings = result.Settings;
        if (result.LoadSettingsAttempted) SettingsLoaded = true;

        _data = result.Data;
        Quota = result.Quota;
        if (string.Equals(Status, result.CapturedStatus, StringComparison.Ordinal))
        {
            if (result.ErrorStatus != null)
                Status = result.ErrorStatus;
            else if (IsPageQueryErrorStatus(Status))
                Status = string.Empty;
        }

        Query.Page = result.Page;
        if (!string.Equals(MetricKey, result.MetricKey, StringComparison.Ordinal) ||
            Busy != result.Busy ||
            !string.Equals(TraeState, result.TraeState, StringComparison.Ordinal) ||
            SyncAt != result.SyncAt ||
            !string.Equals(Status, result.EffectiveStatus, StringComparison.Ordinal))
        {
            RebuildPresentation(DateTimeOffset.Now);
        }
        else
        {
            Snapshot = result.Snapshot;
        }

        Query.Page = Math.Clamp(Snapshot.Page, 1, Math.Max(1, Snapshot.TotalPages));
        ApplyDetailRows();
        UpdateModelPage();
        HasLoadedData = true;
        return !settingsReadyBefore && SettingsLoaded;
    }

    private void ApplyDetailRows()
    {
        List<UsageFormattedDetailRow> next = Snapshot.DetailRows;
        bool same = DetailRows.Count == next.Count;
        if (same)
        {
            for (int i = 0; i < next.Count; i++)
            {
                if (!DetailRowEquals(DetailRows[i], next[i]))
                {
                    same = false;
                    break;
                }
            }
        }

        if (!same)
        {
            DetailRows.ReplaceAll(next);
            return;
        }

        for (int i = 0; i < next.Count; i++) DetailRows[i].RawRow = next[i].RawRow;
    }

    internal void RebuildPresentation() => RebuildPresentation(DateTimeOffset.Now);

    private void RebuildPresentation(DateTimeOffset now)
    {
        Snapshot = _presentation.BuildPresentation(_data, Quota, Query, MetricKey, SyncAt, Status, Busy, TraeState, now);
    }

    internal UsageHeatmapViewModelData GetHeatmap() =>
        Snapshot.Heatmap.Cells.Count > 0 ? Snapshot.Heatmap :
        _presentation.BuildHeatmap(_data, Query.App, MetricKey, Query.SelectionStart, Query.SelectionEnd, Busy);

    internal void UpdateModelPage()
    {
        int pages = Math.Max(1, _presentation.ComputeTotalPages(Snapshot.ModelRows.Count, Query.PageSize));
        ModelPage = Math.Clamp(ModelPage, 1, pages);
        List<UsageFormattedModelRow> pageRows = Snapshot.ModelRows
            .Skip((ModelPage - 1) * Query.PageSize).Take(Query.PageSize).ToList();

        bool same = ModelRows.Count == pageRows.Count;
        if (same)
        {
            for (int i = 0; i < pageRows.Count; i++)
            {
                if (!ModelRowEquals(ModelRows[i], pageRows[i]))
                {
                    same = false;
                    break;
                }
            }
        }

        if (!same)
        {
            ModelRows.ReplaceAll(pageRows);
            return;
        }

        for (int i = 0; i < pageRows.Count; i++) ModelRows[i].RawStats = pageRows[i].RawStats;
    }

    internal IReadOnlyList<UsageDetailSectionData> DetailSections() => SelectedRow is { } row
        ? _presentation.BuildRowDetailSections(row.RawRow, IsTrae) : Array.Empty<UsageDetailSectionData>();

    internal void SaveQuota(TraeQuotaSnapshot quota)
    {
        _store.SaveTraeSnapshot(DbPath, quota);
        Quota = quota;
    }

    internal void SaveSettings(UsageSettingsData settings)
    {
        _store.SaveSettings(SettingsPath, settings);
        Settings = settings;
        SettingsLoaded = true;
        _settingsVersion++;
    }

    internal void SetAutoTrae(bool enabled) => SaveSettings(new UsageSettingsData
    {
        Root = Settings.Root, RefreshOnVisible = Settings.RefreshOnVisible, AutoTrae = enabled
    });

    internal async Task<bool> ScanAsync(CancellationToken cancellationToken)
    {
        string configuredRoot = Settings.Root;
        string dbPath = DbPath;
        UsageClaudeScanResult outcome = await Task.Run(() =>
        {
            string root = configuredRoot;
            Dictionary<string, UsageCursorState> cursors;
            _storeGate.Wait(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureDbInitializedCore();
                cursors = _store.GetCursors(dbPath);
            }
            finally
            {
                _storeGate.Release();
            }

            if (string.IsNullOrWhiteSpace(root))
                root = IsAutomatedRun ? Path.Combine(Path.GetDirectoryName(dbPath)!, "fixture-projects") : _scanner.GetDefaultRoot();
            UsageClaudeScanResult scan = _scanner.Scan(root, cursors, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (scan.Available)
            {
                _storeGate.Wait(cancellationToken);
                try { _store.SaveClaudeScan(dbPath, scan.Rows, scan.Cursors); }
                finally { _storeGate.Release(); }
            }
            return scan;
        }, cancellationToken).ConfigureAwait(true);

        cancellationToken.ThrowIfCancellationRequested();
        if (!outcome.Available)
        {
            Status = "未找到 Claude Code 会话日志。";
            return false;
        }

        SyncAt = DateTimeOffset.Now;
        Status = outcome.Warnings.Count > 0 ? "Claude 用量已同步，部分日志未能读取。" : "Claude 用量已同步。";
        return outcome.Rows.Count > 0;
    }

    private static bool IsPageQueryErrorStatus(string? status) =>
        string.Equals(status, "无法读取本地用量数据。", StringComparison.Ordinal) ||
        string.Equals(status, "无法打开本地用量数据。", StringComparison.Ordinal);

    private void EnsureDbInitializedCore()
    {
        if (_dbInitialized) return;
        string? dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _store.InitializeDb(DbPath);
        _dbInitialized = true;
    }

    private static bool DetailRowEquals(UsageFormattedDetailRow a, UsageFormattedDetailRow b) =>
        string.Equals(a.Id, b.Id, StringComparison.Ordinal) &&
        string.Equals(a.TimeText, b.TimeText, StringComparison.Ordinal) &&
        string.Equals(a.TimeFull, b.TimeFull, StringComparison.Ordinal) &&
        string.Equals(a.TimestampUtc, b.TimestampUtc, StringComparison.Ordinal) &&
        string.Equals(a.Model, b.Model, StringComparison.Ordinal) &&
        string.Equals(a.Client, b.Client, StringComparison.Ordinal) &&
        string.Equals(a.Source, b.Source, StringComparison.Ordinal) &&
        string.Equals(a.InputText, b.InputText, StringComparison.Ordinal) &&
        string.Equals(a.OutputText, b.OutputText, StringComparison.Ordinal) &&
        string.Equals(a.CacheWriteText, b.CacheWriteText, StringComparison.Ordinal) &&
        string.Equals(a.CacheReadText, b.CacheReadText, StringComparison.Ordinal) &&
        string.Equals(a.TotalTokensText, b.TotalTokensText, StringComparison.Ordinal) &&
        string.Equals(a.BillableTokensText, b.BillableTokensText, StringComparison.Ordinal) &&
        string.Equals(a.CostText, b.CostText, StringComparison.Ordinal) &&
        string.Equals(a.CacheHitRateText, b.CacheHitRateText, StringComparison.Ordinal) &&
        string.Equals(a.RequestCountText, b.RequestCountText, StringComparison.Ordinal) &&
        string.Equals(a.StopReason, b.StopReason, StringComparison.Ordinal) &&
        a.SortTotalTokens == b.SortTotalTokens &&
        a.SortCost == b.SortCost;

    private static bool ModelRowEquals(UsageFormattedModelRow a, UsageFormattedModelRow b) =>
        string.Equals(a.Model, b.Model, StringComparison.Ordinal) &&
        string.Equals(a.RequestCountText, b.RequestCountText, StringComparison.Ordinal) &&
        string.Equals(a.RecordsText, b.RecordsText, StringComparison.Ordinal) &&
        string.Equals(a.TotalTokensText, b.TotalTokensText, StringComparison.Ordinal) &&
        string.Equals(a.BillableTokensText, b.BillableTokensText, StringComparison.Ordinal) &&
        string.Equals(a.InputText, b.InputText, StringComparison.Ordinal) &&
        string.Equals(a.OutputText, b.OutputText, StringComparison.Ordinal) &&
        string.Equals(a.CacheWriteText, b.CacheWriteText, StringComparison.Ordinal) &&
        string.Equals(a.CacheReadText, b.CacheReadText, StringComparison.Ordinal) &&
        string.Equals(a.CostText, b.CostText, StringComparison.Ordinal) &&
        string.Equals(a.CacheHitRateText, b.CacheHitRateText, StringComparison.Ordinal) &&
        a.SortTotalTokens == b.SortTotalTokens &&
        a.SortCost == b.SortCost;
}

internal sealed class UsagePageLoadResult
{
    internal UsageViewData? Data { get; set; }
    internal TraeQuotaSnapshot? Quota { get; set; }
    internal UsagePresentationSnapshot Snapshot { get; set; } = new();
    internal int Page { get; set; }
    internal UsageSettingsData? Settings { get; set; }
    internal bool LoadSettingsAttempted { get; set; }
    internal long SettingsVersion { get; set; }
    internal string CapturedStatus { get; set; } = string.Empty;
    internal string EffectiveStatus { get; set; } = string.Empty;
    internal string? ErrorStatus { get; set; }
    internal string MetricKey { get; set; } = UsageMetricKeys.Tokens;
    internal bool Busy { get; set; }
    internal string TraeState { get; set; } = "Idle";
    internal DateTimeOffset? SyncAt { get; set; }
}

internal sealed record UsageColumnOption(string Key, string Label, string BindingPath, bool IsDefault, string? SortPath = null)
{
    internal bool IsVisible { get; set; } = IsDefault;
}
