using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Diagnostics;

namespace NetworkLedger;

sealed class TrafficChart : FrameworkElement
{
    static readonly Typeface face = new("Segoe UI");
    readonly Dictionary<(string Text,Brush Brush,double Dpi),FormattedText> labels=new();
    readonly Dictionary<(Color Color,double Width,bool Dashed),Pen> penCache=new();
    readonly Dictionary<Color,LinearGradientBrush> fillCache=new();
    readonly List<(double X,Traffic Value,string Label)> points = new();
    readonly List<(double X,Traffic Value,string Label)> samples = new();
    readonly List<(double X,Traffic Value)> overlaySamples = new();
    readonly List<(double X,Traffic Value)> overlayPoints = new();
    readonly DispatcherTimer frames=new(DispatcherPriority.Render){Interval=TimeSpan.FromMilliseconds(33)};
    readonly Stopwatch animation=new();
    double duration;
    internal bool Paused {get;private set;}
    public bool LogScale {get;set;}
    bool live;
    int seconds;
    double? hover;
    string? overlayName;

    public TrafficChart()
    {
        frames.Tick+=(_,_)=>Frame();
        IsVisibleChanged+=(_,_)=>{if(!IsVisible) Stop();};
    }

    Pen CachedPen(Color color,double width,bool dashed=false)
    {
        var key=(color,width,dashed);
        if(penCache.TryGetValue(key,out var pen)) return pen;
        if(penCache.Count>=32) penCache.Clear();
        var brush=new SolidColorBrush(color);
        brush.Freeze();
        pen=new Pen(brush,width){LineJoin=PenLineJoin.Round};
        if(dashed) pen.DashStyle=DashStyles.Dash;
        pen.Freeze();
        return penCache[key]=pen;
    }

    LinearGradientBrush CachedFill(Color color)
    {
        if(fillCache.TryGetValue(color,out var fill)) return fill;
        if(fillCache.Count>=16) fillCache.Clear();
        fill=new LinearGradientBrush(Color.FromArgb(58,color.R,color.G,color.B),Color.FromArgb(5,color.R,color.G,color.B),90);
        fill.Freeze();
        return fillCache[color]=fill;
    }

    public void Stop()=>frames.Stop();
    public void Pause()
    {
        Stop();Paused=true;
        Frame(); // Finish the last transition so the frozen endpoint matches its measured rate.
    }

    public void Live(IEnumerable<Sample> source,Scope scope,int span,DateTime now,bool paused,IEnumerable<Sample>? overlay=null,string? overlayLabel=null)
    {
        overlayName=overlay!=null?overlayLabel:null;
        bool animate=live && !Paused && !paused && span==seconds && IsVisible &&
            Window.GetWindow(this)?.WindowState!=WindowState.Minimized && SystemParameters.ClientAreaAnimation;
        Stop();
        Paused=paused;
        live=true;
        seconds=span;
        samples.Clear();
        foreach (var item in source)
        {
            var x=1-(now-item.Time).TotalSeconds/span;
            if (x>=-2d/span && x<=1) samples.Add((x,item.Rate(scope),item.Time.ToLocalTime().ToString(span>900?"HH:mm":"T")));
        }
        overlaySamples.Clear();
        if (overlay != null)
        {
            foreach (var item in overlay)
            {
                var x=1-(now-item.Time).TotalSeconds/span;
                if (x>=-2d/span && x<=1) overlaySamples.Add((x,item.Rate(scope)));
            }
        }
        duration=samples.Count<2?0:(samples[^1].X-samples[^2].X)*span;
        animation.Restart();
        if(animate && duration is >0 and <=2 && samples.Any(p=>p.Value.Total>0)) frames.Start();
        Frame();
    }

