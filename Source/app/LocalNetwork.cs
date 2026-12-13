using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NetworkLedger;

sealed record Observation(string Mac,string Ip,bool Reachable,string Name="",bool FromRouter=false,
    string Type="",string Manufacturer="",string Model="");

sealed record NetworkView(string Adapter,string AdapterId,string Address,int Prefix,string Gateway,
    string GatewayMac,string LocalMac,List<Observation> Neighbors)
{
    public string Label=>$"{Adapter}   ·   {Gateway}";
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
    [DllImport("iphlpapi.dll")] static extern int GetIpNetTable2(ushort family,out nint table);
    [DllImport("iphlpapi.dll")] static extern void FreeMibTable(nint table);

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
        int error=GetIpNetTable2(2,out var table);
        if(error!=0) throw new Win32Exception(error);
        try
        {
            int count=Marshal.ReadInt32(table);
            for(int i=0;i<count;i++)
            {
                nint row=table+8+i*88;
                int index=Marshal.ReadInt32(row,28);
                int state=Marshal.ReadInt32(row,76);
                if(state is <2 or >6 || Marshal.ReadInt32(row,72)!=6) continue;
                byte[] macBytes=new byte[6],ipBytes=new byte[4];
                Marshal.Copy(row+40,macBytes,0,6);
                Marshal.Copy(row+4,ipBytes,0,4);
                string mac=Mac(Convert.ToHexString(macBytes));
                if(mac=="" || ipBytes[0] is 0 or 127 or >=224) continue;
                if(!byInterface.TryGetValue(index,out var rows)) byInterface[index]=rows=new();
                rows.Add(new(mac,new IPAddress(ipBytes).ToString(),state==5));
            }
        }
        finally { FreeMibTable(table); }
        return byInterface;
    }

    public static List<NetworkView> Read()
    {
        var tables=ReadNeighbors();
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
                        Mac(nic.GetPhysicalAddress().ToString()),[]);
                    if(!view.OnLink(router)) continue;
                    view.Neighbors.AddRange(neighbors.Where(n=>view.OnLink(n.Ip) && !view.Protect(n.Mac,n.Ip)));
                    result.Add(view);
                    break;
                }
            }
        }
        return result;
    }
}
