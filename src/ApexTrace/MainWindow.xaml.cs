using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ApexTrace;

public partial class MainWindow : Window
{
    private List<WeaponProfile> profiles = [];
    private UserSettings settings = new();
    private TraceSession session = null!;
    private RawMouse? raw;
    private readonly Stopwatch clock = new();
    private readonly AudioEngine audio = new();
    private readonly ControllerHub controllers;
    private readonly ControllerMotion controllerMotion = new();
    private readonly FireLatch fireLatch = new();
    private readonly DispatcherTimer controllerTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private PadFrame padState = PadFrame.Neutral(connected: false);
    private double padCursor, lastScan;
    private long observedDropped;
    private bool refreshingDevices, scanningDevices, closing, controllerRun, buttonsArmed;
    private bool IsController => settings.InputMode == "Controller";
    private bool hydrating, captured, fullscreen, uiReady;
    private WindowState previousState;
    private double lastStatsTime;
    private bool wasDemo;
    private WeaponProfile Profile => (WeaponProfile)WeaponBox.SelectedItem;

    public MainWindow()
    {
        settings = Storage.LoadSettings();
        AppTheme.Apply(settings.DarkMode);
        InitializeComponent();
        UpdateThemeButton();
        controllers = new ControllerHub();
        profiles = Storage.LoadProfiles();
        string customDir = Path.Combine(AppContext.BaseDirectory, "custom");
        if (Directory.Exists(customDir))
            foreach (string file in Directory.GetFiles(customDir, "*.json"))
                try { var p = JsonSerializer.Deserialize<WeaponProfile>(File.ReadAllText(file), Storage.Json)!; p.Validate(); profiles.Add(p); } catch { }
        if (settings.Weapon == "prowler_selectfire") settings.Weapon = "prowler";
        WeaponBox.ItemsSource = profiles;
        WeaponBox.SelectedItem = profiles.FirstOrDefault(p => p.Id == settings.Weapon) ?? profiles[0];
        session = new TraceSession(Profile, settings);
        Chart.Session = session;
        Hydrate();
        WireEvents();
        uiReady = true;
        ShowSettingsSection("practice");
        UpdateResponsiveLayout();
        PrepareAudio();
        UpdateProfileLabels();
        UpdateStats();
    }

