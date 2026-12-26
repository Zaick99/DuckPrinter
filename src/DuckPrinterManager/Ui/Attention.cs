using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DuckPrinterManager.Ui;

/// <summary>Fa lampeggiare l'icona nella barra delle applicazioni finche' la finestra non torna in primo piano.</summary>
public static class Attention
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Hwnd; public uint Flags, Count, Timeout; }

    [DllImport("user32")] private static extern bool FlashWindowEx(ref FlashInfo info);

    public static void Flash(Window w)
    {
        // FLASHW_ALL | FLASHW_TIMERNOFG
        var i = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Hwnd = new WindowInteropHelper(w).Handle, Flags = 3 | 12 };
        if (i.Hwnd != IntPtr.Zero) FlashWindowEx(ref i);
    }
}
