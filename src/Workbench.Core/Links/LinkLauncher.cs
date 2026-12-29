using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Core.Links
{
    public sealed class LinkLauncher : ILinkLauncher
    {
        private sealed class Request
        {
            public string Target { get; init; } = string.Empty;
            public string DirectoryPath { get; init; } = string.Empty;
            public LinkLaunchResult Result { get; init; } = new LinkLaunchResult();
        }

        private readonly BlockingCollection<Request> _queue;
        private readonly ConcurrentQueue<LinkLaunchResult> _completed = new ConcurrentQueue<LinkLaunchResult>();
        private readonly Func<ProcessStartInfo, Process?> _start;
        private readonly Thread _worker;
        private readonly object _gate = new object();
        private long _sequence;
        private int _pending;
        private volatile bool _disposed;

        public LinkLauncher()
            : this(16, Process.Start)
        {
        }

        public LinkLauncher(int capacity, Func<ProcessStartInfo, Process?> startProcess)
        {
            _start = startProcess ?? throw new ArgumentNullException(nameof(startProcess));
            _queue = new BlockingCollection<Request>(capacity);
            _worker = new Thread(Run)
            {
                IsBackground = true,
                Name = "Workbench.Core.Links.Launcher"
            };
            if (OperatingSystem.IsWindows())
            {
                _worker.SetApartmentState(ApartmentState.STA);
            }
            _worker.Start();
        }

        public bool HasPendingWork => !_disposed && Volatile.Read(ref _pending) != 0;
        public bool IsWorkerAlive => _worker.IsAlive;
        public long LastRequestSeq => Interlocked.Read(ref _sequence);

        public static string SanitizeUrlForLog(string? url)
        {
            return LinkValidation.Default.SanitizeUrlForLog(url);
        }

        public bool EnqueueOpenUrl(string rawUrl, string displayName, out long requestSeq, out string error)
        {
            lock (_gate)
            {
                requestSeq = Interlocked.Increment(ref _sequence);
                if (!LinkValidation.Default.TryNormalizeUrl(rawUrl, out string normalized, out error))
                {
                    throw new ArgumentException(error, nameof(rawUrl));
                }

                return Submit(new Request
                {
                    Target = normalized,
                    Result = new LinkLaunchResult
                    {
                        RequestSeq = requestSeq,
                        Kind = LinkLaunchKind.Url,
                        DisplayName = displayName ?? string.Empty,
                        SanitizedTarget = SanitizeUrlForLog(normalized)
                    }
                }, out error);
            }
        }

        public bool EnqueueOpenDataFolder(string filePath, string stateDir, out long requestSeq, out string error)
        {
            lock (_gate)
            {
                requestSeq = Interlocked.Increment(ref _sequence);
                return Submit(new Request
                {
                    Target = filePath ?? string.Empty,
                    DirectoryPath = stateDir ?? string.Empty,
                    Result = new LinkLaunchResult
                    {
                        RequestSeq = requestSeq,
                        Kind = LinkLaunchKind.DataFolder,
                        DisplayName = "数据目录",
                        SanitizedTarget = "links.json"
                    }
                }, out error);
            }
        }

        private bool Submit(Request request, out string error)
        {
            error = string.Empty;
            if (_disposed)
            {
                error = "启动器已关闭。";
                return false;
            }

            Interlocked.Increment(ref _pending);
            if (_queue.TryAdd(request))
            {
                return true;
            }

            error = "打开队列繁忙，请稍后重试。";
            request.Result.Status = LinkLaunchStatus.RejectedQueueFull;
            request.Result.Message = error;
            _completed.Enqueue(request.Result);
            return false;
        }

        private void Run()
        {
            using (_queue)
            {
                foreach (Request request in _queue.GetConsumingEnumerable())
                {
                    if (_disposed)
                    {
                        continue;
                    }

                    LinkLaunchResult result = request.Result;
                    try
                    {
                        ProcessStartInfo? psi = null;
                        if (result.Kind == LinkLaunchKind.Url)
                        {
                            psi = new ProcessStartInfo(request.Target);
                        }
                        else if (!string.IsNullOrEmpty(request.Target) && File.Exists(request.Target))
                        {
                            psi = new ProcessStartInfo("explorer.exe", "/select,\"" + request.Target + "\"");
                        }
                        else if (!string.IsNullOrEmpty(request.DirectoryPath) && Directory.Exists(request.DirectoryPath))
                        {
                            psi = new ProcessStartInfo("explorer.exe", "\"" + request.DirectoryPath + "\"");
                            result.Status = LinkLaunchStatus.InfoMissingFile;
                            result.Message = "尚未创建 links.json，添加第一条网址后将自动生成在该数据目录中。";
                        }
                        else
                        {
                            result.Status = LinkLaunchStatus.InfoMissingDir;
                            result.Message = "尚未生成数据目录，添加第一条网址后将自动创建 links.json。";
                        }

                        if (psi != null && !_disposed)
                        {
                            psi.UseShellExecute = true;
                            using Process? process = _start(psi);
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Status = LinkLaunchStatus.Failed;
                        result.Message = (result.Kind == LinkLaunchKind.Url ? "无法打开网址" : "无法打开数据目录")
                            + "（" + ex.GetType().Name + "）。";
                    }

                    if (!_disposed)
                    {
                        _completed.Enqueue(result);
                    }
                }
            }
        }

        public List<LinkLaunchResult> DrainResults()
        {
            var results = new List<LinkLaunchResult>();
            while (_completed.TryDequeue(out LinkLaunchResult? result))
            {
                results.Add(result);
                Interlocked.Decrement(ref _pending);
            }
            return results;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _queue.CompleteAdding();
            }
        }
    }
}
