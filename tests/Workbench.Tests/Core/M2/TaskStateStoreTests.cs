using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Workbench.Core.Contracts;
using Workbench.Core.Tasks;
using Xunit;

namespace Workbench.Tests.Core.M2
{
    [Trait("Category", "Core")]
    public sealed class TaskStateStoreTests : IDisposable
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly UTF8Encoding Utf8WithBom = new UTF8Encoding(true);

        private readonly string _runDir;

        public TaskStateStoreTests()
        {
            _runDir = Path.Combine(Path.GetTempPath(), "wb-m2-store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_runDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_runDir))
            {
                try { Directory.Delete(_runDir, recursive: true); } catch { }
            }
        }

        private string SubDir(string name)
        {
            string dir = Path.Combine(_runDir, name);
            Directory.CreateDirectory(dir);
            return dir;
        }

        [Fact]
        public void Save_BackupVerificationFailureMarksOnlyTheAlreadyCommittedWrite()
        {
            string dir = SubDir("post-commit");
            var store = new TaskStateStore(dir);
            store.Save(new WorkbenchStateModel());
            File.WriteAllText(store.BackupPath, "{", Utf8NoBom);
            var state = store.Load().State;
            state.Tasks.Add(new TaskModel { Id = "saved", Title = "已写入的待办" });

            // Preserve a damaged backup to exercise the check after the primary replacement.
            var committed = Assert.Throws<InvalidOperationException>(() => store.Save(state, preserveBackup: true));
            Assert.True(TaskStateStore.WasPrimaryWritten(committed));
            Assert.True(store.RecoveryRequired);
            state.Tasks.Clear();
            var refused = Assert.Throws<InvalidOperationException>(() => store.Save(state));
            Assert.False(TaskStateStore.WasPrimaryWritten(refused));
            Assert.Equal("saved", Assert.Single(new TaskStateStore(dir).Load().State.Tasks).Id);
        }

        [Fact]
        public void Load_WhenMissingBothFiles_ReturnsEmptyFreshStateWithoutRecoveryRequired()
        {
            var store = new TaskStateStore(SubDir("missing"));
            StateLoadResult result = store.Load();

            Assert.False(result.RecoveryRequired);
            Assert.False(result.RecoveredFromBackup);
            Assert.Equal(string.Empty, result.RecoveryNotice);
            Assert.Null(result.SourcePath);
            Assert.Equal(1, result.State.SchemaVersion);
            Assert.Empty(result.State.Tasks);
            Assert.Equal(30, result.State.Settings.SyncMinutes);
            Assert.True(result.State.Settings.NotifyPopup);
            Assert.True(result.State.Settings.CloseToTray);
            Assert.True(result.State.Settings.ConfirmClose);
            Assert.False(result.State.Settings.AutoArchiveOnDone);
        }

        [Fact]
        public void Load_NormalizesLegacyDefaultsAndMigrations()
        {
            string dir = SubDir("defaults");
            string json = """
                {
                  "schemaVersion": 1,
                  "settings": {
                    "logRoot": "  \"D:\\logs\\sub\\\"  ",
                    "logRoots": ["  C:\\ ", "c:\\", "E:\\work\\a\\", "\"e:\\WORK\\A\""],
                    "syncMinutes": 9999
                  },
                  "tasks": [
                    {
                      "id": "legacy-done",
                      "title": "旧已完成",
                      "done": true,
                      "archived": null,
                      "status": "InProgress",
                      "priority": 9,
                      "tags": "甲，乙;丙 甲\t丁"
                    },
                    {
                      "id": "invalid-status-open",
                      "title": "异常状态未完成",
                      "done": false,
                      "status": "Bogus",
                      "priority": -3,
                      "kind": "NandEta",
                      "binding": null,
                      "tags": ["TagA，TagB", "taga"]
                    },
                    {
                      "id": "invalid-status-done",
                      "title": "异常状态已完成",
                      "done": true,
                      "archived": false,
                      "status": "Unknown"
                    }
                  ],
                  "shown": {}
                }
                """;
            File.WriteAllText(Path.Combine(dir, "state.json"), json, Utf8WithBom);

            var store = new TaskStateStore(dir);
            StateLoadResult result = store.Load();

            Assert.False(result.RecoveryRequired);
            Assert.Equal(1440, result.State.Settings.SyncMinutes);
            Assert.Equal(new[] { @"C:\", @"E:\work\a" }, result.State.Settings.LogRoots);
            Assert.Equal(@"C:\", result.State.Settings.LogRoot);

            TaskModel doneTask = result.State.Tasks.Single(t => t.Id == "legacy-done");
            Assert.True(doneTask.Archived);
            Assert.Equal(TaskStatusNames.Done, doneTask.Status);
            Assert.True(doneTask.Done);
            Assert.Equal(5, doneTask.Priority);
            Assert.Equal(new[] { "甲", "乙", "丙", "丁" }, doneTask.Tags);

            TaskModel openTask = result.State.Tasks.Single(t => t.Id == "invalid-status-open");
            Assert.Equal(TaskStatusNames.NotStarted, openTask.Status);
            Assert.False(openTask.Done);
            Assert.False(openTask.Archived);
            Assert.Equal(0, openTask.Priority);
            Assert.Equal(TaskKind.Manual, openTask.Kind);
            Assert.Equal(new[] { "TagA", "TagB" }, openTask.Tags);

            TaskModel doneTask2 = result.State.Tasks.Single(t => t.Id == "invalid-status-done");
            Assert.Equal(TaskStatusNames.Done, doneTask2.Status);
            Assert.True(doneTask2.Done);
            Assert.False(doneTask2.Archived);
        }

        [Fact]
        public void LoadAndSave_PreservesExtensionDataAtAllFiveLevelsAndWritesUtf8NoBom()
        {
            string dir = SubDir("extdata");
            string json = """
                {
                  "schemaVersion": 1,
                  "rootCustom": { "nested": 42 },
                  "settings": {
                    "logRoot": "C:\\Logs",
                    "logRoots": [],
                    "syncMinutes": 0,
                    "settingsCustom": "keep-me"
                  },
                  "tasks": [
                    {
                      "id": "task-1",
                      "title": "扩展字段测试",
                      "kind": "NandEta",
                      "status": "InProgress",
                      "done": false,
                      "archived": false,
                      "taskCustom": [1, 2, 3],
                      "binding": {
                        "etaKind": "exact",
                        "die": "Die0",
                        "pending": "planChanged",
                        "bindingCustom": true
                      },
                      "bake": {
                        "mode": "preset",
                        "tempC": 125,
                        "minutes": 193,
                        "bakeCustom": "oven-2"
                      }
                    }
                  ],
                  "shown": {}
                }
                """;
            File.WriteAllText(Path.Combine(dir, "state.json"), json, Utf8NoBom);

            var store = new TaskStateStore(dir);
            StateLoadResult loaded = store.Load();
            Assert.False(loaded.RecoveryRequired);
            Assert.Equal(1, loaded.State.Settings.SyncMinutes);
            Assert.Equal(new[] { @"C:\Logs" }, loaded.State.Settings.LogRoots);
            Assert.Equal(@"C:\Logs", loaded.State.Settings.LogRoot);

            loaded.State.Tasks[0].Title = "已更新标题";
            store.Save(loaded.State);

            byte[] savedBytes = File.ReadAllBytes(store.FilePath);
            Assert.False(savedBytes.Length >= 3 && savedBytes[0] == 0xEF && savedBytes[1] == 0xBB && savedBytes[2] == 0xBF);

            using JsonDocument doc = JsonDocument.Parse(Utf8NoBom.GetString(savedBytes));
            JsonElement root = doc.RootElement;
            Assert.Equal(42, root.GetProperty("rootCustom").GetProperty("nested").GetInt32());
            Assert.Equal("keep-me", root.GetProperty("settings").GetProperty("settingsCustom").GetString());

            JsonElement task = root.GetProperty("tasks")[0];
            Assert.Equal("已更新标题", task.GetProperty("title").GetString());
            Assert.Equal(3, task.GetProperty("taskCustom").GetArrayLength());
            Assert.True(task.GetProperty("binding").GetProperty("bindingCustom").GetBoolean());
            Assert.Equal("planChanged", task.GetProperty("binding").GetProperty("pending").GetString());
            Assert.Equal("oven-2", task.GetProperty("bake").GetProperty("bakeCustom").GetString());
        }

        [Theory]
        [InlineData("{\"schemaVersion\":2,\"tasks\":[]}")]
        [InlineData("{\"SCHEMAVERSION\":10,\"tasks\":[]}")]
        [InlineData("{\"\\u0073chemaVersion\":99999999999999999999999999999,\"tasks\":[]}")]
        [InlineData("{\"schemaVersion\":2.5,\"tasks\":[]}")]
        public void Load_WhenPrimaryHasFutureSchemaVersion_EntersHardReadOnlyAndNeverFallsBackToV1Backup(string futureJson)
        {
            string dir = SubDir("future-primary-" + Guid.NewGuid().ToString("N"));
            string validBackup = "{\"schemaVersion\":1,\"tasks\":[{\"id\":\"b1\",\"title\":\"backup\"}],\"shown\":{}}";
            File.WriteAllText(Path.Combine(dir, "state.json"), futureJson, Utf8NoBom);
            File.WriteAllText(Path.Combine(dir, "state.backup.json"), validBackup, Utf8NoBom);

            var store = new TaskStateStore(dir);
            StateLoadResult result = store.Load();

            Assert.True(result.RecoveryRequired);
            Assert.False(result.RecoveredFromBackup);
            Assert.Equal("FutureVersion", result.RecoveryNotice);
            Assert.Empty(result.State.Tasks);

            var ex = Assert.Throws<InvalidOperationException>(() => store.Save(new WorkbenchStateModel()));
            Assert.Contains("只读", ex.Message);
            Assert.Equal(futureJson, File.ReadAllText(store.FilePath, Utf8NoBom));
            Assert.Equal(validBackup, File.ReadAllText(store.BackupPath, Utf8NoBom));
        }

        [Fact]
        public void Load_WhenBackupHasFutureSchemaVersion_EntersHardReadOnlyAndRefusesWrites()
        {
            string dir = SubDir("future-backup");
            string validPrimary = "{\"schemaVersion\":1,\"tasks\":[{\"id\":\"p1\",\"title\":\"primary\"}],\"shown\":{}}";
            string futureBackup = "{\"SchemaVersion\":3,\"tasks\":[]}";
            File.WriteAllText(Path.Combine(dir, "state.json"), validPrimary, Utf8NoBom);
            File.WriteAllText(Path.Combine(dir, "state.backup.json"), futureBackup, Utf8NoBom);

            var store = new TaskStateStore(dir);
            StateLoadResult result = store.Load();

            Assert.True(result.RecoveryRequired);
            Assert.False(result.RecoveredFromBackup);
            Assert.Equal("FutureVersion", result.RecoveryNotice);

            Assert.Throws<InvalidOperationException>(() => store.Save(result.State));
            Assert.Equal(validPrimary, File.ReadAllText(store.FilePath, Utf8NoBom));
            Assert.Equal(futureBackup, File.ReadAllText(store.BackupPath, Utf8NoBom));
        }

        [Fact]
        public void LoadAndSave_WhenPrimaryCorruptAndBackupValid_RecoversAndPreservesBothRecoveryAndBackup()
        {
            string dir = SubDir("recover");
            string damagedPrimary = "{ broken json !!!";
            string validBackup = "{\"schemaVersion\":1,\"tasks\":[{\"id\":\"bak-1\",\"title\":\"来自备份\",\"status\":\"NotStarted\",\"done\":false}],\"shown\":{}}";
            File.WriteAllText(Path.Combine(dir, "state.json"), damagedPrimary, Utf8NoBom);
            File.WriteAllText(Path.Combine(dir, "state.backup.json"), validBackup, Utf8NoBom);

            var store = new TaskStateStore(dir);
            StateLoadResult result = store.Load();

            Assert.False(result.RecoveryRequired);
            Assert.True(result.RecoveredFromBackup);
            Assert.Equal("Recovered", result.RecoveryNotice);
            Assert.Single(result.State.Tasks);
            Assert.Equal("bak-1", result.State.Tasks[0].Id);

            result.State.Tasks[0].Title = "恢复后修改";
            store.Save(result.State);

            Assert.False(store.RecoveredFromBackup);
            Assert.Equal(validBackup, File.ReadAllText(store.BackupPath, Utf8NoBom));

            string[] recoveryFiles = Directory.GetFiles(dir, "state.recovery-*.json");
            Assert.Single(recoveryFiles);
            Assert.Equal(damagedPrimary, File.ReadAllText(recoveryFiles[0], Utf8NoBom));

            var reload = store.Load();
            Assert.False(reload.RecoveryRequired);
            Assert.False(reload.RecoveredFromBackup);
            Assert.Equal("恢复后修改", reload.State.Tasks[0].Title);
        }

        [Fact]
        public void LoadAndSave_WhenBothCorrupt_EntersRecoveryRequiredAndRefusesSaveWithChineseMessage()
        {
            string dir = SubDir("dual-corrupt");
            File.WriteAllText(Path.Combine(dir, "state.json"), "{ bad", Utf8NoBom);
            File.WriteAllText(Path.Combine(dir, "state.backup.json"), "", Utf8NoBom);

            var store = new TaskStateStore(dir);
            StateLoadResult result = store.Load();

            Assert.True(result.RecoveryRequired);
            Assert.Equal("RecoveryRequired", result.RecoveryNotice);

            var ex = Assert.Throws<InvalidOperationException>(() => store.Save(new WorkbenchStateModel()));
            Assert.Contains("暂停自动保存", ex.Message);
            Assert.Equal("{ bad", File.ReadAllText(store.FilePath, Utf8NoBom));
        }

        [Fact]
        public void Load_RejectsDuplicateKeysAndLoneSurrogatesSafely()
        {
            string dupDir = SubDir("dup-key");
            string dupJson = "{\"schemaVersion\":1,\"tasks\":[],\"tasks\":[]}";
            string validBackup = "{\"schemaVersion\":1,\"tasks\":[{\"id\":\"ok-1\",\"title\":\"ok\"}],\"shown\":{}}";
            File.WriteAllText(Path.Combine(dupDir, "state.json"), dupJson, Utf8NoBom);
            File.WriteAllText(Path.Combine(dupDir, "state.backup.json"), validBackup, Utf8NoBom);

            var dupStore = new TaskStateStore(dupDir);
            StateLoadResult dupRes = dupStore.Load();
            Assert.True(dupRes.RecoveredFromBackup);
            Assert.False(dupRes.RecoveryRequired);
            Assert.Contains(dupRes.Errors, e => e.Contains("重复键"));

            string surDir = SubDir("lone-surrogate");
            string surJson = "{\"schemaVersion\":1,\"tasks\":[{\"id\":\"s1\",\"title\":\"bad\\uD800\"}],\"shown\":{}}";
            File.WriteAllText(Path.Combine(surDir, "state.json"), surJson, Utf8NoBom);

            var surStore = new TaskStateStore(surDir);
            StateLoadResult surRes = surStore.Load();
            Assert.True(surRes.RecoveryRequired);
            Assert.Contains(surRes.Errors, e => e.Contains("代理项"));
        }

        [Fact]
        public void Load_LegacyTaskStorePs1FixtureInterop()
        {
            string dir = SubDir("legacy-ps1");
            string fixture = """
                {
                    "schemaVersion": 1,
                    "settings": {
                        "logRoot": "C:\\LabLogs",
                        "logRoots": ["C:\\LabLogs"],
                        "planRoot": "C:\\Plans",
                        "syncMinutes": 15,
                        "lastSessionDir": "C:\\Sessions",
                        "lastJsonDir": "C:\\Plans",
                        "autoArchiveOnDone": true,
                        "notifyPopup": true,
                        "notifyFlash": false,
                        "notifyBalloon": true,
                        "closeToTray": false,
                        "confirmClose": true,
                        "notifyMuted": true,
                        "sessionSources": [{ "name": "S1", "path": "\\\\server\\share" }],
                        "syncSourceStatus": { "S1": { "ok": true } }
                    },
                    "tasks": [
                        {
                            "id": "ps-1",
                            "title": "PS5.1 导出的任务",
                            "due": "2026-12-30T10:00:00.0000000+08:00",
                            "kind": "NandEta",
                            "notes": "备注内容",
                            "done": false,
                            "completedAt": null,
                            "archived": false,
                            "archivedAt": null,
                            "created": "2026-12-29T08:00:00.0000000+08:00",
                            "binding": {
                                "etaKind": "provisional",
                                "die": "Die1",
                                "planHash": "abc123",
                                "firstSessionPath": "C:\\Sessions\\s1.log",
                                "completionDetectedAt": null
                            },
                            "bake": null,
                            "autoSync": true,
                            "lastAutoUpdate": "2026-12-29T09:00:00.0000000+08:00",
                            "source": "NAND 计算",
                            "status": "InProgress",
                            "priority": 4,
                            "tags": ["实验室", "P0"]
                        }
                    ],
                    "shown": {
                        "ps-1|nand-done|2026-12-29T09:30:00.0000000+08:00": "2026-12-29T09:31:00.0000000+08:00"
                    },
                    "lastSync": "2026-12-29T09:00:00.0000000+08:00",
                    "lastSyncOk": true,
                    "lastUpdated": 3,
                    "syncMessages": ["扫描完成"]
                }
                """;
            File.WriteAllText(Path.Combine(dir, "state.json"), fixture, Utf8NoBom);

            var store = new TaskStateStore(dir);
            StateLoadResult result = store.Load();

            Assert.False(result.RecoveryRequired);
            Assert.True(result.State.Settings.AutoArchiveOnDone);
            Assert.False(result.State.Settings.NotifyFlash);
            Assert.True(result.State.Settings.NotifyMuted);
            Assert.Single(result.State.Settings.SessionSources);
            Assert.True(result.State.Settings.SyncSourceStatus.ContainsKey("S1"));
            Assert.Equal(3, result.State.LastUpdated);
            Assert.Single(result.State.SyncMessages);
            Assert.Equal("Die1", result.State.Tasks[0].Binding?.Die);
            Assert.Equal("provisional", result.State.Tasks[0].Binding?.EtaKind);
            Assert.True(result.State.Shown.ContainsKey("ps-1|nand-done|2026-12-29T09:30:00.0000000+08:00"));
        }

        [Fact]
        public void Save_WithPreserveBackupFlag_DoesNotOverwriteExistingBackup()
        {
            string dir = SubDir("preserve-flag");
            var store = new TaskStateStore(dir);
            var loaded = store.Load();
            loaded.State.Tasks.Add(new TaskModel { Id = "t1", Title = "v1" });
            store.Save(loaded.State);

            loaded.State.Tasks[0].Title = "v2";
            store.Save(loaded.State);
            string backupBefore = File.ReadAllText(store.BackupPath, Utf8NoBom);

            loaded.State.Tasks[0].Title = "v3";
            store.Save(loaded.State, preserveBackup: true);

            Assert.Equal(backupBefore, File.ReadAllText(store.BackupPath, Utf8NoBom));
            Assert.Single(Directory.GetFiles(dir, "state.recovery-*.json"));
        }

        [Fact]
        public void Save_RejectsLoneSurrogateInTaskTitle()
        {
            string dir = SubDir("save-surrogate");
            var store = new TaskStateStore(dir);
            var loaded = store.Load();
            loaded.State.Tasks.Add(new TaskModel { Id = "t1", Title = "bad" + '\uD800' });

            Assert.Throws<InvalidDataException>(() => store.Save(loaded.State));
            Assert.False(File.Exists(store.FilePath));
        }

        [Fact]
        public void CheckDiskConflict_PrimaryModifiedAndBackupUpgradedToV2_PrioritizesFutureVersion()
        {
            string dir = SubDir("backup-v2-priority");
            var store = new TaskStateStore(dir);
            var loaded = store.Load();
            loaded.State.Tasks.Add(new TaskModel { Id = "t1", Title = "v1" });
            store.Save(loaded.State);

            // External writer modifies primary v1 AND writes v2 backup before Save().
            string modifiedPrimary = "{\"schemaVersion\":1,\"settings\":{},\"tasks\":[{\"id\":\"t1\",\"title\":\"external-v1\"}],\"shown\":{}}";
            string v2Backup = "{\"schemaVersion\":2,\"settings\":{},\"tasks\":[],\"shown\":{}}";
            File.WriteAllText(store.FilePath, modifiedPrimary, Utf8NoBom);
            File.WriteAllText(store.BackupPath, v2Backup, Utf8NoBom);

            loaded.State.Tasks[0].Title = "should-not-write";
            var ex = Assert.Throws<InvalidOperationException>(() => store.Save(loaded.State));
            Assert.Contains("schemaVersion=2", ex.Message);
            Assert.True(store.RecoveryRequired);
            Assert.Contains("schemaVersion=2", store.LastLoadError);
            Assert.Equal(modifiedPrimary, File.ReadAllText(store.FilePath, Utf8NoBom));
            Assert.Equal(v2Backup, File.ReadAllText(store.BackupPath, Utf8NoBom));
        }
    }
}
