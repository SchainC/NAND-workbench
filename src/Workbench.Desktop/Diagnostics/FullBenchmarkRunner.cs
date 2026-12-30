using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features.Links;
using Workbench.Desktop.Features.Overview;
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
        public bool StrictBudgets { get; init; }
        public List<ScenarioBenchmarkResult> Scenarios { get; init; } = new List<ScenarioBenchmarkResult>();
        public List<string> Errors { get; init; } = new List<string>();

        public bool AllChecksPassed => Errors.Count == 0 && Scenarios.Count == 5 && Scenarios.All(s => s.ChecksPassed);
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
                "State: {0} | LoadedPages={1} | Tasks={2} | Links={3} | RealizedTodoRows={4}",
                StateDirMode, LoadedPageCount, TodoSeedCount, LinkSeedCount, RealizedTodoDataGridRows));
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
            WorkbenchPageId.Todo,
            WorkbenchPageId.Dppm,
            WorkbenchPageId.Usage,
            WorkbenchPageId.Links,
            WorkbenchPageId.Settings,
            WorkbenchPageId.UsedBlocks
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

            try
            {
                RenderOptions.ProcessRenderMode = opts.RenderMode;
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);

                string claudeDir = Path.Combine(tempRoot, "claude-projects");
                string ubDir = Path.Combine(tempRoot, "used-blocks-data");
                string usageDir = Path.Combine(tempRoot, "usage");
                Directory.CreateDirectory(claudeDir);
                Directory.CreateDirectory(ubDir);
                Directory.CreateDirectory(usageDir);

                services = WorkbenchServices.CreateDefault(tempRoot);

                // Seed synthetic bookmarks (5 groups x 10 items = 50)
                seededLinkCount = SeedLinks(services.LinkStore, groupCount: 5, itemsPerGroup: 10);

                // Seed synthetic tasks (500 items across buckets, statuses, tags, and kinds)
                seededTaskCount = SeedTasks(services.TaskCoordinator, opts.TodoSeedCount);

                // Seed isolated usage settings and synthetic SQLite records (never touching real Claude history)
                string usageDbPath = Path.Combine(usageDir, "usage.db");
                string usageSettingsPath = Path.Combine(usageDir, "settings.json");
                int seededUsageEvents = SeedUsage(services.UsageStore, usageDbPath, usageSettingsPath, claudeDir);

                // Seed synthetic Claude JSONL files for Scenario 5 background scanning
                int seededJsonlFiles = SeedClaudeJsonlFixtures(claudeDir, fileCount: 16, linesPerFile: 120);

                // Seed synthetic UsedBlocks files for Scenario 4 population and Scenario 5 drop/cancel checks
                (string ubSampleDir, string ubSampleScript, string ubFakeExcel) = SeedUsedBlocksFixtures(ubDir);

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
                WaitNextRenderFrame(window, dispatcher);

                DpiScale dpi = VisualTreeHelper.GetDpi(window);
                dpiScale = string.Format(CultureInfo.InvariantCulture, "{0:0.##}x ({1:0.##}y)", dpi.DpiScaleX, dpi.DpiScaleY);

                // Pre-load all 9 real pages once
                var initialPages = new Dictionary<WorkbenchPageId, FrameworkElement>();
                foreach (WorkbenchPageId id in AllPageIds)
                {
                    window.NavigateTo(id);
                    PumpToPriority(dispatcher, DispatcherPriority.Render);
                    initialPages[id] = window.PageCache[id];
                }
                loadedPageCount = window.PageCache.Count;

                OverviewView overview = AssertPage<OverviewView>(window, WorkbenchPageId.Overview);
                TodoView todo = AssertPage<TodoView>(window, WorkbenchPageId.Todo);
                LinksView links = AssertPage<LinksView>(window, WorkbenchPageId.Links);
                UsageView usage = AssertPage<UsageView>(window, WorkbenchPageId.Usage);
                UsedBlocksView usedBlocks = AssertPage<UsedBlocksView>(window, WorkbenchPageId.UsedBlocks);

                // Populate UsedBlocks grids lightly with isolated synthetic temp paths
                usedBlocks.ViewModel.SetExcelPath(ubFakeExcel);
                usedBlocks.ViewModel.AddDataPaths(new[] { ubSampleDir });
                usedBlocks.ViewModel.AddScriptFiles(new[] { ubSampleScript });
                usage.RefreshPage();
                long usageWarmDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
                while (usage.ViewModel.DetailRows.Count == 0 && Stopwatch.GetTimestamp() < usageWarmDeadline)
                {
                    PumpToPriority(dispatcher, DispatcherPriority.Background);
                    Thread.Sleep(5);
                }
                PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);

                // Scenario 1: 50 Bookmarks (5 groups x 10 items, 3 columns) Hot Refresh
                scenarios.Add(RunScenario1LinksHotRefresh(window, links, dispatcher, opts, seededLinkCount));

                // Scenario 2: Loaded 9-Page Switching
                scenarios.Add(RunScenario2LoadedPageSwitching(
                    window, overview, todo, usage, usedBlocks, initialPages, dispatcher, opts));

                // Scenario 3: 500 Todo Items Filtering + Virtualization
                ScenarioBenchmarkResult s3 = RunScenario3TodoFiltering(
                    window, todo, dispatcher, opts, seededTaskCount, out realizedTodoRows);
                scenarios.Add(s3);

                // Scenario 4: Loaded 9-Page Theme Switch (Light <-> Dark)
                scenarios.Add(RunScenario4ThemeSwitch(
                    window, overview, todo, links, usage, usedBlocks, dispatcher, opts, seededUsageEvents));

                // Scenario 5: Background Scan / Import UI Responsiveness + Cancellation + Teardown
                ScenarioBenchmarkResult s5 = RunScenario5BackgroundResponsiveness(
                    window, services, overview, todo, links, usage, usedBlocks,
                    claudeDir, usageDbPath, ubSampleDir, ubFakeExcel, ubSampleScript, dispatcher, opts, seededJsonlFiles);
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
                StrictBudgets = opts.StrictBudgets,
                Scenarios = scenarios,
                Errors = errors
            };
        }

        private static ScenarioBenchmarkResult RunScenario1LinksHotRefresh(
            MainWindow window,
            LinksView links,
            Dispatcher dispatcher,
            FullBenchmarkOptions opts,
            int seededLinkCount)
        {
            window.NavigateTo(WorkbenchPageId.Links);
            links.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);
            WaitNextRenderFrame(window, dispatcher);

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
                WaitNextRenderFrame(window, dispatcher);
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
            TodoView todo,
            UsageView usage,
            UsedBlocksView usedBlocks,
            Dictionary<WorkbenchPageId, FrameworkElement> initialPages,
            Dispatcher dispatcher,
            FullBenchmarkOptions opts)
        {
            object? ovPrimarySrc = overview.PrimaryGrid.ItemsSource;
            object? ovSecondarySrc = overview.SecondaryGrid.ItemsSource;
            object? todoSrc = todo.PrimaryGrid.ItemsSource;
            object? usageSrc = usage.UsageGrid.ItemsSource;
            object? ubDataSrc = usedBlocks.UsedBlocksDataGrid.ItemsSource;
            object? ubScriptsSrc = usedBlocks.UsedBlocksScriptsGrid.ItemsSource;
            object? ubChangesSrc = usedBlocks.UsedBlocksChangesGrid.ItemsSource;
            object? ubCasesSrc = usedBlocks.UsedBlocksCasesGrid.ItemsSource;
            object? ubLegendSrc = usedBlocks.UsedBlocksLegendGrid.ItemsSource;

            var ovTodoUbWatchers = AttachResetWatchers(
                overview.PrimaryGrid.ItemsSource,
                overview.SecondaryGrid.ItemsSource,
                todo.PrimaryGrid.ItemsSource,
                usedBlocks.UsedBlocksDataGrid.ItemsSource,
                usedBlocks.UsedBlocksScriptsGrid.ItemsSource,
                usedBlocks.UsedBlocksChangesGrid.ItemsSource,
                usedBlocks.UsedBlocksCasesGrid.ItemsSource,
                usedBlocks.UsedBlocksLegendGrid.ItemsSource);
            var usageWatchers = AttachResetWatchers(usage.UsageGrid.ItemsSource);

            int warmupCycles = Math.Max(0, opts.NavWarmupCycles);
            int cycles = Math.Max(1, opts.NavCycles);
            var samples = new List<double>(cycles * AllPageIds.Length);
            var frameSamples = new List<double>(cycles * AllPageIds.Length);
            var perPageMs = AllPageIds.ToDictionary(id => id, _ => new List<double>(cycles));
            bool zeroNewPages = true;
            bool zeroSourceSwaps = true;

            try
            {
                // Start on UsedBlocks so the first transition to Overview is a real switch.
                window.NavigateTo(WorkbenchPageId.UsedBlocks);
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
                        WaitNextRenderFrame(window, dispatcher);
                        long frameDone = Stopwatch.GetTimestamp();

                        if (window.PageCache.Count != AllPageIds.Length ||
                            !ReferenceEquals(window.PageCache[target], initialPages[target]))
                        {
                            zeroNewPages = false;
                        }

                        if (!ReferenceEquals(ovPrimarySrc, overview.PrimaryGrid.ItemsSource) ||
                            !ReferenceEquals(ovSecondarySrc, overview.SecondaryGrid.ItemsSource) ||
                            !ReferenceEquals(todoSrc, todo.PrimaryGrid.ItemsSource) ||
                            !ReferenceEquals(usageSrc, usage.UsageGrid.ItemsSource) ||
                            !ReferenceEquals(ubDataSrc, usedBlocks.UsedBlocksDataGrid.ItemsSource) ||
                            !ReferenceEquals(ubScriptsSrc, usedBlocks.UsedBlocksScriptsGrid.ItemsSource) ||
                            !ReferenceEquals(ubChangesSrc, usedBlocks.UsedBlocksChangesGrid.ItemsSource) ||
                            !ReferenceEquals(ubCasesSrc, usedBlocks.UsedBlocksCasesGrid.ItemsSource) ||
                            !ReferenceEquals(ubLegendSrc, usedBlocks.UsedBlocksLegendGrid.ItemsSource))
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
                usageWatchers.Dispose();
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
                ["PageCacheCountIs9"] = window.PageCache.Count == 9,
                ["ZeroNewPageInstantiations"] = zeroNewPages &&
                    AllPageIds.All(id => window.PageCache.TryGetValue(id, out FrameworkElement? el) && ReferenceEquals(el, initialPages[id])),
                ["ZeroItemsSourceSwaps"] = zeroSourceSwaps,
                ["ZeroResets_OverviewTodoUsedBlocks"] = ovTodoUbWatchers.ResetCount == 0
            };

            var notes = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture,
                    "VisibleFrame: P50={0:F2}ms P95={1:F2}ms Max={2:F2}ms | Resets(Ov/Todo/UB)={3}, UsageResets={4}",
                    fp50, fp95, fmax, ovTodoUbWatchers.ResetCount, usageWatchers.ResetCount),
                $"PerPage(P50/Max): {perPageSummary}"
            };
            if (usageWatchers.ResetCount > 0)
            {
                notes.Add($"Finding: UsageView fired {usageWatchers.ResetCount} CollectionChanged.Reset events during warm visits (UsageView.SetPageVisible->QueryPage->DetailRows.ReplaceAll).");
            }

            return new ScenarioBenchmarkResult
            {
                ScenarioName = "S2: Loaded 9-Page Switching",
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
            FullBenchmarkOptions opts,
            int seededTaskCount,
            out int realizedRows)
        {
            window.NavigateTo(WorkbenchPageId.Todo);
            todo.SetFilter(TaskFilterBucket.All);
            todo.TodoSearch.Text = string.Empty;
            todo.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);
            WaitNextRenderFrame(window, dispatcher);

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
                WaitNextRenderFrame(window, dispatcher);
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
            WaitNextRenderFrame(window, dispatcher);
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
            TodoView todo,
            LinksView links,
            UsageView usage,
            UsedBlocksView usedBlocks,
            Dispatcher dispatcher,
            FullBenchmarkOptions opts,
            int seededUsageEvents)
        {
            // Keep Overview populated and active so theme color change is directly observable.
            window.NavigateTo(WorkbenchPageId.Overview);
            window.ApplyTheme(WorkbenchTheme.Light, persist: false);
            window.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);
            WaitNextRenderFrame(window, dispatcher);

            Color lightCanvas = TryReadBrushColor(window, "Brush.Canvas");

            object? ovPrimarySrc = overview.PrimaryGrid.ItemsSource;
            object? ovSecondarySrc = overview.SecondaryGrid.ItemsSource;
            object? todoSrc = todo.PrimaryGrid.ItemsSource;
            object? linksSrc = links.ColumnsHost.ItemsSource;
            object? usageSrc = usage.UsageGrid.ItemsSource;
            object? ubDataSrc = usedBlocks.UsedBlocksDataGrid.ItemsSource;
            object? ubScriptsSrc = usedBlocks.UsedBlocksScriptsGrid.ItemsSource;
            object? ubChangesSrc = usedBlocks.UsedBlocksChangesGrid.ItemsSource;
            object? ubCasesSrc = usedBlocks.UsedBlocksCasesGrid.ItemsSource;
            object? ubLegendSrc = usedBlocks.UsedBlocksLegendGrid.ItemsSource;

            long linksGenBefore = links.ViewModel.LayoutGeneration;
            int ovRefreshBefore = overview.RefreshCount;
            int todoRefreshBefore = todo.RefreshCount;

            var resetWatchers = AttachResetWatchers(
                overview.PrimaryGrid.ItemsSource,
                overview.SecondaryGrid.ItemsSource,
                todo.PrimaryGrid.ItemsSource,
                usage.UsageGrid.ItemsSource,
                usedBlocks.UsedBlocksDataGrid.ItemsSource,
                usedBlocks.UsedBlocksScriptsGrid.ItemsSource,
                usedBlocks.UsedBlocksChangesGrid.ItemsSource,
                usedBlocks.UsedBlocksCasesGrid.ItemsSource,
                usedBlocks.UsedBlocksLegendGrid.ItemsSource);

            int warmup = Math.Max(0, opts.ThemeWarmup);
            int sampleCount = Math.Max(2, opts.ThemeSamples);
            var samples = new List<double>(sampleCount);
            var frameSamples = new List<double>(sampleCount);
            bool zeroSourceSwaps = true;
            bool darkCanvasChanged = false;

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
                    WaitNextRenderFrame(window, dispatcher);
                    long frameDone = Stopwatch.GetTimestamp();

                    if (next == WorkbenchTheme.Dark)
                    {
                        Color darkCanvas = TryReadBrushColor(window, "Brush.Canvas");
                        if (darkCanvas != lightCanvas) darkCanvasChanged = true;
                    }

                    if (!ReferenceEquals(ovPrimarySrc, overview.PrimaryGrid.ItemsSource) ||
                        !ReferenceEquals(ovSecondarySrc, overview.SecondaryGrid.ItemsSource) ||
                        !ReferenceEquals(todoSrc, todo.PrimaryGrid.ItemsSource) ||
                        !ReferenceEquals(linksSrc, links.ColumnsHost.ItemsSource) ||
                        !ReferenceEquals(usageSrc, usage.UsageGrid.ItemsSource) ||
                        !ReferenceEquals(ubDataSrc, usedBlocks.UsedBlocksDataGrid.ItemsSource) ||
                        !ReferenceEquals(ubScriptsSrc, usedBlocks.UsedBlocksScriptsGrid.ItemsSource) ||
                        !ReferenceEquals(ubChangesSrc, usedBlocks.UsedBlocksChangesGrid.ItemsSource) ||
                        !ReferenceEquals(ubCasesSrc, usedBlocks.UsedBlocksCasesGrid.ItemsSource) ||
                        !ReferenceEquals(ubLegendSrc, usedBlocks.UsedBlocksLegendGrid.ItemsSource))
                    {
                        zeroSourceSwaps = false;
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
                resetWatchers.Dispose();
                window.ApplyTheme(WorkbenchTheme.Light, persist: false);
                PumpToPriority(dispatcher, DispatcherPriority.Render);
            }

            (double p50, double p95, double max) = Summarize(samples);
            (double fp50, double fp95, double fmax) = Summarize(frameSamples);

            bool allPopulated =
                (overview.PrimaryRows.Count + overview.SecondaryRows.Count) > 0 &&
                todo.PrimaryRows.Count == 500 &&
                links.ViewModel.Items.Count == 50 &&
                usage.ViewModel.DetailRows.Count > 0 &&
                usedBlocks.ViewModel.DataItems.Count > 0 &&
                usedBlocks.ViewModel.Jobs.Count > 0;

            var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["All9PagesLoadedAndPopulated"] = window.PageCache.Count == 9 && allPopulated,
                ["ThemeColorActuallyChanged"] = darkCanvasChanged,
                ["ZeroItemsSourceSwaps"] = zeroSourceSwaps,
                ["ZeroCollectionResets"] = resetWatchers.ResetCount == 0,
                ["ZeroBusinessRebuilds"] =
                    links.ViewModel.LayoutGeneration == linksGenBefore &&
                    overview.RefreshCount == ovRefreshBefore &&
                    todo.RefreshCount == todoRefreshBefore
            };

            var notes = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture,
                    "VisibleFrame: P50={0:F2}ms P95={1:F2}ms Max={2:F2}ms | Resets={3}", fp50, fp95, fmax, resetWatchers.ResetCount),
                string.Format(CultureInfo.InvariantCulture,
                    "Populated: Overview={0}+{1}, Todo={2}, Links={3}, UsageRows={4} (seeded={5}), UB={6}data/{7}jobs",
                    overview.PrimaryRows.Count, overview.SecondaryRows.Count, todo.PrimaryRows.Count,
                    links.ViewModel.Items.Count, usage.ViewModel.DetailRows.Count, seededUsageEvents,
                    usedBlocks.ViewModel.DataItems.Count, usedBlocks.ViewModel.Jobs.Count)
            };

            return new ScenarioBenchmarkResult
            {
                ScenarioName = "S4: Loaded 9-Page Theme Switch",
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

        private static ScenarioBenchmarkResult RunScenario5BackgroundResponsiveness(
            MainWindow window,
            WorkbenchServices services,
            OverviewView overview,
            TodoView todo,
            LinksView links,
            UsageView usage,
            UsedBlocksView usedBlocks,
            string claudeDir,
            string usageDbPath,
            string ubSampleDir,
            string ubFakeExcel,
            string ubSampleScript,
            Dispatcher dispatcher,
            FullBenchmarkOptions opts,
            int seededJsonlFiles)
        {
            // Navigate to Todo so UI input feedback exercises real search box dispatch under background load.
            window.NavigateTo(WorkbenchPageId.Todo);
            todo.SetFilter(TaskFilterBucket.All);
            todo.TodoSearch.Text = string.Empty;
            todo.UpdateLayout();
            PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);

            // Snapshot prior UI and store state
            int priorTodoCount = todo.PrimaryRows.Count;
            int priorOverviewCount = overview.PrimaryRows.Count + overview.SecondaryRows.Count;
            long priorLinksGen = links.ViewModel.LayoutGeneration;
            int priorUsageDetailCount = usage.ViewModel.DetailRows.Count;
            int priorUsageDbTotal = services.UsageStore.GetClaudeView(
                usageDbPath,
                new UsageQueryRequest { Range = UsageRangeNames.Today, App = UsageAppNames.Claude, Page = 1, PageSize = 20 },
                DateTimeOffset.Now).TotalRows;
            string priorStatusText = window.StatusTextBlock.Text;
            string priorUbStatus = usedBlocks.ViewModel.StatusText;
            int priorUbDataCount = usedBlocks.ViewModel.DataItems.Count;
            int priorUbJobsCount = usedBlocks.ViewModel.Jobs.Count;

            using var scanCts = new CancellationTokenSource();
            var scanStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int scanIterations = 0;
            int scannedEventCount = 0;
            int guardedCallbacksSkipped = 0;
            int staleOverwrites = 0;
            bool scanWasActiveDuringSampling = true;

            Task scanTask = Task.Run(async () =>
            {
                CancellationToken ct = scanCts.Token;
                var emptyCursors = new Dictionary<string, UsageCursorState>(StringComparer.Ordinal);
                while (!ct.IsCancellationRequested)
                {
                    scanStarted.TrySetResult(true);
                    UsageClaudeScanResult res = services.ClaudeUsageScanner.Scan(claudeDir, emptyCursors, ct);
                    Interlocked.Increment(ref scanIterations);
                    Interlocked.Add(ref scannedEventCount, res.Rows.Count);
                    _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        if (ct.IsCancellationRequested)
                        {
                            // Properly guarded background callback: ignores cancelled scan output.
                            Interlocked.Increment(ref guardedCallbacksSkipped);
                            return;
                        }
                    }));
                    await Task.Yield();
                }
            }, scanCts.Token);

            // Wait for background scan to actually begin on thread pool
            var startDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            while (!scanStarted.Task.IsCompleted && Stopwatch.GetTimestamp() < startDeadline)
            {
                PumpToPriority(dispatcher, DispatcherPriority.Background);
                Thread.Sleep(2);
            }

            // Measure pure UI input-queue dispatch & visual feedback latency while ClaudeUsageScanner runs concurrently.
            int sampleCount = Math.Max(1, opts.BgScanSamples);
            var samples = new List<double>(sampleCount);
            var frameSamples = new List<double>(sampleCount);
            var todoUnderLoadSamples = new List<double>(3);
            string[] probeHints = { "后台扫描响应探测 #1", "后台扫描响应探测 #2", "后台扫描响应探测 #3" };

            try
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    if (scanTask.IsCompleted) scanWasActiveDuringSampling = false;
                    string probe = probeHints[i % probeHints.Length];
                    long start = Stopwatch.GetTimestamp();
                    long inputDone = start;

                    var frame = new DispatcherFrame();
                    dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                    {
                        window.StatusTextBlock.Text = probe;
                        window.StatusTextBlock.UpdateLayout();
                        inputDone = Stopwatch.GetTimestamp();
                        frame.Continue = false;
                    }));
                    Dispatcher.PushFrame(frame);

                    WaitNextRenderFrame(window, dispatcher);
                    long frameDone = Stopwatch.GetTimestamp();

                    samples.Add(ElapsedMs(start, inputDone));
                    frameSamples.Add(ElapsedMs(start, frameDone));
                }

                // Also record 3 real 500-item Todo search samples under active background load for reference.
                string[] todoProbes = { "性能", "Alpha", string.Empty };
                foreach (string query in todoProbes)
                {
                    long tStart = Stopwatch.GetTimestamp();
                    long tDone = tStart;
                    var frame = new DispatcherFrame();
                    dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                    {
                        todo.TodoSearch.Text = query;
                        todo.UpdateLayout();
                        tDone = Stopwatch.GetTimestamp();
                        frame.Continue = false;
                    }));
                    Dispatcher.PushFrame(frame);
                    todoUnderLoadSamples.Add(ElapsedMs(tStart, tDone));
                }
                if (Volatile.Read(ref scanIterations) == 0)
                {
                    long iterDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
                    while (Volatile.Read(ref scanIterations) == 0 && Stopwatch.GetTimestamp() < iterDeadline)
                    {
                        PumpToPriority(dispatcher, DispatcherPriority.Background);
                        Thread.Sleep(5);
                    }
                    if (Volatile.Read(ref scanIterations) > 0)
                    {
                        Thread.Sleep(5);
                    }
                }
            }
            finally
            {
                scanCts.Cancel();
            }

            // Wait cleanly for background scan termination and drain queued background callbacks
            bool scanStoppedCleanly = false;
            try
            {
                var stopDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
                while (!scanTask.IsCompleted && Stopwatch.GetTimestamp() < stopDeadline)
                {
                    PumpToPriority(dispatcher, DispatcherPriority.Background);
                    Thread.Sleep(2);
                }

                if (scanTask.IsCompleted)
                {
                    try
                    {
                        scanTask.GetAwaiter().GetResult();
                        scanStoppedCleanly = true;
                    }
                    catch (OperationCanceledException)
                    {
                        scanStoppedCleanly = true;
                    }
                    catch
                    {
                        scanStoppedCleanly = false;
                    }
                }
            }
            finally
            {
                // Restore Todo search box and status text back to prior state
                todo.TodoSearch.Text = string.Empty;
                window.StatusTextBlock.Text = priorStatusText;
                todo.UpdateLayout();
                PumpToPriority(dispatcher, DispatcherPriority.ApplicationIdle);
            }

            // Verify UsedBlocksController mid-flight cancellation preserves prior UI state and leaves zero active tasks
            bool ubCancelPreservedState = VerifyUsedBlocksCancellation(
                services.UsedBlocksService, ubFakeExcel, ubSampleDir, ubSampleScript, dispatcher, out string ubCancelDetail);

            // Verify post-cancel invariants across main window views and isolated stores
            int afterTodoCount = todo.PrimaryRows.Count;
            int afterOverviewCount = overview.PrimaryRows.Count + overview.SecondaryRows.Count;
            long afterLinksGen = links.ViewModel.LayoutGeneration;
            int afterUsageDetailCount = usage.ViewModel.DetailRows.Count;
            int afterUsageDbTotal = services.UsageStore.GetClaudeView(
                usageDbPath,
                new UsageQueryRequest { Range = UsageRangeNames.Today, App = UsageAppNames.Claude, Page = 1, PageSize = 20 },
                DateTimeOffset.Now).TotalRows;

            if (afterUsageDbTotal != priorUsageDbTotal)
            {
                staleOverwrites += Math.Abs(afterUsageDbTotal - priorUsageDbTotal);
            }

            bool priorUiStateIntact =
                afterTodoCount == priorTodoCount &&
                afterOverviewCount == priorOverviewCount &&
                afterLinksGen == priorLinksGen &&
                afterUsageDetailCount == priorUsageDetailCount &&
                string.Equals(window.StatusTextBlock.Text, priorStatusText, StringComparison.Ordinal) &&
                string.Equals(usedBlocks.ViewModel.StatusText, priorUbStatus, StringComparison.Ordinal) &&
                usedBlocks.ViewModel.DataItems.Count == priorUbDataCount &&
                usedBlocks.ViewModel.Jobs.Count == priorUbJobsCount;

            bool staleOverwriteZero = staleOverwrites == 0;

            // Verify main window teardown stops all timers and disposes cached pages cleanly
            bool mainUbIdleBeforeClose = usedBlocks.Controller.ActiveTask == null && !usedBlocks.ViewModel.Busy;
            window.ForceClose();
            PumpToPriority(dispatcher, DispatcherPriority.Background);
            bool zeroLingeringTimers =
                mainUbIdleBeforeClose &&
                !window.UiTimer.IsEnabled &&
                !window.SyncTimer.IsEnabled &&
                !window.IsSyncRunning &&
                !links.ViewModel.SearchDebounceTimer.IsEnabled &&
                !links.ViewModel.LaunchTimer.IsEnabled &&
                usedBlocks.IsDisposed;

            (double p50, double p95, double max) = Summarize(samples);
            (double fp50, double fp95, double fmax) = Summarize(frameSamples);
            (double tp50, _, double tmax) = Summarize(todoUnderLoadSamples);

            var checks = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["ScanStartedAndActive"] = scanWasActiveDuringSampling && scanIterations > 0 && scannedEventCount > 0,
                ["ScanCancelledCleanly"] = scanStoppedCleanly && scanTask.IsCompleted && !scanTask.IsFaulted,
                ["StaleOverwriteZero"] = staleOverwriteZero,
                ["PriorUiStateIntact"] = priorUiStateIntact,
                ["UsedBlocksCancelPreservedState"] = ubCancelPreservedState,
                ["ZeroLingeringTimersAfterClose"] = zeroLingeringTimers
            };

            var notes = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture,
                    "VisibleFrame: P50={0:F2}ms P95={1:F2}ms Max={2:F2}ms | Todo500FilterUnderLoad: P50={3:F2}ms Max={4:F2}ms",
                    fp50, fp95, fmax, tp50, tmax),
                string.Format(CultureInfo.InvariantCulture,
                    "ClaudeScan: Files={0}, Iterations={1}, ParsedEvents={2}, GuardedSkippedAfterCancel={3}, StaleOverwrites={4}, UbCancel={5}",
                    seededJsonlFiles, scanIterations, scannedEventCount, guardedCallbacksSkipped, staleOverwrites, ubCancelDetail)
            };

            return new ScenarioBenchmarkResult
            {
                ScenarioName = "S5: Bg Scan UI Responsiveness",
                SampleCount = samples.Count,
                P50Ms = p50,
                P95Ms = p95,
                MaxMs = max,
                BudgetMs = BackgroundResponsivenessBudgetMs,
                Checks = checks,
                Notes = notes,
                RawSamplesMs = samples.Select(v => Math.Round(v, 3)).ToArray()
            };
        }

        private static bool VerifyUsedBlocksCancellation(
            IUsedBlocksService realService,
            string fakeExcel,
            string sampleDir,
            string sampleScript,
            Dispatcher dispatcher,
            out string detail)
        {
            var cancellableService = new CancellableDropWrapper(realService);
            var vm = new UsedBlocksViewModel(cancellableService);
            vm.SetExcelPath(fakeExcel);
            vm.AddDataPaths(new[] { sampleDir });
            vm.AddScriptFiles(new[] { sampleScript });
            int dataCountBefore = vm.DataItems.Count;
            int jobCountBefore = vm.Jobs.Count;
            string excelBefore = vm.ExcelPath;

            using var controller = new UsedBlocksController(vm, cancellableService, new NoOpUsedBlocksDialogs(), dispatcher);
            Task op = controller.StartDropAsync("dropData", new[] { sampleDir });
            bool busyWhenStarted = vm.Busy;

            var enteredDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3;
            while (!cancellableService.Entered.Task.IsCompleted && Stopwatch.GetTimestamp() < enteredDeadline)
            {
                PumpToPriority(dispatcher, DispatcherPriority.Background);
                Thread.Sleep(2);
            }

            controller.CancelCurrentTask();

            var doneDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            while ((!op.IsCompleted || controller.ActiveTask != null || vm.Busy) && Stopwatch.GetTimestamp() < doneDeadline)
            {
                PumpToPriority(dispatcher, DispatcherPriority.Background);
                Thread.Sleep(2);
            }

            bool ok =
                busyWhenStarted &&
                cancellableService.Entered.Task.IsCompleted &&
                op.IsCompleted &&
                !op.IsFaulted &&
                controller.ActiveTask == null &&
                !vm.Busy &&
                vm.DataItems.Count == dataCountBefore &&
                vm.Jobs.Count == jobCountBefore &&
                string.Equals(vm.ExcelPath, excelBefore, StringComparison.Ordinal) &&
                string.Equals(vm.StatusText, "已取消本次处理。", StringComparison.Ordinal);

            detail = ok ? "OK" : $"busy={busyWhenStarted},active={controller.ActiveTask != null},vmBusy={vm.Busy},status={vm.StatusText}";
            return ok;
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
                Entered.TrySetResult(true);
                _ = await _inner.FilterDropAsync(paths, kind, cancellationToken).ConfigureAwait(false);
                await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                return Array.Empty<string>();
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

            DateTimeOffset localStartOfDay = new DateTimeOffset(DateTime.Now.Date, DateTimeOffset.Now.Offset);
            string[] models = { "claude-sonnet-4-5", "claude-opus-4-1", "claude-haiku-4-5" };
            var rows = new List<UsageEventRecord>(45);
            for (int i = 0; i < 45; i++)
            {
                DateTimeOffset ts = localStartOfDay.AddMinutes(5 + i * 2).ToUniversalTime();
                rows.Add(new UsageEventRecord
                {
                    Id = $"bench-msg-{i + 1:D4}",
                    SessionId = $"bench-session-{(i % 5) + 1}",
                    SessionIdKnown = true,
                    TimestampUtc = ts.ToString("O", CultureInfo.InvariantCulture),
                    Model = models[i % models.Length],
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

        private static int SeedClaudeJsonlFixtures(string claudeDir, int fileCount, int linesPerFile)
        {
            string projDir = Path.Combine(claudeDir, "bench-proj");
            Directory.CreateDirectory(projDir);
            string[] models = { "claude-sonnet-4-5", "claude-opus-4-1" };
            DateTimeOffset utcBase = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddHours(1);

            for (int f = 0; f < fileCount; f++)
            {
                string filePath = Path.Combine(projDir, $"session-{f + 1:D2}.jsonl");
                var sb = new StringBuilder(linesPerFile * 240);
                for (int l = 0; l < linesPerFile; l++)
                {
                    string ts = utcBase.AddSeconds(f * 200 + l).ToString("O", CultureInfo.InvariantCulture);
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

            return fileCount;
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

        private static void WaitNextRenderFrame(Window window, Dispatcher dispatcher)
        {
            var frame = new DispatcherFrame();
            bool done = false;
            EventHandler? renderHandler = null;
            var timeout = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };

            void Finish()
            {
                if (done) return;
                done = true;
                timeout.Stop();
                if (renderHandler != null) CompositionTarget.Rendering -= renderHandler;
                frame.Continue = false;
            }

            renderHandler = (_, _) => Finish();
            timeout.Tick += (_, _) => Finish();
            CompositionTarget.Rendering += renderHandler;
            timeout.Start();
            window.InvalidateVisual();
            Dispatcher.PushFrame(frame);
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
