using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Nand;

namespace Workbench.Core.Sync
{
    public sealed class SessionSyncService : ISessionSyncService
    {
        private const int CacheVersion = 3;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerOptions CompactJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly IRemoteSourceService _remoteSources;
        private readonly INandPlanParser _planParser;
        private readonly INandSessionParser _sessionParser;
        private readonly INandTimingEngine _timingEngine;

        private sealed class PlanCacheEntry
        {
            public string Signature { get; init; } = string.Empty;
            public string Sha256 { get; init; } = string.Empty;
            public byte[]? Bytes { get; set; }
            public NandPlanModel? Plan { get; set; }
        }

        private sealed class TaskBackup
        {
            public TaskModel Snapshot { get; init; } = null!;
            public TaskBindingModel? BindingSnapshot { get; init; }
        }

        public SessionSyncService()
            : this(new RemoteSourceService(), new NandPlanParser(), new NandSessionParser())
        {
        }

        private SessionSyncService(
            IRemoteSourceService remoteSources,
            INandPlanParser planParser,
            INandSessionParser sessionParser)
            : this(remoteSources, planParser, sessionParser, new NandTimingEngine(planParser, sessionParser))
        {
        }

        public SessionSyncService(
            IRemoteSourceService remoteSources,
            INandPlanParser planParser,
            INandSessionParser sessionParser,
            INandTimingEngine timingEngine)
        {
            _remoteSources = remoteSources ?? throw new ArgumentNullException(nameof(remoteSources));
            _planParser = planParser ?? throw new ArgumentNullException(nameof(planParser));
            _sessionParser = sessionParser ?? throw new ArgumentNullException(nameof(sessionParser));
            _timingEngine = timingEngine ?? throw new ArgumentNullException(nameof(timingEngine));
        }

        public string ComputeInputFingerprint(WorkbenchStateModel state, IReadOnlyList<string> roots, string? stateDir = null)
        {
            var sources = new List<object>();
            if (state?.Settings != null)
            {
                foreach (RemoteSessionSource source in RemoteSessionSource.ReadFromSettings(state.Settings))
                {
                    sources.Add(new
                    {
                        id = source.Id ?? string.Empty,
                        name = source.Name ?? string.Empty,
                        uncRoot = source.UncRoot ?? string.Empty,
                        enabled = source.Enabled,
                        sameDirJson = source.SameDirJson,
                        user = source.User ?? string.Empty
                    });
                }
            }

            var tasks = new List<object>();
            if (state?.Tasks != null)
            {
                foreach (TaskModel task in state.Tasks)
                {
                    if (task == null || !string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal) || task.Binding == null)
                    {
                        continue;
                    }

                    NandBindingData b = NandBindingData.FromModel(task.Binding);
                    var segments = b.Segments.Select(seg => new
                    {
                        sessionPath = seg.SessionPath ?? string.Empty,
                        relation = seg.Relation ?? string.Empty,
                        json = seg.Json ?? string.Empty
                    }).ToList();

                    tasks.Add(new
                    {
                        id = task.Id ?? string.Empty,
                        title = task.Title ?? string.Empty,
                        due = task.Due ?? string.Empty,
                        done = task.Done,
                        archived = task.Archived == true,
                        autoSync = task.AutoSync,
                        die = b.Die ?? string.Empty,
                        script = b.Script ?? string.Empty,
                        planPath = b.PlanPath ?? string.Empty,
                        planHash = b.PlanHash ?? string.Empty,
                        segments,
                        lastEventTime = b.LastEventTime ?? string.Empty,
                        pending = b.Pending ?? string.Empty,
                        pendingSession = b.PendingSession ?? string.Empty,
                        pendingConflict = b.PendingConflict,
                        etaKind = b.EtaKind ?? string.Empty,
                        unknownStages = b.UnknownStages,
                        externalWaitSeconds = b.ExternalWaitSeconds
                    });
                }
            }

            var payload = new
            {
                timingVersion = NandTimingEngine.CurrentTimingVersion,
                stateDir = _remoteSources.GetPathKey(stateDir),
                roots = roots ?? Array.Empty<string>(),
                sources,
                tasks
            };

            string json = JsonSerializer.Serialize(payload, CompactJsonOptions);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
            return BitConverter.ToString(hash);
        }

        public SyncCacheData? LoadSyncCache(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                return null;
            }

            string target = Path.Combine(dir, "sync-cache.json");
            if (!File.Exists(target))
            {
                return null;
            }

            string raw;
            try
            {
                raw = File.ReadAllText(target, Encoding.UTF8);
            }
            catch
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(raw);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                int version = 0;
                if (root.TryGetProperty("version", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Number)
                {
                    vEl.TryGetInt32(out version);
                }

                if (version != CacheVersion)
                {
                    return null;
                }

                string scope = GetStringProp(root, "scope");
                string rootsDomain = GetStringProp(root, "rootsDomain");
                string bindingDomain = GetStringProp(root, "bindingDomain");

                var analyzed = new Dictionary<string, string>(StringComparer.Ordinal);
                if (root.TryGetProperty("analyzed", out JsonElement analyzedEl) && analyzedEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty prop in analyzedEl.EnumerateObject())
                    {
                        analyzed[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                            ? (prop.Value.GetString() ?? string.Empty)
                            : prop.Value.ToString();
                    }
                }

                var headers = new Dictionary<string, SyncHeaderCacheEntry>(StringComparer.Ordinal);
                if (root.TryGetProperty("headers", out JsonElement headersEl) && headersEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty prop in headersEl.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        JsonElement item = prop.Value;
                        DateTime? firstEvent = null;
                        string firstRaw = GetStringProp(item, "FirstEventTime");
                        if (!string.IsNullOrWhiteSpace(firstRaw) &&
                            DateTime.TryParse(firstRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsedDt))
                        {
                            firstEvent = parsedDt;
                        }

                        headers[prop.Name] = new SyncHeaderCacheEntry
                        {
                            Signature = GetStringProp(item, "Signature"),
                            Die = GetStringProp(item, "Die"),
                            Leaf = GetStringProp(item, "Leaf"),
                            FirstEventTime = firstEvent
                        };
                    }
                }

