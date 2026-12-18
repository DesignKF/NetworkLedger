using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Data;

namespace NetworkLedger;

static class Appearance
{
    const string Personalize=@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    public static bool SystemDark=>SystemParameters.HighContrast ? SystemColors.WindowColor.R<128 :
        Registry.GetValue(Personalize,"AppsUseLightTheme",1) is 0;
    public static bool Dark { get; private set; }
    public static SolidColorBrush Brush(string key)=>(SolidColorBrush)Application.Current.FindResource(key);
    public const string LogoBlue="#2678E9";
    public static bool Valid(string? value)=>value is {Length:7} && value[0]=='#' && value.Skip(1).All(char.IsAsciiHexDigit);
    public static Color Parse(string value)=>(Color)ColorConverter.ConvertFromString(value);
    public static Color Mix(Color a,Color b,double ratio)=>Color.FromArgb(a.A,
        (byte)Math.Round(a.R+(b.R-a.R)*ratio),(byte)Math.Round(a.G+(b.G-a.G)*ratio),(byte)Math.Round(a.B+(b.B-a.B)*ratio));
    static double Luminance(Color color)
    {
        static double Channel(double n)=>n<=.04045?n/12.92:Math.Pow((n+.055)/1.055,2.4);
        return .2126*Channel(color.R/255d)+.7152*Channel(color.G/255d)+.0722*Channel(color.B/255d);
    }
    public static Color Contrast(Color color)=>Luminance(color)>.179?Colors.Black:Colors.White;
    public static Color Selection(Color color,bool dark)
    {
        var background=Mix(dark?Parse("#202124"):Colors.White,color,.09);
        double a=Luminance(background)+.05,b=Luminance(color)+.05;
        return Math.Max(a,b)/Math.Min(a,b)>=3?background:Mix(Contrast(color),color,.04);
    }
    static readonly (string Key,Color Light,Color Night)[] surfaces=[
        ("BaseFill",Parse("#EDF2FA"),Parse("#202124")),
        ("MainFill",Parse("#74F6F8FC"),Parse("#63282A2D")),
        ("PanelFill",Parse("#D9FFFFFF"),Parse("#CC323438")),
        ("TableHead",Parse("#F7F9FC"),Parse("#292B2F"))];
    static readonly Dictionary<string,SolidColorBrush> surfaceColors=new();
    public static void Tint(Application app,Color accent,int percent)
    {
        foreach(var (key,light,night) in surfaces)
        {
            var color=SystemParameters.HighContrast?SystemColors.WindowColor:Mix(Dark?night:light,accent,percent/100d);
            // Keep the resource identity stable during a drag. Only the four fills change.
            // Application resources normally freeze freezables. A binding keeps these
            // four brushes responsive without invalidating the whole resource dictionary.
            if(surfaceColors.TryGetValue(key,out var source))
                source.Color=color;
            else
            {
                surfaceColors[key]=source=new SolidColorBrush(color);
                var fill=new SolidColorBrush(color);
                BindingOperations.SetBinding(fill,SolidColorBrush.ColorProperty,
                    new Binding(nameof(SolidColorBrush.Color)){Source=source,Mode=BindingMode.OneWay});
                app.Resources[key]=fill;
            }
        }
    }
    public static void Apply(Application app,bool dark,ViewPreferences? view=null)
    {
        Dark=dark;
        Color accent=SystemParameters.HighContrast?SystemColors.HighlightColor:Parse(view?.Accent??LogoBlue);
        void Put(object key,Color color)
        {
            if(app.Resources.Contains(key) && app.Resources[key] is SolidColorBrush existing && existing.Color==color) return;
            var brush=new SolidColorBrush(color);
            brush.Freeze();
            app.Resources[key]=brush;
        }
        void Set(string key,string light,string night)
        {
            var c=Parse(dark?night:light);
            Put(key,c);
        }
        Tint(app,accent,view?.Tint??0);
        Set("CardEdge","#DFE4EC","#484B50");
        Set("Ink","#192535","#F3F5F9");
        Set("Muted","#556478","#C3CBD6");
        Put("Accent",accent);
        Put("OnAccent",Contrast(accent));
        Put("Blue",Mix(accent,dark?Colors.White:Colors.Black,dark?.33:.16));
        foreach(string suffix in new[]{"","Light1","Light2","Light3","Dark1","Dark2","Dark3"})
        {
            if(!Equals(app.Resources["SystemAccentColor"+suffix],accent)) app.Resources["SystemAccentColor"+suffix]=accent;
            Put("SystemAccentColor"+suffix+"Brush",accent);
        }
        Put("AccentFillColorDefaultBrush",accent);
        Put("TextOnAccentFillColorPrimaryBrush",Contrast(accent));
        Put(SystemColors.HighlightBrushKey,accent);
        Put(SystemColors.HighlightTextBrushKey,Contrast(accent));
        Set("Green","#008679","#57DACA");
        Set("OnlineFill","#E3F6F1","#1B3A34");
        Put("NavSelected",Selection(accent,dark));
        Set("HoverFill","#100074CB","#19FFFFFF");
        Put("RowSelected",Selection(accent,dark));
        Set("RulesLine","#EFF1F5","#43464A");
        Set("AppTrack","#E6EDF7","#515B69");
        Set("BadInk","#A53224","#FFABA0");
        Set("BadFill","#FFECE9","#5C3635");
        Set("WarnFill","#FFF0D3","#554022");
        Set("WarnInk","#74420D","#FFDD99");
        Set("Download",view?.Download??"#1676E8",view?.Download??"#61B2FF");
        Set("Upload",view?.Upload??"#049E8B",view?.Upload??"#49CEBC");
        if(SystemParameters.HighContrast)
        {
            foreach(string key in new[]{"Ink","Muted","CardEdge","RulesLine","Green","Blue","BadInk","WarnInk","Download","Upload"})
                Put(key,SystemColors.WindowTextColor);
            foreach(string key in new[]{"OnlineFill","NavSelected","RowSelected","HoverFill","AppTrack","BadFill","WarnFill"})
                Put(key,SystemColors.WindowColor);
            Put("OnAccent",SystemColors.HighlightTextColor);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Margins { public int Left,Right,Top,Bottom; }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint handle,int attribute,ref int value,int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(nint handle,ref Margins margins);

    public static bool Backdrop(Window window,int choice=0)
    {
        var hwnd=new WindowInteropHelper(window).Handle;
        if(hwnd==0) return false;
        int dark=Dark?1:0;
        DwmSetWindowAttribute(hwnd,20,ref dark,4);
        bool mica=choice!=2 && OperatingSystem.IsWindowsVersionAtLeast(10,0,22621) && !SystemParameters.HighContrast
            && Registry.GetValue(Personalize,"EnableTransparency",1) is not 0;
        int type=mica?(choice==1?4:2):1; // DWMWA_SYSTEMBACKDROP_TYPE
        mica=DwmSetWindowAttribute(hwnd,38,ref type,4)==0 && mica;
        var margins=new Margins{Left=mica?-1:0};
        mica=DwmExtendFrameIntoClientArea(hwnd,ref margins)==0 && mica;
        var fill=mica?Brushes.Transparent:Brush("BaseFill");
        HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor=fill.Color;
        window.Background=fill;
        return mica;
    }
}
