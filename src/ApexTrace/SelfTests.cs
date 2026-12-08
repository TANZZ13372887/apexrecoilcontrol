using System.Text;
using System.Text.Json;
using System.Windows;
using System.IO;
using System.Security.Cryptography;

namespace ApexTrace;

public static class SelfTests
{
    public static string Run()
    {
        var report = new StringBuilder("apexrecoilcontrol verification\n");
        int passed = 0, failed = 0;
        void Check(string name, Action test)
        {
            try { test(); report.AppendLine("PASS " + name); passed++; }
            catch (Exception e) { report.AppendLine("FAIL " + name + ": " + e.Message); failed++; }
        }
        void Assert(bool condition, string message = "Assertion failed") { if (!condition) throw new Exception(message); }
        void Near(double a, double b, double eps = 1e-9) => Assert(Math.Abs(a - b) < eps, $"{a} != {b}");
        var profiles = Storage.LoadProfiles();
        Check("Ten weapons and every included mode load with complete source points", () =>
        {
            foreach (string id in new[] { "r99", "car", "prowler", "nemesis", "flatline", "havoc", "devotion", "spitfire", "r301", "hemlok" }) Assert(profiles.Any(p => p.Id == id));
            Assert(profiles.All(p => p.Points.Count == p.Rounds + 1));
            Assert(profiles.Count == 13 && profiles.TrueForAll(p => p.Version.Contains("Steam ")));
        });
        Check("Compensation goes down and reverses horizontal recoil", () =>
        {
            foreach (var p in profiles)
            {
                var t = new ShotTimeline(p);
                Near(t.FullPath[1].X, -p.Points[1].X); Near(t.FullPath[1].Y, p.Points[1].Y);
                Assert(t.FullPath[^1].Y > 0);
            }
        });
        Check("Largest equipable Overflowing Magazines are used for every weapon mode", () =>
        {
            var expected = new Dictionary<string, int> { ["r99"] = 33, ["car"] = 36, ["prowler"] = 40,
                ["nemesis"] = 36, ["nemesis_full_energy"] = 36, ["flatline"] = 35,
                ["havoc"] = 35, ["havoc_turbocharger"] = 35, ["devotion"] = 58, ["devotion_turbocharger"] = 58,
                ["spitfire"] = 60, ["r301"] = 37, ["hemlok"] = 36 };
            foreach (var p in profiles.Where(p => expected.ContainsKey(p.Id)))
            {
                Assert(p.Rounds == expected[p.Id]); Assert(p.Points.Count == p.Rounds + 1);
                Assert(p.MagazineLabel == "溢出弹匣（最大容量）");
            }
        });
        Check("Every current pattern, recoil coefficient and loop continuation agrees with the source audit", () =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "weapons.json")));
            var audits = doc.RootElement.EnumerateArray().ToDictionary(entry => entry.GetProperty("Id").GetString()!,
                entry => entry.GetProperty("Audit"));
            foreach (var p in profiles)
            {
                var source = audits[p.Id];
                Assert(p.Version == source.GetProperty("gameVersion").GetString() + " · Steam " + source.GetProperty("steamBuild").GetString());
                Assert(source.GetProperty("weaponExportSha256").GetString()!.Length == 64);
                Assert(source.GetProperty("rounds").GetInt32() == p.Rounds);
                Assert(source.GetProperty("magazineCapacities").GetProperty("corrupted_mag").GetInt32() == p.Rounds);
                Assert(source.GetProperty("magazineCapacities").EnumerateObject().All(v => v.Value.GetInt32() <= p.Rounds));
                Near(source.GetProperty("fireRate").GetDouble(), p.Rps);
                Near(source.GetProperty("chargeTime").GetDouble(), p.ChargeTime);
                var increments = source.GetProperty("increments");
                int count = increments.GetArrayLength(), loop = source.GetProperty("loopOffset").GetInt32();
                double yaw = source.GetProperty("yawBase").GetDouble(), pitch = source.GetProperty("pitchBase").GetDouble();
                double x = 0, y = 0;
                for (int shot = 0; shot < p.Rounds; shot++)
                {
                    int index = shot < count ? shot : loop + (shot - count) % (count - loop);
                    x -= increments[index][0].GetDouble() * yaw;
                    y -= increments[index][1].GetDouble() * pitch;
                    Near(p.Points[shot + 1].X, x, 0.000002);
                    Near(p.Points[shot + 1].Y, y, 0.000002);
                }
            }
        });
        Check("Missing source tails have explicit approximation boundaries", () =>
        {
            var expected = new Dictionary<string, int> { ["r99"] = 31, ["car"] = 30, ["prowler"] = 35,
                ["nemesis"] = 23, ["nemesis_full_energy"] = 23, ["flatline"] = 31,
                ["havoc"] = 0, ["havoc_turbocharger"] = 0, ["devotion"] = 45, ["devotion_turbocharger"] = 45,
                ["spitfire"] = 31, ["r301"] = 29, ["hemlok"] = 21 };
            foreach (var p in profiles)
            {
                Assert(p.EstimatedFromShot == expected[p.Id]);
                Assert(new ShotTimeline(p).EstimatedFromShot == p.EstimatedFromShot);
                if (p.EstimatedFromShot > 0) Assert(p.Note.Contains("近似尾段"));
            }
        });
        Check("R99 33 rounds retain the current 1080 rpm cadence", () => Near(new ShotTimeline(profiles.First(p => p.Id == "r99")).Duration, 33.0 / 18));
        Check("S31 Hemlok uses 36 rounds and automatic three-shot bursts", () =>
        {
            var p = profiles.Single(p => p.Id == "hemlok");
            Assert(p.Name == "汉洛连发步枪");
            Assert(p.Rounds == 36 && p.Burst == 3); Near(p.Rps, 15.5); Near(p.BurstDelay, .25);
            Near(p.Points[1].X, .07); Near(p.Points[1].Y, .59);
            Near(p.Points[20].X, -1.42); Near(p.Points[20].Y, 7.74);
            Assert(p.EstimatedFromShot == 21);
            var t = new ShotTimeline(p); Near(t.Duration, 36 / 15.5 + 11 * .25);
            for (int i = 0; i < 36; i++) Near(t.Segments[i].Start, i / 15.5 + (i / 3) * .25);
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "weapons.json")));
            var source = doc.RootElement.EnumerateArray().Single(entry => entry.GetProperty("Id").GetString() == "hemlok").GetProperty("Audit");
            Assert(source.GetProperty("weaponAsset").GetString() == "mp_weapon_hemlok");
            Assert(source.GetProperty("baseMagazine").GetInt32() == 21);
        });
        Check("Legacy Hemlok sample remains traceable pending S31 timbre calibration", () =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "audio-sources.json")));
            var sound = doc.RootElement.GetProperty("sounds").GetProperty("hemlok");
            Assert(sound.GetProperty("sourceAsset").GetString() == "weapon_hemlok_elite_loop_core_1p_6ch");
            var samples = AudioPlan.LoadShot("hemlok");
            Near(samples.Length / (2.0 * AudioPlan.SampleRate), 1 / 7.7, 1.0 / AudioPlan.SampleRate);
        });
        Check("FOV 120 is accepted and values beyond the new limit are rejected", () =>
        {
            new UserSettings { Fov = 120 }.Validate();
            bool rejected = false; try { new UserSettings { Fov = 121 }.Validate(); } catch { rejected = true; }
            Assert(rejected);
        });
        Check("Havoc charge holds the guide and turbo mode reduces the charge", () =>
        {
            var normal = new ShotTimeline(profiles.First(p => p.Id == "havoc"));
            var turbo = new ShotTimeline(profiles.First(p => p.Id == "havoc_turbocharger"));
            Near(normal.Segments[0].Start, .42); Near(turbo.Segments[0].Start, .01);
            Assert(normal.At(.3).Position == new Point()); Assert(normal.At(.3).Shot == 0);
        });
        Check("Devotion cadence accelerates to its maximum and turbo spins up sooner", () =>
        {
            var normal = new ShotTimeline(profiles.First(p => p.Id == "devotion"));
            var turbo = new ShotTimeline(profiles.First(p => p.Id == "devotion_turbocharger"));
            Assert(normal.Segments[0].End - normal.Segments[0].Start > normal.Segments[^1].End - normal.Segments[^1].Start);
            Near(normal.Segments[^1].End - normal.Segments[^1].Start, 1.0 / 15);
            Near(normal.Duration, 1.5 + (58 - 15) / 15.0); Assert(turbo.Duration < normal.Duration);
        });
        Check("Nemesis cold fire accumulates heat and switches to the source full-heat delay", () =>
        {
            var cold = profiles.Single(p => p.Id == "nemesis");
            var hot = profiles.Single(p => p.Id == "nemesis_full_energy");
            Near(cold.BurstDelay, .31); Near(cold.HotBurstDelay, .19);
            Near(cold.HeatPerShot, .04167); Near(cold.FullHeatBurstDelay, .18); Near(hot.BurstDelay, .18);
            var t = new ShotTimeline(cold);
            Near(t.Segments[4].Start - t.Segments[3].End, .2899984);
            Near(t.Segments[24].Start - t.Segments[23].End, .18);
            Assert(t.Duration > new ShotTimeline(hot).Duration);
        });
        Check("Burst gaps hold the guide still between bursts", () =>
        {
            foreach (var p in profiles.Where(p => p.Burst > 0))
            {
                var t = new ShotTimeline(p);
                var after = t.Segments[p.Burst]; var before = t.Segments[p.Burst - 1];
                Assert(after.Start > before.End);
                var atGap = t.At((after.Start + before.End) / 2);
                Assert((atGap.Position - before.To).Length < 1e-9);
                double gaps = 0;
                for (int i = p.Burst; i < p.Rounds; i += p.Burst)
                {
                    double heat = Math.Clamp(i * p.HeatPerShot, 0, 1);
                    gaps += heat >= 1 && p.FullHeatBurstDelay >= 0 ? p.FullHeatBurstDelay : p.BurstDelay + (p.HotBurstDelay - p.BurstDelay) * heat;
                }
                Near(t.Duration, p.Rounds / p.Rps + gaps);
            }
        });
        Check("Timeline state agrees at 30, 60, 144 and 240 FPS", () =>
        {
            foreach (var p in profiles)
            {
                var timeline = new ShotTimeline(p); double probe = timeline.Duration * .67;
                var expected = timeline.At(probe);
                foreach (int fps in new[] { 30, 60, 144, 240 })
                {
                    var s = new TraceSession(p, new UserSettings()); s.Start(false);
                    for (int i = 0; (double)i / fps < probe; i++) s.Update((double)i / fps);
                    s.Update(probe);
                    Assert((s.Guide - expected.Position).Length < 1e-9); Assert(s.Shot == expected.Shot);
                    s.Update(timeline.Duration + 1); Assert(s.Mode == RunMode.Finished);
                }
            }
        });
        Check("All complete paths fit at minimum and large canvas sizes, every optic/FOV/aspect", () =>
        {
            foreach (var p in profiles)
            foreach (int optic in new[] { 1, 2, 3, 4 })
            foreach (double fov in new[] { 70.0, 90, 110, 120 })
            foreach (double aspect in new[] { 4.0 / 3, 16.0 / 9, 21.0 / 9 })
            foreach (var size in new[] { (W: 570.0, H: 390.0), (W: 1800.0, H: 1100.0) })
            {
                var settings = new UserSettings { Optic = optic, Fov = fov, Aspect = aspect, DisplayZoom = 20 };
                var t = new ShotTimeline(p); var layout = new PlotLayout(t, settings, size.W, size.H);
                foreach (var point in t.FullPath.Select(layout.Map))
                    Assert(point.X >= 104 && point.X <= size.W - 104 && point.Y >= 94 && point.Y <= size.H - 94);
            }
        });
        Check("Raw counts are independent of declared DPI and scale with sensitivity/ADS", () =>
        {
            var a = new UserSettings();
            Near(a.Dpi, 1600); Near(a.Sensitivity, 0.6);
            var b = new UserSettings { Dpi = a.Dpi / 2 };
            Near(InputModel.DegreesPerCount(a), InputModel.DegreesPerCount(b));
            b.Sensitivity = a.Sensitivity * 2; Near(InputModel.DegreesPerCount(b), 2 * InputModel.DegreesPerCount(a));
            b.Sensitivity = a.Sensitivity; b.Ads[0] = 2; Near(InputModel.DegreesPerCount(b), 2 * InputModel.DegreesPerCount(a));
            b.Ads[0] = 1; b.Ads[1] = 5; Near(InputModel.DegreesPerCount(b), InputModel.DegreesPerCount(a));
            b.Optic = 2; a.Optic = 2; Near(InputModel.DegreesPerCount(b), 5 * InputModel.DegreesPerCount(a));
        });
        Check("FOV changes projection; display fitting leaves physical compensation distance unchanged", () =>
        {
            var settings = new UserSettings(); var p = profiles[0]; var t = new ShotTimeline(p);
            double focal110 = InputModel.FocalLength(settings, 900); settings.Fov = 70;
            Assert(Math.Abs(focal110 - InputModel.FocalLength(settings, 900)) > 1);
            foreach (double zoom in new[] { .5, 6.0, 20 })
            {
                settings.DisplayZoom = zoom;
                var s = new TraceSession(p, settings); s.Start(false);
                var point = t.FullPath[5]; double k = InputModel.DegreesPerCount(settings);
                s.Move((int)Math.Round(point.X / k), (int)Math.Round(point.Y / k));
                Assert((s.User - point).Length < k);
            }
        });
        Check("Stopping ignores further input and restart clears previous samples", () =>
        {
            var s = new TraceSession(profiles[0], new UserSettings()); s.Start(false);
            s.Move(20, 50); s.Update(.25); var before = s.User; s.Stop(); s.Move(1000, 1000); s.Update(.5);
            Assert(s.User == before); Near(s.Time, .25); Assert(s.Samples.Count > 0);
            s.Start(false); Assert(s.User == new Point()); Assert(s.Samples.Count == 0); Near(s.Time, 0);
            s.Start(true); s.Move(100, 100); Assert(s.User == new Point());
        });
        Check("Saved settings preserve all optic ADS values", () =>
        {
            var s = new UserSettings { Ads = [1.1, 1.2, 1.3, 1.4], Optic = 3 };
            var roundtrip = JsonSerializer.Deserialize<UserSettings>(JsonSerializer.Serialize(s), Storage.Json)!;
            roundtrip.Validate(); Assert(roundtrip.Ads.SequenceEqual(s.Ads)); Assert(roundtrip.Optic == 3);
        });
        Check("Legacy WAVs for custom trajectories retain their provenance", () =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "audio-sources.json")));
            var sounds = doc.RootElement.GetProperty("sounds");
            Assert(profiles.Select(p => p.SoundKey).Distinct().Count() == 10);
            foreach (string key in profiles.Select(p => p.SoundKey).Distinct())
            {
                var samples = AudioPlan.LoadShot(key); Assert(samples.Length > 1000 && samples.Any(v => v != 0));
                var entry = sounds.GetProperty(key); Assert(entry.GetProperty("sourceAsset").GetString()!.Length > 10);
                string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "data", "audio", key + ".wav")))).ToLowerInvariant();
                Assert(hash == entry.GetProperty("outputSha256").GetString());
            }
        });
        Check("All built-in modes use first-person event mixes at all four speeds", () =>
        {
            foreach (var p in profiles)
            foreach (double speed in new[] { .5, .75, 1.0, 1.25 })
            {
                var settings = new UserSettings { Speed = speed, Volume = 1 };
                var timeline = new ShotTimeline(p);
                var audio = AudioPlan.FromEventRecording(p, timeline, settings);
                Assert(audio != null && audio.Samples.Any(v => v != 0));
                Near(audio!.FiringDuration, timeline.Duration / speed, 1.0 / AudioPlan.SampleRate);
                Assert(audio.Duration >= audio.FiringDuration && audio.ShotFrames.Length == p.Rounds);
                for (int i = 0; i < p.Rounds; i++)
                    Near(audio.ShotFrames[i] / (double)AudioPlan.SampleRate, timeline.Segments[i].Start / speed, 1.0 / AudioPlan.SampleRate);
                if (p.ChargeTime > 0) Assert(audio.Samples.Take(audio.ShotFrames[0] * 2).All(v => v == 0));
            }
        });
        Check("Legacy event mix layers remain traceable pending S31 timbre calibration", () =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "audio-sources-v2.json")));
            var sounds = doc.RootElement.GetProperty("sounds"); Assert(sounds.EnumerateObject().Count() == 10);
            var layers = sounds.GetProperty("hemlok").GetProperty("layers").EnumerateArray().ToArray();
            foreach (string part in new[] { "loop_core", "loop_silencer", "loop_trigger", "loop_punch", "firstshot_mech", "loopend_mech" })
                Assert(layers.Any(l => l.GetProperty("sourceAsset").GetString()!.Contains(part)));
            foreach (var gun in sounds.EnumerateObject())
            foreach (var layer in gun.Value.GetProperty("layers").EnumerateArray())
            {
                Assert(layer.GetProperty("field").GetString()!.EndsWith("_1p"));
                Assert(layer.GetProperty("originalWavSha256").GetString()!.Length == 64);
            }
        });
        Check("Full event recordings and release tails match their provenance hashes without clipping", () =>
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "audio-sources-v2.json")));
            var entries = doc.RootElement.GetProperty("recordings").EnumerateObject().SelectMany(p => p.Value.EnumerateObject().Select(v => v.Value))
                .Concat(doc.RootElement.GetProperty("sounds").EnumerateObject().Select(p => p.Value.GetProperty("stop")));
            foreach (var entry in entries)
            {
                string file = entry.GetProperty("file").GetString()!;
                string path = Path.Combine(AppContext.BaseDirectory, "data", "audio-v2", file);
                string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
                Assert(hash == entry.GetProperty("outputSha256").GetString());
                short[] samples = AudioPlan.LoadWave(path);
                Assert(samples.Length / 2 == entry.GetProperty("outputFrames").GetInt32());
                Assert(samples.All(v => Math.Abs((int)v) <= 29491));
            }
        });
        Check("Runtime playback retains event-mix timbre and only applies the chosen volume", () =>
        {
            var p = profiles.First(p => p.Id == "hemlok"); var timeline = new ShotTimeline(p);
            var full = AudioPlan.FromEventRecording(p, timeline, new UserSettings { Volume = 1 })!;
            var quiet = AudioPlan.FromEventRecording(p, timeline, new UserSettings { Volume = .35 })!;
            Assert(full.Duration > full.FiringDuration + .5); // The previous hard cut lost the release tail.
            Assert(full.Samples.Length == quiet.Samples.Length);
            for (int i = 0; i < full.Samples.Length; i += 101)
                Assert(Math.Abs(quiet.Samples[i] - full.Samples[i] * .35) <= .5);
            var muted = AudioPlan.FromEventRecording(p, timeline, new UserSettings { SoundEnabled = false })!;
            Assert(muted.Samples.All(v => v == 0));
        });
        Check("Game recordings preserve captured PCM samples exactly at original speed, including after save/load", () =>
        {
            string folder = Path.Combine(Path.GetTempPath(), "ApexTrace-recording-test-" + Guid.NewGuid().ToString("N"));
            var p = profiles.First(p => p.Id == "r99");
            int frames = AudioPlan.SampleRate * 3;
            var fixture = new short[frames * 2];
            for (int i = 0; i < fixture.Length; i++) fixture[i] = (short)((i * 73) % 20001 - 10000);
            try
            {
                GameRecording.Save(p, fixture, .25, 2.5, "SELF-TEST: generated PCM fixture, not game audio", folder);
                var settings = new UserSettings { Volume = 1, UseGameRecording = true };
                var timeline = new ShotTimeline(p);
                var loaded = GameRecording.Load(p, timeline, settings, folder: folder)!;
                var expected = GameRecording.Trim(fixture, .25, 2.5);
                Assert(loaded.Samples.SequenceEqual(expected));
                Assert(AudioPlan.LoadWave(GameRecording.PathFor(p, folder)).SequenceEqual(expected));
                settings.UseGameRecording = false;
                Assert(GameRecording.Load(p, timeline, settings, folder: folder) == null);
                settings.UseGameRecording = true; settings.Volume = 0;
                Assert(GameRecording.Load(p, timeline, settings, folder: folder)!.Samples.All(v => v == 0));
                settings.Volume = 1;
                var tail = GameRecording.Load(p, timeline, settings, release: true, folder: folder)!;
                Assert(tail.Samples.SequenceEqual(expected[((int)Math.Round(timeline.Duration * AudioPlan.SampleRate) * 2)..]));
                var changed = JsonSerializer.Deserialize<WeaponProfile>(JsonSerializer.Serialize(p), Storage.Json)!;
                changed.Rounds--; changed.Points.RemoveAt(changed.Points.Count - 1);
                bool mismatch = false;
                try { GameRecording.Load(changed, new ShotTimeline(changed), settings, folder: folder); }
                catch (InvalidDataException) { mismatch = true; }
                Assert(mismatch && AudioPlan.LoadWave(GameRecording.PathFor(p, folder)).SequenceEqual(expected));
            }
            finally
            {
                // Only the two files in this uniquely-created test directory are removed.
                string file = GameRecording.PathFor(p, folder);
                if (File.Exists(file)) File.Delete(file);
                if (File.Exists(file + ".json")) File.Delete(file + ".json");
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
        });
        Check("Recording trim rejects invalid ranges and original-speed pacing is bit-exact", () =>
        {
            short[] source = Enumerable.Range(0, 96000).Select(i => (short)(i % 20000)).ToArray();
            Assert(GameRecording.Pace(source, 1).SequenceEqual(source));
            foreach (var (start, end) in new[] { (-1.0, .5), (.5, .4), (0.0, 2.0), (double.NaN, 1.0) })
            {
                bool rejected = false; try { GameRecording.Trim(source, start, end); } catch (InvalidDataException) { rejected = true; }
                Assert(rejected);
            }
            var settings = new UserSettings { UseGameRecording = false };
            Assert(!JsonSerializer.Deserialize<UserSettings>(JsonSerializer.Serialize(settings), Storage.Json)!.UseGameRecording);
        });
        Check("Recorded-audio pacing retains a reference tone pitch instead of resampling it", () =>
        {
            const int frequency = 800;
            var source = new short[AudioPlan.SampleRate]; // 0.5 seconds, stereo; never used as game audio.
            for (int frame = 0; frame < source.Length / 2; frame++)
                source[frame*2] = source[frame*2+1] = (short)(10000 * Math.Sin(2*Math.PI*frequency*frame/AudioPlan.SampleRate));
            foreach (double speed in new[] { .5, .75, 1.25 })
            {
                var paced = GameRecording.Pace(source, speed);
                Assert(paced.Length / 2 == (int)Math.Ceiling(source.Length / (2.0 * speed)));
                int first = 1000, last = paced.Length / 2 - 1000, crossings = 0;
                for (int frame = first + 1; frame < last; frame++)
                    if (paced[(frame-1)*2] <= 0 && paced[frame*2] > 0) crossings++;
                double observed = crossings * AudioPlan.SampleRate / (double)(last - first);
                Assert(Math.Abs(observed - frequency) < 18, $"Pitch drift: {observed:F2} Hz");
            }
        });
        Check("Every gunshot is scheduled on its visual segment start to sample precision at every speed", () =>
        {
            foreach (var p in profiles)
            foreach (double speed in new[] { .5, .75, 1.0, 1.25 })
            {
                var settings = new UserSettings { Speed = speed };
                var timeline = new ShotTimeline(p);
                var audio = AudioPlan.Build(timeline, settings, AudioPlan.LoadShot(p.SoundKey));
                Assert(audio.ShotFrames.Length == p.Rounds);
                Near(audio.Duration, timeline.Duration / speed, 1.0 / AudioPlan.SampleRate + 1e-9);
                for (int i = 0; i < timeline.Segments.Count; i++)
                    Near(audio.ShotFrames[i] / (double)AudioPlan.SampleRate, timeline.Segments[i].Start / speed, .5 / AudioPlan.SampleRate + 1e-9);
                if (p.ChargeTime > 0)
                    Assert(audio.Samples.Take(audio.ShotFrames[0] * 2).All(v => v == 0));
            }
        });
        Check("Volume and mute are saved and mute produces no samples above zero", () =>
        {
            var s = new UserSettings { SoundEnabled = false, Volume = .42, Fov = 120 };
            var parsed = JsonSerializer.Deserialize<UserSettings>(JsonSerializer.Serialize(s), Storage.Json)!;
            parsed.Validate(); Assert(!parsed.SoundEnabled); Near(parsed.Volume, .42); Near(parsed.Fov, 120);
            var audio = AudioPlan.Build(new ShotTimeline(profiles[0]), s, AudioPlan.LoadShot(profiles[0].SoundKey));
            Assert(audio.Samples.All(v => v == 0));
        });
        Check("Invalid imports and settings are rejected", () =>
        {
            foreach (double value in new[] { double.NaN, double.PositiveInfinity, -1.0 })
            {
                bool rejected = false; try { new UserSettings { Sensitivity = value }.Validate(); } catch { rejected = true; }
                Assert(rejected);
            }
            var p = new WeaponProfile { Name = "bad", Rounds = 30, Rps = 18, Points = [new() { X = 0, Y = 0 }] };
            bool bad = false; try { p.Validate(); } catch { bad = true; } Assert(bad);
        });
        Check("Export includes timing, input, guide and reproducible settings", () =>
        {
            var s = new TraceSession(profiles[0], new UserSettings()); s.Start(false); s.Move(1, 2); s.Update(.1); s.Stop();
            string csv = Storage.Csv(s, profiles[0]); Assert(csv.Contains("source_version=" + profiles[0].Version));
            Assert(csv.Contains("guide_x_deg")); Assert(csv.Contains("Sensitivity")); Assert(csv.Split('\n').Length >= 5);
        });
        report.AppendLine($"\n{passed} passed; {failed} failed.");
        return report.ToString();
    }
}
