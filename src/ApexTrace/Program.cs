using System.IO;
using System.Text;
using System.Windows;

namespace ApexTrace;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--controller-test"))
        {
            string output = args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault()
                ?? Path.Combine(AppContext.BaseDirectory, "controller-tests.txt");
            try
            {
                string report = ControllerTests.Run(); File.WriteAllText(output, report, Encoding.UTF8);
                return report.Contains("FAIL") ? 1 : 0;
            }
            catch (Exception e) { File.WriteAllText(output, "FAIL " + e, Encoding.UTF8); return 1; }
        }
        if (args.Contains("--controller-check"))
        {
            string output = args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault()
                ?? Path.Combine(AppContext.BaseDirectory, "controller-check.txt");
            try
            {
                using var hub = new ControllerHub();
                var devices = hub.Discover();
                var lines = new List<string> { "SDL 3.4.18: " + (SdlPad.Available ? "available" : SdlPad.Error),
                    "Controller endpoints found: " + devices.Count };
                foreach (var device in devices) lines.Add(device.Name + " | " + device.Backend + " | " + device.Vendor.ToString("X4") + ":" + device.Product.ToString("X4"));
                lines.Add("Physical 8000 Hz input is not certified by enumeration or synthetic tests.");
                if (!string.IsNullOrEmpty(hub.DiscoveryWarning)) lines.Add(hub.DiscoveryWarning);
                File.WriteAllLines(output, lines, Encoding.UTF8);
                return SdlPad.Available ? 0 : 1;
            }
            catch (Exception e) { File.WriteAllText(output, "FAIL " + e, Encoding.UTF8); return 1; }
        }
        if (args.Contains("--capture-check"))
        {
            string output = args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault()
                ?? Path.Combine(AppContext.BaseDirectory, "capture-check.txt");
            try
            {
                var devices = OutputRecorder.Devices();
                if (devices.Count == 0) throw new IOException("没有可用的扬声器输出设备。");
                File.WriteAllText(output, $"PASS {devices.Count} WASAPI render endpoint(s) available. No capture was started; microphone input is never requested.\n", Encoding.UTF8);
                return 0;
            }
            catch (Exception e) { File.WriteAllText(output, "FAIL " + e.Message, Encoding.UTF8); return 1; }
        }
        if (args.Contains("--audio-check"))
        {
            string output = args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault()
                ?? Path.Combine(AppContext.BaseDirectory, "audio-check.txt");
            try
            {
                string weapon = args.SkipWhile(a => a != "--weapon").Skip(1).FirstOrDefault() ?? "r99";
                var profile = Storage.LoadProfiles().First(p => p.Id == weapon);
                var settings = new UserSettings { Volume = .12 };
                using var audio = new AudioEngine();
                audio.Prepare(profile, new ShotTimeline(profile), settings);
                if (!audio.Start()) throw new IOException(audio.Error);
                Thread.Sleep(200); bool a = audio.TryGetPosition(out double first);
                Thread.Sleep(200); bool b = audio.TryGetPosition(out double second);
                if (!a || !b || second <= first || second <= 0) throw new IOException("音频播放时钟未推进。");
                audio.Stop(); if (audio.IsPlaying) throw new IOException("音频停止失败。");
                File.WriteAllText(output, $"PASS Native original-audio playback ({profile.Id}): clock advanced {first:F4}s -> {second:F4}s; stop released the output device.\n", Encoding.UTF8);
                return 0;
            }
            catch (Exception e) { File.WriteAllText(output, "FAIL " + e.Message, Encoding.UTF8); return 1; }
        }
        if (args.Contains("--self-test"))
        {
            string report = SelfTests.Run();
            string output = args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault()
                ?? Path.Combine(AppContext.BaseDirectory, "self-test.txt");
            File.WriteAllText(output, report, Encoding.UTF8);
            return report.Contains("FAIL") ? 1 : 0;
        }
        var app = new Application();
        app.DispatcherUnhandledException += (_, e) =>
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "error.log"), e.Exception.ToString());
            MessageBox.Show("程序发生错误，详情已保存至程序目录的 error.log。\n" + e.Exception.Message,
                "apexrecoilcontrol", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
            app.Shutdown(1);
        };
        app.Run(new MainWindow());
        return 0;
    }
}
