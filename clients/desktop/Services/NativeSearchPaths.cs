using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Aura.Desktop.Services;

/// <summary>
/// The directories this app's own native libraries (aura_core, msquic) can
/// be in. A folder build has them beside the executable. A single-file build
/// (Windows and Linux releases) extracts bundled native libraries to a
/// directory under the temp folder on first launch, which the host lists in
/// NATIVE_DLL_SEARCH_DIRECTORIES; looking only beside the executable misses
/// them.
/// </summary>
public static class NativeSearchPaths
{
    /// <summary>
    /// Existing directories, most specific first, no duplicates. Worked out
    /// on each call: the loaded-module scan below only finds the extraction
    /// directory once Avalonia has loaded Skia.
    /// </summary>
    public static IReadOnlyList<string> Directories => Compute();

    /// <summary>The first existing file with one of <paramref name="names"/>, or null.</summary>
    public static string? Find(params string[] names)
    {
        foreach (var dir in Directories)
        {
            foreach (var name in names)
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path))
                    return path;
            }
        }
        return null;
    }

    private static List<string> Compute()
    {
        var dirs = new List<string>();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            dir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (dir.Length > 0 && Directory.Exists(dir) && !dirs.Contains(dir, comparer))
                dirs.Add(dir);
        }

        Add(Path.GetDirectoryName(Environment.ProcessPath));
        Add(AppContext.BaseDirectory);
        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string searchDirs)
        {
            foreach (var dir in searchDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                Add(dir);
        }

        // Wherever the bundled Skia and HarfBuzz were loaded from is where
        // the single-file host extracted the native libraries.
        try
        {
            foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
            {
                if (module.ModuleName is "libSkiaSharp.dll" or "libSkiaSharp.so"
                    or "libHarfBuzzSharp.dll" or "libHarfBuzzSharp.so")
                {
                    Add(Path.GetDirectoryName(module.FileName));
                }
            }
        }
        catch (Exception)
        {
            // Listing modules can be refused; the directories above remain.
        }
        return dirs;
    }
}
