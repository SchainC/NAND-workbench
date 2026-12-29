using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Shell
{
    public partial class TaskGridPageView : UserControl, IShellRefreshable
    {
        private readonly ITaskRowSync _taskRowSync;
        private int _mutationTick;

        public TaskGridPageView()
            : this(new Workbench.Core.TaskGrid.TaskRowSync(), WorkbenchPageId.Overview)
        {
        }

        public TaskGridPageView(ITaskRowSync taskRowSync, WorkbenchPageId pageId = WorkbenchPageId.Overview)
        {
            _taskRowSync = taskRowSync ?? throw new ArgumentNullException(nameof(taskRowSync));
            PageId = pageId;

            PrimaryRows = new BatchObservableCollection<TaskRowItem>();
            SecondaryRows = new BatchObservableCollection<TaskRowItem>();
            PrimaryDesired = CreateSampleDesired(pageId);
            SecondaryDesired = CreateSecondarySample(pageId);

            InitializeComponent();
            ThemeResources.Attach(this);

            TaskPageTitle.Text = pageId == WorkbenchPageId.Todo ? "待办" : "总览";
            TaskGrid.ItemsSource = PrimaryRows;
            SecondaryTaskGrid.ItemsSource = SecondaryRows;

            RefreshData();
        }

        public WorkbenchPageId PageId { get; }
        public DataGrid PrimaryGrid => TaskGrid;
        public DataGrid SecondaryGrid => SecondaryTaskGrid;
        public DataGrid TaskGridControl => TaskGrid;
        public BatchObservableCollection<TaskRowItem> PrimaryRows { get; }
        public BatchObservableCollection<TaskRowItem> SecondaryRows { get; }
        public List<TaskRowItem> PrimaryDesired { get; }
        public List<TaskRowItem> SecondaryDesired { get; }
        public TaskRowSyncResult? LastSyncResult { get; private set; }
        public TaskRowSyncResult? LastSecondarySyncResult { get; private set; }
        public int RefreshCount { get; private set; }
        public int UnfinishedCount => PrimaryRows.Count(r => !r.IsDone);

        public void RefreshData()
        {
            LastSyncResult = _taskRowSync.Sync(PrimaryRows, PrimaryDesired);
            LastSecondarySyncResult = _taskRowSync.Sync(SecondaryRows, SecondaryDesired);
            RefreshCount++;

            PrimaryCountText.Text = PrimaryRows.Count + " 项";
            SecondaryCountText.Text = SecondaryRows.Count + " 项";
            TaskPageSummary.Text = string.Format(
                "双表增量同步 · 未完成 {0} 项 · 同步模式 {1} · 已刷新 {2} 次",
                UnfinishedCount,
                LastSyncResult?.Mode.ToString() ?? "—",
                RefreshCount);
        }

        public void RefreshPage() => RefreshData();

        public void MutateSampleTick()
        {
            _mutationTick++;
            foreach (TaskRowItem row in PrimaryDesired)
            {
                if (row.IsDone) continue;
                string originalTitle = row.Title.Split('·')[0].TrimEnd();
                row.Title = originalTitle + " · 更新 " + _mutationTick;
                break;
            }

            if (_mutationTick % 2 == 1)
            {
                int insertAt = Math.Min(3, PrimaryDesired.Count);
                PrimaryDesired.Insert(insertAt, new TaskRowItem
                {
                    Id = "sample-extra-" + _mutationTick,
                    Kind = "个人",
                    Title = "临时新增跟进项 #" + _mutationTick,
                    WorkStatusCode = "InProgress",
                    WorkStatusText = "进行中",
                    DueBucket = "Today",
                    Due = "今日 18:00",
                    Done = false,
                    IsDone = false
                });
            }
            else
            {
                TaskRowItem? extra = PrimaryDesired.FirstOrDefault(r => r.Id.StartsWith("sample-extra-", StringComparison.Ordinal));
                if (extra != null) PrimaryDesired.Remove(extra);
            }

            RefreshData();
        }

        public static List<TaskRowItem> CreateSampleDesired(WorkbenchPageId pageId)
        {
            int count = pageId == WorkbenchPageId.Todo ? 24 : 36;
            string[] statuses = { "Overdue", "InProgress", "NotStarted", "Done" };
            string[] statusTexts = { "逾期", "进行中", "未开始", "已完成" };
            string[] buckets = { "Overdue", "Today", "Normal", "Done", "Provisional" };
            string prefix = pageId == WorkbenchPageId.Todo ? "todo-task-" : "overview-task-";
            string[] titles = pageId == WorkbenchPageId.Todo
                ? new[] { "整理周报并同步风险项", "评审固件回归用例", "跟进良率异常批次", "更新发布检查清单" }
                : new[] { "NAND 擦写寿命抽样", "Bake 高温老化复测", "确认排程窗口资源", "同步客户反馈结论" };

            var list = new List<TaskRowItem>(count);
            for (int i = 1; i <= count; i++)
            {
                int statusIdx = (i - 1) % statuses.Length;
                bool isDone = statusIdx == 3;
                int bucketIdx = isDone ? 3 : (i - 1) % buckets.Length;
                string due = bucketIdx switch
                {
                    0 => $"逾期 · 12-{(20 + i % 9):D2} 10:00",
                    1 => $"今日 {9 + i % 9:D2}:30",
                    3 => "已完成 · 12-29 09:00",
                    4 => "待数据补齐",
                    _ => $"12-{28 + i % 3:D2} {10 + i % 6:D2}:00"
                };

                list.Add(new TaskRowItem
                {
                    Id = prefix + i.ToString("D3"),
                    Kind = i % 2 == 0 ? (pageId == WorkbenchPageId.Todo ? "个人" : "NAND") : (pageId == WorkbenchPageId.Todo ? "工作" : "Bake"),
                    Title = titles[(i - 1) % titles.Length] + " #" + i.ToString("D2"),
                    WorkStatusCode = statuses[statusIdx],
                    WorkStatusText = statusTexts[statusIdx],
                    DueBucket = buckets[bucketIdx],
                    Due = due,
                    Done = isDone,
                    IsDone = isDone,
                    HasPriority = i % 4 == 0,
                    Stars = i % 4 == 0 ? "★★★" : string.Empty,
                    TagText = pageId == WorkbenchPageId.Todo ? "待办" : "概览"
                });
            }

            return list;
        }

        private static List<TaskRowItem> CreateSecondarySample(WorkbenchPageId pageId)
        {
            var source = CreateSampleDesired(pageId == WorkbenchPageId.Todo ? WorkbenchPageId.Overview : WorkbenchPageId.Todo);
            return source.Where(r => r.DueBucket == "Overdue" || r.DueBucket == "Today").Take(14).ToList();
        }
    }
}
