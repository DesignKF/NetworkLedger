using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace NetworkLedger;

enum DnsQType : ushort
{
    A = 1,
    NS = 2,
    CNAME = 5,
    SOA = 6,
    PTR = 12,
    MX = 15,
    TXT = 16,
    AAAA = 28,
    ANY = 255
}

sealed record DnsPreset(string Name,string Primary,string Secondary,string Description,bool IsCurrentIsp=false);

sealed record DnsBenchmarkRow(
    DnsPreset Preset,
    double? LatencyMs,
    bool Ok,
    string StatusText,
    bool IsFastest)
{
    public string Name=>Preset.Name;
    public string Servers=>string.IsNullOrWhiteSpace(Preset.Secondary)?Preset.Primary:$"{Preset.Primary} / {Preset.Secondary}";
    public string Description=>Preset.Description;
    public string LatencyText=>LatencyMs is { } ms?$"{ms:F0} ms":StatusText;
    public double BarWidth=>LatencyMs is { } ms?Math.Clamp(120d-ms*0.65,12d,120d):0d;
    public string BadgeText=>IsFastest?"Fastest":Ok?"Ready":"Unreachable";
}

sealed record AdapterIpDetail(
    string Id,
    string Name,
    string Description,
    string Type,
    string Status,
    string MacAddress,
    string SpeedText,
    string Ipv4Addresses,
    string SubnetMasks,
    string Gateways,
    string DhcpEnabled,
    string DhcpServers,
    string DnsServers,
    string Ipv6Addresses,
    bool SupportsIpv4);

enum ShareHealthSeverity { Ok, Warning, Issue }

sealed record SharingCheckItem(
    string Key,
    string Title,
    ShareHealthSeverity Severity,
    string Detail,
    bool CanFix)
{
    public string? Progress {get;init;}
    public bool Retry {get;init;}
    public string ButtonLabel=>Retry?"Retry":"Fix";
    public bool ShowFix=>CanFix && Severity==ShareHealthSeverity.Issue && Progress==null;
    public string StatusLabel=>Progress??(Severity switch
    {
        ShareHealthSeverity.Ok=>"OK",
        ShareHealthSeverity.Warning=>"Check",
        _=>"Issue"
    });
}

static class SharingRepairs
{
    // Re-read the same check after each command. A vanished adapter or failed
    // inspection is not evidence that a configuration change succeeded.
    public static async Task<List<SharingCheckItem>> Run(IEnumerable<SharingCheckItem> requested,
        Func<string,CancellationToken,Task<string>> fix,
        Func<CancellationToken,Task<List<SharingCheckItem>>> inspect,
        Action<SharingCheckItem> report,CancellationToken token)
    {
        var results=new List<SharingCheckItem>();
        foreach(var item in requested.Where(i=>i.ShowFix).DistinctBy(i=>i.Key))
        {
            token.ThrowIfCancellationRequested();
            report(item with {Progress="Fixing…"});
            SharingCheckItem result;
            try
            {
                var message=await fix(item.Key,token);
                token.ThrowIfCancellationRequested();
                report(item with {Progress="Checking…"});
                var current=(await inspect(token)).FirstOrDefault(c=>c.Key==item.Key);
                result=current switch
                {
                    {Severity:ShareHealthSeverity.Ok} => current with {Detail=message+" "+current.Detail},
                    null => item with {Retry=true,Detail="Could not verify this item. Scan again before retrying."},
                    _ => current with {Retry=true,Detail="Still needs attention. "+current.Detail}
                };
            }
            catch(Exception ex) when(!token.IsCancellationRequested)
            {
                result=item with {Retry=true,Detail=ex is OperationCanceledException?"Timed out. Scan again to check the current state.":ex.Message};
            }
            token.ThrowIfCancellationRequested();
            results.Add(result);
            report(result);
        }
        return results;
    }
}

sealed record ShareEntry(string ShareName,string ResourcePath,string Remark);

sealed record PrinterEntry(
    string Name,
    string PortName,
    string DriverName,
    string StatusText,
    int JobCount,
    bool IsNetwork,
    bool HasIssue,
    string? HostAddress);

sealed record PingRow(int Sequence,string Address,long? RoundtripMs,int? Ttl,string Status)
{
    public string SequenceText=>Sequence.ToString(CultureInfo.InvariantCulture);
    public string LatencyText=>RoundtripMs is { } ms?$"{ms} ms":"—";
    public string TtlText=>Ttl is { } ttl?ttl.ToString(CultureInfo.InvariantCulture):"—";
}

