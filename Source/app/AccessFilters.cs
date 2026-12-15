using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace NetworkLedger;

// Dynamic Windows Filtering Platform session. No packet copies, polling thread or
// persistent filters. A private sublayer keeps permits subordinate to other firewalls.
sealed class AccessFilters : IDisposable
{
    const string Api="fwpuclnt.dll";
    const uint UInt32Type=3,UInt64Type=4,Bytes16=11,Blob=12,RangeType=258;
    const uint Equal=0,InRange=5,FlagsAll=6,FlagsNone=8,Loopback=1;
    const uint Block=0x1001,Permit=0x1002;
    static readonly Guid AppId=new("d78e1e87-8644-4ea5-9437-d809ecefc971"),
        Flags=new("632ce23b-5167-435c-86d7-e903684aa80c"),
        Interface=new("4cd62a49-59c3-4969-b7f3-bda5d32890a4"),
        Remote=new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
    static readonly (Guid Layer,bool V6)[] Layers=[
        (new("c38d57d1-05a7-4c33-904f-7fbceee60e82"),false), // ALE_AUTH_CONNECT
        (new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"),true),
        (new("e1cd9fe7-f4b5-4273-96c0-592e487b8650"),false), // ALE_AUTH_RECV_ACCEPT
        (new("a3b42c97-9f04-4672-b87e-cee9c483257f"),true)];

    // fwpmtypes.h / fwptypes.h, Windows x64. Unused union members stay zero.
    [StructLayout(LayoutKind.Explicit,Size=72)]
    struct Session { [FieldOffset(32)] public uint Flags; [FieldOffset(36)] public uint Timeout; }
    [StructLayout(LayoutKind.Explicit,Size=72)]
    struct SubLayer
    {
        [FieldOffset(0)] public Guid Key;
        [FieldOffset(16)] public nint Name;
        [FieldOffset(64)] public ushort Weight;
    }
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Value(uint Type,nint Data);
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Condition(Guid Key,uint Match,Value Value);
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Bounds(Value Low,Value High);
    [StructLayout(LayoutKind.Explicit,Size=200)]
    struct Filter
    {
        [FieldOffset(16)] public nint Name;
        [FieldOffset(64)] public Guid Layer;
        [FieldOffset(80)] public Guid SubLayer;
        [FieldOffset(96)] public Value Weight;
        [FieldOffset(112)] public int Count;
        [FieldOffset(120)] public nint Conditions;
        [FieldOffset(128)] public uint Action;
    }
    [DllImport(Api)] static extern uint FwpmEngineOpen0(nint server,uint auth,nint identity,ref Session session,out nint engine);
    [DllImport(Api)] static extern uint FwpmEngineClose0(nint engine);
    [DllImport(Api)] static extern uint FwpmSubLayerAdd0(nint engine,ref SubLayer layer,nint security);
    [DllImport(Api)] static extern uint FwpmTransactionBegin0(nint engine,uint flags);
    [DllImport(Api)] static extern uint FwpmTransactionCommit0(nint engine);
    [DllImport(Api)] static extern uint FwpmTransactionAbort0(nint engine);
    [DllImport(Api)] static extern uint FwpmFilterDeleteById0(nint engine,ulong id);
    [DllImport(Api)] static extern uint FwpmFilterAdd0(nint engine,ref Filter filter,nint security,out ulong id);
    [DllImport(Api,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern uint FwpmGetAppIdFromFileName0(string path,out nint appId);
    [DllImport(Api)] static extern void FwpmFreeMemory0(ref nint memory);
    [DllImport("iphlpapi.dll")] static extern uint ConvertInterfaceGuidToLuid(ref Guid id,out ulong luid);

    static void Check(uint status)
    {
        if(status!=0) throw new Win32Exception((int)status,$"Windows filtering error 0x{status:X8}. "+new Win32Exception((int)status).Message);
    }
    sealed class Pins : IDisposable
    {
        readonly List<GCHandle> handles=[];
        public nint Pin(object value)
        {
            var handle=GCHandle.Alloc(value,GCHandleType.Pinned);
            handles.Add(handle);
            return handle.AddrOfPinnedObject();
        }
        public Value Address(IPAddress ip)
        {
            byte[] bytes=ip.GetAddressBytes();
            return bytes.Length==4?new(UInt32Type,(nint)BinaryPrimitives.ReadUInt32BigEndian(bytes)):new(Bytes16,Pin(bytes));
        }
        public void Dispose(){foreach(var handle in handles) handle.Free();}
    }

    readonly Guid key=Guid.NewGuid();
    nint engine;
    List<ulong> installed=[];
    public void Dispose()
    {
        if(engine!=0) FwpmEngineClose0(engine);
        engine=0;
        installed.Clear();
    }
    void Open()
    {
        if(IntPtr.Size!=8) throw new PlatformNotSupportedException("Access rules require 64-bit Windows.");
        using var pins=new Pins();
        var session=new Session{Flags=1,Timeout=3000};
        Check(FwpmEngineOpen0(0,10,0,ref session,out engine));
        var layer=new SubLayer{Key=key,Name=pins.Pin("Network Ledger access"),Weight=0x4000};
        try { Check(FwpmSubLayerAdd0(engine,ref layer,0)); }
        catch { Dispose();throw; }
    }

    internal void Replace(IEnumerable<(AccessRule Rule,Guid Adapter)> plan)
    {
        var entries=plan.ToArray();
        if(entries.Length==0){Dispose();return;}
        if(engine==0) Open();
        var next=new List<ulong>();
        Check(FwpmTransactionBegin0(engine,0));
        try
        {
            foreach(var id in installed) Check(FwpmFilterDeleteById0(engine,id));
            foreach(var (rule,adapter) in entries)
            {
                Check(FwpmGetAppIdFromFileName0(rule.Path,out var app));
                try { Add(rule,adapter,app,next); }
                finally { FwpmFreeMemory0(ref app); }
            }
            Check(FwpmTransactionCommit0(engine));
            installed=next;
        }
        catch { FwpmTransactionAbort0(engine);throw; }
    }
    void Add(AccessRule rule,Guid adapter,nint app,List<ulong> next)
    {
        using var pins=new Pins();
        var conditions=new Condition[4];
        int count=0;
        conditions[count++]=new(AppId,Equal,new(Blob,app));
        if(adapter!=Guid.Empty)
        {
            Check(ConvertInterfaceGuidToLuid(ref adapter,out ulong luid));
            conditions[count++]=new(Interface,Equal,new(UInt64Type,pins.Pin(luid)));
        }
        if(rule.Scope!=AccessScope.All)
            conditions[count++]=new(Flags,rule.Scope==AccessScope.Local?FlagsAll:FlagsNone,new(UInt32Type,(nint)Loopback));
        var filter=new Filter{
            Name=pins.Pin("Network Ledger · "+rule.Action+" "+rule.ScopeName),
            SubLayer=key,Weight=new(UInt64Type,pins.Pin((ulong)(2*rule.Priority+(rule.Block?2:1)))),
            Conditions=pins.Pin(conditions),Action=rule.Block?Block:Permit
        };
        foreach(var (layer,v6) in Layers)
        {
            filter.Layer=layer;
            var ranges=AccessRanges.For(rule.Scope,v6);
            filter.Count=count+(ranges.Length==0?0:1);
            if(ranges.Length==0) Install(ref filter,next);
            foreach(var span in ranges)
            {
                var bounds=new Bounds(pins.Address(span.First),pins.Address(span.Last));
                conditions[count]=new(Remote,InRange,new(RangeType,pins.Pin(bounds)));
                Install(ref filter,next);
            }
        }
    }
    void Install(ref Filter filter,List<ulong> next)
    {
        Check(FwpmFilterAdd0(engine,ref filter,0,out var id));
        next.Add(id);
    }
}