    // Slide the time axis between measured samples. Only the moving edge is interpolated.
    void Frame()
    {
        double t=frames.IsEnabled?Math.Min(1,animation.Elapsed.TotalSeconds/duration):1;
        double shift=duration*(1-t)/seconds;
        points.Clear();
        for(int i=0;i<samples.Count;i++)
        {
            var sample=samples[i];
            if(sample.X+shift<0) continue;
            if(i==samples.Count-1 && t<1 && i>0)
            {
                var prev=samples[i-1].Value;
                long Lerp(long a,long b)=>(long)Math.Round(a+(b-a)*t);
                points.Add((1,new Traffic(Lerp(prev.Down,sample.Value.Down),Lerp(prev.Up,sample.Value.Up)),sample.Label));
            }
            else points.Add((sample.X+shift,sample.Value,sample.Label));
        }
        overlayPoints.Clear();
        for(int i=0;i<overlaySamples.Count;i++)
        {
            var sample=overlaySamples[i];
            if(sample.X+shift<0) continue;
            if(i==overlaySamples.Count-1 && t<1 && i>0)
            {
                var prev=overlaySamples[i-1].Value;
                long Lerp(long a,long b)=>(long)Math.Round(a+(b-a)*t);
                overlayPoints.Add((1,new Traffic(Lerp(prev.Down,sample.Value.Down),Lerp(prev.Up,sample.Value.Up))));
            }
            else overlayPoints.Add((sample.X+shift,sample.Value));
        }
        if(t>=1) Stop();
        InvalidateVisual();
    }

    public void History(SortedDictionary<DateOnly,Traffic> values,bool monthly)
    {
        Stop();live=false;Paused=false;
        points.Clear();
        overlayPoints.Clear();
        foreach (var (date,value) in values)
            points.Add(((points.Count+0.5)/values.Count,value,date.ToString(monthly?"MMM yyyy":"dd MMM yy")));
        InvalidateVisual();
    }

