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
        CompactLegend.Visibility=ShowIf(compact);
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
        WidgetGrid.Width=layout.Max(p=>p.Right)+(arranging?420:0);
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

    void AddMoveControl(Grid slot,int id)
    {
        // Keep the expensive chart and virtualized table stationary until drop.
        var move=new Button{Content="↔  "+titles[id],Cursor=Cursors.SizeAll,
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        var resize=new Button{Content="↘",Cursor=Cursors.SizeNWSE,FontSize=18,
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom};
        Handle(move,false);
        Handle(resize,true);
        void Handle(Button handle,bool sizing)
        {
            slot.Children.Add(handle);
            handle.SetResourceReference(BackgroundProperty,"Accent");
            handle.SetResourceReference(ForegroundProperty,"OnAccent");
            string label=(sizing?"Resize ":"Move ")+titles[id];
            System.Windows.Automation.AutomationProperties.SetName(handle,label);
            handle.ToolTip=label+" · Drag or use arrows. Shift for larger steps. Enter to apply.";
            Point start=default;
            Placement? candidate=null;
            void Show(double dx,double dy)
            {
                if(draft==null)return;
                var p=draft[id].Change(id,dx,dy,sizing,SnapLayout.IsChecked==true);
                bool valid=p.Fits(id,draft);
                candidate=valid?p:null;
                Canvas.SetLeft(preview,p.X);Canvas.SetTop(preview,p.Y);
                preview.Width=p.Width;preview.Height=p.Height;
                preview.BorderBrush=Appearance.Brush(valid?"Accent":"BadInk");
                preview.Visibility=Visibility.Visible;
                LayoutStatus.Text=valid?$"{titles[id]}   {p.X}, {p.Y}   ·   {p.Width} × {p.Height}":"Occupied or outside canvas. Release to undo.";
            }
            void Complete(bool apply)
            {
                if(apply && candidate is {} area && draft!=null)
                {
                    draft[id]=area;
                    Position(slot,area);
                    UpdateExtent(draft);
                    handle.BringIntoView();
                }
                candidate=null;
                preview.Visibility=Visibility.Collapsed;
                LayoutStatus.Text="Drag or use arrows, then Enter. Esc cancels editing.";
            }
            handle.PreviewMouseLeftButtonDown+=(_,e)=>{
                handle.Focus();
                start=e.GetPosition(WidgetGrid);
                handle.CaptureMouse();
                e.Handled=true;
            };
            handle.MouseMove+=(_,e)=>{
                if(!handle.IsMouseCaptured)return;
                // Scroll on input only, without a timer or a chart layout pass per pointer move.
                var cursor=e.GetPosition(WidgetScroll);
                if(cursor.X<16) WidgetScroll.LineLeft();
                else if(cursor.X>WidgetScroll.ViewportWidth-16) WidgetScroll.LineRight();
                if(cursor.Y<16) WidgetScroll.LineUp();
                else if(cursor.Y>WidgetScroll.ViewportHeight-16) WidgetScroll.LineDown();
                var delta=e.GetPosition(WidgetGrid)-start;
                Show(delta.X,delta.Y);
            };
            handle.PreviewMouseLeftButtonUp+=(_,e)=>{
                Complete(true);
                handle.ReleaseMouseCapture();
                e.Handled=true;
            };
            handle.LostMouseCapture+=(_,_)=>Complete(false);
            double x=0,y=0;
            handle.LostKeyboardFocus+=(_,_)=>{x=y=0;Complete(false);};
            handle.PreviewKeyDown+=(_,e)=>{
                double step=Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)?40:SnapLayout.IsChecked==true?8:1;
                switch(e.Key)
                {
                    case Key.Left:x-=step;break;
                    case Key.Right:x+=step;break;
                    case Key.Up:y-=step;break;
                    case Key.Down:y+=step;break;
                    case Key.Enter:Complete(true);x=y=0;e.Handled=true;return;
                    default:return;
                }
                Show(x,y);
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
