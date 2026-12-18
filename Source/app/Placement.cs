namespace NetworkLedger;

// Device-independent pixels. Keep the persisted layout independent of viewport and DPI.
readonly record struct Placement(double X,double Y,double Width,double Height)
{
    public double Right=>X+Width;
    public double Bottom=>Y+Height;
    public static double MinWidth(int id)=>id<4?160:390;
    public static double MinHeight(int id)=>id<4?94:210;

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
