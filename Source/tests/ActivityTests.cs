using System.Net;
using NetworkLedger;

static class ActivityTests
{
    public static void Run(string temp,Action<bool,string> check)
    {
        string dir=Path.Combine(temp,"activity-tests");
        Directory.CreateDirectory(dir);
        string edgeExe=OperatingSystem.IsWindows()?Path.Combine(dir,"msedge.exe"):@"C:\Apps\Edge\msedge.exe";
        string otherExe=OperatingSystem.IsWindows()?Path.Combine(dir,"other.exe"):@"C:\Apps\Other\other.exe";
        if(OperatingSystem.IsWindows())
        {
            File.WriteAllText(edgeExe,"edge");
            File.WriteAllText(otherExe,"other");
        }

        var now=DateTimeOffset.Now;
        var feed=new FlowFeed();
        // Edge: 2 running processes (PID 1001, PID 1002) + 1 ended process (PID 1003)
        // Connection 1: Public IP with DNS host & estimated country
        feed.Add(new(edgeExe,1001,IPAddress.Parse("142.250.80.46"),443,51001,true,10001),true,20_000);
        feed.Add(new(edgeExe,1001,IPAddress.Parse("142.250.80.46"),443,51001,true,10001),false,120_000);
        // Connection 2: Local IP (must be labeled Local, not Unknown/country)
        feed.Add(new(edgeExe,1001,IPAddress.Parse("192.168.1.50"),8080,51002,true,10001),false,40_000);
        // Connection 3: Second running process on Edge (UDP public IP with unknown country)
        feed.Add(new(edgeExe,1002,IPAddress.Parse("198.51.100.20"),443,51003,false,10002),true,8_000);
        // Connection 4: Ended process on Edge
        feed.Add(new(edgeExe,1003,IPAddress.Parse("203.0.113.9"),443,51004,true,10003),false,5_000);
        // Unrelated app traffic
        feed.Add(new(otherExe,2001,IPAddress.Parse("1.1.1.1"),53,52001,false,20001),true,1_000);
        // Unattributed traffic (unsupported for per-app rules)
        feed.Add(new("[Unattributed]",0,IPAddress.Parse("8.8.8.8"),53,53001,false,0),false,500);

        var book=new FlowBook(Path.Combine(dir,"History"));
        var recorded=book.Record(feed,now,elapsed:1.0);
        var edgeFlow1=recorded.Single(f=>f.Key.Pid==1001 && f.Key.Ip=="142.250.80.46");
        check(edgeFlow1.DownRateBytes==120_000 && edgeFlow1.UpRateBytes==20_000 && edgeFlow1.RateBytes==140_000,
            "FlowBook records separate live Download and Upload rates per connection");

        var dns=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["142.250.80.46"]=["edge.microsoft.com"]
        };
        string CountryLookup(string ip)=>ip switch
        {
            "142.250.80.46"=>"US",
            "1.1.1.1"=>"AU",
            _=>"Unknown"
        };
        bool IsAlive(int pid,long created)=>pid is 1001 or 1002 or 2001;

        var edgeAppKey=ActivityKeys.App(edgeExe);
        var proc1001Key=ActivityKeys.Process(edgeExe,1001,10001);
        var proc1003Key=ActivityKeys.Process(edgeExe,1003,10003);
        var conn1Key=ActivityKeys.Connection(edgeFlow1.Key);

        // 1. Collapsed vs Expanded App -> Multiple Processes (Running + Ended) -> Connections
        var collapsed=ActivityBuilder.Build(new ActivityInput(
            book.Records,dns,CountryLookup,true,[],null,null,[],new Dictionary<string,int>(),[],true,
            now.LocalDateTime,Scope.All,"",false,"Down",true,new HashSet<string>(),IsAlive));
        check(collapsed.Count==3 && collapsed.All(r=>r.Kind==ActivityNodeKind.App),
            "collapsed Activity view shows top-level apps only");

        var edgeRowCollapsed=collapsed.Single(r=>r.Key==edgeAppKey);
        check(edgeRowCollapsed.ProcessCount==3 && edgeRowCollapsed.AliveProcessCount==2 && edgeRowCollapsed.ConnectionCount==4 &&
            edgeRowCollapsed.DownRateBytes==165_000 && edgeRowCollapsed.UpRateBytes==28_000 &&
            edgeRowCollapsed.SecondaryLabel.Contains("1 ended"),
            "app row aggregates multiple running and ended processes with live down/up rates");

