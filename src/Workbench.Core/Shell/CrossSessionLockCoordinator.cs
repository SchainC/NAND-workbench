using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Workbench.Core.Common;
using Workbench.Core.Infrastructure;

namespace Workbench.Core.Shell
{
    public enum LockFailureReason
    {
        MutexHeld,
        DirectoryLockHeld
    }

    public sealed class LockOwnerInfo
    {
        [JsonPropertyName("pid")]
        public int Pid { get; init; }

        [JsonPropertyName("processName")]
        public string ProcessName { get; init; } = string.Empty;

        [JsonPropertyName("machineName")]
        public string MachineName { get; init; } = string.Empty;

        [JsonPropertyName("acquiredUtc")]
        public DateTimeOffset AcquiredUtc { get; init; }

        [JsonPropertyName("stateDir")]
        public string StateDir { get; init; } = string.Empty;
    }

    public sealed class LockAcquireFailure
    {
        public LockFailureReason Reason { get; init; }
        public string StateDir { get; init; } = string.Empty;
        public string MutexName { get; init; } = string.Empty;
        public string WakeMessageName { get; init; } = string.Empty;
        public int ExitCode { get; init; } = SingleInstanceIdentity.DuplicateExitCode;
        public LockOwnerInfo? ExistingOwner { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    public sealed class CrossSessionLockCoordinator : IDisposable
    {
        public const int DuplicateExitCode = SingleInstanceIdentity.DuplicateExitCode;
        public const string LockFileName = ".workbench.lock";
        public const string LockInfoFileName = ".workbench.lock.info";
        public const string TraeSyncLockRelativePath = "usage/trae-sync.lock";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private Mutex? _mutex;
        private StateDirectoryLock? _dirLock;
        private bool _mutexOwned;
        private int _ownerThreadId;
        private int _disposed;

        public string StateDir { get; }
        public string MutexName { get; }
        public string WakeMessageName { get; }
        public string LockFilePath { get; }
        public string LockInfoFilePath { get; }
        public LockOwnerInfo OwnerInfo { get; }
        public bool RecoveredAbandonedMutex { get; }

        private CrossSessionLockCoordinator(
            string stateDir,
            string mutexName,
            string wakeMessageName,
            string lockFilePath,
            string lockInfoFilePath,
            LockOwnerInfo ownerInfo,
            Mutex mutex,
            StateDirectoryLock dirLock,
            int ownerThreadId,
            bool recoveredAbandonedMutex)
        {
            StateDir = stateDir;
            MutexName = mutexName;
            WakeMessageName = wakeMessageName;
            LockFilePath = lockFilePath;
            LockInfoFilePath = lockInfoFilePath;
            OwnerInfo = ownerInfo;
            _mutex = mutex;
            _dirLock = dirLock;
            _mutexOwned = true;
            _ownerThreadId = ownerThreadId;
            RecoveredAbandonedMutex = recoveredAbandonedMutex;
        }

        public static bool TryAcquire(
            string stateDir,
            out CrossSessionLockCoordinator? handle,
            out LockAcquireFailure? failure)
        {
            handle = null;
            failure = null;

            string canonicalDir = StartupPathGuard.NormalizeStateDirectory(stateDir);
            string mutexName = SingleInstanceIdentity.GetMutexName(canonicalDir);
            string wakeMessageName = SingleInstanceIdentity.GetWakeMessageName(canonicalDir);
            string lockInfoPath = Path.Combine(canonicalDir, LockInfoFileName);

            Mutex? mutex = null;
            bool mutexOwned = false;
            bool recoveredAbandoned = false;
            int currentThreadId = Environment.CurrentManagedThreadId;

            try
            {
                mutex = new Mutex(initiallyOwned: true, name: mutexName, createdNew: out bool createdNew);
                if (createdNew)
                {
                    mutexOwned = true;
                }
                else
                {
                    try
                    {
                        mutexOwned = mutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        mutexOwned = true;
                        recoveredAbandoned = true;
                    }
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                SafeDisposeMutex(mutex, owned: false, currentThreadId);
                failure = new LockAcquireFailure
                {
                    Reason = LockFailureReason.MutexHeld,
                    StateDir = canonicalDir,
                    MutexName = mutexName,
                    WakeMessageName = wakeMessageName,
                    ExitCode = DuplicateExitCode,
                    ExistingOwner = TryReadOwnerInfo(canonicalDir),
                    Message = $"无法访问单实例互斥锁 \"{mutexName}\"：{ex.Message}"
                };
                return false;
            }

            if (!mutexOwned || mutex == null)
            {
                SafeDisposeMutex(mutex, owned: false, currentThreadId);
                failure = new LockAcquireFailure
                {
                    Reason = LockFailureReason.MutexHeld,
                    StateDir = canonicalDir,
                    MutexName = mutexName,
                    WakeMessageName = wakeMessageName,
                    ExitCode = DuplicateExitCode,
                    ExistingOwner = TryReadOwnerInfo(canonicalDir),
                    Message = $"另一个实例已持有状态目录 \"{canonicalDir}\" 的单实例互斥锁。"
                };
                return false;
            }

            StateDirectoryLock? dirLock = null;
            try
            {
                dirLock = StateDirectoryLock.TryAcquire(canonicalDir);
                if (dirLock == null)
                {
                    SafeDisposeMutex(mutex, owned: true, currentThreadId);
                    failure = new LockAcquireFailure
                    {
                        Reason = LockFailureReason.DirectoryLockHeld,
                        StateDir = canonicalDir,
                        MutexName = mutexName,
                        WakeMessageName = wakeMessageName,
                        ExitCode = DuplicateExitCode,
                        ExistingOwner = TryReadOwnerInfo(canonicalDir),
                        Message = $"状态目录锁文件 \"{Path.Combine(canonicalDir, LockFileName)}\" 正被其他进程或会话占用。"
                    };
                    return false;
                }

                LockOwnerInfo ownerInfo = CreateCurrentOwnerInfo(canonicalDir);
                TryWriteOwnerInfo(lockInfoPath, ownerInfo);

                handle = new CrossSessionLockCoordinator(
                    canonicalDir,
                    mutexName,
                    wakeMessageName,
                    dirLock.LockFilePath,
                    lockInfoPath,
                    ownerInfo,
                    mutex,
                    dirLock,
                    currentThreadId,
                    recoveredAbandoned);
                return true;
            }
            catch
            {
                SafeDisposeLock(dirLock);
                SafeDisposeMutex(mutex, owned: true, currentThreadId);
                throw;
            }
        }

        public static LockOwnerInfo? TryReadOwnerInfo(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                return null;
            }

            try
            {
                string canonicalDir = StartupPathGuard.NormalizeStateDirectory(stateDir);
                string infoPath = Path.Combine(canonicalDir, LockInfoFileName);
                if (!File.Exists(infoPath))
                {
                    return null;
                }

                using var fs = new FileStream(
                    infoPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                string json = reader.ReadToEnd();
                return JsonSerializer.Deserialize<LockOwnerInfo>(json, JsonOptions);
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is JsonException ||
                ex is ArgumentException)
            {
                return null;
            }
        }

        public static bool IsTraeSyncLockHeld(string stateDir)
        {
            string canonicalDir = StartupPathGuard.NormalizeStateDirectory(stateDir);
            string lockPath = Path.Combine(canonicalDir, "usage", "trae-sync.lock");
            if (!File.Exists(lockPath))
            {
                return false;
            }

            try
            {
                using var probe = new FileStream(
                    lockPath,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None);
                return false;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Delete advisory metadata while still holding the exclusive directory lock
            // so a waiting successor cannot have its freshly written info file deleted.
            TryDeleteOwnerInfo(LockInfoFilePath);

            StateDirectoryLock? dirLock = _dirLock;
            _dirLock = null;
            SafeDisposeLock(dirLock);

            Mutex? mutex = _mutex;
            bool owned = _mutexOwned;
            int ownerThreadId = _ownerThreadId;
            _mutex = null;
            _mutexOwned = false;
            SafeDisposeMutex(mutex, owned, ownerThreadId);
        }

        private static LockOwnerInfo CreateCurrentOwnerInfo(string canonicalDir)
        {
            string processName;
            using (Process current = Process.GetCurrentProcess())
            {
                processName = current.ProcessName;
            }

            return new LockOwnerInfo
            {
                Pid = Environment.ProcessId,
                ProcessName = processName,
                MachineName = Environment.MachineName,
                AcquiredUtc = DateTimeOffset.UtcNow,
                StateDir = canonicalDir
            };
        }

        private static void TryWriteOwnerInfo(string infoPath, LockOwnerInfo ownerInfo)
        {
            try
            {
                string json = JsonSerializer.Serialize(ownerInfo, JsonOptions);
                AtomicJsonWriter.WriteAtomic(infoPath, json);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Advisory metadata must not fail lock acquisition or leak held handles.
            }
        }

        private static void TryDeleteOwnerInfo(string infoPath)
        {
            try
            {
                if (File.Exists(infoPath))
                {
                    File.Delete(infoPath);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
        }

        private static void SafeDisposeLock(StateDirectoryLock? dirLock)
        {
            if (dirLock != null)
            {
                try { dirLock.Dispose(); } catch { }
            }
        }

        private static void SafeDisposeMutex(Mutex? mutex, bool owned, int ownerThreadId)
        {
            if (mutex == null)
            {
                return;
            }

            if (owned && Environment.CurrentManagedThreadId == ownerThreadId)
            {
                try { mutex.ReleaseMutex(); } catch (ApplicationException) { } catch (ObjectDisposedException) { }
            }

            try { mutex.Dispose(); } catch { }
        }
    }
}
