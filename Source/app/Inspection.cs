using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics.Eventing.Reader;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace NetworkLedger;

sealed class Countries
{
    readonly List<(UInt128 End,string Code)> v4=new(),v6=new();
    static UInt128 Number(IPAddress ip)
    {
        var bytes=ip.GetAddressBytes();
        return bytes.Length==4?BinaryPrimitives.ReadUInt32BigEndian(bytes):BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }
    public string Lookup(string value)
    {
        var ip=IPAddress.Parse(value);
        if(Usage.IsLocal(ip)) return "Local";
        var list=ip.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork?v4:v6;
        var number=Number(ip);
        int lo=0,hi=list.Count;
        while(lo<hi)
        {
            int n=(lo+hi)/2;
            if(list[n].End<number) lo=n+1; else hi=n;
        }
        return lo==list.Count?"Unknown":list[lo].Code;
    }
    public static Countries Load(string path)
    {
        var data=new Countries();
        using var stream=new GZipStream(File.OpenRead(path),CompressionMode.Decompress);
        using var reader=new StreamReader(stream);
        while(reader.ReadLine() is string line)
        {
            var parts=line.Split(',');
            if(parts.Length!=3 || parts[2].Length!=2 || !parts[2].All(char.IsAsciiLetter) ||
                data.v4.Count+data.v6.Count>2500000) throw new InvalidDataException("Invalid country data.");
            var address=IPAddress.Parse(parts[0]);
            var ranges=address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork?data.v4:data.v6;
            var first=Number(address);var last=Number(IPAddress.Parse(parts[1]));
            if(last<first || ranges.Count>0 && first<=ranges[^1].End) throw new InvalidDataException("Unexpected country range.");
            if(first>0 && (ranges.Count==0 || ranges[^1].End<first-1)) ranges.Add((first-1,"Unknown"));
            ranges.Add((last,parts[2]));
        }
        if(data.v4.Count<1000 || data.v6.Count<1000) throw new InvalidDataException("Country data is incomplete.");
        return data;
    }
    public static async Task<Countries> Download(string path,CancellationToken token)
    {
        using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(90),MaxResponseContentBufferSize=32*1024*1024};
        string date=DateTime.UtcNow.ToString("yyyy-MM",System.Globalization.CultureInfo.InvariantCulture);
        var content=await http.GetByteArrayAsync($"https://download.db-ip.com/free/dbip-country-lite-{date}.csv.gz",token);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path+".tmp",content,token);
        var data=Load(path+".tmp");
        File.Move(path+".tmp",path,true);
        return data;
    }
}

sealed record SignatureInfo(bool Signed,bool Trusted,string Publisher,string Summary);
sealed record EndpointInfo(string Ip,string ReverseDns,string NetworkName,string OrgName,string Country)
{
    public string Summary
    {
        get
        {
            var parts=new List<string>{"Endpoint · "+Ip};
            if(ReverseDns!="") parts.Add("Reverse DNS · "+ReverseDns);
            if(OrgName!="" || NetworkName!="") parts.Add("Owner · "+string.Join(" / ",new[]{OrgName,NetworkName}.Where(s=>s!="").Distinct()));
            if(Country!="") parts.Add("Registry country · "+Country);
            return string.Join("\n",parts);
        }
    }
}

