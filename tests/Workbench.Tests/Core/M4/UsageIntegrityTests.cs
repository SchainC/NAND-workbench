using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Workbench.Core.Contracts;
using Workbench.Core.Usage.Storage;
using Workbench.Core.Usage.Sync;
using Xunit;

namespace Workbench.Tests.Core.M4
{
    [Trait("Category", "Core")]
    public sealed class UsageIntegrityTests : IDisposable
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
        private const string Workbook = """
            <workbook xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets><sheet name="问答用量明细" r:id="rId1"/></sheets>
            </workbook>
            """;
        private const string Relationships = "xl/_rels/workbook.xml.rels";
        private const string ReportMirror = "trae-usage-latest.json";
        private readonly string _temp = Directory.CreateTempSubdirectory("wb-usage-integrity-").FullName;
        private readonly UsageStore _store = new();
        private readonly ClaudeUsageScanner _scanner = new();
        private static readonly Dictionary<string, UsageCursorState> NoCursors = new();

        public void Dispose() => Directory.Delete(_temp, recursive: true);

        [Fact]
        public void WorkbookRejectsOversizedSourceAndEntryCount()
        {
            string source = Path.Combine(_temp, "oversized.xlsx");
            using (FileStream stream = File.Create(source))
            {
                stream.SetLength(UsageStore.MaxWorkbookFileBytes + 1L);
            }
            Assert.Contains("compressed file size", Assert.Throws<InvalidDataException>(() => _store.ReadTraeWorkbook(source)).Message);

            string entries = MakeWorkbook("entries", zip =>
            {
                for (int i = 0; i <= UsageStore.MaxWorkbookEntries; i++)
                {
                    zip.CreateEntry($"part-{i}.xml");
                }
            });
            Assert.Contains("ZIP entry count", Assert.Throws<InvalidDataException>(() => _store.ReadTraeWorkbook(entries)).Message);
        }

        [Fact]
        public void WorkbookRejectsExpandedPartAndAggregateOverBudget()
        {
            string entry = MakeWorkbook("entry", zip => WritePart(zip, "xl/workbook.xml", "<workbook/>",
                padding: UsageStore.MaxWorkbookPartBytes));
            Assert.Contains("part exceeds the expanded size", Assert.Throws<InvalidDataException>(() => _store.ReadTraeWorkbook(entry)).Message);

            // Each UTF-16 part is individually below the byte and XML character limits.
            int padding = UsageStore.MaxWorkbookXmlCharacters - 1024;
            string aggregate = MakeWorkbook("aggregate", zip =>
            {
                WritePart(zip, "xl/workbook.xml", Workbook, padding, Encoding.Unicode);
                WritePart(zip, Relationships, RelXml("worksheets/sheet1.xml"), padding, Encoding.Unicode);
                WritePart(zip, "xl/sharedStrings.xml", "<sst/>", padding, Encoding.Unicode);
            });
            Assert.Contains("total expanded size", Assert.Throws<InvalidDataException>(() => _store.ReadTraeWorkbook(aggregate)).Message);
        }

        [Fact]
        public void WorkbookRejectsXmlDocumentOverCharacterBudget()
        {
            string workbook = MakeWorkbook("xml", zip => WritePart(zip, "xl/workbook.xml", "<workbook/>",
                padding: UsageStore.MaxWorkbookXmlCharacters));
            XmlException error = Assert.Throws<XmlException>(() => _store.ReadTraeWorkbook(workbook));
            Assert.Contains(nameof(XmlReaderSettings.MaxCharactersInDocument), error.Message);
        }

