using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NetworkLedger;

sealed record LanHint(string Ip,string Hostname,string Model="",string DeviceType="",string Source="",string Manufacturer="");

static class LanDiscovery
{
    static readonly HttpClient localHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromMilliseconds(900),
        MaxConnectionsPerServer = 4
    })
    {
        Timeout = TimeSpan.FromMilliseconds(1600)
    };

    static readonly string[] MdnsBrowseServices =
    [
        "_services._dns-sd._udp.local",
        "_airplay._tcp.local",
        "_raop._tcp.local",
        "_companion-link._tcp.local",
        "_device-info._tcp.local",
        "_ipp._tcp.local",
        "_printer._tcp.local",
        "_googlecast._tcp.local",
        "_workstation._tcp.local",
        "_smb._tcp.local",
        "_hap._tcp.local",
        "_sonos._tcp.local",
        "_spotify-connect._tcp.local"
    ];

    public static string MapModelName(string raw)
    {
        string value = (raw ?? "").Trim();
        if (value.Length == 0) return "";
        if (value.StartsWith("iPhone",StringComparison.OrdinalIgnoreCase))
        {
            return value.ToLowerInvariant() switch
            {
                "iphone17,1" => "iPhone 16 Pro",
                "iphone17,2" => "iPhone 16 Pro Max",
                "iphone17,3" => "iPhone 16",
                "iphone17,4" => "iPhone 16 Plus",
                "iphone16,1" => "iPhone 15 Pro",
                "iphone16,2" => "iPhone 15 Pro Max",
                "iphone15,4" => "iPhone 15",
                "iphone15,5" => "iPhone 15 Plus",
                "iphone15,2" => "iPhone 14 Pro",
                "iphone15,3" => "iPhone 14 Pro Max",
                "iphone14,7" => "iPhone 14",
                "iphone14,8" => "iPhone 14 Plus",
                "iphone14,6" => "iPhone SE",
                "iphone14,2" => "iPhone 13 Pro",
                "iphone14,3" => "iPhone 13 Pro Max",
                "iphone14,4" => "iPhone 13 mini",
                "iphone14,5" => "iPhone 13",
                "iphone13,1" => "iPhone 12 mini",
                "iphone13,2" => "iPhone 12",
                "iphone13,3" => "iPhone 12 Pro",
                "iphone13,4" => "iPhone 12 Pro Max",
                _ => value.Contains(',') ? "iPhone" : value
            };
        }
        if (value.StartsWith("iPad",StringComparison.OrdinalIgnoreCase) && value.Contains(',')) return "iPad";
        if (value.StartsWith("MacBookPro",StringComparison.OrdinalIgnoreCase)) return "MacBook Pro";
        if (value.StartsWith("MacBookAir",StringComparison.OrdinalIgnoreCase)) return "MacBook Air";
        if (value.StartsWith("MacBook",StringComparison.OrdinalIgnoreCase) && value.Contains(',')) return "MacBook";
        if (value.StartsWith("Macmini",StringComparison.OrdinalIgnoreCase)) return "Mac mini";
        if (value.StartsWith("MacStudio",StringComparison.OrdinalIgnoreCase)) return "Mac Studio";
        if (value.StartsWith("MacPro",StringComparison.OrdinalIgnoreCase)) return "Mac Pro";
        if (value.StartsWith("iMac",StringComparison.OrdinalIgnoreCase) && value.Contains(',')) return "iMac";
        if (value.StartsWith("AppleTV",StringComparison.OrdinalIgnoreCase)) return "Apple TV";
        if (value.StartsWith("AudioAccessory",StringComparison.OrdinalIgnoreCase)) return "HomePod";
        if (value.StartsWith("Watch",StringComparison.OrdinalIgnoreCase) && value.Contains(',')) return "Apple Watch";
        return value;
    }

    static string InferServiceType(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var lower = text.ToLowerInvariant();
        if (lower.Contains("_ipp.") || lower.Contains("_ipps.") || lower.Contains("_printer.") || lower.Contains("_pdl-datastream.")) return "Printer";
        if (lower.Contains("_googlecast.")) return "TV";
        if (lower.Contains("_sonos.") || lower.Contains("_spotify-connect.") || lower.Contains("_raop.")) return "Speaker";
        if (lower.Contains("_airplay.")) return "TV";
        if (lower.Contains("_hap.") || lower.Contains("_matter.") || lower.Contains("_esphomelib.")) return "Smart Home";
        if (lower.Contains("_axis-video.") || lower.Contains("_rtsp.")) return "Camera";
        if (lower.Contains("_companion-link.") || lower.Contains("_apple-mobdev")) return "Mobile";
        if (lower.Contains("_smb.") || lower.Contains("_workstation.") || lower.Contains("_rfb.")) return "Desktop";
        return "";
    }

    public static LanHint? ParseMdnsPacket(ReadOnlySpan<byte> packet,IPAddress sourceIp)
    {
        if (packet.Length < 12) return null;
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        if ((flags & 0x8000) == 0) return null; // query, not response
        ushort qd = BinaryPrimitives.ReadUInt16BigEndian(packet[4..6]);
        ushort an = BinaryPrimitives.ReadUInt16BigEndian(packet[6..8]);
        ushort ns = BinaryPrimitives.ReadUInt16BigEndian(packet[8..10]);
        ushort ar = BinaryPrimitives.ReadUInt16BigEndian(packet[10..12]);
        int offset = 12;
        for (int i=0;i<qd && offset<packet.Length;i++)
        {
            if (!SkipName(packet,ref offset) || offset + 4 > packet.Length) return null;
            offset += 4;
        }
        string host = "", model = "", type = "", manufacturer = "", serviceType = "";
        int totalRr = Math.Min(48,an + ns + ar);
        for (int i=0;i<totalRr && offset<packet.Length;i++)
        {
            string rrName = ReadName(packet,ref offset);
            if (offset + 10 > packet.Length) break;
            ushort rrType = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..(offset+2)]);
            ushort rdLen = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset+8)..(offset+10)]);
            offset += 10;
            if (offset + rdLen > packet.Length) break;
            var rdata = packet.Slice(offset,rdLen);
            int rdataStart = offset;
            offset += rdLen;

            if (serviceType == "") serviceType = InferServiceType(rrName);

            if (rrType is 1 or 28 && rrName.EndsWith(".local",StringComparison.OrdinalIgnoreCase))
            {
                var clean = Client.CleanName(rrName[..^6]);
                if (clean != "") host = clean;
            }
            else if (rrType == 12) // PTR
            {
                int ptrPos = rdataStart;
                string target = ReadName(packet,ref ptrPos);
                if (serviceType == "") serviceType = InferServiceType(target);
                if (target.Contains(".local",StringComparison.OrdinalIgnoreCase) && host == "")
                {
                    int dot = target.IndexOf('.');
                    if (dot > 0 && !target.StartsWith('_'))
                    {
                        var clean = Client.CleanName(target[..dot]);
                        if (clean != "") host = clean;
                    }
                }
            }
            else if (rrType == 33 && rdLen > 6) // SRV
            {
                int srvPos = rdataStart + 6;
                string target = ReadName(packet,ref srvPos);
                if (target.EndsWith(".local",StringComparison.OrdinalIgnoreCase))
                {
                    var clean = Client.CleanName(target[..^6]);
                    if (clean != "" && host == "") host = clean;
                }
            }
            else if (rrType == 16) // TXT
            {
                int pos = 0;
                while (pos < rdata.Length)
                {
                    int len = rdata[pos++];
                    if (len == 0 || pos + len > rdata.Length) break;
                    string kv = Encoding.UTF8.GetString(rdata.Slice(pos,len));
                    pos += len;
                    int eq = kv.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = kv[..eq].Trim().ToLowerInvariant();
                    string v = kv[(eq+1)..].Trim();
                    if (v.Length == 0) continue;
                    switch (k)
                    {
                        case "md":
                        case "model":
                        case "rpmd":
                        case "am":
                        case "product":
                            if (model == "") model = MapModelName(v.Trim('(',')'));
                            break;
                        case "ty":
                            if (model == "") model = MapModelName(v);
                            if (type == "") type = v;
                            break;
                        case "fn":
                            var cleanFn = Client.CleanName(v);
                            if (cleanFn != "") host = cleanFn;
                            break;
                        case "usb_mfg":
                        case "mfg":
                        case "manufacturer":
                            if (manufacturer == "") manufacturer = Client.CleanName(v);
                            break;
                    }
                }
            }
        }
        if (type == "" && model != "") type = Client.InferType(model,"");
        if (type == "") type = serviceType;
        if (host == "" && model == "" && type == "" && manufacturer == "") return null;
        return new(sourceIp.ToString(),host,model,type,"mDNS",manufacturer);
    }

    static bool SkipName(ReadOnlySpan<byte> packet,ref int offset)
    {
        int jumps = 0;
        while (offset < packet.Length && jumps++ < 64)
        {
            byte len = packet[offset];
            if (len == 0) { offset++; return true; }
            if ((len & 0xC0) == 0xC0) { offset += 2; return offset <= packet.Length; }
            offset += 1 + len;
        }
        return false;
    }

    static string ReadName(ReadOnlySpan<byte> packet,ref int offset)
    {
        var sb = new StringBuilder();
        int cur = offset, endOffset = -1, jumps = 0;
        while (cur < packet.Length && jumps++ < 32)
        {
            byte len = packet[cur];
            if (len == 0) { cur++; if (endOffset < 0) offset = cur; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (cur + 1 >= packet.Length) break;
                if (endOffset < 0) endOffset = cur + 2;
                int ptr = ((len & 0x3F) << 8) | packet[cur + 1];
                if (ptr >= packet.Length) break;
                cur = ptr;
                continue;
            }
            cur++;
            if (cur + len > packet.Length) break;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(packet.Slice(cur,len)));
            cur += len;
        }
        if (endOffset >= 0) offset = endOffset; else offset = cur;
        return sb.ToString();
    }

    public static byte[] BuildMdnsQuery(IEnumerable<string> names)
    {
        var list = names.ToArray();
        using var ms = new MemoryStream();
        byte[] header = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4,2),(ushort)list.Length);
        ms.Write(header);
        foreach (var name in list)
        {
            foreach (var label in name.Split('.',StringSplitOptions.RemoveEmptyEntries))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                if (bytes.Length > 63) continue;
                ms.WriteByte((byte)bytes.Length);
                ms.Write(bytes);
            }
            ms.WriteByte(0);
            ms.Write([0x00,0x0C,0x00,0x01]); // PTR, IN
        }
        return ms.ToArray();
    }

    public static string ExtractSsdpLocation(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return "";
        foreach (var raw in payload.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("LOCATION:",StringComparison.OrdinalIgnoreCase))
                return line[9..].Trim();
        }
        return "";
    }

    public static LanHint? ParseSsdpPacket(string payload,IPAddress sourceIp)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        string server = "", usn = "", st = "";
        foreach (var raw in payload.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("SERVER:",StringComparison.OrdinalIgnoreCase)) server = line[7..].Trim();
            else if (line.StartsWith("USN:",StringComparison.OrdinalIgnoreCase)) usn = line[4..].Trim();
            else if (line.StartsWith("ST:",StringComparison.OrdinalIgnoreCase)) st = line[3..].Trim();
        }
        if (server == "" && usn == "" && st == "") return null;
        string combined = $"{server} {usn} {st}";
        string type = InferUpnpType(combined);
        // Only treat SERVER as model if it isn't generic OS/UPnP boilerplate.
        string model = server.Contains("UPnP/",StringComparison.OrdinalIgnoreCase) && server.Contains("Linux",StringComparison.OrdinalIgnoreCase) ? "" : server;
        return new(sourceIp.ToString(),"",model,type,"SSDP");
    }

    static string InferUpnpType(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lower = text.ToLowerInvariant();
        if (lower.Contains("internetgateway") || lower.Contains("wanconnection") || lower.Contains("wandevice") || lower.Contains("router")) return "Router";
        if (lower.Contains("printer") || lower.Contains("printbasic") || lower.Contains("printenhanced")) return "Printer";
        if (lower.Contains("camera") || lower.Contains("ipcam") || lower.Contains("doorbell")) return "Camera";
        if (lower.Contains("zoneplayer") || lower.Contains("sonos") || lower.Contains("speaker") || lower.Contains("audio")) return "Speaker";
        if (lower.Contains("television") || lower.Contains("smarttv") || lower.Contains("bravia") || lower.Contains("webos") || lower.Contains("tizen") || lower.Contains("samsung") && lower.Contains("tv")) return "TV";
        if (lower.Contains("mediarenderer") || lower.Contains("dial") || lower.Contains("roku") || lower.Contains("chromecast") || lower.Contains("cast")) return "TV";
        if (lower.Contains("mediaserver") || lower.Contains("nas") || lower.Contains("synology") || lower.Contains("qnap")) return "Server";
        if (lower.Contains("hue") || lower.Contains("wemo") || lower.Contains("smartplug") || lower.Contains("light")) return "Smart Home";
        return Client.InferType(text,"");
    }

    public static LanHint? ParseUpnpDeviceXml(string xml,IPAddress sourceIp)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml),new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 128 * 1024
            });
            var doc = XDocument.Load(reader);
            var device = doc.Descendants().FirstOrDefault(e=>e.Name.LocalName.Equals("device",StringComparison.OrdinalIgnoreCase));
            if (device == null) return null;
            string Read(string name) => device.Elements().FirstOrDefault(e=>e.Name.LocalName.Equals(name,StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? "";
            string friendly = Client.CleanName(Read("friendlyName"));
            string mfg = Client.CleanName(Read("manufacturer"));
            string modelName = Read("modelName");
            string modelDesc = Read("modelDescription");
            string devType = Read("deviceType");
            string model = !string.IsNullOrWhiteSpace(modelName) ? MapModelName(modelName) : MapModelName(modelDesc);
            string type = InferUpnpType($"{devType} {model} {modelDesc} {friendly} {mfg}");
            if (friendly == "" && model == "" && mfg == "" && type == "") return null;
            return new(sourceIp.ToString(),friendly,model,type,"UPnP",mfg);
        }
        catch (Exception)
        {
            return null;
        }
    }

    static async Task<LanHint?> FetchUpnpXmlAsync(string location,NetworkView view,CancellationToken token)
    {
        if (!Uri.TryCreate(location,UriKind.Absolute,out var uri)) return null;
        if (!uri.Scheme.Equals("http",StringComparison.OrdinalIgnoreCase)) return null;
        if (!IPAddress.TryParse(uri.Host,out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return null;
        string ipText = ip.ToString();
        if (!view.OnLink(ipText) || ipText == view.Address) return null;
        try
        {
            using var resp = await localHttp.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is > 65536) return null;
            using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buf = new byte[65536];
            int total = 0, n;
            while (total < buf.Length && (n = await stream.ReadAsync(buf.AsMemory(total,buf.Length - total),token).ConfigureAwait(false)) > 0)
                total += n;
            string xml = Encoding.UTF8.GetString(buf,0,total);
            return ParseUpnpDeviceXml(xml,ip);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static LanHint MergeHint(LanHint? existing,LanHint incoming)
    {
        if (existing == null) return incoming;
        static string Pick(string a,string b,bool preferIncoming) =>
            preferIncoming ? (!string.IsNullOrWhiteSpace(b) ? b : a) : (!string.IsNullOrWhiteSpace(a) ? a : b);
        bool upnpOrMdns = incoming.Source is "UPnP" or "mDNS";
        return new(
            incoming.Ip,
            Pick(existing.Hostname,incoming.Hostname,upnpOrMdns && string.IsNullOrWhiteSpace(existing.Hostname)),
            Pick(existing.Model,incoming.Model,upnpOrMdns && (string.IsNullOrWhiteSpace(existing.Model) || existing.Source == "SSDP")),
            Pick(existing.DeviceType,incoming.DeviceType,upnpOrMdns && string.IsNullOrWhiteSpace(existing.DeviceType)),
            string.IsNullOrWhiteSpace(existing.Source) || upnpOrMdns ? incoming.Source : existing.Source,
            Pick(existing.Manufacturer,incoming.Manufacturer,upnpOrMdns && string.IsNullOrWhiteSpace(existing.Manufacturer))
        );
    }

    public static async Task<Dictionary<string,LanHint>> QuerySsdpAsync(NetworkView view,CancellationToken token)
    {
        var results = new ConcurrentDictionary<string,LanHint>(StringComparer.Ordinal);
        var locations = new ConcurrentDictionary<string,string>(StringComparer.Ordinal);
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.ReceiveTimeout = 900;
            var group = new IPEndPoint(IPAddress.Parse("239.255.255.250"),1900);
            foreach (string st in new[] { "upnp:rootdevice","ssdp:all" })
            {
                var req = Encoding.ASCII.GetBytes(
                    $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: {st}\r\n\r\n");
                await udp.SendAsync(req,group,token).ConfigureAwait(false);
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(1100);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    string payload = Encoding.UTF8.GetString(res.Buffer);
                    var ip = res.RemoteEndPoint.Address;
                    if (!view.OnLink(ip.ToString())) continue;
                    var hint = ParseSsdpPacket(payload,ip);
                    if (hint != null) results.AddOrUpdate(hint.Ip,hint,(_,prev)=>MergeHint(prev,hint));
                    var loc = ExtractSsdpLocation(payload);
                    if (loc != "") locations.TryAdd(ip.ToString(),loc);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
            }
        }
        catch (Exception) { }

        if (locations.Count > 0)
        {
            using var gate = new SemaphoreSlim(8);
            await Task.WhenAll(locations.Select(async pair =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var xmlHint = await FetchUpnpXmlAsync(pair.Value,view,token).ConfigureAwait(false);
                    if (xmlHint != null) results.AddOrUpdate(xmlHint.Ip,xmlHint,(_,prev)=>MergeHint(prev,xmlHint));
                }
                finally { gate.Release(); }
            })).ConfigureAwait(false);
        }
        return new(results,StringComparer.Ordinal);
    }

    public static async Task<Dictionary<string,LanHint>> QueryMdnsAsync(NetworkView view,CancellationToken token)
    {
        var results = new Dictionary<string,LanHint>(StringComparer.Ordinal);
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            var query = BuildMdnsQuery(MdnsBrowseServices);
            await udp.SendAsync(query,new IPEndPoint(IPAddress.Parse("224.0.0.251"),5353),token).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(1000);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    var ip = res.RemoteEndPoint.Address;
                    if (!view.OnLink(ip.ToString())) continue;
                    var hint = ParseMdnsPacket(res.Buffer,ip);
                    if (hint != null)
                        results[hint.Ip] = MergeHint(results.GetValueOrDefault(hint.Ip),hint);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
            }
        }
        catch (Exception) { }
        return results;
    }

    public static string ParseNetBiosResponse(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 58) return "";
        int count = packet[56];
        int offset = 57;
        for (int i=0;i<count && offset + 18 <= packet.Length;i++,offset += 18)
        {
            byte suffix = packet[offset + 15];
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset+16)..(offset+18)]);
            bool group = (flags & 0x8000) != 0;
            if (!group && suffix == 0x00)
            {
                var raw = Encoding.ASCII.GetString(packet.Slice(offset,15)).Trim();
                var clean = Client.CleanName(raw);
                if (clean != "") return clean;
            }
        }
        return "";
    }

    public static async Task<string> QueryNetBiosAsync(string ipText,CancellationToken token)
    {
        if (!IPAddress.TryParse(ipText,out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return "";
        byte[] query =
        [
            0x4E,0x4C,0x00,0x00,0x00,0x01,0x00,0x00,0x00,0x00,0x00,0x00,
            0x20,0x43,0x4B,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,
            0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,
            0x41,0x00,0x00,0x21,0x00,0x01
        ];
        using var udp = new UdpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(900);
        try
        {
            await udp.SendAsync(query,new IPEndPoint(ip,137),cts.Token).ConfigureAwait(false);
            var resp = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
            return ParseNetBiosResponse(resp.Buffer);
        }
        catch (Exception) { return ""; }
    }

    static async Task<bool> IsPortOpenAsync(IPAddress ip,int port,CancellationToken token)
    {
        using var client = new TcpClient(ip.AddressFamily);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(320);
        try
        {
            await client.ConnectAsync(ip,port,cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) { return false; }
    }

    public static async Task<string> ProbeDeviceTypeByPortsAsync(string ipText,CancellationToken token)
    {
        if (!IPAddress.TryParse(ipText,out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return "";
        (int Port,string Type)[] probes =
        [
            (62078,"Mobile"),  // Apple lockdownd (iPhone/iPad)
            (9100,"Printer"),  // JetDirect raw print
            (631,"Printer"),   // IPP
            (554,"Camera"),    // RTSP camera
            (8009,"TV"),       // Google Cast / Android TV
            (3389,"Desktop"),  // Windows RDP
            (445,"Desktop"),   // Windows SMB
            (548,"Desktop"),   // Apple AFP
            (22,"Server")      // SSH
        ];
        var checks = probes.Select(async p => (p.Type,Open:await IsPortOpenAsync(ip,p.Port,token).ConfigureAwait(false))).ToArray();
        var results = await Task.WhenAll(checks).ConfigureAwait(false);
        return results.FirstOrDefault(r=>r.Open).Type ?? "";
    }

    public static async Task<Dictionary<string,LanHint>> DiscoverAsync(NetworkView view,IReadOnlyList<(string Ip,bool NeedName,bool NeedType)> targets,CancellationToken token)
    {
        var merged = new ConcurrentDictionary<string,LanHint>(StringComparer.Ordinal);
        void Put(LanHint h) => merged.AddOrUpdate(h.Ip,h,(_,prev)=>MergeHint(prev,h));

        var ssdpTask = QuerySsdpAsync(view,token);
        var mdnsTask = QueryMdnsAsync(view,token);

        using var gate = new SemaphoreSlim(12);
        var hostTasks = targets.Take(64).Select(async t =>
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!view.OnLink(t.Ip)) return;
                string host = "", type = "", source = "";
                if (t.NeedName)
                {
                    try
                    {
                        var entry = await Dns.GetHostEntryAsync(IPAddress.Parse(t.Ip)).WaitAsync(TimeSpan.FromMilliseconds(1100),token).ConfigureAwait(false);
                        if (entry.AddressList.Any(a=>a.ToString() == t.Ip))
                        {
                            var clean = Client.CleanName(entry.HostName);
                            if (clean != "") { host = clean; source = "DNS"; }
                        }
                    }
                    catch (Exception) { }

                    if (host == "")
                    {
                        var nb = await QueryNetBiosAsync(t.Ip,token).ConfigureAwait(false);
                        if (nb != "")
                        {
                            host = nb;
                            source = "NetBIOS";
                            if (type == "") type = Client.InferType(nb,"") is { Length:>0 } inferred ? inferred : "Desktop";
                        }
                    }
                }
                if (t.NeedType && type == "")
                {
                    var probed = await ProbeDeviceTypeByPortsAsync(t.Ip,token).ConfigureAwait(false);
                    if (probed != "")
                    {
                        type = probed;
                        if (source == "") source = "Service probe";
                    }
                }
                if (host != "" || type != "")
                    Put(new(t.Ip,host,"",type,source));
            }
            catch (Exception) { }
            finally { gate.Release(); }
        }).ToArray();

        var ssdp = await ssdpTask.ConfigureAwait(false);
        foreach (var h in ssdp.Values) Put(h);
        var mdns = await mdnsTask.ConfigureAwait(false);
        foreach (var h in mdns.Values) Put(h);
        await Task.WhenAll(hostTasks).ConfigureAwait(false);
        return new(merged,StringComparer.Ordinal);
    }
}

sealed class LanDiscoveryListener : IDisposable
{
    readonly ConcurrentDictionary<string,LanHint> hints = new(StringComparer.Ordinal);
    readonly CancellationTokenSource stop = new();
    readonly UdpClient? mdns, ssdp;

    public LanDiscoveryListener()
    {
        mdns = TryBindMulticast(IPAddress.Parse("224.0.0.251"),5353);
        ssdp = TryBindMulticast(IPAddress.Parse("239.255.255.250"),1900);
        if (mdns != null) _ = Loop(mdns,true);
        if (ssdp != null) _ = Loop(ssdp,false);
    }

    static UdpClient? TryBindMulticast(IPAddress group,int port)
    {
        try
        {
            var client = new UdpClient();
            client.Client.SetSocketOption(SocketOptionLevel.Socket,SocketOptionName.ReuseAddress,true);
            client.Client.Bind(new IPEndPoint(IPAddress.Any,port));
            client.JoinMulticastGroup(group);
            return client;
        }
        catch (Exception) { return null; }
    }

    async Task Loop(UdpClient client,bool isMdns)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var res = await client.ReceiveAsync(stop.Token).ConfigureAwait(false);
                var hint = isMdns
                    ? LanDiscovery.ParseMdnsPacket(res.Buffer,res.RemoteEndPoint.Address)
                    : LanDiscovery.ParseSsdpPacket(Encoding.ASCII.GetString(res.Buffer),res.RemoteEndPoint.Address);
                if (hint != null)
                {
                    if (hints.Count >= 512) hints.Clear();
                    hints.AddOrUpdate(hint.Ip,hint,(_,prev)=>LanDiscovery.MergeHint(prev,hint));
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { await Task.Delay(500); }
        }
    }

    public Dictionary<string,LanHint> Snapshot() => new(hints,StringComparer.Ordinal);

    public void Dispose()
    {
        stop.Cancel();
        mdns?.Dispose();
        ssdp?.Dispose();
        stop.Dispose();
    }
}
