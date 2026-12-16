using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
    const int ReadBufferBytes=524288;
    const int ParallelConnections=8;
    const long MinParallelBytes=2*1024*1024;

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
    static HttpClient Client(TimeSpan? timeout=null,int maxConnections=16)
    {
        var handler=new SocketsHttpHandler
        {
            AllowAutoRedirect=false,
            UseCookies=false,
            ConnectTimeout=TimeSpan.FromSeconds(15),
            PooledConnectionLifetime=TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer=maxConnections,
            EnableMultipleHttp2Connections=true,
            AutomaticDecompression=DecompressionMethods.None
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
        byte[] buffer=ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        long total=0;
        long lastReportedBytes=0;
        var watch=Stopwatch.StartNew();
        long lastReportMs=-200;
        var readLimit=stallTimeout??TimeSpan.FromSeconds(45);
        long lastActivityMs=watch.ElapsedMilliseconds;
        using var stallCts=CancellationTokenSource.CreateLinkedTokenSource(token);
        var watchdog=RunStallWatchdog(()=>Volatile.Read(ref lastActivityMs),watch,readLimit,stallCts,token);
        try
        {
            progress?.Report(new(UpdateStage.Downloading,0,package.Bytes,0));
            while(true)
            {
                int n;
                try { n=await stream.ReadAsync(buffer.AsMemory(0,ReadBufferBytes),stallCts.Token).ConfigureAwait(false); }
                catch(OperationCanceledException) when(!token.IsCancellationRequested)
                {
                    throw new IOException("Download stalled with no data received. Check your connection and try again.");
                }
                if(n==0) break;
                Volatile.Write(ref lastActivityMs,watch.ElapsedMilliseconds);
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
        finally
        {
            stallCts.Cancel();
            try { await watchdog.ConfigureAwait(false); } catch { }
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    static Task RunStallWatchdog(Func<long> getLastActivityMs,Stopwatch watch,TimeSpan readLimit,CancellationTokenSource stallCts,CancellationToken token)
    {
        long limitMs=(long)Math.Max(50,readLimit.TotalMilliseconds);
        int pollMs=(int)Math.Clamp(limitMs/4,25,1000);
        return Task.Run(async ()=>
        {
            try
            {
                while(!stallCts.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    await Task.Delay(pollMs,stallCts.Token).ConfigureAwait(false);
                    if(watch.ElapsedMilliseconds-getLastActivityMs()>=limitMs)
                    {
                        stallCts.Cancel();
                        break;
                    }
                }
            }
            catch(OperationCanceledException) { }
        },CancellationToken.None);
    }

    static void ValidateReleaseUri(Uri uri)
    {
        if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.UserInfo!="" ||
            uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
            throw new InvalidDataException("Unexpected release host.");
    }

    static async Task<HttpResponseMessage> SendWithTimeout(HttpClient http,Func<HttpRequestMessage> makeRequest,CancellationToken token)
    {
        using var req=makeRequest();
        using var headerCts=CancellationTokenSource.CreateLinkedTokenSource(token);
        headerCts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,headerCts.Token).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        {
            throw new IOException("Timed out connecting to GitHub releases. Check your connection and try again.");
        }
    }

    public static Task Download(ReleasePackage package,Stream target,CancellationToken token,
        IProgress<UpdateProgressReport>? progress=null)
    {
        Uri uri=new($"{Repository}/releases/download/v{package.Version}/{package.Name}");
        return DownloadFromUri(uri,package,target,token,progress);
    }

    internal static async Task DownloadFromUri(Uri initialUri,ReleasePackage package,Stream target,CancellationToken token,
        IProgress<UpdateProgressReport>? progress=null,bool allowLocalHttp=false)
    {
        using var http=Client(Timeout.InfiniteTimeSpan,ParallelConnections*2);
        Uri uri=initialUri;
        progress?.Report(new(UpdateStage.Downloading,0,package.Bytes,0));
        bool tryRange=target.CanSeek && package.Bytes>=MinParallelBytes;

        for(int i=0;i<5;i++)
        {
            if(!allowLocalHttp) ValidateReleaseUri(uri);
            var response=await SendWithTimeout(http,()=>
            {
                var req=new HttpRequestMessage(HttpMethod.Get,uri);
                if(tryRange) req.Headers.Range=new RangeHeaderValue(0,0);
                return req;
            },token).ConfigureAwait(false);

            using(response)
            {
                if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    uri=new Uri(uri,location);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if(tryRange && response.StatusCode==HttpStatusCode.PartialContent &&
                    response.Content.Headers.ContentRange is { HasLength:true, Length: var len } && len==package.Bytes)
                {
                    await using var probe=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    byte[] firstByte=new byte[1];
                    int read=await probe.ReadAsync(firstByte,token).ConfigureAwait(false);
                    if(read==1)
                    {
                        await DownloadSegmented(http,uri,firstByte[0],package,target,token,progress).ConfigureAwait(false);
                        return;
                    }
                }
                await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await Verify(input,target,package,token,progress).ConfigureAwait(false);
                return;
            }
        }
        throw new IOException("Too many download redirects.");
    }

    static async Task DownloadSegmented(HttpClient http,Uri uri,byte firstByte,ReleasePackage package,Stream target,
        CancellationToken token,IProgress<UpdateProgressReport>? progress)
    {
        target.SetLength(package.Bytes);
        var fs=target as FileStream;
        var writeLock=fs==null?new object():null;
        if(fs!=null) await RandomAccess.WriteAsync(fs.SafeFileHandle,new byte[]{firstByte},0,token).ConfigureAwait(false);
        else { target.Position=0; target.WriteByte(firstByte); }

        long chunkSize=Math.Clamp(package.Bytes/24,1024*1024,4*1024*1024);
        var chunks=new ConcurrentQueue<(long Start,long End)>();
        for(long pos=1;pos<package.Bytes;pos+=chunkSize)
            chunks.Enqueue((pos,Math.Min(package.Bytes-1,pos+chunkSize-1)));

        long downloaded=1;
        long lastReportedBytes=1;
        long lastReportMs=0;
        object reportLock=new();
        var watch=Stopwatch.StartNew();
        long lastActivityMs=watch.ElapsedMilliseconds;
        using var stallCts=CancellationTokenSource.CreateLinkedTokenSource(token);
        var watchdog=RunStallWatchdog(()=>Volatile.Read(ref lastActivityMs),watch,TimeSpan.FromSeconds(45),stallCts,token);

        async Task Worker()
        {
            byte[] buf=ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
            try
            {
                while(!stallCts.IsCancellationRequested && chunks.TryDequeue(out var chunk))
                {
                    long offset=chunk.Start;
                    for(int attempt=0;;attempt++)
                    {
                        try
                        {
                            using var resp=await SendWithTimeout(http,()=>
                            {
                                var req=new HttpRequestMessage(HttpMethod.Get,uri);
                                req.Headers.Range=new RangeHeaderValue(offset,chunk.End);
                                return req;
                            },stallCts.Token).ConfigureAwait(false);

                            if(resp.StatusCode!=HttpStatusCode.PartialContent)
                                throw new IOException($"Unexpected HTTP status {(int)resp.StatusCode} for range request.");

                            await using var stream=await resp.Content.ReadAsStreamAsync(stallCts.Token).ConfigureAwait(false);
                            while(offset<=chunk.End)
                            {
                                int want=(int)Math.Min(ReadBufferBytes,chunk.End-offset+1);
                                int n=await stream.ReadAsync(buf.AsMemory(0,want),stallCts.Token).ConfigureAwait(false);
                                if(n==0) break;
                                Volatile.Write(ref lastActivityMs,watch.ElapsedMilliseconds);
                                if(fs!=null)
                                    await RandomAccess.WriteAsync(fs.SafeFileHandle,buf.AsMemory(0,n),offset,token).ConfigureAwait(false);
                                else
                                    lock(writeLock!) { target.Position=offset; target.Write(buf,0,n); }
                                offset+=n;
                                long total=Interlocked.Add(ref downloaded,n);
                                if(progress!=null)
                                {
                                    long nowMs=watch.ElapsedMilliseconds;
                                    if(nowMs-Volatile.Read(ref lastReportMs)>=120 || total==package.Bytes)
                                    {
                                        lock(reportLock)
                                        {
                                            nowMs=watch.ElapsedMilliseconds;
                                            if((nowMs-lastReportMs>=120 || total==package.Bytes) && total!=lastReportedBytes)
                                            {
                                                double secs=Math.Max(0.05,watch.Elapsed.TotalSeconds);
                                                progress.Report(new(UpdateStage.Downloading,total,package.Bytes,total/secs));
                                                lastReportedBytes=total;
                                                lastReportMs=nowMs;
                                            }
                                        }
                                    }
                                }
                            }
                            if(offset<=chunk.End) throw new IOException("Incomplete chunk received from server.");
                            break;
                        }
                        catch(OperationCanceledException) when(!token.IsCancellationRequested)
                        {
                            throw new IOException("Download stalled with no data received. Check your connection and try again.");
                        }
                        catch(Exception) when(attempt<2 && !token.IsCancellationRequested && !stallCts.IsCancellationRequested)
                        {
                            await Task.Delay(250*(attempt+1),stallCts.Token).ConfigureAwait(false);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        int workers=Math.Min(ParallelConnections,chunks.Count);
        try
        {
            await Task.WhenAll(Enumerable.Range(0,workers).Select(_=>Worker())).ConfigureAwait(false);
        }
        finally
        {
            stallCts.Cancel();
            try { await watchdog.ConfigureAwait(false); } catch { }
        }

        progress?.Report(new(UpdateStage.Verifying,package.Bytes,package.Bytes,0));
        await target.FlushAsync(token).ConfigureAwait(false);
        target.Position=0;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] verifyBuf=ArrayPool<byte>.Shared.Rent(1024*1024);
        long verifiedTotal=0;
        try
        {
            while(true)
            {
                int n=await target.ReadAsync(verifyBuf,token).ConfigureAwait(false);
                if(n==0) break;
                verifiedTotal+=n;
                hash.AppendData(verifyBuf,0,n);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(verifyBuf);
        }
        if(verifiedTotal!=package.Bytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(package.Hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Package verification failed. Nothing was installed.");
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
