using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;

namespace Workbench.Core.Contracts
{
    public sealed class LinkItem
    {
        public const string DefaultGroup = "常用网址";

        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Group { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
        public int SortOrder { get; set; }
        public string CreatedAt { get; set; } = string.Empty;
        public string UpdatedAt { get; set; } = string.Empty;

        public string DisplayGroup => string.IsNullOrWhiteSpace(Group) ? DefaultGroup : Group.Trim();

        public string DisplayHost
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Url))
                {
                    return string.Empty;
                }

                if (!Uri.TryCreate(Url.Trim(), UriKind.Absolute, out Uri? uri))
                {
                    return Url.Trim();
                }

                string host = string.IsNullOrEmpty(uri.IdnHost) ? uri.Host : uri.IdnHost;
                if (!uri.IsDefaultPort && uri.Port > 0)
                {
                    host = host + ":" + uri.Port;
                }

                string path = (uri.AbsolutePath ?? string.Empty).TrimEnd('/');
                if (string.IsNullOrEmpty(path))
                {
                    return host;
                }

                return path.Length <= 28 ? host + path : host + path.Substring(0, 25) + "...";
            }
        }

        public string Monogram
        {
            get
            {
                string source = string.IsNullOrWhiteSpace(Name) ? DisplayHost : Name.Trim();
                if (string.IsNullOrEmpty(source))
                {
                    return "#";
                }

                var ascii = new StringBuilder(2);
                foreach (char ch in source)
                {
                    if (char.IsWhiteSpace(ch))
                    {
                        continue;
                    }

                    if (ch > 127)
                    {
                        return ascii.Length > 0 ? ascii.ToString() : char.ToUpperInvariant(ch).ToString();
                    }

                    if (char.IsLetterOrDigit(ch))
                    {
                        ascii.Append(char.ToUpperInvariant(ch));
                        if (ascii.Length == 2)
                        {
                            return ascii.ToString();
                        }
                    }
                }

                if (ascii.Length > 0)
                {
                    return ascii.ToString();
                }

                foreach (char ch in source)
                {
                    if (!char.IsWhiteSpace(ch))
                    {
                        return ch.ToString();
                    }
                }

                return "#";
            }
        }

        // 仅克隆标准字段；未知扩展片段由 ILinkStore 快照按 Id 合并，保持搜索展示零额外开销。
        public LinkItem Clone()
        {
            return new LinkItem
            {
                Id = Id ?? string.Empty,
                Name = Name ?? string.Empty,
                Url = Url ?? string.Empty,
                Group = Group ?? string.Empty,
                Note = Note ?? string.Empty,
                SortOrder = SortOrder,
                CreatedAt = CreatedAt ?? string.Empty,
                UpdatedAt = UpdatedAt ?? string.Empty
            };
        }
    }

    public sealed class LinkGroupSection
    {
        public string GroupName { get; set; }
        public IList<LinkItem> Items { get; set; }

        public int Count => Items?.Count ?? 0;

        public LinkGroupSection(string? groupName, IList<LinkItem>? items)
        {
            GroupName = groupName ?? string.Empty;
            Items = items ?? new List<LinkItem>();
        }
    }

    public enum LinkLoadErrorKind
    {
        None = 0,
        Missing = 1,
        IoError = 2,
        CorruptJson = 3,
        SchemaInvalid = 4,
        FutureVersion = 5,
        DuplicateId = 6,
        RecoveredFromBackup = 7
    }

    public interface ILinkStore
    {
        string StateDir { get; }
        string FilePath { get; }
        string BackupPath { get; }
        bool RecoveredFromBackup { get; }
        bool RecoveryRequired { get; }
        string LastLoadError { get; }
        LinkLoadErrorKind LastLoadErrorKind { get; }

        List<LinkItem> Load();
        void Save(IEnumerable<LinkItem> items);
        LinkItem Upsert(LinkItem input);
        bool Delete(string id);
        int RenameGroup(string oldGroup, string newGroup);
        bool MoveInGroup(string id, int delta);
        List<string> GetGroupNames(IEnumerable<LinkItem>? items);
        List<LinkGroupSection> BuildGroups(IEnumerable<LinkItem>? items, string? query);
    }

    public enum LinkLaunchKind
    {
        Url = 0,
        DataFolder = 1
    }

    public enum LinkLaunchStatus
    {
        Succeeded = 0,
        RejectedQueueFull = 1,
        Failed = 2,
        InfoMissingFile = 3,
        InfoMissingDir = 4
    }

    public sealed class LinkLaunchResult
    {
        public long RequestSeq { get; init; }
        public LinkLaunchKind Kind { get; init; }
        public string DisplayName { get; init; } = string.Empty;
        public string SanitizedTarget { get; init; } = string.Empty;
        public LinkLaunchStatus Status { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public interface ILinkUrlValidator
    {
        bool TryNormalizeUrl(string? rawUrl, out string normalized, out string error);
        string SanitizeUrlForLog(string? url);
    }

    public interface ILinkLauncher : IDisposable
    {
        bool HasPendingWork { get; }
        bool IsWorkerAlive { get; }
        long LastRequestSeq { get; }

        bool EnqueueOpenUrl(string rawUrl, string displayName, out long requestSeq, out string error);
        bool EnqueueOpenDataFolder(string filePath, string stateDir, out long requestSeq, out string error);
        List<LinkLaunchResult> DrainResults();
    }

    public sealed class LinkRowView : INotifyPropertyChanged
    {
        private bool _isContextMenuActive;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Id { get; }
        public string Name { get; }
        public string Url { get; }
        public string DisplayHost { get; }
        public string DisplayGroup { get; }
        public string Note { get; }
        public bool HasNote { get; }
        public string ToolTipText { get; }
        public string Monogram { get; }
        public bool IsAlternateRow { get; }
        public bool CanMoveUp { get; }
        public bool CanMoveDown { get; }

        public bool IsContextMenuActive
        {
            get => _isContextMenuActive;
            set
            {
                if (_isContextMenuActive == value)
                {
                    return;
                }

                _isContextMenuActive = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsContextMenuActive)));
            }
        }

        public LinkRowView(
            string? id,
            string? name,
            string? url,
            string? displayHost,
            string? displayGroup,
            string? note,
            string? monogram,
            bool isAlternateRow,
            bool canMoveUp,
            bool canMoveDown)
        {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            Url = url ?? string.Empty;
            DisplayHost = displayHost ?? string.Empty;
            DisplayGroup = displayGroup ?? string.Empty;
            Note = note ?? string.Empty;
            HasNote = !string.IsNullOrWhiteSpace(Note);
            ToolTipText = HasNote
                ? (Name + "\r\n" + Url + "\r\n" + Note)
                : (Name + "\r\n" + Url);
            Monogram = string.IsNullOrEmpty(monogram) ? "#" : monogram;
            IsAlternateRow = isAlternateRow;
            CanMoveUp = canMoveUp;
            CanMoveDown = canMoveDown;
        }
    }

    public sealed class LinkGroupCardView
    {
        public string GroupName { get; }
        public int ItemCount { get; }
        public string CountText { get; }
        public bool CanRename { get; }
        public string RenameAutomationName { get; }
        public ReadOnlyCollection<LinkRowView> Rows { get; }

        public LinkGroupCardView(string? groupName, IList<LinkRowView>? rows)
        {
            GroupName = groupName ?? string.Empty;
            var copy = new List<LinkRowView>();
            if (rows != null)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if (rows[i] != null)
                    {
                        copy.Add(rows[i]);
                    }
                }
            }

            Rows = new ReadOnlyCollection<LinkRowView>(copy);
            ItemCount = copy.Count;
            CountText = ItemCount + " 项";
            CanRename = !string.IsNullOrWhiteSpace(GroupName) &&
                        !string.Equals(GroupName, LinkItem.DefaultGroup, StringComparison.Ordinal);
            RenameAutomationName = CanRename ? ("重命名分组：" + GroupName) : string.Empty;
        }
    }

    public sealed class LinkColumnView
    {
        public int ColumnIndex { get; }
        public ReadOnlyCollection<LinkGroupCardView> Cards { get; }
        public int EstimatedWeight { get; }
        public bool IsLastColumn { get; }

        public LinkColumnView(int columnIndex, IList<LinkGroupCardView>? cards, int estimatedWeight, bool isLastColumn)
        {
            ColumnIndex = columnIndex;
            var copy = new List<LinkGroupCardView>();
            if (cards != null)
            {
                for (int i = 0; i < cards.Count; i++)
                {
                    if (cards[i] != null)
                    {
                        copy.Add(cards[i]);
                    }
                }
            }

            Cards = new ReadOnlyCollection<LinkGroupCardView>(copy);
            EstimatedWeight = estimatedWeight;
            IsLastColumn = isLastColumn;
        }
    }

    public sealed class LinkLayoutResult
    {
        public int AvailableColumns { get; }
        public int ActualColumns { get; }
        public int GroupCount { get; }
        public int ShownCount { get; }
        public bool IsFiltered { get; }
        public string Signature { get; }
        public ReadOnlyCollection<LinkColumnView> Columns { get; }

        public LinkLayoutResult(
            int availableColumns,
            int actualColumns,
            int groupCount,
            int shownCount,
            bool isFiltered,
            string? signature,
            IList<LinkColumnView>? columns)
        {
            AvailableColumns = availableColumns;
            ActualColumns = actualColumns;
            GroupCount = groupCount;
            ShownCount = shownCount;
            IsFiltered = isFiltered;
            Signature = signature ?? string.Empty;
            var copy = new List<LinkColumnView>();
            if (columns != null)
            {
                for (int i = 0; i < columns.Count; i++)
                {
                    if (columns[i] != null)
                    {
                        copy.Add(columns[i]);
                    }
                }
            }

            Columns = new ReadOnlyCollection<LinkColumnView>(copy);
        }
    }

    public interface ILinkLayoutPlanner
    {
        int CalculateAvailableColumns(double viewportWidth);
        LinkLayoutResult Build(IList<LinkGroupSection>? sections, int availableColumns, bool isFiltered);
    }
}
