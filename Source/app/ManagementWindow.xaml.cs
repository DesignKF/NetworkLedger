using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;

namespace NetworkLedger;

partial class ManagementWindow : Window
{
    readonly Func<Request,bool,Reply> respond;
    readonly CancellationTokenSource stop=new();
    Management? host;
    bool allowed;
    string target="",pin="";
    internal ManagementWindow(Func<Request,bool,Reply> respond)
    {
        InitializeComponent();
        this.respond=respond;
        Account.Text=WindowsIdentity.GetCurrent().Name;
        Closed+=(_,_)=>{stop.Cancel();host?.Dispose();};
        Computer.TextChanged+=Reset;Expected.TextChanged+=Reset;
    }
    void Reset(object sender,TextChangedEventArgs args){Apps.ItemsSource=null;Edit.IsEnabled=allowed=false;}
    async void Toggle(object sender,RoutedEventArgs e)
    {
        if(host!=null){host.Dispose();return;}
        try
        {
            var sid=(SecurityIdentifier)new NTAccount(Account.Text.Trim()).Translate(typeof(SecurityIdentifier));
            if(!sid.IsAccountSid()) throw new ArgumentException("Choose a Windows account.");
            bool manage=Manage.IsChecked==true;
            host=new(sid);
            Account.IsEnabled=Manage.IsEnabled=false;
            Start.Content="Stop session";Fingerprint.Text=host.Pin;
            HostStatus.Text="Sharing on "+Environment.MachineName+" as "+Account.Text;
            await host.Serve(req=>respond(req,manage),s=>HostStatus.Text=DateTime.Now.ToShortTimeString()+" · "+s);
            HostStatus.Text="Sharing stopped.";
        }
        catch(Exception ex){HostStatus.Text=ex.Message;}
        finally
        {
            host?.Dispose();host=null;
            Start.Content="Start session";Fingerprint.Clear();Account.IsEnabled=Manage.IsEnabled=true;
        }
    }
    void SelectApp(object sender,SelectionChangedEventArgs e)
    {
        var item=Apps.SelectedItem as RemoteApp;
        Selected.Text=item?.Path??"";
        Edit.IsEnabled=allowed && item is {Editable:true};
        Down.Text=item?.Download.ToString()??"";Up.Text=item?.Upload.ToString()??"";
    }
    void Read(object sender,RoutedEventArgs e)
    {
        target=Computer.Text.Trim();pin=Expected.Text.Trim();Send(new("snapshot"));
    }
    void Apply(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not RemoteApp app || !allowed) return;
        if(!int.TryParse(Down.Text,out int down)|| !int.TryParse(Up.Text,out int up) || down is <0 or >1000000 || up is <0 or >1000000)
        {Status.Text="Use 0 to 1,000,000 KiB/s. Zero is unlimited.";return;}
        if(MessageBox.Show(this,$"Change rates on {target} for {app.Path}?\nDownload {Cap.Format(down)} · Upload {Cap.Format(up)}",
            Title,MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
            Send(new("rates",app.Path,down,up));
    }
    async void Send(Request request)
    {
        Refresh.IsEnabled=Computer.IsEnabled=Expected.IsEnabled=allowed=false;
        Apps.ItemsSource=null;Status.Text="Connecting…";
        try
        {
            var result=await Management.Call(target,pin,request,stop.Token);
            allowed=result.Manage;Apps.ItemsSource=result.Apps;
            Status.Text=result.Error??(allowed?"Can edit basic rates. Zero is unlimited. Advanced and protected rules stay read-only.":"Read only");
        }
        catch(Exception ex){Status.Text=ex.Message;}
        finally{Refresh.IsEnabled=Computer.IsEnabled=Expected.IsEnabled=true;}
    }
}

partial class Dashboard
{
    ManagementWindow? management;
    void OpenManagement(object sender,RoutedEventArgs e)
    {
        if(management!=null){management.Activate();return;}
        management=new(Respond){Owner=this};
        management.Closed+=(_,_)=>management=null;
        management.Show();
    }
    internal Reply Respond(Request request,bool manage)
    {
        var today=DateOnly.FromDateTime(DateTime.Today);
        var data=ledger.Read(today,today);
        var caps=bandwidth.Limits.Where(c=>!c.Group).ToDictionary(c=>c.Path,StringComparer.OrdinalIgnoreCase);
        foreach(var path in caps.Keys) data.TryAdd(path,default);
        bool Editable(string path)
        {
            var old=caps.GetValueOrDefault(path);
            return !Firewall.IsProtected(path) && (old==null || old==new Cap(old.Path,old.Download,old.Upload)) && File.Exists(path);
        }
        if(request.Action=="rates")
        {
            var path=data.Keys.FirstOrDefault(p=>string.Equals(p,request.Path,StringComparison.OrdinalIgnoreCase));
            if(!manage || path==null || !Usage.LooksLikeExe(path) || !Editable(path) ||
                request.Download is <0 or >1000000 || request.Upload is <0 or >1000000)
                return new([],false,"Rate change denied.");
            var change=new Cap(path,request.Download,request.Upload);
            bandwidth.Save(change);caps[path]=change;
            AddAlert(new(DateTimeOffset.Now,AlertKind.Device,"Remote rate change",change.Name+" · "+change.Describe(false)+" / "+change.Describe(true)));
        }
        else if(request.Action!="snapshot") return new([],false,"Unsupported request.");
        return new(data.Where(p=>Usage.LooksLikeExe(p.Key)).OrderByDescending(p=>p.Value.Sent(Scope.All)+p.Value.Received(Scope.All))
            .Take(2000).Select(p=>new RemoteApp(p.Key,p.Value.Received(Scope.All),p.Value.Sent(Scope.All),
                caps.GetValueOrDefault(p.Key)?.Download??0,caps.GetValueOrDefault(p.Key)?.Upload??0,manage && Editable(p.Key))).ToArray(),manage);
    }
}
