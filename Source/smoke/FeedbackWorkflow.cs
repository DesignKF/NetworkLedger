using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetworkLedger;

static class FeedbackWorkflow
{
    static void Check(bool ok,string test)
    {
        if(!ok) throw new Exception("FAIL "+test);
        Console.WriteLine("PASS "+test);
    }
    static void Pump(Func<bool>? ready=null)
    {
        var deadline=DateTime.UtcNow.AddSeconds(8);
        do
        {
            Dispatcher.CurrentDispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
            if(ready==null || ready()) return;
            Thread.Sleep(10);
        }while(DateTime.UtcNow<deadline);
        throw new TimeoutException("Waiting for WPF feedback");
    }

    static Flow TestExit()
    {
        using var child=Process.Start(new ProcessStartInfo(Environment.ProcessPath!,"--inspection-child"){
            CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,UseShellExecute=false,RedirectStandardInput=true})!;
        using var original=new ProcessInstance(child.Id);
        var now=DateTimeOffset.Now;
        var row=new Flow(new(original.Image,child.Id,"192.0.2.1",443,4000,true,original.Created),now,now,true,40,50,false);
        Check(Inspection.Describe(row,(_,p)=>p.Image)==original.Image,"live handle matches recorded image and creation time");
        Check(Inspection.Describe(row).Contains("Windows services"),"live child process inspection");
        Check(Inspection.Describe(row with {Key=row.Key with {ProcessCreated=original.Created-1}},
            (_,_)=>throw new Exception("Inspected a reused PID"))==Inspection.Ended,"same PID and image, different creation time rejected");
        Check(Inspection.Describe(row with {Key=row.Key with {ProcessCreated=0}})==Inspection.Unverified,"no guessing on legacy records");
        var result=Inspection.Describe(row,(_,_)=>
        {
            child.StandardInput.Close();
            if(!child.WaitForExit(6000)) throw new TimeoutException();
            throw new InvalidOperationException("Exit during lookup");
        });
        Check(result==Inspection.Ended && Inspection.Describe(row)==Inspection.Ended,"exit before or during inspection");
        return row;
    }

