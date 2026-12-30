using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Links;
using Workbench.Core.Shell;
using Workbench.Core.Tasks;
using Workbench.Core.Usage.Storage;
using Workbench.Core.Usage.Sync;
using Xunit;

namespace Workbench.Tests.Core.M5
{
    [Trait("Category", "Core")]
    public sealed class MigrationRollbackTests : IDisposable
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly DateTimeOffset DrillNow = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(8));

        private static readonly HashSet<string> AllowedLinkTopKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "version",
            "items"
        };

        private static readonly HashSet<string> AllowedLinkItemKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "id",
            "name",
            "url",
            "group",
            "note",
            "sortOrder",
            "createdAt",
            "updatedAt"
        };

        private readonly string _tempDir;

        public MigrationRollbackTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "wb-m5-rollback-tests-" + Guid.NewGuid().ToString("N"));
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
                // Best-effort cleanup for isolated temp directories.
            }
        }

        [Fact]
        public async Task FullStateWriteThenRollbackDrill_PreservesExtensionsBackupsAndPostWriteSnapshot()
        {
            string seedDir = CreateSubDir("legacy-seed");
            string liveDir = Path.Combine(_tempDir, "live");
            string liveUsageDir = Path.Combine(liveDir, "usage");
            string preBackupDir = Path.Combine(_tempDir, "pre-cutover-backup");
            string postSnapshotDir = Path.Combine(_tempDir, "post-write-snapshot");
            string rollbackCloneDir = Path.Combine(_tempDir, "rollback-clone");

            string statePath = Path.Combine(liveDir, "state.json");
            string linksPath = Path.Combine(liveDir, "links.json");
            string dbPath = Path.Combine(liveUsageDir, "usage.db");
            string traeJsonPath = Path.Combine(liveUsageDir, "trae-usage-latest.json");

            // 1. Seed realistic legacy state.json (NandEta binding, Bake task, shown keys, extensions at all levels).
            const string legacyStateJson = """
                {
                  "schemaVersion": 1,
                  "rootMeta": {
                    "source": "legacy-ps51",
                    "seq": 7
                  },
                  "settings": {
                    "logRoot": "C:\\LabLogs",
                    "logRoots": ["C:\\LabLogs"],
                    "planRoot": "C:\\Plans",
                    "syncMinutes": 15,
                    "lastSessionDir": "C:\\Sessions",
                    "lastJsonDir": "C:\\Plans",
                    "autoArchiveOnDone": false,
                    "notifyPopup": true,
                    "notifyFlash": true,
                    "notifyBalloon": true,
                    "closeToTray": true,
                    "confirmClose": true,
                    "notifyMuted": false,
                    "sessionSources": [{ "name": "S1", "path": "\\\\server\\share" }],
                    "syncSourceStatus": { "S1": { "ok": true } },
                    "settingsExt": "keep-settings-ext"
                  },
                  "tasks": [
                    {
                      "id": "nand-1",
                      "title": "NAND 机台寿命验证",
                      "due": "2026-12-26T10:00:00.0000000+08:00",
                      "kind": "NandEta",
                      "notes": "初始备注",
                      "done": false,
                      "completedAt": null,
                      "archived": false,
                      "archivedAt": null,
                      "created": "2026-12-20T08:00:00.0000000+08:00",
                      "binding": {
                        "etaKind": "exact",
                        "die": "Die0",
                        "planHash": "abc123",
                        "firstSessionPath": "C:\\Sessions\\s1.log",
                        "completionDetectedAt": null,
                        "bindingExt": "keep-binding-ext"
                      },
                      "bake": null,
                      "autoSync": true,
                      "lastAutoUpdate": "2026-12-23T09:00:00.0000000+08:00",
                      "source": "NAND 计算",
                      "status": "InProgress",
                      "priority": 4,
                      "tags": ["实验室", "NAND"],
                      "taskExt": { "owner": "lab-a", "flag": true }
                    },
                    {
                      "id": "bake-1",
                      "title": "HTDR 烘烤样本 S01",
                      "due": "2026-12-24T18:00:00.0000000+08:00",
                      "kind": "Bake",
                      "notes": "烘烤初始",
                      "done": false,
                      "completedAt": null,
                      "archived": false,
                      "archivedAt": null,
                      "created": "2026-12-22T09:00:00.0000000+08:00",
                      "binding": null,
                      "bake": {
                        "mode": "preset",
                        "sample": "S01",
                        "putIn": "2026-12-24T10:00:00.0000000+08:00",
                        "tempC": 125,
                        "minutes": 193,
                        "condition": "HTDR",
                        "ea": 0.7,
                        "bakeExt": "keep-bake-ext"
                      },
                      "autoSync": false,
                      "lastAutoUpdate": null,
                      "source": "Bake 取样",
                      "status": "NotStarted",
                      "priority": 3,
                      "tags": ["烘烤"]
                    },
                    {
                      "id": "manual-del",
                      "title": "待删除旧待办",
                      "due": null,
                      "kind": "Manual",
                      "notes": "演练删除",
                      "done": false,
                      "completedAt": null,
                      "archived": false,
                      "archivedAt": null,
                      "created": "2026-12-21T08:00:00.0000000+08:00",
                      "binding": null,
                      "bake": null,
                      "autoSync": false,
                      "lastAutoUpdate": null,
                      "source": null,
                      "status": "NotStarted",
                      "priority": 1,
                      "tags": ["清理"]
                    }
                  ],
                  "shown": {
                    "nand-1|nand-done|2026-12-23T09:30:00.0000000+08:00": "2026-12-23T09:31:00.0000000+08:00",
                    "bake-1|due|2026-12-24T12:00:00.0000000+08:00": "2026-12-24T12:01:00.0000000+08:00"
                  },
                  "lastSync": "2026-12-23T09:00:00.0000000+08:00",
                  "lastSyncOk": true,
                  "lastUpdated": 5,
                  "syncMessages": ["扫描完成"]
                }
                """;
            File.WriteAllText(Path.Combine(seedDir, "state.json"), legacyStateJson, Utf8NoBom);

            // 2. Seed realistic legacy links.json (v1 writable fields + extension fields).
            const string legacyLinksJson = """
                {
                  "version": 1,
                  "schemaNote": "legacy-links-v1",
                  "legacyTopFlag": { "frozen": true },
                  "items": [
                    {
                      "id": "link-keep-edit",
                      "name": "研发 Wiki",
                      "url": "https://wiki.internal.example/spaces/nand",
                      "group": "工程工具",
                      "note": "旧备注",
                      "sortOrder": 0,
                      "createdAt": "2026-12-10T09:00:00+08:00",
                      "updatedAt": "2026-12-10T09:00:00+08:00",
                      "itemExt": "keep-item-ext",
                      "legacyPin": true
                    },
                    {
                      "id": "link-del",
                      "name": "旧监控",
                      "url": "http://10.0.0.5:3000/old",
                      "group": "工程工具",
                      "note": "待删除书签",
                      "sortOrder": 1,
                      "createdAt": "2026-12-11T09:00:00+08:00",
                      "updatedAt": "2026-12-11T09:00:00+08:00",
                      "delExt": "removed-with-item"
                    }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(seedDir, "links.json"), legacyLinksJson, Utf8NoBom);

            // 3. Exercise the legacy writers before opening anything with the C# stores.
            await RunLegacyPhaseAsync("Seed", seedDir, liveDir);
            var usageStore = new UsageStore();
            string cursorPath = Path.Combine(liveUsageDir, "claude-session.jsonl");
            UsageCursorState seedCursor = Assert.Single(usageStore.GetCursors(dbPath)).Value;
            Assert.Equal("seed-boundary", seedCursor.Boundary);
            Assert.Equal(128, seedCursor.Offset);
            Assert.Equal(2, UsageSqliteClient.Query(dbPath, "SELECT id FROM usage_events").Count);

            usageStore.SaveTraeSnapshot(
                dbPath,
                new TraeQuotaSnapshot
                {
                    CapturedUtc = "2026-12-23T08:00:00Z",
                    Unit = "元",
                    Total = "300",
                    Used = "42.5",
                    PeriodStart = "2026-12-01",
                    PeriodEnd = "2026-12-31",
                    ResetText = "2027-01-01 重置",
                    Source = "manual"
                });

            usageStore.SaveTraeReport(
                dbPath,
                new TraeReportPayload
                {
                    Date = "2026-12-24",
                    Used = 42.5m,
                    Total = 300m,
                    PeriodStart = "2026-12-01",
                    PeriodEnd = "2026-12-31",
                    ResetDate = "2027-01-01",
                    CueTokens = 30,
                    Signature = "seed-trae-sig",
                    SyncSource = "browser",
                    ExportedUtc = "2026-12-24T01:30:00Z",
                    Models = new List<TraeBillingModelItem>
                    {
                        new TraeBillingModelItem { Model = "Claude-4-Sonnet", Used = "42.5" }
                    },
                    Periods = new List<Dictionary<string, string?>>
                    {
                        new Dictionary<string, string?> { ["周期"] = "2026-12", ["超额会话Token消耗"] = "0" }
                    },
                    Limits = new List<Dictionary<string, string?>>
                    {
                        new Dictionary<string, string?> { ["月度限额"] = "300" }
                    },
                    OveragePanel = new Dictionary<string, object?> { ["text"] = "超额用量 0元" },
                    EnterprisePanel = new Dictionary<string, object?> { ["text"] = "企业配额正常" },
                    Rows = new List<TraeReportRow>
                    {
                        new TraeReportRow
                        {
                            TimestampUtc = "2026-12-24T01:15:00Z",
                            Id = "trae-chat-1",
                            Model = "Claude-4-Sonnet",
                            Client = "TRAE IDE",
                            Source = "基础用量",
                            TotalTokens = 100,
                            RequestCount = 3,
                            InputTokens = 90,
                            OutputTokens = 10,
                            CacheReadTokens = 80,
                            CacheWriteTokens = null,
                            OriginalTokens = "201",
                            OriginalInput = "180",
                            OriginalOutput = "21",
                            OriginalRead = "160",
                            OriginalWrite = null
                        },
                        new TraeReportRow
                        {
                            TimestampUtc = "2026-12-24T01:20:00Z",
                            Id = "trae-cue-1",
                            Model = "CUE",
                            Client = "TRAE IDE",
                            Source = "CUE 补全",
                            TotalTokens = 30
                        }
                    }
                },
                skipSnapshot: true);

            // Freeze pre-cutover backup snapshot (must NEVER silently overwrite post-write state).
            CopyDrillSnapshot(liveDir, preBackupDir);
            string preStateSha = ComputeSha256Hex(Path.Combine(preBackupDir, "state.json"));
            string preLinksSha = ComputeSha256Hex(Path.Combine(preBackupDir, "links.json"));
            byte[] preStateBytes = File.ReadAllBytes(Path.Combine(preBackupDir, "state.json"));
            byte[] preLinksBytes = File.ReadAllBytes(Path.Combine(preBackupDir, "links.json"));

            // 4. C# Load -> Add + Edit + Delete -> Save across Tasks & Links.
            var taskStore = new TaskStateStore(liveDir);
            StateLoadResult taskLoad = taskStore.Load();
            Assert.False(taskLoad.RecoveryRequired);
            Assert.False(taskLoad.RecoveredFromBackup);
            Assert.Equal(3, taskLoad.State.Tasks.Count);

            TaskModel nandTask = taskLoad.State.Tasks.Single(t => t.Id == "nand-1");
            nandTask.Title = "NAND 机台寿命验证（已编辑）";
            nandTask.Notes = "切流后更新备注";
            nandTask.ExtensionData!["cutoverAudit"] = JsonSerializer.SerializeToElement(new { revision = 2 });

            TaskModel bakeTask = taskLoad.State.Tasks.Single(t => t.Id == "bake-1");
            bakeTask.Status = TaskStatusNames.Done;
            bakeTask.Done = true;
            bakeTask.Archived = false;
            bakeTask.CompletedAt = "2026-12-24T11:30:00.0000000+08:00";

            Assert.Equal(1, taskLoad.State.Tasks.RemoveAll(t => t.Id == "manual-del"));

            taskLoad.State.Tasks.Add(new TaskModel
            {
                Id = "manual-added",
                Title = "新增迁移验收任务",
                Due = "2026-12-25T16:00:00.0000000+08:00",
                Kind = TaskKind.Manual,
                Notes = "切流后新增",
                Status = TaskStatusNames.NotStarted,
                Done = false,
                Archived = false,
                Priority = 4,
                Tags = new List<string> { "切换演练", "P0" },
                Created = "2026-12-24T11:00:00.0000000+08:00"
            });

            // First Save creates state.backup.json holding the exact pre-cutover state.
            taskStore.Save(taskLoad.State);
            Assert.Equal(preStateBytes, File.ReadAllBytes(taskStore.BackupPath));

            // Subsequent Save with preserveBackup=true keeps pre-cutover backup intact and records recovery copy.
            taskLoad.State.Tasks.Single(t => t.Id == "manual-added").Notes = "切流后新增并二次更新";
            taskStore.Save(taskLoad.State, preserveBackup: true);
            Assert.Equal(preStateBytes, File.ReadAllBytes(taskStore.BackupPath));
            Assert.Single(Directory.GetFiles(liveDir, "state.recovery-*.json"));

            var linkStore = new LinkStore(liveDir);
            List<LinkItem> linkItems = linkStore.Load();
            Assert.False(linkStore.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.None, linkStore.LastLoadErrorKind);
            Assert.Equal(2, linkItems.Count);

            LinkItem editedLink = linkItems.Single(i => i.Id == "link-keep-edit");
            editedLink.Name = "研发 Wiki（已编辑）";
            editedLink.Note = "新备注";
            editedLink.UpdatedAt = "2026-12-24T11:20:00+08:00";

            Assert.Equal(1, linkItems.RemoveAll(i => i.Id == "link-del"));

            linkItems.Add(new LinkItem
            {
                Id = "link-added",
                Name = "切换检查单",
                Url = "https://checklist.internal.example/m5",
                Group = "工程工具",
                Note = "切流后新增",
                SortOrder = 2,
                CreatedAt = "2026-12-24T11:25:00+08:00",
                UpdatedAt = "2026-12-24T11:25:00+08:00"
            });

            linkStore.Save(linkItems);
            Assert.Equal(preLinksBytes, File.ReadAllBytes(linkStore.BackupPath));

            // Simulate an incremental C# scan and cursor advance after cutover.
            seedCursor.Offset = 256;
            seedCursor.Size = 256;
            seedCursor.Boundary = "csharp-boundary";
            usageStore.SaveClaudeScan(
                dbPath,
                new[]
                {
                    new UsageEventRecord
                    {
                        Id = "ev-3",
                        SessionId = "sess-3",
                        TimestampUtc = "2026-12-22T03:00:00Z",
                        Model = "claude-sonnet-4",
                        InputTokens = 50,
                        OutputTokens = 10,
                        CacheWriteTokens = 0,
                        CacheReadTokens = 40,
                        CacheWrite1hTokens = 0,
                        StopReason = "end_turn",
                        CacheBreakdownKnown = true,
                        IsFinal = true
                    }
                },
                new Dictionary<string, UsageCursorState> { [cursorPath] = seedCursor });

            // 5. Capture post-write snapshot before validating formats and rollback reload.
            CopyDrillSnapshot(liveDir, postSnapshotDir);

            // Verify UTF-8 no BOM, valid JSON/schema, backup preservation, and extension field retention.
            using (JsonDocument stateDoc = AssertUtf8NoBomAndValidJson(statePath))
            {
                JsonElement root = stateDoc.RootElement;
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("legacy-ps51", root.GetProperty("rootMeta").GetProperty("source").GetString());
                Assert.Equal(7, root.GetProperty("rootMeta").GetProperty("seq").GetInt32());
                Assert.Equal("keep-settings-ext", root.GetProperty("settings").GetProperty("settingsExt").GetString());
                Assert.True(root.GetProperty("shown").TryGetProperty("nand-1|nand-done|2026-12-23T09:30:00.0000000+08:00", out _));
                Assert.True(root.GetProperty("shown").TryGetProperty("bake-1|due|2026-12-24T12:00:00.0000000+08:00", out _));

                JsonElement[] tasks = root.GetProperty("tasks").EnumerateArray().ToArray();
                Assert.Equal(3, tasks.Length);
                Assert.DoesNotContain(tasks, t => t.GetProperty("id").GetString() == "manual-del");

                JsonElement savedNand = tasks.Single(t => t.GetProperty("id").GetString() == "nand-1");
                Assert.Equal("NAND 机台寿命验证（已编辑）", savedNand.GetProperty("title").GetString());
                Assert.Equal("切流后更新备注", savedNand.GetProperty("notes").GetString());
                Assert.Equal("lab-a", savedNand.GetProperty("taskExt").GetProperty("owner").GetString());
                Assert.Equal("keep-binding-ext", savedNand.GetProperty("binding").GetProperty("bindingExt").GetString());

                JsonElement savedBake = tasks.Single(t => t.GetProperty("id").GetString() == "bake-1");
                Assert.Equal(TaskStatusNames.Done, savedBake.GetProperty("status").GetString());
                Assert.True(savedBake.GetProperty("done").GetBoolean());
                Assert.Equal("keep-bake-ext", savedBake.GetProperty("bake").GetProperty("bakeExt").GetString());

                JsonElement savedAdded = tasks.Single(t => t.GetProperty("id").GetString() == "manual-added");
                Assert.Equal("切流后新增并二次更新", savedAdded.GetProperty("notes").GetString());
            }

            using (JsonDocument linksDoc = AssertUtf8NoBomAndValidJson(linksPath))
            {
                JsonElement root = linksDoc.RootElement;
                Assert.Equal(1, root.GetProperty("version").GetInt32());
                Assert.Equal("legacy-links-v1", root.GetProperty("schemaNote").GetString());
                Assert.True(root.GetProperty("legacyTopFlag").GetProperty("frozen").GetBoolean());
                foreach (JsonProperty prop in root.EnumerateObject())
                {
                    Assert.True(
                        AllowedLinkTopKeys.Contains(prop.Name) || prop.Name is "schemaNote" or "legacyTopFlag",
                        "Unexpected top-level links.json field: " + prop.Name);
                }

                JsonElement[] items = root.GetProperty("items").EnumerateArray().ToArray();
                Assert.Equal(2, items.Length);
                Assert.DoesNotContain(items, i => i.GetProperty("id").GetString() == "link-del");

                JsonElement savedEdited = items.Single(i => i.GetProperty("id").GetString() == "link-keep-edit");
                Assert.Equal("研发 Wiki（已编辑）", savedEdited.GetProperty("name").GetString());
                Assert.Equal("新备注", savedEdited.GetProperty("note").GetString());
                Assert.Equal("keep-item-ext", savedEdited.GetProperty("itemExt").GetString());
                Assert.True(savedEdited.GetProperty("legacyPin").GetBoolean());
                foreach (JsonProperty prop in savedEdited.EnumerateObject())
                {
                    Assert.True(
                        AllowedLinkItemKeys.Contains(prop.Name) || prop.Name is "itemExt" or "legacyPin",
                        "Unexpected item field in links.json: " + prop.Name);
                }

                JsonElement savedAddedLink = items.Single(i => i.GetProperty("id").GetString() == "link-added");
                Assert.Equal("切换检查单", savedAddedLink.GetProperty("name").GetString());
                foreach (JsonProperty prop in savedAddedLink.EnumerateObject())
                {
                    Assert.True(AllowedLinkItemKeys.Contains(prop.Name), "Unexpected added item field: " + prop.Name);
                }
            }

            using (JsonDocument traeDoc = AssertUtf8NoBomAndValidJson(traeJsonPath))
            {
                Assert.Equal("seed-trae-sig", traeDoc.RootElement.GetProperty("signature").GetString());
                Assert.Equal(2, traeDoc.RootElement.GetProperty("rows").GetArrayLength());
            }

            // 6. Verify §6 rollback from POST-WRITE snapshot never reverts to pre-cutover backup.
            CopyDrillSnapshot(postSnapshotDir, rollbackCloneDir);
            string rollbackStatePath = Path.Combine(rollbackCloneDir, "state.json");
            string rollbackLinksPath = Path.Combine(rollbackCloneDir, "links.json");
            string rollbackDbPath = Path.Combine(rollbackCloneDir, "usage", "usage.db");

            Assert.NotEqual(preStateSha, ComputeSha256Hex(rollbackStatePath));
            Assert.NotEqual(preLinksSha, ComputeSha256Hex(rollbackLinksPath));
            Assert.Equal(ComputeSha256Hex(statePath), ComputeSha256Hex(rollbackStatePath));
            Assert.Equal(ComputeSha256Hex(linksPath), ComputeSha256Hex(rollbackLinksPath));

            var rollbackTaskStore = new TaskStateStore(rollbackCloneDir);
            StateLoadResult rbTasks = rollbackTaskStore.Load();
            Assert.False(rbTasks.RecoveryRequired);
            Assert.False(rbTasks.RecoveredFromBackup);
            Assert.Equal(3, rbTasks.State.Tasks.Count);
            Assert.Contains(rbTasks.State.Tasks, t => t.Id == "manual-added");
            Assert.DoesNotContain(rbTasks.State.Tasks, t => t.Id == "manual-del");
            Assert.Equal("NAND 机台寿命验证（已编辑）", rbTasks.State.Tasks.Single(t => t.Id == "nand-1").Title);
            Assert.Equal(TaskStatusNames.Done, rbTasks.State.Tasks.Single(t => t.Id == "bake-1").Status);
            Assert.Equal(preStateBytes, File.ReadAllBytes(rollbackTaskStore.BackupPath));

            var rollbackLinkStore = new LinkStore(rollbackCloneDir);
            List<LinkItem> rbLinks = rollbackLinkStore.Load();
            Assert.False(rollbackLinkStore.RecoveryRequired);
            Assert.False(rollbackLinkStore.RecoveredFromBackup);
            Assert.Equal(2, rbLinks.Count);
            Assert.Contains(rbLinks, i => i.Id == "link-added");
            Assert.DoesNotContain(rbLinks, i => i.Id == "link-del");
            Assert.Equal("研发 Wiki（已编辑）", rbLinks.Single(i => i.Id == "link-keep-edit").Name);
            Assert.Equal(preLinksBytes, File.ReadAllBytes(rollbackLinkStore.BackupPath));

            var rollbackUsageStore = new UsageStore();
            Assert.Single(UsageSqliteClient.Query(
                rollbackDbPath,
                "SELECT name FROM sqlite_master WHERE type='table' AND name='usage_schema_v1'"));

            UsageViewData claudeView = rollbackUsageStore.GetClaudeView(
                rollbackDbPath,
                new UsageQueryRequest { Range = UsageRangeNames.Days30, Page = 1, PageSize = 20 },
                DrillNow);
            Assert.Equal(3, claudeView.Summary.RequestCount);
            Assert.Equal(550, claudeView.Summary.TotalTokens);
            Assert.Equal(2, claudeView.ModelOptions.Count);

            TraeQuotaSnapshot? latestSnap = rollbackUsageStore.GetLatestTraeSnapshot(rollbackDbPath);
            Assert.NotNull(latestSnap);
            Assert.Equal("300", latestSnap!.Total);
            Assert.Equal("42.5", latestSnap.Used);
            Assert.Equal("manual", latestSnap.Source);

            UsageViewData traeView = rollbackUsageStore.GetTraeView(
                rollbackDbPath,
                new UsageQueryRequest { Range = UsageRangeNames.Days30, Page = 1, PageSize = 20 },
                DrillNow);
            Assert.Equal(231, traeView.Summary.TotalTokens);
            Assert.Equal(115.5m, traeView.Summary.BillableTokens);
            Assert.Equal(2, traeView.TotalRows);

            // 7. Roll back to the actual legacy writers, editing only the post-write clone.
            string[] backedUpFiles = { "state.json", "links.json", "usage/usage.db", "usage/trae-usage-latest.json" };
            var backupHashes = backedUpFiles.ToDictionary(
                name => name, name => ComputeSha256Hex(Path.Combine(preBackupDir, name)));
            var postWriteHashes = backedUpFiles.ToDictionary(
                name => name, name => ComputeSha256Hex(Path.Combine(postSnapshotDir, name)));
            string originalRecovery = Assert.Single(Directory.GetFiles(rollbackCloneDir, "state.recovery-*.json"));
            string recoveryHash = ComputeSha256Hex(originalRecovery);
            await RunLegacyPhaseAsync("WriteBack", rollbackCloneDir);

            var reopenedTaskStore = new TaskStateStore(rollbackCloneDir);
            StateLoadResult reopenedTasks = reopenedTaskStore.Load();
            Assert.False(reopenedTasks.RecoveryRequired);
            Assert.False(reopenedTasks.RecoveredFromBackup);
            Assert.Equal(new[] { "bake-1", "manual-added", "nand-1" }, reopenedTasks.State.Tasks.Select(t => t.Id).OrderBy(id => id));
            TaskModel reopenedNand = reopenedTasks.State.Tasks.Single(t => t.Id == "nand-1");
            Assert.Equal("NAND 机台寿命验证（已编辑）", reopenedNand.Title);
            Assert.Equal("legacy write-back task note", reopenedNand.Notes);
            Assert.Equal("lab-a", reopenedNand.ExtensionData!["taskExt"].GetProperty("owner").GetString());
            Assert.True(reopenedNand.ExtensionData["taskExt"].GetProperty("flag").GetBoolean());
            Assert.Equal(2, reopenedNand.ExtensionData["cutoverAudit"].GetProperty("revision").GetInt32());
            Assert.Equal("keep-binding-ext", reopenedNand.Binding!.ExtensionData!["bindingExt"].GetString());
            Assert.Equal("keep-bake-ext", reopenedTasks.State.Tasks.Single(t => t.Id == "bake-1").Bake!.ExtensionData!["bakeExt"].GetString());
            Assert.Equal("legacy-ps51", reopenedTasks.State.ExtensionData!["rootMeta"].GetProperty("source").GetString());
            Assert.Equal("keep-settings-ext", reopenedTasks.State.Settings.ExtensionData!["settingsExt"].GetString());
            using (AssertUtf8NoBomAndValidJson(rollbackStatePath)) { }
            Assert.Equal(preStateBytes, File.ReadAllBytes(reopenedTaskStore.BackupPath));
            Assert.Equal(recoveryHash, ComputeSha256Hex(originalRecovery));

            var reopenedLinkStore = new LinkStore(rollbackCloneDir);
            var reopenedLinks = reopenedLinkStore.Load();
            Assert.False(reopenedLinkStore.RecoveryRequired);
            Assert.False(reopenedLinkStore.RecoveredFromBackup);
            Assert.Equal(new[] { "link-added", "link-keep-edit" }, reopenedLinks.Select(i => i.Id).OrderBy(id => id));
            LinkItem reopenedLink = reopenedLinks.Single(i => i.Id == "link-keep-edit");
            Assert.Equal("研发 Wiki（已编辑）", reopenedLink.Name);
            Assert.Equal("legacy write-back link note", reopenedLink.Note);
            using (JsonDocument linksDoc = AssertUtf8NoBomAndValidJson(rollbackLinksPath))
            {
                JsonElement root = linksDoc.RootElement;
                Assert.Equal("legacy-links-v1", root.GetProperty("schemaNote").GetString());
                Assert.True(root.GetProperty("legacyTopFlag").GetProperty("frozen").GetBoolean());
                JsonElement item = root.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == reopenedLink.Id);
                Assert.Equal("keep-item-ext", item.GetProperty("itemExt").GetString());
                Assert.True(item.GetProperty("legacyPin").GetBoolean());
            }
            // Legacy LinkStore rotates its local backup normally. The frozen backup stays outside the write-back clone.
            Assert.Equal(postWriteHashes["links.json"], ComputeSha256Hex(reopenedLinkStore.BackupPath));
            Assert.Equal(preLinksBytes, File.ReadAllBytes(Path.Combine(postSnapshotDir, "links.backup.json")));
            Assert.Equal(preStateBytes, File.ReadAllBytes(Path.Combine(postSnapshotDir, "state.backup.json")));
            foreach (string name in backedUpFiles)
            {
                Assert.Equal(backupHashes[name], ComputeSha256Hex(Path.Combine(preBackupDir, name)));
                Assert.Equal(postWriteHashes[name], ComputeSha256Hex(Path.Combine(postSnapshotDir, name)));
            }
            Assert.Equal(postWriteHashes["usage/trae-usage-latest.json"], ComputeSha256Hex(Path.Combine(rollbackCloneDir, "usage", "trae-usage-latest.json")));

            var reopenedUsage = new UsageStore();
            UsageViewData reopenedUsageView = reopenedUsage.GetClaudeView(
                rollbackDbPath, new UsageQueryRequest { Range = UsageRangeNames.Days30, Page = 1, PageSize = 20 }, DrillNow);
            Assert.Equal(4, reopenedUsageView.Summary.RequestCount);
            Assert.Equal(657, reopenedUsageView.Summary.TotalTokens);
            var events = UsageSqliteClient.Query(rollbackDbPath, "SELECT id, output_tokens FROM usage_events ORDER BY id");
            Assert.Equal(new[] { "ev-1", "ev-2", "ev-3", "ev-legacy" }, events.Select(row => (string)row["id"]!));
            Assert.Equal(new long[] { 30, 50, 10, 2 }, events.Select(row => Convert.ToInt64(row["output_tokens"], CultureInfo.InvariantCulture)));
            var reopenedCursor = Assert.Single(reopenedUsage.GetCursors(rollbackDbPath));
            Assert.Equal(cursorPath, reopenedCursor.Key);
            Assert.Equal(3, reopenedCursor.Value.CanonicalVersion);
            Assert.Equal(384, reopenedCursor.Value.Offset);
            Assert.Equal(384, reopenedCursor.Value.Size);
            Assert.Equal("legacy-writeback-boundary", reopenedCursor.Value.Boundary);
            Assert.Equal("seed-trae-sig", reopenedUsage.GetTraeReport(rollbackDbPath)!.Signature);

            // Optional interop export used exclusively by tools/verify-cutover-rollback.ps1 inside %TEMP%.
            string? exportDir = Environment.GetEnvironmentVariable("WB_M5_EXPORT_DIR");
            if (!string.IsNullOrWhiteSpace(exportDir))
            {
                string fullExport = Path.GetFullPath(exportDir);
                CopyDrillSnapshot(postSnapshotDir, fullExport);
                string manifestJson = JsonSerializer.Serialize(new
                {
                    nowUtc = DrillNow.ToString("o", CultureInfo.InvariantCulture),
                    claudeRequestCount = claudeView.Summary.RequestCount,
                    claudeTotalTokens = claudeView.Summary.TotalTokens,
                    claudeModelCount = claudeView.ModelOptions.Count,
                    traeTotalTokens = traeView.Summary.TotalTokens,
                    traeBillableTokens = traeView.Summary.BillableTokens,
                    traeRowCount = traeView.TotalRows,
                    traeSnapshotTotal = latestSnap.Total,
                    traeSnapshotUsed = latestSnap.Used,
                    traeSnapshotSource = latestSnap.Source,
                    traeSnapshotPeriodStart = latestSnap.PeriodStart,
                    traeSnapshotPeriodEnd = latestSnap.PeriodEnd,
                    stateTaskCount = rbTasks.State.Tasks.Count,
                    linkItemCount = rbLinks.Count
                }, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(Path.Combine(fullExport, "interop-manifest.json"), manifestJson, Utf8NoBom);
            }
        }

        [Fact]
        public void TraeReportCrashConsistencyDrill_ReadsCommittedSqliteWithoutDuplicateSnapshots()
        {
            string usageDir = CreateSubDir("crash-usage");
            string dbPath = Path.Combine(usageDir, "usage.db");
            string jsonPath = Path.Combine(usageDir, "trae-usage-latest.json");
            var store = new UsageStore();

            // Seed baseline report + snapshot #1.
            store.SaveTraeReport(
                dbPath,
                new TraeReportPayload
                {
                    Date = "2026-12-24",
                    Used = 10m,
                    Total = 100m,
                    PeriodStart = "2026-12-01",
                    PeriodEnd = "2026-12-31",
                    ResetDate = "2027-01-01",
                    Signature = "sig-baseline",
                    SyncSource = "browser",
                    Rows = new List<TraeReportRow>
                    {
                        new TraeReportRow
                        {
                            TimestampUtc = "2026-12-24T01:00:00Z",
                            Id = "row-1",
                            Model = "m1",
                            TotalTokens = 50
                        }
                    }
                },
                skipSnapshot: false);

            Assert.Equal(1L, CountTraeSnapshots(dbPath));
            using (AssertUtf8NoBomAndValidJson(jsonPath)) { }

            // 1. Block JSON replace via UsageStore internal hook after SQLite commit.
            string? capturedTmpPath = null;
            store.BeforeReportReplaceHook = (tmp, _) =>
            {
                capturedTmpPath = tmp;
                throw new IOException("simulated blocked replace after SQLite commit");
            };

            try
            {
                Assert.Throws<IOException>(() => store.SaveTraeReport(
                    dbPath,
                    new TraeReportPayload
                    {
                        Date = "2026-12-24",
                        Used = 25m,
                        Total = 100m,
                        PeriodStart = "2026-12-01",
                        PeriodEnd = "2026-12-31",
                        ResetDate = "2027-01-01",
                        Signature = "sig-committed-only",
                        SyncSource = "browser",
                        Rows = new List<TraeReportRow>
                        {
                            new TraeReportRow
                            {
                                TimestampUtc = "2026-12-24T02:00:00Z",
                                Id = "row-2",
                                Model = "m2",
                                TotalTokens = 120
                            },
                            new TraeReportRow
                            {
                                TimestampUtc = "2026-12-24T02:10:00Z",
                                Id = "row-3",
                                Model = "m2",
                                TotalTokens = 80
                            }
                        }
                    },
                    skipSnapshot: false));
            }
            finally
            {
                store.BeforeReportReplaceHook = null;
            }

            Assert.NotNull(capturedTmpPath);
            Assert.False(File.Exists(capturedTmpPath!));
            Assert.Equal(2L, CountTraeSnapshots(dbPath));
            Assert.Contains("sig-baseline", File.ReadAllText(jsonPath, Utf8NoBom), StringComparison.Ordinal);
            AssertCommittedReportReadable(store, dbPath, expectedSignature: "sig-committed-only", expectedUsed: 25m, expectedRows: 2, expectedTokens: 200);

            // 2. Delete trae-usage-latest.json (missing JSON scenario).
            File.Delete(jsonPath);
            Assert.False(File.Exists(jsonPath));
            AssertCommittedReportReadable(store, dbPath, expectedSignature: "sig-committed-only", expectedUsed: 25m, expectedRows: 2, expectedTokens: 200);

            // 3. Corrupt trae-usage-latest.json (truncated/invalid JSON scenario).
            File.WriteAllText(jsonPath, "{ corrupt-json-not-closed", Utf8NoBom);
            AssertCommittedReportReadable(store, dbPath, expectedSignature: "sig-committed-only", expectedUsed: 25m, expectedRows: 2, expectedTokens: 200);

            // 4. Re-run API-style skipSnapshot=true save: must NOT duplicate trae_snapshots and restores valid JSON.
            TraeReportPayload latest = store.GetTraeReport(dbPath)!;
            store.SaveTraeReport(
                dbPath,
                new TraeReportPayload
                {
                    Date = latest.Date,
                    Used = latest.Used,
                    Total = latest.Total,
                    PeriodStart = latest.PeriodStart,
                    PeriodEnd = latest.PeriodEnd,
                    ResetDate = latest.ResetDate,
                    Signature = "sig-api-recovered",
                    SyncSource = "api",
                    SkipSnapshot = true,
                    Rows = latest.Rows
                },
                skipSnapshot: true);

            Assert.Equal(2L, CountTraeSnapshots(dbPath));
            using (JsonDocument recoveredDoc = AssertUtf8NoBomAndValidJson(jsonPath))
            {
                Assert.Equal("sig-api-recovered", recoveredDoc.RootElement.GetProperty("signature").GetString());
                Assert.Equal("api", recoveredDoc.RootElement.GetProperty("syncSource").GetString());
                Assert.Equal(2, recoveredDoc.RootElement.GetProperty("rows").GetArrayLength());
            }

            AssertCommittedReportReadable(store, dbPath, expectedSignature: "sig-api-recovered", expectedUsed: 25m, expectedRows: 2, expectedTokens: 200);
        }

        [Fact]
        public async Task CrossProcessTraeSyncLockDrill_ExcludesSyncUntilChildReleases()
        {
            string usageDir = CreateSubDir("usage");
            string dbPath = Path.Combine(usageDir, "usage.db");
            string jsonPath = Path.Combine(usageDir, "trae-usage-latest.json");
            string lockPath = Path.Combine(usageDir, "trae-sync.lock");

            var store = new UsageStore();
            var credStore = new TraeCredentialStore();

            store.SaveTraeSnapshot(
                dbPath,
                new TraeQuotaSnapshot
                {
                    CapturedUtc = "2026-12-23T00:00:00Z",
                    Unit = "元",
                    Total = "300",
                    Used = "42.5",
                    PeriodStart = "2026-12-01",
                    PeriodEnd = "2026-12-31",
                    ResetText = "2027-01-01 重置",
                    Source = "manual"
                });

            store.SaveTraeReport(
                dbPath,
                new TraeReportPayload
                {
                    Date = "2026-12-24",
                    Used = 42.5m,
                    Total = 300m,
                    PeriodStart = "2026-12-01",
                    PeriodEnd = "2026-12-31",
                    ResetDate = "2027-01-01",
                    Signature = "before-lock-sig",
                    SyncSource = "browser",
                    Models = new List<TraeBillingModelItem> { new TraeBillingModelItem { Model = "M1", Used = "42.5" } },
                    OveragePanel = new Dictionary<string, object?> { ["text"] = "keep-overage" },
                    EnterprisePanel = new Dictionary<string, object?> { ["text"] = "keep-enterprise" },
                    Rows = new List<TraeReportRow>
                    {
                        new TraeReportRow
                        {
                            TimestampUtc = "2026-12-24T01:00:00Z",
                            Id = "seed-row",
                            Model = "M1",
                            TotalTokens = 77
                        }
                    }
                },
                skipSnapshot: true);

            credStore.SaveCredentials(dbPath, "drill@corp.invalid", "SyntheticPw#123");

            string dbShaBefore = ComputeSha256Hex(dbPath);
            string jsonShaBefore = ComputeSha256Hex(jsonPath);
            long snapCountBefore = CountTraeSnapshots(dbPath);

            int httpCallCount = 0;
            long reqTs = DrillNow.AddHours(-1).ToUnixTimeSeconds();
            using var handler = new FakeHttpMessageHandler(async (req, ct) =>
            {
                Interlocked.Increment(ref httpCallCount);
                _ = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : string.Empty;

                if (req.RequestUri!.AbsolutePath.EndsWith("/account/login", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"code":0,"message":"ok"}""", Utf8NoBom, "application/json")
                    };
                }

                if (req.RequestUri.AbsolutePath.EndsWith("/get_user_token_usage_detail", StringComparison.Ordinal))
                {
                    var items = new object[]
                    {
                        new
                        {
                            request_time = reqTs,
                            session_id = "sid-after-unlock",
                            scene = "chat",
                            app = "TRAE IDE",
                            display_name = "Claude-4-Sonnet",
                            billing_source = "基础用量",
                            tokens_usage = 180,
                            discounted_tokens_usage = 90,
                            input_tokens = 150,
                            output_tokens = 30,
                            cache_input_tokens = 100,
                            cache_storage_tokens = "-",
                            model_call_count = 2
                        },
                        new
                        {
                            request_time = reqTs,
                            session_id = "sid-cue-after-unlock",
                            scene = "cue",
                            app = "TRAE IDE",
                            display_name = "CUE-Model",
                            tokens_usage = 40
                        }
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { code = 0, items }), Utf8NoBom, "application/json")
                    };
                }

                throw new InvalidOperationException("Unexpected HTTP URL: " + req.RequestUri);
            });

            var sync = new TraeSyncService(store, credStore, handler);

            const string childScript =
                "[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false); " +
                "$fs = [IO.File]::Open($env:WB_LOCK_PATH, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None); " +
                "try { [Console]::Out.WriteLine('LOCK_HELD'); [Console]::Out.Flush(); $null = [Console]::In.ReadLine() } " +
                "finally { $fs.Dispose(); [Console]::Out.WriteLine('LOCK_RELEASED'); [Console]::Out.Flush() }";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"" + childScript + "\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = StrictUtf8,
                StandardErrorEncoding = StrictUtf8,
                CreateNoWindow = true
            };
            psi.Environment["WB_LOCK_PATH"] = lockPath;

            using var child = new Process { StartInfo = psi };
            Assert.True(child.Start(), "Failed to start child PowerShell process for trae-sync.lock drill.");

            bool released = false;
            try
            {
                using var readyCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                string? readyLine = await child.StandardOutput.ReadLineAsync(readyCts.Token);
                Assert.Equal("LOCK_HELD", readyLine);

                // While the child process holds trae-sync.lock exclusively, SyncApiAsync must fail cleanly with IOException.
                await Assert.ThrowsAsync<IOException>(() => sync.SyncApiAsync(dbPath, automatic: false, now: DrillNow));
                Assert.Equal(0, Volatile.Read(ref httpCallCount));
                Assert.Equal(dbShaBefore, ComputeSha256Hex(dbPath));
                Assert.Equal(jsonShaBefore, ComputeSha256Hex(jsonPath));
                Assert.Equal(snapCountBefore, CountTraeSnapshots(dbPath));
                Assert.Equal("before-lock-sig", store.GetTraeReport(dbPath)!.Signature);

                // Release lock cleanly and wait for child process exit.
                await child.StandardInput.WriteLineAsync("release");
                await child.StandardInput.FlushAsync();
                child.StandardInput.Close();

                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await child.WaitForExitAsync(exitCts.Token);
                released = true;

                string? releaseLine = await child.StandardOutput.ReadLineAsync(exitCts.Token);
                string stderr = await child.StandardError.ReadToEndAsync(exitCts.Token);
                Assert.Equal(0, child.ExitCode);
                Assert.Equal("LOCK_RELEASED", releaseLine);
                Assert.True(string.IsNullOrWhiteSpace(stderr), "Unexpected child stderr: " + stderr);
            }
            finally
            {
                if (!released)
                {
                    try
                    {
                        if (!child.HasExited)
                        {
                            child.Kill(entireProcessTree: true);
                            child.WaitForExit(5000);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup of child lock holder.
                    }
                }
            }

            // Immediately after lock release, SyncApiAsync must succeed and preserve existing quota metadata/snapshots.
            TraeSyncResult syncResult = await sync.SyncApiAsync(dbPath, automatic: false, now: DrillNow);
            Assert.False(syncResult.NeedsLogin);
            Assert.True(syncResult.Downloaded);
            Assert.Equal("api", syncResult.SyncMode);
            Assert.Equal(2, syncResult.RowCount);
            Assert.Equal(220, syncResult.TotalTokens);
            Assert.Equal(110m, syncResult.BillableTokens);
            Assert.Equal(2, syncResult.Calls);
            Assert.Equal(2, Volatile.Read(ref httpCallCount));

            Assert.Equal(snapCountBefore, CountTraeSnapshots(dbPath));
            TraeQuotaSnapshot? snapAfter = store.GetLatestTraeSnapshot(dbPath);
            Assert.NotNull(snapAfter);
            Assert.Equal("manual", snapAfter!.Source);
            Assert.Equal("42.5", snapAfter.Used);

            TraeReportPayload? reportAfter = store.GetTraeReport(dbPath);
            Assert.NotNull(reportAfter);
            Assert.Equal("api", reportAfter!.SyncSource);
            Assert.Equal(2, reportAfter.Rows.Count);
            Assert.Equal("keep-overage", reportAfter.OveragePanel?["text"]);
            Assert.Equal("keep-enterprise", reportAfter.EnterprisePanel?["text"]);
            Assert.Single(reportAfter.Models);

            using (JsonDocument jsonAfter = AssertUtf8NoBomAndValidJson(jsonPath))
            {
                Assert.Equal("api", jsonAfter.RootElement.GetProperty("syncSource").GetString());
                Assert.Equal(2, jsonAfter.RootElement.GetProperty("rows").GetArrayLength());
            }

            Assert.NotEqual(jsonShaBefore, ComputeSha256Hex(jsonPath));
        }

        private string CreateSubDir(string relativePath)
        {
            string full = Path.Combine(_tempDir, relativePath);
            Directory.CreateDirectory(full);
            return full;
        }

        private static void AssertCommittedReportReadable(
            UsageStore store,
            string dbPath,
            string expectedSignature,
            decimal expectedUsed,
            int expectedRows,
            long expectedTokens)
        {
            TraeReportPayload? report = store.GetTraeReport(dbPath);
            Assert.NotNull(report);
            Assert.Equal(expectedSignature, report!.Signature);
            Assert.Equal(expectedUsed, report.Used);
            Assert.Equal(expectedRows, report.Rows.Count);

            UsageViewData view = store.GetTraeView(
                dbPath,
                new UsageQueryRequest { Range = UsageRangeNames.Days30, Page = 1, PageSize = 20 },
                DrillNow);
            Assert.Equal(expectedRows, view.TotalRows);
            Assert.Equal(expectedTokens, view.Summary.TotalTokens);

            TraeQuotaSnapshot? snapshot = store.GetLatestTraeSnapshot(dbPath);
            Assert.NotNull(snapshot);
            Assert.Equal(expectedUsed.ToString(CultureInfo.InvariantCulture), snapshot!.Used);
        }

        private static long CountTraeSnapshots(string dbPath)
        {
            return Convert.ToInt64(
                UsageSqliteClient.Query(dbPath, "SELECT COUNT(*) AS cnt FROM trae_snapshots")[0]["cnt"],
                CultureInfo.InvariantCulture);
        }

        private static JsonDocument AssertUtf8NoBomAndValidJson(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            Assert.False(
                bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "Expected UTF-8 without BOM: " + path);
            string text = StrictUtf8.GetString(bytes);
            return JsonDocument.Parse(text);
        }

        private static string ComputeSha256Hex(string path)
        {
            using var stream = File.OpenRead(path);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash);
        }

        private static void CopyDrillSnapshot(string sourceDir, string targetDir)
        {
            Assert.True(SafeStateCopier.Copy(sourceDir, targetDir, includeBackups: true).VerifiedClean);
            SafeStateCopier.BackupUsageDatabase(sourceDir, targetDir);
            // Preserve the recovery copy known to be created by this fixture; generic copies omit it.
            foreach (string recovery in Directory.GetFiles(sourceDir, "state.recovery-*.json"))
            {
                File.Copy(recovery, Path.Combine(targetDir, Path.GetFileName(recovery)));
            }
        }

        private static async Task RunLegacyPhaseAsync(string phase, string fixtureDir, string? seedDestination = null)
        {
            DirectoryInfo? repo = new DirectoryInfo(AppContext.BaseDirectory);
            while (repo != null && !File.Exists(Path.Combine(repo.FullName, "PersonalWorkbench.sln")))
            {
                repo = repo.Parent;
            }
            Assert.NotNull(repo);
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = StrictUtf8,
                StandardErrorEncoding = StrictUtf8,
                CreateNoWindow = true
            };
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(repo!.FullName, "tools", "verify-cutover-rollback.ps1"), "-LegacyPhase", phase, "-FixtureDir", fixtureDir })
            {
                psi.ArgumentList.Add(argument);
            }
            if (seedDestination != null)
            {
                psi.ArgumentList.Add("-SeedDestination");
                psi.ArgumentList.Add(seedDestination);
            }

            using Process child = Process.Start(psi)!;
            child.StandardInput.Close();
            Task<string> stdout = child.StandardOutput.ReadToEndAsync();
            Task<string> stderr = child.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await child.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
            }
            string output = await stdout;
            string errors = await stderr;
            Assert.True(child.ExitCode == 0, $"Legacy phase {phase} exited {child.ExitCode}: {output}{Environment.NewLine}{errors}");
            Assert.Contains($"LEGACY_{phase.ToUpperInvariant()}_OK", output, StringComparison.Ordinal);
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
    }
}
