using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NetworkLedger;

sealed partial class Client
{
    internal static readonly string[] TypeChoices=["Automatic","Desktop","Laptop","Mobile","Tablet","TV","Printer",
        "Camera","Speaker","Game Console","Streaming","Smart Plug","Smart Home","Watch","Server","Router","Access Point","Other"];
    public string CustomType {get;set;}="";
    public string ImportedName {get;set;}="";
    public string ResolvedName {get;set;}="";
    // Hints joined by IP alone are transient and never become saved device identities.
    [JsonIgnore] public string WindowsHint {get;set;}="";
    [JsonIgnore] public string HintSource {get;set;}="";
    [JsonIgnore] public string TransientType {get;set;}="";
    [JsonIgnore] public string TransientModel {get;set;}="";
    [JsonIgnore] public string TransientManufacturer {get;set;}="";
    [JsonIgnore] public bool IsPrivateMac=>Mac.Length==17 && (Convert.ToByte(Mac[..2],16)&2)!=0;
    [JsonIgnore] public string Detected=>RouterName!=""?RouterName:ImportedName!=""?ImportedName:
        ResolvedName!=""?ResolvedName:WindowsHint!=""?WindowsHint:"Unknown";
    [JsonIgnore] public string NameSource=>RouterName!=""?"router link":ImportedName!=""?"router list":
        ResolvedName!=""?"name lookup":WindowsHint!=""?HintSource:"";
    [JsonIgnore] public string EffectiveModel=>Model!=""?Model:TransientModel;
    [JsonIgnore] public string EffectiveManufacturer=>Manufacturer!=""?Manufacturer:TransientManufacturer;
    [JsonIgnore] public string Brand=>EffectiveManufacturer!=""?CleanVendor(EffectiveManufacturer):CleanVendor(Vendor);
    [JsonIgnore] public string ModelDisplay
    {
        get
        {
            string model=EffectiveModel;
            string brand=Brand;
            if(model!="" && brand!="" && !model.Contains(brand,StringComparison.OrdinalIgnoreCase))
                return $"{brand} {model}";
            if(model!="") return model;
            if(brand!="") return brand;
            return IsPrivateMac?"Private Wi-Fi address":"Unidentified";
        }
    }
    [JsonIgnore] public string Display=>Label!=""?Label:NameSource!=""?Detected:EffectiveModel!=""?ModelDisplay:Identifier;
    [JsonIgnore] public string ModelLine=>ModelDisplay;
    [JsonIgnore] public string Subtitle=>string.Equals(Display,ModelDisplay,StringComparison.OrdinalIgnoreCase)?Ip:$"{ModelDisplay}  ·  {Ip}";
    [JsonIgnore] public string TypeLabel
    {
        get
        {
            if(CustomType!="") return NormalizeType(CustomType);
            if(ReportedType!="") return NormalizeType(ReportedType);
            if(TransientType!="") return NormalizeType(TransientType);
            string text=$"{Label} {EffectiveModel} {Detected.Split('.')[0]}";
            string guess=InferType(text,Brand);
            if(guess=="" && HintSource=="Windows printer port" && Detected==WindowsHint) guess="Printer";
            return guess==""?"Device":guess;
        }
    }
    [JsonIgnore] public string TypeGroup=>TypeLabel;
    [JsonIgnore] public string NameTip=>Label!=""?Label+" · saved name":
        NameSource!=""?Detected+" · "+NameSource:
        EffectiveModel!=""?ModelDisplay+" · detected model":
        IsPrivateMac?"This device uses a randomized Wi-Fi address for privacy (common on phones and laptops). Select to name it.":
        "Select to rename or inspect this device.";
    [JsonIgnore] public string Identifier
    {
        get
        {
            string tag=Mac.Length==17?Mac[^8..].Replace(":",""):"";
            string brand=Brand;
            string prefix=brand!=""?brand:IsPrivateMac?"Private Wi-Fi":"Device";
            return prefix+" · "+tag;
        }
    }
    [JsonIgnore] public string DeviceType
    {
        get
        {
            if(CustomType!="") return NormalizeType(CustomType)+" (yours)";
            if(ReportedType!="") return NormalizeType(ReportedType)+" (detected)";
            if(TransientType!="") return NormalizeType(TransientType);
            string guess=InferType($"{Label} {EffectiveModel} {Detected.Split('.')[0]}",Brand);
            if(guess=="" && HintSource=="Windows printer port" && Detected==WindowsHint) guess="Printer";
            return guess==""?"Device":guess;
        }
    }
    [JsonIgnore] public string Icon=>TypeLabel.ToLowerInvariant() switch
    {
        "mobile" or "phone" or "smartphone"=>"\uE8EA",
        "laptop"=>"\uE7F8",
        "desktop" or "computer"=>"\uE7F4",
        "tv"=>"\uE7F4",
        "printer"=>"\uE749",
        "tablet"=>"\uE70A",
        "camera"=>"\uE722",
        "speaker"=>"\uE767",
        "streaming" or "streaming device"=>"\uE8B2",
        "game console"=>"\uE7FC",
        "server" or "storage"=>"\uEDA2",
        "smart plug"=>"\uEA80",
        "smart home"=>"\uE80F",
        "router" or "access point"=>"\uE701",
        "watch"=>"\uE916",
        _=>"\uE772"
    };

