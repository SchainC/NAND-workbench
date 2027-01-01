using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Settings
{
    internal sealed class SourceSaveOutcome
    {
        public bool Success { get; init; }
        public string? SavedId { get; init; }
        public string? SavedName { get; init; }
        public string? ErrorMessage { get; init; }
        public string ErrorBrushKey { get; init; } = "Brush.Orange";
    }

    internal sealed class SourceDeleteOutcome
    {
        public bool Success { get; init; }
        public string? ErrorMessage { get; init; }
    }

    internal sealed class CredentialFlowOutcome
    {
        public string HostName { get; set; } = string.Empty;
        public bool SetCredentialAttempted { get; set; }
        public bool SetCredentialOk { get; set; } = true;
        public string SetCredentialFailureHint { get; set; } = string.Empty;
        public List<string> Steps { get; set; } = new List<string>();
        public bool TestOk { get; set; }
        public string TestMessage { get; set; } = string.Empty;
        public int SessionCount { get; set; } = -1;
        public bool ClearPasswordOnSuccess { get; set; }
    }

    internal sealed class RdpExportPrep
    {
        public bool Success { get; init; }
        public string Drive { get; init; } = string.Empty;
        public string Content { get; init; } = string.Empty;
        public string SuggestedName { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
        public bool LogMessage { get; init; }
    }

    internal sealed class RdpCommandPrep
    {
        public bool Success { get; init; }
        public string Command { get; init; } = string.Empty;
        public string TargetUnc { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public string? ErrorMessage { get; init; }
    }

    internal static class SettingsRemoteController
    {
        private static readonly Regex UncRootRegex = new Regex(@"^\\\\[^\\]+\\[^\\]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex LocalDriveRootRegex = new Regex(@"^[A-Za-z]:\\", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex DrivePrefixRegex = new Regex(@"^([A-Za-z]):", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex SafeHostRegex = new Regex(@"[^A-Za-z0-9._-]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public static SourceSaveOutcome SaveSource(
            ITaskStateCoordinator coordinator,
            string? selectedId,
            string? rawName,
            string? rawUnc,
            string? rawUser,
            bool enabled,
            bool sameDirJson)
        {
            WorkbenchSettingsModel s = coordinator.State.Settings;
            string name = (rawName ?? string.Empty).Trim();
            string unc = (rawUnc ?? string.Empty).Trim();
            string user = (rawUser ?? string.Empty).Trim();

            if (name.Length == 0)
                return new SourceSaveOutcome { ErrorMessage = "请填写测试机名称。", ErrorBrushKey = "Brush.Orange" };
            if (!UncRootRegex.IsMatch(unc))
                return new SourceSaveOutcome { ErrorMessage = "UNC 根目录格式应为 \\\\服务器\\共享名\\路径。", ErrorBrushKey = "Brush.Orange" };

            List<RemoteSessionSource> existing = RemoteSessionSource.ReadFromSettings(s);
            var next = new List<RemoteSessionSource>(existing.Count);
            foreach (RemoteSessionSource item in existing) next.Add(item.Clone());

            int sourceIndex = -1;
            string id = selectedId ?? string.Empty;
            if (id.Length > 0)
            {
                for (int i = 0; i < next.Count; i++)
                {
                    if (string.Equals(next[i].Id, id, StringComparison.Ordinal))
                    {
                        sourceIndex = i;
                        break;
                    }
                }
                if (sourceIndex < 0)
                    return new SourceSaveOutcome { ErrorMessage = "选中的测试机来源已不存在，请重新选择或新建。", ErrorBrushKey = "Brush.Orange" };
            }
            else
            {
                for (int i = 0; i < next.Count; i++)
                {
                    if (string.Equals(next[i].Name, name, StringComparison.Ordinal) &&
                        string.Equals(next[i].UncRoot, unc, StringComparison.Ordinal))
                    {
                        sourceIndex = i;
                        break;
                    }
                }
            }

            RemoteSessionSource source;
            if (sourceIndex >= 0)
            {
                source = next[sourceIndex];
            }
            else
            {
                source = new RemoteSessionSource
                {
                    Id = "src_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                    SameDirJson = true,
                    Enabled = true
                };
                next.Add(source);
            }

            source.Name = name;
            source.UncRoot = unc;
            source.Enabled = enabled;
            source.SameDirJson = sameDirJson;
            source.User = user;
            StripPasswordExtensionData(source);

            List<JsonElement> oldSessionSources = s.SessionSources;
            RemoteSessionSource.WriteToSettings(s, next);
            try
            {
                coordinator.Save();
                return new SourceSaveOutcome
                {
                    Success = true,
                    SavedId = source.Id,
                    SavedName = name
                };
            }
            catch (Exception ex)
            {
                s.SessionSources = oldSessionSources;
                return new SourceSaveOutcome
                {
                    ErrorMessage = "状态保存失败：" + ex.Message,
                    ErrorBrushKey = "Brush.Red"
                };
            }
        }

        public static SourceDeleteOutcome RemoveSource(ITaskStateCoordinator coordinator, string sourceId)
        {
            WorkbenchSettingsModel s = coordinator.State.Settings;
            List<JsonElement> oldSources = s.SessionSources;
            Dictionary<string, JsonElement> oldStatus = s.SyncSourceStatus;

            List<RemoteSessionSource> remaining = RemoteSessionSource.ReadFromSettings(s)
                .Where(x => !string.Equals(x.Id, sourceId, StringComparison.Ordinal))
                .ToList();
            RemoteSessionSource.WriteToSettings(s, remaining);
            var nextStatus = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (s.SyncSourceStatus != null)
            {
                foreach (KeyValuePair<string, JsonElement> kvp in s.SyncSourceStatus)
                    nextStatus[kvp.Key] = kvp.Value;
            }
            nextStatus.Remove(sourceId);
            s.SyncSourceStatus = nextStatus;

            try
            {
                coordinator.Save();
                return new SourceDeleteOutcome { Success = true };
            }
            catch (Exception ex)
            {
                s.SessionSources = oldSources;
                s.SyncSourceStatus = oldStatus;
                return new SourceDeleteOutcome { ErrorMessage = "状态保存失败：" + ex.Message };
            }
        }

        public static void StripPasswordExtensionData(RemoteSessionSource source)
        {
            if (source.ExtensionData == null || source.ExtensionData.Count == 0) return;
            List<string> keys = source.ExtensionData.Keys
                .Where(k => k.Equals("password", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (string key in keys) source.ExtensionData.Remove(key);
        }

        public static CredentialFlowOutcome RunCredentialFlow(
            IRemoteSourceService remote,
            RemoteSessionSource source,
            string account,
            string password,
            bool allowEmpty,
            CancellationToken ct)
        {
            var outcome = new CredentialFlowOutcome { Steps = new List<string>(), SessionCount = -1 };
            string hostName = remote.GetHostName(source.UncRoot);
            outcome.HostName = hostName;
            RemoteCredentialAction action = remote.GetCredentialAction(account.Length == 0 ? null : account, password, allowEmpty);

            if (action == RemoteCredentialAction.Write)
            {
                ct.ThrowIfCancellationRequested();
                outcome.SetCredentialAttempted = true;
                RemoteCredentialResult cred = remote.SetCredential(hostName, account, password);
                outcome.SetCredentialOk = cred != null && cred.Ok;
                if (!outcome.SetCredentialOk)
                {
                    outcome.SetCredentialFailureHint = $"凭据写入失败（{hostName} → {account}）：{(cred != null ? cred.Message : string.Empty)}";
                    return outcome;
                }

                outcome.Steps.Add(password.Length > 0
                    ? $"凭据已写入 Windows：{hostName} → {account}"
                    : $"无密码凭据已写入 Windows：{hostName} → {account}");
                ct.ThrowIfCancellationRequested();
                remote.ClearSession(hostName);
                outcome.Steps.Add("已断开旧 SMB 会话");
                outcome.ClearPasswordOnSuccess = true;
            }
            else if (action == RemoteCredentialAction.ReuseSaved)
            {
                outcome.Steps.Add("密码留空：沿用 Windows 中已保存的凭据");
                remote.ClearSession(hostName);
                outcome.Steps.Add("已断开旧 SMB 会话");
            }
            else
            {
                outcome.Steps.Add("未填写账号：使用当前 Windows 登录身份");
                if (password.Length > 0 || allowEmpty)
                {
                    outcome.Steps.Add("未填写账号：没有写入输入的账号凭据");
                    outcome.ClearPasswordOnSuccess = true;
                }
            }

            ct.ThrowIfCancellationRequested();
            RemoteProbeResult test = remote.TestSource(source);
            outcome.TestOk = test != null && test.Ok;
            outcome.TestMessage = test?.Message ?? string.Empty;

            if (outcome.TestOk)
            {
                outcome.SessionCount = CountSessionsSafe(source.UncRoot, ct);
            }

            return outcome;
        }

        public static (bool Ok, string Hint, string BrushKey, bool ClearPassword) FormatCredentialOutcome(CredentialFlowOutcome outcome)
        {
            if (outcome.SetCredentialAttempted && !outcome.SetCredentialOk)
                return (false, outcome.SetCredentialFailureHint, "Brush.Red", false);

            if (!outcome.TestOk)
                return (false, string.Join("；", outcome.Steps) + "；共享仍不可访问：" + outcome.TestMessage, "Brush.Orange", false);

            string found = outcome.SessionCount >= 0
                ? $"共享可访问，发现 {outcome.SessionCount} 个 session*.dat"
                : "共享可访问";
            string okHint = string.Join("；", outcome.Steps) + $"；{found}。可点「保存并立即检查」开始镜像同步。";
            return (true, okHint, "Brush.Green", outcome.ClearPasswordOnSuccess);
        }

        public static (string Text, string BrushKey) BuildRdpHint(IRemoteSourceService remote, string logRoot, string hostText)
        {
            if (logRoot.Length == 0)
                return ("请先在上方设置至少一个「日志目录」（第一个需为本地盘符路径，如 D:\\TestLogs\\Session），再生成 \\\\tsclient 镜像路径。", "Brush.TextMuted");
            if (!LocalDriveRootRegex.IsMatch(logRoot))
                return ("当前第一个日志目录不是本地盘符路径，无法自动映射为 \\\\tsclient 路径。", "Brush.Orange");

            string previewHost = hostText.Length > 0 ? hostText : "10.0.0.10";
            try
            {
                string target = remote.GetRdpTargetPath(logRoot, previewHost, string.Empty);
                return ("将本机盘映射进远程桌面，测试机镜像目标：" + target, "Brush.TextMuted");
            }
            catch (Exception ex)
            {
                return (ex.Message, "Brush.Orange");
            }
        }

        public static RdpExportPrep PrepareRdpExport(IRemoteSourceService remote, string logRoot, string rawHost)
        {
            string hostAddr = (rawHost ?? string.Empty).Trim();
            if (hostAddr.Length == 0)
                return new RdpExportPrep { ErrorMessage = "请填写测试机 IP 或主机名（如 10.0.0.10）。", LogMessage = true };

            Match driveMatch = DrivePrefixRegex.Match(logRoot);
            if (!driveMatch.Success)
                return new RdpExportPrep { ErrorMessage = "请先在上方设置本地盘符上的第一个「日志目录」，以确定要映射的盘符。", LogMessage = true };

            string drive = driveMatch.Groups[1].Value.ToUpperInvariant();
            string content;
            try
            {
                content = remote.BuildRdpFileContent(hostAddr, drive);
            }
            catch (Exception ex)
            {
                return new RdpExportPrep { ErrorMessage = ex.Message, LogMessage = false };
            }

            string safeHost = SafeHostRegex.Replace(hostAddr, "_").Trim('_');
            if (safeHost.Length == 0) safeHost = "tester";
            return new RdpExportPrep
            {
                Success = true,
                Drive = drive,
                Content = content,
                SuggestedName = "workbench-" + safeHost + ".rdp"
            };
        }

        public static RdpCommandPrep BuildRdpCommand(IRemoteSourceService remote, string logRoot, string rawHost, string rawSrcDir, bool once)
        {
            string hostAddr = (rawHost ?? string.Empty).Trim();
            string srcDir = (rawSrcDir ?? string.Empty).Trim();
            if (hostAddr.Length == 0)
                return new RdpCommandPrep { ErrorMessage = "请填写测试机 IP 或主机名（如 10.0.0.10）。" };
            if (srcDir.Length == 0)
                return new RdpCommandPrep { ErrorMessage = "请填写测试机日志目录（如 D:\\TestLogs\\Log）。" };
            if (!LocalDriveRootRegex.IsMatch(logRoot))
                return new RdpCommandPrep { ErrorMessage = "请先在上方设置本地盘符上的第一个「日志目录」。" };

            try
            {
                string targetUnc = remote.GetRdpTargetPath(logRoot, hostAddr, string.Empty);
                if (once)
                {
                    return new RdpCommandPrep
                    {
                        Success = true,
                        TargetUnc = targetUnc,
                        Command = remote.GetRdpOnceCommand("C:\\Tools\\sync-to-rdp.ps1", srcDir, targetUnc, 3, 14),
                        Message = "已复制单次同步测试命令（不会创建常驻任务；请先将 tools\\sync-to-rdp.ps1 放到测试机 C:\\Tools\\sync-to-rdp.ps1）"
                    };
                }

                return new RdpCommandPrep
                {
                    Success = true,
                    TargetUnc = targetUnc,
                    Command = remote.GetRdpRegisterCommand("C:\\Tools\\sync-to-rdp.ps1", srcDir, targetUnc, 60, 3, 14),
                    Message = "已复制测试机常驻命令（默认扫描最近 14 天、最多 3 层目录；请先将 tools\\sync-to-rdp.ps1 放到测试机 C:\\Tools\\sync-to-rdp.ps1）"
                };
            }
            catch (Exception ex)
            {
                return new RdpCommandPrep { ErrorMessage = "生成命令失败：" + ex.Message };
            }
        }

        private static int CountSessionsSafe(string uncRoot, CancellationToken ct)
        {
            try
            {
                string root = Path.GetFullPath(uncRoot).TrimEnd('\\');
                var stack = new Stack<string>();
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
                stack.Push(root);
                int count = 0;

                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    string dir = stack.Pop();
                    try
                    {
                        foreach (string _ in Directory.EnumerateFiles(dir, "session*.dat", SearchOption.TopDirectoryOnly))
                        {
                            count++;
                        }
                    }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException) { }

                    try
                    {
                        foreach (string sub in Directory.EnumerateDirectories(dir))
                        {
                            try
                            {
                                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                                if (visited.Add(Path.GetFullPath(sub))) stack.Push(sub);
                            }
                            catch (UnauthorizedAccessException) { }
                            catch (IOException) { }
                        }
                    }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException) { }
                }

                return count;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return -1;
            }
        }
    }
}
