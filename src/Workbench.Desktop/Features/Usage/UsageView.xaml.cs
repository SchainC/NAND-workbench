using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Usage;

public partial class UsageView : UserControl, IShellRefreshable, IDisposable
{
    private const string MissingQuota = "同步或手工录入后显示";
    private readonly IUsageDialogService _dialogs;
    private readonly UsageChartRenderer _chart;
    private readonly UsageHeatmapRenderer _heatmap;
    private readonly UsageSettingsOverlayController _settings;
    private readonly UsageTraeGuideController _trae;
    private Window? _host;
    private CancellationTokenSource? _scan;
    private bool _disposed;
    private bool _pageVisible;
    private bool _rendering;

    public UsageView(IUsageStore store, IClaudeUsageScanner scanner, ITraeCredentialStore credentials,
        ITraeSyncService sync, IUsagePresentationEngine presentation, string stateDir,
        IUsageDialogService? dialogService = null, bool isAutomatedRun = false)
    {
        InitializeComponent();
        ThemeResources.Attach(this);
        ViewModel = new UsageViewModel(store, scanner, presentation, stateDir, isAutomatedRun);
        _dialogs = dialogService ?? new UsageDialogService();
        _chart = new UsageChartRenderer(UsageChartAxis, UsageChartPlot, UsageChartLabels);
        _heatmap = new UsageHeatmapRenderer(this, SelectHeatmapDay);
        _settings = new UsageSettingsOverlayController(this, ViewModel, credentials);
        _trae = new UsageTraeGuideController(this, ViewModel, credentials, sync, presentation, _settings);
        InitializeColumns();
        UsageGrid.ItemsSource = ViewModel.DetailRows;
        WireControls();
        Loaded += AttachHost;
        QueryPage();
    }

    public UsageViewModel ViewModel { get; }

    public void RefreshPage() => QueryPage();

    public void ApplyTheme(WorkbenchTheme theme) => ThemeResources.SwapThemeSlot(Resources, theme);

    public void SetPageVisible(bool visible)
    {
        if (_disposed || visible == _pageVisible) return;
        _pageVisible = visible;
        if (visible)
        {
            QueryPage();
            if (!ViewModel.IsTrae && ViewModel.Settings.RefreshOnVisible) _ = ScanClaudeAsync();
        }
        _trae.SetPageVisible(visible);
    }

    internal static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal void SetOverlay(Grid overlay, bool open, IInputElement focus)
    {
        if (_disposed) return;
        overlay.Visibility = VisibleWhen(open);
        UsageMain.IsEnabled = UsageDetailOverlay.Visibility != Visibility.Visible && !_settings.IsOpen && !_trae.IsOpen;
        if (IsLoaded) Keyboard.Focus(focus);
    }

    internal void QueryPage()
    {
        if (_disposed) return;
        ViewModel.Refresh();
        Render();
    }

    internal void StartTraeApiSync() => _ = _trae.StartApiAsync();

    internal void ShowTraeRows()
    {
        ViewModel.SetApp(UsageAppNames.Trae);
        ViewModel.SetRange(UsageRangeNames.Days30);
        ViewModel.Query.Search = string.Empty;
        _rendering = true;
        UsageSearch.Text = string.Empty;
        UsageAppTrae.IsChecked = true;
        UsageTabRows.IsChecked = true;
        _rendering = false;
        SetTableTab("rows");
        QueryPage();
        UsageBody.ScrollToTop();
    }

    internal void UpdateStatus()
    {
        if (_disposed) return;
        ViewModel.RebuildPresentation();
        UsageStatus.Text = string.IsNullOrEmpty(ViewModel.Status) ? ViewModel.Snapshot.StatusText : ViewModel.Status;
        UsageSyncLabel.Text = ViewModel.Busy ? "正在同步 Claude…" : TextOr(ViewModel.Snapshot.SyncLabelText, "立即同步");
        UsageSync.IsEnabled = !ViewModel.Busy || ViewModel.Query.App != UsageAppNames.Claude;
    }

