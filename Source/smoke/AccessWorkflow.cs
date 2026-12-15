using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using NetworkLedger;

static class AccessWorkflow
{
    internal static void Run(string exe)
    {
        var wifi=new NetworkProfileInfo(Guid.NewGuid(),"Office",0,false,Guid.NewGuid());
        var lan=new NetworkProfileInfo(Guid.NewGuid(),"Wired",1,false,Guid.NewGuid());
        var named=new AccessRule(exe,AccessScope.Internet,true,wifi.Id.ToString("N"),wifi.Name);
        var plan=Dashboard.PlanAccess([named],[wifi,lan]).ToArray();
        if(plan.Single().Adapter!=wifi.Adapter || Dashboard.PlanAccess([named],[lan]).Any() ||
            Dashboard.PlanAccess([named with {Network="Private"}],[wifi,lan]).Single().Adapter!=lan.Adapter)
            throw new Exception("Network-scoped access crossed adapters");
        Console.WriteLine("PASS: scoped application rules follow the selected adapter");

        // Only on a hosted Windows runner. Restrict dynamic filters to this smoke executable.
        if(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
            !exe.EndsWith("Ledger.Smoke.exe",StringComparison.OrdinalIgnoreCase)) return;
        using var filters=new AccessFilters();
        var local=new AccessRule(exe,AccessScope.Local,true);
        void Connect(bool blocked)
        {
            using var server=new TcpListener(IPAddress.Loopback,0);
            server.Start();
            using var client=new TcpClient();
            try { client.Connect((IPEndPoint)server.LocalEndpoint); }
            catch(SocketException e) when(blocked && e.SocketErrorCode==SocketError.AccessDenied){return;}
            if(blocked) throw new Exception("Local block did not apply");
        }
        Connect(false);
        filters.Replace([(local,Guid.Empty)]);
        Connect(true);
        filters.Replace([(local with {Scope=AccessScope.All},Guid.Empty),(local with {Block=false},Guid.Empty)]);
        Connect(false);
        var adapter=System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .First(n=>n.OperationalStatus==System.Net.NetworkInformation.OperationalStatus.Up &&
                n.NetworkInterfaceType!=System.Net.NetworkInformation.NetworkInterfaceType.Loopback);
        filters.Replace([(named,Guid.Parse(adapter.Id)),(local with {Scope=AccessScope.Lan},Guid.Empty)]);
        Connect(false);
        filters.Replace([]);
        Connect(false);
        Console.WriteLine("PASS: Windows filtering platform accepts IPv4/IPv6 scopes and enforces local block, exception and cleanup");
    }
}
