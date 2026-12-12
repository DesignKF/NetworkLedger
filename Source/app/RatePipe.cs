using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NetworkLedger;

// One schedule for all matching sockets of an executable, per direction.
// Preserve fractional time and allow a short catch-up window for Windows timer granularity.
sealed class Pacer
{
    double due;
    public int WaitMilliseconds(int bytes,int kib,double now)
    {
        due=Math.Max(due,now-16)+bytes*1000d/(1024d*kib);
        return (int)Math.Max(0,Math.Ceiling(due-now));
    }
}

static class Divert
{
    const string Lib="NetworkLedger.WinDivert";
    static readonly string Folder=Path.Combine(AppContext.BaseDirectory,"WinDivert");
    static readonly Lazy<nint> Module=new(()=>
    {
        if(!Environment.Is64BitProcess) throw new PlatformNotSupportedException("Limits require Windows x64.");
        void Check(string name,string hash)
        {
            using var file=File.OpenRead(Path.Combine(Folder,name));
            if(Convert.ToHexString(SHA256.HashData(file))!=hash)
                throw new InvalidDataException($"Unexpected {name}. Restore the packaged WinDivert files.");
        }
        Check("WinDivert64.sys","8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2");
        Check("WinDivert.dll","C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2");
        return NativeLibrary.Load(Path.Combine(Folder,"WinDivert.dll"));
    });
    static Divert()=>NativeLibrary.SetDllImportResolver(typeof(Divert).Assembly,(name,_,_)=>name==Lib?Module.Value:0);

    [DllImport(Lib,SetLastError=true,ExactSpelling=true)]
    static extern nint WinDivertOpen(string filter,int layer,short priority,ulong flags);
    [DllImport(Lib,SetLastError=true)]
    internal static extern bool WinDivertRecv(nint handle,[Out] byte[] data,uint size,out uint length,[Out] byte[] address);
    [DllImport(Lib,SetLastError=true)]
    internal static extern bool WinDivertSend(nint handle,byte[] data,uint length,out uint sent,byte[] address);
    [DllImport(Lib,SetLastError=true)]
    internal static extern bool WinDivertShutdown(nint handle,int how);
    [DllImport(Lib,SetLastError=true)]
    internal static extern bool WinDivertClose(nint handle);
    [DllImport(Lib,ExactSpelling=true)]
    static extern bool WinDivertHelperCompileFilter(string filter,int layer,nint output,uint size,out nint error,out uint position);

    internal static void CheckFilter(string filter)
    {
        if(!WinDivertHelperCompileFilter(filter,0,0,0,out var error,out var position))
            throw new InvalidOperationException($"Port filter at {position}: {Marshal.PtrToStringAnsi(error)}");
    }
    public static nint Open(string filter,bool block,short priority)
    {
        CheckFilter(filter);
        const ulong Drop=0x0002;
        nint handle=WinDivertOpen(filter,0,priority,block?Drop:0);
        if(handle==-1) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }
}

sealed class RatePipe : IDisposable
{
    readonly nint handle;
    readonly ManualResetEvent stop=new(false);
    readonly Thread? thread;
    public readonly bool Block;
    public readonly string Filter;
    public readonly int KiB;
    public volatile string? Failure;

    public RatePipe(string filter,int kib,bool block,short priority=0)
    {
        Filter=filter;
        KiB=kib;
        Block=block;
        handle=Divert.Open(filter,block,priority);
        // DROP handles are processed entirely in the driver and must never call Recv.
        if(block) return;
        thread=new Thread(Forward){IsBackground=true,Name="Network Ledger rate control"};
        try{thread.Start();}
        catch{Divert.WinDivertClose(handle);throw;}
    }

    void Forward()
    {
        // Only the current matching datagram is held. No content is inspected, modified or saved.
        var data=new byte[65535+40];
        var address=new byte[80];
        var pacing=new Pacer();
        var clock=Stopwatch.StartNew();
        try
        {
            while(Divert.WinDivertRecv(handle,data,(uint)data.Length,out var length,address))
            {
                int delay=pacing.WaitMilliseconds((int)length,KiB,clock.Elapsed.TotalMilliseconds);
                if(delay>0) stop.WaitOne(delay);
                if(!Divert.WinDivertSend(handle,data,length,out var sent,address) || sent!=length)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            int error=Marshal.GetLastWin32Error();
            if(!stop.WaitOne(0)) throw new Win32Exception(error);
        }
        catch(Exception ex)
        {
            Failure=ex.Message;
            Divert.WinDivertShutdown(handle,1);
        }
    }

    public void Dispose()
    {
        if(thread==null){Divert.WinDivertClose(handle);stop.Dispose();return;}
        stop.Set();
        // Let queued packets through without delay before releasing the driver handle.
        if(!Divert.WinDivertShutdown(handle,1)) Divert.WinDivertClose(handle);
        else
        {
            thread.Join();
            Divert.WinDivertClose(handle);
        }
        thread.Join();
        stop.Dispose();
    }
}
