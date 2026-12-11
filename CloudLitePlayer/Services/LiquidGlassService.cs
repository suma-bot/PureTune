using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// 阶段 1 液态毛玻璃离屏快照渲染引擎（全 float 浮点管线 + 量化前三角分布抖动 + 零实时 BlurEffect）：
/// 仅在切歌 / 切换主题 / 切换玻璃强度时于后台线程生成 480×270 三档预烘焙模糊快照，
/// 全程在 float 浮点空间完成模糊、提饱和度、亮度钳位与双线性上采样，写回 8-bit Bgra32 前注入 ±0.75/255
/// 三角分布抖动（Triangular Dithering）并四舍五入，彻底根除暗部“年轮状”色带断层，全部 Freeze() 后移交 UI 线程。
/// </summary>
public sealed class LiquidGlassSnapshots
{
    /// <summary>小控件档（等效 12–20px 模糊，底栏略提亮度，供底栏 / 搜索框使用）。</summary>
    public required BitmapSource SmallControl { get; init; }

    /// <summary>大面板档（等效 24–30px 模糊，供侧边栏 / 折叠窄栏 / 队列抽屉 / 设置弹窗使用）。</summary>
    public required BitmapSource Panel { get; init; }

    /// <summary>大表面档（等效 40–46px 模糊，供主窗口底层大面积环境光使用）。</summary>
    public required BitmapSource Surface { get; init; }
}

public static class LiquidGlassService
{
    public const int SnapshotWidth = 480;
    public const int SnapshotHeight = 270;

    /// <summary>
    /// 后台线程安全调用：全浮点空间生成 3 档已 Freeze() 的 480×270 液态毛玻璃环境光快照。
    /// </summary>
    public static LiquidGlassSnapshots? GenerateSnapshots(
        BitmapSource? coverSource,
        AmbientPalette palette,
        bool isLightTheme,
        string intensity)
    {
        if (string.Equals(intensity, "Off", StringComparison.OrdinalIgnoreCase))
            return null;

        bool isStrong = string.Equals(intensity, "High", StringComparison.OrdinalIgnoreCase)
            || string.Equals(intensity, "Strong", StringComparison.OrdinalIgnoreCase);

        // 全浮点工作缓冲：240×135×3 (R, G, B in [0..1])，中间零 byte 截断
        const int w = 240;
        const int h = 135;
        var baseFloat = new float[w * h * 3];

        if (coverSource != null && coverSource.PixelWidth > 0 && coverSource.PixelHeight > 0)
        {
            BuildAmbientBaseFromCoverFloat(coverSource, palette, baseFloat, w, h);
        }
        else
        {
            BuildAmbientBaseFromPaletteFloat(palette, baseFloat, w, h);
        }

        // 三档全浮点 3-pass 盒模糊（无中间整数截断，梯度绝对平滑）：
        var smallWork = (float[])baseFloat.Clone();
        BoxBlur3PassFloat(smallWork, w, h, radius: 3);

        var panelWork = (float[])smallWork.Clone();
        BoxBlur3PassFloat(panelWork, w, h, radius: 5);

        var surfaceWork = (float[])panelWork.Clone();
        BoxBlur3PassFloat(surfaceWork, w, h, radius: 8);

        float satSmall = isLightTheme ? (isStrong ? 1.65f : 1.48f) : (isStrong ? 1.38f : 1.24f);
        float satPanel = isLightTheme ? (isStrong ? 1.62f : 1.46f) : (isStrong ? 1.32f : 1.18f);
        float satSurface = isLightTheme ? (isStrong ? 1.56f : 1.40f) : (isStrong ? 1.36f : 1.22f);

        var smallBmp = UpscaleGradeAndDither(smallWork, w, h, isLightTheme, satSmall, maxLumDark: 0.45f, brightnessBoost: isLightTheme ? 0.04f : 0.06f, isStrong, ditherSeed: 101u);
        var panelBmp = UpscaleGradeAndDither(panelWork, w, h, isLightTheme, satPanel, maxLumDark: 0.42f, brightnessBoost: 0.0f, isStrong, ditherSeed: 202u);
        var surfaceBmp = UpscaleGradeAndDither(surfaceWork, w, h, isLightTheme, satSurface, maxLumDark: 0.36f, brightnessBoost: isLightTheme ? 0.06f : -0.02f, isStrong, ditherSeed: 303u);

        return new LiquidGlassSnapshots
        {
            SmallControl = smallBmp,
            Panel = panelBmp,
            Surface = surfaceBmp
        };
    }

