using System.Net;
using System.Net.Sockets;
using System.Text;
using NetworkLedger;

static class NetworkToolsTests
{
    public static async Task Run(string temp,Action<bool,string> check)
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

        // ====================================================================
        // 1. CONNECTION DROP RECORDER (simulated scenarios)
        // ====================================================================
        var t0=new DateTimeOffset(2026,12,17,9,0,0,TimeSpan.Zero);
        var drop=new DropRecorderSession("1.1.1.1","cloudflare.com",TimeSpan.FromSeconds(2),TimeSpan.FromMinutes(5),isSimulated:true,startedAt:t0);
        DropProbeInput MakeProbe(int sec,bool gwOk,bool netOk,bool dnsOk,string adapter="Wi-Fi",string ssid="OfficeWiFi5G",string ip="192.168.10.22",string gw="192.168.10.1")=>
            new(t0.AddSeconds(sec),adapter,"Up",ip,gw,ssid,string.IsNullOrEmpty(ssid)?null:84,
                gwOk,gwOk?2:null,gwOk?"Success":"TimedOut",
                netOk,netOk?14:null,netOk?"Success":"TimedOut",
                dnsOk,dnsOk?19:null,dnsOk?"OK (1.1.1.1)":"DNS failed");

        // Baseline OK + isolated single miss (must NOT count as confirmed disconnect)
        drop.RecordSample(MakeProbe(0,true,true,true));
        var singleMiss=drop.RecordSample(MakeProbe(2,false,false,false)).Last();
        drop.RecordSample(MakeProbe(4,true,true,true));
        check(drop.ConfirmedRouterEpisodes==0 && drop.ConfirmedUpstreamEpisodes==0 && drop.TransientSingleMisses==1 &&
              singleMiss.Summary.Contains("not yet proof of a disconnect",StringComparison.OrdinalIgnoreCase),
            "Drop Recorder treats a single missed ping as transient, not proof of disconnect");

        // Sustained router/local loss (2 consecutive gateway failures)
        drop.RecordSample(MakeProbe(6,false,false,false));
        drop.RecordSample(MakeProbe(8,false,false,false));
        drop.RecordSample(MakeProbe(10,true,true,true));
        check(drop.ConfirmedRouterEpisodes==1,"Drop Recorder classifies sustained gateway failure as router/local loss");

        // Sustained upstream loss (gateway responds, internet & DNS fail)
        drop.RecordSample(MakeProbe(12,true,false,false));
        var upstreamRow=drop.RecordSample(MakeProbe(14,true,false,false)).Last();
        drop.RecordSample(MakeProbe(16,true,true,true));
        check(drop.ConfirmedUpstreamEpisodes==1 &&
              upstreamRow.Summary.Contains("Gateway responded; internet check failed",StringComparison.OrdinalIgnoreCase) &&
              upstreamRow.Summary.Contains("does not prove ISP fault",StringComparison.OrdinalIgnoreCase),
            "Drop Recorder distinguishes beyond-gateway failure without assuming ISP fault");

        // DNS-only failure (gateway & internet ok, DNS fails consecutively)
        drop.RecordSample(MakeProbe(18,true,true,false));
        var dnsOnlyRow=drop.RecordSample(MakeProbe(20,true,true,false)).Last();
        drop.RecordSample(MakeProbe(22,true,true,true));
        check(drop.ConfirmedDnsOnlyEpisodes==1 &&
              dnsOnlyRow.Summary.Contains("DNS lookup failed",StringComparison.OrdinalIgnoreCase),
            "Drop Recorder detects DNS-only failure while gateway and internet respond");

        // Sleep gap resets streak, missing-sample gap (>3x interval) recorded, adapter & Wi-Fi changes logged
        drop.RecordSample(MakeProbe(24,false,false,false)); // 1st miss
        drop.RecordSleepGap(t0.AddSeconds(26));
        drop.RecordSample(MakeProbe(40,false,false,false)); // after sleep -> streak was reset, so only 1st miss again
        check(drop.ConfirmedRouterEpisodes==1 && drop.Entries.Any(e=>e.Kind==DropEntryKind.SleepGap),
            "Drop Recorder records sleep gap and resets failure streak across sleep");

