using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Workbench.Core.Application;
using Workbench.Core.Common;
using Workbench.Core.Infrastructure;
using Xunit;

namespace Workbench.Tests
{
    [Trait("Category", "Core")]
    public sealed class CorePrototypeTests
    {
        [Fact]
        public void CoreAssembly_MustNotReferenceWpfOrWinForms()
        {
            Assembly coreAsm = typeof(SingleInstanceIdentity).Assembly;
            string[] refs = coreAsm.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();

            Assert.DoesNotContain(refs, n => n.Equals("PresentationFramework", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(refs, n => n.Equals("PresentationCore", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(refs, n => n.Equals("WindowsBase", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(refs, n => n.Equals("System.Windows.Forms", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void SingleInstanceSuffix_MatchesLegacyPowerShellSha256Rule()
        {
            const string dir = @"F:\个人工作台\data";
            byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(dir.ToUpperInvariant()));
            string expectedSuffix = Convert.ToHexString(expectedHash).Substring(0, 16);

            Assert.Equal(expectedSuffix, SingleInstanceIdentity.ComputeSuffix(dir));
            Assert.Equal("Local\\PersonalWorkbench_" + expectedSuffix, SingleInstanceIdentity.GetMutexName(dir));
            Assert.Equal("PersonalWorkbench.Activate." + expectedSuffix, SingleInstanceIdentity.GetWakeMessageName(dir));
            Assert.Equal(5, SingleInstanceIdentity.DuplicateExitCode);
        }

        [Fact]
        public void StateDirectoryLock_PreventsConcurrentAcquireAndReleasesOnDispose()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "wb-core-lock-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (StateDirectoryLock? first = StateDirectoryLock.TryAcquire(tempDir))
                {
                    Assert.NotNull(first);
                    using StateDirectoryLock? second = StateDirectoryLock.TryAcquire(tempDir);
                    Assert.Null(second);
                }

                using StateDirectoryLock? third = StateDirectoryLock.TryAcquire(tempDir);
                Assert.NotNull(third);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void PrototypeCoordinator_FiltersInPlaceWithoutReplacingCollection()
        {
            var coord = new PrototypeCoordinator(30, 30);
            var originalRef = coord.VisibleTasks;

            Assert.Equal(30, coord.TotalTaskCount);
            Assert.Equal(30, coord.TotalLinkCount);
            Assert.Equal(30, coord.VisibleTasks.Count);

            coord.SetFilter(todayOnly: true);
            Assert.Same(originalRef, coord.VisibleTasks);
            Assert.True(coord.VisibleTasks.Count > 0 && coord.VisibleTasks.Count < 30);
            Assert.All(coord.VisibleTasks, r => Assert.True(r.IsToday));

            coord.SetFilter(todayOnly: false);
            Assert.Same(originalRef, coord.VisibleTasks);
            Assert.Equal(30, coord.VisibleTasks.Count);
        }

        [Fact]
        public void AtomicJsonWriter_WritesUtf8NoBomAndCreatesBackupOnReplace()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "wb-atomic-" + Guid.NewGuid().ToString("N"));
            try
            {
                string file = Path.Combine(tempDir, "sample.json");
                string backup = Path.Combine(tempDir, "sample.backup.json");

                AtomicJsonWriter.WriteAtomic(file, "{\"v\":1,\"text\":\"中文\"}", backup);
                byte[] bytes1 = File.ReadAllBytes(file);
                Assert.False(bytes1.Length >= 3 && bytes1[0] == 0xEF && bytes1[1] == 0xBB && bytes1[2] == 0xBF);
                Assert.Equal("{\"v\":1,\"text\":\"中文\"}", File.ReadAllText(file, Encoding.UTF8));
                Assert.False(File.Exists(backup));

                AtomicJsonWriter.WriteAtomic(file, "{\"v\":2,\"text\":\"更新\"}", backup);
                Assert.Equal("{\"v\":2,\"text\":\"更新\"}", File.ReadAllText(file, Encoding.UTF8));
                Assert.True(File.Exists(backup));
                Assert.Equal("{\"v\":1,\"text\":\"中文\"}", File.ReadAllText(backup, Encoding.UTF8));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        }

        [Fact]
        public void GbkCodePage936_CanBeRegisteredAndDecoded()
        {
            AtomicJsonWriter.EnsureGbkCodePageRegistered();
            Encoding gbk = Encoding.GetEncoding(936);
            byte[] encoded = gbk.GetBytes("测试机台日志");
            Assert.Equal("测试机台日志", gbk.GetString(encoded));
        }
    }
}
