using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetworkLedger;

sealed record AccessSwitch(string Id,string Name,string State)
{
    public string Description=>$"{Name}  ·  {Id}";
    public bool Available=>State is "on" or "off";
}
sealed record SwitchBinding(string Id,bool OnAllows)
{
    public bool IsAllowed(AccessSwitch current)=>current.Id==Id && current.Available?
        (current.State=="on")==OnAllows:throw new InvalidOperationException("Access status is unknown. Refresh before making a change.");
}
sealed record RouterSnapshot(List<Observation> Devices,List<AccessSwitch> Switches);

sealed class RouterLink : IDisposable
{
    readonly HttpClient http;
    public RouterLink(string baseUrl,string token,HttpMessageHandler? handler=null)
    {
        if(!Uri.TryCreate(baseUrl.Trim(),UriKind.Absolute,out var uri) || uri.AbsolutePath!="/" ||
            uri.UserInfo!="" || uri.Query!="" || uri.Fragment!="" ||
            (uri.Scheme!="https" && !(uri.Scheme=="http" && uri.IsLoopback)))
            throw new ArgumentException("Use the HTTPS address of your Home Assistant server or HTTP on localhost.");
        if(string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Enter your Home Assistant token.");
        http=new HttpClient(handler??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false})
            {BaseAddress=uri,Timeout=TimeSpan.FromSeconds(8),MaxResponseContentBufferSize=16*1024*1024};
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token.Trim());
    }

    static string Get(JsonElement element,string key)=>element.ValueKind==JsonValueKind.Object &&
        element.TryGetProperty(key,out var value) && value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
    static bool IsSwitch(string id)=>Regex.IsMatch(id,@"\Aswitch\.[a-z0-9_]{1,240}\z");

    public async Task<RouterSnapshot> Read()
    {
        string raw=await http.GetStringAsync("api/states").ConfigureAwait(false);
        using var doc=JsonDocument.Parse(raw);
        var list=new RouterSnapshot([],[]);
        foreach(var item in doc.RootElement.EnumerateArray())
        {
            string id=Get(item,"entity_id"),state=Get(item,"state");
            if(!item.TryGetProperty("attributes",out var a)) continue;
            string name=Get(a,"friendly_name");
            if(IsSwitch(id)) list.Switches.Add(new(id,name,state));
            if(!id.StartsWith("device_tracker.",StringComparison.Ordinal) || state!="home" || Get(a,"source_type")!="router") continue;
            string mac=LocalNetwork.Mac(Get(a,"mac")),ip=Get(a,"ip");
            if(mac!="" && ip!="") list.Devices.Add(new(mac,ip,true,name,true,Get(a,"device_type"),Get(a,"manufacturer"),Get(a,"model")));
        }
        return list;
    }

    async Task<AccessSwitch> State(string id)
    {
        if(!IsSwitch(id)) throw new InvalidOperationException("Invalid device access switch.");
        using var doc=JsonDocument.Parse(await http.GetStringAsync("api/states/"+id).ConfigureAwait(false));
        var root=doc.RootElement;
        if(Get(root,"entity_id")!=id) throw new InvalidOperationException("The router returned a different switch.");
        return new(id,"",Get(root,"state"));
    }
    public async Task Set(SwitchBinding binding,bool allow,Func<bool> networkMatches)
    {
        if(binding.IsAllowed(await State(binding.Id).ConfigureAwait(false))==allow)
            throw new InvalidOperationException("The state changed. Refresh to confirm it.");
        if(!networkMatches()) throw new InvalidOperationException("Network changed. Reconnect before managing access.");
        string service=binding.OnAllows==allow?"turn_on":"turn_off";
        using var response=await http.PostAsJsonAsync("api/services/switch/"+service,new{entity_id=binding.Id}).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        for(int i=0;i<4;i++)
        {
            if(i>0) await Task.Delay(600).ConfigureAwait(false);
            if(binding.IsAllowed(await State(binding.Id).ConfigureAwait(false))==allow) return;
        }
        throw new IOException("The access switch did not confirm the requested state. Check your router.");
    }
    public void Dispose()=>http.Dispose();
}
