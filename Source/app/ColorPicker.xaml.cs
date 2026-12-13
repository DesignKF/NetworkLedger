using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NetworkLedger;

partial class ColorPicker : Window
{
    bool setting;
    double saturation,value;
    public string Selected {get;private set;}="";
    public ColorPicker(string label,string initial)
    {
        InitializeComponent();
        Caption.Text=label;
        ContentRendered+=(_,_)=>{Hex.Focus();Hex.SelectAll();};
        Plane.SizeChanged+=(_,_)=>MoveMarker();
        Hex.Text=initial;
    }
    void EnterHex(object sender,TextChangedEventArgs e)
    {
        if(setting || Apply==null) return;
        string hex="#"+Hex.Text.TrimStart('#').ToUpperInvariant();
        Apply.IsEnabled=Appearance.Valid(hex);
        if(!Apply.IsEnabled) return;
        var c=Appearance.Parse(hex);
        var rgb=System.Drawing.Color.FromArgb(c.R,c.G,c.B);
        value=Math.Max(c.R,Math.Max(c.G,c.B))/255d;
        saturation=value==0?0:1-Math.Min(c.R,Math.Min(c.G,c.B))/(255d*value);
        setting=true;
        if(saturation>0) Hue.Value=rgb.GetHue();
        setting=false;
        Render(false);
    }
    void MoveMarker()
    {
        Canvas.SetLeft(Marker,Math.Clamp(saturation*Plane.ActualWidth-8,0,Math.Max(0,Plane.ActualWidth-16)));
        Canvas.SetTop(Marker,Math.Clamp((1-value)*Plane.ActualHeight-8,0,Math.Max(0,Plane.ActualHeight-16)));
    }
    void Pick(object sender,MouseEventArgs e)
    {
        if(e.LeftButton!=MouseButtonState.Pressed || !Plane.IsMouseCaptured && e.RoutedEvent!=MouseLeftButtonDownEvent) return;
        Plane.CaptureMouse();
        var p=e.GetPosition(Plane);
        saturation=Math.Clamp(p.X/Plane.ActualWidth,0,1);
        value=1-Math.Clamp(p.Y/Plane.ActualHeight,0,1);
        Render(true);
    }
    void EndPick(object sender,MouseButtonEventArgs e)=>Plane.ReleaseMouseCapture();
    void MoveHue(object sender,RoutedPropertyChangedEventArgs<double> e){if(!setting && Apply!=null) Render(true);}
    void Render(bool update)
    {
        double Channel(int n)=>Math.Clamp(Math.Min((n+Hue.Value/60)%6,4-(n+Hue.Value/60)%6),0,1);
        byte Component(int n,double s,double v)=>(byte)Math.Round(255*v*(1-s*Channel(n)));
        Color Hsv(double s,double v)=>Color.FromRgb(Component(5,s,v),Component(3,s,v),Component(1,s,v));
        var color=Hsv(saturation,value);
        Selected=color.ToString().Remove(1,2);
        Plane.Background=new SolidColorBrush(Hsv(1,1));
        Sample.Background=new SolidColorBrush(color);
        MoveMarker();
        if(update){setting=true;Hex.Text=Selected;setting=false;Apply.IsEnabled=true;}
    }
    void Accept(object sender,RoutedEventArgs e)=>DialogResult=true;
}

partial class Dashboard
{
    readonly List<(Border Swatch,TextBlock Label)> colorButtons=new();
    readonly string[] colorNames=["Accent","Download","Upload"];
    readonly string[] swatches=[Appearance.LogoBlue,"#0B9DAF","#16A471","#915CEE","#D85097","#E66735","#E5A72B"];
    void InitializeColors()
    {
        tintSave.Tick+=(_,_)=>SaveView();
        Tint.Value=view.Tint;
        for(int index=0;index<colorNames.Length;index++)
        {
            int i=index;
            var tile=new DockPanel();
            var swatch=new Border{Width=32,Height=32,CornerRadius=new CornerRadius(8),Margin=new Thickness(0,0,10,0)};
            var labels=new StackPanel();
            var hex=new TextBlock{FontFamily=new FontFamily("Consolas"),FontSize=12};
            hex.SetResourceReference(ForegroundProperty,"Muted");
            labels.Children.Add(new TextBlock{Text=colorNames[i],FontWeight=FontWeights.SemiBold});labels.Children.Add(hex);
            var edit=new TextBlock{Text="\uE70F",Style=(Style)FindResource("Glyph"),Margin=new Thickness(8,0,0,0),FontSize=14};
            DockPanel.SetDock(edit,Dock.Right);edit.SetResourceReference(ForegroundProperty,"Muted");
            tile.Children.Add(edit);tile.Children.Add(swatch);tile.Children.Add(labels);
            var button=new Button{Content=tile,Margin=new Thickness(5,0,5,0),Padding=new Thickness(12,8,12,8),
                HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                ToolTip="Edit "+colorNames[i].ToLowerInvariant()+" color"};
            button.Click+=(_,_)=>{
                var picker=new ColorPicker(colorNames[i]+" color",hex.Text){Owner=this};
                if(picker.ShowDialog()!=true) return;
                if(i==0)view.Accent=picker.Selected;
                else if(i==1)view.Download=picker.Selected;
                else view.Upload=picker.Selected;
                ApplyTheme();SaveView();
            };
            ColorFields.Children.Add(button);colorButtons.Add((swatch,hex));
        }
        foreach(string hex in swatches)
        {
            var dot=new Border{Width=23,Height=23,CornerRadius=new CornerRadius(12),Background=new SolidColorBrush(Appearance.Parse(hex))};
            var button=new Button{Content=dot,Style=(Style)FindResource("Flat"),Padding=new Thickness(5),ToolTip=hex,Cursor=Cursors.Hand};
            button.Click+=(_,_)=>{view.Accent=hex;ApplyTheme();SaveView();};
            Presets.Children.Add(button);
        }
    }
    void UpdateColors()
    {
        for(int i=0;i<colorButtons.Count;i++)
        {
            var brush=Appearance.Brush(colorNames[i]);
            colorButtons[i].Swatch.Background=brush;
            colorButtons[i].Label.Text=brush.Color.ToString().Remove(1,2);
        }
        foreach(Button b in Presets.Children)
        {
            var dot=(Border)b.Content;
            dot.Child=view.Accent==(string)b.ToolTip?new TextBlock{Text="\uE73E",Style=(Style)FindResource("Glyph"),
                HorizontalAlignment=HorizontalAlignment.Center,Foreground=Appearance.Brush("OnAccent"),FontSize=12}:null;
        }
    }
    void ResetColors(object sender,RoutedEventArgs e)
    {
        view.Accent=Appearance.LogoBlue;view.Download=null;view.Upload=null;view.Tint=0;Tint.Value=0;
        ApplyTheme();SaveView();
    }
    readonly System.Windows.Threading.DispatcherTimer tintSave=new(){Interval=TimeSpan.FromMilliseconds(250)};
    internal void FlushTint()
    {
        if(tintSave.IsEnabled) SaveView();
    }
    void TintChanged(object sender,RoutedPropertyChangedEventArgs<double> e)
    {
        if(!ready || view.Tint==(int)e.NewValue) return;
        view.Tint=(int)e.NewValue;
        Appearance.Tint(Application.Current,Appearance.Brush("Accent").Color,view.Tint);
        tintSave.Stop();tintSave.Start();
    }
}
