using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ApexTrace;

public sealed class RawMouse : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Device { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public uint Type, Size; public IntPtr Device, WParam; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(Device[] p, uint n, uint size);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetRawInputData(IntPtr input, uint command, IntPtr data, ref uint size, uint header);
    [DllImport("user32.dll")] private static extern bool ClipCursor(ref Rect rect);
    [DllImport("user32.dll", EntryPoint = "ClipCursor")] private static extern bool UnclipCursor(IntPtr rect);
    private readonly HwndSource source;
    private readonly IntPtr buffer = Marshal.AllocHGlobal(1024);
    private readonly uint headerSize = (uint)Marshal.SizeOf<Header>();
    public event Action<int, int>? Moved;
    public bool IsAvailable { get; }
    public RawMouse(HwndSource window)
    {
        source = window;
        Device[] devices = [new Device { Page = 1, Usage = 2, Flags = 0, Target = source.Handle }];
        IsAvailable = RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<Device>());
        if (IsAvailable) source.AddHook(Hook);
    }
    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled)
    {
        if (msg == 0x00FF)
        {
            uint size = 1024;
            uint read = GetRawInputData(lp, 0x10000003, buffer, ref size, headerSize);
            if (read != uint.MaxValue && read >= headerSize + 24 && Marshal.ReadInt32(buffer) == 0)
            {
                int off = (int)headerSize;
                ushort flags = (ushort)Marshal.ReadInt16(buffer, off);
                if ((flags & 1) == 0)
                    Moved?.Invoke(Marshal.ReadInt32(buffer, off + 12), Marshal.ReadInt32(buffer, off + 16));
            }
        }
        return IntPtr.Zero; // WPF/DefWindowProc still performs WM_INPUT cleanup.
    }
    public static void Confine(System.Windows.Point topLeft, System.Windows.Point bottomRight)
    {
        var r = new Rect { Left = (int)topLeft.X, Top = (int)topLeft.Y, Right = (int)bottomRight.X, Bottom = (int)bottomRight.Y };
        ClipCursor(ref r);
    }
    public static void Release() => UnclipCursor(IntPtr.Zero);
    public void Dispose()
    {
        Release();
        if (IsAvailable)
        {
            source.RemoveHook(Hook);
            RegisterRawInputDevices([new Device { Page = 1, Usage = 2, Flags = 1, Target = IntPtr.Zero }], 1, (uint)Marshal.SizeOf<Device>());
        }
        Marshal.FreeHGlobal(buffer);
    }
}
