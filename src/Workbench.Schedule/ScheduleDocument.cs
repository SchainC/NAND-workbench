using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;

namespace Workbench.Schedule
{
    // A new snapshot is published only after all dependent rows have been validated.
    public sealed class ScheduleDocument
    {
        private const int HistoryLimit = 50;
        private readonly List<SchedulePlan> history = new List<SchedulePlan>();
        private readonly List<string> paths = new List<string>();
        private int cursor;
        public SchedulePlan Plan { get { return history[cursor]; } }
        public string CurrentPath
        {
            get { return paths[cursor]; }
            set { paths[cursor] = value; }
        }
        public ScheduledRow[] Rows { get; private set; }
        public bool CanUndo { get { return cursor > 0; } }
        public bool CanRedo { get { return cursor + 1 < history.Count; } }

        public ScheduleDocument(SchedulePlan initial, string path = null)
        {
            Rows = Validate(initial);
            history.Add(initial);
            paths.Add(path);
        }

        internal static ScheduledRow[] Validate(SchedulePlan input)
        {
            var rows = ScheduleEngine.Calculate(input);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in input.Rows)
            {
                if (String.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id))
                    throw new InvalidDataException("项目编号缺失或重复。");
                if (item.Color == null || !Regex.IsMatch(item.Color, @"\A#[0-9A-Fa-f]{6}\z"))
                    throw new InvalidDataException("颜色值应为 #RRGGBB。");
                if (item.Name.Length > 128 || (item.Note ?? "").Length > 300)
                    throw new InvalidDataException("项目名称最多 128 字，备注最多 300 字。");
            }
            if (input.Name.Length > 100) throw new InvalidDataException("排期名称最多 100 字。");
            return rows;
        }

        public void Apply(SchedulePlan next, bool replacePlan, string path = null)
        {
            var calculated = Validate(next);
            if (!replacePlan && Rows.Any(r => r.Row.Locked))
            {
                var byId = calculated.ToDictionary(r => r.Row.Id);
                foreach (var original in Rows.Where(r => r.Row.Locked))
                {
                    ScheduledRow updated;
                    if (!byId.TryGetValue(original.Row.Id, out updated) || !updated.Dates.SequenceEqual(original.Dates))
                        throw new InvalidOperationException("请先解除日期锁定再操作。项目 " + original.Row.Name);
                }
            }
            string nextPath = replacePlan ? path : paths[cursor];
            history.RemoveRange(cursor + 1, history.Count - cursor - 1);
            paths.RemoveRange(cursor + 1, paths.Count - cursor - 1);
            history.Add(next);
            paths.Add(nextPath);
            if (history.Count > HistoryLimit + 1)
            {
                history.RemoveAt(0);
                paths.RemoveAt(0);
            }
            cursor = history.Count - 1;
            Rows = calculated;
        }

        public void ClearPath(string path)
        {
            if (String.IsNullOrEmpty(path)) return;
            for (int i = 0; i < paths.Count; i++)
                if (String.Equals(paths[i], path, StringComparison.OrdinalIgnoreCase)) paths[i] = null;
        }

        public void Undo() { if (CanUndo) Rows = ScheduleEngine.Calculate(history[--cursor]); }
        public void Redo() { if (CanRedo) Rows = ScheduleEngine.Calculate(history[++cursor]); }

        internal static readonly string[] Palette = {
            "#2779D9", "#159D82", "#EC9440", "#8962C9", "#DD627F", "#299AB9",
            "#799A37", "#D3A222", "#435997", "#B16544", "#C656B3", "#687A91"
        };

        internal static ScheduleRow Append(SchedulePlan target, string name, int days)
        {
            var item = new ScheduleRow {
                Name = name, Days = days, FixedDate = target.Start,
                StartMode = target.Rows.Count == 0 ? StartMode.Plan : StartMode.AfterPrevious,
                Color = Palette[target.Rows.Count % Palette.Length]
            };
            target.Rows.Add(item);
            return item;
        }

        public static SchedulePlan Paste(SchedulePlan original, string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length > 200000)
                throw new ArgumentException("请复制项目名称、天数两列，每个项目一行。");
            SchedulePlan next = original.Clone();
            var lines = text.Split(new [] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                var match = Regex.Match(line, @"^(.+?)\s+([0-9]{1,4})\s*天?$");
                int days;
                if (!match.Success || match.Groups[1].Value.Contains("\t") ||
                    !Int32.TryParse(match.Groups[2].Value, out days) || days < 1)
                    throw new FormatException(String.Format("第 {0} 行格式不正确，请按「项目名称 + 制表符 + 正整数天数」粘贴。", i + 1));
                Append(next, match.Groups[1].Value.Trim(), days);
                if (next.Rows.Count > ScheduleEngine.MaxRows) throw new ArgumentException("排期最多 500 项。");
            }
            return next;
        }

        public static SchedulePlan Example(DateTime start)
        {
            var plan = new SchedulePlan { Name = "NAND 可靠性测试", Start = start.Date };
            string[] names = { "PE Cycle", "Read disturb", "Media Scan", "Cross Temp", "IVS", "APL", "Pre-erase", "整合报告" };
            int[] days = { 4, 8, 7, 5, 6, 4, 4, 3 };
            for (int i = 0; i < names.Length; i++) Append(plan, names[i], days[i]);
            plan.Rows[0].Calendar = CalendarMode.Continuous;
            plan.Rows[2].StartMode = StartMode.WithPrevious;
            plan.Rows[2].Calendar = CalendarMode.Continuous;
            return plan;
        }

        public static SchedulePlan FromTemplate(SchedulePlan source, DateTime start)
        {
            var result = source.Clone();
            int shift = (start.Date - source.Start.Date).Days;
            result.Start = start.Date;
            foreach (var row in result.Rows)
            {
                row.Id = Guid.NewGuid().ToString("N");
                if (row.StartMode == StartMode.Fixed) row.FixedDate = row.FixedDate.Date.AddDays(shift);
            }
            // Exceptions are real calendar dates, not offsets from the project start.
            return result;
        }
    }

    internal sealed class ScheduleStore
    {
        private readonly string directory;
        public string Draft { get { return Path.Combine(directory, "current.json"); } }
        public ScheduleStore(string stateDir) { directory = Path.Combine(stateDir, "schedules"); }

        // Store date-only values as ISO strings, without a local time-zone conversion.
        private static DataContractJsonSerializer Serializer()
        {
            return new DataContractJsonSerializer(typeof(SchedulePlan),
                new DataContractJsonSerializerSettings {
                    DateTimeFormat = new DateTimeFormat("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    MaxItemsInObjectGraph = 30000
                });
        }

        public SchedulePlan Read(string path)
        {
            using (var input = File.OpenRead(path))
            {
                if (input.Length > 4 * 1024 * 1024) throw new InvalidDataException("排期文件过大。");
                var plan = (SchedulePlan)Serializer().ReadObject(input);
                ScheduleDocument.Validate(plan);
                return plan;
            }
        }

        public IEnumerable<string> Files(bool templates)
        {
            if (!Directory.Exists(directory)) return Enumerable.Empty<string>();
            return Directory.GetFiles(directory, templates ? "template-*.json" : "plan-*.json")
                .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                .ThenByDescending(path => path, StringComparer.Ordinal);
        }

        private static byte[] SerializeBytes(SchedulePlan plan)
        {
            using (var memory = new MemoryStream())
            {
                Serializer().WriteObject(memory, plan);
                return memory.ToArray();
            }
        }

        public bool ContentEquals(SchedulePlan plan, string path)
        {
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                byte[] expected = SerializeBytes(plan);
                var info = new FileInfo(path);
                if (info.Length != expected.Length) return false;
                byte[] actual = File.ReadAllBytes(path);
                if (actual.Length != expected.Length) return false;
                for (int i = 0; i < expected.Length; i++) if (actual[i] != expected[i]) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        public string FindIdentical(SchedulePlan plan, bool template)
        {
            byte[] expected = SerializeBytes(plan);
            foreach (var path in Files(template))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length != expected.Length) continue;
                    byte[] actual = File.ReadAllBytes(path);
                    if (actual.Length != expected.Length) continue;
                    bool same = true;
                    for (int i = 0; i < expected.Length; i++) if (actual[i] != expected[i]) { same = false; break; }
                    if (same) return path;
                }
                catch (Exception) { }
            }
            return null;
        }

        public string SaveCopy(SchedulePlan plan, bool template)
        {
            var name = (template ? "template-" : "plan-") + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".json";
            var path = Path.Combine(directory, name);
            Write(plan, path);
            return path;
        }

        public void SaveTo(SchedulePlan plan, string path) { Write(plan, path); }

        public void SaveDraft(SchedulePlan plan) { Write(plan, Draft); }

        public void Delete(string path)
        {
            if (String.IsNullOrEmpty(path)) return;
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".bak")) File.Delete(path + ".bak");
        }

        private void Write(SchedulePlan plan, string path)
        {
            Directory.CreateDirectory(directory);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    Serializer().WriteObject(stream, plan);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