        var expanded=ActivityBuilder.Build(new ActivityInput(
            book.Records,dns,CountryLookup,true,[],null,null,[],new Dictionary<string,int>(),[],true,
            now.LocalDateTime,Scope.All,"",false,"Down",true,new HashSet<string>{edgeAppKey,proc1001Key,proc1003Key},IsAlive));

        var p1001=expanded.Single(r=>r.Key==proc1001Key);
        var p1003=expanded.Single(r=>r.Key==proc1003Key);
        var c1=expanded.Single(r=>r.Key==conn1Key);
        var cLocal=expanded.Single(r=>r.Kind==ActivityNodeKind.Connection && r.Flow!.Key.Ip=="192.168.1.50");
        var cEnded=expanded.Single(r=>r.Kind==ActivityNodeKind.Connection && r.Pid==1003);
        var unattr=expanded.Single(r=>r.Kind==ActivityNodeKind.App && r.AppPath=="[Unattributed]");

        check(p1001.IsProcessAlive && p1001.DisplayName.Contains("Running") &&
            !p1003.IsProcessAlive && p1003.DisplayName.Contains("Ended") &&
            expanded.IndexOf(p1001)<expanded.IndexOf(p1003),
            "expanded app shows running processes before ended processes with honest labels");

        check(c1.DirectionLabel=="Out ↑" && c1.Protocol=="TCP" && c1.Endpoint=="142.250.80.46:443" &&
            c1.Hostname=="edge.microsoft.com" && c1.Country=="US" && c1.CountryDetail.Contains("estimated"),
            "connection shows direction, protocol, endpoint, observed hostname, and estimated public country");

        check(cLocal.Country=="Local" && cLocal.Hostname=="—" && cLocal.NetworkLabel=="Local",
            "local destinations are labeled Local and unobserved hosts honestly labeled");

        check(unattr.Rules.State==ActivityRuleState.Unsupported && !unattr.Rules.CanEditDirect,
            "unattributed traffic is honestly marked unsupported for per-app rules");

        // No GeoIP DB loaded -> public IP labeled Unknown honestly, local still labeled Local
        var noDb=ActivityBuilder.Build(new ActivityInput(
            book.Records,dns,null,false,[],null,null,[],new Dictionary<string,int>(),[],true,
            now.LocalDateTime,Scope.All,"",false,"Down",true,new HashSet<string>{edgeAppKey,proc1001Key},IsAlive));
        var c1NoDb=noDb.Single(r=>r.Key==conn1Key);
        var cLocalNoDb=noDb.Single(r=>r.Kind==ActivityNodeKind.Connection && r.Flow!.Key.Ip=="192.168.1.50");
        check(c1NoDb.Country=="Unknown" && c1NoDb.CountryDetail.Contains("not downloaded") && cLocalNoDb.Country=="Local",
            "public IP reports Unknown honestly when country DB is not loaded while local stays Local");

        // 2. Inherited rule precedence, Direct vs Effective separation, Go to rule, Conflicts & States
        var edgeAppLimit=ActivityRuleEditor.BuildCapUpdate(ActivityNodeKind.App,edgeExe,null,null,downloadKiB:200,uploadKiB:0);
        var withAppLimit=ActivityBuilder.Build(new ActivityInput(
            book.Records,dns,CountryLookup,true,[edgeAppLimit],_=>"Active",_=>0,[],new Dictionary<string,int>(),[],true,
            now.LocalDateTime,Scope.All,"",false,"Down",true,new HashSet<string>{edgeAppKey,proc1001Key,proc1003Key},IsAlive));

        var appWithLimit=withAppLimit.Single(r=>r.Key==edgeAppKey);
        var procWithLimit=withAppLimit.Single(r=>r.Key==proc1001Key);
        var connInherited=withAppLimit.Single(r=>r.Key==conn1Key);
        var otherUnrelated=withAppLimit.Single(r=>r.Key==ActivityKeys.App(otherExe));
        var endedConnInherited=withAppLimit.Single(r=>r.Kind==ActivityNodeKind.Connection && r.Pid==1003);

