using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms=System.Windows.Forms;

namespace NetworkLedger;

partial class Dashboard
{
    readonly NetworkAlerts alerts;
    readonly ObservableCollection<Alert> recent=new();
    Alert? pendingAlert;
    int pendingCount,unread;
    long nextPush;

    void InitializeNotifications()
    {
        AlertList.ItemsSource=recent;
        Devices.Initialize(ledger.DirectoryPath,body=>
        {
            if(!closed && alerts.Options.Devices)
                AddAlert(new(DateTimeOffset.Now,AlertKind.Device,"Device activity",body));
        });
        BackdropChoice.ItemsSource=new[]{"Mica","Mica Alt","Solid"};
        ShowPreferences();
        Activated+=(_,_)=>{if(NoticeFeed.IsVisible) ReadAlerts();};
        ClearNotices.IsEnabled=false;
    }
    void ShowPreferences()
    {
        var saved=alerts.Options;
        NotifyDevices.IsChecked=Devices.AlertsEnabled=saved.Devices;
        NotifyFirst.IsChecked=saved.First;
        NotifyConnections.IsChecked=saved.Connections;
        NotifyReview.IsChecked=saved.Review;
        AskBlock.IsChecked=saved.Ask;
        ReviewUpload.Text=saved.UploadMiB.ToString();
        ReviewPeers.Text=saved.Destinations.ToString();
        BackdropChoice.SelectedIndex=saved.Material;
    }
    void ChangeOptions(AlertOptions next)
    {
        try
        {
            var previous=alerts.Options;
            alerts.SaveOptions(next);
            Devices.AlertsEnabled=next.Devices;
            if(previous.Devices!=next.Devices || previous.First!=next.First ||
                previous.Connections!=next.Connections || previous.Review!=next.Review)
            { pendingAlert=null;pendingCount=0; }
            if(!previous.Devices && next.Devices) Devices.Pulse();
        }
        catch(Exception ex){ShowPreferences();ShowError(ex.Message);}
    }
    void CategoriesChanged(object sender,RoutedEventArgs e)
    {
        ChangeOptions(alerts.Options with {Devices=NotifyDevices.IsChecked==true,First=NotifyFirst.IsChecked==true,
            Connections=NotifyConnections.IsChecked==true,Review=NotifyReview.IsChecked==true,Ask=AskBlock.IsChecked==true});
    }
    void SaveThresholds(object sender,RoutedEventArgs e)
    {
        if(!int.TryParse(ReviewUpload.Text,out int upload) || upload is <1 or >1000000 ||
            !int.TryParse(ReviewPeers.Text,out int peers) || peers is <2 or >1000)
        {
            ShowError("Enter an upload threshold of 1–1,000,000 MiB and 2–1,000 external addresses.");
            return;
        }
        ChangeOptions(alerts.Options with {UploadMiB=upload,Destinations=peers});
    }

    void BackdropChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || BackdropChoice.SelectedIndex<0 || alerts.Options.Material==BackdropChoice.SelectedIndex) return;
        ChangeOptions(alerts.Options with {Material=BackdropChoice.SelectedIndex});
        UpdateBackdrop();
    }
    void UpdateBackdrop()
    {
        bool enabled=Appearance.Backdrop(this,alerts.Options.Material);
        BackdropState.Text=enabled?"Using the Windows desktop backdrop and system theme.":
            alerts.Options.Material==2?"Solid background with the system theme.":"Using solid color. Check Windows transparency effects and accessibility settings.";
    }

    void OpenNotifications(object sender,RoutedEventArgs e)
    {
        AlertNav.IsChecked=true;
        ShowNoticeOptions(false);
        if(VisualTreeHelper.GetChildrenCount(AlertList)>0 && VisualTreeHelper.GetChild(AlertList,0) is ScrollViewer scroll)
            scroll.ScrollToTop();
    }
    void ToggleNoticeOptions(object sender,RoutedEventArgs e)=>ShowNoticeOptions(NoticeSettings.Visibility!=Visibility.Visible);
    void ShowNoticeOptions(bool settings)
    {
        NoticeSettings.Visibility=ShowIf(settings);
        NoticeFeed.Visibility=ClearNotices.Visibility=ShowIf(!settings);
        NoticeHeading.Text=settings?"Notification settings":"This session";
        NoticeOptions.Content=settings?"Back to notifications":"Notification settings";
        if(!settings) ReadAlerts();
    }
    void RecordNotice(Alert notice)
    {
        recent.Insert(0,notice);
        if(recent.Count>200) recent.RemoveAt(recent.Count-1);
        NoAlerts.Visibility=Visibility.Collapsed;
        ClearNotices.IsEnabled=true;
        if(!NoticeFeed.IsVisible || !IsActive || WindowState==WindowState.Minimized)
        {
            unread=Math.Min(unread+1,recent.Count);
            BellCount.Text=unread>99?"99+":unread.ToString();
            BellBadge.Visibility=Visibility.Visible;
            System.Windows.Automation.AutomationProperties.SetName(Bell,$"Notifications, {unread} unread");
        }
    }
    void AddAlert(Alert notice)
    {
        RecordNotice(notice);
        pendingCount++;
        if(pendingAlert==null || Priority(notice.Kind)>Priority(pendingAlert.Kind)) pendingAlert=notice;
    }
    static int Priority(AlertKind kind)=>kind switch
    {
        AlertKind.Review=>4,AlertKind.Device=>3,AlertKind.First=>2,_=>1
    };
    void ReadAlerts()
    {
        unread=0;BellBadge.Visibility=Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(Bell,"Notifications");
    }
    void ClearAlerts(object sender,RoutedEventArgs e)
    {
        recent.Clear();ClearNotices.IsEnabled=false;NoAlerts.Visibility=Visibility.Visible;ReadAlerts();pendingAlert=null;pendingCount=0;
    }
    void PushAlerts()
    {
        if(pendingAlert==null || tray==null || Environment.TickCount64<nextPush) return;
        var notice=pendingAlert;
        var extra=pendingCount>1 && notice.Kind is not (AlertKind.First or AlertKind.Connection)?$"\n+ {pendingCount-1} more in Notifications":"";
        nextPush=Environment.TickCount64+12000;
        pendingCount=0;pendingAlert=null;
        if(alerts.Options.Ask && notice.Kind is AlertKind.Connection or AlertKind.First && Available &&
            !Firewall.IsProtected(notice.Path) && !blocked.ContainsKey(notice.Path) && File.Exists(notice.Path))
            ApplyBlock(notice.Path,true);
        else Notify(notice,extra);
    }
    void Notify(Alert notice,string extra)
    {
        string title=notice.Title.Length<=60?notice.Title:notice.Title[..59]+"…";
        string detail=notice.Detail.Length<=215?notice.Detail:notice.Detail[..214]+"…";
        tray?.ShowBalloonTip(7000,title,detail+extra,notice.Kind==AlertKind.Review?Forms.ToolTipIcon.Warning:Forms.ToolTipIcon.Info);
    }
    void TestAlert(object sender,RoutedEventArgs e)
    {
        var notice=new Alert(DateTimeOffset.Now,AlertKind.Test,"Network Ledger","Test notification. Open Notifications to review recent activity.");
        RecordNotice(notice);Notify(notice,"");
    }
}
