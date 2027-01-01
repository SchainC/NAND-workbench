using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using Workbench.Core.Contracts;
using Workbench.Core.Infrastructure;
using Workbench.Core.Shell;

namespace Workbench.Core.Usage.Storage
{
    public sealed class UsageStore : IUsageStore
    {
        internal const int SchemaVersion = 1;
        internal const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
        internal const int MaxWorkbookFileBytes = 16 * 1024 * 1024;
        internal const int MaxWorkbookEntries = 1024;
        internal const int MaxWorkbookPartBytes = 16 * 1024 * 1024;
        internal const int MaxWorkbookExpandedBytes = 32 * 1024 * 1024;
        internal const int MaxWorkbookXmlCharacters = 8 * 1024 * 1024;
        internal static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

        private const string OfficeRelsNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string StrictOfficeRelsNs = "http://purl.oclc.org/ooxml/officeDocument/relationships";
        private const string PackageRelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
        private const string WorkbookRelationshipsPart = "xl/_rels/workbook.xml.rels";
        private const string TraeReportMirrorName = "trae-usage-latest.json";
        private const int ErrorSharingViolation = unchecked((int)0x80070020);
        private static readonly TimeSpan ReportCommitLockTimeout = TimeSpan.FromSeconds(30);

        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static readonly Regex DigitsOnlyRegex = new Regex(@"\A\d+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex ColumnLettersRegex = new Regex(@"\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex InvalidTargetCharsRegex = new Regex(@"[\\:#?]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex MemberDetailHeaderRegex = new Regex(@"(Token|金额)消耗(总量)?$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex DecodeEscapeRegex = new Regex(@"_x([0-9a-fA-F]{4})_", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly HashSet<string> TraeTargetSheets = new HashSet<string>(StringComparer.Ordinal)
        {
            "问答用量明细",
            "补全用量明细",
            "成员用量配额",
            "成员用量明细"
        };

        private static readonly string[] ChatRequiredHeaders =
        {
            "时间", "客户端", "模型", "Token消耗",
            "调用模型次数", "输入Token", "输出Token", "读取 Cache Token", "缓存写入/命中Token", "消耗来源"
        };

        private static readonly string[] CueRequiredHeaders =
        {
            "时间", "客户端", "模型", "Token消耗"
        };

        private static readonly JsonSerializerOptions CursorJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonSerializerOptions SettingsJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        private static readonly JsonSerializerOptions TraeReportJsonOptions = CreateTraeReportJsonOptions();
        private static readonly string[] InitializeSchemaSql = CreateInitializeSchemaSql();

        internal Action<string, string>? BeforeReportReplaceHook { get; set; }

        public string? LastMirrorSyncWarning { get; private set; }

        public void InitializeDb(string dbPath)
        {
            string fullPath = NormalizeDbPath(dbPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            UsageSqliteClient.Batch(fullPath, InitializeSchemaSql);
        }

        private static string[] CreateInitializeSchemaSql()
        {
            // The temporary CHECK constraints abort the same BEGIN IMMEDIATE batch
            // that creates an empty database. Validate before any IF NOT EXISTS can fill gaps.
            const string hasMarker = "EXISTS (SELECT 1 FROM main.sqlite_master WHERE name='usage_schema_v1' COLLATE NOCASE AND type='table')";
            return new[]
            {
                "CREATE TEMP TABLE usage_schema_check (valid INTEGER CONSTRAINT \"Usage database has unknown schema version\" CHECK(valid=1))",
                $"INSERT INTO temp.usage_schema_check SELECT {hasMarker} OR NOT EXISTS (SELECT 1 FROM main.sqlite_master WHERE name NOT GLOB 'sqlite_*')",
                "CREATE TEMP TABLE usage_layout_check (valid INTEGER CONSTRAINT \"Invalid usage_schema_v1 layout\" CHECK(valid=1))",
                ValidateLayout("usage_schema_v1", null, "version"),
                ValidateLayout("usage_events", ("id", "TEXT"), "session_id", "timestamp_utc", "model", "input_tokens", "output_tokens",
                    "cache_write_tokens", "cache_read_tokens", "cache_write_1h_tokens", "stop_reason", "cache_breakdown_known", "is_final"),
                ValidateLayout("usage_cursors", ("path", "TEXT"), "cursor_json"),
                ValidateLayout("trae_snapshots", ("id", "INTEGER"), "captured_utc", "unit", "total", "used", "period_start", "period_end", "reset_text", "source"),
                ValidateLayout("trae_report", ("id", "INTEGER"), "payload"),
                "CREATE TABLE IF NOT EXISTS usage_events (id TEXT PRIMARY KEY, session_id TEXT NOT NULL, timestamp_utc TEXT NOT NULL, model TEXT NOT NULL, input_tokens INTEGER NOT NULL, output_tokens INTEGER NOT NULL, cache_write_tokens INTEGER NOT NULL, cache_read_tokens INTEGER NOT NULL, cache_write_1h_tokens INTEGER, stop_reason TEXT, cache_breakdown_known INTEGER NOT NULL, is_final INTEGER NOT NULL)",
                "CREATE INDEX IF NOT EXISTS usage_events_time_model ON usage_events(timestamp_utc, model)",
                "CREATE TABLE IF NOT EXISTS usage_cursors (path TEXT PRIMARY KEY, cursor_json TEXT NOT NULL)",
                "CREATE TABLE IF NOT EXISTS trae_snapshots (id INTEGER PRIMARY KEY, captured_utc TEXT NOT NULL, unit TEXT, total TEXT, used TEXT, period_start TEXT, period_end TEXT, reset_text TEXT, source TEXT)",
                "CREATE TABLE IF NOT EXISTS usage_schema_v1 (version INTEGER NOT NULL)",
                $"INSERT INTO temp.usage_schema_check SELECT NOT EXISTS (SELECT 1 FROM main.usage_schema_v1 WHERE version IS NOT {SchemaVersion})"
            };

            static string ValidateLayout(string table, (string Name, string Type)? primaryKey, params string[] columns)
            {
                string requiredColumns = string.Join(",", columns.Select(column => $"'{column}'"));
                string columnInfo = $"pragma_table_info('{table}', 'main')";
                string tableExists = $"SELECT 1 FROM main.sqlite_master WHERE name='{table}' COLLATE NOCASE";
                string expectedKey = primaryKey is { } key
                    ? $"(SELECT COUNT(*) FROM {columnInfo} WHERE pk<>0)=1 AND EXISTS (SELECT 1 FROM {columnInfo} WHERE name='{key.Name}' COLLATE NOCASE AND type='{key.Type}' COLLATE NOCASE AND pk=1)"
                    : $"NOT EXISTS (SELECT 1 FROM {columnInfo} WHERE pk<>0)";
                if (primaryKey?.Type == "INTEGER")
                {
                    // Snapshot inserts rely on a rowid alias, not an indexed (e.g. DESC) or WITHOUT ROWID key.
                    expectedKey += $" AND NOT EXISTS (SELECT 1 FROM pragma_index_list('{table}', 'main') WHERE origin='pk')";
                }
                string skip = table == "trae_report" ? $"NOT EXISTS ({tableExists})" : $"NOT {hasMarker}";

                return $"INSERT INTO temp.usage_layout_check SELECT {skip} OR (" +
                    $"EXISTS ({tableExists} AND type='table') AND " +
                    $"(SELECT COUNT(*) FROM {columnInfo} WHERE name COLLATE NOCASE IN ({requiredColumns}))={columns.Length} AND " +
                    $"{expectedKey})";
            }
        }

        public void SaveClaudeScan(
            string dbPath,
            IReadOnlyList<UsageEventRecord> rows,
            IReadOnlyDictionary<string, UsageCursorState> cursors)
        {
            if (rows == null)
            {
                throw new ArgumentNullException(nameof(rows));
            }

            if (cursors == null)
            {
                throw new ArgumentNullException(nameof(cursors));
            }

            InitializeDb(dbPath);
            string fullPath = NormalizeDbPath(dbPath);

            var sqlList = new List<string>(rows.Count * 3 + cursors.Count);
            var argList = new List<object?[]?>(rows.Count * 3 + cursors.Count);

            const string updateSql =
                "UPDATE usage_events SET session_id=?,timestamp_utc=?,model=?,input_tokens=?,output_tokens=?,cache_write_tokens=?,cache_read_tokens=?,cache_write_1h_tokens=?,stop_reason=COALESCE(?,stop_reason),cache_breakdown_known=?,is_final=? WHERE id=? AND (? > is_final OR (? = is_final AND ? > output_tokens))";
            const string insertSql =
                "INSERT OR IGNORE INTO usage_events(id,session_id,timestamp_utc,model,input_tokens,output_tokens,cache_write_tokens,cache_read_tokens,cache_write_1h_tokens,stop_reason,cache_breakdown_known,is_final) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)";
            // v1 stores only the 1h split; the 5m count is total cache writes minus 1h.
            const string enrichSql = """
                UPDATE usage_events
                SET cache_breakdown_known=MAX(cache_breakdown_known, ?1),
                    cache_write_1h_tokens=COALESCE(cache_write_1h_tokens, ?2)
                WHERE id=?3 AND is_final=?4 AND output_tokens=?5
                  AND cache_write_tokens=?6 AND cache_read_tokens=?7
                  AND ((cache_breakdown_known=0 AND ?1=1) OR (cache_write_1h_tokens IS NULL AND ?2 IS NOT NULL))
                  AND (?2 IS NULL OR cache_write_1h_tokens IS NULL OR cache_write_1h_tokens=?2)
                """;
            const string cursorSql =
                "INSERT OR REPLACE INTO usage_cursors(path,cursor_json) VALUES(?,?)";

            foreach (UsageEventRecord row in rows)
            {
                if (row == null || string.IsNullOrWhiteSpace(row.Id))
                {
                    throw new ArgumentException("Each usage row requires Id.", nameof(rows));
                }

                string ts = ConvertToUtcString(ParseUtc(row.TimestampUtc));
                long inputTokens = ValidateNonNegative(row.InputTokens, nameof(row.InputTokens));
                long outputTokens = ValidateNonNegative(row.OutputTokens, nameof(row.OutputTokens));
                long cacheWrite = row.CacheWriteTokens.HasValue ? ValidateNonNegative(row.CacheWriteTokens.Value, nameof(row.CacheWriteTokens)) : 0L;
                long cacheRead = row.CacheReadTokens.HasValue ? ValidateNonNegative(row.CacheReadTokens.Value, nameof(row.CacheReadTokens)) : 0L;
                long? cacheWrite1h = row.CacheWrite1hTokens.HasValue ? ValidateNonNegative(row.CacheWrite1hTokens.Value, nameof(row.CacheWrite1hTokens)) : null;

                string? stopReason = string.IsNullOrWhiteSpace(row.StopReason) ? null : row.StopReason;
                string sessionId = row.SessionId ?? string.Empty;
                string model = string.IsNullOrEmpty(row.Model) ? "unknown" : row.Model;
                int known = row.CacheBreakdownKnown && row.CacheWriteTokens.HasValue && row.CacheReadTokens.HasValue ? 1 : 0;
                int isFinal = row.IsFinal ? 1 : 0;

                sqlList.Add(updateSql);
                argList.Add(new object?[]
                {
                    sessionId, ts, model, inputTokens, outputTokens, cacheWrite, cacheRead, cacheWrite1h,
                    stopReason, known, isFinal, row.Id, isFinal, isFinal, outputTokens
                });

                sqlList.Add(insertSql);
                argList.Add(new object?[]
                {
                    row.Id, sessionId, ts, model, inputTokens, outputTokens, cacheWrite, cacheRead, cacheWrite1h,
                    stopReason, known, isFinal
                });

                sqlList.Add(enrichSql);
                argList.Add(new object?[]
                {
                    known, cacheWrite1h, row.Id, isFinal, outputTokens, cacheWrite, cacheRead
                });
            }

            foreach (KeyValuePair<string, UsageCursorState> pair in cursors)
            {
                string json = JsonSerializer.Serialize(pair.Value, CursorJsonOptions);
                sqlList.Add(cursorSql);
                argList.Add(new object?[] { Path.GetFullPath(pair.Key), json });
            }

            if (sqlList.Count == 0)
            {
                return;
            }

            UsageSqliteClient.Batch(fullPath, sqlList, argList);
        }

        public Dictionary<string, UsageCursorState> GetCursors(string dbPath)
        {
            InitializeDb(dbPath);
            string fullPath = NormalizeDbPath(dbPath);
            List<Dictionary<string, object?>> rows = UsageSqliteClient.Query(
                fullPath,
                "SELECT path,cursor_json FROM usage_cursors");

            var result = new Dictionary<string, UsageCursorState>(StringComparer.Ordinal);
            foreach (Dictionary<string, object?> row in rows)
            {
                string? path = ReadStringOrNull(row, "path");
                string? json = ReadStringOrNull(row, "cursor_json");
                if (string.IsNullOrEmpty(path) || string.IsNullOrWhiteSpace(json))
                {
                    continue;
                }

                UsageCursorState? state = JsonSerializer.Deserialize<UsageCursorState>(json, CursorJsonOptions);
                if (state != null)
                {
                    result[path] = state;
                }
            }

            return result;
        }

        public Dictionary<string, UsagePricingEntry> LoadPricing(string? pricingPath = null)
        {
            string path = string.IsNullOrWhiteSpace(pricingPath)
                ? Path.Combine(AppContext.BaseDirectory, "UsagePricing.json")
                : pricingPath;

            var result = new Dictionary<string, UsagePricingEntry>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(path))
            {
                return result;
            }

            string raw = File.ReadAllText(path, StrictUtf8);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return result;
            }

            using JsonDocument doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(doc.RootElement, "models", out JsonElement models) ||
                models.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (JsonProperty prop in models.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                result[prop.Name] = new UsagePricingEntry
                {
                    Input = ReadNullableDecimal(prop.Value, "input"),
                    Output = ReadNullableDecimal(prop.Value, "output"),
                    CacheWrite = ReadNullableDecimal(prop.Value, "cacheWrite"),
                    CacheRead = ReadNullableDecimal(prop.Value, "cacheRead"),
                    CacheWrite1h = ReadNullableDecimal(prop.Value, "cacheWrite1h")
                };
            }

            return result;
        }

        public UsageViewData GetClaudeView(string dbPath, UsageQueryRequest query, DateTimeOffset now)
        {
            if (query == null)
            {
                throw new ArgumentNullException(nameof(query));
            }

            InitializeDb(dbPath);
            string fullPath = NormalizeDbPath(dbPath);

            string range = string.IsNullOrWhiteSpace(query.Range) ? UsageRangeNames.Days7 : query.Range;
            int page = query.Page < 1 ? 1 : query.Page;
            int pageSize = query.PageSize < 1 ? 50 : (query.PageSize > 500 ? 500 : query.PageSize);

            DateTime today = now.ToLocalTime().Date;
            int days = range switch
            {
                UsageRangeNames.Today => 1,
                UsageRangeNames.Days7 => 7,
                UsageRangeNames.Days30 => 30,
                UsageRangeNames.Heatmap => 365 + (((int)today.DayOfWeek + 6) % 7),
                _ => throw new ArgumentException($"Unsupported usage range: {range}", nameof(query))
            };

            DateTime startLocal = today.AddDays(1 - days);
            string startUtc = LocalBoundaryToUtcString(startLocal);
            string endUtc = ConvertToUtcString(now);

            bool hasSelection = range == UsageRangeNames.Heatmap
                && query.SelectionStart.HasValue
                && query.SelectionEnd.HasValue;
            DateTime selStart = hasSelection ? query.SelectionStart!.Value.Date : DateTime.MinValue;
            DateTime selEnd = hasSelection ? query.SelectionEnd!.Value.Date : DateTime.MinValue;

            string baseWhere = "timestamp_utc>=? AND timestamp_utc<=?";
            var baseArgs = new List<object?> { startUtc, endUtc };
            if (!string.IsNullOrWhiteSpace(query.Model))
            {
                baseWhere += " AND model=?";
                baseArgs.Add(query.Model);
            }

            string detailWhere = baseWhere;
            var detailArgs = new List<object?>(baseArgs);
            if (hasSelection)
            {
                detailWhere += " AND timestamp_utc>=? AND timestamp_utc<?";
                detailArgs.Add(LocalBoundaryToUtcString(selStart));
                detailArgs.Add(LocalBoundaryToUtcString(selEnd.AddDays(1)));
            }

            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                detailWhere += " AND (instr(lower(id),lower(?))>0 OR instr(lower(session_id),lower(?))>0 OR instr(lower(model),lower(?))>0 OR instr(lower(COALESCE(stop_reason,'')),lower(?))>0)";
                for (int i = 0; i < 4; i++)
                {
                    detailArgs.Add(query.Search);
                }
            }

            object?[] countArgs = detailArgs.ToArray();
            var pageArgs = new List<object?>(detailArgs) { pageSize, (page - 1) * pageSize };

            string[] sql =
            {
                $"SELECT id,session_id,timestamp_utc,model,input_tokens,output_tokens,cache_write_tokens,cache_read_tokens,cache_write_1h_tokens,stop_reason,cache_breakdown_known FROM usage_events WHERE {baseWhere}",
                "SELECT DISTINCT model FROM usage_events WHERE timestamp_utc>=? AND timestamp_utc<=? ORDER BY model",
                $"SELECT COUNT(*) AS total_count FROM usage_events WHERE {detailWhere}",
                $"SELECT id,timestamp_utc,model,input_tokens,output_tokens,cache_write_tokens,cache_read_tokens,cache_write_1h_tokens,stop_reason,cache_breakdown_known FROM usage_events WHERE {detailWhere} ORDER BY timestamp_utc DESC,id LIMIT ? OFFSET ?"
            };
            object?[]?[] args =
            {
                baseArgs.ToArray(),
                new object?[] { startUtc, endUtc },
                countArgs,
                pageArgs.ToArray()
            };

            List<Dictionary<string, object?>>[] snapshot = UsageSqliteClient.QueryBatch(fullPath, sql, args);
            List<Dictionary<string, object?>> aggregateRows = snapshot[0];
            List<Dictionary<string, object?>> optionRows = snapshot[1];
            List<Dictionary<string, object?>> countRows = snapshot[2];
            List<Dictionary<string, object?>> pageRaw = snapshot[3];

            Dictionary<string, UsagePricingEntry> pricing = LoadPricing(query.PricingPath);

            var summaryAcc = new ClaudeAccumulator();
            var modelAccumulators = new Dictionary<string, ClaudeAccumulator>(StringComparer.Ordinal);

            int bucketCount = range == UsageRangeNames.Today ? 24 : days;
            var buckets = new List<ClaudeAccumulator>(bucketCount);
            var bucketLabels = new List<string>(bucketCount);
            for (int i = 0; i < bucketCount; i++)
            {
                string label = range == UsageRangeNames.Today
                    ? startLocal.AddHours(i).ToString("HH:00", Invariant)
                    : startLocal.AddDays(i).ToString("yyyy-MM-dd", Invariant);
                bucketLabels.Add(label);
                buckets.Add(new ClaudeAccumulator());
            }

            foreach (Dictionary<string, object?> row in aggregateRows)
            {
                string model = ReadString(row, "model");
                long inputTokens = ReadInt64(row, "input_tokens");
                long outputTokens = ReadInt64(row, "output_tokens");
                long cacheWrite = ReadInt64(row, "cache_write_tokens");
                long cacheRead = ReadInt64(row, "cache_read_tokens");
                long? cacheWrite1h = ReadNullableInt64(row, "cache_write_1h_tokens");
                bool isKnown = ReadInt64(row, "cache_breakdown_known") != 0;
                long tokens = inputTokens + outputTokens + cacheWrite + cacheRead;
                decimal? cost = CalculateCost(model, inputTokens, outputTokens, cacheWrite, cacheRead, cacheWrite1h, isKnown, pricing);

                DateTimeOffset localTs = ParseUtc(ReadString(row, "timestamp_utc")).ToLocalTime();
                DateTime localDate = localTs.Date;
                int bucketIndex = range == UsageRangeNames.Today ? localTs.Hour : (int)(localDate - startLocal).TotalDays;
                if (bucketIndex >= 0 && bucketIndex < buckets.Count)
                {
                    buckets[bucketIndex].Add(tokens, inputTokens, outputTokens, cacheWrite, cacheRead, isKnown, cost);
                }

                if (hasSelection && (localDate < selStart || localDate > selEnd))
                {
                    continue;
                }

                summaryAcc.Add(tokens, inputTokens, outputTokens, cacheWrite, cacheRead, isKnown, cost);

                if (!modelAccumulators.TryGetValue(model, out ClaudeAccumulator? modelAcc))
                {
                    modelAcc = new ClaudeAccumulator();
                    modelAccumulators[model] = modelAcc;
                }

                modelAcc.Add(tokens, inputTokens, outputTokens, cacheWrite, cacheRead, isKnown, cost);
            }

            var series = new List<UsageSeriesPoint>(bucketCount);
            for (int i = 0; i < bucketCount; i++)
            {
                ClaudeAccumulator b = buckets[i];
                series.Add(new UsageSeriesPoint
                {
                    Label = bucketLabels[i],
                    CostUsd = b.UnpricedCount > 0 ? null : b.CostUsd,
                    RequestCount = b.RequestCount,
                    Records = b.RequestCount,
                    TotalTokens = b.TotalTokens,
                    CacheReadTokens = b.CacheReadTokens,
                    CacheHitRate = CalculateHitRate(b.InputTokens, b.CacheWriteTokens, b.CacheReadTokens, b.CacheKnown)
                });
            }

            var models = new List<UsageModelStats>(modelAccumulators.Count);
            foreach (string name in modelAccumulators.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                ClaudeAccumulator m = modelAccumulators[name];
                models.Add(new UsageModelStats
                {
                    Model = name,
                    CostUsd = m.UnpricedCount > 0 ? null : m.CostUsd,
                    RequestCount = m.RequestCount,
                    Records = m.RequestCount,
                    TotalTokens = m.TotalTokens,
                    InputTokens = m.InputTokens,
                    OutputTokens = m.OutputTokens,
                    CacheWriteTokens = m.CacheWriteTokens,
                    CacheReadTokens = m.CacheReadTokens,
                    CacheHitRate = CalculateHitRate(m.InputTokens, m.CacheWriteTokens, m.CacheReadTokens, m.CacheKnown)
                });
            }

            var modelOptions = new List<string>(optionRows.Count);
            foreach (Dictionary<string, object?> row in optionRows)
            {
                modelOptions.Add(ReadString(row, "model"));
            }

            int totalRows = countRows.Count > 0 ? (int)ReadInt64(countRows[0], "total_count") : 0;

            var pageRows = new List<UsageDetailRow>(pageRaw.Count);
            foreach (Dictionary<string, object?> row in pageRaw)
            {
                string model = ReadString(row, "model");
                long inputTokens = ReadInt64(row, "input_tokens");
                long outputTokens = ReadInt64(row, "output_tokens");
                long cacheWrite = ReadInt64(row, "cache_write_tokens");
                long cacheRead = ReadInt64(row, "cache_read_tokens");
                long? cacheWrite1h = ReadNullableInt64(row, "cache_write_1h_tokens");
                bool isKnown = ReadInt64(row, "cache_breakdown_known") != 0;

                pageRows.Add(new UsageDetailRow
                {
                    Id = ReadStringOrNull(row, "id"),
                    TimestampUtc = ReadString(row, "timestamp_utc"),
                    Model = model,
                    CostUsd = CalculateCost(model, inputTokens, outputTokens, cacheWrite, cacheRead, cacheWrite1h, isKnown, pricing),
                    RequestCount = 1,
                    Records = 1,
                    TotalTokens = inputTokens + outputTokens + cacheWrite + cacheRead,
                    InputTokens = inputTokens,
                    OutputTokens = outputTokens,
                    CacheWriteTokens = cacheWrite,
                    CacheReadTokens = cacheRead,
                    CacheHitRate = CalculateHitRate(inputTokens, cacheWrite, cacheRead, isKnown),
                    StopReason = ReadStringOrNull(row, "stop_reason")
                });
            }

            return new UsageViewData
            {
                IsTrae = false,
                Range = range,
                Summary = new UsageSummaryMetrics
                {
                    CostUsd = summaryAcc.UnpricedCount > 0 ? null : summaryAcc.CostUsd,
                    RequestCount = summaryAcc.RequestCount,
                    Records = summaryAcc.RequestCount,
                    TotalTokens = summaryAcc.TotalTokens,
                    InputTokens = summaryAcc.InputTokens,
                    OutputTokens = summaryAcc.OutputTokens,
                    CacheWriteTokens = summaryAcc.CacheWriteTokens,
                    CacheReadTokens = summaryAcc.CacheReadTokens,
                    CacheHitRate = CalculateHitRate(
                        summaryAcc.InputTokens,
                        summaryAcc.CacheWriteTokens,
                        summaryAcc.CacheReadTokens,
                        summaryAcc.CacheKnown),
                    UnpricedCount = summaryAcc.UnpricedCount
                },
                Series = series,
                Models = models,
                Rows = pageRows,
                ModelOptions = modelOptions,
                TotalRows = totalRows,
                Page = page,
                PageSize = pageSize
            };
        }

        public void SaveTraeSnapshot(string dbPath, TraeQuotaSnapshot snapshot)
        {
            if (snapshot == null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }

            InitializeDb(dbPath);
            string fullPath = NormalizeDbPath(dbPath);
            string capturedUtc = string.IsNullOrWhiteSpace(snapshot.CapturedUtc)
                ? ConvertToUtcString(DateTimeOffset.UtcNow)
                : ConvertToUtcString(ParseUtc(snapshot.CapturedUtc));
            string source = string.IsNullOrWhiteSpace(snapshot.Source) ? "manual" : snapshot.Source;
            if (!string.Equals(source, "manual", StringComparison.Ordinal) &&
                !string.Equals(source, "official_import", StringComparison.Ordinal))
            {
                throw new ArgumentException("Source must be manual or official_import.", nameof(snapshot));
            }

            const string sql =
                "INSERT INTO trae_snapshots(captured_utc,unit,total,used,period_start,period_end,reset_text,source) VALUES(?,?,?,?,?,?,?,?)";
            object?[] parameters =
            {
                capturedUtc,
                snapshot.Unit,
                snapshot.Total,
                snapshot.Used,
                snapshot.PeriodStart,
                snapshot.PeriodEnd,
                snapshot.ResetText,
                source
            };
            UsageSqliteClient.Batch(fullPath, new[] { sql }, new object?[]?[] { parameters });
        }

        public TraeQuotaSnapshot? GetLatestTraeSnapshot(string dbPath)
        {
            InitializeDb(dbPath);
            string fullPath = NormalizeDbPath(dbPath);
            List<Dictionary<string, object?>> rows = UsageSqliteClient.Query(
                fullPath,
                "SELECT captured_utc,unit,total,used,period_start,period_end,reset_text,source FROM trae_snapshots ORDER BY captured_utc DESC,id DESC LIMIT 1");
            if (rows.Count == 0)
            {
                return null;
            }

            Dictionary<string, object?> row = rows[0];
            return new TraeQuotaSnapshot
            {
                CapturedUtc = ReadString(row, "captured_utc"),
                Unit = ReadStringOrNull(row, "unit"),
                Total = ReadStringOrNull(row, "total"),
                Used = ReadStringOrNull(row, "used"),
                PeriodStart = ReadStringOrNull(row, "period_start"),
                PeriodEnd = ReadStringOrNull(row, "period_end"),
                ResetText = ReadStringOrNull(row, "reset_text"),
                Source = ReadStringOrNull(row, "source") ?? "manual"
            };
        }

        public TraeReportPayload? GetTraeReport(string dbPath)
        {
            string fullPath = NormalizeDbPath(dbPath);
            string usageDir = Path.GetDirectoryName(fullPath)!;
            ValidateReportCommitLockPath(usageDir);
            InitializeDb(fullPath);

            string? payload = ReadTraeReportPayload(fullPath);
            TraeReportPayload? report = payload == null ? null : DeserializeTraeReport(payload);
            if (report != null)
            {
                TrySyncReportMirror(fullPath, usageDir, payload!, out _);
            }

            return report;
        }

        public bool TryReconcileTraeMirror(string dbPath, out string? error)
        {
            string fullPath = NormalizeDbPath(dbPath);
            string usageDir = Path.GetDirectoryName(fullPath)!;
            try
            {
                ValidateReportCommitLockPath(usageDir);
                InitializeDb(fullPath);
                string? payload = ReadTraeReportPayload(fullPath);
                if (payload == null || DeserializeTraeReport(payload) == null)
                {
                    error = "SQLite has no valid TRAE report to reconcile.";
                    return false;
                }

                return TrySyncReportMirror(fullPath, usageDir, payload, out error);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ReportMirrorSyncFailed(usageDir, ex, out error);
            }
        }

        private static string? ReadTraeReportPayload(string fullPath)
        {
            List<Dictionary<string, object?>> exists = UsageSqliteClient.Query(
                fullPath,
                "SELECT name FROM sqlite_master WHERE name='trae_report' COLLATE NOCASE AND type='table'");
            if (exists.Count == 0)
            {
                return null;
            }

            List<Dictionary<string, object?>> saved = UsageSqliteClient.Query(
                fullPath,
                "SELECT payload FROM trae_report WHERE id=1");
            string? payload = saved.Count == 0 ? null : ReadStringOrNull(saved[0], "payload");
            return string.IsNullOrWhiteSpace(payload) ? null : payload;
        }

        private bool TrySyncReportMirror(string dbPath, string usageDir, string payload, out string? error)
        {
            string jsonPath = Path.Combine(usageDir, TraeReportMirrorName);
            try
            {
                byte[] expected = Utf8NoBom.GetBytes(payload);
                if (!ReportMirrorMatches(jsonPath, expected))
                {
                    using FileStream commitLock = AcquireReportCommitLock(usageDir, waitForRelease: false);
                    // A writer may have committed since the initial read. Mirror its latest commit under the same lock.
                    string? latest = ReadTraeReportPayload(dbPath);
                    if (!string.Equals(latest, payload, StringComparison.Ordinal))
                    {
                        if (latest == null || DeserializeTraeReport(latest) == null)
                        {
                            throw new IOException("SQLite has no valid TRAE report to reconcile.");
                        }

                        expected = Utf8NoBom.GetBytes(latest);
                    }

                    if (!ReportMirrorMatches(jsonPath, expected))
                    {
                        WriteReportMirror(jsonPath, expected);
                    }
                }

                LastMirrorSyncWarning = error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ReportMirrorSyncFailed(usageDir, ex, out error);
            }
        }

        private bool ReportMirrorSyncFailed(string usageDir, Exception failure, out string? error)
        {
            string jsonPath = Path.Combine(usageDir, TraeReportMirrorName);
            LastMirrorSyncWarning = error = $"Could not synchronize TRAE report mirror \"{jsonPath}\": {failure.Message}";
            return false;
        }

        public void SaveTraeReport(string dbPath, TraeReportPayload report, bool skipSnapshot = false)
        {
            if (report == null)
            {
                throw new ArgumentNullException(nameof(report));
            }

            string fullDbPath = NormalizeDbPath(dbPath);
            string usageDir = Path.GetDirectoryName(fullDbPath)!;
            ValidateReportCommitLockPath(usageDir);
            InitializeDb(fullDbPath);
            using FileStream commitLock = AcquireReportCommitLock(usageDir);
            string time = ConvertToUtcString(DateTimeOffset.UtcNow);
            string unit = string.IsNullOrEmpty(report.Unit) ? "元" : report.Unit;

            var details = new TraeReportPayload
            {
                CapturedUtc = time,
                Unit = unit,
                Used = report.Used,
                Total = report.Total,
                PeriodStart = report.PeriodStart,
                PeriodEnd = report.PeriodEnd,
                ResetDate = report.ResetDate,
                CueTokens = report.CueTokens,
                Models = report.Models ?? new List<TraeBillingModelItem>(),
                Overage = report.Overage ?? new List<Dictionary<string, object?>>(),
                OveragePanel = report.OveragePanel,
                EnterprisePanel = report.EnterprisePanel,
                ExportedUtc = report.ExportedUtc,
                Date = report.Date,
                Signature = report.Signature,
                SyncSource = report.SyncSource,
                Periods = report.Periods ?? new List<Dictionary<string, string?>>(),
                Limits = report.Limits ?? new List<Dictionary<string, string?>>(),
                Rows = report.Rows ?? new List<TraeReportRow>(),
                SkipSnapshot = false
            };

            string json = JsonSerializer.Serialize(details, TraeReportJsonOptions);
            bool writeSnapshot = !skipSnapshot && !report.SkipSnapshot && report.Total.HasValue && report.Used.HasValue;

            WriteReportMirror(Path.Combine(usageDir, TraeReportMirrorName), Utf8NoBom.GetBytes(json), (tmpPath, jsonPath) =>
            {
                var sqlList = new List<string>(3)
                {
                    "CREATE TABLE IF NOT EXISTS trae_report (id INTEGER PRIMARY KEY, payload TEXT NOT NULL)",
                    "INSERT OR REPLACE INTO trae_report(id,payload) VALUES(1,?)"
                };
                var argList = new List<object?[]?>(3)
                {
                    null,
                    new object?[] { json }
                };

                if (writeSnapshot)
                {
                    sqlList.Add("INSERT INTO trae_snapshots(captured_utc,unit,total,used,period_start,period_end,reset_text,source) VALUES(?,?,?,?,?,?,?,?)");
                    argList.Add(new object?[]
                    {
                        time,
                        unit,
                        report.Total!.Value.ToString(Invariant),
                        report.Used!.Value.ToString(Invariant),
                        report.PeriodStart,
                        report.PeriodEnd,
                        (report.ResetDate ?? string.Empty) + " 重置",
                        "official_import"
                    });
                }

                // Commit SQLite first so a crash before JSON replace leaves the DB consistent.
                UsageSqliteClient.Batch(fullDbPath, sqlList, argList);

                BeforeReportReplaceHook?.Invoke(tmpPath, jsonPath);
            });
            LastMirrorSyncWarning = null;
        }

        private static string ValidateReportCommitLockPath(string usageDir)
        {
            string lockPath = Path.Combine(usageDir, "trae-report-commit.lock");
            // The guard walks all ancestors, including the usage directory.
            ReparsePointGuard.ValidatePath(lockPath);
            return lockPath;
        }

        private static FileStream AcquireReportCommitLock(string usageDir, bool waitForRelease = true)
        {
            // File sharing applies to the lock file itself, including when the
            // same physical directory is reached through a different spelling or alias.
            // This lock is separate from trae-sync.lock, which sync callers may already hold.
            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                string lockPath = ValidateReportCommitLockPath(usageDir);
                try
                {
                    return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                }
                catch (IOException ex) when (ex.HResult == ErrorSharingViolation)
                {
                    if (!waitForRelease)
                    {
                        throw new IOException($"The TRAE report commit lock is held: \"{lockPath}\".", ex);
                    }

                    if (Stopwatch.GetElapsedTime(start) >= ReportCommitLockTimeout)
                    {
                        throw new IOException("Timed out waiting for the TRAE report commit lock.", ex);
                    }

                    Thread.Sleep(25);
                }
            }
        }

