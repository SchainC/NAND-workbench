using System;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Workbench.Links
{
    public static class LinkValidation
    {
        public static bool TryNormalizeUrl(string rawUrl, out string normalized, out string error)
        {
            normalized = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                error = "请填写网址链接。";
                return false;
            }

            string trimmed = rawUrl.Trim();
            foreach (char ch in trimmed)
            {
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    error = "网址不能包含空格或控制字符。";
                    return false;
                }
            }

            string candidate = trimmed;
            if (trimmed.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                    trimmed.StartsWith("//", StringComparison.Ordinal) ||
                    (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'))
                {
                    error = "仅支持 http:// 或 https:// 网址链接。";
                    return false;
                }

                int slashIdx = trimmed.IndexOfAny(new[] { '/', '?', '#' });
                string authority = slashIdx >= 0 ? trimmed.Substring(0, slashIdx) : trimmed;
                int colonIdx = authority.IndexOf(':');
                if (colonIdx >= 0)
                {
                    string portText = authority.Substring(colonIdx + 1);
                    int port;
                    if (colonIdx == 0 || !int.TryParse(portText, out port) || port < 1 || port > 65535)
                    {
                        error = "仅支持 http:// 或 https:// 网址链接。";
                        return false;
                    }
                }

                candidate = "https://" + trimmed;
            }

            Uri uri;
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out uri))
            {
                error = "网址格式无效，请检查后重试。";
                return false;
            }

            bool isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
            bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            if ((!isHttp && !isHttps) || string.IsNullOrWhiteSpace(uri.Host))
            {
                error = "仅支持 http:// 或 https:// 网址链接。";
                return false;
            }

            normalized = uri.AbsoluteUri;
            return true;
        }

        public static void OpenInDefaultBrowser(string url)
        {
            string normalized;
            string error;
            if (!TryNormalizeUrl(url, out normalized, out error))
            {
                throw new ArgumentException(error, "url");
            }

            ProcessStartInfo psi = new ProcessStartInfo(normalized);
            psi.UseShellExecute = true;
            Process proc = Process.Start(psi);
            if (proc != null)
            {
                proc.Dispose();
            }
        }
    }

    public enum LinkLaunchKind { Url, DataFolder }
    public enum LinkLaunchStatus { Succeeded, RejectedQueueFull, Failed, InfoMissingFile, InfoMissingDir }

    public sealed class LinkLaunchResult
    {
        public long RequestSeq { get; internal set; }
        public LinkLaunchKind Kind { get; internal set; }
        public string DisplayName { get; internal set; }
        public string SanitizedTarget { get; internal set; }
        public LinkLaunchStatus Status { get; internal set; }
        public string Message { get; internal set; }
    }

    public sealed class LinkLauncher : IDisposable
    {
        private sealed class Request
        {
            public string Target, DirectoryPath;
            public LinkLaunchResult Result;
        }

        private readonly BlockingCollection<Request> queue;
        private readonly ConcurrentQueue<LinkLaunchResult> completed = new ConcurrentQueue<LinkLaunchResult>();
        private readonly Func<ProcessStartInfo, Process> start;
        private readonly Thread worker;
        private readonly object gate = new object();
        private long sequence;
        private int pending;
        private volatile bool disposed;

        public LinkLauncher() : this(16, Process.Start) { }

        public LinkLauncher(int capacity, Func<ProcessStartInfo, Process> startProcess)
        {
            start = startProcess ?? throw new ArgumentNullException(nameof(startProcess));
            queue = new BlockingCollection<Request>(capacity);
            worker = new Thread(Run) { IsBackground = true, Name = "Workbench.Links.Launcher" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

        public bool HasPendingWork => !disposed && Volatile.Read(ref pending) != 0;
        public bool IsWorkerAlive => worker.IsAlive;
        public long LastRequestSeq => Interlocked.Read(ref sequence);

        public static string SanitizeUrlForLog(string url)
        {
            string normalized, error;
            if (!LinkValidation.TryNormalizeUrl(url, out normalized, out error)) return "";
            var uri = new Uri(normalized, UriKind.Absolute);
            // 路径段也可能是令牌，只保留是否包含子路径。
            return uri.Scheme + "://" + uri.Authority + (uri.AbsolutePath == "/" ? "/" : "/…");
        }

        public bool EnqueueOpenUrl(string rawUrl, string displayName, out long requestSeq, out string error)
        {
            lock (gate)
            {
                requestSeq = Interlocked.Increment(ref sequence);
                string normalized;
                if (!LinkValidation.TryNormalizeUrl(rawUrl, out normalized, out error))
                    throw new ArgumentException(error, nameof(rawUrl));
                return Submit(new Request {
                    Target = normalized,
                    Result = new LinkLaunchResult { RequestSeq = requestSeq, Kind = LinkLaunchKind.Url,
                        DisplayName = displayName, SanitizedTarget = SanitizeUrlForLog(normalized) }
                }, out error);
            }
        }

        public bool EnqueueOpenDataFolder(string filePath, string stateDir, out long requestSeq, out string error)
        {
            lock (gate)
            {
                requestSeq = Interlocked.Increment(ref sequence);
                return Submit(new Request {
                    Target = filePath, DirectoryPath = stateDir,
                    Result = new LinkLaunchResult { RequestSeq = requestSeq, Kind = LinkLaunchKind.DataFolder,
                        DisplayName = "数据目录", SanitizedTarget = "links.json" }
                }, out error);
            }
        }

        private bool Submit(Request request, out string error)
        {
            error = "";
            if (disposed) { error = "启动器已关闭。"; return false; }
            Interlocked.Increment(ref pending);
            if (queue.TryAdd(request)) return true;
            Interlocked.Decrement(ref pending);
            error = "打开队列繁忙，请稍后重试。";
            return false;
        }

        private void Run()
        {
            using (queue)
            foreach (Request request in queue.GetConsumingEnumerable())
            {
                if (disposed) continue;
                LinkLaunchResult result = request.Result;
                try
                {
                    ProcessStartInfo psi = null;
                    if (result.Kind == LinkLaunchKind.Url)
                        psi = new ProcessStartInfo(request.Target);
                    else if (File.Exists(request.Target))
                        psi = new ProcessStartInfo("explorer.exe", "/select,\"" + request.Target + "\"");
                    else if (Directory.Exists(request.DirectoryPath))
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
                    if (psi != null && !disposed)
                    {
                        psi.UseShellExecute = true;
                        Process process = start(psi);
                        if (process != null) process.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    result.Status = LinkLaunchStatus.Failed;
                    result.Message = (result.Kind == LinkLaunchKind.Url ? "无法打开网址" : "无法打开数据目录")
                        + "（" + ex.GetType().Name + "）。";
                }
                if (!disposed) completed.Enqueue(result);
            }
        }

        public List<LinkLaunchResult> DrainResults()
        {
            var results = new List<LinkLaunchResult>();
            LinkLaunchResult result;
            while (completed.TryDequeue(out result))
            {
                results.Add(result);
                Interlocked.Decrement(ref pending);
            }
            return results;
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
