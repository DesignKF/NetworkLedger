using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NetworkLedger;

partial class Dashboard
{
    readonly Bandwidth bandwidth;
    bool SpeedPageOpen=>LimitsNav.IsChecked==true;
    string editingRuleId="";
    bool editingEnabled=true;
    int lastRateUnit;
    CheckBox[] capDayBoxes=[];
    sealed record NetworkChoice(string Id,string Label)
    {
        public override string ToString()=>Label;
    }
    sealed record CapItem(Cap Rule,string Status,long UsedBytes)
    {
        public string Rates=>$"Download   {Rule.Describe(false)}      ·      Upload   {Rule.Describe(true)}";
        public string ToggleLabel=>Rule.Enabled?"Pause":"Resume";
        public Visibility QuotaVisibility=>Rule.QuotaMiB>0?Visibility.Visible:Visibility.Collapsed;
        public double QuotaPercent=>Rule.QuotaMiB<=0?0:Math.Min(100d,100d*UsedBytes/(Rule.QuotaMiB*1048576d));
    }

    void InitializeCapControls()
    {
        if(capDayBoxes.Length>0) return;
        string[] labels=["Mon","Tue","Wed","Thu","Fri","Sat","Sun"];
        capDayBoxes=labels.Select(l=>
        {
            var box=new CheckBox{Content=l,IsChecked=true,Margin=new Thickness(0,0,10,0)};
            CapDaysPanel.Children.Add(box);
            return box;
        }).ToArray();
        CapRateUnit.ItemsSource=new[]{"KiB/s","MiB/s","Mbps"};
        CapRateUnit.SelectedIndex=0;
        CapQuotaPeriod.ItemsSource=new[]{"Month","Week","Day"};
        CapQuotaPeriod.SelectedIndex=0;
    }

    void UpdateCaps()
    {
        if(bandwidth.Limits.Count==0)
        {
            if(CapList.ItemsSource is CapItem[] {Length:0}) return;
            NoCaps.Visibility=Visibility.Visible;
            CapList.ItemsSource=Array.Empty<CapItem>();
            return;
        }
        var now=DateTime.Now;
        var items=bandwidth.Limits.Select(c=>new CapItem(c,bandwidth.State(c.RuleKey),c.QuotaMiB>0?bandwidth.QuotaUsed(c,now):0)).ToArray();
        NoCaps.Visibility=ShowIf(items.Length==0);
        if(CapList.ItemsSource is not CapItem[] old || !old.SequenceEqual(items)) CapList.ItemsSource=items;
    }

    static double FromKiB(int kib,int unit)=>unit switch { 1=>Math.Round(kib/1024d,2), 2=>Math.Round(kib*8.192d/1000d,2), _=>kib };
    static int ToKiB(double val,int unit)=>unit switch { 1=>(int)Math.Round(val*1024d), 2=>(int)Math.Round(val*1000d/8.192d), _=>(int)Math.Round(val) };

    void RateUnitChanged(object sender,SelectionChangedEventArgs e)
    {
        if(CapRateUnit.SelectedIndex<0 || CapRateUnit.SelectedIndex==lastRateUnit) return;
        int next=CapRateUnit.SelectedIndex;
        string unitLabel=(string)CapRateUnit.SelectedItem;
        CapDownLabel.Text=$"Download  ({unitLabel})";
        CapUpLabel.Text=$"Upload  ({unitLabel})";
        if(double.TryParse(DownloadLimit.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var d))
            DownloadLimit.Text=FromKiB(ToKiB(d,lastRateUnit),next).ToString(CultureInfo.CurrentCulture);
        if(double.TryParse(UploadLimit.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var u))
            UploadLimit.Text=FromKiB(ToKiB(u,lastRateUnit),next).ToString(CultureInfo.CurrentCulture);
        lastRateUnit=next;
    }

    void ShowCap(string path)=>ShowCapEditor(path,null);

