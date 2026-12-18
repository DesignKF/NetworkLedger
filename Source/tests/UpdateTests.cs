using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetworkLedger;

static class UpdateTests
{
    public static async Task Run(string temp,Action<bool,string> check)
    {
        var now=DateTimeOffset.UtcNow;
        check(Releases.Due(now,null,7) && !Releases.Due(now,null,0) && !Releases.Due(now,now.AddDays(-6),7) &&
            Releases.Due(now,now.AddDays(-7),7) && !Releases.Due(now,now.AddDays(-15),30),"weekly, disabled and monthly update intervals");

        byte[] bytes=[1,2,3];
        string hash="sha256:"+Convert.ToHexString(SHA256.HashData(bytes));
        var candidate=JsonSerializer.Serialize(new[]{new{tag_name="v3.8.9",draft=false,prerelease=false,
            assets=new[]{new{name="NetworkLedger-3.8.9-Setup-win-x64.exe",digest=hash,size=bytes.Length}}}});
        var discovery=Releases.Analyze(candidate,null,true,new Version(3,8,8));
        check(discovery.State==ReleaseCheckState.DownloadReady && discovery.NextRelease?.Version==new Version(3,8,9),
            "installed 3.8.8 discovers stable 3.8.9 Setup with SHA-256");
        candidate=JsonSerializer.Serialize(new[]{new{tag_name="v4.0.0",draft=false,prerelease=false,
            assets=new[]{new{name="NetworkLedger-4.0.0-Setup-win-x64.exe",digest=hash,size=bytes.Length}}}});
        discovery=Releases.Analyze(candidate,null,true,new Version(3,8,9));
        check(discovery.State==ReleaseCheckState.DownloadReady && discovery.NextRelease?.Version==new Version(4,0,0),
            "installed 3.8.9 discovers stable 4.0.0 Setup with SHA-256");
        object Release(string version,bool installed=false,bool preview=false,bool draft=false,string? digest=null)=>new{
            tag_name="v"+version,draft,prerelease=preview,
            assets=new[]{new{name=Releases.PackageName(new Version(version),installed),digest=digest??hash,size=bytes.Length}}};
        string json=JsonSerializer.Serialize(new[]{Release("3.0.0"),Release("3.2.0"),Release("3.4.0",true),Release("4.0.0",preview:true),
            Release("4.2.0",draft:true),Release("3.5.0",digest:"invalid")});
        var list=Releases.Parse(json,false);
        check(list.Count==2 && list[0].Version.ToString()=="3.2.0" && list[1].Version.ToString()=="3.0.0" &&
            Releases.Parse(json,true).Single().Version.ToString()=="3.4.0","stable release order, edition matching, upgrade and rollback");

        string bothJson=JsonSerializer.Serialize(new[]{new{
            tag_name="v3.6.0",draft=false,prerelease=false,
            assets=new[]{
                new{name=Releases.PackageName(new Version(3,6,0),true),digest=hash,size=bytes.Length},
                new{name=Releases.SetupPackageName(new Version(3,6,0)),digest=hash,size=bytes.Length}
            }}});
        var inst=Releases.Parse(bothJson,true);
        check(inst.Single().Name==Releases.SetupPackageName(new Version(3,6,0)),
            "installed edition prefers sleek Setup EXE over legacy MSI when both exist");

        // Release selection and clear status classification:
        // 1) Tagged on GitHub without a Windows installer (both via /tags only and via release without Windows asset)
        string current381Releases=JsonSerializer.Serialize(new object[]{
            new{tag_name="v3.8.1",draft=false,prerelease=false,assets=new[]{new{name=Releases.SetupPackageName(new Version(3,8,1)),digest=hash,size=bytes.Length}}},
            new{tag_name="v3.9.0",draft=false,prerelease=true,assets=Array.Empty<object>()}
        });
        string tagsWith382=JsonSerializer.Serialize(new[]{new{name="v3.9.0"},new{name="v3.8.2"},new{name="v3.8.1"}});
        var taggedOnly=Releases.Analyze(current381Releases,tagsWith382,installed:true,currentVersion:new Version(3,8,1));
        check(taggedOnly.State==ReleaseCheckState.TaggedWithoutInstaller &&
            taggedOnly.NextRelease==null &&
            taggedOnly.TaggedWithoutInstallerVersion==new Version(3,8,2) &&
            Releases.FormatCheckStatus(taggedOnly,true).Contains("Tagged, no Windows installer",StringComparison.OrdinalIgnoreCase),
            "distinguishes tagged-without-Windows-installer and ignores prerelease tag");

        // 2) Release exists in /releases without verified Windows installer asset
        string unpackagedReleaseJson=JsonSerializer.Serialize(new[]{
            new{tag_name="v3.8.5",draft=false,prerelease=false,assets=new[]{new{name="notes.txt",digest=hash,size=bytes.Length}}},
            new{tag_name="v3.8.3",draft=false,prerelease=false,assets=new[]{new{name=Releases.SetupPackageName(new Version(3,8,3)),digest=hash,size=bytes.Length}}}
        });
        var missingInstaller=Releases.Analyze(unpackagedReleaseJson,null,installed:true,currentVersion:new Version(3,8,3));
        check(missingInstaller.State==ReleaseCheckState.TaggedWithoutInstaller &&
            missingInstaller.TaggedWithoutInstallerVersion==new Version(3,8,5),
            "detects stable release missing Windows installer asset");

        // 3) Download ready (plus awareness of even newer unpackaged tag)
        var readyWithNewerTag=Releases.Analyze(unpackagedReleaseJson,null,installed:true,currentVersion:new Version(3,8,1));
        check(readyWithNewerTag.State==ReleaseCheckState.DownloadReady &&
            readyWithNewerTag.NextRelease?.Version==new Version(3,8,3) &&
            readyWithNewerTag.TaggedWithoutInstallerVersion==new Version(3,8,5) &&
            Releases.FormatCheckStatus(readyWithNewerTag,true).Contains("Download ready",StringComparison.OrdinalIgnoreCase),
            "selects highest verified release as Download ready while noting newer unpackaged tag");

        // 4) Up to date
        var upToDate=Releases.Analyze(current381Releases,JsonSerializer.Serialize(new[]{new{name="v3.8.1"}}),installed:true,currentVersion:new Version(3,8,1));
        check(upToDate.State==ReleaseCheckState.UpToDate && upToDate.NextRelease==null &&
            Releases.FormatCheckStatus(upToDate,true,currentVersion:new Version(3,8,1)).Contains("Up to date",StringComparison.OrdinalIgnoreCase),
            "reports Up to date when on latest verified release");

        // 5) Live CheckDetailed network/API failure vs live DownloadReady
        await using(var apiServer=new LocalHttpServer((path,_)=>
        {
            if(path=="/fail") return (503,"text/plain",Encoding.UTF8.GetBytes("unavailable"),[]);
            if(path=="/badjson") return (200,"application/json",Encoding.UTF8.GetBytes("{broken"),[]);
            if(path=="/releases") return (200,"application/json",Encoding.UTF8.GetBytes(unpackagedReleaseJson),[]);
            if(path=="/tags") return (200,"application/json",Encoding.UTF8.GetBytes(tagsWith382),[]);
            return (404,"text/plain",[],[]);
        }))
        {
            var failHttp=await Releases.CheckDetailed(true,default,new Version(3,8,1),apiServer.Uri("/fail"),apiServer.Uri("/tags"),allowLocalHttp:true);
            var failJson=await Releases.CheckDetailed(true,default,new Version(3,8,1),apiServer.Uri("/badjson"),apiServer.Uri("/tags"),allowLocalHttp:true);
            var okCheck=await Releases.CheckDetailed(true,default,new Version(3,8,1),apiServer.Uri("/releases"),apiServer.Uri("/tags"),allowLocalHttp:true);
            check(failHttp.State==ReleaseCheckState.Failed && Releases.FormatCheckStatus(failHttp,true).Contains("Update check failed",StringComparison.OrdinalIgnoreCase) &&
                failJson.State==ReleaseCheckState.Failed &&
                okCheck.State==ReleaseCheckState.DownloadReady && okCheck.NextRelease?.Version==new Version(3,8,3),
                "CheckDetailed distinguishes HTTP/JSON check failure from Download ready");
        }

        // Direct Verify & corruption checks
        using var dest=new MemoryStream();
        var reports=new List<UpdateProgressReport>();
        var sink=new SyncProgress<UpdateProgressReport>(reports.Add);
        await Releases.Verify(new MemoryStream(bytes),dest,list[0],default,sink);
        check(dest.ToArray().SequenceEqual(bytes) &&
            reports.Any(r=>r.Stage==UpdateStage.Downloading && r.Completed==bytes.Length && r.Percent==100) &&
            reports.Any(r=>r.Stage==UpdateStage.Verifying),"verified package bytes with download & verify progress");
        foreach(var bad in new byte[][]{[1,2],[1,2,4],[1,2,3,4]})
        {
            try{await Releases.Verify(new MemoryStream(bad),Stream.Null,list[0],default);throw new Exception("Accepted bad download");}
            catch(InvalidDataException){check(true,"reject altered or incomplete package");}
        }

        // Portable extraction traversal & progress
        using var zip=new MemoryStream();
        using(var archive=new ZipArchive(zip,ZipArchiveMode.Create,true))
        {
            archive.CreateEntry("Network Ledger/NetworkLedger.exe");
            archive.CreateEntry("Network Ledger/../invalid.txt");
        }
        try{Releases.ExtractPortable(zip,temp);throw new Exception("Unexpected entry accepted");}
        catch(InvalidDataException){check(!File.Exists(Path.Combine(temp,"invalid.txt")),"portable extraction rejects traversal before writing");}

        using var goodZip=new MemoryStream();
        using(var archive=new ZipArchive(goodZip,ZipArchiveMode.Create,true))
        {
            using(var s=new StreamWriter(archive.CreateEntry("Network Ledger/NetworkLedger.exe").Open())) s.Write("exe");
            using(var s=new StreamWriter(archive.CreateEntry("Network Ledger/readme.txt").Open())) s.Write("hi");
        }
        string extractDir=Path.Combine(temp,"portable-ok");
        var extractReports=new List<UpdateProgressReport>();
        Releases.ExtractPortable(goodZip,extractDir,new SyncProgress<UpdateProgressReport>(extractReports.Add));
        check(File.Exists(Path.Combine(extractDir,"Network Ledger","NetworkLedger.exe")) &&
            extractReports.Any(r=>r.Stage==UpdateStage.Installing && r.Completed==2 && r.Total==2 && r.Percent==100),
            "portable extraction reports live installation progress");

        // Shared 3 MiB payload (>= MinParallelBytes) for segmented & fallback tests
        byte[] bigPayload=new byte[3*1024*1024];
        Random.Shared.NextBytes(bigPayload);
        string bigHash=Convert.ToHexString(SHA256.HashData(bigPayload));
        var bigPkg=new ReleasePackage(new Version(3,8,4),"NetworkLedger-3.8.4-Setup-win-x64.exe",bigHash,bigPayload.Length);

        // Path 1: Segmented parallel Range download with aligned chunks + state cleanup
        await using(var segServer=new AssetTestServer(bigPayload){ETag="\"etag-seg-1\"",LastModified=new DateTimeOffset(2026,12,16,12,0,0,TimeSpan.Zero)})
        {
            string tempFile=Path.Combine(temp,"segmented.bin");
            var segReports=new List<UpdateProgressReport>();
            await using(var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous))
            {
                await Releases.DownloadFromUri(segServer.Uri,bigPkg,fs,default,
                    new SyncProgress<UpdateProgressReport>(segReports.Add),allowLocalHttp:true);
            }
            byte[] actual=await File.ReadAllBytesAsync(tempFile);
            check(actual.SequenceEqual(bigPayload) && segServer.RangeRequests>2 &&
                segReports.Any(r=>r.Stage==UpdateStage.Downloading && r.Segmented) &&
                segReports.Any(r=>r.Stage==UpdateStage.Verifying) &&
                !File.Exists(Releases.StateFilePath(tempFile)),
                "segmented parallel range download assembles, verifies SHA-256 and clears state file");
        }

