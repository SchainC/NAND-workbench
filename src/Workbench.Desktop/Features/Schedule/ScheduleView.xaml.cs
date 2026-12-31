using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Core.Schedule;
using Workbench.Desktop.Shell;
using CalendarMode = Workbench.Core.Schedule.CalendarMode;

namespace Workbench.Desktop.Features.Schedule
{
    public sealed partial class ScheduleView : UserControl, IShellRefreshable, IDisposable
    {
        private readonly Grid root;
        private readonly ScheduleStore store;
        private readonly ScheduleDocument document;
        private readonly ScheduleChart chart = new ScheduleChart();
        private readonly ObservableCollection<ScheduleLine> lines = new ObservableCollection<ScheduleLine>();
        private bool updating, preventOverwrite, expanded, disposed;
        private GridLength editorHeight, chartHeight;
        private string? storageMessage;
        private Window? hostWindow;
        private TextBox? lastFocusedBox;

        private SchedulePlan Plan => document.Plan;
        private ScheduledRow[] Rows => document.Rows;
        private TextBox title => ScheduleName;
        private DatePicker start => ScheduleStart;
        private CheckBox skip => ScheduleSkip;
        private DataGrid grid => ScheduleGrid;
        private const string Hint = "拖动色块调整日期，拉动两端修改工期。Shift 独立调整，Ctrl 多选，Ctrl + 滚轮缩放。";

        public ScheduleView(string stateDir) : this(new ScheduleStore(stateDir)) { }

        public ScheduleView(ScheduleStore store)
        {
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            var initial = new SchedulePlan();
            string? linkedPath = null;
            if (File.Exists(store.Draft))
            {
                try
                {
                    initial = store.Read(store.Draft);
                    if (initial.Rows.Count > 0) linkedPath = store.FindIdentical(initial, false);
                }
                catch (Exception ex)
                {
                    preventOverwrite = true;
                    storageMessage = "当前排期损坏，已保护原文件。请另存副本。" + ex.Message;
                    try
                    {
                        initial = store.Read(store.Draft + ".bak");
                        storageMessage = "已从备份恢复，请另存副本。原文件未覆盖。";
                    }
                    catch (Exception) { }
                }
            }
            document = new ScheduleDocument(initial, linkedPath);

            EnsureAppResources();
            ThemeResources.Attach(this);
            InitializeComponent();
            root = ScheduleRoot;
            grid.ItemsSource = lines;
            ScheduleChartHost.Children.Add(chart);

            ConnectEditors();
            ConnectCommands();
            Refresh(Array.Empty<int>());
            Message(storageMessage ?? Hint, preventOverwrite);
            SetDark(ThemeResources.CurrentTheme == WorkbenchTheme.Dark);
            Loaded += (_, _) => AttachHostWindow();
        }

        public ScheduleStore Store => store;
        public ScheduleDocument Document => document;
        public ScheduleChart Chart => chart;
        public DataGrid ScheduleGridControl => ScheduleGrid;
        public ObservableCollection<ScheduleLine> Lines => lines;
        public bool IsDisposed => disposed;

        public void SetDark(bool dark) => chart.SetDark(dark);

        public void ApplyTheme(WorkbenchTheme theme)
        {
            ThemeResources.SwapThemeSlot(Resources, theme);
            SetDark(theme == WorkbenchTheme.Dark);
        }

        public void Flush()
        {
            CommitFocusedText();
            if (lastFocusedBox != null && !ReferenceEquals(lastFocusedBox, Keyboard.FocusedElement))
                CommitBox(lastFocusedBox);
            if (disposed) return;
            try
            {
                ScheduleGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                ScheduleGrid.CommitEdit(DataGridEditingUnit.Row, true);
            }
            catch (InvalidOperationException) { }
        }

        public void RefreshPage()
        {
            if (disposed) return;
            Refresh(Selection());
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (ActiveMenu != null)
            {
                ActiveMenu.IsOpen = false;
                ActiveMenu = null;
            }
            if (hostWindow != null)
            {
                hostWindow.Closed -= OnHostWindowClosed;
                hostWindow = null;
            }
            chart.StopActiveWork();
        }

