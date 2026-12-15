using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetworkLedger;

static class DeviceWorkflow
{
    sealed class Simulated(string key,string mac):IDeviceInternet
    {
        public string NetworkKey=>key;
        public string Mac=>mac;
        public bool Authorized {get;set;}
        public IReadOnlyList<InternetMonth> History=>[
            new(new(2025,5,1),new Dictionary<string,long>{{mac,2_000_000_000},{"02:00:00:00:00:22",3_000_000_000}},true),
            new(new(2025,6,1),new Dictionary<string,long>{{mac,99_000_000_000}},false)];
        public IReadOnlyDictionary<InternetRule,RuleReport> Rules=>new Dictionary<InternetRule,RuleReport>
        {
            [InternetRule.Pause]=new("allowed",true,true),
            [InternetRule.Schedule]=new("Mon–Fri 21:00–06:00",false,true,DateTimeOffset.Now.AddDays(1),"Pause"),
            [InternetRule.Download]=new("12",true,false)
        };
        public int Writes;
        public Task<RuleReport> Apply(InternetChange change,Func<bool> networkMatches)
        {
            if(!networkMatches()) throw new Exception("Invalid destination");
            Writes++;
            return Task.FromResult(new RuleReport(change.Value??"Removed",false,true,DateTimeOffset.Now.AddDays(1),"Pause"));
        }
    }
    static void Check(bool value,string label)
    {
        if(!value) throw new Exception("FAIL "+label);
        Console.WriteLine("PASS "+label);
    }
    static void Pump(Func<bool> ready)
    {
        var until=DateTime.UtcNow.AddSeconds(12);
        do
        {
            Dispatcher.CurrentDispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
            if(ready()) return;
            Thread.Sleep(10);
        }while(DateTime.UtcNow<until);
        throw new TimeoutException("WPF startup or refresh timed out");
    }
    static void Render(Dashboard w,string name)
    {
        w.Background=Appearance.Brush("BaseFill");
        w.UpdateLayout();
        var image=new RenderTargetBitmap((int)w.ActualWidth,(int)w.ActualHeight,96,96,PixelFormats.Pbgra32);
        image.Render(w);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream=File.Create(Path.Combine(AppContext.BaseDirectory,name+".png"));
        encoder.Save(stream);
    }
    static Button? TypeButton(DependencyObject root)
    {
        if(root is Button {Content:"Set type",IsVisible:true} button) return button;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            if(TypeButton(VisualTreeHelper.GetChild(root,i)) is {} match) return match;
        return null;
    }
    static bool HasBottomBar(DependencyObject root)
    {
        if(root is ScrollViewer {ComputedHorizontalScrollBarVisibility:Visibility.Visible}) return true;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            if(HasBottomBar(VisualTreeHelper.GetChild(root,i))) return true;
        return false;
    }
    static void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void Press(UIElement element,Key key,RoutedEvent route)
    {
        element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(element),0,key){RoutedEvent=route});
    }
    public static void Run(Application app)
    {
        var temp=Directory.CreateTempSubdirectory("NetworkLedger-workflow-");
        try
        {
            var phone=new Observation("02:10:20:30:40:50","192.168.1.34",true,"Kitchen phone",true,"Phone","Example","Model Z");
            var home=new NetworkView("Wi-Fi","wifi","192.168.1.10",24,"192.168.1.1","02:00:00:00:00:01","02:00:00:00:00:02",
                [phone,new("00:15:AF:30:40:51","192.168.1.48",true),new("02:10:20:30:40:52","192.168.1.56",false)],"HomeWiFi");
            var office=home with {GatewayMac="02:00:00:00:00:03",Neighbors=[phone],WifiName="OfficeWiFi"};
            var folder=Path.Combine(temp.FullName,"Networks");
            string file=Path.Combine(folder,home.Key+".json");
            foreach(var view in new[]{home,office})
            {
                var b=new DeviceBook();
                b.Update(view,view.Neighbors,DateTimeOffset.Now.AddDays(-2));
                b.Save(Path.Combine(folder,view.Key+".json"));
            }
            string cache=Path.Combine(temp.FullName,"dbip-country.csv.gz");
            foreach(var mode in new[]{"missing","valid","malformed"})
            {
                if(mode=="valid")
                {
                    using var writer=new StreamWriter(new GZipStream(File.Create(cache),CompressionMode.Compress));
                    for(int i=0;i<1024;i++) writer.WriteLine($"1.2.{i/256}.{i%256},1.2.{i/256}.{i%256},TZ");
                    for(int i=0;i<1024;i++) writer.WriteLine($"2001:db8::{i:x},2001:db8::{i:x},TZ");
                }
                if(mode=="malformed") File.WriteAllText(cache,"bad gzip");
                var w=new Dashboard(new Ledger(Path.Combine(temp.FullName,"History"))){Left=-15000,Top=-15000,
                    WindowStartupLocation=WindowStartupLocation.Manual,ShowInTaskbar=false,ShowActivated=false};
                var d=w.Devices;
                var active=home;
                d.Networks=()=>[active];
                d.VerifyNeighbors=(_,_,_)=>Task.FromResult(new List<Observation>());
                d.DiscoverLan=(_,_,_)=>Task.FromResult(new Dictionary<string,LanHint>());
                d.ReadHints=()=>new(){{"192.168.1.48",new("Office-laptop.local","Windows DNS cache")}};
                d.ResolveName=_=>Task.FromResult("Office-printer.local");
                using var signal=new EventWaitHandle(false,EventResetMode.AutoReset);
                try
                {
                    w.Start(signal);
                    ((DispatcherTimer)typeof(Dashboard).GetField("timer",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(w)!).Stop();
                    w.Show();
                    Pump(()=>w.CountryButton.IsEnabled && d.ReloadButton.IsEnabled);
                    string expected=mode switch{"missing"=>"No database","valid"=>"Updated",_=>"unavailable"};
                    Check(w.CountryStatus.Text.Contains(expected) && w.IsVisible,mode+" country cache, Dashboard.Start and Show");
                    w.DevicesNav.IsChecked=true;
                    Pump(()=>d.ReloadButton.IsEnabled);
                    var grid=d.GridClients;
                    Check(grid.Items.Count==4 && !d.Alerts.IsChecked!.Value,"two networks with overlapping IP and MAC, alerts off");
                    if(mode=="valid")
                    {
                        Check(grid.Items.Cast<Client>().Single(c=>c.Label=="Desk").Owner.Key==home.Key,"rename survives restart and is network scoped");
                        grid.SelectedItem=grid.Items.Cast<Client>().Single(c=>c.Label=="Desk");
                        Check(d.Timeline.Items.Cast<Activity>().Any(e=>e.Text.Contains("App closed")),"recording gap after restart");
                        Check(grid.Items.Cast<Client>().Single(c=>c.Mac.EndsWith("52")).CustomType=="Camera","custom type survives restart");
                        Click(d.ResetButton);
                        Check(DeviceBook.Load(file).Clients.First().Label=="" && d.Alias.Text==phone.Name,"reset detected name");
                    }
                    if(mode!="missing") continue;
                    Pump(()=>grid.Items.Cast<Client>().Any(c=>c.Display=="Office-laptop.local"));
                    Render(w,"device-list");
                    Check(!HasBottomBar(grid),"default list fits without a bottom scrollbar");
                    var unlabelled=grid.Items.Cast<Client>().Single(c=>c.Mac.EndsWith("52"));
                    Check(unlabelled.Display.Contains("304052") && !unlabelled.Display.Contains("Local MAC") && unlabelled.TypeLabel=="Device" && unlabelled.Connection=="Offline",
                        "anonymous private-MAC device uses friendly label, Device type, and Offline status");
                    var confirmedLaptop=grid.Items.Cast<Client>().Single(c=>c.Mac.EndsWith("51"));
                    Check(confirmedLaptop.LastSeenNetwork=="HomeWiFi" && unlabelled.LastSeenNetwork=="",
                        "Last seen column shows Wi-Fi name for confirmed devices only");
                    grid.SelectedItem=unlabelled;
                    Pump(()=>d.DetailCard.IsVisible);
                    d.TypeChoice.SelectedItem="Camera";
                    Click(d.SaveButton);
                    Check(DeviceBook.Load(file).Clients.Last() is {CustomType:"Camera",Label:""} && unlabelled.TypeLabel=="Camera" && unlabelled.DeviceType=="Camera (yours)",
                        "device type override saved without turning generated label into alias");
                    Click(d.CloseButton);
                    w.ThemeChoice.SelectedIndex=0;
                    w.Width=980;
                    Pump(()=>true);
                    Check(!HasBottomBar(grid),"compact light theme list fits minimum window");
                    w.Width=1220;
                    w.ThemeChoice.SelectedIndex=1;
                    Pump(()=>true);
                    var laptop=grid.Items.Cast<Client>().Single(c=>c.Mac.EndsWith("51"));
                    grid.SelectedItem=laptop;
                    Check(laptop.NameSource=="Windows DNS cache" && laptop.TypeLabel=="Laptop" && laptop.Connection=="Online","active Windows name hint, Laptop type, and Online status");
                    Click(d.LookupButton);
                    Pump(()=>d.LookupButton.IsEnabled);
                    Check(laptop.Detected=="Office-printer.local" && laptop.TypeLabel=="Printer","Windows lookup with fresh address confirmation");
                    Click(d.CloseButton);
                    _=d.RefreshNetwork();Pump(()=>d.ReloadButton.IsEnabled);
                    grid.Items.SortDescriptions.Add(new System.ComponentModel.SortDescription("AddressOrder",System.ComponentModel.ListSortDirection.Descending));
                    d.Query.Text="192.168.1.";
                    Check(((Client)grid.Items[0]).Ip.EndsWith(".56") && grid.Items.Count==4,"numeric IP sort and search");
                    d.Query.Text="02-10-20-30-40-50";
                    Check(grid.Items.Count==2 && grid.Items.SortDescriptions.Count==1,"MAC search and sort across filtering");
                    Click(d.ClearButton);
                    grid.Items.SortDescriptions.Clear();
                    d.Query.Text="Model Z";
                    d.Scope.SelectedItem=grid.Items.Cast<Client>().First(c=>c.Owner.Key==home.Key).Network;
                    d.Types.SelectedItem=d.Types.Items.Cast<object>().First(x=>x.ToString()!.StartsWith("Mobile"));
                    d.Mode.SelectedItem="Online";
                    Check(grid.Items.Count==1 && d.Types.SelectedIndex>0 && d.ClearButton.IsEnabled,"combined filters with counted types, Online status, and model search");
                    grid.SelectedIndex=0;
                    Pump(()=>d.DetailCard.IsVisible);
                    Check(d.Alias.Text==phone.Name && !d.Manage.IsEnabled && d.UsageText.Text.Contains("Unavailable") &&
                        d.RuleEditor.Visibility==Visibility.Collapsed,"row opens details, unavailable provider");
                    Press(grid,Key.F2,Keyboard.PreviewKeyDownEvent);
                    Check(d.QuickEdit.IsVisible,"F2 shows list rename");
                    d.QuickName.Text="Desk";Click(d.QuickSave);
                    Check(d.Info.Text.Contains(phone.Name) && DeviceBook.Load(file).Clients.First().Label=="Desk","save and separate detected name");
                    Click(d.CloseButton);
                    Check(grid.Items.Count==1 && d.Query.Text=="Model Z" && !d.DetailCard.IsVisible,"return keeps filters");
                    Click(d.ClearButton);
                    grid.SelectedIndex=0;
                    grid.CurrentCell=new DataGridCellInfo(grid.Items[0],grid.Columns[0]);
                    grid.UpdateLayout();
                    Press(grid,Key.Down,Keyboard.KeyDownEvent);
                    Check(grid.SelectedIndex==1 && d.Alias.Text==((Client)grid.Items[1]).Display,"Down arrow updates detail");
                    grid.SelectedItem=grid.Items.Cast<Client>().Single(c=>c.Label=="Desk");
                    Render(w,"device-detail");
                    Check(!HasBottomBar(grid),"detail pane preserves a scroll-free summary");
                    d.AllColumns.IsChecked=true;
                    d.AllColumns.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Render(w,"device-columns");
                    Check(HasBottomBar(grid) && grid.FrozenColumnCount==0 && grid.Columns.All(c=>c.Visibility==Visibility.Visible),"full width scrolling for extended columns");
                    d.AllColumns.IsChecked=false;
                    d.AllColumns.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var sim=new Simulated(home.Key,phone.Mac);
                    d.InternetFor=_=>sim;
                    void Refresh(){_=d.RefreshNetwork();Pump(()=>d.ReloadButton.IsEnabled);}
                    Refresh();
                    Check(!d.Manage.IsEnabled,"unverified provider stays disabled");
                    sim.Authorized=true;
                    Refresh();
                    Check(d.UsageText.Text.Contains("#2 of 2") && !d.UsageText.Text.Contains("99") && d.Manage.IsEnabled &&
                        d.RuleKind.Items.Count==1 && d.RuleStatus.Text.Contains("Not enforced") && d.RuleStatus.Text.Contains("Next change") &&
                        DevicesPane.ValidValue(InternetRule.Schedule,"12345 21:00 06:00") && !DevicesPane.ValidValue(InternetRule.Schedule,"8 25:00 06:00"),
                        "authorized monthly rankings, partial capabilities, recurring schedule and enforcement");
                    var desk=(Client)grid.SelectedItem;
                    var response=d.ApplyVerified(sim,desk,new(InternetRule.Schedule,"12345 21:00 06:00")).GetAwaiter().GetResult();
                    Check(sim.Writes==1 && response.Enforced==false && response.Next!=null,"simulated schedule readback distinguishes unenforced changes");
                    void Denied(InternetRule rule)
                    {
                        try
                        {
                            d.ApplyVerified(sim,desk,new(rule,"12")).GetAwaiter().GetResult();
                            throw new Exception("Unexpected gateway write");
                        }
                        catch(InvalidOperationException){Check(sim.Writes==1,"reject "+rule+" without capability or matching network");}
                    }
                    Denied(InternetRule.Upload);
                    Denied(InternetRule.Download);
                    active=office;
                    Denied(InternetRule.Schedule);
                    Refresh();
                    Check(!d.Manage.IsEnabled && grid.Items.Count==4,"network change disables old control");
                    Click(d.EventsButton);
                    d.EventKind.SelectedItem="Recording gap";
                    d.Since.SelectedDate=DateTime.Today;
                    d.Until.SelectedDate=DateTime.Today;
                    d.Query.Text="network changed";
                    Check(d.EventGrid.Items.Count==1,"timeline date, event and text filters");
                    d.Scope.SelectedItem=d.EventGrid.Items.Cast<TimelineRow>().Single().Network;
                    using var csv=new StringWriter();
                    d.WriteCsv(csv);
                    Check(csv.ToString().Contains("Active network changed") && csv.ToString().Split(Environment.NewLine,StringSplitOptions.RemoveEmptyEntries).Length==2,
                        "timeline export contains only filtered rows");
                    Click(d.ClearButton);
                    Render(w,"device-timeline");
                    active=home;
                    Refresh();
                }
                finally{w.Shutdown();w.Close();}
            }
        }
        finally{temp.Delete(true);app.Shutdown();}
    }
}
