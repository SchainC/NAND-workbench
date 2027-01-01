using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Workbench.Core.Schedule;

namespace Workbench.Desktop.Features.Schedule
{
    public sealed partial class ScheduleView
    {
        private bool exporting;

        /// <summary>Optional (defaultFileName, filter, extension) -> path hook; null opens SaveFileDialog.</summary>
        public Func<string, string, string?, string?>? SaveFilePicker { get; set; }
        /// <summary>Optional hook returning (DaysOff, WorkDays), or null to cancel. Default shows modal dialog.</summary>
        public Func<SchedulePlan, (IReadOnlyList<DateTime> DaysOff, IReadOnlyList<DateTime> WorkDays)?>? CalendarOverrideProvider { get; set; }
        /// <summary>Optional (message, title) -> confirmed hook; when null non-destructive defaults apply.</summary>
        public Func<string, string, bool>? ConfirmationPrompt { get; set; }
        public Action<string, bool>? MessageNotification { get; set; }
        public Func<string?>? PasteTextProvider { get; set; }
        public Action<BitmapSource>? CopyImageHandler { get; set; }
        public bool IsExporting => exporting;
        public ContextMenu? ActiveMenu { get; private set; }
        public event Action? ExportCompleted;

        private void On(string key, Action action) => Find<Button>(key).Click += (_, _) => Run(action);

        private void ConnectCommands()
        {
            On("Add", () => Add(null));
            On("Today", () => start.SelectedDate = DateTime.Today);
            On("Calendar", EditCalendar);
            On("Paste", PasteFromText);
            On("Duplicate", Duplicate);
            On("Remove", Remove);
            On("Up", () => Reorder(-1));
            On("Down", () => Reorder(1));
            On("Undo", () => History(true));
            On("Redo", () => History(false));
            On("Example", Example);
            On("New", () => Replace(new SchedulePlan()));
            On("Templates", () => FilesMenu(true));
            On("Files", () => FilesMenu(false));
            On("Expand", () => Expand(!expanded));
            On("Locate", chart.GoToday);
            On("ZoomIn", () => chart.Zoom(1));
            On("ZoomOut", () => chart.Zoom(-1));
            On("Excel", () => Export("xlsx"));
            On("Png", () => Export("png"));
            On("CopyImage", () => Export("copy"));
        }

        private void PasteFromText()
        {
            string text = PasteTextProvider != null ? (PasteTextProvider() ?? "") : Clipboard.GetText();
            SchedulePlan next = ScheduleDocument.Paste(Plan, text);
            int first = lines.Count, count = next.Rows.Count - first;
            if (count == 0) { Message("剪贴板中没有可添加的项目。", true); return; }
            Apply(next, new[] { first }, "已添加 " + count + " 个项目。");
            if (first < lines.Count) grid.ScrollIntoView(lines[first]);
        }

        private void History(bool undo)
        {
            if (undo ? !document.CanUndo : !document.CanRedo) return;
            int[] selected = Selection();
            if (undo) document.Undo(); else document.Redo();
            Finish(selected, undo ? "已撤销上一步。" : "已重做。");
        }

        private void Expand(bool value)
        {
            if (expanded == value) return;
            expanded = value;
            RowDefinition list = root.RowDefinitions[2];
            RowDefinition graph = root.RowDefinitions[4];
            if (value) { editorHeight = list.Height; chartHeight = graph.Height; }
            list.MinHeight = value ? 0 : 123;
            list.Height = value ? new GridLength(0) : editorHeight;
            graph.Height = value ? new GridLength(1, GridUnitType.Star) : chartHeight;
            root.RowDefinitions[3].Height = new GridLength(value ? 0 : 9);
            Find<Button>("Expand").Content = value ? "收起" : "展开";
            Find<Border>("ListCard").Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Add(DateTime? date)
        {
            SchedulePlan next = Plan.Clone();
            int index = next.Rows.Count;
            ScheduleRow item = ScheduleDocument.Append(next, "项目 " + (index + 1), 1);
            if (date.HasValue)
            {
                item.StartMode = StartMode.Fixed;
                item.FixedDate = date.Value.Date;
            }
            Apply(next, new[] { index }, "填写项目名称和预计天数，按 Enter 确认。");
            FocusName(index);
        }

        private static TextBox? NameEditor(DependencyObject node)
        {
            if (node is TextBox editor && Equals(editor.Tag, "Name")) return editor;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); ++i)
            {
                TextBox? found = NameEditor(VisualTreeHelper.GetChild(node, i));
                if (found != null) return found;
            }
            return null;
        }

