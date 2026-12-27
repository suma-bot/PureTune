using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace CloudLitePlayer.Effects;

/// <summary>
/// 液态玻璃 物理边缘倒角透镜折射 + 微弱 RGB 色散 WPF ShaderEffect（ps_3_0）。
/// 严格仅挂载于底层独立的 VisualBrush 背景容器上，严禁挂载于包含文字/图标/进度条的父容器。
/// </summary>
public sealed class LiquidGlassRefractionEffect : ShaderEffect
{
    private static readonly PixelShader SharedPixelShader = new()
    {
        UriSource = new Uri("pack://application:,,,/PureTune;component/Shaders/LiquidGlassRefraction.ps", UriKind.Absolute)
    };

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty(nameof(Input), typeof(LiquidGlassRefractionEffect), 0);

    public static readonly DependencyProperty ControlSizeProperty =
        DependencyProperty.Register(
            nameof(ControlSize),
            typeof(Point),
            typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(new Point(720.0, 56.0), PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(
            nameof(CornerRadius),
            typeof(double),
            typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(28.0, PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty BevelWidthProperty =
        DependencyProperty.Register(
            nameof(BevelWidth),
            typeof(double),
            typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(18.0, PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty RefractionStrengthProperty =
        DependencyProperty.Register(
            nameof(RefractionStrength),
            typeof(double),
            typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(0.052, PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty ChromaticAberrationProperty =
        DependencyProperty.Register(
            nameof(ChromaticAberration),
            typeof(double),
            typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(0.011, PixelShaderConstantCallback(4)));

    public static readonly DependencyProperty RimHighlightStrengthProperty =
        DependencyProperty.Register(nameof(RimHighlightStrength), typeof(double), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(0.38, PixelShaderConstantCallback(5)));

    public static readonly DependencyProperty VibrancyBoostProperty =
        DependencyProperty.Register(nameof(VibrancyBoost), typeof(double), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(1.14, PixelShaderConstantCallback(6)));

    public static readonly DependencyProperty MouseUvProperty =
        DependencyProperty.Register(nameof(MouseUv), typeof(Point), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(new Point(0.5, 0.5), PixelShaderConstantCallback(7)));

    public static readonly DependencyProperty HoverGlowStrengthProperty =
        DependencyProperty.Register(nameof(HoverGlowStrength), typeof(double), typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(8)));

    public LiquidGlassRefractionEffect()
    {
        PixelShader = SharedPixelShader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ControlSizeProperty);
        UpdateShaderValue(CornerRadiusProperty);
        UpdateShaderValue(BevelWidthProperty);
        UpdateShaderValue(RefractionStrengthProperty);
        UpdateShaderValue(ChromaticAberrationProperty);
        UpdateShaderValue(RimHighlightStrengthProperty);
        UpdateShaderValue(VibrancyBoostProperty);
        UpdateShaderValue(MouseUvProperty);
        UpdateShaderValue(HoverGlowStrengthProperty);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    /// <summary>控件实际像素宽高（用于保持 SDF 圆角与倒角宽度不随宽高比拉伸变形）。</summary>
    public Point ControlSize
    {
        get => (Point)GetValue(ControlSizeProperty);
        set => SetValue(ControlSizeProperty, value);
    }

    /// <summary>胶囊圆角半径（像素）。</summary>
    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    /// <summary>边缘折射倒角宽度（默认 18.0 像素）。</summary>
    public double BevelWidth
    {
        get => (double)GetValue(BevelWidthProperty);
        set => SetValue(BevelWidthProperty, value);
    }

    /// <summary>折射弯曲强度（默认 0.052）。</summary>
    public double RefractionStrength
    {
        get => (double)GetValue(RefractionStrengthProperty);
        set => SetValue(RefractionStrengthProperty, value);
    }

    /// <summary>边缘 RGB 色散强度（默认 0.011）。</summary>
    public double ChromaticAberration
    {
        get => (double)GetValue(ChromaticAberrationProperty);
        set => SetValue(ChromaticAberrationProperty, value);
    }

    public double RimHighlightStrength
    {
        get => (double)GetValue(RimHighlightStrengthProperty);
        set => SetValue(RimHighlightStrengthProperty, value);
    }

    public double VibrancyBoost
    {
        get => (double)GetValue(VibrancyBoostProperty);
        set => SetValue(VibrancyBoostProperty, value);
    }

    public Point MouseUv
    {
        get => (Point)GetValue(MouseUvProperty);
        set => SetValue(MouseUvProperty, value);
    }

    public double HoverGlowStrength
    {
        get => (double)GetValue(HoverGlowStrengthProperty);
        set => SetValue(HoverGlowStrengthProperty, value);
    }

}
