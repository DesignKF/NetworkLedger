using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace NetworkLedger;

sealed record EndpointRule(string Id,string RemoteAddress,string RemotePort,string Protocol,int Direction,int Profiles,string Note="")
{
    public RuleTimes Times {get;init;}
    public string DirectionText=>Direction switch { 1=>"Inbound", 2=>"Outbound", _=>"In & Out" };
    public string ProfileText=>Profiles switch { 7=>"All", 4=>"Public", 3=>"Domain & Private", 2=>"Private", 1=>"Domain", _=>$"Mask {Profiles}" };
    public string TargetSummary=>string.IsNullOrWhiteSpace(RemotePort)
        ? $"{RemoteAddress} ({Protocol})"
        : $"{RemoteAddress}:{RemotePort} ({Protocol})";
}

sealed record SystemFirewallRule(string Name,string Group,string Application,string Direction,string Action,string Profiles,bool Enabled);

sealed class FirewallBlocks : Dictionary<string,int>
{
    public FirewallBlocks():base(StringComparer.OrdinalIgnoreCase){}
    public readonly Dictionary<string,RuleTimes> Times=new(StringComparer.OrdinalIgnoreCase);
}

sealed class Firewall
{
    public const string Group = "Network Ledger (managed)";
    public const string EndpointGroup = "Network Ledger (endpoints)";
    readonly dynamic policy;
    readonly Func<object> createRule;
    public Firewall():this(Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2",true)!)!,
        ()=>Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule",true)!)!){}
    internal Firewall(object policy,Func<object> createRule)
    {
        this.policy=policy;
        this.createRule=createRule;
    }
    public FirewallBlocks Read()
    {
        var result = new FirewallBlocks();
        foreach (dynamic rule in policy.Rules)
        {
            if ((string?)rule.Grouping != Group || !(bool)rule.Enabled || (int)rule.Action != 0) continue;
            string? path = rule.ApplicationName;
            if (string.IsNullOrWhiteSpace(path)) continue;
            int direction = (int)rule.Direction;
            if (direction is not (1 or 2) || (string)rule.Name != Usage.RuleName(path,direction==2)) continue;
            result[path] = result.GetValueOrDefault(path) | direction;
            var times=RuleTimes.Parse((string?)rule.Description,out _);
            if(!result.Times.TryGetValue(path,out var prior) || prior.Modified==null || times.Modified>prior.Modified)
                result.Times[path]=times;
        }
        return result;
    }
    public Dictionary<string,(int Directions,int Profiles)> ReadProfiles()
    {
        var result = new Dictionary<string,(int Directions,int Profiles)>(StringComparer.OrdinalIgnoreCase);
        foreach (dynamic rule in policy.Rules)
        {
            if ((string?)rule.Grouping != Group || !(bool)rule.Enabled || (int)rule.Action != 0) continue;
            string? path = rule.ApplicationName;
            if (string.IsNullOrWhiteSpace(path)) continue;
            int direction = (int)rule.Direction;
            if (direction is not (1 or 2) || (string)rule.Name != Usage.RuleName(path,direction==2)) continue;
            int prof = (int)rule.Profiles;
            var prev = result.GetValueOrDefault(path);
            result[path] = (prev.Directions | direction, prev.Profiles | prof);
        }
        return result;
    }
    public bool SomeActiveProfileDisabled()
    {
        int active = policy.CurrentProfileTypes;
        foreach (int profile in new[]{1,2,4})
            if ((active & profile)!=0 && !(bool)policy.FirewallEnabled[profile]) return true;
        return false;
    }
    public static bool IsProtected(string path)
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\')+"\\";
        return path.StartsWith(win,StringComparison.OrdinalIgnoreCase)
            || string.Equals(path,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase);
    }

    public void Block(string path) => Block(path,3,7);

