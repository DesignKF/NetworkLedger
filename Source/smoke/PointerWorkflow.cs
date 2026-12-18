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
        Task.Delay(ms).ContinueWith(_=>frame.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>frame.Continue=false)));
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
        Pump(65);
    }
    static void Drag(Dashboard window,FrameworkElement handle,int dx=0,int dy=0)
    {
        if(handle is Thumb)
        {
            handle.BringIntoView();
            Pump(120);
        }
        var center=new Point(handle.ActualWidth/2,handle.ActualHeight/2);
        var start=handle.PointToScreen(center);
        var end=handle.PointToScreen(new Point(center.X+dx,center.Y+dy));
        MoveTo(start);
        for(int attempt=0;attempt<10 && !handle.IsMouseOver;attempt++)Pump(50);
        Check(GetForegroundWindow()==new WindowInteropHelper(window).Handle && handle.IsMouseOver,
            $"native hit on {handle.GetType().Name} {handle.Cursor} at {start}, actual {Mouse.DirectlyOver}");
        var slot=handle.Parent as Grid;
        Rect Bounds(FrameworkElement e)=>new(Canvas.GetLeft(e),Canvas.GetTop(e),e.ActualWidth,e.ActualHeight);
        Rect? expected=null;
        mouse_event(2,0,0,0,0);
        try
        {
            Pump();
            if(dx!=0 || dy!=0)
            {
                Check(handle.IsMouseCaptured,"pointer capture");
                var ghost=window.WidgetGrid.Children.OfType<Border>().Single();
                Rect original=Bounds(slot!);
                Rect first=Bounds(ghost);
                for(int i=1;i<=6;i++)
                {
                    MoveTo(start+(end-start)*(i/6d));
                    if(i==3)Check(ghost.IsVisible && Bounds(ghost)!=first && Bounds(slot!)==original,"live ghost moves with pointer before release");
                }
                Pump(120);
                window.UpdateLayout();
                bool blocked=window.LayoutStatus.Text.StartsWith("Occupied");
                expected=blocked?original:Bounds(ghost);
                Check(ghost.IsVisible && ghost.Child!=null && !ghost.IsHitTestVisible,"visible non-intercepting preview");
                Console.WriteLine("Preview "+window.LayoutStatus.Text);
            }
        }
        finally{mouse_event(4,0,0,0,0);Pump(80);}
        window.UpdateLayout();
        if(expected.HasValue)Check(Bounds(slot!)==expected.Value,$"drop {Bounds(slot!)} matches visible preview or rejects occupied placement {expected.Value}");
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
            void WidthTo(double right)
            {
                Drag(w,Grip(4,HorizontalAlignment.Right,VerticalAlignment.Center),(int)Math.Round(right-Draft()[4].Right),0);
                Check(Math.Abs(Draft()[4].Right-right)<1.1,$"chart right {Draft()[4].Right} at {right}, inspector {w.Inspector.IsVisible}");
            }
            void Place(int id,int x,int y)
            {
                var box=Draft()[id];
                Drag(w,Grip(id,HorizontalAlignment.Center,VerticalAlignment.Center),x-(int)box.X,y-(int)box.Y);
                Check(Draft()[id]==(box with{X=x,Y=y}) && Placement.Valid(Draft()),$"placed {id} at {x},{y}");
            }
            WidthTo(w.WidgetScroll.ViewportWidth);
            WidthTo(400);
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
            WidthTo(w.WidgetScroll.ViewportWidth);
            WidthTo(431);
            foreach(double scale in new[]{1.25,1.5})
            {
                w.Workspace.LayoutTransform=new ScaleTransform(scale,scale);
                Pump(150);
                WidthTo(465);
                WidthTo(431);
            }
            w.Workspace.LayoutTransform=Transform.Identity;Pump(150);
            w.WidgetScroll.ScrollToVerticalOffset(130);Pump();
            Place(0,490,137);
            Check(Draft()[0].X>Draft()[4].Right,"card beside chart");
            w.WidgetScroll.ScrollToHome();Pump();
            Drag(w,Grip(0,HorizontalAlignment.Center,VerticalAlignment.Center),-220,0);
            Check(Draft()[0].X==490 && w.LayoutStatus.Text.StartsWith("No room"),"blocked drop reverts");
            Place(0,501,358);
            Place(4,410,112);
            Place(0,487,3);
            Check(Draft()[0].Bottom<Draft()[4].Y,"card above chart");
            Place(0,485,364);
            Check(Draft()[0].Y>Draft()[4].Bottom,"card below chart");
            var custom=Draft().ToArray();
            Drag(w,w.LayoutButton);
            w.Shutdown();w.Close();Pump();
            w=Open();
            Drag(w,w.LayoutButton);
            Check(Draft().SequenceEqual(custom),"custom arrangement survives restart");
            Drag(w,Grip(0,HorizontalAlignment.Right,VerticalAlignment.Bottom),-118,-42);
            Check(Draft()[0].Width==Placement.MinWidth(0) && Draft()[0].Height==Placement.MinHeight(0),"metric shrinks to its compact limit");
            Place(0,502,373);
            Drag(w,Grip(0,HorizontalAlignment.Right,VerticalAlignment.Bottom),42,17);
            Check(Draft()[0].Width==166 && Draft()[0].Height==85,"compact corner still draggable");
            Drag(w,w.EditTools.Children.OfType<Button>().First());
            w.Shutdown();w.Close();Pump();
            File.WriteAllText(file,JsonSerializer.Serialize(new ViewPreferences{CustomLayout=true,Placements=edited,SidebarCollapsed=true}));
            w=Open();
            Drag(w,w.LayoutButton);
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
