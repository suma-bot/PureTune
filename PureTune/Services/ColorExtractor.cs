using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// Extracts a clean, high-chroma editorial tone and matching ambient palette from album artwork.
/// Algorithm: 48x48 downsample -> 4096 4-bit RGB buckets -> chroma^2 weighted winner with extreme-lightness
/// penalty -> +-18 deg hue-cluster averaging -> editorial HSL(H, min(S, 0.72), L=0.30) tone mapping.
/// Runs in &lt; 2ms with minimal memory allocation.
/// </summary>
public static class ColorExtractor
{
    private const int ToneSide = 48;
    private static readonly Color PlainEditorialTone = Color.FromRgb(28, 28, 32);

    private struct ColorBucket
    {
        public int Count;
        public long SumR;
        public long SumG;
        public long SumB;

        public void Add(byte r, byte g, byte b)
        {
            Count++;
            SumR += r;
            SumG += g;
            SumB += b;
        }

        public readonly (double r, double g, double b) AverageRgb255()
        {
            if (Count <= 0) return (28, 28, 32);
            double inv = 1.0 / Count;
            return (SumR * inv, SumG * inv, SumB * inv);
        }
    }

    public static AmbientPalette Extract(BitmapSource? source)
    {
        if (source == null)
            return new AmbientPalette();

        try
        {
            var scaleX = (double)ToneSide / Math.Max(1, source.PixelWidth);
            var scaleY = (double)ToneSide / Math.Max(1, source.PixelHeight);
            var transformed = new TransformedBitmap(source, new ScaleTransform(scaleX, scaleY));
            var formatted = new FormatConvertedBitmap(transformed, PixelFormats.Bgra32, null, 0);

            int width = formatted.PixelWidth;
            int height = formatted.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[height * stride];
            formatted.CopyPixels(pixels, stride, 0);

            var buckets = new ColorBucket[4096];
            ColorBucket all = default;

            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte a = pixels[i + 3];
                if (a < 128)
                    continue;

                byte b = pixels[i];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];

                all.Add(r, g, b);
                int idx = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                buckets[idx].Add(r, g, b);
            }

            if (all.Count == 0)
                return new AmbientPalette();

            int colorfulPixels = 0;
            int bestIdx = -1;
            double bestScore = -1.0;

