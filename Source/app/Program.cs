global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;
using System.Windows;

namespace NetworkLedger;

static class Program
{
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
        using var mutex = new Mutex(true,@"Local\NetworkLedger.Instance",out bool first);
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\NetworkLedger.Show",out var existing))
                using (existing) existing.Set();
            if(!EventWaitHandle.TryOpenExisting(@"Local\NetworkLedger.Version33",out var current))
                InlineNotice.StartupConflict();
            current?.Dispose();
            return;
        }
        using var version = new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\NetworkLedger.Version33");
        using var show = new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\NetworkLedger.Show");
        var app = CreateApplication();
        var ledger = new Ledger(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NetworkLedger","History"));
        var window = new Dashboard(ledger);
        window.Start(show);
        app.SessionEnding+=(_,_)=>window.Shutdown();
        app.Exit+=(_,_)=>window.Shutdown();
        if (!args.Contains("--tray",StringComparer.OrdinalIgnoreCase)) window.Show();
        app.Run();
    }

#pragma warning disable WPF0001 // WPF marks the code-only ThemeMode API experimental.
    internal static Application CreateApplication()
    {
        var app=new Application{ThemeMode=ThemeMode.System,ShutdownMode=ShutdownMode.OnExplicitShutdown};
        // Dashboard starts asynchronous reads before Show/Run installs the dispatcher context.
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(app.Dispatcher));
        Appearance.Apply(app,Appearance.SystemDark);
        return app;
    }
#pragma warning restore WPF0001
}


