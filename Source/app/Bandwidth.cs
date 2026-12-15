using System.Text.Json;

namespace NetworkLedger;

sealed partial record Cap(string Path,int Download,int Upload,bool BlockDownload=false,bool BlockUpload=false,
    int StartMinute=0,int EndMinute=0,int QuotaMiB=0,string Address="",int RemotePort=0,int LocalPort=0,string Protocol="Any",int Weight=0,
    string Id="",bool Enabled=true,int DaysMask=127,string QuotaPeriod="Month",string NetworkId="")
{
    public RuleTimes Times {get;init;}
    public Cap Stamp(Cap? previous,DateTimeOffset now)
    {
        if(previous==null) return this with {Times=RuleTimes.New(now)};
        return (this with {Times=previous.Times})==previous?previous:this with {Times=previous.Times.Edited(now)};
    }
    public bool HasRule=>Download!=0 || Upload!=0 || BlockDownload || BlockUpload || Weight>0;
    public bool Blocks(bool up)=>up?BlockUpload:BlockDownload;
    public int Rate(bool up)=>up?Upload:Download;
    public string Describe(bool up)=>Blocks(up)?"Blocked":Format(Rate(up));
    public bool Valid=>(Machine || (User && Path.Length>6 && Path[UserPrefix.Length..].StartsWith("S-1-")) ||
        Usage.LooksLikeExe(Path) && System.IO.Path.GetFullPath(Path)==Path && !Firewall.IsProtected(Path)) &&
        Download is >=0 and <=1000000 && Upload is >=0 and <=1000000 && ConditionsValid && HasRule;
    public string Name=>Machine?"This PC":User?ProcessUsers.Account(Path[UserPrefix.Length..]):Usage.FileName(Path);
    public static string Format(int value)=>value==0?"Unlimited":$"{value:N0} KiB/s";
}

