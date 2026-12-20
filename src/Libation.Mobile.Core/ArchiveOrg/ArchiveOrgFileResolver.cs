using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core.ArchiveOrg;

/// <summary>
/// Resolves audio tracks from Archive.org file metadata only. It never fetches file
/// contents and never treats archive containers or descriptive attachments as tracks.
/// </summary>
public sealed class ArchiveOrgFileResolver : IArchiveOrgFileResolver
{
    private static readonly IReadOnlyDictionary<string, string> Extensions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".mp3"] = "MP3",
            [".m4a"] = "M4A",
            [".m4b"] = "M4B",
            [".ogg"] = "OGG",
            [".flac"] = "FLAC",
            [".wav"] = "WAV"
        };

    private static readonly IReadOnlyDictionary<string, string> FormatAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["audio/mpeg"] = "MP3",
            ["audio/mp3"] = "MP3",
            ["mpeg audio"] = "MP3",
            ["mp3"] = "MP3",
            ["audio/mp4"] = "M4A",
            ["audio/x-m4a"] = "M4A",
            ["m4a"] = "M4A",
            ["m4b"] = "M4B",
            ["audio/ogg"] = "OGG",
            ["application/ogg"] = "OGG",
            ["ogg vorbis"] = "OGG",
            ["ogg"] = "OGG",
            ["audio/flac"] = "FLAC",
            ["audio/x-flac"] = "FLAC",
            ["flac"] = "FLAC",
            ["audio/wav"] = "WAV",
            ["audio/x-wav"] = "WAV",
            ["wav"] = "WAV",
            ["wave audio"] = "WAV"
        };

    private static readonly Regex TrackNumberPattern = new(
        @"(?ix)(?:^|[\s._-])(?:track|chapter|part|disc|disk)\s*0*(?<number>\d+)(?:$|[\s._-])|^0*(?<number>\d+)[\s._-]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BitratePattern = new(
        @"(?i)(?<rate>\d{2,4})\s*(?:kbps|kbit(?:/s)?|kb|k)(?![a-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VersionTokenPattern = new(
        @"(?i)(?:^|[\s._-])(?:v(?:ersion)?\s*\d+|(?:low|high)\s*(?:quality)?|(?:\d{2,4}\s*(?:kbps|kbit(?:/s)?|kb|k)))(?=$|[\s._-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public IReadOnlyList<ArchiveOrgAudioTrack> ResolveAudioTracks(ArchiveOrgItemMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.Files is null || metadata.Files.Count == 0)
            return Array.Empty<ArchiveOrgAudioTrack>();

        var candidates = new List<Candidate>();
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in metadata.Files)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Name))
                continue;

            var name = file.Name;
            var normalizedName = name.Trim();
            var extension = Path.GetExtension(normalizedName);
            // ZIP is deliberately not an audio track, even when its format metadata is vague.
            if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                continue;

            var format = DetectFormat(extension, file.Format);
            if (format is null || file.IsPrivate == true || file.IsEncrypted == true ||
                HasTrueFlag(file.AdditionalMetadata, "private", "is_private", "encrypted", "is_encrypted"))
                continue;

            var hash = FirstNonEmpty(file.Md5, file.Sha1);
            if (!string.IsNullOrWhiteSpace(hash))
            {
                if (!seenHashes.Add(hash.Trim()))
                    continue;
            }
            else if (!seenNames.Add(name))
            {
                continue;
            }

            var stem = Path.GetFileNameWithoutExtension(normalizedName);
            var title = CleanTitle(stem);
            var trackNumber = ExtractTrackNumber(stem);
            var bitrate = ExtractBitrate(stem, file.Format, file.AdditionalMetadata);
            var duration = ReadDurationMilliseconds(file.AdditionalMetadata);
            candidates.Add(new Candidate(file, name, title, format, trackNumber, bitrate, duration, NormalizeStem(stem)));
        }

        if (candidates.Count == 0)
            return Array.Empty<ArchiveOrgAudioTrack>();

        // Multiple encodings of the same normalized stem share an order; they are
        // alternatives, not additional chapters. Distinct stems remain distinct tracks.
        var alternatives = candidates
            .GroupBy(x => x.NormalizedStem, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var ordered = candidates
            .OrderBy(x => x.TrackNumber.HasValue ? 0 : 1)
            .ThenBy(x => x.TrackNumber ?? int.MaxValue)
            .ThenBy(x => x.Title, NaturalStringComparer.Instance)
            .ThenBy(x => x.FileName, NaturalStringComparer.Instance)
            .ThenBy(x => x.Format, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var orderByStem = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var nextOrder = 1;
        foreach (var candidate in ordered)
        {
            if (!orderByStem.ContainsKey(candidate.NormalizedStem))
                orderByStem[candidate.NormalizedStem] = nextOrder++;
        }

        return ordered.Select(candidate =>
        {
            var version = FirstNonEmpty(candidate.File.Version, candidate.Bitrate);
            if (alternatives[candidate.NormalizedStem] > 1 && string.IsNullOrWhiteSpace(version))
                version = candidate.Format;

            return new ArchiveOrgAudioTrack(
                FileName: candidate.FileName,
                Title: candidate.Title,
                Order: orderByStem[candidate.NormalizedStem],
                DurationMilliseconds: candidate.DurationMilliseconds,
                SizeBytes: candidate.File.SizeBytes,
                Format: candidate.Format,
                Version: version,
                Chapters: null);
        }).ToArray();
    }

    private static string? DetectFormat(string extension, string? metadataFormat)
    {
        if (Extensions.TryGetValue(extension, out var extensionFormat))
            return extensionFormat;

        if (string.IsNullOrWhiteSpace(metadataFormat))
            return null;

        var normalized = metadataFormat.Trim();
        if (FormatAliases.TryGetValue(normalized, out var alias))
            return alias;

        // Archive.org's format field is often a descriptive label rather than a MIME type.
        foreach (var pair in FormatAliases)
            if (normalized.Contains(pair.Key, StringComparison.OrdinalIgnoreCase))
                return pair.Value;

        return null;
    }

    private static string CleanTitle(string stem)
    {
        var title = TrackNumberPattern.Replace(stem, string.Empty).Trim(' ', '.', '-', '_');
        title = BitratePattern.Replace(title, string.Empty);
        title = VersionTokenPattern.Replace(title, string.Empty);
        title = Regex.Replace(title, @"[_\s.-]+", " ").Trim();
        return string.IsNullOrWhiteSpace(title) ? stem.Trim() : title;
    }

    private static string NormalizeStem(string stem)
    {
        var normalized = TrackNumberPattern.Replace(stem, string.Empty);
        normalized = BitratePattern.Replace(normalized, string.Empty);
        normalized = VersionTokenPattern.Replace(normalized, string.Empty);
        normalized = Regex.Replace(normalized, @"[\s._-]+", " ").Trim();
        return normalized.Length == 0 ? stem.Trim() : normalized;
    }

    private static int? ExtractTrackNumber(string stem)
    {
        var match = TrackNumberPattern.Match(stem);
        return match.Success && int.TryParse(match.Groups["number"].Value,
            NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    private static string? ExtractBitrate(
        string stem,
        string? format,
        IReadOnlyDictionary<string, string>? additional)
    {
        var match = BitratePattern.Match(stem);
        if (match.Success)
            return match.Groups["rate"].Value + " kbps";

        var value = GetValue(additional, "bitrate", "bit_rate", "audio_bitrate");
        if (!string.IsNullOrWhiteSpace(value))
        {
            var digits = Regex.Match(value, @"\d{2,5}");
            if (digits.Success && int.TryParse(digits.Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var rate))
                return (rate > 10000 ? rate / 1000 : rate).ToString(CultureInfo.InvariantCulture) + " kbps";
        }

        return null;
    }

    private static long? ReadDurationMilliseconds(IReadOnlyDictionary<string, string>? additional)
    {
        var value = GetValue(additional, "duration_milliseconds", "duration_ms");
        if (TryPositiveLong(value, out var milliseconds))
            return milliseconds;

        value = GetValue(additional, "duration", "length", "runtime", "duration_seconds");
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time) && time > TimeSpan.Zero)
            return (long)time.TotalMilliseconds;

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            double.IsFinite(seconds) && seconds > 0 && seconds <= long.MaxValue / 1000d)
            return (long)(seconds * 1000d);

        return null;
    }

    private static bool TryPositiveLong(string? value, out long result)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) && result > 0;

    private static bool HasTrueFlag(
        IReadOnlyDictionary<string, string>? values,
        params string[] keys)
    {
        var value = GetValue(values, keys);
        return value is not null &&
            (value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
             value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
             value.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private static string? GetValue(IReadOnlyDictionary<string, string>? values, params string[] keys)
    {
        if (values is null) return null;
        foreach (var key in keys)
            foreach (var pair in values)
                if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(pair.Value))
                    return pair.Value.Trim();
        return null;
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();

    private sealed record Candidate(
        ArchiveOrgFile File,
        string FileName,
        string Title,
        string Format,
        int? TrackNumber,
        string? Bitrate,
        long? DurationMilliseconds,
        string NormalizedStem);

    private sealed class NaturalStringComparer : IComparer<string>
    {
        public static NaturalStringComparer Instance { get; } = new();

        public int Compare(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;

            var a = 0;
            var b = 0;
            while (a < left.Length && b < right.Length)
            {
                if (char.IsDigit(left[a]) && char.IsDigit(right[b]))
                {
                    var aEnd = a;
                    var bEnd = b;
                    while (aEnd < left.Length && char.IsDigit(left[aEnd])) aEnd++;
                    while (bEnd < right.Length && char.IsDigit(right[bEnd])) bEnd++;

                    var aDigits = left.AsSpan(a, aEnd - a).TrimStart('0');
                    var bDigits = right.AsSpan(b, bEnd - b).TrimStart('0');
                    var lengthCompare = aDigits.Length.CompareTo(bDigits.Length);
                    if (lengthCompare != 0) return lengthCompare;
                    var numericCompare = aDigits.CompareTo(bDigits, StringComparison.OrdinalIgnoreCase);
                    if (numericCompare != 0) return numericCompare;
                    a = aEnd;
                    b = bEnd;
                    continue;
                }

                var charCompare = char.ToUpperInvariant(left[a]).CompareTo(char.ToUpperInvariant(right[b]));
                if (charCompare != 0) return charCompare;
                a++;
                b++;
            }

            return (left.Length - a).CompareTo(right.Length - b);
        }
    }
}
