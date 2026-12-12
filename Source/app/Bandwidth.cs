using System.Text.Json;

namespace NetworkLedger;

sealed partial record Cap(string Path,int Download,int Upload,bool BlockDownload=false,bool BlockUpload=false,
    int StartMinute=0,int EndMinute=0,int QuotaMiB=0,string Address="",int RemotePort=0,int LocalPort=0,string Protocol="Any",int Weight=0)
{
    public bool HasRule=>Download!=0 || Upload!=0 || BlockDownload || BlockUpload || Weight>0;
    public bool Blocks(bool up)=>up?BlockUpload:BlockDownload;
    public int Rate(bool up)=>up?Upload:Download;
    public string Describe(bool up)=>Blocks(up)?"Blocked":Format(Rate(up));
    public bool Valid=>(Machine || (User && Path.Length>6 && Path[UserPrefix.Length..].StartsWith("S-1-")) ||
        Usage.LooksLikeExe(Path) && System.IO.Path.GetFullPath(Path)==Path && !Firewall.IsProtected(Path)) &&
        Download is >=0 and <=1000000 && Upload is >=0 and <=1000000 && ConditionsValid && HasRule;
    public string Name=>Machine?"This PC":User?ProcessUsers.Account(Path[UserPrefix.Length..]):System.IO.Path.GetFileName(Path);
    public static string Format(int value)=>value==0?"Unlimited":$"{value:N0} KiB/s";
}

sealed class Bandwidth : IDisposable
{
    readonly string file;
    readonly Ledger ledger;
    public readonly FilterQuotas Quotas;
    public volatile Dictionary<string,List<string>> Dns=new();
    readonly AutoResetEvent wake=new(false);
    readonly Dictionary<(string Path,bool Upload),RatePipe> running=new();
    readonly Thread worker;
    volatile Cap[] limits=[];
    volatile Dictionary<string,string> status=new(StringComparer.OrdinalIgnoreCase);
    volatile bool stopping;
    public string? LoadError {get;private set;}
    public IReadOnlyList<Cap> Limits=>limits;
    public string State(string path)=>status.GetValueOrDefault(path)??"Checking…";

