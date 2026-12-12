using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetworkLedger;

readonly record struct AppPort(bool Tcp, bool IPv6, ushort Port);

static class PortOwners
{
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedTcpTable(IntPtr table,ref int size,bool order,int family,int tableClass,int reserved);
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedUdpTable(IntPtr table,ref int size,bool order,int family,int tableClass,int reserved);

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
