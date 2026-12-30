using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Workbench.Core.Contracts;
using Workbench.Desktop.Features.UsedBlocks;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class M4UsedBlocksTests
    {
        private static readonly string[] LegacyPageNames =
        {
            "UsedBlocksRoot", "UsedBlocksBusyBadge",
            "UsedBlocksKpiSource", "UsedBlocksKpiTargets", "UsedBlocksKpiAdded", "UsedBlocksKpiExisting",
            "UsedBlocksTabConfig", "UsedBlocksTabChanges", "UsedBlocksTabCases", "UsedBlocksTabNotes", "UsedBlocksTabLegend",
            "UsedBlocksPanelConfig", "UsedBlocksExcelCard", "UsedBlocksExcelPath", "UsedBlocksChooseExcel",
            "UsedBlocksSourceTabData", "UsedBlocksSourceTabJson",
            "UsedBlocksDataPanel", "UsedBlocksColorByPath", "UsedBlocksAddData", "UsedBlocksRemoveData", "UsedBlocksDataGrid",
            "UsedBlocksDataEmpty", "UsedBlocksDataSummary",
            "UsedBlocksJsonPanel", "UsedBlocksColorByScript", "UsedBlocksAddScripts", "UsedBlocksRemoveScripts",
            "UsedBlocksSelectAllScripts", "UsedBlocksJobGrid", "UsedBlocksJobsEmpty",
            "UsedBlocksDieEditor", "UsedBlocksSelectionHint", "UsedBlocksSourceHint",
            "UsedBlocksPanelChanges", "UsedBlocksColorKey", "UsedBlocksColorSwatch", "UsedBlocksShowLegend",
            "UsedBlocksChangeGrid", "UsedBlocksChangeDetail",
            "UsedBlocksCaseGrid", "UsedBlocksNotes",
            "UsedBlocksPanelLegend", "UsedBlocksLegendGrid", "UsedBlocksLegendDetail",
            "UsedBlocksStatusText", "UsedBlocksCancel", "UsedBlocksOpenOutput", "UsedBlocksAnalyze", "UsedBlocksExport",
            "UsedBlocksScriptsGrid", "UsedBlocksChangesGrid", "UsedBlocksCasesGrid"
        };

        private static T Find<T>(FrameworkElement root, string name) where T : class =>
            root.FindName(name) as T ?? throw new InvalidOperationException("Missing control: " + name);

        private static void Click(FrameworkElement root, string name) =>
            Find<Button>(root, name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        private static void ClickMenu(FrameworkElement root, string name) =>
            Find<MenuItem>(root, name).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        private static void PumpUntil(Func<bool> condition, int timeoutMs = 15000)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Condition was not met within " + timeoutMs.ToString(CultureInfo.InvariantCulture) + " ms.");
                StaRunner.Pump(15);
                StaRunner.PumpLayout();
            }
            StaRunner.PumpLayout();
        }

        private static void WaitTask(Task task, int timeoutMs = 15000)
        {
            PumpUntil(() => task.IsCompleted, timeoutMs);
            task.GetAwaiter().GetResult();
        }

        private static void SafeClose(Window? window)
        {
            if (window == null) return;
            try { if (window.IsVisible) window.Close(); } catch (InvalidOperationException) { }
        }

        private static bool HasThemeSlot(FrameworkElement element, string themeFile) =>
            element.Resources.MergedDictionaries.Any(d => d.Source != null &&
                d.Source.OriginalString.Replace('\\', '/').EndsWith(themeFile, StringComparison.OrdinalIgnoreCase));

        private static Color CanvasColor(FrameworkElement element)
        {
            var brush = Assert.IsType<SolidColorBrush>(element.TryFindResource("Brush.Canvas"));
            return brush.Color;
        }

        private static string Sha256OfFile(string path)
        {
            using SHA256 sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(path)));
        }

        private static byte[] ReadZipPart(string zipPath, string entryName)
        {
            using FileStream fs = File.OpenRead(zipPath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            ZipArchiveEntry entry = zip.GetEntry(entryName) ?? throw new InvalidOperationException("Missing zip part " + entryName);
            using Stream input = entry.Open();
            using var ms = new MemoryStream();
            input.CopyTo(ms);
            return ms.ToArray();
        }

        [Fact]
        public void InitialState_Version_Tabs_And_AllLegacyControlNames_Exist() => StaRunner.Run(() =>
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            var service = new FakeUsedBlocksService();
            var dialogs = new FakeUsedBlocksDialogService();
            var view = new UsedBlocksView(service, dialogs);
            try
            {
                Assert.NotNull(typeof(IUsedBlocksService));
                Assert.Equal("1.4.1", view.ViewModel.Version);
                Assert.Equal("v1.4.1", view.UsedBlocksVersionText.Text);

                foreach (string name in LegacyPageNames)
                    Assert.NotNull(view.FindName(name));

                Assert.Same(view.UsedBlocksJobGrid, view.UsedBlocksScriptsGrid);
                Assert.Same(view.UsedBlocksChangeGrid, view.UsedBlocksChangesGrid);
                Assert.Same(view.UsedBlocksCaseGrid, view.UsedBlocksCasesGrid);

                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.UsedBlocksAnalyze.IsEnabled);
                Assert.False(view.UsedBlocksExport.IsEnabled);
                Assert.False(view.UsedBlocksOpenOutput.IsEnabled);
                Assert.False(view.UsedBlocksDieEditor.IsEnabled);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksBusyBadge.Visibility);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksCancel.Visibility);
                Assert.Empty(view.UsedBlocksDataGrid.Items.Cast<object>());
                Assert.Empty(view.UsedBlocksJobGrid.Items.Cast<object>());

                Assert.Equal("输入设置", view.UsedBlocksTabConfig.Content);
                Assert.Equal("CE / Die 更新明细", view.UsedBlocksTabChanges.Content);
                Assert.Equal("脚本 case", view.UsedBlocksTabCases.Content);
                Assert.Equal("校验与说明", view.UsedBlocksTabNotes.Content);
                Assert.Equal("标色明细", view.UsedBlocksTabLegend.Content);
                Assert.Equal(true, view.UsedBlocksTabConfig.IsChecked);
                Assert.Equal(Visibility.Visible, view.UsedBlocksPanelConfig.Visibility);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksPanelChanges.Visibility);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksCaseGrid.Visibility);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksNotes.Visibility);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksPanelLegend.Visibility);

                Assert.Equal("测试数据目录 (0)", view.UsedBlocksSourceTabData.Content);
                Assert.Equal("JSON 脚本 (0)", view.UsedBlocksSourceTabJson.Content);
                Assert.Equal(true, view.UsedBlocksSourceTabData.IsChecked);
                Assert.Equal(Visibility.Visible, view.UsedBlocksDataPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksJsonPanel.Visibility);

                Assert.Equal("选择原始 Excel，再添加测试数据目录或 JSON 脚本。", view.UsedBlocksStatusText.Text);
                Assert.False(string.IsNullOrWhiteSpace(view.UsedBlocksNotes.Text));
                Assert.Contains("Used Block List 1.4.1", view.UsedBlocksNotes.Text);

                Assert.Empty(service.AnalyzeCalls);
                Assert.Empty(service.ExportCalls);
                Assert.Empty(service.DropCalls);
            }
            finally
            {
                view.Dispose();
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            }
        });

        [Fact]
        public void MainTabs_And_SourceTabs_Switch_Panels_And_Headers() => StaRunner.Run(() =>
        {
            var view = new UsedBlocksView(new FakeUsedBlocksService(), new FakeUsedBlocksDialogService());
            try
            {
                (RadioButton Tab, UIElement Panel, string Header)[] tabs =
                {
                    (view.UsedBlocksTabConfig, view.UsedBlocksPanelConfig, "Config"),
                    (view.UsedBlocksTabChanges, view.UsedBlocksPanelChanges, "Changes"),
                    (view.UsedBlocksTabCases, view.UsedBlocksCaseGrid, "Cases"),
                    (view.UsedBlocksTabNotes, view.UsedBlocksNotes, "Notes"),
                    (view.UsedBlocksTabLegend, view.UsedBlocksPanelLegend, "Legend")
                };
                UIElement[] allPanels = tabs.Select(t => t.Panel).ToArray();

                foreach ((RadioButton tab, UIElement panel, string key) in tabs)
                {
                    tab.IsChecked = true;
                    StaRunner.PumpLayout();
                    Assert.Equal(key, view.ViewModel.SelectedMainTab);
                    Assert.Equal(true, tab.IsChecked);
                    Assert.Equal(Visibility.Visible, panel.Visibility);
                    foreach (UIElement other in allPanels.Where(p => !ReferenceEquals(p, panel)))
                        Assert.Equal(Visibility.Collapsed, other.Visibility);
                }

                view.UsedBlocksSourceTabJson.IsChecked = true;
                StaRunner.PumpLayout();
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksDataPanel.Visibility);
                Assert.Equal(Visibility.Visible, view.UsedBlocksJsonPanel.Visibility);

                string root = StaRunner.NewTempStateDir();
                try
                {
                    Directory.CreateDirectory(root);
                    string d1 = Directory.CreateDirectory(Path.Combine(root, "d1")).FullName;
                    string d2 = Directory.CreateDirectory(Path.Combine(root, "d2")).FullName;
                    string s1 = Path.Combine(root, "a.json");
                    File.WriteAllText(s1, "{}", new UTF8Encoding(false));

                    view.Controller.AddDataPaths(new[] { d1, d2 });
                    view.Controller.AddScripts(new[] { s1 });
                    view.RefreshPage();
                    StaRunner.PumpLayout();

                    Assert.Equal("测试数据目录 (2)", view.UsedBlocksSourceTabData.Content);
                    Assert.Equal("JSON 脚本 (1)", view.UsedBlocksSourceTabJson.Content);
                    Assert.Equal(Visibility.Collapsed, view.UsedBlocksDataEmpty.Visibility);
                    Assert.Equal(Visibility.Collapsed, view.UsedBlocksJobsEmpty.Visibility);

                    view.UsedBlocksSourceTabData.IsChecked = true;
                    StaRunner.PumpLayout();
                    Assert.Equal(Visibility.Visible, view.UsedBlocksDataPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, view.UsedBlocksJsonPanel.Visibility);
                }
                finally
                {
                    try { Directory.Delete(root, true); } catch (IOException) { }
                }
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void DropFilter_DataDedup_ScriptSelect_Copy_And_InvalidDropPreservesPlan() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var dialogs = new FakeUsedBlocksDialogService();
            var view = new UsedBlocksView(service, dialogs);
            try
            {
                WaitTask(view.DropPathsAsync("dropExcel", new[] { fx.ScriptA, fx.InputXlsx }));
                Assert.Equal(fx.InputXlsx, view.UsedBlocksExcelPath.Text);
                Assert.Equal(fx.InputXlsx, view.ViewModel.ExcelPath);
                Assert.Contains(service.DropCalls, c => c.Kind == "dropExcel");

                WaitTask(view.DropPathsAsync("dropData", new[] { fx.D1, fx.InputXlsx, fx.D2, fx.D1 }));
                Assert.Equal(2, view.ViewModel.DataItems.Count);
                Assert.Equal(2, view.UsedBlocksDataGrid.SelectedItems.Count);
                Assert.Equal("测试数据目录 (2)", view.UsedBlocksSourceTabData.Content);

                WaitTask(view.DropPathsAsync("dropJson", new[] { fx.MissingJson, fx.ScriptA, fx.InputXlsx, fx.ScriptB }));
                Assert.Equal(fx.InputXlsx, view.UsedBlocksExcelPath.Text);
                Assert.Equal(2, view.ViewModel.Jobs.Count);
                Assert.Equal(fx.ScriptA, view.ViewModel.Jobs[0].Path);
                Assert.Equal(fx.ScriptB, view.ViewModel.Jobs[1].Path);
                Assert.Equal(2, view.UsedBlocksJobGrid.SelectedItems.Count);
                Assert.True(view.UsedBlocksDieEditor.IsEnabled);
                Assert.Equal("JSON 脚本 (2)", view.UsedBlocksSourceTabJson.Content);

                view.UsedBlocksDieEditor.Text = "1";
                SelectJobs(view, view.ViewModel.Jobs[1]);
                view.UsedBlocksDieEditor.Text = "2";
                SelectAllJobs(view);
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);

                view.UsedBlocksChangeGrid.SelectedIndex = 0;
                view.UsedBlocksJobGrid.SelectedIndex = -1;
                UsedBlockAnalysisResult planRef = view.ViewModel.Plan!;

                WaitTask(view.DropPathsAsync("dropJson", new[] { fx.MissingJson, fx.InputXlsx }));
                Assert.Contains("没有符合要求", view.UsedBlocksStatusText.Text);
                Assert.Equal(2, view.ViewModel.Jobs.Count);
                Assert.Same(planRef, view.ViewModel.Plan);
                Assert.True(view.UsedBlocksExport.IsEnabled);

                view.Controller.AddDataPaths(new[] { fx.D1.ToUpperInvariant() + "\\" });
                Assert.Equal(2, view.ViewModel.DataItems.Count);
                Assert.Same(planRef, view.ViewModel.Plan);

                view.UsedBlocksDataGrid.SelectedItems.Clear();
                foreach (string item in view.ViewModel.DataItems) view.UsedBlocksDataGrid.SelectedItems.Add(item);
                AssertClipboardCopy(view, true, view.ViewModel.DataItems[0], view.ViewModel.DataItems[1]);

                SelectJobs(view, view.ViewModel.Jobs[0], view.ViewModel.Jobs[1]);
                AssertClipboardCopy(view, false, fx.ScriptA, fx.ScriptB);
                view.UsedBlocksJobGrid.SelectedItems.Clear();
                view.UsedBlocksJobGrid.SelectedItems.Add(view.ViewModel.Jobs[0]);
                ClickMenu(view, "UsedBlocksMenuCopyScriptPaths");
                AssertClipboardTextEventually(fx.ScriptA);

                dialogs.NextDataFolders = new[] { fx.D3 };
                Click(view, "UsedBlocksAddData");
                Assert.Equal(3, view.ViewModel.DataItems.Count);
                Assert.Single(dialogs.DataFolderPrompts);
                Assert.Null(view.ViewModel.Plan);

                view.UsedBlocksDataGrid.SelectedItems.Clear();
                view.UsedBlocksDataGrid.SelectedItems.Add(fx.D3);
                Click(view, "UsedBlocksRemoveData");
                Assert.Equal(2, view.ViewModel.DataItems.Count);
                Assert.DoesNotContain(fx.D3, view.ViewModel.DataItems);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void DialogPickers_For_Excel_Scripts_And_Export_AreUsed_And_Cancellable() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var dialogs = new FakeUsedBlocksDialogService();
            var view = new UsedBlocksView(service, dialogs);
            try
            {
                dialogs.NextExcelPath = fx.InputXlsx;
                Click(view, "UsedBlocksChooseExcel");
                Assert.Equal(fx.InputXlsx, view.UsedBlocksExcelPath.Text);
                Assert.Single(dialogs.ExcelPrompts);

                dialogs.NextScriptFiles = new[] { fx.ScriptA, fx.ScriptB };
                Click(view, "UsedBlocksAddScripts");
                Assert.Equal(2, view.ViewModel.Jobs.Count);
                Assert.Single(dialogs.ScriptPrompts);

                dialogs.NextExcelPath = null;
                view.Controller.SetExcelPath(fx.OtherXlsx);
                Click(view, "UsedBlocksChooseExcel");
                Assert.Equal(fx.OtherXlsx, view.ViewModel.ExcelPath);

                view.ViewModel.ShowPlan(service.CreateSamplePlan(fx.InputXlsx, view.ViewModel.Jobs
                    .Select(j => new UsedBlockScriptEntry(j.Path, "1")).ToList(), new[] { fx.D1 }));
                Assert.NotNull(view.ViewModel.Plan);

                dialogs.NextExportPath = null;
                WaitTask(view.StartExportAsync());
                Assert.Empty(service.ExportCalls);
                Assert.Single(dialogs.ExportExcelPrompts);
                Assert.EndsWith(".xlsx", dialogs.ExportSuggestedNames[0]);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void DieEditor_Batch_Single_Isolation_Mixed_SelectAll_And_Remove() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var view = new UsedBlocksView(new FakeUsedBlocksService(), new FakeUsedBlocksDialogService());
            try
            {
                WaitTask(view.DropPathsAsync("dropJson", new[] { fx.ScriptA, fx.ScriptB }));
                Assert.Equal(2, view.ViewModel.Jobs.Count);
                Assert.Equal(2, view.UsedBlocksJobGrid.SelectedItems.Count);
                Assert.True(view.UsedBlocksDieEditor.IsEnabled);

                view.UsedBlocksDieEditor.Text = "2";
                Assert.Equal("2", view.ViewModel.Jobs[0].Dies);
                Assert.Equal("2", view.ViewModel.Jobs[1].Dies);
                Assert.Equal("2", view.ViewModel.Jobs[0].DiesDisplay);

                SelectJobs(view, view.ViewModel.Jobs[0]);
                Assert.Equal("2", view.UsedBlocksDieEditor.Text);
                view.UsedBlocksDieEditor.Text = "1";
                Assert.Equal("1", view.ViewModel.Jobs[0].Dies);
                Assert.Equal("2", view.ViewModel.Jobs[1].Dies);

                SelectJobs(view, view.ViewModel.Jobs[0], view.ViewModel.Jobs[1]);
                Assert.Equal("", view.UsedBlocksDieEditor.Text);
                Assert.Contains("当前范围不同", view.UsedBlocksSelectionHint.Text);
                Assert.True(view.UsedBlocksDieEditor.IsEnabled);

                Click(view, "UsedBlocksSelectAllScripts");
                StaRunner.PumpLayout();
                Assert.Equal(view.ViewModel.Jobs.Count, view.UsedBlocksJobGrid.SelectedItems.Count);

                view.Controller.AddScripts(new[] { fx.ScriptA });
                Assert.Equal(3, view.ViewModel.Jobs.Count);
                Assert.Equal(3, view.ViewModel.Jobs[2].Index);

                SelectJobs(view, view.ViewModel.Jobs[2]);
                Click(view, "UsedBlocksRemoveScripts");
                Assert.Equal(2, view.ViewModel.Jobs.Count);
                Assert.Equal(1, view.ViewModel.Jobs[0].Index);
                Assert.Equal(2, view.ViewModel.Jobs[1].Index);

                Click(view, "UsedBlocksSelectAllScripts");
                Click(view, "UsedBlocksRemoveScripts");
                Assert.Empty(view.ViewModel.Jobs);
                Assert.False(view.UsedBlocksDieEditor.IsEnabled);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void ColorSwitches_Invalidate_Preview_And_Pass_Flags_To_Analyze() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var view = new UsedBlocksView(service, new FakeUsedBlocksDialogService());
            try
            {
                PrepareStandardInputs(view, fx);
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);
                Assert.True(view.UsedBlocksExport.IsEnabled);

                view.UsedBlocksColorByScript.IsChecked = true;
                Assert.True(view.ViewModel.ColorByScript);
                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.UsedBlocksExport.IsEnabled);

                WaitTask(view.StartAnalyzeAsync());
                Assert.True(view.ViewModel.Plan!.ColorByScript);
                Assert.False(view.ViewModel.Plan.ColorByPath);

                view.UsedBlocksColorByPath.IsChecked = true;
                Assert.True(view.ViewModel.ColorByPath);
                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.UsedBlocksExport.IsEnabled);

                view.UsedBlocksColorByScript.IsChecked = false;
                Assert.False(view.ViewModel.ColorByScript);
                WaitTask(view.StartAnalyzeAsync());
                FakeUsedBlocksService.AnalyzeCall last = service.AnalyzeCalls[service.AnalyzeCalls.Count - 1];
                Assert.False(last.ColorByScript);
                Assert.True(last.ColorByPath);
                Assert.NotNull(view.ViewModel.Plan);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void AsyncAnalyze_ReportsProgress_LocksControls_And_Cancels_Then_Completes() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var dialogs = new FakeUsedBlocksDialogService();
            var view = new UsedBlocksView(service, dialogs);
            try
            {
                PrepareStandardInputs(view, fx);
                var gate = new TaskCompletionSource<UsedBlockAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                CancellationToken capturedToken = default;
                service.AnalyzeHandler = (call, progress, ct) =>
                {
                    capturedToken = ct;
                    progress?.Report("自定义进度 42%");
                    return gate.Task;
                };

                Click(view, "UsedBlocksAnalyze");
                PumpUntil(() => view.UsedBlocksStatusText.Text.Contains("自定义进度 42%", StringComparison.Ordinal));

                Assert.True(view.ViewModel.Busy);
                Assert.Equal(Visibility.Visible, view.UsedBlocksBusyBadge.Visibility);
                Assert.Equal(Visibility.Visible, view.UsedBlocksCancel.Visibility);
                Assert.True(view.UsedBlocksCancel.IsEnabled);
                Assert.False(view.UsedBlocksAnalyze.IsEnabled);
                Assert.False(view.UsedBlocksExport.IsEnabled);
                Assert.False(view.UsedBlocksChooseExcel.IsEnabled);
                Assert.False(view.UsedBlocksAddData.IsEnabled);
                Assert.False(view.UsedBlocksRemoveData.IsEnabled);
                Assert.False(view.UsedBlocksAddScripts.IsEnabled);
                Assert.False(view.UsedBlocksColorByScript.IsEnabled);
                Assert.False(view.UsedBlocksColorByPath.IsEnabled);
                Assert.False(view.UsedBlocksDieEditor.IsEnabled);

                Click(view, "UsedBlocksAnalyze");
                Assert.Single(service.AnalyzeCalls);

                Click(view, "UsedBlocksCancel");
                Assert.True(capturedToken.IsCancellationRequested);
                Assert.True(view.ViewModel.IsCancelling);
                Assert.False(view.UsedBlocksCancel.IsEnabled);
                Assert.Equal(Visibility.Visible, view.UsedBlocksCancel.Visibility);
                Assert.True(view.ViewModel.Busy);
                Assert.Equal("正在取消，请稍候…", view.UsedBlocksStatusText.Text);

                StaRunner.Pump(30);
                Assert.True(view.ViewModel.Busy);

                gate.TrySetCanceled(capturedToken);
                PumpUntil(() => !view.ViewModel.Busy);
                Assert.Contains("已取消", view.UsedBlocksStatusText.Text);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksCancel.Visibility);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksBusyBadge.Visibility);
                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.UsedBlocksExport.IsEnabled);

                service.AnalyzeHandler = null;
                Click(view, "UsedBlocksAnalyze");
                PumpUntil(() => !view.ViewModel.Busy);
                Assert.NotNull(view.ViewModel.Plan);
                Assert.True(view.UsedBlocksExport.IsEnabled);
                Assert.Equal(2, service.AnalyzeCalls.Count);
                Assert.Equal(fx.ScriptA, service.AnalyzeCalls[1].Entries[0].Path);
                Assert.Empty(dialogs.ErrorMessages);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void Plan_Kpis_Grids_Details_ScanSkip_JobStatus_And_LegendButton_MatchLegacy() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var view = new UsedBlocksView(service, new FakeUsedBlocksDialogService());
            try
            {
                PrepareLegacySmokeInputs(view, fx);
                Assert.True(view.UsedBlocksAnalyze.IsEnabled);

                Click(view, "UsedBlocksAnalyze");
                PumpUntil(() => !view.ViewModel.Busy);
                Assert.NotNull(view.ViewModel.Plan);
                Assert.Single(service.AnalyzeCalls);

                UsedBlockAnalysisResult plan = view.ViewModel.Plan!;
                Assert.Equal(4, plan.Changes.Count);
                Assert.Equal(6, plan.TotalAdded);
                Assert.Equal(0, plan.TotalOverlap);

                Assert.Equal("2 / 2", view.UsedBlocksKpiSource.Text);
                Assert.Equal("6", view.UsedBlocksKpiAdded.Text);
                Assert.Equal("4", view.UsedBlocksKpiTargets.Text);
                Assert.Equal("0", view.UsedBlocksKpiExisting.Text);
                Assert.Equal(true, view.UsedBlocksTabChanges.IsChecked);
                Assert.Equal(Visibility.Visible, view.UsedBlocksPanelChanges.Visibility);
                Assert.True(view.UsedBlocksExport.IsEnabled);

                Assert.Equal(4, view.UsedBlocksChangeGrid.Items.Count);
                Assert.Equal(2, view.UsedBlocksCaseGrid.Items.Count);
                Assert.Equal(3, view.UsedBlocksLegendGrid.Items.Count);
                Assert.Contains("新增（3）：1-3", view.UsedBlocksChangeDetail.Text);

                view.UsedBlocksChangeGrid.SelectedIndex = 2;
                view.UsedBlocksLegendGrid.SelectedIndex = 1;
                StaRunner.PumpLayout();
                Assert.Contains("脚本 2. scriptB.json", view.UsedBlocksChangeDetail.Text);
                Assert.DoesNotContain("scriptA", view.UsedBlocksChangeDetail.Text);
                Assert.Contains("scriptB.json", view.UsedBlocksLegendDetail.Text);

                view.UsedBlocksChangeGrid.SelectedIndex = 0;
                view.UsedBlocksLegendGrid.SelectedIndex = 0;
                StaRunner.PumpLayout();
                Assert.Contains("跳过 1 个", view.UsedBlocksDataSummary.Text);
                Assert.Contains("校验通过", view.UsedBlocksNotes.Text);
                Assert.Contains("跳过的 CSV 示例", view.UsedBlocksNotes.Text);
                Assert.Contains("bad name.csv", view.UsedBlocksNotes.Text);

                Assert.Equal("1 个 case · 通过", view.ViewModel.Jobs[0].State);
                Assert.Equal("1 个 case · 通过", view.ViewModel.Jobs[1].State);

                Assert.True(view.UsedBlocksColorKey.Visibility == Visibility.Visible);
                Assert.Contains("3 种", view.UsedBlocksShowLegend.Content?.ToString());
                Click(view, "UsedBlocksShowLegend");
                StaRunner.PumpLayout();
                Assert.Equal(true, view.UsedBlocksTabLegend.IsChecked);
                Assert.Equal(Visibility.Visible, view.UsedBlocksPanelLegend.Visibility);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void ThemeSwitch_Preserves_ItemsSource_References_Plan_And_DynamicBrushes() => StaRunner.Run(() =>
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var view = new UsedBlocksView(service, new FakeUsedBlocksDialogService());
            try
            {
                PrepareLegacySmokeInputs(view, fx);
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);

                UsedBlockAnalysisResult? planRef = view.ViewModel.Plan;
                object?[] sources =
                {
                    view.UsedBlocksChangeGrid.ItemsSource,
                    view.UsedBlocksCaseGrid.ItemsSource,
                    view.UsedBlocksLegendGrid.ItemsSource,
                    view.UsedBlocksJobGrid.ItemsSource,
                    view.UsedBlocksDataGrid.ItemsSource
                };
                foreach (object? s in sources) Assert.NotNull(s);

                Color lightCanvas = CanvasColor(view);
                string statusBefore = view.UsedBlocksStatusText.Text;
                string detailBefore = view.UsedBlocksChangeDetail.Text;
                string kpiBefore = view.UsedBlocksKpiAdded.Text;

                view.ApplyTheme(WorkbenchTheme.Dark);
                StaRunner.PumpLayout();
                AssertThemePreserved(view, planRef, sources, statusBefore, detailBefore, kpiBefore);
                Assert.True(HasThemeSlot(view, "Theme.Dark.xaml"));
                Assert.NotEqual(lightCanvas, CanvasColor(view));

                IShellRefreshable shell = view;
                shell.RefreshPage();
                StaRunner.PumpLayout();
                AssertThemePreserved(view, planRef, sources, statusBefore, detailBefore, kpiBefore);

                view.ApplyTheme(WorkbenchTheme.Light);
                StaRunner.PumpLayout();
                AssertThemePreserved(view, planRef, sources, statusBefore, detailBefore, kpiBefore);
                Assert.True(HasThemeSlot(view, "Theme.Light.xaml"));
                Assert.Equal(lightCanvas, CanvasColor(view));
            }
            finally
            {
                view.Dispose();
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            }
        });

        [Fact]
        public void AsyncExport_Cancel_Then_Succeeds_OpenOutput_UsesDialogs_AndAtomicFile() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var dialogs = new FakeUsedBlocksDialogService();
            var view = new UsedBlocksView(service, dialogs);
            try
            {
                PrepareLegacySmokeInputs(view, fx);
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);
                UsedBlockAnalysisResult planRef = view.ViewModel.Plan!;
                string inputHashBefore = Sha256OfFile(fx.InputXlsx);
                byte[] notesBefore = ReadZipPart(fx.InputXlsx, "xl/worksheets/notes.xml");

                var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                CancellationToken exportToken = default;
                service.ExportHandler = (call, progress, ct) =>
                {
                    exportToken = ct;
                    progress?.Report("正在测试取消…");
                    return pending.Task;
                };

                string cancelledTarget = Path.Combine(fx.Root, "cancelled.xlsx");
                dialogs.NextExportPath = cancelledTarget;
                Click(view, "UsedBlocksExport");
                Assert.True(view.ViewModel.Busy);
                Assert.Equal(Visibility.Visible, view.UsedBlocksCancel.Visibility);
                Assert.True(view.UsedBlocksCancel.IsEnabled);
                Assert.False(view.UsedBlocksAnalyze.IsEnabled);
                Assert.False(view.UsedBlocksExport.IsEnabled);

                Click(view, "UsedBlocksCancel");
                Assert.True(exportToken.IsCancellationRequested);
                Assert.False(view.UsedBlocksCancel.IsEnabled);
                Assert.True(view.ViewModel.Busy);

                pending.SetCanceled();
                PumpUntil(() => !view.ViewModel.Busy);
                Assert.Equal(Visibility.Collapsed, view.UsedBlocksCancel.Visibility);
                Assert.Contains("已取消", view.UsedBlocksStatusText.Text);
                Assert.True(view.UsedBlocksExport.IsEnabled);
                Assert.Same(planRef, view.ViewModel.Plan);
                Assert.False(File.Exists(cancelledTarget));

                service.ExportHandler = null;
                string outFile = Path.Combine(fx.Root, "exported.xlsx");
                dialogs.NextExportPath = outFile;
                Click(view, "UsedBlocksExport");
                PumpUntil(() => service.ExportCalls.Count == 2 && !view.ViewModel.Busy);

                Assert.True(File.Exists(outFile));
                Assert.True(view.UsedBlocksOpenOutput.IsEnabled);
                Assert.Equal("已导出：exported.xlsx", view.UsedBlocksStatusText.Text);
                Assert.Equal(Path.GetFullPath(outFile), view.UsedBlocksStatusText.ToolTip);
                Assert.Contains("3 种颜色", view.ViewModel.LastExportSummary);
                Assert.True(string.IsNullOrEmpty(view.ViewModel.LastStatusError));
                Assert.Same(planRef, view.ViewModel.Plan);

                Click(view, "UsedBlocksOpenOutput");
                Assert.Equal(new[] { Path.GetFullPath(outFile) }, dialogs.OpenedOutputs);
                Assert.Empty(dialogs.InfoMessages);
                Assert.Empty(dialogs.ErrorMessages);

                string content = File.ReadAllText(outFile, Encoding.UTF8);
                Dictionary<string, long[]> afterCells = ParseAfterCells(content);
                long[] c1 = afterCells["CE0/Die1"];
                long[] c40 = afterCells["CE0/Die40"];
                long[] c2 = afterCells["CE1/Die2"];
                long[] c41 = afterCells["CE1/Die41"];
                Assert.Equal(5, c1.Length);
                Assert.Contains(1L, c1);
                Assert.Contains(3L, c1);
                Assert.Contains(62L, c1);
                Assert.True(c40.SequenceEqual(new long[] { 50 }));
                Assert.True(c2.Contains(7L) && c2.Contains(81L));
                Assert.Contains(60L, c41);

                Assert.Equal(inputHashBefore, Sha256OfFile(fx.InputXlsx));
                Assert.Equal(Convert.ToBase64String(notesBefore), Convert.ToBase64String(ReadZipPart(fx.InputXlsx, "xl/worksheets/notes.xml")));
                Assert.Empty(Directory.GetFiles(fx.Root, ".used_blocks_*.tmp"));

                foreach (UsedBlockColorGroupItem group in planRef.ColorGroups)
                {
                    string six = group.Color.Substring(2);
                    Assert.Contains("COLOR\t" + six + "\t", content);
                    foreach (string line in group.CeDieLines)
                        Assert.Contains("HILITE\t" + six + "\t" + line, content);
                }
                Assert.Contains("LAST_COLOR\tFFD49E", content);

                string directOut = Path.Combine(fx.Root, "direct.xlsx");
                WaitTask(view.StartExportAsync(directOut));
                Assert.True(File.Exists(directOut));
                Assert.Equal(2, dialogs.ExportExcelPrompts.Count);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void EditInvalidatesPlan_Excel_Data_Scripts_Die_And_ValidationErrors_ShowInline() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var dialogs = new FakeUsedBlocksDialogService();
            var view = new UsedBlocksView(service, dialogs);
            try
            {
                PrepareLegacySmokeInputs(view, fx);
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);

                SelectJobs(view, view.ViewModel.Jobs[1]);
                view.UsedBlocksDieEditor.Text = "5-2";
                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.UsedBlocksExport.IsEnabled);

                Click(view, "UsedBlocksAnalyze");
                PumpUntil(() => !view.ViewModel.Busy);
                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.UsedBlocksExport.IsEnabled);
                Assert.Contains("起点大于终点", view.UsedBlocksNotes.Text);
                Assert.Contains("scriptB.json", view.UsedBlocksNotes.Text);
                Assert.Equal(true, view.UsedBlocksTabNotes.IsChecked);
                Assert.Equal(Visibility.Visible, view.UsedBlocksNotes.Visibility);
                Assert.Equal("处理未完成，请按提示修改后重试。", view.UsedBlocksStatusText.Text);
                Assert.Contains("起点大于终点", view.ViewModel.LastStatusError);
                Assert.Empty(dialogs.ErrorMessages);
                Assert.Equal("5-2", view.ViewModel.Jobs[1].Dies);

                view.UsedBlocksDieEditor.Text = "2";
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);

                view.Controller.SetExcelPath(fx.OtherXlsx);
                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.UsedBlocksExport.IsEnabled);

                view.Controller.SetExcelPath(fx.InputXlsx);
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);
                view.Controller.AddDataPaths(new[] { fx.D3 });
                Assert.Null(view.ViewModel.Plan);

                view.Controller.RemoveData(new[] { fx.D3 });
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);

                view.Controller.AddScripts(new[] { fx.ScriptA });
                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.UsedBlocksExport.IsEnabled);

                view.Controller.RemoveScripts(new[] { view.ViewModel.Jobs[2] });
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);
                view.Controller.RemoveScripts(new[] { view.ViewModel.Jobs[1] });
                Assert.Null(view.ViewModel.Plan);

                SelectJobs(view, view.ViewModel.Jobs[0]);
                view.UsedBlocksDieEditor.Text = "1";
                WaitTask(view.StartAnalyzeAsync());
                Assert.NotNull(view.ViewModel.Plan);
                var keepPlan = view.ViewModel.Plan!;
                service.ExportHandler = (call, progress, ct) =>
                    Task.FromException<string>(new IOException("disk full simulated"));
                WaitTask(view.StartExportAsync(Path.Combine(fx.Root, "fail.xlsx")));
                Assert.Same(keepPlan, view.ViewModel.Plan);
                Assert.Contains("disk full simulated", view.ViewModel.LastStatusError);
                Assert.Contains("无法写入或读取文件", view.UsedBlocksNotes.Text);
                Assert.Equal(true, view.UsedBlocksTabNotes.IsChecked);
                Assert.True(view.UsedBlocksExport.IsEnabled);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void ClosedOnlyDisposal_UnloadedKeepsAlive_And_WindowCloseCancelsAnalyzeAndExport() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var view = new UsedBlocksView(service, new FakeUsedBlocksDialogService());
            var host = new Grid();
            var window = new Window
            {
                Width = 1280,
                Height = 860,
                Left = -32000,
                Top = -32000,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Content = host
            };
            int unloadedCount = 0;
            view.Unloaded += (_, _) => unloadedCount++;
            Task? analyzeTask = null;
            Task? exportTask = null;
            try
            {
                host.Children.Add(view);
                window.Show();
                StaRunner.PumpLayout();
                Assert.False(view.IsDisposed);
                Assert.Same(window, Window.GetWindow(view));

                CancellationToken analyzeToken = default;
                bool analyzeEntered = false;
                service.AnalyzeHandler = async (call, progress, ct) =>
                {
                    analyzeToken = ct;
                    analyzeEntered = true;
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return service.CreateSamplePlan(call.ExcelPath);
                };

                view.Controller.SetExcelPath(fx.InputXlsx);
                view.Controller.AddScripts(new[] { fx.ScriptA });
                view.ViewModel.Jobs[0].Dies = "1";
                analyzeTask = view.StartAnalyzeAsync();
                Assert.True(analyzeEntered);
                Assert.True(view.ViewModel.Busy);

                host.Children.Remove(view);
                StaRunner.PumpLayout();
                Assert.True(unloadedCount > 0);
                Assert.False(view.IsDisposed);
                Assert.False(analyzeToken.IsCancellationRequested);
                Assert.True(view.ViewModel.Busy);

                host.Children.Add(view);
                StaRunner.PumpLayout();
                CancellationTokenSource? analyzeCts = view.Controller.CurrentCts;
                Assert.NotNull(analyzeCts);
                Assert.NotNull(view.Controller.ActiveTask);
                int vmChangesAfterClose = 0;
                window.Close();
                view.ViewModel.PropertyChanged += (_, _) => vmChangesAfterClose++;
                StaRunner.PumpLayout();

                Assert.True(view.IsDisposed);
                Assert.True(view.Controller.IsDisposed);
                Assert.True(analyzeToken.IsCancellationRequested);
                WaitTask(analyzeTask);
                StaRunner.Pump(30);
                Assert.False(view.ViewModel.Busy);
                Assert.Null(view.Controller.ActiveTask);
                Assert.Null(view.Controller.CurrentCts);
                Assert.Throws<ObjectDisposedException>(() => _ = analyzeCts!.Token);
                Assert.Equal(0, vmChangesAfterClose);

                view.Controller.SetExcelPath(fx.InputXlsx);
                Assert.Single(service.AnalyzeCalls);

                var service2 = new FakeUsedBlocksService();
                var view2 = new UsedBlocksView(service2, new FakeUsedBlocksDialogService());
                var host2 = new Grid();
                var window2 = new Window
                {
                    Width = 1200,
                    Height = 820,
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Content = host2
                };
                host2.Children.Add(view2);
                try
                {
                    window2.Show();
                    StaRunner.PumpLayout();
                    Assert.False(view2.IsDisposed);

                    view2.ViewModel.ShowPlan(service2.CreateSamplePlan(fx.InputXlsx, dataPaths: new[] { fx.D1 }));
                    Assert.NotNull(view2.ViewModel.Plan);

                    CancellationToken exportToken = default;
                    bool exportEntered = false;
                    service2.ExportHandler = async (call, progress, ct) =>
                    {
                        exportToken = ct;
                        exportEntered = true;
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        return call.Destination;
                    };

                    string neverOut = Path.Combine(fx.Root, "never.xlsx");
                    exportTask = view2.StartExportAsync(neverOut);
                    Assert.True(exportEntered);
                    Assert.True(view2.ViewModel.Busy);
                    CancellationTokenSource? exportCts = view2.Controller.CurrentCts;
                    Assert.NotNull(exportCts);
                    Assert.NotNull(view2.Controller.ActiveTask);

                    int exportVmChangesAfterClose = 0;
                    window2.Close();
                    view2.ViewModel.PropertyChanged += (_, _) => exportVmChangesAfterClose++;
                    StaRunner.PumpLayout();
                    Assert.True(view2.IsDisposed);
                    Assert.True(exportToken.IsCancellationRequested);
                    Assert.False(File.Exists(neverOut));
                    WaitTask(exportTask);
                    StaRunner.Pump(30);
                    Assert.False(view2.ViewModel.Busy);
                    Assert.Null(view2.Controller.ActiveTask);
                    Assert.Null(view2.Controller.CurrentCts);
                    Assert.Throws<ObjectDisposedException>(() => _ = exportCts!.Token);
                    Assert.Equal(0, exportVmChangesAfterClose);
                }
                finally
                {
                    SafeClose(window2);
                    view2.Dispose();
                }
            }
            finally
            {
                SafeClose(window);
                view.Dispose();
            }
        });

        [Fact]
        public void ParameterlessCtor_StartsNoThreads_And_ServiceIsOnlyInvokedOnDemand() => StaRunner.Run(() =>
        {
            var view = new UsedBlocksView();
            try
            {
                Assert.False(view.ViewModel.Busy);
                Assert.Null(view.ViewModel.Plan);
                Assert.False(view.IsDisposed);

                view.Controller.AddScripts(new[] { "C:\\nonexistent\\designer-script.json" });
                view.Controller.SetExcelPath("C:\\nonexistent\\designer.xlsx");
                Task task = view.StartAnalyzeAsync();
                WaitTask(task);
                Assert.False(view.ViewModel.Busy);
                Assert.Equal("处理未完成，请按提示修改后重试。", view.ViewModel.StatusText);
                Assert.False(string.IsNullOrEmpty(view.ViewModel.LastStatusError));

                Task dropTask = view.DropPathsAsync("dropJson", new[] { "C:\\nonexistent\\a.json" });
                WaitTask(dropTask);
                Assert.Contains("没有符合要求", view.ViewModel.StatusText);
            }
            finally
            {
                view.Dispose();
                Assert.True(view.IsDisposed);
                view.Dispose();
            }
        });

        [Fact]
        public void AnalyzeAndExportCompletion_ClearActiveTask_And_DisposeOperationCts() => StaRunner.Run(() =>
        {
            using var fx = new UsedBlocksFixture();
            var service = new FakeUsedBlocksService();
            var view = new UsedBlocksView(service, new FakeUsedBlocksDialogService());
            try
            {
                PrepareLegacySmokeInputs(view, fx);

                var analyzeGate = new TaskCompletionSource<UsedBlockAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                service.AnalyzeHandler = (call, _, _) => analyzeGate.Task;
                Task analyzeTask = view.StartAnalyzeAsync();
                CancellationTokenSource? analyzeCts = view.Controller.CurrentCts;
                Assert.NotNull(analyzeCts);
                Assert.NotNull(view.Controller.ActiveTask);

                analyzeGate.SetResult(service.CreateSamplePlan(fx.InputXlsx, dataPaths: new[] { fx.D1 }));
                WaitTask(analyzeTask);
                Assert.Null(view.Controller.ActiveTask);
                Assert.Null(view.Controller.CurrentCts);
                Assert.Throws<ObjectDisposedException>(() => _ = analyzeCts!.Token);

                var exportGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                service.ExportHandler = (call, _, _) => exportGate.Task;
                string outPath = Path.Combine(fx.Root, "ownership_out.xlsx");
                Task exportTask = view.StartExportAsync(outPath);
                CancellationTokenSource? exportCts = view.Controller.CurrentCts;
                Assert.NotNull(exportCts);
                Assert.NotNull(view.Controller.ActiveTask);

                exportGate.SetResult(outPath);
                WaitTask(exportTask);
                Assert.Null(view.Controller.ActiveTask);
                Assert.Null(view.Controller.CurrentCts);
                Assert.Throws<ObjectDisposedException>(() => _ = exportCts!.Token);
            }
            finally
            {
                view.Dispose();
            }
        });

        [Fact]
        public void FakeService_ParseDies_And_Compact_Match_CoreSemantics()
        {
            var service = new FakeUsedBlocksService();
            Assert.Equal(new long[] { 1, 2, 3, 8, 12, 14, 15 }, service.ParseDies("1-3, 8，12；14-15"));
            Assert.Equal(new long[] { 1, 2, 3 }, service.ParseDies(" 1 - 3 "));
            UsedBlockValidationException ex = Assert.Throws<UsedBlockValidationException>(() => service.ParseDies("5-2"));
            Assert.Contains("起点大于终点", ex.Message);
            Assert.Contains("'5-2'", ex.Message);
            Assert.Throws<UsedBlockValidationException>(() => service.ParseDies(""));
            Assert.Throws<UsedBlockValidationException>(() => service.ParseDies("1,,2"));
            Assert.Equal("1-3, 5, 8-9", service.Compact(new long[] { 9, 8, 5, 3, 2, 1, 1 }));
            Assert.Equal("—", service.Compact(Array.Empty<long>()));
        }

        private static void PrepareStandardInputs(UsedBlocksView view, UsedBlocksFixture fx)
        {
            view.Controller.SetExcelPath(fx.InputXlsx);
            view.Controller.AddDataPaths(new[] { fx.D1, fx.D2 });
            view.Controller.AddScripts(new[] { fx.ScriptA, fx.ScriptB });
            foreach (UsedBlockJobRow row in view.ViewModel.Jobs) row.Dies = "1";
            SelectAllJobs(view);
        }

        private static void PrepareLegacySmokeInputs(UsedBlocksView view, UsedBlocksFixture fx)
        {
            view.Controller.SetExcelPath(fx.InputXlsx);
            view.Controller.AddDataPaths(new[] { fx.D1, fx.D2 });
            view.Controller.AddScripts(new[] { fx.ScriptA, fx.ScriptB });
            SelectAllJobs(view);
            view.UsedBlocksDieEditor.Text = "2";
            SelectJobs(view, view.ViewModel.Jobs[0]);
            view.UsedBlocksDieEditor.Text = "1";
            view.UsedBlocksColorByScript.IsChecked = true;
            StaRunner.PumpLayout();
        }

        private static void SelectJobs(UsedBlocksView view, params UsedBlockJobRow[] rows)
        {
            view.UsedBlocksJobGrid.SelectedItems.Clear();
            foreach (UsedBlockJobRow row in rows) view.UsedBlocksJobGrid.SelectedItems.Add(row);
            StaRunner.PumpLayout();
        }

        private static void SelectAllJobs(UsedBlocksView view) => SelectJobs(view, view.ViewModel.Jobs.ToArray());

        private static void AssertThemePreserved(
            UsedBlocksView view,
            UsedBlockAnalysisResult? planRef,
            object?[] sources,
            string statusBefore,
            string detailBefore,
            string kpiBefore)
        {
            Assert.Same(planRef, view.ViewModel.Plan);
            Assert.Same(sources[0], view.UsedBlocksChangeGrid.ItemsSource);
            Assert.Same(sources[1], view.UsedBlocksCaseGrid.ItemsSource);
            Assert.Same(sources[2], view.UsedBlocksLegendGrid.ItemsSource);
            Assert.Same(sources[3], view.UsedBlocksJobGrid.ItemsSource);
            Assert.Same(sources[4], view.UsedBlocksDataGrid.ItemsSource);
            Assert.Equal(statusBefore, view.UsedBlocksStatusText.Text);
            Assert.Equal(detailBefore, view.UsedBlocksChangeDetail.Text);
            Assert.Equal(kpiBefore, view.UsedBlocksKpiAdded.Text);
            Assert.True(view.UsedBlocksExport.IsEnabled);
        }

        private static void AssertClipboardCopy(UsedBlocksView view, bool expectData, params string[] expectedPaths)
        {
            string expected = string.Join(Environment.NewLine, expectedPaths);
            for (int i = 0; i < 15; i++)
            {
                if (expectData) view.CopySelectedDataPaths();
                else view.CopySelectedScriptPaths();
                StaRunner.Pump(20);
                if (string.Equals(SafeGetClipboardText(), expected, StringComparison.Ordinal)) return;
            }
            Assert.Equal(expected, SafeGetClipboardText());
        }

        private static void AssertClipboardTextEventually(string expected)
        {
            for (int i = 0; i < 15; i++)
            {
                if (string.Equals(SafeGetClipboardText(), expected, StringComparison.Ordinal)) return;
                StaRunner.Pump(20);
            }
            Assert.Equal(expected, SafeGetClipboardText());
        }

        private static string SafeGetClipboardText()
        {
            try { return Clipboard.GetText(); } catch (System.Runtime.InteropServices.COMException) { return string.Empty; }
        }

        private static Dictionary<string, long[]> ParseAfterCells(string content)
        {
            var result = new Dictionary<string, long[]>(StringComparer.Ordinal);
            foreach (string line in content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 5 || parts[0] != "CELL") continue;
                long[] values = parts[4].Length == 0
                    ? Array.Empty<long>()
                    : parts[4].Split(',').Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                result[parts[1] + "/" + parts[2]] = values;
            }
            return result;
        }

        private sealed class UsedBlocksFixture : IDisposable
        {
            public UsedBlocksFixture()
            {
                Root = Path.Combine(StaRunner.NewTempStateDir(), "ubl");
                Directory.CreateDirectory(Root);
                InputXlsx = Path.Combine(Root, "input.xlsx");
                OtherXlsx = Path.Combine(Root, "input2.xlsx");
                WriteWorkbook(InputXlsx);
                WriteWorkbook(OtherXlsx);

                var utf8 = new UTF8Encoding(false);
                ScriptA = Path.Combine(Root, "scriptA.json");
                ScriptB = Path.Combine(Root, "scriptB.json");
                File.WriteAllText(ScriptA, "{\"read\":{\"CE\":[0],\"specifiedblock\":[\"1-3\"]}}", utf8);
                File.WriteAllText(ScriptB, "{\"root\":{\"t\":{\"CE\":[1],\"specifiedblock\":[\"7\"]}}}", utf8);

                D1 = Directory.CreateDirectory(Path.Combine(Root, "data1")).FullName;
                D2 = Directory.CreateDirectory(Path.Combine(Root, "data2")).FullName;
                D3 = Directory.CreateDirectory(Path.Combine(Root, "data3")).FullName;
                Directory.CreateDirectory(Path.Combine(D1, "Die_40", "run"));
                Directory.CreateDirectory(Path.Combine(D2, "Die_41"));
                File.WriteAllBytes(Path.Combine(D1, "Die_40", "run", "CE_0 B_50.csv"), new byte[] { 1, 2 });
                File.WriteAllBytes(Path.Combine(D1, "Die_40", "run", "bad name.csv"), new byte[] { 1 });
                File.WriteAllBytes(Path.Combine(D2, "Die_41", "CE_1 B_60.csv"), new byte[] { 3 });

                MissingJson = Path.Combine(Root, "missing.json");
            }

            public string Root { get; }
            public string InputXlsx { get; }
            public string OtherXlsx { get; }
            public string ScriptA { get; }
            public string ScriptB { get; }
            public string D1 { get; }
            public string D2 { get; }
            public string D3 { get; }
            public string MissingJson { get; }

            public void Dispose()
            {
                try { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            private static void WriteWorkbook(string path)
            {
                const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                var parts = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["xl/worksheets/sheet1.xml"] = $"<worksheet xmlns=\"{main}\"><sheetData><row r=\"1\"><c r=\"A1\"><v>1</v></c></row><row r=\"2\"><c r=\"A2\"><v>62</v></c></row><row r=\"3\"><c r=\"A3\"><v>60</v></c></row></sheetData></worksheet>",
                    ["xl/worksheets/sheet2.xml"] = $"<worksheet xmlns=\"{main}\"><sheetData><row r=\"1\"><c r=\"A1\"><v>1</v></c><c r=\"B1\"><v>2</v></c></row><row r=\"2\"><c r=\"B2\"><v>81</v></c></row></sheetData></worksheet>",
                    ["xl/worksheets/notes.xml"] = $"<worksheet xmlns=\"{main}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>非目标页保持不动</t></is></c></row></sheetData></worksheet>"
                };
                using FileStream fs = File.Open(path, FileMode.Create, FileAccess.Write);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
                foreach (KeyValuePair<string, string> kv in parts)
                {
                    ZipArchiveEntry entry = zip.CreateEntry(kv.Key);
                    using Stream stream = entry.Open();
                    byte[] bytes = Encoding.UTF8.GetBytes(kv.Value);
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
        }
    }
}
