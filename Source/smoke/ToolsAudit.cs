using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NetworkLedger;

static class ToolsAudit
{
    public static void Run(Application app)
    {
        using var process=Process.GetCurrentProcess();
        var temp=Directory.CreateTempSubdirectory("Ledger-tools-");
        var w=new Dashboard(new Ledger(Path.Combine(temp.FullName,"History")))
        {
            Width=1220,Height=790,ShowInTaskbar=false,ShowActivated=false,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=-15000,Top=-15000
        };
        var pane=w.ToolsPaneView;
        void Pump()
        {
            w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
        }
        void Wait(int ms)
        {
            var sw=Stopwatch.StartNew();
            while(sw.ElapsedMilliseconds<ms){Pump();Thread.Sleep(20);}
        }
        void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Snapshot(string label)
        {
            process.Refresh();
            Console.WriteLine($"{label} workingMiB={process.WorkingSet64/1048576d:F1} privateMiB={process.PrivateMemorySize64/1048576d:F1} handles={process.HandleCount} threads={process.Threads.Count}");
        }
        try
        {
            w.Show();
            Pump();
            if(!w.IsLoaded || w.HomeNav.IsChecked!=true) throw new Exception("Dashboard not ready");
            Console.WriteLine($"version={Releases.Current} dashboardMs={(DateTime.Now-process.StartTime).TotalMilliseconds:F0}");
            Wait(2000);
            var cpu=process.TotalProcessorTime;
            var idle=Stopwatch.StartNew();
            Wait(10000);
            Console.WriteLine($"idleCorePercent={(process.TotalProcessorTime-cpu).TotalMilliseconds/idle.Elapsed.TotalMilliseconds*100:F2}");
            Snapshot("idle");
            pane.CheckMetered=()=>true;
            int calls=0;
            pane.CaptureDropProbe=(_,_,_)=>{
                Interlocked.Increment(ref calls);
                return System.Threading.Tasks.Task.FromResult(new DropProbeInput(DateTimeOffset.Now,
                    "Sim","Up","192.168.1.2","192.168.1.1","Test",80,true,1,"OK",true,2,"OK",true,1,"OK"));
            };
            var timings=new double[12];
            for(int i=0;i<timings.Length;i++)
            {
                var sw=Stopwatch.StartNew();
                w.ToolsNav.IsChecked=true;
                Click(pane.TabDropRecorder);
                Pump();
                timings[i]=sw.Elapsed.TotalMilliseconds;
                Click(pane.DropStartBtn);
                Wait(100);
                Click(pane.DropStopBtn);
                Pump();
                Click(pane.TabNearby);
                Click(pane.TabLanSpeed);
                Click(pane.TabLoadLatency);
                w.HomeNav.IsChecked=true;
                Pump();
                if(i==2) Snapshot("warm");
            }
            Wait(2500);
            Snapshot("after");
            Console.WriteLine($"navigationMedianMs={timings.Order().ElementAt(6):F1} probes={calls}");
            if(calls!=12 || pane.DropStopBtn.IsEnabled || pane.LanReceiverStopBtn.IsEnabled || pane.LoadLatencyCancelBtn.IsEnabled)
                throw new Exception("Diagnostics did not return to idle");
        }
        finally
        {
            w.Shutdown();
            w.Close();
            app.Shutdown();
            temp.Delete(true);
        }
    }
}
