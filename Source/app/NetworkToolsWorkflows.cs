using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetworkLedger;

// ============================================================================
// 1. CONNECTION DROP RECORDER
// ============================================================================

enum DropEntryKind
{
    Sample,
    AdapterChanged,
    WifiChanged,
    SleepGap,
    MissingGap
}

sealed record DropProbeInput(
    DateTimeOffset Timestamp,
    string AdapterName,
    string AdapterStatus,
    string LocalIp,
    string GatewayIp,
    string WifiSsid,
    int? WifiSignalPercent,
    bool GatewayOk,
    int? GatewayMs,
    string GatewayStatus,
    bool InternetOk,
    int? InternetMs,
    string InternetStatus,
    bool DnsOk,
    int? DnsMs,
    string DnsStatus);

sealed record DropTimelineEntry(
    DateTimeOffset Timestamp,
    DropEntryKind Kind,
    string GatewayText,
    string InternetText,
    string DnsText,
    string NetworkText,
    string Summary,
    string TechnicalDetail,
    bool HasIssue)
{
    public string TimeText=>Timestamp.ToLocalTime().ToString("HH:mm:ss",CultureInfo.InvariantCulture);
    public string KindLabel=>Kind switch
    {
        DropEntryKind.AdapterChanged=>"Adapter",
        DropEntryKind.WifiChanged=>"Wi-Fi",
        DropEntryKind.SleepGap=>"Sleep gap",
        DropEntryKind.MissingGap=>"Missing gap",
        _=>HasIssue?"Issue":"OK"
    };
}

sealed class DropRecorderSession
{
    readonly List<DropTimelineEntry> entries=[];
    DropProbeInput? lastSample;
    int gatewayReplies,internetReplies,dnsReplies;
    readonly TimeSpan sampleInterval;
    readonly TimeSpan maxDuration;
    string lastAdapterSig="";
    string lastWifiSig="";
    DateTimeOffset? lastTimestamp;
    bool justSlept;
    int gwConsecFail,netConsecFail,dnsConsecFail;

    public string InternetTarget { get; }
    public string DnsDomain { get; }
    public bool IsSimulated { get; }
    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? StoppedAt { get; private set; }
    public IReadOnlyList<DropTimelineEntry> Entries=>entries;
    public int SampleCount { get; private set; }
    public int ConfirmedRouterEpisodes { get; private set; }
    public int ConfirmedUpstreamEpisodes { get; private set; }
    public int ConfirmedDnsOnlyEpisodes { get; private set; }
    public int TransientSingleMisses { get; private set; }
    public int GapCount { get; private set; }
    public int AdapterOrWifiChanges { get; private set; }

    public DropRecorderSession(string internetTarget,string dnsDomain,TimeSpan sampleInterval,TimeSpan maxDuration,bool isSimulated=false,DateTimeOffset? startedAt=null)
    {
        InternetTarget=string.IsNullOrWhiteSpace(internetTarget)?"1.1.1.1":internetTarget.Trim();
        DnsDomain=string.IsNullOrWhiteSpace(dnsDomain)?"cloudflare.com":dnsDomain.Trim();
        this.sampleInterval=sampleInterval<TimeSpan.FromSeconds(1)?TimeSpan.FromSeconds(1):sampleInterval;
        this.maxDuration=maxDuration<TimeSpan.FromSeconds(10)?TimeSpan.FromSeconds(10):maxDuration;
        IsSimulated=isSimulated;
        StartedAt=startedAt??DateTimeOffset.Now;
    }

    public void Stop(DateTimeOffset? at=null)=>StoppedAt=at??DateTimeOffset.Now;

    public DropTimelineEntry RecordSleepGap(DateTimeOffset at,string reason="PC sleep / resume — recording paused during sleep")
    {
        justSlept=true;
        lastTimestamp=at;
        gwConsecFail=netConsecFail=dnsConsecFail=0;
        GapCount++;
        var entry=new DropTimelineEntry(at,DropEntryKind.SleepGap,"—","—","—","Gap",reason,"System power state transition; samples during sleep were not collected.",true);
        entries.Add(entry);
        return entry;
    }

    public IReadOnlyList<DropTimelineEntry> RecordSample(DropProbeInput input)
    {
        var added=new List<DropTimelineEntry>();
        // Detect missing samples gap when elapsed time exceeds 3x sample interval without a recorded sleep gap.
        if(lastTimestamp is { } prev)
        {
            var elapsed=input.Timestamp-prev;
            if(!justSlept && elapsed>sampleInterval*3)
            {
                GapCount++;
                gwConsecFail=netConsecFail=dnsConsecFail=0;
                var gap=new DropTimelineEntry(
                    input.Timestamp,
                    DropEntryKind.MissingGap,
                    "—","—","—","Gap",
                    $"Missing samples gap ({elapsed.TotalSeconds:F0} s elapsed — system busy or suspended).",
                    $"Previous sample at {prev.ToLocalTime():HH:mm:ss}; expected ~{sampleInterval.TotalSeconds:F0} s interval.",
                    true);
                entries.Add(gap);
                added.Add(gap);
            }
        }
        justSlept=false;
        lastTimestamp=input.Timestamp;

        string adapterSig=$"{input.AdapterName}|{input.AdapterStatus}|{input.LocalIp}|{input.GatewayIp}";
        string wifiSig=input.WifiSsid;
        if(lastAdapterSig!="" && adapterSig!=lastAdapterSig)
        {
            AdapterOrWifiChanges++;
            var chg=new DropTimelineEntry(
                input.Timestamp,
                DropEntryKind.AdapterChanged,
                "—","—","—",
                FormatNetworkColumn(input),
                $"Adapter changed: {input.AdapterName} ({input.AdapterStatus}, IP {OrDash(input.LocalIp)}, GW {OrDash(input.GatewayIp)}).",
                $"Previous adapter state: {lastAdapterSig} -> Current: {adapterSig}",
                true);
            entries.Add(chg);
            added.Add(chg);
        }
        if(lastWifiSig!="" && wifiSig!=lastWifiSig)
        {
            AdapterOrWifiChanges++;
            string wifiDesc=string.IsNullOrWhiteSpace(wifiSig)
                ?$"Wi-Fi name unavailable (was {lastWifiSig})."
                :$"Wi-Fi changed from {lastWifiSig} to {wifiSig}.";
            var chg=new DropTimelineEntry(
                input.Timestamp,
                DropEntryKind.WifiChanged,
                "—","—","—",
                FormatNetworkColumn(input),
                wifiDesc,
                $"Wi-Fi SSID transition: '{lastWifiSig}' -> '{wifiSig}'",
                true);
            entries.Add(chg);
            added.Add(chg);
        }
        else if(lastWifiSig=="" && wifiSig!="" && SampleCount>0)
        {
            AdapterOrWifiChanges++;
            var chg=new DropTimelineEntry(
                input.Timestamp,
                DropEntryKind.WifiChanged,
                "—","—","—",
                FormatNetworkColumn(input),
                $"Wi-Fi connected to {wifiSig}.",
                $"Wi-Fi SSID transition: (none) -> '{wifiSig}'",
                false);
            entries.Add(chg);
            added.Add(chg);
        }
        if(lastAdapterSig!="" && (adapterSig!=lastAdapterSig || wifiSig!=lastWifiSig))
            gwConsecFail=netConsecFail=dnsConsecFail=0;
        lastAdapterSig=adapterSig;
        lastWifiSig=wifiSig;

        int prevGwFail=gwConsecFail,prevNetFail=netConsecFail,prevDnsFail=dnsConsecFail;
        gwConsecFail=input.GatewayOk || input.GatewayIp==""?0:gwConsecFail+1;
        netConsecFail=input.InternetOk || !input.GatewayOk?0:netConsecFail+1;
        dnsConsecFail=input.DnsOk || !input.GatewayOk || !input.InternetOk?0:dnsConsecFail+1;

        bool recovered=(prevGwFail>=2 && input.GatewayOk) || (prevNetFail>=2 && input.InternetOk) || (prevDnsFail>=2 && input.DnsOk);
        bool singleTransientRecovery=(prevGwFail==1 && input.GatewayOk) || (prevNetFail==1 && input.InternetOk) || (prevDnsFail==1 && input.DnsOk);
        if(singleTransientRecovery) TransientSingleMisses++;

        if(gwConsecFail==2) ConfirmedRouterEpisodes++;
        else if(input.GatewayOk && netConsecFail==2 && !input.DnsOk) ConfirmedUpstreamEpisodes++;
        else if(input.GatewayOk && netConsecFail==2 && input.DnsOk) ConfirmedUpstreamEpisodes++;
        else if(input.GatewayOk && input.InternetOk && dnsConsecFail==2) ConfirmedDnsOnlyEpisodes++;

        string summary;
        bool hasIssue=false;
        if(input.GatewayIp=="")
        {
            hasIssue=true;
            summary="Gateway unavailable for testing. See internet and DNS results separately.";
        }
        else if(!input.GatewayOk)
        {
            hasIssue=true;
            summary=gwConsecFail==1
                ?"Single missed gateway check — not yet proof of a disconnect (watching for repeat loss)."
                :$"Gateway did not respond ({gwConsecFail} consecutive); local Wi-Fi, cable, or router link may be interrupted.";
        }
        else if(!input.InternetOk && !input.DnsOk)
        {
            hasIssue=true;
            summary=netConsecFail==1
                ?"Gateway responded; single missed internet & DNS check — not yet proof of a disconnect."
                :$"Gateway responded; internet check failed ({netConsecFail} consecutive). Path beyond the router may be affected (does not prove ISP fault).";
        }
        else if(!input.InternetOk && input.DnsOk)
        {
            hasIssue=true;
            summary=netConsecFail==1
                ?"Gateway and DNS responded; single missed internet ping — transient loss possible."
                :$"Gateway and DNS responded; internet ping failed ({netConsecFail} consecutive) — target may drop or rate-limit ICMP.";
        }
        else if(!input.DnsOk)
        {
            hasIssue=true;
            summary=dnsConsecFail==1
                ?"Gateway and internet responded; single DNS lookup failed — watching for repeat failure."
                :$"Gateway and internet responded; DNS lookup failed ({dnsConsecFail} consecutive). Check configured DNS resolver.";
        }
        else if(recovered)
        {
            summary="Connectivity recovered — gateway, internet, and DNS all responded.";
        }
        else
        {
            summary="Gateway, internet, and DNS responded normally.";
        }

        string gwText=input.GatewayOk?(input.GatewayMs is { } gm?$"{gm} ms":"OK"):$"Fail ({input.GatewayStatus})";
        string netText=input.InternetOk?(input.InternetMs is { } nm?$"{nm} ms":"OK"):$"Fail ({input.InternetStatus})";
        string dnsText=input.DnsOk?(input.DnsMs is { } dm?$"{dm} ms":"OK"):$"Fail ({input.DnsStatus})";
        string tech=$"Adapter={input.AdapterName} ({input.AdapterStatus}) IP={OrDash(input.LocalIp)} GW={OrDash(input.GatewayIp)} WiFi={OrDash(input.WifiSsid)} | GW={input.GatewayStatus} ({input.GatewayMs?.ToString()??"—"}ms) | Net({InternetTarget})={input.InternetStatus} ({input.InternetMs?.ToString()??"—"}ms) | DNS({DnsDomain})={input.DnsStatus} ({input.DnsMs?.ToString()??"—"}ms)";

        SampleCount++;
        lastSample=input;
        if(input.GatewayOk) gatewayReplies++;
        if(input.InternetOk) internetReplies++;
        if(input.DnsOk) dnsReplies++;
        var row=new DropTimelineEntry(input.Timestamp,DropEntryKind.Sample,gwText,netText,dnsText,FormatNetworkColumn(input),summary,tech,hasIssue);
        entries.Add(row);
        added.Add(row);
        return added;
    }

