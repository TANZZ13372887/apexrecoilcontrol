using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;

namespace ApexTrace;

public enum PadCurve { Classic, Steady, FineAim, HighVelocity, Linear }
public enum PadAimMode { AlwaysAds, HoldLeftTrigger, Hipfire }

[InlineArray(16)]
public struct PadAxes { private float first; }

public readonly record struct PadFrame(double Timestamp, PadAxes Axes, ulong Buttons, bool Connected)
{
    public double Axis(int index) => index is >= 0 and < 16 ? Axes[index] : 0;
    public bool Button(int index) => index is >= 0 and < 64 && (Buttons & (1UL << index)) != 0;
    public static PadFrame Neutral(double timestamp = 0, bool connected = true)
    {
        PadAxes axes = default; axes[4] = axes[5] = -1;
        return new PadFrame(timestamp, axes, 0, connected);
    }
}

public sealed class PadMapping
{
    public int RightX { get; set; } = 2;
    public int RightY { get; set; } = 3;
    public double RightXSign { get; set; } = 1;
    public double RightYSign { get; set; } = 1;
    public double CenterX { get; set; }
    public double CenterY { get; set; }
    public int LeftTrigger { get; set; } = 4;
    public int RightTrigger { get; set; } = 5;
    public double LeftTriggerRest { get; set; } = -1;
    public double LeftTriggerFull { get; set; } = 1;
    public double RightTriggerRest { get; set; } = -1;
    public double RightTriggerFull { get; set; } = 1;
    public int FireButton { get; set; } = -1;
    public int AimButton { get; set; } = -1;
    public int ResetButton { get; set; } = 2;
    public int DemoButton { get; set; } = 6;
    public int NextWeaponButton { get; set; } = 14;
    public int PreviousWeaponButton { get; set; } = 13;
    public int NextOpticButton { get; set; } = 11;
    public int PreviousOpticButton { get; set; } = 12;
    public bool CanFire => FireButton >= 0 || RightTrigger >= 0;
    public double Trigger(PadFrame frame, bool right)
    {
        int button = right ? FireButton : AimButton;
        if (button >= 0) return frame.Button(button) ? 1 : 0;
        int axis = right ? RightTrigger : LeftTrigger;
        if (axis < 0) return 0;
        double rest = right ? RightTriggerRest : LeftTriggerRest;
        double full = right ? RightTriggerFull : LeftTriggerFull;
        return Math.Clamp((frame.Axis(axis) - rest) / (full - rest), 0, 1);
    }
    public Point Stick(PadFrame frame) => new(
        RightX < 0 ? 0 : Math.Clamp((frame.Axis(RightX) - CenterX) * RightXSign, -1, 1),
        RightY < 0 ? 0 : Math.Clamp((frame.Axis(RightY) - CenterY) * RightYSign, -1, 1));
    public void Validate()
    {
        var boundButtons = new[] { FireButton, AimButton, ResetButton, DemoButton, NextWeaponButton, PreviousWeaponButton, NextOpticButton, PreviousOpticButton }.Where(v => v >= 0).ToArray();
        if (boundButtons.Distinct().Count() != boundButtons.Length) throw new InvalidDataException("同一个按键不能同时绑定多个操作。");
        if (new[] { RightX, RightY, LeftTrigger, RightTrigger }.Any(i => i < -1 || i > 15)
            || new[] { FireButton, AimButton, ResetButton, DemoButton, NextWeaponButton, PreviousWeaponButton, NextOpticButton, PreviousOpticButton }.Any(i => i < -1 || i > 63)
            || (RightXSign != 1 && RightXSign != -1) || (RightYSign != 1 && RightYSign != -1)
            || new[] { CenterX, CenterY, LeftTriggerRest, LeftTriggerFull, RightTriggerRest, RightTriggerFull }.Any(v => !double.IsFinite(v) || Math.Abs(v) > 1)
            || Math.Abs(LeftTriggerFull - LeftTriggerRest) < .1 || Math.Abs(RightTriggerFull - RightTriggerRest) < .1)
            throw new InvalidDataException("手柄轴或按键映射无效。");
    }
}

