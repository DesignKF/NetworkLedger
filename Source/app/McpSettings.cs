using System.Security.Cryptography;
using System.Windows;

namespace NetworkLedger;

partial class Dashboard
{
    string McpFile(string name)=>Path.GetFullPath(Path.Combine(ledger.DirectoryPath,"..",name));

    void RefreshMcp()
    {
        var file=new FileInfo(McpFile("mcp.enabled"));
        McpConsent.IsChecked=file.Exists && file.Length==32;
        AliasLookup.Visibility=ShowIf(McpConsent.IsChecked==true);
        ClientSetup.Visibility=AliasLookup.Visibility;
        AppAlias.Clear();
        AliasResult.Text="";
        McpCommand.Text=Path.Combine(AppContext.BaseDirectory,"MCP","NetworkLedger.Mcp.exe");
    }

    void ChangeMcp(object sender,RoutedEventArgs e)
    {
        try
        {
            var path=McpFile("mcp.enabled");
            if(McpConsent.IsChecked==true)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                file.Write(RandomNumberGenerator.GetBytes(32));
            }
            else File.Delete(path);
        }
        catch { MessageBox.Show(this,"Could not change access. Check the displayed state and disconnect the client if needed.","Network Ledger"); }
        RefreshMcp();
    }

    void IdentifyMcpApp(object sender,RoutedEventArgs e)
    {
        try
        {
            var key=File.ReadAllBytes(McpFile("mcp.enabled"));
            if(key.Length!=32) throw new InvalidDataException();
            var yesterday=DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
            var paths=ledger.Read(yesterday,yesterday).Keys.Concat(access.Select(r=>r.Path))
                .Concat(bandwidth.Limits.Where(c=>!c.Group).Select(c=>c.Path));
            var match=paths.FirstOrDefault(path=>string.Equals(ReportAlias.For(key,"app",path),
                AppAlias.Text.Trim(),StringComparison.OrdinalIgnoreCase));
            AliasResult.Text=match??"No matching app in yesterday’s records or current rules.";
        }
        catch { AliasResult.Text="Local lookup unavailable."; }
    }

    void ShowMcpLog(object sender,RoutedEventArgs e)
    {
        try
        {
            var file=new FileInfo(McpFile("mcp.activity"));
            McpActivity.Text=file.Exists && file.Length<=65536
                ?string.Join(Environment.NewLine,File.ReadLines(file.FullName).TakeLast(10).Reverse())
                :"No recent activity available.";
        }
        catch { McpActivity.Text="Activity unavailable. Try again."; }
    }
}
