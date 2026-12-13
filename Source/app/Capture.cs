using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace NetworkLedger;
sealed class Capture : IDisposable
{
    readonly Ledger ledger;
    public FlowFeed Flows {get;}=new();
    public ConnectionFeed Connections {get;}=new();
    readonly Dictionary<int,(string Path,long Created)> paths = new();
    readonly TraceEventSession session;
    readonly Task reader;
    volatile Dictionary<IPAddress,string> adapters = new();
    volatile string? error;
    public string? Error { get=>error; private set=>error=value; }
    public long Events => Interlocked.Read(ref events);
    public long Lost => Interlocked.Read(ref lost);
    long events, lost;
    bool stopping;

    public Capture(Ledger ledger)
    {
        this.ledger = ledger;
        RefreshAdapters();
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        // A named modern Windows system logger avoids stopping another tool's kernel session.
        session = new TraceEventSession("NetworkLedger-"+Guid.NewGuid().ToString("N"));
        session.StopOnDispose = true;
        try
        {
            session.BufferSizeMB = 64;
            // Source starts a real-time session. The kernel flags must be set before that.
            session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP|KernelTraceEventParser.Keywords.Process);
            var source = session.Source;
            var kernel = source.Kernel;
            kernel.ProcessStart += e => paths.Remove(e.ProcessID);
            kernel.ProcessStop += e => paths.Remove(e.ProcessID);
            kernel.TcpIpConnect += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,0,e.daddr,e.dport,e.saddr,e.sport,true,true);
            kernel.TcpIpAccept += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,0,e.saddr,e.sport,e.daddr,e.dport,false,true);
            kernel.TcpIpSend += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,e.size,e.daddr,e.dport,e.saddr,e.sport,true,true);
            kernel.TcpIpRecv += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,e.size,e.saddr,e.sport,e.daddr,e.dport,false,true);
            kernel.TcpIpConnectIPV6 += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,0,e.daddr,e.dport,e.saddr,e.sport,true,true);
            kernel.TcpIpAcceptIPV6 += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,0,e.saddr,e.sport,e.daddr,e.dport,false,true);
            kernel.TcpIpSendIPV6 += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,e.size,e.daddr,e.dport,e.saddr,e.sport,true,true);
            kernel.TcpIpRecvIPV6 += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,e.size,e.saddr,e.sport,e.daddr,e.dport,false,true);
            kernel.UdpIpSend += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,e.size,e.daddr,e.dport,e.saddr,e.sport,true,false);
            kernel.UdpIpRecv += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,e.size,e.saddr,e.sport,e.daddr,e.dport,false,false);
            kernel.UdpIpSendIPV6 += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,e.size,e.daddr,e.dport,e.saddr,e.sport,true,false);
            kernel.UdpIpRecvIPV6 += e => Record(e.ProcessID,e.ProcessName,e.TimeStamp,e.size,e.saddr,e.sport,e.daddr,e.dport,false,false);
            reader = Task.Run(() =>
            {
                try { source.Process(); if(!Volatile.Read(ref stopping)) Error="The Windows event stream ended. Restart Network Ledger to resume."; }
                catch (Exception ex) { if(!Volatile.Read(ref stopping)) Error=ex.Message; }
                finally { Interlocked.Exchange(ref lost,source.EventsLost); }
            });
        }
        catch { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; session.Dispose(); throw; }
    }

    void OnNetworkAddressChanged(object? sender, EventArgs e) => RefreshAdapters();

    void RefreshAdapters()
    {
        try
        {
            var map = new Dictionary<IPAddress,string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        var addr = ua.Address.IsIPv4MappedToIPv6 ? ua.Address.MapToIPv4() : ua.Address;
                        map.TryAdd(addr,nic.Name);
                    }
                }
                catch (NetworkInformationException) { }
            }
            adapters = map;
        }
        catch (Exception) { }
    }

    (string Path,long Created) App(int pid,string name,DateTime stamp)
    {
        if (!paths.TryGetValue(pid,out var path))
        {
            if(paths.Count>32768) paths.Clear();
            path=Resolve(pid,name,stamp);
            paths[pid]=path;
        }
        if(path.Created!=0 && path.Created>stamp.ToUniversalTime().ToFileTimeUtc()) return ("[Unattributed]",0);
        return path;
    }

    void Record(int pid,string name,DateTime stamp,int size,IPAddress remote,int port,IPAddress localIp,int localPort,bool outbound,bool tcp)
    {
        var (path,created)=App(pid,name,stamp);
        Flows.Add(new(path,pid,remote,port,localPort,tcp,created),outbound,size);
        if(!tcp || size==0) Connections.Observe(path,remote,!outbound,tcp?null:port,localIp);
        if(size<=0) return;
        bool local=Usage.IsLocal(remote);
        if(tcp && !local && outbound) Connections.Sent(path,localIp);
        var localTime = stamp.ToLocalTime();
        var normLocal = localIp.IsIPv4MappedToIPv6 ? localIp.MapToIPv4() : localIp;
        var adapter = adapters.GetValueOrDefault(normLocal);
        ledger.Add(DateOnly.FromDateTime(localTime),path,size,outbound,local,localTime.Hour,adapter);
        Interlocked.Increment(ref events);
    }

    static (string,long) Resolve(int id,string fallback,DateTime stamp)
    {
        if (id<=0) return ("[Unattributed]",0);
        if (id==4) return ("[Windows System]",0);
        try
        {
            using var process=new ProcessInstance(id);
            long created=process.Created;
            if(created<=stamp.ToUniversalTime().ToFileTimeUtc() && process.Image is string path && Usage.LooksLikeExe(path))
                return (path,created);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        return (string.IsNullOrWhiteSpace(fallback) || fallback=="Unknown" ? "[Unattributed]" : $"[Path unavailable] {Usage.FileName(fallback)}",0);
    }

    public void Dispose()
    {
        Volatile.Write(ref stopping,true);
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        session.Dispose();
        try { reader.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
    }
}
