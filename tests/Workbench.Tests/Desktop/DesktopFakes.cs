using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;

namespace Workbench.Tests.Desktop
{
    internal static class StaRunner
    {
        private static readonly Lazy<Dispatcher> SharedDispatcher = new Lazy<Dispatcher>(() =>
        {
            Dispatcher? result = null;
            using var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                result = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(10));
            return result!;
        });

        public static Dispatcher Dispatcher => SharedDispatcher.Value;

        public static void Run(Action action)
        {
            Run<object>(() =>
            {
                action();
                return null!;
            });
        }

        public static T Run<T>(Func<T> func)
        {
            if (Dispatcher.CheckAccess()) return InvokeWithApp(func);
            return Dispatcher.Invoke(() => InvokeWithApp(func), DispatcherPriority.Normal);
        }

        private static T InvokeWithApp<T>(Func<T> func)
        {
            if (Application.Current == null)
            {
                new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }
            return func();
        }

        public static void Pump(int milliseconds) => Pump(TimeSpan.FromMilliseconds(milliseconds));

        public static void Pump(TimeSpan duration)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = duration
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }

        public static void PumpLayout()
        {
            Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }

        public static string NewTempStateDir()
        {
            return Path.Combine(Path.GetTempPath(), "wb-m1-desktop-tests", Guid.NewGuid().ToString("N"));
        }
    }

    internal sealed class FakePreferencesStore : IPreferencesStore
    {
        private UserPreferences _current;

        public FakePreferencesStore(UserPreferences? initial = null, string? stateDir = null)
        {
            _current = initial?.Clone() ?? new UserPreferences();
            FilePath = Path.Combine(stateDir ?? StaRunner.NewTempStateDir(), "preferences.json");
        }

        public string FilePath { get; }
        public int LoadCount { get; private set; }
        public int SaveCount { get; private set; }
        public bool ThrowOnSave { get; set; }

        public UserPreferences Load()
        {
            LoadCount++;
            return _current.Clone();
        }

        public void Save(UserPreferences preferences)
        {
            if (ThrowOnSave) throw new InvalidOperationException("disk full");
            SaveCount++;
            _current = preferences.Clone();
        }
    }

    internal sealed class FakeLinkUrlValidator : ILinkUrlValidator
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
                if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal) ||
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

    internal sealed class FakeLinkStore : ILinkStore
    {
        private readonly List<LinkItem> _items = new List<LinkItem>();
        private readonly FakeLinkUrlValidator _validator = new FakeLinkUrlValidator();

        public FakeLinkStore(string? stateDir = null, bool seedSamples = true)
        {
            StateDir = stateDir ?? StaRunner.NewTempStateDir();
            FilePath = Path.Combine(StateDir, "links.json");
            BackupPath = FilePath + ".bak";
            LastLoadError = string.Empty;
            LastLoadErrorKind = LinkLoadErrorKind.None;

            if (seedSamples)
            {
                AddSeed("l-default-1", "工作台文档中心", "https://docs.example.com/", LinkItem.DefaultGroup, "内部文档入口");
                AddSeed("l-default-2", "代码仓库", "https://github.com/", LinkItem.DefaultGroup, "");
                AddSeed("l-default-3", "内部邮箱", "https://mail.example.com/", LinkItem.DefaultGroup, "");
                AddSeed("l-dev-1", "CI 构建看板", "https://ci.example.com/pipelines", "研发工具", "每日构建状态");
                AddSeed("l-dev-2", "缺陷追踪", "https://issues.example.com/", "研发工具", "");
                AddSeed("l-dev-3", "制品库", "https://artifacts.example.com/", "研发工具", "");
            }
        }

        public string StateDir { get; }
        public string FilePath { get; }
        public string BackupPath { get; }
        public bool RecoveredFromBackup { get; set; }
        public bool RecoveryRequired { get; set; }
        public string LastLoadError { get; set; }
        public LinkLoadErrorKind LastLoadErrorKind { get; set; }

        public int LoadCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public int UpsertCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public int RenameCalls { get; private set; }
        public int MoveCalls { get; private set; }
        public Action<string>? BeforeWriteHook { get; set; }
        public Action<string>? AfterWriteHook { get; set; }

        public List<LinkItem> Snapshot() => _items.Select(i => i.Clone()).ToList();

        public List<string> GetGroupItemIdsInOrder(string group) => _items
            .Where(i => string.Equals(i.DisplayGroup, group, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.SortOrder)
            .Select(i => i.Id)
            .ToList();

        public List<LinkItem> Load()
        {
            LoadCalls++;
            return _items.OrderBy(i => i.SortOrder).Select(i => i.Clone()).ToList();
        }

        public void Save(IEnumerable<LinkItem> items)
        {
            SaveCalls++;
            EnsureWritable("Save");
            _items.Clear();
            int order = 0;
            foreach (LinkItem item in items ?? Enumerable.Empty<LinkItem>())
            {
                LinkItem copy = item.Clone();
                if (string.IsNullOrWhiteSpace(copy.Id)) copy.Id = Guid.NewGuid().ToString("N");
                copy.SortOrder = order++;
                _items.Add(copy);
            }
            AfterWriteHook?.Invoke("Save");
        }

        public LinkItem Upsert(LinkItem input)
        {
            UpsertCalls++;
            EnsureWritable("Upsert");
            if (input == null) throw new ArgumentNullException(nameof(input));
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
                AfterWriteHook?.Invoke("Upsert");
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
            AfterWriteHook?.Invoke("Upsert");
            return created.Clone();
        }

        public bool Delete(string id)
        {
            DeleteCalls++;
            EnsureWritable("Delete");
            bool removed = _items.RemoveAll(i => string.Equals(i.Id, id, StringComparison.Ordinal)) > 0;
            AfterWriteHook?.Invoke("Delete");
            return removed;
        }

        public int RenameGroup(string oldGroup, string newGroup)
        {
            RenameCalls++;
            EnsureWritable("RenameGroup");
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
            AfterWriteHook?.Invoke("RenameGroup");
            return changed.Count;
        }

        public bool MoveInGroup(string id, int delta)
        {
            MoveCalls++;
            EnsureWritable("MoveInGroup");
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
            AfterWriteHook?.Invoke("MoveInGroup");
            return true;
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

        public void ReplaceAllSeed(IEnumerable<LinkItem> items)
        {
            _items.Clear();
            int order = 0;
            foreach (LinkItem item in items)
            {
                LinkItem c = item.Clone();
                c.SortOrder = order++;
                _items.Add(c);
            }
        }

        private void AddSeed(string id, string name, string url, string group, string note)
        {
            _items.Add(new LinkItem
            {
                Id = id,
                Name = name,
                Url = url,
                Group = group,
                Note = note,
                SortOrder = _items.Count,
                CreatedAt = "2026-12-01T00:00:00.0000000+08:00",
                UpdatedAt = "2026-12-01T00:00:00.0000000+08:00"
            });
        }

        private void EnsureWritable(string operation)
        {
            BeforeWriteHook?.Invoke(operation);
            if (RecoveryRequired) throw new InvalidOperationException("RecoveryRequired: 网址数据文件恢复未完成，禁止写入。");
        }

        private static bool MatchesQuery(LinkItem item, string q)
        {
            if (q.Length == 0) return true;
            return item.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   item.Url.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   item.DisplayGroup.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   item.Note.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    internal sealed class FakeLinkLauncher : ILinkLauncher
    {
        private readonly Queue<LinkLaunchResult> _results = new Queue<LinkLaunchResult>();
        private long _seq;

        public bool HasPendingWork => _results.Count > 0;
        public bool IsWorkerAlive => !IsDisposed;
        public long LastRequestSeq { get; private set; }

        public int EnqueueCalls { get; private set; }
        public int EnqueueDataFolderCalls { get; private set; }
        public int DrainCalls { get; private set; }
        public int DisposeCount { get; private set; }
        public bool IsDisposed { get; private set; }
        public string LastEnqueuedUrl { get; private set; } = string.Empty;
        public string LastEnqueuedName { get; private set; } = string.Empty;

        public bool EnqueueAccepted { get; set; } = true;
        public string EnqueueRejectReason { get; set; } = "启动队列已满，请稍后重试";
        public bool EnqueueThrows { get; set; }
        public bool AutoCompleteEnqueue { get; set; }

        public bool EnqueueOpenUrl(string rawUrl, string displayName, out long requestSeq, out string error)
        {
            requestSeq = ++_seq;
            LastRequestSeq = requestSeq;
            EnqueueCalls++;
            LastEnqueuedUrl = rawUrl ?? string.Empty;
            LastEnqueuedName = displayName ?? string.Empty;

            if (EnqueueThrows) throw new InvalidOperationException("enqueue crashed");
            if (!EnqueueAccepted)
            {
                error = EnqueueRejectReason;
                return false;
            }

            error = string.Empty;
            if (AutoCompleteEnqueue)
            {
                _results.Enqueue(new LinkLaunchResult
                {
                    RequestSeq = requestSeq,
                    Kind = LinkLaunchKind.Url,
                    DisplayName = LastEnqueuedName,
                    SanitizedTarget = LastEnqueuedUrl,
                    Status = LinkLaunchStatus.Succeeded
                });
            }
            return true;
        }

        public bool EnqueueOpenDataFolder(string filePath, string stateDir, out long requestSeq, out string error)
        {
            requestSeq = ++_seq;
            LastRequestSeq = requestSeq;
            EnqueueDataFolderCalls++;

            if (EnqueueThrows) throw new InvalidOperationException("enqueue crashed");
            if (!EnqueueAccepted)
            {
                error = EnqueueRejectReason;
                return false;
            }

            error = string.Empty;
            if (AutoCompleteEnqueue)
            {
                _results.Enqueue(new LinkLaunchResult
                {
                    RequestSeq = requestSeq,
                    Kind = LinkLaunchKind.DataFolder,
                    DisplayName = "数据目录",
                    SanitizedTarget = stateDir,
                    Status = LinkLaunchStatus.Succeeded,
                    Message = "已打开数据目录"
                });
            }
            return true;
        }

        public void PushResult(LinkLaunchResult result) => _results.Enqueue(result);

        public List<LinkLaunchResult> DrainResults()
        {
            DrainCalls++;
            var list = new List<LinkLaunchResult>();
            while (_results.Count > 0) list.Add(_results.Dequeue());
            return list;
        }

        public void Dispose()
        {
            DisposeCount++;
            IsDisposed = true;
            _results.Clear();
        }
    }

    internal sealed class FakeLinkLayoutPlanner : ILinkLayoutPlanner
    {
        public int? ForcedAvailableColumns { get; set; }
        public int CalculateCalls { get; private set; }
        public int BuildCalls { get; private set; }

        public int CalculateAvailableColumns(double viewportWidth)
        {
            CalculateCalls++;
            if (ForcedAvailableColumns.HasValue) return ForcedAvailableColumns.Value;
            if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0.0) return 2;
            if (viewportWidth >= 1080.0) return 3;
            if (viewportWidth < 580.0) return 1;
            return 2;
        }

        public LinkLayoutResult Build(IList<LinkGroupSection>? sections, int availableColumns, bool isFiltered)
        {
            BuildCalls++;
            int availCols = availableColumns < 1 ? 1 : availableColumns;
            var cards = new List<LinkGroupCardView>();
            int shownCount = 0;

            if (sections != null)
            {
                foreach (LinkGroupSection? sec in sections)
                {
                    if (sec?.Items == null || sec.Items.Count == 0) continue;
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
                            !isFiltered && i < validItems.Count - 1));
                    }

                    cards.Add(new LinkGroupCardView(groupName, rows));
                    shownCount += validItems.Count;
                }
            }

            if (cards.Count == 0)
            {
                var empty = new List<LinkColumnView>();
                return new LinkLayoutResult(availCols, 0, 0, 0, isFiltered, ComputeSignature(0, isFiltered, empty), empty);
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
            var sbHex = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sbHex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sbHex.ToString();
        }

        private static void AppendField(StringBuilder sb, string value)
        {
            string s = value ?? string.Empty;
            sb.Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s).Append(';');
        }
    }

    internal sealed class FakeTaskRowSync : ITaskRowSync
    {
        public int SyncCalls { get; private set; }
        public int ReplaceAllCalls { get; private set; }
        public TaskRowSyncMode LastMode { get; private set; }

        public TaskRowSyncResult Sync(BatchObservableCollection<TaskRowItem> target, IList<TaskRowItem> desired)
        {
            return Sync(target, desired, 60, 200);
        }

        public TaskRowSyncResult Sync(
            BatchObservableCollection<TaskRowItem> target,
            IList<TaskRowItem> desired,
            int resetThresholdRatioPct,
            int resetMinCount)
        {
            SyncCalls++;
            desired ??= Array.Empty<TaskRowItem>();
            int added = 0, removed = 0, moved = 0, updated = 0, changedFields = 0;

            var desiredIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (TaskRowItem d in desired)
            {
                if (d != null) desiredIds.Add(d.Id);
            }

            for (int i = target.Count - 1; i >= 0; i--)
            {
                if (!desiredIds.Contains(target[i].Id))
                {
                    target.RemoveAt(i);
                    removed++;
                }
            }

            for (int i = 0; i < desired.Count; i++)
            {
                TaskRowItem d = desired[i];
                int existingIndex = -1;
                for (int j = i; j < target.Count; j++)
                {
                    if (string.Equals(target[j].Id, d.Id, StringComparison.Ordinal))
                    {
                        existingIndex = j;
                        break;
                    }
                }

                if (existingIndex < 0)
                {
                    target.Insert(i, CloneRow(d));
                    added++;
                }
                else
                {
                    if (existingIndex != i)
                    {
                        target.Move(existingIndex, i);
                        moved++;
                    }
                    int changed = target[i].CopyFrom(d);
                    if (changed > 0)
                    {
                        updated++;
                        changedFields += changed;
                    }
                }
            }

            LastMode = (added + removed + moved + updated) == 0 ? TaskRowSyncMode.NoOp : TaskRowSyncMode.Incremental;
            return new TaskRowSyncResult(LastMode, added, removed, moved, updated, changedFields, 0, desired.Count - added, target.Count);
        }

        public SelectionRestoreResult ResolveSelectionAfterSync(
            IList<TaskRowItem>? currentRows,
            IEnumerable<string>? previousSelectedIds,
            string? previousCurrentId,
            string? previousAnchorId,
            int previousAnchorIndex = -1)
        {
            currentRows ??= new List<TaskRowItem>();
            var wanted = new HashSet<string>(previousSelectedIds ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var selected = currentRows.Where(r => wanted.Contains(r.Id)).ToList();
            TaskRowItem? current = currentRows.FirstOrDefault(r => r.Id == previousCurrentId) ?? selected.FirstOrDefault();
            int anchorIdx = -1;
            for (int i = 0; i < currentRows.Count; i++)
            {
                if (currentRows[i].Id == previousAnchorId) { anchorIdx = i; break; }
            }
            TaskRowItem? anchor = anchorIdx >= 0 ? currentRows[anchorIdx] : null;
            return new SelectionRestoreResult(selected, current, anchor, anchorIdx);
        }

        private static TaskRowItem CloneRow(TaskRowItem source)
        {
            var copy = new TaskRowItem();
            copy.CopyFrom(source);
            return copy;
        }
    }

    internal sealed class FakeLinkDialogService : ILinkDialogService
    {
        public LinkItem? NextAddEditResult { get; set; }
        public string? NextRenameResult { get; set; }
        public bool ConfirmDeleteResult { get; set; } = true;

        public int AddEditCalls { get; private set; }
        public int RenameCalls { get; private set; }
        public int DeleteConfirmCalls { get; private set; }

        public LinkItem? LastExistingItem { get; private set; }
        public IReadOnlyList<string>? LastGroupNames { get; private set; }
        public string? LastOldGroupName { get; private set; }
        public LinkItem? LastDeleteItem { get; private set; }

        public LinkItem? ShowAddEditDialog(Window? owner, LinkItem? existingItem, IReadOnlyList<string> groupNames, ILinkUrlValidator validator)
        {
            AddEditCalls++;
            LastExistingItem = existingItem?.Clone();
            LastGroupNames = groupNames.ToList();
            return NextAddEditResult?.Clone();
        }

        public string? ShowRenameGroupDialog(Window? owner, string currentGroupName)
        {
            RenameCalls++;
            LastOldGroupName = currentGroupName;
            return NextRenameResult;
        }

        public bool ConfirmDelete(Window? owner, LinkItem item)
        {
            DeleteConfirmCalls++;
            LastDeleteItem = item.Clone();
            return ConfirmDeleteResult;
        }
    }
}
