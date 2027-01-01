using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Workbench.Core.Contracts;
using Workbench.Core.Nand;
using Workbench.Core.Tasks;
using Workbench.Desktop.Features.Settings;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class MainWindowLogCheckTests
    {
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindowAsync(IntPtr window, int command);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr window);

        [Theory]
        [InlineData("overview")]
        [InlineData("tray")]
        [InlineData("settings")]
        public void ImmediateCheck_UpdatesEtaFromActualLog(string entry)
        {
            string directory = StaRunner.NewTempStateDir();
            try
            {
                string stateDir = PrepareEtaUpdate(directory);
                StaRunner.Run(() =>
                {
                    using var services = WorkbenchServices.CreateDefault(stateDir);
                    var window = new MainWindow(services) { NoTray = true };
                    try
                    {
                        Assert.Null(services.TaskCoordinator.State.LastSync);
                        if (entry == "tray")
                        {
                            window.Show();
                            StaRunner.PumpLayout();
                            window.Hide();
                            Assert.True(window.UiTimerPaused);

                            using var menu = window.BuildTrayMenu();
                            menu.Items["scan"]!.PerformClick();
                            PumpUntil(() => window.SyncGeneration == 1 && !window.IsSyncRunning);
                        }
                        else
                        {
                            if (entry == "settings")
                            {
                                window.NavigateTo(WorkbenchPageId.Settings);
                                Click(window.ActivePageView!, "SettingsSave");
                            }
                            else
                            {
                                Click(window.ActivePageView!, "OvCheck");
                            }

                            PumpUntil(() => window.SyncGeneration == 1 && !window.IsSyncRunning);
                        }

                        Assert.Contains("更新 1 项待办", window.StatusTextBlock.Text);
                        AssertUpdatedEta(services.TaskCoordinator.State);
                    }
                    finally
                    {
                        window.ForceClose();
                    }
                });
                AssertUpdatedEta(Reload(stateDir));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void ImmediateCheck_ReportsMissingConfigurationAndUnavailableRoot()
        {
            string directory = StaRunner.NewTempStateDir();
            try
            {
                Directory.CreateDirectory(directory);
                StaRunner.Run(() =>
                {
                    using var services = WorkbenchServices.CreateDefault(directory);
                    var window = new MainWindow(services) { NoTray = true };
                    try
                    {
                        Click(window.ActivePageView!, "OvCheck");
                        Assert.Equal(0L, window.SyncGeneration);
                        Assert.Null(services.TaskCoordinator.State.LastSync);
                        Assert.Contains("在设置中添加", window.StatusTextBlock.Text);

                        window.NavigateTo(WorkbenchPageId.Settings);
                        var settings = Assert.IsType<SettingsView>(window.ActivePageView);
                        Click(settings, "SettingsSave");
                        Assert.Equal(0L, window.SyncGeneration);
                        Assert.Contains(settings.Messages, message => message.Contains("在设置中添加", StringComparison.Ordinal));

                        services.TaskCoordinator.State.Settings.LogRoots = [Path.Combine(directory, "unavailable")];
                        window.NavigateTo(WorkbenchPageId.Overview);
                        Click(window.ActivePageView!, "OvCheck");
                        PumpUntil(() => window.SyncGeneration == 1 && !window.IsSyncRunning);
                        Assert.Contains("无法访问", window.StatusTextBlock.Text);
                        Assert.False(services.TaskCoordinator.State.LastSyncOk);
                        Assert.NotNull(services.TaskCoordinator.State.LastSync);
                        Assert.Contains(settings.Messages, message => message.Contains("无法访问", StringComparison.Ordinal));
                    }
                    finally
                    {
                        window.ForceClose();
                    }
                });
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void ImmediateCheck_ReusesInFlightScanAcrossEntrances()
        {
            StaRunner.Run(() =>
            {
                var coordinator = new TaskStateCoordinator(new TaskStateStore(StaRunner.NewTempStateDir()));
                coordinator.State.Settings.LogRoots = [@"C:\workbench-test-logs"];
                var round = new TaskCompletionSource<SyncRoundResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var sync = new FakeSessionSyncService { RoundHandler = (_, _) => round.Task };
                using var services = new WorkbenchServices(
                    new FakePreferencesStore(),
                    new FakeLinkStore(),
                    new FakeLinkUrlValidator(),
                    new FakeLinkLauncher(),
                    new FakeLinkLayoutPlanner(),
                    new FakeTaskRowSync(),
                    taskCoordinator: coordinator,
                    pathProbe: new FakePathProbeService(),
                    sessionSyncService: sync);
                var window = new MainWindow(services) { NoTray = true };
                try
                {
                    Click(window.ActivePageView!, "OvCheck");
                    Click(window.ActivePageView!, "OvCheck");
                    window.NavigateTo(WorkbenchPageId.Settings);
                    Click(window.ActivePageView!, "SettingsSave");
                    using var menu = window.BuildTrayMenu();
                    menu.Items["scan"]!.PerformClick();
                    StaRunner.PumpLayout();
                    Assert.Equal(1, sync.RunSyncRoundCalls);
                    Assert.True(window.IsSyncRunning);

                    round.SetResult(new SyncRoundResult { Generation = 1 });
                    PumpUntil(() => !window.IsSyncRunning);
                    Assert.Equal(1, sync.ApplySyncRoundCalls);
                    Assert.Equal(1, sync.RunSyncRoundCalls);
                }
                finally
                {
                    window.ForceClose();
                    round.TrySetCanceled();
                }
            });
        }

        [Fact]
        public async Task NormalStartup_UpdatesEtaWhileMinimized()
        {
            string directory = StaRunner.NewTempStateDir();
            try
            {
                string stateDir = PrepareEtaUpdate(directory);
                DateTimeOffset startedAt = DateTimeOffset.Now;
                await RunDesktopAsync(stateDir, autoCloseMs: 9000, minimize: true);
                WorkbenchStateModel state = Reload(stateDir);
                AssertUpdatedEta(state);
                DateTimeOffset checkedAt = DateTimeOffset.Parse(state.LastSync!, CultureInfo.InvariantCulture);
                Assert.True(checkedAt - startedAt >= TimeSpan.FromSeconds(5), $"Startup scan ran at {checkedAt - startedAt}.");
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EarlyCloseOrSmokeLaunch_LeavesTheLogForTheNextLaunch(bool smoke)
        {
            string directory = StaRunner.NewTempStateDir();
            try
            {
                string stateDir = PrepareEtaUpdate(directory);
                await RunDesktopAsync(stateDir, autoCloseMs: 250, minimize: false, smoke: smoke);
                WorkbenchStateModel state = Reload(stateDir);
                Assert.Null(state.LastSync);
                Assert.Null(Assert.Single(state.Tasks).Due);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static void Click(FrameworkElement view, string name)
        {
            var button = Assert.IsType<Button>(view.FindName(name));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        private static void PumpUntil(Func<bool> predicate)
        {
            var timeout = Stopwatch.StartNew();
            while (!predicate() && timeout.Elapsed < TimeSpan.FromSeconds(10))
                StaRunner.Pump(20);
            Assert.True(predicate(), "The log check did not finish within ten seconds.");
        }

        private static string PrepareEtaUpdate(string directory)
        {
            var utf8 = new UTF8Encoding(false);
            string logs = Path.Combine(directory, "logs");
            Directory.CreateDirectory(logs);
            string planPath = Path.Combine(logs, "Plan.json");
            string sessionPath = Path.Combine(logs, "session300000.dat");
            File.WriteAllText(planPath, """
                {
                  "parameter_": { "TaskID": "Log check" },
                  "root": {
                    "program_01": { "folder": "program", "specifiedblock": ["100"], "duplication": 150, "delay(ms)": 0, "Loginterval": 10 },
                    "pagerd_0001": { "folder": "pagerd1" },
                    "pagerd_0002": { "folder": "pagerd2" },
                    "delay_0001": { "folder": "delay", "interval(s)": 60 }
                  }
                }
                """, utf8);
            File.WriteAllText(sessionPath, $"""
                <Script> {planPath}
                <Die> 85
                [20261203-100000]program_01 <block> 100 <cycle> 0
                [20261203-101020]program_01 <block> 100 <cycle> 100
                [20261203-102000]pagerd_0001 <progress> 50
                [20261203-102100]pagerd_0002 <progress> 50

                """, utf8);
            var binding = new NandBindingData
            {
                Die = "85",
                Script = planPath,
                PlanPath = planPath,
                PlanHash = new NandPlanParser().ParsePlan(planPath).Sha256,
                FirstSessionPath = sessionPath,
                Segments = [new NandBindingSegment { SessionPath = sessionPath, Relation = "NewSegment", Json = planPath }],
                LastEventTime = new DateTime(2026, 12, 3, 10, 21, 0).ToString("o", CultureInfo.InvariantCulture),
                EtaKind = "provisional",
                Pending = "incomplete"
            };
            string stateDir = Path.Combine(directory, "state");
            var coordinator = new TaskStateCoordinator(new TaskStateStore(stateDir));
            coordinator.State.Settings.LogRoots = [logs];
            coordinator.State.Settings.NotifyMuted = true;
            coordinator.State.Settings.NotifyPopup = false;
            coordinator.CreateTask("NAND", kind: TaskKind.NandEta, binding: binding.ToModel(), autoSync: true);
            coordinator.Save();
            File.AppendAllText(sessionPath, "[20261203-102200]delay_0001 <state> done\r\n", utf8);
            return stateDir;
        }

        private static void AssertUpdatedEta(WorkbenchStateModel state)
        {
            Assert.True(state.LastSyncOk);
            Assert.NotNull(state.LastSync);
            Assert.Equal(1L, state.LastUpdated);
            TaskModel task = Assert.Single(state.Tasks);
            Assert.Equal("final", task.Binding!.EtaKind);
            Assert.Equal(new DateTime(2026, 12, 3, 10, 28, 10),
                DateTimeOffset.Parse(Assert.IsType<string>(task.Due), CultureInfo.InvariantCulture).LocalDateTime);
            var binding = NandBindingData.FromModel(task.Binding);
            Assert.Equal(task.Due, binding.Eta);
            Assert.Equal(new DateTime(2026, 12, 3, 10, 22, 0),
                DateTime.Parse(Assert.IsType<string>(binding.LastEventTime), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        }

        private static WorkbenchStateModel Reload(string stateDir)
        {
            var coordinator = new TaskStateCoordinator(new TaskStateStore(stateDir));
            coordinator.Load();
            return coordinator.State;
        }

        private static async Task RunDesktopAsync(string stateDir, int autoCloseMs, bool minimize, bool smoke = false)
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Workbench.Desktop.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string argument in new[] { "--state-dir", stateDir, "--no-tray", "--auto-close-ms", autoCloseMs.ToString(CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(argument);
            if (smoke) start.ArgumentList.Add("--smoke");

            using Process process = Process.Start(start)!;
            process.StandardInput.Close();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            try
            {
                if (minimize)
                {
                    Assert.True(process.WaitForInputIdle(5000));
                    var launch = Stopwatch.StartNew();
                    while (process.MainWindowHandle == IntPtr.Zero && launch.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        await Task.Delay(20, timeout.Token);
                        process.Refresh();
                    }

                    IntPtr handle = process.MainWindowHandle;
                    Assert.NotEqual(IntPtr.Zero, handle);
                    await Task.Delay(500, timeout.Token);
                    Assert.True(ShowWindowAsync(handle, 6));
                    var minimizedAt = Stopwatch.StartNew();
                    while (!IsIconic(handle) && minimizedAt.Elapsed < TimeSpan.FromSeconds(2))
                        await Task.Delay(20, timeout.Token);
                    Assert.True(IsIconic(handle));
                }

                await process.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            string output = (await stdout) + (await stderr);
            Assert.True(process.ExitCode == 0, $"Workbench exited with code {process.ExitCode}. {output}");
        }
    }
}
