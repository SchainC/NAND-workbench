using System.Collections.Generic;
using System.IO;

namespace Workbench.Core.Shell
{
    internal static class ReparsePointGuard
    {
        // Walk from the volume root so that probing a child never follows a known link.
        internal static void ValidatePath(string fullPath)
        {
            var components = new Stack<string>();
            for (string? current = Path.GetFullPath(fullPath); current != null; current = Path.GetDirectoryName(current))
            {
                components.Push(current);
            }

            foreach (string component in components)
            {
                try
                {
                    if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new IOException($"Refusing to use reparse point: \"{component}\".");
                    }
                }
                catch (FileNotFoundException)
                {
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    return;
                }
            }
        }
    }
}
