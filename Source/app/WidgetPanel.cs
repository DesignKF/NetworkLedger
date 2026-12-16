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
    protected override Size ArrangeOverride(Size final)
    {
        foreach(var (cell,area) in layout)cell.Arrange(area);
        return final;
    }
    public void ResizeRow(int id,double height)
    {
        var current=layout.First(pair=>(int)pair.Cell.Tag==id);
        foreach(var (cell,area) in layout.Where(pair=>pair.Area.Y==current.Area.Y))
        {
            int index=(int)cell.Tag;
            Heights[index]=Math.Clamp(height,index<4?94:210,1600);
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
    void AddMoveControl(Grid slot,int index)
    {
        var overlay=new Border{Opacity=0.65,Background=Appearance.Brush("PanelFill"),CornerRadius=new CornerRadius(10),
            BorderBrush=Appearance.Brush("CardEdge"),BorderThickness=new Thickness(1)};
        var move=new Button{Content="⠿  "+titles[index]+"  ▾",Cursor=Cursors.SizeAll,Padding=new Thickness(9,7,9,7),
            VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,
            ToolTip="Drag to reposition. Drag the bottom or right edge to resize."};
        slot.Children.Add(overlay);
        var tools=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
        tools.Children.Add(move);
        var hint=new TextBlock{Text="Drag to move",HorizontalAlignment=HorizontalAlignment.Center,FontSize=11,Margin=new Thickness(0,5,0,0)};
        hint.SetResourceReference(ForegroundProperty,"Muted");
        tools.Children.Add(hint);
        slot.Children.Add(tools);
        var right=new Thumb{Width=9,HorizontalAlignment=HorizontalAlignment.Right,Cursor=Cursors.SizeWE,ToolTip="Resize width",Opacity=0.6};
        var bottom=new Thumb{Height=9,VerticalAlignment=VerticalAlignment.Bottom,Cursor=Cursors.SizeNS,ToolTip="Resize row height",Opacity=0.6};
        slot.Children.Add(right);
        slot.Children.Add(bottom);
        Point start=default;
        double initialHeight=0;
        int initialSpan=0;
        right.DragStarted+=(_,_)=>{start=Mouse.GetPosition(WidgetGrid);initialSpan=view.WidgetSpans[index];};
        right.DragDelta+=(_,_)=>
        {
            int shift=(int)Math.Round((Mouse.GetPosition(WidgetGrid).X-start.X)/Math.Max(40,WidgetGrid.ActualWidth/6));
            view.WidgetSpans[index]=Math.Clamp(initialSpan+shift,index<4?1:2,4);
            WidgetGrid.InvalidateMeasure();
        };
        bottom.DragStarted+=(_,_)=>{start=Mouse.GetPosition(WidgetGrid);initialHeight=slot.ActualHeight;};
        bottom.DragDelta+=(_,_)=>WidgetGrid.ResizeRow(index,initialHeight+Mouse.GetPosition(WidgetGrid).Y-start.Y);
        right.DragCompleted+=(_,_)=>SaveView();
        bottom.DragCompleted+=(_,_)=>SaveView();
        move.Click+=(_,_)=>WidgetMenu(move,index);
        Point origin=default;
        move.PreviewMouseLeftButtonDown+=(_,e)=>origin=e.GetPosition(slot);
        move.PreviewMouseMove+=(_,e)=>
        {
            if(!move.IsMouseCaptured || e.LeftButton!=MouseButtonState.Pressed ||
                (e.GetPosition(slot)-origin).Length<Math.Max(SystemParameters.MinimumHorizontalDragDistance,SystemParameters.MinimumVerticalDragDistance)) return;
            move.ReleaseMouseCapture();
            dragging=slot;
            try{DragDrop.DoDragDrop(move,new DataObject(WidgetDrag,titles[index]),DragDropEffects.Move);}
            finally
            {
                dragging=null;
                WidgetGrid.Order=view.WidgetOrder;
                WidgetGrid.InvalidateMeasure();
                overlay.Background=Appearance.Brush("PanelFill");
            }
        };
        slot.AllowDrop=true;
        slot.PreviewDragOver+=(_,e)=>
        {
            bool valid=dragging?.Parent==WidgetGrid && e.Data.GetDataPresent(WidgetDrag);
            if(valid && dragging!=slot)
            {
                var point=e.GetPosition(slot);
                bool after=slot.ActualWidth>WidgetGrid.ActualWidth*0.8?point.Y>slot.ActualHeight/2:point.X>slot.ActualWidth/2;
                WidgetGrid.Order=InsertWidget(view.WidgetOrder,(int)dragging!.Tag,index,after);
                WidgetGrid.InvalidateMeasure();
            }
            e.Effects=valid?DragDropEffects.Move:DragDropEffects.None;
            e.Handled=true;
        };
        slot.PreviewDrop+=(_,e)=>
        {
            if(dragging?.Parent!=WidgetGrid || !e.Data.GetDataPresent(WidgetDrag))return;
            view.WidgetOrder=WidgetGrid.Order;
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
