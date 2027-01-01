using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Workbench.Core.Contracts;

namespace Workbench.Core.Nand
{
    public sealed class NandPlanParser : INandPlanParser
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly Regex KeyPrefixRegex = new Regex(@"_?\d+[a-zA-Z]?$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex RangeSyntaxRegex = new Regex(@"^\s*(\d+)\s*(?:-\s*(\d+))?\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly HashSet<string> ExcludedSignatureFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "folder", "prefix", "specifiedblock", "block", "blocks", "page", "duplication", "delay(ms)", "Loginterval"
        };

        private static readonly HashSet<string> TrackPagePrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "vtdistribution", "readmargin", "vt"
        };

        private static readonly HashSet<string> MapAnchorPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "program", "erase", "read"
        };

        private static readonly JsonSerializerOptions CompactJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private sealed class OrderedJsonObject
        {
            public List<string> Keys { get; } = new List<string>();
            private readonly Dictionary<string, object?> _values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            public void Set(string key, object? value)
            {
                if (!_values.ContainsKey(key))
                {
                    Keys.Add(key);
                }

                _values[key] = value;
            }

            public bool ContainsKey(string key) => _values.ContainsKey(key);

            public object? Get(string key) => _values.TryGetValue(key, out object? val) ? val : null;
        }

        private sealed class ExpandedCommand
        {
            public string Key { get; init; } = string.Empty;
            public OrderedJsonObject Value { get; init; } = new OrderedJsonObject();
            public string Prefix { get; init; } = string.Empty;
        }

        public NandPlanModel ParsePlan(string path, byte[]? bytes = null, string? sha256 = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("JSON 路径不能为空。", nameof(path));
            }

            string fullPath = Path.GetFullPath(path);
            if (bytes == null)
            {
                if (!File.Exists(fullPath))
                {
                    throw new FileNotFoundException($"文件不存在：{fullPath}", fullPath);
                }

                bytes = File.ReadAllBytes(fullPath);
            }

            if (string.IsNullOrEmpty(sha256))
            {
                sha256 = ComputeBytesSha256(bytes);
            }

            object? docObj = ParseJsonDocument(fullPath, bytes);
            if (docObj is not OrderedJsonObject doc)
            {
                throw new InvalidDataException($"JSON 顶层不是对象：{fullPath}");
            }

            OrderedJsonObject root = doc;
            if (doc.Get("root") is OrderedJsonObject wrappedRoot)
            {
                root = wrappedRoot;
            }

            var diagnostics = new List<string>();
            var steps = new List<NandPlanStep>();
            var commands = new List<ExpandedCommand>();
            var commandStarts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (string key in root.Keys)
            {
                if (root.Get(key) is not OrderedJsonObject valueObj)
                {
                    continue;
                }

                string prefix = GetKeyPrefix(key);
                if (string.Equals(prefix, "loop", StringComparison.Ordinal))
                {
                    string target = ToScalarString(valueObj.Get("goto"));
                    double repeat = ToNumber(valueObj.Get("duplication"), 1.0);
                    if (string.IsNullOrEmpty(target) ||
                        !commandStarts.TryGetValue(target, out int startIndex) ||
                        double.IsNaN(repeat) || double.IsInfinity(repeat) ||
                        repeat < 1.0 || repeat != Math.Floor(repeat))
                    {
                        throw new InvalidDataException($"loop {key} 的 goto 或 duplication 无效");
                    }

                    int bodyCount = commands.Count - startIndex;
                    if (commands.Count + ((double)bodyCount + 1.0) * repeat > 100000.0)
                    {
                        throw new InvalidDataException($"loop {key} 展开后超过 100000 个步骤");
                    }

                    var body = new List<ExpandedCommand>(bodyCount);
                    for (int idx = startIndex; idx < commands.Count; idx++)
                    {
                        body.Add(commands[idx]);
                    }

                    var marker = new ExpandedCommand { Key = key, Value = valueObj, Prefix = "loop" };
                    commands.Add(marker);
                    int repeatCount = (int)repeat;
                    for (int round = 1; round < repeatCount; round++)
                    {
                        commands.AddRange(body);
                        commands.Add(marker);
                    }

                    continue;
                }

                if (!valueObj.ContainsKey("folder") &&
                    !string.Equals(prefix, "pagerd", StringComparison.Ordinal) &&
                    !string.Equals(prefix, "delay", StringComparison.Ordinal))
                {
                    continue;
                }

                commandStarts[key] = commands.Count;
                commands.Add(new ExpandedCommand { Key = key, Value = valueObj, Prefix = prefix });
            }

            var occurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int stepIndex = 0;

            foreach (ExpandedCommand command in commands)
            {
                string key = command.Key;
                OrderedJsonObject v = command.Value;
                string prefix = command.Prefix;

                occurrences.TryGetValue(key, out int seenCount);
                seenCount++;
                occurrences[key] = seenCount;
                string stepKey = seenCount > 1 ? $"{key}@{seenCount}" : key;
                stepIndex++;

                object? blocksObj = null;
                foreach (string bk in new[] { "specifiedblock", "block", "blocks" })
                {
                    if (v.ContainsKey(bk))
                    {
                        blocksObj = v.Get(bk);
                        break;
                    }
                }

                NandAddressRanges blockRanges = ParseAddressRanges(blocksObj, "Block");
                NandAddressRanges pages = ParseAddressRanges(v.Get("page"), "Page");
                string? issue = blockRanges.Issue ?? pages.Issue;

                bool trackPages = TrackPagePrefixes.Contains(prefix);
                string mpRaw = ToScalarString(v.Get("MP"));
                bool physical = trackPages || string.Equals(mpRaw, "false", StringComparison.OrdinalIgnoreCase);

                string unit = string.Empty;
                long factor = 1L;
                long total = 0L;
                int stride = 1;
                long width = blockRanges.Width;

                if (trackPages)
                {
                    // In TLC samples, 3 consecutive pages only log iPageNum on the first address; count per physical block.
                    width = 1;
                    if (pages.Total > 0 && blockRanges.Total > 0)
                    {
                        unit = "页";
                        total = blockRanges.Total * pages.Total;
                        string bMode = ToScalarString(v.Get("bMode"));
                        string cellVal = ToScalarString(v.Get("cell"));
                        if ((string.Equals(bMode, "TLC", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(cellVal, "TLC", StringComparison.OrdinalIgnoreCase)) &&
                            pages.Triples)
                        {
                            unit = "页组";
                            stride = 3;
                            total /= 3;
                        }
                    }
                }
                else if ((string.Equals(prefix, "program", StringComparison.Ordinal) ||
                          string.Equals(prefix, "erase", StringComparison.Ordinal) ||
                          prefix.StartsWith("read", StringComparison.Ordinal)) &&
                         blockRanges.Groups.Count > 0)
                {
                    unit = "组";
                    total = blockRanges.Groups.Count;
                    if (physical)
                    {
                        unit = "块";
                        total = blockRanges.Total;
                        width = 1;
                    }

                    if (pages.Total > 0)
                    {
                        factor = pages.Total;
                        total *= factor;
                        unit = string.Equals(unit, "块", StringComparison.Ordinal) ? "页" : "页（按组）";
                    }
                }

                // Exclude location, workload, and wait fields; retain actual operation parameters.
                var config = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (string field in v.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                {
                    if (!ExcludedSignatureFields.Contains(field))
                    {
                        config[field] = ToSerializableObject(v.Get(field));
                    }
                }

                string configJson = JsonSerializer.Serialize(config, CompactJsonOptions);
                string signature = ComputeBytesSha256(Encoding.UTF8.GetBytes(configJson));
                double dup = ToNumber(v.Get("duplication"), 1.0);
                double delay = ToNumber(v.Get("delay(ms)"), 0.0);

                string workKey = string.Empty;
                string pagerdKey = string.Empty;
                if (unit.Length > 0 && width > 0)
                {
                    workKey = $"{prefix}|{unit}|{width.ToString(Invariant)}|{signature}";
                }

                if (string.Equals(prefix, "pagerd", StringComparison.Ordinal))
                {
                    unit = "%";
                    total = 100L;
                    double? configuredRounds = ToNullableNumber(v.Get("duplication"));
                    if (blockRanges.Groups.Count > 0 &&
                        pages.Total > 0 &&
                        configuredRounds.HasValue && configuredRounds.Value > 0.0 &&
                        string.IsNullOrEmpty(issue))
                    {
                        string groupWidths = string.Join(
                            ",",
                            blockRanges.Groups.Select(g => g.Count).OrderBy(c => c).Select(c => c.ToString(Invariant)));
                        string pageScope = string.Join(
                            ",",
                            pages.Groups.Select(g => $"{g.First.ToString(Invariant)}-{g.Last.ToString(Invariant)}"));
                        workKey = $"pagerd|{configuredRounds.Value.ToString(Invariant)}|{delay.ToString(Invariant)}|{groupWidths}|{pageScope}|{signature}";
                    }

                    // 兼容折算键：要求分组宽度、delay 和读配置一致；允许读次数（duplication）与选页范围/页数不同，估算时按总读取量比例折算。
                    if (blockRanges.Groups.Count > 0 && string.IsNullOrEmpty(issue) && dup > 0.0)
                    {
                        string groupWidths = string.Join(
                            ",",
                            blockRanges.Groups.Select(g => g.Count).OrderBy(c => c).Select(c => c.ToString(Invariant)));
                        int hasPages = pages.Total > 0 ? 1 : 0;
                        pagerdKey = $"pagerd-iter|{delay.ToString(Invariant)}|{groupWidths}|{hasPages.ToString(Invariant)}|{signature}";
                    }
                }

                string kind = "Once";
                if (dup > 1.0)
                {
                    kind = "Cycle";
                }

                if (string.Equals(prefix, "pagerd", StringComparison.Ordinal) ||
                    string.Equals(prefix, "loop", StringComparison.Ordinal))
                {
                    kind = "Once";
                }

                string folder = ToScalarString(v.Get("folder"));
                if (string.IsNullOrEmpty(folder))
                {
                    folder = key;
                }

                double? fixedSeconds = null;
                if (string.Equals(prefix, "delay", StringComparison.Ordinal))
                {
                    fixedSeconds = ToNumber(v.Get("interval(s)"), 0.0) + ToNumber(v.Get("interval(ms)"), 0.0) / 1000.0;
                }

                string layoutText = FormatLayout(blocksObj);
                bool mapAnchor = string.Equals(mpRaw, "true", StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(kind, "Once", StringComparison.Ordinal) &&
                                 MapAnchorPrefixes.Contains(prefix) &&
                                 blockRanges.Width > 0;

                steps.Add(new NandPlanStep
                {
                    Index = stepIndex,
                    Key = stepKey,
                    LogKey = key,
                    Folder = folder,
                    Kind = kind,
                    Prefix = prefix,
                    Duplication = dup,
                    DelayMs = delay,
                    LogInterval = ToNullableNumber(v.Get("Loginterval")),
                    FixedSeconds = fixedSeconds,
                    DoneOnRecord = string.Equals(prefix, "loop", StringComparison.Ordinal),
                    GroupCount = blockRanges.Groups.Count > 0 ? blockRanges.Groups.Count : null,
                    BlockCount = blockRanges.Total,
                    PageCount = pages.Total,
                    TrackPages = trackPages,
                    Physical = physical,
                    PageStride = stride,
                    Layout = layoutText,
                    MapAnchor = mapAnchor,
                    BlockRanges = blockRanges,
                    Pages = pages,
                    WorkIssue = issue,
                    WorkUnit = unit,
                    WorkTotal = total,
                    Factor = factor,
                    WorkKey = workKey,
                    PagerdKey = pagerdKey,
                    Cell = v.ContainsKey("cell") ? ToScalarString(v.Get("cell")) : string.Empty
                });

                if (string.Equals(kind, "Cycle", StringComparison.Ordinal) && blockRanges.Groups.Count == 0)
                {
                    diagnostics.Add($"步骤 {key} 有循环但未找到块列表，按日志观测到的 Block 数计算组数");
                }
            }

            if (steps.Count == 0)
            {
                throw new InvalidDataException($"JSON 中未找到任何带 folder 的测试步骤：{fullPath}");
            }

            string title = string.Empty;
            if (doc.Get("parameter_") is OrderedJsonObject parameterObj && parameterObj.ContainsKey("TaskID"))
            {
                title = ToScalarString(parameterObj.Get("TaskID"));
            }

            return new NandPlanModel
            {
                Path = fullPath,
                Name = Path.GetFileName(fullPath),
                Title = title,
                Sha256 = sha256,
                Steps = steps,
                Diagnostics = diagnostics
            };
        }

        internal static string ComputeBytesSha256(byte[] bytes)
        {
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash);
        }

        internal static NandAddressRanges ParseAddressRanges(object? items, string label)
        {
            if (items == null)
            {
                return new NandAddressRanges();
            }

            if (items is not IList<object?> list)
            {
                return new NandAddressRanges { Issue = label + " 应为数组" };
            }

            var groups = new List<NandRangeGroup>(list.Count);
            foreach (object? item in list)
            {
                string text = item == null ? string.Empty : Convert.ToString(item, Invariant) ?? string.Empty;
                Match match = RangeSyntaxRegex.Match(text);
                if (!match.Success ||
                    !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, Invariant, out int first) ||
                    !int.TryParse(match.Groups[2].Success ? match.Groups[2].Value : match.Groups[1].Value, NumberStyles.Integer, Invariant, out int last) ||
                    last < first)
                {
                    return new NandAddressRanges { Issue = label + " 范围无效" };
                }

                groups.Add(new NandRangeGroup { First = first, Last = last });
            }

            groups.Sort((a, b) => a.First.CompareTo(b.First));

            long end = -1;
            long total = 0;
            long width = 0;
            bool triples = groups.Count > 0;
            string? issue = null;

            foreach (NandRangeGroup range in groups)
            {
                if (range.First <= end)
                {
                    issue = label + " 范围重复或交叠，无法判断是否重复执行";
                    return new NandAddressRanges
                    {
                        Groups = groups,
                        Total = total,
                        Triples = triples,
                        Issue = issue,
                        Width = width
                    };
                }

                if (range.First != end + 1 && (range.First % 3 != 0 || (end + 1) % 3 != 0))
                {
                    triples = false;
                }

                end = range.Last;
                width = total == 0 ? range.Count : (width == range.Count ? width : 0);
                total += range.Count;
            }

            if ((end + 1) % 3 != 0)
            {
                triples = false;
            }

            return new NandAddressRanges
            {
                Groups = groups,
                Total = total,
                Triples = triples,
                Issue = issue,
                Width = width
            };
        }

        private static string GetKeyPrefix(string key) =>
            KeyPrefixRegex.Replace(key, string.Empty).ToLowerInvariant();

        private static object? ParseJsonDocument(string path, byte[] bytes)
        {
            int offset = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                offset = 3;
            }

            if (offset >= bytes.Length)
            {
                throw new InvalidDataException($"JSON 无法解析：{path}（内容为空）");
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(
                    bytes.AsMemory(offset),
                    new JsonDocumentOptions
                    {
                        AllowTrailingCommas = false,
                        CommentHandling = JsonCommentHandling.Disallow
                    });
                return ConvertElement(doc.RootElement);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"JSON 无法解析：{path}（{ex.Message}）", ex);
            }
        }

        private static object? ConvertElement(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    var obj = new OrderedJsonObject();
                    foreach (JsonProperty prop in element.EnumerateObject())
                    {
                        obj.Set(prop.Name, ConvertElement(prop.Value));
                    }
                    return obj;

                case JsonValueKind.Array:
                    var list = new List<object?>();
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        list.Add(ConvertElement(item));
                    }
                    return list;

                case JsonValueKind.String:
                    return element.GetString() ?? string.Empty;

                case JsonValueKind.Number:
                    return element.GetRawText();

                case JsonValueKind.True:
                    return "true";

                case JsonValueKind.False:
                    return "false";

                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    return null;

                default:
                    return element.GetRawText();
            }
        }

        private static object? ToSerializableObject(object? value)
        {
            if (value is OrderedJsonObject obj)
            {
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (string key in obj.Keys)
                {
                    dict[key] = ToSerializableObject(obj.Get(key));
                }
                return dict;
            }

            if (value is List<object?> list)
            {
                var result = new List<object?>(list.Count);
                foreach (object? item in list)
                {
                    result.Add(ToSerializableObject(item));
                }
                return result;
            }

            return value;
        }

        private static string ToScalarString(object? value)
        {
            if (value == null || value is OrderedJsonObject || value is List<object?>)
            {
                return string.Empty;
            }

            return Convert.ToString(value, Invariant) ?? string.Empty;
        }

        private static double ToNumber(object? value, double defaultValue)
        {
            return ToNullableNumber(value) ?? defaultValue;
        }

        private static double? ToNullableNumber(object? value)
        {
            if (value == null || value is OrderedJsonObject || value is List<object?>)
            {
                return null;
            }

            string text = (Convert.ToString(value, Invariant) ?? string.Empty).Trim();
            if (double.TryParse(text, NumberStyles.Float, Invariant, out double parsed))
            {
                return parsed;
            }

            return null;
        }

        private static string FormatLayout(object? blocksObj)
        {
            if (blocksObj == null)
            {
                return string.Empty;
            }

            if (blocksObj is List<object?> list)
            {
                return string.Join(",", list.Select(item => item == null ? string.Empty : Convert.ToString(item, Invariant) ?? string.Empty));
            }

            return Convert.ToString(blocksObj, Invariant) ?? string.Empty;
        }
    }
}
