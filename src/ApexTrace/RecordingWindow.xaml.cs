using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace ApexTrace;

public partial class RecordingWindow : Window
{
    private readonly WeaponProfile profile;
    private readonly double volume;
    private readonly AudioEngine preview = new();
    private OutputRecorder? recorder;
    private CancellationTokenSource? cancellation;
    private short[] raw = [];
    private bool closed;
    private string deviceName = "导入的 WAV";
    public RecordingWindow(WeaponProfile profile, double volume)
    {
        InitializeComponent(); this.profile = profile; this.volume = volume;
        if (Application.Current?.MainWindow is FrameworkElement main)
            foreach (Type type in new[] { typeof(System.Windows.Controls.Button), typeof(System.Windows.Controls.TextBox), typeof(System.Windows.Controls.ComboBox), typeof(System.Windows.Controls.ComboBoxItem) })
                if (main.TryFindResource(type) is Style style) Resources[type] = style;
        TitleLabel.Text = profile.Name + " · 游戏内实录";
        try
        {
            DeviceBox.ItemsSource = OutputRecorder.Devices(); DeviceBox.SelectedIndex = 0;
            if (DeviceBox.SelectedItem == null) { RecordButton.IsEnabled = false; CaptureStatus.Text = "没有可用输出设备；仍可导入已有 WAV。"; }
        }
        catch (Exception e) { CaptureStatus.Text = "设备初始化失败：" + e.Message; RecordButton.IsEnabled = false; }
        RecordButton.Click += async (_, _) => await Record();
        StopButton.Click += (_, _) => { recorder?.Stop(); preview.Stop(); };
        DetectButton.Click += (_, _) => Suggest();
        PreviewButton.Click += (_, _) => Preview();
        SaveButton.Click += (_, _) => Save();
        ImportWaveButton.Click += (_, _) => Import();
        StartBox.LostKeyboardFocus += (_, _) => Draw(); EndBox.LostKeyboardFocus += (_, _) => Draw();
        WaveCanvas.SizeChanged += (_, _) => Draw();
        Closing += (_, _) => { closed = true; cancellation?.Cancel(); recorder?.Dispose(); recorder = null; preview.Dispose(); };
    }
    private async Task Record()
    {
        if (DeviceBox.SelectedItem is not OutputDevice selected) return;
        preview.Stop(); raw = []; Draw(); SetBusy(true); StopButton.IsEnabled = false;
        cancellation?.Dispose(); cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        try
        {
            for (int i = 5; i > 0; i--)
            {
                CaptureStatus.Text = $"{i} 秒后开始录制。请切回训练场，约 6 秒后开枪。";
                await Task.Delay(1000, token);
            }
            recorder = new OutputRecorder(); deviceName = selected.Name;
            Task<short[]> result = recorder.StartAsync(selected.Id);
            StopButton.IsEnabled = true;
            for (int i = 15; i > 0 && !result.IsCompleted; i--)
            {
                CaptureStatus.Text = $"正在录制扬声器输出 · 最多还剩 {i} 秒。请只打一整梭。";
                await Task.WhenAny(result, Task.Delay(1000, token));
                token.ThrowIfCancellationRequested();
            }
            recorder.Stop();
            raw = await result.WaitAsync(TimeSpan.FromSeconds(4), token);
            if (raw.Length == 0 || raw.All(v => Math.Abs((int)v) < 20))
                throw new IOException("没有录到有效声音。请选择与 Apex 一致的输出设备后重试。");
            string original = System.IO.Path.Combine(GameRecording.Folder, "raw", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + profile.Id + ".wav");
            GameRecording.WriteWave(original, raw);
            Suggest();
            CaptureStatus.Text = $"录制完成（{raw.Length / (2.0 * AudioPlan.SampleRate):F2} 秒）。请试听并调整起点，确认后保存。原始录音已保留在 recordings/raw。";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (!closed) CaptureStatus.Text = "录制未完成：" + e.Message; }
        finally
        {
            recorder?.Dispose(); recorder = null;
            if (!closed) { SetBusy(false); Draw(); }
        }
    }
    private void SetBusy(bool busy)
    {
        RecordButton.IsEnabled = !busy && DeviceBox.SelectedItem != null;
        ImportWaveButton.IsEnabled = DeviceBox.IsEnabled = !busy;
        SaveButton.IsEnabled = PreviewButton.IsEnabled = DetectButton.IsEnabled = !busy && raw.Length > 0;
        StopButton.IsEnabled = preview.IsPlaying;
    }
    private (double Start, double End) Bounds() => (double.Parse(StartBox.Text, CultureInfo.InvariantCulture), double.Parse(EndBox.Text, CultureInfo.InvariantCulture));
    private void Suggest()
    {
        if (raw.Length == 0) return;
        double start = GameRecording.SuggestStart(raw);
        double end = Math.Min(raw.Length / (2.0 * AudioPlan.SampleRate), start + new ShotTimeline(profile).Duration - profile.ChargeTime + 2);
        StartBox.Text = start.ToString("F3", CultureInfo.InvariantCulture); EndBox.Text = end.ToString("F3", CultureInfo.InvariantCulture);
        Draw();
    }
    private void Preview()
    {
        try
        {
            var bounds = Bounds(); var trimmed = GameRecording.Trim(raw, bounds.Start, bounds.End);
            if (!preview.PlayPreview(trimmed, volume)) throw new IOException(preview.Error);
            StopButton.IsEnabled = true;
            CaptureStatus.Text = "正在试听实录原声。确认音色和起止时间后，可保存用于这把枪。";
        }
        catch (Exception e) { CaptureStatus.Text = "无法试听：" + e.Message; }
    }
    private void Save()
    {
        try
        {
            var bounds = Bounds(); GameRecording.Save(profile, raw, bounds.Start, bounds.End, deviceName);
            DialogResult = true;
        }
        catch (Exception e) { CaptureStatus.Text = "未保存：" + e.Message; }
    }
    private void Import()
    {
        var picker = new OpenFileDialog { Filter = "48kHz / 16bit / 立体声 WAV (*.wav)|*.wav", Title = "导入这一把枪的完整一梭实录" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            raw = AudioPlan.LoadWave(picker.FileName);
            deviceName = "用户导入 · " + System.IO.Path.GetFileName(picker.FileName);
            Suggest(); SetBusy(false); CaptureStatus.Text = "已导入。请裁剪到第一发之前，保留完整一梭及尾音，再试听保存。";
        }
        catch (Exception e) { CaptureStatus.Text = "导入失败：" + e.Message; }
    }
    private void Draw()
    {
        WaveCanvas.Children.Clear();
        if (raw.Length == 0 || WaveCanvas.ActualWidth < 2) return;
        double w = WaveCanvas.ActualWidth, h = WaveCanvas.ActualHeight, duration = raw.Length / (2.0 * AudioPlan.SampleRate);
        int columns = (int)Math.Min(700, w);
        var color = new SolidColorBrush(Color.FromRgb(93, 190, 174));
        for (int x = 0; x < columns; x++)
        {
            int first = x * raw.Length / columns, last = (x + 1) * raw.Length / columns;
            int peak = 0; for (int i = first; i < last; i++) peak = Math.Max(peak, Math.Abs((int)raw[i]));
            double amplitude = peak / 32768.0 * h * .47;
            WaveCanvas.Children.Add(new Line { X1 = x * w / columns, X2 = x * w / columns, Y1 = h / 2 - amplitude, Y2 = h / 2 + amplitude, Stroke = color, StrokeThickness = 1 });
        }
        try
        {
            var bounds = Bounds();
            foreach (double time in new[] { bounds.Start, bounds.End })
                WaveCanvas.Children.Add(new Line { X1 = time / duration * w, X2 = time / duration * w, Y1 = 0, Y2 = h, Stroke = Brushes.Orange, StrokeThickness = 2 });
        }
        catch { }
    }
}