            for (int idx = 0; idx < buckets.Length; idx++)
            {
                ref readonly var bk = ref buckets[idx];
                if (bk.Count == 0)
                    continue;

                var (r255, g255, b255) = bk.AverageRgb255();
                double r = r255 / 255.0;
                double g = g255 / 255.0;
                double b = b255 / 255.0;
                double max = Math.Max(r, Math.Max(g, b));
                double min = Math.Min(r, Math.Min(g, b));
                double chroma = max - min;
                double lightness = (max + min) * 0.5;

                if (chroma > 0.16)
                    colorfulPixels += bk.Count;

                // Chroma-squared weighting lets vivid artwork colors beat large white/gray/black areas.
                double weight = 0.01 + chroma * chroma;
                if (lightness < 0.12 || lightness > 0.92)
                    weight *= 0.15;

                double score = bk.Count * weight;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = idx;
                }
            }

            (double r, double g, double b) dominantRgb;
            bool isColorful = bestIdx >= 0 && colorfulPixels * 25 >= all.Count;

            if (!isColorful)
            {
                dominantRgb = all.AverageRgb255();
            }
            else
            {
                var winAvg = buckets[bestIdx].AverageRgb255();
                RgbToHsl(winAvg.r, winAvg.g, winAvg.b, out double winHue, out _, out _);

                ColorBucket cluster = default;
                for (int idx = 0; idx < buckets.Length; idx++)
                {
                    ref readonly var bk = ref buckets[idx];
                    if (bk.Count == 0)
                        continue;

                    var (r255, g255, b255) = bk.AverageRgb255();
                    RgbToHsl(r255, g255, b255, out double h, out double s, out double l);
                    if (s < 0.20 || l < 0.12 || l > 0.92)
                        continue;

                    if (HueDistanceDeg(h, winHue) <= 18.0)
                    {
                        cluster.Count += bk.Count;
                        cluster.SumR += bk.SumR;
                        cluster.SumG += bk.SumG;
                        cluster.SumB += bk.SumB;
                    }
                }

                dominantRgb = cluster.Count > 0 ? cluster.AverageRgb255() : winAvg;
            }

            RgbToHsl(dominantRgb.r, dominantRgb.g, dominantRgb.b, out double domH, out double domS, out _);
            double domChroma = (Math.Max(dominantRgb.r, Math.Max(dominantRgb.g, dominantRgb.b))
                              - Math.Min(dominantRgb.r, Math.Min(dominantRgb.g, dominantRgb.b))) / 255.0;
            var overallAvg = all.AverageRgb255();
            RgbToHsl(overallAvg.r, overallAvg.g, overallAvg.b, out _, out _, out double overallL);

            // Monochrome guard: HSL saturation explodes near pure black/white (e.g. RGB(0,0,3) -> S=1.0, H=240 deg blue),
            // so also check absolute RGB chroma and overall colorfulness before extracting a chromatic hue.
            bool isMonochrome = domS <= 0.12 || domChroma <= 0.065 || (!isColorful && domChroma <= 0.095);

            Color editorialTone;
            Color primary;
            Color secondary;
            Color accent;
            Color deepBase;

            if (isMonochrome)
            {
                bool veryDarkCover = overallL < 0.14;
                editorialTone = veryDarkCover ? Color.FromRgb(28, 28, 32) : HslToRgb(0, 0, 0.20);
                primary = veryDarkCover ? Color.FromRgb(38, 38, 42) : HslToRgb(0, 0, 0.26);
                secondary = veryDarkCover ? Color.FromRgb(30, 30, 34) : HslToRgb(0, 0, 0.22);
                accent = veryDarkCover ? Color.FromRgb(56, 56, 62) : HslToRgb(0, 0, 0.30);
                deepBase = veryDarkCover ? Color.FromRgb(18, 18, 20) : PlainEditorialTone;
            }
            else
            {
                // Matte cinema editorial tone: cap saturation at 0.56 so vivid covers stay warm & refined instead of neon
                editorialTone = HslToRgb(domH, Math.Min(domS, 0.56), 0.30);
                primary = HslToRgb(domH, Math.Clamp(domS, 0.34, 0.68), 0.34);

                // Find secondary & accent hue clusters from the same quantized buckets for rich diffuse modes.
                var secondaryRgb = FindDistinctHueCluster(buckets, domH, minHueSepDeg: 42.0);
                secondary = secondaryRgb.HasValue
                    ? TuneForAmbient(secondaryRgb.Value.r, secondaryRgb.Value.g, secondaryRgb.Value.b, targetL: 0.28, minS: 0.34)
                    : ShiftHue(primary, 32, 0.27);

                RgbToHsl(secondary.R, secondary.G, secondary.B, out double secH, out _, out _);
                var accentRgb = FindDistinctHueCluster(buckets, domH, minHueSepDeg: 42.0, avoidHue2: secH, minHueSep2Deg: 32.0);
                accent = accentRgb.HasValue
                    ? TuneForAmbient(accentRgb.Value.r, accentRgb.Value.g, accentRgb.Value.b, targetL: 0.36, minS: 0.42)
                    : ShiftHue(primary, -36, 0.34);

                deepBase = HslToRgb(domH, Math.Min(domS * 0.52, 0.40), 0.11);
            }

            return new AmbientPalette
            {
                Primary = primary,
                Secondary = secondary,
                Accent = accent,
                DeepBase = deepBase,
                EditorialTone = editorialTone
            };
        }
        catch
        {
            return new AmbientPalette();
        }
    }

    private static (double r, double g, double b)? FindDistinctHueCluster(
        ColorBucket[] buckets,
        double avoidHue1,
        double minHueSepDeg,
        double? avoidHue2 = null,
        double minHueSep2Deg = 32.0)
    {
        int bestIdx = -1;
        double bestScore = -1.0;

        for (int idx = 0; idx < buckets.Length; idx++)
        {
            ref readonly var bk = ref buckets[idx];
            if (bk.Count == 0)
                continue;

            var (r255, g255, b255) = bk.AverageRgb255();
            RgbToHsl(r255, g255, b255, out double h, out double s, out double l);
            if (s < 0.22 || l < 0.12 || l > 0.90)
                continue;
            if (HueDistanceDeg(h, avoidHue1) < minHueSepDeg)
                continue;
            if (avoidHue2.HasValue && HueDistanceDeg(h, avoidHue2.Value) < minHueSep2Deg)
                continue;

            double r = r255 / 255.0, g = g255 / 255.0, b = b255 / 255.0;
            double chroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
            double score = bk.Count * (0.01 + chroma * chroma);
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = idx;
            }
        }

        if (bestIdx < 0)
            return null;

        var winAvg = buckets[bestIdx].AverageRgb255();
        RgbToHsl(winAvg.r, winAvg.g, winAvg.b, out double winHue, out _, out _);

        ColorBucket cluster = default;
        for (int idx = 0; idx < buckets.Length; idx++)
        {
            ref readonly var bk = ref buckets[idx];
            if (bk.Count == 0)
                continue;

            var (r255, g255, b255) = bk.AverageRgb255();
            RgbToHsl(r255, g255, b255, out double h, out double s, out double l);
            if (s < 0.20 || l < 0.12 || l > 0.92)
                continue;
            if (HueDistanceDeg(h, winHue) <= 18.0)
            {
                cluster.Count += bk.Count;
                cluster.SumR += bk.SumR;
                cluster.SumG += bk.SumG;
                cluster.SumB += bk.SumB;
            }
        }

        return cluster.Count > 0 ? cluster.AverageRgb255() : winAvg;
    }

    private static double HueDistanceDeg(double a, double b)
    {
        double d = Math.Abs(a - b) % 360.0;
        return d > 180.0 ? 360.0 - d : d;
    }

    private static Color TuneForAmbient(double r, double g, double b, double targetL, double minS)
    {
        RgbToHsl(r, g, b, out double h, out double s, out double l);
        s = Math.Clamp(Math.Max(s * 1.15, minS), 0.30, 0.78);
        l = Math.Clamp(l * 0.30 + targetL * 0.70, 0.22, 0.44);
        return HslToRgb(h, s, l);
    }

    private static Color ShiftHue(Color c, double deltaDeg, double targetL)
    {
        RgbToHsl(c.R, c.G, c.B, out double h, out double s, out _);
        h = (h + deltaDeg + 360) % 360;
        return HslToRgb(h, Math.Clamp(s, 0.30, 0.72), targetL);
    }

    private static void RgbToHsl(double r, double g, double b, out double h, out double s, out double l)
    {
        r /= 255.0; g /= 255.0; b /= 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2.0;

        if (Math.Abs(max - min) < 0.0001)
        {
            h = 0; s = 0;
            return;
        }

        double d = max - min;
        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        h *= 60.0;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = l - c / 2.0;
        double r = 0, g = 0, b = 0;

        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255), 0, 255));
    }
}