        protected override void OnVisualParentChanged(DependencyObject oldParent)
        {
            base.OnVisualParentChanged(oldParent);
            AttachHostWindow();
        }

        private void AttachHostWindow()
        {
            if (disposed) return;
            Window? win = Window.GetWindow(this);
            if (win == null) return;
            if (!ReferenceEquals(hostWindow, win))
            {
                if (hostWindow != null) hostWindow.Closed -= OnHostWindowClosed;
                hostWindow = win;
                if (hostWindow != null) hostWindow.Closed += OnHostWindowClosed;
            }
        }

        private void OnHostWindowClosed(object? sender, EventArgs e) => Dispose();

        private T Find<T>(string name) where T : FrameworkElement
        {
            return FindName("Schedule" + name) as T ?? throw new InvalidOperationException("缺少排期控件 " + name);
        }

        private void Message(string text, bool error)
        {
            TextBlock block = Find<TextBlock>("Hint");
            block.Text = text;
            block.SetResourceReference(TextBlock.ForegroundProperty, error ? "Brush.Red" : "Brush.TextMuted");
            MessageNotification?.Invoke(text, error);
        }

        private void Run(Action action)
        {
            if (disposed) return;
            try { action(); }
            catch (Exception ex)
            {
                Refresh(Selection());
                Message(ex.GetBaseException().Message, true);
            }
        }

        private void Modify(Action<SchedulePlan> edit, string message)
        {
            SchedulePlan next = Plan.Clone();
            edit(next);
            Apply(next, Selection(), message);
        }

        private void Apply(SchedulePlan next, int[] selected, string message, bool replacing = false, string? path = null)
        {
            document.Apply(next, replacing, path);
            Finish(selected, message);
        }

        private void Finish(int[] selected, string message)
        {
            if (!preventOverwrite)
            {
                try { store.SaveDraft(Plan); storageMessage = null; }
                catch (Exception ex) { storageMessage = "自动保存失败，请另存副本。" + ex.Message; }
            }
            Refresh(selected);
            Message(storageMessage ?? message, storageMessage != null);
        }

        private int[] Selection()
        {
            return grid.SelectedItems.Cast<ScheduleLine>().Select(item => item.Index).OrderBy(i => i).ToArray();
        }

        private void Refresh(int[] selected)
        {
            updating = true;
            try
            {
                title.Text = Plan.Name;
                start.SelectedDate = Plan.Start;
                skip.IsChecked = Plan.SkipWeekends;
                while (lines.Count > Rows.Length) lines.RemoveAt(lines.Count - 1);
                for (int i = 0; i < Rows.Length; i++)
                {
                    if (i < lines.Count) lines[i].Update(i, Rows[i]);
                    else
                    {
                        var line = new ScheduleLine();
                        line.Update(i, Rows[i]);
                        lines.Add(line);
                    }
                }
                bool empty = lines.Count == 0;
                Find<StackPanel>("Empty").Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                Find<TextBlock>("Count").Text = "项目明细   " + lines.Count;
                DateTime low = empty ? Plan.Start : Rows.Min(r => r.Start);
                DateTime high = empty ? Plan.Start : Rows.Max(r => r.End);
                DateTime first = low < Plan.Start ? low : Plan.Start;
                DateTime last = high > Plan.Start ? high : Plan.Start;
                Find<TextBlock>("Summary").Text = empty ? "双击日期区域可添加项目" :
                    String.Format(CultureInfo.InvariantCulture, "预计完成  {0:yyyy-MM-dd}     ·     跨度  {1} 天", high, (last - first).Days + 1);
                Find<Button>("Undo").IsEnabled = document.CanUndo;
                Find<Button>("Redo").IsEnabled = document.CanRedo;
                foreach (string key in new[] { "CopyImage", "Png", "Excel" }) Find<Button>(key).IsEnabled = !empty && !exporting;
                TextBlock saved = Find<TextBlock>("SaveStatus");
                saved.Text = storageMessage != null ? "未保存" : File.Exists(store.Draft) ? "已自动保存" : "在本机自动保存";
                saved.SetResourceReference(TextBlock.ForegroundProperty, storageMessage != null ? "Brush.Red" : "Brush.TextMuted");
                saved.ToolTip = storageMessage ?? store.Draft;
                chart.SetPlan(Plan, Rows);
                SelectRows(selected, false);
            }
            finally { updating = false; }
        }

