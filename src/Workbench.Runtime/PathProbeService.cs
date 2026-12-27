using System;
using System.Collections.Concurrent;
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
        private sealed class CacheEntry
        {
            public PathProbeState State;
            public PathProbePoolKind Pool;
            public long TimestampMs;
            public long Generation;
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
            public long StartedGeneration;
            public readonly List<Waiter> Waiters = new List<Waiter>();
            public bool Completed;
        }

        private sealed class BoundedPool
        {
            private readonly PathProbeService _owner;
            private readonly PathProbePoolKind _kind;
            private readonly int _workerCount;
            private readonly int _maxQueue;
            private readonly object _queueLock = new object();
            private readonly Queue<InFlightProbe> _queue = new Queue<InFlightProbe>();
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

                    _queue.Enqueue(item);
                    Monitor.Pulse(_queueLock);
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
                    _queue.Clear();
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

                        work = _queue.Dequeue();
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
        private readonly Dictionary<char, Tuple<PathProbePoolKind, long>> _driveCache = new Dictionary<char, Tuple<PathProbePoolKind, long>>();
        private readonly ConcurrentQueue<PathProbeResult> _completed = new ConcurrentQueue<PathProbeResult>();
        private readonly Func<string, bool> _probeFunc;
        private readonly Func<string, PathProbePoolKind> _classifier;
        private readonly BoundedPool _localPool;
        private readonly BoundedPool _networkPool;
        private readonly int _timeoutMs;
        private readonly int _ttlMs;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly Timer _watchdog;

        private long _generation;
        private long _requestSeq;
        private int _unsettledWaiters;
        private bool _watchdogRunning;
        private bool _disposed;

        public PathProbeService()
            : this(1500, 15000, 2, 4, 32, 32, null, null)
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
            _classifier = classifier ?? DefaultClassifyPath;
            _localPool = new BoundedPool(this, PathProbePoolKind.Local, localWorkers, localQueueLimit);
            _networkPool = new BoundedPool(this, PathProbePoolKind.Network, networkWorkers, networkQueueLimit);
            _watchdog = new Timer(OnWatchdogTick, null, Timeout.Infinite, Timeout.Infinite);
        }

        public long LatestGeneration
        {
            get { return Interlocked.Read(ref _generation); }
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
            get { return !_completed.IsEmpty || Volatile.Read(ref _unsettledWaiters) > 0; }
        }

        public int ActiveLocalWorkers { get { return _localPool.ActiveWorkers; } }
        public int ActiveNetworkWorkers { get { return _networkPool.ActiveWorkers; } }
        public int QueuedLocalCount { get { return _localPool.QueuedCount; } }
        public int QueuedNetworkCount { get { return _networkPool.QueuedCount; } }
        public int LocalWorkerCapacity { get { return _localPool.WorkerCapacity; } }
        public int NetworkWorkerCapacity { get { return _networkPool.WorkerCapacity; } }

        public long NextGeneration()
        {
            return Interlocked.Increment(ref _generation);
        }

        public static string NormalizePathKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string trimmed = path.Trim().Replace('/', '\\');
            if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                return trimmed + "\\";
            }

            if (trimmed.Length == 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] == '\\')
            {
                return trimmed;
            }

            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return trimmed.TrimEnd('\\');
            }

            return trimmed.TrimEnd('\\');
        }

        public PathProbePoolKind ClassifyPath(string path)
        {
            return _classifier(path ?? string.Empty);
        }

        public PathProbeResult Submit(string path, long generation, bool forceRefresh, string tag)
        {
            long nowMs = _clock.ElapsedMilliseconds;
            string raw = (path ?? string.Empty).Trim();
            string key = NormalizePathKey(raw);
            long reqId = Interlocked.Increment(ref _requestSeq);
            if (string.IsNullOrEmpty(key))
            {
                return new PathProbeResult(generation, reqId, tag, raw, string.Empty, PathProbeState.Inaccessible, PathProbePoolKind.Local, false, true, 0.0, string.Empty);
            }

            PathProbePoolKind poolKind = _classifier(raw);

            lock (_sync)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException("PathProbeService");
                }

                if (generation > _generation)
                {
                    _generation = generation;
                }

                if (!forceRefresh)
                {
                    CacheEntry cached;
                    if (_cache.TryGetValue(key, out cached) && (nowMs - cached.TimestampMs) <= _ttlMs)
                    {
                        return new PathProbeResult(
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
                    }
                }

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

                InFlightProbe existing;
                if (_inFlight.TryGetValue(key, out existing) && !existing.Completed)
                {
                    existing.Waiters.Add(waiter);
                    if (generation > existing.StartedGeneration)
                    {
                        existing.StartedGeneration = generation;
                    }
                    Interlocked.Increment(ref _unsettledWaiters);
                    EnsureWatchdogStartedLocked();
                    return new PathProbeResult(generation, reqId, tag, raw, key, PathProbeState.Pending, existing.Pool, false, false, 0.0, string.Empty);
                }

                InFlightProbe created = new InFlightProbe
                {
                    NormalizedKey = key,
                    ProbePath = raw,
                    Pool = poolKind,
                    StartedGeneration = generation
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
                Interlocked.Increment(ref _unsettledWaiters);
                EnsureWatchdogStartedLocked();
                return new PathProbeResult(generation, reqId, tag, raw, key, PathProbeState.Pending, poolKind, false, false, 0.0, string.Empty);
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

            long nowMs = _clock.ElapsedMilliseconds;
            lock (_sync)
            {
                CacheEntry cached;
                if (!_cache.TryGetValue(key, out cached))
                {
                    return true;
                }

                return (nowMs - cached.TimestampMs) > _ttlMs;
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

            long nowMs = _clock.ElapsedMilliseconds;
            lock (_sync)
            {
                CacheEntry cached;
                if (!_cache.TryGetValue(key, out cached) || (nowMs - cached.TimestampMs) > _ttlMs)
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
            PathProbeResult cached;
            if (!TryGetCachedResult(path, out cached))
            {
                return false;
            }

            if (cached.Pool == PathProbePoolKind.Local && cached.State == PathProbeState.Accessible)
            {
                accessibleLocalPath = cached.Path;
                return true;
            }

            return false;
        }

        public List<PathProbeResult> DrainResults()
        {
            List<PathProbeResult> results = new List<PathProbeResult>();
            PathProbeResult item;
            while (_completed.TryDequeue(out item))
            {
                results.Add(item);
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
                _cache.Remove(key);
            }
        }

        public void ClearCache()
        {
            lock (_sync)
            {
                _cache.Clear();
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
                    foreach (Waiter w in entry.Waiters)
                    {
                        if (!w.Settled)
                        {
                            w.Settled = true;
                            Interlocked.Decrement(ref _unsettledWaiters);
                        }
                    }
                }
                _inFlight.Clear();
            }

            // 仅通知空闲/排队线程停止，严禁同步等待挂起 SMB 线程。
            _localPool.Stop();
            _networkPool.Stop();
            PathProbeResult discard;
            while (_completed.TryDequeue(out discard)) { }
        }

        private void ExecutePhysicalProbe(InFlightProbe work)
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                bool hasUnsettled = false;
                foreach (Waiter w in work.Waiters)
                {
                    if (!w.Settled)
                    {
                        hasUnsettled = true;
                        break;
                    }
                }

                if (!hasUnsettled)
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

            long finishedMs = _clock.ElapsedMilliseconds;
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

                // 仅当物理结果代次不落后于当前最新代次及已有缓存代次时才写入 TTL 缓存，防止迟到旧结果覆盖新代次状态。
                CacheEntry oldCache;
                long currentGen = Volatile.Read(ref _generation);
                if (work.StartedGeneration >= currentGen &&
                    (!_cache.TryGetValue(work.NormalizedKey, out oldCache) || work.StartedGeneration >= oldCache.Generation))
                {
                    _cache[work.NormalizedKey] = new CacheEntry
                    {
                        State = finalState,
                        Pool = work.Pool,
                        TimestampMs = finishedMs,
                        Generation = work.StartedGeneration,
                        ErrorMessage = error
                    };
                }

                foreach (Waiter w in work.Waiters)
                {
                    if (w.Settled)
                    {
                        continue;
                    }

                    w.Settled = true;
                    Interlocked.Decrement(ref _unsettledWaiters);
                    _completed.Enqueue(new PathProbeResult(
                        w.Generation,
                        w.RequestId,
                        w.Tag,
                        w.OriginalPath,
                        w.NormalizedKey,
                        finalState,
                        work.Pool,
                        false,
                        true,
                        Math.Max(0.0, finishedMs - w.EnqueuedAtMs),
                        error));
                }

                StopWatchdogIfIdleLocked();
            }
        }

        private void OnWatchdogTick(object state)
        {
            long nowMs = _clock.ElapsedMilliseconds;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                foreach (InFlightProbe probe in _inFlight.Values)
                {
                    foreach (Waiter w in probe.Waiters)
                    {
                        if (w.Settled || nowMs < w.DeadlineMs)
                        {
                            continue;
                        }

                        w.Settled = true;
                        Interlocked.Decrement(ref _unsettledWaiters);
                        _completed.Enqueue(new PathProbeResult(
                            w.Generation,
                            w.RequestId,
                            w.Tag,
                            w.OriginalPath,
                            w.NormalizedKey,
                            PathProbeState.Timeout,
                            w.Pool,
                            false,
                            true,
                            Math.Max(0.0, nowMs - w.EnqueuedAtMs),
                            string.Empty));
                    }
                }

                StopWatchdogIfIdleLocked();
            }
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

            if (Volatile.Read(ref _unsettledWaiters) <= 0)
            {
                _watchdogRunning = false;
                _watchdog.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        private static bool DefaultProbeExists(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            return Directory.Exists(path);
        }

        private PathProbePoolKind DefaultClassifyPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return PathProbePoolKind.Network;
            }

            string trimmed = path.Trim();
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                if (trimmed.StartsWith("\\\\?\\", StringComparison.Ordinal) &&
                    !trimmed.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase) &&
                    trimmed.Length >= 6 &&
                    char.IsLetter(trimmed[4]) &&
                    trimmed[5] == ':')
                {
                    return ClassifyDriveLetter(char.ToUpperInvariant(trimmed[4]));
                }

                return PathProbePoolKind.Network;
            }

            if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                return ClassifyDriveLetter(char.ToUpperInvariant(trimmed[0]));
            }

            return PathProbePoolKind.Network;
        }

        private PathProbePoolKind ClassifyDriveLetter(char letter)
        {
            long nowMs = _clock.ElapsedMilliseconds;
            lock (_driveCache)
            {
                Tuple<PathProbePoolKind, long> cached;
                if (_driveCache.TryGetValue(letter, out cached) && (nowMs - cached.Item2) <= 30000)
                {
                    return cached.Item1;
                }
            }

            PathProbePoolKind kind = PathProbePoolKind.Network;
            try
            {
                DriveInfo info = new DriveInfo(letter.ToString());
                DriveType dt = info.DriveType;
                if (dt == DriveType.Fixed || dt == DriveType.Ram)
                {
                    kind = PathProbePoolKind.Local;
                }
            }
            catch
            {
                kind = PathProbePoolKind.Network;
            }

            lock (_driveCache)
            {
                _driveCache[letter] = Tuple.Create(kind, nowMs);
            }

            return kind;
        }
    }
}
