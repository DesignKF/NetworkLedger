using System.Diagnostics;
using System.Net;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace NetworkLedger;
sealed class Capture : IDisposable
{
    readonly Ledger ledger;
    public FlowFeed Flows {get;}=new();
    public ConnectionFeed Connections {get;}=new();
    readonly Dictionary<int,string> paths = new();
    readonly TraceEventSession session;
    readonly Task reader;
    volatile string? error;
    public string? Error { get=>error; private set=>error=value; }
    public long Events => Interlocked.Read(ref events);
    public long Lost => Interlocked.Read(ref lost);
    long events, lost;
    bool stopping;

    public Capture(Ledger ledger)
    {
        this.ledger = ledger;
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
        catch { session.Dispose(); throw; }
    }

    string App(int pid,string name)
    {
        if (!paths.TryGetValue(pid,out var path))
        {
            if(paths.Count>32768) paths.Clear();
            path = Resolve(pid,name);
            paths[pid]=path;
        }
        return path;
    }

    void Record(int pid,string name,DateTime stamp,int size,IPAddress remote,int port,IPAddress localIp,int localPort,bool outbound,bool tcp)
    {
        var path=App(pid,name);
        Flows.Add(new(path,pid,remote,port,localPort,tcp),outbound,size);
        if(!tcp || size==0) Connections.Observe(path,remote,!outbound,tcp?null:port,localIp);
        if(size<=0) return;
        bool local=Usage.IsLocal(remote);
        if(tcp && !local && outbound) Connections.Sent(path,localIp);
        ledger.Add(DateOnly.FromDateTime(stamp.ToLocalTime()),path,size,outbound,local);
        Interlocked.Increment(ref events);
    }

    static string Resolve(int id,string fallback)
    {
        if (id<=0) return "[Unattributed]";
        if (id==4) return "[Windows System]";
        try
        {
            using var process = Process.GetProcessById(id);
            if(process.MainModule?.FileName is string path && Usage.LooksLikeExe(path)) return path;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        return string.IsNullOrWhiteSpace(fallback) || fallback=="Unknown" ? "[Unattributed]" : $"[Path unavailable] {Path.GetFileName(fallback)}";
    }

    public void Dispose()
    {
        Volatile.Write(ref stopping,true);
        session.Dispose();
        try { reader.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
    }
}
