using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Workbench.Core.Contracts;
using Workbench.Core.Links;
using Xunit;

namespace Workbench.Tests.Core.M1
{
    [Trait("Category", "Core")]
    public sealed class LinkLauncherAndLayoutTests : IDisposable
    {
        private readonly string _runDir;

        public LinkLauncherAndLayoutTests()
        {
            _runDir = Path.Combine(Path.GetTempPath(), "wb-m1-launch-layout-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_runDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_runDir))
            {
                try { Directory.Delete(_runDir, recursive: true); } catch { }
            }
        }

        private static LinkLaunchResult WaitForSingleResult(ILinkLauncher launcher)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                List<LinkLaunchResult> drained = launcher.DrainResults();
                if (drained.Count > 0)
                {
                    return drained[0];
                }
                Thread.Sleep(10);
            }
            throw new TimeoutException("Timed out waiting for LinkLauncher result.");
        }

        [Fact]
        public void LinkValidation_NormalizesHttpHttps_AndBlocksUnsafeInputs()
        {
            ILinkUrlValidator validator = new LinkValidation();

            Assert.True(validator.TryNormalizeUrl("wiki.corp.local/docs", out string norm1, out string err1));
            Assert.Equal("https://wiki.corp.local/docs", norm1);
            Assert.Equal(string.Empty, err1);

            Assert.True(validator.TryNormalizeUrl("http://10.0.0.10:8080/lab", out string norm2, out _));
            Assert.Equal("http://10.0.0.10:8080/lab", norm2);

            string[] goodUrls =
            {
                "https://example.com",
                "https://example.com:80",
                "https://example.com:443",
                "http://example.com:8080/x",
                "https://[::1]:8080/x",
                "https://[::1]/x"
            };
            foreach (string good in goodUrls)
            {
                Assert.True(validator.TryNormalizeUrl(good, out string ng, out string eg), $"Should accept [{good}]: {eg}");
                Assert.False(string.IsNullOrEmpty(ng));
                Assert.Equal(string.Empty, eg);
            }

            string[] badUrls =
            {
                "",
                "   ",
                "https://bad host.com",
                "https://bad\tcontrol.com",
                "https://bad\nline.com",
                "file:///C:/Windows/win.ini",
                "javascript:alert(1)",
                "ftp://example.com",
                @"\\server\share",
                "//server/share",
                @"C:\temp\a.html",
                "example.com:0",
                "example.com:65536",
                "example.com:abc",
                "example.com:+80",
                ":8080",
                "https://example.com:0",
                "http://example.com:0/path",
                "https://example.com:",
                "https://example.com:/a",
                "https://example.com:70000",
                "https://example.com:abc",
                "https://[::1]:0",
                "https://[::1]:",
                "http://user@example.com:0/"
            };

            foreach (string bad in badUrls)
            {
                Assert.False(validator.TryNormalizeUrl(bad, out string n, out string e), $"Should reject [{bad}]");
                Assert.Equal(string.Empty, n);
                Assert.False(string.IsNullOrEmpty(e));
            }
        }

        [Fact]
        public void SanitizeUrlForLog_StripsPathSegmentsQueryAndFragment()
        {
            ILinkUrlValidator validator = new LinkValidation();

            Assert.Equal("https://example.com/", validator.SanitizeUrlForLog("https://example.com"));
            Assert.Equal("https://example.com/", validator.SanitizeUrlForLog("https://example.com/?token=secret#frag"));
            Assert.Equal("https://example.com:8443/…", validator.SanitizeUrlForLog("https://example.com:8443/api/v1/secret?k=v#h"));
            Assert.Equal(string.Empty, validator.SanitizeUrlForLog("javascript:alert(1)"));
            Assert.Equal("https://wiki.corp.local/…", LinkLauncher.SanitizeUrlForLog("wiki.corp.local/private/token"));
        }

