using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using SQLitePCL;

namespace Dinext.Project.AddIn
{
    internal sealed class VstoSqlite : IGetFunctionPointer
    {
        private const uint LoadLibrarySearchDllLoadDir = 0x100;
        private const uint LoadLibrarySearchSystem32 = 0x800;
        private static readonly Lazy<VstoSqlite> Provider = new Lazy<VstoSqlite>(LoadProvider);
        private readonly IntPtr library;

        private VstoSqlite(IntPtr library) => this.library = library;

        public static void Initialize() => _ = Provider.Value;

        public IntPtr GetFunctionPointer(string name) => GetProcAddress(library, name);

        private static VstoSqlite LoadProvider()
        {
            var assembly = typeof(VstoSqlite).Assembly;
            // VSTO may load the managed assemblies from a shadow copy. Use the
            // deployment directory for the native runtime tracked by the manifest.
            var directory = Path.GetDirectoryName(new Uri(assembly.CodeBase).LocalPath);
            var runtime = Environment.Is64BitProcess ? "win-x64" : "win-x86";
            var nativePath = Path.Combine(directory, "runtimes", runtime, "native", "e_sqlite3.dll");
            if (!File.Exists(nativePath))
                throw new FileNotFoundException("The VSTO deployment is missing its SQLite runtime.", nativePath);
            var handle = LoadLibraryExW(nativePath, IntPtr.Zero, LoadLibrarySearchDllLoadDir | LoadLibrarySearchSystem32);
            if (handle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Project could not load the packaged SQLite runtime.");

            // SQLite keeps these function pointers for the lifetime of the provider.
            var exports = new VstoSqlite(handle);
            SQLite3Provider_dynamic_cdecl.Setup("e_sqlite3", exports);
            raw.SetProvider(new SQLite3Provider_dynamic_cdecl());
            return exports;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string filename, IntPtr reserved, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
    }
}
