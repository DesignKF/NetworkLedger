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

enum UpdateStage { Checking, Downloading, Paused, Verifying, Installing }

enum ReleaseCheckState { UpToDate, DownloadReady, TaggedWithoutInstaller, Failed }

sealed record UpdateProgressReport(
    UpdateStage Stage,
    long Completed,
    long Total,
    double BytesPerSecond=0,
    bool Segmented=false,
    bool Resumed=false,
    string? Detail=null)
{
    public double Percent=>Total<=0?0:Math.Clamp(100d*Completed/Total,0d,100d);
}

sealed record ReleasePackage(Version Version,string Name,string Hash,long Bytes)
{
    public override string ToString()=>"Version "+Version;
}

sealed record ReleaseCheckResult(
    ReleaseCheckState State,
    List<ReleasePackage> Packages,
    ReleasePackage? NextRelease,
    ReleasePackage? PreviousRelease,
    Version? TaggedWithoutInstallerVersion=null,
    string? Error=null);

sealed class DownloadPauseControl:IDisposable
{
    readonly object gate=new();
    readonly List<CancellationTokenSource> retired=[];
    CancellationTokenSource activeCts=new();
    TaskCompletionSource<bool>? resumeTcs;
    bool paused;
    bool disposed;

    public bool IsPaused
    {
        get { lock(gate) return paused; }
    }

    public CancellationToken ActiveToken
    {
        get { lock(gate) return activeCts.Token; }
    }

    public bool Pause()
    {
        CancellationTokenSource? toCancel;
        lock(gate)
        {
            if(disposed || paused) return false;
            paused=true;
            resumeTcs=new(TaskCreationOptions.RunContinuationsAsynchronously);
            toCancel=activeCts;
        }
        try { toCancel.Cancel(); } catch { }
        return true;
    }

    public bool Resume()
    {
        TaskCompletionSource<bool>? toRelease;
        lock(gate)
        {
            if(disposed || !paused) return false;
            paused=false;
            retired.Add(activeCts);
            activeCts=new();
            toRelease=resumeTcs;
            resumeTcs=null;
        }
        toRelease?.TrySetResult(true);
        return true;
    }

    public Task WaitUntilResumedAsync(CancellationToken cancelToken)
    {
        Task<bool>? waitTask;
        lock(gate)
        {
            if(!paused || resumeTcs==null) return Task.CompletedTask;
            waitTask=resumeTcs.Task;
        }
        return waitTask.WaitAsync(cancelToken);
    }

    public void Dispose()
    {
        List<CancellationTokenSource> toDispose;
        TaskCompletionSource<bool>? toCancel;
        lock(gate)
        {
            if(disposed) return;
            disposed=true;
            paused=false;
            toDispose=[..retired,activeCts];
            retired.Clear();
            toCancel=resumeTcs;
            resumeTcs=null;
        }
        try { activeCts.Cancel(); } catch { }
        foreach(var cts in toDispose)
        {
            try { cts.Dispose(); } catch { }
        }
        toCancel?.TrySetCanceled();
    }
}

static class Releases
{
    public const string Repository="https://github.com/DesignKF/NetworkLedger";
    public const string Feed="https://api.github.com/repos/DesignKF/NetworkLedger/releases?per_page=50";
    public const string TagsFeed="https://api.github.com/repos/DesignKF/NetworkLedger/tags?per_page=30";
    public static readonly Version Current=new(typeof(Releases).Assembly.GetName().Version!.ToString(3));
    const int ReadBufferBytes=524288;
    const int ParallelConnections=8;
    const long MinParallelBytes=2*1024*1024;

    sealed class DownloadPausedException:Exception;
    sealed class AssetChangedException:Exception;
    sealed class RefreshUrlException:Exception;

    readonly record struct AssetValidators(string? StrongETag,DateTimeOffset? LastModified)
    {
        public bool HasValidator=>!string.IsNullOrEmpty(StrongETag) || LastModified.HasValue;
    }

    sealed class DownloadChunkState
    {
        long completed;
        public long Start { get; set; }
        public long End { get; set; }
        public long Completed
        {
            get => Volatile.Read(ref completed);
            set => Volatile.Write(ref completed,value);
        }
        public long Length=>End-Start+1;
        public bool IsComplete=>Completed>=Length;
        public void AddCompleted(long delta)=>Interlocked.Add(ref completed,delta);
    }

    sealed class DownloadResumeState
    {
        public int FormatVersion { get; set; }=1;
        public string Version { get; set; }="";
        public string Name { get; set; }="";
        public string ExpectedHash { get; set; }="";
        public long TotalBytes { get; set; }
        public string? ETag { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public bool Segmented { get; set; }
        public long ChunkSize { get; set; }
        public List<DownloadChunkState> Chunks { get; set; }=[];
        public long CompletedBytes=>Chunks.Sum(c=>c.Completed);
    }

    sealed class ActiveRateTracker
    {
        readonly Queue<(long Ms,long Bytes)> window=new();
        readonly Stopwatch watch=Stopwatch.StartNew();
        long activeBytes;

        public long ElapsedMs=>watch.ElapsedMilliseconds;

