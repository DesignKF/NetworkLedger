using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NetworkLedger;

sealed record IdentityField(
    string Value,
    string Source,
    string Reason,
    bool IsUserOverride,
    string DetectedValue,
    bool IsLegacyMissingSource);

static class DevicesLayoutMigration
{
    public const int CurrentVersion = 2;

    // Pre-3.8.6 GridClients indices:
    // 0:Type, 1:Device / Model (obsolete), 2:Status, 3:Model, 4:IP, 5:Last seen, 6:MAC, 7:Network, 8:Trust
    // 3.8.6 GridClients indices:
    // 0:Device Name, 1:Type, 2:Model, 3:Status, 4:IP Address, 5:Last Seen, 6:MAC Address, 7:Last Seen Network, 8:Trust
    static readonly int[] LegacyToCurrent = [1, 0, 3, 2, 4, 5, 6, 7, 8];
    static readonly int[] LegacyDefaultOrder = [0, 1, 2, 3, 4, 5, 6, 7, 8];

    public static bool Migrate(Dictionary<string,int[]> columnOrder,Dictionary<string,int[]> visibleColumns,ref int layoutVersion)
    {
        if(layoutVersion>=CurrentVersion) return false;
        layoutVersion=CurrentVersion;

        if(columnOrder.TryGetValue("GridClients",out var oldOrder) && oldOrder!=null)
        {
            if(oldOrder.SequenceEqual(LegacyDefaultOrder))
            {
                columnOrder.Remove("GridClients");
            }
            else
            {
                var mapped=new List<int>(9);
                foreach(int oldIndex in oldOrder)
                {
                    if(oldIndex>=0 && oldIndex<LegacyToCurrent.Length)
                    {
                        int next=LegacyToCurrent[oldIndex];
                        if(!mapped.Contains(next)) mapped.Add(next);
                    }
                }
                for(int i=0;i<LegacyToCurrent.Length;i++)
                    if(!mapped.Contains(i)) mapped.Add(i);
                columnOrder["GridClients"]=mapped.ToArray();
            }
        }

        if(visibleColumns.TryGetValue("GridClients",out var oldVisible) && oldVisible!=null)
        {
            var mapped=new List<int>(9);
            bool hadDeviceModel=false;
            foreach(int oldIndex in oldVisible)
            {
                if(oldIndex==1) hadDeviceModel=true;
                if(oldIndex>=0 && oldIndex<LegacyToCurrent.Length)
                {
                    int next=LegacyToCurrent[oldIndex];
                    if(!mapped.Contains(next)) mapped.Add(next);
                }
            }
            if(hadDeviceModel)
            {
                if(!mapped.Contains(0)) mapped.Insert(0,0);
                if(!mapped.Contains(2)) mapped.Add(2);
            }
            if(mapped.Count==0) visibleColumns.Remove("GridClients");
            else visibleColumns["GridClients"]=mapped.Order().ToArray();
        }

        return true;
    }
}

sealed partial class Client
{
    internal const string SourceUser="Set by you";
    internal const string SourceDevice="Reported by the device";
    internal const string SourceLocalService="Inferred from a local service";
    internal const string SourceUnknown="Unknown";
    internal const string LegacyMissingReason="Older record — no source information recorded";
    internal const string UnnamedLabel="Unnamed device";

    internal static readonly string[] TypeChoices=["Desktop","Laptop","Mobile","Tablet","TV","Printer",
        "Camera","Speaker","Game Console","Streaming","Smart Plug","Smart Home","Watch","Server","Router","Access Point","Other"];

    public string CustomType {get;set;}="";
    public string CustomModel {get;set;}="";
    public string ImportedName {get;set;}="";
    public string ResolvedName {get;set;}="";
    public string DetectedFriendlyName {get;set;}="";
    public string DetectedNameSource {get;set;}="";
    public string DetectedNameReason {get;set;}="";
    public string HostnameSource {get;set;}="";
    public string HostnameReason {get;set;}="";
    public string DetectedTypeSource {get;set;}="";
    public string DetectedTypeReason {get;set;}="";
    public string DetectedModelSource {get;set;}="";
    public string DetectedModelReason {get;set;}="";
    public int IdentitySchema {get;set;}

    // Transient hints joined by IP alone are never saved unless confirmed uniquely for (Ip, Mac).
    [JsonIgnore] public string WindowsHint {get;set;}="";
    [JsonIgnore] public string HintSource {get;set;}="";
    [JsonIgnore] public string TransientFriendlyName {get;set;}="";
    [JsonIgnore] public string TransientFriendlyNameSource {get;set;}="";
    [JsonIgnore] public string TransientFriendlyNameReason {get;set;}="";
    [JsonIgnore] public string TransientType {get;set;}="";
    [JsonIgnore] public string TransientTypeSource {get;set;}="";
    [JsonIgnore] public string TransientTypeReason {get;set;}="";
    [JsonIgnore] public string TransientModel {get;set;}="";
    [JsonIgnore] public string TransientModelSource {get;set;}="";
    [JsonIgnore] public string TransientModelReason {get;set;}="";
    [JsonIgnore] public string TransientManufacturer {get;set;}="";