        private void FocusName(int index)
        {
            if (index < 0 || index >= lines.Count) return;
            Expand(false);
            SelectRows(new[] { index }, true);
            ScheduleLine target = lines[index];
            grid.ScrollIntoView(target, grid.Columns[1]);
            root.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => {
                if (!root.IsVisible || !grid.SelectedItems.Contains(target)) return;
                if (grid.ItemContainerGenerator.ContainerFromItem(target) is not DependencyObject container) return;
                TextBox? editor = NameEditor(container);
                if (editor != null) { editor.Focus(); editor.SelectAll(); }
            }));
        }

        private void Duplicate()
        {
            int[] selected = Selection();
            if (selected.Length == 0) return;
            SchedulePlan next = Plan.Clone();
            int first = selected.Last() + 1;
            foreach (int i in selected.Reverse())
            {
                ScheduleRow row = Plan.Rows[i].Clone();
                row.Id = Guid.NewGuid().ToString("N");
                row.Locked = false;
                next.Rows.Insert(first, row);
            }
            Apply(next, Enumerable.Range(first, selected.Length).ToArray(), "已复制选中项目。");
            if (first < lines.Count) grid.ScrollIntoView(lines[first]);
        }

        private void Remove()
        {
            int[] selected = Selection();
            if (selected.Length == 0) return;
            SchedulePlan next = Plan.Clone();
            foreach (int i in selected.Reverse()) next.Rows.RemoveAt(i);
            Apply(next, new[] { Math.Min(selected.First(), next.Rows.Count - 1) }, "已删除 " + selected.Length + " 项，按 Ctrl+Z 可撤销。");
        }

        private void Reorder(int step)
        {
            int index = grid.SelectedIndex;
            if (index < 0 || index + step < 0 || index + step >= lines.Count) return;
            SchedulePlan next = Plan.Clone();
            ScheduleRow row = next.Rows[index];
            next.Rows.RemoveAt(index);
            next.Rows.Insert(index + step, row);
            Apply(next, new[] { index + step }, "已按新顺序重新计算依赖日期。");
            grid.ScrollIntoView(lines[index + step]);
        }

        private void ToggleLock(int index)
        {
            bool locked = !Plan.Rows[index].Locked;
            Run(() => Modify(plan => plan.Rows[index].Locked = locked, locked ? "已固定该项时间（锁定日期），不随联动移动。" : "已解除固定（取消锁定），该项时间可随排期调整。"));
        }

        private ContextMenu Menu(FrameworkElement target, bool atPointer)
        {
            var menu = new ContextMenu { PlacementTarget = target, Placement = atPointer ? PlacementMode.MousePoint : PlacementMode.Bottom };
            menu.SetResourceReference(FrameworkElement.StyleProperty, "Menu.Base");
            return menu;
        }

        private void Item(ContextMenu menu, object header, Action? action)
        {
            var item = new MenuItem { Header = header, IsEnabled = action != null };
            item.SetResourceReference(FrameworkElement.StyleProperty, "MenuItem.Base");
            if (action != null) item.Click += (_, _) => Run(action);
            menu.Items.Add(item);
        }

        private void RowMenu(int index)
        {
            if (index < 0 || index >= lines.Count) return;
            ContextMenu menu = Menu(chart, true);
            Item(menu, "编辑项目", () => FocusName(index));
            Item(menu, "更改颜色", () => ColorMenu(index, chart));
            Item(menu, lines[index].Locked ? "解除锁定" : "锁定日期", () => ToggleLock(index));
            Item(menu, "复制选中行", Duplicate);
            Item(menu, "删除选中行", Remove);
            ActiveMenu = menu;
            menu.IsOpen = true;
        }

        private void ColorMenu(int index, FrameworkElement button)
        {
            ContextMenu menu = Menu(button, ReferenceEquals(button, chart));
            var palette = new UniformGrid { Columns = 4, Rows = 3, Margin = new Thickness(3) };
            foreach (string color in ScheduleDocument.Palette)
            {
                string chosen = color;
                var chip = new Button {
                    Width = 32, Height = 26, Margin = new Thickness(2), ToolTip = color,
                    Background = (Brush)new BrushConverter().ConvertFromString(color)!,
                    BorderThickness = new Thickness(lines[index].Color == color ? 2 : 0)
                };
                chip.Click += (_, _) => {
                    menu.IsOpen = false;
                    Run(() => Modify(plan => plan.Rows[index].Color = chosen, "已更新项目颜色。"));
                };
                palette.Children.Add(chip);
            }
            Item(menu, palette, () => { });
            ActiveMenu = menu;
            menu.IsOpen = true;
        }

        private void SaveCopy(bool template, bool forceNew = false)
        {
            if (template)
            {
                if (store.FindIdentical(Plan, true) != null)
                {
                    Message("模板列表中已有相同排期。", false);
                    return;
                }
                store.SaveCopy(Plan, true);
                Message("已保存到模板列表。", false);
                return;
            }
            if (!forceNew && !String.IsNullOrEmpty(document.CurrentPath) && File.Exists(document.CurrentPath))
            {
                store.SaveTo(Plan, document.CurrentPath);
                Message("已更新当前本地排期。", false);
                return;
            }
            if (!forceNew)
            {
                string? existing = store.FindIdentical(Plan, false);
                if (existing != null)
                {
                    document.CurrentPath = existing;
                    Message("当前排期已保存在「本地排期」。", false);
                    return;
                }
            }
            document.CurrentPath = store.SaveCopy(Plan, false);
            Message(forceNew ? "已另存为新副本，可从「本地排期」打开。" : "已保存到「本地排期」。", false);
        }

        private bool PreserveCurrentPlan()
        {
            if (lines.Count == 0) return false;
            string? currentPath = document.CurrentPath;
            if (!String.IsNullOrEmpty(currentPath) && File.Exists(currentPath))
            {
                if (store.ContentEquals(Plan, currentPath)) return false;
                store.SaveTo(Plan, currentPath);
                return true;
            }
            if (store.FindIdentical(Plan, false) != null) return false;
            store.SaveCopy(Plan, false);
            return true;
        }

        private void OpenSavedPlan(string path)
        {
            if (String.Equals(document.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
            {
                if (store.ContentEquals(Plan, path))
                {
                    Message("当前已打开该排期。", false);
                    return;
                }
                Apply(store.Read(path), Array.Empty<int>(), "已重新加载该排期。Ctrl+Z 可恢复修改。", true, path);
                Expand(false);
                return;
            }
            bool preserved = PreserveCurrentPlan();
            SchedulePlan loaded = store.Read(path);
            Apply(loaded, Array.Empty<int>(), preserved ? "已切换排期，上一份改动已保存。" : "已打开本地排期。", true, path);
            Expand(false);
        }

        private void FilesMenu(bool templates)
        {
            ContextMenu menu = Menu(Find<Button>(templates ? "Templates" : "Files"), false);
            if (templates)
            {
                Item(menu, "保存当前排期为模板", () => SaveCopy(true));
                Item(menu, "NAND 可靠性测试（示例）", Example);
            }
            else
            {
                Item(menu, "保存当前排期   Ctrl+S", () => SaveCopy(false, false));
                Item(menu, "另存为新副本", () => SaveCopy(false, true));
            }
            var list = new StackPanel();
            foreach (string filePath in store.Files(templates))
            {
                string path = filePath;
                var file = new FileInfo(path);
                bool active = !templates && String.Equals(path, document.CurrentPath, StringComparison.OrdinalIgnoreCase);
                string label = file.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "    ";
                bool readable = true;
                try { label += store.Read(path).Name; }
                catch (Exception) { label += "文件不可读"; readable = false; }
                if (active) label += "  · 当前";
                var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 1, 0, 1) };
                var remove = new Button {
                    Content = "×", Width = 26, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0),
                    ToolTip = templates ? "删除此模板" : "删除此排期", FontSize = 13
                };
                System.Windows.Automation.AutomationProperties.SetName(remove, templates ? "删除模板" : "删除本地排期");
                remove.SetResourceReference(FrameworkElement.StyleProperty, "Button.Ghost");
                DockPanel.SetDock(remove, Dock.Right);
                remove.Click += (_, e) => {
                    e.Handled = true;
                    if (ConfirmationPrompt != null &&
                        !ConfirmationPrompt(templates ? "确定删除此模板？" : "确定删除此本地排期？", templates ? "删除模板" : "删除本地排期")) return;
                    Run(() => {
                        store.Delete(path);
                        document.ClearPath(path);
                        list.Children.Remove(row);
                        if (list.Children.Count == 0) menu.IsOpen = false;
                        Message(templates ? "已删除模板。" : "已删除本地排期。", false);
                    });
                };
                var open = new Button {
                    Content = label, ToolTip = path, HorizontalContentAlignment = HorizontalAlignment.Left,
                    IsEnabled = readable, MaxWidth = 420, Margin = new Thickness(0)
                };
                open.SetResourceReference(FrameworkElement.StyleProperty, "Button.Ghost");
                if (active) open.FontWeight = FontWeights.SemiBold;
                open.Click += (_, _) => Run(() => {
                    menu.IsOpen = false;
                    if (templates) Replace(ScheduleDocument.FromTemplate(store.Read(path), Plan.Start));
                    else OpenSavedPlan(path);
                });
                row.Children.Add(remove);
                row.Children.Add(open);
                list.Children.Add(row);
            }
            if (list.Children.Count != 0)
                Item(menu, new ScrollViewer { Content = list, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, () => { });
            else if (!templates) Item(menu, "暂无已保存的排期", null);
            ActiveMenu = menu;
            menu.IsOpen = true;
        }

        private void Example() => Replace(ScheduleDocument.Example(Plan.Start));

        private void Replace(SchedulePlan next)
        {
            bool preserved = PreserveCurrentPlan();
            Apply(next, Array.Empty<int>(), preserved ? "上一份排期已保存到「本地排期」。" : Hint, true, null);
            Expand(false);
        }

        private void EditCalendar()
        {
            if (CalendarOverrideProvider != null)
            {
                var result = CalendarOverrideProvider(Plan.Clone());
                if (result == null) return;
                List<DateTime> off = result.Value.DaysOff.Select(d => d.Date).Distinct().OrderBy(d => d).ToList();
                List<DateTime> work = result.Value.WorkDays.Select(d => d.Date).Distinct().OrderBy(d => d).ToList();
                Run(() => Modify(plan => { plan.DaysOff = off; plan.WorkDays = work; }, "已应用调休日期。"));
                return;
            }

            Window? owner = Window.GetWindow(root);
            var window = new Window {
                Owner = owner, WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
                Title = "排期调休", ShowInTaskbar = false, Background = (Brush)root.FindResource("Brush.Surface"),
                Foreground = (Brush)root.FindResource("Brush.Text"), FontFamily = title.FontFamily
            };
            var panel = new StackPanel { Width = 410, Margin = new Thickness(18) };
            window.Content = panel;
            panel.Children.Add(new TextBlock {
                Text = "仅对跳过周末的项目生效。填写日期，用空格、逗号或换行分隔。\n例如 2027-01-01  2027-01-02",
                TextWrapping = TextWrapping.Wrap
            });
            var boxes = new List<TextBox>();
            foreach (List<DateTime> dates in new[] { Plan.DaysOff, Plan.WorkDays })
            {
                panel.Children.Add(new TextBlock { Text = boxes.Count == 0 ? "额外休息日" : "补班日", Margin = new Thickness(0, 12, 0, 4) });
                var box = new TextBox {
                    Style = (Style)root.FindResource("TextBox.Multiline"), Height = 75, TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Text = String.Join(" ", dates.Select(day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
                };
                panel.Children.Add(box);
                boxes.Add(box);
            }
            var error = new TextBlock { Foreground = (Brush)root.FindResource("Brush.Red"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = new Button { IsCancel = true, Content = "取消", Style = (Style)root.FindResource("Button.Base") };
            var ok = new Button { IsDefault = true, Content = "应用调休", Style = (Style)root.FindResource("Button.Primary"), Margin = new Thickness(8, 0, 0, 0) };
            ok.Click += (_, _) => {
                try
                {
                    Modify(plan => { plan.DaysOff = Dates(boxes[0].Text); plan.WorkDays = Dates(boxes[1].Text); }, "已应用调休日期。");
                    window.DialogResult = true;
                }
                catch (Exception ex) { error.Text = ex.Message; }
            };
            panel.Children.Add(error);
            panel.Children.Add(bar);
            bar.Children.Add(cancel);
            bar.Children.Add(ok);
            window.ShowDialog();
        }

        private static List<DateTime> Dates(string input)
        {
            var result = new SortedSet<DateTime>();
            foreach (string text in input.Split(new[] { ' ', ',', '，', '、', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!DateTime.TryParseExact(text, "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
                    throw new FormatException("请输入有效日期，例如 2027-01-01。");
                result.Add(parsed);
            }
            return result.ToList();
        }

        public void ExportSchedule(string kind) => Export(kind);

        private void Export(string kind)
        {
            if (exporting || Rows.Length == 0 || disposed) return;
            string? path = null;
            if (kind != "copy")
            {
                string baseName = String.IsNullOrWhiteSpace(Plan.Name) ? "项目排期" : Plan.Name.Trim();
                string fileName = String.Join("_", baseName.Split(Path.GetInvalidFileNameChars())) + "." + kind;
                string filter = kind == "xlsx" ? "Excel 工作簿 (*.xlsx)|*.xlsx" : "PNG 图片 (*.png)|*.png";
                if (SaveFilePicker != null)
                {
                    path = SaveFilePicker(fileName, filter, "." + kind);
                }
                else
                {
                    var dialog = new SaveFileDialog {
                        FileName = fileName, Filter = filter,
                        AddExtension = true, DefaultExt = "." + kind, OverwritePrompt = true
                    };
                    if (dialog.ShowDialog(Window.GetWindow(root)) != true) return;
                    path = dialog.FileName;
                }
                if (path == null) return;
                if (!String.Equals(Path.GetExtension(path), "." + kind, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("请选择扩展名为 ." + kind + " 的文件。");
            }
            SchedulePlan plan = Plan.Clone();
            ScheduledRow[] rows = Rows.ToArray();
            bool compact = Find<CheckBox>("Compact").IsChecked == true;
            var worker = new Thread(() => {
                string? error = null;
                BitmapSource? picture = null;
                try
                {
                    if (kind == "copy") picture = SchedulePngExporter.Render(plan, rows, compact);
                    else if (kind == "xlsx") ScheduleExcelExporter.SaveExcel(plan, rows, path!, compact);
                    else SchedulePngExporter.SavePng(plan, rows, path!, compact);
                }
                catch (Exception ex) { error = ex.GetBaseException().Message; }
                if (disposed || root.Dispatcher.HasShutdownStarted || root.Dispatcher.HasShutdownFinished) return;
                root.Dispatcher.BeginInvoke(new Action(() => {
                    if (disposed) return;
                    SetBusy(false);
                    if (error != null) { Message("导出失败。" + error, true); ExportCompleted?.Invoke(); return; }
                    Run(() => {
                        if (picture != null)
                        {
                            if (CopyImageHandler != null) CopyImageHandler(picture);
                            else Clipboard.SetImage(picture);
                        }
                        Message(picture == null ? "已保存到 " + path : "已复制完整甘特图，可直接粘贴。", false);
                        ExportCompleted?.Invoke();
                    });
                }));
            }) { IsBackground = true, Name = "Schedule export" };
            worker.SetApartmentState(ApartmentState.STA);
            SetBusy(true);
            Message("正在生成甘特图…", false);
            try { worker.Start(); }
            catch { SetBusy(false); throw; }
        }

        private void SetBusy(bool value)
        {
            exporting = value;
            foreach (string name in new[] { "Excel", "Png", "CopyImage" })
                Find<Button>(name).IsEnabled = !exporting && Rows.Length != 0;
        }
    }
}
