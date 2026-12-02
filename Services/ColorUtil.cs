using System;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Notch.Services;

public static class ColorUtil
{
    /// <summary>Picks a vivid accent colour from album art, brightened so it reads on black.</summary>
    public static Color Accent(BitmapSource art)
    {
        try
        {
            if (art.PixelWidth < 1 || art.PixelHeight < 1) return Colors.White;
            var small = new TransformedBitmap(art, new ScaleTransform(24.0 / art.PixelWidth, 24.0 / art.PixelHeight));
            var bgra = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var px = new byte[w * h * 4];
            bgra.CopyPixels(px, w * 4, 0);

            double r = 0, g = 0, b = 0, total = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                double B = px[i] / 255.0, G = px[i + 1] / 255.0, R = px[i + 2] / 255.0;
                double max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B));
                double sat = max - min;
                double weight = 0.03 + sat * sat * 4 * (max > 0.2 ? 1 : 0.15);
                r += R * weight; g += G * weight; b += B * weight; total += weight;
            }
            r /= total; g /= total; b /= total;

            ToHsv(r, g, b, out double hue, out double s, out double v);
            s = Math.Min(1, s * 1.25);
            v = Math.Max(v, 0.88);
            return FromHsv(hue, s, v);
        }
        catch
        {
            return Colors.White;
        }
    }

    /// <summary>
    /// Two background colours for the lyrics page, taken from opposite corners of the cover (top-left and
    /// bottom-right), favouring colourful pixels, then darkened so white text stays easy to read.
    /// </summary>
    public static (Color A, Color B) Backdrop(BitmapSource art)
    {
        try
        {
            if (art.PixelWidth < 1 || art.PixelHeight < 1) return Neutral;
            var small = new TransformedBitmap(art, new ScaleTransform(24.0 / art.PixelWidth, 24.0 / art.PixelHeight));
            var bgra = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var px = new byte[w * h * 4];
            bgra.CopyPixels(px, w * 4, 0);

            Color Region(int x0, int y0, int x1, int y1)
            {
                double r = 0, g = 0, b = 0, total = 0;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        int i = (y * w + x) * 4;
                        double B = px[i] / 255.0, G = px[i + 1] / 255.0, R = px[i + 2] / 255.0;
                        double max = Math.Max(R, Math.Max(G, B)), min = Math.Min(R, Math.Min(G, B));
                        double weight = 0.15 + (max - min) * 3;
                        r += R * weight; g += G * weight; b += B * weight; total += weight;
                    }
                ToHsv(r / total, g / total, b / total, out double hue, out double s, out double v);
                // Darken and tame saturation: rich but calm, never bright enough to fight the text.
                return FromHsv(hue, Math.Min(s * 1.25, 0.85), Math.Clamp(v * 0.68, 0.14, 0.47));
            }

            return (Region(0, 0, w * 2 / 3, h * 2 / 3), Region(w / 3, h / 3, w, h));
        }
        catch
        {
            return Neutral;
        }
    }

    public static readonly (Color A, Color B) Neutral = (Color.FromRgb(0x2A, 0x2A, 0x2C), Color.FromRgb(0x14, 0x14, 0x16));

    static void ToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        v = max;
        s = max <= 0 ? 0 : d / max;
        if (d <= 1e-6) h = 0;
        else if (max == r) h = 60 * (((g - b) / d) % 6);
        else if (max == g) h = 60 * (((b - r) / d) + 2);
        else h = 60 * (((r - g) / d) + 4);
        if (h < 0) h += 360;
    }

    static Color FromHsv(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}
