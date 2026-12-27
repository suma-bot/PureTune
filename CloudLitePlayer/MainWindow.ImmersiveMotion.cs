using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private bool CanAnimateLyrics => _isLyricsViewOpen && !MainWindowHidden &&
        !_isInLowPowerBackground && !_isReallyExiting && _player.IsPlaying;

    private void SuspendImmersiveMotion()
    {
        if (_motions.Count != 0 || _isRenderHooked || _browseTimer.IsEnabled) SettleLyricMotion();
        StopCoverRhythm();
        PauseAmbientMotion();
        StopVolumeSmoothLoop();
        _globalSmoothScrolls.Clear();
        if (_isGlobalSmoothHooked)
        {
            CompositionTarget.Rendering -= OnGlobalSmoothScrollRendering;
            _isGlobalSmoothHooked = false;
        }
        foreach (var viewer in _carousels.Keys.ToArray()) StopCarousel(viewer);
    }

    private readonly record struct BreakCue(double Start, double End, int Row);
    private BreakCue[] _breaks = [];

    private static BreakCue[] BuildBreaks(List<LyricLine> lines)
    {
        var cues = new List<BreakCue>();
        double end = 0;
        for (int i=0; i<lines.Count; i++)
        {
            var line = lines[i];
            if (line.Words.Count == 0) continue; // heading or credits
            double start = line.Time.TotalMilliseconds;
            if (start - end >= 4000) cues.Add(new(end,start,i));
            // Plain line timestamps have no release marker. Use the existing
            // estimated last syllable rather than treating sustained vocals as silence.
            foreach (var word in line.Words)
                if (!string.IsNullOrWhiteSpace(word.Text))
                    end = Math.Max(end,(word.Start+word.Duration).TotalMilliseconds);
            end = Math.Max(start,end);
        }
        return cues.ToArray();
    }

    private static double EaseUnit(double x)
    {
        x = Math.Clamp(x,0,1);
        return x*x*(3-2*x);
    }

    private static double EaseOutBack(double x)
    {
        x = Math.Clamp(x, 0, 1);
        double t = x - 1.0;
        const double c1 = 1.70158;
        const double c3 = c1 + 1.0;
        return 1.0 + c3 * t * t * t + c1 * t * t;
    }

    private void UpdateBreath(TimeSpan position)
    {
        double ms = position.TotalMilliseconds;
        int lo = 0, hi = _breaks.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_breaks[mid].End <= ms) lo = mid + 1; else hi = mid;
        }
        if (lo == _breaks.Length || ms < _breaks[lo].Start || !_lyricsBound || _browseTimer.IsEnabled ||
            !_isLyricsViewOpen || _isCoverFocusMode ||
            LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(_breaks[lo].Row) is not FrameworkElement row ||
            !row.IsArrangeValid || !row.IsVisible)
        {
            BreathDots.Visibility = Visibility.Collapsed;
            return;
        }

        var cue = _breaks[lo];
        // 锚定到带有真实弹簧位移（Move.Y）的内部 LyricItemBorder，使三点与歌词跳动严格零延迟同步
        FrameworkElement anchorTarget = FindDescendant<Border>(row) ?? row;
        var anchor = anchorTarget.TranslatePoint(new Point(14, -22), ImmersiveRightLyricsColumn);

        double duration = Math.Max(1.0, cue.End - cue.Start);
        double elapsed = ms - cue.Start;
        double remaining = cue.End - ms;
        double progress = Math.Clamp(elapsed / duration, 0.0, 1.0);

        // 进场柔和弹入（0..340ms）
        double enterT = Math.Clamp(elapsed / 340.0, 0.0, 1.0);
        double enterScale = 0.45 + 0.55 * EaseOutBack(enterT);
        double enterAlpha = EaseUnit(enterT);

        // 临近下一句开唱前 520ms：轻柔蓄力上提并弹性收缩退场，无缝把动能交给弹起的歌词行
        double exitAlpha = 1.0;
        double exitScale = 1.0;
        double exitLift = 0.0;
        if (remaining < 520.0)
        {
            double u = Math.Clamp(1.0 - remaining / 520.0, 0.0, 1.0); // 0 -> 1
            if (u < 0.35)
            {
                double p = EaseUnit(u / 0.35);
                exitScale = 1.0 + 0.12 * p;
                exitLift = -2.8 * p;
            }
            else
            {
                double p = EaseUnit((u - 0.35) / 0.65);
                exitScale = 1.12 - 0.72 * p;
                exitAlpha = 1.0 - p;
                exitLift = -2.8 - 4.0 * p;
            }
        }

        // 整体轻柔呼吸漂浮 + 跟随音频节拍轻微呼应
        double baseWave = Math.Sin(elapsed * (Math.PI * 2.0 / 2100.0));
        double beatLift = _beatEnvelope * 1.4;
        BreathOffset.X = anchor.X;
        BreathOffset.Y = anchor.Y - 1.6 * baseWave + exitLift - beatLift;
        BreathDots.Visibility = Visibility.Visible;
        BreathDots.Opacity = Math.Clamp(enterAlpha * exitAlpha, 0.0, 1.0);
        double groupScale = enterScale * exitScale;
        BreathScale.ScaleX = BreathScale.ScaleY = groupScale;

        // 三颗圆点错相波动（流动波浪感）+ 随间奏进度依次饱满点亮
        double phase = elapsed * (Math.PI * 2.0 / 1750.0);
        for (int i = 0; i < 3; i++)
        {
            var dot = BreathDots.Children[i];
            ScaleTransform zoom;
            TranslateTransform shift;
            if (dot.RenderTransform is TransformGroup tg && tg.Children.Count == 2 &&
                tg.Children[0] is ScaleTransform s && tg.Children[1] is TranslateTransform tr && !tg.IsFrozen)
            {
                zoom = s;
                shift = tr;
            }
            else
            {
                zoom = new ScaleTransform(1, 1);
                shift = new TranslateTransform(0, 0);
                var g = new TransformGroup();
                g.Children.Add(zoom);
                g.Children.Add(shift);
                dot.RenderTransform = g;
            }

            // 错相柔和起伏（从左到右传递的呼吸涟漪）
            double ripple = Math.Sin(phase - i * 0.72);
            // 进度平滑点亮（三段略微交叠，避免死板机械切段）
            double segStart = i * 0.28;
            double lit = EaseUnit((progress - segStart) / 0.36);

            dot.Opacity = Math.Clamp(0.24 + 0.72 * lit + 0.08 * ripple, 0.18, 1.0);
            double sVal = 0.80 + 0.24 * lit + 0.065 * ripple + _beatPunch * 0.06;
            zoom.ScaleX = zoom.ScaleY = sVal;
            shift.Y = -2.2 * ripple - 1.1 * lit;
        }
    }

    private sealed class Syllable
    {
        private readonly Run? _run;
        private readonly TextBlock? _label;
        private readonly TranslateTransform? _lift;
        private readonly Brush? _halo;

        public Syllable(TextBlock parent, LyricWord word, bool timed)
        {
            if (!timed || word.Duration.TotalMilliseconds < 700 || string.IsNullOrWhiteSpace(word.Text))
            {
                _run=new Run(word.Text){ Foreground=WordHighlightBrushes[0] };
                parent.Inlines.Add(_run);
                return;
            }
            _lift=new TranslateTransform();
            _halo=new RadialGradientBrush(Color.FromArgb(88,255,255,255),Colors.Transparent){Opacity=0};
            _label=new TextBlock
            {
                Text=word.Text, FontFamily=parent.FontFamily, FontSize=parent.FontSize,
                FontWeight=parent.FontWeight, Foreground=WordHighlightBrushes[0],
                RenderTransform=_lift, Background=_halo, IsHitTestVisible=false,
                LineHeight=double.NaN
            };
            parent.Inlines.Add(new InlineUIContainer(_label){BaselineAlignment=BaselineAlignment.Baseline});
        }

        public void Paint(int step)
        {
            if (_run != null) { _run.Foreground=WordHighlightBrushes[step]; return; }
            if (_label==null || _lift==null || _halo==null) return;
            _label.Foreground=WordHighlightBrushes[step];
            double t=step/(WordHighlightBrushes.Length-1.0);
            double lift=EaseUnit(t/.35)*EaseUnit((1-t)/.40);
            _lift.Y = step == WordHighlightBrushes.Length-1 ? 0 : -2.15*lift + .12*Math.Sin(Math.PI*EaseUnit((t-.88)/.12));
            _halo.Opacity=lift;
        }
    }

    private static Brush[] CreateWordHighlightBrushes()
    {
        var brushes=new Brush[97];
        var dim=Color.FromArgb(88,255,255,255);
        for(int i=0;i<brushes.Length;i++)
        {
            double t=i/(brushes.Length-1.0);
            Brush b;
            if(i==0 || i==brushes.Length-1) b=new SolidColorBrush(i==0?dim:Colors.White);
            else
            {
                double edge=1.44*t-.22;
                var gradient=new LinearGradientBrush{StartPoint=new Point(0,.5),EndPoint=new Point(1,.5)};
                gradient.GradientStops.Add(new GradientStop(Colors.White,edge-.22));
                gradient.GradientStops.Add(new GradientStop(dim,edge+.22));
                b=gradient;
            }
            b.Freeze();
            brushes[i]=b;
        }
        return brushes;
    }
}
