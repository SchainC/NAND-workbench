using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Shell
{
    // Replaced by real Core DI in M2.3
    public class DefaultTaskStateCoordinator : ITaskStateCoordinator
    {
        private readonly string? _stateDir;
        private readonly HashSet<string> _sessionCompletedIds = new HashSet<string>(StringComparer.Ordinal);
        private DateTime _lastTickLocalDate;
        private DateTime _lastTickUtc;
        private string _lastNandOverdueSignature = string.Empty;
        private bool _tickInitialized;
        private string _nandOverdueSignature = string.Empty;

        public DefaultTaskStateCoordinator()
            : this(null)
        {
        }

        public DefaultTaskStateCoordinator(string? stateDir)
        {
            _stateDir = string.IsNullOrWhiteSpace(stateDir) ? null : Path.GetFullPath(stateDir);
            State = new WorkbenchStateModel();
        }

        public WorkbenchStateModel State { get; private set; }
        public bool RecoveryRequired { get; private set; }
        public bool RecoveredFromBackup { get; private set; }
        public string RecoveryNotice { get; private set; } = string.Empty;
        public IReadOnlySet<string> SessionCompletedIds => _sessionCompletedIds;
        public DateTime? NextDueBoundaryUtc { get; private set; }
        public string NandOverdueSignature => _nandOverdueSignature;
        public int SaveCount { get; private set; }

        private string StateFilePath => Path.Combine(_stateDir ?? string.Empty, "state.json");

        public StateLoadResult Load()
        {
            if (_stateDir != null && File.Exists(StateFilePath))
            {
                try
                {
                    string json = File.ReadAllText(StateFilePath, System.Text.Encoding.UTF8);
                    WorkbenchStateModel? loaded = JsonSerializer.Deserialize<WorkbenchStateModel>(json);
                    if (loaded != null)
                    {
                        State = loaded;
                        State.Settings ??= new WorkbenchSettingsModel();
                        State.Tasks ??= new List<TaskModel>();
                        State.Shown ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        State.SyncMessages ??= new List<string>();
                    }
                }
                catch (Exception ex)
                {
                    RecoveryNotice = ex.Message;
                }
            }

            return new StateLoadResult
            {
                State = State,
                RecoveredFromBackup = RecoveredFromBackup,
                RecoveryRequired = RecoveryRequired,
                RecoveryNotice = RecoveryNotice,
                SourcePath = _stateDir == null ? null : StateFilePath
            };
        }

        public void Save()
        {
            SaveCount++;
            State.LastUpdated = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (_stateDir == null) return;

            Directory.CreateDirectory(_stateDir);
            string json = JsonSerializer.Serialize(State, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(StateFilePath, json, new System.Text.UTF8Encoding(false));
        }

        public TaskModel CreateTask(
            string title,
            DateTimeOffset? due = null,
            string kind = TaskKind.Manual,
            string notes = "",
            TaskBindingModel? binding = null,
            TaskBakeModel? bake = null,
            bool autoSync = false,
            DateTimeOffset? now = null,
            string status = TaskStatusNames.NotStarted,
            int priority = 0,
            IEnumerable<string>? tags = null)
        {
            DateTimeOffset timestamp = now ?? DateTimeOffset.Now;
            if (!TaskStatusNames.IsValid(status)) status = TaskStatusNames.NotStarted;
            bool done = status == TaskStatusNames.Done;
            int p = Math.Max(0, Math.Min(5, priority));

            return new TaskModel
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = (title ?? string.Empty).Trim(),
                Due = due?.ToString("o"),
                Kind = string.IsNullOrWhiteSpace(kind) ? TaskKind.Manual : kind,
                Notes = notes ?? string.Empty,
                Done = done,
                CompletedAt = done ? timestamp.ToString("o") : null,
                Archived = false,
                Created = timestamp.ToString("o"),
                Binding = binding?.Clone(),
                Bake = bake?.Clone(),
                AutoSync = autoSync,
                Status = status,
                Priority = p,
                Tags = tags != null ? ParseTags(string.Join(",", tags)) : new List<string>()
            };
        }

        public TaskModel AddTask(TaskModel task, DateTimeOffset? now = null)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            DateTimeOffset timestamp = now ?? DateTimeOffset.Now;
            TaskModel stored = task.Clone();
            if (string.IsNullOrWhiteSpace(stored.Id) || State.Tasks.Any(t => string.Equals(t.Id, stored.Id, StringComparison.Ordinal)))
            {
                stored.Id = Guid.NewGuid().ToString("N");
            }
            if (string.IsNullOrEmpty(stored.Created)) stored.Created = timestamp.ToString("o");
            stored.Tags = ParseTags(stored.Tags == null ? null : string.Join(",", stored.Tags));
            stored.Priority = Math.Max(0, Math.Min(5, stored.Priority));
            if (!TaskStatusNames.IsValid(stored.Status))
            {
                stored.Status = stored.Done ? TaskStatusNames.Done : TaskStatusNames.NotStarted;
            }
            stored.Done = stored.Status == TaskStatusNames.Done || stored.Done;
            State.Tasks.Add(stored);
            return stored;
        }

        public TaskModel UpdateTask(TaskModel task, DateTimeOffset? now = null)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            TaskModel copy = task.Clone();
            int index = State.Tasks.FindIndex(t => string.Equals(t.Id, copy.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                State.Tasks[index] = copy;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(copy.Id)) copy.Id = Guid.NewGuid().ToString("N");
                State.Tasks.Add(copy);
            }
            return copy;
        }

        public bool SetTaskStatus(string taskId, string status, DateTimeOffset? now = null)
        {
            if (!TaskStatusNames.IsValid(status)) return false;
            TaskModel? task = FindTask(taskId);
            if (task == null) return false;

            DateTimeOffset timestamp = now ?? DateTimeOffset.Now;
            bool wasDone = task.Done;
            task.Status = status;
            task.Done = status == TaskStatusNames.Done;
            if (task.Done)
            {
                if (!wasDone || string.IsNullOrWhiteSpace(task.CompletedAt))
                {
                    task.CompletedAt = timestamp.ToString("o");
                }
                _sessionCompletedIds.Add(task.Id);
            }
            else
            {
                task.CompletedAt = null;
                _sessionCompletedIds.Remove(task.Id);
            }
            return true;
        }

        public int ArchiveTasks(IEnumerable<string> taskIds, bool archived, DateTimeOffset? now = null)
        {
            if (taskIds == null) return 0;
            var ids = new HashSet<string>(taskIds, StringComparer.Ordinal);
            DateTimeOffset timestamp = now ?? DateTimeOffset.Now;
            int changed = 0;
            foreach (TaskModel task in State.Tasks)
            {
                if (!ids.Contains(task.Id)) continue;
                bool current = task.Archived == true;
                if (current == archived) continue;
                task.Archived = archived;
                task.ArchivedAt = archived ? timestamp.ToString("o") : null;
                changed++;
            }
            return changed;
        }

        public int DeleteTasks(IEnumerable<string> taskIds)
        {
            if (taskIds == null) return 0;
            var ids = new HashSet<string>(taskIds, StringComparer.Ordinal);
            int removed = State.Tasks.RemoveAll(t => ids.Contains(t.Id));
            foreach (string id in ids) _sessionCompletedIds.Remove(id);
            return removed;
        }

        public TaskViewsSnapshot ComputeViews(DateTimeOffset now)
        {
            DateTime todayDate = now.LocalDateTime.Date;
            DateTime weekStart = GetWeekStart(now).LocalDateTime.Date;
            DateTime weekEnd = weekStart.AddDays(7);

            var today = new List<TaskModel>();
            var week = new List<TaskModel>();
            var overdue = new List<TaskModel>();
            var active = new List<TaskModel>();
            var all = new List<TaskModel>();
            var archived = new List<TaskModel>();
            int todayCount = 0;

            foreach (TaskModel t in State.Tasks)
            {
                if (t == null) continue;
                if (t.Archived == true)
                {
                    archived.Add(t);
                    continue;
                }
                if (t.Done) continue;

                all.Add(t);
                active.Add(t);
                DateTimeOffset? due = ParseDue(t.Due);
                if (!due.HasValue || IsProvisional(t)) continue;

                if (due.Value <= now)
                {
                    overdue.Add(t);
                    if (due.Value.LocalDateTime.Date >= weekStart && due.Value < weekEnd)
                    {
                        week.Add(t);
                    }
                }
                else if (due.Value.LocalDateTime.Date == todayDate)
                {
                    today.Add(t);
                    week.Add(t);
                    todayCount++;
                }
                else if (due.Value < weekEnd)
                {
                    week.Add(t);
                }
            }

            return new TaskViewsSnapshot
            {
                Today = SortTasks(today, TaskSortMode.DueAsc, now),
                Week = SortTasks(week, TaskSortMode.DueAsc, now),
                Overdue = SortTasks(overdue, TaskSortMode.DueAsc, now),
                All = all,
                Active = SortTasks(active, TaskSortMode.DueAsc, now),
                Archived = archived,
                TodayCount = todayCount,
                WeekCount = week.Count,
                OverdueCount = overdue.Count,
                ActiveCount = active.Count
            };
        }

        public List<TaskModel> QueryTasks(TaskFilterQuery query, DateTimeOffset now)
        {
            query ??= new TaskFilterQuery();
            IEnumerable<TaskModel> baseSet = query.ShowArchived
                ? State.Tasks.Where(t => t.Archived == true)
                : State.Tasks.Where(t => t.Archived != true);

            if (!query.ShowArchived && query.Bucket != TaskFilterBucket.All)
            {
                TaskViewsSnapshot views = ComputeViews(now);
                IEnumerable<TaskModel> bucketSet = query.Bucket switch
                {
                    TaskFilterBucket.Today => views.Today,
                    TaskFilterBucket.Week => views.Week,
                    TaskFilterBucket.Overdue => views.Overdue,
                    _ => views.Active
                };
                baseSet = bucketSet;
            }

            if (!string.IsNullOrWhiteSpace(query.StatusFilter) && !string.Equals(query.StatusFilter, "All", StringComparison.OrdinalIgnoreCase))
            {
                string wantedStatus = query.StatusFilter!;
                baseSet = baseSet.Where(t => string.Equals(GetEffectiveStatusCode(t), wantedStatus, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(query.TagFilter))
            {
                string wantedTag = query.TagFilter!.Trim();
                baseSet = baseSet.Where(t => t.Tags != null && t.Tags.Any(tag => string.Equals(tag, wantedTag, StringComparison.OrdinalIgnoreCase)));
            }

            if (!string.IsNullOrWhiteSpace(query.SearchText))
            {
                string term = query.SearchText.Trim();
                baseSet = baseSet.Where(t =>
                    (t.Title ?? string.Empty).IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (t.Notes ?? string.Empty).IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (t.Tags != null && t.Tags.Any(tag => tag.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)));
            }

            return SortTasks(baseSet, query.SortMode, now);
        }

        public List<TaskRowItem> BuildOverviewTestRows(TaskSortMode sortMode, DateTimeOffset now)
        {
            var result = new List<TaskRowItem>();
            foreach (TaskModel t in SortTasks(State.Tasks.Where(t => t != null && t.Archived != true && !t.Done), sortMode, now))
            {
                if (IsTestTask(t)) result.Add(ToRow(t, now, showArchived: false));
            }
            foreach (TaskModel t in DoneToday(sortMode, now))
            {
                if (IsTestTask(t)) result.Add(ToRow(t, now, showArchived: false));
            }
            return result;
        }

        public List<TaskRowItem> BuildOverviewPersonalRows(TaskSortMode sortMode, DateTimeOffset now)
        {
            var result = new List<TaskRowItem>();
            foreach (TaskModel t in SortTasks(State.Tasks.Where(t => t != null && t.Archived != true && !t.Done), sortMode, now))
            {
                if (!IsTestTask(t)) result.Add(ToRow(t, now, showArchived: false));
            }
            foreach (TaskModel t in DoneToday(sortMode, now))
            {
                if (!IsTestTask(t)) result.Add(ToRow(t, now, showArchived: false));
            }
            return result;
        }

        public List<TaskRowItem> BuildTodoRows(TaskFilterQuery query, DateTimeOffset now)
        {
            query ??= new TaskFilterQuery();
            return QueryTasks(query, now).Select(t => ToRow(t, now, query.ShowArchived)).ToList();
        }

        public List<string> GetAllTags(bool includeArchived = false)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TaskModel t in State.Tasks)
            {
                if (t == null || (!includeArchived && t.Archived == true) || t.Tags == null) continue;
                foreach (string tag in t.Tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag)) set.Add(tag.Trim());
                }
            }
            return set.OrderBy(s => s, StringComparer.Ordinal).ToList();
        }

        public string? RegisterNandCompletion(string taskId, string status, string lastEventTime, DateTimeOffset? now = null)
        {
            TaskModel? task = FindTask(taskId);
            if (task == null) return "未找到任务：" + taskId;
            if (TaskStatusNames.IsValid(status))
            {
                SetTaskStatus(taskId, status, now);
            }
            return null;
        }

        public List<TaskModel> GetDueReminders(DateTimeOffset now)
        {
            return State.Tasks
                .Where(t => t != null && !t.Done && t.Archived != true && !IsProvisional(t) && ParseDue(t.Due) is DateTimeOffset due && due <= now)
                .Where(t => !State.Shown.ContainsKey(GetReminderKey(t)))
                .OrderBy(t => ParseDue(t.Due) ?? DateTimeOffset.MaxValue)
                .ToList();
        }

        public void RegisterShownReminders(IEnumerable<TaskModel> tasks, DateTimeOffset now)
        {
            if (tasks == null) return;
            foreach (TaskModel t in tasks)
            {
                if (t != null) State.Shown[GetReminderKey(t)] = now.ToString("o");
            }
        }

        public TaskTickResult EvaluateTimeTick(DateTimeOffset now)
        {
            DateTime localDate = now.LocalDateTime.Date;
            DateTime utcNow = now.UtcDateTime;
            bool rolledOver = _tickInitialized && _lastTickLocalDate != localDate;

            var futureDues = new List<DateTime>();
            foreach (TaskModel t in State.Tasks)
            {
                if (t == null || t.Done || t.Archived == true || IsProvisional(t)) continue;
                DateTimeOffset? due = ParseDue(t.Due);
                if (!due.HasValue) continue;
                if (due.Value > now) futureDues.Add(due.Value.UtcDateTime);
            }
            futureDues.Sort();

            DateTime? nextBoundary = futureDues.Count > 0 ? futureDues[0] : (DateTime?)null;
            bool boundaryCrossed = false;
            if (_tickInitialized)
            {
                if (NextDueBoundaryUtc.HasValue && NextDueBoundaryUtc.Value <= utcNow)
                {
                    boundaryCrossed = true;
                }
                else
                {
                    foreach (DateTime d in futureDues)
                    {
                        if (d > _lastTickUtc && d <= utcNow) { boundaryCrossed = true; break; }
                    }
                }
            }

            string sig = ComputeNandOverdueSignature(now);
            bool nandChanged = _tickInitialized && !string.Equals(sig, _lastNandOverdueSignature, StringComparison.Ordinal);

            List<TaskModel> reminders = GetDueReminders(now);
            NextDueBoundaryUtc = nextBoundary;
            _nandOverdueSignature = sig;
            _lastNandOverdueSignature = sig;
            _lastTickLocalDate = localDate;
            _lastTickUtc = utcNow;
            _tickInitialized = true;

            return new TaskTickResult
            {
                DateRolledOver = rolledOver,
                DueBoundaryCrossed = boundaryCrossed,
                NandOverdueChanged = nandChanged,
                DueReminders = reminders,
                NextDueBoundaryUtc = nextBoundary
            };
        }

        public List<string> NormalizeLogRoots(IEnumerable<string>? roots)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (roots == null) return result;
            foreach (string? raw in roots)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string value = raw.Trim().Trim('"').Replace('/', '\\');
                if (value.Length == 0) continue;
                try { value = Path.GetFullPath(value); } catch { }
                if (!(value.Length == 3 && value[1] == ':')) value = value.TrimEnd('\\');
                if (value.Length > 0 && seen.Add(value)) result.Add(value);
            }
            return result;
        }

        public List<string> ParseTags(string? text)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            string[] parts = text.Split(new[] { ',', '，', ';', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in parts)
            {
                string trimmed = part.Trim();
                if (trimmed.Length > 0 && seen.Add(trimmed)) result.Add(trimmed);
            }
            return result;
        }

        public string FormatStars(int priority)
        {
            int p = Math.Max(0, Math.Min(5, priority));
            return p == 0 ? "—" : new string('★', p) + new string('☆', 5 - p);
        }

        public DateTimeOffset GetQuickDue(string preset, DateTime localDay)
        {
            DateTime date = localDay.Date;
            if (string.Equals(preset, "Tomorrow", StringComparison.OrdinalIgnoreCase) || preset == "明日" || preset == "明天")
            {
                date = date.AddDays(1);
            }
            else if (string.Equals(preset, "Week", StringComparison.OrdinalIgnoreCase) || preset == "本周")
            {
                date = date.AddDays(6 - (((int)date.DayOfWeek + 6) % 7));
            }
            DateTime dt = DateTime.SpecifyKind(date.AddHours(18), DateTimeKind.Local);
            return new DateTimeOffset(dt);
        }

        public TaskRowItem ToRow(TaskModel t, DateTimeOffset now, bool showArchived)
        {
            string statusCode;
            string statusText;
            DateTimeOffset? due = ParseDue(t.Due);
            if (t.Kind == TaskKind.NandEta && !t.Done && t.Archived != true && due.HasValue && due.Value <= now)
            {
                statusCode = "Overdue";
                statusText = "逾期";
            }
            else
            {
                statusCode = GetEffectiveStatusCode(t);
                statusText = TaskStatusNames.GetLabel(statusCode);
            }

            int p = Math.Max(0, Math.Min(5, t.Priority));
            string tagText = t.Tags == null || t.Tags.Count == 0 ? string.Empty : string.Join(" · ", t.Tags);
            bool hasNotes = !string.IsNullOrWhiteSpace(t.Notes);

            string dueBucket;
            string dueState;
            if (showArchived || t.Archived == true)
            {
                dueBucket = "Archived";
                dueState = due.HasValue ? "已归档 · " + due.Value.LocalDateTime.ToString("MM-dd HH:mm") : "已归档";
            }
            else if (t.Done)
            {
                dueBucket = "Done";
                dueState = due.HasValue ? "已完成 · " + due.Value.LocalDateTime.ToString("MM-dd HH:mm") : "已完成";
            }
            else if (due.HasValue && due.Value <= now)
            {
                dueBucket = "Overdue";
                dueState = "逾期 · " + due.Value.LocalDateTime.ToString("MM-dd HH:mm");
            }
            else if (due.HasValue && due.Value.LocalDateTime.Date == now.LocalDateTime.Date)
            {
                dueBucket = "Today";
                dueState = "今日 " + due.Value.LocalDateTime.ToString("HH:mm");
            }
            else if (!due.HasValue || IsProvisional(t))
            {
                dueBucket = "Provisional";
                dueState = "待数据补齐";
            }
            else
            {
                dueBucket = "Normal";
                dueState = due.Value.LocalDateTime.ToString("MM-dd HH:mm");
            }

            return new TaskRowItem
            {
                Id = t.Id,
                Done = t.Done,
                IsDone = t.Done,
                Kind = t.Kind == TaskKind.Bake ? "Bake" : (t.Kind == TaskKind.NandEta ? "NAND" : "个人"),
                Title = t.Title,
                WorkStatusCode = statusCode,
                WorkStatusText = statusText,
                HasPriority = p > 0,
                Stars = FormatStars(p),
                StarToolTip = p > 0 ? $"重要及紧急性：{p} / 5 星" : "未评分",
                TagText = tagText,
                DueBucket = dueBucket,
                Due = dueState,
                DueState = dueState,
                Sync = t.AutoSync ? "自动同步" : string.Empty,
                SyncToolTip = t.LastAutoUpdate ?? string.Empty,
                SourceSync = string.IsNullOrWhiteSpace(t.Source) ? (t.Kind == TaskKind.NandEta ? "NAND" : t.Kind) : t.Source!,
                HasSyncWarning = false,
                NotesGlyph = hasNotes ? "✎" : string.Empty,
                NotesToolTip = t.Notes ?? string.Empty,
                HasNotes = hasNotes,
                Source = t.Source ?? string.Empty,
                Task = t
            };
        }

        public static DateTimeOffset? ParseDue(string? dueText)
        {
            if (string.IsNullOrWhiteSpace(dueText)) return null;
            if (DateTimeOffset.TryParse(dueText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto))
            {
                return dto;
            }
            if (DateTime.TryParse(dueText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
            {
                return new DateTimeOffset(dt.ToUniversalTime()).ToLocalTime();
            }
            return null;
        }

        private TaskModel? FindTask(string taskId) =>
            State.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));

        private static bool IsTestTask(TaskModel t) => t.Kind == TaskKind.NandEta || t.Kind == TaskKind.Bake;

        private static bool IsProvisional(TaskModel t)
        {
            if (string.IsNullOrWhiteSpace(t.Due)) return true;
            return t.Binding != null && string.Equals(t.Binding.EtaKind, "provisional", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetEffectiveStatusCode(TaskModel t)
        {
            if (TaskStatusNames.IsValid(t.Status)) return t.Status;
            return t.Done ? TaskStatusNames.Done : TaskStatusNames.NotStarted;
        }

        private static string GetReminderKey(TaskModel t) => t.Id + "|" + t.Due;

        private static DateTimeOffset GetWeekStart(DateTimeOffset now)
        {
            DateTime d = now.LocalDateTime.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));
            DateTime local = DateTime.SpecifyKind(d, DateTimeKind.Local);
            return new DateTimeOffset(local);
        }

        private List<TaskModel> DoneToday(TaskSortMode sortMode, DateTimeOffset now)
        {
            DateTime today = now.LocalDateTime.Date;
            var doneToday = new List<TaskModel>();
            foreach (TaskModel t in State.Tasks)
            {
                if (t == null || t.Archived == true || !t.Done) continue;
                DateTimeOffset? completed = ParseDue(t.CompletedAt);
                if (completed.HasValue && completed.Value.LocalDateTime.Date == today)
                {
                    doneToday.Add(t);
                }
            }
            doneToday.Sort((a, b) => string.CompareOrdinal(b.CompletedAt, a.CompletedAt));
            return doneToday;
        }

        private static List<TaskModel> SortTasks(IEnumerable<TaskModel> tasks, TaskSortMode sortMode, DateTimeOffset now)
        {
            var list = tasks.ToList();
            IOrderedEnumerable<TaskModel> ordered = sortMode switch
            {
                TaskSortMode.PriorityDesc => list.OrderByDescending(t => t.Priority).ThenBy(t => ParseDue(t.Due) ?? DateTimeOffset.MaxValue),
                TaskSortMode.PriorityAsc => list.OrderBy(t => t.Priority <= 0 ? 99 : t.Priority).ThenBy(t => ParseDue(t.Due) ?? DateTimeOffset.MaxValue),
                TaskSortMode.StatusOrder => list
                    .OrderBy(t => t.Status == TaskStatusNames.InProgress ? 0 : (t.Status == TaskStatusNames.Done ? 2 : 1))
                    .ThenByDescending(t => t.Priority)
                    .ThenBy(t => ParseDue(t.Due) ?? DateTimeOffset.MaxValue),
                _ => list.OrderBy(t => ParseDue(t.Due) ?? DateTimeOffset.MaxValue).ThenByDescending(t => t.Priority)
            };
            return ordered.ToList();
        }

        private string ComputeNandOverdueSignature(DateTimeOffset now)
        {
            var ids = new List<string>();
            foreach (TaskModel t in State.Tasks)
            {
                if (t == null || t.Kind != TaskKind.NandEta || t.Done || t.Archived == true || IsProvisional(t)) continue;
                if (ParseDue(t.Due) is DateTimeOffset due && due <= now) ids.Add(t.Id);
            }
            ids.Sort(StringComparer.Ordinal);
            return string.Join(",", ids);
        }
    }

    // Replaced by real Core DI in M2.3
    public class DefaultBakeEngine : IBakeEngine
    {
        private const double BoltzmannEvPerK = 8.617333262145e-5;
        private readonly List<BakePreset> _presets;

        public DefaultBakeEngine()
        {
            _presets = LoadPresets();
        }

        public IReadOnlyList<BakePreset> GetPresets() => _presets.ToArray();

        public BakePreset? FindPreset(int tempC, string condition) =>
            _presets.FirstOrDefault(p => p.TempC == tempC && string.Equals(p.Condition, condition, StringComparison.Ordinal));

        public DateTimeOffset CalculateDue(DateTimeOffset putIn, int minutes) => putIn.AddMinutes(minutes);

        public double ParseNumber(string text, string fieldName)
        {
            if (!double.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                double.IsNaN(value) || double.IsInfinity(value))
            {
                throw new FormatException($"{fieldName}请输入有效数字（小数用点）。");
            }
            return value;
        }

        public double ToMinutes(double duration, string unit)
        {
            double factor = unit switch
            {
                "分钟" => 1.0,
                "小时" => 60.0,
                "天" => 1440.0,
                "年" => 525600.0,
                _ => throw new ArgumentException("请选择时间单位。")
            };
            if (duration <= 0) throw new ArgumentException("条件时长必须大于零。");
            return duration * factor;
        }

        public double CalculateEquivalentMinutes(double minutes, double fromTempC, double toTempC, double ea)
        {
            double fromK = fromTempC + 273.15;
            double toK = toTempC + 273.15;
            if (fromK <= 0 || toK <= 0) throw new ArgumentException("温度必须高于 -273.15 °C。");
            if (ea <= 0) throw new ArgumentException("活化能 Ea 必须大于零。");
            double equivalent = minutes * Math.Exp((ea / BoltzmannEvPerK) * (1.0 / toK - 1.0 / fromK));
            if (equivalent <= 0 || double.IsNaN(equivalent) || double.IsInfinity(equivalent))
            {
                throw new ArithmeticException("换算结果超出可计算范围，请检查温度、时长和活化能。");
            }
            return equivalent;
        }

        public BakeStageResult CalculateStage(BakeConditionSpec target, BakeConditionSpec? previous, double bakeTempC, double ea)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            double total = CalculateEquivalentMinutes(ToMinutes(target.Duration, target.Unit), target.TempC, bakeTempC, ea);
            double credited = previous != null
                ? CalculateEquivalentMinutes(ToMinutes(previous.Duration, previous.Unit), previous.TempC, bakeTempC, ea)
                : 0.0;
            double remaining = total - credited;
            if (remaining <= Math.Max(total, credited) * 1e-12) remaining = 0.0;
            double rounded = Math.Ceiling(remaining);
            int roundedMinutes = rounded <= 0 ? 0 : (rounded >= int.MaxValue ? int.MaxValue : (int)rounded);

            return new BakeStageResult
            {
                TotalMinutes = total,
                CreditedMinutes = credited,
                RemainingMinutes = remaining,
                RoundedMinutes = roundedMinutes
            };
        }

        public BakeDurationParseResult ParseDuration(string hoursText, string minutesText)
        {
            if (!int.TryParse((hoursText ?? string.Empty).Trim(), out int h) ||
                !int.TryParse((minutesText ?? string.Empty).Trim(), out int m))
            {
                return new BakeDurationParseResult { Ok = false, Minutes = 0, Error = "小时和分钟必须为整数" };
            }
            if (h < 0 || m < 0 || m > 59)
            {
                return new BakeDurationParseResult { Ok = false, Minutes = 0, Error = "分钟范围 0–59，小时不能为负" };
            }
            long total = (long)h * 60 + m;
            if (total <= 0)
            {
                return new BakeDurationParseResult { Ok = false, Minutes = 0, Error = "烘烤时长必须大于零" };
            }
            if (total > int.MaxValue)
            {
                return new BakeDurationParseResult { Ok = false, Minutes = 0, Error = "小时和分钟超出范围" };
            }
            return new BakeDurationParseResult { Ok = true, Minutes = (int)total, Error = null };
        }

        private static List<BakePreset> LoadPresets()
        {
            try
            {
                var assembly = typeof(TaskModel).Assembly;
                using Stream? stream = assembly.GetManifestResourceStream("Workbench.Core.Bake.BakePresets.json");
                if (stream != null)
                {
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("presets", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        var list = new List<BakePreset>();
                        foreach (JsonElement item in arr.EnumerateArray())
                        {
                            list.Add(new BakePreset
                            {
                                Condition = item.GetProperty("condition").GetString() ?? string.Empty,
                                TempC = item.GetProperty("tempC").GetInt32(),
                                DecimalHours = item.GetProperty("decimalHours").GetString() ?? string.Empty,
                                Label = item.GetProperty("label").GetString() ?? string.Empty,
                                Minutes = item.GetProperty("minutes").GetInt32()
                            });
                        }
                        if (list.Count > 0) return list;
                    }
                }
            }
            catch
            {
                // Fall back to built-in preset table below.
            }

            return new List<BakePreset>
            {
                new BakePreset { Condition = "40°C，1 年", TempC = 125, DecimalHours = "3.21", Label = "3 小时 13 分钟", Minutes = 193 },
                new BakePreset { Condition = "40°C，3 年", TempC = 125, DecimalHours = "9.63", Label = "9 小时 38 分钟", Minutes = 578 },
                new BakePreset { Condition = "30°C，1 年", TempC = 125, DecimalHours = "0.94", Label = "0 小时 56 分钟", Minutes = 56 },
                new BakePreset { Condition = "30°C，3 年", TempC = 125, DecimalHours = "2.83", Label = "2 小时 50 分钟", Minutes = 170 },
                new BakePreset { Condition = "40°C，1 年", TempC = 100, DecimalHours = "22.55", Label = "22 小时 33 分钟", Minutes = 1353 },
                new BakePreset { Condition = "40°C，3 年", TempC = 100, DecimalHours = "67.65", Label = "67 小时 39 分钟", Minutes = 4059 },
                new BakePreset { Condition = "30°C，1 年", TempC = 100, DecimalHours = "6.62", Label = "6 小时 37 分钟", Minutes = 397 },
                new BakePreset { Condition = "30°C，3 年", TempC = 100, DecimalHours = "19.87", Label = "19 小时 52 分钟", Minutes = 1192 }
            };
        }
    }

    // Replaced by real Core DI in M2.3
    public class DefaultPathProbeService : IPathProbeService
    {
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);

        private sealed class CacheEntry
        {
            public DateTime CachedUtc { get; init; }
            public PathProbeState State { get; init; }
            public PathProbePoolKind Pool { get; init; }
            public string Path { get; init; } = string.Empty;
            public string Key { get; init; } = string.Empty;
            public double DurationMs { get; init; }
        }

        private readonly Dictionary<string, CacheEntry> _cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly TimeSpan _ttl;
        private long _generation;
        private long _requestId;
        private bool _disposed;

        public DefaultPathProbeService()
            : this(DefaultTtl)
        {
        }

        public DefaultPathProbeService(TimeSpan ttl)
        {
            _ttl = ttl > TimeSpan.Zero ? ttl : DefaultTtl;
        }

        public TimeSpan Ttl => _ttl;
        public long LatestGeneration => _generation;
        public long DriveSnapshotVersion { get; private set; }
        public bool IsDisposed => _disposed;
        public bool HasPendingWork => false;
        public bool IsDriveSnapshotRefreshing => false;
        public int ActiveLocalWorkers => 0;
        public int ActiveNetworkWorkers => 0;
        public int QueuedLocalCount => 0;
        public int QueuedNetworkCount => 0;
        public int LocalWorkerCapacity => 2;
        public int NetworkWorkerCapacity => 2;
        public int ProbeCount { get; private set; }

        public long NextGeneration()
        {
            _generation++;
            return _generation;
        }

        public PathProbePoolKind ClassifyPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return PathProbePoolKind.Local;
            string trimmed = path.Trim();
            return trimmed.StartsWith("\\\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)
                ? PathProbePoolKind.Network
                : PathProbePoolKind.Local;
        }

        public void RefreshDriveSnapshotAsync()
        {
            DriveSnapshotVersion++;
        }

        public void RefreshDriveSnapshotAsync(IEnumerable<char> driveLetters)
        {
            DriveSnapshotVersion++;
        }

        public void CheckTimeouts()
        {
        }

        public PathProbeResult Submit(string? path, long generation, bool forceRefresh, string? tag)
        {
            string key = SettingsRootRow.NormalizePathKey(path);
            PathProbePoolKind pool = ClassifyPath(path);
            long requestId = ++_requestId;

            if (!forceRefresh && !string.IsNullOrEmpty(key) && _cache.TryGetValue(key, out CacheEntry? cached) &&
                (DateTime.UtcNow - cached.CachedUtc) < _ttl)
            {
                return new PathProbeResult(
                    generation, requestId, tag, cached.Path, cached.Key, cached.State, cached.Pool,
                    fromCache: true, isFinal: true, durationMs: 0, errorMessage: null);
            }

            var sw = Stopwatch.StartNew();
            bool exists = false;
            string? error = null;
            try
            {
                exists = !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
                if (!exists) error = "目录不存在或无法访问";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            sw.Stop();
            ProbeCount++;

            PathProbeState state = exists ? PathProbeState.Accessible : PathProbeState.Inaccessible;
            if (!string.IsNullOrEmpty(key))
            {
                _cache[key] = new CacheEntry
                {
                    CachedUtc = DateTime.UtcNow,
                    State = state,
                    Pool = pool,
                    Path = path ?? string.Empty,
                    Key = key,
                    DurationMs = sw.Elapsed.TotalMilliseconds
                };
            }

            return new PathProbeResult(
                generation, requestId, tag, path, key, state, pool,
                fromCache: false, isFinal: true, durationMs: sw.Elapsed.TotalMilliseconds, errorMessage: error);
        }

        public List<PathProbeResult> SubmitBatch(IEnumerable<string>? paths, long generation, bool forceRefresh, string? tag)
        {
            var results = new List<PathProbeResult>();
            if (paths == null) return results;
            foreach (string path in paths)
            {
                results.Add(Submit(path, generation, forceRefresh, tag));
            }
            return results;
        }

        public bool IsCacheExpired(string? path)
        {
            string key = SettingsRootRow.NormalizePathKey(path);
            if (string.IsNullOrEmpty(key)) return true;
            if (!_cache.TryGetValue(key, out CacheEntry? cached)) return true;
            return (DateTime.UtcNow - cached.CachedUtc) >= _ttl;
        }

        public bool TryGetCachedResult(string? path, out PathProbeResult? result)
        {
            result = null;
            string key = SettingsRootRow.NormalizePathKey(path);
            if (string.IsNullOrEmpty(key) || !_cache.TryGetValue(key, out CacheEntry? cached)) return false;
            result = new PathProbeResult(
                _generation, 0, null, cached.Path, cached.Key, cached.State, cached.Pool,
                fromCache: true, isFinal: true, durationMs: cached.DurationMs, errorMessage: null);
            return true;
        }

        public bool TryGetCachedAccessibleLocalPath(string? path, out string accessibleLocalPath)
        {
            accessibleLocalPath = string.Empty;
            string key = SettingsRootRow.NormalizePathKey(path);
            if (string.IsNullOrEmpty(key) || !_cache.TryGetValue(key, out CacheEntry? cached)) return false;
            if (cached.Pool != PathProbePoolKind.Local || cached.State != PathProbeState.Accessible) return false;
            accessibleLocalPath = cached.Path;
            return true;
        }

        public List<PathProbeResult> DrainResults() => new List<PathProbeResult>();

        public void InvalidateCache(string? path)
        {
            string key = SettingsRootRow.NormalizePathKey(path);
            if (!string.IsNullOrEmpty(key)) _cache.Remove(key);
        }

        public void ClearCache() => _cache.Clear();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cache.Clear();
        }
    }

    // Replaced by real Core DI in M2.3
    public class DefaultShellFolderLauncher : IShellFolderLauncher
    {
        private readonly List<string> _errors = new List<string>();
        private bool _disposed;

        public Func<string, bool>? OpenHook { get; set; }
        public bool HasPendingWork => false;

        public bool TryOpen(string path, bool create)
        {
            if (_disposed) return false;
            if (string.IsNullOrWhiteSpace(path))
            {
                _errors.Add("路径为空。");
                return false;
            }

            if (OpenHook != null)
            {
                try
                {
                    return OpenHook(path);
                }
                catch (Exception ex)
                {
                    _errors.Add(ex.Message);
                    return false;
                }
            }

            try
            {
                if (!Directory.Exists(path))
                {
                    if (!create)
                    {
                        _errors.Add("目录不存在：" + path);
                        return false;
                    }
                    Directory.CreateDirectory(path);
                }
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                _errors.Add("打开目录失败：" + ex.Message);
                return false;
            }
        }

        public List<string> DrainErrors()
        {
            var copy = new List<string>(_errors);
            _errors.Clear();
            return copy;
        }

        public void Dispose() => _disposed = true;
    }
}
