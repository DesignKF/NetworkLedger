namespace NetworkLedger;

// Device-independent pixels. Keep the persisted layout independent of viewport and DPI.
readonly record struct Placement(double X,double Y,double Width,double Height)
{
    public double Right=>X+Width;
    public double Bottom=>Y+Height;
    // Keep room for a label and value, plot plus two tool rows, a table row
    // below the headers, or two ranked bars. Measurements are WPF DIPs.
    public static double MinWidth(int id)=>id switch{3=>104,4=>310,5=>348,6=>248,_=>124};
    public static double MinHeight(int id)=>id switch{4=>184,5=>176,6=>118,_=>68};

    public bool Fits(int id,Placement[] peers)
    {
        if(!(X>=0 && Y>=0 && Width>=MinWidth(id) && Height>=MinHeight(id) &&
            Right<=8192 && Bottom<=16384)) return false;
        for(int i=0;i<peers.Length;i++)
        {
            var p=peers[i];
            if(i!=id && Right+6>p.X && p.Right+6>X && Bottom+6>p.Y && p.Bottom+6>Y) return false;
        }
        return true;
    }

    public static bool Valid([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Placement[]? boxes)=>boxes is {Length:7} && boxes.Where((p,i)=>!p.Fits(i,boxes)).Count()==0;

    public Placement Change(int id,double dx,double dy,bool resize,bool snap)
    {
        double Round(double n)=>snap?Math.Round(n/8)*8:Math.Round(n);
        double Adjust(double n,double d)=>d==0?n:Round(n+d);
        return resize?this with{Width=Math.Max(MinWidth(id),Adjust(Width,dx)),Height=Math.Max(MinHeight(id),Adjust(Height,dy))}
            :this with{X=Math.Max(0,Adjust(X,dx)),Y=Math.Max(0,Adjust(Y,dy))};
    }

    // The selected edge follows the pointer. The opposite edge is anchored.
    public Placement Adjust(int id,double dx,double dy,int horizontal,int vertical,bool snap)
    {
        if(horizontal==0 && vertical==0)return Change(id,dx,dy,false,snap);
        double Round(double n)=>snap?Math.Round(n/8)*8:Math.Round(n);
        double left=horizontal<0 && dx!=0?Math.Clamp(Round(X+dx),0,Right-MinWidth(id)):X;
        double top=vertical<0 && dy!=0?Math.Clamp(Round(Y+dy),0,Bottom-MinHeight(id)):Y;
        double width=horizontal>0 && dx!=0?Math.Clamp(Round(Width+dx),MinWidth(id),8192-X):Right-left;
        double height=vertical>0 && dy!=0?Math.Clamp(Round(Height+dy),MinHeight(id),16384-Y):Bottom-top;
        return new(left,top,width,height);
    }

    public Placement Constrain(int id,Placement target,Placement[] peers,bool horizontalFirst)
    {
        Placement result=this;
        void Limit(bool horizontal)
        {
            double left=horizontal?target.X:result.X,right=horizontal?target.Right:result.Right;
            double top=horizontal?result.Y:target.Y,bottom=horizontal?result.Bottom:target.Bottom;
            for(int i=0;i<peers.Length;i++)
            {
                if(i==id)continue;
                var p=peers[i];
                if(horizontal && top<p.Bottom+6 && bottom+6>p.Y)
                {
                    if(p.Right+6<=result.X)left=Math.Max(left,p.Right+6);
                    if(result.Right+6<=p.X)right=Math.Min(right,p.X-6);
                }
                if(!horizontal && left<p.Right+6 && right+6>p.X)
                {
                    if(p.Bottom+6<=result.Y)top=Math.Max(top,p.Bottom+6);
                    if(result.Bottom+6<=p.Y)bottom=Math.Min(bottom,p.Y-6);
                }
            }
            result=new(left,top,right-left,bottom-top);
        }
        Limit(horizontalFirst);
        Limit(!horizontalFirst);
        return result;
    }

    // Scale the horizontal edges including the collision gutter. Never write this
    // projection back to preferences when the window or inspector changes size.
    public static Placement[] FitViewport(Placement[] source,double available,bool fill)
    {
        double width=Math.Min(8192,Math.Floor(available)),extent=source.Max(p=>p.Right);
        if(width<=0 || width==extent || (!fill && width>=extent))return source;
        double Edge(double x)=>Math.Round(x*(width+6)/(extent+6));
        var result=source.Select(p=>p with{X=Edge(p.X),Width=Edge(p.Right+6)-6-Edge(p.X)}).ToArray();
        if(Valid(result))return result;

        // Below readable widths, stack plots and tables and pair small metrics.
        var order=Enumerable.Range(0,7).OrderBy(i=>source[i].Y).ThenBy(i=>source[i].X).ToArray();
        double y=0;
        for(int n=0;n<order.Length;n++)
        {
            int i=order[n];
            bool pair=i<4 && width>=260 && n+1<order.Length && order[n+1]<4;
            double w=pair?Math.Floor((width-12)/2):width;
            result[i]=new(0,y,w,source[i].Height);
            double height=source[i].Height;
            if(pair)
            {
                int j=order[++n];
                result[j]=new(w+12,y,width-w-12,source[j].Height);
                height=Math.Max(height,source[j].Height);
            }
            y+=height+12;
        }
        return result;
    }

    public static Placement[] Overview(double width)
    {
        double w=Math.Clamp(Math.Floor(width),680,4096),left=Math.Floor(w*.66);
        return [new(left+12,492,w-left-12,100),new(left+12,604,w-left-12,100),
            new(left+12,716,w-left-12,100),new(left+12,828,w-left-12,100),
            new(0,0,w,246),new(0,492,left,436),new(0,258,w,222)];
    }

    public static Placement[] Migrate(double width,int[] order,int[] spans,double[] heights)
    {
        double w=Math.Clamp(Math.Floor(width),820,4096);
        var result=new Placement[7];
        double x=0,y=0,bottom=0;
        foreach(int i in order)
        {
            double size=Math.Max(MinWidth(i),Math.Floor((w+12)*spans[i]/4)-12);
            if(x+size>w){x=0;y=bottom+12;}
            result[i]=new(x,y,size,Math.Max(MinHeight(i),heights[i]));
            bottom=Math.Max(bottom,result[i].Bottom);
            x+=size+12;
        }
        result[6]=new(0,bottom+12,w,222);
        return result;
    }
}
