using System.Net;
using NetworkLedger;

static class RuleEngineTests
{
    public static void Run(string root,Action<bool,string> check)
    {
        // Multi-rule keys & validation
        const string exe=@"C:\Apps\worker.exe";
        var all=new AccessRule(exe,AccessScope.All,true);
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
        bw.SetEnabled(Cap.Computer+"#one",false);
        check(bw.Limits.Single(x=>x.Id=="one").Enabled==false,"rule pause state persists");
        bw.Remove(Cap.Computer+"#one");
        check(bw.Limits.Count==1 && bw.Limits[0].Id=="two","single multi-rule deletion preserves sibling rules");
    }
}
