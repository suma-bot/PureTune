using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PathShape = System.Windows.Shapes.Path;

namespace CloudLitePlayer;

// Reuse the player's vector silhouettes. Each animation has a stable resting
// value, so interruption never accumulates a translation or a scale error.
public sealed class TransportButton : Button
{
    protected override void OnIsPressedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsPressedChanged(e);
        if (Content is TransportGlyph glyph) glyph.Press(IsPressed);
    }

    protected override void OnClick()
    {
        if (Content is TransportGlyph glyph) glyph.Relay();
        base.OnClick();
    }
}

public sealed class TransportGlyph : Grid
{
    public static readonly DependencyProperty ForegroundProperty =
        System.Windows.Documents.TextElement.ForegroundProperty.AddOwner(typeof(TransportGlyph));
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty,value); }
    private string _kind = "";
    public string Kind
    {
        get => _kind;
        set
        {
            if (_kind == value) return;
            _kind = value;
            BuildFace();
        }
    }
    private readonly Grid _face = new() { Width = 24, Height = 24, ClipToBounds = true };
    private readonly Viewbox _box;
    private readonly ScaleTransform _press = new();
    private bool _playing;
    private static readonly CubicEase Smooth = new() { EasingMode = EasingMode.EaseOut };

    public TransportGlyph()
    {
        Focusable = IsHitTestVisible = false;
        RenderTransformOrigin = new Point(.5,.5);
        RenderTransform = _press;
        _box = new Viewbox { Child = _face };
        Children.Add(_box);
    }

    // Adding the viewbox can initialize this element before the XAML reader
    // assigns Kind. Build only when the actual role is known.
    private void BuildFace()
    {
        _face.Children.Clear();
        _face.RenderTransform = Transform.Identity;
        if (Kind == "Play")
        {
            Add((Geometry)Application.Current.FindResource("IconPlayGeometry"), true, 0);
            Add((Geometry)Application.Current.FindResource("IconPauseGeometry"), false, 0);
        }
        else
        {
            var shape = PathGeometry.CreateFromGeometry((Geometry)Application.Current.FindResource("IconNextGeometry"));
            var triangle = new PathGeometry([shape.Figures[0].Clone()]);
            triangle.Freeze();
            if (Kind == "Prev")
            {
                _face.RenderTransformOrigin = new Point(.5,.5);
                _face.RenderTransform = new ScaleTransform(-1,1);
            }
            Add(triangle,true,0);
            Add(triangle,true,10.5);
            Add(triangle,false,0);
        }
    }

    private void Add(Geometry data, bool visible, double x)
    {
        double scale = Kind == "Play" ? 1.06 : 1.04;
        var tr = new TransformGroup();
        tr.Children.Add(new ScaleTransform(scale,scale,12,12));
        tr.Children.Add(new ScaleTransform(1,1,Kind == "Play" ? 12 : 6,12));
        tr.Children.Add(new TranslateTransform(x * scale,0));
        var path = new PathShape { Data=data, Stretch=Stretch.None, RenderTransform=tr, Opacity=visible?1:0 };
        path.SetBinding(PathShape.FillProperty, new System.Windows.Data.Binding(nameof(Foreground)){ Source=this });
        _face.Children.Add(path);
    }

    private static void Tween(Animatable target, DependencyProperty dp, double from, double to, int ms, IEasingFunction ease)
    {
        target.BeginAnimation(dp,new DoubleAnimation(from,to,TimeSpan.FromMilliseconds(ms))
            { FillBehavior=FillBehavior.Stop,EasingFunction=ease });
    }

    internal void Press(bool down)
    {
        var from = _press.ScaleX;
        double to = down ? .86 : 1;
        _press.ScaleX = _press.ScaleY = to;
        IEasingFunction curve = down ? Smooth : new ElasticEase
            { Oscillations=1, Springiness=4.5, EasingMode=EasingMode.EaseOut };
        foreach(var dp in new[]{ScaleTransform.ScaleXProperty,ScaleTransform.ScaleYProperty})
            Tween(_press,dp,from,to,down?75:305,curve);
    }

    internal void SetPlaying(bool playing)
    {
        if (Kind != "Play" || _face.Children.Count != 2 || _playing == playing) return;
        _playing = playing;
        for(int i=0;i<2;i++)
        {
            var path=(PathShape)_face.Children[i];
            bool show = (i==1)==playing;
            double from=path.Opacity;
            path.Opacity=show?1:0;
            path.BeginAnimation(OpacityProperty,null);
            var sc=(ScaleTransform)((TransformGroup)path.RenderTransform).Children[1];
            double current=sc.ScaleX;
            sc.BeginAnimation(ScaleTransform.ScaleXProperty,null);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty,null);
            if (!IsVisible) continue;
            path.BeginAnimation(OpacityProperty,new DoubleAnimation(from,path.Opacity,TimeSpan.FromMilliseconds(160))
                { FillBehavior=FillBehavior.Stop, EasingFunction=new SineEase{EasingMode=EasingMode.EaseInOut} });
            foreach(var dp in new[]{ScaleTransform.ScaleXProperty,ScaleTransform.ScaleYProperty})
                Tween(sc,dp,show && from<.01?.68:current,show?1:.68,160,Smooth);
        }
    }

    internal void Relay()
    {
        if (Kind=="Play" || _face.Children.Count != 3 || !IsVisible) return;
        const double pitch=10.5*1.04;
        for(int i=0;i<3;i++)
        {
            var path=(PathShape)_face.Children[i];
            var tr=(TransformGroup)path.RenderTransform;
            var sc=(ScaleTransform)tr.Children[1];
            var move=(TranslateTransform)tr.Children[2];
            Tween(move,TranslateTransform.XProperty,(i==2?-1:i)*pitch,(i==2?0:i+1)*pitch,220,Smooth);
            if(i==0) continue;
            foreach(var dp in new[]{ScaleTransform.ScaleXProperty,ScaleTransform.ScaleYProperty})
                Tween(sc,dp,i==1?1:.35,i==1?.35:1,220,Smooth);
            path.BeginAnimation(OpacityProperty,new DoubleAnimation(i==1?1:0,i==1?0:1,TimeSpan.FromMilliseconds(220))
                {FillBehavior=FillBehavior.Stop,EasingFunction=Smooth});
        }
    }
}