    [JsonIgnore] public bool IsPrivateMac=>Mac.Length==17 && (Convert.ToByte(Mac[..2],16)&2)!=0;
    [JsonIgnore] public string EffectiveManufacturer=>Manufacturer!=""?Manufacturer:TransientManufacturer;
    [JsonIgnore] public string Brand=>EffectiveManufacturer!=""?CleanVendor(EffectiveManufacturer):CleanVendor(Vendor);

    internal static int EvidenceRank(string source,string reason="")
    {
        if(source==SourceUser) return 400;
        if(source==SourceDevice)
        {
            if(reason.Contains("UPnP",StringComparison.OrdinalIgnoreCase)) return 320;
            if(reason.Contains("mDNS",StringComparison.OrdinalIgnoreCase)) return 310;
            if(reason.Contains("NetBIOS",StringComparison.OrdinalIgnoreCase)) return 300;
            return 305;
        }
        if(source==SourceLocalService)
        {
            if(reason.Contains("Router link",StringComparison.OrdinalIgnoreCase)) return 250;
            if(reason.Contains("Imported",StringComparison.OrdinalIgnoreCase)) return 245;
            if(reason.Contains("Windows printer",StringComparison.OrdinalIgnoreCase)) return 240;
            if(reason.Contains("mDNS service",StringComparison.OrdinalIgnoreCase) || reason.Contains("SSDP",StringComparison.OrdinalIgnoreCase)) return 230;
            if(reason.Contains("Windows DNS lookup",StringComparison.OrdinalIgnoreCase)) return 225;
            if(reason.Contains("Windows DNS cache",StringComparison.OrdinalIgnoreCase)) return 220;
            if(reason.Contains("Derived from",StringComparison.OrdinalIgnoreCase) || reason.Contains("Inferred from",StringComparison.OrdinalIgnoreCase)) return 215;
            if(reason.Contains("service port",StringComparison.OrdinalIgnoreCase) || reason.Contains("Service probe",StringComparison.OrdinalIgnoreCase)) return 200;
            return 210;
        }
        return 0;
    }

    internal static string NormalizeSourceLabel(string raw) => raw switch
    {
        SourceUser => SourceUser,
        SourceDevice => SourceDevice,
        SourceLocalService => SourceLocalService,
        _ => ""
    };

    static (string Value,string Source,string Reason,int Rank,bool MissingLegacy) PickBest(
        params (string Value,string Source,string Reason,bool MissingLegacy)[] candidates)
    {
        (string Value,string Source,string Reason,int Rank,bool MissingLegacy) best=("",SourceUnknown,"",0,false);
        foreach(var c in candidates)
        {
            if(string.IsNullOrWhiteSpace(c.Value)) continue;
            int rank=c.MissingLegacy?150:EvidenceRank(c.Source,c.Reason);
            if(rank>best.Rank)
                best=(c.Value,c.MissingLegacy?SourceUnknown:c.Source,c.Reason,rank,c.MissingLegacy);
        }
        return best;
    }

