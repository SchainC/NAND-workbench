using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features.Nand;
using Workbench.Desktop.Shell;

namespace Workbench.Tests.Desktop
{
    internal sealed class FakeDppmEngine : IDppmEngine
    {
        private readonly Workbench.Core.Dppm.DppmEngine _inner = new Workbench.Core.Dppm.DppmEngine();

        public int ParseDecimalCalls { get; private set; }
        public int ParseConfidenceRatioCalls { get; private set; }
        public int ParseConfidencePercentCalls { get; private set; }
        public int CalculateBatchCalls { get; private set; }
        public int CalculateZeroDefectSampleCalls { get; private set; }
        public int EvaluateRowCalls { get; private set; }
        public int SummarizeCalls { get; private set; }

        public decimal ParseDecimal(object? value, string label)
        {
            ParseDecimalCalls++;
            return _inner.ParseDecimal(value, label);
        }

        public decimal ParseConfidenceRatio(object? value)
        {
            ParseConfidenceRatioCalls++;
            return _inner.ParseConfidenceRatio(value);
        }

        public decimal ParseConfidencePercent(string? percentText)
        {
            ParseConfidencePercentCalls++;
            return _inner.ParseConfidencePercent(percentText);
        }

        public DppmBatchResult CalculateBatch(
            object? total,
            object? defective,
            object? confidenceRatio,
            object? target = null,
            bool oneSidedOnly = false)
        {
            CalculateBatchCalls++;
            return _inner.CalculateBatch(total, defective, confidenceRatio, target, oneSidedOnly);
        }

        public long CalculateZeroDefectSample(object? target, object? confidenceRatio)
        {
            CalculateZeroDefectSampleCalls++;
            return _inner.CalculateZeroDefectSample(target, confidenceRatio);
        }

        public void EvaluateRow(DppmBatchRow row, decimal? confidenceRatio)
        {
            EvaluateRowCalls++;
            _inner.EvaluateRow(row, confidenceRatio);
        }

        public DppmSummaryResult Summarize(IEnumerable<DppmBatchRow> rows, decimal confidenceRatio)
        {
            SummarizeCalls++;
            return _inner.Summarize(rows, confidenceRatio);
        }
    }

    internal sealed class DppmWriteRecord
    {
        public string Path { get; init; } = string.Empty;
        public decimal ConfidenceRatio { get; init; }
        public List<DppmBatchRow> Rows { get; init; } = new List<DppmBatchRow>();
        public DppmSummaryResult? Summary { get; init; }
        public bool Replace { get; init; }
    }

    internal sealed class FakeDppmWorkbookStore : IDppmWorkbookStore
    {
        public Dictionary<string, DppmWorkbookData> Books { get; } = new Dictionary<string, DppmWorkbookData>(StringComparer.OrdinalIgnoreCase);
        public List<DppmWriteRecord> Writes { get; } = new List<DppmWriteRecord>();
        public List<string> ReadPaths { get; } = new List<string>();
        public Exception? ThrowOnRead { get; set; }
        public Exception? ThrowOnWrite { get; set; }
        public Func<string, DppmWorkbookData>? ReadFunc { get; set; }

        public int ReadCalls => ReadPaths.Count;
        public int WriteCalls => Writes.Count;

        public DppmWorkbookData Read(string path)
        {
            ReadPaths.Add(path);
            if (ThrowOnRead != null) throw ThrowOnRead;
            if (ReadFunc != null) return ReadFunc(path);
            if (Books.TryGetValue(path, out DppmWorkbookData? book)) return book;
            throw new FileNotFoundException("Workbook not found.", path);
        }

        public void Write(
            string path,
            decimal confidenceRatio,
            IEnumerable<DppmBatchRow> rows,
            DppmSummaryResult? summary = null,
            bool replace = false)
        {
            if (ThrowOnWrite != null) throw ThrowOnWrite;
            Writes.Add(new DppmWriteRecord
            {
                Path = path,
                ConfidenceRatio = confidenceRatio,
                Rows = rows.Select(r => r.Clone()).ToList(),
                Summary = summary,
                Replace = replace
            });
        }
    }

