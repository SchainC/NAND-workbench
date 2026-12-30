using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Workbench.Core.Common;
using Workbench.Core.Domain;

namespace Workbench.Core.Application
{
    public sealed class PrototypeCoordinator
    {
        private readonly List<PrototypeTaskRow> _allTasks;
        public ObservableCollection<PrototypeTaskRow> VisibleTasks { get; }
        public IReadOnlyList<PrototypeGroupSection> LinkGroups { get; }
        public bool FilterTodayOnly { get; private set; }

        public PrototypeCoordinator(int taskCount = 30, int linkCount = 30)
        {
            _allTasks = PrototypeSampleData.CreateSyntheticTasks(taskCount);
            VisibleTasks = new ObservableCollection<PrototypeTaskRow>(_allTasks);
            LinkGroups = PrototypeSampleData.CreateSyntheticLinkGroups(linkCount);
        }

        public int TotalTaskCount => _allTasks.Count;

        public int TotalLinkCount
        {
            get
            {
                int sum = 0;
                for (int i = 0; i < LinkGroups.Count; i++)
                {
                    sum += LinkGroups[i].Rows.Count;
                }
                return sum;
            }
        }

        public void SetFilter(bool todayOnly)
        {
            if (FilterTodayOnly == todayOnly) return;
            FilterTodayOnly = todayOnly;

            // 原地按 ID 增量同步，永不替换 VisibleTasks 集合引用。
            var desired = new List<PrototypeTaskRow>(_allTasks.Count);
            for (int i = 0; i < _allTasks.Count; i++)
            {
                PrototypeTaskRow row = _allTasks[i];
                if (!todayOnly || row.IsToday)
                {
                    desired.Add(row);
                }
            }

            var desiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < desired.Count; i++)
            {
                desiredIds.Add(desired[i].Id);
            }

            for (int i = VisibleTasks.Count - 1; i >= 0; i--)
            {
                if (!desiredIds.Contains(VisibleTasks[i].Id))
                {
                    VisibleTasks.RemoveAt(i);
                }
            }

            for (int i = 0; i < desired.Count; i++)
            {
                PrototypeTaskRow want = desired[i];
                if (i < VisibleTasks.Count && string.Equals(VisibleTasks[i].Id, want.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int existingIdx = -1;
                for (int j = i + 1; j < VisibleTasks.Count; j++)
                {
                    if (string.Equals(VisibleTasks[j].Id, want.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        existingIdx = j;
                        break;
                    }
                }

                if (existingIdx >= 0)
                {
                    VisibleTasks.Move(existingIdx, i);
                }
                else
                {
                    VisibleTasks.Insert(i, want);
                }
            }
        }
    }
}