    [JsonIgnore] public IdentityField NameIdentity
    {
        get
        {
            // 1. Best detected friendly name (explicit device-reported beats local service)
            var friendlyPersisted=CleanName(DetectedFriendlyName);
            bool friendlyLegacy=friendlyPersisted!="" && NormalizeSourceLabel(DetectedNameSource)=="";
            var friendlyTransient=CleanName(TransientFriendlyName);
            var routerClean=CleanName(RouterName);
            bool routerLegacy=routerClean!="" && IdentitySchema==0 && NormalizeSourceLabel(DetectedNameSource)=="";
            var importedClean=CleanName(ImportedName);
            bool importedLegacy=importedClean!="" && IdentitySchema==0 && NormalizeSourceLabel(DetectedNameSource)=="";
            bool winPrinterFriendly=HintSource=="Windows printer port" && CleanName(WindowsHint)!="";

            var bestFriendly=PickBest(
                (friendlyPersisted,NormalizeSourceLabel(DetectedNameSource),DetectedNameReason!=""?DetectedNameReason:LegacyMissingReason,friendlyLegacy),
                (friendlyTransient,NormalizeSourceLabel(TransientFriendlyNameSource),TransientFriendlyNameReason,false),
                (routerClean,routerLegacy?"":SourceLocalService,routerLegacy?LegacyMissingReason:"Router link",routerLegacy),
                (importedClean,importedLegacy?"":SourceLocalService,importedLegacy?LegacyMissingReason:"Imported router list",importedLegacy),
                (winPrinterFriendly?CleanName(WindowsHint):"",SourceLocalService,"Windows printer port",false)
            );

            // 2. Best hostname (only used if no detected friendly name)
            var resolvedClean=CleanName(ResolvedName);
            bool resolvedLegacy=resolvedClean!="" && IdentitySchema==0 && NormalizeSourceLabel(HostnameSource)=="";
            string resolvedSrc=resolvedLegacy?"":(NormalizeSourceLabel(HostnameSource) is {Length:>0} hs?hs:SourceLocalService);
            string resolvedRsn=resolvedLegacy?LegacyMissingReason:(HostnameReason!=""?HostnameReason:"Windows DNS lookup");

            var winHost=!winPrinterFriendly?CleanName(WindowsHint):"";
            string winHostSrc=HintSource is "mDNS" or "NetBIOS"?SourceDevice:SourceLocalService;
            string winHostRsn=HintSource!=""?HintSource:"Windows DNS cache";

            var bestHost=PickBest(
                (resolvedClean,resolvedSrc,resolvedRsn,resolvedLegacy),
                (winHost,winHostSrc,winHostRsn,false)
            );

            string detectedVal,detectedSrc,detectedRsn;
            bool missingLegacy;
            if(bestFriendly.Value!="")
            {
                detectedVal=bestFriendly.Value;
                detectedSrc=bestFriendly.Source;
                detectedRsn=bestFriendly.Reason;
                missingLegacy=bestFriendly.MissingLegacy;
            }
            else if(bestHost.Value!="")
            {
                detectedVal=bestHost.Value;
                detectedSrc=bestHost.Source;
                detectedRsn=bestHost.Reason;
                missingLegacy=bestHost.MissingLegacy;
            }
            else
            {
                detectedVal=UnnamedLabel;
                detectedSrc=SourceUnknown;
                missingLegacy=IdentitySchema==0 && !Recent && (FirstConfirmed.HasValue || First!=default);
                detectedRsn=missingLegacy?LegacyMissingReason:"No friendly name or hostname detected";
            }

            string userLabel=Label.Trim();
            if(userLabel!="")
                return new(userLabel,SourceUser,"Saved friendly name",true,detectedVal,false);
            return new(detectedVal,detectedSrc,detectedRsn,false,detectedVal,missingLegacy);
        }
    }

    [JsonIgnore] public IdentityField ModelIdentity
    {
        get
        {
            string persistedClean=CleanModel(Model,Manufacturer);
            bool persistedLegacy=persistedClean!="" && NormalizeSourceLabel(DetectedModelSource)=="";
            string transientClean=CleanModel(TransientModel,TransientManufacturer!=""?TransientManufacturer:Manufacturer);
            string transientSrc=NormalizeSourceLabel(TransientModelSource) is {Length:>0} ts?ts:SourceDevice;

            var best=PickBest(
                (persistedClean,NormalizeSourceLabel(DetectedModelSource),DetectedModelReason!=""?DetectedModelReason:LegacyMissingReason,persistedLegacy),
                (transientClean,transientSrc,TransientModelReason!=""?TransientModelReason:"Local discovery",false)
            );

            string detectedVal,detectedSrc,detectedRsn;
            bool missingLegacy;
            if(best.Value!="")
            {
                detectedVal=FormatModelDisplay(best.Value,Brand);
                detectedSrc=best.Source;
                detectedRsn=best.Reason;
                missingLegacy=best.MissingLegacy;
            }
            else
            {
                detectedVal=SourceUnknown;
                detectedSrc=SourceUnknown;
                missingLegacy=IdentitySchema==0 && !Recent && (FirstConfirmed.HasValue || First!=default);
                detectedRsn=Brand!=""
                    ?$"Only manufacturer ({Brand}) known — exact model not reported"
                    :IsPrivateMac
                        ?"Private Wi-Fi address — exact model not reported"
                        :missingLegacy
                            ?LegacyMissingReason
                            :"No exact model reported by the device";
            }

            string custom=CustomModel.Trim();
            if(custom!="")
                return new(custom,SourceUser,"Manual model override",true,detectedVal,false);
            return new(detectedVal,detectedSrc,detectedRsn,false,detectedVal,missingLegacy);
        }
    }