        public double Record(long deltaBytes)
        {
            long now=watch.ElapsedMilliseconds;
            activeBytes+=deltaBytes;
            window.Enqueue((now,activeBytes));
            while(window.Count>1 && now-window.Peek().Ms>3000) window.Dequeue();
            var oldest=window.Peek();
            long spanMs=now-oldest.Ms;
            if(spanMs>=150 && activeBytes>oldest.Bytes)
                return (activeBytes-oldest.Bytes)/(spanMs/1000d);
            double secs=Math.Max(0.05,watch.Elapsed.TotalSeconds);
            return activeBytes/secs;
        }
    }

    public static bool Due(DateTimeOffset now,DateTimeOffset? last,int days)=>days>0 &&
        (last==null || now<last || now>=last.Value.AddDays(days));
    public static string PackageName(Version version,bool installed)=>"NetworkLedger-"+version+(installed?"-win-x64.msi":"-portable-win-x64.zip");
    public static string SetupPackageName(Version version)=>"NetworkLedger-"+version+"-Setup-win-x64.exe";
    public static string StateFilePath(string partFile)=>partFile+".state.json";

    public static void CleanupPartial(string? partFile,string? folder)
    {
        if(!string.IsNullOrEmpty(partFile))
        {
            TryDeleteFile(partFile);
            string stateFile=StateFilePath(partFile);
            TryDeleteFile(stateFile);
            TryDeleteFile(stateFile+".tmp");
        }
        try
        {
            if(!string.IsNullOrEmpty(folder) && Directory.Exists(folder) &&
               Directory.GetFiles(folder).Length==0 && Directory.GetDirectories(folder).Length==0)
                Directory.Delete(folder,true);
        }
        catch { }
    }

    static void TryDeleteFile(string? path)
    {
        try { if(!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); }
        catch { }
    }

    static bool TryParseStableTag(string? tag,out Version version)
    {
        version=new Version(0,0,0);
        return tag!=null && tag.StartsWith('v') && Version.TryParse(tag[1..],out var v) &&
            tag=="v"+v && v.Build>=0 && v.Revision<0 && v>=new Version(3,0,0) && (version=v)!=null;
    }

    public static List<ReleasePackage> Parse(string json,bool installed)=>
        Analyze(json,null,installed,Current).Packages;

    public static ReleaseCheckResult Analyze(string releasesJson,string? tagsJson,bool installed,Version? currentVersion=null)
    {
        var current=currentVersion??Current;
        var packages=new List<ReleasePackage>();
        var nonStable=new HashSet<Version>();
        var unpackaged=new HashSet<Version>();
        using(var doc=JsonDocument.Parse(releasesJson))
        {
            foreach(var item in doc.RootElement.EnumerateArray())
            {
                var tag=item.GetProperty("tag_name").GetString();
                bool isDraft=item.GetProperty("draft").GetBoolean();
                bool isPre=item.GetProperty("prerelease").GetBoolean();
                if(!TryParseStableTag(tag,out var v)) continue;
                if(isDraft || isPre)
                {
                    nonStable.Add(v);
                    continue;
                }
                string expected=PackageName(v,installed);
                string? setupName=installed?SetupPackageName(v):null;
                ReleasePackage? msiOrZip=null;
                ReleasePackage? setupPkg=null;
                if(item.TryGetProperty("assets",out var assetsEl) && assetsEl.ValueKind==JsonValueKind.Array)
                {
                    foreach(var asset in assetsEl.EnumerateArray())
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
                }
                if(setupPkg!=null) packages.Add(setupPkg);
                else if(msiOrZip!=null) packages.Add(msiOrZip);
                else if(v>current) unpackaged.Add(v);
            }
        }
        var verifiedVersions=packages.Select(p=>p.Version).ToHashSet();
        if(!string.IsNullOrWhiteSpace(tagsJson))
        {
            using var tagDoc=JsonDocument.Parse(tagsJson);
            if(tagDoc.RootElement.ValueKind==JsonValueKind.Array)
            {
                foreach(var tagEl in tagDoc.RootElement.EnumerateArray())
                {
                    if(!tagEl.TryGetProperty("name",out var nameEl)) continue;
                    if(!TryParseStableTag(nameEl.GetString(),out var tv)) continue;
                    if(tv>current && !nonStable.Contains(tv) && !verifiedVersions.Contains(tv))
                        unpackaged.Add(tv);
                }
            }
        }
        var ordered=packages.OrderByDescending(x=>x.Version).ToList();
        var next=ordered.FirstOrDefault(x=>x.Version>current);
        var prev=ordered.FirstOrDefault(x=>x.Version<current);
        var highestMissingTag=unpackaged.Where(v=>next==null || v>next.Version).OrderDescending().FirstOrDefault();

        if(next!=null)
            return new(ReleaseCheckState.DownloadReady,ordered,next,prev,highestMissingTag);
        if(highestMissingTag!=null)
            return new(ReleaseCheckState.TaggedWithoutInstaller,ordered,null,prev,highestMissingTag);
        if(ordered.Count==0)
            return new(ReleaseCheckState.Failed,ordered,null,prev,null,"No verified packages are available for this edition.");
        return new(ReleaseCheckState.UpToDate,ordered,null,prev);
    }

