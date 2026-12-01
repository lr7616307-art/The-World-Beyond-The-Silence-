using System.Globalization;
using System.Text.RegularExpressions;
using Libation.Mobile.Core;

namespace Libation.Mobile.Rust;

/// <summary>
/// Connects the app's download queue to the LibriSync-style engine: turns a synced Audible entry
/// into a download request and the engine's stages into one overall percentage.
/// </summary>
public sealed partial class ProviderAudiobookDownloader(RustAudiobookDownloader engine) : IProviderAudiobookDownloader
{
    private const string ProviderPrefix = "provider:";

    public async Task<ProviderDownloadResult> DownloadAsync(
        Audiobook book,
        IProgress<ProviderDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (!book.Id.StartsWith(ProviderPrefix, StringComparison.Ordinal))
            throw new ProviderDownloadException("Only titles from your Audible library can be downloaded.");

        var request = new AudiobookDownloadRequest(ToMetadata(book));
        var relay = progress is null ? null : new InlineProgress(value => progress.Report(Describe(value)));
        try
        {
            var result = await engine.DownloadAsync(request, relay, cancellationToken).ConfigureAwait(false);
            return new ProviderDownloadResult(result.FilePath, result.SizeBytes);
        }
        catch (AudibleLicenseException exception)
        {
            // These messages are fixed text written for the user.
            throw new ProviderDownloadException(exception.Message);
        }
        catch (ArgumentException)
        {
            throw new ProviderDownloadException("This title has an invalid Audible id.");
        }
        catch (RustBridgeException)
        {
            // Rust error text can contain account details; show only a general message.
            throw new ProviderDownloadException("Audible could not be reached. Sign in again or retry later.");
        }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("No saved Audible", StringComparison.Ordinal))
        {
            throw new ProviderDownloadException("Sign in to Audible first (Account tab).");
        }
    }

    public static AudiobookMetadata ToMetadata(Audiobook book) => new(
        book.Id[ProviderPrefix.Length..],
        book.Title,
        book.Author,
        book.Narrator,
        book.Series,
        book.Description,
        book.CoverImageUrl,
        ParseRuntimeSeconds(book.Length));

    /// <summary>Reads the "12h 30m" / "45m" runtime shown in the library back into seconds.</summary>
    public static double? ParseRuntimeSeconds(string? length)
    {
        if (string.IsNullOrWhiteSpace(length)) return null;
        var match = RuntimePattern().Match(length);
        if (!match.Success) return null;
        var hours = match.Groups["h"].Success ? double.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture) : 0;
        var minutes = match.Groups["m"].Success ? double.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        var seconds = hours * 3600 + minutes * 60;
        return seconds > 0 ? seconds : null;
    }

    /// <summary>
    /// Weights the stages by how long they usually take: the transfer dominates, unlocking is quick.
    /// </summary>
    public static ProviderDownloadProgress Describe(AudiobookDownloadProgress value)
    {
        double? Within(double from, double to) =>
            value.Percentage is { } p ? from + Math.Clamp(p, 0, 100) / 100d * (to - from) : null;

        return value.Stage switch
        {
            DownloadStage.Licensing => new("Requesting your download licence", 0),
            DownloadStage.Downloading => new("Downloading", Within(2, 80)),
            DownloadStage.Decrypting => new("Unlocking the audio", Within(80, 96)),
            DownloadStage.Validating => new("Checking the audio", 98),
            _ => new("Working", null)
        };
    }

    [GeneratedRegex(@"^\s*(?:(?<h>\d+)\s*h)?\s*(?:(?<m>\d+)\s*m)?\s*$")]
    private static partial Regex RuntimePattern();

    private sealed class InlineProgress(Action<AudiobookDownloadProgress> handler) : IProgress<AudiobookDownloadProgress>
    {
        public void Report(AudiobookDownloadProgress value) => handler(value);
    }
}
