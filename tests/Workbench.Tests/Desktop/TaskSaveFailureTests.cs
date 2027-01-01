using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Workbench.Core.Contracts;
using Workbench.Core.TaskGrid;
using Workbench.Core.Tasks;
using Workbench.Desktop.Features;
using Workbench.Desktop.Features.Overview;
using Workbench.Desktop.Features.Todo;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class TaskSaveFailureTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AddAndEdit_ShowSaveFailureAndCanBeRetried(bool useOverview)
        {
            WithTaskState((store, coordinator) =>
            {
                var original = coordinator.CreateTask("原待办", DateTimeOffset.Now.AddHours(1));
                coordinator.Save();
                var todo = new TodoView(coordinator, new TaskRowSync());
                var overview = new OverviewView(coordinator, new TaskRowSync());
                UserControl page = useOverview ? overview : todo;
                string prefix = useOverview ? "Ov" : "Todo";
                var rows = useOverview ? overview.PersonalRows : todo.Rows;
                var added = new TaskModel { Title = "新增待办", Due = original.Due };
                int notifications = 0;
                todo.TasksChanged += (_, _) => notifications++;
                overview.TasksChanged += (_, _) => notifications++;

                if (useOverview) overview.TaskDialogHook = _ => added.Clone();
                else todo.TaskDialogHook = _ => added.Clone();

                using (LockAgainstReplacement(store))
                {
                    Click(page, prefix + "New");
                    AssertFailure(page, prefix);
                    Assert.Same(original, Assert.Single(coordinator.State.Tasks));
                    Assert.Single(rows);
                    Assert.Equal(0, notifications);
                }

                Click(page, prefix + "New");
                AssertMessageCleared(page, prefix);
                Assert.Equal(2, rows.Count);
                Assert.Equal(1, notifications);
                Assert.Contains(ReadTasks(store), task => task.Title == added.Title);

                void Edit()
                {
                    if (useOverview) overview.OpenEditDialog(original);
                    else
                    {
                        todo.SelectRows(new[] { original.Id });
                        Click(todo, "TodoEdit");
                    }
                }

                TaskModel? ChangeTitle(TaskModel? task)
                {
                    task!.Title = "修改后的标题";
                    return task;
                }

                if (useOverview) overview.TaskDialogHook = ChangeTitle;
                else todo.TaskDialogHook = ChangeTitle;

                using (LockAgainstReplacement(store))
                {
                    Edit();
                    AssertFailure(page, prefix);
                    Assert.Equal("原待办", original.Title);
                    Assert.Equal("原待办", rows.Single(row => row.Id == original.Id).Title);
                    Assert.Equal(1, notifications);
                }

                Edit();
                AssertMessageCleared(page, prefix);
                Assert.Equal("修改后的标题", rows.Single(row => row.Id == original.Id).Title);
                Assert.Equal("修改后的标题", ReadTasks(store).Single(task => task.Id == original.Id).Title);
                Assert.Equal(2, notifications);
            });
        }

        [Fact]
        public void Todo_StatusArchiveUnarchiveAndDelete_RollBackAndCanBeRetried()
        {
            WithTaskState((store, coordinator) =>
            {
                DateTimeOffset now = DateTimeOffset.Now;
                TaskModel target = coordinator.CreateTask("目标", now.AddHours(-1));
                TaskModel other = coordinator.CreateTask("另一项", now.AddHours(-1));
                coordinator.SetTaskStatus(target.Id, TaskStatusNames.Done, now);
                coordinator.RegisterShownReminders(new[] { target, other }, now);
                string shownKey = target.Id + "|" + target.Due;
                coordinator.Save();

                var todo = new TodoView(coordinator, new TaskRowSync());
                todo.SelectRows(new[] { other.Id });
                using (LockAgainstReplacement(store))
                {
                    Click(todo, "TodoSetInProgress");
                    AssertFailure(todo, "Todo");
                    Assert.Equal(TaskStatusNames.NotStarted, other.Status);
                    Assert.False(todo.UndoController.HasUndo);
                }
                Click(todo, "TodoSetInProgress");
                Assert.Equal(TaskStatusNames.InProgress, ReadTasks(store).Single(task => task.Id == other.Id).Status);

                todo.SelectRows(new[] { target.Id });
                string previousUndo = todo.UndoController.Message;
                using (LockAgainstReplacement(store))
                {
                    Click(todo, "TodoArchive");
                    AssertFailure(todo, "Todo");
                    Assert.False(target.Archived == true);
                    Assert.Equal(previousUndo, todo.UndoController.Message);
                    Assert.Contains(todo.Rows, row => row.Id == target.Id);
                }
                Click(todo, "TodoArchive");
                Assert.True(ReadTasks(store).Single(task => task.Id == target.Id).Archived == true);
                Assert.DoesNotContain(todo.Rows, row => row.Id == target.Id);

                todo.SetShowArchived(true);
                todo.SelectRows(new[] { target.Id });
                using (LockAgainstReplacement(store))
                {
                    Click(todo, "TodoUnarchive");
                    AssertFailure(todo, "Todo");
                    Assert.True(target.Archived == true);
                    Assert.True(todo.UndoController.HasUndo);
                }
                Click(todo, "TodoUnarchive");
                Assert.False(ReadTasks(store).Single(task => task.Id == target.Id).Archived == true);
                Assert.False(todo.UndoController.HasUndo);

                todo.SetShowArchived(false);
                todo.SelectRows(new[] { target.Id });
                using (LockAgainstReplacement(store))
                {
                    Click(todo, "TodoDelete");
                    AssertFailure(todo, "Todo");
                    Assert.Equal(new[] { target, other }, coordinator.State.Tasks);
                    Assert.Contains(target.Id, coordinator.SessionCompletedIds);
                    Assert.Contains(shownKey, coordinator.State.Shown.Keys);
                    Assert.False(todo.UndoController.HasUndo);
                }
                Click(todo, "TodoDelete");
                AssertMessageCleared(todo, "Todo");
                Assert.DoesNotContain(todo.Rows, row => row.Id == target.Id);
                Assert.Equal(other.Id, Assert.Single(ReadTasks(store)).Id);
                Assert.DoesNotContain(shownKey, new TaskStateStore(store.StateDir).Load().State.Shown.Keys);

                using (LockAgainstReplacement(store))
                {
                    Click(todo, "TodoUndoBtn");
                    AssertFailure(todo, "Todo");
                    Assert.Equal(other.Id, Assert.Single(coordinator.State.Tasks).Id);
                    Assert.True(todo.UndoController.HasUndo);
                }
                Click(todo, "TodoUndoBtn");
                AssertMessageCleared(todo, "Todo");
                Assert.Contains(ReadTasks(store), task => task.Id == target.Id && task.Done);
            });
        }

        [Fact]
        public void Overview_CompletionQuickArchiveAndUndo_KeepPreviousStateOnFailure()
        {
            WithTaskState((store, coordinator) =>
            {
                TaskModel task = coordinator.CreateTask("总览任务", DateTimeOffset.Now.AddHours(1));
                coordinator.Save();
                var undo = new TaskUndoController(coordinator);
                var overview = new OverviewView(coordinator, new TaskRowSync(), undo);
                var todo = new TodoView(coordinator, new TaskRowSync(), undo);

                using (LockAgainstReplacement(store))
                {
                    overview.ToggleTaskRow(task.Id, expectedDone: true);
                    AssertFailure(overview, "Ov");
                    Assert.False(Assert.Single(overview.PersonalRows).IsDone);
                    Assert.Empty(coordinator.SessionCompletedIds);
                    Assert.False(undo.HasUndo);
                }

                overview.ToggleTaskRow(task.Id, expectedDone: true);
                AssertMessageCleared(overview, "Ov");
                Assert.True(Assert.Single(ReadTasks(store)).Done);
                Assert.True(undo.CanQuickArchive);

                using (LockAgainstReplacement(store))
                {
                    Click(overview, "OvQuickArchiveBtn");
                    AssertFailure(overview, "Ov");
                    Assert.False(task.Archived == true);
                    Assert.True(undo.CanQuickArchive);
                }
                Click(overview, "OvQuickArchiveBtn");
                Assert.True(Assert.Single(ReadTasks(store)).Archived == true);
                Assert.False(undo.CanQuickArchive);

                using (LockAgainstReplacement(store))
                {
                    Click(todo, "TodoUndoBtn");
                    AssertFailure(todo, "Todo");
                    Assert.True(task.Done && task.Archived == true);
                    Assert.True(undo.HasUndo);
                }
                Click(todo, "TodoUndoBtn");
                AssertMessageCleared(todo, "Todo");
                AssertMessageCleared(overview, "Ov");
                TaskModel persisted = Assert.Single(ReadTasks(store));
                Assert.False(persisted.Done);
                Assert.False(persisted.Archived == true);
                Assert.False(undo.HasUndo);
            });
        }

        private static void WithTaskState(Action<TaskStateStore, TaskStateCoordinator> verify)
        {
            StaRunner.Run(() =>
            {
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                var store = new TaskStateStore(StaRunner.NewTempStateDir());
                try
                {
                    var coordinator = new TaskStateCoordinator(store);
                    coordinator.Load();
                    verify(store, coordinator);
                }
                finally
                {
                    if (Directory.Exists(store.StateDir)) Directory.Delete(store.StateDir, recursive: true);
                }
            });
        }

        private static FileStream LockAgainstReplacement(TaskStateStore store) =>
            new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        private static TaskModel[] ReadTasks(TaskStateStore store) =>
            new TaskStateStore(store.StateDir).Load().State.Tasks.ToArray();

        private static void Click(UserControl page, string name) =>
            Assert.IsType<Button>(page.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        private static void AssertFailure(UserControl page, string prefix)
        {
            Assert.Equal(Visibility.Visible, Assert.IsType<Border>(page.FindName(prefix + "SaveMessageBar")).Visibility);
            Assert.Contains("未保存", Assert.IsType<TextBlock>(page.FindName(prefix + "SaveMessageText")).Text);
        }

        private static void AssertMessageCleared(UserControl page, string prefix) =>
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(page.FindName(prefix + "SaveMessageBar")).Visibility);
    }
}
