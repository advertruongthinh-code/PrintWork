# Runs a WPF test executable on a private Windows desktop so no window, dialog or popup reaches the user's screen.
if (-not ('PrintWork.HiddenDesktop' -as [type])) {
  Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace PrintWork
{
    public static class HiddenDesktop
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr devmode, int flags, uint access, IntPtr attributes);
        [DllImport("user32.dll")]
        private static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(string app, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
            bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);
        [DllImport("kernel32.dll")]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        // A hung process on an invisible desktop would keep its files locked with no window to close.
        private static void Kill(IntPtr process)
        {
            TerminateProcess(process, 1);
            if (WaitForSingleObject(process, 5000) != 0)
                throw new InvalidOperationException("Hidden desktop process did not exit after being killed.");
        }

        // Returns false on timeout (the process is killed).
        public static bool Run(string exe, string arguments, string directory, int timeoutMs, out int exitCode)
        {
            const uint GenericAll = 0x10000000;
            exitCode = -1;
            string name = "printwork-ui-" + Guid.NewGuid().ToString("N");
            IntPtr desktop = CreateDesktopW(name, IntPtr.Zero, IntPtr.Zero, 0, GenericAll, IntPtr.Zero);
            if (desktop == IntPtr.Zero) throw new Win32Exception();
            try
            {
                var startup = new StartupInfo { lpDesktop = name };
                startup.cb = Marshal.SizeOf(startup);
                ProcessInfo process;
                var commandLine = new StringBuilder("\"" + exe + "\" " + arguments);
                if (!CreateProcessW(exe, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, directory, ref startup, out process))
                    throw new Win32Exception();
                try
                {
                    uint wait = WaitForSingleObject(process.hProcess, (uint)timeoutMs);
                    if (wait == 0x102) // WAIT_TIMEOUT
                    {
                        Kill(process.hProcess);
                        return false;
                    }
                    if (wait != 0)
                    {
                        var error = new Win32Exception();
                        TerminateProcess(process.hProcess, 1);
                        throw error;
                    }
                    if (!GetExitCodeProcess(process.hProcess, out exitCode)) throw new Win32Exception();
                    return true;
                }
                finally
                {
                    CloseHandle(process.hThread);
                    CloseHandle(process.hProcess);
                }
            }
            finally
            {
                CloseDesktop(desktop);
            }
        }
    }
}
'@
}

# Returns the exit code; throws on timeout.
function Invoke-OnHiddenDesktop([string]$Exe, [string]$Arguments, [int]$TimeoutSeconds) {
  $code = -1
  if (-not [PrintWork.HiddenDesktop]::Run($Exe, $Arguments, (Get-Location).ProviderPath, $TimeoutSeconds * 1000, [ref]$code)) {
    throw "$Exe timed out after ${TimeoutSeconds}s"
  }
  return $code
}
