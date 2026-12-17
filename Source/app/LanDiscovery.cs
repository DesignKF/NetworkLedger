using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace NetworkLedger;

sealed record LanHint(
    string Ip,
    string Hostname="",
    string Model="",
    string DeviceType="",
    string Source="",
    string Manufacturer="",
    string FriendlyName="",
    string FriendlyNameSource="",
    string FriendlyNameReason="",
    string HostnameSource="",
    string HostnameReason="",
    string ModelSource="",
    string ModelReason="",
    string TypeSource="",
    string TypeReason="");

sealed class LanDiscoveryCache
{
    sealed record Entry(LanHint? Hint,DateTimeOffset ExpiresAt);
    readonly ConcurrentDictionary<string,Entry> items=new(StringComparer.Ordinal);
    static readonly TimeSpan PositiveTtl=TimeSpan.FromMinutes(5);
    static readonly TimeSpan NegativeTtl=TimeSpan.FromSeconds(90);

    static string Key(string networkKey,string mac,string ip)=>$"{networkKey}|{mac}|{ip}";

    public bool TryGet(string networkKey,string mac,string ip,DateTimeOffset now,out LanHint? hint)
    {
        if(items.TryGetValue(Key(networkKey,mac,ip),out var entry) && entry.ExpiresAt>now)
        {
            hint=entry.Hint;
            return true;
        }
        hint=null;
        return false;
    }

    public void Set(string networkKey,string mac,string ip,LanHint? hint,DateTimeOffset now)
    {
        if(items.Count>=512) items.Clear();
        items[Key(networkKey,mac,ip)]=new(hint,now+(hint!=null?PositiveTtl:NegativeTtl));
    }

    public void InvalidateIp(string ip)
    {
        if(string.IsNullOrEmpty(ip)) return;
        string suffix="|"+ip;
        foreach(var key in items.Keys)
            if(key.EndsWith(suffix,StringComparison.Ordinal)) items.TryRemove(key,out _);
    }

