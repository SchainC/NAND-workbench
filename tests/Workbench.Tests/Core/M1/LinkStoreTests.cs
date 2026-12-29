using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Links;
using Xunit;

namespace Workbench.Tests.Core.M1
{
    [Trait("Category", "Core")]
    public sealed class LinkStoreTests : IDisposable
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly string[] StoreTempPatterns =
        {
            "links.json.*.tmp",
            "links.replaced.*.tmp",
            "links.bakold.*.tmp",
            "links.evicted.*.tmp",
            "links.oldprimary.*.tmp",
            "links.restore.*.tmp"
        };

        private readonly string _runDir;

        public LinkStoreTests()
        {
            _runDir = Path.Combine(Path.GetTempPath(), "wb-m1-links-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_runDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_runDir))
            {
                try { Directory.Delete(_runDir, recursive: true); } catch { }
            }
        }

        private string SubDir(string name)
        {
            string dir = Path.Combine(_runDir, name);
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void WriteUtf8(string path, string content)
        {
            string? parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            File.WriteAllText(path, content, Utf8NoBom);
        }

        private static byte[]? ReadBytesOrNull(string path) =>
            File.Exists(path) ? File.ReadAllBytes(path) : null;

        private static LinkItem NewLink(string name, string url, string group = "", string note = "", string id = "") =>
            new LinkItem { Id = id, Name = name, Url = url, Group = group, Note = note };

        private static string[] GetOwnTempAndLockFiles(string dir)
        {
            if (!Directory.Exists(dir))
            {
                return Array.Empty<string>();
            }

            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pattern in StoreTempPatterns)
            {
                foreach (string f in Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    files.Add(f);
                }
            }
            foreach (string f in Directory.GetFiles(dir, "*.lock", SearchOption.TopDirectoryOnly))
            {
                files.Add(f);
            }
            return files.ToArray();
        }

        private static void InvokeWriteEntry(string kind, LinkStore store, LinkItem probe)
        {
            switch (kind)
            {
                case "Save":
                    store.Save(new[] { probe });
                    break;
                case "Upsert":
                    store.Upsert(probe);
                    break;
                case "Delete":
                    store.Delete(string.IsNullOrEmpty(probe.Id) ? "probe-id" : probe.Id);
                    break;
                case "RenameGroup":
                    store.RenameGroup("测试源组", "测试目标组");
                    break;
                case "MoveInGroup":
                    store.MoveInGroup(string.IsNullOrEmpty(probe.Id) ? "probe-id" : probe.Id, 1);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        private static void AssertAllFiveWritesRejected(string dir, Func<LinkStore> factory, LinkLoadErrorKind expectedKind)
        {
            string mainPath = Path.Combine(dir, "links.json");
            string bakPath = Path.Combine(dir, "links.backup.json");
            byte[]? mainBefore = ReadBytesOrNull(mainPath);
            byte[]? bakBefore = ReadBytesOrNull(bakPath);

            foreach (string kind in new[] { "Save", "Upsert", "Delete", "RenameGroup", "MoveInGroup" })
            {
                LinkStore store = factory();
                var probe = NewLink("写入探测", "https://probe.example.com", "测试源组", "", "probe-id");
                Assert.Throws<InvalidOperationException>(() => InvokeWriteEntry(kind, store, probe));
                Assert.True(store.RecoveryRequired, $"{kind} must keep RecoveryRequired=true");
                Assert.False(string.IsNullOrEmpty(store.LastLoadError), $"{kind} must preserve LastLoadError");
                Assert.Equal(expectedKind, store.LastLoadErrorKind);
                Assert.Equal(mainBefore, ReadBytesOrNull(mainPath));
                Assert.Equal(bakBefore, ReadBytesOrNull(bakPath));
            }
        }

        private sealed class DelayedEnumerable : IEnumerable<LinkItem>
        {
            private readonly IList<LinkItem> _items;
            private readonly Action _duringEnumerate;

            public DelayedEnumerable(IList<LinkItem> items, Action duringEnumerate)
            {
                _items = items;
                _duringEnumerate = duringEnumerate;
            }

            public IEnumerator<LinkItem> GetEnumerator()
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (i == 0)
                    {
                        _duringEnumerate();
                    }
                    yield return _items[i];
                }
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        [Fact]
        public void EmptyDirectory_ReturnsEmptyWithoutCreatingFile_AndReportsMissing()
        {
            string dir = Path.Combine(_runDir, "empty-not-created");
            var store = new LinkStore(dir);

            List<LinkItem> items = store.Load();

            Assert.Empty(items);
            Assert.False(File.Exists(store.FilePath));
            Assert.False(store.RecoveryRequired);
            Assert.False(store.RecoveredFromBackup);
            Assert.Equal(LinkLoadErrorKind.Missing, store.LastLoadErrorKind);
            Assert.Equal(string.Empty, store.LastLoadError);
            Assert.Empty(GetOwnTempAndLockFiles(dir));
        }

        [Fact]
        public void CrudGroupingSearchAndUtf8NoBom_RoundTripsAccurately()
        {
            string dir = SubDir("crud");
            var store = new LinkStore(dir);
            Assert.Empty(store.Load());

            LinkItem a = store.Upsert(NewLink("门户首页", "portal.corp.local", "日常办公", "内部入口"));
            LinkItem b = store.Upsert(NewLink("OA 审批", "https://oa.corp.local/flow", "日常办公"));
            LinkItem c = store.Upsert(NewLink("Lab 看板", "http://10.0.0.10:8080/lab/status", "工程测试"));
            LinkItem d = store.Upsert(NewLink("未分组站点", "misc.corp.local", ""));

            Assert.Equal("门", a.Monogram);
            Assert.Equal("OA", b.Monogram);
            Assert.Equal(LinkItem.DefaultGroup, d.DisplayGroup);
            Assert.Equal("10.0.0.10:8080/lab/status", c.DisplayHost);

            List<LinkItem> loaded = store.Load();
            Assert.Equal(4, loaded.Count);
            Assert.Equal(LinkLoadErrorKind.None, store.LastLoadErrorKind);

            Assert.Equal(new[] { "日常办公", "工程测试", LinkItem.DefaultGroup }, store.GetGroupNames(loaded));

            List<LinkGroupSection> groups = store.BuildGroups(loaded, "");
            Assert.Equal(3, groups.Count);
            Assert.Equal("日常办公", groups[0].GroupName);
            Assert.Equal(2, groups[0].Count);

            List<LinkGroupSection> byIp = store.BuildGroups(loaded, "10.0.0.10");
            Assert.Single(byIp);
            Assert.Equal(c.Id, byIp[0].Items[0].Id);

            List<LinkGroupSection> byNote = store.BuildGroups(loaded, "内部入口");
            Assert.Single(byNote);
            Assert.Equal(a.Id, byNote[0].Items[0].Id);

            // Update preserves Id and CreatedAt
            a.Name = "门户首页-新版";
            LinkItem updatedA = store.Upsert(a);
            Assert.Equal(a.Id, updatedA.Id);
            Assert.Equal(a.CreatedAt, updatedA.CreatedAt);
            Assert.Equal(4, store.Load().Count);

            // MoveInGroup keeps inter-group order
            Assert.True(store.MoveInGroup(b.Id, -1));
            Assert.False(store.MoveInGroup(b.Id, -1));
            List<LinkGroupSection> afterMove = store.BuildGroups(store.Load(), "");
            Assert.Equal(b.Id, afterMove[0].Items[0].Id);
            Assert.Equal(a.Id, afterMove[0].Items[1].Id);
            Assert.Equal("工程测试", afterMove[1].GroupName);

            // UTF-8 no BOM with readable Chinese
            byte[] bytes = File.ReadAllBytes(store.FilePath);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Contains("门户首页-新版", Utf8NoBom.GetString(bytes));

            // Delete
            Assert.True(store.Delete(d.Id));
            Assert.False(store.Delete("non-existent-id"));
            Assert.Equal(3, store.Load().Count);
            Assert.Empty(GetOwnTempAndLockFiles(dir));
        }

        [Fact]
        public void EmptyItemsArray_AndOptionalEmptyFields_AreLegal()
        {
            string dir = SubDir("empty-array");
            WriteUtf8(Path.Combine(dir, "links.json"), @"{
  ""version"": 1,
  ""items"": []
}");
            var store = new LinkStore(dir);
            Assert.Empty(store.Load());
            Assert.False(store.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.None, store.LastLoadErrorKind);

            LinkItem added = store.Upsert(NewLink("新条目", "https://example.com"));
            Assert.Single(store.Load());
            Assert.Equal(added.Id, store.Load()[0].Id);

            // Empty group/note and null/omitted sortOrder/createdAt/updatedAt
            string dir2 = SubDir("optional-fields");
            WriteUtf8(Path.Combine(dir2, "links.json"), @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""i1"", ""name"": ""A"", ""url"": ""https://a.example"", ""group"": """", ""note"": """", ""sortOrder"": null },
    { ""id"": ""i2"", ""name"": ""B"", ""url"": ""https://b.example"", ""createdAt"": null, ""updatedAt"": null }
  ]
}");
            var store2 = new LinkStore(dir2);
            List<LinkItem> loaded2 = store2.Load();
            Assert.Equal(2, loaded2.Count);
            Assert.Equal(string.Empty, loaded2[0].Group);
            Assert.Equal(string.Empty, loaded2[0].Note);
            Assert.Equal(0, loaded2[0].SortOrder);
            Assert.Equal(1, loaded2[1].SortOrder);
        }

        [Fact]
        public void UnloadedSave_AllowedOnEmptyDir_RefusedOnExistingFile()
        {
            string emptyDir = Path.Combine(_runDir, "unloaded-empty");
            var emptyStore = new LinkStore(emptyDir);
            emptyStore.Save(new[] { NewLink("首次", "https://first.example", id: "first") });
            Assert.Single(new LinkStore(emptyDir).Load());

            string existingDir = SubDir("unloaded-existing");
            var seed = new LinkStore(existingDir);
            seed.Load();
            seed.Upsert(NewLink("既存", "https://existing.example", id: "ex1"));
            byte[] before = File.ReadAllBytes(seed.FilePath);

            var unloaded = new LinkStore(existingDir);
            Assert.Throws<InvalidOperationException>(() =>
                unloaded.Save(new[] { NewLink("覆盖", "https://bad.example", id: "bad") }));
            Assert.Equal(before, File.ReadAllBytes(seed.FilePath));
        }

        [Fact]
        public void LockedPrimaryFile_ReportsIoError_NotMissing()
        {
            string dir = SubDir("io-lock");
            string filePath = Path.Combine(dir, "links.json");
            WriteUtf8(filePath, "{\"version\":1,\"items\":[]}");

            using var lockStream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var store = new LinkStore(dir);
            List<LinkItem> items = store.Load();

            Assert.Empty(items);
            Assert.True(store.RecoveryRequired);
            Assert.False(store.RecoveredFromBackup);
            Assert.Equal(LinkLoadErrorKind.IoError, store.LastLoadErrorKind);
            Assert.Throws<InvalidOperationException>(() => store.Upsert(NewLink("x", "https://x.example")));
        }

        [Fact]
        public void DirectoryNamedLinksJson_ReportsIoError_NotMissing()
        {
            string dir = SubDir("dir-as-file");
            Directory.CreateDirectory(Path.Combine(dir, "links.json"));

            var store = new LinkStore(dir);
            Assert.Empty(store.Load());
            Assert.True(store.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.IoError, store.LastLoadErrorKind);
        }

        [Fact]
        public void CorruptJson_WithValidBackup_RecoversAndSavesRecoveryCopy()
        {
            string dir = SubDir("recover");
            string mainPath = Path.Combine(dir, "links.json");
            string bakPath = Path.Combine(dir, "links.backup.json");
            string corruptContent = "{ corrupt json !!!";
            string validBackup = @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""b1"", ""name"": ""备份项"", ""url"": ""https://bak.example"", ""group"": ""测试"", ""note"": """", ""sortOrder"": 0, ""createdAt"": """", ""updatedAt"": """" }
  ]
}";
            WriteUtf8(mainPath, corruptContent);
            WriteUtf8(bakPath, validBackup);
            byte[] corruptBytes = File.ReadAllBytes(mainPath);
            byte[] backupBytes = File.ReadAllBytes(bakPath);

            var store = new LinkStore(dir);
            List<LinkItem> loaded = store.Load();

            Assert.Single(loaded);
            Assert.Equal("b1", loaded[0].Id);
            Assert.True(store.RecoveredFromBackup);
            Assert.False(store.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.RecoveredFromBackup, store.LastLoadErrorKind);

            store.Upsert(NewLink("恢复后新增", "https://after.example", "测试", "", "b2"));

            Assert.False(store.RecoveredFromBackup);
            Assert.False(store.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.None, store.LastLoadErrorKind);
            Assert.Equal(backupBytes, File.ReadAllBytes(bakPath));
            string[] recoveryFiles = Directory.GetFiles(dir, "links.recovery-*.json");
            Assert.Single(recoveryFiles);
            Assert.Equal(corruptBytes, File.ReadAllBytes(recoveryFiles[0]));
            Assert.Empty(GetOwnTempAndLockFiles(dir));
        }

        [Fact]
        public void CorruptJson_WithoutBackup_EntersReadOnlyCorruptJson()
        {
            string dir = SubDir("corrupt-no-bak");
            WriteUtf8(Path.Combine(dir, "links.json"), "{ not valid json");

            AssertAllFiveWritesRejected(dir, () =>
            {
                var s = new LinkStore(dir);
                Assert.Empty(s.Load());
                return s;
            }, LinkLoadErrorKind.CorruptJson);
        }

        [Theory]
        [InlineData("{\"version\":2,\"items\":[]}")]
        [InlineData("{\"Version\":2,\"items\":[]}")]
        [InlineData("{\"\\u0056ersion\":2,\"items\":[]}")]
        [InlineData("{\"version\":999999999999999999999999999,\"items\":[]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\"a\",\"id\":\"a\"}],\"Version\":2}")]
        public void FutureVersionPrimary_NeverFallsBackToBackup_AndBlocksAllWrites(string primaryJson)
        {
            string dir = SubDir("v2-pri-" + Math.Abs(primaryJson.GetHashCode()));
            WriteUtf8(Path.Combine(dir, "links.json"), primaryJson);
            WriteUtf8(Path.Combine(dir, "links.backup.json"), @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""ok1"", ""name"": ""OK"", ""url"": ""https://ok.example"", ""group"": """", ""note"": """", ""sortOrder"": 0, ""createdAt"": """", ""updatedAt"": """" }
  ]
}");

            AssertAllFiveWritesRejected(dir, () =>
            {
                var s = new LinkStore(dir);
                List<LinkItem> items = s.Load();
                Assert.Empty(items);
                Assert.False(s.RecoveredFromBackup);
                return s;
            }, LinkLoadErrorKind.FutureVersion);
        }

