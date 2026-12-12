using System.IO.Compression;
using System.Security.Cryptography;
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
        object Release(string version,bool installed=false,bool preview=false,bool draft=false,string? digest=null)=>new{
            tag_name="v"+version,draft,prerelease=preview,
            assets=new[]{new{name=Releases.PackageName(new Version(version),installed),digest=digest??hash,size=bytes.Length}}};
        string json=JsonSerializer.Serialize(new[]{Release("3.0.0"),Release("3.2.0"),Release("3.4.0",true),Release("4.0.0",preview:true),
            Release("4.2.0",draft:true),Release("3.5.0",digest:"invalid")});
        var list=Releases.Parse(json,false);
        check(list.Count==2 && list[0].Version.ToString()=="3.2.0" && list[1].Version.ToString()=="3.0.0" &&
            Releases.Parse(json,true).Single().Version.ToString()=="3.4.0","stable release order, edition matching, upgrade and rollback");
        using var dest=new MemoryStream();
        await Releases.Verify(new MemoryStream(bytes),dest,list[0],default);
        check(dest.ToArray().SequenceEqual(bytes),"verified package bytes");
        foreach(var bad in new byte[][]{[1,2],[1,2,4],[1,2,3,4]})
        {
            try{await Releases.Verify(new MemoryStream(bad),Stream.Null,list[0],default);throw new Exception("Accepted bad download");}
            catch(InvalidDataException){check(true,"reject altered or incomplete package");}
        }
        using var zip=new MemoryStream();
        using(var archive=new ZipArchive(zip,ZipArchiveMode.Create,true))
        {
            archive.CreateEntry("Network Ledger/NetworkLedger.exe");
            archive.CreateEntry("Network Ledger/../invalid.txt");
        }
        try{Releases.ExtractPortable(zip,temp);throw new Exception("Unexpected entry accepted");}
        catch(InvalidDataException){check(!File.Exists(Path.Combine(temp,"invalid.txt")),"portable extraction rejects traversal before writing");}
    }
}
