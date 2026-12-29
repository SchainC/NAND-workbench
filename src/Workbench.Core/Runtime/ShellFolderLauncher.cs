using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Core.Runtime
{
    public sealed class ShellFolderLauncher : IShellFolderLauncher
    {
        private readonly BlockingCollection<Tuple<string, bool>> _queue =
            new BlockingCollection<Tuple<string, bool>>(16);
        private readonly ConcurrentQueue<string> _results = new ConcurrentQueue<string>();
        private readonly object _gate = new object();
        private readonly Func<ProcessStartInfo, Process?> _start;

        private volatile bool _disposed;
        private bool _started;
        private int _pending;

        public ShellFolderLauncher()
            : this(Process.Start)
        {
        }

        public ShellFolderLauncher(Func<ProcessStartInfo, Process?> startProcess)
        {
            _start = startProcess ?? throw new ArgumentNullException(nameof(startProcess));
        }

        private void StartWorker()
        {
            var thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "Workbench.Settings.Folder"
            };
            if (OperatingSystem.IsWindows())
            {
                thread.SetApartmentState(ApartmentState.STA);
            }

            thread.Start();
        }

        public bool HasPendingWork => !_disposed && Volatile.Read(ref _pending) > 0;

        public bool TryOpen(string path, bool create)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                if (!_started)
                {
                    _started = true;
                    StartWorker();
                }

                Interlocked.Increment(ref _pending);
                if (_queue.TryAdd(Tuple.Create(path, create)))
                {
                    return true;
                }

                Interlocked.Decrement(ref _pending);
                return false;
            }
        }

        public List<string> DrainErrors()
        {
            var errors = new List<string>();
            while (_results.TryDequeue(out string? error))
            {
                Interlocked.Decrement(ref _pending);
                if (!string.IsNullOrEmpty(error))
                {
                    errors.Add(error);
                }
            }

            return errors;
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
                if (_started)
                {
                    _queue.CompleteAdding();
                }
                else
                {
                    _queue.Dispose();
                }
            }
        }

        private void Run()
        {
            using (_queue)
            {
                foreach (Tuple<string, bool> request in _queue.GetConsumingEnumerable())
                {
                    if (_disposed)
                    {
                        continue;
                    }

                    string error = string.Empty;
                    try
                    {
                        string path = request.Item1;
                        if (string.IsNullOrWhiteSpace(path))
                        {
                            error = "目录不存在或无法访问。";
                        }
                        else
                        {
                            if (request.Item2)
                            {
                                Directory.CreateDirectory(path);
                            }

                            if (!Directory.Exists(path))
                            {
                                error = "目录不存在或无法访问。";
                            }
                            else if (!_disposed)
                            {
                                string fullPath = Path.GetFullPath(path);
                                // Drive roots (e.g. C:\) stay unquoted; subdirectories trim trailing separators before quoting.
                                string argument = fullPath.Length == 3 && fullPath[1] == ':'
                                    ? fullPath
                                    : "\"" + fullPath.TrimEnd('\\', '/') + "\"";
                                Process? process = _start(new ProcessStartInfo("explorer.exe", argument) { UseShellExecute = true });
                                process?.Dispose();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        error = "打开目录失败：" + ex.Message;
                    }

                    if (!_disposed)
                    {
                        _results.Enqueue(error);
                    }
                }
            }
        }
    }
}
