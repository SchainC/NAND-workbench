using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features.Dppm;
using Workbench.Desktop.Features.Nand;
using Workbench.Desktop.Features.Notifications;
using Workbench.Desktop.Features.Overview;
using Workbench.Desktop.Features.Settings;
using Workbench.Desktop.Features.Todo;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class M3DesktopTests
    {
        private static void ResetToLight() => ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);

        private static T Find<T>(FrameworkElement root, string name) where T : class =>
            root.FindName(name) as T ?? throw new InvalidOperationException("Missing control: " + name);

        private static void Click(FrameworkElement root, string name) =>
            Find<Button>(root, name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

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

        private static T WaitTask<T>(Task<T> task, int timeoutMs = 15000)
        {
            PumpUntil(() => task.IsCompleted, timeoutMs);
            return task.GetAwaiter().GetResult();
        }

        private static void SafeClose(Window? window)
        {
            if (window == null) return;
            try { window.Close(); } catch (InvalidOperationException) { }
        }

        private static void SafeForceClose(MainWindow? window)
        {
            if (window == null) return;
            try { window.ForceClose(); } catch (InvalidOperationException) { }
        }

        private static void CloseAllPopups(MainWindow window)
        {
            foreach (ReminderPopupWindow popup in window.OpenPopups.ToList())
            {
                try { popup.ClosePopup(); } catch (InvalidOperationException) { }
            }
            StaRunner.PumpLayout();
        }

        private static bool HasThemeSlot(FrameworkElement element, string themeFile) =>
            element.Resources.MergedDictionaries.Any(d => d.Source != null &&
                d.Source.OriginalString.Replace('\\', '/').EndsWith(themeFile, StringComparison.OrdinalIgnoreCase));

        private static void AssertNoDropShadow(DependencyObject root)
        {
            if (root is UIElement ui)
                Assert.False(ui.Effect is DropShadowEffect, "Borderless dialog content must not carry DropShadowEffect.");
            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                if (child is DependencyObject dep) AssertNoDropShadow(dep);
            }
        }

        private static RecordingTaskCoordinator CreateRecordingCoordinator()
        {
            var coord = new RecordingTaskCoordinator(M2TestFactories.CreateRealCoordinator());
            coord.State.Settings.NotifyPopup = false;
            return coord;
        }

        private static WorkbenchServices BuildServices(
            ITaskStateCoordinator? coordinator = null,
            IDppmEngine? dppmEngine = null,
            IDppmWorkbookStore? dppmStore = null,
            IDppmFileDialogService? dppmDialogs = null,
            INandSessionParser? nandSessionParser = null,
            INandTimingEngine? nandTimingEngine = null,
            INandFolderScanner? nandFolderScanner = null,
            IRemoteSourceService? remoteSourceService = null,
            ISessionSyncService? sessionSyncService = null,
            INandDialogService? nandDialogs = null,
            ITaskDialogService? taskDialogService = null,
            string? stateDir = null)
        {
            string dir = stateDir ?? StaRunner.NewTempStateDir();
            return new WorkbenchServices(
                new FakePreferencesStore(stateDir: dir),
                new FakeLinkStore(dir, seedSamples: false),
                new FakeLinkUrlValidator(),
                new FakeLinkLauncher(),
                new FakeLinkLayoutPlanner(),
                new FakeTaskRowSync(),
                new FakeLinkDialogService(),
                taskCoordinator: coordinator ?? M2TestFactories.CreateRealCoordinator(),
                pathProbe: new FakePathProbeService(),
                folderLauncher: new FakeShellFolderLauncher(),
                taskDialogService: taskDialogService ?? new FakeTaskDialogService(),
                dppmEngine: dppmEngine,
                dppmWorkbookStore: dppmStore,
                nandPlanParser: new FakeNandPlanParser(),
                nandSessionParser: nandSessionParser ?? new FakeNandSessionParser(),
                nandTimingEngine: nandTimingEngine ?? new FakeNandTimingEngine(),
                nandFolderScanner: nandFolderScanner ?? new FakeNandFolderScanner(),
                remoteSourceService: remoteSourceService ?? new FakeRemoteSourceService(),
                sessionSyncService: sessionSyncService ?? new FakeSessionSyncService(),
                dppmFileDialogs: dppmDialogs ?? new FakeDppmFileDialogService(),
                nandDialogs: nandDialogs ?? new FakeNandDialogService());
        }

        private static NandTimingResult MakeFinalTiming(
            string chainFirstSessionPath,
            string die = "T1",
            string planHash = "ph1",
            DateTime? eta = null,
            string planPath = @"C:\plans\plan.json",
            double externalWaitSeconds = 120)
        {
            DateTime now = DateTime.Now;
            return new NandTimingResult
            {
                Status = "Done",
                Complete = true,
                Eta = eta ?? now.AddHours(1),
                ProvisionalEta = null,
                Die = die,
                Flow = "Generic",
                FlowName = "通用脚本",
                Plan = new NandPlanSnapshot
                {
                    Path = planPath,
                    Name = Path.GetFileName(planPath),
                    Title = Path.GetFileNameWithoutExtension(planPath),
                    Sha256 = planHash,
                    StepCount = 3
                },
                Chain = new List<NandSegmentSnapshot>
                {
                    new NandSegmentSnapshot
                    {
                        Session = new NandSessionSnapshot
                        {
                            Path = chainFirstSessionPath,
                            Name = Path.GetFileName(chainFirstSessionPath),
                            Script = "script.json",
                            Die = die
                        },
                        Relation = "Continue"
                    }
                },
                PreviousSegments = new List<NandSegmentSnapshot>(),
                Stages = new List<NandStageTiming>
                {
                    new NandStageTiming { Index = 0, Key = "erase", Folder = "Erase", Kind = "Once", Status = "Done", ObservedSeconds = 60, Progress = 1, ProgressMax = 1 },
                    new NandStageTiming { Index = 1, Key = "prog", Folder = "Prog", Kind = "Once", Status = "Unknown" },
                    new NandStageTiming { Index = 2, Key = "cyc", Folder = "Cycle", Kind = "Cycle", Status = "Estimated", Duplication = 100 }
                },
                KnownSeconds = 120,
                ObservedSeconds = 60,
                FirstEventTime = now.AddMinutes(-10),
                LastEventTime = now.AddMinutes(-5),
                ExternalWaitSeconds = externalWaitSeconds
            };
        }

        private static NandTimingResult MakeProvisionalTiming(
            string chainFirstSessionPath,
            string die = "T1",
            string planHash = "ph1",
            string planPath = @"C:\plans\plan.json")
        {
            NandTimingResult baseResult = MakeFinalTiming(chainFirstSessionPath, die, planHash, null, planPath);
            return new NandTimingResult
            {
                Status = "Partial",
                Complete = false,
                Eta = null,
                ProvisionalEta = DateTime.Now.AddHours(2),
                ProvisionalSeconds = 3600,
                ProvisionalUnknown = new List<string> { "prog" },
                Unknown = new List<string> { "prog" },
                Die = die,
                Flow = "Generic",
                FlowName = "通用脚本",
                Plan = baseResult.Plan,
                Chain = baseResult.Chain,
                PreviousSegments = new List<NandSegmentSnapshot>(),
                Stages = baseResult.Stages,
                KnownSeconds = 120,
                ObservedSeconds = 60,
                FirstEventTime = baseResult.FirstEventTime,
                LastEventTime = baseResult.LastEventTime,
                ExternalWaitSeconds = baseResult.ExternalWaitSeconds
            };
        }

        private static NandChainResult ResultFor(string chainId, NandTimingResult timing) =>
            new NandChainResult { ChainId = chainId, Timing = timing, MainPlan = timing.Plan };

        // ------------------------------------------------------------------
        // DPPM
        // ------------------------------------------------------------------

        [Fact]
        public void Dppm_LazyLoad_ExampleFill_SingleBatch_PresetHighlight() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var engine = new FakeDppmEngine();
                var store = new FakeDppmWorkbookStore();
                var dialogs = new FakeDppmFileDialogService();
                var v = new DppmView(engine, store, dialogs);

                Assert.Empty(v.Rows);
                Assert.Equal(string.Empty, v.Path);
                Assert.False(v.Dirty);
                Assert.Equal(0, store.ReadCalls);
                Assert.Equal(string.Empty, Find<TextBox>(v, "DppmTotal").Text);
                Assert.Equal("尚未选定保存文件", Find<TextBlock>(v, "DppmFile").Text);

                int batchBefore = engine.CalculateBatchCalls;
                Click(v, "DppmExample");

                Assert.Equal("301566", Find<TextBox>(v, "DppmTotal").Text);
                Assert.Equal("48", Find<TextBox>(v, "DppmDefective").Text);
                Assert.Equal("500", Find<TextBox>(v, "DppmTarget").Text);
                Assert.Equal("60", Find<TextBox>(v, "DppmConfidence").Text);
                Assert.Equal(1, engine.CalculateBatchCalls - batchBefore);
                Assert.Equal("Active", Find<Button>(v, "DppmConfidencePreset60").Tag as string);
                Assert.Null(Find<Button>(v, "DppmConfidencePreset90").Tag);
                Assert.Null(Find<Button>(v, "DppmConfidencePreset95").Tag);
                Assert.Null(Find<Button>(v, "DppmConfidencePreset99").Tag);
                Assert.StartsWith("≥", Find<TextBlock>(v, "DppmSampleCountValue").Text);

                Click(v, "DppmConfidencePreset90");
                Assert.Equal("90", Find<TextBox>(v, "DppmConfidence").Text);
                Assert.Equal("Active", Find<Button>(v, "DppmConfidencePreset90").Tag as string);
                Assert.Null(Find<Button>(v, "DppmConfidencePreset60").Tag);

                Click(v, "DppmConfidencePreset95");
                Assert.Equal("95", Find<TextBox>(v, "DppmConfidence").Text);
                Assert.Equal("Active", Find<Button>(v, "DppmConfidencePreset95").Tag as string);
                Assert.Null(Find<Button>(v, "DppmConfidencePreset90").Tag);

                Click(v, "DppmConfidencePreset99");
                Assert.Equal("99", Find<TextBox>(v, "DppmConfidence").Text);
                Assert.Equal("Active", Find<Button>(v, "DppmConfidencePreset99").Tag as string);

                Find<TextBox>(v, "DppmConfidence").Text = "95%";
                Assert.Equal("Active", Find<Button>(v, "DppmConfidencePreset95").Tag as string);
                Assert.Null(Find<Button>(v, "DppmConfidencePreset99").Tag);
                v.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Dppm_SingleVsSamplingIndependence_And_InvalidClears() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var v = new DppmView(new Workbench.Core.Dppm.DppmEngine(), new FakeDppmWorkbookStore(), new FakeDppmFileDialogService());
                var total = Find<TextBox>(v, "DppmTotal");
                var defective = Find<TextBox>(v, "DppmDefective");
                var target = Find<TextBox>(v, "DppmTarget");
                var batchError = Find<TextBlock>(v, "DppmBatchError");
                var sampleError = Find<TextBlock>(v, "DppmSampleError");
                var sampleCount = Find<TextBlock>(v, "DppmSampleCountValue");
                var sampleInfo = Find<TextBlock>(v, "DppmSampleInfo");
                var estimate = Find<TextBlock>(v, "DppmEstimate");
                var dppmValue = Find<TextBlock>(v, "DppmValue");
                var pill = Find<Border>(v, "DppmVerdictPill");

                target.Text = "500";
                defective.Text = "1";
                total.Text = "abc";

                Assert.False(string.IsNullOrEmpty(batchError.Text));
                Assert.Equal("—", dppmValue.Text);
                Assert.Equal("None", pill.Tag as string);
                Assert.False(Find<Button>(v, "DppmAddToBatch").IsEnabled);
                Assert.StartsWith("≥", sampleCount.Text);
                Assert.Equal(string.Empty, sampleError.Text);

                total.Text = "1000";
                Assert.Equal(string.Empty, batchError.Text);
                Assert.NotEqual("—", dppmValue.Text);

                target.Text = "abc";
                Assert.False(string.IsNullOrEmpty(sampleError.Text));
                Assert.Equal("—", sampleCount.Text);
                Assert.Equal(string.Empty, sampleInfo.Text);

                total.Text = string.Empty;
                defective.Text = string.Empty;
                target.Text = string.Empty;
                Assert.Equal("填写检验总数和不良件数。", estimate.Text);
                Assert.Equal(string.Empty, batchError.Text);
                Assert.Equal(string.Empty, sampleError.Text);
                Assert.Equal("None", pill.Tag as string);

                defective.Text = "2";
                target.Text = "500";
                Assert.Equal("请填写检验总数。", batchError.Text);
                Assert.Equal("—", dppmValue.Text);
                v.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Dppm_VerdictPills_AllFourStates() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var v = new DppmView(new Workbench.Core.Dppm.DppmEngine(), new FakeDppmWorkbookStore(), new FakeDppmFileDialogService());
                var total = Find<TextBox>(v, "DppmTotal");
                var defective = Find<TextBox>(v, "DppmDefective");
                var target = Find<TextBox>(v, "DppmTarget");
                var confidence = Find<TextBox>(v, "DppmConfidence");
                var pill = Find<Border>(v, "DppmVerdictPill");
                var verdictValue = Find<TextBlock>(v, "DppmVerdictValue");

                confidence.Text = "95";
                total.Text = "100000";
                defective.Text = "1";
                target.Text = "500";
                Assert.Equal("Pass", pill.Tag as string);
                Assert.Equal("合格", verdictValue.Text);
                Assert.True(Find<Button>(v, "DppmAddToBatch").IsEnabled);

                total.Text = "10000";
                defective.Text = "2";
                target.Text = "400";
                Assert.Equal("Warn", pill.Tag as string);
                Assert.False(string.IsNullOrEmpty(verdictValue.Text));

                total.Text = "1000";
                defective.Text = "10";
                target.Text = "500";
                Assert.Equal("Fail", pill.Tag as string);
                Assert.Equal("超标", verdictValue.Text);

                total.Text = "10000";
                defective.Text = "1";
                target.Text = string.Empty;
                Assert.Equal("None", pill.Tag as string);
                Assert.Equal("—", verdictValue.Text);
                v.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Dppm_GridVirtualization_F2SelectAllRemoveClear() => StaRunner.Run(() =>
        {
            ResetToLight();
            Window? host = null;
            try
            {
                var dialogs = new FakeDppmFileDialogService();
                var v = new DppmView(new Workbench.Core.Dppm.DppmEngine(), new FakeDppmWorkbookStore(), dialogs);
                host = new Window { Width = 1400, Height = 900, ShowInTaskbar = false, Content = v };
                host.Show();
                StaRunner.PumpLayout();

                var grid = Find<DataGrid>(v, "DppmGrid");
                Assert.False(grid.IsReadOnly);
                Assert.True(grid.EnableRowVirtualization);
                Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(grid));
                Assert.Equal(12, grid.Columns.Count);
                Assert.Equal(6, grid.Columns.Count(c => !c.IsReadOnly));
                var selectAll = grid.Columns.Select(c => c.Header).OfType<CheckBox>().First(c => c.Name == "DppmSelectAll");
                Assert.Same(selectAll, grid.Columns.Single(c => c.DisplayIndex == 0).Header);
                StaRunner.Pump(30);
                StaRunner.PumpLayout();
                Assert.False(selectAll.IsEnabled);

                Find<TextBox>(v, "DppmTotal").Text = "10000";
                Find<TextBox>(v, "DppmDefective").Text = "1";
                Find<TextBox>(v, "DppmTarget").Text = "500";
                v.AddToBatch();
                Find<TextBox>(v, "DppmTotal").Text = "20000";
                Find<TextBox>(v, "DppmDefective").Text = "2";
                Find<TextBox>(v, "DppmTarget").Text = "500";
                v.AddToBatch();
                Find<TextBox>(v, "DppmTotal").Text = "30000";
                Find<TextBox>(v, "DppmDefective").Text = "3";
                Find<TextBox>(v, "DppmTarget").Text = "500";
                v.AddToBatch();
                Assert.Equal(3, v.Rows.Count);

                StaRunner.Pump(30);
                StaRunner.PumpLayout();
                Assert.True(grid.HasItems);
                Assert.True(selectAll.IsEnabled);

                v.Rows[0].Selected = true;
                StaRunner.PumpLayout();
                Assert.False(selectAll.IsChecked == true);
                Assert.True(Find<Button>(v, "DppmRemoveRow").IsEnabled);

                selectAll.IsChecked = true;
                selectAll.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(v.Rows.All(r => r.Selected));
                Assert.True(selectAll.IsChecked == true);

                selectAll.IsChecked = false;
                selectAll.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(v.Rows.All(r => !r.Selected));

                v.Rows[0].Selected = true;
                v.Rows[2].Selected = true;
                DppmBatchRow middle = v.Rows[1];
                StaRunner.PumpLayout();
                Click(v, "DppmRemoveRow");
                Assert.Single(v.Rows);
                Assert.Same(middle, v.Rows[0]);
                Assert.False(Find<Button>(v, "DppmRemoveRow").IsEnabled);

                dialogs.ConfirmClearAllResult = false;
                Click(v, "DppmClearAll");
                Assert.Single(v.Rows);

                dialogs.ConfirmClearAllResult = true;
                Click(v, "DppmClearAll");
                Assert.Empty(v.Rows);
                StaRunner.Pump(30);
                StaRunner.PumpLayout();
                Assert.False(selectAll.IsEnabled);

                DppmBatchRow r1 = new DppmBatchRow { Total = "10000", Defective = "1", Target = "500" };
                DppmBatchRow r2 = new DppmBatchRow { Total = "20000", Defective = "1", Target = "500" };
                v.Rows.Add(r1);
                v.Rows.Add(r2);
                StaRunner.PumpLayout();

                DataGridColumn readOnlyCol = grid.Columns.First(c => c.IsReadOnly && c.DisplayIndex > 0);
                grid.SelectedItem = r2;
                grid.CurrentCell = new DataGridCellInfo(r2, readOnlyCol);
                PresentationSource source = PresentationSource.FromVisual(v)!;
                Assert.NotNull(source);

                var f2ReadOnly = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F2)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent
                };
                grid.RaiseEvent(f2ReadOnly);
                Assert.False(f2ReadOnly.Handled);

                DataGridColumn editCol = grid.Columns.First(c => !c.IsReadOnly);
                grid.ScrollIntoView(r2, editCol);
                grid.UpdateLayout();
                StaRunner.PumpLayout();
                grid.CurrentCell = new DataGridCellInfo(r2, editCol);

                var f2Edit = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F2)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent
                };
                grid.RaiseEvent(f2Edit);
                Assert.True(f2Edit.Handled);
                Assert.True(v.CommitEdits());
                grid.CancelEdit();

                v.Dispose();
            }
            finally
            {
                SafeClose(host);
                ResetToLight();
            }
        });

        [Fact]
        public void Dppm_OwnedWorkbook_BoundSave_DirtyPromptCancel() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                const string ownedPath = @"C:\books\owned.xlsx";
                var store = new FakeDppmWorkbookStore();
                store.Books[ownedPath] = new DppmWorkbookData
                {
                    IsOwned = true,
                    Confidence = 0.9m,
                    Rows = new System.Collections.ObjectModel.ObservableCollection<DppmBatchRow>
                    {
                        new DppmBatchRow { Total = "10000", Defective = "1", Target = "500", Lot = "L1" },
                        new DppmBatchRow { Total = "20000", Defective = "2", Target = "500", Lot = "L2" }
                    }
                };
                var dialogs = new FakeDppmFileDialogService { NextOpenPath = ownedPath };
                var v = new DppmView(new Workbench.Core.Dppm.DppmEngine(), store, dialogs);

                v.OpenWorkbook();
                Assert.Equal(ownedPath, v.Path);
                Assert.False(v.Dirty);
                Assert.Equal(2, v.Rows.Count);
                Assert.Equal("90", Find<TextBox>(v, "DppmBatchConfidence").Text);
                Assert.Equal(ownedPath, Find<TextBlock>(v, "DppmFile").Text);
                Assert.Equal("已加载专用工作簿。", Find<TextBlock>(v, "DppmFileMessage").Text);
                Assert.Equal(0.9m, v.ViewModel.Confidence);

                v.SaveWorkbook(false);
                Assert.Empty(dialogs.PickSaveCalls);
                Assert.Single(store.Writes);
                Assert.Equal(ownedPath, store.Writes[0].Path);
                Assert.True(store.Writes[0].Replace);
                Assert.False(v.Dirty);
                Assert.Equal("已保存批次记录。", Find<TextBlock>(v, "DppmFileMessage").Text);

                Find<TextBox>(v, "DppmBatchConfidence").Text = "95";
                Assert.True(v.Dirty);
                Assert.EndsWith(" · 未保存", Find<TextBlock>(v, "DppmFile").Text);

                dialogs.ConfirmDiscardResult = false;
                dialogs.NextOpenPath = @"C:\books\other.xlsx";
                int pickBefore = dialogs.PickOpenCalls;
                v.OpenWorkbook();
                Assert.Equal(pickBefore, dialogs.PickOpenCalls);
                Assert.Equal(1, dialogs.ConfirmDiscardCalls);
                Assert.Equal(ownedPath, v.Path);
                Assert.Equal(2, v.Rows.Count);

                v.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Dppm_ExternalWorkbook_SaveAs_CancelledSave_FailureKeepsState() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                const string externalPath = @"C:\books\external.xlsx";
                const string ownedPath = @"C:\books\owned.xlsx";
                var store = new FakeDppmWorkbookStore();
                store.Books[externalPath] = new DppmWorkbookData
                {
                    IsOwned = false,
                    Confidence = 0.95m,
                    Rows = new System.Collections.ObjectModel.ObservableCollection<DppmBatchRow>
                    {
                        new DppmBatchRow { Total = "50000", Defective = "2", Target = "500", Lot = "EXT1" }
                    }
                };
                store.Books[ownedPath] = new DppmWorkbookData
                {
                    IsOwned = true,
                    Confidence = 0.95m,
                    Rows = new System.Collections.ObjectModel.ObservableCollection<DppmBatchRow>
                    {
                        new DppmBatchRow { Total = "60000", Defective = "1", Target = "500", Lot = "OWN1" }
                    }
                };
                var dialogs = new FakeDppmFileDialogService { NextOpenPath = externalPath };
                var v = new DppmView(new Workbench.Core.Dppm.DppmEngine(), store, dialogs);

                v.OpenWorkbook();
                Assert.Equal(string.Empty, v.Path);
                Assert.True(v.Dirty);
                Assert.Equal("已导入外部工作簿；保存时请选择新文件。", Find<TextBlock>(v, "DppmFileMessage").Text);
                Assert.Contains("未保存", Find<TextBlock>(v, "DppmFile").Text);

                const string newCopy = @"C:\books\newcopy.xlsx";
                dialogs.NextSavePath = newCopy;
                v.SaveWorkbook(false);
                Assert.Single(store.Writes);
                Assert.Equal(newCopy, store.Writes[0].Path);
                Assert.False(store.Writes[0].Replace);
                Assert.DoesNotContain(store.Writes, w => string.Equals(w.Path, externalPath, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(newCopy, v.Path);
                Assert.False(v.Dirty);

                const string saveAsPath = @"C:\books\savedas.xlsx";
                dialogs.NextSavePath = saveAsPath;
                v.SaveWorkbook(true);
                Assert.Equal(2, store.Writes.Count);
                Assert.True(dialogs.PickSaveCalls.Last().IsSaveAs);
                Assert.Equal(saveAsPath, store.Writes[1].Path);
                Assert.False(store.Writes[1].Replace);
                Assert.Equal(saveAsPath, v.Path);

                dialogs.NextSavePath = null;
                v.SaveWorkbook(true);
                Assert.Equal(2, store.Writes.Count);
                Assert.Equal(saveAsPath, v.Path);

                store.ThrowOnWrite = new IOException("file locked");
                v.SaveWorkbook(false);
                Assert.StartsWith("无法保存批次记录：", Find<TextBlock>(v, "DppmFileMessage").Text);
                Assert.Equal(saveAsPath, v.Path);
                store.ThrowOnWrite = null;

                dialogs.ConfirmDiscardResult = true;
                store.ThrowOnRead = new InvalidDataException("corrupt zip");
                dialogs.NextOpenPath = @"C:\books\broken.xlsx";
                v.OpenWorkbook();
                Assert.StartsWith("无法加载批次记录，请检查文件：", Find<TextBlock>(v, "DppmFileMessage").Text);
                Assert.Equal(saveAsPath, v.Path);
                Assert.Single(v.Rows);
                Assert.Equal("EXT1", v.Rows[0].Lot);
                store.ThrowOnRead = null;

                dialogs.NextOpenPath = @"C:\books\notexcel.txt";
                v.OpenWorkbook();
                Assert.StartsWith("无法加载批次记录，请检查文件：", Find<TextBlock>(v, "DppmFileMessage").Text);
                Assert.Equal(saveAsPath, v.Path);

                dialogs.NextOpenPath = ownedPath;
                v.OpenWorkbook();
                Assert.Equal(ownedPath, v.Path);
                Assert.Equal("OWN1", v.Rows[0].Lot);
                v.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Dppm_DraftPreservedAcrossPageSwitch_ThemeSwitchNoItemsSourceSwap_NoStateJsonWrite() => StaRunner.Run(() =>
        {
            ResetToLight();
            string dir = StaRunner.NewTempStateDir();
            MainWindow? win = null;
            try
            {
                Directory.CreateDirectory(dir);
                var innerCoord = M2TestFactories.CreateRealCoordinator(dir);
                innerCoord.Save();
                string statePath = Path.Combine(dir, "state.json");
                Assert.True(File.Exists(statePath));
                byte[] beforeBytes = File.ReadAllBytes(statePath);
                var recorder = new RecordingTaskCoordinator(innerCoord) { SaveCalls = 0 };
                recorder.State.Settings.NotifyPopup = false;

                var store = new FakeDppmWorkbookStore();
                var dialogs = new FakeDppmFileDialogService { NextSavePath = @"C:\virtual\dppm.xlsx" };
                WorkbenchServices services = BuildServices(
                    coordinator: recorder,
                    dppmEngine: new Workbench.Core.Dppm.DppmEngine(),
                    dppmStore: store,
                    dppmDialogs: dialogs,
                    stateDir: dir);

                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();
                win.NavigateTo(WorkbenchPageId.Dppm);
                var dv = Assert.IsType<DppmView>(win.ActivePageView);
                var grid = Find<DataGrid>(dv, "DppmGrid");
                object itemsRef = grid.ItemsSource!;
                var totalBox = Find<TextBox>(dv, "DppmTotal");

                totalBox.Text = "12345";
                win.NavigateTo(WorkbenchPageId.Overview);
                win.NavigateTo(WorkbenchPageId.Dppm);
                Assert.Same(dv, win.ActivePageView);
                Assert.Equal("12345", totalBox.Text);

                dv.ApplyTheme(WorkbenchTheme.Dark);
                StaRunner.PumpLayout();
                Assert.True(HasThemeSlot(dv, "Resources/Theme.Dark.xaml"));
                Assert.True(ReferenceEquals(itemsRef, grid.ItemsSource));
                Assert.Same(dv.ViewModel.Rows, dv.Rows);
                Assert.Equal("12345", totalBox.Text);
                dv.ApplyTheme(WorkbenchTheme.Light);
                Assert.True(HasThemeSlot(dv, "Resources/Theme.Light.xaml"));
                Assert.False(HasThemeSlot(dv, "Resources/Theme.Dark.xaml"));

                int savesBeforeDppmEdits = recorder.SaveCalls;
                Find<TextBox>(dv, "DppmTotal").Text = "10000";
                Find<TextBox>(dv, "DppmDefective").Text = "1";
                Find<TextBox>(dv, "DppmTarget").Text = "500";
                dv.AddToBatch();
                Assert.Single(dv.Rows);
                dv.Rows[0].Selected = true;
                dv.RemoveRows(new[] { dv.Rows[0] });
                Assert.Empty(dv.Rows);

                dv.AddToBatch();
                dv.SaveWorkbook(true);
                Assert.Equal(1, store.WriteCalls);
                Assert.Equal(@"C:\virtual\dppm.xlsx", dv.Path);
                Assert.False(dv.Dirty);

                Assert.Equal(savesBeforeDppmEdits, recorder.SaveCalls);
                Assert.True(beforeBytes.SequenceEqual(File.ReadAllBytes(statePath)), "state.json bytes must remain untouched by DPPM operations.");
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });

        // ------------------------------------------------------------------
        // NAND
        // ------------------------------------------------------------------

        [Fact]
        public void Nand_AddRemoveClearSessions_Dedupe_TestComputerColumn() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                coord.State.Settings.LogRoots.Add(@"C:\");
                coord.State.Settings.LogRoot = @"C:\";
                var sp = new FakeNandSessionParser { PlanPathForSession = @"C:\plans\auto.json" };
                var nv = new NandView(coord, sp, new FakeNandTimingEngine(), new FakeNandFolderScanner(), new FakeRemoteSourceService(), new FakeNandDialogService());
                var grid = Find<DataGrid>(nv, "NandSessionGrid");
                Assert.True(grid.IsReadOnly);
                Assert.True(ReferenceEquals(nv.SessionRows, grid.ItemsSource));

                int added = nv.AddSessionPaths(new[] { @"C:\_wb_rdp\TESTPC01\session1.dat", @"C:\s\session2.dat" }, chainId: "chain1");
                Assert.Equal(2, added);
                Assert.Equal(2, nv.Segments.Count);
                Assert.Equal(2, nv.SessionRows.Count);
                Assert.Equal("TESTPC01", nv.SessionRows[0].TestComputer);
                Assert.Equal("本机", nv.SessionRows[1].TestComputer);
                Assert.Equal(@"C:\plans\auto.json", nv.SelectedJsonPath);

                int dup = nv.AddSessionPaths(new[] { @"C:\_wb_rdp\TESTPC01\session1.dat" }, chainId: "chain1");
                Assert.Equal(0, dup);
                Assert.Equal(2, nv.Segments.Count);

                grid.SelectedIndex = 0;
                StaRunner.PumpLayout();
                Assert.True(nv.RemoveSelectedSessions());
                Assert.Single(nv.Segments);
                Assert.Equal("session2.dat", Path.GetFileName(nv.Segments[0].SessionPath));

                nv.ClearSessions();
                Assert.Empty(nv.Segments);
                Assert.Empty(nv.SessionRows);
                Assert.Empty(nv.Results);
                Assert.Empty(nv.Estimates);
                Assert.Equal(string.Empty, nv.SelectedJsonPath);
                Assert.Equal("0", nv.ExternalWaitText);
                nv.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Nand_MultiFolderPicker_ClickToCancel_LastSessionDir_And_DragDrop() => StaRunner.Run(() =>
        {
            ResetToLight();
            string tempRoot = Path.Combine(Path.GetTempPath(), "wb-nand-ui-" + Guid.NewGuid().ToString("N"));
            string dirA = Path.Combine(tempRoot, "run_a");
            string dirB = Path.Combine(tempRoot, "run_b");
            string datFile = Path.Combine(tempRoot, "session_drop.dat");
            string txtFile = Path.Combine(tempRoot, "notes.txt");
            try
            {
                Directory.CreateDirectory(dirA);
                Directory.CreateDirectory(dirB);
                File.WriteAllText(datFile, "<Script> s.json\n<Die> 1\n", System.Text.Encoding.UTF8);
                File.WriteAllText(txtFile, "not a dat file", System.Text.Encoding.UTF8);

                var coord = CreateRecordingCoordinator();
                var scanner = new FakeNandFolderScanner { GatedMode = true };
                var dialogs = new FakeNandDialogService();
                var nv = new NandView(coord, new FakeNandSessionParser(), new FakeNandTimingEngine(), scanner, new FakeRemoteSourceService(), dialogs);

                var addBtn = Find<Button>(nv, "NandAdd");
                var grid = Find<DataGrid>(nv, "NandSessionGrid");
                var emptyText = Find<TextBlock>(nv, "NandSessionEmpty");
                var detail = Find<TextBox>(nv, "NandDetail");

                Assert.Equal("选择文件夹（可多选）", addBtn.Content.ToString());
                Assert.Equal(152.0, addBtn.MinWidth);
                Assert.Null(addBtn.ContextMenu);
                Assert.True(grid.AllowDrop);
                Assert.Equal("尚未导入 session，可点右上「选择文件夹（可多选）」或直接拖入文件夹", emptyText.Text);

                // Click while idle -> multi-folder picker, persists parent as LastSessionDir, starts one scan job.
                dialogs.NextSessionFolders = new[] { dirA + "\\", dirB };
                int savesBefore = coord.SaveCalls;
                Click(nv, "NandAdd");

                Assert.Equal(1, dialogs.PickSessionFoldersCalls);
                Assert.Equal(tempRoot, coord.State.Settings.LastSessionDir);
                Assert.Equal(savesBefore + 1, coord.SaveCalls);
                Assert.True(nv.IsScanning);
                Assert.Equal("取消扫描", addBtn.Content.ToString());
                Assert.Single(scanner.Pending);
                Assert.Equal(new[] { dirA, dirB }, scanner.Pending[0].FolderPaths);

                // Click while scanning -> cancels active scan without opening dialog again.
                Click(nv, "NandAdd");
                Assert.Equal(1, dialogs.PickSessionFoldersCalls);
                Assert.False(nv.IsScanning);
                Assert.True(scanner.Pending[0].Token.IsCancellationRequested);
                Assert.Equal("选择文件夹（可多选）", addBtn.Content.ToString());
                Assert.Equal("已取消扫描，已导入的 session 保持原样。", detail.Text);

                scanner.Pending[0].Tcs.SetResult(new NandFolderScanResult
                {
                    Items = { new NandImportedSegmentItem { SessionPath = Path.Combine(dirA, "late.dat") } }
                });
                PumpUntil(() => true);
                StaRunner.Pump(40);
                Assert.Empty(nv.Segments);

                // Coordinator Save failure when updating LastSessionDir rolls back and still proceeds to scan.
                string prevLast = coord.State.Settings.LastSessionDir!;
                coord.ThrowOnSave = true;
                dialogs.NextSessionFolders = new[] { Path.Combine(dirA, "sub_does_not_exist") };
                Click(nv, "NandAdd");
                Assert.Equal(prevLast, coord.State.Settings.LastSessionDir);
                coord.ThrowOnSave = false;

                // Drag-drop invalid item -> warning message.
                WaitTask(nv.HandleSessionDropAsync(new DataObject(DataFormats.FileDrop, new[] { txtFile })));
                Assert.Equal("请拖入包含 session*.dat 的文件夹。", detail.Text);
                Assert.Empty(nv.Segments);

                // Drag-drop non-FileDrop -> ignored cleanly.
                WaitTask(nv.HandleSessionDropAsync(new DataObject(DataFormats.Text, "plain text")));
                Assert.Empty(nv.Segments);

                // Drag-drop .dat file -> added synchronously.
                WaitTask(nv.HandleSessionDropAsync(new DataObject(DataFormats.FileDrop, new[] { datFile })));
                Assert.Single(nv.Segments);
                Assert.Equal(datFile, nv.Segments[0].SessionPath);

                // Drag-drop folder -> triggers ScanFoldersAsync and imports discovered session.
                Task dropFoldersTask = nv.HandleSessionDropAsync(new DataObject(DataFormats.FileDrop, new[] { dirA, dirB }));
                Assert.True(nv.IsScanning);
                PendingFolderScan dropScan = scanner.Pending.Last();
                Assert.Equal(new[] { dirA, dirB }, dropScan.FolderPaths);
                dropScan.Tcs.SetResult(new NandFolderScanResult
                {
                    Items = { new NandImportedSegmentItem { SessionPath = Path.Combine(dirB, "sessionB.dat"), Die = "5" } },
                    ScannedCount = 1
                });
                WaitTask(dropFoldersTask);
                Assert.False(nv.IsScanning);
                Assert.Equal(2, nv.Segments.Count);
                Assert.Equal("sessionB.dat", Path.GetFileName(nv.Segments[1].SessionPath));
                nv.Dispose();
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
                ResetToLight();
            }
        });

        [Fact]
        public void Nand_FolderScanAsync_Cancel_And_StaleGenerationDiscard() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var scanner = new FakeNandFolderScanner { GatedMode = true };
                var nv = new NandView(coord, new FakeNandSessionParser(), new FakeNandTimingEngine(), scanner, new FakeRemoteSourceService(), new FakeNandDialogService());

                Task s1 = nv.StartFolderScanAsync(@"C:\scanCancel");
                Assert.True(nv.IsScanning);
                Assert.Single(scanner.Pending);
                Assert.False(scanner.Pending[0].Token.IsCancellationRequested);

                nv.CancelFolderScan();
                Assert.False(nv.IsScanning);
                Assert.True(scanner.Pending[0].Token.IsCancellationRequested);
                scanner.Pending[0].Tcs.SetResult(new NandFolderScanResult
                {
                    Items = { new NandImportedSegmentItem { SessionPath = @"C:\scanCancel\sessionA.dat" } }
                });
                WaitTask(s1);
                Assert.Empty(nv.Segments);

                Task staleA = nv.StartFolderScanAsync(@"C:\scanA");
                Assert.Equal(2, scanner.Pending.Count);
                Task freshB = nv.StartFolderScanAsync(@"C:\scanB");
                Assert.Equal(3, scanner.Pending.Count);
                Assert.True(scanner.Pending[1].Token.IsCancellationRequested);
                Assert.False(scanner.Pending[2].Token.IsCancellationRequested);

                PendingFolderScan reqA = scanner.Pending[1];
                PendingFolderScan reqB = scanner.Pending[2];
                reqB.Tcs.SetResult(new NandFolderScanResult
                {
                    Items = { new NandImportedSegmentItem { SessionPath = @"C:\scanB\b1.dat" } }
                });
                WaitTask(freshB);
                Assert.Single(nv.Segments);
                Assert.Equal("b1.dat", Path.GetFileName(nv.Segments[0].SessionPath));
                Assert.False(nv.IsScanning);

                reqA.Tcs.SetResult(new NandFolderScanResult
                {
                    Items = { new NandImportedSegmentItem { SessionPath = @"C:\scanA\a1.dat" } }
                });
                WaitTask(staleA);
                Assert.Single(nv.Segments);
                Assert.Equal("b1.dat", Path.GetFileName(nv.Segments[0].SessionPath));
                Assert.False(nv.IsScanning);
                nv.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Nand_MultiChainSelection_And_StaleRecalcDiscard() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var te = new FakeNandTimingEngine();
                var nv = new NandView(coord, new FakeNandSessionParser(), te, new FakeNandFolderScanner(), new FakeRemoteSourceService(), new FakeNandDialogService());
                Assert.Equal(1, nv.AddSessionPaths(new[] { @"C:\s\c1.dat" }, chainId: "c1"));
                Assert.Equal(1, nv.AddSessionPaths(new[] { @"C:\s\c2.dat" }, chainId: "c2"));

                NandTimingResult t1 = MakeFinalTiming(@"C:\s\c1.dat", die: "D1", planHash: "ph1");
                NandTimingResult t2 = MakeFinalTiming(@"C:\s\c2.dat", die: "D2", planHash: "ph2");
                te.SyncChainsFunc = items => items.Select(w => ResultFor(
                    w.ChainId,
                    w.Segments[0].SessionPath.EndsWith("c1.dat", StringComparison.OrdinalIgnoreCase) ? t1 : t2)).ToList();

                WaitTask(nv.StartRecalcAsync());
                Assert.Equal(2, nv.Results.Count);
                Assert.Equal(2, nv.SessionRows.Count);
                Assert.NotEqual("—", Find<TextBlock>(nv, "NandEta").Text);

                var grid = Find<DataGrid>(nv, "NandSessionGrid");
                grid.SelectedIndex = 1;
                StaRunner.PumpLayout();
                Assert.NotNull(nv.Timing);
                Assert.Equal("D2", nv.Timing!.Die);
                Assert.Equal("c2", nv.SelectedChain);
                Assert.Equal(3, nv.StageRows.Count);

                grid.SelectedIndex = 0;
                StaRunner.PumpLayout();
                Assert.NotNull(nv.Timing);
                Assert.Equal("D1", nv.Timing!.Die);
                Assert.Equal("c1", nv.SelectedChain);

                var gates = new List<PendingRecalcGate>();
                te.CalculateChainsFunc = (items, now, ct) =>
                {
                    var gate = new PendingRecalcGate { Token = ct, Items = items.ToList() };
                    gates.Add(gate);
                    return gate.Tcs.Task;
                };

                Task r1 = nv.StartRecalcAsync();
                Assert.True(nv.IsRecalculating);
                Assert.False(Find<Button>(nv, "NandRecalc").IsEnabled);
                Task r2 = nv.StartRecalcAsync();
                Assert.Equal(2, gates.Count);
                Assert.True(gates[0].Token.IsCancellationRequested);

                NandTimingResult freshTiming = MakeFinalTiming(@"C:\s\c1.dat", die: "D2new", planHash: "phNew");
                gates[1].Tcs.SetResult(gates[1].Items.Select(it =>
                {
                    var copy = MakeFinalTiming(it.Segments[0].SessionPath, die: "D2new", planHash: "phNew");
                    return ResultFor(it.ChainId, copy);
                }).ToList());
                Assert.NotNull(freshTiming);
                WaitTask(r2);
                Assert.False(nv.IsRecalculating);
                Assert.True(Find<Button>(nv, "NandRecalc").IsEnabled);
                Assert.Equal("D2new", nv.Results[0].Timing!.Die);
                Assert.Equal("D2new", nv.Timing!.Die);

                NandTimingResult staleTiming = MakeFinalTiming(@"C:\s\c1.dat", die: "STALE", planHash: "phStale");
                string firstChainId = nv.Segments[0].ChainId;
                gates[0].Tcs.SetResult(new List<NandChainResult>
                {
                    new NandChainResult { ChainId = firstChainId, Timing = staleTiming, MainPlan = staleTiming.Plan }
                });
                WaitTask(r1);
                Assert.Equal("D2new", nv.Results[0].Timing!.Die);
                Assert.Equal("D2new", nv.Timing!.Die);
                nv.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        private sealed class PendingRecalcGate
        {
            public CancellationToken Token { get; init; }
            public List<NandChainWorkItem> Items { get; init; } = new List<NandChainWorkItem>();
            public TaskCompletionSource<List<NandChainResult>> Tcs { get; } =
                new TaskCompletionSource<List<NandChainResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        [Fact]
        public void Nand_PerChainManualStageEstimates_And_DiagnosticsToggle() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var te = new FakeNandTimingEngine();
                var dialogs = new FakeNandDialogService();
                var nv = new NandView(coord, new FakeNandSessionParser(), te, new FakeNandFolderScanner(), new FakeRemoteSourceService(), dialogs);
                nv.AddSessionPaths(new[] { @"C:\s\c1.dat" }, chainId: "c1");
                nv.AddSessionPaths(new[] { @"C:\s\c2.dat" }, chainId: "c2");

                te.CalculateChainsFunc = (items, now, ct) =>
                {
                    var list = new List<NandChainResult>();
                    foreach (NandChainWorkItem w in items)
                    {
                        NandTimingResult t = MakeFinalTiming(w.Segments[0].SessionPath, die: w.ChainId == "c1" ? "D1" : "D2", planHash: w.ChainId + "-hash");
                        t = new NandTimingResult
                        {
                            Status = t.Status,
                            Complete = t.Complete,
                            Eta = t.Eta,
                            Die = t.Die,
                            Plan = t.Plan,
                            Chain = t.Chain,
                            Stages = new List<NandStageTiming>
                            {
                                new NandStageTiming { Index = 0, Key = "stUnknown", Folder = "U", Kind = "Once", Status = "Unknown" },
                                new NandStageTiming { Index = 1, Key = "stDone", Folder = "D", Kind = "Once", Status = "Done" },
                                new NandStageTiming { Index = 2, Key = "stUser", Folder = "UE", Kind = "Once", Status = "UserEstimate" },
                                new NandStageTiming { Index = 3, Key = "stCycle", Folder = "C", Kind = "Cycle", Status = "Unknown" }
                            }
                        };
                        list.Add(ResultFor(w.ChainId, t));
                    }
                    return Task.FromResult(list);
                };

                WaitTask(nv.StartRecalcAsync());
                var stageGrid = Find<DataGrid>(nv, "NandStageGrid");
                Assert.False(stageGrid.IsReadOnly);
                Assert.Equal(4, nv.StageRows.Count);

                NandStageRow rUnknown = nv.StageRows.Single(r => r.StageKey == "stUnknown");
                NandStageRow rDone = nv.StageRows.Single(r => r.StageKey == "stDone");
                NandStageRow rUser = nv.StageRows.Single(r => r.StageKey == "stUser");
                NandStageRow rCycle = nv.StageRows.Single(r => r.StageKey == "stCycle");
                Assert.False(rUnknown.EstimateReadOnly);
                Assert.True(rDone.EstimateReadOnly);
                Assert.False(rUser.EstimateReadOnly);
                Assert.True(rCycle.EstimateReadOnly);

                Assert.True(nv.CommitEstimateTextBox(new TextBox { DataContext = rUnknown, Text = "12.5" }));
                PumpUntil(() => !nv.IsRecalculating);
                Assert.True(nv.Estimates.ContainsKey("c1"));
                Assert.Equal(12.5, nv.Estimates["c1"].Minutes["stUnknown"]);
                Assert.Equal("c1-hash", nv.Estimates["c1"].PlanHash);
                Assert.NotNull(te.LastReceivedChains);
                NandChainWorkItem c1Work = te.LastReceivedChains!.Single(w => w.ChainId == "c1");
                Assert.NotNull(c1Work.Estimates);
                Assert.Equal(12.5, c1Work.Estimates!.Minutes["stUnknown"]);

                NandStageRow doneRowNow = nv.StageRows.Single(r => r.StageKey == "stDone");
                Assert.False(nv.CommitEstimateTextBox(new TextBox { DataContext = doneRowNow, Text = "99" }));
                Assert.False(nv.Estimates["c1"].Minutes.ContainsKey("stDone"));

                Assert.False(nv.CommitEstimateTextBox(new TextBox { DataContext = nv.StageRows.Single(r => r.StageKey == "stUnknown"), Text = "-5" }));
                Assert.Contains("请输入大于 0 的分钟数。", dialogs.InfoMessages);
                Assert.Equal(12.5, nv.Estimates["c1"].Minutes["stUnknown"]);
                PumpUntil(() => !nv.IsRecalculating);

                Assert.False(nv.Estimates.ContainsKey("c2"));

                Find<DataGrid>(nv, "NandSessionGrid").SelectedIndex = 1;
                StaRunner.PumpLayout();
                Assert.Equal("c2", nv.SelectedChain);
                NandStageRow c2Row = nv.StageRows.Single(r => r.StageKey == "stUnknown");
                Assert.True(nv.CommitEstimateTextBox(new TextBox { DataContext = c2Row, Text = "7.5" }));
                PumpUntil(() => !nv.IsRecalculating);
                Assert.True(nv.Estimates.TryGetValue("c2", out NandChainEstimates? c2Est));
                Assert.Equal(7.5, c2Est!.Minutes["stUnknown"]);
                Assert.Equal("c2-hash", c2Est.PlanHash);
                Assert.Equal(12.5, nv.Estimates["c1"].Minutes["stUnknown"]);

                bool initial = nv.DiagnosticsExpanded;
                string initialLabel = initial ? "收起诊断" : "展开诊断";
                Assert.Equal(initialLabel, Find<Button>(nv, "NandDiagToggle").Content.ToString());
                nv.ToggleDiagnostics();
                Assert.Equal(!initial, nv.DiagnosticsExpanded);
                Assert.Equal(initial ? "展开诊断" : "收起诊断", Find<Button>(nv, "NandDiagToggle").Content.ToString());
                nv.ToggleDiagnostics();
                Assert.Equal(initial, nv.DiagnosticsExpanded);
                nv.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Nand_ResumeDialog_BorderlessNoShadow_ThemeTracking_Validation() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var sp = new FakeNandSessionParser();
                var dlg = new DialogResumeWindow(sp);
                Assert.Equal(WindowStyle.None, dlg.WindowStyle);
                Assert.False(dlg.AllowsTransparency);
                Assert.Equal(ResizeMode.NoResize, dlg.ResizeMode);
                Assert.Null(dlg.DialogPanel.Effect);
                AssertNoDropShadow(dlg.DialogPanel);

                dlg.ApplyTheme(WorkbenchTheme.Dark);
                Assert.True(HasThemeSlot(dlg, "Resources/Theme.Dark.xaml"));
                Assert.False(HasThemeSlot(dlg, "Resources/Theme.Light.xaml"));
                dlg.ApplyTheme(WorkbenchTheme.Light);
                Assert.True(HasThemeSlot(dlg, "Resources/Theme.Light.xaml"));
                Assert.False(HasThemeSlot(dlg, "Resources/Theme.Dark.xaml"));

                const string sessPath = @"C:\logs\sessionA.dat";
                const string jsonPath = @"C:\plans\planA.json";
                dlg.FileExistsOverride = p => string.Equals(p, sessPath, StringComparison.Ordinal) || string.Equals(p, jsonPath, StringComparison.Ordinal);

                dlg.SetSessionPath(string.Empty, autoFindJson: false);
                Assert.False(dlg.TryConfirm());
                Assert.False(string.IsNullOrEmpty(dlg.ErrorText));

                dlg.SetSessionPath(@"C:\logs\missing.dat", autoFindJson: false);
                Assert.False(dlg.TryConfirm());
                Assert.Contains("session", dlg.ErrorText);

                sp.PlanPathForSession = jsonPath;
                dlg.SetSessionPath(sessPath, autoFindJson: true);
                Assert.Equal(jsonPath, dlg.JsonPath);

                dlg.Relation = "NewSegment";
                dlg.JsonPath = string.Empty;
                sp.PlanPathForSession = null;
                Assert.False(dlg.TryConfirm());
                Assert.Contains("JSON", dlg.ErrorText);

                dlg.JsonPath = jsonPath;
                Assert.True(dlg.TryConfirm());
                Assert.True(dlg.Confirmed);
                Assert.True(dlg.DialogResultValue);
                Assert.NotNull(dlg.Result);
                Assert.Equal(sessPath, dlg.Result!.SessionPath);
                Assert.Equal("NewSegment", dlg.Result.Relation);
                Assert.Equal(jsonPath, dlg.Result.Json);

                var contDlg = new DialogResumeWindow(sp) { FileExistsOverride = dlg.FileExistsOverride };
                sp.PlanPathForSession = null;
                contDlg.Relation = "Continue";
                contDlg.SetSessionPath(sessPath, autoFindJson: true);
                Assert.True(contDlg.TryConfirm());
                Assert.NotNull(contDlg.Result);
                Assert.Equal("Continue", contDlg.Result!.Relation);
                Assert.Null(contDlg.Result.Json);
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Nand_EtaDialog_BorderlessNoShadow_ProvisionalFinal_ThemeTracking_Validation() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                NandTimingResult prov = MakeProvisionalTiming(@"C:\logs\sessionP.dat", die: "TP");
                var dlg = new DialogEtaWindow(prov, "默认临时标题", new FakeNandTimingEngine());
                Assert.True(DialogEtaWindow.IsProvisional(prov));
                Assert.False(DialogEtaWindow.IsProvisional(MakeFinalTiming(@"C:\logs\sessionF.dat")));
                Assert.Equal(WindowStyle.None, dlg.WindowStyle);
                Assert.False(dlg.AllowsTransparency);
                Assert.Equal(ResizeMode.NoResize, dlg.ResizeMode);
                Assert.Null(dlg.DialogPanel.Effect);
                AssertNoDropShadow(dlg.DialogPanel);
                Assert.Contains("暂不写入截止时间", dlg.InfoText);
                Assert.Contains("最近检查点：", dlg.InfoText);

                dlg.ApplyTheme(WorkbenchTheme.Dark);
                Assert.True(HasThemeSlot(dlg, "Resources/Theme.Dark.xaml"));
                Assert.False(HasThemeSlot(dlg, "Resources/Theme.Light.xaml"));
                dlg.ApplyTheme(WorkbenchTheme.Light);
                Assert.True(HasThemeSlot(dlg, "Resources/Theme.Light.xaml"));

                dlg.TitleText = "   ";
                Assert.False(dlg.TryConfirm());
                Assert.False(string.IsNullOrEmpty(dlg.ErrorText));

                dlg.TitleText = "  临时任务标题  ";
                dlg.Notes = "备注内容";
                dlg.AutoSync = false;
                Assert.True(dlg.TryConfirm());
                Assert.True(dlg.Confirmed);
                Assert.True(dlg.DialogResultValue);
                Assert.NotNull(dlg.Result);
                Assert.Equal("临时任务标题", dlg.Result!.Title);
                Assert.False(dlg.Result.AutoSync);
                Assert.Equal("备注内容", dlg.Result.Notes);

                NandTimingResult finalTiming = MakeFinalTiming(@"C:\logs\sessionF.dat", die: "TF");
                var finalDlg = new DialogEtaWindow(finalTiming, "最终标题");
                Assert.Contains("截止：", finalDlg.InfoText);
                Assert.DoesNotContain("暂不写入截止时间", finalDlg.InfoText);
                Assert.True(finalDlg.TryConfirm());
                Assert.Equal("最终标题", finalDlg.Result!.Title);
                Assert.True(finalDlg.Result.AutoSync);
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Nand_BindAll_ProvisionalBind_NoDowngrade_And_OpenBindingRoundTrip() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var te = new FakeNandTimingEngine();
                var dialogs = new FakeNandDialogService();
                var nv = new NandView(coord, new FakeNandSessionParser(), te, new FakeNandFolderScanner(), new FakeRemoteSourceService(), dialogs);
                int tasksChanged = 0;
                nv.TasksChanged += (_, _) => tasksChanged++;
                TaskModel? openedViaCallback = null;
                nv.OpenBoundTaskCallback = t => openedViaCallback = t;

                NandTimingResult t1 = MakeFinalTiming(@"C:\s\c1.dat", die: "D1", planHash: "ph1", planPath: @"C:\plans\planA.json", externalWaitSeconds: 300);
                NandTimingResult t2 = MakeFinalTiming(@"C:\s\c2.dat", die: "D2", planHash: "ph2", planPath: @"C:\plans\planB.json", externalWaitSeconds: 60);
                te.SyncChainsFunc = items => items.Select(w =>
                {
                    NandTimingResult t = w.Segments[0].SessionPath.EndsWith("c1.dat", StringComparison.OrdinalIgnoreCase) ? t1 : t2;
                    return ResultFor(w.ChainId, t);
                }).ToList();

                nv.AddSessionPaths(new[] { @"C:\s\c1.dat" }, chainId: "c1");
                nv.AddSessionPaths(new[] { @"C:\s\c2.dat" }, chainId: "c2");
                WaitTask(nv.StartRecalcAsync());

                int baseTasks = coord.State.Tasks.Count;
                int baseSaves = coord.SaveCalls;
                Assert.True(nv.BindAllToTodo());
                Assert.Equal(baseTasks + 2, coord.State.Tasks.Count);
                Assert.Equal(baseSaves + 1, coord.SaveCalls);
                Assert.Equal(1, tasksChanged);
                Assert.NotNull(openedViaCallback);
                Assert.True(Find<Button>(nv, "NandBind").IsEnabled);

                List<TaskModel> bound = coord.State.Tasks.Where(t => t.Kind == TaskKind.NandEta).ToList();
                Assert.Equal(2, bound.Count);
                foreach (TaskModel bt in bound)
                {
                    Assert.False(string.IsNullOrEmpty(bt.Due));
                    Assert.Equal("final", bt.Binding!.EtaKind);
                    Assert.Equal("final", NandBindingData.FromModel(bt.Binding).EtaKind);
                    Assert.True(bt.AutoSync);
                }

                Assert.True(nv.BindAllToTodo());
                Assert.Equal(baseTasks + 2, coord.State.Tasks.Count);

                NandTimingResult prov = MakeProvisionalTiming(@"C:\s\p3.dat", die: "D3", planHash: "ph3");
                nv.ViewModel.Timing = prov;
                dialogs.NextEtaResult = new NandEtaDialogResult { Title = "临时待办标题", AutoSync = true, Notes = "n1" };
                Assert.True(nv.BindCurrentWithConfirm());
                Assert.Equal(1, dialogs.ShowEtaCalls);
                Assert.Equal(baseTasks + 3, coord.State.Tasks.Count);
                TaskModel provTask = coord.State.Tasks.Single(t => t.Title == "临时待办标题");
                Assert.Null(provTask.Due);
                Assert.Equal(TaskKind.NandEta, provTask.Kind);
                Assert.Equal("provisional", provTask.Binding!.EtaKind);
                Assert.Equal("provisional", NandBindingData.FromModel(provTask.Binding).EtaKind);
                Assert.True(NandBindingData.FromModel(provTask.Binding).Segments.Count >= 1);

                nv.ViewModel.Timing = MakeProvisionalTiming(@"C:\s\p4.dat", die: "D4", planHash: "ph4");
                dialogs.NextEtaResult = null;
                Assert.False(nv.BindCurrentWithConfirm());
                Assert.Equal(baseTasks + 3, coord.State.Tasks.Count);

                TaskModel finalTask = coord.State.Tasks.First(t => t.Title != "临时待办标题" && t.Kind == TaskKind.NandEta);
                NandBindingData finalBinding = NandBindingData.FromModel(finalTask.Binding);
                string finalFirstSession = finalBinding.Segments[0].SessionPath;
                NandTimingResult matchingProv = MakeProvisionalTiming(finalFirstSession, die: finalBinding.Die!, planHash: finalBinding.PlanHash!);

                TaskModel directUpdated = NandViewModel.UpdateTaskFromTiming(finalTask, matchingProv);
                Assert.Equal("final", directUpdated.Binding!.EtaKind);
                Assert.Equal(finalTask.Due, directUpdated.Due);
                Assert.Equal(finalFirstSession, NandBindingData.FromModel(directUpdated.Binding).Segments[0].SessionPath);

                string dueBefore = finalTask.Due!;
                int showEtaBefore = dialogs.ShowEtaCalls;
                nv.ViewModel.Timing = matchingProv;
                Assert.True(nv.BindCurrentWithConfirm());
                Assert.Equal(showEtaBefore, dialogs.ShowEtaCalls);
                TaskModel stillFinal = coord.State.Tasks.Single(t => t.Id == finalTask.Id);
                Assert.Equal("final", stillFinal.Binding!.EtaKind);
                Assert.Equal(dueBefore, stillFinal.Due);

                var rtTiming = MakeFinalTiming(@"C:\rt\s1.dat", die: "RT", planHash: "phRT", planPath: @"C:\plans\roundtrip.json", externalWaitSeconds: 120);
                TaskModel rtTask = NandViewModel.CreateTaskFromTiming(rtTiming, "往返任务", true, string.Empty);
                te.SyncChainsFunc = items => items.Select(w =>
                {
                    var copy = MakeFinalTiming(w.Segments[0].SessionPath, die: "RT", planHash: "phRT", planPath: @"C:\plans\roundtrip.json", externalWaitSeconds: 120);
                    return ResultFor(w.ChainId, copy);
                }).ToList();
                nv.OpenBinding(rtTask);
                Assert.Single(nv.Segments);
                Assert.Equal(@"C:\plans\roundtrip.json", nv.SelectedJsonPath);
                Assert.Equal("2", nv.ExternalWaitText);
                Assert.NotNull(te.LastReceivedChains);
                Assert.Equal(2.0, te.LastReceivedChains![0].ExternalWaitMinutes);
                Assert.Equal(@"C:\plans\roundtrip.json", te.LastReceivedChains[0].SelectedJsonPath);
                Assert.Single(nv.Results);
                Assert.Equal("RT", nv.Timing!.Die);
                nv.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Nand_Bind_SaveFailureRollback_RestoresExactTaskList() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var te = new FakeNandTimingEngine { SyncChainsFunc = items => items.Select(w => ResultFor(w.ChainId, MakeFinalTiming(w.Segments[0].SessionPath))).ToList() };
                var dialogs = new FakeNandDialogService { NextEtaResult = new NandEtaDialogResult { Title = "不会保存", AutoSync = true } };
                var nv = new NandView(coord, new FakeNandSessionParser(), te, new FakeNandFolderScanner(), new FakeRemoteSourceService(), dialogs);

                nv.AddSessionPaths(new[] { @"C:\s\c1.dat" }, chainId: "c1");
                WaitTask(nv.StartRecalcAsync());

                List<TaskModel> originalList = coord.State.Tasks;
                int originalCount = originalList.Count;
                int tasksChanged = 0;
                nv.TasksChanged += (_, _) => tasksChanged++;

                coord.ThrowOnSave = true;
                Assert.False(nv.BindAllToTodo());
                Assert.Same(originalList, coord.State.Tasks);
                Assert.Equal(originalCount, coord.State.Tasks.Count);
                Assert.True(coord.SaveCalls >= 1);
                Assert.NotEmpty(dialogs.InfoMessages);
                Assert.Equal(0, tasksChanged);

                nv.ViewModel.Timing = MakeFinalTiming(@"C:\s\freshNew.dat", die: "NEW", planHash: "phNew");
                Assert.False(nv.BindCurrentWithConfirm());
                Assert.Same(originalList, coord.State.Tasks);
                Assert.Equal(originalCount, coord.State.Tasks.Count);
                Assert.Contains(dialogs.InfoMessages, m => m.StartsWith("待办保存失败：", StringComparison.Ordinal));

                coord.ThrowOnSave = false;
                Assert.True(nv.BindCurrentWithConfirm());
                Assert.Equal(originalCount + 1, coord.State.Tasks.Count);
                Assert.NotSame(originalList, coord.State.Tasks);
                nv.Dispose();
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Nand_ClosedHost_DisposesViewAndCancelsInFlightWork() => StaRunner.Run(() =>
        {
            ResetToLight();
            Window? host = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                var te = new FakeNandTimingEngine();
                var nv = new NandView(coord, new FakeNandSessionParser(), te, new FakeNandFolderScanner(), new FakeRemoteSourceService(), new FakeNandDialogService());
                nv.AddSessionPaths(new[] { @"C:\s\close1.dat" }, chainId: "c1");

                var tcs = new TaskCompletionSource<List<NandChainResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
                te.CalculateChainsFunc = (items, now, ct) => tcs.Task;

                host = new Window { Width = 1200, Height = 800, ShowInTaskbar = false, Content = nv };
                host.Show();
                StaRunner.PumpLayout();

                Task recalcTask = nv.StartRecalcAsync();
                Assert.True(nv.IsRecalculating);
                Assert.Single(te.Tokens);
                Assert.False(te.Tokens[0].IsCancellationRequested);

                host.Close();
                Assert.True(nv.IsDisposed);
                Assert.True(te.Tokens[0].IsCancellationRequested);

                NandTimingResult late = MakeFinalTiming(@"C:\s\close1.dat", die: "LATE");
                tcs.SetResult(new List<NandChainResult> { ResultFor("c1", late) });
                WaitTask(recalcTask);
                StaRunner.Pump(30);
                Assert.Empty(nv.Results);
                Assert.Null(nv.Timing);
                Assert.False(nv.BindAllToTodo());
                host = null;
            }
            finally
            {
                SafeClose(host);
                ResetToLight();
            }
        });

        // ------------------------------------------------------------------
        // Settings remote sync & RDP
        // ------------------------------------------------------------------

        private static SettingsView CreateSettingsView(RecordingTaskCoordinator coord, FakeRemoteSourceService remote, out WorkbenchServices services)
        {
            coord.State.Settings.LogRoot = @"D:\TestLogs\Session";
            services = BuildServices(coordinator: coord, remoteSourceService: remote);
            return new SettingsView(services);
        }

        private static void FillNewSource(SettingsView sv, string name, string unc, string user, string password)
        {
            sv.ClearSettingsSourceEditor();
            Find<TextBox>(sv, "SettingsSourceName").Text = name;
            Find<TextBox>(sv, "SettingsSourceUnc").Text = unc;
            Find<TextBox>(sv, "SettingsSourceUser").Text = user;
            Find<PasswordBox>(sv, "SettingsSourcePassword").Password = password;
            Find<CheckBox>(sv, "SettingsSourceEnabled").IsChecked = true;
            Find<CheckBox>(sv, "SettingsSourceJson").IsChecked = true;
        }

        [Fact]
        public void Settings_RemoteExpanderCollapsed_SmbCrud_PasswordNeverPersisted() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var sv = CreateSettingsView(coord, new FakeRemoteSourceService(), out _);
                try
                {
                    var expander = Find<Expander>(sv, "SettingsRemoteExpander");
                    Assert.Equal("远程同步（SMB / RDP）", expander.Header?.ToString());
                    Assert.False(expander.IsExpanded);

                    var grid = Find<DataGrid>(sv, "SettingsSourceGrid");
                    object itemsSourceRef = grid.ItemsSource!;
                    Assert.True(ReferenceEquals(sv.SourceRows, grid.ItemsSource));
                    Assert.Equal(5, grid.Columns.Count);

                    FillNewSource(sv, "机台A", @"\\server01\share\logs", "alice", "Sup3rSecret!");
                    bool noPasswordBefore = Find<CheckBox>(sv, "SettingsSourceNoPassword").IsChecked == true;
                    Assert.False(noPasswordBefore);
                    int savesBefore = coord.SaveCalls;

                    Assert.True(sv.SaveSettingsSource(false, false));
                    Assert.True(coord.SaveCalls > savesBefore);
                    List<RemoteSessionSource> saved = RemoteSessionSource.ReadFromSettings(coord.State.Settings);
                    Assert.Single(saved);
                    Assert.Equal("机台A", saved[0].Name);
                    Assert.Equal(@"\\server01\share\logs", saved[0].UncRoot);
                    Assert.Equal("alice", saved[0].User);
                    Assert.True(saved[0].Enabled);
                    Assert.True(saved[0].SameDirJson);
                    Assert.True(string.IsNullOrEmpty(saved[0].Id) == false);

                    Assert.Equal(string.Empty, Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    Assert.False(Find<CheckBox>(sv, "SettingsSourceNoPassword").IsChecked == true);

                    string serialized = JsonSerializer.Serialize(coord.State.Settings);
                    Assert.DoesNotContain("Sup3rSecret!", serialized);
                    Assert.DoesNotContain("password", JsonSerializer.Serialize(coord.State.Settings.SessionSources), StringComparison.OrdinalIgnoreCase);
                    Dictionary<string, JsonElement>? extData = saved[0].ExtensionData;
                    Assert.True(extData == null || extData.Keys.All(k => !k.Equals("password", StringComparison.OrdinalIgnoreCase)));

                    Assert.Single(sv.SourceRows);
                    Assert.Same(sv.SourceRows[0], grid.SelectedItem);
                    Assert.True(ReferenceEquals(itemsSourceRef, grid.ItemsSource));

                    Find<TextBox>(sv, "SettingsSourceUnc").Text = "not-a-unc-path";
                    Find<PasswordBox>(sv, "SettingsSourcePassword").Password = "KeepMe123";
                    Assert.False(sv.SaveSettingsSource(false, false));
                    Assert.False(string.IsNullOrEmpty(sv.LastValidationError));
                    Assert.Equal("KeepMe123", Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    Assert.Single(RemoteSessionSource.ReadFromSettings(coord.State.Settings));

                    Find<TextBox>(sv, "SettingsSourceUnc").Text = @"\\server01\share\logs";
                    Find<TextBox>(sv, "SettingsSourceName").Text = "机台A-改";
                    Assert.True(sv.SaveSettingsSource(false, false));
                    List<RemoteSessionSource> afterEdit = RemoteSessionSource.ReadFromSettings(coord.State.Settings);
                    Assert.Single(afterEdit);
                    Assert.Equal("机台A-改", afterEdit[0].Name);
                    Assert.Equal(saved[0].Id, afterEdit[0].Id);

                    string sourceId = afterEdit[0].Id;
                    RemoteSourceSyncStatus.WriteToSettings(coord.State.Settings, new Dictionary<string, RemoteSourceSyncStatus>
                    {
                        [sourceId] = new RemoteSourceSyncStatus { SourceId = sourceId, Name = "机台A-改", Ok = true, Copied = 1, Skipped = 0 }
                    });

                    grid.SelectedItem = sv.SourceRows[0];
                    sv.ConfirmSourceDeleteHook = _ => false;
                    Assert.False(sv.RemoveSelectedSource());
                    Assert.Single(sv.SourceRows);

                    sv.ConfirmSourceDeleteHook = _ => true;
                    Assert.True(sv.RemoveSelectedSource());
                    Assert.Empty(sv.SourceRows);
                    Assert.Empty(RemoteSessionSource.ReadFromSettings(coord.State.Settings));
                    Assert.False(RemoteSourceSyncStatus.ReadFromSettings(coord.State.Settings).ContainsKey(sourceId));

                    bool? manualFlag = null;
                    sv.RequestSyncCheck = manual => manualFlag = manual;
                    FillNewSource(sv, "机台C", @"\\server03\share", "", "");
                    Assert.True(sv.SaveSettingsSource(checkNow: true, keepPassword: false));
                    Assert.True(manualFlag == true);

                    manualFlag = null;
                    Click(sv, "SettingsSave");
                    Assert.True(manualFlag == true);
                }
                finally
                {
                    sv.Dispose();
                }
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Settings_SaveSource_SaveFailureRollsBackAndKeepsPassword() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var sv = CreateSettingsView(coord, new FakeRemoteSourceService(), out _);
                try
                {
                    List<JsonElement> oldList = coord.State.Settings.SessionSources;
                    coord.ThrowOnSave = true;
                    FillNewSource(sv, "回滚来源", @"\\rollback\share", "u1", "KeepAfterSaveFail");

                    Assert.False(sv.SaveSettingsSource(false, false));
                    Assert.Same(oldList, coord.State.Settings.SessionSources);
                    Assert.Empty(RemoteSessionSource.ReadFromSettings(coord.State.Settings));
                    Assert.Equal("KeepAfterSaveFail", Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    Assert.False(string.IsNullOrEmpty(sv.LastValidationError));
                    Assert.StartsWith("状态保存失败：", sv.LastValidationError);
                }
                finally
                {
                    coord.ThrowOnSave = false;
                    sv.Dispose();
                }
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Settings_AsyncCredentialTest_OffloadedUiResponsive_PasswordLifecycle() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                int uiThreadId = Environment.CurrentManagedThreadId;
                var coord = CreateRecordingCoordinator();
                var remote = new FakeRemoteSourceService();
                var sv = CreateSettingsView(coord, remote, out _);
                try
                {
                    FillNewSource(sv, "机台B", @"\\127.0.0.1\wb_share", "bob", "pw12345");
                    var entered = new ManualResetEventSlim(false);
                    var release = new ManualResetEventSlim(false);
                    remote.SetCredentialFunc = (target, user, password) =>
                    {
                        entered.Set();
                        release.Wait(TimeSpan.FromSeconds(10));
                        return new RemoteCredentialResult { Ok = true, Message = "凭据已写入" };
                    };

                    int testBefore = remote.TestSourceCalls;
                    Task<bool> flow = sv.SetCredentialAndTestAsync();
                    Assert.False(flow.IsCompleted);
                    Assert.Equal("pw12345", Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    PumpUntil(() => entered.IsSet, 5000);

                    Assert.True(remote.SetCredentialCallsCount == 1);
                    Assert.Single(remote.SetCredentialRecords);
                    Assert.Equal("127.0.0.1", remote.SetCredentialRecords[0].Target);
                    Assert.Equal("bob", remote.SetCredentialRecords[0].User);
                    Assert.Equal("pw12345", remote.SetCredentialRecords[0].Password);

                    bool uiResponsive = false;
                    StaRunner.Dispatcher.InvokeAsync(new Action(() => uiResponsive = true));
                    PumpUntil(() => uiResponsive, 3000);
                    Assert.True(uiResponsive);
                    Assert.False(flow.IsCompleted);

                    release.Set();
                    Assert.True(WaitTask(flow));
                    Assert.True(remote.SetCredentialThreadIds.All(id => id != uiThreadId));
                    Assert.All(remote.TestSourceThreadIds, id => Assert.NotEqual(uiThreadId, id));
                    Assert.True(remote.TestSourceCalls > testBefore);
                    Assert.Contains("127.0.0.1", remote.ClearSessionHosts);
                    Assert.All(remote.ClearSessionThreadIds, id => Assert.NotEqual(uiThreadId, id));
                    Assert.Equal(string.Empty, Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    Assert.False(Find<CheckBox>(sv, "SettingsSourceNoPassword").IsChecked == true);
                    Assert.Contains("可点「保存并立即检查」", Find<TextBlock>(sv, "SettingsSourceHint").Text);

                    remote.SetCredentialFunc = (target, user, password) => new RemoteCredentialResult { Ok = false, Message = "拒绝访问" };
                    Find<PasswordBox>(sv, "SettingsSourcePassword").Password = "KeepAfterCredFail";
                    int testsBeforeCredFail = remote.TestSourceCalls;
                    bool credOk = WaitTask(sv.SetCredentialAndTestAsync());
                    Assert.False(credOk);
                    Assert.Equal("KeepAfterCredFail", Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    Assert.Equal(testsBeforeCredFail, remote.TestSourceCalls);
                    string hintCredFail = Find<TextBlock>(sv, "SettingsSourceHint").Text;
                    Assert.Contains("凭据写入失败", hintCredFail);
                    Assert.Contains("拒绝访问", hintCredFail);

                    remote.SetCredentialFunc = null;
                    remote.SetCredentialOk = true;
                    remote.TestSourceOk = false;
                    remote.TestSourceMessage = "错误 53";
                    Find<PasswordBox>(sv, "SettingsSourcePassword").Password = "KeepAfterTestFail";
                    bool testOk = WaitTask(sv.SetCredentialAndTestAsync());
                    Assert.False(testOk);
                    Assert.Equal("KeepAfterTestFail", Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    string hintTestFail = Find<TextBlock>(sv, "SettingsSourceHint").Text;
                    Assert.Contains("共享仍不可访问", hintTestFail);
                    Assert.Contains("错误 53", hintTestFail);

                    remote.TestSourceOk = false;
                    remote.TestSourceMessage = "找不到网络路径";
                    bool probeOk = WaitTask(sv.TestSourceAsync());
                    Assert.False(probeOk);
                    Assert.Equal("KeepAfterTestFail", Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    Assert.Contains("找不到网络路径", Find<TextBlock>(sv, "SettingsSourceHint").Text);
                    Assert.All(remote.TestSourceThreadIds, id => Assert.NotEqual(uiThreadId, id));
                }
                finally
                {
                    sv.Dispose();
                }
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Settings_RdpContentAndCommands() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var sv = CreateSettingsView(coord, new FakeRemoteSourceService(), out _);
                string dir = StaRunner.NewTempStateDir();
                try
                {
                    Directory.CreateDirectory(dir);
                    string rdpPath = Path.Combine(dir, "out.rdp");
                    coord.State.Settings.LogRoot = @"D:\TestLogs\Session";
                    coord.State.Settings.LogRoots = new List<string> { @"D:\TestLogs\Session" };
                    Find<TextBox>(sv, "SettingsRdpHost").Text = "10.0.0.10";
                    Find<TextBox>(sv, "SettingsRdpSourceDir").Text = @"D:\TesterLogs";

                    string? suggestedSeen = null;
                    sv.PickRdpSavePath = suggested =>
                    {
                        suggestedSeen = suggested;
                        return rdpPath;
                    };

                    Assert.True(sv.ExportRdpFile());
                    Assert.NotNull(suggestedSeen);
                    Assert.EndsWith(".rdp", suggestedSeen);
                    Assert.True(File.Exists(rdpPath));

                    byte[] bytes = File.ReadAllBytes(rdpPath);
                    Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
                    string rdpContent = File.ReadAllText(rdpPath);
                    Assert.Contains("full address:s:10.0.0.10", rdpContent);
                    Assert.Contains("drivestoredirect:s:D:", rdpContent);

                    sv.UpdateRdpHint();
                    Assert.Contains("tsclient", Find<TextBlock>(sv, "SettingsRdpHint").Text, StringComparison.OrdinalIgnoreCase);

                    string? clip = null;
                    sv.ClipboardWriter = text =>
                    {
                        clip = text;
                        return true;
                    };

                    Assert.True(sv.CopyRdpCommand(true));
                    Assert.NotNull(clip);
                    Assert.Contains("sync-to-rdp.ps1", clip);
                    Assert.Contains("-RunOnce", clip);
                    Assert.Contains(@"\\tsclient\D", clip);
                    Assert.Contains(@"D:\TesterLogs", clip);

                    clip = null;
                    Assert.True(sv.CopyRdpCommand(false));
                    Assert.NotNull(clip);
                    Assert.Contains("sync-to-rdp.ps1", clip);
                    Assert.Contains("Register-ScheduledTask", clip);

                    Find<TextBox>(sv, "SettingsRdpHost").Text = string.Empty;
                    Assert.False(sv.ExportRdpFile());
                }
                finally
                {
                    sv.Dispose();
                }
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Settings_UpdateSyncStatusInPlace_PreservesItemsSourceSelectionDrafts() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var sv = CreateSettingsView(coord, new FakeRemoteSourceService(), out _);
                try
                {
                    FillNewSource(sv, "机台A", @"\\srv\share", "u1", "");
                    Assert.True(sv.SaveSettingsSource(false, false));

                    var grid = Find<DataGrid>(sv, "SettingsSourceGrid");
                    object itemsSourceRef = grid.ItemsSource!;
                    Assert.True(ReferenceEquals(sv.SourceRows, itemsSourceRef));

                    SettingsRemoteSourceRow row0 = sv.SourceRows[0];
                    grid.SelectedItem = row0;
                    StaRunner.PumpLayout();

                    Find<TextBox>(sv, "SettingsSyncMinutes").Text = "73";
                    Find<TextBox>(sv, "SettingsPlanRoot").Text = @"D:\DraftPlanRoot";
                    Find<TextBox>(sv, "SettingsSourceName").Text = "草稿名称draft";
                    Find<TextBox>(sv, "SettingsSourceUnc").Text = @"\\draft\share\draft";
                    Find<TextBox>(sv, "SettingsSourceUser").Text = "draftUser";
                    Find<PasswordBox>(sv, "SettingsSourcePassword").Password = "draftPwd";
                    Find<TextBox>(sv, "SettingsRootAddInput").Text = @"D:\DraftLogRoot";

                    string rowId = row0.Id;
                    RemoteSourceSyncStatus.WriteToSettings(coord.State.Settings, new Dictionary<string, RemoteSourceSyncStatus>
                    {
                        [rowId] = new RemoteSourceSyncStatus
                        {
                            SourceId = rowId,
                            Name = "机台A",
                            Ok = true,
                            Copied = 2,
                            Skipped = 1,
                            CheckedAt = DateTimeOffset.Now.ToString("o")
                        }
                    });

                    sv.UpdateSyncStatusInPlace();

                    Assert.True(ReferenceEquals(itemsSourceRef, grid.ItemsSource));
                    Assert.True(ReferenceEquals(sv.SourceRows, grid.ItemsSource));
                    Assert.Same(row0, sv.SourceRows[0]);
                    Assert.Same(row0, grid.SelectedItem);
                    Assert.Equal("正常：复制 2，跳过 1", row0.StatusText);

                    Assert.Equal("73", Find<TextBox>(sv, "SettingsSyncMinutes").Text);
                    Assert.Equal(@"D:\DraftPlanRoot", Find<TextBox>(sv, "SettingsPlanRoot").Text);
                    Assert.Equal("草稿名称draft", Find<TextBox>(sv, "SettingsSourceName").Text);
                    Assert.Equal(@"\\draft\share\draft", Find<TextBox>(sv, "SettingsSourceUnc").Text);
                    Assert.Equal("draftUser", Find<TextBox>(sv, "SettingsSourceUser").Text);
                    Assert.Equal("draftPwd", Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                    Assert.Equal(@"D:\DraftLogRoot", Find<TextBox>(sv, "SettingsRootAddInput").Text);

                    RemoteSourceSyncStatus.WriteToSettings(coord.State.Settings, new Dictionary<string, RemoteSourceSyncStatus>
                    {
                        [rowId] = new RemoteSourceSyncStatus
                        {
                            SourceId = rowId,
                            Name = "机台A",
                            Ok = false,
                            ErrorCategory = "Network",
                            ErrorCode = 53
                        }
                    });
                    sv.UpdateSyncStatusInPlace();
                    Assert.Equal("失败：Network [53]", row0.StatusText);
                    Assert.Same(row0, grid.SelectedItem);
                    Assert.True(ReferenceEquals(itemsSourceRef, grid.ItemsSource));

                    RemoteSourceSyncStatus.WriteToSettings(coord.State.Settings, new Dictionary<string, RemoteSourceSyncStatus>());
                    sv.UpdateSyncStatusInPlace();
                    Assert.Equal("尚未检查", row0.StatusText);
                }
                finally
                {
                    sv.Dispose();
                }
            }
            finally
            {
                ResetToLight();
            }
        });

        // ------------------------------------------------------------------
        // MainWindow M3 wiring
        // ------------------------------------------------------------------

        [Fact]
        public void MainWindow_SyncTimerIntervalClamping_AndSettingsSaveWiring() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                WorkbenchServices services = BuildServices(coordinator: coord);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                coord.State.Settings.SyncMinutes = 0;
                win.UpdateSyncTimerInterval();
                Assert.Equal(TimeSpan.FromMinutes(1), win.SyncTimer.Interval);

                coord.State.Settings.SyncMinutes = -5;
                win.UpdateSyncTimerInterval();
                Assert.Equal(TimeSpan.FromMinutes(1), win.SyncTimer.Interval);

                coord.State.Settings.SyncMinutes = 5000;
                win.UpdateSyncTimerInterval();
                Assert.Equal(TimeSpan.FromMinutes(1440), win.SyncTimer.Interval);

                coord.State.Settings.SyncMinutes = 45;
                win.UpdateSyncTimerInterval();
                Assert.Equal(TimeSpan.FromMinutes(45), win.SyncTimer.Interval);

                coord.State.Settings.SyncMinutes = 1440;
                win.UpdateSyncTimerInterval();
                Assert.Equal(TimeSpan.FromMinutes(1440), win.SyncTimer.Interval);

                win.NavigateTo(WorkbenchPageId.Settings);
                var sv = Assert.IsType<SettingsView>(win.ActivePageView);
                Find<TextBox>(sv, "SettingsSyncMinutes").Text = "30";
                Assert.True(sv.CommitSyncMinutes());
                Assert.Equal(30, coord.State.Settings.SyncMinutes);
                Assert.Equal(TimeSpan.FromMinutes(30), win.SyncTimer.Interval);
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_TriggerSync_SingleFlight_IgnoredStaleNoUiRebuild() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                var sync = new FakeSessionSyncService();
                var gates = new List<TaskCompletionSource<SyncRoundResult>>();
                sync.RoundHandler = (gen, ct) =>
                {
                    var tcs = new TaskCompletionSource<SyncRoundResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    gates.Add(tcs);
                    return tcs.Task;
                };

                WorkbenchServices services = BuildServices(coordinator: coord, sessionSyncService: sync);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                Task first = win.TriggerSyncAsync(true);
                Task second = win.TriggerSyncAsync(true);
                Assert.Same(first, second);
                Assert.Equal(1, sync.RunSyncRoundCalls);
                Assert.True(win.IsSyncRunning);
                Assert.Single(gates);

                gates[0].SetResult(new SyncRoundResult { Ok = true, CheckedAt = DateTimeOffset.Now.ToString("o"), Generation = 1 });
                WaitTask(first);
                Assert.Equal(1, sync.ApplySyncRoundCalls);
                Assert.False(win.IsSyncRunning);

                Task third = win.TriggerSyncAsync(true);
                Assert.Equal(2, sync.RunSyncRoundCalls);
                Assert.Equal(2, gates.Count);
                Assert.True(sync.Generations[1] > sync.Generations[0]);
                gates[1].SetResult(new SyncRoundResult { Ok = true, CheckedAt = DateTimeOffset.Now.ToString("o"), Generation = sync.Generations[1] });
                WaitTask(third);
                Assert.Equal(2, sync.ApplySyncRoundCalls);
                Assert.False(win.IsSyncRunning);

                win.NavigateTo(WorkbenchPageId.Overview);
                var ovGrid = Find<DataGrid>(win.ActivePageView!, "OverviewGrid");
                object? ovItemsBefore = ovGrid.ItemsSource;
                string statusBefore = Find<TextBlock>(win, "StatusText").Text;
                int refreshBefore = win.RefreshCount;

                sync.RoundHandler = null;
                sync.NextApply = new SyncApplyResult { IgnoredStale = true };
                WaitTask(win.TriggerSyncAsync(false));

                Assert.True(ReferenceEquals(ovItemsBefore, ovGrid.ItemsSource));
                Assert.Equal(statusBefore, Find<TextBlock>(win, "StatusText").Text);
                Assert.Equal(refreshBefore, win.RefreshCount);
                Assert.Empty(win.OpenPopups);
            }
            finally
            {
                if (win != null) CloseAllPopups(win);
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_SourceStatusChanged_UpdatesSettingsInPlaceOnly() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                var src = new RemoteSessionSource
                {
                    Id = "src_test1",
                    Name = "机台S",
                    UncRoot = @"\\srv\share",
                    Enabled = true,
                    SameDirJson = true,
                    User = "u1"
                };
                RemoteSessionSource.WriteToSettings(coord.State.Settings, new[] { src });

                var sync = new FakeSessionSyncService
                {
                    ApplyHook = (c, round) =>
                    {
                        RemoteSourceSyncStatus.WriteToSettings(c.State.Settings, new Dictionary<string, RemoteSourceSyncStatus>
                        {
                            [src.Id] = new RemoteSourceSyncStatus
                            {
                                SourceId = src.Id,
                                Name = src.Name,
                                Ok = true,
                                Copied = 2,
                                Skipped = 1,
                                CheckedAt = DateTimeOffset.Now.ToString("o")
                            }
                        });
                        return new SyncApplyResult { SourceStatusChanged = true, TaskStateChanged = false };
                    }
                };

                WorkbenchServices services = BuildServices(coordinator: coord, sessionSyncService: sync);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                win.NavigateTo(WorkbenchPageId.Overview);
                FrameworkElement overviewView = win.ActivePageView!;
                DataGrid ovGrid = Find<DataGrid>(overviewView, "OverviewGrid");
                object? ovItemsRef = ovGrid.ItemsSource;

                win.NavigateTo(WorkbenchPageId.Settings);
                var sv = Assert.IsType<SettingsView>(win.ActivePageView);
                Assert.Single(sv.SourceRows);

                var grid = Find<DataGrid>(sv, "SettingsSourceGrid");
                object itemsRef = grid.ItemsSource!;
                SettingsRemoteSourceRow row0 = sv.SourceRows[0];
                grid.SelectedItem = row0;
                StaRunner.PumpLayout();

                Find<TextBox>(sv, "SettingsSyncMinutes").Text = "73";
                Find<TextBox>(sv, "SettingsSourceName").Text = "未保存草稿名";
                Find<PasswordBox>(sv, "SettingsSourcePassword").Password = "draftSecret";
                Find<TextBox>(sv, "SettingsPlanRoot").Text = @"D:\draftPlan";

                WaitTask(win.TriggerSyncAsync(true));

                Assert.True(sync.ApplySyncRoundCalls == 1);
                Assert.Equal("正常：复制 2，跳过 1", row0.StatusText);
                Assert.True(ReferenceEquals(itemsRef, grid.ItemsSource));
                Assert.True(ReferenceEquals(sv.SourceRows, grid.ItemsSource));
                Assert.Same(row0, sv.SourceRows[0]);
                Assert.Same(row0, grid.SelectedItem);
                Assert.Equal("73", Find<TextBox>(sv, "SettingsSyncMinutes").Text);
                Assert.Equal("未保存草稿名", Find<TextBox>(sv, "SettingsSourceName").Text);
                Assert.Equal("draftSecret", Find<PasswordBox>(sv, "SettingsSourcePassword").Password);
                Assert.Equal(@"D:\draftPlan", Find<TextBox>(sv, "SettingsPlanRoot").Text);
                Assert.True(ReferenceEquals(ovItemsRef, ovGrid.ItemsSource));
                Assert.Empty(win.OpenPopups);
            }
            finally
            {
                if (win != null) CloseAllPopups(win);
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_CompletionPopups_RespectNotifyPopupAndMuted() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                coord.State.Settings.NotifyPopup = true;
                var sync = new FakeSessionSyncService
                {
                    NextApply = new SyncApplyResult
                    {
                        CompletionNotifications = new List<ReminderNotificationItem>
                        {
                            new ReminderNotificationItem { TaskId = "t1", Title = "NAND 完成 1", TaskTitle = "NAND 完成 1", Detail = "详情1", Status = "Done" },
                            new ReminderNotificationItem { TaskId = "t2", Title = "NAND 完成 2", TaskTitle = "NAND 完成 2", Detail = "详情2", Status = "Done" }
                        }
                    }
                };
                WorkbenchServices services = BuildServices(coordinator: coord, sessionSyncService: sync);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                win.NotifyMuted = false;
                WaitTask(win.TriggerSyncAsync(true));
                Assert.Equal(2, win.OpenPopups.Count);
                CloseAllPopups(win);
                Assert.Empty(win.OpenPopups);

                coord.State.Settings.NotifyPopup = false;
                win.NotifyMuted = false;
                WaitTask(win.TriggerSyncAsync(true));
                Assert.Empty(win.OpenPopups);

                coord.State.Settings.NotifyPopup = true;
                win.NotifyMuted = true;
                WaitTask(win.TriggerSyncAsync(true));
                Assert.Empty(win.OpenPopups);

                win.NotifyMuted = false;
                coord.State.Settings.NotifyPopup = true;
                WaitTask(win.TriggerSyncAsync(true));
                Assert.Equal(2, win.OpenPopups.Count);
                win.ForceClose();
                win = null;
            }
            finally
            {
                if (win != null) CloseAllPopups(win);
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void Overview_DoubleClickBoundRow_OpensItsSession() => StaRunner.Run(() =>
        {
            ResetToLight();
            var coord = CreateRecordingCoordinator();
            var timing = MakeFinalTiming(@"C:\logs\session2.dat", externalWaitSeconds: 420);
            coord.AddTask(NandViewModel.CreateTaskFromTiming(timing, "绑定任务", false, string.Empty));
            var engine = new FakeNandTimingEngine
            {
                CalculateChainsFunc = (items, _, _) =>
                    Task.FromResult(items.Select(w => ResultFor(w.ChainId, timing)).ToList())
            };
            using var services = BuildServices(coordinator: coord, nandTimingEngine: engine);
            var win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
            try
            {
                var overview = Assert.IsType<OverviewView>(win.ActivePageView);
                var grid = Find<DataGrid>(overview, "OverviewTestGrid");
                grid.Measure(new Size(900, 400));
                grid.Arrange(new Rect(0, 0, 900, 400));
                grid.UpdateLayout();
                var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
                grid.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = Control.MouseDoubleClickEvent,
                    Source = row
                });
                var nand = Assert.IsType<NandView>(win.ActivePageView);
                Assert.Equal(@"C:\logs\session2.dat", Assert.Single(nand.Segments).SessionPath);
                Assert.Equal("7", nand.ExternalWaitText);
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_OpenTask_NandEta_NavigatesToNandAndOpensBinding() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                var te = new FakeNandTimingEngine();
                te.CalculateChainsFunc = (items, now, ct) => Task.FromResult(items.Select(w =>
                {
                    var t = MakeFinalTiming(w.Segments[0].SessionPath, die: "T9", planHash: "phOpen", planPath: @"C:\plans\open.json", externalWaitSeconds: 300);
                    return ResultFor(w.ChainId, t);
                }).ToList());

                WorkbenchServices services = BuildServices(coordinator: coord, nandTimingEngine: te);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                var baseT = MakeFinalTiming(@"C:\logs\s1.dat", die: "T9", planHash: "phOpen", planPath: @"C:\plans\open.json", externalWaitSeconds: 300);
                var timingWithTwoSegs = new NandTimingResult
                {
                    Status = "Done",
                    Complete = true,
                    Eta = baseT.Eta,
                    Die = "T9",
                    Plan = baseT.Plan,
                    Chain = baseT.Chain,
                    Stages = baseT.Stages,
                    ExternalWaitSeconds = 300
                };
                TaskModel task = NandViewModel.CreateTaskFromTiming(timingWithTwoSegs, "NAND ETA 任务", true, string.Empty);

                win.OpenTask(task);

                Assert.Equal(WorkbenchPageId.Nand, win.CurrentPageId);
                var nv = Assert.IsType<NandView>(win.ActivePageView);
                Assert.Single(nv.Segments);
                Assert.Equal(@"C:\plans\open.json", nv.SelectedJsonPath);
                Assert.Equal("5", nv.ExternalWaitText);
                Assert.Equal("T9", nv.Timing!.Die);
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_ClosedCancelsSync_StopsTimers_DisposesCachedViews() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            TaskCompletionSource<SyncRoundResult>? roundTcs = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                var sync = new FakeSessionSyncService();
                var scanner = new FakeNandFolderScanner { GatedMode = true };
                sync.RoundHandler = (gen, ct) =>
                {
                    roundTcs = new TaskCompletionSource<SyncRoundResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return roundTcs.Task;
                };

                WorkbenchServices services = BuildServices(
                    coordinator: coord,
                    nandFolderScanner: scanner,
                    sessionSyncService: sync);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.Show();
                StaRunner.PumpLayout();

                win.NavigateTo(WorkbenchPageId.Settings);
                var sv = Assert.IsType<SettingsView>(win.ActivePageView);
                win.NavigateTo(WorkbenchPageId.Nand);
                var nv = Assert.IsType<NandView>(win.ActivePageView);

                Task scanTask = nv.StartFolderScanAsync(@"C:\closeScan");
                Assert.True(nv.IsScanning);
                Assert.Single(scanner.Pending);

                win.SyncTimer.Start();
                win.UiTimer.Start();
                Assert.True(win.SyncTimer.IsEnabled);
                Assert.True(win.UiTimer.IsEnabled);

                Task syncTask = win.TriggerSyncAsync(true);
                Assert.True(win.IsSyncRunning);
                Assert.Equal(1, sync.RunSyncRoundCalls);
                CancellationToken roundToken = sync.RoundTokens[0];
                Assert.False(roundToken.IsCancellationRequested);

                MainWindow closingWindow = win;
                win.ForceClose();
                win = null;

                Assert.False(closingWindow.SyncTimer.IsEnabled);
                Assert.False(closingWindow.UiTimer.IsEnabled);
                Assert.False(closingWindow.IsSyncRunning);
                Assert.True(roundToken.IsCancellationRequested);
                Assert.True(nv.IsDisposed);
                Assert.True(sv.IsDisposed);
                Assert.True(scanner.Pending[0].Token.IsCancellationRequested);

                Assert.NotNull(roundTcs);
                roundTcs!.TrySetCanceled(roundToken);
                scanner.Pending[0].Tcs.TrySetResult(new NandFolderScanResult
                {
                    Items = { new NandImportedSegmentItem { SessionPath = @"C:\closeScan\late.dat" } }
                });
                WaitTask(syncTask);
                WaitTask(scanTask);
                Assert.Empty(nv.Segments);
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void Settings_UpdateSyncStatusInPlace_RendersReplacedEqualLengthMessages_WithoutDuplicateOnRefresh() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                var sv = CreateSettingsView(coord, new FakeRemoteSourceService(), out _);
                try
                {
                    string syncTs = DateTimeOffset.Now.ToString("o");
                    coord.State.LastSync = syncTs;
                    coord.State.SyncMessages = new List<string> { "第一轮错误" };

                    sv.UpdateSyncStatusInPlace();
                    Assert.Equal(1, sv.Messages.Count(m => m.Contains("第一轮错误", StringComparison.Ordinal)));

                    sv.RefreshPage();
                    Assert.Equal(1, sv.Messages.Count(m => m.Contains("第一轮错误", StringComparison.Ordinal)));

                    coord.State.SyncMessages = new List<string> { "同步结果保存失败，已回滚本轮修改：disk full" };
                    sv.UpdateSyncStatusInPlace();
                    Assert.Equal(1, sv.Messages.Count(m => m.Contains("disk full", StringComparison.Ordinal)));
                }
                finally
                {
                    sv.Dispose();
                }
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void Settings_RunImmediateCheck_WhenSyncWired_DoesNotPreStampLastSync() => StaRunner.Run(() =>
        {
            ResetToLight();
            try
            {
                var coord = CreateRecordingCoordinator();
                coord.State.LastSync = null;
                coord.State.LastSyncOk = null;
                var sv = CreateSettingsView(coord, new FakeRemoteSourceService(), out _);
                try
                {
                    bool? captured = null;
                    sv.RequestSyncCheck = m => captured = m;
                    sv.RunImmediateCheck();
                    Assert.True(captured == true);
                    Assert.Null(coord.State.LastSync);
                    Assert.Null(coord.State.LastSyncOk);
                }
                finally
                {
                    sv.Dispose();
                }
            }
            finally
            {
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_ApplyRoundOnUi_UpdatesSettingsOnSaveFailedAndZeroTaskChangeError() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                coord.State.LastSync = null;
                var sync = new FakeSessionSyncService();
                WorkbenchServices services = BuildServices(coordinator: coord, sessionSyncService: sync);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                win.NavigateTo(WorkbenchPageId.Overview);
                var ovGrid = Find<DataGrid>(win.ActivePageView!, "OverviewGrid");
                object? ovItemsRef = ovGrid.ItemsSource;

                win.NavigateTo(WorkbenchPageId.Settings);
                var sv = Assert.IsType<SettingsView>(win.ActivePageView);
                Assert.Equal("上次检查：尚未检查", Find<TextBlock>(sv, "SettingsLast").Text);

                sync.ApplyHook = (c, round) =>
                {
                    c.State.SyncMessages = new List<string> { "同步结果保存失败，已回滚本轮修改：boom" };
                    return new SyncApplyResult { SaveFailed = true, ErrorMessage = "boom" };
                };
                WaitTask(win.TriggerSyncAsync(true));
                Assert.Contains(sv.Messages, m => m.Contains("boom", StringComparison.Ordinal));
                Assert.Equal("boom", Find<TextBlock>(win, "StatusText").Text);
                Assert.True(ReferenceEquals(ovItemsRef, ovGrid.ItemsSource));

                sync.ApplyHook = (c, round) =>
                {
                    c.State.LastSync = DateTimeOffset.Now.ToString("o");
                    c.State.SyncMessages = new List<string> { @"无法访问日志目录：Z:\missing" };
                    return new SyncApplyResult { TaskStateChanged = false, SourceStatusChanged = false };
                };
                WaitTask(win.TriggerSyncAsync(true));
                Assert.NotEqual("上次检查：尚未检查", Find<TextBlock>(sv, "SettingsLast").Text);
                Assert.Contains(sv.Messages, m => m.Contains(@"Z:\missing", StringComparison.Ordinal));
                Assert.True(ReferenceEquals(ovItemsRef, ovGrid.ItemsSource));
            }
            finally
            {
                if (win != null) CloseAllPopups(win);
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_NandTasksChanged_RefreshesCachedOverviewAndTodo() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                var te = new FakeNandTimingEngine();
                NandTimingResult timing = MakeFinalTiming(@"C:\bind\s1.dat", die: "D9", planHash: "phBind9", planPath: @"C:\plans\bind9.json", externalWaitSeconds: 60);
                te.SyncChainsFunc = items => items.Select(w => ResultFor(w.ChainId, timing)).ToList();

                WorkbenchServices services = BuildServices(coordinator: coord, nandTimingEngine: te);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                win.NavigateTo(WorkbenchPageId.Overview);
                var overview = Assert.IsType<OverviewView>(win.ActivePageView);
                win.NavigateTo(WorkbenchPageId.Todo);
                var todo = Assert.IsType<TodoView>(win.ActivePageView);
                int badgeBefore = int.Parse(win.NavTodoBadgeTextControl.Text, CultureInfo.InvariantCulture);

                win.NavigateTo(WorkbenchPageId.Nand);
                var nand = Assert.IsType<NandView>(win.ActivePageView);
                nand.AddSessionPaths(new[] { @"C:\bind\s1.dat" }, chainId: "c9");
                WaitTask(nand.StartRecalcAsync());
                Click(nand, "NandBind");

                TaskModel boundTask = coord.State.Tasks.Single(t => t.Kind == TaskKind.NandEta && t.Binding != null && NandBindingData.FromModel(t.Binding).Die == "D9");
                Assert.Contains(overview.PrimaryRows, r => r.Id == boundTask.Id);
                Assert.Contains(todo.Rows, r => r.Id == boundTask.Id);
                Assert.Equal(badgeBefore + 1, int.Parse(win.NavTodoBadgeTextControl.Text, CultureInfo.InvariantCulture));
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_OpenTask_SaveFailureRollsBackAndRetryClearsWarning() => StaRunner.Run(() =>
        {
            ResetToLight();
            var coord = CreateRecordingCoordinator();
            var original = coord.CreateTask("原始标题");
            var edited = original.Clone();
            edited.Title = "新标题";
            var dialogs = new FakeTaskDialogService { NextResult = edited };
            using var services = BuildServices(coordinator: coord, taskDialogService: dialogs);
            var win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
            try
            {
                coord.ThrowOnSave = true;
                win.OpenTask(original);
                Assert.Equal("原始标题", Assert.Single(coord.State.Tasks).Title);
                Assert.Contains("未保存", win.StatusTextBlock.Text);

                coord.ThrowOnSave = false;
                win.OpenTask(original);
                Assert.Equal("新标题", Assert.Single(coord.State.Tasks).Title);
                Assert.DoesNotContain("未保存", win.StatusTextBlock.Text);
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_OpenTask_NandEtaWithoutBinding_FallsBackToEditDialog() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                var dialogs = new FakeTaskDialogService();
                WorkbenchServices services = BuildServices(coordinator: coord, taskDialogService: dialogs);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                Assert.Equal(WorkbenchPageId.Overview, win.CurrentPageId);
                win.OpenTask(new TaskModel { Id = "n1", Title = "NoBind", Kind = TaskKind.NandEta, Binding = null });

                Assert.NotEqual(WorkbenchPageId.Nand, win.CurrentPageId);
                Assert.Equal(WorkbenchPageId.Overview, win.CurrentPageId);
                Assert.Equal(1, dialogs.ShowEditCalls);
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });

        [Fact]
        public void MainWindow_AutoSyncTimerTick_SkipsWhenLogRootsEmpty() => StaRunner.Run(() =>
        {
            ResetToLight();
            MainWindow? win = null;
            try
            {
                var coord = CreateRecordingCoordinator();
                coord.State.Settings.LogRoot = null;
                coord.State.Settings.LogRoots = new List<string>();
                var sync = new FakeSessionSyncService();
                WorkbenchServices services = BuildServices(coordinator: coord, sessionSyncService: sync);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                MethodInfo onTick = typeof(MainWindow).GetMethod("OnSyncTimerTick", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Missing OnSyncTimerTick.");

                onTick.Invoke(win, new object?[] { win.SyncTimer, EventArgs.Empty });
                Assert.Equal(0, sync.RunSyncRoundCalls);

                coord.State.Settings.LogRoots = new List<string> { @"C:\logs" };
                onTick.Invoke(win, new object?[] { win.SyncTimer, EventArgs.Empty });
                PumpUntil(() => sync.RunSyncRoundCalls == 1 && !win.IsSyncRunning);
                Assert.Equal(1, sync.RunSyncRoundCalls);
            }
            finally
            {
                SafeForceClose(win);
                ResetToLight();
            }
        });
    }

    internal static class M3UiTestBootstrap
    {
        [ModuleInitializer]
        public static void Initialize()
        {
            AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", true);

            if (Application.Current != null) return;

            var thread = new Thread(new ThreadStart(Dispatcher.Run))
            {
                IsBackground = true,
                Name = "M3UiTestAppDispatcher"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            Dispatcher? dispatcher = null;
            for (int i = 0; i < 10000 && dispatcher == null; i++)
            {
                dispatcher = Dispatcher.FromThread(thread);
                if (dispatcher == null) Thread.Sleep(1);
            }
            if (dispatcher == null)
                throw new InvalidOperationException("Timed out starting bootstrap STA dispatcher.");

            MethodInfo cwdGetterMi = typeof(Environment).GetProperty(nameof(Environment.CurrentDirectory))!.GetGetMethod()!;
            var cwdGetter = (Func<string>)cwdGetterMi.CreateDelegate(typeof(Func<string>))!;
            bool pumpReady = false;
            DateTime pumpDeadline = DateTime.UtcNow.AddSeconds(15);
            while (!pumpReady && DateTime.UtcNow < pumpDeadline)
            {
                var op = dispatcher.InvokeAsync(cwdGetter, DispatcherPriority.Send);
                try { op.Task.Wait(TimeSpan.FromSeconds(5)); } catch { }
                pumpReady = op.Task.IsCompletedSuccessfully;
                if (!pumpReady) Thread.Sleep(5);
            }
            if (!pumpReady)
                throw new InvalidOperationException("Bootstrap STA dispatcher pump did not become ready.");

            MethodInfo createMethod = typeof(Activator).GetMethod(nameof(Activator.CreateInstance), Type.EmptyTypes)!.MakeGenericMethod(typeof(Application));
            var appFactory = (Func<Application>)createMethod.CreateDelegate(typeof(Func<Application>))!;
            var app = dispatcher.Invoke(appFactory, DispatcherPriority.Send);
            if (app == null)
                throw new InvalidOperationException("Bootstrap Application creation returned null.");

            var setShutdownMode = typeof(Application).GetProperty(nameof(Application.ShutdownMode))!.GetSetMethod()!;
            var shutdownSetter = (Action<ShutdownMode>)setShutdownMode.CreateDelegate(typeof(Action<ShutdownMode>), app)!;
            dispatcher.Invoke(DispatcherPriority.Send, shutdownSetter, ShutdownMode.OnExplicitShutdown);

            var getResources = typeof(Application).GetProperty(nameof(Application.Resources))!.GetGetMethod()!;
            var resourcesGetter = (Func<ResourceDictionary>)getResources.CreateDelegate(typeof(Func<ResourceDictionary>), app)!;
            var appResources = dispatcher.Invoke(resourcesGetter, DispatcherPriority.Send);

            var mergedProp = typeof(ResourceDictionary).GetProperty(nameof(ResourceDictionary.MergedDictionaries))!;
            var mergedGetter = (Func<object>)mergedProp.GetGetMethod()!.CreateDelegate(typeof(Func<object>), appResources)!;
            object mergedCollection = dispatcher.Invoke(mergedGetter, DispatcherPriority.Send)!;
            MethodInfo addMi = mergedCollection.GetType().GetMethod("Add", new[] { typeof(ResourceDictionary) })!;
            var addAction = (Action<ResourceDictionary>)addMi.CreateDelegate(typeof(Action<ResourceDictionary>), mergedCollection)!;

            var controlsDict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Workbench.Desktop;component/Resources/Controls.xaml", UriKind.Absolute)
            };
            var themeDict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Workbench.Desktop;component/Resources/Theme.Light.xaml", UriKind.Absolute)
            };
            dispatcher.Invoke(DispatcherPriority.Send, addAction, controlsDict);
            dispatcher.Invoke(DispatcherPriority.Send, addAction, themeDict);

            var tryFind = typeof(Application).GetMethod(nameof(Application.TryFindResource), new[] { typeof(object) })!;
            var tryFindAction = (Func<object, object?>)tryFind.CreateDelegate(typeof(Func<object, object?>), app)!;
            object? h1 = dispatcher.Invoke(DispatcherPriority.Send, tryFindAction, "Text.H1");
            object? canvas = dispatcher.Invoke(DispatcherPriority.Send, tryFindAction, "Brush.Canvas");
            if (h1 == null || canvas == null)
                throw new InvalidOperationException("Failed to preload Workbench.Desktop theme resources in bootstrap STA dispatcher.");
        }
    }
}
