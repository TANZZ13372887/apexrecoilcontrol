using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace ApexTrace;

public sealed class RecoilPoint
{
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class WeaponProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Version { get; set; } = "";
    public string Source { get; set; } = "";
    public string Note { get; set; } = "";
    public string MagazineLabel { get; set; } = "自定义弹数";
    public string MagazineSource { get; set; } = "";
    public int EstimatedFromShot { get; set; }
    public string SoundKey { get; set; } = "";
    public double ChargeTime { get; set; }
    public double MaxRps { get; set; }
    public double SpinUpSeconds { get; set; }
    public int Rounds { get; set; }
    public double Rps { get; set; }
    public int Burst { get; set; }
    public double BurstDelay { get; set; }
    public double HotBurstDelay { get; set; }
    public double HeatPerShot { get; set; }
    public double FullHeatBurstDelay { get; set; } = -1;
    public List<RecoilPoint> Points { get; set; } = [];
    public override string ToString() => Mode.Length == 0 ? Name : Name + " · " + Mode;

    public void Validate()
    {
        Mode ??= ""; SoundKey ??= ""; Version ??= ""; Note ??= "";
        if (string.IsNullOrWhiteSpace(Name) || Rounds < 1 || Rounds > 300 || !double.IsFinite(Rps) || Rps <= 0 || Rps > 100
            || Burst < 0 || !double.IsFinite(BurstDelay) || BurstDelay < 0 || BurstDelay > 5
            || !double.IsFinite(HotBurstDelay) || HotBurstDelay < 0 || HotBurstDelay > 5
            || !double.IsFinite(HeatPerShot) || HeatPerShot < 0 || HeatPerShot > 1
            || !double.IsFinite(FullHeatBurstDelay) || FullHeatBurstDelay < -1 || FullHeatBurstDelay > 5
            || Points is null || Points.Count < Rounds + 1 || Points.Count > 1000 || EstimatedFromShot < 0 || EstimatedFromShot > Rounds
            || !double.IsFinite(ChargeTime) || ChargeTime < 0 || ChargeTime > 10
            || !double.IsFinite(MaxRps) || MaxRps < 0 || MaxRps > 100
            || !double.IsFinite(SpinUpSeconds) || SpinUpSeconds < 0 || SpinUpSeconds > 10
            || (SpinUpSeconds > 0 && MaxRps < Rps)
            || SoundKey.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new InvalidDataException("轨迹长度、弹数或射击节奏参数无效。");
        if (Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) || Math.Abs(p.X) > 85 || Math.Abs(p.Y) > 85))
            throw new InvalidDataException("角度须为有限数值，且范围在 ±85° 内。");
        if (Math.Abs(Points[0].X) > 0.000001 || Math.Abs(Points[0].Y) > 0.000001)
            throw new InvalidDataException("轨迹第一个点须为原点 (0, 0)。");
    }
}

public sealed class UserSettings
{
    public bool DarkMode { get; set; }
    public string Weapon { get; set; } = "r99";
    public int Optic { get; set; } = 1;
    public double Fov { get; set; } = 110;
    public double Dpi { get; set; } = 1600;
    public double Sensitivity { get; set; } = 0.6;
    public double[] Ads { get; set; } = [1, 1, 1, 1];
    public double Calibration { get; set; } = 1;
    public double Aspect { get; set; } = 16.0 / 9;
    public double Speed { get; set; } = 1;
    public double DisplayZoom { get; set; } = 6;
    public bool SoundEnabled { get; set; } = true;
    public bool UseGameRecording { get; set; } = true;
    public double Volume { get; set; } = .35;
    public string InputMode { get; set; } = "Mouse";
    public ControllerSettings Controller { get; set; } = new();
    public string TrajectoryColor { get; set; } = TracePalette.DefaultTrajectory;
    public string GuidePointColor { get; set; } = TracePalette.DefaultGuide;

    public void Validate()
    {
        static bool In(double v, double lo, double hi) => double.IsFinite(v) && v >= lo && v <= hi;
        Controller ??= new ControllerSettings();
        Controller.Validate();
        TrajectoryColor = TracePalette.Normalize(TrajectoryColor);
        GuidePointColor = TracePalette.Normalize(GuidePointColor);
        if (InputMode != "Mouse" && InputMode != "Controller") throw new InvalidDataException("输入模式无效。");
        if (Optic < 1 || Optic > 4 || !In(Fov, 70, 120) || !In(Dpi, 100, 32000)
            || !In(Sensitivity, .05, 20) || Ads is null || Ads.Length != 4 || Ads.Any(v => !In(v, .1, 10))
            || !In(Calibration, .1, 5) || !In(Aspect, 1, 4) || !In(Speed, .25, 1.5) || !In(DisplayZoom, .5, 20) || !In(Volume, 0, 1))
            throw new InvalidDataException("设置超出允许范围，请检查输入数值。");
    }
}

