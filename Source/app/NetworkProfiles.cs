using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Networking.Connectivity;

namespace NetworkLedger;

sealed record NetworkProfileInfo(Guid Id,string Name,int Category,bool Metered,Guid Adapter=default);

// Match the event's local address to its Windows network profile, even with
// Wi-Fi and Ethernet up together. Never use a DHCP address as a persistent ID.
sealed class NetworkProfiles : IDisposable
{
    [ModuleInitializer]
    internal static void RegisterAdapterResolver()=>LocalNetwork.ReadAdapterInfo=ReadAdapterInfo;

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

    internal static Dictionary<Guid,(string Name,bool IsWifi)> ReadAdapterInfo()
    {
        var result=new Dictionary<Guid,(string Name,bool IsWifi)>();
        if(!OperatingSystem.IsWindows()) return result;
        try
        {
            foreach(var profile in NetworkInformation.GetConnectionProfiles())
            {
                if(profile.GetNetworkConnectivityLevel()==NetworkConnectivityLevel.None) continue;
                Guid? adapterGuid=profile.NetworkAdapter?.NetworkAdapterId;
                if(adapterGuid is not { } adapterId || adapterId==Guid.Empty) continue;
                if(profile.IsWlanConnectionProfile)
                {
                    string ssid="";
                    try { ssid=profile.WlanConnectionProfileDetails?.GetConnectedSsid()?.Trim()??""; } catch(Exception) { }
                    if(WifiSwitchTracker.IsTransientName(ssid))
                        try { ssid=profile.ProfileName?.Trim()??""; } catch(Exception) { }
                    if(!WifiSwitchTracker.IsTransientName(ssid)) result[adapterId]=(ssid,true);
                }
                else
                {
                    string name="";
                    try { name=profile.ProfileName?.Trim()??""; } catch(Exception) { }
                    if(!WifiSwitchTracker.IsTransientName(name)) result.TryAdd(adapterId,(name,false));
                }
            }
        }
        catch(Exception) { }
        try
        {
            var wirelessGuids=new HashSet<Guid>();
            foreach(var nic in NetworkInterface.GetAllNetworkInterfaces())
                if(nic.OperationalStatus==OperationalStatus.Up && nic.NetworkInterfaceType==NetworkInterfaceType.Wireless80211 &&
                    Guid.TryParse(nic.Id,out var nicGuid))
                    wirelessGuids.Add(nicGuid);
            dynamic manager=Activator.CreateInstance(Type.GetTypeFromCLSID(new("DCB00C01-570F-4A9B-8D69-199FDBA5723B"),true)!)!;
            foreach(INetworkConnection connection in manager.GetNetworkConnections())
            {
                if(!connection.IsConnected()) continue;
                Guid adapterId=connection.GetAdapterId();
                if(adapterId==Guid.Empty || result.ContainsKey(adapterId)) continue;
                string name="";
                try { name=connection.GetNetwork().GetName()?.Trim()??""; } catch(Exception) { }
                if(!WifiSwitchTracker.IsTransientName(name))
                    result[adapterId]=(name,wirelessGuids.Contains(adapterId));
            }
        }
        catch(Exception) { }
        return result;
    }

    internal static List<WifiConnection> ReadWifiConnections()
    {
        var list=new List<WifiConnection>();
        if(!OperatingSystem.IsWindows()) return list;
        var adapterInfo=ReadAdapterInfo();
        var wirelessNics=new Dictionary<Guid,string>();
        try
        {
            foreach(var nic in NetworkInterface.GetAllNetworkInterfaces())
                if(nic.OperationalStatus==OperationalStatus.Up && nic.NetworkInterfaceType==NetworkInterfaceType.Wireless80211 &&
                    Guid.TryParse(nic.Id,out var nicGuid))
                    wirelessNics[nicGuid]=nic.Name;
        }
        catch(Exception) { }
        foreach(var (adapterId,(name,isWifi)) in adapterInfo)
        {
            if(!isWifi) continue;
            if(wirelessNics.Count>0 && !wirelessNics.ContainsKey(adapterId)) continue;
            list.Add(new(adapterId,wirelessNics.GetValueOrDefault(adapterId,"Wi-Fi"),name));
        }
        return list;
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

    internal static List<NetworkProfileInfo> ReadDetailed(bool perAdapter=false)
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
            if(!perAdapter && !seen.Add(id)) continue;
            string name="";
            int category=-1;
            bool metered=false;
            try { name=net.GetName() ?? ""; } catch(Exception) { }
            try { category=net.GetCategory(); } catch(Exception) { }
            try
            {
                if(connection is INetworkConnectionCost costInfo && costInfo.GetCost(out uint cost)==0)
                    metered=(cost & (0x2u | 0x4u | 0x8u | 0x20u | 0x40u))!=0;
            }
            catch(Exception) { }
            list.Add(new(id,string.IsNullOrWhiteSpace(name)?id.ToString("N")[..8]:name,category,metered,connection.GetAdapterId()));
        }
        return list;
    }

    Dictionary<IPAddress,Guid> profiles=new();
    List<NetworkProfileInfo> detailed=[];
    long refresh;
    public string? Error {get;private set;}
    public event Action? NetworkChanged;
    public NetworkProfiles()
    {
        NetworkChange.NetworkAddressChanged+=Invalidate;
        if(OperatingSystem.IsWindows())
            try { NetworkInformation.NetworkStatusChanged+=OnNetworkStatusChanged; } catch(Exception) { }
    }
    void Invalidate(object? sender,EventArgs e){Interlocked.Exchange(ref refresh,0);NetworkChanged?.Invoke();}
    void OnNetworkStatusChanged(object sender){Interlocked.Exchange(ref refresh,0);NetworkChanged?.Invoke();}
    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged-=Invalidate;
        if(OperatingSystem.IsWindows())
            try { NetworkInformation.NetworkStatusChanged-=OnNetworkStatusChanged; } catch(Exception) { }
    }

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
