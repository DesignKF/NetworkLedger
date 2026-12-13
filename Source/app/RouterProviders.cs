using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetworkLedger;

enum RouterProviderKind { HomeAssistant = 0, OpenWrt = 1, UniFi = 2, OpnSense = 3, MikroTik = 4 }

sealed record RouterCredentials(RouterProviderKind Kind,string BaseUrl,string Username="",string Secret="",string Site="default");

interface IRouterClient : IDisposable
{
    RouterProviderKind Kind { get; }
    string DisplayName { get; }
    Task<RouterSnapshot> Read();
    IDeviceInternet? ForClient(string networkKey,string mac);
}

static class RouterClientFactory
{
    public static Uri ValidateBaseUrl(string raw)
    {
        if (!Uri.TryCreate(raw.Trim().TrimEnd('/')+"/",UriKind.Absolute,out var uri) ||
            uri.UserInfo!="" || uri.Query!="" || uri.Fragment!="" ||
            (uri.Scheme!="https" && !(uri.Scheme=="http" && uri.IsLoopback)))
            throw new ArgumentException("Use an HTTPS router address (or HTTP on localhost).");
        return uri;
    }

    public static HttpClient CreateHttp(Uri baseUri,HttpMessageHandler? handler=null,TimeSpan? timeout=null) =>
        new(handler ?? new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false})
        {
            BaseAddress=baseUri,
            Timeout=timeout ?? TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize=16*1024*1024
        };

    public static IRouterClient Create(RouterCredentials creds,HttpMessageHandler? handler=null) => creds.Kind switch
    {
        RouterProviderKind.OpenWrt => new OpenWrtClient(creds.BaseUrl,creds.Username,creds.Secret,handler),
        RouterProviderKind.UniFi => new UniFiClient(creds.BaseUrl,creds.Username,creds.Secret,creds.Site,handler),
        RouterProviderKind.OpnSense => new OpnSenseClient(creds.BaseUrl,creds.Username,creds.Secret,handler),
        RouterProviderKind.MikroTik => new MikroTikClient(creds.BaseUrl,creds.Username,creds.Secret,handler),
        _ => new HomeAssistantClient(creds.BaseUrl,creds.Secret,handler)
    };
}

sealed class HomeAssistantClient : IRouterClient
{
    readonly RouterLink link;
    readonly HttpClient http;
    readonly Dictionary<string,HaDeviceState> perMac = new(StringComparer.OrdinalIgnoreCase);

    sealed class HaDeviceState
    {
        public string? UsageEntity,QuotaEntity,DownEntity,UpEntity;
        public long UsageBytes;
        public string? QuotaVal,DownVal,UpVal;
    }

    public RouterProviderKind Kind => RouterProviderKind.HomeAssistant;
    public string DisplayName => "Home Assistant";

    public HomeAssistantClient(string baseUrl,string token,HttpMessageHandler? handler=null)
    {
        link = new RouterLink(baseUrl,token,handler);
        var uri = RouterClientFactory.ValidateBaseUrl(baseUrl);
        http = RouterClientFactory.CreateHttp(uri,handler);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",token.Trim());
    }

