using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

// Replaced by real Core DI in M1.3
namespace Workbench.Desktop.Shell
{
    // Replaced by real Core DI in M1.3
    internal sealed class DefaultPreferencesStore : IPreferencesStore
    {
        private readonly object _sync = new object();
        private UserPreferences _current = new UserPreferences();

        public DefaultPreferencesStore(string stateDir)
        {
            FilePath = Path.Combine(stateDir, "preferences.json");
        }

        public string FilePath { get; }

        public UserPreferences Load()
        {
            lock (_sync)
            {
                return _current.Clone();
            }
        }

        public void Save(UserPreferences preferences)
        {
            if (preferences == null)
            {
                throw new ArgumentNullException(nameof(preferences));
            }

            lock (_sync)
            {
                _current = preferences.Clone();
            }
        }
    }

    // Replaced by real Core DI in M1.3
    internal sealed class DefaultLinkStore : ILinkStore
    {
        private readonly object _sync = new object();
        private readonly List<LinkItem> _items = new List<LinkItem>();
        private readonly DefaultLinkUrlValidator _validator = new DefaultLinkUrlValidator();

        public DefaultLinkStore(string stateDir, bool seedSamples)
        {
            StateDir = stateDir;
            FilePath = Path.Combine(stateDir, "links.json");
            BackupPath = FilePath + ".bak";
            LastLoadError = string.Empty;
            LastLoadErrorKind = LinkLoadErrorKind.None;

            if (seedSamples)
            {
                AddSeed("工作台文档中心", "https://docs.example.com/", LinkItem.DefaultGroup, "内部文档入口");
                AddSeed("代码仓库", "https://github.com/", LinkItem.DefaultGroup, "");
                AddSeed("CI 构建看板", "https://ci.example.com/pipelines", "研发工具", "每日构建状态");
                AddSeed("缺陷追踪", "https://issues.example.com/", "研发工具", "");
            }
        }

        public string StateDir { get; }
        public string FilePath { get; }
        public string BackupPath { get; }
        public bool RecoveredFromBackup { get; internal set; }
        public bool RecoveryRequired { get; internal set; }
        public string LastLoadError { get; internal set; }
        public LinkLoadErrorKind LastLoadErrorKind { get; internal set; }