    public static string FormatCheckStatus(ReleaseCheckResult result,bool installed,DateTime? checkedLocalTime=null,Version? currentVersion=null)
    {
        string checkedSuffix=checkedLocalTime is { } t?$" Last checked {t:g}.":"";
        string packageKind=installed?"Windows installer":"Windows portable package";
        return result.State switch
        {
            ReleaseCheckState.DownloadReady when result.NextRelease is { } pkg =>
                $"Download ready: Version {pkg.Version} ({Usage.Size(pkg.Bytes)}) is available."+
                (result.TaggedWithoutInstallerVersion is { } newerTag
                    ?$" Newer tag v{newerTag} has no verified {packageKind} yet.":"")+checkedSuffix,
            ReleaseCheckState.TaggedWithoutInstaller when result.TaggedWithoutInstallerVersion is { } tagVer =>
                $"Tagged, no Windows installer: Version {tagVer} is tagged on GitHub, but no verified {packageKind} is published yet."+checkedSuffix,
            ReleaseCheckState.Failed =>
                "Update check failed: "+(string.IsNullOrWhiteSpace(result.Error)?"Could not reach GitHub releases.":result.Error),
            _ => $"Up to date: Version {currentVersion??Current} is the latest verified release."+checkedSuffix
        };
    }

    static string DescribeCheckError(Exception ex)
    {
        if(ex is HttpRequestException hre)
        {
            if(hre.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return "GitHub API rate limit reached. Try again later.";
            if(hre.StatusCode is { } code)
                return $"GitHub returned HTTP {(int)code}. Check your connection and try again.";
            return "Network error reaching GitHub releases. Check your connection and try again.";
        }
        if(ex is TaskCanceledException or TimeoutException)
            return "Timed out connecting to GitHub releases. Check your connection and try again.";
        if(ex is JsonException)
            return "Received an invalid response from GitHub releases.";
        return ex.Message;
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

    public static async Task<ReleaseCheckResult> CheckDetailed(
        bool installed,
        CancellationToken token,
        Version? currentVersion=null,
        Uri? releasesFeed=null,
        Uri? tagsFeed=null,
        bool allowLocalHttp=false)
    {
        using var http=Client(TimeSpan.FromSeconds(25));
        Uri relUri=releasesFeed??new Uri(Feed);
        Uri tagUri=tagsFeed??new Uri(TagsFeed);
        if(!allowLocalHttp)
        {
            ValidateApiUri(relUri);
            ValidateApiUri(tagUri);
        }
        string releasesJson;
        try
        {
            releasesJson=await http.GetStringAsync(relUri,token).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            throw;
        }
        catch(Exception ex)
        {
            return new(ReleaseCheckState.Failed,[],null,null,null,DescribeCheckError(ex));
        }

        string? tagsJson=null;
        try
        {
            using var tagCts=CancellationTokenSource.CreateLinkedTokenSource(token);
            tagCts.CancelAfter(TimeSpan.FromSeconds(10));
            tagsJson=await http.GetStringAsync(tagUri,tagCts.Token).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Best-effort: tags lookup failure should not mask verified release results.
            tagsJson=null;
        }

        try
        {
            return Analyze(releasesJson,tagsJson,installed,currentVersion);
        }
        catch(Exception ex)
        {
            return new(ReleaseCheckState.Failed,[],null,null,null,DescribeCheckError(ex));
        }
    }

    public static async Task<List<ReleasePackage>> Check(bool installed,CancellationToken token)
    {
        var result=await CheckDetailed(installed,token).ConfigureAwait(false);
        if(result.State==ReleaseCheckState.Failed)
            throw new IOException(result.Error??"No verified packages are available for this edition.");
        if(result.Packages.Count==0)
            throw new IOException("No verified packages are available for this edition.");
        return result.Packages;
    }

    static void ValidateApiUri(Uri uri)
    {
        if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.UserInfo!="" || uri.Host!="api.github.com")
            throw new InvalidDataException("Unexpected GitHub API host.");
    }

    internal static async Task Verify(Stream stream,Stream target,ReleasePackage package,CancellationToken token,
        IProgress<UpdateProgressReport>? progress=null,TimeSpan? stallTimeout=null,DownloadPauseControl? pauseControl=null)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        long total=0;
        long lastReportedBytes=0;
        var rate=new ActiveRateTracker();
        long lastReportMs=-200;
        var readLimit=stallTimeout??TimeSpan.FromSeconds(45);
        long lastActivityMs=rate.ElapsedMs;
        using var transferCts=CancellationTokenSource.CreateLinkedTokenSource(token,pauseControl?.ActiveToken??CancellationToken.None);
        using var stallCts=CancellationTokenSource.CreateLinkedTokenSource(transferCts.Token);
        var watchdog=RunStallWatchdog(()=>Volatile.Read(ref lastActivityMs),()=>rate.ElapsedMs,readLimit,stallCts,transferCts.Token);
        try
        {
            progress?.Report(new(UpdateStage.Downloading,0,package.Bytes,0,Segmented:false,Resumed:false));
            while(true)
            {
                int n;
                try { n=await stream.ReadAsync(buffer.AsMemory(0,ReadBufferBytes),stallCts.Token).ConfigureAwait(false); }
                catch(OperationCanceledException) when(token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }
                catch(Exception) when(pauseControl?.IsPaused==true && !token.IsCancellationRequested)
                {
                    throw new DownloadPausedException();
                }
                catch(OperationCanceledException)
                {
                    throw new IOException("Download stalled with no data received. Check your connection and try again.");
                }
                if(n==0) break;
                Volatile.Write(ref lastActivityMs,rate.ElapsedMs);
                total+=n;
                if(total>package.Bytes) throw new InvalidDataException("Unexpected download size.");
                hash.AppendData(buffer,0,n);
                await target.WriteAsync(buffer.AsMemory(0,n),token).ConfigureAwait(false);
                double bps=rate.Record(n);
                long elapsedMs=rate.ElapsedMs;
                if(progress!=null && (elapsedMs-lastReportMs>=120 || total==package.Bytes))
                {
                    if(total!=lastReportedBytes)
                    {
                        progress.Report(new(UpdateStage.Downloading,total,package.Bytes,bps,Segmented:false,Resumed:false));
                        lastReportedBytes=total;
                        lastReportMs=elapsedMs;
                    }
                }
            }
            progress?.Report(new(UpdateStage.Verifying,package.Bytes,package.Bytes,0,Segmented:false,Resumed:false));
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

    static Task RunStallWatchdog(Func<long> getLastActivityMs,Func<long> getElapsedMs,TimeSpan readLimit,CancellationTokenSource stallCts,CancellationToken token)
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
                    if(getElapsedMs()-getLastActivityMs()>=limitMs)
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

    static async Task<HttpResponseMessage> SendWithTimeout(
        HttpClient http,
        Func<HttpRequestMessage> makeRequest,
        CancellationToken transferToken,
        CancellationToken cancelToken,
        DownloadPauseControl? pauseControl)
    {
        using var req=makeRequest();
        using var headerCts=CancellationTokenSource.CreateLinkedTokenSource(transferToken);
        headerCts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,headerCts.Token).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(cancelToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancelToken);
        }
        catch(OperationCanceledException) when(pauseControl?.IsPaused==true)
        {
            throw new DownloadPausedException();
        }
        catch(OperationCanceledException) when(transferToken.IsCancellationRequested)
        {
            throw;
        }
        catch(OperationCanceledException)
        {
            throw new IOException("Timed out connecting to GitHub releases. Check your connection and try again.");
        }
    }

