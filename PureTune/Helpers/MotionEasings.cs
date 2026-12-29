using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace CloudLitePlayer.Helpers;

/// <summary>
/// 阻尼物理弹簧缓动（参考 YesPlayMusic 3.2 Springy(bounce, ω=12)），
/// 先快后慢、末端极轻盈落位，适合全屏抽屉与大尺度卡片升起。
/// </summary>
public sealed class SpringyEasing : EasingFunctionBase
{
    public double Bounce { get; set; } = 0.035;
    public double Omega { get; set; } = 12.0;

    public SpringyEasing() { EasingMode = EasingMode.EaseIn; }

    protected override Freezable CreateInstanceCore() => new SpringyEasing { Bounce = Bounce, Omega = Omega, EasingMode = EasingMode };

    protected override double EaseInCore(double normalizedTime)
    {
        if (normalizedTime <= 0.0) return 0.0;
        if (normalizedTime >= 1.0) return 1.0;

        double w = Math.Max(1.0, Omega);
        double zeta = Math.Clamp(1.0 - Bounce, 0.25, 1.0);

        double Eval(double t)
        {
            if (zeta >= 0.9999)
                return 1.0 - Math.Exp(-w * t) * (1.0 + w * t);
            double damped = w * Math.Sqrt(1.0 - zeta * zeta);
            return 1.0 - Math.Exp(-zeta * w * t) *
                (Math.Cos(damped * t) + (zeta * w / damped) * Math.Sin(damped * t));
        }

        double end = Eval(1.0);
        return Math.Abs(end) > 1e-6 ? Eval(normalizedTime) / end : normalizedTime;
    }
}

/// <summary>
/// 标准三次贝塞尔缓动（支持精确匹配 CubicBezier(x1, y1, x2, y2)）。
/// </summary>
public sealed class CubicBezierEasing : EasingFunctionBase
{
    internal static CubicBezierEasing CreatePaneCurve()
    {
        var curve = new CubicBezierEasing { X1 = 0.1, Y1 = 0.9, X2 = 0.2, Y2 = 1 };
        curve.Freeze();
        return curve;
    }

    public double X1 { get; set; } = 0.325;
    public double Y1 { get; set; } = 0.81;
    public double X2 { get; set; } = 0.45;
    public double Y2 { get; set; } = 0.945;

    public CubicBezierEasing() { EasingMode = EasingMode.EaseIn; }

    protected override Freezable CreateInstanceCore() => new CubicBezierEasing { X1 = X1, Y1 = Y1, X2 = X2, Y2 = Y2, EasingMode = EasingMode };

    protected override double EaseInCore(double normalizedTime)
    {
        if (normalizedTime <= 0.0) return 0.0;
        if (normalizedTime >= 1.0) return 1.0;

        double u = normalizedTime;
        for (int i = 0; i < 6; i++)
        {
            double x = Sample(u, X1, X2) - normalizedTime;
            if (Math.Abs(x) < 1e-6) break;
            double dx = SampleDerivative(u, X1, X2);
            if (Math.Abs(dx) < 1e-6) break;
            u = Math.Clamp(u - x / dx, 0.0, 1.0);
        }
        return Sample(u, Y1, Y2);
    }

    private static double Sample(double t, double p1, double p2)
    {
        double mt = 1.0 - t;
        return 3.0 * mt * mt * t * p1 + 3.0 * mt * t * t * p2 + t * t * t;
    }

    private static double SampleDerivative(double t, double p1, double p2)
    {
        double mt = 1.0 - t;
        return 3.0 * mt * mt * p1 + 6.0 * mt * t * (p2 - p1) + 3.0 * t * t * (1.0 - p2);
    }
}
