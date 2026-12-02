using System.Text.RegularExpressions;

namespace Libation.Mobile.Rust;

public sealed record DecryptOptions(
    string InputPath,
    string OutputPath,
    string? AaxcKey,
    string? AaxcIv,
    string? ActivationBytes,
    string? CoverPath,
    string? ProgressPath,
    AudiobookMetadata Metadata);

/// <summary>
/// Builds the ffmpeg arguments LibriSync uses to turn an encrypted Audible file into an M4B:
/// the audio stream is copied (never re-encoded) while Audible's key unlocks it, and the
/// metadata and cover art are attached. Arguments are returned as a list, so metadata text
/// needs no escaping.
/// </summary>
public static partial class FfmpegCommandBuilder
{
    public static IReadOnlyList<string> BuildDecrypt(DecryptOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.InputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OutputPath);

        var args = new List<string> { "-y", "-nostdin", "-threads", "1" };

        if (!string.IsNullOrEmpty(options.ActivationBytes))
        {
            if (!ActivationBytesPattern().IsMatch(options.ActivationBytes))
                throw new ArgumentException("Activation bytes must be 8 hexadecimal characters.", nameof(options));
            args.AddRange(["-activation_bytes", options.ActivationBytes]);
        }
        else
        {
            if (string.IsNullOrEmpty(options.AaxcKey) || string.IsNullOrEmpty(options.AaxcIv))
                throw new ArgumentException("An AAXC key and IV, or activation bytes, are required.", nameof(options));
            if (!KeyPattern().IsMatch(options.AaxcKey) || !KeyPattern().IsMatch(options.AaxcIv))
                throw new ArgumentException("The AAXC key and IV must each be 32 hexadecimal characters.", nameof(options));
            args.AddRange(["-audible_key", options.AaxcKey, "-audible_iv", options.AaxcIv]);
        }

        args.AddRange(["-i", options.InputPath]);

        var hasCover = !string.IsNullOrEmpty(options.CoverPath);
        if (hasCover) args.AddRange(["-i", options.CoverPath!]);

        var meta = options.Metadata;
        AddTag(args, "title", meta.Title);
        AddTag(args, "artist", meta.Authors);
        AddTag(args, "album_artist", meta.Authors);
        AddTag(args, "composer", meta.Narrators);
        AddTag(args, "album", string.IsNullOrWhiteSpace(meta.Series) ? meta.Title : meta.Series);
        AddTag(args, "comment", meta.Description);
        AddTag(args, "grouping", meta.Asin);
        AddTag(args, "genre", "Audiobook");

        args.AddRange(["-map", "0:a"]);
        if (hasCover)
            args.AddRange(["-map", "1", "-disposition:v:0", "attached_pic", "-c:v", "mjpeg"]);
        else
            args.Add("-vn");

        args.AddRange(["-c:a", "copy"]);

        if (!string.IsNullOrEmpty(options.ProgressPath))
            args.AddRange(["-nostats", "-progress", options.ProgressPath]);

        args.Add(options.OutputPath);
        return args;
    }

    /// <summary>Decodes the whole file to nowhere; any message ffmpeg prints means corruption.</summary>
    public static IReadOnlyList<string> BuildValidate(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Decoding the first minute is enough to catch a wrong key; a full decode of a long book on a
        // phone takes minutes and shows no progress.
        return ["-v", "error", "-nostdin", "-threads", "1", "-i", path, "-map", "0:a", "-t", "60", "-f", "null", "-"];
    }

    private static void AddTag(List<string> args, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        args.Add("-metadata");
        args.Add($"{key}={value.Trim()}");
    }

    [GeneratedRegex("^[0-9a-fA-F]{32}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^[0-9a-fA-F]{8}$")]
    private static partial Regex ActivationBytesPattern();
}
