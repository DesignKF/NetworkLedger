using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace NetworkLedger;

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

    Dictionary<IPAddress,Guid> profiles=new();
    long refresh;
    public string? Error {get;private set;}
    public NetworkProfiles()=>NetworkChange.NetworkAddressChanged+=Invalidate;
    void Invalidate(object? sender,EventArgs e)=>Interlocked.Exchange(ref refresh,0);
    public void Dispose()=>NetworkChange.NetworkAddressChanged-=Invalidate;

    public Guid Resolve(IPAddress address)
    {
        long now=Environment.TickCount64;
        if(now>=Interlocked.Read(ref refresh))
        {
            Interlocked.Exchange(ref refresh,now+15000);
            try { profiles=Read();Error=null; }
            catch(Exception ex)
            {
                profiles.Clear();
                Error="Cannot identify the network for connection alerts. "+ex.Message;
            }
        }
        return profiles.GetValueOrDefault(address.IsIPv4MappedToIPv6?address.MapToIPv4():address);
    }
}
