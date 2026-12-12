using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NetworkLedger;

// Animate the highlight alone so text, hit targets and column positions stay fixed.
sealed class SelectionSurface:Border
{
    public static readonly DependencyProperty ActiveProperty=DependencyProperty.Register(
        nameof(Active),typeof(bool),typeof(SelectionSurface),new PropertyMetadata(false,OnChanged));
    public bool Active {get=>(bool)GetValue(ActiveProperty);set=>SetValue(ActiveProperty,value);}
    public SelectionSurface()
    {
        Opacity=0;
        IsHitTestVisible=false;
        RenderTransformOrigin=new Point(.5,.5);
    }
    static void OnChanged(DependencyObject source,DependencyPropertyChangedEventArgs e)
    {
        var surface=(SelectionSurface)source;
        bool active=(bool)e.NewValue;
        double current=surface.Opacity;
        surface.Opacity=active?1:0;
        if(!surface.IsVisible || !surface.IsLoaded || !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast)
        {
            surface.BeginAnimation(OpacityProperty,null);
            surface.RenderTransform=Transform.Identity;
            return;
        }
        var duration=TimeSpan.FromMilliseconds(active?155:95);
        DoubleAnimation Transition(double from,double to)=>new(from,to,duration){
            EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop};
        surface.BeginAnimation(OpacityProperty,Transition(current,active?1:0));
        if(active)
        {
            var scale=new ScaleTransform();
            surface.RenderTransform=scale;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,Transition(.982,1));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,Transition(.88,1));
        }
    }
}
