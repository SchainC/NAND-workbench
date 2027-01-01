using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.Json;
using Workbench.Core.Schedule;
using Xunit;

namespace Workbench.Tests.Core.M6
{
    [Trait("Category", "Core")]
    public sealed class ScheduleStoreTests : IDisposable
    {
        private readonly ScheduleTestDirectory temp = new();
        private readonly ScheduleStore store;

        public ScheduleStoreTests()
        {
            store = new ScheduleStore(temp.Root);
        }

        public void Dispose() => temp.Dispose();

        [Fact]
        public void ReadsLegacyJsonAndProducesJsonReadableByTheLegacySerializer()
        {
            SchedulePlan plan = SamplePlan();
            string directory = Directory.CreateDirectory(temp.PathFor("schedules")).FullName;
            string legacyPath = Path.Combine(directory, "plan-legacy.json");
            WriteLegacy(plan, legacyPath);

            SchedulePlan read = store.Read(legacyPath);

            AssertPlan(read, plan);
            Assert.True(store.ContentEquals(plan, legacyPath));
            Assert.Equal(legacyPath, store.FindIdentical(plan, template: false));
            store.SaveDraft(read);
            byte[] bytes = File.ReadAllBytes(store.Draft);
            Assert.False(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            _ = ScheduleTestDirectory.Utf8NoBom.GetString(bytes);
            using var json = JsonDocument.Parse(bytes);
            Assert.Equal("2026-01-09", json.RootElement.GetProperty("Start").GetString());
            Assert.Equal("2026-01-12", json.RootElement.GetProperty("DaysOff")[0].GetString());
            Assert.Equal("2026-01-10", json.RootElement.GetProperty("WorkDays")[0].GetString());
            JsonElement row = json.RootElement.GetProperty("Rows")[0];
            Assert.Equal("2026-01-10", row.GetProperty("FixedDate").GetString());
            Assert.Equal(3, row.GetProperty("StartMode").GetInt32());
            Assert.Equal(2, row.GetProperty("Calendar").GetInt32());
            using var output = File.OpenRead(store.Draft);
            AssertPlan(Assert.IsType<SchedulePlan>(LegacySerializer().ReadObject(output)), plan);
        }

        [Fact]
        public void SaveToAndSaveDraft_KeepLongLegacyChineseIdsReadableByBothSerializers()
        {
            const int limit = 4 * 1024 * 1024;
            SchedulePlan legacyPlan = SamplePlan();
            legacyPlan.Rows[0].Id = new string('测', 750_000);
            string directory = Directory.CreateDirectory(temp.PathFor("schedules")).FullName;
            string legacyPath = Path.Combine(directory, "plan-legacy-long.json");
            WriteLegacy(legacyPlan, legacyPath);
            Assert.True(new FileInfo(legacyPath).Length < limit);

            SchedulePlan read = store.Read(legacyPath);
            AssertPlan(read, legacyPlan);
            Assert.True(store.ContentEquals(legacyPlan, legacyPath));
            Assert.Equal(legacyPath, store.FindIdentical(legacyPlan, template: false));

            string resavedPath = Path.Combine(directory, "plan-resaved-long.json");
            store.SaveTo(read, resavedPath);
            store.SaveDraft(read);

            foreach (string path in new[] { resavedPath, store.Draft })
            {
                Assert.True(new FileInfo(path).Length <= limit);
                AssertPlan(store.Read(path), legacyPlan);
                using var output = File.OpenRead(path);
                AssertPlan(Assert.IsType<SchedulePlan>(LegacySerializer().ReadObject(output)), legacyPlan);
            }
        }

        [Fact]
        public void ReadsIsoTimestampsWithoutShiftingTheirWrittenCalendarDates()
        {
            string path = temp.PathFor("iso.json");
            string json = """
                {"Name":"ISO","Start":"2026-01-09T23:45:00-11:00","SkipWeekends":true,
                 "DaysOff":["2026-01-12T00:15:00+14:00"],"WorkDays":["2026-01-10T23:00:00Z"],
                 "Rows":[{"Id":"iso-row","Name":"ISO row","StartMode":3,"Calendar":2,"Days":2,
                          "FixedDate":"2026-01-10T01:00:00+14:00","Color":"#4185DD","Note":null,"Locked":true}]}
                """;
            File.WriteAllText(path, json, ScheduleTestDirectory.Utf8NoBom);

            SchedulePlan plan = store.Read(path);
            Assert.Equal(new DateTime(2026, 1, 9), plan.Start);
            Assert.Equal(DateTimeKind.Unspecified, plan.Start.Kind);
            Assert.Equal(new DateTime(2026, 1, 12), Assert.Single(plan.DaysOff));
            Assert.Equal(new DateTime(2026, 1, 10), Assert.Single(plan.WorkDays));
            Assert.Equal(new DateTime(2026, 1, 10), Assert.Single(plan.Rows).FixedDate);
            Assert.Null(plan.Rows[0].Note);
            Assert.True(store.ContentEquals(plan, path));
        }

        [Fact]
        public void SaveCopyAndFindIdentical_KeepPlansAndTemplatesSeparateAndReturnNewestMatches()
        {
            SchedulePlan plan = SamplePlan();
            Assert.Empty(store.Files(false));
            Assert.Null(store.FindIdentical(plan, true));
            Assert.False(store.ContentEquals(plan, null));
            Assert.False(store.ContentEquals(plan, store.Draft));

            string first = store.SaveCopy(plan, template: false);
            string second = store.SaveCopy(plan, template: false);
            string template = store.SaveCopy(plan, template: true);
            File.SetLastWriteTimeUtc(first, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(second, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
            Assert.StartsWith("plan-", Path.GetFileName(first));
            Assert.StartsWith("template-", Path.GetFileName(template));
            Assert.EndsWith(".json", first);
            Assert.EndsWith(".json", template);
            Assert.Equal(new[] { second, first }, store.Files(false));
            Assert.Equal(template, Assert.Single(store.Files(true)));
            Assert.Equal(second, store.FindIdentical(plan.Clone(), false));
            Assert.Equal(template, store.FindIdentical(plan.Clone(), true));

            SchedulePlan renamed = plan.Clone();
            renamed.Rows[0].Note = "changed";
            Assert.False(store.ContentEquals(renamed, first));
            Assert.Null(store.FindIdentical(renamed, false));
            File.WriteAllText(second, "corrupt", ScheduleTestDirectory.Utf8NoBom);
            Assert.False(store.ContentEquals(plan, second));
            Assert.Equal(first, store.FindIdentical(plan, false));
        }

        [Fact]
        public void SaveDraftAndSaveTo_ValidateAndRotateThePreviousGoodFileIntoBackup()
        {
            SchedulePlan plan = SamplePlan();
            store.SaveDraft(plan);
            Assert.Equal(temp.PathFor(Path.Combine("schedules", "current.json")), store.Draft);
            Assert.False(File.Exists(store.Draft + ".bak"));
            AssertPlan(store.Read(store.Draft), plan);

            SchedulePlan next = plan.Clone();
            next.Name = "修改后";
            store.SaveDraft(next);
            AssertPlan(store.Read(store.Draft + ".bak"), plan);
            AssertPlan(store.Read(store.Draft), next);

            SchedulePlan last = plan.Clone();
            last.Name = "第三次";
            store.SaveTo(last, store.Draft);
            AssertPlan(store.Read(store.Draft + ".bak"), next);
            AssertPlan(store.Read(store.Draft), last);

            SchedulePlan invalid = last.Clone();
            invalid.Rows[0].Color = "invalid";
            Assert.Throws<InvalidDataException>(() => store.SaveDraft(invalid));
            Assert.Throws<InvalidDataException>(() => store.SaveCopy(invalid, false));
            Assert.Empty(store.Files(false));
            AssertPlan(store.Read(store.Draft), last);
            AssertPlan(store.Read(store.Draft + ".bak"), next);

            using (var locked = new FileStream(store.Draft, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<IOException>(() => store.SaveDraft(plan));
            AssertPlan(store.Read(store.Draft), last);
            AssertPlan(store.Read(store.Draft + ".bak"), next);
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(store.Draft)!, "*.tmp"));
        }

        [Fact]
        public void Save_RejectsFourMiBPlusOneBeforeWritingAndPreservesDraftAndBackup()
        {
            const int limit = 4 * 1024 * 1024;
            SchedulePlan v1 = SamplePlan();
            SchedulePlan v2 = v1.Clone();
            v2.Name = "第二版";
            v2.Rows[0].Id = "row-v2";
            store.SaveDraft(v1);
            store.SaveDraft(v2);
            string backup = store.Draft + ".bak";
            byte[] v2Bytes = File.ReadAllBytes(store.Draft);
            byte[] v1Bytes = File.ReadAllBytes(backup);

            SchedulePlan atLimit = v2.Clone();
            // Replacing an ASCII ID changes the UTF-8 file size by one byte per added character.
            atLimit.Rows[0].Id = new string('x', limit - v2Bytes.Length + v2.Rows[0].Id.Length);
            string boundaryPath = temp.PathFor("at-limit.json");
            store.SaveTo(atLimit, boundaryPath);
            Assert.Equal(limit, new FileInfo(boundaryPath).Length);
            AssertPlan(store.Read(boundaryPath), atLimit);

            SchedulePlan oversized = atLimit.Clone();
            oversized.Rows[0].Id += "x";
            string newPath = temp.PathFor(Path.Combine("schedules", "plan-oversized.json"));
            Assert.Contains("过大", Assert.Throws<InvalidDataException>(() => store.SaveDraft(oversized)).Message);
            Assert.Contains("过大", Assert.Throws<InvalidDataException>(() => store.SaveDraft(oversized)).Message);
            Assert.Contains("过大", Assert.Throws<InvalidDataException>(() => store.SaveCopy(oversized, false)).Message);
            Assert.Contains("过大", Assert.Throws<InvalidDataException>(() => store.SaveTo(oversized, newPath)).Message);

            Assert.Equal(v2Bytes, File.ReadAllBytes(store.Draft));
            Assert.Equal(v1Bytes, File.ReadAllBytes(backup));
            AssertPlan(store.Read(store.Draft), v2);
            AssertPlan(store.Read(backup), v1);
            Assert.False(File.Exists(newPath));
            Assert.Empty(store.Files(false));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(store.Draft)!, "*.tmp"));

            var freshStore = new ScheduleStore(temp.PathFor("fresh-state"));
            Assert.Contains("过大", Assert.Throws<InvalidDataException>(() => freshStore.SaveDraft(oversized)).Message);
            Assert.False(Directory.Exists(Path.GetDirectoryName(freshStore.Draft)));
        }

        [Fact]
        public void Read_AcceptsExactlyFourMiBAndRejectsLargerFiles()
        {
            const int limit = 4 * 1024 * 1024;
            SchedulePlan plan = SamplePlan();
            store.SaveDraft(plan);
            byte[] bytes = File.ReadAllBytes(store.Draft);
            using (var output = new FileStream(store.Draft, FileMode.Append, FileAccess.Write))
            {
                byte[] padding = new byte[limit - bytes.Length];
                Array.Fill(padding, (byte)' ');
                output.Write(padding);
            }
            AssertPlan(store.Read(store.Draft), plan);

            using (var output = new FileStream(store.Draft, FileMode.Append, FileAccess.Write))
                output.WriteByte((byte)' ');
            Assert.Contains("过大", Assert.Throws<InvalidDataException>(() => store.Read(store.Draft)).Message);
            Assert.False(store.ContentEquals(plan, store.Draft));
        }

        [Theory]
        [InlineData("{")]
        [InlineData("{}")]
        [InlineData("[]")]
        [InlineData("""{"Name":"x","Start":"09/01/2026","DaysOff":[],"WorkDays":[],"Rows":[]}""")]
        [InlineData("""{"Name":"x","Name":"y","Start":"2026-01-09","DaysOff":[],"WorkDays":[],"Rows":[]}""")]
        public void Read_RejectsCorruptJson(string json)
        {
            string path = temp.PathFor("corrupt.json");
            File.WriteAllText(path, json, ScheduleTestDirectory.Utf8NoBom);
            Assert.Throws<JsonException>(() => store.Read(path));
        }

        [Fact]
        public void Read_ValidatesSemanticallyInvalidLegacyPlans()
        {
            SchedulePlan plan = SamplePlan();
            plan.Rows[0].Color = "invalid";
            string path = temp.PathFor("legacy-invalid.json");
            WriteLegacy(plan, path);

            Assert.Throws<InvalidDataException>(() => store.Read(path));
            Assert.False(store.ContentEquals(plan, path));
        }

        [Fact]
        public void Delete_ConfinesRemovalToScheduleFilesAndTheirBackups()
        {
            SchedulePlan plan = SamplePlan();
            string outside = temp.PathFor("outside.json");
            string outsideBackup = outside + ".bak";
            File.WriteAllText(outside, "outside", ScheduleTestDirectory.Utf8NoBom);
            File.WriteAllText(outsideBackup, "outside backup", ScheduleTestDirectory.Utf8NoBom);
            string neighbor = Path.Combine(Directory.CreateDirectory(temp.PathFor("schedules-extra")).FullName, "plan-other.json");
            File.WriteAllText(neighbor, "neighbor", ScheduleTestDirectory.Utf8NoBom);

            string inside = store.SaveCopy(plan, false);
            store.SaveTo(plan, inside);

            Assert.Throws<ArgumentException>(() => store.Delete(outside));
            Assert.Throws<ArgumentException>(() => store.Delete(neighbor));
            Assert.Throws<ArgumentException>(() => store.Delete(temp.PathFor(Path.Combine("schedules", "..", "outside.json"))));
            Assert.Equal("outside", File.ReadAllText(outside, ScheduleTestDirectory.Utf8NoBom));
            Assert.Equal("outside backup", File.ReadAllText(outsideBackup, ScheduleTestDirectory.Utf8NoBom));
            Assert.True(File.Exists(neighbor));

            store.Delete(inside);
            Assert.False(File.Exists(inside));
            Assert.False(File.Exists(inside + ".bak"));
            store.Delete(inside);
            store.Delete(null);
        }

        [Fact]
        public void Store_RejectsSchedulesDirectoryJunctionAndReparseAncestor()
        {
            string external = Directory.CreateDirectory(temp.PathFor("external")).FullName;
            string externalDraft = Path.Combine(external, "current.json");
            SchedulePlan plan = SamplePlan();
            WriteLegacy(plan, externalDraft);
            string schedules = temp.PathFor("schedules");
            temp.CreateJunction(schedules, external);

            AssertReparse(schedules, () => store.Read(store.Draft));
            AssertReparse(schedules, () => store.SaveDraft(plan));
            AssertReparse(schedules, () => store.Delete(store.Draft));
            AssertReparse(schedules, () => store.Files(false));
            Assert.False(store.ContentEquals(plan, store.Draft));

            var linkedState = new ScheduleStore(schedules);
            AssertReparse(schedules, () => linkedState.SaveDraft(plan));
            Assert.Equal(externalDraft, Assert.Single(Directory.EnumerateFileSystemEntries(external)));
        }

        [Fact]
        public void Store_SkipsLinkedListEntriesAndRejectsLinkedTargetsAndBackups()
        {
            SchedulePlan plan = SamplePlan();
            store.SaveDraft(plan);
            string schedules = Path.GetDirectoryName(store.Draft)!;
            string external = Directory.CreateDirectory(temp.PathFor("external")).FullName;
            string linked = Path.Combine(schedules, "plan-junction.json");
            string backup = store.Draft + ".bak";
            temp.CreateJunction(linked, external);
            temp.CreateJunction(backup, external);
            string regular = store.SaveCopy(plan, false);

            Assert.Equal(regular, Assert.Single(store.Files(false)));
            AssertReparse(linked, () => store.Read(linked));
            AssertReparse(linked, () => store.SaveTo(plan, linked));
            AssertReparse(linked, () => store.Delete(linked));
            AssertReparse(backup, () => store.Read(backup));
            AssertReparse(backup, () => store.SaveDraft(plan));
            AssertReparse(backup, () => store.Delete(store.Draft));
            Assert.True(Directory.Exists(linked));
            Assert.Empty(Directory.EnumerateFileSystemEntries(external));
            AssertPlan(store.Read(store.Draft), plan);
        }

        private static void AssertReparse(string path, Action action)
        {
            Assert.Contains(path, Assert.Throws<IOException>(action).Message);
        }

        private static SchedulePlan SamplePlan()
        {
            var plan = new SchedulePlan { Name = "排期 / Café <一>", Start = new DateTime(2026, 1, 9) };
            plan.DaysOff.Add(new DateTime(2026, 1, 12));
            plan.WorkDays.Add(new DateTime(2026, 1, 10));
            plan.Rows.Add(new ScheduleRow
            {
                Id = "固定-1",
                Name = "测试项目",
                StartMode = StartMode.Fixed,
                FixedDate = new DateTime(2026, 1, 10),
                Calendar = CalendarMode.Weekdays,
                Color = "#d45533",
                Note = "首行\r\n第二行",
                Days = 2,
                Locked = true
            });
            return plan;
        }

        private static DataContractJsonSerializer LegacySerializer() => new(typeof(SchedulePlan),
            new DataContractJsonSerializerSettings
            {
                DateTimeFormat = new DateTimeFormat("yyyy-MM-dd", CultureInfo.InvariantCulture),
                MaxItemsInObjectGraph = 30000
            });

        private static void WriteLegacy(SchedulePlan plan, string path)
        {
            using var stream = File.Create(path);
            LegacySerializer().WriteObject(stream, plan);
        }

        private static void AssertPlan(SchedulePlan actual, SchedulePlan expected)
        {
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.Start, actual.Start);
            Assert.Equal(expected.SkipWeekends, actual.SkipWeekends);
            Assert.Equal(expected.DaysOff, actual.DaysOff);
            Assert.Equal(expected.WorkDays, actual.WorkDays);
            ScheduleRow left = Assert.Single(expected.Rows);
            ScheduleRow right = Assert.Single(actual.Rows);
            Assert.Equal((left.Id, left.Name, left.StartMode, left.FixedDate, left.Days, left.Calendar, left.Color, left.Note, left.Locked),
                (right.Id, right.Name, right.StartMode, right.FixedDate, right.Days, right.Calendar, right.Color, right.Note, right.Locked));
        }
    }
}
