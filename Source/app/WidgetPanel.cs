using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace NetworkLedger;

// Each row uses four units. Redistribute unused space when widgets wrap or detach.
sealed class WidgetPanel : Panel
{
    const double Gap=12;
    public int[] Spans=[1,1,1,1,2,2];
    public double[] Heights=[94,94,94,94,210,210];
    public int[] Order=[0,1,2,3,4,5];
    readonly List<(Grid Cell,Rect Area)> layout=new();

    // A ScrollViewer measures its content with infinite height. Include the viewport
    // minimum before measuring virtualized children so they realize the visible rows.
    protected override Size MeasureOverride(Size available)
    {
        layout.Clear();
        var cells=Children.Cast<Grid>().OrderBy(c=>Array.IndexOf(Order,(int)c.Tag)).ToArray();
        var rows=new List<(int First,int End,int Units,double Height)>();
        double width=0,height=0;
        int first=0,units=0;
        void Finish(int end)
        {
            if(first==end)return;
            rows.Add((first,end,units,height));
            first=end;units=0;width=height=0;
        }
        for(int i=0;i<cells.Length;i++)
        {
            int id=(int)cells[i].Tag;
            double minWidth=id<4?155:390;
            if(units+Spans[id]>4 || width+minWidth>available.Width)Finish(i);
            units+=Spans[id];
            width+=minWidth+Gap;
            height=Math.Max(height,Math.Max(id<4?94:210,Heights[id]));
        }
        Finish(cells.Length);
        double content=rows.Sum(r=>r.Height);
        double gaps=Gap*Math.Max(0,rows.Count-1);
        double viewport=double.IsFinite(available.Height)?Math.Max(available.Height,MinHeight):MinHeight;
        double scale=content>0?Math.Max(1,(viewport-gaps)/content):1;
        LastScale=scale;
        double y=0;
        foreach(var row in rows)
        {
            double x=0;
            double unit=(available.Width-Gap*(row.End-row.First-1))/row.Units;
            for(int i=row.First;i<row.End;i++)
            {
                var cell=cells[i];
                var area=new Rect(x,y,Math.Max(0,unit*Spans[(int)cell.Tag]),row.Height*scale);
                cell.Measure(area.Size);
                layout.Add((cell,area));
                x+=area.Width+Gap;
            }
            y+=row.Height*scale+Gap;
        }
        return new Size(available.Width,Math.Max(0,y-Gap));
    }
    public double LastScale {get;private set;}=1;
    protected override Size ArrangeOverride(Size final)
    {
        foreach(var (cell,area) in layout)cell.Arrange(area);
        return final;
    }
    public void ResizeRow(int id,double visualHeight)
    {
        double target=visualHeight/Math.Max(1,LastScale);
        // Magnetic snap to sibling row heights (within 10px) or 8px increments
        double? sibling=Heights.Where((_,i)=>i!=id).Select(h=>(double?)h)
            .FirstOrDefault(h=>Math.Abs(h!.Value-target)<=10);
        target=sibling??Math.Round(target/8.0)*8.0;
        var current=layout.First(pair=>(int)pair.Cell.Tag==id);
        foreach(var (cell,_) in layout.Where(pair=>Math.Abs(pair.Area.Y-current.Area.Y)<1))
        {
            int index=(int)cell.Tag;
            Heights[index]=Math.Clamp(target,index<4?94:210,1600);
        }
        InvalidateMeasure();
    }

}

