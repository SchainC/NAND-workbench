using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Dialogs
{
    public partial class DialogTaskWindow : Window
    {
        private static readonly Regex HmRegex = new Regex("^([01]?\\d|2[0-3]):([0-5]\\d)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private readonly TaskModel? _existing;
        private readonly ITaskStateCoordinator _coordinator;
        private readonly IEnumerable<string>? _explicitTags;
        private readonly bool _hasInitialDue;
        private readonly (DateTime? Date, TimeSpan? Time) _initialDueInput;
        private (DateTime? Date, TimeSpan? Time) _previousDueInput;
        private bool _autoSyncChoice;
        private int _priority;

        public DialogTaskWindow()
            : this(null, null, null)
        {
        }

        public DialogTaskWindow(TaskModel? existing, IEnumerable<string>? suggestedTags = null, ITaskStateCoordinator? coordinator = null)
        {
            _existing = existing?.Clone();
            _explicitTags = suggestedTags;
            _coordinator = coordinator ?? new Workbench.Core.Tasks.TaskStateCoordinator(
                new Workbench.Core.Tasks.TaskStateStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wb-task-dialog-temp")));

            bool isNew = _existing == null;
            DateTimeOffset? existingDue = isNew ? null : ParseDue(_existing!.Due);
            _hasInitialDue = isNew || existingDue.HasValue;

            InitializeComponent();
            ThemeResources.Attach(this);
            RegisterName("DialogPanel", TaskDialogPanel);

            TaskDialogHeading.Text = isNew ? "新建待办" : "编辑待办";
            TaskTitleInput.Text = isNew ? string.Empty : _existing!.Title;
            if (existingDue.HasValue)
            {
                TaskDueDate.SelectedDate = existingDue.Value.LocalDateTime.Date;
                TaskDueTime.Text = existingDue.Value.LocalDateTime.ToString("HH:mm");
            }
            else if (isNew)
            {
                TaskDueDate.SelectedDate = DateTime.Today;
                TaskDueTime.Text = "18:00";
            }
            else
            {
                TaskDueDate.SelectedDate = null;
                TaskDueTime.Text = string.Empty;
            }

            _initialDueInput = GetDueInput();
            _previousDueInput = _initialDueInput;
            TaskNotesInput.Text = isNew ? string.Empty : _existing!.Notes ?? string.Empty;
            bool bound = _existing?.Binding != null;
            TaskAutoSync.Visibility = bound ? Visibility.Visible : Visibility.Collapsed;
            TaskSyncHint.Visibility = bound ? Visibility.Visible : Visibility.Collapsed;
            if (bound && !_hasInitialDue)
            {
                TaskSyncHint.Text = "当前为临时 ETA。填写截止时间后将计入统计和提醒，需要自动同步时可重新勾选。";
            }
            _autoSyncChoice = bound && _existing!.AutoSync;
            TaskAutoSync.IsChecked = _autoSyncChoice;
            if (bound)
            {
                TaskDueDate.SelectedDateChanged += (_, _) => UpdateAutoSyncAfterDueEdit();
                TaskDueTime.TextChanged += (_, _) => UpdateAutoSyncAfterDueEdit();
                TaskAutoSync.Click += (_, _) => _autoSyncChoice = TaskAutoSync.IsChecked == true;
            }

            string initStatus = isNew
                ? TaskStatusNames.NotStarted
                : (TaskStatusNames.IsValid(_existing!.Status) ? _existing.Status : (_existing.Done ? TaskStatusNames.Done : TaskStatusNames.NotStarted));
            SetStatus(initStatus);
            SetPriority(isNew ? 0 : _existing!.Priority);

            TaskTagsInput.Text = isNew || _existing!.Tags == null ? string.Empty : string.Join(", ", _existing.Tags);
            BuildTagSuggestions();

            TaskOk.Click += (_, _) => TrySave();
            TaskCancel.Click += (_, _) => CancelDialog();
            TaskQuickToday.Click += (_, _) => ApplyQuickDue("Today");
            TaskQuickTomorrow.Click += (_, _) => ApplyQuickDue("Tomorrow");
            TaskQuickWeek.Click += (_, _) => ApplyQuickDue("Week");
            TaskStar1.Click += (_, _) => SetPriority(1);
            TaskStar2.Click += (_, _) => SetPriority(2);
            TaskStar3.Click += (_, _) => SetPriority(3);
            TaskStar4.Click += (_, _) => SetPriority(4);
            TaskStar5.Click += (_, _) => SetPriority(5);
            TaskStarClear.Click += (_, _) => SetPriority(0);

            TaskDialogHeading.MouseLeftButtonDown += (_, e) =>
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch (InvalidOperationException) { }
                }
            };
            PreviewKeyDown += OnPreviewKeyDown;
            ContentRendered += (_, _) =>
            {
                TaskTitleInput.Focus();
                TaskTitleInput.SelectAll();
            };
        }

        public Border DialogPanel => TaskDialogPanel;
        public TaskModel? SavedTask { get; private set; }
        public TaskModel? ResultTask => SavedTask;
        public TaskModel? ResultItem => SavedTask;
        public bool Confirmed { get; private set; }
        public bool DialogResultValue { get; private set; }

        public string NameText
        {
            get => TaskTitleInput.Text ?? string.Empty;
            set => TaskTitleInput.Text = value ?? string.Empty;
        }

        public string TitleText
        {
            get => NameText;
            set => NameText = value;
        }

        public string DueTimeText
        {
            get => TaskDueTime.Text ?? string.Empty;
            set => TaskDueTime.Text = value ?? string.Empty;
        }

        public DateTime? DueDateValue
        {
            get => TaskDueDate.SelectedDate;
            set => TaskDueDate.SelectedDate = value;
        }

        public string NotesText
        {
            get => TaskNotesInput.Text ?? string.Empty;
            set => TaskNotesInput.Text = value ?? string.Empty;
        }

        public string TagsText
        {
            get => TaskTagsInput.Text ?? string.Empty;
            set => TaskTagsInput.Text = value ?? string.Empty;
        }

        public int Priority => _priority;
        public int PriorityValue => _priority;
        public string SelectedStatus
        {
            get
            {
                if (TaskStatusDone.IsChecked == true) return TaskStatusNames.Done;
                if (TaskStatusInProgress.IsChecked == true) return TaskStatusNames.InProgress;
                return TaskStatusNames.NotStarted;
            }
        }

        public string ErrorText
        {
            get => TaskError.Text ?? string.Empty;
            private set => TaskError.Text = value ?? string.Empty;
        }

        public TaskModel? ShowModal(Window? owner = null)
        {
            if (owner != null && !ReferenceEquals(owner, this))
            {
                Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                Owner = null;
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            ShowDialog();
            return SavedTask;
        }

        public bool ValidateInputs()
        {
            string title = (TaskTitleInput.Text ?? string.Empty).Trim();
            if (title.Length == 0)
            {
                ErrorText = "请填写标题。";
                return false;
            }

            if (_hasInitialDue || TaskDueDate.SelectedDate.HasValue || (TaskDueTime.Text ?? string.Empty).Trim().Length > 0)
            {
                if (!TaskDueDate.SelectedDate.HasValue)
                {
                    ErrorText = "请选择日期。";
                    return false;
                }
                if (!TryParseHm(TaskDueTime.Text, out _))
                {
                    ErrorText = "时间请使用 24 小时制 HH:mm。";
                    return false;
                }
            }

            ErrorText = string.Empty;
            return true;
        }

        public bool TrySave()
        {
            if (!ValidateInputs()) return false;

            DateTime now = DateTime.Now;
            TaskModel model = _existing?.Clone() ?? new TaskModel
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = TaskKind.Manual,
                Created = now.ToString("o", CultureInfo.InvariantCulture),
                Archived = false
            };

            model.Title = TaskTitleInput.Text.Trim();
            var dueInput = GetDueInput();
            if ((_existing == null || dueInput != _initialDueInput) &&
                dueInput.Date is DateTime date && dueInput.Time is TimeSpan time)
            {
                DateTime local = DateTime.SpecifyKind(date.Add(time), DateTimeKind.Local);
                model.Due = new DateTimeOffset(local).ToString("o", CultureInfo.InvariantCulture);
                if (model.Binding is TaskBindingModel binding)
                {
                    binding.EtaKind = "final";
                    var fields = binding.ExtensionData ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    fields["eta"] = JsonSerializer.SerializeToElement(model.Due);
                    fields["provisionalEta"] = JsonSerializer.SerializeToElement<string?>(null);
                    fields["unknownStages"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
                    fields["pending"] = JsonSerializer.SerializeToElement<string?>(null);
                }
            }
            model.Notes = TaskNotesInput.Text ?? string.Empty;
            model.Tags = _coordinator.ParseTags(TaskTagsInput.Text);
            model.Priority = GetPriorityNumber();
            string status = SelectedStatus;
            model.Status = status;
            bool wasDone = model.Done;
            model.Done = status == TaskStatusNames.Done;
            model.CompletedAt = model.Done
                ? (wasDone && !string.IsNullOrWhiteSpace(_existing?.CompletedAt) ? _existing!.CompletedAt : now.ToString("o", CultureInfo.InvariantCulture))
                : null;
            model.AutoSync = TaskAutoSync.IsChecked == true;

            SavedTask = model;
            Confirmed = true;
            CompleteDialog(true);
            return true;
        }

        public void CancelDialog()
        {
            SavedTask = null;
            Confirmed = false;
            CompleteDialog(false);
        }

        public void SetStatus(string status)
        {
            TaskStatusNotStarted.IsChecked = status == TaskStatusNames.NotStarted;
            TaskStatusInProgress.IsChecked = status == TaskStatusNames.InProgress;
            TaskStatusDone.IsChecked = status == TaskStatusNames.Done;
        }

        public void SetPriority(int value)
        {
            int p = Math.Max(0, Math.Min(5, value));
            _priority = p;
            Button[] buttons = { TaskStar1, TaskStar2, TaskStar3, TaskStar4, TaskStar5 };
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i].SetResourceReference(Control.ForegroundProperty, i < p ? "Brush.Star" : "Brush.StarMuted");
            }
            TaskStarLabel.Text = p > 0 ? $"{p} / 5 星" : "未评分";
        }

        public void ApplyTagSuggestion(string tag)
        {
            string trimmed = (tag ?? string.Empty).Trim();
            if (trimmed.Length == 0) return;
            var current = _coordinator.ParseTags(TaskTagsInput.Text);
            bool exists = false;
            foreach (string item in current)
            {
                if (string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
            if (!exists)
            {
                current.Add(trimmed);
                TaskTagsInput.Text = string.Join(", ", current);
            }
        }

        public void ApplyQuickDue(string preset)
        {
            DateTimeOffset due = _coordinator.GetQuickDue(preset, DateTime.Today);
            TaskDueDate.SelectedDate = due.LocalDateTime.Date;
            TaskDueTime.Text = due.LocalDateTime.ToString("HH:mm");
        }

        private void BuildTagSuggestions()
        {
            TaskTagSuggestions.Children.Clear();
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string preset in new[] { "紧急", "重要", "机台", "客户", "实验", "复盘" })
            {
                if (seen.Add(preset)) list.Add(preset);
            }
            if (_explicitTags != null)
            {
                foreach (string? t in _explicitTags)
                {
                    string trimmed = (t ?? string.Empty).Trim();
                    if (trimmed.Length > 0 && seen.Add(trimmed)) list.Add(trimmed);
                }
            }

            Style? chipStyle = Resources["Button.TagChip"] as Style ?? FindResource("Button.TagChip") as Style;
            int count = Math.Min(12, list.Count);
            for (int i = 0; i < count; i++)
            {
                string tag = list[i];
                var chip = new Button { Content = tag, Tag = tag };
                if (chipStyle != null) chip.Style = chipStyle;
                chip.Click += (_, _) => ApplyTagSuggestion(tag);
                TaskTagSuggestions.Children.Add(chip);
            }
        }

        private int GetPriorityNumber() => _priority;

        private void CompleteDialog(bool value)
        {
            DialogResultValue = value;
            bool closedByDialogResult = false;
            try
            {
                DialogResult = value;
                closedByDialogResult = true;
            }
            catch (InvalidOperationException)
            {
            }

            if (!closedByDialogResult)
            {
                try { Close(); } catch (InvalidOperationException) { }
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CancelDialog();
                e.Handled = true;
            }
        }

        private (DateTime? Date, TimeSpan? Time) GetDueInput()
        {
            return (TaskDueDate.SelectedDate?.Date, TryParseHm(TaskDueTime.Text, out TimeSpan time) ? time : null);
        }

        private void UpdateAutoSyncAfterDueEdit()
        {
            var dueInput = GetDueInput();
            if (dueInput == _previousDueInput) return;

            _previousDueInput = dueInput;
            TaskAutoSync.IsChecked = dueInput == _initialDueInput && _autoSyncChoice;
        }

        private static bool TryParseHm(string? text, out TimeSpan result)
        {
            Match m = HmRegex.Match((text ?? string.Empty).Trim());
            if (!m.Success)
            {
                result = TimeSpan.Zero;
                return false;
            }
            result = new TimeSpan(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), 0);
            return true;
        }

        private static DateTimeOffset? ParseDue(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto)) return dto;
            return null;
        }
    }
}
