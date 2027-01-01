using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Dppm
{
    public partial class DppmView : UserControl, IShellRefreshable, IDisposable
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private readonly IDppmEngine _engine;
        private readonly IDppmWorkbookStore _store;
        private bool _bulkUpdate;
        private bool _disposed;

        public DppmView()
            : this(null, null, null)
        {
        }

        public DppmView(WorkbenchServices services)
            : this(
                (services ?? throw new ArgumentNullException(nameof(services))).DppmEngine,
                services.DppmWorkbookStore,
                services.DppmFileDialogs)
        {
        }

        public DppmView(IDppmEngine? engine, IDppmWorkbookStore? store, IDppmFileDialogService? fileDialogs = null)
        {
            _engine = engine ?? new Workbench.Core.Dppm.DppmEngine();
            _store = store ?? new Workbench.Core.Dppm.DppmWorkbookStore();
            FileDialogs = fileDialogs ?? new DefaultDppmFileDialogService();

            EnsureAppResources();
            InitializeComponent();
            ThemeResources.Attach(this);

            ViewModel = new DppmViewModel(_engine);
            DppmGrid.ItemsSource = ViewModel.Rows;
            ViewModel.Rows.CollectionChanged += OnRowsCollectionChanged;
            ViewModel.DirtyChanged += OnViewModelDirtyChanged;

            DppmTotal.TextChanged += (_, _) => UpdateCalculator();
            DppmDefective.TextChanged += (_, _) => UpdateCalculator();
            DppmTarget.TextChanged += (_, _) =>
            {
                UpdateCalculator();
                UpdateSampling();
            };
            DppmConfidence.TextChanged += (_, _) =>
            {
                UpdateCalculator();
                UpdateSampling();
                UpdateConfidencePresets();
            };

            DppmConfidencePreset60.Click += (_, _) => SetConfidencePreset(60);
            DppmConfidencePreset90.Click += (_, _) => SetConfidencePreset(90);
            DppmConfidencePreset95.Click += (_, _) => SetConfidencePreset(95);
            DppmConfidencePreset99.Click += (_, _) => SetConfidencePreset(99);
            DppmExample.Click += (_, _) => SetExample();

            DppmLoad.Click += (_, _) => OpenWorkbook();
            DppmSave.Click += (_, _) => SaveWorkbook(false);
            DppmSaveAs.Click += (_, _) => SaveWorkbook(true);
            DppmAddToBatch.Click += (_, _) => AddToBatch();
            DppmClearAll.Click += (_, _) => ClearAllRows();

            DppmRemoveRow.Click += (_, _) =>
            {
                List<DppmBatchRow> selected = ViewModel.Rows.Where(r => r.Selected).ToList();
                if (selected.Count > 0) RemoveRows(selected);
            };

            CheckBox? selectAll = SelectAllBox;
            if (selectAll != null)
            {
                selectAll.Click += OnSelectAllClick;
            }

            DppmGrid.SelectionChanged += (_, _) => UpdateSelectionState();
            DppmGrid.AddHandler(
                ButtonBase.ClickEvent,
                new RoutedEventHandler(OnGridButtonClick),
                true);
            DppmGrid.PreviewKeyDown += OnGridPreviewKeyDown;
            DppmGrid.MouseDoubleClick += OnGridMouseDoubleClick;
            DppmGrid.CellEditEnding += OnGridCellEditEnding;

            DppmBatchConfidence.TextChanged += (_, _) => UpdateRecordConfidence();
            DppmBatchConfidence.LostKeyboardFocus += (_, _) => UpdateRecordConfidence();
            DppmBatchConfidence.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    UpdateRecordConfidence();
                    e.Handled = true;
                }
            };

            Loaded += (_, _) =>
            {
                try { ThemeResources.Attach(this); } catch (InvalidOperationException) { }
            };

            UpdateFileStatusText();
            UpdateSummaryView();
            UpdateSelectionState();
            UpdateCalculator();
            UpdateSampling();
            UpdateConfidencePresets();
        }

        public DppmViewModel ViewModel { get; }
        public ObservableCollection<DppmBatchRow> Rows => ViewModel.Rows;
        public string Path => ViewModel.Path;
        public bool Dirty => ViewModel.Dirty;
        public DppmSummaryResult? Summary => ViewModel.Summary;
        public IDppmFileDialogService FileDialogs { get; set; }
        public IDppmFileDialogService DppmFileDialogs
        {
            get => FileDialogs;
            set => FileDialogs = value ?? throw new ArgumentNullException(nameof(value));
        }

        private CheckBox? SelectAllBox
        {
            get
            {
                if (FindName("DppmSelectAll") is CheckBox byName) return byName;
                foreach (DataGridColumn column in DppmGrid.Columns)
                {
                    if (column.Header is CheckBox cb && cb.Name == "DppmSelectAll") return cb;
                }
                return null;
            }
        }

        public void ApplyTheme(WorkbenchTheme theme)
        {
            ThemeResources.ApplyGlobalTheme(theme);
            ThemeResources.SwapThemeSlot(Resources, theme);
        }

        public void RefreshPage()
        {
            UpdateFileStatusText();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ViewModel.Rows.CollectionChanged -= OnRowsCollectionChanged;
            ViewModel.DirtyChanged -= OnViewModelDirtyChanged;
            foreach (DppmBatchRow row in ViewModel.Rows)
            {
                row.PropertyChanged -= OnRowPropertyChanged;
            }
        }

        public bool CommitEdits()
        {
            try
            {
                bool cellOk = DppmGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                bool rowOk = DppmGrid.CommitEdit(DataGridEditingUnit.Row, true);
                return cellOk && rowOk;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        public void OpenWorkbook()
        {
            try
            {
                if (!CommitEdits()) throw new InvalidOperationException("请先提交当前单元格。");
                UpdateRecordConfidence();
                if (ViewModel.Dirty && !FileDialogs.ConfirmDiscard()) return;

                string? path = FileDialogs.PickOpenPath();
                if (string.IsNullOrEmpty(path)) return;
                if (!DppmViewModel.IsXlsxPath(path)) throw new InvalidOperationException("请选择扩展名为 .xlsx 的文件。");

                DppmWorkbookData book = _store.Read(path);
                decimal ratio = _engine.ParseConfidenceRatio(book.Confidence);
                List<DppmBatchRow> cloned = book.Rows.Select(r => r.Clone()).ToList();
                foreach (DppmBatchRow row in cloned)
                {
                    _engine.EvaluateRow(row, ratio);
                }

                DppmSummaryResult summary = _engine.Summarize(cloned, ratio);
                if (!string.IsNullOrEmpty(summary.Error)) throw new InvalidOperationException(summary.Error);

                _bulkUpdate = true;
                try
                {
                    ViewModel.ReplaceRows(cloned);
                }
                finally
                {
                    _bulkUpdate = false;
                }

                ViewModel.ApplyLoadedConfidence(ratio);
                DppmBatchConfidence.Text = ViewModel.ConfidenceText;
                ViewModel.SetBoundPath(book.IsOwned ? path : string.Empty, !book.IsOwned);
                UpdateFileStatusText();
                UpdateSummaryView();
                UpdateSelectionState();

                DppmFileMessage.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
                DppmFileMessage.Text = book.IsOwned
                    ? "已加载专用工作簿。"
                    : "已导入外部工作簿；保存时请选择新文件。";
            }
            catch (Exception ex)
            {
                DppmFileMessage.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Red");
                DppmFileMessage.Text = "无法加载批次记录，请检查文件：" + ex.Message;
            }
        }

        public void SaveWorkbook(bool saveAs = false)
        {
            try
            {
                if (!CommitEdits()) throw new InvalidOperationException("请先提交当前单元格。");
                UpdateRecordConfidence();
                if (ViewModel.ConfidenceError.Length > 0 || ViewModel.Summary == null || !string.IsNullOrEmpty(ViewModel.Summary.Error))
                {
                    throw new InvalidOperationException("请先修正表格下方提示中的输入。");
                }

                bool replace = ViewModel.Path.Length > 0 && !saveAs;
                string? path = replace ? ViewModel.Path : FileDialogs.PickSavePath(saveAs, ViewModel.Path);
                if (string.IsNullOrEmpty(path)) return;
                if (!DppmViewModel.IsXlsxPath(path)) throw new InvalidOperationException("请选择扩展名为 .xlsx 的文件。");

                _store.Write(path, ViewModel.Confidence ?? 0.95m, ViewModel.Rows, ViewModel.Summary, replace);
                ViewModel.SetBoundPath(path, false);
                UpdateFileStatusText();
                DppmFileMessage.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
                DppmFileMessage.Text = "已保存批次记录。";
            }
            catch (Exception ex)
            {
                DppmFileMessage.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Red");
                DppmFileMessage.Text = "无法保存批次记录：" + ex.Message;
            }
        }

        public void AddToBatch()
        {
            if (!DppmAddToBatch.IsEnabled) return;
            if (!CommitEdits())
            {
                DppmBatchError.Text = "请先提交当前表格编辑。";
                return;
            }

            UpdateRecordConfidence();
            if (ViewModel.ConfidenceError.Length > 0)
            {
                DppmBatchError.Text = "请先修正下方的全表置信水平。";
                return;
            }

            DppmBatchRow? row = ViewModel.AddCurrentBatch(DppmTotal.Text, DppmDefective.Text, DppmTarget.Text, out string error);
            if (row == null)
            {
                DppmBatchError.Text = error;
                return;
            }

            DppmGrid.SelectedItem = row;
            try { DppmGrid.ScrollIntoView(row); } catch (InvalidOperationException) { }
            UpdateFileStatusText();
            UpdateSummaryView();
            UpdateSelectionState();
            DppmBatchError.Text = string.Empty;
        }

        public void UpdateRecordConfidence()
        {
            if (_disposed) return;
            bool changed = ViewModel.UpdateRecordConfidence(DppmBatchConfidence.Text);
            if (changed)
            {
                UpdateFileStatusText();
                UpdateSummaryView();
            }
        }

        public void BeginRowEdit(DppmBatchRow? row)
        {
            if (row == null) return;
            DataGridColumn? column = DppmGrid.Columns.FirstOrDefault(c => !c.IsReadOnly);
            if (column == null) return;
            DppmGrid.SelectedItem = row;
            try { DppmGrid.ScrollIntoView(row, column); } catch (InvalidOperationException) { }
            DppmGrid.CurrentCell = new DataGridCellInfo(row, column);
            DppmGrid.BeginEdit();
        }

        public void RemoveRows(IEnumerable<DppmBatchRow>? rows)
        {
            if (rows == null) return;
            if (!CommitEdits()) return;
            List<DppmBatchRow> targets = rows.ToList();
            _bulkUpdate = true;
            try
            {
                foreach (DppmBatchRow row in targets)
                {
                    ViewModel.Rows.Remove(row);
                }
            }
            finally
            {
                _bulkUpdate = false;
            }

            ViewModel.SetDirty(true);
            UpdateFileStatusText();
            UpdateSummaryView();
            UpdateSelectionState();
        }

        private void ClearAllRows()
        {
            if (!CommitEdits()) return;
            if (ViewModel.Rows.Count == 0) return;
            if (!FileDialogs.ConfirmClearAll()) return;

            _bulkUpdate = true;
            try
            {
                ViewModel.Rows.Clear();
            }
            finally
            {
                _bulkUpdate = false;
            }

            ViewModel.SetDirty(true);
            UpdateFileStatusText();
            UpdateSummaryView();
            UpdateSelectionState();
        }

        private void SetExample()
        {
            ViewModel.FillingExample = true;
            try
            {
                DppmTotal.Text = "301566";
                DppmDefective.Text = "48";
                DppmTarget.Text = "500";
                DppmConfidence.Text = "60";
            }
            finally
            {
                ViewModel.FillingExample = false;
            }

            UpdateCalculator();
            UpdateSampling();
            UpdateConfidencePresets();
        }

        private void SetConfidencePreset(int percent)
        {
            if (percent != 60 && percent != 90 && percent != 95 && percent != 99) return;
            DppmConfidence.Text = percent.ToString(Inv);
            UpdateConfidencePresets();
        }

        private void UpdateCalculator()
        {
            if (ViewModel.FillingExample || _disposed) return;
            DppmCalculatorSnapshot snapshot = ViewModel.CalculateBatchSnapshot(
                DppmTotal.Text, DppmDefective.Text, DppmTarget.Text, DppmConfidence.Text);

            DppmEstimate.Text = snapshot.EstimateText;
            DppmIntervals.Text = snapshot.IntervalsText;
            DppmVerdicts.Text = snapshot.VerdictsText;
            DppmRateValue.Text = snapshot.RateText;
            DppmValue.Text = snapshot.DppmText;
            DppmUpperValue.Text = snapshot.UpperOneText;

            if (snapshot.RateToolTip != null) DppmRateValue.ToolTip = snapshot.RateToolTip;
            else DppmRateValue.ClearValue(FrameworkElement.ToolTipProperty);

            if (snapshot.DppmToolTip != null) DppmValue.ToolTip = snapshot.DppmToolTip;
            else DppmValue.ClearValue(FrameworkElement.ToolTipProperty);

            if (snapshot.UpperToolTip != null) DppmUpperValue.ToolTip = snapshot.UpperToolTip;
            else DppmUpperValue.ClearValue(FrameworkElement.ToolTipProperty);

            DppmUpperConfidence.Text = snapshot.UpperConfidenceText;
            DppmModelWarning.Text = snapshot.ModelWarningText;
            DppmBatchError.Text = snapshot.BatchErrorText;
            DppmVerdictPill.Tag = snapshot.PillTag;
            DppmVerdictValue.Text = snapshot.PillText;
            DppmAddToBatch.IsEnabled = snapshot.CanAddToBatch;
        }

        private void UpdateSampling()
        {
            if (ViewModel.FillingExample || _disposed) return;
            DppmSamplingSnapshot snapshot = ViewModel.CalculateSamplingSnapshot(DppmTarget.Text, DppmConfidence.Text);

            DppmSample.Text = snapshot.SampleText;
            DppmSampleError.Text = snapshot.SampleErrorText;
            DppmSampleCountValue.Text = snapshot.SampleCountText;
            DppmSampleTargetValue.Text = snapshot.SampleTargetText;
            DppmZeroPromptText.Visibility = snapshot.ShowZeroPrompt ? Visibility.Visible : Visibility.Collapsed;
            DppmSampleInfo.Text = snapshot.SampleErrorText.Length > 0 ? string.Empty : snapshot.SampleInfoText;
        }

        private void UpdateConfidencePresets()
        {
            if (ViewModel.FillingExample || _disposed) return;
            int? active = ViewModel.GetActivePreset(DppmConfidence.Text);
            SetPresetTag(DppmConfidencePreset60, active == 60);
            SetPresetTag(DppmConfidencePreset90, active == 90);
            SetPresetTag(DppmConfidencePreset95, active == 95);
            SetPresetTag(DppmConfidencePreset99, active == 99);
        }

        private static void SetPresetTag(Button button, bool active)
        {
            if (active) button.Tag = "Active";
            else button.ClearValue(FrameworkElement.TagProperty);
        }

        private void UpdateFileStatusText()
        {
            if (_disposed) return;
            DppmFile.Text = ViewModel.FileStatusText;
        }

        private void ResetSummarySegments()
        {
            DppmSummaryBatches.Text = "—";
            DppmSummaryTotal.Text = "—";
            DppmSummaryDefective.Text = "—";
            DppmSummaryRate.Text = "—";
            DppmSummaryDppm.Text = "—";
            DppmSummaryUpper.Text = "—";
            DppmSummaryPass.Text = "—";
            DppmSummaryRate.ClearValue(FrameworkElement.ToolTipProperty);
            DppmSummaryDppm.ClearValue(FrameworkElement.ToolTipProperty);
            DppmSummaryUpper.ClearValue(FrameworkElement.ToolTipProperty);
            DppmSummary.Text = "累计汇总：—";
        }

        private void UpdateSummaryView()
        {
            if (_disposed) return;
            ViewModel.RecomputeSummary();

            if (ViewModel.ConfidenceError.Length > 0)
            {
                ResetSummarySegments();
                DppmRecordMessage.Text = ViewModel.ConfidenceError;
                DppmRecordMessage.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Red");
                return;
            }

            DppmSummaryResult? summary = ViewModel.Summary;
            if (summary == null)
            {
                ResetSummarySegments();
                DppmRecordMessage.Text = string.Empty;
                return;
            }

            DppmRecordMessage.Text = summary.Error ?? string.Empty;
            DppmRecordMessage.SetResourceReference(
                TextBlock.ForegroundProperty,
                !string.IsNullOrEmpty(summary.Error) ? "Brush.Red" : "Brush.TextMuted");

            if (!string.IsNullOrEmpty(summary.Error) || ViewModel.Rows.Count == 0)
            {
                ResetSummarySegments();
                return;
            }

            string upper = summary.UpperOne.HasValue ? string.Format(Inv, "{0:N1}", summary.UpperOne.Value) : "—（超过 10¹²）";
            string rate = summary.Rate.HasValue ? string.Format(Inv, "{0:0.0000%}", summary.Rate.Value) : "—";
            string dppm = summary.Dppm.HasValue ? string.Format(Inv, "{0:N2}", summary.Dppm.Value) : "—";
            string pass = summary.PassRate.HasValue
                ? string.Format(Inv, "{0:0.0%}（{1}/{2}）", summary.PassRate.Value, summary.Passed, summary.Rated)
                : "—（无已判定批次）";

            DppmSummaryBatches.Text = string.Format(Inv, "{0:N0} 个批次", summary.Batches);
            DppmSummaryTotal.Text = string.Format(Inv, "{0:N0}", summary.Total);
            DppmSummaryDefective.Text = string.Format(Inv, "{0:N0}", summary.Defective);
            DppmSummaryRate.Text = rate;
            if (summary.Rate.HasValue) DppmSummaryRate.ToolTip = string.Format(Inv, "{0:0.####################%}", summary.Rate.Value);
            DppmSummaryDppm.Text = dppm;
            if (summary.Dppm.HasValue) DppmSummaryDppm.ToolTip = summary.Dppm.Value.ToString("R", Inv);
            DppmSummaryUpper.Text = upper;
            DppmSummaryUpper.ToolTip = summary.UpperOne.HasValue ? summary.UpperOne.Value.ToString("R", Inv) : upper;
            DppmSummaryPass.Text = pass;
            DppmSummary.Text = string.Format(
                Inv,
                "累计汇总：{0:N0} 个批次    合计 {1:N0} 件 / 不良 {2:N0} 件    累计不良率 {3}    整体 DPPM {4}    单侧上限 {5}    批次达标率 {6}",
                summary.Batches, summary.Total, summary.Defective, rate, dppm, upper, pass);

            if (summary.ModelWarning)
            {
                DppmRecordMessage.Text = "超过 1,000,000 DPPM 的上限来自泊松模型，未截断。";
            }
        }

        private void UpdateSelectionState()
        {
            if (_disposed) return;
            int selected = ViewModel.SelectedCount;
            DppmRemoveRow.IsEnabled = selected > 0;
            CheckBox? selectAll = SelectAllBox;
            if (selectAll != null)
            {
                selectAll.IsChecked = ViewModel.Rows.Count > 0 && selected == ViewModel.Rows.Count;
            }
        }

        private void OnSelectAllClick(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox box) return;
            bool allSelected = ViewModel.Rows.Count > 0 && ViewModel.SelectedCount == ViewModel.Rows.Count;
            bool target = box.IsChecked == allSelected ? !allSelected : (box.IsChecked ?? !allSelected);
            _bulkUpdate = true;
            try
            {
                ViewModel.SetSelectedAll(target);
            }
            finally
            {
                _bulkUpdate = false;
            }
            UpdateSelectionState();
        }

        private void OnViewModelDirtyChanged(bool dirty)
        {
            if (_disposed || !dirty) return;
            DppmFileMessage.Text = string.Empty;
        }

        private void OnRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null)
            {
                foreach (object item in e.OldItems)
                {
                    if (item is DppmBatchRow oldRow) oldRow.PropertyChanged -= OnRowPropertyChanged;
                }
            }
            if (e.NewItems != null)
            {
                foreach (object item in e.NewItems)
                {
                    if (item is DppmBatchRow newRow)
                    {
                        newRow.PropertyChanged -= OnRowPropertyChanged;
                        newRow.PropertyChanged += OnRowPropertyChanged;
                    }
                }
            }

            if (_bulkUpdate || _disposed) return;
            UpdateSummaryView();
            UpdateSelectionState();
        }

        private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_disposed) return;
            if (e.PropertyName == nameof(DppmBatchRow.Selected) || string.IsNullOrEmpty(e.PropertyName))
            {
                UpdateSelectionState();
            }
        }

        private void OnGridButtonClick(object sender, RoutedEventArgs e)
        {
            if (_disposed) return;
            DependencyObject? current = e.OriginalSource as DependencyObject;
            while (current != null)
            {
                if (current is CheckBox cb)
                {
                    if (!ReferenceEquals(cb, SelectAllBox))
                    {
                        UpdateSelectionState();
                    }
                    return;
                }

                if (current is Button button)
                {
                    if (button.Name == "DppmRowEdit" && button.Tag is DppmBatchRow editRow)
                    {
                        e.Handled = true;
                        BeginRowEdit(editRow);
                        return;
                    }
                    if (button.Name == "DppmRowDelete" && button.Tag is DppmBatchRow deleteRow)
                    {
                        e.Handled = true;
                        RemoveRows(new[] { deleteRow });
                        return;
                    }
                    return;
                }

                current = VisualTreeHelper.GetParent(current);
            }
        }

        private void OnGridPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F2 && TryBeginCurrentCellEdit())
            {
                e.Handled = true;
            }
        }

        private bool TryBeginCurrentCellEdit()
        {
            if (DppmGrid.IsReadOnly) return false;
            DataGridColumn? column = DppmGrid.CurrentCell.Column;
            object? item = DppmGrid.CurrentCell.Item;
            if (column == null || item == null || column.IsReadOnly) return false;
            DppmGrid.CurrentCell = new DataGridCellInfo(item, column);
            return DppmGrid.BeginEdit();
        }

        private void OnGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? current = e.OriginalSource as DependencyObject;
            while (current != null && current is not DataGridCell)
            {
                current = VisualTreeHelper.GetParent(current);
            }

            if (current is DataGridCell cell && !cell.IsReadOnly)
            {
                DppmGrid.CurrentCell = new DataGridCellInfo(cell.DataContext, cell.Column);
                if (DppmGrid.BeginEdit())
                {
                    e.Handled = true;
                }
            }
        }

        private void OnGridCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
        {
            if (e.EditAction != DataGridEditAction.Commit || _disposed) return;
            if (e.Row.Item is not DppmBatchRow row) return;
            if (e.EditingElement is not TextBox editor) return;

            BindingExpression? be = editor.GetBindingExpression(TextBox.TextProperty);
            be?.UpdateSource();
            ViewModel.EvaluateRow(row);
            ViewModel.SetDirty(true);
            UpdateFileStatusText();
            UpdateSummaryView();
        }

        private static void EnsureAppResources()
        {
            try
            {
                Application? app = Application.Current;
                if (app == null || app.Dispatcher == null || !app.Dispatcher.CheckAccess()) return;
                foreach (ResourceDictionary dict in app.Resources.MergedDictionaries)
                {
                    if (dict.Source != null &&
                        dict.Source.OriginalString.EndsWith("Controls.xaml", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
                ThemeResources.SwapThemeSlot(app.Resources, ThemeResources.CurrentTheme);
            }
            catch (InvalidOperationException)
            {
            }
            catch (ArgumentException)
            {
            }
        }
    }
}
