using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace NetworkLedger;

partial class MiniSpeedBar : Window
{
    readonly Action onOpen;
    readonly Action<(double Left,double Top)> onMoved;
    readonly Action onHidden;
    readonly Queue<(long Down,long Up)> history=new();
    const int Capacity=24;
    long lastDown=-1,lastUp=-1;
    bool flatZero,sparkRenderedZero;
    double lastLeft=double.NaN,lastTop=double.NaN;

    internal MiniSpeedBar(Action onOpen,Action<(double Left,double Top)> onMoved,Action onHidden)
    {
        this.onOpen=onOpen;
        this.onMoved=onMoved;
        this.onHidden=onHidden;
        InitializeComponent();
        SourceInitialized+=(_,_)=>Appearance.Backdrop(this,2);
        Loaded+=(_,_)=>{ lastLeft=Left; lastTop=Top; };
    }

    internal void Update(long downBps,long upBps)
    {
        bool zero=downBps==0 && upBps==0;
        if(zero && flatZero && (!IsVisible || sparkRenderedZero)) return;
        if(downBps!=lastDown) { DownText.Text=Usage.Rate(downBps); lastDown=downBps; }
        if(upBps!=lastUp) { UpText.Text=Usage.Rate(upBps); lastUp=upBps; }
        if(!(zero && flatZero))
        {
            history.Enqueue((downBps,upBps));
            while(history.Count>Capacity) history.Dequeue();
            flatZero=zero && history.Count>=Capacity && history.All(x=>x.Down==0 && x.Up==0);
        }
        if(!flatZero) sparkRenderedZero=false;
        if(!IsVisible || history.Count<2) return;
        long peak=Math.Max(1024,history.Max(x=>Math.Max(x.Down,x.Up)));
        var downPts=new PointCollection(history.Count);
        var upPts=new PointCollection(history.Count);
        int i=0,n=history.Count;
        foreach(var (d,u) in history)
        {
            double x=58d*i/(n-1);
            downPts.Add(new Point(x,15-14d*d/peak));
            upPts.Add(new Point(x,15-14d*u/peak));
            i++;
        }
        DownLine.Points=downPts;
        UpLine.Points=upPts;
        sparkRenderedZero=flatZero;
    }

    void DragOrOpen(object sender,MouseButtonEventArgs e)
    {
        if(e.ClickCount==2){onOpen();return;}
        try{DragMove();}
        catch(InvalidOperationException){}
        NotifyMoved();
    }

    void NotifyMoved()
    {
        if(Left!=lastLeft || Top!=lastTop) { lastLeft=Left; lastTop=Top; onMoved((Left,Top)); }
    }

    void PointerReleased(object sender,MouseButtonEventArgs e)=>NotifyMoved();
    void OpenMain(object sender,RoutedEventArgs e)=>onOpen();
    void ToggleTopmost(object sender,RoutedEventArgs e)=>Topmost=PinItem.IsChecked;
    void HideBar(object sender,RoutedEventArgs e){onHidden();Close();}
}
