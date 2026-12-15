using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NetworkLedger;

sealed class GridLengthAnimation : AnimationTimeline
{
    public static readonly DependencyProperty FromProperty=DependencyProperty.Register(nameof(From),typeof(GridLength),typeof(GridLengthAnimation));
    public static readonly DependencyProperty ToProperty=DependencyProperty.Register(nameof(To),typeof(GridLength),typeof(GridLengthAnimation));
    public static readonly DependencyProperty EasingFunctionProperty=DependencyProperty.Register(nameof(EasingFunction),typeof(IEasingFunction),typeof(GridLengthAnimation));
    public GridLength From {get=>(GridLength)GetValue(FromProperty);set=>SetValue(FromProperty,value);}
    public GridLength To {get=>(GridLength)GetValue(ToProperty);set=>SetValue(ToProperty,value);}
    public IEasingFunction? EasingFunction {get=>(IEasingFunction?)GetValue(EasingFunctionProperty);set=>SetValue(EasingFunctionProperty,value);}
    public override Type TargetPropertyType=>typeof(GridLength);
    protected override Freezable CreateInstanceCore()=>new GridLengthAnimation();
    public override object GetCurrentValue(object defaultOriginValue,object defaultDestinationValue,AnimationClock animationClock)
    {
        double progress=animationClock.CurrentProgress??0d;
        if(EasingFunction is {} ease) progress=ease.Ease(progress);
        double from=From.Value,to=To.Value;
        return new GridLength(Math.Max(0d,from+(to-from)*progress),GridUnitType.Pixel);
    }
}

sealed class ViewPreferences
{
    public bool SystemTheme {get;set;}=true;
    public bool Dark {get;set;}
    public string Accent {get;set;}=Appearance.LogoBlue;
    public string? Download {get;set;}
    public string? Upload {get;set;}
    public int Tint {get;set;}
    public int CheckDays {get;set;}=7;
    public DateTimeOffset? LastCheck {get;set;}
    public int Scope {get;set;}
    public bool Columns {get;set;}
    public List<string> Searches {get;set;}=new();
    public double[] Widths {get;set;}=[1,1,1,1,1,1];
    public double[] Heights {get;set;}=[1,2.4,3.2];
    public int Units {get;set;}
    public bool LogScale {get;set;}
    public bool RestoreWidgets {get;set;}
    public Dictionary<int,double[]> WidgetBounds {get;set;}=new();
    public bool MiniBarOpen {get;set;}
    public double[] MiniBarPos {get;set;}=[];
    public bool HealthEnabled {get;set;}
    public string HealthTarget {get;set;}="1.1.1.1";
    public int HistoryRetentionDays {get;set;}
    public int ThreatUpdateDays {get;set;}=7;
    public DateTimeOffset? LastThreatUpdate {get;set;}
    public int CountryUpdateDays {get;set;}=30;
    public DateTimeOffset? LastCountryUpdate {get;set;}
    public bool MinimizeToTray {get;set;}=true;
    public string[] Navigation {get;set;}=[];
    public Dictionary<string,int[]> ColumnOrder {get;set;}=new();
    public Dictionary<string,int[]> VisibleColumns {get;set;}=new();
    public bool SidebarCollapsed {get;set;}
    public bool AutoStartProvisioned {get;set;}
}

