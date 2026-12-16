using System.Net;
using NetworkLedger;

static class RuleEngineTests
{
    public static void Run(string root,Action<bool,string> check)
    {
        // Multi-rule keys & validation
        const string exe=@"C:\Apps\worker.exe";
        var all=new AccessRule(exe,AccessScope.All,true);
        var created=DateTimeOffset.Parse("2026-11-02T10:05:01Z");
        var edited=created.AddMinutes(15);
        var first=all.Change(true,null,created);
        var changed=all.Change(false,first,edited);
        check(first.Times==RuleTimes.New(created) && changed.Times==new RuleTimes(created,edited) &&
            all.Change(false,changed,edited.AddMinutes(1))==changed &&
            all.Change(false,all,edited).Times==new RuleTimes(null,edited),"access creation, edit, no-op and legacy dates");
        var description=changed.Times.Attach("Original [note]");
        check(RuleTimes.Parse(description,out var note)==changed.Times && note=="Original [note]" &&
            RuleTimes.Parse("old note",out var oldNote)==default && oldNote=="old note" &&
            RuleTimes.Parse("x [NetworkLedger UTC 1/999999999999999999]",out _).Modified!=null &&
            RuleTimes.Parse("x [NetworkLedger UTC 1/9223372036854775807]",out _)==default,"managed firewall metadata and notes round-trip safely");
        var exception=new AccessRule(exe,AccessScope.Lan,false);
        var network=Guid.NewGuid();
        var wifi=new AccessRule(exe,AccessScope.Internet,true,network.ToString("N"),"Office");
        var profile=all with {Network="Public"};
        check(AccessRule.Validate([all,exception,profile,wifi]).Length==4 &&
            all.Priority<exception.Priority && exception.Priority<profile.Priority && profile.Priority<wifi.Priority,
            "specific scopes and network targets take precedence");
        check(wifi.Matches(network,1) && !wifi.Matches(Guid.NewGuid(),1) && profile.Matches(network,0) &&
            !profile.Matches(network,1) && !profile.Matches(network,-1),"profile categories and IDs stay distinct");
        bool duplicate=false;
        try{AccessRule.Validate([all,all with {Path=exe.ToUpperInvariant(),Block=false}]);}
        catch(InvalidDataException){duplicate=true;}
        check(duplicate,"conflicting actions cannot occupy one access slot");
        foreach(bool v6 in new[]{false,true})
        {
            var lan=AccessRanges.For(AccessScope.Lan,v6);
            var internet=AccessRanges.For(AccessScope.Internet,v6);
            var combined=lan.Concat(internet).OrderBy(r=>Convert.ToHexString(r.First.GetAddressBytes()),StringComparer.Ordinal).ToArray();
            static System.Numerics.BigInteger Number(IPAddress ip)=>new(ip.GetAddressBytes(),true,true);
            check(Number(combined[0].First)==0 && Number(combined[^1].Last)==(System.Numerics.BigInteger.One<<(v6?128:32))-1 &&
                combined.Zip(combined.Skip(1)).All(p=>Number(p.First.Last)+1==Number(p.Second.First)) &&
                combined.All(p=>Number(p.Last)>=Number(p.First) && Usage.IsLocal(p.First)==lan.Contains(p) && Usage.IsLocal(p.Last)==lan.Contains(p)),
                $"LAN and Internet partition IPv{(v6?6:4)} without overlap or gaps");
        }
        var r1=new Cap(exe,500,200,Id:"day");
        var r2=new Cap(exe,0,50,Id:"night",StartMinute:23*60,EndMinute:6*60,DaysMask:Cap.DayBit(DayOfWeek.Monday)|Cap.DayBit(DayOfWeek.Wednesday));
        check(r1.RuleKey!=r2.RuleKey && r1.RuleKey.EndsWith("#day") && r1.ConditionsValid && r2.ConditionsValid,"multi-rule keys isolate rules for the same app");

        // Overnight schedule + DaysMask check
        var monLate=new DateTime(2026,12,7,23,30,0); // Monday 23:30
        var tueEarly=new DateTime(2026,12,8,1,30,0); // Tuesday 01:30 (tail of Monday overnight schedule)
        var thuEarly=new DateTime(2026,12,10,1,30,0); // Thursday 01:30 (tail of Wednesday overnight schedule)
        var friEarly=new DateTime(2026,12,11,1,30,0); // Friday 01:30 (tail of Thursday - NOT enabled)
        check(r2.InSchedule(monLate) && r2.InSchedule(tueEarly) && r2.InSchedule(thuEarly) && !r2.InSchedule(friEarly),"overnight schedule respects starting day mask across midnight");

        // Robust RuleSchedule: multi-window, outside-hours inversion, and validity expiry
        var multi=new RuleSchedule([new(9*60,12*60),new(13*60,17*60)],0b0011111,OutsideHours:false);
        check(multi.IsActiveAt(new DateTime(2026,12,7,10,0,0)) && !multi.IsActiveAt(new DateTime(2026,12,7,12,30,0)) &&
            multi.IsActiveAt(new DateTime(2026,12,7,14,0,0)) && !multi.IsActiveAt(new DateTime(2026,12,12,10,0,0)),
            "multi-window schedule matches multiple daily ranges and weekdays");
        var inverted=RuleSchedule.OutsideWorkHours;
        check(!inverted.IsActiveAt(new DateTime(2026,12,7,10,0,0)) && inverted.IsActiveAt(new DateTime(2026,12,7,19,0,0)) &&
            inverted.IsActiveAt(new DateTime(2026,12,12,10,0,0)),
            "outside-hours schedule inverts active windows");
        var expiry=RuleSchedule.ForDuration(new DateTimeOffset(2026,12,7,10,0,0,TimeSpan.Zero),TimeSpan.FromHours(2));
        check(expiry.IsActiveAt(new DateTimeOffset(2026,12,7,11,0,0,TimeSpan.Zero)) &&
            !expiry.IsActiveAt(new DateTimeOffset(2026,12,7,12,0,0,TimeSpan.Zero)),
            "duration schedule expires cleanly at ValidUntil");
        var schedAccess=new AccessRule(exe,AccessScope.Internet,true,"","",RuleSchedule.WorkHours);
        check(schedAccess.IsActiveAt(new DateTime(2026,12,7,10,0,0)) && !schedAccess.IsActiveAt(new DateTime(2026,12,7,20,0,0)),
            "AccessRule evaluates attached RuleSchedule");

        // Network-scoped rules (metered & GUID) and SocketKey matching
        var netGuid=Guid.NewGuid();
        var meteredRule=new Cap(Cap.Computer,300,100,NetworkId:Cap.MeteredNetwork);
        var wifiRule=new Cap(Cap.Computer,200,50,NetworkId:netGuid.ToString());
        var dns=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        check(meteredRule.ConditionsValid && wifiRule.ConditionsValid &&
            meteredRule.NetworkId==Cap.MeteredNetwork && meteredRule.Conditions.Contains("Metered"),
            "network scope validates metered and profile GUID scopes");
        var sockMatch=new Cap(exe,200,100,Address:"198.51.100.0/24",RemotePort:443,Protocol:"TCP");
        check(sockMatch.Matches(new SocketKey(exe,1,IPAddress.Parse("198.51.100.42"),443,50000,true),dns) &&
            !sockMatch.Matches(new SocketKey(exe,1,IPAddress.Parse("198.51.100.42"),80,50000,true),dns) &&
            (sockMatch.Filter("inbound",dns)?.Contains("remotePort == 443")??false),
            "socket matcher and WinDivert filter enforce CIDR, port, and protocol");

        // Weighted fair sharing
        check(Cap.Weighted(0,1000,2,5)==400 && Cap.Weighted(300,1000,2,5)==300,"weighted fair share caps proportional allocation without exceeding manual rate");

        // FilterQuotas Day/Week/Month isolation and reset
        var qDir=Path.Combine(root,"quota-engine");
        var dayQuota=new Cap(Cap.Computer,100,100,Id:"dq",QuotaMiB:1,QuotaPeriod:"Day",Address:"198.51.100.0/24");
        var weekQuota=new Cap(Cap.Computer,100,100,Id:"wq",QuotaMiB:1,QuotaPeriod:"Week",Address:"198.51.100.0/24");
        var q=new FilterQuotas(qDir);
        var counter=q.Counter([dayQuota,weekQuota],dns,monLate)!;
        counter(new SocketKey(Cap.Computer,0,IPAddress.Parse("198.51.100.42"),443,50000,true),750_000);
        check(q.Used(dayQuota,monLate)==750_000 && q.Used(weekQuota,monLate)==750_000,"quota counter attributes filtered endpoint bytes");
        check(q.Used(dayQuota,monLate.AddDays(1))==0 && q.Used(weekQuota,monLate.AddDays(1))==750_000,"daily quota resets next day while weekly persists in same week");
        q.Reset(dayQuota,monLate);
        check(q.Used(dayQuota,monLate)==0,"manual quota reset zeros current period");

        // Bandwidth multi-rule persistence, pause toggle & removal
        using var bw=new Bandwidth(qDir,new Ledger(qDir));
        bw.Save(new Cap(Cap.Computer,1000,500,Id:"one"));
        bw.Save(new Cap(Cap.Computer,200,100,Id:"two",RemotePort:443,Protocol:"TCP"));
        check(bw.Limits.Count==2,"multiple machine rules saved concurrently");
        var saved=bw.Limits.Single(x=>x.Id=="one");
        var legacy=saved with {Times=default};
        check(saved.Times.Created!=null && saved.Times.Created==saved.Times.Modified &&
            saved.Stamp(saved,edited)==saved && (legacy with {Download=42}).Stamp(legacy,edited).Times==new RuleTimes(null,edited),
            "limit creation and legacy edit keep unknown dates distinct");
        bw.SetEnabled(Cap.Computer+"#one",false);
        var paused=bw.Limits.Single(x=>x.Id=="one");
        var persisted=System.Text.Json.JsonSerializer.Deserialize<Cap[]>(File.ReadAllText(Path.Combine(root,"limits-v3.json")))!;
        check(paused.Times.Created==saved.Times.Created && paused.Times.Modified>=saved.Times.Modified &&
            persisted.Single(x=>x.Id=="one").Times==paused.Times,"paused limit persists original creation and latest modification");
        check(bw.Limits.Single(x=>x.Id=="one").Enabled==false,"rule pause state persists");
        bw.Remove(Cap.Computer+"#one");
        check(bw.Limits.Count==1 && bw.Limits[0].Id=="two","single multi-rule deletion preserves sibling rules");
    }
}
