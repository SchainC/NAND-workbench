using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Workbench.Core.Contracts;
using Workbench.Core.Tasks;
using Workbench.Desktop.Dialogs;
using Xunit;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class TaskDialogManualDueTests
    {
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public void ChangedBoundDue_UpdatesEtaStatisticsAndReminders_AfterReload(bool provisional, bool reenableSync)
        {
            string directory = StaRunner.NewTempStateDir();
            try
            {
                StaRunner.Run(() =>
                {
                    var coordinator = new TaskStateCoordinator(new TaskStateStore(directory));
                    var oldDue = LocalDue(1, 10, 45);
                    var due = LocalDue(2, 9, 15);
                    var now = LocalDue(3, 10, 0);
                    var binding = new NandBindingData
                    {
                        Eta = provisional ? null : Iso(oldDue),
                        EtaKind = provisional ? "provisional" : "final",
                        ProvisionalEta = provisional ? Iso(oldDue) : null,
                        UnknownStages = provisional ? ["read"] : [],
                        Pending = provisional ? "incomplete" : "needsConfirm",
                        PendingSession = provisional ? null : @"C:\logs\candidate.log",
                        PendingConflict = !provisional,
                        FirstSessionPath = @"C:\logs\parent.log",
                        ExternalWaitSeconds = 120
                    }.ToModel();
                    binding.ExtensionData!["segments"] = JsonSerializer.SerializeToElement(new[]
                    {
                        new { sessionPath = @"C:\logs\parent.log", relation = "Continue", futureField = "keep me" }
                    });
                    TaskModel existing = coordinator.CreateTask("NAND", provisional ? null : oldDue,
                        TaskKind.NandEta, binding: binding, autoSync: true);
                    Assert.Equal(provisional ? 0 : 1, coordinator.ComputeViews(now).OverdueCount);
                    Assert.Equal(provisional ? 0 : 1, coordinator.GetDueReminders(now).Count);

                    var dialog = new DialogTaskWindow(existing, coordinator: coordinator);
                    var autoSync = Assert.IsType<CheckBox>(dialog.FindName("TaskAutoSync"));
                    Assert.True(autoSync.IsChecked);
                    dialog.DueDateValue = due.LocalDateTime.Date;
                    Assert.False(autoSync.IsChecked);
                    dialog.DueTimeText = "09:15";
                    if (reenableSync)
                    {
                        autoSync.IsChecked = true;
                        autoSync.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    }

                    Assert.True(dialog.TrySave());
                    TaskModel edited = Assert.IsType<TaskModel>(dialog.SavedTask);
                    Assert.Equal(provisional ? "provisional" : "final", existing.Binding!.EtaKind);
                    Assert.Equal(provisional ? "incomplete" : "needsConfirm",
                        NandBindingData.FromModel(existing.Binding).Pending);

                    coordinator.UpdateTask(edited);
                    Assert.Same(existing, Assert.Single(coordinator.ComputeViews(now).Overdue));
                    Assert.Same(existing, Assert.Single(coordinator.GetDueReminders(now)));
                    coordinator.Save();

                    var reloaded = new TaskStateCoordinator(new TaskStateStore(directory));
                    reloaded.Load();
                    TaskModel saved = Assert.Single(reloaded.State.Tasks);
                    Assert.Equal(Iso(due), saved.Due);
                    Assert.Equal(reenableSync, saved.AutoSync);
                    var savedBinding = NandBindingData.FromModel(saved.Binding);
                    Assert.Equal(saved.Due, savedBinding.Eta);
                    Assert.Equal("final", savedBinding.EtaKind);
                    Assert.Null(savedBinding.ProvisionalEta);
                    Assert.Empty(savedBinding.UnknownStages);
                    Assert.Null(savedBinding.Pending);
                    Assert.Equal(provisional ? null : @"C:\logs\candidate.log", savedBinding.PendingSession);
                    Assert.Equal(!provisional, savedBinding.PendingConflict);
                    Assert.Equal(120d, savedBinding.ExternalWaitSeconds);
                    Assert.Equal("keep me", saved.Binding!.ExtensionData!["segments"][0].GetProperty("futureField").GetString());
                    Assert.Same(saved, Assert.Single(reloaded.ComputeViews(now).Overdue));
                    Assert.Same(saved, Assert.Single(reloaded.GetDueReminders(now)));
                });
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void ProvisionalWithoutDue_EditingOnlyNotesKeepsProvisionalBinding()
        {
            StaRunner.Run(() =>
            {
                var existing = new TaskModel
                {
                    Title = "NAND",
                    Kind = TaskKind.NandEta,
                    AutoSync = true,
                    Binding = new NandBindingData
                    {
                        EtaKind = "provisional",
                        UnknownStages = ["read"],
                        Pending = "incomplete"
                    }.ToModel()
                };
                var dialog = new DialogTaskWindow(existing);
                dialog.NotesText = "备注";

                Assert.True(dialog.TrySave());
                TaskModel saved = Assert.IsType<TaskModel>(dialog.SavedTask);
                Assert.Null(saved.Due);
                Assert.True(saved.AutoSync);
                var savedBinding = NandBindingData.FromModel(saved.Binding);
                Assert.Equal("provisional", savedBinding.EtaKind);
                Assert.Equal(new[] { "read" }, savedBinding.UnknownStages);
                Assert.Equal("incomplete", savedBinding.Pending);
            });
        }

        [Theory]
        [InlineData("provisional")]
        [InlineData("final")]
        public void RestoringOriginalDue_KeepsExactTimestampBindingAndAutoSync(string etaKind)
        {
            StaRunner.Run(() =>
            {
                string originalDue = Iso(LocalDue(1, 9, 15, seconds: 43));
                var existing = new TaskModel
                {
                    Title = "NAND",
                    Kind = TaskKind.NandEta,
                    Due = originalDue,
                    AutoSync = true,
                    Binding = new NandBindingData
                    {
                        EtaKind = etaKind,
                        ProvisionalEta = originalDue,
                        Pending = "incomplete"
                    }.ToModel()
                };

                var dialog = new DialogTaskWindow(existing);
                var autoSync = Assert.IsType<CheckBox>(dialog.FindName("TaskAutoSync"));
                dialog.DueTimeText = "10:15";
                Assert.False(autoSync.IsChecked);
                dialog.DueTimeText = "9:15";
                Assert.True(autoSync.IsChecked);

                Assert.True(dialog.TrySave());
                TaskModel saved = Assert.IsType<TaskModel>(dialog.SavedTask);
                Assert.Equal(originalDue, saved.Due);
                Assert.True(saved.AutoSync);
                var savedBinding = NandBindingData.FromModel(saved.Binding);
                Assert.Equal(etaKind, savedBinding.EtaKind);
                Assert.Null(savedBinding.Eta);
                Assert.Equal(originalDue, savedBinding.ProvisionalEta);
                Assert.Equal("incomplete", savedBinding.Pending);
            });
        }

        private static DateTimeOffset LocalDue(int day, int hour, int minute, int seconds = 0)
        {
            return new DateTimeOffset(new DateTime(2027, 1, day, hour, minute, seconds, DateTimeKind.Local));
        }

        private static string Iso(DateTimeOffset date) => date.ToString("o", CultureInfo.InvariantCulture);
    }
}
