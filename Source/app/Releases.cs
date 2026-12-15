using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace NetworkLedger;

enum UpdateStage { Checking, Downloading, Verifying, Installing }

sealed record UpdateProgressReport(UpdateStage Stage,long Completed,long Total,double BytesPerSecond=0)
{
    public double Percent=>Total<=0?0:Math.Clamp(100d*Completed/Total,0d,100d);
}

sealed record ReleasePackage(Version Version,string Name,string Hash,long Bytes)
{
    public override string ToString()=>"Version "+Version;
}

static class Releases
{
    public const string Repository="https://github.com/DesignKF/NetworkLedger";
    public const string Feed="https://api.github.com/repos/DesignKF/NetworkLedger/releases?per_page=50";
    public static readonly Version Current=new(typeof(Releases).Assembly.GetName().Version!.ToString(3));
    public static bool Due(DateTimeOffset now,DateTimeOffset? last,int days)=>days>0 &&
        (last==null || now<last || now>=last.Value.AddDays(days));
    public static string PackageName(Version version,bool installed)=>"NetworkLedger-"+version+(installed?"-win-x64.msi":"-portable-win-x64.zip");
    public static string SetupPackageName(Version version)=>"NetworkLedger-"+version+"-Setup-win-x64.exe";
    public static List<ReleasePackage> Parse(string json,bool installed)
    {
        var packages=new List<ReleasePackage>();
        using var doc=JsonDocument.Parse(json);
        foreach(var item in doc.RootElement.EnumerateArray())
        {
            if(item.GetProperty("draft").GetBoolean() || item.GetProperty("prerelease").GetBoolean()) continue;
            var tag=item.GetProperty("tag_name").GetString();
            if(tag==null || !tag.StartsWith('v') || !Version.TryParse(tag[1..],out var v) || tag!="v"+v ||
                v.Build<0 || v.Revision>=0 || v<new Version(3,0,0)) continue;
            string expected=PackageName(v,installed);
            string? setupName=installed?SetupPackageName(v):null;
            ReleasePackage? msiOrZip=null;
            ReleasePackage? setupPkg=null;
            foreach(var asset in item.GetProperty("assets").EnumerateArray())
            {
                var name=asset.GetProperty("name").GetString();
                if(name==null || (name!=expected && name!=setupName) ||
                    !asset.TryGetProperty("digest",out var prop) ||
                    prop.GetString() is not string digest || !digest.StartsWith("sha256:") || digest.Length!=71 ||
                    !digest[7..].All(char.IsAsciiHexDigit) || !asset.GetProperty("size").TryGetInt64(out long size) ||
                    size is <=0 or >536870912) continue;
                var candidate=new ReleasePackage(v,name,digest[7..],size);
                if(name==setupName) { setupPkg=candidate; break; }
                msiOrZip=candidate;
            }
            if(setupPkg!=null) packages.Add(setupPkg);
            else if(msiOrZip!=null) packages.Add(msiOrZip);
        }
        return packages.OrderByDescending(x=>x.Version).ToList();
    }
    static HttpClient Client(TimeSpan? timeout=null)
    {
        var handler=new SocketsHttpHandler
        {
            AllowAutoRedirect=false,
            UseCookies=false,
            ConnectTimeout=TimeSpan.FromSeconds(20),
            PooledConnectionLifetime=TimeSpan.FromMinutes(2)
        };
        var http=new HttpClient(handler){Timeout=timeout??TimeSpan.FromSeconds(30),MaxResponseContentBufferSize=4*1024*1024};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetworkLedger/"+Current);
        return http;
    }
    public static async Task<List<ReleasePackage>> Check(bool installed,CancellationToken token)
    {
        using var http=Client(TimeSpan.FromSeconds(25));
        var packages=Parse(await http.GetStringAsync(Feed,token).ConfigureAwait(false),installed);
        if(packages.Count==0) throw new IOException("No verified packages are available for this edition.");
        return packages;
    }
    internal static async Task Verify(Stream stream,Stream target,ReleasePackage package,CancellationToken token,
        IProgress<UpdateProgressReport>? progress=null,TimeSpan? stallTimeout=null)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[262144];
        long total=0;
        long lastReportedBytes=0;
        var watch=Stopwatch.StartNew();
        long lastReportMs=-200;
        var readLimit=stallTimeout??TimeSpan.FromSeconds(45);
        progress?.Report(new(UpdateStage.Downloading,0,package.Bytes,0));
        while(true)
        {
            int n;
            using(var readCts=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                readCts.CancelAfter(readLimit);
                try { n=await stream.ReadAsync(buffer,readCts.Token).ConfigureAwait(false); }
                catch(OperationCanceledException) when(!token.IsCancellationRequested)
                {
                    throw new IOException("Download stalled with no data received. Check your connection and try again.");
                }
            }
            if(n==0) break;
            total+=n;
            if(total>package.Bytes) throw new InvalidDataException("Unexpected download size.");
            hash.AppendData(buffer,0,n);
            await target.WriteAsync(buffer.AsMemory(0,n),token).ConfigureAwait(false);
            long elapsedMs=watch.ElapsedMilliseconds;
            if(progress!=null && (elapsedMs-lastReportMs>=120 || total==package.Bytes))
            {
                double secs=Math.Max(0.05,watch.Elapsed.TotalSeconds);
                double rate=total/secs;
                if(total!=lastReportedBytes)
                {
                    progress.Report(new(UpdateStage.Downloading,total,package.Bytes,rate));
                    lastReportedBytes=total;
                    lastReportMs=elapsedMs;
                }
            }
        }
        progress?.Report(new(UpdateStage.Verifying,package.Bytes,package.Bytes,0));
        if(total!=package.Bytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(package.Hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Package verification failed. Nothing was installed.");
    }
    public static async Task Download(ReleasePackage package,Stream target,CancellationToken token,
        IProgress<UpdateProgressReport>? progress=null)
    {
        // Use InfiniteTimeSpan so slow connections downloading 65-85 MiB never trip HttpClient.Timeout;
        // per-request header timeout and per-read stall timeout guard against hung sockets.
        using var http=Client(Timeout.InfiniteTimeSpan);
        Uri uri=new($"{Repository}/releases/download/v{package.Version}/{package.Name}");
        progress?.Report(new(UpdateStage.Downloading,0,package.Bytes,0));
        for(int i=0;i<5;i++)
        {
            if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.UserInfo!="" ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                throw new InvalidDataException("Unexpected release host.");
            using var headerCts=CancellationTokenSource.CreateLinkedTokenSource(token);
            headerCts.CancelAfter(TimeSpan.FromSeconds(30));
            HttpResponseMessage response;
            try
            {
                response=await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,headerCts.Token).ConfigureAwait(false);
            }
            catch(OperationCanceledException) when(!token.IsCancellationRequested)
            {
                throw new IOException("Timed out connecting to GitHub releases. Check your connection and try again.");
            }
            using(response)
            {
                if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {uri=new Uri(uri,location);continue;}
                response.EnsureSuccessStatusCode();
                await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await Verify(input,target,package,token,progress).ConfigureAwait(false);
                return;
            }
        }
        throw new IOException("Too many download redirects.");
    }
    public static void ExtractPortable(Stream package,string folder,IProgress<UpdateProgressReport>? progress=null,CancellationToken token=default)
    {
        package.Position=0;
        using var zip=new ZipArchive(package,ZipArchiveMode.Read,true);
        if(zip.Entries.Count>4000 || zip.Entries.Sum(e=>e.Length)>1500000000 ||
           zip.GetEntry("Network Ledger/NetworkLedger.exe")==null) throw new InvalidDataException("Unexpected ZIP contents.");
        foreach(var entry in zip.Entries)
            if(!entry.FullName.StartsWith("Network Ledger/",StringComparison.Ordinal) || entry.FullName.Contains(':') ||
                entry.FullName.Contains('\\') || entry.FullName.Split('/').Any(part=>part is "." or ".."))
                throw new InvalidDataException("Unsafe file name in release.");
        string root=Path.GetFullPath(folder);
        string rootWithSep=root.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
        var files=zip.Entries.Where(e=>!e.FullName.EndsWith('/')).ToArray();
        long total=files.Length,done=0;
        progress?.Report(new(UpdateStage.Installing,0,total,0));
        long lastMs=-200;
        var watch=Stopwatch.StartNew();
        foreach(var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            string dest=Path.GetFullPath(Path.Combine(root,entry.FullName));
            if(!dest.StartsWith(rootWithSep,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsafe file name in release.");
            if(entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(dest);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest,overwrite:false);
            done++;
            if(progress!=null && (watch.ElapsedMilliseconds-lastMs>=100 || done==total))
            {
                progress.Report(new(UpdateStage.Installing,done,total,0));
                lastMs=watch.ElapsedMilliseconds;
            }
        }
    }
}