        private void SelectRows(int[] selected, bool scroll)
        {
            bool old = updating;
            updating = true;
            try
            {
                selected = selected.Where(i => i >= 0 && i < lines.Count).Distinct().ToArray();
                if (!Selection().SequenceEqual(selected))
                {
                    grid.SelectedItems.Clear();
                    foreach (int i in selected) grid.SelectedItems.Add(lines[i]);
                }
                if (scroll && selected.Length > 0) grid.ScrollIntoView(lines[selected[0]]);
                chart.SetSelection(selected);
                EnableActions(selected);
            }
            finally { updating = old; }
        }

        private void EnableActions(int[] selected)
        {
            Find<Button>("Up").IsEnabled = selected.Length == 1 && selected[0] > 0;
            Find<Button>("Down").IsEnabled = selected.Length == 1 && selected[0] + 1 < lines.Count;
            Find<Button>("Duplicate").IsEnabled = selected.Length > 0;
            Find<Button>("Remove").IsEnabled = selected.Length > 0;
        }

        private void ConnectEditors()
        {
            start.SelectedDateChanged += (_, _) => {
                if (updating) return;
                if (!start.SelectedDate.HasValue) { start.SelectedDate = Plan.Start; return; }
                DateTime date = start.SelectedDate.Value.Date;
                if (Plan.Start != date) Run(() => Modify(plan => plan.Start = date, "排期起点已更新。指定日期的项目保持原日期。"));
            };
            start.DateValidationError += (_, e) => { e.ThrowException = false; Message("请填写正确的排期开始日期。", true); };
            skip.Click += (_, _) => Run(() => Modify(plan => plan.SkipWeekends = skip.IsChecked == true, "已按新规则计算工期。"));
            title.LostKeyboardFocus += (_, _) => {
                if (!updating && title.Text != Plan.Name)
                    Run(() => Modify(plan => plan.Name = title.Text.Trim(), Hint));
            };
            root.PreviewKeyDown += OnPreviewKeyDown;
            root.IsVisibleChanged += (_, e) => { if (!(bool)e.NewValue!) CommitFocusedText(); };
            grid.SelectionChanged += (_, e) => {
                if (updating || !ReferenceEquals(e.OriginalSource, grid)) return;
                int[] selected = Selection();
                chart.SetSelection(selected);
                EnableActions(selected);
            };
            root.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) => {
                if (e.OriginalSource is TextBox box) lastFocusedBox = box;
            }), true);
            grid.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) => {
                if (e.OriginalSource is TextBox box && !updating) CommitCell(box);
            }), true);
            grid.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) => {
                if (e.OriginalSource is not ComboBox combo) return;
                int index = combo.SelectedIndex;
                if (updating || !combo.IsLoaded || index < 0 || !(combo.IsKeyboardFocusWithin || combo.IsDropDownOpen)) return;
                if (combo.DataContext is not ScheduleLine line) return;
                if (Equals(combo.Tag, "StartMode") && index != line.Mode)
                    Run(() => Modify(plan => {
                        ScheduleRow row = plan.Rows[line.Index];
                        row.StartMode = (StartMode)index;
                        if (row.StartMode == StartMode.Fixed) row.FixedDate = line.Value.Start;
                    }, "已更新项目开始方式。"));
                else if (Equals(combo.Tag, "Calendar") && index != line.Calendar)
                    Run(() => Modify(plan => plan.Rows[line.Index].Calendar = (CalendarMode)index, "已更新周末规则。"));
            }), true);
            grid.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) => {
                if (e.OriginalSource is not ButtonBase button || updating) return;
                if (button.DataContext is not ScheduleLine line) return;
                if (Equals(button.Tag, "Lock")) ToggleLock(line.Index);
                else if (Equals(button.Tag, "Color")) ColorMenu(line.Index, button);
            }), true);

            chart.SelectionEdited += selected => SelectRows(selected, true);
            chart.StatusMessage += text => Message(String.IsNullOrEmpty(text) ? Hint : text, false);
            chart.AddRequested += date => Run(() => Add(date));
            chart.EditRequested += FocusName;
            chart.ContextRequested += RowMenu;
            chart.LockToggleRequested += index => ToggleLock(index);
            chart.PlanEdited += next => Run(() => {
                int detached = next.Rows.Where((r, i) => r.StartMode == StartMode.Fixed && Plan.Rows[i].StartMode != StartMode.Fixed).Count();
                bool daysChanged = next.Rows.Where((r, i) => r.Days != Plan.Rows[i].Days).Any();
                Apply(next, Selection(), detached > 0 ? "已调整日期，" + detached + " 项改为指定日期。Ctrl+Z 可撤销。"
                    : (daysChanged ? "已调整工期。Ctrl+Z 可撤销。" : "已调整日期。Ctrl+Z 可撤销。"));
            });
        }

        private void CommitFocusedText()
        {
            if (disposed || Keyboard.FocusedElement is not TextBox box) return;
            if (!ReferenceEquals(box, title) && !box.IsDescendantOf(root)) return;
            CommitBox(box);
        }

        private void CommitBox(TextBox box)
        {
            if (ReferenceEquals(box, title))
            {
                if (title.Text != Plan.Name) Run(() => Modify(plan => plan.Name = title.Text.Trim(), Hint));
            }
            else CommitCell(box);
        }

        private void CommitCell(TextBox box)
        {
            if (box.DataContext is not ScheduleLine line || !lines.Contains(line)) return;
            string text = box.Text.Trim();
            string? field = box.Tag as string;
            if (field == "Name" && box.Text != line.Name)
                Run(() => Modify(plan => plan.Rows[line.Index].Name = text, Hint));
            else if (field == "Note" && box.Text != line.Note)
                Run(() => Modify(plan => plan.Rows[line.Index].Note = text, Hint));
            else if (field == "Days" && box.Text != line.Days.ToString(CultureInfo.InvariantCulture))
                Run(() => Modify(plan => {
                    if (!Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int days))
                        throw new FormatException("工期请填写正整数天数。");
                    plan.Rows[line.Index].Days = days;
                }, "工期和依赖项目已重新计算。"));
            else if (field == "Start" && box.Text != line.Start)
                Run(() => Modify(plan => {
                    if (!DateTime.TryParseExact(text, new[] { "yyyy-M-d", "yyyy/M/d" }, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out DateTime date)) throw new FormatException("日期格式示例 2027-01-06。");
                    plan.Rows[line.Index].StartMode = StartMode.Fixed;
                    plan.Rows[line.Index].FixedDate = date;
                }, "已切换为指定日期，遇休息日按本行规则顺延。"));
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            TextBox? box = e.OriginalSource as TextBox;
            if (box != null && (e.Key == Key.Enter || e.Key == Key.Escape) && (ReferenceEquals(box, title) || box.DataContext is ScheduleLine))
            {
                if (e.Key == Key.Escape)
                {
                    if (ReferenceEquals(box, title)) title.Text = Plan.Name;
                    else box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                }
                box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                e.Handled = true;
                return;
            }
            if (HandleShortcut(e.Key, Keyboard.Modifiers, box)) e.Handled = true;
        }

        private bool HandleShortcut(Key key, ModifierKeys modifiers, TextBox? box)
        {
            if (modifiers != ModifierKeys.Control) return false;
            if (key == Key.S) { CommitFocusedText(); Run(() => SaveCopy(false)); return true; }
            if (box != null && ((key == Key.Z && box.CanUndo) || (key == Key.Y && box.CanRedo))) return false;
            if (key == Key.Z || key == Key.Y) { History(key == Key.Z); return true; }
            return false;
        }

        private static void EnsureAppResources()
        {
            try
            {
                Application? app = Application.Current;
                if (app == null || app.Dispatcher == null || !app.Dispatcher.CheckAccess()) return;
                foreach (ResourceDictionary dict in app.Resources.MergedDictionaries)
                {
                    if (dict.Source != null && dict.Source.OriginalString.EndsWith("Controls.xaml", StringComparison.OrdinalIgnoreCase))
                        return;
                }
                ThemeResources.SwapThemeSlot(app.Resources, ThemeResources.CurrentTheme);
            }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
        }
    }
}
