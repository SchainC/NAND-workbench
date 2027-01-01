using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Workbench.Core.Contracts;

namespace Workbench.Core.Tasks
{
    public sealed class TaskStateCoordinator : ITaskStateCoordinator
    {
        private readonly ITaskStateStore _store;
        private readonly HashSet<string> _sessionCompletedIds = new HashSet<string>(StringComparer.Ordinal);

        private WorkbenchStateModel _state = new WorkbenchStateModel();
        private string _recoveryNotice = string.Empty;
        private DateTime? _lastLocalDate;
        private DateTime? _nextDueBoundaryUtc;
        private DateTime? _nextMidnightLocal;
        private DateTime? _evaluatedUtc;
        private string _nandOverdueSignature = string.Empty;

        public WorkbenchStateModel State => _state;
        public bool RecoveryRequired => _store.RecoveryRequired;
        public bool RecoveredFromBackup => _store.RecoveredFromBackup;
        public string RecoveryNotice => !string.IsNullOrEmpty(_recoveryNotice)
            ? _recoveryNotice
            : (_store.RecoveryRequired
                ? (!string.IsNullOrEmpty(_store.LastLoadError) ? _store.LastLoadError : "RecoveryRequired")
                : string.Empty);
        public IReadOnlySet<string> SessionCompletedIds => _sessionCompletedIds;
        public DateTime? NextDueBoundaryUtc => _nextDueBoundaryUtc;
        public string NandOverdueSignature => _nandOverdueSignature;

        public TaskStateCoordinator(ITaskStateStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        public StateLoadResult Load()
        {
            StateLoadResult result = _store.Load();
            _state = result.State ?? new WorkbenchStateModel();
            _recoveryNotice = result.RecoveryNotice ?? string.Empty;
            _sessionCompletedIds.Clear();
            _lastLocalDate = null;
            _nextDueBoundaryUtc = null;
            _nextMidnightLocal = null;
            _evaluatedUtc = null;
            _nandOverdueSignature = string.Empty;
            return result;
        }

        public void Save()
        {
            _store.Save(_state, preserveBackup: _store.RecoveredFromBackup);
            if (!_store.RecoveredFromBackup && string.Equals(_recoveryNotice, "Recovered", StringComparison.Ordinal))
            {
                _recoveryNotice = string.Empty;
            }
        }

        public bool TrySaveTaskChange(Action change, out string message)
        {
            string[] completedIds = _sessionCompletedIds.ToArray();
            DateTime? localDate = _lastLocalDate;
            if (TaskChangeSave.TrySave(this, change, out message)) return true;

            _sessionCompletedIds.Clear();
            _sessionCompletedIds.UnionWith(completedIds);
            _lastLocalDate = localDate;
            return false;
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
            DateTimeOffset effectiveNow = now ?? DateTimeOffset.Now;
            string effectiveKind = string.IsNullOrEmpty(kind) ? TaskKind.Manual : kind;
            if (binding == null && string.Equals(effectiveKind, TaskKind.NandEta, StringComparison.Ordinal))
            {
                effectiveKind = TaskKind.Manual;
            }

            string effectiveStatus = TaskStatusNames.IsValid(status) ? status : TaskStatusNames.NotStarted;
            int effectivePriority = ClampPriority(priority);
            string source = effectiveKind switch
            {
                TaskKind.NandEta => "NAND 计算",
                TaskKind.Bake => "Bake 样品",
                _ => "手动"
            };

            var task = new TaskModel
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = title ?? string.Empty,
                Due = due?.ToString("o", CultureInfo.InvariantCulture),
                Kind = effectiveKind,
                Notes = notes ?? string.Empty,
                Done = string.Equals(effectiveStatus, TaskStatusNames.Done, StringComparison.Ordinal),
                CompletedAt = string.Equals(effectiveStatus, TaskStatusNames.Done, StringComparison.Ordinal)
                    ? effectiveNow.ToString("o", CultureInfo.InvariantCulture)
                    : null,
                Archived = false,
                ArchivedAt = null,
                Created = effectiveNow.ToString("o", CultureInfo.InvariantCulture),
                Binding = binding,
                Bake = bake,
                AutoSync = autoSync && binding != null,
                LastAutoUpdate = null,
                Source = source,
                Status = effectiveStatus,
                Priority = effectivePriority,
                Tags = TaskStateStore.NormalizeTagList(tags)
            };

            EnsureStateContainers();
            _state.Tasks.Add(task);
            return task;
        }

