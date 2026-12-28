using System;
using System.Collections.Generic;
using System.Text;

namespace Workbench.Links
{
    public sealed class LinkItem
    {
        public const string DefaultGroup = "常用网址";

        public string Id { get; set; }
        public string Name { get; set; }
        public string Url { get; set; }
        public string Group { get; set; }
        public string Note { get; set; }
        public int SortOrder { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }

        public LinkItem()
        {
            Id = string.Empty;
            Name = string.Empty;
            Url = string.Empty;
            Group = string.Empty;
            Note = string.Empty;
            CreatedAt = string.Empty;
            UpdatedAt = string.Empty;
        }

        public string DisplayGroup
        {
            get { return string.IsNullOrWhiteSpace(Group) ? DefaultGroup : Group.Trim(); }
        }

        public string DisplayHost
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Url))
                {
                    return string.Empty;
                }

                Uri uri;
                if (!Uri.TryCreate(Url.Trim(), UriKind.Absolute, out uri))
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

                if (path.Length <= 28)
                {
                    return host + path;
                }

                return host + path.Substring(0, 25) + "...";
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

                StringBuilder ascii = new StringBuilder(2);
                foreach (char ch in source)
                {
                    if (char.IsWhiteSpace(ch))
                    {
                        continue;
                    }

                    if (ch > 127)
                    {
                        if (ascii.Length > 0)
                        {
                            return ascii.ToString();
                        }

                        return char.ToUpperInvariant(ch).ToString();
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

        // 仅克隆标准字段；未知扩展片段由 LinkStore 快照按 Id 合并，保持搜索展示零额外开销。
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

        public int Count
        {
            get { return Items == null ? 0 : Items.Count; }
        }

        public LinkGroupSection(string groupName, IList<LinkItem> items)
        {
            GroupName = groupName ?? string.Empty;
            Items = items ?? new List<LinkItem>();
        }
    }
}