    static string OrDash(string? s)=>string.IsNullOrWhiteSpace(s)?"—":s;

    static string FormatNetworkColumn(DropProbeInput i)
    {
        if(!string.IsNullOrWhiteSpace(i.WifiSsid))
            return i.WifiSignalPercent is { } sig?$"{i.WifiSsid} ({sig}%)":i.WifiSsid;
        return string.IsNullOrWhiteSpace(i.AdapterName)?"—":i.AdapterName;
    }

    public string BuildSummaryText()
    {
        string mode=IsSimulated?"[Simulated check] ":"";
        if(SampleCount==0 && entries.Count==0)
            return mode+"Ready. Start a time-limited recording session to log gateway, internet, DNS, and adapter/Wi-Fi changes side by side.";
        int confirmedTotal=ConfirmedRouterEpisodes+ConfirmedUpstreamEpisodes+ConfirmedDnsOnlyEpisodes;
        string headline=confirmedTotal==0
            ?(TransientSingleMisses>0
                ?$"No sustained disconnects recorded ({TransientSingleMisses} isolated single miss{(TransientSingleMisses==1?"":"es")} observed — not proof of a disconnect)."
                :"No repeated probe failures recorded during this session.")
            :$"Recorded {confirmedTotal} sustained issue episode{(confirmedTotal==1?"":"s")} " +
             $"(router/local: {ConfirmedRouterEpisodes}, beyond gateway: {ConfirmedUpstreamEpisodes}, DNS-only: {ConfirmedDnsOnlyEpisodes}).";
        var notes=new List<string>{mode+headline};
        if(AdapterOrWifiChanges>0) notes.Add($"{AdapterOrWifiChanges} adapter/Wi-Fi change{(AdapterOrWifiChanges==1?"":"s")}.");
        if(GapCount>0) notes.Add($"{GapCount} sleep or missing-sample gap{(GapCount==1?"":"s")}.");
        notes.Add("Single missed pings are not treated as proof of a disconnect, and failures beyond the gateway do not prove ISP fault.");
        return string.Join(" ",notes);
    }

    public string BuildTechnicalDetails()
    {
        int total=SampleCount,gwOk=gatewayReplies,netOk=internetReplies,dnsOk=dnsReplies;
        var sb=new StringBuilder();
        sb.AppendLine($"Mode: {(IsSimulated?"Simulated":"Live Windows session")}");
        sb.AppendLine($"Started: {StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}  ·  Stopped: {(StoppedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz",CultureInfo.InvariantCulture)??"Running")}");
        sb.AppendLine($"Targets: Internet={InternetTarget}  ·  DNS={DnsDomain}  ·  Interval={sampleInterval.TotalSeconds:F0}s  ·  Limit={maxDuration.TotalMinutes:F0} min");
        sb.AppendLine($"Samples: {total}  ·  Gateway OK: {gwOk}/{total}  ·  Internet OK: {netOk}/{total}  ·  DNS OK: {dnsOk}/{total}");
        sb.AppendLine($"Episodes (>=2 consecutive): Router/Local={ConfirmedRouterEpisodes}, Beyond-Gateway={ConfirmedUpstreamEpisodes}, DNS-only={ConfirmedDnsOnlyEpisodes}");
        sb.AppendLine($"Isolated single misses: {TransientSingleMisses}  ·  Adapter/Wi-Fi changes: {AdapterOrWifiChanges}  ·  Gaps: {GapCount}");
        if(lastSample is { } last)
            sb.AppendLine($"Last network: Adapter={OrDash(last.AdapterName)} ({last.AdapterStatus}) · Local IP={OrDash(last.LocalIp)} · Gateway={OrDash(last.GatewayIp)} · Wi-Fi={OrDash(last.WifiSsid)}");
        return sb.ToString().TrimEnd();
    }

    public string FormatReport(bool redact)
    {
        var sb=new StringBuilder();
        sb.AppendLine("Network Ledger — Connection Drop Recorder Report");
        sb.AppendLine($"Generated: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Mode: {(IsSimulated?"Simulated check":"Live recording")}");
        sb.AppendLine($"Redacted: {(redact?"Yes (network names, adapter names, and IP addresses masked)":"No")}");
        sb.AppendLine();
        sb.AppendLine("SUMMARY");
        sb.AppendLine(BuildSummaryText());
        sb.AppendLine();
        sb.AppendLine("TECHNICAL DETAILS");
        if(!redact) sb.AppendLine(BuildTechnicalDetails());
        else sb.AppendLine($"Samples: {SampleCount} | Gateway OK: {gatewayReplies} | Internet OK: {internetReplies} | DNS OK: {dnsReplies}");
        sb.AppendLine();
        sb.AppendLine("TIMELINE");
        sb.AppendLine("Time      | Type        | Gateway        | Internet       | DNS            | Network            | Summary");
        sb.AppendLine(new string('-',115));
        // Emit only known-safe fields. Targets, adapter changes and exception messages can contain identifiers.
        var networks=new Dictionary<string,int>();
        foreach(var e in entries)
        {
            if(!redact)
            {
                sb.AppendLine($"{e.TimeText,-9} | {e.KindLabel,-11} | {e.GatewayText,-14} | {e.InternetText,-14} | {e.DnsText,-14} | {e.NetworkText,-18} | {e.Summary}");
                continue;
            }
            static string Result(string value)=>value.StartsWith("Fail",StringComparison.Ordinal)?"Miss":value;
            if(!networks.ContainsKey(e.NetworkText)) networks[e.NetworkText]=networks.Count+1;
            string note=e.Kind==DropEntryKind.Sample?e.Summary:e.KindLabel;
            sb.AppendLine($"{e.TimeText,-9} | {e.KindLabel,-11} | {Result(e.GatewayText)} [REDACTED-GATEWAY] | {Result(e.InternetText)} | {Result(e.DnsText)} | [REDACTED-NETWORK-{networks[e.NetworkText]}] | {note}");
        }
        return sb.ToString();
    }
}