sealed record PingSummary(int Sent,int Received,long? LatestMs,double? AvgMs,long? MinMs,long? MaxMs,double? JitterMs,double LossPercent);

sealed record TraceHop(int Hop,string Address,string Hostname,int? Rtt1Ms,int? Rtt2Ms,int? Rtt3Ms,double? AvgMs,string Status)
{
    public string HopText=>Hop.ToString(CultureInfo.InvariantCulture);
    public string Rtt1Text=>FormatRtt(Rtt1Ms);
    public string Rtt2Text=>FormatRtt(Rtt2Ms);
    public string Rtt3Text=>FormatRtt(Rtt3Ms);
    public string AvgText=>AvgMs is { } ms?$"{ms:F0} ms":"—";
    static string FormatRtt(int? ms)=>ms is { } v?$"{v} ms":"*";
}

sealed record WhoisResult(
    string Query,
    string ResolvedIps,
    string ReverseDns,
    string OwnerOrg,
    string RegistrarOrRir,
    string NetworkOrAsn,
    string Country,
    string Created,
    string Expires,
    string NameServers,
    string AbuseContact,
    string RawText,
    string Source);

sealed record PortCheckRow(int Port,string Service,bool Open,double? LatencyMs,string Status)
{
    public string LatencyText=>LatencyMs is { } ms?$"{ms:F0} ms":"—";
}

sealed record DnsAnswerRecord(string Type,string Name,uint Ttl,string Value);

sealed record DnsLookupResult(string Query,string ServerUsed,string ResponseCode,double ElapsedMs,IReadOnlyList<DnsAnswerRecord> Records);

sealed record WifiStatus(
    bool Connected,
    string AdapterName,
    string Description,
    string State,
    string Ssid,
    string Bssid,
    string RadioType,
    string Band,
    string Channel,
    string Authentication,
    int SignalPercent,
    string SignalRating,
    string RxMbps,
    string TxMbps);

static class NetworkTools
{
    public static readonly IReadOnlyList<DnsPreset> DnsPresets=[
        new("Cloudflare","1.1.1.1","1.0.0.1","Fast privacy-first DNS resolver"),
        new("Cloudflare Security","1.1.1.2","1.0.0.2","Blocks known malware & phishing domains"),
        new("Cloudflare Family","1.1.1.3","1.0.0.3","Blocks malware and adult content"),
        new("Google Public DNS","8.8.8.8","8.8.4.4","Global high-availability DNS"),
        new("Quad9 Security","9.9.9.9","149.112.112.112","Threat-blocking resolver with DNSSEC"),
        new("OpenDNS Home","208.67.222.222","208.67.220.220","Cisco filtering & phishing protection"),
        new("AdGuard DNS","94.140.14.14","94.140.15.15","Blocks ads, trackers, and malicious sites"),
        new("Control D","76.76.2.0","76.76.10.0","Unfiltered fast anycast DNS"),
        new("CleanBrowsing Family","185.228.168.168","185.228.169.168","Family-safe DNS filtering")
    ];

    public static bool ValidHostOrIp(string? raw)
    {
        var clean=raw?.Trim()??"";
        if(clean.Length is <1 or >253) return false;
        if(IPAddress.TryParse(clean,out _)) return true;
        return clean.All(c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '-') && !clean.StartsWith('-') && !clean.EndsWith('-');
    }

    public static bool ValidIPv4(string? raw)
        => !string.IsNullOrWhiteSpace(raw)
        && IPAddress.TryParse(raw.Trim(),out var ip)
        && ip.AddressFamily==AddressFamily.InterNetwork;

    public static List<int> ParsePorts(string? raw,int maxPorts=64)
    {
        var result=new List<int>();
        var seen=new HashSet<int>();
        if(string.IsNullOrWhiteSpace(raw)) return result;
        foreach(var token in raw.Split([',',';',' '],StringSplitOptions.RemoveEmptyEntries))
        {
            int dash=token.IndexOf('-');
            if(dash>0)
            {
                if(int.TryParse(token[..dash],NumberStyles.Integer,CultureInfo.InvariantCulture,out int start) &&
                   int.TryParse(token[(dash+1)..],NumberStyles.Integer,CultureInfo.InvariantCulture,out int end) &&
                   start>=1 && end<=65535 && start<=end)
                {
                    for(int p=start;p<=end && result.Count<maxPorts;p++)
                        if(seen.Add(p)) result.Add(p);
                }
            }
            else if(int.TryParse(token,NumberStyles.Integer,CultureInfo.InvariantCulture,out int single) && single is >=1 and <=65535)
            {
                if(seen.Add(single) && result.Count<maxPorts) result.Add(single);
            }
        }
        return result;
    }

