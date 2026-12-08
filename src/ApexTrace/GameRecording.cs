using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ApexTrace;

public sealed record OutputDevice(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class OutputRecorder : IDisposable
{
    private WasapiLoopbackCapture? capture;
    private WasapiOut? silentOutput;
    private MMDevice? device;
    private MemoryStream? stream;
    private readonly object gate = new();
    private TaskCompletionSource<short[]>? completion;
    public bool IsRecording => capture != null;

    public static List<OutputDevice> Devices()
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = new List<OutputDevice>();
        using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        foreach (var item in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            devices.Add(new OutputDevice(item.ID, (item.ID == defaultDevice.ID ? "默认 · " : "") + item.FriendlyName));
            item.Dispose();
        }
        return devices.OrderByDescending(d => d.Name.StartsWith("默认")).ToList();
    }

    public Task<short[]> StartAsync(string deviceId)
    {
        if (capture != null) throw new InvalidOperationException("录制已开始。");
        using var enumerator = new MMDeviceEnumerator();
        device = enumerator.GetDevice(deviceId);
        stream = new MemoryStream();
        completion = new TaskCompletionSource<short[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        capture = new WasapiLoopbackCapture(device) { WaveFormat = new WaveFormat(AudioPlan.SampleRate, 16, 2) };
        capture.DataAvailable += (_, e) =>
        {
            lock (gate)
            {
                if (stream != null && stream.Length + e.BytesRecorded <= AudioPlan.SampleRate * 4 * 20)
                    stream.Write(e.Buffer, 0, e.BytesRecorded);
            }
        };
        capture.RecordingStopped += (_, e) =>
        {
            short[] samples;
            lock (gate)
            {
                byte[] bytes = stream?.ToArray() ?? [];
                samples = new short[bytes.Length / 2];
                Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 2);
            }
            if (e.Exception != null) completion?.TrySetException(e.Exception);
            else completion?.TrySetResult(samples);
        };
        try
        {
            // A silent render stream keeps timestamps/silence intact when the game is quiet.
            silentOutput = new WasapiOut(device, AudioClientShareMode.Shared, false, 50);
            silentOutput.Init(new SilenceProvider(new WaveFormat(AudioPlan.SampleRate, 16, 2)));
            silentOutput.Play();
            capture.StartRecording();
            return completion.Task;
        }
        catch { Dispose(); throw; }
    }
    public void Stop() => capture?.StopRecording();
    public void Dispose()
    {
        capture?.StopRecording();
        capture?.Dispose(); capture = null;
        silentOutput?.Stop(); silentOutput?.Dispose(); silentOutput = null;
        device?.Dispose(); device = null;
        lock (gate) { stream?.Dispose(); stream = null; }
    }
}

public sealed record RecordingMetadata(string WeaponId, string WeaponName, int Rounds, double FiringDuration,
    string DeviceName, DateTime RecordedAt, double TrimStart, double TrimEnd, string Sha256);

