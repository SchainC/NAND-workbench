using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Usage.Storage;
using Workbench.Core.Usage.Sync;
using Xunit;

namespace Workbench.Tests.Core.M4
{
    [Trait("Category", "Core")]
    public sealed class UsageStoreAndSyncTests : IDisposable
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private readonly string _tempDir;
        private readonly UsageStore _store = new UsageStore();
        private readonly ClaudeUsageScanner _scanner = new ClaudeUsageScanner();
        private readonly TraeCredentialStore _credStore = new TraeCredentialStore();

        public UsageStoreAndSyncTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "wb-m4-usage-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }

        private string NewTempPath(string name) => Path.Combine(_tempDir, name);

        private string WriteFixturePricing()
        {
            string path = NewTempPath("pricing.synthetic.json");
            const string json = """
                {
                  "source": "Synthetic test pricing only.",
                  "models": {
                    "fixture-model": {
                      "input": "2",
                      "output": "10",
                      "cacheWrite": "2.5",
                      "cacheRead": "0.2",
                      "cacheWrite1h": "5"
                    }
                  }
                }
                """;
            File.WriteAllText(path, json, Utf8NoBom);
            return path;
        }

        private static string LocalToUtcString(DateTime localTime)
        {
            DateTime unspecified = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
            TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(unspecified);
            return new DateTimeOffset(unspecified, offset).ToUniversalTime()
                .ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        }

        [Fact]
        public void UsageStore_EmptyAndUnknownSchemaAndSafety()
        {
            var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
            string emptyDb = NewTempPath("empty.sqlite");
            UsageViewData empty = _store.GetClaudeView(emptyDb, new UsageQueryRequest { Range = UsageRangeNames.Days7 }, now);
            Assert.Equal(0, empty.Summary.RequestCount);
            Assert.Equal(0, empty.Summary.TotalTokens);
            Assert.Equal(0m, empty.Summary.CostUsd);
            Assert.Equal(0, empty.Series[0].TotalTokens);

            string foreignDb = NewTempPath("foreign.sqlite");
            UsageSqliteClient.Execute(foreignDb, "CREATE TABLE other_app (id INTEGER PRIMARY KEY)");
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => _store.InitializeDb(foreignDb));
            Assert.Contains("unknown schema", ex.Message, StringComparison.OrdinalIgnoreCase);

            string db = NewTempPath("safety.sqlite");
            _store.SaveClaudeScan(
                db,
                new[]
                {
                    new UsageEventRecord
                    {
                        Id = "x'); DROP TABLE usage_events;--",
                        SessionId = "quoted",
                        TimestampUtc = "2026-12-13T09:00:00Z",
                        Model = "unknown-model",
                        InputTokens = 1,
                        OutputTokens = 0
                    }
                },
                new Dictionary<string, UsageCursorState>());

            UsageViewData after = _store.GetClaudeView(db, new UsageQueryRequest { Range = UsageRangeNames.Today }, now);
            Assert.Equal(1, after.Summary.RequestCount);

