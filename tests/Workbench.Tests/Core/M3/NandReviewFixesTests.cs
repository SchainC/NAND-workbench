using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Nand;
using Workbench.Desktop.Features.Nand;
using Xunit;

namespace Workbench.Tests.Core.M3
{
    [Trait("Category", "Core")]
    public sealed class NandReviewFixesTests : IDisposable
    {
        private const string PlanAJson = @"{""program_01"":{""folder"":""progA"",""specifiedblock"":[0,1,2,3]}}";
        private const string PlanBJson = @"{""program_09"":{""folder"":""progB"",""specifiedblock"":[0,1]}}";

        private readonly string _tempDir;
        private readonly NandPlanParser _planParser = new NandPlanParser();
        private readonly NandSessionParser _sessionParser = new NandSessionParser();
        private readonly NandTimingEngine _timingEngine;
        private readonly DateTime _now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Local);

        public NandReviewFixesTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "wb-nand-review-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _timingEngine = new NandTimingEngine(_planParser, _sessionParser);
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

        [Fact]
        public async Task NullSessionPath_ReportsSegmentErrorWithoutStartingTiming()
        {
            var segment = Assert.IsType<NandChainSegmentSpec>(
                JsonSerializer.Deserialize<NandChainSegmentSpec>("""{"SessionPath":null}"""));

            NandChainResult result = await RunChainAsync(new NandChainWorkItem
            {
                ChainId = "null-session",
                Segments = { segment }
            });

            Assert.Contains("session 路径不能为空", result.Error);
            Assert.Null(result.Timing);
        }

        [Fact]
        public async Task ContinueSegment_PlanHashChange_UpgradesToNewSegmentAndUsesNewPlan()
        {
            string planA = WritePlan("plan-a.json", PlanAJson);
            string planB = WritePlan("plan-b.json", PlanBJson);
            string s1 = WriteSession("s1.dat", planA, "25", new[]
            {
                "[20261203-100000]program_01 <block>0",
                "[20261203-100010]program_01 <block>1",
                "[20261203-100020]program_01 <block>2",
                "[20261203-100030]program_01 <block>3"
            });
            string s2 = WriteSession("s2.dat", planB, "25", new[]
            {
                "[20261203-110000]program_09 <block>0",
                "[20261203-110010]program_09 <block>1"
            });

            var item = new NandChainWorkItem
            {
                ChainId = "hash-upgrade",
                SelectedJsonPath = planA,
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec { SessionPath = s1, Relation = "Continue" },
                    new NandChainSegmentSpec { SessionPath = s2, Relation = "Continue" }
                }
            };

            NandChainResult result = await RunChainAsync(item);

            Assert.Null(result.Error);
            NandTimingResult timing = Assert.IsType<NandTimingResult>(result.Timing);
            Assert.Equal(planB, timing.Plan.Path);
            Assert.Equal("plan-b.json", timing.Plan.Name);
            Assert.Equal("program_09", Assert.Single(timing.Stages).Key);
            Assert.Equal("Done", timing.Stages[0].Status);

            NandSegmentSnapshot prev = Assert.Single(timing.PreviousSegments);
            Assert.Equal(s1, prev.Session.Path);
            Assert.Equal("Continue", prev.Relation);
            Assert.Null(prev.Plan);
            Assert.NotNull(prev.BasePlan);
            Assert.Equal(planA, prev.BasePlan!.Path);

