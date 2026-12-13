using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NetworkLedger;

sealed record HealthSample(DateTimeOffset Time,int? GatewayMs,int? InternetMs);
sealed record HealthOutage(DateTimeOffset Start,DateTimeOffset? End)
{
    public TimeSpan Duration(DateTimeOffset now)=>(End??now)-Start;
}

sealed class HealthStats
{
    public const int MaxSamples=720;
    public const int MaxOutages=100;
    readonly List<HealthSample> samples=new();
    readonly List<HealthOutage> outages=new();
    bool inOutage;

    public IReadOnlyList<HealthSample> Samples=>samples;
    public IReadOnlyList<HealthOutage> Outages=>outages;
    public int? LatestGatewayMs=>samples.Count==0?null:samples[^1].GatewayMs;
    public int? LatestInternetMs=>samples.Count==0?null:samples[^1].InternetMs;

    public void Add(HealthSample sample)
    {
        if(samples.Count>=MaxSamples) samples.RemoveAt(0);
        samples.Add(sample);
        if(sample.InternetMs==null)
        {
            if(!inOutage)
            {
                if(outages.Count>=MaxOutages) outages.RemoveAt(0);
                outages.Add(new(sample.Time,null));
                inOutage=true;
            }
        }
        else if(inOutage && outages.Count>0)
        {
            outages[^1]=outages[^1] with {End=sample.Time};
            inOutage=false;
        }
    }

    public double? AvgGatewayMs
    {
        get
        {
            var valid=samples.Where(s=>s.GatewayMs.HasValue).Select(s=>s.GatewayMs!.Value).ToArray();
            return valid.Length==0?null:valid.Average();
        }
    }

    public double? AvgInternetMs
    {
        get
        {
            var valid=samples.Where(s=>s.InternetMs.HasValue).Select(s=>s.InternetMs!.Value).ToArray();
            return valid.Length==0?null:valid.Average();
        }
    }

    public double? JitterMs
    {
        get
        {
            var valid=samples.Where(s=>s.InternetMs.HasValue).Select(s=>s.InternetMs!.Value).ToArray();
            if(valid.Length<2) return null;
            double sum=0;
            for(int i=1;i<valid.Length;i++) sum+=Math.Abs(valid[i]-valid[i-1]);
            return sum/(valid.Length-1);
        }
    }

    public double LossPercent=>samples.Count==0?0:100d*samples.Count(s=>s.InternetMs==null)/samples.Count;

    public void Clear()
    {
        samples.Clear();outages.Clear();inOutage=false;
    }

    public string Summary(string target)
    {
        if(samples.Count==0) return "Waiting for first connectivity check…";
        string gw=LatestGatewayMs is { } g?$"{g} ms":"—";
        string net=LatestInternetMs is { } i?$"{i} ms":"Timeout";
        string jit=JitterMs is { } j?$"{j:F0} ms":"—";
        string avg=AvgInternetMs is { } a?$"{a:F0} ms":"—";
        return $"Gateway {gw}  ·  {target} {net} (avg {avg})  ·  Jitter {jit}  ·  Loss {LossPercent:F1}%  ·  Outages {outages.Count}";
    }
}

sealed class HealthRunner : IDisposable
{
    readonly object gate=new();
    CancellationTokenSource? cts;
    Task? loop;
    string target="1.1.1.1";

    public HealthStats Stats {get;}=new();
    public bool Enabled {get;private set;}
    public string Target=>target;
    public event Action? Updated;

    public static bool ValidTarget(string? value)
    {
        var clean=value?.Trim()??"";
        return clean.Length is >=1 and <=253 && clean.All(c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':');
    }

    public void SetEnabled(bool enabled,string? probeTarget=null)
    {
        lock(gate)
        {
            if(ValidTarget(probeTarget)) target=probeTarget!.Trim();
            if(Enabled==enabled) return;
            Enabled=enabled;
            cts?.Cancel();
            cts?.Dispose();
            cts=null;
            loop=null;
            if(!enabled) return;
            cts=new CancellationTokenSource();
            var token=cts.Token;
            loop=Task.Run(()=>RunAsync(token),token);
        }
    }

    public void UpdateTarget(string? probeTarget)
    {
        if(ValidTarget(probeTarget)) target=probeTarget!.Trim();
    }

    async Task RunAsync(CancellationToken token)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
        await ProbeOnceAsync(token).ConfigureAwait(false);
        try
        {
            while(await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                await ProbeOnceAsync(token).ConfigureAwait(false);
        }
        catch(OperationCanceledException){}
    }

    async Task ProbeOnceAsync(CancellationToken token)
    {
        string? gw=ActiveGateway();
        int? gwMs=gw==null?null:await PingOnceAsync(gw,token).ConfigureAwait(false);
        int? netMs=await PingOnceAsync(target,token).ConfigureAwait(false);
        if(token.IsCancellationRequested) return;
        lock(Stats) Stats.Add(new(DateTimeOffset.Now,gwMs,netMs));
        Updated?.Invoke();
    }

    static async Task<int?> PingOnceAsync(string host,CancellationToken token)
    {
        try
        {
            using var ping=new Ping();
            using var reg=token.Register(()=>ping.SendAsyncCancel());
            var reply=await ping.SendPingAsync(host,1500).ConfigureAwait(false);
            return reply.Status==IPStatus.Success?(int)reply.RoundtripTime:null;
        }
        catch(Exception){return null;}
    }

    static string? ActiveGateway()
    {
        try
        {
            foreach(var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if(ni.OperationalStatus!=OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach(var gw in ni.GetIPProperties().GatewayAddresses)
                {
                    if(gw.Address.AddressFamily==AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(gw.Address))
                        return gw.Address.ToString();
                }
            }
        }
        catch(Exception){}
        return null;
    }

    public void Dispose()=>SetEnabled(false);
}
