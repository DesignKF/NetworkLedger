using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace NetworkLedger;

static class NetworkToolsRunner
{
    static readonly HttpClient Http=CreateHttp();
    static HttpClient CreateHttp()
    {
        var c=new HttpClient(new SocketsHttpHandler{AllowAutoRedirect=true,UseCookies=false,ConnectTimeout=TimeSpan.FromSeconds(10)}){Timeout=TimeSpan.FromSeconds(15)};
        c.DefaultRequestHeaders.UserAgent.ParseAdd("NetworkLedger/"+Releases.Current);
        return c;
    }

    public static List<AdapterIpDetail> GetAdapters()
    {
        var list=new List<AdapterIpDetail>();
        foreach(var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if(ni.NetworkInterfaceType==NetworkInterfaceType.Loopback) continue;
            IPInterfaceProperties? props=null;
            try{props=ni.GetIPProperties();}catch{continue;}
            var v4=props.UnicastAddresses.Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork).ToArray();
            var v6=props.UnicastAddresses.Where(a=>a.Address.AddressFamily==AddressFamily.InterNetworkV6).ToArray();
            var gw=props.GatewayAddresses.Select(g=>g.Address.ToString()).ToArray();
            var dns=props.DnsAddresses.Where(d=>!IPAddress.IsLoopback(d) && !d.IsIPv6SiteLocal).Select(d=>d.ToString()).ToArray();
            IPv4InterfaceProperties? v4Props=null;
            try{if(ni.Supports(NetworkInterfaceComponent.IPv4)) v4Props=props.GetIPv4Properties();}catch{}
            var dhcp=props.DhcpServerAddresses.Select(d=>d.ToString()).ToArray();
            string mac="";
            try
            {
                var bytes=ni.GetPhysicalAddress().GetAddressBytes();
                if(bytes.Length>0) mac=string.Join(":",bytes.Select(b=>b.ToString("X2")));
            }
            catch{}
            string speed=ni.Speed>0?ni.Speed>=1_000_000_000?$"{ni.Speed/1_000_000_000d:0.##} Gbps":$"{ni.Speed/1_000_000d:0.##} Mbps":"—";
            list.Add(new(
                ni.Id,
                ni.Name,
                ni.Description,
                ni.NetworkInterfaceType.ToString(),
                ni.OperationalStatus.ToString(),
                mac==""?"—":mac,
                speed,
                v4.Length==0?"—":string.Join(", ",v4.Select(a=>a.Address.ToString())),
                v4.Length==0?"—":string.Join(", ",v4.Select(a=>a.IPv4Mask.ToString())),
                gw.Length==0?"—":string.Join(", ",gw),
                v4Props==null?"Unknown":v4Props.IsDhcpEnabled?"Enabled (Automatic)":"Static",
                dhcp.Length==0?"—":string.Join(", ",dhcp),
                dns.Length==0?"Automatic / None":string.Join(", ",dns),
                v6.Length==0?"—":string.Join(", ",v6.Select(a=>a.Address.ToString())),
                ni.Supports(NetworkInterfaceComponent.IPv4)));
        }
        return list.OrderByDescending(a=>a.Status=="Up").ThenByDescending(a=>a.Gateways!="—").ThenBy(a=>a.Name,StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string? DefaultSystemDnsIpv4()
    {
        foreach(var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if(ni.OperationalStatus!=OperationalStatus.Up || ni.NetworkInterfaceType==NetworkInterfaceType.Loopback) continue;
            try
            {
                foreach(var d in ni.GetIPProperties().DnsAddresses)
                    if(d.AddressFamily==AddressFamily.InterNetwork && !IPAddress.IsLoopback(d))
                        return d.ToString();
            }
            catch{}
        }
        return null;
    }

    public static string? ActiveGatewayIpv4()
    {
        foreach(var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if(ni.OperationalStatus!=OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try
            {
                foreach(var gw in ni.GetIPProperties().GatewayAddresses)
                    if(gw.Address.AddressFamily==AddressFamily.InterNetwork && !IPAddress.IsLoopback(gw.Address))
                        return gw.Address.ToString();
            }
            catch{}
        }
        return null;
    }

    public static async Task<string> FetchPublicIpAsync(CancellationToken ct)
    {
        foreach(var url in new[]{"https://api.ipify.org","https://ipv4.icanhazip.com"})
        {
            try
            {
                using var reqCts=CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(6));
                var text=(await Http.GetStringAsync(url,reqCts.Token).ConfigureAwait(false)).Trim();
                if(IPAddress.TryParse(text,out _)) return text;
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch{}
        }
        return "Unavailable";
    }

    public static async Task<DnsBenchmarkRow> ProbeDnsServerAsync(DnsPreset preset,string probeDomain,CancellationToken ct)
    {
        if(!IPAddress.TryParse(preset.Primary,out var ip))
            return new(preset,null,false,"Invalid IP",false);
        var samples=new List<double>(3);
        string lastError="Timed out";
        ushort baseId=(ushort)(Random.Shared.Next(100,60000));
        for(int attempt=0;attempt<3;attempt++)
        {
            ct.ThrowIfCancellationRequested();
            ushort tx=(ushort)(baseId+attempt);
            byte[] query=DnsWireClient.BuildQuery(probeDomain,DnsQType.A,tx);
            try
            {
                using var udp=new UdpClient(ip.AddressFamily);
                udp.Connect(ip,53);
                using var tmo=CancellationTokenSource.CreateLinkedTokenSource(ct);
                tmo.CancelAfter(1500);
                var sw=Stopwatch.StartNew();
                await udp.SendAsync(query,tmo.Token).ConfigureAwait(false);
                var res=await udp.ReceiveAsync(tmo.Token).ConfigureAwait(false);
                sw.Stop();
                DnsWireClient.ParseResponse(res.Buffer,tx);
                samples.Add(sw.Elapsed.TotalMilliseconds);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception ex){lastError=ex is OperationCanceledException?"Timed out":ex.Message;}
        }
        if(samples.Count==0) return new(preset,null,false,lastError,false);
        samples.Sort();
        double median=samples[samples.Count/2];
        return new(preset,Math.Round(median,1),true,$"{median:F0} ms ({samples.Count}/3)",false);
    }

    public static async Task<List<DnsBenchmarkRow>> BenchmarkDnsAsync(IReadOnlyList<DnsPreset> presets,Action<DnsBenchmarkRow>? onOne,CancellationToken ct)
    {
        using var gate=new SemaphoreSlim(4);
        var tasks=presets.Select(async p=>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var row=await ProbeDnsServerAsync(p,"cloudflare.com",ct).ConfigureAwait(false);
                onOne?.Invoke(row);
                return row;
            }
            finally{gate.Release();}
        }).ToArray();
        var results=await Task.WhenAll(tasks).ConfigureAwait(false);
        return NetworkTools.RankDnsBenchmarks(results);
    }

