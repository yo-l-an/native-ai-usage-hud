using System.Runtime;
using System.Runtime.InteropServices;

namespace AiUsageHud.Core.Memory;

/// <summary>
/// Gives memory back to the OS while the HUD sits idle in the tray. A tray tool lives for days,
/// so its resting footprint matters far more than its peak: after a refresh (or when the window
/// is hidden) we compact the managed heap and, on Windows, drop the process working set — pages
/// that are needed again simply fault back in.
/// </summary>
public static class MemoryTrimmer
{
    public static void Trim()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            if (OperatingSystem.IsWindows())
                SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
        }
        catch
        {
            // purely an optimisation
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);
}