    private static void BuildAmbientBaseFromCoverFloat(
        BitmapSource source,
        AmbientPalette palette,
        float[] dstRgb,
        int w,
        int h)
    {
        int sw = Math.Max(1, source.PixelWidth);
        int sh = Math.Max(1, source.PixelHeight);
        double scale = Math.Max((double)w / sw, (double)h / sh);
        int scaledW = Math.Max(w, (int)Math.Ceiling(sw * scale));
        int scaledH = Math.Max(h, (int)Math.Ceiling(sh * scale));

        var transformed = new TransformedBitmap(source, new ScaleTransform((double)scaledW / sw, (double)scaledH / sh));
        int cropX = Math.Max(0, (scaledW - w) / 2);
        int cropY = Math.Max(0, (scaledH - h) / 2);
        var cropped = new CroppedBitmap(transformed, new Int32Rect(cropX, cropY, w, h));
        var fmt = new FormatConvertedBitmap(cropped, PixelFormats.Bgra32, null, 0);

        int stride = w * 4;
        var bgra = new byte[h * stride];
        fmt.CopyPixels(bgra, stride, 0);

        const float inv255 = 1.0f / 255.0f;
        int count = w * h;
        for (int i = 0; i < count; i++)
        {
            int bi = i * 4;
            int fi = i * 3;
            dstRgb[fi] = bgra[bi + 2] * inv255;     // R
            dstRgb[fi + 1] = bgra[bi + 1] * inv255; // G
            dstRgb[fi + 2] = bgra[bi] * inv255;     // B
        }

        BlendAmbientOrbsFloat(dstRgb, w, h, palette, orbWeight: 0.34f);
    }

    private static void BuildAmbientBaseFromPaletteFloat(
        AmbientPalette palette,
        float[] dstRgb,
        int w,
        int h)
    {
        const float inv255 = 1.0f / 255.0f;
        float br = palette.DeepBase.R * inv255;
        float bg = palette.DeepBase.G * inv255;
        float bb = palette.DeepBase.B * inv255;

        int count = w * h;
        for (int i = 0; i < count; i++)
        {
            int fi = i * 3;
            dstRgb[fi] = br;
            dstRgb[fi + 1] = bg;
            dstRgb[fi + 2] = bb;
        }
        BlendAmbientOrbsFloat(dstRgb, w, h, palette, orbWeight: 0.85f);
    }

    private static void BlendAmbientOrbsFloat(float[] buf, int w, int h, AmbientPalette p, float orbWeight)
    {
        const float inv255 = 1.0f / 255.0f;
        float p1r = p.Primary.R * inv255, p1g = p.Primary.G * inv255, p1b = p.Primary.B * inv255;
        float p2r = p.Secondary.R * inv255, p2g = p.Secondary.G * inv255, p2b = p.Secondary.B * inv255;
        float p3r = p.Accent.R * inv255, p3g = p.Accent.G * inv255, p3b = p.Accent.B * inv255;

        float invW = 1.0f / (w - 1);
        float invH = 1.0f / (h - 1);

        for (int y = 0; y < h; y++)
        {
            float ny = y * invH;
            float dy1 = ny - 0.24f;
            float dy2 = ny - 0.72f;
            float dy3 = ny - 0.86f;
            int row = y * w * 3;

            for (int x = 0; x < w; x++)
            {
                float nx = x * invW;
                float dx1 = nx - 0.16f;
                float dx2 = nx - 0.82f;
                float dx3 = nx - 0.48f;

                float w1 = MathF.Exp(-(dx1 * dx1 * 1.4f + dy1 * dy1 * 1.6f) * 2.8f);
                float w2 = MathF.Exp(-(dx2 * dx2 * 1.3f + dy2 * dy2 * 1.5f) * 2.6f);
                float w3 = MathF.Exp(-(dx3 * dx3 * 1.5f + dy3 * dy3 * 2.0f) * 3.0f);

                float wSum = MathF.Max(0.001f, w1 + w2 + w3);
                float orR = (p1r * w1 + p2r * w2 + p3r * w3) / wSum;
                float orG = (p1g * w1 + p2g * w2 + p3g * w3) / wSum;
                float orB = (p1b * w1 + p2b * w2 + p3b * w3) / wSum;
                float mix = Math.Clamp(orbWeight * MathF.Min(1.0f, (w1 + w2 + w3) * 0.72f), 0.0f, 0.85f);
                float invMix = 1.0f - mix;

                int idx = row + x * 3;
                buf[idx] = buf[idx] * invMix + orR * mix;
                buf[idx + 1] = buf[idx + 1] * invMix + orG * mix;
                buf[idx + 2] = buf[idx + 2] * invMix + orB * mix;
            }
        }
    }

