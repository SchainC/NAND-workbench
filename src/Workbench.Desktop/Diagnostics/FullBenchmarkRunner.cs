using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Core.Schedule;
using Workbench.Core.Usage.Presentation;
using Workbench.Core.Usage.Storage;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features.Bake;
using Workbench.Desktop.Features.Dppm;
using Workbench.Desktop.Features.Links;
using Workbench.Desktop.Features.Nand;
using Workbench.Desktop.Features.Overview;
using Workbench.Desktop.Features.Schedule;
using Workbench.Desktop.Features.Settings;
using Workbench.Desktop.Features.Todo;
using Workbench.Desktop.Features.Usage;
using Workbench.Desktop.Features.UsedBlocks;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Diagnostics
{
    public sealed class FullBenchmarkOptions
    {
        public RenderMode RenderMode { get; init; } = RenderMode.SoftwareOnly;
        public int LinksWarmup { get; init; } = 3;
        public int LinksSamples { get; init; } = 15;
        public int NavWarmupCycles { get; init; } = 1;
        public int NavCycles { get; init; } = 3;
        public int TodoSeedCount { get; init; } = 500;
        public int TodoFilterWarmup { get; init; } = 3;
        public int TodoFilterSamples { get; init; } = 20;
        public int ThemeWarmup { get; init; } = 2;
        public int ThemeSamples { get; init; } = 14;
        public int BgScanSamples { get; init; } = 15;
        public bool StrictBudgets { get; init; }
    }

    public sealed class ScenarioBenchmarkResult
    {
        public string ScenarioName { get; init; } = string.Empty;
        public int SampleCount { get; init; }
        public double P50Ms { get; init; }
        public double P95Ms { get; init; }
        public double MaxMs { get; init; }
        public double BudgetMs { get; init; }
        public bool BudgetMet => P95Ms <= BudgetMs;
        public bool ChecksPassed => Checks.Count > 0 && Checks.Values.All(v => v);
        public bool Passed => BudgetMet && ChecksPassed;
        public Dictionary<string, bool> Checks { get; init; } = new Dictionary<string, bool>(StringComparer.Ordinal);
        public List<string> Notes { get; init; } = new List<string>();
        public double[] RawSamplesMs { get; init; } = Array.Empty<double>();
    }

    public sealed class FullBenchmarkReport
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public string TimestampUtc { get; init; } = string.Empty;
        public string OsVersion { get; init; } = string.Empty;
        public string DotNetVersion { get; init; } = string.Empty;
        public string DpiScale { get; init; } = string.Empty;
        public string RenderMode { get; init; } = string.Empty;
        public int WpfRenderTier { get; init; }
        public bool IsRemoteSession { get; init; }
        public string StateDirMode { get; init; } = "IsolatedTemp";
        public int LoadedPageCount { get; init; }
        public int TodoSeedCount { get; init; }
        public int LinkSeedCount { get; init; }
        public int RealizedTodoDataGridRows { get; init; }
        public int WaitFrameTimeouts { get; init; }
        public bool StrictBudgets { get; init; }
        public List<ScenarioBenchmarkResult> Scenarios { get; init; } = new List<ScenarioBenchmarkResult>();
        public List<string> Errors { get; init; } = new List<string>();

        public bool AllChecksPassed => Errors.Count == 0 && WaitFrameTimeouts == 0 &&
            Scenarios.Count == 5 && Scenarios.All(s => s.ChecksPassed);
        public bool AllBudgetsMet => Scenarios.Count == 5 && Scenarios.All(s => s.BudgetMet);
        public bool Passed => AllChecksPassed && AllBudgetsMet;

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public void WriteJson(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(path));
            }

            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, ToJson(), Utf8NoBom);
        }

        public string FormatTable()
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== Full 5-Scenario Quantitative Benchmark ===");
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "Env: {0} | .NET {1} | DPI {2} | RenderMode={3} | Tier={4} | RDP={5}",
                OsVersion, DotNetVersion, DpiScale, RenderMode, WpfRenderTier, IsRemoteSession));
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "State: {0} | LoadedPages={1} | Tasks={2} | Links={3} | RealizedTodoRows={4} | WaitFrameTimeouts={5}",
                StateDirMode, LoadedPageCount, TodoSeedCount, LinkSeedCount, RealizedTodoDataGridRows, WaitFrameTimeouts));
            sb.AppendLine();
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0,-40} {1,7} {2,9} {3,9} {4,9} {5,9} {6,7} {7,7}",
                "Scenario", "Samples", "P50(ms)", "P95(ms)", "Max(ms)", "Budget", "Checks", "Pass"));
            sb.AppendLine(new string('-', 104));

            foreach (ScenarioBenchmarkResult s in Scenarios)
            {
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0,-40} {1,7} {2,9:F2} {3,9:F2} {4,9:F2} {5,9:F1} {6,7} {7,7}",
                    s.ScenarioName,
                    s.SampleCount,
                    s.P50Ms,
                    s.P95Ms,
                    s.MaxMs,
                    s.BudgetMs,
                    s.ChecksPassed ? "PASS" : "FAIL",
                    s.Passed ? "PASS" : "FAIL"));
            }

            sb.AppendLine(new string('-', 104));
            foreach (ScenarioBenchmarkResult s in Scenarios)
            {
                if (s.Notes.Count == 0 && s.ChecksPassed)
                {
                    continue;
                }

                string failedChecks = string.Join(", ", s.Checks.Where(kv => !kv.Value).Select(kv => kv.Key));
                if (!string.IsNullOrEmpty(failedChecks))
                {
                    sb.AppendLine($"  [{s.ScenarioName}] FAILED CHECKS: {failedChecks}");
                }
                foreach (string note in s.Notes)
                {
                    sb.AppendLine($"  [{s.ScenarioName}] {note}");
                }
            }

            if (Errors.Count > 0)
            {
                sb.AppendLine("Errors:");
                foreach (string err in Errors)
                {
                    sb.AppendLine("  - " + err);
                }
            }

            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "AllChecksPassed={0} | AllBudgetsMet={1} | FULL_BENCH_PASSED={2}",
                AllChecksPassed, AllBudgetsMet, Passed));
            return sb.ToString();
        }
    }

    public static class FullBenchmarkRunner
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly WorkbenchPageId[] AllPageIds =
        {
            WorkbenchPageId.Overview,
            WorkbenchPageId.Nand,
            WorkbenchPageId.Bake,
            WorkbenchPageId.UsedBlocks,
            WorkbenchPageId.Todo,
            WorkbenchPageId.Schedule,
            WorkbenchPageId.Dppm,
            WorkbenchPageId.Usage,
            WorkbenchPageId.Links,
            WorkbenchPageId.Settings
        };

        public const double LinksHotRefreshBudgetMs = 30.0;
        public const double LoadedPageSwitchBudgetMs = 80.0;
        public const double TodoFilterBudgetMs = 100.0;
        public const double ThemeSwitchBudgetMs = 100.0;
        public const double BackgroundResponsivenessBudgetMs = 100.0;

        public static double ComputeNearestRankPercentile(IReadOnlyList<double> sortedAscending, double percentile)
        {
            if (sortedAscending == null || sortedAscending.Count == 0)
            {
                return 0.0;
            }

            if (percentile <= 0.0)
            {
                return sortedAscending[0];
            }

            if (percentile >= 1.0)
            {
                return sortedAscending[sortedAscending.Count - 1];
            }

            int rank = (int)Math.Ceiling(percentile * sortedAscending.Count);
            int idx = Math.Clamp(rank - 1, 0, sortedAscending.Count - 1);
            return sortedAscending[idx];
        }

        public static FullBenchmarkReport Run(FullBenchmarkOptions? options = null)
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            {
                throw new InvalidOperationException("FullBenchmarkRunner.Run must be called on an STA thread.");
            }

            FullBenchmarkOptions opts = options ?? new FullBenchmarkOptions();
            if (Application.Current == null)
            {
                new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }

            string tempRoot = Path.Combine(Path.GetTempPath(), "wb-m5-full-bench-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);

            RenderMode previousRenderMode = RenderOptions.ProcessRenderMode;
            WorkbenchTheme previousTheme = ThemeResources.CurrentTheme;

            var errors = new List<string>();
            var scenarios = new List<ScenarioBenchmarkResult>(5);
            string dpiScale = "unknown";
            int renderTier = RenderCapability.Tier >> 16;
            int loadedPageCount = 0;
            int realizedTodoRows = 0;
            int seededLinkCount = 0;
            int seededTaskCount = 0;

            WorkbenchServices? services = null;
            MainWindow? window = null;
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            var renderFrames = new RenderFrameWaiter(dispatcher);

            try
            {
                RenderOptions.ProcessRenderMode = opts.RenderMode;
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);

                string claudeDir = Path.Combine(tempRoot, "claude-projects");
                string ubDir = Path.Combine(tempRoot, "used-blocks-data");
                string usageDir = Path.Combine(tempRoot, "usage");
                string nandDir = Path.Combine(tempRoot, "nand-bench");
                Directory.CreateDirectory(claudeDir);
                Directory.CreateDirectory(ubDir);
                Directory.CreateDirectory(usageDir);
                Directory.CreateDirectory(nandDir);

                var usagePipeline = new BenchmarkUsagePipeline();
                var scanner = new BenchmarkClaudeScanner();
                var usedBlocksService = new CancellableDropWrapper(new Workbench.Core.UsedBlocks.UsedBlocksService());
                var scheduleStore = new ScheduleStore(tempRoot);
                services = new WorkbenchServices(
                    new Workbench.Core.Shell.PreferencesStore(tempRoot),
                    new Workbench.Core.Links.LinkStore(tempRoot),
                    Workbench.Core.Links.LinkValidation.Default,
                    new Workbench.Core.Links.LinkLauncher(),
                    new Workbench.Core.Links.LinkLayoutPlanner(),
                    new Workbench.Core.TaskGrid.TaskRowSync(),
                    taskCoordinator: new Workbench.Core.Tasks.TaskStateCoordinator(new Workbench.Core.Tasks.TaskStateStore(tempRoot)),
                    usedBlocksService: usedBlocksService,
                    usedBlocksDialogs: new NoOpUsedBlocksDialogs(),
                    usageStore: usagePipeline,
                    claudeUsageScanner: scanner,
                    usagePresentationEngine: usagePipeline,
                    scheduleStore: scheduleStore);
                services.TaskCoordinator.Load();
                scheduleStore.SaveDraft(ScheduleDocument.Example(DateTime.Today));

                // Seed synthetic Settings roots and a disabled remote source (never probing SMB/network paths)
                services.TaskCoordinator.State.Settings.LogRoots = new List<string> { nandDir, ubDir };
                services.TaskCoordinator.State.Settings.LogRoot = nandDir;
                services.TaskCoordinator.State.Settings.PlanRoot = nandDir;
                RemoteSessionSource.WriteToSettings(services.TaskCoordinator.State.Settings, new[]
                {
                    new RemoteSessionSource
                    {
                        Id = "bench-remote-01",
                        Name = "合成远端来源（禁用）",
                        UncRoot = @"\\bench-disabled.invalid\logs",
                        Enabled = false,
                        SameDirJson = false
                    }
                });
                services.TaskCoordinator.Save();

                // Seed synthetic bookmarks (5 groups x 10 items = 50)
                seededLinkCount = SeedLinks(services.LinkStore, groupCount: 5, itemsPerGroup: 10);

                // Seed synthetic tasks (500 items across buckets, statuses, tags, and kinds)
                seededTaskCount = SeedTasks(services.TaskCoordinator, opts.TodoSeedCount);

                // Seed isolated usage settings and synthetic SQLite records (never touching real Claude history)
                string usageDbPath = Path.Combine(usageDir, "usage.db");
                string usageSettingsPath = Path.Combine(usageDir, "settings.json");
                int seededUsageEvents = SeedUsage(services.UsageStore, usageDbPath, usageSettingsPath, claudeDir);

                // Seed synthetic Claude JSONL files for Scenario 5 background scanning
                const int jsonlFiles = 48;
                const int linesPerFile = 1200;
                SeedClaudeJsonlFixtures(claudeDir, jsonlFiles, linesPerFile);

                // Seed synthetic UsedBlocks files for Scenario 4 population and Scenario 5 drop/cancel checks
                (string ubSampleDir, string ubSampleScript, string ubFakeExcel) = SeedUsedBlocksFixtures(ubDir);

                // Seed synthetic NAND plan JSON + matching session file for NandView warmup
                (string nandPlanPath, string nandDatPath) = SeedNandFixtures(nandDir);

                window = new MainWindow(services)
                {
                    NoTray = true,
                    Width = 1320,
                    Height = 860,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 20,
                    Top = 20,
                    ShowActivated = false
                };
                window.ApplyTheme(WorkbenchTheme.Light, persist: false);
                window.Show();
                PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);
                renderFrames.WaitNextRenderFrame(window);

                DpiScale dpi = VisualTreeHelper.GetDpi(window);
                dpiScale = string.Format(CultureInfo.InvariantCulture, "{0:0.##}x ({1:0.##}y)", dpi.DpiScaleX, dpi.DpiScaleY);

                // Pre-load all 10 real pages once
                var initialPages = new Dictionary<WorkbenchPageId, FrameworkElement>();
                foreach (WorkbenchPageId id in AllPageIds)
                {
                    window.NavigateTo(id);
                    PumpToPriority(dispatcher, DispatcherPriority.Render);
                    initialPages[id] = window.PageCache[id];
                }
                loadedPageCount = window.PageCache.Count;

                OverviewView overview = AssertPage<OverviewView>(window, WorkbenchPageId.Overview);
                NandView nand = AssertPage<NandView>(window, WorkbenchPageId.Nand);
                BakeView bake = AssertPage<BakeView>(window, WorkbenchPageId.Bake);
                UsedBlocksView usedBlocks = AssertPage<UsedBlocksView>(window, WorkbenchPageId.UsedBlocks);
                TodoView todo = AssertPage<TodoView>(window, WorkbenchPageId.Todo);
                ScheduleView schedule = AssertPage<ScheduleView>(window, WorkbenchPageId.Schedule);
                DppmView dppm = AssertPage<DppmView>(window, WorkbenchPageId.Dppm);
                UsageView usage = AssertPage<UsageView>(window, WorkbenchPageId.Usage);
                LinksView links = AssertPage<LinksView>(window, WorkbenchPageId.Links);
                SettingsView settings = AssertPage<SettingsView>(window, WorkbenchPageId.Settings);

                // Wait for Settings local directory probe to finish so no PollTimer lingers
                WaitFor(dispatcher, () => !settings.PollTimer.IsEnabled, "Settings local probe");
                if (settings.Rows.Count < 2 || settings.SourceRows.Count < 1)
                {
                    throw new InvalidOperationException(
                        $"Settings warmup failed: Rows={settings.Rows.Count}, SourceRows={settings.SourceRows.Count}.");
                }

                // Populate NAND with isolated synthetic plan + session and finish recalc before timing loops
                nand.AddSessionPaths(new[] { nandDatPath }, json: nandPlanPath);
                Task recalcTask = nand.StartRecalcAsync();
                WaitFor(
                    dispatcher,
                    () => recalcTask.IsCompleted && !nand.IsRecalculating && nand.SessionRows.Count > 0 && nand.StageRows.Count > 0,
                    "Nand warmup");
                recalcTask.GetAwaiter().GetResult();
                if (nand.SessionRows.Count <= 0 || nand.StageRows.Count <= 0 || nand.Timing == null)
                {
                    throw new InvalidOperationException(
                        $"Nand warmup failed: Sessions={nand.SessionRows.Count}, Stages={nand.StageRows.Count}, Timing={(nand.Timing != null ? "ok" : "null")}.");
                }

                // Populate Bake synchronously with synthetic lot sample
                bake.BakeSample.Text = "BENCH-LOT-01";
                if (!IsBakeReady(bake))
                {
                    throw new InvalidOperationException(
                        $"Bake warmup failed: CurrentBake={(bake.CurrentBake != null)}, CurrentDue={bake.CurrentDue.HasValue}, " +
                        $"CanSave={bake.CanSaveReminder}, Preview='{bake.LastPreviewText}', Error='{bake.LastValidationError}'.");
                }

                // Populate DPPM with 3 synthetic batches
                foreach ((string total, string defective, string target, string confidence) in new[]
                {
                    ("301566", "48", "500", "60"),
                    ("250000", "12", "500", "95"),
                    ("180000", "5", "500", "95")
                })
                {
                    dppm.DppmTotal.Text = total;
                    dppm.DppmDefective.Text = defective;
                    dppm.DppmTarget.Text = target;
                    dppm.DppmConfidence.Text = confidence;
                    dppm.AddToBatch();
                }
                if (dppm.Rows.Count < 3 || dppm.Summary == null || !string.IsNullOrEmpty(dppm.Summary.Error))
                {
                    throw new InvalidOperationException(
                        $"Dppm warmup failed: Rows={dppm.Rows.Count}, SummaryError='{dppm.Summary?.Error}'.");
                }

                // Populate UsedBlocks grids lightly with isolated synthetic temp paths
                usedBlocks.ViewModel.SetExcelPath(ubFakeExcel);
                usedBlocks.ViewModel.AddDataPaths(new[] { ubSampleDir });
                usedBlocks.ViewModel.AddScriptFiles(new[] { ubSampleScript });
                usage.ViewModel.SetRange(UsageRangeNames.Days7);
                usage.RefreshPage();
                WaitFor(dispatcher, () => !usage.IsQueryLoading && usage.ViewModel.DetailRows.Count > 0, "Usage warmup");

                // Scenario 1: 50 Bookmarks (5 groups x 10 items, 3 columns) Hot Refresh
                scenarios.Add(RunScenario1LinksHotRefresh(window, links, dispatcher, renderFrames, opts, seededLinkCount));

                // Scenario 2: Loaded 10-Page Switching
                scenarios.Add(RunScenario2LoadedPageSwitching(
                    window, overview, nand, usedBlocks, todo, schedule, dppm, usage, links, settings,
                    initialPages, dispatcher, renderFrames, opts));

                // Scenario 3: 500 Todo Items Filtering + Virtualization
                ScenarioBenchmarkResult s3 = RunScenario3TodoFiltering(
                    window, todo, dispatcher, renderFrames, opts, seededTaskCount, out realizedTodoRows);
                scenarios.Add(s3);

                // Scenario 4: Loaded 10-Page Theme Switch (Light <-> Dark)
                scenarios.Add(RunScenario4ThemeSwitch(
                    window, overview, nand, bake, usedBlocks, todo, schedule, dppm, usage, links, settings,
                    dispatcher, renderFrames, opts, seededUsageEvents));

                // Scenario 5: Background Scan / Import UI Responsiveness + Cancellation + Teardown
                ScenarioBenchmarkResult s5 = RunScenario5BackgroundResponsiveness(
                    window, todo, links, usage, usedBlocks, scanner, usagePipeline, usedBlocksService,
                    claudeDir, ubDir, dispatcher, renderFrames, opts, seededTaskCount, jsonlFiles, linesPerFile);
                scenarios.Add(s5);
            }
            catch (Exception ex)
            {
                errors.Add(ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (window != null)
                {
                    try { window.ForceClose(); } catch { }
                    try { PumpToPriority(dispatcher, DispatcherPriority.Background); } catch { }
                }

                services?.Dispose();

                try { ThemeResources.ApplyGlobalTheme(previousTheme); } catch { }
                try { RenderOptions.ProcessRenderMode = previousRenderMode; } catch { }

                TryDeleteDirectory(tempRoot);
            }

            return new FullBenchmarkReport
            {
                TimestampUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                OsVersion = Environment.OSVersion.VersionString,
                DotNetVersion = Environment.Version.ToString(),
                DpiScale = dpiScale,
                RenderMode = opts.RenderMode.ToString(),
                WpfRenderTier = renderTier,
                IsRemoteSession = SystemParameters.IsRemoteSession,
                StateDirMode = "IsolatedTemp",
                LoadedPageCount = loadedPageCount,
                TodoSeedCount = seededTaskCount,
                LinkSeedCount = seededLinkCount,
                RealizedTodoDataGridRows = realizedTodoRows,
                WaitFrameTimeouts = renderFrames.Timeouts,
                StrictBudgets = opts.StrictBudgets,
                Scenarios = scenarios,
                Errors = errors
            };
        }

        private static ScenarioBenchmarkResult RunScenario1LinksHotRefresh(
            MainWindow window,
            LinksView links,
            Dispatcher dispatcher,
            RenderFrameWaiter renderFrames,
            FullBenchmarkOptions opts,
            int seededLinkCount)
        {
            window.NavigateTo(WorkbenchPageId.Links);
            links.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);
            renderFrames.WaitNextRenderFrame(window);

            long genBefore = links.ViewModel.LayoutGeneration;
            IEnumerable<LinkColumnView>? vmSourceBefore = links.ViewModel.ColumnsItemsSource;
            object? hostSourceBefore = links.ColumnsHost.ItemsSource;
            LinkLayoutResult? layoutBefore = links.ViewModel.LastLayout;
            DependencyObject? col0Before = links.ColumnsHost.ItemContainerGenerator.ContainerFromIndex(0);

            int warmup = Math.Max(0, opts.LinksWarmup);
            int sampleCount = Math.Max(1, opts.LinksSamples);
            var layoutSamples = new List<double>(sampleCount);
            var frameSamples = new List<double>(sampleCount);
            bool zeroRebuild = true;
            bool containerReused = col0Before != null;

            for (int i = 0; i < warmup + sampleCount; i++)
            {
                long start = Stopwatch.GetTimestamp();
                window.RefreshActivePage();
                links.UpdateLayout();
                PumpToPriority(dispatcher, DispatcherPriority.Render);
                long layoutDone = Stopwatch.GetTimestamp();
                renderFrames.WaitNextRenderFrame(window);
                long frameDone = Stopwatch.GetTimestamp();

                if (links.ViewModel.LayoutGeneration != genBefore ||
                    !ReferenceEquals(links.ViewModel.ColumnsItemsSource, vmSourceBefore) ||
                    !ReferenceEquals(links.ColumnsHost.ItemsSource, hostSourceBefore) ||
                    !ReferenceEquals(links.ViewModel.LastLayout, layoutBefore))
                {
                    zeroRebuild = false;
                }

                DependencyObject? col0Now = links.ColumnsHost.ItemContainerGenerator.ContainerFromIndex(0);
                if (col0Before == null || !ReferenceEquals(col0Before, col0Now))
                {
                    containerReused = false;
                }

                if (i >= warmup)
                {
                    layoutSamples.Add(ElapsedMs(start, layoutDone));
                    frameSamples.Add(ElapsedMs(start, frameDone));
                }
            }

            (double p50, double p95, double max) = Summarize(layoutSamples);
            (double fp50, double fp95, double fmax) = Summarize(frameSamples);

            var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["Seeded50Bookmarks"] = links.ViewModel.Items.Count == seededLinkCount && seededLinkCount == 50,
                ["FiveGroupsLoaded"] = links.ViewModel.LastLayout != null &&
                                       links.ViewModel.LastLayout.Columns.Sum(c => c.Cards.Count) == 5,
                ["ThreeColumnsActive"] = links.ViewModel.LastAvailableColumns == 3 && links.ViewModel.ActualColumns == 3,
                ["ZeroRebuildLayoutGeneration"] = zeroRebuild,
                ["ContainerReused"] = containerReused
            };

            var notes = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture,
                    "VisibleFrame: P50={0:F2}ms P95={1:F2}ms Max={2:F2}ms (layout-ready reported above)", fp50, fp95, fmax),
                string.Format(CultureInfo.InvariantCulture,
                    "LayoutGen={0}->{1}, AvailableCols={2}, ActualCols={3}, ViewportWidth={4:F1}",
                    genBefore, links.ViewModel.LayoutGeneration,
                    links.ViewModel.LastAvailableColumns, links.ViewModel.ActualColumns, links.ViewModel.ViewportWidth)
            };

            return new ScenarioBenchmarkResult
            {
                ScenarioName = "S1: 50 Bookmarks Hot Refresh",
                SampleCount = layoutSamples.Count,
                P50Ms = p50,
                P95Ms = p95,
                MaxMs = max,
                BudgetMs = LinksHotRefreshBudgetMs,
                Checks = checks,
                Notes = notes,
                RawSamplesMs = layoutSamples.Select(v => Math.Round(v, 3)).ToArray()
            };
        }

        private static ScenarioBenchmarkResult RunScenario2LoadedPageSwitching(
            MainWindow window,
            OverviewView overview,
            NandView nand,
            UsedBlocksView usedBlocks,
            TodoView todo,
            ScheduleView schedule,
            DppmView dppm,
            UsageView usage,
            LinksView links,
            SettingsView settings,
            Dictionary<WorkbenchPageId, FrameworkElement> initialPages,
            Dispatcher dispatcher,
            RenderFrameWaiter renderFrames,
            FullBenchmarkOptions opts)
        {
            object? ovPrimarySrc = overview.PrimaryGrid.ItemsSource;
            object? ovSecondarySrc = overview.SecondaryGrid.ItemsSource;
            object? nandSessionSrc = nand.NandSessionGrid.ItemsSource;
            object? nandStageSrc = nand.NandStageGrid.ItemsSource;
            object? ubDataSrc = usedBlocks.UsedBlocksDataGrid.ItemsSource;
            object? ubScriptsSrc = usedBlocks.UsedBlocksScriptsGrid.ItemsSource;
            object? ubChangesSrc = usedBlocks.UsedBlocksChangesGrid.ItemsSource;
            object? ubCasesSrc = usedBlocks.UsedBlocksCasesGrid.ItemsSource;
            object? ubLegendSrc = usedBlocks.UsedBlocksLegendGrid.ItemsSource;
            object? todoSrc = todo.PrimaryGrid.ItemsSource;
            object? scheduleSrc = schedule.ScheduleGridControl.ItemsSource;
            object? dppmSrc = dppm.DppmGrid.ItemsSource;
            object? usageSrc = usage.UsageGrid.ItemsSource;
            object? linksSrc = links.ColumnsHost.ItemsSource;
            object? settingsRootSrc = settings.SettingsRootGrid.ItemsSource;
            object? settingsSourceSrc = settings.SettingsSourceGrid.ItemsSource;

            var ovTodoUbWatchers = AttachResetWatchers(
                ovPrimarySrc,
                ovSecondarySrc,
                todoSrc,
                ubDataSrc,
                ubScriptsSrc,
                ubChangesSrc,
                ubCasesSrc,
                ubLegendSrc);
            var scheduleWatchers = AttachResetWatchers(scheduleSrc);
            var usageWatchers = AttachResetWatchers(usageSrc);
            ICollectionView? linksDefaultView = linksSrc != null ? CollectionViewSource.GetDefaultView(linksSrc) : null;
            var linksWatchers = AttachResetWatchers(links.ColumnsHost.Items, linksDefaultView, linksSrc);
            var nandDppmLinksSettingsWatchers = AttachResetWatchers(
                nandSessionSrc,
                nandStageSrc,
                dppmSrc,
                links.ColumnsHost.Items,
                linksDefaultView,
                linksSrc,
                settingsRootSrc,
                settingsSourceSrc);

            int warmupCycles = Math.Max(0, opts.NavWarmupCycles);
            int cycles = Math.Max(1, opts.NavCycles);
            var samples = new List<double>(cycles * AllPageIds.Length);
            var frameSamples = new List<double>(cycles * AllPageIds.Length);
            var perPageMs = AllPageIds.ToDictionary(id => id, _ => new List<double>(cycles));
            bool zeroNewPages = true;
            bool zeroSourceSwaps = true;
            int linksWatchedCount = linksWatchers.AttachedCount;
            int nandDppmLinksSettingsWatchedCount = nandDppmLinksSettingsWatchers.AttachedCount;

            try
            {
                // Start on Settings so the first transition to Overview is a real switch.
                window.NavigateTo(WorkbenchPageId.Settings);
                PumpToPriority(dispatcher, DispatcherPriority.Render);

                for (int c = 0; c < warmupCycles + cycles; c++)
                {
                    foreach (WorkbenchPageId target in AllPageIds)
                    {
                        long start = Stopwatch.GetTimestamp();
                        window.NavigateTo(target);
                        if (window.ActivePageView != null) window.ActivePageView.UpdateLayout();
                        PumpToPriority(dispatcher, DispatcherPriority.Render);
                        long layoutDone = Stopwatch.GetTimestamp();
                        renderFrames.WaitNextRenderFrame(window);
                        long frameDone = Stopwatch.GetTimestamp();

                        if (window.PageCache.Count != AllPageIds.Length ||
                            !ReferenceEquals(window.PageCache[target], initialPages[target]))
                        {
                            zeroNewPages = false;
                        }

                        if (!ReferenceEquals(ovPrimarySrc, overview.PrimaryGrid.ItemsSource) ||
                            !ReferenceEquals(ovSecondarySrc, overview.SecondaryGrid.ItemsSource) ||
                            !ReferenceEquals(nandSessionSrc, nand.NandSessionGrid.ItemsSource) ||
                            !ReferenceEquals(nandStageSrc, nand.NandStageGrid.ItemsSource) ||
                            !ReferenceEquals(ubDataSrc, usedBlocks.UsedBlocksDataGrid.ItemsSource) ||
                            !ReferenceEquals(ubScriptsSrc, usedBlocks.UsedBlocksScriptsGrid.ItemsSource) ||
                            !ReferenceEquals(ubChangesSrc, usedBlocks.UsedBlocksChangesGrid.ItemsSource) ||
                            !ReferenceEquals(ubCasesSrc, usedBlocks.UsedBlocksCasesGrid.ItemsSource) ||
                            !ReferenceEquals(ubLegendSrc, usedBlocks.UsedBlocksLegendGrid.ItemsSource) ||
                            !ReferenceEquals(todoSrc, todo.PrimaryGrid.ItemsSource) ||
                            !ReferenceEquals(scheduleSrc, schedule.ScheduleGridControl.ItemsSource) ||
                            !ReferenceEquals(dppmSrc, dppm.DppmGrid.ItemsSource) ||
                            !ReferenceEquals(usageSrc, usage.UsageGrid.ItemsSource) ||
                            !ReferenceEquals(linksSrc, links.ColumnsHost.ItemsSource) ||
                            !ReferenceEquals(settingsRootSrc, settings.SettingsRootGrid.ItemsSource) ||
                            !ReferenceEquals(settingsSourceSrc, settings.SettingsSourceGrid.ItemsSource))
                        {
                            zeroSourceSwaps = false;
                        }

                        if (c >= warmupCycles)
                        {
                            double elapsed = ElapsedMs(start, layoutDone);
                            samples.Add(elapsed);
                            perPageMs[target].Add(elapsed);
                            frameSamples.Add(ElapsedMs(start, frameDone));
                        }
                    }
                }
            }
            finally
            {
                ovTodoUbWatchers.Dispose();
                scheduleWatchers.Dispose();
                usageWatchers.Dispose();
                linksWatchers.Dispose();
                nandDppmLinksSettingsWatchers.Dispose();
            }

            (double p50, double p95, double max) = Summarize(samples);
            (double fp50, double fp95, double fmax) = Summarize(frameSamples);

            string perPageSummary = string.Join(", ", AllPageIds.Select(id =>
            {
                (double pp50, _, double pmax) = Summarize(perPageMs[id]);
                return string.Format(CultureInfo.InvariantCulture, "{0}={1:F1}/{2:F1}ms", id, pp50, pmax);
            }));

            var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["PageCacheCountIs10"] = window.PageCache.Count == 10,
                ["ZeroNewPageInstantiations"] = zeroNewPages &&
                    AllPageIds.All(id => window.PageCache.TryGetValue(id, out FrameworkElement? el) && ReferenceEquals(el, initialPages[id])),
                ["ZeroItemsSourceSwaps"] = zeroSourceSwaps,
                ["ZeroResets_OverviewTodoUsedBlocks"] = ovTodoUbWatchers.ResetCount == 0,
                ["ZeroResets_NandDppmLinksSettings"] =
                    nandDppmLinksSettingsWatchedCount >= 6 &&
                    linksWatchedCount > 0 &&
                    nandDppmLinksSettingsWatchers.ResetCount == 0 &&
                    linksWatchers.ResetCount == 0,
                ["ZeroScheduleResets"] = scheduleWatchers.ResetCount == 0,
                ["ZeroUsageResets"] = usageWatchers.ResetCount == 0
            };

            var notes = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture,
                    "VisibleFrame: P50={0:F2}ms P95={1:F2}ms Max={2:F2}ms | Resets(Ov/Todo/UB)={3}, Resets(Nand/Dppm/Links/Set)={4}(watched={5}), ScheduleResets={6}, UsageResets={7}",
                    fp50, fp95, fmax, ovTodoUbWatchers.ResetCount,
                    nandDppmLinksSettingsWatchers.ResetCount, nandDppmLinksSettingsWatchedCount,
                    scheduleWatchers.ResetCount, usageWatchers.ResetCount),
                $"PerPage(P50/Max): {perPageSummary}"
            };
            if (usageWatchers.ResetCount > 0)
            {
                notes.Add($"Finding: UsageView fired {usageWatchers.ResetCount} CollectionChanged.Reset events during warm visits (UsageView.SetPageVisible->QueryPage->DetailRows.ReplaceAll).");
            }

            return new ScenarioBenchmarkResult
            {
                ScenarioName = "S2: Loaded 10-Page Switching",
                SampleCount = samples.Count,
                P50Ms = p50,
                P95Ms = p95,
                MaxMs = max,
                BudgetMs = LoadedPageSwitchBudgetMs,
                Checks = checks,
                Notes = notes,
                RawSamplesMs = samples.Select(v => Math.Round(v, 3)).ToArray()
            };
        }

        private static ScenarioBenchmarkResult RunScenario3TodoFiltering(
            MainWindow window,
            TodoView todo,
            Dispatcher dispatcher,
            RenderFrameWaiter renderFrames,
            FullBenchmarkOptions opts,
            int seededTaskCount,
            out int realizedRows)
        {
            window.NavigateTo(WorkbenchPageId.Todo);
            todo.SetFilter(TaskFilterBucket.All);
            todo.TodoSearch.Text = string.Empty;
            todo.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);
            renderFrames.WaitNextRenderFrame(window);

            int totalUnfiltered = todo.PrimaryRows.Count;
            object? sourceBefore = todo.PrimaryGrid.ItemsSource;
            bool isVirtualizing = VirtualizingPanel.GetIsVirtualizing(todo.PrimaryGrid);
            bool rowVirtualizationEnabled = todo.PrimaryGrid.EnableRowVirtualization;

            // Measure virtualization container count on standard viewport height (window.Height = 860)
            realizedRows = CountVisualDescendants<DataGridRow>(todo.PrimaryGrid);

            string[] queries = { "性能", "Alpha", "NAND", "回归", "不存在关键词XYZ", string.Empty };
            int warmup = Math.Max(0, opts.TodoFilterWarmup);
            int sampleCount = Math.Max(1, opts.TodoFilterSamples);
            var samples = new List<double>(sampleCount);
            var frameSamples = new List<double>(sampleCount);
            bool zeroSourceSwap = true;
            var distinctCounts = new HashSet<int>();

            for (int i = 0; i < warmup + sampleCount; i++)
            {
                string nextQuery = queries[i % queries.Length];
                long start = Stopwatch.GetTimestamp();
                todo.TodoSearch.Text = nextQuery;
                todo.UpdateLayout();
                PumpToPriority(dispatcher, DispatcherPriority.Render);
                long layoutDone = Stopwatch.GetTimestamp();
                renderFrames.WaitNextRenderFrame(window);
                long frameDone = Stopwatch.GetTimestamp();

                if (!ReferenceEquals(sourceBefore, todo.PrimaryGrid.ItemsSource))
                {
                    zeroSourceSwap = false;
                }

                distinctCounts.Add(todo.PrimaryRows.Count);
                if (i >= warmup)
                {
                    samples.Add(ElapsedMs(start, layoutDone));
                    frameSamples.Add(ElapsedMs(start, frameDone));
                }
            }

            // Reset back to full 500 tasks visible for subsequent scenarios
            todo.TodoSearch.Text = string.Empty;
            todo.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.Render);
            renderFrames.WaitNextRenderFrame(window);
            int realizedAfterReset = CountVisualDescendants<DataGridRow>(todo.PrimaryGrid);
            realizedRows = Math.Max(realizedRows, realizedAfterReset);

            (double p50, double p95, double max) = Summarize(samples);
            (double fp50, double fp95, double fmax) = Summarize(frameSamples);

            double gridActualHeight = todo.PrimaryGrid.ActualHeight;
            var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["Seeded500Tasks"] = totalUnfiltered == seededTaskCount && seededTaskCount == 500,
                ["FilterChangedResultSets"] = distinctCounts.Count >= 3,
                ["ZeroItemsSourceSwap"] = zeroSourceSwap,
                ["VirtualizationEnabled"] = isVirtualizing && rowVirtualizationEnabled,
                ["RealizedRowsFarBelow500"] = realizedRows > 0 && realizedRows < 100 && realizedRows < totalUnfiltered
            };

            var notes = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture,
                    "VisibleFrame: P50={0:F2}ms P95={1:F2}ms Max={2:F2}ms", fp50, fp95, fmax),
                string.Format(CultureInfo.InvariantCulture,
                    "Virtualization: RealizedRows={0}/{1}, GridHeight={2:F1}px, WindowHeight={3:F1}px, DistinctFilterCounts=[{4}]",
                    realizedRows, totalUnfiltered, gridActualHeight, window.ActualHeight,
                    string.Join(",", distinctCounts.OrderBy(x => x)))
            };

            return new ScenarioBenchmarkResult
            {
                ScenarioName = "S3: 500 Todo Items Filtering",
                SampleCount = samples.Count,
                P50Ms = p50,
                P95Ms = p95,
                MaxMs = max,
                BudgetMs = TodoFilterBudgetMs,
                Checks = checks,
                Notes = notes,
                RawSamplesMs = samples.Select(v => Math.Round(v, 3)).ToArray()
            };
        }

        private static ScenarioBenchmarkResult RunScenario4ThemeSwitch(
            MainWindow window,
            OverviewView overview,
            NandView nand,
            BakeView bake,
            UsedBlocksView usedBlocks,
            TodoView todo,
            ScheduleView schedule,
            DppmView dppm,
            UsageView usage,
            LinksView links,
            SettingsView settings,
            Dispatcher dispatcher,
            RenderFrameWaiter renderFrames,
            FullBenchmarkOptions opts,
            int seededUsageEvents)
        {
            // Keep Overview populated and active so theme color change is directly observable.
            window.NavigateTo(WorkbenchPageId.Overview);
            window.ApplyTheme(WorkbenchTheme.Light, persist: false);
            window.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);
            renderFrames.WaitNextRenderFrame(window);

            Color lightCanvas = TryReadBrushColor(window, "Brush.Canvas");

            object? ovPrimarySrc = overview.PrimaryGrid.ItemsSource;
            object? ovSecondarySrc = overview.SecondaryGrid.ItemsSource;
            object? nandSessionSrc = nand.NandSessionGrid.ItemsSource;
            object? nandStageSrc = nand.NandStageGrid.ItemsSource;
            object? ubDataSrc = usedBlocks.UsedBlocksDataGrid.ItemsSource;
            object? ubScriptsSrc = usedBlocks.UsedBlocksScriptsGrid.ItemsSource;
            object? ubChangesSrc = usedBlocks.UsedBlocksChangesGrid.ItemsSource;
            object? ubCasesSrc = usedBlocks.UsedBlocksCasesGrid.ItemsSource;
            object? ubLegendSrc = usedBlocks.UsedBlocksLegendGrid.ItemsSource;
            object? todoSrc = todo.PrimaryGrid.ItemsSource;
            object? scheduleSrc = schedule.ScheduleGridControl.ItemsSource;
            object? dppmSrc = dppm.DppmGrid.ItemsSource;
            object? usageSrc = usage.UsageGrid.ItemsSource;
            object? linksSrc = links.ColumnsHost.ItemsSource;
            object? settingsRootSrc = settings.SettingsRootGrid.ItemsSource;
            object? settingsSourceSrc = settings.SettingsSourceGrid.ItemsSource;

            long linksGenBefore = links.ViewModel.LayoutGeneration;
            DependencyObject? linksCol0Before = links.ColumnsHost.ItemContainerGenerator.ContainerFromIndex(0);
            int ovRefreshBefore = overview.RefreshCount;
            int todoRefreshBefore = todo.RefreshCount;
            DateTimeOffset? bakeDueBefore = bake.CurrentDue;
            string bakePreviewBefore = bake.LastPreviewText;

            ICollectionView? linksDefaultView = linksSrc != null ? CollectionViewSource.GetDefaultView(linksSrc) : null;
            var linksResetWatchers = AttachResetWatchers(links.ColumnsHost.Items, linksDefaultView, linksSrc);
            var resetWatchers = AttachResetWatchers(
                ovPrimarySrc,
                ovSecondarySrc,
                nandSessionSrc,
                nandStageSrc,
                bake.BakeFixedTemp.Items,
                bake.BakeFixedCondition.Items,
                ubDataSrc,
                ubScriptsSrc,
                ubChangesSrc,
                ubCasesSrc,
                ubLegendSrc,
                todoSrc,
                scheduleSrc,
                dppmSrc,
                usageSrc,
                links.ColumnsHost.Items,
                linksDefaultView,
                linksSrc,
                settingsRootSrc,
                settingsSourceSrc);

            int warmup = Math.Max(0, opts.ThemeWarmup);
            int sampleCount = Math.Max(2, opts.ThemeSamples);
            var samples = new List<double>(sampleCount);
            var frameSamples = new List<double>(sampleCount);
            bool zeroSourceSwaps = true;
            bool darkCanvasChanged = false;
            bool linksCol0Stable = linksCol0Before != null;
            int linksWatchedCount = linksResetWatchers.AttachedCount;
            int watchedCollectionCount = resetWatchers.AttachedCount;

            try
            {
                for (int i = 0; i < warmup + sampleCount; i++)
                {
                    WorkbenchTheme next = window.CurrentTheme == WorkbenchTheme.Light
                        ? WorkbenchTheme.Dark
                        : WorkbenchTheme.Light;

                    long start = Stopwatch.GetTimestamp();
                    window.ApplyTheme(next, persist: false);
                    window.UpdateLayout();
                    PumpToPriority(dispatcher, DispatcherPriority.Render);
                    long layoutDone = Stopwatch.GetTimestamp();
                    renderFrames.WaitNextRenderFrame(window);
                    long frameDone = Stopwatch.GetTimestamp();

                    if (next == WorkbenchTheme.Dark)
                    {
                        Color darkCanvas = TryReadBrushColor(window, "Brush.Canvas");
                        if (darkCanvas != lightCanvas) darkCanvasChanged = true;
                    }

                    if (!ReferenceEquals(ovPrimarySrc, overview.PrimaryGrid.ItemsSource) ||
                        !ReferenceEquals(ovSecondarySrc, overview.SecondaryGrid.ItemsSource) ||
                        !ReferenceEquals(nandSessionSrc, nand.NandSessionGrid.ItemsSource) ||
                        !ReferenceEquals(nandStageSrc, nand.NandStageGrid.ItemsSource) ||
                        !ReferenceEquals(ubDataSrc, usedBlocks.UsedBlocksDataGrid.ItemsSource) ||
                        !ReferenceEquals(ubScriptsSrc, usedBlocks.UsedBlocksScriptsGrid.ItemsSource) ||
                        !ReferenceEquals(ubChangesSrc, usedBlocks.UsedBlocksChangesGrid.ItemsSource) ||
                        !ReferenceEquals(ubCasesSrc, usedBlocks.UsedBlocksCasesGrid.ItemsSource) ||
                        !ReferenceEquals(ubLegendSrc, usedBlocks.UsedBlocksLegendGrid.ItemsSource) ||
                        !ReferenceEquals(todoSrc, todo.PrimaryGrid.ItemsSource) ||
                        !ReferenceEquals(scheduleSrc, schedule.ScheduleGridControl.ItemsSource) ||
                        !ReferenceEquals(dppmSrc, dppm.DppmGrid.ItemsSource) ||
                        !ReferenceEquals(usageSrc, usage.UsageGrid.ItemsSource) ||
                        !ReferenceEquals(linksSrc, links.ColumnsHost.ItemsSource) ||
                        !ReferenceEquals(settingsRootSrc, settings.SettingsRootGrid.ItemsSource) ||
                        !ReferenceEquals(settingsSourceSrc, settings.SettingsSourceGrid.ItemsSource))
                    {
                        zeroSourceSwaps = false;
                    }

                    DependencyObject? linksCol0Now = links.ColumnsHost.ItemContainerGenerator.ContainerFromIndex(0);
                    if (linksCol0Before == null || !ReferenceEquals(linksCol0Before, linksCol0Now))
                    {
                        linksCol0Stable = false;
                    }

                    if (i >= warmup)
                    {
                        samples.Add(ElapsedMs(start, layoutDone));
                        frameSamples.Add(ElapsedMs(start, frameDone));
                    }
                }
            }
            finally
            {
                linksResetWatchers.Dispose();
                resetWatchers.Dispose();
                window.ApplyTheme(WorkbenchTheme.Light, persist: false);
                PumpToPriority(dispatcher, DispatcherPriority.Render);
            }

            (double p50, double p95, double max) = Summarize(samples);
            (double fp50, double fp95, double fmax) = Summarize(frameSamples);

            bool bakeReady = IsBakeReady(bake);
            bool allPopulated =
                (overview.PrimaryRows.Count + overview.SecondaryRows.Count) > 0 &&
                nand.SessionRows.Count > 0 &&
                nand.StageRows.Count > 0 &&
                nand.Timing != null &&
                bakeReady &&
                usedBlocks.ViewModel.DataItems.Count > 0 &&
                usedBlocks.ViewModel.Jobs.Count > 0 &&
                todo.PrimaryRows.Count == 500 &&
                schedule.Lines.Count > 0 &&
                dppm.Rows.Count >= 3 &&
                dppm.Summary != null &&
                string.IsNullOrEmpty(dppm.Summary.Error) &&
                usage.ViewModel.DetailRows.Count > 0 &&
                links.ViewModel.Items.Count == 50 &&
                links.ColumnsHost.Items.Count > 0 &&
                settings.Rows.Count >= 2 &&
                settings.SourceRows.Count >= 1;

            bool linksColumnsStable =
                linksWatchedCount > 0 &&
                linksResetWatchers.ResetCount == 0 &&
                ReferenceEquals(linksSrc, links.ColumnsHost.ItemsSource) &&
                linksCol0Stable &&
                links.ViewModel.LayoutGeneration == linksGenBefore;

            bool bakeStable =
                bakeReady &&
                bake.CurrentDue == bakeDueBefore &&
                string.Equals(bake.LastPreviewText, bakePreviewBefore, StringComparison.Ordinal);

            var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["All10PagesLoadedAndPopulated"] = window.PageCache.Count == 10 && allPopulated,
                ["ThemeColorActuallyChanged"] = darkCanvasChanged,
                ["ZeroItemsSourceSwaps"] = zeroSourceSwaps,
                ["ZeroCollectionResets"] = watchedCollectionCount >= 16 && resetWatchers.ResetCount == 0,
                ["LinksColumnsWatchedAndStable"] = linksColumnsStable,
                ["ZeroBusinessRebuilds"] =
                    links.ViewModel.LayoutGeneration == linksGenBefore &&
                    overview.RefreshCount == ovRefreshBefore &&
                    todo.RefreshCount == todoRefreshBefore &&
                    bakeStable
            };

            var notes = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture,
                    "VisibleFrame: P50={0:F2}ms P95={1:F2}ms Max={2:F2}ms | Resets={3}", fp50, fp95, fmax, resetWatchers.ResetCount),
                string.Format(CultureInfo.InvariantCulture,
                    "Populated(10/10): Overview={0}+{1}, Nand={2}s/{3}st, Bake=ready({4}), UsedBlocks={5}data/{6}jobs, Todo={7}, Schedule={8}, Dppm={9}, Usage={10}(seeded={11}), Links={12}({13}cols), Settings={14}roots/{15}sources | WatchedCollections={16}",
                    overview.PrimaryRows.Count, overview.SecondaryRows.Count,
                    nand.SessionRows.Count, nand.StageRows.Count,
                    bake.CurrentBake?.Sample ?? string.Empty,
                    usedBlocks.ViewModel.DataItems.Count, usedBlocks.ViewModel.Jobs.Count,
                    todo.PrimaryRows.Count,
                    schedule.Lines.Count,
                    dppm.Rows.Count,
                    usage.ViewModel.DetailRows.Count, seededUsageEvents,
                    links.ViewModel.Items.Count, links.ColumnsHost.Items.Count,
                    settings.Rows.Count, settings.SourceRows.Count,
                    watchedCollectionCount)
            };

            return new ScenarioBenchmarkResult
            {
                ScenarioName = "S4: Loaded 10-Page Theme Switch",
                SampleCount = samples.Count,
                P50Ms = p50,
                P95Ms = p95,
                MaxMs = max,
                BudgetMs = ThemeSwitchBudgetMs,
                Checks = checks,
                Notes = notes,
                RawSamplesMs = samples.Select(v => Math.Round(v, 3)).ToArray()
            };
        }

        private const string StaleModelA = "bench-query-a";
        private const string StaleModelB = "bench-query-b";
        private const double TodoUnderLoadP50BudgetMs = 100.0;

        private static ScenarioBenchmarkResult RunScenario5BackgroundResponsiveness(
            MainWindow window, TodoView todo, LinksView links, UsageView usage, UsedBlocksView usedBlocks,
            BenchmarkClaudeScanner scanner, BenchmarkUsagePipeline pipeline, CancellableDropWrapper usedBlocksService,
            string claudeDir, string ubDir, Dispatcher dispatcher, RenderFrameWaiter renderFrames,
            FullBenchmarkOptions opts, int seededTaskCount, int jsonlFiles, int linesPerFile)
        {
            window.NavigateTo(WorkbenchPageId.Todo);
            todo.SetFilter(TaskFilterBucket.All);
            int performanceMatches = (seededTaskCount + 4) / 5;
            int prefixMatches = (Math.Min(seededTaskCount, 99) + 4) / 5;
            int narrowMatches = (Math.Min(seededTaskCount, 9) + 4) / 5;
            var todoQueries = new (string Query, int Expected)[]
            {
                ("性能", performanceMatches),
                ("性能 基准任务 #00", prefixMatches),
                ("性能 基准任务 #000", narrowMatches),
                ("性能 基准任务 #0001", Math.Min(1, seededTaskCount)),
                ("性能 基准任务 #00010", 0),
                ("性能 基准任务 #0001", Math.Min(1, seededTaskCount)),
                ("性能 基准任务 #000", narrowMatches),
                ("性能 基准任务 #00", prefixMatches),
                ("性能", performanceMatches),
                ("NAND", Enumerable.Range(0, seededTaskCount).Count(i => i % 12 == 0 && i % 5 != 0 && i % 10 != 1)),
                ("Alpha", (seededTaskCount + 8) / 10)
            };
            foreach (var (query, _) in todoQueries)
            {
                todo.TodoSearch.Text = query;
                ApplicationCommands.SelectAll.Execute(null, todo.TodoSearch);
                todo.UpdateLayout();
            }
            todo.TodoSearch.Text = "基准任务";
            todo.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);

            usage.ViewModel.SetApp(UsageAppNames.Claude);
            usage.RefreshPage();
            WaitFor(dispatcher, () => !usage.IsQueryLoading, "Claude page before manual refresh");

            var samples = new List<double>();
            var frameSamples = new List<double>();
            var todoSamples = new List<double>();
            bool inputApplied = true;
            bool todoApplied = true;
            int inputCount = Math.Max(1, opts.BgScanSamples - 1);
            int samplesDuringScan = 0;
            int samplesDuringSave = 0;
            int activeTodoSamples = 0;

            void ApplyInput()
            {
                todo.TodoSearch.Select(0, 0);
                ApplicationCommands.SelectAll.Execute(null, todo.TodoSearch);
                todo.UpdateLayout();
                inputApplied &= todo.TodoSearch.Text.Length > 0 &&
                    todo.TodoSearch.SelectionLength == todo.TodoSearch.Text.Length;
            }

            DispatcherOperation<double>? commitInput = null;
            void OnUsageSnapshotChanged(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (commitInput != null) return;
                // Queue an input while UsageView is applying its snapshot on this dispatcher.
                long queued = Stopwatch.GetTimestamp();
                commitInput = dispatcher.InvokeAsync(() =>
                {
                    ApplyInput();
                    return ElapsedMs(queued, Stopwatch.GetTimestamp());
                }, DispatcherPriority.Input);
            }

            usage.ViewModel.DetailRows.CollectionChanged += OnUsageSnapshotChanged;
            usage.TriggerManualRefresh();
            double commitInputMs;
            try
            {
                WaitFor(dispatcher, () => scanner.ScanEntered.Task.IsCompletedSuccessfully, "first real Claude file scan");
                scanner.ContinueScan.TrySetResult(true);

                int todoIndex = 0;
                for (int i = 0; i < inputCount; i++)
                {
                    if (i == inputCount / 2 || !scanner.ScanInProgress || pipeline.ImportReady.Task.IsCompleted)
                    {
                        WaitFor(dispatcher, () => pipeline.ImportReady.Task.IsCompletedSuccessfully, "real SQLite import ready");
                        pipeline.ContinueImport.TrySetResult(true);
                        WaitFor(dispatcher, () => pipeline.ImportInProgress || pipeline.ImportFinished, "real SQLite import started");
                    }
                    if (pipeline.ImportInProgress) samplesDuringSave++;
                    else if (scanner.ScanInProgress) samplesDuringScan++;

                    long start = Stopwatch.GetTimestamp();
                    dispatcher.Invoke(ApplyInput, DispatcherPriority.Input);
                    samples.Add(ElapsedMs(start, Stopwatch.GetTimestamp()));

                    renderFrames.WaitNextRenderFrame(window);
                    frameSamples.Add(ElapsedMs(start, Stopwatch.GetTimestamp()));

                    // Interleave the searches with input probes while the import is live.
                    while (todoIndex < todoQueries.Length && i >= todoIndex * inputCount / todoQueries.Length)
                    {
                        (string query, int expected) = todoQueries[todoIndex++];
                        if (scanner.ScanInProgress || pipeline.ImportInProgress) activeTodoSamples++;
                        start = Stopwatch.GetTimestamp();
                        dispatcher.Invoke(() =>
                        {
                            todo.TodoSearch.Text = query;
                            todo.UpdateLayout();
                        }, DispatcherPriority.Input);
                        todoSamples.Add(ElapsedMs(start, Stopwatch.GetTimestamp()));
                        todoApplied &= todo.Rows.Count == expected;
                    }
                }

                WaitFor(dispatcher, () => !usage.ViewModel.Busy && !usage.IsQueryLoading &&
                    commitInput?.Task.IsCompletedSuccessfully == true, "Claude import snapshot and queued input");
                commitInputMs = commitInput!.Task.GetAwaiter().GetResult();
            }
            finally
            {
                usage.ViewModel.DetailRows.CollectionChanged -= OnUsageSnapshotChanged;
                scanner.ContinueScan.TrySetResult(true);
                pipeline.ContinueImport.TrySetResult(true);
                todo.TodoSearch.Text = string.Empty;
            }

            window.NavigateTo(WorkbenchPageId.Usage);
            renderFrames.WaitNextRenderFrame(window);
            string dbPath = usage.ViewModel.DbPath;
            int expectedImported = jsonlFiles * linesPerFile;
            var cursors = pipeline.GetCursors(dbPath);
            string newestId = $"msg-{jsonlFiles}-{linesPerFile}";
            long imported = (long)UsageSqliteClient.Query(dbPath,
                "SELECT COUNT(*) AS count FROM usage_events WHERE id LIKE 'msg-%'").Single()["count"]!;
            var newest = UsageSqliteClient.Query(dbPath,
                "SELECT model,input_tokens,output_tokens FROM usage_events WHERE id=?", new object?[] { newestId }).SingleOrDefault();
            bool realUsagePipelineRan =
                pipeline.ImportedRows == expectedImported && imported == expectedImported &&
                newest != null && Equals(newest["model"], "claude-sonnet-4-5") &&
                Equals(newest["input_tokens"], 100L + linesPerFile - 1) &&
                Equals(newest["output_tokens"], 50L + (linesPerFile - 1) % 30) &&
                cursors.Count == jsonlFiles && cursors.All(pair => pair.Value.Offset == new FileInfo(pair.Key).Length) &&
                ReferenceEquals(usage.UsageGrid.ItemsSource, usage.ViewModel.DetailRows) &&
                usage.ViewModel.DetailRows.FirstOrDefault()?.Id == newestId && usage.UsageStatus.Text == "Claude 用量已同步。";

            var priorDatabase = ReadUsageDatabaseState(dbPath);
            bool staleDiscarded = VerifyStaleQueryDiscarded(usage, pipeline, dispatcher, renderFrames, window) &&
                ReadUsageDatabaseState(dbPath) == priorDatabase && UsageDatabaseHasIntegrity(dbPath);

            var (hostCancelled, stateIntact, timersStopped) = VerifyHostCloseCancellation(
                window, links, usage, usedBlocks, scanner, usedBlocksService, claudeDir, ubDir, dispatcher);
            stateIntact &= ReadUsageDatabaseState(dbPath) == priorDatabase && UsageDatabaseHasIntegrity(dbPath);

            bool measuredUnderLoad = samplesDuringScan + samplesDuringSave == samples.Count &&
                (inputCount == 1 || samplesDuringScan > 0) && samplesDuringSave > 0 && activeTodoSamples == todoSamples.Count;
            if (opts.BgScanSamples > 1) samples.Add(commitInputMs);
            (double p50, double p95, double max) = Summarize(samples);
            (double fp50, double fp95, double fmax) = Summarize(frameSamples);
            (double tp50, double tp95, double tmax) = Summarize(todoSamples);
            return new ScenarioBenchmarkResult
            {
                ScenarioName = "S5: Bg Scan UI Responsiveness",
                SampleCount = samples.Count,
                P50Ms = p50,
                P95Ms = p95,
                MaxMs = max,
                BudgetMs = BackgroundResponsivenessBudgetMs,
                Checks = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    ["RealUsagePipelineRan"] = realUsagePipelineRan,
                    ["ScanStartedAndActive"] = measuredUnderLoad,
                    ["InputApplied"] = inputApplied,
                    ["Todo500UnderLoadWithinBudget"] = todoApplied && tp50 <= TodoUnderLoadP50BudgetMs,
                    ["RealStaleQueryDiscarded"] = staleDiscarded,
                    ["StaleOverwriteZero"] = staleDiscarded,
                    ["HostCloseCancelledActiveOps"] = hostCancelled,
                    ["PriorUiAndDatabaseStateIntact"] = stateIntact,
                    ["ZeroLingeringTimersAfterClose"] = timersStopped
                },
                Notes = new List<string>
                {
                    FormattableString.Invariant(
                        $"RenderTick: P50={fp50:F2}ms P95={fp95:F2}ms Max={fmax:F2}ms | SnapshotCommitInput={commitInputMs:F2}ms"),
                    FormattableString.Invariant(
                        $"Todo500FilterUnderLoad: P50={tp50:F2}ms P95={tp95:F2}ms Max={tmax:F2}ms P50Budget={TodoUnderLoadP50BudgetMs:F0}ms"),
                    $"ClaudeImport: Files={cursors.Count}, CommittedRows={imported}, InputDuringScan={samplesDuringScan}, " +
                        $"InputDuringSave={samplesDuringSave}, TodoDuringImport={activeTodoSamples}/{todoSamples.Count}, " +
                        $"StaleOverwrites={(staleDiscarded ? "0" : "detected")}"
                },
                RawSamplesMs = samples.Select(v => Math.Round(v, 3)).ToArray()
            };
        }

        private static bool VerifyStaleQueryDiscarded(
            UsageView usage, BenchmarkUsagePipeline pipeline, Dispatcher dispatcher, RenderFrameWaiter renderFrames, Window window)
        {
            usage.ViewModel.SetRange(UsageRangeNames.Days7);
            usage.ViewModel.Query.Model = StaleModelA;
            usage.ViewModel.MetricKey = UsageMetricKeys.Requests;
            usage.ViewModel.Status = "S5 query A";
            usage.RefreshPage();
            CancellationToken oldQueryToken = GetPrivateField<CancellationTokenSource>(usage, "_queryCts")!.Token;
            try
            {
                WaitFor(dispatcher, () => pipeline.StaleResultReady.Task.IsCompletedSuccessfully, "query A waiting to publish");
                usage.ViewModel.SetRange(UsageRangeNames.Days30);
                usage.ViewModel.Query.Model = StaleModelB;
                usage.ViewModel.MetricKey = UsageMetricKeys.Tokens;
                usage.ViewModel.Status = "S5 query B";
                usage.RefreshPage();
                WaitFor(dispatcher, () => !usage.IsQueryLoading, "query B applied while A is blocked");
                renderFrames.WaitNextRenderFrame(window);

                var before = CaptureUsageUi(usage);
                UsagePresentationSnapshot snapshot = usage.ViewModel.Snapshot;
                bool renderedB = snapshot.Range == UsageRangeNames.Days30 &&
                    before.Range == "近 30 天" && before.Title == "Token 总量 · 按天" &&
                    before.Model == StaleModelB && before.Status == "S5 query B" &&
                    usage.UsageGrid.Items.Cast<UsageFormattedDetailRow>()
                        .Select(row => (row.Id, row.Model, row.RawRow.InputTokens, row.RawRow.OutputTokens))
                        .SequenceEqual(new[] { ("bench-msg-0002", StaleModelB, (long?)1037, (long?)269) });

                pipeline.ReleaseStaleResult.TrySetResult(true);
                // RunQueryLoadAsync disposes its CTS after its dispatcher callback has returned.
                WaitFor(dispatcher, () => IsTokenSourceDisposed(oldQueryToken), "discarded query A dispatcher callback");
                renderFrames.WaitNextRenderFrame(window);
                return renderedB && oldQueryToken.IsCancellationRequested &&
                    pipeline.StaleRows.SequenceEqual(new[] { "bench-msg-0001" }) &&
                    ReferenceEquals(snapshot, usage.ViewModel.Snapshot) && CaptureUsageUi(usage) == before;
            }
            finally
            {
                pipeline.ReleaseStaleResult.TrySetResult(true);
            }
        }

        private static (bool Cancelled, bool StateIntact, bool TimersStopped) VerifyHostCloseCancellation(
            MainWindow window, LinksView links, UsageView usage, UsedBlocksView usedBlocks,
            BenchmarkClaudeScanner scanner, CancellableDropWrapper usedBlocksService,
            string claudeDir, string ubDir, Dispatcher dispatcher)
        {
            string pendingDataPath = Directory.CreateDirectory(Path.Combine(ubDir, "pending-drop")).FullName;
            File.WriteAllText(Path.Combine(claudeDir, "first", "project", "pending-close.jsonl"),
                JsonSerializer.Serialize(new
                {
                    type = "assistant",
                    timestamp = DateTimeOffset.UtcNow,
                    sessionId = "pending-close",
                    message = new
                    {
                        id = "pending-close",
                        model = "bench-close",
                        stop_reason = "end_turn",
                        usage = new { input_tokens = 99, output_tokens = 1 }
                    }
                }) + "\n", Utf8NoBom);
            scanner.PauseForHostClose = true;

            window.NavigateTo(WorkbenchPageId.UsedBlocks);
            string[] priorData = usedBlocks.ViewModel.DataItems.ToArray();
            var priorJobs = usedBlocks.ViewModel.Jobs.ToArray();
            string priorExcel = usedBlocks.ViewModel.ExcelPath;
            Task drop = usedBlocks.DropPathsAsync("dropData", new[] { pendingDataPath });
            window.NavigateTo(WorkbenchPageId.Usage);
            var committedUsage = CaptureUsageUi(usage);
            usage.TriggerManualRefresh();
            WaitFor(dispatcher, () => scanner.CloseScanEntered.Task.IsCompletedSuccessfully &&
                usedBlocksService.Entered.Task.IsCompletedSuccessfully, "both real operations before host close");

            Task? activeDrop = usedBlocks.Controller.ActiveTask;
            bool bothActive = usage.ViewModel.Busy && activeDrop is { IsCompleted: false };
            var priorUsage = CaptureUsageUi(usage);
            string priorUsedBlocksStatus = usedBlocks.ViewModel.StatusText;
            window.ForceClose();
            WaitFor(dispatcher, () => scanner.CloseScanCancelled.Task.IsCompletedSuccessfully && drop.IsCompleted &&
                GetPrivateField<CancellationTokenSource>(usage, "_scan") == null && !usage.IsQueryLoading,
                "host close cancellation and dispatcher cleanup");
            drop.GetAwaiter().GetResult();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);

            bool cancelled = bothActive && activeDrop!.IsCanceled && usedBlocks.IsDisposed &&
                GetPrivateField<bool>(usage, "_disposed") && usedBlocks.Controller.ActiveTask == null &&
                !usedBlocks.ViewModel.Busy;
            committedUsage.Status = "正在扫描 Claude Code 会话…";
            bool stateIntact = committedUsage == priorUsage && CaptureUsageUi(usage) == priorUsage &&
                usedBlocks.ViewModel.DataItems.SequenceEqual(priorData) &&
                usedBlocks.ViewModel.Jobs.SequenceEqual(priorJobs) &&
                usedBlocks.ViewModel.ExcelPath == priorExcel &&
                usedBlocks.ViewModel.StatusText == priorUsedBlocksStatus;
            var trae = GetPrivateField<UsageTraeGuideController>(usage, "_trae")!;
            bool timersStopped = !window.UiTimer.IsEnabled && !window.SyncTimer.IsEnabled && !window.IsSyncRunning &&
                !links.ViewModel.SearchDebounceTimer.IsEnabled && !links.ViewModel.LaunchTimer.IsEnabled &&
                GetPrivateField<DispatcherTimer>(trae, "_autoCheckTimer")?.IsEnabled != true &&
                GetPrivateField<Task>(trae, "_activeTask") == null;
            return (cancelled, stateIntact, timersStopped);
        }

        private static (string Rows, string Range, string Title, string Model, string Status) CaptureUsageUi(UsageView usage) =>
            (JsonSerializer.Serialize(usage.UsageGrid.Items.Cast<UsageFormattedDetailRow>().Select(row => row.RawRow)),
                usage.UsageRangeLabel.Text, usage.UsageChartTitle.Text, usage.UsageModelLabel.Text, usage.UsageStatus.Text);

        private static (string Database, string? Wal, string? Journal) ReadUsageDatabaseState(string path)
        {
            static string Fingerprint(string file)
            {
                using FileStream stream = File.OpenRead(file);
                return Convert.ToHexString(SHA256.HashData(stream));
            }

            string wal = path + "-wal";
            string journal = path + "-journal";
            return (Fingerprint(path), File.Exists(wal) ? Fingerprint(wal) : null,
                File.Exists(journal) ? Fingerprint(journal) : null);
        }

        private static bool UsageDatabaseHasIntegrity(string path) =>
            Equals(UsageSqliteClient.Query(path, "PRAGMA integrity_check").Single()["integrity_check"], "ok");

        // The view keeps its operation tokens private. Observe their cleanup without extending the production API.
        private static T? GetPrivateField<T>(object target, string name)
        {
            FieldInfo field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(target.GetType().FullName, name);
            return (T?)field.GetValue(target);
        }

        private static bool IsTokenSourceDisposed(CancellationToken token)
        {
            try
            {
                _ = token.WaitHandle;
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        private static void WaitFor(Dispatcher dispatcher, Func<bool> condition, string operation)
        {
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 15;
            while (!condition())
            {
                if (Stopwatch.GetTimestamp() >= deadline) throw new TimeoutException(operation);
                PumpToPriority(dispatcher, DispatcherPriority.Background);
                Thread.Sleep(1);
            }
        }

        private sealed class BenchmarkClaudeScanner : IClaudeUsageScanner
        {
            private readonly ClaudeUsageScanner _inner = new();
            private int _scanInProgress;

            public TaskCompletionSource<bool> ScanEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ContinueScan { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> CloseScanEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> CloseScanCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool PauseForHostClose { get; set; }
            public bool ScanInProgress => Volatile.Read(ref _scanInProgress) != 0;

            public string GetDefaultRoot() => _inner.GetDefaultRoot();
            public UsageEventRecord? ParseUsageLine(string line) => _inner.ParseUsageLine(line);

            public UsageClaudeScanResult Scan(
                string root, IReadOnlyDictionary<string, UsageCursorState> cursors, CancellationToken cancellationToken)
            {
                // Start sampling only after the production parser consumes a real fixture file.
                UsageClaudeScanResult first = _inner.Scan(Path.Combine(root, "first"), cursors, cancellationToken);
                if (PauseForHostClose)
                {
                    if (!first.Rows.Any(row => row.Id == "pending-close"))
                        throw new InvalidOperationException("Pending Claude close fixture was not scanned.");

                    CloseScanEntered.TrySetResult(true);
                    try
                    {
                        Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        CloseScanCancelled.TrySetResult(true);
                        throw;
                    }
                }

                if (first.Rows.Count == 0) throw new InvalidOperationException("Claude scan did not consume the first fixture.");
                Volatile.Write(ref _scanInProgress, 1);
                try
                {
                    ScanEntered.TrySetResult(true);
                    ContinueScan.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).GetAwaiter().GetResult();
                    UsageClaudeScanResult rest = _inner.Scan(Path.Combine(root, "rest"), first.Cursors, cancellationToken);
                    rest.Rows.InsertRange(0, first.Rows);
                    rest.Warnings.InsertRange(0, first.Warnings);
                    rest.Files += first.Files;
                    return rest;
                }
                finally
                {
                    Volatile.Write(ref _scanInProgress, 0);
                }
            }
        }

        private sealed class BenchmarkUsagePipeline : IUsageStore, IUsagePresentationEngine
        {
            private readonly UsageStore _store = new();
            private readonly UsagePresentationEngine _presentation = new();
            private int _importInProgress;
            private int _importFinished;
            private UsageViewData? _staleData;
            public bool ImportInProgress => Volatile.Read(ref _importInProgress) != 0;
            public bool ImportFinished => Volatile.Read(ref _importFinished) != 0;
            public int ImportedRows { get; private set; }
            public string[] StaleRows { get; private set; } = Array.Empty<string>();
            public TaskCompletionSource<bool> StaleResultReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ReleaseStaleResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ImportReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<bool> ContinueImport { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void SaveClaudeScan(string path, IReadOnlyList<UsageEventRecord> rows, IReadOnlyDictionary<string, UsageCursorState> cursors)
            {
                if (cursors.Count == 0)
                {
                    _store.SaveClaudeScan(path, rows, cursors);
                    return;
                }

                ImportReady.TrySetResult(true);
                ContinueImport.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                Volatile.Write(ref _importInProgress, 1);
                try
                {
                    _store.SaveClaudeScan(path, rows, cursors);
                    ImportedRows = rows.Count;
                }
                finally
                {
                    Volatile.Write(ref _importFinished, 1);
                    Volatile.Write(ref _importInProgress, 0);
                }
            }

            public UsagePresentationSnapshot BuildPresentation(UsageViewData? data, TraeQuotaSnapshot? quota, UsageQueryRequest query,
                string metricKey, DateTimeOffset? syncAt, string status, bool busy, string traeState, DateTimeOffset now)
            {
                UsagePresentationSnapshot snapshot = _presentation.BuildPresentation(data, quota, query, metricKey, syncAt, status, busy, traeState, now);
                if (data != null && ReferenceEquals(data, _staleData))
                {
                    // The real store read has released its lock. Holding A here lets B read and render first.
                    StaleRows = snapshot.DetailRows.Select(row => row.Id).ToArray();
                    StaleResultReady.TrySetResult(true);
                    ReleaseStaleResult.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                }
                return snapshot;
            }

            public void InitializeDb(string path) => _store.InitializeDb(path);
            public Dictionary<string, UsageCursorState> GetCursors(string path) => _store.GetCursors(path);
            public Dictionary<string, UsagePricingEntry> LoadPricing(string? path = null) => _store.LoadPricing(path);
            public UsageViewData GetClaudeView(string path, UsageQueryRequest query, DateTimeOffset now)
            {
                UsageViewData result = _store.GetClaudeView(path, query, now);
                if (query.Model == StaleModelA) _staleData = result;
                return result;
            }
            public void SaveTraeSnapshot(string path, TraeQuotaSnapshot snapshot) => _store.SaveTraeSnapshot(path, snapshot);
            public TraeQuotaSnapshot? GetLatestTraeSnapshot(string path) => _store.GetLatestTraeSnapshot(path);
            public TraeReportPayload? GetTraeReport(string path) => _store.GetTraeReport(path);
            public void SaveTraeReport(string path, TraeReportPayload report, bool skipSnapshot = false) => _store.SaveTraeReport(path, report, skipSnapshot);
            public UsageViewData GetTraeView(string path, UsageQueryRequest query, DateTimeOffset now) => _store.GetTraeView(path, query, now);
            public TraeReportPayload ReadTraeWorkbook(string path) => _store.ReadTraeWorkbook(path);
            public UsageSettingsData LoadSettings(string path) => _store.LoadSettings(path);
            public void SaveSettings(string path, UsageSettingsData settings) => _store.SaveSettings(path, settings);
            public string FormatNumber(long? value) => _presentation.FormatNumber(value);
            public string FormatCompact(double? value) => _presentation.FormatCompact(value);
            public string FormatBillable(decimal? value) => _presentation.FormatBillable(value);
            public string FormatQuotaNumber(decimal? value) => _presentation.FormatQuotaNumber(value);
            public string FormatCost(decimal? value) => _presentation.FormatCost(value);
            public string FormatCostShort(decimal? value) => _presentation.FormatCostShort(value);
            public string FormatHitRate(decimal? value) => _presentation.FormatHitRate(value);
            public string GetMetricField(string app, string metricKey) => _presentation.GetMetricField(app, metricKey);
            public string GetMetricLabel(string app, string metricKey) => _presentation.GetMetricLabel(app, metricKey);
            public string GetTraeStepText(string step) => _presentation.GetTraeStepText(step);
            public int ComputeTotalPages(int totalRows, int pageSize) => _presentation.ComputeTotalPages(totalRows, pageSize);
            public UsageHeatmapViewModelData BuildHeatmap(UsageViewData? data, string app, string metricKey,
                DateTime? selectionStart, DateTime? selectionEnd, bool busy) =>
                _presentation.BuildHeatmap(data, app, metricKey, selectionStart, selectionEnd, busy);
            public IReadOnlyList<UsageDetailSectionData> BuildRowDetailSections(UsageDetailRow row, bool isTrae) =>
                _presentation.BuildRowDetailSections(row, isTrae);
        }

        private sealed class CancellableDropWrapper : IUsedBlocksService
        {
            private readonly IUsedBlocksService _inner;
            public TaskCompletionSource<bool> Entered { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public CancellableDropWrapper(IUsedBlocksService inner) => _inner = inner;
            public string Version => _inner.Version;
            public string[] Palette => _inner.Palette;
            public long[] ParseDies(string text) => _inner.ParseDies(text);
            public string Compact(IEnumerable<long> values) => _inner.Compact(values);
            public string GetHelpText() => _inner.GetHelpText();

            public Task<UsedBlockAnalysisResult> AnalyzeManyAsync(
                string excelPath,
                IReadOnlyList<UsedBlockScriptEntry> entries,
                IReadOnlyList<string> dataPaths,
                bool colorByScript,
                bool colorByPath,
                IProgress<string>? progress = null,
                CancellationToken cancellationToken = default) =>
                _inner.AnalyzeManyAsync(excelPath, entries, dataPaths, colorByScript, colorByPath, progress, cancellationToken);

            public Task<string> ExportPlanAsync(
                UsedBlockAnalysisResult plan,
                string destination,
                IProgress<string>? progress = null,
                CancellationToken cancellationToken = default) =>
                _inner.ExportPlanAsync(plan, destination, progress, cancellationToken);

            public async Task<string[]> FilterDropAsync(
                IReadOnlyList<string> paths,
                string kind,
                CancellationToken cancellationToken = default)
            {
                string[] validated = await _inner.FilterDropAsync(paths, kind, cancellationToken).ConfigureAwait(false);
                if (validated.Length != paths.Count) throw new InvalidOperationException("UsedBlocks drop was not validated.");
                Entered.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return validated;
            }
        }

        private sealed class NoOpUsedBlocksDialogs : IUsedBlocksDialogService
        {
            public string? PickExcelPath(string? currentPath = null) => null;
            public string[]? PickDataFolders(string? initialDirectory = null) => null;
            public string[]? PickScriptFiles(string? initialDirectory = null) => null;
            public string? PickExportPath(string? excelPath = null, string? suggestedFileName = null) => null;
            public void OpenOutput(string outputPath) { }
            public void ShowInfo(string message, string title) { }
            public void ShowError(string message, string title) { }
        }

        private sealed class ResetWatchers : IDisposable
        {
            private readonly List<(INotifyCollectionChanged Source, NotifyCollectionChangedEventHandler Handler)> _subscriptions =
                new List<(INotifyCollectionChanged, NotifyCollectionChangedEventHandler)>();

            public int AttachedCount => _subscriptions.Count;
            public int ResetCount { get; private set; }

            public void Attach(object? source)
            {
                if (source is not INotifyCollectionChanged incc) return;
                if (_subscriptions.Any(s => ReferenceEquals(s.Source, incc))) return;
                NotifyCollectionChangedEventHandler handler = (_, e) =>
                {
                    if (e.Action == NotifyCollectionChangedAction.Reset)
                    {
                        ResetCount++;
                    }
                };
                incc.CollectionChanged += handler;
                _subscriptions.Add((incc, handler));
            }

            public void Dispose()
            {
                foreach ((INotifyCollectionChanged source, NotifyCollectionChangedEventHandler handler) in _subscriptions)
                {
                    source.CollectionChanged -= handler;
                }
                _subscriptions.Clear();
            }
        }

        private static ResetWatchers AttachResetWatchers(params object?[] sources)
        {
            var watchers = new ResetWatchers();
            foreach (object? src in sources) watchers.Attach(src);
            return watchers;
        }

        private static int SeedLinks(ILinkStore linkStore, int groupCount, int itemsPerGroup)
        {
            var items = new List<LinkItem>(groupCount * itemsPerGroup);
            string[] groupNames = { "研发平台", "文档中心", "测试看板", "内部工具", "常用文档" };
            string stamp = "2026-12-01T08:00:00Z";
            int idx = 0;

            for (int g = 0; g < groupCount; g++)
            {
                string group = g < groupNames.Length ? groupNames[g] : $"分组{g + 1}";
                for (int i = 0; i < itemsPerGroup; i++)
                {
                    idx++;
                    items.Add(new LinkItem
                    {
                        Id = $"bench-link-{idx:D3}",
                        Name = $"{group} 书签 {i + 1:D2}",
                        Url = $"https://example.test/g{g + 1}/item-{i + 1:D2}",
                        Group = group,
                        Note = $"基准测试书签 #{idx}",
                        SortOrder = i + 1,
                        CreatedAt = stamp,
                        UpdatedAt = stamp
                    });
                }
            }

            linkStore.Save(items);
            return items.Count;
        }

        private static int SeedTasks(ITaskStateCoordinator coordinator, int totalCount)
        {
            DateTimeOffset now = DateTimeOffset.Now;
            DateTimeOffset todayBase = new DateTimeOffset(now.Year, now.Month, now.Day, 18, 0, 0, now.Offset);
            string[] tags = { "压测", "回归", "日常", "机台" };
            string[] statuses = { TaskStatusNames.NotStarted, TaskStatusNames.InProgress, TaskStatusNames.Done };

            for (int i = 0; i < totalCount; i++)
            {
                string kind = (i % 12 == 0) ? TaskKind.NandEta : (i % 12 == 6) ? TaskKind.Bake : TaskKind.Manual;
                string status = statuses[i % statuses.Length];
                bool done = status == TaskStatusNames.Done;
                DateTimeOffset due = (i % 5) switch
                {
                    0 => todayBase.AddDays(-2).AddMinutes(i),
                    1 => todayBase.AddMinutes(-(i % 180)),
                    2 => todayBase.AddDays(3).AddMinutes(i),
                    _ => todayBase.AddDays(10 + (i % 20))
                };

                string marker = (i % 5 == 0) ? "性能" : (i % 10 == 1) ? "Alpha" : (i % 12 == 0) ? "NAND" : (i % 7 == 0) ? "回归" : "常规";
                string tag = tags[i % tags.Length];

                coordinator.AddTask(new TaskModel
                {
                    Id = $"bench-task-{i + 1:D4}",
                    Title = $"{marker} 基准任务 #{i + 1:D4}",
                    Kind = kind,
                    Due = due.ToString("O", CultureInfo.InvariantCulture),
                    Status = status,
                    Done = done,
                    CompletedAt = done ? now.AddHours(-1).ToString("O", CultureInfo.InvariantCulture) : null,
                    Archived = false,
                    Priority = i % 4,
                    Tags = new List<string> { tag },
                    Notes = (i % 4 == 0) ? $"合成备注 #{i + 1}" : string.Empty,
                    Source = kind == TaskKind.NandEta ? "bench-nand" : "manual",
                    Created = now.AddDays(-5).ToString("O", CultureInfo.InvariantCulture)
                }, now);
            }

            coordinator.Save();
            return coordinator.State.Tasks.Count;
        }

        private static int SeedUsage(IUsageStore usageStore, string dbPath, string settingsPath, string claudeDir)
        {
            usageStore.InitializeDb(dbPath);
            usageStore.SaveSettings(settingsPath, new UsageSettingsData
            {
                Root = claudeDir,
                RefreshOnVisible = false,
                AutoTrae = false
            });

            DateTimeOffset seedStart = DateTimeOffset.UtcNow.AddHours(-2);
            string[] models = { "claude-sonnet-4-5", "claude-opus-4-1", "claude-haiku-4-5" };
            var rows = new List<UsageEventRecord>(45);
            for (int i = 0; i < 45; i++)
            {
                DateTimeOffset ts = seedStart.AddMinutes(i);
                rows.Add(new UsageEventRecord
                {
                    Id = $"bench-msg-{i + 1:D4}",
                    SessionId = $"bench-session-{(i % 5) + 1}",
                    SessionIdKnown = true,
                    TimestampUtc = ts.ToString("O", CultureInfo.InvariantCulture),
                    Model = i switch { 0 => StaleModelA, 1 => StaleModelB, _ => models[i % models.Length] },
                    InputTokens = 1000 + i * 37,
                    OutputTokens = 250 + i * 19,
                    CacheWriteTokens = 120 + i * 5,
                    CacheReadTokens = 400 + i * 11,
                    CacheBreakdownKnown = true,
                    StopReason = "end_turn",
                    IsFinal = true
                });
            }

            usageStore.SaveClaudeScan(dbPath, rows, new Dictionary<string, UsageCursorState>(StringComparer.Ordinal));
            return rows.Count;
        }

        private static void SeedClaudeJsonlFixtures(string claudeDir, int fileCount, int linesPerFile)
        {
            string firstDir = Path.Combine(claudeDir, "first", "project");
            string projDir = Path.Combine(claudeDir, "rest", "project");
            Directory.CreateDirectory(firstDir);
            Directory.CreateDirectory(projDir);
            string[] models = { "claude-sonnet-4-5", "claude-opus-4-1" };
            DateTimeOffset utcBase = DateTimeOffset.UtcNow.AddMinutes(-5);

            for (int f = 0; f < fileCount; f++)
            {
                string filePath = Path.Combine(f == 0 ? firstDir : projDir, $"session-{f + 1:D2}.jsonl");
                var sb = new StringBuilder(linesPerFile * 240);
                for (int l = 0; l < linesPerFile; l++)
                {
                    string ts = utcBase.AddMilliseconds(f * linesPerFile + l).ToString("O", CultureInfo.InvariantCulture);
                    string model = models[(f + l) % models.Length];
                    sb.Append("{\"type\":\"assistant\",\"timestamp\":\"");
                    sb.Append(ts);
                    sb.Append("\",\"sessionId\":\"bench-s-");
                    sb.Append(f + 1);
                    sb.Append("\",\"message\":{\"id\":\"msg-");
                    sb.Append(f + 1);
                    sb.Append('-');
                    sb.Append(l + 1);
                    sb.Append("\",\"model\":\"");
                    sb.Append(model);
                    sb.Append("\",\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":");
                    sb.Append(100 + l);
                    sb.Append(",\"output_tokens\":");
                    sb.Append(50 + (l % 30));
                    sb.Append(",\"cache_creation_input_tokens\":20,\"cache_read_input_tokens\":80}}}\n");
                }
                File.WriteAllText(filePath, sb.ToString(), Utf8NoBom);
            }

        }

        private static (string SampleDir, string SampleScript, string FakeExcel) SeedUsedBlocksFixtures(string ubDir)
        {
            string sampleDir = Path.Combine(ubDir, "Die_0");
            Directory.CreateDirectory(sampleDir);
            for (int i = 0; i < 6; i++)
            {
                File.WriteAllText(Path.Combine(sampleDir, $"test_CE_0_B_{i + 1}.csv"), "header\n", Utf8NoBom);
            }

            string sampleScript = Path.Combine(ubDir, "sample-script.json");
            File.WriteAllText(sampleScript, "{\"cases\":[]}", Utf8NoBom);

            string fakeExcel = Path.Combine(ubDir, "sample-blocks.xlsx");
            File.WriteAllText(fakeExcel, string.Empty, Utf8NoBom);

            return (sampleDir, sampleScript, fakeExcel);
        }

        private static (string PlanPath, string SessionPath) SeedNandFixtures(string nandDir)
        {
            string planPath = Path.Combine(nandDir, "bench-plan.json");
            const string planJson = @"{""program_01"":{""folder"":""A"",""specifiedblock"":[0,1,2,3]},""program_02"":{""folder"":""B"",""specifiedblock"":[4,5]}}";
            File.WriteAllText(planPath, planJson, Utf8NoBom);

            DateTime start = DateTime.Now.AddMinutes(-5);
            string sessionPath = Path.Combine(nandDir, "session_01.dat");
            var lines = new List<string>
            {
                "<Script> " + planPath,
                "<Die> 25"
            };
            for (int i = 0; i < 4; i++)
            {
                lines.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "[{0:yyyyMMdd-HHmmss}]program_01 <block>{1}",
                    start.AddSeconds(i * 10),
                    i));
            }
            File.WriteAllText(sessionPath, string.Join("\n", lines) + "\n", Utf8NoBom);
            return (planPath, sessionPath);
        }

        private static bool IsBakeReady(BakeView bake) =>
            bake.CurrentBake != null &&
            bake.CurrentDue.HasValue &&
            bake.CanSaveReminder &&
            !string.IsNullOrWhiteSpace(bake.LastPreviewText) &&
            string.IsNullOrEmpty(bake.LastValidationError);

        private static T AssertPage<T>(MainWindow window, WorkbenchPageId id) where T : FrameworkElement
        {
            if (window.PageCache.TryGetValue(id, out FrameworkElement? view) && view is T typed)
            {
                return typed;
            }
            throw new InvalidOperationException($"Page {id} is missing or not of type {typeof(T).Name}.");
        }

        private static Color TryReadBrushColor(FrameworkElement element, string key)
        {
            if (element.TryFindResource(key) is SolidColorBrush brush)
            {
                return brush.Color;
            }
            return Colors.Transparent;
        }

        private static int CountVisualDescendants<T>(DependencyObject root) where T : DependencyObject
        {
            int count = 0;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T) count++;
                count += CountVisualDescendants<T>(child);
            }
            return count;
        }

        private static double ElapsedMs(long startTicks, long endTicks) =>
            Math.Max(0.0, (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency);

        private static (double P50, double P95, double Max) Summarize(List<double> samples)
        {
            if (samples.Count == 0)
            {
                return (0.0, 0.0, 0.0);
            }

            double[] sorted = samples.ToArray();
            Array.Sort(sorted);
            return (
                Math.Round(ComputeNearestRankPercentile(sorted, 0.50), 2),
                Math.Round(ComputeNearestRankPercentile(sorted, 0.95), 2),
                Math.Round(sorted[sorted.Length - 1], 2));
        }

        private static void PumpToPriority(Dispatcher dispatcher, DispatcherPriority priority)
        {
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        private sealed class RenderFrameWaiter(Dispatcher dispatcher)
        {
            public int Timeouts { get; private set; }

            public void WaitNextRenderFrame(Window window)
            {
                var frame = new DispatcherFrame();
                var timeout = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                void OnRendering(object? sender, EventArgs e) => frame.Continue = false;

                timeout.Tick += (_, _) =>
                {
                    Timeouts++;
                    frame.Continue = false;
                };
                CompositionTarget.Rendering += OnRendering;
                try
                {
                    timeout.Start();
                    window.InvalidateVisual();
                    Dispatcher.PushFrame(frame);
                }
                finally
                {
                    timeout.Stop();
                    CompositionTarget.Rendering -= OnRendering;
                }
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup for isolated temp directories.
            }
        }
    }
}
