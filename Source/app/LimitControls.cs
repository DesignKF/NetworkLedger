using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NetworkLedger;

partial class Dashboard
{
    readonly Bandwidth bandwidth;
    bool SpeedPageOpen=>LimitsNav.IsChecked==true;
    sealed record CapItem(Cap Rule,string Status)
    {
        public string Rates=>$"Download   {Rule.Describe(false)}      ·      Upload   {Rule.Describe(true)}";
    }

    void UpdateCaps()
    {
        var items=bandwidth.Limits.Select(c=>new CapItem(c,bandwidth.State(c.Path))).ToArray();
        NoCaps.Visibility=ShowIf(items.Length==0);
        if(CapList.ItemsSource is not CapItem[] old || !old.SequenceEqual(items)) CapList.ItemsSource=items;
    }
    void ShowCap(string path)
    {
        var cap=bandwidth.Limits.FirstOrDefault(c=>string.Equals(c.Path,path,StringComparison.OrdinalIgnoreCase));
        LimitsNav.IsChecked=true;
        cap??=new(path,0,0);
        CapName.Text=cap.Name;
        CapStart.Text=Cap.Clock(cap.StartMinute);CapEnd.Text=Cap.Clock(cap.EndMinute);
        CapQuota.Text=cap.QuotaMiB.ToString();
        CapAddress.Text=cap.Address;CapPort.Text=cap.RemotePort.ToString();CapLocal.Text=cap.LocalPort.ToString();
        CapWeight.ItemsSource=new[]{"None","Low","Normal","High"};
        CapWeight.SelectedIndex=Array.IndexOf(new[]{0,1,2,4},cap.Weight);CapWeight.IsEnabled=!cap.Group;
        CapProtocol.ItemsSource=new[]{"Any","TCP","UDP"};CapProtocol.SelectedItem=cap.Protocol;
        CapPath.Text=path;
        DownloadLimit.Text=(cap?.Download??0).ToString();
        UploadLimit.Text=(cap?.Upload??0).ToString();
        BlockDownload.IsChecked=cap?.BlockDownload??false;
        BlockUpload.IsChecked=cap?.BlockUpload??false;
        CapEditor.Visibility=Visibility.Visible;
        SpeedPage.ScrollToTop();
        if(DownloadLimit.IsEnabled){DownloadLimit.Focus();DownloadLimit.SelectAll();}
    }
    void CapFromRow(object sender,RoutedEventArgs e)=>ShowCap(((AppRow)((Button)sender).DataContext).Key);
    void PcCap(object sender,RoutedEventArgs e)=>ShowCap(Cap.Computer);
    void UserCap(object sender,RoutedEventArgs e)
    {
        string user=Microsoft.VisualBasic.Interaction.InputBox("Enter a Windows account (DOMAIN\\user).","Windows user",
            Environment.UserDomainName+"\\"+Environment.UserName).Trim();
        if(user=="") return;
        Try(()=>ShowCap(Cap.UserPrefix+new System.Security.Principal.NTAccount(user).Translate(typeof(System.Security.Principal.SecurityIdentifier)).Value));
    }
    void PickCap(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog{Filter="Windows programs (*.exe)|*.exe",CheckFileExists=true};
        if(dialog.ShowDialog(this)!=true) return;
        if(!Usage.LooksLikeExe(dialog.FileName) || Firewall.IsProtected(dialog.FileName))
        {ShowError("Choose a local desktop program outside the Windows folder.");return;}
        ShowCap(dialog.FileName);
    }
    void EditCap(object sender,RoutedEventArgs e)=>ShowCap(((CapItem)((Button)sender).DataContext).Rule.Path);
    void RemoveCap(object sender,RoutedEventArgs e)
    {
        var cap=((CapItem)((Button)sender).DataContext).Rule;
        if(Confirm("Remove transfer blocks and speed limits for this program? Firewall rules stay unchanged.\n\n"+cap.Path,"Remove traffic rules")) ApplyCap(new(cap.Path,0,0));
    }
    void CancelCap(object sender,RoutedEventArgs e)=>CapEditor.Visibility=Visibility.Collapsed;
    void DirectionChanged(object sender,RoutedEventArgs e)
    {
        var control=sender==BlockDownload?DownloadLimit:UploadLimit;
        control.IsEnabled=((CheckBox)sender).IsChecked!=true;
        if(!control.IsEnabled && (!int.TryParse(control.Text,out int rate) || rate is <0 or >1000000))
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
        if(!int.TryParse(DownloadLimit.Text,out var down) || !int.TryParse(UploadLimit.Text,out var up) ||
            down is <0 or >1000000 || up is <0 or >1000000)
        {ShowError("Enter whole numbers from 0 to 1,000,000 KiB/s.");return;}
        if(!TimeOnly.TryParseExact(CapStart.Text,"HH:mm",out var start) || !TimeOnly.TryParseExact(CapEnd.Text,"HH:mm",out var end) ||
            !int.TryParse(CapQuota.Text,out var quota) || !int.TryParse(CapPort.Text,out var port) || !int.TryParse(CapLocal.Text,out var local))
        {ShowError("Use 24-hour times (HH:mm) and whole numbers for quota and ports.");return;}
        var rule=new Cap(CapPath.Text,down,up,BlockDownload.IsChecked==true,BlockUpload.IsChecked==true,
            start.Hour*60+start.Minute,end.Hour*60+end.Minute,quota,CapAddress.Text.Trim(),port,local,(string)CapProtocol.SelectedItem,
            new[]{0,1,2,4}[CapWeight.SelectedIndex]);
        if(!rule.ConditionsValid){ShowError("Check the address, quota and port range (0–65535).");return;}
        if(rule.HasRule && (rule.Group || bandwidth.Limits.Count==0 || rule.BlockDownload || rule.BlockUpload) && !Confirm(
            $"{rule.Name}\nDownload: {rule.Describe(false)}\nUpload: {rule.Describe(true)}\n{rule.Conditions}\n{rule.Path}\n\nWinDivert filters matching data while Network Ledger runs. Broad rules may interrupt this PC or remote access. Short connections and shared ports may bypass these rules. Rules resume on launch.","Apply traffic rules")) return;
        ApplyCap(rule);
    }
}
