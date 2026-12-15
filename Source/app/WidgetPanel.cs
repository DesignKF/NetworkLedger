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
    readonly List<(int First,int Count,int Units,double Height)> rows=new();
    double minimum;
    public int[] Spans=[1,1,1,1,2,2];

    protected override Size MeasureOverride(Size available)
    {
        rows.Clear();
        minimum=0;
        int first=0,units=0;
        double width=0,height=0;
        void Finish(int end)
        {
            if(end==first) return;
            rows.Add((first,end-first,units,height));
            minimum+=height+(first>0?Gap:0);
            first=end;units=0;width=height=0;
        }
        for(int i=0;i<Children.Count;i++)
        {
            var child=(Grid)Children[i];
            int index=(int)child.Tag;
            int span=Spans[index];
            double minWidth=index<4?155:390;
            if(units+span>4 || width+minWidth>available.Width) Finish(i);
            units+=span;
            width+=minWidth+Gap;
            height=Math.Max(height,index<4?94:210);
        }
        Finish(Children.Count);
        foreach(var row in rows)
        {
            double unit=(available.Width-Gap*(row.Count-1))/row.Units;
            for(int i=row.First;i<row.First+row.Count;i++)
            {
                var child=(Grid)Children[i];
                child.Measure(new Size(Math.Max(0,unit*Spans[(int)child.Tag]),row.Height));
            }
        }
        return new Size(available.Width,minimum);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double y=0;
        double scale=minimum>0?1+Math.Max(0,final.Height-minimum)/(minimum-Gap*(rows.Count-1)):1;
        foreach(var row in rows)
        {
            double x=0,height=row.Height*scale;
            double unit=(final.Width-Gap*(row.Count-1))/row.Units;
            for(int i=row.First;i<row.First+row.Count;i++)
            {
                var child=(Grid)Children[i];
                double width=unit*Spans[(int)child.Tag];
                child.Arrange(new Rect(x,y,Math.Max(0,width),height));
                x+=width+Gap;
            }
            y+=height+Gap;
        }
        return final;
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
        var overlay=new Border{Background=Appearance.Brush("PanelFill"),CornerRadius=new CornerRadius(10),
            BorderBrush=Appearance.Brush("CardEdge"),BorderThickness=new Thickness(1)};
        var move=new Button{Content="⠿  "+titles[index]+"  ▾",Cursor=Cursors.SizeAll,Padding=new Thickness(9,7,9,7),
            VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,
            ToolTip="Drag onto another widget to swap positions, or click for size and position."};
        slot.Children.Add(overlay);
        var tools=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
        tools.Children.Add(move);
        var hint=new TextBlock{Text="Drag to swap · Click to size",HorizontalAlignment=HorizontalAlignment.Center,FontSize=11,Margin=new Thickness(0,5,0,0)};
        hint.SetResourceReference(ForegroundProperty,"Muted");
        tools.Children.Add(hint);
        slot.Children.Add(tools);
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
            finally{dragging=null;}
        };
        slot.AllowDrop=true;
        slot.PreviewDragOver+=(_,e)=>
        {
            bool valid=dragging!=null && dragging!=slot && dragging.Parent==WidgetGrid && e.Data.GetDataPresent(WidgetDrag);
            e.Effects=valid?DragDropEffects.Move:DragDropEffects.None;
            overlay.Background=Appearance.Brush(valid?"NavSelected":"PanelFill");
            move.BorderBrush=Appearance.Brush(valid?"Accent":"CardEdge");
            e.Handled=true;
        };
        slot.DragLeave+=(_,_)=>{overlay.Background=Appearance.Brush("PanelFill");move.BorderBrush=Appearance.Brush("CardEdge");};
        slot.PreviewDrop+=(_,e)=>
        {
            e.Handled=true;
            if(dragging is Grid source && source!=slot && source.Parent==WidgetGrid && e.Data.GetDataPresent(WidgetDrag))
                SwapWidgets((int)source.Tag,index);
        };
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
