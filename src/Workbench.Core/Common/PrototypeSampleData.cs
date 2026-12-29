using System;
using System.Collections.Generic;
using Workbench.Core.Domain;

namespace Workbench.Core.Common
{
    public static class PrototypeSampleData
    {
        public static List<PrototypeTaskRow> CreateSyntheticTasks(int count = 30)
        {
            var list = new List<PrototypeTaskRow>(count);
            string[] statuses = { "Overdue", "InProgress", "NotStarted", "Done" };
            string[] statusTexts = { "逾期", "进行中", "未开始", "已完成" };
            string[] buckets = { "Overdue", "Today", "Normal", "Done", "Provisional" };

            for (int i = 1; i <= count; i++)
            {
                bool isTest = i <= (count / 2);
                int statusIdx = (i - 1) % statuses.Length;
                bool isDone = statusIdx == 3;
                int bucketIdx = isDone ? 3 : ((i - 1) % buckets.Length);
                int priority = (i % 5 == 0) ? 0 : ((i % 5));
                bool isToday = !isDone && (bucketIdx == 0 || bucketIdx == 1 || (i % 3 == 0));

                list.Add(new PrototypeTaskRow($"proto-task-{i:D3}")
                {
                    Done = isDone,
                    IsDone = isDone,
                    Kind = isTest ? (i % 2 == 0 ? "NAND" : "Bake") : "个人",
                    Title = isTest
                        ? $"Die{80 + i} 原型测试任务 #{i:D2}"
                        : $"工作台原型待办事项 #{i:D2}",
                    WorkStatusCode = statuses[statusIdx],
                    WorkStatusText = statusTexts[statusIdx],
                    HasPriority = priority > 0,
                    Stars = priority > 0 ? new string('★', priority) : "—",
                    DueBucket = buckets[bucketIdx],
                    DueText = bucketIdx switch
                    {
                        0 => $"逾期 · 12-29 {8 + (i % 10):D2}:00",
                        1 => $"今日 {10 + (i % 8):D2}:30",
                        3 => "已完成 · 12-29 09:00",
                        4 => "待数据补齐",
                        _ => $"12-31 {12 + (i % 6):D2}:00"
                    },
                    IsToday = isToday
                });
            }

            return list;
        }

        public static List<PrototypeGroupSection> CreateSyntheticLinkGroups(int totalLinks = 30)
        {
            string[] groups = { "核心系统", "研发协作", "测试监控", "文档资料" };
            var perGroup = new Dictionary<string, List<PrototypeLinkRow>>(StringComparer.Ordinal);
            foreach (string g in groups)
            {
                perGroup[g] = new List<PrototypeLinkRow>();
            }

            for (int i = 1; i <= totalLinks; i++)
            {
                string g = groups[(i - 1) % groups.Length];
                perGroup[g].Add(new PrototypeLinkRow
                {
                    Id = $"proto-link-{i:D3}",
                    Name = $"{g} 入口 #{i:D2}",
                    DisplayHost = $"svc{i:D2}.workbench.local",
                    GroupName = g,
                    Note = $"原型合成书签 #{i:D2}"
                });
            }

            var sections = new List<PrototypeGroupSection>(groups.Length);
            foreach (string g in groups)
            {
                List<PrototypeLinkRow> rows = perGroup[g];
                sections.Add(new PrototypeGroupSection
                {
                    GroupName = g,
                    CountText = $"{rows.Count} 项",
                    Rows = rows
                });
            }

            return sections;
        }
    }
}
