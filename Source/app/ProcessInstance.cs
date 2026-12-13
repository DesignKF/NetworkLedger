using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NetworkLedger;

// Pin one kernel process object. Neither a PID nor an image path identifies a launch.
sealed class ProcessInstance : IDisposable
{
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern SafeProcessHandle OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetProcessTimes(SafeProcessHandle process,out long creation,out long exit,out long kernel,out long user);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process,uint flags,StringBuilder path,ref int length);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern uint WaitForSingleObject(SafeProcessHandle process,uint milliseconds);

    internal SafeProcessHandle Handle {get;}
    internal ProcessInstance(int pid)
    {
        Handle=OpenProcess(0x00100000 | 0x1000,false,pid); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        if(Handle.IsInvalid)
        {
            int error=Marshal.GetLastWin32Error();
            Handle.Dispose();
            throw new Win32Exception(error);
        }
    }
    internal long Created=>GetProcessTimes(Handle,out var created,out _,out _,out _)?created:throw new Win32Exception();
    internal bool Ended=>WaitForSingleObject(Handle,0) switch
    {
        0=>true,258=>false,_=>throw new Win32Exception()
    };
    internal string Image
    {
        get
        {
            int size=32768;
            var buffer=new StringBuilder(size);
            if(!QueryFullProcessImageName(Handle,0,buffer,ref size)) throw new Win32Exception();
            return buffer.ToString();
        }
    }
    public void Dispose()=>Handle.Dispose();
}