            Assert.Throws<ArgumentOutOfRangeException>(() => _store.SaveClaudeScan(
                db,
                new[]
                {
                    new UsageEventRecord
                    {
                        Id = "neg",
                        SessionId = "s",
                        TimestampUtc = "2026-12-13T09:00:00Z",
                        Model = "m",
                        InputTokens = -1,
                        OutputTokens = 0
                    }
                },
                new Dictionary<string, UsageCursorState>()));
        }

        [Fact]
        public void UsageStore_ClaudeViewCostPaginationSearchAndBoundaries()
        {
            string pricing = WriteFixturePricing();
            string db = NewTempPath("synthetic.sqlite");
            string fork = NewTempPath("fork.sqlite");
            var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

            var rows = new[]
            {
                new UsageEventRecord
                {
                    Id = "a", SessionId = "sess-a", TimestampUtc = "2026-12-13T10:00:00Z",
                    Model = "fixture-model", InputTokens = 100, OutputTokens = 20,
                    CacheWriteTokens = 10, CacheReadTokens = 30, CacheWrite1hTokens = 5,
                    StopReason = null, CacheBreakdownKnown = true, IsFinal = false
                },
                new UsageEventRecord
                {
                    Id = "b", SessionId = "sess-b", TimestampUtc = "2026-12-12T10:00:00Z",
                    Model = "fixture-model", InputTokens = 10, OutputTokens = 2,
                    CacheWriteTokens = 0, CacheReadTokens = 0, CacheWrite1hTokens = null,
                    StopReason = "end_turn", CacheBreakdownKnown = false, IsFinal = true
                },
                new UsageEventRecord
                {
                    Id = "d", SessionId = "sess-d", TimestampUtc = "2026-12-11T10:00:00Z",
                    Model = "unknown-model", InputTokens = 0, OutputTokens = 0,
                    CacheWriteTokens = 0, CacheReadTokens = 0, CacheWrite1hTokens = null,
                    StopReason = "end_turn", CacheBreakdownKnown = true, IsFinal = true
                },
                new UsageEventRecord
                {
                    Id = "c", SessionId = "sess-c", TimestampUtc = "2026-12-01T10:00:00Z",
                    Model = "fixture-model", InputTokens = 1, OutputTokens = 1,
                    CacheWriteTokens = 0, CacheReadTokens = 0, CacheWrite1hTokens = 0,
                    StopReason = "old", CacheBreakdownKnown = true, IsFinal = true
                }
            };

            string sourcePath = NewTempPath("source");
            string cursorOnlyPath = NewTempPath("cursor-only-source");
            _store.SaveClaudeScan(db, rows, new Dictionary<string, UsageCursorState>
            {
                [sourcePath] = new UsageCursorState { CanonicalVersion = 3, Offset = 7, Boundary = "abc" }
            });
            _store.SaveClaudeScan(db, new[]
            {
                new UsageEventRecord
                {
                    Id = "a", SessionId = "sess-a", TimestampUtc = "2026-12-13T10:00:00Z",
                    Model = "fixture-model", InputTokens = 100, OutputTokens = 20,
                    CacheWriteTokens = 10, CacheReadTokens = 30, CacheWrite1hTokens = 5,
                    StopReason = "tool_use", CacheBreakdownKnown = true, IsFinal = true
                }
            }, new Dictionary<string, UsageCursorState>());
            _store.SaveClaudeScan(db, new[]
            {
                new UsageEventRecord
                {
                    Id = "a", SessionId = "sess-a", TimestampUtc = "2026-12-13T09:00:00Z",
                    Model = "changed-model", InputTokens = 1, OutputTokens = 2,
                    CacheWriteTokens = 3, CacheReadTokens = 4, CacheWrite1hTokens = 0,
                    StopReason = null, CacheBreakdownKnown = false, IsFinal = false
                }
            }, new Dictionary<string, UsageCursorState>());
            _store.SaveClaudeScan(db, Array.Empty<UsageEventRecord>(), new Dictionary<string, UsageCursorState>
            {
                [cursorOnlyPath] = new UsageCursorState { CanonicalVersion = 3, Offset = 99, Boundary = "xyz" }
            });

            UsageViewData view = _store.GetClaudeView(db, new UsageQueryRequest
            {
                Range = UsageRangeNames.Days7,
                PricingPath = pricing,
                Page = 1,
                PageSize = 1
            }, now);
            Assert.Equal(3, view.Summary.RequestCount);
            Assert.Equal(2, view.Summary.UnpricedCount);
            Assert.Null(view.Summary.CostUsd);
            Assert.Equal(172, view.Summary.TotalTokens);
            Assert.Equal(3, view.TotalRows);
            Assert.Single(view.Rows);
            Assert.Equal("tool_use", view.Rows[0].StopReason);
            Assert.Equal(100, view.Rows[0].InputTokens);
            Assert.Equal("2026-12-13T10:00:00.0000000Z", view.Rows[0].TimestampUtc);
            Assert.Equal("fixture-model", view.Rows[0].Model);
            Assert.Equal(0.0004435m, view.Rows[0].CostUsd);
            Assert.NotNull(view.Rows[0].CacheHitRate);
            Assert.True(Math.Abs((double)view.Rows[0].CacheHitRate!.Value - 21.428571) < 0.001);

            UsageViewData page2 = _store.GetClaudeView(db, new UsageQueryRequest
            {
                Range = UsageRangeNames.Days7,
                PricingPath = pricing,
                Page = 2,
                PageSize = 1
            }, now);
            Assert.Equal("b", page2.Rows[0].Id);

            UsageViewData search = _store.GetClaudeView(db, new UsageQueryRequest
            {
                Range = UsageRangeNames.Days7,
                Search = "sess-b",
                PricingPath = pricing
            }, now);
            Assert.Equal(3, search.Summary.RequestCount);
            Assert.Equal(1, search.TotalRows);
            Assert.Null(search.Rows[0].CostUsd);
            Assert.Null(search.Rows[0].CacheHitRate);

            UsageViewData filtered = _store.GetClaudeView(db, new UsageQueryRequest
            {
                Range = UsageRangeNames.Days7,
                Model = "fixture-model",
                PricingPath = pricing
            }, now);
            Assert.Equal(2, filtered.Summary.RequestCount);
            Assert.Contains("unknown-model", filtered.ModelOptions);

            UsageViewData today = _store.GetClaudeView(db, new UsageQueryRequest
            {
                Range = UsageRangeNames.Today,
                PricingPath = pricing
            }, now);
            Assert.Equal(24, today.Series.Count);
            Assert.Equal("00:00", today.Series[0].Label);
            Assert.Equal("23:00", today.Series[23].Label);
            Assert.Equal(1, today.Series.Sum(s => s.RequestCount ?? 0));
            int localHour = DateTimeOffset.Parse("2026-12-13T10:00:00Z", CultureInfo.InvariantCulture).ToLocalTime().Hour;
            Assert.Equal(1, today.Series[localHour].RequestCount);

            UsageViewData heatmap = _store.GetClaudeView(db, new UsageQueryRequest
            {
                Range = UsageRangeNames.Heatmap,
                PricingPath = pricing
            }, now);
            DateTime localToday = now.ToLocalTime().Date;
            DateTime firstDay = localToday.AddDays(-364 - (((int)localToday.DayOfWeek + 6) % 7));
            Assert.Equal(firstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), heatmap.Series[0].Label);
            Assert.Equal(localToday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), heatmap.Series[^1].Label);
            Assert.Equal(4, heatmap.Series.Sum(s => s.RequestCount ?? 0));
            Assert.Equal(heatmap.Summary.TotalTokens, heatmap.Series.Sum(s => s.TotalTokens ?? 0));

            Dictionary<string, UsageCursorState> cursors = _store.GetCursors(db);
            Assert.Equal(2, cursors.Count);
            Assert.Equal(7, cursors[Path.GetFullPath(sourcePath)].Offset);
            Assert.Equal(99, cursors[Path.GetFullPath(cursorOnlyPath)].Offset);

            // Fork isolation
            File.Copy(db, fork, overwrite: true);
            _store.SaveClaudeScan(fork, new[]
            {
                new UsageEventRecord
                {
                    Id = "fork-only", SessionId = "s", TimestampUtc = "2026-12-13T11:00:00Z",
                    Model = "unknown-model", InputTokens = 0, OutputTokens = 0
                }
            }, new Dictionary<string, UsageCursorState>());
            Assert.Equal(3, _store.GetClaudeView(db, new UsageQueryRequest { Range = UsageRangeNames.Days7 }, now).Summary.RequestCount);
            Assert.Equal(4, _store.GetClaudeView(fork, new UsageQueryRequest { Range = UsageRangeNames.Days7 }, now).Summary.RequestCount);

            // Heatmap selection boundaries
            string midnightDb = NewTempPath("midnight.sqlite");
            _store.SaveClaudeScan(midnightDb, new[]
            {
                new UsageEventRecord { Id = "outside", SessionId = "b", Model = "fixture-model", TimestampUtc = LocalToUtcString(firstDay.AddTicks(-1)), InputTokens = 10, OutputTokens = 1, CacheBreakdownKnown = true, CacheWriteTokens = 0, CacheReadTokens = 0, IsFinal = true },
                new UsageEventRecord { Id = "first-day", SessionId = "b", Model = "fixture-model", TimestampUtc = LocalToUtcString(firstDay), InputTokens = 10, OutputTokens = 1, CacheBreakdownKnown = true, CacheWriteTokens = 0, CacheReadTokens = 0, IsFinal = true },
                new UsageEventRecord { Id = "before-midnight", SessionId = "b", Model = "fixture-model", TimestampUtc = LocalToUtcString(localToday.AddTicks(-1)), InputTokens = 10, OutputTokens = 1, CacheBreakdownKnown = true, CacheWriteTokens = 0, CacheReadTokens = 0, IsFinal = true },
                new UsageEventRecord { Id = "at-midnight", SessionId = "b", Model = "unknown-model", TimestampUtc = LocalToUtcString(localToday), InputTokens = 10, OutputTokens = 1, CacheBreakdownKnown = true, CacheWriteTokens = 0, CacheReadTokens = 0, IsFinal = true },
                new UsageEventRecord { Id = "after-now", SessionId = "b", Model = "fixture-model", TimestampUtc = LocalToUtcString(now.ToLocalTime().DateTime.AddMinutes(1)), InputTokens = 10, OutputTokens = 1, CacheBreakdownKnown = true, CacheWriteTokens = 0, CacheReadTokens = 0, IsFinal = true }
            }, new Dictionary<string, UsageCursorState>());
            DateTime prevDay = localToday.AddDays(-1);
            UsageViewData selected = _store.GetClaudeView(midnightDb, new UsageQueryRequest
            {
                Range = UsageRangeNames.Heatmap,
                SelectionStart = prevDay,
                SelectionEnd = prevDay,
                PricingPath = pricing
            }, now);
            Assert.Equal("before-midnight", selected.Rows[0].Id);
            Assert.Equal(1, selected.TotalRows);
            Assert.Equal(11, selected.Summary.TotalTokens);
            Assert.Equal(3, selected.Series.Sum(s => s.RequestCount ?? 0));
            Assert.Equal(1, selected.Series[^1].RequestCount);
            Assert.Null(selected.Series[^1].CostUsd);
            Assert.Contains("unknown-model", selected.ModelOptions);

            // Cache TTL pricing edge cases via LoadPricing + GetClaudeView
            string equalTtlPricingPath = NewTempPath("equal-ttl-pricing.json");
            File.WriteAllText(equalTtlPricingPath, """
                { "models": { "fixture-model": { "input": 2, "output": 10, "cacheWrite": 2.5, "cacheRead": 0.2, "cacheWrite1h": 2.5 } } }
                """, Utf8NoBom);

            string ttlDb = NewTempPath("ttl-cost.sqlite");
            _store.SaveClaudeScan(ttlDb, new[]
            {
                new UsageEventRecord
                {
                    Id = "ttl-missing", SessionId = "s", TimestampUtc = "2026-12-13T10:00:00Z",
                    Model = "fixture-model", InputTokens = 0, OutputTokens = 0,
                    CacheWriteTokens = 100, CacheReadTokens = 0, CacheWrite1hTokens = null,
                    CacheBreakdownKnown = true, IsFinal = true
                },
                new UsageEventRecord
                {
                    Id = "ttl-zero-write", SessionId = "s", TimestampUtc = "2026-12-13T10:01:00Z",
                    Model = "fixture-model", InputTokens = 0, OutputTokens = 0,
                    CacheWriteTokens = 0, CacheReadTokens = 0, CacheWrite1hTokens = null,
                    CacheBreakdownKnown = true, IsFinal = true
                }
            }, new Dictionary<string, UsageCursorState>());

            UsageViewData unequalView = _store.GetClaudeView(ttlDb, new UsageQueryRequest { Range = UsageRangeNames.Today, PricingPath = pricing }, now);
            Assert.Null(unequalView.Rows.Single(r => r.Id == "ttl-missing").CostUsd);
            Assert.Equal(0m, unequalView.Rows.Single(r => r.Id == "ttl-zero-write").CostUsd);

            UsageViewData equalView = _store.GetClaudeView(ttlDb, new UsageQueryRequest { Range = UsageRangeNames.Today, PricingPath = equalTtlPricingPath }, now);
            Assert.NotNull(equalView.Rows.Single(r => r.Id == "ttl-missing").CostUsd);
        }

        [Fact]
        public void UsageStore_RankDedupAndEqualRankCacheEnrichment()
        {
            var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
            var provisional = new UsageEventRecord { Id = "canonical", SessionId = "p", TimestampUtc = "2026-12-13T08:00:00Z", Model = "provisional-model", InputTokens = 100, OutputTokens = 100, CacheWriteTokens = 0, CacheReadTokens = 0, CacheBreakdownKnown = true, IsFinal = false };
            var final = new UsageEventRecord { Id = "canonical", SessionId = "f", TimestampUtc = "2026-12-13T09:00:00Z", Model = "final-model", InputTokens = 0, OutputTokens = 2, CacheWriteTokens = 0, CacheReadTokens = 0, StopReason = "end_turn", CacheBreakdownKnown = true, IsFinal = true };

            foreach (string order in new[] { "pf", "fp" })
            {
                string db = NewTempPath($"rank-{order}.sqlite");
                UsageEventRecord[] seq = order == "pf" ? new[] { provisional, final } : new[] { final, provisional };
                foreach (UsageEventRecord item in seq)
                {
                    _store.SaveClaudeScan(db, new[] { item }, new Dictionary<string, UsageCursorState>());
                }

                UsageViewData v = _store.GetClaudeView(db, new UsageQueryRequest { Range = UsageRangeNames.Days7 }, now);
                Assert.Equal("final-model", v.Rows[0].Model);
                Assert.Equal(2, v.Rows[0].OutputTokens);
            }

            // Equal-rank enrichment
            string enrichDb = NewTempPath("enrich.sqlite");
            var incomplete = new UsageEventRecord { Id = "enrich", SessionId = "orig", TimestampUtc = "2026-12-13T07:00:00Z", Model = "fixture-model", InputTokens = 11, OutputTokens = 7, CacheWriteTokens = 4, CacheReadTokens = 6, CacheWrite1hTokens = null, StopReason = "end_turn", CacheBreakdownKnown = false, IsFinal = true };
            var complete = new UsageEventRecord { Id = "enrich", SessionId = "repl", TimestampUtc = "2026-12-13T09:00:00Z", Model = "changed-model", InputTokens = 99, OutputTokens = 7, CacheWriteTokens = 4, CacheReadTokens = 6, CacheWrite1hTokens = 2, StopReason = null, CacheBreakdownKnown = true, IsFinal = true };
            _store.SaveClaudeScan(enrichDb, new[] { incomplete }, new Dictionary<string, UsageCursorState>());
            _store.SaveClaudeScan(enrichDb, new[] { complete }, new Dictionary<string, UsageCursorState>());

            UsageViewData enriched = _store.GetClaudeView(enrichDb, new UsageQueryRequest { Range = UsageRangeNames.Today }, now);
            Assert.Equal(11, enriched.Rows[0].InputTokens);
            Assert.Equal("fixture-model", enriched.Rows[0].Model);
            Assert.Equal("2026-12-13T07:00:00.0000000Z", enriched.Rows[0].TimestampUtc);
            Assert.NotNull(enriched.Rows[0].CacheHitRate);

            Dictionary<string, object?> stored = UsageSqliteClient.Query(
                enrichDb,
                "SELECT cache_breakdown_known, cache_write_1h_tokens FROM usage_events WHERE id=?",
                new object?[] { "enrich" })[0];
            Assert.Equal(1L, stored["cache_breakdown_known"]);
            Assert.Equal(2L, stored["cache_write_1h_tokens"]);

            // Unknown conflict must not downgrade known winner
            string knownDb = NewTempPath("known.sqlite");
            _store.SaveClaudeScan(knownDb, new[]
            {
                new UsageEventRecord { Id = "k", SessionId = "w", TimestampUtc = "2026-12-13T07:00:00Z", Model = "fixture-model", InputTokens = 5, OutputTokens = 7, CacheWriteTokens = 4, CacheReadTokens = 6, CacheWrite1hTokens = 1, StopReason = "end_turn", CacheBreakdownKnown = true, IsFinal = true }
            }, new Dictionary<string, UsageCursorState>());
            _store.SaveClaudeScan(knownDb, new[]
            {
                new UsageEventRecord { Id = "k", SessionId = "l", TimestampUtc = "2026-12-13T09:00:00Z", Model = "conflicting", InputTokens = 50, OutputTokens = 7, CacheWriteTokens = 40, CacheReadTokens = 60, CacheWrite1hTokens = null, CacheBreakdownKnown = false, IsFinal = true }
            }, new Dictionary<string, UsageCursorState>());
            Dictionary<string, object?> knownRow = UsageSqliteClient.Query(
                knownDb,
                "SELECT model, cache_write_tokens, cache_write_1h_tokens, cache_breakdown_known FROM usage_events WHERE id=?",
                new object?[] { "k" })[0];
            Assert.Equal("fixture-model", knownRow["model"]);
            Assert.Equal(4L, knownRow["cache_write_tokens"]);
            Assert.Equal(1L, knownRow["cache_write_1h_tokens"]);
            Assert.Equal(1L, knownRow["cache_breakdown_known"]);
        }

        [Fact]
        public void UsageStore_SettingsRoundTripUtf8NoBom()
        {
            string settingsPath = NewTempPath("settings.json");
            UsageSettingsData defaults = _store.LoadSettings(settingsPath);
            Assert.Equal(string.Empty, defaults.Root);
            Assert.True(defaults.RefreshOnVisible);
            Assert.True(defaults.AutoTrae);

            _store.SaveSettings(settingsPath, new UsageSettingsData
            {
                Root = @"C:\测试目录\projects",
                RefreshOnVisible = false,
                AutoTrae = true
            });

            byte[] bytes = File.ReadAllBytes(settingsPath);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

            UsageSettingsData loaded = _store.LoadSettings(settingsPath);
            Assert.Equal(@"C:\测试目录\projects", loaded.Root);
            Assert.False(loaded.RefreshOnVisible);
            Assert.True(loaded.AutoTrae);
        }

        [Fact]
        public void UsageStore_TraeWorkbookSecurityAndParsing()
        {
            string goodXlsx = CreateSyntheticTraeWorkbook(NewTempPath("trae-good.xlsx"));
            TraeReportPayload parsed = _store.ReadTraeWorkbook(goodXlsx);
            Assert.Equal(2, parsed.Rows.Count);
            TraeReportRow chat = parsed.Rows.Single(r => r.Source == "基础用量");
            Assert.Equal(100, chat.TotalTokens);
            Assert.Equal("201", chat.OriginalTokens);
            Assert.Equal(3, chat.RequestCount);
            Assert.Null(chat.CacheWriteTokens);

            TraeReportRow cue = parsed.Rows.Single(r => r.Source == "CUE 补全");
            Assert.Equal(30, cue.TotalTokens);
            Assert.Null(cue.RequestCount);

            // Member identity columns must be excluded.
            Assert.Single(parsed.Limits);
            Assert.True(parsed.Limits[0].ContainsKey("月度限额"));
            Assert.False(parsed.Limits[0].ContainsKey("成员姓名"));
            Assert.False(parsed.Limits[0].ContainsKey("成员邮箱"));

            Assert.Single(parsed.Periods);
            Assert.True(parsed.Periods[0].ContainsKey("周期"));
            Assert.True(parsed.Periods[0].ContainsKey("超额会话Token消耗"));
            Assert.False(parsed.Periods[0].ContainsKey("成员姓名"));

            // DTD injection rejected.
            string dtdXlsx = NewTempPath("trae-dtd.xlsx");
            using (var fs = new FileStream(dtdXlsx, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "xl/workbook.xml", "<!DOCTYPE foo [<!ENTITY xxe 'bad'>]><workbook/>");
            }
            Assert.ThrowsAny<Exception>(() => _store.ReadTraeWorkbook(dtdXlsx));

            // External relationship rejected.
            string extXlsx = NewTempPath("trae-ext.xlsx");
            using (var fs = new FileStream(extXlsx, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(zip, "xl/workbook.xml",
                    "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"问答用量明细\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
                WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"https://evil.example/sheet1.xml\" TargetMode=\"External\"/></Relationships>");
            }
            Assert.Throws<InvalidDataException>(() => _store.ReadTraeWorkbook(extXlsx));
        }

        [Fact]
        public void UsageStore_TraeViewPreDiscountPostAggBillableAndLegacyJson()
        {
            string db = NewTempPath("trae-view.sqlite");
            var now = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.FromHours(8));
            DateTime today = now.Date;
            string todayStr = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            string MakeTs(int dayOffset) =>
                new DateTimeOffset(today.AddDays(-dayOffset), TimeSpan.FromHours(8))
                    .ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

            var payload = new TraeReportPayload
            {
                Date = todayStr,
                Used = 300.005m,
                Total = 300m,
                PeriodStart = "2026/11/16",
                PeriodEnd = "2026/12/15",
                ResetDate = "2026/12/16",
                CueTokens = 30,
                ExportedUtc = now.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
                Rows = new List<TraeReportRow>
                {
                    new TraeReportRow
                    {
                        TimestampUtc = MakeTs(0), Model = "test", Source = "基础用量",
                        TotalTokens = 100, InputTokens = 90, OutputTokens = 10, CacheReadTokens = 80, CacheWriteTokens = null,
                        RequestCount = 3, OriginalTokens = "201", OriginalInput = "180", OriginalOutput = "21", OriginalRead = "160", OriginalWrite = null
                    },
                    new TraeReportRow
                    {
                        TimestampUtc = MakeTs(6), Model = "test", Source = "基础用量",
                        TotalTokens = 100, InputTokens = 90, OutputTokens = 10, CacheReadTokens = 80, CacheWriteTokens = null,
                        RequestCount = 3, OriginalTokens = "201", OriginalInput = "180", OriginalOutput = "21", OriginalRead = "160", OriginalWrite = null
                    },
                    new TraeReportRow
                    {
                        TimestampUtc = MakeTs(0), Model = "CUE", Source = "CUE 补全", TotalTokens = 30
                    },
                    new TraeReportRow
                    {
                        TimestampUtc = MakeTs(1), Model = "zero-orig", Source = "基础用量",
                        TotalTokens = 5, InputTokens = 5, OriginalTokens = "0", OriginalInput = null
                    }
                }
            };
            _store.SaveTraeReport(db, payload, skipSnapshot: false);

            UsageViewData viewToday = _store.GetTraeView(db, new UsageQueryRequest { Range = UsageRangeNames.Today, Page = 1, PageSize = 10 }, now);
            Assert.Equal(231, viewToday.Summary.TotalTokens);
            Assert.Equal(115.5m, viewToday.Summary.BillableTokens);
            Assert.Equal(3, viewToday.Summary.RequestCount);

            UsageViewData qa = _store.GetTraeView(db, new UsageQueryRequest { Range = UsageRangeNames.Days30, Model = "test", Page = 1, PageSize = 5 }, now);
            Assert.Equal(201, qa.Rows[0].TotalTokens);
            Assert.Equal(100.5m, qa.Rows[0].BillableTokens);
            Assert.Equal(100, qa.Rows[0].OfficialTokens);
            Assert.Equal(201m, qa.Models[0].BillableTokens);

            UsageViewData zero = _store.GetTraeView(db, new UsageQueryRequest { Range = UsageRangeNames.Days30, Model = "zero-orig", Page = 1, PageSize = 5 }, now);
            Assert.Equal(0, zero.Rows[0].TotalTokens);
            Assert.Equal(0m, zero.Rows[0].BillableTokens);
            Assert.Null(zero.Rows[0].InputTokens);

            UsageViewData heat = _store.GetTraeView(db, new UsageQueryRequest { Range = UsageRangeNames.Heatmap, Page = 1, PageSize = 50 }, now);
            Assert.Equal(30, heat.Series.Count(s => !s.OutsideRange));
            Assert.Null(heat.Series[0].TotalTokens);
            Assert.Null(heat.Series[0].BillableTokens);

            // Verify legacy string overagePanel / enterprisePanel deserialization.
            const string legacyJson = """{"date":"2026-12-24","overagePanel":"超额用量 0元","enterprisePanel":"企业模型文本","rows":[]}""";
            UsageSqliteClient.Execute(db, "INSERT OR REPLACE INTO trae_report(id,payload) VALUES(1,?)", new object?[] { legacyJson });
            TraeReportPayload? legacy = _store.GetTraeReport(db);
            Assert.NotNull(legacy);
            Assert.Equal("超额用量 0元", legacy!.OveragePanel?["text"]);
            Assert.Equal("企业模型文本", legacy.EnterprisePanel?["text"]);
        }

        [Fact]
        public void UsageStore_SaveTraeReportCrashConsistencyAndNoDuplicateSnapshots()
        {
            string db = NewTempPath("crash.sqlite");
            string jsonPath = NewTempPath("trae-usage-latest.json");

            _store.SaveTraeReport(db, new TraeReportPayload
            {
                Date = "2026-12-24",
                Used = 10m,
                Total = 100m,
                ResetDate = "2027-01-01",
                Signature = "sig-1",
                Rows = new List<TraeReportRow>
                {
                    new TraeReportRow { TimestampUtc = "2026-12-24T01:00:00Z", Model = "m1", TotalTokens = 50 }
                }
            }, skipSnapshot: false);

            string originalJson = File.ReadAllText(jsonPath, Utf8NoBom);
            Assert.Contains("sig-1", originalJson, StringComparison.Ordinal);

            string? capturedTmpPath = null;
            _store.BeforeReportReplaceHook = (tmp, target) =>
            {
                capturedTmpPath = tmp;
                throw new IOException("simulated crash before json replace");
            };
            try
            {
                Assert.Throws<IOException>(() => _store.SaveTraeReport(db, new TraeReportPayload
                {
                    Date = "2026-12-24",
                    Used = 25m,
                    Total = 100m,
                    ResetDate = "2027-01-01",
                    Signature = "sig-2",
                    Rows = new List<TraeReportRow>
                    {
                        new TraeReportRow { TimestampUtc = "2026-12-24T02:00:00Z", Model = "m2", TotalTokens = 80 }
                    }
                }, skipSnapshot: false));
            }
            finally
            {
                _store.BeforeReportReplaceHook = null;
            }

            // Temp file must be cleaned up, old JSON remains intact, SQLite has committed new report + snapshot.
            Assert.NotNull(capturedTmpPath);
            Assert.False(File.Exists(capturedTmpPath!));
            Assert.Contains("sig-1", File.ReadAllText(jsonPath, Utf8NoBom), StringComparison.Ordinal);

            TraeReportPayload? reloaded = _store.GetTraeReport(db);
            Assert.NotNull(reloaded);
            Assert.Equal("sig-2", reloaded!.Signature);
            Assert.Equal(25m, reloaded.Used);
            Assert.Equal(UsageSqliteClient.Query(db, "SELECT payload FROM trae_report WHERE id=1")[0]["payload"],
                File.ReadAllText(jsonPath, Utf8NoBom));

            long snapshotCountAfterCrash = Convert.ToInt64(
                UsageSqliteClient.Query(db, "SELECT COUNT(*) AS cnt FROM trae_snapshots")[0]["cnt"],
                CultureInfo.InvariantCulture);
            Assert.Equal(2L, snapshotCountAfterCrash);

            // Saving with skipSnapshot=true must NOT duplicate trae_snapshots.
            _store.SaveTraeReport(db, new TraeReportPayload
            {
                Date = "2026-12-24",
                Used = 25m,
                Total = 100m,
                ResetDate = "2027-01-01",
                Signature = "sig-3",
                SyncSource = "api",
                SkipSnapshot = true,
                Rows = reloaded.Rows
            }, skipSnapshot: true);

            long snapshotCountAfterApi = Convert.ToInt64(
                UsageSqliteClient.Query(db, "SELECT COUNT(*) AS cnt FROM trae_snapshots")[0]["cnt"],
                CultureInfo.InvariantCulture);
            Assert.Equal(2L, snapshotCountAfterApi);
            Assert.Contains("sig-3", File.ReadAllText(jsonPath, Utf8NoBom), StringComparison.Ordinal);
        }

        [Fact]
        public void ClaudeUsageScanner_DiscoveryIncrementalLockRewriteAndValidation()
        {
            string root = NewTempPath("projects");
            string project = Path.Combine(root, "project-ü");
            string subagents = Path.Combine(project, "session-subdir", "subagents");
            string workflows = Path.Combine(subagents, "workflows", "wf-synthetic");
            Directory.CreateDirectory(workflows);

            string main = Path.Combine(project, "main.jsonl");
            string agent = Path.Combine(subagents, "agent.jsonl");
            string workflow = Path.Combine(workflows, "workflow.jsonl");

            static string MakeLine(string id, int output, string stop, string session = "session-main", string model = "claude-raw-test-model", int input = 11)
            {
                return JsonSerializer.Serialize(new
                {
                    type = "assistant",
                    sessionId = session,
                    timestamp = "2026-06-01T12:00:00+02:00",
                    message = new
                    {
                        id,
                        model,
                        stop_reason = stop,
                        usage = new
                        {
                            input_tokens = input,
                            output_tokens = output,
                            cache_creation_input_tokens = 5,
                            cache_read_input_tokens = 2
                        }
                    }
                });
            }

            UsageClaudeScanResult missing = _scanner.Scan(NewTempPath("missing"), new Dictionary<string, UsageCursorState>());
            Assert.False(missing.Available);
            Assert.Equal(0, missing.Files);

            File.WriteAllText(main, MakeLine("covered-id", 2, "", "主会话") + "\n" + MakeLine("utf8-id", 4, "end_turn", "主会话") + "\n", Utf8NoBom);
            File.WriteAllText(agent, MakeLine("covered-id", 3, "", "sub-session") + "\n", Utf8NoBom);
            string wfFull = MakeLine("workflow-id", 1, "", "workflow-session");
            File.WriteAllText(workflow, wfFull.Substring(0, wfFull.Length / 2), Utf8NoBom);

            UsageClaudeScanResult first = _scanner.Scan(root, new Dictionary<string, UsageCursorState>());
            Assert.True(first.Available);
            Assert.Equal(3, first.Files);
            Assert.Equal(2, first.Rows.Count);
            UsageEventRecord covered = first.Rows.Single(r => r.Id == "covered-id");
            Assert.Equal(3, covered.OutputTokens);
            Assert.Equal("sub-session", covered.SessionId);
            Assert.Equal("claude-raw-test-model", covered.Model);
            Assert.Equal("2026-06-01T10:00:00.0000000+00:00", covered.TimestampUtc);
            Assert.Equal("主会话", first.Rows.Single(r => r.Id == "utf8-id").SessionId);
            Assert.All(first.Cursors.Values, c => Assert.Equal(ClaudeUsageScanner.CanonicalVersion, c.CanonicalVersion));

            // Append completion to partial workflow line.
            File.AppendAllText(workflow, wfFull.Substring(wfFull.Length / 2) + "\n" + MakeLine("workflow-id", 8, "end_turn", "workflow-session") + "\n", Utf8NoBom);
            UsageClaudeScanResult second = _scanner.Scan(root, first.Cursors);
            UsageEventRecord wfRow = second.Rows.Single(r => r.Id == "workflow-id");
            Assert.Equal(8, wfRow.OutputTokens);
            Assert.True(wfRow.IsFinal);

            // Repeat unchanged scan skips all files.
            UsageClaudeScanResult repeat = _scanner.Scan(root, second.Cursors);
            Assert.Empty(repeat.Rows);

            // Locked file retains prior cursor and emits warning.
            long mainOffset = second.Cursors[main].Offset;
            using (var locked = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                UsageClaudeScanResult blocked = _scanner.Scan(root, second.Cursors);
                Assert.Equal(mainOffset, blocked.Cursors[main].Offset);
                Assert.NotEmpty(blocked.Warnings);
            }

            // Rewritten file detected via boundary hash.
            File.WriteAllText(main, MakeLine("rewrite-id", 6, "", "主会话") + "\n" + MakeLine("utf8-id", 4, "end_turn", "主会话") + "\n", Utf8NoBom);
            UsageClaudeScanResult third = _scanner.Scan(root, second.Cursors);
            Assert.Single(third.Rows, r => r.Id == "rewrite-id");

            // Zero-sum omitted; fractional & string rejected.
            Assert.Null(_scanner.ParseUsageLine("""{"type":"assistant","sessionId":"s","timestamp":"2026-06-01T00:00:00Z","message":{"id":"z","model":"m","usage":{"input_tokens":0,"output_tokens":0,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}}"""));
            Assert.Null(_scanner.ParseUsageLine("""{"type":"assistant","sessionId":"s","timestamp":"2026-06-01T00:00:00Z","message":{"id":"f","model":"m","usage":{"input_tokens":1,"output_tokens":1.5,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}}"""));
            Assert.Null(_scanner.ParseUsageLine("""{"type":"assistant","sessionId":"s","timestamp":"2026-06-01T00:00:00Z","message":{"id":"st","model":"m","usage":{"input_tokens":"1","output_tokens":1,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}}"""));
            Assert.Null(_scanner.ParseUsageLine("""{"type":"assistant","sessionId":"s","timestamp":"2026-06-01T00:00:00Z","message":{"id":"b","model":"m","usage":{"input_tokens":true,"output_tokens":1,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}}"""));

            // Existing v3 cursors replay once to recover previously discarded cache facts.
            var v3Cursors = third.Cursors.ToDictionary(
                kv => kv.Key,
                kv => new UsageCursorState
                {
                    CanonicalVersion = 3,
                    Offset = kv.Value.Offset,
                    Size = kv.Value.Size,
                    MtimeUtcTicks = kv.Value.MtimeUtcTicks,
                    Boundary = kv.Value.Boundary
                },
                StringComparer.Ordinal);
            UsageClaudeScanResult upgraded = _scanner.Scan(root, v3Cursors);
            Assert.NotEmpty(upgraded.Rows);
            Assert.All(upgraded.Cursors.Values, c => Assert.Equal(ClaudeUsageScanner.CanonicalVersion, c.CanonicalVersion));

            // Invalid UTF-8 bytes are skipped with warning without crashing scan.
            string badUtf8File = Path.Combine(project, "bad-utf8.jsonl");
            byte[] badBytes = new byte[] { 0xFF, 0xFE, (byte)'\n' };
            byte[] goodBytes = Utf8NoBom.GetBytes(MakeLine("after-bad-utf8", 5, "end_turn") + "\n");
            File.WriteAllBytes(badUtf8File, badBytes.Concat(goodBytes).ToArray());
            UsageClaudeScanResult badScan = _scanner.Scan(root, upgraded.Cursors);
            Assert.Single(badScan.Rows, r => r.Id == "after-bad-utf8");
            Assert.NotEmpty(badScan.Warnings);

            // Large line spanning > 64KB chunk boundary parses cleanly.
            string longSession = new string('x', 80_000);
            string longFile = Path.Combine(project, "long.jsonl");
            File.WriteAllText(longFile, MakeLine("long-line-id", 9, "end_turn", longSession) + "\n", Utf8NoBom);
            UsageClaudeScanResult longScan = _scanner.Scan(root, badScan.Cursors);
            UsageEventRecord longRow = longScan.Rows.Single(r => r.Id == "long-line-id");
            Assert.Equal(longSession, longRow.SessionId);
        }

        [Fact]
        public void TraeCredentialStore_DpapiRoundTripNoPlaintextAndValidation()
        {
            string dbPath = NewTempPath("usage.db");
            Assert.False(_credStore.HasCredentials(dbPath));
            Assert.Null(_credStore.GetCredentialSummary(dbPath));
            Assert.Null(_credStore.LoadCredentials(dbPath));

            const string secret = "SuperSecret#Trae2026!";
            _credStore.SaveCredentials(dbPath, "alice@corp.example", secret);
            Assert.True(_credStore.HasCredentials(dbPath));

            string credPath = _credStore.GetCredentialPath(dbPath);
            string rawJson = File.ReadAllText(credPath, Utf8NoBom);
            Assert.DoesNotContain(secret, rawJson, StringComparison.Ordinal);

            TraeCredentialSummary? summary = _credStore.GetCredentialSummary(dbPath);
            Assert.NotNull(summary);
            Assert.Equal("alice@corp.example", summary!.Email);
            Assert.Equal(TraeCredentialStore.DefaultBaseUrl, summary.BaseUrl);

            TraeCredentials? loaded = _credStore.LoadCredentials(dbPath);
            Assert.NotNull(loaded);
            Assert.Equal("alice@corp.example", loaded!.Email);
            Assert.Equal(secret, loaded.Password);
            Assert.Equal(TraeCredentialStore.DefaultBaseUrl, loaded.BaseUrl);

            Assert.Throws<ArgumentException>(() => _credStore.SaveCredentials(dbPath, "a@b.com", "pw", "http://insecure.example"));
            Assert.Throws<ArgumentException>(() => _credStore.SaveCredentials(dbPath, "  ", "pw"));
            Assert.Throws<ArgumentException>(() => _credStore.SaveCredentials(dbPath, "a@b.com", ""));

            // Corrupt payload throws clear decryption failure.
            File.WriteAllText(credPath, """{"baseUrl":"https://console.enterprise.trae.cn","email":"a@b.com","protectedPassword":"AAAA"}""", Utf8NoBom);
            Assert.Throws<InvalidOperationException>(() => _credStore.LoadCredentials(dbPath));

            _credStore.RemoveCredentials(dbPath);
            Assert.False(_credStore.HasCredentials(dbPath));
        }

        [Fact]
        public async Task TraeSyncService_ApiFarFutureCookieFallbackLockAndBrowserHelpers()
        {
            string dbPath = NewTempPath("api-usage.db");
            var now = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.FromHours(8));
            long tsToday = now.AddHours(-1).ToUnixTimeSeconds();
            long tsOld = now.AddDays(-5).ToUnixTimeSeconds();

            // Seed existing quota snapshot and report metadata that API sync must preserve.
            _store.SaveTraeSnapshot(dbPath, new TraeQuotaSnapshot
            {
                CapturedUtc = "2026-12-20T00:00:00Z",
                Unit = "元",
                Total = "300",
                Used = "42.5",
                PeriodStart = "2026-12-01",
                PeriodEnd = "2026-12-31",
                ResetText = "2027-01-01 重置",
                Source = "manual"
            });
            _store.SaveTraeReport(dbPath, new TraeReportPayload
            {
                Date = "2026-12-20",
                Used = 42.5m,
                Total = 300m,
                PeriodStart = "2026-12-01",
                PeriodEnd = "2026-12-31",
                ResetDate = "2027-01-01",
                Models = new List<TraeBillingModelItem> { new TraeBillingModelItem { Model = "M1", Used = "42.5" } },
                Periods = new List<Dictionary<string, string?>> { new Dictionary<string, string?> { ["周期"] = "2026-12" } },
                Limits = new List<Dictionary<string, string?>> { new Dictionary<string, string?> { ["月度限额"] = "300" } },
                OveragePanel = new Dictionary<string, object?> { ["text"] = "keep-overage" },
                EnterprisePanel = new Dictionary<string, object?> { ["text"] = "keep-enterprise" }
            }, skipSnapshot: true);

            _credStore.SaveCredentials(dbPath, "alice@corp.example", "SecretPw#1");

            var requests = new List<(Uri Uri, string CookieHeader, string Body)>();
            int detailCalls = 0;
            int loginCode = 0;

            using var handler = new FakeHttpMessageHandler(async (req, ct) =>
            {
                string body = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;
                string cookie = req.Headers.TryGetValues("Cookie", out IEnumerable<string>? vals)
                    ? string.Join("; ", vals)
                    : string.Empty;
                requests.Add((req.RequestUri!, cookie, body));

                if (req.RequestUri!.AbsolutePath.EndsWith("/account/login", StringComparison.Ordinal))
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { code = loginCode, message = loginCode == 0 ? "ok" : "密码错误" }),
                            Utf8NoBom,
                            "application/json")
                    };
                    resp.Headers.TryAddWithoutValidation(
                        "Set-Cookie",
                        "X-Cloudide-Tob-Session=tok_test_value; expires=Tue, 11 Sep 58992 17:41:02 GMT; domain=console.enterprise.trae.cn; path=/; HttpOnly; secure; SameSite=Lax");
                    resp.Headers.TryAddWithoutValidation(
                        "Set-Cookie",
                        "sessionid=; Path=/; Expires=Thu, 01 Jan 1970 00:00:01 GMT; Max-Age=0; HttpOnly; SameSite=Lax");
                    return resp;
                }

                if (req.RequestUri.AbsolutePath.EndsWith("/get_user_token_usage_detail", StringComparison.Ordinal))
                {
                    detailCalls++;
                    using JsonDocument reqDoc = JsonDocument.Parse(body);
                    long startMs = reqDoc.RootElement.GetProperty("start_time").GetInt64();
                    long endMs = reqDoc.RootElement.GetProperty("end_time").GetInt64();
                    Assert.True(endMs - startMs <= 30L * 86400000L);

                    // Force one fallback retry to 29-day window.
                    if (detailCalls == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"code":40001,"message":"window too wide"}""", Utf8NoBom, "application/json")
                        };
                    }

                    Assert.Equal(29L * 86400000L, endMs - startMs);
                    var items = new object[]
                    {
                        new
                        {
                            request_time = tsToday, session_id = "sid-qa-1", scene = "chat", app = "TRAE IDE",
                            display_name = "Claude-4-Sonnet", model_name = "claude-4-sonnet", billing_source = "基础用量",
                            tokens_usage = 201, discounted_tokens_usage = 100, input_tokens = 180, output_tokens = 21,
                            cache_input_tokens = 160, cache_storage_tokens = "-", model_call_count = 3
                        },
                        new
                        {
                            request_time = tsToday, session_id = "", scene = "cue", app = "TRAE IDE",
                            display_name = "CUE-Model", tokens_usage = 30, model_call_count = 5
                        },
                        new
                        {
                            request_time = tsToday, session_id = (string?)null, scene = "cue", app = "TRAE IDE",
                            display_name = "CUE-Model", tokens_usage = 45, model_call_count = 2
                        },
                        new
                        {
                            request_time = tsOld, session_id = "sid-qa-2", scene = "chat", app = "TRAE CLI",
                            display_name = "GPT-5", tokens_usage = 400, discounted_tokens_usage = 200,
                            input_tokens = 300, output_tokens = 100, cache_input_tokens = (long?)null, cache_storage_tokens = (long?)null, model_call_count = 4
                        }
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { code = 0, items }), Utf8NoBom, "application/json")
                    };
                }

                throw new InvalidOperationException("Unexpected URL: " + req.RequestUri);
            });

            var sync = new TraeSyncService(_store, _credStore, handler);

            // Far-future Set-Cookie forwarded on detail calls, fallback retry succeeds, existing quota preserved.
            TraeSyncResult result = await sync.SyncApiAsync(dbPath, automatic: false, now: now);
            Assert.Equal("api", result.SyncMode);
            Assert.True(result.Downloaded);
            Assert.Equal(4, result.RowCount);
            Assert.Equal(676, result.TotalTokens);
            Assert.Equal(338m, result.BillableTokens);
            Assert.Equal(7, result.Calls);
            Assert.Equal(42.5m, result.Used);
            Assert.Equal(300m, result.Total);

            // Verify far-future cookie was forwarded and expired cookie was omitted.
            Assert.Equal(3, requests.Count);
            Assert.Contains("X-Cloudide-Tob-Session=tok_test_value", requests[1].CookieHeader, StringComparison.Ordinal);
            Assert.DoesNotContain("sessionid=", requests[1].CookieHeader, StringComparison.Ordinal);

            // Existing snapshot & panels preserved.
            TraeQuotaSnapshot? snapAfter = _store.GetLatestTraeSnapshot(dbPath);
            Assert.NotNull(snapAfter);
            Assert.Equal("manual", snapAfter!.Source);
            Assert.Equal("42.5", snapAfter.Used);

            TraeReportPayload? reportAfter = _store.GetTraeReport(dbPath);
            Assert.NotNull(reportAfter);
            Assert.Equal("keep-overage", reportAfter!.OveragePanel?["text"]);
            Assert.Equal("keep-enterprise", reportAfter.EnterprisePanel?["text"]);
            Assert.Single(reportAfter.Models);
            Assert.Single(reportAfter.Periods);
            Assert.Single(reportAfter.Limits);
            Assert.Equal(75, reportAfter.CueTokens);

            // Mutual exclusion via trae-sync.lock.
            string lockPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath))!, "trae-sync.lock");
            string jsonPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath))!, "trae-usage-latest.json");
            string jsonBeforeLock = File.ReadAllText(jsonPath, Utf8NoBom);
            using (var externalLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                await Assert.ThrowsAsync<IOException>(() => sync.SyncApiAsync(dbPath, automatic: false, now: now));
            }
            Assert.Equal(jsonBeforeLock, File.ReadAllText(jsonPath, Utf8NoBom));
            Assert.Equal(4, _store.GetTraeReport(dbPath)!.Rows.Count);

            // Login failure does not overwrite existing report.
            loginCode = 40101;
            InvalidOperationException loginEx = await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncApiAsync(dbPath, automatic: false, now: now));
            Assert.Contains("重新登录", loginEx.Message, StringComparison.Ordinal);
            Assert.Contains("密码错误", loginEx.Message, StringComparison.Ordinal);
            Assert.Equal(4, _store.GetTraeReport(dbPath)!.Rows.Count);

            // No credentials behavior (isolated directory so trae-credentials.json is absent).
            string noCredDir = NewTempPath("no-cred-dir");
            Directory.CreateDirectory(noCredDir);
            string noCredDb = Path.Combine(noCredDir, "no-cred.db");
            TraeSyncResult needsLogin = await sync.SyncApiAsync(noCredDb, automatic: false, now: now);
            Assert.True(needsLogin.NeedsLogin);
            await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncApiAsync(noCredDb, automatic: true, now: now));

            // Browser helpers: ParsePageText, embedded TraeExport.js, loopback WebSocket check, auto+interactive guard.
            const string pageText = """
                模型消耗统计区间：2026/11/16 至 2026/12/15，席位额度将于 2026/12/16 重置。
                TRAE 内置模型
                基础用量
                总用量
                ￥300.005
                |
                ￥300
                模型一
                ￥81.542
                模型二
                ￥0.000
                CUE 用量
                CUE 总消耗
                361,995 Token
                """;
            TraeReportPayload pageParsed = sync.ParsePageText(pageText);
            Assert.Equal(300.005m, pageParsed.Used);
            Assert.Equal(300m, pageParsed.Total);
            Assert.Equal(2, pageParsed.Models.Count);
            Assert.Equal(361995, pageParsed.CueTokens);
            Assert.Equal("2026/12/15", pageParsed.PeriodEnd);
            Assert.Throws<InvalidOperationException>(() => sync.ParsePageText("登录页面"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncBrowserAsync(dbPath, automatic: true, interactive: true));

            MethodInfo? loadScript = typeof(TraeSyncService).GetMethod("LoadTraeExportScript", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(loadScript);
            string script = (string)loadScript!.Invoke(null, null)!;
            Assert.Contains("export", script, StringComparison.Ordinal);

            MethodInfo? validateWs = typeof(TraeSyncService).GetMethod("ValidateDevToolsWebSocketUrl", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(validateWs);
            Uri validWs = (Uri)validateWs!.Invoke(null, new object[] { "ws://127.0.0.1:12345/devtools/page/test" })!;
            Assert.Equal("127.0.0.1", validWs.Host);
            foreach (string badWs in new[] { "wss://127.0.0.1:12345/devtools/page/test", "ws://localhost:12345/devtools/page/test", "ws://192.168.1.2:12345/devtools/page/test" })
            {
                TargetInvocationException tie = Assert.Throws<TargetInvocationException>(() => validateWs.Invoke(null, new object[] { badWs }));
                Assert.IsType<InvalidOperationException>(tie.InnerException);
            }
        }

        private sealed class FakeHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

            public FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return _handler(request, cancellationToken);
            }
        }

        private static string CreateSyntheticTraeWorkbook(string path)
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

            WriteZipEntry(zip, "xl/workbook.xml",
                """<x:workbook xmlns:x="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><x:sheets><x:sheet name="问答用量明细" sheetId="1" r:id="rId1"/><x:sheet name="补全用量明细" sheetId="2" r:id="rId2"/><x:sheet name="成员用量配额" sheetId="3" r:id="rId3"/><x:sheet name="成员用量明细" sheetId="4" r:id="rId4"/></x:sheets></x:workbook>""");
            WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
                """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet3.xml"/><Relationship Id="rId4" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet4.xml"/></Relationships>""");
            WriteZipEntry(zip, "xl/sharedStrings.xml",
                """<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><si><t>基础用量</t></si><si><t>Claude-4</t></si></sst>""");
            WriteZipEntry(zip, "xl/worksheets/sheet1.xml",
                """
                <x:worksheet xmlns:x="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><x:sheetData>
                  <x:row r="1">
                    <x:c r="A1" t="inlineStr"><x:is><x:t>时间</x:t></x:is></x:c>
                    <x:c r="B1" t="inlineStr"><x:is><x:t>客户端</x:t></x:is></x:c>
                    <x:c r="C1" t="inlineStr"><x:is><x:t>模型</x:t></x:is></x:c>
                    <x:c r="D1" t="inlineStr"><x:is><x:t>Token消耗</x:t></x:is></x:c>
                    <x:c r="E1" t="inlineStr"><x:is><x:t>调用模型次数</x:t></x:is></x:c>
                    <x:c r="F1" t="inlineStr"><x:is><x:t>输入Token</x:t></x:is></x:c>
                    <x:c r="G1" t="inlineStr"><x:is><x:t>输出Token</x:t></x:is></x:c>
                    <x:c r="H1" t="inlineStr"><x:is><x:t>读取 Cache Token</x:t></x:is></x:c>
                    <x:c r="I1" t="inlineStr"><x:is><x:t>缓存写入/命中Token</x:t></x:is></x:c>
                    <x:c r="J1" t="inlineStr"><x:is><x:t>消耗来源</x:t></x:is></x:c>
                    <x:c r="K1" t="inlineStr"><x:is><x:t>Token消耗（折前）</x:t></x:is></x:c>
                    <x:c r="L1" t="inlineStr"><x:is><x:t>Session ID</x:t></x:is></x:c>
                  </x:row>
                  <x:row r="2">
                    <x:c r="A2" t="inlineStr"><x:is><x:t>2026-12-24 09:00:00</x:t></x:is></x:c>
                    <x:c r="B2" t="inlineStr"><x:is><x:t>TRAE IDE</x:t></x:is></x:c>
                    <x:c r="C2" t="s"><x:v>1</x:v></x:c>
                    <x:c r="D2"><x:v>100</x:v></x:c>
                    <x:c r="E2"><x:v>3</x:v></x:c>
                    <x:c r="F2"><x:v>90</x:v></x:c>
                    <x:c r="G2"><x:v>10</x:v></x:c>
                    <x:c r="H2"><x:v>80</x:v></x:c>
                    <x:c r="I2" t="inlineStr"><x:is><x:t>-</x:t></x:is></x:c>
                    <x:c r="J2" t="s"><x:v>0</x:v></x:c>
                    <x:c r="K2"><x:v>201</x:v></x:c>
                    <x:c r="L2" t="inlineStr"><x:is><x:t>sid-1</x:t></x:is></x:c>
                  </x:row>
                </x:sheetData></x:worksheet>
                """);
            WriteZipEntry(zip, "xl/worksheets/sheet2.xml",
                """
                <x:worksheet xmlns:x="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><x:sheetData>
                  <x:row r="1">
                    <x:c r="A1" t="inlineStr"><x:is><x:t>时间</x:t></x:is></x:c>
                    <x:c r="B1" t="inlineStr"><x:is><x:t>客户端</x:t></x:is></x:c>
                    <x:c r="C1" t="inlineStr"><x:is><x:t>模型</x:t></x:is></x:c>
                    <x:c r="D1" t="inlineStr"><x:is><x:t>Token消耗</x:t></x:is></x:c>
                  </x:row>
                  <x:row r="2">
                    <x:c r="A2" t="inlineStr"><x:is><x:t>2026-12-24 09:05:00</x:t></x:is></x:c>
                    <x:c r="B2" t="inlineStr"><x:is><x:t>TRAE IDE</x:t></x:is></x:c>
                    <x:c r="C2" t="inlineStr"><x:is><x:t>CUE</x:t></x:is></x:c>
                    <x:c r="D2"><x:v>30</x:v></x:c>
                  </x:row>
                </x:sheetData></x:worksheet>
                """);
            WriteZipEntry(zip, "xl/worksheets/sheet3.xml",
                """
                <x:worksheet xmlns:x="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><x:sheetData>
                  <x:row r="1">
                    <x:c r="A1" t="inlineStr"><x:is><x:t>成员姓名</x:t></x:is></x:c>
                    <x:c r="B1" t="inlineStr"><x:is><x:t>成员邮箱</x:t></x:is></x:c>
                    <x:c r="C1" t="inlineStr"><x:is><x:t>月度限额</x:t></x:is></x:c>
                  </x:row>
                  <x:row r="2">
                    <x:c r="A2" t="inlineStr"><x:is><x:t>Alice</x:t></x:is></x:c>
                    <x:c r="B2" t="inlineStr"><x:is><x:t>alice@secret.invalid</x:t></x:is></x:c>
                    <x:c r="C2"><x:v>300</x:v></x:c>
                  </x:row>
                </x:sheetData></x:worksheet>
                """);
            WriteZipEntry(zip, "xl/worksheets/sheet4.xml",
                """
                <x:worksheet xmlns:x="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><x:sheetData>
                  <x:row r="1">
                    <x:c r="A1" t="inlineStr"><x:is><x:t>成员姓名</x:t></x:is></x:c>
                    <x:c r="B1" t="inlineStr"><x:is><x:t>周期</x:t></x:is></x:c>
                    <x:c r="C1" t="inlineStr"><x:is><x:t>超额会话Token消耗</x:t></x:is></x:c>
                  </x:row>
                  <x:row r="2">
                    <x:c r="A2" t="inlineStr"><x:is><x:t>Alice</x:t></x:is></x:c>
                    <x:c r="B2" t="inlineStr"><x:is><x:t>2026-12</x:t></x:is></x:c>
                    <x:c r="C2"><x:v>0</x:v></x:c>
                  </x:row>
                </x:sheetData></x:worksheet>
                """);
            return path;
        }

        private static void WriteZipEntry(ZipArchive zip, string name, string xml)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name);
            using var stream = entry.Open();
            byte[] bytes = Utf8NoBom.GetBytes(xml);
            stream.Write(bytes, 0, bytes.Length);
        }
    }
}
