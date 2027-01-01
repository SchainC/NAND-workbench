using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Workbench.Core.Contracts;
using Workbench.Core.Links;

namespace Workbench.Core.Tasks
{
    public sealed class TaskStateStore : ITaskStateStore
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly UTF8Encoding StrictUtf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static readonly JsonSerializerOptions SerializerOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly object PrimaryWrittenMarker = new object();
        private static readonly object ProcessLocksGuard = new object();
        private static readonly Dictionary<string, object> ProcessLocks =
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private StoreSnapshot? _snapshot;

        public string StateDir { get; }
        public string FilePath { get; }
        public string BackupPath { get; }
        public bool RecoveredFromBackup { get; private set; }
        public bool RecoveryRequired { get; private set; }
        public string LastLoadError { get; private set; } = string.Empty;

        private enum DiskReadStatus
        {
            Missing,
            Ok,
            IoError
        }

        private sealed class StoreSnapshot
        {
            public bool HasLoaded { get; init; }
            public bool PrimaryExisted { get; init; }
            public string? PrimarySha256 { get; init; }
            public bool BackupExisted { get; init; }
            public string? BackupSha256 { get; init; }
        }

        private sealed class CandidateResult
        {
            public DiskReadStatus ReadStatus { get; init; }
            public byte[]? RawBytes { get; init; }
            public bool IsValid { get; init; }
            public bool IsFutureVersion { get; init; }
            public string RawVersionText { get; init; } = string.Empty;
            public WorkbenchStateModel? State { get; init; }
            public string ErrorMessage { get; init; } = string.Empty;
        }

        public TaskStateStore(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                throw new ArgumentException("状态目录不能为空。", nameof(stateDir));
            }

