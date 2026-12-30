using System;
using System.Collections.Generic;
using System.Linq;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Overview
{
    public sealed class OverviewViewModel
    {
        private readonly ITaskStateCoordinator _coordinator;
        private readonly ITaskRowSync _rowSync;

        public OverviewViewModel(ITaskStateCoordinator coordinator, ITaskRowSync rowSync)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _rowSync = rowSync ?? throw new ArgumentNullException(nameof(rowSync));
            TestRows = new BatchObservableCollection<TaskRowItem>();
            PersonalRows = new BatchObservableCollection<TaskRowItem>();
            LastViews = new TaskViewsSnapshot();
        }

        public BatchObservableCollection<TaskRowItem> TestRows { get; }
        public BatchObservableCollection<TaskRowItem> PersonalRows { get; }
        public TaskSortMode SortMode { get; set; } = TaskSortMode.DueAsc;
        public TaskViewsSnapshot LastViews { get; private set; }
        public TaskRowSyncResult? LastSyncResult { get; private set; }
        public TaskRowSyncResult? LastPersonalSyncResult { get; private set; }
        public int RefreshCount { get; private set; }

        public TaskViewsSnapshot Refresh(DateTimeOffset now)
        {
            LastViews = _coordinator.ComputeViews(now);
            List<TaskRowItem> testDesired = _coordinator.BuildOverviewTestRows(SortMode, now);
            List<TaskRowItem> personalDesired = _coordinator.BuildOverviewPersonalRows(SortMode, now);
            LastSyncResult = _rowSync.Sync(TestRows, testDesired);
            LastPersonalSyncResult = _rowSync.Sync(PersonalRows, personalDesired);
            RefreshCount++;
            return LastViews;
        }
    }
}
