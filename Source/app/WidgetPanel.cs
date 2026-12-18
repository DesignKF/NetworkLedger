using System.Windows.Controls.Primitives;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NetworkLedger;


partial class Dashboard
{
    bool arranging,gridActive;
    double DashboardWidth=>Inspector.Visibility==Visibility.Visible?Board.ActualWidth:Workspace.ActualWidth;
    bool UsesGrid=>Home && (view.CustomLayout || arranging || DashboardWidth is >0 and <660);
    Border Module(int i)=>i<4?tiles[i]:i==4?ChartPanel:TablePanel;

    void FitChart()
    {
        double width=ChartPanel.ActualWidth;
        bool compact=Home && width<860;
        ChartLegend.Visibility=ShowIf(!compact);
        bool shortPlot=Home && ChartPanel.ActualHeight<218;
        CompactLegend.Visibility=ShowIf(compact && !shortPlot);
        ChartPanel.Padding=shortPlot?new Thickness(8,4,8,4):new Thickness(14,10,14,10);
        ChartTitle.FontSize=Home && width<355?15:18;
        bool split=Home && width<580;
        DockPanel.SetDock(ChartOptions,split?Dock.Bottom:Dock.Right);
        ChartOptions.Margin=split?new Thickness(0,6,0,0):new Thickness(0);
        OverlayBox.Width=split?Math.Clamp(width-174,96,160):146;
        ChartRange.Width=split?Math.Clamp(width-176,105,136):134;
    }

    void RestoreBoard()
    {
        preview.Visibility=Visibility.Collapsed;
        WidgetGrid.Children.Remove(preview);
        for(int i=0;i<7;i++)
        {
            var content=i==6?bars:Module(i);
            content.ClearValue(IsHitTestVisibleProperty);
            content.ClearValue(OpacityProperty);
            content.ClearValue(KeyboardNavigation.TabNavigationProperty);
        }
        WidgetScroll.Visibility=Visibility.Collapsed;
        Board.RowDefinitions[1].Height=Board.RowDefinitions[3].Height=GridLength.Auto;
        foreach(Grid slot in WidgetGrid.Children) slot.Children.Clear();
        WidgetGrid.Children.Clear();
        for(int i=0;i<4;i++) Cards.Children.Insert(i,tiles[i]);
        Board.Children.Add(ChartPanel);
        Board.Children.Add(TablePanel);
        gridActive=false;
    }

    Placement[]? draft;
    Placement[] initialDraft=[],normalLayout=[],displayLayout=[];
    bool fixedDraft,fillViewport;

    // 4.0.0 stored generated presets and user edits in the same field.
    bool FixedLayout(Placement[] layout)=>view.FixedWidgetPositions ||
        (!layout.SequenceEqual(Placement.Overview(layout[4].Width)) &&
         !layout.SequenceEqual(Placement.Migrate(layout[6].Width,view.WidgetOrder,view.WidgetSpans,view.WidgetHeights)));

    void ReflowWidgets()
    {
        if(normalLayout.Length==0)return;
        displayLayout=Placement.FitViewport(normalLayout,WidgetScroll.ViewportWidth,fillViewport);
        foreach(Grid slot in WidgetGrid.Children.OfType<Grid>())
            Position(slot,displayLayout[(int)slot.Tag]);
        UpdateExtent(displayLayout);
    }

    readonly Border bars=new();
    readonly StackPanel rankings=new();
    readonly (string? Key,long Total,UnitMode Units)[] shownBars=new (string?,long,UnitMode)[8];
    readonly Border preview=new(){BorderThickness=new Thickness(3),IsHitTestVisible=false,Visibility=Visibility.Collapsed};
    double CanvasWidth=>Math.Max(680,Board.ActualWidth-22);

    static void Position(Grid slot,Placement area)
    {
        Canvas.SetLeft(slot,area.X);
        Canvas.SetTop(slot,area.Y);
        slot.Width=area.Width;
        slot.Height=area.Height;
    }

    void UpdateExtent(Placement[] layout)
    {
        WidgetGrid.Width=layout.Max(p=>p.Right)+(arranging?96:0);
        WidgetGrid.Height=layout.Max(p=>p.Bottom)+(arranging?320:0);
    }

