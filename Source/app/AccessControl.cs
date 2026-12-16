using System.Text.Json;

namespace NetworkLedger;

partial class Dashboard
{
    readonly AccessFilters accessFilters=new();
    readonly object accessLock=new();
    string AccessFile=>Path.GetFullPath(Path.Combine(ledger.DirectoryPath,"..","access.json"));
    AccessRule[] access=[];
    Dictionary<string,AccessRule[]> accessIndex=new(StringComparer.OrdinalIgnoreCase);
    (AccessRule Rule,Guid Adapter)[] applied=[];
    string? accessError;
    bool invalidAccess,applying,conditional,scheduledAccess;
    volatile bool networkDirty;
    static readonly JsonSerializerOptions accessJson=new(){IgnoreReadOnlyProperties=true};

    void StartAccess()
    {
        profiles.NetworkChanged+=()=>networkDirty=true;
        try
        {
            if(!File.Exists(AccessFile)) return;
            IndexAccess(AccessRule.Validate(JsonSerializer.Deserialize<AccessRule[]>(File.ReadAllText(AccessFile))));
            if(access.Length==0) return;
            if(limitedMode){accessError="Restart as administrator to apply saved rules.";return;}
            ApplyAccess(access,false);
        }
        catch(Exception ex){invalidAccess=true;accessError="Check access.json. "+ex.Message;}
    }

    void IndexAccess(AccessRule[] rules)
    {
        access=rules;
        conditional=rules.Any(r=>r.Network!="");
        scheduledAccess=rules.Any(r=>r.Schedule!=null && !r.Schedule.IsAlways);
        accessIndex=rules.GroupBy(r=>r.Path,StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.OrdinalIgnoreCase);
    }

    void SyncAccess()
    {
        if(!applying && !limitedMode && !invalidAccess && access.Length>0 &&
            (conditional && (networkDirty || ticks%30==0) || scheduledAccess && ticks%5==0 || accessError!=null && ticks%30==0))
            ApplyAccess(access,false);
    }

    internal static IEnumerable<(AccessRule Rule,Guid Adapter)> PlanAccess(AccessRule[] rules,List<NetworkProfileInfo> networks,DateTime? now=null)
    {
        DateTime at=now??DateTime.Now;
        foreach(var rule in rules)
        {
            if(!rule.IsActiveAt(at)) continue;
            if(rule.Network==""){yield return (rule,Guid.Empty);continue;}
            var adapters=networks.Where(n=>n.Adapter!=Guid.Empty && rule.Matches(n.Id,n.Category))
                .Select(n=>n.Adapter).Distinct().Order().ToArray();
            if(adapters.Length==0) continue;
            // Loopback uses its own interface. Gate it on the presence of the target network.
            if(rule.Scope is AccessScope.Local or AccessScope.All)
                yield return (rule with {Scope=AccessScope.Local,FromAll=rule.Scope==AccessScope.All},Guid.Empty);
            if(rule.Scope!=AccessScope.Local)
                foreach(var id in adapters) yield return (rule,id);
        }
    }

    async void ApplyAccess(AccessRule[] next,bool save)
    {
        if(applying || closed || invalidAccess || limitedMode) return;
        applying=true;
        networkDirty=false;
        string file=AccessFile;
        try
        {
            var result=await Task.Run(()=>
            {
                var rules=AccessRule.Validate(next);
                List<NetworkProfileInfo> networks=rules.Any(r=>r.Network!="")?NetworkProfiles.ReadDetailed(true):[];
                var usable=rules.Where(r=>File.Exists(r.Path)).ToArray();
                if(save && rules.Except(access).Any(r=>!usable.Contains(r)))
                    throw new FileNotFoundException("Choose an existing desktop executable.");
                var plan=PlanAccess(usable,networks,DateTime.Now).ToArray();
                lock(accessLock)
                {
                    if(closed) return (plan,0);
                    if(save)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                        File.WriteAllText(file+".tmp",JsonSerializer.Serialize(rules,accessJson));
                    }
                    bool changed=!applied.SequenceEqual(plan);
                    if(changed) accessFilters.Replace(plan);
                    if(save)
                    {
                        try { File.Move(file+".tmp",file,true); }
                        catch { if(changed) accessFilters.Replace(applied);throw; }
                    }
                    return (plan,rules.Length-usable.Length);
                }
            });
            if(closed) return;
            applied=result.plan;
            if(save) IndexAccess(next);
            accessError=result.Item2==0?null:$"{result.Item2} rules inactive because the executable is unavailable.";
        }
        catch(Exception ex)
        {
            if(closed) return;
            accessError="Could not apply changes. "+ex.Message;
            if(save) ShowError(accessError);
        }
        finally { applying=false; }
        if(!closed){Refresh();RefreshInspector();}
    }
}
