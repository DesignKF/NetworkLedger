using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NetworkLedger;

sealed record ServiceState(bool Installed,bool Running,string Summary);

static class CollectorService
{
    public const string ServiceName="NetworkLedgerCollector";
    const int ServiceWin32OwnProcess=0x00000010;
    const int ServiceStopped=1,ServiceStartPending=2,ServiceStopPending=3,ServiceRunning=4;
    const int ServiceControlStop=1,ServiceControlShutdown=5;
    const uint ServiceAcceptStop=0x00000001,ServiceAcceptShutdown=0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS
    {
        public int dwServiceType,dwCurrentState,dwControlsAccepted,dwWin32ExitCode,dwServiceSpecificExitCode,dwCheckPoint,dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct SERVICE_TABLE_ENTRY
    {
        public string? lpServiceName;
        public ServiceMainProc? lpServiceProc;
    }

    delegate void ServiceMainProc(int argc,nint argv);
    delegate uint HandlerExProc(uint control,uint eventType,nint eventData,nint context);

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool StartServiceCtrlDispatcherW([In] SERVICE_TABLE_ENTRY[] lpServiceStartTable);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern nint RegisterServiceCtrlHandlerExW(string lpServiceName,HandlerExProc lpHandlerProc,nint lpContext);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool SetServiceStatus(nint hServiceStatus,ref SERVICE_STATUS lpServiceStatus);

    static readonly ManualResetEventSlim stopSignal=new(false);
    static nint statusHandle;
    static string? overrideHistoryDir;

    public static int Run(string[] args)
    {
        for(int i=0;i+1<args.Length;i++)
            if(string.Equals(args[i],"--data",StringComparison.OrdinalIgnoreCase))
                overrideHistoryDir=Path.GetFullPath(args[i+1]);

        ServiceMainProc? main=ServiceMain;
        var table=new SERVICE_TABLE_ENTRY[]
        {
            new(){lpServiceName=ServiceName,lpServiceProc=main},
            new(){lpServiceName=null,lpServiceProc=null}
        };
        if(!StartServiceCtrlDispatcherW(table))
            return Marshal.GetLastWin32Error();
        GC.KeepAlive(main);
        return 0;
    }

    static void Report(int state,int waitMs=0,int exitCode=0)
    {
        if(statusHandle==0) return;
        var status=new SERVICE_STATUS
        {
            dwServiceType=ServiceWin32OwnProcess,
            dwCurrentState=state,
            dwControlsAccepted=state==ServiceRunning?(int)(ServiceAcceptStop|ServiceAcceptShutdown):0,
            dwWin32ExitCode=exitCode,
            dwWaitHint=waitMs
        };
        SetServiceStatus(statusHandle,ref status);
    }

    static uint HandleControl(uint control,uint eventType,nint eventData,nint context)
    {
        if(control is ServiceControlStop or ServiceControlShutdown)
        {
            Report(ServiceStopPending,10000);
            stopSignal.Set();
        }
        return 0;
    }

    static void ServiceMain(int argc,nint argv)
    {
        stopSignal.Reset();
        HandlerExProc? handler=HandleControl;
        statusHandle=RegisterServiceCtrlHandlerExW(ServiceName,handler,0);
        if(statusHandle==0) return;
        Report(ServiceStartPending,5000);
        try
        {
            string history=ResolveHistoryDirectory();
            Directory.CreateDirectory(history);
            var ledger=new Ledger(history);
            using var dns=new DnsMonitor();
            using var bandwidth=new Bandwidth(history,ledger);
            using var profiles=new NetworkProfiles();
            bandwidth.NetworkState=()=>profiles.ActiveNetworkState();
            var flows=new FlowBook(history);
            using var capture=new Capture(ledger);
            Report(ServiceRunning);
            int ticks=0;
            while(!stopSignal.Wait(1000))
            {
                ticks++;
                var interval=ledger.TakeInterval();
                if(dns.Available && ticks%5==1) bandwidth.Dns=dns.Cache.Snapshot();
                flows.Record(capture.Flows,DateTimeOffset.Now,bandwidth.Quotas.Counter(bandwidth.Limits,bandwidth.Dns,DateTime.Today),1);
                if(ticks%30==0)
                {
                    try{ledger.Save();}catch{}
                    bandwidth.Quotas.Save();
                    flows.Save();
                }
            }
            Report(ServiceStopPending,10000);
            try{ledger.Save();}catch{}
            bandwidth.Quotas.Save();
            flows.Save();
            Report(ServiceStopped);
        }
        catch(Exception)
        {
            Report(ServiceStopped,0,1064);
        }
        GC.KeepAlive(handler);
    }

    static string ResolveHistoryDirectory()
    {
        if(!string.IsNullOrWhiteSpace(overrideHistoryDir)) return overrideHistoryDir;
        var common=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"NetworkLedger","History");
        var local=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NetworkLedger","History");
        return OperatingSystem.IsWindows() && Environment.UserName.Equals("SYSTEM",StringComparison.OrdinalIgnoreCase)?common:local;
    }
}