    [JsonIgnore] public IdentityField TypeIdentity
    {
        get
        {
            string persistedType=NormalizeKnownType(ReportedType);
            bool persistedLegacy=persistedType!="" && NormalizeSourceLabel(DetectedTypeSource)=="";
            string transientType=NormalizeKnownType(TransientType);
            string transientSrc=NormalizeSourceLabel(TransientTypeSource) is {Length:>0} tts?tts:SourceLocalService;

            // Model-derived type (from detected model only, never CustomModel or vendor alone)
            string persistedRawModel=CleanModel(Model,Manufacturer);
            string transientRawModel=CleanModel(TransientModel,TransientManufacturer!=""?TransientManufacturer:Manufacturer);
            string detectedRawModel=persistedRawModel!=""?persistedRawModel:transientRawModel;
            bool modelIsLegacy=persistedRawModel!="" && NormalizeSourceLabel(DetectedModelSource)=="";
            string modelType=detectedRawModel!=""?InferTypeFromText(detectedRawModel):"";
            string modelTypeSrc=modelIsLegacy
                ?""
                :persistedRawModel!="" && NormalizeSourceLabel(DetectedModelSource)==SourceDevice
                    ?SourceDevice
                    :persistedRawModel=="" && transientRawModel!="" && NormalizeSourceLabel(TransientModelSource)==SourceDevice
                        ?SourceDevice
                        :SourceLocalService;
            string modelTypeRsn=modelIsLegacy?LegacyMissingReason:"Derived from detected model";

            // Name-derived type (from detected friendly name or hostname only, never Label or vendor alone)
            var nameId=NameIdentity;
            string nameForType=nameId.DetectedValue==UnnamedLabel?"":nameId.DetectedValue;
            string hostForType=CleanName(ResolvedName)!=""?CleanName(ResolvedName):CleanName(WindowsHint);
            string nameType=InferTypeFromText($"{nameForType} {hostForType}");
            bool nameIsLegacy=nameId.IsLegacyMissingSource && CleanName(WindowsHint)=="";

            bool printerPort=HintSource=="Windows printer port" && CleanName(WindowsHint)!="";

            var best=PickBest(
                (persistedType,NormalizeSourceLabel(DetectedTypeSource),DetectedTypeReason!=""?DetectedTypeReason:LegacyMissingReason,persistedLegacy),
                (transientType,transientSrc,TransientTypeReason!=""?TransientTypeReason:"Local service advertisement",false),
                (modelType,modelTypeSrc,modelTypeRsn,modelIsLegacy),
                (printerPort?"Printer":"",SourceLocalService,"Windows printer port",false),
                (nameType,nameIsLegacy?"":SourceLocalService,nameIsLegacy?LegacyMissingReason:"Inferred from detected name",nameIsLegacy)
            );

            string detectedVal,detectedSrc,detectedRsn;
            bool missingLegacy;
            if(best.Value!="")
            {
                detectedVal=best.Value;
                detectedSrc=best.Source;
                detectedRsn=best.Reason;
                missingLegacy=best.MissingLegacy;
            }
            else
            {
                detectedVal=SourceUnknown;
                detectedSrc=SourceUnknown;
                missingLegacy=IdentitySchema==0 && !Recent && (FirstConfirmed.HasValue || First!=default);
                detectedRsn=Brand!=""
                    ?$"Manufacturer ({Brand}) alone is not enough to determine type"
                    :missingLegacy
                        ?LegacyMissingReason
                        :"Not enough evidence to determine device type";
            }

            string custom=NormalizeKnownType(CustomType);
            if(custom!="")
                return new(custom,SourceUser,"Manual type override",true,detectedVal,false);
            return new(detectedVal,detectedSrc,detectedRsn,false,detectedVal,missingLegacy);
        }
    }

    [JsonIgnore] public string EffectiveModel
    {
        get
        {
            if(CustomModel.Trim()!="") return CustomModel.Trim();
            string m=CleanModel(Model,Manufacturer);
            if(m!="") return m;
            return CleanModel(TransientModel,TransientManufacturer!=""?TransientManufacturer:Manufacturer);
        }
    }

    [JsonIgnore] public string Display=>NameIdentity.Value;
    [JsonIgnore] public string Detected=>NameIdentity.DetectedValue;
    [JsonIgnore] public string NameSource=>NameIdentity.Source==SourceUnknown?"":NameIdentity.Reason;
    [JsonIgnore] public string ModelDisplay=>ModelIdentity.Value;
    [JsonIgnore] public string ModelLine=>ModelDisplay;
    [JsonIgnore] public string TypeLabel=>TypeIdentity.Value;
    [JsonIgnore] public string TypeGroup=>TypeLabel;
    [JsonIgnore] public string DeviceType=>TypeIdentity.IsUserOverride?$"{TypeIdentity.Value} ({SourceUser})":TypeIdentity.Value;
    [JsonIgnore] public string Subtitle=>Ip;

    [JsonIgnore] public string NameTip
    {
        get
        {
            var id=NameIdentity;
            return id.Reason!=""?$"{id.Value} · {id.Source} ({id.Reason})":$"{id.Value} · {id.Source}";
        }
    }

