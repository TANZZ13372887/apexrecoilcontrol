using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ApexTrace;

public sealed class TraceCanvas : FrameworkElement
{
    public TraceSession? Session { get; set; }
    public event Action? PracticeRequested;
    public event Action? PracticeReleased;
    public double EffectiveScale { get; private set; }
    private static SolidColorBrush Brush(string s) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(s)); b.Freeze(); return b; }
    private static readonly SolidColorBrush Mint = Brush("#6DE7C8");

    private static double Luminance(Color color) =>
        .2126 * color.ScR + .7152 * color.ScG + .0722 * color.ScB;

    private string? renderedTrajectory, renderedGuide;
    private SolidColorBrush trajectoryBrush = Mint;
    private Brush guideBrush = Mint, guideOuter = Brush("#176DE7C8"), guideInner = Brush("#286DE7C8");
    public TraceCanvas()
    {
        Focusable = true;
        MouseLeftButtonDown += (_, e) => { Focus(); PracticeRequested?.Invoke(); e.Handled = true; };
        MouseLeftButtonUp += (_, e) => { PracticeReleased?.Invoke(); e.Handled = true; };
        LostMouseCapture += (_, _) => PracticeReleased?.Invoke();
    }
    private void Text(DrawingContext dc, string text, double x, double y, double size, Brush brush, bool bold = false)
    {
        var ft = new FormattedText(text, CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(ft, new Point(x, y));
    }
    private static StreamGeometry Line(IEnumerable<Point> points)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            bool first = true;
            foreach (Point p in points) { if (first) { context.BeginFigure(p, false, false); first = false; } else context.LineTo(p, true, false); }
        }
        geometry.Freeze(); return geometry;
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w < 24 || h < 116) return;
        var bounds = new Rect(0, 0, w, h);
        dc.PushClip(new RectangleGeometry(bounds, 22, 22));
        var background = (SolidColorBrush)AppTheme.Brush("PlotBase");
        var text = AppTheme.Brush("PlotText");
        var muted = AppTheme.Brush("PlotMuted");
        var trailColor = AppTheme.Brush("InputTrail");
        dc.DrawRectangle(AppTheme.Brush("PlotFill"), null, bounds);
        dc.DrawRectangle(AppTheme.Brush("PlotDots"), null, bounds);
        if (Session is not { } session) { dc.Pop(); return; }
        if (renderedTrajectory != session.Settings.TrajectoryColor)
        {
            renderedTrajectory = session.Settings.TrajectoryColor;
            trajectoryBrush = TracePalette.Brush(renderedTrajectory);
        }
        if (renderedGuide != session.Settings.GuidePointColor)
        {
            renderedGuide = session.Settings.GuidePointColor;
            guideBrush = TracePalette.Brush(renderedGuide);
            guideOuter = TracePalette.Brush(renderedGuide, 0x17);
            guideInner = TracePalette.Brush(renderedGuide, 0x28);
        }
        double inkLuminance = Luminance(trajectoryBrush.Color);
        double paperLuminance = Luminance(background.Color);
        double contrast = (Math.Max(inkLuminance, paperLuminance) + .05) / (Math.Min(inkLuminance, paperLuminance) + .05);
        Pen? pointOutline = contrast < 3 ? new Pen(text, 3.1) : null;
        Brush labelColor = contrast < 4.5 ? text : trajectoryBrush;
        int estimatedFrom = session.Timeline.EstimatedFromShot;
        Text(dc, estimatedFrom > 0 ? $"完整补偿路径 · 第 {estimatedFrom}–{session.Timeline.Rounds} 发为近似尾段" : "完整补偿路径", 22, 18, 12, muted);
        var layout = new PlotLayout(session.Timeline, session.Settings, w, h, session.IsAds);
        double scale = layout.Scale;
        EffectiveScale = scale;
        Point Map(Point a) => layout.Map(a);
        var path = session.Timeline.FullPath.Select(Map).ToArray();
        // Always draw every segment first, independent of progress or run mode.
        void DrawPath(IEnumerable<Point> points, bool dashed)
        {
            var geometry = Line(points);
            var pen = new Pen(trajectoryBrush, 2.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            if (pointOutline != null)
            {
                var outline = new Pen(text, 4) { LineJoin = PenLineJoin.Round };
                // WPF measures dashes in pen widths. Align both strokes so the gaps stay open.
                if (dashed) outline.DashStyle = new DashStyle([1.1, 1.1], 0);
                dc.DrawGeometry(null, outline, geometry);
            }
            if (dashed) pen.DashStyle = DashStyles.Dash;
            dc.DrawGeometry(null, pen, geometry);
        }
        if (estimatedFrom == 0) DrawPath(path, false);
        else
        {
            DrawPath(path.Take(estimatedFrom), false);
            DrawPath(path.Skip(estimatedFrom - 1), true);
        }
        var labelBounds = new List<Rect>
        {
            new(path[0].X - 80, path[0].Y - 11, 64, 18),
            new(path[^1].X + 14, path[^1].Y - 10, 62, 18)
        };
        for (int i = 0; i < path.Length; i++)
        {
            double radius = i == 0 || i == path.Length - 1 ? 5 : 2.6;
            dc.DrawEllipse(background, pointOutline, path[i], radius, radius);
            dc.DrawEllipse(null, new Pen(trajectoryBrush, 1.25), path[i], radius, radius);
            if (i == 0 || i == path.Length - 1 || i % 5 != 0) continue;
            var label = new Rect(path[i].X + 15, path[i].Y - 9, 17, 16);
            if (labelBounds.Any(label.IntersectsWith)) continue;
            labelBounds.Add(label);
            Text(dc, i.ToString("00"), label.X, label.Y, 10, muted);
        }
        Text(dc, "开始  00", path[0].X - 80, path[0].Y - 10, 11, labelColor);
        Text(dc, "结束  " + session.Timeline.Rounds.ToString("00"), path[^1].X + 16, path[^1].Y - 9, 11, labelColor);
        if (session.Samples.Count > 0)
        {
            var trail = session.Samples.Select(s => Map(s.User)).ToArray();
            dc.DrawGeometry(null, new Pen(trailColor, 1.7) { LineJoin = PenLineJoin.Round }, Line(trail));
        }
        Point guide = Map(session.Guide);
        dc.DrawEllipse(guideOuter, null, guide, 19, 19);
        dc.DrawEllipse(guideInner, null, guide, 12, 12);
        dc.DrawEllipse(guideBrush, new Pen(text, 1.5), guide, 6, 6);
        if (session.Mode != RunMode.Demo)
        {
            Point user = Map(session.User);
            bool outside = user.X < 12 || user.X > w - 12 || user.Y < 50 || user.Y > h - 65;
            Point visible = new(Math.Clamp(user.X, 12, w - 12), Math.Clamp(user.Y, 50, h - 65));
            if (session.Samples.Count > 0)
                dc.DrawLine(new Pen(trailColor, 1) { DashStyle = DashStyles.Dash }, guide, visible);
            dc.DrawEllipse(background, new Pen(trailColor, 2), visible, 5.5, 5.5);
            dc.DrawEllipse(trailColor, null, visible, 1.7, 1.7);
            if (outside) Text(dc, session.Settings.InputMode == "Controller" ? "手柄轨迹超出画布" : "鼠标轨迹超出画布", 22, h - 83, 11, trailColor);
        }
        bool controller = session.Settings.InputMode == "Controller";
        string state = session.Mode switch
        {
            RunMode.Ready => controller ? "按住 RT / R2，用右摇杆跟随引导点" : "按住画布内左键，移动鼠标跟随引导点",
            RunMode.Practice => controller ? "手柄跟随中 · 松开 RT / R2 停止" : "跟随中 · 松开左键停止",
            RunMode.Demo => "轨迹演示中",
            RunMode.Finished => controller ? "本轮完成 · 松开再按 RT / R2 重来" : "本轮完成 · 按住左键再来一轮",
            _ => controller ? "本轮已停止 · 松开再按 RT / R2 重来" : "本轮已停止 · 按住左键重新开始"
        };
        double footerY = h - 53;
        dc.DrawRectangle(background, null, new Rect(0, footerY - 5, w, 58));
        Text(dc, state, 22, footerY, 12, text);
        double legendY = footerY + 29;
        if (pointOutline != null)
            dc.DrawLine(new Pen(text, 4), new Point(22, legendY), new Point(40, legendY));
        dc.DrawLine(new Pen(trajectoryBrush, 2.2), new Point(22, legendY), new Point(40, legendY));
        Text(dc, "参考路径", 47, footerY + 22, 10, muted);
        dc.DrawEllipse(guideBrush, new Pen(text, .7), new Point(117, legendY), 3.5, 3.5);
        Text(dc, "引导点", 128, footerY + 22, 10, muted);
        dc.DrawLine(new Pen(trailColor, 1.7), new Point(186, legendY), new Point(204, legendY));
        Text(dc, "你的轨迹" + (estimatedFrom > 0 ? "    虚线：近似尾段" : ""), 211, footerY + 22, 10, muted);
        Text(dc, "显示 " + scale.ToString("F2") + "×", Math.Max(22, w - 115), 19, 10, muted);
        dc.Pop();
    }
}
