using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Sync;
using Workbench.Core.Usage.Storage;
using Workbench.Core.Usage.Sync;
using Xunit;

namespace Workbench.Tests.Core.M4
{
    [Trait("Category", "Core")]
    public sealed class UsageSyncAndRemoteReviewFixesTests : IDisposable
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly TimeSpan ProcessWaitLimit = TimeSpan.FromSeconds(15);
        private static readonly Dictionary<string, UsageCursorState> NoCursors = new Dictionary<string, UsageCursorState>();

        private readonly string _tempDir = Directory.CreateTempSubdirectory("wb-review-fixes-").FullName;
        private readonly UsageStore _store = new UsageStore();
        private readonly ClaudeUsageScanner _scanner = new ClaudeUsageScanner();
        private readonly RemoteSourceService _remote = new RemoteSourceService();

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup; junctions are removed in test finally blocks.
            }
        }

        [Fact]
        public void RemoteTestSource_ReturnsFalseForFileAndMissingDirectoryAndTrueForAccessibleDirectory()
        {
            string filePath = Path.Combine(_tempDir, "session_not_a_dir.dat");
            File.WriteAllText(filePath, "not a directory", Utf8NoBom);

            RemoteProbeResult fileResult = _remote.TestSource(new RemoteSessionSource { UncRoot = filePath });
            Assert.False(fileResult.Ok, "Passing a regular file path must not report the share as accessible.");
            Assert.NotEqual(0, fileResult.Code);
            Assert.False(string.IsNullOrWhiteSpace(fileResult.Message));
            Assert.NotEqual("共享目录可以访问", fileResult.Message);

            string missingDir = Path.Combine(_tempDir, "missing-remote-directory");
            RemoteProbeResult missingResult = _remote.TestSource(new RemoteSessionSource { UncRoot = missingDir });
            Assert.False(missingResult.Ok);
            Assert.Equal("Path", missingResult.Category);
            Assert.Equal(3, missingResult.Code);
            Assert.False(string.IsNullOrWhiteSpace(missingResult.Message));

            string emptyDir = Directory.CreateDirectory(Path.Combine(_tempDir, "empty-share")).FullName;
            RemoteProbeResult emptyResult = _remote.TestSource(new RemoteSessionSource { UncRoot = emptyDir });
            Assert.True(emptyResult.Ok, $"Accessible empty directory should pass: {emptyResult.Message}");
            Assert.Equal(0, emptyResult.Code);
            Assert.Equal("共享目录可以访问", emptyResult.Message);

            string populatedDir = Directory.CreateDirectory(Path.Combine(_tempDir, "populated-share")).FullName;
            File.WriteAllText(Path.Combine(populatedDir, "session_1.dat"), "x", Utf8NoBom);
            RemoteProbeResult populatedResult = _remote.TestSource(new RemoteSessionSource { UncRoot = populatedDir });
            Assert.True(populatedResult.Ok);
        }

        [Fact]
        public void Pricing_DefaultPathExistsAndLoadsAndModelLookupIsCaseInsensitive()
        {
            string defaultPricingPath = Path.Combine(AppContext.BaseDirectory, "UsagePricing.json");
            Assert.True(File.Exists(defaultPricingPath), $"Packaged pricing file missing at {defaultPricingPath}");
            byte[] defaultBytes = File.ReadAllBytes(defaultPricingPath);
            Assert.False(defaultBytes.Length >= 3 && defaultBytes[0] == 0xEF && defaultBytes[1] == 0xBB && defaultBytes[2] == 0xBF);
            using (JsonDocument doc = JsonDocument.Parse(defaultBytes))
            {
                Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
                Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("models").ValueKind);
            }

            Dictionary<string, UsagePricingEntry> defaultPricing = _store.LoadPricing();
            Assert.NotNull(defaultPricing);

            string customPath = Path.Combine(_tempDir, "custom-pricing.json");
            File.WriteAllText(customPath, """
                {
                  "source": "Synthetic case-insensitive pricing test.",
                  "models": {
                    "Claude-Review-Sonnet": {
                      "input": 3,
                      "output": 15,
                      "cacheWrite": 3.75,
                      "cacheRead": 0.3,
                      "cacheWrite1h": 6
                    }
                  }
                }
                """, Utf8NoBom);

            Dictionary<string, UsagePricingEntry> loaded = _store.LoadPricing(customPath);
            Assert.Single(loaded);
            Assert.True(loaded.ContainsKey("claude-review-sonnet"));
            Assert.True(loaded.ContainsKey("CLAUDE-REVIEW-SONNET"));
            Assert.Equal(3m, loaded["CLAUDE-REVIEW-SONNET"].Input);

            decimal? costFromLoaded = UsageStore.CalculateCost(
                "claude-review-sonnet", 1_000_000, 1_000_000, 0, 0, null, true, loaded);
            Assert.Equal(18m, costFromLoaded);

            // CalculateCost also tolerates callers supplying a case-sensitive dictionary.
            var caseSensitive = new Dictionary<string, UsagePricingEntry>(StringComparer.Ordinal)
            {
                ["Claude-Review-Sonnet"] = loaded["Claude-Review-Sonnet"]
            };
            decimal? costFromCaseSensitive = UsageStore.CalculateCost(
                "CLAUDE-REVIEW-SONNET", 1_000_000, 1_000_000, 0, 0, null, true, caseSensitive);
            Assert.Equal(18m, costFromCaseSensitive);
        }

        [Theory]
        [InlineData("Model-A")]
        [InlineData("model-a")]
        public void CalculateCost_NullPricingEntry_ReturnsUnknownCost(string model)
        {
            var pricing = Assert.IsType<Dictionary<string, UsagePricingEntry>>(
                JsonSerializer.Deserialize<Dictionary<string, UsagePricingEntry>>("""{"Model-A":null}"""));

            Assert.Null(UsageStore.CalculateCost(model, 100, 50, 0, 0, null, true, pricing));
        }

        [Fact]
        public void ClaudeScanner_JunctionAncestorRejectedWithReparseWarningWhileMissingKeepsOriginalWarning()
        {
            string target = Directory.CreateDirectory(Path.Combine(_tempDir, "junction-target")).FullName;
            string projects = Directory.CreateDirectory(Path.Combine(target, "projects")).FullName;
            string projectSub = Directory.CreateDirectory(Path.Combine(projects, "project-a")).FullName;
            File.WriteAllText(Path.Combine(projectSub, "sample.jsonl"), "{}\n", Utf8NoBom);

            string ancestorLink = Path.Combine(_tempDir, "junction-ancestor");
            string rootLink = Path.Combine(_tempDir, "junction-root");
            try
            {
                CreateJunction(ancestorLink, target);
                CreateJunction(rootLink, projects);

                UsageClaudeScanResult viaAncestor = _scanner.Scan(Path.Combine(ancestorLink, "projects"), NoCursors);
                Assert.False(viaAncestor.Available);
                Assert.Equal(0, viaAncestor.Files);
                Assert.Empty(viaAncestor.Rows);
                string ancestorWarning = Assert.Single(viaAncestor.Warnings);
                Assert.Contains("reparse point", ancestorWarning, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("重解析点", ancestorWarning);
                Assert.NotEqual("Claude projects directory is missing or unavailable.", ancestorWarning);

                UsageClaudeScanResult viaRoot = _scanner.Scan(rootLink, NoCursors);
                Assert.False(viaRoot.Available);
                Assert.Equal(0, viaRoot.Files);
                Assert.Contains("reparse point", Assert.Single(viaRoot.Warnings), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (Directory.Exists(rootLink)) { Directory.Delete(rootLink); }
                if (Directory.Exists(ancestorLink)) { Directory.Delete(ancestorLink); }
            }

            UsageClaudeScanResult direct = _scanner.Scan(projects, NoCursors);
            Assert.True(direct.Available);

            string missing = Path.Combine(_tempDir, "definitely-missing-projects");
            UsageClaudeScanResult missingScan = _scanner.Scan(missing, NoCursors);
            Assert.False(missingScan.Available);
            Assert.Equal(0, missingScan.Files);
            Assert.Equal("Claude projects directory is missing or unavailable.", Assert.Single(missingScan.Warnings));
        }

        [Fact]
        public async Task TraePostJson_ResponseBodyTimeoutTranslatesToInvalidOperationWhileCallerCancelPropagates()
        {
            MethodInfo? postJsonMethod = typeof(TraeSyncService).GetMethod(
                "PostJsonAsync", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(postJsonMethod);

            using (var httpClient = new HttpClient(new StubHttpHandler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new HangingBodyContent()
                };
                return Task.FromResult(response);
            })))
            {
                InvalidOperationException timeoutError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    InvokePostJsonAsync(postJsonMethod!, httpClient, TimeSpan.FromMilliseconds(150), CancellationToken.None));
                Assert.Equal("无法连接 TRAE 接口：请求超时。", timeoutError.Message);
                Assert.Contains("请求超时", timeoutError.Message);

                // Caller-initiated cancellation must continue to throw cancellation, not InvalidOperationException.
                using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    InvokePostJsonAsync(postJsonMethod!, httpClient, TimeSpan.FromSeconds(30), callerCts.Token));
            }

            using (var httpClient = new HttpClient(new StubHttpHandler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ThrowingBodyContent(new HttpRequestException("simulated-body-transport-failure"))
                };
                return Task.FromResult(response);
            })))
            {
                InvalidOperationException transportError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    InvokePostJsonAsync(postJsonMethod!, httpClient, TimeSpan.FromSeconds(5), CancellationToken.None));
                Assert.True(transportError.Message.StartsWith("无法连接 TRAE 接口：", StringComparison.Ordinal), transportError.Message);
            }
        }

        private static async Task InvokePostJsonAsync(
            MethodInfo method,
            HttpClient httpClient,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var task = (Task<JsonDocument>)method.Invoke(null, new object?[]
            {
                httpClient,
                "https://console.enterprise.trae.cn/trae/gtm/tob/api/v1/account/login",
                new Dictionary<string, object?> { ["Email"] = "review@example.com", ["Password"] = "pw" },
                new CookieContainer(),
                timeout,
                cancellationToken
            })!;
            JsonDocument doc = await task.ConfigureAwait(false);
            doc.Dispose();
        }

        private static void CreateJunction(string link, string target)
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/d /u /c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.Unicode,
                StandardErrorEncoding = Encoding.Unicode
            };
            using Process process = Process.Start(psi)!;
            process.StandardInput.Close();
            Task<string> stdOut = process.StandardOutput.ReadToEndAsync();
            Task<string> stdErr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit((int)ProcessWaitLimit.TotalMilliseconds), "mklink timed out.");
            string output = stdOut.GetAwaiter().GetResult() + stdErr.GetAwaiter().GetResult();
            Assert.True(process.ExitCode == 0, "mklink failed: " + output);
        }

        private sealed class StubHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

            public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _handler(request, cancellationToken);
        }

        private sealed class HangingBodyContent : HttpContent
        {
            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => SerializeToStreamAsync(stream, context, CancellationToken.None);

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
        }

        private sealed class ThrowingBodyContent : HttpContent
        {
            private readonly Exception _exception;

            public ThrowingBodyContent(Exception exception)
            {
                _exception = exception;
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => throw _exception;

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
                => Task.FromException(_exception);
        }
    }
}