    /// <summary>全浮点 3-pass 滑动窗口盒模糊（全程 float 累加与除法，彻底消除中间 8-bit 截断色带）。</summary>
    private static void BoxBlur3PassFloat(float[] buf, int w, int h, int radius)
    {
        var tmp = new float[buf.Length];
        float invDiv = 1.0f / (radius * 2 + 1);
        int rowFloats = w * 3;

        for (int pass = 0; pass < 3; pass++)
        {
            // Horizontal pass
            for (int y = 0; y < h; y++)
            {
                int row = y * rowFloats;
                float r = 0f, g = 0f, b = 0f;
                for (int k = -radius; k <= radius; k++)
                {
                    int sx = Math.Clamp(k, 0, w - 1) * 3;
                    r += buf[row + sx];
                    g += buf[row + sx + 1];
                    b += buf[row + sx + 2];
                }
                for (int x = 0; x < w; x++)
                {
                    int dst = row + x * 3;
                    tmp[dst] = r * invDiv;
                    tmp[dst + 1] = g * invDiv;
                    tmp[dst + 2] = b * invDiv;

                    int remX = Math.Clamp(x - radius, 0, w - 1) * 3;
                    int addX = Math.Clamp(x + radius + 1, 0, w - 1) * 3;
                    r += buf[row + addX] - buf[row + remX];
                    g += buf[row + addX + 1] - buf[row + remX + 1];
                    b += buf[row + addX + 2] - buf[row + remX + 2];
                }
            }

            // Vertical pass
            for (int x = 0; x < w; x++)
            {
                int col = x * 3;
                float r = 0f, g = 0f, b = 0f;
                for (int k = -radius; k <= radius; k++)
                {
                    int sy = Math.Clamp(k, 0, h - 1) * rowFloats + col;
                    r += tmp[sy];
                    g += tmp[sy + 1];
                    b += tmp[sy + 2];
                }
                for (int y = 0; y < h; y++)
                {
                    int dst = y * rowFloats + col;
                    buf[dst] = r * invDiv;
                    buf[dst + 1] = g * invDiv;
                    buf[dst + 2] = b * invDiv;

                    int remY = Math.Clamp(y - radius, 0, h - 1) * rowFloats + col;
                    int addY = Math.Clamp(y + radius + 1, 0, h - 1) * rowFloats + col;
                    r += tmp[addY] - tmp[remY];
                    g += tmp[addY + 1] - tmp[remY + 1];
                    b += tmp[addY + 2] - tmp[remY + 2];
                }
            }
        }
    }

    private static float Hash01(uint n)
    {
        n = (n ^ 61u) ^ (n >> 16);
        n *= 9u;
        n ^= n >> 4;
        n *= 0x27d4eb2du;
        n ^= n >> 15;
        return (n & 0x00FFFFFFu) * (1.0f / 16777216.0f);
    }