        // Path 2: Single-stream fallback when Range is unsupported (200 OK)
        await using(var fallbackServer=new AssetTestServer(bigPayload){SupportRange=false})
        {
            string tempFile=Path.Combine(temp,"fallback.bin");
            var fbReports=new List<UpdateProgressReport>();
            await using(var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous))
            {
                await Releases.DownloadFromUri(fallbackServer.Uri,bigPkg,fs,default,
                    new SyncProgress<UpdateProgressReport>(fbReports.Add),allowLocalHttp:true);
            }
            byte[] actual=await File.ReadAllBytesAsync(tempFile);
            check(actual.SequenceEqual(bigPayload) && fallbackServer.FullRequests==1 &&
                fbReports.Any(r=>r.Stage==UpdateStage.Downloading && !r.Segmented) &&
                fbReports.Any(r=>r.Stage==UpdateStage.Verifying),
                "single-stream fallback downloads and verifies when server ignores Range");
        }

        // Pause/Resume (segmented): preserves partial progress with matching ETag & paused time is exempt from stall timeout!
        await using(var pauseServer=new AssetTestServer(bigPayload){ETag="\"etag-pause-1\"",WriteSliceBytes=65536,SliceDelayMs=12})
        {
            string tempFile=Path.Combine(temp,"pause-resume.part");
            string stateFile=Releases.StateFilePath(tempFile);
            var reportsList=new List<UpdateProgressReport>();
            using var pause=new DownloadPauseControl();
            var pausedReached=new TaskCompletionSource<UpdateProgressReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            int pauseTriggered=0;
            var progress=new SyncProgress<UpdateProgressReport>(r=>
            {
                lock(reportsList) reportsList.Add(r);
                if(r.Stage==UpdateStage.Downloading && r.Completed>=512*1024 && Interlocked.Exchange(ref pauseTriggered,1)==0)
                    pause.Pause();
                if(r.Stage==UpdateStage.Paused)
                    pausedReached.TrySetResult(r);
            });

            await using var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous);
            var dlTask=Releases.DownloadFromUri(pauseServer.Uri,bigPkg,fs,default,progress,allowLocalHttp:true,pauseControl:pause,stallTimeout:TimeSpan.FromMilliseconds(220));
            var pausedReport=await pausedReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool stateExistedWhilePaused=File.Exists(stateFile);
            // Stay paused for 650ms (~3x the 220ms stall timeout) to prove paused time is exempt from stall handling!
            await Task.Delay(650);
            check(!dlTask.IsCompleted && stateExistedWhilePaused && pausedReport.Completed>0 && pausedReport.Completed<bigPayload.Length,
                "pause halts transfer, persists partial state and stays exempt from stall timeout");
            long rangeBytesBeforeResume=pauseServer.RangeBytesRequested;
            pause.Resume();
            await dlTask;
            await fs.DisposeAsync();
            byte[] actual=await File.ReadAllBytesAsync(tempFile);
            long rangeBytesOnResume=pauseServer.RangeBytesRequested-rangeBytesBeforeResume;
            // Expect 1-byte probe + exact remaining bytes (zero re-download of preserved bytes)
            long expectedResumeBytes=(bigPayload.Length-pausedReport.Completed)+1;
            check(actual.SequenceEqual(bigPayload) &&
                rangeBytesOnResume==expectedResumeBytes &&
                reportsList.Any(r=>r.Stage==UpdateStage.Downloading && r.Resumed) &&
                reportsList.Any(r=>r.Stage==UpdateStage.Verifying) &&
                !File.Exists(stateFile),
                $"segmented Pause/Resume preserves partial progress and completes verified download (paused={pausedReport.Completed}, resumedReq={rangeBytesOnResume}, expected={expectedResumeBytes})");
        }

        // Pause/Resume (single-stream Range with Last-Modified only, < MinParallelBytes)
        byte[] smallPayload=new byte[384*1024];
        Random.Shared.NextBytes(smallPayload);
        string smallHash=Convert.ToHexString(SHA256.HashData(smallPayload));
        var smallPkg=new ReleasePackage(new Version(3,8,4),"NetworkLedger-3.8.4-win-x64.msi",smallHash,smallPayload.Length);
        await using(var smallServer=new AssetTestServer(smallPayload){ETag=null,LastModified=new DateTimeOffset(2026,12,16,13,0,0,TimeSpan.Zero),WriteSliceBytes=32768,SliceDelayMs=15})
        {
            string tempFile=Path.Combine(temp,"small-resume.part");
            using var pause=new DownloadPauseControl();
            var pausedReached=new TaskCompletionSource<UpdateProgressReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            int pauseTriggered=0;
            var smallReports=new List<UpdateProgressReport>();
            var progress=new SyncProgress<UpdateProgressReport>(r=>
            {
                lock(smallReports) smallReports.Add(r);
                if(r.Stage==UpdateStage.Downloading && r.Completed>=96*1024 && Interlocked.Exchange(ref pauseTriggered,1)==0)
                    pause.Pause();
                if(r.Stage==UpdateStage.Paused) pausedReached.TrySetResult(r);
            });
            await using var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous);
            var dlTask=Releases.DownloadFromUri(smallServer.Uri,smallPkg,fs,default,progress,allowLocalHttp:true,pauseControl:pause,stallTimeout:TimeSpan.FromMilliseconds(200));
            var pr=await pausedReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(500);
            long smallBeforeResume=smallServer.RangeBytesRequested;
            pause.Resume();
            await dlTask;
            await fs.DisposeAsync();
            byte[] actual=await File.ReadAllBytesAsync(tempFile);
            long smallOnResume=smallServer.RangeBytesRequested-smallBeforeResume;
            check(actual.SequenceEqual(smallPayload) && pr.Completed>0 &&
                smallOnResume==(smallPayload.Length-pr.Completed)+1 &&
                smallReports.Any(r=>r.Stage==UpdateStage.Downloading && !r.Segmented && r.Resumed),
                "single-stream Range Pause/Resume preserves progress using Last-Modified validator");
        }

        // Safe restart when ETag validator changes while paused
        byte[] oldBytes=new byte[smallPayload.Length];
        Random.Shared.NextBytes(oldBytes);
        await using(var changedServer=new AssetTestServer(oldBytes){ETag="\"etag-v1\"",WriteSliceBytes=32768,SliceDelayMs=15})
        {
            string tempFile=Path.Combine(temp,"validator-changed.part");
            using var pause=new DownloadPauseControl();
            var pausedReached=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int pauseTriggered=0;
            var progress=new SyncProgress<UpdateProgressReport>(r=>
            {
                if(r.Stage==UpdateStage.Downloading && r.Completed>=96*1024 && Interlocked.Exchange(ref pauseTriggered,1)==0)
                    pause.Pause();
                if(r.Stage==UpdateStage.Paused) pausedReached.TrySetResult(true);
            });
            await using var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous);
            var dlTask=Releases.DownloadFromUri(changedServer.Uri,smallPkg,fs,default,progress,allowLocalHttp:true,pauseControl:pause);
            await pausedReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Server swaps asset & ETag while paused -> downloader MUST detect mismatch and restart from byte 0!
            changedServer.SwapPayload(smallPayload,"\"etag-v2\"");
            pause.Resume();
            await dlTask;
            await fs.DisposeAsync();
            byte[] actual=await File.ReadAllBytesAsync(tempFile);
            check(actual.SequenceEqual(smallPayload),
                "restarts safely from byte 0 when server ETag validator changes between pause and resume");
        }

        // Safe restart when server only sends a weak ETag (no strong validator) or no Range support
        await using(var weakServer=new AssetTestServer(smallPayload){ETag="W/\"weak-tag\"",LastModified=null,WriteSliceBytes=32768,SliceDelayMs=15})
        {
            string tempFile=Path.Combine(temp,"weak-etag.part");
            using var pause=new DownloadPauseControl();
            var pausedReached=new TaskCompletionSource<UpdateProgressReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            int pauseTriggered=0;
            var progress=new SyncProgress<UpdateProgressReport>(r=>
            {
                if(r.Stage==UpdateStage.Downloading && r.Completed>=96*1024 && Interlocked.Exchange(ref pauseTriggered,1)==0)
                    pause.Pause();
                if(r.Stage==UpdateStage.Paused) pausedReached.TrySetResult(r);
            });
            await using var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous);
            var dlTask=Releases.DownloadFromUri(weakServer.Uri,smallPkg,fs,default,progress,allowLocalHttp:true,pauseControl:pause);
            var pr=await pausedReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pause.Resume();
            await dlTask;
            await fs.DisposeAsync();
            byte[] actual=await File.ReadAllBytesAsync(tempFile);
            // Because weak ETag cannot safely resume, total served must include full restart (>= payload + pre-pause bytes)
            check(actual.SequenceEqual(smallPayload) && pr.Detail!=null && weakServer.TotalBytesServed>=smallPayload.Length+64*1024,
                "restarts safely from byte 0 when server only provides weak ETag");
        }

        // Safe restart on 200 OK (no Range support) during Pause/Resume
        await using(var noRangeServer=new AssetTestServer(smallPayload){SupportRange=false,WriteSliceBytes=32768,SliceDelayMs=15})
        {
            string tempFile=Path.Combine(temp,"norange-pause.part");
            using var pause=new DownloadPauseControl();
            var pausedReached=new TaskCompletionSource<UpdateProgressReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            int pauseTriggered=0;
            var progress=new SyncProgress<UpdateProgressReport>(r=>
            {
                if(r.Stage==UpdateStage.Downloading && r.Completed>=64*1024 && Interlocked.Exchange(ref pauseTriggered,1)==0)
                    pause.Pause();
                if(r.Stage==UpdateStage.Paused) pausedReached.TrySetResult(r);
            });
            await using var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous);
            var dlTask=Releases.DownloadFromUri(noRangeServer.Uri,smallPkg,fs,default,progress,allowLocalHttp:true,pauseControl:pause);
            var pr=await pausedReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            pause.Resume();
            await dlTask;
            await fs.DisposeAsync();
            byte[] actual=await File.ReadAllBytesAsync(tempFile);
            check(actual.SequenceEqual(smallPayload) && noRangeServer.FullRequests>=2 && pr.Detail!=null,
                "handles Pause/Resume with safe restart when server does not support Range");
        }

        // Cross-call interruption & recovery (dropped connection after 1st chunk, then second DownloadFromUri resumes from disk)
        await using(var dropServer=new AssetTestServer(bigPayload){ETag="\"etag-drop-1\"",FailAfterRangeRequests=2})
        {
            string tempFile=Path.Combine(temp,"interrupt-recover.part");
            string stateFile=Releases.StateFilePath(tempFile);
            bool failedFirst=false;
            await using(var fs1=new FileStream(tempFile,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous))
            {
                try { await Releases.DownloadFromUri(dropServer.Uri,bigPkg,fs1,default,allowLocalHttp:true); }
                catch(IOException) { failedFirst=true; }
            }
            check(failedFirst && File.Exists(tempFile) && File.Exists(stateFile),
                "interrupted segmented download preserves partial file and resume state");

            dropServer.FailAfterRangeRequests=int.MaxValue;
            long servedBeforeResume=dropServer.TotalBytesServed;
            await using(var fs2=new FileStream(tempFile,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous))
            {
                await Releases.DownloadFromUri(dropServer.Uri,bigPkg,fs2,default,allowLocalHttp:true);
            }
            byte[] actual=await File.ReadAllBytesAsync(tempFile);
            long servedOnResume=dropServer.TotalBytesServed-servedBeforeResume;
            check(actual.SequenceEqual(bigPayload) && servedOnResume<bigPayload.Length && !File.Exists(stateFile),
                "cross-call recovery resumes remaining chunks from disk and passes SHA-256");
        }

        // Active stall detection still triggers when NOT paused
        await using(var stallServer=new AssetTestServer(smallPayload){SupportRange=false,WriteSliceBytes=16384,StallAfterBytes=16384})
        {
            string tempFile=Path.Combine(temp,"stall.part");
            bool stalled=false;
            await using(var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous))
            {
                try { await Releases.DownloadFromUri(stallServer.Uri,smallPkg,fs,default,allowLocalHttp:true,stallTimeout:TimeSpan.FromMilliseconds(180)); }
                catch(IOException ex) when(ex.Message.Contains("stalled",StringComparison.OrdinalIgnoreCase)) { stalled=true; }
            }
            check(stalled,"active stall detection triggers when unpaused download stops receiving data");
        }

        // Corruption detection on segmented download (1 flipped byte)
        byte[] corruptPayload=(byte[])bigPayload.Clone();
        corruptPayload[bigPayload.Length/2]^=0xFF;
        await using(var corruptServer=new AssetTestServer(corruptPayload){ETag="\"etag-corrupt\""})
        {
            string tempFile=Path.Combine(temp,"corrupt-seg.part");
            bool rejected=false;
            await using(var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous))
            {
                try { await Releases.DownloadFromUri(corruptServer.Uri,bigPkg,fs,default,allowLocalHttp:true); }
                catch(InvalidDataException) { rejected=true; }
            }
            check(rejected && !File.Exists(Releases.StateFilePath(tempFile)),
                "mandatory SHA-256 rejects corrupted segmented download and clears state");
        }

        // Corruption detection on tampered partial file across resume
        await using(var tamperServer=new AssetTestServer(smallPayload){ETag="\"etag-tamper\"",WriteSliceBytes=32768,SliceDelayMs=15})
        {
            string tempFile=Path.Combine(temp,"tampered-resume.part");
            using var pause=new DownloadPauseControl();
            var pausedReached=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int pauseTriggered=0;
            var progress=new SyncProgress<UpdateProgressReport>(r=>
            {
                if(r.Stage==UpdateStage.Downloading && r.Completed>=96*1024 && Interlocked.Exchange(ref pauseTriggered,1)==0)
                    pause.Pause();
                if(r.Stage==UpdateStage.Paused) pausedReached.TrySetResult(true);
            });
            bool rejectedTamper=false;
            await using(var fs=new FileStream(tempFile,FileMode.Create,FileAccess.ReadWrite,FileShare.ReadWrite,65536,FileOptions.Asynchronous))
            {
                var dlTask=Releases.DownloadFromUri(tamperServer.Uri,smallPkg,fs,default,progress,allowLocalHttp:true,pauseControl:pause);
                await pausedReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
                // Tamper with an already-downloaded byte at offset 16 while paused!
                await RandomAccess.WriteAsync(fs.SafeFileHandle,new byte[]{(byte)(smallPayload[16]^0xAA)},16);
                pause.Resume();
                try { await dlTask; }
                catch(InvalidDataException) { rejectedTamper=true; }
            }
            check(rejectedTamper && !File.Exists(Releases.StateFilePath(tempFile)),
                "mandatory SHA-256 rejects tampered pre-pause partial data after resume");
        }

        // Cancel cleanup (both while actively downloading and while paused)
        await using(var cancelServer=new AssetTestServer(bigPayload){ETag="\"etag-cancel\"",WriteSliceBytes=32768,SliceDelayMs=25})
        {
            // 1) Cancel while paused
            string stageDir=Path.Combine(temp,"cancel-paused");
            Directory.CreateDirectory(stageDir);
            string partFile=Path.Combine(stageDir,bigPkg.Name+".part");
            using var cts=new CancellationTokenSource();
            using var pause=new DownloadPauseControl();
            var pausedReached=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int pauseTriggered=0;
            var progress=new SyncProgress<UpdateProgressReport>(r=>
            {
                if(r.Stage==UpdateStage.Downloading && r.Completed>=256*1024 && Interlocked.Exchange(ref pauseTriggered,1)==0)
                    pause.Pause();
                if(r.Stage==UpdateStage.Paused) pausedReached.TrySetResult(true);
            });
            bool canceledWhilePaused=false;
            await using(var fs=new FileStream(partFile,FileMode.Create,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous))
            {
                var dlTask=Releases.DownloadFromUri(cancelServer.Uri,bigPkg,fs,cts.Token,progress,allowLocalHttp:true,pauseControl:pause);
                await pausedReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
                cts.Cancel();
                try { await dlTask; }
                catch(OperationCanceledException) { canceledWhilePaused=true; }
            }
            Releases.CleanupPartial(partFile,stageDir);
            check(canceledWhilePaused && !File.Exists(partFile) && !File.Exists(Releases.StateFilePath(partFile)) && !Directory.Exists(stageDir),
                "cancel while paused aborts immediately and cleans up part, state and empty folder");

            // 2) Cancel during active download
            string stageDir2=Path.Combine(temp,"cancel-active");
            Directory.CreateDirectory(stageDir2);
            string partFile2=Path.Combine(stageDir2,bigPkg.Name+".part");
            using var cts2=new CancellationTokenSource();
            bool canceledActive=false;
            var progress2=new SyncProgress<UpdateProgressReport>(r=>
            {
                if(r.Stage==UpdateStage.Downloading && r.Completed>=128*1024) cts2.Cancel();
            });
            await using(var fs=new FileStream(partFile2,FileMode.Create,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous))
            {
                try { await Releases.DownloadFromUri(cancelServer.Uri,bigPkg,fs,cts2.Token,progress2,allowLocalHttp:true); }
                catch(OperationCanceledException) { canceledActive=true; }
            }
            Releases.CleanupPartial(partFile2,stageDir2);
            check(canceledActive && !File.Exists(partFile2) && !File.Exists(Releases.StateFilePath(partFile2)) && !Directory.Exists(stageDir2),
                "cancel during active download aborts and cleans up part, state and empty folder");
        }
    }

    sealed class SyncProgress<T>(Action<T> onReport):IProgress<T>
    {
        public void Report(T value)=>onReport(value);
    }

    sealed class LocalHttpServer:IAsyncDisposable
    {
        readonly TcpListener listener=new(IPAddress.Loopback,0);
        readonly CancellationTokenSource cts=new();
        readonly Task loop;
        readonly int port;

        public LocalHttpServer(Func<string,Dictionary<string,string>,(int Status,string ContentType,byte[] Body,(string Name,string Value)[] Headers)> handler)
        {
            listener.Start();
            port=((IPEndPoint)listener.LocalEndpoint).Port;
            loop=Task.Run(async ()=>
            {
                while(!cts.IsCancellationRequested)
                {
                    try
                    {
                        var client=await listener.AcceptTcpClientAsync(cts.Token);
                        _=Task.Run(async ()=>
                        {
                            using(client)
                            await using(var net=client.GetStream())
                            using(var reader=new StreamReader(net,Encoding.ASCII,leaveOpen:true))
                            {
                                string? reqLine=await reader.ReadLineAsync();
                                if(string.IsNullOrEmpty(reqLine)) return;
                                string path=reqLine.Split(' ')[1];
                                var hdrs=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                                string? line;
                                while(!string.IsNullOrEmpty(line=await reader.ReadLineAsync()))
                                {
                                    int idx=line.IndexOf(':');
                                    if(idx>0) hdrs[line[..idx].Trim()]=line[(idx+1)..].Trim();
                                }
                                var (status,ct,body,extra)=handler(path,hdrs);
                                var sb=new StringBuilder();
                                sb.Append($"HTTP/1.1 {status} {(status==200?"OK":"Error")}\r\nContent-Type: {ct}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n");
                                foreach(var (n,v) in extra) sb.Append($"{n}: {v}\r\n");
                                sb.Append("\r\n");
                                await net.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()),cts.Token);
                                if(body.Length>0) await net.WriteAsync(body,cts.Token);
                            }
                        });
                    }
                    catch(OperationCanceledException){break;}
                    catch{if(cts.IsCancellationRequested) break;}
                }
            });
        }

        public Uri Uri(string path)=>new($"http://127.0.0.1:{port}{path}");

        public async ValueTask DisposeAsync()
        {
            cts.Cancel();
            listener.Stop();
            try { await loop; } catch { }
            cts.Dispose();
        }
    }

    sealed class AssetTestServer:IAsyncDisposable
    {
        readonly TcpListener listener=new(IPAddress.Loopback,0);
        readonly CancellationTokenSource cts=new();
        readonly Task loop;
        readonly int port;
        readonly object swapLock=new();
        byte[] payload;
        int rangeRequests;
        int fullRequests;
        long totalBytesServed;
        long rangeBytesRequested;

        public bool SupportRange { get; set; }=true;
        public string? ETag { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public int WriteSliceBytes { get; set; }=524288;
        public int SliceDelayMs { get; set; }=0;
        public int FailAfterRangeRequests { get; set; }=int.MaxValue;
        public long StallAfterBytes { get; set; }=long.MaxValue;
        public int RangeRequests=>Volatile.Read(ref rangeRequests);
        public int FullRequests=>Volatile.Read(ref fullRequests);
        public long TotalBytesServed=>Interlocked.Read(ref totalBytesServed);
        public long RangeBytesRequested=>Interlocked.Read(ref rangeBytesRequested);
        public Uri Uri=>new($"http://127.0.0.1:{port}/pkg.exe");

        public AssetTestServer(byte[] initialPayload)
        {
            payload=initialPayload;
            listener.Start();
            port=((IPEndPoint)listener.LocalEndpoint).Port;
            loop=Task.Run(async ()=>
            {
                while(!cts.IsCancellationRequested)
                {
                    try
                    {
                        var client=await listener.AcceptTcpClientAsync(cts.Token);
                        _=HandleClient(client);
                    }
                    catch(OperationCanceledException){break;}
                    catch{if(cts.IsCancellationRequested) break;}
                }
            });
        }

        public void SwapPayload(byte[] nextPayload,string? nextETag,DateTimeOffset? nextLastModified=null)
        {
            lock(swapLock)
            {
                payload=nextPayload;
                ETag=nextETag;
                if(nextLastModified.HasValue) LastModified=nextLastModified;
            }
        }

        async Task HandleClient(TcpClient client)
        {
            try
            {
                using(client)
                await using(var net=client.GetStream())
                using(var reader=new StreamReader(net,Encoding.ASCII,leaveOpen:true))
                {
                    string? reqLine=await reader.ReadLineAsync(cts.Token);
                    if(string.IsNullOrEmpty(reqLine)) return;
                    string? rangeHdr=null;
                    string? ifRangeHdr=null;
                    string? line;
                    while(!string.IsNullOrEmpty(line=await reader.ReadLineAsync(cts.Token)))
                    {
                        if(line.StartsWith("Range:",StringComparison.OrdinalIgnoreCase)) rangeHdr=line[6..].Trim();
                        else if(line.StartsWith("If-Range:",StringComparison.OrdinalIgnoreCase)) ifRangeHdr=line[9..].Trim();
                    }

                    byte[] data;
                    string? etag;
                    DateTimeOffset? lm;
                    lock(swapLock) { data=payload; etag=ETag; lm=LastModified; }

                    bool ifRangeMatches=true;
                    if(!string.IsNullOrEmpty(ifRangeHdr))
                    {
                        if(ifRangeHdr.StartsWith('"'))
                            ifRangeMatches=string.Equals(ifRangeHdr,etag,StringComparison.Ordinal);
                        else if(DateTimeOffset.TryParse(ifRangeHdr,out var parsedLm))
                            ifRangeMatches=lm.HasValue && lm.Value==parsedLm;
                    }

                    var sb=new StringBuilder();
                    if(SupportRange && ifRangeMatches && rangeHdr!=null && rangeHdr.StartsWith("bytes="))
                    {
                        int count=Interlocked.Increment(ref rangeRequests);
                        var parts=rangeHdr[6..].Split('-');
                        long s=long.Parse(parts[0]),e=long.Parse(parts[1]);
                        int len=(int)(e-s+1);
                        Interlocked.Add(ref rangeBytesRequested,len);
                        sb.Append($"HTTP/1.1 206 Partial Content\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {s}-{e}/{data.Length}\r\nContent-Length: {len}\r\nConnection: close\r\n");
                        if(!string.IsNullOrEmpty(etag)) sb.Append($"ETag: {etag}\r\n");
                        if(lm.HasValue) sb.Append($"Last-Modified: {lm.Value:R}\r\n");
                        sb.Append("\r\n");
                        await net.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()),cts.Token);
                        if(count>FailAfterRangeRequests) return; // Drop connection mid-transfer
                        await WriteBodyAsync(net,data,(int)s,len);
                    }
                    else
                    {
                        Interlocked.Increment(ref fullRequests);
                        sb.Append($"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\nConnection: close\r\n");
                        if(!string.IsNullOrEmpty(etag)) sb.Append($"ETag: {etag}\r\n");
                        if(lm.HasValue) sb.Append($"Last-Modified: {lm.Value:R}\r\n");
                        sb.Append("\r\n");
                        await net.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()),cts.Token);
                        await WriteBodyAsync(net,data,0,data.Length);
                    }
                }
            }
            catch { }
        }

        async Task WriteBodyAsync(NetworkStream net,byte[] data,int offset,int length)
        {
            int sent=0;
            while(sent<length && !cts.IsCancellationRequested)
            {
                int chunk=Math.Min(WriteSliceBytes,length-sent);
                await net.WriteAsync(data.AsMemory(offset+sent,chunk),cts.Token);
                sent+=chunk;
                Interlocked.Add(ref totalBytesServed,chunk);
                if(sent>=StallAfterBytes)
                {
                    await Task.Delay(5000,cts.Token);
                    return;
                }
                if(SliceDelayMs>0 && sent<length)
                    await Task.Delay(SliceDelayMs,cts.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            cts.Cancel();
            listener.Stop();
            try { await loop; } catch { }
            cts.Dispose();
        }
    }
}