    public void Clear()=>items.Clear();
}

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
        "_ipps._tcp.local",
        "_printer._tcp.local",
        "_googlecast._tcp.local",
        "_workstation._tcp.local",
        "_smb._tcp.local",
        "_http._tcp.local",
        "_hap._tcp.local",
        "_matter._tcp.local",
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
                "iphone17,5" => "iPhone 16e",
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
                "iphone12,1" => "iPhone 11",
                "iphone12,3" => "iPhone 11 Pro",
                "iphone12,5" => "iPhone 11 Pro Max",
                "iphone12,8" => "iPhone SE (2nd gen)",
                _ => value.Contains(',') ? "iPhone" : value
            };
        }
        if (value.StartsWith("Mac1",StringComparison.OrdinalIgnoreCase) && value.Contains(','))
        {
            return value.ToLowerInvariant() switch
            {
                "mac14,2" or "mac14,15" or "mac15,12" or "mac15,13" or "mac16,12" or "mac16,13" => "MacBook Air",
                "mac14,5" or "mac14,6" or "mac14,7" or "mac14,9" or "mac14,10" or
                "mac15,3" or "mac15,6" or "mac15,7" or "mac15,8" or "mac15,9" or "mac15,10" or "mac15,11" or
                "mac16,1" or "mac16,5" or "mac16,6" or "mac16,7" or "mac16,8" => "MacBook Pro",
                "mac14,3" or "mac14,12" or "mac16,10" or "mac16,11" => "Mac mini",
                "mac14,13" or "mac14,14" => "Mac Studio",
                "mac14,8" => "Mac Pro",
                "mac15,4" or "mac15,5" or "mac16,2" or "mac16,3" => "iMac",
                _ => value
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

    static (string Type,string ServiceLabel) InferMdnsServiceType(string text)
    {
        if (string.IsNullOrEmpty(text)) return ("","");
        var lower = text.ToLowerInvariant();
        if (lower.Contains("_ipp.") || lower.Contains("_ipps.") || lower.Contains("_printer.") || lower.Contains("_pdl-datastream."))
            return ("Printer","mDNS printer service");
        if (lower.Contains("_googlecast.")) return ("Streaming","mDNS Google Cast service");
        if (lower.Contains("_sonos.") || lower.Contains("_spotify-connect.")) return ("Speaker","mDNS audio service");
        if (lower.Contains("_hap.") || lower.Contains("_matter.") || lower.Contains("_esphomelib.")) return ("Smart Home","mDNS smart home service");
        if (lower.Contains("_axis-video.") || lower.Contains("_rtsp.")) return ("Camera","mDNS camera service");
        if (lower.Contains("_companion-link.") || lower.Contains("_apple-mobdev")) return ("Mobile","mDNS companion service");
        return ("","");
    }

    static string CleanMdnsInstanceName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string value = raw.Trim();
        // RAOP / AirPlay instances often prefix with 12-hex MAC + '@' (e.g., "AABBCCDDEEFF@Living Room")
        value = Regex.Replace(value,@"^[0-9A-Fa-f]{12}@","");
        // Unescape DNS-SD escaped spaces/dots if present
        value = value.Replace(@"\ "," ").Replace(@"\.",".");
        // Reject bare UUID/hex-only identifiers
        if (Regex.IsMatch(value,@"^[0-9A-Fa-f:-]{8,}$")) return "";
        return Client.CleanName(value);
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
        string friendly = "", friendlyReason = "", host = "", model = "", manufacturer = "";
        string serviceType = "", serviceReason = "";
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

            if (serviceType == "")
            {
                var inferred = InferMdnsServiceType(rrName);
                if (inferred.Type != "") (serviceType,serviceReason) = inferred;
            }

            if (rrType is 1 or 28 && rrName.EndsWith(".local",StringComparison.OrdinalIgnoreCase))
            {
                var clean = Client.CleanName(rrName[..^6]);
                if (clean != "" && host == "") host = clean;
            }
            else if (rrType == 12) // PTR
            {
                int ptrPos = rdataStart;
                string target = ReadName(packet,ref ptrPos);
                if (serviceType == "")
                {
                    var inferred = InferMdnsServiceType(target);
                    if (inferred.Type != "") (serviceType,serviceReason) = inferred;
                }
                if (target.Contains(".local",StringComparison.OrdinalIgnoreCase) && friendly == "")
                {
                    int dot = target.IndexOf('.');
                    if (dot > 0 && !target.StartsWith('_'))
                    {
                        var clean = CleanMdnsInstanceName(target[..dot]);
                        if (clean != "") { friendly = clean; friendlyReason = "mDNS service name"; }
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
                        case "usb_mdl":
                        case "rmodel":
                        case "ty":
                            if (model == "")
                            {
                                string mapped = MapModelName(v.Trim('(',')'));
                                string cleaned = Client.CleanModel(mapped,manufacturer);
                                if (cleaned != "") model = cleaned;
                            }
                            break;
                        case "fn":
                            var cleanFn = Client.CleanName(v);
                            if (cleanFn != "") { friendly = cleanFn; friendlyReason = "mDNS advertisement"; }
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

        // Re-validate model against discovered manufacturer (in case model appeared before mfg in TXT)
        if (model != "") model = Client.CleanModel(model,manufacturer);

        string type = "", typeSource = "", typeReason = "";
        if (model != "")
        {
            string fromModel = Client.InferTypeFromText(model);
            if (fromModel != "")
            {
                type = fromModel;
                typeSource = Client.SourceDevice;
                typeReason = "Derived from mDNS model";
            }
        }
        if (type == "" && serviceType != "")
        {
            type = serviceType;
            typeSource = Client.SourceLocalService;
            typeReason = serviceReason;
        }

        if (friendly == "" && host == "" && model == "" && type == "" && manufacturer == "") return null;
        return new(
            Ip: sourceIp.ToString(),
            Hostname: host,
            Model: model,
            DeviceType: type,
            Source: "mDNS",
            Manufacturer: manufacturer,
            FriendlyName: friendly,
            FriendlyNameSource: friendly != "" ? Client.SourceDevice : "",
            FriendlyNameReason: friendly != "" ? friendlyReason : "",
            HostnameSource: host != "" ? Client.SourceDevice : "",
            HostnameReason: host != "" ? "mDNS hostname" : "",
            ModelSource: model != "" ? Client.SourceDevice : "",
            ModelReason: model != "" ? "mDNS advertisement" : "",
            TypeSource: typeSource,
            TypeReason: typeReason);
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
        if (type == "") return null;
        // Raw SSDP SERVER headers are OS/protocol strings, not exact device models.
        return new(
            Ip: sourceIp.ToString(),
            DeviceType: type,
            Source: "SSDP",
            TypeSource: Client.SourceLocalService,
            TypeReason: "SSDP advertisement");
    }

    static string InferUpnpType(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lower = text.ToLowerInvariant();
        if (lower.Contains("internetgateway") || lower.Contains("wanconnection") || lower.Contains("wandevice") || lower.Contains(":router")) return "Router";
        if (lower.Contains("printer") || lower.Contains("printbasic") || lower.Contains("printenhanced")) return "Printer";
        if (lower.Contains("digitalsecuritycamera") || lower.Contains("camera") || lower.Contains("ipcam") || lower.Contains("doorbell")) return "Camera";
        if (lower.Contains("zoneplayer") || lower.Contains("sonos") || lower.Contains("speaker")) return "Speaker";
        if (lower.Contains("television") || lower.Contains("smarttv") || lower.Contains("bravia") || lower.Contains("webos") || lower.Contains("tizen") || (lower.Contains("samsung") && lower.Contains("tv"))) return "TV";
        if (lower.Contains("roku") || lower.Contains("chromecast") || lower.Contains("appletv") || lower.Contains("firetv")) return "Streaming";
        if (lower.Contains("mediarenderer") || lower.Contains("dial")) return "TV";
        if (lower.Contains("mediaserver") || lower.Contains("synology") || lower.Contains("qnap")) return "Server";
        if (lower.Contains("hue") || lower.Contains("wemo") || lower.Contains("smartplug")) return "Smart Home";
        return Client.InferTypeFromText(text);
    }

    static string CombineUpnpModel(string modelName,string modelNumber,string modelDesc,string manufacturer)
    {
        string primary = MapModelName(modelName);
        string num = (modelNumber ?? "").Trim();
        if (num is "0" or "1" or "1.0" or "1.00" or "0.0" or "none" or "n/a" or "unknown") num = "";
        string combined = primary;
        if (primary != "" && num != "" &&
            !primary.Contains(num,StringComparison.OrdinalIgnoreCase) &&
            !num.Contains(primary,StringComparison.OrdinalIgnoreCase) &&
            primary.Length + num.Length + 1 <= 64 &&
            !num.Equals(manufacturer,StringComparison.OrdinalIgnoreCase) &&
            !num.Equals(Client.CleanVendor(manufacturer),StringComparison.OrdinalIgnoreCase))
        {
            combined = $"{primary} {num}";
        }
        else if (primary == "" && num != "")
        {
            combined = MapModelName(num);
        }

        string cleaned = Client.CleanModel(combined,manufacturer);
        if (cleaned != "") return cleaned;
        cleaned = Client.CleanModel(primary,manufacturer);
        if (cleaned != "") return cleaned;
        return Client.CleanModel(MapModelName(modelDesc),manufacturer);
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
            string modelNumber = Read("modelNumber");
            string modelDesc = Read("modelDescription");
            string devType = Read("deviceType");
            string model = CombineUpnpModel(modelName,modelNumber,modelDesc,mfg);

            string type = "", typeSource = "", typeReason = "";
            string explicitType = InferUpnpType($"{devType} {model} {modelDesc}");
            if (explicitType != "")
            {
                type = explicitType;
                typeSource = Client.SourceDevice;
                typeReason = "UPnP device description";
            }
            else
            {
                string fromFriendly = Client.InferTypeFromText(friendly);
                if (fromFriendly != "")
                {
                    type = fromFriendly;
                    typeSource = Client.SourceLocalService;
                    typeReason = "Inferred from UPnP friendly name";
                }
            }

            if (friendly == "" && model == "" && mfg == "" && type == "") return null;
            return new(
                Ip: sourceIp.ToString(),
                Hostname: "",
                Model: model,
                DeviceType: type,
                Source: "UPnP",
                Manufacturer: mfg,
                FriendlyName: friendly,
                FriendlyNameSource: friendly != "" ? Client.SourceDevice : "",
                FriendlyNameReason: friendly != "" ? "UPnP device description" : "",
                ModelSource: model != "" ? Client.SourceDevice : "",
                ModelReason: model != "" ? "UPnP device description" : "",
                TypeSource: typeSource,
                TypeReason: typeReason);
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
        static (string Val,string Src,string Rsn) PickField(string v1,string s1,string r1,string v2,string s2,string r2)
        {
            bool has1 = !string.IsNullOrWhiteSpace(v1);
            bool has2 = !string.IsNullOrWhiteSpace(v2);
            if (!has1) return (v2,s2,r2);
            if (!has2) return (v1,s1,r1);
            int rank1 = Client.EvidenceRank(s1,r1);
            int rank2 = Client.EvidenceRank(s2,r2);
            if (rank2 > rank1) return (v2,s2,r2);
            if (rank2 == rank1 && v2.Length > v1.Length && v2.Contains(v1,StringComparison.OrdinalIgnoreCase))
                return (v2,s2,r2);
            return (v1,s1,r1);
        }

        var fn = PickField(existing.FriendlyName,existing.FriendlyNameSource,existing.FriendlyNameReason,
            incoming.FriendlyName,incoming.FriendlyNameSource,incoming.FriendlyNameReason);
        var host = PickField(existing.Hostname,existing.HostnameSource,existing.HostnameReason,
            incoming.Hostname,incoming.HostnameSource,incoming.HostnameReason);
        var model = PickField(existing.Model,existing.ModelSource,existing.ModelReason,
            incoming.Model,incoming.ModelSource,incoming.ModelReason);
        var type = PickField(existing.DeviceType,existing.TypeSource,existing.TypeReason,
            incoming.DeviceType,incoming.TypeSource,incoming.TypeReason);
        string maker = !string.IsNullOrWhiteSpace(existing.Manufacturer) && incoming.Source != "UPnP"
            ? existing.Manufacturer
            : (!string.IsNullOrWhiteSpace(incoming.Manufacturer) ? incoming.Manufacturer : existing.Manufacturer);
        string src = incoming.Source is "UPnP" or "mDNS" ? incoming.Source
            : (!string.IsNullOrWhiteSpace(existing.Source) ? existing.Source : incoming.Source);

        return new(
            Ip: incoming.Ip,
            Hostname: host.Val,
            Model: model.Val,
            DeviceType: type.Val,
            Source: src,
            Manufacturer: maker,
            FriendlyName: fn.Val,
            FriendlyNameSource: fn.Src,
            FriendlyNameReason: fn.Rsn,
            HostnameSource: host.Src,
            HostnameReason: host.Rsn,
            ModelSource: model.Src,
            ModelReason: model.Rsn,
            TypeSource: type.Src,
            TypeReason: type.Rsn);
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
        // Restrict to high-confidence single-purpose local service ports without any credential probing.
        (int Port,string Type)[] probes =
        [
            (62078,"Mobile"),  // Apple lockdownd (iPhone/iPad)
            (9100,"Printer"),  // JetDirect raw print
            (631,"Printer"),   // IPP
            (554,"Camera"),    // RTSP camera
            (8009,"Streaming"),// Google Cast
            (3389,"Desktop")   // Windows RDP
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
                string host = "", hostSource = "", hostReason = "";
                string type = "", typeSource = "", typeReason = "";
                if (t.NeedName)
                {
                    var nb = await QueryNetBiosAsync(t.Ip,token).ConfigureAwait(false);
                    if (nb != "")
                    {
                        host = nb;
                        hostSource = Client.SourceDevice;
                        hostReason = "NetBIOS name";
                    }
                    else
                    {
                        try
                        {
                            var entry = await Dns.GetHostEntryAsync(IPAddress.Parse(t.Ip)).WaitAsync(TimeSpan.FromMilliseconds(1100),token).ConfigureAwait(false);
                            if (entry.AddressList.Any(a=>a.ToString() == t.Ip))
                            {
                                var clean = Client.CleanName(entry.HostName);
                                if (clean != "")
                                {
                                    host = clean;
                                    hostSource = Client.SourceLocalService;
                                    hostReason = "Windows DNS lookup";
                                }
                            }
                        }
                        catch (Exception) { }
                    }
                }
                if (t.NeedType && type == "")
                {
                    var probed = await ProbeDeviceTypeByPortsAsync(t.Ip,token).ConfigureAwait(false);
                    if (probed != "")
                    {
                        type = probed;
                        typeSource = Client.SourceLocalService;
                        typeReason = "Local service port";
                    }
                }
                if (host != "" || type != "")
                    Put(new(
                        Ip: t.Ip,
                        Hostname: host,
                        DeviceType: type,
                        Source: hostReason != "" ? hostReason : typeReason,
                        HostnameSource: hostSource,
                        HostnameReason: hostReason,
                        TypeSource: typeSource,
                        TypeReason: typeReason));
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
    sealed record PassiveEntry(LanHint Hint,DateTimeOffset ObservedAt);
    readonly ConcurrentDictionary<string,PassiveEntry> hints = new(StringComparer.Ordinal);
    readonly CancellationTokenSource stop = new();
    readonly UdpClient? mdns, ssdp;
    static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(3);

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
                    var now = DateTimeOffset.UtcNow;
                    if (hints.Count >= 512) hints.Clear();
                    hints.AddOrUpdate(
                        hint.Ip,
                        new PassiveEntry(hint,now),
                        (_,prev)=> new PassiveEntry(
                            now - prev.ObservedAt <= EntryTtl ? LanDiscovery.MergeHint(prev.Hint,hint) : hint,
                            now));
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception) { await Task.Delay(500); }
        }
    }

    public void InvalidateIp(string ip)
    {
        if (!string.IsNullOrEmpty(ip)) hints.TryRemove(ip,out _);
    }

    public Dictionary<string,LanHint> Snapshot()
    {
        var cutoff = DateTimeOffset.UtcNow - EntryTtl;
        var active = new Dictionary<string,LanHint>(StringComparer.Ordinal);
        foreach (var (ip,entry) in hints)
        {
            if (entry.ObservedAt >= cutoff) active[ip] = entry.Hint;
            else hints.TryRemove(ip,out _);
        }
        return active;
    }

    public void Dispose()
    {
        stop.Cancel();
        mdns?.Dispose();
        ssdp?.Dispose();
        stop.Dispose();
    }
}
