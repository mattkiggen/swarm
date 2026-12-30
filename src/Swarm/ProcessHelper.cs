using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Swarm;

internal static class ProcessHelper
{
    private const int ESRCH = 3;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    public static bool IsPidAlive(long pid)
    {
        if (pid <= 0 || pid > int.MaxValue)
        {
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            var rc = kill((int)pid, 0);
            if (rc == 0)
            {
                return true;
            }

            // Only treat ESRCH (no such process) as dead; EPERM or sandbox errors imply alive.
            return Marshal.GetLastPInvokeError() != ESRCH;
        }

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true;
        }
    }
}
