using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Shell;

namespace Workbench.Tests.Desktop
{
    internal sealed class FakePathProbeService : IPathProbeService
    {
        private long _generation;
        private long _requestSeq;
        private readonly Dictionary<string, PathProbeResult> _cache = new Dictionary<string, PathProbeResult>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<PathProbeResult> _drainQueue = new Queue<PathProbeResult>();

        public long LatestGeneration => _generation;
        public long DriveSnapshotVersion => 1;
        public bool IsDisposed { get; private set; }
        public bool HasPendingWorkOverride { get; set; }
        public bool HasPendingWork => HasPendingWorkOverride;
        public bool IsDriveSnapshotRefreshing => false;
        public int ActiveLocalWorkers => 0;
        public int ActiveNetworkWorkers => 0;
        public int QueuedLocalCount => 0;
        public int QueuedNetworkCount => 0;
        public int LocalWorkerCapacity => 2;
        public int NetworkWorkerCapacity => 2;

        public int NextGenerationCalls { get; set; }
        public int SubmitCalls { get; set; }
        public int SubmitBatchCalls { get; set; }
        public int CheckTimeoutsCalls { get; set; }
        public int DrainResultsCalls { get; set; }
        public int IsCacheExpiredCalls { get; set; }
        public int DisposeCalls { get; set; }

        public PathProbeState NextState { get; set; } = PathProbeState.Accessible;
        public PathProbePoolKind NextPoolKind { get; set; } = PathProbePoolKind.Local;
        public bool IsCacheExpiredResult { get; set; }
        public bool ReturnFinalFromSubmit { get; set; } = true;

        public List<string?> AllSubmittedPaths { get; } = new List<string?>();
        public List<(string? Path, long Generation, bool ForceRefresh, string? Tag)> Submissions { get; } =
            new List<(string?, long, bool, string?)>();
        public List<PathProbeResult> SubmittedResults { get; } = new List<PathProbeResult>();

        public void EnqueueDrainResult(PathProbeResult result)
        {
            if (result != null) _drainQueue.Enqueue(result);
        }

        public long NextGeneration()
        {
            NextGenerationCalls++;
            _generation++;
            return _generation;
        }

        public PathProbePoolKind ClassifyPath(string? path) =>
            !string.IsNullOrEmpty(path) && path.StartsWith(@"\\", StringComparison.Ordinal)
                ? PathProbePoolKind.Network
                : PathProbePoolKind.Local;

        public void RefreshDriveSnapshotAsync()
        {
        }

        public void RefreshDriveSnapshotAsync(IEnumerable<char> driveLetters)
        {
        }

        public void CheckTimeouts()
        {
            CheckTimeoutsCalls++;
        }

        public PathProbeResult Submit(string? path, long generation, bool forceRefresh, string? tag)
        {
            SubmitCalls++;
            AllSubmittedPaths.Add(path);
            Submissions.Add((path, generation, forceRefresh, tag));

            string? normalized = SettingsRootRow.NormalizePathKey(path);
            PathProbeState state = ReturnFinalFromSubmit ? NextState : PathProbeState.Pending;
            var result = new PathProbeResult(
                generation,
                ++_requestSeq,
                tag,
                path,
                normalized,
                state,
                NextPoolKind,
                fromCache: false,
                isFinal: ReturnFinalFromSubmit,
                durationMs: 1.0,
                errorMessage: null);
            if (ReturnFinalFromSubmit)
            {
                _cache[normalized ?? string.Empty] = result;
            }
            SubmittedResults.Add(result);
            return result;
        }

        public List<PathProbeResult> SubmitBatch(IEnumerable<string>? paths, long generation, bool forceRefresh, string? tag)
        {
            SubmitBatchCalls++;
            if (paths == null) return new List<PathProbeResult>();
            return paths.Select(p => Submit(p, generation, forceRefresh, tag)).ToList();
        }

        public bool IsCacheExpired(string? path)
        {
            IsCacheExpiredCalls++;
            return IsCacheExpiredResult;
        }

        public bool TryGetCachedResult(string? path, out PathProbeResult? result)
        {
            string key = SettingsRootRow.NormalizePathKey(path) ?? string.Empty;
            return _cache.TryGetValue(key, out result);
        }

