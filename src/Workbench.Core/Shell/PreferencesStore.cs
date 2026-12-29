using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Workbench.Core.Contracts;
using Workbench.Core.Infrastructure;

namespace Workbench.Core.Shell
{
    public sealed class PreferencesStore : IPreferencesStore
    {
        private const string ThemeKey = "theme";
        private const string SidebarCollapsedKey = "sidebarCollapsed";

        private static readonly UTF8Encoding StrictUtf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly JsonSerializerOptions SerializerOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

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
            var prefs = new UserPreferences();
            JsonObject? root = TryReadExistingObject();
            if (root == null)
            {
                return prefs;
            }

            if (TryGetPropertyIgnoreCase(root, ThemeKey, out JsonNode? themeNode) &&
                themeNode is JsonValue themeVal &&
                themeVal.TryGetValue(out string? themeText))
            {
                if (string.Equals(themeText, nameof(WorkbenchTheme.Dark), StringComparison.OrdinalIgnoreCase))
                {
                    prefs.Theme = WorkbenchTheme.Dark;
                }
                else if (string.Equals(themeText, nameof(WorkbenchTheme.Light), StringComparison.OrdinalIgnoreCase))
                {
                    prefs.Theme = WorkbenchTheme.Light;
                }
            }

            if (TryGetPropertyIgnoreCase(root, SidebarCollapsedKey, out JsonNode? sidebarNode) &&
                sidebarNode is JsonValue sidebarVal &&
                sidebarVal.TryGetValue(out bool collapsed))
            {
                prefs.SidebarCollapsed = collapsed;
            }

            return prefs;
        }

        public void Save(UserPreferences preferences)
        {
            if (preferences == null)
            {
                throw new ArgumentNullException(nameof(preferences));
            }

            JsonObject root = TryReadExistingObject() ?? new JsonObject();

            var keysToRemove = new List<string>();
            foreach (KeyValuePair<string, JsonNode?> kvp in root)
            {
                if (string.Equals(kvp.Key, ThemeKey, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kvp.Key, SidebarCollapsedKey, StringComparison.OrdinalIgnoreCase))
                {
                    keysToRemove.Add(kvp.Key);
                }
            }

            foreach (string key in keysToRemove)
            {
                root.Remove(key);
            }

            string themeName = preferences.Theme == WorkbenchTheme.Dark
                ? nameof(WorkbenchTheme.Dark)
                : nameof(WorkbenchTheme.Light);

            var ordered = new JsonObject
            {
                [ThemeKey] = themeName,
                [SidebarCollapsedKey] = preferences.SidebarCollapsed
            };

            foreach (KeyValuePair<string, JsonNode?> kvp in root)
            {
                ordered[kvp.Key] = kvp.Value?.DeepClone();
            }

            string json = ordered.ToJsonString(SerializerOptions);
            AtomicJsonWriter.WriteAtomic(FilePath, json);
        }

        private JsonObject? TryReadExistingObject()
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

                JsonNode? node = JsonNode.Parse(text);
                return node as JsonObject;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is DecoderFallbackException)
            {
                return null;
            }
        }

        private static bool TryGetPropertyIgnoreCase(JsonObject obj, string name, out JsonNode? value)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }

            value = null;
            return false;
        }
    }
}
