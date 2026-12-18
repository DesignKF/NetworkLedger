using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NetworkLedger;

static class PointerWorkflow
{
    [DllImport("user32.dll",SetLastError=true)] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,uint x,uint y,uint data,nuint extra);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    static void Pump(int ms=45)
    {
        var frame=new DispatcherFrame();
        Task.Delay(ms).ContinueWith(_=>frame.Dispatcher.BeginInvoke(new Action(()=>frame.Continue=false)));
        Dispatcher.PushFrame(frame);
    }
    static void Check(bool ok,string name)
    {
        if(!ok)throw new Exception("FAIL "+name);
        Console.WriteLine("PASS "+name);
    }
    static void MoveTo(Point p)
    {
        if(!SetCursorPos((int)Math.Round(p.X),(int)Math.Round(p.Y)))
            throw new Exception("No interactive desktop: "+Marshal.GetLastWin32Error());
        Pump(30);
    }
    static void Drag(Dashboard window,FrameworkElement handle,int dx=0,int dy=0)
    {
        var center=new Point(handle.ActualWidth/2,handle.ActualHeight/2);
        var start=handle.PointToScreen(center);
        var end=handle.PointToScreen(new Point(center.X+dx,center.Y+dy));
        MoveTo(start);
        Check(GetForegroundWindow()==new WindowInteropHelper(window).Handle && handle.IsMouseOver,
            $"native hit on {handle.GetType().Name} {handle.Cursor} at {start}, actual {Mouse.DirectlyOver}");
        mouse_event(2,0,0,0,0);
        try
        {
            Pump();
            if(dx!=0 || dy!=0)
            {
                Check(handle.IsMouseCaptured,"pointer capture");
                for(int i=1;i<=6;i++)MoveTo(start+(end-start)*(i/6d));
                Console.WriteLine("Preview "+window.LayoutStatus.Text);
            }
        }
        finally{mouse_event(4,0,0,0,0);Pump(80);}
        Check(!handle.IsMouseCaptured,"pointer released");
    }
    public static void Run(Application app)
    {
        if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted")
            throw new InvalidOperationException("Pointer suite requires disposable GitHub-hosted Windows.");
        app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        var dir=Directory.CreateTempSubdirectory("Ledger-pointer-");
        var ledger=new Ledger(Path.Combine(dir.FullName,"History"));
        ledger.Add(DateOnly.FromDateTime(DateTime.Today),@"C:\Sample\Drive.exe",123456,false,false);
        var layout=Placement.Overview(680);
        layout[4]=new(0,0,400,246);
        layout[6]=new(0,258,400,222);
        string file=Path.Combine(dir.FullName,"view.json");
        File.WriteAllText(file,JsonSerializer.Serialize(new ViewPreferences{CustomLayout=true,Placements=layout,SidebarCollapsed=true}));
        Dashboard Open()
        {
            var window=new Dashboard(ledger){Width=1000,Height=700,WindowStartupLocation=WindowStartupLocation.Manual,Left=0,Top=0};
            window.Show();window.Activate();Pump(500);
            return window;
        }
        var w=Open();
        Placement[] Draft()=> (Placement[])typeof(Dashboard).GetField("draft",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(w)!;
        Thumb Grip(int id,HorizontalAlignment h,VerticalAlignment v)=>w.WidgetGrid.Children.OfType<Grid>()
            .Single(g=>(int)g.Tag==id).Children.OfType<Thumb>().Single(t=>t.HorizontalAlignment==h && t.VerticalAlignment==v);
        try
        {
            w.Programs.SelectedIndex=0;
            Pump();
            Check(w.Inspector.IsVisible,"selected application inspector open");
            Drag(w,w.LayoutButton);
            Check(w.EditTools.IsVisible && !w.SnapLayout.IsChecked.GetValueOrDefault(),"editing without snap");
            var old=Draft().ToArray();
            Console.WriteLine($"Viewport {w.WidgetScroll.ViewportWidth} × {w.WidgetScroll.ViewportHeight}");
            Drag(w,Grip(4,HorizontalAlignment.Right,VerticalAlignment.Bottom),65,18);
            Check(Draft()[4].Width>=460 && Draft()[4].Bottom<=252 && Draft()[6]==old[6],"corner grows into free width beside inspector despite downward drift");
            Drag(w,Grip(4,HorizontalAlignment.Left,VerticalAlignment.Center),32,6);
            Check(Draft()[4].X>=30 && Draft()[4].Right>=460,"left edge anchors right");
            Drag(w,Grip(4,HorizontalAlignment.Center,VerticalAlignment.Top),6,15);
            Check(Draft()[4].Y>=13 && Draft()[4].Bottom<=252,"top edge anchors bottom");
            Drag(w,Grip(4,HorizontalAlignment.Center,VerticalAlignment.Bottom),5,-10);
            Check(Draft()[4].Bottom<248,"bottom height only");
            Drag(w,Grip(4,HorizontalAlignment.Center,VerticalAlignment.Center),-12,-8);
            Check(Draft()[4].X<25 && Draft()[4].Y<12,"diagonal move");
            var edited=Draft().ToArray();
            Drag(w,w.LayoutButton);
            Check(JsonSerializer.Deserialize<ViewPreferences>(File.ReadAllText(file))!.Placements!.SequenceEqual(edited),"save via pointer");
            w.Shutdown();w.Close();Pump();
            w=Open();
            Drag(w,w.LayoutButton);
            Check(!w.Inspector.IsVisible && Draft().SequenceEqual(edited),"reopen saved layout without inspector");
            Drag(w,w.SnapLayout);
            Drag(w,Grip(4,HorizontalAlignment.Right,VerticalAlignment.Center),160,5);
            Check(Draft()[4].Width>560 && Draft()[4].Width%8==0 && Draft()[4].Height==edited[4].Height,"right edge expands with snap");
            w.WidgetScroll.ScrollToVerticalOffset(250);Pump();
            Drag(w,Grip(6,HorizontalAlignment.Right,VerticalAlignment.Center),130,3);
            Check(Draft()[6].Width>500 && Draft()[6].Height==edited[6].Height,"usage chart after scroll");
            Drag(w,w.EditTools.Children.OfType<Button>().First());
            Drag(w,w.LayoutButton);
            Check(Draft().SequenceEqual(edited),"cancel restores all positions");
            Check(Placement.Valid(Draft()),"non-overlapping layout");
        }
        finally{w.Shutdown();w.Close();app.Shutdown();dir.Delete(true);}
    }
}