        public TaskModel AddTask(TaskModel task, DateTimeOffset? now = null)
        {
            if (task == null)
            {
                throw new ArgumentNullException(nameof(task));
            }

            DateTimeOffset effectiveNow = now ?? DateTimeOffset.Now;
            if (string.IsNullOrWhiteSpace(task.Id))
            {
                task.Id = Guid.NewGuid().ToString("N");
            }
            else if (_state.Tasks.Any(t => t != null && string.Equals(t.Id, task.Id, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("任务 ID 已存在：" + task.Id, nameof(task));
            }

            task.Title ??= string.Empty;
            task.Kind = string.IsNullOrEmpty(task.Kind) ? TaskKind.Manual : task.Kind;
            task.Notes ??= string.Empty;
            if (task.Binding == null && string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal))
            {
                task.Kind = TaskKind.Manual;
            }

            task.AutoSync = task.AutoSync && task.Binding != null;
            task.Archived ??= false;
            task.Created ??= effectiveNow.ToString("o", CultureInfo.InvariantCulture);
            if (string.IsNullOrEmpty(task.Source))
            {
                task.Source = task.Kind switch
                {
                    TaskKind.NandEta => "NAND 计算",
                    TaskKind.Bake => "Bake 样品",
                    _ => "手动"
                };
            }

            string effectiveStatus = TaskStatusNames.IsValid(task.Status)
                ? task.Status
                : (task.Done ? TaskStatusNames.Done : TaskStatusNames.NotStarted);
            if (task.Done && !string.Equals(effectiveStatus, TaskStatusNames.Done, StringComparison.Ordinal))
            {
                effectiveStatus = TaskStatusNames.Done;
            }

            task.Status = effectiveStatus;
            task.Done = string.Equals(effectiveStatus, TaskStatusNames.Done, StringComparison.Ordinal);
            if (task.Done && string.IsNullOrEmpty(task.CompletedAt))
            {
                task.CompletedAt = effectiveNow.ToString("o", CultureInfo.InvariantCulture);
            }

            task.Priority = ClampPriority(task.Priority);
            task.Tags = TaskStateStore.NormalizeTagList(task.Tags);

            EnsureStateContainers();
            _state.Tasks.Add(task);
            return task;
        }

        public TaskModel UpdateTask(TaskModel task, DateTimeOffset? now = null)
        {
            if (task == null)
            {
                throw new ArgumentNullException(nameof(task));
            }

            TaskModel? existing = FindTask(task.Id);
            if (existing == null)
            {
                throw new KeyNotFoundException("未找到待办记录：" + task.Id);
            }

            DateTimeOffset effectiveNow = now ?? DateTimeOffset.Now;
            existing.Title = task.Title ?? string.Empty;
            existing.Due = task.Due;
            existing.Kind = string.IsNullOrEmpty(task.Kind) ? TaskKind.Manual : task.Kind;
            existing.Notes = task.Notes ?? string.Empty;
            existing.Binding = task.Binding;
            if (existing.Binding == null && string.Equals(existing.Kind, TaskKind.NandEta, StringComparison.Ordinal))
            {
                existing.Kind = TaskKind.Manual;
            }

            existing.Bake = task.Bake;
            existing.AutoSync = task.AutoSync && existing.Binding != null;
            existing.LastAutoUpdate = task.LastAutoUpdate;
            existing.Source = task.Source;
            existing.Created = task.Created ?? existing.Created;
            existing.Archived = task.Archived ?? existing.Archived ?? false;
            existing.ArchivedAt = task.ArchivedAt;
            existing.Priority = ClampPriority(task.Priority);
            existing.Tags = TaskStateStore.NormalizeTagList(task.Tags);
            existing.ExtensionData = CloneExtensionData(task.ExtensionData);

            string effectiveStatus = TaskStatusNames.IsValid(task.Status)
                ? task.Status
                : (task.Done ? TaskStatusNames.Done : TaskStatusNames.NotStarted);
            if (task.Done && !string.Equals(effectiveStatus, TaskStatusNames.Done, StringComparison.Ordinal))
            {
                effectiveStatus = TaskStatusNames.Done;
            }

            existing.Status = effectiveStatus;
            existing.Done = string.Equals(effectiveStatus, TaskStatusNames.Done, StringComparison.Ordinal);
            existing.CompletedAt = existing.Done
                ? (string.IsNullOrEmpty(task.CompletedAt) ? effectiveNow.ToString("o", CultureInfo.InvariantCulture) : task.CompletedAt)
                : null;

            return existing;
        }

        public bool SetTaskStatus(string taskId, string status, DateTimeOffset? now = null)
        {
            if (!TaskStatusNames.IsValid(status))
            {
                throw new ArgumentException("无效的任务状态：" + status, nameof(status));
            }

            TaskModel? task = FindTask(taskId);
            if (task == null)
            {
                return false;
            }

            DateTimeOffset effectiveNow = now ?? DateTimeOffset.Now;
            task.Status = status;
            task.Done = string.Equals(status, TaskStatusNames.Done, StringComparison.Ordinal);
            task.CompletedAt = task.Done ? effectiveNow.ToString("o", CultureInfo.InvariantCulture) : null;

            if (task.Done)
            {
                if (!_lastLocalDate.HasValue)
                {
                    _lastLocalDate = effectiveNow.LocalDateTime.Date;
                }

                _sessionCompletedIds.Add(task.Id);
                if (_state.Settings?.AutoArchiveOnDone == true)
                {
                    task.Archived = true;
                    task.ArchivedAt = effectiveNow.ToString("o", CultureInfo.InvariantCulture);
                }
            }
            else
            {
                _sessionCompletedIds.Remove(task.Id);
            }

            return true;
        }

        public int ArchiveTasks(IEnumerable<string> taskIds, bool archived, DateTimeOffset? now = null)
        {
            if (taskIds == null)
            {
                return 0;
            }

            var idSet = new HashSet<string>(taskIds.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
            if (idSet.Count == 0)
            {
                return 0;
            }

            string? archivedAt = archived ? (now ?? DateTimeOffset.Now).ToString("o", CultureInfo.InvariantCulture) : null;
            int count = 0;
            foreach (TaskModel task in _state.Tasks)
            {
                if (task != null && idSet.Contains(task.Id))
                {
                    task.Archived = archived;
                    task.ArchivedAt = archivedAt;
                    count++;
                }
            }

            return count;
        }

        public int DeleteTasks(IEnumerable<string> taskIds)
        {
            if (taskIds == null)
            {
                return 0;
            }

            var idSet = new HashSet<string>(taskIds.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
            if (idSet.Count == 0)
            {
                return 0;
            }

            int removed = _state.Tasks.RemoveAll(t => t != null && idSet.Contains(t.Id));
            if (removed == 0)
            {
                return 0;
            }

            RemoveShownForDeletedTasks(idSet);
            foreach (string id in idSet)
            {
                _sessionCompletedIds.Remove(id);
            }

            return removed;
        }

        public TaskViewsSnapshot ComputeViews(DateTimeOffset now)
        {
            (DateTimeOffset weekStart, DateTimeOffset weekEnd) = GetWeekRange(now);
            DateTime todayDate = now.LocalDateTime.Date;

            var today = new List<(DateTimeOffset? Due, TaskModel Task)>();
            var week = new List<(DateTimeOffset? Due, TaskModel Task)>();
            var overdue = new List<(DateTimeOffset? Due, TaskModel Task)>();
            var all = new List<TaskModel>();
            var active = new List<(DateTimeOffset? Due, TaskModel Task)>();
            var archived = new List<TaskModel>();
            int todayCount = 0;

            foreach (TaskModel task in _state.Tasks)
            {
                if (task == null)
                {
                    continue;
                }

                if (task.Archived == true)
                {
                    archived.Add(task);
                    continue;
                }

                if (task.Done)
                {
                    continue;
                }

                DateTimeOffset? due = ParseDueOrNull(task);
                all.Add(task);
                active.Add((due, task));

                if (IsProvisional(task) || due == null)
                {
                    continue;
                }

                DateTimeOffset d = due.Value;
                if (d <= now)
                {
                    overdue.Add((d, task));
                    if (d >= weekStart)
                    {
                        week.Add((d, task));
                    }
                }
                else if (d.LocalDateTime.Date == todayDate)
                {
                    today.Add((d, task));
                    week.Add((d, task));
                    todayCount++;
                }
                else if (d < weekEnd)
                {
                    week.Add((d, task));
                }
            }

            List<TaskModel> todaySorted = SortByDueItems(today);
            List<TaskModel> weekSorted = SortByDueItems(week);
            List<TaskModel> overdueSorted = SortByDueItems(overdue);
            List<TaskModel> activeSorted = SortByDueItems(active);

            return new TaskViewsSnapshot
            {
                Today = todaySorted,
                Week = weekSorted,
                Overdue = overdueSorted,
                All = all,
                Active = activeSorted,
                Archived = archived,
                TodayCount = todayCount,
                WeekCount = weekSorted.Count,
                OverdueCount = overdueSorted.Count,
                ActiveCount = activeSorted.Count
            };
        }

        public List<TaskModel> QueryTasks(TaskFilterQuery query, DateTimeOffset now)
        {
            query ??= new TaskFilterQuery();
            TaskViewsSnapshot views = ComputeViews(now);
            List<TaskModel> list;

            if (query.ShowArchived)
            {
                list = views.Archived
                    .OrderByDescending(t => !string.IsNullOrEmpty(t.ArchivedAt) ? t.ArchivedAt : (t.CompletedAt ?? string.Empty), StringComparer.Ordinal)
                    .ToList();
            }
            else
            {
                list = GetTodoBucketTasks(query.Bucket, now, views);
            }

            if (!string.IsNullOrEmpty(query.StatusFilter) &&
                !string.Equals(query.StatusFilter, "All", StringComparison.OrdinalIgnoreCase))
            {
                list = list.Where(t => string.Equals(GetEffectiveStatus(t), query.StatusFilter, StringComparison.Ordinal)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(query.TagFilter))
            {
                string tagFilter = query.TagFilter.Trim();
                list = list.Where(t => TaskHasTag(t, tagFilter)).ToList();
            }

            string search = (query.SearchText ?? string.Empty).Trim();
            if (search.Length > 0)
            {
                list = list.Where(t =>
                    (t.Title ?? string.Empty).IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                    (t.Notes ?? string.Empty).IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                    GetTagText(t).IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();
            }

            if (!query.ShowArchived || query.SortMode != TaskSortMode.DueAsc)
            {
                list = SortTasks(list, query.SortMode);
            }

            return list;
        }

        public List<TaskRowItem> BuildOverviewTestRows(TaskSortMode sortMode, DateTimeOffset now)
        {
            return BuildOverviewRows(testCategory: true, sortMode, now);
        }

        public List<TaskRowItem> BuildOverviewPersonalRows(TaskSortMode sortMode, DateTimeOffset now)
        {
            return BuildOverviewRows(testCategory: false, sortMode, now);
        }

        public List<TaskRowItem> BuildTodoRows(TaskFilterQuery query, DateTimeOffset now)
        {
            query ??= new TaskFilterQuery();
            List<TaskModel> tasks = QueryTasks(query, now);
            var rows = new List<TaskRowItem>(tasks.Count);
            foreach (TaskModel task in tasks)
            {
                rows.Add(CreateTodoRow(task, now, query.ShowArchived));
            }

            return rows;
        }

        public List<string> GetAllTags(bool includeArchived = false)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TaskModel task in _state.Tasks)
            {
                if (task == null)
                {
                    continue;
                }

                if (!includeArchived && task.Archived == true)
                {
                    continue;
                }

                foreach (string tag in TaskStateStore.NormalizeTagList(task.Tags))
                {
                    set.Add(tag);
                }
            }

            var list = new List<string>(set);
            list.Sort(StringComparer.CurrentCultureIgnoreCase);
            return list;
        }

        public string? RegisterNandCompletion(string taskId, string status, string lastEventTime, DateTimeOffset? now = null)
        {
            if (string.IsNullOrEmpty(taskId) || string.IsNullOrEmpty(lastEventTime))
            {
                return null;
            }

            if (string.Equals(status, TaskStatusNames.Done, StringComparison.Ordinal))
            {
                TaskModel? task = FindTask(taskId);
                if (task != null && !task.Done)
                {
                    task.Binding ??= new TaskBindingModel();
                    task.Binding.CompletionDetectedAt = lastEventTime;
                }
            }

            string key = taskId + "|nand-done|" + lastEventTime;
            if (_state.Shown.ContainsKey(key))
            {
                return null;
            }

            _state.Shown[key] = (now ?? DateTimeOffset.Now).ToString("o", CultureInfo.InvariantCulture);
            return key;
        }

        public List<TaskModel> GetDueReminders(DateTimeOffset now)
        {
            var due = new List<(DateTimeOffset Due, TaskModel Task)>();
            foreach (TaskModel task in _state.Tasks)
            {
                if (task == null || task.Done || IsProvisional(task))
                {
                    continue;
                }

                DateTimeOffset? parsedDue = ParseDueOrNull(task);
                if (parsedDue == null || parsedDue.Value > now)
                {
                    continue;
                }

                string key = task.Id + "|" + task.Due;
                if (!_state.Shown.ContainsKey(key))
                {
                    due.Add((parsedDue.Value, task));
                }
            }

            return due.OrderBy(x => x.Due).Select(x => x.Task).ToList();
        }

        public void RegisterShownReminders(IEnumerable<TaskModel> tasks, DateTimeOffset now)
        {
            if (tasks == null)
            {
                return;
            }

            string nowIso = now.ToString("o", CultureInfo.InvariantCulture);
            foreach (TaskModel? task in tasks)
            {
                if (task == null)
                {
                    continue;
                }

                _state.Shown[task.Id + "|" + task.Due] = nowIso;
            }

            PruneShown(now);
        }

        public TaskTickResult EvaluateTimeTick(DateTimeOffset now)
        {
            DateTime today = now.LocalDateTime.Date;
            DateTime nowUtc = now.UtcDateTime;

            bool dateRolledOver = false;
            if (!_lastLocalDate.HasValue)
            {
                _lastLocalDate = today;
            }
            else if (today != _lastLocalDate.Value)
            {
                _lastLocalDate = today;
                _sessionCompletedIds.Clear();
                dateRolledOver = true;
            }

            if (_nextMidnightLocal.HasValue && now.LocalDateTime >= _nextMidnightLocal.Value)
            {
                _sessionCompletedIds.Clear();
                dateRolledOver = true;
            }

            bool dueBoundaryCrossed = _nextDueBoundaryUtc.HasValue && nowUtc >= _nextDueBoundaryUtc.Value;
            if (_evaluatedUtc.HasValue && nowUtc < _evaluatedUtc.Value.AddSeconds(-5))
            {
                // Clock rolled backwards: recompute cleanly.
                _nextDueBoundaryUtc = null;
            }

            _nextDueBoundaryUtc = ComputeNextDueBoundaryUtc(nowUtc);
            _nextMidnightLocal = today.AddDays(1);
            _evaluatedUtc = nowUtc;

            string newSignature = ComputeNandOverdueSignature(now);
            bool nandOverdueChanged = !string.Equals(newSignature, _nandOverdueSignature, StringComparison.Ordinal);
            _nandOverdueSignature = newSignature;

            List<TaskModel> dueReminders = GetDueReminders(now);

            return new TaskTickResult
            {
                DateRolledOver = dateRolledOver,
                DueBoundaryCrossed = dueBoundaryCrossed,
                NandOverdueChanged = nandOverdueChanged,
                DueReminders = dueReminders,
                NextDueBoundaryUtc = _nextDueBoundaryUtc
            };
        }

        public List<string> NormalizeLogRoots(IEnumerable<string>? roots)
        {
            return TaskStateStore.NormalizeLogRootList(roots);
        }

        public List<string> ParseTags(string? text)
        {
            return TaskStateStore.ParseTagsText(text);
        }

        public string FormatStars(int priority)
        {
            int clamped = ClampPriority(priority);
            if (clamped == 0)
            {
                return "—";
            }

            return new string('★', clamped) + new string('☆', 5 - clamped);
        }

        public DateTimeOffset GetQuickDue(string preset, DateTime localDay)
        {
            DateTime date = localDay.Date;
            switch (preset)
            {
                case "Tomorrow":
                    date = date.AddDays(1);
                    break;
                case "Week":
                    date = date.AddDays(6 - (((int)date.DayOfWeek + 6) % 7));
                    break;
            }

            DateTime localDue = date.AddHours(18);
            return new DateTimeOffset(localDue, TimeZoneInfo.Local.GetUtcOffset(localDue));
        }

        internal void PruneShown(DateTimeOffset now)
        {
            if (_state.Shown == null || _state.Shown.Count == 0)
            {
                return;
            }

            var tasksById = new Dictionary<string, TaskModel>(StringComparer.Ordinal);
            foreach (TaskModel task in _state.Tasks)
            {
                if (task != null && !string.IsNullOrEmpty(task.Id))
                {
                    tasksById[task.Id] = task;
                }
            }

            var keysToRemove = new List<string>();
            foreach (KeyValuePair<string, string> kvp in _state.Shown)
            {
                // Extract taskId using FIRST '|' so 3-segment keys ("{taskId}|nand-done|{eventTime}")
                // for active tasks are never erroneously pruned.
                int idx = kvp.Key.IndexOf('|');
                string taskId = idx > 0 ? kvp.Key.Substring(0, idx) : string.Empty;
                if (!tasksById.TryGetValue(taskId, out TaskModel? task))
                {
                    keysToRemove.Add(kvp.Key);
                    continue;
                }

                if (task.Archived == true)
                {
                    if (!DateTimeOffset.TryParse(kvp.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset recorded) ||
                        (now - recorded).TotalDays > 90)
                    {
                        keysToRemove.Add(kvp.Key);
                    }
                }
            }

            foreach (string key in keysToRemove)
            {
                _state.Shown.Remove(key);
            }
        }

        private void RemoveShownForDeletedTasks(HashSet<string> deletedIds)
        {
            if (_state.Shown == null || _state.Shown.Count == 0 || deletedIds.Count == 0)
            {
                return;
            }

            var actuallyDeleted = new HashSet<string>(deletedIds, StringComparer.Ordinal);
            foreach (TaskModel task in _state.Tasks)
            {
                if (task != null && !string.IsNullOrEmpty(task.Id))
                {
                    actuallyDeleted.Remove(task.Id);
                }
            }

            if (actuallyDeleted.Count == 0)
            {
                return;
            }

            var keysToRemove = new List<string>();
            foreach (string key in _state.Shown.Keys)
            {
                int boundary = key.IndexOf('|');
                if (boundary > 0 && actuallyDeleted.Contains(key.Substring(0, boundary)))
                {
                    keysToRemove.Add(key);
                }
            }

            foreach (string key in keysToRemove)
            {
                _state.Shown.Remove(key);
            }
        }

        private List<TaskModel> GetTodoBucketTasks(TaskFilterBucket bucket, DateTimeOffset now, TaskViewsSnapshot views)
        {
            if (bucket == TaskFilterBucket.All)
            {
                return _state.Tasks
                    .Where(t => t != null && t.Archived != true)
                    .OrderBy(GetDueSortKey)
                    .ToList();
            }

            DateTime todayDate = now.LocalDateTime.Date;
            (DateTimeOffset weekStart, DateTimeOffset weekEnd) = GetWeekRange(now);
            IEnumerable<TaskModel> baseItems = bucket switch
            {
                TaskFilterBucket.Today => views.Today,
                TaskFilterBucket.Week => views.Week,
                TaskFilterBucket.Overdue => views.Overdue,
                _ => Enumerable.Empty<TaskModel>()
            };

            var list = new List<TaskModel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (TaskModel task in baseItems)
            {
                if (task != null && seen.Add(task.Id))
                {
                    list.Add(task);
                }
            }

            foreach (TaskModel task in _state.Tasks)
            {
                if (task == null || task.Archived == true || !task.Done || seen.Contains(task.Id))
                {
                    continue;
                }

                DateTimeOffset? due = ParseDueOrNull(task);
                if (due == null)
                {
                    continue;
                }

                bool include = bucket switch
                {
                    TaskFilterBucket.Today => due.Value.LocalDateTime.Date == todayDate || IsTaskCompletedToday(task, todayDate),
                    TaskFilterBucket.Week => due.Value >= weekStart && due.Value < weekEnd,
                    TaskFilterBucket.Overdue => due.Value <= now,
                    _ => false
                };

                if (include && seen.Add(task.Id))
                {
                    list.Add(task);
                }
            }

            return list;
        }

        private List<TaskRowItem> BuildOverviewRows(bool testCategory, TaskSortMode sortMode, DateTimeOffset now)
        {
            TaskViewsSnapshot views = ComputeViews(now);
            List<TaskModel> activeSorted = SortTasks(views.Active, sortMode);
            DateTime todayDate = now.LocalDateTime.Date;
            List<TaskModel> doneToday = _state.Tasks
                .Where(t => t != null && t.Archived != true && t.Done && IsTaskCompletedToday(t, todayDate))
                .OrderByDescending(t => t.CompletedAt ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(GetDueSortKey)
                .ToList();

            var rows = new List<TaskRowItem>();
            foreach (TaskModel task in activeSorted)
            {
                if (IsTestCategory(task) == testCategory)
                {
                    rows.Add(CreateOverviewRow(task, now));
                }
            }

            foreach (TaskModel task in doneToday)
            {
                if (IsTestCategory(task) == testCategory)
                {
                    rows.Add(CreateOverviewRow(task, now));
                }
            }

            return rows;
        }

        private static TaskRowItem CreateOverviewRow(TaskModel task, DateTimeOffset now)
        {
            (string statusCode, string statusText) = GetStatusVisual(task, now);
            (string stars, bool hasPriority, string starTip) = GetStarVisual(task);
            (string dueState, string dueBucket) = GetDueVisual(task, now, showArchive: false);
            (string syncText, bool hasSyncWarning) = GetOverviewSyncVisual(task);

            return new TaskRowItem
            {
                Id = task.Id,
                Done = task.Done,
                IsDone = task.Done,
                Kind = GetKindLabel(task),
                Title = task.Title ?? string.Empty,
                WorkStatusCode = statusCode,
                WorkStatusText = statusText,
                HasPriority = hasPriority,
                Stars = stars,
                StarToolTip = starTip,
                TagText = GetTagText(task),
                Sync = syncText,
                SyncToolTip = syncText,
                HasSyncWarning = hasSyncWarning,
                Due = dueState,
                DueState = dueState,
                DueBucket = dueBucket,
                Task = task
            };
        }

        private static TaskRowItem CreateTodoRow(TaskModel task, DateTimeOffset now, bool showArchive)
        {
            (string statusCode, string statusText) = GetStatusVisual(task, now);
            (string stars, bool hasPriority, string starTip) = GetStarVisual(task);
            (string dueState, string dueBucket) = GetDueVisual(task, now, showArchive);
            string notes = task.Notes ?? string.Empty;
            bool hasNotes = !string.IsNullOrWhiteSpace(notes);
            string syncText = string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal)
                ? (task.AutoSync ? "自动同步" : "手动")
                : string.Empty;
            string sourceSync;
            if (string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal))
            {
                sourceSync = !string.IsNullOrEmpty(task.Binding?.Die)
                    ? "Die " + task.Binding.Die + " · " + syncText
                    : syncText;
            }
            else if (string.Equals(task.Kind, TaskKind.Bake, StringComparison.Ordinal))
            {
                sourceSync = "烘烤提醒";
            }
            else
            {
                sourceSync = "手动";
            }

            var row = new TaskRowItem
            {
                Id = task.Id,
                Done = task.Done,
                IsDone = task.Done,
                Kind = GetKindLabel(task),
                Title = task.Title ?? string.Empty,
                WorkStatusCode = statusCode,
                WorkStatusText = statusText,
                HasPriority = hasPriority,
                Stars = stars,
                StarToolTip = starTip,
                TagText = GetTagText(task),
                SourceSync = sourceSync,
                Due = GetDueTextOrPending(task),
                DueState = dueState,
                DueBucket = dueBucket,
                NotesGlyph = hasNotes ? "✎" : string.Empty,
                NotesToolTip = notes,
                HasNotes = hasNotes,
                Task = task
            };

            if (IsTestCategory(task))
            {
                row.Source = task.Source ?? string.Empty;
                row.Sync = syncText;
            }

            return row;
        }

        private static (string SyncText, bool HasWarning) GetOverviewSyncVisual(TaskModel task)
        {
            if (string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal) && task.Binding != null)
            {
                string pending = string.Empty;
                string? pendingSession = GetBindingExtensionString(task.Binding, "pendingSession");
                string? pendingFlag = GetBindingExtensionString(task.Binding, "pending");
                bool hasPendingSession = IsTruthyExtension(task.Binding, "pendingSession");
                bool hasPendingFlag = IsTruthyExtension(task.Binding, "pending");

                if (hasPendingSession || !string.IsNullOrEmpty(pendingSession))
                {
                    pending = "发现新 session，待确认";
                }
                else if (string.Equals(pendingFlag, "planChanged", StringComparison.Ordinal))
                {
                    pending = "JSON 已变更，待确认";
                }
                else if (string.Equals(pendingFlag, "needsConfirm", StringComparison.Ordinal))
                {
                    pending = "新 session 未通过校验，待确认";
                }
                else if (string.Equals(pendingFlag, "likelyDone", StringComparison.Ordinal))
                {
                    pending = "疑似已完成，待确认";
                }
                else if (string.Equals(pendingFlag, "incomplete", StringComparison.Ordinal))
                {
                    pending = IsProvisional(task) ? "待数据补齐" : "新进度暂不能完整估算";
                }
                else if (string.Equals(pendingFlag, "missing", StringComparison.Ordinal))
                {
                    pending = "日志文件不存在";
                }
                else if (hasPendingFlag)
                {
                    pending = "待确认";
                }
                else if (IsProvisional(task))
                {
                    pending = "待数据补齐";
                }

                string baseSync = task.AutoSync ? "自动同步" : "手动";
                string syncText = string.IsNullOrEmpty(pending) ? baseSync : baseSync + " · " + pending;
                return (syncText, !string.IsNullOrEmpty(pending));
            }

            if (string.Equals(task.Kind, TaskKind.Bake, StringComparison.Ordinal))
            {
                return (!string.IsNullOrEmpty(task.Source) ? task.Source : "烘烤取样", false);
            }

            return ("手动", false);
        }

        private static string? GetBindingExtensionString(TaskBindingModel binding, string key)
        {
            if (binding.ExtensionData == null || !binding.ExtensionData.TryGetValue(key, out JsonElement el))
            {
                return null;
            }

            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                _ => null
            };
        }