    internal sealed class FakeDppmFileDialogService : IDppmFileDialogService
    {
        public string? NextOpenPath { get; set; }
        public string? NextSavePath { get; set; }
        public bool ConfirmDiscardResult { get; set; } = true;
        public bool ConfirmClearAllResult { get; set; } = true;
        public int PickOpenCalls { get; private set; }
        public List<(bool IsSaveAs, string CurrentPath)> PickSaveCalls { get; } = new List<(bool, string)>();
        public int ConfirmDiscardCalls { get; private set; }
        public int ConfirmClearAllCalls { get; private set; }

        public string? PickOpenPath()
        {
            PickOpenCalls++;
            return NextOpenPath;
        }

        public string? PickSavePath(bool isSaveAs, string currentPath)
        {
            PickSaveCalls.Add((isSaveAs, currentPath));
            return NextSavePath;
        }

        public bool ConfirmDiscard()
        {
            ConfirmDiscardCalls++;
            return ConfirmDiscardResult;
        }

        public bool ConfirmClearAll()
        {
            ConfirmClearAllCalls++;
            return ConfirmClearAllResult;
        }
    }

    internal sealed class FakeNandPlanParser : INandPlanParser
    {
        public int ParsePlanCalls { get; private set; }
        public Func<string, NandPlanModel>? ParsePlanFunc { get; set; }
        public string DefaultSha256 { get; set; } = "hash1";

        public NandPlanModel ParsePlan(string path, byte[]? bytes = null, string? sha256 = null)
        {
            ParsePlanCalls++;
            if (ParsePlanFunc != null) return ParsePlanFunc(path);
            return new NandPlanModel
            {
                Path = path,
                Name = Path.GetFileName(path),
                Title = Path.GetFileNameWithoutExtension(path),
                Sha256 = sha256 ?? DefaultSha256
            };
        }
    }

    internal sealed class FakeNandSessionParser : INandSessionParser
    {
        public int ReadHeaderCalls { get; private set; }
        public int ReadSessionCalls { get; private set; }
        public int FindPlanCalls { get; private set; }
        public string? PlanPathForSession { get; set; }
        public Func<string, NandSessionHeader>? ReadHeaderFunc { get; set; }
        public Func<NandSessionHeader, string?, string?, string?>? FindPlanFunc { get; set; }

        public NandSessionHeader ReadHeader(string path)
        {
            ReadHeaderCalls++;
            if (ReadHeaderFunc != null) return ReadHeaderFunc(path);
            return new NandSessionHeader
            {
                Path = path,
                Name = Path.GetFileName(path),
                Dir = Path.GetDirectoryName(path) ?? string.Empty,
                Die = "T0",
                Script = "script.json"
            };
        }

        public NandSessionData ReadSession(string path)
        {
            ReadSessionCalls++;
            return new NandSessionData
            {
                Path = path,
                Name = Path.GetFileName(path),
                Dir = Path.GetDirectoryName(path) ?? string.Empty,
                Die = "T0",
                Script = "script.json"
            };
        }

        public string? FindSessionPlanPath(NandSessionHeader header, string? selectedPlanPath, string? planRoot = null)
        {
            FindPlanCalls++;
            if (FindPlanFunc != null) return FindPlanFunc(header, selectedPlanPath, planRoot);
            return PlanPathForSession;
        }
    }

    internal sealed class FakeNandTimingEngine : INandTimingEngine
    {
        public int CalculateTimingCalls { get; private set; }
        public int CalculateChainsCalls { get; private set; }
        public List<IReadOnlyList<NandChainWorkItem>> AllReceivedChains { get; } = new List<IReadOnlyList<NandChainWorkItem>>();
        public IReadOnlyList<NandChainWorkItem>? LastReceivedChains { get; private set; }
        public List<CancellationToken> Tokens { get; } = new List<CancellationToken>();
        public List<NandChainResult>? NextChainResults { get; set; }
        public Func<IReadOnlyList<NandChainWorkItem>, DateTime, CancellationToken, Task<List<NandChainResult>>>? CalculateChainsFunc { get; set; }
        public Func<IReadOnlyList<NandChainWorkItem>, List<NandChainResult>>? SyncChainsFunc { get; set; }

