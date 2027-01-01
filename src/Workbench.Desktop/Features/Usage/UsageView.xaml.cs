using System;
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

public partial class UsageView : UserControl, IShellRefreshable, IShellManualRefreshable, IDisposable
{
    private const string MissingQuota = "同步或手工录入后显示";
    private readonly IUsageDialogService _dialogs;
    private readonly UsageChartRenderer _chart;
    private readonly UsageHeatmapRenderer _heatmap;
    private readonly UsageSettingsOverlayController _settings;
    private readonly UsageTraeGuideController _trae;
    private readonly UsageTraeAutoCheck _autoCheck;
    private readonly bool _ownsAutoCheck;
    private Window? _host;
    private CancellationTokenSource? _scan;
    private bool _restartClaudeScan;
    private bool _disposed;
    private bool _pageVisible;
    private bool _rendering;

    public UsageView(IUsageStore store, IClaudeUsageScanner scanner, ITraeCredentialStore credentials,
        ITraeSyncService sync, IUsagePresentationEngine presentation, string stateDir,
        IUsageDialogService? dialogService = null, bool isAutomatedRun = false, UsageTraeAutoCheck? traeAutoCheck = null)
    {
        InitializeComponent();
        ThemeResources.Attach(this);
        ViewModel = new UsageViewModel(store, scanner, presentation, stateDir, isAutomatedRun);
        _dialogs = dialogService ?? new UsageDialogService();
        _chart = new UsageChartRenderer(UsageChartAxis, UsageChartPlot, UsageChartLabels);
        _heatmap = new UsageHeatmapRenderer(this, SelectHeatmapDay);
        _settings = new UsageSettingsOverlayController(this, ViewModel, credentials);
        _ownsAutoCheck = traeAutoCheck == null;
        _autoCheck = traeAutoCheck ?? new UsageTraeAutoCheck(store, credentials, sync, stateDir, Dispatcher);
        _trae = new UsageTraeGuideController(this, ViewModel, credentials, _autoCheck, presentation, _settings);
        _trae.ApplyLatestAutoCheck();
        InitializeColumns();
        UsageGrid.ItemsSource = ViewModel.DetailRows;
        WireControls();
        Loaded += AttachHost;
        Loaded += OnLoadedInitialLoad;
    }

    public UsageViewModel ViewModel { get; }

    public void RefreshPage() => QueryPage();

    public void TriggerManualRefresh()
    {
        if (_disposed) return;
        if (!ViewModel.IsTrae) _ = ScanClaudeAsync();
        if (ViewModel.Query.App != UsageAppNames.Claude) _ = _trae.SyncAsync();
    }

    public void ApplyTheme(WorkbenchTheme theme) => ThemeResources.SwapThemeSlot(Resources, theme);

    public void SetPageVisible(bool visible)
    {
        if (_disposed || visible == _pageVisible) return;
        _pageVisible = visible;
        if (visible)
        {
            if (_ownsAutoCheck && !ViewModel.IsAutomatedRun) _autoCheck.Start();
            if (_hasLoadedOnce && !_dataDirty)
            {
                _visibleEntryPending = false;
                if (!ViewModel.IsTrae && ViewModel.Settings.RefreshOnVisible) _ = ScanClaudeAsync();
            }
            else
            {
                _visibleEntryPending = true;
                if (!_isQueryLoading) QueryPage();
            }
        }
        else _visibleEntryPending = false;
    }

    internal static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal void SetOverlay(Grid overlay, bool open, IInputElement focus)
    {
        if (_disposed) return;
        overlay.Visibility = VisibleWhen(open);
        UsageMain.IsEnabled = UsageDetailOverlay.Visibility != Visibility.Visible && !_settings.IsOpen && !_trae.IsOpen;
        if (IsLoaded) Keyboard.Focus(focus);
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
                _trae.ApplyLatestAutoCheck();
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
        UsageSearchClear.Click += (_, _) =>
        {
            UsageSearch.Clear();
            UsageSearch.Focus();
        };
        UsageSearch.TextChanged += (_, _) =>
        {
            UsageSearchClear.Visibility = VisibleWhen(UsageSearch.Text.Length > 0);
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
        UsageSync.Click += (_, _) => TriggerManualRefresh();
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
                ViewModel.RebuildPresentation();
                Render();
                QueryPage();
            }
        }
        catch (Exception)
        {
            ViewModel.Status = "无法保存手工录入的额度。";
            UpdateStatus();
        }
    }

    internal void ScanChangedClaudeRoot()
    {
        if (_disposed) return;
        if (_scan == null)
        {
            _ = ScanClaudeAsync();
            return;
        }
        _restartClaudeScan = true;
        _scan.Cancel();
    }

    internal void MarkTraeDataChanged()
    {
        if (_disposed) return;
        _dataDirty = true;
        if (_pageVisible && ViewModel.Query.App != UsageAppNames.Claude) QueryPage();
    }

    private async Task ScanClaudeAsync()
    {
        if (_disposed || _scan != null) return;
        using var operation = new CancellationTokenSource();
        _scan = operation;
        ViewModel.Busy = true;
        ViewModel.Status = "正在扫描 Claude Code 会话…";
        UpdateStatus();
        bool dataChanged = false;
        try { dataChanged = await ViewModel.ScanAsync(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception) { ViewModel.Status = "无法同步 Claude Code 用量。"; }
        finally
        {
            _scan = null;
            if (!_disposed)
            {
                ViewModel.Busy = false;
                if (_restartClaudeScan)
                {
                    _restartClaudeScan = false;
                    _ = ScanClaudeAsync();
                }
                else if (dataChanged) QueryPage();
                else UpdateStatus();
            }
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
        Loaded -= OnLoadedInitialLoad;
        if (_host != null) _host.Closed -= HostClosed;
        _host = null;
        _visibleEntryPending = false;
        try { _queryCts?.Cancel(); } catch { }
        _scan?.Cancel();
        _trae.Dispose();
        if (_ownsAutoCheck) _autoCheck.Dispose();
        TraeSettingsPassword.Clear();
    }
}