            StateDir = Path.GetFullPath(stateDir);
            FilePath = Path.Combine(StateDir, "state.json");
            BackupPath = Path.Combine(StateDir, "state.backup.json");
        }

        public StateLoadResult Load()
        {
            return ExecuteWithStoreLock(LoadCore);
        }

        public void Save(WorkbenchStateModel state, bool preserveBackup = false)
        {
            if (state == null)
            {
                throw new ArgumentNullException(nameof(state));
            }

            WorkbenchStateModel copy = state.Clone();
            ExecuteWithStoreLock(() => SaveCore(copy, preserveBackup));
        }

        public static bool WasPrimaryWritten(Exception exception) => exception.Data.Contains(PrimaryWrittenMarker);

        internal static string NormalizeLogRootPath(string? value)
        {
            string trimmed = (value ?? string.Empty).Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }

            try
            {
                trimmed = Path.GetFullPath(trimmed);
            }
            catch
            {
                // Preserve raw trimmed path if GetFullPath rejects invalid characters or format.
            }

            if (trimmed.Length == 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] == '\\')
            {
                return trimmed;
            }

            return trimmed.TrimEnd('\\');
        }

        internal static List<string> NormalizeLogRootList(IEnumerable<string>? roots)
        {
            var list = new List<string>();
            if (roots == null)
            {
                return list;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? item in roots)
            {
                if (item == null)
                {
                    continue;
                }

                string normalized = NormalizeLogRootPath(item);
                if (normalized.Length == 0)
                {
                    continue;
                }

                if (seen.Add(normalized))
                {
                    list.Add(normalized);
                }
            }

            return list;
        }

        internal static List<string> ParseTagsText(string? text)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text))
            {
                return result;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] parts = System.Text.RegularExpressions.Regex.Split(text, @"[,，;；\s]+");
            foreach (string part in parts)
            {
                string tag = part.Trim();
                if (tag.Length == 0)
                {
                    continue;
                }

                if (seen.Add(tag))
                {
                    result.Add(tag);
                }
            }

            return result;
        }

        internal static List<string> NormalizeTagList(IEnumerable<string>? tags)
        {
            var result = new List<string>();
            if (tags == null)
            {
                return result;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? item in tags)
            {
                if (item == null)
                {
                    continue;
                }

                foreach (string tag in ParseTagsText(item))
                {
                    if (seen.Add(tag))
                    {
                        result.Add(tag);
                    }
                }
            }

            return result;
        }

        internal static void NormalizeStateDefaults(WorkbenchStateModel state)
        {
            if (state == null)
            {
                throw new ArgumentNullException(nameof(state));
            }

            if (state.SchemaVersion <= 0)
            {
                state.SchemaVersion = 1;
            }

            state.Settings ??= new WorkbenchSettingsModel();
            state.Tasks ??= new List<TaskModel>();
            state.Shown ??= new Dictionary<string, string>(StringComparer.Ordinal);
            state.SyncMessages ??= new List<string>();

            WorkbenchSettingsModel settings = state.Settings;
            settings.SessionSources ??= new List<JsonElement>();
            settings.SyncSourceStatus ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);

            List<string> normalizedRoots = NormalizeLogRootList(settings.LogRoots);
            if (normalizedRoots.Count == 0 && !string.IsNullOrWhiteSpace(settings.LogRoot))
            {
                string fallback = NormalizeLogRootPath(settings.LogRoot);
                if (fallback.Length > 0)
                {
                    normalizedRoots.Add(fallback);
                }
            }

            settings.LogRoots = normalizedRoots;
            settings.LogRoot = normalizedRoots.Count > 0 ? normalizedRoots[0] : null;
            settings.SyncMinutes = ClampInt(settings.SyncMinutes, 1, 1440);

            foreach (TaskModel? task in state.Tasks)
            {
                if (task == null || string.IsNullOrWhiteSpace(task.Id))
                {
                    throw new InvalidDataException("待办记录缺少 id");
                }

                task.Title ??= string.Empty;
                task.Kind = string.IsNullOrEmpty(task.Kind) ? TaskKind.Manual : task.Kind;
                task.Notes ??= string.Empty;

                // Legacy migration: completed items with null archived flag are treated as archived.
                if (task.Archived == null)
                {
                    task.Archived = task.Done;
                }

                if (task.Binding == null && string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal))
                {
                    task.Kind = TaskKind.Manual;
                }

                string status = task.Status;
                if (!TaskStatusNames.IsValid(status))
                {
                    status = task.Done ? TaskStatusNames.Done : TaskStatusNames.NotStarted;
                }
                else if (task.Done && !string.Equals(status, TaskStatusNames.Done, StringComparison.Ordinal))
                {
                    status = TaskStatusNames.Done;
                }

                task.Status = status;
                task.Done = string.Equals(status, TaskStatusNames.Done, StringComparison.Ordinal);
                task.Priority = ClampInt(task.Priority, 0, 5);
                task.Tags = NormalizeTagList(task.Tags);
            }
        }

        private StateLoadResult LoadCore()
        {
            RecoveredFromBackup = false;
            RecoveryRequired = false;
            LastLoadError = string.Empty;
            _snapshot = null;

            CandidateResult primary = InspectFile(FilePath);
            if (primary.IsFutureVersion)
            {
                RecoveryRequired = true;
                LastLoadError = BuildFutureVersionMessage(Path.GetFileName(FilePath), primary.RawVersionText, isBackup: false);
                return new StateLoadResult
                {
                    State = new WorkbenchStateModel(),
                    RecoveredFromBackup = false,
                    RecoveryRequired = true,
                    RecoveryNotice = "FutureVersion",
                    SourcePath = FilePath,
                    Errors = new List<string> { LastLoadError }
                };
            }

            CandidateResult backup = InspectFile(BackupPath);
            if (backup.IsFutureVersion)
            {
                RecoveryRequired = true;
                LastLoadError = BuildFutureVersionMessage(Path.GetFileName(BackupPath), backup.RawVersionText, isBackup: true);
                return new StateLoadResult
                {
                    State = primary.IsValid && primary.State != null ? primary.State.Clone() : new WorkbenchStateModel(),
                    RecoveredFromBackup = false,
                    RecoveryRequired = true,
                    RecoveryNotice = "FutureVersion",
                    SourcePath = primary.IsValid ? FilePath : BackupPath,
                    Errors = new List<string> { LastLoadError }
                };
            }

            if (primary.IsValid && primary.State != null)
            {
                _snapshot = new StoreSnapshot
                {
                    HasLoaded = true,
                    PrimaryExisted = true,
                    PrimarySha256 = ComputeSha256Hex(primary.RawBytes!),
                    BackupExisted = backup.ReadStatus != DiskReadStatus.Missing,
                    BackupSha256 = backup.RawBytes != null ? ComputeSha256Hex(backup.RawBytes) : null
                };
                return new StateLoadResult
                {
                    State = primary.State.Clone(),
                    RecoveredFromBackup = false,
                    RecoveryRequired = false,
                    RecoveryNotice = string.Empty,
                    SourcePath = FilePath,
                    Errors = new List<string>()
                };
            }

            var errors = new List<string>();
            if (primary.ReadStatus != DiskReadStatus.Missing)
            {
                errors.Add(primary.ErrorMessage);
            }

            if (backup.IsValid && backup.State != null)
            {
                RecoveredFromBackup = true;
                RecoveryRequired = false;
                LastLoadError = primary.ReadStatus == DiskReadStatus.Missing
                    ? Path.GetFileName(FilePath) + "：文件不存在；已从备份恢复"
                    : primary.ErrorMessage;

                _snapshot = new StoreSnapshot
                {
                    HasLoaded = true,
                    PrimaryExisted = primary.ReadStatus != DiskReadStatus.Missing,
                    PrimarySha256 = primary.RawBytes != null ? ComputeSha256Hex(primary.RawBytes) : null,
                    BackupExisted = true,
                    BackupSha256 = ComputeSha256Hex(backup.RawBytes!)
                };

                return new StateLoadResult
                {
                    State = backup.State.Clone(),
                    RecoveredFromBackup = true,
                    RecoveryRequired = false,
                    RecoveryNotice = "Recovered",
                    SourcePath = BackupPath,
                    Errors = errors
                };
            }

            if (primary.ReadStatus == DiskReadStatus.Missing && backup.ReadStatus == DiskReadStatus.Missing)
            {
                _snapshot = new StoreSnapshot
                {
                    HasLoaded = true,
                    PrimaryExisted = false,
                    PrimarySha256 = null,
                    BackupExisted = false,
                    BackupSha256 = null
                };

                return new StateLoadResult
                {
                    State = new WorkbenchStateModel(),
                    RecoveredFromBackup = false,
                    RecoveryRequired = false,
                    RecoveryNotice = string.Empty,
                    SourcePath = null,
                    Errors = new List<string>()
                };
            }

            if (backup.ReadStatus != DiskReadStatus.Missing && !string.IsNullOrEmpty(backup.ErrorMessage))
            {
                errors.Add(backup.ErrorMessage);
            }

            RecoveryRequired = true;
            RecoveredFromBackup = false;
            LastLoadError = errors.Count > 0
                ? string.Join("；", errors)
                : "状态文件和备份均无法读取。";

            return new StateLoadResult
            {
                State = new WorkbenchStateModel(),
                RecoveredFromBackup = false,
                RecoveryRequired = true,
                RecoveryNotice = "RecoveryRequired",
                SourcePath = null,
                Errors = errors
            };
        }

        private void SaveCore(WorkbenchStateModel state, bool preserveBackup)
        {
            if (RecoveryRequired)
            {
                throw CreateProtectionException();
            }

            if (state.SchemaVersion > 1)
            {
                throw new InvalidOperationException(
                    "拒绝保存未来版本状态数据（schemaVersion=" + state.SchemaVersion.ToString(CultureInfo.InvariantCulture) + "），当前程序仅支持版本 1。");
            }

            if (_snapshot == null || !_snapshot.HasLoaded)
            {
                CandidateResult diskPrimary = InspectFile(FilePath);
                CandidateResult diskBackup = InspectFile(BackupPath);
                if (diskPrimary.IsFutureVersion)
                {
                    EnterReadOnlyProtection(BuildFutureVersionMessage(Path.GetFileName(FilePath), diskPrimary.RawVersionText, isBackup: false));
                    throw CreateProtectionException();
                }

                if (diskBackup.IsFutureVersion)
                {
                    EnterReadOnlyProtection(BuildFutureVersionMessage(Path.GetFileName(BackupPath), diskBackup.RawVersionText, isBackup: true));
                    throw CreateProtectionException();
                }

                if (diskPrimary.ReadStatus != DiskReadStatus.Missing || diskBackup.ReadStatus != DiskReadStatus.Missing)
                {
                    EnterReadOnlyProtection("尚未加载现有状态文件，已拒绝盲写以免覆盖现有数据。");
                    throw CreateProtectionException();
                }

                _snapshot = new StoreSnapshot
                {
                    HasLoaded = true,
                    PrimaryExisted = false,
                    PrimarySha256 = null,
                    BackupExisted = false,
                    BackupSha256 = null
                };
            }

            StoreSnapshot snapshot = _snapshot;
            string? conflict = CheckDiskConflict(snapshot);
            if (conflict != null)
            {
                EnterReadOnlyProtection(conflict);
                throw new InvalidOperationException("保存已拒绝（只读保护）：" + conflict);
            }

            NormalizeStateDefaults(state);
            ValidateModelStringsForLoneSurrogates(state);
            string json = JsonSerializer.Serialize(state, SerializerOptions);
            ValidateSerializedJsonSafety(json);
            byte[] bytes = Utf8NoBom.GetBytes(json);

            Directory.CreateDirectory(StateDir);
            string tmpPath = Path.Combine(StateDir, "state.json." + Guid.NewGuid().ToString("N") + ".tmp");
            bool shouldPreserveBackup = preserveBackup || RecoveredFromBackup;
            string? recoveryPath = null;

            try
            {
                using (var stream = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                if (snapshot.PrimaryExisted)
                {
                    string backupTarget;
                    if (shouldPreserveBackup)
                    {
                        recoveryPath = Path.Combine(StateDir, "state.recovery-" + Guid.NewGuid().ToString("N") + ".json");
                        backupTarget = recoveryPath;
                    }
                    else
                    {
                        backupTarget = BackupPath;
                    }

                    File.Replace(tmpPath, FilePath, backupTarget, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmpPath, FilePath);
                }
            }
            finally
            {
                TryDeleteQuietly(tmpPath);
            }

            // Post-commit fail-closed verification of backup state.
            DiskReadStatus postBackupStatus = TryReadFileBytes(BackupPath, out byte[]? postBackupBytes, out string postBackupErr);
            bool expectBackup = snapshot.BackupExisted || shouldPreserveBackup || (!shouldPreserveBackup && snapshot.PrimaryExisted);
            if (postBackupStatus == DiskReadStatus.IoError)
            {
                EnterReadOnlyProtection("本次 state.json 已写入，但复核 state.backup.json 失败：" + postBackupErr);
                throw CreatePostCommitException();
            }

            if (postBackupStatus == DiskReadStatus.Missing && (snapshot.BackupExisted || shouldPreserveBackup))
            {
                // If caller saved after recovery without a backup file actually existing, only treat as error when snapshot expected one.
                if (snapshot.BackupExisted)
                {
                    EnterReadOnlyProtection("本次 state.json 已写入，但复核发现预期存在的 state.backup.json 已丢失，已进入只读保护。");
                    throw CreatePostCommitException();
                }
            }

            if (postBackupStatus == DiskReadStatus.Ok && postBackupBytes != null)
            {
                CandidateResult postCheck = InspectBytes(BackupPath, postBackupBytes);
                if (postCheck.IsFutureVersion)
                {
                    EnterReadOnlyProtection(BuildFutureVersionMessage(Path.GetFileName(BackupPath), postCheck.RawVersionText, isBackup: true));
                    throw CreatePostCommitException();
                }

                if (!postCheck.IsValid && expectBackup)
                {
                    EnterReadOnlyProtection("本次 state.json 已写入，但复核发现 state.backup.json 内容非法或已损坏：" + postCheck.ErrorMessage);
                    throw CreatePostCommitException();
                }
            }

            _snapshot = new StoreSnapshot
            {
                HasLoaded = true,
                PrimaryExisted = true,
                PrimarySha256 = ComputeSha256Hex(bytes),
                BackupExisted = postBackupStatus == DiskReadStatus.Ok,
                BackupSha256 = postBackupBytes != null ? ComputeSha256Hex(postBackupBytes) : null
            };
            RecoveredFromBackup = false;
            RecoveryRequired = false;
            LastLoadError = string.Empty;
        }

        private string? CheckDiskConflict(StoreSnapshot snapshot)
        {
            DiskReadStatus curPrimaryStatus = TryReadFileBytes(FilePath, out byte[]? curPrimaryBytes, out string curPrimaryErr);
            DiskReadStatus curBackupStatus = TryReadFileBytes(BackupPath, out byte[]? curBackupBytes, out string curBackupErr);

            // Check both primary and backup for future schemaVersion before reporting any ordinary conflict or IO error.
            if (curPrimaryStatus == DiskReadStatus.Ok && curPrimaryBytes != null &&
                TryDetectFutureSchemaVersionFromBytes(curPrimaryBytes, out string? primaryVer))
            {
                return BuildFutureVersionMessage(Path.GetFileName(FilePath), primaryVer ?? ">1", isBackup: false);
            }

            if (curBackupStatus == DiskReadStatus.Ok && curBackupBytes != null &&
                TryDetectFutureSchemaVersionFromBytes(curBackupBytes, out string? backupVer))
            {
                return BuildFutureVersionMessage(Path.GetFileName(BackupPath), backupVer ?? ">1", isBackup: true);
            }

            if (curPrimaryStatus == DiskReadStatus.IoError)
            {
                return "无法读取当前 state.json 以校验并发修改：" + curPrimaryErr;
            }

            bool curPrimaryExisted = curPrimaryStatus == DiskReadStatus.Ok;
            string? curPrimarySha = curPrimaryBytes != null ? ComputeSha256Hex(curPrimaryBytes) : null;
            if (curPrimaryExisted != snapshot.PrimaryExisted ||
                !string.Equals(curPrimarySha, snapshot.PrimarySha256, StringComparison.OrdinalIgnoreCase))
            {
                return "磁盘上的 state.json 已被外部进程修改或替换，为防止数据丢失已暂停保存。";
            }

            if (curBackupStatus == DiskReadStatus.IoError)
            {
                return "无法读取当前 state.backup.json 以校验并发修改：" + curBackupErr;
            }

            bool curBackupExisted = curBackupStatus == DiskReadStatus.Ok;
            string? curBackupSha = curBackupBytes != null ? ComputeSha256Hex(curBackupBytes) : null;
            if (curBackupExisted != snapshot.BackupExisted ||
                !string.Equals(curBackupSha, snapshot.BackupSha256, StringComparison.OrdinalIgnoreCase))
            {
                return "磁盘上的 state.backup.json 已被外部进程修改或替换，为防止数据丢失已暂停保存。";
            }

            return null;
        }

        private CandidateResult InspectFile(string path)
        {
            DiskReadStatus status = TryReadFileBytes(path, out byte[]? bytes, out string ioError);
            if (status == DiskReadStatus.Missing)
            {
                return new CandidateResult { ReadStatus = DiskReadStatus.Missing };
            }

            if (status == DiskReadStatus.IoError || bytes == null)
            {
                return new CandidateResult
                {
                    ReadStatus = DiskReadStatus.IoError,
                    ErrorMessage = Path.GetFileName(path) + "：" + ioError
                };
            }

            return InspectBytes(path, bytes);
        }

        private static CandidateResult InspectBytes(string path, byte[] bytes)
        {
            string fileName = Path.GetFileName(path);
            string text;
            try
            {
                text = DecodeStrictUtf8WithOptionalBom(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                return new CandidateResult
                {
                    ReadStatus = DiskReadStatus.Ok,
                    RawBytes = bytes,
                    ErrorMessage = fileName + "：UTF-8 编码损坏（" + ex.Message + "）"
                };
            }

            // Strictly check future schemaVersion BEFORE strict syntax parsing or deserializing.
            string? futureToken = FindFutureTopLevelSchemaVersionToken(text);
            if (futureToken != null)
            {
                return new CandidateResult
                {
                    ReadStatus = DiskReadStatus.Ok,
                    RawBytes = bytes,
                    IsFutureVersion = true,
                    RawVersionText = futureToken,
                    ErrorMessage = BuildFutureVersionMessage(fileName, futureToken, isBackup: false)
                };
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return new CandidateResult
                {
                    ReadStatus = DiskReadStatus.Ok,
                    RawBytes = bytes,
                    ErrorMessage = fileName + "：文件为空"
                };
            }

            try
            {
                StrictJsonValue strictRoot = StrictJsonScanner.Parse(text);
                if (strictRoot.Kind != StrictJsonKind.Object)
                {
                    throw new InvalidDataException("状态文件根节点必须是 JSON 对象");
                }

                JsonNode? node = JsonNode.Parse(text);
                if (node is not JsonObject rootObj)
                {
                    throw new InvalidDataException("状态文件根节点必须是 JSON 对象");
                }

                if (!rootObj.TryGetPropertyValue("tasks", out JsonNode? tasksNode) || tasksNode is not JsonArray tasksArray)
                {
                    throw new InvalidDataException("状态文件缺少有效的 tasks 数组");
                }

                NormalizeJsonNodeBeforeDeserialize(rootObj, tasksArray);

                WorkbenchStateModel? model = rootObj.Deserialize<WorkbenchStateModel>(SerializerOptions);
                if (model == null)
                {
                    throw new InvalidDataException("状态文件反序列化结果为空");
                }

                if (model.SchemaVersion > 1)
                {
                    return new CandidateResult
                    {
                        ReadStatus = DiskReadStatus.Ok,
                        RawBytes = bytes,
                        IsFutureVersion = true,
                        RawVersionText = model.SchemaVersion.ToString(CultureInfo.InvariantCulture)
                    };
                }

                NormalizeStateDefaults(model);

                return new CandidateResult
                {
                    ReadStatus = DiskReadStatus.Ok,
                    RawBytes = bytes,
                    IsValid = true,
                    State = model
                };
            }
            catch (Exception ex) when (
                ex is StrictJsonException ||
                ex is JsonException ||
                ex is InvalidDataException ||
                ex is FormatException ||
                ex is OverflowException)
            {
                return new CandidateResult
                {
                    ReadStatus = DiskReadStatus.Ok,
                    RawBytes = bytes,
                    ErrorMessage = fileName + "：" + ex.Message
                };
            }
        }

        private static void NormalizeJsonNodeBeforeDeserialize(JsonObject rootObj, JsonArray tasksArray)
        {
            if (rootObj.TryGetPropertyValue("settings", out JsonNode? settingsNode) && settingsNode is JsonObject settingsObj)
            {
                NormalizeSettingsNode(settingsObj);
            }
            else if (rootObj.ContainsKey("settings"))
            {
                rootObj["settings"] = new JsonObject();
            }

            if (rootObj.TryGetPropertyValue("syncMessages", out JsonNode? msgNode) && msgNode is not JsonArray)
            {
                rootObj["syncMessages"] = new JsonArray();
            }

            if (rootObj.TryGetPropertyValue("shown", out JsonNode? shownNode))
            {
                if (shownNode is not JsonObject shownObj)
                {
                    rootObj["shown"] = new JsonObject();
                }
                else
                {
                    var updates = new List<KeyValuePair<string, string>>();
                    foreach (KeyValuePair<string, JsonNode?> kvp in shownObj)
                    {
                        if (kvp.Value == null)
                        {
                            updates.Add(new KeyValuePair<string, string>(kvp.Key, string.Empty));
                        }
                        else if (kvp.Value is JsonValue val && val.TryGetValue<string>(out _))
                        {
                            continue;
                        }
                        else
                        {
                            updates.Add(new KeyValuePair<string, string>(kvp.Key, kvp.Value.ToString()));
                        }
                    }

                    foreach (KeyValuePair<string, string> update in updates)
                    {
                        shownObj[update.Key] = update.Value;
                    }
                }
            }

            if (rootObj.TryGetPropertyValue("lastUpdated", out JsonNode? luNode))
            {
                if (luNode == null)
                {
                    rootObj["lastUpdated"] = 0L;
                }
                else if (luNode is JsonValue luVal && !luVal.TryGetValue<long>(out _))
                {
                    rootObj["lastUpdated"] = TryCoerceInt64(luNode, 0L);
                }
            }

            if (rootObj.TryGetPropertyValue("schemaVersion", out JsonNode? svNode) && svNode == null)
            {
                rootObj["schemaVersion"] = 1;
            }

            for (int i = 0; i < tasksArray.Count; i++)
            {
                if (tasksArray[i] is not JsonObject taskObj)
                {
                    throw new InvalidDataException("待办记录缺少 id");
                }

                if (!taskObj.TryGetPropertyValue("id", out JsonNode? idNode) ||
                    idNode is not JsonValue idVal ||
                    !idVal.TryGetValue<string>(out string? idText) ||
                    string.IsNullOrWhiteSpace(idText))
                {
                    throw new InvalidDataException("待办记录缺少 id");
                }

                NormalizeTaskNode(taskObj);
            }
        }

        private static void NormalizeSettingsNode(JsonObject settingsObj)
        {
            if (settingsObj.TryGetPropertyValue("logRoots", out JsonNode? logRootsNode) && logRootsNode is not JsonArray)
            {
                var replacement = new JsonArray();
                if (logRootsNode is JsonValue singleVal && singleVal.TryGetValue<string>(out string? singlePath) && singlePath != null)
                {
                    replacement.Add(singlePath);
                }
                settingsObj["logRoots"] = replacement;
            }

            if (settingsObj.TryGetPropertyValue("sessionSources", out JsonNode? ssNode) && ssNode is not JsonArray)
            {
                settingsObj["sessionSources"] = new JsonArray();
            }

            if (settingsObj.TryGetPropertyValue("syncSourceStatus", out JsonNode? sssNode) && sssNode is not JsonObject)
            {
                settingsObj["syncSourceStatus"] = new JsonObject();
            }

            if (settingsObj.TryGetPropertyValue("syncMinutes", out JsonNode? smNode))
            {
                settingsObj["syncMinutes"] = ClampInt(TryCoerceInt32(smNode, 30), 1, 1440);
            }

            NormalizeBoolProperty(settingsObj, "autoArchiveOnDone", false);
            NormalizeBoolProperty(settingsObj, "notifyPopup", true);
            NormalizeBoolProperty(settingsObj, "notifyFlash", true);
            NormalizeBoolProperty(settingsObj, "notifyBalloon", true);
            NormalizeBoolProperty(settingsObj, "closeToTray", true);
            NormalizeBoolProperty(settingsObj, "confirmClose", true);
            NormalizeBoolProperty(settingsObj, "notifyMuted", false);
        }

        private static void NormalizeTaskNode(JsonObject taskObj)
        {
            if (taskObj.TryGetPropertyValue("tags", out JsonNode? tagsNode))
            {
                var normalized = new JsonArray();
                if (tagsNode is JsonValue tv && tv.TryGetValue<string>(out string? rawTags))
                {
                    foreach (string tag in ParseTagsText(rawTags))
                    {
                        normalized.Add(tag);
                    }
                }
                else if (tagsNode is JsonArray arr)
                {
                    var items = new List<string>();
                    foreach (JsonNode? el in arr)
                    {
                        if (el == null)
                        {
                            continue;
                        }

                        if (el is JsonValue ev && ev.TryGetValue<string>(out string? s) && s != null)
                        {
                            items.Add(s);
                        }
                        else
                        {
                            items.Add(el.ToString());
                        }
                    }

                    foreach (string tag in NormalizeTagList(items))
                    {
                        normalized.Add(tag);
                    }
                }

                taskObj["tags"] = normalized;
            }

            if (taskObj.TryGetPropertyValue("priority", out JsonNode? priorityNode))
            {
                taskObj["priority"] = ClampInt(TryCoerceInt32(priorityNode, 0), 0, 5);
            }

            if (taskObj.TryGetPropertyValue("done", out JsonNode? doneNode) && doneNode == null)
            {
                taskObj["done"] = false;
            }

            if (taskObj.TryGetPropertyValue("autoSync", out JsonNode? autoSyncNode) && autoSyncNode == null)
            {
                taskObj["autoSync"] = false;
            }

            if (taskObj.TryGetPropertyValue("status", out JsonNode? statusNode) && statusNode == null)
            {
                taskObj["status"] = string.Empty;
            }

            if (taskObj.TryGetPropertyValue("title", out JsonNode? titleNode) && titleNode == null)
            {
                taskObj["title"] = string.Empty;
            }

            if (taskObj.TryGetPropertyValue("kind", out JsonNode? kindNode) && kindNode == null)
            {
                taskObj["kind"] = TaskKind.Manual;
            }

            if (taskObj.TryGetPropertyValue("notes", out JsonNode? notesNode) && notesNode == null)
            {
                taskObj["notes"] = string.Empty;
            }

            if (taskObj.TryGetPropertyValue("binding", out JsonNode? bindingNode) && bindingNode != null && bindingNode is not JsonObject)
            {
                taskObj["binding"] = null;
            }

            if (taskObj.TryGetPropertyValue("bake", out JsonNode? bakeNode) && bakeNode != null && bakeNode is not JsonObject)
            {
                taskObj["bake"] = null;
            }
        }

        private static void NormalizeBoolProperty(JsonObject obj, string name, bool defaultValue)
        {
            if (!obj.TryGetPropertyValue(name, out JsonNode? node))
            {
                return;
            }

            if (node == null)
            {
                obj[name] = defaultValue;
                return;
            }

            if (node is JsonValue val && val.TryGetValue<bool>(out _))
            {
                return;
            }

            if (node is JsonValue strVal && strVal.TryGetValue<string>(out string? s) && bool.TryParse(s, out bool parsed))
            {
                obj[name] = parsed;
                return;
            }

            obj[name] = defaultValue;
        }

        private static int TryCoerceInt32(JsonNode? node, int fallback)
        {
            if (node is not JsonValue val)
            {
                return fallback;
            }

            if (val.TryGetValue<int>(out int i))
            {
                return i;
            }

            if (val.TryGetValue<long>(out long l))
            {
                return l < int.MinValue ? int.MinValue : (l > int.MaxValue ? int.MaxValue : (int)l);
            }

            if (val.TryGetValue<double>(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                if (d < int.MinValue) return int.MinValue;
                if (d > int.MaxValue) return int.MaxValue;
                return (int)Math.Round(d);
            }

            if (val.TryGetValue<string>(out string? s) &&
                int.TryParse(s?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }

            return fallback;
        }

        private static long TryCoerceInt64(JsonNode? node, long fallback)
        {
            if (node is not JsonValue val)
            {
                return fallback;
            }

            if (val.TryGetValue<long>(out long l))
            {
                return l;
            }

            if (val.TryGetValue<string>(out string? s) &&
                long.TryParse(s?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                return parsed;
            }

            return fallback;
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static string DecodeStrictUtf8WithOptionalBom(byte[] bytes)
        {
            int offset = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                offset = 3;
            }

            return StrictUtf8NoBom.GetString(bytes, offset, bytes.Length - offset);
        }

        private static void ValidateModelStringsForLoneSurrogates(WorkbenchStateModel state)
        {
            EnsureNoLoneSurrogates(state.LastSync, "lastSync");
            if (state.SyncMessages != null)
            {
                for (int i = 0; i < state.SyncMessages.Count; i++)
                {
                    EnsureNoLoneSurrogates(state.SyncMessages[i], "syncMessages[" + i.ToString(CultureInfo.InvariantCulture) + "]");
                }
            }

            if (state.Shown != null)
            {
                foreach (KeyValuePair<string, string> kvp in state.Shown)
                {
                    EnsureNoLoneSurrogates(kvp.Key, "shown.key");
                    EnsureNoLoneSurrogates(kvp.Value, "shown[" + kvp.Key + "]");
                }
            }

            if (state.Settings != null)
            {
                WorkbenchSettingsModel s = state.Settings;
                EnsureNoLoneSurrogates(s.LogRoot, "settings.logRoot");
                EnsureNoLoneSurrogates(s.PlanRoot, "settings.planRoot");
                EnsureNoLoneSurrogates(s.LastSessionDir, "settings.lastSessionDir");
                EnsureNoLoneSurrogates(s.LastJsonDir, "settings.lastJsonDir");
                if (s.LogRoots != null)
                {
                    for (int i = 0; i < s.LogRoots.Count; i++)
                    {
                        EnsureNoLoneSurrogates(s.LogRoots[i], "settings.logRoots[" + i.ToString(CultureInfo.InvariantCulture) + "]");
                    }
                }

                if (s.SyncSourceStatus != null)
                {
                    foreach (string key in s.SyncSourceStatus.Keys)
                    {
                        EnsureNoLoneSurrogates(key, "settings.syncSourceStatus.key");
                    }
                }

                EnsureExtensionKeysValid(s.ExtensionData, "settings");
            }

            if (state.Tasks != null)
            {
                for (int i = 0; i < state.Tasks.Count; i++)
                {
                    TaskModel t = state.Tasks[i];
                    string prefix = "tasks[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                    EnsureNoLoneSurrogates(t.Id, prefix + ".id");
                    EnsureNoLoneSurrogates(t.Title, prefix + ".title");
                    EnsureNoLoneSurrogates(t.Due, prefix + ".due");
                    EnsureNoLoneSurrogates(t.Kind, prefix + ".kind");
                    EnsureNoLoneSurrogates(t.Notes, prefix + ".notes");
                    EnsureNoLoneSurrogates(t.CompletedAt, prefix + ".completedAt");
                    EnsureNoLoneSurrogates(t.ArchivedAt, prefix + ".archivedAt");
                    EnsureNoLoneSurrogates(t.Created, prefix + ".created");
                    EnsureNoLoneSurrogates(t.LastAutoUpdate, prefix + ".lastAutoUpdate");
                    EnsureNoLoneSurrogates(t.Source, prefix + ".source");
                    EnsureNoLoneSurrogates(t.Status, prefix + ".status");
                    if (t.Tags != null)
                    {
                        for (int j = 0; j < t.Tags.Count; j++)
                        {
                            EnsureNoLoneSurrogates(t.Tags[j], prefix + ".tags[" + j.ToString(CultureInfo.InvariantCulture) + "]");
                        }
                    }

                    if (t.Binding != null)
                    {
                        EnsureNoLoneSurrogates(t.Binding.EtaKind, prefix + ".binding.etaKind");
                        EnsureNoLoneSurrogates(t.Binding.Die, prefix + ".binding.die");
                        EnsureNoLoneSurrogates(t.Binding.PlanHash, prefix + ".binding.planHash");
                        EnsureNoLoneSurrogates(t.Binding.FirstSessionPath, prefix + ".binding.firstSessionPath");
                        EnsureNoLoneSurrogates(t.Binding.CompletionDetectedAt, prefix + ".binding.completionDetectedAt");
                        EnsureExtensionKeysValid(t.Binding.ExtensionData, prefix + ".binding");
                    }

                    if (t.Bake != null)
                    {
                        EnsureNoLoneSurrogates(t.Bake.Mode, prefix + ".bake.mode");
                        EnsureNoLoneSurrogates(t.Bake.Sample, prefix + ".bake.sample");
                        EnsureNoLoneSurrogates(t.Bake.PutIn, prefix + ".bake.putIn");
                        EnsureNoLoneSurrogates(t.Bake.Condition, prefix + ".bake.condition");
                        EnsureExtensionKeysValid(t.Bake.ExtensionData, prefix + ".bake");
                    }

                    EnsureExtensionKeysValid(t.ExtensionData, prefix);
                }
            }

            EnsureExtensionKeysValid(state.ExtensionData, "$");
        }

        private static void EnsureExtensionKeysValid(Dictionary<string, JsonElement>? ext, string prefix)
        {
            if (ext == null)
            {
                return;
            }

            foreach (string key in ext.Keys)
            {
                EnsureNoLoneSurrogates(key, prefix + "." + key);
            }
        }

        private static void EnsureNoLoneSurrogates(string? value, string field)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (char.IsSurrogate(ch))
                {
                    if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        i++;
                        continue;
                    }

                    throw new InvalidDataException("待保存状态字段 " + field + " 包含未配对的 UTF-16 代理项字符，已拒绝写入。");
                }
            }
        }

        private static void ValidateSerializedJsonSafety(string json)
        {
            EnsureNoLoneSurrogates(json, "$json");
            // Verify strict JSON output (catches any escaped lone surrogate emitted by serializer).
            StrictJsonScanner.Parse(json);
        }

        private static bool TryDetectFutureSchemaVersionFromBytes(byte[] bytes, out string? versionToken)
        {
            versionToken = null;
            try
            {
                string text = DecodeStrictUtf8WithOptionalBom(bytes);
                versionToken = FindFutureTopLevelSchemaVersionToken(text);
                return versionToken != null;
            }
            catch
            {
                return false;
            }
        }

        // Lexical pre-scan for top-level "schemaVersion" (case-insensitive and \uXXXX-escaped keys).
        // Detects integer/overflow/numeric tokens > 1 even when other fields in the file are corrupt.
        internal static string? FindFutureTopLevelSchemaVersionToken(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            int pos = 0;
            SkipWhitespaceRaw(text, ref pos);
            if (pos >= text.Length || text[pos] != '{')
            {
                return null;
            }
            pos++;

            while (true)
            {
                SkipWhitespaceRaw(text, ref pos);
                if (pos >= text.Length || text[pos] != '"')
                {
                    return null;
                }

                string key;
                try
                {
                    key = ReadKeyLenient(text, ref pos);
                }
                catch
                {
                    return null;
                }

                SkipWhitespaceRaw(text, ref pos);
                if (pos >= text.Length || text[pos] != ':')
                {
                    return null;
                }
                pos++;
                SkipWhitespaceRaw(text, ref pos);
                if (pos >= text.Length)
                {
                    return null;
                }

                int valueStart = pos;
                if (!SkipLexicalValue(text, ref pos))
                {
                    return null;
                }
                int valueEnd = pos;

                if (string.Equals(key, "schemaVersion", StringComparison.OrdinalIgnoreCase))
                {
                    string rawToken = text.Substring(valueStart, valueEnd - valueStart);
                    if (IsFutureVersionNumberToken(rawToken))
                    {
                        return rawToken;
                    }
                }

                SkipWhitespaceRaw(text, ref pos);
                if (pos >= text.Length || text[pos] != ',')
                {
                    return null;
                }
                pos++;
            }
        }

        private static bool IsFutureVersionNumberToken(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }

            if (raw[0] < '1' || raw[0] > '9')
            {
                return false;
            }

            bool allDigits = true;
            for (int i = 1; i < raw.Length; i++)
            {
                if (raw[i] < '0' || raw[i] > '9')
                {
                    allDigits = false;
                    break;
                }
            }

            if (allDigits)
            {
                return raw.Length > 1 || raw[0] > '1';
            }

            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
                !double.IsNaN(value) && !double.IsInfinity(value) && value > 1.0)
            {
                return true;
            }

            return false;
        }

        private static void SkipWhitespaceRaw(string text, ref int pos)
        {
            while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t' || text[pos] == '\n' || text[pos] == '\r'))
            {
                pos++;
            }
        }

        private static string ReadKeyLenient(string text, ref int pos)
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < text.Length)
            {
                char ch = text[pos++];
                if (ch == '"')
                {
                    return sb.ToString();
                }

                if (ch == '\\')
                {
                    if (pos >= text.Length)
                    {
                        throw new InvalidDataException("Unterminated escape");
                    }

                    char esc = text[pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (pos + 4 > text.Length)
                            {
                                throw new InvalidDataException("Incomplete unicode escape");
                            }

                            int code = 0;
                            for (int k = 0; k < 4; k++)
                            {
                                int hex = HexValue(text[pos + k]);
                                if (hex < 0)
                                {
                                    throw new InvalidDataException("Invalid hex escape");
                                }

                                code = (code << 4) | hex;
                            }

                            pos += 4;
                            sb.Append((char)code);
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                    continue;
                }

                sb.Append(ch);
            }

            throw new InvalidDataException("Unterminated key string");
        }

        private static bool SkipLexicalValue(string text, ref int pos)
        {
            if (pos >= text.Length)
            {
                return false;
            }

            char c = text[pos];
            if (c == '"')
            {
                return SkipStringToken(text, ref pos);
            }

            if (c == '{' || c == '[')
            {
                int depth = 0;
                while (pos < text.Length)
                {
                    char ch = text[pos];
                    if (ch == '"')
                    {
                        if (!SkipStringToken(text, ref pos))
                        {
                            return false;
                        }
                        continue;
                    }

                    if (ch == '{' || ch == '[')
                    {
                        depth++;
                        pos++;
                        continue;
                    }

                    if (ch == '}' || ch == ']')
                    {
                        depth--;
                        pos++;
                        if (depth == 0)
                        {
                            return true;
                        }

                        if (depth < 0)
                        {
                            return false;
                        }
                        continue;
                    }

                    pos++;
                }

                return false;
            }

            int start = pos;
            while (pos < text.Length)
            {
                char ch = text[pos];
                if (ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r' || ch == ',' || ch == '}' || ch == ']')
                {
                    break;
                }

                pos++;
            }

            return pos > start;
        }

        private static bool SkipStringToken(string text, ref int pos)
        {
            pos++;
            while (pos < text.Length)
            {
                char ch = text[pos];
                if (ch == '\\')
                {
                    pos += 2;
                    if (pos > text.Length)
                    {
                        return false;
                    }
                    continue;
                }

                pos++;
                if (ch == '"')
                {
                    return true;
                }
            }

            return false;
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static DiskReadStatus TryReadFileBytes(string path, out byte[]? bytes, out string error)
        {
            bytes = null;
            error = string.Empty;
            try
            {
                bytes = File.ReadAllBytes(path);
                return DiskReadStatus.Ok;
            }
            catch (FileNotFoundException)
            {
                return DiskReadStatus.Missing;
            }
            catch (DirectoryNotFoundException)
            {
                return DiskReadStatus.Missing;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                error = ex.Message;
                return DiskReadStatus.IoError;
            }
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash);
        }

        private static string BuildFutureVersionMessage(string fileName, string rawVersion, bool isBackup)
        {
            string role = isBackup ? "备份文件 " : "主状态文件 ";
            return role + fileName + " 的 schemaVersion=" + rawVersion + " 高于当前程序支持的版本 1；已进入硬只读保护，不会降级读取或覆盖原文件。";
        }

        private void EnterReadOnlyProtection(string reason)
        {
            _snapshot = null;
            RecoveryRequired = true;
            RecoveredFromBackup = false;
            LastLoadError = reason;
        }

        private InvalidOperationException CreatePostCommitException()
        {
            var error = new InvalidOperationException(LastLoadError);
            error.Data[PrimaryWrittenMarker] = true;
            return error;
        }

        private InvalidOperationException CreateProtectionException()
        {
            string detail = string.IsNullOrWhiteSpace(LastLoadError)
                ? "状态文件和备份均无法读取。为保护原始数据，已暂停自动保存；请先备份并手动修复数据文件。"
                : "状态文件和备份均无法读取或处于只读保护状态（" + LastLoadError + "）。为保护原始数据，已暂停自动保存；请先备份并手动修复数据文件。";
            return new InvalidOperationException(detail);
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private void ExecuteWithStoreLock(Action action)
        {
            ExecuteWithStoreLock(() =>
            {
                action();
                return 0;
            });
        }

        private T ExecuteWithStoreLock<T>(Func<T> action)
        {
            object processLock = GetProcessLock(StateDir);
            lock (processLock)
            {
                using var mutex = new Mutex(initiallyOwned: false, name: BuildMutexName(StateDir));
                bool acquired = false;
                try
                {
                    try
                    {
                        acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
                    }
                    catch (AbandonedMutexException)
                    {
                        acquired = true;
                    }

                    if (!acquired)
                    {
                        throw new TimeoutException("等待状态目录写入锁超时：" + StateDir);
                    }

                    return action();
                }
                finally
                {
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); } catch { }
                    }
                }
            }
        }

        private static object GetProcessLock(string stateDir)
        {
            string key = Path.GetFullPath(stateDir).TrimEnd('\\', '/');
            lock (ProcessLocksGuard)
            {
                if (!ProcessLocks.TryGetValue(key, out object? gate))
                {
                    gate = new object();
                    ProcessLocks[key] = gate;
                }

                return gate;
            }
        }

        private static string BuildMutexName(string stateDir)
        {
            string normalized = Path.GetFullPath(stateDir).TrimEnd('\\', '/').ToUpperInvariant();
            byte[] hash = SHA256.HashData(Utf8NoBom.GetBytes(normalized));
            return @"Local\PersonalWorkbench.TaskStateStore." + Convert.ToHexString(hash).Substring(0, 24);
        }
    }
}