        public NandTimingResult CalculateTiming(
            NandPlanModel plan,
            IReadOnlyList<NandSegmentInput> segments,
            DateTime now,
            IReadOnlyDictionary<string, double>? estimates = null,
            string? flowCode = null,
            double externalWaitMinutes = 0.0,
            string externalWaitLabel = "计划等待")
        {
            CalculateTimingCalls++;
            return new NandTimingResult
            {
                Status = "Done",
                Complete = true,
                Eta = now.AddHours(1),
                Plan = plan.ToSnapshot(),
                ExternalWaitSeconds = externalWaitMinutes * 60.0
            };
        }

        public Task<List<NandChainResult>> CalculateChainsAsync(
            IReadOnlyList<NandChainWorkItem> chains,
            DateTime now,
            CancellationToken cancellationToken = default)
        {
            CalculateChainsCalls++;
            LastReceivedChains = chains;
            AllReceivedChains.Add(chains);
            Tokens.Add(cancellationToken);
            if (CalculateChainsFunc != null) return CalculateChainsFunc(chains, now, cancellationToken);
            if (SyncChainsFunc != null) return Task.FromResult(SyncChainsFunc(chains));
            if (NextChainResults != null) return Task.FromResult(NextChainResults);
            var list = chains.Select(c => new NandChainResult
            {
                ChainId = c.ChainId,
                Timing = new NandTimingResult
                {
                    Status = "Done",
                    Complete = true,
                    Eta = now.AddHours(1),
                    Die = "T0",
                    Plan = new NandPlanSnapshot { Path = "plan.json", Name = "plan.json", Sha256 = "hash1" }
                }
            }).ToList();
            return Task.FromResult(list);
        }

        public string FormatDuration(double? seconds) => NandViewModel.FormatDuration(seconds);
        public string FormatTime(DateTime? time, bool includeSeconds = false) => NandViewModel.FormatTime(time, includeSeconds);
        public string GetFlowCode(string text) => "Generic";
        public string GetFlowName(string flowCode) => "通用脚本";
    }

    internal sealed class PendingFolderScan
    {
        public string FolderPath { get; init; } = string.Empty;
        public List<string> FolderPaths { get; init; } = new List<string>();
        public CancellationToken Token { get; init; }
        public TaskCompletionSource<NandFolderScanResult> Tcs { get; } =
            new TaskCompletionSource<NandFolderScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class FakeNandFolderScanner : INandFolderScanner
    {
        public bool GatedMode { get; set; }
        public List<PendingFolderScan> Pending { get; } = new List<PendingFolderScan>();
        public List<string> ScannedFolders { get; } = new List<string>();
        public List<List<string>> ScannedFolderBatches { get; } = new List<List<string>>();
        public List<CancellationToken> Tokens { get; } = new List<CancellationToken>();
        public NandFolderScanResult? NextResult { get; set; }
        public Func<string, CancellationToken, Task<NandFolderScanResult>>? ScanFolderFunc { get; set; }
        public Func<IReadOnlyList<string>, CancellationToken, Task<NandFolderScanResult>>? ScanFoldersFunc { get; set; }

        public int ScanCalls => ScannedFolders.Count;

        public Task<NandFolderScanResult> ScanFolderAsync(
            string folderPath,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken = default)
        {
            ScannedFolders.Add(folderPath);
            Tokens.Add(cancellationToken);
            if (ScanFolderFunc != null) return ScanFolderFunc(folderPath, cancellationToken);
            if (GatedMode)
            {
                var p = new PendingFolderScan
                {
                    FolderPath = folderPath,
                    FolderPaths = new List<string> { folderPath },
                    Token = cancellationToken
                };
                Pending.Add(p);
                return p.Tcs.Task;
            }
            return Task.FromResult(NextResult ?? new NandFolderScanResult());
        }

        public Task<NandFolderScanResult> ScanFoldersAsync(
            IReadOnlyList<string> folderPaths,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken = default)
        {
            List<string> batch = (folderPaths ?? Array.Empty<string>()).ToList();
            ScannedFolderBatches.Add(batch);
            if (ScanFoldersFunc != null)
            {
                ScannedFolders.AddRange(batch);
                Tokens.Add(cancellationToken);
                return ScanFoldersFunc(batch, cancellationToken);
            }
            if (batch.Count == 1)
            {
                return ScanFolderAsync(batch[0], existingPaths, selectedJsonPath, planRoot, cancellationToken);
            }
            ScannedFolders.AddRange(batch);
            Tokens.Add(cancellationToken);
            if (GatedMode)
            {
                var p = new PendingFolderScan
                {
                    FolderPath = string.Join(";", batch),
                    FolderPaths = batch,
                    Token = cancellationToken
                };
                Pending.Add(p);
                return p.Tcs.Task;
            }
            return Task.FromResult(NextResult ?? new NandFolderScanResult());
        }
    }

