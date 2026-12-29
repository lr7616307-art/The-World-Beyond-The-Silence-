using Android.Graphics;

namespace Libation.Mobile.Android;

/// <summary>Colours for the Card notification, taken from the cover: a pale tint of it, a dark title colour and an accent.</summary>
internal readonly record struct CardPalette(int Background, int Title, int Accent)
{
    public static CardPalette From(Bitmap? cover)
    {
        // Warm beige, dark red and orange, as in the design, when there is no cover.
        var fallback = new CardPalette(Color.Rgb(236, 229, 221), Color.Rgb(122, 20, 14), Color.Rgb(190, 60, 12));
        if (cover is null) return fallback;
        try
        {
            using var small = Bitmap.CreateScaledBitmap(cover, 24, 24, true)!;
            float bestScore = 0; float bestHue = 0, bestSat = 0;
            double r = 0, g = 0, b = 0; var n = 0;
            var hsv = new float[3];
            for (var y = 0; y < 24; y++)
                for (var x = 0; x < 24; x++)
                {
                    var px = small.GetPixel(x, y);
                    r += Color.GetRedComponent(px); g += Color.GetGreenComponent(px); b += Color.GetBlueComponent(px); n++;
                    Color.ColorToHSV(new Color(px), hsv);
                    var score = hsv[1] * Math.Min(hsv[2], 1f - Math.Abs(hsv[2] - 0.55f));
                    if (score > bestScore) { bestScore = score; bestHue = hsv[0]; bestSat = hsv[1]; }
                }
            if (n == 0 || bestScore < 0.05f) return fallback;
            Color.ColorToHSV(Color.Rgb((int)(r / n), (int)(g / n), (int)(b / n)), hsv);
            var bg = Color.HSVToColor(new[] { hsv[0], Math.Min(hsv[1], 0.18f), 0.93f });
            var sat = Math.Clamp(bestSat, 0.55f, 0.95f);
            var title = Color.HSVToColor(new[] { bestHue, sat, 0.42f });
            var accent = Color.HSVToColor(new[] { (bestHue + 12f) % 360f, sat, 0.76f });
            return new CardPalette(bg, title, accent);
        }
        catch (Exception) { return fallback; }
    }
}