partial class Dashboard
{
    ViewPreferences view=new();
    string ViewFile=>Path.GetFullPath(Path.Combine(ledger.DirectoryPath,"..","view.json"));
    string? viewError;
    bool invalidView,settingTheme;
    Border[] tiles=[];
    static readonly string[] titles=["Total usage","Downloaded","Uploaded","Apps used","Live traffic","Top applications"];
    readonly Dictionary<int,(Window Window,Action<Traffic,List<Entry>> Update)> widgets=new();
    MiniSpeedBar? miniBar;
    bool Docked(int i)=>!widgets.ContainsKey(i);
    void InitializeView()
    {
        try
        {
            if(File.Exists(ViewFile))
            {
                var saved=JsonSerializer.Deserialize<ViewPreferences>(File.ReadAllText(ViewFile));
                if(saved is not {Scope:>=0 and <=2,Widths.Length:6,Heights.Length:3,Searches.Count:<=30} || saved.Searches.Any(string.IsNullOrWhiteSpace) ||
                    !Appearance.Valid(saved.Accent) || saved.Download!=null && !Appearance.Valid(saved.Download) ||
                    saved.Upload!=null && !Appearance.Valid(saved.Upload) || saved.Tint is <0 or >25 ||
                    saved.CheckDays is not (0 or 1 or 7 or 14 or 30) ||
                    saved.Units is <0 or >2 ||
                    saved.ThreatUpdateDays is not (0 or 1 or 7 or 30) ||
                    saved.CountryUpdateDays is not (0 or 7 or 30) ||
                    saved.HistoryRetentionDays is not (0 or 30 or 90 or 180 or 365) ||
                    saved.Widths.Concat(saved.Heights).Any(n=>!double.IsFinite(n)||n<=0||n>100000))
                    throw new InvalidDataException("Invalid dashboard settings.");
                saved.WidgetBounds??=new();
                saved.MiniBarPos??=[];
                if(!HealthRunner.ValidTarget(saved.HealthTarget)) saved.HealthTarget="1.1.1.1";
                view=saved;
            }
        }
        catch(Exception e){invalidView=true;viewError="Check view.json. "+e.Message;}
        Usage.Units=(UnitMode)view.Units;
        Graph.LogScale=view.LogScale;
        LogScaleCheck.IsChecked=view.LogScale;
        MinimizeToTrayCheck.IsChecked=view.MinimizeToTray;
        ApplySidebarState(view.SidebarCollapsed,save:false);
        InitializeColors();
        ApplyTheme();
        foreach(var name in new[]{"All traffic","Internet","Local"})
        {
            int index=Scopes.Children.Count;
            var button=new Button{Content=name,Padding=new Thickness(13,5,13,5),Margin=new Thickness(0,0,4,0)};
            button.Click+=(_,_)=>ScopeBox.SelectedIndex=index;
            Scopes.Children.Add(button);
        }
        UpdateScopeButtons();
        tiles=Cards.Children.OfType<Border>().ToArray();
        for(int i=0;i<tiles.Length;i++)
        {
            var tile=tiles[i];
            var content=(StackPanel)tile.Child;
            tile.Child=null;
            tile.Margin=new Thickness(0);
            tile.Padding=new Thickness(12,8,8,8);
            var grid=new Grid();
            tile.Child=grid;
            grid.Children.Add(new Viewbox{StretchDirection=StretchDirection.DownOnly,HorizontalAlignment=HorizontalAlignment.Left,
                VerticalAlignment=VerticalAlignment.Center,Child=content,Margin=new Thickness(0,0,20,0)});
            var button=new Button{Style=(Style)FindResource("Flat"),Padding=new Thickness(4),Tag=i,ToolTip="Detach "+titles[i],
                HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,
                Content=new TextBlock{Style=(Style)FindResource("Glyph"),Text="\uE8A7",FontSize=14}};
            button.Click+=DetachClick;
            grid.Children.Add(button);
            Cards.ColumnDefinitions.Add(new());
            Grid.SetColumn(tile,2*i);
            if(i==3) continue;
            Cards.ColumnDefinitions.Add(new());
            var bar=new GridSplitter{ResizeDirection=GridResizeDirection.Columns,Style=(Style)FindResource("ResizeBar")};
            bar.DragCompleted+=SaveLayout;
            Grid.SetColumn(bar,2*i+1);
            Cards.Children.Add(bar);
        }
    }
    void ScheduleSaveView()
    {
        if(invalidView) return;
        tintSave.Stop();
        tintSave.Start();
    }
    void SaveView()
    {
        tintSave.Stop();
        if(invalidView) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ViewFile)!);
            File.WriteAllText(ViewFile+".tmp",JsonSerializer.Serialize(view));
            File.Move(ViewFile+".tmp",ViewFile,true);
            viewError=null;
        }
        catch(Exception e){viewError="Could not save dashboard settings. "+e.Message;}
    }
    internal void RestoreFloatingTools()
    {
        if(view.RestoreWidgets && view.WidgetBounds.Count>0)
        {
            foreach(var (index,bounds) in view.WidgetBounds.ToArray())
            {
                if(index is >=0 and <=5 && bounds is {Length:4})
                    Detach(index,w=>ApplyBounds(w,bounds));
            }
        }
        if(view.MiniBarOpen) OpenMiniSpeedBar(false);
    }
    static void ApplyBounds(Window w,double[] b)
    {
        if(b.Any(v=>!double.IsFinite(v)) || b[2]<150 || b[3]<100) return;
        double minX=SystemParameters.VirtualScreenLeft;
        double minY=SystemParameters.VirtualScreenTop;
        double maxX=minX+Math.Max(200,SystemParameters.VirtualScreenWidth-100);
        double maxY=minY+Math.Max(150,SystemParameters.VirtualScreenHeight-60);
        w.WindowStartupLocation=WindowStartupLocation.Manual;
        w.Left=Math.Clamp(b[0],minX,maxX);
        w.Top=Math.Clamp(b[1],minY,maxY);
        w.Width=Math.Min(b[2],SystemParameters.VirtualScreenWidth);
        w.Height=Math.Min(b[3],SystemParameters.VirtualScreenHeight);
    }
    void OpenMiniSpeedBar(bool save=true)
    {
        if(miniBar!=null){miniBar.Activate();return;}
        miniBar=new MiniSpeedBar(
            ()=>Dispatcher.BeginInvoke(Reveal),
            pos=>{view.MiniBarPos=[pos.Left,pos.Top];ScheduleSaveView();},
            ()=>{view.MiniBarOpen=false;SaveView();});
        if(view.MiniBarPos is {Length:2} p && double.IsFinite(p[0]) && double.IsFinite(p[1]))
        {
            double minX=SystemParameters.VirtualScreenLeft;
            double minY=SystemParameters.VirtualScreenTop;
            double maxX=minX+Math.Max(200,SystemParameters.VirtualScreenWidth-100);
            double maxY=minY+Math.Max(150,SystemParameters.VirtualScreenHeight-50);
            miniBar.WindowStartupLocation=WindowStartupLocation.Manual;
            miniBar.Left=Math.Clamp(p[0],minX,maxX);
            miniBar.Top=Math.Clamp(p[1],minY,maxY);
        }
        miniBar.Closed+=(_,_)=>miniBar=null;
        miniBar.Show();
        if(save){view.MiniBarOpen=true;SaveView();}
    }
    void ToggleMiniSpeedBar()
    {
        if(miniBar!=null){view.MiniBarOpen=false;SaveView();miniBar.Close();}
        else OpenMiniSpeedBar();
    }
    internal static void StylePill(Button button,bool active)
    {
        button.SetResourceReference(BackgroundProperty,active?"NavSelected":"PanelFill");
        button.SetResourceReference(ForegroundProperty,active?"Accent":"Ink");
        button.SetResourceReference(BorderBrushProperty,active?"Accent":"CardEdge");
        button.FontWeight=active?FontWeights.SemiBold:FontWeights.Normal;
    }
    void UpdateScopeButtons()
    {
        for(int i=0;i<3;i++) StylePill((Button)Scopes.Children[i],i==view.Scope);
    }
    public static readonly DependencyProperty SidebarTextOpacityProperty=DependencyProperty.Register(
        nameof(SidebarTextOpacity),typeof(double),typeof(Dashboard),new PropertyMetadata(1d));
    public double SidebarTextOpacity
    {
        get=>(double)GetValue(SidebarTextOpacityProperty);
        set=>SetValue(SidebarTextOpacityProperty,value);
    }
    int sidebarAnimVersion;
    void ToggleSidebarClick(object sender,RoutedEventArgs e)=>ApplySidebarState(!view.SidebarCollapsed,save:true,animate:true);
    internal void ApplySidebarState(bool collapsed,bool save=true,bool animate=false)
    {
        const double CollapsedWidth=64,ExpandedWidth=204;
        view.SidebarCollapsed=collapsed;
        SidebarDock.Margin=new Thickness(10,0,10,0);
        SidebarDock.Tag=collapsed?"Collapsed":"Expanded";
        SidebarToggle.ToolTip=collapsed?"Expand menu (Ctrl+B)":"Collapse menu (Ctrl+B)";
        foreach(var nav in new[]{HomeNav,FlowNav,DevicesNav,ToolsNav,AppsNav,LimitsNav,HistoryNav,RulesNav,AlertNav,SettingsNav})
        {
            nav.HorizontalContentAlignment=collapsed?HorizontalAlignment.Center:HorizontalAlignment.Left;
            nav.ToolTip=collapsed?nav.Content:null;
        }
        void ApplyFooterLayout(bool isCollapsed)
        {
            BrandTitle.Visibility=Status.Visibility=EventCount.Visibility=ShowIf(!isCollapsed);
            if(isCollapsed)
            {
                DockPanel.SetDock(PauseButton,Dock.Bottom);
                PauseButton.HorizontalAlignment=HorizontalAlignment.Center;
                StatusDotPanel.HorizontalAlignment=HorizontalAlignment.Center;
                StatusDotPanel.Margin=new Thickness(0,0,0,6);
                Dot.Margin=new Thickness(0);
                StatusFooter.Padding=new Thickness(0,10,0,0);
                StatusFooter.Margin=new Thickness(2,8,2,0);
            }
            else
            {
                DockPanel.SetDock(PauseButton,Dock.Right);
                PauseButton.HorizontalAlignment=HorizontalAlignment.Right;
                StatusDotPanel.HorizontalAlignment=HorizontalAlignment.Left;
                StatusDotPanel.Margin=new Thickness(0);
                Dot.Margin=new Thickness(0,1,8,0);
                StatusFooter.Padding=new Thickness(7,13,0,0);
                StatusFooter.Margin=new Thickness(5,10,5,0);
            }
        }
        int version=++sidebarAnimVersion;
        bool shouldAnimate=animate && IsLoaded && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        double targetW=collapsed?CollapsedWidth:ExpandedWidth;
        double targetOpacity=collapsed?0d:1d;
        double targetAngle=collapsed?180d:0d;
        if(!shouldAnimate)
        {
            SidebarColumn.BeginAnimation(ColumnDefinition.WidthProperty,null);
            BeginAnimation(SidebarTextOpacityProperty,null);
            SidebarToggleRotate.BeginAnimation(RotateTransform.AngleProperty,null);
            SidebarColumn.Width=new GridLength(targetW);
            SidebarTextOpacity=targetOpacity;
            SidebarToggleRotate.Angle=targetAngle;
            ApplyFooterLayout(collapsed);
        }
        else
        {
            double fromW=SidebarColumn.ActualWidth>0?SidebarColumn.ActualWidth:SidebarColumn.Width.Value;
            double fromOpacity=SidebarTextOpacity;
            double fromAngle=SidebarToggleRotate.Angle;
            if(!collapsed) ApplyFooterLayout(false);
            SidebarColumn.Width=new GridLength(targetW);
            SidebarTextOpacity=targetOpacity;
            SidebarToggleRotate.Angle=targetAngle;
            var ease=new CubicEase{EasingMode=EasingMode.EaseOut};
            var widthAnim=new GridLengthAnimation
            {
                From=new GridLength(fromW),
                To=new GridLength(targetW),
                Duration=TimeSpan.FromMilliseconds(220),
                EasingFunction=ease,
                FillBehavior=FillBehavior.Stop
            };
            widthAnim.Completed+=(_,_)=>
            {
                if(sidebarAnimVersion!=version) return;
                if(collapsed) ApplyFooterLayout(true);
                if(ready) Fit();
            };
            SidebarColumn.BeginAnimation(ColumnDefinition.WidthProperty,widthAnim);
            var angleAnim=new DoubleAnimation(fromAngle,targetAngle,TimeSpan.FromMilliseconds(220))
            {
                EasingFunction=ease,
                FillBehavior=FillBehavior.Stop
            };
            SidebarToggleRotate.BeginAnimation(RotateTransform.AngleProperty,angleAnim);
            if(collapsed)
            {
                var fadeOut=new DoubleAnimation(fromOpacity,0d,TimeSpan.FromMilliseconds(110))
                {
                    EasingFunction=ease,
                    FillBehavior=FillBehavior.Stop
                };
                BeginAnimation(SidebarTextOpacityProperty,fadeOut);
            }
            else
            {
                var fadeIn=new DoubleAnimationUsingKeyFrames{FillBehavior=FillBehavior.Stop};
                fadeIn.KeyFrames.Add(new LinearDoubleKeyFrame(fromOpacity,KeyTime.FromTimeSpan(TimeSpan.Zero)));
                fadeIn.KeyFrames.Add(new LinearDoubleKeyFrame(fromOpacity,KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(50))));
                fadeIn.KeyFrames.Add(new EasingDoubleKeyFrame(1d,KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)),ease));
                BeginAnimation(SidebarTextOpacityProperty,fadeIn);
            }
        }
        UpdateBudget();
        if(StatusFooter!=null) StatusFooter.ToolTip=collapsed?$"{Status.Text} · {EventCount.Text}":null;
        if(save && ready) SaveView();
        if(!shouldAnimate && ready) Fit();
    }
    void SelectTheme(object sender,SelectionChangedEventArgs e)
    {
        if(settingTheme || !ready || ThemeChoice.SelectedIndex<0) return;
        view.Dark=ThemeChoice.SelectedIndex==1;
        view.SystemTheme=false;
        ApplyTheme();SaveView();
    }
    void FollowTheme(object sender,RoutedEventArgs e)
    {
        view.Dark=Appearance.Dark;
        view.SystemTheme=FollowSystem.IsChecked==true;
        ApplyTheme();SaveView();
    }
    void ApplyTheme()
    {
        settingTheme=true;
        bool dark=view.SystemTheme?Appearance.SystemDark:view.Dark;
#pragma warning disable WPF0001
        Application.Current.ThemeMode=view.SystemTheme?ThemeMode.System:dark?ThemeMode.Dark:ThemeMode.Light;
#pragma warning restore WPF0001
        Appearance.Apply(Application.Current,dark,view);
        UpdateColors();
        FollowSystem.IsChecked=view.SystemTheme;
        ThemeChoice.SelectedIndex=dark?1:0;
        settingTheme=false;
        if(!ready) return;
        UpdateBackdrop();Graph.InvalidateVisual();
        foreach(var item in widgets.Values) Appearance.Backdrop(item.Window,2);
        if(miniBar!=null) Appearance.Backdrop(miniBar,2);
        FlowGraph.InvalidateVisual();
        UpdateFirewallPills();
        UpdateFlowPills();
        ToolsPaneView.ApplyTheme();
        foreach(var row in rows) row.ThemeChanged();
    }
    void ShowPanels()
    {
        Cards.Visibility=ShowIf(History || Home && widgets.Keys.Count(i=>i<4)<4);
        ChartPanel.Visibility=ShowIf(History || Home && Docked(4));
        TablePanel.Visibility=ShowIf(UsagePage && (!Home || Docked(5)));
    }
    static GridLength Stars(double weight)=>new(weight,GridUnitType.Star);
    void ArrangeBoard()
    {
        ShowPanels();
        bool chart=ChartPanel.Visibility==Visibility.Visible,table=TablePanel.Visibility==Visibility.Visible;
        bool cards=Cards.Visibility==Visibility.Visible;
        bool side=Home && view.Columns && chart && table;
        LayoutButton.Visibility=DetachChart.Visibility=DetachTable.Visibility=ShowIf(Home);
        CardSplit.Visibility=ShowIf(Home && cards && (chart || table));
        StackSplit.Visibility=ShowIf(Home && !side && chart && table);
        SideSplit.Visibility=ShowIf(side);
        ChartLegend.Visibility=ShowIf(!side);
        ChartTitle.TextTrimming=TextTrimming.CharacterEllipsis;
        var columns=Board.ColumnDefinitions;
        columns[0].MinWidth=side?305:0;
        columns[0].Width=Stars(side?view.Widths[4]:1);
        columns[1].Width=new(side?12:0);
        columns[2].MinWidth=side?320:0;
        columns[2].Width=side?Stars(view.Widths[5]):new(0);
        Grid.SetColumn(TablePanel,side?2:0);
        Grid.SetRow(TablePanel,side || Home && !chart?2:4);
        var lines=Board.RowDefinitions;
        lines[0].MinHeight=cards?82:0;
        lines[0].Height=Home && cards?Stars(view.Heights[0]):GridLength.Auto;
        lines[2].MinHeight=Home && (chart||table)?155:0;
        lines[2].Height=Home && (chart||table)?Stars(chart?view.Heights[1]:view.Heights[2]):GridLength.Auto;
        lines[4].MinHeight=Home && table && chart && !side?136:0;
        lines[4].Height=Home && (side || !chart || !table)?new(0):Stars(view.Heights[2]);
        Cards.Margin=ChartPanel.Margin=new Thickness(0,0,0,History?12:0);
        var order=Enumerable.Range(0,4).OrderBy(i=>Home && !Docked(i)).ToArray();
        for(int slot=0;slot<4;slot++)
        {
            int i=order[slot];
            Grid.SetColumn(tiles[i],slot*2);
            bool visible=!Home || Docked(i);
            tiles[i].Visibility=ShowIf(visible);
            ((Grid)tiles[i].Child).Children[1].Visibility=ShowIf(Home);
            var col=Cards.ColumnDefinitions[2*slot];
            col.MinWidth=visible?134:0;
            col.Width=visible?Stars(Home?view.Widths[i]:1):new(0);
            if(slot==3) continue;
            var splitter=(GridSplitter)Cards.Children[slot+4];
            bool gap=visible && (!Home || Docked(order[slot+1]));
            Cards.ColumnDefinitions[2*slot+1].Width=new(gap?12:0);
            splitter.Visibility=ShowIf(Home && gap);
        }
        Fit();
    }
    void SaveLayout(object sender,DragCompletedEventArgs e)
    {
        if(!Home) return;
        for(int i=0;i<4;i++)
            if(Docked(i)) view.Widths[i]=Cards.ColumnDefinitions[Grid.GetColumn(tiles[i])].Width.Value;
        if(SideSplit.Visibility==Visibility.Visible)
        {
            view.Widths[4]=Board.ColumnDefinitions[0].Width.Value;
            view.Widths[5]=Board.ColumnDefinitions[2].Width.Value;
        }
        if(CardSplit.Visibility==Visibility.Visible) view.Heights[0]=Board.RowDefinitions[0].Height.Value;
        if(Docked(4)) view.Heights[1]=Board.RowDefinitions[2].Height.Value;
        if(Docked(5) && SideSplit.Visibility!=Visibility.Visible) view.Heights[2]=Board.RowDefinitions[Docked(4)?4:2].Height.Value;
        SaveView();
    }
    void LayoutClick(object sender,RoutedEventArgs e)
    {
        var menu=new ContextMenu{PlacementTarget=LayoutButton,Placement=PlacementMode.Bottom};
        void Option(string label,Action action,bool selected=false)
        {
            var item=new MenuItem{Header=label,IsChecked=selected};
            item.Click+=(_,_)=>{action();ArrangeBoard();SaveView();Refresh();};
            menu.Items.Add(item);
        }
        Option("Stack chart and apps",()=>view.Columns=false,!view.Columns);
        Option("Side by side",()=>view.Columns=true,view.Columns);
        Option("Mini speed bar",ToggleMiniSpeedBar,miniBar!=null);
        Option("Restore detached widgets on launch",()=>view.RestoreWidgets=!view.RestoreWidgets,view.RestoreWidgets);
        foreach(var (i,item) in widgets) Option("Dock "+titles[i],item.Window.Close);
        Option("Reset dashboard",()=>
        {
            foreach(var widget in widgets.Values.ToArray()) widget.Window.Close();
            var defaults=new ViewPreferences();
            view.Widths=defaults.Widths;view.Heights=defaults.Heights;view.Columns=false;
            view.WidgetBounds.Clear();
        });
        menu.IsOpen=true;
    }
    void DetachClick(object sender,RoutedEventArgs e)=>Detach(Convert.ToInt32(((Button)sender).Tag));
    internal Window Detach(int index,Action<Window>? prepare=null)
    {
        if(!Docked(index)) return widgets[index].Window;
        var win=new Window{Title=titles[index]+"  ·  Network Ledger",Width=index<4?280:540,Height=index<4?160:330,
            MinWidth=index<4?185:360,MinHeight=index<4?125:200,Icon=Icon,WindowStartupLocation=WindowStartupLocation.CenterScreen};
        var panel=new DockPanel{Margin=new Thickness(12)};
        win.Content=panel;
        var toolbar=new DockPanel{Margin=new Thickness(0,0,0,6)};
        DockPanel.SetDock(toolbar,Dock.Top);panel.Children.Add(toolbar);
        var pin=new CheckBox{Content="On top",VerticalAlignment=VerticalAlignment.Center};
        pin.Click+=(_,_)=>win.Topmost=pin.IsChecked==true;
        DockPanel.SetDock(pin,Dock.Right);toolbar.Children.Add(pin);
        var label=new TextBlock{VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};
        label.SetResourceReference(ForegroundProperty,"Muted");toolbar.Children.Add(label);
        Action<Traffic,List<Entry>> render;
        if(index<4)
        {
            var text=new TextBlock{FontWeight=FontWeights.SemiBold};
            panel.Children.Add(new Viewbox{Child=text});
            render=(t,list)=>text.Text=index==3?list.Count.ToString("N0"):Usage.Size(index==0?t.Total:index==1?t.Down:t.Up);
        }
        else if(index==4)
        {
            var graph=new TrafficChart{ClipToBounds=true};
            panel.Children.Add(graph);
            render=(_,_)=>{
                var speed=meter.Latest?.Rate(Scope)??default;
                label.Text+=$"   ↓ {Usage.Rate(speed.Down)}   ↑ {Usage.Rate(speed.Up)}";
                graph.LogScale=view.LogScale;
                int span=LiveSpanSeconds(liveIndex);
                graph.Live(meter.SamplesFor(span),Scope,span,lastTick,false,meter.OverlaySamples,meter.OverlayApp is { } ov?Usage.FileName(ov):null);
            };
        }
        else
        {
            var grid=new DataGrid{IsReadOnly=true,AutoGenerateColumns=false,CanUserAddRows=false,HeadersVisibility=DataGridHeadersVisibility.Column};
            foreach(string key in new[]{"Name","Total","Speed"})
                grid.Columns.Add(new DataGridTextColumn{Header=key=="Speed"?"Live rate":key,Binding=new System.Windows.Data.Binding(key),
                    Width=key=="Name"?new DataGridLength(1,DataGridLengthUnitType.Star):new DataGridLength(102)});
            panel.Children.Add(grid);
            render=(_,list)=>grid.ItemsSource=list.OrderByDescending(x=>x.Bytes.Total).Select(x=>new{x.Name,Total=Usage.Size(x.Bytes.Total),Speed=Usage.Rate(x.Rate.Total)}).ToList();
        }
        widgets[index]=(win,(t,list)=>{label.Text=(string)((Button)Scopes.Children[(int)Scope]).Content;render(t,list);});
        void SaveWidgetBounds()
        {
            if(closed || !view.RestoreWidgets || win.WindowState!=WindowState.Normal) return;
            view.WidgetBounds[index]=[win.Left,win.Top,win.Width,win.Height];
            ScheduleSaveView();
        }
        win.SourceInitialized+=(_,_)=>Appearance.Backdrop(win,2);
        win.LocationChanged+=(_,_)=>SaveWidgetBounds();
        win.SizeChanged+=(_,_)=>SaveWidgetBounds();
        win.Closed+=(_,_)=>{widgets.Remove(index);if(!closed){view.WidgetBounds.Remove(index);SaveView();ArrangeBoard();Refresh();}};
        prepare?.Invoke(win);
        win.Show();
        if(view.RestoreWidgets) SaveWidgetBounds();
        ArrangeBoard();Refresh();return win;
    }
    void UpdateWidgets()
    {
        if(widgets.Count==0 || closed || !ready) return;
        try
        {
            var range=Range();
            var list=ledger.Read(range.From,range.To).Select(x=>new Entry(x.Key,Traffic.From(x.Value,Scope),meter.Rate(x.Key,Scope),0))
                .Where(x=>x.Bytes.Total>0).ToList();
            var total=list.Aggregate(default(Traffic),(sum,x)=>sum+x.Bytes);
            foreach(var widget in widgets.Values) widget.Update(total,list);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){historyError=ex.Message;}
    }
}
