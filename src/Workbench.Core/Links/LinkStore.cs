using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Workbench.Core.Contracts;

[assembly: InternalsVisibleTo("Workbench.Tests")]

namespace Workbench.Core.Links
{
    public sealed class LinkStore : ILinkStore
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly UTF8Encoding StrictUtf8NoBom = new UTF8Encoding(false, true);
        private static readonly string[] TopLevelStandardKeys = new[] { "version", "items" };
        private static readonly string[] ItemStandardKeys = new[]
        {
            "id", "name", "url", "group", "note", "sortOrder", "createdAt", "updatedAt"
        };

        private static readonly object StateDirProcessLocksGuard = new object();
        private static readonly Dictionary<string, object> StateDirProcessLocks =
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private StoreSnapshot? _snapshot;

        internal delegate DiskReadStatus PathPresenceProbe(string path, out string error);
        internal PathPresenceProbe? TestPathPresenceProbe { get; set; }
        internal Action<string, CommitState>? TestCommitHook { get; set; }

        public string StateDir { get; }
        public string FilePath { get; }
        public string BackupPath { get; }
        public bool RecoveredFromBackup { get; private set; }
        public bool RecoveryRequired { get; private set; }
        public string LastLoadError { get; private set; }
        public LinkLoadErrorKind LastLoadErrorKind { get; private set; }

        internal enum DiskReadStatus
        {
            Missing,
            Ok,
            IoError
        }

        private sealed class StoreSchemaException : Exception
        {
            public LinkLoadErrorKind ErrorKind { get; }

            public StoreSchemaException(LinkLoadErrorKind errorKind, string message)
                : base(message)
            {
                ErrorKind = errorKind;
            }
        }

        private sealed class RawField
        {
            public string Key { get; set; } = string.Empty;
            public string RawKey { get; set; } = string.Empty;
            public string RawJson { get; set; } = string.Empty;
        }

        private sealed class StoreSnapshot
        {
            public bool HasLoaded { get; set; }
            public bool PrimaryExisted { get; set; }
            public string? PrimarySha256 { get; set; }
            public bool BackupExisted { get; set; }
            public string? BackupSha256 { get; set; }
            public List<LinkItem> Items { get; set; } = new List<LinkItem>();
            public List<RawField> TopLevelExtras { get; set; } = new List<RawField>();
            public Dictionary<string, List<RawField>> ItemExtrasById { get; set; } =
                new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class CandidateResult
        {
            public DiskReadStatus ReadStatus { get; set; }
            public byte[]? RawBytes { get; set; }
            public bool IsValid { get; set; }
            public bool IsFutureVersion { get; set; }
            public string RawVersionText { get; set; } = string.Empty;
            public List<LinkItem> Items { get; set; } = new List<LinkItem>();
            public List<RawField> TopLevelExtras { get; set; } = new List<RawField>();
            public Dictionary<string, List<RawField>> ItemExtrasById { get; set; } =
                new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase);
            public string ErrorMessage { get; set; } = string.Empty;
            public LinkLoadErrorKind ErrorKind { get; set; } = LinkLoadErrorKind.None;
        }

        private sealed class WriteConflictException : InvalidOperationException
        {
            public LinkLoadErrorKind ErrorKind { get; }

            public WriteConflictException(string message, LinkLoadErrorKind errorKind = LinkLoadErrorKind.IoError)
                : base(message)
            {
                ErrorKind = errorKind;
            }
        }

        internal sealed class CommitState
        {
            public string Tmp { get; set; } = string.Empty;
            public string StagingOld { get; set; } = string.Empty;
            public string StagingBak { get; set; } = string.Empty;
            public string EvictedOldPrimary { get; set; } = string.Empty;
            public string WrittenSha256 { get; set; } = string.Empty;
            // true 表示该暂存原件尚未确认晋升或安全回滚归位，finally 严禁删除它。
            public bool KeepStagingOld { get; set; } = true;
            public bool KeepStagingBak { get; set; } = true;
            public bool KeepEvictedOldPrimary { get; set; } = true;
            public byte[]? NewBackupBytes { get; set; }
            public bool NewBackupExists { get; set; }
        }

        public LinkStore(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                throw new ArgumentException("状态目录不能为空。", nameof(stateDir));
            }

