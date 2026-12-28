using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Workbench.Runtime
{
    public sealed class ShellFolderLauncher : IDisposable
    {
        private readonly BlockingCollection<Tuple<string, bool>> queue =
            new BlockingCollection<Tuple<string, bool>>(16);
        private readonly ConcurrentQueue<string> results = new ConcurrentQueue<string>();
        private readonly object gate = new object();
        private volatile bool disposed;
        private int pending;

        private readonly Func<ProcessStartInfo, Process> start;

        public ShellFolderLauncher() : this(Process.Start) { }

        public ShellFolderLauncher(Func<ProcessStartInfo, Process> startProcess)
        {
            start = startProcess ?? throw new ArgumentNullException(nameof(startProcess));
            var thread = new Thread(Run) { IsBackground = true, Name = "Workbench.Settings.Folder" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        public bool HasPendingWork => !disposed && Volatile.Read(ref pending) > 0;

        public bool TryOpen(string path, bool create)
        {
            lock (gate)
            {
                if (disposed) return false;
                Interlocked.Increment(ref pending);
                if (queue.TryAdd(Tuple.Create(path, create))) return true;
                Interlocked.Decrement(ref pending);
                return false;
            }
        }

        private void Run()
        {
            using (queue)
            foreach (var request in queue.GetConsumingEnumerable())
            {
                if (disposed) continue;
                string error = "";
                try
                {
                    string path = request.Item1;
                    if (request.Item2) Directory.CreateDirectory(path);
                    if (!Directory.Exists(path)) error = "目录不存在或无法访问。";
                    else if (!disposed)
                    {
                        string fullPath = Path.GetFullPath(path);
                        // 盘根无需引号，其他目录去掉尾分隔符，避免转义闭合引号。
                        string argument = fullPath.Length == 3 && fullPath[1] == ':'
                            ? fullPath : "\"" + fullPath.TrimEnd('\\', '/') + "\"";
                        Process process = start(new ProcessStartInfo("explorer.exe", argument) { UseShellExecute = true });
                        if (process != null) process.Dispose();
                    }
                }
                catch (Exception ex) { error = "打开目录失败：" + ex.Message; }
                if (!disposed) results.Enqueue(error);
            }
        }

        public List<string> DrainErrors()
        {
            var errors = new List<string>();
            string error;
            while (results.TryDequeue(out error))
            {
                Interlocked.Decrement(ref pending);
                if (error.Length != 0) errors.Add(error);
            }
            return errors;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                queue.CompleteAdding();
            }
        }
    }
}
