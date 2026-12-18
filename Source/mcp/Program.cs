using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NetworkLedger;

var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NetworkLedger");
if (!Path.IsPathFullyQualified(root)) return 1;
var grant = Path.Combine(root,"mcp.enabled");
byte[]? Consent()
{
    try { return new FileInfo(grant).Length == 32 ? File.ReadAllBytes(grant) : null; }
    catch { return null; }
}
if (args.Length != 0 || Consent() is not { Length:32 } key) return 1;
bool Allowed() => Consent() is {} current && current.SequenceEqual(key);
Tool Report(string name,string description) => new()
{
    Name=name, Description=description,
    InputSchema=JsonSerializer.SerializeToElement(new { type="object",properties=new {},additionalProperties=false }),
    Annotations=new(){ReadOnlyHint=true, OpenWorldHint=false, DestructiveHint=false}
};
Tool[] reports=[
    Report("usage","Top apps yesterday and unusual volume against seven prior days. Bytes, local calendar."),
    Report("devices","Recorded device events and gaps over eight local dates through today. No live status."),
    Report("limits","Explain saved app, machine and user bandwidth constraints. No live state."),
    Report("access","Explain saved access precedence by scope and network at local time. No proof of enforcement.")
];
var options=new McpServerOptions
{
    ServerInfo=new(){Name="NetworkLedger",Version="1.0.0"},
    Handlers=new()
    {
        ListToolsHandler=(_,_)=>ValueTask.FromResult(new ListToolsResult { Tools=Allowed()?reports:[] }),
        CallToolHandler=(request,_)=>ValueTask.FromResult(Call(request.Params))
    }
};
await using var server=McpServer.Create(new StdioServerTransport(options),options);
await server.RunAsync();
return 0;

CallToolResult Call(CallToolRequestParams? p)
{
    CallToolResult Reply(string text,bool error=true)=>new(){IsError=error,Content=[new TextContentBlock{Text=text}]};
    if(!Allowed()) return Reply("Access revoked.");
    try
    {
        // Serialize admissions across clients. A busy or unavailable log fails closed.
        var path=Path.Combine(root,"mcp.activity");
        if(File.Exists(path) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            return Reply("Activity log unavailable.");
        using var gate=new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        using var log=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read|FileShare.Delete);
        if(log.Length>65536) return Reply("Activity log unavailable.");
        using var reader=new StreamReader(log,leaveOpen:true);
        var lines=reader.ReadToEnd().Split('\n',StringSplitOptions.RemoveEmptyEntries);
        log.Dispose();
        var now=DateTimeOffset.Now;
        if(lines.Count(x=>DateTimeOffset.TryParse(x.Split(' ')[0],out var t) && t>now.AddMinutes(-1))>=12)
            return Reply("Rate limit reached. Retry in a minute.");
        var tool=reports.FirstOrDefault(x=>x.Name==p?.Name && p.Arguments?.Count is null or 0);
        string result;
        bool failed=false;
        try
        {
            var data=new Reports(root,key,now);
            object report=tool?.Name switch
            {
                "usage"=>data.Usage(), "devices"=>data.Devices(), "access"=>data.Access(), "limits"=>data.Limits(),
                _=>throw new InvalidDataException()
            };
            result=JsonSerializer.Serialize(new {asOf=now,timeZone=TimeZoneInfo.Local.Id,report});
            if(result.Length>32000) throw new InvalidDataException();
        }
        catch { failed=true; result="Invalid request or unavailable, invalid or oversized records."; }
        string entry=$"{now.UtcDateTime:O} {tool?.Name??"invalid"} {(failed?"failed":"read")}";
        // Replace the directory entry instead of modifying a possibly linked file.
        string temp=path+"."+Guid.NewGuid().ToString("N");
        using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            output.Write(Encoding.UTF8.GetBytes(string.Join("\n",lines.TakeLast(199).Append(entry))+"\n"));
        File.Move(temp,path,true);
        return Allowed()?Reply(result,failed):Reply("Access revoked.");
    }
    catch { return Reply("Busy or unavailable."); }
}
