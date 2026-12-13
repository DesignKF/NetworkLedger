using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetworkLedger;

sealed record LanHint(string Ip,string Hostname,string Model="",string DeviceType="",string Source="");

static class LanDiscovery
{
    public static LanHint? ParseMdnsPacket(ReadOnlySpan<byte> packet,IPAddress sourceIp)
    {
        if (packet.Length < 12) return null;
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        if ((flags & 0x8000) == 0) return null; // query, not response
        ushort qd = BinaryPrimitives.ReadUInt16BigEndian(packet[4..6]);
        ushort an = BinaryPrimitives.ReadUInt16BigEndian(packet[6..8]);
        ushort ar = BinaryPrimitives.ReadUInt16BigEndian(packet[10..12]);
        int offset = 12;
        for (int i=0;i<qd && offset<packet.Length;i++)
        {
            if (!SkipName(packet,ref offset) || offset + 4 > packet.Length) return null;
            offset += 4;
        }
        string host = "", model = "", type = "";
        int totalRr = Math.Min(32,an + ar);
        for (int i=0;i<totalRr && offset<packet.Length;i++)
        {
            string rrName = ReadName(packet,ref offset);
            if (offset + 10 > packet.Length) break;
            ushort rrType = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..(offset+2)]);
            ushort rdLen = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset+8)..(offset+10)]);
            offset += 10;
            if (offset + rdLen > packet.Length) break;
            var rdata = packet.Slice(offset,rdLen);
            offset += rdLen;

            if (rrType is 1 or 28 && rrName.EndsWith(".local",StringComparison.OrdinalIgnoreCase))
            {
                var clean = Client.CleanName(rrName[..^6]);
                if (clean != "") host = clean;
            }
            else if (rrType == 12) // PTR
            {
                int ptrPos = offset - rdLen;
                string target = ReadName(packet,ref ptrPos);
                if (target.Contains(".local",StringComparison.OrdinalIgnoreCase) && host == "")
                {
                    int dot = target.IndexOf('.');
                    if (dot > 0) host = Client.CleanName(target[..dot]);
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
                    if (kv.StartsWith("md=",StringComparison.OrdinalIgnoreCase)) model = kv[3..].Trim();
                    else if (kv.StartsWith("am=",StringComparison.OrdinalIgnoreCase) && model == "") model = kv[3..].Trim();
                    else if (kv.StartsWith("ty=",StringComparison.OrdinalIgnoreCase)) type = kv[3..].Trim();
                    else if (kv.StartsWith("fn=",StringComparison.OrdinalIgnoreCase) && host == "") host = Client.CleanName(kv[3..]);
                }
            }
        }
        if (host == "" && model == "" && type == "") return null;
        return new(sourceIp.ToString(),host,model,type,"mDNS");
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

    public static LanHint? ParseSsdpPacket(string payload,IPAddress sourceIp)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        string server = "", usn = "";
        foreach (var raw in payload.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("SERVER:",StringComparison.OrdinalIgnoreCase)) server = line[7..].Trim();
            else if (line.StartsWith("USN:",StringComparison.OrdinalIgnoreCase)) usn = line[4..].Trim();
        }
        if (server == "" && usn == "") return null;
        string type = server.Contains("TV",StringComparison.OrdinalIgnoreCase) ? "TV" :
            server.Contains("Printer",StringComparison.OrdinalIgnoreCase) ? "Printer" :
            server.Contains("Media",StringComparison.OrdinalIgnoreCase) ? "Streaming device" : "";
        return new(sourceIp.ToString(),"",server,type,"SSDP");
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
        // Standard NBSTAT request for wildcard name "*"
        byte[] query =
        [
            0x4E,0x4C,0x00,0x00,0x00,0x01,0x00,0x00,0x00,0x00,0x00,0x00,
            0x20,0x43,0x4B,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,
            0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,0x41,
            0x41,0x00,0x00,0x21,0x00,0x01
        ];
        using var udp = new UdpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(1400);
        await udp.SendAsync(query,new IPEndPoint(ip,137),cts.Token).ConfigureAwait(false);
        var resp = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
        return ParseNetBiosResponse(resp.Buffer);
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
                    hints[hint.Ip] = hint;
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
