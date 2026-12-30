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
    private UsageViewData? _data;
    private DateTime? _anchor;

    internal UsageViewModel(IUsageStore store, IClaudeUsageScanner scanner,
        IUsagePresentationEngine presentation, string stateDir, bool automated)
    {
        _store = store;
        _scanner = scanner;
        _presentation = presentation;
        IsAutomatedRun = automated;
        string directory = Path.Combine(stateDir, "usage");
        DbPath = Path.Combine(directory, "usage.db");
        SettingsPath = Path.Combine(directory, "settings.json");
        BrowserProfilePath = Path.Combine(directory, "trae-browser-profile");
        Settings = new UsageSettingsData();
        try
        {
            Directory.CreateDirectory(directory);
            _store.InitializeDb(DbPath);
            Settings = _store.LoadSettings(SettingsPath);
        }
        catch (Exception)
        {
            Status = "无法打开本地用量数据。";
        }
    }

    internal string DbPath { get; }
    internal string SettingsPath { get; }
    internal string BrowserProfilePath { get; }
    internal bool IsAutomatedRun { get; }
    internal UsageSettingsData Settings { get; private set; }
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
        if (!extend || !_anchor.HasValue || !date.HasValue)
            _anchor = date;
        Query.SelectionStart = _anchor < date ? _anchor : date;
        Query.SelectionEnd = _anchor > date ? _anchor : date;
        ResetPages();
    }

    internal void Refresh()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        try
        {
            _data = IsTrae ? _store.GetTraeView(DbPath, Query, now) : _store.GetClaudeView(DbPath, Query, now);
            int lastPage = Math.Max(1, _presentation.ComputeTotalPages(_data.TotalRows, Query.PageSize));
            if (Query.Page > lastPage)
            {
                Query.Page = lastPage;
                _data = IsTrae ? _store.GetTraeView(DbPath, Query, now) : _store.GetClaudeView(DbPath, Query, now);
            }
            Quota = _store.GetLatestTraeSnapshot(DbPath);
        }
        catch (Exception)
        {
            _data = null;
            Quota = null;
            Status = "无法读取本地用量数据。";
        }

        RebuildPresentation(now);
        Query.Page = Math.Clamp(Snapshot.Page, 1, Math.Max(1, Snapshot.TotalPages));
        DetailRows.ReplaceAll(Snapshot.DetailRows);
        UpdateModelPage();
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
        ModelRows.ReplaceAll(Snapshot.ModelRows.Skip((ModelPage - 1) * Query.PageSize).Take(Query.PageSize).ToList());
    }

    internal IReadOnlyList<UsageDetailSectionData> DetailSections() => SelectedRow is { } row
        ? _presentation.BuildRowDetailSections(row.RawRow, IsTrae) : Array.Empty<UsageDetailSectionData>();

    internal void SaveQuota(TraeQuotaSnapshot quota) => _store.SaveTraeSnapshot(DbPath, quota);

    internal void SaveSettings(UsageSettingsData settings)
    {
        _store.SaveSettings(SettingsPath, settings);
        Settings = settings;
    }

    internal void SetAutoTrae(bool enabled) => SaveSettings(new UsageSettingsData
    {
        Root = Settings.Root, RefreshOnVisible = Settings.RefreshOnVisible, AutoTrae = enabled
    });

    internal async Task ScanAsync(CancellationToken cancellationToken)
    {
        string root = Settings.Root;
        var result = await Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(root))
                root = IsAutomatedRun ? Path.Combine(Path.GetDirectoryName(DbPath)!, "fixture-projects") : _scanner.GetDefaultRoot();
            return _scanner.Scan(root, _store.GetCursors(DbPath), cancellationToken);
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Available)
        {
            _store.SaveClaudeScan(DbPath, result.Rows, result.Cursors);
            SyncAt = DateTimeOffset.Now;
            Status = result.Warnings.Count > 0 ? "Claude 用量已同步，部分日志未能读取。" : "Claude 用量已同步。";
        }
        else
        {
            Status = "未找到 Claude Code 会话日志。";
        }
    }
}

internal sealed record UsageColumnOption(string Key, string Label, string BindingPath, bool IsDefault, string? SortPath = null)
{
    internal bool IsVisible { get; set; } = IsDefault;
}
