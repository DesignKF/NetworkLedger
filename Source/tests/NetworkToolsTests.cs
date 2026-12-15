using System.Net;
using System.Text;
using NetworkLedger;

static class NetworkToolsTests
{
    public static void Run(string temp,Action<bool,string> check)
    {
        check(NetworkTools.DnsPresets.Count>=8 && NetworkTools.DnsPresets.Any(p=>p.Primary=="1.1.1.1"),
            "curated DNS presets include Cloudflare and peers");
        check(NetworkTools.ValidHostOrIp("1.1.1.1") && NetworkTools.ValidHostOrIp("example.com") && !NetworkTools.ValidHostOrIp("bad;rm -rf"),
            "host and IP validator rejects unsafe characters");
        check(NetworkTools.ValidIPv4("8.8.8.8") && !NetworkTools.ValidIPv4("2001:db8::1") && !NetworkTools.ValidIPv4("not-an-ip"),
            "IPv4 validator works strictly");
        var ports=NetworkTools.ParsePorts("80, 443, 8000-8002, 80, invalid");
        check(ports.SequenceEqual([80,443,8000,8001,8002]),"port parser expands ranges and deduplicates");

        var dnsBench=NetworkTools.RankDnsBenchmarks([
            new(NetworkTools.DnsPresets[3],32.5,true,"33 ms",false),
            new(NetworkTools.DnsPresets[0],11.2,true,"11 ms",false),
            new(NetworkTools.DnsPresets[4],null,false,"Timed out",false)
        ]);
        check(dnsBench[0].IsFastest && dnsBench[0].Preset.Primary=="1.1.1.1" && dnsBench[^1].Ok==false,
            "DNS benchmark ranking orders fastest first and flags winner");

        var pingSummary=NetworkTools.SummarizePing([
            new(1,"1.1.1.1",10,56,"Reply OK"),
            new(2,"1.1.1.1",20,56,"Reply OK"),
            new(3,"1.1.1.1",null,null,"TimedOut"),
            new(4,"1.1.1.1",15,56,"Reply OK")
        ]);
        check(pingSummary.Sent==4 && pingSummary.Received==3 && pingSummary.MinMs==10 && pingSummary.MaxMs==20 &&
            Math.Abs(pingSummary.LossPercent-25)<0.1 && Math.Abs((pingSummary.JitterMs??0)-7.5)<0.1,
            "ping summary computes average, jitter, min/max and loss");

        // RFC 1035 DNS packet roundtrip test
        var query=DnsWireClient.BuildQuery("example.com",DnsQType.A,0x1234);
        check(query.Length>12 && query[0]==0x12 && query[1]==0x34,"RFC 1035 DNS query builder sets txId and question");
        check(DnsWireClient.FormatPtrName(IPAddress.Parse("1.2.3.4"))=="4.3.2.1.in-addr.arpa",
            "PTR reverse DNS formatting for IPv4");
        var simulated=new List<byte>(query);
        simulated[2]=0x81; simulated[3]=0x80; // Standard response, NOERROR
        simulated[6]=0x00; simulated[7]=0x01; // ANCOUNT = 1
        simulated.AddRange([0xC0,0x0C]); // Name pointer to offset 12
        simulated.AddRange([0x00,0x01,0x00,0x01]); // TYPE A, CLASS IN
        simulated.AddRange([0x00,0x00,0x01,0x2C]); // TTL 300s
        simulated.AddRange([0x00,0x04,93,184,216,34]); // IP 93.184.216.34
        var (rcode,records)=DnsWireClient.ParseResponse(simulated.ToArray(),0x1234);
        check(rcode=="NOERROR" && records.Count==1 && records[0].Type=="A" && records[0].Value=="93.184.216.34" && records[0].Ttl==300,
            "RFC 1035 DNS response parser decompresses names and decodes A record");

        // netsh wlan parser test
        var wifi=NetworkTools.ParseNetshWlan("""
            Name                   : Wi-Fi
            Description            : Intel(R) Wi-Fi 6 AX201
            State                  : connected
            SSID                   : HomeFiber
            AP BSSID               : aa:bb:cc:dd:ee:ff
            Radio type             : 802.11ax
            Band                   : 5 GHz
            Channel                : 36
            Authentication         : WPA2-Personal
            Receive rate (Mbps)    : 1201
            Transmit rate (Mbps)   : 960
            Signal                 : 88%
            """);
        check(wifi.Connected && wifi.Ssid=="HomeFiber" && wifi.SignalPercent==88 && wifi.SignalRating=="Excellent" && wifi.Channel=="36",
            "netsh wlan interface output parser extracts signal, channel and rates");

        // net share parser test
        var shares=NetworkTools.ParseNetShare("""
            Share name   Resource                        Remark
            -------------------------------------------------------------------------------
            ADMIN$       C:\Windows                      Remote Admin
            C$           C:\                             Default share
            PublicDocs   D:\Shared\PublicDocs            Family Folder
            The command completed successfully.
            """);
        check(shares.Count==3 && shares[2].ShareName=="PublicDocs" && shares[2].ResourcePath==@"D:\Shared\PublicDocs",
            "net share parser extracts local shared folders");

        // RDAP + WHOIS parser tests
        var rdap=NetworkTools.ParseRdapJson("""
            {
              "handle": "CLOUDFLARENET",
              "name": "CLOUDFLARENET",
              "startAddress": "1.1.1.0",
              "endAddress": "1.1.1.255",
              "country": "AU",
              "events": [{"eventAction":"registration","eventDate":"2011-08-11T00:00:00Z"}],
              "entities": [
                {"roles":["abuse"],"vcardArray":["vcard",[["email",{},"text","abuse@cloudflare.com"]]]},
                {"roles":["registrant"],"vcardArray":["vcard",[["fn",{},"text","Cloudflare, Inc."]]]}
              ]
            }
            ""","1.1.1.1","1.1.1.1","one.one.one.one");
        check(rdap.OwnerOrg=="Cloudflare, Inc." && rdap.Country=="AU" && rdap.AbuseContact=="abuse@cloudflare.com",
            "RDAP JSON parser extracts organization, country, and abuse contact");

        var whois=NetworkTools.ParseWhoisText("""
            Domain Name: EXAMPLE.COM
            Registrar: IANA Reserved
            Creation Date: 1995-08-14T04:00:00Z
            Registry Expiry Date: 2027-08-13T04:00:00Z
            Name Server: A.IANA-SERVERS.NET
            Name Server: B.IANA-SERVERS.NET
            ""","example.com");
        check(whois.RegistrarOrRir=="IANA Reserved" && whois.Created=="1995-08-14" && whois.NameServers.Contains("a.iana-servers.net"),
            "WHOIS text parser extracts registrar, dates, and nameservers");

        // Printer port & status helpers
        check(NetworkTools.ExtractHostFromPrinterPort("IP_192.168.1.220_1")=="192.168.1.220" &&
              NetworkTools.FormatPrinterStatus(0x00000080,0)=="Offline" &&
              NetworkTools.FormatPrinterStatus(0x00000008,0)=="Paper jam",
            "printer port host extractor and status formatter");

        // SetupRules validation tests
        var validDir=OperatingSystem.IsWindows()?@"D:\Apps\Network Ledger":Path.Combine(temp,"Apps","Network Ledger");
        var osRoot=OperatingSystem.IsWindows()?@"C:\":"/";
        check(SetupRules.ValidInstallPath(validDir,out var norm,out _) && norm==validDir &&
              !SetupRules.ValidInstallPath(osRoot,out _,out _) &&
              !SetupRules.ValidInstallPath("relative-folder",out _,out _) &&
              !SetupRules.ValidInstallPath(@"\\server\share\app",out _,out _),
            "installer path validation accepts valid local directories and rejects roots/UNC/relative paths");
        var installedNewer=new InstalledState(true,@"C:\Program Files\Network Ledger","3.5.1",true,true,false,null);
        check(SetupRules.RecommendedMode(installedNewer,new Version(3,6,0))==SetupMode.Upgrade &&
              SetupRules.RecommendedMode(installedNewer,new Version(3,5,1))==SetupMode.Repair &&
              SetupRules.RecommendedMode(new InstalledState(false,null,null,false,false,false,null),new Version(3,6,0))==SetupMode.Install,
            "installer detects Install vs Upgrade vs Repair mode accurately");
    }
}
