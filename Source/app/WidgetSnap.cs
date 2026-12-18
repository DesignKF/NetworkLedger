using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace NetworkLedger;

partial class Dashboard
{
    internal static int[] InsertWidget(int[] order,int source,int target,bool after)
    {
        var result=order.Where(i=>i!=source).ToList();
        result.Insert(result.IndexOf(target)+(after?1:0),source);
        return result.ToArray();
    }

    // Native title-bar moves run a Windows modal loop. Preview in dashboard
    // coordinates and commit only on exit from that loop, never on resize.
    void EnableSnap(Window window,int source)
    {
        var host=(HwndSource)PresentationSource.FromVisual(window);
        var layer=new Canvas{IsHitTestVisible=false};
        Grid.SetRowSpan(layer,5);
        Grid.SetColumnSpan(layer,3);
        var highlight=new Border{CornerRadius=new CornerRadius(10),BorderThickness=new Thickness(2),Opacity=.72};
        highlight.SetResourceReference(Border.BorderBrushProperty,"Accent");
        highlight.SetResourceReference(Border.BackgroundProperty,"NavSelected");
        layer.Children.Add(highlight);
        int target=-1;
        bool after=false,horizontal=false;
        void Preview()
        {
            target=-1;
            Board.Children.Remove(layer);
            if(arranging || !Home || !IsVisible || WindowState==WindowState.Minimized || closed)return;
            if(view.CustomLayout && Placement.Valid(view.Placements))
            {
                var saved=displayLayout.Length==7?displayLayout[source]:view.Placements[source];
                var pos=WidgetGrid.TranslatePoint(new Point(saved.X,saved.Y),Board);
                var mouse=System.Windows.Forms.Cursor.Position;
                var local=Board.PointFromScreen(new Point(mouse.X,mouse.Y));
                if(!new Rect(Board.RenderSize).Contains(local) || !new Rect(pos,new Size(saved.Width,saved.Height)).Contains(local))return;
                target=source;
                Canvas.SetLeft(highlight,pos.X);Canvas.SetTop(highlight,pos.Y);
                highlight.Width=saved.Width;highlight.Height=saved.Height;
                Board.Children.Add(layer);return;
            }
            var cursor=System.Windows.Forms.Cursor.Position;
            var point=Board.PointFromScreen(new Point(cursor.X,cursor.Y));
            if(!new Rect(Board.RenderSize).Contains(point))return;
            foreach(int i in view.WidgetOrder.Where(Docked))
            {
                var tile=Module(i);
                if(!tile.IsVisible)continue;
                var rect=new Rect(tile.TranslatePoint(new Point(),Board),tile.RenderSize);
                if(!rect.Contains(point))continue;
                target=i;
                double x=(point.X-rect.X)/rect.Width,y=(point.Y-rect.Y)/rect.Height;
                horizontal=Math.Abs(x-.5)>Math.Abs(y-.5);
                after=(horizontal?x:y)>.5;
                if(horizontal){rect.Width/=2;if(after)rect.X+=rect.Width;}
                else{rect.Height/=2;if(after)rect.Y+=rect.Height;}
                Canvas.SetLeft(highlight,rect.X);Canvas.SetTop(highlight,rect.Y);
                highlight.Width=rect.Width;highlight.Height=rect.Height;
                Board.Children.Add(layer);
                break;
            }
        }
        nint Hook(nint hwnd,int message,nint wParam,nint lParam,ref bool handled)
        {
            const int moving=0x0216,exitMove=0x0232;
            if(message==moving)Preview();
            if(message==exitMove && target>=0)
            {
                Board.Children.Remove(layer);
                int destination=target;
                target=-1;
                if(System.Windows.Input.Keyboard.IsKeyDown(System.Windows.Input.Key.Escape))return 0;
                Dispatcher.BeginInvoke(new Action(()=>
                {
                    if(closed || arranging || !Home || !widgets.ContainsKey(source))return;
                    if(destination==source){window.Close();return;}
                    if(!Docked(destination))return;
                    if(!view.CustomLayout && !view.Columns)view.WidgetSpans[4]=view.WidgetSpans[5]=4;
                    view.CustomLayout=true;
                    view.WidgetOrder=InsertWidget(view.WidgetOrder,source,destination,after);
                    view.WidgetSpans[source]=view.WidgetSpans[destination]=horizontal?2:4;
                    window.Close();
                }));
            }
            return 0;
        }
        host.AddHook(Hook);
        window.Closed+=(_,_)=>{Board.Children.Remove(layer);if(!host.IsDisposed)host.RemoveHook(Hook);};
    }
}
