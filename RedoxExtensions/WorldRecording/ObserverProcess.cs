using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace RedoxExtensions.WorldRecording;

/// <summary>The real mutex probe, process start and liveness check for <see cref="ObserverLauncher"/>.</summary>
public static class ObserverProcess
{
    public const string MutexName = @"Global\RedoxWorldObserver";
    public const string ExeName = "RedoxExtensions.Observer.exe";

    private const uint DetachedProcess = 0x00000008;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    public static string ExePath(string installDirectory) => Path.Combine(Path.Combine(installDirectory, "Observer"), ExeName);

    /// <summary>True when an Observer holds the single-instance mutex.</summary>
    public static bool IsObserverRunning(string mutexName = MutexName)
    {
        try
        {
            using (Mutex.OpenExisting(mutexName, System.Security.AccessControl.MutexRights.Synchronize))
                return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // It exists, we just can't open it.
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool IsAlive(int pid)
    {
        try
        {
            using (var process = Process.GetProcessById(pid))
                return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static string Arguments(string spoolDirectory, string monoRoot) => "run --spool " + Quote(spoolDirectory) + " --mono-root " + Quote(monoRoot);

    /// <summary>
    /// Starts the Observer with no window, detached from the client.  The client runs in a job object, so first with
    /// CREATE_BREAKAWAY_FROM_JOB; when that is refused, through WMI Win32_Process.Create.  Returns the process id.
    /// </summary>
    public static int Start(string exePath, string spoolDirectory, string monoRoot)
    {
        var commandLine = Quote(exePath) + " " + Arguments(spoolDirectory, monoRoot);
        var workingDirectory = Path.GetDirectoryName(exePath);
        try
        {
            return StartWithBreakaway(commandLine, workingDirectory);
        }
        catch (Win32Exception first)
        {
            try
            {
                return StartWithWmi(commandLine, workingDirectory);
            }
            catch (Exception second)
            {
                throw new InvalidOperationException("CreateProcess failed (" + first.Message + "), WMI failed (" + second.Message + ")");
            }
        }
    }

    private static string Quote(string value) => "\"" + value.TrimEnd('\\') + "\"";

    private static int StartWithBreakaway(string commandLine, string workingDirectory)
    {
        var startup = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)) };
        if (!CreateProcessW(null, new System.Text.StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                DetachedProcess | CreateNoWindow | CreateBreakawayFromJob | CreateUnicodeEnvironment, IntPtr.Zero, workingDirectory, ref startup, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        CloseHandle(info.hThread);
        CloseHandle(info.hProcess);
        return info.dwProcessId;
    }

    private static int StartWithWmi(string commandLine, string workingDirectory)
    {
        using (var processClass = new System.Management.ManagementClass("Win32_Process"))
        using (var parameters = processClass.GetMethodParameters("Create"))
        {
            parameters["CommandLine"] = commandLine;
            parameters["CurrentDirectory"] = workingDirectory;
            using (var result = processClass.InvokeMethod("Create", parameters, null))
            {
                var code = Convert.ToUInt32(result["ReturnValue"]);
                if (code != 0)
                    throw new InvalidOperationException("Win32_Process.Create returned " + code);

                return Convert.ToInt32(result["ProcessId"]);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string lpApplicationName,
        System.Text.StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
