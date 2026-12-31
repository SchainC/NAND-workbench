using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Nand;
using Workbench.Core.Sync;
using Workbench.Core.Tasks;
using Xunit;

namespace Workbench.Tests.Core.M3
{
    [Trait("Category", "Core")]
    public sealed class NandTimingTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly NandPlanParser _planParser = new NandPlanParser();
        private readonly NandSessionParser _sessionParser = new NandSessionParser();
        private readonly NandTimingEngine _timingEngine;
        private readonly NandFolderScanner _scanner;
        private readonly DateTime _now = new DateTime(2026, 12, 3, 10, 1, 0, DateTimeKind.Local);

        public NandTimingTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "wb-nand-cs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _timingEngine = new NandTimingEngine(_planParser, _sessionParser);
            _scanner = new NandFolderScanner(_sessionParser);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup races.
            }
        }

        private static string GetFixturesDir()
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

            throw new DirectoryNotFoundException("Could not locate repo root PersonalWorkbench.sln from AppContext.BaseDirectory.");
        }

        private static void WriteUtf8(string path, string text) =>
            File.WriteAllText(path, text, new UTF8Encoding(false));

        private NandTimingResult RunSyntheticTiming(
            string json,
            IEnumerable<string> lines,
            IReadOnlyDictionary<string, double>? estimates = null)
        {
            string planPath = Path.Combine(_tempDir, "sample.json");
            string logPath = Path.Combine(_tempDir, "session1.dat");
            WriteUtf8(planPath, json);
            WriteUtf8(logPath, $"<Script> {planPath}\n<Die> 25\n" + string.Join("\n", lines) + "\n");
            NandPlanModel plan = _planParser.ParsePlan(planPath);
            NandSessionData session = _sessionParser.ReadSession(logPath);
            return _timingEngine.CalculateTiming(
                plan,
                new[] { new NandSegmentInput { Session = session, Plan = plan, Relation = "NewSegment" } },
                _now,
                estimates: estimates);
        }

        [Fact]
        public void WorkloadTiming_CoversBlocksPagesVtRemapPagerdCyclesAndEstimates()
        {
            const string blocksJson = @"{""program_01"":{""folder"":""A"",""specifiedblock"":[0,1,2,3,4,5,6,7,8,9]},""program_02"":{""folder"":""B"",""specifiedblock"":[11,12,13,14]}}";
            var programLines = Enumerable.Range(0, 10)
                .Select(i => $"[{_now.AddSeconds(10 * i):yyyyMMdd-HHmmss}]program_01 <block>{i}")
                .ToList();

            NandTimingResult t = RunSyntheticTiming(blocksJson, programLines);
            Assert.Equal(40.0, t.Stages[1].RemainingSeconds);

            t = RunSyntheticTiming(blocksJson, programLines.Append("[20261203-100300]program_02 <block>11"));
            Assert.Equal(30.0, t.Stages[1].RemainingSeconds);

            t = RunSyntheticTiming(blocksJson, programLines.Append("[20261203-100300]program_02 <block>11").Append("[20261203-100305]program_02 <block>12"));
            Assert.Equal(10.0, t.Stages[1].RemainingSeconds);

            const string pagesJson = @"{
 ""read_01"":{""folder"":""A"",""specifiedblock"":[""0-3"",""4-7""],""page"":[""0-2"",6],""MP"":true},
 ""read_02"":{""folder"":""B"",""specifiedblock"":[""8-11"",""12-15"",""16-19""],""page"":[""8-9""],""MP"":true},
 ""read_03"":{""folder"":""C"",""specifiedblock"":[""0-3"",""4-7""],""MP"":true},
 ""read_04"":{""folder"":""D"",""specifiedblock"":[""0-3"",""4-7""],""page"":[],""MP"":true},
 ""read_05"":{""folder"":""E"",""specifiedblock"":[""0-3"",""4-7""],""page"":[1],""MP"":true,""readRR"":true},
 ""read_06"":{""folder"":""F"",""specifiedblock"":[""0-3"",""3-7""],""MP"":true},
 ""read_07"":{""folder"":""G"",""specifiedblock"":[""0-3"",""0-3""],""MP"":true},
 ""read_08"":{""folder"":""H"",""specifiedblock"":[""0-3""],""page"":[""4-1""],""MP"":true}
}";
            t = RunSyntheticTiming(pagesJson, new[]
            {
                "[20261203-100000]read_01 <block>1",
                "[20261203-100001]read_01 <block>2",
                "[20261203-100008]read_01 <block>4"
            });
            Assert.Equal(2.0, t.Stages[0].Progress);
            Assert.Equal(8L, t.Stages[0].WorkTotal);
            Assert.Equal(12.0, t.Stages[1].RemainingSeconds);
            Assert.All(t.Stages.Skip(2).Take(3), st => Assert.Equal("Unknown", st.Status));
            Assert.All(t.Stages.Skip(5).Take(3), st => Assert.Equal("NeedsConfirm", st.Status));

            const string vtJson = @"{
 ""vtdistribution_01"":{""folder"":""VT"",""bMode"":""TLC"",""specifiedblock"":[""8-9""],""page"":[0,1,2,""6-8""],""steplen"":3},
 ""vtdistribution_02"":{""folder"":""VT"",""bMode"":""TLC"",""specifiedblock"":[11],""page"":[""0-2""],""steplen"":3},
 ""vtdistribution_03"":{""folder"":""VT"",""bMode"":""TLC"",""specifiedblock"":[11],""page"":[""0-2""],""steplen"":1},
 ""ReadMargin_01"":{""folder"":""Margin"",""bMode"":""TLC"",""specifiedblock"":[11],""page"":[""0-2""]}
}";
            string[] vtEvents =
            {
                "[20261203-100000]vtdistribution_01 <Block>8 <iPageNum>0 <VT>1",
                "[20261203-100001]vtdistribution_01 <Block>8 <iPageNum>0 <VT>1",
                "[20261203-100004]vtdistribution_01 <Block>8 <iPageNum>6 <VT>1"
            };
            t = RunSyntheticTiming(vtJson, vtEvents);
            Assert.Equal(2.0, t.Stages[0].Progress);
            Assert.Equal(4.0, t.Stages[0].ProgressMax);
            Assert.Equal(8.0, t.Stages[0].RemainingSeconds);
            Assert.Equal(4.0, t.Stages[1].RemainingSeconds);
            Assert.Equal("Unknown", t.Stages[2].Status);
            Assert.Equal("Unknown", t.Stages[3].Status);

            string planPath = Path.Combine(_tempDir, "sample.json");
            string logPath = Path.Combine(_tempDir, "session1.dat");
            NandSessionData firstVt = _sessionParser.ReadSession(logPath);
            NandPlanModel vtPlan = _planParser.ParsePlan(planPath);
            _ = RunSyntheticTiming(vtJson, new[]
            {
                "[20261203-200000]vtdistribution_01 <Block>8 <iPageNum>6",
                "[20261203-200004]vtdistribution_01 <Block>9 <iPageNum>0"
            });
            NandSessionData secondVt = _sessionParser.ReadSession(logPath);
            t = _timingEngine.CalculateTiming(
                vtPlan,
                new[]
                {
                    new NandSegmentInput { Session = firstVt, Plan = vtPlan, Relation = "NewSegment" },
                    new NandSegmentInput { Session = secondVt, Plan = vtPlan, Relation = "Continue" }
                },
                _now);
            Assert.Equal(3.0, t.Stages[0].Progress);
            Assert.Equal(4.0, t.Stages[0].RemainingSeconds);

            t = RunSyntheticTiming(vtJson, vtEvents.Append("[20261203-100010]vtdistribution_01 <Block>8 <iPageNum>4"));
            Assert.Equal("NeedsConfirm", t.Stages[0].Status);

            const string remapJson = @"{
 ""erase_01"":{""folder"":""A"",""specifiedblock"":[""0-1"",""8-9""],""MP"":true},
 ""program_02"":{""folder"":""B"",""specifiedblock"":[""0-1"",""8-9""],""MP"":true},
 ""vtdistribution_03"":{""folder"":""VT"",""specifiedblock"":[""0-1"",""8-9""],""bMode"":""TLC"",""page"":[""0-2""]}
}";
            string[] a = { "[20261203-100000]erase_01 <block>0", "[20261203-100001]erase_01 <block>4" };
            string[] b = { "[20261203-100010]program_02 <block>0", "[20261203-100011]program_02 <block>4" };
            Assert.Equal("NeedsConfirm", RunSyntheticTiming(remapJson, a).Stages[0].Status);
            t = RunSyntheticTiming(remapJson, a.Concat(b).Append("[20261203-100013]vtdistribution_03 <block>4 <iPageNum>0").Append("[20261203-100015]vtdistribution_03 <block>5 <iPageNum>0"));
            Assert.Equal("Done", t.Stages[0].Status);
            Assert.Equal(4.0, t.Stages[2].RemainingSeconds);
            Assert.NotEmpty(t.Diagnostics);
            Assert.Equal("NeedsConfirm", RunSyntheticTiming(remapJson, a.Concat(new[] { b[0], "[20261203-100011]program_02 <block>6" })).Stages[0].Status);

            t = RunSyntheticTiming(@"{""pagerd_1"":{""folder"":""P""}}", new[]
            {
                "[20261203-100000]pagerd_1 Progress:0 page:0-0",
                "[20261203-100040]pagerd_1 Progress:40 page:0-0"
            });
            Assert.Equal("%", t.Stages[0].ProgressUnit);
            Assert.Equal(60.0, t.Stages[0].RemainingSeconds);

            NandTimingResult fit = RunSyntheticTiming(@"{""pagerd_1"":{""folder"":""P""}}", new[]
            {
                "[20261203-095950]pagerd_1 <status> start",
                "[20261203-100000]pagerd_1 Progress:0 page:0-0",
                "[20261203-100020]pagerd_1 Progress:10 page:0-0",
                "[20261203-100030]pagerd_1 Progress:30 page:0-0"
            });
            Assert.True(Math.Abs(fit.Stages[0].RemainingSeconds!.Value - 65.0) < 0.0001);
            Assert.Contains("3 个进度检查点", fit.Stages[0].RateSource);

            NandPlanModel fitPlan = _planParser.ParsePlan(planPath);
            NandTimingResult replay = _timingEngine.CalculateTiming(
                fitPlan,
                new[] { new NandSegmentInput { Session = _sessionParser.ReadSession(logPath), Plan = fitPlan, Relation = "NewSegment" } },
                _now.AddHours(5));
            Assert.Equal(fit.Eta, replay.Eta);
            Assert.Equal(fit.Stages[0].RateSeconds, replay.Stages[0].RateSeconds);

            const string pagerdJson = @"{
 ""pagerd_01"":{""specifiedblock"":[""0-3"",""4-7""],""page"":[3,6,9],""duplication"":1000000,""MP"":true},
 ""pagerd_02"":{""specifiedblock"":[""8-11"",""12-15""],""page"":[3,6,9],""duplication"":1000000,""MP"":true},
 ""loop_01"":{""goto"":""pagerd_02"",""duplication"":2},
 ""pagerd_03"":{""specifiedblock"":[""8-11"",""12-15""],""page"":[3,6,9],""duplication"":500000,""MP"":true},
 ""pagerd_04"":{""specifiedblock"":[""8-11""],""page"":[3,6,9],""duplication"":1000000,""MP"":true},
 ""pagerd_05"":{""specifiedblock"":[""8-11"",""12-15""],""page"":[4,7,10],""duplication"":1000000,""MP"":true},
 ""pagerd_06"":{""specifiedblock"":[""8-11"",""12-15""],""page"":[3,6,9],""duplication"":1000000,""MP"":true,""SnapRead"":true},
 ""read_01"":{""folder"":""RR 读取"",""specifiedblock"":[""0-3"",""4-7""],""readRR"":true}
}";
            var progress = new List<string>
            {
                "[20261203-100000]pagerd_01 <status> start",
                "[20261203-100005]pagerd_01 Progress:10 page:0-0",
                "[20261203-100105]pagerd_01 Progress:70 page:0-0",
                "[20261203-100115]pagerd_01 Progress:70 page:0-0"
            };
            t = RunSyntheticTiming(pagerdJson, progress);
            Assert.Equal(30.0, t.Stages[0].RemainingSeconds);
            Assert.Equal(100.0, t.Stages[1].RemainingSeconds);
            Assert.Equal("pagerd_02@2", t.Stages[3].Key);
            Assert.Equal(100.0, t.Stages[3].RemainingSeconds);
            Assert.Equal(50.0, t.Stages[5].RemainingSeconds);
            Assert.Equal(100.0, t.Stages[7].RemainingSeconds);
            Assert.Equal("Partial", t.Status);
            Assert.Equal(380.0, t.ProvisionalSeconds);
            Assert.Equal(3, t.Unknown.Count);

            progress.Add("[20261203-100135]pagerd_01 Progress:100 page:0-0");
            progress.Add("[20261203-101000]pagerd_02 Progress:25 page:0-0");
            t = RunSyntheticTiming(pagerdJson, progress);
            Assert.Equal("Done", t.Stages[0].Status);
            Assert.Equal(75.0, t.Stages[1].RemainingSeconds);

            t = RunSyntheticTiming(pagerdJson, progress.Append("[20261203-101020]pagerd_02 Progress:35 page:0-0"));
            Assert.Equal(130.0, t.Stages[1].RemainingSeconds);
            Assert.Equal(200.0, t.Stages[3].RemainingSeconds);

            t = RunSyntheticTiming(pagerdJson, progress.Append("[20261203-101020]pagerd_02 Progress:5 page:0-0").Append("[20261203-101030]pagerd_02 Progress:15 page:0-0"));
            Assert.Equal(85.0, t.Stages[1].RemainingSeconds);

            const string cycleJson = @"{""program_1"":{""folder"":""A"",""specifiedblock"":[0],""duplication"":2,""page"":[1,2],""delay(ms)"":1000},""program_2"":{""folder"":""B"",""specifiedblock"":[3,4],""duplication"":3,""page"":[""0-3""],""delay(ms)"":2000}}";
            t = RunSyntheticTiming(cycleJson, new[]
            {
                "[20261203-100000]program_1 <block>0 <cycle>1",
                "[20261203-100005]program_1 <block>0 <cycle>2"
            });
            Assert.Equal(54.0, t.Stages[1].RemainingSeconds);

            const string readJson = @"{""read_01"":{""folder"":""A"",""specifiedblock"":[0,1,2]}}";
            t = RunSyntheticTiming(readJson, new[] { "[20261203-100000]read_01 <block>0" }, new Dictionary<string, double> { ["read_01"] = 5.0 });
            Assert.Equal("UserEstimate", t.Stages[0].Status);
            Assert.Equal(300.0, t.Stages[0].RemainingSeconds);
        }

        [Fact]
        public void Pagerd_WorkloadScaling_DurationFallback_Isolation_And_NoChainedAmplification()
        {
            // 已知一次 pagerd 后按读次数与页数比例估算后续不同规格 pagerd
            const string ladderJson = @"{
 ""pagerd_101"":{""specifiedblock"":[""0-3""],""page"":[3,6],""duplication"":100000,""MP"":true},
 ""pagerd_102"":{""specifiedblock"":[""0-3""],""page"":[3,6],""duplication"":300000,""MP"":true},
 ""pagerd_103"":{""specifiedblock"":[""0-3""],""page"":[1,2,3,4],""duplication"":100000,""MP"":true}
}";
            NandTimingResult tl = RunSyntheticTiming(ladderJson, new[]
            {
                "[20261203-100000]pagerd_101 <status> start",
                "[20261203-100010]pagerd_101 Progress:0 page:3",
                "[20261203-100610]pagerd_101 Progress:50 page:3",
                "[20261203-101210]pagerd_101 Progress:100 page:3",
                "[20261203-101300]pagerd_102 <status> start"
            });
            Assert.Equal("Estimated", tl.Stages[1].Status);
            Assert.True(Math.Abs(tl.Stages[1].RemainingSeconds!.Value - 2160.0) < 0.01);
            Assert.Contains("读次数 100000 → 300000", tl.Stages[1].RateSource);
            Assert.Equal("Estimated", tl.Stages[2].Status);
            Assert.True(Math.Abs(tl.Stages[2].RemainingSeconds!.Value - 1440.0) < 0.01);
            Assert.Contains("选页 2 → 4 页", tl.Stages[2].RateSource);
            Assert.Empty(tl.Unknown);
            Assert.Equal("Estimated", tl.Status);

            // 已完成 pagerd 只有一个百分比点（无法拟合斜率），用其实测起止总耗时作为后续轮折算依据
            const string doneOnlyJson = @"{
 ""pagerd_201"":{""specifiedblock"":[""0-3""],""page"":[3],""duplication"":100000},
 ""pagerd_202"":{""specifiedblock"":[""0-3""],""page"":[3],""duplication"":200000}
}";
            NandTimingResult td = RunSyntheticTiming(doneOnlyJson, new[]
            {
                "[20261203-100000]pagerd_201 <status> start",
                "[20261203-101000]pagerd_201 Progress:50 page:3",
                "[20261203-102000]pagerd_201 <status> complete",
                "[20261203-102005]pagerd_202 <status> start"
            });
            Assert.Equal("Done", td.Stages[0].Status);
            Assert.Null(td.Stages[0].MeasuredUnitRate);
            Assert.Equal("Estimated", td.Stages[1].Status);
            Assert.True(Math.Abs(td.Stages[1].RemainingSeconds!.Value - 2400.0) < 0.01);
            Assert.Contains("实测整轮耗时", td.Stages[1].RateSource);
            Assert.Empty(td.Unknown);

            // 读模式（ON/OFF）、组宽、额外读配置不同仍不跨组借用
            const string isoJson = @"{
 ""pagerd_301"":{""folder"":""x_RRon"",""specifiedblock"":[""0-3""],""page"":[3],""duplication"":100000},
 ""pagerd_302"":{""folder"":""x_RRoff"",""specifiedblock"":[""0-3""],""page"":[3],""duplication"":100000},
 ""pagerd_303"":{""folder"":""g_RRon"",""specifiedblock"":[""0-7""],""page"":[3],""duplication"":100000},
 ""pagerd_304"":{""folder"":""s_RRon"",""specifiedblock"":[""0-3""],""page"":[3],""duplication"":100000,""SnapRead"":true}
}";
            NandTimingResult ti = RunSyntheticTiming(isoJson, new[]
            {
                "[20261203-100000]pagerd_301 Progress:0",
                "[20261203-100600]pagerd_301 Progress:100",
                "[20261203-100610]pagerd_302 <status> start"
            });
            Assert.Equal("Unknown", ti.Stages[1].Status);
            Assert.Equal("Unknown", ti.Stages[2].Status);
            Assert.Equal("Unknown", ti.Stages[3].Status);

            // 手填估算与借用估算均禁止进入 pagerd 折算表接力放大
            const string manualJson = @"{
 ""pagerd_401"":{""specifiedblock"":[""0-3""],""page"":[3],""duplication"":100000},
 ""pagerd_402"":{""specifiedblock"":[""0-3""],""page"":[3],""duplication"":200000}
}";
            NandTimingResult tm = RunSyntheticTiming(
                manualJson,
                Array.Empty<string>(),
                new Dictionary<string, double> { ["pagerd_401"] = 10.0 });
            Assert.Equal("UserEstimate", tm.Stages[0].Status);
            Assert.Null(tm.Stages[0].MeasuredUnitRate);
            Assert.Equal("Unknown", tm.Stages[1].Status);

            const string chainJson = @"{
 ""pagerd_501"":{""specifiedblock"":[""0-3""],""page"":[3],""duplication"":100000},
 ""pagerd_502"":{""specifiedblock"":[""0-3""],""page"":[3],""duplication"":200000},
 ""pagerd_503"":{""specifiedblock"":[""0-3""],""page"":[3],""duplication"":100000}
}";
            NandTimingResult tc = RunSyntheticTiming(chainJson, new[]
            {
                "[20261203-100000]pagerd_501 Progress:0",
                "[20261203-101000]pagerd_501 Progress:100",
                "[20261203-101010]pagerd_502 <status> start"
            });
            Assert.Equal("Done", tc.Stages[0].Status);
            Assert.Equal("Estimated", tc.Stages[1].Status);
            Assert.Null(tc.Stages[1].MeasuredUnitRate);
            Assert.True(Math.Abs(tc.Stages[1].RemainingSeconds!.Value - 1200.0) < 0.01);
            Assert.Equal("Estimated", tc.Stages[2].Status);
            Assert.True(Math.Abs(tc.Stages[2].RemainingSeconds!.Value - 600.0) < 0.01);
            Assert.Contains("pagerd_501", tc.Stages[2].RateSource);
            Assert.DoesNotContain("pagerd_502", tc.Stages[2].RateSource);
        }

        [Fact]
        public async Task SyncUpgrade_Version2CacheInvalidatedAndSameTailRecomputesOnce()
        {
            const string readJson = @"{""read_01"":{""folder"":""A"",""specifiedblock"":[0,1,2]}}";
            NandTimingResult t = RunSyntheticTiming(readJson, new[]
            {
                "[20261203-100000]read_01 <block>0",
                "[20261203-100100]read_01 <block>1"
            });
            string planPath = Path.Combine(_tempDir, "sample.json");
            string logPath = Path.Combine(_tempDir, "session1.dat");
            WriteUtf8(Path.Combine(_tempDir, "sync-cache.json"), @"{""version"":2,""analyzed"":{""old"":""sig""}}");

            var sync = new SessionSyncService(new RemoteSourceService(), _planParser, _sessionParser, _timingEngine);
            Assert.Null(sync.LoadSyncCache(_tempDir));

            var binding = new NandBindingData
            {
                Die = "25",
                Script = planPath,
                PlanPath = planPath,
                PlanHash = t.Plan.Sha256,
                Pending = "likelyDone",
                EtaKind = "final",
                LastEventTime = t.LastEventTime!.Value.ToString("o"),
                TimingVersion = 2,
                Segments = new List<NandBindingSegment> { new NandBindingSegment { SessionPath = logPath, Relation = "NewSegment", Json = planPath } }
            }.ToModel();

            var state = new WorkbenchStateModel();
            var task = new TaskModel
            {
                Id = "upgrade-task",
                Title = "升级前的任务",
                Kind = TaskKind.NandEta,
                Due = new DateTimeOffset(_now.AddHours(1), TimeZoneInfo.Local.GetUtcOffset(_now.AddHours(1))).ToString("o"),
                AutoSync = true,
                Binding = binding
            };
            state.Tasks.Add(task);

            var nowOffset = new DateTimeOffset(_now, TimeZoneInfo.Local.GetUtcOffset(_now));
            SyncRoundResult scan1 = await sync.RunSyncRoundAsync(new[] { _tempDir }, _tempDir, state, new SyncCacheData(), nowOffset, "fp", 1);
            Assert.Contains(task.Id, scan1.Updated);
            Assert.Null(scan1.Pending[task.Id].Pending);
            Assert.Equal(_now.AddMinutes(1), DateTimeOffset.Parse(scan1.TaskUpdates[task.Id].Due!).LocalDateTime);

            // Apply update to state, then rescan with same tail time -> no duplicate update.
            task.Due = scan1.TaskUpdates[task.Id].Due;
            NandBindingData updatedB = NandBindingData.FromModel(task.Binding);
            updatedB.TimingVersion = scan1.TaskUpdates[task.Id].TimingVersion;
            updatedB.LastEventTime = scan1.TaskUpdates[task.Id].LastEventTime;
            updatedB.Pending = scan1.Pending[task.Id].Pending;
            updatedB.ApplyTo(task.Binding);

            SyncRoundResult scan2 = await sync.RunSyncRoundAsync(new[] { _tempDir }, _tempDir, state, scan1.UpdatedCache!, nowOffset, "fp", 2);
            Assert.Empty(scan2.Updated);
        }

        [Fact]
        public async Task Fixtures_ParseAndCalculateChainsWithBoundedConcurrencyAndZeroTextRetention()
        {
            string fixtures = GetFixturesDir();
            NandPlanModel singlePlan = _planParser.ParsePlan(Path.Combine(fixtures, "QA PE Single.json"));
            NandPlanModel multiPlan = _planParser.ParsePlan(Path.Combine(fixtures, "QA PE Multi.json"));
            NandPlanModel estPlan = _planParser.ParsePlan(Path.Combine(fixtures, "QA PE Estimate.json"));

            Assert.True(singlePlan.StepCount > 0);
            Assert.True(multiPlan.StepCount > 0);
            Assert.True(estPlan.StepCount > 0);

            var items = new List<NandChainWorkItem>
            {
                new NandChainWorkItem
                {
                    ChainId = "single",
                    SelectedJsonPath = singlePlan.Path,
                    ManualJson = true,
                    Segments = new List<NandChainSegmentSpec>
                    {
                        new NandChainSegmentSpec { SessionPath = Path.Combine(fixtures, "session100000.dat"), Relation = "NewSegment", JsonPath = singlePlan.Path }
                    }
                },
                new NandChainWorkItem
                {
                    ChainId = "multi-diff-die",
                    SelectedJsonPath = multiPlan.Path,
                    ManualJson = true,
                    Segments = new List<NandChainSegmentSpec>
                    {
                        new NandChainSegmentSpec { SessionPath = Path.Combine(fixtures, "multi-session100000.dat"), Relation = "NewSegment", JsonPath = multiPlan.Path },
                        new NandChainSegmentSpec { SessionPath = Path.Combine(fixtures, "multi-session120000.dat"), Relation = "Continue", JsonPath = multiPlan.Path }
                    }
                },
                new NandChainWorkItem
                {
                    ChainId = "multi-die85",
                    SelectedJsonPath = multiPlan.Path,
                    ManualJson = true,
                    Segments = new List<NandChainSegmentSpec>
                    {
                        new NandChainSegmentSpec { SessionPath = Path.Combine(fixtures, "multi-session100000.dat"), Relation = "NewSegment", JsonPath = multiPlan.Path }
                    }
                },
                new NandChainWorkItem
                {
                    ChainId = "multi-die12",
                    SelectedJsonPath = multiPlan.Path,
                    ManualJson = true,
                    Segments = new List<NandChainSegmentSpec>
                    {
                        new NandChainSegmentSpec { SessionPath = Path.Combine(fixtures, "multi-session120000.dat"), Relation = "NewSegment", JsonPath = multiPlan.Path }
                    }
                },
                new NandChainWorkItem
                {
                    ChainId = "estimate",
                    SelectedJsonPath = estPlan.Path,
                    ManualJson = true,
                    Segments = new List<NandChainSegmentSpec>
                    {
                        new NandChainSegmentSpec { SessionPath = Path.Combine(fixtures, "estimate-session.dat"), Relation = "NewSegment", JsonPath = estPlan.Path }
                    }
                },
                new NandChainWorkItem
                {
                    ChainId = "bad",
                    SelectedJsonPath = singlePlan.Path,
                    ManualJson = true,
                    Segments = new List<NandChainSegmentSpec>
                    {
                        new NandChainSegmentSpec { SessionPath = Path.Combine(_tempDir, "missing.dat"), Relation = "NewSegment", JsonPath = singlePlan.Path }
                    }
                },
                new NandChainWorkItem
                {
                    ChainId = "single-dup",
                    SelectedJsonPath = singlePlan.Path,
                    ManualJson = true,
                    Segments = new List<NandChainSegmentSpec>
                    {
                        new NandChainSegmentSpec { SessionPath = Path.Combine(fixtures, "session100000.dat"), Relation = "NewSegment", JsonPath = singlePlan.Path }
                    }
                }
            };

            List<NandChainResult> results = await _timingEngine.CalculateChainsAsync(items, new DateTime(2026, 12, 3, 12, 0, 0));
            Assert.Equal(7, results.Count);
            Assert.Null(results[0].Error);
            Assert.Equal(3, results[0].Timing!.TimingVersion);
            Assert.True(results[0].Timing!.ParseTrusted);
            Assert.NotNull(results[1].Error);
            Assert.Contains("不同 Die", results[1].Error);
            Assert.Null(results[2].Error);
            Assert.Equal("85", results[2].Timing!.Die);
            Assert.Null(results[3].Error);
            Assert.Equal("12", results[3].Timing!.Die);
            Assert.Null(results[4].Error);
            Assert.NotNull(results[5].Error);
            Assert.Null(results[6].Error);

            // Verify no raw Text property exists on snapshot types inside NandTimingResult.
            Assert.Null(typeof(NandSessionSnapshot).GetProperty("Text"));
            Assert.Null(typeof(NandSegmentSnapshot).GetProperty("Text"));
            Assert.Null(typeof(NandTimingResult).GetProperty("Text"));

            // Cancellation propagates cleanly.
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _timingEngine.CalculateChainsAsync(items, _now, cts.Token));
        }

        [Fact]
        public void SessionParser_IsolatesUtf8HeaderFromInvalidBodyAndDecodesGbkHeader()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Encoding gbk = Encoding.GetEncoding(936);

            // Valid UTF-8 header + raw invalid UTF-8/GBK byte sequence in body.
            string utf8Path = Path.Combine(_tempDir, "session_utf8.dat");
            var utf8Bytes = new List<byte>();
            utf8Bytes.AddRange(Encoding.UTF8.GetBytes("<Script> 中文脚本.json\n<Die> 77\n[20261203-100000]step_1 "));
            utf8Bytes.AddRange(new byte[] { 0xFF, 0xFE, 0xB0, 0xA1 });
            utf8Bytes.AddRange(Encoding.UTF8.GetBytes("\n"));
            File.WriteAllBytes(utf8Path, utf8Bytes.ToArray());

            NandSessionHeader utf8Header = _sessionParser.ReadHeader(utf8Path);
            Assert.Equal("中文脚本.json", utf8Header.Script);
            Assert.Equal("77", utf8Header.Die);
            Assert.Equal(new DateTime(2026, 12, 3, 10, 0, 0), utf8Header.FirstEventTime);

            // Legacy GBK header with Chinese bytes invalid in UTF-8.
            string gbkPath = Path.Combine(_tempDir, "session_gbk.dat");
            File.WriteAllBytes(gbkPath, gbk.GetBytes("<Script> 机台测试.json\n<Die> 88\n[20261203-110000]step_1 <block>1\n"));
            NandSessionHeader gbkHeader = _sessionParser.ReadHeader(gbkPath);
            Assert.Equal("机台测试.json", gbkHeader.Script);
            Assert.Equal("88", gbkHeader.Die);

            // Trailing partial line detection.
            string partialPath = Path.Combine(_tempDir, "session_partial.dat");
            WriteUtf8(partialPath, "<Script> test.json\n<Die> 1\n[20261203-100000]step_1 <block>1\n[20261203-100010]step_1 <block>");
            NandSessionData partialSession = _sessionParser.ReadSession(partialPath);
            Assert.Equal(1, partialSession.PartialLines);
            Assert.Equal(new DateTime(2026, 12, 3, 10, 0, 0), partialSession.LastEventTime);
        }

        [Fact]
        public async Task FolderScanner_DeduplicatesAndSkipsReparsePointsAndHonorsCancel()
        {
            string root = Path.Combine(_tempDir, "scan");
            string sub = Path.Combine(root, "sub");
            Directory.CreateDirectory(sub);
            string s1 = Path.Combine(root, "session001.dat");
            string s2 = Path.Combine(sub, "session002.dat");
            WriteUtf8(s1, "<Script> a.json\n<Die> 1\n");
            WriteUtf8(s2, "<Script> b.json\n<Die> 2\n");
            WriteUtf8(Path.Combine(sub, "b.json"), @"{""read_01"":{""folder"":""R""}}");

            NandFolderScanResult result = await _scanner.ScanFolderAsync(root, new[] { s1 }, null, null);
            Assert.False(result.Cancelled);
            Assert.Equal(2, result.ScannedCount);
            Assert.Equal(1, result.SkippedDuplicates);
            Assert.Single(result.Items);
            Assert.Equal(s2, result.Items[0].SessionPath);
            Assert.Equal("2", result.Items[0].Die);
            Assert.Equal("b.json", result.Items[0].ScriptName);
            Assert.Equal(Path.Combine(sub, "b.json"), result.FirstJsonPath);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            NandFolderScanResult cancelled = await _scanner.ScanFolderAsync(root, null, null, null, cts.Token);
            Assert.True(cancelled.Cancelled);
        }

        [Fact]
        public async Task FolderScanner_ScanFoldersAsync_ConcurrentDedupeCancelAndReparseRejection()
        {
            string dirA = Path.Combine(_tempDir, "multi_a");
            string dirANested = Path.Combine(dirA, "nested");
            string dirB = Path.Combine(_tempDir, "multi_b");
            string dirTarget = Path.Combine(_tempDir, "reparse_target");
            Directory.CreateDirectory(dirANested);
            Directory.CreateDirectory(dirB);
            Directory.CreateDirectory(dirTarget);

            string sa = Path.Combine(dirA, "sessionA.dat");
            string sn = Path.Combine(dirANested, "sessionN.dat");
            string sb = Path.Combine(dirB, "sessionB.dat");
            string st = Path.Combine(dirTarget, "sessionTarget.dat");
            WriteUtf8(sa, "<Script> a.json\n<Die> 1\n");
            WriteUtf8(sn, "<Script> n.json\n<Die> 2\n");
            WriteUtf8(sb, "<Script> b.json\n<Die> 3\n");
            WriteUtf8(st, "<Script> t.json\n<Die> 9\n");
            WriteUtf8(Path.Combine(dirB, "b.json"), @"{""read_01"":{""folder"":""R""}}");

            // Include nested dirA/nested and duplicate trailing-slash/quoted dirA to verify cross-folder dedupe.
            NandFolderScanResult res = await _scanner.ScanFoldersAsync(
                new[] { $"\"{dirA}\\\"", dirANested, dirB, dirA },
                existingPaths: new[] { sa },
                selectedJsonPath: null,
                planRoot: null);
            Assert.False(res.Cancelled);
            Assert.Equal(3, res.ScannedCount);
            Assert.Equal(1, res.SkippedDuplicates);
            Assert.Equal(2, res.Items.Count);
            Assert.Equal(new[] { sn, sb }, res.Items.Select(x => x.SessionPath).ToArray());
            Assert.Equal(Path.Combine(dirB, "b.json"), res.FirstJsonPath);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            NandFolderScanResult cancelled = await _scanner.ScanFoldersAsync(new[] { dirA, dirB }, null, null, null, cts.Token);
            Assert.True(cancelled.Cancelled);

            // Junction root and child reparse point are rejected without traversing target.
            string junctionRoot = Path.Combine(_tempDir, "junction_root");
            string junctionChild = Path.Combine(dirA, "junction_child");
            bool rootCreated = TryCreateJunction(junctionRoot, dirTarget);
            bool childCreated = TryCreateJunction(junctionChild, dirTarget);
            try
            {
                if (rootCreated)
                {
                    NandFolderScanResult reparseRes = await _scanner.ScanFoldersAsync(
                        new[] { junctionRoot, dirB },
                        null,
                        null,
                        null);
                    Assert.Contains(junctionRoot, reparseRes.SkippedDirs, StringComparer.OrdinalIgnoreCase);
                    Assert.Single(reparseRes.Items);
                    Assert.Equal(sb, reparseRes.Items[0].SessionPath);
                    Assert.DoesNotContain(reparseRes.Items, x => x.SessionPath.EndsWith("sessionTarget.dat", StringComparison.OrdinalIgnoreCase));
                }

                if (childCreated)
                {
                    NandFolderScanResult childRes = await _scanner.ScanFoldersAsync(new[] { dirA }, null, null, null);
                    Assert.DoesNotContain(childRes.Items, x => x.SessionPath.EndsWith("sessionTarget.dat", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally
            {
                if (rootCreated) TryDeleteJunction(junctionRoot);
                if (childCreated) TryDeleteJunction(junctionChild);
            }
        }

        private static bool TryCreateJunction(string linkPath, string targetPath)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add("mklink");
                psi.ArgumentList.Add("/J");
                psi.ArgumentList.Add(linkPath);
                psi.ArgumentList.Add(targetPath);
                using var proc = Process.Start(psi);
                if (proc == null) return false;
                proc.WaitForExit(5000);
                return proc.ExitCode == 0 && Directory.Exists(linkPath);
            }
            catch
            {
                return false;
            }
        }

        private static void TryDeleteJunction(string linkPath)
        {
            try { Directory.Delete(linkPath, recursive: false); } catch { }
        }

        [Fact]
        public void Helpers_FormatDurationTimeAndFlowCodes()
        {
            Assert.Equal("—", _timingEngine.FormatDuration(null));
            Assert.Equal("45 秒", _timingEngine.FormatDuration(45));
            Assert.Equal("1 分钟", _timingEngine.FormatDuration(60));
            Assert.Equal("1 分钟 30 秒", _timingEngine.FormatDuration(90));
            Assert.Equal("2 小时 5 分钟", _timingEngine.FormatDuration(7500));
            Assert.Equal("1 天 2 小时", _timingEngine.FormatDuration(93600));
            Assert.Equal("—", _timingEngine.FormatTime(null));
            Assert.Equal("12-03 10:01", _timingEngine.FormatTime(_now));
            Assert.Equal("12-03 10:01:05", _timingEngine.FormatTime(_now.AddSeconds(5), includeSeconds: true));
            Assert.Equal("WBRD", _timingEngine.GetFlowCode("My_WBRD_Test"));
            Assert.Equal("SPRD", _timingEngine.GetFlowCode("SPRD flow"));
            Assert.Equal("CrossTemp", _timingEngine.GetFlowCode("cross-temp 25CW-85CR"));
            Assert.Equal("PE", _timingEngine.GetFlowCode("QA PE Single"));
            Assert.Equal("HTDR", _timingEngine.GetFlowCode("HTDR bake"));
            Assert.Equal("Generic", _timingEngine.GetFlowCode("custom"));
            Assert.Equal("PE Cycle", _timingEngine.GetFlowName("PE"));
            Assert.Equal("通用脚本", _timingEngine.GetFlowName("UnknownCode"));
        }

        [Fact]
        public void FindSessionPlanPath_SkipsWildcardsAndFindsNestedPlanDeterministically()
        {
            string planRoot = Path.Combine(_tempDir, "plan_root");
            string subA = Path.Combine(planRoot, "sub_a");
            string subB = Path.Combine(planRoot, "sub_b");
            Directory.CreateDirectory(subA);
            Directory.CreateDirectory(subB);

            string targetA = Path.Combine(subA, "plan.json");
            string targetB = Path.Combine(subB, "plan.json");
            WriteUtf8(targetA, @"{""s1"":{""folder"":""A""}}");
            WriteUtf8(targetB, @"{""s1"":{""folder"":""B""}}");

            string? resolved = _sessionParser.FindSessionPlanPath(
                new NandSessionHeader
                {
                    Path = Path.Combine(_tempDir, "session1.dat"),
                    Name = "session1.dat",
                    Dir = _tempDir,
                    Script = @"C:\nonexistent\origin\plan.json"
                },
                selectedPlanPath: null,
                planRoot: planRoot);
            Assert.Equal(targetA, resolved);

            string? wildcard = _sessionParser.FindSessionPlanPath(
                new NandSessionHeader
                {
                    Path = Path.Combine(_tempDir, "session2.dat"),
                    Name = "session2.dat",
                    Dir = _tempDir,
                    Script = @"C:\missing\*.json"
                },
                selectedPlanPath: null,
                planRoot: planRoot);
            Assert.Null(wildcard);

            // Create a junction cycle inside planRoot (if supported) to prove traversal skips reparse points safely.
            string junctionPath = Path.Combine(planRoot, "00_cycle");
            bool junctionCreated = false;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add("mklink");
                psi.ArgumentList.Add("/J");
                psi.ArgumentList.Add(junctionPath);
                psi.ArgumentList.Add(planRoot);
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    proc.WaitForExit(5000);
                    junctionCreated = proc.ExitCode == 0 && Directory.Exists(junctionPath);
                }
            }
            catch
            {
                junctionCreated = false;
            }

            try
            {
                string? afterCycle = _sessionParser.FindSessionPlanPath(
                    new NandSessionHeader
                    {
                        Path = Path.Combine(_tempDir, "session3.dat"),
                        Name = "session3.dat",
                        Dir = _tempDir,
                        Script = @"C:\nonexistent\origin\plan.json"
                    },
                    selectedPlanPath: null,
                    planRoot: planRoot);
                Assert.Equal(targetA, afterCycle);
            }
            finally
            {
                if (junctionCreated)
                {
                    try { Directory.Delete(junctionPath, recursive: false); } catch { }
                }
            }
        }
    }
}