        private static bool ReportMirrorMatches(string path, byte[] expected)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length != expected.Length)
                {
                    return false;
                }

                Span<byte> buffer = stackalloc byte[4096];
                for (int offset = 0; offset < expected.Length;)
                {
                    int length = Math.Min(buffer.Length, expected.Length - offset);
                    Span<byte> chunk = buffer[..length];
                    if (stream.ReadAtLeast(chunk, length, throwOnEndOfStream: false) != length ||
                        !chunk.SequenceEqual(expected.AsSpan(offset, length)))
                    {
                        return false;
                    }

                    offset += length;
                }

                return stream.ReadByte() == -1;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        private static void WriteReportMirror(string jsonPath, byte[] bytes, Action<string, string>? beforeReplace = null)
        {
            string tmpPath = jsonPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                beforeReplace?.Invoke(tmpPath, jsonPath);
                if (File.Exists(jsonPath))
                {
                    File.Replace(tmpPath, jsonPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmpPath, jsonPath);
                }
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }

        public UsageViewData GetTraeView(string dbPath, UsageQueryRequest query, DateTimeOffset now)
        {
            if (query == null)
            {
                throw new ArgumentNullException(nameof(query));
            }

            TraeReportPayload? report = GetTraeReport(dbPath);
            string range = string.IsNullOrWhiteSpace(query.Range) ? UsageRangeNames.Days7 : query.Range;
            DateTime today = now.ToOffset(BeijingOffset).Date;
            DateTime? lastDay = null;
            if (!string.IsNullOrWhiteSpace(report?.Date))
            {
                lastDay = DateTime.ParseExact(report!.Date!, "yyyy-MM-dd", Invariant, DateTimeStyles.None);
            }

            int days = range switch
            {
                UsageRangeNames.Today => 1,
                UsageRangeNames.Days7 => 7,
                UsageRangeNames.Days30 => 30,
                UsageRangeNames.Heatmap => 365 + (((int)today.DayOfWeek + 6) % 7),
                _ => throw new ArgumentException($"Unsupported usage range: {range}", nameof(query))
            };

            DateTime start = today.AddDays(1 - days);
            bool hourly = range == UsageRangeNames.Today;
            int count = hourly ? 24 : days;

            var series = new List<UsageSeriesPoint>(count);
            for (int i = 0; i < count; i++)
            {
                string label = hourly
                    ? start.AddHours(i).ToString("HH:mm", Invariant)
                    : start.AddDays(i).ToString("yyyy-MM-dd", Invariant);
                DateTime day = hourly ? today : start.AddDays(i);
                bool known = lastDay.HasValue && day >= lastDay.Value.AddDays(-29) && day <= lastDay.Value;
                long? zero = known ? 0L : null;
                series.Add(new UsageSeriesPoint
                {
                    Label = label,
                    TotalTokens = zero,
                    RequestCount = zero,
                    Records = zero,
                    CostUsd = null,
                    CacheHitRate = null,
                    OutsideRange = !known
                });
            }

            var summary = new UsageSummaryMetrics
            {
                Records = 0,
                CostUsd = null,
                CacheHitRate = null
            };
            var models = new Dictionary<string, UsageModelStats>(StringComparer.Ordinal);
            var options = new HashSet<string>(StringComparer.Ordinal);
            var filtered = new List<UsageDetailRow>();

            bool hasSelection = range == UsageRangeNames.Heatmap
                && query.SelectionStart.HasValue
                && query.SelectionEnd.HasValue;
            DateTime selStart = hasSelection ? query.SelectionStart!.Value.Date : DateTime.MinValue;
            DateTime selEnd = hasSelection ? query.SelectionEnd!.Value.Date : DateTime.MinValue;

            if (report?.Rows != null)
            {
                foreach (TraeReportRow record in report.Rows)
                {
                    DateTimeOffset ts = ParseUtc(record.TimestampUtc).ToOffset(BeijingOffset);
                    if (ts.Date < start || ts > now)
                    {
                        continue;
                    }

                    options.Add(record.Model);
                    if (!string.IsNullOrWhiteSpace(query.Model) &&
                        !string.Equals(record.Model, query.Model, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    UsageDetailRow row = ConvertToTraeUsageRow(record);
                    int idx = hourly ? ts.Hour : (int)(ts.Date - start).TotalDays;
                    if (idx >= 0 && idx < series.Count)
                    {
                        UsageSeriesPoint bucket = series[idx];
                        long priorRecords = bucket.Records ?? 0L;
                        bucket.TotalTokens = (bucket.TotalTokens ?? 0L) + (row.TotalTokens ?? 0L);
                        if (row.RequestCount.HasValue)
                        {
                            bucket.RequestCount = (bucket.RequestCount ?? 0L) + row.RequestCount.Value;
                        }
                        else if (priorRecords == 0)
                        {
                            bucket.RequestCount = null;
                        }

                        if (row.CacheReadTokens.HasValue)
                        {
                            bucket.CacheReadTokens = (bucket.CacheReadTokens ?? 0L) + row.CacheReadTokens.Value;
                        }

                        bucket.Records = priorRecords + 1L;
                    }

                    if (hasSelection && (ts.Date < selStart || ts.Date > selEnd))
                    {
                        continue;
                    }

                    if (!models.TryGetValue(row.Model, out UsageModelStats? modelStats))
                    {
                        modelStats = new UsageModelStats { Model = row.Model, Records = 0 };
                        models[row.Model] = modelStats;
                    }

                    AccumulateTraeSummary(summary, row);
                    AccumulateTraeModel(modelStats, row);

                    if (!string.IsNullOrWhiteSpace(query.Search))
                    {
                        string searchText = $"{row.Model} {row.Id} {row.Client} {row.Source}";
                        if (searchText.IndexOf(query.Search, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }
                    }

                    filtered.Add(row);
                }
            }

            if (report != null && summary.Records == 0 && lastDay.HasValue && lastDay.Value == today &&
                (!hasSelection || selStart >= lastDay.Value.AddDays(-29)))
            {
                summary.TotalTokens = 0L;
                summary.RequestCount = 0L;
            }

            // Divide only after aggregation to preserve odd totals accurately (e.g. 101 -> 50.5).
            summary.BillableTokens = GetBillableTokens(summary.TotalTokens);
            foreach (UsageModelStats modelStats in models.Values)
            {
                modelStats.BillableTokens = GetBillableTokens(modelStats.TotalTokens);
            }

            foreach (UsageSeriesPoint point in series)
            {
                point.BillableTokens = GetBillableTokens(point.TotalTokens);
            }

            int pageSize = Math.Max(1, query.PageSize);
            int totalPages = (int)Math.Ceiling(filtered.Count / (double)pageSize);
            int page = Math.Max(1, Math.Min(query.Page, totalPages));

            List<UsageDetailRow> pageRows = filtered
                .OrderByDescending(r => r.TimestampUtc, StringComparer.Ordinal)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            return new UsageViewData
            {
                IsTrae = true,
                Range = range,
                Summary = summary,
                Models = models.Values.OrderByDescending(m => m.TotalTokens ?? long.MinValue).ToList(),
                Rows = pageRows,
                Series = report != null ? series : new List<UsageSeriesPoint>(),
                ModelOptions = options.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                TotalRows = filtered.Count,
                Page = page,
                PageSize = pageSize,
                ExportedUtc = report?.ExportedUtc,
                BillingModels = report?.Models ?? new List<TraeBillingModelItem>(),
                Overage = report?.Overage ?? new List<Dictionary<string, object?>>(),
                CueTokens = report?.CueTokens,
                Periods = report?.Periods ?? new List<Dictionary<string, string?>>(),
                Limits = report?.Limits ?? new List<Dictionary<string, string?>>(),
                OveragePanel = report?.OveragePanel,
                EnterprisePanel = report?.EnterprisePanel
            };
        }

        public TraeReportPayload ReadTraeWorkbook(string xlsxPath)
        {
            if (string.IsNullOrWhiteSpace(xlsxPath))
            {
                throw new ArgumentException("Workbook path is required.", nameof(xlsxPath));
            }

            string fullPath = Path.GetFullPath(xlsxPath);
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxWorkbookFileBytes)
            {
                throw new InvalidDataException("TRAE workbook exceeds the compressed file size limit.");
            }

            byte[] workbookBytes = new byte[(int)stream.Length];
            stream.ReadExactly(workbookBytes);
            var parts = new WorkbookParts(workbookBytes);

            XmlDocument workbookDoc = ReadWorkbookXmlPart(parts, "xl/workbook.xml");
            Dictionary<string, string> relationships = ReadWorkbookRelationships(parts, WorkbookRelationshipsPart);
            foreach (string part in parts.RelationshipParts)
            {
                if (part != WorkbookRelationshipsPart)
                {
                    ReadWorkbookRelationships(parts, part);
                }
            }
            List<string> sharedStrings = ReadSharedStrings(parts);

            var rows = new List<TraeReportRow>();
            var periods = new List<Dictionary<string, string?>>();
            var limits = new List<Dictionary<string, string?>>();
            var loaded = new HashSet<string>(StringComparer.Ordinal);

            foreach (XmlElement sheet in FindElementsByLocalName(workbookDoc.DocumentElement, "sheet"))
            {
                string sheetName = sheet.GetAttribute("name");
                if (!TraeTargetSheets.Contains(sheetName))
                {
                    continue;
                }

                string relId = sheet.GetAttribute("id", OfficeRelsNs);
                if (string.IsNullOrEmpty(relId))
                {
                    relId = sheet.GetAttribute("id", StrictOfficeRelsNs);
                }

                if (string.IsNullOrEmpty(relId))
                {
                    relId = sheet.GetAttribute("r:id");
                }

                if (string.IsNullOrEmpty(relId) || !relationships.TryGetValue(relId, out string? part))
                {
                    throw new InvalidDataException($"TRAE 工作表 {sheetName} 缺少有效关系。");
                }

                XmlDocument sheetDoc = ReadWorkbookXmlPart(parts, part);
                var headers = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (XmlElement rowEl in FindElementsByLocalName(sheetDoc.DocumentElement, "row"))
                {
                    string rowNumber = rowEl.GetAttribute("r");
                    var record = new Dictionary<string, string?>(StringComparer.Ordinal);
                    bool isHeaderRow = string.Equals(rowNumber, "1", StringComparison.Ordinal);

                    foreach (XmlElement cellEl in FindElementsByLocalName(rowEl, "c"))
                    {
                        string reference = cellEl.GetAttribute("r");
                        string col = ColumnLettersRegex.Replace(reference, string.Empty);
                        string cellType = cellEl.GetAttribute("t");
                        string value = ReadCellValue(cellEl, cellType, sharedStrings);

                        if (isHeaderRow)
                        {
                            headers[col] = value.Trim();
                            continue;
                        }

                        if (!headers.TryGetValue(col, out string? key) || string.IsNullOrEmpty(key))
                        {
                            continue;
                        }

                        // Never import member identity columns from summary sheets.
                        if (string.Equals(sheetName, "成员用量配额", StringComparison.Ordinal) &&
                            !key.EndsWith("限额", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (string.Equals(sheetName, "成员用量明细", StringComparison.Ordinal) &&
                            !string.Equals(key, "周期", StringComparison.Ordinal) &&
                            !MemberDetailHeaderRegex.IsMatch(key))
                        {
                            continue;
                        }

                        record[key] = value == "-" || value.Length == 0 ? null : value;
                    }

                    if (isHeaderRow)
                    {
                        if (string.Equals(sheetName, "问答用量明细", StringComparison.Ordinal) ||
                            string.Equals(sheetName, "补全用量明细", StringComparison.Ordinal))
                        {
                            string[] required = string.Equals(sheetName, "问答用量明细", StringComparison.Ordinal)
                                ? ChatRequiredHeaders
                                : CueRequiredHeaders;
                            var headerSet = new HashSet<string>(headers.Values, StringComparer.Ordinal);
                            foreach (string req in required)
                            {
                                if (!headerSet.Contains(req))
                                {
                                    throw new InvalidDataException($"{sheetName} 缺少 {req} 列。");
                                }
                            }
                        }

                        continue;
                    }

                    if (string.Equals(sheetName, "成员用量配额", StringComparison.Ordinal))
                    {
                        limits.Add(record);
                        continue;
                    }

                    if (string.Equals(sheetName, "成员用量明细", StringComparison.Ordinal))
                    {
                        periods.Add(record);
                        continue;
                    }

                    if (record.Count == 0)
                    {
                        continue;
                    }

                    string? timeRaw = GetDictValue(record, "时间");
                    if (string.IsNullOrWhiteSpace(timeRaw))
                    {
                        throw new InvalidDataException("TRAE 导出明细缺少时间。");
                    }

                    DateTime localTime = DateTime.ParseExact(timeRaw, "yyyy-MM-dd HH:mm:ss", Invariant, DateTimeStyles.None);
                    var dto = new DateTimeOffset(localTime, BeijingOffset);
                    bool isCue = string.Equals(sheetName, "补全用量明细", StringComparison.Ordinal);

                    string? model = GetDictValue(record, "模型");
                    string? tokenRaw = GetDictValue(record, "Token消耗");
                    if (string.IsNullOrEmpty(model) || tokenRaw == null || !DigitsOnlyRegex.IsMatch(tokenRaw))
                    {
                        throw new InvalidDataException("TRAE 导出明细缺少模型或 Token 总量。");
                    }

                    string? callCountRaw = GetDictValue(record, "调用模型次数");
                    if (!isCue && (callCountRaw == null || !DigitsOnlyRegex.IsMatch(callCountRaw)))
                    {
                        throw new InvalidDataException("TRAE 导出明细缺少调用次数。");
                    }

                    foreach (KeyValuePair<string, string?> kv in record)
                    {
                        if (kv.Key.IndexOf("Token", StringComparison.Ordinal) >= 0 &&
                            kv.Value != null &&
                            !DigitsOnlyRegex.IsMatch(kv.Value))
                        {
                            throw new InvalidDataException($"TRAE 导出字段 {kv.Key} 不是有效的 Token 数。");
                        }
                    }

                    rows.Add(new TraeReportRow
                    {
                        TimestampUtc = ConvertToUtcString(dto),
                        Id = GetDictValue(record, "Session ID"),
                        Model = model,
                        Client = GetDictValue(record, "客户端"),
                        Source = isCue ? "CUE 补全" : GetDictValue(record, "消耗来源"),
                        TotalTokens = long.Parse(tokenRaw, Invariant),
                        RequestCount = ParseNullableLong(callCountRaw),
                        InputTokens = ParseNullableLong(GetDictValue(record, "输入Token")),
                        OutputTokens = ParseNullableLong(GetDictValue(record, "输出Token")),
                        CacheReadTokens = ParseNullableLong(GetDictValue(record, "读取 Cache Token")),
                        CacheWriteTokens = ParseNullableLong(GetDictValue(record, "缓存写入/命中Token")),
                        OriginalTokens = GetDictValue(record, "Token消耗（折前）"),
                        OriginalInput = GetDictValue(record, "输入Token（折前）"),
                        OriginalOutput = GetDictValue(record, "输出Token（折前）"),
                        OriginalRead = GetDictValue(record, "读取 Cache Token（折前）"),
                        OriginalWrite = GetDictValue(record, "缓存写入/命中Token（折前）")
                    });
                }

                loaded.Add(sheetName);
            }

            if (!loaded.Contains("问答用量明细") || !loaded.Contains("补全用量明细"))
            {
                throw new InvalidDataException("TRAE 导出文件缺少明细表。");
            }

            return new TraeReportPayload
            {
                Rows = rows,
                Periods = periods,
                Limits = limits,
                ExportedUtc = DateTimeOffset.UtcNow.ToString("o", Invariant)
            };
        }

        public UsageSettingsData LoadSettings(string settingsPath)
        {
            try { return ReadSettings(settingsPath, strictAutoCheck: false); }
            catch { return new UsageSettingsData(); }
        }

        public bool IsTraeAutoCheckEnabled(string settingsPath) =>
            ReadSettings(settingsPath, strictAutoCheck: true).AutoTrae;

        private static UsageSettingsData ReadSettings(string settingsPath, bool strictAutoCheck)
        {
            var settings = new UsageSettingsData();
            if (string.IsNullOrWhiteSpace(settingsPath)) return settings;

            string raw;
            try { raw = File.ReadAllText(settingsPath, StrictUtf8); }
            catch (FileNotFoundException) { return settings; }
            catch (DirectoryNotFoundException) { return settings; }

            using JsonDocument doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                if (strictAutoCheck) throw new InvalidDataException("无法读取用量设置。");
                return settings;
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, "Root", out JsonElement rootEl) &&
                rootEl.ValueKind == JsonValueKind.String)
            {
                settings.Root = rootEl.GetString() ?? string.Empty;
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, "RefreshOnVisible", out JsonElement refreshEl) &&
                (refreshEl.ValueKind == JsonValueKind.True || refreshEl.ValueKind == JsonValueKind.False))
            {
                settings.RefreshOnVisible = refreshEl.GetBoolean();
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, "AutoTrae", out JsonElement autoEl))
            {
                if (autoEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    settings.AutoTrae = autoEl.GetBoolean();
                else if (strictAutoCheck)
                    throw new InvalidDataException("无法读取 TRAE 自动检查设置。");
            }

            return settings;
        }

        public void SaveSettings(string settingsPath, UsageSettingsData settings)
        {
            if (settings == null)
            {
                throw new ArgumentNullException(nameof(settings));
            }

            string json = JsonSerializer.Serialize(settings, SettingsJsonOptions);
            AtomicJsonWriter.WriteAtomic(settingsPath, json);
        }

        internal static string ConvertToUtcString(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString(UtcFormat, Invariant);
        }

        internal static DateTimeOffset ParseUtc(string value)
        {
            return DateTimeOffset.Parse(value, Invariant, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces);
        }

        internal static string LocalBoundaryToUtcString(DateTime localTime)
        {
            DateTime unspecified = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
            TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(unspecified);
            return ConvertToUtcString(new DateTimeOffset(unspecified, offset));
        }

        internal static long GetActualTokens(TraeReportRow record)
        {
            if (!string.IsNullOrEmpty(record.OriginalTokens))
            {
                return long.Parse(record.OriginalTokens, NumberStyles.Integer, Invariant);
            }

            return record.TotalTokens;
        }

        internal static decimal? GetBillableTokens(long? actualTokens)
        {
            return actualTokens.HasValue ? actualTokens.Value / 2m : null;
        }

        internal static UsageDetailRow ConvertToTraeUsageRow(TraeReportRow record)
        {
            long actual = GetActualTokens(record);
            bool hasOriginal = !string.IsNullOrEmpty(record.OriginalTokens);
            return new UsageDetailRow
            {
                TimestampUtc = record.TimestampUtc,
                Id = record.Id,
                Model = record.Model,
                Client = record.Client,
                Source = record.Source,
                RequestCount = record.RequestCount,
                Records = 1,
                TotalTokens = actual,
                BillableTokens = GetBillableTokens(actual),
                OfficialTokens = record.TotalTokens,
                InputTokens = hasOriginal ? ParseNullableLong(record.OriginalInput) : record.InputTokens,
                OutputTokens = hasOriginal ? ParseNullableLong(record.OriginalOutput) : record.OutputTokens,
                CacheReadTokens = hasOriginal ? ParseNullableLong(record.OriginalRead) : record.CacheReadTokens,
                CacheWriteTokens = hasOriginal ? ParseNullableLong(record.OriginalWrite) : record.CacheWriteTokens
            };
        }

        internal static decimal? CalculateCost(
            string model,
            long inputTokens,
            long outputTokens,
            long cacheWriteTokens,
            long cacheReadTokens,
            long? cacheWrite1hTokens,
            bool cacheBreakdownKnown,
            IReadOnlyDictionary<string, UsagePricingEntry> pricing)
        {
            if (!cacheBreakdownKnown ||
                !TryGetPricingEntry(pricing, model, out UsagePricingEntry? entry) ||
                entry is null)
            {
                return null;
            }

            if (!entry.Input.HasValue || !entry.Output.HasValue || !entry.CacheWrite.HasValue || !entry.CacheRead.HasValue)
            {
                return null;
            }

            if (!cacheWrite1hTokens.HasValue && cacheWriteTokens > 0 &&
                entry.CacheWrite1h.HasValue && entry.CacheWrite1h.Value != entry.CacheWrite.Value)
            {
                return null;
            }

            const decimal million = 1_000_000m;
            decimal cost = (
                inputTokens * entry.Input.Value +
                outputTokens * entry.Output.Value +
                cacheWriteTokens * entry.CacheWrite.Value +
                cacheReadTokens * entry.CacheRead.Value) / million;

            if (cacheWrite1hTokens.HasValue && cacheWrite1hTokens.Value > 0)
            {
                if (!entry.CacheWrite1h.HasValue)
                {
                    return null;
                }

                cost += (cacheWrite1hTokens.Value * (entry.CacheWrite1h.Value - entry.CacheWrite.Value)) / million;
            }

            return cost;
        }

        private static bool TryGetPricingEntry(
            IReadOnlyDictionary<string, UsagePricingEntry> pricing,
            string model,
            out UsagePricingEntry? entry)
        {
            if (pricing.TryGetValue(model, out entry))
            {
                return true;
            }

            foreach (KeyValuePair<string, UsagePricingEntry> kv in pricing)
            {
                if (string.Equals(kv.Key, model, StringComparison.OrdinalIgnoreCase))
                {
                    entry = kv.Value;
                    return true;
                }
            }

            entry = null;
            return false;
        }

        internal static decimal? CalculateHitRate(long inputTokens, long writeTokens, long readTokens, bool known)
        {
            if (!known)
            {
                return null;
            }

            decimal denom = (decimal)inputTokens + writeTokens + readTokens;
            if (denom == 0m)
            {
                return null;
            }

            return (readTokens * 100m) / denom;
        }

        private static void AccumulateTraeSummary(UsageSummaryMetrics target, UsageDetailRow row)
        {
            target.Records++;
            if (row.TotalTokens.HasValue) target.TotalTokens = (target.TotalTokens ?? 0L) + row.TotalTokens.Value;
            if (row.InputTokens.HasValue) target.InputTokens = (target.InputTokens ?? 0L) + row.InputTokens.Value;
            if (row.OutputTokens.HasValue) target.OutputTokens = (target.OutputTokens ?? 0L) + row.OutputTokens.Value;
            if (row.CacheReadTokens.HasValue) target.CacheReadTokens = (target.CacheReadTokens ?? 0L) + row.CacheReadTokens.Value;
            if (row.CacheWriteTokens.HasValue) target.CacheWriteTokens = (target.CacheWriteTokens ?? 0L) + row.CacheWriteTokens.Value;
            if (row.RequestCount.HasValue) target.RequestCount = (target.RequestCount ?? 0L) + row.RequestCount.Value;
            if (row.OfficialTokens.HasValue) target.OfficialTokens = (target.OfficialTokens ?? 0L) + row.OfficialTokens.Value;
        }

        private static void AccumulateTraeModel(UsageModelStats target, UsageDetailRow row)
        {
            target.Records++;
            if (row.TotalTokens.HasValue) target.TotalTokens = (target.TotalTokens ?? 0L) + row.TotalTokens.Value;
            if (row.InputTokens.HasValue) target.InputTokens = (target.InputTokens ?? 0L) + row.InputTokens.Value;
            if (row.OutputTokens.HasValue) target.OutputTokens = (target.OutputTokens ?? 0L) + row.OutputTokens.Value;
            if (row.CacheReadTokens.HasValue) target.CacheReadTokens = (target.CacheReadTokens ?? 0L) + row.CacheReadTokens.Value;
            if (row.CacheWriteTokens.HasValue) target.CacheWriteTokens = (target.CacheWriteTokens ?? 0L) + row.CacheWriteTokens.Value;
            if (row.RequestCount.HasValue) target.RequestCount = (target.RequestCount ?? 0L) + row.RequestCount.Value;
            if (row.OfficialTokens.HasValue) target.OfficialTokens = (target.OfficialTokens ?? 0L) + row.OfficialTokens.Value;
        }

        private static string NormalizeDbPath(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                throw new ArgumentException("DbPath is required.", nameof(dbPath));
            }

            return Path.GetFullPath(dbPath);
        }