        private void AddSeed(string name, string url, string group, string note)
        {
            _items.Add(new LinkItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Url = url,
                Group = group,
                Note = note,
                SortOrder = _items.Count,
                CreatedAt = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture),
                UpdatedAt = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture)
            });
        }

        private void EnsureWritable()
        {
            if (RecoveryRequired)
            {
                throw new InvalidOperationException("网址数据文件恢复前处于只读保护状态，已拒绝写入。");
            }
        }

        public List<LinkItem> Load()
        {
            lock (_sync)
            {
                return _items.Select(i => i.Clone()).ToList();
            }
        }

        public void Save(IEnumerable<LinkItem> items)
        {
            lock (_sync)
            {
                EnsureWritable();
                _items.Clear();
                int order = 0;
                foreach (LinkItem item in items ?? Enumerable.Empty<LinkItem>())
                {
                    if (item == null) continue;
                    LinkItem copy = item.Clone();
                    if (string.IsNullOrWhiteSpace(copy.Id)) copy.Id = Guid.NewGuid().ToString("N");
                    copy.SortOrder = order++;
                    _items.Add(copy);
                }
            }
        }

        public LinkItem Upsert(LinkItem input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            lock (_sync)
            {
                EnsureWritable();
                string name = (input.Name ?? string.Empty).Trim();
                if (name.Length == 0) throw new ArgumentException("请填写显示名称。");
                if (!_validator.TryNormalizeUrl(input.Url, out string normalized, out string error))
                {
                    throw new ArgumentException(error);
                }

                string group = (input.Group ?? string.Empty).Trim();
                string nowIso = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
                LinkItem? existing = string.IsNullOrEmpty(input.Id)
                    ? null
                    : _items.FirstOrDefault(i => string.Equals(i.Id, input.Id, StringComparison.Ordinal));

                if (existing != null)
                {
                    existing.Name = name;
                    existing.Url = normalized;
                    existing.Group = group;
                    existing.Note = input.Note ?? string.Empty;
                    existing.UpdatedAt = nowIso;
                    return existing.Clone();
                }

                int nextOrder = _items.Count == 0 ? 0 : _items.Max(i => i.SortOrder) + 1;
                var created = new LinkItem
                {
                    Id = string.IsNullOrWhiteSpace(input.Id) ? Guid.NewGuid().ToString("N") : input.Id,
                    Name = name,
                    Url = normalized,
                    Group = group,
                    Note = input.Note ?? string.Empty,
                    SortOrder = nextOrder,
                    CreatedAt = string.IsNullOrEmpty(input.CreatedAt) ? nowIso : input.CreatedAt,
                    UpdatedAt = nowIso
                };
                _items.Add(created);
                return created.Clone();
            }
        }

        public bool Delete(string id)
        {
            lock (_sync)
            {
                EnsureWritable();
                int removed = _items.RemoveAll(i => string.Equals(i.Id, id, StringComparison.Ordinal));
                return removed > 0;
            }
        }

        public int RenameGroup(string oldGroup, string newGroup)
        {
            lock (_sync)
            {
                EnsureWritable();
                string source = (oldGroup ?? string.Empty).Trim();
                string target = (newGroup ?? string.Empty).Trim();
                if (source.Length == 0 || string.Equals(source, LinkItem.DefaultGroup, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("默认分组「常用网址」不能重命名。");
                }
                if (target.Length == 0 || target.Length > 40)
                {
                    throw new ArgumentException("请输入 1 到 40 个字符的分组名称。");
                }
                if (string.Equals(target, LinkItem.DefaultGroup, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("「常用网址」是默认分组名称，请换一个名称。");
                }

                List<LinkItem> changed = _items.Where(item =>
                    string.Equals(item.DisplayGroup, source, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(item.Group, target, StringComparison.Ordinal)).ToList();
                if (changed.Count == 0) return 0;

                if (!string.Equals(source, target, StringComparison.OrdinalIgnoreCase) &&
                    _items.Any(item => string.Equals(item.DisplayGroup, target, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException("已有同名分组，请换一个名称。");
                }

                string nowIso = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
                foreach (LinkItem item in changed)
                {
                    item.Group = target;
                    item.UpdatedAt = nowIso;
                }
                return changed.Count;
            }
        }

        public bool MoveInGroup(string id, int delta)
        {
            lock (_sync)
            {
                EnsureWritable();
                LinkItem? targetItem = _items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal));
                if (targetItem == null || delta == 0) return false;

                string group = targetItem.DisplayGroup;
                List<LinkItem> groupItems = _items
                    .Where(i => string.Equals(i.DisplayGroup, group, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(i => i.SortOrder)
                    .ToList();

                int index = groupItems.FindIndex(i => string.Equals(i.Id, id, StringComparison.Ordinal));
                int nextIndex = index + delta;
                if (index < 0 || nextIndex < 0 || nextIndex >= groupItems.Count) return false;

                LinkItem tmp = groupItems[index];
                groupItems[index] = groupItems[nextIndex];
                groupItems[nextIndex] = tmp;
                string nowIso = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
                for (int i = 0; i < groupItems.Count; i++)
                {
                    groupItems[i].SortOrder = i;
                    groupItems[i].UpdatedAt = nowIso;
                }
                return true;
            }
        }

        public List<string> GetGroupNames(IEnumerable<LinkItem>? items)
        {
            IEnumerable<LinkItem> source = items ?? Load();
            var groups = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LinkItem item in source)
            {
                if (item == null) continue;
                if (seen.Add(item.DisplayGroup)) groups.Add(item.DisplayGroup);
            }
            return groups;
        }

        public List<LinkGroupSection> BuildGroups(IEnumerable<LinkItem>? items, string? query)
        {
            var result = new List<LinkGroupSection>();
            if (items == null) return result;

            string q = (query ?? string.Empty).Trim();
            var grouped = new Dictionary<string, List<LinkItem>>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();

            var ordered = items
                .Where(i => i != null)
                .Select((item, idx) => new { Item = item, Index = idx })
                .OrderBy(x => x.Item.SortOrder)
                .ThenBy(x => x.Index);

            foreach (var entry in ordered)
            {
                LinkItem item = entry.Item;
                if (!MatchesQuery(item, q)) continue;

                string groupKey = item.DisplayGroup;
                if (!grouped.TryGetValue(groupKey, out List<LinkItem>? bucket))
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

        private static bool MatchesQuery(LinkItem item, string q)
        {
            if (q.Length == 0) return true;
            return (item.Name ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   (item.Url ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   item.DisplayGroup.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   (item.Note ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    // Replaced by real Core DI in M1.3
    internal sealed class DefaultLinkUrlValidator : ILinkUrlValidator
    {
        public bool TryNormalizeUrl(string? rawUrl, out string normalized, out string error)
        {
            normalized = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                error = "请填写网址链接。";
                return false;
            }

            string trimmed = rawUrl.Trim();
            foreach (char ch in trimmed)
            {
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    error = "网址不能包含空格或控制字符。";
                    return false;
                }
            }

            string candidate = trimmed;
            if (trimmed.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                    trimmed.StartsWith("//", StringComparison.Ordinal) ||
                    (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'))
                {
                    error = "仅支持 http:// 或 https:// 网址链接。";
                    return false;
                }

                int slashIdx = trimmed.IndexOfAny(new[] { '/', '?', '#' });
                string authority = slashIdx >= 0 ? trimmed.Substring(0, slashIdx) : trimmed;
                int colonIdx = authority.IndexOf(':');
                if (colonIdx >= 0)
                {
                    string portText = authority.Substring(colonIdx + 1);
                    if (colonIdx == 0 || !int.TryParse(portText, out int port) || port < 1 || port > 65535)
                    {
                        error = "仅支持 http:// 或 https:// 网址链接。";
                        return false;
                    }
                }

                candidate = "https://" + trimmed;
            }

            if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri))
            {
                error = "网址格式无效，请检查后重试。";
                return false;
            }

            bool isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
            bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            if ((!isHttp && !isHttps) || string.IsNullOrWhiteSpace(uri.Host))
            {
                error = "仅支持 http:// 或 https:// 网址链接。";
                return false;
            }

            normalized = uri.AbsoluteUri;
            return true;
        }

        public string SanitizeUrlForLog(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
            {
                string host = uri.IsDefaultPort ? uri.Host : uri.Host + ":" + uri.Port;
                return uri.Scheme + "://" + host + (uri.AbsolutePath == "/" ? string.Empty : uri.AbsolutePath);
            }
            return url.Trim();
        }
    }

    // Replaced by real Core DI in M1.3
    internal sealed class DefaultLinkLauncher : ILinkLauncher
    {
        private readonly ConcurrentQueue<LinkLaunchResult> _results = new ConcurrentQueue<LinkLaunchResult>();
        private readonly DefaultLinkUrlValidator _validator = new DefaultLinkUrlValidator();
        private long _seq;
        private int _pendingCount;
        private int _disposed;

        public bool HasPendingWork => Volatile.Read(ref _pendingCount) > 0 || !_results.IsEmpty;
        public bool IsWorkerAlive => Volatile.Read(ref _pendingCount) > 0;
        public long LastRequestSeq => Interlocked.Read(ref _seq);

        public bool EnqueueOpenUrl(string rawUrl, string displayName, out long requestSeq, out string error)
        {
            requestSeq = Interlocked.Increment(ref _seq);
            error = string.Empty;
            if (Volatile.Read(ref _disposed) != 0)
            {
                error = "启动器已释放。";
                return false;
            }
            if (!_validator.TryNormalizeUrl(rawUrl, out string normalized, out string validationError))
            {
                error = validationError;
                return false;
            }

            long seq = requestSeq;
            string name = string.IsNullOrWhiteSpace(displayName) ? normalized : displayName;
            string target = _validator.SanitizeUrlForLog(normalized);
            Interlocked.Increment(ref _pendingCount);
            Task.Run(() =>
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(normalized) { UseShellExecute = true };
                    using Process? proc = Process.Start(psi);
                    _results.Enqueue(new LinkLaunchResult
                    {
                        RequestSeq = seq,
                        Kind = LinkLaunchKind.Url,
                        DisplayName = name,
                        SanitizedTarget = target,
                        Status = LinkLaunchStatus.Succeeded,
                        Message = string.Empty
                    });
                }
                catch (Exception ex)
                {
                    _results.Enqueue(new LinkLaunchResult
                    {
                        RequestSeq = seq,
                        Kind = LinkLaunchKind.Url,
                        DisplayName = name,
                        SanitizedTarget = target,
                        Status = LinkLaunchStatus.Failed,
                        Message = "无法打开，请检查默认浏览器设置：" + ex.Message
                    });
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingCount);
                }
            });
            return true;
        }

        public bool EnqueueOpenDataFolder(string filePath, string stateDir, out long requestSeq, out string error)
        {
            requestSeq = Interlocked.Increment(ref _seq);
            error = string.Empty;
            if (Volatile.Read(ref _disposed) != 0)
            {
                error = "启动器已释放。";
                return false;
            }

            long seq = requestSeq;
            Interlocked.Increment(ref _pendingCount);
            Task.Run(() =>
            {
                try
                {
                    LinkLaunchResult result;
                    if (!Directory.Exists(stateDir))
                    {
                        result = new LinkLaunchResult
                        {
                            RequestSeq = seq,
                            Kind = LinkLaunchKind.DataFolder,
                            DisplayName = "数据目录",
                            SanitizedTarget = stateDir,
                            Status = LinkLaunchStatus.InfoMissingDir,
                            Message = "数据目录不存在：" + stateDir
                        };
                    }
                    else
                    {
                        ProcessStartInfo psi = new ProcessStartInfo("explorer.exe", "\"" + stateDir + "\"") { UseShellExecute = true };
                        using Process? proc = Process.Start(psi);
                        bool fileExists = File.Exists(filePath);
                        result = new LinkLaunchResult
                        {
                            RequestSeq = seq,
                            Kind = LinkLaunchKind.DataFolder,
                            DisplayName = "数据目录",
                            SanitizedTarget = stateDir,
                            Status = fileExists ? LinkLaunchStatus.Succeeded : LinkLaunchStatus.InfoMissingFile,
                            Message = fileExists ? "已打开数据目录" : "已打开数据目录（links.json 尚未生成）"
                        };
                    }
                    _results.Enqueue(result);
                }
                catch (Exception ex)
                {
                    _results.Enqueue(new LinkLaunchResult
                    {
                        RequestSeq = seq,
                        Kind = LinkLaunchKind.DataFolder,
                        DisplayName = "数据目录",
                        SanitizedTarget = stateDir,
                        Status = LinkLaunchStatus.Failed,
                        Message = "打开数据目录失败：" + ex.Message
                    });
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingCount);
                }
            });
            return true;
        }

        public List<LinkLaunchResult> DrainResults()
        {
            var list = new List<LinkLaunchResult>();
            while (_results.TryDequeue(out LinkLaunchResult? item))
            {
                if (item != null) list.Add(item);
            }
            return list;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
        }
    }

    // Replaced by real Core DI in M1.3
    internal sealed class DefaultLinkLayoutPlanner : ILinkLayoutPlanner
    {
        public int CalculateAvailableColumns(double viewportWidth)
        {
            if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0.0) return 2;
            if (viewportWidth >= 1080.0) return 3;
            if (viewportWidth < 580.0) return 1;
            return 2;
        }

        public LinkLayoutResult Build(IList<LinkGroupSection>? sections, int availableColumns, bool isFiltered)
        {
            int availCols = availableColumns < 1 ? 1 : availableColumns;
            var cards = new List<LinkGroupCardView>();
            int shownCount = 0;

            if (sections != null)
            {
                foreach (LinkGroupSection? sec in sections)
                {
                    if (sec == null || sec.Items == null || sec.Items.Count == 0) continue;
                    List<LinkItem> validItems = sec.Items.Where(i => i != null).ToList();
                    if (validItems.Count == 0) continue;

                    string groupName = string.IsNullOrWhiteSpace(sec.GroupName) ? LinkItem.DefaultGroup : sec.GroupName.Trim();
                    var rows = new List<LinkRowView>(validItems.Count);
                    for (int i = 0; i < validItems.Count; i++)
                    {
                        LinkItem item = validItems[i];
                        rows.Add(new LinkRowView(
                            item.Id,
                            item.Name,
                            item.Url,
                            item.DisplayHost,
                            item.DisplayGroup,
                            item.Note,
                            item.Monogram,
                            (i % 2) == 1,
                            !isFiltered && i > 0,
                            !isFiltered && i < (validItems.Count - 1)));
                    }

                    cards.Add(new LinkGroupCardView(groupName, rows));
                    shownCount += validItems.Count;
                }
            }

            if (cards.Count == 0)
            {
                var emptyColumns = new List<LinkColumnView>();
                return new LinkLayoutResult(availCols, 0, 0, 0, isFiltered, ComputeSignature(0, isFiltered, emptyColumns), emptyColumns);
            }

            int actualCols = Math.Min(availCols, cards.Count);
            var buckets = new List<LinkGroupCardView>[actualCols];
            int[] weights = new int[actualCols];
            for (int c = 0; c < actualCols; c++) buckets[c] = new List<LinkGroupCardView>();

            for (int i = 0; i < cards.Count; i++)
            {
                int bestCol = 0;
                for (int c = 1; c < actualCols; c++)
                {
                    if (weights[c] < weights[bestCol]) bestCol = c;
                }
                buckets[bestCol].Add(cards[i]);
                weights[bestCol] += 2 + cards[i].ItemCount;
            }

            var columns = new List<LinkColumnView>(actualCols);
            for (int c = 0; c < actualCols; c++)
            {
                columns.Add(new LinkColumnView(c, buckets[c], weights[c], c == actualCols - 1));
            }

            return new LinkLayoutResult(availCols, actualCols, cards.Count, shownCount, isFiltered,
                ComputeSignature(actualCols, isFiltered, columns), columns);
        }

        private static string ComputeSignature(int actualColumns, bool isFiltered, IList<LinkColumnView> columns)
        {
            var sb = new StringBuilder(512);
            AppendField(sb, actualColumns.ToString(CultureInfo.InvariantCulture));
            AppendField(sb, isFiltered ? "1" : "0");
            for (int c = 0; c < columns.Count; c++)
            {
                LinkColumnView col = columns[c];
                AppendField(sb, col.ColumnIndex.ToString(CultureInfo.InvariantCulture));
                AppendField(sb, col.Cards.Count.ToString(CultureInfo.InvariantCulture));
                for (int g = 0; g < col.Cards.Count; g++)
                {
                    LinkGroupCardView card = col.Cards[g];
                    AppendField(sb, card.GroupName);
                    AppendField(sb, card.CanRename ? "1" : "0");
                    AppendField(sb, card.ItemCount.ToString(CultureInfo.InvariantCulture));
                    for (int r = 0; r < card.Rows.Count; r++)
                    {
                        LinkRowView row = card.Rows[r];
                        AppendField(sb, row.Id);
                        AppendField(sb, row.Name);
                        AppendField(sb, row.Url);
                        AppendField(sb, row.DisplayHost);
                        AppendField(sb, row.DisplayGroup);
                        AppendField(sb, row.Note);
                        AppendField(sb, row.Monogram);
                        AppendField(sb, row.IsAlternateRow ? "1" : "0");
                        AppendField(sb, row.CanMoveUp ? "1" : "0");
                        AppendField(sb, row.CanMoveDown ? "1" : "0");
                    }
                }
            }

            using SHA256 sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
            char[] hex = new char[hash.Length * 2];
            const string digits = "0123456789abcdef";
            for (int i = 0; i < hash.Length; i++)
            {
                int b = hash[i];
                hex[i * 2] = digits[b >> 4];
                hex[i * 2 + 1] = digits[b & 0x0F];
            }
            return new string(hex);
        }

        private static void AppendField(StringBuilder sb, string value)
        {
            string s = value ?? string.Empty;
            sb.Append(s.Length.ToString(CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(s);
            sb.Append(';');
        }
    }

    // Replaced by real Core DI in M1.3
    internal sealed class DefaultTaskRowSync : ITaskRowSync
    {
        public TaskRowSyncResult Sync(BatchObservableCollection<TaskRowItem> target, IList<TaskRowItem> desired)
        {
            return Sync(target, desired, 60, 200);
        }

        public TaskRowSyncResult Sync(BatchObservableCollection<TaskRowItem> target, IList<TaskRowItem> desired, int resetThresholdRatioPct, int resetMinCount)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            desired ??= Array.Empty<TaskRowItem>();

            if (target.Count == 0)
            {
                if (desired.Count == 0)
                {
                    return new TaskRowSyncResult(TaskRowSyncMode.NoOp, 0, 0, 0, 0, 0, 0, 0, 0);
                }
                target.ReplaceAll(CloneList(desired));
                return new TaskRowSyncResult(TaskRowSyncMode.BatchReset, desired.Count, 0, 0, 0, 0, 0, 0, desired.Count);
            }

            int common = 0;
            var desiredIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (TaskRowItem d in desired)
            {
                if (d != null) desiredIds.Add(d.Id);
            }
            foreach (TaskRowItem t in target)
            {
                if (desiredIds.Contains(t.Id)) common++;
            }

            int positionalMatches = 0;
            int minCount = Math.Min(target.Count, desired.Count);
            for (int i = 0; i < minCount; i++)
            {
                if (string.Equals(target[i].Id, desired[i]?.Id, StringComparison.Ordinal)) positionalMatches++;
            }

            int displaced = minCount - positionalMatches;
            bool useReset = target.Count >= Math.Max(1, resetMinCount) &&
                            (displaced * 100 >= resetThresholdRatioPct * Math.Max(1, minCount));
            if (useReset)
            {
                int oldCount = target.Count;
                target.ReplaceAll(CloneList(desired));
                return new TaskRowSyncResult(TaskRowSyncMode.BatchReset, Math.Max(0, desired.Count - common),
                    Math.Max(0, oldCount - common), 0, 0, 0, displaced, common, desired.Count);
            }

            var keepIds = new HashSet<string>(desiredIds, StringComparer.Ordinal);
            int removed = 0;
            for (int i = target.Count - 1; i >= 0; i--)
            {
                if (!keepIds.Contains(target[i].Id))
                {
                    target.RemoveAt(i);
                    removed++;
                }
            }

            int added = 0;
            int moved = 0;
            int updatedItems = 0;
            int changedFields = 0;
            for (int i = 0; i < desired.Count; i++)
            {
                TaskRowItem want = desired[i];
                if (want == null) continue;
                if (i < target.Count && string.Equals(target[i].Id, want.Id, StringComparison.Ordinal))
                {
                    int ch = target[i].CopyFrom(want);
                    if (ch > 0)
                    {
                        updatedItems++;
                        changedFields += ch;
                    }
                    continue;
                }

                int existingIdx = -1;
                for (int j = i + 1; j < target.Count; j++)
                {
                    if (string.Equals(target[j].Id, want.Id, StringComparison.Ordinal))
                    {
                        existingIdx = j;
                        break;
                    }
                }

                if (existingIdx >= 0)
                {
                    target.Move(existingIdx, i);
                    moved++;
                }
                else
                {
                    var fresh = new TaskRowItem();
                    fresh.CopyFrom(want);
                    target.Insert(i, fresh);
                    added++;
                }

                int changes = target[i].CopyFrom(want);
                if (changes > 0)
                {
                    updatedItems++;
                    changedFields += changes;
                }
            }

            TaskRowSyncMode mode = (added == 0 && removed == 0 && moved == 0 && updatedItems == 0)
                ? TaskRowSyncMode.NoOp
                : TaskRowSyncMode.Incremental;
            return new TaskRowSyncResult(mode, added, removed, moved, updatedItems, changedFields, displaced, common, target.Count);
        }

        public SelectionRestoreResult ResolveSelectionAfterSync(IList<TaskRowItem>? currentRows, IEnumerable<string>? previousSelectedIds,
            string? previousCurrentId, string? previousAnchorId, int previousAnchorIndex = -1)
        {
            var rows = currentRows ?? Array.Empty<TaskRowItem>();
            var selectedIds = new HashSet<string>(previousSelectedIds ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var selected = new List<TaskRowItem>();
            TaskRowItem? current = null;
            TaskRowItem? anchor = null;
            int anchorIndex = -1;

            for (int i = 0; i < rows.Count; i++)
            {
                TaskRowItem row = rows[i];
                if (row == null) continue;
                if (selectedIds.Contains(row.Id)) selected.Add(row);
                if (!string.IsNullOrEmpty(previousCurrentId) && string.Equals(row.Id, previousCurrentId, StringComparison.Ordinal)) current = row;
                if (!string.IsNullOrEmpty(previousAnchorId) && string.Equals(row.Id, previousAnchorId, StringComparison.Ordinal))
                {
                    anchor = row;
                    anchorIndex = i;
                }
            }

            if (anchorIndex < 0) anchorIndex = previousAnchorIndex;
            return new SelectionRestoreResult(selected, current, anchor, anchorIndex);
        }

        private static List<TaskRowItem> CloneList(IList<TaskRowItem> source)
        {
            var list = new List<TaskRowItem>(source.Count);
            foreach (TaskRowItem item in source)
            {
                if (item == null) continue;
                var copy = new TaskRowItem();
                copy.CopyFrom(item);
                list.Add(copy);
            }
            return list;
        }
    }
}