        check(appWithLimit.Rules.HasDirectRule && appWithLimit.Rules.EffectiveLimitInKiB==200 &&
            procWithLimit.Rules.CanEditDirect==false && procWithLimit.Rules.InheritanceNotice.Contains("Inherits") && procWithLimit.Rules.GoToNodeKey==edgeAppKey &&
            connInherited.Rules.HasDirectRule==false && connInherited.Rules.DirectSummary=="No rule on this connection" &&
            connInherited.Rules.EffectiveLimitInKiB==200 && connInherited.Rules.InheritanceNotice.Contains("No rule on this connection") &&
            connInherited.Rules.InheritanceNotice.Contains("200 KiB/s") && connInherited.Rules.GoToNodeKey==edgeAppKey &&
            otherUnrelated.Rules.EffectiveLimitInKiB==0 && !otherUnrelated.Rules.HasDirectRule,
            "child connection & process inherit app limit with separate Direct/Effective summary and Go to rule without affecting other apps");

        check(endedConnInherited.Rules.Conflicts.Any(msg=>msg.Contains("ended",StringComparison.OrdinalIgnoreCase)),
            "ended process connection warns honestly that rules cannot be enforced on an ended socket");

        // Tightest active limit precedence + conflict explanation (App 200 KiB/s + Connection 100 KiB/s -> effective 100 KiB/s)
        var connSpecificLimit=ActivityRuleEditor.BuildCapUpdate(ActivityNodeKind.Connection,edgeExe,edgeFlow1,null,downloadKiB:100);
        var withBothLimits=ActivityBuilder.Build(new ActivityInput(
            book.Records,dns,CountryLookup,true,[edgeAppLimit,connSpecificLimit],_=>"Active",_=>0,[],new Dictionary<string,int>(),[],true,
            now.LocalDateTime,Scope.All,"",false,"Down",true,new HashSet<string>{edgeAppKey,proc1001Key},IsAlive));
        var c1Tight=withBothLimits.Single(r=>r.Key==conn1Key);
        var cLocalStillApp=withBothLimits.Single(r=>r.Kind==ActivityNodeKind.Connection && r.Flow!.Key.Ip=="192.168.1.50");
        check(c1Tight.Rules.HasDirectRule && c1Tight.Rules.EffectiveLimitInKiB==100 &&
            c1Tight.Rules.Conflicts.Any(m=>m.Contains("tightest",StringComparison.OrdinalIgnoreCase)) &&
            !cLocalStillApp.Rules.HasDirectRule && cLocalStillApp.Rules.EffectiveLimitInKiB==200,
            "tightest active limit wins with conflict explanation while sibling connection keeps inherited app limit");

