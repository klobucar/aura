using System;
using System.Runtime.InteropServices;
using Aura.Desktop.Services;

namespace Aura.Desktop;

/// <summary>
/// Loads msquic before System.Net.Quic looks for it, so QUIC works wherever
/// this app's copy is.
///
/// System.Net.Quic loads msquic by name. Once a library of that name is
/// loaded in the process, Windows (LoadLibrary by module name) and glibc
/// (dlopen by soname) hand back the loaded copy. So loading our copy by full
/// path first makes it the one .NET uses:
/// - Windows single-file builds bundle msquic.dll and extract it under the
///   temp directory, where .NET's own lookup doesn't find it.
/// - Linux builds ship libmsquic.so.2 beside the executable.
/// - macOS development builds use Homebrew's libmsquic.
/// </summary>
public static class MsQuicLoader
{
    [DllImport("libdl.dylib")]
    private static extern IntPtr dlopen(string filename, int flags);

    [DllImport("libdl.dylib")]
    private static extern IntPtr dlerror();

    private const int RTLD_NOW = 2;
    private const int RTLD_GLOBAL = 8;

    public static bool TryLoadMsQuic()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return TryLoadBundled("msquic.dll");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return TryLoadBundled("libmsquic.so.2");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return TryLoadHomebrew();
        return true;
    }

    /// <summary>
    /// Loads the app's own copy if there is one. Without one, .NET's normal
    /// lookup still runs (a system msquic on Linux, for development builds).
    /// </summary>
    private static bool TryLoadBundled(string fileName)
    {
        var path = NativeSearchPaths.Find(fileName);
        if (path == null)
        {
            Console.WriteLine($"[MsQuicLoader] No bundled {fileName} in {string.Join(", ", NativeSearchPaths.Directories)}; leaving it to .NET");
            return false;
        }
        if (NativeLibrary.TryLoad(path, out _))
        {
            Console.WriteLine($"[MsQuicLoader] ✓ Loaded {path}");
            return true;
        }
        Console.WriteLine($"[MsQuicLoader] ✗ Failed to load {path}");
        return false;
    }

    private static bool TryLoadHomebrew()
    {
        var paths = new[]
        {
            "/opt/homebrew/lib/libmsquic.dylib",
            "/opt/homebrew/lib/libmsquic.2.dylib",
            "/usr/local/lib/libmsquic.dylib",
            "libmsquic.dylib"
        };

        foreach (var path in paths)
        {
            Console.WriteLine($"[MsQuicLoader] Trying to load: {path}");
            var handle = dlopen(path, RTLD_NOW | RTLD_GLOBAL);

            if (handle != IntPtr.Zero)
            {
                Console.WriteLine($"[MsQuicLoader] ✓ Successfully loaded libmsquic from: {path}");
                return true;
            }

            var error = dlerror();
            if (error != IntPtr.Zero)
            {
                var errorMsg = Marshal.PtrToStringAnsi(error);
                Console.WriteLine($"[MsQuicLoader] Failed to load {path}: {errorMsg}");
            }
        }

        Console.WriteLine("[MsQuicLoader] ❌ Failed to load libmsquic from any path");
        return false;
    }
}
