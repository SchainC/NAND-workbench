using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;

namespace Workbench.Links
{
    public sealed class LinkRowView : INotifyPropertyChanged
    {
        private bool _isContextMenuActive;

        public event PropertyChangedEventHandler PropertyChanged;

        public string Id { get; private set; }
        public string Name { get; private set; }
        public string Url { get; private set; }
        public string DisplayHost { get; private set; }
        public string DisplayGroup { get; private set; }
        public string Note { get; private set; }
        public bool HasNote { get; private set; }
        public string ToolTipText { get; private set; }
        public string Monogram { get; private set; }
        public bool IsAlternateRow { get; private set; }
        public bool CanMoveUp { get; private set; }
        public bool CanMoveDown { get; private set; }

        public bool IsContextMenuActive
        {
            get { return _isContextMenuActive; }
            set
            {
                if (_isContextMenuActive == value)
                {
                    return;
                }

                _isContextMenuActive = value;
                OnPropertyChanged("IsContextMenuActive");
            }
        }

        public LinkRowView(
            string id,
            string name,
            string url,
            string displayHost,
            string displayGroup,
            string note,
            string monogram,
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

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(propertyName));
            }
        }
    }

    public sealed class LinkGroupCardView
    {
        public string GroupName { get; private set; }
        public int ItemCount { get; private set; }
        public string CountText { get; private set; }
        public bool CanRename { get; private set; }
        public string RenameAutomationName { get; private set; }
        public ReadOnlyCollection<LinkRowView> Rows { get; private set; }

        public LinkGroupCardView(string groupName, IList<LinkRowView> rows)
        {
            GroupName = groupName ?? string.Empty;
            List<LinkRowView> copy = new List<LinkRowView>();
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
        public int ColumnIndex { get; private set; }
        public ReadOnlyCollection<LinkGroupCardView> Cards { get; private set; }
        public int EstimatedWeight { get; private set; }
        public bool IsLastColumn { get; private set; }

        public LinkColumnView(int columnIndex, IList<LinkGroupCardView> cards, int estimatedWeight, bool isLastColumn)
        {
            ColumnIndex = columnIndex;
            List<LinkGroupCardView> copy = new List<LinkGroupCardView>();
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
        public int AvailableColumns { get; private set; }
        public int ActualColumns { get; private set; }
        public int GroupCount { get; private set; }
        public int ShownCount { get; private set; }
        public bool IsFiltered { get; private set; }
        public string Signature { get; private set; }
        public ReadOnlyCollection<LinkColumnView> Columns { get; private set; }

        public LinkLayoutResult(
            int availableColumns,
            int actualColumns,
            int groupCount,
            int shownCount,
            bool isFiltered,
            string signature,
            IList<LinkColumnView> columns)
        {
            AvailableColumns = availableColumns;
            ActualColumns = actualColumns;
            GroupCount = groupCount;
            ShownCount = shownCount;
            IsFiltered = isFiltered;
            Signature = signature ?? string.Empty;
            List<LinkColumnView> copy = new List<LinkColumnView>();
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

    public static class LinkLayoutPlanner
    {
        public static int CalculateAvailableColumns(double viewportWidth)
        {
            if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0.0)
            {
                return 2;
            }

            if (viewportWidth >= 1080.0)
            {
                return 3;
            }

            if (viewportWidth < 580.0)
            {
                return 1;
            }

            return 2;
        }

        public static LinkLayoutResult Build(IList<LinkGroupSection> sections, int availableColumns, bool isFiltered)
        {
            int availCols = availableColumns < 1 ? 1 : availableColumns;
            List<LinkGroupCardView> cards = new List<LinkGroupCardView>();
            int shownCount = 0;

            if (sections != null)
            {
                for (int s = 0; s < sections.Count; s++)
                {
                    LinkGroupSection sec = sections[s];
                    if (sec == null || sec.Items == null || sec.Items.Count == 0)
                    {
                        continue;
                    }

                    List<LinkItem> validItems = new List<LinkItem>(sec.Items.Count);
                    for (int i = 0; i < sec.Items.Count; i++)
                    {
                        if (sec.Items[i] != null)
                        {
                            validItems.Add(sec.Items[i]);
                        }
                    }

                    if (validItems.Count == 0)
                    {
                        continue;
                    }

                    string groupName = string.IsNullOrWhiteSpace(sec.GroupName)
                        ? LinkItem.DefaultGroup
                        : sec.GroupName.Trim();

                    List<LinkRowView> rows = new List<LinkRowView>(validItems.Count);
                    for (int i = 0; i < validItems.Count; i++)
                    {
                        LinkItem item = validItems[i];
                        bool isAlt = (i % 2) == 1;
                        bool canUp = !isFiltered && i > 0;
                        bool canDown = !isFiltered && i < (validItems.Count - 1);
                        rows.Add(new LinkRowView(
                            item.Id,
                            item.Name,
                            item.Url,
                            item.DisplayHost,
                            item.DisplayGroup,
                            item.Note,
                            item.Monogram,
                            isAlt,
                            canUp,
                            canDown));
                    }

                    cards.Add(new LinkGroupCardView(groupName, rows));
                    shownCount += validItems.Count;
                }
            }

            if (cards.Count == 0)
            {
                List<LinkColumnView> emptyColumns = new List<LinkColumnView>();
                string emptySig = ComputeSignature(0, isFiltered, emptyColumns);
                return new LinkLayoutResult(availCols, 0, 0, 0, isFiltered, emptySig, emptyColumns);
            }

            int actualCols = Math.Min(availCols, cards.Count);
            List<LinkGroupCardView>[] buckets = new List<LinkGroupCardView>[actualCols];
            int[] weights = new int[actualCols];
            for (int c = 0; c < actualCols; c++)
            {
                buckets[c] = new List<LinkGroupCardView>();
            }

            // 最矮列优先（权重 2 + ItemCount），严格小于保证同权重优先落在左侧列。
            for (int i = 0; i < cards.Count; i++)
            {
                int bestCol = 0;
                for (int c = 1; c < actualCols; c++)
                {
                    if (weights[c] < weights[bestCol])
                    {
                        bestCol = c;
                    }
                }

                LinkGroupCardView card = cards[i];
                buckets[bestCol].Add(card);
                weights[bestCol] += 2 + card.ItemCount;
            }

            List<LinkColumnView> columns = new List<LinkColumnView>(actualCols);
            for (int c = 0; c < actualCols; c++)
            {
                columns.Add(new LinkColumnView(c, buckets[c], weights[c], c == (actualCols - 1)));
            }

            string signature = ComputeSignature(actualCols, isFiltered, columns);
            return new LinkLayoutResult(availCols, actualCols, cards.Count, shownCount, isFiltered, signature, columns);
        }

        private static string ComputeSignature(int actualColumns, bool isFiltered, IList<LinkColumnView> columns)
        {
            StringBuilder sb = new StringBuilder(512);
            AppendField(sb, actualColumns.ToString(System.Globalization.CultureInfo.InvariantCulture));
            AppendField(sb, isFiltered ? "1" : "0");

            for (int c = 0; c < columns.Count; c++)
            {
                LinkColumnView col = columns[c];
                AppendField(sb, col.ColumnIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                AppendField(sb, col.Cards.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                for (int g = 0; g < col.Cards.Count; g++)
                {
                    LinkGroupCardView card = col.Cards[g];
                    AppendField(sb, card.GroupName);
                    AppendField(sb, card.CanRename ? "1" : "0");
                    AppendField(sb, card.ItemCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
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

            byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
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
        }

        private static void AppendField(StringBuilder sb, string value)
        {
            string s = value ?? string.Empty;
            sb.Append(s.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(s);
            sb.Append(';');
        }
    }
}
