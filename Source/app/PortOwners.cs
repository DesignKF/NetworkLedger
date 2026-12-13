using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace NetworkLedger;

readonly record struct AppPort(bool Tcp, bool IPv6, ushort Port);
sealed record ListeningPort(bool Tcp, bool IPv6, string LocalAddress, int LocalPort, string State, int Pid, string Path, string Name)
{
    public string Protocol => (Tcp ? "TCP" : "UDP") + (IPv6 ? "6" : "");
    public string Endpoint => LocalAddress.Contains(':') ? $"[{LocalAddress}]:{LocalPort}" : $"{LocalAddress}:{LocalPort}";
}

static class PortOwners
{
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedTcpTable(IntPtr table,ref int size,bool order,int family,int tableClass,int reserved);
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedUdpTable(IntPtr table,ref int size,bool order,int family,int tableClass,int reserved);
    [DllImport("iphlpapi.dll")]
    static extern int SetTcpEntry(ref MibTcpRow row);

    [StructLayout(LayoutKind.Sequential)]
    struct MibTcpRow
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
    }

    // OWNER_PID rows in tcpmib.h / udpmib.h are DWORD aligned. Local ports are in network byte order.
    static void Read(Dictionary<AppPort,HashSet<int>> owners,bool tcp,bool v6)
    {
        var (stride,portOffset,pidOffset)=(tcp,v6) switch
        {
            (true,false)=>(24,8,20), (true,true)=>(56,20,52),
            (false,false)=>(12,4,8), _=>(28,20,24)
        };
        int size=16384;
        for(int attempt=0;attempt<5;attempt++)
        {
            int capacity=size;
            var buffer=Marshal.AllocHGlobal(capacity);
            try
            {
                int error=tcp?GetExtendedTcpTable(buffer,ref size,false,v6?23:2,5,0)
                    :GetExtendedUdpTable(buffer,ref size,false,v6?23:2,1,0);
                if(error==122) continue;
                if(error!=0) throw new Win32Exception(error);
                int count=Marshal.ReadInt32(buffer);
                if(count<0 || count>(capacity-4)/stride) throw new InvalidDataException("Unexpected Windows port table size.");
                for(int i=0;i<count;i++)
                {
                    nint row=buffer+4+i*stride;
                    if(tcp && Marshal.ReadInt32(row,v6?48:0) is 1 or 11 or 12) continue; // closed, time-wait, deleted
                    ushort port=BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(row,portOffset));
                    if(port==0) continue;
                    var key=new AppPort(tcp,v6,port);
                    if(!owners.TryGetValue(key,out var pids)) owners[key]=pids=new();
                    pids.Add(Marshal.ReadInt32(row,pidOffset));
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new IOException("Windows connection tables changed during lookup.");
    }

    public static Dictionary<AppPort,HashSet<int>> Snapshot()
    {
        var result=new Dictionary<AppPort,HashSet<int>>();
        foreach(bool tcp in new[]{true,false})
            foreach(bool v6 in new[]{true,false}) Read(result,tcp,v6);
        return result;
    }

    public static List<ListeningPort> Listening()
    {
        var list = new List<ListeningPort>();
        var pidCache = new Dictionary<int,string>();
        string ResolvePid(int pid)
        {
            if (pid <= 0) return "[Unattributed]";
            if (pid == 4) return "[Windows System]";
            if (pidCache.TryGetValue(pid,out var cached)) return cached;
            string resolved = "[Path unavailable]";
#if WINDOWS
            try
            {
                using var proc = new ProcessInstance(pid);
                if (Usage.LooksLikeExe(proc.Image)) resolved = proc.Image;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException) { }
#endif
            return pidCache[pid] = resolved;
        }

        void ReadTable(bool tcp,bool v6)
        {
            var (stride,addrOffset,portOffset,pidOffset) = (tcp,v6) switch
            {
                (true,false) => (24,4,8,20),
                (true,true) => (56,0,20,52),
                (false,false) => (12,0,4,8),
                _ => (28,0,20,24)
            };
            int size = 16384;
            for (int attempt=0;attempt<5;attempt++)
            {
                int capacity = size;
                var buffer = Marshal.AllocHGlobal(capacity);
                try
                {
                    int error = tcp ? GetExtendedTcpTable(buffer,ref size,false,v6?23:2,5,0)
                        : GetExtendedUdpTable(buffer,ref size,false,v6?23:2,1,0);
                    if (error == 122) continue;
                    if (error != 0) throw new Win32Exception(error);
                    int count = Marshal.ReadInt32(buffer);
                    if (count < 0 || count > (capacity-4)/stride) throw new InvalidDataException("Unexpected Windows port table size.");
                    byte[] addrBytes = new byte[v6 ? 16 : 4];
                    for (int i=0;i<count;i++)
                    {
                        nint row = buffer + 4 + i * stride;
                        if (tcp)
                        {
                            int state = Marshal.ReadInt32(row,v6?48:0);
                            if (state != 2) continue; // MIB_TCP_STATE_LISTEN
                        }
                        ushort port = BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(row,portOffset));
                        if (port == 0) continue;
                        Marshal.Copy(row + addrOffset,addrBytes,0,addrBytes.Length);
                        string addr = new IPAddress(addrBytes).ToString();
                        int pid = Marshal.ReadInt32(row,pidOffset);
                        string path = ResolvePid(pid);
                        string name = Usage.LooksLikeExe(path) ? Usage.FileName(path) : path;
                        list.Add(new(tcp,v6,addr,port,tcp?"Listen":"Bound",pid,path,name));
                    }
                    return;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }

        foreach (bool tcp in new[]{true,false})
            foreach (bool v6 in new[]{true,false})
                ReadTable(tcp,v6);

        return list.OrderBy(p=>p.LocalPort).ThenBy(p=>p.Protocol,StringComparer.Ordinal).ThenBy(p=>p.Name,StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static void CloseTcpConnection(int localPort,string remoteIp,int remotePort)
    {
        if (!IPAddress.TryParse(remoteIp,out var remote))
            throw new ArgumentException("Invalid IP address.");
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (remote.AddressFamily != AddressFamily.InterNetwork)
            throw new NotSupportedException("Closing TCP sockets is only supported for IPv4 connections.");
        if (localPort is <= 0 or > 65535 || remotePort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(localPort),"Port must be between 1 and 65535.");

        uint targetAddr = BitConverter.ToUInt32(remote.GetAddressBytes(),0);
        int size = 16384;
        for (int attempt=0;attempt<5;attempt++)
        {
            int capacity = size;
            var buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                int error = GetExtendedTcpTable(buffer,ref size,false,2,5,0);
                if (error == 122) continue;
                if (error != 0) throw new Win32Exception(error);
                int count = Marshal.ReadInt32(buffer);
                if (count < 0 || count > (capacity-4)/24) throw new InvalidDataException("Unexpected Windows port table size.");
                for (int i=0;i<count;i++)
                {
                    nint rowPtr = buffer + 4 + i * 24;
                    int state = Marshal.ReadInt32(rowPtr,0);
                    if (state is 1 or 11 or 12) continue;
                    ushort lPort = BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(rowPtr,8));
                    uint rAddr = (uint)Marshal.ReadInt32(rowPtr,12);
                    ushort rPort = BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(rowPtr,16));
                    if (lPort != localPort || rAddr != targetAddr || rPort != remotePort) continue;
                    var killRow = new MibTcpRow
                    {
                        State = 12, // MIB_TCP_STATE_DELETE_TCB
                        LocalAddr = (uint)Marshal.ReadInt32(rowPtr,4),
                        LocalPort = (uint)Marshal.ReadInt32(rowPtr,8),
                        RemoteAddr = rAddr,
                        RemotePort = (uint)Marshal.ReadInt32(rowPtr,16)
                    };
                    int err = SetTcpEntry(ref killRow);
                    if (err != 0) throw new Win32Exception(err);
                    return;
                }
                throw new InvalidOperationException("This TCP connection is no longer active.");
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new IOException("Windows connection tables changed during lookup.");
    }

    public static Dictionary<int,string> MatchingProcesses(IEnumerable<string> paths)
    {
        var result=new Dictionary<int,string>();
        foreach(var path in paths)
        {
            var name=Path.GetFileNameWithoutExtension(path);
            foreach(var p in Process.GetProcessesByName(name))
            {
                using(p)
                {
                    try
                    {
                        if(string.Equals(p.MainModule?.FileName,path,StringComparison.OrdinalIgnoreCase)) result[p.Id]=path;
                    }
                    catch(Exception e) when(e is InvalidOperationException or ArgumentException or Win32Exception or NotSupportedException) {}
                }
            }
        }
        return result;
    }

    public static IEnumerable<AppPort> Unique(Dictionary<AppPort,HashSet<int>> owners,Dictionary<int,string> paths,string path)
    {
        foreach(var (port,pids) in owners)
            if(pids.Count>0 && pids.All(pid=>paths.TryGetValue(pid,out var key) && string.Equals(key,path,StringComparison.OrdinalIgnoreCase)))
                yield return port;
    }

    public static string Filter(IEnumerable<AppPort> ports,bool upload)
    {
        var clauses=ports.GroupBy(p=>(p.Tcp,p.IPv6)).OrderBy(g=>g.Key).Select(g=>
        {
            string protocol=g.Key.Tcp?"tcp":"udp";
            string version=g.Key.IPv6?"ipv6":"ip";
            var numbers=g.Select(p=>p.Port).Order().Select(port=>"localPort == "+port);
            return $"({version} and {protocol} and {protocol}.PayloadLength > 0 and ({string.Join(" or ",numbers)}))";
        });
        return (upload?"outbound":"inbound")+" and !loopback and ("+string.Join(" or ",clauses)+")";
    }
}