    public void HourlyHistory(SortedDictionary<DateTime,Traffic> values)
    {
        Stop();live=false;Paused=false;
        points.Clear();
        overlayPoints.Clear();
        foreach (var (stamp,value) in values)
            points.Add(((points.Count+0.5)/values.Count,value,stamp.ToString("MMM d HH:00")));
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e) { hover=e.GetPosition(this).X; InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { hover=null; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        var blue=Appearance.Brush("Download");
        var green=Appearance.Brush("Upload");
        var accent=Appearance.Brush("Accent");
        var ink=Appearance.Brush("Muted");
        var grid=CachedPen(Appearance.Brush("CardEdge").Color,1);
        var width=ActualWidth-101;
        var height=ActualHeight-34;
        if (width<100 || height<35) return;
        const double left=78,top=9;
        double bottom=top+height;
        dc.DrawRectangle(Brushes.Transparent,null,new Rect(RenderSize));
        var peak=points.Count==0 ? 0 : points.Max(p=>live ? Math.Max(p.Value.Down,p.Value.Up) : p.Value.Total);
        if (live && overlayPoints.Count > 0)
            peak = Math.Max(peak, overlayPoints.Max(p=>p.Value.Total));
        var axis=4d;
        while (axis<peak*1.05) axis*=2;
        double logMax = LogScale ? Math.Log10(1d + axis) : 1d;
        double X(double x)=>left+width*x;
        double Y(long n)=>LogScale
            ? bottom-height*(logMax>0?Math.Log10(1d+Math.Max(0,n))/logMax:0)
            : bottom-height*n/axis;
        string Size(long n)=>live?Usage.Rate(n):Usage.Size(n);
        double dpi=VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string text,double x,double y,double align=0,Brush? brush=null)
        {
            var key=(text,brush??ink,dpi);
            if(!labels.TryGetValue(key,out var format))
            {
                if(labels.Count>=48) labels.Clear();
                labels[key]=format=new FormattedText(text,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,face,12,brush??ink,dpi);
            }
            dc.DrawText(format,new Point(Math.Clamp(x-format.Width*align,0,Math.Max(0,ActualWidth-format.Width)),y-format.Height/2));
        }
        for(int i=0;i<=4;i+=height<80?2:1)
        {
            double frac = i / 4d;
            double y=bottom-height*frac;
            dc.DrawLine(grid,new(left,y),new(X(1),y));
            long tickVal = LogScale ? (i==0?0:(long)Math.Round(Math.Pow(10d,frac*logMax)-1d)) : (long)(axis*frac);
            Label(Size(tickVal),left-10,y,1);
        }

        if(live)
        {
            for(int i=0;i<=6;i++)
            {
                int t=seconds*(6-i)/6;
                string lbl = t==0 ? (Paused?"Paused":"Now")
                    : t>=3600 ? $"{t/3600}h"
                    : t%60==0 ? $"{t/60} min"
                    : $"{t}s";
                Label(lbl,X(i/6d),bottom+16,.5);
            }
            void Trace(Func<Traffic,long> select,SolidColorBrush brush)
            {
                if(points.Count==0) return;
                var path=new StreamGeometry();
                using (var g=path.Open())
                {
                    g.BeginFigure(new(X(points[0].X),Y(select(points[0].Value))),true,false);
                    foreach (var p in points) g.LineTo(new(X(p.X),Y(select(p.Value))),true,false);
                    g.LineTo(new(X(points[^1].X),bottom),false,false);
                    g.LineTo(new(X(points[0].X),bottom),false,false);
                }
                path.Freeze();
                dc.DrawGeometry(CachedFill(brush.Color),CachedPen(brush.Color,2),path);
                dc.DrawEllipse(brush,CachedPen(Appearance.Brush("PanelFill").Color,1.5),new(X(points[^1].X),Y(select(points[^1].Value))),4,4);
            }
            Trace(v=>v.Down,blue);
            Trace(v=>v.Up,green);
            if (overlayPoints.Count > 1)
            {
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(new(X(overlayPoints[0].X),Y(overlayPoints[0].Value.Total)),false,false);
                    foreach (var p in overlayPoints) g.LineTo(new(X(p.X),Y(p.Value.Total)),true,false);
                }
                path.Freeze();
                dc.DrawGeometry(null,CachedPen(accent.Color,1.75,dashed:true),path);
            }
        }
        else
        {
            double w=Math.Min(44,width/Math.Max(1,points.Count)*.68);
            int step=Math.Max(1,(int)Math.Ceiling(points.Count*85/width));
            for(int i=0;i<points.Count;i++)
            {
                var p=points[i];
                double x=X(p.X),mid=Y(p.Value.Down),y=Y(p.Value.Total);
                dc.DrawRectangle(blue,null,new Rect(x-w/2,mid,w,Math.Max(0,bottom-mid)));
                dc.DrawRectangle(green,null,new Rect(x-w/2,y,w,Math.Max(0,mid-y)));
                if(i%step==0) Label(p.Label,x,bottom+16,.5);
            }
        }
        if(peak==0) Label(live?"Waiting for traffic":"No recorded traffic",X(.5),top+height*.37,.5);
        if(hover is not double mouse || points.Count==0 || mouse<left || mouse>X(1)) return;
        var nearest=points.MinBy(p=>Math.Abs(X(p.X)-mouse));
        var px=X(nearest.X);
        if(live && Math.Abs(px-mouse)>Math.Max(12,width/Math.Max(1,points.Count))) return;
        dc.DrawLine(CachedPen(ink.Color,1,dashed:true),new(px,top),new(px,bottom));
        Traffic? overlayHit=null;
        if(live && overlayPoints.Count>0 && !string.IsNullOrEmpty(overlayName))
        {
            var ov=overlayPoints.MinBy(p=>Math.Abs(p.X-nearest.X));
            if(Math.Abs(ov.X-nearest.X)<=2d/Math.Max(1,seconds)) overlayHit=ov.Value;
        }
        double boxW=overlayHit.HasValue?184:164;
        var box=Math.Clamp(px+12,0,Math.Max(0,ActualWidth-(boxW+5)));
        if (box<=px) box=px-(boxW+12);
        dc.DrawRoundedRectangle(Appearance.Brush("PanelFill"),grid,new Rect(box,top,boxW,overlayHit.HasValue?92:72),6,6);
        Label(nearest.Label,box+10,top+14);
        Label("Down   "+Size(nearest.Value.Down),box+10,top+35,0,blue);
        Label("Up        "+Size(nearest.Value.Up),box+10,top+55,0,green);
        if(overlayHit is { } hit)
        {
            string name=overlayName!.Length>14?overlayName[..13]+"…":overlayName;
            Label(name+"  "+Size(hit.Total),box+10,top+75,0,accent);
        }
    }
}