    public async Task<RouterSnapshot> Read()
    {
        var snap = await link.Read().ConfigureAwait(false);
        string raw = await http.GetStringAsync("api/states").ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        perMac.Clear();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string id = item.TryGetProperty("entity_id",out var idEl) ? idEl.GetString() ?? "" : "";
            string state = item.TryGetProperty("state",out var stEl) ? stEl.GetString() ?? "" : "";
            if (!item.TryGetProperty("attributes",out var attr) || attr.ValueKind != JsonValueKind.Object) continue;
            string mac = attr.TryGetProperty("mac",out var mEl) ? LocalNetwork.Mac(mEl.GetString()) : "";
            if (mac == "") continue;
            if (!perMac.TryGetValue(mac,out var entry)) perMac[mac] = entry = new();
            if (id.StartsWith("sensor.",StringComparison.Ordinal) && double.TryParse(state,NumberStyles.Float,CultureInfo.InvariantCulture,out double num))
            {
                string unit = attr.TryGetProperty("unit_of_measurement",out var uEl) ? (uEl.GetString() ?? "").ToUpperInvariant() : "";
                long mult = unit switch { "GB" or "GIB" => 1_000_000_000L, "MB" or "MIB" => 1_000_000L, "KB" or "KIB" => 1_000L, "B" => 1L, _ => 0L };
                if (mult > 0 && (id.Contains("usage") || id.Contains("data") || id.Contains("bytes")))
                {
                    entry.UsageEntity = id;
                    entry.UsageBytes = (long)(num * mult);
                }
            }
            else if (id.StartsWith("number.",StringComparison.Ordinal))
            {
                if (id.Contains("download")) { entry.DownEntity = id; entry.DownVal = state; }
                else if (id.Contains("upload")) { entry.UpEntity = id; entry.UpVal = state; }
                else if (id.Contains("quota")) { entry.QuotaEntity = id; entry.QuotaVal = state; }
            }
        }
        return snap;
    }

    public IDeviceInternet? ForClient(string networkKey,string mac)
    {
        if (!perMac.TryGetValue(mac,out var state)) return null;
        if (state.UsageEntity == null && state.DownEntity == null && state.UpEntity == null && state.QuotaEntity == null) return null;
        return new HaInternet(this,networkKey,mac,state);
    }

    sealed class HaInternet(HomeAssistantClient owner,string netKey,string mac,HaDeviceState state) : IDeviceInternet
    {
        public string NetworkKey => netKey;
        public string Mac => mac;
        public bool Authorized => true;
        public IReadOnlyList<InternetMonth> History => state.UsageEntity == null ? [] :
            [new(new DateOnly(DateTime.Today.Year,DateTime.Today.Month,1).AddMonths(-1),new Dictionary<string,long>{{mac,state.UsageBytes}},false)];
        public IReadOnlyDictionary<InternetRule,RuleReport> Rules
        {
            get
            {
                var d = new Dictionary<InternetRule,RuleReport>();
                if (state.QuotaEntity != null) d[InternetRule.Quota] = new(state.QuotaVal ?? "0",null,true);
                if (state.DownEntity != null) d[InternetRule.Download] = new(state.DownVal ?? "0",null,true);
                if (state.UpEntity != null) d[InternetRule.Upload] = new(state.UpVal ?? "0",null,true);
                return d;
            }
        }
        public async Task<RuleReport> Apply(InternetChange change,Func<bool> networkMatches)
        {
            string? entity = change.Rule switch
            {
                InternetRule.Quota => state.QuotaEntity,
                InternetRule.Download => state.DownEntity,
                InternetRule.Upload => state.UpEntity,
                _ => null
            };
            if (entity == null || !decimal.TryParse(change.Value ?? "0",NumberStyles.Float,CultureInfo.CurrentCulture,out var val))
                throw new InvalidOperationException("Unsupported rule.");
            if (!networkMatches()) throw new InvalidOperationException("Network changed.");
            using var resp = await owner.http.PostAsJsonAsync("api/services/number/set_value",new{entity_id=entity,value=(double)val}).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await owner.http.GetStringAsync("api/states/"+entity).ConfigureAwait(false));
            string readBack = doc.RootElement.TryGetProperty("state",out var s) ? s.GetString() ?? "" : "";
            return new(readBack,true,true);
        }
    }

    public void Dispose() { link.Dispose(); http.Dispose(); }
}

sealed class OpenWrtClient : IRouterClient
{
    readonly HttpClient http;
    readonly string user, password;
    string? sessionId;
    readonly Dictionary<string,(string Ip,string Name,bool Active,bool Blocked)> clients = new(StringComparer.OrdinalIgnoreCase);

    public RouterProviderKind Kind => RouterProviderKind.OpenWrt;
    public string DisplayName => "OpenWrt (ubus)";

