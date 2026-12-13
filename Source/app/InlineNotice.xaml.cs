using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace NetworkLedger;

partial class InlineNotice : UserControl
{
    public InlineNotice()=>InitializeComponent();

    public void Show(string text,bool warning=true)
    {
        Surface.SetResourceReference(Border.BackgroundProperty,warning?"WarnFill":"NavSelected");
        Message.SetResourceReference(TextBlock.ForegroundProperty,warning?"WarnInk":"Ink");
        Message.Text=text;
        Visibility=Visibility.Visible;
        UIElementAutomationPeer.CreatePeerForElement(Message)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
    public void Clear()
    {
        Visibility=Visibility.Collapsed;
        Message.Text="";
    }
    void DismissClick(object sender,RoutedEventArgs e)
    {
        if(IsKeyboardFocusWithin) Dismiss.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        Clear();
        if(Parent is Window window) window.Close();
    }

    // There is no dashboard to host inline feedback when another version owns the instance.
    internal static void StartupConflict()
    {
        var app=Program.CreateApplication();
        app.ShutdownMode=ShutdownMode.OnLastWindowClose;
        var notice=new InlineNotice{Margin=new Thickness(14)};
        var window=new Window{Title="Network Ledger",Content=notice,Width=480,SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize,WindowStartupLocation=WindowStartupLocation.CenterScreen};
        window.SetResourceReference(BackgroundProperty,"BaseFill");
        notice.Show("Another version is running. Choose Settings > Quit Network Ledger in that version, then open this one again.");
        app.Run(window);
    }
}