    internal sealed class FakeNandDialogService : INandDialogService
    {
        public string[]? NextSessionFiles { get; set; }
        public string? NextSessionFile { get; set; }
        public string? NextFolder { get; set; }
        public string[]? NextSessionFolders { get; set; }
        public string? NextJsonFile { get; set; }
        public NandResumeDialogResult? NextResumeResult { get; set; }
        public NandEtaDialogResult? NextEtaResult { get; set; }
        public bool ConfirmResult { get; set; } = true;

        public int PickSessionFoldersCalls { get; private set; }
        public string? LastPickSessionFoldersInitialDir { get; private set; }
        public int ShowResumeCalls { get; private set; }
        public int ShowEtaCalls { get; private set; }
        public string? LastEtaDefaultTitle { get; private set; }
        public NandTimingResult? LastEtaTiming { get; private set; }
        public List<string> InfoMessages { get; } = new List<string>();
        public List<string> ConfirmMessages { get; } = new List<string>();

        public string[]? PickSessionFiles(string? initialDirectory = null) => NextSessionFiles;
        public string? PickSessionFile(string? initialDirectory = null) => NextSessionFile;
        public string? PickFolder(string? initialDirectory = null) => NextFolder;
        public string[]? PickSessionFolders(Window? owner = null, string? initialDir = null)
        {
            PickSessionFoldersCalls++;
            LastPickSessionFoldersInitialDir = initialDir;
            return NextSessionFolders;
        }
        public string? PickJsonFile(string? initialDirectory = null) => NextJsonFile;

        public NandResumeDialogResult? ShowResume(Window? owner = null, string? selectedPlanPath = null, string? planRoot = null)
        {
            ShowResumeCalls++;
            return NextResumeResult;
        }

        public NandEtaDialogResult? ShowEta(Window? owner, NandTimingResult timing, string defaultTitle)
        {
            ShowEtaCalls++;
            LastEtaTiming = timing;
            LastEtaDefaultTitle = defaultTitle;
            return NextEtaResult;
        }

        public bool Confirm(string message, string title, Window? owner = null)
        {
            ConfirmMessages.Add(message);
            return ConfirmResult;
        }

        public void ShowInfo(string message, string title, Window? owner = null)
        {
            InfoMessages.Add(message);
        }
    }

    internal sealed class FakeRemoteSourceService : IRemoteSourceService
    {
        private readonly Workbench.Core.Sync.RemoteSourceService _inner = new Workbench.Core.Sync.RemoteSourceService();

        public int TestSourceCalls { get; private set; }
        public List<int> TestSourceThreadIds { get; } = new List<int>();
        public List<string> TestedUncRoots { get; } = new List<string>();
        public bool TestSourceOk { get; set; } = true;
        public string TestSourceMessage { get; set; } = "共享可访问";
        public Func<RemoteSessionSource, RemoteProbeResult>? TestSourceFunc { get; set; }

