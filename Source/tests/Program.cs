using System.Net;
using NetworkLedger;

static void Check(bool ok,string name)
{
    if (!ok) throw new Exception("FAIL: "+name);
    Console.WriteLine("PASS: "+name);
}
var temp=Path.Combine(Path.GetTempPath(),"NetworkLedger-tests-"+Guid.NewGuid().ToString("N"));
var first=new DateOnly(2026,8,12);
var current=first.AddMonths(4);
const string app=@"C:\Program Files\Sample\browser.exe";
const string other=@"D:\Apps\sample.exe";
try
{
    var packed=Placement.Overview(900);
    var corner=packed[4].Adjust(4,111,32,1,1,false);
    var constrained=packed[4].Constrain(4,corner,packed,true);
    Check(constrained.Width==1011 && constrained.Height==252 && constrained.Fits(4,packed),"width grows against constrained bottom");
    var anchored=packed[4].Adjust(4,55,24,-1,-1,false);
    Check(anchored.Right==900 && anchored.Bottom==246 && anchored.Width==845 && anchored.Height==222,"opposite edges remain fixed");
    for(int id=0;id<7;id++)
    {
        var minimum=packed[id].Adjust(id,-9999,-9999,1,1,false);
        Check(minimum.Width==Placement.MinWidth(id) && minimum.Height==Placement.MinHeight(id) && minimum.Fits(id,packed),
            "widget-specific compact minimum "+id);
    }
    var ledger=new Ledger(temp);
    foreach(double width in new[]{410d,680,950,1920,3840})
    {
        var board=Placement.Overview(width);
        Check(Placement.Valid(board) && board[4].Y==0 && board[6].Width==board[4].Width &&
            board[5].Height>board[1].Height,"landscape charts and tall applications at "+width);
        var legacy=Placement.Migrate(width,[4,0,2,3,1,5],[1,2,1,1,4,2],[94,146,190,125,312,260]);
        Check(Placement.Valid(legacy) && legacy[4].Y==0 && legacy[1].Height==146,"independent legacy heights");
        var before=board.ToArray();
        Check(!board[4].Change(4,0,40,true,false).Fits(4,board),"collision rejected");
        var resized=board[5].Change(5,-13,73,true,false);
        Check(resized.Fits(5,board) && resized.Height==509 && resized.Width==board[5].Width-13 &&
            board.SequenceEqual(before),"independent unsnapped resize");
        Check(board[5].Change(5,0,73,true,true).Height==512,"optional eight-unit snap");
        Check(board[3].Change(3,0,200,false,false).Fits(3,board),"move to free space");
        Check(System.Text.Json.JsonSerializer.Deserialize<Placement[]>(System.Text.Json.JsonSerializer.Serialize(board))!
            .SequenceEqual(board),"placement round trip");
    }
    await SharingRepairTests.Run(Check);
    await DeviceTests.Run(temp,Check);
    AlertTests.Run(temp,Check);
    ConnectionTests.Run(temp,Check);
    await VirusTotalTests.Run(temp,Check);
    await UpdateTests.Run(temp,Check);
    ActivityTests.Run(temp,Check);
    LedgerAdvancedTests.Run(temp,Check);
    RuleEngineTests.Run(temp,Check);
    await RouterProviderTests.Run(Check);
    SecurityAndDiscoveryTests.Run(temp,Check);
    await NetworkToolsTests.Run(temp,Check);
    SetupPayloadTests.Run(temp,Check);
    Check(ledger.Read(first,current).Count==0,"blank history starts empty");
    ledger.Add(first,app,312,true,false);
    ledger.Add(current,app,2048,false,false);
    ledger.Add(current,app.ToUpperInvariant(),1024,true,true);
    ledger.Add(current,other,256,false,true);
    ledger.Add(current,other,0,true,true);
    Check(ledger.Read(current,current)[app].Sent(Scope.All)==1024,"live totals merge path casing");
    ledger.Save();
    ledger.Save();
    var reload=new Ledger(temp);
    var count=reload.Read(first,current)[app];
    Check(count.Sent(Scope.All)==1336 && count.Received(Scope.All)==2048,"four months aggregate across restart without double count");
    Check(count.Sent(Scope.External)==312 && count.Received(Scope.Local)==0,"outbound/remote and inbound/local scopes stay separate");
    Check(reload.Read(current,current)[app].Sent(Scope.External)==0,"date bound excludes older daily bucket");
    Parallel.For(0,1000,_=>reload.Add(current,other,5,true,false));
    reload.Save();
    Check(new Ledger(temp).Read(current,current)[other].Sent(Scope.All)==5000,"concurrent updates persist once");
    Check(reload.TakeInterval()[other].ExternalUp==5000 && reload.TakeInterval().Count==0,"live samples exclude saved history and are drained once");
    var meter=new Meter();
    reload.Add(current,app,8000,false,false);
    reload.Add(current,app,500,true,true);
    reload.Add(current.AddDays(1),other,400,true,false);
    reload.Save();
    meter.Record(DateTime.UtcNow,reload.TakeInterval(),2);
    Check(meter.Latest!.Rate(Scope.All)==new Traffic(4000,450) && meter.Rate(app.ToUpperInvariant(),Scope.External)==new Traffic(4000,0),"rates account for elapsed time and midnight");
    Check(reload.Read(current,current)[app].ExternalDown==10048 && reload.Read(current,current)[other].ExternalUp==5000,"cached range includes updates once and excludes tomorrow");
    var days=reload.Days(first,current,app.ToUpperInvariant());
    Check(days.Count==2 && days[current].ExternalDown==10048 && days[first].ExternalUp==312,"per-app daily history across restart");
    Check(Statistics.Trend(reload.Days(first,current.AddDays(1)),Scope.External,true)[new DateOnly(2026,12,1)]==new Traffic(10048,5400),"monthly external rollup");
    var leap=new DateOnly(2024,3,1);
    Check(Statistics.Dates(Period.PreviousMonth,leap)==(new DateOnly(2024,2,1),new DateOnly(2024,2,29)),"leap month boundaries");
    var rows=new Entry[]{new(app,new(4000,50),default,0),new(other,new(50,3000),new(40,10),3),new("idle",default,default,1)};
    Check(Statistics.Rank(rows,Ranking.Total,true)[0].Key==app && Statistics.Rank(rows,Ranking.Up,true)[0].Key==other,"numeric ranking");
    Check(Statistics.Rank(rows,Ranking.Speed,true,"SAMPLE",true).Single().Key==other && Statistics.Rank(rows,Ranking.Rules,true,rulesOnly:true).Count==2,"active and managed filters preserve idle blocks");
    const long gib=1073741824L;
    var budget=new Budget(2);
    Check(!budget.Due(gib,current) && budget.Due(gib*2,current),"threshold is inclusive");
    budget=budget with { LastAlert=Budget.Month(current) };
    Check(!budget.Due(3*gib,current) && budget.Due(2*gib,current.AddMonths(1)) && !new Budget().Due(gib,current),"alert fires once per month, disabled by default");
    var history=Path.Combine(temp,"2026-12-12.json");
    File.WriteAllText(history,"{oops");
    var damaged=new Ledger(temp);
    Check(damaged.Read(first,current).Count==1 && damaged.UnreadableFiles==1,"damaged day does not hide earlier history");
    damaged.Add(current,app,1,true,true);
    damaged.Add(current.AddDays(2),app,700,true,true);
    try { damaged.Save(); throw new Exception("FAIL: corrupt data overwritten"); }
    catch(IOException) { Check(File.ReadAllText(history)=="{oops","corrupt data protected"); }
    Check(new Ledger(temp).Read(current.AddDays(2),current.AddDays(2))[app].LocalUp==700,"a damaged day cannot prevent saving later days");
    foreach(var ip in new[]{"127.0.0.1","192.168.0.1","10.0.0.12","172.16.0.1","100.64.1.1","::1","::ffff:192.168.1.1","fe80::1","fd00::1","ff02::1"})
        Check(Usage.IsLocal(IPAddress.Parse(ip)),"local "+ip);
    foreach(var ip in new[]{"1.1.1.1","172.32.0.1","100.128.0.1","2606:4700:4700::1111"})
        Check(!Usage.IsLocal(IPAddress.Parse(ip)),"external "+ip);
    Check(Usage.Csv("one,\"two\"")=="\"one,\"\"two\"\"\"" && Usage.Csv("=1+1")=="\"'=1+1\"","CSV quotes and neutralises formulas");
    Check(Usage.Size(1024)=="1 KiB","byte units");
    Check(Usage.LooksLikeExe(app) && !Usage.LooksLikeExe(@"C:\foo.dll") && !Usage.LooksLikeExe("[Unattributed]"),"selectable programs use absolute exe paths");
    Check(Usage.RuleName(app,true)==Usage.RuleName(app.ToUpperInvariant(),true) && Usage.RuleName(app,true)!=Usage.RuleName(app,false) && Usage.RuleName(app,true)!=Usage.RuleName(other,true),"rule identifiers isolate path and direction");
    var years=Path.Combine(temp,"years");
    var archive=new Ledger(years);
    var beginning=new DateOnly(2020,1,1);
    for(var day=beginning;day<=current;day=day.AddDays(7))
    {
        archive.Add(day,app,1_500_000_000,false,false);
        archive.Add(day,other,700_000_000,true,true);
    }
    archive.Save();
    var restored=new Ledger(years);
    long weeks=(current.DayNumber-beginning.DayNumber)/7+1;
    var all=restored.Read(DateOnly.MinValue,current);
    Check(all[app].ExternalDown==weeks*1_500_000_000 && all[other].LocalUp==weeks*700_000_000,"seven calendar years of weekly records survive restart above 32-bit totals");
    Check(Statistics.Trend(restored.Days(beginning,current),Scope.All,true).Values.Sum(t=>t.Total)==weeks*2_200_000_000,"monthly charts reconcile with all-time application totals");
    var port1=new AppPort(true,false,11000);
    var port2=new AppPort(false,true,12000);
    var owners=new Dictionary<AppPort,HashSet<int>>{[port1]=[101,102],[port2]=[101,103]};
    var paths=new Dictionary<int,string>{[101]=app,[102]=app.ToUpperInvariant(),[103]=other};
    Check(PortOwners.Unique(owners,paths,app).Single()==port1,"combine same-exe processes and exclude shared ports");
    paths.Remove(102);
    Check(!PortOwners.Unique(owners,paths,app).Any(),"skip ports with unresolved owners");
    var receive=new Pacer();
    var send=new Pacer();
    Check(receive.WaitMilliseconds(1024,2,0)==500 && send.WaitMilliseconds(1024,4,0)==250,"separate upload and download scheduling");
    Check(receive.WaitMilliseconds(1024,2,501)==499 && send.WaitMilliseconds(1024,4,270)==234,"pacing handles scheduler drift with a bounded burst");
}
finally { if(Directory.Exists(temp)) Directory.Delete(temp,true); }