    void ShowCapEditor(string path,string? ruleKey)
    {
        InitializeCapControls();
        Cap? cap=ruleKey!=null
            ? bandwidth.Limits.FirstOrDefault(c=>string.Equals(c.RuleKey,ruleKey,StringComparison.OrdinalIgnoreCase))
            : bandwidth.Limits.FirstOrDefault(c=>string.Equals(c.Path,path,StringComparison.OrdinalIgnoreCase));
        bool creating=ruleKey==null && cap!=null;
        LimitsNav.IsChecked=true;
        if(creating)
        {
            // Adding a new rule when target already has one creates an independent multi-rule entry.
            cap=new(path,0,0,Id:Guid.NewGuid().ToString("N")[..8]);
        }
        else cap??=new(path,0,0);

        editingRuleId=cap.Id;
        editingEnabled=cap.Enabled;
        CapName.Text=cap.Name;
        CapStart.Text=Cap.Clock(cap.StartMinute);CapEnd.Text=Cap.Clock(cap.EndMinute);
        CapQuota.Text=cap.QuotaMiB.ToString();
        CapQuotaPeriod.SelectedItem=cap.QuotaPeriod is "Day" or "Week" or "Month"?cap.QuotaPeriod:"Month";
        for(int i=0;i<7;i++) capDayBoxes[i].IsChecked=(cap.DaysMask&(1<<i))!=0;

        var netChoices=new List<NetworkChoice>{new("","Any network"),new(Cap.MeteredNetwork,"Metered networks")};
        try
        {
            foreach(var p in NetworkProfiles.ReadDetailed().OrderBy(p=>p.Name,StringComparer.CurrentCultureIgnoreCase))
                netChoices.Add(new(p.Id.ToString("N"),p.Name+(p.Metered?" (metered)":"")));
        }
        catch(Exception) { }
        if(cap.NetworkId!="" && !netChoices.Any(n=>string.Equals(n.Id,cap.NetworkId,StringComparison.OrdinalIgnoreCase)))
            netChoices.Add(new(cap.NetworkId,"Saved network ("+cap.NetworkId[..Math.Min(8,cap.NetworkId.Length)]+")"));
        CapNetwork.ItemsSource=netChoices;
        CapNetwork.SelectedItem=netChoices.FirstOrDefault(n=>string.Equals(n.Id,cap.NetworkId,StringComparison.OrdinalIgnoreCase))??netChoices[0];

        CapAddress.Text=cap.Address;CapPort.Text=cap.RemotePort.ToString();CapLocal.Text=cap.LocalPort.ToString();
        CapWeight.ItemsSource=new[]{"None","Low","Normal","High"};
        CapWeight.SelectedIndex=Array.IndexOf(new[]{0,1,2,4},cap.Weight);CapWeight.IsEnabled=!cap.Group;
        CapProtocol.ItemsSource=new[]{"Any","TCP","UDP"};CapProtocol.SelectedItem=cap.Protocol;
        CapPath.Text=path;
        lastRateUnit=0;
        CapRateUnit.SelectedIndex=0;
        CapDownLabel.Text="Download  (KiB/s)";
        CapUpLabel.Text="Upload  (KiB/s)";
        DownloadLimit.Text=cap.Download.ToString();
        UploadLimit.Text=cap.Upload.ToString();
        BlockDownload.IsChecked=cap.BlockDownload;
        BlockUpload.IsChecked=cap.BlockUpload;
        CapEditor.Visibility=Visibility.Visible;
        SpeedPage.ScrollToTop();
        if(DownloadLimit.IsEnabled){DownloadLimit.Focus();DownloadLimit.SelectAll();}
    }
    void CapFromRow(object sender,RoutedEventArgs e)
    {
        var key=((AppRow)((Button)sender).DataContext).Key;
        var existing=bandwidth.Limits.FirstOrDefault(c=>string.Equals(c.Path,key,StringComparison.OrdinalIgnoreCase));
        ShowCapEditor(key,existing?.RuleKey);
    }
    void PcCap(object sender,RoutedEventArgs e)=>ShowCapEditor(Cap.Computer,bandwidth.Limits.FirstOrDefault(c=>c.Machine)?.RuleKey);
    void UserCap(object sender,RoutedEventArgs e)
    {
        string? user=InputDialog.Ask(this,"Windows user","Enter a Windows account (DOMAIN\\user).",
            Environment.UserDomainName+"\\"+Environment.UserName);
        if(string.IsNullOrWhiteSpace(user)) return;
        Try(()=>ShowCapEditor(Cap.UserPrefix+new System.Security.Principal.NTAccount(user).Translate(typeof(System.Security.Principal.SecurityIdentifier)).Value,null));
    }
    void PickCap(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog{Filter="Windows programs (*.exe)|*.exe",CheckFileExists=true};
        if(dialog.ShowDialog(this)!=true) return;
        if(!Usage.LooksLikeExe(dialog.FileName) || Firewall.IsProtected(dialog.FileName))
        {ShowError("Choose a local desktop program outside the Windows folder.");return;}
        ShowCap(dialog.FileName);
    }
    void EditCap(object sender,RoutedEventArgs e)
    {
        var rule=((CapItem)((Button)sender).DataContext).Rule;
        ShowCapEditor(rule.Path,rule.RuleKey);
    }
    void ToggleCap(object sender,RoutedEventArgs e)
    {
        var rule=((CapItem)((Button)sender).DataContext).Rule;
        Try(()=>{bandwidth.SetEnabled(rule.RuleKey,!rule.Enabled);Refresh();});
    }
    void ResetQuotaClick(object sender,RoutedEventArgs e)
    {
        var rule=((CapItem)((Button)sender).DataContext).Rule;
        if(!Confirm($"Reset the tracked {rule.QuotaPeriod.ToLowerInvariant()} quota counter for {rule.Name}?","Reset quota")) return;
        Try(()=>{bandwidth.ResetQuota(rule.RuleKey);Refresh();});
    }
    void RemoveCap(object sender,RoutedEventArgs e)
    {
        var cap=((CapItem)((Button)sender).DataContext).Rule;
        if(Confirm("Remove transfer blocks and speed limits for this rule? Firewall rules stay unchanged.\n\n"+cap.Path,"Remove traffic rules"))
        {
            Try(()=>{bandwidth.Remove(cap.RuleKey);CapEditor.Visibility=Visibility.Collapsed;Refresh();});
        }
    }
    void CancelCap(object sender,RoutedEventArgs e)=>CapEditor.Visibility=Visibility.Collapsed;
    void DirectionChanged(object sender,RoutedEventArgs e)
    {
        var control=sender==BlockDownload?DownloadLimit:UploadLimit;
        control.IsEnabled=((CheckBox)sender).IsChecked!=true;
        if(!control.IsEnabled && (!double.TryParse(control.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out double rate) || rate<0))
            control.Text="0";
    }
    void ApplyCap(Cap cap)
    {
        Try(()=>
        {
            bandwidth.Save(cap);
            CapEditor.Visibility=Visibility.Collapsed;
            Refresh();
        });
    }
    void SaveCap(object sender,RoutedEventArgs e)
    {
        if(!double.TryParse(DownloadLimit.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var downVal) ||
            !double.TryParse(UploadLimit.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var upVal))
        {ShowError("Enter valid non-negative numbers for download and upload limits.");return;}
        int down=ToKiB(downVal,CapRateUnit.SelectedIndex);
        int up=ToKiB(upVal,CapRateUnit.SelectedIndex);
        if(down is <0 or >1000000 || up is <0 or >1000000)
        {ShowError("Converted limits must be between 0 and 1,000,000 KiB/s.");return;}
        if(!TimeOnly.TryParseExact(CapStart.Text,"HH:mm",out var start) || !TimeOnly.TryParseExact(CapEnd.Text,"HH:mm",out var end) ||
            !int.TryParse(CapQuota.Text,out var quota) || !int.TryParse(CapPort.Text,out var port) || !int.TryParse(CapLocal.Text,out var local))
        {ShowError("Use 24-hour times (HH:mm) and whole numbers for quota and ports.");return;}
        int daysMask=0;
        for(int i=0;i<7;i++) if(capDayBoxes[i].IsChecked==true) daysMask|=1<<i;
        if(daysMask==0){ShowError("Select at least one active day of the week.");return;}
        string netId=(CapNetwork.SelectedItem as NetworkChoice)?.Id??"";
        string period=(string?)CapQuotaPeriod.SelectedItem??"Month";
        var rule=new Cap(CapPath.Text,down,up,BlockDownload.IsChecked==true,BlockUpload.IsChecked==true,
            start.Hour*60+start.Minute,end.Hour*60+end.Minute,quota,CapAddress.Text.Trim(),port,local,(string)CapProtocol.SelectedItem,
            new[]{0,1,2,4}[CapWeight.SelectedIndex],editingRuleId,editingEnabled,daysMask,period,netId);
        if(!rule.ConditionsValid){ShowError("Check the address, quota and port range (0–65535).");return;}
        if(rule.HasRule && (rule.Group || bandwidth.Limits.Count==0 || rule.BlockDownload || rule.BlockUpload) && !Confirm(
            $"{rule.Name}\nDownload: {rule.Describe(false)}\nUpload: {rule.Describe(true)}\n{rule.Conditions}\n{rule.Path}\n\nWinDivert filters matching data while Network Ledger runs. Broad rules may interrupt this PC or remote access. Short connections and shared ports may bypass these rules. Rules resume on launch.","Apply traffic rules")) return;
        ApplyCap(rule);
    }
}
