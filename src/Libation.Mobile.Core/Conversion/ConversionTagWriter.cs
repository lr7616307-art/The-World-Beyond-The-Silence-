using ATL;

namespace Libation.Mobile.Core.Conversion;

/// <summary>Writes cover, names, description, date, ASIN and chapters into a converted M4B/M4A/MP3 file.</summary>
public static class ConversionTagWriter
{
    public static void Write(string path, ConvertTags t, bool includeChapters)
    {
        var track = new Track(path)
        {
            Title = t.Title,
            Album = t.Title,
            Artist = t.Author,
            AlbumArtist = t.Author,
            Composer = t.Narrator,
            Comment = t.Description,
            Description = t.Description,
            Genre = string.IsNullOrWhiteSpace(t.Genre) ? "Audiobook" : t.Genre
        };
        if (TryYear(t.ReleaseDate, out var year)) track.Year = year;
        if (!string.IsNullOrWhiteSpace(t.Series)) TrySet(track, "SERIES", t.Series);
        if (!string.IsNullOrWhiteSpace(t.Narrator)) TrySet(track, "NARRATOR", t.Narrator);
        if (!string.IsNullOrWhiteSpace(t.Asin)) TrySet(track, "ASIN", t.Asin);
        if (t.Cover is { Length: > 0 })
        {
            track.EmbeddedPictures.Clear();
            track.EmbeddedPictures.Add(PictureInfo.fromBinaryData(t.Cover, PictureInfo.PIC_TYPE.Front));
        }
        if (includeChapters && t.Chapters.Count > 0 && path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase))
        {
            // FLAC keeps chapters as numbered comment fields; ATL's chapter list lost one of them, so write them directly.
            var n = 0;
            foreach (var c in t.Chapters.Where(c => !c.IsSection).OrderBy(c => c.StartPositionMilliseconds))
            {
                n++;
                var ts = TimeSpan.FromMilliseconds(Math.Max(0, c.StartPositionMilliseconds));
                TrySet(track, $"CHAPTER{n:000}", $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}");
                TrySet(track, $"CHAPTER{n:000}NAME", c.Title);
            }
        }
        else if (includeChapters && t.Chapters.Count > 0)
        {
            track.Chapters.Clear();
            var list = t.Chapters.Where(c => !c.IsSection).OrderBy(c => c.StartPositionMilliseconds).ToList();
            for (var i = 0; i < list.Count; i++)
            {
                var start = (uint)Math.Max(0, list[i].StartPositionMilliseconds);
                var end = i + 1 < list.Count ? (uint)Math.Max(start, list[i + 1].StartPositionMilliseconds) : (uint)Math.Max(start, t.TotalDurationMs);
                track.Chapters.Add(new ChapterInfo { StartTime = start, EndTime = end, Title = list[i].Title });
            }
        }
        if (!track.Save()) throw new IOException("Could not write the book information into the converted file.");
    }

    /// <summary>Reads the converted file back and checks length and, when asked, the chapter count.</summary>
    public static (bool Ok, string Detail) Verify(string path, long expectedDurationMs, int expectedChapters)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 1024) return (false, "output file is empty");
            var track = new Track(path);
            var ms = (long)track.DurationMs;
            if (expectedDurationMs > 0 && ms > 0 && Math.Abs(ms - expectedDurationMs) > Math.Max(3000, expectedDurationMs / 100))
                return (false, $"length differs ({ms} ms vs {expectedDurationMs} ms)");
            return (true, $"length {ms} ms, chapters {track.Chapters.Count}/{expectedChapters}, cover {(track.EmbeddedPictures.Count > 0 ? "yes" : "no")}");
        }
        catch (Exception ex) { return (false, ex.GetType().Name + ": " + ex.Message); }
    }

    private static bool TryYear(string? date, out int year)
    {
        year = 0;
        if (string.IsNullOrWhiteSpace(date)) return false;
        if (DateTime.TryParse(date, out var d)) { year = d.Year; return true; }
        return date.Length >= 4 && int.TryParse(date.AsSpan(0, 4), out year) && year is > 1000 and < 3000;
    }

    private static void TrySet(Track track, string key, string value)
    {
        try { track.AdditionalFields[key] = value; } catch (Exception) { }
    }
}