public static class InputModel
{
    // Reference optic FOVs are from the source weapon VDF. The runtime ADS
    // scaling is an explicitly approximate focal-length model, with calibration.
    private static readonly double[] OpticFovs = [60, 38.590698, 26.2756, 19.858299];
    public const double BaseYaw = .022;
    public static double AdsFov(UserSettings s) => Math.Clamp(OpticFovs[s.Optic - 1] * s.Fov / 70, 1, 160);
    public static double Radians(double d) => d * Math.PI / 180;
    public static double DegreesPerCount(UserSettings s)
        => BaseYaw * s.Sensitivity * s.Ads[s.Optic - 1] * s.Calibration
            * Math.Tan(Radians(AdsFov(s) / 2)) / Math.Tan(Radians(s.Fov / 2));
    public static double FocalLength(UserSettings s, double width, bool ads = true)
        => width / (2 * Math.Tan(Radians((ads ? AdsFov(s) : s.Fov) / 2)) * s.Aspect / (4.0 / 3));
    public static Point Project(Point angle, double focal) => new(
        focal * Math.Tan(Radians(Math.Clamp(angle.X, -85, 85))),
        focal * Math.Tan(Radians(Math.Clamp(angle.Y, -85, 85))));
}

public sealed class PlotLayout
{
    public double Scale { get; }
    public Point Origin { get; }
    public double Focal { get; }
    public PlotLayout(ShotTimeline timeline, UserSettings settings, double width, double height, bool ads = true)
    {
        Focal = InputModel.FocalLength(settings, Math.Max(300, width), ads);
        var points = timeline.FullPath.Select(p => InputModel.Project(p, Focal)).ToArray();
        double minX = points.Min(p => p.X), maxX = points.Max(p => p.X), minY = points.Min(p => p.Y), maxY = points.Max(p => p.Y);
        Scale = Math.Min(settings.DisplayZoom, Math.Min(Math.Max(10, width - 210) / Math.Max(1, maxX - minX), Math.Max(10, height - 190) / Math.Max(1, maxY - minY)));
        Origin = new Point(width / 2 - (minX + maxX) / 2 * Scale, height / 2 - (minY + maxY) / 2 * Scale);
    }
    public Point Map(Point angle)
    {
        var p = InputModel.Project(angle, Focal);
        return new Point(Origin.X + p.X * Scale, Origin.Y + p.Y * Scale);
    }
}

public readonly record struct Segment(double Start, double End, Point From, Point To, int Shot);

public sealed class ShotTimeline
{
    public List<Segment> Segments { get; } = [];
    public List<Point> FullPath { get; } = [new Point(0, 0)];
    public double Duration => Segments[^1].End;
    public int Rounds => Segments.Count;
    public int EstimatedFromShot { get; }

    public ShotTimeline(WeaponProfile p)
    {
        p.Validate();
        EstimatedFromShot = p.EstimatedFromShot;
        double time = p.ChargeTime;
        double ShotTime(int count)
        {
            if (p.SpinUpSeconds <= 0 || p.MaxRps <= p.Rps) return count / p.Rps;
            double acceleration = (p.MaxRps - p.Rps) / p.SpinUpSeconds;
            double rampShots = (p.Rps + p.MaxRps) / 2 * p.SpinUpSeconds;
            return count <= rampShots ? (Math.Sqrt(p.Rps * p.Rps + 2 * acceleration * count) - p.Rps) / acceleration
                : p.SpinUpSeconds + (count - rampShots) / p.MaxRps;
        }
        for (int i = 1; i <= p.Rounds; i++)
        {
            if (p.Burst > 0 && i > 1 && (i - 1) % p.Burst == 0)
            {
                double heat = Math.Clamp((i - 1) * p.HeatPerShot, 0, 1);
                time += heat >= 1 && p.FullHeatBurstDelay >= 0
                    ? p.FullHeatBurstDelay : p.BurstDelay + (p.HotBurstDelay - p.BurstDelay) * heat;
            }
            // Source X is recoil yaw; screen Y grows downward. Reverse yaw and
            // pitch so the displayed path is the physical compensation motion.
            Point to = new(-p.Points[i].X, p.Points[i].Y);
            double interval = ShotTime(i) - ShotTime(i - 1);
            Segments.Add(new Segment(time, time + interval, FullPath[^1], to, i));
            FullPath.Add(to);
            time += interval;
        }
    }