            StateDir = Path.GetFullPath(stateDir);
            FilePath = Path.Combine(StateDir, "links.json");
            BackupPath = Path.Combine(StateDir, "links.backup.json");
            LastLoadError = string.Empty;
            LastLoadErrorKind = LinkLoadErrorKind.None;
            _snapshot = null;
        }

        public List<LinkItem> Load()
        {
            return ExecuteWithStoreLock(LoadCore);
        }

        private List<LinkItem> LoadCore()
        {
            RecoveredFromBackup = false;
            RecoveryRequired = false;
            LastLoadError = string.Empty;
            LastLoadErrorKind = LinkLoadErrorKind.None;
            _snapshot = null;

            CandidateResult primary = InspectFile(FilePath);
            if (primary.IsFutureVersion)
            {
                RecoveryRequired = true;
                LastLoadError = BuildPrimaryFutureVersionMessage(primary.RawVersionText);
                LastLoadErrorKind = LinkLoadErrorKind.FutureVersion;
                return new List<LinkItem>();
            }

            CandidateResult backup = InspectFile(BackupPath);
            if (backup.IsFutureVersion)
            {
                RecoveryRequired = true;
                LastLoadError = BuildBackupFutureVersionMessage(backup.RawVersionText);
                LastLoadErrorKind = LinkLoadErrorKind.FutureVersion;
                return primary.IsValid ? CloneItems(primary.Items) : new List<LinkItem>();
            }

            if (primary.IsValid)
            {
                _snapshot = new StoreSnapshot
                {
                    HasLoaded = true,
                    PrimaryExisted = true,
                    PrimarySha256 = ComputeSha256Hex(primary.RawBytes!),
                    BackupExisted = backup.ReadStatus != DiskReadStatus.Missing,
                    BackupSha256 = backup.RawBytes != null ? ComputeSha256Hex(backup.RawBytes) : null,
                    Items = CloneItems(primary.Items),
                    TopLevelExtras = primary.TopLevelExtras,
                    ItemExtrasById = primary.ItemExtrasById
                };
                LastLoadErrorKind = LinkLoadErrorKind.None;
                return CloneItems(primary.Items);
            }

            string primaryError = primary.ReadStatus == DiskReadStatus.Missing
                ? (Path.GetFileName(FilePath) + "：文件不存在")
                : primary.ErrorMessage;

            if (backup.IsValid)
            {
                RecoveredFromBackup = true;
                RecoveryRequired = false;
                LastLoadError = primary.ReadStatus == DiskReadStatus.Missing
                    ? primaryError + "；已从备份恢复"
                    : primaryError;
                LastLoadErrorKind = LinkLoadErrorKind.RecoveredFromBackup;

                _snapshot = new StoreSnapshot
                {
                    HasLoaded = true,
                    PrimaryExisted = primary.ReadStatus != DiskReadStatus.Missing,
                    PrimarySha256 = primary.RawBytes != null ? ComputeSha256Hex(primary.RawBytes) : null,
                    BackupExisted = true,
                    BackupSha256 = ComputeSha256Hex(backup.RawBytes!),
                    Items = CloneItems(backup.Items),
                    TopLevelExtras = backup.TopLevelExtras,
                    ItemExtrasById = backup.ItemExtrasById
                };
                return CloneItems(backup.Items);
            }

            if (primary.ReadStatus == DiskReadStatus.Missing && backup.ReadStatus == DiskReadStatus.Missing)
            {
                RecoveredFromBackup = false;
                RecoveryRequired = false;
                LastLoadError = string.Empty;
                LastLoadErrorKind = LinkLoadErrorKind.Missing;
                _snapshot = CreateEmptySnapshot();
                return new List<LinkItem>();
            }

            RecoveryRequired = true;
            RecoveredFromBackup = false;
            var errors = new List<string> { primaryError };
            if (backup.ReadStatus == DiskReadStatus.Missing)
            {
                errors.Add(Path.GetFileName(BackupPath) + "：备份文件不存在");
            }
            else if (!string.IsNullOrEmpty(backup.ErrorMessage))
            {
                errors.Add(backup.ErrorMessage);
            }
            else
            {
                errors.Add(Path.GetFileName(BackupPath) + "：备份文件不可用");
            }

            LastLoadError = string.Join("；", errors);
            LastLoadErrorKind = primary.ReadStatus != DiskReadStatus.Missing
                ? primary.ErrorKind
                : backup.ErrorKind;
            return new List<LinkItem>();
        }

        public void Save(IEnumerable<LinkItem> items)
        {
            if (items == null)
            {
                throw new ArgumentNullException(nameof(items));
            }

            // 锁外枚举 items 之前先原子读取当前实例快照引用；若枚举期间同实例其他线程执行 Upsert 刷新 _snapshot，
            // 此 callerSnapshot 将与提交时磁盘新哈希失配并抛冲突异常，绝不静默覆盖并发写入。
            StoreSnapshot? callerSnapshot = ReadCurrentSnapshot();

            var materialized = new List<LinkItem>();
            foreach (LinkItem? item in items)
            {
                if (item == null)
                {
                    int nullIndex = materialized.Count;
                    throw new ArgumentException(
                        "items[" + nullIndex.ToString(CultureInfo.InvariantCulture) + "] 为 null（待保存列表不允许包含 null 元素）。",
                        nameof(items));
                }
                materialized.Add(item.Clone());
            }
            ValidateItemsForSave(materialized);

            ExecuteWithStoreLock(() => SaveCore(materialized, callerSnapshot));
        }

        private StoreSnapshot? ReadCurrentSnapshot()
        {
            return Interlocked.CompareExchange(ref _snapshot, null, null);
        }

        // 调用前必须已持有目录级进程锁与跨进程互斥锁（ExecuteWithStoreLock）。
        private void SaveCore(List<LinkItem> materialized, StoreSnapshot? expectedSnapshot)
        {
            // 所有写入口统一在 SaveCore 入口校验条目合法性（含全部字符串字段未配对 UTF-16 代理项检查）。
            ValidateItemsForSave(materialized);

            if (RecoveryRequired)
            {
                throw CreateProtectionException("Save");
            }

            if (expectedSnapshot == null || !expectedSnapshot.HasLoaded)
            {
                CandidateResult diskPrimary = InspectFile(FilePath);
                CandidateResult diskBackup = InspectFile(BackupPath);
                string? refuseReason = EvaluateUnloadedSaveRefusal(diskPrimary, diskBackup);
                if (refuseReason != null)
                {
                    throw new InvalidOperationException(refuseReason);
                }

                expectedSnapshot = CreateEmptySnapshot();
            }

            StoreSnapshot snapshot = expectedSnapshot;
            string? initialConflict = CheckDiskConflict(snapshot, out bool initialFuture);
            if (initialConflict != null)
            {
                RegisterWriteConflictRefusal(initialConflict, initialFuture ? LinkLoadErrorKind.FutureVersion : LinkLoadErrorKind.IoError);
                throw new WriteConflictException(initialConflict, initialFuture ? LinkLoadErrorKind.FutureVersion : LinkLoadErrorKind.IoError);
            }

            bool recoveredFromBackup = RecoveredFromBackup;
            string json = SerializeStore(materialized, snapshot);
            byte[] bytes = Utf8NoBom.GetBytes(json);
            Directory.CreateDirectory(StateDir);
            string suffix = Guid.NewGuid().ToString("N");

            var commit = new CommitState
            {
                Tmp = Path.Combine(StateDir, "links.json." + suffix + ".tmp"),
                StagingOld = Path.Combine(StateDir, "links.replaced." + suffix + ".tmp"),
                StagingBak = Path.Combine(StateDir, "links.bakold." + suffix + ".tmp"),
                EvictedOldPrimary = Path.Combine(StateDir, "links.oldprimary." + suffix + ".tmp"),
                WrittenSha256 = ComputeSha256Hex(bytes),
                KeepStagingOld = true,
                KeepStagingBak = true,
                KeepEvictedOldPrimary = true
            };

            try
            {
                using (var stream = new FileStream(commit.Tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (snapshot.PrimaryExisted)
                {
                    CommitReplaceExistingPrimary(commit, snapshot, recoveredFromBackup);
                }
                else
                {
                    CommitNewPrimaryWithoutExisting(commit.Tmp, snapshot);
                    // 本分支从未生成 stagingOld/stagingBak，主文件由 tmp 直接移动落盘。
                    commit.KeepStagingOld = false;
                    commit.KeepStagingBak = false;
                }
            }
            catch (WriteConflictException conflictEx)
            {
                RegisterWriteConflictRefusal(conflictEx.Message, conflictEx.ErrorKind);
                throw;
            }
            finally
            {
                // 只精确清理本库本次创建且已确认安全释放的临时文件路径（tmp 仅含本库刚序列化的新字节）；
                // stagingOld/stagingBak/evictedOldPrimary 必须 Keep 旗标为 false（已晋升或已安全归位）才允许删除。
                // rollbackEvicted（links.evicted.*.tmp）绝不在此统一删除，只能由回滚核验确认哈希一致后自行删除。
                TryDeleteFileQuietly(commit.Tmp);
                if (!commit.KeepStagingOld)
                {
                    TryDeleteFileQuietly(commit.StagingOld);
                }
                if (!commit.KeepStagingBak)
                {
                    TryDeleteFileQuietly(commit.StagingBak);
                }
                if (!commit.KeepEvictedOldPrimary)
                {
                    TryDeleteFileQuietly(commit.EvictedOldPrimary);
                }
            }

            // 收尾复核 BackupPath（fail-closed）：备份存在却无法成功读取、非合法 v1 或变为未来版本时，
            // 一律保持 RecoveryRequired=true 与明确 LastLoadError、清空快照不采纳旧哈希，绝不静默清空保护态。
            bool expectBackupOnDisk = commit.NewBackupExists || snapshot.BackupExisted || recoveredFromBackup;
            DiskReadStatus postBackupStatus = TryReadFileBytes(BackupPath, out byte[]? postBackupBytes, out string postBackupErr);
            if (postBackupStatus == DiskReadStatus.IoError)
            {
                _snapshot = null;
                RecoveryRequired = true;
                RecoveredFromBackup = false;
                LastLoadErrorKind = LinkLoadErrorKind.IoError;
                LastLoadError = "本次 links.json 已写入，但收尾复核无法读取 links.backup.json（可能被外部独占锁定、拒绝访问或 IO 异常：" + postBackupErr +
                    "），无法确认备份安全，继续保持只读保护（RecoveryRequired=true）";
                return;
            }
            if (postBackupStatus == DiskReadStatus.Missing)
            {
                if (expectBackupOnDisk)
                {
                    _snapshot = null;
                    RecoveryRequired = true;
                    RecoveredFromBackup = false;
                    LastLoadErrorKind = LinkLoadErrorKind.Missing;
                    LastLoadError = "本次 links.json 已写入，但收尾复核发现 links.backup.json 不存在（与预期备份状态不符，可能被外部移走或删除），继续保持只读保护（RecoveryRequired=true）";
                    return;
                }
                commit.NewBackupBytes = null;
                commit.NewBackupExists = false;
            }
            else
            {
                if (!TryValidateBackupBytesForFinalize(postBackupBytes, out string? postFutureToken, out string postInvalidErr, out LinkLoadErrorKind postErrKind))
                {
                    _snapshot = null;
                    RecoveryRequired = true;
                    RecoveredFromBackup = false;
                    if (postFutureToken != null)
                    {
                        LastLoadErrorKind = LinkLoadErrorKind.FutureVersion;
                        LastLoadError = BuildBackupFutureVersionMessage(postFutureToken) + "（本次 links.json 已写入，收尾复核发现备份已变为未来版本，继续保持只读保护）";
                    }
                    else
                    {
                        LastLoadErrorKind = postErrKind;
                        LastLoadError = "本次 links.json 已写入，但收尾复核发现 links.backup.json 内容非法或已损坏（" + postInvalidErr + "），继续保持只读保护（RecoveryRequired=true）";
                    }
                    return;
                }
                commit.NewBackupBytes = postBackupBytes;
                commit.NewBackupExists = true;
            }

            var remainingItemExtras = new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase);
            foreach (LinkItem item in materialized)
            {
                string normId = item.Id.Trim();
                if (snapshot.ItemExtrasById != null &&
                    snapshot.ItemExtrasById.TryGetValue(normId, out List<RawField>? extras) &&
                    !remainingItemExtras.ContainsKey(normId))
                {
                    remainingItemExtras[normId] = extras;
                }
            }

            _snapshot = new StoreSnapshot
            {
                HasLoaded = true,
                PrimaryExisted = true,
                PrimarySha256 = ComputeSha256Hex(bytes),
                BackupExisted = commit.NewBackupExists,
                BackupSha256 = commit.NewBackupBytes != null ? ComputeSha256Hex(commit.NewBackupBytes) : null,
                Items = CloneItems(materialized),
                TopLevelExtras = snapshot.TopLevelExtras ?? new List<RawField>(),
                ItemExtrasById = remainingItemExtras
            };

            RecoveredFromBackup = false;
            RecoveryRequired = false;
            LastLoadError = string.Empty;
            LastLoadErrorKind = LinkLoadErrorKind.None;
        }

        private void CommitReplaceExistingPrimary(CommitState commit, StoreSnapshot snapshot, bool recoveredFromBackup)
        {
            commit.NewBackupBytes = null;
            commit.NewBackupExists = false;

            try
            {
                ExecuteWithRetry(() =>
                {
                    if (!File.Exists(commit.Tmp) && File.Exists(commit.StagingOld))
                    {
                        return;
                    }

                    string? retryConflict = CheckDiskConflict(snapshot, out bool retryFuture);
                    if (retryConflict != null)
                    {
                        throw new WriteConflictException(
                            "落盘提交前复验发现磁盘主备状态变化：" + retryConflict,
                            retryFuture ? LinkLoadErrorKind.FutureVersion : LinkLoadErrorKind.IoError);
                    }

                    File.Replace(commit.Tmp, FilePath, commit.StagingOld, true);
                });
            }
            catch (WriteConflictException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // 主文件原子替换本身未成功，stagingOld 未接管原主文件；KeepStagingOld 保持 true，tmp 由 finally 清理。
                throw new WriteConflictException("落盘替换 links.json 失败（重试耗尽，未改动原主文件与备份）：" + ex.Message);
            }

            DiskReadStatus stagingOldStatus = TryReadFileBytes(commit.StagingOld, out byte[]? replacedOldBytes, out _);
            string? replacedOldSha = stagingOldStatus == DiskReadStatus.Ok && replacedOldBytes != null
                ? ComputeSha256Hex(replacedOldBytes)
                : null;

            if (string.IsNullOrEmpty(replacedOldSha) ||
                string.IsNullOrEmpty(snapshot.PrimarySha256) ||
                !string.Equals(replacedOldSha, snapshot.PrimarySha256, StringComparison.OrdinalIgnoreCase))
            {
                bool rolledBack = TryRollbackStagingOldToPrimary(commit, out string rbDetail);
                string msg;
                if (rolledBack)
                {
                    commit.KeepStagingOld = false;
                    msg = "提交窗口内检测到 links.json 被外部并发改写（替换后 stagingOld 哈希与快照不符），已将外部写入原字节安全回滚归位至主文件且备份未被触碰";
                }
                else
                {
                    string keptPath = PreserveStagingOld(commit);
                    msg = "提交窗口内检测到 links.json 被外部并发改写（替换后 stagingOld 哈希与快照不符），安全回滚主文件未完成（" + rbDetail +
                        "），原主文件暂存保留位置：" + keptPath;
                }

                string fullMsg = BuildRollbackDiskDetail(msg, out LinkLoadErrorKind rbKind);
                throw new WriteConflictException(fullMsg, rbKind);
            }

            if (recoveredFromBackup)
            {
                string recoveryPath = Path.Combine(StateDir, "links.recovery-" + Guid.NewGuid().ToString("N") + ".json");
                string? moveExMsg = null;
                try
                {
                    ExecuteWithRetry(() =>
                    {
                        DiskReadStatus stagingOldPresence = ProbePathPresence(commit.StagingOld, out string probeErr);
                        if (stagingOldPresence == DiskReadStatus.Missing)
                        {
                            return;
                        }
                        if (stagingOldPresence == DiskReadStatus.IoError)
                        {
                            throw new IOException("无法确认 stagingOld 存在状态：" + probeErr);
                        }
                        File.Move(commit.StagingOld, recoveryPath);
                    });
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    moveExMsg = ex.Message;
                }

                if (moveExMsg == null)
                {
                    // stagingOld 已安全移存至 links.recovery-*.json。
                    commit.KeepStagingOld = false;
                    return;
                }

                bool rolledBack = TryRollbackStagingOldToPrimary(commit, out string rbDetail);
                string failMsg;
                if (rolledBack)
                {
                    commit.KeepStagingOld = false;
                    failMsg = "恢复后首次保存移走原主文件失败（" + moveExMsg + "），已将原主文件从 stagingOld 安全回滚归位至 links.json";
                }
                else
                {
                    string keptPath = PreserveStagingOld(commit);
                    failMsg = "恢复后首次保存移走原主文件失败（" + moveExMsg + "）且回滚主文件未完成（" + rbDetail + "），原主文件暂存保留位置：" + keptPath;
                }

                string fullMsg = BuildRollbackDiskDetail(failMsg, out LinkLoadErrorKind rbKind);
                throw new WriteConflictException(fullMsg, rbKind);
            }

            if (!snapshot.BackupExisted)
            {
                string? moveError = null;
                try
                {
                    File.Move(commit.StagingOld, BackupPath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    moveError = ex.Message;
                }

                if (moveError != null)
                {
                    bool rolledBack = TryRollbackStagingOldToPrimary(commit, out string rbDetail);
                    string msg;
                    if (rolledBack)
                    {
                        commit.KeepStagingOld = false;
                        msg = "提交窗口内检测到外部新建 links.backup.json（File.Move 拒绝覆盖：" + moveError + "），已将原主文件安全回滚归位且绝不覆盖外部备份";
                    }
                    else
                    {
                        string keptPath = PreserveStagingOld(commit);
                        msg = "提交窗口内检测到外部新建 links.backup.json（File.Move 拒绝覆盖：" + moveError + "），回滚主文件未完成（" + rbDetail +
                            "），原主文件暂存保留位置：" + keptPath;
                    }

                    string fullMsg = BuildRollbackDiskDetail(msg, out LinkLoadErrorKind rbKind);
                    throw new WriteConflictException(fullMsg, rbKind);
                }

                // stagingOld 已安全晋升移动到 BackupPath。
                commit.KeepStagingOld = false;
                commit.NewBackupBytes = replacedOldBytes;
                commit.NewBackupExists = true;
                return;
            }

            TestCommitHook?.Invoke("before-backup-replace", commit);

            string? backupReplaceErr = null;
            try
            {
                ExecuteWithRetry(() =>
                {
                    DiskReadStatus stagingOldPresence = ProbePathPresence(commit.StagingOld, out string probeErr);
                    if (stagingOldPresence == DiskReadStatus.Missing)
                    {
                        return;
                    }
                    if (stagingOldPresence == DiskReadStatus.IoError)
                    {
                        throw new IOException("无法确认 stagingOld 存在状态：" + probeErr);
                    }
                    File.Replace(commit.StagingOld, BackupPath, commit.StagingBak, true);
                });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                backupReplaceErr = ex.Message;
            }

            if (backupReplaceErr != null)
            {
                // 原备份晋升被占用（如外部 FileShare.Read 只读句柄）导致重试耗尽，stagingOld 仍持有原主文件原件。
                bool rolledBack = TryRollbackStagingOldToPrimary(commit, out string rbDetail);
                string msg;
                if (rolledBack)
                {
                    commit.KeepStagingOld = false;
                    msg = "晋升 links.backup.json 失败（原备份可能被外部占用：" + backupReplaceErr + "），已将原主文件从 stagingOld 安全回滚归位至 links.json，原备份未被覆盖";
                }
                else
                {
                    string keptPath = PreserveStagingOld(commit);
                    msg = "晋升 links.backup.json 失败（" + backupReplaceErr + "）且回滚主文件未完成（" + rbDetail + "），原主文件暂存保留位置：" + keptPath;
                }

                string fullMsg = BuildRollbackDiskDetail(msg, out LinkLoadErrorKind rbKind);
                throw new WriteConflictException(fullMsg, rbKind);
            }

            // stagingOld 已通过 File.Replace 晋升进入 BackupPath（原 stagingOld 路径已不存在）。
            commit.KeepStagingOld = false;

            DiskReadStatus stagingBakStatus = TryReadFileBytes(commit.StagingBak, out byte[]? stagingBakBytes, out _);
            string? replacedBakSha = stagingBakStatus == DiskReadStatus.Ok && stagingBakBytes != null
                ? ComputeSha256Hex(stagingBakBytes)
                : null;

            if (string.IsNullOrEmpty(replacedBakSha) ||
                string.IsNullOrEmpty(snapshot.BackupSha256) ||
                !string.Equals(replacedBakSha, snapshot.BackupSha256, StringComparison.OrdinalIgnoreCase))
            {
                TestCommitHook?.Invoke("before-restore-staging-bak", commit);
                string expectedPromotedSha = ComputeSha256Hex(replacedOldBytes!);
                bool bakRolledBack = TryRestoreStagingBakToBackupPath(commit, expectedPromotedSha, out string bakRbDetail);
                string bakKeepInfo;
                if (bakRolledBack)
                {
                    commit.KeepStagingBak = false;
                    bakKeepInfo = "被换下的备份原字节已安全还原至 links.backup.json，原位旧主文件已由 evictedOldPrimary 原子接住";
                }
                else
                {
                    DiskReadStatus stagingBakAfter = ProbePathPresence(commit.StagingBak, out string stagingBakProbeErr);
                    if (stagingBakAfter == DiskReadStatus.Missing)
                    {
                        // stagingBak 已被原子还原进 BackupPath（三态探测明确确认原路径不存在），但其换出的中转文件触发了外部并发保留保护（详情见 bakRbDetail）。
                        commit.KeepStagingBak = false;
                        bakKeepInfo = "被换下的备份已还原至 links.backup.json（" + bakRbDetail + "）";
                    }
                    else if (stagingBakAfter == DiskReadStatus.IoError)
                    {
                        commit.KeepStagingBak = true;
                        bakKeepInfo = "备份暂存原件还原未完成且无法确认暂存文件状态（" + bakRbDetail + "；" + stagingBakProbeErr +
                            "），已保持保留：" + commit.StagingBak;
                    }
                    else
                    {
                        string keptBakPath = PreserveStagingBak(commit);
                        bakKeepInfo = "备份暂存原件还原未完成（" + bakRbDetail + "），备份暂存保留位置：" + keptBakPath;
                    }
                }

                // 优先直接用从 BackupPath 原子接出的磁盘旧主文件 evictedOldPrimary 回滚 FilePath，避免磁盘满时重建 P_old 丢原件；
                // 仅当 evictedOldPrimary 明确不存在或已被确认非 P_old 移存恢复文件时，才用内存 P_old 副本兜底回滚。
                string? primarySourcePath = null;
                string evictedPreserveNote = string.Empty;
                DiskReadStatus evictedPresence = ProbePathPresence(commit.EvictedOldPrimary, out string evictedProbeErr);
                if (evictedPresence == DiskReadStatus.Ok)
                {
                    DiskReadStatus evOldStatus = TryReadFileBytes(commit.EvictedOldPrimary, out byte[]? evOldBytes, out _);
                    if (evOldStatus == DiskReadStatus.Ok && evOldBytes != null &&
                        string.Equals(ComputeSha256Hex(evOldBytes), expectedPromotedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        primarySourcePath = commit.EvictedOldPrimary;
                    }
                    else
                    {
                        string? preservedEvicted = TryMoveToRecoveryJson(commit.EvictedOldPrimary);
                        if (preservedEvicted != null)
                        {
                            commit.KeepEvictedOldPrimary = false;
                            evictedPreserveNote = "，换出的非预期中转文件已完整移存于 " + preservedEvicted;
                        }
                        else
                        {
                            commit.KeepEvictedOldPrimary = true;
                            evictedPreserveNote = "，换出的非预期中转文件已原地完整保留于 " + commit.EvictedOldPrimary;
                        }
                    }
                }
                else if (evictedPresence == DiskReadStatus.IoError)
                {
                    commit.KeepEvictedOldPrimary = true;
                    evictedPreserveNote = "，无法确认 evictedOldPrimary 存在状态（" + evictedProbeErr + "），已保持保留于 " + commit.EvictedOldPrimary;
                }

                string rbDetail;
                bool primaryRolledBack;
                if (primarySourcePath != null)
                {
                    TestCommitHook?.Invoke("before-primary-rollback", commit);
                    primaryRolledBack = TryReplaceFilePathIfWrittenSha(primarySourcePath, commit.WrittenSha256, out rbDetail);
                    if (primaryRolledBack || ProbePathPresence(commit.EvictedOldPrimary, out _) == DiskReadStatus.Missing)
                    {
                        commit.KeepEvictedOldPrimary = false;
                    }
                    else
                    {
                        commit.KeepEvictedOldPrimary = true;
                    }
                }
                else
                {
                    // 未用 evictedOldPrimary 直接回滚主文件时（如换出内容非预期、核验不可读或移存恢复文件失败），
                    // 只有三态探测明确返回 Missing 才允许清除 KeepEvictedOldPrimary；Ok 与 IoError 均必须保持 true，严禁 finally 误删。
                    commit.KeepEvictedOldPrimary =
                        ProbePathPresence(commit.EvictedOldPrimary, out _) != DiskReadStatus.Missing;
                    primaryRolledBack = TryRollbackPrimaryBytesToFilePath(replacedOldBytes!, commit.WrittenSha256, out rbDetail);
                }

                string priRbInfo;
                if (primaryRolledBack)
                {
                    priRbInfo = "原主文件已安全回滚归位至 links.json";
                }
                else
                {
                    string? pOldRecovery = TryWriteRecoveryJsonNewFile(replacedOldBytes);
                    DiskReadStatus evictedKeepStatus = ProbePathPresence(commit.EvictedOldPrimary, out string evictedKeepErr);
                    string evictedKeepNote = evictedKeepStatus == DiskReadStatus.Missing
                        ? string.Empty
                        : evictedKeepStatus == DiskReadStatus.Ok
                            ? "，磁盘旧主文件中转副本仍完整保留于 " + commit.EvictedOldPrimary
                            : "，无法确认磁盘旧主文件中转副本是否仍在（" + evictedKeepErr + "），已保持保留于 " + commit.EvictedOldPrimary;
                    priRbInfo = "原主文件回滚未完成（" + rbDetail + "），未覆盖当前 links.json" + evictedKeepNote +
                        (pOldRecovery != null ? "，原主文件 P_old 原件已另存恢复文件于 " + pOldRecovery : "");
                }

                string detailMsg = "提交窗口内检测到 links.backup.json 被外部并发改写（替换后 stagingBak 哈希与快照不符），" +
                    bakKeepInfo + "；" + priRbInfo + evictedPreserveNote + "（绝不覆盖外部备份与外部新写入主文件）";
                string fullMsg = BuildRollbackDiskDetail(detailMsg, out LinkLoadErrorKind rbKind);
                throw new WriteConflictException(fullMsg, rbKind);
            }

            // stagingBak 哈希与快照一致：系正常晋升换下的旧备份副本，允许清理并确保无 .tmp 残留。
            commit.KeepStagingBak = false;
            TryDeleteFileQuietly(commit.StagingBak);
            commit.NewBackupBytes = replacedOldBytes;
            commit.NewBackupExists = true;
        }

        private void CommitNewPrimaryWithoutExisting(string tmp, StoreSnapshot snapshot)
        {
            try
            {
                ExecuteWithRetry(() =>
                {
                    string? retryConflict = CheckDiskConflict(snapshot, out bool retryFuture);
                    if (retryConflict != null)
                    {
                        throw new WriteConflictException(
                            "落盘提交前复验发现磁盘状态变化：" + retryConflict,
                            retryFuture ? LinkLoadErrorKind.FutureVersion : LinkLoadErrorKind.IoError);
                    }

                    File.Move(tmp, FilePath);
                });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new WriteConflictException("新建 links.json 提交失败（可能提交窗口内被外部创建，已拒绝覆盖）：" + ex.Message);
            }
        }

        private bool TryRollbackStagingOldToPrimary(CommitState commit, out string errorDetail)
        {
            return TryReplaceFilePathIfWrittenSha(commit.StagingOld, commit.WrittenSha256, out errorDetail);
        }

        private bool TryRollbackPrimaryBytesToFilePath(byte[]? oldPrimaryBytes, string writtenSha256, out string errorDetail)
        {
            errorDetail = string.Empty;
            if (oldPrimaryBytes == null)
            {
                errorDetail = "内存中无原主文件字节副本，无法回滚";
                return false;
            }

            string restoreTmp = Path.Combine(StateDir, "links.restore." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(restoreTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(oldPrimaryBytes, 0, oldPrimaryBytes.Length);
                    stream.Flush(true);
                }
                return TryReplaceFilePathIfWrittenSha(restoreTmp, writtenSha256, out errorDetail);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                errorDetail = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                // restoreTmp 仅是由内存 oldPrimaryBytes 另写的辅助副本，删除它不影响 stagingOld/原件。
                TryDeleteFileQuietly(restoreTmp);
            }
        }

        // 回滚 links.json 的硬性前置条件：当前磁盘 FilePath 的 SHA-256 仍等于本次写入的 writtenSha256。
        // 若已被外部改写（例如外部新写入 v2），绝不覆写 FilePath。
        // File.Replace 绝不传 null：以唯一 rollbackEvicted（links.evicted.<guid>.tmp）接住被换出的当前主文件并立即核验 SHA-256，
        // 哈希一致才删除中转文件并返回成功；不一致说明微秒窗内有外部新写入被换出，绝不删除该文件，移存恢复文件并返回冲突失败。
        private bool TryReplaceFilePathIfWrittenSha(string replaceSource, string writtenSha256, out string errorDetail)
        {
            errorDetail = string.Empty;
            if (string.IsNullOrEmpty(writtenSha256))
            {
                errorDetail = "本次写入哈希为空，拒绝执行主文件回滚";
                return false;
            }

            Exception? lastEx = null;
            const int maxAttempts = 20;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                string rollbackEvicted = Path.Combine(StateDir, "links.evicted." + Guid.NewGuid().ToString("N") + ".tmp");
                DiskReadStatus status = TryReadFileBytes(FilePath, out byte[]? currentBytes, out string readErr);
                if (status == DiskReadStatus.Ok && currentBytes != null)
                {
                    string currentSha = ComputeSha256Hex(currentBytes);
                    if (!string.Equals(currentSha, writtenSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        errorDetail = "回滚主文件前核对发现 links.json 当前 SHA-256 已不等于本次写入哈希（可能已被外部改写为新版本/v2 文件），已拒绝覆盖 links.json";
                        return false;
                    }

                    if (!File.Exists(replaceSource))
                    {
                        errorDetail = "回滚源文件不存在且 links.json 仍等于本次写入内容，无法将原主文件归位：" + replaceSource;
                        return false;
                    }

                    bool replaceThrew = false;
                    Exception? replaceEx = null;
                    try
                    {
                        File.Replace(replaceSource, FilePath, rollbackEvicted, true);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        replaceThrew = true;
                        replaceEx = ex;
                    }

                    if (!replaceThrew || !File.Exists(replaceSource))
                    {
                        if (VerifyRollbackEvicted(rollbackEvicted, writtenSha256, out string verifyDetail, out bool conflict, out bool notSwapped))
                        {
                            return true;
                        }
                        if (conflict || (notSwapped && !File.Exists(replaceSource)))
                        {
                            errorDetail = verifyDetail;
                            RecoveryRequired = true;
                            if (string.IsNullOrEmpty(LastLoadError) || conflict)
                            {
                                LastLoadError = errorDetail;
                            }
                            return false;
                        }
                        lastEx = replaceEx ?? new IOException(verifyDetail);
                    }
                    else
                    {
                        CleanupUnconsumedRollbackIntermediate(rollbackEvicted, writtenSha256, out errorDetail);
                        if (!string.IsNullOrEmpty(errorDetail))
                        {
                            RecoveryRequired = true;
                            LastLoadError = errorDetail;
                            return false;
                        }
                        lastEx = replaceEx;
                    }
                }
                else
                {
                    lastEx = new IOException("回滚前读取 links.json 未能确认其仍为本次写入内容（" +
                        (status == DiskReadStatus.Missing ? "文件已不存在" : readErr) + "），未执行覆盖");
                }

                if (attempt < maxAttempts)
                {
                    Thread.Sleep(Math.Min(100, 20 * attempt));
                }
            }

            errorDetail = lastEx != null ? (lastEx.GetType().Name + ": " + lastEx.Message) : "回滚主文件重试耗尽未完成";
            return false;
        }

        // 核验回滚中转文件 rollbackEvicted 内容是否等于 expectedCurrentHash：
        // 一致 -> 删除中转副本并返回 true；不一致 -> 绝不删除，优先移存 links.recovery-<guid>.json，标记 conflict=true 并返回 false。
        private bool VerifyRollbackEvicted(string rollbackEvicted, string expectedCurrentHash, out string detail, out bool conflict, out bool notSwapped)
        {
            detail = string.Empty;
            conflict = false;
            notSwapped = false;

            DiskReadStatus evStatus = TryReadFileBytes(rollbackEvicted, out byte[]? evictedBytes, out string evictedErr);
            if (evStatus == DiskReadStatus.Missing)
            {
                notSwapped = true;
                detail = "回滚替换未生成中转核验文件（替换未生效）：" + rollbackEvicted;
                return false;
            }
            if (evStatus != DiskReadStatus.Ok || evictedBytes == null)
            {
                conflict = true;
                string keptUnreadable = TryMoveToRecoveryJson(rollbackEvicted) ?? rollbackEvicted;
                detail = "回滚后无法读取中转文件以核验被换出的内容（" + evictedErr + "），已保留于 " + keptUnreadable + " 以防误删外部并发写入";
                RecoveryRequired = true;
                LastLoadError = detail;
                return false;
            }

            string evictedSha = ComputeSha256Hex(evictedBytes);
            if (!string.Equals(evictedSha, expectedCurrentHash, StringComparison.OrdinalIgnoreCase))
            {
                string? movedPath = TryMoveToRecoveryJson(rollbackEvicted);
                string keptPath = movedPath ?? rollbackEvicted;
                conflict = true;
                detail = "回滚 File.Replace 微秒窗内检测到外部并发新写入被换入中转文件（SHA-256 与回滚前预期不符），该外部文件已完整保留于 " +
                    keptPath + "（绝不删除、绝不丢失外部 v2）";
                RecoveryRequired = true;
                LastLoadError = detail;
                return false;
            }

            TryDeleteFileQuietly(rollbackEvicted);
            return true;
        }

        private void CleanupUnconsumedRollbackIntermediate(string rollbackEvicted, string expectedCurrentHash, out string conflictDetail)
        {
            conflictDetail = string.Empty;
            if (!File.Exists(rollbackEvicted))
            {
                return;
            }

            if (VerifyRollbackEvicted(rollbackEvicted, expectedCurrentHash, out string verifyDetail, out bool conflict, out _))
            {
                return;
            }
            if (conflict)
            {
                conflictDetail = verifyDetail;
            }
        }

        // 将 stagingBak 还原回 BackupPath 前先核对 BackupPath 当前仍等于本次刚晋升的 P_old 哈希（expectedPromotedSha256）。
        // 还原时绝不传 null，改用 evictedOldPrimary（links.oldprimary.<guid>.tmp）原子接住躺在 BackupPath 里的磁盘旧主文件。
        private bool TryRestoreStagingBakToBackupPath(CommitState commit, string expectedPromotedSha256, out string errorDetail)
        {
            errorDetail = string.Empty;
            Exception? lastEx = null;
            const int maxAttempts = 20;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                DiskReadStatus status = TryReadFileBytes(BackupPath, out byte[]? currentBytes, out string readErr);
                if (status == DiskReadStatus.Ok && currentBytes != null)
                {
                    string currentSha = ComputeSha256Hex(currentBytes);
                    if (string.IsNullOrEmpty(expectedPromotedSha256) ||
                        !string.Equals(currentSha, expectedPromotedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        errorDetail = "还原备份前核对发现 links.backup.json 已被外部再次改写（SHA-256 与本次晋升内容不符），已拒绝覆盖当前备份";
                        return false;
                    }

                    DiskReadStatus stagingBakStatusBeforeReplace = ProbePathPresence(commit.StagingBak, out string stagingBakBeforeErr);
                    if (stagingBakStatusBeforeReplace != DiskReadStatus.Ok)
                    {
                        errorDetail = stagingBakStatusBeforeReplace == DiskReadStatus.Missing
                            ? "stagingBak 原件不存在且备份尚未完成预期还原，无法确认备份归位：" + commit.StagingBak
                            : "还原备份前无法确认 stagingBak 状态（" + stagingBakBeforeErr + "），已保持保留：" + commit.StagingBak;
                        return false;
                    }

                    commit.KeepEvictedOldPrimary = true;
                    bool replaceThrew = false;
                    Exception? replaceEx = null;
                    try
                    {
                        File.Replace(commit.StagingBak, BackupPath, commit.EvictedOldPrimary, true);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        replaceThrew = true;
                        replaceEx = ex;
                    }

                    DiskReadStatus stagingBakAfterReplace = ProbePathPresence(commit.StagingBak, out _);
                    if (!replaceThrew || stagingBakAfterReplace == DiskReadStatus.Missing)
                    {
                        if (stagingBakAfterReplace == DiskReadStatus.Missing)
                        {
                            // stagingBak 已被原子还原进 BackupPath（三态探测明确确认原路径不存在）。
                            commit.KeepStagingBak = false;
                        }

                        TestCommitHook?.Invoke("after-restore-replace", commit);
                        DiskReadStatus evOldStatus = TryReadFileBytes(commit.EvictedOldPrimary, out byte[]? evictedOldBytes, out string evictedOldErr);
                        if (evOldStatus == DiskReadStatus.Missing)
                        {
                            if (stagingBakAfterReplace != DiskReadStatus.Missing)
                            {
                                lastEx = replaceEx ?? new IOException("还原备份替换未生效，stagingBak 仍在原位或状态未明：" + commit.StagingBak);
                            }
                            else
                            {
                                errorDetail = "stagingBak 已移入 BackupPath 但 evictedOldPrimary 中转文件缺失，已交由调用方按内存 P_old 副本兜底回滚主文件";
                                return false;
                            }
                        }
                        else if (evOldStatus == DiskReadStatus.Ok && evictedOldBytes != null &&
                            string.Equals(ComputeSha256Hex(evictedOldBytes), expectedPromotedSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            if (stagingBakAfterReplace == DiskReadStatus.Missing)
                            {
                                // evictedOldPrimary 中正是完好无损的磁盘旧主文件 P_old，保持 Keep=true 交由调用方回滚 FilePath。
                                commit.KeepEvictedOldPrimary = true;
                                return true;
                            }
                            lastEx = replaceEx ?? new IOException("中转文件已生成但 stagingBak 尚未确认完成替换，继续重试");
                        }
                        else
                        {
                            // 换出的内容不是预期 P_old（微秒窗内外部并发改写 BackupPath 或读取异常）：绝不删除该中转文件！
                            string? movedEvicted = TryMoveToRecoveryJson(commit.EvictedOldPrimary);
                            string keptEvicted = movedEvicted ?? commit.EvictedOldPrimary;
                            commit.KeepEvictedOldPrimary = movedEvicted == null &&
                                ProbePathPresence(commit.EvictedOldPrimary, out _) != DiskReadStatus.Missing;
                            errorDetail = "还原备份的 File.Replace 微秒窗内捕获到外部对 links.backup.json 的并发写入（中转文件 SHA-256 与预期旧主文件不符），" +
                                "被换出文件已完整保留于 " + keptEvicted + "（绝不删除）" +
                                (evOldStatus != DiskReadStatus.Ok ? "（读取核验提示：" + evictedOldErr + "）" : string.Empty);
                            RecoveryRequired = true;
                            LastLoadError = errorDetail;
                            return false;
                        }
                    }
                    else
                    {
                        lastEx = replaceEx;
                        DiskReadStatus strayStatus = ProbePathPresence(commit.EvictedOldPrimary, out string strayProbeErr);
                        if (strayStatus == DiskReadStatus.Ok)
                        {
                            string? strayMoved = TryMoveToRecoveryJson(commit.EvictedOldPrimary);
                            if (strayMoved != null)
                            {
                                commit.KeepEvictedOldPrimary = false;
                            }
                            else
                            {
                                commit.KeepEvictedOldPrimary = true;
                                errorDetail = "还原备份重试前发现残留中转文件无法移存，已原地保留：" + commit.EvictedOldPrimary;
                                RecoveryRequired = true;
                                LastLoadError = errorDetail;
                                return false;
                            }
                        }
                        else if (strayStatus == DiskReadStatus.IoError)
                        {
                            commit.KeepEvictedOldPrimary = true;
                            errorDetail = "还原备份重试前无法确认残留中转文件状态（" + strayProbeErr + "），已保持保留：" + commit.EvictedOldPrimary;
                            RecoveryRequired = true;
                            LastLoadError = errorDetail;
                            return false;
                        }
                    }
                }
                else
                {
                    lastEx = new IOException("还原备份前读取 links.backup.json 失败（" +
                        (status == DiskReadStatus.Missing ? "文件已不存在" : readErr) + "）");
                }

                if (attempt < maxAttempts)
                {
                    Thread.Sleep(Math.Min(100, 20 * attempt));
                }
            }

            errorDetail = lastEx != null ? (lastEx.GetType().Name + ": " + lastEx.Message) : "还原备份重试耗尽未完成";
            return false;
        }

        private string PreserveStagingOld(CommitState commit)
        {
            DiskReadStatus presence = ProbePathPresence(commit.StagingOld, out string probeErr);
            if (presence == DiskReadStatus.Missing)
            {
                return commit.StagingOld + "（已不在原暂存路径）";
            }
            if (presence == DiskReadStatus.IoError)
            {
                commit.KeepStagingOld = true;
                return commit.StagingOld + "（无法确认暂存文件状态：" + probeErr + "，已保持保留）";
            }

            string? keptPath = TryMoveToRecoveryJson(commit.StagingOld);
            if (keptPath != null)
            {
                commit.KeepStagingOld = false;
                return keptPath;
            }

            commit.KeepStagingOld = true;
            return commit.StagingOld;
        }

        private string PreserveStagingBak(CommitState commit)
        {
            DiskReadStatus presence = ProbePathPresence(commit.StagingBak, out string probeErr);
            if (presence == DiskReadStatus.Missing)
            {
                return commit.StagingBak + "（已不在原暂存路径）";
            }
            if (presence == DiskReadStatus.IoError)
            {
                commit.KeepStagingBak = true;
                return commit.StagingBak + "（无法确认暂存文件状态：" + probeErr + "，已保持保留）";
            }

            string? keptPath = TryMoveToRecoveryJson(commit.StagingBak);
            if (keptPath != null)
            {
                commit.KeepStagingBak = false;
                return keptPath;
            }

            commit.KeepStagingBak = true;
            return commit.StagingBak;
        }

        private string? TryWriteRecoveryJsonNewFile(byte[]? bytes)
        {
            if (bytes == null)
            {
                return null;
            }

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                string path = Path.Combine(StateDir, "links.recovery-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }
                    return path;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt == 3)
                    {
                        return null;
                    }
                    Thread.Sleep(30);
                }
            }
            return null;
        }

        private string? TryMoveToRecoveryJson(string sourcePath)
        {
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                string recoveryPath = Path.Combine(StateDir, "links.recovery-" + Guid.NewGuid().ToString("N") + ".json");
                try
                {
                    File.Move(sourcePath, recoveryPath);
                    return recoveryPath;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt < 5)
                    {
                        Thread.Sleep(50);
                    }
                }
            }
            return null;
        }

        private static bool TryValidateBackupBytesForFinalize(
            byte[]? bytes,
            out string? futureToken,
            out string invalidError,
            out LinkLoadErrorKind errorKind)
        {
            futureToken = null;
            invalidError = string.Empty;
            errorKind = LinkLoadErrorKind.None;
            if (bytes == null)
            {
                invalidError = "读取字节为空";
                errorKind = LinkLoadErrorKind.IoError;
                return false;
            }

            try
            {
                string text = StrictUtf8NoBom.GetString(bytes);
                if (text.Length > 0 && text[0] == '\uFEFF')
                {
                    text = text.Substring(1);
                }

                futureToken = StrictJsonScanner.FindFutureTopLevelVersionToken(text);
                if (futureToken != null)
                {
                    errorKind = LinkLoadErrorKind.FutureVersion;
                    return false;
                }

                var result = new CandidateResult();
                ParseAndValidateStore(text, result);
                if (result.IsFutureVersion)
                {
                    futureToken = result.RawVersionText;
                    errorKind = LinkLoadErrorKind.FutureVersion;
                    return false;
                }
                if (!result.IsValid)
                {
                    invalidError = "未通过版本 1 结构校验";
                    errorKind = LinkLoadErrorKind.SchemaInvalid;
                    return false;
                }
                return true;
            }
            catch (StoreSchemaException ex)
            {
                invalidError = ex.Message;
                errorKind = ex.ErrorKind;
                return false;
            }
            catch (Exception ex) when (ex is StrictJsonException || ex is DecoderFallbackException)
            {
                invalidError = ex.Message;
                errorKind = LinkLoadErrorKind.CorruptJson;
                return false;
            }
            catch (InvalidDataException ex)
            {
                invalidError = ex.Message;
                errorKind = LinkLoadErrorKind.SchemaInvalid;
                return false;
            }
        }

        private string BuildRollbackDiskDetail(string prefixMessage, out LinkLoadErrorKind errorKind)
        {
            CandidateResult p = InspectFile(FilePath);
            CandidateResult b = InspectFile(BackupPath);
            var parts = new List<string> { prefixMessage };
            errorKind = LinkLoadErrorKind.IoError;

            if (p.IsFutureVersion)
            {
                parts.Add(BuildPrimaryFutureVersionMessage(p.RawVersionText));
                errorKind = LinkLoadErrorKind.FutureVersion;
            }
            else if (!p.IsValid && p.ReadStatus != DiskReadStatus.Missing)
            {
                parts.Add(p.ErrorMessage);
            }

            if (b.IsFutureVersion)
            {
                parts.Add(BuildBackupFutureVersionMessage(b.RawVersionText));
                errorKind = LinkLoadErrorKind.FutureVersion;
            }
            else if (!b.IsValid && b.ReadStatus != DiskReadStatus.Missing)
            {
                parts.Add(b.ErrorMessage);
            }

            string msg = string.Join("；", parts);
            RecoveryRequired = true;
            LastLoadError = msg;
            LastLoadErrorKind = errorKind;
            return msg;
        }

        public LinkItem Upsert(LinkItem input)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            if (HasUnpairedSurrogate(input.Id) || HasUnpairedSurrogate(input.Name) || HasUnpairedSurrogate(input.Url) ||
                HasUnpairedSurrogate(input.Group) || HasUnpairedSurrogate(input.Note) ||
                HasUnpairedSurrogate(input.CreatedAt) || HasUnpairedSurrogate(input.UpdatedAt))
            {
                throw new ArgumentException("输入字段包含未配对的 UTF-16 代理项，拒绝写入。", nameof(input));
            }

            if (!string.IsNullOrEmpty(input.Id) && !string.Equals(input.Id, input.Id.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException("条目 Id 不允许包含首尾空白字符。", nameof(input));
            }

            return ExecuteWithStoreLock(() =>
            {
                List<LinkItem> items = PrepareWriteListCore("Upsert");
                StoreSnapshot? expectedSnapshot = _snapshot;

                string name = (input.Name ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(name))
                {
                    throw new ArgumentException("请填写显示名称。");
                }

                if (name.Length > 80)
                {
                    throw new ArgumentException("显示名称不能超过 80 个字符。");
                }

                if (!LinkValidation.Default.TryNormalizeUrl(input.Url, out string normalizedUrl, out string urlError))
                {
                    throw new ArgumentException(urlError);
                }

                string group = (input.Group ?? string.Empty).Trim();
                if (group.Length > 40)
                {
                    throw new ArgumentException("分组名称不能超过 40 个字符。");
                }

                string note = (input.Note ?? string.Empty).Trim();
                if (note.Length > 160)
                {
                    throw new ArgumentException("备注不能超过 160 个字符。");
                }

                string nowIso = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
                string id = input.Id ?? string.Empty;
                LinkItem? existing = string.IsNullOrEmpty(id)
                    ? null
                    : items.FirstOrDefault(x => string.Equals(x.Id.Trim(), id, StringComparison.OrdinalIgnoreCase));

                LinkItem saved;
                if (existing != null)
                {
                    existing.Name = name;
                    existing.Url = normalizedUrl;
                    existing.Group = group;
                    existing.Note = note;
                    if (string.IsNullOrWhiteSpace(existing.CreatedAt))
                    {
                        existing.CreatedAt = nowIso;
                    }
                    existing.UpdatedAt = nowIso;
                    saved = existing.Clone();
                }
                else
                {
                    int nextOrder;
                    if (items.Count == 0)
                    {
                        nextOrder = 0;
                    }
                    else
                    {
                        int maxOrder = items.Max(x => x.SortOrder);
                        if (maxOrder == int.MaxValue)
                        {
                            items = NormalizeSortOrder(items);
                            nextOrder = items.Count;
                        }
                        else
                        {
                            nextOrder = maxOrder + 1;
                        }
                    }

                    saved = new LinkItem
                    {
                        Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id,
                        Name = name,
                        Url = normalizedUrl,
                        Group = group,
                        Note = note,
                        SortOrder = nextOrder,
                        CreatedAt = nowIso,
                        UpdatedAt = nowIso
                    };
                    items.Add(saved);
                    saved = saved.Clone();
                }

                SaveCore(items, expectedSnapshot);
                return saved;
            });
        }

        public bool Delete(string id)
        {
            if (!string.IsNullOrEmpty(id) && !string.Equals(id, id.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException("条目 Id 不允许包含首尾空白字符。", nameof(id));
            }

            return ExecuteWithStoreLock(() =>
            {
                List<LinkItem> items = PrepareWriteListCore("Delete");
                StoreSnapshot? expectedSnapshot = _snapshot;
                EnsureWritable("Delete");

                if (string.IsNullOrEmpty(id))
                {
                    return false;
                }

                int removed = items.RemoveAll(x => string.Equals(x.Id.Trim(), id, StringComparison.OrdinalIgnoreCase));
                if (removed <= 0)
                {
                    return false;
                }

                SaveCore(items, expectedSnapshot);
                return true;
            });
        }

        public int RenameGroup(string oldGroup, string newGroup)
        {
            if (HasUnpairedSurrogate(oldGroup) || HasUnpairedSurrogate(newGroup))
            {
                throw new ArgumentException("分组名称包含未配对的 UTF-16 代理项，拒绝写入。");
            }

            return ExecuteWithStoreLock(() =>
            {
                List<LinkItem> items = PrepareWriteListCore("RenameGroup");
                StoreSnapshot? expectedSnapshot = _snapshot;

                string source = (oldGroup ?? string.Empty).Trim();
                string target = (newGroup ?? string.Empty).Trim();
                const StringComparison groupComparison = StringComparison.OrdinalIgnoreCase;
                if (source.Length == 0 || string.Equals(source, LinkItem.DefaultGroup, groupComparison))
                {
                    throw new ArgumentException("默认分组「常用网址」不能重命名。");
                }

                if (target.Length == 0 || target.Length > 40)
                {
                    throw new ArgumentException("请输入 1 到 40 个字符的分组名称。");
                }

                if (string.Equals(target, LinkItem.DefaultGroup, groupComparison))
                {
                    throw new ArgumentException("「常用网址」是默认分组名称，请换一个名称。");
                }

                List<LinkItem> changed = items.Where(item =>
                    string.Equals(item.DisplayGroup, source, groupComparison) &&
                    !string.Equals(item.Group, target, StringComparison.Ordinal)).ToList();
                if (changed.Count == 0)
                {
                    return 0;
                }

                if (!string.Equals(source, target, groupComparison) &&
                    items.Any(item => string.Equals(item.DisplayGroup, target, groupComparison)))
                {
                    throw new ArgumentException("已有同名分组，请换一个名称。");
                }

                string nowIso = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
                foreach (LinkItem item in changed)
                {
                    item.Group = target;
                    item.UpdatedAt = nowIso;
                }

                SaveCore(items, expectedSnapshot);
                return changed.Count;
            });
        }

        public bool MoveInGroup(string id, int delta)
        {
            if (!string.IsNullOrEmpty(id) && !string.Equals(id, id.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException("条目 Id 不允许包含首尾空白字符。", nameof(id));
            }

            return ExecuteWithStoreLock(() =>
            {
                List<LinkItem> items = PrepareWriteListCore("MoveInGroup");
                StoreSnapshot? expectedSnapshot = _snapshot;

                if (string.IsNullOrEmpty(id) || delta == 0)
                {
                    return false;
                }

                items = NormalizeSortOrder(items);
                LinkItem? target = items.FirstOrDefault(x => string.Equals(x.Id.Trim(), id, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                {
                    return false;
                }

                string targetGroup = target.DisplayGroup;
                List<LinkItem> groupItems = items
                    .Where(x => string.Equals(x.DisplayGroup, targetGroup, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                int currentPos = groupItems.IndexOf(target);
                int nextPos = currentPos + (delta < 0 ? -1 : 1);
                if (currentPos < 0 || nextPos < 0 || nextPos >= groupItems.Count)
                {
                    return false;
                }

                int tempOrder = groupItems[currentPos].SortOrder;
                groupItems[currentPos].SortOrder = groupItems[nextPos].SortOrder;
                groupItems[nextPos].SortOrder = tempOrder;
                groupItems[currentPos].UpdatedAt = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);
                groupItems[nextPos].UpdatedAt = groupItems[currentPos].UpdatedAt;

                SaveCore(items, expectedSnapshot);
                return true;
            });
        }

        public List<string> GetGroupNames(IEnumerable<LinkItem>? items)
        {
            var groups = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (items == null)
            {
                return groups;
            }

            foreach (LinkItem? item in items)
            {
                if (item == null)
                {
                    continue;
                }

                string group = item.DisplayGroup;
                if (seen.Add(group))
                {
                    groups.Add(group);
                }
            }

            return groups;
        }

        public List<LinkGroupSection> BuildGroups(IEnumerable<LinkItem>? items, string? query)
        {
            var result = new List<LinkGroupSection>();
            if (items == null)
            {
                return result;
            }

            string q = (query ?? string.Empty).Trim();
            var grouped = new Dictionary<string, List<LinkItem>>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();

            var ordered = items
                .Where(i => i != null)
                .Select((item, idx) => new { Item = item, Index = idx })
                .OrderBy(x => x.Item.SortOrder)
                .ThenBy(x => x.Index);

            foreach (var entry in ordered)
            {
                LinkItem item = entry.Item;
                if (!MatchesQuery(item, q))
                {
                    continue;
                }

                string groupKey = item.DisplayGroup;
                if (!grouped.TryGetValue(groupKey, out List<LinkItem>? bucket))
                {
                    bucket = new List<LinkItem>();
                    grouped[groupKey] = bucket;
                    order.Add(groupKey);
                }

                bucket.Add(item.Clone());
            }

            foreach (string key in order)
            {
                result.Add(new LinkGroupSection(key, grouped[key]));
            }

            return result;
        }

        private static bool MatchesQuery(LinkItem item, string query)
        {
            if (string.IsNullOrEmpty(query))
            {
                return true;
            }

            return ContainsIgnoreCase(item.Name, query) ||
                   ContainsIgnoreCase(item.Url, query) ||
                   ContainsIgnoreCase(item.DisplayHost, query) ||
                   ContainsIgnoreCase(item.DisplayGroup, query) ||
                   ContainsIgnoreCase(item.Note, query);
        }

        private static bool ContainsIgnoreCase(string? source, string value)
        {
            return !string.IsNullOrEmpty(source) &&
                   source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static List<LinkItem> NormalizeSortOrder(List<LinkItem> items)
        {
            List<LinkItem> sorted = items
                .Select((item, idx) => new { Item = item, Index = idx })
                .OrderBy(x => x.Item.SortOrder)
                .ThenBy(x => x.Index)
                .Select(x => x.Item)
                .ToList();
            for (int i = 0; i < sorted.Count; i++)
            {
                sorted[i].SortOrder = i;
            }
            return sorted;
        }

        private static List<LinkItem> CloneItems(IEnumerable<LinkItem>? items)
        {
            return items == null ? new List<LinkItem>() : items.Select(i => i.Clone()).ToList();
        }

        // 调用前必须已持有目录级进程锁与跨进程 Mutex（ExecuteWithStoreLock）。
        private List<LinkItem> PrepareWriteListCore(string operation)
        {
            EnsureWritable(operation);

            if (_snapshot == null || !_snapshot.HasLoaded)
            {
                LoadCore();
                EnsureWritable(operation);
            }

            string? conflict = CheckDiskConflict(_snapshot!, out bool futureOnDisk);
            if (conflict != null)
            {
                LinkLoadErrorKind kind = futureOnDisk ? LinkLoadErrorKind.FutureVersion : LinkLoadErrorKind.IoError;
                RegisterWriteConflictRefusal(conflict, kind);
                throw new WriteConflictException(operation + " 写前校验拒绝：" + conflict, kind);
            }

            return CloneItems(_snapshot!.Items);
        }

        private void EnsureWritable(string operation)
        {
            if (RecoveryRequired)
            {
                throw CreateProtectionException(operation);
            }
        }

        private InvalidOperationException CreateProtectionException(string operation)
        {
            return new InvalidOperationException(
                "网址数据处于只读保护模式（RecoveryRequired=true），已拒绝 " + operation +
                " 写入以保护原文件。详情：" + (LastLoadError ?? string.Empty));
        }

        private void RegisterWriteConflictRefusal(string conflictMessage, LinkLoadErrorKind errorKind)
        {
            // 写前冲突拒写绝不刷新快照、绝不把 RecoveryRequired 改回 false。
            RecoveryRequired = true;
            LastLoadError = conflictMessage;
            LastLoadErrorKind = errorKind;
        }

        private static StoreSnapshot CreateEmptySnapshot()
        {
            return new StoreSnapshot
            {
                HasLoaded = true,
                PrimaryExisted = false,
                PrimarySha256 = null,
                BackupExisted = false,
                BackupSha256 = null,
                Items = new List<LinkItem>(),
                TopLevelExtras = new List<RawField>(),
                ItemExtrasById = new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase)
            };
        }

        private static string BuildPrimaryFutureVersionMessage(string rawVersion)
        {
            return "links.json：不支持的数据版本 " + (rawVersion ?? string.Empty) + "（当前仅支持版本 1），已进入只读保护模式。";
        }

        private static string BuildBackupFutureVersionMessage(string rawVersion)
        {
            return "links.backup.json：不支持的数据版本 " + (rawVersion ?? string.Empty) + "（当前仅支持版本 1），备份为未来版本，已进入只读保护模式且绝不覆盖该备份。";
        }

        private string GetNormalizedStateDirKey()
        {
            string full = Path.GetFullPath(StateDir);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static object GetProcessLockForKey(string key)
        {
            lock (StateDirProcessLocksGuard)
            {
                if (!StateDirProcessLocks.TryGetValue(key, out object? existing))
                {
                    existing = new object();
                    StateDirProcessLocks[key] = existing;
                }
                return existing;
            }
        }

        private T ExecuteWithStoreLock<T>(Func<T> action)
        {
            string lockKey = GetNormalizedStateDirKey();
            object processLock = GetProcessLockForKey(lockKey);
            lock (processLock)
            {
                // 全进程统一仅使用同一套命名 Mutex，绝不降级为另一把 links.lock 文件锁造成双锁分裂；
                // 创建或获取命名 Mutex 失败一律 fail-closed 抛 InvalidOperationException 拒绝无锁执行。
                Mutex? mutex = null;
                bool mutexHeld = false;
                try
                {
                    try
                    {
                        mutex = new Mutex(false, BuildMutexName(lockKey));
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            "创建网址数据跨进程命名互斥锁失败，已拒绝在无统一互斥锁状态下执行（fail-closed，不降级文件锁）：" + ex.Message, ex);
                    }

                    try
                    {
                        mutexHeld = mutex.WaitOne(TimeSpan.FromSeconds(15));
                    }
                    catch (AbandonedMutexException)
                    {
                        // AbandonedMutexException 表示本线程已获得互斥锁所有权。
                        mutexHeld = true;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                        ex is System.Security.SecurityException || ex is ObjectDisposedException || ex is WaitHandleCannotBeOpenedException)
                    {
                        throw new InvalidOperationException(
                            "获取网址数据跨进程命名互斥锁失败，已拒绝在无统一互斥锁状态下执行（fail-closed，不降级文件锁）：" + ex.Message, ex);
                    }
                    if (!mutexHeld)
                    {
                        throw new InvalidOperationException("等待网址数据跨进程写入互斥锁超时，已取消本次操作以保护数据（fail-closed，不降级文件锁）。");
                    }

                    return action();
                }
                finally
                {
                    if (mutex != null)
                    {
                        if (mutexHeld)
                        {
                            try { mutex.ReleaseMutex(); } catch { }
                        }
                        mutex.Dispose();
                    }
                }
            }
        }

        private void ExecuteWithStoreLock(Action action)
        {
            ExecuteWithStoreLock<object?>(() =>
            {
                action();
                return null;
            });
        }

        private static string BuildMutexName(string normalizedKey)
        {
            return "Local\\Workbench.Links.Store." + ComputeSha256Hex(Utf8NoBom.GetBytes(normalizedKey.ToUpperInvariant()));
        }

        private DiskReadStatus ProbePathPresence(string path, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(path))
            {
                return DiskReadStatus.Missing;
            }

            PathPresenceProbe? hook = TestPathPresenceProbe;
            if (hook != null)
            {
                return hook(path, out error);
            }

            return TryReadFileBytes(path, out _, out error);
        }

        private static DiskReadStatus TryReadFileBytes(string path, out byte[]? bytes, out string error)
        {
            bytes = null;
            error = string.Empty;

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                bytes = ms.ToArray();
                return DiskReadStatus.Ok;
            }
            catch (FileNotFoundException ex)
            {
                return HandleOpenNotFound(path, ex, out bytes, out error);
            }
            catch (DirectoryNotFoundException ex)
            {
                return HandleOpenNotFound(path, ex, out bytes, out error);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return DiskReadStatus.IoError;
            }
        }

        private static DiskReadStatus HandleOpenNotFound(string path, Exception openEx, out byte[]? bytes, out string error)
        {
            bytes = null;
            error = string.Empty;
            DiskReadStatus probe = VerifyTrulyMissing(path, out string probeDetail);
            if (probe == DiskReadStatus.Missing)
            {
                return DiskReadStatus.Missing;
            }

            error = "打开返回 " + openEx.GetType().Name + "，但目录/条目核验未确认为不存在：" + probeDetail +
                    "（原始信息：" + openEx.Message + "）";
            return DiskReadStatus.IoError;
        }

        private static DiskReadStatus VerifyTrulyMissing(string path, out string detail)
        {
            detail = string.Empty;
            string fullPath = Path.GetFullPath(path);
            string targetName = Path.GetFileName(fullPath);
            string childToFind = targetName;
            string? currentDir = Path.GetDirectoryName(fullPath);

            while (!string.IsNullOrEmpty(currentDir))
            {
                FileSystemInfo[] entries;
                try
                {
                    entries = new DirectoryInfo(currentDir).GetFileSystemInfos();
                }
                catch (DirectoryNotFoundException)
                {
                    string? parentDir = Path.GetDirectoryName(currentDir);
                    if (string.Equals(parentDir, currentDir, StringComparison.OrdinalIgnoreCase))
                    {
                        return DiskReadStatus.Missing;
                    }
                    childToFind = Path.GetFileName(currentDir);
                    currentDir = parentDir;
                    continue;
                }
                catch (FileNotFoundException)
                {
                    string? parentDir = Path.GetDirectoryName(currentDir);
                    if (string.Equals(parentDir, currentDir, StringComparison.OrdinalIgnoreCase))
                    {
                        return DiskReadStatus.Missing;
                    }
                    childToFind = Path.GetFileName(currentDir);
                    currentDir = parentDir;
                    continue;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                {
                    detail = "目录枚举被拒绝或 IO 失败（" + currentDir + "）：" + ex.GetType().Name + ": " + ex.Message;
                    return DiskReadStatus.IoError;
                }

                bool found = false;
                foreach (FileSystemInfo entry in entries)
                {
                    if (string.Equals(entry.Name, childToFind, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }

                bool isImmediateParent = string.Equals(childToFind, targetName, StringComparison.Ordinal);
                if (isImmediateParent)
                {
                    if (found)
                    {
                        detail = "目录列表中存在同名条目但无法按文件打开（疑似 ACL 拒绝属性或读取）：" + fullPath;
                        return DiskReadStatus.IoError;
                    }
                    return DiskReadStatus.Missing;
                }

                if (found)
                {
                    detail = "子目录在父目录列表中存在但无法枚举内容（疑似 ACL 拒绝）：" + currentDir;
                    return DiskReadStatus.IoError;
                }
                return DiskReadStatus.Missing;
            }

            return DiskReadStatus.Missing;
        }

        private CandidateResult InspectFile(string path)
        {
            var result = new CandidateResult
            {
                ReadStatus = DiskReadStatus.Missing,
                Items = new List<LinkItem>(),
                TopLevelExtras = new List<RawField>(),
                ItemExtrasById = new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase),
                ErrorMessage = string.Empty,
                ErrorKind = LinkLoadErrorKind.None
            };

            DiskReadStatus status = TryReadFileBytes(path, out byte[]? bytes, out string ioError);
            result.ReadStatus = status;
            if (status == DiskReadStatus.Missing)
            {
                result.ErrorKind = LinkLoadErrorKind.Missing;
                return result;
            }
            if (status == DiskReadStatus.IoError)
            {
                result.ErrorKind = LinkLoadErrorKind.IoError;
                result.ErrorMessage = Path.GetFileName(path) + "：读取失败（非文件不存在）：" + ioError;
                return result;
            }

            result.RawBytes = bytes;
            string fileName = Path.GetFileName(path);
            try
            {
                string text = StrictUtf8NoBom.GetString(bytes!);
                if (text.Length > 0 && text[0] == '\uFEFF')
                {
                    text = text.Substring(1);
                }

                // 必须先词法预扫描顶层 version，任何 v1 大小写/结构/子树重复键报错都不得绕过未来版本保护。
                string? futureVersionRaw = StrictJsonScanner.FindFutureTopLevelVersionToken(text);
                if (futureVersionRaw != null)
                {
                    result.IsFutureVersion = true;
                    result.IsValid = false;
                    result.RawVersionText = futureVersionRaw;
                    result.ErrorKind = LinkLoadErrorKind.FutureVersion;
                    result.ErrorMessage = fileName + "：不支持的数据版本 " + futureVersionRaw + "（当前仅支持版本 1）";
                    return result;
                }

                ParseAndValidateStore(text, result);
                if (result.IsFutureVersion)
                {
                    result.ErrorKind = LinkLoadErrorKind.FutureVersion;
                    result.ErrorMessage = fileName + "：不支持的数据版本 " + result.RawVersionText + "（当前仅支持版本 1）";
                }
                return result;
            }
            catch (StoreSchemaException ex)
            {
                result.IsValid = false;
                result.Items = new List<LinkItem>();
                result.TopLevelExtras = new List<RawField>();
                result.ItemExtrasById = new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase);
                result.ErrorKind = ex.ErrorKind;
                result.ErrorMessage = fileName + "：" + ex.Message;
                return result;
            }
            catch (Exception ex) when (ex is StrictJsonException || ex is DecoderFallbackException)
            {
                result.IsValid = false;
                result.Items = new List<LinkItem>();
                result.TopLevelExtras = new List<RawField>();
                result.ItemExtrasById = new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase);
                result.ErrorKind = LinkLoadErrorKind.CorruptJson;
                result.ErrorMessage = fileName + "：" + ex.Message;
                return result;
            }
            catch (InvalidDataException ex)
            {
                result.IsValid = false;
                result.Items = new List<LinkItem>();
                result.TopLevelExtras = new List<RawField>();
                result.ItemExtrasById = new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase);
                result.ErrorKind = LinkLoadErrorKind.SchemaInvalid;
                result.ErrorMessage = fileName + "：" + ex.Message;
                return result;
            }
        }

        private static void ParseAndValidateStore(string text, CandidateResult result)
        {
            StrictJsonValue root = StrictJsonScanner.Parse(text);
            if (root.Kind != StrictJsonKind.Object)
            {
                throw ErrAt(text, root.Start, "root", "顶层必须为 JSON 对象");
            }

            if (!StrictJsonScanner.TryGetProperty(root, "version", out StrictJsonValue? versionNode) || versionNode == null)
            {
                throw ErrAt(text, root.Start, "version", "缺少 version 字段");
            }

            string rawVersionToken = versionNode.GetRaw(text);
            if (versionNode.Kind != StrictJsonKind.Number || !IsStrictIntegerSyntax(rawVersionToken))
            {
                throw ErrAt(text, versionNode.Start, "version", "必须为严格整数（拒绝字符串/小数/指数，收到 " + rawVersionToken + "）");
            }

            if (!int.TryParse(rawVersionToken, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int versionValue))
            {
                if (rawVersionToken.StartsWith("-", StringComparison.Ordinal))
                {
                    throw ErrAt(text, versionNode.Start, "version", "version < 1（负向整数溢出：" + rawVersionToken + "）");
                }

                result.IsFutureVersion = true;
                result.IsValid = false;
                result.RawVersionText = rawVersionToken;
                result.ErrorKind = LinkLoadErrorKind.FutureVersion;
                return;
            }

            if (versionValue > 1)
            {
                result.IsFutureVersion = true;
                result.IsValid = false;
                result.RawVersionText = rawVersionToken;
                result.ErrorKind = LinkLoadErrorKind.FutureVersion;
                return;
            }

            if (versionValue < 1)
            {
                throw ErrAt(text, versionNode.Start, "version", "不支持小于 1 的版本号（version < 1，收到 " + rawVersionToken + "）");
            }

            ValidateStandardKeyCasing(text, root, "顶层", TopLevelStandardKeys);

            if (!StrictJsonScanner.TryGetProperty(root, "items", out StrictJsonValue? itemsNode) || itemsNode == null)
            {
                throw ErrAt(text, root.Start, "items", "缺少 items 数组");
            }
            if (itemsNode.Kind != StrictJsonKind.Array || itemsNode.Items == null)
            {
                throw ErrAt(text, itemsNode.Start, "items", "必须为 JSON 数组（拒绝 string/object/null/number/bool）");
            }

            var items = new List<LinkItem>();
            var extrasById = new Dictionary<string, List<RawField>>(StringComparer.OrdinalIgnoreCase);
            var seenIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < itemsNode.Items.Count; i++)
            {
                StrictJsonValue entry = itemsNode.Items[i];
                string itemPath = "items[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                if (entry == null || entry.Kind != StrictJsonKind.Object)
                {
                    int pos = entry != null ? entry.Start : itemsNode.Start;
                    throw ErrAt(text, pos, itemPath, "条目必须为对象");
                }

                ValidateStandardKeyCasing(text, entry, itemPath, ItemStandardKeys);

                if (!StrictJsonScanner.TryGetProperty(entry, "id", out StrictJsonValue? idNode) || idNode == null || idNode.Kind != StrictJsonKind.String)
                {
                    throw ErrAt(text, idNode != null ? idNode.Start : entry.Start, itemPath + ".id", "必须存在且为字符串");
                }
                string id = idNode.StringValue ?? string.Empty;
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw ErrAt(text, idNode.Start, itemPath + ".id", "id 不能为空字符串或纯空白");
                }
                if (!string.Equals(id, id.Trim(), StringComparison.Ordinal))
                {
                    throw ErrAt(text, idNode.Start, itemPath + ".id", "id 不允许包含首尾空白字符（收到 \"" + id + "\"）");
                }
                string normId = id.Trim();
                if (seenIds.TryGetValue(normId, out int firstIndex))
                {
                    throw ErrAt(text, idNode.Start, itemPath + ".id",
                        "存在重复 id [" + id + "]（忽略大小写冲突，首次出现于 items[" + firstIndex.ToString(CultureInfo.InvariantCulture) + "].id）",
                        LinkLoadErrorKind.DuplicateId);
                }
                seenIds[normId] = i;

                string name = ReadRequiredNonEmptyString(text, entry, itemPath, "name");
                string url = ReadRequiredNonEmptyString(text, entry, itemPath, "url");
                string group = ReadOptionalNullableString(text, entry, itemPath, "group");
                string note = ReadOptionalNullableString(text, entry, itemPath, "note");
                string createdAt = ReadOptionalNullableString(text, entry, itemPath, "createdAt");
                string updatedAt = ReadOptionalNullableString(text, entry, itemPath, "updatedAt");

                int sortOrder = i;
                if (StrictJsonScanner.TryGetProperty(entry, "sortOrder", out StrictJsonValue? sortNode) &&
                    sortNode != null &&
                    sortNode.Kind != StrictJsonKind.Null)
                {
                    if (!TryParseStrictInt(text, sortNode, out int parsed))
                    {
                        throw ErrAt(text, sortNode.Start, itemPath + ".sortOrder",
                            "必须为 Int32 范围内的严格整数（禁止小数、指数或字符串，收到 " + sortNode.GetRaw(text) + "）");
                    }
                    sortOrder = parsed;
                }

                items.Add(new LinkItem
                {
                    Id = normId,
                    Name = name,
                    Url = url,
                    Group = group,
                    Note = note,
                    SortOrder = sortOrder,
                    CreatedAt = createdAt,
                    UpdatedAt = updatedAt
                });

                extrasById[normId] = CollectExtras(entry.Members, ItemStandardKeys, text);
            }

            result.Items = items;
            result.TopLevelExtras = CollectExtras(root.Members, TopLevelStandardKeys, text);
            result.ItemExtrasById = extrasById;
            result.IsValid = true;
            result.IsFutureVersion = false;
            result.ErrorKind = LinkLoadErrorKind.None;
        }

        private static void ValidateStandardKeyCasing(string text, StrictJsonValue obj, string scope, string[] standardKeys)
        {
            if (obj.Members == null)
            {
                return;
            }

            for (int m = 0; m < obj.Members.Count; m++)
            {
                StrictJsonMember member = obj.Members[m];
                foreach (string canonical in standardKeys)
                {
                    if (string.Equals(member.Name, canonical, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(member.Name, canonical, StringComparison.Ordinal))
                    {
                        throw ErrAt(text, member.KeyStart, scope,
                            "标准字段 \"" + canonical + "\" 存在非法大小写变体 \"" + member.Name + "\"（不允许大小写混用或重复）");
                    }
                }
            }
        }

        private static string ReadRequiredNonEmptyString(string text, StrictJsonValue entry, string itemPath, string field)
        {
            bool found = StrictJsonScanner.TryGetProperty(entry, field, out StrictJsonValue? node);
            string fieldPath = itemPath + "." + field;
            if (!found || node == null || node.Kind != StrictJsonKind.String)
            {
                throw ErrAt(text, node != null ? node.Start : entry.Start, fieldPath, "缺少非空字符串");
            }
            if (string.IsNullOrWhiteSpace(node.StringValue))
            {
                throw ErrAt(text, node.Start, fieldPath, "缺少非空字符串（不能为空串或纯空白）");
            }
            return node.StringValue!;
        }

        private static string ReadOptionalNullableString(string text, StrictJsonValue entry, string itemPath, string field)
        {
            if (!StrictJsonScanner.TryGetProperty(entry, field, out StrictJsonValue? node) ||
                node == null ||
                node.Kind == StrictJsonKind.Null)
            {
                return string.Empty;
            }
            if (node.Kind != StrictJsonKind.String)
            {
                throw ErrAt(text, node.Start, itemPath + "." + field, "必须为字符串或 null（空字符串 \"\" 合法）");
            }
            return node.StringValue ?? string.Empty;
        }

        private static List<RawField> CollectExtras(List<StrictJsonMember>? members, string[] standardKeys, string text)
        {
            var extras = new List<RawField>();
            if (members == null)
            {
                return extras;
            }

            foreach (StrictJsonMember member in members)
            {
                if (Array.IndexOf(standardKeys, member.Name) >= 0)
                {
                    continue;
                }
                extras.Add(new RawField
                {
                    Key = member.Name,
                    RawKey = member.RawKey,
                    RawJson = member.Value.GetRaw(text)
                });
            }
            return extras;
        }

        private static bool IsStrictIntegerSyntax(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }
            int i = raw[0] == '-' ? 1 : 0;
            if (i >= raw.Length)
            {
                return false;
            }
            for (; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c < '0' || c > '9')
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryParseStrictInt(string text, StrictJsonValue? node, out int value)
        {
            value = 0;
            if (node == null || node.Kind != StrictJsonKind.Number)
            {
                return false;
            }
            string raw = node.GetRaw(text);
            if (!IsStrictIntegerSyntax(raw))
            {
                return false;
            }
            return int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        private static StoreSchemaException ErrAt(
            string text,
            int pos,
            string path,
            string reason,
            LinkLoadErrorKind errorKind = LinkLoadErrorKind.SchemaInvalid)
        {
            return new StoreSchemaException(
                errorKind,
                path + "：" + reason + "（" + StrictJsonScanner.FormatPosition(text, pos) + "）");
        }

        private string? EvaluateUnloadedSaveRefusal(CandidateResult p, CandidateResult b)
        {
            if (p.IsFutureVersion)
            {
                RecoveryRequired = true;
                LastLoadError = BuildPrimaryFutureVersionMessage(p.RawVersionText);
                LastLoadErrorKind = LinkLoadErrorKind.FutureVersion;
                return LastLoadError;
            }

            if (b.IsFutureVersion)
            {
                RecoveryRequired = true;
                LastLoadError = BuildBackupFutureVersionMessage(b.RawVersionText);
                LastLoadErrorKind = LinkLoadErrorKind.FutureVersion;
                return LastLoadError;
            }

            if (p.ReadStatus == DiskReadStatus.IoError || b.ReadStatus == DiskReadStatus.IoError)
            {
                RecoveryRequired = true;
                var ioErrors = new List<string>();
                if (p.ReadStatus == DiskReadStatus.IoError) { ioErrors.Add(p.ErrorMessage); }
                if (b.ReadStatus == DiskReadStatus.IoError) { ioErrors.Add(b.ErrorMessage); }
                LastLoadError = string.Join("；", ioErrors) + "；未调用 Load() 拒绝无快照覆写。";
                LastLoadErrorKind = LinkLoadErrorKind.IoError;
                return LastLoadError;
            }

            bool primaryExists = p.ReadStatus != DiskReadStatus.Missing;
            bool backupExists = b.ReadStatus != DiskReadStatus.Missing;
            if (!primaryExists && !backupExists)
            {
                return null;
            }

            if (!p.IsValid && !b.IsValid)
            {
                RecoveryRequired = true;
                string backupErr = b.ReadStatus == DiskReadStatus.Missing
                    ? Path.GetFileName(BackupPath) + "：备份文件不存在"
                    : b.ErrorMessage;
                string pErr = string.IsNullOrEmpty(p.ErrorMessage) ? "links.json 结构异常" : p.ErrorMessage;
                LastLoadError = pErr + "；" + backupErr + "；未调用 Load() 拒绝无快照覆写。";
                LastLoadErrorKind = primaryExists ? p.ErrorKind : b.ErrorKind;
                return LastLoadError;
            }

            string detail;
            if (p.IsValid)
            {
                detail = Path.GetFileName(FilePath) + " 已存在且结构正常";
                LastLoadErrorKind = LinkLoadErrorKind.None;
            }
            else if (primaryExists)
            {
                detail = p.ErrorMessage + (b.IsValid ? "（备份可用但未加载）" : "（备份亦不可用）");
                LastLoadErrorKind = p.ErrorKind;
            }
            else
            {
                detail = Path.GetFileName(BackupPath) + " 已存在（主文件缺失但未加载）";
                LastLoadErrorKind = LinkLoadErrorKind.Missing;
            }
            LastLoadError = detail + "；本实例尚未调用 Load()，拒绝直接覆写。";
            return LastLoadError;
        }

        private string? CheckDiskConflict(StoreSnapshot snapshot, out bool futureVersionFound)
        {
            futureVersionFound = false;
            string? pConflict = CheckSinglePathConflict(FilePath, snapshot.PrimaryExisted, snapshot.PrimarySha256, out bool pFuture);
            string? bConflict = CheckSinglePathConflict(BackupPath, snapshot.BackupExisted, snapshot.BackupSha256, out bool bFuture);
            if (pFuture)
            {
                futureVersionFound = true;
                return pConflict;
            }
            if (bFuture)
            {
                futureVersionFound = true;
                return bConflict;
            }
            return pConflict ?? bConflict;
        }

        private static string? CheckSinglePathConflict(
            string path,
            bool expectedExisted,
            string? expectedSha256,
            out bool isFutureVersion)
        {
            isFutureVersion = false;
            string displayName = Path.GetFileName(path);
            DiskReadStatus status = TryReadFileBytes(path, out byte[]? currentBytes, out string readErr);
            if (status == DiskReadStatus.IoError)
            {
                return "写前校验无法读取当前 " + displayName + "（" + readErr + "），已拒绝写入以保护数据。";
            }

            if (status == DiskReadStatus.Ok && currentBytes != null)
            {
                string? futureToken = TryFindFutureVersionInBytes(currentBytes);
                if (futureToken != null)
                {
                    isFutureVersion = true;
                    return "写前校验发现 " + displayName + " 当前为不支持的数据版本 " + futureToken + "（未来版本），已拒绝写入并进入只读保护。";
                }
            }

            bool currentExists = status != DiskReadStatus.Missing;
            if (!expectedExisted)
            {
                if (currentExists)
                {
                    return "写前校验发现 " + displayName + " 在加载后被外部创建（快照记录文件不存在），已拒绝写入，请重新调用 Load()。";
                }
                return null;
            }

            if (!currentExists)
            {
                return "写前校验发现 " + displayName + " 在加载后已被外部删除（与快照不一致），已拒绝写入，请重新调用 Load()。";
            }
            if (currentBytes == null)
            {
                return "写前校验无法读取当前 " + displayName + " 内容，已拒绝写入以保护数据。";
            }

            string currentHash = ComputeSha256Hex(currentBytes);
            if (string.IsNullOrEmpty(expectedSha256) ||
                !string.Equals(currentHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return "写前校验发现 " + displayName + " 在加载后被外部修改（SHA-256 哈希不一致），已拒绝写入，请重新调用 Load()。";
            }
            return null;
        }

        private static string? TryFindFutureVersionInBytes(byte[] bytes)
        {
            try
            {
                string text = StrictUtf8NoBom.GetString(bytes);
                if (text.Length > 0 && text[0] == '\uFEFF')
                {
                    text = text.Substring(1);
                }
                return StrictJsonScanner.FindFutureTopLevelVersionToken(text);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        private static void ValidateItemsForSave(IList<LinkItem> list)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
            {
                string itemPath = "items[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                LinkItem? item = list[i];
                if (item == null)
                {
                    throw new ArgumentException(itemPath + " 为 null（不允许包含 null 元素）。");
                }
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    throw new ArgumentException(itemPath + ".id：待保存 Id 不能为空或纯空白。");
                }
                if (!string.Equals(item.Id, item.Id.Trim(), StringComparison.Ordinal))
                {
                    throw new ArgumentException(itemPath + ".id：待保存 Id 不允许包含首尾空白字符（收到 \"" + item.Id + "\"）。");
                }
                string normId = item.Id.Trim();
                if (!seen.Add(normId))
                {
                    throw new ArgumentException(itemPath + ".id：待保存列表存在重复 Id [" + item.Id + "]（Trim 后忽略大小写）。");
                }
                if (string.IsNullOrWhiteSpace(item.Name))
                {
                    throw new ArgumentException(itemPath + ".name：待保存条目 [" + normId + "] 的 Name 不能为空。");
                }
                if (string.IsNullOrWhiteSpace(item.Url))
                {
                    throw new ArgumentException(itemPath + ".url：待保存条目 [" + normId + "] 的 Url 不能为空。");
                }
                if (HasUnpairedSurrogate(item.Id) || HasUnpairedSurrogate(item.Name) || HasUnpairedSurrogate(item.Url) ||
                    HasUnpairedSurrogate(item.Group) || HasUnpairedSurrogate(item.Note) ||
                    HasUnpairedSurrogate(item.CreatedAt) || HasUnpairedSurrogate(item.UpdatedAt))
                {
                    throw new ArgumentException(itemPath + "：字段包含未配对的 UTF-16 代理项，拒绝写入。");
                }
            }
        }

        private static bool HasUnpairedSurrogate(string? s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return false;
            }
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                    {
                        return true;
                    }
                    i++;
                }
                else if (char.IsLowSurrogate(c))
                {
                    return true;
                }
            }
            return false;
        }

        private static string ComputeSha256Hex(byte[] bytes)
        {
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        private static void TryDeleteFileQuietly(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            for (int attempt = 1; attempt <= 6; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return;
                    }

                    File.Delete(path);
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt < 6)
                    {
                        Thread.Sleep(Math.Min(50, 10 * attempt));
                    }
                }
                catch
                {
                    return;
                }
            }
        }

        private static void ExecuteWithRetry(Action action)
        {
            const int maxAttempts = 20;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < maxAttempts)
                {
                    Thread.Sleep(Math.Min(100, 20 * attempt));
                }
            }
        }

        private static string SerializeStore(IList<LinkItem> items, StoreSnapshot snapshot)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.Append("  \"version\": 1");
            if (snapshot.TopLevelExtras != null)
            {
                foreach (RawField extra in snapshot.TopLevelExtras)
                {
                    sb.AppendLine(",");
                    sb.Append("  ");
                    if (!string.IsNullOrEmpty(extra.RawKey)) { sb.Append(extra.RawKey); }
                    else { AppendJsonString(sb, extra.Key); }
                    sb.Append(": ");
                    sb.Append(extra.RawJson);
                }
            }
            sb.AppendLine(",");
            sb.Append("  \"items\": [");
            if (items.Count == 0)
            {
                sb.AppendLine("]");
                sb.Append("}");
                return sb.ToString();
            }

            sb.AppendLine();
            for (int i = 0; i < items.Count; i++)
            {
                LinkItem item = items[i];
                sb.AppendLine("    {");
                sb.Append("      \"id\": "); AppendJsonString(sb, item.Id); sb.AppendLine(",");
                sb.Append("      \"name\": "); AppendJsonString(sb, item.Name); sb.AppendLine(",");
                sb.Append("      \"url\": "); AppendJsonString(sb, item.Url); sb.AppendLine(",");
                sb.Append("      \"group\": "); AppendJsonString(sb, item.Group); sb.AppendLine(",");
                sb.Append("      \"note\": "); AppendJsonString(sb, item.Note); sb.AppendLine(",");
                sb.Append("      \"sortOrder\": "); sb.Append(item.SortOrder.ToString(CultureInfo.InvariantCulture)); sb.AppendLine(",");
                sb.Append("      \"createdAt\": "); AppendJsonString(sb, item.CreatedAt); sb.AppendLine(",");
                sb.Append("      \"updatedAt\": "); AppendJsonString(sb, item.UpdatedAt);

                if (snapshot.ItemExtrasById != null &&
                    snapshot.ItemExtrasById.TryGetValue(item.Id.Trim(), out List<RawField>? itemExtras))
                {
                    foreach (RawField extra in itemExtras)
                    {
                        sb.AppendLine(",");
                        sb.Append("      ");
                        if (!string.IsNullOrEmpty(extra.RawKey)) { sb.Append(extra.RawKey); }
                        else { AppendJsonString(sb, extra.Key); }
                        sb.Append(": ");
                        sb.Append(extra.RawJson);
                    }
                }

                sb.AppendLine();
                sb.Append(i < items.Count - 1 ? "    }," : "    }");
                sb.AppendLine();
            }

            sb.AppendLine("  ]");
            sb.Append("}");
            return sb.ToString();
        }

        private static void AppendJsonString(StringBuilder sb, string? value)
        {
            sb.Append('"');
            if (!string.IsNullOrEmpty(value))
            {
                foreach (char ch in value)
                {
                    switch (ch)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (ch < 32 || char.IsSurrogate(ch))
                            {
                                sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)ch);
                            }
                            else
                            {
                                sb.Append(ch);
                            }
                            break;
                    }
                }
            }
            sb.Append('"');
        }
    }
}
