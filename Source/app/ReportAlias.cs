using System.Security.Cryptography;
using System.Text;

namespace NetworkLedger;

static class ReportAlias
{
    public static string For(byte[] key,string kind,string value)=>kind+"-"+Convert.ToHexString(
        HMACSHA256.HashData(key,Encoding.UTF8.GetBytes(kind+":"+value.ToUpperInvariant())))[..12];
}
