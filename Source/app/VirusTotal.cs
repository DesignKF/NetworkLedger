using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace NetworkLedger;

sealed record VirusTotalVerdict(int Malicious,int Suspicious,int Harmless,int Undetected,string Link)
{
    public int Total => Malicious+Suspicious+Harmless+Undetected;
    public string Summary => Malicious>0
        ? $"VirusTotal · {Malicious} malicious, {Suspicious} suspicious of {Total} engines"
        : Suspicious>0
            ? $"VirusTotal · {Suspicious} suspicious of {Total} engines"
            : $"VirusTotal · 0 detections of {Total} engines";
}

static class VirusTotal
{
    public const string Website="https://www.virustotal.com/gui/home/upload";
    const string Files="https://www.virustotal.com/api/v3/files";
    public static FileStream Open(string path)=>new(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,
        FileOptions.Asynchronous|FileOptions.SequentialScan);
    public static async Task<string> Report(Stream file,CancellationToken token)=>
        "https://www.virustotal.com/gui/file/"+Convert.ToHexStringLower(await SHA256.HashDataAsync(file,token));
    public static string IpReportUrl(string ip)=>"https://www.virustotal.com/gui/ip-address/"+Uri.EscapeDataString(ip);
    public static string DomainReportUrl(string host)=>"https://www.virustotal.com/gui/domain/"+Uri.EscapeDataString(host);

    public static bool ValidKey(string key)=>!string.IsNullOrWhiteSpace(key) && key.All(char.IsAsciiLetterOrDigit);

    public static async Task<VirusTotalVerdict?> LookupReport(string sha256,string key,CancellationToken token,HttpMessageHandler? handler=null)
    {
        if(sha256.Length!=64 || !sha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Invalid SHA-256 hash.");
        if(!ValidKey(key))
            throw new ArgumentException("Enter a valid VirusTotal API key.");
        var hash=sha256.ToLowerInvariant();
        using var http=new HttpClient(handler??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
            {Timeout=TimeSpan.FromSeconds(20),MaxResponseContentBufferSize=1024*1024};
        http.DefaultRequestHeaders.Add("x-apikey",key);
        using var response=await http.GetAsync(Files+"/"+hash,token);
        if(response.StatusCode==HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var stats=doc.RootElement.GetProperty("data").GetProperty("attributes").GetProperty("last_analysis_stats");
        int Stat(string name)=>stats.TryGetProperty(name,out var el) && el.TryGetInt32(out int v)?v:0;
        return new(Stat("malicious"),Stat("suspicious"),Stat("harmless"),Stat("undetected"),"https://www.virustotal.com/gui/file/"+hash);
    }

    public static async Task<string> Submit(string path,string key,CancellationToken token,HttpMessageHandler? handler=null)
    {
        if(!ValidKey(key))
            throw new ArgumentException("Enter a valid VirusTotal API key.");
        await using var file=Open(path);
        if(file.Length is 0 or >650*1024*1024) throw new IOException("Choose a non-empty file up to 650 MB.");
        // Hold the same read handle for hashing and uploading.
        var report=await Report(file,token);
        file.Position=0;
        using var http=new HttpClient(handler??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false})
            {Timeout=TimeSpan.FromMinutes(10),MaxResponseContentBufferSize=1024*1024};
        http.DefaultRequestHeaders.Add("x-apikey",key);
        var destination=new Uri(Files);
        if(file.Length>32*1024*1024)
        {
            using var json=JsonDocument.Parse(await http.GetStringAsync(Files+"/upload_url",token));
            if(!Uri.TryCreate(json.RootElement.GetProperty("data").GetString(),UriKind.Absolute,out destination) ||
                destination.Scheme!="https" || !destination.IsDefaultPort || destination.UserInfo!="" ||
                !(destination.Host=="virustotal.com" || destination.Host.EndsWith(".virustotal.com",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("VirusTotal returned an unexpected upload address.");
        }
        using var body=new MultipartFormDataContent();
        body.Add(new StreamContent(file),"file",Usage.FileName(path));
        using var response=await http.PostAsync(destination,body,token);
        response.EnsureSuccessStatusCode();
        using var result=JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        if(!result.RootElement.TryGetProperty("data",out var data) || !data.TryGetProperty("id",out var id) ||
           string.IsNullOrWhiteSpace(id.GetString())) throw new InvalidDataException("VirusTotal did not confirm submission.");
        return report;
    }
}