public sealed class ControllerSettings
{
    public string DeviceKey { get; set; } = "";
    public bool AlcEnabled { get; set; }
    public int AdsSensitivity { get; set; } = 3;
    public PadCurve Curve { get; set; } = PadCurve.Classic;
    public double Deadzone { get; set; } = .05;
    public PadAimMode AimMode { get; set; } = PadAimMode.AlwaysAds;
    public double[] OpticAds { get; set; } = [1, 1, 1, 1];
    public bool PerOpticEnabled { get; set; } = true;
    public double AlcDeadzone { get; set; } = .05;
    public double OuterThreshold { get; set; } = .03;
    public double ResponseCurve { get; set; } = 0;
    public double HipYaw { get; set; } = 240;
    public double HipPitch { get; set; } = 200;
    public double HipExtraYaw { get; set; }
    public double HipExtraPitch { get; set; }
    public double HipRampTime { get; set; }
    public double HipRampDelay { get; set; }
    public double AdsYaw { get; set; } = 130;
    public double AdsPitch { get; set; } = 110;
    public double AdsExtraYaw { get; set; }
    public double AdsExtraPitch { get; set; }
    public double AdsRampTime { get; set; }
    public double AdsRampDelay { get; set; }
    public Dictionary<string, PadMapping> Mappings { get; set; } = [];
    public void Validate()
    {
        static bool In(double v, double lo, double hi) => double.IsFinite(v) && v >= lo && v <= hi;
        if (AdsSensitivity < 1 || AdsSensitivity > 8 || !Enum.IsDefined(Curve) || !Enum.IsDefined(AimMode)
            || !In(Deadzone, 0, .5) || !In(AlcDeadzone, 0, .5) || !In(OuterThreshold, .01, .3) || !In(ResponseCurve, 0, 30)
            || new[] { HipYaw, HipPitch, AdsYaw, AdsPitch }.Any(v => !In(v, 0, 500))
            || new[] { HipExtraYaw, HipExtraPitch, AdsExtraYaw, AdsExtraPitch }.Any(v => !In(v, 0, 250))
            || new[] { HipRampTime, HipRampDelay, AdsRampTime, AdsRampDelay }.Any(v => !In(v, 0, 1))
            || OpticAds is null || OpticAds.Length != 4 || OpticAds.Any(v => !In(v, .2, 10))
            || Mappings is null || Mappings.Count > 200)
            throw new InvalidDataException("手柄参数超出允许范围。");
        foreach (var mapping in Mappings.Values) mapping.Validate();
    }
}

public sealed class ControllerMotion
{
    private static readonly double[] AdsRates = [60, 90, 130, 180, 240, 300, 360, 420];
    private double outerTime;
    private bool previousAds;
    public void Reset() { outerTime = 0; previousAds = false; }
    public static Point Shape(Point raw, double deadzone, double outerThreshold, double exponent)
    {
        double magnitude = Math.Sqrt(raw.X * raw.X + raw.Y * raw.Y);
        if (magnitude <= deadzone || magnitude < 1e-9) return new Point();
        double active = Math.Clamp((magnitude - deadzone) / (1 - outerThreshold - deadzone), 0, 1);
        double shaped = Math.Pow(active, exponent);
        return new Point(raw.X / magnitude * shaped, raw.Y / magnitude * shaped);
    }
    public static double Exponent(ControllerSettings settings) => settings.AlcEnabled ? 1 + settings.ResponseCurve / 8 : settings.Curve switch
    {
        PadCurve.Classic => 1.8, PadCurve.Steady => 1.4, PadCurve.FineAim => 2.4,
        PadCurve.HighVelocity => .75, _ => 1
    };
    public static double RampIntegral(double seconds, double delay, double ramp)
    {
        double t = Math.Max(0, seconds - delay);
        return ramp <= 0 ? t : t < ramp ? t * t / (2 * ramp) : t - ramp / 2;
    }
    public Point Integrate(Point raw, double seconds, bool ads, int optic, ControllerSettings settings)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > .25 || !double.IsFinite(raw.X) || !double.IsFinite(raw.Y))
            throw new InvalidDataException("手柄输入时间或数值无效。");
        if (ads != previousAds) { outerTime = 0; previousAds = ads; }
        double deadzone = settings.AlcEnabled ? settings.AlcDeadzone : settings.Deadzone;
        double outer = settings.AlcEnabled ? settings.OuterThreshold : .03;
        Point shaped = Shape(raw, deadzone, outer, Exponent(settings));
        // These mappings are explicitly a training approximation, not extracted Apex runtime equations.
        double yaw = settings.AlcEnabled ? ads ? settings.AdsYaw : settings.HipYaw : ads ? AdsRates[settings.AdsSensitivity - 1] : 240;
        double pitch = settings.AlcEnabled ? ads ? settings.AdsPitch : settings.HipPitch : ads ? AdsRates[settings.AdsSensitivity - 1] * .85 : 200;
        double multiplier = ads && settings.PerOpticEnabled ? settings.OpticAds[optic - 1] : 1;
        double x = shaped.X * yaw * seconds, y = shaped.Y * pitch * seconds;
        bool atOuter = Math.Sqrt(raw.X * raw.X + raw.Y * raw.Y) >= 1 - outer;
        if (settings.AlcEnabled && atOuter)
        {
            double time = ads ? settings.AdsRampTime : settings.HipRampTime;
            double delay = ads ? settings.AdsRampDelay : settings.HipRampDelay;
            double rampSeconds = RampIntegral(outerTime + seconds, delay, time) - RampIntegral(outerTime, delay, time);
            x += shaped.X * (ads ? settings.AdsExtraYaw : settings.HipExtraYaw) * rampSeconds;
            y += shaped.Y * (ads ? settings.AdsExtraPitch : settings.HipExtraPitch) * rampSeconds;
            outerTime += seconds;
        }
        else outerTime = 0;
        return new Point(x * multiplier, y * multiplier);
    }
}