    [JsonIgnore] public string TypeTip
    {
        get
        {
            var id=TypeIdentity;
            return id.Reason!=""?$"{id.Value} · {id.Source} ({id.Reason})":$"{id.Value} · {id.Source}";
        }
    }

    [JsonIgnore] public string ModelTip
    {
        get
        {
            var id=ModelIdentity;
            return id.Reason!=""?$"{id.Value} · {id.Source} ({id.Reason})":$"{id.Value} · {id.Source}";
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

    internal bool ApplyDetectedEvidence(
        string friendlyName="",string friendlySource="",string friendlyReason="",
        string hostname="",string hostnameSource="",string hostnameReason="",
        string model="",string modelSource="",string modelReason="",
        string deviceType="",string typeSource="",string typeReason="",
        string manufacturer="",bool persist=true)
    {
        bool changed=false;
        if(persist && IdentitySchema<1) { IdentitySchema=1; changed=true; }

        string cleanMaker=CleanName(manufacturer);
        if(cleanMaker!="")
        {
            if(persist)
            {
                if(Manufacturer=="" || (friendlySource==SourceDevice && Manufacturer!=cleanMaker))
                { Manufacturer=cleanMaker; changed=true; }
            }
            else if(TransientManufacturer=="")
            { TransientManufacturer=cleanMaker; changed=true; }
        }

        string cleanFriendly=CleanName(friendlyName);
        if(cleanFriendly!="" && !string.Equals(cleanFriendly,UnnamedLabel,StringComparison.OrdinalIgnoreCase))
        {
            string src=NormalizeSourceLabel(friendlySource) is {Length:>0} s?s:SourceLocalService;
            int incomingRank=EvidenceRank(src,friendlyReason);
            if(persist)
            {
                int existingRank=CleanName(DetectedFriendlyName)==""?0:EvidenceRank(NormalizeSourceLabel(DetectedNameSource),DetectedNameReason);
                bool sameSource=DetectedNameSource==src && DetectedNameReason==friendlyReason;
                if(incomingRank>existingRank || existingRank==0 || (incomingRank==existingRank && sameSource))
                {
                    if(DetectedFriendlyName!=cleanFriendly || DetectedNameSource!=src || DetectedNameReason!=friendlyReason)
                    {
                        DetectedFriendlyName=cleanFriendly;
                        DetectedNameSource=src;
                        DetectedNameReason=friendlyReason;
                        changed=true;
                    }
                }
            }
            else
            {
                int existingRank=CleanName(TransientFriendlyName)==""?0:EvidenceRank(NormalizeSourceLabel(TransientFriendlyNameSource),TransientFriendlyNameReason);
                if(incomingRank>=existingRank && (TransientFriendlyName!=cleanFriendly || TransientFriendlyNameSource!=src || TransientFriendlyNameReason!=friendlyReason))
                {
                    TransientFriendlyName=cleanFriendly;
                    TransientFriendlyNameSource=src;
                    TransientFriendlyNameReason=friendlyReason;
                    changed=true;
                }
            }
        }

        string cleanHost=CleanName(hostname);
        if(cleanHost!="" && !string.Equals(cleanHost,UnnamedLabel,StringComparison.OrdinalIgnoreCase))
        {
            string src=NormalizeSourceLabel(hostnameSource) is {Length:>0} s?s:SourceLocalService;
            int incomingRank=EvidenceRank(src,hostnameReason);
            if(persist)
            {
                int existingRank=CleanName(ResolvedName)==""?0:EvidenceRank(NormalizeSourceLabel(HostnameSource),HostnameReason);
                bool sameSource=HostnameSource==src && HostnameReason==hostnameReason;
                if(incomingRank>existingRank || existingRank==0 || (incomingRank==existingRank && sameSource))
                {
                    if(ResolvedName!=cleanHost || HostnameSource!=src || HostnameReason!=hostnameReason)
                    {
                        ResolvedName=cleanHost;
                        HostnameSource=src;
                        HostnameReason=hostnameReason;
                        changed=true;
                    }
                }
            }
            else
            {
                int existingRank=CleanName(WindowsHint)==""?0:EvidenceRank(HintSource is "mDNS" or "NetBIOS"?SourceDevice:SourceLocalService,HintSource);
                if(incomingRank>=existingRank && (WindowsHint!=cleanHost || HintSource!=hostnameReason))
                {
                    WindowsHint=cleanHost;
                    HintSource=hostnameReason;
                    changed=true;
                }
            }
        }

        string cleanModel=CleanModel(model,cleanMaker!=""?cleanMaker:EffectiveManufacturer);
        if(cleanModel!="")
        {
            string src=NormalizeSourceLabel(modelSource) is {Length:>0} s?s:SourceLocalService;
            int incomingRank=EvidenceRank(src,modelReason);
            if(persist)
            {
                string existingModel=CleanModel(Model,Manufacturer);
                int existingRank=existingModel==""?0:EvidenceRank(NormalizeSourceLabel(DetectedModelSource),DetectedModelReason);
                bool sameSource=DetectedModelSource==src && DetectedModelReason==modelReason;
                bool betterSpecificity=incomingRank==existingRank && cleanModel.Length>existingModel.Length &&
                    cleanModel.Contains(existingModel,StringComparison.OrdinalIgnoreCase);
                if(incomingRank>existingRank || existingModel=="" || sameSource || betterSpecificity)
                {
                    if(Model!=cleanModel || DetectedModelSource!=src || DetectedModelReason!=modelReason)
                    {
                        Model=cleanModel;
                        DetectedModelSource=src;
                        DetectedModelReason=modelReason;
                        changed=true;
                    }
                }
            }
            else
            {
                string existingTransient=CleanModel(TransientModel,TransientManufacturer!=""?TransientManufacturer:Manufacturer);
                int existingRank=existingTransient==""?0:EvidenceRank(NormalizeSourceLabel(TransientModelSource),TransientModelReason);
                if(incomingRank>=existingRank && (TransientModel!=cleanModel || TransientModelSource!=src || TransientModelReason!=modelReason))
                {
                    TransientModel=cleanModel;
                    TransientModelSource=src;
                    TransientModelReason=modelReason;
                    changed=true;
                }
            }
        }

        string normType=NormalizeKnownType(deviceType);
        if(normType!="")
        {
            string src=NormalizeSourceLabel(typeSource) is {Length:>0} s?s:SourceLocalService;
            int incomingRank=EvidenceRank(src,typeReason);
            if(persist)
            {
                string existingType=NormalizeKnownType(ReportedType);
                int existingRank=existingType==""?0:EvidenceRank(NormalizeSourceLabel(DetectedTypeSource),DetectedTypeReason);
                bool sameSource=DetectedTypeSource==src && DetectedTypeReason==typeReason;
                if(incomingRank>existingRank || existingType=="" || (incomingRank==existingRank && sameSource))
                {
                    if(ReportedType!=normType || DetectedTypeSource!=src || DetectedTypeReason!=typeReason)
                    {
                        ReportedType=normType;
                        DetectedTypeSource=src;
                        DetectedTypeReason=typeReason;
                        changed=true;
                    }
                }
            }
            else
            {
                string existingTransient=NormalizeKnownType(TransientType);
                int existingRank=existingTransient==""?0:EvidenceRank(NormalizeSourceLabel(TransientTypeSource),TransientTypeReason);
                if(incomingRank>=existingRank && (TransientType!=normType || TransientTypeSource!=src || TransientTypeReason!=typeReason))
                {
                    TransientType=normType;
                    TransientTypeSource=src;
                    TransientTypeReason=typeReason;
                    changed=true;
                }
            }
        }

        if(changed && persist) Owner?.Changed();
        return changed;
    }

    internal void ClearTransientHints()
    {
        WindowsHint=HintSource=TransientFriendlyName=TransientFriendlyNameSource=TransientFriendlyNameReason="";
        TransientType=TransientTypeSource=TransientTypeReason="";
        TransientModel=TransientModelSource=TransientModelReason=TransientManufacturer="";
    }

    internal static string NormalizeKnownType(string? raw)
    {
        string normalized=NormalizeType(raw??"");
        if(normalized=="" || normalized.Equals("Unknown",StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("Device",StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("Automatic",StringComparison.OrdinalIgnoreCase))
            return "";
        return normalized;
    }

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
            "other"=>"Other",
            "unknown"=>"Unknown",
            _=>t
        };
    }

    static readonly HashSet<string> VendorOnlyNames=new(StringComparer.OrdinalIgnoreCase)
    {
        "apple","samsung","dell","hp","hewlett-packard","hewlett packard","lenovo","asus","asustek","acer",
        "msi","gigabyte","intel","microsoft","sony","lg","google","amazon","tp-link","tplink","cisco",
        "netgear","ubiquiti","mikrotik","linksys","d-link","dlink","xiaomi","huawei","oneplus","oppo",
        "vivo","motorola","nokia","canon","epson","brother","xerox","ricoh","kyocera","lexmark","sonos",
        "bose","roku","synology","qnap","espressif","tuya","realtek","qualcomm","broadcom","mediatek",
        "foxconn","hon hai","murata","azurewave","hikvision","dahua","reolink","ring","arlo","wyze",
        "eufy","logitech","philips","signify","belkin","shelly","raspberry pi","nintendo","valve",
        "panasonic","hisense","tcl","vizio","sharp","toshiba","fujitsu","ibm","oracle","vmware","qemu",
        "tenda","mercusys","aruba","draytek","zyxel","fortinet","juniper","nothing","realme","honor",
        "tecno","infinix","amcrest","denon","yamaha","harman","asustor","meross","lifx","nanoleaf",
        "ecobee","framework","razer","example"
    };

    static readonly HashSet<string> GenericModelWords=new(StringComparer.OrdinalIgnoreCase)
    {
        "unknown","unidentified","device","generic","n/a","none","null","linux","windows","android",
        "ios","macos","default","wireless","ethernet","private wi-fi address","private wi-fi",
        "phone","mobile","smartphone","laptop","notebook","desktop","computer","workstation","pc",
        "tablet","tv","television","smart tv","printer","camera","speaker","audio","router","gateway",
        "server","nas","streaming","smart home","smart plug","watch","game console","console","other",
        "access point","media renderer","media server","basic device","internet gateway device"
    };

    static readonly string[] SelfBrandedPrefixes=
    [
        "iPhone","iPad","MacBook","iMac","Mac mini","Mac Studio","Mac Pro","HomePod","Apple TV","Apple Watch",
        "Galaxy","Pixel","ThinkPad","ThinkCentre","OptiPlex","Latitude","Precision","XPS","Surface","Chromebook",
        "LaserJet","DeskJet","OfficeJet","EcoTank","PIXMA","PlayStation","PS4","PS5","Xbox","Nintendo","Steam Deck",
        "Chromecast","Roku","Fire TV","Echo","Nest","Sonos","BRAVIA","Kindle","DiskStation","UniFi","MikroTik"
    ];

    internal static string CleanModel(string? raw,string manufacturer="")
    {
        string value=(raw??"").Trim().Trim('"');
        if(value.Length is 0 or >80 || value.Any(char.IsControl)) return "";
        if(IPAddress.TryParse(value,out _) || LocalNetwork.Mac(value)!="") return "";
        if(GenericModelWords.Contains(value)) return "";
        if(value.Contains("UPnP/",StringComparison.OrdinalIgnoreCase) ||
            value.Contains("DLNADOC/",StringComparison.OrdinalIgnoreCase) ||
            value.Contains("HTTP/",StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Microsoft-Windows",StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Linux/",StringComparison.OrdinalIgnoreCase) ||
            value.Contains("FreeRTOS/",StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Darwin/",StringComparison.OrdinalIgnoreCase))
            return "";
        if(VendorOnlyNames.Contains(value)) return "";
        string cleanMaker=CleanVendor(manufacturer);
        if(cleanMaker!="" && value.Equals(cleanMaker,StringComparison.OrdinalIgnoreCase)) return "";
        if(manufacturer!="" && value.Equals(manufacturer.Trim(),StringComparison.OrdinalIgnoreCase)) return "";
        // Reject strings that only clean down to a vendor name (e.g. "Samsung Electronics Co., Ltd.")
        string reduced=CleanVendor(value);
        if(reduced!="" && VendorOnlyNames.Contains(reduced) &&
            !value.Any(char.IsDigit) && value.Split(' ',StringSplitOptions.RemoveEmptyEntries).Length<=4 &&
            (value.Contains("Inc",StringComparison.OrdinalIgnoreCase) || value.Contains("Corp",StringComparison.OrdinalIgnoreCase) ||
             value.Contains("Ltd",StringComparison.OrdinalIgnoreCase) || value.Contains("Electronics",StringComparison.OrdinalIgnoreCase) ||
             value.Contains("Technologies",StringComparison.OrdinalIgnoreCase) || value.Contains("Industries",StringComparison.OrdinalIgnoreCase)))
            return "";
        return value;
    }

    internal static string FormatModelDisplay(string exactModel,string brand)
    {
        if(string.IsNullOrWhiteSpace(exactModel)) return SourceUnknown;
        if(string.IsNullOrWhiteSpace(brand)) return exactModel;
        if(exactModel.Contains(brand,StringComparison.OrdinalIgnoreCase)) return exactModel;
        if(SelfBrandedPrefixes.Any(p=>exactModel.StartsWith(p,StringComparison.OrdinalIgnoreCase))) return exactModel;
        return $"{brand} {exactModel}";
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

    // Vendor-only evidence is intentionally NOT sufficient to guess device type.
    internal static string InferType(string text,string vendor="") => InferTypeFromText(text);

    internal static string InferTypeFromText(string text)
    {
        var lower=(text??"").ToLowerInvariant();
        if(string.IsNullOrWhiteSpace(lower)) return "";
        if(lower.Contains("smart plug") || lower.Contains("smartplug") || lower.Contains("tapo p1") || lower.Contains("kasa plug")) return "Smart Plug";
        if(lower.Contains("apple tv") || lower.Contains("fire tv") || lower.Contains("nvidia shield")) return "Streaming";
        if(lower.Contains("apple watch")) return "Watch";
        if(lower.Contains("mac mini") || lower.Contains("mac studio") || lower.Contains("mac pro")) return "Desktop";
        if(lower.Contains("access point") || lower.Contains("unifi ap") || lower.Contains("uap-")) return "Access Point";
        if(lower.Contains("rally bar") || lower.Contains("webcam") || lower.Contains("doorbell")) return "Camera";
        if(lower.Contains("galaxy tab")) return "Tablet";
        foreach(string word in lower.Split([' ','-','_','.','(',')','/'],StringSplitOptions.RemoveEmptyEntries))
        {
            if(word is "phone" or "smartphone" or "redmi" or "oneplus" or "pixel" or "galaxy" or "oppo" or "vivo" or "realme" or "poco" or "tecno" or "infinix" or "android" || word.StartsWith("iphone")) return "Mobile";
            if(word is "laptop" or "notebook" or "thinkpad" or "elitebook" or "probook" or "latitude" or "xps" or "zenbook" or "vivobook" or "inspiron" or "pavilion" or "spectre" or "ideapad" or "yogabook" or "chromebook" or "surface" || word.StartsWith("macbook")) return "Laptop";
            if(word is "desktop" or "optiplex" or "thinkcentre" or "imac" or "pc" or "workstation" or "macmini" or "macstudio" or "macpro" or "precision" or "prodesk" or "elitedesk") return "Desktop";
            if(word is "tv" or "smarttv" or "television" or "bravia" or "webostv" or "tizen" or "oled" or "qled") return "TV";
            if(word is "printer" or "laserjet" or "deskjet" or "officejet" or "envy" or "pixma" or "ecotank" or "mfc" or "dcp" or "colorlaserjet" or "imageclass") return "Printer";
            if(word is "tablet" or "ipad" or "tab") return "Tablet";
            if(word is "camera" or "ipcam" or "cctv" or "nvr" or "reolink" or "hikvision" or "dahua" or "arlo" or "wyze" or "ring") return "Camera";
            if(word is "speaker" or "homepod" or "sonos" or "soundbar" or "echo") return "Speaker";
            if(word is "xbox" or "ps4" or "ps5" or "playstation" or "nintendo" or "steamdeck") return "Game Console";
            if(word is "chromecast" or "firetv" or "appletv" or "roku" or "shield" or "mibx" or "mibox") return "Streaming";
            if(word is "thermostat" or "bulb" or "hue" or "shelly" or "tuya" or "wemo" or "nest" or "ecobee" or "lifx" or "nanoleaf" or "tapo" or "kasa") return "Smart Home";
            if(word is "nas" or "diskstation" or "synology" or "qnap" or "proxmox" or "truenas" or "unraid" or "raspberrypi" or "server" or "ubuntu" or "debian") return "Server";
            if(word is "router" or "gateway" or "openwrt" or "opnsense" or "pfsense" or "deco" or "orbi" or "eero") return "Router";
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
            "dynamic" or "static" or "online" or "offline" or "dhcp" or "ethernet" or "wi-fi" or "wifi" or
            "unnamed device" or "unidentified"?"":value;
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
        var before=(client.ImportedName,client.ReportedType,client.Model,client.Manufacturer,client.DetectedFriendlyName);
        string name;
        string type="",model="",maker="";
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
            string RawValue(params string[] keys)
            {
                int i=Array.FindIndex(columns,k=>keys.Contains(k));
                return i<0?"":fields[i].Trim();
            }
            name=Value("name","hostname","devicename","clientname","device");
            string rawType=Value("devicetype","category","clienttype","type");
            if(rawType!="" && !rawType.Contains("802.") && !rawType.Contains("wire",StringComparison.OrdinalIgnoreCase)) type=rawType;
            maker=Value("manufacturer","vendor","brand");
            model=Client.CleanModel(RawValue("model","devicemodel"),maker);
        }
        client.IdentitySchema=Math.Max(client.IdentitySchema,1);
        if(name!="")
        {
            client.ImportedName=name;
            client.ApplyDetectedEvidence(
                friendlyName:name,friendlySource:Client.SourceLocalService,friendlyReason:"Imported router list",
                persist:true);
        }
        if(maker!="" || model!="" || type!="")
        {
            client.ApplyDetectedEvidence(
                model:model,modelSource:Client.SourceLocalService,modelReason:"Imported router list",
                deviceType:type,typeSource:Client.SourceLocalService,typeReason:"Imported router list",
                manufacturer:maker,persist:true);
        }
        return before!=(client.ImportedName,client.ReportedType,client.Model,client.Manufacturer,client.DetectedFriendlyName);
    }
}
