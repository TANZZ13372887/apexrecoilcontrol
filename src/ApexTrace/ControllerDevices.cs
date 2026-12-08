using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using HidSharp;
using HidSharp.Reports;
using HidSharp.Reports.Input;

namespace ApexTrace;

public sealed class ControllerDevice
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string Backend { get; init; } = "";
    public ushort Vendor { get; init; }
    public ushort Product { get; init; }
    public uint SdlId { get; init; }
    public int XInputSlot { get; init; }
    public HidDevice? Hid { get; init; }
    public DeviceItem? Item { get; init; }
    public string[] AxisNames { get; set; } = [];
    public PadMapping DefaultMapping { get; set; } = new();
    public bool HasRawReports => Backend == "HID";
    public override string ToString() => $"{Name} · {Backend}";
}

internal interface IPadReader : IDisposable
{
    PadFrame Read(CancellationToken token);
}

internal static class SdlPad
{
    internal static readonly object Gate = new();
    internal static bool Available;
    internal static string Error = "";
    private const string Library = "SDL3.dll";
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern void SDL_SetMainReady();
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool SDL_Init(uint flags);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern void SDL_Quit();
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SDL_GetError();
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SDL_GetJoysticks(out int count);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern void SDL_free(IntPtr pointer);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SDL_GetJoystickNameForID(uint id);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SDL_GetJoystickPathForID(uint id);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern ushort SDL_GetJoystickVendorForID(uint id);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern ushort SDL_GetJoystickProductForID(uint id);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool SDL_IsGamepad(uint id);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SDL_OpenGamepad(uint id);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SDL_GetGamepadJoystick(IntPtr gamepad);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SDL_OpenJoystick(uint id);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern void SDL_CloseGamepad(IntPtr gamepad);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern void SDL_CloseJoystick(IntPtr joystick);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int SDL_GetNumJoystickAxes(IntPtr joystick);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int SDL_GetNumJoystickButtons(IntPtr joystick);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern int SDL_GetNumJoystickHats(IntPtr joystick);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern short SDL_GetJoystickAxis(IntPtr joystick, int axis);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern short SDL_GetGamepadAxis(IntPtr gamepad, int axis);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool SDL_GetJoystickButton(IntPtr joystick, int button);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool SDL_GetGamepadButton(IntPtr gamepad, int button);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern byte SDL_GetJoystickHat(IntPtr joystick, int hat);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool SDL_JoystickConnected(IntPtr joystick);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern void SDL_UpdateGamepads();
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern void SDL_SetGamepadEventsEnabled([MarshalAs(UnmanagedType.I1)] bool enabled);
    [DllImport(Library, CallingConvention=CallingConvention.Cdecl)] internal static extern void SDL_SetJoystickEventsEnabled([MarshalAs(UnmanagedType.I1)] bool enabled);
    internal static string Text(IntPtr pointer) => pointer == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(pointer) ?? "";
    internal static string Stable(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24];
    internal static void Initialize()
    {
        lock (Gate)
        {
            try
            {
                SDL_SetMainReady();
                SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
                Available = SDL_Init(0x2000);
                if (!Available) Error = Text(SDL_GetError());
                else { SDL_SetGamepadEventsEnabled(false); SDL_SetJoystickEventsEnabled(false); }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { Error = e.Message; }
        }
    }
    internal static IEnumerable<ControllerDevice> Devices()
    {
        var result = new List<ControllerDevice>();
        lock (Gate)
        {
            if (!Available) return result;
            SDL_UpdateGamepads();
            IntPtr list = SDL_GetJoysticks(out int count);
            try
            {
                for (int i = 0; i < Math.Clamp(count, 0, 128); i++)
                {
                    uint id = unchecked((uint)Marshal.ReadInt32(list, i * 4));
                    ushort vendor = SDL_GetJoystickVendorForID(id), product = SDL_GetJoystickProductForID(id);
                    string path = Text(SDL_GetJoystickPathForID(id));
                    string name = Text(SDL_GetJoystickNameForID(id));
                    result.Add(new ControllerDevice { Key = "sdl:" + Stable($"{vendor}:{product}:{(path.Length > 0 ? path : name + id)}"),
                        Name = name.Length > 0 ? name : "通用手柄", Backend = "SDL", SdlId = id, Vendor = vendor, Product = product });
                }
            }
            finally { if (list != IntPtr.Zero) SDL_free(list); }
        }
        return result;
    }
}

internal sealed class SdlPadReader : IPadReader
{
    private IntPtr pad, joystick;
    private readonly int axes, buttons, hats;
    public SdlPadReader(ControllerDevice device)
    {
        lock (SdlPad.Gate)
        {
            bool gamepad = SdlPad.SDL_IsGamepad(device.SdlId);
            if (gamepad) { pad = SdlPad.SDL_OpenGamepad(device.SdlId); joystick = pad == IntPtr.Zero ? IntPtr.Zero : SdlPad.SDL_GetGamepadJoystick(pad); }
            else joystick = SdlPad.SDL_OpenJoystick(device.SdlId);
            if (joystick == IntPtr.Zero) throw new IOException(SdlPad.Text(SdlPad.SDL_GetError()));
            axes = gamepad ? 6 : Math.Clamp(SdlPad.SDL_GetNumJoystickAxes(joystick), 0, 16);
            buttons = gamepad ? 32 : Math.Clamp(SdlPad.SDL_GetNumJoystickButtons(joystick), 0, 60);
            hats = gamepad ? 0 : Math.Max(0, SdlPad.SDL_GetNumJoystickHats(joystick));
            device.AxisNames = gamepad ? ["左摇杆 X", "左摇杆 Y", "右摇杆 X", "右摇杆 Y", "LT / L2", "RT / R2"] : Enumerable.Range(0, axes).Select(i => "轴 " + i).ToArray();
            device.DefaultMapping = new PadMapping { RightX = axes > 2 ? 2 : 0, RightY = axes > 3 ? 3 : 1,
                LeftTrigger = axes > 4 ? 4 : -1, RightTrigger = axes > 5 ? 5 : -1 };
            if (hats > 0) { device.DefaultMapping.NextWeaponButton = 63; device.DefaultMapping.PreviousWeaponButton = 62; device.DefaultMapping.NextOpticButton = 60; device.DefaultMapping.PreviousOpticButton = 61; }
        }
    }
    public PadFrame Read(CancellationToken token)
    {
        token.WaitHandle.WaitOne(1); token.ThrowIfCancellationRequested();
        lock (SdlPad.Gate)
        {
            SdlPad.SDL_UpdateGamepads();
            if (joystick == IntPtr.Zero || !SdlPad.SDL_JoystickConnected(joystick)) throw new IOException("手柄已断开。");
            PadAxes values = default; values[4] = values[5] = -1;
            for (int i = 0; i < axes; i++)
            {
                short value = pad != IntPtr.Zero ? SdlPad.SDL_GetGamepadAxis(pad, i) : SdlPad.SDL_GetJoystickAxis(joystick, i);
                values[i] = pad != IntPtr.Zero && i >= 4 ? Math.Clamp(value / 32767f, 0, 1) * 2 - 1 : value < 0 ? value / 32768f : value / 32767f;
            }
            ulong state = 0;
            for (int i = 0; i < buttons; i++)
                if (pad != IntPtr.Zero ? SdlPad.SDL_GetGamepadButton(pad, i) : SdlPad.SDL_GetJoystickButton(joystick, i)) state |= 1UL << i;
            if (hats > 0)
            {
                byte hat = SdlPad.SDL_GetJoystickHat(joystick, 0);
                if ((hat & 1) != 0) state |= 1UL << 60;
                if ((hat & 4) != 0) state |= 1UL << 61;
                if ((hat & 8) != 0) state |= 1UL << 62;
                if ((hat & 2) != 0) state |= 1UL << 63;
            }
            return new PadFrame(ControllerHub.Now, values, state, true);
        }
    }
    public void Dispose()
    {
        lock (SdlPad.Gate)
        {
            if (pad != IntPtr.Zero) SdlPad.SDL_CloseGamepad(pad);
            else if (joystick != IntPtr.Zero) SdlPad.SDL_CloseJoystick(joystick);
            pad = joystick = IntPtr.Zero;
        }
    }
}

internal sealed class HidPadReader : IPadReader
{
    private readonly HidStream? stream;
    private readonly ReportDescriptor descriptor;
    private readonly DeviceItemInputParser parser;
    private readonly byte[] buffer;
    private readonly List<(int Index, uint Usage)> axes = [];
    private readonly List<(int Index, int Button)> buttons = [];
    private int hat = -1;
    private PadAxes values;
    public HidPadReader(ControllerDevice device, ReportDescriptor? testDescriptor = null)
    {
        descriptor = testDescriptor ?? device.Hid!.GetReportDescriptor();
        var item = descriptor.DeviceItems.First(i => i.Usages.GetAllValues().Any(IsPadUsage));
        parser = item.CreateDeviceItemInputParser();
        for (int i = 0; i < parser.ValueCount; i++)
        {
            var v = parser.GetValue(i); uint usage = v.Usages.FirstOrDefault();
            if ((usage >> 16) == 9 && v.DataItem.IsBoolean)
            {
                int button = (int)(usage & 0xffff) - 1;
                if (button is >= 0 and < 60) buttons.Add((i, button));
            }
            else if (usage == 0x10039) hat = i;
            else if (axes.Count < 16 && v.DataItem.IsAbsolute && !v.DataItem.IsBoolean && IsAxisUsage(usage)) axes.Add((i, usage));
        }
        if (axes.Count < 2) throw new IOException("原始 HID 描述没有可用摇杆轴，请选择 SDL 接口。");
        device.AxisNames = axes.Select((a,i) => $"轴 {i} · {AxisName(a.Usage)}").ToArray();
        int Find(uint usage) => axes.FindIndex(a => a.Usage == usage);
        int rx = Find(0x10033), ry = Find(0x10034), z = Find(0x10032), rz = Find(0x10035);
        bool sony = device.Vendor == 0x054c;
        device.DefaultMapping = new PadMapping { RightX = sony && z >= 0 ? z : rx >= 0 ? rx : z >= 0 ? z : 0,
            RightY = sony && rz >= 0 ? rz : ry >= 0 ? ry : rz >= 0 ? rz : 1,
            LeftTrigger = sony ? rx : Find(0x200c5) >= 0 ? Find(0x200c5) : rx >= 0 ? z : -1,
            RightTrigger = sony ? ry : Find(0x200c4) >= 0 ? Find(0x200c4) : ry >= 0 ? rz : -1,
            NextWeaponButton = hat >= 0 ? 63 : 14, PreviousWeaponButton = hat >= 0 ? 62 : 13,
            NextOpticButton = hat >= 0 ? 60 : 11, PreviousOpticButton = hat >= 0 ? 61 : 12 };
        if (testDescriptor == null)
        {
            if (!device.Hid!.TryOpen(out stream!)) throw new IOException("无法读取此 HID 接口，请尝试 SDL 接口。");
            stream.ReadTimeout = 250;
        }
        buffer = new byte[Math.Max(1, device.Hid?.GetMaxInputReportLength() ?? descriptor.MaxInputReportLength)];
    }
    internal static bool IsPadUsage(uint usage) => usage is 0x10004 or 0x10005 or 0x10008;
    internal static bool IsAxisUsage(uint usage) => usage is >= 0x10030 and <= 0x10038 or 0x200c4 or 0x200c5;
    private static string AxisName(uint usage) => usage switch { 0x10030 => "X", 0x10031 => "Y", 0x10032 => "Z", 0x10033 => "Rx", 0x10034 => "Ry", 0x10035 => "Rz", 0x200c4 => "Accelerator", 0x200c5 => "Brake", _ => usage.ToString("X") };
    public PadFrame Read(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read;
            try { read = stream!.Read(buffer, 0, buffer.Length); }
            catch (TimeoutException) { continue; }
            double timestamp = ControllerHub.Now;
            if (read == 0) throw new IOException("HID 手柄已断开。");
            if (TryDecode(buffer, read, timestamp, out var decoded)) return decoded;
        }
    }
    internal bool TryDecode(byte[] bytes, int length, double timestamp, out PadFrame decoded)
    {
            decoded = default;
            if (length < 1 || length > bytes.Length || !descriptor.TryGetReport(ReportType.Input, bytes[0], out var report) || length < report.Length || !parser.TryParseReport(bytes, 0, report)) return false;
            for (int i = 0; i < axes.Count; i++)
            {
                var v = parser.GetValue(axes[i].Index);
                if (v.IsValid && !v.IsNull) values[i] = (float)Math.Clamp(v.GetScaledValue(-1, 1), -1, 1);
            }
            ulong mask = 0;
            foreach (var button in buttons)
            {
                var v = parser.GetValue(button.Index);
                if (v.IsValid && !v.IsNull && v.GetLogicalValue() != 0) mask |= 1UL << button.Button;
            }
            if (hat >= 0)
            {
                var v = parser.GetValue(hat); int h = v.GetLogicalValue() - v.DataItem.LogicalMinimum;
                if (v.IsValid && !v.IsNull && h is >= 0 and < 8)
                {
                    if (h is 7 or 0 or 1) mask |= 1UL << 60;
                    if (h is 3 or 4 or 5) mask |= 1UL << 61;
                    if (h is 5 or 6 or 7) mask |= 1UL << 62;
                    if (h is 1 or 2 or 3) mask |= 1UL << 63;
                }
            }
            while (parser.HasChanged) parser.GetNextChangedIndex();
            decoded = new PadFrame(timestamp, values, mask, true); return true;
    }
    public void Dispose() => stream?.Dispose();
}