// ============================================================================
// 2. NEARBY DEVICE DIAGNOSTICS
// ============================================================================

sealed record NearbyServiceOption(string Label,int Port)
{
    public override string ToString()=>Label;
}

sealed record SubnetCheckResult(bool Valid,bool SameSubnet,string LocalCidr,string TargetIp,string PlainSummary,string TechnicalDetail);

sealed record NearbyCheckItem(string Category,string Status,string PlainDetail,bool IsManual=false);

sealed record NearbyDiagnosticReport(
    string TargetIp,
    string TargetLabel,
    string ActiveAdapterSummary,
    SubnetCheckResult Subnet,
    string PlainVerdict,
    IReadOnlyList<NearbyCheckItem> Checks,
    IReadOnlyList<NearbyCheckItem> QuickShareChecklist,
    string TechnicalDetails,
    bool IsSimulated);

static class NearbyDiagnostics
{
    public static readonly IReadOnlyList<NearbyServiceOption> ServicePresets=[
        new("SMB File Sharing (TCP 445)",445),
        new("HTTP Web UI (TCP 80)",80),
        new("HTTPS Web UI (TCP 443)",443),
        new("Network Printer RAW (TCP 9100)",9100),
        new("Network Printer IPP (TCP 631)",631),
        new("SSH (TCP 22)",22),
        new("Remote Desktop / RDP (TCP 3389)",3389)
    ];

    public static bool IsPrivateOrLocalIpv4(string? ipText,bool allowLoopback=false)
    {
        if(string.IsNullOrWhiteSpace(ipText) || !IPAddress.TryParse(ipText.Trim(),out var ip) || ip.AddressFamily!=AddressFamily.InterNetwork)
            return false;
        if(ip.ToString()!=ipText.Trim()) return false;
        var b=ip.GetAddressBytes();
        if(b[0]==10) return true;
        if(b[0]==172 && b[1]>=16 && b[1]<=31) return true;
        if(b[0]==192 && b[1]==168) return true;
        if(b[0]==169 && b[1]==254) return true;
        if(allowLoopback && b[0]==127) return true;
        return false;
    }

    static IEnumerable<AdapterIpDetail> Addresses(IEnumerable<AdapterIpDetail> adapters)
    {
        foreach(var a in adapters.Where(a=>a.Status=="Up"))
        {
            var ips=a.Ipv4Addresses.Split(',',StringSplitOptions.TrimEntries);
            var masks=a.SubnetMasks.Split(',',StringSplitOptions.TrimEntries);
            for(int i=0;i<Math.Min(ips.Length,masks.Length);i++)
                if(NetworkTools.ValidIPv4(ips[i]) && NetworkTools.ValidIPv4(masks[i]))
                    yield return a with { Ipv4Addresses=ips[i],SubnetMasks=masks[i] };
        }
    }

    public static AdapterIpDetail? AdapterForPeer(IEnumerable<AdapterIpDetail> adapters,string target)=>
        Addresses(adapters).OrderByDescending(a=>CheckSubnet(a.Ipv4Addresses,a.SubnetMasks,target).SameSubnet)
            .ThenByDescending(a=>a.Gateways!="—").FirstOrDefault();

    public static bool IsBroadcastOrNetwork(IEnumerable<AdapterIpDetail> adapters,string target)
    {
        var ip=IPAddress.Parse(target).GetAddressBytes();
        foreach(var a in Addresses(adapters))
        {
            if(!CheckSubnet(a.Ipv4Addresses,a.SubnetMasks,target).SameSubnet) continue;
            var mask=IPAddress.Parse(a.SubnetMasks).GetAddressBytes();
            if(mask[3]>=254) continue;
            if(ip.Zip(mask).All(b=>(b.First | b.Second)==255) || ip.Zip(mask).All(b=>(b.First & ~b.Second)==0)) return true;
        }
        return false;
    }

    public static SubnetCheckResult CheckSubnet(string? localIpText,string? maskText,string? targetIpText)
    {
        if(!IPAddress.TryParse(localIpText?.Trim(),out var localIp) || localIp.AddressFamily!=AddressFamily.InterNetwork ||
           !IPAddress.TryParse(maskText?.Trim(),out var maskIp) || maskIp.AddressFamily!=AddressFamily.InterNetwork ||
           !IPAddress.TryParse(targetIpText?.Trim(),out var targetIp) || targetIp.AddressFamily!=AddressFamily.InterNetwork)
        {
            return new(false,false,"—",targetIpText??"—",
                "Could not compare subnets because either the active adapter IPv4/mask or the target IPv4 address is missing or invalid.",
                $"local={localIpText ?? "none"}, mask={maskText ?? "none"}, target={targetIpText ?? "none"}");
        }
        var lb=localIp.GetAddressBytes();
        var mb=maskIp.GetAddressBytes();
        var tb=targetIp.GetAddressBytes();
        int prefix=0;
        byte[] netL=new byte[4],netT=new byte[4];
        bool same=true;
        for(int i=0;i<4;i++)
        {
            netL[i]=(byte)(lb[i] & mb[i]);
            netT[i]=(byte)(tb[i] & mb[i]);
            if(netL[i]!=netT[i]) same=false;
            prefix+=System.Numerics.BitOperations.PopCount(mb[i]);
        }
        string localNet=new IPAddress(netL).ToString();
        string targetNet=new IPAddress(netT).ToString();
        string cidr=$"{localNet}/{prefix}";
        string plain=same
            ?$"Both addresses appear to be on the same local subnet ({cidr})."
            :$"Addresses appear to be on different subnets (this PC: {localNet}/{prefix}, target network: {targetNet}/{prefix}). Traffic must cross a router, and local discovery (mDNS, SSDP, Quick Share) typically does not cross subnets.";
        string tech=$"Local={localIp}/{prefix} (mask {maskIp}, network {localNet}) vs Target={targetIp} (masked network {targetNet}) -> SameSubnet={same}";
        return new(true,same,cidr,targetIp.ToString(),plain,tech);
    }

