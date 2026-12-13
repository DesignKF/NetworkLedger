using System.Windows;

namespace NetworkLedger;

partial class VirusTotalDialog : Window
{
    readonly CancellationTokenSource stop=new();
    string? report;
    readonly bool oneClick;
    internal System.Security.SecureString? SessionKey {get;private set;}
    public VirusTotalDialog(string path,bool oneClick=false)
    {
        InitializeComponent();
        FilePath.Text=path;
        this.oneClick=oneClick;
        if(oneClick)
        {
            Title="Scan with VirusTotal";
            Prompt.Text="Enable one-click scans for this session?";
            Web.Visibility=Visibility.Collapsed;
            Upload.Content="Enable and upload";
            KeyNotice.Text="This uploads the file above now. Each time you choose Scan with VirusTotal in Connections, the selected program file will be uploaded automatically. Your API key stays in memory until you forget it or quit.";
        }
        System.Windows.Automation.AutomationProperties.SetHelpText(ApiKey,KeyNotice.Text);
        ContentRendered+=(_,_)=>ApiKey.Focus();
        Closed+=(_,_)=>{stop.Cancel();stop.Dispose();ApiKey.Clear();};
    }
    void KeyChanged(object sender,RoutedEventArgs e)
    {
        using var key=ApiKey.SecurePassword;
        Upload.IsEnabled=key.Length>0;
    }
    void OpenWebsite(object sender,RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(FilePath.Text);
            Dashboard.Browse(VirusTotal.Website);
            Close();
        }
        catch(Exception ex){Status.Visibility=Visibility.Visible;Status.Text=ex.Message;}
    }
    async void UploadFile(object sender,RoutedEventArgs e)
    {
        if(oneClick)
        {
            if(!VirusTotal.ValidKey(ApiKey.Password.Trim()))
            {
                Status.Visibility=Visibility.Visible;
                Status.Text="Enter a valid VirusTotal API key.";
                ApiKey.Focus();
                return;
            }
            SessionKey=ApiKey.SecurePassword;
            DialogResult=true;
            return;
        }
        if(report!=null)
        {
            try { Dashboard.Browse(report);Close(); }
            catch(Exception ex){Status.Visibility=Visibility.Visible;Status.Text=ex.Message;}
            return;
        }
        var token=stop.Token;
        Upload.IsEnabled=ApiKey.IsEnabled=Web.IsEnabled=false;
        Status.Visibility=Visibility.Visible;
        Status.Text="Preparing and uploading the file…";
        try
        {
            report=await VirusTotal.Submit(FilePath.Text,ApiKey.Password.Trim(),token);
            if(token.IsCancellationRequested) return;
            ApiKey.Clear();
            Status.Text="Submitted. The report may take a few minutes to appear.";
            Upload.Content="Open report";
            Cancel.Content="Close";
            Upload.IsEnabled=true;
        }
        catch(Exception ex)
        {
            if(token.IsCancellationRequested) return;
            Status.Text="Submission could not be confirmed. "+ex.Message;
            Upload.IsEnabled=ApiKey.IsEnabled=Web.IsEnabled=true;
        }
    }
}
