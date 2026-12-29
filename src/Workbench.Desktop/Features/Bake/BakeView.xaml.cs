using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Bake
{
    public partial class BakeView : UserControl, IShellRefreshable
    {
        private readonly ITaskStateCoordinator _coordinator;
        private readonly IBakeEngine _engine;
        private readonly Action<string>? _viewTodoCallback;
        private bool _initializing;

        public BakeView()
            : this(
                new Workbench.Core.Tasks.TaskStateCoordinator(
                    new Workbench.Core.Tasks.TaskStateStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wb-bake-temp"))),
                new Workbench.Core.Bake.BakeEngine(),
                null)
        {
        }

        public BakeView(WorkbenchServices services, Action<string>? viewTodoCallback = null)
            : this(
                services?.TaskCoordinator ?? throw new ArgumentNullException(nameof(services)),
                services.BakeEngine,
                viewTodoCallback)
        {
        }

        public BakeView(ITaskStateCoordinator coordinator, IBakeEngine engine, Action<string>? viewTodoCallback = null)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _viewTodoCallback = viewTodoCallback;
            ViewModel = new BakeViewModel(_coordinator, _engine);

            InitializeComponent();
            ThemeResources.Attach(this);
            RegisterName("BakeView", BakeViewButton);

            _initializing = true;
            foreach (var c in new[] { BakeFixedTemp, BakeFixedCondition })
                c.Items.Clear();
            BakeFixedTemp.Items.Add("125°C");
            BakeFixedTemp.Items.Add("100°C");
            BakeFixedTemp.Items.Add("自定义");
            foreach (string cond in _engine.GetPresets().Select(p => p.Condition).Distinct(StringComparer.Ordinal))
                BakeFixedCondition.Items.Add(cond);
            BakeFixedCondition.Items.Add("自定义时长");
            BakeFixedTemp.SelectedIndex = 0;
            BakeFixedCondition.SelectedIndex = 0;
            SelectComboText(BakeTargetUnit, "年");
            SelectComboText(BakePrevUnit, "小时");
            _initializing = false;

            foreach (TextBox box in new[]
            {
                BakeSample, BakeStageTemp, BakeEa, BakeTargetTemp, BakeTargetDuration,
                BakePrevTemp, BakePrevDuration, BakeCustomTemp, BakeHours, BakeMinutes, BakePutTime
            })
            {
                box.TextChanged += OnInputChanged;
            }

            BakePutDate.SelectedDateChanged += OnDateChanged;
            foreach (ComboBox combo in new[] { BakeTargetUnit, BakePrevUnit, BakeFixedTemp, BakeFixedCondition })
                combo.SelectionChanged += OnSelectionChanged;

            BakePrevOn.Checked += OnCheckedChanged;
            BakePrevOn.Unchecked += OnCheckedChanged;
            BakeTabStage.Checked += (_, _) => { if (!_initializing) SetMode("Stage"); };
            BakeTabFixed.Checked += (_, _) => { if (!_initializing) SetMode("Fixed"); };

            BakeNow.Click += (_, _) =>
            {
                DateTime now = DateTime.Now;
                _initializing = true;
                BakePutDate.SelectedDate = now.Date;
                BakePutTime.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
                _initializing = false;
                Recalculate();
            };

            BakeSave.Click += (_, _) => SaveBakeReminder();
            BakeNew.Click += (_, _) => LoadTask(null);
            BakeViewButton.Click += (_, _) =>
            {
                if (SavedTaskId != null) _viewTodoCallback?.Invoke(SavedTaskId);
            };

            LoadTask(null);
        }

        public BakeViewModel ViewModel { get; }
        public ITaskStateCoordinator Coordinator => _coordinator;
        public IBakeEngine Engine => _engine;
        public string? SavedTaskId { get; private set; }
        public TaskModel? LastSavedTask { get; private set; }
        public TaskBakeModel? CurrentBake { get; private set; }
        public DateTimeOffset? CurrentDue { get; private set; }
        public string? LastValidationError { get; private set; }
        public string Mode => ViewModel.Mode;
        public Button ViewTodoButton => BakeViewButton;
        public bool CanSaveReminder => BakeSave.IsEnabled;
        public string LastPreviewText => BakePreview.Text;
        public string LastLabel => ViewModel.LastLabel ?? string.Empty;

        public void RefreshPage() => Recalculate();

        private static string GetComboText(ComboBox combo)
        {
            if (combo.SelectedItem is ComboBoxItem ci) return ci.Content?.ToString() ?? string.Empty;
            if (combo.SelectedItem != null) return combo.SelectedItem.ToString() ?? string.Empty;
            return combo.Text ?? string.Empty;
        }

        private static bool SelectComboText(ComboBox combo, string text)
        {
            foreach (object item in combo.Items)
            {
                string itemText = item is ComboBoxItem ci ? (ci.Content?.ToString() ?? string.Empty) : (item?.ToString() ?? string.Empty);
                if (string.Equals(itemText, text, StringComparison.Ordinal))
                {
                    combo.SelectedItem = item;
                    return true;
                }
            }
            return false;
        }

        private void OnInputChanged(object sender, TextChangedEventArgs e)
        {
            if (!_initializing) Recalculate();
        }

        private void OnDateChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (!_initializing) Recalculate();
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initializing) Recalculate();
        }

        private void OnCheckedChanged(object sender, RoutedEventArgs e)
        {
            if (!_initializing) Recalculate();
        }

        public void SetMode(string mode)
        {
            if (mode != "Fixed") mode = "Stage";
            ViewModel.Mode = mode;
            BakeStagePanel.Visibility = mode == "Stage" ? Visibility.Visible : Visibility.Collapsed;
            BakeFixedPanel.Visibility = mode == "Fixed" ? Visibility.Visible : Visibility.Collapsed;
            _initializing = true;
            BakeTabStage.IsChecked = mode == "Stage";
            BakeTabFixed.IsChecked = mode == "Fixed";
            _initializing = false;
            Recalculate();
        }

        public bool Recalculate()
        {
            foreach (var ctrl in new Control[] { BakePrevTemp, BakePrevDuration, BakePrevUnit })
                ctrl.IsEnabled = BakePrevOn.IsChecked == true;

            string tempSel = GetComboText(BakeFixedTemp);
            string condSel = GetComboText(BakeFixedCondition);
            bool custom = condSel == "自定义时长" || tempSel == "自定义";
            BakeHours.IsEnabled = custom;
            BakeMinutes.IsEnabled = custom;
            BakeCustomTemp.IsEnabled = tempSel == "自定义";

            CurrentBake = null;
            CurrentDue = null;
            BakeSave.IsEnabled = false;
            BakeDetails.Text = string.Empty;
            BakeWarningPanel.Visibility = Visibility.Collapsed;
            BakeWarning.Text = string.Empty;
            BakePreview.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");
            string sample = (BakeSample.Text ?? string.Empty).Trim();
            BakeGuide.Text = sample.Length == 0 ? "请先在左侧填写「样品 / 批次」后保存提醒" : string.Empty;

            try
            {
                var input = new BakeCalculationInput
                {
                    Mode = ViewModel.Mode,
                    Sample = BakeSample.Text ?? string.Empty,
                    PutDate = BakePutDate.SelectedDate,
                    PutTimeText = BakePutTime.Text,
                    StageTempText = BakeStageTemp.Text,
                    EaText = BakeEa.Text,
                    TargetTempText = BakeTargetTemp.Text,
                    TargetDurationText = BakeTargetDuration.Text,
                    TargetUnit = GetComboText(BakeTargetUnit),
                    PrevOn = BakePrevOn.IsChecked == true,
                    PrevTempText = BakePrevTemp.Text,
                    PrevDurationText = BakePrevDuration.Text,
                    PrevUnit = GetComboText(BakePrevUnit),
                    FixedTempText = tempSel,
                    CustomTempText = BakeCustomTemp.Text,
                    FixedConditionText = condSel,
                    HoursText = BakeHours.Text,
                    MinutesText = BakeMinutes.Text
                };

                BakeCalculationResult result = ViewModel.Calculate(input);
                CurrentBake = result.Bake;
                CurrentDue = result.Due;
                LastValidationError = null;
                BakePreview.Text = result.PreviewText;
                BakePreview.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");
                BakeDetails.Text = result.DetailsText;
                if (result.IsOffHours)
                {
                    BakeWarning.Text = "预计取样时间在非工作时段（21:00–次日 08:30 或周末）。";
                    BakeWarningPanel.Visibility = Visibility.Visible;
                }
                BakeSave.IsEnabled = result.Bake.Sample != null && result.Bake.Sample.Length > 0;
                return true;
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidOperationException || ex is ArgumentException || ex is ArithmeticException)
            {
                string msg = FormatUserError(ex);
                LastValidationError = msg;
                ViewModel.LastError = msg;
                BakePreview.Text = msg;
                BakePreview.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Red");
                BakeSave.IsEnabled = false;
                return false;
            }
        }

        private static string FormatUserError(Exception ex)
        {
            string msg = ex.Message;
            if (ex is ArgumentException argEx && !string.IsNullOrEmpty(argEx.ParamName))
            {
                string suffix = " (Parameter '" + argEx.ParamName + "')";
                if (msg.EndsWith(suffix, StringComparison.Ordinal))
                {
                    msg = msg.Substring(0, msg.Length - suffix.Length).TrimEnd('\r', '\n');
                }
            }

            return msg;
        }

        public TaskModel? SaveBakeReminder()
        {
            if (CurrentBake == null || !CurrentDue.HasValue)
            {
                if (!Recalculate() || CurrentBake == null || !CurrentDue.HasValue) return null;
            }

            TaskBakeModel bake = CurrentBake.Clone();
            string title = "取样：" + (bake.Sample ?? string.Empty);
            TaskModel? existing = SavedTaskId != null
                ? _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, SavedTaskId, StringComparison.Ordinal))
                : null;

            TaskModel saved;
            TaskModel? backup = existing?.Clone();
            try
            {
                if (existing == null)
                {
                    saved = _coordinator.CreateTask(title, CurrentDue, TaskKind.Bake, bake: bake);
                }
                else
                {
                    existing.Title = title;
                    existing.Kind = TaskKind.Bake;
                    existing.Bake = bake;
                    existing.Due = CurrentDue.Value.ToString("o");
                    saved = _coordinator.UpdateTask(existing);
                }

                _coordinator.Save();
            }
            catch (Exception ex)
            {
                if (backup != null) _coordinator.UpdateTask(backup);
                LastValidationError = "提醒保存失败：" + FormatUserError(ex);
                return null;
            }

            LastSavedTask = saved.Clone();
            SavedTaskId = saved.Id;
            ViewModel.SavedTaskId = saved.Id;
            ViewModel.CurrentTask = saved.Clone();
            LoadTask(saved);
            BakeHeading.Text = "提醒已保存";
            return saved;
        }

        public void LoadTask(TaskModel? task)
        {
            _initializing = true;
            try
            {
                SavedTaskId = task?.Id;
                LastSavedTask = task?.Clone();
                ViewModel.CurrentTask = task?.Clone();
                ViewModel.SavedTaskId = task?.Id;

                BakeSave.Content = task != null ? "更新提醒" : "保存提醒";
                BakeHeading.Text = task != null ? "编辑已存提醒" : "预计取样";
                BakeViewButton.IsEnabled = task != null;

                TaskBakeModel? data = task?.Bake;
                JsonElement? stage = GetStageElement(data);
                BakeSample.Text = data?.Sample ?? string.Empty;

                DateTimeOffset put = DateTimeOffset.Now;
                if (data != null && DateTimeOffset.TryParse(data.PutIn, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
                    put = parsed;

                BakePutDate.SelectedDate = put.LocalDateTime.Date;
                BakePutTime.Text = put.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);

                bool isStage = data != null && (string.Equals(data.Mode, "Stage", StringComparison.OrdinalIgnoreCase) || (stage.HasValue && !string.Equals(data.Mode, "Fixed", StringComparison.OrdinalIgnoreCase)));
                BakeStageTemp.Text = isStage && data?.TempC != null
                    ? data.TempC.Value.ToString("g", CultureInfo.InvariantCulture)
                    : "125";
                BakeEa.Text = isStage
                    ? (ReadStageDouble(stage, "ea")?.ToString("g", CultureInfo.InvariantCulture) ?? (data?.Ea?.ToString("g", CultureInfo.InvariantCulture) ?? "1.0"))
                    : "1.0";

                JsonElement? targetEl = GetChildObject(stage, "target");
                JsonElement? prevEl = GetChildObject(stage, "previous");
                BakePrevOn.IsChecked = prevEl.HasValue;

                BakeTargetTemp.Text = ReadStageDouble(targetEl, "tempC")?.ToString("g", CultureInfo.InvariantCulture) ?? "40";
                BakeTargetDuration.Text = ReadStageDouble(targetEl, "duration")?.ToString("g", CultureInfo.InvariantCulture) ?? "1";
                SelectComboText(BakeTargetUnit, ReadStageString(targetEl, "unit") ?? "年");

                BakePrevTemp.Text = ReadStageDouble(prevEl, "tempC")?.ToString("g", CultureInfo.InvariantCulture) ?? "125";
                BakePrevDuration.Text = ReadStageDouble(prevEl, "duration")?.ToString("g", CultureInfo.InvariantCulture) ?? string.Empty;
                SelectComboText(BakePrevUnit, ReadStageString(prevEl, "unit") ?? "小时");

                double tc = data?.TempC ?? 125.0;
                string fixedTempText = tc == 125.0 ? "125°C" : (tc == 100.0 ? "100°C" : "自定义");
                SelectComboText(BakeFixedTemp, fixedTempText);
                BakeCustomTemp.Text = tc.ToString("g", CultureInfo.InvariantCulture);
                int mins = data?.Minutes ?? 0;
                BakeHours.Text = ((int)Math.Floor(mins / 60.0)).ToString(CultureInfo.InvariantCulture);
                BakeMinutes.Text = (mins % 60).ToString(CultureInfo.InvariantCulture);
                if (!SelectComboText(BakeFixedCondition, data?.Condition ?? string.Empty))
                    SelectComboText(BakeFixedCondition, "自定义时长");

                ViewModel.Mode = isStage || data == null ? "Stage" : "Fixed";
                BakeStagePanel.Visibility = ViewModel.Mode == "Stage" ? Visibility.Visible : Visibility.Collapsed;
                BakeFixedPanel.Visibility = ViewModel.Mode == "Fixed" ? Visibility.Visible : Visibility.Collapsed;
                BakeTabStage.IsChecked = ViewModel.Mode == "Stage";
                BakeTabFixed.IsChecked = ViewModel.Mode == "Fixed";
            }
            finally
            {
                _initializing = false;
            }

            CurrentBake = null;
            CurrentDue = null;
            Recalculate();
        }

        private static JsonElement? GetStageElement(TaskBakeModel? data)
        {
            if (data?.ExtensionData != null &&
                data.ExtensionData.TryGetValue("stage", out JsonElement el) &&
                el.ValueKind == JsonValueKind.Object)
            {
                return el;
            }
            return null;
        }

        private static JsonElement? GetChildObject(JsonElement? parent, string name)
        {
            if (parent.HasValue && parent.Value.ValueKind == JsonValueKind.Object &&
                parent.Value.TryGetProperty(name, out JsonElement child) && child.ValueKind == JsonValueKind.Object)
            {
                return child;
            }
            return null;
        }

        private static double? ReadStageDouble(JsonElement? obj, string name)
        {
            if (obj.HasValue && obj.Value.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d))
                return d;
            return null;
        }

        private static string? ReadStageString(JsonElement? obj, string name)
        {
            if (obj.HasValue && obj.Value.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
            return null;
        }
    }
}
