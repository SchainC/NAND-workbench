using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

namespace Workbench.Core.Sync
{
    public sealed class RemoteSourceService : IRemoteSourceService
    {
        private static readonly Regex UncRootRegex = new Regex(@"^\\\\([^\\]+)\\[^\\]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex UncHostRegex = new Regex(@"^\\\\([^\\]+)\\", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex DriveRootRegex = new Regex(@"^([A-Za-z]):(?:\\(.*))?$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex SingleDriveLetterRegex = new Regex(@"^[A-Z]$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex DriveCleanRegex = new Regex(@"[:\\\s]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private const int ExternalCommandTimeoutMs = 15_000;
        private static readonly Regex AliasCleanRegex = new Regex(@"[^A-Za-z0-9._-]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private readonly Func<string, int, int, bool>? _tcpProber;
        private readonly Func<string, IReadOnlyList<string>, string?, (int ExitCode, string Output)>? _commandRunner;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

        public RemoteSourceService()
            : this(null, null)
        {
        }

        public RemoteSourceService(
            Func<string, int, int, bool>? tcpProber,
            Func<string, IReadOnlyList<string>, string?, (int ExitCode, string Output)>? commandRunner)
        {
            _tcpProber = tcpProber;
            _commandRunner = commandRunner;
        }

        public RemoteErrorInfo GetRemoteErrorInfo(Exception exception)
        {
            int code = 0;
            Exception? current = exception;
            while (current != null)
            {
                // Recognize Win32 HRESULTs (0x8007xxxx); skip wrapper HRESULTs (0x80131xxx).
                if ((current.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
                {
                    code = current.HResult & 0xFFFF;
                    break;
                }

                current = current.InnerException;
            }

            if (code == 0)
            {
                current = exception;
                while (current != null)
                {
                    if (current is Win32Exception w32 && w32.NativeErrorCode != 0)
                    {
                        code = w32.NativeErrorCode;
                        break;
                    }

                    current = current.InnerException;
                }
            }

            if (code == 0 && exception != null)
            {
                code = exception.HResult & 0xFFFF;
            }

            string category = code switch
            {
                5 => "AccessDenied",
                53 => "Network",
                67 => "Share",
                1219 => "Logon",
                1326 => "Logon",
                1909 => "Policy",
                1920 => "Policy",
                1231 => "Network",
                64 => "Network",
                123 => "Path",
                3 => "Path",
                2 => "Path",
                _ => "Unknown"
            };

            string message = "未知错误";
            current = exception;
            while (current != null)
            {
                if (!string.IsNullOrWhiteSpace(current.Message))
                {
                    message = current.Message;
                }

                current = current.InnerException;
            }

            return new RemoteErrorInfo
            {
                Category = category,
                Code = code,
                Message = message
            };
        }

        public bool TestTcpPort(string hostName, int port, int timeoutMs = 500)
        {
            if (string.IsNullOrWhiteSpace(hostName) || port <= 0)
            {
                return false;
            }

            if (timeoutMs < 50)
            {
                timeoutMs = 50;
            }

            if (_tcpProber != null)
            {
                return _tcpProber(hostName, port, timeoutMs);
            }

            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                client.ConnectAsync(hostName.Trim(), port, cts.Token).AsTask().GetAwaiter().GetResult();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public RemoteProbeResult TestSource(RemoteSessionSource source)
        {
            string root = source?.UncRoot ?? string.Empty;
            if (string.IsNullOrEmpty(root))
            {
                return new RemoteProbeResult
                {
                    Ok = false,
                    Category = "Path",
                    Code = 0,
                    Message = "未填写 UNC 根目录"
                };
            }

            Match match = UncRootRegex.Match(root);
            if (match.Success)
            {
                string hostName = match.Groups[1].Value;
                if (!TestTcpPort(hostName, 445, 500))
                {
                    if (TestTcpPort(hostName, 3389, 500))
                    {
                        return new RemoteProbeResult
                        {
                            Ok = false,
                            Category = "Firewall445",
                            Code = 53,
                            Message = "SMB 445 不可达，但 RDP 3389 可达（跨网段 445 可能被策略拦截，建议改用下方「RDP 映射盘同步助手」或联系 IT 放行 445）"
                        };
                    }

                    return new RemoteProbeResult
                    {
                        Ok = false,
                        Category = "Network",
                        Code = 53,
                        Message = $"无法连接主机 {hostName} 的 445 端口（主机离线或网络不可达）"
                    };
                }
            }

            try
            {
                // Enumerate directly to preserve raw Win32 error codes (53/67/5 etc.).
                using IEnumerator<string> enumerator = Directory.EnumerateFiles(root, "session*.dat", SearchOption.TopDirectoryOnly).GetEnumerator();
                _ = enumerator.MoveNext();
                return new RemoteProbeResult
                {
                    Ok = true,
                    Category = null,
                    Code = 0,
                    Message = "共享目录可以访问"
                };
            }
            catch (Exception ex)
            {
                RemoteErrorInfo info = GetRemoteErrorInfo(ex);
                return new RemoteProbeResult
                {
                    Ok = false,
                    Category = info.Category,
                    Code = info.Code,
                    Message = info.Message
                };
            }
        }

        public RemoteCredentialAction GetCredentialAction(string? user, string? password, bool allowEmptyPassword = false)
        {
            if (string.IsNullOrWhiteSpace(user))
            {
                return RemoteCredentialAction.CurrentIdentity;
            }

            if (string.IsNullOrEmpty(password) && !allowEmptyPassword)
            {
                return RemoteCredentialAction.ReuseSaved;
            }

            return RemoteCredentialAction.Write;
        }

        public string[] GetCmdkeyArguments(string target, string user)
        {
            return new[] { $"/add:{target}", $"/user:{user}", "/pass:" };
        }

        public RemoteCredentialResult SetCredential(string target, string user, string password = "")
        {
            if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(user))
            {
                return new RemoteCredentialResult
                {
                    Ok = false,
                    Code = -1,
                    Message = "缺少凭据目标或账号"
                };
            }

            int code;
            string output;
            try
            {
                string[] args = GetCmdkeyArguments(target.Trim(), user.Trim());
                (code, output) = RunExternalCommand("cmdkey.exe", args, password ?? string.Empty);
                output = output.Trim();
            }
            catch (Exception ex)
            {
                return new RemoteCredentialResult
                {
                    Ok = false,
                    Code = -1,
                    Message = ex.Message
                };
            }

            bool ok = code == 0;
            return new RemoteCredentialResult
            {
                Ok = ok,
                Code = code,
                Message = ok ? "cmdkey 写入成功" : $"cmdkey 失败（exit {code}）：{output}",
                Output = output
            };
        }

        public void ClearSession(string hostName)
        {
            if (string.IsNullOrWhiteSpace(hostName))
            {
                return;
            }

            try
            {
                RunExternalCommand("net.exe", new[] { "use", $"\\\\{hostName}", "/delete", "/y" }, null);
            }
            catch
            {
                // Failing to delete a non-existent session is expected.
            }
        }

        public string GetRelativePath(string root, string fullPath)
        {
            string rootFull = Path.GetFullPath(root).TrimEnd('\\', '/');
            string fileFull = Path.GetFullPath(fullPath);
            string prefix = rootFull + "\\";
            if (!fileFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("文件路径超出共享根目录");
            }

            string relative = fileFull.Substring(prefix.Length);
            foreach (string part in relative.Split(new[] { '\\', '/' }))
            {
                if (string.Equals(part, "..", StringComparison.Ordinal) ||
                    string.Equals(part, ".", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("共享文件包含非法相对路径");
                }
            }

            return relative;
        }

        public string GetHostName(string? uncRoot)
        {
            if (string.IsNullOrEmpty(uncRoot))
            {
                return string.Empty;
            }

            Match match = UncRootRegex.Match(uncRoot);
            return match.Success ? match.Groups[1].Value : string.Empty;
        }

        public string GetMirrorFolderName(RemoteSessionSource source)
        {
            string hostName = GetHostName(source?.UncRoot);
            if (!string.IsNullOrEmpty(hostName))
            {
                return hostName;
            }

            return source?.Id ?? string.Empty;
        }

        public void MoveLegacyMirrorFolder(string mirrorRoot, string sourceId, string targetFolder)
        {
            if (string.IsNullOrEmpty(mirrorRoot) || string.IsNullOrEmpty(sourceId) ||
                string.Equals(targetFolder, sourceId, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                string legacy = Path.Combine(mirrorRoot, sourceId);
                string target = Path.Combine(mirrorRoot, targetFolder);
                if (Directory.Exists(legacy) && !Directory.Exists(target))
                {
                    Directory.Move(legacy, target);
                }
            }
            catch
            {
                // Ignore migration failures (e.g. missing drive or locked folder).
            }
        }

        public string GetSessionTestComputer(string? path, WorkbenchStateModel state)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "本机";
            }

            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch
            {
                full = path.Trim();
            }

            List<string> roots = GetLogRoots(state);
            List<RemoteSessionSource> sources = state != null
                ? RemoteSessionSource.ReadFromSettings(state.Settings)
                : new List<RemoteSessionSource>();

            foreach (string root in roots)
            {
                foreach (string kind in new[] { "remote", "rdp" })
                {
                    string relative;
                    try
                    {
                        string baseDir = Path.Combine(root, string.Equals(kind, "remote", StringComparison.Ordinal) ? "_wb_remote" : "_wb_rdp");
                        relative = GetRelativePath(baseDir, full);
                    }
                    catch
                    {
                        continue;
                    }

                    string[] parts = relative.Split(new[] { '\\', '/' });
                    if (parts.Length == 0 || string.IsNullOrEmpty(parts[0]))
                    {
                        continue;
                    }

                    if (string.Equals(kind, "rdp", StringComparison.Ordinal))
                    {
                        return parts[0];
                    }

                    string sourceId = parts[0];
                    foreach (RemoteSessionSource source in sources)
                    {
                        if (string.Equals(source.Id, sourceId, StringComparison.Ordinal))
                        {
                            string hostName = GetHostName(source.UncRoot);
                            if (!string.IsNullOrEmpty(hostName))
                            {
                                return hostName;
                            }

                            if (!string.IsNullOrEmpty(source.Name))
                            {
                                return source.Name;
                            }

                            break;
                        }
                    }

                    return sourceId;
                }
            }

            Match uncMatch = UncHostRegex.Match(full);
            if (uncMatch.Success)
            {
                return uncMatch.Groups[1].Value;
            }

            return "本机";
        }

        public RemoteFileCopyResult CopyFileAtomic(string sourcePath, string destinationPath, byte[]? buffer = null)
        {
            string destinationFull = Path.GetFullPath(destinationPath);
            string? destinationDir = Path.GetDirectoryName(destinationFull);
            if (!string.IsNullOrEmpty(destinationDir))
            {
                Directory.CreateDirectory(destinationDir);
            }

            string tempPath = destinationFull + ".part-" + Guid.NewGuid().ToString("N");
            FileStream? source = null;
            FileStream? target = null;
            try
            {
                source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long sourceLength = source.Length;
                DateTime sourceWriteUtc = File.GetLastWriteTimeUtc(sourcePath);

                target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] copyBuffer = (buffer != null && buffer.Length > 0) ? buffer : new byte[1_048_576];
                long remaining = sourceLength;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(copyBuffer.Length, remaining);
                    int read = source.Read(copyBuffer, 0, toRead);
                    if (read <= 0)
                    {
                        throw new IOException("源文件在复制过程中被截断");
                    }

                    target.Write(copyBuffer, 0, read);
                    remaining -= read;
                }

                target.Flush(flushToDisk: true);
                target.Dispose();
                target = null;

                File.SetLastWriteTimeUtc(tempPath, sourceWriteUtc);
                if (File.Exists(destinationFull))
                {
                    string backupPath = destinationFull + ".bak-" + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.Replace(tempPath, destinationFull, backupPath);
                    }
                    finally
                    {
                        if (File.Exists(backupPath))
                        {
                            try { File.Delete(backupPath); } catch { }
                        }
                    }
                }
                else
                {
                    File.Move(tempPath, destinationFull);
                }

                return new RemoteFileCopyResult
                {
                    Ok = true,
                    Length = sourceLength,
                    LastWriteTimeUtc = sourceWriteUtc
                };
            }
            finally
            {
                target?.Dispose();
                source?.Dispose();
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        public RemoteFileCopyResult CopyFileWithRetry(string sourcePath, string destinationPath, int retries = 2, byte[]? buffer = null)
        {
            byte[] copyBuffer = (buffer != null && buffer.Length > 0) ? buffer : new byte[1_048_576];
            Exception? lastError = null;
            for (int attempt = 0; attempt <= retries; attempt++)
            {
                try
                {
                    return CopyFileAtomic(sourcePath, destinationPath, copyBuffer);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < retries)
                    {
                        Thread.Sleep(150 * (attempt + 1));
                    }
                }
            }

            throw lastError ?? new IOException("复制失败");
        }

        public RemoteMirrorResult RunMirror(string? root, WorkbenchStateModel state, DateTimeOffset now)
        {
            string checkedAt = now.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            var sourceResults = new List<RemoteSourceSyncStatus>();
            var notes = new List<string>();
            bool overallOk = true;
            int totalCopied = 0;
            int totalSkipped = 0;

            List<RemoteSessionSource> allSources = state != null
                ? RemoteSessionSource.ReadFromSettings(state.Settings)
                : new List<RemoteSessionSource>();
            List<RemoteSessionSource> enabledSources = allSources.Where(s => s.Enabled).ToList();

            if (enabledSources.Count == 0)
            {
                return new RemoteMirrorResult
                {
                    Ok = true,
                    CheckedAt = checkedAt,
                    SourceResults = sourceResults,
                    Notes = notes,
                    Copied = 0,
                    Skipped = 0
                };
            }

            if (string.IsNullOrEmpty(root))
            {
                notes.Add("已启用内网来源，但尚未设置本地日志目录");
                return new RemoteMirrorResult
                {
                    Ok = false,
                    CheckedAt = checkedAt,
                    SourceResults = sourceResults,
                    Notes = notes,
                    Copied = 0,
                    Skipped = 0
                };
            }

            string mirrorRoot = Path.Combine(root, "_wb_remote");
            Dictionary<string, RemoteSourceSyncStatus> statusMap = state != null
                ? RemoteSourceSyncStatus.ReadFromSettings(state.Settings)
                : new Dictionary<string, RemoteSourceSyncStatus>(StringComparer.Ordinal);

            var copyBuffer = new byte[1_048_576];
            var usedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var jsonByDirectory = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (RemoteSessionSource source in enabledSources)
            {
                string sourceId = source.Id ?? string.Empty;
                string sourceName = source.Name ?? string.Empty;
                string mirrorFolder = GetMirrorFolderName(source);
                if (!usedFolders.Add(mirrorFolder))
                {
                    mirrorFolder = sourceId;
                }
                usedFolders.Add(mirrorFolder);

                var status = new RemoteSourceSyncStatus
                {
                    SourceId = sourceId,
                    Name = sourceName,
                    Ok = false,
                    Copied = 0,
                    Skipped = 0,
                    ErrorCategory = null,
                    ErrorCode = 0,
                    Message = null,
                    CheckedAt = checkedAt
                };

                try
                {
                    RemoteProbeResult test = TestSource(source);
                    if (!test.Ok)
                    {
                        status.ErrorCategory = test.Category;
                        status.ErrorCode = test.Code;
                        status.Message = test.Message;
                        notes.Add($"{sourceName}：{status.Message}");
                    }
                    else
                    {
                        string sourceRoot = Path.GetFullPath(source.UncRoot).TrimEnd('\\');
                        string sourceMirror = Path.Combine(mirrorRoot, mirrorFolder);
                        MoveLegacyMirrorFolder(mirrorRoot, sourceId, mirrorFolder);

                        var files = new List<string>();
                        var stack = new Stack<string>();
                        stack.Push(sourceRoot);
                        while (stack.Count > 0)
                        {
                            string dir = stack.Pop();
                            try
                            {
                                foreach (string file in Directory.EnumerateFiles(dir, "session*.dat", SearchOption.TopDirectoryOnly))
                                {
                                    files.Add(file);
                                }

                                foreach (string sub in Directory.EnumerateDirectories(dir))
                                {
                                    try
                                    {
                                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                                        {
                                            continue;
                                        }

                                        stack.Push(sub);
                                    }
                                    catch (Exception ex)
                                    {
                                        RemoteErrorInfo info = GetRemoteErrorInfo(ex);
                                        status.ErrorCategory = info.Category;
                                        status.ErrorCode = info.Code;
                                        status.Message = $"部分子目录无法访问：{sub}（{info.Message}）";
                                        notes.Add($"{sourceName}：{status.Message}");
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                if (string.Equals(dir, sourceRoot, StringComparison.OrdinalIgnoreCase))
                                {
                                    throw;
                                }

                                RemoteErrorInfo info = GetRemoteErrorInfo(ex);
                                status.ErrorCategory = info.Category;
                                status.ErrorCode = info.Code;
                                status.Message = $"部分子目录无法访问：{dir}（{info.Message}）";
                                notes.Add($"{sourceName}：{status.Message}");
                            }
                        }

                        var jsonCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (source.SameDirJson)
                        {
                            var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (string file in files)
                            {
                                string? dir = Path.GetDirectoryName(file);
                                if (string.IsNullOrEmpty(dir))
                                {
                                    continue;
                                }

                                string dirKey = Path.GetFullPath(dir).TrimEnd('\\', '/');
                                if (!seenDirectories.Add(dirKey))
                                {
                                    continue;
                                }

                                try
                                {
                                    if (!jsonByDirectory.TryGetValue(dirKey, out List<string>? names))
                                    {
                                        // Do not cache partial directory enumeration as a successful result.
                                        names = Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                                            .Select(Path.GetFileName)
                                            .Where(n => !string.IsNullOrEmpty(n))
                                            .Cast<string>()
                                            .ToList();
                                        jsonByDirectory[dirKey] = names;
                                    }

                                    foreach (string name in names)
                                    {
                                        jsonCandidates.Add(Path.Combine(dir, name));
                                    }
                                }
                                catch (Exception ex)
                                {
                                    RemoteErrorInfo info = GetRemoteErrorInfo(ex);
                                    status.ErrorCategory = info.Category;
                                    status.ErrorCode = info.Code;
                                    status.Message = $"部分子目录无法访问：{dir}（{info.Message}）";
                                    notes.Add($"{sourceName}：{status.Message}");
                                }
                            }
                        }

                        files.AddRange(jsonCandidates);
                        foreach (string file in files)
                        {
                            string relative = GetRelativePath(sourceRoot, file);
                            string signature = GetFileSignature(file, probeOpenHandle: true);
                            string destination = Path.Combine(sourceMirror, relative);
                            string? destinationSignature = File.Exists(destination) ? GetFileSignature(destination) : null;
                            if (string.Equals(destinationSignature, signature, StringComparison.Ordinal))
                            {
                                status.Skipped++;
                                continue;
                            }

                            try
                            {
                                CopyFileWithRetry(file, destination, retries: 2, buffer: copyBuffer);
                                status.Copied++;
                            }
                            catch (Exception ex)
                            {
                                RemoteErrorInfo info = GetRemoteErrorInfo(ex);
                                status.Ok = false;
                                status.ErrorCategory = info.Category;
                                status.ErrorCode = info.Code;
                                status.Message = $"复制失败：{relative}（{info.Message}）";
                                notes.Add($"{sourceName}：{status.Message}");
                                break;
                            }
                        }

                        if (string.IsNullOrEmpty(status.Message))
                        {
                            status.Ok = true;
                            status.Message = $"复制 {status.Copied} 个，跳过 {status.Skipped} 个";
                        }
                    }
                }
                catch (Exception ex)
                {
                    RemoteErrorInfo info = GetRemoteErrorInfo(ex);
                    status.ErrorCategory = info.Category;
                    status.ErrorCode = info.Code;
                    status.Message = info.Message;
                    notes.Add($"{sourceName}：{status.Message}");
                }

                totalCopied += status.Copied;
                totalSkipped += status.Skipped;
                if (!status.Ok)
                {
                    overallOk = false;
                }

                statusMap[sourceId] = status;
                sourceResults.Add(status);
            }

            if (state != null)
            {
                RemoteSourceSyncStatus.WriteToSettings(state.Settings, statusMap);
            }

            return new RemoteMirrorResult
            {
                Ok = overallOk,
                CheckedAt = checkedAt,
                SourceResults = sourceResults,
                Notes = notes,
                Copied = totalCopied,
                Skipped = totalSkipped
            };
        }

        public string BuildRdpFileContent(string hostAddress, string driveLetter)
        {
            string hostClean = (hostAddress ?? string.Empty).Trim();
            if (hostClean.Length == 0)
            {
                throw new ArgumentException("请填写测试机地址。", nameof(hostAddress));
            }

            string dl = DriveCleanRegex.Replace((driveLetter ?? string.Empty).Trim(), string.Empty).ToUpperInvariant();
            if (!SingleDriveLetterRegex.IsMatch(dl))
            {
                throw new ArgumentException($"无效的映射盘符：{driveLetter}", nameof(driveLetter));
            }

            return string.Join("\r\n", new[]
            {
                "screen mode id:i:2",
                $"full address:s:{hostClean}",
                $"drivestoredirect:s:{dl}:",
                "redirectclipboard:i:1"
            }) + "\r\n";
        }

        public string GetRdpTargetPath(string logRoot, string hostAddress, string driveLetter = "")
        {
            string fullRoot = Path.GetFullPath(logRoot).TrimEnd('\\', '/');
            string drive;
            string sub;
            Match match = DriveRootRegex.Match(fullRoot);
            if (match.Success)
            {
                string trimmedLetter = (driveLetter ?? string.Empty).Trim();
                drive = trimmedLetter.Length > 0
                    ? DriveCleanRegex.Replace(trimmedLetter, string.Empty).ToUpperInvariant()
                    : match.Groups[1].Value.ToUpperInvariant();
                sub = match.Groups[2].Success ? match.Groups[2].Value.Trim('\\', '/') : string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(driveLetter))
            {
                drive = DriveCleanRegex.Replace(driveLetter.Trim(), string.Empty).ToUpperInvariant();
                sub = fullRoot.TrimStart('\\', '/');
            }
            else
            {
                throw new ArgumentException("统一日志目录必须是带盘符的本地路径，或显式指定盘符。", nameof(logRoot));
            }

            if (!SingleDriveLetterRegex.IsMatch(drive))
            {
                throw new ArgumentException($"无效的映射盘符：{drive}", nameof(driveLetter));
            }

            string alias = AliasCleanRegex.Replace((hostAddress ?? string.Empty).Trim(), "_").Trim('_');
            if (alias.Length == 0)
            {
                alias = "tester";
            }

            string basePath = $"\\\\tsclient\\{drive}";
            if (sub.Length > 0)
            {
                basePath = $"{basePath}\\{sub}";
            }

            return $"{basePath}\\_wb_rdp\\{alias}";
        }

        public string GetRdpRegisterCommand(
            string scriptPathOnTester,
            string sourceDirOnTester,
            string targetUncOnTester,
            int intervalSeconds = 60,
            int maxDepth = 3,
            int recentDays = 14)
        {
            if (intervalSeconds < 5) intervalSeconds = 5;
            if (maxDepth < 0) maxDepth = 0;
            if (recentDays < 0) recentDays = 0;

            static string EscapePsSingle(string value) => value.Replace("'", "''", StringComparison.Ordinal);

            string sPath = EscapePsSingle((scriptPathOnTester ?? string.Empty).Trim());
            string srcDir = EscapePsSingle((sourceDirOnTester ?? string.Empty).Trim());
            string dstUnc = EscapePsSingle((targetUncOnTester ?? string.Empty).Trim());
            string argStr = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{sPath}\" -SourceRoots \"{srcDir}\" -TargetRoot \"{dstUnc}\" -IntervalSeconds {intervalSeconds} -MaxDepth {maxDepth} -RecentDays {recentDays}";
            string argEsc = EscapePsSingle(argStr);

            return "$taskName = 'PersonalWorkbench_RdpSync'; " +
                   $"$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '{argEsc}'; " +
                   "$trigger = New-ScheduledTaskTrigger -AtLogOn; " +
                   "$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew; " +
                   "Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null; " +
                   "Start-ScheduledTask -TaskName $taskName";
        }

        public string GetRdpOnceCommand(
            string scriptPathOnTester,
            string sourceDirOnTester,
            string targetUncOnTester,
            int maxDepth = 3,
            int recentDays = 14)
        {
            if (maxDepth < 0) maxDepth = 0;
            if (recentDays < 0) recentDays = 0;

            static string EscapePsSingle(string value) => value.Replace("'", "''", StringComparison.Ordinal);

            string sPath = EscapePsSingle((scriptPathOnTester ?? string.Empty).Trim());
            string srcDir = EscapePsSingle((sourceDirOnTester ?? string.Empty).Trim());
            string dstUnc = EscapePsSingle((targetUncOnTester ?? string.Empty).Trim());
            return $"& powershell.exe -NoProfile -ExecutionPolicy Bypass -File '{sPath}' -SourceRoots '{srcDir}' -TargetRoot '{dstUnc}' -MaxDepth {maxDepth} -RecentDays {recentDays} -RunOnce";
        }

        public string GetFileSignature(string path, bool probeOpenHandle = false)
        {
            if (probeOpenHandle)
            {
                try
                {
                    long len;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        len = fs.Length;
                        if (len > 0)
                        {
                            fs.Seek(len - 1, SeekOrigin.Begin);
                            _ = fs.ReadByte();
                        }
                    }

                    long writeTicks = File.GetLastWriteTimeUtc(path).Ticks;
                    return $"{len}|{writeTicks}";
                }
                catch (IOException)
                {
                    // Fall back to directory metadata when exclusively locked; caller will surface the error on read/copy.
                }
            }

            var fi = new FileInfo(path);
            return $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        }

        public string GetPathKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string full = path.Trim();
            try
            {
                full = Path.GetFullPath(full);
            }
            catch
            {
                // Preserve trimmed value if GetFullPath rejects malformed syntax.
            }

            if (OperatingSystem.IsWindows())
            {
                full = ResolveLongPathWindows(full);
            }

            return full.TrimEnd('\\', '/').ToLowerInvariant();
        }

        private static string ResolveLongPathWindows(string path)
        {
            try
            {
                var buffer = new StringBuilder(Math.Max(260, path.Length + 16));
                uint len = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
                if (len > (uint)buffer.Capacity)
                {
                    buffer = new StringBuilder((int)len + 2);
                    len = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
                }

                if (len > 0 && len < (uint)buffer.Capacity)
                {
                    return buffer.ToString();
                }
            }
            catch
            {
                // Non-existent paths or unsupported roots keep the GetFullPath value.
            }

            return path;
        }

        private static List<string> GetLogRoots(WorkbenchStateModel? state)
        {
            var list = new List<string>();
            if (state?.Settings == null)
            {
                return list;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (state.Settings.LogRoots != null)
            {
                foreach (string item in state.Settings.LogRoots)
                {
                    string normalized = NormalizeLogRoot(item);
                    if (normalized.Length > 0 && seen.Add(normalized))
                    {
                        list.Add(normalized);
                    }
                }
            }

            if (list.Count == 0 && !string.IsNullOrWhiteSpace(state.Settings.LogRoot))
            {
                string normalized = NormalizeLogRoot(state.Settings.LogRoot);
                if (normalized.Length > 0 && seen.Add(normalized))
                {
                    list.Add(normalized);
                }
            }

            return list;
        }

        private static string NormalizeLogRoot(string? value)
        {
            string trimmed = (value ?? string.Empty).Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }

            try
            {
                trimmed = Path.GetFullPath(trimmed);
            }
            catch
            {
                // Preserve trimmed value.
            }

            if (trimmed.Length == 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && trimmed[2] == '\\')
            {
                return trimmed;
            }

            return trimmed.TrimEnd('\\');
        }

        private (int ExitCode, string Output) RunExternalCommand(string fileName, IReadOnlyList<string> args, string? stdinContent)
        {
            if (_commandRunner != null)
            {
                return _commandRunner(fileName, args, stdinContent);
            }

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = stdinContent != null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = psi };
            process.Start();

            Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stdErrTask = process.StandardError.ReadToEndAsync();

            if (stdinContent != null)
            {
                using (StreamWriter sw = process.StandardInput)
                {
                    sw.WriteLine(stdinContent);
                }
            }

            if (!process.WaitForExit(ExternalCommandTimeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.WaitForExit(2000); } catch { }
                _ = stdOutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _ = stdErrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new TimeoutException($"外部命令执行超时：{fileName}");
            }

            process.WaitForExit();
            string stdOut = stdOutTask.GetAwaiter().GetResult();
            string stdErr = stdErrTask.GetAwaiter().GetResult();

            string combined = string.IsNullOrEmpty(stdErr)
                ? stdOut
                : (string.IsNullOrEmpty(stdOut) ? stdErr : stdOut + Environment.NewLine + stdErr);
            return (process.ExitCode, combined);
        }
    }
}