    public OpenWrtClient(string baseUrl,string username,string password,HttpMessageHandler? handler=null)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("Enter your OpenWrt username and password.");
        user = username.Trim();
        this.password = password;
        http = RouterClientFactory.CreateHttp(RouterClientFactory.ValidateBaseUrl(baseUrl),handler);
    }

    async Task<JsonElement> Ubus(string obj,string method,object args)
    {
        if (sessionId == null && obj != "session")
            await Login().ConfigureAwait(false);
        var sid = obj == "session" ? "00000000000000000000000000000000" : sessionId!;
        var payload = new object[]{new{jsonrpc="2.0",id=1,method="call",@params=new object[]{sid,obj,method,args}}};
        using var resp = await http.PostAsJsonAsync("ubus",payload).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
        var root = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
        if (root.TryGetProperty("error",out var err))
            throw new IOException("OpenWrt ubus error: " + err.ToString());
        var res = root.GetProperty("result");
        int code = res[0].GetInt32();
        if (code == 6 && obj != "session") { sessionId = null; return await Ubus(obj,method,args).ConfigureAwait(false); }
        if (code != 0) throw new IOException($"OpenWrt returned status {code} for {obj}.{method}.");
        return res.GetArrayLength() > 1 ? res[1].Clone() : default;
    }

    async Task Login()
    {
        var result = await Ubus("session","login",new{username=user,password}).ConfigureAwait(false);
        sessionId = result.GetProperty("ubus_rpc_session").GetString() ?? throw new IOException("Missing OpenWrt session token.");
    }

    public async Task<RouterSnapshot> Read()
    {
        var hints = await Ubus("luci-rpc","getHostHints",new{}).ConfigureAwait(false);
        var blockedMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var fw = await Ubus("uci","get",new{config="firewall"}).ConfigureAwait(false);
            if (fw.ValueKind == JsonValueKind.Object && fw.TryGetProperty("values",out var vals))
            {
                foreach (var sec in vals.EnumerateObject())
                {
                    if (sec.Value.TryGetProperty(".type",out var t) && t.GetString() == "rule" &&
                        sec.Value.TryGetProperty("name",out var n) && (n.GetString() ?? "").StartsWith("NL_Block_",StringComparison.Ordinal) &&
                        sec.Value.TryGetProperty("src_mac",out var m))
                    {
                        var mac = LocalNetwork.Mac(m.GetString());
                        if (mac != "") blockedMacs.Add(mac);
                    }
                }
            }
        }
        catch (Exception) { }

        var list = new List<Observation>();
        clients.Clear();
        if (hints.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in hints.EnumerateObject())
            {
                string mac = LocalNetwork.Mac(prop.Name);
                if (mac == "") continue;
                string ip = "";
                if (prop.Value.TryGetProperty("ipaddrs",out var ips) && ips.ValueKind == JsonValueKind.Array)
                    ip = ips.EnumerateArray().Select(x=>x.GetString() ?? "").FirstOrDefault(s=>IPAddress.TryParse(s,out _)) ?? "";
                string name = prop.Value.TryGetProperty("name",out var nEl) ? Client.CleanName(nEl.GetString()) : "";
                if (ip != "")
                {
                    clients[mac] = (ip,name,true,blockedMacs.Contains(mac));
                    list.Add(new(mac,ip,true,name,true));
                }
            }
        }
        return new(list,[]);
    }

    public IDeviceInternet? ForClient(string networkKey,string mac) =>
        clients.TryGetValue(mac,out var info) ? new OpenWrtInternet(this,networkKey,mac,info.Blocked) : null;

    sealed class OpenWrtInternet(OpenWrtClient owner,string netKey,string mac,bool blocked) : IDeviceInternet
    {
        public string NetworkKey => netKey;
        public string Mac => mac;
        public bool Authorized => true;
        public IReadOnlyList<InternetMonth> History => [];
        public IReadOnlyDictionary<InternetRule,RuleReport> Rules => new Dictionary<InternetRule,RuleReport>
        {
            [InternetRule.Pause] = new(blocked ? "paused" : "allowed",true,true)
        };
        public async Task<RuleReport> Apply(InternetChange change,Func<bool> networkMatches)
        {
            if (change.Rule != InternetRule.Pause) throw new InvalidOperationException("Unsupported rule.");
            if (!networkMatches()) throw new InvalidOperationException("Network changed.");
            bool pause = change.Value == "paused";
            string ruleName = "NL_Block_" + mac.Replace(":","");
            var fw = await owner.Ubus("uci","get",new{config="firewall"}).ConfigureAwait(false);
            var existingIds = new List<string>();
            if (fw.ValueKind == JsonValueKind.Object && fw.TryGetProperty("values",out var vals))
            {
                foreach (var sec in vals.EnumerateObject())
                    if (sec.Value.TryGetProperty("name",out var n) && n.GetString() == ruleName)
                        existingIds.Add(sec.Name);
            }
            if (pause && existingIds.Count == 0)
            {
                await owner.Ubus("uci","add",new{config="firewall",type="rule",values=new{name=ruleName,src="lan",dest="wan",src_mac=mac,target="REJECT",enabled="1"}}).ConfigureAwait(false);
            }
            else if (!pause)
            {
                foreach (var id in existingIds)
                    await owner.Ubus("uci","delete",new{config="firewall",section=id}).ConfigureAwait(false);
            }
            await owner.Ubus("uci","commit",new{config="firewall"}).ConfigureAwait(false);
            try { await owner.Ubus("luci-rpc","setInitAction",new{name="firewall",action="reload"}).ConfigureAwait(false); } catch (Exception) { }
            await owner.Read().ConfigureAwait(false);
            bool nowBlocked = owner.clients.TryGetValue(mac,out var cur) && cur.Blocked;
            if (nowBlocked != pause) throw new IOException("OpenWrt firewall state did not confirm.");
            return new(pause ? "paused" : "allowed",true,true);
        }
    }

    public void Dispose() => http.Dispose();
}

