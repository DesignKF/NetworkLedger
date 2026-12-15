using System.Globalization;
using NetworkLedger;

static class LedgerAdvancedTests
{
    public static void Run(string root,Action<bool,string> check)
    {
        // Unit formatting modes (always restore BinaryBytes afterwards)
        try
        {
            Usage.Units=UnitMode.BinaryBytes;
            check(Usage.Size(1024)=="1 KiB" && Usage.Rate(1024)=="1 KiB/s","binary units");
            Usage.Units=UnitMode.DecimalBytes;
            check(Usage.Size(1000)=="1 KB" && Usage.Rate(1000)=="1 KB/s","decimal byte units");
            Usage.Units=UnitMode.Bits;
            check(Usage.Rate(125)=="1 Kbps" && Usage.Rate(125_000)=="1 Mbps" && Usage.Size(1000)=="1 KB","bit-rate units");
        }
        finally{Usage.Units=UnitMode.BinaryBytes;}

        // Hourly and per-adapter ledger buckets + lazy persistence + pruning
        var dir=Path.Combine(root,"adv-ledger");
        var d1=new DateOnly(2026,11,1);
        var d2=new DateOnly(2026,11,20);
        const string app1=@"C:\Apps\alpha.exe", app2=@"C:\Apps\beta.exe";
        var ledger=new Ledger(dir);
        ledger.Add(d1,app1,1000,false,false,hour:9,adapter:"Wi-Fi");
        ledger.Add(d1,app1,500,true,true,hour:9,adapter:"Wi-Fi");
        ledger.Add(d2,app1,4000,false,false,hour:14,adapter:"Ethernet");
        ledger.Add(d2,app2,2000,true,false,hour:14,adapter:"Wi-Fi");
        ledger.Save();

        var reloaded=new Ledger(dir);
        check(reloaded.Adapters(d1,d2).SequenceEqual(["Ethernet","Wi-Fi"]),"adapter list persisted lazily");
        check(reloaded.Read(d1,d2,"Wi-Fi")[app1].ExternalDown==1000 && reloaded.Read(d1,d2,"Ethernet")[app1].ExternalDown==4000,"per-adapter Read totals isolate adapters");
        check(reloaded.Days(d1,d2,app1,"Wi-Fi").Count==1 && reloaded.Days(d1,d2,app1,"Ethernet")[d2].ExternalDown==4000,"per-adapter Days rollup");
        var hours=reloaded.Hours(d1,d2,app1);
        check(hours.Count==2 && hours[d1.ToDateTime(new TimeOnly(9,0))].ExternalDown==1000 && hours[d2.ToDateTime(new TimeOnly(14,0))].LocalUp==0,"hourly ledger buckets survive restart");
        var wifiHours=reloaded.Hours(d1,d2,null,"Wi-Fi");
        var ethHours=reloaded.Hours(d1,d2,app1,"Ethernet");
        check(wifiHours.Count==2 && wifiHours[d1.ToDateTime(new TimeOnly(9,0))].ExternalDown==1000 &&
            wifiHours[d2.ToDateTime(new TimeOnly(14,0))].ExternalUp==2000 &&
            ethHours.Count==1 && ethHours[d2.ToDateTime(new TimeOnly(14,0))].ExternalDown==4000,
            "per-adapter hourly history isolates Wi-Fi and Ethernet hourly buckets across restarts");

        var snapshot=reloaded.WidgetUsage(DateOnly.MinValue,d2,true);
        check(snapshot.Start==d1 && snapshot.Adapters["Wi-Fi"]==new Counters(2000,1000,500,0) &&
            snapshot.Adapters["Ethernet"].ExternalDown==4000,"widget aggregates external and local bytes by adapter");
        reloaded.Add(d2,app2,400,true,true,adapter:"wi-fi");
        reloaded.Add(d2,app2,36,false,false);
        reloaded.Save();
        snapshot=reloaded.WidgetUsage(DateOnly.MinValue,d2,true);
        check(snapshot.Adapters["Wi-Fi"].LocalUp==900 && snapshot.Apps[app2].ExternalDown==36 &&
            snapshot.Adapters.Count==2,"widget cache includes new traffic exactly once and keeps unknown adapter separate");
        int removed=reloaded.Prune(10,d2);
        check(removed>=1 && !File.Exists(Path.Combine(dir,"2026-11-01.json")) &&
            !File.Exists(Path.Combine(dir,"2026-11-01.hours.json")) &&
            !File.Exists(Path.Combine(dir,"2026-11-01.adapters.json")) &&
            !File.Exists(Path.Combine(dir,"2026-11-01.adapter-hours.json")) &&
            File.Exists(Path.Combine(dir,"2026-11-20.adapter-hours.json")) &&
            File.Exists(Path.Combine(dir,"2026-11-20.json")),"ledger Prune removes old days and sidecars while keeping recent day");

        check(reloaded.WidgetUsage(DateOnly.MinValue,d2,true).Adapters["Wi-Fi"].LocalUp==400,"widget invalidates totals after pruning");

        // 24h meter rollup and app overlay
        var meter=new Meter();
        var start=new DateTime(2026,11,20,12,0,0,DateTimeKind.Utc);
        meter.SetOverlayApp(app1);
        for(int i=0;i<70;i++)
        {
            var batch=new Dictionary<string,Counters>(StringComparer.OrdinalIgnoreCase)
            {
                [app1]=new(0,1000,0,0),
                [app2]=new(500,0,0,0)
            };
            meter.Record(start.AddSeconds(i),batch,1);
        }
        check(meter.SamplesFor(60).Count()==70 && meter.SamplesFor(3600).Count()==2,"meter returns 1m samples and 1h/24h minute rollups");
        check(meter.OverlaySamples.Any(s=>s.Rate(Scope.All).Down==1000),"meter records live overlay app samples");

        // Flexible billing cycle and multi-milestone budgets
        check(Budget.BillingCycle(new(2026,2,10),25)==(new DateOnly(2026,1,25),new DateOnly(2026,2,24)),"billing cycle before reset day starts previous month");
        check(Budget.BillingCycle(new(2026,2,25),25)==(new DateOnly(2026,2,25),new DateOnly(2026,3,24)),"billing cycle on reset day starts current month");

        const long gib=1073741824L;
        var b=new Budget(10,null,15,true,true,2,5,new(StringComparer.OrdinalIgnoreCase){[Cap.MeteredNetwork]=3});
        var (a1,b1)=b.EvaluateAlerts(new(2026,11,20),(long)(7.6*gib),2*gib,5*gib,Cap.MeteredNetwork,3*gib);
        check(a1.Any(x=>x.Title.Contains("75%")) && a1.Any(x=>x.Title.Contains("Daily")) &&
            a1.Any(x=>x.Title.Contains("Weekly")) && a1.Any(x=>x.Title.Contains("Network usage")),"budget fires 75%, daily, weekly, and metered alerts");
        var (a2,b2)=b1.EvaluateAlerts(new(2026,11,20),(long)(9.1*gib),2*gib,5*gib,Cap.MeteredNetwork,3*gib);
        check(a2.Count==1 && a2[0].Title.Contains("90%"),"budget fires 90% without duplicating already-fired milestones");
        var (a3,_)=b2.EvaluateAlerts(new(2026,11,20),10*gib,2*gib,5*gib);
        check(a3.Single().Title.Contains("Monthly"),"budget fires 100% cycle alert");
    }
}
