// Compile as the smoke entry point against each revision. Never start capture or contact devices.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetworkLedger;

static class CompareDashboard
{
    [STAThread]
    static void Main()
    {
        var dir=Directory.CreateTempSubdirectory("Ledger-performance-");
        var data=new Ledger(Path.Combine(dir.FullName,"History"));
        for(int i=1;i<=250;i++)
            data.Add(DateOnly.FromDateTime(DateTime.Today),$@"C:\Sample\App{i}.exe",i*65536,false,false,adapter:"Ethernet");
        data.Save();
        File.WriteAllText(Path.Combine(dir.FullName,"view.json"),"{}");
        using var process=Process.GetCurrentProcess();
        var clock=Stopwatch.StartNew();
        var app=Program.CreateApplication();
        var w=new Dashboard(data){Width=1220,Height=790,ShowActivated=false,ShowInTaskbar=false};
        void Paint()=>w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
        try
        {
            w.Show();
            Paint();
            double startup=clock.Elapsed.TotalMilliseconds;
            var cpu=process.TotalProcessorTime;
            clock.Restart();
            var frame=new DispatcherFrame();
            Task.Delay(8000).ContinueWith(_=>w.Dispatcher.BeginInvoke(new Action(()=>frame.Continue=false)));
            Dispatcher.PushFrame(frame);
            process.Refresh();
            double idle=(process.TotalProcessorTime-cpu).TotalMilliseconds*100/clock.Elapsed.TotalMilliseconds;
            double memory=process.PrivateMemorySize64/1048576d;
            clock.Restart();
            for(int i=0;i<10;i++)
            {
                w.AppsNav.IsChecked=true;Paint();
                w.HomeNav.IsChecked=true;Paint();
            }
            double navigation=clock.Elapsed.TotalMilliseconds/20;
            clock.Restart();
            double wide=w.ActualWidth;
            if(wide<=w.MinWidth) throw new InvalidOperationException("No space for resize benchmark");
            int changes=0;
            for(int i=0;i<40;i++)
            {
                double previous=w.ActualWidth;
                w.Width=wide-(wide-w.MinWidth)*((i+1)%20)/19;
                Paint();
                if(Math.Abs(w.ActualWidth-previous)>.5) changes++;
            }
            if(changes<35) throw new InvalidOperationException($"Only {changes} actual window resizes");
            double resize=clock.Elapsed.TotalMilliseconds/40;
            if(Environment.GetEnvironmentVariable("LEDGER_SAMPLE_IMAGES")=="1")
            {
                w.Width=wide;
                w.Background=Appearance.Brush("BaseFill");
                void Snapshot(string name)
                {
                    Paint();
                    var bitmap=new RenderTargetBitmap(1220,790,96,96,PixelFormats.Pbgra32);
                    bitmap.Render(w);
                    var encoder=new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file=File.Create(Path.Combine(AppContext.BaseDirectory,"layout-"+name+".png"));
                    encoder.Save(file);
                }
                Snapshot("home");
                w.AppsNav.IsChecked=true;
                Snapshot("apps");
            }
            w.HomeNav.IsChecked=true;
            Paint();
            w.LayoutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Paint();
            var chart=w.WidgetGrid.Children.OfType<Grid>().Single(g=>(int)g.Tag==4);
            var grip=chart.Children.OfType<Thumb>().FirstOrDefault(t=>t.Cursor==Cursors.SizeNS);
            var handle=grip==null?chart.Children.OfType<Button>().Single(b=>b.Cursor==Cursors.SizeNWSE):null;
            // Move the WPF coordinate system under the stationary cursor. Both versions
            // receive a synthetic 24-pixel resize without injecting OS input.
            var translation=new TranslateTransform();
            w.WidgetGrid.RenderTransform=translation;
            var origin=Mouse.GetPosition(w.WidgetScroll);
            w.WidgetScroll.RenderTransform=new TranslateTransform(origin.X-100,origin.Y-100);
            Paint();
            double height=chart.ActualHeight;
            if(grip!=null)
                grip.RaiseEvent(new DragStartedEventArgs(0,0){RoutedEvent=Thumb.DragStartedEvent});
            else
                handle!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left)
                    {RoutedEvent=UIElement.PreviewMouseLeftButtonDownEvent});
            clock.Restart();
            for(int i=1;i<=24;i++)
            {
                translation.Y=grip==null?i:-i;
                if(grip!=null)
                    grip.RaiseEvent(new DragDeltaEventArgs(0,-1){RoutedEvent=Thumb.DragDeltaEvent});
                else
                    handle!.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice,Environment.TickCount){RoutedEvent=UIElement.MouseMoveEvent});
                Paint();
            }
            double drag=clock.Elapsed.TotalMilliseconds/24;
            if(grip!=null)
                grip.RaiseEvent(new DragCompletedEventArgs(0,-24,false){RoutedEvent=Thumb.DragCompletedEvent});
            else
                handle!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left)
                    {RoutedEvent=UIElement.PreviewMouseLeftButtonUpEvent});
            w.WidgetGrid.RenderTransform=Transform.Identity;
            Paint();
            Console.WriteLine($"Synthetic vertical drag {drag:F2} ms per update, chart {height:F0} to {chart.ActualHeight:F0}, pointer {origin}");
            if(Math.Abs(chart.ActualHeight-height)<1) throw new InvalidOperationException("Resize did not change chart height");
            Console.WriteLine(FormattableString.Invariant($"Dashboard startup {startup:F1} ms, idle CPU {idle:F2}% of one core, private {memory:F1} MiB, navigation {navigation:F1} ms, resize {resize:F1} ms"));
        }
        finally{w.Shutdown();w.Close();app.Shutdown();dir.Delete(true);}
    }
}