    public static string WellKnownPortName(int port)=>port switch
    {
        20 or 21=>"FTP",
        22=>"SSH",
        23=>"Telnet",
        25=>"SMTP",
        53=>"DNS",
        67 or 68=>"DHCP",
        80=>"HTTP",
        110=>"POP3",
        123=>"NTP",
        135=>"RPC",
        137 or 138 or 139=>"NetBIOS",
        143=>"IMAP",
        161=>"SNMP",
        389=>"LDAP",
        443=>"HTTPS",
        445=>"SMB File Sharing",
        465 or 587=>"SMTPS",
        515=>"Printer LPD",
        631=>"Printer IPP",
        993=>"IMAPS",
        995=>"POP3S",
        1433=>"SQL Server",
        1883=>"MQTT",
        3306=>"MySQL",
        3389=>"Remote Desktop (RDP)",
        5000=>"UPnP / App",
        5353=>"mDNS",
        5432=>"PostgreSQL",
        5900=>"VNC",
        5985 or 5986=>"WinRM",
        6379=>"Redis",
        8080 or 8443=>"HTTP Alt",
        9100=>"Network Printer (RAW)",
        _=>"TCP"
    };

    public static PingSummary SummarizePing(IReadOnlyList<PingRow> rows)
    {
        if(rows.Count==0) return new(0,0,null,null,null,null,null,0);
        int sent=rows.Count;
        var times=rows.Where(r=>r.RoundtripMs.HasValue).Select(r=>r.RoundtripMs!.Value).ToArray();
        int recv=times.Length;
        double loss=100d*(sent-recv)/sent;
        if(recv==0) return new(sent,0,null,null,null,null,null,loss);
        double? jitter=null;
        if(recv>=2)
        {
            double sum=0;
            for(int i=1;i<recv;i++) sum+=Math.Abs(times[i]-times[i-1]);
            jitter=sum/(recv-1);
        }
        return new(sent,recv,times[^1],times.Average(),times.Min(),times.Max(),jitter,loss);
    }

    public static List<DnsBenchmarkRow> RankDnsBenchmarks(IEnumerable<DnsBenchmarkRow> rows)
    {
        var list=rows.OrderBy(r=>r.Ok?0:1).ThenBy(r=>r.LatencyMs??double.MaxValue).ThenBy(r=>r.Name,StringComparer.OrdinalIgnoreCase).ToList();
        double? fastest=list.FirstOrDefault(r=>r.Ok && r.LatencyMs.HasValue)?.LatencyMs;
        return list.Select(r=>r with { IsFastest=fastest.HasValue && r.Ok && r.LatencyMs==fastest }).ToList();
    }

    public static string FormatPrinterStatus(uint status,uint attributes)
    {
        if(status==0)
            return (attributes & 0x00000400)!=0?"Offline":"Ready";
        var parts=new List<string>();
        if((status & 0x00000080)!=0 || (attributes & 0x00000400)!=0) parts.Add("Offline");
        if((status & 0x00000001)!=0) parts.Add("Paused");
        if((status & 0x00000002)!=0) parts.Add("Error");
        if((status & 0x00000008)!=0) parts.Add("Paper jam");
        if((status & 0x00000010)!=0) parts.Add("Out of paper");
        if((status & 0x00040000)!=0) parts.Add("Out of toner");
        if((status & 0x00400000)!=0) parts.Add("Door open");
        if((status & 0x00000400)!=0) parts.Add("Printing");
        if((status & 0x00000200)!=0 && parts.Count==0) parts.Add("Busy");
        if((status & 0x00001000)!=0) parts.Add("User attention needed");
        return parts.Count>0?string.Join(" · ",parts):"Ready";
    }