    sealed class FakeService(Action<string> observe):HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var file=((MultipartFormDataContent)request.Content!).Single();
            if(request.Method!=HttpMethod.Post || request.Headers.GetValues("x-apikey").Single()!="sampleKey" ||
                await file.ReadAsStringAsync(token)!="fixture") throw new Exception("Unexpected upload");
            observe(file.Headers.ContentDisposition!.FileName!.Trim('"'));
            return new(HttpStatusCode.OK){Content=new StringContent("""{"data":{"id":"test"}}""")};
        }
    }

    static void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void ClickItem(MenuItem item)=>item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    static void CaptureView(Window window,string name)
    {
        window.UpdateLayout();
        var image=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
        image.Render(window);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream=File.Create(Path.Combine(AppContext.BaseDirectory,name+".png"));
        encoder.Save(stream);
    }

    static void Modal<T>(Action open,Action<T> verify) where T:Window
    {
        Exception? failure=null;
        bool ran=false;
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>
        {
            var dialog=Application.Current.Windows.OfType<T>().Single();
            try{ran=true;verify(dialog);}
            catch(Exception e){failure=e;}
            finally{if(dialog.IsVisible) dialog.Close();}
        }));
        open();
        if(failure!=null) throw failure;
        if(!ran) throw new Exception("Expected a modal decision");
    }
    internal static void Run(Application app)
    {
        var ended=TestExit();
        var temp=Directory.CreateTempSubdirectory("Ledger-feedback-");
        string history=Path.Combine(temp.FullName,"History"),path=Path.Combine(temp.FullName,"fixture.exe");
        File.WriteAllText(path,"fixture");
        var sample=ended with {Key=ended.Key with {App=path},Last=DateTimeOffset.Now.AddSeconds(-1)};
        var unknown=ended with {Key=ended.Key with {App="[Unattributed]"},Last=DateTimeOffset.Now.AddSeconds(-2)};
        File.WriteAllText(Path.Combine(temp.FullName,"connections.json"),System.Text.Json.JsonSerializer.Serialize(new[]{ended,sample,unknown}));
        var w=new Dashboard(new Ledger(history)){Left=-14000,Top=-14000,WindowStartupLocation=WindowStartupLocation.Manual,ShowInTaskbar=false};
        var table=w.FlowTable;
        MenuItem ScanItem(Flow f,bool enabled)
        {
            table.ScrollIntoView(f);
            table.UpdateLayout();
            var row=(DataGridRow)table.ItemContainerGenerator.ContainerFromItem(f);
            var menu=row.ContextMenu??throw new Exception("No connection menu");
            menu.PlacementTarget=row;
            menu.Opacity=0;
            menu.IsOpen=true;
            Pump();
            var actions=menu.Items.OfType<MenuItem>().ToArray();
            Check(row.IsSelected && actions.Length==11 &&
                actions[0].IsEnabled==enabled && actions[9].IsEnabled==enabled && actions[10].IsEnabled==enabled &&
                actions[1].IsEnabled && actions[2].IsEnabled,
                "menu targets selected flow, available="+enabled);
            menu.IsOpen=false;
            return actions.Last();
        }
        try
        {
            int uploads=0;
            string? uploaded=null;
            w.ScanTransport=()=>new FakeService(name=>{uploaded=name;uploads++;});
            w.Show();
            w.FlowNav.IsChecked=true;
            Pump();
            for(int i=0;i<2;i++)
            {
                w.ThemeChoice.SelectedIndex=i;
                Pump();
                Check(Appearance.Dark==(i==1),"active theme "+i);
                table.Focus();
                table.SelectedIndex=0;
                table.CurrentCell=new DataGridCellInfo(table.Items[0],table.Columns[0]);
                table.UpdateLayout();
                table.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(table),0,Key.Down)
                    {RoutedEvent=Keyboard.KeyDownEvent});
                Check(table.SelectedIndex==1,$"Down selects next connection ({table.SelectedIndex} of {table.Items.Count})");
                table.SelectedItem=ended;
                Click(w.InspectButton);
                Pump(()=>w.InspectionNotice.Message.Text==Inspection.Ended);
                Check(Equals(table.SelectedItem,ended) && w.FlowGraph.IsVisible && w.FlowDetail.Text.Contains("192.0.2.1") &&
                    w.InspectionNotice.IsVisible && w.InspectionNotice.Message.Foreground==Appearance.Brush("Ink"),
                    "ended notice stays inline with selection and history");
                w.Background=Appearance.Brush("BaseFill");
                CaptureView(w,"flow-"+i);
                w.FlowQuery.Focus();
                Modal<DecisionDialog>(()=>DecisionDialog.Ask(w,"Clear connections","Clear saved connection history?"),d=>
                {
                    Check(d.Cancel.IsKeyboardFocused && d.Cancel.IsCancel && d.Background==Appearance.Brush("BaseFill") &&
                        AutomationProperties.GetHelpText(d.Cancel)==d.Question.Text,"themed decision starts on accessible Cancel");
                    d.Cancel.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                    Check(d.Accept.IsKeyboardFocused,"Tab reaches action");
                    CaptureView(d,"confirm-"+i);
                    Click(d.Cancel);
                });
                Check(w.FlowQuery.IsKeyboardFocused,"focus returns to originating field");
                Modal<ColorPicker>(()=>new ColorPicker("Accent","#224488"){Owner=w}.ShowDialog(),d=>
                    Check(d.Hex.IsKeyboardFocused,"color dialog focuses hex input"));
                ScanItem(unknown,false);
                var action=ScanItem(sample,true);
                table.SelectedItem=unknown;
                Modal<VirusTotalDialog>(()=>ClickItem(action),d=>
                {
                    Check(d.ApiKey.IsKeyboardFocused && d.FilePath.Text==path && d.Cancel.IsCancel && !d.Upload.IsEnabled,
                        "first scan focuses API key, preserves clicked path");
                    d.ApiKey.Password="sampleKey";
                    Click(d.Upload);
                });
                Pump(()=>w.ReportButton.IsVisible);
                Check(uploaded=="fixture.exe" && uploads==2*i+1,"only the pinned fixture was submitted");
                ClickItem(ScanItem(sample,true));
                Pump(()=>uploads==2*i+2 && w.ReportButton.IsVisible);
                Check(w.ScanStatus.Text.Contains("accepted"),"second scan uploads with one click");
                Click((Button)((DockPanel)w.ScanPanel.Child).Children[0]);
                Check(!w.ScanPanel.IsVisible,"forget key clears session");
            }
            w.FlowMode.SelectedIndex=1;
            w.ShowFlows(ended.Last);
            table.SelectedItem=ended;
            Click(w.InspectButton);
            w.ShowFlows(ended.Last.AddMinutes(1));
            Pump(()=>w.InspectionNotice.Message.Text==Inspection.Ended);
            Check(Equals(table.SelectedItem,ended) && w.FlowGraph.IsVisible && w.FlowSummary.Text.Contains("recorded selection"),
                "active filter retains inspected history after timeout");
            w.FlowMode.SelectedIndex=2;
            Pump();
            var group=(DataGridRow)table.ItemContainerGenerator.ContainerFromIndex(0);
            Check(group.ContextMenu==null,"no per-file actions on aggregate rows");
        }
        finally{w.Shutdown();w.Close();temp.Delete(true);app.Shutdown();}
    }
}
