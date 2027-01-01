using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Features.Nand;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class NandRefreshShortcutTests
    {
        [Fact]
        public void F5ReadsAppendedLogAndMatchesTheCalculateButton()
        {
            string directory = StaRunner.NewTempStateDir();
            Directory.CreateDirectory(directory);
            try
            {
                var utf8 = new UTF8Encoding(false);
                string plan = Path.Combine(directory, "Plan.json");
                string session = Path.Combine(directory, "session100000.dat");
                File.WriteAllText(plan, """
                    {
                      "pagerd_01": {
                        "specifiedblock": ["0-3", "4-7"],
                        "page": [3, 6, 9],
                        "duplication": 1000000,
                        "MP": true
                      }
                    }
                    """, utf8);
                File.WriteAllText(session, $"<Script> {plan}\r\n<Die> 85\r\n" +
                    "[20261203-100000]pagerd_01 <status> start\r\n" +
                    "[20261203-100005]pagerd_01 Progress:10 page:0-0\r\n" +
                    "[20261203-100025]pagerd_01 Progress:30 page:0-0\r\n", utf8);

                StaRunner.Run(() =>
                {
                    using var services = WorkbenchServices.CreateDefault(Path.Combine(directory, "state"));
                    var window = new MainWindow(services) { NoTray = true };
                    try
                    {
                        Assert.True(window.TryHandleShortcut(Key.D5, ModifierKeys.Control));
                        var nand = Assert.IsType<NandView>(window.ActivePageView);
                        Assert.Equal(1, nand.AddSessionPaths(new[] { session }));
                        Assert.Equal(plan, nand.SelectedJsonPath);
                        Assert.Empty(nand.Results);

                        var calculate = Assert.IsType<Button>(nand.FindName("NandRecalc"));
                        calculate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        NandTimingResult initial = WaitForTiming(nand);
                        Assert.Equal(30d, Assert.Single(initial.Stages).Progress);
                        string initialProgress = Assert.Single(nand.StageRows).Progress;

                        File.AppendAllText(session, "[20261203-100105]pagerd_01 Progress:70 page:0-0\r\n", utf8);
                        nand.RefreshPage();
                        Assert.Same(initial, nand.Timing);

                        Assert.True(window.TryHandleShortcut(Key.F5, ModifierKeys.None));
                        NandTimingResult refreshed = WaitForTiming(nand);
                        Assert.NotSame(initial, refreshed);
                        NandStageTiming refreshedStage = Assert.Single(refreshed.Stages);
                        Assert.Equal(70d, refreshedStage.Progress);
                        Assert.Equal(30d, refreshedStage.RemainingSeconds);
                        Assert.Equal(new DateTime(2026, 12, 3, 10, 1, 5), refreshed.LastEventTime);
                        string refreshedProgress = Assert.Single(nand.StageRows).Progress;
                        Assert.NotEqual(initialProgress, refreshedProgress);

                        calculate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        NandTimingResult fromButton = WaitForTiming(nand);
                        Assert.NotSame(refreshed, fromButton);
                        NandStageTiming fromButtonStage = Assert.Single(fromButton.Stages);
                        Assert.Equal(refreshedStage.Progress, fromButtonStage.Progress);
                        Assert.Equal(refreshedStage.Status, fromButtonStage.Status);
                        Assert.Equal(refreshedStage.RemainingSeconds, fromButtonStage.RemainingSeconds);
                        Assert.Equal(refreshed.LastEventTime, fromButton.LastEventTime);
                        Assert.Equal(refreshed.Eta, fromButton.Eta);
                        Assert.Equal(refreshedProgress, Assert.Single(nand.StageRows).Progress);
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

        private static NandTimingResult WaitForTiming(NandView nand)
        {
            var timeout = Stopwatch.StartNew();
            while (nand.IsRecalculating && timeout.Elapsed < TimeSpan.FromSeconds(10))
                StaRunner.Pump(20);
            Assert.False(nand.IsRecalculating);
            NandTimingResult timing = Assert.IsType<NandTimingResult>(nand.Timing);
            Assert.Same(timing, Assert.Single(nand.Results).Timing);
            return timing;
        }
    }
}
