global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;

namespace NetworkLedger;

static class Program
{
    public const string ExitEventName=@"Local\NetworkLedger.Exit";

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor,uint stringSdRevision,out nint securityDescriptor,out uint securityDescriptorSize);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool GetSecurityDescriptorSacl(nint pSecurityDescriptor,out bool lpbSaclPresent,out nint pSacl,out bool lpbSaclDefaulted);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern uint SetSecurityInfo(nint handle,int objectType,uint securityInfo,nint psidOwner,nint psidGroup,nint pDacl,nint pSacl);
    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint hMem);

    internal static bool IsAdministrator()
    {
        if(!OperatingSystem.IsWindows()) return false;
        using var id=WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static void AllowMediumIntegrityAccess(SafeHandle handle)
    {
        if(!OperatingSystem.IsWindows()) return;
        try
        {
            if(!ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;;NW;;;ME)",1,out nint sd,out _)) return;
            try
            {
                if(GetSecurityDescriptorSacl(sd,out bool present,out nint sacl,out _) && present)
                    SetSecurityInfo(handle.DangerousGetHandle(),6,0x00000010,0,0,0,sacl);
            }
            finally{LocalFree(sd);}
        }
        catch { }
    }

    static Mutex CreateUserMutex(string name,out bool created)
    {
        var sec=new MutexSecurity();
        sec.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null),MutexRights.FullControl,AccessControlType.Allow));
        if(WindowsIdentity.GetCurrent().User is { } user)
            sec.AddAccessRule(new MutexAccessRule(user,MutexRights.FullControl,AccessControlType.Allow));
        var m=MutexAcl.Create(true,name,out created,sec);
        AllowMediumIntegrityAccess(m.SafeWaitHandle);
        return m;
    }

    static EventWaitHandle CreateUserEvent(string name,bool manualReset,bool initialState=false)
    {
        var sec=new EventWaitHandleSecurity();
        sec.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null),EventWaitHandleRights.FullControl,AccessControlType.Allow));
        if(WindowsIdentity.GetCurrent().User is { } user)
            sec.AddAccessRule(new EventWaitHandleAccessRule(user,EventWaitHandleRights.FullControl,AccessControlType.Allow));
        var ev=EventWaitHandleAcl.Create(initialState,manualReset?EventResetMode.ManualReset:EventResetMode.AutoReset,name,out _,sec);
        AllowMediumIntegrityAccess(ev.SafeWaitHandle);
        return ev;
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--service",StringComparer.OrdinalIgnoreCase))
        {
            Environment.ExitCode=CollectorService.Run(args);
            return;
        }
        if (args.Contains("--cli",StringComparer.OrdinalIgnoreCase))
        {
            Environment.ExitCode=CliMode.Run(args);
            return;
        }
        if (args.Any(a=>a.Equals("--setup",StringComparison.OrdinalIgnoreCase) ||
                        a.Equals("--install",StringComparison.OrdinalIgnoreCase) ||
                        a.Equals("--modify",StringComparison.OrdinalIgnoreCase) ||
                        a.Equals("--repair",StringComparison.OrdinalIgnoreCase) ||
                        a.Equals("--uninstall",StringComparison.OrdinalIgnoreCase) ||
                        a.Equals("--update",StringComparison.OrdinalIgnoreCase) ||
                        a.Equals("--post-install",StringComparison.OrdinalIgnoreCase) ||
                        a.Equals("--pre-uninstall",StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode=SetupRunner.Run(args);
            return;
        }
        bool tray=args.Contains("--tray",StringComparer.OrdinalIgnoreCase);
        if (!tray && EventWaitHandle.TryOpenExisting(@"Local\NetworkLedger.Show",out var wake))
        {
            using (wake) wake.Set();
            return;
        }
        bool limitedMode=false;
        if (OperatingSystem.IsWindows() && !IsAdministrator())
        {
            if (!args.Contains("--no-elevate",StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=true,Verb="runas"};
                    foreach(var arg in args) psi.ArgumentList.Add(arg);
                    Process.Start(psi);
                    return;
                }
                catch(Win32Exception ex) when(ex.NativeErrorCode==1223)
                {
                    limitedMode=true;
                }
                catch
                {
                    limitedMode=true;
                }
            }
            else limitedMode=true;
        }
        using var mutex = CreateUserMutex(@"Local\NetworkLedger.Instance",out bool first);
        if (!first)
        {
            if (!tray && EventWaitHandle.TryOpenExisting(@"Local\NetworkLedger.Show",out var existing))
                using (existing) existing.Set();
            if(!EventWaitHandle.TryOpenExisting(@"Local\NetworkLedger.Version33",out var current))
                InlineNotice.StartupConflict();
            current?.Dispose();
            return;
        }
        using var version = CreateUserEvent(@"Local\NetworkLedger.Version33",true,false);
        using var show = CreateUserEvent(@"Local\NetworkLedger.Show",false,false);
        using var exitSignal = CreateUserEvent(ExitEventName,true,false);
        AppDomain.CurrentDomain.UnhandledException+=(_,e)=>LogCrash("AppDomain",e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException+=(_,e)=>{LogCrash("Task",e.Exception);e.SetObserved();};
        var app = CreateApplication();
        WindowsToasts.Initialize();
        var ledger = new Ledger(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NetworkLedger","History"));
        var window = new Dashboard(ledger);
        app.DispatcherUnhandledException+=(_,e)=>
        {
            LogCrash("UI",e.Exception);
            e.Handled=true;
            window.ReportUnexpectedError(e.Exception);
        };
        window.Start(show,exitSignal,limitedMode,asyncStartup:true);
        app.SessionEnding+=(_,_)=>window.Shutdown();
        app.Exit+=(_,_)=>window.Shutdown();
        if (!tray) window.Show();
        app.Run();
    }

    internal static void LogCrash(string source,Exception? ex)
    {
        if(ex==null) return;
        try
        {
            var dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NetworkLedger");
            Directory.CreateDirectory(dir);
            var file=Path.Combine(dir,"crash.log");
            if(File.Exists(file) && new FileInfo(file).Length>256*1024) File.WriteAllText(file,"");
            File.AppendAllText(file,$"[{DateTimeOffset.Now:O}] ({source}) {ex}\n\n");
        }
        catch { }
    }

#pragma warning disable WPF0001 // WPF marks the code-only ThemeMode API experimental.
    internal static Application CreateApplication()
    {
        var app=new Application{ThemeMode=ThemeMode.System,ShutdownMode=ShutdownMode.OnExplicitShutdown};
        // Dashboard starts asynchronous reads before Show/Run installs the dispatcher context.
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(app.Dispatcher));
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/NetworkLedger;component/LayoutResources.xaml",UriKind.Relative)});
        Appearance.Apply(app,Appearance.SystemDark);
        return app;
    }
#pragma warning restore WPF0001
}