    public (Point Position, int Shot) At(double time)
    {
        if (time <= 0) return (FullPath[0], 0);
        foreach (Segment s in Segments)
        {
            if (time < s.Start) return (s.From, s.Shot - 1);
            if (time <= s.End)
            {
                double f = (time - s.Start) / (s.End - s.Start);
                return (new Point(s.From.X + (s.To.X - s.From.X) * f, s.From.Y + (s.To.Y - s.From.Y) * f), s.Shot);
            }
        }
        return (FullPath[^1], Rounds);
    }
}

public enum RunMode { Ready, Practice, Demo, Finished, Stopped }
public readonly record struct TraceSample(double Time, Point User, Point Guide, double Error);

public sealed class TraceSession
{
    public RunMode Mode { get; private set; } = RunMode.Ready;
    public ShotTimeline Timeline { get; private set; }
    public UserSettings Settings { get; private set; }
    public Point User { get; private set; }
    public Point Guide { get; private set; }
    public double Time { get; private set; }
    public int Shot { get; private set; }
    public List<TraceSample> Samples { get; } = [];
    public double MeanError => Samples.Count == 0 ? 0 : Samples.Average(s => s.Error);
    public bool IsAds { get; set; } = true;
    public double CurrentError => (User - Guide).Length;
    public bool Running => Mode is RunMode.Practice or RunMode.Demo;

    public TraceSession(WeaponProfile p, UserSettings s) { Timeline = new(p); Settings = s; }
    public void Configure(WeaponProfile p, UserSettings s)
    {
        Timeline = new(p); Settings = s; Reset();
    }
    public void Reset()
    {
        Mode = RunMode.Ready; User = Guide = new Point(); Time = 0; Shot = 0; Samples.Clear();
    }
    public void Start(bool demo)
    {
        Reset(); Mode = demo ? RunMode.Demo : RunMode.Practice;
    }
    public void Move(int dx, int dy)
    {
        if (Mode != RunMode.Practice) return;
        double k = InputModel.DegreesPerCount(Settings);
        User = new Point(User.X + dx * k, User.Y + dy * k);
    }
    public void MoveAngle(Point delta)
    {
        if (Mode != RunMode.Practice || !double.IsFinite(delta.X) || !double.IsFinite(delta.Y)) return;
        User = new Point(Math.Clamp(User.X + delta.X, -10000, 10000), Math.Clamp(User.Y + delta.Y, -10000, 10000));
    }
    public void Update(double wallSeconds)
    {
        if (!Running) return;
        Time = Math.Clamp(wallSeconds * Settings.Speed, 0, Timeline.Duration);
        (Guide, Shot) = Timeline.At(Time);
        if (Mode == RunMode.Practice && (Samples.Count == 0 || Time - Samples[^1].Time >= 1.0 / 240 || Time == Timeline.Duration))
            Samples.Add(new TraceSample(Time, User, Guide, CurrentError));
        if (Time >= Timeline.Duration) Mode = RunMode.Finished;
    }
    public void Stop() { if (Running) Mode = RunMode.Stopped; }
}

public static class Storage
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    public static List<WeaponProfile> LoadProfiles()
    {
        var profiles = JsonSerializer.Deserialize<List<WeaponProfile>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "weapons.json")), Json)
            ?? throw new InvalidDataException("未找到武器数据。");
        foreach (var p in profiles) p.Validate();
        return profiles;
    }
    public static UserSettings LoadSettings()
    {
        try
        {
            var s = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "settings.json")), Json)!;
            s.Validate(); return s;
        }
        catch { return new UserSettings(); }
    }
    public static void SaveSettings(UserSettings s)
    {
        s.Validate();
        string path = Path.Combine(AppContext.BaseDirectory, "settings.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(s, Json), Encoding.UTF8);
        File.Move(path + ".tmp", path, true);
    }
    public static string Csv(TraceSession s, WeaponProfile p)
    {
        var b = new StringBuilder();
        b.AppendLine("# weapon=" + p.Id + ";source_version=" + p.Version);
        b.AppendLine("# settings=" + JsonSerializer.Serialize(s.Settings, new JsonSerializerOptions()));
        b.AppendLine("time_s,mouse_x_deg,mouse_y_deg,guide_x_deg,guide_y_deg,error_deg");
        foreach (var row in s.Samples)
            b.AppendLine(string.Join(",", new[] { row.Time, row.User.X, row.User.Y, row.Guide.X, row.Guide.Y, row.Error }
                .Select(v => v.ToString("F6", CultureInfo.InvariantCulture))));
        return b.ToString();
    }
}
