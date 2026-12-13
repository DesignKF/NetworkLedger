using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace NetworkLedger;

sealed class SecretVault
{
    readonly string file;
    readonly Func<byte[],byte[]> protect;
    readonly Func<byte[],byte[]> unprotect;
    readonly Dictionary<string,string> entries = new(StringComparer.Ordinal);
    readonly object gate = new();
    bool loaded;
    public string? Error { get; private set; }

    public SecretVault(string historyDirectory,Func<byte[],byte[]>? protect=null,Func<byte[],byte[]>? unprotect=null)
    {
        file = Path.GetFullPath(Path.Combine(historyDirectory,"..","vault.json"));
        this.protect = protect ?? DpapiProtect;
        this.unprotect = unprotect ?? DpapiUnprotect;
    }

    void EnsureLoaded()
    {
        if (loaded) return;
        loaded = true;
        if (!File.Exists(file)) return;
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(file)) ?? throw new InvalidDataException();
            foreach (var (k,v) in raw)
            {
                if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(v)) throw new InvalidDataException("Invalid vault entry.");
                entries[k] = v;
            }
            Error = null;
        }
        catch (Exception ex) { Error = "Check vault.json. " + ex.Message; }
    }

    public string? Get(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        lock (gate)
        {
            EnsureLoaded();
            if (!entries.TryGetValue(key,out var encoded)) return null;
            try
            {
                var plain = unprotect(Convert.FromBase64String(encoded));
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception) { return null; }
        }
    }

    public void Set(string key,string secret)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Invalid key.");
        lock (gate)
        {
            EnsureLoaded();
            if (Error != null) throw new IOException("Repair or remove vault.json before saving encrypted credentials.");
            var cipher = protect(Encoding.UTF8.GetBytes(secret));
            entries[key] = Convert.ToBase64String(cipher);
            Persist();
        }
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (gate)
        {
            EnsureLoaded();
            if (Error != null) throw new IOException("Repair or remove vault.json before modifying encrypted credentials.");
            if (!entries.Remove(key)) return false;
            Persist();
            return true;
        }
    }

    public string[] Keys(string prefix="")
    {
        lock (gate)
        {
            EnsureLoaded();
            return entries.Keys.Where(k=>k.StartsWith(prefix,StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        }
    }

    void Persist()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file+".tmp";
        File.WriteAllText(temp,JsonSerializer.Serialize(entries));
        File.Move(temp,file,true);
    }

    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("NetworkLedger.Vault.v1");

    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob { public int cbData; public nint pbData; }

    [DllImport("crypt32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    static extern bool CryptProtectData(ref DataBlob dataIn,string? description,ref DataBlob entropy,nint reserved,nint prompt,int flags,out DataBlob dataOut);

    [DllImport("crypt32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref DataBlob dataIn,nint description,ref DataBlob entropy,nint reserved,nint prompt,int flags,out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint ptr);

    static byte[] DpapiProtect(byte[] plain) => Transform(plain,true);
    static byte[] DpapiUnprotect(byte[] cipher) => Transform(cipher,false);

    static byte[] Transform(byte[] input,bool encrypt)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI encryption requires Windows.");
        var inHandle = GCHandle.Alloc(input,GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(Entropy,GCHandleType.Pinned);
        var outBlob = default(DataBlob);
        try
        {
            var inBlob = new DataBlob { cbData = input.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entBlob = new DataBlob { cbData = Entropy.Length, pbData = entHandle.AddrOfPinnedObject() };
            const int CryptProtectUiForbidden = 0x1;
            bool ok = encrypt
                ? CryptProtectData(ref inBlob,"Network Ledger",ref entBlob,0,0,CryptProtectUiForbidden,out outBlob)
                : CryptUnprotectData(ref inBlob,0,ref entBlob,0,0,CryptProtectUiForbidden,out outBlob);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            var output = new byte[outBlob.cbData];
            if (outBlob.cbData > 0) Marshal.Copy(outBlob.pbData,output,0,outBlob.cbData);
            return output;
        }
        finally
        {
            if (outBlob.pbData != 0) LocalFree(outBlob.pbData);
            if (inHandle.IsAllocated) inHandle.Free();
            if (entHandle.IsAllocated) entHandle.Free();
        }
    }
}
