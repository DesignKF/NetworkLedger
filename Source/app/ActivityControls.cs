using System.Diagnostics;

namespace NetworkLedger;

partial class Dashboard
{
    readonly Dictionary<(int Pid,long Created),(bool Alive,DateTimeOffset CheckedAt)> processLivenessCache=new();
    internal Func<int,long,bool>? ActivityProcessAliveProbe { get; set; }

    void InitializeActivity()
    {
        ActivityPaneView.RequestRefresh=()=>ShowActivity();
        ActivityPaneView.SaveCap=cap=>
        {
            bandwidth.Save(cap);
            Refresh();
        };
        ActivityPaneView.RemoveCap=ruleKey=>
        {
            bandwidth.Remove(ruleKey);
            Refresh();
        };
        ActivityPaneView.SetCapEnabled=(ruleKey,enabled)=>
        {
            bandwidth.SetEnabled(ruleKey,enabled);
            Refresh();
        };
        ActivityPaneView.ResetCapQuota=ruleKey=>
        {
            bandwidth.ResetQuota(ruleKey);
            Refresh();
        };
        ActivityPaneView.ToggleFirewallBlock=(path,block)=>
        {
            ApplyBlock(path,block);
            ShowActivity();
        };
        ActivityPaneView.OpenInTrafficRules=(path,ruleKey)=>
        {
            if(string.IsNullOrWhiteSpace(path)) { LimitsNav.IsChecked=true; return; }
            ShowCapEditor(path,ruleKey);
        };
        ActivityPaneView.IsFirewallAvailable=()=>Available;
    }

    bool CheckObservedProcessAlive(int pid,long processCreated)
    {
        if(ActivityProcessAliveProbe!=null) return ActivityProcessAliveProbe(pid,processCreated);
        if(pid<=0) return false;
        if(pid<=4) return true;
        var key=(pid,processCreated);
        var now=DateTimeOffset.UtcNow;
        if(processLivenessCache.TryGetValue(key,out var cached) && now-cached.CheckedAt<TimeSpan.FromSeconds(2))
            return cached.Alive;
        bool alive=false;
        try
        {
            using var proc=Process.GetProcessById(pid);
            if(!proc.HasExited)
            {
                if(processCreated==0) alive=true;
                else
                {
                    try { alive=proc.StartTime.ToFileTimeUtc()==processCreated; }
                    catch { alive=true; }
                }
            }
        }
        catch { alive=false; }
        if(processLivenessCache.Count>2048) processLivenessCache.Clear();
        processLivenessCache[key]=(alive,now);
        return alive;
    }

    internal void ShowActivity(DateTime? at=null)
    {
        if(closed) return;
        var now=at??DateTime.Now;
        var epBlocks=endpointRules.Select(e=>new ActivityEndpointBlock(e.Id,e.RemoteAddress,e.RemotePort,e.Protocol,e.Direction,e.Note)).ToList();
        var input=new ActivityInput(
            Flows:flowBook.Records,
            Dns:dns,
            CountryLookup:countries!=null?ip=>countries.Lookup(ip):null,
            CountryDbLoaded:countries!=null,
            Limits:bandwidth.Limits,
            CapStateLookup:key=>bandwidth.State(key),
            QuotaUsedLookup:cap=>{ try { return bandwidth.QuotaUsed(cap,now); } catch { return 0; } },
            AccessRules:access,
            FirewallBlocks:blocked,
            EndpointBlocks:epBlocks,
            FirewallAvailable:Available,
            Now:now,
            Scope:Scope,
            Query:ActivityPaneView.SearchText,
            ActiveOnly:ActivityPaneView.ActiveOnly,
            SortColumn:ActivityPaneView.SortColumn,
            SortDescending:ActivityPaneView.SortDescending,
            ExpandedKeys:ActivityPaneView.ExpandedKeys,
            IsProcessAlive:CheckObservedProcessAlive,
            PinnedSelectedKey:ActivityPaneView.SelectedKey);

        var rows=ActivityBuilder.Build(input);
        ActivityPaneView.RefreshFromSnapshot(rows);
    }
}