    public static NearbyDiagnosticReport Evaluate(
        AdapterIpDetail? adapter,
        string targetIp,
        string targetLabel,
        string serviceLabel,
        int servicePort,
        bool pingOk,
        long? pingMs,
        string pingStatus,
        bool tcpOpen,
        bool tcpRefused,
        double? tcpMs,
        string tcpStatus,
        IReadOnlyList<SharingCheckItem> localSharingChecks,
        IReadOnlyList<string> ledgerRuleHits,
        bool isSimulated=false)
    {
        string localIp=adapter?.Ipv4Addresses.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).FirstOrDefault(v=>NetworkTools.ValidIPv4(v))??"";
        string localMask=adapter?.SubnetMasks.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).FirstOrDefault(v=>NetworkTools.ValidIPv4(v))??"";
        var subnet=CheckSubnet(localIp,localMask,targetIp);
        string adapterText=adapter==null
            ?"No active IPv4 adapter detected."
            :$"{adapter.Name} ({adapter.Status}) · IPv4 {OrNone(localIp)} / {OrNone(localMask)} · Gateway {OrNone(adapter.Gateways)}";

        var checks=new List<NearbyCheckItem>
        {
            new("Active adapter",adapter?.Status=="Up"?"Verified":"Check",adapterText),
            new("Subnet match",subnet.Valid?(subnet.SameSubnet?"Same subnet":"Different subnet"):"Unverified",subnet.PlainSummary),
            new("Ping (ICMP)",pingOk?"Replied":"No reply",
                pingOk?$"ICMP ping replied from {targetIp} in {pingMs} ms."
                      :$"No ICMP ping reply from {targetIp} ({pingStatus}). Many phones, Windows PCs, and smart devices ignore ping even when online."),
            new($"Direct service ({serviceLabel})",
                tcpOpen?"Responded":tcpRefused?"Refused":"No response",
                tcpOpen?$"Direct TCP connection to {targetIp}:{servicePort} succeeded in {tcpMs:F0} ms."
                :tcpRefused?$"Host {targetIp} actively refused TCP port {servicePort} — the device is reachable on the network, but that service is not listening."
                :$"No response on TCP port {servicePort} ({tcpStatus}). This was not confirmed; the port may be closed, filtered, or blocked.")
        };

        if(servicePort==0) checks[^1]=new("Direct service","Skipped","No TCP service selected.");

        // Read-only local Windows Firewall & Network Profile info (no automatic fixes!)
        var profileCheck=localSharingChecks.FirstOrDefault(c=>c.Key.StartsWith("profile:",StringComparison.Ordinal));
        var fwDiscovery=localSharingChecks.FirstOrDefault(c=>c.Key=="fw_discovery");
        var fwFileshare=localSharingChecks.FirstOrDefault(c=>c.Key=="fw_fileshare");
        string fwSummary;
        string fwStatus="Verified";
        if(profileCheck==null || fwDiscovery==null || fwFileshare==null || localSharingChecks.Any(c=>c.Severity==ShareHealthSeverity.Warning))
        {
            fwStatus="Unverified";
            fwSummary="Local sharing checks are incomplete. See technical details for available results.";
        }
        else
        {
            var issues=localSharingChecks.Where(c=>c.Severity==ShareHealthSeverity.Issue).Select(c=>c.Title).ToList();
            if(issues.Count==0)
                fwSummary="Local sharing checks reported no issues. This does not establish the effective firewall policy for this connection.";
            else
            {
                fwStatus="Attention";
                fwSummary="Local Windows items that may affect discovery or sharing (read-only check; no changes made): "+string.Join("; ",issues)+".";
            }
        }
        checks.Add(new("Windows Firewall & Profile",fwStatus,fwSummary));

        string ledgerSummary=ledgerRuleHits.Count==0
            ?$"No exact matches in available rules for {targetIp}. Other policies or ranges may apply."
            :"Potentially relevant rules (effect on this test unconfirmed): "+string.Join("; ",ledgerRuleHits)+".";
        checks.Add(new("Network Ledger Rules",ledgerRuleHits.Count==0?"No match":"Possible match",ledgerSummary));

        // Plain-language honest verdict
        string verdict;
        if(servicePort==0)
            verdict=pingOk?$"Ping replied from {targetIp}. Discovery and services were not tested."
                :$"No ping reply from {targetIp}. This does not prove the device is offline. Discovery and services were not tested.";
        else if(!pingOk && tcpOpen)
        {
            verdict=$"Direct service connection to {targetIp}:{servicePort} succeeded even though ping did not reply. The device is reachable on this network. If Windows or Network Ledger still cannot find it automatically, local discovery (mDNS/SSDP, Public network profile, or router AP/client isolation) may be the issue.";
        }
        else if(pingOk && tcpOpen)
        {
            verdict=$"Direct reachability and {serviceLabel} both responded at {targetIp}. If the device still does not appear automatically in discovery or sharing, local discovery settings or network profile rules may be the issue.";
        }
        else if(tcpRefused)
        {
            verdict=$"The peer at {targetIp} responded with a TCP refusal on port {servicePort}{(pingOk?" and replied to ping":" (and ignored ping)")}. The device is reachable, though {serviceLabel} does not appear to be accepting connections on that port.";
        }
        else if(pingOk)
        {
            verdict=$"Ping replied from {targetIp}, but TCP port {servicePort} did not respond ({tcpStatus}). The device is reachable, while {serviceLabel} could not be confirmed (it may be turned off or blocked by the device's firewall).";
        }
        else
        {
            verdict=$"Direct reachability to {targetIp} could not be confirmed: neither ICMP ping ({pingStatus}) nor TCP port {servicePort} ({tcpStatus}) received a response. This does not prove the device is offline — it may be sleeping, filtering probes, on a different/guest subnet, or using a different IP.";
        }
        if(isSimulated) verdict="[Simulated check] "+verdict;

        // Quick Share checklist — report Bluetooth and receiver visibility strictly as manual checks unless directly verified.
        var quickShare=new List<NearbyCheckItem>
        {
            new("Bluetooth enabled on both devices","Manual check","Manual check (not directly verified by Network Ledger): confirm Bluetooth is turned on on this PC and the target device for Quick Share / Nearby Sharing discovery.",IsManual:true),
            new("Receiver visibility setting","Manual check","Manual check (not directly verified by Network Ledger): confirm the receiving device is awake and Quick Share / Nearby Sharing visibility is set to Everyone, Contacts, or Your devices as appropriate.",IsManual:true),
            new("Same local network / subnet",subnet.Valid?(subnet.SameSubnet?"Verified OK":"Different subnet"):"Manual check",subnet.PlainSummary,IsManual:!subnet.Valid),
            new("Windows Network Profile (Private)",
                profileCheck==null?"Manual check":profileCheck.Severity==ShareHealthSeverity.Ok?"Verified OK":"Public profile",
                profileCheck?.Detail??"Manual check: verify Windows Settings → Network & Internet uses a Private profile on trusted networks.",
                IsManual:profileCheck==null)
        };

        var tech=new StringBuilder();
        tech.AppendLine($"Mode: {(isSimulated?"Simulated":"Live Windows diagnostic (read-only)")}");
        tech.AppendLine($"Target: {(string.IsNullOrWhiteSpace(targetLabel)?targetIp:$"{targetLabel} ({targetIp})")}");
        tech.AppendLine($"Adapter: {adapterText}");
        tech.AppendLine($"Subnet: {subnet.TechnicalDetail}");
        tech.AppendLine($"ICMP Ping: ok={pingOk}, rtt={pingMs?.ToString()??"—"}ms, status={pingStatus}");
        if(servicePort!=0) tech.AppendLine($"Direct TCP: port={servicePort} ({serviceLabel}), open={tcpOpen}, refused={tcpRefused}, rtt={tcpMs?.ToString("F1",CultureInfo.InvariantCulture)??"—"}ms, status={tcpStatus}");
        if(fwDiscovery!=null) tech.AppendLine($"Firewall Discovery: {fwDiscovery.StatusLabel} — {fwDiscovery.Detail}");
        if(fwFileshare!=null) tech.AppendLine($"Firewall File Sharing: {fwFileshare.StatusLabel} — {fwFileshare.Detail}");
        if(ledgerRuleHits.Count>0) tech.AppendLine("Network Ledger rules: "+string.Join(" | ",ledgerRuleHits));

        return new(targetIp,targetLabel,adapterText,subnet,verdict,checks,quickShare,tech.ToString().TrimEnd(),isSimulated);
    }

    static string OrNone(string? s)=>string.IsNullOrWhiteSpace(s)?"—":s;
}

// ============================================================================
// 3. LOCAL NETWORK SPEED TEST (INTEROPERABLE HTTP/1.1 PEER + OPT-IN RECEIVER)
// ============================================================================

enum LocalSpeedDirection
{
    Both,
    ThisPcToPeer,
    PeerToThisPc
}

sealed record LocalSpeedLeg(
    string DirectionLabel,
    bool Ok,
    double Mbps,
    double DurationSeconds,
    long BytesTransferred,
    string InterfaceUsed,
    string Status)
{
    public string DurationText=>DurationSeconds<0.001?"<1 ms":
        DurationSeconds<1?$"{DurationSeconds*1000:F1} ms":$"{DurationSeconds:F2} s";
}

sealed record LocalSpeedResult(
    string PeerEndpoint,
    string InterfaceUsed,
    LocalSpeedLeg? UploadLeg,
    LocalSpeedLeg? DownloadLeg,
    string PlainSummary,
    string Caveat,
    string TechnicalDetails,
    bool IsSimulated);

static class LocalSpeedPeerInstructions
{
    public const int DefaultPort=5209;
    public const string PathCaveat="These results describe only the tested path between this PC’s selected interface and the chosen peer — not every link, Wi-Fi hop, switch, or internet connection on your network.";

