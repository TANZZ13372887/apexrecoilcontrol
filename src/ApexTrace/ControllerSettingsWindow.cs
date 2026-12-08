using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ApexTrace;

public sealed class ControllerSettingsWindow : Window
{
    private readonly ControllerHub hub;
    public ControllerSettings Result { get; private set; }
    private PadMapping mapping;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Canvas stick = new() { Width = 155, Height = 155 };
    private readonly Canvas curve = new() { Width = 230, Height = 150 };
    private readonly TextBlock live = new() { TextWrapping = TextWrapping.Wrap, Width = 310, FontSize = 12, LineHeight = 21 };
    private readonly TextBlock status = new() { Foreground = AppTheme.Brush("Warning"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,0) };
    private readonly StackPanel mappingPanel = new();
    private readonly HashSet<TextBox> invalid = [];
    private string? learning;
    private PadFrame baseline;
    private double learnStarted, firstHit;
    private int peakAxis = -1;
    private double peakDifference, peakValue;
    private Action<int>? learnedButton;
    private ComboBox? learnCombo;
    private static Brush Blue => AppTheme.Brush("BlueLabel");
    private static Brush Subtle => AppTheme.Brush("Subtle");
    private sealed record Choice(int Index, string Name) { public override string ToString() => Name; }

    public ControllerSettingsWindow(ControllerHub hub, ControllerSettings settings)
    {
        this.hub = hub;
        Result = JsonSerializer.Deserialize<ControllerSettings>(JsonSerializer.Serialize(settings), Storage.Json)!;
        mapping = hub.Mapping(Result);
        Title = "apexrecoilcontrol · 手柄设置 / ALC"; Width = 960; Height = 760; MinWidth = 850; MinHeight = 650;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppTheme.Brush("DialogBase"); Foreground = AppTheme.Brush("Text");
        FontFamily = new FontFamily("Microsoft YaHei UI"); FontSize = 12;
        if (Application.Current?.MainWindow is FrameworkElement main)
            foreach (Type type in new[] { typeof(Button), typeof(TextBox), typeof(ComboBox), typeof(ComboBoxItem), typeof(Slider), typeof(TabItem) })
                if (main.TryFindResource(type) is Style style) Resources[type] = style;
        var root = new Grid { Margin = new Thickness(20) }; Content = root;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); root.RowDefinitions.Add(new RowDefinition()); root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var title = new StackPanel(); root.Children.Add(title);
        title.Children.Add(new TextBlock { Text = "手柄输入与 ALC", FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Blue });
        title.Children.Add(new TextBlock { Text = hub.Selected?.ToString() ?? "未连接手柄 · 可先编辑训练参数", Foreground = Subtle, Margin = new Thickness(0,6,0,9) });
        title.Children.Add(new TextBlock { Text = "ALC 范围取自本机游戏设置资源；响应和速度转换为训练近似，尚未实测匹配 Apex。", Foreground = AppTheme.Brush("Warning"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) });
        var body = new Grid(); Grid.SetRow(body,1); root.Children.Add(body);
        body.ColumnDefinitions.Add(new ColumnDefinition()); body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(335) });
        var tabs = new TabControl { Background = AppTheme.Brush("DialogCard"), Foreground = Foreground, BorderThickness = new Thickness(0), Padding = new Thickness(4) }; body.Children.Add(tabs);
        tabs.Items.Add(Tab("普通设置", BuildStandard())); tabs.Items.Add(Tab("ALC", BuildAlc()));
        BuildMapping(); tabs.Items.Add(Tab("设备映射", mappingPanel));
        var preview = new StackPanel { Margin = new Thickness(18,3,0,0) }; Grid.SetColumn(preview,1); body.Children.Add(preview);
        preview.Children.Add(new TextBlock { Text = "摇杆实时预览", Foreground = Blue, FontSize = 15 });
        preview.Children.Add(stick); preview.Children.Add(live);
        preview.Children.Add(new TextBlock { Text = "训练响应曲线", Foreground = Blue, Margin = new Thickness(0,16,0,5) });
        preview.Children.Add(curve);
        preview.Children.Add(new TextBlock { Text = "横轴：摇杆偏转　纵轴：训练响应\nHID 显示主机报告接收率；SDL / XInput 状态接口不提供可验证的回报率。", Foreground = Subtle, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,7,0,0) });
        preview.Children.Add(status);
        var footer = new DockPanel { Margin = new Thickness(0,15,0,0) }; Grid.SetRow(footer,2); root.Children.Add(footer);
        var save = Button("保存并应用", (_,_) => Save()); DockPanel.SetDock(save,Dock.Right); footer.Children.Add(save);
        var cancel = Button("取消", (_,_) => Close()); DockPanel.SetDock(cancel,Dock.Right); footer.Children.Add(cancel);
        footer.Children.Add(new TextBlock { Text = "设置保存在本机，保存后应用于当前练习。", Foreground = Subtle, VerticalAlignment = VerticalAlignment.Center });
        timer.Tick += (_,_) => RefreshPreview(); timer.Start();
        Closed += (_,_) => timer.Stop(); RefreshPreview();
    }
    private TabItem Tab(string name, FrameworkElement panel) => new() { Foreground = Foreground, Header = new TextBlock { Text = name, Foreground = AppTheme.Brush("Text") }, Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(12) } };
    private static Button Button(string text, RoutedEventHandler action)
    {
        var b = new Button { Content = text, Padding = new Thickness(12,8,12,8), Margin = new Thickness(0,0,8,0) }; b.Click += action; return b;
    }
    private static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Subtle, FontSize = 11, Margin = new Thickness(0,0,0,12) };
    private void Number(StackPanel panel, string label, double minimum, double maximum, double step, double value, Action<double> set)
    {
        var row = new StackPanel { Margin = new Thickness(0,0,0,13) };
        row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,0,0,5) });
        var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) }); row.Children.Add(grid);
        var slider = new Slider { Minimum = minimum, Maximum = maximum, TickFrequency = step, IsSnapToTickEnabled = true, Value = value, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,10,0) };
        var box = new TextBox { Text = value.ToString("0.###", CultureInfo.InvariantCulture), Padding = new Thickness(6), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(slider, label + " 滑块"); System.Windows.Automation.AutomationProperties.SetName(box,label);
        Grid.SetColumn(box,1); grid.Children.Add(slider); grid.Children.Add(box);
        bool updating = false;
        slider.ValueChanged += (_,_) => { if (updating) return; set(slider.Value); box.Text = slider.Value.ToString("0.###", CultureInfo.InvariantCulture); invalid.Remove(box); box.BorderBrush = Brushes.Gray; RefreshCurve(); };
        void Apply()
        {
            if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) && v >= minimum && v <= maximum)
            {
                invalid.Remove(box); box.BorderBrush = Brushes.Gray; updating = true; slider.Value = v; updating = false; set(v); RefreshCurve();
            }
            else { invalid.Add(box); box.BorderBrush = Brushes.OrangeRed; status.Text = $"{label}：范围 {minimum}–{maximum}。"; }
        }
        box.LostKeyboardFocus += (_,_) => Apply(); box.KeyDown += (_,e) => { if (e.Key == System.Windows.Input.Key.Enter) Apply(); };
        panel.Children.Add(row);
    }
    private ComboBox Select<T>(StackPanel panel, string label, IEnumerable<T> values, T selected, Action<T> set)
    {
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,0,0,5) });
        var combo = new ComboBox { ItemsSource = values, SelectedItem = selected, Padding = new Thickness(6), Margin = new Thickness(0,0,0,13) };
        combo.SelectionChanged += (_,_) => { if (combo.SelectedItem is T v) { set(v); RefreshCurve(); } }; panel.Children.Add(combo); return combo;
    }
    private StackPanel BuildStandard()
    {
        var p = new StackPanel();
        p.Children.Add(Hint("普通参数在 ALC 关闭时生效。各倍率系数和训练姿态对两种模式均有效。"));
        Number(p,"开镜灵敏度（普通模式）",1,8,1,Result.AdsSensitivity,v => Result.AdsSensitivity = (int)Math.Round(v));
        string[] curves = ["经典 Classic", "平稳 Steady", "精确 Fine Aim", "高速 High Velocity", "线性 Linear"];
        Select(p,"响应曲线",curves,curves[(int)Result.Curve],v => Result.Curve = (PadCurve)Array.IndexOf(curves,v));
        Number(p,"瞄准死区（%）",0,50,.5,Result.Deadzone*100,v => Result.Deadzone = v/100);
        string[] modes = ["始终开镜（使用所选倍镜）", "按住 LT / L2 开镜", "腰射练习"];
        Select(p,"训练姿态",modes,modes[(int)Result.AimMode],v => Result.AimMode = (PadAimMode)Array.IndexOf(modes,v));
        var perOptic = new CheckBox { Content = "启用各倍率独立 ADS 系数", IsChecked = Result.PerOpticEnabled, Margin = new Thickness(0,0,0,12), Foreground = Foreground };
        perOptic.Checked += (_,_) => Result.PerOpticEnabled = true; perOptic.Unchecked += (_,_) => Result.PerOpticEnabled = false; p.Children.Add(perOptic);
        for (int i = 0; i < 4; i++) { int index = i; Number(p,$"{i+1}× ADS 系数",.2,10,.2,Result.OpticAds[i],v => Result.OpticAds[index] = v); }
        var actions = new WrapPanel();
        actions.Children.Add(Button("导出配置", (_,_) => Export())); actions.Children.Add(Button("导入配置", (_,_) => Import())); p.Children.Add(actions);
        return p;
    }
    private StackPanel BuildAlc()
    {
        var p = new StackPanel();
        var enabled = new CheckBox { Content = "启用 ALC 自定义视角", IsChecked = Result.AlcEnabled, Foreground = Foreground, Margin = new Thickness(0,0,0,12) };
        enabled.Checked += (_,_) => { Result.AlcEnabled = true; RefreshCurve(); }; enabled.Unchecked += (_,_) => { Result.AlcEnabled = false; RefreshCurve(); }; p.Children.Add(enabled);
        p.Children.Add(Hint("滑块范围与步进取自本机 v3.0.3.65。数值框可在范围内细调。加速时间与延迟按游戏的 0–100% 显示，训练模型以 0–1 秒近似计算。"));
        Number(p,"死区（%）",0,50,2.5,Result.AlcDeadzone*100,v => Result.AlcDeadzone=v/100);
        Number(p,"输入范围极限（%）",1,30,1,Result.OuterThreshold*100,v => Result.OuterThreshold=v/100);
        Number(p,"响应曲线（ALC）",0,30,1,Result.ResponseCurve,v=>Result.ResponseCurve=v);
        p.Children.Add(Hint("非开镜转向（在腰射练习或 LT 切换姿态下生效）"));
        Number(p,"左右视角速度",0,500,10,Result.HipYaw,v=>Result.HipYaw=v);
        Number(p,"上下视角速度",0,500,10,Result.HipPitch,v=>Result.HipPitch=v);
        Number(p,"左右视角额外速度",0,250,10,Result.HipExtraYaw,v=>Result.HipExtraYaw=v);
        Number(p,"上下视角额外速度",0,250,10,Result.HipExtraPitch,v=>Result.HipExtraPitch=v);
        Number(p,"转向加速时间（%）",0,100,5,Result.HipRampTime*100,v=>Result.HipRampTime=v/100);
        Number(p,"转向加速延迟（%）",0,100,5,Result.HipRampDelay*100,v=>Result.HipRampDelay=v/100);
        p.Children.Add(Hint("开镜转向"));
        Number(p,"开镜左右视角速度",0,500,10,Result.AdsYaw,v=>Result.AdsYaw=v);
        Number(p,"开镜上下视角速度",0,500,10,Result.AdsPitch,v=>Result.AdsPitch=v);
        Number(p,"开镜左右额外速度",0,250,10,Result.AdsExtraYaw,v=>Result.AdsExtraYaw=v);
        Number(p,"开镜上下额外速度",0,250,10,Result.AdsExtraPitch,v=>Result.AdsExtraPitch=v);
        Number(p,"开镜加速时间（%）",0,100,5,Result.AdsRampTime*100,v=>Result.AdsRampTime=v/100);
        Number(p,"开镜加速延迟（%）",0,100,5,Result.AdsRampDelay*100,v=>Result.AdsRampDelay=v/100);
        p.Children.Add(Hint("目标补偿需要目标系统，不属于当前无靶轨迹练习。")); return p;
    }
    private void BuildMapping()
    {
        mappingPanel.Children.Clear();
        mappingPanel.Children.Add(Hint("映射按设备接口单独保存。同一手柄的 SDL 和 HID 接口可分别映射。识别时先松开摇杆 / 扳机，再沿提示方向操作。HID 优先用于高回报率读取，SDL 优先用于已知型号的自动映射。"));
        string[] names = hub.Selected?.AxisNames ?? [];
        var choices = new[] { new Choice(-1,"未映射") }.Concat(names.Select((name,i)=>new Choice(i,name))).ToArray();
        void Axis(string label, string id, int value, Action<int> set)
        {
            var row = new StackPanel { Margin = new Thickness(0,0,0,12) }; row.Children.Add(new TextBlock { Text=label, Margin=new Thickness(0,0,0,5) });
            var combo = new ComboBox { ItemsSource=choices, SelectedItem=choices.FirstOrDefault(c=>c.Index==value), Padding=new Thickness(5) }; combo.SelectionChanged += (_,_)=> { if(combo.SelectedItem is Choice c)set(c.Index); }; row.Children.Add(combo);
            row.Children.Add(Button("识别：" + (id=="x"?"向右推右摇杆":id=="y"?"向下推右摇杆":"按住对应扳机"),(_,_)=>BeginLearn(id,combo,null))); mappingPanel.Children.Add(row);
        }
        Axis("右摇杆水平轴","x",mapping.RightX,v=>mapping.RightX=v); Axis("右摇杆垂直轴","y",mapping.RightY,v=>mapping.RightY=v);
        Axis("LT / L2 轴","lt",mapping.LeftTrigger,v=>mapping.LeftTrigger=v); Axis("RT / R2 轴","rt",mapping.RightTrigger,v=>mapping.RightTrigger=v);
        mappingPanel.Children.Add(Button("以当前摇杆位置校准中心",(_,_)=> { var state=hub.Latest; mapping.CenterX=state.Axis(mapping.RightX); mapping.CenterY=state.Axis(mapping.RightY); status.Text="已记录当前摇杆中心。"; }));
        void Bind(string label, int value, Action<int> set, string none="未绑定")
        {
            var options = new[] { new Choice(-1,none) }.Concat(Enumerable.Range(0,64).Select(i=>new Choice(i, i>=60 ? $"按键 {i} · HID方向键" : $"按键 {i}"))).ToArray();
            var row=new StackPanel { Margin=new Thickness(0,13,0,0) }; row.Children.Add(new TextBlock { Text=label, Margin=new Thickness(0,0,0,5) });
            var combo=new ComboBox { ItemsSource=options, SelectedItem=options.First(c=>c.Index==value), Padding=new Thickness(5) }; combo.SelectionChanged+=(_,_)=> {if(combo.SelectedItem is Choice c)set(c.Index);}; row.Children.Add(combo);
            row.Children.Add(Button("识别按键",(_,_)=>BeginLearn("button",combo,set))); mappingPanel.Children.Add(row);
        }
        Bind("开火按钮（可替代扳机轴）",mapping.FireButton,v=>mapping.FireButton=v,"使用 RT / R2 轴");
        Bind("开镜按钮（可替代扳机轴）",mapping.AimButton,v=>mapping.AimButton=v,"使用 LT / L2 轴");
        Bind("重置",mapping.ResetButton,v=>mapping.ResetButton=v); Bind("播放 / 停止演示",mapping.DemoButton,v=>mapping.DemoButton=v);
        Bind("下一把武器",mapping.NextWeaponButton,v=>mapping.NextWeaponButton=v); Bind("上一把武器",mapping.PreviousWeaponButton,v=>mapping.PreviousWeaponButton=v);
        Bind("下一个倍镜",mapping.NextOpticButton,v=>mapping.NextOpticButton=v); Bind("上一个倍镜",mapping.PreviousOpticButton,v=>mapping.PreviousOpticButton=v);
        mappingPanel.IsEnabled=hub.Selected!=null;
    }
    private void BeginLearn(string kind, ComboBox combo, Action<int>? set)
    {
        if (!hub.Latest.Connected) { status.Text="请先连接并选择手柄。"; return; }
        baseline=hub.Latest; learning=kind; learnCombo=combo; learnedButton=set; learnStarted=ControllerHub.Now; firstHit=0; peakAxis=-1; peakDifference=0;
        status.Text=kind=="button"?"请按下要绑定的按键。":"请按提示方向操作并保持约一秒。";
    }
    private void RefreshPreview()
    {
        var frame=hub.Latest; Point point=mapping.Stick(frame);
        stick.Children.Clear();
        stick.Children.Add(new Ellipse { Width=140, Height=140, Stroke=Subtle, StrokeThickness=1, Margin=new Thickness(7) });
        var dot=new Ellipse { Width=10,Height=10,Fill=Blue }; Canvas.SetLeft(dot,72+point.X*65); Canvas.SetTop(dot,72+point.Y*65); stick.Children.Add(dot);
        string rate="状态接口：回报率不可测";
        if(hub.Selected?.HasRawReports==true) {var stats=hub.Meter.Snapshot(ControllerHub.Now);rate=$"主机接收 {stats.Rate:F0} 报告/秒\n间隔中位 {stats.MedianMs:F3}ms / P95 {stats.P95Ms:F3}ms";}
        live.Text=$"{(frame.Connected?"已连接":"未连接 / 已断开")}\nX {point.X:F3}　Y {point.Y:F3}\nLT {mapping.Trigger(frame,false):P0}　RT {mapping.Trigger(frame,true):P0}\n{rate}\n缓冲溢出累计 {hub.Queue.Dropped}";
        if(learning!=null)
        {
            if(ControllerHub.Now-learnStarted>8){learning=null;status.Text="识别超时，请重试。";}
            else if(learning=="button")
            {
                ulong pressed=frame.Buttons & ~baseline.Buttons;
                if(pressed!=0){int index=BitOperations.TrailingZeroCount(pressed);learnedButton?.Invoke(index);SelectChoice(learnCombo!,index);learning=null;status.Text="按键已绑定。";}
            }
            else
            {
                for(int i=0;i<Math.Min(16,hub.Selected?.AxisNames.Length??0);i++)
                {
                    double diff=Math.Abs(frame.Axis(i)-baseline.Axis(i));
                    if(diff>.4 && diff>peakDifference){peakDifference=diff;peakAxis=i;peakValue=frame.Axis(i);if(firstHit==0)firstHit=ControllerHub.Now;}
                }
                if(peakAxis>=0 && ControllerHub.Now-firstHit>.7)
                {
                    double sign=peakValue>=baseline.Axis(peakAxis)?1:-1;
                    if(learning=="x"){mapping.RightX=peakAxis;mapping.RightXSign=sign;mapping.CenterX=baseline.Axis(peakAxis);}
                    else if(learning=="y"){mapping.RightY=peakAxis;mapping.RightYSign=sign;mapping.CenterY=baseline.Axis(peakAxis);}
                    else if(learning=="lt"){mapping.LeftTrigger=peakAxis;mapping.LeftTriggerRest=baseline.Axis(peakAxis);mapping.LeftTriggerFull=peakValue;}
                    else {mapping.RightTrigger=peakAxis;mapping.RightTriggerRest=baseline.Axis(peakAxis);mapping.RightTriggerFull=peakValue;}
                    SelectChoice(learnCombo!,peakAxis); learning=null;status.Text="已识别轴和方向 / 端点。";
                }
            }
        }
        RefreshCurve();
    }
    private static void SelectChoice(ComboBox combo,int index) => combo.SelectedItem=combo.Items.Cast<Choice>().FirstOrDefault(c=>c.Index==index);
    private void RefreshCurve()
    {
        curve.Children.Clear();
        var line=new Polyline { Stroke=Blue,StrokeThickness=2 };
        double deadzone=Result.AlcEnabled?Result.AlcDeadzone:Result.Deadzone, outer=Result.AlcEnabled?Result.OuterThreshold:.03;
        for(int i=0;i<=100;i++){var p=ControllerMotion.Shape(new Point(i/100.0,0),deadzone,outer,ControllerMotion.Exponent(Result));line.Points.Add(new Point(5+i*2.15,140-p.X*130));}
        curve.Children.Add(new Line { X1=5,Y1=140,X2=220,Y2=140,Stroke=Subtle }); curve.Children.Add(new Line {X1=5,Y1=140,X2=5,Y2=10,Stroke=Subtle});curve.Children.Add(line);
    }
    private void Save()
    {
        try
        {
            System.Windows.Input.Keyboard.ClearFocus(); if(invalid.Count>0)throw new InvalidDataException("请先修正红框中的数值。");Result.Validate();
            if (hub.Selected != null && new[] { mapping.RightX,mapping.RightY,mapping.LeftTrigger,mapping.RightTrigger }.Any(i=>i>=hub.Selected.AxisNames.Length))
                throw new InvalidDataException("存在当前设备没有的轴，请在设备映射中重新选择 / 识别。");
            Result.DeviceKey=hub.Selected?.Key??Result.DeviceKey; DialogResult=true;
        }
        catch(Exception e){status.Text=e.Message;}
    }
    private void Export()
    {
        var picker=new SaveFileDialog {Filter="手柄配置 (*.json)|*.json",FileName="apexrecoilcontrol-controller.json"};
        if(picker.ShowDialog(this)==true)try{Result.Validate();System.IO.File.WriteAllText(picker.FileName,JsonSerializer.Serialize(Result,Storage.Json));status.Text="配置已导出。";}catch(Exception e){status.Text=e.Message;}
    }
    private void Import()
    {
        var picker=new OpenFileDialog {Filter="手柄配置 (*.json)|*.json"};
        if(picker.ShowDialog(this)!=true)return;
        try
        {
            if(new System.IO.FileInfo(picker.FileName).Length>1024*1024)throw new InvalidDataException("配置文件过大。");
            var loaded=JsonSerializer.Deserialize<ControllerSettings>(System.IO.File.ReadAllText(picker.FileName),Storage.Json)??throw new InvalidDataException("配置无效。");loaded.Validate();loaded.DeviceKey=hub.Selected?.Key??loaded.DeviceKey;
            // Reopen against the imported draft so all controls reflect the loaded values.
            var dialog=new ControllerSettingsWindow(hub,loaded){Owner=this};
            if(dialog.ShowDialog()==true){Result=dialog.Result;DialogResult=true;}
        }
        catch(Exception e){status.Text=e.Message;}
    }
}
