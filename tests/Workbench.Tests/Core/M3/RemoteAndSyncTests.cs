using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Nand;
using Workbench.Core.Sync;
using Workbench.Core.Tasks;
using Xunit;

namespace Workbench.Tests.Core.M3
{
    [Trait("Category", "Core")]
    public sealed class RemoteAndSyncTests : IDisposable
    {
        private readonly string _run;
        private readonly string _fixturesDir;
        private readonly RemoteSourceService _remote = new RemoteSourceService();
        private readonly NandPlanParser _planParser = new NandPlanParser();
        private readonly NandSessionParser _sessionParser = new NandSessionParser();
        private readonly NandTimingEngine _timingEngine;
        private readonly SessionSyncService _sync;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

        public RemoteAndSyncTests()
        {
            _run = Path.Combine(Path.GetTempPath(), "wb-remote-cs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_run);
            _fixturesDir = FindFixturesDir();
            _timingEngine = new NandTimingEngine(_planParser, _sessionParser);
            _sync = new SessionSyncService(_remote, _planParser, _sessionParser, _timingEngine);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_run))
                {
                    Directory.Delete(_run, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup races.
            }
        }

        private static string FindFixturesDir()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "PersonalWorkbench.sln")))
                {
                    return Path.Combine(dir, "tests", "wpf", "fixtures");
                }

                dir = Directory.GetParent(dir)?.FullName;
            }

            throw new DirectoryNotFoundException("Could not locate PersonalWorkbench.sln.");
        }

        private static void WriteUtf8(string path, string text)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }

        private static string ComputeSha256(string path) =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

        private sealed class FakeCoordinator : ITaskStateCoordinator
        {
            public WorkbenchStateModel State { get; } = new WorkbenchStateModel();
            public bool RecoveryRequired => false;
            public bool RecoveredFromBackup => false;
            public string RecoveryNotice => string.Empty;
            public IReadOnlySet<string> SessionCompletedIds { get; } = new HashSet<string>();
            public DateTime? NextDueBoundaryUtc => null;
            public string NandOverdueSignature => string.Empty;
            public int SaveCalls { get; private set; }
            public Exception? ThrowOnSave { get; set; }

            public StateLoadResult Load() => new StateLoadResult { State = State };
            public void Save()
            {
                SaveCalls++;
                if (ThrowOnSave != null) throw ThrowOnSave;
            }

            public TaskModel CreateTask(string title, DateTimeOffset? due = null, string kind = TaskKind.Manual, string notes = "", TaskBindingModel? binding = null, TaskBakeModel? bake = null, bool autoSync = false, DateTimeOffset? now = null, string status = TaskStatusNames.NotStarted, int priority = 0, IEnumerable<string>? tags = null) => throw new NotSupportedException();
            public TaskModel AddTask(TaskModel task, DateTimeOffset? now = null) { State.Tasks.Add(task); return task; }
            public TaskModel UpdateTask(TaskModel task, DateTimeOffset? now = null) => throw new NotSupportedException();
            public bool SetTaskStatus(string taskId, string status, DateTimeOffset? now = null) => throw new NotSupportedException();
            public int ArchiveTasks(IEnumerable<string> taskIds, bool archived, DateTimeOffset? now = null) => throw new NotSupportedException();
            public int DeleteTasks(IEnumerable<string> taskIds) => throw new NotSupportedException();
            public TaskViewsSnapshot ComputeViews(DateTimeOffset now) => throw new NotSupportedException();
            public List<TaskModel> QueryTasks(TaskFilterQuery query, DateTimeOffset now) => throw new NotSupportedException();
            public List<TaskRowItem> BuildOverviewTestRows(TaskSortMode sortMode, DateTimeOffset now) => throw new NotSupportedException();
            public List<TaskRowItem> BuildOverviewPersonalRows(TaskSortMode sortMode, DateTimeOffset now) => throw new NotSupportedException();
            public List<TaskRowItem> BuildTodoRows(TaskFilterQuery query, DateTimeOffset now) => throw new NotSupportedException();
            public List<string> GetAllTags(bool includeArchived = false) => new List<string>();
            public List<TaskModel> GetDueReminders(DateTimeOffset now) => new List<TaskModel>();
            public void RegisterShownReminders(IEnumerable<TaskModel> tasks, DateTimeOffset now) { }
            public TaskTickResult EvaluateTimeTick(DateTimeOffset now) => throw new NotSupportedException();
            public List<string> NormalizeLogRoots(IEnumerable<string>? roots) => new List<string>();
            public List<string> ParseTags(string? text) => new List<string>();
            public string FormatStars(int priority) => "—";
            public DateTimeOffset GetQuickDue(string preset, DateTime localDay) => throw new NotSupportedException();

            public string? RegisterNandCompletion(string taskId, string status, string lastEventTime, DateTimeOffset? now = null)
            {
                if (string.IsNullOrEmpty(taskId) || string.IsNullOrEmpty(lastEventTime)) return null;
                if (string.Equals(status, TaskStatusNames.Done, StringComparison.Ordinal))
                {
                    TaskModel? task = State.Tasks.Find(t => t.Id == taskId);
                    if (task != null && !task.Done)
                    {
                        task.Binding ??= new TaskBindingModel();
                        task.Binding.CompletionDetectedAt = lastEventTime;
                    }
                }

                string key = taskId + "|nand-done|" + lastEventTime;
                if (State.Shown.ContainsKey(key)) return null;
                State.Shown[key] = (now ?? DateTimeOffset.Now).ToString("o");
                return key;
            }
        }

        [Fact]
        public void RemoteMirror_HandlesActiveAppendIncrementalSkipUnreachableAndLockedTarget()
        {
            string sourceA = Path.Combine(_run, "sourceA", "Lot1");
            string sourceB = Path.Combine(_run, "sourceB", "Lot2");
            string mirrorRoot = Path.Combine(_run, "mirror");
            Directory.CreateDirectory(sourceA);
            Directory.CreateDirectory(sourceB);

            string fixtureSession = Path.Combine(_fixturesDir, "session100000.dat");
            string fixtureJson = Path.Combine(_fixturesDir, "QA PE Single.json");
            File.Copy(fixtureSession, Path.Combine(sourceA, "session100000.dat"), overwrite: true);
            File.Copy(fixtureJson, Path.Combine(sourceA, "QA PE Single.json"), overwrite: true);
            File.Copy(fixtureSession, Path.Combine(sourceB, "session100000.dat"), overwrite: true);

            var state = new WorkbenchStateModel();
            state.Settings.LogRoot = mirrorRoot;
            RemoteSessionSource.WriteToSettings(state.Settings, new[]
            {
                new RemoteSessionSource { Id = "src_a", Name = "A", UncRoot = Path.Combine(_run, "sourceA"), Enabled = true, SameDirJson = true },
                new RemoteSessionSource { Id = "src_b", Name = "B", UncRoot = Path.Combine(_run, "sourceB"), Enabled = true, SameDirJson = false }
            });

            DateTimeOffset now = DateTimeOffset.Now;
            string activePath = Path.Combine(sourceA, "session100000.dat");
            string mirrorA = Path.Combine(mirrorRoot, "_wb_remote", "src_a", "Lot1", "session100000.dat");
            using (var writer = new FileStream(activePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                byte[] extra = Encoding.UTF8.GetBytes("<active-write>");
                writer.Write(extra, 0, extra.Length);
                writer.Flush();

                RemoteMirrorResult first = _remote.RunMirror(mirrorRoot, state, now);
                Assert.True(first.Ok);
                Assert.Equal(2, first.SourceResults[0].Copied);
                Assert.True(File.Exists(mirrorA));

                writer.Write(extra, 0, extra.Length);
                writer.Flush();
                RemoteMirrorResult second = _remote.RunMirror(mirrorRoot, state, now);
                Assert.Equal(1, second.SourceResults[0].Copied);
                Assert.Equal(1, second.SourceResults[0].Skipped);
                Assert.Equal(0, second.SourceResults[1].Copied);
                Assert.Equal(1, second.SourceResults[1].Skipped);

                RemoteMirrorResult third = _remote.RunMirror(mirrorRoot, state, now);
                Assert.Equal(0, third.SourceResults[0].Copied);
            }

            Assert.True(File.Exists(Path.Combine(mirrorRoot, "_wb_remote", "src_b", "Lot2", "session100000.dat")));
            Assert.True(File.Exists(Path.Combine(mirrorRoot, "_wb_remote", "src_a", "Lot1", "QA PE Single.json")));

            // Unreachable source preserves existing mirror.
            string oldHash = ComputeSha256(mirrorA);
            var modifiedSources = RemoteSessionSource.ReadFromSettings(state.Settings);
            modifiedSources[0].UncRoot = Path.Combine(_run, "missing-share");
            RemoteSessionSource.WriteToSettings(state.Settings, modifiedSources);
            RemoteMirrorResult failedSource = _remote.RunMirror(mirrorRoot, state, now);
            Assert.False(failedSource.Ok);
            Assert.Equal(oldHash, ComputeSha256(mirrorA));

            // Locked target fails without corrupting old target content.
            string lockedTarget = Path.Combine(_run, "locked-target.dat");
            WriteUtf8(lockedTarget, "old-content");
            using (new FileStream(lockedTarget, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => _remote.CopyFileWithRetry(fixtureSession, lockedTarget, retries: 0));
            }
            Assert.Equal("old-content", File.ReadAllText(lockedTarget, Encoding.UTF8));

            // Invalid relative path rejected.
            Assert.Throws<InvalidOperationException>(() => _remote.GetRelativePath(sourceA, Path.Combine(_run, "outside", "session1.dat")));

            // Delete-share compatibility while reading session/header.
            using (new FileStream(fixtureSession, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Assert.NotNull(_sessionParser.ReadSession(fixtureSession));
                Assert.NotNull(_sessionParser.ReadHeader(fixtureSession));
            }
        }

        [Fact]
        public void RemoteHelpers_ClassifyPortsCredentialsRdpPathsComputersAndMissingDrives()
        {
            // Real loopback TCP probe.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                Assert.True(_remote.TestTcpPort("127.0.0.1", port, 500));
            }
            finally
            {
                listener.Stop();
            }
            Assert.False(_remote.TestTcpPort("127.0.0.1", port, 500));

            // Injected prober classifications.
            var allDown = new RemoteSourceService((_, _, _) => false, null);
            RemoteProbeResult netFail = allDown.TestSource(new RemoteSessionSource { UncRoot = @"\\nonexistent-wb-host.invalid\share" });
            Assert.False(netFail.Ok);
            Assert.Equal("Network", netFail.Category);
            Assert.Equal(53, netFail.Code);

            var rdpOnly = new RemoteSourceService((_, p, _) => p == 3389, null);
            RemoteProbeResult fwFail = rdpOnly.TestSource(new RemoteSessionSource { UncRoot = @"\\nonexistent-wb-host.invalid\share" });
            Assert.False(fwFail.Ok);
            Assert.Equal("Firewall445", fwFail.Category);
            Assert.Equal(53, fwFail.Code);

            // Credential action and injected command runner.
            Assert.Equal(RemoteCredentialAction.Write, _remote.GetCredentialAction("tester", "secret"));
            Assert.Equal(RemoteCredentialAction.ReuseSaved, _remote.GetCredentialAction("tester", ""));
            Assert.Equal(RemoteCredentialAction.Write, _remote.GetCredentialAction("tester", "", allowEmptyPassword: true));
            Assert.Equal(RemoteCredentialAction.CurrentIdentity, _remote.GetCredentialAction("", "ignored"));
            Assert.Equal("/add:10.0.0.10 /user:wbuser /pass:", string.Join(" ", _remote.GetCmdkeyArguments("10.0.0.10", "wbuser")));

            string? capturedExe = null;
            IReadOnlyList<string>? capturedArgs = null;
            string? capturedStdin = null;
            var cmdService = new RemoteSourceService(null, (exe, args, stdin) =>
            {
                capturedExe = exe;
                capturedArgs = args;
                capturedStdin = stdin;
                return (0, "OK");
            });
            RemoteCredentialResult credResult = cmdService.SetCredential("10.0.0.10", "wbuser", "pw");
            Assert.True(credResult.Ok);
            Assert.Equal("cmdkey.exe", capturedExe);
            Assert.Equal(new[] { "/add:10.0.0.10", "/user:wbuser", "/pass:" }, capturedArgs);
            Assert.Equal("pw", capturedStdin);
            Assert.False(cmdService.SetCredential("", "wbuser").Ok);

            // RDP helpers.
            string rdpContent = _remote.BuildRdpFileContent("10.0.0.10", "d:");
            Assert.Contains("full address:s:10.0.0.10", rdpContent);
            Assert.Contains("drivestoredirect:s:D:", rdpContent);
            Assert.Contains("redirectclipboard:i:1", rdpContent);

            string rdpTarget = _remote.GetRdpTargetPath(@"D:\个人工作台\session\", "10.0.0.10");
            Assert.Equal(@"\\tsclient\D\个人工作台\session\_wb_rdp\10.0.0.10", rdpTarget);

            string regCmd = _remote.GetRdpRegisterCommand(@"C:\Tools\sync-to-rdp.ps1", @"D:\TestLogs\Log", rdpTarget);
            Assert.Contains("Register-ScheduledTask", regCmd);
            Assert.Contains("-MaxDepth 3", regCmd);
            Assert.Contains("-RecentDays 14", regCmd);

            string onceCmd = _remote.GetRdpOnceCommand(@"C:\Tools\sync-to-rdp.ps1", @"D:\TestLogs\Log", rdpTarget);
            Assert.Contains("-RunOnce", onceCmd);
            Assert.DoesNotContain("Register-ScheduledTask", onceCmd);

            // Mirror folder naming & legacy migration.
            Assert.Equal("10.0.0.40", _remote.GetMirrorFolderName(new RemoteSessionSource { Id = "src_ip2", UncRoot = @"\\10.0.0.40\Logs" }));
            Assert.Equal("src_local", _remote.GetMirrorFolderName(new RemoteSessionSource { Id = "src_local", UncRoot = @"D:\local\logs" }));
            string legacyRoot = Path.Combine(_run, "legacy-mirror", "_wb_remote");
            WriteUtf8(Path.Combine(legacyRoot, "src_old", "Lot", "session1.dat"), "legacy");
            _remote.MoveLegacyMirrorFolder(legacyRoot, "src_old", "10.0.0.40");
            Assert.True(File.Exists(Path.Combine(legacyRoot, "10.0.0.40", "Lot", "session1.dat")));
            Assert.False(Directory.Exists(Path.Combine(legacyRoot, "src_old")));

            // Computer labeling & missing drive resilience.
            string mirrorRoot = Path.Combine(_run, "mirror-labels");
            var state = new WorkbenchStateModel();
            string missingDriveRoot = @"Q:\";
            foreach (string letter in new[] { "B", "M", "Q", "R", "Z" })
            {
                if (!Directory.Exists(letter + @":\"))
                {
                    missingDriveRoot = letter + @":\";
                    break;
                }
            }

            state.Settings.LogRoots = new List<string> { missingDriveRoot, mirrorRoot };
            RemoteSessionSource.WriteToSettings(state.Settings, new[]
            {
                new RemoteSessionSource { Id = "src_ip", Name = "SMB机", UncRoot = @"\\10.0.0.10\Logs", Enabled = true }
            });
            Assert.Equal("本机", _remote.GetSessionTestComputer(Path.Combine(_run, "local", "session1.dat"), state));
            Assert.Equal("10.0.0.10", _remote.GetSessionTestComputer(Path.Combine(mirrorRoot, "_wb_remote", "src_ip", "Lot", "session1.dat"), state));
            Assert.Equal("10.0.0.20", _remote.GetSessionTestComputer(Path.Combine(mirrorRoot, "_wb_rdp", "10.0.0.20", "session1.dat"), state));
            Assert.Equal("10.0.0.30", _remote.GetSessionTestComputer(@"\\10.0.0.30\Logs\session1.dat", state));
            Assert.Equal("10.0.0.50", _remote.GetSessionTestComputer(Path.Combine(mirrorRoot, "_wb_remote", "10.0.0.50", "Log", "session1.dat"), state));

            var missingMirrorState = new WorkbenchStateModel();
            missingMirrorState.Settings.LogRoots = new List<string> { missingDriveRoot };
            RemoteSessionSource.WriteToSettings(missingMirrorState.Settings, new[]
            {
                new RemoteSessionSource { Id = "src_x", Name = "x", UncRoot = Path.Combine(_run, "missing-share"), Enabled = true, SameDirJson = true }
            });
            RemoteMirrorResult missingMirrorRes = _remote.RunMirror(missingDriveRoot, missingMirrorState, DateTimeOffset.Now);
            Assert.False(missingMirrorRes.Ok);
            Assert.DoesNotContain("驱动器", (missingMirrorRes.SourceResults[0].Message ?? string.Empty) + string.Join(" ", missingMirrorRes.Notes));
        }

        [Fact]
        public async Task PathKey_NormalizesShortPathsAndOpenHandleProbeDetectsLiveAppend()
        {
            string longDir = Path.Combine(_run, "LongSyncFolderName", "Sub_Dir_Name");
            Directory.CreateDirectory(longDir);
            string syncSession = Path.Combine(longDir, "session100000.dat");
            string syncPlan = Path.Combine(longDir, "QA PE Single.json");
            File.Copy(Path.Combine(_fixturesDir, "session100000.dat"), syncSession, overwrite: true);
            File.Copy(Path.Combine(_fixturesDir, "QA PE Single.json"), syncPlan, overwrite: true);

            string canonical = _remote.GetPathKey(syncSession);
            string variant = _remote.GetPathKey(Path.Combine(longDir, "..", "Sub_Dir_Name", "SESSION100000.DAT"));
            Assert.Equal(canonical, variant);

            var sb = new StringBuilder(512);
            uint shortLen = GetShortPathNameW(syncSession, sb, (uint)sb.Capacity);
            string shortPath = shortLen > 0 ? sb.ToString() : syncSession;
            Assert.Equal(canonical, _remote.GetPathKey(shortPath));

            // PlanRoot priority over session dir.
            string planRoot = Path.Combine(_run, "planRoot");
            string planRootFile = Path.Combine(planRoot, "QA PE Single.json");
            WriteUtf8(planRootFile, @"{""source"":""planRoot""}");
            var hdr = new NandSessionHeader { Script = @"D:\remote\QA PE Single.json", Dir = longDir };
            Assert.Equal(planRootFile, _sessionParser.FindSessionPlanPath(hdr, string.Empty, planRoot));
            File.Delete(planRootFile);
            Assert.Equal(syncPlan, _sessionParser.FindSessionPlanPath(hdr, string.Empty, planRoot));

            // Open-handle probe detects appended bytes even with frozen mtime.
            File.SetLastWriteTimeUtc(syncSession, DateTime.UtcNow.AddMinutes(-30));
            long lenBefore = new FileInfo(syncSession).Length;
            using (var writer = new FileStream(syncSession, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                writer.Seek(0, SeekOrigin.End);
                byte[] extra = Encoding.UTF8.GetBytes("\r\n<live-append>");
                writer.Write(extra, 0, extra.Length);
                writer.Flush();

                string sig = _remote.GetFileSignature(syncSession, probeOpenHandle: true);
                Assert.StartsWith((lenBefore + extra.Length).ToString() + "|", sig);
            }

            // Sync matches 8.3 short-path bound session without duplicating as candidate.
            var state = new WorkbenchStateModel();
            var binding = new NandBindingData
            {
                Die = "85",
                Script = syncPlan,
                PlanPath = syncPlan,
                PlanHash = ComputeSha256(syncPlan),
                LastEventTime = "2026-01-01T00:00:00",
                Segments = new List<NandBindingSegment> { new NandBindingSegment { SessionPath = shortPath, Relation = "Continue" } }
            }.ToModel();
            var task = new TaskModel { Id = "short-task", Title = "PathKey", Kind = TaskKind.NandEta, AutoSync = true, Binding = binding };
            state.Tasks.Add(task);

            SyncRoundResult round = await _sync.RunSyncRoundAsync(
                new[] { longDir },
                _run,
                state,
                new SyncCacheData(),
                DateTimeOffset.Parse("2026-12-03T09:00:00+08:00"),
                "fp",
                1);
            Assert.True(round.Ok);
            Assert.Contains(task.Id, round.Updated);
            Assert.Empty(round.Candidates);
        }

        [Fact]
        public async Task SessionSync_HandlesProvisionalMergeUpgradeLegacyClearAndStrictRejections()
        {
            string provisionalRoot = Path.Combine(_run, "provisional");
            string rejectDir = Path.Combine(_run, "reject");
            Directory.CreateDirectory(provisionalRoot);
            Directory.CreateDirectory(rejectDir);

            string planPath = Path.Combine(provisionalRoot, "Provisional.json");
            string initSessionPath = Path.Combine(provisionalRoot, "session300000.dat");
            string nextSessionPath = Path.Combine(provisionalRoot, "session300001.dat");
            const string planJson = @"{
  ""parameter_"": { ""TaskID"": ""Provisional ETA"" },
  ""root"": {
    ""program_01"": { ""folder"": ""program"", ""specifiedblock"": [""100""], ""duplication"": 150, ""delay(ms)"": 0, ""Loginterval"": 10 },
    ""pagerd_0001"": { ""folder"": ""pagerd1"" },
    ""pagerd_0002"": { ""folder"": ""pagerd2"" },
    ""delay_0001"": { ""folder"": ""delay1"", ""interval(s)"": 60 }
  }
}";
            WriteUtf8(planPath, planJson);
            WriteUtf8(initSessionPath, $"<Script> {planPath}\r\n<Die> 85\r\n[20261203-100000]program_01 <block> 100 <cycle> 0\r\n[20261203-101020]program_01 <block> 100 <cycle> 100\r\n");
            WriteUtf8(nextSessionPath, $"<Script> {planPath}\r\n<Die> 85\r\n[20261203-102000]pagerd_0001 <progress> 50\r\n[20261203-102100]pagerd_0002 <progress> 50\r\n");

            NandPlanModel plan = _planParser.ParsePlan(planPath);
            NandTimingResult partial = _timingEngine.CalculateTiming(
                plan,
                new[] { new NandSegmentInput { Session = _sessionParser.ReadSession(initSessionPath), Relation = "NewSegment", Plan = plan } },
                new DateTime(2026, 12, 3, 11, 0, 0));
            Assert.Equal("Partial", partial.Status);
            Assert.False(partial.Complete);
            Assert.Null(partial.Eta);
            Assert.NotNull(partial.ProvisionalEta);
            Assert.Equal(2, partial.Unknown.Count);

            var state = new WorkbenchStateModel();
            var binding = new NandBindingData
            {
                Die = "85",
                Script = planPath,
                PlanPath = planPath,
                PlanHash = plan.Sha256,
                LastEventTime = partial.LastEventTime!.Value.ToString("o"),
                EtaKind = "provisional",
                UnknownStages = new List<string>(partial.Unknown),
                KnownSeconds = partial.KnownSeconds,
                ExternalWaitSeconds = 0.0,
                Pending = "incomplete",
                Segments = new List<NandBindingSegment> { new NandBindingSegment { SessionPath = initSessionPath, Relation = "NewSegment", Json = planPath } }
            }.ToModel();
            var task = new TaskModel { Id = "prov-1", Title = "临时 ETA", Kind = TaskKind.NandEta, AutoSync = true, Binding = binding };
            state.Tasks.Add(task);

            DateTimeOffset now = DateTimeOffset.Parse("2026-12-03T11:00:00+08:00");

            // Strict rejections.
            string otherPlanPath = Path.Combine(rejectDir, "Provisional.json");
            WriteUtf8(otherPlanPath, planJson.Replace("Provisional ETA", "Provisional ETA Other"));
            (string Name, string Body, string Reason)[] rejects =
            {
                ("session500101.dat", $"<Script> {planPath}\r\n<Die> 86\r\n[20261203-103000]pagerd_0001 <progress> 50\r\n", "Die 不一致"),
                ("session500102.dat", $"<Script> {Path.Combine(rejectDir, "Other.json")}\r\n<Die> 85\r\n[20261203-103000]pagerd_0001 <progress> 50\r\n", "测试脚本不一致"),
                ("session500103.dat", $"<Script> {otherPlanPath}\r\n<Die> 85\r\n[20261203-103000]pagerd_0001 <progress> 50\r\n", "候选测试 JSON 与原计划不一致"),
                ("session500104.dat", $"<Script> {planPath}\r\n<Die> 85\r\n[20261203-090000]pagerd_0001 <progress> 50\r\n", "早于现有链尾"),
                ("session500105.dat", $"<Script> {planPath}\r\n<Die> 85\r\n", "没有有效首末事件时间"),
                ("session500106.dat", $"<Script> {planPath}\r\n<Die> 85\r\n[20261203-103000]unknown_step <progress> 50\r\n", "尚未命中任何计划步骤")
            };
            foreach (var r in rejects)
            {
                string rp = Path.Combine(rejectDir, r.Name);
                WriteUtf8(rp, r.Body);
                SyncContinuationCheckResult chk = _sync.CheckContinuationCandidate(task, _sessionParser.ReadSession(rp), now);
                Assert.False(chk.Ok);
                Assert.Contains(r.Reason, chk.Reason);
            }

            // Auto-merge provisional continuation.
            SyncRoundResult mergedRound = await _sync.RunSyncRoundAsync(new[] { provisionalRoot }, _run, state, new SyncCacheData(), now, "fp1", 1);
            Assert.Single(mergedRound.AutoMerged);
            Assert.Contains(task.Id, mergedRound.Updated);
            Assert.Equal(2, mergedRound.Pending[task.Id].Segments!.Count);
            Assert.Equal("provisional", mergedRound.TaskUpdates[task.Id].EtaKind);
            Assert.Null(mergedRound.TaskUpdates[task.Id].Due);

            // Apply merged update via coordinator and verify upgrade to final once delay completes.
            var coord = new FakeCoordinator();
            coord.State.Tasks.Add(task);
            SyncCacheData activeCache = new SyncCacheData();
            string? cacheScope = "test";
            DateTimeOffset lastSave = DateTimeOffset.MinValue;
            SyncApplyResult apply1 = _sync.ApplySyncRound(coord, mergedRound, new[] { provisionalRoot }, _run, "fp1", 1, ref activeCache, ref cacheScope, ref lastSave);
            Assert.False(apply1.IgnoredStale);
            Assert.False(apply1.SaveFailed);
            Assert.Equal(1, apply1.UpdatedTaskCount);
            Assert.False(apply1.TaskStateChanged);
            Assert.Equal(2, NandBindingData.FromModel(task.Binding).Segments.Count);

            File.AppendAllText(nextSessionPath, "[20261203-102200]delay_0001 <state> done\r\n", new UTF8Encoding(false));
            string fp2 = _sync.ComputeInputFingerprint(coord.State, new[] { provisionalRoot }, _run);
            SyncRoundResult finalRound = await _sync.RunSyncRoundAsync(new[] { provisionalRoot }, _run, coord.State, activeCache, now.AddMinutes(5), fp2, 2);
            Assert.Contains(task.Id, finalRound.Updated);
            Assert.Equal("final", finalRound.TaskUpdates[task.Id].EtaKind);
            Assert.False(string.IsNullOrWhiteSpace(finalRound.TaskUpdates[task.Id].Due));

            SyncApplyResult apply2 = _sync.ApplySyncRound(coord, finalRound, new[] { provisionalRoot }, _run, fp2, 2, ref activeCache, ref cacheScope, ref lastSave);
            Assert.False(apply2.IgnoredStale);
            Assert.False(apply2.SaveFailed);
            Assert.True(apply2.TaskStateChanged);
            Assert.Equal("final", task.Binding.EtaKind);

            // Legacy provisional due clearing via ApplySyncRound.
            var legacyCoord = new FakeCoordinator();
            var legacyTask = new TaskModel
            {
                Id = "legacy-prov",
                Title = "旧临时",
                Kind = TaskKind.NandEta,
                Due = "2026-12-03T12:00:00+08:00",
                AutoSync = false,
                Binding = new NandBindingData { EtaKind = "provisional" }.ToModel()
            };
            legacyCoord.State.Tasks.Add(legacyTask);
            var clearRound = new SyncRoundResult
            {
                Ok = true,
                CheckedAt = now.ToString("o"),
                Roots = new List<string> { provisionalRoot },
                StateDir = _run,
                SourceFingerprint = "fp-clear",
                Generation = 3,
                TaskUpdates = new Dictionary<string, SyncTaskUpdate>
                {
                    ["legacy-prov"] = new SyncTaskUpdate { Due = null, EtaKind = "provisional", TimingVersion = 3 }
                }
            };
            SyncApplyResult clearRes = _sync.ApplySyncRound(legacyCoord, clearRound, new[] { provisionalRoot }, _run, "fp-clear", 3, ref activeCache, ref cacheScope, ref lastSave);
            Assert.False(clearRes.SaveFailed);
            Assert.Null(legacyTask.Due);
            Assert.Equal(1, clearRes.UpdatedTaskCount);

            // fillDue exception for !AutoSync task with empty Due.
            var fillCoord = new FakeCoordinator();
            var fillTask = new TaskModel
            {
                Id = "fill-task",
                Title = "补齐截止",
                Kind = TaskKind.NandEta,
                Due = null,
                AutoSync = false,
                Binding = new NandBindingData { EtaKind = "provisional" }.ToModel()
            };
            fillCoord.State.Tasks.Add(fillTask);
            var fillRound = new SyncRoundResult
            {
                Ok = true,
                CheckedAt = now.ToString("o"),
                Roots = new List<string> { provisionalRoot },
                StateDir = _run,
                SourceFingerprint = "fp-fill",
                Generation = 4,
                TaskUpdates = new Dictionary<string, SyncTaskUpdate>
                {
                    ["fill-task"] = new SyncTaskUpdate { Due = "2026-12-04T12:00:00+08:00", Eta = "2026-12-04T12:00:00+08:00", EtaKind = "final", TimingVersion = 3 }
                }
            };
            SyncApplyResult fillRes = _sync.ApplySyncRound(fillCoord, fillRound, new[] { provisionalRoot }, _run, "fp-fill", 4, ref activeCache, ref cacheScope, ref lastSave);
            Assert.Equal("2026-12-04T12:00:00+08:00", fillTask.Due);
            Assert.Equal(1, fillRes.UpdatedTaskCount);
        }

        [Fact]
        public void ApplySyncRound_RollsBackInPlaceOnSaveFailureAndDiscardsStaleGenerations()
        {
            string cacheDir = Path.Combine(_run, "rollback-cache");
            Directory.CreateDirectory(cacheDir);
            var oldCache = new SyncCacheData
            {
                Version = 3,
                RootsDomain = "[]",
                BindingDomain = "old-domain",
                Analyzed = new Dictionary<string, string> { ["k1"] = "old-sig" }
            };
            Assert.True(_sync.SaveSyncCache(cacheDir, oldCache, "scope-a"));

            var coord = new FakeCoordinator();
            TaskBindingModel bindingRef = new NandBindingData
            {
                Die = "85",
                PlanHash = "abc",
                EtaKind = "final",
                Eta = "2026-12-03T10:00:00+08:00",
                Pending = "incomplete",
                Segments = new List<NandBindingSegment> { new NandBindingSegment { SessionPath = @"C:\a.dat", Relation = "NewSegment" } }
            }.ToModel();
            var taskRef = new TaskModel
            {
                Id = "rb-task",
                Title = "回滚验证",
                Kind = TaskKind.NandEta,
                Due = "2026-12-03T10:00:00+08:00",
                AutoSync = true,
                Binding = bindingRef
            };
            coord.State.Tasks.Add(taskRef);
            coord.State.Shown["existing"] = "2026-12-01T00:00:00+08:00";

            var newCache = new SyncCacheData
            {
                Version = 3,
                RootsDomain = "[]",
                BindingDomain = "new-domain",
                Analyzed = new Dictionary<string, string> { ["k1"] = "new-sig" }
            };

            var round = new SyncRoundResult
            {
                Ok = true,
                CheckedAt = "2026-12-03T12:00:00+08:00",
                Roots = new List<string> { cacheDir },
                StateDir = cacheDir,
                SourceFingerprint = "fp-cur",
                Generation = 10,
                UpdatedCache = newCache,
                TaskUpdates = new Dictionary<string, SyncTaskUpdate>
                {
                    ["rb-task"] = new SyncTaskUpdate
                    {
                        Due = "2026-12-03T14:00:00+08:00",
                        Eta = "2026-12-03T14:00:00+08:00",
                        EtaKind = "final",
                        LastEventTime = "2026-12-03T11:55:00+08:00",
                        TimingVersion = 3
                    }
                },
                Pending = new Dictionary<string, SyncPendingUpdate>
                {
                    ["rb-task"] = new SyncPendingUpdate { Pending = null, PendingConflict = false }
                },
                Completed = new List<SyncCompletedEvent>
                {
                    new SyncCompletedEvent { TaskId = "rb-task", Title = "回滚验证", Status = "Done", LastEventTime = "2026-12-03T11:55:00+08:00" }
                }
            };

            SyncCacheData activeCache = oldCache;
            string? scope = "scope-a";
            DateTimeOffset lastSave = DateTimeOffset.MinValue;

            // Stale generation is ignored completely.
            SyncApplyResult stale = _sync.ApplySyncRound(coord, round, new[] { cacheDir }, cacheDir, "fp-cur", 11, ref activeCache, ref scope, ref lastSave);
            Assert.True(stale.IgnoredStale);
            Assert.Equal("2026-12-03T10:00:00+08:00", taskRef.Due);
            Assert.Equal(0, coord.SaveCalls);

            // Save failure restores exact object references, does not advance cache, and emits zero notifications.
            coord.ThrowOnSave = new IOException("disk full");
            SyncApplyResult failed = _sync.ApplySyncRound(coord, round, new[] { cacheDir }, cacheDir, "fp-cur", 10, ref activeCache, ref scope, ref lastSave);
            Assert.True(failed.SaveFailed);
            Assert.Empty(failed.CompletionNotifications);
            Assert.Same(taskRef, coord.State.Tasks[0]);
            Assert.Same(bindingRef, coord.State.Tasks[0].Binding);
            Assert.Equal("2026-12-03T10:00:00+08:00", taskRef.Due);
            Assert.Equal("incomplete", NandBindingData.FromModel(taskRef.Binding).Pending);
            Assert.Null(taskRef.Binding.CompletionDetectedAt);
            Assert.Single(coord.State.Shown);
            Assert.Same(oldCache, activeCache);
            Assert.Equal("old-sig", _sync.LoadSyncCache(cacheDir)!.Analyzed["k1"]);

            // Once save succeeds, state updates, cache advances, and completion notification is emitted.
            coord.ThrowOnSave = null;
            SyncApplyResult ok = _sync.ApplySyncRound(coord, round, new[] { cacheDir }, cacheDir, "fp-cur", 10, ref activeCache, ref scope, ref lastSave);
            Assert.False(ok.SaveFailed);
            Assert.True(ok.TaskStateChanged);
            Assert.Equal("2026-12-03T14:00:00+08:00", taskRef.Due);
            Assert.Single(ok.CompletionNotifications);
            Assert.Equal("测试已完成", ok.CompletionNotifications[0].Title);
            Assert.Same(newCache, activeCache);
            Assert.Equal("new-sig", _sync.LoadSyncCache(cacheDir)!.Analyzed["k1"]);
        }

        [Fact]
        public void SyncCache_RejectsOldVersionAndRoundtripsVersion3()
        {
            string dir = Path.Combine(_run, "cache-v");
            Directory.CreateDirectory(dir);
            WriteUtf8(Path.Combine(dir, "sync-cache.json"), @"{""version"":1,""analyzed"":{""old"":""sig""},""headers"":{}}");
            Assert.Null(_sync.LoadSyncCache(dir));

            var cache = new SyncCacheData
            {
                Version = 3,
                RootsDomain = "[]",
                BindingDomain = "{}",
                Analyzed = new Dictionary<string, string> { ["current"] = "sig" },
                Headers = new Dictionary<string, SyncHeaderCacheEntry>
                {
                    ["h1"] = new SyncHeaderCacheEntry
                    {
                        Signature = "10|20",
                        Die = "85",
                        Leaf = "plan.json",
                        FirstEventTime = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Local)
                    }
                }
            };
            Assert.True(_sync.SaveSyncCache(dir, cache, "s"));
            SyncCacheData? loaded = _sync.LoadSyncCache(dir);
            Assert.NotNull(loaded);
            Assert.Equal(3, loaded!.Version);
            Assert.Equal("sig", loaded.Analyzed["current"]);
            Assert.Equal("85", loaded.Headers["h1"].Die);
        }
    }
}