internal sealed class XInputReader(int slot) : IPadReader
{
    [StructLayout(LayoutKind.Sequential)] internal struct State { internal uint Packet; internal ushort Buttons; internal byte Lt, Rt; internal short Lx, Ly, Rx, Ry; }
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint index, out State state);
    internal static bool Connected(int slot) { try { return XInputGetState((uint)slot, out _) == 0; } catch { return false; } }
    public PadFrame Read(CancellationToken token)
    {
        token.WaitHandle.WaitOne(1); token.ThrowIfCancellationRequested();
        if (XInputGetState((uint)slot, out var s) != 0) throw new IOException("XInput 手柄已断开。");
        PadAxes a = default;
        a[0] = s.Lx / 32768f; a[1] = -s.Ly / 32768f; a[2] = s.Rx / 32768f; a[3] = -s.Ry / 32768f;
        a[4] = s.Lt / 255f * 2 - 1; a[5] = s.Rt / 255f * 2 - 1;
        ulong b = 0;
        foreach (var pair in new[] { (0x1000,0), (0x2000,1), (0x4000,2), (0x8000,3), (0x20,4), (0x10,6), (0x40,7), (0x80,8), (0x100,9), (0x200,10), (1,11), (2,12), (4,13), (8,14) })
            if ((s.Buttons & pair.Item1) != 0) b |= 1UL << pair.Item2;
        return new PadFrame(ControllerHub.Now, a, b, true);
    }
    public void Dispose() { }
}

