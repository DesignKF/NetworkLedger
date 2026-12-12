using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO.Compression;

namespace NetworkLedger;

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
            foreach(var asset in item.GetProperty("assets").EnumerateArray())
            {
                if(asset.GetProperty("name").GetString()!=expected || !asset.TryGetProperty("digest",out var prop) ||
                    prop.GetString() is not string digest || !digest.StartsWith("sha256:") || digest.Length!=71 ||
                    !digest[7..].All(char.IsAsciiHexDigit) || !asset.GetProperty("size").TryGetInt64(out long size) ||
                    size is <=0 or >536870912) continue;
                packages.Add(new(v,expected,digest[7..],size));break;
            }
        }
        return packages.OrderByDescending(x=>x.Version).ToList();
    }
    static HttpClient Client()
    {
        var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}){Timeout=TimeSpan.FromSeconds(35),MaxResponseContentBufferSize=4*1024*1024};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetworkLedger/"+Current);
        return http;
    }
    public static async Task<List<ReleasePackage>> Check(bool installed,CancellationToken token)
    {
        using var http=Client();
        var packages=Parse(await http.GetStringAsync(Feed,token).ConfigureAwait(false),installed);
        if(packages.Count==0) throw new IOException("No verified packages are available for this edition.");
        return packages;
    }
    internal static async Task Verify(Stream stream,Stream target,ReleasePackage package,CancellationToken token)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[81920];
        long total=0;int n;
        while((n=await stream.ReadAsync(buffer,token).ConfigureAwait(false))!=0)
        {
            total+=n;
            if(total>package.Bytes) throw new InvalidDataException("Unexpected download size.");
            hash.AppendData(buffer,0,n);
            await target.WriteAsync(buffer.AsMemory(0,n),token).ConfigureAwait(false);
        }
        if(total!=package.Bytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(package.Hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Package verification failed. Nothing was installed.");
    }
    public static async Task Download(ReleasePackage package,Stream target,CancellationToken token)
    {
        using var http=Client();
        Uri uri=new($"{Repository}/releases/download/v{package.Version}/{package.Name}");
        for(int i=0;i<4;i++)
        {
            if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.UserInfo!="" ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                throw new InvalidDataException("Unexpected release host.");
            using var response=await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {uri=new Uri(uri,location);continue;}
            response.EnsureSuccessStatusCode();
            await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await Verify(input,target,package,token).ConfigureAwait(false);
            return;
        }
        throw new IOException("Too many download redirects.");
    }
    public static void ExtractPortable(Stream package,string folder)
    {
        package.Position=0;
        using var zip=new ZipArchive(package,ZipArchiveMode.Read,true);
        if(zip.Entries.Count>4000 || zip.Entries.Sum(e=>e.Length)>1500000000 ||
           zip.GetEntry("Network Ledger/NetworkLedger.exe")==null) throw new InvalidDataException("Unexpected ZIP contents.");
        foreach(var entry in zip.Entries)
            if(!entry.FullName.StartsWith("Network Ledger/",StringComparison.Ordinal) || entry.FullName.Contains(':') ||
                entry.FullName.Contains('\\') || entry.FullName.Split('/').Any(part=>part is "." or ".."))
                throw new InvalidDataException("Unsafe file name in release.");
        zip.ExtractToDirectory(folder,false);
    }
}
