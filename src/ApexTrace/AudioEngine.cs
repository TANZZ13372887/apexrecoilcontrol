using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ApexTrace;

public sealed record AudioPlan(short[] Samples, int[] ShotFrames, double FiringDuration = 0)
{
    public const int SampleRate = 48000;
    public double Duration => Samples.Length / (2.0 * SampleRate);

    public static short[] LoadShot(string soundKey)
    {
        if (string.IsNullOrEmpty(soundKey) || soundKey.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new InvalidDataException("未指定有效的原版枪声音源。");
        return LoadWave(Path.Combine(AppContext.BaseDirectory, "data", "audio", soundKey + ".wav"));
    }

    public static short[] LoadWave(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length < 44 || bytes.Length > 32 * 1024 * 1024
            || System.Text.Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF"
            || System.Text.Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
            throw new InvalidDataException("无效的原版音效 WAV。");
        bool validFormat = false;
        short[]? samples = null;
        for (int pos = 12; pos + 8 <= bytes.Length;)
        {
            string kind = System.Text.Encoding.ASCII.GetString(bytes, pos, 4);
            uint length = BitConverter.ToUInt32(bytes, pos + 4);
            int start = pos + 8;
            if (length > bytes.Length - start) throw new InvalidDataException("WAV 数据被截断。");
            if (kind == "fmt ")
            {
                validFormat = length >= 16 && BitConverter.ToUInt16(bytes, start) == 1
                    && BitConverter.ToUInt16(bytes, start + 2) == 2 && BitConverter.ToUInt32(bytes, start + 4) == SampleRate
                    && BitConverter.ToUInt16(bytes, start + 12) == 4 && BitConverter.ToUInt16(bytes, start + 14) == 16;
            }
            if (kind == "data")
            {
                if (length == 0 || length % 4 != 0) throw new InvalidDataException("无效的立体声采样长度。");
                samples = new short[length / 2];
                Buffer.BlockCopy(bytes, start, samples, 0, (int)length);
            }
            pos = start + (int)length + ((int)length & 1);
        }
        if (!validFormat || samples is null) throw new InvalidDataException("枪声须为 48 kHz / 16 bit / 立体声 PCM WAV。");
        return samples;
    }

    public static AudioPlan? FromEventRecording(WeaponProfile profile, ShotTimeline timeline, UserSettings settings, bool release = false)
    {
        string manifest = Path.Combine(AppContext.BaseDirectory, "data", "audio-sources-v2.json");
        if (!File.Exists(manifest)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
        if (doc.RootElement.GetProperty("schemaVersion").GetInt32() != 2)
            throw new InvalidDataException("原版事件声音清单版本不受支持。");
        if (!doc.RootElement.GetProperty("recordings").TryGetProperty(profile.Id, out var variants)) return null;
        string speed = Math.Round(settings.Speed * 100).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!variants.TryGetProperty(speed, out var entry) || Math.Abs(entry.GetProperty("speed").GetDouble() - settings.Speed) > 1e-8)
            throw new InvalidDataException("当前速度没有对应的原版事件混音。");
        double firing = entry.GetProperty("firingDuration").GetDouble();
        int[] starts = entry.GetProperty("shotFrames").EnumerateArray().Select(v => v.GetInt32()).ToArray();
        if (starts.Length != timeline.Rounds || Math.Abs(firing - timeline.Duration / settings.Speed) > 1.0 / SampleRate)
            return null; // Rebuild playback from individual shots on the updated timeline.
        for (int i = 0; i < starts.Length; i++)
            if (Math.Abs(starts[i] - Math.Round(timeline.Segments[i].Start / settings.Speed * SampleRate)) > 1)
                return null; // Rebuild playback from individual shots on the updated timeline.
        string file = entry.GetProperty(release ? "stopFile" : "file").GetString()!;
        if (Path.GetFileName(file) != file || !file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("无效的原版事件音频文件名。");
        short[] source = LoadWave(Path.Combine(AppContext.BaseDirectory, "data", "audio-v2", file));
        double volume = settings.SoundEnabled ? settings.Volume : 0;
        short[] samples = source.Select(v => (short)Math.Round(v * volume)).ToArray();
        return new AudioPlan(samples, release ? [] : starts, release ? 0 : firing);
    }

    public static AudioPlan Build(ShotTimeline timeline, UserSettings settings, short[] clip)
    {
        settings.Validate();
        double seconds = timeline.Duration / settings.Speed;
        if (!double.IsFinite(seconds) || seconds <= 0 || seconds > 120 || clip.Length == 0 || clip.Length % 2 != 0)
            throw new InvalidDataException("音频时间轴过长或音源无效。");
        int frames = (int)Math.Ceiling(seconds * SampleRate);
        var mix = new float[frames * 2];
        int[] starts = timeline.Segments.Select(s => (int)Math.Round(s.Start / settings.Speed * SampleRate)).ToArray();
        foreach (int frame in starts)
        {
            int offset = frame * 2;
            int count = Math.Min(clip.Length, mix.Length - offset);
            for (int i = 0; i < count; i++) mix[offset + i] += clip[i] / 32768f;
        }
        double peak = mix.Max(v => Math.Abs((double)v));
        double gain = settings.SoundEnabled ? settings.Volume / Math.Max(1, peak) : 0;
        var pcm = new short[mix.Length];
        int fadeFrames = Math.Min(240, frames / 5);
        for (int i = 0; i < mix.Length; i++)
        {
            double fade = i / 2 >= frames - fadeFrames ? (frames - 1 - i / 2) / (double)Math.Max(1, fadeFrames) : 1;
            pcm[i] = (short)Math.Round(Math.Clamp(mix[i] * gain * fade, -1, 1) * 32767);
        }
        return new AudioPlan(pcm, starts, seconds);
    }
}

public sealed class AudioEngine : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint Rate, AverageBytes;
        public ushort Align, Bits, Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint Length, Recorded;
        public UIntPtr User;
        public uint Flags, Loops;
        public IntPtr Next;
        public UIntPtr Reserved;
    }
    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct MediaTime { [FieldOffset(0)] public uint Type; [FieldOffset(4)] public uint Value; }
    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr handle, uint device, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutGetPosition(IntPtr handle, ref MediaTime time, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr handle);
    private readonly Dictionary<string, short[]> clips = [];
    private readonly uint headerSize = (uint)Marshal.SizeOf<WaveHeader>();
    private IntPtr device, dataPointer, headerPointer;
    private AudioPlan? plan, releasePlan, activePlan;
    private double lastPosition;
    public string Error { get; private set; } = "";
    public bool IsPlaying => device != IntPtr.Zero;
    public bool UsesEventMix { get; private set; }
    public bool UsesGameRecording { get; private set; }
    public string RecordingWarning { get; private set; } = "";