    public static string BuildPythonPeerScript(string bindIp,int port,string allowedPeerIp)
    {
        string safeBind=!NearbyDiagnostics.IsPrivateOrLocalIpv4(bindIp)?"<PEER_LAN_IP>":bindIp.Trim();
        string safeAllow=!NearbyDiagnostics.IsPrivateOrLocalIpv4(allowedPeerIp)?"<THIS_PC_LAN_IP>":allowedPeerIp.Trim();
        return $$"""
            # Run on any peer device (Windows, macOS, Linux, Raspberry Pi, Android Termux) with Python 3.
            # Uses generated in-memory data only (never reads personal files) and restricts access to {{safeAllow}}.
            python3 -c "
            import http.server, time, urllib.parse, json
            BIND='{{safeBind}}'; PORT={{port}}; ALLOW='{{safeAllow}}'; CHUNK=b'\\x55'*65536
            class H(http.server.BaseHTTPRequestHandler):
                def handle(self):
                    self.deadline=min(end,time.monotonic()+35)
                    super().handle()
                def check_time(self):
                    if time.monotonic()>=self.deadline: raise TimeoutError()
                def _ok(self):
                    if ALLOW and self.client_address[0] != ALLOW:
                        self.send_error(403, 'Peer IP not allowed'); return False
                    return True
                def do_GET(self):
                    if not self._ok(): return
                    p=urllib.parse.urlparse(self.path)
                    if p.path=='/health':
                        self.send_response(200); self.end_headers(); self.wfile.write(b'network-ledger-lan-speed/1'); return
                    if p.path=='/download':
                        q=urllib.parse.parse_qs(p.query)
                        secs=min(30.0, max(1.0, float(q.get('seconds',['8'])[0])))
                        maxb=min(2000_000_000, max(65536, int(q.get('maxBytes',['500000000'])[0])))
                        self.send_response(200); self.send_header('Content-Type','application/octet-stream'); self.end_headers()
                        end=min(self.deadline,time.monotonic()+secs); sent=0
                        while time.monotonic()<end and sent<maxb:
                            try:
                                part=CHUNK[:maxb-sent]
                                self.wfile.write(part); sent+=len(part)
                            except OSError: break
                        return
                    self.send_error(404)
                def do_POST(self):
                    if not self._ok(): return
                    if urllib.parse.urlparse(self.path).path!='/upload': self.send_error(404); return
                    t0=time.monotonic(); total=0
                    cl=self.headers.get('Content-Length')
                    if cl is not None:
                        rem=int(cl)
                        if not 0<=rem<=2000000000: return
                        while rem>0:
                            self.check_time()
                            d=self.rfile.read(min(65536,rem))
                            if not d: return
                            total+=len(d); rem-=len(d)
                    else:
                        while True:
                            self.check_time()
                            line=self.rfile.readline(64)
                            if not line: break
                            sz=int(line.strip(),16)
                            if sz<0 or total+sz>2000000000: return
                            if sz==0:
                                self.rfile.readline(64)
                                break
                            rem=sz
                            while rem>0:
                                self.check_time()
                                d=self.rfile.read(min(65536,rem))
                                if not d: return
                                total+=len(d); rem-=len(d)
                            self.rfile.read(2)
                    ms=(time.monotonic()-t0)*1000.0
                    body=json.dumps({'receivedBytes':total,'elapsedMs':round(ms,1)}).encode()
                    self.send_response(200); self.send_header('Content-Type','application/json'); self.send_header('Content-Length',str(len(body))); self.end_headers(); self.wfile.write(body)
                def log_message(self,*a): pass
            print(f'LAN Speed Peer listening on http://{BIND}:{PORT} (allowing {ALLOW}) — 5 minute limit, Ctrl+C to stop')
            class Server(http.server.HTTPServer):
                allow_reuse_address=False
                def verify_request(self,sock,addr):
                    sock.settimeout(5)
                    return addr[0]==ALLOW
            with Server((BIND,PORT),H) as server:
                server.timeout=1
                end=time.monotonic()+300
                while time.monotonic()<end:
                    server.handle_request()
            "
            """;
    }
}

sealed class LocalSpeedReceiver : IDisposable
{
    readonly object gate=new();
    TcpListener? listener;
    CancellationTokenSource? cts;
    Timer? expiryTimer;
    TcpClient? activeClient;
    static readonly byte[] GeneratedChunk=Enumerable.Repeat((byte)0x5A,65536).ToArray();

    public bool IsRunning { get; private set; }
    public string BoundEndpoint { get; private set; }="";
    public string AllowedPeerIp { get; private set; }="";
    public DateTimeOffset? ExpiresAt { get; private set; }
    public int AcceptedRequests { get; private set; }
    public int RejectedPeers { get; private set; }
    public event Action<string>? StatusChanged;

    public void Start(IPAddress bindIp,int port,IPAddress allowedPeerIp,TimeSpan autoStopTimeout,bool stopAfterTest=false,bool allowLoopbackForTests=false)
    {
        if(bindIp.AddressFamily!=AddressFamily.InterNetwork || bindIp.Equals(IPAddress.Any) ||
           !NearbyDiagnostics.IsPrivateOrLocalIpv4(bindIp.ToString(),allowLoopbackForTests))
            throw new ArgumentException("Receiver must bind to a specific private IPv4 interface (never 0.0.0.0 or a public IP).");
        if(allowedPeerIp.AddressFamily!=AddressFamily.InterNetwork || allowedPeerIp.Equals(IPAddress.Any) ||
           !NearbyDiagnostics.IsPrivateOrLocalIpv4(allowedPeerIp.ToString(),allowLoopbackForTests))
            throw new ArgumentException("Allowed peer must be a specific private IPv4 address.");
        if(port is <1024 or >65535)
            throw new ArgumentException("Receiver port must be between 1024 and 65535.");

        Stop();
        var clampedTimeout=TimeSpan.FromMilliseconds(Math.Clamp(autoStopTimeout.TotalMilliseconds,1000,TimeSpan.FromMinutes(15).TotalMilliseconds));
        lock(gate)
        {
            listener=new TcpListener(bindIp,port);
            try{listener.Start(2);}
            catch{listener.Dispose();listener=null;throw;}
            int actualPort=((IPEndPoint)listener.LocalEndpoint).Port;
            cts=new CancellationTokenSource();
            IsRunning=true;
            BoundEndpoint=$"{bindIp}:{actualPort}";
            AllowedPeerIp=allowedPeerIp.ToString();
            ExpiresAt=DateTimeOffset.Now+clampedTimeout;
            AcceptedRequests=0;
            RejectedPeers=0;
            var token=cts.Token;
            var activeListener=listener;
            expiryTimer=new Timer(_=>
            {
                Stop("Receiver auto-stopped after timeout.",activeListener);
            },null,clampedTimeout,Timeout.InfiniteTimeSpan);
            _=Task.Run(()=>AcceptLoopAsync(activeListener,allowedPeerIp,stopAfterTest,token),token);
        }
        StatusChanged?.Invoke($"Receiver listening on {BoundEndpoint} (restricted to peer {AllowedPeerIp}; auto-stops at {ExpiresAt:HH:mm:ss}).");
    }

