using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Workbench.Core.Contracts;
using Workbench.Core.Infrastructure;

namespace Workbench.Core.Shell
{
    public sealed class PreferencesStore : IPreferencesStore
    {
        private const string ThemeKey = "theme";
        private const string SidebarCollapsedKey = "sidebarCollapsed";

        private static readonly UTF8Encoding StrictUtf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonWriterOptions WriterOptions = new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private sealed class ExistingPreferencesData
        {
            public UserPreferences Preferences { get; } = new UserPreferences();
            public List<KeyValuePair<string, JsonElement>> UnknownProperties { get; } = new List<KeyValuePair<string, JsonElement>>();
        }

        public string FilePath { get; }

        public PreferencesStore(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                throw new ArgumentException("状态目录不能为空。", nameof(stateDir));
            }

            FilePath = Path.Combine(Path.GetFullPath(stateDir), "wpf-theme.json");
        }

        public UserPreferences Load()
        {
            ExistingPreferencesData? existing = TryReadExistingData();
            return existing != null ? existing.Preferences : new UserPreferences();
        }

        public void Save(UserPreferences preferences)
        {
            if (preferences == null)
            {
                throw new ArgumentNullException(nameof(preferences));
            }

            ExistingPreferencesData? existing = TryReadExistingData();

            string themeName = preferences.Theme == WorkbenchTheme.Dark
                ? nameof(WorkbenchTheme.Dark)
                : nameof(WorkbenchTheme.Light);

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                writer.WriteStartObject();
                writer.WriteString(ThemeKey, themeName);
                writer.WriteBoolean(SidebarCollapsedKey, preferences.SidebarCollapsed);

                if (existing != null)
                {
                    foreach (KeyValuePair<string, JsonElement> kvp in existing.UnknownProperties)
                    {
                        writer.WritePropertyName(kvp.Key);
                        kvp.Value.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }

            string json = Utf8NoBom.GetString(buffer.ToArray());
            AtomicJsonWriter.WriteAtomic(FilePath, json);
        }

        private ExistingPreferencesData? TryReadExistingData()
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(FilePath);
                string text = StrictUtf8NoBom.GetString(bytes);
                if (text.Length > 0 && text[0] == '\uFEFF')
                {
                    text = text.Substring(1);
                }

                using JsonDocument doc = JsonDocument.Parse(text);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                if (!ValidateJsonElement(root))
                {
                    return null;
                }

                var data = new ExistingPreferencesData();
                bool seenTheme = false;
                bool seenSidebar = false;

                foreach (JsonProperty prop in root.EnumerateObject())
                {
                    if (string.Equals(prop.Name, ThemeKey, StringComparison.OrdinalIgnoreCase))
                    {
                        if (seenTheme)
                        {
                            return null;
                        }
                        seenTheme = true;

                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            string? themeText = prop.Value.GetString();
                            if (string.Equals(themeText, nameof(WorkbenchTheme.Dark), StringComparison.OrdinalIgnoreCase))
                            {
                                data.Preferences.Theme = WorkbenchTheme.Dark;
                            }
                            else if (string.Equals(themeText, nameof(WorkbenchTheme.Light), StringComparison.OrdinalIgnoreCase))
                            {
                                data.Preferences.Theme = WorkbenchTheme.Light;
                            }
                        }
                    }
                    else if (string.Equals(prop.Name, SidebarCollapsedKey, StringComparison.OrdinalIgnoreCase))
                    {
                        if (seenSidebar)
                        {
                            return null;
                        }
                        seenSidebar = true;

                        if (prop.Value.ValueKind == JsonValueKind.True || prop.Value.ValueKind == JsonValueKind.False)
                        {
                            data.Preferences.SidebarCollapsed = prop.Value.GetBoolean();
                        }
                    }
                    else
                    {
                        data.UnknownProperties.Add(new KeyValuePair<string, JsonElement>(prop.Name, prop.Value.Clone()));
                    }
                }

                return data;
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is JsonException ||
                ex is ArgumentException ||
                ex is FormatException ||
                ex is InvalidOperationException ||
                ex is DecoderFallbackException)
            {
                return null;
            }
        }

        private static bool ValidateJsonElement(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    var keys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (JsonProperty prop in element.EnumerateObject())
                    {
                        if (HasUnpairedSurrogate(prop.Name) || !keys.Add(prop.Name))
                        {
                            return false;
                        }
                        if (!ValidateJsonElement(prop.Value))
                        {
                            return false;
                        }
                    }
                    return true;

                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        if (!ValidateJsonElement(item))
                        {
                            return false;
                        }
                    }
                    return true;

                case JsonValueKind.String:
                    return !HasUnpairedSurrogate(element.GetString());

                default:
                    return true;
            }
        }

        private static bool HasUnpairedSurrogate(string? s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return false;
            }

            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                    {
                        return true;
                    }
                    i++;
                }
                else if (char.IsLowSurrogate(c))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