public sealed class FireLatch
{
    // Fixed trigger points, deliberately not user-adjustable.
    public const double Press = .2, Release = .12;
    private bool armed, down;
    public void Reset() { armed = down = false; }
    public int Observe(double value, bool eligible)
    {
        if (!eligible) { Reset(); return 0; }
        if (value <= Release)
        {
            bool released = down; down = false; armed = true;
            return released ? -1 : 0;
        }
        if (value >= Press && armed && !down) { down = true; armed = false; return 1; }
        return 0;
    }
}

public sealed class PadRing(int capacity = 32768)
{
    private readonly PadFrame[] frames = new PadFrame[capacity];
    private readonly object gate = new();
    private int read, write, count;
    private long dropped;
    public long Dropped => Interlocked.Read(ref dropped);
    public bool Enqueue(PadFrame frame)
    {
        lock (gate)
        {
            if (count == frames.Length) { Interlocked.Increment(ref dropped); return false; }
            frames[write] = frame; write = (write + 1) % frames.Length; count++; return true;
        }
    }
    public bool TryDequeue(out PadFrame frame)
    {
        lock (gate)
        {
            if (count == 0) { frame = default; return false; }
            frame = frames[read]; read = (read + 1) % frames.Length; count--; return true;
        }
    }
    public void Clear() { lock (gate) { read = write = count = 0; } }
}

public sealed class ReportMeter
{
    private readonly object gate = new();
    private readonly double[] times = new double[16000];
    private int head, count;
    public long Total { get; private set; }
    public void Add(double timestamp)
    {
        lock (gate) { times[head] = timestamp; head = (head + 1) % times.Length; count = Math.Min(count + 1, times.Length); Total++; }
    }
    public (double Rate, double MedianMs, double P95Ms, int Reports) Snapshot(double now)
    {
        lock (gate)
        {
            var recent = new List<double>();
            for (int i = 0; i < count; i++)
            {
                double t = times[(head - count + i + times.Length) % times.Length];
                if (t >= now - 1 && t <= now) recent.Add(t);
            }
            if (recent.Count < 2) return (0, 0, 0, recent.Count);
            double span = recent[^1] - recent[0];
            var intervals = recent.Zip(recent.Skip(1), (a,b) => Math.Max(0, (b-a)*1000)).Order().ToArray();
            return (span > 0 ? (recent.Count-1) / span : 0, intervals[intervals.Length / 2], intervals[(int)((intervals.Length-1)*.95)], recent.Count);
        }
    }
}