        public int SetCredentialCallsCount { get; private set; }
        public List<(string Target, string User, string Password)> SetCredentialRecords { get; } = new List<(string, string, string)>();
        public List<int> SetCredentialThreadIds { get; } = new List<int>();
        public bool SetCredentialOk { get; set; } = true;
        public string SetCredentialMessage { get; set; } = "OK";
        public Func<string, string, string, RemoteCredentialResult>? SetCredentialFunc { get; set; }

        public List<string> ClearSessionHosts { get; } = new List<string>();
        public List<int> ClearSessionThreadIds { get; } = new List<int>();
        public bool TestTcpPortOk { get; set; } = false;

        public RemoteErrorInfo GetRemoteErrorInfo(Exception exception) => _inner.GetRemoteErrorInfo(exception);
        public bool TestTcpPort(string hostName, int port, int timeoutMs = 500) => TestTcpPortOk;

        public RemoteProbeResult TestSource(RemoteSessionSource source)
        {
            TestSourceCalls++;
            TestSourceThreadIds.Add(Environment.CurrentManagedThreadId);
            TestedUncRoots.Add(source.UncRoot);
            if (TestSourceFunc != null) return TestSourceFunc(source);
            return new RemoteProbeResult { Ok = TestSourceOk, Message = TestSourceMessage, Category = TestSourceOk ? null : "Network", Code = TestSourceOk ? 0 : 53 };
        }

        public RemoteCredentialAction GetCredentialAction(string? user, string? password, bool allowEmptyPassword = false) =>
            _inner.GetCredentialAction(user, password, allowEmptyPassword);

        public string[] GetCmdkeyArguments(string target, string user) => new[] { "/add:" + target, "/user:" + user };

        public RemoteCredentialResult SetCredential(string target, string user, string password = "")
        {
            SetCredentialCallsCount++;
            SetCredentialRecords.Add((target, user, password));
            SetCredentialThreadIds.Add(Environment.CurrentManagedThreadId);
            if (SetCredentialFunc != null) return SetCredentialFunc(target, user, password);
            return new RemoteCredentialResult { Ok = SetCredentialOk, Message = SetCredentialMessage };
        }

        public void ClearSession(string hostName)
        {
            ClearSessionHosts.Add(hostName);
            ClearSessionThreadIds.Add(Environment.CurrentManagedThreadId);
        }

        public string GetRelativePath(string root, string fullPath) => _inner.GetRelativePath(root, fullPath);
        public string GetHostName(string? uncRoot) => _inner.GetHostName(uncRoot);
        public string GetMirrorFolderName(RemoteSessionSource source) => _inner.GetMirrorFolderName(source);
        public void MoveLegacyMirrorFolder(string mirrorRoot, string sourceId, string targetFolder) { }

        public string GetSessionTestComputer(string? path, WorkbenchStateModel state) =>
            _inner.GetSessionTestComputer(path, state);

        public RemoteFileCopyResult CopyFileAtomic(string sourcePath, string destinationPath, byte[]? buffer = null) =>
            new RemoteFileCopyResult { Ok = true };

        public RemoteFileCopyResult CopyFileWithRetry(string sourcePath, string destinationPath, int retries = 2, byte[]? buffer = null) =>
            new RemoteFileCopyResult { Ok = true };

        public RemoteMirrorResult RunMirror(string? root, WorkbenchStateModel state, DateTimeOffset now) =>
            new RemoteMirrorResult { Ok = true, CheckedAt = now.ToString("o") };

        public string BuildRdpFileContent(string hostAddress, string driveLetter) => _inner.BuildRdpFileContent(hostAddress, driveLetter);
        public string GetRdpTargetPath(string logRoot, string hostAddress, string driveLetter = "") => _inner.GetRdpTargetPath(logRoot, hostAddress, driveLetter);
        public string GetRdpRegisterCommand(string scriptPathOnTester, string sourceDirOnTester, string targetUncOnTester, int intervalSeconds = 60, int maxDepth = 3, int recentDays = 14) =>
            _inner.GetRdpRegisterCommand(scriptPathOnTester, sourceDirOnTester, targetUncOnTester, intervalSeconds, maxDepth, recentDays);
        public string GetRdpOnceCommand(string scriptPathOnTester, string sourceDirOnTester, string targetUncOnTester, int maxDepth = 3, int recentDays = 14) =>
            _inner.GetRdpOnceCommand(scriptPathOnTester, sourceDirOnTester, targetUncOnTester, maxDepth, recentDays);
        public string GetFileSignature(string path, bool probeOpenHandle = false) => _inner.GetFileSignature(path, probeOpenHandle);
        public string GetPathKey(string? path) => _inner.GetPathKey(path);
    }

