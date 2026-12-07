using System.Text;

namespace Libation.Mobile.Core;

/// <summary>What a magnet link tells us before any network traffic: the info hash and an optional name.</summary>
public sealed record TorrentLink(string InfoHash, string? Name, IReadOnlyList<string> Trackers, long? ExactLength = null);

public static class TorrentMagnet
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>Accepts "magnet:?xt=urn:btih:&lt;40 hex or 32 base32&gt;&amp;dn=…&amp;tr=…". Anything else is rejected.</summary>
    public static bool TryParse(string? text, out TorrentLink? link)
    {
        link = null;
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value) || !value.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return false;

        string? hash = null, name = null;
        long? length = null;
        var trackers = new List<string>();
        foreach (var part in value[8..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].ToLowerInvariant();
            var data = Decode(part[(eq + 1)..]);
            switch (key)
            {
                case "xt" when data.StartsWith("urn:btih:", StringComparison.OrdinalIgnoreCase) && hash is null:
                    hash = NormalizeHash(data[9..]);
                    break;
                case "dn" when name is null && !string.IsNullOrWhiteSpace(data):
                    name = data.Trim();
                    break;
                case "xl" when length is null && long.TryParse(data, out var xl) && xl > 0:
                    length = xl;
                    break;
                case "tr" when !string.IsNullOrWhiteSpace(data):
                    trackers.Add(data.Trim());
                    break;
            }
        }
        if (hash is null) return false;
        link = new TorrentLink(hash, name, trackers, length);
        return true;
    }

    private static string Decode(string value)
    {
        try { return Uri.UnescapeDataString(value.Replace('+', ' ')); }
        catch (UriFormatException) { return value; }
    }

    private static string? NormalizeHash(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 40 && raw.All(Uri.IsHexDigit)) return raw.ToLowerInvariant();
        if (raw.Length != 32) return null;
        var bits = 0;
        var buffer = 0;
        var bytes = new List<byte>(20);
        foreach (var ch in raw.ToUpperInvariant())
        {
            var index = Base32Alphabet.IndexOf(ch);
            if (index < 0) return null;
            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)((buffer >> bits) & 0xFF));
            }
        }
        return bytes.Count == 20 ? Convert.ToHexString(bytes.ToArray()).ToLowerInvariant() : null;
    }
}