    void ArrangeWidgets()
    {
        CardSplit.Visibility=StackSplit.Visibility=SideSplit.Visibility=Visibility.Collapsed;
        foreach(var row in Board.RowDefinitions){row.MinHeight=0;row.Height=new GridLength(0);}
        Board.RowDefinitions[4].Height=Stars(1);
        foreach(var col in Board.ColumnDefinitions){col.MinWidth=0;col.Width=new GridLength(0);}
        Board.ColumnDefinitions[0].Width=Stars(1);
        var layout=draft??view.Placements;
        if(!arranging && !view.CustomLayout) layout=Placement.Overview(CanvasWidth);
        if(!Placement.Valid(layout))
            layout=Placement.Migrate(CanvasWidth,view.WidgetOrder,view.WidgetSpans,view.WidgetHeights);
        if(arranging) draft=layout;
        else
        {
            normalLayout=layout;
            fillViewport=!view.CustomLayout || !FixedLayout(layout);
            displayLayout=layout=Placement.FitViewport(layout,WidgetScroll.ViewportWidth,fillViewport);
        }
        if(bars.Child==null) BuildBars();
        for(int i=0;i<6;i++)
        {
            var module=Module(i);
            (i<4?Cards:Board).Children.Remove(module);
            module.Visibility=ShowIf(Docked(i));
            module.Margin=new Thickness(0);
            if(i<4) ((Grid)module.Child).Children[1].Visibility=Visibility.Visible;
        }
        foreach(int index in Enumerable.Range(0,7).Where(Docked).OrderBy(i=>layout[i].Y).ThenBy(i=>layout[i].X))
        {
            var slot=new Grid{Tag=index,ClipToBounds=true};
            var content=index==6?bars:Module(index);
            content.IsHitTestVisible=!arranging;
            KeyboardNavigation.SetTabNavigation(content,arranging?KeyboardNavigationMode.None:KeyboardNavigationMode.Continue);
            if(arranging) content.Opacity=.65;
            slot.Children.Add(content);
            Position(slot,layout[index]);
            if(arranging) AddMoveControl(slot,index);
            WidgetGrid.Children.Add(slot);
        }
        if(arranging) WidgetGrid.Children.Add(preview);
        UpdateExtent(layout);
        WidgetScroll.Visibility=Visibility.Visible;
        FitChart();
    }

    readonly Border previewTint=new(){Opacity=.16};
    readonly TextBlock previewLabel=new(){FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis};

    void PreviewDropArea(Placement result,bool valid,bool limited)
    {
        if(preview.Child==null)
        {
            var layer=new Grid();
            layer.Children.Add(previewTint);
            var badge=new Border{Child=previewLabel,CornerRadius=new CornerRadius(4),
                HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,
                Margin=new Thickness(6),Padding=new Thickness(8,4,8,4)};
            badge.SetResourceReference(Border.BackgroundProperty,"PanelFill");
            layer.Children.Add(badge);
            preview.Child=layer;
        }
        var stroke=Appearance.Brush(valid?"Accent":"BadInk");
        previewTint.Background=preview.BorderBrush=stroke;
        previewLabel.Foreground=Appearance.Brush(valid?"Ink":"BadInk");
        previewLabel.Text=!valid?"Blocked · will revert":limited?"Edge reached":"Place here";
        Canvas.SetLeft(preview,result.X);Canvas.SetTop(preview,result.Y);
        preview.Width=result.Width;preview.Height=result.Height;
        preview.Visibility=Visibility.Visible;
        // Extend only when needed. The viewport minimum also tracks inspector changes.
        if(result.Right>WidgetGrid.ActualWidth && result.Right<=8192) WidgetGrid.Width=result.Right+96;
        if(result.Bottom>WidgetGrid.ActualHeight && result.Bottom<=16384) WidgetGrid.Height=result.Bottom+96;
    }

