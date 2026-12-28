using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace Libation.Mobile.UI;

/// <summary>Night colours are returned unchanged; in day mode the same colour is mapped to its light counterpart.</summary>
public static class ThemeMap
{
    private static readonly Dictionary<string, string> Table = new()
    {
        ["05050A"] = "F1F2F6",
        ["0B0A12"] = "FFFFFF",
        ["0D0A14"] = "FFFFFF",
        ["0F0E18"] = "F5F6FA",
        ["11101A"] = "F0F1F6",
        ["151321"] = "ECEEF4",
        ["161424"] = "ECEEF4",
        ["171021"] = "ECEEF4",
        ["171321"] = "ECEEF4",
        ["171323"] = "ECEEF4",
        ["171525"] = "ECEEF4",
        ["171526"] = "ECEEF4",
        ["1B1530"] = "ECEEF4",
        ["1B1730"] = "ECEEF4",
        ["211D35"] = "DADDE7",
        ["262338"] = "DFE1EA",
        ["292132"] = "DADDE7",
        ["302641"] = "DADDE7",
        ["302B49"] = "DADDE7",
        ["38334F"] = "DADDE7",
        ["3D3157"] = "DADDE7",
        ["49345F"] = "C4B9DC",
        ["51436F"] = "C4B9DC",
        ["8A8D9A"] = "666B7E",
        ["8E92A4"] = "666B7E",
        ["91A0AF"] = "666B7E",
        ["A68CFF"] = "6B42D6",
        ["A7A1B8"] = "666B7E",
        ["A8B8C8"] = "666B7E",
        ["B0BFCC"] = "666B7E",
        ["B9A5FF"] = "6B42D6",
        ["BBAFC8"] = "5A4A78",
        ["BDA2FF"] = "6B42D6",
        ["C7B5DC"] = "5A4A78",
        ["C9B2FF"] = "6B42D6",
        ["D3C4E8"] = "5A4A78",
        ["D7B8FF"] = "6B42D6",
        ["D7C5EA"] = "5A4A78",
        ["E4E6F0"] = "1C1E2B",
        ["E8DDF6"] = "1C1E2B",
        ["E8E3F4"] = "1C1E2B",
        ["E8EDF2"] = "1C1E2B",
        ["E9DDF6"] = "1C1E2B",
        ["F0F4F8"] = "1C1E2B",
        ["FFFFFF"] = "14161F",
    };

    public static bool IsLight => Application.Current?.ActualThemeVariant == ThemeVariant.Light;

    public static string Map(string hex)
    {
        if (!IsLight) return hex;
        var h = hex.TrimStart('#').ToUpperInvariant();
        var alpha = string.Empty;
        if (h.Length == 8) { alpha = h[..2]; h = h[2..]; }
        if (h.Length != 6) return hex;
        if (Table.TryGetValue(h, out var mapped)) return "#" + alpha + mapped;
        var r = Convert.ToInt32(h[..2], 16) / 255.0; var g = Convert.ToInt32(h[2..4], 16) / 255.0; var b = Convert.ToInt32(h[4..], 16) / 255.0;
        var max = Math.Max(r, Math.Max(g, b)); var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2; double s = 0, hue = 0;
        if (max != min)
        {
            var dd = max - min; s = l > 0.5 ? dd / (2 - max - min) : dd / (max + min);
            hue = max == r ? (g - b) / dd + (g < b ? 6 : 0) : max == g ? (b - r) / dd + 2 : (r - g) / dd + 4; hue /= 6;
        }
        if (s > 0.45 && l > 0.28 && l < 0.82) return "#" + alpha + h;
        var l2 = l < 0.5 ? 0.99 - l * 0.5 : Math.Min(1 - l, 0.42);
        var s2 = l < 0.5 ? s * 0.6 : s;
        double F(double p, double q, double t) { if (t < 0) t += 1; if (t > 1) t -= 1; return t < 1.0 / 6 ? p + (q - p) * 6 * t : t < 0.5 ? q : t < 2.0 / 3 ? p + (q - p) * (2.0 / 3 - t) * 6 : p; }
        double rr, gg, bb;
        if (s2 == 0) rr = gg = bb = l2;
        else { var q = l2 < 0.5 ? l2 * (1 + s2) : l2 + s2 - l2 * s2; var p = 2 * l2 - q; rr = F(p, q, hue + 1.0 / 3); gg = F(p, q, hue); bb = F(p, q, hue - 1.0 / 3); }
        return "#" + alpha + ((int)Math.Round(rr * 255)).ToString("X2") + ((int)Math.Round(gg * 255)).ToString("X2") + ((int)Math.Round(bb * 255)).ToString("X2");
    }

    public static Color Color(string hex) => Avalonia.Media.Color.Parse(Map(hex));
    public static IBrush Brush(string hex) => new SolidColorBrush(Color(hex));
}
