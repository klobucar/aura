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
        if (NativeLibrary.TryLoad(path, out var handle))
        {
            Console.WriteLine($"[MsQuicLoader] ✓ Loaded {path}");
            LogDiagnostics(fileName, handle);
            return true;
        }
        Console.WriteLine($"[MsQuicLoader] ✗ Failed to load {path}");
        return false;
    }

    /// <summary>
    /// What System.Net.Quic will see: whether a load by name (as it does)
    /// finds a library, whether ours exports the entry point it calls, and
    /// where it looks. Logged once at startup, for diagnosing "QUIC
    /// unavailable" from a user's log.
    /// </summary>
    private static void LogDiagnostics(string fileName, IntPtr handle)
    {
        try
        {
            var quic = typeof(System.Net.Quic.QuicConnection).Assembly;
            Console.WriteLine($"[MsQuicLoader] export MsQuicOpenVersion: {NativeLibrary.TryGetExport(handle, "MsQuicOpenVersion", out _)}");
            Console.WriteLine($"[MsQuicLoader] by name (default): {NativeLibrary.TryLoad(fileName, out var byName)} same={byName == handle}");
            Console.WriteLine($"[MsQuicLoader] by name (AssemblyDirectory): {NativeLibrary.TryLoad(fileName, quic, DllImportSearchPath.AssemblyDirectory, out var byAsm)} same={byAsm == handle}");
            Console.WriteLine($"[MsQuicLoader] by name (AssemblyDirectory|System32): {NativeLibrary.TryLoad(fileName, quic, DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32, out var bySys)} same={bySys == handle}");
            Console.WriteLine($"[MsQuicLoader] System.Net.Quic location: '{quic.Location}'");
            Console.WriteLine($"[MsQuicLoader] NATIVE_DLL_SEARCH_DIRECTORIES: {AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES")}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MsQuicLoader] diagnostics failed: {ex.GetType().Name}: {ex.Message}");
        }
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
