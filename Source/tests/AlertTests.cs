using System.Net;
using NetworkLedger;

static class AlertTests
{
    public static void Run(string temp,Action<bool,string> check)
    {
        string folder=Path.Combine(temp,"alerts","History");
        const string known=@"C:\Apps\browser.exe",first=@"C:\Temp\sync.exe";
        var engine=new NetworkAlerts(folder,[known]);
        var now=DateTimeOffset.UtcNow;
        var connections=new ConnectionFeed();
        var wifi=Guid.NewGuid();
        var ethernet=Guid.NewGuid();
        var profile=wifi;
        IPAddress local=IPAddress.Parse("192.168.1.20");
        List<Alert> Evaluate(DateTimeOffset time,Dictionary<string,Counters> bytes,Dictionary<string,ConnectionBatch> traffic)
            =>engine.Evaluate(time,bytes,traffic,_=>profile);
        connections.Observe(known,IPAddress.Loopback,false);
        check(connections.Drain().Count==0,"loopback is excluded from connection notices");
        connections.Observe(first,IPAddress.Parse("10.1.2.3"),false,source:local);
        connections.Observe(known,IPAddress.Parse("1.1.1.1"),true,source:local);
        check(Evaluate(now,new(){{first,new(0,0,10,0)}},connections.Drain()).Count==0,"LAN and incoming connections do not notify or consume the first internet notice");
        connections.Observe(known,IPAddress.Parse("10.1.2.3"),true);
        connections.Observe(known,IPAddress.Parse("1.1.1.1"),false,443,local);
        connections.Observe(known,IPAddress.Parse("1.1.1.1"),true,443);
        var batch=connections.Drain();
        check(batch[known] is {Incoming:1,Udp:1,Total:2} && batch[known].Remote.Count==1,"UDP deduplication and external-only address counts");
        profile=Guid.Empty;
        check(Evaluate(now,new(),batch).Count==0,"unidentified network stays quiet");
        check(Evaluate(now,new(){{@"C:\Temp\other.exe",new(1,0,0,0)}},new()).Single().Kind==AlertKind.Review,
            "temporary folder review works independently of network identification");
        profile=wifi;
        check(Evaluate(now,new(),batch).Single() is {Kind:AlertKind.Connection,Title:"New connection",Detail:"browser.exe"},"only app name and connection label");
        check(Evaluate(now.AddSeconds(5),new(),batch).Count==0 &&
            Evaluate(now.AddDays(1),new(),batch).Count==0,"same network never repeats on a timer");
        profile=ethernet;
        connections.Observe(known,IPAddress.Parse("1.1.1.1"),false,443,local);
        check(Evaluate(now,new(),connections.Drain()).Single().Kind==AlertKind.Connection,"network change with same UDP peer and DHCP address");
        profile=wifi;
        connections.Sent(known.ToUpperInvariant(),IPAddress.Parse("192.168.1.55"));
        check(Evaluate(now,new(),connections.Drain()).Count==0,"return to network with new IP and different path casing");
        connections.Observe(first,IPAddress.Parse("8.8.8.8"),false,source:local);
        var events=Evaluate(now.AddSeconds(17),new(),connections.Drain());
        check(events.Count==2 && events.Exists(a=>a.Kind==AlertKind.First) && events.Exists(a=>a.Kind==AlertKind.Review),"first connection and temporary folder review");
        engine.Flush();
        var seen=File.ReadAllText(Path.Combine(temp,"alerts","known-apps.json"));
        check(!seen.Contains(first) && !seen.Contains("8.8.8.8") && !seen.Contains(local.ToString()) && !seen.Contains(wifi.ToString("N")),"private network and path fingerprints");
        engine=new NetworkAlerts(folder,[known]);
        connections.Sent(first.ToUpperInvariant(),local);
        check(Evaluate(now,new(){{first.ToUpperInvariant(),new(1,0,0,0)}},connections.Drain()).Count==0 &&
            Evaluate(now,new(),batch).Count==0,"connection identities survive restart");
        engine.SaveOptions(new(UploadMiB:2,Destinations:3,Material:1));
        engine=new NetworkAlerts(folder,[known]);
        check(engine.Options is {UploadMiB:2,Destinations:3,Material:1},"alert settings and backdrop survive restart");
        var mib=new Counters(1048576,0,0,0);
        check(Evaluate(now,new(){{known,mib}},new()).Count==0 &&
            Evaluate(now.AddSeconds(50),new(){{known,mib}},new()).Single().Kind==AlertKind.Review,"rolling upload threshold");
        check(Evaluate(now.AddSeconds(51),new(){{known,mib}},new()).Count==0,"review alert cooldown");
        engine=new NetworkAlerts(folder,[known]);
        Evaluate(now,new(){{known,mib}},new());
        check(Evaluate(now.AddMinutes(1),new(){{known,mib}},new()).Count==0,"old volume expires from rolling window");
        check(Evaluate(now.AddSeconds(61),new(){{"[Unattributed]",mib}},new()).Single().Title.Contains("This PC"),"device-wide uploads include unattributed activity");
        engine=new NetworkAlerts(folder,[known]);
        for(int i=1;i<=3;i++) connections.Observe(known,IPAddress.Parse("8.8.8."+i),false);
        check(Evaluate(now,new(),connections.Drain()).Any(a=>a.Kind==AlertKind.Review && a.Detail.Contains("3 external")),"suspicious destination count");
        engine.SaveOptions(new(false,false,false,false));
        profile=Guid.NewGuid();
        check(Evaluate(now.AddHours(1),new(){{first,new(int.MaxValue,0,0,0)}},batch).Count==0,"muted categories remain silent");
        engine.SaveOptions(new());
        check(Evaluate(now.AddHours(2),new(),batch).Count==0,"no replay of connections after unmuting");
        const string second=@"D:\Other\browser.exe";
        connections.Sent(second,local);
        connections.Sent(second,IPAddress.Parse("2001:db8::1"));
        var both=connections.Drain();
        check(engine.Evaluate(now,new(),both,ip=>ip.Equals(local)?wifi:ethernet).Count==1 &&
            engine.Evaluate(now,new(),both,ip=>ip.Equals(local)?ethernet:wifi).Count==0,
            "same filename in another directory has its own history and simultaneous networks coalesce");
    }
}