                return new SyncCacheData
                {
                    Version = CacheVersion,
                    Scope = scope,
                    RootsDomain = rootsDomain,
                    BindingDomain = bindingDomain,
                    Analyzed = analyzed,
                    Headers = headers
                };
            }
            catch
            {
                return null;
            }
        }

        public bool SaveSyncCache(string dir, SyncCacheData? cache, string scope = "")
        {
            if (string.IsNullOrWhiteSpace(dir) || cache == null)
            {
                return false;
            }

            var analyzed = cache.Analyzed ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var headers = new Dictionary<string, object>(StringComparer.Ordinal);
            if (cache.Headers != null)
            {
                foreach (KeyValuePair<string, SyncHeaderCacheEntry> kvp in cache.Headers)
                {
                    if (kvp.Value == null)
                    {
                        continue;
                    }

                    string firstText = kvp.Value.FirstEventTime.HasValue
                        ? kvp.Value.FirstEventTime.Value.ToString("o", CultureInfo.InvariantCulture)
                        : string.Empty;

                    headers[kvp.Key] = new
                    {
                        Signature = kvp.Value.Signature ?? string.Empty,
                        Die = kvp.Value.Die ?? string.Empty,
                        Leaf = kvp.Value.Leaf ?? string.Empty,
                        FirstEventTime = firstText
                    };
                }
            }

            var payload = new
            {
                version = CacheVersion,
                scope = !string.IsNullOrEmpty(scope) ? scope : (cache.Scope ?? string.Empty),
                rootsDomain = cache.RootsDomain ?? string.Empty,
                bindingDomain = cache.BindingDomain ?? string.Empty,
                analyzed,
                headers
            };

            string json = JsonSerializer.Serialize(payload, CompactJsonOptions);
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, "sync-cache.json");
            string tmp = target + ".tmp";
            try
            {
                byte[] bytes = Utf8NoBom.GetBytes(json);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(target))
                {
                    File.Replace(tmp, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmp, target);
                }

                return true;
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
        }

        public SyncContinuationCheckResult CheckContinuationCandidate(
            TaskModel task,
            NandSessionData session,
            DateTimeOffset now,
            IDictionary<string, NandPlanModel>? planCache = null,
            IDictionary<string, NandSessionData>? parsedSessions = null)
        {
            if (task == null || task.Binding == null || task.Done)
            {
                return Reject("待办已完成或缺少绑定");
            }

            if (session == null)
            {
                return Reject("session 无法读取");
            }

            NandBindingData binding = NandBindingData.FromModel(task.Binding);
            if (string.IsNullOrWhiteSpace(session.Die) ||
                !string.Equals(binding.Die, session.Die, StringComparison.Ordinal))
            {
                return Reject("Die 不一致");
            }

            string boundScript = SafeGetFileName(binding.Script);
            string candidateScript = SafeGetFileName(session.Script);
            if (string.IsNullOrWhiteSpace(candidateScript) ||
                !string.Equals(boundScript, candidateScript, StringComparison.OrdinalIgnoreCase))
            {
                return Reject("测试脚本不一致");
            }

            if (!session.FirstEventTime.HasValue || !session.LastEventTime.HasValue)
            {
                return Reject("session 没有有效首末事件时间");
            }

            string? candidatePlanPath;
            try
            {
                candidatePlanPath = _sessionParser.FindSessionPlanPath(session.ToHeader(), binding.PlanPath, string.Empty);
            }
            catch
            {
                candidatePlanPath = null;
            }

            if (string.IsNullOrWhiteSpace(candidatePlanPath) || !File.Exists(candidatePlanPath))
            {
                return Reject("找不到候选 session 对应的测试 JSON");
            }

            var internalPlanCache = new Dictionary<string, PlanCacheEntry>(StringComparer.Ordinal);
            NandPlanModel candidatePlan;
            try
            {
                candidatePlan = LoadPlanWithCache(candidatePlanPath, planCache, internalPlanCache);
            }
            catch
            {
                return Reject("候选测试 JSON 无法读取");
            }

            if (!string.Equals(candidatePlan.Sha256, binding.PlanHash, StringComparison.OrdinalIgnoreCase))
            {
                return Reject("候选测试 JSON 与原计划不一致");
            }

            SessionParseIndex index;
            try
            {
                index = NandSessionRecordParser.GetSessionRecords(session, candidatePlan);
            }
            catch (Exception ex)
            {
                return Reject("候选 session 无法建立步骤索引：" + ex.Message);
            }

            if (index.Records.Count == 0)
            {
                return Reject("候选 session 尚未命中任何计划步骤");
            }

            DateTime first = session.FirstEventTime.Value;
            DateTime last = session.LastEventTime.Value;
            if (last < first)
            {
                return Reject("候选 session 的首末事件时间无效");
            }

            if (string.IsNullOrWhiteSpace(binding.LastEventTime))
            {
                return Reject("原绑定缺少链尾时间");
            }

            if (!DateTimeOffset.TryParse(binding.LastEventTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset previousLastOffset))
            {
                return Reject("原绑定链尾时间无法解析");
            }

            if (first < previousLastOffset.LocalDateTime)
            {
                return Reject("候选 session 早于现有链尾，不能作为续跑段");
            }

            if (last > now.LocalDateTime.AddMinutes(5))
            {
                return Reject("候选 session 事件时间晚于当前时间");
            }

            NandTimingResult timing;
            try
            {
                var trialSegments = new List<NandSegmentInput>(binding.Segments.Count + 1);
                foreach (NandBindingSegment seg in binding.Segments)
                {
                    NandSessionData prevSession = LoadSessionWithCache(seg.SessionPath, parsedSessions);
                    NandPlanModel? segPlan = !string.IsNullOrEmpty(seg.Json)
                        ? LoadPlanWithCache(seg.Json, planCache, internalPlanCache)
                        : null;
                    trialSegments.Add(new NandSegmentInput
                    {
                        Session = prevSession,
                        Relation = string.IsNullOrEmpty(seg.Relation) ? "Continue" : seg.Relation,
                        Plan = segPlan
                    });
                }

                trialSegments.Add(new NandSegmentInput
                {
                    Session = session,
                    Relation = "Continue",
                    Plan = candidatePlan
                });

                timing = _timingEngine.CalculateTiming(
                    candidatePlan,
                    trialSegments,
                    now.LocalDateTime,
                    externalWaitMinutes: GetExternalWaitMinutes(binding));

                if (!timing.ParseTrusted)
                {
                    return new SyncContinuationCheckResult
                    {
                        Ok = false,
                        Reason = "候选 session 含无效日志字段",
                        Plan = candidatePlan
                    };
                }
            }
            catch (Exception ex)
            {
                return new SyncContinuationCheckResult
                {
                    Ok = false,
                    Reason = "候选 session 试算失败：" + ex.Message,
                    Plan = candidatePlan
                };
            }

            if (timing.Stages.Any(s => string.Equals(s.Status, "NeedsConfirm", StringComparison.Ordinal)))
            {
                return new SyncContinuationCheckResult
                {
                    Ok = false,
                    Reason = "候选 session 试算后存在待确认阶段",
                    Plan = candidatePlan
                };
            }

            int baselineUnknown = binding.UnknownStages.Count;
            if (timing.Unknown.Count > baselineUnknown)
            {
                return new SyncContinuationCheckResult
                {
                    Ok = false,
                    Reason = "候选 session 试算后未知阶段增加",
                    Plan = candidatePlan
                };
            }

            return new SyncContinuationCheckResult
            {
                Ok = true,
                Reason = string.Empty,
                Plan = candidatePlan,
                Timing = timing
            };
        }

        public Task<SyncRoundResult> RunSyncRoundAsync(
            IReadOnlyList<string> roots,
            string stateDir,
            WorkbenchStateModel stateSnapshot,
            SyncCacheData cacheSnapshot,
            DateTimeOffset now,
            string sourceFingerprint,
            long generation,
            CancellationToken cancellationToken = default)
        {
            if (stateSnapshot == null) throw new ArgumentNullException(nameof(stateSnapshot));
            if (cacheSnapshot == null) throw new ArgumentNullException(nameof(cacheSnapshot));

            WorkbenchStateModel workState = stateSnapshot.Clone();
            SyncCacheData workCache = cacheSnapshot.Clone();
            List<string> inputRoots = roots != null ? roots.ToList() : new List<string>();

            return Task.Run(
                () => RunSyncRoundCore(inputRoots, stateDir ?? string.Empty, workState, workCache, now, sourceFingerprint ?? string.Empty, generation, cancellationToken),
                cancellationToken);
        }

        public SyncApplyResult ApplySyncRound(
            ITaskStateCoordinator coordinator,
            SyncRoundResult round,
            IReadOnlyList<string> currentRoots,
            string currentStateDir,
            string currentFingerprint,
            long currentGeneration,
            ref SyncCacheData activeCache,
            ref string? activeCacheScope,
            ref DateTimeOffset lastSyncSaveUtc)
        {
            if (coordinator == null) throw new ArgumentNullException(nameof(coordinator));
            if (round == null) throw new ArgumentNullException(nameof(round));

            if (round.Generation != currentGeneration ||
                !string.Equals(round.SourceFingerprint, currentFingerprint, StringComparison.Ordinal) ||
                !string.Equals(round.StateDir, currentStateDir, StringComparison.Ordinal) ||
                !AreRootsEqual(round.Roots, currentRoots))
            {
                return new SyncApplyResult { IgnoredStale = true };
            }

            WorkbenchStateModel state = coordinator.State;
            string tasksSigBefore = ComputeTaskUiSignature(state);

            var beforePending = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string id in round.Pending.Keys)
            {
                TaskModel? task = FindTask(state, id);
                if (task?.Binding != null)
                {
                    NandBindingData b = NandBindingData.FromModel(task.Binding);
                    beforePending[id] = new { pending = b.Pending, pendingSession = b.PendingSession };
                }
            }

            Dictionary<string, RemoteSourceSyncStatus> currentStatusMap = RemoteSourceSyncStatus.ReadFromSettings(state.Settings);
            string beforeBusiness = JsonSerializer.Serialize(new
            {
                pending = beforePending,
                source = ComputeSourceStatusSignature(currentStatusMap),
                ok = state.LastSyncOk,
                messages = state.SyncMessages ?? new List<string>()
            }, CompactJsonOptions);

            // Deep backup of every task that may be touched, plus shown/status/sync metadata.
            var backupIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in round.Pending.Keys) backupIds.Add(id);
            foreach (string id in round.TaskUpdates.Keys) backupIds.Add(id);
            foreach (SyncCompletedEvent completed in round.Completed)
            {
                if (!string.IsNullOrEmpty(completed.TaskId)) backupIds.Add(completed.TaskId);
            }

            var taskBackups = new Dictionary<string, TaskBackup>(StringComparer.Ordinal);
            foreach (string id in backupIds)
            {
                TaskModel? task = FindTask(state, id);
                if (task == null) continue;
                taskBackups[id] = new TaskBackup
                {
                    Snapshot = task.Clone(),
                    BindingSnapshot = task.Binding?.Clone()
                };
            }

            var shownBackup = new Dictionary<string, string>(state.Shown, StringComparer.Ordinal);
            var sourceStatusBackup = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
            if (state.Settings.SyncSourceStatus != null)
            {
                foreach (KeyValuePair<string, System.Text.Json.JsonElement> kvp in state.Settings.SyncSourceStatus)
                {
                    sourceStatusBackup[kvp.Key] = kvp.Value.Clone();
                }
            }

            string? lastSyncBackup = state.LastSync;
            bool? lastSyncOkBackup = state.LastSyncOk;
            long lastUpdatedBackup = state.LastUpdated;
            var syncMessagesBackup = new List<string>(state.SyncMessages ?? new List<string>());

            bool businessChanged = state.LastSyncOk != round.Ok;
            bool sourceStatusChanged = false;

            foreach (RemoteSourceSyncStatus status in round.SourceResults)
            {
                currentStatusMap.TryGetValue(status.SourceId, out RemoteSourceSyncStatus? previous);
                if (IsSourceStatusChanged(previous, status))
                {
                    businessChanged = true;
                    sourceStatusChanged = true;
                }

                currentStatusMap[status.SourceId] = status.Clone();
            }

            RemoteSourceSyncStatus.WriteToSettings(state.Settings, currentStatusMap);

            int updatedCount = 0;
            foreach (KeyValuePair<string, SyncTaskUpdate> kvp in round.TaskUpdates)
            {
                TaskModel? task = FindTask(state, kvp.Key);
                if (task == null || task.Done || task.Binding == null)
                {
                    continue;
                }

                SyncTaskUpdate u = kvp.Value;
                bool fillDue = !task.AutoSync && string.IsNullOrWhiteSpace(task.Due) && !string.IsNullOrWhiteSpace(u.Due);
                bool clearProvisionalDue =
                    string.Equals(task.Binding.EtaKind, "provisional", StringComparison.Ordinal) &&
                    string.Equals(u.EtaKind, "provisional", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(task.Due) &&
                    string.IsNullOrWhiteSpace(u.Due);

                if (!task.AutoSync && !fillDue && !clearProvisionalDue)
                {
                    continue;
                }

                task.Due = u.Due;
                task.LastAutoUpdate = u.LastAutoUpdate;

                NandBindingData b = NandBindingData.FromModel(task.Binding);
                b.LastEventTime = u.LastEventTime;
                b.Eta = u.Eta;
                b.TimingVersion = u.TimingVersion;
                b.EtaKind = u.EtaKind;
                b.ProvisionalEta = u.ProvisionalEta;
                b.UnknownStages = u.UnknownStages != null ? new List<string>(u.UnknownStages) : new List<string>();
                b.KnownSeconds = u.KnownSeconds;
                b.ExternalWaitSeconds = u.ExternalWaitSeconds;
                b.ApplyTo(task.Binding);
                updatedCount++;
            }

            foreach (KeyValuePair<string, SyncPendingUpdate> kvp in round.Pending)
            {
                TaskModel? task = FindTask(state, kvp.Key);
                if (task == null || task.Done || task.Binding == null)
                {
                    continue;
                }

                SyncPendingUpdate p = kvp.Value;
                NandBindingData b = NandBindingData.FromModel(task.Binding);
                bool changed = false;

                if (!string.Equals(b.Pending, p.Pending, StringComparison.Ordinal) ||
                    !string.Equals(b.PendingSession, p.PendingSession, StringComparison.Ordinal) ||
                    b.PendingConflict != p.PendingConflict)
                {
                    b.Pending = p.Pending;
                    b.PendingSession = p.PendingSession;
                    b.PendingConflict = p.PendingConflict;
                    changed = true;
                }

                if (p.Segments != null)
                {
                    b.Segments = p.Segments.Select(s => s.Clone()).ToList();
                    changed = true;
                }

                if (changed)
                {
                    businessChanged = true;
                    b.ApplyTo(task.Binding);
                }
            }

            var messages = new List<string>(round.Notes);
            if (!round.Ok)
            {
                messages.Insert(0, !string.IsNullOrEmpty(round.Message) ? round.Message : (round.Error ?? "同步失败"));
            }
            else if (updatedCount > 0)
            {
                messages.Insert(0, $"本次更新了 {updatedCount} 项待办的截止状态");
            }

            if (!round.Ok && !string.Equals(string.Join("\n", messages), string.Join("\n", syncMessagesBackup), StringComparison.Ordinal))
            {
                businessChanged = true;
            }

            state.LastSync = round.CheckedAt;
            state.LastSyncOk = round.Ok;
            state.SyncMessages = messages;
            state.LastUpdated = updatedCount;

            var dispatch = new List<SyncCompletedEvent>();
            foreach (SyncCompletedEvent completed in round.Completed)
            {
                string? key = coordinator.RegisterNandCompletion(completed.TaskId, completed.Status, completed.LastEventTime);
                if (!string.IsNullOrEmpty(key))
                {
                    dispatch.Add(completed);
                    businessChanged = true;
                }

                if (string.Equals(completed.Status, TaskStatusNames.Done, StringComparison.Ordinal))
                {
                    TaskModel? task = FindTask(state, completed.TaskId);
                    if (taskBackups.TryGetValue(completed.TaskId, out TaskBackup? backup) &&
                        !string.Equals(task?.Binding?.CompletionDetectedAt, backup.BindingSnapshot?.CompletionDetectedAt, StringComparison.Ordinal))
                    {
                        businessChanged = true;
                    }
                }
            }

            var afterPending = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string id in round.Pending.Keys)
            {
                TaskModel? task = FindTask(state, id);
                if (task?.Binding != null)
                {
                    NandBindingData b = NandBindingData.FromModel(task.Binding);
                    afterPending[id] = new { pending = b.Pending, pendingSession = b.PendingSession };
                }
            }

            string afterBusiness = JsonSerializer.Serialize(new
            {
                pending = afterPending,
                source = ComputeSourceStatusSignature(currentStatusMap),
                ok = state.LastSyncOk,
                messages = state.SyncMessages
            }, CompactJsonOptions);

            bool needsSave = updatedCount > 0 ||
                             businessChanged ||
                             round.Completed.Count > 0 ||
                             round.AutoMerged.Count > 0 ||
                             !string.Equals(beforeBusiness, afterBusiness, StringComparison.Ordinal) ||
                             lastSyncSaveUtc == DateTimeOffset.MinValue ||
                             (DateTimeOffset.UtcNow - lastSyncSaveUtc).TotalMinutes >= 30.0;

            try
            {
                if (needsSave)
                {
                    coordinator.Save();
                    lastSyncSaveUtc = DateTimeOffset.UtcNow;
                }
            }
            catch (Exception ex)
            {
                // Restore every modified object IN PLACE to preserve UI and caller references.
                state.Shown.Clear();
                foreach (KeyValuePair<string, string> kvp in shownBackup)
                {
                    state.Shown[kvp.Key] = kvp.Value;
                }

                foreach (KeyValuePair<string, TaskBackup> kvp in taskBackups)
                {
                    TaskModel? task = FindTask(state, kvp.Key);
                    if (task == null) continue;
                    RestoreTaskInPlace(task, kvp.Value);
                }

                state.Settings.SyncSourceStatus ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                state.Settings.SyncSourceStatus.Clear();
                foreach (KeyValuePair<string, JsonElement> kvp in sourceStatusBackup)
                {
                    state.Settings.SyncSourceStatus[kvp.Key] = kvp.Value;
                }

                state.LastSync = lastSyncBackup;
                state.LastSyncOk = lastSyncOkBackup;
                state.LastUpdated = 0;
                state.SyncMessages = new List<string> { "同步结果保存失败，已回滚本轮修改：" + ex.Message };

                return new SyncApplyResult
                {
                    SaveFailed = true,
                    TaskStateChanged = false,
                    SourceStatusChanged = false,
                    UpdatedTaskCount = 0,
                    ErrorMessage = ex.Message
                };
            }

            if (round.UpdatedCache != null)
            {
                activeCache = round.UpdatedCache;
            }

            try
            {
                SaveSyncCache(currentStateDir, activeCache, activeCacheScope ?? string.Empty);
            }
            catch
            {
                // Cache persistence failure never rolls back already-saved task state.
            }

            var notifications = new List<ReminderNotificationItem>(dispatch.Count);
            foreach (SyncCompletedEvent completed in dispatch)
            {
                bool likelyDone = string.Equals(completed.Status, "LikelyDone", StringComparison.Ordinal);
                string timeText = completed.LastEventTime;
                if (DateTime.TryParse(completed.LastEventTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
                {
                    timeText = dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }

                notifications.Add(new ReminderNotificationItem
                {
                    TaskId = completed.TaskId,
                    Title = likelyDone ? "疑似已完成" : "测试已完成",
                    TaskTitle = completed.Title,
                    Detail = likelyDone
                        ? $"全部步骤已执行且循环达标，仅最后一步缺完成标记\n最后记录：{timeText}"
                        : $"最后记录：{timeText}",
                    Status = completed.Status,
                    CreatedAt = DateTimeOffset.Now
                });
            }

            string tasksSigAfter = ComputeTaskUiSignature(state);
            return new SyncApplyResult
            {
                IgnoredStale = false,
                SaveFailed = false,
                TaskStateChanged = !string.Equals(tasksSigBefore, tasksSigAfter, StringComparison.Ordinal),
                SourceStatusChanged = sourceStatusChanged,
                UpdatedTaskCount = updatedCount,
                CompletionNotifications = notifications
            };
        }

        private SyncRoundResult RunSyncRoundCore(
            List<string> inputRoots,
            string stateDir,
            WorkbenchStateModel state,
            SyncCacheData cache,
            DateTimeOffset now,
            string sourceFingerprint,
            long generation,
            CancellationToken cancellationToken)
        {
            string checkedAt = now.ToString("o", CultureInfo.InvariantCulture);
            var scanRoots = inputRoots
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var notes = new List<string>();
            var candidates = new List<SyncCandidateEvent>();
            var completed = new List<SyncCompletedEvent>();
            var autoMerged = new List<SyncAutoMergedEvent>();
            var updated = new List<string>();
            var taskUpdates = new Dictionary<string, SyncTaskUpdate>(StringComparer.Ordinal);
            var pendingUpdates = new Dictionary<string, SyncPendingUpdate>(StringComparer.Ordinal);

            RemoteMirrorResult mirror = _remoteSources.RunMirror(scanRoots.Count > 0 ? scanRoots[0] : null, state, now);
            notes.AddRange(mirror.Notes);

            if (scanRoots.Count == 0)
            {
                return new SyncRoundResult
                {
                    Ok = false,
                    Message = "尚未设置统一日志目录",
                    CheckedAt = checkedAt,
                    Notes = notes,
                    SourceResults = mirror.SourceResults,
                    Roots = scanRoots,
                    StateDir = stateDir,
                    SourceFingerprint = sourceFingerprint,
                    Generation = generation,
                    UpdatedCache = cache
                };
            }

            var boundPaths = new HashSet<string>(StringComparer.Ordinal);
            var activePaths = new HashSet<string>(StringComparer.Ordinal);
            var chainTails = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            var activeTasks = new List<(TaskModel Task, NandBindingData OriginalBinding, NandBindingData WorkingBinding)>();
            var bindingsByDie = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.Ordinal);

            foreach (TaskModel task in state.Tasks)
            {
                if (task == null || !string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal) || task.Binding == null)
                {
                    continue;
                }

                NandBindingData b = NandBindingData.FromModel(task.Binding);
                NandBindingData originalBinding = NandBindingData.FromModel(task.Binding);
                bool invalidSegment = false;

                foreach (NandBindingSegment seg in b.Segments)
                {
                    if (seg == null || string.IsNullOrWhiteSpace(seg.SessionPath))
                    {
                        invalidSegment = true;
                        continue;
                    }

                    string key = _remoteSources.GetPathKey(seg.SessionPath);
                    if (key.Length == 0) continue;
                    boundPaths.Add(key);
                    if (!task.Done) activePaths.Add(key);
                }

                if (task.Done) continue;

                if (invalidSegment)
                {
                    pendingUpdates[task.Id] = new SyncPendingUpdate
                    {
                        Pending = "needsConfirm",
                        PendingSession = b.PendingSession,
                        PendingConflict = b.PendingConflict
                    };
                    notes.Add($"《{task.Title}》：绑定 session 记录无效，已保留原 ETA并待确认");
                    continue;
                }

                activeTasks.Add((task, originalBinding, b));
                if (!string.IsNullOrWhiteSpace(b.LastEventTime) &&
                    DateTimeOffset.TryParse(b.LastEventTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset tail))
                {
                    chainTails[task.Id] = tail.LocalDateTime;
                }

                string die = b.Die ?? string.Empty;
                string leaf = SafeGetFileName(b.Script);
                if (die.Length == 0 || leaf.Length == 0) continue;
                if (!bindingsByDie.TryGetValue(die, out Dictionary<string, List<string>>? byLeaf))
                {
                    byLeaf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    bindingsByDie[die] = byLeaf;
                }

                if (!byLeaf.TryGetValue(leaf, out List<string>? taskIds))
                {
                    taskIds = new List<string>();
                    byLeaf[leaf] = taskIds;
                }

                taskIds.Add(task.Id);
            }

            string rootsDomain = JsonSerializer.Serialize(scanRoots, CompactJsonOptions);
            string bindingDomain = ComputeInputFingerprint(state, scanRoots);

            var headers = new Dictionary<string, SyncHeaderCacheEntry>(StringComparer.Ordinal);
            var analyzed = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.Equals(cache.RootsDomain, rootsDomain, StringComparison.Ordinal))
            {
                foreach (KeyValuePair<string, SyncHeaderCacheEntry> kvp in cache.Headers)
                {
                    headers[kvp.Key] = kvp.Value.Clone();
                }

                if (string.Equals(cache.BindingDomain, bindingDomain, StringComparison.Ordinal))
                {
                    foreach (KeyValuePair<string, string> kvp in cache.Analyzed)
                    {
                        analyzed[kvp.Key] = kvp.Value;
                    }
                }
            }

            var files = new List<string>();
            var fileKeys = new HashSet<string>(StringComparer.Ordinal);
            int accessible = 0;
            bool enumerationComplete = true;
            bool scanOk = true;
            string? scanMessage = null;

            foreach (string scanRoot in scanRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!SafeDirectoryExists(scanRoot))
                {
                    scanOk = false;
                    enumerationComplete = false;
                    notes.Add($"无法访问日志目录：{scanRoot}（已保留上次 ETA）");
                    continue;
                }

                try
                {
                    using IEnumerator<string> probe = Directory.EnumerateFileSystemEntries(scanRoot).GetEnumerator();
                    _ = probe.MoveNext();
                    accessible++;
                }
                catch
                {
                    scanOk = false;
                    enumerationComplete = false;
                    notes.Add($"无法访问日志目录：{scanRoot}（已保留上次 ETA）");
                    continue;
                }

                if (activeTasks.Count == 0) continue;

                var stack = new Stack<string>();
                stack.Push(scanRoot);
                while (stack.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string dir = stack.Pop();
                    try
                    {
                        foreach (string f in Directory.EnumerateFiles(dir, "session*.dat", SearchOption.TopDirectoryOnly))
                        {
                            string key = _remoteSources.GetPathKey(f);
                            if (fileKeys.Add(key))
                            {
                                files.Add(f);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        enumerationComplete = false;
                        notes.Add("部分子目录无法访问：" + ex.Message);
                    }

                    try
                    {
                        foreach (string sub in Directory.EnumerateDirectories(dir))
                        {
                            try
                            {
                                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                                stack.Push(sub);
                            }
                            catch (Exception ex)
                            {
                                enumerationComplete = false;
                                notes.Add("部分子目录无法访问：" + ex.Message);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        enumerationComplete = false;
                        notes.Add("部分子目录无法访问：" + ex.Message);
                    }
                }
            }

            if (accessible == 0)
            {
                return new SyncRoundResult
                {
                    Ok = false,
                    Message = "所有日志目录均无法访问，已保留上次 ETA",
                    CheckedAt = checkedAt,
                    Notes = notes,
                    SourceResults = mirror.SourceResults,
                    Roots = scanRoots,
                    StateDir = stateDir,
                    SourceFingerprint = sourceFingerprint,
                    Generation = generation,
                    UpdatedCache = cache
                };
            }

            if (!scanOk && string.IsNullOrEmpty(scanMessage))
            {
                scanMessage = "部分日志目录无法访问；已扫描可访问目录";
            }

            if (activeTasks.Count == 0)
            {
                bool okNoActive = scanOk && mirror.Ok;
                return new SyncRoundResult
                {
                    Ok = okNoActive,
                    Message = scanMessage ?? (!mirror.Ok ? notes.FirstOrDefault() : null),
                    CheckedAt = checkedAt,
                    Notes = notes,
                    SourceResults = mirror.SourceResults,
                    Roots = scanRoots,
                    StateDir = stateDir,
                    SourceFingerprint = sourceFingerprint,
                    Generation = generation,
                    UpdatedCache = cache
                };
            }

            int scanned = files.Count;
            int changedCount = 0;

            var taskCandidates = new Dictionary<string, List<(string Key, string Path)>>(StringComparer.Ordinal);
            var taskCandidateKeys = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var pathTasks = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            void AddCandidate(string taskId, string path, string key)
            {
                if (!taskCandidateKeys.TryGetValue(taskId, out HashSet<string>? keys))
                {
                    keys = new HashSet<string>(StringComparer.Ordinal);
                    taskCandidateKeys[taskId] = keys;
                    taskCandidates[taskId] = new List<(string, string)>();
                }

                if (keys.Add(key))
                {
                    taskCandidates[taskId].Add((key, path));
                }

                if (!pathTasks.TryGetValue(key, out HashSet<string>? ids))
                {
                    ids = new HashSet<string>(StringComparer.Ordinal);
                    pathTasks[key] = ids;
                }

                ids.Add(taskId);
            }

            foreach ((TaskModel task, _, NandBindingData b) in activeTasks)
            {
                string pendingPath = b.PendingSession ?? string.Empty;
                string key = _remoteSources.GetPathKey(pendingPath);
                if (key.Length == 0 || boundPaths.Contains(key)) continue;
                AddCandidate(task.Id, pendingPath, key);
            }

            var changed = new Dictionary<string, string>(StringComparer.Ordinal);
            var retry = new Dictionary<string, int>(StringComparer.Ordinal);
            var planCache = new Dictionary<string, PlanCacheEntry>(StringComparer.Ordinal);
            var publicPlanCache = new Dictionary<string, NandPlanModel>(StringComparer.OrdinalIgnoreCase);
            bool candidateCoverageComplete = enumerationComplete;

            foreach (string f in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = _remoteSources.GetPathKey(f);
                if (boundPaths.Contains(key))
                {
                    if (!activePaths.Contains(key)) continue;
                    string sig;
                    try
                    {
                        sig = _remoteSources.GetFileSignature(f, probeOpenHandle: true);
                    }
                    catch
                    {
                        analyzed.Remove(key);
                        continue;
                    }

                    if (!analyzed.TryGetValue(key, out string? existingSig) || !string.Equals(existingSig, sig, StringComparison.Ordinal))
                    {
                        changed[key] = sig;
                        changedCount++;
                    }

                    continue;
                }

                if (bindingsByDie.Count == 0) continue;

                SyncHeaderCacheEntry? entry;
                try
                {
                    string sig = _remoteSources.GetFileSignature(f);
                    if (!headers.TryGetValue(key, out entry) || !string.Equals(entry.Signature, sig, StringComparison.Ordinal))
                    {
                        NandSessionHeader head = _sessionParser.ReadHeader(f);
                        entry = new SyncHeaderCacheEntry
                        {
                            Signature = sig,
                            Die = head.Die ?? string.Empty,
                            Leaf = SafeGetFileName(head.Script),
                            FirstEventTime = head.FirstEventTime
                        };
                        headers[key] = entry;
                        changedCount++;
                    }
                }
                catch
                {
                    headers.Remove(key);
                    candidateCoverageComplete = false;
                    notes.Add($"无法读取日志头：{f}");
                    continue;
                }

                if (bindingsByDie.TryGetValue(entry.Die, out Dictionary<string, List<string>>? byScript) &&
                    byScript.TryGetValue(entry.Leaf, out List<string>? matchingTaskIds))
                {
                    foreach (string taskId in matchingTaskIds)
                    {
                        if (entry.FirstEventTime.HasValue &&
                            chainTails.TryGetValue(taskId, out DateTime tailTime) &&
                            entry.FirstEventTime.Value < tailTime)
                        {
                            continue;
                        }

                        AddCandidate(taskId, f, key);
                    }
                }
            }

            if (enumerationComplete)
            {
                foreach (string key in headers.Keys.ToList())
                {
                    if (!fileKeys.Contains(key) || boundPaths.Contains(key))
                    {
                        headers.Remove(key);
                    }
                }

                foreach (string key in analyzed.Keys.ToList())
                {
                    if (!fileKeys.Contains(key) || !activePaths.Contains(key))
                    {
                        analyzed.Remove(key);
                    }
                }
            }

            foreach ((TaskModel task, NandBindingData originalBinding, NandBindingData b) in activeTasks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Fresh per-task session cache so previous task's raw session text can be garbage-collected immediately.
                var parsed = new Dictionary<string, NandSessionData>(StringComparer.Ordinal);
                var taskChanged = new List<string>();
                foreach (NandBindingSegment seg in b.Segments)
                {
                    string key = _remoteSources.GetPathKey(seg.SessionPath);
                    if (changed.ContainsKey(key))
                    {
                        taskChanged.Add(key);
                        retry.TryGetValue(key, out int rCount);
                        retry[key] = rCount + 1;
                    }
                }

                string taskId = task.Id;
                string title = task.Title;
                bool segmentsModified = false;

                void EmitPendingIfChanged()
                {
                    bool pendingDiff =
                        !string.Equals(originalBinding.Pending, b.Pending, StringComparison.Ordinal) ||
                        !string.Equals(originalBinding.PendingSession, b.PendingSession, StringComparison.Ordinal) ||
                        originalBinding.PendingConflict != b.PendingConflict;
                    if (pendingDiff || segmentsModified)
                    {
                        pendingUpdates[taskId] = new SyncPendingUpdate
                        {
                            Pending = b.Pending,
                            PendingSession = b.PendingSession,
                            PendingConflict = b.PendingConflict,
                            Segments = segmentsModified ? b.Segments.Select(s => s.Clone()).ToList() : null
                        };
                    }
                }

                DateTime prevLast = DateTime.MinValue;
                if (!string.IsNullOrWhiteSpace(b.LastEventTime))
                {
                    if (!DateTimeOffset.TryParse(b.LastEventTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset prevLastOffset))
                    {
                        b.Pending = "needsConfirm";
                        notes.Add($"《{title}》：原绑定的最后记录时间无效，已保留原任务并待确认");
                        EmitPendingIfChanged();
                        continue;
                    }

                    prevLast = prevLastOffset.LocalDateTime;
                }

                List<string> candidatePaths = taskCandidates.TryGetValue(taskId, out List<(string Key, string Path)>? cList)
                    ? cList.Select(c => c.Path).ToList()
                    : new List<string>();

                bool hasConflict = candidatePaths.Count > 1;
                if (candidatePaths.Count == 1)
                {
                    string singleKey = _remoteSources.GetPathKey(candidatePaths[0]);
                    hasConflict = pathTasks.TryGetValue(singleKey, out HashSet<string>? pIds) && pIds.Count > 1;
                }

                if (hasConflict)
                {
                    b.PendingConflict = true;
                }

                string? planHash = null;
                if (!string.IsNullOrEmpty(b.PlanPath))
                {
                    try
                    {
                        planHash = LoadPlanEntry(b.PlanPath, planCache, parse: false).Sha256;
                    }
                    catch
                    {
                        planHash = null;
                    }
                }

                if (!string.Equals(planHash, b.PlanHash, StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add($"《{title}》：测试 JSON 已变更或不可读，待确认，已保留原 ETA");
                    b.Pending = "planChanged";
                    EmitPendingIfChanged();
                    continue;
                }

                bool touched = taskChanged.Count > 0 ||
                               string.Equals(b.Pending, "planChanged", StringComparison.Ordinal) ||
                               string.Equals(b.Pending, "missing", StringComparison.Ordinal);

                bool missing = b.Segments.Any(seg => !SafeFileExists(seg.SessionPath));
                if (missing)
                {
                    notes.Add($"《{title}》：绑定的 session 文件不存在，已保留原 ETA");
                    b.Pending = "missing";
                    EmitPendingIfChanged();
                    continue;
                }

                List<NandBindingSegment> originalSegments = b.Segments.Select(s => s.Clone()).ToList();
                if (!string.IsNullOrEmpty(b.PendingSession) && boundPaths.Contains(_remoteSources.GetPathKey(b.PendingSession)))
                {
                    b.PendingSession = null;
                }

                if (!candidateCoverageComplete &&
                    (b.PendingConflict || string.Equals(b.Pending, "needsConfirm", StringComparison.Ordinal)))
                {
                    if (!hasConflict)
                    {
                        notes.Add($"《{title}》：候选目录或日志暂不完整，保留上次待确认状态");
                        EmitPendingIfChanged();
                        continue;
                    }
                }
                else if (!hasConflict && b.PendingConflict)
                {
                    b.PendingConflict = false;
                }

                if (!candidateCoverageComplete && candidatePaths.Count > 0 && !hasConflict)
                {
                    notes.Add($"《{title}》：候选覆盖不完整，暂不自动并入新 session；目录恢复后将重试");
                    candidatePaths.Clear();
                }

                if (candidatePaths.Count > 1)
                {
                    b.Pending = "needsConfirm";
                    b.PendingSession = candidatePaths[0];
                    const string reason = "发现多个同 Die、同脚本的候选 session，需人工确认";
                    candidates.Add(new SyncCandidateEvent { TaskId = taskId, Path = candidatePaths[0], Die = b.Die ?? string.Empty, Reason = reason });
                    notes.Add($"《{title}》：{reason}，已保留原 ETA");
                    EmitPendingIfChanged();
                    continue;
                }

                SyncContinuationCheckResult? candidateResult = null;
                if (candidatePaths.Count == 1)
                {
                    string candidatePath = candidatePaths[0];
                    string candidateKey = _remoteSources.GetPathKey(candidatePath);
                    if (pathTasks.TryGetValue(candidateKey, out HashSet<string>? owners) && owners.Count != 1)
                    {
                        const string reason = "候选 session 同时匹配多个待办，需人工确认";
                        b.Pending = "needsConfirm";
                        b.PendingSession = candidatePath;
                        candidates.Add(new SyncCandidateEvent { TaskId = taskId, Path = candidatePath, Die = b.Die ?? string.Empty, Reason = reason });
                        notes.Add($"《{title}》：{reason}，已保留原 ETA");
                        EmitPendingIfChanged();
                        continue;
                    }

                    try
                    {
                        // Refresh snapshot task binding before candidate check.
                        b.ApplyTo(task.Binding!);
                        NandSessionData session = LoadSessionWithCache(candidatePath, parsed);
                        candidateResult = CheckContinuationCandidate(task, session, now, publicPlanCache, parsed);
                    }
                    catch (Exception ex)
                    {
                        candidateResult = Reject("待确认 session 无法读取：" + ex.Message);
                    }

                    if (!candidateResult.Ok)
                    {
                        b.Pending = "needsConfirm";
                        b.PendingSession = candidatePath;
                        candidates.Add(new SyncCandidateEvent { TaskId = taskId, Path = candidatePath, Die = b.Die ?? string.Empty, Reason = candidateResult.Reason });
                        notes.Add($"《{title}》：候选 session 未通过校验（{candidateResult.Reason}），已保留原 ETA");
                        EmitPendingIfChanged();
                        continue;
                    }

                    b.Segments.Add(new NandBindingSegment
                    {
                        SessionPath = candidatePath,
                        Relation = "Continue",
                        Json = candidateResult.Plan!.Path
                    });
                    b.PendingSession = null;
                    segmentsModified = true;
                    boundPaths.Add(candidateKey);
                    touched = true;
                    autoMerged.Add(new SyncAutoMergedEvent { TaskId = taskId, Path = candidatePath, Die = b.Die ?? string.Empty });
                    notes.Add($"《{title}》：已自动并入同 Die、同计划的续跑 session：{candidatePath}");
                }

                if (!touched)
                {
                    EmitPendingIfChanged();
                    continue;
                }

                NandTimingResult timing;
                if (candidatePaths.Count == 1 && candidateResult?.Timing != null)
                {
                    timing = candidateResult.Timing;
                }
                else
                {
                    try
                    {
                        NandPlanModel plan = LoadPlanEntry(b.PlanPath!, planCache, parse: true).Plan!;
                        if (!string.Equals(plan.Sha256, b.PlanHash, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException("测试 JSON 在扫描期间已变化");
                        }

                        var timingSegments = new List<NandSegmentInput>(b.Segments.Count);
                        foreach (NandBindingSegment seg in b.Segments)
                        {
                            NandSessionData s = LoadSessionWithCache(seg.SessionPath, parsed);
                            NandPlanModel? segPlan = !string.IsNullOrEmpty(seg.Json)
                                ? LoadPlanEntry(seg.Json, planCache, parse: true).Plan
                                : null;
                            timingSegments.Add(new NandSegmentInput
                            {
                                Session = s,
                                Relation = string.IsNullOrEmpty(seg.Relation) ? "Continue" : seg.Relation,
                                Plan = segPlan
                            });
                        }

                        timing = _timingEngine.CalculateTiming(
                            plan,
                            timingSegments,
                            now.LocalDateTime,
                            externalWaitMinutes: GetExternalWaitMinutes(b));
                    }
                    catch (Exception ex)
                    {
                        notes.Add($"《{title}》：重新计算失败，已保留原 ETA（{ex.Message}）");
                        EmitPendingIfChanged();
                        continue;
                    }
                }

                if (!timing.ParseTrusted)
                {
                    b.Segments = originalSegments;
                    segmentsModified = false;
                    b.Pending = "needsConfirm";
                    if (candidatePaths.Count == 1)
                    {
                        b.PendingSession = candidatePaths[0];
                    }

                    autoMerged.RemoveAll(a => string.Equals(a.TaskId, taskId, StringComparison.Ordinal));
                    if (timing.ParseDiagnostics.Count > 0)
                    {
                        foreach (string d in timing.ParseDiagnostics)
                        {
                            notes.Add($"《{title}》：日志字段无效，已保留原 ETA（{d}）");
                        }
                    }
                    else
                    {
                        notes.Add($"《{title}》：日志字段无效，已保留原 ETA并待确认");
                    }

                    EmitPendingIfChanged();
                    continue;
                }

                foreach (string key in taskChanged)
                {
                    retry[key] = retry[key] - 1;
                }

                if (string.Equals(b.Pending, "planChanged", StringComparison.Ordinal) ||
                    string.Equals(b.Pending, "missing", StringComparison.Ordinal))
                {
                    b.Pending = null;
                }

                if (string.Equals(b.Pending, "needsConfirm", StringComparison.Ordinal) &&
                    string.IsNullOrEmpty(b.PendingSession) &&
                    !b.PendingConflict)
                {
                    b.Pending = null;
                }

                bool legacyCleared = false;
                if (IsProvisional(b) && !string.IsNullOrWhiteSpace(task.Due))
                {
                    task.Due = null;
                    b.Eta = null;
                    b.ProvisionalEta = null;
                    legacyCleared = true;
                    if (!updated.Contains(taskId, StringComparer.Ordinal))
                    {
                        updated.Add(taskId);
                    }

                    notes.Add($"《{title}》：临时 ETA 不写入截止时间，已清空原临时时间");
                }

                int previousVersion = b.TimingVersion ?? 0;
                bool upgrade = task.AutoSync && previousVersion < timing.TimingVersion;
                if (!timing.LastEventTime.HasValue ||
                    timing.LastEventTime.Value < prevLast ||
                    (timing.LastEventTime.Value == prevLast && !upgrade))
                {
                    if (legacyCleared)
                    {
                        taskUpdates[taskId] = BuildTaskUpdate(task.Due, task.LastAutoUpdate, b);
                    }

                    notes.Add($"《{title}》：没有新的有效进度，已保留原 ETA");
                    EmitPendingIfChanged();
                    continue;
                }

                if (string.Equals(timing.Status, "Done", StringComparison.Ordinal) ||
                    string.Equals(timing.Status, "LikelyDone", StringComparison.Ordinal))
                {
                    completed.Add(new SyncCompletedEvent
                    {
                        TaskId = taskId,
                        Title = title,
                        Status = timing.Status,
                        LastEventTime = timing.LastEventTime.Value.ToString("o", CultureInfo.InvariantCulture)
                    });

                    if (string.Equals(timing.Status, "LikelyDone", StringComparison.Ordinal))
                    {
                        b.Pending = "likelyDone";
                        if (legacyCleared)
                        {
                            taskUpdates[taskId] = BuildTaskUpdate(task.Due, task.LastAutoUpdate, b);
                        }

                        notes.Add($"《{title}》：疑似已完成（全部步骤已执行且循环达标，仅最后一步缺完成标记）");
                        EmitPendingIfChanged();
                        continue;
                    }
                }

                bool provisional = string.Equals(timing.Status, "Partial", StringComparison.Ordinal) && timing.ProvisionalEta.HasValue;
                if (!timing.Complete && !provisional)
                {
                    b.Pending = "incomplete";
                    if (legacyCleared)
                    {
                        taskUpdates[taskId] = BuildTaskUpdate(task.Due, task.LastAutoUpdate, b);
                    }

                    notes.Add($"《{title}》：新进度尚不能得到 ETA（未知：{string.Join("、", timing.Unknown)}），已保留原截止时间");
                    EmitPendingIfChanged();
                    continue;
                }

                if (!task.AutoSync)
                {
                    b.Pending = timing.Complete ? null : "incomplete";
                    if (timing.Complete && string.IsNullOrWhiteSpace(task.Due) && timing.Eta.HasValue)
                    {
                        string dueIso = ToOffsetIso(timing.Eta.Value);
                        task.Due = dueIso;
                        task.LastAutoUpdate = checkedAt;
                        b.Eta = dueIso;
                        b.EtaKind = "final";
                        b.ProvisionalEta = null;
                        b.UnknownStages = new List<string>();
                        b.TimingVersion = timing.TimingVersion;
                        b.LastEventTime = timing.LastEventTime.Value.ToString("o", CultureInfo.InvariantCulture);
                        b.KnownSeconds = timing.KnownSeconds;
                        b.ExternalWaitSeconds = timing.ExternalWaitSeconds;
                        taskUpdates[taskId] = BuildTaskUpdate(task.Due, task.LastAutoUpdate, b);
                        if (!updated.Contains(taskId, StringComparer.Ordinal))
                        {
                            updated.Add(taskId);
                        }

                        notes.Add($"《{title}》：数据已补齐，已写入截止时间");
                        EmitPendingIfChanged();
                        continue;
                    }

                    if (legacyCleared)
                    {
                        taskUpdates[taskId] = BuildTaskUpdate(task.Due, task.LastAutoUpdate, b);
                    }

                    notes.Add($"《{title}》：自动同步已停用，保留手工设定的截止时间");
                    EmitPendingIfChanged();
                    continue;
                }

                if (timing.Complete && timing.Eta.HasValue)
                {
                    string dueIso = ToOffsetIso(timing.Eta.Value);
                    task.Due = dueIso;
                    b.Eta = dueIso;
                    b.EtaKind = "final";
                    b.ProvisionalEta = null;
                    b.UnknownStages = new List<string>();
                    b.Pending = null;
                }
                else if (IsProvisional(b))
                {
                    task.Due = null;
                    b.Eta = null;
                    b.EtaKind = "provisional";
                    b.ProvisionalEta = null;
                    b.UnknownStages = new List<string>(timing.Unknown);
                    b.Pending = "incomplete";
                }
                else
                {
                    b.Pending = "incomplete";
                    if (legacyCleared)
                    {
                        taskUpdates[taskId] = BuildTaskUpdate(task.Due, task.LastAutoUpdate, b);
                    }

                    notes.Add($"《{title}》：新进度仍缺少未知阶段（{string.Join("、", timing.Unknown)}），保留原最终 ETA");
                    EmitPendingIfChanged();
                    continue;
                }

                task.LastAutoUpdate = checkedAt;
                b.TimingVersion = timing.TimingVersion;
                b.LastEventTime = timing.LastEventTime.Value.ToString("o", CultureInfo.InvariantCulture);
                b.KnownSeconds = timing.KnownSeconds;
                b.ExternalWaitSeconds = timing.ExternalWaitSeconds;
                taskUpdates[taskId] = BuildTaskUpdate(task.Due, task.LastAutoUpdate, b);
                if (!updated.Contains(taskId, StringComparer.Ordinal))
                {
                    updated.Add(taskId);
                }

                EmitPendingIfChanged();
            }

            foreach (KeyValuePair<string, string> kvp in changed)
            {
                retry.TryGetValue(kvp.Key, out int remainingRetries);
                if (remainingRetries == 0)
                {
                    analyzed[kvp.Key] = kvp.Value;
                }
                else
                {
                    analyzed.Remove(kvp.Key);
                }
            }

            var updatedCache = new SyncCacheData
            {
                Version = CacheVersion,
                Scope = cache.Scope ?? string.Empty,
                RootsDomain = rootsDomain,
                BindingDomain = bindingDomain,
                Analyzed = analyzed,
                Headers = headers
            };

            bool overallOk = scanOk && mirror.Ok;
            return new SyncRoundResult
            {
                Ok = overallOk,
                Message = scanMessage ?? (!mirror.Ok ? notes.FirstOrDefault() : null),
                CheckedAt = checkedAt,
                Scanned = scanned,
                Changed = changedCount,
                Updated = updated,
                Notes = notes,
                Candidates = candidates,
                Completed = completed,
                AutoMerged = autoMerged,
                SourceResults = mirror.SourceResults,
                TaskUpdates = taskUpdates,
                Pending = pendingUpdates,
                Roots = scanRoots,
                StateDir = stateDir,
                SourceFingerprint = sourceFingerprint,
                Generation = generation,
                UpdatedCache = updatedCache
            };
        }

        private PlanCacheEntry LoadPlanEntry(string path, Dictionary<string, PlanCacheEntry> planCache, bool parse)
        {
            string key = _remoteSources.GetPathKey(path);
            if (key.Length == 0)
            {
                throw new InvalidOperationException("没有测试 JSON 路径");
            }

            string sig = _remoteSources.GetFileSignature(path);
            if (!planCache.TryGetValue(key, out PlanCacheEntry? entry) || !string.Equals(entry.Signature, sig, StringComparison.Ordinal))
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (!string.Equals(sig, _remoteSources.GetFileSignature(path), StringComparison.Ordinal))
                {
                    throw new IOException($"读取期间测试 JSON 已变化：{path}");
                }

                entry = new PlanCacheEntry
                {
                    Signature = sig,
                    Sha256 = NandPlanParser.ComputeBytesSha256(bytes),
                    Bytes = bytes
                };
                planCache[key] = entry;
            }

            if (parse && entry.Plan == null)
            {
                try
                {
                    entry.Plan = _planParser.ParsePlan(path, entry.Bytes, entry.Sha256);
                }
                catch
                {
                    planCache.Remove(key);
                    throw;
                }

                entry.Bytes = null;
            }

            return entry;
        }

        private NandPlanModel LoadPlanWithCache(
            string path,
            IDictionary<string, NandPlanModel>? externalCache,
            Dictionary<string, PlanCacheEntry> internalCache)
        {
            string key = _remoteSources.GetPathKey(path);
            if (externalCache != null && externalCache.TryGetValue(key, out NandPlanModel? cached))
            {
                return cached;
            }

            NandPlanModel parsed = LoadPlanEntry(path, internalCache, parse: true).Plan!;
            if (externalCache != null)
            {
                externalCache[key] = parsed;
            }

            return parsed;
        }

        private NandSessionData LoadSessionWithCache(string path, IDictionary<string, NandSessionData>? parsed)
        {
            string key = _remoteSources.GetPathKey(path);
            if (parsed != null && parsed.TryGetValue(key, out NandSessionData? existing))
            {
                return existing;
            }

            NandSessionData session = _sessionParser.ReadSession(path);
            if (parsed != null)
            {
                parsed[key] = session;
            }

            return session;
        }

        private static void RestoreTaskInPlace(TaskModel target, TaskBackup backup)
        {
            TaskModel snap = backup.Snapshot;
            target.Id = snap.Id;
            target.Title = snap.Title;
            target.Due = snap.Due;
            target.Kind = snap.Kind;
            target.Notes = snap.Notes;
            target.Done = snap.Done;
            target.CompletedAt = snap.CompletedAt;
            target.Archived = snap.Archived;
            target.ArchivedAt = snap.ArchivedAt;
            target.Created = snap.Created;
            target.Bake = snap.Bake?.Clone();
            target.AutoSync = snap.AutoSync;
            target.LastAutoUpdate = snap.LastAutoUpdate;
            target.Source = snap.Source;
            target.Status = snap.Status;
            target.Priority = snap.Priority;
            target.Tags = snap.Tags != null ? new List<string>(snap.Tags) : new List<string>();
            target.ExtensionData = CloneExtension(snap.ExtensionData);

            if (target.Binding != null && backup.BindingSnapshot != null)
            {
                target.Binding.EtaKind = backup.BindingSnapshot.EtaKind;
                target.Binding.Die = backup.BindingSnapshot.Die;
                target.Binding.PlanHash = backup.BindingSnapshot.PlanHash;
                target.Binding.FirstSessionPath = backup.BindingSnapshot.FirstSessionPath;
                target.Binding.CompletionDetectedAt = backup.BindingSnapshot.CompletionDetectedAt;

                if (backup.BindingSnapshot.ExtensionData == null)
                {
                    target.Binding.ExtensionData = null;
                }
                else
                {
                    target.Binding.ExtensionData ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    target.Binding.ExtensionData.Clear();
                    foreach (KeyValuePair<string, JsonElement> kvp in backup.BindingSnapshot.ExtensionData)
                    {
                        target.Binding.ExtensionData[kvp.Key] = kvp.Value.Clone();
                    }
                }
            }
            else
            {
                target.Binding = backup.BindingSnapshot?.Clone();
            }
        }

        private static Dictionary<string, JsonElement>? CloneExtension(Dictionary<string, JsonElement>? source)
        {
            if (source == null || source.Count == 0) return null;
            var copy = new Dictionary<string, JsonElement>(source.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonElement> kvp in source)
            {
                copy[kvp.Key] = kvp.Value.Clone();
            }
            return copy;
        }

        private static SyncTaskUpdate BuildTaskUpdate(string? due, string? lastAutoUpdate, NandBindingData b) => new SyncTaskUpdate
        {
            Due = due,
            LastEventTime = b.LastEventTime,
            Eta = b.Eta,
            LastAutoUpdate = lastAutoUpdate,
            TimingVersion = b.TimingVersion,
            EtaKind = b.EtaKind,
            ProvisionalEta = b.ProvisionalEta,
            UnknownStages = new List<string>(b.UnknownStages),
            KnownSeconds = b.KnownSeconds,
            ExternalWaitSeconds = b.ExternalWaitSeconds
        };

        private static string ComputeSourceStatusSignature(Dictionary<string, RemoteSourceSyncStatus> statuses)
        {
            var items = statuses.Keys
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(id =>
                {
                    RemoteSourceSyncStatus item = statuses[id];
                    return new
                    {
                        id,
                        name = item.Name,
                        ok = item.Ok,
                        copied = item.Copied,
                        skipped = item.Skipped,
                        category = item.ErrorCategory,
                        code = item.ErrorCode,
                        message = item.Message
                    };
                })
                .ToList();
            return JsonSerializer.Serialize(items, CompactJsonOptions);
        }

        private static bool IsSourceStatusChanged(RemoteSourceSyncStatus? previous, RemoteSourceSyncStatus current)
        {
            if (previous == null) return true;
            return !string.Equals(previous.SourceId, current.SourceId, StringComparison.Ordinal) ||
                   !string.Equals(previous.Name, current.Name, StringComparison.Ordinal) ||
                   previous.Ok != current.Ok ||
                   previous.Copied != current.Copied ||
                   previous.Skipped != current.Skipped ||
                   !string.Equals(previous.ErrorCategory, current.ErrorCategory, StringComparison.Ordinal) ||
                   previous.ErrorCode != current.ErrorCode ||
                   !string.Equals(previous.Message, current.Message, StringComparison.Ordinal);
        }

        private static string ComputeTaskUiSignature(WorkbenchStateModel state)
        {
            var rows = new List<object>();
            if (state?.Tasks != null)
            {
                foreach (TaskModel t in state.Tasks)
                {
                    if (t == null) continue;
                    NandBindingData? b = t.Binding != null ? NandBindingData.FromModel(t.Binding) : null;
                    rows.Add(new
                    {
                        id = t.Id ?? string.Empty,
                        kind = t.Kind ?? string.Empty,
                        title = t.Title ?? string.Empty,
                        due = t.Due ?? string.Empty,
                        done = t.Done,
                        status = t.Status ?? string.Empty,
                        archived = t.Archived == true,
                        priority = t.Priority,
                        tags = t.Tags != null ? string.Join(",", t.Tags) : string.Empty,
                        pending = b?.Pending ?? string.Empty,
                        pendingSession = b?.PendingSession ?? string.Empty,
                        pendingConflict = b?.PendingConflict ?? false,
                        eta = b?.Eta ?? string.Empty,
                        etaKind = b?.EtaKind ?? string.Empty,
                        knownSeconds = b?.KnownSeconds,
                        externalWaitSeconds = b?.ExternalWaitSeconds,
                        completionDetectedAt = b?.CompletionDetectedAt ?? string.Empty
                    });
                }
            }

            return JsonSerializer.Serialize(rows, CompactJsonOptions);
        }

        private static bool AreRootsEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
        {
            int leftCount = left?.Count ?? 0;
            int rightCount = right?.Count ?? 0;
            if (leftCount != rightCount) return false;
            for (int i = 0; i < leftCount; i++)
            {
                if (!string.Equals(left![i], right![i], StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static TaskModel? FindTask(WorkbenchStateModel state, string id)
        {
            foreach (TaskModel task in state.Tasks)
            {
                if (task != null && string.Equals(task.Id, id, StringComparison.Ordinal))
                {
                    return task;
                }
            }

            return null;
        }

        private static SyncContinuationCheckResult Reject(string reason) =>
            new SyncContinuationCheckResult { Ok = false, Reason = reason };

        private static bool IsProvisional(NandBindingData b) =>
            string.Equals(b.EtaKind, "provisional", StringComparison.Ordinal);

        private static double GetExternalWaitMinutes(NandBindingData b) =>
            b.ExternalWaitSeconds.HasValue ? Math.Max(0.0, b.ExternalWaitSeconds.Value / 60.0) : 0.0;

        private static string ToOffsetIso(DateTime localTime)
        {
            DateTime unspecified = localTime.Kind == DateTimeKind.Utc ? localTime.ToLocalTime() : localTime;
            var offset = new DateTimeOffset(DateTime.SpecifyKind(unspecified, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(unspecified));
            return offset.ToString("o", CultureInfo.InvariantCulture);
        }

        private static string GetStringProp(JsonElement obj, string name)
        {
            if (obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString() ?? string.Empty;
            }

            return string.Empty;
        }

        private static string SafeGetFileName(string? path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            try
            {
                return Path.GetFileName(path);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool SafeFileExists(string? path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                return File.Exists(path);
            }
            catch
            {
                return false;
            }
        }

        private static bool SafeDirectoryExists(string? path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                return Directory.Exists(path);
            }
            catch
            {
                return false;
            }
        }
    }
}