public sealed class ControllerHub : IDisposable
{
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    private readonly object latestGate = new();
    private PadFrame latest = PadFrame.Neutral(connected:false);
    private CancellationTokenSource? cancellation;
    private Thread? worker;
    private IPadReader? reader;
    private int generation;
    private bool disposed;
    public PadRing Queue { get; } = new();
    public ReportMeter Meter { get; private set; } = new();
    public IReadOnlyList<ControllerDevice> Devices { get; private set; } = [];
    public ControllerDevice? Selected { get; private set; }
    public string Error { get; private set; } = "";
    public string DiscoveryWarning { get; private set; } = "";
    public PadFrame Latest { get { lock (latestGate) return latest; } }
    public ControllerHub() => SdlPad.Initialize();
    public List<ControllerDevice> Discover()
    {
        var found = new List<ControllerDevice>();
        try { found.AddRange(SdlPad.Devices()); } catch (Exception e) { DiscoveryWarning = "SDL 枚举：" + e.Message; }
        try
        {
            foreach (var hid in DeviceList.Local.GetHidDevices())
            {
                try
                {
                    var descriptor = hid.GetReportDescriptor();
                    var item = descriptor.DeviceItems.FirstOrDefault(i => i.Usages.GetAllValues().Any(HidPadReader.IsPadUsage));
                    if (item == null) continue;
                    var parser = item.CreateDeviceItemInputParser();
                    int axisCount = Enumerable.Range(0, parser.ValueCount).Count(i => HidPadReader.IsAxisUsage(parser.GetValue(i).Usages.FirstOrDefault()));
                    if (axisCount < 2) continue;
                    string name; try { name = hid.GetProductName(); } catch { name = "通用 HID 手柄"; }
                    found.Add(new ControllerDevice { Key = "hid:" + SdlPad.Stable(hid.DevicePath.ToLowerInvariant()),
                        Name = string.IsNullOrWhiteSpace(name) ? "通用 HID 手柄" : name, Backend = "HID", Hid = hid, Item = item,
                        Vendor = (ushort)hid.VendorID, Product = (ushort)hid.ProductID });
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
            }
        }
        catch (Exception e) { DiscoveryWarning = "HID 枚举：" + e.Message; }
        // SDL already covers XInput devices; use the native fallback if SDL exposes no device.
        if (!found.Any(d => d.Backend == "SDL"))
            for (int i = 0; i < 4; i++) if (XInputReader.Connected(i)) found.Add(new ControllerDevice { Key = "xinput:" + i, Name = "Xbox 兼容手柄 " + (i+1), Backend = "XInput", XInputSlot = i,
                AxisNames = ["左摇杆 X", "左摇杆 Y", "右摇杆 X", "右摇杆 Y", "LT", "RT"] });
        found = found.GroupBy(d => d.Key).Select(g => g.First()).OrderBy(d => d.Name).ThenBy(d => d.Backend == "SDL" ? 0 : 1).ToList();
        if (!disposed) Devices = found;
        return found;
    }
    public void Select(ControllerDevice? device)
    {
        StopReader(); Selected = device; Error = ""; Meter = new ReportMeter();
        if (device == null || disposed) return;
        try
        {
            reader = device.Backend switch { "HID" => new HidPadReader(device), "SDL" => new SdlPadReader(device), _ => new XInputReader(device.XInputSlot) };
            cancellation = new CancellationTokenSource(); var token = cancellation.Token;
            int current = generation; IPadReader source = reader;
            worker = new Thread(() =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        PadFrame sample = source.Read(token);
                        if (current != Volatile.Read(ref generation)) break;
                        if (device.HasRawReports) Meter.Add(sample.Timestamp);
                        lock (latestGate) latest = sample;
                        Queue.Enqueue(sample);
                    }
                }
                catch (Exception e)
                {
                    if (!token.IsCancellationRequested && current == Volatile.Read(ref generation))
                    {
                        Error = e.Message;
                        var disconnected = PadFrame.Neutral(Now, false);
                        lock (latestGate) latest = disconnected;
                        Queue.Enqueue(disconnected);
                    }
                }
            }) { IsBackground = true, Name = "apexrecoilcontrol controller input", Priority = ThreadPriority.AboveNormal };
            worker.Start();
        }
        catch (Exception e) { Error = e.Message; reader?.Dispose(); reader = null; }
    }
    private void StopReader()
    {
        Interlocked.Increment(ref generation); cancellation?.Cancel();
        try { reader?.Dispose(); } catch { }
        worker?.Join(600); worker = null; reader = null; cancellation?.Dispose(); cancellation = null;
        Queue.Clear(); lock (latestGate) latest = PadFrame.Neutral(Now, false);
    }
    public PadMapping Mapping(ControllerSettings settings)
    {
        if (Selected == null) return new PadMapping();
        if (!settings.Mappings.TryGetValue(Selected.Key, out var mapping))
            settings.Mappings[Selected.Key] = mapping = System.Text.Json.JsonSerializer.Deserialize<PadMapping>(System.Text.Json.JsonSerializer.Serialize(Selected.DefaultMapping))!;
        return mapping;
    }
    public void Dispose()
    {
        disposed = true; StopReader();
        lock (SdlPad.Gate) { if (SdlPad.Available) { SdlPad.SDL_Quit(); SdlPad.Available = false; } }
    }
}
