using System.Globalization;

namespace Libation.Mobile.Rust;

/// <summary>
/// Reads how far ffmpeg has got from the file given to its <c>-progress</c> option. ffmpeg
/// appends blocks of <c>key=value</c> lines; <c>out_time_us</c> is the media time written so far.
/// </summary>
public static class FfmpegProgressReader
{
    private const int TailBytes = 4096;

    /// <summary>Seconds of media processed so far, or null if nothing is readable yet.</summary>
    public static double? TryReadSeconds(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length == 0) return null;
            var start = Math.Max(0, length - TailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();

            double? latest = null;
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                const string us = "out_time_us=";
                const string ms = "out_time_ms="; // despite the name, ffmpeg writes microseconds here too
                var value = trimmed.StartsWith(us, StringComparison.Ordinal) ? trimmed[us.Length..]
                    : trimmed.StartsWith(ms, StringComparison.Ordinal) ? trimmed[ms.Length..]
                    : null;
                if (value is not null
                    && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micro)
                    && micro >= 0)
                    latest = micro / 1_000_000d;
            }
            return latest;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
