using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using HidSharp.Reports;

namespace ApexTrace;

public static class ControllerTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct VirtualDesc
    {
        public uint Version;
        public ushort Type, Padding, Vendor, Product, Axes, Buttons, Balls, Hats, Touchpads, Sensors, Padding2A, Padding2B;
        public uint ButtonMask, AxisMask;
        public IntPtr Name, TouchpadDescriptions, SensorDescriptions, Userdata, Update, SetPlayerIndex, Rumble, RumbleTriggers, Led, SendEffect, SetSensorsEnabled, Cleanup;
    }
    [DllImport("SDL3.dll", CallingConvention=CallingConvention.Cdecl)] private static extern uint SDL_AttachVirtualJoystick(ref VirtualDesc desc);
    [DllImport("SDL3.dll", CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private static extern bool SDL_DetachVirtualJoystick(uint id);
    [DllImport("SDL3.dll", CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private static extern bool SDL_SetJoystickVirtualAxis(IntPtr joystick,int axis,short value);
    [DllImport("SDL3.dll", CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] private static extern bool SDL_SetJoystickVirtualButton(IntPtr joystick,int button,[MarshalAs(UnmanagedType.I1)] bool down);
    private static readonly byte[] Descriptor = [
        0x05,0x01,0x09,0x05,0xA1,0x01,0x85,0x01,
        0x05,0x09,0x19,0x01,0x29,0x10,0x15,0x00,0x25,0x01,0x75,0x01,0x95,0x10,0x81,0x02,
        0x05,0x01,0x09,0x30,0x09,0x31,0x09,0x33,0x09,0x34,0x09,0x32,0x09,0x35,
        0x15,0x00,0x26,0xFF,0x00,0x75,0x08,0x95,0x06,0x81,0x02,
        0x09,0x39,0x15,0x00,0x25,0x07,0x75,0x04,0x95,0x01,0x81,0x42,
        0x75,0x04,0x95,0x01,0x81,0x03,0xC0];
    public static string Run()
    {
        var report=new StringBuilder("apexrecoilcontrol controller verification\n");int passed=0,failed=0;
        void Assert(bool condition,string message="Assertion failed"){if(!condition)throw new Exception(message);}
        void Near(double a,double b,double tolerance=1e-8)=>Assert(Math.Abs(a-b)<tolerance,$"{a} != {b}");
        void Check(string name,Action action){try{action();report.AppendLine("PASS "+name);passed++;}catch(Exception e){report.AppendLine("FAIL "+name+": "+e.Message);failed++;}}
        Check("ALC validates current local ranges, including response curve 30",()=>
        {
            new ControllerSettings { AlcDeadzone=.5,OuterThreshold=.3,ResponseCurve=30,HipYaw=500,AdsPitch=500,HipExtraYaw=250,AdsRampTime=1 }.Validate();
            foreach(var settings in new[] {new ControllerSettings{ResponseCurve=31},new ControllerSettings{OuterThreshold=0},new ControllerSettings{AdsYaw=501},new ControllerSettings{AdsRampTime=1.1},new ControllerSettings{Deadzone=double.NaN}})
            {bool rejected=false;try{settings.Validate();}catch(InvalidDataException){rejected=true;}Assert(rejected);}
            using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"data","controller-setting-ranges.json")));
            var ranges=doc.RootElement.GetProperty("ranges").EnumerateArray().ToArray();Assert(ranges.Length==15);
            Near(ranges.Single(r=>r.GetProperty("command").GetString()=="gamepad_custom_curve").GetProperty("maxValue").GetDouble(),30);
        });
        Check("Deleted settings are absent from controller configuration",()=>
        {
            var properties=typeof(ControllerSettings).GetProperties().Select(p=>p.Name).ToArray();
            Assert(!properties.Any(p=>p is "LookSensitivity" or "TriggerThreshold" or "InvertLook" or "InvertedLook"));
        });
        Check("Radial deadzone suppresses drift and all five curves remain monotonic",()=>
        {
            Assert(ControllerMotion.Shape(new Point(.02,.02),.05,.03,1)==new Point());
            foreach(PadCurve curve in Enum.GetValues<PadCurve>())
            {
                var s=new ControllerSettings { Curve=curve };double previous=0;
                for(int i=0;i<=1000;i++){Point p=ControllerMotion.Shape(new Point(i/1000.0,0),s.Deadzone,.03,ControllerMotion.Exponent(s));Assert(p.X>=previous-1e-12&&p.X<=1);previous=p.X;}
                Near(previous,1);
            }
            var diagonal=ControllerMotion.Shape(new Point(1,1),0,.03,1);Near(diagonal.X*diagonal.X+diagonal.Y*diagonal.Y,1);
        });
        Check("ALC yaw, pitch, ADS and each optic multiplier affect actual motion",()=>
        {
            var s=new ControllerSettings { AlcEnabled=true,AlcDeadzone=0,ResponseCurve=0,AdsYaw=100,AdsPitch=80,HipYaw=200,HipPitch=150,OpticAds=[1,2,3,4] };
            for(int optic=1;optic<=4;optic++)Near(new ControllerMotion().Integrate(new Point(1,0),.1,true,optic,s).X,10*optic);
            Near(new ControllerMotion().Integrate(new Point(0,1),.1,true,1,s).Y,8);
            Near(new ControllerMotion().Integrate(new Point(1,0),.1,false,1,s).X,20);
        });
        Check("Extra-turn ramp integration agrees at 30, 60, 144, 240, 1000 and 8000 Hz",()=>
        {
            var s=new ControllerSettings { AlcEnabled=true,AlcDeadzone=0,ResponseCurve=0,AdsYaw=100,AdsExtraYaw=200,AdsRampDelay=.2,AdsRampTime=.4 };
            foreach(int rate in new[]{30,60,144,240,1000,8000})
            {
                var model=new ControllerMotion();double sum=0;
                for(int i=0;i<rate;i++)sum+=model.Integrate(new Point(1,0),1.0/rate,true,1,s).X;
                Near(sum,220,1e-7);
            }
            var interrupted=new ControllerMotion();interrupted.Integrate(new Point(1,0),.2,true,1,s);interrupted.Integrate(new Point(),.1,true,1,s);
            Near(interrupted.Integrate(new Point(1,0),.1,true,1,s).X,10);
        });
        Check("Trigger requires release before starting and cannot restart while held",()=>
        {
            var latch=new FireLatch();Near(latch.Observe(1,true),0);Near(latch.Observe(0,true),0);Near(latch.Observe(1,true),1);
            Near(latch.Observe(1,true),0);Near(latch.Observe(.15,true),0);Near(latch.Observe(.1,true),-1);
            Near(latch.Observe(.21,true),1);Near(latch.Observe(1,false),0);Near(latch.Observe(1,true),0);
            latch.Reset();Near(latch.Observe(1,true),0);Near(latch.Observe(0,true),0);Near(latch.Observe(1,true),1);
        });
        Check("Center and trigger endpoint calibration work without a view-inversion setting",()=>
        {
            var axes=PadFrame.Neutral().Axes;axes[2]=.15f;axes[3]=-.08f;axes[5]=.5f;
            var mapping=new PadMapping { CenterX=.15f,CenterY=-.08f,RightTriggerRest=0,RightTriggerFull=1 };
            var frame=new PadFrame(0,axes,0,true);Near((mapping.Stick(frame)-new Point()).Length,0);Near(mapping.Trigger(frame,true),.5);
            mapping.FireButton=19;frame=frame with{Buttons=1UL<<19};Near(mapping.Trigger(frame,true),1);
            mapping.RightX=mapping.RightY=-1;Near((mapping.Stick(frame)-new Point()).Length,0);
        });
        Check("Mappings and all ALC settings survive configuration serialization",()=>
        {
            var s=new UserSettings { InputMode="Controller",Controller=new ControllerSettings {AlcEnabled=true,ResponseCurve=30,AdsExtraPitch=91,AdsRampDelay=.55,OpticAds=[.2,2,3,10]} };
            s.Controller.Mappings["hid:test"]=new PadMapping {RightX=7,RightY=9,RightTrigger=12,ResetButton=17};
            var restored=JsonSerializer.Deserialize<UserSettings>(JsonSerializer.Serialize(s),Storage.Json)!;restored.Validate();
            Assert(restored.InputMode=="Controller"&&restored.Controller.AlcEnabled);Near(restored.Controller.AdsExtraPitch,91);Near(restored.Controller.OpticAds[3],10);
            Assert(restored.Controller.Mappings["hid:test"].RightTrigger==12);
            bool rejected=false;try{new PadMapping{ResetButton=6}.Validate();}catch(InvalidDataException){rejected=true;}Assert(rejected);
        });
        Check("Bounded input buffer preserves order and reports overflow",()=>
        {
            var q=new PadRing(4);for(int i=0;i<6;i++)q.Enqueue(PadFrame.Neutral(i));Assert(q.Dropped==2);
            for(int i=0;i<4;i++){Assert(q.TryDequeue(out var f));Near(f.Timestamp,i);}Assert(!q.TryDequeue(out _));
        });
        Check("HID descriptor decoder reads axes, buttons, hat and rejects truncated reports",()=>
        {
            var d=new ControllerDevice{Backend="HID"};using var decoder=new HidPadReader(d,new ReportDescriptor(Descriptor));
            byte[] packet=[1,4,0,128,128,255,0,0,255,2];
            Assert(decoder.TryDecode(packet,packet.Length,1,out var f));Assert(d.AxisNames.Length==6);
            Near(d.DefaultMapping.Stick(f).X,1);Near(d.DefaultMapping.Stick(f).Y,-1);Near(d.DefaultMapping.Trigger(f,true),1);
            Assert(f.Button(2)&&f.Button(63));Assert(!decoder.TryDecode(packet,3,2,out _));
            packet[0]=9;Assert(!decoder.TryDecode(packet,packet.Length,3,out _));
        });
        Check("8000 Hz synthetic HID stream is decoded, buffered and integrated without loss",()=>
        {
            var d=new ControllerDevice{Backend="HID"};using var decoder=new HidPadReader(d,new ReportDescriptor(Descriptor));
            byte[] packet=[1,0,0,128,128,255,128,0,0,8];
            Assert(decoder.TryDecode(packet,packet.Length,0,out var calibration));d.DefaultMapping.CenterY=calibration.Axis(d.DefaultMapping.RightY);
            var q=new PadRing(2048);var meter=new ReportMeter();var model=new ControllerMotion();
            var s=new ControllerSettings { AlcEnabled=true,AlcDeadzone=0,ResponseCurve=0,AdsYaw=100,AdsPitch=0 };
            int consumed=0;double x=0,previous=0;const int total=16000;
            void Drain(){while(q.TryDequeue(out var frame)){x+=model.Integrate(d.DefaultMapping.Stick(frame),frame.Timestamp-previous,true,1,s).X;previous=frame.Timestamp;consumed++;}}
            var watch=Stopwatch.StartNew();
            for(int i=1;i<=total;i++){double t=i/8000.0;Assert(decoder.TryDecode(packet,packet.Length,t,out var frame));meter.Add(t);Assert(q.Enqueue(frame));if(i%128==0)Drain();}
            Drain();watch.Stop();Assert(consumed==total&&q.Dropped==0);Near(x,200,1e-5);
            var stats=meter.Snapshot(2);Near(stats.Rate,8000,.01);Near(stats.MedianMs,.125,1e-8);
            Assert(watch.Elapsed.TotalSeconds<2.0,$"Pipeline below 8000 reports/sec: {watch.Elapsed.TotalSeconds:F3}s");
            report.AppendLine($"INFO synthetic HID throughput: {total/Math.Max(.000001,watch.Elapsed.TotalSeconds):F0} reports/sec; no physical polling-rate claim.");
        });
        Check("SDL native backend reads an in-process virtual gamepad and cleanly disconnects",()=>
        {
            using var hub=new ControllerHub();Assert(SdlPad.Available,SdlPad.Error);
            IntPtr name=Marshal.StringToCoTaskMemUTF8("apexrecoilcontrol self-test virtual pad"),joystick=IntPtr.Zero;uint id=0;
            try
            {
                var desc=new VirtualDesc { Version=(uint)Marshal.SizeOf<VirtualDesc>(),Type=1,Axes=6,Buttons=16,ButtonMask=0xffff,AxisMask=0x3f,Name=name };
                id=SDL_AttachVirtualJoystick(ref desc);Assert(id!=0,SdlPad.Text(SdlPad.SDL_GetError()));
                joystick=SdlPad.SDL_OpenJoystick(id);Assert(joystick!=IntPtr.Zero);
                SDL_SetJoystickVirtualAxis(joystick,4,short.MinValue);SDL_SetJoystickVirtualAxis(joystick,5,short.MinValue);
                var device=hub.Discover().Single(d=>d.Backend=="SDL"&&d.SdlId==id);hub.Select(device);
                bool Wait(Func<bool> ready){var w=Stopwatch.StartNew();while(w.ElapsedMilliseconds<1200){if(ready())return true;Thread.Sleep(5);}return false;}
                Assert(Wait(()=>hub.Latest.Connected),hub.Error);
                SDL_SetJoystickVirtualAxis(joystick,2,short.MaxValue);SDL_SetJoystickVirtualAxis(joystick,5,short.MaxValue);SDL_SetJoystickVirtualButton(joystick,2,true);
                Assert(Wait(()=>hub.Latest.Axis(2)>.99&&hub.Latest.Axis(5)>.99&&hub.Latest.Button(2)),"Virtual state was not received");
                Assert(!device.HasRawReports);Assert(hub.Meter.Total==0);
                hub.Select(null);Assert(!hub.Latest.Connected);
            }
            finally{if(joystick!=IntPtr.Zero)SdlPad.SDL_CloseJoystick(joystick);if(id!=0)SDL_DetachVirtualJoystick(id);Marshal.FreeCoTaskMem(name);}
        });
        report.AppendLine($"\n{passed} passed; {failed} failed.");return report.ToString();
    }
}
