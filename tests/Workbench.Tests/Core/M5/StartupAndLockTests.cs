using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Workbench.Core.Common;
using Workbench.Core.Shell;
using Workbench.Core.Usage.Storage;
using Xunit;

namespace Workbench.Tests.Core.M5
{
    [Trait("Category", "Core")]
    public sealed class StartupAndLockTests : IDisposable
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private readonly string _runDir;

        public StartupAndLockTests()
        {
            _runDir = Path.Combine(Path.GetTempPath(), "wb-m5-lock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_runDir);
        }

        public void Dispose()
        {
            CleanupReparsePoints(_runDir);
            if (Directory.Exists(_runDir))
            {
                try { Directory.Delete(_runDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ResolveStateDirectory_EnforcesDeterministicPrecedenceAndNormalizesTrailingSeparator()
        {
            string cliDir = Path.Combine(_runDir, "cli") + Path.DirectorySeparatorChar;
            string envDir = Path.Combine(_runDir, "env") + Path.DirectorySeparatorChar;
            string prodDir = Path.Combine(_runDir, "prod") + Path.DirectorySeparatorChar;

            var r1 = StartupPathGuard.ResolveStateDirectory(cliDir, envDir, prodDir);
            Assert.Equal(StateDirectorySource.CliArgument, r1.Source);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cliDir)), r1.CanonicalStateDir);

            var r2 = StartupPathGuard.ResolveStateDirectory("   ", envDir, prodDir);
            Assert.Equal(StateDirectorySource.EnvironmentVariable, r2.Source);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(envDir)), r2.CanonicalStateDir);

            var r3 = StartupPathGuard.ResolveStateDirectory(null, "", prodDir);
            Assert.Equal(StateDirectorySource.ExplicitProductionDir, r3.Source);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(prodDir)), r3.CanonicalStateDir);

            var r4 = StartupPathGuard.ResolveStateDirectory(null, "  ", null);
            Assert.Equal(StateDirectorySource.PreviewDefault, r4.Source);
            Assert.Equal(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "wb-cs-preview"))),
                r4.CanonicalStateDir);
        }

        [Fact]
        public void Evaluate_ExpectExistingData_RefusesMissingPartialOrEmptyWithoutCreatingDirectory()
        {
            string missingDir = Path.Combine(_runDir, "does-not-exist");
            StartupPathCheckResult missingResult = StartupPathGuard.Evaluate(
                cliStateDir: missingDir,
                expectExistingData: true);

            Assert.False(missingResult.CanProceed);
            Assert.False(missingResult.HasExistingState);
            Assert.False(Directory.Exists(missingDir));
            Assert.Equal(3, missingResult.MissingExpectedFiles.Count);
            Assert.False(string.IsNullOrWhiteSpace(missingResult.MissingExpectedDataWarning));
            Assert.Contains(missingResult.CanonicalStateDir, missingResult.MissingExpectedDataWarning);
            Assert.Contains("拒绝静默创建空状态目录", missingResult.MissingExpectedDataWarning);
            Assert.Contains("state.json", missingResult.DiagnosticSummary);

            string emptyDir = CreateSubDir("empty-state");
            StartupPathCheckResult emptyResult = StartupPathGuard.Evaluate(
                cliStateDir: emptyDir,
                expectExistingData: true);

            Assert.False(emptyResult.CanProceed);
            Assert.False(emptyResult.HasExistingState);
            Assert.Equal(new[] { "state.json", "links.json", "usage/usage.db" }, emptyResult.MissingExpectedFiles);
            Assert.NotNull(emptyResult.MissingExpectedDataWarning);

            string partialDir = CreateSubDir("partial-state");
            WriteFile(partialDir, "state.json", "{}");
            StartupPathCheckResult partialResult = StartupPathGuard.Evaluate(
                cliStateDir: partialDir,
                expectExistingData: true);

            Assert.False(partialResult.CanProceed);
            Assert.True(partialResult.HasExistingState);
            Assert.Equal(new[] { "links.json", "usage/usage.db" }, partialResult.MissingExpectedFiles);
            Assert.NotNull(partialResult.MissingExpectedDataWarning);

            StartupPathCheckResult optionalResult = StartupPathGuard.Evaluate(
                cliStateDir: emptyDir,
                expectExistingData: false);

            Assert.True(optionalResult.CanProceed);
            Assert.False(optionalResult.HasExistingState);
            Assert.Null(optionalResult.MissingExpectedDataWarning);
            Assert.Contains(emptyDir, optionalResult.DiagnosticSummary);
        }

        [Fact]
        public void Evaluate_AllExpectedFilesPresent_AllowsProceeding()
        {
            string fullDir = CreateSubDir("full-state");
            WriteFile(fullDir, "state.json", "{}");
            WriteFile(fullDir, "links.json", "{}");
            WriteFile(fullDir, "usage/usage.db", "sqlite-placeholder");

            StartupPathCheckResult result = StartupPathGuard.Evaluate(
                cliStateDir: fullDir,
                expectExistingData: true);

            Assert.True(result.CanProceed);
            Assert.True(result.HasExistingState);
            Assert.Empty(result.MissingExpectedFiles);
            Assert.Null(result.MissingExpectedDataWarning);
            Assert.Contains("允许继续", result.DiagnosticSummary);
        }

        [Fact]
        public void Evaluate_ChecksOptionalTraeReportCommitLockForReparsePoints()
        {
            string stateDir = CreateSubDir("report-lock-state");
            WriteFile(stateDir, "state.json", "{}");
            WriteFile(stateDir, "links.json", "{}");
            WriteFile(stateDir, "usage/usage.db", "sqlite-placeholder");
            const string relativePath = "usage/trae-report-commit.lock";
            string lockPath = Path.GetFullPath(Path.Combine(stateDir, relativePath));

            StartupPathCheckResult missingLock = StartupPathGuard.Evaluate(stateDir, expectExistingData: true);
            Assert.True(missingLock.CanProceed);
            Assert.Empty(missingLock.MissingExpectedFiles);
            Assert.DoesNotContain(relativePath, StartupPathGuard.ExpectedStateFiles);

            Assert.True(TryCreateJunction(lockPath, CreateSubDir("report-lock-junction-target")));

            StartupPathCheckResult linkedLock = StartupPathGuard.Evaluate(stateDir, expectExistingData: true);
            Assert.False(linkedLock.CanProceed);
            Assert.Contains("reparse point", linkedLock.DiagnosticSummary);
            Assert.Contains(lockPath, linkedLock.DiagnosticSummary);
        }

        [Fact]
        public void SafeStateCopier_CopiesOnlyAllowListAndExcludesSecretsLocksTempAndNestedCredentials()
        {
            string src = CreateSubDir("copy-src");
            string dest = Path.Combine(_runDir, "copy-dest");

            string[] expectedAllowed =
            {
                "state.json",
                "links.json",
                "preferences.json",
                "wpf-theme.json",
                "sync-cache.json",
                "usage/trae-usage-latest.json",
                "usage/settings.json",
                "schedules/current.json",
                "schedules/plan-one.json",
                "schedules/template-one.json"
            };

            foreach (string rel in expectedAllowed)
            {
                WriteFile(src, rel, "content:" + rel);
            }

            string[] excludedDbFiles = { "usage/usage.db", "usage/usage.db-wal", "usage/usage.db-shm", "usage/usage.db-journal", "another.db-journal" };
            foreach (string rel in excludedDbFiles)
            {
                WriteFile(src, rel, "raw SQLite data");
            }

            WriteFile(src, "state.backup.json", "backup-state");
            WriteFile(src, "usage/settings.backup.json", "backup-settings");
            WriteFile(src, "trae-credentials.backup.json", "secret-backup");
            WriteFile(src, "usage/my-credential.backup.json", "secret-usage-backup");
            WriteFile(src, "usage/trae-credentials.json", "TOP-SECRET");
            WriteFile(src, "usage/trae-browser-profile/Default/Cookies", "BROWSER-COOKIE");
            WriteFile(src, "usage/nested/api-credential-cache.json", "NESTED-SECRET");
            WriteFile(src, "credentials-dump.json", "ROOT-SECRET");
            WriteFile(src, ".workbench.lock", "");
            WriteFile(src, ".workbench.lock.info", "{}");
            WriteFile(src, "usage/trae-sync.lock", "");
            WriteFile(src, "state.json.tmp", "partial");
            WriteFile(src, "usage/export.tmp", "partial");
            WriteFile(src, "notes.txt", "unrelated");
            WriteFile(src, "extra-dir/data.json", "unrelated-dir");
            string[] scheduleBackups = { "schedules/current.json.bak", "schedules/plan-one.json.bak", "schedules/template-one.json.bak" };
            string[] excludedSchedules =
            {
                "schedules/unsaved.json", "schedules/plan-one.json.tmp", "schedules/settings.backup.json",
                "schedules/plan-credential.json", "schedules/trae-credentials.json.bak",
                "schedules/unrelated.json.bak", "schedules/current.json.bak.bak", "schedules/notes.bak",
                "schedules/usage.db", "schedules/usage.db-wal", "schedules/usage.db-shm", "schedules/usage.db-journal"
            };
            foreach (string rel in scheduleBackups.Concat(excludedSchedules))
            {
                WriteFile(src, rel, "content:" + rel);
            }
            WriteFile(src, "schedules/nested/plan-other.json", "unexpected child");

            SafeStateCopyResult defaultResult = SafeStateCopier.Copy(src, dest, includeBackups: false);

            Assert.True(defaultResult.VerifiedClean);
            Assert.Empty(defaultResult.Violations);
            Assert.Equal(expectedAllowed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), defaultResult.CopiedFiles);
            foreach (string rel in excludedDbFiles)
            {
                Assert.Contains(rel, defaultResult.SkippedEntries);
                Assert.False(File.Exists(Path.Combine(dest, rel)));
            }
            Assert.False(File.Exists(Path.Combine(dest, "state.backup.json")));
            Assert.False(File.Exists(Path.Combine(dest, "usage", "settings.backup.json")));
            Assert.False(File.Exists(Path.Combine(dest, "usage", "trae-credentials.json")));
            Assert.False(Directory.Exists(Path.Combine(dest, "usage", "trae-browser-profile")));
            Assert.False(File.Exists(Path.Combine(dest, "credentials-dump.json")));
            Assert.False(File.Exists(Path.Combine(dest, "usage", "nested", "api-credential-cache.json")));
            Assert.False(File.Exists(Path.Combine(dest, ".workbench.lock")));
            Assert.False(File.Exists(Path.Combine(dest, ".workbench.lock.info")));
            Assert.False(File.Exists(Path.Combine(dest, "usage", "trae-sync.lock")));
            Assert.False(File.Exists(Path.Combine(dest, "state.json.tmp")));
            Assert.False(File.Exists(Path.Combine(dest, "usage", "export.tmp")));
            Assert.False(File.Exists(Path.Combine(dest, "notes.txt")));
            Assert.False(Directory.Exists(Path.Combine(dest, "extra-dir")));
            foreach (string rel in scheduleBackups.Concat(excludedSchedules))
            {
                Assert.Contains(rel, defaultResult.SkippedEntries);
                Assert.False(File.Exists(Path.Combine(dest, rel)));
            }
            Assert.Contains("schedules/nested", defaultResult.SkippedEntries);

            string destWithBackups = Path.Combine(_runDir, "copy-dest-backups");
            SafeStateCopyResult backupResult = SafeStateCopier.Copy(src, destWithBackups, includeBackups: true);

            Assert.True(backupResult.VerifiedClean);
            Assert.True(File.Exists(Path.Combine(destWithBackups, "state.backup.json")));
            Assert.True(File.Exists(Path.Combine(destWithBackups, "usage", "settings.backup.json")));
            Assert.False(File.Exists(Path.Combine(destWithBackups, "trae-credentials.backup.json")));
            Assert.False(File.Exists(Path.Combine(destWithBackups, "usage", "my-credential.backup.json")));
            foreach (string rel in scheduleBackups)
            {
                Assert.Contains(rel, backupResult.CopiedFiles);
                Assert.Equal("content:" + rel, File.ReadAllText(Path.Combine(destWithBackups, rel), Utf8NoBom));
            }
            foreach (string rel in excludedSchedules)
            {
                Assert.Contains(rel, backupResult.SkippedEntries);
                Assert.False(File.Exists(Path.Combine(destWithBackups, rel)));
            }
            Assert.False(Directory.Exists(Path.Combine(destWithBackups, "schedules", "nested")));
        }

        [Theory]
        [InlineData("schedules")]
        [InlineData("schedules/current.json")]
        [InlineData("schedules/plan-one.json")]
        [InlineData("schedules/template-one.json.bak")]
        public void SafeStateCopier_SkipsScheduleJunctions(string relativePath)
        {
            string source = CreateSubDir("schedule-junction-source");
            string destination = Path.Combine(_runDir, "schedule-junction-destination");
            string external = CreateSubDir("schedule-junction-target");
            WriteFile(external, "current.json", "external schedule");
            string junction = Path.GetFullPath(Path.Combine(source, relativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(junction)!);
            Assert.True(TryCreateJunction(junction, external));

            SafeStateCopyResult result = SafeStateCopier.Copy(source, destination, includeBackups: true);

            Assert.True(result.VerifiedClean);
            Assert.Empty(result.CopiedFiles);
            Assert.Contains(relativePath, result.SkippedEntries);
            Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        }

        [Fact]
        public void SafeStateCopier_ExplicitDatabaseBackupTakesConsistentSnapshotOfActiveWal()
        {
            string source = CreateSubDir("backup-source");
            string destination = Path.Combine(_runDir, "backup-destination");
            string sourceDb = Path.Combine(CreateSubDir("backup-source/usage"), "usage.db");
            string snapshot = Path.Combine(destination, "usage", "usage.db");
            const string sql = "SELECT value FROM fixture ORDER BY value";

            int openResult = sqlite3_open_v2(sourceDb, out IntPtr writer, 0x02 | 0x04, IntPtr.Zero);
            try
            {
                Assert.Equal(0, openResult);
                Assert.Equal(0, sqlite3_exec(writer,
                    "PRAGMA journal_mode=WAL; CREATE TABLE fixture(value INTEGER); INSERT INTO fixture VALUES(42); " +
                    "BEGIN IMMEDIATE; INSERT INTO fixture VALUES(99);",
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
                byte[] dbBefore = ReadSharedBytes(sourceDb);
                byte[] walBefore = ReadSharedBytes(sourceDb + "-wal");

                SafeStateCopier.BackupUsageDatabase(source, destination);

                Assert.Equal(dbBefore, ReadSharedBytes(sourceDb));
                Assert.Equal(walBefore, ReadSharedBytes(sourceDb + "-wal"));
                Assert.False(File.Exists(snapshot + "-wal"));
                Assert.False(File.Exists(snapshot + "-shm"));
                Assert.False(File.Exists(snapshot + "-journal"));
                Assert.Equal("ok", Assert.Single(UsageSqliteClient.Query(snapshot, "PRAGMA integrity_check"))["integrity_check"]);
                Assert.Equal(42L, Assert.Single(UsageSqliteClient.Query(snapshot, sql))["value"]);

                Assert.Equal(0, sqlite3_exec(writer, "COMMIT", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
                Assert.Equal(2, UsageSqliteClient.Query(sourceDb, sql).Count);
                Assert.Equal(42L, Assert.Single(UsageSqliteClient.Query(snapshot, sql))["value"]);
                Assert.Throws<IOException>(() => SafeStateCopier.BackupUsageDatabase(source, destination));
            }
            finally
            {
                if (writer != IntPtr.Zero)
                {
                    sqlite3_close(writer);
                }
            }
        }

        private static byte[] ReadSharedBytes(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var bytes = new MemoryStream();
            file.CopyTo(bytes);
            return bytes.ToArray();
        }

        [Fact]
        public void SafeStateCopier_DetectsPreExistingForbiddenFileInDestination()
        {
            string src = CreateSubDir("dirty-check-src");
            string dest = CreateSubDir("dirty-check-dest");
            WriteFile(src, "state.json", "{}");
            WriteFile(dest, "usage/trae-credentials.json", "pre-existing-secret");
            WriteFile(dest, "usage/usage.db-journal", "pre-existing-journal");

            SafeStateCopyResult result = SafeStateCopier.Copy(src, dest);

            Assert.False(result.VerifiedClean);
            Assert.Contains("usage/trae-credentials.json", result.Violations);
            Assert.Contains("usage/usage.db-journal", result.Violations);
        }

        [Fact]
        public void SafeStateCopier_SkipsReparsePointJunctionSafely()
        {
            string src = CreateSubDir("junction-src");
            string externalTarget = CreateSubDir("junction-target");
            string dest = Path.Combine(_runDir, "junction-dest");

            WriteFile(src, "state.json", "{}");
            WriteFile(externalTarget, "usage.db", "linked-db");
            WriteFile(externalTarget, "trae-credentials.json", "linked-secret");

            string usageJunction = Path.Combine(src, "usage");
            bool junctionCreated = TryCreateJunction(usageJunction, externalTarget);
            Assert.True(junctionCreated, "Failed to create NTFS directory junction in temp folder.");

            StartupPathCheckResult check = StartupPathGuard.Evaluate(src);
            Assert.False(check.CanProceed);
            Assert.Contains(usageJunction, check.DiagnosticSummary);
            Assert.Throws<IOException>(() => CrossSessionLockCoordinator.IsTraeSyncLockHeld(src));

            SafeStateCopyResult result = SafeStateCopier.Copy(src, dest);

            Assert.True(result.VerifiedClean);
            Assert.Equal(new[] { "state.json" }, result.CopiedFiles);
            Assert.Contains("usage", result.SkippedEntries);
            Assert.False(Directory.Exists(Path.Combine(dest, "usage")));
        }

        [Fact]
        public void StateAccess_RejectsJunctionRootAndOrdinaryChildBelowJunction()
        {
            string ordinary = CreateSubDir("ordinary");
            string target = CreateSubDir("target");
            string child = CreateSubDir("target/child");
            string junction = Path.Combine(_runDir, "linked-root");
            Assert.True(TryCreateJunction(junction, target));
            WriteFile(ordinary, "state.json", "{}");

            foreach (string linked in new[] { junction, Path.Combine(junction, "child") })
            {
                StartupPathCheckResult check = StartupPathGuard.Evaluate(linked);
                Assert.False(check.CanProceed);
                Assert.Contains(junction, check.DiagnosticSummary);
                Assert.Contains(junction, Assert.Throws<IOException>(() => SafeStateCopier.Copy(linked, ordinary)).Message);
                Assert.Contains(junction, Assert.Throws<IOException>(() => SafeStateCopier.Copy(ordinary, linked)).Message);
                Assert.Contains(junction, Assert.Throws<IOException>(() => SafeStateCopier.BackupUsageDatabase(linked, ordinary)).Message);
                Assert.Contains(junction, Assert.Throws<IOException>(() => SafeStateCopier.BackupUsageDatabase(ordinary, linked)).Message);
                Assert.False(CrossSessionLockCoordinator.TryAcquire(linked, out var coordinator, out var failure));
                Assert.Null(coordinator);
                Assert.NotNull(failure);
                Assert.Equal(LockFailureReason.UnsafePath, failure.Reason);
                Assert.Contains(junction, failure.Message);
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(child));
            Assert.Empty(Directory.EnumerateFiles(target));
        }

        [Theory]
        [InlineData("state.json")]
        [InlineData("links.json")]
        [InlineData("usage/usage.db")]
        [InlineData(".workbench.lock")]
        [InlineData(".workbench.lock.info")]
        public void Evaluate_RejectsReparsePointsAtExpectedLeaves(string relativePath)
        {
            string stateDir = CreateSubDir("linked-leaf-state");
            string target = CreateSubDir("linked-leaf-target");
            string linked = Path.GetFullPath(Path.Combine(stateDir, relativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(linked)!);
            Assert.True(TryCreateJunction(linked, target));

            StartupPathCheckResult check = StartupPathGuard.Evaluate(stateDir);
            Assert.False(check.CanProceed);
            Assert.Contains(linked, check.MissingExpectedDataWarning);
            if (relativePath.StartsWith(".workbench.lock", StringComparison.Ordinal))
            {
                Assert.False(CrossSessionLockCoordinator.TryAcquire(stateDir, out var coordinator, out var failure));
                Assert.Null(coordinator);
                Assert.NotNull(failure);
                Assert.Equal(LockFailureReason.UnsafePath, failure.Reason);
                Assert.Contains(linked, failure.Message);
                Assert.Null(CrossSessionLockCoordinator.TryReadOwnerInfo(stateDir));
            }
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        }

        [Fact]
        public void SafeStateCopier_RejectsJunctionInDestinationUsagePath()
        {
            string source = CreateSubDir("source");
            string destination = CreateSubDir("destination");
            string target = CreateSubDir("target");
            WriteFile(source, "usage/settings.json", "{}");
            string destinationUsage = Path.Combine(destination, "usage");
            Assert.True(TryCreateJunction(destinationUsage, target));

            Assert.Contains(destinationUsage, Assert.Throws<IOException>(() => SafeStateCopier.Copy(source, destination)).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        }

        [Fact]
        public void SafeStateCopier_RejectsSelfOrNestedDestinationAndMissingSource()
        {
            string src = CreateSubDir("invalid-copy-src");
            Assert.Throws<ArgumentException>(() => SafeStateCopier.Copy(src, src));
            Assert.Throws<ArgumentException>(() => SafeStateCopier.Copy(src, Path.Combine(src, "nested-dest")));
            Assert.Throws<DirectoryNotFoundException>(() => SafeStateCopier.Copy(Path.Combine(_runDir, "missing-src"), Path.Combine(_runDir, "out")));
        }

        [Fact]
        public void CrossSessionLockCoordinator_WritesOwnerInfoUtf8NoBomAndCleansUpOnDispose()
        {
            string stateDir = CreateSubDir("lock-basic") + Path.DirectorySeparatorChar;
            string canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDir));

            bool acquired = CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? handle, out LockAcquireFailure? failure);

            Assert.True(acquired);
            Assert.Null(failure);
            Assert.NotNull(handle);
            Assert.Equal(canonical, handle!.StateDir);
            Assert.Equal(SingleInstanceIdentity.GetMutexName(canonical), handle.MutexName);
            Assert.Equal(SingleInstanceIdentity.GetWakeMessageName(canonical), handle.WakeMessageName);
            Assert.Equal(SingleInstanceIdentity.DuplicateExitCode, CrossSessionLockCoordinator.DuplicateExitCode);
            Assert.True(File.Exists(handle.LockFilePath));
            Assert.True(File.Exists(handle.LockInfoFilePath));

            byte[] rawBytes = ReadAllBytesShared(handle.LockInfoFilePath);
            Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);

            string json = Utf8NoBom.GetString(rawBytes);
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement root = doc.RootElement;
                Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
                Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("processName").GetString()));
                Assert.Equal(Environment.MachineName, root.GetProperty("machineName").GetString());
                Assert.True(root.TryGetProperty("acquiredUtc", out _));
                Assert.Equal(canonical, root.GetProperty("stateDir").GetString());
            }

            string lockFile = handle.LockFilePath;
            string infoFile = handle.LockInfoFilePath;

            // Each coordinator attempts acquisition on its own owner thread.
            bool secondOk = CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? second, out LockAcquireFailure? secondFailure);
            Assert.False(secondOk);
            Assert.Null(second);
            Assert.NotNull(secondFailure);
            Assert.Equal(LockFailureReason.MutexHeld, secondFailure!.Reason);
            Assert.Equal(SingleInstanceIdentity.DuplicateExitCode, secondFailure.ExitCode);
            Assert.NotNull(secondFailure.ExistingOwner);
            Assert.Equal(Environment.ProcessId, secondFailure.ExistingOwner!.Pid);

            handle.Dispose();
            handle.Dispose();

            Assert.False(File.Exists(lockFile));
            Assert.False(File.Exists(infoFile));

            // Subsequent acquire succeeds after disposal.
            Assert.True(CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? reacquired, out LockAcquireFailure? reacquireFailure));
            Assert.Null(reacquireFailure);
            reacquired!.Dispose();
            Assert.False(File.Exists(lockFile));
            Assert.False(File.Exists(infoFile));
        }

        [Fact]
        public void CrossSessionLockCoordinator_OffThreadDisposeReleasesNamedMutexWhileAnotherHandleStaysOpen()
        {
            string stateDir = CreateSubDir("off-thread-dispose");
            Assert.True(CrossSessionLockCoordinator.TryAcquire(stateDir, out var handle, out var failure), failure?.Message);
            Assert.NotNull(handle);
            using var coordinator = handle;
            using Mutex extraHandle = Mutex.OpenExisting(coordinator.MutexName);

            var disposer = new Thread(coordinator.Dispose) { IsBackground = true };
            disposer.Start();
            Assert.True(disposer.Join(TimeSpan.FromSeconds(10)));
            Assert.False(File.Exists(coordinator.LockInfoFilePath));
            Assert.True(CrossSessionLockCoordinator.TryAcquire(stateDir, out var next, out var nextFailure), nextFailure?.Message);
            Assert.NotNull(next);
            using (next)
            {
                Assert.False(next.RecoveredAbandonedMutex);
            }
        }

        [Fact]
        public void CrossSessionLockCoordinator_BlocksCrossThreadMutexContentionAndRecoversAfterRelease()
        {
            string stateDir = CreateSubDir("lock-cross-thread");
            using var acquiredEvent = new ManualResetEventSlim(false);
            using var releaseEvent = new ManualResetEventSlim(false);
            Exception? workerError = null;

            var holder = new Thread(() =>
            {
                try
                {
                    bool ok = CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? h, out LockAcquireFailure? f);
                    Assert.True(ok, f?.Message);
                    using (h)
                    {
                        acquiredEvent.Set();
                        Assert.True(releaseEvent.Wait(TimeSpan.FromSeconds(10)));
                    }
                }
                catch (Exception ex)
                {
                    workerError = ex;
                    acquiredEvent.Set();
                }
            })
            {
                IsBackground = true
            };

            holder.Start();
            Assert.True(acquiredEvent.Wait(TimeSpan.FromSeconds(10)));
            Assert.Null(workerError);

            bool contended = CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? handle, out LockAcquireFailure? failure);
            Assert.False(contended);
            Assert.Null(handle);
            Assert.NotNull(failure);
            Assert.Equal(LockFailureReason.MutexHeld, failure!.Reason);
            Assert.Equal(SingleInstanceIdentity.DuplicateExitCode, failure.ExitCode);
            Assert.NotNull(failure.ExistingOwner);
            Assert.Equal(Environment.ProcessId, failure.ExistingOwner!.Pid);

            releaseEvent.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(10)));
            Assert.Null(workerError);

            Assert.True(CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? afterRelease, out LockAcquireFailure? afterFailure));
            Assert.Null(afterFailure);
            afterRelease!.Dispose();
            Assert.False(File.Exists(Path.Combine(stateDir, CrossSessionLockCoordinator.LockFileName)));
            Assert.False(File.Exists(Path.Combine(stateDir, CrossSessionLockCoordinator.LockInfoFileName)));
        }

        [Fact]
        public void CrossSessionLockCoordinator_RejectsExternalDirectoryLockWithoutLeakingMutex()
        {
            string stateDir = CreateSubDir("lock-external-file");
            using (StateDirectoryLock? externalLock = StateDirectoryLock.TryAcquire(stateDir))
            {
                Assert.NotNull(externalLock);

                using var checkEvent = new ManualResetEventSlim(false);
                LockAcquireFailure? failure = null;
                bool ok = true;

                var challenger = new Thread(() =>
                {
                    ok = CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? h, out failure);
                    h?.Dispose();
                    checkEvent.Set();
                });
                challenger.Start();
                Assert.True(checkEvent.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(challenger.Join(TimeSpan.FromSeconds(10)));

                Assert.False(ok);
                Assert.NotNull(failure);
                Assert.Equal(LockFailureReason.DirectoryLockHeld, failure!.Reason);
            }

            // Verify mutex was released when directory lock contention failed.
            using var postEvent = new ManualResetEventSlim(false);
            bool postOk = false;
            var successor = new Thread(() =>
            {
                postOk = CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? h, out _);
                h?.Dispose();
                postEvent.Set();
            });
            successor.Start();
            Assert.True(postEvent.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(successor.Join(TimeSpan.FromSeconds(10)));
            Assert.True(postOk);
        }

        [Fact]
        public void CrossSessionLockCoordinator_RecoversAbandonedMutex()
        {
            string stateDir = CreateSubDir("lock-abandoned");
            string mutexName = SingleInstanceIdentity.GetMutexName(stateDir);
            using var heldEvent = new ManualResetEventSlim(false);

            Mutex? abandonedHandle = null;
            var abandoner = new Thread(() =>
            {
                // Intentionally abandon mutex on thread exit without calling ReleaseMutex.
                abandonedHandle = new Mutex(initiallyOwned: true, name: mutexName, createdNew: out bool created);
                Assert.True(created);
                heldEvent.Set();
                Thread.Sleep(50);
            })
            {
                IsBackground = true
            };

            try
            {
                abandoner.Start();
                Assert.True(heldEvent.Wait(TimeSpan.FromSeconds(10)));
                Assert.True(abandoner.Join(TimeSpan.FromSeconds(10)));

                bool acquired = CrossSessionLockCoordinator.TryAcquire(stateDir, out CrossSessionLockCoordinator? handle, out LockAcquireFailure? failure);
                Assert.True(acquired, failure?.Message);
                Assert.NotNull(handle);
                Assert.True(handle!.RecoveredAbandonedMutex);

                string lockFile = handle.LockFilePath;
                string infoFile = handle.LockInfoFilePath;
                handle.Dispose();

                Assert.False(File.Exists(lockFile));
                Assert.False(File.Exists(infoFile));
            }
            finally
            {
                abandonedHandle?.Dispose();
            }
        }

        [Fact]
        public void IsTraeSyncLockHeld_ProbesNonDestructivelyForAbsentUnlockedAndLockedStates()
        {
            string missingDir = Path.Combine(_runDir, "trae-missing");
            Assert.False(CrossSessionLockCoordinator.IsTraeSyncLockHeld(missingDir));
            Assert.False(Directory.Exists(missingDir));

            string stateDir = CreateSubDir("trae-probe");
            string usageDir = Path.Combine(stateDir, "usage");
            string lockPath = Path.Combine(usageDir, "trae-sync.lock");

            Assert.False(CrossSessionLockCoordinator.IsTraeSyncLockHeld(stateDir));
            Assert.False(Directory.Exists(usageDir));
            Assert.False(File.Exists(lockPath));

            WriteFile(stateDir, "usage/trae-sync.lock", "sentinel");
            Assert.False(CrossSessionLockCoordinator.IsTraeSyncLockHeld(stateDir));
            Assert.True(File.Exists(lockPath));
            Assert.Equal("sentinel", File.ReadAllText(lockPath, Utf8NoBom));

            using (var activeLock = new FileStream(lockPath, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                Assert.True(CrossSessionLockCoordinator.IsTraeSyncLockHeld(stateDir));
            }

            Assert.False(CrossSessionLockCoordinator.IsTraeSyncLockHeld(stateDir));
            Assert.True(File.Exists(lockPath));
        }

        private string CreateSubDir(string name)
        {
            string path = Path.Combine(_runDir, name);
            Directory.CreateDirectory(path);
            return path;
        }

        private static void WriteFile(string rootDir, string relativePath, string content)
        {
            string fullPath = relativePath.Split('/').Aggregate(rootDir, Path.Combine);
            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllText(fullPath, content, Utf8NoBom);
        }

        private static byte[] ReadAllBytesShared(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }

        private static bool TryCreateJunction(string linkPath, string targetPath)
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c chcp 65001 >nul & mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom,
                CreateNoWindow = true
            };

            using Process? process = Process.Start(psi);
            if (process == null)
            {
                return false;
            }

            process.StandardInput.Close();
            _ = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit(10000);
            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr arg, IntPtr error);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);

        private static void CleanupReparsePoints(string rootDir)
        {
            if (!Directory.Exists(rootDir))
            {
                return;
            }

            try
            {
                foreach (FileSystemInfo entry in new DirectoryInfo(rootDir).EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        entry.Delete();
                    }
                    else if (entry is DirectoryInfo subDir)
                    {
                        CleanupReparsePoints(subDir.FullName);
                    }
                }
            }
            catch
            {
            }
        }
    }
}
