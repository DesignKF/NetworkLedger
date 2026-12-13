using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NetworkLedger;

sealed partial class Client
{
    internal static readonly string[] TypeChoices=["Automatic","Phone","Computer","Laptop","Tablet","TV","Printer",
        "Camera","Speaker","Game console","Streaming device","Smart home","Watch","Storage","Router","Access point","Other"];
    public string CustomType {get;set;}="";
    public string ImportedName {get;set;}="";
    public string ResolvedName {get;set;}="";
    // Hints joined by IP alone are transient and never become saved device identities.
    [JsonIgnore] public string WindowsHint {get;set;}="";
    [JsonIgnore] public string HintSource {get;set;}="";
    [JsonIgnore] public string Detected=>RouterName!=""?RouterName:ImportedName!=""?ImportedName:
        ResolvedName!=""?ResolvedName:WindowsHint!=""?WindowsHint:"Unknown";
    [JsonIgnore] public string NameSource=>RouterName!=""?"router link":ImportedName!=""?"router list":
        ResolvedName!=""?"Windows name lookup":WindowsHint!=""?HintSource:"";
    [JsonIgnore] public string Display=>Label!=""?Label:NameSource!=""?Detected:Identifier;
    [JsonIgnore] public string ModelLine=>Model=="" && Maker=="Unknown"?"":ModelText;
    [JsonIgnore] public string TypeGroup=>DeviceType.Split(" (",2)[0];
    [JsonIgnore] public string NameTip=>Label!=""?Label+" · your name":NameSource!=""?Detected+" · "+NameSource:
        "Generated label from the MAC address. Select to name this device.";
    [JsonIgnore] public string Identifier
    {
        get
        {
            string tag=Mac.Length==17?Mac[^8..].Replace(":",""):"";
            string vendor=Vendor;
            string prefix=vendor!=""?vendor.Split(' ')[0].TrimEnd(',','.'):Mac.Length==17 &&
                (Convert.ToByte(Mac[..2],16)&2)!=0?"Local MAC":"Device";
            return prefix+" · "+tag;
        }
    }
    [JsonIgnore] public string DeviceType
    {
        get
        {
            if(CustomType!="") return CustomType+" (yours)";
            if(ReportedType!="") return ReportedType+" (reported)";
            string guess=Infer(Label+" "+Model+" "+Detected.Split('.')[0]);
            if(guess=="" && HintSource=="Windows printer port" && Detected==WindowsHint) guess="Printer";
            return guess==""?"Unknown":guess+" (inferred)";
        }
    }
    [JsonIgnore] public string Icon=>DeviceType.Split(' ')[0].ToLowerInvariant() switch
    {
        "phone" or "smartphone"=>"\uE8EA","computer" or "laptop"=>"\uE7F8","tv"=>"\uE7F4",
        "printer"=>"\uE749","tablet"=>"\uE70A","camera"=>"\uE722","speaker"=>"\uE767",
        "streaming"=>"\uE8B2","game"=>"\uE7FC","storage"=>"\uEDA2","smart"=>"\uE80F",
        "router" or "access"=>"\uE701","watch"=>"\uE916",_=>"\uE772"
    };
    static string Infer(string text)
    {
        foreach(string word in text.ToLowerInvariant().Split([' ','-','_','.','(',')','/'],StringSplitOptions.RemoveEmptyEntries))
        {
            if(word is "phone" or "smartphone" or "redmi" or "oneplus" or "pixel" || word.StartsWith("iphone")) return "Phone";
            if(word is "laptop" or "notebook" or "thinkpad" || word.StartsWith("macbook")) return "Laptop";
            if(word is "desktop" or "imac" or "pc" or "workstation" or "macmini") return "Computer";
            if(word is "tv" or "smarttv" or "television" or "bravia" or "webostv") return "TV";
            if(word is "printer" or "laserjet" or "deskjet" or "officejet" or "pixma" or "ecotank") return "Printer";
            if(word is "tablet" or "ipad") return "Tablet";
            if(word=="android") return "Android device";
            if(word is "camera" or "ipcam" or "doorbell" or "cctv") return "Camera";
            if(word is "speaker" or "homepod" or "sonos") return "Speaker";
            if(word is "xbox" or "ps4" or "ps5" or "playstation") return "Game console";
            if(word is "chromecast" or "firetv" or "appletv" or "roku") return "Streaming device";
            if(word is "thermostat" or "smartplug" or "bulb") return "Smart home";
            if(word is "nas" or "diskstation") return "Storage";
            if(word is "watch" or "applewatch") return "Watch";
        }
        return "";
    }
    internal static string CleanName(string? raw)
    {
        string value=(raw??"").Trim().Trim('"').TrimEnd('.');
        if(value.Length is 0 or >100 || !value.Any(char.IsLetter) || value.Any(char.IsControl) ||
            IPAddress.TryParse(value,out _) || LocalNetwork.Mac(value)!="") return "";
        return value.ToLowerInvariant() is "unknown" or "unavailable" or "localhost" or "none" or "null" or "n/a" or
            "dynamic" or "static" or "online" or "offline" or "dhcp" or "ethernet" or "wi-fi" or "wifi"?"":value;
    }