    public static async Task<(bool Ok,string Output)> RunCommandAsync(string exe,IReadOnlyList<string> args,CancellationToken ct,int timeoutMs=25000)
    {
        var path=Path.IsPathRooted(exe)?exe:Path.Combine(Environment.SystemDirectory,exe);
        var psi=new ProcessStartInfo(path)
        {
            UseShellExecute=false,
            CreateNoWindow=true,
            RedirectStandardOutput=true,
            RedirectStandardError=true
        };
        foreach(var a in args) psi.ArgumentList.Add(a);
        using var proc=Process.Start(psi)??throw new IOException($"Could not start {exe}.");
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var stdoutTask=proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask=proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            try{proc.Kill(true);}catch{}
            throw;
        }
        var output=(await stdoutTask.ConfigureAwait(false)).Trim();
        var err=(await stderrTask.ConfigureAwait(false)).Trim();
        var combined=string.IsNullOrEmpty(err)?output:string.IsNullOrEmpty(output)?err:output+"\n"+err;
        return (proc.ExitCode==0,combined);
    }

    public static async Task<string> ApplyDnsAsync(string adapterName,string primary,string? secondary,CancellationToken ct)
    {
        if(!NetworkTools.ValidIPv4(primary)) throw new ArgumentException("Primary DNS must be a valid IPv4 address.");
        if(!string.IsNullOrWhiteSpace(secondary) && !NetworkTools.ValidIPv4(secondary))
            throw new ArgumentException("Secondary DNS must be a valid IPv4 address.");
        var (ok1,out1)=await RunCommandAsync("netsh.exe",
            ["interface","ipv4","set","dnsservers",$"name={adapterName}","source=static",$"address={primary.Trim()}","register=primary","validate=no"],ct).ConfigureAwait(false);
        if(!ok1) throw new InvalidOperationException(out1==""?"Failed to set primary DNS (Administrator required).":out1);
        var msg=$"Primary DNS set to {primary.Trim()} on {adapterName}.";
        if(!string.IsNullOrWhiteSpace(secondary))
        {
            var (ok2,out2)=await RunCommandAsync("netsh.exe",
                ["interface","ipv4","add","dnsservers",$"name={adapterName}",$"address={secondary.Trim()}","index=2","validate=no"],ct).ConfigureAwait(false);
            if(!ok2) throw new InvalidOperationException(out2==""?"Primary set, but secondary DNS failed.":out2);
            msg=$"DNS set to {primary.Trim()} / {secondary.Trim()} on {adapterName}.";
        }
        await RunCommandAsync("ipconfig.exe",["/flushdns"],ct).ConfigureAwait(false);
        return msg;
    }

    public static async Task<string> ResetDnsDhcpAsync(string adapterName,CancellationToken ct)
    {
        var (ok,output)=await RunCommandAsync("netsh.exe",["interface","ipv4","set","dnsservers",$"name={adapterName}","source=dhcp"],ct).ConfigureAwait(false);
        if(!ok) throw new InvalidOperationException(output==""?"Failed to restore automatic DNS (Administrator required).":output);
        await RunCommandAsync("ipconfig.exe",["/flushdns"],ct).ConfigureAwait(false);
        return $"DNS on {adapterName} restored to Automatic (DHCP).";
    }

    public static async Task<string> AutoFixConnectivityAsync(string? adapterName,IProgress<string> log,CancellationToken ct)
    {
        log.Report("Step 1/5 · Flushing Windows DNS resolver cache…");
        var (_,dnsOut)=await RunCommandAsync("ipconfig.exe",["/flushdns"],ct).ConfigureAwait(false);
        log.Report("  "+FirstLineOr(dnsOut,"DNS cache flushed."));

        log.Report("Step 2/5 · Clearing stale ARP neighbor entries…");
        var (arpOk,arpOut)=await RunCommandAsync("arp.exe",["-d","*"],ct).ConfigureAwait(false);
        log.Report("  "+(arpOk?"ARP cache cleared.":FirstLineOr(arpOut,"Skipped (requires Administrator or already empty).")));

        log.Report("Step 3/5 · Renewing IP / DHCP lease…");
        var (_,relOut)=await RunCommandAsync("ipconfig.exe",["/release"],ct,20000).ConfigureAwait(false);
        var (renOk,renOut)=await RunCommandAsync("ipconfig.exe",["/renew"],ct,30000).ConfigureAwait(false);
        log.Report("  "+(renOk?"DHCP lease renewed.":FirstLineOr(renOut,"Could not renew DHCP lease (static IP or disconnected).")));

        log.Report("Step 4/5 · Testing default gateway & internet reachability…");
        string? gw=ActiveGatewayIpv4();
        string gwResult=gw==null?"No IPv4 gateway found":await PingQuickTextAsync(gw,ct).ConfigureAwait(false);
        string netResult=await PingQuickTextAsync("1.1.1.1",ct).ConfigureAwait(false);
        log.Report($"  Gateway ({gw??"none"}): {gwResult}");
        log.Report($"  Internet (1.1.1.1): {netResult}");

        log.Report("Step 5/5 · Verifying DNS name resolution…");
        string dnsTest;
        try
        {
            var ips=await Dns.GetHostAddressesAsync("cloudflare.com",ct).ConfigureAwait(false);
            dnsTest=ips.Length>0?$"OK ({ips[0]})":"No addresses returned";
        }
        catch(Exception ex){dnsTest="Failed ("+ex.Message+")";}
        log.Report("  cloudflare.com: "+dnsTest);

        if(gw==null || (!gwResult.EndsWith("ms") && !netResult.EndsWith("ms")))
        {
            if(!string.IsNullOrWhiteSpace(adapterName))
                return "Auto-fix completed, but gateway is still unreachable. Try Restart Adapter or check your Wi-Fi / cable.";
        }
        return $"Connectivity check finished — Gateway: {gwResult} · Internet: {netResult} · DNS: {dnsTest}";
    }

    static string FirstLineOr(string text,string fallback)
    {
        if(string.IsNullOrWhiteSpace(text)) return fallback;
        return text.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim()??fallback;
    }

    static async Task<string> PingQuickTextAsync(string host,CancellationToken ct)
    {
        try
        {
            using var p=new Ping();
            using var reg=ct.Register(()=>p.SendAsyncCancel());
            var r=await p.SendPingAsync(host,1800).ConfigureAwait(false);
            return r.Status==IPStatus.Success?$"{r.RoundtripTime} ms":r.Status.ToString();
        }
        catch(Exception ex){return ex.Message;}
    }

    // ---- File Sharing Troubleshooter & Auto-Fixer ----
    static readonly (string Svc,string Title,string Desc)[] SharingServices=[
        ("FDResPub","Function Discovery Resource Publication","Makes this PC visible in Network Explorer to other PCs"),
        ("fdPHost","Function Discovery Provider Host","Discovers other computers, NAS boxes, and printers on your LAN"),
        ("SSDPSRV","SSDP Discovery","UPnP/SSDP discovery for home routers, media servers, and printers"),
        ("LanmanServer","Server (SMB File Sharing)","Shares folders and printers from this PC over \\\\computer"),
        ("LanmanWorkstation","Workstation (SMB Client)","Connects to shared folders on other Windows PCs and NAS devices")
    ];

    const uint ScmConnect=0x0001,ScmAll=0xF003F,SvcQueryConfig=0x0001,SvcChangeConfig=0x0002,SvcQueryStatus=0x0004,SvcStart=0x0010,SvcStop=0x0020;
    const uint SvcAutoStart=2,SvcNoChange=0xFFFFFFFF;
    [StructLayout(LayoutKind.Sequential)] struct SVC_STATUS { public int dwServiceType,dwCurrentState,dwControlsAccepted,dwWin32ExitCode,dwServiceSpecificExitCode,dwCheckPoint,dwWaitHint; }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern nint OpenSCManagerW(string? m,string? d,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern nint OpenServiceW(nint scm,string name,uint access);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool QueryServiceStatus(nint svc,out SVC_STATUS st);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool StartServiceW(nint svc,uint argc,nint argv);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool ControlService(nint svc,uint ctrl,out SVC_STATUS st);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool ChangeServiceConfigW(nint svc,uint type,uint start,uint err,string? bin,string? grp,nint tag,string? dep,string? acc,string? pwd,string? disp);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool CloseServiceHandle(nint h);

    static (bool Exists,bool Running) QueryService(string name)
    {
        if(!OperatingSystem.IsWindows()) return (false,false);
        nint scm=OpenSCManagerW(null,null,ScmConnect);
        if(scm==0) return (false,false);
        try
        {
            nint svc=OpenServiceW(scm,name,SvcQueryStatus);
            if(svc==0) return (false,false);
            try
            {
                return QueryServiceStatus(svc,out var st)?(true,st.dwCurrentState==4):(true,false);
            }
            finally{CloseServiceHandle(svc);}
        }
        finally{CloseServiceHandle(scm);}
    }

    static void EnsureServiceAutoAndRunning(string name)
    {
        nint scm=OpenSCManagerW(null,null,ScmAll);
        if(scm==0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            nint svc=OpenServiceW(scm,name,SvcChangeConfig|SvcQueryStatus|SvcStart);
            if(svc==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if(!ChangeServiceConfigW(svc,SvcNoChange,SvcAutoStart,SvcNoChange,null,null,0,null,null,null,null))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if(QueryServiceStatus(svc,out var st) && st.dwCurrentState!=4)
                {
                    if(!StartServiceW(svc,0,0))
                    {
                        int err=Marshal.GetLastWin32Error();
                        if(err!=1056) throw new Win32Exception(err);
                    }
                }
            }
            finally{CloseServiceHandle(svc);}
        }
        finally{CloseServiceHandle(scm);}
    }

    static void RestartWindowsService(string name)
    {
        nint scm=OpenSCManagerW(null,null,ScmConnect);
        if(scm==0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            nint svc=OpenServiceW(scm,name,SvcStop|SvcQueryStatus|SvcStart);
            if(svc==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                ControlService(svc,1,out _);
                for(int i=0;i<25;i++)
                {
                    if(QueryServiceStatus(svc,out var st) && st.dwCurrentState==1) break;
                    Thread.Sleep(200);
                }
                if(!StartServiceW(svc,0,0))
                {
                    int err=Marshal.GetLastWin32Error();
                    if(err!=1056) throw new Win32Exception(err);
                }
            }
            finally{CloseServiceHandle(svc);}
        }
        finally{CloseServiceHandle(scm);}
    }

    public static async Task<(List<SharingCheckItem> Checks,List<ShareEntry> Shares)> DiagnoseFileSharingAsync(CancellationToken ct,bool profileAndFirewallOnly=false)
    {
        var checks=new List<SharingCheckItem>();
        try
        {
            // Encode the network name so localized names round-trip through Windows PowerShell.
            const string profiles="""
                $ErrorActionPreference='Stop'
                Get-NetConnectionProfile | ForEach-Object {
                    $id=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($_.Name))
                    "$($_.InterfaceIndex)|$id|$($_.NetworkCategory)"
                }
                """;
            var (ok,output)=await RunCommandAsync(PowerShell,["-NoProfile","-NonInteractive","-Command",profiles],ct,15000);
            if(!ok || output.Length==0)throw new IOException(output.Length==0?"No active network profile found.":output);
            foreach(var line in output.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                var fields=line.Split('|');
                if(fields.Length!=3 || !int.TryParse(fields[0],out int index))throw new IOException("Unexpected Windows network profile response.");
                var name=Encoding.UTF8.GetString(Convert.FromBase64String(fields[1]));
                bool isPublic=fields[2]=="Public";
                checks.Add(new($"profile:{index}:{fields[1]}",$"Active Network Profile · {name} ({index})",
                    isPublic?ShareHealthSeverity.Issue:ShareHealthSeverity.Ok,
                    isPublic?"Public. Only switch to Private on a trusted network for sharing.":"Current profile: "+fields[2],isPublic));
            }
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            checks.Add(new("profile_error","Active Network Profile",ShareHealthSeverity.Warning,ex.Message,false));
        }
        await Task.Run(()=>
        {
            try
            {
                dynamic policy=Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2",true)!)!;
                // Firewall groups check
                bool hasDiscovery=false,enabledDiscovery=false,hasFileSharing=false,enabledFileSharing=false;
                foreach(dynamic rule in policy.Rules)
                {
                    ct.ThrowIfCancellationRequested();
                    string grp=(string?)rule.Grouping ?? "";
                    string name=(string?)rule.Name ?? "";
                    bool enabled=(bool)rule.Enabled;
                    if(grp.Contains("Network Discovery",StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("Network Discovery",StringComparison.OrdinalIgnoreCase))
                    {
                        hasDiscovery=true;
                        if(enabled) enabledDiscovery=true;
                    }
                    if(grp.Contains("File and Printer Sharing",StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("File and Printer Sharing",StringComparison.OrdinalIgnoreCase))
                    {
                        hasFileSharing=true;
                        if(enabled) enabledFileSharing=true;
                    }
                }
                checks.Add(new("fw_discovery","Firewall: Network Discovery",
                    enabledDiscovery?ShareHealthSeverity.Ok:ShareHealthSeverity.Issue,
                    enabledDiscovery?"Network Discovery rules are enabled in Windows Firewall."
                        :hasDiscovery?"Network Discovery firewall rules exist but are disabled.":"Network Discovery rules need enabling.",
                    !enabledDiscovery));
                checks.Add(new("fw_fileshare","Firewall: File & Printer Sharing (SMB 445)",
                    enabledFileSharing?ShareHealthSeverity.Ok:ShareHealthSeverity.Issue,
                    enabledFileSharing?"File and Printer Sharing firewall rules are enabled."
                        :hasFileSharing?"File and Printer Sharing rules are disabled in Windows Firewall.":"File and Printer Sharing rules need enabling.",
                    !enabledFileSharing));
            }
            catch(Exception ex)
            {
                checks.Add(new("fw_error","Windows Firewall & Network Profile",ShareHealthSeverity.Warning,ex.Message,false));
            }
            if(profileAndFirewallOnly) return;
            foreach(var (svc,title,desc) in SharingServices)
            {
                var (exists,running)=QueryService(svc);
                checks.Add(new("svc:"+svc,title,
                    running?ShareHealthSeverity.Ok:exists?ShareHealthSeverity.Issue:ShareHealthSeverity.Warning,
                    running?$"Running · {desc}":exists?$"Stopped (preventing discovery/sharing) · {desc}":"Service missing on this edition",
                    exists && !running));
            }
            // SMBv2 registry check
            try
            {
                var smb2=Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters","SMB2",1);
                bool smbOk=smb2 is not 0;
                checks.Add(new("smb2","SMB 2/3 Protocol",
                    smbOk?ShareHealthSeverity.Ok:ShareHealthSeverity.Issue,
                    smbOk?"SMB 2/3 modern file sharing protocol is enabled.":"SMB 2/3 was explicitly disabled in the registry (SMB2=0).",
                    !smbOk));
            }
            catch(Exception ex)
            {
                checks.Add(new("smb2","SMB 2/3 Protocol",ShareHealthSeverity.Warning,ex.Message,false));
            }
        },ct).ConfigureAwait(false);

        if(profileAndFirewallOnly) return (checks,[]);
        List<ShareEntry> shares=[];
        try
        {
            var (ok,raw)=await RunCommandAsync("net.exe",["share"],ct).ConfigureAwait(false);
            if(ok) shares=NetworkTools.ParseNetShare(raw);
        }
        catch{}
        return (checks,shares);
    }

    static string PowerShell=>Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");

    public static async Task<string> FixSharingIssueAsync(string key,CancellationToken ct)
    {
        if(key.StartsWith("profile:",StringComparison.Ordinal))
        {
            var parts=key.Split(':');
            if(parts.Length!=3 || !int.TryParse(parts[1],out int index) || index<1)throw new ArgumentException("Invalid interface.");
            var encoded=Convert.ToBase64String(Convert.FromBase64String(parts[2]));
            string command=$$"""
                $ErrorActionPreference='Stop'
                $name=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{encoded}}'))
                $match=@(Get-NetConnectionProfile -InterfaceIndex {{index}} | Where-Object { $_.Name -ceq $name -and $_.NetworkCategory -eq 'Public' })
                if($match.Count -ne 1){throw 'Network changed. Scan again.'}
                $match[0] | Set-NetConnectionProfile -NetworkCategory Private -ErrorAction Stop
                """;
            var (ok,output)=await RunCommandAsync(PowerShell,["-NoProfile","-NonInteractive","-Command",command],ct,15000);
            if(!ok)throw new InvalidOperationException(output==""?"Could not change profile. Check administrator rights or network policy.":output);
            return "Requested Private profile.";
        }
        if(key=="fw_discovery")
        {
            var (ok,output)=await RunCommandAsync("netsh.exe",["advfirewall","firewall","set","rule","group=Network Discovery","new","enable=Yes"],ct).ConfigureAwait(false);
            if(!ok) throw new InvalidOperationException(output==""?"Failed enabling Network Discovery firewall rules.":output);
            return "Enabled Windows Firewall Network Discovery rules.";
        }
        if(key=="fw_fileshare")
        {
            var (ok,output)=await RunCommandAsync("netsh.exe",["advfirewall","firewall","set","rule","group=File and Printer Sharing","new","enable=Yes"],ct).ConfigureAwait(false);
            if(!ok) throw new InvalidOperationException(output==""?"Failed enabling File & Printer Sharing firewall rules.":output);
            return "Enabled Windows Firewall File and Printer Sharing rules.";
        }
        if(key.StartsWith("svc:",StringComparison.Ordinal))
        {
            var svc=key[4..];
            await Task.Run(()=>EnsureServiceAutoAndRunning(svc),ct).ConfigureAwait(false);
            return $"Started {svc} and set startup type to Automatic.";
        }
        if(key=="smb2")
        {
            using var rk=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters",true)
                ??throw new InvalidOperationException("LanmanServer registry key not found.");
            rk.SetValue("SMB2",1,RegistryValueKind.DWord);
            return "Re-enabled SMB 2/3 protocol (a reboot may be required if it was disabled).";
        }
        throw new ArgumentException("Unknown sharing issue key.");
    }

    // ---- Network Printer Helper ----
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct PRINTER_INFO_2
    {
        public string? pServerName,pPrinterName,pShareName,pPortName,pDriverName,pComment,pLocation;
        public nint pDevMode;
        public string? pSepFile,pPrintProcessor,pDatatype,pParameters;
        public nint pSecurityDescriptor;
        public uint Attributes,Priority,DefaultPriority,StartTime,UntilTime,Status,cJobs,AveragePPM;
    }

    [DllImport("winspool.drv",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool EnumPrintersW(uint flags,string? name,uint level,nint pPrinterEnum,uint cbBuf,out uint pcbNeeded,out uint pcReturned);

    public static List<PrinterEntry> GetPrinters()
    {
        var result=new List<PrinterEntry>();
        if(!OperatingSystem.IsWindows()) return result;
        const uint flags=0x00000002 | 0x00000004; // PRINTER_ENUM_LOCAL | PRINTER_ENUM_CONNECTIONS
        EnumPrintersW(flags,null,2,0,0,out uint needed,out _);
        if(needed==0) return result;
        nint buf=Marshal.AllocHGlobal((int)needed);
        try
        {
            if(!EnumPrintersW(flags,null,2,buf,needed,out _,out uint count)) return result;
            int step=Marshal.SizeOf<PRINTER_INFO_2>();
            for(int i=0;i<count;i++)
            {
                var info=Marshal.PtrToStructure<PRINTER_INFO_2>(buf+i*step);
                string port=info.pPortName??"";
                string status=NetworkTools.FormatPrinterStatus(info.Status,info.Attributes);
                string? host=NetworkTools.ExtractHostFromPrinterPort(port);
                bool isNet=(info.Attributes & 0x00000010)!=0 || host!=null ||
                    port.StartsWith("WSD-",StringComparison.OrdinalIgnoreCase) ||
                    port.StartsWith(@"\\",StringComparison.Ordinal);
                bool hasIssue=info.Status!=0 && (info.Status & ~0x00000400u)!=0 || (info.Attributes & 0x00000400)!=0 || info.cJobs>0;
                result.Add(new(info.pPrinterName??"Printer",port,info.pDriverName??"",status,(int)info.cJobs,isNet,hasIssue,host));
            }
        }
        finally{Marshal.FreeHGlobal(buf);}
        return result.OrderByDescending(p=>p.IsNetwork).ThenBy(p=>p.Name,StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static Task RestartPrintSpoolerAsync(CancellationToken ct)=>Task.Run(()=>RestartWindowsService("Spooler"),ct);

    public static async Task<int> ClearPrintQueueAsync(CancellationToken ct)
    {
        int removed=0;
        await Task.Run(()=>
        {
            nint scm=OpenSCManagerW(null,null,ScmConnect);
            if(scm==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                nint svc=OpenServiceW(scm,"Spooler",SvcStop|SvcQueryStatus|SvcStart);
                if(svc==0) throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    ControlService(svc,1,out _);
                    for(int i=0;i<25;i++)
                    {
                        if(QueryServiceStatus(svc,out var st) && st.dwCurrentState==1) break;
                        Thread.Sleep(200);
                    }
                    string spoolDir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"System32","spool","PRINTERS");
                    if(Directory.Exists(spoolDir))
                    {
                        foreach(var file in Directory.GetFiles(spoolDir))
                        {
                            try{File.Delete(file);removed++;}catch{}
                        }
                    }
                    StartServiceW(svc,0,0);
                }
                finally{CloseServiceHandle(svc);}
            }
            finally{CloseServiceHandle(scm);}
        },ct).ConfigureAwait(false);
        return removed;
    }

    // ---- Ping, Traceroute, Ports, DNS, WHOIS, Wi-Fi, MTU ----
    public static async Task RunPingLoopAsync(string target,int count,Func<PingRow,Task> onRow,CancellationToken ct)
    {
        if(!NetworkTools.ValidHostOrIp(target)) throw new ArgumentException("Enter a valid hostname or IP address.");
        int seq=0;
        while(count<=0 || seq<count)
        {
            ct.ThrowIfCancellationRequested();
            seq++;
            PingRow row;
            try
            {
                using var ping=new Ping();
                using var reg=ct.Register(()=>ping.SendAsyncCancel());
                var reply=await ping.SendPingAsync(target.Trim(),2000).ConfigureAwait(false);
                row=reply.Status==IPStatus.Success
                    ?new(seq,reply.Address?.ToString()??target,reply.RoundtripTime,reply.Options?.Ttl,"Reply OK")
                    :new(seq,reply.Address?.ToString()??target,null,null,reply.Status.ToString());
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception ex){row=new(seq,target,null,null,ex.InnerException?.Message??ex.Message);}
            await onRow(row).ConfigureAwait(false);
            if(count>0 && seq>=count) break;
            await Task.Delay(1000,ct).ConfigureAwait(false);
        }
    }

    public static async Task RunTracerouteAsync(string target,int maxHops,Func<TraceHop,Task> onHop,CancellationToken ct)
    {
        if(!NetworkTools.ValidHostOrIp(target)) throw new ArgumentException("Enter a valid hostname or IP address.");
        IPAddress destIp;
        if(!IPAddress.TryParse(target.Trim(),out destIp!))
        {
            var resolved=await Dns.GetHostAddressesAsync(target.Trim(),ct).ConfigureAwait(false);
            destIp=resolved.FirstOrDefault(a=>a.AddressFamily==AddressFamily.InterNetwork)??resolved.FirstOrDefault()
                ??throw new IOException("Could not resolve host address.");
        }
        byte[] payload="NetworkLedgerTrace0123456789abcd"u8.ToArray();
        for(int ttl=1;ttl<=maxHops;ttl++)
        {
            ct.ThrowIfCancellationRequested();
            int?[] rtts=new int?[3];
            IPAddress? hopIp=null;
            bool reached=false;
            for(int probe=0;probe<3;probe++)
            {
                try
                {
                    using var ping=new Ping();
                    using var reg=ct.Register(()=>ping.SendAsyncCancel());
                    var reply=await ping.SendPingAsync(destIp,1500,payload,new PingOptions(ttl,true)).ConfigureAwait(false);
                    if(reply.Status is IPStatus.Success or IPStatus.TtlExpired)
                    {
                        hopIp??=reply.Address;
                        rtts[probe]=(int)reply.RoundtripTime;
                        if(reply.Status==IPStatus.Success) reached=true;
                    }
                }
                catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
                catch{}
            }
            string addrStr=hopIp?.ToString()??"*";
            string hostName="—";
            if(hopIp!=null)
            {
                try
                {
                    using var rCts=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    rCts.CancelAfter(600);
                    var entry=await Dns.GetHostEntryAsync(hopIp.ToString(),rCts.Token).ConfigureAwait(false);
                    if(!string.IsNullOrWhiteSpace(entry.HostName)) hostName=entry.HostName;
                }
                catch{}
            }
            var valid=rtts.Where(x=>x.HasValue).Select(x=>x!.Value).ToArray();
            double? avg=valid.Length>0?Math.Round(valid.Average(),1):null;
            string status=reached?"Destination reached":valid.Length>0?"Transit hop":"Request timed out";
            await onHop(new(ttl,addrStr,hostName,rtts[0],rtts[1],rtts[2],avg,status)).ConfigureAwait(false);
            if(reached) break;
        }
    }

    public static async Task<List<PortCheckRow>> CheckPortsAsync(string host,IReadOnlyList<int> ports,CancellationToken ct)
    {
        if(!NetworkTools.ValidHostOrIp(host)) throw new ArgumentException("Enter a valid hostname or IP address.");
        if(ports.Count==0) throw new ArgumentException("Enter at least one valid port (1–65535).");
        using var gate=new SemaphoreSlim(12);
        var tasks=ports.Select(async port=>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var client=new TcpClient();
                using var tmo=CancellationTokenSource.CreateLinkedTokenSource(ct);
                tmo.CancelAfter(2200);
                var sw=Stopwatch.StartNew();
                try
                {
                    await client.ConnectAsync(host.Trim(),port,tmo.Token).ConfigureAwait(false);
                    sw.Stop();
                    return new PortCheckRow(port,NetworkTools.WellKnownPortName(port),true,Math.Round(sw.Elapsed.TotalMilliseconds,1),"Open / Reachable");
                }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested)
                {
                    return new PortCheckRow(port,NetworkTools.WellKnownPortName(port),false,null,"Timed out / Filtered");
                }
                catch(SocketException se)
                {
                    return new PortCheckRow(port,NetworkTools.WellKnownPortName(port),false,null,se.SocketErrorCode==SocketError.ConnectionRefused?"Closed (Refused)":se.SocketErrorCode.ToString());
                }
            }
            finally{gate.Release();}
        }).ToArray();
        return (await Task.WhenAll(tasks).ConfigureAwait(false)).OrderBy(r=>r.Port).ToList();
    }

    public static async Task<DnsLookupResult> LookupDnsAsync(string query,DnsQType qtype,string? serverIp,CancellationToken ct)
    {
        if(!NetworkTools.ValidHostOrIp(query)) throw new ArgumentException("Enter a valid domain name or IP address.");
        string resolver=string.IsNullOrWhiteSpace(serverIp)?(DefaultSystemDnsIpv4()??"1.1.1.1"):serverIp.Trim();
        if(!IPAddress.TryParse(resolver,out var srv)) throw new ArgumentException("Invalid DNS server IP.");
        DnsQType[] typesToQuery=qtype==DnsQType.ANY
            ?IPAddress.TryParse(query.Trim(),out _)?new[]{DnsQType.PTR}:new[]{DnsQType.A,DnsQType.AAAA,DnsQType.MX,DnsQType.TXT,DnsQType.NS,DnsQType.CNAME}
            :new[]{qtype};
        var sw=Stopwatch.StartNew();
        var all=new List<DnsAnswerRecord>();
        string lastCode="NOERROR";
        foreach(var qt in typesToQuery)
        {
            ushort tx=(ushort)Random.Shared.Next(1000,60000);
            byte[] req=DnsWireClient.BuildQuery(query,qt,tx);
            using var udp=new UdpClient(srv.AddressFamily);
            udp.Connect(srv,53);
            using var tmo=CancellationTokenSource.CreateLinkedTokenSource(ct);
            tmo.CancelAfter(2500);
            await udp.SendAsync(req,tmo.Token).ConfigureAwait(false);
            var res=await udp.ReceiveAsync(tmo.Token).ConfigureAwait(false);
            var (rc,recs)=DnsWireClient.ParseResponse(res.Buffer,tx);
            lastCode=rc;
            all.AddRange(recs);
        }
        sw.Stop();
        return new(query.Trim(),resolver,lastCode,Math.Round(sw.Elapsed.TotalMilliseconds,1),all);
    }

    public static async Task<WhoisResult> LookupWhoisAsync(string query,CancellationToken ct)
    {
        var clean=query.Trim();
        if(!NetworkTools.ValidHostOrIp(clean)) throw new ArgumentException("Enter a valid domain name or IP address.");
        bool isIp=IPAddress.TryParse(clean,out var ip);
        string resolvedIps="";
        string reverseDns="";
        try
        {
            if(isIp)
            {
                resolvedIps=ip!.ToString();
                var host=await Dns.GetHostEntryAsync(resolvedIps,ct).ConfigureAwait(false);
                reverseDns=host.HostName;
            }
            else
            {
                var addrs=await Dns.GetHostAddressesAsync(clean,ct).ConfigureAwait(false);
                resolvedIps=string.Join(", ",addrs.Take(6).Select(a=>a.ToString()));
                if(addrs.Length>0)
                {
                    try
                    {
                        var host=await Dns.GetHostEntryAsync(addrs[0].ToString(),ct).ConfigureAwait(false);
                        reverseDns=host.HostName;
                    }
                    catch{}
                }
            }
        }
        catch{}

        string rdapUrl=isIp?$"https://rdap.org/ip/{Uri.EscapeDataString(clean)}":$"https://rdap.org/domain/{Uri.EscapeDataString(clean)}";
        try
        {
            var json=await Http.GetStringAsync(rdapUrl,ct).ConfigureAwait(false);
            return NetworkTools.ParseRdapJson(json,clean,resolvedIps,reverseDns,"RDAP (rdap.org)");
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch{}

        // RFC 3912 TCP port 43 WHOIS fallback
        string ianaRaw=await QueryWhoisTcpAsync("whois.iana.org",clean,ct).ConfigureAwait(false);
        string? refer=null;
        foreach(var line in ianaRaw.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries))
        {
            if(line.StartsWith("refer:",StringComparison.OrdinalIgnoreCase))
            {
                refer=line[6..].Trim();
                break;
            }
        }
        string raw=ianaRaw;
        string src="whois.iana.org";
        if(!string.IsNullOrWhiteSpace(refer) && NetworkTools.ValidHostOrIp(refer))
        {
            raw=await QueryWhoisTcpAsync(refer,clean,ct).ConfigureAwait(false);
            src=refer;
        }
        return NetworkTools.ParseWhoisText(raw,clean,resolvedIps,reverseDns,"WHOIS ("+src+")");
    }

    static async Task<string> QueryWhoisTcpAsync(string server,string query,CancellationToken ct)
    {
        using var tcp=new TcpClient();
        using var tmo=CancellationTokenSource.CreateLinkedTokenSource(ct);
        tmo.CancelAfter(TimeSpan.FromSeconds(10));
        await tcp.ConnectAsync(server,43,tmo.Token).ConfigureAwait(false);
        await using var stream=tcp.GetStream();
        var req=Encoding.ASCII.GetBytes(query+"\r\n");
        await stream.WriteAsync(req,tmo.Token).ConfigureAwait(false);
        using var ms=new MemoryStream();
        await stream.CopyToAsync(ms,tmo.Token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static async Task<WifiStatus> GetWifiStatusAsync(CancellationToken ct)
    {
        var (ok,raw)=await RunCommandAsync("netsh.exe",["wlan","show","interfaces"],ct).ConfigureAwait(false);
        return ok?NetworkTools.ParseNetshWlan(raw):NetworkTools.ParseNetshWlan("");
    }

    public static async Task<string> ProbePathMtuAsync(string host,CancellationToken ct)
    {
        if(!NetworkTools.ValidHostOrIp(host)) throw new ArgumentException("Enter a valid hostname or IP address.");
        int[] payloads=[1472,1464,1452,1432,1400,1372,1252];
        var log=new List<string>();
        int? bestPayload=null;
        foreach(int size in payloads)
        {
            ct.ThrowIfCancellationRequested();
            byte[] buf=new byte[size];
            using var ping=new Ping();
            using var reg=ct.Register(()=>ping.SendAsyncCancel());
            var reply=await ping.SendPingAsync(host.Trim(),1800,buf,new PingOptions(64,true)).ConfigureAwait(false);
            int mtu=size+28;
            log.Add($"MTU {mtu} (payload {size}): {reply.Status}");
            if(reply.Status==IPStatus.Success && bestPayload==null) bestPayload=size;
        }
        return bestPayload is { } p
            ?$"Largest non-fragmented MTU to {host.Trim()}: {p+28} bytes (payload {p})\n"+string.Join("  ·  ",log)
            :$"Could not verify non-fragmented MTU to {host.Trim()} (ICMP blocked or unreachable).\n"+string.Join("  ·  ",log);
    }

    // ---- Helpers for Drop Recorder, Nearby Diagnostics, and Latency Under Load ----
    public static async Task<(bool Ok,long? Ms,string Status)> PingOnceDetailedAsync(string host,int timeoutMs,CancellationToken ct)
    {
        if(!NetworkTools.ValidHostOrIp(host)) return (false,null,"Invalid host");
        try
        {
            using var ping=new Ping();
            using var reg=ct.Register(()=>ping.SendAsyncCancel());
            var reply=await ping.SendPingAsync(host.Trim(),timeoutMs).ConfigureAwait(false);
            return reply.Status==IPStatus.Success
                ?(true,reply.RoundtripTime,"OK")
                :(false,null,reply.Status.ToString());
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception ex){return (false,null,ex.InnerException?.Message??ex.Message);}
    }

    public static async Task<(bool Ok,int? Ms,string Status)> ProbeDnsResolveAsync(string domain,CancellationToken ct)
    {
        if(!NetworkTools.ValidHostOrIp(domain)) return (false,null,"Invalid domain");
        string? resolver=DefaultSystemDnsIpv4();
        var sw=Stopwatch.StartNew();
        if(!string.IsNullOrWhiteSpace(resolver) && IPAddress.TryParse(resolver,out var srv))
        {
            try
            {
                ushort tx=(ushort)Random.Shared.Next(1000,60000);
                byte[] req=DnsWireClient.BuildQuery(domain.Trim(),DnsQType.A,tx);
                using var udp=new UdpClient(srv.AddressFamily);
                udp.Connect(srv,53);
                using var tmo=CancellationTokenSource.CreateLinkedTokenSource(ct);
                tmo.CancelAfter(1800);
                await udp.SendAsync(req,tmo.Token).ConfigureAwait(false);
                var res=await udp.ReceiveAsync(tmo.Token).ConfigureAwait(false);
                sw.Stop();
                var (rcode,recs)=DnsWireClient.ParseResponse(res.Buffer,tx);
                bool ok=rcode=="NOERROR" && recs.Count>0;
                return (ok,(int)Math.Round(sw.Elapsed.TotalMilliseconds),ok?$"OK ({recs[0].Value})":rcode);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch{}
        }
        try
        {
            sw.Restart();
            using var tmo=CancellationTokenSource.CreateLinkedTokenSource(ct);
            tmo.CancelAfter(2000);
            var ips=await Dns.GetHostAddressesAsync(domain.Trim(),tmo.Token).ConfigureAwait(false);
            sw.Stop();
            return ips.Length>0
                ?(true,(int)Math.Round(sw.Elapsed.TotalMilliseconds),$"OK ({ips[0]})")
                :(false,null,"No addresses");
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception ex){return (false,null,ex is OperationCanceledException?"Timed out":ex.Message);}
    }

    public static async Task<DropProbeInput> CaptureDropProbeAsync(string internetTarget,string dnsDomain,CancellationToken ct)
    {
        var available=GetAdapters();
        var adapter=available.FirstOrDefault(a=>a.Status=="Up" && a.Gateways!="—")??available.FirstOrDefault(a=>a.Status=="Up");
        string localIp=adapter?.Ipv4Addresses.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).FirstOrDefault(v=>NetworkTools.ValidIPv4(v))??"";
        string gwIp=adapter?.Gateways.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).FirstOrDefault(v=>NetworkTools.ValidIPv4(v))??ActiveGatewayIpv4()??"";
        WifiStatus wifi=NetworkTools.ParseNetshWlan("");
        if(adapter==null || adapter.Type.Contains("Wireless",StringComparison.OrdinalIgnoreCase) || adapter.Name.Contains("Wi-Fi",StringComparison.OrdinalIgnoreCase))
        {
            try{wifi=await GetWifiStatusAsync(ct).ConfigureAwait(false);}catch{}
        }

        var gwTask=string.IsNullOrWhiteSpace(gwIp)
            ?Task.FromResult((Ok:false,Ms:(long?)null,Status:"No gateway"))
            :PingOnceDetailedAsync(gwIp,1400,ct);
        var netTask=PingOnceDetailedAsync(internetTarget,1600,ct);
        var dnsTask=ProbeDnsResolveAsync(dnsDomain,ct);
        await Task.WhenAll(gwTask,netTask,dnsTask).ConfigureAwait(false);

        var gw=gwTask.Result;
        var net=netTask.Result;
        var dns=dnsTask.Result;
        return new(
            Timestamp:DateTimeOffset.Now,
            AdapterName:adapter?.Name??"None",
            AdapterStatus:adapter?.Status??"Down",
            LocalIp:localIp,
            GatewayIp:gwIp,
            WifiSsid:wifi.Connected?wifi.Ssid:"",
            WifiSignalPercent:wifi.Connected?wifi.SignalPercent:null,
            GatewayOk:gw.Ok,
            GatewayMs:gw.Ms is { } gm?(int)gm:null,
            GatewayStatus:gw.Status,
            InternetOk:net.Ok,
            InternetMs:net.Ms is { } nm?(int)nm:null,
            InternetStatus:net.Status,
            DnsOk:dns.Ok,
            DnsMs:dns.Ms,
            DnsStatus:dns.Status);
    }

    public static bool IsPrivateProfile(string id)
    {
        try
        {
            return Guid.TryParse(id,out var guid) && NetworkProfiles.ReadDetailed(perAdapter:true)
                .Any(p=>p.Adapter==guid && p.Category==1);
        }
        catch{return false;}
    }

    public static bool IsActiveConnectionMetered()
    {
        if(!OperatingSystem.IsWindows()) return false;
        try
        {
            var profile=Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
            var cost=profile?.GetConnectionCost();
            return cost==null || cost.NetworkCostType!=Windows.Networking.Connectivity.NetworkCostType.Unrestricted
                || cost.OverDataLimit || cost.ApproachingDataLimit || cost.Roaming;
        }
        catch{return true;}
    }

    public static async Task<double?> ProbeLatencyMsAsync(string target,CancellationToken ct)
    {
        var (ok,ms,_)=await PingOnceDetailedAsync(target,1500,ct).ConfigureAwait(false);
        return ok && ms is { } v?(double)v:null;
    }

    public static async Task<(long Bytes,double Seconds)> RunInternetDownloadLoadAsync(TimeSpan duration,long capBytes,CancellationToken ct)
    {
        long bytes=0;
        var sw=Stopwatch.StartNew();
        long reqBytes=Math.Clamp(capBytes,1_000_000,100_000_000);
        string url=$"https://speed.cloudflare.com/__down?bytes={reqBytes}";
        using var reqCts=CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(duration);
        try
        {
            using var client=CreateHttp();
            using var resp=await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,reqCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var stream=await resp.Content.ReadAsStreamAsync(reqCts.Token).ConfigureAwait(false);
            byte[] buf=new byte[65536];
            while(!reqCts.IsCancellationRequested && bytes<capBytes)
            {
                int n=await stream.ReadAsync(buf.AsMemory(0,(int)Math.Min(buf.Length,capBytes-bytes)),reqCts.Token).ConfigureAwait(false);
                if(n<=0) break;
                bytes+=n;
            }
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
        sw.Stop();
        return (bytes,Math.Max(0.1,sw.Elapsed.TotalSeconds));
    }

    public static async Task<(long Bytes,double Seconds)> RunInternetUploadLoadAsync(TimeSpan duration,long capBytes,CancellationToken ct)
    {
        long bytes=0;
        var sw=Stopwatch.StartNew();
        using var client=CreateHttp();
        client.MaxResponseContentBufferSize=16384;
        byte[] chunk=System.Buffers.ArrayPool<byte>.Shared.Rent(256*1024);
        Array.Fill(chunk,(byte)0x4E);
        using var reqCts=CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(duration);
        try
        {
            while(!reqCts.IsCancellationRequested && bytes<capBytes)
            {
                int size=(int)Math.Min(256*1024,capBytes-bytes);
                using var content=new ByteArrayContent(chunk,0,size);
                using var resp=await client.PostAsync("https://speed.cloudflare.com/__up",content,reqCts.Token).ConfigureAwait(false);
                if(!resp.IsSuccessStatusCode) break;
                bytes+=size;
            }
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
        finally{System.Buffers.ArrayPool<byte>.Shared.Return(chunk);}
        sw.Stop();
        return (bytes,Math.Max(0.1,sw.Elapsed.TotalSeconds));
    }
}
