using System;
using System.IO;
using System.Linq;
using System.Windows.Interop;
using Workbench.Desktop.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class M5BenchmarkSmokeTests
    {
        private readonly ITestOutputHelper _output;

        public M5BenchmarkSmokeTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void NearestRankPercentile_ComputesExpectedValues()
        {
            double[] twenty = Enumerable.Range(1, 20).Select(i => (double)i).ToArray();
            Assert.Equal(10.0, FullBenchmarkRunner.ComputeNearestRankPercentile(twenty, 0.50));
            Assert.Equal(19.0, FullBenchmarkRunner.ComputeNearestRankPercentile(twenty, 0.95));
            Assert.Equal(20.0, FullBenchmarkRunner.ComputeNearestRankPercentile(twenty, 1.0));
            Assert.Equal(1.0, FullBenchmarkRunner.ComputeNearestRankPercentile(twenty, 0.0));

            double[] fifteen = Enumerable.Range(1, 15).Select(i => (double)i).ToArray();
            Assert.Equal(8.0, FullBenchmarkRunner.ComputeNearestRankPercentile(fifteen, 0.50));
            Assert.Equal(15.0, FullBenchmarkRunner.ComputeNearestRankPercentile(fifteen, 0.95));

            Assert.Equal(0.0, FullBenchmarkRunner.ComputeNearestRankPercentile(Array.Empty<double>(), 0.95));
        }

        [Fact]
        public void FullBenchmark_RunAndExportJson()
        {
            string? outPath = Environment.GetEnvironmentVariable("WB_FULL_BENCH_OUT");
            string? strictRaw = Environment.GetEnvironmentVariable("WB_FULL_BENCH_STRICT");
            bool strictBudgets = string.Equals(strictRaw, "1", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(strictRaw, "true", StringComparison.OrdinalIgnoreCase);

            FullBenchmarkReport report = StaRunner.Run(() => FullBenchmarkRunner.Run(new FullBenchmarkOptions
            {
                RenderMode = RenderMode.SoftwareOnly,
                StrictBudgets = strictBudgets
            }));

            string table = report.FormatTable();
            _output.WriteLine(table);

            if (!string.IsNullOrWhiteSpace(outPath))
            {
                string fullOut = Path.GetFullPath(outPath);
                report.WriteJson(fullOut);
                Assert.True(File.Exists(fullOut), "Expected benchmark JSON output at: " + fullOut);
            }

            Assert.Empty(report.Errors);
            Assert.Equal(10, report.LoadedPageCount);
            Assert.Equal(5, report.Scenarios.Count);
            Assert.Equal(0, report.WaitFrameTimeouts);
            Assert.True(report.RealizedTodoDataGridRows > 0 && report.RealizedTodoDataGridRows < 500,
                $"Expected Todo DataGrid virtualization (<500 realized rows), got {report.RealizedTodoDataGridRows}.");

            foreach (ScenarioBenchmarkResult scenario in report.Scenarios)
            {
                Assert.True(scenario.SampleCount > 0, $"Scenario '{scenario.ScenarioName}' produced 0 samples.");
                Assert.True(scenario.ChecksPassed,
                    $"Scenario '{scenario.ScenarioName}' failed invariant checks: " +
                    string.Join(", ", scenario.Checks.Where(kv => !kv.Value).Select(kv => kv.Key)) + "\n" + table);
                Assert.True(scenario.P95Ms >= 0.0 && scenario.P95Ms < 5000.0,
                    $"Scenario '{scenario.ScenarioName}' P95 out of sanity range: {scenario.P95Ms:F2} ms.");
            }

            ScenarioBenchmarkResult s2 = Assert.Single(report.Scenarios, s => s.ScenarioName.StartsWith("S2:", StringComparison.Ordinal));
            Assert.Equal("S2: Loaded 10-Page Switching", s2.ScenarioName);
            Assert.True(s2.Checks["PageCacheCountIs10"]);
            Assert.True(s2.Checks["ZeroItemsSourceSwaps"]);
            Assert.True(s2.Checks["ZeroResets_NandDppmLinksSettings"]);
            Assert.True(s2.Checks["ZeroScheduleResets"]);
            Assert.True(s2.Checks["ZeroUsageResets"]);
            ScenarioBenchmarkResult s4 = Assert.Single(report.Scenarios, s => s.ScenarioName.StartsWith("S4:", StringComparison.Ordinal));
            Assert.Equal("S4: Loaded 10-Page Theme Switch", s4.ScenarioName);
            Assert.True(s4.Checks["All10PagesLoadedAndPopulated"]);
            Assert.True(s4.Checks["ZeroItemsSourceSwaps"]);
            Assert.True(s4.Checks["ZeroCollectionResets"]);
            Assert.True(s4.Checks["LinksColumnsWatchedAndStable"]);
            Assert.True(s4.Checks["ZeroBusinessRebuilds"]);
            string populatedNote = Assert.Single(s4.Notes, n => n.StartsWith("Populated(10/10):", StringComparison.Ordinal));
            foreach (string token in new[]
            {
                "Overview=", "Nand=", "Bake=", "UsedBlocks=", "Todo=", "Schedule=",
                "Dppm=", "Usage=", "Links=", "Settings=", "WatchedCollections="
            })
            {
                Assert.Contains(token, populatedNote, StringComparison.Ordinal);
            }
            ScenarioBenchmarkResult s5 = Assert.Single(report.Scenarios, s => s.ScenarioName.StartsWith("S5:", StringComparison.Ordinal));
            foreach (string check in new[]
            {
                "RealUsagePipelineRan", "ScanStartedAndActive", "InputApplied", "Todo500UnderLoadWithinBudget",
                "RealStaleQueryDiscarded", "StaleOverwriteZero", "HostCloseCancelledActiveOps",
                "PriorUiAndDatabaseStateIntact", "ZeroLingeringTimersAfterClose"
            })
            {
                Assert.True(s5.Checks[check], check);
            }

            if (strictBudgets)
            {
                Assert.True(report.AllBudgetsMet,
                    "One or more §6 engineering budgets failed in strict mode:\n" + table);
            }
        }
    }
}