        // Missing-sample gap (jump +20s without sleep event) + adapter & Wi-Fi transition
        var changed=drop.RecordSample(MakeProbe(60,true,true,true,adapter:"Ethernet",ssid:"",ip:"192.168.10.23",gw:"192.168.10.1"));
        check(changed.Any(e=>e.Kind==DropEntryKind.MissingGap) &&
              changed.Any(e=>e.Kind==DropEntryKind.AdapterChanged) &&
              changed.Any(e=>e.Kind==DropEntryKind.WifiChanged) &&
              drop.GapCount==2 && drop.AdapterOrWifiChanges>=2,
            "Drop Recorder logs missing-sample gaps and adapter/Wi-Fi transitions");

        drop.Stop(t0.AddSeconds(62));
        string rawReport=drop.FormatReport(redact:false);
        string redactedReport=drop.FormatReport(redact:true);
        check(drop.BuildSummaryText().StartsWith("[Simulated check]",StringComparison.Ordinal) &&
              rawReport.Contains("OfficeWiFi5G",StringComparison.Ordinal) && rawReport.Contains("192.168.10.23",StringComparison.Ordinal) &&
              !redactedReport.Contains("OfficeWiFi5G",StringComparison.OrdinalIgnoreCase) &&
              !redactedReport.Contains("192.168.10.23",StringComparison.Ordinal) &&
              !redactedReport.Contains("192.168.10.1",StringComparison.Ordinal) &&
              redactedReport.Contains("[REDACTED-NETWORK-1]",StringComparison.Ordinal) &&
              redactedReport.Contains("[REDACTED-GATEWAY]",StringComparison.Ordinal),
            "Drop Recorder labels simulated checks and redacts network names, adapter names, and IP addresses on export");

        // ====================================================================
        // 2. NEARBY DEVICE DIAGNOSTICS (simulated scenarios)
        // ====================================================================
        var privacy=new DropRecorderSession("private.host","internal.test",TimeSpan.FromSeconds(2),TimeSpan.FromMinutes(5));
        privacy.RecordSample(MakeProbe(0,false,false,false) with {DnsStatus="private.host at fe80::1234"});
        privacy.RecordSample(MakeProbe(2,false,false,false,ssid:"Other"));
        privacy.RecordSample(MakeProbe(4,false,false,false,gw:""));
        privacy.RecordSample(MakeProbe(6,false,false,false,gw:""));
        var safe=privacy.FormatReport(true);
        check(!safe.Contains("private.host") && !safe.Contains("internal.test") && !safe.Contains("fe80::1234") &&
              !safe.Contains("Other") && privacy.ConfirmedRouterEpisodes==0,
            "Redaction omits targets and raw errors, changed networks and absent gateways break failure streaks");

        var sameSub=NearbyDiagnostics.CheckSubnet("192.168.1.10","255.255.255.0","192.168.1.50");
        var diffSub=NearbyDiagnostics.CheckSubnet("192.168.1.10","255.255.255.0","192.168.2.50");
        check(sameSub.Valid && sameSub.SameSubnet && diffSub.Valid && !diffSub.SameSubnet,
            "Nearby Device subnet check accurately compares IPv4 CIDR networks");

        var sampleAdapter=new AdapterIpDetail("id-wifi","Wi-Fi","Intel Wi-Fi 6","Wireless80211","Up","AA:BB:CC:DD:EE:FF","1 Gbps",
            "192.168.1.10","255.255.255.0","192.168.1.1","Yes","192.168.1.1","1.1.1.1","—",true);
        var shareIssues=new List<SharingCheckItem>
        {
            new("profile:Wi-Fi","Network Profile (Public)",ShareHealthSeverity.Issue,"Public profile restricts discovery.",true),
            new("fw_discovery","Network Discovery firewall rule",ShareHealthSeverity.Issue,"Firewall discovery rule disabled.",true)
        };
        var ledgerRuleHits=new List<string>{"Endpoint block: 192.168.1.50:445 (TCP)"};