public static class GameRecording
{
    private static readonly Dictionary<string, short[]> pacedCache = [];
    private static string Key(WeaponProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Id) || profile.Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new InvalidDataException("武器标识无效。");
        return profile.Id;
    }
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "recordings");
    public static string PathFor(WeaponProfile profile, string? folder = null) => Path.Combine(folder ?? Folder, Key(profile) + ".wav");
    public static bool Exists(WeaponProfile profile, string? folder = null) => File.Exists(PathFor(profile, folder));
    public static void WriteWave(string path, short[] samples)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new WaveFileWriter(path, new WaveFormat(AudioPlan.SampleRate, 16, 2));
        writer.WriteSamples(samples, 0, samples.Length);
    }
    public static short[] Trim(short[] raw, double start, double end)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start
            || end > raw.Length / (2.0 * AudioPlan.SampleRate) + 1.0 / AudioPlan.SampleRate)
            throw new InvalidDataException("裁剪时间超出录音范围。");
        int first = Math.Clamp((int)Math.Round(start * AudioPlan.SampleRate), 0, raw.Length / 2);
        int last = Math.Clamp((int)Math.Round(end * AudioPlan.SampleRate), first, raw.Length / 2);
        return raw[(first * 2)..(last * 2)];
    }
    public static double SuggestStart(short[] raw)
    {
        if (raw.Length < 2) return 0;
        double peak = raw.Max(v => Math.Abs((int)v)) / 32768.0;
        if (peak < .001) return 0;
        double threshold = Math.Max(.01, peak * .23);
        for (int frame = 0; frame < raw.Length / 2; frame++)
            if (Math.Max(Math.Abs((int)raw[frame * 2]), Math.Abs((int)raw[frame * 2 + 1])) / 32768.0 >= threshold)
                return Math.Max(0, frame / (double)AudioPlan.SampleRate - .008);
        return 0;
    }
    public static void Save(WeaponProfile profile, short[] raw, double start, double end, string deviceName, string? folder = null)
    {
        var timeline = new ShotTimeline(profile);
        short[] trimmed = Trim(raw, start, end);
        double bodyDuration = timeline.Duration - profile.ChargeTime;
        if (trimmed.Length / (2.0 * AudioPlan.SampleRate) < bodyDuration - .02)
            throw new InvalidDataException($"请保留完整一梭及尾音，至少 {bodyDuration:F2} 秒。");
        if (trimmed.All(v => Math.Abs((int)v) < 20)) throw new InvalidDataException("录音没有可用声音，请检查输出设备。");
        string path = PathFor(profile, folder);
        Directory.CreateDirectory(folder ?? Folder);
        WriteWave(path + ".tmp", trimmed);
        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path + ".tmp")));
        var metadata = new RecordingMetadata(profile.Id, profile.Name, profile.Rounds, timeline.Duration,
            deviceName, DateTime.Now, start, end, hash);
        File.WriteAllText(path + ".json.tmp", JsonSerializer.Serialize(metadata, Storage.Json));
        File.Move(path + ".tmp", path, true);
        File.Move(path + ".json.tmp", path + ".json", true);
        pacedCache.Clear();
    }

    public static AudioPlan? Load(WeaponProfile profile, ShotTimeline timeline, UserSettings settings, bool release = false, string? folder = null)
    {
        if (!settings.UseGameRecording || !Exists(profile, folder)) return null;
        string path = PathFor(profile, folder);
        var metadata = JsonSerializer.Deserialize<RecordingMetadata>(File.ReadAllText(path + ".json"), Storage.Json)
            ?? throw new InvalidDataException("实录来源记录缺失，请重新录制。");
        if (metadata.WeaponId != profile.Id || metadata.Rounds != profile.Rounds || Math.Abs(metadata.FiringDuration - timeline.Duration) > .001)
            throw new InvalidDataException("武器参数已变更，请重新录制这把枪。");
        string cacheKey = path + File.GetLastWriteTimeUtc(path).Ticks + ":" + settings.Speed;
        if (!pacedCache.TryGetValue(cacheKey, out short[]? samples))
        {
            short[] original = AudioPlan.LoadWave(path);
            // 1.00x: copy the captured output exactly. No EQ, synthesis or remixed layers.
            samples = Math.Abs(settings.Speed - 1) < 1e-9 ? original : Pace(original, settings.Speed);
            if (pacedCache.Count > 8) pacedCache.Clear();
            pacedCache[cacheKey] = samples;
        }
        double volume = settings.SoundEnabled ? settings.Volume : 0;
        if (release)
        {
            int tail = Math.Min(samples.Length / 2, (int)Math.Round((timeline.Duration - profile.ChargeTime) / settings.Speed * AudioPlan.SampleRate));
            return new AudioPlan(samples[(tail * 2)..].Select(v => (short)Math.Round(v * volume)).ToArray(), []);
        }
        int charge = (int)Math.Round(profile.ChargeTime / settings.Speed * AudioPlan.SampleRate);
        int minimum = (int)Math.Ceiling(timeline.Duration / settings.Speed * AudioPlan.SampleRate);
        var output = new short[Math.Max(minimum, charge + samples.Length / 2) * 2];
        for (int i = 0; i < samples.Length; i++) output[charge * 2 + i] = (short)Math.Round(samples[i] * volume);
        return new AudioPlan(output, timeline.Segments.Select(s => (int)Math.Round(s.Start / settings.Speed * AudioPlan.SampleRate)).ToArray(), timeline.Duration / settings.Speed);
    }

    public static short[] Pace(short[] input, double speed)
    {
        if (!double.IsFinite(speed) || speed < .25 || speed > 1.5 || input.Length % 2 != 0)
            throw new InvalidDataException("实录变速参数无效。");
        if (Math.Abs(speed - 1) < 1e-9) return (short[])input.Clone();
        int sourceFrames = input.Length / 2, frames = (int)Math.Ceiling(sourceFrames / speed);
        const int window = 1024, hop = 256, search = 192;
        if (sourceFrames < window) throw new InvalidDataException("录音太短。");
        var sum = new double[(frames + window) * 2]; var weights = new double[frames + window];
        var hann = Enumerable.Range(0, window).Select(i => .5 - .5 * Math.Cos(2 * Math.PI * i / (window - 1))).ToArray();
        int previous = 0;
        for (int at = 0; at < frames; at += hop)
        {
            int desired = Math.Clamp((int)Math.Round(at * speed), 0, sourceFrames - window), selected = desired;
            if (at > 0)
            {
                double best = double.NegativeInfinity;
                for (int d = -search; d <= search; d += 16)
                {
                    int candidate = Math.Clamp(desired + d, 0, sourceFrames - window);
                    double dot = 0, power = 0;
                    for (int j = 0; j < window - hop; j += 8)
                    {
                        double a = input[(previous + hop + j) * 2] + (double)input[(previous + hop + j) * 2 + 1];
                        double b = input[(candidate + j) * 2] + (double)input[(candidate + j) * 2 + 1];
                        dot += a * b; power += b * b;
                    }
                    double score = dot / (Math.Sqrt(power) + 1e-9);
                    if (score > best) { best = score; selected = candidate; }
                }
            }
            for (int j = 0; j < window; j++)
            {
                double w = hann[j]; weights[at + j] += w;
                sum[(at+j)*2] += input[(selected+j)*2] * w;
                sum[(at+j)*2+1] += input[(selected+j)*2+1] * w;
            }
            previous = selected;
        }
        var result = new short[frames * 2];
        for (int frame = 0; frame < frames; frame++)
            for (int ch = 0; ch < 2; ch++) result[frame*2+ch] = (short)Math.Round(Math.Clamp(sum[frame*2+ch] / Math.Max(1e-9, weights[frame]), short.MinValue, short.MaxValue));
        Array.Copy(input, result, Math.Min(512, Math.Min(input.Length, result.Length)));
        return result;
    }
}
