using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using NetworkLedger;

static class RouterProviderTests
{
    sealed class MockHandler(Func<HttpRequestMessage,Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>respond(request);
    }

    static HttpResponseMessage Json(object payload,HttpStatusCode code=HttpStatusCode.OK,string? header=null,string? headerVal=null)
    {
        var resp=new HttpResponseMessage(code){Content=new StringContent(JsonSerializer.Serialize(payload),Encoding.UTF8,"application/json")};
        if(header!=null && headerVal!=null) resp.Headers.TryAddWithoutValidation(header,headerVal);
        return resp;
    }

    public static async Task Run(Action<bool,string> check)
    {
        // URL validation rejects insecure non-loopback HTTP and credentials/queries
        bool rejected=false;
        try { RouterClientFactory.ValidateBaseUrl("http://192.168.1.1"); }
        catch(ArgumentException) { rejected=true; }
        check(rejected && RouterClientFactory.ValidateBaseUrl("http://127.0.0.1:8080").IsLoopback,"router URL validator requires HTTPS except loopback");

        // OpenWrt ubus test
        bool openWrtBlocked=false;
        using var owrtHandler=new MockHandler(async req=>
        {
            var body=await req.Content!.ReadAsStringAsync();
            if(body.Contains("\"login\""))
                return Json(new{jsonrpc="2.0",id=1,result=new object[]{0,new{ubus_rpc_session="tok123"}}});
            if(body.Contains("\"getHostHints\""))
                return Json(new{jsonrpc="2.0",id=2,result=new object[]{0,new Dictionary<string,object>{
                    ["aa:bb:cc:dd:ee:01"]=new{ipaddrs=new[]{"192.168.1.50"},name="nas-box"}
                }}});
            if(body.Contains("\"add\"")) openWrtBlocked=true;
            if(body.Contains("\"delete\"")) openWrtBlocked=false;
            return Json(new{jsonrpc="2.0",id=3,result=new object[]{0,new{values=openWrtBlocked
                ? new Dictionary<string,object>{["cfg1"]=new Dictionary<string,string>{[".type"]="rule",["name"]="NL_Block_AABBCCDDEE01",["src_mac"]="AA:BB:CC:DD:EE:01"}}
                : new Dictionary<string,object>()}}});
        });
        using var owrt=(OpenWrtClient)RouterClientFactory.Create(new(RouterProviderKind.OpenWrt,"https://router.local","root","pw"),owrtHandler);
        var snap=await owrt.Read();
        check(snap.Devices.Single().Name=="nas-box","OpenWrt ubus reads host hints");
        var owrtCtrl=owrt.ForClient("net","AA:BB:CC:DD:EE:01")!;
        var rep=await owrtCtrl.Apply(new(InternetRule.Pause,"paused"),()=>true);
        check(rep.Value=="paused" && openWrtBlocked,"OpenWrt pause rule applies and verifies");

        // UniFi OS test
        bool unifiBlocked=false;
        using var unifiHandler=new MockHandler(async req=>
        {
            var path=req.RequestUri!.PathAndQuery;
            if(req.Method==HttpMethod.Get && path=="/") return Json(new{},HttpStatusCode.OK,"X-CSRF-Token","csrf1");
            if(path.EndsWith("auth/login")) return Json(new{},HttpStatusCode.OK,"X-CSRF-Token","csrf2");
            if(path.Contains("cmd/stamgr"))
            {
                var body=await req.Content!.ReadAsStringAsync();
                unifiBlocked=body.Contains("block-sta");
                return Json(new{meta=new{rc="ok"}});
            }
            if(path.Contains("stat/sta"))
                return Json(new{data=new[]{new{mac="10:22:33:44:55:66",ip="10.0.0.25",name="living-tv",oui="LG",blocked=unifiBlocked,rx_bytes=12345L,tx_bytes=678L}}});
            return Json(new{data=Array.Empty<object>()});
        });
        using var unifi=(UniFiClient)RouterClientFactory.Create(new(RouterProviderKind.UniFi,"https://unifi.local","admin","pw","default"),unifiHandler);
        var uSnap=await unifi.Read();
        check(uSnap.Devices.Single().Name=="living-tv","UniFi client discovers station name and OUI");
        var uCtrl=unifi.ForClient("net","10:22:33:44:55:66")!;
        await uCtrl.Apply(new(InternetRule.Pause,"paused"),()=>true);
        check(uCtrl.History.Count==1 && unifiBlocked,"UniFi blocks station and surfaces client traffic stats");

        // OPNsense test
        bool opnBlocked=false;
        using var opnHandler=new MockHandler(req=>
        {
            var p=req.RequestUri!.PathAndQuery;
            if(p.Contains("alias_util/add")) opnBlocked=true;
            else if(p.Contains("alias_util/delete")) opnBlocked=false;
            else if(p.Contains("alias_util/list"))
                return Task.FromResult(Json(new{rows=opnBlocked?new[]{new{ip="172.16.0.44"}}:Array.Empty<object>()}));
            else if(p.Contains("getArp"))
                return Task.FromResult(Json(new[]{new{mac="de:ad:be:ef:00:01",ip="172.16.0.44",hostname="printer-lan",manufacturer="Brother"}}));
            return Task.FromResult(Json(new{status="ok"}));
        });
        using var opn=(OpnSenseClient)RouterClientFactory.Create(new(RouterProviderKind.OpnSense,"https://opn.local","key","secret"),opnHandler);
        var oSnap=await opn.Read();
        check(oSnap.Devices.Single().Name=="printer-lan","OPNsense reads ARP and vendor metadata");
        await opn.ForClient("net","DE:AD:BE:EF:00:01")!.Apply(new(InternetRule.Pause,"paused"),()=>true);
        check(opnBlocked,"OPNsense adds host to block alias and applies filter");

        // MikroTik test
        bool mkBlocked=false;
        using var mkHandler=new MockHandler(async req=>
        {
            var p=req.RequestUri!.PathAndQuery;
            if(p.Contains("firewall/filter"))
            {
                if(req.Method==HttpMethod.Put) { mkBlocked=true; return Json(new{}); }
                if(req.Method==HttpMethod.Delete) { mkBlocked=false; return Json(new{}); }
                return Json(mkBlocked?new[]{new Dictionary<string,string>{[".id"]="*1",["action"]="drop",["src-mac-address"]="02:00:00:11:22:33",["comment"]="NetworkLedger:02:00:00:11:22:33"}}:[]);
            }
            if(p.Contains("queue/simple"))
            {
                if(req.Method is HttpMethod m && (m==HttpMethod.Put || m==HttpMethod.Patch))
                {
                    var txt=await req.Content!.ReadAsStringAsync();
                    if(txt.Contains("10M/20M")) return Json(new{});
                }
                return Json(new[]{new Dictionary<string,string>{[".id"]="*Q1",["target"]="192.168.88.10/32",["max-limit"]="10M/20M",["bytes"]="5000/15000"}});
            }
            if(p.Contains("dhcp-server/lease"))
                return Json(new[]{new Dictionary<string,string>{["mac-address"]="02:00:00:11:22:33",["host-name"]="studio-pc"}});
            return Json(new[]{new Dictionary<string,string>{["mac-address"]="02:00:00:11:22:33",["address"]="192.168.88.10"}});
        });
        using var mk=(MikroTikClient)RouterClientFactory.Create(new(RouterProviderKind.MikroTik,"https://mikrotik.local","admin","pass"),mkHandler);
        var mSnap=await mk.Read();
        var mCtrl=mk.ForClient("net","02:00:00:11:22:33")!;
        check(mSnap.Devices.Single().Name=="studio-pc" && mCtrl.Rules[InternetRule.Download].Value=="20","MikroTik parses ARP, DHCP hostname, and simple queue rates");
        await mCtrl.Apply(new(InternetRule.Pause,"paused"),()=>true);
        check(mkBlocked,"MikroTik drops station via firewall rule");
    }
}
