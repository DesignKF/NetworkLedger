using System.IO.Compression;
using System.Net;
using System.Text;
using NetworkLedger;

static class SecurityAndDiscoveryTests
{
    public static void Run(string root,Action<bool,string> check)
    {
        // SecretVault encrypted round-trip + reload
        var vaultDir=Path.Combine(root,"vault-test","History");
        byte[] MockProtect(byte[] raw)=>raw.Select(b=>(byte)(b^0x5A)).ToArray();
        var v1=new SecretVault(vaultDir,MockProtect,MockProtect);
        v1.Set("router:home","super-secret-token");
        var v2=new SecretVault(vaultDir,MockProtect,MockProtect);
        check(v2.Get("router:home")=="super-secret-token" && !File.ReadAllText(Path.Combine(root,"vault-test","vault.json")).Contains("super-secret-token"),"vault encrypts secrets at rest and reloads cleanly");
        check(v2.Remove("router:home") && v2.Get("router:home")==null,"vault deletion clears stored entry");

        // BackupArchive ZIP export / import & zip-slip defense
        var srcHist=Path.Combine(root,"backup-src","History");
        var srcLedger=new Ledger(srcHist);
        srcLedger.Add(new DateOnly(2026,12,1),@"C:\Apps\demo.exe",4096,false,false);
        srcLedger.Save();
        File.WriteAllText(Path.Combine(root,"backup-src","view.json"),"""{"Scope":1}""");
        string zipFile=Path.Combine(root,"backup.zip");
        BackupArchive.Export(srcHist,zipFile,true);

        var dstHist=Path.Combine(root,"backup-dst","History");
        int imported=BackupArchive.Import(zipFile,dstHist);
        check(imported==2 && File.Exists(Path.Combine(dstHist,"2026-12-01.json")) && File.Exists(Path.Combine(root,"backup-dst","view.json")),"backup archive exports and restores settings + history");

        string badZip=Path.Combine(root,"evil.zip");
        using(var z=ZipFile.Open(badZip,ZipArchiveMode.Create))
        {
            var e=z.CreateEntry("../escape.json");
            using var s=new StreamWriter(e.Open());
            s.Write("{}");
        }
        bool blockedTraversal=false;
        try{BackupArchive.Import(badZip,dstHist);}
        catch(InvalidDataException){blockedTraversal=true;}
        check(blockedTraversal,"backup import rejects path traversal entries");

        // DnsCache parser + multi-host merge
        var ips=DnsCache.ParseQueryResults("type: 5 cdn.example; 198.51.100.5;[2001:db8::5]; 0.0.0.0;");
        check(ips.Count==2 && ips[0].Equals(IPAddress.Parse("198.51.100.5")) && ips[1].Equals(IPAddress.Parse("2001:db8::5")),"DnsCache parses IPv4/IPv6 query results");
        var dns=new DnsCache();
        dns.Record("evil.example.",[ips[0]]);
        check(dns.Snapshot()["198.51.100.5"].Contains("evil.example"),"DnsCache normalizes and indexes resolved hostnames");

        // AlertAllowlist + watch ports + Threats custom IOCs
        var alertDir=Path.Combine(root,"alerts-sec");
        var allow=new AlertAllowlist(alertDir);
        allow.MuteApp(@"C:\Apps\muted.exe");
        allow.AllowDomain("trusted.example");
        allow.SetWatchPorts([3389,22]);
        allow.AddCustomIndicator("bad.custom.net");
        var allowReload=new AlertAllowlist(alertDir);
        check(allowReload.IsAppMuted(@"c:\apps\muted.exe") && allowReload.IsEndpointAllowed("1.2.3.4",["api.trusted.example"]) && allowReload.WatchPorts.Contains(22),"allowlist persists muted apps, parent-domain rules, and watch ports");

        var t=new Threats{List=new Indicators(["198.51.100.99","malware.org"])};
        var flows=new[]
        {
            new Flow(new(@"C:\Apps\client.exe",900,"198.51.100.10",22,50000,true,0),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,true,0,100,false),
            new Flow(new(@"C:\Apps\client.exe",901,"203.0.113.7",443,50001,true,0),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,true,0,100,false),
            new Flow(new(@"C:\Apps\client.exe",902,"198.51.100.99",443,50002,true,0),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,true,0,100,false),
            new Flow(new(@"C:\Apps\muted.exe",903,"198.51.100.99",22,50003,true,0),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,true,0,100,false)
        };
        allowReload.AllowIp("198.51.100.99");
        var dnsMap=new Dictionary<string,List<string>>{["203.0.113.7"]=["sub.bad.custom.net"]};
        var alerted=t.CheckFlows(flows,dnsMap,DateTimeOffset.UtcNow,allowReload).ToList();
        check(alerted.Any(a=>a.Title.Contains("Watched port 22")) &&
            alerted.Any(a=>a.Ip=="203.0.113.7" && a.Title.Contains("Threat list match")) &&
            !alerted.Any(a=>a.Ip=="198.51.100.99") &&
            !alerted.Any(a=>a.Path.Contains("muted.exe")),"Threats enforces watch ports, custom IOCs, allowed IPs, and muted apps");

        // ToastNotifier quiet hours + snooze
        var quietOpts=new AlertOptions(QuietEnabled:true,QuietStartMinute:23*60,QuietEndMinute:7*60);
        var tn=new ToastNotifier();
        check(ToastNotifier.IsQuiet(quietOpts,new DateTimeOffset(2026,1,1,23,45,0,TimeSpan.Zero)) &&
            ToastNotifier.IsQuiet(quietOpts,new DateTimeOffset(2026,1,1,6,30,0,TimeSpan.Zero)) &&
            !ToastNotifier.IsQuiet(quietOpts,new DateTimeOffset(2026,1,1,12,0,0,TimeSpan.Zero)),"quiet hours handle overnight boundary");
        tn.SnoozeUntilQuit();
        check(tn.IsSuppressed(new AlertOptions(),DateTimeOffset.UtcNow),"snooze until quit suppresses desktop popups");
        var connAlert=new Alert(DateTimeOffset.UtcNow,AlertKind.Connection,"New connection","app.exe connected to <test> & 1.2.3.4",@"C:\Apps\demo.exe","1.2.3.4","cdn.example.com");
        string xml=ToastNotifier.BuildToastXml(connAlert,"\n+ 2 more in Notifications",canBlock:true);
        var doc=System.Xml.Linq.XDocument.Parse(xml);
        check(doc.Root?.Name=="toast" && xml.Contains("Inspect") && xml.Contains("Mute app") && xml.Contains("Block app") && xml.Contains("&lt;test&gt;"),"WinRT toast XML builds valid escaped payload with interactive buttons");
        string encoded=ToastNotifier.EncodeArgs("block",connAlert);
        check(ToastNotifier.TryParseArgs(encoded,out var parsedAct) && parsedAct.Action=="block" && parsedAct.Kind==AlertKind.Connection && parsedAct.Path==@"C:\Apps\demo.exe" && parsedAct.Ip=="1.2.3.4","WinRT toast action arguments round-trip cleanly");

        // LAN discovery SSDP / UPnP XML / Apple model / NetBIOS parsers
        var ssdp=LanDiscovery.ParseSsdpPacket("NOTIFY * HTTP/1.1\r\nSERVER: Linux/4.0 UPnP/1.0 Epson Printer/2.1\r\nLOCATION: http://192.168.1.80:80/desc.xml\r\nUSN: uuid:1\r\n",IPAddress.Parse("192.168.1.80"));
        check(ssdp!=null && ssdp.DeviceType=="Printer" && ssdp.Model=="" && ssdp.TypeSource==Client.SourceLocalService && LanDiscovery.ExtractSsdpLocation("LOCATION: http://192.168.1.80:80/desc.xml")=="http://192.168.1.80:80/desc.xml","SSDP parser infers category without treating SERVER boilerplate as exact model");

        string upnpXml="""
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <deviceType>urn:schemas-upnp-org:device:Printer:1</deviceType>
                <friendlyName>Office LaserJet</friendlyName>
                <manufacturer>HP Inc.</manufacturer>
                <modelName>LaserJet Pro M404</modelName>
              </device>
            </root>
            """;
        var upnp=LanDiscovery.ParseUpnpDeviceXml(upnpXml,IPAddress.Parse("192.168.1.81"));
        check(upnp!=null && upnp.FriendlyName=="Office LaserJet" && upnp.FriendlyNameSource==Client.SourceDevice &&
            upnp.Manufacturer=="HP Inc" && upnp.Model=="LaserJet Pro M404" && upnp.ModelSource==Client.SourceDevice &&
            upnp.DeviceType=="Printer" && upnp.TypeSource==Client.SourceDevice,
            "UPnP XML parser extracts device-reported friendly name, manufacturer, model, and type");
        string vendorOnlyUpnp="""
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <deviceType>urn:schemas-upnp-org:device:Basic:1</deviceType>
                <manufacturer>Samsung Electronics</manufacturer>
                <modelName>Samsung</modelName>
              </device>
            </root>
            """;
        var vendorOnlyHint=LanDiscovery.ParseUpnpDeviceXml(vendorOnlyUpnp,IPAddress.Parse("192.168.1.83"));
        check(vendorOnlyHint!=null && vendorOnlyHint.Model=="" && vendorOnlyHint.DeviceType=="",
            "UPnP XML rejects vendor-only model and does not guess type from vendor alone");
        check(LanDiscovery.ParseUpnpDeviceXml("<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><root><device><friendlyName>&xxe;</friendlyName></device></root>",IPAddress.Parse("192.168.1.82"))==null,"UPnP XML parser rejects DTD/XXE payloads");
        check(LanDiscovery.MapModelName("iPhone17,1")=="iPhone 16 Pro" && LanDiscovery.MapModelName("iPhone15,2")=="iPhone 14 Pro" && LanDiscovery.MapModelName("MacBookPro18,1")=="MacBook Pro" && LanDiscovery.MapModelName("AppleTV14,1")=="Apple TV","Apple mDNS model codes map to readable names");

        byte[] nbPacket=new byte[57+18];
        nbPacket[56]=1;
        Encoding.ASCII.GetBytes("NAS-SERVER     ").CopyTo(nbPacket,57);
        nbPacket[57+15]=0x00;
        check(LanDiscovery.ParseNetBiosResponse(nbPacket)=="NAS-SERVER","NetBIOS NBSTAT parser extracts workstation name");

        // mDNS response parser: separates friendly name, .local hostname, mapped exact model, and service type
        {
            static void WriteDnsName(MemoryStream ms,string name)
            {
                foreach(var label in name.Split('.',StringSplitOptions.RemoveEmptyEntries))
                {
                    var b=Encoding.UTF8.GetBytes(label);
                    ms.WriteByte((byte)b.Length);
                    ms.Write(b);
                }
                ms.WriteByte(0);
            }
            static void WriteU16(MemoryStream ms,ushort v){ms.WriteByte((byte)(v>>8));ms.WriteByte((byte)(v&0xFF));}
            static void WriteU32(MemoryStream ms,uint v){ms.WriteByte((byte)(v>>24));ms.WriteByte((byte)(v>>16));ms.WriteByte((byte)(v>>8));ms.WriteByte((byte)(v&0xFF));}
            using var ms=new MemoryStream();
            WriteU16(ms,0); WriteU16(ms,0x8400); WriteU16(ms,0); WriteU16(ms,3); WriteU16(ms,0); WriteU16(ms,0);
            // RR 1: A record for host
            WriteDnsName(ms,"office-mac.local"); WriteU16(ms,1); WriteU16(ms,1); WriteU32(ms,120); WriteU16(ms,4);
            ms.Write([192,168,1,77]);
            // RR 2: PTR record with RAOP MAC prefix stripped to friendly name
            using var ptrData=new MemoryStream();
            WriteDnsName(ptrData,"AABBCCDDEEFF@Studio MacBook._raop._tcp.local");
            WriteDnsName(ms,"_raop._tcp.local"); WriteU16(ms,12); WriteU16(ms,1); WriteU32(ms,120); WriteU16(ms,(ushort)ptrData.Length);
            ms.Write(ptrData.ToArray());
            // RR 3: TXT record with am=MacBookPro18,1 and fn=Studio MacBook Pro
            using var txtData=new MemoryStream();
            foreach(var kv in new[]{"am=MacBookPro18,1","fn=Studio MacBook Pro"})
            {
                var b=Encoding.UTF8.GetBytes(kv);
                txtData.WriteByte((byte)b.Length);
                txtData.Write(b);
            }
            WriteDnsName(ms,"Studio._device-info._tcp.local"); WriteU16(ms,16); WriteU16(ms,1); WriteU32(ms,120); WriteU16(ms,(ushort)txtData.Length);
            ms.Write(txtData.ToArray());

            var mdns=LanDiscovery.ParseMdnsPacket(ms.ToArray(),IPAddress.Parse("192.168.1.77"));
            check(mdns!=null && mdns.FriendlyName=="Studio MacBook Pro" && mdns.FriendlyNameSource==Client.SourceDevice &&
                mdns.Hostname=="office-mac" && mdns.HostnameSource==Client.SourceDevice &&
                mdns.Model=="MacBook Pro" && mdns.ModelSource==Client.SourceDevice &&
                mdns.DeviceType=="Laptop" && mdns.TypeSource==Client.SourceDevice,
                "mDNS parser separates friendly name, hostname, exact model, and derived type with device provenance");
        }

        // HealthStats jitter, packet loss, and outage closure
        var hs=new HealthStats();
        var t0=DateTimeOffset.UtcNow;
        hs.Add(new(t0,1,10));
        hs.Add(new(t0.AddSeconds(5),1,null));
        hs.Add(new(t0.AddSeconds(10),1,null));
        hs.Add(new(t0.AddSeconds(15),2,20));
        check(Math.Abs(hs.LossPercent-50)<0.1 && Math.Abs((hs.JitterMs??0)-10)<0.1 &&
            hs.Outages.Count==1 && hs.Outages[0].Duration(t0.AddSeconds(15))==TimeSpan.FromSeconds(10),
            "HealthStats computes packet loss, jitter, and closed outage duration");

        // DnsCache.Version increments only on newly added host mappings
        {
            var dnsCache=new DnsCache();
            long ver0=dnsCache.Version;
            dnsCache.Record("example.com",[IPAddress.Parse("93.184.216.34")]);
            long ver1=dnsCache.Version;
            dnsCache.Record("EXAMPLE.COM.",[IPAddress.Parse("93.184.216.34")]);
            long ver2=dnsCache.Version;
            dnsCache.MergeSnapshot(new(){["93.184.216.34"]=["example.com","cdn.example.com"]});
            long ver3=dnsCache.Version;
            dnsCache.MergeSnapshot(new(){["93.184.216.34"]=["cdn.example.com"]});
            check(ver0==0 && ver1==1 && ver2==1 && ver3==2 && dnsCache.Version==2,"DnsCache.Version increments only when new host mappings are added");
        }

        // Empty Ledger.Save() performs zero disk writes / directory creation while idle
        {
            var idleLedgerDir=Path.Combine(root,"idle-ledger","History");
            var idleLedger=new Ledger(idleLedgerDir);
            idleLedger.Save();
            bool skippedCreate=!Directory.Exists(idleLedgerDir);
            idleLedger.Add(new DateOnly(2026,12,2),@"C:\Apps\demo.exe",1024,false,false);
            idleLedger.Save();
            string dayFile=Path.Combine(idleLedgerDir,"2026-12-02.json");
            var past=new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(dayFile,past);
            idleLedger.Save();
            check(skippedCreate && File.GetLastWriteTimeUtc(dayFile)==past,"empty Ledger.Save() performs zero disk writes when idle");
        }
    }
}