        [Theory]
        [InlineData("../../sheet.xml")]
        [InlineData("/../sheet.xml")]
        [InlineData("%2e%2e/sheet.xml")]
        [InlineData("worksheets%2fsheet.xml")]
        [InlineData("work\\sheet.xml")]
        [InlineData("//host/sheet.xml")]
        public void WorkbookRejectsInvalidRelationshipBeforeLookup(string target)
        {
            string workbook = MakeWorkbook("relationship", zip =>
            {
                WritePart(zip, "xl/workbook.xml", Workbook);
                WritePart(zip, Relationships, RelXml(target));
                WritePart(zip, "sheet.xml", "<worksheet/>");
            });
            InvalidDataException error = Assert.Throws<InvalidDataException>(() => _store.ReadTraeWorkbook(workbook));
            Assert.Contains("工作簿关系", error.Message);
        }

        [Fact]
        public void InitializeDbRejectsIncompleteSchemaWithoutRepairingIt()
        {
            string db = Path.Combine(_temp, "incomplete.db");
            UsageSqliteClient.Batch(db, new[]
            {
                "CREATE TABLE usage_schema_v1 (version INTEGER NOT NULL)",
                "CREATE TABLE usage_events (id TEXT PRIMARY KEY)"
            });
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => _store.InitializeDb(db));
            Assert.Contains("Invalid usage_schema_v1 layout", error.Message);
            Assert.Empty(UsageSqliteClient.Query(db, "SELECT name FROM sqlite_master WHERE name='usage_cursors'"));
        }

        [Theory]
        [InlineData("DROP TABLE usage_cursors", "CREATE TABLE usage_cursors (path TEXT, cursor_json TEXT NOT NULL)")]
        [InlineData("DROP TABLE usage_cursors", "CREATE TABLE usage_cursors (path TEXT, cursor_json TEXT, PRIMARY KEY(path, cursor_json))")]
        [InlineData("DROP TABLE trae_snapshots", "CREATE TABLE trae_snapshots (id INTEGER PRIMARY KEY)")]
        [InlineData("CREATE TABLE trae_report (id INTEGER PRIMARY KEY, wrong TEXT)")]
        [InlineData("CREATE TABLE trae_report (id TEXT PRIMARY KEY, payload TEXT NOT NULL)")]
        [InlineData("DROP TABLE trae_snapshots", "CREATE TABLE trae_snapshots (id INTEGER PRIMARY KEY DESC, captured_utc TEXT, unit TEXT, total TEXT, used TEXT, period_start TEXT, period_end TEXT, reset_text TEXT, source TEXT)")]
        [InlineData("CREATE VIEW trae_report AS SELECT 1 AS id, '' AS payload")]
        [InlineData("DROP TABLE usage_schema_v1", "CREATE TABLE usage_schema_v1 (other INTEGER)")]
        public void InitializeDbRejectsInvalidRequiredTablesAndKeys(string first, string? second = null)
        {
            string db = Path.Combine(_temp, "layout.db");
            _store.InitializeDb(db);
            UsageSqliteClient.Batch(db, second is null ? new[] { first } : new[] { first, second });
            Assert.Contains("Invalid usage_schema_v1 layout",
                Assert.Throws<InvalidOperationException>(() => _store.InitializeDb(db)).Message);
        }

        [Fact]
        public async Task InitializeDbSerializesConcurrentFirstOpenAndReadsEmptyLegacyMarker()
        {
            string db = Path.Combine(_temp, "fresh.db");
            const int workers = 8;
            using var start = new Barrier(workers);
            Task[] initializers = Enumerable.Range(0, workers).Select(_ => LongRunning(() =>
            {
                Assert.True(start.SignalAndWait(WaitLimit));
                new UsageStore().InitializeDb(db);
            })).ToArray();
            await Task.WhenAll(initializers).WaitAsync(WaitLimit + WaitLimit);
            Assert.Empty(UsageSqliteClient.Query(db, "SELECT version FROM usage_schema_v1"));
            Assert.Empty(_store.GetCursors(db));
        }

        [Fact]
        public async Task SaveTraeReportSerializesSqliteCommitThroughMirrorReplaceAcrossDirectoryAliases()
        {
            string usage = Directory.CreateDirectory(Path.Combine(_temp, "usage")).FullName;
            string alias = Path.Combine(_temp, "alias");
            try
            {
                CreateLink("/J", alias, usage);
                string db = Path.Combine(usage, "usage.db");
                string aliasDb = Path.Combine(alias, "usage.db");
                string json = Path.Combine(usage, ReportMirror);
                _store.SaveTraeReport(db, new TraeReportPayload { Signature = "initial" });
                using var aCommitted = new ManualResetEventSlim();
                using var resumeA = new ManualResetEventSlim();
                using var bStarted = new ManualResetEventSlim();
                using var bCommitted = new ManualResetEventSlim();
                var second = new UsageStore { BeforeReportReplaceHook = (_, _) => bCommitted.Set() };
                _store.BeforeReportReplaceHook = (_, _) =>
                {
                    aCommitted.Set();
                    Assert.True(resumeA.Wait(WaitLimit));
                };

                Task saveA = LongRunning(() => _store.SaveTraeReport(db, new TraeReportPayload { Signature = "report-A" }));
                Task saveB = Task.CompletedTask;
                try
                {
                    Assert.True(aCommitted.Wait(WaitLimit));
                    Assert.Contains("report-A", ReadSqliteReport(db));
                    Assert.Contains("initial", File.ReadAllText(json, Utf8));
                    saveB = LongRunning(() =>
                    {
                        bStarted.Set();
                        second.SaveTraeReport(aliasDb, new TraeReportPayload { Signature = "report-B", Used = 23m });
                    });
                    Assert.True(bStarted.Wait(WaitLimit));
                    Assert.False(bCommitted.Wait(TimeSpan.FromMilliseconds(350)), "Save B committed before save A could replace the mirror.");
                }
                finally
                {
                    resumeA.Set();
                    await Task.WhenAll(saveA, saveB).WaitAsync(WaitLimit);
                }

                // Inspect the raw outputs before GetTraeReport has a chance to repair them.
                string authoritative = ReadSqliteReport(db);
                Assert.Contains("report-B", authoritative);
                Assert.Equal(authoritative, File.ReadAllText(json, Utf8));
                File.Delete(json);
                Assert.Equal("report-B", _store.GetTraeReport(db)?.Signature);
                Assert.Equal(authoritative, File.ReadAllText(json, Utf8));
            }
            finally
            {
                if (Directory.Exists(alias))
                {
                    Directory.Delete(alias);
                }
            }
        }

        [Fact]
        public void ClaudeEqualRankCacheReplayEnrichesScannerAndSqliteWithoutChangingWinner()
        {
            string root = Path.Combine(_temp, "projects");
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "project")).FullName, "usage.jsonl");
            string[] records =
            {
                ClaudeLine("event", "winner"),
                ClaudeLine("event", "wrong-total", write: 11, shortTtl: 6),
                ClaudeLine("event", "5m-fact", shortTtl: 6),
                ClaudeLine("event", "conflicting-1h", longTtl: 3),
                ClaudeLine("incompatible", "winner"),
                ClaudeLine("incompatible", "wrong-read-total", read: 99, longTtl: 2),
                ClaudeLine("incompatible", "wrong-rank", output: 1, longTtl: 2)
            };
            File.WriteAllLines(file, records, Utf8);
            UsageClaudeScanResult scan = _scanner.Scan(root, NoCursors);
            UsageEventRecord winner = scan.Rows.Single(r => r.Id == "event");
            Assert.True(winner.CacheBreakdownKnown);
            Assert.Equal("winner", winner.Model);
            Assert.Equal(4, winner.CacheWrite1hTokens);
            Assert.Equal(6, winner.CacheWriteTokens - winner.CacheWrite1hTokens);
            Assert.Null(scan.Rows.Single(r => r.Id == "incompatible").CacheWrite1hTokens);

            // Feed independently parsed replays to exercise the upsert, without scanner dedup hiding a bug.
            string db = Path.Combine(_temp, "replay.db");
            foreach (string record in records)
            {
                _store.SaveClaudeScan(db, new[] { Assert.IsType<UsageEventRecord>(_scanner.ParseUsageLine(record)) }, NoCursors);
            }
            const string sql = "SELECT model,cache_breakdown_known,cache_write_1h_tokens,cache_write_tokens-cache_write_1h_tokens AS split_5m FROM usage_events WHERE id=?";
            var stored = UsageSqliteClient.Query(db, sql, new object?[] { "event" }).Single();
            Assert.Equal("winner", stored["model"]);
            Assert.Equal(1L, stored["cache_breakdown_known"]);
            Assert.Equal(4L, stored["cache_write_1h_tokens"]);
            Assert.Equal(6L, stored["split_5m"]);
            Assert.Null(UsageSqliteClient.Query(db, sql, new object?[] { "incompatible" }).Single()["cache_write_1h_tokens"]);
        }

        [Fact]
        public void ClaudeRejectsJunctionAncestorAndHandlesOutsidePhysicalRoot()
        {
            string target = Directory.CreateDirectory(Path.Combine(_temp, "target")).FullName;
            string root = Path.Combine(target, "projects");
            string project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            string inside = Path.Combine(project, "inside.jsonl");
            File.WriteAllText(inside, ClaudeLine("ordinary", "fixture") + "\n", Utf8);
            string junction = Path.Combine(_temp, "linked-ancestor");
            try
            {
                CreateLink("/J", junction, target);
                UsageClaudeScanResult scan = _scanner.Scan(Path.Combine(junction, "projects"), NoCursors);
                Assert.False(scan.Available);
                Assert.Empty(scan.Rows);
            }
            finally
            {
                if (Directory.Exists(junction))
                {
                    Directory.Delete(junction);
                }
            }

            string sibling = Directory.CreateDirectory(root + "-outside").FullName;
            string outside = Path.Combine(sibling, "outside.jsonl");
            File.WriteAllText(outside, ClaudeLine("outside", "fixture") + "\n", Utf8);
            // Check the exact opened-handle guard with a prefix-sharing sibling, rather than relying on a race.
            using var insideHandle = File.OpenHandle(inside);
            using var outsideHandle = File.OpenHandle(outside);
            string physicalRoot = Path.GetDirectoryName(Path.GetDirectoryName(ClaudeUsageScanner.GetPhysicalPath(insideHandle)))!;
            ClaudeUsageScanner.ValidateJsonlHandle(insideHandle, physicalRoot);
            Assert.Contains("outside the scan root",
                Assert.Throws<IOException>(() => ClaudeUsageScanner.ValidateJsonlHandle(outsideHandle, physicalRoot)).Message);

            string hardLink = Path.Combine(project, "hard-link.jsonl");
            CreateLink("/H", hardLink, outside);
            using var linkedHandle = File.OpenHandle(hardLink);
            Assert.Contains("multiple hard links",
                Assert.Throws<IOException>(() => ClaudeUsageScanner.ValidateJsonlHandle(linkedHandle, physicalRoot)).Message);
        }

        [Fact]
        public void ClaudeOversizedLineKeepsPendingCursorThenSkipsOnlyAtVerifiedNewline()
        {
            string root = Path.Combine(_temp, "projects");
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "project")).FullName, "large.jsonl");
            string firstLine = ClaudeLine("first", "fixture") + "\n";
            File.WriteAllText(file, firstLine, Utf8);
            // Larger than the cap by several multiples, written without building a huge test string.
            byte[] block = new byte[64 * 1024];
            Array.Fill(block, (byte)'x');
            using (var stream = new FileStream(file, FileMode.Append))
            {
                for (int i = 0; i < 4 * ClaudeUsageScanner.MaxLineBytes / block.Length; i++)
                {
                    stream.Write(block);
                }
            }

            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            UsageClaudeScanResult pending = _scanner.Scan(root, NoCursors);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            Assert.True(allocated < 3L * ClaudeUsageScanner.MaxLineBytes, $"An oversized line caused {allocated} bytes to be allocated.");
            Assert.Equal("first", Assert.Single(pending.Rows).Id);
            Assert.Equal(Utf8.GetByteCount(firstLine), pending.Cursors[file].Offset);
            Assert.Contains("pending a newline", Assert.Single(pending.Warnings));

            UsageClaudeScanResult repeat = _scanner.Scan(root, pending.Cursors);
            Assert.Empty(repeat.Rows);
            Assert.Equal(pending.Cursors[file].Offset, repeat.Cursors[file].Offset);
            Assert.Contains("pending a newline", Assert.Single(repeat.Warnings));

            File.AppendAllText(file, "\n" + ClaudeLine("after", "fixture") + "\n" +
                string.Concat(Enumerable.Repeat("{\n", ClaudeUsageScanner.MaxWarnings * 2)), Utf8);
            UsageClaudeScanResult terminated = _scanner.Scan(root, repeat.Cursors);
            Assert.Equal("after", Assert.Single(terminated.Rows).Id);
            Assert.Equal(new FileInfo(file).Length, terminated.Cursors[file].Offset);
            Assert.Equal(ClaudeUsageScanner.MaxWarnings, terminated.Warnings.Count);
            Assert.Contains("skipped at its newline", terminated.Warnings[0]);
            Assert.Empty(_scanner.Scan(root, terminated.Cursors).Warnings);
        }

        [Fact]
        public async Task BrowserSyncFailsOnExternalLockWithoutCreatingProfile()
        {
            string db = Path.Combine(_temp, "usage.db");
            string profile = Path.Combine(_temp, "trae-browser-profile");
            var service = new TraeSyncService(_store, new TraeCredentialStore());
            using var locked = new FileStream(Path.Combine(_temp, "trae-sync.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            IOException error = await Assert.ThrowsAsync<IOException>(() => service.SyncBrowserAsync(db, automatic: true));
            Assert.Equal(unchecked((int)0x80070020), error.HResult);
            Assert.False(Directory.Exists(profile));
        }

        private static Task LongRunning(Action action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static string ReadSqliteReport(string db) =>
            Assert.IsType<string>(UsageSqliteClient.Query(db, "SELECT payload FROM trae_report WHERE id=1").Single()["payload"]);

        private string MakeWorkbook(string name, Action<ZipArchive> write)
        {
            string path = Path.Combine(_temp, name + ".xlsx");
            using FileStream stream = File.Create(path);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
            write(zip);
            return path;
        }

        private static void WritePart(ZipArchive zip, string name, string xml, int padding = 0, Encoding? encoding = null)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), encoding ?? Utf8);
            writer.Write(xml);
            if (padding == 0)
            {
                return;
            }
            string block = new(' ', 8192);
            while (padding > 0)
            {
                int length = Math.Min(block.Length, padding);
                writer.Write(block.AsSpan(0, length));
                padding -= length;
            }
        }

        private static string RelXml(string target) => $"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="{target}"/>
            </Relationships>
            """;

        private static string ClaudeLine(string id, string model, int write = 10, int read = 2, int output = 7,
            int? shortTtl = null, int? longTtl = null) => JsonSerializer.Serialize(new
            {
                type = "assistant",
                timestamp = "2026-12-13T07:00:00Z",
                message = new
                {
                    id,
                    model,
                    stop_reason = "end_turn",
                    usage = new
                    {
                        input_tokens = 3,
                        output_tokens = output,
                        cache_creation_input_tokens = write,
                        cache_read_input_tokens = read,
                        cache_creation = new { ephemeral_5m_input_tokens = shortTtl, ephemeral_1h_input_tokens = longTtl }
                    }
                }
            });

        private static void CreateLink(string kind, string link, string target)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /u /c mklink {kind} \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.Unicode, // cmd /u uses UTF-16LE for built-in commands.
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.Unicode
            })!;
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit((int)WaitLimit.TotalMilliseconds));
            Assert.True(process.ExitCode == 0, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
        }
    }
}
