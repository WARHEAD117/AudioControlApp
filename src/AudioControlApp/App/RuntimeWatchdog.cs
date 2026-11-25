using System.Runtime.InteropServices;

namespace AudioControlApp.App;

/// <summary>
/// Restarts the app when the shared .NET runtime it was started on has been removed underneath it.
/// </summary>
/// <remarks>
/// Windows Update / Microsoft Update services the shared runtime by installing the next patch (e.g. 8.0.34) and
/// deleting the previous one (8.0.33), even while a framework-dependent app loaded from 8.0.33 is still running.
/// Code paths that already ran keep working (so tray clicks still switch layouts), but every assembly that has not
/// been loaded yet now throws <see cref="FileNotFoundException"/>: the settings window half-builds, nothing in it
/// works and it cannot even be closed. The only cure is a fresh process on the new runtime.
/// Everything on the restart path uses only CoreLib and plain kernel32 calls, because nothing else can be loaded
/// any more by the time it runs.
/// </remarks>
internal static class RuntimeWatchdog
{
    public const string RestartedFromFlag = "--restarted-from";
    public const string SimulateFlag = "--simulate-runtime-update";

    private static string[] _probeFiles = Array.Empty<string>();
    private static int _restarting;
    private static bool _gaveUp;

    /// <summary>Called right before the process exits for a restart (hide the tray icon here).</summary>
    public static Action? BeforeExit { get; set; }

    /// <summary>Debug aid (<c>--simulate-runtime-update</c>): pretend the runtime has been removed.</summary>
    public static bool Simulate { get; set; }

    public static void Initialize()
    {
        // Location is empty for a self-contained single-file build: nothing on disk to lose, nothing to watch.
        var files = new List<string>();
#pragma warning disable IL3000 // Empty for embedded assemblies – exactly the case handled below.
        foreach (string location in new[] { typeof(object).Assembly.Location, typeof(Form).Assembly.Location })
        {
            if (!string.IsNullOrEmpty(location))
            {
                files.Add(location);
            }
        }
#pragma warning restore IL3000

        _probeFiles = files.ToArray();
    }

    public static bool RuntimeIsGone
    {
        get
        {
            if (Simulate)
            {
                return true;
            }

            foreach (string file in _probeFiles)
            {
                if (!File.Exists(file))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// If the runtime is gone, starts a replacement instance (which waits for this one to exit) and exits.
    /// Returns false when the runtime is fine or the restart could not be started.
    /// </summary>
    public static bool RestartIfRuntimeGone(bool showSettings)
    {
        if (_gaveUp || !RuntimeIsGone || Interlocked.Exchange(ref _restarting, 1) != 0)
        {
            return false;
        }

        Logger.Warn("The .NET runtime this process was started on has been removed (runtime update); restarting.");

        string? exe = Environment.ProcessPath;
        uint pid = GetCurrentProcessId();
        string commandLine = "\"" + exe + "\" " + RestartedFromFlag + " " + pid.ToString() + (showSettings ? " --show" : string.Empty);

        int error = 0;
        if (exe is null || !StartProcess(exe, commandLine, out error))
        {
            Logger.Error("Could not start the replacement instance (error " + error.ToString() + "). Restart the app manually.");
            _gaveUp = true;
            Volatile.Write(ref _restarting, 0);
            return false;
        }

        try
        {
            BeforeExit?.Invoke();
        }
        catch
        {
            // Best effort – we are leaving anyway.
        }

        ExitProcess(0);
        return true;
    }

    /// <summary>Called by the replacement instance: waits until the old process has gone and released the mutex.</summary>
    public static void WaitForPredecessor(string[] args, out string[] remaining)
    {
        int index = Array.FindIndex(args, a => a.Equals(RestartedFromFlag, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            remaining = args;
            return;
        }

        if (index + 1 < args.Length && int.TryParse(args[index + 1], out int pid))
        {
            try
            {
                using var old = System.Diagnostics.Process.GetProcessById(pid);
                old.WaitForExit(15_000);
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
            catch (Exception ex)
            {
                Logger.Warn("Waiting for the previous instance failed: " + ex.Message);
            }

            Logger.Info($"Restarted after a .NET runtime update (previous process {pid}).");
        }

        var list = new List<string>(args);
        list.RemoveRange(index, Math.Min(2, args.Length - index));
        remaining = list.ToArray();
    }

    private static bool StartProcess(string exe, string commandLine, out int error)
    {
        error = 0;
        IntPtr app = IntPtr.Zero;
        IntPtr cmd = IntPtr.Zero;
        IntPtr dir = IntPtr.Zero;
        try
        {
            app = Marshal.StringToHGlobalUni(exe);
            cmd = Marshal.StringToHGlobalUni(commandLine); // CreateProcessW may write into this buffer.
            dir = Marshal.StringToHGlobalUni(Path.GetDirectoryName(exe) ?? string.Empty);
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            if (CreateProcessW(app, cmd, IntPtr.Zero, IntPtr.Zero, 0, 0, IntPtr.Zero, dir, ref si, out PROCESS_INFORMATION pi) == 0)
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(app);
            Marshal.FreeHGlobal(cmd);
            Marshal.FreeHGlobal(dir);
        }
    }

    // Blittable signatures only: the marshalling helpers for anything fancier may live in assemblies that can no
    // longer be loaded.
    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern int CreateProcessW(IntPtr lpApplicationName, IntPtr lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        int bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, IntPtr lpCurrentDirectory, ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void ExitProcess(uint exitCode);
}