            NandSegmentSnapshot active = Assert.Single(timing.Chain);
            Assert.Equal(s2, active.Session.Path);
            Assert.Equal("NewSegment", active.Relation);
            Assert.NotNull(active.Plan);
            Assert.Equal(planB, active.Plan!.Path);
            Assert.NotNull(active.BasePlan);
            Assert.Equal(planB, active.BasePlan!.Path);
            Assert.NotEqual(prev.BasePlan.Sha256, active.BasePlan.Sha256);
        }

        [Fact]
        public async Task ExplicitJsonPath_Missing_FallsBackToLocalSessionPlan_WithoutPlanError()
        {
            string plansDir = Path.Combine(_tempDir, "plans");
            string logsDir = Path.Combine(_tempDir, "logs");
            Directory.CreateDirectory(plansDir);
            Directory.CreateDirectory(logsDir);

            string planA = WritePlan(Path.Combine("plans", "plan-a.json"), PlanAJson);
            string oldMachineScript = Path.Combine(_tempDir, "unmounted-machine", "plan-a.json");
            string staleExplicit = Path.Combine(_tempDir, "old-machine-cache", "explicit-plan.json");
            string s1 = WriteSession(Path.Combine("sessions", "logs", "local1.dat"), oldMachineScript, "25", new[]
            {
                "[20261203-100000]program_01 <block>0",
                "[20261203-100010]program_01 <block>1"
            });
            string s2 = WriteSession(Path.Combine("sessions", "logs", "local2.dat"), oldMachineScript, "25", new[]
            {
                "[20261203-110000]program_01 <block>2",
                "[20261203-110010]program_01 <block>3"
            });

            var item = new NandChainWorkItem
            {
                ChainId = "missing-explicit-local",
                PlanRoot = plansDir,
                SelectedJsonPath = null,
                ManualJson = false,
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec { SessionPath = s1, Relation = "NewSegment", JsonPath = staleExplicit },
                    new NandChainSegmentSpec { SessionPath = s2, Relation = "Continue", JsonPath = staleExplicit }
                }
            };

            NandChainResult result = await RunChainAsync(item);

            Assert.Null(result.Error);
            NandTimingResult timing = Assert.IsType<NandTimingResult>(result.Timing);
            Assert.Equal(planA, timing.Plan.Path);
            Assert.Equal(2, timing.Chain.Count);
            Assert.Equal("NewSegment", timing.Chain[0].Relation);
            Assert.NotNull(timing.Chain[0].Plan);
            Assert.Equal("Continue", timing.Chain[1].Relation);
            Assert.Null(timing.Chain[1].Plan);
            Assert.All(timing.Chain, seg =>
            {
                Assert.NotNull(seg.BasePlan);
                Assert.Equal(planA, seg.BasePlan!.Path);
            });
        }

        [Fact]
        public async Task ExplicitJsonPath_Missing_ManualJsonFallsBackToSelectedPlan()
        {
            string manualPlan = WritePlan(Path.Combine("plans", "manual-plan.json"), PlanAJson);
            string unrelatedScript = Path.Combine(_tempDir, "old-machine-script", "script-unrelated.json");
            string s1 = WriteSession(Path.Combine("sessions", "iso", "m1.dat"), unrelatedScript, "25", new[]
            {
                "[20261203-100000]program_01 <block>0",
                "[20261203-100010]program_01 <block>1"
            });

            var item = new NandChainWorkItem
            {
                ChainId = "missing-explicit-manual",
                SelectedJsonPath = manualPlan,
                ManualJson = true,
                PlanRoot = Path.Combine(_tempDir, "empty-plans"),
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec
                    {
                        SessionPath = s1,
                        Relation = "NewSegment",
                        JsonPath = Path.Combine(_tempDir, "does-not-exist-manual.json")
                    }
                }
            };

            NandChainResult result = await RunChainAsync(item);

            Assert.Null(result.Error);
            NandTimingResult timing = Assert.IsType<NandTimingResult>(result.Timing);
            Assert.Equal(manualPlan, timing.Plan.Path);
            Assert.NotNull(Assert.Single(timing.Chain).BasePlan);
        }

        [Fact]
        public async Task ExplicitJsonPath_Missing_ScriptNameMatchesSelectedPlan_FallsBackToSelectedPlan()
        {
            string sharedPlan = WritePlan(Path.Combine("plans", "shared-plan.json"), PlanAJson);
            string movedScript = Path.Combine(_tempDir, "old-script-root", "shared-plan.json");
            string s1 = WriteSession(Path.Combine("sessions", "nested", "deep", "m2.dat"), movedScript, "25", new[]
            {
                "[20261203-100000]program_01 <block>0",
                "[20261203-100010]program_01 <block>1"
            });

            var item = new NandChainWorkItem
            {
                ChainId = "missing-explicit-script-match",
                SelectedJsonPath = sharedPlan,
                ManualJson = false,
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec
                    {
                        SessionPath = s1,
                        Relation = "NewSegment",
                        JsonPath = Path.Combine(_tempDir, "missing-explicit.json")
                    }
                }
            };

            NandChainResult result = await RunChainAsync(item);

            Assert.Null(result.Error);
            NandTimingResult timing = Assert.IsType<NandTimingResult>(result.Timing);
            Assert.Equal(sharedPlan, timing.Plan.Path);
        }

        [Fact]
        public async Task MissingSessionJson_ScriptNameMismatch_ReportsErrorWithoutSilentlyUsingSelectedPlan()
        {
            string mainPlan = WritePlan(Path.Combine("plans", "main-plan.json"), PlanAJson);
            string emptyPlanRoot = Path.Combine(_tempDir, "empty-root");
            Directory.CreateDirectory(emptyPlanRoot);
            string s1 = WriteSession(Path.Combine("sessions", "logs", "mismatch.dat"), Path.Combine(_tempDir, "old-machine", "other-script.json"), "25", new[]
            {
                "[20261203-100000]program_01 <block>0"
            });

            var item = new NandChainWorkItem
            {
                ChainId = "script-mismatch",
                SelectedJsonPath = mainPlan,
                ManualJson = false,
                PlanRoot = emptyPlanRoot,
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec
                    {
                        SessionPath = s1,
                        Relation = "Continue",
                        JsonPath = Path.Combine(_tempDir, "missing-per-segment.json")
                    }
                }
            };

            NandChainResult result = await RunChainAsync(item);

            Assert.Null(result.Timing);
            Assert.NotNull(result.Error);
            Assert.Contains("缺少对应脚本 JSON", result.Error);
            Assert.Contains("other-script.json", result.Error);
            Assert.Contains("mismatch.dat", result.Error);
        }

        [Fact]
        public async Task NewSegmentWithoutAnyPlan_ReportsMissingSegmentJsonError()
        {
            string s1 = WriteSession(Path.Combine("sessions", "logs", "orphan.dat"), null, "25", new[]
            {
                "[20261203-100000]program_01 <block>0"
            });

            var item = new NandChainWorkItem
            {
                ChainId = "new-segment-missing",
                SelectedJsonPath = null,
                ManualJson = false,
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec
                    {
                        SessionPath = s1,
                        Relation = "NewSegment",
                        JsonPath = Path.Combine(_tempDir, "absent-segment.json")
                    }
                }
            };

            NandChainResult result = await RunChainAsync(item);

            Assert.Null(result.Timing);
            Assert.NotNull(result.Error);
            Assert.Contains("缺少本段 JSON", result.Error);
            Assert.Contains("orphan.dat", result.Error);
        }

        [Fact]
        public async Task CorruptSelectedJsonPath_DoesNotBreakChainWithOwnValidPlans()
        {
            string corruptSelected = WritePlan("corrupt-selected.json", "{ this is not valid json !!!");
            string planA = WritePlan("plan-a.json", PlanAJson);
            string s1 = WriteSession("good1.dat", planA, "25", new[]
            {
                "[20261203-100000]program_01 <block>0",
                "[20261203-100010]program_01 <block>1"
            });
            string s2 = WriteSession("good2.dat", planA, "25", new[]
            {
                "[20261203-110000]program_01 <block>2",
                "[20261203-110010]program_01 <block>3"
            });

            var item = new NandChainWorkItem
            {
                ChainId = "corrupt-selected",
                SelectedJsonPath = corruptSelected,
                ManualJson = false,
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec { SessionPath = s1, Relation = "NewSegment", JsonPath = planA },
                    new NandChainSegmentSpec { SessionPath = s2, Relation = "Continue", JsonPath = null }
                }
            };

            NandChainResult result = await RunChainAsync(item);

            Assert.Null(result.Error);
            NandTimingResult timing = Assert.IsType<NandTimingResult>(result.Timing);
            Assert.Equal(planA, timing.Plan.Path);
            Assert.True(timing.Complete);
            Assert.Equal("Done", timing.Status);
            Assert.Equal(2, timing.Chain.Count);
            Assert.NotNull(timing.Chain[0].Plan);
            Assert.Null(timing.Chain[1].Plan);
            Assert.All(timing.Chain, seg =>
            {
                Assert.NotNull(seg.BasePlan);
                Assert.Equal(planA, seg.BasePlan!.Path);
            });
        }

        [Fact]
        public async Task PlanAndBasePlan_FollowRelationSemantics_AndBuildBindingPersistsMinimalJson()
        {
            string planA = WritePlan("plan-a.json", PlanAJson);
            string planB = WritePlan("plan-b.json", PlanBJson);
            string s1 = WriteSession("pb1.dat", planA, "25", new[]
            {
                "[20261203-100000]program_01 <block>0",
                "[20261203-100010]program_01 <block>1"
            });
            string s2 = WriteSession("pb2.dat", planB, "25", new[]
            {
                "[20261203-110000]program_09 <block>0"
            });
            string s3 = WriteSession("pb3.dat", planB, "25", new[]
            {
                "[20261203-110100]program_09 <block>1"
            });

            var item = new NandChainWorkItem
            {
                ChainId = "binding-minimal",
                SelectedJsonPath = planA,
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec { SessionPath = s1, Relation = "NewSegment", JsonPath = planA },
                    new NandChainSegmentSpec { SessionPath = s2, Relation = "Continue", JsonPath = planB },
                    new NandChainSegmentSpec { SessionPath = s3, Relation = "Continue", JsonPath = planB }
                }
            };

            NandChainResult result = await RunChainAsync(item);

            Assert.Null(result.Error);
            NandTimingResult timing = Assert.IsType<NandTimingResult>(result.Timing);
            Assert.Equal(planB, timing.Plan.Path);
            Assert.Equal("program_09", Assert.Single(timing.Stages).Key);
            Assert.Equal("Done", timing.Stages[0].Status);

            NandSegmentSnapshot p0 = Assert.Single(timing.PreviousSegments);
            Assert.Equal("NewSegment", p0.Relation);
            Assert.NotNull(p0.Plan);
            Assert.Equal(planA, p0.Plan!.Path);
            Assert.Equal(planA, p0.BasePlan!.Path);

            Assert.Equal(2, timing.Chain.Count);
            Assert.Equal("NewSegment", timing.Chain[0].Relation);
            Assert.NotNull(timing.Chain[0].Plan);
            Assert.Equal(planB, timing.Chain[0].Plan!.Path);
            Assert.Equal(planB, timing.Chain[0].BasePlan!.Path);

            Assert.Equal("Continue", timing.Chain[1].Relation);
            Assert.Null(timing.Chain[1].Plan);
            Assert.NotNull(timing.Chain[1].BasePlan);
            Assert.Equal(planB, timing.Chain[1].BasePlan!.Path);

            NandBindingData binding = NandViewModel.BuildBinding(timing);
            Assert.Equal(3, binding.Segments.Count);
            Assert.Equal(planA, binding.Segments[0].Json);
            Assert.Equal(planB, binding.Segments[1].Json);
            Assert.Equal(string.Empty, binding.Segments[2].Json);
            Assert.Equal(planB, binding.PlanPath);

            var replayItem = new NandChainWorkItem
            {
                ChainId = "binding-replay",
                SelectedJsonPath = binding.PlanPath,
                Segments = binding.Segments.Select(seg => new NandChainSegmentSpec
                {
                    SessionPath = seg.SessionPath,
                    Relation = seg.Relation,
                    JsonPath = string.IsNullOrEmpty(seg.Json) ? null : seg.Json
                }).ToList()
            };
            NandChainResult replay = await RunChainAsync(replayItem);
            Assert.Null(replay.Error);
            Assert.NotNull(replay.Timing);
            Assert.Equal(planB, replay.Timing!.Plan.Path);
            Assert.Equal(timing.Eta, replay.Timing.Eta);
            Assert.Equal(timing.Status, replay.Timing.Status);
        }

        [Fact]
        public void ReadSession_WithCancelledToken_ThrowsOperationCanceled()
        {
            string path = WriteSession("cancel-read.dat", "a.json", "25", new[]
            {
                "[20261203-100000]program_01 <block>0"
            });
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.ThrowsAny<OperationCanceledException>(() => { _ = _sessionParser.ReadSession(path, cts.Token); });
        }

        [Fact]
        public void ParseAndGetSessionRecords_WithCancelledToken_ThrowOperationCanceled()
        {
            string planPath = WritePlan("cancel-plan.json", PlanAJson);
            string logPath = WriteSession("cancel-parse.dat", planPath, "25",
                Enumerable.Range(0, 200).Select(i =>
                    $"[{(new DateTime(2026, 12, 3, 10, 0, 0).AddSeconds(i)):yyyyMMdd-HHmmss}]program_01 <block>{i % 4}"));

            NandPlanModel plan = _planParser.ParsePlan(planPath);
            NandSessionData session = _sessionParser.ReadSession(logPath);

            using var cts = new CancellationTokenSource();
            Assert.ThrowsAny<OperationCanceledException>(() =>
            {
                _ = NandSessionRecordParser.Parse(
                    session.Text,
                    new CancelOnFirstStepAccessList(plan.Steps, cts),
                    cts.Token);
            });
            Assert.True(cts.IsCancellationRequested);

            using var cts2 = new CancellationTokenSource();
            cts2.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
            {
                _ = NandSessionRecordParser.GetSessionRecords(session, plan, null, cts2.Token);
            });

            using var cts3 = new CancellationTokenSource();
            cts3.Cancel();
            var segInput = new NandSegmentInput { Session = session, Relation = "NewSegment", Plan = plan };
            Assert.ThrowsAny<OperationCanceledException>(() =>
            {
                _ = _timingEngine.CalculateTiming(
                    plan, new[] { segInput }, _now, null, null, 0.0, "计划等待", cts3.Token);
            });
        }

        [Fact]
        public async Task CalculateChainsAsync_CancelledAfterSessionRead_AbortsTimingParse()
        {
            string planPath = WritePlan("async-cancel-plan.json", PlanAJson);
            string logPath = WriteSession("async-cancel.dat", planPath, "25",
                Enumerable.Range(0, 500).Select(i =>
                    $"[{(new DateTime(2026, 12, 3, 10, 0, 0).AddSeconds(i)):yyyyMMdd-HHmmss}]program_01 <block>{i % 4}"));

            using var cts = new CancellationTokenSource();
            var engine = new NandTimingEngine(_planParser, new CancelAfterReadSessionParser(cts));
            var item = new NandChainWorkItem
            {
                ChainId = "async-cancel",
                SelectedJsonPath = planPath,
                Segments = new List<NandChainSegmentSpec>
                {
                    new NandChainSegmentSpec { SessionPath = logPath, Relation = "NewSegment", JsonPath = planPath }
                }
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                engine.CalculateChainsAsync(new[] { item }, _now, cts.Token));
        }

        [Fact]
        public void FindBoundTask_PathAndKeyCaseDiffer_MatchesExistingBoundTask()
        {
            string s0 = Path.Combine(_tempDir, "RunDir", "SessionA.dat");
            string s1 = Path.Combine(_tempDir, "RunDir", "SessionB.dat");
            string s2 = Path.Combine(_tempDir, "RunDir", "SessionC.dat");
            var binding = new NandBindingData
            {
                Die = "25",
                PlanHash = "ABC123DEF",
                Segments = new List<NandBindingSegment>
                {
                    new NandBindingSegment { SessionPath = s0, Relation = "Continue" },
                    new NandBindingSegment { SessionPath = s1, Relation = "NewSegment", Json = "plan.json" },
                    new NandBindingSegment { SessionPath = s2, Relation = "Continue" }
                }
            };
            var task = new TaskModel
            {
                Id = "bound-1",
                Kind = TaskKind.NandEta,
                Done = false,
                Binding = binding.ToModel()
            };

            string keyFromLowerCasedPath = NandViewModel.GetNandKey(new NandTimingResult
            {
                Die = "25",
                Plan = new NandPlanSnapshot { Sha256 = "abc123def" },
                Chain = new List<NandSegmentSnapshot>
                {
                    new NandSegmentSnapshot { Session = new NandSessionSnapshot { Path = s1.ToLowerInvariant() } }
                }
            });

            Assert.Same(task, NandViewModel.FindBoundTask(new[] { task }, keyFromLowerCasedPath));
            Assert.Same(task, NandViewModel.FindBoundTask(new[] { task }, $"25|abc123def|{s1.ToUpperInvariant()}"));
            Assert.Null(NandViewModel.FindBoundTask(new[] { task }, $"25|ABC123DEF|{s0}"));

            var singleSegmentTask = new TaskModel
            {
                Id = "bound-single",
                Kind = TaskKind.NandEta,
                Done = false,
                Binding = new NandBindingData
                {
                    Die = "25",
                    PlanHash = "ABC123DEF",
                    Segments = new List<NandBindingSegment>
                    {
                        new NandBindingSegment { SessionPath = s0, Relation = "Continue" }
                    }
                }.ToModel()
            };
            Assert.Same(singleSegmentTask, NandViewModel.FindBoundTask(new[] { singleSegmentTask }, $"25|abc123def|{s0.ToUpperInvariant()}"));
            Assert.Null(NandViewModel.FindBoundTask(new[] { task }, $"25|abc123def|{s1.Replace("SessionB", "Other")}"));
            Assert.Null(NandViewModel.FindBoundTask(new[] { task }, $"26|abc123def|{s1}"));
        }

        private async Task<NandChainResult> RunChainAsync(NandChainWorkItem item, CancellationToken cancellationToken = default)
        {
            List<NandChainResult> results = await _timingEngine.CalculateChainsAsync(new[] { item }, _now, cancellationToken);
            return Assert.Single(results);
        }

        private static void WriteUtf8(string path, string text) =>
            File.WriteAllText(path, text, new UTF8Encoding(false));

        private string WritePlan(string relativePath, string json)
        {
            string path = Path.Combine(_tempDir, relativePath);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            WriteUtf8(path, json);
            return path;
        }

        private string WriteSession(string relativePath, string? script, string die, IEnumerable<string> lines)
        {
            string path = Path.Combine(_tempDir, relativePath);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(script))
            {
                sb.Append("<Script> ").Append(script).Append('\n');
            }
            if (!string.IsNullOrEmpty(die))
            {
                sb.Append("<Die> ").Append(die).Append('\n');
            }
            foreach (string line in lines)
            {
                sb.Append(line).Append('\n');
            }
            WriteUtf8(path, sb.ToString());
            return path;
        }

        private sealed class CancelOnFirstStepAccessList : IReadOnlyList<NandPlanStep>
        {
            private readonly IReadOnlyList<NandPlanStep> _inner;
            private readonly CancellationTokenSource _cts;

            public CancelOnFirstStepAccessList(IReadOnlyList<NandPlanStep> inner, CancellationTokenSource cts)
            {
                _inner = inner;
                _cts = cts;
            }

            public int Count => _inner.Count;

            public NandPlanStep this[int index]
            {
                get
                {
                    NandPlanStep step = _inner[index];
                    _cts.Cancel();
                    return step;
                }
            }

            public IEnumerator<NandPlanStep> GetEnumerator() => _inner.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class CancelAfterReadSessionParser : INandSessionParser
        {
            private readonly NandSessionParser _inner = new NandSessionParser();
            private readonly CancellationTokenSource _cts;

            public CancelAfterReadSessionParser(CancellationTokenSource cts)
            {
                _cts = cts;
            }

            public NandSessionHeader ReadHeader(string path) => _inner.ReadHeader(path);

            public NandSessionData ReadSession(string path)
            {
                NandSessionData session = _inner.ReadSession(path);
                _cts.Cancel();
                return session;
            }

            public string? FindSessionPlanPath(NandSessionHeader header, string? selectedPlanPath, string? planRoot = null) =>
                _inner.FindSessionPlanPath(header, selectedPlanPath, planRoot);
        }
    }
}
