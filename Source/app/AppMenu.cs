using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace NetworkLedger;

partial class Dashboard
{
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int SHParseDisplayName(string name,nint context,out nint pidl,uint attributes,nint result);
    [DllImport("shell32.dll")]
    static extern int SHOpenFolderAndSelectItems(nint pidl,uint count,nint children,uint flags);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool SHObjectProperties(nint owner,uint type,string path,string? page);

    static void ShowInExplorer(string path)
    {
        Marshal.ThrowExceptionForHR(SHParseDisplayName(path,0,out var pidl,0,0));
        try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(pidl,0,0,0)); }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }
    internal static void Browse(string url)=>Process.Start(new ProcessStartInfo(url){UseShellExecute=true});
    async void CheckReport(string path)
    {
        try
        {
            await using var file=VirusTotal.Open(path);
            var report=await VirusTotal.Report(file,CancellationToken.None);
            if(!closed) Browse(report);
        }
        catch(Exception ex){if(!closed) ShowError(ex.Message);}
    }

    void MenuAction(ContextMenu menu,string label,bool enabled,Action action,string? tip=null)
    {
        var item=new MenuItem{Header=label,IsEnabled=enabled,ToolTip=enabled?tip:"Executable unavailable"};
        ToolTipService.SetShowOnDisabled(item,true);
        item.Click+=(_,_)=>Try(action);
        menu.Items.Add(item);
    }

    void ConnectionMenuOpened(object sender,RoutedEventArgs e)
    {
        var menu=(ContextMenu)sender;
        menu.Items.Clear();
        if(menu.PlacementTarget is not DataGridRow {Item:Flow flow} row) return;
        row.IsSelected=true;
        // Capture the clicked record before live refresh recycles the row.
        string path=flow.Key.App;
        bool named=Usage.LooksLikeExe(path);
        string name=named?Path.GetFileName(path):path.StartsWith("[Path unavailable] ",StringComparison.Ordinal)?
            Path.GetFileName(path["[Path unavailable] ".Length..]):"";
        bool exists=named && File.Exists(path);
        MenuAction(menu,"Open file location",exists,()=>ShowInExplorer(path),path);
        MenuAction(menu,"Search online",!string.IsNullOrWhiteSpace(name),
            ()=>Browse("https://www.google.com/search?q="+Uri.EscapeDataString(name)),"Search Google for "+name);
        MenuAction(menu,"Scan with VirusTotal",exists && scan==null,()=>ScanConnection(path),
            "Upload "+path+" to VirusTotal for scanning. Files may be shared.");
    }

    void AppMenuOpened(object sender,RoutedEventArgs e)
    {
        var menu=(ContextMenu)sender;
        menu.Items.Clear();
        if(menu.PlacementTarget is not DataGridRow {Item:AppRow app} row) return;
        row.IsSelected=true;
        // Hold the exact clicked path even while the live view reorders or recycles rows.
        string path=app.Key;
        bool named=Usage.LooksLikeExe(path);
        bool exists=named && File.Exists(path);
        const string unavailable="[Path unavailable] ";
        string name=app.Name.StartsWith(unavailable,StringComparison.Ordinal)?Path.GetFileName(app.Name[unavailable.Length..]):app.Name;
        void Add(string label,bool enabled,Action action,string? tip=null)=>MenuAction(menu,label,enabled,action,tip);
        Add("Open file location",exists,()=>ShowInExplorer(path),path);
        Add("Copy file path",named,()=>Clipboard.SetText(path),path);
        Add("Search online",named || app.Name.StartsWith(unavailable,StringComparison.Ordinal),
            ()=>Browse("https://www.google.com/search?q="+Uri.EscapeDataString(name)),"Search Google for "+name);
        Add("Properties",exists,()=>
        {
            const uint SHOP_FILEPATH=2;
            if(!SHObjectProperties(new WindowInteropHelper(this).Handle,SHOP_FILEPATH,path,null))
                ShowError("Windows could not show properties for "+path);
        });
        menu.Items.Add(new Separator());
        Add("Check VirusTotal report",exists,()=>CheckReport(path),"Look up the SHA-256 hash without uploading the file");
        Add("Submit to VirusTotal…",exists,()=>new VirusTotalDialog(path){Owner=this}.ShowDialog(),
            "Review the file and sharing options before uploading");
        menu.Items.Add(new Separator());
        Add("View app history",true,()=>{focusApp=path;HistoryNav.IsChecked=true;});
        Add("View connections",true,()=>{FlowNav.IsChecked=true;FlowMode.SelectedIndex=0;FlowQuery.Text=path;});
    }
}