    internal static string NormalizeType(string raw)
    {
        var t=(raw??"").Trim();
        return t.ToLowerInvariant() switch
        {
            "phone" or "smartphone" or "android device" or "mobile phone" or "mobile"=>"Mobile",
            "computer" or "pc" or "workstation" or "desktop"=>"Desktop",
            "laptop" or "notebook"=>"Laptop",
            "tablet"=>"Tablet",
            "tv" or "television" or "smart tv"=>"TV",
            "printer"=>"Printer",
            "camera" or "ip camera" or "webcam"=>"Camera",
            "speaker" or "audio"=>"Speaker",
            "game console" or "console"=>"Game Console",
            "streaming" or "streaming device" or "media player"=>"Streaming",
            "smart plug" or "plug"=>"Smart Plug",
            "smart home" or "iot"=>"Smart Home",
            "watch" or "smartwatch"=>"Watch",
            "storage" or "nas" or "server"=>"Server",
            "router" or "gateway"=>"Router",
            "access point" or "ap"=>"Access Point",
            _=>t
        };
    }

    internal static string CleanVendor(string? raw)
    {
        string value=(raw??"").Trim();
        if(value=="") return "";
        value=Regex.Replace(value,@"\s*\([^)]*\)","").Trim();
        value=Regex.Replace(value,@",?\s*\b(Inc\.?|Corp\.?|Corporation|Co\.?,?\s*Ltd\.?|Ltd\.?|Limited|LLC|GmbH|S\.A\.?|Pte\.?|Technologies|Technology|Electronics|Communications|Communication|International|Semiconductor|Systems|Holdings|Group|Manufacturing|Computer|Computers|Networking|Networks|Device|Devices|Products|America|USA|Beijing|Shenzhen|Shanghai|Taiwan|Japan|Korea)\b\.?","",RegexOptions.IgnoreCase);
        value=Regex.Replace(value,@"\s{2,}"," ").Trim(' ',',','.','-','/');
        if(value=="") value=(raw??"").Split(' ',StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.TrimEnd(',','.')??"";
        if(value.Equals("Hewlett Packard",StringComparison.OrdinalIgnoreCase) || value.Equals("Hewlett-Packard",StringComparison.OrdinalIgnoreCase)) return "HP";
        if(value.Equals("Hon Hai Precision Ind.",StringComparison.OrdinalIgnoreCase) || value.StartsWith("Hon Hai",StringComparison.OrdinalIgnoreCase)) return "Foxconn";
        if(value.StartsWith("ASUSTeK",StringComparison.OrdinalIgnoreCase)) return "ASUS";
        if(value.StartsWith("Intel Corporate",StringComparison.OrdinalIgnoreCase)) return "Intel";
        if(value.StartsWith("LG ",StringComparison.OrdinalIgnoreCase)) return "LG";
        if(value.StartsWith("TP-Link",StringComparison.OrdinalIgnoreCase) || value.StartsWith("TP-LINK",StringComparison.OrdinalIgnoreCase)) return "TP-Link";
        return value.Length>28?value[..27]+"…":value;
    }

    internal static string InferType(string text,string vendor="")
    {
        var lower=(text??"").ToLowerInvariant();
        if(lower.Contains("smart plug") || lower.Contains("smartplug") || lower.Contains("tapo p1") || lower.Contains("kasa plug")) return "Smart Plug";
        if(lower.Contains("rally bar") || lower.Contains("webcam") || lower.Contains("doorbell")) return "Camera";
        foreach(string word in lower.Split([' ','-','_','.','(',')','/'],StringSplitOptions.RemoveEmptyEntries))
        {
            if(word is "phone" or "smartphone" or "redmi" or "oneplus" or "pixel" or "galaxy" or "oppo" or "vivo" or "realme" or "xiaomi" or "poco" or "tecno" or "infinix" or "android" || word.StartsWith("iphone")) return "Mobile";
            if(word is "laptop" or "notebook" or "thinkpad" or "elitebook" or "probook" or "latitude" or "xps" or "zenbook" or "vivobook" or "inspiron" or "pavilion" or "spectre" or "ideapad" or "yogabook" or "chromebook" or "surface" || word.StartsWith("macbook")) return "Laptop";
            if(word is "desktop" or "optiplex" or "thinkcentre" or "imac" or "pc" or "workstation" or "macmini" or "macstudio" or "macpro" or "precision" or "prodesk" or "elitedesk") return "Desktop";
            if(word is "tv" or "smarttv" or "television" or "bravia" or "webostv" or "tizen" or "oled" or "qled" or "hisense" or "vizio") return "TV";
            if(word is "printer" or "laserjet" or "deskjet" or "officejet" or "envy" or "pixma" or "ecotank" or "mfc" or "dcp" or "colorlaserjet" or "imageclass") return "Printer";
            if(word is "tablet" or "ipad" or "tab") return "Tablet";
            if(word is "camera" or "ipcam" or "cctv" or "nvr" or "reolink" or "hikvision" or "dahua" or "arlo" or "wyze" or "ring") return "Camera";
            if(word is "speaker" or "homepod" or "sonos" or "soundbar" or "echo" or "bose" or "jbl" or "marshall") return "Speaker";
            if(word is "xbox" or "ps4" or "ps5" or "playstation" or "nintendo" or "switch" or "steamdeck") return "Game Console";
            if(word is "chromecast" or "firetv" or "appletv" or "roku" or "shield" or "mibx" or "mibox") return "Streaming";
            if(word is "thermostat" or "bulb" or "hue" or "shelly" or "tuya" or "wemo" or "nest" or "ecobee" or "lifx" or "nanoleaf" or "tapo" or "kasa") return "Smart Home";
            if(word is "nas" or "diskstation" or "synology" or "qnap" or "proxmox" or "truenas" or "unraid" or "raspberrypi" or "server" or "ubuntu" or "debian") return "Server";
            if(word is "router" or "gateway" or "unifi" or "mikrotik" or "openwrt" or "opnsense" or "pfsense" or "deco" or "orbi" or "eero") return "Router";
            if(word is "watch" or "applewatch") return "Watch";
        }
        if(string.IsNullOrWhiteSpace(vendor)) return "";
        var v=vendor.ToLowerInvariant();
        if(v.Contains("brother") || v.Contains("canon") || v.Contains("epson") || v.Contains("lexmark") || v.Contains("kyocera") || v.Contains("xerox") || v.Contains("ricoh") || v.Contains("zebra")) return "Printer";
        if(v.Contains("hikvision") || v.Contains("dahua") || v.Contains("reolink") || v.Contains("wyze") || v.Contains("ring") || v.Contains("arlo") || v.Contains("axis") || v.Contains("amcrest") || v.Contains("eufy") || v.Contains("logitech")) return "Camera";
        if(v.Contains("sonos") || v.Contains("bose") || v.Contains("denon") || v.Contains("yamaha") || v.Contains("harman") || v.Contains("bang")) return "Speaker";
        if(v.Contains("roku")) return "Streaming";
        if(v.Contains("nintendo") || v.Contains("valve")) return "Game Console";
        if(v.Contains("synology") || v.Contains("qnap") || v.Contains("asustor") || v.Contains("raspberry")) return "Server";
        if(v.Contains("tuya") || v.Contains("espressif") || v.Contains("shelly") || v.Contains("signify") || v.Contains("philips") || v.Contains("meross") || v.Contains("lifx") || v.Contains("nanoleaf") || v.Contains("ecobee") || v.Contains("belkin")) return "Smart Home";
        if(v.Contains("ubiquiti") || v.Contains("mikrotik") || v.Contains("cisco") || v.Contains("netgear") || v.Contains("linksys") || v.Contains("aruba") || v.Contains("draytek") || v.Contains("zyxel") || v.Contains("fortinet") || v.Contains("juniper") || v.Contains("tp-link") || v.Contains("d-link") || v.Contains("tenda") || v.Contains("mercusys") || v.Contains("tozed")) return "Router";
        if(v.Contains("dell") || v.Contains("lenovo") || v.Contains("hp") || v.Contains("acer") || v.Contains("msi") || v.Contains("gigabyte") || v.Contains("intel") || v.Contains("microsoft") || v.Contains("framework") || v.Contains("razer") || v.Contains("asus")) return "Desktop";
        if(v.Contains("apple") || v.Contains("samsung") || v.Contains("xiaomi") || v.Contains("oneplus") || v.Contains("oppo") || v.Contains("vivo") || v.Contains("google") || v.Contains("motorola") || v.Contains("realme") || v.Contains("honor") || v.Contains("nokia") || v.Contains("nothing") || v.Contains("tecno") || v.Contains("infinix") || v.Contains("huawei")) return "Mobile";
        if(v.Contains("lg") || v.Contains("vizio") || v.Contains("hisense") || v.Contains("tcl") || v.Contains("sony") || v.Contains("panasonic")) return "TV";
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
