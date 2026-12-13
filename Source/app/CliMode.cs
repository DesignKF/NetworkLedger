using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace NetworkLedger;

static class CliMode
{
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AttachConsole(int dwProcessId);

    static readonly JsonSerializerOptions JsonOpts=new(){WriteIndented=true};

    public static int Run(string[] args)
    {
        if(OperatingSystem.IsWindows()) AttachConsole(-1);
        var rest=args.Where(a=>!string.Equals(a,"--cli",StringComparison.OrdinalIgnoreCase)).ToList();
        bool json=RemoveFlag(rest,"--json");
        string periodName=ReadOption(rest,"--period")??"30d";
        string scopeName=ReadOption(rest,"--scope")??"all";
        string? adapter=ReadOption(rest,"--adapter");
        string host=ReadOption(rest,"--host")??".";
        string pin=ReadOption(rest,"--pin")??"";
        string dataDir=ReadOption(rest,"--data")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NetworkLedger","History");
        int limit=int.TryParse(ReadOption(rest,"--limit"),out int l) && l>0?l:50;

        string cmd=rest.FirstOrDefault()?.ToLowerInvariant()??"help";
        if(cmd is "help" or "-h" or "--help") { PrintHelp(); return 0; }

        try
        {
            if(cmd is "status" or "snapshot" or "connections" or "alerts" or "firewall")
                return RunRemote(cmd,host,pin,json);

            var ledger=new Ledger(dataDir);
            var scope=ParseScope(scopeName);
            var today=DateOnly.FromDateTime(DateTime.Today);
            var (from,to)=ParsePeriod(periodName,today);

            return cmd switch
            {
                "summary" or "usage"=>PrintSummary(ledger,from,to,scope,adapter,limit,json),
                "history"=>PrintHistory(ledger,from,to,scope,adapter,json),
                "rules"=>PrintRules(ledger,dataDir,json),
                "devices"=>PrintDevices(dataDir,json),
                _=>Unknown(cmd)
            };
        }
        catch(Exception ex)
        {
            if(json) Console.WriteLine(JsonSerializer.Serialize(new{error=ex.Message},JsonOpts));
            else Console.Error.WriteLine("Error: "+ex.Message);
            return 1;
        }
    }

    static int RunRemote(string cmd,string host,string pin,bool json)
    {
        if(string.IsNullOrWhiteSpace(pin))
            throw new ArgumentException($"Remote command '{cmd}' requires --pin <sha256-fingerprint> (or run summary/rules/devices/history offline).");
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reply=Management.Call(host,pin,new Request(cmd),cts.Token).GetAwaiter().GetResult();
        if(!string.IsNullOrEmpty(reply.Error)) throw new InvalidOperationException(reply.Error);
        if(json) { Console.WriteLine(JsonSerializer.Serialize(reply,JsonOpts)); return 0; }

        if(cmd=="status" && reply.Status is { } s)
        {
            Console.WriteLine($"Host: {s.Machine}  ·  Recording: {s.Recording}  ·  Firewall: {s.FirewallAvailable}");
            Console.WriteLine($"Live: ↓ {Usage.Rate(s.DownBps)}  ↑ {Usage.Rate(s.UpBps)}  ·  Active apps: {s.ActiveApps}  ·  Rules: {s.ActiveRules}  ·  Alerts: {s.AlertCount}");
            return 0;
        }
        if(cmd=="connections" && reply.Flows!=null)
        {
            foreach(var f in reply.Flows.Take(100))
                Console.WriteLine($"{f.Name,-24} {f.Endpoint,-24} {(f.Host==""?"-":f.Host),-26} ↓{Usage.Size(f.Received),9} ↑{Usage.Size(f.Sent),9}");
            return 0;
        }
        if(cmd=="alerts" && reply.Alerts!=null)
        {
            foreach(var a in reply.Alerts)
                Console.WriteLine($"[{a.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}] {a.Kind,-10} {a.Title} — {a.Detail}");
            return 0;
        }
        if(cmd=="firewall" && reply.FirewallRules!=null)
        {
            foreach(var r in reply.FirewallRules)
                Console.WriteLine($"{(r.Enabled?"ON ":"OFF")} {r.Direction,-4} {r.Action,-6} {r.Name} ({r.Detail})");
            return 0;
        }
        foreach(var app in reply.Apps)
            Console.WriteLine($"{app.Name,-28} ↓{Usage.Size(app.Down),10} ↑{Usage.Size(app.Up),10}  Limit: {Cap.Format(app.Download)}/{Cap.Format(app.Upload)}");
        return 0;
    }

