using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Workbench.Links
{
    public sealed class LinkStore
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly UTF8Encoding StrictUtf8NoBom = new UTF8Encoding(false, true);

        public string StateDir { get; private set; }
        public string FilePath { get; private set; }
        public string BackupPath { get; private set; }
        public bool RecoveredFromBackup { get; private set; }
        public bool RecoveryRequired { get; private set; }
        public string LastLoadError { get; private set; }

        public LinkStore(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                throw new ArgumentException("状态目录不能为空。", "stateDir");
            }

            StateDir = Path.GetFullPath(stateDir);
            FilePath = Path.Combine(StateDir, "links.json");
            BackupPath = Path.Combine(StateDir, "links.backup.json");
            LastLoadError = string.Empty;
        }

        public List<LinkItem> Load()
        {
            RecoveredFromBackup = false;
            RecoveryRequired = false;
            LastLoadError = string.Empty;

            bool foundAny = false;
            List<string> errors = new List<string>();
            string[] candidates = new[] { FilePath, BackupPath };

            for (int c = 0; c < candidates.Length; c++)
            {
                string path = candidates[c];
                bool isBackup = (c == 1);
                if (!File.Exists(path))
                {
                    continue;
                }

                foundAny = true;
                try
                {
                    string raw = File.ReadAllText(path, StrictUtf8NoBom);
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        throw new InvalidDataException("文件为空");
                    }

                    JavaScriptSerializer serializer = new JavaScriptSerializer();
                    serializer.MaxJsonLength = int.MaxValue;
                    IDictionary<string, object> root = serializer.DeserializeObject(raw) as IDictionary<string, object>;
                    object itemsObj;
                    if (root == null || !root.TryGetValue("items", out itemsObj) || !(itemsObj is IEnumerable))
                    {
                        throw new InvalidDataException("缺少有效的 items 数组");
                    }

                    List<LinkItem> list = new List<LinkItem>();
                    int idx = 0;
                    foreach (object entry in (IEnumerable)itemsObj)
                    {
                        IDictionary<string, object> map = entry as IDictionary<string, object>;
                        if (map == null)
                        {
                            continue;
                        }

                        LinkItem item = new LinkItem
                        {
                            Id = GetString(map, "id"),
                            Name = GetString(map, "name"),
                            Url = GetString(map, "url"),
                            Group = GetString(map, "group"),
                            Note = GetString(map, "note"),
                            SortOrder = GetInt(map, "sortOrder", idx),
                            CreatedAt = GetString(map, "createdAt"),
                            UpdatedAt = GetString(map, "updatedAt")
                        };

                        if (string.IsNullOrWhiteSpace(item.Id))
                        {
                            item.Id = Guid.NewGuid().ToString("N");
                        }

                        if (!string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(item.Url))
                        {
                            list.Add(item);
                            idx++;
                        }
                    }

                    RecoveredFromBackup = isBackup;
                    if (errors.Count > 0)
                    {
                        LastLoadError = string.Join("；", errors);
                    }

                    return list;
                }
                catch (Exception ex)
                {
                    errors.Add(Path.GetFileName(path) + "：" + ex.Message);
                }
            }

            if (foundAny && errors.Count > 0)
            {
                RecoveryRequired = true;
                LastLoadError = string.Join("；", errors);
            }

            return new List<LinkItem>();
        }

        public void Save(IEnumerable<LinkItem> items)
        {
            if (RecoveryRequired)
            {
                throw new InvalidOperationException("网址数据文件和备份均无法读取，为避免覆盖原数据已暂停保存。");
            }

            Directory.CreateDirectory(StateDir);
            List<LinkItem> list = (items ?? Enumerable.Empty<LinkItem>())
                .Where(i => i != null)
                .Select(i => i.Clone())
                .ToList();

            string json = SerializeStore(list);
            string tmp = Path.Combine(StateDir, "links.json.tmp");
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }

            try
            {
                using (FileStream stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (StreamWriter writer = new StreamWriter(stream, Utf8NoBom))
                {
                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(true);
                }

                if (File.Exists(FilePath))
                {
                    string backupTarget = RecoveredFromBackup
                        ? Path.Combine(StateDir, "links.recovery-" + Guid.NewGuid().ToString("N") + ".json")
                        : BackupPath;
                    ExecuteWithRetry(() => File.Replace(tmp, FilePath, backupTarget, true));
                }
                else
                {
                    ExecuteWithRetry(() => File.Move(tmp, FilePath));
                }

                RecoveredFromBackup = false;
                RecoveryRequired = false;
            }
            catch
            {
                try
                {
                    if (File.Exists(tmp))
                    {
                        File.Delete(tmp);
                    }
                }
                catch
                {
                }

                throw;
            }
        }

        public LinkItem Upsert(LinkItem input)
        {
            if (input == null)
            {
                throw new ArgumentNullException("input");
            }

            string name = (input.Name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("请填写显示名称。");
            }

            if (name.Length > 80)
            {
                throw new ArgumentException("显示名称不能超过 80 个字符。");
            }

            string normalizedUrl;
            string urlError;
            if (!LinkValidation.TryNormalizeUrl(input.Url, out normalizedUrl, out urlError))
            {
                throw new ArgumentException(urlError);
            }

            string group = (input.Group ?? string.Empty).Trim();
            if (group.Length > 40)
            {
                throw new ArgumentException("分组名称不能超过 40 个字符。");
            }

            string note = (input.Note ?? string.Empty).Trim();
            if (note.Length > 160)
            {
                throw new ArgumentException("备注不能超过 160 个字符。");
            }

            List<LinkItem> items = Load();
            if (RecoveryRequired)
            {
                throw new InvalidOperationException("网址数据文件和备份均无法读取，为避免覆盖原数据已暂停保存。");
            }

            string nowIso = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
            string id = (input.Id ?? string.Empty).Trim();
            LinkItem existing = string.IsNullOrEmpty(id)
                ? null
                : items.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

            LinkItem saved;
            if (existing != null)
            {
                existing.Name = name;
                existing.Url = normalizedUrl;
                existing.Group = group;
                existing.Note = note;
                if (string.IsNullOrWhiteSpace(existing.CreatedAt))
                {
                    existing.CreatedAt = nowIso;
                }
                existing.UpdatedAt = nowIso;
                saved = existing.Clone();
            }
            else
            {
                int nextOrder = items.Count == 0 ? 0 : items.Max(x => x.SortOrder) + 1;
                saved = new LinkItem
                {
                    Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id,
                    Name = name,
                    Url = normalizedUrl,
                    Group = group,
                    Note = note,
                    SortOrder = nextOrder,
                    CreatedAt = nowIso,
                    UpdatedAt = nowIso
                };
                items.Add(saved);
                saved = saved.Clone();
            }

            Save(items);
            return saved;
        }

        public bool Delete(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return false;
            }

            List<LinkItem> items = Load();
            int removed = items.RemoveAll(x => string.Equals(x.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed <= 0)
            {
                return false;
            }

            Save(items);
            return true;
        }

        public int RenameGroup(string oldGroup, string newGroup)
        {
            string source = (oldGroup ?? string.Empty).Trim();
            string target = (newGroup ?? string.Empty).Trim();
            const StringComparison groupComparison = StringComparison.OrdinalIgnoreCase;
            if (source.Length == 0 || string.Equals(source, LinkItem.DefaultGroup, groupComparison))
            {
                throw new ArgumentException("默认分组「常用网址」不能重命名。");
            }

            if (target.Length == 0 || target.Length > 40)
            {
                throw new ArgumentException("请输入 1 到 40 个字符的分组名称。");
            }

            if (string.Equals(target, LinkItem.DefaultGroup, groupComparison))
            {
                throw new ArgumentException("「常用网址」是默认分组名称，请换一个名称。");
            }

            List<LinkItem> items = Load();
            if (RecoveryRequired)
            {
                throw new InvalidOperationException("网址数据文件和备份均无法读取，为避免覆盖原数据已暂停保存。");
            }

            List<LinkItem> changed = items.Where(item =>
                string.Equals(item.DisplayGroup, source, groupComparison) &&
                !string.Equals(item.Group, target, StringComparison.Ordinal)).ToList();
            if (changed.Count == 0)
            {
                return 0;
            }

            if (!string.Equals(source, target, groupComparison) &&
                items.Any(item => string.Equals(item.DisplayGroup, target, groupComparison)))
            {
                throw new ArgumentException("已有同名分组，请换一个名称。");
            }

            string nowIso = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
            foreach (LinkItem item in changed)
            {
                item.Group = target;
                item.UpdatedAt = nowIso;
            }

            Save(items);
            return changed.Count;
        }

        public bool MoveInGroup(string id, int delta)
        {
            if (string.IsNullOrWhiteSpace(id) || delta == 0)
            {
                return false;
            }

            List<LinkItem> items = Load();
            items = items
                .Select((item, idx) => new { Item = item, Index = idx })
                .OrderBy(x => x.Item.SortOrder)
                .ThenBy(x => x.Index)
                .Select(x => x.Item)
                .ToList();
            for (int i = 0; i < items.Count; i++)
            {
                items[i].SortOrder = i;
            }

            LinkItem target = items.FirstOrDefault(x => string.Equals(x.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                return false;
            }

            string targetGroup = target.DisplayGroup;
            List<LinkItem> groupItems = items
                .Where(x => string.Equals(x.DisplayGroup, targetGroup, StringComparison.OrdinalIgnoreCase))
                .ToList();

            int currentPos = groupItems.IndexOf(target);
            int nextPos = currentPos + (delta < 0 ? -1 : 1);
            if (currentPos < 0 || nextPos < 0 || nextPos >= groupItems.Count)
            {
                return false;
            }

            int tempOrder = groupItems[currentPos].SortOrder;
            groupItems[currentPos].SortOrder = groupItems[nextPos].SortOrder;
            groupItems[nextPos].SortOrder = tempOrder;
            groupItems[currentPos].UpdatedAt = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
            groupItems[nextPos].UpdatedAt = groupItems[currentPos].UpdatedAt;

            Save(items);
            return true;
        }

        public List<string> GetGroupNames(IEnumerable<LinkItem> items)
        {
            List<string> groups = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (items == null)
            {
                return groups;
            }

            foreach (LinkItem item in items)
            {
                if (item == null)
                {
                    continue;
                }

                string group = item.DisplayGroup;
                if (seen.Add(group))
                {
                    groups.Add(group);
                }
            }

            return groups;
        }

        public List<LinkGroupSection> BuildGroups(IEnumerable<LinkItem> items, string query)
        {
            List<LinkGroupSection> result = new List<LinkGroupSection>();
            if (items == null)
            {
                return result;
            }

            string q = (query ?? string.Empty).Trim();
            Dictionary<string, List<LinkItem>> grouped = new Dictionary<string, List<LinkItem>>(StringComparer.OrdinalIgnoreCase);
            List<string> order = new List<string>();

            var ordered = items
                .Where(i => i != null)
                .Select((item, idx) => new { Item = item, Index = idx })
                .OrderBy(x => x.Item.SortOrder)
                .ThenBy(x => x.Index);

            foreach (var entry in ordered)
            {
                LinkItem item = entry.Item;
                if (!MatchesQuery(item, q))
                {
                    continue;
                }

                string groupKey = item.DisplayGroup;
                List<LinkItem> bucket;
                if (!grouped.TryGetValue(groupKey, out bucket))
                {
                    bucket = new List<LinkItem>();
                    grouped[groupKey] = bucket;
                    order.Add(groupKey);
                }

                bucket.Add(item.Clone());
            }

            foreach (string key in order)
            {
                result.Add(new LinkGroupSection(key, grouped[key]));
            }

            return result;
        }

        private static bool MatchesQuery(LinkItem item, string query)
        {
            if (string.IsNullOrEmpty(query))
            {
                return true;
            }

            return ContainsIgnoreCase(item.Name, query) ||
                   ContainsIgnoreCase(item.Url, query) ||
                   ContainsIgnoreCase(item.DisplayHost, query) ||
                   ContainsIgnoreCase(item.DisplayGroup, query) ||
                   ContainsIgnoreCase(item.Note, query);
        }

        private static bool ContainsIgnoreCase(string source, string value)
        {
            return !string.IsNullOrEmpty(source) &&
                   source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetString(IDictionary<string, object> map, string key)
        {
            object val;
            if (!map.TryGetValue(key, out val) || val == null)
            {
                return string.Empty;
            }

            return Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        private static int GetInt(IDictionary<string, object> map, string key, int fallback)
        {
            object val;
            if (!map.TryGetValue(key, out val) || val == null)
            {
                return fallback;
            }

            try
            {
                return Convert.ToInt32(val, CultureInfo.InvariantCulture);
            }
            catch
            {
                return fallback;
            }
        }

        private static void ExecuteWithRetry(Action action)
        {
            const int maxAttempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < maxAttempts)
                {
                    Thread.Sleep(30 * attempt);
                }
            }
        }

        private static string SerializeStore(IList<LinkItem> items)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"version\": 1,");
            sb.Append("  \"items\": [");
            if (items.Count == 0)
            {
                sb.AppendLine("]");
                sb.Append("}");
                return sb.ToString();
            }

            sb.AppendLine();
            for (int i = 0; i < items.Count; i++)
            {
                LinkItem item = items[i];
                sb.AppendLine("    {");
                sb.Append("      \"id\": "); AppendJsonString(sb, item.Id); sb.AppendLine(",");
                sb.Append("      \"name\": "); AppendJsonString(sb, item.Name); sb.AppendLine(",");
                sb.Append("      \"url\": "); AppendJsonString(sb, item.Url); sb.AppendLine(",");
                sb.Append("      \"group\": "); AppendJsonString(sb, item.Group); sb.AppendLine(",");
                sb.Append("      \"note\": "); AppendJsonString(sb, item.Note); sb.AppendLine(",");
                sb.Append("      \"sortOrder\": "); sb.Append(item.SortOrder.ToString(CultureInfo.InvariantCulture)); sb.AppendLine(",");
                sb.Append("      \"createdAt\": "); AppendJsonString(sb, item.CreatedAt); sb.AppendLine(",");
                sb.Append("      \"updatedAt\": "); AppendJsonString(sb, item.UpdatedAt); sb.AppendLine();
                sb.Append(i < items.Count - 1 ? "    }," : "    }");
                sb.AppendLine();
            }

            sb.AppendLine("  ]");
            sb.Append("}");
            return sb.ToString();
        }

        private static void AppendJsonString(StringBuilder sb, string value)
        {
            sb.Append('"');
            if (!string.IsNullOrEmpty(value))
            {
                foreach (char ch in value)
                {
                    switch (ch)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (ch < 32)
                            {
                                sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)ch);
                            }
                            else
                            {
                                sb.Append(ch);
                            }
                            break;
                    }
                }
            }
            sb.Append('"');
        }
    }
}