        [Fact]
        public void LinkLauncher_RunsOnStaThread_AndHandlesSuccessNullExceptionAndDispose()
        {
            ApartmentState? observedApartment = null;
            var calls = new List<ProcessStartInfo>();
            bool throwNext = false;

            using var launcher = new LinkLauncher(4, psi =>
            {
                if (OperatingSystem.IsWindows())
                {
                    observedApartment = Thread.CurrentThread.GetApartmentState();
                }
                calls.Add(psi);
                if (throwNext)
                {
                    throw new InvalidOperationException("boom");
                }
                return null;
            });

            Assert.True(launcher.IsWorkerAlive);
            Assert.True(launcher.EnqueueOpenUrl("https://example.com/secret?t=1", "Example", out long seq1, out string err1));
            Assert.Equal(1, seq1);
            Assert.Equal(string.Empty, err1);

            LinkLaunchResult r1 = WaitForSingleResult(launcher);
            Assert.Equal(LinkLaunchStatus.Succeeded, r1.Status);
            Assert.Equal(LinkLaunchKind.Url, r1.Kind);
            Assert.Equal("https://example.com/…", r1.SanitizedTarget);
            Assert.Equal("https://example.com/secret?t=1", calls[0].FileName);
            Assert.True(calls[0].UseShellExecute);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(ApartmentState.STA, observedApartment);
            }

            // Invalid URL throws ArgumentException
            Assert.Throws<ArgumentException>(() => launcher.EnqueueOpenUrl("javascript:alert(1)", "Bad", out _, out _));

            // Exception inside startProcess produces Failed result with exception type name
            throwNext = true;
            Assert.True(launcher.EnqueueOpenUrl("https://fail.example", "Fail", out _, out _));
            LinkLaunchResult r2 = WaitForSingleResult(launcher);
            Assert.Equal(LinkLaunchStatus.Failed, r2.Status);
            Assert.Contains(nameof(InvalidOperationException), r2.Message);