static class Inspection
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetPackageFullName(SafeProcessHandle process,ref int length,StringBuilder fullName);

    [DllImport("wintrust.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern int WinVerifyTrust(nint hwnd,[MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID,ref WinTrustData pWVTData);
    [DllImport("wintrust.dll")]
    static extern nint WTHelperProvDataFromStateData(nint hStateData);
    [DllImport("wintrust.dll")]
    static extern nint WTHelperGetProvSignerFromChain(nint pProvData,uint idxSigner,bool fCounterSigner,uint idxCounterSigner);
    [DllImport("wintrust.dll")]
    static extern nint WTHelperGetProvCertFromChain(nint pSgnr,uint idxCert);
    [DllImport("crypt32.dll",CharSet=CharSet.Unicode)]
    static extern uint CertGetNameStringW(nint pCertContext,uint dwType,uint dwFlags,nint pvTypePara,StringBuilder pszNameString,uint cchNameString);

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct WinTrustFileInfo
    {
        public uint StructSize;
        public string FilePath;
        public nint File;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct WinTrustData
    {
        public uint StructSize;
        public nint PolicyCallbackData;
        public nint SIPClientData;
        public uint UIChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public nint FileInfo;
        public uint StateAction;
        public nint StateData;
        public string? URLReference;
        public uint ProvFlags;
        public uint UIContext;
        public nint SignatureSettings;
    }

    static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    static readonly ConcurrentDictionary<string,(long Length,long Mtime,string Hash)> shaCache = new(StringComparer.OrdinalIgnoreCase);

    public const string Ended="This process has ended. You can still view its recorded activity.";
    public const string Unverified="The original process cannot be verified. You can still view its recorded activity.";

    public static SignatureInfo VerifySignature(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
            return new(false,false,"","Unavailable");
        var fileInfo = new WinTrustFileInfo { StructSize = (uint)Marshal.SizeOf<WinTrustFileInfo>(), FilePath = path };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        var data = new WinTrustData();
        try
        {
            Marshal.StructureToPtr(fileInfo,filePtr,false);
            data = new WinTrustData
            {
                StructSize = (uint)Marshal.SizeOf<WinTrustData>(),
                UIChoice = 2, // WTD_UI_NONE
                RevocationChecks = 0, // WTD_REVOKE_NONE (offline fast check)
                UnionChoice = 1, // WTD_CHOICE_FILE
                FileInfo = filePtr,
                StateAction = 1, // WTD_STATEACTION_VERIFY
                ProvFlags = 0x1000 // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            int status = WinVerifyTrust(0,GenericVerifyV2,ref data);
            const int TrustENoSignature = unchecked((int)0x800B0100);
            if (status == TrustENoSignature)
                return new(false,false,"","Unsigned");
            string publisher = "";
            if (data.StateData != 0)
            {
                nint prov = WTHelperProvDataFromStateData(data.StateData);
                nint signer = prov != 0 ? WTHelperGetProvSignerFromChain(prov,0,false,0) : 0;
                nint certHolder = signer != 0 ? WTHelperGetProvCertFromChain(signer,0) : 0;
                nint pCert = certHolder != 0 ? Marshal.ReadIntPtr(certHolder,IntPtr.Size) : 0;
                if (pCert != 0)
                {
                    var sb = new StringBuilder(256);
                    if (CertGetNameStringW(pCert,4,0,0,sb,(uint)sb.Capacity) > 1)
                        publisher = sb.ToString();
                }
            }
            bool trusted = status == 0;
            string label = trusted
                ? (publisher != "" ? $"Verified · {publisher}" : "Verified signature")
                : (publisher != "" ? $"Untrusted signature · {publisher} (0x{status:X8})" : $"Untrusted signature (0x{status:X8})");
            return new(true,trusted,publisher,label);
        }
        catch (Exception) { return new(false,false,"","Signature check unavailable"); }
        finally
        {
            if (data.StateData != 0)
            {
                data.StateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(0,GenericVerifyV2,ref data);
            }
            Marshal.FreeHGlobal(filePtr);
        }
    }

    public static string FileSha256(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 512L*1024*1024) return "Unavailable";
            long mtime = info.LastWriteTimeUtc.Ticks;
            if (shaCache.TryGetValue(path,out var cached) && cached.Length == info.Length && cached.Mtime == mtime)
                return cached.Hash;
            using var stream = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite,65536,FileOptions.SequentialScan);
            var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (shaCache.Count >= 512) shaCache.Clear();
            shaCache[path] = (info.Length,mtime,hash);
            return hash;
        }
        catch (Exception) { return "Unavailable"; }
    }

    public static string Describe(Flow f,Func<Flow,ProcessInstance,string>? read=null)
    {
        if(f.Key.Pid<=0) return Unverified;
        ProcessInstance process;
        try{process=new ProcessInstance(f.Key.Pid);}
        catch(Win32Exception ex) when(ex.NativeErrorCode is 87 or 1168){return Ended;}
        using(process)
        {
            try
            {
                if(process.Ended) return Ended;
                var created=process.Created;
                if(f.Key.ProcessCreated==0)
                    return created>f.Start.UtcDateTime.ToFileTimeUtc()?Ended:Unverified;
                if(created!=f.Key.ProcessCreated) return Ended;
                if(!string.Equals(process.Image,f.Key.App,StringComparison.OrdinalIgnoreCase)) return Unverified;
                if(process.Ended) return Ended;
                var result=(read??ReadDetails)(f,process);
                // WMI exposes service associations by PID only. Discard everything if
                // the pinned process stopped while that snapshot was being collected.
                return process.Ended?Ended:result;
            }
            catch(Exception) when(process.Ended){return Ended;}
        }
    }
    static string ReadDetails(Flow f,ProcessInstance process)
    {
        int size=512;
        var buffer=new StringBuilder(size);
        string package=GetPackageFullName(process.Handle,ref size,buffer)==0?buffer.ToString():"No package reported";
        string user=ProcessUsers.Sid(process.Handle) is string sid?ProcessUsers.Account(sid):"Unavailable";
        if(process.Ended) return Ended;
        dynamic locator=Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator",true)!)!;
        dynamic service=locator.ConnectServer(".",@"root\cimv2");
        var list=new List<string>();
        if(process.Ended) return Ended;
        foreach(dynamic item in service.ExecQuery("SELECT DisplayName FROM Win32_Service WHERE ProcessId="+f.Key.Pid))
            list.Add((string)item.DisplayName);
        string cmdLine = "Unavailable", parentLabel = "Unavailable";
        if(process.Ended) return Ended;
        foreach(dynamic item in service.ExecQuery("SELECT CommandLine,ParentProcessId FROM Win32_Process WHERE ProcessId="+f.Key.Pid))
        {
            if(item.CommandLine is string cmd && !string.IsNullOrWhiteSpace(cmd))
                cmdLine = cmd.Length > 260 ? cmd[..257] + "…" : cmd;
            if(item.ParentProcessId is uint ppid && ppid > 0)
            {
                string parentName = "";
                try
                {
                    using var parent = new ProcessInstance((int)ppid);
                    if(!parent.Ended) parentName = Usage.FileName(parent.Image);
                }
                catch(Exception) { }
                parentLabel = parentName == "" ? $"PID {ppid}" : $"{parentName} (PID {ppid})";
            }
            break;
        }
        if(process.Ended) return Ended;
        var sig = VerifySignature(f.Key.App).Summary;
        var sha = FileSha256(f.Key.App);
        return $"Account · {user}\nPackage · {package}\nWindows services · {(list.Count==0?"None reported":string.Join(", ",list))}\n"+
            $"Parent · {parentLabel}\nCommand line · {cmdLine}\nSignature · {sig}\nSHA-256 · {sha}\n"+
            $"First seen · {f.Start:g}\nLast seen · {f.Last:g}";
    }

    public static async Task<EndpointInfo> LookupEndpoint(string ipText,CancellationToken token,HttpMessageHandler? handler=null)
    {
        if(!IPAddress.TryParse(ipText,out var ip)) throw new ArgumentException("Invalid IP address.");
        if(Usage.IsLocal(ip)) return new(ip.ToString(),"","Local network","","");
        string reverse = "";
        try
        {
            var entry = await Dns.GetHostEntryAsync(ip).WaitAsync(TimeSpan.FromSeconds(4),token);
            reverse = entry.HostName ?? "";
        }
        catch(Exception) { }

        string netName = "", orgName = "", country = "";
        try
        {
            using var http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 512*1024 };
            Uri uri = new("https://rdap.org/ip/"+Uri.EscapeDataString(ip.ToString()));
            for(int hop=0;hop<4;hop++)
            {
                if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.UserInfo!="") break;
                using var resp = await http.GetAsync(uri,token);
                if((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } next)
                {
                    uri = new Uri(uri,next);
                    continue;
                }
                if(!resp.IsSuccessStatusCode) break;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
                var root = doc.RootElement;
                if(root.TryGetProperty("name",out var n) && n.ValueKind==JsonValueKind.String) netName = n.GetString() ?? "";
                if(root.TryGetProperty("country",out var c) && c.ValueKind==JsonValueKind.String) country = c.GetString() ?? "";
                if(root.TryGetProperty("entities",out var entities) && entities.ValueKind==JsonValueKind.Array)
                {
                    foreach(var ent in entities.EnumerateArray())
                    {
                        if(!ent.TryGetProperty("vcardArray",out var vcard) || vcard.ValueKind!=JsonValueKind.Array || vcard.GetArrayLength()<2) continue;
                        foreach(var field in vcard[1].EnumerateArray())
                        {
                            if(field.ValueKind==JsonValueKind.Array && field.GetArrayLength()>=4 &&
                                field[0].GetString()=="fn" && field[3].ValueKind==JsonValueKind.String)
                            {
                                orgName = field[3].GetString() ?? "";
                                break;
                            }
                        }
                        if(orgName!="") break;
                    }
                }
                break;
            }
        }
        catch(Exception) { }
        return new(ip.ToString(),reverse,netName,orgName,country);
    }

    public sealed record Decision(DateTime? Time,string Action,string App,string Source,string Destination,string Protocol);
    public static List<Decision> FirewallEvents()
    {
        var items=new List<Decision>();
        using var log=new EventLogReader(new EventLogQuery("Security",PathType.LogName,
            "*[System[Provider[@Name='Microsoft-Windows-Security-Auditing'] and (EventID=5156 or EventID=5157)]]"){ReverseDirection=true});
        while(items.Count<500)
        {
            using var item=log.ReadEvent();
            if(item==null) break;
            var fields=XElement.Parse(item.ToXml()).Descendants().Where(n=>n.Name.LocalName=="Data")
                .ToDictionary(n=>(string)n.Attribute("Name")!,n=>n.Value);
            string Get(string field)=>fields.GetValueOrDefault(field)??"";
            items.Add(new(item.TimeCreated,item.Id==5156?"Allowed":"Blocked",Get("Application"),
                Get("SourceAddress")+":"+Get("SourcePort"),Get("DestAddress")+":"+Get("DestPort"),
                Get("Protocol") switch{"6"=>"TCP","17"=>"UDP",var n=>n}));
        }
        return items;
    }
}
