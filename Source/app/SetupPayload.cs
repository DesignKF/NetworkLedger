using System.Security.Cryptography;

namespace NetworkLedger;

sealed class SetupFileBusyException(string path,Exception inner) : IOException(
    $"Windows is using {path}. Close Network Ledger and any other apps using this file, then retry."+
    (path.EndsWith(".sys",StringComparison.OrdinalIgnoreCase)?" If the driver is still in use, restart Windows before retrying.":""),inner);

static class SetupPayload
{
    sealed record Change(string Source,string Destination,string Staged,string? Backup);

    static bool Identical(string source,string destination,long size)
    {
        // A loaded driver can be read but cannot be overwritten, even by an administrator.
        using var current=File.Open(destination,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        if(current.Length!=size) return false;
        using var incoming=File.OpenRead(source);
        return SHA256.HashData(current).AsSpan().SequenceEqual(SHA256.HashData(incoming));
    }

    static void Retry(string file,Action operation,CancellationToken ct)
    {
        for(int attempt=0;;attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { operation();return; }
            catch(IOException ex) when((ex.HResult&0xffff) is 32 or 33 or 1224)
            {
                if(attempt==5) throw new SetupFileBusyException(file,ex);
                if(ct.WaitHandle.WaitOne(250*(attempt+1))) ct.ThrowIfCancellationRequested();
            }
        }
    }

    // Runs on a worker. Check every changed file before touching the old payload.
    internal static long Install(string source,string target,IProgress<SetupProgress> progress,CancellationToken ct)
    {
        var files=Directory.GetFiles(source,"*",SearchOption.AllDirectories);
        var changes=new List<Change>();
        string stage=Path.Combine(target,".nl-setup-"+Guid.NewGuid().ToString("N"));
        long bytes=0;
        for(int i=0;i<files.Length;i++)
        {
            ct.ThrowIfCancellationRequested();
            var src=files[i];
            var rel=Path.GetRelativePath(source,src);
            var dest=Path.Combine(target,rel);
            long length=new FileInfo(src).Length;
            bytes+=length;
            if(i%10==0) progress.Report(new(24+20d*i/files.Length,"Checking application files…",rel));
            bool exists=File.Exists(dest);
            if(exists)
            {
                bool same=false;
                Retry(dest,()=>
                {
                    same=Identical(src,dest,length);
                    if(!same) File.Open(dest,FileMode.Open,FileAccess.Write,FileShare.Read).Dispose();
                },ct);
                if(same) continue;
            }
            changes.Add(new(src,dest,Path.Combine(stage,i+".new"),exists?Path.Combine(stage,i+".old"):null));
        }
        if(changes.Count==0) return bytes;
        Directory.CreateDirectory(stage);
        var committed=new Stack<Change>();
        bool keepBackup=false;
        try
        {
            for(int i=0;i<changes.Count;i++)
            {
                ct.ThrowIfCancellationRequested();
                var change=changes[i];
                Directory.CreateDirectory(Path.GetDirectoryName(change.Destination)!);
                File.Copy(change.Source,change.Staged);
                if(i%5==0) progress.Report(new(44+23d*i/changes.Count,"Preparing changed files…",Path.GetFileName(change.Source)));
            }
            progress.Report(new(70,"Installing application files…",$"Updating {changes.Count} of {files.Length} files."));
            foreach(var change in changes)
            {
                Retry(change.Destination,()=>
                {
                    if(change.Backup==null) File.Move(change.Staged,change.Destination);
                    else File.Replace(change.Staged,change.Destination,change.Backup);
                },ct);
                committed.Push(change);
            }
            return bytes;
        }
        catch(Exception error)
        {
            var failures=new List<Exception>();
            foreach(var change in committed)
            {
                try
                {
                    if(change.Backup==null) File.Delete(change.Destination);
                    else File.Move(change.Backup,change.Destination,true);
                }
                catch(Exception rollback){failures.Add(rollback);}
            }
            if(failures.Count>0)
            {
                keepBackup=true;
                throw new AggregateException($"Setup could not restore all files. Backups are in {stage}.",new[]{error}.Concat(failures));
            }
            throw;
        }
        finally
        {
            if(!keepBackup)
                try { Directory.Delete(stage,true); }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }
}
