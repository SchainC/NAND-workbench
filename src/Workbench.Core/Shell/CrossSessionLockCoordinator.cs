using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Common;
using Workbench.Core.Infrastructure;

namespace Workbench.Core.Shell
{
    public enum LockFailureReason
    {
        MutexHeld,
        DirectoryLockHeld,
        UnsafePath,
        DirectoryLockUnavailable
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

        private readonly MutexOwner _mutexOwner;
        private readonly StateDirectoryLock _dirLock;
        private readonly object _disposeGate = new object();
        private bool _disposed;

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
            MutexOwner mutexOwner,
            StateDirectoryLock dirLock,
            bool recoveredAbandonedMutex)
        {
            StateDir = stateDir;
            MutexName = mutexName;
            WakeMessageName = wakeMessageName;
            LockFilePath = lockFilePath;
            LockInfoFilePath = lockInfoFilePath;
            OwnerInfo = ownerInfo;
            _mutexOwner = mutexOwner;
            _dirLock = dirLock;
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
            string lockPath = Path.Combine(canonicalDir, LockFileName);
            string lockInfoPath = Path.Combine(canonicalDir, LockInfoFileName);

            try
            {
                ReparsePointGuard.ValidatePath(lockPath);
                ReparsePointGuard.ValidatePath(lockInfoPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                failure = Failure(LockFailureReason.UnsafePath, ex.Message, StartupPathGuard.RefusedExitCode);
                return false;
            }

            var mutexOwner = new MutexOwner(mutexName);
            StateDirectoryLock? dirLock = null;
            try
            {
                bool acquired;
                bool recoveredAbandoned;
                try
                {
                    (acquired, recoveredAbandoned) = mutexOwner.WaitForAcquisition();
                }
                catch (UnauthorizedAccessException ex)
                {
                    failure = Failure(LockFailureReason.MutexHeld, $"无法访问单实例互斥锁 \"{mutexName}\"：{ex.Message}");
                    return false;
                }
                if (!acquired)
                {
                    failure = Failure(LockFailureReason.MutexHeld, $"另一个实例已持有状态目录 \"{canonicalDir}\" 的单实例互斥锁。");
                    return false;
                }

                try
                {
                    ReparsePointGuard.ValidatePath(lockPath);
                    ReparsePointGuard.ValidatePath(lockInfoPath);
                    dirLock = StateDirectoryLock.TryAcquire(canonicalDir);
                    ReparsePointGuard.ValidatePath(lockInfoPath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    failure = Failure(LockFailureReason.DirectoryLockUnavailable, ex.Message, StartupPathGuard.RefusedExitCode);
                    return false;
                }
                if (dirLock == null)
                {
                    failure = Failure(LockFailureReason.DirectoryLockHeld, $"状态目录锁文件 \"{lockPath}\" 正被其他进程或会话占用。");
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
                    mutexOwner,
                    dirLock,
                    recoveredAbandoned);
                return true;
            }
            finally
            {
                if (handle == null)
                {
                    dirLock?.Dispose();
                    mutexOwner.Dispose();
                }
            }

            LockAcquireFailure Failure(LockFailureReason reason, string message, int exitCode = DuplicateExitCode) =>
                new LockAcquireFailure
                {
                    Reason = reason,
                    StateDir = canonicalDir,
                    MutexName = mutexName,
                    WakeMessageName = wakeMessageName,
                    ExitCode = exitCode,
                    ExistingOwner = exitCode == DuplicateExitCode ? TryReadOwnerInfo(canonicalDir) : null,
                    Message = message
                };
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
                ReparsePointGuard.ValidatePath(infoPath);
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
            ReparsePointGuard.ValidatePath(lockPath);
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
            lock (_disposeGate)
            {
                if (_disposed)
                {
                    return;
                }

                // Remove metadata under the exclusive directory lock before releasing the mutex.
                TryDeleteOwnerInfo(LockInfoFilePath);
                _dirLock.Dispose();
                _mutexOwner.Dispose();
                _disposed = true;
            }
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
                ReparsePointGuard.ValidatePath(infoPath);
                File.Delete(infoPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
        }

        private sealed class MutexOwner : IDisposable
        {
            private readonly ManualResetEventSlim _release = new ManualResetEventSlim();
            private readonly TaskCompletionSource<(bool Acquired, bool RecoveredAbandoned)> _acquisition = new();
            private readonly Thread _thread;

            public MutexOwner(string name)
            {
                _thread = new Thread(() => Run(name)) { IsBackground = true };
                try
                {
                    _thread.Start();
                }
                catch
                {
                    _release.Dispose();
                    throw;
                }
            }

            public (bool Acquired, bool RecoveredAbandoned) WaitForAcquisition() =>
                _acquisition.Task.GetAwaiter().GetResult();

            public void Dispose()
            {
                _release.Set();
                _thread.Join();
                _release.Dispose();
            }

            private void Run(string name)
            {
                try
                {
                    using var mutex = new Mutex(initiallyOwned: false, name);
                    bool acquired;
                    bool recoveredAbandoned = false;
                    try
                    {
                        acquired = mutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        acquired = true;
                        recoveredAbandoned = true;
                    }

                    _acquisition.SetResult((acquired, recoveredAbandoned));
                    if (acquired)
                    {
                        try
                        {
                            _release.Wait();
                        }
                        finally
                        {
                            mutex.ReleaseMutex();
                        }
                    }
                }
                catch (Exception ex) when (!_acquisition.Task.IsCompleted)
                {
                    _acquisition.SetException(ex);
                }
            }
        }
    }
}
