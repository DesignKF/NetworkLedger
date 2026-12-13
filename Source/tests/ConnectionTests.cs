using NetworkLedger;
using System.Net;

static class ConnectionTests
{
    public static void Run(string temp,Action<bool,string> check)
    {
        var folder=Path.Combine(temp,"traffic","History");
        var book=new FlowBook(folder);
        var feed=new FlowFeed();
        var now=DateTimeOffset.Now;
        var remote=new SocketKey(@"C:\Example.exe",123,IPAddress.Parse("203.0.113.5"),3389,4567,true);
        var local=remote with{Address=IPAddress.Parse("192.168.0.1"),Port=53,Tcp=false};
        feed.Add(remote,true,0);feed.Add(remote,true,20);feed.Add(remote,false,30);feed.Add(local,false,100);
        feed.Add(local with{Address=IPAddress.Loopback},true,25);
        var changes=book.Record(feed,now);
        check(changes.Count==2 && changes.Single(f=>!f.Local) is {Sent:20,Received:30,Outgoing:true} && changes.Single(f=>f.Local).Received==100,
            "connection aggregation, direction, loopback and scope");
        book.Save();
        check(!new FlowBook(folder).Records.Any(),"no endpoint history saved by default");
        book.Toggle(true);
        check(new FlowBook(folder).Records.Single(x=>!x.Local).Key.Pid==123,"saved connection history reloads");
        var reused=remote with {ProcessCreated=now.UtcDateTime.ToFileTimeUtc()};
        feed.Add(reused,true,42);
        feed.Add(reused with {ProcessCreated=reused.ProcessCreated+1},true,7);
        book.Record(feed,now);
        book.Save();
        var launches=new FlowBook(folder).Records.Where(f=>!f.Local).OrderBy(f=>f.Key.ProcessCreated).ToArray();
        check(launches.Length==3 && launches[0].Key.ProcessCreated==0 && launches[1].Sent==42 && launches[2].Sent==7,
            "same executable, PID and socket stay separate across process launches and reload");
        book.Toggle(false);
        check(!new FlowBook(folder).Records.Any(),"disabling saved history removes the log");
        var threats=new Threats{List=new(["# comment","203.0.113.5","example.invalid"])};
        var alerts=threats.CheckFlows(changes,new(),now).ToList();
        check(alerts.Count==2 && alerts.Any(a=>a.Detail.Contains("3389")) && alerts.Any(a=>a.Title.Contains("Threat")),"RDP and listed address alerts");
        check(!threats.CheckFlows(changes,new(),now.AddMinutes(1)).Any(),"threat cooldown");
        check(threats.List.Match("192.0.2.1",["a.example.invalid."])!=null && threats.List.Match("192.0.2.1",["notexample.invalid"])==null,"DNS suffix boundary");
        var id=Guid.NewGuid();
        var gateway=new NetworkView("Wi-Fi","test","192.168.0.2",24,"192.168.0.1","AA:01:02:03:04:05","",[]);
        check(threats.Gateway(gateway,id,now)==null && threats.Gateway(gateway with{GatewayMac="BB:01:02:03:04:05"},Guid.NewGuid(),now)==null &&
            threats.Gateway(gateway with{GatewayMac="BB:01:02:03:04:05"},id,now)!=null,"gateway changes compare only within one network");
        var sample=new Dictionary<string,Counters>{{remote.App,new(1024,0,0,0)}};
        for(int i=0;i<21;i++) if(threats.Spikes(sample,1,now.AddSeconds(i)).Any()) throw new Exception("false spike");
        sample[remote.App]=new(0,0,99999999,0);
        check(!threats.Spikes(sample,1,now.AddSeconds(21)).Any(),"LAN transfer excluded from internet spikes");
        sample[remote.App]=new(0,9999999,0,0);
        check(threats.Spikes(sample,1,now.AddSeconds(22)).Count()==1,"traffic spike against rolling baseline");
    }
}
