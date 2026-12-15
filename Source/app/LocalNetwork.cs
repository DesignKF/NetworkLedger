using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NetworkLedger;

sealed record Observation(string Mac,string Ip,bool Reachable,string Name="",bool FromRouter=false,
    string Type="",string Manufacturer="",string Model="",string Ipv6="");

sealed record NetworkView(string Adapter,string AdapterId,string Address,int Prefix,string Gateway,
    string GatewayMac,string LocalMac,List<Observation> Neighbors,string WifiName="")
{
    public string DisplayName=>WifiName!=""?WifiName:Adapter;
    public string Label=>$"{DisplayName}   ·   {Gateway}";
    // Never silently transfer trust between two routers with the same default IP.
    public string Key=>GatewayMac==""?"":Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{AdapterId}|{Gateway}|{GatewayMac}")));
    public bool Protect(string mac,string ip)=>mac==LocalMac || mac==GatewayMac || ip==Address || ip==Gateway;
    public bool OnLink(string ip)
    {
        if(!IPAddress.TryParse(ip,out var address) || address.AddressFamily!=AddressFamily.InterNetwork) return false;
        var a=IPAddress.Parse(Address).GetAddressBytes();
        var b=address.GetAddressBytes();
        for(int bit=0;bit<Prefix;bit++)
            if(((a[bit/8]^b[bit/8])&(128>>(bit%8)))!=0) return false;
        return true;
    }
}

static class LocalNetwork
{
    internal static Func<Dictionary<Guid,(string Name,bool IsWifi)>>? ReadAdapterInfo {get;set;}

    [DllImport("iphlpapi.dll")] static extern int GetIpNetTable2(ushort family,out nint table);
    [DllImport("iphlpapi.dll")] static extern void FreeMibTable(nint table);
    [DllImport("iphlpapi.dll")] static extern int SendARP(uint destIp,uint srcIp,byte[] macAddr,ref int phyAddrLen);

    public static string Mac(string? raw)
    {
        string hex=(raw??"").Replace(":","").Replace("-","").Trim().ToUpperInvariant();
        if(hex.Length!=12 || !hex.All(char.IsAsciiHexDigit) || hex=="000000000000" ||
            (Convert.ToByte(hex[..2],16)&1)!=0) return "";
        return string.Join(":",Enumerable.Range(0,6).Select(i=>hex.Substring(i*2,2)));
    }

    // Windows x64 MIB_IPNET_TABLE2 / MIB_IPNET_ROW2. Read the local cache only.
    static Dictionary<int,List<Observation>> ReadNeighbors()
    {
        var byInterface=new Dictionary<int,List<Observation>>();
        if(!Environment.Is64BitProcess) throw new PlatformNotSupportedException("Use the x64 build.");

        void ReadFamily(ushort family)
        {
            int error=GetIpNetTable2(family,out var table);
            if(error!=0) { if(family==2) throw new Win32Exception(error); return; }
            try
            {
                int count=Marshal.ReadInt32(table);
                for(int i=0;i<count;i++)
                {
                    nint row=table+8+i*88;
                    int index=Marshal.ReadInt32(row,28);
                    int state=Marshal.ReadInt32(row,76);
                    if(state is <2 or >6 || Marshal.ReadInt32(row,72)!=6) continue;
                    byte[] macBytes=new byte[6];
                    Marshal.Copy(row+40,macBytes,0,6);
                    string mac=Mac(Convert.ToHexString(macBytes));
                    if(mac=="") continue;
                    if(!byInterface.TryGetValue(index,out var rows)) byInterface[index]=rows=new();
                    if(family==2)
                    {
                        byte[] ipBytes=new byte[4];
                        Marshal.Copy(row+4,ipBytes,0,4);
                        if(ipBytes[0] is 0 or 127 or >=224) continue;
                        rows.Add(new(mac,new IPAddress(ipBytes).ToString(),state==5));
                    }
                    else
                    {
                        byte[] ip6Bytes=new byte[16];
                        Marshal.Copy(row+8,ip6Bytes,0,16);
                        var ip6=new IPAddress(ip6Bytes);
                        if(ip6.IsIPv6Multicast || IPAddress.IsLoopback(ip6) || ip6.Equals(IPAddress.IPv6Any)) continue;
                        int existing=rows.FindIndex(r=>r.Mac==mac);
                        if(existing>=0 && rows[existing].Ipv6=="")
                            rows[existing]=rows[existing] with {Ipv6=ip6.ToString(),Reachable=rows[existing].Reachable || state==5};
                    }
                }
            }
            finally { FreeMibTable(table); }
        }

        ReadFamily(2);
        ReadFamily(23);
        return byInterface;
    }

