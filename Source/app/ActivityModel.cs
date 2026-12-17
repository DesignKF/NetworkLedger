using System.Net;

namespace NetworkLedger;

enum ActivityNodeKind { App, Process, Connection }

enum ActivityRuleState
{
    None,
    Active,
    Paused,
    ScheduledOutside,
    WaitingQuota,
    WaitingNetwork,
    WaitingPort,
    WaitingDns,
    Unavailable,
    Unsupported
}

enum ActivityRuleScope { App, Process, Connection, Computer, User }

sealed record ActivityEndpointBlock(string Id,string RemoteAddress,string RemotePort,string Protocol,int Direction,string Note="")
{
    public bool Matches(Flow flow)
    {
        if(!string.Equals(Protocol,"Any",StringComparison.OrdinalIgnoreCase) &&
           !string.Equals(Protocol,flow.Key.Tcp?"TCP":"UDP",StringComparison.OrdinalIgnoreCase))
            return false;
        if(!string.IsNullOrWhiteSpace(RemotePort) && int.TryParse(RemotePort,out int port) && port>0 && flow.Key.Port!=port)
            return false;
        if(string.IsNullOrWhiteSpace(RemoteAddress) || RemoteAddress=="*") return true;
        if(!IPAddress.TryParse(flow.Key.Ip,out var ip)) return false;
        var norm=ip.IsIPv4MappedToIPv6?ip.MapToIPv4():ip;
        var parts=RemoteAddress.Split('/');
        if(parts.Length==1 && IPAddress.TryParse(parts[0],out var target))
        {
            var t=target.IsIPv4MappedToIPv6?target.MapToIPv4():target;
            return t.Equals(norm);
        }
        if(parts.Length==2 && IPAddress.TryParse(parts[0],out var baseIp) && int.TryParse(parts[1],out int prefix))
        {
            var b=baseIp.IsIPv4MappedToIPv6?baseIp.MapToIPv4():baseIp;
            if(b.AddressFamily!=norm.AddressFamily) return false;
            var lo=b.GetAddressBytes();
            var hi=b.GetAddressBytes();
            if(prefix<0 || prefix>lo.Length*8) return false;
            for(int i=prefix;i<lo.Length*8;i++)
            {
                int mask=128>>(i%8);
                lo[i/8]&=(byte)~mask;
                hi[i/8]|=(byte)mask;
            }
            var raw=norm.GetAddressBytes().AsSpan();
            return raw.SequenceCompareTo(lo)>=0 && raw.SequenceCompareTo(hi)<=0;
        }
        return false;
    }
}

sealed record ActivityRuleSummary(
    ActivityRuleScope Scope,
    bool CanEditDirect,
    string ScopeLabel,
    string DirectSummary,
    string EffectiveSummary,
    string InheritanceNotice,
    string? GoToNodeKey,
    string? GoToRuleKey,
    ActivityRuleState State,
    string StateLabel,
    // Effective state for grouped display
    bool EffectiveBlockIn,
    bool EffectiveBlockOut,
    int EffectiveLimitInKiB,
    int EffectiveLimitOutKiB,
    int DirectWeight,
    int EffectiveWeight,
    int DirectQuotaMiB,
    string DirectQuotaPeriod,
    long DirectQuotaUsedBytes,
    // Direct editable Cap (if one exists at this exact scope)
    Cap? DirectCap,
    Cap? EffectiveLimitCap,
    // Block details (Firewall + Access + Endpoint + Cap)
    bool DirectCapBlockIn,
    bool DirectCapBlockOut,
    int FirewallBlockMask,
    IReadOnlyList<AccessRule> MatchingAccessRules,
    IReadOnlyList<ActivityEndpointBlock> MatchingEndpointBlocks,
    IReadOnlyList<string> Conflicts,
    string CompactBlockLabel,
    string CompactLimitLabel,
    string CompactExtraLabel,
    bool HasDirectRule,
    bool HasInheritedRule,
    bool PriorityNeedsPcLimit,
    string UnsupportedReason);

sealed record ActivityNodeSnapshot(
    string Key,
    string? ParentKey,
    ActivityNodeKind Kind,
    int Depth,
    string AppPath,
    string DisplayName,
    string SecondaryLabel,
    int Pid,
    long ProcessCreated,
    bool IsProcessAlive,
    Flow? Flow,
    string DirectionLabel,
    string Endpoint,
    string Protocol,
    string Hostname,
    string Country,
    string CountryDetail,
    string NetworkLabel,
    long DownRateBytes,
    long UpRateBytes,
    long ReceivedBytes,
    long SentBytes,
    DateTimeOffset LastSeen,
    int ProcessCount,
    int AliveProcessCount,
    int ConnectionCount,
    bool CanExpand,
    bool IsExpanded,
    ActivityRuleSummary Rules);

sealed record ActivityInput(
    IEnumerable<Flow> Flows,
    IReadOnlyDictionary<string,List<string>> Dns,
    Func<string,string>? CountryLookup,
    bool CountryDbLoaded,
    IReadOnlyList<Cap> Limits,
    Func<string,string>? CapStateLookup,
    Func<Cap,long>? QuotaUsedLookup,
    IReadOnlyList<AccessRule> AccessRules,
    IReadOnlyDictionary<string,int> FirewallBlocks,
    IReadOnlyList<ActivityEndpointBlock> EndpointBlocks,
    bool FirewallAvailable,
    DateTime Now,
    Scope Scope,
    string Query,
    bool ActiveOnly,
    string SortColumn,
    bool SortDescending,
    IReadOnlySet<string> ExpandedKeys,
    Func<int,long,bool>? IsProcessAlive=null,
    string? PinnedSelectedKey=null);

static class ActivityKeys
{
    public static string App(string appPath)=>"app:"+appPath.ToUpperInvariant();
    public static string Process(string appPath,int pid,long created)=>$"proc:{appPath.ToUpperInvariant()}|{pid}|{created}";
    public static string Connection(FlowKey k)=>$"conn:{k.App.ToUpperInvariant()}|{k.Pid}|{k.ProcessCreated}|{k.Ip}|{k.Port}|{k.LocalPort}|{(k.Tcp?1:0)}";
}

