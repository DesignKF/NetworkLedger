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
        using var mutex = new Mutex(true,@"Local\NetworkLedger.Instance",out bool first);
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\NetworkLedger.Show",out var existing))
                using (existing) existing.Set();
            if(!EventWaitHandle.TryOpenExisting(@"Local\NetworkLedger.Version32",out var current))
                MessageBox.Show("Another version of Network Ledger is running. Choose Settings > Quit Network Ledger in that version, then open version 3.2 again.","Network Ledger",MessageBoxButton.OK,MessageBoxImage.Information);
            current?.Dispose();
            return;
        }
        using var version = new EventWaitHandle(false,EventResetMode.ManualReset,@"Local\NetworkLedger.Version32");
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