    public static List<NetworkView> Read()
    {
        var tables=ReadNeighbors();
        Dictionary<Guid,(string Name,bool IsWifi)>? adapterInfo=null;
        try { adapterInfo=ReadAdapterInfo?.Invoke(); } catch(Exception) { }
        var result=new List<NetworkView>();
        foreach(var nic in NetworkInterface.GetAllNetworkInterfaces()
            .Where(n=>n.OperationalStatus==OperationalStatus.Up &&
                n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
            .OrderByDescending(n=>n.NetworkInterfaceType==NetworkInterfaceType.Wireless80211))
        {
            if(!nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
            IPInterfaceProperties config;
            int index;
            try
            {
                config=nic.GetIPProperties();
                index=config.GetIPv4Properties()?.Index??0;
            }
            catch(NetworkInformationException){continue;} // disconnected or IPv4 disabled during refresh
            string wifiName="";
            if(nic.NetworkInterfaceType==NetworkInterfaceType.Wireless80211 &&
                Guid.TryParse(nic.Id,out var nicGuid) && adapterInfo!=null &&
                adapterInfo.TryGetValue(nicGuid,out var info) && !string.IsNullOrWhiteSpace(info.Name))
                wifiName=info.Name;
            var neighbors=tables.GetValueOrDefault(index)??[];
            foreach(var gateway in config.GatewayAddresses.Select(g=>g.Address).Where(g=>g.AddressFamily==AddressFamily.InterNetwork))
            {
                var bytes=gateway.GetAddressBytes();
                if(!(bytes[0]==10 || bytes[0]==192 && bytes[1]==168 || bytes[0]==172 && bytes[1] is >=16 and <=31)) continue;
                string router=gateway.ToString();
                string routerMac=neighbors.FirstOrDefault(n=>n.Ip==router)?.Mac??"";
                foreach(var ip in config.UnicastAddresses.Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork && a.PrefixLength>0))
                {
                    var view=new NetworkView(nic.Name,nic.Id,ip.Address.ToString(),ip.PrefixLength,router,routerMac,
                        Mac(nic.GetPhysicalAddress().ToString()),[],wifiName);
                    if(!view.OnLink(router)) continue;
                    view.Neighbors.AddRange(neighbors.Where(n=>view.OnLink(n.Ip) && !view.Protect(n.Mac,n.Ip)));
                    result.Add(view);
                    break;
                }
            }
        }
        return result;
    }

    public static async Task<List<Observation>> ScanSubnetAsync(NetworkView view,CancellationToken token)
    {
        if(!OperatingSystem.IsWindows()) return [];
        var baseIp=IPAddress.Parse(view.Address).GetAddressBytes();
        uint ipNum=BinaryPrimitivesRead(baseIp);
        int effectivePrefix=Math.Max(24,view.Prefix);
        uint mask=effectivePrefix==32?uint.MaxValue:~((1u<<(32-effectivePrefix))-1u);
        uint net=ipNum & mask;
        uint bcast=net | ~mask;
        var targets=new List<uint>();
        for(uint addr=net+1;addr<bcast && targets.Count<254;addr++) targets.Add(addr);

        var found=new List<Observation>();
        using var gate=new SemaphoreSlim(16);
        var tasks=targets.Select(async target=>
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                byte[] ipBytes=[
                    (byte)((target>>24)&0xFF),(byte)((target>>16)&0xFF),(byte)((target>>8)&0xFF),(byte)(target&0xFF)
                ];
                string ipStr=new IPAddress(ipBytes).ToString();
                if(ipStr==view.Address || ipStr==view.Gateway) return;
                uint dest=BitConverter.ToUInt32(ipBytes,0);
                byte[] macBytes=new byte[6];
                int len=6;
                int rc=await Task.Run(()=>SendARP(dest,0,macBytes,ref len),token).ConfigureAwait(false);
                if(rc==0 && len==6)
                {
                    string mac=Mac(Convert.ToHexString(macBytes));
                    if(mac!="" && !view.Protect(mac,ipStr))
                        lock(found) found.Add(new(mac,ipStr,true));
                }
            }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return found;
    }

    public static async Task<List<Observation>> VerifyNeighborsAsync(NetworkView view,IEnumerable<string> ips,CancellationToken token)
    {
        if(!OperatingSystem.IsWindows()) return [];
        var list=ips.Where(ip=>view.OnLink(ip) && ip!=view.Address && ip!=view.Gateway).Distinct(StringComparer.Ordinal).Take(128).ToArray();
        if(list.Length==0) return [];
        var found=new List<Observation>();
        using var gate=new SemaphoreSlim(16);
        await Task.WhenAll(list.Select(async ipStr=>
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if(!IPAddress.TryParse(ipStr,out var ip) || ip.AddressFamily!=AddressFamily.InterNetwork) return;
                uint dest=BitConverter.ToUInt32(ip.GetAddressBytes(),0);
                byte[] macBytes=new byte[6];
                int len=6;
                int rc=await Task.Run(()=>SendARP(dest,0,macBytes,ref len),token).ConfigureAwait(false);
                if(rc==0 && len==6)
                {
                    string mac=Mac(Convert.ToHexString(macBytes));
                    if(mac!="" && !view.Protect(mac,ipStr))
                        lock(found) found.Add(new(mac,ipStr,true));
                }
            }
            catch(OperationCanceledException) { }
            catch(Exception) { }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        return found;
    }

    static uint BinaryPrimitivesRead(byte[] b)=>((uint)b[0]<<24)|((uint)b[1]<<16)|((uint)b[2]<<8)|b[3];

    public static byte[] BuildWakeOnLanPacket(string mac)
    {
        var clean=Mac(mac);
        if(clean=="") throw new ArgumentException("Invalid MAC address for Wake-on-LAN.");
        byte[] macBytes=Convert.FromHexString(clean.Replace(":",""));
        byte[] packet=new byte[102];
        for(int i=0;i<6;i++) packet[i]=0xFF;
        for(int i=0;i<16;i++) Buffer.BlockCopy(macBytes,0,packet,6+i*6,6);
        return packet;
    }

    public static void SendWakeOnLan(string mac,string? broadcastIp=null)
    {
        var packet=BuildWakeOnLanPacket(mac);
        using var udp=new UdpClient{EnableBroadcast=true};
        var dest=IPAddress.TryParse(broadcastIp,out var b)?b:IPAddress.Broadcast;
        udp.Send(packet,packet.Length,new IPEndPoint(dest,9));
    }

    public static async Task<(bool Success,long RoundtripMs,string Status)> PingAsync(string ip,CancellationToken token)
    {
        using var ping=new Ping();
        var reply=await ping.SendPingAsync(IPAddress.Parse(ip),TimeSpan.FromSeconds(2),null,null,token).ConfigureAwait(false);
        return (reply.Status==IPStatus.Success,reply.RoundtripTime,reply.Status.ToString());
    }
}