    private void WireControls()
    {
        foreach (RadioButton app in new[] { UsageAppAll, UsageAppClaude, UsageAppTrae })
            app.Checked += (_, _) =>
            {
                if (_rendering) return;
                ViewModel.SetApp((string)app.Tag);
                QueryPage();
            };
        foreach (RadioButton metric in new[] { UsageKpiTokens, UsageKpiCost, UsageKpiRequests, UsageKpiCache })
            metric.Checked += (_, _) =>
            {
                if (_rendering) return;
                ViewModel.MetricKey = (string)metric.Tag;
                ViewModel.RebuildPresentation();
                Render();
            };
        foreach (RadioButton tab in new[] { UsageTabRows, UsageTabModels })
            tab.Checked += (_, _) => { if (!_rendering) SetTableTab((string)tab.Tag); };
        foreach (Button range in new[] { UsageRangeToday, UsageRange7d, UsageRange30d, UsageRangeHeatmap })
            range.Click += (_, _) =>
            {
                UsageRangePopup.IsOpen = false;
                ViewModel.SetRange((string)range.Tag);
                QueryPage();
            };

        UsageRange.Click += (_, _) => UsageRangePopup.IsOpen = !UsageRangePopup.IsOpen;
        UsageModel.Click += (_, _) => OpenModelPopup();
        UsageColumnsButton.Click += (_, _) => UsageColumnPopup.IsOpen = !UsageColumnPopup.IsOpen;
        UsageMetricMoreToggle.Checked += (_, _) => UsageMetricMore.Visibility = Visibility.Visible;
        UsageMetricMoreToggle.Unchecked += (_, _) => UsageMetricMore.Visibility = Visibility.Collapsed;
        UsageHeatmapClear.Click += (_, _) => { ViewModel.SetSelection(null, false); QueryPage(); };
        UsageSearch.TextChanged += (_, _) =>
        {
            if (_rendering) return;
            ViewModel.Query.Search = UsageSearch.Text.Trim();
            ViewModel.ResetPages();
            QueryPage();
        };
        UsagePagePrev.Click += (_, _) => JumpToPage(ViewModel.CurrentPage - 1);
        UsagePageNext.Click += (_, _) => JumpToPage(ViewModel.CurrentPage + 1);
        UsagePageInput.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (int.TryParse(UsagePageInput.Text, out int page)) JumpToPage(page);
            else RenderPager();
        };
        UsagePageSize.SelectionChanged += (_, _) =>
        {
            if (UsagePageSize.SelectedItem is ComboBoxItem item && int.TryParse(item.Content?.ToString(), out int size))
            {
                ViewModel.Query.PageSize = size;
                ViewModel.ResetPages();
                QueryPage();
                UsageBody.ScrollToTop();
            }
        };
        UsageBody.ScrollChanged += (_, _) => UsageScrollTop.Visibility = VisibleWhen(UsageBody.VerticalOffset > 0);
        UsageScrollTop.Click += (_, _) => UsageBody.ScrollToTop();
        UsageGrid.PreviewMouseWheel += (_, e) =>
        {
            if (e.Handled) return;
            UsageBody.ScrollToVerticalOffset(UsageBody.VerticalOffset - e.Delta / 3.0);
            e.Handled = true;
        };
        UsageGrid.SelectionChanged += (_, _) => OpenDetail();
        UsageGrid.MouseDoubleClick += (_, _) =>
        {
            if (UsageGrid.SelectedItem is not UsageFormattedModelRow model) return;
            ViewModel.Query.Model = model.Model;
            ViewModel.ResetPages();
            UsageTabRows.IsChecked = true;
            QueryPage();
        };
        UsageGrid.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) OpenDetail();
        };
        UsageDetailClose.Click += (_, _) => CloseDetail();
        UsageDetailScrim.MouseLeftButtonDown += (_, _) => CloseDetail();
        UsageSync.Click += (_, _) =>
        {
            if (!ViewModel.IsTrae) _ = ScanClaudeAsync();
            if (ViewModel.Query.App != UsageAppNames.Claude) _ = _trae.SyncAsync(automatic: false);
        };
        UsageCalibrate.Click += (_, _) => CalibrateQuota();
        UsageOfficial.Click += (_, _) => _trae.OpenOfficial();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) e.Handled = CloseActiveOverlay(); };
    }

    private void InitializeColumns()
    {
        foreach (UsageColumnOption option in ViewModel.Columns)
        {
            var column = new DataGridTextColumn
            {
                Header = option.Label,
                Binding = new Binding(option.BindingPath),
                SortMemberPath = option.SortPath ?? option.BindingPath,
                Visibility = VisibleWhen(option.IsVisible)
            };
            column.ElementStyle = (Style)FindResource("DataGrid.Number");
            UsageGrid.Columns.Add(column);
            var checkBox = new CheckBox { Content = option.Label, Tag = option.Key, IsChecked = option.IsVisible,
                Style = (Style)FindResource("CheckBox.Base"), Margin = new Thickness(0, 2, 0, 2) };
            checkBox.Checked += (_, _) => column.Visibility = VisibleWhen(option.IsVisible = true);
            checkBox.Unchecked += (_, _) => column.Visibility = VisibleWhen(option.IsVisible = false);
            UsageColumnOptions.Children.Add(checkBox);
        }
        UsageColumnsReset.Click += (_, _) =>
        {
            for (int index = 0; index < ViewModel.Columns.Count; index++)
                ((CheckBox)UsageColumnOptions.Children[index]).IsChecked = ViewModel.Columns[index].IsDefault;
        };
    }

    private void OpenModelPopup()
    {
        if (UsageModelPopup.IsOpen) { UsageModelPopup.IsOpen = false; return; }
        UsageModelOptions.Children.Clear();
        AddModelOption(null);
        foreach (string model in ViewModel.Snapshot.ModelOptions.Where(model => !string.IsNullOrWhiteSpace(model)).Distinct())
            AddModelOption(model);
        UsageModelPopup.IsOpen = true;
    }

    private void AddModelOption(string? model)
    {
        var button = new Button { Content = model ?? "全部模型", Tag = model, Style = (Style)FindResource("Usage.MenuItem") };
        button.Click += (_, _) =>
        {
            UsageModelPopup.IsOpen = false;
            ViewModel.Query.Model = model;
            ViewModel.ResetPages();
            QueryPage();
        };
        UsageModelOptions.Children.Add(button);
    }

    private void SetTableTab(string tab)
    {
        ViewModel.SetTableTab(tab);
        UsageGrid.Columns[0].Visibility = VisibleWhen(!ViewModel.IsModels);
        UsageGrid.ItemsSource = ViewModel.IsModels ? ViewModel.ModelRows : ViewModel.DetailRows;
        RenderPager();
    }

    private void JumpToPage(int page)
    {
        page = Math.Clamp(page, 1, ViewModel.TotalPages);
        if (ViewModel.IsModels)
        {
            ViewModel.ModelPage = page;
            ViewModel.UpdateModelPage();
            RenderPager();
        }
        else if (page != ViewModel.Query.Page)
        {
            ViewModel.Query.Page = page;
            QueryPage();
        }
        else RenderPager();
        UsageBody.ScrollToTop();
    }

    private void SelectHeatmapDay(DateTime date, bool extend)
    {
        ViewModel.SetSelection(date, extend);
        QueryPage();
    }

    private void Render()
    {
        UsagePresentationSnapshot data = ViewModel.Snapshot;
        UsageRangeLabel.Text = TextOr(data.RangeLabel, ViewModel.Query.Range switch
        {
            UsageRangeNames.Days7 => "近 7 天", UsageRangeNames.Days30 => "近 30 天",
            UsageRangeNames.Heatmap => "年度热力图", _ => "当天"
        });
        UsageModelLabel.Text = TextOr(data.ModelLabel, ViewModel.Query.Model ?? "全部模型");
        UsageStatus.Text = TextOr(ViewModel.Status, data.StatusText);
        UsageSyncLabel.Text = ViewModel.Busy ? "正在同步 Claude…" : TextOr(data.SyncLabelText, "立即同步");
        UsageSync.IsEnabled = !ViewModel.Busy || ViewModel.Query.App != UsageAppNames.Claude;

        UsageQuotaBannerData quota = data.QuotaBanner;
        UsageQuotaCard.Visibility = VisibleWhen(quota.IsVisible || ViewModel.Query.App != UsageAppNames.Claude);
        UsageQuotaSummary.Text = quota.HasQuota ? TextOr(quota.SummaryText, MissingQuota) : MissingQuota;
        UsageQuotaSource.Text = quota.HasQuota ? quota.DetailText : string.Empty;
        UsageQuotaReset.Text = quota.HasQuota ? quota.ResetText : string.Empty;
        UsageQuotaProgress.Visibility = VisibleWhen(quota.HasQuota);
        UsageQuotaProgress.Value = double.IsFinite(quota.ProgressRatio) ? Math.Clamp(quota.ProgressRatio, 0, 1) : 0;
        UsageSettingsQuota.Text = UsageQuotaSummary.Text;

        RenderKpi(UsageKpiTokens, UsageTokensLabel, UsageTokens, UsageTokensSecondary, "总 Token");
        RenderKpi(UsageKpiCost, UsageCostLabel, UsageCost, UsageCostSecondary, "总成本 · USD");
        RenderKpi(UsageKpiRequests, UsageRequestLabel, UsageRequests, UsageRequestsSecondary, "总请求数");
        RenderKpi(UsageKpiCache, UsageCacheLabel, UsageCacheRate, UsageCacheSecondary, "缓存命中率");
        UsageSubInput.Text = data.SubInputText;
        UsageSubOutput.Text = data.SubOutputText;
        UsageSubCacheWrite.Text = data.SubCacheWriteText;
        UsageSubCacheRead.Text = data.SubCacheReadText;

        bool isHeatmap = ViewModel.Query.Range == UsageRangeNames.Heatmap;
        UsageChartTitle.Text = TextOr(data.ChartTitle, isHeatmap ? "年度用量热力图" : "用量趋势");
        UsageChartPanel.Visibility = VisibleWhen(!isHeatmap);
        UsageHeatmap.Visibility = VisibleWhen(isHeatmap);
        if (isHeatmap)
        {
            UsageHeatmapViewModelData heatmap = ViewModel.GetHeatmap();
            if (!string.IsNullOrWhiteSpace(heatmap.Title)) UsageChartTitle.Text = heatmap.Title;
            _heatmap.Render(heatmap);
        }
        else
        {
            bool showChart = data.ShowChart && data.ChartBars.Count > 0;
            UsageChart.Visibility = VisibleWhen(showChart);
            UsageChartEmpty.Visibility = VisibleWhen(!showChart);
            UsageChartEmpty.Text = TextOr(data.ChartEmptyText, "此范围暂无趋势数据");
            if (showChart) _chart.Render(data);
        }
        RenderPager();
    }

    private void RenderKpi(RadioButton button, TextBlock label, TextBlock value, TextBlock secondary, string fallback)
    {
        var card = ViewModel.Snapshot.KpiCards.Find(item => item.MetricKey == (string)button.Tag);
        button.Visibility = VisibleWhen(card?.IsVisible ?? true);
        label.Text = TextOr(card?.Label, fallback);
        value.Text = TextOr(card?.PrimaryValue, "—");
        secondary.Text = card?.SecondaryText ?? string.Empty;
        secondary.Visibility = VisibleWhen(secondary.Text.Length > 0);
    }

    private void RenderPager()
    {
        UsageTabRowsCount.Text = ViewModel.Snapshot.TotalRows.ToString(CultureInfo.CurrentCulture);
        UsageTabModelsCount.Text = ViewModel.Snapshot.ModelRows.Count.ToString(CultureInfo.CurrentCulture);
        UsagePageText.Text = $"共 {ViewModel.TotalItems:N0} {(ViewModel.IsModels ? "个模型" : "条记录")}";
        UsagePageInput.Text = ViewModel.CurrentPage.ToString(CultureInfo.CurrentCulture);
        UsagePageTotalPages.Text = $"/ {ViewModel.TotalPages}";
        UsagePagePrev.IsEnabled = ViewModel.CurrentPage > 1;
        UsagePageNext.IsEnabled = ViewModel.CurrentPage < ViewModel.TotalPages;
        UsageGridEmpty.Visibility = VisibleWhen(ViewModel.TotalItems == 0);
    }

    private void OpenDetail()
    {
        if (_disposed || ViewModel.IsModels || UsageGrid.SelectedItem is not UsageFormattedDetailRow row) return;
        ViewModel.SelectedRow = row;
        UsageDetailTitle.Text = TextOr(row.Model, "用量明细");
        UsageDetailFields.Children.Clear();
        foreach (UsageDetailSectionData section in ViewModel.DetailSections())
        {
            UsageDetailFields.Children.Add(new TextBlock { Text = section.Title,
                Style = (Style)FindResource("Text.Section"), Margin = new Thickness(0, 8, 0, 4) });
            foreach (string line in section.Lines)
                UsageDetailFields.Children.Add(new TextBlock { Text = line, Style = (Style)FindResource("Text.Wrap") });
        }
        SetOverlay(UsageDetailOverlay, true, UsageDetailClose);
    }

    private void CloseDetail()
    {
        UsageGrid.SelectedItem = null;
        ViewModel.SelectedRow = null;
        SetOverlay(UsageDetailOverlay, false, UsageGrid);
    }

    private bool CloseActiveOverlay()
    {
        if (_trae.IsOpen) _trae.Close();
        else if (_settings.IsOpen) _settings.Close();
        else if (UsageDetailOverlay.Visibility == Visibility.Visible) CloseDetail();
        else return false;
        return true;
    }

    internal void CalibrateQuota()
    {
        try
        {
            if (_dialogs.ShowCalibrationDialog(Window.GetWindow(this), ViewModel.Quota) is { } quota)
            {
                ViewModel.SaveQuota(quota);
                QueryPage();
            }
        }
        catch (Exception)
        {
            ViewModel.Status = "无法保存手工录入的额度。";
            UpdateStatus();
        }
    }

    private async Task ScanClaudeAsync()
    {
        if (_disposed || _scan != null) return;
        using var operation = new CancellationTokenSource();
        _scan = operation;
        ViewModel.Busy = true;
        ViewModel.Status = "正在扫描 Claude Code 会话…";
        UpdateStatus();
        try { await ViewModel.ScanAsync(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception) { ViewModel.Status = "无法同步 Claude Code 用量。"; }
        finally
        {
            _scan = null;
            ViewModel.Busy = false;
            QueryPage();
        }
    }

    private static string TextOr(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private void AttachHost(object sender, RoutedEventArgs e)
    {
        Window? window = Window.GetWindow(this);
        if (_disposed || window == null || ReferenceEquals(_host, window)) return;
        if (_host != null) _host.Closed -= HostClosed;
        _host = window;
        _host.Closed += HostClosed;
    }

    private void HostClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loaded -= AttachHost;
        if (_host != null) _host.Closed -= HostClosed;
        _host = null;
        _scan?.Cancel();
        _trae.Dispose();
        TraeSettingsPassword.Clear();
    }
}
