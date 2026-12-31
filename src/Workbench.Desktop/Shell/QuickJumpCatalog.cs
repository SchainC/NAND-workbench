using System;
using System.Collections.Generic;
using System.Linq;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Shell
{
    public sealed class QuickJumpItem
    {
        public QuickJumpItem(
            WorkbenchPageId pageId,
            string page,
            string title,
            string group,
            string shortcut,
            string icon,
            string initials,
            string keywords)
        {
            PageId = pageId;
            Page = page ?? throw new ArgumentNullException(nameof(page));
            Title = title ?? throw new ArgumentNullException(nameof(title));
            Group = group ?? throw new ArgumentNullException(nameof(group));
            Shortcut = shortcut ?? throw new ArgumentNullException(nameof(shortcut));
            Icon = icon ?? throw new ArgumentNullException(nameof(icon));
            Initials = initials ?? throw new ArgumentNullException(nameof(initials));
            Keywords = keywords ?? throw new ArgumentNullException(nameof(keywords));
        }

        public WorkbenchPageId PageId { get; }
        public string Page { get; }
        public string Title { get; }
        public string Group { get; }
        public string Shortcut { get; }
        public string Icon { get; }
        public string Initials { get; }
        public string Keywords { get; }
    }

    public static class QuickJumpCatalog
    {
        private static readonly char[] TokenSeparators = { ' ', '\t' };

        private static readonly IReadOnlyList<QuickJumpItem> Items = new[]
        {
            new QuickJumpItem(WorkbenchPageId.Overview,   "Overview",   "总览",       "日常工作区", "Ctrl+1", "\uE80F", "zl rcgzq sy",               "overview zonglan home shouye dashboard 首页 主页 日常 工作区"),
            new QuickJumpItem(WorkbenchPageId.Todo,       "Todo",       "待办",       "日常工作区", "Ctrl+2", "\uE73A", "db rw rcgzq",               "todo daiban task renwu shixiang 任务 事项 提醒 日常 工作区"),
            new QuickJumpItem(WorkbenchPageId.Links,      "Links",      "常用网址",   "日常工作区", "Ctrl+3", "\uE71B", "cywz wz sq rcgzq",          "links url changyongwangzhi wangzhi bookmark shuqian lianjie 书签 链接 日常 工作区"),
            new QuickJumpItem(WorkbenchPageId.Usage,      "Usage",      "AI 用量",    "日常工作区", "Ctrl+4", "\uE9D2", "aiyl yl rcgzq",             "usage ai aiyongliang yongliang claude trae token cost edu feiyong 额度 费用 日常 工作区"),
            new QuickJumpItem(WorkbenchPageId.Nand,       "Nand",       "NAND 计时",  "工程工具",   "Ctrl+5", "\uE916", "nandjs ndjs js gcgj",       "nand jishi timing session eta rz rizhi shijian 日志 时间 工程 工具"),
            new QuickJumpItem(WorkbenchPageId.Bake,       "Bake",       "Bake 取样",  "工程工具",   "Ctrl+6", "\uE9CA", "bakeqy bkqy qy hk gcgj",    "bake quyang sample hongkao gaowen 烘烤 高温 工程 工具"),
            new QuickJumpItem(WorkbenchPageId.UsedBlocks, "UsedBlocks", "Block 清单", "工程工具",   "Ctrl+7", "\uE8A5", "blockqd bqd qd blk ub gcgj", "usedblocks block qingdan die ce csv huaikuai yiyong 坏块 已用 工程 工具"),
            new QuickJumpItem(WorkbenchPageId.Schedule,   "Schedule",   "项目排期",   "工程工具",   "Ctrl+8", "\uE787", "xmpq pq gt gcgj",           "schedule xiangmupaiqi paiqi gantt gante jihua richeng 甘特图 计划 日程 工程 工具"),
            new QuickJumpItem(WorkbenchPageId.Dppm,       "Dppm",       "DPPM 计算",  "工程工具",   "Ctrl+9", "\uE8EF", "dppmjs dpjs js cy gcgj",    "dppm jisuan ppm chouyang zhixin lianglv 抽样 置信 良率 工程 工具"),
            new QuickJumpItem(WorkbenchPageId.Settings,   "Settings",   "设置",       "系统",       "Ctrl+,", "\uE713", "sz pz xt",                  "settings shezhi config cfg peizhi pianhao mulu tongbu 配置 偏好 目录 同步 系统")
        };

        public static IReadOnlyList<QuickJumpItem> All => Items;

        public static int TestSubsequence(string text, string needle)
        {
            if (string.IsNullOrEmpty(needle)) return 0;
            if (string.IsNullOrEmpty(text) || needle.Length > text.Length) return -1;

            int ti = 0;
            int first = -1;
            int gaps = 0;
            for (int ni = 0; ni < needle.Length; ni++)
            {
                char ch = needle[ni];
                int idx = text.IndexOf(ch, ti);
                if (idx < 0) return -1;
                if (first < 0) first = idx;
                else gaps += idx - ti;
                ti = idx + 1;
            }

            return first * 2 + gaps;
        }

        public static int GetTokenScore(QuickJumpItem item, string token)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));

            string tok = (token ?? string.Empty).ToLowerInvariant();
            string title = item.Title.ToLowerInvariant();
            string compactTitle = title.Replace(" ", string.Empty);
            string group = item.Group.ToLowerInvariant();
            string initials = item.Initials.ToLowerInvariant();
            string keywords = item.Keywords.ToLowerInvariant();

            if (string.Equals(title, tok, StringComparison.CurrentCulture) ||
                string.Equals(compactTitle, tok, StringComparison.CurrentCulture))
            {
                return 120;
            }

            if (title.StartsWith(tok, StringComparison.CurrentCulture) ||
                compactTitle.StartsWith(tok, StringComparison.CurrentCulture))
            {
                return 105;
            }

            string[] initialParts = initials.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in initialParts)
            {
                if (string.Equals(part, tok, StringComparison.CurrentCulture)) return 102;
                if (part.StartsWith(tok, StringComparison.CurrentCulture)) return 96;
            }

            string[] keywordParts = keywords.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in keywordParts)
            {
                if (string.Equals(part, tok, StringComparison.CurrentCulture)) return 94;
                if (part.StartsWith(tok, StringComparison.CurrentCulture)) return 88;
            }

            if (title.Contains(tok, StringComparison.Ordinal) ||
                compactTitle.Contains(tok, StringComparison.Ordinal))
            {
                return 82;
            }

            if (group.Contains(tok, StringComparison.Ordinal)) return 72;
            if (keywords.Contains(tok, StringComparison.Ordinal)) return 68;

            int subTitle = TestSubsequence(compactTitle, tok);
            if (subTitle >= 0) return Math.Max(40, 62 - subTitle);

            foreach (string part in initialParts)
            {
                int subInit = TestSubsequence(part, tok);
                if (subInit >= 0) return Math.Max(36, 58 - subInit);
            }

            foreach (string part in keywordParts)
            {
                int subKw = TestSubsequence(part, tok);
                if (subKw >= 0) return Math.Max(30, 52 - subKw);
            }

            return -1;
        }

        public static IReadOnlyList<QuickJumpItem> Search(string? query)
        {
            string trimmed = query == null ? string.Empty : query.Trim().ToLowerInvariant();
            if (trimmed.Length == 0) return Items;

            string[] tokens = trimmed.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
            var scored = new List<(QuickJumpItem Item, int Score, int Order)>(Items.Count);
            for (int idx = 0; idx < Items.Count; idx++)
            {
                QuickJumpItem item = Items[idx];
                int total = 0;
                bool ok = true;
                for (int t = 0; t < tokens.Length; t++)
                {
                    int score = GetTokenScore(item, tokens[t]);
                    if (score < 0)
                    {
                        ok = false;
                        break;
                    }
                    total += score;
                }

                if (ok)
                {
                    scored.Add((item, total, idx));
                }
            }

            return scored
                .OrderByDescending(entry => entry.Score)
                .ThenBy(entry => entry.Order)
                .Select(entry => entry.Item)
                .ToList();
        }
    }
}