static class ServiceManager
{
    const uint ScManagerAllAccess=0xF003F,ScManagerConnect=0x0001;
    const uint ServiceAllAccess=0xF01FF,ServiceQueryStatus=0x0004,ServiceStart=0x0010,ServiceStop=0x0020,Delete=0x00010000;
    const uint ServiceWin32OwnProcess=0x00000010,ServiceAutoStart=0x00000002,ServiceErrorNormal=0x00000001;
    const int ServiceControlStop=1,ServiceRunning=4,ServiceConfigDescription=1;

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS
    {
        public int dwServiceType,dwCurrentState,dwControlsAccepted,dwWin32ExitCode,dwServiceSpecificExitCode,dwCheckPoint,dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct SERVICE_DESCRIPTION
    {
        public string lpDescription;
    }

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern nint OpenSCManagerW(string? lpMachineName,string? lpDatabaseName,uint dwDesiredAccess);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern nint OpenServiceW(nint hSCManager,string lpServiceName,uint dwDesiredAccess);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern nint CreateServiceW(nint hSCManager,string lpServiceName,string lpDisplayName,uint dwDesiredAccess,uint dwServiceType,
        uint dwStartType,uint dwErrorControl,string lpBinaryPathName,string? lpLoadOrderGroup,nint lpdwTagId,string? lpDependencies,
        string? lpServiceStartName,string? lpPassword);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool ChangeServiceConfig2W(nint hService,uint dwInfoLevel,ref SERVICE_DESCRIPTION lpInfo);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool DeleteService(nint hService);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool StartServiceW(nint hService,uint dwNumServiceArgs,nint lpServiceArgVectors);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool ControlService(nint hService,uint dwControl,out SERVICE_STATUS lpServiceStatus);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool QueryServiceStatus(nint hService,out SERVICE_STATUS lpServiceStatus);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool CloseServiceHandle(nint hSCObject);

    public static string TrustedExecutable=>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Network Ledger","NetworkLedger.exe");

    public static bool IsTrustedLocation()
    {
        var current=Environment.ProcessPath;
        return !string.IsNullOrWhiteSpace(current) &&
            string.Equals(Path.GetFullPath(current),Path.GetFullPath(TrustedExecutable),StringComparison.OrdinalIgnoreCase);
    }

    public static ServiceState GetState()
    {
        if(!OperatingSystem.IsWindows()) return new(false,false,"Windows Service is only supported on Windows.");
        nint scm=OpenSCManagerW(null,null,ScManagerConnect);
        if(scm==0) return new(false,false,"Service control manager unavailable.");
        try
        {
            nint svc=OpenServiceW(scm,CollectorService.ServiceName,ServiceQueryStatus);
            if(svc==0) return new(false,false,"Not installed. Requires Network Ledger in C:\\Program Files\\Network Ledger.");
            try
            {
                if(!QueryServiceStatus(svc,out var status)) return new(true,false,"Installed (status unavailable).");
                bool running=status.dwCurrentState==ServiceRunning;
                return new(true,running,running?"Installed and running headless collection.":"Installed (stopped).");
            }
            finally{CloseServiceHandle(svc);}
        }
        finally{CloseServiceHandle(scm);}
    }

    public static void Install(string? historyDir=null)
    {
        if(!IsTrustedLocation())
            throw new InvalidOperationException(@"Place the app in C:\Program Files\Network Ledger and launch it there before installing the service.");
        string bin=$"\"{TrustedExecutable}\" --service";
        if(!string.IsNullOrWhiteSpace(historyDir))
        {
            var full=Path.GetFullPath(historyDir);
            if(full.IndexOfAny(['"','\r','\n'])>=0) throw new ArgumentException("Invalid history path.");
            bin+=$" --data \"{full}\"";
        }
        nint scm=OpenSCManagerW(null,null,ScManagerAllAccess);
        if(scm==0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            nint svc=CreateServiceW(scm,CollectorService.ServiceName,"Network Ledger Traffic Collector",ServiceAllAccess,
                ServiceWin32OwnProcess,ServiceAutoStart,ServiceErrorNormal,bin,null,0,null,null,null);
            if(svc==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var desc=new SERVICE_DESCRIPTION{lpDescription="Headless ETW network traffic & bandwidth collector for Network Ledger."};
                ChangeServiceConfig2W(svc,ServiceConfigDescription,ref desc);
            }
            finally{CloseServiceHandle(svc);}
        }
        finally{CloseServiceHandle(scm);}
    }

    public static void Uninstall()
    {
        nint scm=OpenSCManagerW(null,null,ScManagerAllAccess);
        if(scm==0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            nint svc=OpenServiceW(scm,CollectorService.ServiceName,ServiceStop|ServiceQueryStatus|Delete);
            if(svc==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                ControlService(svc,ServiceControlStop,out _);
                if(!DeleteService(svc)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally{CloseServiceHandle(svc);}
        }
        finally{CloseServiceHandle(scm);}
    }

    public static void Start()
    {
        nint scm=OpenSCManagerW(null,null,ScManagerConnect);
        if(scm==0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            nint svc=OpenServiceW(scm,CollectorService.ServiceName,ServiceStart);
            if(svc==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try{if(!StartServiceW(svc,0,0)) throw new Win32Exception(Marshal.GetLastWin32Error());}
            finally{CloseServiceHandle(svc);}
        }
        finally{CloseServiceHandle(scm);}
    }

    public static void Stop()
    {
        nint scm=OpenSCManagerW(null,null,ScManagerConnect);
        if(scm==0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            nint svc=OpenServiceW(scm,CollectorService.ServiceName,ServiceStop);
            if(svc==0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try{if(!ControlService(svc,ServiceControlStop,out _)) throw new Win32Exception(Marshal.GetLastWin32Error());}
            finally{CloseServiceHandle(svc);}
        }
        finally{CloseServiceHandle(scm);}
    }
}