    private static BitmapSource UpscaleGradeAndDither(
        float[] src,
        int sw,
        int sh,
        bool isLightTheme,
        float saturation,
        float maxLumDark,
        float brightnessBoost,
        bool isStrong,
        uint ditherSeed)
    {
        const int dw = SnapshotWidth;
        const int dh = SnapshotHeight;
        int srcRowFloats = sw * 3;
        int dstStride = dw * 4;
        var outBuf = new byte[dh * dstStride];

        float scaleX = (sw - 1) / (float)(dw - 1);
        float scaleY = (sh - 1) / (float)(dh - 1);
        const float ditherAmp = 0.75f / 255.0f; // 量化前 ±0.75/255 三角分布抖动

        for (int y = 0; y < dh; y++)
        {
            float sy = y * scaleY;
            int y0 = (int)sy;
            int y1 = Math.Min(sh - 1, y0 + 1);
            float fy = sy - y0;
            int row0 = y0 * srcRowFloats;
            int row1 = y1 * srcRowFloats;
            int outRow = y * dstStride;

            for (int x = 0; x < dw; x++)
            {
                float sx = x * scaleX;
                int x0 = (int)sx;
                int x1 = Math.Min(sw - 1, x0 + 1);
                float fx = sx - x0;

                int i00 = row0 + x0 * 3;
                int i10 = row0 + x1 * 3;
                int i01 = row1 + x0 * 3;
                int i11 = row1 + x1 * 3;

                float w00 = (1.0f - fx) * (1.0f - fy);
                float w10 = fx * (1.0f - fy);
                float w01 = (1.0f - fx) * fy;
                float w11 = fx * fy;

                float r = src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11;
                float g = src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11;
                float b = src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11;

                // 浮点空间提纯饱和度
                float lum = 0.299f * r + 0.587f * g + 0.114f * b;
                r = Math.Clamp(lum + (r - lum) * saturation, 0.0f, 1.0f);
                g = Math.Clamp(lum + (g - lum) * saturation, 0.0f, 1.0f);
                b = Math.Clamp(lum + (b - lum) * saturation, 0.0f, 1.0f);

                if (isLightTheme)
                {
                    float lift = isStrong ? 0.36f : 0.46f;
                    r = Math.Clamp(lift + r * (1.0f - lift) + brightnessBoost * 0.20f, 0.0f, 1.0f);
                    g = Math.Clamp(lift + g * (1.0f - lift) + brightnessBoost * 0.20f, 0.0f, 1.0f);
                    b = Math.Clamp(lift + b * (1.0f - lift) + brightnessBoost * 0.20f, 0.0f, 1.0f);
                }
                else
                {
                    r = Math.Clamp(r + brightnessBoost, 0.0f, 1.0f);
                    g = Math.Clamp(g + brightnessBoost, 0.0f, 1.0f);
                    b = Math.Clamp(b + brightnessBoost, 0.0f, 1.0f);

                    float newLum = 0.299f * r + 0.587f * g + 0.114f * b;
                    if (newLum > maxLumDark && newLum > 0.001f)
                    {
                        float k = maxLumDark / newLum;
                        r *= k;
                        g *= k;
                        b *= k;
                    }
                }

                // 量化前三角分布抖动（TPDF: u1 + u2 - 1 ∈ [-1, 1]），按 R/G/B 独立通道施加 ±0.75/255 再四舍五入
                uint hBase = (uint)(x * 374761393 + y * 668265263) ^ (ditherSeed * 2246822519u);
                float triR = (Hash01(hBase) + Hash01(hBase ^ 0x9E3779B9u) - 1.0f) * ditherAmp;
                float triG = (Hash01(hBase + 17u) + Hash01((hBase + 17u) ^ 0x85EBCA6Bu) - 1.0f) * ditherAmp;
                float triB = (Hash01(hBase + 31u) + Hash01((hBase + 31u) ^ 0xC2B2AE35u) - 1.0f) * ditherAmp;

                int di = outRow + x * 4;
                outBuf[di] = (byte)Math.Clamp((int)MathF.Round((b + triB) * 255.0f), 0, 255);
                outBuf[di + 1] = (byte)Math.Clamp((int)MathF.Round((g + triG) * 255.0f), 0, 255);
                outBuf[di + 2] = (byte)Math.Clamp((int)MathF.Round((r + triR) * 255.0f), 0, 255);
                outBuf[di + 3] = 255;
            }
        }

        var bmp = BitmapSource.Create(dw, dh, 96, 96, PixelFormats.Bgra32, null, outBuf, dstStride);
        bmp.Freeze(); // 线程安全：冻结后再移交 UI 线程
        return bmp;
    }
}