        public bool TryGetCachedAccessibleLocalPath(string? path, out string accessibleLocalPath)
        {
            if (TryGetCachedResult(path, out PathProbeResult? cached) && cached != null && cached.State == PathProbeState.Accessible)
            {
                accessibleLocalPath = cached.Path;
                return true;
            }
            accessibleLocalPath = string.Empty;
            return false;
        }

        public List<PathProbeResult> DrainResults()
        {
            DrainResultsCalls++;
            var list = new List<PathProbeResult>();
            while (_drainQueue.Count > 0) list.Add(_drainQueue.Dequeue());
            return list;
        }

        public void InvalidateCache(string? path)
        {
            string key = SettingsRootRow.NormalizePathKey(path) ?? string.Empty;
            _cache.Remove(key);
        }

        public void ClearCache() => _cache.Clear();

        public void Dispose()
        {
            DisposeCalls++;
            IsDisposed = true;
        }
    }

    internal sealed class FakeShellFolderLauncher : IShellFolderLauncher
    {
        private readonly Queue<string> _errors = new Queue<string>();

        public bool HasPendingWorkOverride { get; set; }
        public bool HasPendingWork => HasPendingWorkOverride;
        public bool IsDisposed { get; private set; }
        public int DisposeCalls { get; set; }
        public int TryOpenCalls { get; set; }
        public bool NextTryOpenResult { get; set; } = true;

        public List<(string Path, bool Create)> OpenedPaths { get; } = new List<(string, bool)>();

        public void EnqueueError(string error)
        {
            if (!string.IsNullOrWhiteSpace(error)) _errors.Enqueue(error!);
        }

        public bool TryOpen(string path, bool create)
        {
            TryOpenCalls++;
            OpenedPaths.Add((path, create));
            return NextTryOpenResult;
        }

        public List<string> DrainErrors()
        {
            var list = new List<string>();
            while (_errors.Count > 0) list.Add(_errors.Dequeue());
            return list;
        }

        public void Dispose()
        {
            DisposeCalls++;
            IsDisposed = true;
        }
    }

    internal sealed class InMemoryTaskStateStore : ITaskStateStore
    {
        private WorkbenchStateModel _state = new WorkbenchStateModel();

        public InMemoryTaskStateStore(string? stateDir = null)
        {
            StateDir = string.IsNullOrWhiteSpace(stateDir)
                ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wb-m2-mem-" + Guid.NewGuid().ToString("N"))
                : System.IO.Path.GetFullPath(stateDir);
            FilePath = System.IO.Path.Combine(StateDir, "state.json");
            BackupPath = System.IO.Path.Combine(StateDir, "state.backup.json");
        }

        public string StateDir { get; }
        public string FilePath { get; }
        public string BackupPath { get; }
        public bool RecoveredFromBackup => false;
        public bool RecoveryRequired => false;
        public string LastLoadError => string.Empty;

        public StateLoadResult Load() => new StateLoadResult { State = _state.Clone(), SourcePath = FilePath };

        public void Save(WorkbenchStateModel state, bool preserveBackup = false) => _state = state.Clone();
    }

    internal static class M2TestFactories
    {
        public static Workbench.Core.Tasks.TaskStateCoordinator CreateRealCoordinator(string? stateDir = null)
        {
            ITaskStateStore store = string.IsNullOrWhiteSpace(stateDir)
                ? new InMemoryTaskStateStore()
                : new Workbench.Core.Tasks.TaskStateStore(stateDir);
            var coord = new Workbench.Core.Tasks.TaskStateCoordinator(store);
            if (!string.IsNullOrWhiteSpace(stateDir))
            {
                coord.Load();
            }
            return coord;
        }
    }

    internal sealed class RecordingTaskCoordinator : ITaskStateCoordinator
    {
        public RecordingTaskCoordinator(ITaskStateCoordinator? inner = null, string? stateDir = null)
        {
            Inner = inner ?? M2TestFactories.CreateRealCoordinator(stateDir);
        }

        public ITaskStateCoordinator Inner { get; }
        public int SaveCalls { get; set; }
        public int SaveCount => SaveCalls;
        public bool ThrowOnSave { get; set; }
        public List<DateTimeOffset> EvaluateCalls { get; } = new List<DateTimeOffset>();
        public Queue<TaskTickResult> TickQueue { get; } = new Queue<TaskTickResult>();
        public TaskTickResult? LastTickResult { get; private set; }