        var second=sampleAdapter with {Ipv4Addresses="10.0.0.2, 172.16.5.11",SubnetMasks="255.0.0.0, 255.255.255.0"};
        check(NearbyDiagnostics.AdapterForPeer([sampleAdapter,second],"172.16.5.5")?.Ipv4Addresses=="172.16.5.11" &&
              NearbyDiagnostics.IsBroadcastOrNetwork([second],"172.16.5.255") &&
              !NearbyDiagnostics.IsPrivateOrLocalIpv4("8.8.8.8") && !NearbyDiagnostics.IsPrivateOrLocalIpv4("10.1"),
            "Nearby matches the peer subnet and rejects public, shorthand and broadcast targets");
        var pingOnly=NearbyDiagnostics.Evaluate(sampleAdapter,"192.168.1.50","","Ping only",0,true,2,"OK",
            false,false,null,"",[],[]);
        check(pingOnly.Checks.Any(c=>c.Status=="Skipped") && !pingOnly.TechnicalDetails.Contains("port=0"),
            "Optional service skipped without a false connection result");

        // Peer ignores ICMP ping but accepts direct TCP service connection
        var pingIgnoredReport=NearbyDiagnostics.Evaluate(
            sampleAdapter,"192.168.1.50","NAS Box","SMB File Sharing (TCP 445)",445,
            pingOk:false,pingMs:null,pingStatus:"TimedOut",
            tcpOpen:true,tcpRefused:false,tcpMs:3.4,tcpStatus:"Open (3 ms)",
            shareIssues,ledgerRuleHits,isSimulated:true);
        check(pingIgnoredReport.IsSimulated &&
              pingIgnoredReport.PlainVerdict.StartsWith("[Simulated check]",StringComparison.Ordinal) &&
              pingIgnoredReport.PlainVerdict.Contains("reachable",StringComparison.OrdinalIgnoreCase) &&
              pingIgnoredReport.PlainVerdict.Contains("discovery",StringComparison.OrdinalIgnoreCase) &&
              pingIgnoredReport.Checks.Any(c=>c.Category=="Network Ledger Rules" && c.PlainDetail.Contains("192.168.1.50:445")) &&
              pingIgnoredReport.QuickShareChecklist.Any(q=>q.Category.Contains("Bluetooth") && q.IsManual && q.Status=="Manual check") &&
              pingIgnoredReport.QuickShareChecklist.Any(q=>q.Category.Contains("Receiver visibility") && q.IsManual && q.Status=="Manual check"),
            "Nearby Device Diagnostics confirms reachability when ping is ignored but service responds, surfaces read-only rules, and marks Quick Share Bluetooth/visibility as manual checks");

        // Direct test fails completely -> must explain what wasn't confirmed without declaring device offline
        var unconfirmedReport=NearbyDiagnostics.Evaluate(
            sampleAdapter,"192.168.1.99","Phone","HTTP Web UI (TCP 80)",80,
            pingOk:false,pingMs:null,pingStatus:"TimedOut",
            tcpOpen:false,tcpRefused:false,tcpMs:null,tcpStatus:"Timed out",
            [], [], isSimulated:true);
        check(unconfirmedReport.PlainVerdict.Contains("could not be confirmed",StringComparison.OrdinalIgnoreCase) &&
              unconfirmedReport.PlainVerdict.Contains("does not prove the device is offline",StringComparison.OrdinalIgnoreCase),
            "Nearby Device Diagnostics explains unconfirmed probes honestly without declaring peer offline");

