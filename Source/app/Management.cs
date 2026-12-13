using System.IO.Pipes;
using System.Net.Security;
using System.Security.AccessControl;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using System.Buffers.Binary;

namespace NetworkLedger;

sealed record RemoteApp(string Path,long Down,long Up,int Download,int Upload,bool Editable)
{
    public string Name=>Usage.FileName(Path);
    public string Traffic=>Usage.Size(Down+Up);
    public string Rates=>Cap.Format(Download)+" / "+Cap.Format(Upload);
}
sealed record RemoteStatus(string Machine,bool Recording,bool FirewallAvailable,long DownBps,long UpBps,int ActiveApps,int ActiveRules,int AlertCount);
sealed record RemoteFlow(string Name,string App,string Endpoint,string Host,string Protocol,long Received,long Sent,long RateBytes,DateTimeOffset Last)
{
    public string Traffic=>Usage.Size(Received+Sent);
    public string Speed=>Usage.Rate(RateBytes);
}
sealed record RemoteAlert(DateTimeOffset Time,AlertKind Kind,string Title,string Detail,string Path)
{
    public string When=>Time.ToLocalTime().ToString("MMM d, HH:mm:ss");
}
sealed record RemoteRule(string Name,string Direction,string Action,bool Enabled,string Detail);
sealed record Request(string Action,string? Path=null,int Download=0,int Upload=0);
sealed record Reply(RemoteApp[] Apps,bool Manage=false,string? Error=null,
    RemoteStatus? Status=null,RemoteFlow[]? Flows=null,RemoteAlert[]? Alerts=null,RemoteRule[]? FirewallRules=null);

// A single Windows-account ACL controls access. Clients pin the temporary TLS
// certificate independently, including for local third-party integrations.
sealed class Management : IDisposable
{
    const string Pipe="NetworkLedger.v3";
    readonly NamedPipeServerStream server;
    readonly X509Certificate2 certificate;
    readonly CancellationTokenSource stop=new();
    public string Pin=>certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public Management(SecurityIdentifier sid)
    {
        using var rsa=RSA.Create(2048);
        var request=new CertificateRequest("CN=NetworkLedger",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,false));
        using var temp=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddDays(1));
        // Schannel requires a persisted private key for server credentials. The
        // temporary key container is released with the certificate.
        certificate=X509CertificateLoader.LoadPkcs12(temp.Export(X509ContentType.Pfx),null);
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.ReadWrite,AccessControlType.Allow));
        try
        {
            server=NamedPipeServerStreamAcl.Create(Pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,8192,8192,acl);
        }
        catch{certificate.Dispose();throw;}
    }
    static async Task Write<T>(Stream stream,T value,CancellationToken token)
    {
        var data=JsonSerializer.SerializeToUtf8Bytes(value);
        var size=new byte[4];BinaryPrimitives.WriteInt32BigEndian(size,data.Length);
        await stream.WriteAsync(size,token);await stream.WriteAsync(data,token);await stream.FlushAsync(token);
    }
    static async Task<T> Read<T>(Stream stream,int limit,CancellationToken token)
    {
        byte[] size=new byte[4];
        await stream.ReadExactlyAsync(size,token);
        int length=BinaryPrimitives.ReadInt32BigEndian(size);
        if(length<1 || length>limit) throw new InvalidDataException("Invalid message length.");
        var data=new byte[length];
        await stream.ReadExactlyAsync(data,token);
        return JsonSerializer.Deserialize<T>(data)??throw new InvalidDataException();
    }
    public async Task Serve(Func<Request,Reply> handle,Action<string> status)
    {
        var token=stop.Token;
        while(!token.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(token);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                using var secure=new SslStream(server,true);
                await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{
                    ServerCertificate=certificate,EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13},timeout.Token);
                var request=await Read<Request>(secure,8192,timeout.Token);
                token.ThrowIfCancellationRequested();
                var response=handle(request);
                status(response.Error??(request.Action=="rates"?"Updated app rates":"Served "+request.Action));
                await Write(secure,response,timeout.Token);
                // Disconnect discards unread pipe data. Let the one-request client
                // finish reading and close, bounded by the existing session timeout.
                try{_ = await secure.ReadAsync(new byte[1],timeout.Token);}
                catch(IOException){}
            }
            catch(Exception ex) when(!token.IsCancellationRequested)
            {
                status("Request failed. "+ex.Message);
                await Task.Delay(250);
            }
            catch(Exception) when(token.IsCancellationRequested){return;}
            finally{if(!token.IsCancellationRequested && server.IsConnected) server.Disconnect();}
        }
    }
    public static async Task<Reply> Call(string computer,string pin,Request request,CancellationToken cancellation=default)
    {
        if(computer.Length==0 || computer.Length>253 || computer.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-' && c!='.') ||
            pin.Length!=64 || !pin.All(char.IsAsciiHexDigit)) throw new ArgumentException("Enter a trusted computer name and its 64-character certificate fingerprint.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var client=new NamedPipeClientStream(computer,Pipe,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
        await client.ConnectAsync(5000,timeout.Token);
        using var secure=new SslStream(client,false,(_,cert,_,_)=>cert!=null &&
            string.Equals(pin,cert.GetCertHashString(HashAlgorithmName.SHA256),StringComparison.OrdinalIgnoreCase));
        await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions{
            TargetHost="NetworkLedger",EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13},timeout.Token);
        await Write(secure,request,timeout.Token);
        return await Read<Reply>(secure,8*1024*1024,timeout.Token);
    }
    public void Dispose()
    {
        if(stop.IsCancellationRequested) return;
        stop.Cancel();server.Dispose();certificate.Dispose();stop.Dispose();
    }
}
