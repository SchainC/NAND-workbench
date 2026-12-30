using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Workbench.Core.Contracts;

namespace Workbench.Core.Dppm
{
    public sealed class DppmWorkbookStore : IDppmWorkbookStore
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private const string SpreadsheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string StrictSpreadsheetNs = "http://purl.oclc.org/ooxml/spreadsheetml/main";
        private const string PackageRelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
        private const string OfficeRelsNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string StrictOfficeRelsNs = "http://purl.oclc.org/ooxml/officeDocument/relationships";
        private const string XmlNs = "http://www.w3.org/XML/1998/namespace";
        private const string SheetName = "批次记录";
        private const string WorkbookMarker = "PersonalWorkbench:DppmBatchWorkbook:1";
        private const string Columns = "ABCDEFGHIJ";
        private const string InputColumns = "ABCDEI";
        private const string MaxDecimalDigits = "79228162514264337593543950335";

        private static readonly string[] Headers =
        {
            "日期", "批次号", "产品 / 料号", "检验总数", "不良数", "不良率", "DPPM 点估计", "DPPM 上限", "目标DPPM", "判定"
        };

        private static readonly Dictionary<string, string> FieldLabels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["D"] = "检验总数",
            ["E"] = "不良数",
            ["I"] = "目标 DPPM",
            ["H"] = "置信水平"
        };

        private static readonly Regex InvalidTargetCharsRegex = new Regex(@"[\\:#?]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex CanonicalDecimalRegex = new Regex(
            @"\A[+-]?([0-9]*)(?:\.([0-9]*))?(?:[eE]([+-]?[0-9]+))?\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex SummaryRowRegex = new Regex(
            @"^\s*(?:合计(?:\s*[/／]\s*整体)?|整体)\s*$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex DecodeEscapeRegex = new Regex(@"_x([0-9a-fA-F]{4})_", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex EncodeEscapeRegex = new Regex(@"_(?=x[0-9a-fA-F]{4}_)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private sealed class RelationshipEntry
        {
            public string Id { get; init; } = string.Empty;
            public string Kind { get; init; } = string.Empty;
            public string Target { get; init; } = string.Empty;
            public bool External { get; init; }
        }

        private sealed class WorkbookLayout
        {
            public string Sheet { get; init; } = string.Empty;
            public string? SharedStrings { get; init; }
            public bool SingleSheet { get; init; }
            public bool Date1904 { get; init; }
            public string Namespace { get; init; } = SpreadsheetNs;
        }

        private sealed class MutableWorkbookData
        {
            public decimal Confidence { get; set; }
            public ObservableCollection<DppmBatchRow> Rows { get; } = new ObservableCollection<DppmBatchRow>();
            public bool IsOwned { get; set; }
        }

        public DppmWorkbookData Read(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("工作簿路径不能为空。", nameof(path));
            }

            string fullPath = Path.GetFullPath(path);
            // Allow reading files already open in Excel with shared read access without affecting atomic replace lock checks.
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);

            WorkbookLayout layout = GetLayout(archive);
            Dictionary<int, string>? strings = null;
            if (!string.IsNullOrEmpty(layout.SharedStrings))
            {
                var indexes = new HashSet<int>();
                ReadTable(archive, layout, indexes, null, null);
                strings = ReadSharedStrings(archive, layout, indexes);
            }

            var result = new MutableWorkbookData();
            ReadTable(archive, layout, null, strings, result);
            return new DppmWorkbookData
            {
                Confidence = result.Confidence,
                Rows = result.Rows,
                IsOwned = result.IsOwned
            };
        }

        public void Write(
            string path,
            decimal confidenceRatio,
            IEnumerable<DppmBatchRow> rows,
            DppmSummaryResult? summary = null,
            bool replace = false)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("工作簿路径不能为空。", nameof(path));
            }

            if (rows == null)
            {
                throw new ArgumentNullException(nameof(rows));
            }

            decimal? confidenceValue = ConvertToInput(confidenceRatio, "H", 2);
            if (!confidenceValue.HasValue)
            {
                throw new InvalidOperationException("H2 的置信水平须在 0.0001% 至 99.9999% 之间。");
            }

            string fullPath = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
            string tempPath = Path.Combine(directory, ".dppm-" + Guid.NewGuid().ToString("N") + ".tmp");
            if (!replace && File.Exists(fullPath))
            {
                throw new IOException("该文件已存在，请选择新的保存文件名。");
            }

            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        WritePart(
                            archive,
                            "[Content_Types].xml",
                            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/></Types>");
                        WritePart(
                            archive,
                            "_rels/.rels",
                            $"<Relationships xmlns=\"{PackageRelsNs}\"><Relationship Id=\"rId1\" Type=\"{OfficeRelsNs}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
                        WritePart(
                            archive,
                            "xl/workbook.xml",
                            $"<workbook xmlns=\"{SpreadsheetNs}\" xmlns:r=\"{OfficeRelsNs}\"><sheets><sheet name=\"{SheetName}\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
                        WritePart(
                            archive,
                            "xl/_rels/workbook.xml.rels",
                            $"<Relationships xmlns=\"{PackageRelsNs}\"><Relationship Id=\"rId1\" Type=\"{OfficeRelsNs}/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"{OfficeRelsNs}/styles\" Target=\"styles.xml\"/></Relationships>");
                        WritePart(
                            archive,
                            "xl/styles.xml",
                            $"<styleSheet xmlns=\"{SpreadsheetNs}\"><numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"yyyy-mm-dd\"/></numFmts><fonts count=\"1\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts><fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills><borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs><cellXfs count=\"3\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/><xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/><xf numFmtId=\"10\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/></cellXfs><cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>");
                        WriteSheet(archive, confidenceValue.Value, rows, summary);
                    }

                    stream.Flush(flushToDisk: true);
                }

                if (replace)
                {
                    File.Replace(tempPath, fullPath, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(tempPath, fullPath);
                }
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private static XmlReader CreateXmlReader(ZipArchive archive, string part)
        {
            ZipArchiveEntry? entry = archive.GetEntry(part);
            if (entry == null)
            {
                throw new InvalidDataException($"工作簿缺少部件：{part}。");
            }

            var settings = new XmlReaderSettings
            {
                CloseInput = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            Stream stream = entry.Open();
            try
            {
                return XmlReader.Create(stream, settings);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static List<RelationshipEntry> GetRelationships(ZipArchive archive, string part)
        {
            var result = new List<RelationshipEntry>();
            using XmlReader reader = CreateXmlReader(archive, part);
            reader.MoveToContent();
            if (!reader.IsStartElement("Relationships", PackageRelsNs))
            {
                throw new InvalidDataException($"无效的工作簿关系：{part}。");
            }

            while (reader.Read())
            {
                if (reader.Depth != 1 || !reader.IsStartElement("Relationship", PackageRelsNs))
                {
                    continue;
                }

                string? type = reader.GetAttribute("Type");
                if (string.IsNullOrEmpty(type))
                {
                    continue;
                }

                int separator = type.LastIndexOf('/');
                if (separator < 0)
                {
                    continue;
                }

                string ns = type.Substring(0, separator);
                if (!string.Equals(ns, OfficeRelsNs, StringComparison.Ordinal) &&
                    !string.Equals(ns, StrictOfficeRelsNs, StringComparison.Ordinal))
                {
                    continue;
                }

                result.Add(new RelationshipEntry
                {
                    Id = reader.GetAttribute("Id") ?? string.Empty,
                    Kind = type.Substring(separator + 1),
                    Target = reader.GetAttribute("Target") ?? string.Empty,
                    External = string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.Ordinal)
                });
            }

            return result;
        }

        private static string ResolvePart(string fromPart, RelationshipEntry relationship)
        {
            string target = relationship.Target;
            if (relationship.External ||
                string.IsNullOrEmpty(target) ||
                InvalidTargetCharsRegex.IsMatch(target) ||
                target.StartsWith("//", StringComparison.Ordinal))
            {
                throw new InvalidDataException("工作簿关系必须指向文件内部的部件。");
            }

            var baseUri = new Uri("https://xlsx.invalid/" + fromPart);
            return new Uri(baseUri, target).GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        }

        private static WorkbookLayout GetLayout(ZipArchive archive)
        {
            RelationshipEntry? office = GetRelationships(archive, "_rels/.rels")
                .FirstOrDefault(r => string.Equals(r.Kind, "officeDocument", StringComparison.Ordinal));
            if (office == null)
            {
                throw new InvalidDataException("未找到 Excel 工作簿部件。");
            }

            string workbookPart = ResolvePart(string.Empty, office);
            int sheetCount = 0;
            string? sheetId = null;
            bool date1904 = false;
            string ns;

            using (XmlReader reader = CreateXmlReader(archive, workbookPart))
            {
                reader.MoveToContent();
                ns = reader.NamespaceURI;
                if (!string.Equals(reader.LocalName, "workbook", StringComparison.Ordinal) ||
                    (!string.Equals(ns, SpreadsheetNs, StringComparison.Ordinal) &&
                     !string.Equals(ns, StrictSpreadsheetNs, StringComparison.Ordinal)))
                {
                    throw new InvalidDataException("无法识别 Excel 工作簿。");
                }

                while (reader.Read())
                {
                    if (reader.Depth == 1 && reader.IsStartElement("workbookPr", ns))
                    {
                        string? d1904 = reader.GetAttribute("date1904");
                        date1904 = string.Equals(d1904, "1", StringComparison.Ordinal) ||
                                   string.Equals(d1904, "true", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (reader.Depth == 2 && reader.IsStartElement("sheet", ns))
                    {
                        sheetCount++;
                        if (string.Equals(reader.GetAttribute("name"), SheetName, StringComparison.Ordinal))
                        {
                            if (sheetId != null)
                            {
                                throw new InvalidDataException("工作簿包含重复的「批次记录」工作表。");
                            }

                            sheetId = reader.GetAttribute("id", OfficeRelsNs);
                            if (string.IsNullOrEmpty(sheetId))
                            {
                                sheetId = reader.GetAttribute("id", StrictOfficeRelsNs);
                            }

                            if (string.IsNullOrEmpty(sheetId))
                            {
                                throw new InvalidDataException("「批次记录」缺少工作表关系。");
                            }
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(sheetId))
            {
                throw new InvalidDataException("未找到名为「批次记录」的工作表。");
            }

            int slash = workbookPart.LastIndexOf('/') + 1;
            string relsPart = workbookPart.Substring(0, slash) + "_rels/" + workbookPart.Substring(slash) + ".rels";
            string? sheet = null;
            string? sharedStrings = null;
            foreach (RelationshipEntry relationship in GetRelationships(archive, relsPart))
            {
                if (string.Equals(relationship.Kind, "worksheet", StringComparison.Ordinal) &&
                    string.Equals(relationship.Id, sheetId, StringComparison.Ordinal))
                {
                    sheet = ResolvePart(workbookPart, relationship);
                }
                else if (string.Equals(relationship.Kind, "sharedStrings", StringComparison.Ordinal))
                {
                    sharedStrings = ResolvePart(workbookPart, relationship);
                }
            }

            if (string.IsNullOrEmpty(sheet))
            {
                throw new InvalidDataException("无法定位「批次记录」的工作表部件。");
            }

            return new WorkbookLayout
            {
                Sheet = sheet,
                SharedStrings = sharedStrings,
                SingleSheet = sheetCount == 1,
                Date1904 = date1904,
                Namespace = ns
            };
        }

        private static string ReadRichText(XmlReader reader, string ns)
        {
            if (reader.IsEmptyElement)
            {
                return string.Empty;
            }

            int depth = reader.Depth;
            var sb = new StringBuilder();
            bool richRun = false;
            while (reader.Read() && reader.Depth > depth)
            {
                if (reader.NodeType != XmlNodeType.Element || !string.Equals(reader.NamespaceURI, ns, StringComparison.Ordinal))
                {
                    continue;
                }

                if (reader.Depth == depth + 1)
                {
                    richRun = string.Equals(reader.LocalName, "r", StringComparison.Ordinal);
                }

                if (string.Equals(reader.LocalName, "t", StringComparison.Ordinal) &&
                    (reader.Depth == depth + 1 || (richRun && reader.Depth == depth + 2)))
                {
                    sb.Append(reader.ReadString());
                }
            }

            string text = sb.ToString();
            if (text.Contains("_x", StringComparison.Ordinal))
            {
                text = DecodeEscapeRegex.Replace(
                    text,
                    m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
            }

            return text;
        }

        private static Dictionary<int, string> ReadSharedStrings(
            ZipArchive archive,
            WorkbookLayout layout,
            HashSet<int> indexes)
        {
            var strings = new Dictionary<int, string>();
            if (indexes.Count == 0)
            {
                return strings;
            }

            using XmlReader reader = CreateXmlReader(archive, layout.SharedStrings!);
            reader.MoveToContent();
            if (!reader.IsStartElement("sst", layout.Namespace))
            {
                throw new InvalidDataException("无法识别工作簿的共享字符串。");
            }

            int index = 0;
            while (reader.Read())
            {
                if (reader.Depth != 1 || !reader.IsStartElement("si", layout.Namespace))
                {
                    continue;
                }

                if (indexes.Contains(index))
                {
                    strings.Add(index, ReadRichText(reader, layout.Namespace));
                    if (strings.Count == indexes.Count)
                    {
                        break;
                    }
                }

                index++;
            }

            if (strings.Count != indexes.Count)
            {
                throw new InvalidDataException("「批次记录」引用了不存在的共享字符串。");
            }

            return strings;
        }

        private static string ToInvariantText(object? value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            if (value is double d)
            {
                return d.ToString("R", Invariant);
            }

            if (value is float f)
            {
                return f.ToString("R", Invariant);
            }

            if (value is IFormattable formattable)
            {
                return formattable.ToString(null, Invariant);
            }

            return value.ToString() ?? string.Empty;
        }

        private static decimal? ConvertToInput(object? value, string column, int rowNumber)
        {
            string text = ToInvariantText(value);
            if (string.IsNullOrWhiteSpace(text) && !string.Equals(column, "H", StringComparison.Ordinal))
            {
                return null;
            }

            string label = FieldLabels[column];
            if (!decimal.TryParse(text, NumberStyles.Float, Invariant, out decimal number))
            {
                throw new InvalidDataException($"第 {rowNumber} 行的{label}须为数字。");
            }

            if (text.Length > 28 || text.IndexOf('e', StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Match match = CanonicalDecimalRegex.Match(text.Trim());
                if (match.Success)
                {
                    string frac = match.Groups[2].Value;
                    string digits = (match.Groups[1].Value + frac).TrimStart('0');
                    if (digits.Length > 0)
                    {
                        string significand = digits.TrimEnd('0');
                        int exponent = 0;
                        if (match.Groups[3].Success && match.Groups[3].Length > 0 &&
                            !int.TryParse(match.Groups[3].Value, NumberStyles.AllowLeadingSign, Invariant, out exponent))
                        {
                            throw new InvalidDataException($"第 {rowNumber} 行的{label}超出数值精度。");
                        }

                        long power = (long)exponent - frac.Length + digits.Length - significand.Length;
                        if (power < -28 || Math.Max(0L, power) + significand.Length > 29 ||
                            (significand.Length == 29 && string.CompareOrdinal(significand, MaxDecimalDigits) > 0))
                        {
                            throw new InvalidDataException($"第 {rowNumber} 行的{label}超出数值精度。");
                        }
                    }
                }
            }

            switch (column)
            {
                case "D":
                    if (number < 1m || number > 1_000_000_000_000m || number != decimal.Truncate(number))
                    {
                        throw new InvalidDataException($"第 {rowNumber} 行的检验总数须为 1 至 10¹² 的整数。");
                    }
                    break;
                case "E":
                    if (number < 0m || number > 1_000_000_000_000m || number != decimal.Truncate(number))
                    {
                        throw new InvalidDataException($"第 {rowNumber} 行的不良数须为 0 至 10¹² 的整数。");
                    }
                    break;
                case "I":
                    if (number < 0m || number > 1_000_000m)
                    {
                        throw new InvalidDataException($"第 {rowNumber} 行的目标 DPPM 须在 0 至 1,000,000 之间。");
                    }
                    break;
                case "H":
                    if (number < 0.000001m || number > 0.999999m)
                    {
                        throw new InvalidDataException("H2 的置信水平须在 0.0001% 至 99.9999% 之间。");
                    }
                    break;
            }

            return number;
        }

        private static DateTime? ConvertToDate(string? value, string cellType, bool date1904, int rowNumber)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            if (string.Equals(cellType, "n", StringComparison.Ordinal))
            {
                if (double.TryParse(value, NumberStyles.Float, Invariant, out double serial) &&
                    serial >= 0.0 && serial < 2958466.0)
                {
                    double days = Math.Floor(serial);
                    if (date1904 && days <= 2957003.0)
                    {
                        return new DateTime(1904, 1, 1).AddDays(days);
                    }

                    if (!date1904 && days > 0.0 && days != 60.0)
                    {
                        // Excel 1900 date system includes bogus 1900-02-29 (serial 60).
                        if (days > 60.0)
                        {
                            days--;
                        }

                        return new DateTime(1899, 12, 31).AddDays(days);
                    }
                }
            }
            else if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", Invariant, DateTimeStyles.None, out DateTime parsed))
            {
                return parsed;
            }
            else if (string.Equals(cellType, "d", StringComparison.Ordinal))
            {
                try
                {
                    return XmlConvert.ToDateTimeOffset(value).Date;
                }
                catch
                {
                    // Fall through to unified error message below.
                }
            }

            throw new InvalidDataException($"第 {rowNumber} 行的日期无效，请使用 Excel 日期或 yyyy-MM-dd。");
        }

        private static void ReadTable(
            ZipArchive archive,
            WorkbookLayout layout,
            HashSet<int>? indexes,
            Dictionary<int, string>? strings,
            MutableWorkbookData? result)
        {
            using XmlReader reader = CreateXmlReader(archive, layout.Sheet);
            string ns = layout.Namespace;
            bool scanIndexes = indexes != null;

            reader.MoveToContent();
            if (!reader.IsStartElement("worksheet", ns))
            {
                throw new InvalidDataException("无法识别「批次记录」工作表。");
            }

            if (!reader.ReadToDescendant("sheetData", ns))
            {
                throw new InvalidDataException("「批次记录」缺少单元格数据。");
            }

            int rowNumber = 0;
            bool haveHeaders = false;
            bool haveConfidence = false;
            var cells = new Dictionary<string, string>(StringComparer.Ordinal);

            while (reader.Read() && reader.Depth > 1)
            {
                if (reader.Depth != 2 || !reader.IsStartElement("row", ns))
                {
                    continue;
                }

                rowNumber++;
                string? rowRef = reader.GetAttribute("r");
                if (!string.IsNullOrEmpty(rowRef))
                {
                    rowNumber = int.Parse(rowRef, NumberStyles.Integer, Invariant);
                }

                if (reader.IsEmptyElement || (rowNumber > 2 && rowNumber < 6))
                {
                    continue;
                }

                cells.Clear();
                string dateType = string.Empty;
                int nextColumn = 0;

                while (reader.Read() && reader.Depth > 2)
                {
                    if (reader.Depth != 3 || !reader.IsStartElement("c", ns))
                    {
                        continue;
                    }

                    string? cellRef = reader.GetAttribute("r");
                    if (!string.IsNullOrEmpty(cellRef))
                    {
                        if (cellRef.Length >= 2 && cellRef[1] >= '0' && cellRef[1] <= '9')
                        {
                            nextColumn = Columns.IndexOf(cellRef[0]);
                        }
                        else
                        {
                            nextColumn = -1;
                        }
                    }

                    int columnIndex = nextColumn;
                    if (nextColumn >= 0)
                    {
                        nextColumn++;
                    }

                    if (reader.IsEmptyElement || columnIndex < 0 || columnIndex >= 10)
                    {
                        continue;
                    }

                    string column = Columns[columnIndex].ToString();
                    if ((rowNumber == 1 && (!string.Equals(column, "A", StringComparison.Ordinal) || !layout.SingleSheet)) ||
                        (rowNumber == 2 && !string.Equals(column, "H", StringComparison.Ordinal)) ||
                        (rowNumber >= 7 && !InputColumns.Contains(column, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    string type = reader.GetAttribute("t") ?? "n";
                    if (type.Length == 0)
                    {
                        type = "n";
                    }

                    if (scanIndexes && !string.Equals(type, "s", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string? value = null;
                    while (reader.Read() && reader.Depth > 3)
                    {
                        if (reader.Depth != 4)
                        {
                            continue;
                        }

                        if (string.Equals(type, "inlineStr", StringComparison.Ordinal) && reader.IsStartElement("is", ns))
                        {
                            value = ReadRichText(reader, ns);
                        }
                        else if (reader.IsStartElement("v", ns))
                        {
                            value = reader.ReadString();
                        }
                    }

                    if (string.Equals(type, "s", StringComparison.Ordinal) && value != null)
                    {
                        if (!int.TryParse(value, NumberStyles.Integer, Invariant, out int stringIndex) || stringIndex < 0)
                        {
                            throw new InvalidDataException($"单元格 {column}{rowNumber} 的共享字符串索引无效。");
                        }

                        if (scanIndexes)
                        {
                            indexes!.Add(stringIndex);
                            continue;
                        }

                        if (strings == null || !strings.TryGetValue(stringIndex, out string? resolved))
                        {
                            throw new InvalidDataException($"单元格 {column}{rowNumber} 引用了不存在的共享字符串。");
                        }

                        value = resolved;
                    }

                    if (value != null)
                    {
                        cells[column] = value;
                        if (string.Equals(column, "A", StringComparison.Ordinal))
                        {
                            dateType = type;
                        }
                    }
                }

                if (scanIndexes)
                {
                    continue;
                }

                if (rowNumber == 1)
                {
                    cells.TryGetValue("A", out string? marker);
                    result!.IsOwned = layout.SingleSheet && string.Equals(marker, WorkbookMarker, StringComparison.Ordinal);
                    continue;
                }

                if (rowNumber == 2)
                {
                    cells.TryGetValue("H", out string? confRaw);
                    decimal? confidence = ConvertToInput(confRaw, "H", rowNumber);
                    result!.Confidence = confidence ?? 0m;
                    haveConfidence = true;
                    continue;
                }

                if (rowNumber == 6)
                {
                    for (int i = 0; i < Headers.Length; i++)
                    {
                        string column = ((char)('A' + i)).ToString();
                        cells.TryGetValue(column, out string? headerText);
                        if (!string.Equals(headerText, Headers[i], StringComparison.Ordinal))
                        {
                            throw new InvalidDataException($"「批次记录」的 {column}6 表头应为「{Headers[i]}」。");
                        }
                    }

                    haveHeaders = true;
                    continue;
                }

                if (!haveHeaders)
                {
                    throw new InvalidDataException("「批次记录」缺少第 6 行的表头。");
                }

                cells.TryGetValue("A", out string? colA);
                if (colA != null && SummaryRowRegex.IsMatch(colA))
                {
                    continue;
                }

                bool hasInput = false;
                foreach (string cellValue in cells.Values)
                {
                    if (!string.IsNullOrWhiteSpace(cellValue))
                    {
                        hasInput = true;
                        break;
                    }
                }

                if (!hasInput)
                {
                    continue;
                }

                cells.TryGetValue("B", out string? colB);
                cells.TryGetValue("C", out string? colC);
                cells.TryGetValue("D", out string? colD);
                cells.TryGetValue("E", out string? colE);
                cells.TryGetValue("I", out string? colI);

                DateTime? date = ConvertToDate(colA, dateType, layout.Date1904, rowNumber);
                decimal? total = ConvertToInput(colD, "D", rowNumber);
                decimal? defective = ConvertToInput(colE, "E", rowNumber);
                decimal? target = ConvertToInput(colI, "I", rowNumber);
                if (total.HasValue && defective.HasValue && defective.Value > total.Value)
                {
                    throw new InvalidDataException($"第 {rowNumber} 行的不良数不能大于检验总数。");
                }

                result!.Rows.Add(new DppmBatchRow
                {
                    Date = date.HasValue ? date.Value.ToString("yyyy-MM-dd", Invariant) : string.Empty,
                    Lot = colB ?? string.Empty,
                    Product = colC ?? string.Empty,
                    Total = total.HasValue ? total.Value.ToString("0", Invariant) : string.Empty,
                    Defective = defective.HasValue ? defective.Value.ToString("0", Invariant) : string.Empty,
                    Target = target.HasValue ? target.Value.ToString("0.############################", Invariant) : string.Empty,
                    Rate = null,
                    Dppm = null,
                    UpperOne = null,
                    PointVerdict = null
                });
            }

            if (!scanIndexes)
            {
                if (!haveHeaders)
                {
                    throw new InvalidDataException("「批次记录」缺少第 6 行的表头。");
                }

                if (!haveConfidence)
                {
                    throw new InvalidDataException("「批次记录」缺少 H2 的置信水平。");
                }
            }
        }

        private static XmlWriter CreateXmlWriter(ZipArchive archive, string part)
        {
            ZipArchiveEntry entry = archive.CreateEntry(part, CompressionLevel.Optimal);
            var settings = new XmlWriterSettings
            {
                CloseOutput = true,
                Encoding = Utf8NoBom,
                NewLineHandling = NewLineHandling.Entitize
            };

            Stream stream = entry.Open();
            try
            {
                return XmlWriter.Create(stream, settings);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static void WritePart(ZipArchive archive, string part, string markup)
        {
            using XmlWriter writer = CreateXmlWriter(archive, part);
            writer.WriteStartDocument();
            writer.WriteRaw(markup);
        }

        private static void WriteCell(
            XmlWriter writer,
            string reference,
            object? value,
            bool isText = false,
            string? style = null)
        {
            if (value == null || (value is string str && str.Length == 0))
            {
                return;
            }

            writer.WriteStartElement("c");
            writer.WriteAttributeString("r", reference);
            if (!string.IsNullOrEmpty(style))
            {
                writer.WriteAttributeString("s", style);
            }

            if (isText)
            {
                string textValue = value.ToString() ?? string.Empty;
                if (textValue.Contains("_x", StringComparison.Ordinal))
                {
                    textValue = EncodeEscapeRegex.Replace(textValue, "_x005F_");
                }

                writer.WriteAttributeString("t", "inlineStr");
                writer.WriteStartElement("is");
                writer.WriteStartElement("t");
                writer.WriteAttributeString("xml", "space", XmlNs, "preserve");
                writer.WriteString(textValue);
                writer.WriteEndElement();
                writer.WriteEndElement();
            }
            else
            {
                string number = ToInvariantText(value);
                if (!double.TryParse(number, NumberStyles.Float, Invariant, out double parsed) ||
                    double.IsNaN(parsed) || double.IsInfinity(parsed))
                {
                    throw new InvalidDataException($"单元格 {reference} 的数值无效。");
                }

                writer.WriteElementString("v", number.Trim());
            }

            writer.WriteEndElement();
        }

        private static void StartRow(XmlWriter writer, int rowNumber)
        {
            writer.WriteStartElement("row");
            writer.WriteAttributeString("r", rowNumber.ToString(Invariant));
        }

        private static void WriteSheet(
            ZipArchive archive,
            decimal confidence,
            IEnumerable<DppmBatchRow> rows,
            DppmSummaryResult? summary)
        {
            using XmlWriter writer = CreateXmlWriter(archive, "xl/worksheets/sheet1.xml");
            writer.WriteStartDocument();
            writer.WriteStartElement("worksheet", SpreadsheetNs);
            writer.WriteRaw("<cols><col min=\"1\" max=\"3\" width=\"19\" customWidth=\"1\"/><col min=\"4\" max=\"9\" width=\"17\" customWidth=\"1\"/><col min=\"10\" max=\"10\" width=\"25\" customWidth=\"1\"/></cols>");
            writer.WriteStartElement("sheetData");

            StartRow(writer, 1);
            writer.WriteAttributeString("hidden", "1");
            WriteCell(writer, "A1", WorkbookMarker, isText: true);
            writer.WriteEndElement();

            StartRow(writer, 2);
            WriteCell(writer, "G2", "置信水平", isText: true);
            WriteCell(writer, "H2", confidence, style: "2");
            writer.WriteEndElement();

            StartRow(writer, 6);
            for (int i = 0; i < Headers.Length; i++)
            {
                WriteCell(writer, ((char)('A' + i)).ToString() + "6", Headers[i], isText: true);
            }
            writer.WriteEndElement();

            int rowNumber = 7;
            var excelEpoch = new DateTime(1899, 12, 31);
            foreach (DppmBatchRow row in rows)
            {
                if (rowNumber > 1_048_576)
                {
                    throw new InvalidDataException("批次记录超过 Excel 的最大行数。");
                }

                DateTime? date = ConvertToDate(row.Date, string.Empty, date1904: false, rowNumber);
                decimal? total = ConvertToInput(row.Total, "D", rowNumber);
                decimal? defective = ConvertToInput(row.Defective, "E", rowNumber);
                decimal? target = ConvertToInput(row.Target, "I", rowNumber);
                if (total.HasValue && defective.HasValue && defective.Value > total.Value)
                {
                    throw new InvalidDataException($"第 {rowNumber} 行的不良数不能大于检验总数。");
                }

                StartRow(writer, rowNumber);
                if (date.HasValue)
                {
                    if (date.Value.Year < 1900)
                    {
                        throw new InvalidDataException($"第 {rowNumber} 行的 Excel 日期不能早于 1900-01-01。");
                    }

                    int serial = (date.Value - excelEpoch).Days;
                    if (serial >= 60)
                    {
                        serial++;
                    }

                    WriteCell(writer, "A" + rowNumber, serial, style: "1");
                }

                WriteCell(writer, "B" + rowNumber, row.Lot, isText: true);
                WriteCell(writer, "C" + rowNumber, row.Product, isText: true);
                WriteCell(writer, "D" + rowNumber, total);
                WriteCell(writer, "E" + rowNumber, defective);
                WriteCell(writer, "F" + rowNumber, row.Rate, style: "2");
                WriteCell(writer, "G" + rowNumber, row.Dppm);
                WriteCell(writer, "H" + rowNumber, row.UpperOne);
                WriteCell(writer, "I" + rowNumber, target);
                WriteCell(writer, "J" + rowNumber, row.PointVerdict, isText: true);
                writer.WriteEndElement();
                rowNumber++;
            }

            if (summary != null)
            {
                if (rowNumber > 1_048_576)
                {
                    throw new InvalidDataException("没有可用于累计汇总的 Excel 工作表行。");
                }

                StartRow(writer, rowNumber);
                WriteCell(writer, "A" + rowNumber, "合计 / 整体", isText: true);
                WriteCell(writer, "D" + rowNumber, summary.Total);
                WriteCell(writer, "E" + rowNumber, summary.Defective);
                WriteCell(writer, "G" + rowNumber, summary.Dppm);
                WriteCell(writer, "H" + rowNumber, summary.UpperOne);
                WriteCell(writer, "I" + rowNumber, "批次达标率", isText: true);
                WriteCell(writer, "J" + rowNumber, summary.PassRate, style: "2");
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }
    }
}
