using System.IO.Compression;
using System.Text.Json;

namespace NetworkLedger;

static class BackupArchive
{
    static readonly HashSet<string> RootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "view.json","access.json","limits-v3.json","limits.json","budget.json","alert-options.json",
        "alert-allowlist.json","known-apps.json","alerts.json","connections.json","quota-counters.json"
    };

    public static void Export(string historyDirectory,string zipPath,bool includeHistory)
    {
        var root = Path.GetFullPath(Path.Combine(historyDirectory,".."));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("No Network Ledger data folder exists yet.");
        var temp = zipPath+".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        if (File.Exists(temp)) File.Delete(temp);
        using (var zip = ZipFile.Open(temp,ZipArchiveMode.Create))
        {
            foreach (var name in RootFiles)
            {
                var path = Path.Combine(root,name);
                if (File.Exists(path)) zip.CreateEntryFromFile(path,name,CompressionLevel.Optimal);
            }
            var networks = Path.Combine(root,"Networks");
            if (Directory.Exists(networks))
                foreach (var file in Directory.EnumerateFiles(networks,"*.json"))
                    zip.CreateEntryFromFile(file,"Networks/"+Path.GetFileName(file),CompressionLevel.Optimal);
            if (includeHistory && Directory.Exists(historyDirectory))
                foreach (var file in Directory.EnumerateFiles(historyDirectory,"*.json"))
                    zip.CreateEntryFromFile(file,"History/"+Path.GetFileName(file),CompressionLevel.Optimal);
        }
        File.Move(temp,zipPath,true);
    }

    public static int Import(string zipPath,string historyDirectory)
    {
        var root = Path.GetFullPath(Path.Combine(historyDirectory,".."));
        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count == 0 || zip.Entries.Count > 10000 || zip.Entries.Sum(e=>e.Length) > 1024L*1024*1024)
            throw new InvalidDataException("Backup archive is empty or exceeds safety limits.");

        var validated = new List<(string Dest,byte[] Content)>();
        var rootWithSep = root.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
        foreach (var entry in zip.Entries)
        {
            var rel = entry.FullName.Replace('\\','/');
            if (rel.EndsWith('/')) continue;
            if (rel.Contains(':') || rel.StartsWith('/') || rel.Split('/').Any(p=>p is "" or "." or ".."))
                throw new InvalidDataException("Unsafe entry path in backup: "+entry.FullName);
            bool allowed = RootFiles.Contains(rel)
                || (rel.StartsWith("Networks/",StringComparison.OrdinalIgnoreCase) && rel.Count(c=>c=='/')==1 && rel.EndsWith(".json",StringComparison.OrdinalIgnoreCase))
                || (rel.StartsWith("History/",StringComparison.OrdinalIgnoreCase) && rel.Count(c=>c=='/')==1 && rel.EndsWith(".json",StringComparison.OrdinalIgnoreCase));
            if (!allowed) throw new InvalidDataException("Unsupported file in backup: "+rel);

            var dest = Path.GetFullPath(Path.Combine(root,rel));
            if (!dest.StartsWith(rootWithSep,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup path traversal rejected.");

            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var bytes = ms.ToArray();
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                throw new InvalidDataException("Invalid JSON backup entry: "+rel);
            validated.Add((dest,bytes));
        }

        foreach (var (dest,bytes) in validated)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            var tmp = dest+".tmp";
            File.WriteAllBytes(tmp,bytes);
            File.Move(tmp,dest,true);
        }
        return validated.Count;
    }
}
