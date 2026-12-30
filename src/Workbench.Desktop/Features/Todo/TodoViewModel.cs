using System;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Todo
{
    public sealed class TodoViewModel
    {
        private readonly ITaskStateCoordinator _coordinator;
        private readonly ITaskRowSync _rowSync;

        public TodoViewModel(ITaskStateCoordinator coordinator, ITaskRowSync rowSync)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _rowSync = rowSync ?? throw new ArgumentNullException(nameof(rowSync));
            Rows = new BatchObservableCollection<TaskRowItem>();
        }

        public BatchObservableCollection<TaskRowItem> Rows { get; }
        public TaskFilterBucket Bucket { get; set; } = TaskFilterBucket.All;
        public bool ShowArchived { get; set; }
        public string? SearchText { get; set; } = string.Empty;
        public string? StatusFilter { get; set; }
        public string? TagFilter { get; set; }
        public TaskSortMode SortMode { get; set; } = TaskSortMode.DueAsc;
        public TaskRowSyncResult? LastSyncResult { get; private set; }
        public int RefreshCount { get; private set; }

        public TaskFilterQuery BuildQuery()
        {
            return new TaskFilterQuery
            {
                Bucket = Bucket,
                ShowArchived = ShowArchived,
                SearchText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText!.Trim(),
                StatusFilter = string.IsNullOrWhiteSpace(StatusFilter) || string.Equals(StatusFilter, "All", StringComparison.OrdinalIgnoreCase) ? null : StatusFilter,
                TagFilter = string.IsNullOrWhiteSpace(TagFilter) ? null : TagFilter,
                SortMode = SortMode
            };
        }

        public void SetFilter(TaskFilterBucket bucket)
        {
            Bucket = bucket;
            ShowArchived = false;
        }

        public TaskRowSyncResult Refresh(DateTimeOffset now)
        {
            LastSyncResult = _rowSync.Sync(Rows, _coordinator.BuildTodoRows(BuildQuery(), now));
            RefreshCount++;
            return LastSyncResult;
        }
    }
}
