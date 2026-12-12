using System.Windows;

namespace NetworkLedger;

partial class VirusTotalDialog : Window
{
    readonly CancellationTokenSource stop=new();
    string? report;
    public VirusTotalDialog(string path)
    {
        InitializeComponent();
        FilePath.Text=path;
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
        catch(Exception ex){MessageBox.Show(this,ex.Message,Title);}
    }
    async void UploadFile(object sender,RoutedEventArgs e)
    {
        if(report!=null)
        {
            try { Dashboard.Browse(report);Close(); }
            catch(Exception ex){MessageBox.Show(this,ex.Message,Title);}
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