            // Dispose rejects future enqueue
            launcher.Dispose();
            Assert.False(launcher.HasPendingWork);
            Assert.False(launcher.EnqueueOpenUrl("https://after.example", "After", out _, out string errAfter));
            Assert.False(string.IsNullOrEmpty(errAfter));
        }

        [Fact]
        public void LinkLauncher_QueueFull_RejectsWithoutDroppingExisting()
        {
            using var gate = new ManualResetEventSlim(false);
            using var entered = new ManualResetEventSlim(false);

            using var launcher = new LinkLauncher(1, _ =>
            {
                entered.Set();
                gate.Wait(TimeSpan.FromSeconds(5));
                return null;
            });

            Assert.True(launcher.EnqueueOpenUrl("https://first.example", "First", out _, out _));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            // Capacity 1 fills while worker is blocked on the first item
            Assert.True(launcher.EnqueueOpenUrl("https://second.example", "Second", out _, out _));
            Assert.False(launcher.EnqueueOpenUrl("https://third.example", "Third", out long rejectedUrlSeq, out string errUrl));
            Assert.False(string.IsNullOrEmpty(errUrl));
            Assert.False(launcher.EnqueueOpenDataFolder(Path.Combine(_runDir, "links.json"), _runDir, out long rejectedFolderSeq, out string errFolder));
            Assert.False(string.IsNullOrEmpty(errFolder));
            Assert.True(launcher.HasPendingWork);

            gate.Set();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var drained = new List<LinkLaunchResult>();
            while (drained.Count < 4 && DateTime.UtcNow < deadline)
            {
                drained.AddRange(launcher.DrainResults());
                Thread.Sleep(10);
            }
            Assert.Equal(4, drained.Count);
            Assert.False(launcher.HasPendingWork);

            LinkLaunchResult rejectedUrl = Assert.Single(drained, r => r.RequestSeq == rejectedUrlSeq);
            Assert.Equal(LinkLaunchStatus.RejectedQueueFull, rejectedUrl.Status);
            Assert.Equal(LinkLaunchKind.Url, rejectedUrl.Kind);
            Assert.Equal(errUrl, rejectedUrl.Message);

            LinkLaunchResult rejectedFolder = Assert.Single(drained, r => r.RequestSeq == rejectedFolderSeq);
            Assert.Equal(LinkLaunchStatus.RejectedQueueFull, rejectedFolder.Status);
            Assert.Equal(LinkLaunchKind.DataFolder, rejectedFolder.Kind);
            Assert.Equal(errFolder, rejectedFolder.Message);
        }

        [Fact]
        public void LinkLauncher_OpenDataFolder_CoversExistingFileMissingFileAndMissingDir()
        {
            var calls = new List<ProcessStartInfo>();
            using var launcher = new LinkLauncher(4, psi =>
            {
                calls.Add(psi);
                return null;
            });

            string existingDir = Path.Combine(_runDir, "existing-dir");
            Directory.CreateDirectory(existingDir);
            string existingFile = Path.Combine(existingDir, "links.json");
            File.WriteAllText(existingFile, "{}", new UTF8Encoding(false));

            Assert.True(launcher.EnqueueOpenDataFolder(existingFile, existingDir, out _, out _));
            LinkLaunchResult rFile = WaitForSingleResult(launcher);
            Assert.Equal(LinkLaunchStatus.Succeeded, rFile.Status);
            Assert.Equal("explorer.exe", calls[0].FileName);
            Assert.Equal("/select,\"" + existingFile + "\"", calls[0].Arguments);

            string missingFile = Path.Combine(existingDir, "missing.json");
            Assert.True(launcher.EnqueueOpenDataFolder(missingFile, existingDir, out _, out _));
            LinkLaunchResult rMissingFile = WaitForSingleResult(launcher);
            Assert.Equal(LinkLaunchStatus.InfoMissingFile, rMissingFile.Status);
            Assert.Equal("\"" + existingDir + "\"", calls[1].Arguments);

            string missingDir = Path.Combine(_runDir, "no-such-dir");
            Assert.True(launcher.EnqueueOpenDataFolder(Path.Combine(missingDir, "links.json"), missingDir, out _, out _));
            LinkLaunchResult rMissingDir = WaitForSingleResult(launcher);
            Assert.Equal(LinkLaunchStatus.InfoMissingDir, rMissingDir.Status);
            Assert.Equal(2, calls.Count);
        }

        [Fact]
        public void LinkLayoutPlanner_Thresholds_Packing_Flags_AndSignature()
        {
            ILinkLayoutPlanner planner = new LinkLayoutPlanner();

            // Thresholds
            Assert.Equal(2, planner.CalculateAvailableColumns(double.NaN));
            Assert.Equal(2, planner.CalculateAvailableColumns(double.PositiveInfinity));
            Assert.Equal(2, planner.CalculateAvailableColumns(-10));
            Assert.Equal(2, planner.CalculateAvailableColumns(0));
            Assert.Equal(1, planner.CalculateAvailableColumns(300));
            Assert.Equal(1, planner.CalculateAvailableColumns(579.9));
            Assert.Equal(2, planner.CalculateAvailableColumns(580));
            Assert.Equal(2, planner.CalculateAvailableColumns(1079.9));
            Assert.Equal(3, planner.CalculateAvailableColumns(1080));
            Assert.Equal(3, planner.CalculateAvailableColumns(1920));

            // Null/empty defensive inputs
            LinkLayoutResult empty = planner.Build(null, 0, false);
            Assert.Equal(1, empty.AvailableColumns);
            Assert.Equal(0, empty.ActualColumns);
            Assert.Equal(0, empty.GroupCount);
            Assert.Equal(0, empty.ShownCount);
            Assert.Empty(empty.Columns);
            Assert.Equal(64, empty.Signature.Length);
            Assert.All(empty.Signature, c => Assert.True((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));

            LinkLayoutResult emptyFiltered = planner.Build(new List<LinkGroupSection>(), 2, true);
            Assert.NotEqual(empty.Signature, emptyFiltered.Signature);

            // Shortest-column greedy packing (weight 2 + ItemCount), strict < tie-break left
            static LinkItem Make(string id, string name, string url, string group, string note = "") =>
                new LinkItem { Id = id, Name = name, Url = url, Group = group, Note = note };

            var sections = new List<LinkGroupSection>
            {
                new LinkGroupSection("G0", Enumerable.Range(0, 6).Select(i => Make($"g0-{i}", $"G0-{i}", $"https://g0.example/{i}", "G0")).ToList()),
                new LinkGroupSection("G1", new[] { Make("g1-0", "G1-0", "https://g1.example/0", "G1", "备注") }),
                new LinkGroupSection("G2", Enumerable.Range(0, 2).Select(i => Make($"g2-{i}", $"G2-{i}", $"https://g2.example/{i}", "G2")).ToList()),
                new LinkGroupSection("G3", Enumerable.Range(0, 3).Select(i => Make($"g3-{i}", $"G3-{i}", $"https://g3.example/{i}", "G3")).ToList())
            };

            LinkLayoutResult pack = planner.Build(sections, 3, false);
            Assert.Equal(3, pack.ActualColumns);
            Assert.Equal(4, pack.GroupCount);
            Assert.Equal(12, pack.ShownCount);
            Assert.Equal("G0", string.Join(",", pack.Columns[0].Cards.Select(c => c.GroupName)));
            Assert.Equal(8, pack.Columns[0].EstimatedWeight);
            Assert.Equal("G1,G3", string.Join(",", pack.Columns[1].Cards.Select(c => c.GroupName)));
            Assert.Equal(8, pack.Columns[1].EstimatedWeight);
            Assert.Equal("G2", string.Join(",", pack.Columns[2].Cards.Select(c => c.GroupName)));
            Assert.Equal(4, pack.Columns[2].EstimatedWeight);
            Assert.False(pack.Columns[0].IsLastColumn);
            Assert.False(pack.Columns[1].IsLastColumn);
            Assert.True(pack.Columns[2].IsLastColumn);

            // Row metadata & alternating & move flags
            LinkGroupCardView g0Card = pack.Columns[0].Cards[0];
            Assert.True(g0Card.CanRename);
            Assert.Equal("6 项", g0Card.CountText);
            Assert.Equal("重命名分组：G0", g0Card.RenameAutomationName);
            Assert.False(g0Card.Rows[0].IsAlternateRow);
            Assert.True(g0Card.Rows[1].IsAlternateRow);
            Assert.False(g0Card.Rows[0].CanMoveUp);
            Assert.True(g0Card.Rows[0].CanMoveDown);
            Assert.True(g0Card.Rows[5].CanMoveUp);
            Assert.False(g0Card.Rows[5].CanMoveDown);

            // IsContextMenuActive INPC
            var changedProps = new List<string>();
            g0Card.Rows[0].PropertyChanged += (_, e) => changedProps.Add(e.PropertyName ?? string.Empty);
            g0Card.Rows[0].IsContextMenuActive = true;
            g0Card.Rows[0].IsContextMenuActive = true;
            Assert.Equal(new[] { nameof(LinkRowView.IsContextMenuActive) }, changedProps);

            // Filtered disables CanMoveUp/CanMoveDown, default/empty group disables CanRename
            var defaultSections = new List<LinkGroupSection>
            {
                new LinkGroupSection("", new[]
                {
                    Make("d1", "D1", "https://d1.example", ""),
                    Make("d2", "D2", "https://d2.example", "")
                })
            };
            LinkLayoutResult filtered = planner.Build(defaultSections, 2, true);
            LinkGroupCardView defCard = filtered.Columns[0].Cards[0];
            Assert.Equal(LinkItem.DefaultGroup, defCard.GroupName);
            Assert.False(defCard.CanRename);
            Assert.Equal(string.Empty, defCard.RenameAutomationName);
            Assert.All(defCard.Rows, r =>
            {
                Assert.False(r.CanMoveUp);
                Assert.False(r.CanMoveDown);
            });

            // Signature stability and sensitivity
            LinkLayoutResult packRepeat = planner.Build(sections, 3, false);
            Assert.Equal(pack.Signature, packRepeat.Signature);
            LinkLayoutResult packFiltered = planner.Build(sections, 3, true);
            Assert.NotEqual(pack.Signature, packFiltered.Signature);
            LinkLayoutResult pack2Cols = planner.Build(sections, 2, false);
            Assert.NotEqual(pack.Signature, pack2Cols.Signature);

            // End-to-end with LinkStore.BuildGroups
            var store = new LinkStore(Path.Combine(_runDir, "layout-store"));
            store.Load();
            for (int i = 0; i < 30; i++)
            {
                store.Upsert(new LinkItem { Name = $"Site {i}", Url = $"https://s{i}.example", Group = $"G{i % 4}" });
            }
            List<LinkGroupSection> builtGroups = store.BuildGroups(store.Load(), "");
            LinkLayoutResult e2e = planner.Build(builtGroups, planner.CalculateAvailableColumns(1280), false);
            Assert.Equal(3, e2e.ActualColumns);
            Assert.Equal(4, e2e.GroupCount);
            Assert.Equal(30, e2e.ShownCount);
        }
    }
}
