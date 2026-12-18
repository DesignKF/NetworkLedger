using System.Text.Json;
using System.Globalization;
using System.Security.Cryptography;
using System.Windows;

namespace NetworkLedger;

partial class Dashboard
{
    string McpFile(string name)=>Path.GetFullPath(Path.Combine(ledger.DirectoryPath,"..",name));

    void OpenAiPage(object sender,RoutedEventArgs e)=>AiNav.IsChecked=true;

    internal static string ClientConfig(int client,string command)
    {
        string[] args=[];
        var options=new JsonSerializerOptions{WriteIndented=true};
        return client switch
        {
            0=>JsonSerializer.Serialize(new {mcpServers=new {NetworkLedger=new {command,args}}},options),
            1=>JsonSerializer.Serialize(new {servers=new {NetworkLedger=new {type="stdio",command,args}}},options),
            _=>command
        };
    }

    void UpdateMcpConfig()
    {
        int client=McpClient.SelectedIndex;
        string path=Path.Combine(AppContext.BaseDirectory,"MCP","NetworkLedger.Mcp.exe");
        McpCommand.Text=ClientConfig(client,path);
        CopyConfig.Content=client==2?"Copy command path":"Copy configuration";
        CopyStatus.Text="";
        ClientDirections.Text=client switch
        {
            0=>"In Claude Desktop, open Settings → Developer → Edit Config. Use this JSON in claude_desktop_config.json. If mcpServers exists, add only the NetworkLedger entry and keep other servers.",
            1=>"In VS Code, run MCP: Open User Configuration from the Command Palette. Use this JSON in mcp.json. If servers exists, add only the NetworkLedger entry and keep other servers.",
            _=>"Add a local stdio server named NetworkLedger in your client’s MCP settings. Paste this exact path into Command without extra quotes. Leave Arguments empty."
        };
    }

    void CopyMcpConfig(object sender,RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(McpCommand.Text);
            CopyStatus.Text="Copied";
        }
        catch(System.Runtime.InteropServices.ExternalException)
        {
            CopyStatus.Text="Select the text and press Ctrl+C.";
        }
    }

    void RefreshMcp()
    {
        var file=new FileInfo(McpFile("mcp.enabled"));
        McpConsent.IsChecked=file.Exists && file.Length==32;
        AliasLookup.Visibility=ShowIf(McpConsent.IsChecked==true);
        ClientSetup.Visibility=AliasLookup.Visibility;
        AppAlias.Clear();
        AliasResult.Text="";
        GrantState.Text=McpConsent.IsChecked==true?"Enabled":"Off";
        SetupHint.Visibility=ShowIf(McpConsent.IsChecked!=true);
        UpdateMcpConfig();
        RefreshActivity();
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

    void ShowMcpLog(object sender,RoutedEventArgs e)=>RefreshActivity();

    void RefreshActivity()
    {
        LastRead.Text="No successful report read recorded.";
        McpActivity.Text="";
        try
        {
            var file=new FileInfo(McpFile("mcp.activity"));
            if(!file.Exists)return;
            if(file.Length>65536 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException();
            var recent=new List<string>();
            bool found=false;
            foreach(string line in File.ReadAllLines(file.FullName).Reverse())
            {
                var parts=line.Split(' ');
                if(parts.Length!=3 || parts[1] is not ("usage" or "limits" or "devices" or "access" or "invalid") ||
                    parts[2] is not ("read" or "failed") ||
                    !DateTime.TryParseExact(parts[0],"O",CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out var time) ||
                    time.Kind!=DateTimeKind.Utc)continue;
                if(!found && parts[2]=="read" && parts[1]!="invalid")
                {
                    LastRead.Text=$"Last report read · {parts[1]} · {time:yyyy-MM-dd HH:mm:ss} UTC";
                    found=true;
                }
                if(recent.Count<10)recent.Add($"{time:yyyy-MM-dd HH:mm:ss}   {parts[1]}   {parts[2]}");
                if(found && recent.Count==10)break;
            }
            McpActivity.Text=string.Join(Environment.NewLine,recent);
        }
        catch(IOException){ LastRead.Text="Activity unavailable. Try again."; }
        catch(UnauthorizedAccessException){ LastRead.Text="Activity unavailable. Check file access."; }
    }
}
