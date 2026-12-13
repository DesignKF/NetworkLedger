using System.Net;
using System.Net.Http;
using System.Security;
using System.Windows;
using System.Windows.Automation.Peers;

namespace NetworkLedger;

partial class Dashboard
{
    SecureString? scanKey;
    CancellationTokenSource? scan;
    string? scanReport;
    internal Func<HttpMessageHandler?> ScanTransport {get;set;}=()=>null;

    void ScanMessage(string text)
    {
        ScanStatus.Text=text;
        UIElementAutomationPeer.CreatePeerForElement(ScanStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    async void ScanConnection(string path)
    {
        if(closed || scan!=null) return;
        try
        {
            if(!Usage.LooksLikeExe(path) || !File.Exists(path) || Path.GetFullPath(path)!=path ||
                path.AsSpan(2).Contains(':') || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The selected executable is unavailable or is a link.");
            if(scanKey==null)
            {
                var setup=new VirusTotalDialog(path,true){Owner=this};
                if(setup.ShowDialog()!=true || setup.SessionKey==null) return;
                scanKey=setup.SessionKey;
            }
            using var request=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            scan=request;
            scanReport=null;
            ReportButton.Visibility=Visibility.Collapsed;
            ScanPanel.Visibility=Visibility.Visible;
            string file=Path.GetFileName(path);
            ScanMessage($"Uploading {file} to VirusTotal…");
            try
            {
                string key=new NetworkCredential("",scanKey).Password.Trim();
                string report=await VirusTotal.Submit(path,key,request.Token,ScanTransport());
                if(request.IsCancellationRequested) return;
                scanReport=report;
                ScanMessage($"VirusTotal accepted {file} for scanning. Results may take a few minutes.");
                ReportButton.Visibility=Visibility.Visible;
            }
            catch(Exception) when(request.IsCancellationRequested){}
            catch(Exception ex)
            {
                ScanMessage($"VirusTotal submission for {file} was not confirmed. "+ex.Message);
            }
            finally{scan=null;}
        }
        catch(Exception ex){if(!closed) ShowError(ex.Message);}
    }

    void OpenScanReport(object sender,RoutedEventArgs e)
    {
        if(scanReport is {} report) Try(()=>Browse(report));
    }
    void ForgetKey(object sender,RoutedEventArgs e)
    {
        ClearScanKey();
        ScanPanel.Visibility=Visibility.Collapsed;
        FlowTable.Focus();
    }
    void ClearScanKey()
    {
        scan?.Cancel();
        scanKey?.Dispose();
        scanKey=null;
        scanReport=null;
    }
}
