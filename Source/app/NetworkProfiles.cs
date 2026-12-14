using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace NetworkLedger;

sealed record NetworkProfileInfo(Guid Id,string Name,int Category,bool Metered);

// Match the event's local address to its Windows network profile, even with
// Wi-Fi and Ethernet up together. Never use a DHCP address as a persistent ID.
sealed class NetworkProfiles : IDisposable
{
    [ComImport,Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"),InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetworkConnection
    {
        INetwork GetNetwork();
        [return:MarshalAs(UnmanagedType.VariantBool)] bool IsConnectedToInternet();
        [return:MarshalAs(UnmanagedType.VariantBool)] bool IsConnected();
        int GetConnectivity();
        Guid GetConnectionId();
        Guid GetAdapterId();
    }
    [ComImport,Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"),InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetwork
    {
        [return:MarshalAs(UnmanagedType.BStr)] string GetName();
        void SetName([MarshalAs(UnmanagedType.BStr)] string name);
        [return:MarshalAs(UnmanagedType.BStr)] string GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);
        Guid GetNetworkId();
        int GetDomainType();
        [return:MarshalAs(UnmanagedType.Interface)] object GetNetworkConnections();
        void GetTimeCreatedAndConnected(out uint lowCreated,out uint highCreated,out uint lowConnected,out uint highConnected);
        [return:MarshalAs(UnmanagedType.VariantBool)] bool IsConnectedToInternet();
        [return:MarshalAs(UnmanagedType.VariantBool)] bool IsConnected();
        int GetConnectivity();
        int GetCategory();
    }
    [ComImport,Guid("DCB0000A-570F-4A9B-8D69-199FDBA5723B"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface INetworkConnectionCost
    {
        [PreserveSig]
        int GetCost(out uint cost);
    }

    internal static Dictionary<IPAddress,Guid> Read()
    {
        dynamic manager=Activator.CreateInstance(Type.GetTypeFromCLSID(new("DCB00C01-570F-4A9B-8D69-199FDBA5723B"),true)!)!;
        var ids=new Dictionary<Guid,Guid>();
        foreach(INetworkConnection connection in manager.GetNetworkConnections())
            if(connection.IsConnected()) ids[connection.GetAdapterId()]=connection.GetNetwork().GetNetworkId();
        var result=new Dictionary<IPAddress,Guid>();
        foreach(var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if(adapter.OperationalStatus!=OperationalStatus.Up ||
                adapter.NetworkInterfaceType is not (NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet) ||
                !Guid.TryParse(adapter.Id,out var id) || !ids.TryGetValue(id,out var profile)) continue;
            foreach(var entry in adapter.GetIPProperties().UnicastAddresses)
                if(!result.TryAdd(entry.Address,profile) && result[entry.Address]!=profile) result[entry.Address]=Guid.Empty;
        }
        return result;
    }

    internal static List<NetworkProfileInfo> ReadDetailed()
    {
        var list=new List<NetworkProfileInfo>();
        if(!OperatingSystem.IsWindows()) return list;
        dynamic manager=Activator.CreateInstance(Type.GetTypeFromCLSID(new("DCB00C01-570F-4A9B-8D69-199FDBA5723B"),true)!)!;
        var seen=new HashSet<Guid>();
        foreach(INetworkConnection connection in manager.GetNetworkConnections())
        {
            if(!connection.IsConnected()) continue;
            var net=connection.GetNetwork();
            Guid id=net.GetNetworkId();
            if(!seen.Add(id)) continue;
            string name="";
            int category=0;
            bool metered=false;
            try { name=net.GetName() ?? ""; } catch(Exception) { }
            try { category=net.GetCategory(); } catch(Exception) { }
            try
            {
                if(connection is INetworkConnectionCost costInfo && costInfo.GetCost(out uint cost)==0)
                    metered=(cost & (0x2u | 0x4u | 0x8u | 0x20u | 0x40u))!=0;
            }
            catch(Exception) { }
            list.Add(new(id,string.IsNullOrWhiteSpace(name)?id.ToString("N")[..8]:name,category,metered));
        }
        return list;
    }

    Dictionary<IPAddress,Guid> profiles=new();
    List<NetworkProfileInfo> detailed=[];
    long refresh;
    public string? Error {get;private set;}
    public NetworkProfiles()=>NetworkChange.NetworkAddressChanged+=Invalidate;
    void Invalidate(object? sender,EventArgs e)=>Interlocked.Exchange(ref refresh,0);
    public void Dispose()=>NetworkChange.NetworkAddressChanged-=Invalidate;

    void EnsureFresh()
    {
        long now=Environment.TickCount64;
        if(now<Interlocked.Read(ref refresh)) return;
        Interlocked.Exchange(ref refresh,now+15000);
        try { profiles=Read(); detailed=ReadDetailed(); Error=null; }
        catch(Exception ex)
        {
            profiles.Clear();
            detailed=[];
            Error="Cannot identify the network for connection alerts. "+ex.Message;
        }
    }

    public Guid Resolve(IPAddress address)
    {
        EnsureFresh();
        return profiles.GetValueOrDefault(address.IsIPv4MappedToIPv6?address.MapToIPv4():address);
    }

    public (HashSet<Guid> Profiles,bool AnyMetered) ActiveNetworkState()
    {
        EnsureFresh();
        return (detailed.Select(p=>p.Id).ToHashSet(),detailed.Any(p=>p.Metered));
    }

    public bool AnyPublic()
    {
        EnsureFresh();
        return detailed.Any(p=>p.Category==0);
    }

    public string? PrimaryNetworkName()
    {
        EnsureFresh();
        return detailed.FirstOrDefault()?.Name;
    }
}