        // Conflict: Firewall permanent block vs AccessRule Allow + Active Limit
        var allowInternet=new AccessRule(edgeExe,AccessScope.Internet,Block:false);
        var withConflicts=ActivityBuilder.Build(new ActivityInput(
            book.Records,dns,CountryLookup,true,[edgeAppLimit],_=>"Active",_=>0,[allowInternet],
            new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase){[edgeExe]=3},[],true,
            now.LocalDateTime,Scope.All,"",false,"Down",true,new HashSet<string>{edgeAppKey,proc1001Key},IsAlive));
        var cConflict=withConflicts.Single(r=>r.Key==conn1Key);
        check(cConflict.Rules.EffectiveBlockIn && cConflict.Rules.EffectiveBlockOut &&
            cConflict.Rules.Conflicts.Any(m=>m.Contains("Firewall block overrides Access rule Allow",StringComparison.OrdinalIgnoreCase)) &&
            cConflict.Rules.Conflicts.Any(m=>m.Contains("Block overrides speed limit",StringComparison.OrdinalIgnoreCase)),
            "explains Firewall vs AccessRule Allow and Block vs Speed Limit conflicts");

        // States: Paused, Scheduled (outside hours), Waiting for Quota, Priority without PC limit
        var pausedCap=edgeAppLimit with { Enabled=false };
        var sunday=new DateTime(2026,12,20,12,0,0); // Sunday (outside Mon-Fri WorkHours)
        var schedCap=edgeAppLimit with { Schedule=RuleSchedule.WorkHours };
        var quotaCap=edgeAppLimit with { QuotaMiB=500, QuotaPeriod="Month" };
        var prioCap=ActivityRuleEditor.BuildCapUpdate(ActivityNodeKind.App,edgeExe,null,null,weight:4);

        var rPaused=ActivityRuleEvaluator.Evaluate(ActivityNodeKind.App,edgeExe,"msedge.exe",true,null,[pausedCap],null,null,[],new Dictionary<string,int>(),[],true,dns,sunday);
        var rSched=ActivityRuleEvaluator.Evaluate(ActivityNodeKind.App,edgeExe,"msedge.exe",true,null,[schedCap],null,null,[],new Dictionary<string,int>(),[],true,dns,sunday);
        var rQuota=ActivityRuleEvaluator.Evaluate(ActivityNodeKind.App,edgeExe,"msedge.exe",true,null,[quotaCap],null,_=>10*1048576L,[],new Dictionary<string,int>(),[],true,dns,sunday);
        var rPrioNoPc=ActivityRuleEvaluator.Evaluate(ActivityNodeKind.App,edgeExe,"msedge.exe",true,null,[prioCap],null,null,[],new Dictionary<string,int>(),[],true,dns,sunday);
        var pcLimit=new Cap(Cap.Computer,5000,1000);
        var rPrioWithPc=ActivityRuleEvaluator.Evaluate(ActivityNodeKind.App,edgeExe,"msedge.exe",true,null,[prioCap,pcLimit],null,null,[],new Dictionary<string,int>(),[],true,dns,sunday);

        check(rPaused.State==ActivityRuleState.Paused && rPaused.EffectiveLimitInKiB==0 &&
            rSched.State==ActivityRuleState.ScheduledOutside && rSched.EffectiveLimitInKiB==0 &&
            rQuota.State==ActivityRuleState.WaitingQuota && rQuota.EffectiveLimitInKiB==0 &&
            rPrioNoPc.PriorityNeedsPcLimit && rPrioNoPc.Conflicts.Any(m=>m.Contains("This PC",StringComparison.OrdinalIgnoreCase)) &&
            !rPrioWithPc.PriorityNeedsPcLimit,
            "distinguishes Paused, Scheduled outside hours, Waiting for quota, and Priority requiring This PC limit");

        // 3. Edit and reverse a supported rule using shared Bandwidth source of truth without changing unrelated traffic
        int kibFrom200KB=ActivityRuleEditor.RateToKiB(200,1); // 200 KB/s decimal -> 195 KiB/s
        var savedApp=ActivityRuleEditor.BuildCapUpdate(ActivityNodeKind.App,edgeExe,null,null,downloadKiB:kibFrom200KB);
        var savedConn=ActivityRuleEditor.BuildCapUpdate(ActivityNodeKind.Connection,edgeExe,edgeFlow1,null,downloadKiB:80);
        check(kibFrom200KB==195 && ActivityRuleEditor.IsAppScopeCap(savedApp,edgeExe) &&
            ActivityRuleEditor.IsExactConnectionCap(savedConn,edgeFlow1) && savedApp.RuleKey!=savedConn.RuleKey,
            "quick edit builds distinct valid app and connection Cap rules with accurate KB/s conversion");

        if(OperatingSystem.IsWindows())
        {
            using var bw=new Bandwidth(Path.Combine(dir,"History"),new Ledger(Path.Combine(dir,"History")));
            bw.Save(savedApp);
            bw.Save(savedConn);
            check(bw.Limits.Count==2 &&
                bw.Limits.Any(c=>ActivityRuleEditor.IsAppScopeCap(c,edgeExe) && c.Download==kibFrom200KB) &&
                bw.Limits.Any(c=>ActivityRuleEditor.IsExactConnectionCap(c,edgeFlow1) && c.Download==80) &&
                !bw.Limits.Any(c=>c.Path.Equals(otherExe,StringComparison.OrdinalIgnoreCase)),
                "editing app & connection rules writes to shared Bandwidth source of truth without touching unrelated app");

            bw.Remove(savedConn.RuleKey);
            check(bw.Limits.Count==1 && ActivityRuleEditor.IsAppScopeCap(bw.Limits[0],edgeExe),
                "reversing connection rule preserves parent app rule and leaves unrelated traffic untouched");

            bw.Remove(savedApp.RuleKey);
            check(bw.Limits.Count==0,
                "reversing app rule cleanly restores unrestricted state");
        }
    }
}