        [Fact]
        public void FutureVersionBackup_BlocksAllWrites_AndPreservesBackup()
        {
            string dir = SubDir("v2-bak");
            WriteUtf8(Path.Combine(dir, "links.json"), @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""ok1"", ""name"": ""OK"", ""url"": ""https://ok.example"", ""group"": """", ""note"": """", ""sortOrder"": 0, ""createdAt"": """", ""updatedAt"": """" }
  ]
}");
            WriteUtf8(Path.Combine(dir, "links.backup.json"), "{\"\\u0056ersion\":2,\"items\":[]}");

            AssertAllFiveWritesRejected(dir, () =>
            {
                var s = new LinkStore(dir);
                List<LinkItem> items = s.Load();
                Assert.Single(items);
                return s;
            }, LinkLoadErrorKind.FutureVersion);
        }

        [Theory]
        [InlineData("[]")]
        [InlineData("{}")]
        [InlineData("{\"version\":\"1\",\"items\":[]}")]
        [InlineData("{\"version\":1.0,\"items\":[]}")]
        [InlineData("{\"version\":1e0,\"items\":[]}")]
        [InlineData("{\"version\":0,\"items\":[]}")]
        [InlineData("{\"version\":-1,\"items\":[]}")]
        [InlineData("{\"version\":-99999999999999999999999,\"items\":[]}")]
        [InlineData("{\"version\":1}")]
        [InlineData("{\"version\":1,\"items\":{}}")]
        [InlineData("{\"version\":1,\"items\":[123]}")]
        [InlineData("{\"Version\":1,\"items\":[]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\"\",\"name\":\"A\",\"url\":\"https://a.example\"}]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\" a \",\"name\":\"A\",\"url\":\"https://a.example\"}]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\"a\",\"Name\":\"A\",\"url\":\"https://a.example\"}]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"   \",\"url\":\"https://a.example\"}]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"A\",\"url\":\"\"}]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"A\",\"url\":\"https://a.example\",\"group\":123}]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"A\",\"url\":\"https://a.example\",\"sortOrder\":1.5}]}")]
        [InlineData("{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"A\",\"url\":\"https://a.example\",\"sortOrder\":999999999999}]}")]
        public void SchemaInvalidJson_ReportsSchemaInvalid_AndEntersReadOnly(string json)
        {
            string dir = SubDir("schema-" + Guid.NewGuid().ToString("N"));
            WriteUtf8(Path.Combine(dir, "links.json"), json);

            var store = new LinkStore(dir);
            Assert.Empty(store.Load());
            Assert.True(store.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.SchemaInvalid, store.LastLoadErrorKind);
        }

        [Fact]
        public void CaseInsensitiveDuplicateId_ReportsDuplicateId()
        {
            string dir = SubDir("dup-id");
            WriteUtf8(Path.Combine(dir, "links.json"), @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""abc"", ""name"": ""A"", ""url"": ""https://a.example"" },
    { ""id"": ""ABC"", ""name"": ""B"", ""url"": ""https://b.example"" }
  ]
}");

            var store = new LinkStore(dir);
            Assert.Empty(store.Load());
            Assert.True(store.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.DuplicateId, store.LastLoadErrorKind);
            Assert.Contains("items[1].id", store.LastLoadError);
        }

        [Fact]
        public void NestedDuplicateKeys_IncludeExactJsonPath()
        {
            string dir = SubDir("nested-dup");
            WriteUtf8(Path.Combine(dir, "links.json"), @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""a"", ""name"": ""A"", ""url"": ""https://a.example"" },
    { ""id"": ""b"", ""id"": ""c"", ""name"": ""B"", ""url"": ""https://b.example"" }
  ]
}");
            var store = new LinkStore(dir);
            Assert.Empty(store.Load());
            Assert.True(store.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.CorruptJson, store.LastLoadErrorKind);
            Assert.Contains("items[1].id", store.LastLoadError);

            string dir2 = SubDir("nested-dup-meta");
            WriteUtf8(Path.Combine(dir2, "links.json"), @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""a"", ""name"": ""A"", ""url"": ""https://a.example"" },
    { ""id"": ""b"", ""name"": ""B"", ""url"": ""https://b.example"", ""meta"": { ""k"": 1, ""k"": 2 } }
  ]
}");
            var store2 = new LinkStore(dir2);
            Assert.Empty(store2.Load());
            Assert.Equal(LinkLoadErrorKind.CorruptJson, store2.LastLoadErrorKind);
            Assert.Contains("items[1].meta.k", store2.LastLoadError);
        }

        [Fact]
        public void IllegalLexicalJsonCases_AllRejectedAsCorruptJson()
        {
            string[] badCases =
            {
                "",
                "   \r\n\t ",
                "{'version':1,'items':[]}",
                "{version:1,items:[]}",
                "{\"version\":1,\"items\":[],}",
                "{\"version\":1,\"items\":[1,]}",
                "{\"version\":1,\"items\":[],} // comment",
                "{\"version\":1,/*c*/\"items\":[]}",
                "{\"version\":NaN,\"items\":[]}",
                "{\"version\":Infinity,\"items\":[]}",
                "{\"version\":-Infinity,\"items\":[]}",
                "{\"version\":01,\"items\":[]}",
                "{\"version\":1.,\"items\":[]}",
                "{\"version\":-,\"items\":[]}",
                "{\"version\":1e,\"items\":[]}",
                "{\"version\":1,\"items\":[\"a\u0001b\"]}",
                "{\"version\":1,\"items\":[\"\\x20\"]}",
                "{\"version\":1,\"items\":[\"\\u12\"]}",
                "{\"version\":1,\"items\":[\"\\u123g\"]}",
                "{\"version\":1,\"items\":[\"unclosed}",
                "{\"version\":1,\"items\":[",
                "{\"version\":1,\"items\":[]",
                "{\"version\":1,\"items\":[]} trailing",
                new string('[', 135) + new string(']', 135)
            };

            Assert.True(badCases.Length >= 20);
            for (int i = 0; i < badCases.Length; i++)
            {
                string dir = SubDir("lex-" + i);
                WriteUtf8(Path.Combine(dir, "links.json"), badCases[i]);
                var store = new LinkStore(dir);
                Assert.Empty(store.Load());
                Assert.True(store.RecoveryRequired, $"Case #{i} should require recovery: {badCases[i]}");
                Assert.Equal(LinkLoadErrorKind.CorruptJson, store.LastLoadErrorKind);
            }
        }

        [Fact]
        public void LoneSurrogates_RejectedOnLoadAndWrite_WhileValidPairsRoundTrip()
        {
            string[] badJson =
            {
                "{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"\\uD800\",\"url\":\"https://a.example\"}]}",
                "{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"\\uDC00\",\"url\":\"https://a.example\"}]}",
                "{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"\\uD800\\u0041\",\"url\":\"https://a.example\"}]}",
                "{\"version\":1,\"items\":[{\"id\":\"a\",\"name\":\"\\uD800x\",\"url\":\"https://a.example\"}]}"
            };

            for (int i = 0; i < badJson.Length; i++)
            {
                string dir = SubDir("surr-load-" + i);
                WriteUtf8(Path.Combine(dir, "links.json"), badJson[i]);
                var s = new LinkStore(dir);
                Assert.Empty(s.Load());
                Assert.Equal(LinkLoadErrorKind.CorruptJson, s.LastLoadErrorKind);
            }

            string writeDir = SubDir("surr-write");
            var store = new LinkStore(writeDir);
            store.Load();
            string loneHigh = "\uD800";
            string loneLow = "\uDC00";
            Assert.Throws<ArgumentException>(() => store.Upsert(NewLink("bad" + loneHigh, "https://a.example")));
            Assert.Throws<ArgumentException>(() => store.RenameGroup("old" + loneLow, "new"));
            Assert.Throws<ArgumentException>(() => store.Save(new[] { NewLink("bad" + loneLow, "https://a.example", id: "x") }));

            // Valid surrogate pair round-trips
            LinkItem emoji = store.Upsert(NewLink("测试😀", "https://emoji.example", "组🚀", "备注🔥"));
            LinkItem reloaded = Assert.Single(new LinkStore(writeDir).Load());
            Assert.Equal(emoji.Name, reloaded.Name);
            Assert.Equal(emoji.Group, reloaded.Group);
            Assert.Equal(emoji.Note, reloaded.Note);
        }

        [Fact]
        public void Save_RejectsNullItems_WhitespaceIds_AndDuplicateIds()
        {
            string dir = SubDir("save-validation");
            var store = new LinkStore(dir);
            store.Load();

            Assert.Throws<ArgumentException>(() => store.Save(new LinkItem[] { null! }));
            Assert.Throws<ArgumentException>(() => store.Save(new[] { NewLink("A", "https://a.example", id: " a ") }));
            Assert.Throws<ArgumentException>(() => store.Save(new[]
            {
                NewLink("A", "https://a.example", id: "dup"),
                NewLink("B", "https://b.example", id: "DUP")
            }));
            Assert.False(File.Exists(store.FilePath));
        }

        [Fact]
        public void Upsert_SortOrderIntMaxValue_NormalizesWithoutOverflow()
        {
            string dir = SubDir("sort-max");
            var store = new LinkStore(dir);
            store.Load();
            store.Save(new[]
            {
                new LinkItem { Id = "m1", Name = "Max", Url = "https://m1.example", SortOrder = int.MaxValue }
            });

            LinkItem second = store.Upsert(NewLink("Second", "https://m2.example"));
            List<LinkItem> loaded = store.Load();
            Assert.Equal(2, loaded.Count);
            Assert.Equal(0, loaded.Single(x => x.Id == "m1").SortOrder);
            Assert.Equal(1, loaded.Single(x => x.Id == second.Id).SortOrder);
        }

        [Fact]
        public void ExternalTamper_OnPrimaryOrBackup_RejectedAcrossAllFiveWrites()
        {
            foreach (string target in new[] { "primary", "backup" })
            {
                foreach (string kind in new[] { "Save", "Upsert", "Delete", "RenameGroup", "MoveInGroup" })
                {
                    string dir = SubDir($"tamper-{target}-{kind}");
                    var store = new LinkStore(dir);
                    store.Load();
                    store.Upsert(NewLink("初始1", "https://one.example", "测试源组", "", "probe-id"));
                    store.Upsert(NewLink("初始2", "https://two.example", "测试源组", "", "probe-2"));
                    Assert.True(File.Exists(store.BackupPath));

                    // External tamper after snapshot
                    string tamperPath = target == "primary" ? store.FilePath : store.BackupPath;
                    WriteUtf8(tamperPath, "{\"version\":2,\"items\":[]}");
                    byte[]? mainSnap = ReadBytesOrNull(store.FilePath);
                    byte[]? bakSnap = ReadBytesOrNull(store.BackupPath);

                    var probe = NewLink("新", "https://new.example", "测试源组", "", "probe-id");
                    Assert.ThrowsAny<InvalidOperationException>(() => InvokeWriteEntry(kind, store, probe));
                    Assert.True(store.RecoveryRequired, $"{target}/{kind} must set RecoveryRequired=true");
                    Assert.Equal(LinkLoadErrorKind.FutureVersion, store.LastLoadErrorKind);
                    Assert.Equal(mainSnap, ReadBytesOrNull(store.FilePath));
                    Assert.Equal(bakSnap, ReadBytesOrNull(store.BackupPath));
                }
            }
        }

        [Fact]
        public void Save_CapturesCallerSnapshotBeforeEnumeration_BlockingToctouOverwrite()
        {
            string dir = SubDir("toctou");
            var store = new LinkStore(dir);
            store.Load();
            store.Upsert(NewLink("Seed", "https://seed.example", id: "s1"));

            var delayed = new DelayedEnumerable(
                new[] { NewLink("Stale", "https://stale.example", id: "stale") },
                () => store.Upsert(NewLink("Concurrent", "https://concurrent.example", id: "c1")));

            Assert.ThrowsAny<InvalidOperationException>(() => store.Save(delayed));
            Assert.True(store.RecoveryRequired);

            List<LinkItem> onDisk = new LinkStore(dir).Load();
            Assert.Contains(onDisk, x => x.Id == "c1");
            Assert.DoesNotContain(onDisk, x => x.Id == "stale");
        }

        [Fact]
        public void RawExtensionsAndEscapedKeys_RoundTripLosslessly()
        {
            string dir = SubDir("extensions");
            WriteUtf8(Path.Combine(dir, "links.json"), @"{
  ""version"": 1,
  ""topMeta"": { ""flag"": true, ""nums"": [1, 2, 3] },
  ""\u0078"": ""escaped-top"",
  ""items"": [
    {
      ""id"": ""ext1"",
      ""name"": ""扩展项"",
      ""url"": ""https://ext.example"",
      ""group"": ""旧组"",
      ""note"": """",
      ""sortOrder"": 0,
      ""createdAt"": """",
      ""updatedAt"": """",
      ""\u0079"": ""escaped-item"",
      ""customObj"": { ""a"": 10.50, ""b"": ""中文"" }
    }
  ]
}");
            var store = new LinkStore(dir);
            Assert.Single(store.Load());

            store.RenameGroup("旧组", "新组");
            LinkItem item = store.Load()[0];
            item.Name = "扩展项-改名";
            store.Upsert(item);

            string raw = File.ReadAllText(store.FilePath, Utf8NoBom);
            Assert.Contains("\"topMeta\": { \"flag\": true, \"nums\": [1, 2, 3] }", raw);
            Assert.Contains("\"\\u0078\": \"escaped-top\"", raw);
            Assert.Contains("\"\\u0079\": \"escaped-item\"", raw);
            Assert.Contains("\"customObj\": { \"a\": 10.50, \"b\": \"中文\" }", raw);
        }

        [Fact]
        public void PreExistingTempFile_UntouchedAcrossWritesAndRollbacks()
        {
            string dir = SubDir("preserve-rf");
            string rfPath = Path.Combine(dir, "~RF1234.TMP");
            byte[] rfBytes = Utf8NoBom.GetBytes("external-rf-sentinel-bytes");
            File.WriteAllBytes(rfPath, rfBytes);

            var store = new LinkStore(dir);
            store.Load();
            store.Upsert(NewLink("One", "https://one.example", id: "1"));
            store.Upsert(NewLink("Two", "https://two.example", id: "2"));

            // Force backup promotion rollback by holding FileShare.Read on links.backup.json
            byte[] priBefore = File.ReadAllBytes(store.FilePath);
            byte[] bakBefore = File.ReadAllBytes(store.BackupPath);
            using (var bakLock = new FileStream(store.BackupPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.ThrowsAny<InvalidOperationException>(() =>
                    store.Upsert(NewLink("Three", "https://three.example", id: "3")));
            }

            Assert.True(store.RecoveryRequired);
            Assert.Equal(priBefore, File.ReadAllBytes(store.FilePath));
            Assert.Equal(bakBefore, File.ReadAllBytes(store.BackupPath));
            Assert.Equal(rfBytes, File.ReadAllBytes(rfPath));
            Assert.Empty(GetOwnTempAndLockFiles(dir));
        }

        [Fact]
        public async Task NamedMutexContention_BlocksLoadUntilReleased_AndCreatesNoLockFile()
        {
            string dir = SubDir("mutex-test");
            WriteUtf8(Path.Combine(dir, "links.json"), @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""m1"", ""name"": ""MutexItem"", ""url"": ""https://mutex.example"" }
  ]
}");
            string normalized = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string hash = Convert.ToHexStringLower(SHA256.HashData(Utf8NoBom.GetBytes(normalized.ToUpperInvariant())));
            string mutexName = "Local\\Workbench.Links.Store." + hash;

            using var heldReady = new ManualResetEventSlim(false);
            using var releaseMutex = new ManualResetEventSlim(false);
            Task holder = Task.Run(() =>
            {
                using var m = new Mutex(false, mutexName);
                Assert.True(m.WaitOne(TimeSpan.FromSeconds(5)));
                try
                {
                    heldReady.Set();
                    releaseMutex.Wait(TimeSpan.FromSeconds(10));
                }
                finally
                {
                    m.ReleaseMutex();
                }
            });

            Assert.True(heldReady.Wait(TimeSpan.FromSeconds(5)));
            var store = new LinkStore(dir);
            Task<List<LinkItem>> loadTask = Task.Run(() => store.Load());

            Task finishedFirst = await Task.WhenAny(loadTask, Task.Delay(250));
            Assert.NotSame(loadTask, finishedFirst);
            releaseMutex.Set();
            List<LinkItem> loaded = await loadTask.WaitAsync(TimeSpan.FromSeconds(5));
            await holder.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Single(loaded);
            Assert.Empty(GetOwnTempAndLockFiles(dir));
        }

        [Fact]
        public void SameAndDualInstanceConcurrency_NeverCorruptsStore()
        {
            string dir = SubDir("concurrency");
            var storeA = new LinkStore(dir);
            storeA.Load();
            storeA.Upsert(NewLink("Seed", "https://seed.example", id: "seed"));

            int conflicts = 0;
            int successes = 0;
            var storeB = new LinkStore(dir);

            Parallel.For(0, 12, i =>
            {
                LinkStore s = (i % 2 == 0) ? storeA : storeB;
                try
                {
                    s.Load();
                    s.Upsert(NewLink("Item " + i, $"https://c{i}.example", id: "id-" + i));
                    Interlocked.Increment(ref successes);
                }
                catch (InvalidOperationException)
                {
                    Interlocked.Increment(ref conflicts);
                }
            });

            Assert.True(successes > 0);
            Assert.Equal(12, successes + conflicts);
            var verify = new LinkStore(dir);
            List<LinkItem> finalItems = verify.Load();
            Assert.False(verify.RecoveryRequired);
            Assert.Equal(LinkLoadErrorKind.None, verify.LastLoadErrorKind);
            Assert.Contains(finalItems, x => x.Id == "seed");
            Assert.Empty(GetOwnTempAndLockFiles(dir));
        }

        [Fact]
        public void ExternallyCreatedFutureVersion_AfterEmptyLoad_ReportsFutureVersionAcrossAllFiveWrites()
        {
            foreach (string target in new[] { "primary", "backup" })
            {
                foreach (string kind in new[] { "Save", "Upsert", "Delete", "RenameGroup", "MoveInGroup" })
                {
                    string dir = SubDir($"empty-load-v2-{target}-{kind}");
                    var store = new LinkStore(dir);
                    Assert.Empty(store.Load());
                    Assert.Equal(LinkLoadErrorKind.Missing, store.LastLoadErrorKind);

                    string tamperPath = target == "primary" ? store.FilePath : store.BackupPath;
                    WriteUtf8(tamperPath, "{\"version\":2,\"items\":[]}");
                    byte[]? mainSnap = ReadBytesOrNull(store.FilePath);
                    byte[]? bakSnap = ReadBytesOrNull(store.BackupPath);

                    var probe = NewLink("新", "https://new.example", "测试源组", "", "probe-id");
                    Assert.ThrowsAny<InvalidOperationException>(() => InvokeWriteEntry(kind, store, probe));
                    Assert.True(store.RecoveryRequired, $"{target}/{kind} must set RecoveryRequired=true");
                    Assert.Equal(LinkLoadErrorKind.FutureVersion, store.LastLoadErrorKind);
                    Assert.Equal(mainSnap, ReadBytesOrNull(store.FilePath));
                    Assert.Equal(bakSnap, ReadBytesOrNull(store.BackupPath));
                }
            }
        }

        [Fact]
        public void ExternallyCreatedFutureVersionBackup_AfterV1LoadWithoutBackup_PrioritizesFutureVersion()
        {
            foreach (bool alsoModifyPrimaryToV1 in new[] { false, true })
            {
                foreach (string kind in new[] { "Save", "Upsert", "Delete", "RenameGroup", "MoveInGroup" })
                {
                    string dir = SubDir($"v1-nobak-v2bak-{alsoModifyPrimaryToV1}-{kind}");
                    WriteUtf8(Path.Combine(dir, "links.json"), @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""probe-id"", ""name"": ""初始"", ""url"": ""https://one.example"", ""group"": ""测试源组"", ""note"": """", ""sortOrder"": 0, ""createdAt"": """", ""updatedAt"": """" }
  ]
}");
                    var store = new LinkStore(dir);
                    Assert.Single(store.Load());
                    Assert.False(File.Exists(store.BackupPath));

                    if (alsoModifyPrimaryToV1)
                    {
                        WriteUtf8(store.FilePath, @"{
  ""version"": 1,
  ""items"": [
    { ""id"": ""ext-v1"", ""name"": ""外部v1"", ""url"": ""https://ext.example"", ""group"": ""其他"", ""note"": """", ""sortOrder"": 0, ""createdAt"": """", ""updatedAt"": """" }
  ]
}");
                    }

                    WriteUtf8(store.BackupPath, "{\"version\":2,\"items\":[]}");
                    byte[]? mainSnap = ReadBytesOrNull(store.FilePath);
                    byte[]? bakSnap = ReadBytesOrNull(store.BackupPath);

                    var probe = NewLink("新", "https://new.example", "测试源组", "", "probe-id");
                    Assert.ThrowsAny<InvalidOperationException>(() => InvokeWriteEntry(kind, store, probe));
                    Assert.True(store.RecoveryRequired, $"modifyPrimary={alsoModifyPrimaryToV1}/{kind} must set RecoveryRequired=true");
                    Assert.Equal(LinkLoadErrorKind.FutureVersion, store.LastLoadErrorKind);
                    Assert.Equal(mainSnap, ReadBytesOrNull(store.FilePath));
                    Assert.Equal(bakSnap, ReadBytesOrNull(store.BackupPath));
                }
            }
        }

        [Fact]
        public void UpsertDeleteMoveInGroup_RejectWhitespacePaddedIds_AndLeaveExistingUntouched()
        {
            string dir = SubDir("ws-id-reject");
            var store = new LinkStore(dir);
            store.Load();
            store.Upsert(NewLink("Alpha", "https://alpha.example", "G1", "", "a"));
            store.Upsert(NewLink("Beta", "https://beta.example", "G1", "", "b"));
            byte[] mainBefore = File.ReadAllBytes(store.FilePath);
            byte[] bakBefore = File.ReadAllBytes(store.BackupPath);

            foreach (string badId in new[] { " a ", "\ta", "a ", "   " })
            {
                Assert.Throws<ArgumentException>(() => store.Upsert(NewLink("Overwrite", "https://evil.example", "G1", "", badId)));
                Assert.Throws<ArgumentException>(() => store.Delete(badId));
                Assert.Throws<ArgumentException>(() => store.MoveInGroup(badId, 1));
                Assert.False(store.RecoveryRequired);
                Assert.Equal(mainBefore, File.ReadAllBytes(store.FilePath));
                Assert.Equal(bakBefore, File.ReadAllBytes(store.BackupPath));
            }

            // Blank/null ID in Upsert still generates a new ID per existing contract
            LinkItem addedEmpty = store.Upsert(NewLink("BlankId", "https://blank.example", "G1", "", ""));
            Assert.False(string.IsNullOrWhiteSpace(addedEmpty.Id));
            Assert.NotEqual("a", addedEmpty.Id);
            LinkItem addedNull = store.Upsert(NewLink("NullId", "https://null.example", "G1", "", null!));
            Assert.False(string.IsNullOrWhiteSpace(addedNull.Id));
            Assert.Equal(4, new LinkStore(dir).Load().Count);
        }

        private (LinkStore Store, byte[] PrimaryBefore, byte[] BackupBefore) CreateTwoSaveSeedStore(string name)
        {
            string dir = SubDir(name);
            var store = new LinkStore(dir);
            store.Load();
            store.Upsert(NewLink("One", "https://one.example", "G1", "", "1"));
            store.Upsert(NewLink("Two", "https://two.example", "G1", "", "2"));
            return (store, File.ReadAllBytes(store.FilePath), File.ReadAllBytes(store.BackupPath));
        }

        [Fact]
        public void KeepEvictedOldPrimary_NotClearedOnIoError_AfterPrimaryRollbackFailure()
        {
            (LinkStore store, byte[] priBefore, _) = CreateTwoSaveSeedStore("keep-evicted-line693");
            LinkStore.CommitState? captured = null;
            int evictedProbeCount = 0;

            store.TestCommitHook = (stage, commit) =>
            {
                captured = commit;
                if (stage == "before-backup-replace")
                {
                    WriteUtf8(store.BackupPath, "{\"version\":2,\"items\":[]}");
                }
                else if (stage == "before-primary-rollback")
                {
                    WriteUtf8(store.FilePath, "{\"version\":2,\"items\":[]}");
                }
            };
            store.TestPathPresenceProbe = (string path, out string error) =>
            {
                error = string.Empty;
                if (captured != null && string.Equals(path, captured.EvictedOldPrimary, StringComparison.OrdinalIgnoreCase))
                {
                    evictedProbeCount++;
                    if (evictedProbeCount == 1)
                    {
                        return LinkStore.DiskReadStatus.Ok;
                    }
                    error = "simulated probe IO failure";
                    return LinkStore.DiskReadStatus.IoError;
                }
                return File.Exists(path) ? LinkStore.DiskReadStatus.Ok : LinkStore.DiskReadStatus.Missing;
            };

            Assert.ThrowsAny<InvalidOperationException>(() =>
                store.Upsert(NewLink("Three", "https://three.example", "G1", "", "3")));

            Assert.NotNull(captured);
            Assert.True(evictedProbeCount >= 2);
            Assert.True(captured!.KeepEvictedOldPrimary);
            Assert.True(File.Exists(captured.EvictedOldPrimary));
            Assert.Equal(priBefore, File.ReadAllBytes(captured.EvictedOldPrimary));
        }

        [Fact]
        public void KeepEvictedOldPrimary_NotClearedOnIoError_InFallbackBranch()
        {
            (LinkStore store, byte[] priBefore, _) = CreateTwoSaveSeedStore("keep-evicted-line706");
            LinkStore.CommitState? captured = null;
            int evictedProbeCount = 0;

            store.TestCommitHook = (stage, commit) =>
            {
                captured = commit;
                if (stage == "before-backup-replace")
                {
                    WriteUtf8(store.BackupPath, "{\"version\":2,\"items\":[]}");
                }
            };
            store.TestPathPresenceProbe = (string path, out string error) =>
            {
                error = string.Empty;
                if (captured != null && string.Equals(path, captured.EvictedOldPrimary, StringComparison.OrdinalIgnoreCase))
                {
                    evictedProbeCount++;
                    error = "simulated probe IO failure";
                    return LinkStore.DiskReadStatus.IoError;
                }
                return File.Exists(path) ? LinkStore.DiskReadStatus.Ok : LinkStore.DiskReadStatus.Missing;
            };

            Assert.ThrowsAny<InvalidOperationException>(() =>
                store.Upsert(NewLink("Three", "https://three.example", "G1", "", "3")));

            Assert.NotNull(captured);
            Assert.True(evictedProbeCount >= 2);
            Assert.True(captured!.KeepEvictedOldPrimary);
            Assert.True(File.Exists(captured.EvictedOldPrimary));
            Assert.Equal(priBefore, File.ReadAllBytes(captured.EvictedOldPrimary));
            Assert.Contains("无法确认", store.LastLoadError);
        }

        [Fact]
        public void KeepEvictedOldPrimary_NotClearedOnIoError_InRestoreStagingBak()
        {
            (LinkStore store, byte[] priBefore, _) = CreateTwoSaveSeedStore("keep-evicted-line1025");
            LinkStore.CommitState? captured = null;
            FileStream? evictedLock = null;
            int evictedProbeCount = 0;

            try
            {
                store.TestCommitHook = (stage, commit) =>
                {
                    captured = commit;
                    if (stage == "before-backup-replace")
                    {
                        WriteUtf8(store.BackupPath, "{\"version\":2,\"items\":[]}");
                    }
                    else if (stage == "after-restore-replace")
                    {
                        evictedLock = new FileStream(commit.EvictedOldPrimary, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    }
                };
                store.TestPathPresenceProbe = (string path, out string error) =>
                {
                    error = string.Empty;
                    if (captured != null && string.Equals(path, captured.EvictedOldPrimary, StringComparison.OrdinalIgnoreCase))
                    {
                        evictedProbeCount++;
                        error = "simulated probe IO failure";
                        return LinkStore.DiskReadStatus.IoError;
                    }
                    return File.Exists(path) ? LinkStore.DiskReadStatus.Ok : LinkStore.DiskReadStatus.Missing;
                };

                Assert.ThrowsAny<InvalidOperationException>(() =>
                    store.Upsert(NewLink("Three", "https://three.example", "G1", "", "3")));
            }
            finally
            {
                evictedLock?.Dispose();
            }

            Assert.NotNull(captured);
            Assert.True(evictedProbeCount >= 1);
            Assert.True(captured!.KeepEvictedOldPrimary);
            Assert.True(File.Exists(captured.EvictedOldPrimary));
            Assert.Equal(priBefore, File.ReadAllBytes(captured.EvictedOldPrimary));
        }

        [Fact]
        public void KeepStagingBak_NotClearedOnIoError_AfterBackupRestoreRefused()
        {
            (LinkStore store, _, _) = CreateTwoSaveSeedStore("keep-staging-bak-line648");
            LinkStore.CommitState? captured = null;
            bool inPostRestore = false;

            store.TestCommitHook = (stage, commit) =>
            {
                captured = commit;
                if (stage == "before-backup-replace")
                {
                    WriteUtf8(store.BackupPath, "{\"version\":1,\"items\":[{\"id\":\"alt\",\"name\":\"Alt\",\"url\":\"https://alt.example\"}]}");
                }
                else if (stage == "before-restore-staging-bak")
                {
                    WriteUtf8(store.BackupPath, "{\"version\":2,\"items\":[]}");
                    inPostRestore = true;
                }
            };
            store.TestPathPresenceProbe = (string path, out string error) =>
            {
                error = string.Empty;
                if (inPostRestore && captured != null && string.Equals(path, captured.StagingBak, StringComparison.OrdinalIgnoreCase))
                {
                    error = "simulated stagingBak probe IO failure";
                    return LinkStore.DiskReadStatus.IoError;
                }
                return File.Exists(path) ? LinkStore.DiskReadStatus.Ok : LinkStore.DiskReadStatus.Missing;
            };

            Assert.ThrowsAny<InvalidOperationException>(() =>
                store.Upsert(NewLink("Three", "https://three.example", "G1", "", "3")));

            Assert.NotNull(captured);
            Assert.True(captured!.KeepStagingBak);
            Assert.True(File.Exists(captured.StagingBak));
        }
    }
}