    static AssetValidators ExtractValidators(HttpResponseMessage response)
    {
        string? strongETag=response.Headers.ETag is { IsWeak:false } etag && !string.IsNullOrWhiteSpace(etag.Tag)
            ?etag.Tag:null;
        return new(strongETag,response.Content.Headers.LastModified);
    }

    static bool ValidatorsMatch(DownloadResumeState saved,AssetValidators current)
    {
        bool savedHasETag=!string.IsNullOrEmpty(saved.ETag);
        bool savedHasLm=saved.LastModified.HasValue;
        if(!savedHasETag && !savedHasLm) return false;
        if(!current.HasValidator) return false;
        if(savedHasETag)
        {
            if(string.IsNullOrEmpty(current.StrongETag) || !string.Equals(saved.ETag,current.StrongETag,StringComparison.Ordinal))
                return false;
        }
        if(saved.LastModified is { } savedLm)
        {
            if(current.LastModified.HasValue && current.LastModified.Value!=savedLm)
                return false;
            if(!savedHasETag && !current.LastModified.HasValue)
                return false;
        }
        return true;
    }

    static bool ResponseValidatorsCompatible(AssetValidators expected,HttpResponseMessage response)
    {
        if(!string.IsNullOrEmpty(expected.StrongETag) && response.Headers.ETag is { } etag)
        {
            if(etag.IsWeak || !string.Equals(etag.Tag,expected.StrongETag,StringComparison.Ordinal))
                return false;
        }
        if(expected.LastModified.HasValue && response.Content.Headers.LastModified is { } lm && lm!=expected.LastModified.Value)
            return false;
        return true;
    }

    static void ApplyIfRange(HttpRequestMessage req,AssetValidators validators)
    {
        if(!string.IsNullOrEmpty(validators.StrongETag) && EntityTagHeaderValue.TryParse(validators.StrongETag,out var etag))
            req.Headers.IfRange=new RangeConditionHeaderValue(etag);
        else if(validators.LastModified.HasValue)
            req.Headers.IfRange=new RangeConditionHeaderValue(validators.LastModified.Value);
    }

    static long ChooseChunkSize(long totalBytes)=>totalBytes switch
    {
        >=32L*1024*1024 => 4L*1024*1024,
        >=8L*1024*1024 => 2L*1024*1024,
        _ => 1L*1024*1024
    };

    static DownloadResumeState CreateFreshState(ReleasePackage package,AssetValidators validators,bool segmented)
    {
        long chunkSize=segmented?ChooseChunkSize(package.Bytes):package.Bytes;
        var chunks=new List<DownloadChunkState>();
        if(segmented)
        {
            for(long pos=0;pos<package.Bytes;pos+=chunkSize)
                chunks.Add(new(){Start=pos,End=Math.Min(package.Bytes-1,pos+chunkSize-1),Completed=0});
        }
        else
        {
            chunks.Add(new(){Start=0,End=package.Bytes-1,Completed=0});
        }
        return new DownloadResumeState
        {
            FormatVersion=1,
            Version=package.Version.ToString(),
            Name=package.Name,
            ExpectedHash=package.Hash,
            TotalBytes=package.Bytes,
            ETag=validators.StrongETag,
            LastModified=validators.LastModified,
            Segmented=segmented,
            ChunkSize=chunkSize,
            Chunks=chunks
        };
    }

