using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace CloudLitePlayer.Effects;

/// <summary>
/// 阶段 3：Apple Liquid Glass 物理边缘倒角透镜折射 + 微弱 RGB 色散 WPF ShaderEffect（ps_3_0）。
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
            new UIPropertyMetadata(14.0, PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty RefractionStrengthProperty =
        DependencyProperty.Register(
            nameof(RefractionStrength),
            typeof(double),
            typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(0.035, PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty ChromaticAberrationProperty =
        DependencyProperty.Register(
            nameof(ChromaticAberration),
            typeof(double),
            typeof(LiquidGlassRefractionEffect),
            new UIPropertyMetadata(0.008, PixelShaderConstantCallback(4)));

    public LiquidGlassRefractionEffect()
    {
        PixelShader = SharedPixelShader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ControlSizeProperty);
        UpdateShaderValue(CornerRadiusProperty);
        UpdateShaderValue(BevelWidthProperty);
        UpdateShaderValue(RefractionStrengthProperty);
        UpdateShaderValue(ChromaticAberrationProperty);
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

    /// <summary>边缘折射倒角宽度（默认 14.0 像素）。</summary>
    public double BevelWidth
    {
        get => (double)GetValue(BevelWidthProperty);
        set => SetValue(BevelWidthProperty, value);
    }

    /// <summary>折射弯曲强度（默认 0.035）。</summary>
    public double RefractionStrength
    {
        get => (double)GetValue(RefractionStrengthProperty);
        set => SetValue(RefractionStrengthProperty, value);
    }

    /// <summary>边缘 RGB 色散强度（默认 0.008）。</summary>
    public double ChromaticAberration
    {
        get => (double)GetValue(ChromaticAberrationProperty);
        set => SetValue(ChromaticAberrationProperty, value);
    }
}