    async Task AcceptLoopAsync(TcpListener tcp,IPAddress allowedPeer,bool stopAfterTest,CancellationToken token)
    {
        int completedDataLegs=0;
        while(!token.IsCancellationRequested)
        {
            TcpClient? client=null;
            try
            {
                client=await tcp.AcceptTcpClientAsync(token).ConfigureAwait(false);
                lock(gate)
                {
                    if(listener!=tcp) return;
                    activeClient=client;
                }
                var remoteIp=(client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
                if(!allowedPeer.Equals(remoteIp))
                {
                    RejectedPeers++;
                    limit.CancelAfter(500);
                    try
                    {
                        var ns=client.GetStream();
                        await ns.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),limit.Token).ConfigureAwait(false);
                        await GracefulCloseAsync(client,ns).ConfigureAwait(false);
                    }
                    catch(IOException){}
                    catch(OperationCanceledException){}
                    continue;
                }
                AcceptedRequests++;
                limit.CancelAfter(TimeSpan.FromSeconds(35));
                bool dataLeg=await HandleClientAsync(client,limit.Token).ConfigureAwait(false);
                if(dataLeg && stopAfterTest && ++completedDataLegs>=2)
                    Stop("Receiver automatically shut down after test completed.",tcp);
            }
            catch(Exception)
            {
                Stop("Receiver closed after a connection error or timeout.",tcp);
                return;
            }
            finally
            {
                lock(gate) if(activeClient==client) activeClient=null;
                client?.Dispose();
            }
        }
    }

    static async Task<bool> HandleClientAsync(TcpClient client,CancellationToken token)
    {
        using(client)
        {
            client.NoDelay=true;
            await using var stream=client.GetStream();
            var headerBuf=new byte[8192];
            int headerLen=0;
            int headerEnd=-1;
            using var readTimeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            while(headerLen<headerBuf.Length)
            {
                int n=await stream.ReadAsync(headerBuf.AsMemory(headerLen,headerBuf.Length-headerLen),readTimeout.Token).ConfigureAwait(false);
                if(n<=0) return false;
                headerLen+=n;
                headerEnd=FindHeaderEnd(headerBuf.AsSpan(0,headerLen));
                if(headerEnd>=0) break;
            }
            if(headerEnd<0) return false;

            string headerText=Encoding.ASCII.GetString(headerBuf,0,headerEnd);
            var lines=headerText.Split("\r\n",StringSplitOptions.RemoveEmptyEntries);
            if(lines.Length==0) return false;
            var reqParts=lines[0].Split(' ');
            if(reqParts.Length<2) return false;
            string method=reqParts[0];
            string rawPath=reqParts[1];
            string path=rawPath.Split('?',2)[0];
            string query=rawPath.Contains('?')?rawPath.Split('?',2)[1]:"";

            long? contentLength=null;
            bool isChunked=false;
            for(int i=1;i<lines.Length;i++)
            {
                int colon=lines[i].IndexOf(':');
                if(colon<=0) continue;
                string k=lines[i][..colon].Trim();
                string v=lines[i][(colon+1)..].Trim();
                if(k.Equals("Content-Length",StringComparison.OrdinalIgnoreCase) && long.TryParse(v,out long cl))
                    contentLength=cl;
                if(k.Equals("Transfer-Encoding",StringComparison.OrdinalIgnoreCase) && v.Contains("chunked",StringComparison.OrdinalIgnoreCase))
                    isChunked=true;
            }

            if(method=="GET" && path=="/health")
            {
                byte[] body="network-ledger-lan-speed/1"u8.ToArray();
                byte[] resp=Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(resp,token).ConfigureAwait(false);
                await stream.WriteAsync(body,token).ConfigureAwait(false);
                await GracefulCloseAsync(client,stream).ConfigureAwait(false);
                return false;
            }

            if(method=="GET" && path=="/download")
            {
                double secs=ParseQueryDouble(query,"seconds",8.0,0.5,30.0);
                long maxBytes=ParseQueryLong(query,"maxBytes",500_000_000,65536,2_000_000_000);
                byte[] head=Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head,token).ConfigureAwait(false);
                var sw=Stopwatch.StartNew();
                long sent=0;
                while(!token.IsCancellationRequested && sw.Elapsed.TotalSeconds<secs && sent<maxBytes)
                {
                    int toSend=(int)Math.Min(GeneratedChunk.Length,maxBytes-sent);
                    try
                    {
                        await stream.WriteAsync(GeneratedChunk.AsMemory(0,toSend),token).ConfigureAwait(false);
                        sent+=toSend;
                    }
                    catch{break;}
                }
                await GracefulCloseAsync(client,stream).ConfigureAwait(false);
                return true;
            }

            if(method=="POST" && path=="/upload")
            {
                int bodyStart=headerEnd+4;
                int buffered=headerLen-bodyStart;
                var sw=Stopwatch.StartNew();
                long received=0;
                byte[] sink=new byte[65536];
                if(contentLength is <0 or >2_000_000_000 || (contentLength.HasValue==isChunked))
                    throw new InvalidDataException("Invalid upload length.");
                if(contentLength is { } cl)
                {
                    received=Math.Min(cl,buffered);
                    while(!token.IsCancellationRequested && received<cl)
                    {
                        int n=await stream.ReadAsync(sink.AsMemory(0,(int)Math.Min(sink.Length,cl-received)),token).ConfigureAwait(false);
                        if(n<=0) break;
                        received+=n;
                    }
                }
                else if(isChunked)
                {
                    using var readerStream=new PrefixedStream(headerBuf.AsMemory(bodyStart,buffered),stream);
                    received=await DrainChunkedAsync(readerStream,token).ConfigureAwait(false);
                }
                sw.Stop();
                byte[] json=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{receivedBytes=received,elapsedMs=Math.Round(sw.Elapsed.TotalMilliseconds,1)}));
                byte[] resp=Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(resp,token).ConfigureAwait(false);
                await stream.WriteAsync(json,token).ConfigureAwait(false);
                await GracefulCloseAsync(client,stream).ConfigureAwait(false);
                return true;
            }

            await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),token).ConfigureAwait(false);
            await GracefulCloseAsync(client,stream).ConfigureAwait(false);
            return false;
        }
    }

    static async Task GracefulCloseAsync(TcpClient client,NetworkStream stream)
    {
        try
        {
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            client.Client.Shutdown(SocketShutdown.Send);
            using var drainCts=new CancellationTokenSource(250);
            byte[] drain=new byte[256];
            while(await stream.ReadAsync(drain,drainCts.Token).ConfigureAwait(false)>0){}
        }
        catch{}
    }

    static int FindHeaderEnd(ReadOnlySpan<byte> buf)
    {
        for(int i=0;i<=buf.Length-4;i++)
            if(buf[i]=='\r' && buf[i+1]=='\n' && buf[i+2]=='\r' && buf[i+3]=='\n') return i;
        return -1;
    }

    static double ParseQueryDouble(string q,string key,double def,double min,double max)
    {
        foreach(var part in q.Split('&',StringSplitOptions.RemoveEmptyEntries))
        {
            var kv=part.Split('=',2);
            if(kv.Length==2 && kv[0].Equals(key,StringComparison.OrdinalIgnoreCase) &&
               double.TryParse(kv[1],NumberStyles.Float,CultureInfo.InvariantCulture,out double v))
                return Math.Clamp(v,min,max);
        }
        return def;
    }

    static long ParseQueryLong(string q,string key,long def,long min,long max)
    {
        foreach(var part in q.Split('&',StringSplitOptions.RemoveEmptyEntries))
        {
            var kv=part.Split('=',2);
            if(kv.Length==2 && kv[0].Equals(key,StringComparison.OrdinalIgnoreCase) &&
               long.TryParse(kv[1],NumberStyles.Integer,CultureInfo.InvariantCulture,out long v))
                return Math.Clamp(v,min,max);
        }
        return def;
    }

    static async Task<long> DrainChunkedAsync(Stream stream,CancellationToken token)
    {
        long total=0;
        byte[] buf=new byte[65536];
        var line=new List<byte>(32);
        byte[] one=new byte[1];
        async Task<bool> ReadLineAsync()
        {
            line.Clear();
            while(true)
            {
                int r=await stream.ReadAsync(one,token).ConfigureAwait(false);
                if(r<=0) return false;
                if(one[0]=='\n') return true;
                if(one[0]!='\r') line.Add(one[0]);
                if(line.Count>64) return false;
            }
        }
        while(!token.IsCancellationRequested)
        {
            if(!await ReadLineAsync().ConfigureAwait(false)) return total;
            string hex=Encoding.ASCII.GetString(line.ToArray()).Split(';',2)[0].Trim();
            if(!int.TryParse(hex,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out int chunkSize) || chunkSize<=0)
            {
                // Consume trailing headers & final empty CRLF so no unread bytes remain on the socket
                while(await ReadLineAsync().ConfigureAwait(false) && line.Count>0){}
                return total;
            }
            if(chunkSize>2_000_000_000-total) throw new InvalidDataException("Upload limit exceeded.");
            int rem=chunkSize;
            while(rem>0)
            {
                int n=await stream.ReadAsync(buf.AsMemory(0,Math.Min(buf.Length,rem)),token).ConfigureAwait(false);
                if(n<=0) return total;
                rem-=n;
                total+=n;
            }
            // Consume exact trailing CRLF after chunk payload
            int crlf=0;
            while(crlf<2)
            {
                int n=await stream.ReadAsync(buf.AsMemory(crlf,2-crlf),token).ConfigureAwait(false);
                if(n<=0) return total;
                crlf+=n;
            }
        }
        return total;
    }

    sealed class PrefixedStream(ReadOnlyMemory<byte> prefix,Stream inner) : Stream
    {
        int offset;
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position { get=>throw new NotSupportedException(); set=>throw new NotSupportedException(); }
        public override void Flush(){}
        public override int Read(byte[] buffer,int off,int count)=>ReadAsync(buffer.AsMemory(off,count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> destination,CancellationToken cancellationToken=default)
        {
            if(offset<prefix.Length)
            {
                int take=Math.Min(destination.Length,prefix.Length-offset);
                prefix.Slice(offset,take).CopyTo(destination);
                offset+=take;
                return ValueTask.FromResult(take);
            }
            return inner.ReadAsync(destination,cancellationToken);
        }
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }

    public void Stop(string? reason=null)=>Stop(reason,null);

    void Stop(string? reason,TcpListener? expected)
    {
        bool wasRunning;
        lock(gate)
        {
            if(expected!=null && listener!=expected) return;
            wasRunning=IsRunning;
            activeClient?.Dispose();
            activeClient=null;
            IsRunning=false;
            expiryTimer?.Dispose();
            expiryTimer=null;
            try{cts?.Cancel();}catch{}
            try{listener?.Stop();}catch{}
            listener=null;
            cts?.Dispose();
            cts=null;
            ExpiresAt=null;
        }
        if(wasRunning) StatusChanged?.Invoke(reason??"Receiver stopped.");
    }

    public void Dispose()=>Stop();
}

static class LocalSpeedClient
{
    static readonly byte[] GeneratedUploadChunk=Enumerable.Repeat((byte)0xA5,65536).ToArray();

