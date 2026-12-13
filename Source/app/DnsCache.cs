using System.Net;
using System.Net.Sockets;

namespace NetworkLedger;

sealed class DnsCache
{
    const int MaxIps = 4096;
    const int MaxHostsPerIp = 32;
    readonly object gate = new();
    readonly Dictionary<string,(List<string> Hosts,long Tick)> entries = new(StringComparer.OrdinalIgnoreCase);
    long version;
    public long Version => Interlocked.Read(ref version);

    public static List<IPAddress> ParseQueryResults(string? raw)
    {
        var results = new List<IPAddress>();
        if (string.IsNullOrWhiteSpace(raw)) return results;
        foreach (var token in raw.Split([';',',',' ','\t','\r','\n'],StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = token.Trim().Trim('[',']');
            if (trimmed.Length < 3 || !IPAddress.TryParse(trimmed,out var ip)) continue;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) continue;
            if (!results.Contains(ip)) results.Add(ip);
        }
        return results;
    }

    public void Record(string? host,IEnumerable<IPAddress> ips)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        var clean = host.Trim().TrimEnd('.');
        if (clean.Length is < 1 or > 253) return;
        long now = Environment.TickCount64;
        lock (gate)
        {
            foreach (var raw in ips)
            {
                var ip = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
                if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) continue;
                var key = ip.ToString();
                if (!entries.TryGetValue(key,out var slot))
                {
                    if (entries.Count >= MaxIps) TrimOldest();
                    slot = (new List<string>(),now);
                    entries[key] = slot;
                }
                else entries[key] = (slot.Hosts,now);
                if (!slot.Hosts.Contains(clean,StringComparer.OrdinalIgnoreCase))
                {
                    if (slot.Hosts.Count >= MaxHostsPerIp) slot.Hosts.RemoveAt(0);
                    slot.Hosts.Add(clean);
                    Interlocked.Increment(ref version);
                }
            }
        }
    }

    public void MergeSnapshot(Dictionary<string,List<string>> snapshot)
    {
        if (snapshot.Count == 0) return;
        long now = Environment.TickCount64;
        lock (gate)
        {
            foreach (var (ipText,hosts) in snapshot)
            {
                if (!IPAddress.TryParse(ipText,out var parsed)) continue;
                var ip = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
                var key = ip.ToString();
                if (!entries.TryGetValue(key,out var slot))
                {
                    if (entries.Count >= MaxIps) TrimOldest();
                    slot = (new List<string>(),now);
                    entries[key] = slot;
                }
                else entries[key] = (slot.Hosts,now);
                foreach (var h in hosts)
                {
                    var clean = h.Trim().TrimEnd('.');
                    if (clean.Length is >= 1 and <= 253 && !slot.Hosts.Contains(clean,StringComparer.OrdinalIgnoreCase))
                    {
                        if (slot.Hosts.Count >= MaxHostsPerIp) slot.Hosts.RemoveAt(0);
                        slot.Hosts.Add(clean);
                        Interlocked.Increment(ref version);
                    }
                }
            }
        }
    }

    public Dictionary<string,List<string>> Snapshot()
    {
        lock (gate)
        {
            var copy = new Dictionary<string,List<string>>(entries.Count,StringComparer.OrdinalIgnoreCase);
            foreach (var (ip,slot) in entries) copy[ip] = new List<string>(slot.Hosts);
            return copy;
        }
    }

    public List<string> HostsFor(string ip)
    {
        lock (gate)
            return entries.TryGetValue(ip,out var slot) ? new List<string>(slot.Hosts) : [];
    }

    void TrimOldest()
    {
        var remove = entries.OrderBy(p=>p.Value.Tick).Take(MaxIps / 8).Select(p=>p.Key).ToArray();
        foreach (var k in remove) entries.Remove(k);
    }
}