    public void Block(string path,int directionMask,int profileMask)
    {
        path=Path.GetFullPath(path);
        if (!Usage.LooksLikeExe(path) || !File.Exists(path) || IsProtected(path))
            throw new InvalidOperationException("Choose an existing, non-system desktop executable.");
        if (directionMask is < 1 or > 3 || profileMask is < 1 or > 7)
            throw new ArgumentException("Invalid firewall direction or profile selection.");
        string RuleName(bool outbound)=>Usage.RuleName(path,outbound);
        var times=BlockTimes(RuleName,Group,directionMask,profileMask,null);
        var added = new List<string>();
        try
        {
            foreach(bool outbound in new[]{true,false})
            {
                int dirBit = outbound ? 2 : 1;
                string name=Usage.RuleName(path,outbound);
                dynamic? old=Find(name);
                if((directionMask & dirBit)==0)
                {
                    if(old is not null) { CheckOwner(old,path); policy.Rules.Remove(name); }
                    continue;
                }
                if(old is not null)
                {
                    CheckOwner(old,path);
                    if (!(bool)old.Enabled || (int)old.Action!=0 || (int)old.Direction!=(outbound?2:1))
                        throw new InvalidOperationException("An existing rule was edited. Unblock this app before blocking it again.");
                    if ((int)old.Profiles != profileMask) old.Profiles = profileMask;
                    var saved=RuleTimes.Parse((string?)old.Description,out var note);
                    if(saved!=times) old.Description=times.Attach(note);
                    continue;
                }
                dynamic rule = createRule();
                rule.Name=name;
                rule.Description=times.Attach("Network Ledger block for "+path);
                rule.Grouping=Group;
                rule.ApplicationName=path;
                rule.Protocol=256; // all protocols
                rule.Direction=outbound?2:1;
                rule.Profiles=profileMask;
                rule.Action=0;
                rule.Enabled=true;
                policy.Rules.Add(rule);
                added.Add(name);
            }
        }
        catch(Exception error)
        {
            foreach(string name in added)
            {
                try { policy.Rules.Remove(name); }
                catch (Exception rollback) { throw new AggregateException("Could not undo a partial block. Use Unblock or Windows Defender Firewall to remove the managed rule.",error,rollback); }
            }
            throw;
        }
    }
    RuleTimes BlockTimes(Func<bool,string> name,string group,int directions,int profiles,string? note)
    {
        // Both directions form one logical block. Read before removing either direction.
        int existing=0;
        bool changed=false;
        RuleTimes previous=default;
        foreach(bool outbound in new[]{true,false})
        {
            dynamic? rule=Find(name(outbound));
            if(rule is null || (string?)rule.Grouping!=group) continue;
            existing|=outbound?2:1;
            var saved=RuleTimes.Parse((string?)rule.Description,out var text);
            if(previous.Modified==null || saved.Modified>previous.Modified) previous=saved;
            changed|=(int)rule.Profiles!=profiles || note!=null && note!=text;
        }
        var now=DateTimeOffset.UtcNow;
        return existing==0?RuleTimes.New(now):changed || directions!=existing?previous.Edited(now):previous;
    }
    public void Unblock(string path)
    {
        foreach(bool outbound in new[]{true,false})
        {
            string name=Usage.RuleName(path,outbound);
            dynamic? rule=Find(name);
            if(rule is null) continue;
            CheckOwner(rule,path);
            policy.Rules.Remove(name);
        }
    }

    public static string EndpointId(string addr,string port,string proto)
    {
        string raw=$"{addr.Trim().ToUpperInvariant()}|{port.Trim()}|{proto.Trim().ToUpperInvariant()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16];
    }