    static DownloadResumeState? TryLoadValidState(string? statePath,ReleasePackage package,Stream target)
    {
        if(string.IsNullOrEmpty(statePath) || !target.CanSeek || !File.Exists(statePath)) return null;
        try
        {
            var state=JsonSerializer.Deserialize<DownloadResumeState>(File.ReadAllText(statePath));
            if(state==null || state.FormatVersion!=1 || state.TotalBytes!=package.Bytes ||
               !string.Equals(state.Version,package.Version.ToString(),StringComparison.Ordinal) ||
               !string.Equals(state.Name,package.Name,StringComparison.Ordinal) ||
               !string.Equals(state.ExpectedHash,package.Hash,StringComparison.OrdinalIgnoreCase) ||
               state.Chunks.Count==0)
                return null;

            long expectedStart=0;
            foreach(var chunk in state.Chunks)
            {
                if(chunk.Start!=expectedStart || chunk.End<chunk.Start || chunk.Completed<0 || chunk.Completed>chunk.Length)
                    return null;
                expectedStart=chunk.End+1;
            }
            if(expectedStart!=package.Bytes) return null;

            if(state.Segmented)
            {
                if(target.Length!=package.Bytes) return null;
            }
            else
            {
                if(state.Chunks.Count!=1) return null;
                long done=state.Chunks[0].Completed;
                if(target.Length<done) return null;
                if(target.Length>done) target.SetLength(done);
            }
            return state;
        }
        catch
        {
            return null;
        }
    }

    static void SaveState(string? statePath,DownloadResumeState? state,object stateLock)
    {
        if(string.IsNullOrEmpty(statePath) || state==null) return;
        if(string.IsNullOrEmpty(state.ETag) && !state.LastModified.HasValue) return;
        lock(stateLock)
        {
            try
            {
                string tmp=statePath+".tmp";
                string json=JsonSerializer.Serialize(state);
                File.WriteAllText(tmp,json);
                File.Move(tmp,statePath,overwrite:true);
            }
            catch { }
        }
    }

    public static Task Download(
        ReleasePackage package,
        Stream target,
        CancellationToken token,
        IProgress<UpdateProgressReport>? progress=null,
        DownloadPauseControl? pauseControl=null,
        string? statePath=null,
        TimeSpan? stallTimeout=null)
    {
        Uri uri=new($"{Repository}/releases/download/v{package.Version}/{package.Name}");
        return DownloadFromUri(uri,package,target,token,progress,allowLocalHttp:false,pauseControl:pauseControl,statePath:statePath,stallTimeout:stallTimeout);
    }