sealed class UniFiClient : IRouterClient
{
    readonly HttpClient http;
    readonly CookieContainer cookies = new();
    readonly string user, password, site;
    bool unifiOs, loggedIn;
    string csrf = "";
    readonly Dictionary<string,(string Ip,string Name,string Maker,bool Blocked,long Bytes,int DownKbps,int UpKbps)> clients = new(StringComparer.OrdinalIgnoreCase);
    long siteTotalBytes;

    public RouterProviderKind Kind => RouterProviderKind.UniFi;
    public string DisplayName => "UniFi Network";

    public UniFiClient(string baseUrl,string username,string password,string site="default",HttpMessageHandler? handler=null)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Enter your UniFi password or API key.");
        user = username.Trim();
        this.password = password;
        this.site = string.IsNullOrWhiteSpace(site) ? "default" : site.Trim();
        var inner = handler ?? new HttpClientHandler{AllowAutoRedirect=false,UseCookies=true,CookieContainer=cookies,UseProxy=false};
        http = RouterClientFactory.CreateHttp(RouterClientFactory.ValidateBaseUrl(baseUrl),inner);
        if (user == "") http.DefaultRequestHeaders.Add("X-API-KEY",password);
    }

    async Task EnsureAuth()
    {
        if (loggedIn || user == "") return;
        // Detect UniFi OS (/api/auth/login) vs classic controller (/api/login).
        using var probe = await http.GetAsync("").ConfigureAwait(false);
        unifiOs = probe.Headers.Contains("X-CSRF-Token") || (int)probe.StatusCode == 200;
        string loginPath = unifiOs ? "api/auth/login" : "api/login";
        using var resp = await http.PostAsJsonAsync(loginPath,new{username=user,password}).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && unifiOs)
        {
            unifiOs = false;
            using var fallback = await http.PostAsJsonAsync("api/login",new{username=user,password}).ConfigureAwait(false);
            fallback.EnsureSuccessStatusCode();
        }
        else resp.EnsureSuccessStatusCode();
        if (resp.Headers.TryGetValues("X-CSRF-Token",out var vals)) csrf = vals.FirstOrDefault() ?? "";
        loggedIn = true;
    }

    string SitePath(string tail) => (unifiOs ? $"proxy/network/api/s/{site}/" : $"api/s/{site}/") + tail;

    public async Task<RouterSnapshot> Read()
    {
        await EnsureAuth().ConfigureAwait(false);
        clients.Clear();
        siteTotalBytes = 0;
        var list = new List<Observation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task ReadEndpoint(string rel,bool active)
        {
            using var resp = await http.GetAsync(SitePath(rel)).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("data",out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var item in arr.EnumerateArray())
            {
                string mac = item.TryGetProperty("mac",out var m) ? LocalNetwork.Mac(m.GetString()) : "";
                if (mac == "" || !seen.Add(mac)) continue;
                string ip = item.TryGetProperty("ip",out var iEl) ? iEl.GetString() ?? "" :
                    item.TryGetProperty("last_ip",out var liEl) ? liEl.GetString() ?? "" : "";
                string name = Client.CleanName(item.TryGetProperty("name",out var nEl) ? nEl.GetString() :
                    item.TryGetProperty("hostname",out var hEl) ? hEl.GetString() : "");
                string oui = item.TryGetProperty("oui",out var oEl) ? oEl.GetString() ?? "" : "";
                bool blocked = item.TryGetProperty("blocked",out var bEl) && bEl.ValueKind == JsonValueKind.True;
                long rx = item.TryGetProperty("rx_bytes",out var rxEl) && rxEl.TryGetInt64(out var r) ? r : 0;
                long tx = item.TryGetProperty("tx_bytes",out var txEl) && txEl.TryGetInt64(out var t) ? t : 0;
                long total = Math.Max(0,rx) + Math.Max(0,tx);
                siteTotalBytes += total;
                clients[mac] = (ip,name,oui,blocked,total,0,0);
                if (active && ip != "") list.Add(new(mac,ip,true,name,true,"",oui));
            }
        }

        await ReadEndpoint("stat/sta",true).ConfigureAwait(false);
        try { await ReadEndpoint("stat/alluser",false).ConfigureAwait(false); } catch (Exception) { }
        return new(list,[]);
    }

    public IDeviceInternet? ForClient(string networkKey,string mac) =>
        clients.TryGetValue(mac,out var info) ? new UniFiInternet(this,networkKey,mac,info.Blocked,info.Bytes) : null;

    sealed class UniFiInternet(UniFiClient owner,string netKey,string mac,bool blocked,long bytes) : IDeviceInternet
    {
        public string NetworkKey => netKey;
        public string Mac => mac;
        public bool Authorized => true;
        public IReadOnlyList<InternetMonth> History
        {
            get
            {
                if (bytes <= 0) return [];
                var map = owner.clients.Where(p=>p.Value.Bytes>=0).ToDictionary(p=>p.Key,p=>p.Value.Bytes);
                return [new(new DateOnly(DateTime.Today.Year,DateTime.Today.Month,1).AddMonths(-1),map,true)];
            }
        }
        public IReadOnlyDictionary<InternetRule,RuleReport> Rules => new Dictionary<InternetRule,RuleReport>
        {
            [InternetRule.Pause] = new(blocked ? "paused" : "allowed",true,true)
        };
        public async Task<RuleReport> Apply(InternetChange change,Func<bool> networkMatches)
        {
            if (change.Rule != InternetRule.Pause) throw new InvalidOperationException("Unsupported rule.");
            if (!networkMatches()) throw new InvalidOperationException("Network changed.");
            bool pause = change.Value == "paused";
            using var req = new HttpRequestMessage(HttpMethod.Post,owner.SitePath("cmd/stamgr"))
            {
                Content = JsonContent.Create(new{cmd=pause ? "block-sta" : "unblock-sta",mac=mac.ToLowerInvariant()})
            };
            if (owner.csrf != "") req.Headers.TryAddWithoutValidation("X-CSRF-Token",owner.csrf);
            using var resp = await owner.http.SendAsync(req).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await owner.Read().ConfigureAwait(false);
            bool nowBlocked = owner.clients.TryGetValue(mac,out var cur) && cur.Blocked;
            if (nowBlocked != pause) throw new IOException("UniFi controller did not confirm block state.");
            return new(pause ? "paused" : "allowed",true,true);
        }
    }

    public void Dispose() => http.Dispose();
}

