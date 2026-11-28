using System;
using System.Runtime.InteropServices;
using System.Threading;

internal static class Program
{
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySound(string name, IntPtr module, uint flags);

    private static void Main(string[] args)
    {
        // SND_ASYNC | SND_NODEFAULT | SND_LOOP | SND_FILENAME
        PlaySound(args[0], IntPtr.Zero, 0x1 | 0x2 | 0x8 | 0x20000);
        Thread.Sleep(Timeout.Infinite);
    }
}
