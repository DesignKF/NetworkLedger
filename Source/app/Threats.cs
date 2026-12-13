using System.Net;
using System.Net.Http;

namespace NetworkLedger;

sealed class Indicators
{
    readonly HashSet<string> ips=new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> domains=new(StringComparer.OrdinalIgnoreCase);
    public int Count=>ips.Count+domains.Count;
    public Indicators(IEnumerable<string> lines)
    {
        foreach(var raw in lines)
        {
            var line=raw.Split('#')[0].Trim().TrimEnd('.');
            if(line.Length is <3 or >253) continue;
            if(IPAddress.TryParse(line,out var address)) ips.Add(address.ToString());
            else if(line.Contains('.') && line.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '.')) domains.Add(line);
        }
    }
    public string? Match(string ip,IEnumerable<string> names)
    {
        if(ips.Contains(ip)) return "Listed IP address";
        foreach(var host in names)
        {
            string suffix=host.TrimEnd('.');
            while(suffix.Contains('.'))
            {
                if(domains.Contains(suffix)) return "Possible listed host via DNS cache · "+host;
                suffix=suffix[(suffix.IndexOf('.')+1)..];
            }
        }
        return null;
    }
    public static async Task<Indicators> Update(string file,CancellationToken token,IEnumerable<string>? customFeedUrls=null,IEnumerable<string>? customLines=null)
    {
        using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
            {Timeout=TimeSpan.FromSeconds(30),MaxResponseContentBufferSize=12*1024*1024};
        const string root="https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/";
        var hosts=await http.GetStringAsync(root+"wildcard/tif.mini-onlydomains.txt",token);
        var addresses=await http.GetStringAsync(root+"ips/tif.txt",token);
        var extra=new List<string>();
        if(customFeedUrls!=null)
        {
            foreach(var rawUrl in customFeedUrls)
            {
                var url=rawUrl?.Trim()??"";
                if(!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps) continue;
                try
                {
                    var body=await http.GetStringAsync(uri,token);
                    if(!string.IsNullOrWhiteSpace(body)) extra.Add(body);
                }
                catch(OperationCanceledException){throw;}
                catch(Exception){}
            }
        }
        if(customLines!=null)
            foreach(var line in customLines)
                if(!string.IsNullOrWhiteSpace(line)) extra.Add(line.Trim());
        var all=hosts+"\n"+addresses+(extra.Count>0?"\n"+string.Join('\n',extra):"");
        var rawLines=all.Split('\n');
        var list=new Indicators(rawLines.Take(500000));
        if(list.domains.Count<1000 || list.ips.Count<100 || !hosts.Contains("HaGeZi")) throw new InvalidDataException("Unexpected threat feed. Previous list retained.");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file+".tmp",all,token);
        File.Move(file+".tmp",file,true);
        return list;
    }
}

sealed class Threats
{
    static readonly int[] DefaultWatchPorts=[3389];
    public Indicators List {get;set;}=new([]);
    readonly Dictionary<string,DateTimeOffset> cooldown=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,(double Average,int Samples,DateTimeOffset Last)> rates=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(Guid,string),string> gateways=new();
    bool Due(string id,DateTimeOffset now)
    {
        if(cooldown.TryGetValue(id,out var last) && now-last<TimeSpan.FromMinutes(15)) return false;
        if(cooldown.Count>=10000)
            foreach(var key in cooldown.Where(p=>now-p.Value>=TimeSpan.FromMinutes(15)).Select(p=>p.Key).ToArray()) cooldown.Remove(key);
        if(cooldown.Count>=10000) return false;
        cooldown[id]=now;return true;
    }
    public IEnumerable<Alert> CheckFlows(IEnumerable<Flow> flows,Dictionary<string,List<string>> dns,DateTimeOffset now,AlertAllowlist? allowlist=null)
    {
        Indicators? custom=allowlist is {CustomIndicators.Count:>0}?new Indicators(allowlist.CustomIndicators):null;
        foreach(var f in flows)
        {
            if(allowlist?.IsAppMuted(f.Key.App)==true) continue;
            string ip=f.Key.Ip;
            var names=dns.GetValueOrDefault(ip)??[];
            string primaryHost=names.FirstOrDefault()??"";
            if(allowlist?.IsEndpointAllowed(ip,names)==true) continue;

            if(allowlist==null || allowlist.WatchPorts.Contains(3389))
            {
                if((f.Key.Port==3389 || f.Key.LocalPort==3389) && Due("rdp:"+ip,now))
                    yield return new(now,AlertKind.Review,"Possible Remote Desktop · "+f.Name,
                        $"{(f.Outgoing?"Outbound":"Inbound")} {f.Protocol[..3]} on port 3389 · {ip}. A port match does not confirm a login.",
                        f.Key.App,ip,"",primaryHost);
            }
            if(allowlist!=null)
            {
                int watchedPort=allowlist.WatchPorts.Contains(f.Key.Port)?f.Key.Port:allowlist.WatchPorts.Contains(f.Key.LocalPort)?f.Key.LocalPort:0;
                if(watchedPort!=0 && watchedPort!=3389 && Due($"port:{watchedPort}:{ip}",now))
                    yield return new(now,AlertKind.Review,$"Watched port {watchedPort} · "+f.Name,
                        $"{(f.Outgoing?"Outbound":"Inbound")} {f.Protocol[..3]} on port {watchedPort} · {ip}. A port match does not confirm misuse.",
                        f.Key.App,ip,"",primaryHost);
            }

            var reason=List.Match(ip,names)??custom?.Match(ip,names);
            if(reason!=null && Due("bad:"+ip,now))
                yield return new(now,AlertKind.Review,"Threat list match · "+f.Name,reason+" · "+ip+". Check before blocking.",
                    f.Key.App,ip,"",primaryHost);
        }
    }
    public IEnumerable<Alert> Spikes(Dictionary<string,Counters> bytes,double seconds,DateTimeOffset now)
    {
        foreach(var (path,count) in bytes)
        {
            double speed=(count.ExternalUp+count.ExternalDown)/Math.Max(.25,seconds);
            var (mean,samples,last)=rates.GetValueOrDefault(path);
            if(now-last>TimeSpan.FromMinutes(2)){mean=speed;samples=0;}
            rates[path]=(mean*.94+speed*.06,samples+1,now);
            if(samples>=20 && speed>Math.Max(2*1048576,mean*5) && Due("speed:"+path,now))
                yield return new(now,AlertKind.Review,"Traffic spike · "+Usage.FileName(path),
                    $"Internet rate {Usage.Size((long)speed)}/s compared with a recent average of {Usage.Size((long)mean)}/s.",path);
        }
        if(rates.Count>4096)
            foreach(var path in rates.Where(p=>now-p.Value.Last>TimeSpan.FromMinutes(2)).Select(p=>p.Key).ToArray()) rates.Remove(path);
    }
    public Alert? Gateway(NetworkView view,Guid network,DateTimeOffset now)
    {
        if(network==Guid.Empty || view.GatewayMac=="") return null;
        var key=(network,view.Gateway);
        string previous=gateways.GetValueOrDefault(key)??view.GatewayMac;
        gateways[key]=view.GatewayMac;
        if(previous==view.GatewayMac || !Due("gateway:"+network,now)) return null;
        return new(now,AlertKind.Review,"Possible gateway spoofing · "+view.Adapter,
            $"{view.Gateway} changed from {previous} to {view.GatewayMac}. Verify your router. Failover or replacement can also cause this.");
    }
}
