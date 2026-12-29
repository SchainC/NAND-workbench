using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Workbench.Core.Contracts;
using Workbench.Core.Links;
using Workbench.Core.Shell;
using Xunit;

namespace Workbench.Tests.Core.M1
{
    [Trait("Category", "Core")]
    public sealed class LegacyLinksInteropTests : IDisposable
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private readonly string _runDir;

        public LegacyLinksInteropTests()
        {
            _runDir = Path.Combine(Path.GetTempPath(), "wb-m1-interop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_runDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_runDir))
            {
                try { Directory.Delete(_runDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void LegacyLinksJson_RoundTripsWithUnknownFieldsAndExactDisplayProperties()
        {
            string dir = Path.Combine(_runDir, "legacy-links");
            Directory.CreateDirectory(dir);
            string filePath = Path.Combine(dir, "links.json");

            string legacyJson = @"{
  ""version"": 1,
  ""schemaNote"": ""legacy-export"",
  ""items"": [
    {
      ""id"": ""0f8fad5b-d9cb-469f-a165-70867728950e"",
      ""name"": ""研发 Wiki"",
      ""url"": ""https://wiki.internal.corp/spaces/nand/overview"",
      ""group"": ""工程研发"",
      ""note"": ""NAND 文档中心"",
      ""sortOrder"": 0,
      ""createdAt"": ""2026-01-10T09:00:00+08:00"",
      ""updatedAt"": ""2026-01-10T09:00:00+08:00"",
      ""legacyPin"": true
    },
    {
      ""id"": ""7c9e6679-7425-40de-944b-e07fc1f90ae7"",
      ""name"": ""监控"",
      ""url"": ""http://10.1.2.3:3000/d/abc/def/ghi/jkl/mno/pqr/stu/vwx"",
      ""group"": """",
      ""note"": """",
      ""sortOrder"": 1,
      ""createdAt"": ""2026-01-11T10:00:00+08:00"",
      ""updatedAt"": ""2026-01-11T10:00:00+08:00""
    }
  ]
}";
            File.WriteAllText(filePath, legacyJson, Utf8NoBom);

            ILinkStore store = new LinkStore(dir);
            List<LinkItem> loaded = store.Load();

            Assert.Equal(2, loaded.Count);
            Assert.False(store.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.None, store.LastLoadErrorKind);
            Assert.Equal("工程研发", loaded[0].DisplayGroup);
            Assert.Equal("研", loaded[0].Monogram);
            Assert.Equal("wiki.internal.corp/spaces/nand/overview", loaded[0].DisplayHost);
            Assert.Equal(LinkItem.DefaultGroup, loaded[1].DisplayGroup);
            Assert.Equal("10.1.2.3:3000/d/abc/def/ghi/jkl/mno/pq...", loaded[1].DisplayHost);

            loaded[0].Note = "NAND 文档中心（已更新）";
            store.Save(loaded);

            string savedRaw = File.ReadAllText(filePath, Utf8NoBom);
            Assert.Contains("\"schemaNote\": \"legacy-export\"", savedRaw);
            Assert.Contains("\"legacyPin\": true", savedRaw);
            Assert.Contains("NAND 文档中心（已更新）", savedRaw);
        }

        [Fact]
        public void PreferencesStore_RoundTrips_PreservesUnknownFields_AndFallsBackSafely()
        {
            string dir = Path.Combine(_runDir, "prefs");
            IPreferencesStore store = new PreferencesStore(dir);
            Assert.Equal(Path.Combine(Path.GetFullPath(dir), "wpf-theme.json"), store.FilePath);

            // Missing file -> defaults, never throws
            UserPreferences initial = store.Load();
            Assert.Equal(WorkbenchTheme.Light, initial.Theme);
            Assert.False(initial.SidebarCollapsed);

            // Existing file with unknown top-level fields and Chinese text
            Directory.CreateDirectory(dir);
            File.WriteAllText(store.FilePath, @"{
  ""Theme"": ""dark"",
  ""sidebarCollapsed"": true,
  ""customNote"": ""保留中文扩展"",
  ""nested"": { ""a"": 1, ""b"": [true, ""x""] }
}", Utf8NoBom);

            UserPreferences loaded = store.Load();
            Assert.Equal(WorkbenchTheme.Dark, loaded.Theme);
            Assert.True(loaded.SidebarCollapsed);

            store.Save(new UserPreferences { Theme = WorkbenchTheme.Light, SidebarCollapsed = false });
            byte[] bytes = File.ReadAllBytes(store.FilePath);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

            string savedJson = Utf8NoBom.GetString(bytes);
            Assert.Contains("保留中文扩展", savedJson);
            JsonObject obj = Assert.IsType<JsonObject>(JsonNode.Parse(savedJson));
            Assert.Equal("Light", obj["theme"]!.GetValue<string>());
            Assert.False(obj["sidebarCollapsed"]!.GetValue<bool>());
            Assert.Equal("保留中文扩展", obj["customNote"]!.GetValue<string>());
            Assert.Equal(1, obj["nested"]!["a"]!.GetValue<int>());
            Assert.Null(obj["Theme"]);

            // BOM-prefixed legacy file reads cleanly
            File.WriteAllBytes(store.FilePath, Encoding.UTF8.GetPreamble().Concat(Utf8NoBom.GetBytes("{\"theme\":\"Dark\",\"sidebarCollapsed\":true}")).ToArray());
            UserPreferences bomPrefs = store.Load();
            Assert.Equal(WorkbenchTheme.Dark, bomPrefs.Theme);
            Assert.True(bomPrefs.SidebarCollapsed);

            // Corrupt JSON falls back safely without throwing and Save recovers
            File.WriteAllText(store.FilePath, "{ broken", Utf8NoBom);
            UserPreferences fallback = store.Load();
            Assert.Equal(WorkbenchTheme.Light, fallback.Theme);
            Assert.False(fallback.SidebarCollapsed);

            // Non-object JSON falls back safely
            File.WriteAllText(store.FilePath, "[1,2,3]", Utf8NoBom);
            Assert.Equal(WorkbenchTheme.Light, store.Load().Theme);

            // Unknown theme value falls back to Light
            File.WriteAllText(store.FilePath, "{\"theme\":\"Solarized\",\"sidebarCollapsed\":true}", Utf8NoBom);
            UserPreferences badTheme = store.Load();
            Assert.Equal(WorkbenchTheme.Light, badTheme.Theme);
            Assert.True(badTheme.SidebarCollapsed);

            store.Save(new UserPreferences { Theme = WorkbenchTheme.Dark, SidebarCollapsed = true });
            Assert.Equal(WorkbenchTheme.Dark, store.Load().Theme);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp.*"));
        }

        [Theory]
        [InlineData("{\"theme\":\"Light\",\"theme\":\"Dark\"}")]
        [InlineData("{\"theme\":\"Light\",\"Theme\":\"Dark\"}")]
        [InlineData("{\"sidebarCollapsed\":true,\"sidebarCollapsed\":false}")]
        [InlineData("\"\uD800\"")]
        [InlineData("{\"theme\":\"\\uD800\"}")]
        [InlineData("{\"extra\":\"\\uDC00\"}")]
        [InlineData("{\"\\uD800\":\"val\"}")]
        [InlineData("{\"nested\":{\"k\":1,\"k\":2}}")]
        public void PreferencesStore_DuplicateKeysAndLoneSurrogates_LoadDefaultsAndSaveCleanly(string badJson)
        {
            string dir = Path.Combine(_runDir, "prefs-bad-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            IPreferencesStore store = new PreferencesStore(dir);
            File.WriteAllText(store.FilePath, badJson, Utf8NoBom);

            UserPreferences loaded = store.Load();
            Assert.Equal(WorkbenchTheme.Light, loaded.Theme);
            Assert.False(loaded.SidebarCollapsed);

            store.Save(new UserPreferences { Theme = WorkbenchTheme.Dark, SidebarCollapsed = true });
            UserPreferences reloaded = store.Load();
            Assert.Equal(WorkbenchTheme.Dark, reloaded.Theme);
            Assert.True(reloaded.SidebarCollapsed);

            string clean = File.ReadAllText(store.FilePath, Utf8NoBom);
            Assert.DoesNotContain("extra", clean);
            Assert.DoesNotContain("nested", clean);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp.*"));
        }
    }
}
