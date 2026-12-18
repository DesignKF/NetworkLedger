using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetworkLedger;

sealed class Reports(string root,byte[] key,DateTimeOffset now)
{
    string Id(string kind,string value)=>kind+"-"+Convert.ToHexString(
        HMACSHA256.HashData(key,Encoding.UTF8.GetBytes(kind+":"+value.ToUpperInvariant())))[..12];

    T Read<T>(string file)
    {
        if((File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0 ||
            (File.GetAttributes(Path.GetDirectoryName(file)!)&FileAttributes.ReparsePoint)!=0)
            throw new InvalidDataException();
        using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(stream.Length>2_000_000) throw new InvalidDataException();
        return JsonSerializer.Deserialize<T>(stream)??throw new InvalidDataException();
    }

    record Counts(long ExternalUp,long ExternalDown,long LocalUp,long LocalDown)
    {
        public decimal Total=>(decimal)ExternalUp+ExternalDown+LocalUp+LocalDown;
    }

    public object Usage()
    {
        var end=DateOnly.FromDateTime(now.LocalDateTime).AddDays(-1);
        var missing=new List<DateOnly>();
        var days=new List<Dictionary<string,Counts>>();
        for(int i=0;i<8;i++)
        {
            var date=end.AddDays(-i);
            try
            {
                var file=date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+".json";
                var day=Read<Dictionary<string,Counts>>(Path.Combine(root,"History",file));
                if(day.Count>5000 || day.Values.Any(c=>c.ExternalDown<0 || c.ExternalUp<0 || c.LocalUp<0 || c.LocalDown<0))
                    throw new InvalidDataException();
                days.Add(new(day,StringComparer.OrdinalIgnoreCase));
            }
            catch { missing.Add(date); days.Add(new()); }
        }
        var apps=days[0].OrderByDescending(x=>x.Value.Total).Take(20).Select(x=>{
            var samples=days.Skip(1).Select(d=>d.GetValueOrDefault(x.Key)).OfType<Counts>().ToArray();
            decimal? mean=samples.Length>=3?decimal.Round(samples.Average(c=>c.Total),2):null;
            return new {app=Id("app",x.Key),bytes=x.Value,priorDaysObserved=samples.Length,
                priorMeanBytes=mean,unusual=mean.HasValue?(bool?)(x.Value.Total>=1048576 && x.Value.Total>=3*mean.Value):null};
        }).ToArray();
        return new {from=end.AddDays(-7),through=end,missingOrUnreadable=missing,apps,omitted=days[0].Count-apps.Length,
            interpretation="Last day vs prior observed days only. Unusual means >=1 MiB and >=3x mean with >=3 samples. Partial recording possible. Review external vs local bytes before inferring cause."};
    }

    record Event(DateTimeOffset Time,string Text);
    record Device(string Mac,DateTimeOffset First,DateTimeOffset? LastConfirmed,List<Event> Events);
    record Book(List<Device> Clients,List<Event> Gaps);
    public object Devices()
    {
        var from=new DateTimeOffset(now.LocalDateTime.Date.AddDays(-7));
        var files=Directory.EnumerateFiles(Path.Combine(root,"Networks"),"*.json").Take(9).ToArray();
        var events=new List<(DateTimeOffset time,string subject,string kind)>();
        int unavailable=0;
        foreach(var file in files.Take(8))
        {
            try
            {
                var book=Read<Book>(file);
                void Add(DateTimeOffset time,string subject,string kind)
                {
                    if(time>=from && time<=now) events.Add((time.ToLocalTime(),subject,kind));
                }
                var network=Id("network",Path.GetFileName(file));
                foreach(var g in book.Gaps) Add(g.Time,network,g.Text.StartsWith("Recording resumed",StringComparison.Ordinal)?"resumed":"gap");
                foreach(var d in book.Clients)
                {
                    var id=Id("device",network+d.Mac);
                    Add(d.First,id,"first recorded");
                    if(d.LastConfirmed is {} last) Add(last,id,"last confirmation");
                    foreach(var e in d.Events)
                    {
                        var kind=e.Text.Split(" · ",2)[0];
                        if(kind is "Address changed" or "Observed again" or "Cached entry") Add(e.Time,id,kind);
                    }
                }
            }
            catch { unavailable++; }
        }
        return new {from,through=now,unavailable,moreBooks=files.Length>8,omitted=Math.Max(0,events.Count-40),
            timeline=events.OrderByDescending(x=>x.time).Take(40).Select(x=>new{x.time,x.subject,x.kind}),
            interpretation="Recorded observations only. Cached addresses do not establish reachability. Gaps and retention can hide events. Missing sightings cannot establish disconnection."};
    }

    record Limit(string Path,int Download,int Upload,bool BlockDownload=false,bool BlockUpload=false,
        int StartMinute=0,int EndMinute=0,int QuotaMiB=0,string Address="",int RemotePort=0,
        int LocalPort=0,string Protocol="Any",int Weight=0,bool Enabled=true,int DaysMask=127,
        string QuotaPeriod="Month",string NetworkId="",RuleSchedule? Schedule=null);

    public object Limits()
    {
        var source=File.Exists(Path.Combine(root,"limits-v3.json"))?"limits-v3.json":"limits.json";
        var limits=Read<Limit[]>(Path.Combine(root,source));
        var rows=limits.Take(40).Select(r=>
        {
            var schedule=r.Schedule??new RuleSchedule(r.StartMinute==r.EndMinute?[]:[new(r.StartMinute,r.EndMinute)],
                r.DaysMask==0?127:r.DaysMask);
            if(!schedule.Valid || r.QuotaPeriod is not ("Month" or "Week" or "Day") ||
                r.Protocol is not ("Any" or "TCP" or "UDP")) throw new InvalidDataException();
            var scope=r.Path=="@Computer"?"machine":r.Path.StartsWith("@User:",StringComparison.Ordinal)?"user":"app";
            return new {scope,subject=Id(scope,r.Path),inheritedByMatchingApps=scope!="app",
                r.Enabled,inSchedule=schedule.IsActiveAt(now),downloadKiBps=r.Download,uploadKiBps=r.Upload,
                r.BlockDownload,r.BlockUpload,r.Weight,r.QuotaMiB,r.QuotaPeriod,r.Protocol,
                endpointRestricted=!string.IsNullOrEmpty(r.Address) || r.LocalPort!=0 || r.RemotePort!=0,
                network=r.NetworkId switch {""=>"any","@Metered"=>"metered",_=>"selected"}};
        }).ToArray();
        return new {source,rows,omitted=limits.Length-rows.Length,
            interpretation="Machine and matching user limits can constrain apps alongside direct limits. Zero rate means no fixed cap. Nonzero quotas gate activation. Network, quota, endpoint, user, weight and port ownership conditions are unverified. No live enforcement evidence."};
    }

    record Rule(string Path,string Scope,bool Block,string Network="",RuleSchedule? Schedule=null);
    public object Access()
    {
        var rules=Read<Rule[]>(Path.Combine(root,"access.json"));
        if(rules.Length>1024 || rules.Any(r=>string.IsNullOrEmpty(r.Path) || r.Schedule?.Valid==false ||
            r.Scope is not ("All" or "Local" or "Lan" or "Internet") ||
            (r.Network is not ("" or "Private" or "Public" or "Domain") && !Guid.TryParseExact(r.Network,"N",out _))) ||
            rules.DistinctBy(r=>(r.Path.ToUpperInvariant(),r.Network,r.Scope)).Count()!=rules.Length)
            throw new InvalidDataException();
        string Target(string value)=>value switch {""=>"all networks","Private" or "Public" or "Domain"=>value,_=>Id("target",value)};
        var rows=new List<object>();
        foreach(var group in rules.GroupBy(r=>r.Path,StringComparer.OrdinalIgnoreCase))
        {
            var active=group.Where(r=>r.Schedule?.IsActiveAt(now)??true).ToArray();
            foreach(var network in group.Select(r=>r.Network).Prepend("").Distinct())
            foreach(var scope in new[]{"Internet","Lan","Local"})
            {
                var matches=active.Where(r=>(r.Network==network || r.Network=="") && (r.Scope==scope || r.Scope=="All"))
                    .OrderByDescending(r=>r.Network!="").ThenByDescending(r=>r.Scope!="All").ToArray();
                if(matches.FirstOrDefault() is not {} winner) continue;
                // A named network's category isn't stored here. Never present the global
                // fallback as its winner when a category rule could intervene.
                if(Guid.TryParseExact(network,"N",out _) && winner.Network=="") continue;
                rows.Add(new {app=Id("app",group.Key),network=Target(network),scope,
                    action=winner.Block?"block":"allow",sourceNetwork=Target(winner.Network),sourceScope=winner.Scope,
                    inherited=winner.Network!=network || winner.Scope!=scope,scheduled=winner.Schedule!=null,
                    overridden=matches.Length-1});
            }
        }
        return new {source="access.json",saved=rules.Length,inactive=rules.Count(r=>r.Schedule?.IsActiveAt(now)==false),
            interpretation="Conditional saved policy only. Named network beats category beats global, then exact scope beats All. If no named row matches, consult the corresponding category, then global. Active adapters, other filters and enforcement unknown. Local means loopback.",
            rows=rows.Take(40),omitted=Math.Max(0,rows.Count-40)};
    }
}
