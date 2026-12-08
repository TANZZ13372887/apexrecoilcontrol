using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ApexTrace;

public sealed class TraceColorsWindow : Window
{
    private readonly UserSettings draft;
    private readonly TraceCanvas preview;
    private readonly RgbColorEditor trajectoryEditor, guideEditor;
    private readonly TextBlock status = new() { Foreground = AppTheme.Brush("Warning"), TextWrapping = TextWrapping.Wrap };
    private readonly Button apply;
    public string TrajectoryColor => draft.TrajectoryColor;
    public string GuidePointColor => draft.GuidePointColor;

    public TraceColorsWindow(WeaponProfile profile, UserSettings settings)
    {
        draft = JsonSerializer.Deserialize<UserSettings>(JsonSerializer.Serialize(settings), Storage.Json)!;
        var previewSession = new TraceSession(profile, draft);
        previewSession.IsAds = settings.InputMode != "Controller" || settings.Controller.AimMode == PadAimMode.AlwaysAds;
        previewSession.Start(true);
        previewSession.Update(previewSession.Timeline.Duration * .45 / settings.Speed);
        preview = new TraceCanvas { Session = previewSession, IsHitTestVisible = false };

        Title = "apexrecoilcontrol · 轨迹与引导点颜色";
        Width = 760; Height = 740; MinWidth = 630; MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Brush("DialogBase"); Foreground = AppTheme.Brush("Text");
        FontFamily = new FontFamily("Microsoft YaHei UI"); FontSize = 13;
        if (Application.Current?.MainWindow is FrameworkElement main)
            foreach (Type type in new[] { typeof(Button), typeof(TextBox), typeof(Slider) })
                if (main.TryFindResource(type) is Style style) Resources[type] = style;

        var root = new Grid { Margin = new Thickness(20) }; Content = root;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var controls = new StackPanel(); root.Children.Add(controls);
        controls.Children.Add(new TextBlock { Text = "轨迹与引导点颜色", FontSize = 22, FontWeight = FontWeights.SemiBold });
        controls.Children.Add(new TextBlock { Text = "分别调节红（R）、绿（G）、蓝（B），每项 0–255；可拖动滑块或输入数值。", Foreground = AppTheme.Brush("Subtle"), Margin = new Thickness(0, 7, 0, 18), TextWrapping = TextWrapping.Wrap });
        var editors = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        editors.ColumnDefinitions.Add(new ColumnDefinition());
        editors.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        editors.ColumnDefinitions.Add(new ColumnDefinition());
        controls.Children.Add(editors);
        trajectoryEditor = new RgbColorEditor("弹道轨迹颜色", draft.TrajectoryColor);
        guideEditor = new RgbColorEditor("引导点颜色", draft.GuidePointColor);
        editors.Children.Add(trajectoryEditor);
        Grid.SetColumn(guideEditor, 2); editors.Children.Add(guideEditor);
        controls.Children.Add(new TextBlock { Text = "鼠标与手柄共用此配色；近似尾段仍以虚线区分。", Foreground = AppTheme.Brush("Subtle"), Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap });
        var frame = new Border { Child = preview, BorderBrush = AppTheme.Brush("ControlEdge"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(22) };
        Grid.SetRow(frame, 1); root.Children.Add(frame);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) }; Grid.SetRow(footer, 2); root.Children.Add(footer);
        footer.Children.Add(status);
        var actions = new DockPanel { Margin = new Thickness(0, 8, 0, 0) }; footer.Children.Add(actions);
        apply = ActionButton("保存并应用", () => { if (RefreshPreview()) DialogResult = true; });
        DockPanel.SetDock(apply, Dock.Right); actions.Children.Add(apply);
        var cancel = ActionButton("取消", Close); DockPanel.SetDock(cancel, Dock.Right); actions.Children.Add(cancel);
        actions.Children.Add(ActionButton("恢复默认配色", () => { trajectoryEditor.SetColor(TracePalette.DefaultTrajectory); guideEditor.SetColor(TracePalette.DefaultGuide); }));
        trajectoryEditor.Changed += () => RefreshPreview();
        guideEditor.Changed += () => RefreshPreview();
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { Close(); e.Handled = true; } };
    }

    private sealed class RgbColorEditor : StackPanel
    {
        private readonly Slider[] sliders = new Slider[3];
        private readonly TextBox[] boxes = new TextBox[3];
        private readonly Border swatch;
        private bool updating;
        public event Action? Changed;

        public RgbColorEditor(string label, string value)
        {
            var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 9) };
            swatch = new Border { Width = 40, Height = 19, CornerRadius = new CornerRadius(3), BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1) };
            DockPanel.SetDock(swatch, Dock.Right); heading.Children.Add(swatch);
            heading.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });
            Children.Add(heading);
            (string Name, string BrushKey)[] channels = [("红 R", "RedLabel"), ("绿 G", "GreenLabel"), ("蓝 B", "BlueLabel")];
            for (int i = 0; i < channels.Length; i++)
            {
                int index = i;
                var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(43) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
                row.Children.Add(new TextBlock { Text = channels[i].Name, Foreground = AppTheme.Brush(channels[i].BrushKey), VerticalAlignment = VerticalAlignment.Center });
                var slider = sliders[i] = new Slider { Minimum = 0, Maximum = 255, TickFrequency = 1, IsSnapToTickEnabled = true, SmallChange = 1, LargeChange = 10, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
                var box = boxes[i] = new TextBox { Padding = new Thickness(5), FontSize = 13, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
                System.Windows.Automation.AutomationProperties.SetName(slider, label + " " + channels[i].Name + " 滑块");
                System.Windows.Automation.AutomationProperties.SetName(box, label + " " + channels[i].Name + " 数值");
                Grid.SetColumn(slider, 1); Grid.SetColumn(box, 2); row.Children.Add(slider); row.Children.Add(box); Children.Add(row);
                slider.ValueChanged += (_, _) =>
                {
                    if (updating) return;
                    updating = true; boxes[index].Text = ((int)Math.Round(slider.Value)).ToString(CultureInfo.InvariantCulture); updating = false;
                    RefreshState();
                };
                box.TextChanged += (_, _) =>
                {
                    if (updating) return;
                    if (TryRead(box, out int component))
                    {
                        updating = true; sliders[index].Value = component; updating = false;
                    }
                    RefreshState();
                };
            }
            SetColor(value);
        }

        private static bool TryRead(TextBox box, out int value) => int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value is >= 0 and <= 255;

        public bool TryGetColor(out string hex)
        {
            if (TryRead(boxes[0], out int red) && TryRead(boxes[1], out int green) && TryRead(boxes[2], out int blue))
            {
                hex = $"#{red:X2}{green:X2}{blue:X2}";
                return true;
            }
            hex = "";
            return false;
        }

        public void SetColor(string hex)
        {
            var color = TracePalette.Brush(hex).Color;
            int[] components = [color.R, color.G, color.B];
            updating = true;
            for (int i = 0; i < 3; i++) { sliders[i].Value = components[i]; boxes[i].Text = components[i].ToString(CultureInfo.InvariantCulture); }
            updating = false;
            RefreshState();
        }

        private void RefreshState()
        {
            foreach (var box in boxes) box.BorderBrush = TryRead(box, out _) ? AppTheme.Brush("ControlEdge") : Brushes.OrangeRed;
            if (TryGetColor(out string hex)) swatch.Background = TracePalette.Brush(hex);
            Changed?.Invoke();
        }
    }

    private static Button ActionButton(string text, Action action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 8, 12, 8) };
        button.Click += (_, _) => action();
        return button;
    }

    private bool RefreshPreview()
    {
        bool pathValid = trajectoryEditor.TryGetColor(out string path);
        bool guideValid = guideEditor.TryGetColor(out string guide);
        if (pathValid) draft.TrajectoryColor = path;
        if (guideValid) draft.GuidePointColor = guide;
        apply.IsEnabled = pathValid && guideValid;
        status.Text = apply.IsEnabled ? "" : "红（R）、绿（G）、蓝（B）均须为 0–255 的整数。";
        preview.InvalidateVisual();
        return apply.IsEnabled;
    }
}