    static int PrintSummary(Ledger ledger,DateOnly from,DateOnly to,Scope scope,string? adapter,int limit,bool json)
    {
        var data=ledger.Read(from,to,adapter);
        var entries=data.Select(p=>new{Path=p.Key,Name=Usage.FileName(p.Key),T=Traffic.From(p.Value,scope)})
            .Where(x=>x.T.Total>0).OrderByDescending(x=>x.T.Total).ToList();
        var sum=entries.Aggregate(default(Traffic),(acc,x)=>acc+x.T);
        if(json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new{
                From=from,To=to,Scope=scope.ToString(),Adapter=adapter??"All",
                TotalBytes=sum.Total,DownloadBytes=sum.Down,UploadBytes=sum.Up,
                Apps=entries.Take(limit).Select(x=>new{x.Name,x.Path,x.T.Down,x.T.Up,x.T.Total})
            },JsonOpts));
            return 0;
        }
        Console.WriteLine($"Summary {from:yyyy-MM-dd}..{to:yyyy-MM-dd} ({scope}{(adapter!=null?", "+adapter:"")})");
        Console.WriteLine($"Total: {Usage.Size(sum.Total)}  (↓ {Usage.Size(sum.Down)}  ↑ {Usage.Size(sum.Up)}) across {entries.Count} apps\n");
        foreach(var e in entries.Take(limit))
            Console.WriteLine($"{e.Name,-30} ↓{Usage.Size(e.T.Down),10}  ↑{Usage.Size(e.T.Up),10}  Total:{Usage.Size(e.T.Total),10}");
        return 0;
    }

    static int PrintHistory(Ledger ledger,DateOnly from,DateOnly to,Scope scope,string? adapter,bool json)
    {
        var days=Statistics.Trend(ledger.Days(from,to,null,adapter),scope,false);
        if(json)
        {
            Console.WriteLine(JsonSerializer.Serialize(days.Select(p=>new{Date=p.Key,p.Value.Down,p.Value.Up,p.Value.Total}),JsonOpts));
            return 0;
        }
        foreach(var (day,val) in days)
            Console.WriteLine($"{day:yyyy-MM-dd}  ↓{Usage.Size(val.Down),10}  ↑{Usage.Size(val.Up),10}  Total:{Usage.Size(val.Total),10}");
        return 0;
    }

    static int PrintRules(Ledger ledger,string dataDir,bool json)
    {
        using var bw=new Bandwidth(dataDir,ledger);
        var fw=OperatingSystem.IsWindows()?new Firewall():null;
        var blocks=fw!=null?fw.Read():new();
        var endpoints=fw!=null?fw.ReadEndpointRules():[];
        if(json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new{
                TrafficRules=bw.Limits.Select(c=>new{c.RuleKey,c.Name,c.Path,c.Enabled,c.Download,c.Upload,c.BlockDownload,c.BlockUpload,c.Conditions}),
                ProgramBlocks=blocks.Select(p=>new{Path=p.Key,Mask=p.Value}),
                EndpointBlocks=endpoints
            },JsonOpts));
            return 0;
        }
        Console.WriteLine($"Traffic shaping rules ({bw.Limits.Count}):");
        foreach(var c in bw.Limits)
            Console.WriteLine($"  {(c.Enabled?"[ON] ":"[OFF]")} {c.Name,-24} ↓{c.Describe(false)} ↑{c.Describe(true)}  {c.Conditions}");
        Console.WriteLine($"\nManaged program blocks ({blocks.Count}):");
        foreach(var (p,m) in blocks) Console.WriteLine($"  mask={m}  {p}");
        Console.WriteLine($"\nEndpoint blocks ({endpoints.Count}):");
        foreach(var e in endpoints) Console.WriteLine($"  {e.DirectionText,-8} {e.Protocol,-4} {e.TargetSummary}  [{e.ProfileText}]  {e.Note}");
        return 0;
    }

    static int PrintDevices(string dataDir,bool json)
    {
        var folder=Path.GetFullPath(Path.Combine(dataDir,"..","Networks"));
        var files=Directory.Exists(folder)?Directory.GetFiles(folder,"*.json"):[];
        var books=new List<object>();
        foreach(var file in files)
        {
            try
            {
                var doc=DeviceBook.Load(file);
                if(doc.Clients.Count==0 && doc.Title=="") continue;
                if(json) books.Add(new{doc.Key,doc.Title,Clients=doc.Clients.Select(c=>new{c.Mac,c.Ip,c.Display,c.Vendor,c.Evidence,c.Trusted})});
                else
                {
                    Console.WriteLine($"Network: {doc.Title} ({doc.Clients.Count} saved devices)");
                    foreach(var c in doc.Clients)
                        Console.WriteLine($"  {(c.Trusted?"*":" ")} {c.Display,-26} {c.Ip,-16} {c.Mac,-18} {c.Vendor}");
                }
            }
            catch(Exception ex){if(!json) Console.Error.WriteLine($"Skipping {Path.GetFileName(file)}: {ex.Message}");}
        }
        if(json) Console.WriteLine(JsonSerializer.Serialize(books,JsonOpts));
        return 0;
    }

    static bool RemoveFlag(List<string> args,string flag)
    {
        int i=args.FindIndex(a=>string.Equals(a,flag,StringComparison.OrdinalIgnoreCase));
        if(i<0) return false;
        args.RemoveAt(i);return true;
    }

    static string? ReadOption(List<string> args,string name)
    {
        int i=args.FindIndex(a=>string.Equals(a,name,StringComparison.OrdinalIgnoreCase));
        if(i<0 || i+1>=args.Count) return null;
        string val=args[i+1];
        args.RemoveRange(i,2);
        return val;
    }

    static Scope ParseScope(string v)=>v.ToLowerInvariant() switch
    {
        "external" or "internet"=>Scope.External,
        "local" or "lan"=>Scope.Local,
        _=>Scope.All
    };

    static (DateOnly From,DateOnly To) ParsePeriod(string v,DateOnly today)=>v.ToLowerInvariant() switch
    {
        "today" or "1d"=>(today,today),
        "7d" or "week"=>Statistics.Dates(Period.Week,today),
        "month"=>Statistics.Dates(Period.Month,today),
        "all"=>Statistics.Dates(Period.All,today),
        _=>Statistics.Dates(Period.Thirty,today)
    };

    static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"Unknown command '{cmd}'. Run --cli help for usage.");
        return 1;
    }

    static void PrintHelp()
    {
        Console.WriteLine("""
Network Ledger CLI mode (--cli)
  Offline commands:
    NetworkLedger.exe --cli summary [--period today|7d|month|30d|all] [--scope all|external|local] [--adapter name] [--json]
    NetworkLedger.exe --cli history [--period 30d|month|all] [--scope all|external|local] [--adapter name] [--json]
    NetworkLedger.exe --cli rules [--json]
    NetworkLedger.exe --cli devices [--json]
  Live remote named-pipe commands:
    NetworkLedger.exe --cli status|snapshot|connections|alerts|firewall [--host .] --pin <sha256> [--json]
""");
    }
}
