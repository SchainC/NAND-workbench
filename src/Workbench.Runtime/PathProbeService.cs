using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Workbench.Runtime
{
    public enum PathProbeState
    {
        Pending = 0,
        Accessible = 1,
        Inaccessible = 2,
        Timeout = 3,
        Busy = 4
    }

    public enum PathProbePoolKind
    {
        Local = 0,
        Network = 1
    }

    public static class PathProbeText
    {
        public const string Pending = "检查中…";
        public const string Accessible = "可访问";
        public const string Inaccessible = "无法访问";
        public const string Timeout = "超时";
        public const string Busy = "探测队列繁忙";

        public static string FromState(PathProbeState state)
        {
            switch (state)
            {
                case PathProbeState.Accessible: return Accessible;
                case PathProbeState.Inaccessible: return Inaccessible;
                case PathProbeState.Timeout: return Timeout;
                case PathProbeState.Busy: return Busy;
                default: return Pending;
            }
        }
    }

    public sealed class PathProbeResult
    {
        public long Generation { get; private set; }
        public long RequestId { get; private set; }
        public string Tag { get; private set; }
        public string Path { get; private set; }
        public string NormalizedKey { get; private set; }
        public PathProbeState State { get; private set; }
        public string StatusText { get; private set; }
        public PathProbePoolKind Pool { get; private set; }
        public bool FromCache { get; private set; }
        public bool IsFinal { get; private set; }
        public double DurationMs { get; private set; }
        public string ErrorMessage { get; private set; }

        public PathProbeResult(
            long generation,
            long requestId,
            string tag,
            string path,
            string normalizedKey,
            PathProbeState state,
            PathProbePoolKind pool,
            bool fromCache,
            bool isFinal,
            double durationMs,
            string errorMessage)
        {
            Generation = generation;
            RequestId = requestId;
            Tag = tag ?? string.Empty;
            Path = path ?? string.Empty;
            NormalizedKey = normalizedKey ?? string.Empty;
            State = state;
            StatusText = PathProbeText.FromState(state);
            Pool = pool;
            FromCache = fromCache;
            IsFinal = isFinal;
            DurationMs = durationMs;
            ErrorMessage = errorMessage ?? string.Empty;
        }
    }

    public sealed class PathProbeService : IDisposable
    {
        public const int MaxWaitersPerProbe = 64;
        public const int MaxCacheEntries = 256;

        private sealed class CacheEntry
        {
            public PathProbeState State;
            public PathProbePoolKind Pool;
            public long TimestampMs;
            public long Generation;
            public long DriveSnapshotVersion;
            public string ErrorMessage;
        }

        private sealed class Waiter
        {
            public long Generation;
            public long RequestId;
            public string Tag;
            public string OriginalPath;
            public string NormalizedKey;
            public PathProbePoolKind Pool;
            public long EnqueuedAtMs;
            public long DeadlineMs;
            public bool Settled;
        }

        private sealed class InFlightProbe
        {
            public string NormalizedKey;
            public string ProbePath;
            public PathProbePoolKind Pool;
            public long PhysicalStartGen;
            public long MaxSubscribedGen;
            public long DriveSnapshotVersion;
            public readonly List<Waiter> Waiters = new List<Waiter>();
            public LinkedListNode<InFlightProbe> QueueNode;
            public bool Started;
            public bool Completed;
        }

        private sealed class BoundedPool
        {
            private readonly PathProbeService _owner;
            private readonly PathProbePoolKind _kind;
            private readonly int _workerCount;
            private readonly int _maxQueue;
            private readonly object _queueLock = new object();
            private readonly LinkedList<InFlightProbe> _queue = new LinkedList<InFlightProbe>();
            private readonly Thread[] _workers;
            private int _activeCount;
            private bool _stopped;

            public int ActiveWorkers
            {
                get { return Volatile.Read(ref _activeCount); }
            }

            public int QueuedCount
            {
                get
                {
                    lock (_queueLock)
                    {
                        return _queue.Count;
                    }
                }
            }

            public int WorkerCapacity
            {
                get { return _workerCount; }
            }

            public BoundedPool(PathProbeService owner, PathProbePoolKind kind, int workerCount, int maxQueue)
            {
                _owner = owner;
                _kind = kind;
                _workerCount = workerCount;
                _maxQueue = maxQueue;
                _workers = new Thread[workerCount];
                for (int i = 0; i < workerCount; i++)
                {
                    Thread t = new Thread(WorkerLoop);
                    t.IsBackground = true;
                    t.Name = "WbPathProbe-" + kind + "-" + (i + 1);
                    t.Start();
                    _workers[i] = t;
                }
            }

            public bool TryEnqueue(InFlightProbe item)
            {
                lock (_queueLock)
                {
                    if (_stopped || _queue.Count >= _maxQueue)
                    {
                        return false;
                    }

                    item.QueueNode = _queue.AddLast(item);
                    Monitor.Pulse(_queueLock);
                    return true;
                }
            }

            public bool TryRemoveQueued(InFlightProbe item)
            {
                lock (_queueLock)
                {
                    LinkedListNode<InFlightProbe> node = item.QueueNode;
                    if (node == null)
                    {
                        return false;
                    }

                    _queue.Remove(node);
                    item.QueueNode = null;
                    return true;
                }
            }

            public void Stop()
            {
                lock (_queueLock)
                {
                    if (_stopped)
                    {
                        return;
                    }

                    _stopped = true;
                    while (_queue.First != null)
                    {
                        LinkedListNode<InFlightProbe> node = _queue.First;
                        node.Value.QueueNode = null;
                        _queue.RemoveFirst();
                    }
                    Monitor.PulseAll(_queueLock);
                }
            }

            private void WorkerLoop()
            {
                while (true)
                {
                    InFlightProbe work = null;
                    lock (_queueLock)
                    {
                        while (!_stopped && _queue.Count == 0)
                        {
                            Monitor.Wait(_queueLock);
                        }

                        if (_stopped)
                        {
                            return;
                        }

                        LinkedListNode<InFlightProbe> first = _queue.First;
                        work = first.Value;
                        work.QueueNode = null;
                        _queue.RemoveFirst();
                    }

                    if (work.Completed)
                    {
                        continue;
                    }

                    Interlocked.Increment(ref _activeCount);
                    try
                    {
                        _owner.ExecutePhysicalProbe(work);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeCount);
                    }
                }
            }
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, CacheEntry> _cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, InFlightProbe> _inFlight = new Dictionary<string, InFlightProbe>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _pathInvalidatedGen = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<char, PathProbePoolKind> _driveSnapshot = new Dictionary<char, PathProbePoolKind>();
        private readonly HashSet<char> _observedDrives = new HashSet<char>();
        private readonly Queue<PathProbeResult> _completed = new Queue<PathProbeResult>();
        private readonly Func<string, bool> _probeFunc;
        private readonly Func<string, PathProbePoolKind> _customClassifier;
        private readonly Func<char, PathProbePoolKind> _customDriveTypeProvider;
        private readonly Func<long> _clockMs;
        private readonly BoundedPool _localPool;
        private readonly BoundedPool _networkPool;
        private readonly int _timeoutMs;
        private readonly int _ttlMs;
        private readonly System.Diagnostics.Stopwatch _stopwatch = System.Diagnostics.Stopwatch.StartNew();
        private readonly Timer _watchdog;
        private readonly char _systemDriveLetter;

        private long _generation;
        private long _globalCacheClearedGen;
        private long _driveSnapshotVersion = 1;
        private long _requestSeq;
        private int _unsettledCount;
        private int _pendingCount;
        private bool _watchdogRunning;
        private bool _driveRefreshRunning;
        private bool _driveRefreshPending;
        private bool _disposed;

        public PathProbeService()
            : this(1500, 15000, 2, 4, 32, 32, null, null, null, null)
        {
        }

        public PathProbeService(
            int timeoutMs,
            int ttlMs,
            int localWorkers,
            int networkWorkers,
            int localQueueLimit,
            int networkQueueLimit,
            Func<string, bool> probeFunc,
            Func<string, PathProbePoolKind> classifier)
            : this(timeoutMs, ttlMs, localWorkers, networkWorkers, localQueueLimit, networkQueueLimit, probeFunc, classifier, null, null)
        {
        }

        public PathProbeService(
            int timeoutMs,
            int ttlMs,
            int localWorkers,
            int networkWorkers,
            int localQueueLimit,
            int networkQueueLimit,
            Func<string, bool> probeFunc,
            Func<string, PathProbePoolKind> classifier,
            Func<long> clockMs)
            : this(timeoutMs, ttlMs, localWorkers, networkWorkers, localQueueLimit, networkQueueLimit, probeFunc, classifier, clockMs, null)
        {
        }

        public PathProbeService(
            int timeoutMs,
            int ttlMs,
            int localWorkers,
            int networkWorkers,
            int localQueueLimit,
            int networkQueueLimit,
            Func<string, bool> probeFunc,
            Func<string, PathProbePoolKind> classifier,
            Func<long> clockMs,
            Func<char, PathProbePoolKind> driveTypeProvider)
        {
            if (timeoutMs <= 0) throw new ArgumentOutOfRangeException("timeoutMs");
            if (ttlMs < 0) throw new ArgumentOutOfRangeException("ttlMs");
            if (localWorkers <= 0) throw new ArgumentOutOfRangeException("localWorkers");
            if (networkWorkers <= 0) throw new ArgumentOutOfRangeException("networkWorkers");
            if (localQueueLimit <= 0) throw new ArgumentOutOfRangeException("localQueueLimit");
            if (networkQueueLimit <= 0) throw new ArgumentOutOfRangeException("networkQueueLimit");

            _timeoutMs = timeoutMs;
            _ttlMs = ttlMs;
            _probeFunc = probeFunc ?? DefaultProbeExists;
            _customClassifier = classifier;
            _customDriveTypeProvider = driveTypeProvider;
            _clockMs = clockMs ?? DefaultClockMs;

            // 仅基于纯字符串预置系统盘为本地固定盘，构造过程零 I/O。
            _systemDriveLetter = GetSystemDriveLetterNoIo();
            if (_systemDriveLetter != '\0')
            {
                _driveSnapshot[_systemDriveLetter] = PathProbePoolKind.Local;
                _observedDrives.Add(_systemDriveLetter);
            }

            _localPool = new BoundedPool(this, PathProbePoolKind.Local, localWorkers, localQueueLimit);
            _networkPool = new BoundedPool(this, PathProbePoolKind.Network, networkWorkers, networkQueueLimit);
            _watchdog = new Timer(OnWatchdogTick, null, Timeout.Infinite, Timeout.Infinite);
        }

        public long LatestGeneration
        {
            get
            {
                lock (_sync)
                {
                    return _generation;
                }
            }
        }

        public long DriveSnapshotVersion
        {
            get
            {
                lock (_sync)
                {
                    return _driveSnapshotVersion;
                }
            }
        }

        public bool IsDisposed
        {
            get
            {
                lock (_sync)
                {
                    return _disposed;
                }
            }
        }

        public bool HasPendingWork
        {
            get
            {
                lock (_sync)
                {
                    return _pendingCount > 0;
                }
            }
        }

        public bool IsDriveSnapshotRefreshing
        {
            get
            {
                lock (_sync)
                {
                    return _driveRefreshRunning;
                }
            }
        }

        public int ActiveLocalWorkers { get { return _localPool.ActiveWorkers; } }
        public int ActiveNetworkWorkers { get { return _networkPool.ActiveWorkers; } }
        public int QueuedLocalCount { get { return _localPool.QueuedCount; } }
        public int QueuedNetworkCount { get { return _networkPool.QueuedCount; } }
        public int LocalWorkerCapacity { get { return _localPool.WorkerCapacity; } }
        public int NetworkWorkerCapacity { get { return _networkPool.WorkerCapacity; } }

        public long NextGeneration()
        {
            lock (_sync)
            {
                return ++_generation;
            }
        }

        public static string NormalizePathKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string trimmed = path.Trim().Replace('/', '\\');

            // 扩展 UNC：\\?\UNC\server\share\...
            if (trimmed.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase))
            {
                string rest = trimmed.Substring(8).TrimEnd('\\');
                return "\\\\?\\UNC\\" + rest;
            }

            // 扩展盘符路径：\\?\C:\... 或 \\?\C:
            if (trimmed.StartsWith("\\\\?\\", StringComparison.Ordinal) &&
                trimmed.Length >= 6 &&
                char.IsLetter(trimmed[4]) &&
                trimmed[5] == ':')
            {
                string prefix = trimmed.Substring(0, 6);
                if (trimmed.Length == 6)
                {
                    return prefix;
                }

                if (trimmed[6] == '\\')
                {
                    string tail = trimmed.Substring(7).TrimEnd('\\');
                    return prefix + "\\" + tail;
                }

                return trimmed.TrimEnd('\\');
            }

            // 普通 UNC：\\server\share\...
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                string rest = trimmed.Substring(2).TrimEnd('\\');
                return "\\\\" + rest;
            }

            // 普通盘符路径：区分 C:（盘符相对路径）、C:\（盘根，折叠多余斜杠）与 C:\dir
            if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                string drive = trimmed.Substring(0, 2);
                if (trimmed.Length == 2)
                {
                    return drive;
                }

                if (trimmed[2] == '\\')
                {
                    string tail = trimmed.Substring(3).TrimEnd('\\');
                    return drive + "\\" + tail;
                }

                // 盘符相对路径（如 C:sub\dir）：保持与 C:\sub\dir 区分
                return trimmed.TrimEnd('\\');
            }

            return trimmed.TrimEnd('\\');
        }

        public PathProbePoolKind ClassifyPath(string path)
        {
            string key = NormalizePathKey(path);
            if (_customClassifier != null)
            {
                return _customClassifier(key);
            }

            lock (_sync)
            {
                return ClassifyFromSnapshotLocked(key);
            }
        }

        public void RefreshDriveSnapshotAsync()
        {
            StartDriveSnapshotRefresh(null);
        }

        public void RefreshDriveSnapshotAsync(IEnumerable<char> driveLetters)
        {
            StartDriveSnapshotRefresh(driveLetters);
        }

        public void CheckTimeouts()
        {
            long nowMs;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                nowMs = _clockMs();
                ProcessTimeoutsLocked(nowMs);
            }
        }

        public PathProbeResult Submit(string path, long generation, bool forceRefresh, string tag)
        {
            string raw = (path ?? string.Empty).Trim();
            string key = NormalizePathKey(raw);
            long reqId;
            PathProbePoolKind poolKind;
            bool needCustomClassify = false;

            lock (_sync)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException("PathProbeService");
                }

                reqId = ++_requestSeq;
                if (generation > _generation)
                {
                    _generation = generation;
                }

                if (string.IsNullOrEmpty(key))
                {
                    return new PathProbeResult(generation, reqId, tag, raw, string.Empty, PathProbeState.Inaccessible, PathProbePoolKind.Local, false, true, 0.0, string.Empty);
                }

                PathProbeResult cachedHit;
                if (!forceRefresh && TryGetCachedResultLocked(raw, key, generation, reqId, tag, out cachedHit))
                {
                    return cachedHit;
                }

                InFlightProbe existing;
                if (_inFlight.TryGetValue(key, out existing) && !existing.Completed)
                {
                    return AttachWaiterLocked(existing, generation, reqId, tag, raw, key);
                }

                if (_customClassifier != null)
                {
                    needCustomClassify = true;
                    poolKind = PathProbePoolKind.Network;
                }
                else
                {
                    poolKind = ClassifyFromSnapshotLocked(key);
                    return EnqueueNewProbeLocked(key, poolKind, generation, reqId, tag, raw);
                }
            }

            if (needCustomClassify)
            {
                poolKind = _customClassifier(key);
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException("PathProbeService");
                }

                PathProbeResult cachedHit;
                if (!forceRefresh && TryGetCachedResultLocked(raw, key, generation, reqId, tag, out cachedHit))
                {
                    return cachedHit;
                }

                InFlightProbe existing;
                if (_inFlight.TryGetValue(key, out existing) && !existing.Completed)
                {
                    return AttachWaiterLocked(existing, generation, reqId, tag, raw, key);
                }

                return EnqueueNewProbeLocked(key, poolKind, generation, reqId, tag, raw);
            }
        }

        public List<PathProbeResult> SubmitBatch(IEnumerable<string> paths, long generation, bool forceRefresh, string tag)
        {
            List<PathProbeResult> initial = new List<PathProbeResult>();
            if (paths == null)
            {
                return initial;
            }

            foreach (string p in paths)
            {
                initial.Add(Submit(p, generation, forceRefresh, tag));
            }

            return initial;
        }

        public bool IsCacheExpired(string path)
        {
            string key = NormalizePathKey(path);
            if (string.IsNullOrEmpty(key))
            {
                return true;
            }

            lock (_sync)
            {
                long nowMs = _clockMs();
                CacheEntry cached;
                if (!_cache.TryGetValue(key, out cached))
                {
                    return true;
                }

                if ((nowMs - cached.TimestampMs) > _ttlMs)
                {
                    return true;
                }

                if (_customClassifier == null && cached.DriveSnapshotVersion != _driveSnapshotVersion)
                {
                    return true;
                }

                return false;
            }
        }

        public bool TryGetCachedResult(string path, out PathProbeResult result)
        {
            result = null;
            string raw = (path ?? string.Empty).Trim();
            string key = NormalizePathKey(raw);
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            lock (_sync)
            {
                long nowMs = _clockMs();
                CacheEntry cached;
                if (!_cache.TryGetValue(key, out cached) || (nowMs - cached.TimestampMs) > _ttlMs)
                {
                    return false;
                }

                if (_customClassifier == null && cached.DriveSnapshotVersion != _driveSnapshotVersion)
                {
                    return false;
                }

                result = new PathProbeResult(
                    cached.Generation,
                    0,
                    string.Empty,
                    raw,
                    key,
                    cached.State,
                    cached.Pool,
                    true,
                    true,
                    0.0,
                    cached.ErrorMessage);
                return true;
            }
        }

        public bool TryGetCachedAccessibleLocalPath(string path, out string accessibleLocalPath)
        {
            accessibleLocalPath = string.Empty;
            string raw = (path ?? string.Empty).Trim();
            string key = NormalizePathKey(raw);
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            lock (_sync)
            {
                long nowMs = _clockMs();
                CacheEntry cached;
                if (!_cache.TryGetValue(key, out cached) || (nowMs - cached.TimestampMs) > _ttlMs)
                {
                    return false;
                }

                if (_customClassifier == null && cached.DriveSnapshotVersion != _driveSnapshotVersion)
                {
                    return false;
                }

                if (cached.Pool == PathProbePoolKind.Local && cached.State == PathProbeState.Accessible)
                {
                    accessibleLocalPath = key;
                    return true;
                }

                return false;
            }
        }

        public List<PathProbeResult> DrainResults()
        {
            List<PathProbeResult> results = new List<PathProbeResult>();
            lock (_sync)
            {
                while (_completed.Count > 0)
                {
                    results.Add(_completed.Dequeue());
                }

                _pendingCount -= results.Count;
                if (_pendingCount < 0)
                {
                    _pendingCount = 0;
                }
            }
            return results;
        }

        public void InvalidateCache(string path)
        {
            string key = NormalizePathKey(path);
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            lock (_sync)
            {
                long gen = ++_generation;
                _pathInvalidatedGen[key] = gen;
                _cache.Remove(key);
            }
        }

        public void ClearCache()
        {
            bool triggerRefresh = false;
            lock (_sync)
            {
                long gen = ++_generation;
                _globalCacheClearedGen = gen;
                _cache.Clear();
                _pathInvalidatedGen.Clear();
                _driveSnapshotVersion++;
                triggerRefresh = (_customClassifier == null && !_disposed);
            }

            if (triggerRefresh)
            {
                StartDriveSnapshotRefresh(null);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _watchdogRunning = false;
                try { _watchdog.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                try { _watchdog.Dispose(); } catch { }

                foreach (InFlightProbe entry in _inFlight.Values)
                {
                    entry.Completed = true;
                    entry.Waiters.Clear();
                }
                _inFlight.Clear();
                _completed.Clear();
                _unsettledCount = 0;
                _pendingCount = 0;
            }

            // 仅通知空闲/排队线程停止，严禁同步等待挂起 SMB 线程。
            _localPool.Stop();
            _networkPool.Stop();
        }

        private bool TryGetCachedResultLocked(string raw, string key, long generation, long reqId, string tag, out PathProbeResult result)
        {
            result = null;
            long nowMs = _clockMs();
            CacheEntry cached;
            if (!_cache.TryGetValue(key, out cached))
            {
                return false;
            }

            if ((nowMs - cached.TimestampMs) > _ttlMs)
            {
                return false;
            }

            if (_customClassifier == null && cached.DriveSnapshotVersion != _driveSnapshotVersion)
            {
                return false;
            }

            result = new PathProbeResult(
                generation,
                reqId,
                tag,
                raw,
                key,
                cached.State,
                cached.Pool,
                true,
                true,
                0.0,
                cached.ErrorMessage);
            return true;
        }

        private PathProbeResult AttachWaiterLocked(InFlightProbe existing, long generation, long reqId, string tag, string raw, string key)
        {
            if (existing.Waiters.Count >= MaxWaitersPerProbe)
            {
                return new PathProbeResult(
                    generation,
                    reqId,
                    tag,
                    raw,
                    key,
                    PathProbeState.Busy,
                    existing.Pool,
                    false,
                    true,
                    0.0,
                    "探测等待者已达上限，已跳过本次排队。");
            }

            long nowMs = _clockMs();
            Waiter waiter = new Waiter
            {
                Generation = generation,
                RequestId = reqId,
                Tag = tag ?? string.Empty,
                OriginalPath = raw,
                NormalizedKey = key,
                Pool = existing.Pool,
                EnqueuedAtMs = nowMs,
                DeadlineMs = nowMs + _timeoutMs,
                Settled = false
            };

            existing.Waiters.Add(waiter);
            if (generation > existing.MaxSubscribedGen)
            {
                existing.MaxSubscribedGen = generation;
            }
            _unsettledCount++;
            _pendingCount++;
            EnsureWatchdogStartedLocked();
            return new PathProbeResult(generation, reqId, tag, raw, key, PathProbeState.Pending, existing.Pool, false, false, 0.0, string.Empty);
        }

        private PathProbeResult EnqueueNewProbeLocked(string key, PathProbePoolKind poolKind, long generation, long reqId, string tag, string raw)
        {
            long nowMs = _clockMs();
            Waiter waiter = new Waiter
            {
                Generation = generation,
                RequestId = reqId,
                Tag = tag ?? string.Empty,
                OriginalPath = raw,
                NormalizedKey = key,
                Pool = poolKind,
                EnqueuedAtMs = nowMs,
                DeadlineMs = nowMs + _timeoutMs,
                Settled = false
            };

            InFlightProbe created = new InFlightProbe
            {
                NormalizedKey = key,
                ProbePath = key,
                Pool = poolKind,
                PhysicalStartGen = generation,
                MaxSubscribedGen = generation,
                DriveSnapshotVersion = _driveSnapshotVersion
            };
            created.Waiters.Add(waiter);

            BoundedPool pool = (poolKind == PathProbePoolKind.Local) ? _localPool : _networkPool;
            if (!pool.TryEnqueue(created))
            {
                return new PathProbeResult(
                    generation,
                    reqId,
                    tag,
                    raw,
                    key,
                    PathProbeState.Busy,
                    poolKind,
                    false,
                    true,
                    0.0,
                    "探测队列已满，已跳过本次排队。");
            }

            _inFlight[key] = created;
            _unsettledCount++;
            _pendingCount++;
            EnsureWatchdogStartedLocked();
            return new PathProbeResult(generation, reqId, tag, raw, key, PathProbeState.Pending, poolKind, false, false, 0.0, string.Empty);
        }

        private bool TrySettleWaiterLocked(Waiter w, PathProbeState state, long nowMs, string error)
        {
            if (w.Settled)
            {
                return false;
            }

            w.Settled = true;
            _unsettledCount--;
            _completed.Enqueue(new PathProbeResult(
                w.Generation,
                w.RequestId,
                w.Tag,
                w.OriginalPath,
                w.NormalizedKey,
                state,
                w.Pool,
                false,
                true,
                Math.Max(0.0, nowMs - w.EnqueuedAtMs),
                error ?? string.Empty));
            return true;
        }

        private void SettleExpiredWaitersLocked(InFlightProbe probe, long nowMs)
        {
            for (int i = 0; i < probe.Waiters.Count; i++)
            {
                Waiter w = probe.Waiters[i];
                if (!w.Settled && nowMs >= w.DeadlineMs)
                {
                    TrySettleWaiterLocked(w, PathProbeState.Timeout, nowMs, string.Empty);
                }
            }
            probe.Waiters.RemoveAll(w => w.Settled);
        }

        private void ExecutePhysicalProbe(InFlightProbe work)
        {
            lock (_sync)
            {
                if (_disposed || work.Completed)
                {
                    return;
                }

                long startNowMs = _clockMs();
                SettleExpiredWaitersLocked(work, startNowMs);
                if (work.Waiters.Count == 0)
                {
                    work.Completed = true;
                    InFlightProbe cur;
                    if (_inFlight.TryGetValue(work.NormalizedKey, out cur) && object.ReferenceEquals(cur, work))
                    {
                        _inFlight.Remove(work.NormalizedKey);
                    }
                    StopWatchdogIfIdleLocked();
                    return;
                }

                work.Started = true;
            }

            bool exists = false;
            string error = string.Empty;
            try
            {
                exists = _probeFunc(work.ProbePath);
            }
            catch (Exception ex)
            {
                exists = false;
                error = ex.Message ?? string.Empty;
            }

            PathProbeState finalState = exists ? PathProbeState.Accessible : PathProbeState.Inaccessible;

            lock (_sync)
            {
                work.Completed = true;
                InFlightProbe current;
                if (_inFlight.TryGetValue(work.NormalizedKey, out current) && object.ReferenceEquals(current, work))
                {
                    _inFlight.Remove(work.NormalizedKey);
                }

                if (_disposed)
                {
                    return;
                }

                long finishedMs = _clockMs();
                int settledRealCount = 0;
                for (int i = 0; i < work.Waiters.Count; i++)
                {
                    Waiter w = work.Waiters[i];
                    if (w.Settled)
                    {
                        continue;
                    }

                    if (finishedMs >= w.DeadlineMs)
                    {
                        TrySettleWaiterLocked(w, PathProbeState.Timeout, finishedMs, string.Empty);
                    }
                    else
                    {
                        if (TrySettleWaiterLocked(w, finalState, finishedMs, error))
                        {
                            settledRealCount++;
                        }
                    }
                }
                work.Waiters.Clear();

                // 按路径隔离代次守卫：无真实未超时订阅者、或早于全局清理/单路径失效、或落后于同路径已有缓存时拒绝回写。
                long pathInvalidatedGen = 0;
                _pathInvalidatedGen.TryGetValue(work.NormalizedKey, out pathInvalidatedGen);
                CacheEntry oldCache;
                bool hasOld = _cache.TryGetValue(work.NormalizedKey, out oldCache);
                if (settledRealCount > 0 &&
                    work.PhysicalStartGen > _globalCacheClearedGen &&
                    work.PhysicalStartGen > pathInvalidatedGen &&
                    (!hasOld || work.MaxSubscribedGen >= oldCache.Generation))
                {
                    if (!hasOld && _cache.Count >= MaxCacheEntries)
                    {
                        EvictCacheLocked(finishedMs);
                    }

                    _cache[work.NormalizedKey] = new CacheEntry
                    {
                        State = finalState,
                        Pool = work.Pool,
                        TimestampMs = finishedMs,
                        Generation = work.MaxSubscribedGen,
                        DriveSnapshotVersion = work.DriveSnapshotVersion,
                        ErrorMessage = error
                    };
                }

                StopWatchdogIfIdleLocked();
            }
        }

        private void EvictCacheLocked(long nowMs)
        {
            List<string> expired = null;
            foreach (KeyValuePair<string, CacheEntry> kv in _cache)
            {
                if ((nowMs - kv.Value.TimestampMs) > _ttlMs)
                {
                    if (expired == null) expired = new List<string>();
                    expired.Add(kv.Key);
                }
            }

            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    _cache.Remove(expired[i]);
                }
            }

            while (_cache.Count >= MaxCacheEntries)
            {
                string oldestKey = null;
                long oldestTs = long.MaxValue;
                foreach (KeyValuePair<string, CacheEntry> kv in _cache)
                {
                    if (kv.Value.TimestampMs < oldestTs)
                    {
                        oldestTs = kv.Value.TimestampMs;
                        oldestKey = kv.Key;
                    }
                }

                if (oldestKey == null)
                {
                    break;
                }
                _cache.Remove(oldestKey);
            }
        }

        private void OnWatchdogTick(object state)
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                ProcessTimeoutsLocked(_clockMs());
            }
        }

        private void ProcessTimeoutsLocked(long nowMs)
        {
            if (_inFlight.Count == 0)
            {
                StopWatchdogIfIdleLocked();
                return;
            }

            List<string> toRemove = null;
            foreach (InFlightProbe probe in _inFlight.Values)
            {
                SettleExpiredWaitersLocked(probe, nowMs);
                if (!probe.Started && !probe.Completed && probe.Waiters.Count == 0)
                {
                    probe.Completed = true;
                    BoundedPool pool = (probe.Pool == PathProbePoolKind.Local) ? _localPool : _networkPool;
                    pool.TryRemoveQueued(probe);
                    if (toRemove == null) toRemove = new List<string>();
                    toRemove.Add(probe.NormalizedKey);
                }
            }

            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    _inFlight.Remove(toRemove[i]);
                }
            }

            StopWatchdogIfIdleLocked();
        }

        private void EnsureWatchdogStartedLocked()
        {
            if (_disposed || _watchdogRunning)
            {
                return;
            }

            _watchdogRunning = true;
            int period = Math.Max(15, Math.Min(50, _timeoutMs / 4));
            _watchdog.Change(period, period);
        }

        private void StopWatchdogIfIdleLocked()
        {
            if (_disposed || !_watchdogRunning)
            {
                return;
            }

            if (_unsettledCount <= 0)
            {
                _watchdogRunning = false;
                _watchdog.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        private PathProbePoolKind ClassifyFromSnapshotLocked(string normalizedKey)
        {
            char letter;
            if (!TryGetAbsoluteDriveLetter(normalizedKey, out letter))
            {
                return PathProbePoolKind.Network;
            }

            bool added = _observedDrives.Add(letter);
            PathProbePoolKind kind;
            if (_driveSnapshot.TryGetValue(letter, out kind))
            {
                return kind;
            }

            if (added && !_disposed)
            {
                ScheduleDriveRefreshLocked();
            }

            // 未知盘符安全归入网络池，绝不在 UI/Submit 调用线程做同步 DriveInfo I/O。
            return PathProbePoolKind.Network;
        }

        private void StartDriveSnapshotRefresh(IEnumerable<char> explicitLetters)
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                if (explicitLetters != null)
                {
                    foreach (char c in explicitLetters)
                    {
                        if (char.IsLetter(c))
                        {
                            _observedDrives.Add(char.ToUpperInvariant(c));
                        }
                    }
                }

                ScheduleDriveRefreshLocked();
            }
        }

        private void ScheduleDriveRefreshLocked()
        {
            if (_disposed)
            {
                return;
            }

            if (_driveRefreshRunning)
            {
                _driveRefreshPending = true;
                return;
            }

            _driveRefreshRunning = true;
            _driveRefreshPending = false;
            Thread t = new Thread(DriveSnapshotRefreshLoop);
            t.IsBackground = true;
            t.Name = "WbPathProbe-DriveRefresh";
            t.Start();
        }

        private void DriveSnapshotRefreshLoop()
        {
            while (true)
            {
                List<char> targets;
                lock (_sync)
                {
                    if (_disposed)
                    {
                        _driveRefreshRunning = false;
                        _driveRefreshPending = false;
                        return;
                    }

                    targets = new List<char>(_observedDrives);
                    foreach (char k in _driveSnapshot.Keys)
                    {
                        if (!targets.Contains(k))
                        {
                            targets.Add(k);
                        }
                    }
                    _driveRefreshPending = false;
                }

                Dictionary<char, PathProbePoolKind> fresh = new Dictionary<char, PathProbePoolKind>();
                if (_customDriveTypeProvider != null)
                {
                    for (int i = 0; i < targets.Count; i++)
                    {
                        char letter = targets[i];
                        PathProbePoolKind kind = PathProbePoolKind.Network;
                        try
                        {
                            kind = _customDriveTypeProvider(letter);
                        }
                        catch
                        {
                            kind = PathProbePoolKind.Network;
                        }
                        fresh[letter] = kind;
                    }
                }
                else
                {
                    try
                    {
                        DriveInfo[] drives = DriveInfo.GetDrives();
                        for (int i = 0; i < drives.Length; i++)
                        {
                            DriveInfo d = drives[i];
                            if (d == null || string.IsNullOrEmpty(d.Name) || !char.IsLetter(d.Name[0]))
                            {
                                continue;
                            }

                            char letter = char.ToUpperInvariant(d.Name[0]);
                            PathProbePoolKind kind = PathProbePoolKind.Network;
                            try
                            {
                                DriveType dt = d.DriveType;
                                if (dt == DriveType.Fixed || dt == DriveType.Ram)
                                {
                                    kind = PathProbePoolKind.Local;
                                }
                            }
                            catch
                            {
                                kind = PathProbePoolKind.Network;
                            }
                            fresh[letter] = kind;
                        }
                    }
                    catch
                    {
                        // 获取逻辑盘列表失败时保留系统盘预置，其余未知盘安全回落网络池。
                        if (_systemDriveLetter != '\0')
                        {
                            fresh[_systemDriveLetter] = PathProbePoolKind.Local;
                        }
                    }
                }

                lock (_sync)
                {
                    if (_disposed)
                    {
                        _driveRefreshRunning = false;
                        _driveRefreshPending = false;
                        return;
                    }

                    bool changed = false;
                    HashSet<char> changedLetters = null;

                    foreach (KeyValuePair<char, PathProbePoolKind> kv in fresh)
                    {
                        PathProbePoolKind prev;
                        if (!_driveSnapshot.TryGetValue(kv.Key, out prev) || prev != kv.Value)
                        {
                            changed = true;
                            if (changedLetters == null) changedLetters = new HashSet<char>();
                            changedLetters.Add(kv.Key);
                        }
                    }

                    foreach (char prevKey in _driveSnapshot.Keys)
                    {
                        if (!fresh.ContainsKey(prevKey))
                        {
                            changed = true;
                            if (changedLetters == null) changedLetters = new HashSet<char>();
                            changedLetters.Add(prevKey);
                        }
                    }

                    _driveSnapshot.Clear();
                    foreach (KeyValuePair<char, PathProbePoolKind> kv in fresh)
                    {
                        _driveSnapshot[kv.Key] = kv.Value;
                    }

                    if (changed)
                    {
                        _driveSnapshotVersion++;
                        if (changedLetters != null)
                        {
                            List<string> staleKeys = new List<string>();
                            foreach (string cacheKey in _cache.Keys)
                            {
                                char driveLetter;
                                if (TryGetAbsoluteDriveLetter(cacheKey, out driveLetter) && changedLetters.Contains(driveLetter))
                                {
                                    staleKeys.Add(cacheKey);
                                }
                            }
                            for (int i = 0; i < staleKeys.Count; i++)
                            {
                                _cache.Remove(staleKeys[i]);
                            }
                        }
                    }

                    if (!_driveRefreshPending)
                    {
                        _driveRefreshRunning = false;
                        return;
                    }
                }
            }
        }

        private long DefaultClockMs()
        {
            return _stopwatch.ElapsedMilliseconds;
        }

        private static bool DefaultProbeExists(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            return Directory.Exists(path);
        }

        private static char GetSystemDriveLetterNoIo()
        {
            try
            {
                string sysDir = Environment.SystemDirectory;
                if (!string.IsNullOrEmpty(sysDir) && sysDir.Length >= 2 && char.IsLetter(sysDir[0]) && sysDir[1] == ':')
                {
                    return char.ToUpperInvariant(sysDir[0]);
                }
            }
            catch
            {
            }

            try
            {
                string envDrive = Environment.GetEnvironmentVariable("SystemDrive");
                if (!string.IsNullOrEmpty(envDrive) && envDrive.Length >= 2 && char.IsLetter(envDrive[0]) && envDrive[1] == ':')
                {
                    return char.ToUpperInvariant(envDrive[0]);
                }
            }
            catch
            {
            }

            return '\0';
        }

        private static bool TryGetAbsoluteDriveLetter(string normalizedKey, out char letter)
        {
            letter = '\0';
            if (string.IsNullOrEmpty(normalizedKey))
            {
                return false;
            }

            if (normalizedKey.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (normalizedKey.StartsWith("\\\\?\\", StringComparison.Ordinal) &&
                normalizedKey.Length >= 7 &&
                char.IsLetter(normalizedKey[4]) &&
                normalizedKey[5] == ':' &&
                normalizedKey[6] == '\\')
            {
                letter = char.ToUpperInvariant(normalizedKey[4]);
                return true;
            }

            if (normalizedKey.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return false;
            }

            if (normalizedKey.Length >= 3 &&
                char.IsLetter(normalizedKey[0]) &&
                normalizedKey[1] == ':' &&
                normalizedKey[2] == '\\')
            {
                letter = char.ToUpperInvariant(normalizedKey[0]);
                return true;
            }

            return false;
        }
    }
}
