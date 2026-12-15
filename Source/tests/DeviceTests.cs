using NetworkLedger;
using System.Net;
using System.Text;

static class DeviceTests
{
    public static async Task Run(string temp,Action<bool,string> check)
    {
        var router=new NetworkView("Wi-Fi","one","192.168.1.3",24,"192.168.1.1","02:11:22:33:44:01","02:11:22:33:44:03",[]);
        var alice=new Observation("02:00:00:00:00:04","192.168.1.4",false);
        var bob=new Observation("02:00:00:00:00:05","192.168.1.5",true,"Phone",true);
        var book=new DeviceBook();
        var now=DateTimeOffset.UtcNow.AddMinutes(-12);
        check(LocalNetwork.Mac("aa-00-00-00-00-01")=="AA:00:00:00:00:01" && LocalNetwork.Mac("ff:ff:ff:ff:ff:ff")=="" &&
            LocalNetwork.Mac("01:02:03:04:05:06")=="" && LocalNetwork.Mac("bad")=="","validate unicast hardware addresses");
        var baseline=book.Update(router,[alice,alice,new(router.GatewayMac,router.Gateway,true),new(router.LocalMac,router.Address,true),
            new("02:00:00:00:00:06","192.168.2.1",true)],now);
        check(baseline.Count==0 && book.Clients.Count==1 && book.Clients.Single().LastConfirmed==null,"baseline excludes router, this PC, duplicates and off-network devices");
        check(book.Update(router,[bob,alice],now).Single().Mac==bob.Mac && book.Clients.Count==2,"only newly observed clients trigger alerts");
        var confirmed=book.Update(router,[alice with {Ip="192.168.1.27",Reachable=true}],now.AddMinutes(2));
        check(confirmed.Single().Mac==alice.Mac,"a cached baseline device alerts on first confirmed activity");
        var target=book.Clients.First();
        book.Update(router,[],now.AddMinutes(3));
        book.Update(router,[alice with {Ip="192.168.1.27",Reachable=true}],now.AddMinutes(6));
        check(book.Returns.Single()==target,"returning device after a quiet period");
        check(target.Ip=="192.168.1.27" && target.Events.Select(e=>e.Kind).SequenceEqual(["Seen again","First seen","IP change","Cached entry"]) && !book.Clients.Last().Recent,"address changes and missing clients stay distinct");
        check(!book.Notify && book.History(target).Any(e=>e.Kind=="Recording gap") &&
            book.Clients.Last().Connection=="Offline","gaps and missed observations report Offline cleanly");
        var changed=alice with {Mac="02:10:10:10:10:10",Reachable=true,Ip=target.Ip};
        book.Update(router,[changed],now.AddMinutes(7));
        check(book.Clients.Count==3 && book.Clients.Last().Mac==changed.Mac,"private MAC rotation creates a separate identity at the same IP");
        book.Gap(now.AddMinutes(8),"PC sleep");
        target.Trusted=true;target.Label="Test PC";
        var file=Path.Combine(temp,"devices.json");
        book.Save(file);
        var reloaded=DeviceBook.Load(file);
        check(reloaded.Gaps.First().Text.Contains("PC sleep") && reloaded.Clients.First().Events.Any(e=>e.Kind=="IP change"),
            "timeline IP and sleep events survive restart");
        check(reloaded.Clients.First() is {Label:"Test PC",Trusted:true,Recent:false} &&
            reloaded.Update(router,[alice,bob],now.AddMinutes(3)).Count==0,"saved labels persist without stale online claims or duplicate alerts");
        check(router.Key!=(router with {GatewayMac=alice.Mac}).Key && (router with {GatewayMac=""}).Key=="","trust isolated by router, no empty identity");
        reloaded.RetentionDays=7;
        reloaded.Prune(now.AddDays(10));
        check(reloaded.Gaps.Count==0 && reloaded.Clients.All(c=>c.Events.Count==0) && reloaded.Clients.First().Label=="Test PC","retention preserves aliases");
        string pasted="Printer 192.168.1.9 02-33-44-55-66-aa\n192.168.1.9 02:33:44:55:66:AA\n192.168.1.1 02:11:22:33:44:01\n192.168.2.100 02:33:44:55:66:AA";
        check(reloaded.Import(router,pasted,now)==1 && reloaded.Clients.Last() is {Recent:false,LastConfirmed:null},"manual client list import deduplicates and never asserts presence");
        var imported=reloaded.Clients.Last();
        check(imported.Detected=="Printer" && imported.TypeLabel=="Printer","imported name suggests a clean type label");
        imported.Label="My device";
        imported.CustomType="Camera";
        check(reloaded.Import(router,"Living room TV,192.168.1.9,02:33:44:55:66:AA",now)==1 &&
            imported.Detected=="Living room TV" && imported.Display=="My device" && imported.DeviceType=="Camera (yours)",
            "router list enriches a known MAC while preserving name and type overrides");
        imported.CustomType="";
        check(imported.TypeLabel=="TV" && imported.Icon!="","automatic type and icon resume");
        check(reloaded.Import(router,"Name,IP,MAC,Device type,Manufacturer,Model\n\"Den, left\",192.168.1.9,02:33:44:55:66:AA,Speaker,Example,Audio 10",now)==1 &&
            imported is {Label:"My device",ImportedName:"Den, left",TypeLabel:"Speaker",Manufacturer:"Example",Model:"Audio 10",Recent:false},
            "router table imports named columns and quoted values without claiming an active device");
        var fresh=new DeviceBook();
        fresh.Update(router,[alice with {Reachable=true}],now);
        var pc=fresh.Clients.Single();
        pc.WindowsHint="DESKTOP-JO";
        pc.HintSource="Windows DNS cache";
        check(pc.TypeLabel=="Desktop" && pc.Display=="DESKTOP-JO" && pc.Connection=="Online","local name, Desktop type, and Online status");
        pc.AccessState="Blocked";
        check(pc.Connection=="Blocked","AccessState overrides pill status to Blocked");
        pc.AccessState="";
        fresh.Update(router,[alice with {Reachable=true,Ip="192.168.1.72"}],now.AddSeconds(10));
        check(pc.TypeLabel=="Device" && pc.Display.Contains("000004") && !pc.Display.Contains("Local MAC"),"IP change drops transient hints and uses friendly Private Wi-Fi label");
        fresh.Update(router,[alice with {Mac="02:00:00:00:00:0A",Ip=pc.Ip,Reachable=true}],now.AddSeconds(15));
        check(fresh.Clients.Count==2 && fresh.Clients.Last().Display!=pc.Display,"private MAC labels remain separate");
        check(Client.CleanVendor("Samsung Electronics Co.,Ltd")=="Samsung" &&
            Client.CleanVendor("Hewlett-Packard")=="HP" &&
            Client.InferType("","Brother Industries")=="Printer" &&
            Client.InferType("Dell OptiPlex 7010","Dell")=="Desktop" &&
            Client.InferType("Lenovo ThinkPad T14","Lenovo")=="Laptop","vendor cleaning and device type inference work cleanly");
        File.WriteAllText(file,"""
            {"Initialized":true,"Notify":true,"Clients":[{"Mac":"02:00:00:00:00:04","Ip":"192.168.1.4","Label":"Legacy",
            "Trusted":true,"RouterName":"Desk","First":"2025-01-01T01:00:00Z","LastConfirmed":"2025-01-02T01:00:00Z",
            "Events":[{"Time":"2025-01-01T01:00:00Z","Text":"First observed · 192.168.1.4"}]}]}
            """);
        var legacy=DeviceBook.Load(file);
        legacy.Update(router,[alice with {Reachable=true}],now);
        legacy.Save(file);
        var migrated=DeviceBook.Load(file);
        check(migrated.Notify && migrated.Clients.Single() is {Label:"Legacy",Trusted:true,RouterName:"Desk"} &&
            migrated.Clients.Single().Events.Last().Text.StartsWith("First observed"),"3.2 names, trust, preferences and activity survive upgrade");
        File.WriteAllText(file,"{bad");
        try{DeviceBook.Load(file);throw new Exception("Corrupt history accepted");}
        catch(System.Text.Json.JsonException){check(File.ReadAllText(file)=="{bad","unreadable device history retained");}

        using var fake=new FakeRouter();
        using var api=new RouterLink("https://home.test","test-token",fake);
        var listing=await api.Read();
        check(listing.Devices.Count==1 && listing.Devices[0].Mac==alice.Mac && listing.Switches.Count==1,"only router trackers with MAC and IP are imported");
        var normal=new SwitchBinding("switch.test_access",true);
        await api.Set(normal,false,()=>true);
        check(fake.State=="off" && fake.Writes==1,"pause sends turn_off and checks state");
        await api.Set(normal,true,()=>true);
        check(fake.State=="on" && fake.Writes==2,"resume sends turn_on and checks state");
        await api.Set(normal with {OnAllows=false},true,()=>true);
        check(fake.State=="off","inverted block switch supported");
        try{await api.Set(normal,true,()=>false);throw new Exception("Network change ignored");}
        catch(InvalidOperationException){check(fake.Writes==3,"router change prevents sending a command");}
        try{await api.Set(new("switch.bad/path",true),true,()=>true);throw new Exception("Invalid switch accepted");}
        catch(InvalidOperationException){check(fake.Writes==3,"reject invalid device switches");}
        fake.FailVerify=true;
        try{await api.Set(normal,true,()=>true);throw new Exception("Unconfirmed response accepted");}
        catch(InvalidOperationException){check(fake.Writes==4,"unavailable state never confirms access");}
        try{using var bad=new RouterLink("http://home.test","dummy");throw new Exception("Unsecured address accepted");}
        catch(ArgumentException){check(true,"reject cleartext remote token transport");}

        // NetworkView.WifiName / LastSeenWifi / LastSeenNetwork tests
        var home5g=new NetworkView("Wi-Fi","wifi-1","192.168.10.2",24,"192.168.10.1","02:aa:bb:cc:dd:01","02:aa:bb:cc:dd:02",[],"Home_5G");
        check(home5g.DisplayName=="Home_5G" && home5g.Label=="Home_5G   ·   192.168.10.1","NetworkView DisplayName and Label prefer WifiName");
        var wifiBook=new DeviceBook();
        var cachedObs=new Observation("02:44:55:66:77:01","192.168.10.20",false);
        var liveObs=new Observation("02:44:55:66:77:02","192.168.10.21",true,"Desk PC",true);
        wifiBook.Update(home5g,[cachedObs,liveObs],now);
        var cachedClient=wifiBook.Clients.Single(c=>c.Mac==cachedObs.Mac);
        var liveClient=wifiBook.Clients.Single(c=>c.Mac==liveObs.Mac);
        check(cachedClient.LastSeenNetwork=="" && liveClient.LastSeenWifi=="Home_5G" && liveClient.LastSeenNetwork=="Home_5G" &&
            liveClient.Matches("Home_5G"),"LastSeenWifi tracks confirmed sightings only and supports search");
        var home24g=home5g with {WifiName="Home_2.4G"};
        var liveObs2=new Observation("02:44:55:66:77:03","192.168.10.22",true,"Phone",true);
        wifiBook.Update(home24g,[liveObs2],now.AddMinutes(1));
        var phoneClient=wifiBook.Clients.Single(c=>c.Mac==liveObs2.Mac);
        check(liveClient.LastSeenNetwork=="Home_5G" && phoneClient.LastSeenNetwork=="Home_2.4G","devices remember their individual last seen Wi-Fi");
        string wifiFile=Path.Combine(temp,"devices-wifi.json");
        wifiBook.Save(wifiFile);
        var reloadedWifi=DeviceBook.Load(wifiFile);
        check(reloadedWifi.WifiName=="Home_2.4G" &&
            reloadedWifi.Clients.Single(c=>c.Mac==liveObs.Mac).LastSeenNetwork=="Home_5G" &&
            reloadedWifi.Clients.Single(c=>c.Mac==cachedObs.Mac).LastSeenNetwork=="",
            "WifiName and LastSeenWifi survive Save and Load");
        reloadedWifi.Import(home24g,"Printer 192.168.10.30 02:44:55:66:77:04",now);
        check(reloadedWifi.Clients.Last().LastSeenNetwork=="","unconfirmed imported device reports empty LastSeenNetwork");
        File.WriteAllText(wifiFile,"""
            {"Initialized":true,"NetworkName":"LegacyWiFi   ·   192.168.1.1","Clients":[{"Mac":"02:00:00:00:00:04","Ip":"192.168.1.4","Label":"OldDevice",
            "First":"2025-01-01T01:00:00Z","LastConfirmed":"2025-01-02T01:00:00Z","Events":[]}]}
            """);
        var oldBook=DeviceBook.Load(wifiFile);
        check(oldBook.Clients.Single().LastSeenNetwork=="LegacyWiFi","legacy DeviceBook JSON without LastSeenWifi falls back gracefully");
    }