static class ActivityRuleEditor
{
    public static bool IsAppScopeCap(Cap c,string appPath)=>
        !c.Group && string.Equals(c.Path,appPath,StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(c.Address) && c.RemotePort==0 && c.LocalPort==0 &&
        string.Equals(c.Protocol,"Any",StringComparison.OrdinalIgnoreCase);

    public static bool IsExactConnectionCap(Cap c,Flow flow)=>
        !c.Group && string.Equals(c.Path,flow.Key.App,StringComparison.OrdinalIgnoreCase) &&
        string.Equals(c.Address,flow.Key.Ip,StringComparison.OrdinalIgnoreCase) &&
        c.RemotePort==flow.Key.Port && c.LocalPort==flow.Key.LocalPort &&
        string.Equals(c.Protocol,flow.Key.Tcp?"TCP":"UDP",StringComparison.OrdinalIgnoreCase);

    public static bool IsConnectionFilteredCap(Cap c,Flow flow)=>
        !c.Group && string.Equals(c.Path,flow.Key.App,StringComparison.OrdinalIgnoreCase) &&
        (!string.IsNullOrEmpty(c.Address) || c.RemotePort>0 || c.LocalPort>0 ||
         !string.Equals(c.Protocol,"Any",StringComparison.OrdinalIgnoreCase));

    public static string ConnectionRuleId(Flow flow)
    {
        // Deterministic, <= 32 char ID unique to this connection tuple (no '#' allowed by Cap.ConditionsValid).
        var raw=$"{flow.Key.Ip}:{flow.Key.Port}:{flow.Key.LocalPort}:{(flow.Key.Tcp?"T":"U")}";
        var hash=System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return "conn-"+Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    public static Cap? FindDirectCap(IReadOnlyList<Cap> limits,ActivityNodeKind kind,string appPath,Flow? flow)
    {
        if(kind==ActivityNodeKind.App)
            return limits.FirstOrDefault(c=>IsAppScopeCap(c,appPath));
        if(kind==ActivityNodeKind.Connection && flow!=null)
            return limits.FirstOrDefault(c=>IsExactConnectionCap(c,flow));
        return null;
    }

    public static Cap BuildCapUpdate(
        ActivityNodeKind kind,
        string appPath,
        Flow? flow,
        Cap? existing,
        int? downloadKiB=null,
        int? uploadKiB=null,
        bool? blockDownload=null,
        bool? blockUpload=null,
        int? weight=null,
        int? quotaMiB=null,
        string? quotaPeriod=null,
        bool? enabled=null)
    {
        if(kind==ActivityNodeKind.Process)
            throw new NotSupportedException("Per-process (PID) rules are not supported by the current enforcement engine.");
        if(kind==ActivityNodeKind.Connection && flow==null)
            throw new ArgumentException("A connection is required for connection-scoped rules.");

        bool isConn=kind==ActivityNodeKind.Connection;
        string address=isConn?flow!.Key.Ip:(existing?.Address??"");
        int remotePort=isConn?flow!.Key.Port:(existing?.RemotePort??0);
        int localPort=isConn?flow!.Key.LocalPort:(existing?.LocalPort??0);
        string protocol=isConn?(flow!.Key.Tcp?"TCP":"UDP"):(existing?.Protocol??"Any");
        string id=existing!=null?(existing.Id??""):(isConn?ConnectionRuleId(flow!):"");

        int down=downloadKiB??(existing?.Download??0);
        int up=uploadKiB??(existing?.Upload??0);
        bool bDown=blockDownload??(existing?.BlockDownload??false);
        bool bUp=blockUpload??(existing?.BlockUpload??false);
        int w=weight??(existing?.Weight??0);
        int q=quotaMiB??(existing?.QuotaMiB??0);
        string qp=quotaPeriod??(existing?.QuotaPeriod??"Month");
        bool en=enabled??(existing?.Enabled??true);

        return new Cap(
            appPath,
            down,
            up,
            bDown,
            bUp,
            existing?.StartMinute??0,
            existing?.EndMinute??0,
            q,
            address,
            remotePort,
            localPort,
            protocol,
            w,
            id,
            en,
            existing?.DaysMask??127,
            qp,
            existing?.NetworkId??"")
        {
            Schedule=existing?.Schedule,
            Times=existing?.Times??default
        };
    }

    // Unit conversion supporting KiB/s (0), KB/s decimal (1), MiB/s (2), Mbps (3)
    public static int RateToKiB(double value,int unit)=>unit switch
    {
        1=>(int)Math.Round(value*1000d/1024d),      // KB/s (decimal) -> KiB/s
        2=>(int)Math.Round(value*1024d),             // MiB/s -> KiB/s
        3=>(int)Math.Round(value*1000d/8.192d),      // Mbps -> KiB/s
        _=> (int)Math.Round(value)                   // KiB/s
    };

    public static double RateFromKiB(int kib,int unit)=>unit switch
    {
        1=>Math.Round(kib*1024d/1000d,1),
        2=>Math.Round(kib/1024d,2),
        3=>Math.Round(kib*8.192d/1000d,2),
        _=>kib
    };

    public static string CompactRate(int kib)
    {
        if(kib<=0) return "";
        if(kib>=1024 && kib%1024==0) return $"{kib/1024}M";
        if(kib>=1024) return $"{kib/1024d:0.#}M";
        return $"{kib}K";
    }
}

static class ActivityRuleEvaluator
{
    static ActivityRuleState ClassifyCapState(Cap cap,string? engineState,long quotaUsed,DateTime now)
    {
        if(!cap.Enabled) return ActivityRuleState.Paused;
        if(!cap.InSchedule(now)) return ActivityRuleState.ScheduledOutside;
        if(cap.QuotaMiB>0 && quotaUsed<cap.QuotaMiB*1048576L) return ActivityRuleState.WaitingQuota;
        if(!string.IsNullOrEmpty(engineState))
        {
            if(engineState.StartsWith("Paused",StringComparison.OrdinalIgnoreCase)) return ActivityRuleState.Paused;
            if(engineState.StartsWith("Outside scheduled",StringComparison.OrdinalIgnoreCase)) return ActivityRuleState.ScheduledOutside;
            if(engineState.StartsWith("Waiting for matching network",StringComparison.OrdinalIgnoreCase)) return ActivityRuleState.WaitingNetwork;
            if(engineState.Contains("quota",StringComparison.OrdinalIgnoreCase) && engineState.StartsWith("Waiting",StringComparison.OrdinalIgnoreCase))
                return ActivityRuleState.WaitingQuota;
            if(engineState.Contains("unshared port",StringComparison.OrdinalIgnoreCase)) return ActivityRuleState.WaitingPort;
            if(engineState.Contains("cached DNS",StringComparison.OrdinalIgnoreCase)) return ActivityRuleState.WaitingDns;
            if(engineState.StartsWith("Unavailable",StringComparison.OrdinalIgnoreCase)) return ActivityRuleState.Unavailable;
            if(engineState.StartsWith("Weight needs",StringComparison.OrdinalIgnoreCase)) return ActivityRuleState.WaitingNetwork;
        }
        return ActivityRuleState.Active;
    }

    static bool IsCapActivelyEnforcing(ActivityRuleState st)=>
        st is ActivityRuleState.Active or ActivityRuleState.WaitingPort;

    static string StateText(ActivityRuleState state,string? rawEngineState=null)=>state switch
    {
        ActivityRuleState.Active=>"Active",
        ActivityRuleState.Paused=>"Paused",
        ActivityRuleState.ScheduledOutside=>"Scheduled (outside hours)",
        ActivityRuleState.WaitingQuota=>string.IsNullOrWhiteSpace(rawEngineState)?"Waiting for quota":rawEngineState,
        ActivityRuleState.WaitingNetwork=>string.IsNullOrWhiteSpace(rawEngineState)?"Waiting for matching network":rawEngineState,
        ActivityRuleState.WaitingPort=>"Active (waiting for unshared port)",
        ActivityRuleState.WaitingDns=>"Waiting for DNS match",
        ActivityRuleState.Unavailable=>string.IsNullOrWhiteSpace(rawEngineState)?"Unavailable":rawEngineState,
        ActivityRuleState.Unsupported=>"Unsupported",
        _=>"No rule"
    };

    static string DescribeCapBrief(Cap cap)
    {
        var parts=new List<string>();
        if(cap.BlockDownload && cap.BlockUpload) parts.Add("Block In/Out");
        else
        {
            if(cap.BlockDownload) parts.Add("Block In");
            else if(cap.Download>0) parts.Add($"↓ {Cap.Format(cap.Download)}");
            if(cap.BlockUpload) parts.Add("Block Out");
            else if(cap.Upload>0) parts.Add($"↑ {Cap.Format(cap.Upload)}");
        }
        if(cap.Weight>0) parts.Add($"Priority {(cap.Weight==1?"Low":cap.Weight==2?"Normal":"High")}");
        if(cap.QuotaMiB>0) parts.Add($"Quota {cap.QuotaMiB:N0} MiB/{cap.QuotaPeriod}");
        return parts.Count==0?"No rule":string.Join(" · ",parts);
    }

    public static ActivityRuleSummary Evaluate(
        ActivityNodeKind kind,
        string appPath,
        string appDisplayName,
        bool isProcessAlive,
        Flow? flow,
        IReadOnlyList<Cap> limits,
        Func<string,string>? capStateLookup,
        Func<Cap,long>? quotaUsedLookup,
        IReadOnlyList<AccessRule> accessRules,
        IReadOnlyDictionary<string,int> firewallBlocks,
        IReadOnlyList<ActivityEndpointBlock> endpointBlocks,
        bool firewallAvailable,
        IReadOnlyDictionary<string,List<string>> dns,
        DateTime now)
    {
        bool validExe=Usage.LooksLikeExe(appPath);
        bool protectedApp=validExe && Firewall.IsProtected(appPath);
        string unsupportedReason="";
        bool canEditDirect=true;

        if(!validExe)
        {
            canEditDirect=false;
            unsupportedReason="Unattributed traffic cannot hold per-app or per-connection rules.";
        }
        else if(protectedApp)
        {
            canEditDirect=false;
            unsupportedReason="Protected Windows system executable — rules cannot be applied.";
        }
        else if(kind==ActivityNodeKind.Process)
        {
            canEditDirect=false;
            unsupportedReason="Per-process (PID) rules are not supported; rules apply at Application or Connection scope.";
        }

        string scopeLabel=kind switch
        {
            ActivityNodeKind.App=>$"Application ({appDisplayName})",
            ActivityNodeKind.Process=>flow!=null?$"Process (PID {flow.Key.Pid})":"Process (PID)",
            ActivityNodeKind.Connection=>flow!=null?$"This connection ({(flow.Key.Tcp?"TCP":"UDP")} {flow.Endpoint})":"This connection",
            _=>"Application"
        };

        var scopeEnum=kind switch
        {
            ActivityNodeKind.Process=>ActivityRuleScope.Process,
            ActivityNodeKind.Connection=>ActivityRuleScope.Connection,
            _=>ActivityRuleScope.App
        };

        var dnsDict=dns as Dictionary<string,List<string>>??dns.ToDictionary(k=>k.Key,v=>v.Value,StringComparer.OrdinalIgnoreCase);

        // Identify matching Caps separated into Direct vs Inherited
        Cap? directExactCap=ActivityRuleEditor.FindDirectCap(limits,kind,appPath,flow);
        var directCaps=new List<Cap>();
        var inheritedCaps=new List<Cap>();

        SocketKey? sock=null;
        if(flow!=null && IPAddress.TryParse(flow.Key.Ip,out var parsedIp))
            sock=new SocketKey(flow.Key.App,flow.Key.Pid,parsedIp,flow.Key.Port,flow.Key.LocalPort,flow.Key.Tcp,flow.Key.ProcessCreated);

        foreach(var cap in limits)
        {
            if(kind==ActivityNodeKind.App)
            {
                if(ActivityRuleEditor.IsAppScopeCap(cap,appPath)) directCaps.Add(cap);
                else if(cap.Group) inheritedCaps.Add(cap);
            }
            else if(kind==ActivityNodeKind.Process)
            {
                // Process cannot have direct PID rules; it inherits app-level and PC/user rules.
                if(ActivityRuleEditor.IsAppScopeCap(cap,appPath) || cap.Group) inheritedCaps.Add(cap);
            }
            else if(kind==ActivityNodeKind.Connection && flow!=null && sock.HasValue)
            {
                if(!cap.Matches(sock.Value,dnsDict)) continue;
                if(ActivityRuleEditor.IsConnectionFilteredCap(cap,flow)) directCaps.Add(cap);
                else inheritedCaps.Add(cap);
            }
        }

        int fwMask=validExe && firewallBlocks.TryGetValue(appPath,out var m)?m:0;
        var appAccess=validExe
            ? accessRules.Where(r=>string.Equals(r.Path,appPath,StringComparison.OrdinalIgnoreCase)).ToList()
            : [];
        var matchingAccess=kind==ActivityNodeKind.Connection && flow!=null
            ? appAccess.Where(r=>r.Scope==AccessScope.All || (flow.Local?r.Scope==AccessScope.Lan:r.Scope==AccessScope.Internet)).ToList()
            : appAccess;
        var matchingEndpoints=kind==ActivityNodeKind.Connection && flow!=null
            ? endpointBlocks.Where(e=>e.Matches(flow)).ToList()
            : [];

        // Check if active unfiltered PC limit exists (for Priority share weight validation)
        var activePcLimit=limits.FirstOrDefault(c=>c.Machine && string.IsNullOrEmpty(c.Address) && c.Protocol=="Any" &&
            c.RemotePort==0 && c.LocalPort==0 && c.Enabled && c.InSchedule(now) &&
            (c.QuotaMiB==0 || (quotaUsedLookup?.Invoke(c)??0)>=c.QuotaMiB*1048576L));

        // Evaluate all active/inactive rules and compute effective policy + conflicts
        var conflicts=new List<string>();
        bool effBlockIn=false,effBlockOut=false;
        int effLimitIn=0,effLimitOut=0;
        int activeInLimitCount=0,activeOutLimitCount=0;
        int effWeight=0;
        Cap? effLimitCap=null;
        var activeCapStates=new List<(Cap Cap,ActivityRuleState State,string? RawState,bool Direct)>();

        void ProcessCaps(IEnumerable<Cap> caps,bool isDirect)
        {
            foreach(var cap in caps)
            {
                long used=cap.QuotaMiB>0?(quotaUsedLookup?.Invoke(cap)??0):0;
                string? rawState=capStateLookup?.Invoke(cap.RuleKey);
                var st=ClassifyCapState(cap,rawState,used,now);
                activeCapStates.Add((cap,st,rawState,isDirect));
                if(!IsCapActivelyEnforcing(st)) continue;

                if(cap.BlockDownload) effBlockIn=true;
                if(cap.BlockUpload) effBlockOut=true;

                if(cap.Download>0)
                {
                    activeInLimitCount++;
                    if(effLimitIn==0 || cap.Download<effLimitIn)
                    {
                        effLimitIn=cap.Download;
                        effLimitCap=cap;
                    }
                }
                if(cap.Upload>0)
                {
                    activeOutLimitCount++;
                    if(effLimitOut==0 || cap.Upload<effLimitOut)
                    {
                        effLimitOut=cap.Upload;
                        effLimitCap??=cap;
                    }
                }
                if(cap.Weight>0)
                    effWeight=Math.Max(effWeight,cap.Weight);
            }
        }

        ProcessCaps(directCaps,true);
        ProcessCaps(inheritedCaps,false);

        // Firewall permanent app blocks (mask: 1=Outbound, 2=Inbound, 3=Both)
        bool fwBlocksOut=(fwMask&1)!=0;
        bool fwBlocksIn=(fwMask&2)!=0;
        if(fwBlocksIn) effBlockIn=true;
        if(fwBlocksOut) effBlockOut=true;

        // Firewall endpoint blocks (applies to matching connections across all apps)
        foreach(var ep in matchingEndpoints)
        {
            if((ep.Direction&1)!=0) effBlockIn=true;
            if((ep.Direction&2)!=0) effBlockOut=true;
        }

        // Scoped WFP Access rules (resolve by precedence: highest priority active rule per scope wins)
        bool anyActiveAccessBlock=false;
        bool anyActiveAccessAllow=false;
        bool anyScheduledOutsideAccess=false;
        if(matchingAccess.Count>0)
        {
            var activeAccess=matchingAccess.Where(r=>r.IsActiveAt(now)).OrderByDescending(r=>r.Priority).ToList();
            anyScheduledOutsideAccess=matchingAccess.Any(r=>!r.IsActiveAt(now));
            if(activeAccess.Count>0)
            {
                if(kind==ActivityNodeKind.Connection)
                {
                    // For a specific connection, the highest-priority active access rule determines Allow vs Block.
                    var winner=activeAccess[0];
                    if(winner.Block) { effBlockIn=true; effBlockOut=true; anyActiveAccessBlock=true; }
                    else anyActiveAccessAllow=true;
                    if(activeAccess.Any(r=>r.Block!=winner.Block))
                        conflicts.Add($"Access rule precedence: {winner.Target} · {winner.ScopeName} ({winner.Action}) overrides broader rule.");
                }
                else
                {
                    anyActiveAccessBlock=activeAccess.Any(r=>r.Block);
                    anyActiveAccessAllow=activeAccess.Any(r=>!r.Block);
                    if(activeAccess.Any(r=>r.Scope==AccessScope.All && r.Block) && !activeAccess.Any(r=>r.Scope!=AccessScope.All && !r.Block))
                    { effBlockIn=true; effBlockOut=true; }
                    if(anyActiveAccessBlock && anyActiveAccessAllow)
                        conflicts.Add("Mixed Allow/Block access rules: specific scope or network overrides All.");
                }
            }
        }

        // Conflict checks
        if(fwMask!=0 && anyActiveAccessAllow)
            conflicts.Add("Conflict: Permanent Windows Firewall block overrides Access rule Allow.");
        if((effBlockIn && effLimitIn>0) || (effBlockOut && effLimitOut>0))
            conflicts.Add("Conflict: Active Block overrides speed limit on the blocked direction.");
        if(activeInLimitCount>1)
            conflicts.Add($"Multiple Download limits apply — tightest effective limit is {Cap.Format(effLimitIn)}.");
        if(activeOutLimitCount>1)
            conflicts.Add($"Multiple Upload limits apply — tightest effective limit is {Cap.Format(effLimitOut)}.");

        int directWeight=directExactCap?.Weight??0;
        bool priorityNeedsPc=(directWeight>0 || effWeight>0) && activePcLimit==null;
        if(priorityNeedsPc)
            conflicts.Add("Priority share weight requires an active, unfiltered This PC speed limit to take effect.");
        if(kind!=ActivityNodeKind.App && !isProcessAlive)
            conflicts.Add("Process has ended — rules cannot be enforced on an ended process or closed socket.");

        // Direct rule summary
        bool hasDirectCap=directCaps.Count>0;
        bool hasDirectRule=kind==ActivityNodeKind.App
            ? (hasDirectCap || fwMask!=0 || matchingAccess.Count>0)
            : kind==ActivityNodeKind.Connection && (hasDirectCap || matchingEndpoints.Count>0);

        bool hasInheritedRule=kind!=ActivityNodeKind.App &&
            (inheritedCaps.Count>0 || fwMask!=0 || matchingAccess.Count>0);
        if(kind==ActivityNodeKind.App && inheritedCaps.Count>0) hasInheritedRule=true;

        string directSummary;
        if(kind==ActivityNodeKind.Process)
            directSummary="Unsupported on individual process (PID)";
        else if(!validExe || protectedApp)
            directSummary="Unsupported";
        else if(!hasDirectRule)
            directSummary=kind==ActivityNodeKind.Connection?"No rule on this connection":"No direct rule on this app";
        else
        {
            var dp=new List<string>();
            if(kind==ActivityNodeKind.App && fwMask!=0)
                dp.Add("Firewall Block "+(fwMask==3?"In/Out":fwMask==2?"In":"Out"));
            if(kind==ActivityNodeKind.Connection && matchingEndpoints.Count>0)
                dp.Add($"Firewall Endpoint Block ({matchingEndpoints.Count})");
            if(kind==ActivityNodeKind.App && matchingAccess.Count>0)
                dp.Add($"{matchingAccess.Count} Access {(matchingAccess.Count==1?"rule":"rules")}");
            foreach(var c in directCaps) dp.Add(DescribeCapBrief(c));
            directSummary=string.Join(" · ",dp);
        }

        // Effective summary
        var effParts=new List<string>();
        if(effBlockIn && effBlockOut) effParts.Add("Blocked In/Out");
        else
        {
            if(effBlockIn) effParts.Add("Blocked In");
            else if(effLimitIn>0) effParts.Add($"↓ {Cap.Format(effLimitIn)}");
            if(effBlockOut) effParts.Add("Blocked Out");
            else if(effLimitOut>0) effParts.Add($"↑ {Cap.Format(effLimitOut)}");
        }
        if(effWeight>0 && !priorityNeedsPc)
            effParts.Add($"Priority {(effWeight==1?"Low":effWeight==2?"Normal":"High")}");
        if(effParts.Count==0)
        {
            if(anyActiveAccessBlock) effParts.Add("Scoped Access Block");
            else if(activeCapStates.Any(x=>x.State==ActivityRuleState.Paused)) effParts.Add("Paused");
            else if(activeCapStates.Any(x=>x.State==ActivityRuleState.ScheduledOutside) || anyScheduledOutsideAccess) effParts.Add("Scheduled (outside hours)");
            else if(activeCapStates.Any(x=>x.State==ActivityRuleState.WaitingQuota)) effParts.Add("Waiting for quota");
            else if(priorityNeedsPc) effParts.Add("Priority waiting for PC limit");
            else effParts.Add("Unrestricted");
        }
        string effectiveSummary=string.Join(" · ",effParts);

        // Determine primary state
        ActivityRuleState primaryState;
        string? primaryRaw=null;
        if(!validExe || protectedApp || (kind==ActivityNodeKind.Process && !hasInheritedRule))
            primaryState=ActivityRuleState.Unsupported;
        else if(effBlockIn || effBlockOut || effLimitIn>0 || effLimitOut>0 || anyActiveAccessBlock)
            primaryState=ActivityRuleState.Active;
        else if(activeCapStates.FirstOrDefault(x=>x.State!=ActivityRuleState.None) is { Cap: not null } firstNonNone)
        {
            primaryState=firstNonNone.State;
            primaryRaw=firstNonNone.RawState;
        }
        else if(anyScheduledOutsideAccess)
            primaryState=ActivityRuleState.ScheduledOutside;
        else
            primaryState=ActivityRuleState.None;

        // Inheritance banner & Go-to-rule target
        string inheritanceNotice="";
        string? goToNodeKey=null;
        string? goToRuleKey=null;
        if(kind!=ActivityNodeKind.App && !hasDirectRule && hasInheritedRule)
        {
            // Determine source of inherited rule
            var inheritedAppCap=inheritedCaps.FirstOrDefault(c=>!c.Group);
            var inheritedGroupCap=inheritedCaps.FirstOrDefault(c=>c.Group);
            string sourceName=inheritedAppCap!=null || fwMask!=0 || matchingAccess.Count>0
                ? appDisplayName
                : inheritedGroupCap!.Name;
            string childLabel=kind==ActivityNodeKind.Connection?"this connection":"this process";
            string inheritedDesc=effectiveSummary=="Unrestricted"
                ? (inheritedAppCap!=null?DescribeCapBrief(inheritedAppCap):inheritedGroupCap!=null?DescribeCapBrief(inheritedGroupCap):"rule")
                : effectiveSummary;
            inheritanceNotice=$"No rule on {childLabel} · Inherits {inheritedDesc} from {sourceName}";
            if(inheritedAppCap!=null || fwMask!=0 || matchingAccess.Count>0)
            {
                goToNodeKey=ActivityKeys.App(appPath);
                goToRuleKey=inheritedAppCap?.RuleKey;
            }
            else if(inheritedGroupCap!=null)
            {
                goToRuleKey=inheritedGroupCap.RuleKey;
            }
        }
        else if(kind==ActivityNodeKind.App && !hasDirectRule && inheritedCaps.Count>0)
        {
            var gc=inheritedCaps[0];
            inheritanceNotice=$"No direct app rule · Inherits {DescribeCapBrief(gc)} from {gc.Name}";
            goToRuleKey=gc.RuleKey;
        }
        else if(kind==ActivityNodeKind.Connection && hasDirectRule && hasInheritedRule)
        {
            inheritanceNotice=$"Direct connection rule combined with {appDisplayName} rules";
            goToNodeKey=ActivityKeys.App(appPath);
        }

        // Compact clickable column badges
        string compactBlock=effBlockIn && effBlockOut?"Block":
            effBlockIn?"Block ↓":
            effBlockOut?"Block ↑":
            anyActiveAccessBlock?"Scoped":
            (directExactCap is { Enabled: false } && (directExactCap.BlockDownload || directExactCap.BlockUpload))?"Paused":
            "";
        string compactLimit="";
        if(effLimitIn>0 || effLimitOut>0)
        {
            var lp=new List<string>();
            if(effLimitIn>0) lp.Add("↓"+ActivityRuleEditor.CompactRate(effLimitIn));
            if(effLimitOut>0) lp.Add("↑"+ActivityRuleEditor.CompactRate(effLimitOut));
            compactLimit=(!hasDirectRule && hasInheritedRule?"↳ ":"")+string.Join(" ",lp);
        }
        else if(directExactCap is { Enabled: false } pCap && (pCap.Download>0 || pCap.Upload>0))
            compactLimit="Paused";
        else if(activeCapStates.Any(x=>x.State==ActivityRuleState.ScheduledOutside && (x.Cap.Download>0 || x.Cap.Upload>0)))
            compactLimit="Sched";
        else if(activeCapStates.Any(x=>x.State==ActivityRuleState.WaitingQuota && (x.Cap.Download>0 || x.Cap.Upload>0)))
            compactLimit="Quota";

        var extraParts=new List<string>();
        if(directWeight>0 || effWeight>0)
        {
            int w=directWeight>0?directWeight:effWeight;
            extraParts.Add(w==1?"P:Low":w==2?"P:Norm":"P:High");
        }
        int dQuota=directExactCap?.QuotaMiB??0;
        if(dQuota>0) extraParts.Add($"Q:{dQuota}M");
        string compactExtra=string.Join(" ",extraParts);

        long directQuotaUsed=directExactCap is { QuotaMiB: >0 } dq?(quotaUsedLookup?.Invoke(dq)??0):0;

        return new ActivityRuleSummary(
            Scope:scopeEnum,
            CanEditDirect:canEditDirect,
            ScopeLabel:scopeLabel,
            DirectSummary:directSummary,
            EffectiveSummary:effectiveSummary,
            InheritanceNotice:inheritanceNotice,
            GoToNodeKey:goToNodeKey,
            GoToRuleKey:goToRuleKey,
            State:primaryState,
            StateLabel:StateText(primaryState,primaryRaw),
            EffectiveBlockIn:effBlockIn,
            EffectiveBlockOut:effBlockOut,
            EffectiveLimitInKiB:effLimitIn,
            EffectiveLimitOutKiB:effLimitOut,
            DirectWeight:directWeight,
            EffectiveWeight:effWeight,
            DirectQuotaMiB:dQuota,
            DirectQuotaPeriod:directExactCap?.QuotaPeriod??"Month",
            DirectQuotaUsedBytes:directQuotaUsed,
            DirectCap:directExactCap,
            EffectiveLimitCap:effLimitCap,
            DirectCapBlockIn:directExactCap?.BlockDownload??false,
            DirectCapBlockOut:directExactCap?.BlockUpload??false,
            FirewallBlockMask:fwMask,
            MatchingAccessRules:matchingAccess,
            MatchingEndpointBlocks:matchingEndpoints,
            Conflicts:conflicts,
            CompactBlockLabel:compactBlock,
            CompactLimitLabel:compactLimit,
            CompactExtraLabel:compactExtra,
            HasDirectRule:hasDirectRule,
            HasInheritedRule:hasInheritedRule,
            PriorityNeedsPcLimit:priorityNeedsPc,
            UnsupportedReason:unsupportedReason);
    }
}

static class ActivityBuilder
{
    public static (string Code,string Detail) ResolveCountry(Flow flow,Func<string,string>? lookup,bool dbLoaded)
    {
        if(flow.Local) return ("Local","Local / private network address");
        if(!dbLoaded || lookup==null) return ("Unknown","Unknown (country database not downloaded)");
        string code=lookup(flow.Key.Ip);
        if(string.IsNullOrWhiteSpace(code) || string.Equals(code,"Unknown",StringComparison.OrdinalIgnoreCase))
            return ("Unknown","Unknown (public IP not found in country database)");
        if(string.Equals(code,"Local",StringComparison.OrdinalIgnoreCase))
            return ("Local","Local / private network address");
        return (code,$"{code} (estimated via DB-IP)");
    }

    public static List<ActivityNodeSnapshot> Build(ActivityInput input)
    {
        var query=input.Query.Trim();
        var activeCutoff=new DateTimeOffset(input.Now).AddSeconds(-15);

        // Pre-filter flows by scope & activeOnly, while retaining pinned connection if needed
        var scoped=new List<(Flow Flow,string Host,string Country,string CountryDetail)>();
        foreach(var f in input.Flows)
        {
            if(input.Scope!=Scope.All && (input.Scope==Scope.Local)!=f.Local) continue;
            string connKey=ActivityKeys.Connection(f.Key);
            bool pinned=string.Equals(connKey,input.PinnedSelectedKey,StringComparison.Ordinal);
            if(input.ActiveOnly && !pinned && f.RateBytes==0 && f.Last<activeCutoff) continue;

            string host=input.Dns.TryGetValue(f.Key.Ip,out var names) && names.Count>0?names[0]:"";
            var (country,countryDetail)=ResolveCountry(f,input.CountryLookup,input.CountryDbLoaded);

            if(query.Length>0 && !pinned)
            {
                bool match=$"{f.Name} {f.Key.App} {f.Key.Pid} {f.Endpoint} {f.Key.LocalPort} {(f.Key.Tcp?"TCP":"UDP")} {country} {host}"
                    .Contains(query,StringComparison.OrdinalIgnoreCase) ||
                    (input.Dns.TryGetValue(f.Key.Ip,out var allNames) && allNames.Any(n=>n.Contains(query,StringComparison.OrdinalIgnoreCase)));
                if(!match) continue;
            }
            scoped.Add((f,host,country,countryDetail));
        }

        // Group into App -> Process -> Connection
        var appGroups=scoped
            .GroupBy(x=>x.Flow.Key.App,StringComparer.OrdinalIgnoreCase)
            .Select(appGrp=>
            {
                string appPath=appGrp.First().Flow.Key.App;
                string appName=appGrp.First().Flow.Name;
                string appKey=ActivityKeys.App(appPath);

                var procGroups=appGrp
                    .GroupBy(x=>(x.Flow.Key.Pid,x.Flow.Key.ProcessCreated))
                    .Select(pg=>
                    {
                        var firstFlow=pg.First().Flow;
                        bool alive=input.IsProcessAlive?.Invoke(pg.Key.Pid,pg.Key.ProcessCreated)??true;
                        string procKey=ActivityKeys.Process(appPath,pg.Key.Pid,pg.Key.ProcessCreated);
                        var conns=pg.Select(item=>
                        {
                            var f=item.Flow;
                            string cKey=ActivityKeys.Connection(f.Key);
                            var cRules=ActivityRuleEvaluator.Evaluate(
                                ActivityNodeKind.Connection,appPath,appName,alive,f,
                                input.Limits,input.CapStateLookup,input.QuotaUsedLookup,
                                input.AccessRules,input.FirewallBlocks,input.EndpointBlocks,
                                input.FirewallAvailable,input.Dns,input.Now);
                            return new ActivityNodeSnapshot(
                                Key:cKey,
                                ParentKey:procKey,
                                Kind:ActivityNodeKind.Connection,
                                Depth:2,
                                AppPath:appPath,
                                DisplayName:f.Endpoint,
                                SecondaryLabel:string.IsNullOrEmpty(item.Host)?(f.Local?"Local":"No observed host"):item.Host,
                                Pid:f.Key.Pid,
                                ProcessCreated:f.Key.ProcessCreated,
                                IsProcessAlive:alive,
                                Flow:f,
                                DirectionLabel:f.Outgoing?"Out ↑":"In ↓",
                                Endpoint:f.Endpoint,
                                Protocol:f.Key.Tcp?"TCP":"UDP",
                                Hostname:string.IsNullOrEmpty(item.Host)?"—":item.Host,
                                Country:item.Country,
                                CountryDetail:item.CountryDetail,
                                NetworkLabel:f.Local?"Local":"Internet",
                                DownRateBytes:f.DownRateBytes,
                                UpRateBytes:f.UpRateBytes,
                                ReceivedBytes:f.Received,
                                SentBytes:f.Sent,
                                LastSeen:f.Last,
                                ProcessCount:0,
                                AliveProcessCount:0,
                                ConnectionCount:1,
                                CanExpand:false,
                                IsExpanded:false,
                                Rules:cRules);
                        })
                        .OrderByDescending(c=>c.DownRateBytes+c.UpRateBytes)
                        .ThenByDescending(c=>c.LastSeen)
                        .ThenBy(c=>c.Key,StringComparer.Ordinal)
                        .ToList();

                        long pDown=conns.Sum(c=>c.DownRateBytes);
                        long pUp=conns.Sum(c=>c.UpRateBytes);
                        long pRecv=conns.Sum(c=>c.ReceivedBytes);
                        long pSent=conns.Sum(c=>c.SentBytes);
                        var pLast=conns.Max(c=>c.LastSeen);
                        bool pExpanded=input.ExpandedKeys.Contains(procKey);
                        var pRules=ActivityRuleEvaluator.Evaluate(
                            ActivityNodeKind.Process,appPath,appName,alive,firstFlow,
                            input.Limits,input.CapStateLookup,input.QuotaUsedLookup,
                            input.AccessRules,input.FirewallBlocks,input.EndpointBlocks,
                            input.FirewallAvailable,input.Dns,input.Now);
                        string pState=alive?"Running":"Ended";
                        var pCountries=conns.Select(c=>c.Country).Where(c=>c!="" && c!="—").Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
                        string pCountry=pCountries.Length==0?"—":string.Join(", ",pCountries);

                        var procNode=new ActivityNodeSnapshot(
                            Key:procKey,
                            ParentKey:appKey,
                            Kind:ActivityNodeKind.Process,
                            Depth:1,
                            AppPath:appPath,
                            DisplayName:$"PID {pg.Key.Pid} · {pState}",
                            SecondaryLabel:$"{conns.Count} {(conns.Count==1?"connection":"connections")}",
                            Pid:pg.Key.Pid,
                            ProcessCreated:pg.Key.ProcessCreated,
                            IsProcessAlive:alive,
                            Flow:null,
                            DirectionLabel:"",
                            Endpoint:$"{conns.Count} conn",
                            Protocol:"",
                            Hostname:pState,
                            Country:pCountry,
                            CountryDetail:pCountry,
                            NetworkLabel:conns.All(c=>c.NetworkLabel=="Local")?"Local":conns.All(c=>c.NetworkLabel=="Internet")?"Internet":"Mixed",
                            DownRateBytes:pDown,
                            UpRateBytes:pUp,
                            ReceivedBytes:pRecv,
                            SentBytes:pSent,
                            LastSeen:pLast,
                            ProcessCount:1,
                            AliveProcessCount:alive?1:0,
                            ConnectionCount:conns.Count,
                            CanExpand:conns.Count>0,
                            IsExpanded:pExpanded,
                            Rules:pRules);
                        return (Node:procNode,Children:conns);
                    })
                    .OrderByDescending(p=>p.Node.IsProcessAlive)
                    .ThenByDescending(p=>p.Node.DownRateBytes+p.Node.UpRateBytes)
                    .ThenBy(p=>p.Node.Pid)
                    .ThenBy(p=>p.Node.ProcessCreated)
                    .ToList();

                int totalProcs=procGroups.Count;
                int aliveProcs=procGroups.Count(p=>p.Node.IsProcessAlive);
                int totalConns=procGroups.Sum(p=>p.Children.Count);
                long aDown=procGroups.Sum(p=>p.Node.DownRateBytes);
                long aUp=procGroups.Sum(p=>p.Node.UpRateBytes);
                long aRecv=procGroups.Sum(p=>p.Node.ReceivedBytes);
                long aSent=procGroups.Sum(p=>p.Node.SentBytes);
                var aLast=procGroups.Max(p=>p.Node.LastSeen);
                bool aExpanded=input.ExpandedKeys.Contains(appKey);

                var aRules=ActivityRuleEvaluator.Evaluate(
                    ActivityNodeKind.App,appPath,appName,aliveProcs>0,null,
                    input.Limits,input.CapStateLookup,input.QuotaUsedLookup,
                    input.AccessRules,input.FirewallBlocks,input.EndpointBlocks,
                    input.FirewallAvailable,input.Dns,input.Now);

                var hosts=procGroups.SelectMany(p=>p.Children).Select(c=>c.Hostname).Where(h=>h!="—").Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                string hostSummary=hosts.Length>0?string.Join(", ",hosts):
                    procGroups.All(p=>p.Node.NetworkLabel=="Local")?"Local only":"—";
                var aCountries=procGroups.SelectMany(p=>p.Children).Select(c=>c.Country).Where(c=>c!="" && c!="—").Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
                string aCountry=aCountries.Length==0?"—":string.Join(", ",aCountries);
                string endedSuffix=aliveProcs<totalProcs?$" ({totalProcs-aliveProcs} ended)":"";

                var appNode=new ActivityNodeSnapshot(
                    Key:appKey,
                    ParentKey:null,
                    Kind:ActivityNodeKind.App,
                    Depth:0,
                    AppPath:appPath,
                    DisplayName:appName,
                    SecondaryLabel:$"{totalProcs} {(totalProcs==1?"proc":"procs")}{endedSuffix} · {totalConns} {(totalConns==1?"conn":"conns")}",
                    Pid:0,
                    ProcessCreated:0,
                    IsProcessAlive:aliveProcs>0,
                    Flow:null,
                    DirectionLabel:"",
                    Endpoint:"",
                    Protocol:"",
                    Hostname:hostSummary,
                    Country:aCountry,
                    CountryDetail:aCountry,
                    NetworkLabel:procGroups.All(p=>p.Node.NetworkLabel=="Local")?"Local":procGroups.All(p=>p.Node.NetworkLabel=="Internet")?"Internet":"Mixed",
                    DownRateBytes:aDown,
                    UpRateBytes:aUp,
                    ReceivedBytes:aRecv,
                    SentBytes:aSent,
                    LastSeen:aLast,
                    ProcessCount:totalProcs,
                    AliveProcessCount:aliveProcs,
                    ConnectionCount:totalConns,
                    CanExpand:totalProcs>0,
                    IsExpanded:aExpanded,
                    Rules:aRules);
                return (Node:appNode,Procs:procGroups);
            });

        // Sort top-level apps deterministically
        IOrderedEnumerable<(ActivityNodeSnapshot Node,List<(ActivityNodeSnapshot Node,List<ActivityNodeSnapshot> Children)> Procs)> sortedApps=input.SortColumn switch
        {
            "Name"=>input.SortDescending
                ? appGroups.OrderByDescending(a=>a.Node.DisplayName,StringComparer.CurrentCultureIgnoreCase)
                : appGroups.OrderBy(a=>a.Node.DisplayName,StringComparer.CurrentCultureIgnoreCase),
            "Down"=>input.SortDescending
                ? appGroups.OrderByDescending(a=>a.Node.DownRateBytes).ThenByDescending(a=>a.Node.ReceivedBytes)
                : appGroups.OrderBy(a=>a.Node.DownRateBytes).ThenBy(a=>a.Node.ReceivedBytes),
            "Up"=>input.SortDescending
                ? appGroups.OrderByDescending(a=>a.Node.UpRateBytes).ThenByDescending(a=>a.Node.SentBytes)
                : appGroups.OrderBy(a=>a.Node.UpRateBytes).ThenBy(a=>a.Node.SentBytes),
            "Country"=>input.SortDescending
                ? appGroups.OrderByDescending(a=>a.Node.Country,StringComparer.OrdinalIgnoreCase)
                : appGroups.OrderBy(a=>a.Node.Country,StringComparer.OrdinalIgnoreCase),
            "Rules"=>input.SortDescending
                ? appGroups.OrderByDescending(a=>a.Node.Rules.HasDirectRule || a.Node.Rules.HasInheritedRule).ThenByDescending(a=>a.Node.DownRateBytes+a.Node.UpRateBytes)
                : appGroups.OrderBy(a=>a.Node.Rules.HasDirectRule || a.Node.Rules.HasInheritedRule).ThenBy(a=>a.Node.DisplayName,StringComparer.CurrentCultureIgnoreCase),
            _=>input.SortDescending
                ? appGroups.OrderByDescending(a=>a.Node.DownRateBytes+a.Node.UpRateBytes).ThenByDescending(a=>a.Node.LastSeen)
                : appGroups.OrderBy(a=>a.Node.DownRateBytes+a.Node.UpRateBytes).ThenBy(a=>a.Node.DisplayName,StringComparer.CurrentCultureIgnoreCase)
        };

        var result=new List<ActivityNodeSnapshot>();
        foreach(var app in sortedApps.ThenBy(a=>a.Node.DisplayName,StringComparer.CurrentCultureIgnoreCase))
        {
            result.Add(app.Node);
            if(!app.Node.IsExpanded) continue;
            foreach(var proc in app.Procs)
            {
                result.Add(proc.Node);
                if(!proc.Node.IsExpanded) continue;
                result.AddRange(proc.Children);
            }
        }
        return result;
    }
}
