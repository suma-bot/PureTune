using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// Extracts a rich, dark-friendly Apple Music-like ambient color palette from album artwork.
/// Operates on downsampled bitmaps and caches results by frozen BitmapSource identity.
/// </summary>
public static class ColorExtractor
{
    private static readonly ConditionalWeakTable<BitmapSource, AmbientPalette> PaletteCache = new();

    public static AmbientPalette Extract(BitmapSource? source)
    {
        if (source == null)
            return new AmbientPalette();

        if (source.IsFrozen && PaletteCache.TryGetValue(source, out var cached))
            return cached;

        try
        {
            // Scale down to 24x24 for ultra-fast sampling
            var scaleX = 24.0 / Math.Max(1, source.PixelWidth);
            var scaleY = 24.0 / Math.Max(1, source.PixelHeight);
            var transformed = new TransformedBitmap(source, new ScaleTransform(scaleX, scaleY));
            var formatted = new FormatConvertedBitmap(transformed, PixelFormats.Bgra32, null, 0);

            int width = formatted.PixelWidth;
            int height = formatted.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[height * stride];
            formatted.CopyPixels(pixels, stride, 0);

            // Bucket pixels into 12 hue bins weighted by saturation & pleasant brightness
            var buckets = new (double r, double g, double b, double weight)[12];
            double totalR = 0, totalG = 0, totalB = 0, totalCount = 0;

            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte b = pixels[i];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];

                totalR += r;
                totalG += g;
                totalB += b;
                totalCount++;

                RgbToHsl(r, g, b, out double h, out double s, out double l);
                if (l < 0.08 || l > 0.92)
                    continue;

                int bin = (int)(h / 30.0) % 12;
                double w = (s * 2.2 + 0.15) * (1.0 - Math.Abs(l - 0.45));
                buckets[bin].r += r * w;
                buckets[bin].g += g * w;
                buckets[bin].b += b * w;
                buckets[bin].weight += w;
            }

            var topBins = buckets
                .Select((val, idx) => (val, idx))
                .Where(x => x.val.weight > 0.1)
                .OrderByDescending(x => x.val.weight)
                .ToList();

            Color primary, secondary, accent;
            if (topBins.Count > 0)
            {
                primary = TuneForAmbient(
                    topBins[0].val.r / topBins[0].val.weight,
                    topBins[0].val.g / topBins[0].val.weight,
                    topBins[0].val.b / topBins[0].val.weight,
                    targetL: 0.34, minS: 0.42);
            }
            else
            {
                primary = TuneForAmbient(totalR / Math.Max(1, totalCount), totalG / Math.Max(1, totalCount), totalB / Math.Max(1, totalCount), 0.30, 0.30);
            }

            if (topBins.Count > 1)
            {
                // Pick a bin at least 2 hue steps away for color richness
                var second = topBins.Skip(1).FirstOrDefault(x => HueDistance(x.idx, topBins[0].idx) >= 2);
                if (second.val.weight <= 0) second = topBins[1];
                secondary = TuneForAmbient(
                    second.val.r / second.val.weight,
                    second.val.g / second.val.weight,
                    second.val.b / second.val.weight,
                    targetL: 0.28, minS: 0.38);
            }
            else
            {
                secondary = ShiftHue(primary, 35, 0.26);
            }

            if (topBins.Count > 2)
            {
                var third = topBins[2];
                accent = TuneForAmbient(
                    third.val.r / third.val.weight,
                    third.val.g / third.val.weight,
                    third.val.b / third.val.weight,
                    targetL: 0.38, minS: 0.50);
            }
            else
            {
                accent = ShiftHue(primary, -40, 0.36);
            }

            var deepBase = Color.FromRgb(
                (byte)Math.Clamp(primary.R * 0.22 + 8, 8, 36),
                (byte)Math.Clamp(primary.G * 0.22 + 8, 8, 36),
                (byte)Math.Clamp(primary.B * 0.22 + 12, 10, 42));

            var palette = new AmbientPalette
            {
                Primary = primary,
                Secondary = secondary,
                Accent = accent,
                DeepBase = deepBase
            };
            if (source.IsFrozen)
                PaletteCache.AddOrUpdate(source, palette);
            return palette;
        }
        catch
        {
            return new AmbientPalette();
        }
    }

    private static int HueDistance(int a, int b)
    {
        int d = Math.Abs(a - b);
        return Math.Min(d, 12 - d);
    }

    private static Color TuneForAmbient(double r, double g, double b, double targetL, double minS)
    {
        RgbToHsl(r, g, b, out double h, out double s, out double l);
        // Avoid muddy low-saturation grays; keep colors rich and velvety like Apple Music
        s = Math.Clamp(Math.Max(s * 1.28, minS), 0.32, 0.85);
        l = Math.Clamp(l * 0.35 + targetL * 0.65, 0.22, 0.52);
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
            (byte)Math.Clamp((r + m) * 255, 0, 255),
            (byte)Math.Clamp((g + m) * 255, 0, 255),
            (byte)Math.Clamp((b + m) * 255, 0, 255));
    }
}