    sealed class FakeRouter:HttpMessageHandler
    {
        public int Writes;
        public string State="on";
        public bool FailVerify;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancellation)
        {
            if(req.Headers.Authorization?.ToString()!="Bearer test-token") throw new Exception("Missing session token");
            var path=req.RequestUri!.AbsolutePath;
            string result;
            if(path=="/api/states") result="""
              [{"entity_id":"device_tracker.mobile","state":"home","attributes":{"mac":"02:00:00:00:00:04","ip":"192.168.1.4","source_type":"router"}},
               {"entity_id":"device_tracker.gps","state":"home","attributes":{"source_type":"gps"}},
               {"entity_id":"switch.test_access","state":"on","attributes":{"friendly_name":"Test PC internet"}}]
              """;
            else if(path=="/api/states/switch.test_access") result="{\"entity_id\":\"switch.test_access\",\"state\":\""+State+"\"}";
            else
            {
                if(req.Method!=HttpMethod.Post || await req.Content!.ReadAsStringAsync(cancellation)!="{\"entity_id\":\"switch.test_access\"}")
                    throw new Exception("Wrong target");
                Writes++;
                State=FailVerify?"unavailable":path switch
                {
                    "/api/services/switch/turn_on"=>"on",
                    "/api/services/switch/turn_off"=>"off",
                    _=>throw new Exception("Unexpected operation")
                };
                result="[]";
            }
            return new(HttpStatusCode.OK){Content=new StringContent(result,Encoding.UTF8,"application/json")};
        }
    }
}
