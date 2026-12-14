using System.Text.Json.Serialization;

namespace Libation.Mobile.Core;

/// <summary>One audio file of a multi-file audiobook, in playback order.</summary>
public sealed record AudioTrack(string Path, long DurationMilliseconds, string Title = "")
{
    [JsonIgnore]
    public long SafeDuration => Math.Max(0, DurationMilliseconds);
}

/// <summary>
/// Pure maths for a book made of several tracks. The player and the UI keep using one
/// continuous book position; this maps it to (track, offset) and back.
/// </summary>
public static class AudioTrackTimeline
{
    public static long TotalDuration(IReadOnlyList<AudioTrack> tracks)
        => tracks.Sum(t => t.SafeDuration);

    /// <summary>Start of each track on the book timeline.</summary>
    public static long[] Starts(IReadOnlyList<AudioTrack> tracks)
    {
        var starts = new long[tracks.Count];
        long sum = 0;
        for (var i = 0; i < tracks.Count; i++) { starts[i] = sum; sum += tracks[i].SafeDuration; }
        return starts;
    }

    /// <summary>Maps a book position to a track index and offset inside it. Out-of-range values are clamped.</summary>
    public static (int Index, long OffsetMilliseconds) Locate(IReadOnlyList<AudioTrack> tracks, long positionMilliseconds)
    {
        if (tracks.Count == 0) return (0, 0);
        var position = Math.Max(0, positionMilliseconds);
        if (position == 0) return (0, 0); // a book that has not been started always begins with its first file
        long start = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            var length = tracks[i].SafeDuration;
            var isLast = i == tracks.Count - 1;
            // A track of unknown length (0) can only be the last stop, otherwise skipping it would be wrong.
            if (isLast || (length > 0 && position < start + length))
                return (i, Math.Max(0, position - start));
            start += length;
        }
        return (tracks.Count - 1, 0);
    }

    public static long ToBookPosition(IReadOnlyList<AudioTrack> tracks, int index, long offsetMilliseconds)
    {
        if (tracks.Count == 0) return Math.Max(0, offsetMilliseconds);
        index = Math.Clamp(index, 0, tracks.Count - 1);
        long start = 0;
        for (var i = 0; i < index; i++) start += tracks[i].SafeDuration;
        return start + Math.Max(0, offsetMilliseconds);
    }

    /// <summary>One chapter per track, used when the files carry no chapter markers of their own.</summary>
    public static IReadOnlyList<AudiobookChapter> ChaptersFromTracks(IReadOnlyList<AudioTrack> tracks)
    {
        var starts = Starts(tracks);
        var result = new List<AudiobookChapter>(tracks.Count);
        for (var i = 0; i < tracks.Count; i++)
        {
            var title = string.IsNullOrWhiteSpace(tracks[i].Title) ? $"Part {i + 1}" : tracks[i].Title.Trim();
            result.Add(new AudiobookChapter(title, starts[i]));
        }
        return result;
    }

    /// <summary>Natural file-name order: "2" before "10", case-insensitive.</summary>
    public static IReadOnlyList<T> NaturalOrder<T>(IEnumerable<T> items, Func<T, string> name)
        => items.OrderBy(name, NaturalComparer.Instance).ToList();

    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            x ??= string.Empty; y ??= string.Empty;
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
                {
                    var si = i; var sj = j;
                    while (i < x.Length && char.IsDigit(x[i])) i++;
                    while (j < y.Length && char.IsDigit(y[j])) j++;
                    var a = x.AsSpan(si, i - si).TrimStart('0');
                    var b = y.AsSpan(sj, j - sj).TrimStart('0');
                    if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                    var c = a.CompareTo(b, StringComparison.Ordinal);
                    if (c != 0) return c;
                }
                else
                {
                    var c = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                    if (c != 0) return c;
                    i++; j++;
                }
            }
            return (x.Length - i).CompareTo(y.Length - j);
        }
    }
}