    public void Prepare(WeaponProfile profile, ShotTimeline timeline, UserSettings settings)
    {
        Stop(); plan = releasePlan = null; Error = ""; RecordingWarning = ""; UsesEventMix = UsesGameRecording = false;
        if (!settings.SoundEnabled || settings.Volume == 0) return;
        try
        {
            try { plan = GameRecording.Load(profile, timeline, settings); }
            catch (InvalidDataException) { RecordingWarning = "已有实录与当前参数不匹配或不可用，请重新录制。"; }
            if (plan != null)
            {
                releasePlan = GameRecording.Load(profile, timeline, settings, release: true);
                UsesGameRecording = true;
                return;
            }
            plan = AudioPlan.FromEventRecording(profile, timeline, settings);
            if (plan != null)
            {
                releasePlan = AudioPlan.FromEventRecording(profile, timeline, settings, release: true);
                UsesEventMix = true;
                return;
            }
            if (!clips.TryGetValue(profile.SoundKey, out short[]? clip))
                clips[profile.SoundKey] = clip = AudioPlan.LoadShot(profile.SoundKey);
            plan = AudioPlan.Build(timeline, settings, clip);
        }
        catch (Exception e) { Error = e.Message; }
    }
    public bool Start()
    {
        Stop();
        if (plan is null) return false;
        return StartPlan(plan);
    }
    public bool PlayPreview(short[] samples, double volume)
    {
        if (samples.Length == 0 || samples.Length % 2 != 0 || !double.IsFinite(volume) || volume < 0 || volume > 1)
            throw new InvalidDataException("无效的录音试听数据。");
        return StartPlan(new AudioPlan(samples.Select(v => (short)Math.Round(v * volume)).ToArray(), []));
    }
    public void Release()
    {
        bool started = device != IntPtr.Zero && lastPosition > 0;
        Stop();
        if (started && releasePlan is not null && releasePlan.Samples.Length > 0) StartPlan(releasePlan);
    }
    private bool StartPlan(AudioPlan playback)
    {
        Stop(); activePlan = playback;
        try
        {
            var format = new WaveFormat { Tag = 1, Channels = 2, Rate = AudioPlan.SampleRate, AverageBytes = AudioPlan.SampleRate * 4, Align = 4, Bits = 16 };
            uint result = waveOutOpen(out device, uint.MaxValue, ref format, IntPtr.Zero, IntPtr.Zero, 0);
            if (result != 0) throw new IOException("无法打开音频输出设备（" + result + "）。");
            int bytes = playback.Samples.Length * 2;
            dataPointer = Marshal.AllocHGlobal(bytes);
            Marshal.Copy(playback.Samples, 0, dataPointer, playback.Samples.Length);
            headerPointer = Marshal.AllocHGlobal((int)headerSize);
            Marshal.StructureToPtr(new WaveHeader { Data = dataPointer, Length = (uint)bytes }, headerPointer, false);
            result = waveOutPrepareHeader(device, headerPointer, headerSize);
            if (result != 0) throw new IOException("音频缓冲初始化失败（" + result + "）。");
            result = waveOutWrite(device, headerPointer, headerSize);
            if (result != 0) throw new IOException("原版枪声播放失败（" + result + "）。");
            lastPosition = 0; Error = ""; return true;
        }
        catch (Exception e) { Error = e.Message; Stop(); return false; }
    }
    public bool TryGetPosition(out double seconds)
    {
        seconds = 0;
        if (device == IntPtr.Zero || activePlan is null) return false;
        var time = new MediaTime { Type = 2 }; // TIME_SAMPLES
        if (waveOutGetPosition(device, ref time, 12) != 0) return false;
        double position = time.Type switch { 2 => time.Value / (double)AudioPlan.SampleRate, 1 => time.Value / 1000.0, 4 => time.Value / (AudioPlan.SampleRate * 4.0), _ => -1 };
        if (position < 0) return false;
        if ((Marshal.PtrToStructure<WaveHeader>(headerPointer).Flags & 1) != 0) position = activePlan.Duration;
        lastPosition = Math.Max(lastPosition, Math.Min(position, activePlan.Duration));
        seconds = lastPosition; return true;
    }
    public void Stop()
    {
        if (device != IntPtr.Zero)
        {
            waveOutReset(device);
            if (headerPointer != IntPtr.Zero) waveOutUnprepareHeader(device, headerPointer, headerSize);
            waveOutClose(device); device = IntPtr.Zero;
        }
        if (headerPointer != IntPtr.Zero) { Marshal.FreeHGlobal(headerPointer); headerPointer = IntPtr.Zero; }
        if (dataPointer != IntPtr.Zero) { Marshal.FreeHGlobal(dataPointer); dataPointer = IntPtr.Zero; }
        lastPosition = 0; activePlan = null;
    }
    public void Dispose() => Stop();
}