    internal sealed class FakeSessionSyncService : ISessionSyncService
    {
        public int RunSyncRoundCalls { get; private set; }
        public int ApplySyncRoundCalls { get; private set; }
        public int LoadCacheCalls { get; private set; }
        public int SaveCacheCalls { get; private set; }
        public List<long> Generations { get; } = new List<long>();
        public List<CancellationToken> RoundTokens { get; } = new List<CancellationToken>();
        public List<string> StateDirs { get; } = new List<string>();
        public SyncCacheData? NextCache { get; set; }
        public SyncRoundResult? NextRound { get; set; }
        public SyncApplyResult? NextApply { get; set; }
        public SyncApplyResult? LastApplyResult { get; private set; }
        public SyncRoundResult? LastAppliedRound { get; private set; }

        public Func<long, CancellationToken, Task<SyncRoundResult>>? RoundHandler { get; set; }
        public Func<ITaskStateCoordinator, SyncRoundResult, SyncApplyResult>? ApplyHook { get; set; }
        public Func<WorkbenchStateModel, IReadOnlyList<string>, string?, string>? FingerprintFunc { get; set; }

        public string ComputeInputFingerprint(WorkbenchStateModel state, IReadOnlyList<string> roots, string? stateDir = null) =>
            FingerprintFunc != null ? FingerprintFunc(state, roots, stateDir) : $"fp:{string.Join("|", roots)}:{state.Tasks.Count}";

        public SyncCacheData? LoadSyncCache(string dir)
        {
            LoadCacheCalls++;
            return NextCache?.Clone();
        }

        public bool SaveSyncCache(string dir, SyncCacheData? cache, string scope = "")
        {
            SaveCacheCalls++;
            return true;
        }

        public SyncContinuationCheckResult CheckContinuationCandidate(
            TaskModel task,
            NandSessionData session,
            DateTimeOffset now,
            IDictionary<string, NandPlanModel>? planCache = null,
            IDictionary<string, NandSessionData>? parsedSessions = null) =>
            new SyncContinuationCheckResult { Ok = false, Reason = "fake" };

        public Task<SyncRoundResult> RunSyncRoundAsync(
            IReadOnlyList<string> roots,
            string stateDir,
            WorkbenchStateModel stateSnapshot,
            SyncCacheData cacheSnapshot,
            DateTimeOffset now,
            string sourceFingerprint,
            long generation,
            CancellationToken cancellationToken = default)
        {
            RunSyncRoundCalls++;
            Generations.Add(generation);
            RoundTokens.Add(cancellationToken);
            StateDirs.Add(stateDir);
            if (RoundHandler != null) return RoundHandler(generation, cancellationToken);
            return Task.FromResult(NextRound ?? new SyncRoundResult
            {
                Ok = true,
                CheckedAt = now.ToString("o"),
                Generation = generation
            });
        }

        public SyncApplyResult ApplySyncRound(
            ITaskStateCoordinator coordinator,
            SyncRoundResult round,
            IReadOnlyList<string> currentRoots,
            string currentStateDir,
            string currentFingerprint,
            long currentGeneration,
            ref SyncCacheData activeCache,
            ref string? activeCacheScope,
            ref DateTimeOffset lastSyncSaveUtc)
        {
            ApplySyncRoundCalls++;
            LastAppliedRound = round;
            if (round.UpdatedCache != null) activeCache = round.UpdatedCache;
            SyncApplyResult result = ApplyHook != null
                ? ApplyHook(coordinator, round)
                : NextApply ?? new SyncApplyResult();
            LastApplyResult = result;
            return result;
        }
    }
}