    const string EditHint="Drag a handle or use arrows, then Enter. Esc cancels editing.";
    void AddMoveControl(Grid slot,int id)
    {
        // Thumb owns the native WPF mouse capture and cancellation lifecycle. Unlike
        // ButtonBase, it delivers drag updates even after leaving the pressed control.
        Handle(0,0,"↔  "+titles[id],Cursors.SizeAll);
        Handle(1,1,"↘",Cursors.SizeNWSE);
        Handle(-1,1,"↙",Cursors.SizeNESW);
        Handle(-1,-1,"↖",Cursors.SizeNWSE);
        Handle(1,-1,"↗",Cursors.SizeNESW);
        Handle(-1,0,"↔",Cursors.SizeWE);
        Handle(1,0,"↔",Cursors.SizeWE);
        Handle(0,-1,"↕",Cursors.SizeNS);
        Handle(0,1,"↕",Cursors.SizeNS);
        slot.SizeChanged+=(_,_)=>
        {
            bool small=slot.ActualHeight<100 || slot.ActualWidth<192;
            foreach(var grip in slot.Children.OfType<Thumb>())
            {
                bool center=grip.Cursor==Cursors.SizeAll;
                bool vertical=grip.Cursor==Cursors.SizeNS;
                bool horizontal=grip.Cursor==Cursors.SizeWE;
                if(center)grip.Tag=small?"✥":"↔  "+titles[id];
                grip.Width=small?(vertical?32:center?34:19):center?double.NaN:vertical?48:26;
                grip.Height=small?(horizontal || center?24:19):center?32:horizontal?40:26;
            }
        };

        void Handle(int horizontal,int vertical,string glyph,Cursor cursor)
        {
            bool move=horizontal==0 && vertical==0;
            string side=(vertical<0?"top ":vertical>0?"bottom ":"")+
                (horizontal<0?"left ":horizontal>0?"right ":"");
            string label=(move?"Move ":"Resize "+side)+titles[id];
            var handle=new Thumb
            {
                Style=(Style)FindResource("LayoutGrip"),Tag=glyph,Cursor=cursor,Focusable=true,
                HorizontalAlignment=horizontal<0?HorizontalAlignment.Left:horizontal>0?HorizontalAlignment.Right:HorizontalAlignment.Center,
                VerticalAlignment=vertical<0?VerticalAlignment.Top:vertical>0?VerticalAlignment.Bottom:VerticalAlignment.Center,
                Width=move?double.NaN:horizontal==0?48:26,Height=move?32:vertical==0?40:26,
                ToolTip=label+" · Drag or use arrows. Shift for larger steps. Enter to apply."
            };
            System.Windows.Automation.AutomationProperties.SetName(handle,label);
            slot.Children.Add(handle);
            Point start=default;
            Placement? candidate=null;
            double x=0,y=0;
            bool limited=false;

            void Show(double dx,double dy,bool pointer)
            {
                if(draft==null)return;
                var box=draft[id];
                var result=box.Adjust(id,dx,dy,horizontal,vertical,SnapLayout.IsChecked==true);
                limited=false;
                if(pointer && !move && !result.Fits(id,draft))
                {
                    // A slight vertical drift must not block a horizontal resize.
                    // Try the dominant axis first and limit only the obstructed edge.
                    result=box.Constrain(id,result,draft,Math.Abs(dx)>=Math.Abs(dy));
                    limited=true;
                }
                bool valid=result.Fits(id,draft);
                candidate=valid?result:null;
                PreviewDropArea(result,valid,limited);
                string dimensions=$"{result.X:0}, {result.Y:0}   ·   {result.Width:0} × {result.Height:0}";
                LayoutStatus.Text=!valid?"Occupied area. Release to undo.":
                    limited?"Edge limited by another card. "+dimensions:dimensions;
            }
            void Complete(bool apply)
            {
                bool blocked=apply && candidate==null && preview.IsVisible;
                if(apply && candidate is {} area && draft!=null)
                {
                    draft[id]=area;
                    Position(slot,area);
                    handle.BringIntoView();
                }
                if(draft!=null && preview.IsVisible)UpdateExtent(draft);
                x=y=0;
                candidate=null;
                preview.Visibility=Visibility.Collapsed;
                LayoutStatus.Text=blocked?"No room there. Move into an empty area.":
                    apply && limited?"Stopped at the nearest free edge.":EditHint;
                limited=false;
            }
            handle.DragStarted+=(_,_)=>
            {
                handle.Focus();
                start=Mouse.GetPosition(WidgetGrid);
                Show(0,0,true);
            };
            handle.DragDelta+=(_,_)=>
            {
                // Measure from the original press in canvas coordinates. DragDelta
                // is relative to the thumb and must not be accumulated.
                var delta=Mouse.GetPosition(WidgetGrid)-start;
                Show(delta.X,delta.Y,true);
                var cursorPosition=Mouse.GetPosition(WidgetScroll);
                if(cursorPosition.X<0) WidgetScroll.LineLeft();
                else if(cursorPosition.X>WidgetScroll.ViewportWidth) WidgetScroll.LineRight();
                if(cursorPosition.Y<0) WidgetScroll.LineUp();
                else if(cursorPosition.Y>WidgetScroll.ViewportHeight) WidgetScroll.LineDown();
            };
            // Commit the same rectangle shown by the last input event, even if the
            // ScrollViewer changed its offsets between the final move and mouse-up.
            handle.DragCompleted+=(_,e)=>Complete(!e.Canceled);
            handle.LostKeyboardFocus+=(_,_)=>{if(!handle.IsDragging)Complete(false);};
            handle.PreviewKeyDown+=(_,e)=>
            {
                if(handle.IsDragging)return;
                double step=Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)?40:SnapLayout.IsChecked==true?8:1;
                switch(e.Key)
                {
                    case Key.Left:x-=step;break;
                    case Key.Right:x+=step;break;
                    case Key.Up:y-=step;break;
                    case Key.Down:y+=step;break;
                    case Key.Enter:Complete(true);e.Handled=true;return;
                    default:return;
                }
                Show(x,y,false);
                preview.BringIntoView();
                e.Handled=true;
            };
        }
    }

    void BuildBars()
    {
        bars.Style=(Style)FindResource("Panel");
        bars.Padding=new Thickness(16,12,16,8);
        var panel=new DockPanel();
        var heading=new TextBlock{Text="Usage by application",Style=(Style)FindResource("Heading"),Margin=new Thickness(0,0,0,8)};
        DockPanel.SetDock(heading,Dock.Top);
        panel.Children.Add(heading);
        panel.Children.Add(new ScrollViewer{Content=rankings,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Padding=new Thickness(0,0,12,0)});
        bars.Child=panel;
        System.Windows.Automation.AutomationProperties.SetName(bars,heading.Text);
        bars.SizeChanged+=(_,_)=>
        {
            bool compact=bars.ActualWidth<380 || bars.ActualHeight<158;
            bars.Padding=compact?new Thickness(8,6,8,4):new Thickness(16,12,16,8);
            heading.FontSize=compact?15:18;
            foreach(DockPanel row in rankings.Children)
            {
                var name=(TextBlock)row.Children[0];
                var value=(TextBlock)row.Children[1];
                name.Width=compact?Math.Clamp(bars.ActualWidth*.35,80,132):150;
                value.Width=compact?76:94;
                name.FontSize=value.FontSize=compact?12:14;
                row.Height=compact?25:30;
            }
        };
        for(int i=0;i<8;i++)
        {
            var row=new DockPanel{Height=30};
            var name=new TextBlock{Width=150,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center};
            var value=new TextBlock{Width=94,TextAlignment=TextAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
            DockPanel.SetDock(value,Dock.Right);
            var bar=new Border{Height=10,CornerRadius=new CornerRadius(3),RenderTransform=new ScaleTransform()};
            bar.SetResourceReference(Border.BackgroundProperty,"Accent");
            row.Children.Add(name);row.Children.Add(value);row.Children.Add(bar);
            rankings.Children.Add(row);
        }
    }

    void UpdateBars(List<Entry> apps)
    {
        if(!gridActive || bars.Child==null)return;
        // Home already has a descending total ranking unless the user sorted another column.
        IReadOnlyList<Entry> top=sort==Ranking.Total && descending && focusApp==null && Search.Text.Length==0
            ?displayed:apps.OrderByDescending(a=>a.Bytes.Total).Take(8).ToArray();
        int count=Math.Min(8,Math.Min(apps.Count,top.Count));
        for(int i=0;i<8;i++)
        {
            var row=(DockPanel)rankings.Children[i];
            row.Visibility=ShowIf(i==0 || i<count);
            if(i>0 && i>=count)continue;
            var app=i<count?top[i]:null;
            var previous=shownBars[i];
            long bytes=app?.Bytes.Total??0;
            if(previous.Key!=app?.Key || previous.Total!=bytes || previous.Units!=Usage.Units || row.Tag==null)
            {
                ((TextBlock)row.Children[0]).Text=app?.Name??"No usage yet";
                row.ToolTip=app?.Name;
                ((TextBlock)row.Children[1]).Text=app==null?"":Usage.Size(bytes);
                shownBars[i]=(app?.Key,bytes,Usage.Units);
                row.Tag=true;
            }
            var scale=(ScaleTransform)row.Children[2].RenderTransform;
            double ratio=app==null?0:(double)app.Bytes.Total/top[0].Bytes.Total;
            if(scale.ScaleX!=ratio)scale.ScaleX=ratio;
        }
    }
}