    internal static string NameFromRow(string line,Match ip,Match mac)
    {
        int start=Math.Min(ip.Index,mac.Index);
        int end=Math.Max(ip.Index+ip.Length,mac.Index+mac.Length);
        int left=Math.Min(ip.Index+ip.Length,mac.Index+mac.Length);
        int right=Math.Max(ip.Index,mac.Index);
        foreach(string fragment in new[]{line[..start],line[left..right],line[end..]})
        {
            foreach(string field in fragment.Split(['\t',',',';','|'],StringSplitOptions.RemoveEmptyEntries))
            {
                var name=CleanName(field);
                if(name!="" && Regex.IsMatch(name,@"^[\p{L}\p{N}][\p{L}\p{N} ._’'-]*$") &&
                    !Regex.IsMatch(name,@"^\d+\s+(days?|hours?|minutes?|min|hrs?)\b",RegexOptions.IgnoreCase)) return name;
            }
        }
        return "";
    }
}

sealed class RouterColumns
{
    string[]? columns;
    string separator="";

    string[] Fields(string line)
    {
        using var reader=new Microsoft.VisualBasic.FileIO.TextFieldParser(new StringReader(line));
        reader.SetDelimiters(separator);
        try{return reader.ReadFields()??[];}
        catch(Microsoft.VisualBasic.FileIO.MalformedLineException){return [];}
    }

    internal void TryHeader(string line)
    {
        if(columns!=null || !line.Contains("mac",StringComparison.OrdinalIgnoreCase)) return;
        separator=line.Contains('\t')?"\t":line.Contains(';')?";":",";
        var headers=Fields(line).Select(v=>v.ToLowerInvariant().Replace(" ","").Replace("_","").Trim('\uFEFF')).ToArray();
        if(headers.Any(h=>h is "mac" or "macaddress") && headers.Any(h=>h is "ip" or "ipaddress" or "ipv4"))
            columns=headers;
    }

    internal bool Enrich(Client client,string line,Match ip,Match mac)
    {
        var before=(client.ImportedName,client.ReportedType,client.Model,client.Manufacturer);
        string name;
        if(columns==null) name=Client.NameFromRow(line,ip,mac);
        else
        {
            string[] fields=Fields(line);
            if(fields.Length!=columns.Length) return false;
            string Value(params string[] keys)
            {
                int i=Array.FindIndex(columns,k=>keys.Contains(k));
                return i<0?"":Client.CleanName(fields[i]);
            }
            name=Value("name","hostname","devicename","clientname","device");
            string type=Value("devicetype","category","clienttype","type");
            if(type!="" && !type.Contains("802.") && !type.Contains("wire",StringComparison.OrdinalIgnoreCase)) client.ReportedType=type;
            string model=Value("model","devicemodel");
            if(model!="") client.Model=model;
            string maker=Value("manufacturer","vendor","brand");
            if(maker!="") client.Manufacturer=maker;
        }
        if(name!="") client.ImportedName=name;
        return before!=(client.ImportedName,client.ReportedType,client.Model,client.Manufacturer);
    }
}
