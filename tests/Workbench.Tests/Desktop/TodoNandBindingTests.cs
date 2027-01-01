using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Core.TaskGrid;
using Workbench.Core.Tasks;
using Workbench.Desktop.Features.Nand;
using Workbench.Desktop.Features.Todo;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class TodoNandBindingTests
    {
        [Fact]
        public void ViewNand_RebuildsBoundChainAndReportsDeletedFiles()
        {
            WithWindow((folder, window, coordinator, dialogs) =>
            {
                string planA = WritePlan(folder, "a", "program_01");
                string planB = WritePlan(folder, "b", "program_02");
                string pathA = WriteSession(folder, "sessionA.dat", planA, "21", "[20261203-100000]program_01 <block>1");
                string pathB1 = WriteSession(folder, "sessionB1.dat", planB, "33", "[20261203-100000]program_02 <block>1");
                string pathB2 = WriteSession(folder, "sessionB2.dat", planB, "33", "[20261203-110000]program_02 <block>1");
                string pathB3 = WriteSession(folder, "sessionB3.dat", planB, "33", "[20261203-110010]program_02 <block>2");
                TaskModel taskA = AddBinding(coordinator, "任务 A", planA, 60, (pathA, "Continue"));
                TaskModel taskB = AddBinding(coordinator, "任务 B", planB, 450,
                    (pathB1, "Continue"), (pathB2, "NewSegment"), (pathB3, "Continue"));

                NandView nand = OpenFromTodo(window, taskA);
                WaitUntil(() => !nand.IsRecalculating);
                Assert.Equal("21", nand.Timing?.Die);

                Find<TextBox>(nand, "NandWait").Text = "18";
                Find<TextBox>(nand, "NandJson").Text = Path.Combine(folder, "unsaved.json");

                Assert.Same(nand, OpenFromTodo(window, taskB));
                WaitUntil(() => !nand.IsRecalculating);
                Assert.Equal(new[] { pathB1, pathB2, pathB3 }, nand.Segments.Select(segment => segment.SessionPath));
                Assert.Equal(new[] { "Continue", "NewSegment", "Continue" }, nand.Segments.Select(segment => segment.Relation));
                Assert.Single(nand.Segments.Select(segment => segment.ChainId).Distinct());
                Assert.All(nand.Segments, segment => Assert.Equal(planB, segment.Json));
                Assert.Equal(planB, nand.SelectedJsonPath);
                Assert.Equal("7.5", nand.ExternalWaitText);
                Assert.Single(nand.Results);
                var timing = Assert.IsType<NandTimingResult>(nand.Timing);
                Assert.Equal("33", timing.Die);
                Assert.Equal(planB, timing.Plan.Path);
                Assert.Equal(450, timing.ExternalWaitSeconds);
                Assert.Equal(pathB1, Assert.Single(timing.PreviousSegments).Session.Path);
                Assert.Equal(new[] { pathB2, pathB3 }, timing.Chain.Select(segment => segment.Session.Path));
                Assert.Equal(new DateTime(2026, 12, 3, 11, 0, 10), timing.LastEventTime);
                Assert.Equal("program_02", Assert.Single(nand.StageRows).StageKey);

                TodoView todo = SelectTodo(window, taskB);
                Click(todo, "TodoEdit");
                Assert.Equal(1, dialogs.ShowEditCalls);
                Assert.Equal(taskB.Id, dialogs.LastExisting?.Id);
                Assert.Equal(WorkbenchPageId.Todo, window.CurrentPageId);

                var grid = todo.PrimaryGrid;
                grid.Measure(new Size(900, 400));
                grid.Arrange(new Rect(0, 0, 900, 400));
                grid.UpdateLayout();
                var selected = Assert.IsType<TaskRowItem>(grid.SelectedItem);
                var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(selected));
                grid.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = Control.MouseDoubleClickEvent,
                    Source = row
                });
                Assert.Same(nand, window.ActivePageView);
                WaitUntil(() => !nand.IsRecalculating);
                Assert.Equal("33", nand.Timing?.Die);
                Assert.Equal(1, dialogs.ShowEditCalls);

                File.Delete(planB);
                OpenFromTodo(window, taskB);
                WaitUntil(() => !nand.IsRecalculating);
                Assert.Null(nand.Timing);
                Assert.Empty(nand.StageRows);
                Assert.Contains("未找到对应的测试 JSON", Find<TextBox>(nand, "NandDetail").Text);

                WritePlan(folder, "b", "program_02");
                File.Delete(pathB2);
                OpenFromTodo(window, taskB);
                WaitUntil(() => !nand.IsRecalculating);
                Assert.Null(nand.Timing);
                Assert.Empty(nand.StageRows);
                Assert.Contains("sessionB2.dat", Find<TextBox>(nand, "NandDetail").Text);
            });
        }

        [Fact]
        public void ViewNand_CancelsPreviousCalculationAndIgnoresItsLateResults()
        {
            var engine = new FakeNandTimingEngine
            {
                SyncChainsFunc = chains => BuildResults(chains)
            };
            WithWindow((folder, window, coordinator, _) =>
            {
                string plan = Path.Combine(folder, "plan.json");
                TaskModel taskA = AddBinding(coordinator, "任务 A", plan, 60,
                    (Path.Combine(folder, "sessionA.dat"), "Continue"));
                TaskModel taskB = AddBinding(coordinator, "任务 B", plan, 450,
                    (Path.Combine(folder, "sessionB.dat"), "Continue"));

                NandView nand = OpenFromTodo(window, taskA);
                var pending = new TaskCompletionSource<List<NandChainResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
                engine.CalculateChainsFunc = (chains, _, _) =>
                    chains[0].Segments[0].SessionPath == taskA.Binding!.FirstSessionPath
                        ? pending.Task
                        : Task.FromResult(BuildResults(chains));

                Task oldRound = nand.StartRecalcAsync();
                var oldChains = engine.LastReceivedChains!;
                var oldToken = engine.Tokens.Last();
                Assert.True(nand.IsRecalculating);

                Assert.Same(nand, OpenFromTodo(window, taskB));
                Assert.True(oldToken.IsCancellationRequested);
                Assert.Equal("sessionB", nand.Timing?.Die);
                Assert.Equal("7.5", nand.ExternalWaitText);

                pending.SetResult(BuildResults(oldChains));
                WaitUntil(() => oldRound.IsCompleted);
                oldRound.GetAwaiter().GetResult();
                Assert.False(nand.IsRecalculating);
                Assert.Equal("sessionB", nand.Timing?.Die);
                Assert.Equal(taskB.Binding!.FirstSessionPath, Assert.Single(nand.Segments).SessionPath);
            }, engine);
        }

        private static void WithWindow(
            Action<string, MainWindow, TaskStateCoordinator, FakeTaskDialogService> verify,
            INandTimingEngine? engine = null)
        {
            StaRunner.Run(() =>
            {
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                string folder = StaRunner.NewTempStateDir();
                Directory.CreateDirectory(folder);
                try
                {
                    var coordinator = new TaskStateCoordinator(new TaskStateStore(folder));
                    coordinator.Load();
                    coordinator.State.Settings.NotifyPopup = false;
                    var dialogs = new FakeTaskDialogService();
                    using var services = new WorkbenchServices(
                        new FakePreferencesStore(stateDir: folder), new FakeLinkStore(folder, seedSamples: false),
                        new FakeLinkUrlValidator(), new FakeLinkLauncher(), new FakeLinkLayoutPlanner(), new TaskRowSync(),
                        taskCoordinator: coordinator, taskDialogService: dialogs, nandTimingEngine: engine,
                        remoteSourceService: new FakeRemoteSourceService(), sessionSyncService: new FakeSessionSyncService());
                    var window = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                    try
                    {
                        window.SyncTimer.Stop();
                        verify(folder, window, coordinator, dialogs);
                    }
                    finally
                    {
                        window.ForceClose();
                    }
                }
                finally
                {
                    Directory.Delete(folder, recursive: true);
                }
            });
        }

        private static string WritePlan(string folder, string name, string stage)
        {
            string path = Path.Combine(folder, name + ".json");
            File.WriteAllText(path, $$$"""{"{{{stage}}}":{"folder":"program","specifiedblock":[1,2,3]}}""", new UTF8Encoding(false));
            return path;
        }

        private static string WriteSession(string folder, string name, string plan, string die, string data)
        {
            string path = Path.Combine(folder, name);
            File.WriteAllText(path, $"<Script> {plan}\n<Die> {die}\n{data}\n", new UTF8Encoding(false));
            return path;
        }

        private static TaskModel AddBinding(
            TaskStateCoordinator coordinator, string title, string plan, double waitSeconds,
            params (string Path, string Relation)[] segments)
        {
            var binding = new NandBindingData
            {
                PlanPath = plan,
                FirstSessionPath = segments[0].Path,
                EtaKind = "final",
                ExternalWaitSeconds = waitSeconds,
                Segments = segments.Select(segment => new NandBindingSegment
                {
                    SessionPath = segment.Path,
                    Relation = segment.Relation,
                    Json = plan
                }).ToList()
            };
            return coordinator.CreateTask(title, DateTimeOffset.Now.AddHours(1), TaskKind.NandEta, binding: binding.ToModel());
        }

        private static TodoView SelectTodo(MainWindow window, TaskModel task)
        {
            window.NavigateTo(WorkbenchPageId.Todo);
            var todo = Assert.IsType<TodoView>(window.ActivePageView);
            todo.RefreshPage();
            todo.SelectRows(new[] { task.Id });
            return todo;
        }

        private static NandView OpenFromTodo(MainWindow window, TaskModel task)
        {
            TodoView todo = SelectTodo(window, task);
            Assert.True(Find<Button>(todo, "TodoNand").IsEnabled);
            Click(todo, "TodoNand");
            Assert.Equal(WorkbenchPageId.Nand, window.CurrentPageId);
            return Assert.IsType<NandView>(window.ActivePageView);
        }

        private static List<NandChainResult> BuildResults(IReadOnlyList<NandChainWorkItem> chains) =>
            chains.Select(chain => new NandChainResult
            {
                ChainId = chain.ChainId,
                Timing = new NandTimingResult
                {
                    Die = Path.GetFileNameWithoutExtension(chain.Segments[0].SessionPath),
                    Plan = new NandPlanSnapshot { Path = chain.SelectedJsonPath ?? string.Empty },
                    ExternalWaitSeconds = chain.ExternalWaitMinutes * 60
                }
            }).ToList();

        private static void WaitUntil(Func<bool> complete)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (!complete())
            {
                Assert.True(DateTime.UtcNow < deadline, "NAND calculation did not finish within 10 seconds.");
                StaRunner.Pump(15);
            }
        }

        private static T Find<T>(FrameworkElement view, string name) where T : FrameworkElement =>
            Assert.IsType<T>(view.FindName(name));

        private static void Click(FrameworkElement view, string name) =>
            Find<Button>(view, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
