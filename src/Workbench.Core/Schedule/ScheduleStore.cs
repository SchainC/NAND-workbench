using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Workbench.Core.Shell;

namespace Workbench.Core.Schedule
{
    public sealed class ScheduleStore
    {
        private const int MaxFileBytes = 4 * 1024 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            AllowDuplicateProperties = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new ScheduleDateConverter() }
        };

        private readonly string directory;

        public ScheduleStore(string stateDir)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(stateDir);
            directory = Path.Combine(Path.GetFullPath(stateDir), "schedules");
        }

        public string Draft => Path.Combine(directory, "current.json");

        public SchedulePlan Read(string path)
        {
            ReparsePointGuard.ValidatePath(directory);
            string target = Path.GetFullPath(path);
            ReparsePointGuard.ValidatePath(target);
            using var input = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > MaxFileBytes)
                throw new InvalidDataException("排期文件过大。");

            var plan = JsonSerializer.Deserialize<SchedulePlan>(input, JsonOptions)
                ?? throw new InvalidDataException("排期文件内容为空。");
            ScheduleDocument.Validate(plan);
            return plan;
        }

        public IEnumerable<string> Files(bool templates)
        {
            ReparsePointGuard.ValidatePath(directory);
            if (!Directory.Exists(directory))
                return Array.Empty<string>();

            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
            var files = new DirectoryInfo(directory).GetFiles((templates ? "template-" : "plan-") + "*.json", options);
            foreach (FileInfo file in files)
                ReparsePointGuard.ValidatePath(file.FullName);

            return files.OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.FullName, StringComparer.Ordinal)
                .Select(file => file.FullName)
                .ToArray();
        }

        public bool ContentEquals(SchedulePlan plan, string? path)
        {
            return !string.IsNullOrEmpty(path) &&
                MatchesFile(JsonSerializer.SerializeToUtf8Bytes(plan, JsonOptions), path);
        }

        public string? FindIdentical(SchedulePlan plan, bool template)
        {
            byte[] expected = JsonSerializer.SerializeToUtf8Bytes(plan, JsonOptions);
            return Files(template).FirstOrDefault(path => MatchesFile(expected, path));
        }

        private bool MatchesFile(byte[] expected, string path)
        {
            // Normalize through the same serializer so legacy key ordering and escaping compare correctly.
            try
            {
                var saved = Read(path);
                return expected.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(saved, JsonOptions));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or ArgumentException or InvalidOperationException)
            {
                return false;
            }
        }

        public string SaveCopy(SchedulePlan plan, bool template)
        {
            string name = (template ? "template-" : "plan-")
                + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".json";
            string path = Path.Combine(directory, name);
            SaveTo(plan, path);
            return path;
        }

        public void SaveTo(SchedulePlan plan, string path)
        {
            ScheduleDocument.Validate(plan);
            ReparsePointGuard.ValidatePath(directory);
            string target = Path.GetFullPath(path);
            ReparsePointGuard.ValidatePath(target);
            byte[] bytes = SerializeWithinLimit(plan);
            Directory.CreateDirectory(directory);
            ScheduleFileWriter.WriteAtomically(target, stream => stream.Write(bytes, 0, bytes.Length), target + ".bak");
        }

        private static byte[] SerializeWithinLimit(SchedulePlan plan)
        {
            using var output = new ScheduleJsonBuffer();
            JsonSerializer.Serialize(output, plan, JsonOptions);
            return output.ToArray();
        }

        public void SaveDraft(SchedulePlan plan) => SaveTo(plan, Draft);

        public void Delete(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            string fullPath = Path.GetFullPath(path);
            string name = Path.GetFileName(fullPath);
            if (!string.Equals(Path.GetDirectoryName(fullPath), directory, StringComparison.OrdinalIgnoreCase) ||
                name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new ArgumentException("只能删除排期目录中的文件。", nameof(path));
            }

            string target = Path.Combine(directory, name);
            string backup = target + ".bak";
            ReparsePointGuard.ValidatePath(directory);
            ReparsePointGuard.ValidatePath(target);
            ReparsePointGuard.ValidatePath(backup);
            if (File.Exists(backup))
                File.Delete(backup);
            if (File.Exists(target))
                File.Delete(target);
        }

        private sealed class ScheduleJsonBuffer : MemoryStream
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
                long end = Position + count;
                if (end > MaxFileBytes)
                    throw new InvalidDataException("排期文件过大。");

                // Keep MemoryStream's doubling strategy within the file limit.
                if (end > Capacity && Capacity > MaxFileBytes / 2)
                    Capacity = MaxFileBytes;

                base.Write(buffer, offset, count);
            }
        }

        private sealed class ScheduleDateConverter : JsonConverter<DateTime>
        {
            private const string Format = "yyyy-MM-dd";

            public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                // Use the date in the JSON string even when a timestamp carries a UTC offset.
                if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTime(out _) &&
                    reader.GetString() is { Length: >= 10 } text &&
                    DateTime.TryParseExact(text.AsSpan(0, 10), Format, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out DateTime date))
                {
                    return date;
                }

                throw new JsonException("排期日期必须为 yyyy-MM-dd 或 ISO 日期时间。");
            }

            public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
            {
                writer.WriteStringValue(value.ToString(Format, CultureInfo.InvariantCulture));
            }
        }
    }
}