    public static string? ExtractHostFromPrinterPort(string? portName)
    {
        if(string.IsNullOrWhiteSpace(portName)) return null;
        var clean=portName.Trim();
        if(clean.StartsWith("http://",StringComparison.OrdinalIgnoreCase) || clean.StartsWith("https://",StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(clean,UriKind.Absolute,out var uri)?uri.Host:null;
        if(clean.StartsWith(@"\\",StringComparison.Ordinal))
        {
            var rest=clean[2..];
            int slash=rest.IndexOf('\\');
            var host=slash>0?rest[..slash]:rest;
            return ValidHostOrIp(host)?host:null;
        }
        if(clean.StartsWith("IP_",StringComparison.OrdinalIgnoreCase))
            clean=clean[3..];
        int under=clean.IndexOf('_');
        if(under>0 && ValidIPv4(clean[..under]))
            clean=clean[..under];
        return ValidIPv4(clean)?clean:null;
    }

    public static WifiStatus ParseNetshWlan(string output)
    {
        if(string.IsNullOrWhiteSpace(output))
            return new(false,"","No Wi-Fi interface","Unavailable","","","","","","",0,"Unavailable","","");
        var map=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var rawLine in output.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries))
        {
            int idx=rawLine.IndexOf(':');
            if(idx<=0) continue;
            var key=rawLine[..idx].Trim();
            var val=rawLine[(idx+1)..].Trim();
            if(!map.ContainsKey(key)) map[key]=val;
        }
        string Get(params string[] keys)
        {
            foreach(var k in keys) if(map.TryGetValue(k,out var v) && !string.IsNullOrWhiteSpace(v)) return v;
            return "";
        }
        string name=Get("Name");
        string desc=Get("Description");
        string state=Get("State");
        string ssid=Get("SSID");
        string bssid=Get("AP BSSID","BSSID");
        string radio=Get("Radio type");
        string band=Get("Band");
        string channel=Get("Channel");
        string auth=Get("Authentication");
        string sigRaw=Get("Signal").TrimEnd('%',' ');
        int sig=int.TryParse(sigRaw,NumberStyles.Integer,CultureInfo.InvariantCulture,out int pct)?Math.Clamp(pct,0,100):0;
        string rx=Get("Receive rate (Mbps)");
        string tx=Get("Transmit rate (Mbps)");
        bool connected=string.Equals(state,"connected",StringComparison.OrdinalIgnoreCase);
        string rating=!connected?"Disconnected":sig>=80?"Excellent":sig>=60?"Good":sig>=40?"Fair":"Weak";
        return new(connected,name,desc,state==""?"Not connected":state,ssid,bssid,radio,band,channel,auth,sig,rating,rx,tx);
    }