        private static long ValidateNonNegative(long value, string name)
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(name, "Token count must be a non-negative integer.");
            }

            return value;
        }

        private static string ReadString(Dictionary<string, object?> row, string key)
        {
            return row.TryGetValue(key, out object? value) && value != null
                ? Convert.ToString(value, Invariant) ?? string.Empty
                : string.Empty;
        }

        private static string? ReadStringOrNull(Dictionary<string, object?> row, string key)
        {
            if (!row.TryGetValue(key, out object? value) || value == null)
            {
                return null;
            }

            return Convert.ToString(value, Invariant);
        }

        private static long ReadInt64(Dictionary<string, object?> row, string key)
        {
            if (!row.TryGetValue(key, out object? value) || value == null)
            {
                return 0L;
            }

            return Convert.ToInt64(value, Invariant);
        }

        private static long? ReadNullableInt64(Dictionary<string, object?> row, string key)
        {
            if (!row.TryGetValue(key, out object? value) || value == null)
            {
                return null;
            }

            return Convert.ToInt64(value, Invariant);
        }

        private static long? ParseNullableLong(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value == "-")
            {
                return null;
            }

            return long.TryParse(value.Trim(), NumberStyles.Integer, Invariant, out long parsed)
                ? parsed
                : null;
        }

        private static decimal? ReadNullableDecimal(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String &&
                decimal.TryParse(value.GetString(), NumberStyles.Number, Invariant, out decimal parsed))
            {
                return parsed;
            }

            return null;
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.TryGetProperty(name, out value))
            {
                return true;
            }

            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        private static string? GetDictValue(Dictionary<string, string?> dict, string key)
        {
            return dict.TryGetValue(key, out string? value) ? value : null;
        }

        private sealed class WorkbookParts
        {
            private const uint EndOfCentralDirectorySignature = 0x06054B50;
            private const uint CentralHeaderSignature = 0x02014B50;
            private const uint LocalHeaderSignature = 0x04034B50;
            private const uint DataDescriptorSignature = 0x08074B50;
            private const int EndOfCentralDirectorySize = 22;
            private const int CentralHeaderSize = 46;
            private const int LocalHeaderSize = 30;
            private const ushort HasDataDescriptor = 0x0008;
            private const ushort SupportedFlags = 0x080E; // UTF-8, data descriptor, and deflate options.
            private static readonly uint[] CrcTable = BuildCrcTable();

            private readonly Dictionary<string, byte[]> _parts;

            private readonly record struct ZipEntryHeader(string Name, int NameOffset, int NameLength,
                ushort Flags, ushort Compression, uint Crc, uint CompressedSize, uint ExpandedSize, uint LocalOffset);

            public WorkbookParts(byte[] raw)
            {
                int endRecord = FindEndOfCentralDirectory(raw);
                ushort entryCount = ReadUInt16(raw, endRecord + 10);
                uint directorySize = ReadUInt32(raw, endRecord + 12);
                uint directoryOffset = ReadUInt32(raw, endRecord + 16);
                if (ReadUInt16(raw, endRecord + 4) != 0 || ReadUInt16(raw, endRecord + 6) != 0 ||
                    ReadUInt16(raw, endRecord + 8) != entryCount || entryCount == ushort.MaxValue ||
                    directorySize == uint.MaxValue || directoryOffset == uint.MaxValue ||
                    (long)directoryOffset + directorySize != endRecord)
                {
                    throw new InvalidDataException("TRAE workbook has an invalid, multi-disk, or Zip64 central directory.");
                }
                if (entryCount > MaxWorkbookEntries)
                {
                    throw new InvalidDataException("TRAE workbook exceeds the ZIP entry count limit.");
                }

                _parts = new Dictionary<string, byte[]>(entryCount, StringComparer.Ordinal);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var localRanges = new List<(int Start, int End)>(entryCount);
                int remainingBytes = MaxWorkbookExpandedBytes;
                int cursor = (int)directoryOffset;
                for (int index = 0; index < entryCount; index++)
                {
                    ZipEntryHeader entry = ReadCentralHeader(raw, endRecord, ref cursor);
                    string name = ValidateEntryName(entry.Name);
                    if (!names.Add(name))
                    {
                        throw new InvalidDataException($"TRAE workbook has a duplicate ZIP entry name: {name}");
                    }

                    if (entry.ExpandedSize > MaxWorkbookPartBytes)
                    {
                        throw new InvalidDataException($"TRAE workbook part exceeds the expanded size limit: {name}");
                    }
                    if (entry.ExpandedSize > remainingBytes)
                    {
                        throw new InvalidDataException("TRAE workbook exceeds the total expanded size limit.");
                    }

                    (int dataOffset, int localEnd) = ReadLocalHeader(raw, entry, (int)directoryOffset);
                    localRanges.Add(((int)entry.LocalOffset, localEnd));
                    byte[] bytes = ExpandEntry(raw, entry, dataOffset);
                    remainingBytes -= bytes.Length;
                    if (entry.Name.EndsWith('/'))
                    {
                        if (bytes.Length != 0)
                        {
                            throw new InvalidDataException($"TRAE workbook ZIP directory contains data: {name}");
                        }
                    }
                    else
                    {
                        _parts.Add(name, bytes);
                    }
                }

                if (cursor != endRecord)
                {
                    throw new InvalidDataException("TRAE workbook has an inconsistent ZIP central directory size.");
                }

                int previousEnd = 0;
                foreach ((int start, int end) in localRanges.OrderBy(range => range.Start))
                {
                    if (start < previousEnd)
                    {
                        throw new InvalidDataException("TRAE workbook has overlapping ZIP entries.");
                    }
                    previousEnd = end;
                }
            }

            public IEnumerable<string> RelationshipParts => _parts.Keys.Where(part => part.EndsWith(".rels", StringComparison.OrdinalIgnoreCase));

            public bool Contains(string part) => _parts.ContainsKey(part);

            public XmlReader OpenXml(string part)
            {
                if (!_parts.TryGetValue(part, out byte[]? bytes))
                {
                    throw new InvalidDataException($"工作簿缺少部件：{part}。");
                }

                var settings = new XmlReaderSettings
                {
                    CloseInput = true,
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaxWorkbookXmlCharacters
                };
                return XmlReader.Create(new MemoryStream(bytes, writable: false), settings);
            }

            private static int FindEndOfCentralDirectory(byte[] raw)
            {
                int earliest = Math.Max(0, raw.Length - EndOfCentralDirectorySize - ushort.MaxValue);
                for (int offset = raw.Length - EndOfCentralDirectorySize; offset >= earliest; offset--)
                {
                    if (ReadUInt32(raw, offset) == EndOfCentralDirectorySignature &&
                        offset + EndOfCentralDirectorySize + ReadUInt16(raw, offset + 20) == raw.Length)
                    {
                        return offset;
                    }
                }

                throw new InvalidDataException("TRAE workbook is missing the ZIP end of central directory.");
            }

            private static ZipEntryHeader ReadCentralHeader(byte[] raw, int directoryEnd, ref int cursor)
            {
                int offset = cursor;
                if (directoryEnd - offset < CentralHeaderSize || ReadUInt32(raw, offset) != CentralHeaderSignature)
                {
                    throw new InvalidDataException("TRAE workbook has an invalid ZIP central directory header.");
                }

                ushort flags = ReadUInt16(raw, offset + 8);
                ushort compression = ReadUInt16(raw, offset + 10);
                uint crc = ReadUInt32(raw, offset + 16);
                uint compressedSize = ReadUInt32(raw, offset + 20);
                uint expandedSize = ReadUInt32(raw, offset + 24);
                int nameLength = ReadUInt16(raw, offset + 28);
                int extraLength = ReadUInt16(raw, offset + 30);
                uint localOffset = ReadUInt32(raw, offset + 42);
                int nameOffset = offset + CentralHeaderSize;
                cursor = nameOffset + nameLength + extraLength + ReadUInt16(raw, offset + 32);
                if (cursor > directoryEnd || ReadUInt16(raw, offset + 34) != 0 ||
                    (flags & ~SupportedFlags) != 0 || compression is not (0 or 8) ||
                    compressedSize == uint.MaxValue || expandedSize == uint.MaxValue || localOffset == uint.MaxValue)
                {
                    throw new InvalidDataException("TRAE workbook has an invalid or unsupported ZIP entry header.");
                }

                ValidateExtraFields(raw, nameOffset + nameLength, extraLength);
                try
                {
                    string name = StrictUtf8.GetString(raw, nameOffset, nameLength);
                    return new ZipEntryHeader(name, nameOffset, nameLength, flags, compression, crc, compressedSize,
                        expandedSize, localOffset);
                }
                catch (DecoderFallbackException ex)
                {
                    throw new InvalidDataException("TRAE workbook has a ZIP entry name that is not valid UTF-8.", ex);
                }
            }

            private static string ValidateEntryName(string name)
            {
                string normalized = name.EndsWith('/') ? name[..^1] : name;
                if (name.Any(ch => ch is '\\' or ':' || char.IsControl(ch)) ||
                    normalized.Split('/').Any(segment => segment is "" or "." or ".."))
                {
                    throw new InvalidDataException("TRAE workbook has an unsafe ZIP entry name.");
                }
                return normalized;
            }

            private static (int DataOffset, int LocalEnd) ReadLocalHeader(byte[] raw, ZipEntryHeader entry, int directoryOffset)
            {
                if ((long)entry.LocalOffset + LocalHeaderSize > directoryOffset)
                {
                    throw new InvalidDataException("TRAE workbook has a ZIP local header outside the entry data area.");
                }

                int offset = (int)entry.LocalOffset;
                int nameLength = ReadUInt16(raw, offset + 26);
                int extraLength = ReadUInt16(raw, offset + 28);
                int nameOffset = offset + LocalHeaderSize;
                int dataOffset = nameOffset + nameLength + extraLength;
                long dataEnd = dataOffset + (long)entry.CompressedSize;
                if (ReadUInt32(raw, offset) != LocalHeaderSignature || dataEnd > directoryOffset ||
                    ReadUInt16(raw, offset + 6) != entry.Flags || ReadUInt16(raw, offset + 8) != entry.Compression ||
                    nameLength != entry.NameLength ||
                    !raw.AsSpan(nameOffset, nameLength).SequenceEqual(raw.AsSpan(entry.NameOffset, entry.NameLength)))
                {
                    throw new InvalidDataException($"TRAE workbook has inconsistent ZIP local header information: {entry.Name}");
                }

                ValidateExtraFields(raw, nameOffset + nameLength, extraLength);
                uint crc = ReadUInt32(raw, offset + 14);
                uint compressedSize = ReadUInt32(raw, offset + 18);
                uint expandedSize = ReadUInt32(raw, offset + 22);
                bool hasDescriptor = (entry.Flags & HasDataDescriptor) != 0;
                if ((crc != entry.Crc && (!hasDescriptor || crc != 0)) ||
                    (compressedSize != entry.CompressedSize && (!hasDescriptor || compressedSize != 0)) ||
                    (expandedSize != entry.ExpandedSize && (!hasDescriptor || expandedSize != 0)))
                {
                    throw new InvalidDataException($"TRAE workbook has inconsistent ZIP local sizes or CRC-32: {entry.Name}");
                }

                int localEnd = hasDescriptor ? ReadDataDescriptor(raw, entry, (int)dataEnd, directoryOffset) : (int)dataEnd;
                return (dataOffset, localEnd);
            }

            private static int ReadDataDescriptor(byte[] raw, ZipEntryHeader entry, int start, int directoryOffset)
            {
                // A signature is optional. An unsigned descriptor can have a CRC equal to the signature.
                if (directoryOffset - start >= 16 && ReadUInt32(raw, start) == DataDescriptorSignature &&
                    MatchesDataDescriptor(raw, entry, start + 4))
                {
                    return start + 16;
                }
                if (directoryOffset - start >= 12 && MatchesDataDescriptor(raw, entry, start))
                {
                    return start + 12;
                }
                throw new InvalidDataException($"TRAE workbook has an invalid ZIP data descriptor: {entry.Name}");
            }

            private static bool MatchesDataDescriptor(byte[] raw, ZipEntryHeader entry, int start) =>
                ReadUInt32(raw, start) == entry.Crc && ReadUInt32(raw, start + 4) == entry.CompressedSize &&
                ReadUInt32(raw, start + 8) == entry.ExpandedSize;

            private static void ValidateExtraFields(byte[] raw, int start, int length)
            {
                int end = start + length;
                for (int offset = start; offset < end;)
                {
                    if (end - offset < 4 || ReadUInt16(raw, offset) == 1)
                    {
                        throw new InvalidDataException("TRAE workbook has an invalid or Zip64 ZIP extra field.");
                    }
                    offset += 4 + ReadUInt16(raw, offset + 2);
                    if (offset > end)
                    {
                        throw new InvalidDataException("TRAE workbook has a truncated ZIP extra field.");
                    }
                }
            }

            private static byte[] ExpandEntry(byte[] raw, ZipEntryHeader entry, int dataOffset)
            {
                int compressedSize = (int)entry.CompressedSize;
                int expandedSize = (int)entry.ExpandedSize;
                byte[] bytes;
                if (entry.Compression == 0 && compressedSize == expandedSize)
                {
                    bytes = raw.AsSpan(dataOffset, compressedSize).ToArray();
                }
                else if (entry.Compression == 8 && compressedSize != 0)
                {
                    // Read the raw compressed segment. ZipArchiveEntry.Open() can stop at the declared size.
                    bytes = new byte[expandedSize];
                    using var compressed = new MemoryStream(raw, dataOffset, compressedSize, writable: false);
                    using var expanded = new DeflateStream(compressed, CompressionMode.Decompress);
                    if (expanded.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length ||
                        expanded.ReadByte() != -1)
                    {
                        throw new InvalidDataException($"TRAE workbook part has an invalid expanded size: {entry.Name}");
                    }
                }
                else
                {
                    throw new InvalidDataException($"TRAE workbook part has an invalid ZIP data size: {entry.Name}");
                }

                uint crc = uint.MaxValue;
                foreach (byte value in bytes)
                {
                    crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
                }
                if (~crc != entry.Crc)
                {
                    throw new InvalidDataException($"TRAE workbook part failed ZIP CRC-32 validation: {entry.Name}");
                }
                return bytes;
            }

            private static uint[] BuildCrcTable()
            {
                var table = new uint[256];
                for (uint index = 0; index < table.Length; index++)
                {
                    uint crc = index;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
                    }
                    table[index] = crc;
                }
                return table;
            }

            private static ushort ReadUInt16(byte[] raw, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(offset));

            private static uint ReadUInt32(byte[] raw, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(offset));
        }

        private static XmlDocument ReadWorkbookXmlPart(WorkbookParts parts, string part)
        {
            using XmlReader reader = parts.OpenXml(part);
            var doc = new XmlDocument
            {
                XmlResolver = null
            };
            doc.Load(reader);
            return doc;
        }

        private static Dictionary<string, string> ReadWorkbookRelationships(WorkbookParts parts, string part)
        {
            int separator = part.LastIndexOf("/_rels/", StringComparison.OrdinalIgnoreCase);
            if (separator < 0 && !part.StartsWith("_rels/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"无效的工作簿关系部件路径：{part}。");
            }
            string sourceDirectory = separator < 0 ? string.Empty : part[..(separator + 1)];
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            using XmlReader reader = parts.OpenXml(part);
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

                string target = ResolveInternalPart(sourceDirectory, reader.GetAttribute("Target"), reader.GetAttribute("TargetMode"));
                string? type = reader.GetAttribute("Type");
                string? id = reader.GetAttribute("Id");
                int typeSeparator = type?.LastIndexOf('/') ?? -1;
                if (!string.IsNullOrEmpty(id) && typeSeparator >= 0 &&
                    type![..typeSeparator] is OfficeRelsNs or StrictOfficeRelsNs && !result.TryAdd(id, target))
                {
                    throw new InvalidDataException($"工作簿关系包含重复标识：{id}。");
                }
            }

            return result;
        }

        private static string ResolveInternalPart(string sourceDirectory, string? target, string? targetMode)
        {
            if (targetMode is not (null or "Internal") || string.IsNullOrEmpty(target) ||
                InvalidTargetCharsRegex.IsMatch(target) || target.Any(char.IsControl) ||
                !string.Equals(target, target.Trim(), StringComparison.Ordinal))
            {
                throw new InvalidDataException("工作簿关系必须指向文件内部的部件。");
            }

            bool absolute = target.StartsWith('/');
            if (absolute && !target.StartsWith("/xl/", StringComparison.Ordinal))
            {
                throw new InvalidDataException("工作簿关系的包根路径必须以 /xl/ 开头。");
            }

            string[] segments = (absolute ? target[1..] : target).Split('/');
            for (int index = 0; index < segments.Length; index++)
            {
                string decoded = Uri.UnescapeDataString(segments[index]);
                if (decoded is "" or "." or ".." || decoded.Contains('/') || decoded.Contains('%') ||
                    InvalidTargetCharsRegex.IsMatch(decoded) || decoded.Any(char.IsControl))
                {
                    throw new InvalidDataException("工作簿关系包含无效的部件路径。");
                }
                segments[index] = Uri.EscapeDataString(decoded);
            }

            return (absolute ? string.Empty : sourceDirectory) + string.Join('/', segments);
        }

        private static List<string> ReadSharedStrings(WorkbookParts parts)
        {
            var strings = new List<string>();
            if (!parts.Contains("xl/sharedStrings.xml"))
            {
                return strings;
            }

            XmlDocument sst = ReadWorkbookXmlPart(parts, "xl/sharedStrings.xml");
            foreach (XmlElement si in FindElementsByLocalName(sst.DocumentElement, "si"))
            {
                strings.Add(ReadRichText(si));
            }

            return strings;
        }

        private static string ReadCellValue(XmlElement cellEl, string cellType, List<string> sharedStrings)
        {
            if (string.Equals(cellType, "inlineStr", StringComparison.Ordinal))
            {
                XmlElement? isEl = FindFirstChildByLocalName(cellEl, "is");
                return isEl != null ? ReadRichText(isEl) : string.Empty;
            }

            XmlElement? vEl = FindFirstChildByLocalName(cellEl, "v");
            string raw = vEl?.InnerText ?? string.Empty;
            if (string.Equals(cellType, "s", StringComparison.Ordinal) && raw.Length > 0)
            {
                int index = int.Parse(raw, NumberStyles.Integer, Invariant);
                if (index < 0 || index >= sharedStrings.Count)
                {
                    throw new InvalidDataException($"共享字符串索引超出范围：{index}。");
                }

                return sharedStrings[index];
            }

            return raw;
        }

        private static string ReadRichText(XmlElement container)
        {
            var sb = new StringBuilder();
            foreach (XmlNode child in container.ChildNodes)
            {
                if (child is not XmlElement el)
                {
                    continue;
                }

                if (string.Equals(el.LocalName, "t", StringComparison.Ordinal))
                {
                    sb.Append(el.InnerText);
                }
                else if (string.Equals(el.LocalName, "r", StringComparison.Ordinal))
                {
                    XmlElement? t = FindFirstChildByLocalName(el, "t");
                    if (t != null)
                    {
                        sb.Append(t.InnerText);
                    }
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

        private static XmlElement? FindFirstChildByLocalName(XmlElement parent, string localName)
        {
            foreach (XmlNode child in parent.ChildNodes)
            {
                if (child is XmlElement el && string.Equals(el.LocalName, localName, StringComparison.Ordinal))
                {
                    return el;
                }
            }

            return null;
        }

        private static IEnumerable<XmlElement> FindElementsByLocalName(XmlElement? root, string localName)
        {
            if (root == null)
            {
                yield break;
            }

            XmlNodeList nodes = root.GetElementsByTagName(localName, "*");
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i] is XmlElement el)
                {
                    yield return el;
                }
            }
        }

        private static JsonSerializerOptions CreateTraeReportJsonOptions()
        {
            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
                NumberHandling = JsonNumberHandling.AllowReadingFromString
            };
            options.Converters.Add(new FlexibleObjectDictionaryConverter());
            options.Converters.Add(new FlexibleStringDictionaryConverter());
            return options;
        }

        private static TraeReportPayload? DeserializeTraeReport(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonElement root = doc.RootElement;
            var payload = new TraeReportPayload
            {
                CapturedUtc = ReadJsonString(root, "capturedUtc"),
                Unit = ReadJsonString(root, "unit"),
                Used = ReadNullableDecimal(root, "used"),
                Total = ReadNullableDecimal(root, "total"),
                PeriodStart = ReadJsonString(root, "periodStart"),
                PeriodEnd = ReadJsonString(root, "periodEnd"),
                ResetDate = ReadJsonString(root, "resetDate"),
                CueTokens = ReadJsonNullableInt64(root, "cueTokens"),
                ExportedUtc = ReadJsonString(root, "exportedUtc"),
                Date = ReadJsonString(root, "date"),
                Signature = ReadJsonString(root, "signature"),
                SyncSource = ReadJsonString(root, "syncSource"),
                OveragePanel = ReadFlexiblePanel(root, "overagePanel"),
                EnterprisePanel = ReadFlexiblePanel(root, "enterprisePanel")
            };

            if (TryGetPropertyIgnoreCase(root, "models", out JsonElement modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in modelsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    payload.Models.Add(new TraeBillingModelItem
                    {
                        Model = ReadJsonString(item, "model") ?? string.Empty,
                        Used = ReadJsonScalarAsString(item, "used") ?? string.Empty
                    });
                }
            }

            if (TryGetPropertyIgnoreCase(root, "overage", out JsonElement overageEl) && overageEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in overageEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        payload.Overage.Add(ReadObjectDictionary(item));
                    }
                }
            }

            if (TryGetPropertyIgnoreCase(root, "periods", out JsonElement periodsEl) && periodsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in periodsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        payload.Periods.Add(ReadStringDictionary(item));
                    }
                }
            }

            if (TryGetPropertyIgnoreCase(root, "limits", out JsonElement limitsEl) && limitsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in limitsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        payload.Limits.Add(ReadStringDictionary(item));
                    }
                }
            }

            if (TryGetPropertyIgnoreCase(root, "rows", out JsonElement rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in rowsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    payload.Rows.Add(new TraeReportRow
                    {
                        TimestampUtc = ReadJsonString(item, "timestampUtc") ?? string.Empty,
                        Id = ReadJsonString(item, "id"),
                        Model = ReadJsonString(item, "model") ?? string.Empty,
                        Client = ReadJsonString(item, "client"),
                        Source = ReadJsonString(item, "source"),
                        TotalTokens = ReadJsonNullableInt64(item, "totalTokens") ?? 0L,
                        RequestCount = ReadJsonNullableInt64(item, "requestCount"),
                        InputTokens = ReadJsonNullableInt64(item, "inputTokens"),
                        OutputTokens = ReadJsonNullableInt64(item, "outputTokens"),
                        CacheReadTokens = ReadJsonNullableInt64(item, "cacheReadTokens"),
                        CacheWriteTokens = ReadJsonNullableInt64(item, "cacheWriteTokens"),
                        OriginalTokens = ReadJsonScalarAsString(item, "originalTokens"),
                        OriginalInput = ReadJsonScalarAsString(item, "originalInput"),
                        OriginalOutput = ReadJsonScalarAsString(item, "originalOutput"),
                        OriginalRead = ReadJsonScalarAsString(item, "originalRead"),
                        OriginalWrite = ReadJsonScalarAsString(item, "originalWrite")
                    });
                }
            }

            return payload;
        }

        private static string? ReadJsonString(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            return el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
        }

        private static string? ReadJsonScalarAsString(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            return el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
        }

        private static long? ReadJsonNullableInt64(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out long l))
                {
                    return l;
                }

                if (el.TryGetDecimal(out decimal d))
                {
                    return (long)decimal.Truncate(d);
                }
            }

            if (el.ValueKind == JsonValueKind.String)
            {
                return ParseNullableLong(el.GetString());
            }

            return null;
        }

        private static Dictionary<string, object?>? ReadFlexiblePanel(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (el.ValueKind == JsonValueKind.Object)
            {
                return ReadObjectDictionary(el);
            }

            if (el.ValueKind == JsonValueKind.String)
            {
                return new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["text"] = el.GetString()
                };
            }

            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["text"] = el.GetRawText()
            };
        }

        private static Dictionary<string, object?> ReadObjectDictionary(JsonElement obj)
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                dict[prop.Name] = ConvertJsonElement(prop.Value);
            }

            return dict;
        }

        private static Dictionary<string, string?> ReadStringDictionary(JsonElement obj)
        {
            var dict = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (JsonProperty prop in obj.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => prop.Value.GetString(),
                    _ => prop.Value.GetRawText()
                };
            }

            return dict;
        }

        private static object? ConvertJsonElement(JsonElement el)
        {
            return el.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.TryGetInt64(out long l) ? l : (el.TryGetDecimal(out decimal d) ? d : el.GetDouble()),
                JsonValueKind.Array => el.EnumerateArray().Select(ConvertJsonElement).ToList(),
                JsonValueKind.Object => ReadObjectDictionary(el),
                _ => el.GetRawText()
            };
        }

        private sealed class FlexibleObjectDictionaryConverter : JsonConverter<Dictionary<string, object?>>
        {
            public override Dictionary<string, object?> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                using JsonDocument doc = JsonDocument.ParseValue(ref reader);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    ? ReadObjectDictionary(doc.RootElement)
                    : new Dictionary<string, object?>(StringComparer.Ordinal);
            }

            public override void Write(Utf8JsonWriter writer, Dictionary<string, object?> value, JsonSerializerOptions options)
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, object?> kv in value)
                {
                    writer.WritePropertyName(kv.Key);
                    JsonSerializer.Serialize(writer, kv.Value, options);
                }

                writer.WriteEndObject();
            }
        }

        private sealed class FlexibleStringDictionaryConverter : JsonConverter<Dictionary<string, string?>>
        {
            public override Dictionary<string, string?> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                using JsonDocument doc = JsonDocument.ParseValue(ref reader);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    ? ReadStringDictionary(doc.RootElement)
                    : new Dictionary<string, string?>(StringComparer.Ordinal);
            }

            public override void Write(Utf8JsonWriter writer, Dictionary<string, string?> value, JsonSerializerOptions options)
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, string?> kv in value)
                {
                    writer.WritePropertyName(kv.Key);
                    if (kv.Value == null)
                    {
                        writer.WriteNullValue();
                    }
                    else
                    {
                        writer.WriteStringValue(kv.Value);
                    }
                }

                writer.WriteEndObject();
            }
        }

        private sealed class ClaudeAccumulator
        {
            public long RequestCount;
            public long TotalTokens;
            public long InputTokens;
            public long OutputTokens;
            public long CacheWriteTokens;
            public long CacheReadTokens;
            public bool CacheKnown = true;
            public decimal CostUsd;
            public int UnpricedCount;

            public void Add(
                long totalTokens,
                long inputTokens,
                long outputTokens,
                long cacheWriteTokens,
                long cacheReadTokens,
                bool cacheKnown,
                decimal? cost)
            {
                RequestCount++;
                TotalTokens += totalTokens;
                InputTokens += inputTokens;
                OutputTokens += outputTokens;
                CacheWriteTokens += cacheWriteTokens;
                CacheReadTokens += cacheReadTokens;
                if (!cacheKnown)
                {
                    CacheKnown = false;
                }

                if (cost.HasValue)
                {
                    CostUsd += cost.Value;
                }
                else
                {
                    UnpricedCount++;
                }
            }
        }
    }
}