        private static bool IsTruthyExtension(TaskBindingModel binding, string key)
        {
            if (binding.ExtensionData == null || !binding.ExtensionData.TryGetValue(key, out JsonElement el))
            {
                return false;
            }

            return el.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
                JsonValueKind.String => !string.IsNullOrEmpty(el.GetString()),
                JsonValueKind.Number => el.TryGetDouble(out double d) && d != 0.0,
                _ => true
            };
        }

        private static (string Code, string Text) GetStatusVisual(TaskModel task, DateTimeOffset now)
        {
            if (string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal) &&
                !task.Done &&
                task.Archived != true &&
                !IsProvisional(task) &&
                GetDueSortKey(task) <= now)
            {
                return ("Overdue", "逾期");
            }

            string effective = GetEffectiveStatus(task);
            return (effective, TaskStatusNames.GetLabel(effective));
        }

        private static (string Stars, bool HasPriority, string ToolTip) GetStarVisual(TaskModel task)
        {
            int priority = ClampPriority(task.Priority);
            string stars = priority == 0 ? "—" : new string('★', priority) + new string('☆', 5 - priority);
            string tip = priority > 0 ? $"重要及紧急性：{priority} / 5 星" : "未评分";
            return (stars, priority > 0, tip);
        }

        private static (string DueState, string DueBucket) GetDueVisual(TaskModel task, DateTimeOffset now, bool showArchive)
        {
            DateTimeOffset? due = ParseDueOrNull(task);
            string dueStr = due == null ? "待数据补齐" : due.Value.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

            if (showArchive)
            {
                return (due == null ? "已归档" : "已归档 · " + dueStr, "Archived");
            }

            if (task.Done)
            {
                return (due == null ? "已完成" : "已完成 · " + dueStr, "Done");
            }

            if (IsProvisional(task) || due == null)
            {
                return ("待数据补齐", "Provisional");
            }

            if (due.Value <= now)
            {
                return ("逾期 · " + dueStr, "Overdue");
            }

            if (due.Value.LocalDateTime.Date == now.LocalDateTime.Date)
            {
                return ("今日 " + due.Value.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture), "Today");
            }

            return (dueStr, "Normal");
        }

        private DateTime? ComputeNextDueBoundaryUtc(DateTime nowUtc)
        {
            DateTime? minFuture = null;
            foreach (TaskModel task in _state.Tasks)
            {
                if (task == null || task.Archived == true || task.Done || IsProvisional(task))
                {
                    continue;
                }

                DateTimeOffset? due = ParseDueOrNull(task);
                if (due == null)
                {
                    continue;
                }

                DateTime dueUtc = due.Value.UtcDateTime;
                if (dueUtc > nowUtc && (!minFuture.HasValue || dueUtc < minFuture.Value))
                {
                    minFuture = dueUtc;
                }
            }

            return minFuture;
        }

        private string ComputeNandOverdueSignature(DateTimeOffset now)
        {
            var ids = new List<string>();
            foreach (TaskModel task in _state.Tasks)
            {
                if (task == null ||
                    !string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal) ||
                    task.Done ||
                    task.Archived == true ||
                    IsProvisional(task))
                {
                    continue;
                }

                if (GetDueSortKey(task) <= now)
                {
                    ids.Add(task.Id);
                }
            }

            ids.Sort(StringComparer.Ordinal);
            return string.Join(",", ids);
        }

        private bool IsTaskCompletedToday(TaskModel task, DateTime todayDate)
        {
            if (!task.Done)
            {
                return false;
            }

            if (_sessionCompletedIds.Contains(task.Id))
            {
                return true;
            }

            if (string.IsNullOrEmpty(task.CompletedAt))
            {
                return false;
            }

            if (DateTimeOffset.TryParse(task.CompletedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto))
            {
                return dto.LocalDateTime.Date == todayDate;
            }

            return false;
        }

        private static List<TaskModel> SortTasks(IEnumerable<TaskModel> tasks, TaskSortMode sortMode)
        {
            return sortMode switch
            {
                TaskSortMode.PriorityDesc => tasks
                    .OrderByDescending(t => ClampPriority(t.Priority))
                    .ThenBy(GetDueSortKey)
                    .ToList(),
                TaskSortMode.PriorityAsc => tasks
                    .OrderBy(t =>
                    {
                        int p = ClampPriority(t.Priority);
                        return p <= 0 ? 99 : p;
                    })
                    .ThenBy(GetDueSortKey)
                    .ToList(),
                TaskSortMode.StatusOrder => tasks
                    .OrderBy(t => GetEffectiveStatus(t) switch
                    {
                        TaskStatusNames.InProgress => 0,
                        TaskStatusNames.Done => 2,
                        _ => 1
                    })
                    .ThenByDescending(t => ClampPriority(t.Priority))
                    .ThenBy(GetDueSortKey)
                    .ToList(),
                _ => tasks
                    .OrderBy(GetDueSortKey)
                    .ThenByDescending(t => ClampPriority(t.Priority))
                    .ToList()
            };
        }

        private static List<TaskModel> SortByDueItems(List<(DateTimeOffset? Due, TaskModel Task)> items)
        {
            return items
                .OrderBy(x => x.Due ?? DateTimeOffset.MaxValue)
                .Select(x => x.Task)
                .ToList();
        }

        private static (DateTimeOffset Start, DateTimeOffset End) GetWeekRange(DateTimeOffset now)
        {
            DateTime localDate = now.LocalDateTime.Date;
            DateTime monday = localDate.AddDays(-(((int)localDate.DayOfWeek + 6) % 7));
            var start = new DateTimeOffset(monday, TimeZoneInfo.Local.GetUtcOffset(monday));
            return (start, start.AddDays(7));
        }

        private static DateTimeOffset? ParseDueOrNull(TaskModel? task)
        {
            if (task == null || string.IsNullOrWhiteSpace(task.Due))
            {
                return null;
            }

            return DateTimeOffset.TryParse(task.Due, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto)
                ? dto
                : null;
        }

        private static DateTimeOffset GetDueSortKey(TaskModel task)
        {
            return ParseDueOrNull(task) ?? DateTimeOffset.MaxValue;
        }

        private static string GetDueTextOrPending(TaskModel task)
        {
            DateTimeOffset? due = ParseDueOrNull(task);
            return due == null ? "待数据补齐" : due.Value.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        private static bool IsProvisional(TaskModel? task)
        {
            return task?.Binding != null && string.Equals(task.Binding.EtaKind, "provisional", StringComparison.Ordinal);
        }

        private static bool IsTestCategory(TaskModel task)
        {
            return string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal) ||
                   string.Equals(task.Kind, TaskKind.Bake, StringComparison.Ordinal);
        }

        private static string GetKindLabel(TaskModel task)
        {
            if (string.Equals(task.Kind, TaskKind.Bake, StringComparison.Ordinal))
            {
                return "Bake";
            }

            if (string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal))
            {
                return "NAND";
            }

            return "个人";
        }

        private static string GetEffectiveStatus(TaskModel task)
        {
            if (TaskStatusNames.IsValid(task.Status))
            {
                return task.Status;
            }

            return task.Done ? TaskStatusNames.Done : TaskStatusNames.NotStarted;
        }

        private static string GetTagText(TaskModel task)
        {
            List<string> tags = TaskStateStore.NormalizeTagList(task.Tags);
            return tags.Count == 0 ? string.Empty : string.Join(" · ", tags);
        }

        private static bool TaskHasTag(TaskModel task, string tag)
        {
            foreach (string existing in TaskStateStore.NormalizeTagList(task.Tags))
            {
                if (string.Equals(existing, tag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static int ClampPriority(int priority)
        {
            if (priority < 0) return 0;
            if (priority > 5) return 5;
            return priority;
        }

        private TaskModel? FindTask(string? id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return null;
            }

            return _state.Tasks.FirstOrDefault(t => t != null && string.Equals(t.Id, id, StringComparison.Ordinal));
        }

        private void EnsureStateContainers()
        {
            _state.Settings ??= new WorkbenchSettingsModel();
            _state.Tasks ??= new List<TaskModel>();
            _state.Shown ??= new Dictionary<string, string>(StringComparer.Ordinal);
            _state.SyncMessages ??= new List<string>();
        }

        private static Dictionary<string, JsonElement>? CloneExtensionData(Dictionary<string, JsonElement>? source)
        {
            if (source == null || source.Count == 0)
            {
                return null;
            }

            var copy = new Dictionary<string, JsonElement>(source.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonElement> kvp in source)
            {
                copy[kvp.Key] = kvp.Value.Clone();
            }

            return copy;
        }
    }
}
