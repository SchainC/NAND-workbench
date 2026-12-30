using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Workbench.Core.Contracts;

namespace Workbench.Core.Links
{
    public sealed class LinkLayoutPlanner : ILinkLayoutPlanner
    {
        public int CalculateAvailableColumns(double viewportWidth)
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

        public LinkLayoutResult Build(IList<LinkGroupSection>? sections, int availableColumns, bool isFiltered)
        {
            int availCols = availableColumns < 1 ? 1 : availableColumns;
            var cards = new List<LinkGroupCardView>();
            int shownCount = 0;

            if (sections != null)
            {
                for (int s = 0; s < sections.Count; s++)
                {
                    LinkGroupSection? sec = sections[s];
                    if (sec == null || sec.Items == null || sec.Items.Count == 0)
                    {
                        continue;
                    }

                    var validItems = new List<LinkItem>(sec.Items.Count);
                    for (int i = 0; i < sec.Items.Count; i++)
                    {
                        LinkItem? candidate = sec.Items[i];
                        if (candidate != null)
                        {
                            validItems.Add(candidate);
                        }
                    }

                    if (validItems.Count == 0)
                    {
                        continue;
                    }

                    string groupName = string.IsNullOrWhiteSpace(sec.GroupName)
                        ? LinkItem.DefaultGroup
                        : sec.GroupName.Trim();

                    var rows = new List<LinkRowView>(validItems.Count);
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
                var emptyColumns = new List<LinkColumnView>();
                string emptySig = ComputeSignature(0, isFiltered, emptyColumns);
                return new LinkLayoutResult(availCols, 0, 0, 0, isFiltered, emptySig, emptyColumns);
            }

            int actualCols = Math.Min(availCols, cards.Count);
            var buckets = new List<LinkGroupCardView>[actualCols];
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

            var columns = new List<LinkColumnView>(actualCols);
            for (int c = 0; c < actualCols; c++)
            {
                columns.Add(new LinkColumnView(c, buckets[c], weights[c], c == (actualCols - 1)));
            }

            string signature = ComputeSignature(actualCols, isFiltered, columns);
            return new LinkLayoutResult(availCols, actualCols, cards.Count, shownCount, isFiltered, signature, columns);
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

            byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        private static void AppendField(StringBuilder sb, string? value)
        {
            string s = value ?? string.Empty;
            sb.Append(s.Length.ToString(CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(s);
            sb.Append(';');
        }
    }
}
