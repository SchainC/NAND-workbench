using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.UsedBlocks
{
    public partial class UsedBlocksView : UserControl, IShellRefreshable, IDisposable
    {
        private bool _disposed;
        private bool _syncingView;
        private Window? _hostWindow;

        public UsedBlocksView() : this(null, null) { }

        public UsedBlocksView(IUsedBlocksService? service, IUsedBlocksDialogService? dialogs = null)
        {
            EnsureAppResources();
            InitializeComponent();
            ThemeResources.Attach(this);

            IUsedBlocksService effectiveService = service ?? new UsedBlocksDesignerService();
            ViewModel = new UsedBlocksViewModel(effectiveService);
            Controller = new UsedBlocksController(ViewModel, effectiveService, dialogs ?? new UsedBlocksDialogService(), Dispatcher);

            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ViewModel.EditorSyncRequested += OnEditorSyncRequested;
            Controller.DataSelectionRequested += OnDataSelectionRequested;
            Controller.ScriptSelectionRequested += OnScriptSelectionRequested;
            Controller.SelectAllScriptsRequested += OnSelectAllScriptsRequested;

            UsedBlocksVersionText.Text = ViewModel.VersionText;
            UsedBlocksDataGrid.ItemsSource = ViewModel.DataItems;
            UsedBlocksJobGrid.ItemsSource = ViewModel.Jobs;
            UsedBlocksChangeGrid.ItemsSource = ViewModel.Changes;
            UsedBlocksCaseGrid.ItemsSource = ViewModel.CaseRows;
            UsedBlocksLegendGrid.ItemsSource = ViewModel.ColorGroups;
            RegisterName("UsedBlocksScriptsGrid", UsedBlocksJobGrid);
            RegisterName("UsedBlocksChangesGrid", UsedBlocksChangeGrid);
            RegisterName("UsedBlocksCasesGrid", UsedBlocksCaseGrid);

            WireEvents();
            SyncAllControls();
            Loaded += OnLoaded;
        }

        public UsedBlocksViewModel ViewModel { get; }
        public UsedBlocksController Controller { get; }
        public bool IsDisposed => _disposed;
        public IUsedBlocksDialogService Dialogs
        {
            get => Controller.Dialogs;
            set => Controller.Dialogs = value ?? new UsedBlocksDialogService();
        }

        public DataGrid UsedBlocksScriptsGrid => UsedBlocksJobGrid;
        public DataGrid UsedBlocksChangesGrid => UsedBlocksChangeGrid;
        public DataGrid UsedBlocksCasesGrid => UsedBlocksCaseGrid;

        public void ApplyTheme(WorkbenchTheme theme)
        {
            ThemeResources.ApplyGlobalTheme(theme);
            ThemeResources.SwapThemeSlot(Resources, theme);
        }

        public void RefreshPage()
        {
            if (_disposed) return;
            ViewModel.RefreshDerivedCounts();
            ViewModel.RefreshActionStates();
            SyncAllControls();
        }

        public Task DropPathsAsync(string kind, IReadOnlyList<string> paths) => Controller.StartDropAsync(kind, paths);
        public Task StartAnalyzeAsync() => Controller.StartAnalyzeAsync();
        public Task StartExportAsync(string? destination = null) => Controller.StartExportAsync(destination);
        public void CancelCurrentTask() => Controller.CancelCurrentTask();

        public void CopySelectedDataPaths() =>
            UsedBlocksController.CopyPathsToClipboard(UsedBlocksDataGrid.SelectedItems.Cast<string>());

        public void CopySelectedScriptPaths() =>
            UsedBlocksController.CopyPathsToClipboard(GetSelectedJobs().Select(j => j.Path));

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Loaded -= OnLoaded;
            if (_hostWindow != null)
            {
                _hostWindow.Closed -= OnHostWindowClosed;
                _hostWindow = null;
            }
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.EditorSyncRequested -= OnEditorSyncRequested;
            Controller.DataSelectionRequested -= OnDataSelectionRequested;
            Controller.ScriptSelectionRequested -= OnScriptSelectionRequested;
            Controller.SelectAllScriptsRequested -= OnSelectAllScriptsRequested;
            Controller.Dispose();
        }

        private void WireEvents()
        {
            foreach (RadioButton tab in new[] { UsedBlocksTabConfig, UsedBlocksTabChanges, UsedBlocksTabCases, UsedBlocksTabNotes, UsedBlocksTabLegend })
                tab.Checked += OnMainTabChecked;
            UsedBlocksSourceTabData.Checked += OnSourceTabChecked;
            UsedBlocksSourceTabJson.Checked += OnSourceTabChecked;
            UsedBlocksColorByScript.Checked += OnColorOptionChanged;
            UsedBlocksColorByScript.Unchecked += OnColorOptionChanged;
            UsedBlocksColorByPath.Checked += OnColorOptionChanged;
            UsedBlocksColorByPath.Unchecked += OnColorOptionChanged;
            UsedBlocksExcelPath.TextChanged += (_, _) =>
            {
                if (!_syncingView && !ViewModel.Busy && UsedBlocksExcelPath.Text != ViewModel.ExcelPath)
                    Controller.SetExcelPath(UsedBlocksExcelPath.Text);
            };

            UsedBlocksChooseExcel.Click += (_, _) => Controller.ChooseExcel();
            UsedBlocksAddData.Click += (_, _) => Controller.AddDataViaDialog();
            UsedBlocksRemoveData.Click += (_, _) => Controller.RemoveData(GetSelectedDataPaths());
            UsedBlocksAddScripts.Click += (_, _) => Controller.AddScriptsViaDialog();
            UsedBlocksRemoveScripts.Click += (_, _) => Controller.RemoveScripts(GetSelectedJobs());
            UsedBlocksSelectAllScripts.Click += (_, _) => Controller.SelectAllScripts();
            UsedBlocksMenuAddData.Click += (_, _) => Controller.AddDataViaDialog();
            UsedBlocksMenuRemoveData.Click += (_, _) => Controller.RemoveData(GetSelectedDataPaths());
            UsedBlocksMenuCopyDataPaths.Click += (_, _) => CopySelectedDataPaths();
            UsedBlocksMenuAddScripts.Click += (_, _) => Controller.AddScriptsViaDialog();
            UsedBlocksMenuSelectAllScripts.Click += (_, _) => Controller.SelectAllScripts();
            UsedBlocksMenuRemoveScripts.Click += (_, _) => Controller.RemoveScripts(GetSelectedJobs());
            UsedBlocksMenuCopyScriptPaths.Click += (_, _) => CopySelectedScriptPaths();

            UsedBlocksDataGrid.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Delete) { Controller.RemoveData(GetSelectedDataPaths()); e.Handled = true; }
                else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { CopySelectedDataPaths(); e.Handled = true; }
            };
            UsedBlocksJobGrid.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Delete) { Controller.RemoveScripts(GetSelectedJobs()); e.Handled = true; }
                else if (e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { Controller.SelectAllScripts(); e.Handled = true; }
                else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { CopySelectedScriptPaths(); e.Handled = true; }
            };

            UsedBlocksJobGrid.SelectionChanged += (_, _) => Controller.SyncDieEditor(GetSelectedJobs());
            UsedBlocksDieEditor.TextChanged += (_, _) =>
            {
                if (!_syncingView && !ViewModel.Busy) Controller.WriteDies(GetSelectedJobs(), UsedBlocksDieEditor.Text);
            };
            UsedBlocksDieEditor.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Return) { e.Handled = true; _ = Controller.StartAnalyzeAsync(); }
            };
            UsedBlocksChangeGrid.SelectionChanged += (_, _) => Controller.ShowChangeDetail(UsedBlocksChangeGrid.SelectedItem as UsedBlockChangeItem);
            UsedBlocksLegendGrid.SelectionChanged += (_, _) => Controller.ShowLegendDetail(UsedBlocksLegendGrid.SelectedItem as UsedBlockColorGroupItem);
            UsedBlocksShowLegend.Click += (_, _) => ViewModel.SelectedMainTab = "Legend";
            UsedBlocksCancel.Click += (_, _) => Controller.CancelCurrentTask();
            UsedBlocksAnalyze.Click += (_, _) => _ = Controller.StartAnalyzeAsync();
            UsedBlocksExport.Click += (_, _) => _ = Controller.StartExportAsync();
            UsedBlocksOpenOutput.Click += (_, _) => Controller.OpenOutput();

            HookDrop(UsedBlocksDataGrid, "dropData");
            HookDrop(UsedBlocksExcelCard, "dropExcel");
            HookDrop(UsedBlocksExcelPath, "dropExcel");
            HookDrop(UsedBlocksJobGrid, "dropJson");
        }

        private void HookDrop(FrameworkElement target, string kind)
        {
            target.AddHandler(DragDrop.DragOverEvent, new DragEventHandler(OnDragOver), true);
            target.Drop += (_, e) =>
            {
                e.Handled = true;
                if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
                    _ = Controller.StartDropAsync(kind, paths);
            };
        }

        private static void OnDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private List<string> GetSelectedDataPaths() => UsedBlocksDataGrid.SelectedItems.Cast<string>().ToList();
        private List<UsedBlockJobRow> GetSelectedJobs() => UsedBlocksJobGrid.SelectedItems.Cast<UsedBlockJobRow>().ToList();

        private void OnMainTabChecked(object sender, RoutedEventArgs e)
        {
            if (_syncingView) return;
            if (ReferenceEquals(sender, UsedBlocksTabConfig)) ViewModel.SelectedMainTab = "Config";
            else if (ReferenceEquals(sender, UsedBlocksTabChanges)) ViewModel.SelectedMainTab = "Changes";
            else if (ReferenceEquals(sender, UsedBlocksTabCases)) ViewModel.SelectedMainTab = "Cases";
            else if (ReferenceEquals(sender, UsedBlocksTabNotes)) ViewModel.SelectedMainTab = "Notes";
            else if (ReferenceEquals(sender, UsedBlocksTabLegend)) ViewModel.SelectedMainTab = "Legend";
        }

        private void OnSourceTabChecked(object sender, RoutedEventArgs e)
        {
            bool isData = UsedBlocksSourceTabData.IsChecked == true;
            UsedBlocksDataPanel.Visibility = isData ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksJsonPanel.Visibility = isData ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OnColorOptionChanged(object sender, RoutedEventArgs e)
        {
            if (_syncingView) return;
            ViewModel.SetColorOptions(UsedBlocksColorByScript.IsChecked == true, UsedBlocksColorByPath.IsChecked == true);
        }

        private void OnEditorSyncRequested()
        {
            if (_disposed) return;
            _syncingView = true;
            try { UsedBlocksDieEditor.Text = ViewModel.DieEditorText; }
            finally { _syncingView = false; }
            UsedBlocksDieEditor.IsEnabled = ViewModel.DieEditorEnabled && !ViewModel.Busy;
        }

        private void OnDataSelectionRequested(IReadOnlyList<string> paths)
        {
            if (_disposed) return;
            var set = new HashSet<string>(paths, StringComparer.Ordinal);
            UsedBlocksDataGrid.SelectedItems.Clear();
            foreach (string item in ViewModel.DataItems)
                if (set.Contains(item)) UsedBlocksDataGrid.SelectedItems.Add(item);
        }

        private void OnScriptSelectionRequested(IReadOnlyList<UsedBlockJobRow> rows)
        {
            if (_disposed) return;
            UsedBlocksJobGrid.SelectedItems.Clear();
            foreach (UsedBlockJobRow row in rows) UsedBlocksJobGrid.SelectedItems.Add(row);
            if (rows.Count > 0)
            {
                try { UsedBlocksJobGrid.ScrollIntoView(rows[rows.Count - 1]); }
                catch (InvalidOperationException) { }
            }
        }

        private void OnSelectAllScriptsRequested()
        {
            if (!_disposed) UsedBlocksJobGrid.SelectAll();
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_disposed || _syncingView) return;
            switch (e.PropertyName)
            {
                case nameof(UsedBlocksViewModel.ExcelPath):
                    _syncingView = true;
                    try { if (UsedBlocksExcelPath.Text != ViewModel.ExcelPath) UsedBlocksExcelPath.Text = ViewModel.ExcelPath; }
                    finally { _syncingView = false; }
                    SyncActionStates();
                    break;
                case nameof(UsedBlocksViewModel.KpiSource):
                case nameof(UsedBlocksViewModel.KpiTargets):
                case nameof(UsedBlocksViewModel.KpiAdded):
                case nameof(UsedBlocksViewModel.KpiExisting):
                    SyncKpis(); break;
                case nameof(UsedBlocksViewModel.DataSummary): UsedBlocksDataSummary.Text = ViewModel.DataSummary; break;
                case nameof(UsedBlocksViewModel.ChangeDetail): UsedBlocksChangeDetail.Text = ViewModel.ChangeDetail; break;
                case nameof(UsedBlocksViewModel.LegendDetail): UsedBlocksLegendDetail.Text = ViewModel.LegendDetail; break;
                case nameof(UsedBlocksViewModel.Notes): UsedBlocksNotes.Text = ViewModel.Notes; break;
                case nameof(UsedBlocksViewModel.StatusText):
                case nameof(UsedBlocksViewModel.StatusToolTip):
                    UsedBlocksStatusText.Text = ViewModel.StatusText;
                    UsedBlocksStatusText.ToolTip = ViewModel.StatusToolTip;
                    break;
                case nameof(UsedBlocksViewModel.SourceTabDataHeader):
                case nameof(UsedBlocksViewModel.SourceTabJsonHeader):
                case nameof(UsedBlocksViewModel.DataEmptyVisible):
                case nameof(UsedBlocksViewModel.JobsEmptyVisible):
                    SyncSourceHeaders(); break;
                case nameof(UsedBlocksViewModel.SelectionHint):
                case nameof(UsedBlocksViewModel.SourceHint):
                    SyncSelectionText(); break;
                case nameof(UsedBlocksViewModel.ColorKeyVisible):
                case nameof(UsedBlocksViewModel.ColorSwatchVisible):
                case nameof(UsedBlocksViewModel.ColorSwatchHex):
                case nameof(UsedBlocksViewModel.ShowLegendText):
                    SyncColorKey(); break;
                case nameof(UsedBlocksViewModel.SelectedMainTab): SyncMainTabPanels(); break;
                case nameof(UsedBlocksViewModel.Plan):
                    UsedBlocksChangeGrid.SelectedIndex = ViewModel.Changes.Count > 0 ? 0 : -1;
                    UsedBlocksLegendGrid.SelectedIndex = ViewModel.ColorGroups.Count > 0 ? 0 : -1;
                    SyncActionStates();
                    break;
                default: SyncActionStates(); break;
            }
        }

        private void SyncAllControls()
        {
            SyncKpis();
            SyncSourceHeaders();
            SyncSelectionText();
            SyncColorKey();
            SyncMainTabPanels();
            OnSourceTabChecked(this, new RoutedEventArgs());
            UsedBlocksDataSummary.Text = ViewModel.DataSummary;
            UsedBlocksChangeDetail.Text = ViewModel.ChangeDetail;
            UsedBlocksLegendDetail.Text = ViewModel.LegendDetail;
            UsedBlocksNotes.Text = ViewModel.Notes;
            UsedBlocksStatusText.Text = ViewModel.StatusText;
            UsedBlocksStatusText.ToolTip = ViewModel.StatusToolTip;
            OnEditorSyncRequested();
            SyncActionStates();
        }

        private void SyncKpis()
        {
            UsedBlocksKpiSource.Text = ViewModel.KpiSource;
            UsedBlocksKpiTargets.Text = ViewModel.KpiTargets;
            UsedBlocksKpiAdded.Text = ViewModel.KpiAdded;
            UsedBlocksKpiExisting.Text = ViewModel.KpiExisting;
        }

        private void SyncSourceHeaders()
        {
            UsedBlocksSourceTabData.Content = ViewModel.SourceTabDataHeader;
            UsedBlocksSourceTabJson.Content = ViewModel.SourceTabJsonHeader;
            UsedBlocksDataEmpty.Visibility = ViewModel.DataEmptyVisible ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksJobsEmpty.Visibility = ViewModel.JobsEmptyVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SyncSelectionText()
        {
            UsedBlocksSelectionHint.Text = ViewModel.SelectionHint;
            UsedBlocksSourceHint.Text = ViewModel.SourceHint;
            UsedBlocksSourceHint.ToolTip = string.IsNullOrEmpty(ViewModel.SourceHint) ? null : ViewModel.SourceHint;
        }

        private void SyncColorKey()
        {
            UsedBlocksColorKey.Visibility = ViewModel.ColorKeyVisible ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksColorSwatch.Visibility = ViewModel.ColorSwatchVisible ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksShowLegend.Content = ViewModel.ShowLegendText;
            if (!string.IsNullOrEmpty(ViewModel.ColorSwatchHex) &&
                new BrushConverter().ConvertFromString(ViewModel.ColorSwatchHex) is Brush brush)
            {
                if (brush.CanFreeze) brush.Freeze();
                UsedBlocksColorSwatch.Background = brush;
            }
        }

        private void SyncMainTabPanels()
        {
            string key = ViewModel.SelectedMainTab;
            UsedBlocksPanelConfig.Visibility = key == "Config" ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksPanelChanges.Visibility = key == "Changes" ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksCaseGrid.Visibility = key == "Cases" ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksNotes.Visibility = key == "Notes" ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksPanelLegend.Visibility = key == "Legend" ? Visibility.Visible : Visibility.Collapsed;
            _syncingView = true;
            try
            {
                UsedBlocksTabConfig.IsChecked = key == "Config";
                UsedBlocksTabChanges.IsChecked = key == "Changes";
                UsedBlocksTabCases.IsChecked = key == "Cases";
                UsedBlocksTabNotes.IsChecked = key == "Notes";
                UsedBlocksTabLegend.IsChecked = key == "Legend";
            }
            finally { _syncingView = false; }
        }

        private void SyncActionStates()
        {
            if (_disposed) return;
            bool inputEnabled = ViewModel.InputsEnabled;
            UsedBlocksChooseExcel.IsEnabled = inputEnabled;
            UsedBlocksAddData.IsEnabled = inputEnabled;
            UsedBlocksRemoveData.IsEnabled = inputEnabled;
            UsedBlocksColorByPath.IsEnabled = inputEnabled;
            UsedBlocksAddScripts.IsEnabled = inputEnabled;
            UsedBlocksRemoveScripts.IsEnabled = inputEnabled;
            UsedBlocksSelectAllScripts.IsEnabled = inputEnabled;
            UsedBlocksColorByScript.IsEnabled = inputEnabled;
            UsedBlocksAnalyze.IsEnabled = ViewModel.CanAnalyze;
            UsedBlocksExport.IsEnabled = ViewModel.CanExport;
            UsedBlocksOpenOutput.IsEnabled = ViewModel.CanOpenOutput;
            UsedBlocksBusyBadge.Visibility = ViewModel.BusyBadgeVisible ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksCancel.Visibility = ViewModel.CancelVisible ? Visibility.Visible : Visibility.Collapsed;
            UsedBlocksCancel.IsEnabled = ViewModel.CancelEnabled;
            UsedBlocksDieEditor.IsEnabled = ViewModel.DieEditorEnabled && !ViewModel.Busy;
            _syncingView = true;
            try
            {
                UsedBlocksColorByScript.IsChecked = ViewModel.ColorByScript;
                UsedBlocksColorByPath.IsChecked = ViewModel.ColorByPath;
            }
            finally { _syncingView = false; }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            try { ThemeResources.Attach(this); } catch (InvalidOperationException) { }
            TryHookHostWindow();
        }

        private void TryHookHostWindow()
        {
            Window? win = Window.GetWindow(this);
            if (ReferenceEquals(_hostWindow, win)) return;
            if (_hostWindow != null) _hostWindow.Closed -= OnHostWindowClosed;
            _hostWindow = win;
            if (_hostWindow != null) _hostWindow.Closed += OnHostWindowClosed;
        }

        private void OnHostWindowClosed(object? sender, EventArgs e) => Dispose();

        private static void EnsureAppResources()
        {
            try
            {
                Application? app = Application.Current;
                if (app == null || app.Dispatcher == null) return;
                Action ensure = () =>
                {
                    foreach (ResourceDictionary dict in app.Resources.MergedDictionaries)
                    {
                        if (dict.Source != null &&
                            dict.Source.OriginalString.EndsWith("Controls.xaml", StringComparison.OrdinalIgnoreCase))
                            return;
                    }
                    ThemeResources.SwapThemeSlot(app.Resources, ThemeResources.CurrentTheme);
                };
                if (app.Dispatcher.CheckAccess()) ensure();
                else app.Dispatcher.Invoke(ensure);
            }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
        }
    }
}
