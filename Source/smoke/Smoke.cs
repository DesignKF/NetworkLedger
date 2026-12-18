using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetworkLedger;

static class Smoke
{
    sealed class DemoRouter : System.Net.Http.HttpMessageHandler
    {
        public bool Allowed=true;
        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken token)
        {
            if(request.Method!=System.Net.Http.HttpMethod.Get || request.RequestUri!.AbsolutePath!="/api/states")
                throw new Exception("Unexpected operation on simulated router");
            var body=System.Text.Json.JsonSerializer.Serialize(new[]{new {entity_id="switch.tv_access",state=Allowed?"on":"off",
                attributes=new{friendly_name="Living room TV access"}}});
            return System.Threading.Tasks.Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {Content=new System.Net.Http.StringContent(body)});
        }
    }
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(nint handle,int attribute,out int value,int size);
    [STAThread]
    static void Main()
    {
        
        if(Environment.GetCommandLineArgs().Contains("--inspection-child")){Console.ReadLine();return;}
        var app=Program.CreateApplication();
        if(Environment.GetCommandLineArgs().Contains("--pointer")){PointerWorkflow.Run(app);return;}
        if(Environment.GetCommandLineArgs().Contains("--tools-audit"))
        {
            ToolsAudit.Run(app);
            return;
        }
        if(Environment.GetCommandLineArgs().Contains("--layout"))
        {
            LayoutWorkflow.Run(app);
            return;
        }
        if(Environment.GetCommandLineArgs().Contains("--activity"))
        {
            ActivityWorkflow.Run(app);
            app.Shutdown();
            return;
        }
        if(Environment.GetCommandLineArgs().Contains("--feedback"))
        {
            ActivityWorkflow.Run(app);
            FeedbackWorkflow.Run(app);
            return;
        }
        if(Environment.GetCommandLineArgs().Contains("--devices"))
        {
            DeviceWorkflow.Run(app);
            return;
        }
        var ctor=typeof(Capture).GetConstructors().Single();
        var il=ctor.GetMethodBody()!.GetILAsByteArray()!;
        int CallAt(string name)
        {
            for(int i=0;i<il.Length-4;i++)
            {
                if(il[i]!=0x6f && il[i]!=0x28) continue;
                int token=BitConverter.ToInt32(il,i+1);
                if((token>>24)==0x0a && ctor.Module.ResolveMethod(token)?.Name==name) return i;
            }
            throw new Exception("Missing TraceEvent call "+name);
        }
        if(CallAt("EnableKernelProvider")>=CallAt("get_Source")) throw new Exception("ETW start order");
        Console.WriteLine("PASS: compiled capture enables kernel provider before reading Source");
        var myPath=Environment.ProcessPath!;
        AccessWorkflow.Run(myPath);
        System.Threading.Tasks.Task.Run(async ()=>
        {
            using var user=System.Security.Principal.WindowsIdentity.GetCurrent();
            using var host=new Management(user.User!);
            int calls=0;
            var server=host.Serve(req=>{calls++;return new Reply([new("mock",1,2,3,4,false)]);},s=>Console.WriteLine("Management test: "+s));
            try
            {
                await Management.Call(".",new string('0',64),new Request("snapshot"));
                throw new Exception("Invalid host fingerprint accepted");
            }
            catch(System.Security.Authentication.AuthenticationException){}
            var snapshot=await Management.Call(".",host.Pin,new Request("snapshot"));
            if(snapshot.Apps.Single().Download!=3 || calls!=1) throw new Exception("Management snapshot failed");
            host.Dispose();
            await server;
        }).GetAwaiter().GetResult();
        Console.WriteLine("PASS: Windows named pipe with pinned TLS rejects wrong certificate and returns simulated data");
        if(!PortOwners.MatchingProcesses([myPath]).ContainsKey(Environment.ProcessId)) throw new Exception("Path lookup failed");
        var ports=PortOwners.Snapshot();
        if(ports.Count==0) throw new Exception("Missing Windows socket information");
        var samplePorts=new AppPort[]{new(true,false,1025),new(true,true,2025),new(false,false,5050),new(false,true,6001)};
        foreach(bool up in new[]{true,false}) Divert.CheckFilter(PortOwners.Filter(samplePorts,up));
        var schedule=new Cap(myPath,256,128,StartMinute:22*60,EndMinute:360,Address:"203.0.113.0/24",RemotePort:443,Protocol:"TCP");
        if(!schedule.InSchedule(DateTime.Today.AddHours(23)) || !schedule.InSchedule(DateTime.Today) ||
           schedule.InSchedule(DateTime.Today.AddHours(6)) || Cap.Weighted(0,400,1,4)!=100 || Cap.Weighted(60,400,2,4)!=60)
            throw new Exception("Schedule or weighted rates");
        foreach(var address in new[]{"203.0.113.0/24","2001:db8::1","2001:db8::/32"})
            Divert.CheckFilter((schedule with{Address=address}).Filter(PortOwners.Filter(samplePorts,true),new())!);
        if((schedule with{Address="example.invalid"}).Filter("outbound",new())!=null ||
           (schedule with{Address="10.0.0.1/33"}).ConditionsValid) throw new Exception("Invalid filter accepted");
        Divert.CheckFilter("outbound and !loopback and ((tcp and tcp.PayloadLength > 0) or (udp and udp.PayloadLength > 0))");
        if(ProcessUsers.Sid(Environment.ProcessId)==null) throw new Exception("Process identity unavailable");
        string dnsNote;
        try { dnsNote=$"Windows DNS cache ({Dashboard.DnsSnapshot().Count} entries)"; }
        catch(System.Runtime.InteropServices.COMException ex) { dnsNote=$"Windows DNS cache unavailable on host (0x{ex.HResult:X8})"; }
        Console.WriteLine($"PASS: schedule, weighted rates, address filters, process identity and {dnsNote}");
        Console.WriteLine("PASS: Windows port tables, exact path and native filter validation without opening driver");
        var tmp=Directory.CreateTempSubdirectory("LedgerSmoke-");
        if(Environment.GetCommandLineArgs().Contains("--lists"))
        {
            try
            {
                var feeds=System.Threading.Tasks.Task.Run(async ()=>
                {
                    var indicators=await Indicators.Update(Path.Combine(tmp.FullName,"test-list.txt"),CancellationToken.None);
                    var countries=await Countries.Download(Path.Combine(tmp.FullName,"dbip.csv.gz"),CancellationToken.None);
                    if(countries.Lookup("8.8.8.8")=="Unknown" || countries.Lookup("192.168.1.10")!="Local") throw new Exception("Country lookup failed");
                    return indicators.Count;
                }).GetAwaiter().GetResult();
                Console.WriteLine("PASS: parsed "+feeds+" threat indicators and DB-IP country data offline");
            }
            finally{tmp.Delete(true);}
            return;
        }
        var data=new Ledger(Path.Combine(tmp.FullName,"History"));
        var today=DateOnly.FromDateTime(DateTime.Today);
        var rand=new Random(42);
        string[] files=[@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",@"C:\Windows\explorer.exe",
            @"C:\Windows\System32\notepad.exe",@"C:\Windows\System32\Taskmgr.exe","[Windows System]"];
        for(int d=0;d<130;d++)
        for(int i=0;i<files.Length;i++)
        {
            data.Add(today.AddDays(-d),files[i],rand.Next(100000000,1700000000)/(i*i+1),false,false);
            data.Add(today.AddDays(-d),files[i],rand.Next(50000000,420000000)/(i+1),true,false);
        }
        data.Save();
        data.TakeInterval();
        var w=new Dashboard(data){WindowStartupLocation=WindowStartupLocation.Manual,Left=-16000,Top=-16000,
            Width=1220,Height=838,ShowInTaskbar=false,ShowActivated=false};
        using var handle=new EventWaitHandle(false,EventResetMode.AutoReset);
        try
        {
            const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
            T Field<T>(string name)=>(T)typeof(Dashboard).GetField(name,flags)!.GetValue(w)!;
            if(Environment.GetCommandLineArgs().Contains("--startup"))
            {
                w.Start(handle);
                Console.WriteLine("Startup "+w.Status.Text+" "+w.WarningText.Text);
                if(w.WarningText.Text.Contains("kernel provider must be enabled first",StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Kernel provider order regression");
                Field<DispatcherTimer>("timer").Stop();
            }
            else
            {
                // Read-only COM handle for the render. Rules in this fixture are in memory only.
                typeof(Dashboard).GetField("firewall",flags)!.SetValue(w,new Firewall());
                Field<System.Collections.Generic.Dictionary<string,int>>("blocked")[files[1]]=3;
            }
            var meter=Field<Meter>("meter");
            var now=Field<DateTime>("lastTick");
            for(int i=59;i>=0;i--)
            {
                var n=(int)(1100000*(1+Math.Cos(i/2.2))+rand.Next(600000,4300000));
                data.Add(today,files[i%2],n,false,false);
                data.Add(today,files[i%2],rand.Next(250000,1600000),true,true);
                meter.Record(now.AddSeconds(-i),data.TakeInterval(),1);
            }
            w.Show();
            var hwnd=new System.Windows.Interop.WindowInteropHelper(w).Handle;
            if(DwmGetWindowAttribute(hwnd,38,out int backdrop,4)==0)
                Console.WriteLine("Windows backdrop type "+backdrop+" (2 = Mica)");
            // DWM composes Mica outside the WPF visual tree. Use the matching solid fill in PNGs.
            w.Background=Appearance.Brush("BaseFill");
            w.ScopeBox.SelectedIndex=1;
            w.ScopeBox.SelectedIndex=0;
            void Render(string name)
            {
                // Capture the settled state of the WPF selection transition.
                var frame=new DispatcherFrame();
                var settle=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(220)};
                settle.Tick+=(_,_)=>{settle.Stop();frame.Continue=false;};
                settle.Start();Dispatcher.PushFrame(frame);
                w.Background=Appearance.Brush("BaseFill");
                w.Status.Text="Sample data";
                w.EventCount.Text="Preview only";
                w.PauseButton.Visibility=Visibility.Collapsed;
                w.Dot.Fill=Brushes.SteelBlue;
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                w.UpdateLayout();
                var pic=new RenderTargetBitmap((int)w.ActualWidth,(int)w.ActualHeight,96,96,PixelFormats.Pbgra32);
                pic.Render(w);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(pic));
                using var output=File.Create(Path.Combine(AppContext.BaseDirectory,name+".png"));
                png.Save(output);
                Console.WriteLine(name+" "+w.TableTitle.Text+" "+w.Programs.Items.Count);
            }
            Render("dashboard");
            var layout=Field<ViewPreferences>("view");
            w.LayoutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.UpdateLayout();
            if(!w.EditTools.IsVisible || layout.CustomLayout) throw new Exception("Edit must be transactional");
            var editSlot=(Grid)w.WidgetGrid.Children[0];
            if(editSlot.Children.OfType<System.Windows.Controls.Primitives.Thumb>().Count()!=9) throw new Exception("Missing layout handles");
            var draft=Field<Placement[]>("draft");
            draft[5]=draft[5].Change(5,0,115,true,false);
            w.LayoutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!layout.CustomLayout || layout.Placements?[5].Height!=551) throw new Exception("Save layout");
            w.LayoutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Field<Placement[]>("draft")[5]=default;
            typeof(Dashboard).GetMethod("CancelLayout",flags)!.Invoke(w,[w,new RoutedEventArgs()]);
            if(layout.Placements?[5].Height!=551) throw new Exception("Cancel changed saved layout");
            w.WidgetScroll.ScrollToBottom();
            Console.WriteLine("PASS: dashboard layout handles, save and cancel");
            foreach(bool collapsed in new[]{true,false})
            {
                w.ApplySidebarState(collapsed,save:false);
                Render(collapsed?"apps-narrow-sidebar":"apps-wide-sidebar");
                int completeRows=Math.Min(w.Programs.Items.Count,(int)((w.Programs.ActualHeight-w.Programs.ColumnHeaderHeight-18)/w.Programs.RowHeight));
                if(completeRows<2 || w.Programs.ItemContainerGenerator.ContainerFromIndex(completeRows-1) is not DataGridRow row ||
                    row.TranslatePoint(new Point(),w.Programs).Y>=w.Programs.ActualHeight)
                    throw new Exception("Top applications did not realize rows to the bottom");
            }
            w.EditNavigation.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.EditNavigation.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            layout.CustomLayout=false;
            typeof(Dashboard).GetMethod("ArrangeBoard",flags)!.Invoke(w,null);
            w.UpdateLayout();
            Console.WriteLine("PASS: Top applications fills the resized dashboard with sidebar expanded and collapsed");
            if(w.Frequency.SelectedIndex!=1) throw new Exception("Expected weekly update checks by default");
            w.SettingsNav.IsChecked=true;
            w.OpenAiAccess.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.UpdateLayout();
            var grant=Path.Combine(tmp.FullName,"mcp.enabled");
            if(w.McpConsent.IsChecked!=false || File.Exists(grant) || !w.AiPage.IsVisible ||
               w.Preferences.IsVisible || w.ClientSetup.IsVisible || w.GrantState.Text!="Off") throw new Exception("MCP default");
            w.MoveNavigation(w.AiNav,1);
            if(w.NavItems.Children[0]!=w.HomeNav || w.NavItems.Children[1]!=w.AiNav) throw new Exception("AI navigation order");
            string awkward=@"C:\Test & Tools\Zoë (研究)\Network Ledger\MCP\NetworkLedger.Mcp.exe";
            foreach(int client in new[]{0,1})
            {
                using var json=System.Text.Json.JsonDocument.Parse(Dashboard.ClientConfig(client,awkward));
                var server=json.RootElement.GetProperty(client==0?"mcpServers":"servers").GetProperty("NetworkLedger");
                if(server.GetProperty("command").GetString()!=awkward || server.GetProperty("args").GetArrayLength()!=0 ||
                   client==1 && server.GetProperty("type").GetString()!="stdio") throw new Exception("MCP JSON");
            }
            if(Dashboard.ClientConfig(2,awkward)!=awkward)throw new Exception("MCP manual path");
            w.McpConsent.IsChecked=true;
            w.McpConsent.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(new FileInfo(grant).Length!=32) throw new Exception("MCP enable");
            if(!w.ClientSetup.IsVisible || w.GrantState.Text!="Enabled" || !w.LastRead.Text.StartsWith("No successful"))
                throw new Exception("Permission alone is not a report read");
            foreach(int client in new[]{1,2,0})
            {
                w.McpClient.SelectedIndex=client;
                if(w.McpCommand.Text!=Dashboard.ClientConfig(client,Path.Combine(AppContext.BaseDirectory,"MCP","NetworkLedger.Mcp.exe")))
                    throw new Exception("MCP client selection");
                if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")=="github-hosted")
                {
                    w.CopyConfig.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if(Clipboard.GetText()!=w.McpCommand.Text)throw new Exception("MCP clipboard");
                }
            }
            var audit=Path.Combine(tmp.FullName,"mcp.activity");
            File.WriteAllText(audit,$"{DateTime.UtcNow:O} usage failed\nPRIVATE\n");
            w.HomeNav.IsChecked=true;
            w.AiNav.IsChecked=true;
            if(!w.LastRead.Text.StartsWith("No successful") || w.McpActivity.Text.Contains("PRIVATE"))throw new Exception("MCP failed read");
            File.AppendAllText(audit,$"{DateTime.UtcNow:O} usage read\n");
            w.HomeNav.IsChecked=true;
            w.AiNav.IsChecked=true;
            if(!w.LastRead.Text.Contains("usage"))throw new Exception("MCP successful read");
            var yesterday=today.AddDays(-1);
            var samplePath=data.Read(yesterday,yesterday).Keys.First();
            w.AppAlias.Text=ReportAlias.For(File.ReadAllBytes(grant),"app",samplePath);
            w.IdentifyApp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(w.AliasResult.Text!=samplePath) throw new Exception("MCP local alias lookup");
            w.McpConsent.IsChecked=false;
            w.McpConsent.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(File.Exists(grant)) throw new Exception("MCP revoke");
            if(w.ClientSetup.IsVisible || w.GrantState.Text!="Off")throw new Exception("MCP revoke UI");
            w.SettingsNav.IsChecked=true;
            Console.WriteLine("PASS: AI Access navigation, JSON paths, activity, opt in and revoke");
            w.Frequency.SelectedIndex=4;
            ((Button)w.Presets.Children[3]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var panel=Appearance.Brush("PanelFill");
            var originalTint=panel.Color;
            for(int i=0;i<=25;i++) w.Tint.Value=i;
            w.Tint.Value=12;
            if(panel.Color==originalTint || !ReferenceEquals(panel,Appearance.Brush("PanelFill"))) throw new Exception("Tint brush update");
            w.FlushTint();
            var custom=System.Text.Json.JsonSerializer.Deserialize<ViewPreferences>(File.ReadAllText(Path.Combine(tmp.FullName,"view.json")))!;
            if(custom.CheckDays!=0 || custom.Accent!="#915CEE" || custom.Tint!=12 || w.SettingsNav.Foreground!=Appearance.Brush("Accent"))
                throw new Exception("Custom colors or disabled check persistence");
            var picker=new ColorPicker("Accent color",custom.Accent);
            if(picker.Selected!=custom.Accent) throw new Exception("Initial color changed");
            picker.Hex.Text="12AB34";
            if(!picker.Apply.IsEnabled || picker.Selected!="#12AB34") throw new Exception("Hex color");
            picker.Hex.Text="INVALID";
            if(picker.Apply.IsEnabled) throw new Exception("Invalid color accepted");
            picker.Close();
            w.Background=Appearance.Brush("BaseFill");
            Render("theme");
            w.AppsNav.IsChecked=true;
            w.Programs.SelectedIndex=0;
            w.UpdateLayout();
            var selectedRow=(DataGridRow)w.Programs.ItemContainerGenerator.ContainerFromIndex(0)!;
            if(selectedRow.BorderBrush!=Appearance.Brush("Accent") || selectedRow.Foreground!=Appearance.Brush("Accent"))
                throw new Exception("Selected row contrast");
            if(selectedRow.Template.FindName("Selection",selectedRow) is not SelectionSurface {Active:true,CornerRadius.TopLeft:>0})
                throw new Exception("Rounded selection not active");
            var selectedItem=w.Programs.SelectedItem;
            data.Add(today,files[0],550,true,false);
            typeof(Dashboard).GetMethod("Refresh",flags)!.Invoke(w,null);
            if(!ReferenceEquals(selectedItem,w.Programs.SelectedItem)) throw new Exception("Live update replaced selected row");
            if(!w.Inspector.IsVisible || w.AccessButtons.Children.Count!=4) throw new Exception("Rule panel unavailable");
            Render("selection");
            w.MoveNavigation(w.SettingsNav,1);
            w.MoveNavigation(w.HomeNav,2);
            if(w.NavItems.Children[0]!=w.HomeNav || w.NavItems.Children[1]!=w.SettingsNav) throw new Exception("Navigation order");
            var stored=System.Text.Json.JsonSerializer.Deserialize<ViewPreferences>(File.ReadAllText(Path.Combine(tmp.FullName,"view.json")));
            if(stored?.Navigation.FirstOrDefault()!="SettingsNav") throw new Exception("Menu order was not saved");
            w.MoveNavigation(w.SettingsNav,w.NavItems.Children.Count-1);
            if(!w.Programs.CanUserReorderColumns || !w.RuleApps.CanUserReorderColumns) throw new Exception("Column reorder disabled");
            var highlight=(SelectionSurface)selectedRow.Template.FindName("Selection",selectedRow);
            if(highlight.Opacity!=1) throw new Exception("Selection transition did not settle");
            typeof(Dashboard).GetMethod("ResetColors",flags)!.Invoke(w,[w,new RoutedEventArgs()]);
            w.Frequency.SelectedIndex=1;
            w.HomeNav.IsChecked=true;
            Console.WriteLine("PASS: accent, text, selected borders, hex input, tint, weekly default and disabled updates");
            var initialWidth=w.Cards.ColumnDefinitions[0].ActualWidth;
            var initialHeight=w.Board.RowDefinitions[2].ActualHeight;
            void Resize(GridSplitter splitter,double horizontal,double vertical)
            {
                var method=typeof(GridSplitter).GetMethod("KeyboardMoveSplitter",flags);
                if(method==null) throw new Exception("WPF splitter automation unavailable");
                method.Invoke(splitter,[horizontal,vertical]);
                w.UpdateLayout();
                typeof(Dashboard).GetMethod("SaveLayout",flags)!.Invoke(w,[splitter,new System.Windows.Controls.Primitives.DragCompletedEventArgs(horizontal,vertical,false)]);
            }
            Resize((GridSplitter)w.Cards.Children[4],24,0);
            Resize(w.StackSplit,0,25);
            if(w.Cards.ColumnDefinitions[0].ActualWidth<=initialWidth || w.Cards.ColumnDefinitions[2].ActualWidth>=initialWidth ||
                w.Board.RowDefinitions[2].ActualHeight<=initialHeight) throw new Exception("Responsive panel sizing");
            if(w.Respond(new Request("rates",files[0],100,50),false).Error==null ||
                w.Respond(new Request("rates",files[2],100,50),true).Error==null ||
                w.Respond(new Request("rates",@"C:\unknown.exe",100,50),true).Error==null)
                throw new Exception("Unauthorized rate change");
            Console.WriteLine("PASS: viewer, protected app and unknown app restrictions");
            var prefs=Field<ViewPreferences>("view");
            var initialTheme=Appearance.Dark;
            w.ThemeChoice.SelectedIndex=initialTheme?0:1;
            if(Appearance.Dark==initialTheme || prefs.SystemTheme) throw new Exception("Manual theme switch failed");
            w.ScopeBox.SelectedIndex=2;
            var savedView=System.Text.Json.JsonSerializer.Deserialize<ViewPreferences>(File.ReadAllText(Path.Combine(tmp.FullName,"view.json")))!;
            if(savedView.SystemTheme || savedView.Dark==initialTheme || savedView.Scope!=2) throw new Exception("Theme persistence failed");
            w.ScopeBox.SelectedIndex=0;
            w.FollowSystem.IsChecked=true;w.FollowSystem.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            if(!prefs.SystemTheme || Appearance.Dark!=initialTheme) throw new Exception("Follow system failed");
            prefs.Columns=true;
            typeof(Dashboard).GetMethod("ArrangeBoard",flags)!.Invoke(w,null);
            Render("columns");
            var left=w.ChartPanel.ActualWidth;
            Resize(w.SideSplit,20,0);
            if(w.ChartPanel.ActualWidth<=left || w.TablePanel.ActualWidth>=left) throw new Exception("Side by side sizing");
            if(w.TablePanel.ActualWidth>=w.Board.ActualWidth || w.Graph.ActualHeight<50) throw new Exception("Dashboard columns failed");
            void Place(Window pane){pane.WindowStartupLocation=WindowStartupLocation.Manual;pane.Left=-15000;pane.Top=-15000;pane.ShowInTaskbar=false;}
            var widgets=Enumerable.Range(0,6).Select(i=>w.Detach(i,Place)).ToList();
            if(w.TablePanel.IsVisible || w.Cards.IsVisible || w.ChartPanel.IsVisible) throw new Exception("Detached dashboard");
            w.AppsNav.IsChecked=true;
            if(!w.TablePanel.IsVisible || widgets.Any(widget=>!widget.IsVisible)) throw new Exception("Navigation with widgets");
            prefs.Columns=false;
            foreach(var widget in widgets) widget.Close();
            w.HomeNav.IsChecked=true;
            Console.WriteLine("PASS: theme and scope persistence, split layout, all widgets detach and dock");
            var flowFeed=new FlowFeed();
            flowFeed.Add(new(files[0],100,System.Net.IPAddress.Parse("203.0.113.1"),443,43210,true),true,5000);
            flowFeed.Add(new(files[1],101,System.Net.IPAddress.Parse("192.168.0.1"),53,43211,false),false,200);
            Field<FlowBook>("flowBook").Record(flowFeed,DateTimeOffset.Now);
            w.FlowNav.IsChecked=true;
            if(w.FlowTable.Items.Count!=2) throw new Exception("Flow navigation");
            w.FlowTable.SelectedIndex=0;
            Render("connections");
            w.ScopeBox.SelectedIndex=1;
            if(w.FlowTable.Items.Count!=1) throw new Exception("Connection scope");
            w.FlowQuery.Text="192.168";
            if(w.FlowTable.Items.Count!=0) throw new Exception("Connection filter");
            w.ScopeBox.SelectedIndex=0;w.FlowQuery.Clear();w.FlowMode.SelectedIndex=3;
            if(w.FlowTable.Items.Count!=2) throw new Exception("Connection grouping");
            w.HomeNav.IsChecked=true;
            w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
            typeof(Dashboard).GetMethod("ShowLive",flags)!.Invoke(w,null);
            var frameTimer=(DispatcherTimer)typeof(TrafficChart).GetField("frames",flags)!.GetValue(w.Graph)!;
            if(SystemParameters.ClientAreaAnimation && !frameTimer.IsEnabled)
                throw new Exception("Live chart did not start interpolating");
            if(w.HandleSpace(false,0,w.Search) || w.HandleSpace(false,System.Windows.Input.ModifierKeys.Control,null)) throw new Exception("Text entry or Ctrl+Space intercepted");
            string initial=w.CurrentDown.Text;
            if(!w.HandleSpace(false,0,null) || !w.Graph.Paused || frameTimer.IsEnabled) throw new Exception("Space failed to pause");
            w.HandleSpace(true,0,null);
            var nextTime=now.AddSeconds(1);
            meter.Record(nextTime,new(){{files[0],new(123,789,0,0)}},1);
            typeof(Dashboard).GetField("lastTick",flags)!.SetValue(w,nextTime);
            typeof(Dashboard).GetMethod("Refresh",flags)!.Invoke(w,null);
            if(!w.Graph.Paused || w.CurrentDown.Text!=initial) throw new Exception("Chart advanced while paused");
            Render("paused");
            w.HandleSpace(false,0,null);
            if(w.Graph.Paused || w.CurrentDown.Text!="789 B/s") throw new Exception("Space did not catch up to latest sample");
            w.AppsNav.IsChecked=true;
            if(w.HandleSpace(false,0,null)) throw new Exception("Space outside Dashboard");
            void Note(AlertKind kind,string title,string detail)
            {
                typeof(Dashboard).GetMethod("AddAlert",flags)!.Invoke(w,[new Alert(DateTimeOffset.Now,kind,title,detail)]);
            }
            Note(AlertKind.Connection,"New connection","msedge.exe");
            Note(AlertKind.Device,"Device activity","New device observed on Wi-Fi: Living room TV (192.168.1.34)");
            Note(AlertKind.First,"New connection","sync.exe");
            Note(AlertKind.Review,"Review activity · sync.exe","126 MiB uploaded externally within a minute.");
            if(w.BellCount.Text!="4" || !w.BellBadge.IsVisible) throw new Exception("Unread badge");
            w.Bell.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(w.BellBadge.IsVisible || !w.NoticeFeed.IsVisible) throw new Exception("Bell opens inbox");
            if(w.AlertList.Items.Count!=4 || Field<Alert>("pendingAlert").Kind!=AlertKind.Review) throw new Exception("Alert grouping and priority");
            Render("alerts");
            w.NoticeOptions.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!w.NoticeSettings.IsVisible || w.NoticeFeed.IsVisible) throw new Exception("Notification settings");
            w.Bell.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.ClearNotices.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(w.AlertList.Items.Count!=0 || !w.NoAlerts.IsVisible || w.ClearNotices.IsEnabled) throw new Exception("Empty notification center");
            Console.WriteLine("PASS: notification badge, feed, preferences and clearing");
            w.HomeNav.IsChecked=true;
            var adapters=LocalNetwork.Read();
            var profiles=NetworkProfiles.Read();
            Console.WriteLine($"Windows network profiles: {profiles.Values.Distinct().Count()} on {profiles.Count} local addresses");
            if(!Vendors.Lookup("D8:42:F7:11:22:33").Contains("Tozed") || Vendors.Lookup("DA:42:F7:11:22:33")!="")
                throw new Exception("Offline MAC vendor recognition failed");
            Console.WriteLine($"Windows cache: {adapters.Count} adapters, {adapters.Count(n=>n.Key!="")} gateway identities, {adapters.Sum(a=>a.Neighbors.Count)} peer entries");
            var view=new NetworkView("Wi-Fi","wifi","192.168.1.10",24,"192.168.1.1","02:00:00:00:00:01","02:00:00:00:00:02",
            [
                new("02:10:20:30:40:50","192.168.1.34",true,"Living room TV",true),
                new("02:10:20:30:40:51","192.168.1.48",true,"Office laptop",true),
                new("02:10:20:30:40:52","192.168.1.56",false),
                new("02:10:20:30:40:53","192.168.1.67",true)
            ]);
            w.Devices.Networks=()=>[view];
            w.Devices.VerifyNeighbors=(_,_,_)=>System.Threading.Tasks.Task.FromResult(new System.Collections.Generic.List<Observation>());
            w.Devices.DiscoverLan=(_,_,_)=>System.Threading.Tasks.Task.FromResult(new System.Collections.Generic.Dictionary<string,LanHint>());
            w.DevicesNav.IsChecked=true;
            void WaitDevices()
            {
                var deadline=DateTime.Now.AddSeconds(5);
                while(!w.Devices.ReloadButton.IsEnabled && DateTime.Now<deadline)
                    w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                if(!w.Devices.ReloadButton.IsEnabled) throw new Exception("Network refresh timed out");
            }
            WaitDevices();
            if(w.Devices.GridClients.Items.Count!=4 || w.TablePanel.IsVisible) throw new Exception("Device list failed");
            w.Devices.GridClients.SelectedItem=w.Devices.GridClients.Items.Cast<Client>().First(c=>c.RouterName=="Living room TV");
            Render("devices");
            var demoRouter=new DemoRouter();
            typeof(DevicesPane).GetField("link",flags)!.SetValue(w.Devices,new RouterLink("https://router.test","sample",demoRouter));
            _=w.Devices.RefreshNetwork();WaitDevices();
            w.Devices.Bind.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.Devices.Switches.SelectedIndex=0;
            w.Devices.MapButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitDevices();
            if(!Equals(w.Devices.Manage.Content,"Pause internet")) throw new Exception("Mapping did not expose pause");
            Render("linked-devices");
            demoRouter.Allowed=false;
            _=w.Devices.RefreshNetwork();WaitDevices();
            if(!Equals(w.Devices.Manage.Content,"Resume internet")) throw new Exception("Resume was not available");
            w.Devices.Query.Text="office";
            if(w.Devices.GridClients.Items.Count!=1) throw new Exception("Device filtering failed");
            w.Devices.Query.Clear();
            w.Devices.Networks=()=>[view with {GatewayMac="02:00:00:00:00:03",Neighbors=[]}];
            _=w.Devices.RefreshNetwork();WaitDevices();
            if(w.Devices.GridClients.Items.Count!=0) throw new Exception("Network separation failed");
            if(typeof(DevicesPane).GetField("link",flags)!.GetValue(w.Devices)!=null) throw new Exception("Router link survived network change");
            Console.WriteLine("PASS: device list, switch binding, pause/resume display and disconnect on network change");
            w.HomeNav.IsChecked=true;
            typeof(Dashboard).GetMethod("ShowCap",flags)!.Invoke(w,[files[0]]);
            if(w.SpeedPage.Visibility!=Visibility.Visible || w.CapPath.Text!=files[0]) throw new Exception("Speed editor did not open");
            w.DownloadLimit.Text="2048";w.UploadLimit.Text="512";
            w.BlockUpload.IsChecked=true;
            if(!w.DownloadLimit.IsEnabled || w.UploadLimit.IsEnabled) throw new Exception("Independent upload block");
            Render("limits");
            w.BlockUpload.IsChecked=false;w.BlockDownload.IsChecked=true;
            if(w.DownloadLimit.IsEnabled || !w.UploadLimit.IsEnabled) throw new Exception("Independent download block");
            if(!Environment.GetCommandLineArgs().Contains("--startup"))
            {
                var bandwidth=Field<Bandwidth>("bandwidth");
                string idle=Path.Combine(tmp.FullName,"idle-test.exe");
                File.WriteAllBytes(idle,[]);
                var legacy=Path.Combine(tmp.FullName,"limits.json");
                var original=System.Text.Json.JsonSerializer.Serialize(new[]{new{Path=idle,Download=21,Upload=23}});
                File.WriteAllText(legacy,original);
                using(var migrated=new Bandwidth(data.DirectoryPath))
                    if(migrated.Limits.Single()!=new Cap(idle,21,23)) throw new Exception("Legacy app rate import");
                var advanced=new Cap(idle,300,0,StartMinute:1,EndMinute:2,QuotaMiB:40,Address:"203.0.113.0/24",RemotePort:80,Weight:2);
                bandwidth.Save(advanced);
                var createdTimes=bandwidth.Limits.Single().Times;
                if(createdTimes.Created==null || createdTimes.Modified!=createdTimes.Created) throw new Exception("New limit timestamps missing");
                var quotas=new FilterQuotas(data.DirectoryPath);
                var count=quotas.Counter([advanced],new(),DateTime.Today)!;
                count(new(idle,123,System.Net.IPAddress.Parse("203.0.113.7"),80,3456,true),1234);
                count(new(idle,123,System.Net.IPAddress.Parse("203.0.113.7"),443,3456,true),888);
                count(new(idle,123,System.Net.IPAddress.Parse("192.0.2.7"),80,3456,true),888);
                quotas.Save();
                if(new FilterQuotas(data.DirectoryPath).Used(advanced,DateTime.Today)!=1234 ||
                    quotas.Used(advanced,DateTime.Today.AddMonths(1))!=0) throw new Exception("Filtered quota storage or rollover");
                using(var loaded=new Bandwidth(data.DirectoryPath))
                    if(loaded.Limits.Single()!=(advanced with {Times=createdTimes}) || File.ReadAllText(legacy)!=original)
                        throw new Exception("Advanced limits or legacy separation failed");
                Console.WriteLine("PASS: existing rule import and isolated advanced rule persistence");
                bandwidth.Save(new Cap(idle,512,128));
                using(var loaded=new Bandwidth(data.DirectoryPath))
                {
                    var editedTimes=bandwidth.Limits.Single().Times;
                    if(editedTimes.Created!=createdTimes.Created || editedTimes.Modified==null || editedTimes.Modified<createdTimes.Modified ||
                        loaded.Limits.Single()!=new Cap(idle,512,128){Times=editedTimes}) throw new Exception("Limit persistence failed");
                }
                bandwidth.Save(new Cap(idle,0,0));
                if(bandwidth.Limits.Count!=0) throw new Exception("Limit removal failed");
                bandwidth.Save(new Cap(idle,0,0,BlockDownload:true));
                using(var loaded=new Bandwidth(data.DirectoryPath))
                    if(loaded.Limits.Single() is not {BlockDownload:true,BlockUpload:false}) throw new Exception("Download block persistence");
                bandwidth.Save(new Cap(idle,0,128,BlockUpload:true));
                using(var loaded=new Bandwidth(data.DirectoryPath))
                    if(loaded.Limits.Single() is not {BlockDownload:false,BlockUpload:true,Upload:128}) throw new Exception("Upload block persistence");
                bandwidth.Save(new Cap(idle,0,0));
            }
            w.HomeNav.IsChecked=true;
#pragma warning disable WPF0001
            bool dark=Appearance.Dark;
            app.ThemeMode=dark?ThemeMode.Light:ThemeMode.Dark;
            Appearance.Apply(app,!dark);
            w.Background=Appearance.Brush("BaseFill");
            w.AppsNav.IsChecked=true;
            w.HomeNav.IsChecked=true;
            w.Graph.InvalidateVisual();
            Render("alternate");
            app.ThemeMode=ThemeMode.System;
            Appearance.Apply(app,dark);
            w.Background=Appearance.Brush("BaseFill");
            w.Graph.InvalidateVisual();
#pragma warning restore WPF0001
            typeof(Dashboard).GetMethod("Sort",flags)!.Invoke(w,[w.Programs,new DataGridSortingEventArgs(w.Programs.Columns[2])]);
            if(!w.Programs.Columns[2].Header.ToString()!.EndsWith("↓")) throw new Exception("Sort failed");
            w.AppsNav.IsChecked=true;
            w.Search.Text="msedge";
            if(w.Programs.Items.Count!=1) throw new Exception("Search failed");
            w.Search.Clear();
            Render("applications");
            DataGridRow AppRowFor(string path)
            {
                var item=w.Programs.Items.Cast<object>().Single(i=>(string)i.GetType().GetProperty("Key")!.GetValue(i)! == path);
                return (DataGridRow)w.Programs.ItemContainerGenerator.ContainerFromItem(item);
            }
            ContextMenu OpenMenu(DataGridRow row)
            {
                var popup=row.ContextMenu??throw new Exception("Missing program menu");
                popup.PlacementTarget=row;
                popup.Opacity=0;
                popup.IsOpen=true;
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                if(!row.IsSelected || popup.Items.Count!=10) throw new Exception("Wrong row menu");
                return popup;
            }
            var program=AppRowFor(files[2]);
            var menu=OpenMenu(program);
            if(menu.Items.OfType<MenuItem>().Any(i=>!i.IsEnabled)) throw new Exception("Existing file menu disabled");
            var historyAction=(MenuItem)menu.Items[8];
            menu.IsOpen=false;
            var unknown=OpenMenu(AppRowFor(files[5]));
            if(unknown.Items.OfType<MenuItem>().Count(i=>i.IsEnabled)!=2) throw new Exception("Unknown path has file actions");
            unknown.IsOpen=false;
            w.Search.Text="msedge";
            historyAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if(Field<string>("focusApp")!=files[2]) throw new Exception("Menu action changed targets after refresh");
            w.AppsNav.IsChecked=true;
            w.UpdateLayout();
            var submit=new VirusTotalDialog(files[2]){Owner=w};
            if(submit.Upload.IsEnabled || submit.FilePath.Text!=files[2]) throw new Exception("Unsafe initial upload state");
            submit.ApiKey.Password="sampleKey";
            if(!submit.Upload.IsEnabled) throw new Exception("Key did not enable upload");
            submit.Close();
            Console.WriteLine("PASS: row context menu, unknown paths, pinned target and VirusTotal dialog");
            var historyButton=new Button{DataContext=w.Programs.Items[0]};
            typeof(Dashboard).GetMethod("AppHistory",flags)!.Invoke(w,[historyButton,new RoutedEventArgs()]);
            if(w.AppCountValue.Text!="1") throw new Exception("Per-app history failed");
            w.HomeNav.IsChecked=true;
            w.HistoryNav.IsChecked=true;
            if(w.DatesGrid.Items.Count!=30) throw new Exception("Date filter failed");
            Render("history");
            w.RangeBox.SelectedIndex=8;
            if(w.DatesGrid.Items.Count<4) throw new Exception("Monthly filter failed");
            w.RangeBox.SelectedIndex=9;
            w.DateStart.SelectedDate=DateTime.Today.AddDays(1);
            if(w.ExportButton.IsEnabled) throw new Exception("Invalid date accepted");
            w.RangeBox.SelectedIndex=4;
            w.LimitsNav.IsChecked=true;
            var detailedProfiles=NetworkProfiles.ReadDetailed();
            Console.WriteLine($"Windows detailed network profiles: {detailedProfiles.Count}");
            typeof(Dashboard).GetMethod("ShowCap",flags,[typeof(string)])!.Invoke(w,[files[2]]);
            if(w.CapRateUnit.Items.Count!=3 || w.CapQuotaPeriod.Items.Count!=3 || w.CapSchedulePreset.Items.Count<6)
                throw new Exception("Traffic rule units/periods/schedule presets missing");
            w.CapSchedulePreset.SelectedIndex=3;
            if(w.CapOutsideHours.IsChecked!=true) throw new Exception("Schedule preset did not populate outside-hours flag");
            w.CapSchedulePreset.SelectedIndex=1;
            w.CapRateUnit.SelectedIndex=1;
            w.CapRateUnit.SelectedIndex=2;
            w.CapRateUnit.SelectedIndex=0;
            if(!Environment.GetCommandLineArgs().Contains("--startup"))
            {
                var bw=Field<Bandwidth>("bandwidth");
                string ruleApp=Path.Combine(tmp.FullName,"rule-smoke.exe");
                File.WriteAllBytes(ruleApp,[]);
                bw.Save(new Cap(ruleApp,512,128,StartMinute:60,EndMinute:120,QuotaMiB:50,QuotaPeriod:"Week",DaysMask:31,Id:"smk1"));
                bw.Save(new Cap(Cap.Computer,2048,0,Enabled:false));
                w.HomeNav.IsChecked=true;
                w.LimitsNav.IsChecked=true;
                w.UpdateLayout();
                if(w.CapList.Items.Count!=2 || w.NoCaps.IsVisible) throw new Exception("Traffic rules list did not render saved rules");
                if(w.RuleApps.Items.Count<1) throw new Exception("Missing inactive application with transfer rules");
                w.RuleApps.SelectedItem=w.RuleApps.Items.Cast<object>().Single(i=>(string)i.GetType().GetProperty("Key")!.GetValue(i)! == ruleApp);
                if(!w.Inspector.IsVisible || w.AccessSchedulePreset.Items.Count<6) throw new Exception("Missing rule inspector or access schedule presets");
                w.InspectAddCap.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if(!w.InspectCapForm.IsVisible) throw new Exception("Inline sidebar limit editor did not open");
                w.QuickDownBox.Text="256";w.QuickUpBox.Text="64";w.QuickCapSchedule.SelectedIndex=1;
                typeof(Dashboard).GetMethod("SaveQuickCapClick",flags)!.Invoke(w,[w.InspectAddCap,new RoutedEventArgs()]);
                if(w.InspectCapForm.IsVisible || !bw.Limits.Any(c=>c.Download==256 && c.Upload==64 && c.Schedule!=null))
                    throw new Exception("Inline sidebar limit save failed");
                foreach(int themeIdx in new[]{0,1})
                {
                    w.ThemeChoice.SelectedIndex=themeIdx;
                    w.UpdateLayout();
                }
                w.FollowSystem.IsChecked=true;w.FollowSystem.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Render("limits-populated");
                foreach(var c in bw.Limits.ToArray()) bw.Remove(c.RuleKey);
                typeof(Dashboard).GetMethod("Refresh",flags)!.Invoke(w,null);
                Console.WriteLine("PASS: inline sidebar speed limits, schedule presets and theme switching on Limits");
            }
            w.HistoryNav.IsChecked=true;
            w.ChartRange.SelectedIndex=2;
            if(!w.AdapterFilter.IsEnabled) throw new Exception("AdapterFilter should remain enabled in Hourly history view");
            w.RulesNav.IsChecked=true;
            if(w.FirewallTabs.Children.Count<3) throw new Exception("Firewall tabs missing");
            Render("firewall");
            w.ApplySidebarState(true);
            w.UpdateLayout();
            if(Math.Abs(w.SidebarColumn.Width.Value-64)>0.5 || w.BrandTitle.Visibility!=Visibility.Collapsed ||
               w.ToolsNav.HorizontalContentAlignment!=HorizontalAlignment.Center ||
               Math.Abs(w.SidebarToggleRotate.Angle-180)>0.5 || Math.Abs(w.SidebarTextOpacity-0)>0.01)
                throw new Exception("Collapsible sidebar did not compact properly");
            w.ApplySidebarState(false);
            w.UpdateLayout();
            if(Math.Abs(w.SidebarColumn.Width.Value-204)>0.5 || w.BrandTitle.Visibility!=Visibility.Visible ||
               Math.Abs(w.SidebarToggleRotate.Angle-0)>0.5 || Math.Abs(w.SidebarTextOpacity-1)>0.01)
                throw new Exception("Collapsible sidebar did not expand back properly");
            w.ToolsNav.IsChecked=true;
            w.UpdateLayout();
            if(w.ToolsPaneView.Visibility!=Visibility.Visible || w.TopTelemetryButton.Visibility!=Visibility.Visible)
                throw new Exception("Network tools pane or persistent telemetry bar not visible");
            foreach(int themeIdx in new[]{0,1})
            {
                w.ThemeChoice.SelectedIndex=themeIdx;
                for(int t=0;t<13;t++){ w.ToolsPaneView.SelectTab(t); w.UpdateLayout(); }
            }
            // Verify Devices -> Nearby Device jump, simulated workflow rendering, opt-in guardrails, and receiver cleanup
            w.ToolsPaneView.OpenNearbyForDevice("192.168.1.50","NAS Box");
            w.UpdateLayout();
            if(w.ToolsPaneView.NearbyIpBox.Text!="192.168.1.50" || !w.ToolsPaneView.NearbyPanel.IsVisible)
                throw new Exception("OpenNearbyForDevice did not switch to Nearby Device tab with target IP");
            var smokeAdapter=new AdapterIpDetail("id-wifi","Wi-Fi","Intel Wi-Fi 6","Wireless80211","Up","AA:BB:CC:DD:EE:FF","1 Gbps",
                "192.168.1.10","255.255.255.0","192.168.1.1","Yes","192.168.1.1","1.1.1.1","—",true);
            var nearbySmoke=NearbyDiagnostics.Evaluate(smokeAdapter,"192.168.1.50","NAS Box","SMB File Sharing (TCP 445)",445,
                pingOk:false,pingMs:null,pingStatus:"TimedOut",tcpOpen:true,tcpRefused:false,tcpMs:3.1,tcpStatus:"Open (3 ms)",
                [], [], isSimulated:true);
            w.ToolsPaneView.NearbyFixture=(ip,port,ct)=>
            {
                if(ip!="192.168.1.50" || port!=0) throw new Exception("Unexpected peer or service");
                return System.Threading.Tasks.Task.FromResult(nearbySmoke);
            };
            w.ToolsPaneView.NearbyRunBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.UpdateLayout();
            if(!w.ToolsPaneView.NearbyVerdictText.Text.Contains("[Simulated check]",StringComparison.Ordinal) ||
               !w.ToolsPaneView.NearbyVerdictText.Text.Contains("discovery",StringComparison.OrdinalIgnoreCase) ||
               w.ToolsPaneView.NearbyQuickShareGrid.Items.Count<4)
                throw new Exception("Nearby Device Diagnostics UI did not render simulated verdict and Quick Share manual checklist");
            // Connection Drop Recorder UI check (simulated probes)
            w.ToolsPaneView.SelectTab(9);
            w.UpdateLayout();
            int dropIdx=0;
            var dropBase=DateTimeOffset.Now;
            w.ToolsPaneView.CaptureDropProbe=(target,dns,ct)=>
            {
                int i=dropIdx++;
                bool netOk=i==0;
                return System.Threading.Tasks.Task.FromResult(new DropProbeInput(
                    dropBase.AddSeconds(i*2),"Wi-Fi","Up","192.168.1.10","192.168.1.1","LabWiFi",86,
                    true,2,"Success",netOk,netOk?14:null,netOk?"Success":"TimedOut",netOk,netOk?18:null,netOk?"OK":"DNS failed"));
            };
            var dropTask=w.ToolsPaneView.StartDropRecorderAsync("1.1.1.1","cloudflare.com",TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(12),isSimulated:true);
            for(int wait=0;wait<50 && w.ToolsPaneView.DropTimelineGrid.Items.Count<3;wait++)
            {
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                System.Threading.Thread.Sleep(100);
            }
            w.ToolsPaneView.StopDropRecorder();
            for(int wait=0;wait<30 && !dropTask.IsCompleted;wait++)
            {
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                System.Threading.Thread.Sleep(50);
            }
            w.UpdateLayout();
            if(w.ToolsPaneView.DropTimelineGrid.Items.Count<2 || !w.ToolsPaneView.DropSummaryText.Text.Contains("[Simulated check]",StringComparison.Ordinal) ||
               !w.ToolsPaneView.DropExportBtn.IsEnabled || w.ToolsPaneView.DropStopBtn.IsEnabled)
                throw new Exception("Connection Drop Recorder UI failed to record timeline, stop cleanly, or enable export");
            // Local Network Speed Test UI check (receiver off by default, loopback transfer + auto-shutdown)
            w.ToolsPaneView.SelectTab(11);
            w.UpdateLayout();
            if(!w.ToolsPaneView.LanReceiverStartBtn.IsEnabled || w.ToolsPaneView.LanReceiverStopBtn.IsEnabled)
                throw new Exception("Local Speed Receiver must be off by default");
            using(var smokeRx=new LocalSpeedReceiver())
            {
                using var probeL=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
                probeL.Start();
                int smokePort=((System.Net.IPEndPoint)probeL.LocalEndpoint).Port;
                probeL.Stop();
                w.ToolsPaneView.LanSpeedPeerBox.Text="127.0.0.1";
                w.ToolsPaneView.LanSpeedPortBox.Text=smokePort.ToString();
                w.ToolsPaneView.LanSpeedStartBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                w.ToolsPaneView.LanSpeedCancelBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for(int k=0;k<100 && !w.ToolsPaneView.LanSpeedStartBtn.IsEnabled;k++)
                {
                    w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                    Thread.Sleep(20);
                }
                if(!w.ToolsPaneView.LanSpeedStartBtn.IsEnabled || w.ToolsPaneView.LanSpeedCancelBtn.IsEnabled)
                    throw new Exception("LAN cancellation did not return to idle");
                smokeRx.Start(System.Net.IPAddress.Loopback,smokePort,System.Net.IPAddress.Loopback,TimeSpan.FromSeconds(20),stopAfterTest:true,allowLoopbackForTests:true);
                var speedSmoke=System.Threading.Tasks.Task.Run(()=>LocalSpeedClient.RunAsync(null,"127.0.0.1",smokePort,LocalSpeedDirection.Both,TimeSpan.FromMilliseconds(550),
                    "Loopback (127.0.0.1)",null,System.Threading.CancellationToken.None,isSimulated:true,maxBytesPerLeg:4_000_000)).GetAwaiter().GetResult();
                w.ToolsPaneView.ApplyLanSpeedResult(speedSmoke);
                w.UpdateLayout();
                if(!w.ToolsPaneView.LanSpeedUpValue.Text.Contains("Mbps") || !w.ToolsPaneView.LanSpeedDownValue.Text.Contains("Mbps") ||
                   !w.ToolsPaneView.LanSpeedCaveatText.Text.Contains("not every link",StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Local Network Speed Test UI failed to render bidirectional Mbps and path caveat");
                for(int k=0;k<25 && smokeRx.IsRunning;k++) System.Threading.Thread.Sleep(50);
                if(smokeRx.IsRunning) throw new Exception("Local Speed Receiver did not auto-stop after smoke test");
            }
            // Latency Under Load UI check (opt-in only, metered warning shown, simulated delta rendering)
            w.ToolsPaneView.CheckMetered=()=>true;
            w.ToolsPaneView.SelectTab(12);
            w.UpdateLayout();
            if(w.ToolsPaneView.LoadLatencyMeteredBanner.Visibility!=Visibility.Visible ||
               !w.ToolsPaneView.LoadLatencyPlanText.Text.Contains("MB") ||
               !w.ToolsPaneView.LoadLatencyStartBtn.IsEnabled || w.ToolsPaneView.LoadLatencyCancelBtn.IsEnabled)
                throw new Exception("Latency Under Load UI must display metered warning and pre-start usage without auto-starting");
            w.ToolsPaneView.LoadLatencyStartBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(w.ToolsPaneView.LoadLatencyCancelBtn.IsEnabled || !w.ToolsPaneView.LoadLatencyProgressText.Text.Contains("unmetered"))
                throw new Exception("Metered start must be blocked");
            w.ToolsPaneView.CheckMetered=()=>false;
            w.ToolsPaneView.LoadLatencyPathCombo.SelectedIndex=1;
            w.ToolsPaneView.LanSpeedPeerBox.Text="127.0.0.1";
            w.ToolsPaneView.ProbeLoadLatency=(_,_)=>System.Threading.Tasks.Task.FromResult<double?>(5);
            w.ToolsPaneView.LoadLatencyStartBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!w.ToolsPaneView.LoadLatencyCancelBtn.IsEnabled) throw new Exception("Start did not begin idle phase");
            w.ToolsPaneView.LoadLatencyCancelBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for(int k=0;k<100 && !w.ToolsPaneView.LoadLatencyStartBtn.IsEnabled;k++)
            {
                w.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                Thread.Sleep(20);
            }
            if(!w.ToolsPaneView.LoadLatencyStartBtn.IsEnabled || w.ToolsPaneView.LoadLatencyCancelBtn.IsEnabled)
                throw new Exception("Load cancellation did not return to idle");
            var idleStat=LatencyUnderLoadEngine.SummarizePhase("Idle",[10,11,10],0);
            var dlStat=LatencyUnderLoadEngine.SummarizePhase("Download",[54,56,55],0,8_000_000,1.0);
            var ulStat=LatencyUnderLoadEngine.SummarizePhase("Upload",[88,92,90],0,4_000_000,1.0);
            w.ToolsPaneView.ApplyLoadLatencyResult(new LatencyUnderLoadResult("1.1.1.1","Simulated load path",idleStat,dlStat,ulStat,45.0,80.0,
                "[Simulated check] Noticeable latency increase under load.",LatencyUnderLoadEngine.ImpactCaveat,"Simulated tech details",true));
            w.UpdateLayout();
            if(!w.ToolsPaneView.LoadDlDeltaText.Text.Contains("+45.0 ms") || !w.ToolsPaneView.LoadUlDeltaText.Text.Contains("+80.0 ms") ||
               !w.ToolsPaneView.LoadLatencyCaveatText.Text.Contains("does not prove",StringComparison.OrdinalIgnoreCase))
                throw new Exception("Latency Under Load UI failed to display idle/download/upload increases and caveat");
            Console.WriteLine("PASS: all 13 Network Tools tabs render in Light/Dark themes and all 4 new diagnostic workflows verified");
            Render("network-tools");
            w.SettingsNav.IsChecked=true;
            if(w.UnitChoice.Items.Count!=3 || w.HealthToggle.IsChecked==true || w.MinimizeToTrayCheck.IsChecked!=true)
                throw new Exception("Settings controls or MinimizeToTray default mismatch");
            SetupOptions? retried=null;
            var setupWin=new SetupWindow(AppContext.BaseDirectory,new InstalledState(false,null,null,false,false,false,null),SetupMode.Install)
            {
                ExecuteSetup=(opts,_,_)=>{retried=opts;return System.Threading.Tasks.Task.CompletedTask;},
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-16000,Top=-16000,ShowInTaskbar=false,ShowActivated=false
            };
            try
            {
                setupWin.Show();
                setupWin.ShowConfigureView(SetupMode.Install);
                setupWin.UpdateLayout();
                setupWin.ShowMaintenanceView();
                setupWin.UpdateLayout();
                setupWin.ShowProgressView("Installing Network Ledger 3.6.0…",62,"Copying application files…");
                setupWin.UpdateLayout();
                if(setupWin.SetupProgressBar.IsIndeterminate || Math.Abs(setupWin.SetupProgressBar.Value-62)>0.5 ||
                   setupWin.ProgressPercentText.Text!="62%" || string.IsNullOrWhiteSpace(setupWin.ProgressDetailText.Text))
                    throw new Exception("SetupWindow progress bar or background detail mismatch");
                var original=new SetupOptions(SetupMode.Upgrade,@"C:\Program Files\Network Ledger",AppContext.BaseDirectory,
                    AutoStartTray:false,DesktopShortcut:false,LaunchAfterInstall:false);
                var busy=new SetupFileBusyException(Path.Combine(original.InstallDirectory,@"WinDivert\WinDivert64.sys"),new IOException());
                setupWin.ShowFailure(original,false,false,busy);
                setupWin.UpdateLayout();
                if(!setupWin.CancelBtn.IsVisible || !setupWin.PrimaryBtn.IsEnabled || !Equals(setupWin.PrimaryBtn.Content,"Retry") ||
                   setupWin.CompleteSubtitleText.ActualHeight<30 || setupWin.CompleteSubtitleText.ActualWidth>setupWin.ActualWidth-100)
                    throw new Exception("Setup retry or error wrapping unavailable");
                setupWin.PrimaryBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if(retried!=original || !Equals(setupWin.PrimaryBtn.Content,"Finish") || setupWin.CancelBtn.IsVisible)
                    throw new Exception("Setup retry lost options or did not reach Finish");
                Console.WriteLine("PASS: full file lock error wraps and Retry preserves upgrade options");
                setupWin.UpdateLayout();
                setupWin.PrimaryBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally { setupWin.Close(); }
            var samplePkg=new ReleasePackage(new Version(3,9,0),"NetworkLedger-3.9.0-Setup-win-x64.exe",new string('a',64),66_000_000);
            var applyCheck=typeof(Dashboard).GetMethod("ApplyCheckResult",flags)!;
            applyCheck.Invoke(w,[new ReleaseCheckResult(ReleaseCheckState.TaggedWithoutInstaller,[],null,null,new Version(3,9,1)),DateTime.Now,false]);
            if(!w.UpdateStatusText.Text.Contains("Tagged, no Windows installer",StringComparison.OrdinalIgnoreCase) || w.UpdateButton.Visibility==Visibility.Visible)
                throw new Exception("Tagged-without-installer status UI mismatch");
            applyCheck.Invoke(w,[new ReleaseCheckResult(ReleaseCheckState.Failed,[],null,null,null,"Network error reaching GitHub releases."),DateTime.Now,false]);
            if(!w.UpdateStatusText.Text.Contains("Update check failed",StringComparison.OrdinalIgnoreCase))
                throw new Exception("Update check failure status UI mismatch");
            applyCheck.Invoke(w,[new ReleaseCheckResult(ReleaseCheckState.DownloadReady,[samplePkg],samplePkg,null),DateTime.Now,false]);
            if(!w.UpdateStatusText.Text.Contains("Download ready",StringComparison.OrdinalIgnoreCase) || w.UpdateButton.Visibility!=Visibility.Visible)
                throw new Exception("Download ready status UI mismatch");
            typeof(Dashboard).GetMethod("BusyUpdate",flags)!.Invoke(w,[true,true]);
            typeof(Dashboard).GetMethod("RenderUpdateProgress",flags)!.Invoke(w,[samplePkg,new UpdateProgressReport(UpdateStage.Downloading,33_000_000,66_000_000,2_500_000,Segmented:true)]);
            w.UpdateLayout();
            if(w.UpdateProgress.IsIndeterminate || Math.Abs(w.UpdateProgress.Value-50)>0.5 || w.UpdatePercentText.Text!="50%" ||
               w.CancelUpdateButton.Visibility!=Visibility.Visible || w.PauseUpdateButton.Visibility!=Visibility.Visible || !Equals(w.PauseUpdateButton.Content,"Pause"))
                throw new Exception("Update download progress UI mismatch");
            typeof(Dashboard).GetMethod("RenderUpdateProgress",flags)!.Invoke(w,[samplePkg,new UpdateProgressReport(UpdateStage.Paused,33_000_000,66_000_000,0,Segmented:true)]);
            w.UpdateLayout();
            if(w.PauseUpdateButton.Visibility!=Visibility.Visible || !Equals(w.PauseUpdateButton.Content,"Resume") ||
               w.CancelUpdateButton.Visibility!=Visibility.Visible || !w.UpdateStatusText.Text.Contains("Paused",StringComparison.OrdinalIgnoreCase))
                throw new Exception("Update paused UI mismatch");
            typeof(Dashboard).GetMethod("RenderUpdateProgress",flags)!.Invoke(w,[samplePkg,new UpdateProgressReport(UpdateStage.Verifying,66_000_000,66_000_000,0,Segmented:true)]);
            w.UpdateLayout();
            if(w.PauseUpdateButton.Visibility==Visibility.Visible || !w.UpdateStatusText.Text.Contains("Verifying",StringComparison.OrdinalIgnoreCase))
                throw new Exception("Update verifying UI mismatch");
            typeof(Dashboard).GetMethod("RenderUpdateProgress",flags)!.Invoke(w,[samplePkg,new UpdateProgressReport(UpdateStage.Installing,40,100,0)]);
            if(w.UpdateProgress.IsIndeterminate || Math.Abs(w.UpdateProgress.Value-40)>0.5 || w.UpdatePercentText.Text!="40%" || w.PauseUpdateButton.Visibility==Visibility.Visible)
                throw new Exception("Update portable install progress UI mismatch");
            typeof(Dashboard).GetMethod("RenderUpdateProgress",flags)!.Invoke(w,[samplePkg,new UpdateProgressReport(UpdateStage.Installing,0,0,0)]);
            w.UpdateLayout();
            if(w.PauseUpdateButton.Visibility==Visibility.Visible || w.CancelUpdateButton.Visibility==Visibility.Visible ||
               !w.UpdateStatusText.Text.Contains("Installing",StringComparison.OrdinalIgnoreCase))
                throw new Exception("Windows Installer handoff must hide Pause and Cancel");
            typeof(Dashboard).GetMethod("BusyUpdate",flags)!.Invoke(w,[false,false]);
            w.BackdropChoice.SelectedIndex=1;
            if(DwmGetWindowAttribute(hwnd,38,out var material,4)==0 && backdrop==2 && material!=4) throw new Exception("Mica Alt did not apply");
            w.BackdropChoice.SelectedIndex=0;
            w.Background=Appearance.Brush("BaseFill");
            Console.WriteLine("PASS: Space, rate catch-up, grouped alerts, directional blocks, sidebar collapse, top telemetry, Network Tools, SetupWindow, Mica and Mica Alt");
            w.Limit.Text="200";
            typeof(Dashboard).GetMethod("SaveLimit",flags)!.Invoke(w,[w.Limit,new RoutedEventArgs()]);
            if(!File.Exists(Path.Combine(tmp.FullName,"budget.json")) || w.BudgetBar.Value<=0) throw new Exception("Budget failed");
            Render("settings");
            w.Width=980;w.Height=630;
            w.HomeNav.IsChecked=true;
            if(w.TopTelemetryButton.Visibility!=Visibility.Visible) throw new Exception("Top telemetry bar hidden in compact layout");
            Render("compact");
            w.Devices.Networks=()=>[view];w.DevicesNav.IsChecked=true;WaitDevices();
            Render("compact-devices");
            w.HomeNav.IsChecked=true;
            w.ScopeBox.SelectedIndex=2;
            if(w.Programs.Items.Count!=2) throw new Exception("Local scope failed");
            Console.WriteLine("PASS: WPF navigation, sort, app search, app history, grouping, date bounds, budget and scope");
        }
        finally { w.Shutdown();w.Close();app.Shutdown();tmp.Delete(true); }
    }
}