sealed class Bandwidth : IDisposable
{
    readonly string file;
    readonly Ledger ledger;
    public readonly FilterQuotas Quotas;
    public volatile Dictionary<string,List<string>> Dns=new();
    public Func<(HashSet<Guid> Profiles,bool AnyMetered)>? NetworkState {get;set;}
    readonly AutoResetEvent wake=new(false);
    readonly Dictionary<(string Key,bool Upload),RatePipe> running=new();
    readonly Thread worker;
    volatile Cap[] limits=[];
    volatile Dictionary<string,string> status=new(StringComparer.OrdinalIgnoreCase);
    volatile bool stopping;
    public string? LoadError {get;private set;}
    public IReadOnlyList<Cap> Limits=>limits;
    public string State(string ruleKey)=>status.GetValueOrDefault(ruleKey)??"Checking…";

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
                var raw=JsonSerializer.Deserialize<Cap[]>(File.ReadAllText(input))??throw new InvalidDataException();
                var saved=raw.Select(x=>x==null?null:x with
                {
                    Address=x.Address??"",
                    Protocol=string.IsNullOrEmpty(x.Protocol)?"Any":x.Protocol,
                    Id=x.Id??"",
                    DaysMask=x.DaysMask==0?127:x.DaysMask,
                    QuotaPeriod=string.IsNullOrEmpty(x.QuotaPeriod)?"Month":x.QuotaPeriod,
                    NetworkId=x.NetworkId??""
                }).ToArray();
                if(saved.Any(x=>x is null || !x.Valid) || saved.Select(x=>x!.RuleKey).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=saved.Length)
                    throw new InvalidDataException("Check "+Path.GetFileName(input)+" for invalid or duplicate entries.");
                limits=saved!;
            }
        }
        catch(Exception ex){LoadError=ex.Message;}
        worker=new Thread(Run){Name="Network Ledger port ownership",IsBackground=true};
        worker.Start();
    }

    public long QuotaUsed(Cap c,DateTime now)
    {
        if(c.QuotaMiB<=0) return 0;
        if(c.MeterFilter) return Quotas.Used(c,now);
        var today=DateOnly.FromDateTime(now);
        var from=(c.QuotaPeriod??"Month") switch
        {
            "Day"=>today,
            "Week"=>today.AddDays(-(((int)today.DayOfWeek+6)%7)),
            _=>new DateOnly(today.Year,today.Month,1)
        };
        return ledger.Days(from,today,c.Machine?null:c.Path).Values.Sum(x=>x.ExternalUp+x.ExternalDown);
    }

    public void Save(Cap change)
    {
        if(LoadError!=null) throw new IOException("Back up and repair the traffic rules before editing the list.");
        var next=limits.Where(x=>!string.Equals(x.RuleKey,change.RuleKey,StringComparison.OrdinalIgnoreCase)).ToList();
        if(change.HasRule)
        {
            if(!change.Valid || !change.Group && !File.Exists(change.Path)) throw new ArgumentException("Check the target, address, ports and transfer rates.");
            var previous=limits.FirstOrDefault(x=>string.Equals(x.RuleKey,change.RuleKey,StringComparison.OrdinalIgnoreCase));
            next.Add(change.Stamp(previous,DateTimeOffset.UtcNow));
        }
        Persist(next);
    }

    public void Remove(string ruleKey)
    {
        if(LoadError!=null) throw new IOException("Back up and repair the traffic rules before editing the list.");
        var next=limits.Where(x=>!string.Equals(x.RuleKey,ruleKey,StringComparison.OrdinalIgnoreCase)).ToList();
        Persist(next);
    }

    public void SetEnabled(string ruleKey,bool enabled)
    {
        var existing=limits.FirstOrDefault(x=>string.Equals(x.RuleKey,ruleKey,StringComparison.OrdinalIgnoreCase));
        if(existing==null || existing.Enabled==enabled) return;
        Save(existing with {Enabled=enabled});
    }

    public void ResetQuota(string ruleKey)
    {
        var existing=limits.FirstOrDefault(x=>string.Equals(x.RuleKey,ruleKey,StringComparison.OrdinalIgnoreCase));
        if(existing==null) return;
        Quotas.Reset(existing,DateTime.Now);
        Quotas.Save();
        wake.Set();
    }

    void Persist(List<Cap> next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file+".tmp",JsonSerializer.Serialize(next,new JsonSerializerOptions{IgnoreReadOnlyProperties=true}));
        File.Move(file+".tmp",file,true);
        limits=next.OrderBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.RuleKey,StringComparer.OrdinalIgnoreCase).ToArray();
        wake.Set();
    }

    void RemovePipe((string Key,bool Upload) key)
    {
        if(running.Remove(key,out var pipe)) pipe.Dispose();
    }
    void Clear()
    {
        foreach(var key in running.Keys.ToArray()) RemovePipe(key);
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
                    (HashSet<Guid> Profiles,bool AnyMetered)? netState=null;
                    bool needNet=configured.Any(c=>c.Enabled && c.NetworkId!="");
                    if(needNet && NetworkState!=null) netState=NetworkState();
                    current=configured.Where(c=>
                    {
                        if(!c.Enabled){next[c.RuleKey]="Paused";return false;}
                        if(c.NetworkId!="" && netState is { } ns)
                        {
                            bool ok=c.NetworkId==Cap.MeteredNetwork?ns.AnyMetered:
                                Guid.TryParse(c.NetworkId,out var gid) && ns.Profiles.Contains(gid);
                            if(!ok){next[c.RuleKey]="Waiting for matching network";return false;}
                        }
                        if(!c.InSchedule(now)){next[c.RuleKey]="Outside scheduled hours";return false;}
                        if(c.QuotaMiB==0) return true;
                        long used=QuotaUsed(c,now);
                        if(used>=c.QuotaMiB*1048576L) return true;
                        next[c.RuleKey]=$"Waiting for {c.QuotaPeriod.ToLowerInvariant()} quota · "+Usage.Size(used)+" used";
                        return false;
                    }).ToArray();
                    foreach(var key in failed.Keys.ToArray())
                        if(!current.Any(c=>ReferenceEquals(c,failed[key].Rule))) failed.Remove(key);
                    foreach(var key in running.Keys.ToArray())
                        if(!current.Any(c=>string.Equals(c.RuleKey,key.Key,StringComparison.OrdinalIgnoreCase))) RemovePipe(key);
                    if(current.Length>0)
                    {
                        var owners=PortOwners.Snapshot();
                        var processes=PortOwners.MatchingProcesses(current.Where(c=>!c.Group).Select(c=>c.Path).Distinct(StringComparer.OrdinalIgnoreCase));
                        var users=current.Any(c=>c.User)?owners.Values.SelectMany(v=>v).Distinct().ToDictionary(p=>p,p=>ProcessUsers.Sid(p)):null;
                        var machine=current.FirstOrDefault(c=>c.Machine && c.Address=="" && c.Protocol=="Any" && c.RemotePort==0 && c.LocalPort==0);
                        int weights=current.Where(c=>c.Weight>0 && PortOwners.Unique(owners,processes,c.Path).Any()).Sum(c=>c.Weight);
                        for(int idx=0;idx<current.Length;idx++)
                        {
                            var cap=current[idx];
                            if(stopping) break;
                            if(failed.TryGetValue(cap.RuleKey,out var failure))
                            {
                                next[cap.RuleKey]=failure.Message;
                                continue;
                            }
                            var ports=cap.User?owners.Where(o=>o.Value.Count>0 && o.Value.All(pid=>users![pid]==cap.Path[Cap.UserPrefix.Length..])).Select(o=>o.Key).ToArray():
                                PortOwners.Unique(owners,processes,cap.Path).ToArray();
                            bool available=cap.Machine || ports.Length!=0;
                            bool waitingDns=false;
                            short priority=(short)Math.Clamp(cap.Layer-idx*2,-1000,1000);
                            try
                            {
                                foreach(bool up in new[]{false,true})
                                {
                                    int rate=Cap.Weighted(cap.Rate(up),machine?.Rate(up)??0,cap.Weight,weights);
                                    bool block=cap.Blocks(up);
                                    var key=(cap.RuleKey,up);
                                    if((rate==0 && !block) || !available){RemovePipe(key);continue;}
                                    var basis=cap.Machine?(up?"outbound":"inbound")+" and !loopback and ((tcp and tcp.PayloadLength > 0) or (udp and udp.PayloadLength > 0))":
                                        PortOwners.Filter(ports,up);
                                    string? filter=cap.Filter(basis,Dns);
                                    if(filter==null){waitingDns=true;RemovePipe(key);continue;}
                                    if(running.TryGetValue(key,out var existing))
                                    {
                                        if(existing.Failure!=null) throw new IOException(existing.Failure);
                                        if(existing.Filter==filter && existing.KiB==rate && existing.Block==block) continue;
                                        RemovePipe(key);
                                    }
                                    running[key]=new RatePipe(filter,rate,block,priority);
                                }
                                next[cap.RuleKey]=!available?"Waiting for a connection with an unshared port":waitingDns?"Waiting for cached DNS address":
                                    cap.Weight>0 && machine==null?"Weight needs an active, unfiltered PC limit":"Active";
                            }
                            catch(Exception ex)
                            {
                                RemovePipe((cap.RuleKey,true));RemovePipe((cap.RuleKey,false));
                                next[cap.RuleKey]="Unavailable · "+ex.Message;
                                failed[cap.RuleKey]=(cap,next[cap.RuleKey]+" · Edit and save to retry.");
                            }
                        }
                    }
                }
                catch(Exception ex)
                {
                    Clear();
                    foreach(var item in current) next[item.RuleKey]="Unavailable · "+ex.Message;
                }
                status=next;
                if(!stopping) wake.WaitOne(configured.Length==0 || !configured.Any(c=>c.Enabled)?Timeout.Infinite:current.Any(c=>c.BlockDownload || c.BlockUpload)?200:750);
            }
        }
        finally{Clear();}
    }

    public void Dispose(){stopping=true;wake.Set();worker.Join();wake.Dispose();}
}