    public static bool ValidEndpointAddress(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var parts = raw.Trim().Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0],out var ip)) return false;
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        if (parts.Length == 2)
        {
            int max = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
            if (!int.TryParse(parts[1],out int bits) || bits < 8 || bits > max) return false;
        }
        return true;
    }

    public List<EndpointRule> ReadEndpointRules()
    {
        var byId = new Dictionary<string,(string Addr,string Port,string Proto,int Dir,int Prof,string Note,RuleTimes Times)>(StringComparer.OrdinalIgnoreCase);
        foreach (dynamic rule in policy.Rules)
        {
            if ((string?)rule.Grouping != EndpointGroup || !(bool)rule.Enabled || (int)rule.Action != 0) continue;
            string name = (string?)rule.Name ?? "";
            if (!name.StartsWith("NetworkLedger.Endpoint.",StringComparison.Ordinal)) continue;
            var rest = name["NetworkLedger.Endpoint.".Length..];
            int dot = rest.LastIndexOf('.');
            if (dot <= 0) continue;
            string id = rest[..dot], suffix = rest[(dot+1)..];
            int dir = suffix == "Out" ? 2 : suffix == "In" ? 1 : 0;
            if (dir == 0) continue;
            string addr = ((string?)rule.RemoteAddresses ?? "").Split('/')[0] is {Length:>0} ? ((string?)rule.RemoteAddresses ?? "*") : "*";
            string port = (string?)rule.RemotePorts ?? "";
            if (port == "*") port = "";
            string proto = (int)rule.Protocol switch { 6 => "TCP", 17 => "UDP", _ => "Any" };
            int prof = (int)rule.Profiles;
            var times=RuleTimes.Parse((string?)rule.Description,out var note);
            var cur = byId.GetValueOrDefault(id);
            byId[id] = (addr,port,proto,cur.Dir | dir,cur.Prof | prof,note,times);
        }
        return byId.Select(p=>new EndpointRule(p.Key,p.Value.Addr,p.Value.Port,p.Value.Proto,p.Value.Dir,p.Value.Prof,p.Value.Note){Times=p.Value.Times})
            .OrderBy(r=>r.RemoteAddress,StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void BlockEndpoint(EndpointRule spec)
    {
        var addr = spec.RemoteAddress.Trim();
        if (!ValidEndpointAddress(addr))
            throw new ArgumentException("Enter a valid non-loopback IPv4/IPv6 address or CIDR (prefix >= 8).");
        var port = spec.RemotePort.Trim();
        if (port != "" && (!int.TryParse(port,out int pNum) || pNum is < 1 or > 65535))
            throw new ArgumentException("Remote port must be blank or 1–65535.");
        if (spec.Direction is < 1 or > 3 || spec.Profiles is < 1 or > 7)
            throw new ArgumentException("Invalid direction or profile selection.");
        string proto = spec.Protocol is "TCP" or "UDP" ? spec.Protocol : "Any";
        if (port != "" && proto == "Any") proto = "TCP";
        string id = string.IsNullOrEmpty(spec.Id) ? EndpointId(addr,port,proto) : spec.Id;
        string RuleName(bool outbound)=>$"NetworkLedger.Endpoint.{id}.{(outbound?"Out":"In")}";
        var note=string.IsNullOrWhiteSpace(spec.Note)?"Network Ledger endpoint block for "+addr:spec.Note;
        var times=BlockTimes(RuleName,EndpointGroup,spec.Direction,spec.Profiles,note);
        int protoNum = proto switch { "TCP" => 6, "UDP" => 17, _ => 256 };

        foreach (bool outbound in new[]{true,false})
        {
            int bit = outbound ? 2 : 1;
            string name = $"NetworkLedger.Endpoint.{id}.{(outbound?"Out":"In")}";
            dynamic? old = Find(name);
            if ((spec.Direction & bit) == 0)
            {
                if (old is not null && (string?)old.Grouping == EndpointGroup) policy.Rules.Remove(name);
                continue;
            }
            if (old is not null)
            {
                if ((string?)old.Grouping != EndpointGroup)
                    throw new InvalidOperationException("Refusing to modify an endpoint rule not owned by Network Ledger.");
                policy.Rules.Remove(name);
            }
            dynamic rule = createRule();
            rule.Name = name;
            rule.Description = times==default?note:times.Attach(note);
            rule.Grouping = EndpointGroup;
            rule.RemoteAddresses = addr;
            rule.Protocol = protoNum;
            if (port != "" && protoNum is 6 or 17) rule.RemotePorts = port;
            rule.Direction = outbound ? 2 : 1;
            rule.Profiles = spec.Profiles;
            rule.Action = 0;
            rule.Enabled = true;
            policy.Rules.Add(rule);
        }
    }

    public void UnblockEndpoint(string id)
    {
        foreach (string suffix in new[]{".Out",".In"})
        {
            string name = "NetworkLedger.Endpoint." + id + suffix;
            dynamic? rule = Find(name);
            if (rule is null) continue;
            if ((string?)rule.Grouping != EndpointGroup)
                throw new InvalidOperationException("Refusing to remove a rule not owned by Network Ledger.");
            policy.Rules.Remove(name);
        }
    }

    public List<SystemFirewallRule> ReadAllSystemRules(int limit = 5000)
    {
        var items = new List<SystemFirewallRule>();
        foreach (dynamic rule in policy.Rules)
        {
            if (items.Count >= limit) break;
            string dir = (int)rule.Direction switch { 1 => "Inbound", 2 => "Outbound", var d => d.ToString() };
            string act = (int)rule.Action switch { 0 => "Block", 1 => "Allow", var a => a.ToString() };
            int profMask = (int)rule.Profiles;
            string prof = profMask == 7 ? "All" : string.Join(", ",new[]{
                (profMask&1)!=0?"Domain":"", (profMask&2)!=0?"Private":"", (profMask&4)!=0?"Public":""}.Where(s=>s!=""));
            items.Add(new((string?)rule.Name ?? "",(string?)rule.Grouping ?? "",(string?)rule.ApplicationName ?? "",
                dir,act,prof,(bool)rule.Enabled));
        }
        return items;
    }

    dynamic? Find(string name)
    {
        // Enumerate rather than assuming every COM failure means “rule not found”.
        foreach(dynamic rule in policy.Rules) if(string.Equals((string)rule.Name,name,StringComparison.Ordinal)) return rule;
        return null;
    }
    static void CheckOwner(dynamic rule,string path)
    {
        if((string?)rule.Grouping!=Group || !string.Equals((string?)rule.ApplicationName,path,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to modify a firewall rule not owned by Network Ledger.");
    }
}
static class Startup
{
    public static string Name => "Network Ledger ("+WindowsIdentity.GetCurrent().User!.Value+")";
    public static string InstalledDirectory
    {
        get
        {
            try
            {
                if(Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\Software\DesignKF\NetworkLedger","InstallLocation",null) is string loc && !string.IsNullOrWhiteSpace(loc))
                    return Path.GetFullPath(loc);
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Network Ledger");
        }
    }
    public static bool IsTrustedLocation()
    {
        var current=Environment.ProcessPath;
        if(string.IsNullOrWhiteSpace(current)) return false;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(current))!),
            Path.TrimEndingDirectorySeparator(InstalledDirectory),
            StringComparison.OrdinalIgnoreCase);
    }
    static dynamic Folder()
    {
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        service.Connect();
        return service.GetFolder("\\");
    }
    public static bool Present()
    {
        foreach(dynamic job in Folder().GetTasks(0)) if ((string)job.Name==Name) return true;
        return false;
    }
    public static void DeleteAllForApp()
    {
        try
        {
            dynamic folder=Folder();
            var names=new List<string>();
            foreach(dynamic job in folder.GetTasks(0))
            {
                string n=(string)job.Name;
                if(n.StartsWith("Network Ledger (",StringComparison.OrdinalIgnoreCase) || n=="Network Ledger Launch")
                    names.Add(n);
            }
            foreach(var n in names) folder.DeleteTask(n,0);
        }
        catch { }
    }
    public static void Change(bool enabled,string? explicitExePath=null)
    {
        dynamic folder=Folder();
        if (!enabled) { if(Present()) folder.DeleteTask(Name,0); return; }
        var targetExe=explicitExePath??Environment.ProcessPath;
        if(string.IsNullOrWhiteSpace(targetExe)) throw new InvalidOperationException("Application path unavailable.");
        targetExe=Path.GetFullPath(targetExe);
        using var identity=WindowsIdentity.GetCurrent();
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        service.Connect();
        dynamic task=service.NewTask(0);
        task.RegistrationInfo.Description="Start Network Ledger automatically at sign-in in system tray.";
        task.Principal.UserId=identity.Name;
        task.Principal.LogonType=3;
        task.Principal.RunLevel=1;
        task.Settings.Enabled=true;
        task.Settings.ExecutionTimeLimit="PT0S";
        task.Settings.MultipleInstances=2;
        task.Settings.StartWhenAvailable=true;
        task.Settings.DisallowStartIfOnBatteries=false;
        task.Settings.StopIfGoingOnBatteries=false;
        dynamic trigger=task.Triggers.Create(9);
        trigger.UserId=identity.Name;
        dynamic action=task.Actions.Create(0);
        action.Path=targetExe;
        action.Arguments="--tray";
        action.WorkingDirectory=Path.GetDirectoryName(targetExe)!;
        folder.RegisterTaskDefinition(Name,task,6,identity.Name,null,3,null);
    }
}