    static HttpClient CreateBoundHttpClient(IPAddress? bindLocalIp)
    {
        var handler=new SocketsHttpHandler
        {
            AllowAutoRedirect=false,
            UseProxy=false,
            MaxResponseHeadersLength=16,
            UseCookies=false,
            ConnectTimeout=TimeSpan.FromSeconds(4),
            ConnectCallback=async (ctx,ct)=>
            {
                var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
                try
                {
                    if(bindLocalIp!=null) socket.Bind(new IPEndPoint(bindLocalIp,0));
                    await socket.ConnectAsync(ctx.DnsEndPoint,ct).ConfigureAwait(false);
                    return new NetworkStream(socket,ownsSocket:true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        return new HttpClient(handler){Timeout=TimeSpan.FromSeconds(45),MaxResponseContentBufferSize=4096};
    }

    sealed class TimedGeneratedContent(TimeSpan duration,long maxBytes,CancellationToken cancel,Action<long> onSent) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream,TransportContext? context)
        {
            var sw=Stopwatch.StartNew();
            long sent=0;
            while(!cancel.IsCancellationRequested && sw.Elapsed<duration && sent<maxBytes)
            {
                int n=(int)Math.Min(GeneratedUploadChunk.Length,maxBytes-sent);
                await stream.WriteAsync(GeneratedUploadChunk.AsMemory(0,n),cancel).ConfigureAwait(false);
                sent+=n;
                onSent(sent);
            }
            cancel.ThrowIfCancellationRequested();
            await stream.FlushAsync(cancel).ConfigureAwait(false);
        }
        protected override bool TryComputeLength(out long length){length=0;return false;}
    }

    public static async Task<LocalSpeedResult> RunAsync(
        IPAddress? bindLocalIp,
        string peerHost,
        int port,
        LocalSpeedDirection direction,
        TimeSpan perDirectionDuration,
        string interfaceLabel,
        IProgress<string>? progress,
        CancellationToken ct,
        bool isSimulated=false,
        long maxBytesPerLeg=500_000_000)
    {
        string cleanHost=peerHost.Trim();
        if(!NearbyDiagnostics.IsPrivateOrLocalIpv4(cleanHost,allowLoopback:true))
            throw new ArgumentException("Enter a private IPv4 peer address.");
        if(port is <1 or >65535)
            throw new ArgumentException("Enter a valid peer port (1–65535).");
        var dur=TimeSpan.FromMilliseconds(Math.Clamp(perDirectionDuration.TotalMilliseconds,500,30_000));
        string baseUrl=$"http://{cleanHost}:{port}";
        string iface=string.IsNullOrWhiteSpace(interfaceLabel)?(bindLocalIp?.ToString()??"Default route"):interfaceLabel;

        maxBytesPerLeg=Math.Clamp(maxBytesPerLeg,65536,2_000_000_000);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(dur*(direction==LocalSpeedDirection.Both?2:1)+TimeSpan.FromSeconds(10));
        ct=deadline.Token;
        using var http=CreateBoundHttpClient(bindLocalIp);

        // Quick peer readiness check
        progress?.Report($"Checking peer at {baseUrl}/health…");
        try
        {
            using var hCts=CancellationTokenSource.CreateLinkedTokenSource(ct);
            hCts.CancelAfter(TimeSpan.FromSeconds(4));
            using var hResp=await http.GetAsync(baseUrl+"/health",hCts.Token).ConfigureAwait(false);
            if(hResp.StatusCode==HttpStatusCode.Forbidden)
                throw new InvalidOperationException($"Peer at {baseUrl} rejected this PC's IP (HTTP 403). Verify the allowed peer IP on the receiver.");
            if(!hResp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Peer at {baseUrl} returned HTTP {(int)hResp.StatusCode}.");
            if(await hResp.Content.ReadAsStringAsync(hCts.Token).ConfigureAwait(false)!="network-ledger-lan-speed/1")
                throw new InvalidOperationException("The selected service is not a Network Ledger speed peer.");
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(InvalidOperationException){throw;}
        catch(Exception ex)
        {
            throw new IOException($"Local speed peer at {baseUrl} is unavailable ({ex.Message}). Start the interoperable peer script or Network Ledger Receiver on the second device first.",ex);
        }

        LocalSpeedLeg? uploadLeg=null;
        LocalSpeedLeg? downloadLeg=null;

        if(direction is LocalSpeedDirection.Both or LocalSpeedDirection.ThisPcToPeer)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Testing This PC → Peer ({dur.TotalSeconds:F0} s)…");
            long sent=0;
            var sw=Stopwatch.StartNew();
            using var content=new TimedGeneratedContent(dur,maxBytesPerLeg,ct,b=>sent=b);
            using var req=new HttpRequestMessage(HttpMethod.Post,baseUrl+"/upload"){Content=content};
            using var resp=await http.SendAsync(req,HttpCompletionOption.ResponseContentRead,ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            sw.Stop();
            if(!resp.IsSuccessStatusCode)
                throw new IOException($"Upload leg failed with HTTP {(int)resp.StatusCode}.");
            using var ack=JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if(sent==0 || ack.RootElement.GetProperty("receivedBytes").GetInt64()!=sent)
                throw new IOException("Peer did not confirm the uploaded byte count.");
            double secs=Math.Max(0.000001,sw.Elapsed.TotalSeconds);
            double mbps=sent*8d/secs/1_000_000d;
            uploadLeg=new("This PC → Peer",true,Math.Round(mbps,2),secs,sent,iface,"Completed");
        }

        if(direction is LocalSpeedDirection.Both or LocalSpeedDirection.PeerToThisPc)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Testing Peer → This PC ({dur.TotalSeconds:F0} s)…");
            long received=0;
            var sw=Stopwatch.StartNew();
            string url=$"{baseUrl}/download?seconds={dur.TotalSeconds.ToString("F1",CultureInfo.InvariantCulture)}&maxBytes={maxBytesPerLeg}";
            using var resp=await http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            if(!resp.IsSuccessStatusCode)
                throw new IOException($"Download leg failed with HTTP {(int)resp.StatusCode}.");
            await using var stream=await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] buf=new byte[65536];
            while(!ct.IsCancellationRequested && sw.Elapsed<dur && received<maxBytesPerLeg)
            {
                int n=await stream.ReadAsync(buf.AsMemory(0,(int)Math.Min(buf.Length,maxBytesPerLeg-received)),ct).ConfigureAwait(false);
                if(n<=0) break;
                received+=n;
                if(received>=maxBytesPerLeg) break;
            }
            ct.ThrowIfCancellationRequested();
            sw.Stop();
            if(received==0) throw new IOException("No download payload received.");
            double secs=Math.Max(0.000001,sw.Elapsed.TotalSeconds);
            double mbps=received*8d/secs/1_000_000d;
            downloadLeg=new("Peer → This PC",true,Math.Round(mbps,2),secs,received,iface,"Completed");
        }

        var parts=new List<string>();
        if(uploadLeg!=null) parts.Add($"This PC → Peer: {uploadLeg.Mbps:F1} Mbps ({uploadLeg.DurationText})");
        if(downloadLeg!=null) parts.Add($"Peer → This PC: {downloadLeg.Mbps:F1} Mbps ({downloadLeg.DurationText})");
        string summary=(isSimulated?"[Simulated check] ":"")+string.Join("  ·  ",parts)+$"  ·  Interface: {iface}";
        var tech=new StringBuilder();
        tech.AppendLine($"Mode: {(isSimulated?"Simulated / Loopback":"Live LAN peer test")}");
        tech.AppendLine($"Peer: {baseUrl}  ·  Local bind: {bindLocalIp?.ToString()??"OS default"} ({iface})");
        if(uploadLeg!=null) tech.AppendLine($"This PC → Peer: {uploadLeg.Mbps:F2} Mbps · {uploadLeg.BytesTransferred:N0} B in {uploadLeg.DurationText}");
        if(downloadLeg!=null) tech.AppendLine($"Peer → This PC: {downloadLeg.Mbps:F2} Mbps · {downloadLeg.BytesTransferred:N0} B in {downloadLeg.DurationText}");
        tech.AppendLine("Data: generated in-memory test chunks only (no personal files read or sent).");

        return new(baseUrl,iface,uploadLeg,downloadLeg,summary,LocalSpeedPeerInstructions.PathCaveat,tech.ToString().TrimEnd(),isSimulated);
    }
}

// ============================================================================
// 4. LATENCY UNDER LOAD (BUFFERBLOAT / QUEUEING TEST)
// ============================================================================

sealed record LatencyPhaseStats(
    string PhaseName,
    int SampleCount,
    int FailedCount,
    double? MedianMs,
    double? AvgMs,
    double? MinMs,
    double? P95Ms,
    double? MaxMs,
    double? ThroughputMbps,
    long BytesTransferred);

sealed record LatencyUnderLoadPlan(
    string LatencyTarget,
    string LoadPathLabel,
    int IdleSeconds,
    int DownloadSeconds,
    int UploadSeconds,
    long DownloadCapBytes,
    long UploadCapBytes,
    bool IsMetered)
{
    public int TotalSeconds=>IdleSeconds+DownloadSeconds+UploadSeconds;
    public string EstimatedUsageText=>$"Up to ~{(DownloadCapBytes+UploadCapBytes)/1_000_000} MB total (capped at {DownloadCapBytes/1_000_000} MB download + {UploadCapBytes/1_000_000} MB upload; less on slower links)";
    public string PreStartSummary=>$"Estimated duration: ~{TotalSeconds} s ({IdleSeconds} s idle + {DownloadSeconds} s download + {UploadSeconds} s upload)  ·  {EstimatedUsageText}  ·  Latency target: {LatencyTarget} (same target across all phases).";
}

sealed record LatencyUnderLoadResult(
    string LatencyTarget,
    string LoadPathLabel,
    LatencyPhaseStats Idle,
    LatencyPhaseStats DownloadLoaded,
    LatencyPhaseStats UploadLoaded,
    double? DownloadIncreaseMs,
    double? UploadIncreaseMs,
    string PlainSummary,
    string Caveat,
    string TechnicalDetails,
    bool IsSimulated);

static class LatencyUnderLoadEngine
{
    public const string ImpactCaveat="Higher latency under load may make voice/video calls stutter or online games lag, but this test does not prove which specific device, Wi-Fi hop, router, or upstream link is responsible.";

    public static LatencyPhaseStats SummarizePhase(string name,IReadOnlyList<double> samples,int failures,long bytes=0,double seconds=0)
    {
        double? mbps=bytes>0 && seconds>0?Math.Round(bytes*8d/seconds/1_000_000d,2):null;
        if(samples.Count==0)
            return new(name,0,failures,null,null,null,null,null,mbps,bytes);
        var sorted=samples.Order().ToArray();
        double median=sorted.Length%2==1?sorted[sorted.Length/2]:(sorted[sorted.Length/2-1]+sorted[sorted.Length/2])/2d;
        int p95Idx=(int)Math.Clamp(Math.Ceiling(sorted.Length*0.95)-1,0,sorted.Length-1);
        return new(
            name,
            sorted.Length,
            failures,
            Math.Round(median,1),
            Math.Round(sorted.Average(),1),
            Math.Round(sorted[0],1),
            Math.Round(sorted[p95Idx],1),
            Math.Round(sorted[^1],1),
            mbps,
            bytes);
    }

    static async Task<(List<double> Samples,int Failures)> ProbeWindowAsync(
        string target,
        TimeSpan probeInterval,
        Func<string,CancellationToken,Task<double?>> probe,
        CancellationToken windowToken)
    {
        var samples=new List<double>();
        int failures=0;
        while(!windowToken.IsCancellationRequested)
        {
            var sw=Stopwatch.StartNew();
            try
            {
                double? rtt=await probe(target,windowToken).ConfigureAwait(false);
                if(rtt is { } ms && ms>=0) samples.Add(ms);
                else failures++;
            }
            catch(OperationCanceledException){break;}
            catch{failures++;}
            var wait=probeInterval-sw.Elapsed;
            if(wait>TimeSpan.Zero)
            {
                try{await Task.Delay(wait,windowToken).ConfigureAwait(false);}
                catch(OperationCanceledException){break;}
            }
        }
        return (samples,failures);
    }

    public static async Task<LatencyUnderLoadResult> RunAsync(
        LatencyUnderLoadPlan plan,
        Func<string,CancellationToken,Task<double?>> probeLatencyMs,
        Func<TimeSpan,long,CancellationToken,Task<(long Bytes,double Seconds)>> runDownloadLoad,
        Func<TimeSpan,long,CancellationToken,Task<(long Bytes,double Seconds)>> runUploadLoad,
        IProgress<string>? progress,
        CancellationToken ct,
        TimeSpan? probeInterval=null,
        bool isSimulated=false)
    {
        if(plan.IsMetered) throw new InvalidOperationException("An unmetered connection is required.");
        var interval=probeInterval??TimeSpan.FromMilliseconds(220);

        // Phase 1: Idle latency
        progress?.Report($"Phase 1/3 · Measuring idle latency to {plan.LatencyTarget} ({plan.IdleSeconds} s)…");
        using var idleCts=CancellationTokenSource.CreateLinkedTokenSource(ct);
        idleCts.CancelAfter(TimeSpan.FromSeconds(plan.IdleSeconds));
        var (idleSamples,idleFails)=await ProbeWindowAsync(plan.LatencyTarget,interval,probeLatencyMs,idleCts.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var idleStats=SummarizePhase("Idle",idleSamples,idleFails);

        // Phase 2: Latency during Download
        progress?.Report($"Phase 2/3 · Measuring latency to {plan.LatencyTarget} during download ({plan.DownloadSeconds} s)…");
        using var dlCts=CancellationTokenSource.CreateLinkedTokenSource(ct);
        dlCts.CancelAfter(TimeSpan.FromSeconds(plan.DownloadSeconds+2));
        var dlProbeTask=ProbeWindowAsync(plan.LatencyTarget,interval,probeLatencyMs,dlCts.Token);
        List<double> dlSamples;
        int dlFails;
        (long Bytes,double Seconds) dlTransfer=(0,0);
        try
        {
            dlTransfer=await runDownloadLoad(TimeSpan.FromSeconds(plan.DownloadSeconds),plan.DownloadCapBytes,dlCts.Token).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
        finally
        {
            dlCts.Cancel();
            (dlSamples,dlFails)=await dlProbeTask.ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        if(dlTransfer.Bytes<=0) dlSamples.Clear();
        var dlStats=SummarizePhase("Download",dlSamples,dlFails,dlTransfer.Bytes,dlTransfer.Seconds);

        // Brief settle before Upload phase
        await Task.Delay(isSimulated?50:400,ct).ConfigureAwait(false);

        // Phase 3: Latency during Upload
        progress?.Report($"Phase 3/3 · Measuring latency to {plan.LatencyTarget} during upload ({plan.UploadSeconds} s)…");
        using var ulCts=CancellationTokenSource.CreateLinkedTokenSource(ct);
        ulCts.CancelAfter(TimeSpan.FromSeconds(plan.UploadSeconds+2));
        var ulProbeTask=ProbeWindowAsync(plan.LatencyTarget,interval,probeLatencyMs,ulCts.Token);
        List<double> ulSamples;
        int ulFails;
        (long Bytes,double Seconds) ulTransfer=(0,0);
        try
        {
            ulTransfer=await runUploadLoad(TimeSpan.FromSeconds(plan.UploadSeconds),plan.UploadCapBytes,ulCts.Token).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
        finally
        {
            ulCts.Cancel();
            (ulSamples,ulFails)=await ulProbeTask.ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        if(ulTransfer.Bytes<=0) ulSamples.Clear();
        var ulStats=SummarizePhase("Upload",ulSamples,ulFails,ulTransfer.Bytes,ulTransfer.Seconds);

        double? dlInc=(idleStats.MedianMs is { } i1 && dlStats.MedianMs is { } d1)?Math.Round(d1-i1,1):null;
        double? ulInc=(idleStats.MedianMs is { } i2 && ulStats.MedianMs is { } u1)?Math.Round(u1-i2,1):null;

        string Fmt(double? v)=>v is { } x?$"{x:F1} ms":"—";
        string FmtDelta(double? v)=>v is { } x?$"{(x>=0?"+":"")}{x:F1} ms":"—";
        double worstInc=Math.Max(dlInc??0,ulInc??0);
        string grade=idleStats.MedianMs==null
            ?"Could not establish idle latency to the target."
            :dlInc==null || ulInc==null?"Insufficient loaded samples for a comparison."
            :worstInc>=50?"Noticeable latency increase under load (+50 ms or more)."
            :worstInc>=15?"Moderate latency increase under load (+15 to +50 ms)."
            :"Minimal latency increase under load (< +15 ms).";

        string summary=$"{(isSimulated?"[Simulated check] ":"")}{grade} Idle: {Fmt(idleStats.MedianMs)} · During download: {Fmt(dlStats.MedianMs)} ({FmtDelta(dlInc)}) · During upload: {Fmt(ulStats.MedianMs)} ({FmtDelta(ulInc)}).";

        var tech=new StringBuilder();
        tech.AppendLine($"Mode: {(isSimulated?"Simulated check":"Live opt-in test")}");
        tech.AppendLine($"Latency target (all 3 phases): {plan.LatencyTarget}  ·  Load path: {plan.LoadPathLabel}  ·  Metered link detected: {(plan.IsMetered?"Yes":"No")}");
        tech.AppendLine($"Idle:     median {Fmt(idleStats.MedianMs)}, avg {Fmt(idleStats.AvgMs)}, p95 {Fmt(idleStats.P95Ms)}, min/max {Fmt(idleStats.MinMs)}/{Fmt(idleStats.MaxMs)} ({idleStats.SampleCount} ok, {idleStats.FailedCount} missed)");
        tech.AppendLine($"Download: median {Fmt(dlStats.MedianMs)} ({FmtDelta(dlInc)}), p95 {Fmt(dlStats.P95Ms)}, throughput {(dlStats.ThroughputMbps is { } dm?$"{dm:F1} Mbps":"—")}, {dlStats.BytesTransferred:N0} B ({dlStats.SampleCount} ok, {dlStats.FailedCount} missed)");
        tech.AppendLine($"Upload:   median {Fmt(ulStats.MedianMs)} ({FmtDelta(ulInc)}), p95 {Fmt(ulStats.P95Ms)}, throughput {(ulStats.ThroughputMbps is { } um?$"{um:F1} Mbps":"—")}, {ulStats.BytesTransferred:N0} B ({ulStats.SampleCount} ok, {ulStats.FailedCount} missed)");

        return new(plan.LatencyTarget,plan.LoadPathLabel,idleStats,dlStats,ulStats,dlInc,ulInc,summary,ImpactCaveat,tech.ToString().TrimEnd(),isSimulated);
    }
}
