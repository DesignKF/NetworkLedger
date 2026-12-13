using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace NetworkLedger;

sealed class DnsMonitor : IDisposable
{
    static readonly Guid DnsClientProvider = new("1C95126E-7EEA-49A9-A3FE-A378B03DDB4D");
    public DnsCache Cache { get; } = new();
    public bool Available { get; private set; }
    readonly TraceEventSession? session;
    readonly Task? reader;
    volatile bool stopping;

    public DnsMonitor()
    {
        try
        {
            session = new TraceEventSession("NetworkLedger-DNS-"+Guid.NewGuid().ToString("N"));
            session.StopOnDispose = true;
            session.BufferSizeMB = 4;
            session.EnableProvider(DnsClientProvider,TraceEventLevel.Informational,ulong.MaxValue);
            var source = session.Source;
            source.Dynamic.All += data =>
            {
                if (stopping) return;
                int id = (int)data.ID;
                if (id is not (3008 or 3020)) return;
                var host = data.PayloadByName("QueryName") as string;
                var results = data.PayloadByName("QueryResults") as string;
                if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(results)) return;
                var ips = DnsCache.ParseQueryResults(results);
                if (ips.Count > 0) Cache.Record(host,ips);
            };
            Available = true;
            reader = Task.Run(() =>
            {
                try { source.Process(); }
                catch (Exception) { Available = false; }
            });
        }
        catch (Exception)
        {
            Available = false;
            session?.Dispose();
            session = null;
        }
    }

    public void Dispose()
    {
        stopping = true;
        session?.Dispose();
        try { reader?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
    }
}