    private void WireEvents()
    {
        ThemeButton.Click += (_, _) =>
        {
            settings.DarkMode = !settings.DarkMode;
            AppTheme.Apply(settings.DarkMode);
            UpdateThemeButton();
            Chart.InvalidateVisual();
            try { Storage.SaveSettings(settings); }
            catch { SetStatus("主题已切换，无法保存到本机。", true); }
        };
        SourceInitialized += (_, _) =>
        {
            raw = new RawMouse(HwndSource.FromHwnd(new WindowInteropHelper(this).Handle));
            raw.Moved += (dx, dy) => { if (IsActive && captured && !IsController) session.Move(dx, dy); };
            if (!raw.IsAvailable) SetStatus("原始鼠标输入初始化失败；演示仍可用。请重新打开程序。", true);
        };
        CompositionTarget.Rendering += RenderFrame;
        Chart.PracticeRequested += BeginPractice;
        Chart.PracticeReleased += EndPractice;
        Deactivated += (_, _) => StopAndRelease("已停止 · 窗口失去焦点");
        Activated += (_, _) => ResetPadGate();
        LocationChanged += (_, _) => { if (captured) StopAndRelease("窗口移动，练习已停止"); };
        SizeChanged += (_, _) => { if (captured) StopAndRelease("窗口尺寸改变，练习已停止"); };
        Closing += (_, _) =>
        {
            closing = true; controllerTimer.Stop();
            StopAndRelease();
            CompositionTarget.Rendering -= RenderFrame;
            raw?.Dispose();
            audio.Dispose();
            controllers.Dispose();
            try { Storage.SaveSettings(settings); } catch { }
        };
        Loaded += async (_,_) => { controllerTimer.Start(); await RefreshControllers(); };
        controllerTimer.Tick += async (_,_) =>
        {
            UpdateControllerInfo();
            if (IsController && ControllerHub.Now - lastScan > 2 && !scanningDevices) await RefreshControllers();
        };
        InputBox.SelectionChanged += async (_,_) =>
        {
            if (hydrating || !uiReady) return;
            if (ApplyInputs()) { Hydrate(); if (IsController) await RefreshControllers(); else { controllers.Select(null); ResetPadGate(); } }
        };
        ControllerDeviceBox.SelectionChanged += (_,_) =>
        {
            if (refreshingDevices || hydrating || !uiReady || ControllerDeviceBox.SelectedItem is not ControllerDevice device) return;
            SelectController(device);
        };
        ControllerRefreshButton.Click += async (_,_) => await RefreshControllers();
        ControllerSettingsButton.Click += (_,_) =>
        {
            StopAndRelease();
            var dialog = new ControllerSettingsWindow(controllers, settings.Controller) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                settings.Controller = dialog.Result; StoreControllerSettings(); ResetPadGate(); Configure();
                SetStatus("手柄参数已应用 · 请松开扳机后再开始");
            }
        };
        PracticeNav.Click += (_, _) => ShowSettingsSection("practice");
        AudioNav.Click += (_, _) => ShowSettingsSection("audio");
        SettingsNav.Click += (_, _) => ShowSettingsSection("settings");
        ControllerNav.Click += (_, _) => ControllerSettingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ColorsNav.Click += (_, _) => ColorSettingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        StartPracticeButton.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IsController)
                SetStatus("请按住 RT / R2，使用右摇杆跟随引导点");
            else BeginPractice();
            e.Handled = true;
        };
        StartPracticeButton.Click += (_, _) =>
        {
            Chart.Focus();
            SetStatus(IsController ? "按住 RT / R2 开始练习" : "按住画布内左键开始练习");
        };
        SizeChanged += (_, _) => UpdateResponsiveLayout();
        PreviewKeyDown += OnKey;
        DemoButton.Click += (_, _) => ToggleDemo();
        ResetButton.Click += (_, _) => Reset();
        MinimizeButton.Click += (_, _) => SystemCommands.MinimizeWindow(this);
        MaximizeButton.Click += (_, _) => { if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); else SystemCommands.MaximizeWindow(this); };
        CloseButton.Click += (_, _) => Close();
        FullscreenButton.Click += (_, _) => ToggleFullscreen();
        HelpButton.Click += (_, _) => ShowHelp();
        UpdateButton.Click += async (_, _) => await RunUpdaterAsync();
        ColorSettingsButton.Click += (_, _) =>
        {
            if (!ApplyInputs()) return;
            StopAndRelease();
            var dialog = new TraceColorsWindow(Profile, settings) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            settings.TrajectoryColor = dialog.TrajectoryColor;
            settings.GuidePointColor = dialog.GuidePointColor;
            Hydrate(); Chart.InvalidateVisual();
            try { Storage.SaveSettings(settings); SetStatus("轨迹与引导点颜色已保存"); }
            catch { SetStatus("颜色已应用，本地保存失败。请将程序放在可写目录。", true); }
        };
        ExportButton.Click += (_, _) => Export();
        ImportButton.Click += (_, _) => Import();
        RecordAudioButton.Click += (_, _) =>
        {
            StopAndRelease();
            var dialog = new RecordingWindow(Profile, settings.Volume) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                settings.UseGameRecording = true; Hydrate(); PrepareAudio();
                try { Storage.SaveSettings(settings); } catch { }
                SetStatus("已保存并启用这把枪的游戏实录 · 1.00× 保留录音音色");
            }
        };
        DefaultsButton.Click += (_, _) =>
        {
            StopAndRelease(); settings = new UserSettings { DarkMode = settings.DarkMode };
            hydrating = true; WeaponBox.SelectedItem = profiles[0]; hydrating = false;
            Hydrate(); Configure(); SetStatus($"已恢复 {settings.Fov} FOV / {settings.Dpi} DPI / {settings.Sensitivity} 灵敏度 / 所有 ADS = 1");
            controllers.Select(null);
        };
        WeaponBox.SelectionChanged += (_, _) =>
        {
            if (hydrating || !uiReady || WeaponBox.SelectedItem == null) return;
            StopAndRelease();
            if (ApplyInputs()) Configure();
        };
        foreach (var button in new[] { Optic1, Optic2, Optic3, Optic4 }) button.Click += (_, _) =>
        {
            if (!ApplyInputs()) return;
            settings.Optic = int.Parse((string)button.Tag, CultureInfo.InvariantCulture);
            Hydrate(); Configure();
        };
        foreach (var box in new[] { FovBox, DpiBox, SensBox, AdsBox, CalibrationBox, ZoomBox })
        {
            box.LostKeyboardFocus += (_, _) => { if (!hydrating && uiReady) ApplyInputs(); };
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplyInputs(); Keyboard.ClearFocus(); Chart.Focus(); e.Handled = true; } };
        }
        FovSlider.ValueChanged += (_, _) =>
        {
            if (hydrating || !uiReady) return;
            hydrating = true; FovBox.Text = FovSlider.Value.ToString("F0", CultureInfo.InvariantCulture); hydrating = false;
            ApplyInputs();
        };
        SpeedBox.SelectionChanged += (_, _) => { if (!hydrating && uiReady) ApplyInputs(); };
        AspectBox.SelectionChanged += (_, _) => { if (!hydrating && uiReady) ApplyInputs(); };
        SoundCheck.Checked += (_, _) => { if (!hydrating && uiReady) ApplyInputs(); };
        SoundCheck.Unchecked += (_, _) => { if (!hydrating && uiReady) ApplyInputs(); };
        RecordedAudioCheck.Checked += (_, _) => { if (!hydrating && uiReady) ApplyInputs(); };
        RecordedAudioCheck.Unchecked += (_, _) => { if (!hydrating && uiReady) ApplyInputs(); };
        VolumeSlider.ValueChanged += (_, _) =>
        {
            if (hydrating || !uiReady) return;
            VolumeLabel.Text = VolumeSlider.Value.ToString("F0") + "%";
            ApplyInputs();
        };
    }

    private void UpdateThemeButton()
    {
        ThemeButtonLabel.Text = settings.DarkMode ? "浅色" : "深色";
        ThemeButtonIcon.Text = settings.DarkMode ? "\uE706" : "\uE708";
        string action = $"切换到{ThemeButtonLabel.Text}模式";
        ThemeButton.ToolTip = action;
        System.Windows.Automation.AutomationProperties.SetName(ThemeButton, action);
    }

    private static void SetSelectedStyle(Button button, bool selected)
    {
        button.SetResourceReference(Control.BackgroundProperty, selected ? "SelectionFill" : "TransparentBrush");
        button.SetResourceReference(Control.BorderBrushProperty, selected ? "SelectionEdge" : "TransparentBrush");
    }

    private void MoveGlassReflection(object sender, MouseEventArgs e)
    {
        if (captured || e.LeftButton == MouseButtonState.Pressed || sender is not ContentControl bar ||
            bar.Template.FindName("PointerReflection", bar) is not Border reflection ||
            reflection.Background is not RadialGradientBrush light) return;

        if (light.IsFrozen) reflection.Background = light = light.Clone();
        Point pointer = e.GetPosition(reflection);
        var center = new Point(Math.Clamp(Math.Round(pointer.X), 0, reflection.ActualWidth),
            Math.Clamp(Math.Round(pointer.Y * .3), 0, reflection.ActualHeight));
        if (light.Center == center) return;
        light.Center = center;
        light.GradientOrigin = center;
    }

    private void ShowSettingsSection(string section)
    {
        if (!ApplyInputs()) return;
        StopAndRelease();
        SettingsPanel.Visibility = section == "practice" ? Visibility.Visible : Visibility.Collapsed;
        AudioSettingsPanel.Visibility = section == "audio" ? Visibility.Visible : Visibility.Collapsed;
        AdvancedSettingsPanel.Visibility = section == "settings" ? Visibility.Visible : Visibility.Collapsed;
        PanelTitle.Text = section == "audio" ? "枪声音频" : section == "settings" ? "更多设置" : "训练参数";
        ParametersScroll.ScrollToTop();
        foreach (var (button, key) in new[] { (PracticeNav, "practice"), (AudioNav, "audio"), (SettingsNav, "settings") })
        {
            SetSelectedStyle(button, key == section);
        }
    }

    private void UpdateResponsiveLayout()
    {
        bool compact = ActualWidth > 0 && ActualWidth < 1100;
        InspectorColumn.Width = new GridLength(compact ? 242 : 282);
        foreach (var label in new[] { PracticeNavLabel, ControllerNavLabel, AudioNavLabel, ColorsNavLabel, SettingsNavLabel })
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Hydrate()
    {
        hydrating = true;
        string F(double x) => x.ToString("0.###", CultureInfo.InvariantCulture);
        FovBox.Text = F(settings.Fov); FovSlider.Value = settings.Fov;
        InputBox.SelectedIndex = IsController ? 1 : 0;
        ControllerPanel.Visibility = IsController ? Visibility.Visible : Visibility.Collapsed;
        MouseInputPanel.Visibility = IsController ? Visibility.Collapsed : Visibility.Visible;
        StartPracticeButton.Content = IsController ? "RT / R2 练习" : "按住练习";
        TrajectorySwatch.Background = TracePalette.Brush(settings.TrajectoryColor);
        GuideSwatch.Background = TracePalette.Brush(settings.GuidePointColor);
        DpiBox.Text = F(settings.Dpi); SensBox.Text = F(settings.Sensitivity);
        AdsBox.Text = F(settings.Ads[settings.Optic - 1]);
        CalibrationBox.Text = F(settings.Calibration); ZoomBox.Text = F(settings.DisplayZoom);
        SoundCheck.IsChecked = settings.SoundEnabled; VolumeSlider.Value = settings.Volume * 100;
        RecordedAudioCheck.IsChecked = settings.UseGameRecording;
        VolumeLabel.Text = (settings.Volume * 100).ToString("F0") + "%";
        AdsLabel.Text = settings.Optic + "× ADS 灵敏度";
        foreach (var button in new[] { Optic1, Optic2, Optic3, Optic4 })
        {
            bool selected = (string)button.Tag == settings.Optic.ToString();
            SetSelectedStyle(button, selected);
        }
        SelectTag(SpeedBox, settings.Speed); SelectTag(AspectBox, settings.Aspect);
        hydrating = false;
    }
    private static void SelectTag(ComboBox box, double v)
    {
        foreach (ComboBoxItem item in box.Items)
            if (Math.Abs(double.Parse((string)item.Tag, CultureInfo.InvariantCulture) - v) < .001) { box.SelectedItem = item; return; }
    }
    private bool ApplyInputs()
    {
        if (hydrating || !uiReady) return true;
        try
        {
            double Read(TextBox box) => double.Parse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
            double ReadTag(ComboBox box) => double.Parse((string)((ComboBoxItem)box.SelectedItem).Tag, CultureInfo.InvariantCulture);
            var candidate = new UserSettings
            {
                Weapon = Profile.Id, Optic = settings.Optic, Fov = Read(FovBox), Dpi = Read(DpiBox),
                Sensitivity = Read(SensBox), Ads = (double[])settings.Ads.Clone(), Calibration = Read(CalibrationBox),
                DisplayZoom = Read(ZoomBox), Aspect = ReadTag(AspectBox), Speed = ReadTag(SpeedBox),
                SoundEnabled = SoundCheck.IsChecked == true, Volume = VolumeSlider.Value / 100,
                UseGameRecording = RecordedAudioCheck.IsChecked == true
                , InputMode = (string)((ComboBoxItem)InputBox.SelectedItem).Tag, Controller = settings.Controller,
                TrajectoryColor = settings.TrajectoryColor, GuidePointColor = settings.GuidePointColor,
                DarkMode = settings.DarkMode
            };
            candidate.Ads[candidate.Optic - 1] = Read(AdsBox);
            candidate.Validate();
            bool changed = JsonSerializer.Serialize(candidate) != JsonSerializer.Serialize(settings);
            if (changed)
            {
                StopAndRelease(); settings = candidate; Configure();
                hydrating = true; FovSlider.Value = settings.Fov; hydrating = false;
                try { Storage.SaveSettings(settings); } catch { SetStatus("设置已应用，本地保存失败。请将程序放在可写目录。", true); }
            }
            return true;
        }
        catch (Exception e) when (e is FormatException or OverflowException or InvalidDataException)
        {
            SetStatus("请输入有效数值：FOV 70–120；DPI 100–32000；灵敏度 0.05–20；ADS 0.1–10；校准 0.1–5；显示 0.5–20。", true);
            return false;
        }
    }
    private void Configure()
    {
        if (controllerRun || captured || session.Running) StopAndRelease();
        settings.Weapon = Profile.Id;
        session.Configure(Profile, settings);
        session.IsAds = !IsController || settings.Controller.AimMode == PadAimMode.AlwaysAds;
        PrepareAudio();
        UpdateProfileLabels(); UpdateStats(); Chart.InvalidateVisual();
        SetStatus(IsController ? "准备就绪 · 松开再按住 RT / R2 开始" : "准备就绪 · 按住画布内左键开始；完整路径全程保留");
    }
    private void UpdateProfileLabels()
    {
        ChartTitle.Text = Profile.Name;
        ChartDetail.Text = $"{settings.Optic}× 倍镜   ·   FOV {settings.Fov:0}   ·   {(IsController ? "手柄" : "鼠标")}";
        string rhythm = Profile.Burst > 0 ? Profile.Burst + " 连发" : "自动";
        double pathLength = session.Timeline.Segments.Sum(s => (s.To - s.From).Length);
        double distance = pathLength / InputModel.DegreesPerCount(settings) * 2.54 / settings.Dpi;
        WeaponInfo.Text = $"{Profile.Rounds} 发{Profile.MagazineLabel}  /  {rhythm}\n原始节奏 {session.Timeline.Duration:F2} 秒" + (IsController ? "\n右摇杆手动跟随 · 完整路径可见" : $"\n完整鼠标动作约 {distance:F2} cm");
        if (Profile.ChargeTime > .02) WeaponInfo.Text += $"\n开火前蓄力 {Profile.ChargeTime:F2} 秒";
        if (Profile.SpinUpSeconds > 0) WeaponInfo.Text += $"\n{Profile.SpinUpSeconds:F2} 秒内由 {Profile.Rps:0.#} 提升至 {Profile.MaxRps:0.#} 发/秒";
        if (Profile.HeatPerShot > 0) WeaponInfo.Text += "\n冷态起步，连射时随蓄能加速";
        SourceLabel.Text = (Profile.Source?.Contains("data/weapons.json") == true ? "当前文件基准 " : "参考数据 ") + Profile.Version;
        if (Profile.EstimatedFromShot > 0) SourceLabel.Text += $"\n尾段近似：第 {Profile.EstimatedFromShot}–{Profile.Rounds} 发";
        SourceLabel.ToolTip = Profile.Source + "\n" + Profile.Note;
    }
    private void BeginPractice()
    {
        if (IsController || !ApplyInputs() || raw?.IsAvailable != true) return;
        StopAndRelease();
        Chart.Focus();
        session.Start(false); wasDemo = false;
        audio.Start(); UpdateAudioLabel();
        captured = true;
        Chart.Cursor = Cursors.None;
        Mouse.Capture(Chart, CaptureMode.Element);
        RawMouse.Confine(Chart.PointToScreen(new Point(2, 2)), Chart.PointToScreen(new Point(Chart.ActualWidth - 2, Chart.ActualHeight - 2)));
        clock.Restart(); lastStatsTime = 0;
        SetStatus("跟随中 · 向下及左右移动鼠标；松开左键停止");
        UpdateStats();
    }
    private void EndPractice()
    {
        if (!captured) return;
        if (session.Running) session.Update(SharedElapsed());
        StopAndRelease("本轮已停止 · 完整轨迹与本次记录保持可见", releaseSound: true);
    }
    private void StopAndRelease(string? status = null, bool releaseSound = false, bool preserveSound = false, bool resetPad = true)
    {
        bool active = captured || session?.Running == true;
        if (session != null) session.Stop();
        if (releaseSound) audio.Release();
        else if (!preserveSound) audio.Stop();
        captured = false;
        controllerRun = false;
        if (resetPad) ResetPadGate();
        RawMouse.Release();
        if (Chart != null)
        {
            Chart.Cursor = null;
            if (Mouse.Captured == Chart) Mouse.Capture(null);
            Chart.InvalidateVisual();
        }
        clock.Stop();
        if (active && status != null) SetStatus(status);
        if (uiReady) UpdateStats();
    }
    private void Reset()
    {
        if (!ApplyInputs()) return;
        StopAndRelease(); session.Reset(); wasDemo = false; UpdateStats(); Chart.InvalidateVisual();
        SetStatus(IsController ? "已重置 · 松开再按住 RT / R2 开始" : "已重置 · 按住画布内左键开始");
    }
    private void ToggleDemo()
    {
        if (!ApplyInputs()) return;
        if (session.Mode == RunMode.Demo) { StopAndRelease("演示已停止"); return; }
        StopAndRelease(); session.Start(true); wasDemo = true; audio.Start(); UpdateAudioLabel(); clock.Restart(); lastStatsTime = 0;
        SetStatus("演示中 · 引导点按射击节奏移动，完整路径始终可见");
        Chart.InvalidateVisual(); UpdateStats();
    }
    private void RenderFrame(object? sender, EventArgs e)
    {
        PumpController();
        if (!session.Running) return;
        session.Update(SharedElapsed());
        Chart.InvalidateVisual();
        if (clock.Elapsed.TotalSeconds - lastStatsTime >= .04 || !session.Running) { UpdateStats(); lastStatsTime = clock.Elapsed.TotalSeconds; }
        if (!session.Running)
        {
            bool demo = wasDemo;
            StopAndRelease(preserveSound: true);
            SetStatus(IsController
                ? demo ? "演示完成 · 松开再按住 RT / R2 亲自跟随" : "本轮完成 · 可保存记录；松开再按 RT / R2 重来"
                : demo ? "演示完成 · 按住画布内左键亲自跟随" : "本轮完成 · 可保存记录，或按住左键再来一轮");
        }
    }
    private void ResetPadGate()
    {
        controllers.Queue.Clear(); padState = controllers.Latest; padCursor = ControllerHub.Now;
        controllerMotion.Reset(); fireLatch.Reset(); buttonsArmed = false; observedDropped = controllers.Queue.Dropped;
    }
    private async Task RefreshControllers()
    {
        if (scanningDevices || closing) return;
        scanningDevices = true; lastScan = ControllerHub.Now;
        try
        {
            var devices = await Task.Run(controllers.Discover);
            if (closing) return;
            string selected = controllers.Selected?.Key ?? settings.Controller.DeviceKey;
            var device = devices.FirstOrDefault(d => d.Key == selected);
            if (device == null && controllers.Selected == null && IsController) device = devices.FirstOrDefault();
            refreshingDevices = true; ControllerDeviceBox.ItemsSource = devices; ControllerDeviceBox.SelectedItem = device; refreshingDevices = false;
            if (IsController)
            {
                if (device == null && controllers.Selected != null)
                {
                    StopAndRelease("手柄已断开 · 请重新连接"); controllers.Select(null);
                }
                else if (device != null && (controllers.Selected?.Key != device.Key || !controllers.Latest.Connected)) SelectController(device);
            }
            UpdateControllerInfo();
        }
        catch (Exception e) { ControllerInfo.Text = "设备检测失败：" + e.Message; }
        finally { scanningDevices = false; refreshingDevices = false; }
    }
    private void SelectController(ControllerDevice device)
    {
        StopAndRelease(); controllers.Select(device);
        settings.Controller.DeviceKey = device.Key; controllers.Mapping(settings.Controller);
        ResetPadGate(); StoreControllerSettings(); UpdateControllerInfo();
        SetStatus(controllers.Error.Length == 0 ? "手柄已选择 · 请先松开扳机；可在设置中测试和映射" : "手柄读取失败：" + controllers.Error, controllers.Error.Length > 0);
    }
    private void StoreControllerSettings()
    {
        try { Storage.SaveSettings(settings); } catch (Exception e) { SetStatus("手柄设置保存失败：" + e.Message, true); }
    }
    private void UpdateControllerInfo()
    {
        if (controllers.Selected == null)
        {
            ControllerInfo.Text = "未发现 / 未选择手柄；连接设备后点击刷新。"; return;
        }
        var pad = controllers.Latest;
        string report;
        if (controllers.Selected.HasRawReports)
        {
            var meter = controllers.Meter.Snapshot(ControllerHub.Now);
            report = $"主机接收 {meter.Rate:F0} 报告/秒\n间隔中位 {meter.MedianMs:F3} ms · 溢出 {controllers.Queue.Dropped}";
        }
        else report = "状态接口 · 实际回报率不可测\n输入管线支持最高 8000 Hz 原始报告";
        ControllerInfo.Text = (pad.Connected ? "已连接 · " : "未连接 · ") + controllers.Selected.Backend + "\n" + report
            + (controllers.Error.Length > 0 ? "\n" + controllers.Error : "")
            + (settings.Controller.AlcEnabled ? "\nALC 已启用 · 手感待实测校准" : $"\n普通 ADS {settings.Controller.AdsSensitivity} · {settings.Controller.Curve}");
    }
    private bool PadAds(PadFrame frame, PadMapping mapping)
    {
        if (settings.Controller.AimMode == PadAimMode.AlwaysAds) return true;
        if (settings.Controller.AimMode == PadAimMode.Hipfire) return false;
        double trigger = mapping.Trigger(frame, false);
        return trigger >= FireLatch.Press || (trigger > FireLatch.Release && session.IsAds);
    }
    private void AdvanceController(double time, PadMapping mapping)
    {
        time = Math.Max(time, padCursor); double elapsed = time - padCursor; padCursor = time;
        if (!controllerRun || !session.Running || !padState.Connected || !IsActive) return;
        if (elapsed > .1) { StopAndRelease("输入处理暂停超过 100 ms，本轮已停止"); return; }
        Point delta = controllerMotion.Integrate(mapping.Stick(padState), elapsed, session.IsAds, settings.Optic, settings.Controller);
        session.MoveAngle(delta);
    }
    private void PumpController()
    {
        if (!IsController || controllers.Selected == null) return;
        bool eligible = IsActive && WindowState != WindowState.Minimized;
        if (!eligible) { ResetPadGate(); return; }
        if (controllers.Queue.Dropped != observedDropped)
        {
            StopAndRelease("手柄输入缓冲溢出，本轮已停止；请降低系统负载"); return;
        }
        var mapping = controllers.Mapping(settings.Controller);
        while (controllers.Queue.TryDequeue(out var frame))
        {
            AdvanceController(frame.Timestamp, mapping);
            var old = padState; padState = frame;
            if (!frame.Connected)
            {
                StopAndRelease("手柄已断开，本轮已停止"); break;
            }
            session.IsAds = PadAds(frame, mapping);
            int edge = fireLatch.Observe(mapping.Trigger(frame, true), eligible && mapping.CanFire);
            if (edge > 0) BeginControllerPractice();
            else if (edge < 0 && controllerRun)
            {
                if (session.Running) session.Update(SharedElapsed());
                StopAndRelease("本轮已停止 · 完整路径保持可见", releaseSound:true);
            }
            if (frame.Buttons == 0) buttonsArmed = true;
            ulong pressed = buttonsArmed ? frame.Buttons & ~old.Buttons : 0;
            bool Hit(int button) => button >= 0 && (pressed & (1UL << button)) != 0;
            if (Hit(mapping.ResetButton)) Reset();
            else if (Hit(mapping.DemoButton)) ToggleDemo();
            else if (Hit(mapping.NextWeaponButton)) CycleWeapon(1);
            else if (Hit(mapping.PreviousWeaponButton)) CycleWeapon(-1);
            else if (Hit(mapping.NextOpticButton)) CycleOptic(1);
            else if (Hit(mapping.PreviousOpticButton)) CycleOptic(-1);
        }
        AdvanceController(ControllerHub.Now, mapping);
        Chart.InvalidateVisual();
    }
    private void BeginControllerPractice()
    {
        if (!IsController || !IsActive || !controllers.Latest.Connected || !ApplyInputs()) return;
        StopAndRelease(resetPad:false); controllerMotion.Reset();
        session.Start(false); controllerRun = true; wasDemo = false;
        audio.Start(); UpdateAudioLabel(); clock.Restart(); lastStatsTime = 0;
        SetStatus("手柄跟随中 · 右摇杆手动跟随，松开 RT / R2 停止"); UpdateStats();
    }
    private void CycleWeapon(int direction)
    {
        if (profiles.Count > 0) WeaponBox.SelectedIndex = (WeaponBox.SelectedIndex + direction + profiles.Count) % profiles.Count;
    }
    private void CycleOptic(int direction)
    {
        StopAndRelease(); settings.Optic = (settings.Optic - 1 + direction + 4) % 4 + 1;
        Hydrate(); Configure(); StoreControllerSettings();
    }
    private void UpdateStats()
    {
        RunStateLabel.Text = session.Mode switch
        {
            RunMode.Practice => "正在练习",
            RunMode.Demo => "演示中",
            RunMode.Finished => "本轮完成",
            RunMode.Ready => "准备就绪",
            _ => "已停止"
        };
        RoundLabel.Text = $"{session.Shot:00} / {session.Timeline.Rounds:00}";
        TimeLabel.Text = $"{session.Time:F2} s";
        ErrorLabel.Text = session.Samples.Count > 0 ? session.MeanError.ToString("F2", CultureInfo.InvariantCulture) + "°" : "—";
        ExportButton.IsEnabled = !session.Running && session.Samples.Count > 0;
        DemoButton.Content = session.Mode == RunMode.Demo ? "停止演示" : "演示";
    }
    private double SharedElapsed() => audio.TryGetPosition(out double seconds) ? seconds : clock.Elapsed.TotalSeconds;
    private void PrepareAudio()
    {
        audio.Prepare(Profile, session.Timeline, settings);
        UpdateAudioLabel();
    }
    private void UpdateAudioLabel()
    {
        AudioInfo.Text = !settings.SoundEnabled || settings.Volume == 0 ? "已静音" :
            audio.Error.Length > 0 ? "枪声不可用：" + audio.Error : audio.UsesGameRecording ? "游戏实录 · 1×原音色 / 变速保持音高" : audio.UsesEventMix ? "提取音源 · 音色未匹配，请录制校准" : "原版单发音源 · 自定义轨迹";
        if (audio.RecordingWarning.Length > 0) AudioInfo.Text += "\n" + audio.RecordingWarning;
    }
    private void FocusComboBox(object sender, MouseButtonEventArgs e)
    {
        if (sender is ComboBox box && !box.IsDropDownOpen) box.Focus();
    }
    private void OnKey(object sender, KeyEventArgs e)
    {
        var openCombo = new[] { WeaponBox, InputBox, ControllerDeviceBox, SpeedBox, AspectBox }.FirstOrDefault(box => box.IsDropDownOpen);
        if (openCombo != null)
        {
            if (e.Key == Key.Escape) { openCombo.IsDropDownOpen = false; e.Handled = true; }
            return;
        }
        if (e.Key == Key.Escape) { StopAndRelease(IsController ? "已停止 · 请松开扳机后再开始" : "已停止并释放鼠标"); Keyboard.ClearFocus(); e.Handled = true; return; }
        if (e.Key == Key.F11) { ToggleFullscreen(); e.Handled = true; return; }
        if (Keyboard.FocusedElement is TextBox || e.IsRepeat) return;
        if (e.Key == Key.Space && !ThemeButton.IsKeyboardFocused && !UpdateButton.IsKeyboardFocused) { ToggleDemo(); e.Handled = true; }
        if (e.Key == Key.R) { Reset(); e.Handled = true; }
    }
    private void ToggleFullscreen()
    {
        StopAndRelease();
        if (!fullscreen) { previousState = WindowState; WindowState = WindowState.Normal; WindowStyle = WindowStyle.None; WindowState = WindowState.Maximized; }
        else { WindowStyle = WindowStyle.SingleBorderWindow; WindowState = previousState; }
        fullscreen = !fullscreen;
    }
    private void SetStatus(string text, bool error = false)
    {
        StatusLabel.Text = text;
        StatusLabel.SetResourceReference(TextBlock.ForegroundProperty, error ? "Warning" : "Subtle");
    }
    private async Task RunUpdaterAsync()
    {
        if (!UpdateButton.IsEnabled) return;
        string path = Path.Combine(AppContext.BaseDirectory, "update.exe");
        if (!File.Exists(path))
        {
            SetStatus("找不到 update.exe，请完整解压安装包后重试。", true);
            return;
        }
        UpdateButton.IsEnabled = false;
        try
        {
            StopAndRelease();
            using var updater = Process.Start(new ProcessStartInfo(path)
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true
            }) ?? throw new InvalidOperationException("Windows 未返回更新器进程。");
            UpdateButton.Content = "更新器已打开";
            SetStatus("请在更新器窗口查看核对结果。");
            await updater.WaitForExitAsync();
            if (closing) return;
            SetStatus(updater.ExitCode switch
            {
                0 => "弹道核对完成。如有更新，重新打开练习器即可使用。",
                3 => "本机 Apex 与 Steam 公开版本不同。请先在 Steam 完成游戏更新，再点「更新弹道」。",
                _ => "弹道更新未完成。可再次打开更新器查看原因。"
            }, updater.ExitCode != 0);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (!closing) SetStatus("无法运行弹道更新器：" + ex.Message, true);
        }
        finally
        {
            if (!closing)
            {
                UpdateButton.Content = "更新弹道";
                UpdateButton.IsEnabled = true;
            }
        }
    }
    private void Export()
    {
        if (session.Samples.Count == 0 || session.Running) return;
        try
        {
            string folder = Path.Combine(AppContext.BaseDirectory, "sessions");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Profile.Id + ".csv");
            File.WriteAllText(path, Storage.Csv(session, Profile), Encoding.UTF8);
            SetStatus("已保存：sessions\\" + Path.GetFileName(path));
        }
        catch (Exception e) { SetStatus("记录保存失败：" + e.Message, true); }
    }
    private void Import()
    {
        StopAndRelease();
        var picker = new OpenFileDialog { Filter = "轨迹文件 (*.json)|*.json", Title = "导入校准后的后坐力角度数据" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            if (new FileInfo(picker.FileName).Length > 1024 * 1024) throw new InvalidDataException("轨迹文件不能大于 1 MB。");
            var p = JsonSerializer.Deserialize<WeaponProfile>(File.ReadAllText(picker.FileName), Storage.Json)
                ?? throw new InvalidDataException("无效的轨迹 JSON。");
            p.Validate();
            p.Id = "custom_" + Guid.NewGuid().ToString("N")[..10];
            if (string.IsNullOrWhiteSpace(p.Version)) p.Version = "自定义 / 未核验";
            p.Name = p.Name[..Math.Min(40, p.Name.Length)];
            string folder = Path.Combine(AppContext.BaseDirectory, "custom"); Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, p.Id + ".json"), JsonSerializer.Serialize(p, Storage.Json), Encoding.UTF8);
            profiles.Add(p); WeaponBox.ItemsSource = null; WeaponBox.ItemsSource = profiles; WeaponBox.SelectedItem = p;
            Configure(); SetStatus("已导入自定义参考轨迹；数据准确性取决于采样与校准");
        }
        catch (Exception e) { SetStatus("导入失败：" + e.Message, true); }
    }
    private void ShowHelp()
    {
        StopAndRelease();
        MessageBox.Show(this,
            "1. 选好武器、倍镜及参数；整段压枪补偿路径会立即显示。\n\n" +
            "2. 鼠标模式：在画布内按住左键，移动鼠标让橙色标记跟随引导点。松开左键、Esc 或切出窗口立即停止并释放鼠标。手柄模式：选择读取接口，按住 RT / R2，用右摇杆手动跟随；一梭结束后先松开再按下。\n\n" +
            "手柄设置 / ALC：可调普通 ADS、五种响应曲线、死区、1×–4× ADS 系数，以及 ALC 的速度、额外速度和加速参数。默认始终开镜，也可按 LT / L2 切换或腰射练习。通用设备可在设备映射页识别摇杆和按键。ALC 范围取自本机游戏资源，手感转换仍为训练近似。\n\n" +
            "8000 Hz：HID 接口按真实主机报告读取并统计接收率；SDL / XInput 是状态接口，不能测得实际回报率。需要硬件、固件和连接方式本身支持；不会自动提高硬件回报率。\n\n" +
            "3. 演示按钮 / Space 只播放路径。R 重置，F11 全屏。输入数值后按 Enter 应用。轨迹全程保留。\n\n" +
            "4. 默认 1600 DPI / 0.6 / FOV 110 / 各倍率 ADS = 1。DPI 项用于距离换算，不会修改硬件 DPI，也不会重复乘到原始鼠标输入中。\n\n" +
            "5. 武器列表显示各自核对的游戏版本。Steam 更新 Apex 后，点击窗口右上角的「更新弹道」。更新器提示保存成功后，重新打开练习器即可使用新轨迹。基础轨迹按当前游戏资源计算，虚线段按源表循环延续。随机散布、移动和视角回弹尚未逐发实测。\n\n" +
            "6. 显示会自动适配，保证完整路径可见。点击左侧“轨迹与引导点颜色”，可分别调节 R、G、B 三原色（0–255），支持滑块、数值输入和即时预览。内置武器均使用最高等级弹匣容量；近似尾段继续以虚线表示。\n\n" +
            "7. 要匹配游戏内音色，点击“录制游戏内枪声 / 校准音色”，选择游戏输出设备，启动5秒倒计时后切回训练场打一整梭。录完试听、裁剪并保存；1倍速原样回放实录，只应用音量。录音仅保存在recordings，不使用麦克风。提取参考音源尚未匹配实际音色。Esc或失焦立即停止播放；录制窗口切到游戏时继续采集，15秒后自动结束。\n\n" +
            "记录保存在程序目录 sessions；设置保存在 settings.json。程序可离线运行。",
            "apexrecoilcontrol · 使用说明", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
