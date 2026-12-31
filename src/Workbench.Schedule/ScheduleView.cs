using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Workbench.Schedule
{
    // Keep the grid and editor instances alive when only dates or colors change.
    internal sealed class ScheduleLine : INotifyPropertyChanged
    {
        public ScheduledRow Value { get; private set; }
        public int Index { get; private set; }
        public string Name { get { return Value.Row.Name; } }
        public string Note { get { return Value.Row.Note; } }
        public string Color { get { return Value.Row.Color; } }
        public int Mode { get { return (int)Value.Row.StartMode; } }
        public int Calendar { get { return (int)Value.Row.Calendar; } }
        public int Days { get { return Value.Row.Days; } }
        public bool Locked { get { return Value.Row.Locked; } }
        public bool CanChange { get { return !Locked; } }
        public string Start { get { return Value.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } }
        public string End { get { return Value.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } }
        public event PropertyChangedEventHandler PropertyChanged;
        public void Update(int index, ScheduledRow row)
        {
            Index = index;
            Value = row;
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(""));
        }
    }

    public sealed partial class ScheduleView
    {
        private readonly Grid root;
        private readonly ScheduleStore store;
        private readonly ScheduleDocument document;
        private readonly DataGrid grid;
        private readonly TextBox title;
        private readonly DatePicker start;
        private readonly CheckBox skip;
        private readonly ScheduleChart chart = new ScheduleChart();
        private readonly ObservableCollection<ScheduleLine> lines = new ObservableCollection<ScheduleLine>();
        private bool updating, preventOverwrite, expanded;
        private GridLength editorHeight, chartHeight;
        private string storageMessage;
        private SchedulePlan Plan { get { return document.Plan; } }
        private ScheduledRow[] Rows { get { return document.Rows; } }
        private const string Hint = "拖动色块调整日期，拉动两端修改工期。Shift 独立调整，Ctrl 多选，Ctrl + 滚轮缩放。";

        public ScheduleView(Grid page, string stateDir)
        {
            root = page;
            store = new ScheduleStore(stateDir);
            var initial = new SchedulePlan();
            string linkedPath = null;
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
                    try { initial = store.Read(store.Draft + ".bak"); storageMessage = "已从备份恢复，请另存副本。原文件未覆盖。"; }
                    catch (Exception) { /* Neither file will be overwritten. */ }
                }
            }
            document = new ScheduleDocument(initial, linkedPath);
            grid = Find<DataGrid>("Grid");
            grid.ItemsSource = lines;
            title = Find<TextBox>("Name");
            start = Find<DatePicker>("Start");
            skip = Find<CheckBox>("Skip");
            Find<Grid>("ChartHost").Children.Add(chart);
            ConnectEditors();
            ConnectCommands();
            Refresh(new int[0]);
            Message(storageMessage ?? Hint, preventOverwrite);
        }

        private T Find<T>(string name) where T : FrameworkElement
        {
            var element = root.FindName("Schedule" + name) as T;
            if (element == null) throw new InvalidOperationException("缺少排期控件 " + name);
            return element;
        }
        public void SetDark(bool dark) { chart.SetDark(dark); }
        private void Message(string text, bool error)
        {
            var block = Find<TextBlock>("Hint");
            block.Text = text;
            block.SetResourceReference(TextBlock.ForegroundProperty, error ? "Brush.Red" : "Brush.TextMuted");
        }

        private void Run(Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                Refresh(Selection());
                Message(ex.GetBaseException().Message, true);
            }
        }

        private void Modify(Action<SchedulePlan> edit, string message)
        {
            var next = Plan.Clone();
            edit(next);
            Apply(next, Selection(), message);
        }

        private void Apply(SchedulePlan next, int[] selected, string message, bool replacing = false, string path = null)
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
                var low = empty ? Plan.Start : Rows.Min(r => r.Start);
                var high = empty ? Plan.Start : Rows.Max(r => r.End);
                var first = low < Plan.Start ? low : Plan.Start;
                var last = high > Plan.Start ? high : Plan.Start;
                Find<TextBlock>("Summary").Text = empty ? "双击日期区域可添加项目" :
                    String.Format(CultureInfo.InvariantCulture, "预计完成  {0:yyyy-MM-dd}     ·     跨度  {1} 天", high, (last - first).Days + 1);
                Find<Button>("Undo").IsEnabled = document.CanUndo;
                Find<Button>("Redo").IsEnabled = document.CanRedo;
                foreach (var key in new [] { "CopyImage", "Png", "Excel" }) Find<Button>(key).IsEnabled = !empty && !exporting;
                var saved = Find<TextBlock>("SaveStatus");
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
            start.SelectedDateChanged += (s, e) => {
                if (updating) return;
                if (!start.SelectedDate.HasValue) { start.SelectedDate = Plan.Start; return; }
                var date = start.SelectedDate.Value.Date;
                if (Plan.Start != date) Run(() => Modify(plan => plan.Start = date, "排期起点已更新。指定日期的项目保持原日期。"));
            };
            start.DateValidationError += (s, e) => { e.ThrowException = false; Message("请填写正确的排期开始日期。", true); };
            skip.Click += (s, e) => Run(() => Modify(plan => plan.SkipWeekends = skip.IsChecked == true, "已按新规则计算工期。"));
            title.LostKeyboardFocus += (s, e) => {
                if (!updating && title.Text != Plan.Name)
                    Run(() => Modify(plan => plan.Name = title.Text.Trim(), Hint));
            };
            root.PreviewKeyDown += KeyDown;
            root.IsVisibleChanged += (s, e) => { if (!(bool)e.NewValue) CommitFocusedText(); };
            grid.SelectionChanged += (s, e) => {
                if (updating || e.OriginalSource != grid) return;
                var selected = Selection();
                chart.SetSelection(selected);
                EnableActions(selected);
            };
            grid.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((s, e) => {
                var box = e.OriginalSource as TextBox;
                if (!updating && box != null) CommitCell(box);
            }), true);
            grid.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((s, e) => {
                var combo = e.OriginalSource as ComboBox;
                if (updating || combo == null || !combo.IsLoaded || combo.SelectedIndex < 0 ||
                    !(combo.IsKeyboardFocusWithin || combo.IsDropDownOpen)) return;
                var line = combo.DataContext as ScheduleLine;
                int index = combo.SelectedIndex;
                if (line == null) return;
                if ((string)combo.Tag == "StartMode" && index != line.Mode)
                    Run(() => Modify(plan => {
                        var row = plan.Rows[line.Index];
                        row.StartMode = (StartMode)index;
                        if (row.StartMode == StartMode.Fixed) row.FixedDate = line.Value.Start;
                    }, "已更新项目开始方式。"));
                else if ((string)combo.Tag == "Calendar" && index != line.Calendar)
                    Run(() => Modify(plan => plan.Rows[line.Index].Calendar = (CalendarMode)index, "已更新周末规则。"));
            }), true);
            grid.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) => {
                var button = e.OriginalSource as ButtonBase;
                if (button == null || updating) return;
                var line = button.DataContext as ScheduleLine;
                if (line == null) return;
                if ((string)button.Tag == "Lock") ToggleLock(line.Index);
                else if ((string)button.Tag == "Color") ColorMenu(line.Index, button);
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
            var box = Keyboard.FocusedElement as TextBox;
            if (box == null || !root.IsKeyboardFocusWithin) return;
            if (box == title && title.Text != Plan.Name)
                Run(() => Modify(plan => plan.Name = title.Text.Trim(), Hint));
            else if (box.DataContext is ScheduleLine) CommitCell(box);
        }

        public void Flush() { CommitFocusedText(); }

        private void CommitCell(TextBox box)
        {
            var line = box.DataContext as ScheduleLine;
            if (line == null || !lines.Contains(line)) return;
            string text = box.Text.Trim();
            string field = box.Tag as string;
            if (field == "Name" && box.Text != line.Name)
                Run(() => Modify(plan => plan.Rows[line.Index].Name = text, Hint));
            else if (field == "Note" && box.Text != line.Note)
                Run(() => Modify(plan => plan.Rows[line.Index].Note = text, Hint));
            else if (field == "Days" && box.Text != line.Days.ToString(CultureInfo.InvariantCulture))
                Run(() => Modify(plan => {
                    int days;
                    if (!Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out days))
                        throw new FormatException("工期请填写正整数天数。");
                    plan.Rows[line.Index].Days = days;
                }, "工期和依赖项目已重新计算。"));
            else if (field == "Start" && box.Text != line.Start)
                Run(() => Modify(plan => {
                    DateTime date;
                    if (!DateTime.TryParseExact(text, new [] { "yyyy-M-d", "yyyy/M/d" }, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out date)) throw new FormatException("日期格式示例 2027-01-06。");
                    plan.Rows[line.Index].StartMode = StartMode.Fixed;
                    plan.Rows[line.Index].FixedDate = date;
                }, "已切换为指定日期，遇休息日按本行规则顺延。"));
        }

        private void KeyDown(object sender, KeyEventArgs e)
        {
            var box = e.OriginalSource as TextBox;
            if (box != null && (e.Key == Key.Enter || e.Key == Key.Escape) &&
                (box == title || box.DataContext is ScheduleLine))
            {
                if (e.Key == Key.Escape)
                {
                    if (box == title) title.Text = Plan.Name;
                    else box.GetBindingExpression(TextBox.TextProperty).UpdateTarget();
                }
                box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key == Key.S) { CommitFocusedText(); Run(() => SaveCopy(false)); e.Handled = true; }
            if (box != null && (e.Key == Key.Z && box.CanUndo || e.Key == Key.Y && box.CanRedo)) return;
            if (e.Key == Key.Z || e.Key == Key.Y) { History(e.Key == Key.Z); e.Handled = true; }
        }
    }
}
