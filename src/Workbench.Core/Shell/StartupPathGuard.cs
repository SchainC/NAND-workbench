using System;
using System.Collections.Generic;
using System.IO;

namespace Workbench.Core.Shell
{
    public enum StateDirectorySource
    {
        CliArgument,
        EnvironmentVariable,
        ExplicitProductionDir,
        PreviewDefault
    }

    public sealed class StartupPathCheckResult
    {
        public string CanonicalStateDir { get; init; } = string.Empty;
        public StateDirectorySource Source { get; init; }
        public bool HasExistingState { get; init; }
        public IReadOnlyList<string> MissingExpectedFiles { get; init; } = Array.Empty<string>();
        public string? MissingExpectedDataWarning { get; init; }
        public bool CanProceed { get; init; }
        public string DiagnosticSummary { get; init; } = string.Empty;
    }

    public static class StartupPathGuard
    {
        public const string StateDirEnvironmentVariable = "PERSONAL_WORKBENCH_STATE_DIR";
        public const string PreviewDefaultDirectoryName = "wb-cs-preview";
        public const int RefusedExitCode = 6;

        public static readonly IReadOnlyList<string> ExpectedStateFiles = Array.AsReadOnly(new[]
        {
            "state.json",
            "links.json",
            "usage/usage.db"
        });

        private static readonly string[] OtherStatePaths =
        {
            CrossSessionLockCoordinator.LockFileName,
            CrossSessionLockCoordinator.LockInfoFileName,
            CrossSessionLockCoordinator.TraeSyncLockRelativePath,
            "preferences.json",
            "wpf-theme.json",
            "sync-cache.json",
            "state.backup.json",
            "links.backup.json",
            "usage/settings.json",
            "usage/trae-usage-latest.json",
            "usage/trae-report-commit.lock",
            "usage/trae-credentials.json",
            "usage/trae-browser-profile",
            "usage/usage.db-wal",
            "usage/usage.db-shm",
            "usage/usage.db-journal"
        };

        public static (string CanonicalStateDir, StateDirectorySource Source) ResolveStateDirectory(
            string? cliStateDir = null,
            string? envStateDir = null,
            string? explicitProductionDir = null,
            string? previewDefaultDir = null)
        {
            if (!string.IsNullOrWhiteSpace(cliStateDir))
            {
                return (NormalizeStateDirectory(cliStateDir), StateDirectorySource.CliArgument);
            }

            if (!string.IsNullOrWhiteSpace(envStateDir))
            {
                return (NormalizeStateDirectory(envStateDir), StateDirectorySource.EnvironmentVariable);
            }

            if (!string.IsNullOrWhiteSpace(explicitProductionDir))
            {
                return (NormalizeStateDirectory(explicitProductionDir), StateDirectorySource.ExplicitProductionDir);
            }

            string previewDir = previewDefaultDir ?? Path.Combine(Path.GetTempPath(), PreviewDefaultDirectoryName);
            return (NormalizeStateDirectory(previewDir), StateDirectorySource.PreviewDefault);
        }

        public static StartupPathCheckResult EvaluateFromEnvironment(
            string? cliStateDir = null,
            string? explicitProductionDir = null,
            bool expectExistingData = false)
        {
            string? envStateDir = Environment.GetEnvironmentVariable(StateDirEnvironmentVariable);
            return Evaluate(cliStateDir, envStateDir, explicitProductionDir, expectExistingData);
        }

        public static StartupPathCheckResult Evaluate(
            string? cliStateDir = null,
            string? envStateDir = null,
            string? explicitProductionDir = null,
            bool expectExistingData = false,
            string? previewDefaultDir = null)
        {
            (string canonicalDir, StateDirectorySource source) =
                ResolveStateDirectory(cliStateDir, envStateDir, explicitProductionDir, previewDefaultDir);

            string sourceLabel = GetSourceLabel(source);
            try
            {
                ReparsePointGuard.ValidatePath(canonicalDir);
                foreach (string relativePath in ExpectedStateFiles)
                {
                    ReparsePointGuard.ValidatePath(Path.Combine(canonicalDir, relativePath));
                }
                foreach (string relativePath in OtherStatePaths)
                {
                    ReparsePointGuard.ValidatePath(Path.Combine(canonicalDir, relativePath));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                string refused = $"状态目录校验未通过（来源：{sourceLabel}）：{ex.Message}";
                return new StartupPathCheckResult
                {
                    CanonicalStateDir = canonicalDir,
                    Source = source,
                    MissingExpectedDataWarning = refused,
                    CanProceed = false,
                    DiagnosticSummary = refused
                };
            }

            bool dirExists = Directory.Exists(canonicalDir);
            var missing = new List<string>(ExpectedStateFiles.Count);

            foreach (string relativePath in ExpectedStateFiles)
            {
                string fullPath = Path.Combine(canonicalDir, relativePath);
                if (!File.Exists(fullPath))
                {
                    missing.Add(relativePath);
                }
            }

            bool hasExistingState = missing.Count < ExpectedStateFiles.Count;
            bool canProceed = !expectExistingData || missing.Count == 0;

            string? warning = null;
            if (!canProceed)
            {
                string missingList = string.Join("、", missing);
                string dirStatus = dirExists ? "目录存在但缺少预期数据文件" : "目标目录不存在";
                warning = $"状态目录校验未通过（来源：{sourceLabel}）：规范路径 \"{canonicalDir}\" {dirStatus}，缺失：{missingList}。可能是路径配置不一致或指向了空目录，已拒绝静默创建空状态目录。";
            }

            string summary = BuildDiagnosticSummary(canonicalDir, sourceLabel, dirExists, hasExistingState, missing, canProceed);

            return new StartupPathCheckResult
            {
                CanonicalStateDir = canonicalDir,
                Source = source,
                HasExistingState = hasExistingState,
                MissingExpectedFiles = missing.AsReadOnly(),
                MissingExpectedDataWarning = warning,
                CanProceed = canProceed,
                DiagnosticSummary = summary
            };
        }

        internal static string NormalizeStateDirectory(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                throw new ArgumentException("State directory cannot be empty.", nameof(stateDir));
            }

            string fullPath = Path.GetFullPath(stateDir.Trim());
            return Path.TrimEndingDirectorySeparator(fullPath);
        }

        private static string GetSourceLabel(StateDirectorySource source)
        {
            return source switch
            {
                StateDirectorySource.CliArgument => "命令行参数 (--state-dir)",
                StateDirectorySource.EnvironmentVariable => $"环境变量 ({StateDirEnvironmentVariable})",
                StateDirectorySource.ExplicitProductionDir => "显式生产目录",
                StateDirectorySource.PreviewDefault => "隔离预览默认目录",
                _ => source.ToString()
            };
        }

        private static string BuildDiagnosticSummary(
            string canonicalDir,
            string sourceLabel,
            bool dirExists,
            bool hasExistingState,
            IReadOnlyList<string> missingFiles,
            bool canProceed)
        {
            string existsText = dirExists ? "是" : "否";
            string stateText = hasExistingState ? "已检测到现有状态文件" : "未检测到现有状态文件";
            string missingText = missingFiles.Count == 0 ? "无" : string.Join(", ", missingFiles);
            string proceedText = canProceed ? "允许继续" : "已拦截";
            return $"状态目录={canonicalDir} | 来源={sourceLabel} | 目录存在={existsText} | 现有状态={stateText} | 缺失文件={missingText} | 结论={proceedText}";
        }
    }
}