    public static List<ShareEntry> ParseNetShare(string output)
    {
        var list=new List<ShareEntry>();
        if(string.IsNullOrWhiteSpace(output)) return list;
        bool inRows=false;
        foreach(var rawLine in output.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries))
        {
            var line=rawLine.TrimEnd();
            if(line.StartsWith("---",StringComparison.Ordinal)) { inRows=true; continue; }
            if(!inRows) continue;
            if(line.StartsWith("The command completed",StringComparison.OrdinalIgnoreCase)) break;
            if(string.IsNullOrWhiteSpace(line)) continue;
            var parts=System.Text.RegularExpressions.Regex.Split(line.Trim(),@"\s{2,}");
            if(parts.Length>=2)
                list.Add(new(parts[0],parts[1],parts.Length>=3?string.Join(" ",parts.Skip(2)):""));
            else if(parts.Length==1 && parts[0].Length>0)
                list.Add(new(parts[0],"",""));
        }
        return list;
    }

    public static WhoisResult ParseRdapJson(string json,string query,string resolvedIps="",string reverseDns="",string source="RDAP")
    {
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        string Str(string prop)=>root.TryGetProperty(prop,out var el) && el.ValueKind==JsonValueKind.String?el.GetString()??"":"";
        string owner="",registrar="",abuse="",country=Str("country"),created="",expires="";
        string netRange=Str("startAddress") is { Length: > 0 } sa && Str("endAddress") is { Length: > 0 } ea
            ?$"{sa} – {ea} ({Str("handle")})":Str("handle");
        string nameStr=Str("name");
        if(!string.IsNullOrWhiteSpace(nameStr) && !string.IsNullOrWhiteSpace(netRange)) netRange=$"{nameStr} · {netRange}";
        else if(!string.IsNullOrWhiteSpace(nameStr)) netRange=nameStr;
        var ns=new List<string>();
        if(root.TryGetProperty("nameservers",out var nsArr) && nsArr.ValueKind==JsonValueKind.Array)
            foreach(var item in nsArr.EnumerateArray())
                if(item.TryGetProperty("ldhName",out var ldh) && ldh.GetString() is { Length: > 0 } h) ns.Add(h.ToLowerInvariant());
        if(root.TryGetProperty("events",out var evArr) && evArr.ValueKind==JsonValueKind.Array)
        {
            foreach(var ev in evArr.EnumerateArray())
            {
                var action=ev.TryGetProperty("eventAction",out var a)?a.GetString()??"":"";
                var date=ev.TryGetProperty("eventDate",out var d)?d.GetString()??"":"";
                if(date.Length>=10) date=date[..10];
                if(action=="registration" && created=="") created=date;
                if(action=="expiration" && expires=="") expires=date;
            }
        }
        if(root.TryGetProperty("entities",out var entArr) && entArr.ValueKind==JsonValueKind.Array)
            ExtractRdapEntities(entArr,ref owner,ref registrar,ref abuse);
        string port43=Str("port43");
        if(string.IsNullOrWhiteSpace(registrar)) registrar=port43;
        var pretty=JsonSerializer.Serialize(root,new JsonSerializerOptions{WriteIndented=true});
        return new(
            query,
            resolvedIps==""?"—":resolvedIps,
            reverseDns==""?"—":reverseDns,
            owner==""?"—":owner,
            registrar==""?"—":registrar,
            netRange==""?"—":netRange,
            country==""?"—":country,
            created==""?"—":created,
            expires==""?"—":expires,
            ns.Count==0?"—":string.Join(", ",ns),
            abuse==""?"—":abuse,
            pretty,
            source);
    }

    static void ExtractRdapEntities(JsonElement entities,ref string owner,ref string registrar,ref string abuse)
    {
        foreach(var ent in entities.EnumerateArray())
        {
            var roles=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if(ent.TryGetProperty("roles",out var rArr) && rArr.ValueKind==JsonValueKind.Array)
                foreach(var r in rArr.EnumerateArray()) if(r.GetString() is string rs) roles.Add(rs);
            string fn="",email="";
            if(ent.TryGetProperty("vcardArray",out var vc) && vc.ValueKind==JsonValueKind.Array && vc.GetArrayLength()>=2)
            {
                var props=vc[1];
                if(props.ValueKind==JsonValueKind.Array)
                {
                    foreach(var p in props.EnumerateArray())
                    {
                        if(p.ValueKind!=JsonValueKind.Array || p.GetArrayLength()<4) continue;
                        var key=p[0].GetString()??"";
                        var val=p[3].ValueKind==JsonValueKind.String?p[3].GetString()??"":"";
                        if(key=="fn" && !string.IsNullOrWhiteSpace(val)) fn=val;
                        if(key=="email" && !string.IsNullOrWhiteSpace(val)) email=val;
                    }
                }
            }
            if(roles.Contains("registrar") && registrar=="" && fn!="") registrar=fn;
            if((roles.Contains("registrant") || roles.Contains("administrative") || roles.Contains("technical")) && owner=="" && fn!="") owner=fn;
            if(roles.Contains("abuse") && abuse=="" && email!="") abuse=email;
            if(owner=="" && fn!="" && !roles.Contains("registrar")) owner=fn;
            if(ent.TryGetProperty("entities",out var nested) && nested.ValueKind==JsonValueKind.Array)
                ExtractRdapEntities(nested,ref owner,ref registrar,ref abuse);
        }
    }

    public static WhoisResult ParseWhoisText(string raw,string query,string resolvedIps="",string reverseDns="",string source="WHOIS")
    {
        string owner="",registrar="",netRange="",country="",created="",expires="",abuse="";
        var ns=new List<string>();
        foreach(var line in raw.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries))
        {
            var t=line.Trim();
            if(t.StartsWith('#') || t.StartsWith('%')) continue;
            int idx=t.IndexOf(':');
            if(idx<=0) continue;
            var k=t[..idx].Trim().ToLowerInvariant();
            var v=t[(idx+1)..].Trim();
            if(string.IsNullOrWhiteSpace(v)) continue;
            if(owner=="" && k is "orgname" or "org-name" or "organization" or "registrant organization" or "descr" or "owner") owner=v;
            if(registrar=="" && k is "registrar" or "sponsoring registrar") registrar=v;
            if(netRange=="" && k is "cidr" or "inetnum" or "netrange" or "route" or "originas" or "origin") netRange=v;
            else if(k is "originas" or "origin" && !netRange.Contains(v,StringComparison.OrdinalIgnoreCase)) netRange=netRange==""?v:$"{netRange} · {v}";
            if(country=="" && k=="country") country=v;
            if(created=="" && k is "creation date" or "created" or "regdate") created=v.Length>=10?v[..10]:v;
            if(expires=="" && k is "registry expiry date" or "registrar registration expiration date" or "expires" or "paid-till") expires=v.Length>=10?v[..10]:v;
            if(abuse=="" && k is "registrar abuse contact email" or "orgabuseemail" or "abuse-mailbox" && v.Contains('@')) abuse=v;
            if(k is "name server" or "nserver" && ns.Count<8)
            {
                var host=v.Split(' ',StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
                if(!ns.Contains(host,StringComparer.OrdinalIgnoreCase)) ns.Add(host);
            }
        }
        return new(
            query,
            resolvedIps==""?"—":resolvedIps,
            reverseDns==""?"—":reverseDns,
            owner==""?"—":owner,
            registrar==""?"—":registrar,
            netRange==""?"—":netRange,
            country==""?"—":country,
            created==""?"—":created,
            expires==""?"—":expires,
            ns.Count==0?"—":string.Join(", ",ns),
            abuse==""?"—":abuse,
            raw,
            source);
    }
}

