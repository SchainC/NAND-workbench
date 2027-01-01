using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Workbench.Core.Contracts
{
    public static class TaskKind
    {
        public const string Manual = "Manual";
        public const string NandEta = "NandEta";
        public const string Bake = "Bake";
    }

    public static class TaskStatusNames
    {
        public const string NotStarted = "NotStarted";
        public const string InProgress = "InProgress";
        public const string Done = "Done";

        public static bool IsValid(string? status) =>
            string.Equals(status, NotStarted, StringComparison.Ordinal) ||
            string.Equals(status, InProgress, StringComparison.Ordinal) ||
            string.Equals(status, Done, StringComparison.Ordinal);

        public static string GetLabel(string? status) => status switch
        {
            InProgress => "进行中",
            Done => "已完成",
            _ => "未开始"
        };
    }

    public enum TaskFilterBucket
    {
        All = 0,
        Today = 1,
        Week = 2,
        Overdue = 3
    }

    public enum TaskSortMode
    {
        DueAsc = 0,
        PriorityDesc = 1,
        PriorityAsc = 2,
        StatusOrder = 3
    }

    internal static class JsonExtensionHelper
    {
        public static Dictionary<string, JsonElement>? Clone(Dictionary<string, JsonElement>? source)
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

    public sealed class TaskBindingModel
    {
        [JsonPropertyName("etaKind")]
        public string? EtaKind { get; set; }

        [JsonPropertyName("die")]
        public string? Die { get; set; }

        [JsonPropertyName("planHash")]
        public string? PlanHash { get; set; }

        [JsonPropertyName("firstSessionPath")]
        public string? FirstSessionPath { get; set; }

        [JsonPropertyName("completionDetectedAt")]
        public string? CompletionDetectedAt { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        public TaskBindingModel Clone()
        {
            return new TaskBindingModel
            {
                EtaKind = EtaKind,
                Die = Die,
                PlanHash = PlanHash,
                FirstSessionPath = FirstSessionPath,
                CompletionDetectedAt = CompletionDetectedAt,
                ExtensionData = JsonExtensionHelper.Clone(ExtensionData)
            };
        }
    }

    public sealed class TaskBakeModel
    {
        [JsonPropertyName("mode")]
        public string? Mode { get; set; }

        [JsonPropertyName("sample")]
        public string? Sample { get; set; }

        [JsonPropertyName("putIn")]
        public string? PutIn { get; set; }

        [JsonPropertyName("tempC")]
        public double? TempC { get; set; }

        [JsonPropertyName("minutes")]
        public int? Minutes { get; set; }

        [JsonPropertyName("condition")]
        public string? Condition { get; set; }

        [JsonPropertyName("ea")]
        public double? Ea { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        public TaskBakeModel Clone()
        {
            return new TaskBakeModel
            {
                Mode = Mode,
                Sample = Sample,
                PutIn = PutIn,
                TempC = TempC,
                Minutes = Minutes,
                Condition = Condition,
                Ea = Ea,
                ExtensionData = JsonExtensionHelper.Clone(ExtensionData)
            };
        }
    }

    public sealed class TaskModel
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("due")]
        public string? Due { get; set; }

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = TaskKind.Manual;

        [JsonPropertyName("notes")]
        public string Notes { get; set; } = string.Empty;

        [JsonPropertyName("done")]
        public bool Done { get; set; }

        [JsonPropertyName("completedAt")]
        public string? CompletedAt { get; set; }

        [JsonPropertyName("archived")]
        public bool? Archived { get; set; }

        [JsonPropertyName("archivedAt")]
        public string? ArchivedAt { get; set; }

        [JsonPropertyName("created")]
        public string? Created { get; set; }

        [JsonPropertyName("binding")]
        public TaskBindingModel? Binding { get; set; }

        [JsonPropertyName("bake")]
        public TaskBakeModel? Bake { get; set; }

        [JsonPropertyName("autoSync")]
        public bool AutoSync { get; set; }

        [JsonPropertyName("lastAutoUpdate")]
        public string? LastAutoUpdate { get; set; }

        [JsonPropertyName("source")]
        public string? Source { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = TaskStatusNames.NotStarted;

        [JsonPropertyName("priority")]
        public int Priority { get; set; }

        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = new List<string>();

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        internal Action CaptureRollback()
        {
            // Task mutations replace collections and nested models rather than modifying them in place.
            var before = (TaskModel)MemberwiseClone();
            return () =>
            {
                Id = before.Id;
                Title = before.Title;
                Due = before.Due;
                Kind = before.Kind;
                Notes = before.Notes;
                Done = before.Done;
                CompletedAt = before.CompletedAt;
                Archived = before.Archived;
                ArchivedAt = before.ArchivedAt;
                Created = before.Created;
                Binding = before.Binding;
                Bake = before.Bake;
                AutoSync = before.AutoSync;
                LastAutoUpdate = before.LastAutoUpdate;
                Source = before.Source;
                Status = before.Status;
                Priority = before.Priority;
                Tags = before.Tags;
                ExtensionData = before.ExtensionData;
            };
        }

        public TaskModel Clone()
        {
            return new TaskModel
            {
                Id = Id ?? string.Empty,
                Title = Title ?? string.Empty,
                Due = Due,
                Kind = Kind ?? TaskKind.Manual,
                Notes = Notes ?? string.Empty,
                Done = Done,
                CompletedAt = CompletedAt,
                Archived = Archived,
                ArchivedAt = ArchivedAt,
                Created = Created,
                Binding = Binding?.Clone(),
                Bake = Bake?.Clone(),
                AutoSync = AutoSync,
                LastAutoUpdate = LastAutoUpdate,
                Source = Source,
                Status = Status ?? TaskStatusNames.NotStarted,
                Priority = Priority,
                Tags = Tags != null ? new List<string>(Tags) : new List<string>(),
                ExtensionData = JsonExtensionHelper.Clone(ExtensionData)
            };
        }
    }

    public sealed class WorkbenchSettingsModel
    {
        [JsonPropertyName("logRoot")]
        public string? LogRoot { get; set; }

        [JsonPropertyName("logRoots")]
        public List<string> LogRoots { get; set; } = new List<string>();

        [JsonPropertyName("planRoot")]
        public string? PlanRoot { get; set; }

        [JsonPropertyName("syncMinutes")]
        public int SyncMinutes { get; set; } = 30;

        [JsonPropertyName("lastSessionDir")]
        public string? LastSessionDir { get; set; }

        [JsonPropertyName("lastJsonDir")]
        public string? LastJsonDir { get; set; }

        [JsonPropertyName("autoArchiveOnDone")]
        public bool AutoArchiveOnDone { get; set; }

        [JsonPropertyName("notifyPopup")]
        public bool NotifyPopup { get; set; } = true;

        [JsonPropertyName("notifyFlash")]
        public bool NotifyFlash { get; set; } = true;

        [JsonPropertyName("notifyBalloon")]
        public bool NotifyBalloon { get; set; } = true;

        [JsonPropertyName("closeToTray")]
        public bool CloseToTray { get; set; } = true;

        [JsonPropertyName("confirmClose")]
        public bool ConfirmClose { get; set; } = true;

        [JsonPropertyName("notifyMuted")]
        public bool NotifyMuted { get; set; }

        [JsonPropertyName("sessionSources")]
        public List<JsonElement> SessionSources { get; set; } = new List<JsonElement>();

        [JsonPropertyName("syncSourceStatus")]
        public Dictionary<string, JsonElement> SyncSourceStatus { get; set; } = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        public WorkbenchSettingsModel Clone()
        {
            var clonedSources = new List<JsonElement>(SessionSources?.Count ?? 0);
            if (SessionSources != null)
            {
                foreach (JsonElement el in SessionSources)
                {
                    clonedSources.Add(el.Clone());
                }
            }

            var clonedStatus = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (SyncSourceStatus != null)
            {
                foreach (KeyValuePair<string, JsonElement> kvp in SyncSourceStatus)
                {
                    clonedStatus[kvp.Key] = kvp.Value.Clone();
                }
            }

            return new WorkbenchSettingsModel
            {
                LogRoot = LogRoot,
                LogRoots = LogRoots != null ? new List<string>(LogRoots) : new List<string>(),
                PlanRoot = PlanRoot,
                SyncMinutes = SyncMinutes,
                LastSessionDir = LastSessionDir,
                LastJsonDir = LastJsonDir,
                AutoArchiveOnDone = AutoArchiveOnDone,
                NotifyPopup = NotifyPopup,
                NotifyFlash = NotifyFlash,
                NotifyBalloon = NotifyBalloon,
                CloseToTray = CloseToTray,
                ConfirmClose = ConfirmClose,
                NotifyMuted = NotifyMuted,
                SessionSources = clonedSources,
                SyncSourceStatus = clonedStatus,
                ExtensionData = JsonExtensionHelper.Clone(ExtensionData)
            };
        }
    }

    public sealed class WorkbenchStateModel
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = 1;

        [JsonPropertyName("settings")]
        public WorkbenchSettingsModel Settings { get; set; } = new WorkbenchSettingsModel();

        [JsonPropertyName("tasks")]
        public List<TaskModel> Tasks { get; set; } = new List<TaskModel>();

        [JsonPropertyName("shown")]
        public Dictionary<string, string> Shown { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

        [JsonPropertyName("lastSync")]
        public string? LastSync { get; set; }

        [JsonPropertyName("lastSyncOk")]
        public bool? LastSyncOk { get; set; }

        [JsonPropertyName("lastUpdated")]
        public long LastUpdated { get; set; }

        [JsonPropertyName("syncMessages")]
        public List<string> SyncMessages { get; set; } = new List<string>();

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        public WorkbenchStateModel Clone()
        {
            return new WorkbenchStateModel
            {
                SchemaVersion = SchemaVersion,
                Settings = Settings?.Clone() ?? new WorkbenchSettingsModel(),
                Tasks = Tasks != null ? Tasks.Select(t => t.Clone()).ToList() : new List<TaskModel>(),
                Shown = Shown != null
                    ? new Dictionary<string, string>(Shown, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal),
                LastSync = LastSync,
                LastSyncOk = LastSyncOk,
                LastUpdated = LastUpdated,
                SyncMessages = SyncMessages != null ? new List<string>(SyncMessages) : new List<string>(),
                ExtensionData = JsonExtensionHelper.Clone(ExtensionData)
            };
        }
    }

    public sealed class StateLoadResult
    {
        public WorkbenchStateModel State { get; init; } = new WorkbenchStateModel();
        public bool RecoveredFromBackup { get; init; }
        public bool RecoveryRequired { get; init; }
        public string RecoveryNotice { get; init; } = string.Empty;
        public string? SourcePath { get; init; }
        public List<string> Errors { get; init; } = new List<string>();
    }

    public interface ITaskStateStore
    {
        string StateDir { get; }
        string FilePath { get; }
        string BackupPath { get; }
        bool RecoveredFromBackup { get; }
        bool RecoveryRequired { get; }
        string LastLoadError { get; }

        StateLoadResult Load();
        void Save(WorkbenchStateModel state, bool preserveBackup = false);
    }

    public sealed class TaskViewsSnapshot
    {
        public List<TaskModel> Today { get; init; } = new List<TaskModel>();
        public List<TaskModel> Week { get; init; } = new List<TaskModel>();
        public List<TaskModel> Overdue { get; init; } = new List<TaskModel>();
        public List<TaskModel> All { get; init; } = new List<TaskModel>();
        public List<TaskModel> Active { get; init; } = new List<TaskModel>();
        public List<TaskModel> Archived { get; init; } = new List<TaskModel>();
        public int TodayCount { get; init; }
        public int WeekCount { get; init; }
        public int OverdueCount { get; init; }
        public int ActiveCount { get; init; }
    }

    public sealed class TaskFilterQuery
    {
        public TaskFilterBucket Bucket { get; init; } = TaskFilterBucket.All;
        public bool ShowArchived { get; init; }
        public string? SearchText { get; init; }
        public string? StatusFilter { get; init; }
        public string? TagFilter { get; init; }
        public TaskSortMode SortMode { get; init; } = TaskSortMode.DueAsc;
    }

    public sealed class TaskTickResult
    {
        public bool DateRolledOver { get; init; }
        public bool DueBoundaryCrossed { get; init; }
        public bool NandOverdueChanged { get; init; }
        public List<TaskModel> DueReminders { get; init; } = new List<TaskModel>();
        public DateTime? NextDueBoundaryUtc { get; init; }
    }

    public interface ITaskStateCoordinator
    {
        WorkbenchStateModel State { get; }
        bool RecoveryRequired { get; }
        bool RecoveredFromBackup { get; }
        string RecoveryNotice { get; }
        IReadOnlySet<string> SessionCompletedIds { get; }
        DateTime? NextDueBoundaryUtc { get; }
        string NandOverdueSignature { get; }

        StateLoadResult Load();
        void Save();

        // Use coordinator task mutations in change. A true result with a message means the primary file was written.
        bool TrySaveTaskChange(Action change, out string message) =>
            Tasks.TaskChangeSave.TrySave(this, change, out message);

        TaskModel CreateTask(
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
            IEnumerable<string>? tags = null);

        TaskModel AddTask(TaskModel task, DateTimeOffset? now = null);
        TaskModel UpdateTask(TaskModel task, DateTimeOffset? now = null);
        bool SetTaskStatus(string taskId, string status, DateTimeOffset? now = null);
        int ArchiveTasks(IEnumerable<string> taskIds, bool archived, DateTimeOffset? now = null);
        int DeleteTasks(IEnumerable<string> taskIds);

        TaskViewsSnapshot ComputeViews(DateTimeOffset now);
        List<TaskModel> QueryTasks(TaskFilterQuery query, DateTimeOffset now);
        List<TaskRowItem> BuildOverviewTestRows(TaskSortMode sortMode, DateTimeOffset now);
        List<TaskRowItem> BuildOverviewPersonalRows(TaskSortMode sortMode, DateTimeOffset now);
        List<TaskRowItem> BuildTodoRows(TaskFilterQuery query, DateTimeOffset now);
        List<string> GetAllTags(bool includeArchived = false);

        string? RegisterNandCompletion(string taskId, string status, string lastEventTime, DateTimeOffset? now = null);
        List<TaskModel> GetDueReminders(DateTimeOffset now);
        void RegisterShownReminders(IEnumerable<TaskModel> tasks, DateTimeOffset now);
        TaskTickResult EvaluateTimeTick(DateTimeOffset now);

        List<string> NormalizeLogRoots(IEnumerable<string>? roots);
        List<string> ParseTags(string? text);
        string FormatStars(int priority);
        DateTimeOffset GetQuickDue(string preset, DateTime localDay);
    }

    public sealed class BakePreset
    {
        [JsonPropertyName("condition")]
        public string Condition { get; set; } = string.Empty;

        [JsonPropertyName("tempC")]
        public int TempC { get; set; }

        [JsonPropertyName("decimalHours")]
        public string DecimalHours { get; set; } = string.Empty;

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("minutes")]
        public int Minutes { get; set; }
    }

    public sealed class BakeConditionSpec
    {
        public double TempC { get; init; }
        public double Duration { get; init; }
        public string Unit { get; init; } = "小时";
    }

    public sealed class BakeStageResult
    {
        public double TotalMinutes { get; init; }
        public double CreditedMinutes { get; init; }
        public double RemainingMinutes { get; init; }
        public int RoundedMinutes { get; init; }
    }

    public sealed class BakeDurationParseResult
    {
        public bool Ok { get; init; }
        public int Minutes { get; init; }
        public string? Error { get; init; }
    }

    public interface IBakeEngine
    {
        IReadOnlyList<BakePreset> GetPresets();
        BakePreset? FindPreset(int tempC, string condition);
        DateTimeOffset CalculateDue(DateTimeOffset putIn, int minutes);
        double ParseNumber(string text, string fieldName);
        double ToMinutes(double duration, string unit);
        double CalculateEquivalentMinutes(double minutes, double fromTempC, double toTempC, double ea);
        BakeStageResult CalculateStage(BakeConditionSpec target, BakeConditionSpec? previous, double bakeTempC, double ea);
        BakeDurationParseResult ParseDuration(string hoursText, string minutesText);
    }

    public enum PathProbeState
    {
        Pending = 0,
        Accessible = 1,
        Inaccessible = 2,
        Timeout = 3,
        Busy = 4
    }

    public enum PathProbePoolKind
    {
        Local = 0,
        Network = 1
    }

    public static class PathProbeText
    {
        public const string Pending = "检查中…";
        public const string Accessible = "可访问";
        public const string Inaccessible = "无法访问";
        public const string Timeout = "超时";
        public const string Busy = "探测队列繁忙";

        public static string FromState(PathProbeState state) => state switch
        {
            PathProbeState.Accessible => Accessible,
            PathProbeState.Inaccessible => Inaccessible,
            PathProbeState.Timeout => Timeout,
            PathProbeState.Busy => Busy,
            _ => Pending
        };
    }

    public sealed class PathProbeResult
    {
        public long Generation { get; }
        public long RequestId { get; }
        public string Tag { get; }
        public string Path { get; }
        public string NormalizedKey { get; }
        public PathProbeState State { get; }
        public string StatusText { get; }
        public PathProbePoolKind Pool { get; }
        public bool FromCache { get; }
        public bool IsFinal { get; }
        public double DurationMs { get; }
        public string ErrorMessage { get; }

        public PathProbeResult(
            long generation,
            long requestId,
            string? tag,
            string? path,
            string? normalizedKey,
            PathProbeState state,
            PathProbePoolKind pool,
            bool fromCache,
            bool isFinal,
            double durationMs,
            string? errorMessage)
        {
            Generation = generation;
            RequestId = requestId;
            Tag = tag ?? string.Empty;
            Path = path ?? string.Empty;
            NormalizedKey = normalizedKey ?? string.Empty;
            State = state;
            StatusText = PathProbeText.FromState(state);
            Pool = pool;
            FromCache = fromCache;
            IsFinal = isFinal;
            DurationMs = durationMs;
            ErrorMessage = errorMessage ?? string.Empty;
        }
    }

    public interface IPathProbeService : IDisposable
    {
        long LatestGeneration { get; }
        long DriveSnapshotVersion { get; }
        bool IsDisposed { get; }
        bool HasPendingWork { get; }
        bool IsDriveSnapshotRefreshing { get; }
        int ActiveLocalWorkers { get; }
        int ActiveNetworkWorkers { get; }
        int QueuedLocalCount { get; }
        int QueuedNetworkCount { get; }
        int LocalWorkerCapacity { get; }
        int NetworkWorkerCapacity { get; }

        long NextGeneration();
        PathProbePoolKind ClassifyPath(string? path);
        void RefreshDriveSnapshotAsync();
        void RefreshDriveSnapshotAsync(IEnumerable<char> driveLetters);
        void CheckTimeouts();
        PathProbeResult Submit(string? path, long generation, bool forceRefresh, string? tag);
        List<PathProbeResult> SubmitBatch(IEnumerable<string>? paths, long generation, bool forceRefresh, string? tag);
        bool IsCacheExpired(string? path);
        bool TryGetCachedResult(string? path, out PathProbeResult? result);
        bool TryGetCachedAccessibleLocalPath(string? path, out string accessibleLocalPath);
        List<PathProbeResult> DrainResults();
        void InvalidateCache(string? path);
        void ClearCache();
    }

    public sealed class SettingsRootRow : INotifyPropertyChanged
    {
        private string _path;
        private PathProbeState _probeState;

        public event PropertyChangedEventHandler? PropertyChanged;

        public SettingsRootRow(string? path)
            : this(path, PathProbeState.Pending)
        {
        }

        public SettingsRootRow(string? path, PathProbeState initialState)
        {
            _path = path ?? string.Empty;
            _probeState = initialState;
        }

        public string Path
        {
            get => _path;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_path, next, StringComparison.Ordinal))
                {
                    _path = next;
                    OnPropertyChanged(nameof(Path));
                    if (_probeState != PathProbeState.Pending)
                    {
                        _probeState = PathProbeState.Pending;
                        OnPropertyChanged(nameof(ProbeState));
                        OnPropertyChanged(nameof(StatusText));
                    }
                }
            }
        }

        public PathProbeState ProbeState
        {
            get => _probeState;
            set
            {
                if (_probeState != value)
                {
                    _probeState = value;
                    OnPropertyChanged(nameof(ProbeState));
                    OnPropertyChanged(nameof(StatusText));
                }
            }
        }

        public string StatusText => PathProbeText.FromState(_probeState);

        public bool ApplyResult(PathProbeResult? result, long? expectedGeneration = null)
        {
            if (result == null)
            {
                return false;
            }

            string rowKey = NormalizePathKey(_path);
            string resultKey = !string.IsNullOrEmpty(result.NormalizedKey)
                ? NormalizePathKey(result.NormalizedKey)
                : NormalizePathKey(result.Path);

            if (string.IsNullOrEmpty(rowKey) || !string.Equals(rowKey, resultKey, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (expectedGeneration.HasValue && result.Generation != expectedGeneration.Value)
            {
                return false;
            }

            ProbeState = result.State;
            return true;
        }

        public static string NormalizePathKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string trimmed = path.Trim().Replace('/', '\\');

            if (trimmed.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase))
            {
                return "\\\\?\\UNC\\" + trimmed.Substring(8).TrimEnd('\\');
            }

            if (trimmed.StartsWith("\\\\?\\", StringComparison.Ordinal) &&
                trimmed.Length >= 6 &&
                char.IsLetter(trimmed[4]) &&
                trimmed[5] == ':')
            {
                string prefix = trimmed.Substring(0, 6);
                if (trimmed.Length == 6)
                {
                    return prefix;
                }

                if (trimmed[6] == '\\')
                {
                    return prefix + "\\" + trimmed.Substring(7).TrimEnd('\\');
                }

                return trimmed.TrimEnd('\\');
            }

            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return "\\\\" + trimmed.Substring(2).TrimEnd('\\');
            }

            if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                string drive = trimmed.Substring(0, 2);
                if (trimmed.Length == 2)
                {
                    return drive;
                }

                if (trimmed[2] == '\\')
                {
                    return drive + "\\" + trimmed.Substring(3).TrimEnd('\\');
                }

                return trimmed.TrimEnd('\\');
            }

            return trimmed.TrimEnd('\\');
        }

        private void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public interface IShellFolderLauncher : IDisposable
    {
        bool HasPendingWork { get; }
        bool TryOpen(string path, bool create);
        List<string> DrainErrors();
    }

    public sealed class ReminderNotificationItem
    {
        public string TaskId { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string TaskTitle { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    }
}
