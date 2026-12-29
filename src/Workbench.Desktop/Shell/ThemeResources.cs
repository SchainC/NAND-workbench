using System;
using System.Collections.Generic;
using System.Windows;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Shell
{
    public static class ThemeResources
    {
        public const int ControlsSlotIndex = 0;
        public const int ThemeSlotIndex = 1;

        private const string ControlsSource = "pack://application:,,,/Workbench.Desktop;component/Resources/Controls.xaml";
        private const string LightThemeSource = "pack://application:,,,/Workbench.Desktop;component/Resources/Theme.Light.xaml";
        private const string DarkThemeSource = "pack://application:,,,/Workbench.Desktop;component/Resources/Theme.Dark.xaml";

        private static readonly object Sync = new object();
        private static readonly List<WeakReference<ResourceDictionary>> Tracked = new List<WeakReference<ResourceDictionary>>();
        private static ResourceDictionary? _controlsDictionary;

        public static WorkbenchTheme CurrentTheme { get; private set; } = WorkbenchTheme.Light;

        public static void Attach(FrameworkElement element)
        {
            if (element == null)
            {
                throw new ArgumentNullException(nameof(element));
            }

            ResourceDictionary resources = element.Resources;
            if (resources == null)
            {
                resources = new ResourceDictionary();
                element.Resources = resources;
            }

            EnsureLayout(resources, CurrentTheme, forceThemeReplace: false);
            Track(resources);
        }

        public static void SwapThemeSlot(ResourceDictionary resources, WorkbenchTheme theme)
        {
            if (resources == null)
            {
                throw new ArgumentNullException(nameof(resources));
            }

            CurrentTheme = theme;
            EnsureLayout(resources, theme, forceThemeReplace: true);
            Track(resources);
        }

        public static void ApplyGlobalTheme(WorkbenchTheme theme)
        {
            ApplyGlobalTheme(theme, null);
        }

        public static void ApplyGlobalTheme(WorkbenchTheme theme, ResourceDictionary? skip)
        {
            CurrentTheme = theme;
            var alive = new List<ResourceDictionary>();

            lock (Sync)
            {
                for (int i = Tracked.Count - 1; i >= 0; i--)
                {
                    if (!Tracked[i].TryGetTarget(out ResourceDictionary? target) || target == null)
                    {
                        Tracked.RemoveAt(i);
                        continue;
                    }

                    if (!alive.Contains(target))
                    {
                        alive.Add(target);
                    }
                }
            }

            foreach (ResourceDictionary res in alive)
            {
                if (ReferenceEquals(res, skip))
                {
                    continue;
                }

                SwapThemeSlot(res, theme);
            }

            try
            {
                Application? app = Application.Current;
                if (app != null && !ReferenceEquals(app.Resources, skip) &&
                    (app.Dispatcher == null || app.Dispatcher.CheckAccess()))
                {
                    SwapThemeSlot(app.Resources, theme);
                }
            }
            catch (InvalidOperationException)
            {
                // Application.Current 属于其他线程时，仅同步已跟踪的本线程 ResourceDictionary。
            }
        }

        private static void EnsureLayout(ResourceDictionary resources, WorkbenchTheme theme, bool forceThemeReplace)
        {
            var merged = resources.MergedDictionaries;
            if (merged.Count == 0)
            {
                merged.Add(GetControlsDictionary());
                merged.Add(CreateThemeDictionary(theme));
                return;
            }

            if (!IsControlsDictionary(merged[ControlsSlotIndex]))
            {
                if (merged.Count == 1)
                {
                    merged.Insert(0, GetControlsDictionary());
                    merged.Add(CreateThemeDictionary(theme));
                    return;
                }

                merged[ControlsSlotIndex] = GetControlsDictionary();
            }

            if (merged.Count == 1)
            {
                merged.Add(CreateThemeDictionary(theme));
                return;
            }

            if (forceThemeReplace || !IsThemeDictionaryFor(merged[ThemeSlotIndex], theme))
            {
                merged[ThemeSlotIndex] = CreateThemeDictionary(theme);
            }
        }

        private static ResourceDictionary GetControlsDictionary()
        {
            if (_controlsDictionary == null)
            {
                _controlsDictionary = new ResourceDictionary
                {
                    Source = new Uri(ControlsSource, UriKind.Absolute)
                };
            }

            return _controlsDictionary;
        }

        private static ResourceDictionary CreateThemeDictionary(WorkbenchTheme theme)
        {
            return new ResourceDictionary
            {
                Source = new Uri(theme == WorkbenchTheme.Dark ? DarkThemeSource : LightThemeSource, UriKind.Absolute)
            };
        }

        private static bool IsControlsDictionary(ResourceDictionary dictionary)
        {
            return HasSourceEnding(dictionary, "Resources/Controls.xaml");
        }

        private static bool IsThemeDictionaryFor(ResourceDictionary dictionary, WorkbenchTheme theme)
        {
            return HasSourceEnding(dictionary, theme == WorkbenchTheme.Dark ? "Resources/Theme.Dark.xaml" : "Resources/Theme.Light.xaml");
        }

        private static bool HasSourceEnding(ResourceDictionary dictionary, string suffix)
        {
            Uri? source = dictionary.Source;
            if (source == null)
            {
                return false;
            }

            string text = source.OriginalString.Replace('\\', '/');
            return text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
        }

        private static void Track(ResourceDictionary resources)
        {
            lock (Sync)
            {
                for (int i = Tracked.Count - 1; i >= 0; i--)
                {
                    if (!Tracked[i].TryGetTarget(out ResourceDictionary? existing))
                    {
                        Tracked.RemoveAt(i);
                        continue;
                    }

                    if (ReferenceEquals(existing, resources))
                    {
                        return;
                    }
                }

                Tracked.Add(new WeakReference<ResourceDictionary>(resources));
            }
        }
    }
}