static class DnsWireClient
{
    public static string FormatPtrName(IPAddress ip)
    {
        byte[] bytes=ip.GetAddressBytes();
        if(ip.AddressFamily==AddressFamily.InterNetwork)
            return $"{bytes[3]}.{bytes[2]}.{bytes[1]}.{bytes[0]}.in-addr.arpa";
        var sb=new StringBuilder(72);
        for(int i=bytes.Length-1;i>=0;i--)
        {
            sb.Append((bytes[i] & 0x0F).ToString("x",CultureInfo.InvariantCulture)).Append('.');
            sb.Append(((bytes[i] >> 4) & 0x0F).ToString("x",CultureInfo.InvariantCulture)).Append('.');
        }
        sb.Append("ip6.arpa");
        return sb.ToString();
    }

    public static byte[] BuildQuery(string domainOrIp,DnsQType qtype,ushort txId=0x4E4C)
    {
        var target=domainOrIp.Trim().TrimEnd('.');
        if(qtype==DnsQType.PTR && IPAddress.TryParse(target,out var ptrIp))
            target=FormatPtrName(ptrIp);

        var buf=new List<byte>(64)
        {
            (byte)(txId>>8),(byte)(txId&0xFF),
            0x01,0x00, // Standard query + Recursion Desired (RD)
            0x00,0x01, // QDCOUNT = 1
            0x00,0x00, // ANCOUNT = 0
            0x00,0x00, // NSCOUNT = 0
            0x00,0x00  // ARCOUNT = 0
        };
        if(!string.IsNullOrEmpty(target))
        {
            foreach(var label in target.Split('.',StringSplitOptions.RemoveEmptyEntries))
            {
                var utf=Encoding.ASCII.GetBytes(label);
                if(utf.Length==0 || utf.Length>63) throw new ArgumentException("Invalid DNS label: "+label);
                buf.Add((byte)utf.Length);
                buf.AddRange(utf);
            }
        }
        buf.Add(0); // root label
        ushort qt=(ushort)qtype;
        buf.Add((byte)(qt>>8)); buf.Add((byte)(qt&0xFF));
        buf.Add(0x00); buf.Add(0x01); // Class IN
        return buf.ToArray();
    }