sealed class OpnSenseClient : IRouterClient
{
    readonly HttpClient http;
    readonly Dictionary<string,(string Ip,string Name,string Maker,bool Blocked)> clients = new(StringComparer.OrdinalIgnoreCase);

    public RouterProviderKind Kind => RouterProviderKind.OpnSense;
    public string DisplayName => "OPNsense";

    public OpnSenseClient(string baseUrl,string apiKey,string apiSecret,HttpMessageHandler? handler=null)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret))
            throw new ArgumentException("Enter your OPNsense API key and secret.");
        http = RouterClientFactory.CreateHttp(RouterClientFactory.ValidateBaseUrl(baseUrl),handler);
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey.Trim()}:{apiSecret.Trim()}"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",auth);
    }

    public async Task<RouterSnapshot> Read()
    {
        clients.Clear();
        var blockedIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string aliasRaw = await http.GetStringAsync("api/firewall/alias_util/list/NetworkLedgerBlocked").ConfigureAwait(false);
            using var adoc = JsonDocument.Parse(aliasRaw);
            if (adoc.RootElement.TryGetProperty("rows",out var rows))
                foreach (var r in rows.EnumerateArray())
                    if (r.TryGetProperty("ip",out var ipEl) && ipEl.GetString() is string ip) blockedIps.Add(ip);
        }
        catch (Exception) { }

        var list = new List<Observation>();
        string raw = await http.GetStringAsync("api/diagnostics/interface/getArp").ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string mac = item.TryGetProperty("mac",out var m) ? LocalNetwork.Mac(m.GetString()) : "";
                string ip = item.TryGetProperty("ip",out var iEl) ? iEl.GetString() ?? "" : "";
                string host = item.TryGetProperty("hostname",out var hEl) ? Client.CleanName(hEl.GetString()) : "";
                string maker = item.TryGetProperty("manufacturer",out var mkEl) ? mkEl.GetString() ?? "" : "";
                if (mac == "" || ip == "") continue;
                bool blocked = blockedIps.Contains(ip);
                clients[mac] = (ip,host,maker,blocked);
                list.Add(new(mac,ip,true,host,true,"",maker));
            }
        }
        return new(list,[]);
    }

    public IDeviceInternet? ForClient(string networkKey,string mac) =>
        clients.TryGetValue(mac,out var info) ? new OpnSenseInternet(this,networkKey,mac,info.Ip,info.Blocked) : null;

    sealed class OpnSenseInternet(OpnSenseClient owner,string netKey,string mac,string ip,bool blocked) : IDeviceInternet
    {
        public string NetworkKey => netKey;
        public string Mac => mac;
        public bool Authorized => true;
        public IReadOnlyList<InternetMonth> History => [];
        public IReadOnlyDictionary<InternetRule,RuleReport> Rules => new Dictionary<InternetRule,RuleReport>
        {
            [InternetRule.Pause] = new(blocked ? "paused" : "allowed",true,true)
        };
        public async Task<RuleReport> Apply(InternetChange change,Func<bool> networkMatches)
        {
            if (change.Rule != InternetRule.Pause) throw new InvalidOperationException("Unsupported rule.");
            if (!networkMatches()) throw new InvalidOperationException("Network changed.");
            bool pause = change.Value == "paused";
            string action = pause ? "add" : "delete";
            using var resp = await owner.http.PostAsJsonAsync($"api/firewall/alias_util/{action}/NetworkLedgerBlocked",new{address=ip}).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await owner.http.PostAsync("api/firewall/filter/apply",new StringContent("{}",Encoding.UTF8,"application/json")).ConfigureAwait(false);
            await owner.Read().ConfigureAwait(false);
            bool nowBlocked = owner.clients.TryGetValue(mac,out var cur) && cur.Blocked;
            if (nowBlocked != pause) throw new IOException("Ensure OPNsense firewall alias 'NetworkLedgerBlocked' exists and is referenced by a block rule.");
            return new(pause ? "paused" : "allowed",true,true);
        }
    }

    public void Dispose() => http.Dispose();
}

