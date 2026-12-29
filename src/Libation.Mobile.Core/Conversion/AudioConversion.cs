namespace Libation.Mobile.Core.Conversion;

public enum ConvertFormat { M4b, Mp3, M4a, Opus, Flac, Wav }
public enum ConvertQuality { Small, Normal, High, Custom }

/// <summary>Everything that must survive a conversion. Chapters keep their start times.</summary>
public sealed record ConvertTags(
    string Title, string Author, string Narrator, string Series, string Description,
    string Genre, string ReleaseDate, string Asin,
    IReadOnlyList<AudiobookChapter> Chapters, byte[]? Cover, long TotalDurationMs);

/// <summary>One file to convert. <see cref="Tags"/> is written into the new file by the platform encoder (Opus) or by the tag writer.</summary>
public sealed record TranscodeJob(
    string SourcePath, string OutputPath, ConvertFormat Format, int BitrateKbps, bool Mono, ConvertTags Tags);

public static class AudioConversion
{
    /// <summary>Set by the Android host: decodes the source and encodes the output file.</summary>
    public static Func<TranscodeJob, IProgress<double>, CancellationToken, Task>? Transcoder { get; set; }

    /// <summary>Set by the Android host: false when the MP3 encoder library is not part of this build.</summary>
    public static Func<bool>? Mp3Available { get; set; }

    /// <summary>Set by the Android host: false when libFLAC is not part of this build.</summary>
    public static Func<bool>? FlacAvailable { get; set; }

    public static bool IsLossless(ConvertFormat f) => f is ConvertFormat.Flac or ConvertFormat.Wav;

    /// <summary>Set by the Android host: where converted files are written (private app storage).</summary>
    public static Func<string>? OutputDirectory { get; set; }

    /// <summary>Set by the Android host: true while the phone is plugged in.</summary>
    public static Func<bool>? IsCharging { get; set; }

    public static string Extension(ConvertFormat f) => f switch
    {
        ConvertFormat.M4b => ".m4b", ConvertFormat.Mp3 => ".mp3", ConvertFormat.M4a => ".m4a", ConvertFormat.Flac => ".flac", ConvertFormat.Wav => ".wav", _ => ".opus"
    };

    public static string Label(ConvertFormat f) => f switch
    {
        ConvertFormat.M4b => "M4B", ConvertFormat.Mp3 => "MP3", ConvertFormat.M4a => "M4A", ConvertFormat.Flac => "FLAC", ConvertFormat.Wav => "WAV", _ => "Opus"
    };

    public static int PresetKbps(ConvertFormat f, ConvertQuality q) => q switch
    {
        ConvertQuality.Small => 32,
        ConvertQuality.Normal => 64,
        ConvertQuality.High => f == ConvertFormat.Mp3 ? 128 : 96,
        _ => 64
    };

    public static bool PresetMono(ConvertQuality q) => q is ConvertQuality.Small or ConvertQuality.Normal;

    public static int ClampKbps(int kbps) => Math.Clamp(kbps, 16, 320);

    public static long EstimateBytes(long durationMs, int kbps) => durationMs <= 0 ? 0 : durationMs * kbps * 1000L / 8000L;

    public static string FormatSize(long bytes) => bytes <= 0 ? "–"
        : bytes < 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024):0.0} MB" : $"{bytes / (1024d * 1024 * 1024):0.00} GB";

    /// <summary>Source bitrate in kbps from size and duration; 0 when unknown.</summary>
    public static int SourceKbps(long sizeBytes, long durationMs) => sizeBytes <= 0 || durationMs <= 0 ? 0 : (int)(sizeBytes * 8 / durationMs);

    /// <summary>Format of an existing file from its name, for "Original: M4B".</summary>
    public static string SourceLabel(string? nameOrPath)
    {
        var ext = Path.GetExtension(nameOrPath ?? string.Empty).TrimStart('.').ToUpperInvariant();
        return string.IsNullOrEmpty(ext) ? "Audio" : ext;
    }

    /// <summary>Safe file stem for the converted file.</summary>
    public static string SafeName(string title)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string((title ?? string.Empty).Select(c => bad.Contains(c) ? ' ' : c).ToArray()).Trim();
        return s.Length == 0 ? "audiobook" : s.Length > 80 ? s[..80].Trim() : s;
    }
}
