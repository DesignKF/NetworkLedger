using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace NetworkLedger;

static class Appearance
{
    const string Personalize=@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    public static bool SystemDark=>SystemParameters.HighContrast ? SystemColors.WindowColor.R<128 :
        Registry.GetValue(Personalize,"AppsUseLightTheme",1) is 0;
    public static bool Dark { get; private set; }
    public static SolidColorBrush Brush(string key)=>(SolidColorBrush)Application.Current.FindResource(key);
    public static void Apply(Application app,bool dark)
    {
        Dark=dark;
        void Set(string key,string light,string night)
        {
            var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark?night:light));
            brush.Freeze();
            app.Resources[key]=brush;
        }
        Set("BaseFill","#EDF2FA","#202124");
        Set("MainFill","#74F6F8FC","#63282A2D");
        Set("PanelFill","#D9FFFFFF","#CC323438");
        Set("CardEdge","#DFE4EC","#484B50");
        Set("Ink","#192535","#F3F5F9");
        Set("Muted","#556478","#C3CBD6");
        Set("Blue","#0967C6","#78C4FF");
        Set("Green","#008679","#57DACA");
        Set("NavSelected","#D9E7F8","#294B64");
        Set("HoverFill","#100074CB","#19FFFFFF");
        Set("RowSelected","#EBF4FF","#284458");
        Set("TableHead","#F7F9FC","#292B2F");
        Set("RulesLine","#EFF1F5","#43464A");
        Set("AppTrack","#E6EDF7","#515B69");
        Set("BadInk","#A53224","#FFABA0");
        Set("BadFill","#FFECE9","#5C3635");
        Set("WarnFill","#FFF0D3","#554022");
        Set("WarnInk","#74420D","#FFDD99");
        Set("Download","#1676E8","#61B2FF");
        Set("Upload","#049E8B","#49CEBC");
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