sealed class MikroTikClient : IRouterClient
{
    readonly HttpClient http;
    readonly Dictionary<string,(string Ip,string Name,bool Blocked,string DownMbps,string UpMbps,long Bytes,string? QueueId)> clients = new(StringComparer.OrdinalIgnoreCase);

    public RouterProviderKind Kind => RouterProviderKind.MikroTik;
    public string DisplayName => "MikroTik RouterOS";

    public MikroTikClient(string baseUrl,string username,string password,HttpMessageHandler? handler=null)
    {
        if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("Enter your MikroTik username.");
        http = RouterClientFactory.CreateHttp(RouterClientFactory.ValidateBaseUrl(baseUrl),handler);
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username.Trim()}:{password}"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",auth);
    }

    static string ParseMbps(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "0") return "0";
        if (raw.EndsWith("M",StringComparison.OrdinalIgnoreCase) && double.TryParse(raw[..^1],NumberStyles.Float,CultureInfo.InvariantCulture,out var m))
            return m.ToString(CultureInfo.CurrentCulture);
        if (long.TryParse(raw,out var bps)) return Math.Round(bps / 1_000_000d,2).ToString(CultureInfo.CurrentCulture);
        return raw;
    }

    public async Task<RouterSnapshot> Read()
    {
        clients.Clear();
        var list = new List<Observation>();
        var blockedMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queues = new Dictionary<string,(string Id,string Down,string Up,long Bytes)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var qDoc = JsonDocument.Parse(await http.GetStringAsync("rest/queue/simple").ConfigureAwait(false));
            foreach (var q in qDoc.RootElement.EnumerateArray())
            {
                string target = q.TryGetProperty("target",out var t) ? (t.GetString() ?? "").Split('/')[0] : "";
                string id = q.TryGetProperty(".id",out var i) ? i.GetString() ?? "" : "";
                string max = q.TryGetProperty("max-limit",out var m) ? m.GetString() ?? "0/0" : "0/0";
                var parts = max.Split('/');
                string up = parts.Length == 2 ? ParseMbps(parts[0]) : "0";
                string down = parts.Length == 2 ? ParseMbps(parts[1]) : "0";
                long bytes = 0;
                if (q.TryGetProperty("bytes",out var b) && b.GetString() is string bs)
                    bytes = bs.Split('/').Sum(p=>long.TryParse(p,out var v) ? v : 0L);
                if (target != "") queues[target] = (id,down,up,bytes);
            }
        }
        catch (Exception) { }

        try
        {
            using var fDoc = JsonDocument.Parse(await http.GetStringAsync("rest/ip/firewall/filter").ConfigureAwait(false));
            foreach (var f in fDoc.RootElement.EnumerateArray())
            {
                string comment = f.TryGetProperty("comment",out var c) ? c.GetString() ?? "" : "";
                bool disabled = f.TryGetProperty("disabled",out var d) && d.GetString() == "true";
                if (!disabled && comment.StartsWith("NetworkLedger:",StringComparison.OrdinalIgnoreCase))
                {
                    var mac = LocalNetwork.Mac(comment["NetworkLedger:".Length..]);
                    if (mac != "") blockedMacs.Add(mac);
                }
            }
        }
        catch (Exception) { }

        var names = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var dDoc = JsonDocument.Parse(await http.GetStringAsync("rest/ip/dhcp-server/lease").ConfigureAwait(false));
            foreach (var d in dDoc.RootElement.EnumerateArray())
            {
                string mac = d.TryGetProperty("mac-address",out var m) ? LocalNetwork.Mac(m.GetString()) : "";
                string host = d.TryGetProperty("host-name",out var h) ? Client.CleanName(h.GetString()) : "";
                if (mac != "" && host != "") names[mac] = host;
            }
        }
        catch (Exception) { }

        using var arpDoc = JsonDocument.Parse(await http.GetStringAsync("rest/ip/arp").ConfigureAwait(false));
        foreach (var item in arpDoc.RootElement.EnumerateArray())
        {
            string mac = item.TryGetProperty("mac-address",out var m) ? LocalNetwork.Mac(m.GetString()) : "";
            string ip = item.TryGetProperty("address",out var a) ? a.GetString() ?? "" : "";
            if (mac == "" || ip == "") continue;
            string name = names.GetValueOrDefault(mac,"");
            var q = queues.GetValueOrDefault(ip);
            clients[mac] = (ip,name,blockedMacs.Contains(mac),q.Down ?? "Unlimited",q.Up ?? "Unlimited",q.Bytes,q.Id);
            list.Add(new(mac,ip,true,name,true));
        }
        return new(list,[]);
    }

    public IDeviceInternet? ForClient(string networkKey,string mac) =>
        clients.TryGetValue(mac,out var info) ? new MikroTikInternet(this,networkKey,mac,info.Ip,info.Blocked,info.DownMbps,info.UpMbps,info.Bytes,info.QueueId) : null;

    sealed class MikroTikInternet(MikroTikClient owner,string netKey,string mac,string ip,bool blocked,string down,string up,long bytes,string? queueId) : IDeviceInternet
    {
        public string NetworkKey => netKey;
        public string Mac => mac;
        public bool Authorized => true;
        public IReadOnlyList<InternetMonth> History
        {
            get
            {
                if (bytes <= 0) return [];
                var map = owner.clients.Where(p=>p.Value.Bytes>0).ToDictionary(p=>p.Key,p=>p.Value.Bytes);
                return map.Count == 0 ? [] : [new(new DateOnly(DateTime.Today.Year,DateTime.Today.Month,1).AddMonths(-1),map,true)];
            }
        }
        public IReadOnlyDictionary<InternetRule,RuleReport> Rules => new Dictionary<InternetRule,RuleReport>
        {
            [InternetRule.Pause] = new(blocked ? "paused" : "allowed",true,true),
            [InternetRule.Download] = new(down,true,true),
            [InternetRule.Upload] = new(up,true,true)
        };
        public async Task<RuleReport> Apply(InternetChange change,Func<bool> networkMatches)
        {
            if (!networkMatches()) throw new InvalidOperationException("Network changed.");
            if (change.Rule == InternetRule.Pause)
            {
                bool pause = change.Value == "paused";
                string tag = "NetworkLedger:" + mac;
                using var fDoc = JsonDocument.Parse(await owner.http.GetStringAsync("rest/ip/firewall/filter").ConfigureAwait(false));
                string? existingId = null;
                foreach (var f in fDoc.RootElement.EnumerateArray())
                    if (f.TryGetProperty("comment",out var c) && string.Equals(c.GetString(),tag,StringComparison.OrdinalIgnoreCase))
                        existingId = f.GetProperty(".id").GetString();
                if (pause && existingId == null)
                {
                    using var resp = await owner.http.PutAsJsonAsync("rest/ip/firewall/filter",new{chain="forward",src_mac_address=mac,action="drop",comment=tag}).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                }
                else if (!pause && existingId != null)
                {
                    using var resp = await owner.http.DeleteAsync("rest/ip/firewall/filter/"+existingId).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                }
                await owner.Read().ConfigureAwait(false);
                return new(pause ? "paused" : "allowed",true,true);
            }
            if (change.Rule is InternetRule.Download or InternetRule.Upload)
            {
                string nextDown = change.Rule == InternetRule.Download ? (change.Value ?? "0") : down is "Unlimited" ? "0" : down;
                string nextUp = change.Rule == InternetRule.Upload ? (change.Value ?? "0") : up is "Unlimited" ? "0" : up;
                string maxLimit = $"{(nextUp == "0" ? "0" : nextUp + "M")}/{(nextDown == "0" ? "0" : nextDown + "M")}";
                if (queueId != null)
                {
                    using var resp = await owner.http.PatchAsJsonAsync("rest/queue/simple/"+queueId,new Dictionary<string,string>{["max-limit"]=maxLimit}).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                }
                else
                {
                    using var resp = await owner.http.PutAsJsonAsync("rest/queue/simple",new Dictionary<string,string>{["name"]="NetworkLedger-"+mac.Replace(":",""),["target"]=ip+"/32",["max-limit"]=maxLimit}).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                }
                await owner.Read().ConfigureAwait(false);
                return new(change.Value ?? "Unlimited",true,true);
            }
            throw new InvalidOperationException("Unsupported rule.");
        }
    }

    public void Dispose() => http.Dispose();
}