        // ====================================================================
        // 3. LOCAL NETWORK SPEED TEST (interoperable HTTP/1.1 + opt-in receiver)
        // ====================================================================
        static int ReserveFreeLoopbackPort()
        {
            using var l=new TcpListener(IPAddress.Loopback,0);
            l.Start();
            int p=((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        // Security guardrails: receiver rejects 0.0.0.0 and public IP
        using(var guardRx=new LocalSpeedReceiver())
        {
            bool rejectedAny=false,rejectedPublic=false;
            try{guardRx.Start(IPAddress.Any,5209,IPAddress.Parse("192.168.1.20"),TimeSpan.FromMinutes(2));}
            catch(ArgumentException){rejectedAny=true;}
            try{guardRx.Start(IPAddress.Parse("8.8.8.8"),5209,IPAddress.Parse("192.168.1.20"),TimeSpan.FromMinutes(2));}
            catch(ArgumentException){rejectedPublic=true;}
            check(rejectedAny && rejectedPublic && !guardRx.IsRunning,
                "Local Speed Receiver rejects 0.0.0.0 and public IPs and remains off by default");
        }

        // Unauthorized peer IP receives HTTP 403 Forbidden
        int authPort=ReserveFreeLoopbackPort();
        using(var authRx=new LocalSpeedReceiver())
        {
            authRx.Start(IPAddress.Loopback,authPort,IPAddress.Parse("127.0.0.2"),TimeSpan.FromSeconds(15),allowLoopbackForTests:true);
            bool got403=false;
            try
            {
                await LocalSpeedClient.RunAsync(null,"127.0.0.1",authPort,LocalSpeedDirection.Both,TimeSpan.FromSeconds(1),"Loopback",null,CancellationToken.None,isSimulated:true);
            }
            catch(InvalidOperationException ex) when(ex.Message.Contains("403",StringComparison.Ordinal))
            {
                got403=true;
            }
            check(got403 && authRx.RejectedPeers>=1,
                "Local Speed Receiver restricts access to the intended peer IP with HTTP 403");
        }

        // Real bidirectional loopback transfer + auto-shutdown cleanup after test
        int speedPort=ReserveFreeLoopbackPort();
        using(var rx=new LocalSpeedReceiver())
        {
            rx.Start(IPAddress.Loopback,speedPort,IPAddress.Loopback,TimeSpan.FromSeconds(30),stopAfterTest:true,allowLoopbackForTests:true);
            var speedRes=await LocalSpeedClient.RunAsync(null,"127.0.0.1",speedPort,LocalSpeedDirection.Both,TimeSpan.FromMilliseconds(600),
                "Loopback (127.0.0.1)",null,CancellationToken.None,isSimulated:true,maxBytesPerLeg:8_000_000);
            check(speedRes.UploadLeg is {Ok:true,DirectionLabel:"This PC → Peer",Mbps:>0,DurationSeconds:>0,BytesTransferred:>0} &&
                  speedRes.DownloadLeg is {Ok:true,DirectionLabel:"Peer → This PC",Mbps:>0,DurationSeconds:>0,BytesTransferred:>0} &&
                  speedRes.InterfaceUsed.Contains("Loopback") &&
                  speedRes.Caveat.Contains("not every link",StringComparison.OrdinalIgnoreCase) &&
                  speedRes.PlainSummary.StartsWith("[Simulated check]",StringComparison.Ordinal),
                "Local Speed Test measures both This PC → Peer and Peer → This PC directions with Mbps, duration, interface, and path caveat");

            var shortLeg=speedRes.UploadLeg! with {DurationSeconds=0.003};
            check(shortLeg.DurationText.EndsWith(" ms") && shortLeg.DurationText.StartsWith("3") &&
                  (shortLeg with {DurationSeconds=0.0001}).DurationText=="<1 ms" &&
                  Math.Abs(speedRes.DownloadLeg!.Mbps*speedRes.DownloadLeg.DurationSeconds*1_000_000/8-
                           speedRes.DownloadLeg.BytesTransferred)<1000,
                "Sub-second transfers preserve timing precision and display milliseconds");

            // Wait briefly for stopAfterTest auto-shutdown and verify port is released
            for(int i=0;i<25 && rx.IsRunning;i++) await Task.Delay(50);
            check(!rx.IsRunning,"Local Speed Receiver auto-shuts down after test completes");
            using var rebind=new TcpListener(IPAddress.Loopback,speedPort);
            rebind.Start();
            rebind.Stop();
            check(true,"Local Speed Receiver releases bound TCP port cleanly after shutdown");
        }

        using(var restart=new LocalSpeedReceiver())
        {
            for(int i=0;i<6;i++)
            {
                restart.Start(IPAddress.Loopback,speedPort,IPAddress.Loopback,TimeSpan.FromSeconds(5),allowLoopbackForTests:true);
                using var slow=new TcpClient();
                await slow.ConnectAsync(IPAddress.Loopback,speedPort);
                for(int wait=0;wait<100 && restart.AcceptedRequests==0;wait++) await Task.Delay(10);
                restart.Stop();
                using var limit=new CancellationTokenSource(1500);
                bool closed=false;
                try{closed=await slow.GetStream().ReadAsync(new byte[1],limit.Token)==0;}
                catch(IOException){closed=true;}
                check(closed && !restart.IsRunning,"Stop releases incomplete receiver request and listener");
            }
        }

        // Unavailable test peer fails cleanly with actionable message
        int closedPort=ReserveFreeLoopbackPort();
        bool unavailableCaught=false;
        try
        {
            await LocalSpeedClient.RunAsync(null,"127.0.0.1",closedPort,LocalSpeedDirection.Both,TimeSpan.FromSeconds(1),"Loopback",null,CancellationToken.None,isSimulated:true);
        }
        catch(IOException ex) when(ex.Message.Contains("unavailable",StringComparison.OrdinalIgnoreCase))
        {
            unavailableCaught=true;
        }
        check(unavailableCaught,"Local Speed Test handles unavailable peer cleanly without hanging");

        // Cancellation mid-transfer & expiry auto-shutdown cleanup
        int cancelPort=ReserveFreeLoopbackPort();
        using(var cancelRx=new LocalSpeedReceiver())
        {
            cancelRx.Start(IPAddress.Loopback,cancelPort,IPAddress.Loopback,TimeSpan.FromMilliseconds(1200),stopAfterTest:false,allowLoopbackForTests:true);
            using var cancelCts=new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            bool canceled=false;
            try
            {
                await LocalSpeedClient.RunAsync(null,"127.0.0.1",cancelPort,LocalSpeedDirection.Both,TimeSpan.FromSeconds(10),"Loopback",null,cancelCts.Token,isSimulated:true,maxBytesPerLeg:2_000_000_000);
            }
            catch(OperationCanceledException){canceled=true;}
            check(canceled,"Local Speed Test honors cancellation promptly during transfer");
            for(int i=0;i<35 && cancelRx.IsRunning;i++) await Task.Delay(50);
            check(!cancelRx.IsRunning,"Local Speed Receiver shuts down automatically when its timeout expires");
        }

        // Interoperable Python 3 peer instruction includes bind IP, allowed peer, and generated-data disclaimer
        string pyScript=LocalSpeedPeerInstructions.BuildPythonPeerScript("192.168.1.50",5209,"192.168.1.10");
        check(pyScript.Contains("192.168.1.50") && pyScript.Contains("192.168.1.10") && pyScript.Contains("/download") && pyScript.Contains("/upload"),
            "Local Speed Test generates interoperable Python 3 peer instructions with peer allowlist");

        // ====================================================================
        // 4. LATENCY UNDER LOAD (simulated measurable increase + same target)
        // ====================================================================
        var loadPlan=new LatencyUnderLoadPlan("1.1.1.1","Simulated load path",IdleSeconds:1,DownloadSeconds:1,UploadSeconds:1,
            DownloadCapBytes:50_000_000,UploadCapBytes:20_000_000,IsMetered:true);
        check(loadPlan.TotalSeconds==3 && loadPlan.PreStartSummary.Contains("70 MB") && loadPlan.IsMetered,
            "Latency Under Load plan reports duration, estimated data usage, and metered link flag before starting");

        bool blocked=false;
        try
        {
            await LatencyUnderLoadEngine.RunAsync(loadPlan,(_,_)=>throw new Exception("Unexpected probe"),
                (_,_,_)=>throw new Exception(),(_,_,_)=>throw new Exception(),null,CancellationToken.None);
        }
        catch(InvalidOperationException){blocked=true;}
        check(blocked,"Metered plans stop before probing");
        loadPlan=loadPlan with { IsMetered=false };
        int activeProbes=0;
        bool transferFailed=false;
        try
        {
            await LatencyUnderLoadEngine.RunAsync(loadPlan with {IdleSeconds=1},
                async (_,token)=>{
                    Interlocked.Increment(ref activeProbes);
                    try{await Task.Delay(3000,token);return 1d;}
                    finally{Interlocked.Decrement(ref activeProbes);}
                },(_,_,_)=>throw new IOException("fixture"),(_,_,_)=>throw new Exception(),null,CancellationToken.None);
        }
        catch(IOException){transferFailed=true;}
        check(transferFailed && activeProbes==0,"Failed transfer drains the outstanding probe before returning");
        var empty=await LatencyUnderLoadEngine.RunAsync(loadPlan,(_,_)=>Task.FromResult<double?>(10),
            (_,_,_)=>Task.FromResult((0L,0d)),(_,_,_)=>Task.FromResult((0L,0d)),null,CancellationToken.None,isSimulated:true);
        check(empty.DownloadIncreaseMs==null && empty.UploadIncreaseMs==null && empty.PlainSummary.Contains("Insufficient"),
            "No performance verdict for empty load phases");

        var observedTargets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int phase=0; // 0=idle, 1=download, 2=upload
        var loadResult=await LatencyUnderLoadEngine.RunAsync(
            loadPlan,
            probeLatencyMs:(target,ct)=>
            {
                observedTargets.Add(target);
                double rtt=phase switch { 1=>55.0, 2=>90.0, _=>10.0 };
                return Task.FromResult<double?>(rtt);
            },
            runDownloadLoad:async (dur,cap,ct)=>
            {
                phase=1;
                try{await Task.Delay(TimeSpan.FromMilliseconds(450),ct);}catch(OperationCanceledException){}
                phase=0;
                return (12_000_000L,0.45);
            },
            runUploadLoad:async (dur,cap,ct)=>
            {
                phase=2;
                try{await Task.Delay(TimeSpan.FromMilliseconds(450),ct);}catch(OperationCanceledException){}
                phase=0;
                return (6_000_000L,0.45);
            },
            progress:null,
            ct:CancellationToken.None,
            probeInterval:TimeSpan.FromMilliseconds(60),
            isSimulated:true);

        check(observedTargets.Count==1 && observedTargets.Contains("1.1.1.1") &&
              loadResult.Idle.MedianMs is >=9.5 and <=10.5 &&
              loadResult.DownloadLoaded.MedianMs is >=54.5 and <=55.5 &&
              loadResult.UploadLoaded.MedianMs is >=89.5 and <=90.5 &&
              loadResult.DownloadIncreaseMs is >=44.5 and <=45.5 &&
              loadResult.UploadIncreaseMs is >=79.5 and <=80.5 &&
              loadResult.IsSimulated &&
              loadResult.PlainSummary.StartsWith("[Simulated check]",StringComparison.Ordinal) &&
              loadResult.Caveat.Contains("does not prove which specific device",StringComparison.OrdinalIgnoreCase),
            "Latency Under Load uses identical target across all 3 phases, detects measurable download/upload latency increases, and includes honest impact caveat");

        // Cancellation mid-test
        using var loadCancelCts=new CancellationTokenSource(TimeSpan.FromMilliseconds(180));
        bool loadCanceled=false;
        try
        {
            await LatencyUnderLoadEngine.RunAsync(
                loadPlan,
                probeLatencyMs:async (_,ct)=>{await Task.Delay(40,ct);return 12.0;},
                runDownloadLoad:async (_,_,ct)=>{await Task.Delay(2000,ct);return (0,1);},
                runUploadLoad:async (_,_,ct)=>{await Task.Delay(2000,ct);return (0,1);},
                progress:null,ct:loadCancelCts.Token,probeInterval:TimeSpan.FromMilliseconds(40),isSimulated:true);
        }
        catch(OperationCanceledException){loadCanceled=true;}
        check(loadCanceled,"Latency Under Load honors cancellation cleanly");
    }
}

