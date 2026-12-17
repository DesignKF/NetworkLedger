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
            imported.Detected=="Living room TV" && imported.Display=="My device" && imported.DeviceType=="Camera (Set by you)",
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
        check(pc.TypeLabel=="Unknown" && pc.Display=="Unnamed device" && pc.ModelDisplay=="Unknown","IP change drops transient hints and falls back honestly to Unnamed device / Unknown");
        fresh.Update(router,[alice with {Mac="02:00:00:00:00:0A",Ip=pc.Ip,Reachable=true}],now.AddSeconds(15));
        check(fresh.Clients.Count==2 && fresh.Clients.Last().Mac!=pc.Mac && fresh.ChangedIps.Contains(pc.Ip),"private MAC rotation creates a separate identity and flags IP ownership change");
        check(Client.CleanVendor("Samsung Electronics Co.,Ltd")=="Samsung" &&
            Client.CleanVendor("Hewlett-Packard")=="HP" &&
            Client.InferType("","Brother Industries")=="" &&
            Client.InferType("","Apple Inc.")=="" &&
            Client.InferType("Dell OptiPlex 7010","Dell")=="Desktop" &&
            Client.InferType("Lenovo ThinkPad T14","Lenovo")=="Laptop","vendor cleaning works and vendor-only evidence does not guess device type");
        File.WriteAllText(file,"""
            {"Initialized":true,"Notify":true,"Clients":[{"Mac":"02:00:00:00:00:04","Ip":"192.168.1.4","Label":"Legacy",
            "Trusted":true,"RouterName":"Desk","Model":"OptiPlex 7010","ReportedType":"Desktop","First":"2025-01-01T01:00:00Z","LastConfirmed":"2025-01-02T01:00:00Z",
            "Events":[{"Time":"2025-01-01T01:00:00Z","Text":"First observed · 192.168.1.4"}]}]}
            """);
        var legacy=DeviceBook.Load(file);
        var legacyClient=legacy.Clients.Single();
        check(legacyClient.NameIdentity.Source==Client.SourceUser &&
            legacyClient.TypeIdentity.Value=="Desktop" && legacyClient.TypeIdentity.IsLegacyMissingSource && legacyClient.TypeIdentity.Reason.Contains("Older record") &&
            legacyClient.ModelIdentity.Value=="OptiPlex 7010" && legacyClient.ModelIdentity.IsLegacyMissingSource && legacyClient.ModelIdentity.Reason.Contains("Older record"),
            "older records without source metadata report missing source info honestly");
        legacy.Update(router,[alice with {Reachable=true}],now);
        legacy.Save(file);
        var migrated=DeviceBook.Load(file);
        check(migrated.Notify && migrated.Clients.Single() is {Label:"Legacy",Trusted:true,RouterName:"Desk"} &&
            migrated.Clients.Single().Events.Last().Text.StartsWith("First observed"),"3.2 names, trust, preferences and activity survive upgrade");
        File.WriteAllText(file,"{bad");
        try{DeviceBook.Load(file);throw new Exception("Corrupt history accepted");}
        catch(System.Text.Json.JsonException){check(File.ReadAllText(file)=="{bad","unreadable device history retained");}

        // Name fallback order (Label -> detected friendly name -> hostname -> Unnamed device; never model or IP)
        {
            var idBook=new DeviceBook();
            var devObs=new Observation("02:55:66:77:88:01","192.168.1.88",true);
            idBook.Update(router,[devObs],now);
            var dev=idBook.Clients.Single();
            check(dev.Display=="Unnamed device" && dev.TypeLabel=="Unknown" && dev.ModelDisplay=="Unknown" &&
                dev.NameIdentity.Source==Client.SourceUnknown && dev.TypeIdentity.Source==Client.SourceUnknown && dev.ModelIdentity.Source==Client.SourceUnknown,
                "unidentified device uses Unnamed device and Unknown with Unknown sources");

            // Model alone must NEVER be used as device name; vendor alone must NEVER be used as exact model or type
            dev.Manufacturer="Apple Inc.";
            check(dev.Display=="Unnamed device" && dev.TypeLabel=="Unknown" && dev.ModelDisplay=="Unknown" &&
                dev.ModelIdentity.Reason.Contains("manufacturer",StringComparison.OrdinalIgnoreCase),
                "vendor-only evidence never fabricates exact model or type");

            dev.ApplyDetectedEvidence(model:"iPhone 16 Pro",modelSource:Client.SourceDevice,modelReason:"mDNS advertisement",persist:true);
            check(dev.ModelDisplay=="iPhone 16 Pro" && dev.Display=="Unnamed device" && dev.TypeLabel=="Mobile" &&
                dev.TypeIdentity.Source==Client.SourceDevice,
                "exact model never becomes device name and derives supported Mobile type");

            // Hostname used when no friendly name exists
            dev.ApplyDetectedEvidence(hostname:"johns-iphone.local",hostnameSource:Client.SourceDevice,hostnameReason:"mDNS hostname",persist:true);
            check(dev.Display=="johns-iphone.local" && dev.NameIdentity.Source==Client.SourceDevice,"hostname used when no friendly name is set");

            // IP address is rejected as a name
            dev.ApplyDetectedEvidence(friendlyName:"192.168.1.88",friendlySource:Client.SourceDevice,friendlyReason:"UPnP device description",persist:true);
            check(dev.Display=="johns-iphone.local","IP address is never used as a device name");

            // Detected friendly name beats hostname
            dev.ApplyDetectedEvidence(friendlyName:"John's iPhone",friendlySource:Client.SourceDevice,friendlyReason:"mDNS advertisement",persist:true);
            check(dev.Display=="John's iPhone" && dev.NameIdentity.Source==Client.SourceDevice,"detected friendly name beats hostname");

            // Saved friendly name (Label) beats detected friendly name
            dev.Label="Work Phone";
            check(dev.Display=="Work Phone" && dev.NameIdentity.Source==Client.SourceUser && dev.NameIdentity.DetectedValue=="John's iPhone",
                "saved friendly name beats detected friendly name and preserves detected value");
        }

        // Device-reported vs inferred & conflicting evidence
        {
            var conflictBook=new DeviceBook();
            var obs=new Observation("02:55:66:77:88:02","192.168.1.89",true,"tv-1234",true,"Streaming","Sony","Sony");
            conflictBook.Update(router,[obs],now);
            var tv=conflictBook.Clients.Single();
            // Vendor-only Model="Sony" from router must be rejected!
            check(tv.ModelDisplay=="Unknown" && tv.Display=="tv-1234" && tv.NameIdentity.Source==Client.SourceLocalService &&
                tv.TypeLabel=="Streaming" && tv.TypeIdentity.Source==Client.SourceLocalService,
                "router vendor-only model rejected and router link labeled Inferred from a local service");

            // Explicit device-reported UPnP identity beats weaker local service / router inference
            tv.ApplyDetectedEvidence(
                friendlyName:"Living Room BRAVIA",friendlySource:Client.SourceDevice,friendlyReason:"UPnP device description",
                model:"BRAVIA XR-65A80L",modelSource:Client.SourceDevice,modelReason:"UPnP device description",
                deviceType:"TV",typeSource:Client.SourceDevice,typeReason:"UPnP device description",
                manufacturer:"Sony Corporation",persist:true);
            check(tv.Display=="Living Room BRAVIA" && tv.NameIdentity.Source==Client.SourceDevice &&
                tv.TypeLabel=="TV" && tv.TypeIdentity.Source==Client.SourceDevice &&
                tv.ModelDisplay=="BRAVIA XR-65A80L" && tv.ModelIdentity.Source==Client.SourceDevice,
                "explicit device-reported identity overrides weaker inferred router/service identity");

            // A later weaker local service hint must NOT overwrite stronger device-reported identity
            tv.ApplyDetectedEvidence(
                friendlyName:"generic-cast",friendlySource:Client.SourceLocalService,friendlyReason:"Windows DNS cache",
                deviceType:"Streaming",typeSource:Client.SourceLocalService,typeReason:"Local service port",
                model:"Generic Cast",modelSource:Client.SourceLocalService,modelReason:"Local service port",
                persist:true);
            check(tv.Display=="Living Room BRAVIA" && tv.TypeLabel=="TV" && tv.ModelDisplay=="BRAVIA XR-65A80L",
                "weaker local service evidence does not overwrite device-reported identity");

            // Reliable MAC-bound identity survives going offline and restarts; different MAC reusing IP gets clean identity
            conflictBook.Update(router,[],now.AddMinutes(5));
            check(!tv.Recent && tv.Connection=="Offline" && tv.Display=="Living Room BRAVIA" && tv.TypeLabel=="TV" && tv.ModelDisplay=="BRAVIA XR-65A80L",
                "offline device retains reliable MAC-bound friendly name, type, and exact model");

            var newMacSameIp=new Observation("02:55:66:77:88:99","192.168.1.89",true);
            conflictBook.Update(router,[newMacSameIp],now.AddMinutes(6));
            var intruder=conflictBook.Clients.Single(c=>c.Mac==newMacSameIp.Mac);
            check(conflictBook.ChangedIps.Contains("192.168.1.89") &&
                intruder.Display=="Unnamed device" && intruder.TypeLabel=="Unknown" && intruder.ModelDisplay=="Unknown" &&
                tv.Display=="Living Room BRAVIA" && tv.ModelDisplay=="BRAVIA XR-65A80L",
                "different device reusing an IP never inherits the previous device's identity");
        }

        // Independent manual Type and Model overrides, persistence across rescans/restarts, background detection underneath, independent reset
        {
            var ovBook=new DeviceBook();
            var ovObs=new Observation("02:66:77:88:99:01","192.168.1.95",true);
            ovBook.Update(router,[ovObs],now);
            var d=ovBook.Clients.Single();
            d.Label="Studio Box";
            d.Trusted=true;
            int eventCountBefore=d.Events.Count;

            // Edit Type and Model independently even when detected is Unknown
            d.CustomType="Server";
            d.CustomModel="Intel NUC 13 Pro";
            check(d.TypeLabel=="Server" && d.TypeIdentity.Source==Client.SourceUser && d.TypeIdentity.DetectedValue=="Unknown" &&
                d.ModelDisplay=="Intel NUC 13 Pro" && d.ModelIdentity.Source==Client.SourceUser && d.ModelIdentity.DetectedValue=="Unknown" &&
                d.Label=="Studio Box" && d.Trusted && d.Events.Count==eventCountBefore,
                "manual Type and Model overrides work from Unknown without altering name, trust, or history");

            // Background detection updates underlying detected values without overwriting user edits
            d.ApplyDetectedEvidence(
                model:"OptiPlex Micro 7010",modelSource:Client.SourceDevice,modelReason:"UPnP device description",
                deviceType:"Desktop",typeSource:Client.SourceDevice,typeReason:"UPnP device description",
                persist:true);
            check(d.TypeLabel=="Server" && d.TypeIdentity.Source==Client.SourceUser && d.TypeIdentity.DetectedValue=="Desktop" &&
                d.ModelDisplay=="Intel NUC 13 Pro" && d.ModelIdentity.Source==Client.SourceUser && d.ModelIdentity.DetectedValue=="OptiPlex Micro 7010",
                "background detection updates detected values underneath without overwriting manual edits");

            // Rescan + restart preserve both overrides keyed by MAC (even after IP change!)
            ovBook.Update(router,[ovObs with {Ip="192.168.1.195"}],now.AddMinutes(2));
            string ovFile=Path.Combine(temp,"devices-overrides.json");
            ovBook.Save(ovFile);
            var ovReloaded=DeviceBook.Load(ovFile);
            var d2=ovReloaded.Clients.Single();
            check(d2.CustomType=="Server" && d2.CustomModel=="Intel NUC 13 Pro" &&
                d2.TypeLabel=="Server" && d2.ModelDisplay=="Intel NUC 13 Pro" &&
                d2.Label=="Studio Box" && d2.Trusted,
                "manual Type and Model overrides persist by MAC across IP change, rescan, and restart");

            // Resetting Type removes ONLY Type override, reveals latest detected Type, and leaves Model override intact
            int eventsAfterReload=d2.Events.Count;
            d2.CustomType="";
            check(d2.TypeLabel=="Desktop" && d2.TypeIdentity.Source==Client.SourceDevice &&
                d2.ModelDisplay=="Intel NUC 13 Pro" && d2.ModelIdentity.Source==Client.SourceUser &&
                d2.Label=="Studio Box" && d2.Trusted && d2.Events.Count==eventsAfterReload,
                "resetting Type reveals latest detected value while preserving Model override, name, trust, and history");

            // Resetting Model removes ONLY Model override and reveals latest detected Model
            d2.CustomModel="";
            check(d2.ModelDisplay=="OptiPlex Micro 7010" && d2.ModelIdentity.Source==Client.SourceDevice &&
                d2.TypeLabel=="Desktop" && d2.Label=="Studio Box" && d2.Trusted && d2.Events.Count==eventsAfterReload,
                "resetting Model reveals latest detected value without altering name, trust, or history");
        }

        // LanDiscoveryCache scopes by (NetworkKey, Mac, Ip) and invalidates on IP reuse
        {
            var cache=new LanDiscoveryCache();
            var h=new LanHint("192.168.1.40",FriendlyName:"Office Printer",Model:"LaserJet M404",DeviceType:"Printer",Source:"UPnP");
            cache.Set("net1","02:AA:BB:CC:DD:01","192.168.1.40",h,now);
            check(cache.TryGet("net1","02:AA:BB:CC:DD:01","192.168.1.40",now.AddMinutes(1),out var hit) && hit?.Model=="LaserJet M404",
                "LanDiscoveryCache returns cached hint for same (Network, MAC, IP)");
            check(!cache.TryGet("net1","02:AA:BB:CC:DD:02","192.168.1.40",now.AddMinutes(1),out _),
                "LanDiscoveryCache refuses to transfer cached IP hint to a different MAC");
            cache.InvalidateIp("192.168.1.40");
            check(!cache.TryGet("net1","02:AA:BB:CC:DD:01","192.168.1.40",now.AddMinutes(1),out _),
                "LanDiscoveryCache InvalidateIp clears stale IP entries");
        }

        // Saved layout migration removes obsolete Device / Model column and preserves unrelated preferences
        {
            var colOrder=new Dictionary<string,int[]>
            {
                ["GridClients"]=[0,1,2,3,4,5,6,7,8],
                ["Programs"]=[2,0,1]
            };
            var visCols=new Dictionary<string,int[]>
            {
                ["GridClients"]=[0,1,2,4,7,8],
                ["Programs"]=[0,1,2]
            };
            int ver=0;
            check(DevicesLayoutMigration.Migrate(colOrder,visCols,ref ver) && ver==DevicesLayoutMigration.CurrentVersion &&
                !colOrder.ContainsKey("GridClients") &&
                visCols["GridClients"].SequenceEqual([0,1,2,3,4,7,8]) &&
                colOrder["Programs"].SequenceEqual([2,0,1]) && visCols["Programs"].SequenceEqual([0,1,2]),
                "layout migration adopts new default order, splits Device/Model visibility into Device Name + Model, and preserves other grids");

            var customOrder=new Dictionary<string,int[]> { ["GridClients"]=[1,4,0,2,3,5,6,7,8] };
            var customVis=new Dictionary<string,int[]> { ["GridClients"]=[1,4,2] };
            int ver2=0;
            check(DevicesLayoutMigration.Migrate(customOrder,customVis,ref ver2) &&
                customOrder["GridClients"].SequenceEqual([0,4,1,3,2,5,6,7,8]) &&
                customVis["GridClients"].SequenceEqual([0,2,3,4]) &&
                !DevicesLayoutMigration.Migrate(customOrder,customVis,ref ver2),
                "layout migration remaps custom user column order once and is idempotent");
        }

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
        check(liveClient.LastSeenNetwork=="Home_5G" && !liveClient.Recent && phoneClient.LastSeenNetwork=="Home_2.4G",
            "devices remember their individual last seen network even when offline");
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