    internal static async Task DownloadFromUri(
        Uri initialUri,
        ReleasePackage package,
        Stream target,
        CancellationToken token,
        IProgress<UpdateProgressReport>? progress=null,
        bool allowLocalHttp=false,
        DownloadPauseControl? pauseControl=null,
        string? statePath=null,
        TimeSpan? stallTimeout=null)
    {
        using var http=Client(Timeout.InfiniteTimeSpan,ParallelConnections*2);
        string? effectiveStatePath=statePath??(target is FileStream fs?StateFilePath(fs.Name):null);
        var effectiveStall=stallTimeout??TimeSpan.FromSeconds(45);
        object stateLock=new();

        DownloadResumeState? resumeState=TryLoadValidState(effectiveStatePath,package,target);
        bool everResumed=resumeState!=null && resumeState.CompletedBytes>0;
        int restarts=0;
        int urlRefreshes=0;

        while(true)
        {
            token.ThrowIfCancellationRequested();
            if(pauseControl?.IsPaused==true)
            {
                long doneNow=resumeState?.CompletedBytes??0;
                bool hasValidator=resumeState!=null && (!string.IsNullOrEmpty(resumeState.ETag) || resumeState.LastModified.HasValue);
                string? pauseDetail=doneNow>0 && !hasValidator
                    ?"Server does not support resume; resuming will restart from 0%."
                    :null;
                await SafeFlushAsync(target,token).ConfigureAwait(false);
                SaveState(effectiveStatePath,resumeState,stateLock);
                progress?.Report(new(UpdateStage.Paused,doneNow,package.Bytes,0,resumeState?.Segmented??false,everResumed,pauseDetail));
                await pauseControl.WaitUntilResumedAsync(token).ConfigureAwait(false);
                continue;
            }

            using var transferCts=CancellationTokenSource.CreateLinkedTokenSource(token,pauseControl?.ActiveToken??CancellationToken.None);
            Uri uri=initialUri;
            bool probeRange=target.CanSeek;
            HttpResponseMessage? probeResponse=null;

            try
            {
                long initialDone=resumeState?.CompletedBytes??0;
                progress?.Report(new(UpdateStage.Downloading,initialDone,package.Bytes,0,resumeState?.Segmented??false,everResumed));

                for(int hop=0;hop<5;hop++)
                {
                    if(!allowLocalHttp) ValidateReleaseUri(uri);
                    var resp=await SendWithTimeout(http,()=>
                    {
                        var req=new HttpRequestMessage(HttpMethod.Get,uri);
                        if(probeRange) req.Headers.Range=new RangeHeaderValue(0,0);
                        return req;
                    },transferCts.Token,token,pauseControl).ConfigureAwait(false);

                    if((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } location)
                    {
                        resp.Dispose();
                        uri=new Uri(uri,location);
                        continue;
                    }
                    probeResponse=resp;
                    break;
                }
                if(probeResponse==null) throw new IOException("Too many download redirects.");

                using(probeResponse)
                {
                    probeResponse.EnsureSuccessStatusCode();
                    bool supportsRange=target.CanSeek &&
                        probeResponse.StatusCode==HttpStatusCode.PartialContent &&
                        probeResponse.Content.Headers.ContentRange is { HasLength:true, Length:var len } &&
                        len==package.Bytes;
                    var validators=ExtractValidators(probeResponse);

                    if(supportsRange)
                    {
                        // Drain 1-byte probe body so the pooled connection can be reused cleanly.
                        await using(var probeStream=await probeResponse.Content.ReadAsStreamAsync(transferCts.Token).ConfigureAwait(false))
                        {
                            byte[] sink=new byte[16];
                            while(await probeStream.ReadAsync(sink,transferCts.Token).ConfigureAwait(false)>0) { }
                        }

                        bool canResume=resumeState!=null && resumeState.CompletedBytes>0 && ValidatorsMatch(resumeState,validators);
                        if(canResume)
                        {
                            everResumed=true;
                        }
                        else
                        {
                            TryDeleteFile(effectiveStatePath);
                            bool useSegmented=package.Bytes>=MinParallelBytes;
                            resumeState=CreateFreshState(package,validators,useSegmented);
                            everResumed=false;
                            if(useSegmented) target.SetLength(package.Bytes);
                            else { target.SetLength(0); target.Position=0; }
                            SaveState(effectiveStatePath,resumeState,stateLock);
                        }

                        if(resumeState!.Segmented)
                        {
                            await DownloadSegmentedChunksAsync(
                                http,uri,initialUri,package,target,resumeState,validators,everResumed,
                                transferCts.Token,token,pauseControl,progress,effectiveStatePath,stateLock,effectiveStall).ConfigureAwait(false);
                        }
                        else
                        {
                            await DownloadSingleRangeStreamAsync(
                                http,uri,initialUri,package,target,resumeState,validators,everResumed,
                                transferCts.Token,token,pauseControl,progress,effectiveStatePath,stateLock,effectiveStall).ConfigureAwait(false);
                        }

                        await VerifyFileHashAsync(target,package,token,progress,resumeState.Segmented,everResumed,effectiveStatePath).ConfigureAwait(false);
                        return;
                    }
                    else
                    {
                        // Server does not support Range (200 OK) or non-seekable target: safe restart from byte 0.
                        resumeState=null;
                        everResumed=false;
                        TryDeleteFile(effectiveStatePath);
                        if(target.CanSeek)
                        {
                            target.SetLength(0);
                            target.Position=0;
                        }
                        await using var input=await probeResponse.Content.ReadAsStreamAsync(transferCts.Token).ConfigureAwait(false);
                        await Verify(input,target,package,token,progress,effectiveStall,pauseControl).ConfigureAwait(false);
                        TryDeleteFile(effectiveStatePath);
                        return;
                    }
                }
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
            catch(DownloadPausedException)
            {
                await SafeFlushAsync(target,token).ConfigureAwait(false);
                SaveState(effectiveStatePath,resumeState,stateLock);
                long doneNow=resumeState?.CompletedBytes??0;
                bool resumable=resumeState!=null && (!string.IsNullOrEmpty(resumeState.ETag) || resumeState.LastModified.HasValue);
                string? detail=resumable
                    ?null
                    :"Server does not support resume; resuming will restart from 0%.";
                progress?.Report(new(UpdateStage.Paused,doneNow,package.Bytes,0,resumeState?.Segmented??false,everResumed,detail));
                if(pauseControl!=null)
                    await pauseControl.WaitUntilResumedAsync(token).ConfigureAwait(false);
            }
            catch(Exception) when(pauseControl?.IsPaused==true && !token.IsCancellationRequested)
            {
                await SafeFlushAsync(target,token).ConfigureAwait(false);
                SaveState(effectiveStatePath,resumeState,stateLock);
                long doneNow=resumeState?.CompletedBytes??0;
                bool resumable=resumeState!=null && (!string.IsNullOrEmpty(resumeState.ETag) || resumeState.LastModified.HasValue);
                string? detail=resumable
                    ?null
                    :"Server does not support resume; resuming will restart from 0%.";
                progress?.Report(new(UpdateStage.Paused,doneNow,package.Bytes,0,resumeState?.Segmented??false,everResumed,detail));
                await pauseControl.WaitUntilResumedAsync(token).ConfigureAwait(false);
            }
            catch(AssetChangedException)
            {
                restarts++;
                if(restarts>2)
                    throw new IOException("The release asset changed repeatedly during download. Please try again.");
                resumeState=null;
                everResumed=false;
                TryDeleteFile(effectiveStatePath);
                if(target.CanSeek) { target.SetLength(0); target.Position=0; }
            }
            catch(RefreshUrlException)
            {
                urlRefreshes++;
                if(urlRefreshes>5)
                    throw new IOException("Download link expired repeatedly. Please try again.");
                await SafeFlushAsync(target,token).ConfigureAwait(false);
                SaveState(effectiveStatePath,resumeState,stateLock);
            }
            catch(InvalidDataException)
            {
                TryDeleteFile(effectiveStatePath);
                throw;
            }
            catch
            {
                await SafeFlushAsync(target,CancellationToken.None).ConfigureAwait(false);
                SaveState(effectiveStatePath,resumeState,stateLock);
                throw;
            }
        }
    }

    static async Task SafeFlushAsync(Stream target,CancellationToken token)
    {
        try { if(target.CanWrite) await target.FlushAsync(token).ConfigureAwait(false); }
        catch { }
    }

    static async Task DownloadSegmentedChunksAsync(
        HttpClient http,
        Uri uri,
        Uri initialUri,
        ReleasePackage package,
        Stream target,
        DownloadResumeState state,
        AssetValidators validators,
        bool resumed,
        CancellationToken transferToken,
        CancellationToken cancelToken,
        DownloadPauseControl? pauseControl,
        IProgress<UpdateProgressReport>? progress,
        string? statePath,
        object stateLock,
        TimeSpan stallTimeout)
    {
        var fs=target as FileStream;
        var writeLock=fs==null?new object():null;
        var pending=new ConcurrentQueue<DownloadChunkState>(state.Chunks.Where(c=>!c.IsComplete));
        long downloaded=state.CompletedBytes;
        if(pending.IsEmpty) return;

        long lastReportedBytes=downloaded;
        long lastReportMs=-200;
        object reportLock=new();
        var rate=new ActiveRateTracker();
        long lastActivityMs=rate.ElapsedMs;
        using var localAbortCts=CancellationTokenSource.CreateLinkedTokenSource(transferToken);
        using var stallCts=CancellationTokenSource.CreateLinkedTokenSource(localAbortCts.Token);
        var watchdog=RunStallWatchdog(()=>Volatile.Read(ref lastActivityMs),()=>rate.ElapsedMs,stallTimeout,stallCts,localAbortCts.Token);

        int assetChanged=0;
        int refreshUrl=0;

        progress?.Report(new(UpdateStage.Downloading,downloaded,package.Bytes,0,Segmented:true,Resumed:resumed));

        async Task Worker()
        {
            byte[] buf=ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
            try
            {
                while(!stallCts.IsCancellationRequested && pending.TryDequeue(out var chunk))
                {
                    for(int attempt=0;;attempt++)
                    {
                        long offset=chunk.Start+chunk.Completed;
                        if(offset>chunk.End) break;
                        try
                        {
                            using var resp=await SendWithTimeout(http,()=>
                            {
                                var req=new HttpRequestMessage(HttpMethod.Get,uri);
                                req.Headers.Range=new RangeHeaderValue(offset,chunk.End);
                                ApplyIfRange(req,validators);
                                return req;
                            },stallCts.Token,cancelToken,pauseControl).ConfigureAwait(false);

                            if(resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.PreconditionFailed)
                            {
                                Interlocked.Exchange(ref assetChanged,1);
                                localAbortCts.Cancel();
                                return;
                            }
                            if(resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone &&
                               !uri.Equals(initialUri))
                            {
                                Interlocked.Exchange(ref refreshUrl,1);
                                localAbortCts.Cancel();
                                return;
                            }
                            if(resp.StatusCode!=HttpStatusCode.PartialContent)
                                throw new IOException($"Unexpected HTTP status {(int)resp.StatusCode} for range request.");

                            if(!ResponseValidatorsCompatible(validators,resp) ||
                               (resp.Content.Headers.ContentRange is { HasLength:true, Length:var len } && len!=package.Bytes))
                            {
                                Interlocked.Exchange(ref assetChanged,1);
                                localAbortCts.Cancel();
                                return;
                            }

                            await using var stream=await resp.Content.ReadAsStreamAsync(stallCts.Token).ConfigureAwait(false);
                            while(offset<=chunk.End)
                            {
                                int want=(int)Math.Min(ReadBufferBytes,chunk.End-offset+1);
                                int n=await stream.ReadAsync(buf.AsMemory(0,want),stallCts.Token).ConfigureAwait(false);
                                if(n==0) break;
                                Volatile.Write(ref lastActivityMs,rate.ElapsedMs);
                                if(fs!=null)
                                    await RandomAccess.WriteAsync(fs.SafeFileHandle,buf.AsMemory(0,n),offset,cancelToken).ConfigureAwait(false);
                                else
                                    lock(writeLock!) { target.Position=offset; target.Write(buf,0,n); }
                                offset+=n;
                                chunk.AddCompleted(n);
                                long total=Interlocked.Add(ref downloaded,n);
                                double bps;
                                lock(reportLock)
                                {
                                    bps=rate.Record(n);
                                    long nowMs=rate.ElapsedMs;
                                    if(progress!=null && (nowMs-lastReportMs>=120 || total==package.Bytes) && total!=lastReportedBytes)
                                    {
                                        progress.Report(new(UpdateStage.Downloading,total,package.Bytes,bps,Segmented:true,Resumed:resumed));
                                        lastReportedBytes=total;
                                        lastReportMs=nowMs;
                                    }
                                }
                            }
                            if(offset<=chunk.End) throw new IOException("Incomplete chunk received from server.");
                            SaveState(statePath,state,stateLock);
                            break;
                        }
                        catch(OperationCanceledException) when(cancelToken.IsCancellationRequested)
                        {
                            throw new OperationCanceledException(cancelToken);
                        }
                        catch(DownloadPausedException)
                        {
                            return;
                        }
                        catch(Exception) when(pauseControl?.IsPaused==true && !cancelToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch(Exception) when(Volatile.Read(ref assetChanged)==1 || Volatile.Read(ref refreshUrl)==1)
                        {
                            return;
                        }
                        catch(OperationCanceledException)
                        {
                            throw new IOException("Download stalled with no data received. Check your connection and try again.");
                        }
                        catch(Exception) when(attempt<2 && !cancelToken.IsCancellationRequested && !stallCts.IsCancellationRequested && pauseControl?.IsPaused!=true)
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

        int workers=Math.Min(ParallelConnections,pending.Count);
        try
        {
            await Task.WhenAll(Enumerable.Range(0,workers).Select(_=>Worker())).ConfigureAwait(false);
        }
        finally
        {
            stallCts.Cancel();
            try { await watchdog.ConfigureAwait(false); } catch { }
        }

        cancelToken.ThrowIfCancellationRequested();
        if(pauseControl?.IsPaused==true) throw new DownloadPausedException();
        if(Volatile.Read(ref assetChanged)==1) throw new AssetChangedException();
        if(Volatile.Read(ref refreshUrl)==1) throw new RefreshUrlException();
        if(state.CompletedBytes!=package.Bytes)
            throw new IOException("Download ended before all segments completed.");
    }

    static async Task DownloadSingleRangeStreamAsync(
        HttpClient http,
        Uri uri,
        Uri initialUri,
        ReleasePackage package,
        Stream target,
        DownloadResumeState state,
        AssetValidators validators,
        bool resumed,
        CancellationToken transferToken,
        CancellationToken cancelToken,
        DownloadPauseControl? pauseControl,
        IProgress<UpdateProgressReport>? progress,
        string? statePath,
        object stateLock,
        TimeSpan stallTimeout)
    {
        var chunk=state.Chunks[0];
        if(chunk.IsComplete) return;

        long offset=chunk.Start+chunk.Completed;
        using var resp=await SendWithTimeout(http,()=>
        {
            var req=new HttpRequestMessage(HttpMethod.Get,uri);
            req.Headers.Range=new RangeHeaderValue(offset,chunk.End);
            ApplyIfRange(req,validators);
            return req;
        },transferToken,cancelToken,pauseControl).ConfigureAwait(false);

        if(resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.PreconditionFailed)
            throw new AssetChangedException();
        if(resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone && !uri.Equals(initialUri))
            throw new RefreshUrlException();
        if(resp.StatusCode!=HttpStatusCode.PartialContent)
            throw new IOException($"Unexpected HTTP status {(int)resp.StatusCode} for range request.");
        if(!ResponseValidatorsCompatible(validators,resp) ||
           (resp.Content.Headers.ContentRange is { HasLength:true, Length:var len } && len!=package.Bytes))
            throw new AssetChangedException();

        target.Position=offset;
        byte[] buf=ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        var rate=new ActiveRateTracker();
        long lastActivityMs=rate.ElapsedMs;
        long lastReportedBytes=offset;
        long lastReportMs=-200;
        using var stallCts=CancellationTokenSource.CreateLinkedTokenSource(transferToken);
        var watchdog=RunStallWatchdog(()=>Volatile.Read(ref lastActivityMs),()=>rate.ElapsedMs,stallTimeout,stallCts,transferToken);
        try
        {
            progress?.Report(new(UpdateStage.Downloading,offset,package.Bytes,0,Segmented:false,Resumed:resumed));
            await using var stream=await resp.Content.ReadAsStreamAsync(stallCts.Token).ConfigureAwait(false);
            while(offset<=chunk.End)
            {
                int want=(int)Math.Min(ReadBufferBytes,chunk.End-offset+1);
                int n;
                try { n=await stream.ReadAsync(buf.AsMemory(0,want),stallCts.Token).ConfigureAwait(false); }
                catch(OperationCanceledException) when(cancelToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancelToken);
                }
                catch(Exception) when(pauseControl?.IsPaused==true && !cancelToken.IsCancellationRequested)
                {
                    throw new DownloadPausedException();
                }
                catch(OperationCanceledException)
                {
                    throw new IOException("Download stalled with no data received. Check your connection and try again.");
                }
                if(n==0) break;
                Volatile.Write(ref lastActivityMs,rate.ElapsedMs);
                await target.WriteAsync(buf.AsMemory(0,n),cancelToken).ConfigureAwait(false);
                offset+=n;
                chunk.AddCompleted(n);
                double bps=rate.Record(n);
                long nowMs=rate.ElapsedMs;
                if(progress!=null && (nowMs-lastReportMs>=120 || offset>chunk.End) && offset!=lastReportedBytes)
                {
                    progress.Report(new(UpdateStage.Downloading,offset,package.Bytes,bps,Segmented:false,Resumed:resumed));
                    lastReportedBytes=offset;
                    lastReportMs=nowMs;
                }
            }
            if(offset<=chunk.End) throw new IOException("Incomplete download received from server.");
            SaveState(statePath,state,stateLock);
        }
        finally
        {
            stallCts.Cancel();
            try { await watchdog.ConfigureAwait(false); } catch { }
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    static async Task VerifyFileHashAsync(
        Stream target,
        ReleasePackage package,
        CancellationToken token,
        IProgress<UpdateProgressReport>? progress,
        bool segmented,
        bool resumed,
        string? statePath)
    {
        progress?.Report(new(UpdateStage.Verifying,package.Bytes,package.Bytes,0,Segmented:segmented,Resumed:resumed));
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
        {
            TryDeleteFile(statePath);
            throw new InvalidDataException("Package verification failed. Nothing was installed.");
        }
        TryDeleteFile(statePath);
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