    public static (string RCode,List<DnsAnswerRecord> Records) ParseResponse(byte[] packet,ushort expectedTxId)
    {
        if(packet.Length<12) throw new InvalidDataException("Truncated DNS packet.");
        ushort txId=(ushort)((packet[0]<<8)|packet[1]);
        if(txId!=expectedTxId) throw new InvalidDataException("Mismatched DNS transaction ID.");
        int rcode=packet[3]&0x0F;
        string rcodeName=rcode switch
        {
            0=>"NOERROR",1=>"FORMERR",2=>"SERVFAIL",3=>"NXDOMAIN",4=>"NOTIMP",5=>"REFUSED",_=>$"RCODE_{rcode}"
        };
        int qd=(packet[4]<<8)|packet[5];
        int an=(packet[6]<<8)|packet[7];
        int pos=12;
        for(int i=0;i<qd;i++)
        {
            ReadName(packet,ref pos);
            if(pos+4>packet.Length) throw new InvalidDataException("Truncated DNS question.");
            pos+=4;
        }
        var records=new List<DnsAnswerRecord>(an);
        for(int i=0;i<an && pos<packet.Length;i++)
        {
            string name=ReadName(packet,ref pos);
            if(pos+10>packet.Length) break;
            ushort type=(ushort)((packet[pos]<<8)|packet[pos+1]);
            ushort cls=(ushort)((packet[pos+2]<<8)|packet[pos+3]);
            uint ttl=(uint)((packet[pos+4]<<24)|(packet[pos+5]<<16)|(packet[pos+6]<<8)|packet[pos+7]);
            int rdlen=(packet[pos+8]<<8)|packet[pos+9];
            pos+=10;
            if(pos+rdlen>packet.Length) break;
            int rdataStart=pos;
            int rdataEnd=pos+rdlen;
            if(cls==1)
            {
                string val=DecodeRData(packet,type,rdataStart,rdlen);
                records.Add(new(TypeName(type),name==""?".":name,ttl,val));
            }
            pos=rdataEnd;
        }
        return (rcodeName,records);
    }

    static string TypeName(ushort type)=>type switch
    {
        1=>"A",2=>"NS",5=>"CNAME",6=>"SOA",12=>"PTR",15=>"MX",16=>"TXT",28=>"AAAA",_=>$"TYPE{type}"
    };

    static string DecodeRData(byte[] packet,ushort type,int start,int len)
    {
        int p=start;
        switch(type)
        {
            case 1 when len==4:
                return new IPAddress(packet.AsSpan(start,4)).ToString();
            case 28 when len==16:
                return new IPAddress(packet.AsSpan(start,16)).ToString();
            case 2 or 5 or 12:
                return ReadName(packet,ref p);
            case 15 when len>=3:
            {
                ushort pref=(ushort)((packet[p]<<8)|packet[p+1]);
                p+=2;
                return $"{pref} {ReadName(packet,ref p)}";
            }
            case 16:
            {
                var sb=new StringBuilder();
                int end=start+len;
                while(p<end)
                {
                    int chunkLen=packet[p++];
                    if(p+chunkLen>end) break;
                    if(sb.Length>0) sb.Append(' ');
                    sb.Append(Encoding.UTF8.GetString(packet,p,chunkLen));
                    p+=chunkLen;
                }
                return sb.ToString();
            }
            case 6:
            {
                string mname=ReadName(packet,ref p);
                string rname=p<start+len?ReadName(packet,ref p):"";
                if(p+4<=start+len)
                {
                    uint serial=(uint)((packet[p]<<24)|(packet[p+1]<<16)|(packet[p+2]<<8)|packet[p+3]);
                    return $"{mname} ({rname}, serial {serial})";
                }
                return mname;
            }
            default:
                return $"{len} bytes ({Convert.ToHexString(packet,start,Math.Min(len,16))})";
        }
    }

    static string ReadName(byte[] packet,ref int offset)
    {
        var labels=new List<string>();
        int cur=offset;
        bool jumped=false;
        int hops=0;
        while(cur<packet.Length && hops++<64)
        {
            byte len=packet[cur];
            if(len==0)
            {
                if(!jumped) offset=cur+1;
                break;
            }
            if((len & 0xC0)==0xC0)
            {
                if(cur+1>=packet.Length) throw new InvalidDataException("Invalid DNS pointer.");
                int ptr=((len & 0x3F)<<8)|packet[cur+1];
                if(ptr>=packet.Length) throw new InvalidDataException("Out-of-bounds DNS pointer.");
                if(!jumped) offset=cur+2;
                cur=ptr;
                jumped=true;
                continue;
            }
            if((len & 0xC0)!=0) throw new InvalidDataException("Unsupported DNS label encoding.");
            cur++;
            if(cur+len>packet.Length) throw new InvalidDataException("Truncated DNS label.");
            labels.Add(Encoding.ASCII.GetString(packet,cur,len));
            cur+=len;
            if(!jumped) offset=cur;
        }
        return string.Join(".",labels);
    }
}