partial class Dashboard
{
    bool arranging,gridActive;
    // On navigation the board still has the old inspector-constrained width until WPF lays it out.
    double DashboardWidth=>Inspector.Visibility==Visibility.Visible?Board.ActualWidth:Workspace.ActualWidth;
    bool UsesGrid=>Home && (view.CustomLayout || DashboardWidth is >0 and <660);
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
        ClearSnapPreview();
        WidgetScroll.Visibility=Visibility.Collapsed;
        Board.RowDefinitions[1].Height=Board.RowDefinitions[3].Height=GridLength.Auto;
        foreach(Grid slot in WidgetGrid.Children) slot.Children.Clear();
        WidgetGrid.Children.Clear();
        for(int i=0;i<4;i++) Cards.Children.Insert(i,tiles[i]);
        Board.Children.Add(ChartPanel);
        Board.Children.Add(TablePanel);
        gridActive=false;
    }

    void ArrangeWidgets()
    {
        ClearSnapPreview();
        CardSplit.Visibility=StackSplit.Visibility=SideSplit.Visibility=Visibility.Collapsed;
        foreach(var row in Board.RowDefinitions){row.MinHeight=0;row.Height=new GridLength(0);}
        Board.RowDefinitions[4].Height=Stars(1);
        foreach(var col in Board.ColumnDefinitions){col.MinWidth=0;col.Width=new GridLength(0);}
        Board.ColumnDefinitions[0].Width=Stars(1);
        WidgetGrid.Order=view.CustomLayout?view.WidgetOrder:[0,1,2,3,4,5];
        WidgetGrid.Heights=view.CustomLayout?view.WidgetHeights:[94,94,94,94,210,210];
        WidgetGrid.Spans=view.CustomLayout?view.WidgetSpans:[1,1,1,1,4,4];
        for(int i=0;i<6;i++)
        {
            var module=Module(i);
            (i<4?Cards:Board).Children.Remove(module);
            module.Visibility=ShowIf(Docked(i));
            module.Margin=new Thickness(0);
            if(i<4) ((Grid)module.Child).Children[1].Visibility=Visibility.Visible;
        }
        var order=view.CustomLayout?view.WidgetOrder:Enumerable.Range(0,6);
        foreach(int index in order.Where(Docked))
        {
            var slot=new Grid{Tag=index,ClipToBounds=true};
            slot.Children.Add(Module(index));
            if(arranging) AddMoveControl(slot,index);
            WidgetGrid.Children.Add(slot);
        }
        WidgetScroll.Visibility=Visibility.Visible;
        FitChart();
    }

    const string WidgetDrag="NetworkLedger.Widget";
    Grid? dragging;
    Canvas? snapLayer;
    Border? snapGhost;
    (int Target,bool After,bool Horizontal) pendingSnap=(-1,false,false);

    void ShowSnapPreview(Rect rect)
    {
        if(snapLayer==null)
        {
            snapGhost=new Border
            {
                CornerRadius=new CornerRadius(10),
                BorderThickness=new Thickness(2),
                Opacity=0.72
            };
            snapGhost.SetResourceReference(Border.BorderBrushProperty,"Accent");
            snapGhost.SetResourceReference(Border.BackgroundProperty,"NavSelected");
            snapLayer=new Canvas{IsHitTestVisible=false};
            Grid.SetRowSpan(snapLayer,5);
            Grid.SetColumnSpan(snapLayer,3);
            snapLayer.Children.Add(snapGhost);
        }
        if(snapLayer.Parent==null) Board.Children.Add(snapLayer);
        Canvas.SetLeft(snapGhost!,rect.X);
        Canvas.SetTop(snapGhost!,rect.Y);
        snapGhost!.Width=Math.Max(0,rect.Width);
        snapGhost!.Height=Math.Max(0,rect.Height);
    }

    void ClearSnapPreview()
    {
        if(snapLayer!=null) Board.Children.Remove(snapLayer);
        pendingSnap=(-1,false,false);
    }

    static ControlTemplate SubtleGripTemplate(bool vertical,bool corner=false)
    {
        var template=new ControlTemplate(typeof(Thumb));
        var root=new FrameworkElementFactory(typeof(Grid));
        root.SetValue(Panel.BackgroundProperty,Brushes.Transparent);
        var pill=new FrameworkElementFactory(typeof(Border));
        pill.Name="Grip";
        pill.SetValue(Border.CornerRadiusProperty,new CornerRadius(corner?3:2));
        pill.SetResourceReference(Border.BackgroundProperty,"Muted");
        pill.SetValue(UIElement.OpacityProperty,0.28);
        if(corner)
        {
            pill.SetValue(FrameworkElement.WidthProperty,7.0);
            pill.SetValue(FrameworkElement.HeightProperty,7.0);
            pill.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Right);
            pill.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Bottom);
            pill.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,3,3));
        }
        else if(vertical)
        {
            pill.SetValue(FrameworkElement.WidthProperty,3.0);
            pill.SetValue(FrameworkElement.HeightProperty,24.0);
            pill.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Right);
            pill.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
            pill.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,2,0));
        }
        else
        {
            pill.SetValue(FrameworkElement.WidthProperty,24.0);
            pill.SetValue(FrameworkElement.HeightProperty,3.0);
            pill.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
            pill.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Bottom);
            pill.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,0,2));
        }
        root.AppendChild(pill);
        template.VisualTree=root;
        var hover=new Trigger{Property=UIElement.IsMouseOverProperty,Value=true};
        hover.Setters.Add(new Setter(UIElement.OpacityProperty,0.9,"Grip"));
        hover.Setters.Add(new Setter(Border.BackgroundProperty,Appearance.Brush("Accent"),"Grip"));
        var drag=new Trigger{Property=Thumb.IsDraggingProperty,Value=true};
        drag.Setters.Add(new Setter(UIElement.OpacityProperty,1.0,"Grip"));
        drag.Setters.Add(new Setter(Border.BackgroundProperty,Appearance.Brush("Accent"),"Grip"));
        template.Triggers.Add(hover);
        template.Triggers.Add(drag);
        return template;
    }

    void AddMoveControl(Grid slot,int index)
    {
        var frame=new Border
        {
            CornerRadius=new CornerRadius(10),
            BorderBrush=Appearance.Brush("Accent"),
            BorderThickness=new Thickness(1.2),
            Opacity=0.45,
            IsHitTestVisible=false
        };
        slot.Children.Add(frame);

        var pill=new Border
        {
            CornerRadius=new CornerRadius(8),
            BorderThickness=new Thickness(1),
            Padding=new Thickness(8,3,6,3),
            Margin=new Thickness(0,8,10,0),
            HorizontalAlignment=HorizontalAlignment.Right,
            VerticalAlignment=VerticalAlignment.Top,
            Cursor=Cursors.SizeAll,
            Opacity=0.92,
            ToolTip="Drag to snap into a new position, or click ▾ for size & swap options"
        };
        pill.SetResourceReference(Border.BackgroundProperty,"PanelFill");
        pill.SetResourceReference(Border.BorderBrushProperty,"CardEdge");
        var pillRow=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        var gripIcon=new TextBlock{Text="⠿  "+titles[index],FontSize=12,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center};
        var menuBtn=new Button{Content="▾",Style=(Style)FindResource("Flat"),Padding=new Thickness(5,1,5,1),Margin=new Thickness(4,0,0,0),FontSize=12,ToolTip="Resize or swap module"};
        pillRow.Children.Add(gripIcon);
        pillRow.Children.Add(menuBtn);
        pill.Child=pillRow;
        slot.Children.Add(pill);

        var right=new Thumb{Width=10,HorizontalAlignment=HorizontalAlignment.Right,Cursor=Cursors.SizeWE,ToolTip="Drag to snap width",Template=SubtleGripTemplate(vertical:true)};
        var bottom=new Thumb{Height=10,VerticalAlignment=VerticalAlignment.Bottom,Cursor=Cursors.SizeNS,ToolTip="Drag to resize height",Template=SubtleGripTemplate(vertical:false)};
        var corner=new Thumb{Width=14,Height=14,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,Cursor=Cursors.SizeNWSE,ToolTip="Drag to resize width & height",Template=SubtleGripTemplate(vertical:false,corner:true)};
        slot.Children.Add(right);
        slot.Children.Add(bottom);
        slot.Children.Add(corner);

        Point start=default;
        double initialHeight=0;
        int initialSpan=0;
        int minSpan=index<4?1:2;

        void UpdateWidthSnap(double deltaX)
        {
            double colWidth=Math.Max(60,WidgetGrid.ActualWidth/4.0);
            int nextSpan=Math.Clamp(initialSpan+(int)Math.Round(deltaX/colWidth),minSpan,4);
            if(view.WidgetSpans[index]!=nextSpan)
            {
                view.WidgetSpans[index]=nextSpan;
                WidgetGrid.InvalidateMeasure();
            }
            var origin=slot.TranslatePoint(new Point(),Board);
            double previewW=Math.Min(Board.ActualWidth-origin.X,colWidth*nextSpan-6);
            ShowSnapPreview(new Rect(origin.X,origin.Y,Math.Max(80,previewW),slot.ActualHeight));
        }

        right.DragStarted+=(_,_)=>{start=Mouse.GetPosition(WidgetGrid);initialSpan=view.WidgetSpans[index];frame.Opacity=0.85;};
        right.DragDelta+=(_,_)=>UpdateWidthSnap(Mouse.GetPosition(WidgetGrid).X-start.X);
        right.DragCompleted+=(_,_)=>{frame.Opacity=0.45;ClearSnapPreview();SaveView();};

        bottom.DragStarted+=(_,_)=>{start=Mouse.GetPosition(WidgetGrid);initialHeight=slot.ActualHeight;frame.Opacity=0.85;};
        bottom.DragDelta+=(_,_)=>WidgetGrid.ResizeRow(index,initialHeight+Mouse.GetPosition(WidgetGrid).Y-start.Y);
        bottom.DragCompleted+=(_,_)=>{frame.Opacity=0.45;SaveView();};

        corner.DragStarted+=(_,_)=>{start=Mouse.GetPosition(WidgetGrid);initialSpan=view.WidgetSpans[index];initialHeight=slot.ActualHeight;frame.Opacity=0.85;};
        corner.DragDelta+=(_,_)=>
        {
            var pos=Mouse.GetPosition(WidgetGrid);
            WidgetGrid.ResizeRow(index,initialHeight+pos.Y-start.Y);
            UpdateWidthSnap(pos.X-start.X);
        };
        corner.DragCompleted+=(_,_)=>{frame.Opacity=0.45;ClearSnapPreview();SaveView();};

        menuBtn.Click+=(_,_)=>WidgetMenu(menuBtn,index);

        Point origin=default;
        bool armed=false;
        pill.PreviewMouseLeftButtonDown+=(_,e)=>
        {
            if(e.Source is Button) return;
            origin=e.GetPosition(slot);
            armed=true;
            pill.CaptureMouse();
        };
        pill.PreviewMouseLeftButtonUp+=(_,_)=>{armed=false;if(pill.IsMouseCaptured) pill.ReleaseMouseCapture();};
        pill.PreviewMouseMove+=(_,e)=>
        {
            if(!armed || e.LeftButton!=MouseButtonState.Pressed ||
                (e.GetPosition(slot)-origin).Length<Math.Max(SystemParameters.MinimumHorizontalDragDistance,SystemParameters.MinimumVerticalDragDistance)) return;
            armed=false;
            if(pill.IsMouseCaptured) pill.ReleaseMouseCapture();
            dragging=slot;
            frame.Opacity=0.9;
            try{DragDrop.DoDragDrop(pill,new DataObject(WidgetDrag,titles[index]),DragDropEffects.Move);}
            finally
            {
                dragging=null;
                frame.Opacity=0.45;
                ClearSnapPreview();
            }
        };

        slot.AllowDrop=true;
        slot.PreviewDragOver+=(_,e)=>
        {
            bool valid=dragging?.Parent==WidgetGrid && e.Data.GetDataPresent(WidgetDrag);
            if(valid && dragging!=slot)
            {
                var p=e.GetPosition(slot);
                double nx=p.X/Math.Max(1,slot.ActualWidth),ny=p.Y/Math.Max(1,slot.ActualHeight);
                bool horiz=Math.Abs(nx-0.5)>Math.Abs(ny-0.5);
                bool after=(horiz?nx:ny)>0.5;
                pendingSnap=(index,after,horiz);
                var rect=new Rect(slot.TranslatePoint(new Point(),Board),slot.RenderSize);
                if(horiz){rect.Width/=2;if(after)rect.X+=rect.Width;}
                else{rect.Height/=2;if(after)rect.Y+=rect.Height;}
                ShowSnapPreview(rect);
            }
            else if(valid)
            {
                ClearSnapPreview();
            }
            e.Effects=valid?DragDropEffects.Move:DragDropEffects.None;
            e.Handled=true;
        };
        slot.PreviewDrop+=(_,e)=>
        {
            if(dragging?.Parent!=WidgetGrid || !e.Data.GetDataPresent(WidgetDrag)) return;
            int source=(int)dragging.Tag;
            var (_,after,horiz)=pendingSnap;
            ClearSnapPreview();
            if(source!=index)
            {
                view.WidgetOrder=InsertWidget(view.WidgetOrder,source,index,after);
                if(horiz && view.WidgetSpans[source]+view.WidgetSpans[index]>4)
                {
                    int half=2;
                    view.WidgetSpans[source]=source<4?Math.Min(view.WidgetSpans[source],half):half;
                    view.WidgetSpans[index]=index<4?Math.Min(view.WidgetSpans[index],half):half;
                }
                else if(!horiz && view.WidgetSpans[index]==4 && source>=4)
                {
                    view.WidgetSpans[source]=4;
                }
            }
            e.Handled=true;e.Effects=DragDropEffects.Move;
            ArrangeBoard();SaveView();
        };
    }

    internal static int[] InsertWidget(int[] order,int source,int target,bool after)
    {
        var result=order.Where(i=>i!=source).ToList();
        result.Insert(result.IndexOf(target)+(after?1:0),source);
        return result.ToArray();
    }

    void SwapWidgets(int source,int target)
    {
        var order=view.WidgetOrder;
        int a=Array.IndexOf(order,source),b=Array.IndexOf(order,target);
        (order[a],order[b])=(order[b],order[a]);
        ArrangeBoard();SaveView();
    }

    void WidgetMenu(Button button,int index)
    {
        var menu=new ContextMenu{PlacementTarget=button,Placement=PlacementMode.Bottom};
        foreach(int units in Enumerable.Range(index<4?1:2,index<4?4:3))
        {
            var size=new MenuItem{Header=new[]{"","Quarter width","Half width","Three-quarter width","Full width"}[units],
                IsChecked=view.WidgetSpans[index]==units};
            size.Click+=(_,_)=>{view.WidgetSpans[index]=units;ArrangeBoard();SaveView();};
            menu.Items.Add(size);
        }
        menu.Items.Add(new Separator());
        foreach(int other in view.WidgetOrder.Where(i=>i!=index && Docked(i)))
        {
            var swap=new MenuItem{Header="Swap with "+titles[other]};
            swap.Click+=(_,_)=>SwapWidgets(index,other);
            menu.Items.Add(swap);
        }
        button.ContextMenu=menu;
        menu.IsOpen=true;
    }
}