    public Bandwidth(string history,Ledger? source=null)
    {
        ledger=source??new Ledger(history);
        Quotas=new(history);
        // Older versions ignore schedule and endpoint fields. Keep their rules separate.
        file=Path.GetFullPath(Path.Combine(history,"..","limits-v3.json"));
        try
        {
            string input=File.Exists(file)?file:Path.Combine(Path.GetDirectoryName(file)!,"limits.json");
            if(File.Exists(input))
            {
                var saved=JsonSerializer.Deserialize<Cap[]>(File.ReadAllText(input))??throw new InvalidDataException();
                if(saved.Any(x=>x is null || !x.Valid) || saved.Select(x=>x.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=saved.Length)
                    throw new InvalidDataException("Check "+Path.GetFileName(input)+" for invalid or duplicate entries.");
                limits=saved;
            }
        }
        catch(Exception ex){LoadError=ex.Message;}
        worker=new Thread(Run){Name="Network Ledger port ownership",IsBackground=true};
        worker.Start();
    }

    public void Save(Cap change)
    {
        if(LoadError!=null) throw new IOException("Back up and repair the traffic rules before editing the list.");
        var next=limits.Where(x=>!string.Equals(x.Path,change.Path,StringComparison.OrdinalIgnoreCase)).ToList();
        if(change.HasRule)
        {
            if(!change.Valid || !change.Group && !File.Exists(change.Path)) throw new ArgumentException("Check the target, address, ports and transfer rates.");
            next.Add(change);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file+".tmp",JsonSerializer.Serialize(next,new JsonSerializerOptions{IgnoreReadOnlyProperties=true}));
        File.Move(file+".tmp",file,true);
        limits=next.OrderBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ToArray();
        wake.Set();
    }

    void Remove((string Path,bool Upload) key)
    {
        if(running.Remove(key,out var pipe)) pipe.Dispose();
    }
    void Clear()
    {
        foreach(var key in running.Keys.ToArray()) Remove(key);
    }
    void Run()
    {
        var failed=new Dictionary<string,(Cap Rule,string Message)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while(!stopping)
            {
                var configured=limits;
                var current=configured;
                var next=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var now=DateTime.Now;
                    var today=DateOnly.FromDateTime(now);
                    current=configured.Where(c=>
                    {
                        if(!c.InSchedule(now)){next[c.Path]="Outside scheduled hours";return false;}
                        if(c.QuotaMiB==0) return true;
                        long used=c.MeterFilter?Quotas.Used(c,now):ledger.Days(new DateOnly(today.Year,today.Month,1),today,c.Machine?null:c.Path).Values.Sum(x=>x.ExternalUp+x.ExternalDown);
                        if(used>=c.QuotaMiB*1048576L) return true;
                        next[c.Path]="Waiting for monthly quota · "+Usage.Size(used)+" used";
                        return false;
                    }).ToArray();
                    foreach(var key in failed.Keys.ToArray())
                        if(!current.Any(c=>ReferenceEquals(c,failed[key].Rule))) failed.Remove(key);
                    foreach(var key in running.Keys.ToArray())
                        if(!current.Any(c=>c.Path==key.Path)) Remove(key);
                    if(current.Length>0)
                    {
                        var owners=PortOwners.Snapshot();
                        var processes=PortOwners.MatchingProcesses(current.Where(c=>!c.Group).Select(c=>c.Path));
                        var users=current.Any(c=>c.User)?owners.Values.SelectMany(v=>v).Distinct().ToDictionary(p=>p,p=>ProcessUsers.Sid(p)):null;
                        var machine=current.FirstOrDefault(c=>c.Machine && c.Address=="" && c.Protocol=="Any" && c.RemotePort==0 && c.LocalPort==0);
                        int weights=current.Where(c=>c.Weight>0 && PortOwners.Unique(owners,processes,c.Path).Any()).Sum(c=>c.Weight);
                        foreach(var cap in current)
                        {
                            if(stopping) break;
                            if(failed.TryGetValue(cap.Path,out var failure))
                            {
                                next[cap.Path]=failure.Message;
                                continue;
                            }
                            var ports=cap.User?owners.Where(o=>o.Value.Count>0 && o.Value.All(pid=>users![pid]==cap.Path[Cap.UserPrefix.Length..])).Select(o=>o.Key).ToArray():
                                PortOwners.Unique(owners,processes,cap.Path).ToArray();
                            bool available=cap.Machine || ports.Length!=0;
                            bool waitingDns=false;
                            try
                            {
                                foreach(bool up in new[]{false,true})
                                {
                                    int rate=Cap.Weighted(cap.Rate(up),machine?.Rate(up)??0,cap.Weight,weights);
                                    bool block=cap.Blocks(up);
                                    var key=(cap.Path,up);
                                    if((rate==0 && !block) || !available){Remove(key);continue;}
                                    var basis=cap.Machine?(up?"outbound":"inbound")+" and !loopback and ((tcp and tcp.PayloadLength > 0) or (udp and udp.PayloadLength > 0))":
                                        PortOwners.Filter(ports,up);
                                    string? filter=cap.Filter(basis,Dns);
                                    if(filter==null){waitingDns=true;Remove(key);continue;}
                                    if(running.TryGetValue(key,out var existing))
                                    {
                                        if(existing.Failure!=null) throw new IOException(existing.Failure);
                                        if(existing.Filter==filter && existing.KiB==rate && existing.Block==block) continue;
                                        Remove(key);
                                    }
                                    running[key]=new RatePipe(filter,rate,block,cap.Layer);
                                }
                                next[cap.Path]=!available?"Waiting for a connection with an unshared port":waitingDns?"Waiting for cached DNS address":
                                    cap.Weight>0 && machine==null?"Weight needs an active, unfiltered PC limit":"Active";
                            }
                            catch(Exception ex)
                            {
                                Remove((cap.Path,true));Remove((cap.Path,false));
                                next[cap.Path]="Unavailable · "+ex.Message;
                                failed[cap.Path]=(cap,next[cap.Path]+" · Edit and save to retry.");
                            }
                        }
                    }
                }
                catch(Exception ex)
                {
                    Clear();
                    foreach(var item in current) next[item.Path]="Unavailable · "+ex.Message;
                }
                status=next;
                if(!stopping) wake.WaitOne(configured.Length==0?Timeout.Infinite:current.Any(c=>c.BlockDownload || c.BlockUpload)?200:750);
            }
        }
        finally{Clear();}
    }

    public void Dispose(){stopping=true;wake.Set();worker.Join();wake.Dispose();}
}
