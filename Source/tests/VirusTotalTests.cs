using System.Net;
using NetworkLedger;

static class VirusTotalTests
{
    sealed class FakeService : HttpMessageHandler
    {
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Requests++;
            if(request.Headers.GetValues("x-apikey").Single()!="sampleKey") throw new Exception("Wrong key");
            if(request.Method==HttpMethod.Get && request.RequestUri!.AbsoluteUri=="https://www.virustotal.com/api/v3/files/upload_url")
                return new(HttpStatusCode.OK){Content=new StringContent("""{"data":"https://virustotal.com.example.org/unknown"}""")};
            if(request.Method!=HttpMethod.Post || request.RequestUri!.AbsoluteUri!="https://www.virustotal.com/api/v3/files")
                throw new Exception("Unexpected destination");
            var file=((MultipartFormDataContent)request.Content!).Single();
            var info=file.Headers.ContentDisposition!;
            if(info.Name?.Trim('"')!="file" || info.FileName?.Trim('"')!="test file.exe" || await file.ReadAsStringAsync(token)!="abc")
                throw new Exception("Wrong multipart contents");
            return new(HttpStatusCode.OK){Content=new StringContent("""{"data":{"id":"sample"}}""")};
        }
    }
    public static async Task Run(string temp,Action<bool,string> check)
    {
        string path=Path.Combine(temp,"test file.exe");
        await File.WriteAllTextAsync(path,"abc");
        const string report="https://www.virustotal.com/gui/file/ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        await using(var file=VirusTotal.Open(path))
            check(await VirusTotal.Report(file,default)==report,"VirusTotal lookup contains only SHA-256");
        var service=new FakeService();
        check(await VirusTotal.Submit(path,"sampleKey",default,service)==report && service.Requests==1,
            "simulated VirusTotal upload sends the selected contents and basename only");
        using(var file=File.OpenWrite(path)) file.SetLength(33*1024*1024);
        service=new();
        try { await VirusTotal.Submit(path,"sampleKey",default,service);throw new Exception("Unsafe upload URL accepted"); }
        catch(InvalidDataException) { check(service.Requests==1,"no upload to untrusted host"); }
    }
}
