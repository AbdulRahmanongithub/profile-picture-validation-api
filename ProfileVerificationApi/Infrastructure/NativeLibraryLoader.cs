using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Web;

namespace ProfileVerificationApi.Infrastructure
{
    /// <summary>
    /// ASP.NET shadow-copies managed DLLs to "Temporary ASP.NET Files", so the native DLLs that
    /// ONNX Runtime and OpenCvSharp P/Invoke into (onnxruntime.dll, OpenCvSharpExtern.dll) are not
    /// found next to them. Loading them once by full path from the real bin folder fixes that;
    /// later DllImport calls by name then bind to the already-loaded module.
    /// </summary>
    internal static class NativeLibraryLoader
    {
        private static readonly object Sync = new object();
        private static bool _loaded;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

        // Search the DLL's own folder for its dependencies (onnxruntime_providers_shared.dll etc.)
        private const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x00000008;

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            lock (Sync)
            {
                if (_loaded) return;

                if (!Environment.Is64BitProcess)
                    throw new PlatformNotSupportedException(
                        "Profile validation needs a 64-bit process. In Visual Studio enable " +
                        "'Use the 64 bit version of IIS Express'; in IIS set the app pool's 'Enable 32-Bit Applications' to False.");

                string bin = HttpRuntime.BinDirectory ?? AppDomain.CurrentDomain.BaseDirectory;

                Load(Path.Combine(bin, "onnxruntime.dll"));
                Load(Path.Combine(bin, "dll", "x64", "OpenCvSharpExtern.dll"));

                _loaded = true;
            }
        }

        private static void Load(string fullPath)
        {
            if (!File.Exists(fullPath))
                throw new FileNotFoundException(
                    "Native library not found. Check the NuGet packages were restored and the project builds as x64.", fullPath);

            if (LoadLibraryEx(fullPath, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH) == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new DllNotFoundException(
                    "Failed to load '" + fullPath + "': " + new Win32Exception(err).Message +
                    " (Install the latest Microsoft Visual C++ x64 Redistributable if this says a module could not be found.)");
            }
        }
    }
}