        public WorkbenchStateModel State => Inner.State;
        public bool RecoveryRequired => Inner.RecoveryRequired;
        public bool RecoveredFromBackup => Inner.RecoveredFromBackup;
        public string RecoveryNotice => Inner.RecoveryNotice;
        public IReadOnlySet<string> SessionCompletedIds => Inner.SessionCompletedIds;
        public DateTime? NextDueBoundaryUtc => Inner.NextDueBoundaryUtc;
        public string NandOverdueSignature => Inner.NandOverdueSignature;

        public StateLoadResult Load() => Inner.Load();

        public void Save()
        {
            SaveCalls++;
            if (ThrowOnSave) throw new InvalidOperationException("保存失败（测试注入）");
            Inner.Save();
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
            IEnumerable<string>? tags = null) =>
            Inner.CreateTask(title, due, kind, notes, binding, bake, autoSync, now, status, priority, tags);

        public TaskModel AddTask(TaskModel task, DateTimeOffset? now = null) => Inner.AddTask(task, now);
        public TaskModel UpdateTask(TaskModel task, DateTimeOffset? now = null) => Inner.UpdateTask(task, now);
        public bool SetTaskStatus(string taskId, string status, DateTimeOffset? now = null) => Inner.SetTaskStatus(taskId, status, now);
        public int ArchiveTasks(IEnumerable<string> taskIds, bool archived, DateTimeOffset? now = null) => Inner.ArchiveTasks(taskIds, archived, now);
        public int DeleteTasks(IEnumerable<string> taskIds) => Inner.DeleteTasks(taskIds);
        public TaskViewsSnapshot ComputeViews(DateTimeOffset now) => Inner.ComputeViews(now);
        public List<TaskModel> QueryTasks(TaskFilterQuery query, DateTimeOffset now) => Inner.QueryTasks(query, now);
        public List<TaskRowItem> BuildOverviewTestRows(TaskSortMode sortMode, DateTimeOffset now) => Inner.BuildOverviewTestRows(sortMode, now);
        public List<TaskRowItem> BuildOverviewPersonalRows(TaskSortMode sortMode, DateTimeOffset now) => Inner.BuildOverviewPersonalRows(sortMode, now);
        public List<TaskRowItem> BuildTodoRows(TaskFilterQuery query, DateTimeOffset now) => Inner.BuildTodoRows(query, now);
        public List<string> GetAllTags(bool includeArchived = false) => Inner.GetAllTags(includeArchived);
        public string? RegisterNandCompletion(string taskId, string status, string lastEventTime, DateTimeOffset? now = null) =>
            Inner.RegisterNandCompletion(taskId, status, lastEventTime, now);
        public List<TaskModel> GetDueReminders(DateTimeOffset now) => Inner.GetDueReminders(now);
        public void RegisterShownReminders(IEnumerable<TaskModel> tasks, DateTimeOffset now) => Inner.RegisterShownReminders(tasks, now);

        public TaskTickResult EvaluateTimeTick(DateTimeOffset now)
        {
            EvaluateCalls.Add(now);
            if (TickQueue.Count > 0)
            {
                LastTickResult = TickQueue.Dequeue();
                return LastTickResult;
            }
            LastTickResult = Inner.EvaluateTimeTick(now);
            return LastTickResult;
        }

        public List<string> NormalizeLogRoots(IEnumerable<string>? roots) => Inner.NormalizeLogRoots(roots);
        public List<string> ParseTags(string? text) => Inner.ParseTags(text);
        public string FormatStars(int priority) => Inner.FormatStars(priority);
        public DateTimeOffset GetQuickDue(string preset, DateTime localDay) => Inner.GetQuickDue(preset, localDay);
    }

    internal sealed class FakeTaskDialogService : ITaskDialogService
    {
        public TaskModel? NextResult { get; set; }
        public int ShowAddCalls { get; private set; }
        public int ShowEditCalls { get; private set; }
        public Window? LastOwner { get; private set; }
        public TaskModel? LastExisting { get; private set; }

        public TaskModel? ShowAdd(Window? owner, IEnumerable<string>? suggestedTags = null)
        {
            ShowAddCalls++;
            LastOwner = owner;
            LastExisting = null;
            return NextResult?.Clone();
        }

        public TaskModel? ShowEdit(Window? owner, TaskModel existing, IEnumerable<string>? suggestedTags = null)
        {
            ShowEditCalls++;
            LastOwner = owner;
            LastExisting = existing?.Clone();
            return NextResult?.Clone();
        }
    }
}
