namespace Libation.Mobile.Core;

/// <summary>
/// A provider pipeline that obtains a finished, playable audio file in one go
/// (licence, download, unlock) instead of handing back a URL for the generic downloader.
/// </summary>
public interface IDirectAudiobookFetcher
{
    bool CanHandle(DownloadQueueItem item);

    /// <summary>Supplies title, author and cover details for tags and the cover file.</summary>
    Func<DownloadQueueItem, CancellationToken, Task<DirectBookInfo?>>? BookInfoLookup { get; set; }

    /// <summary>Returns the path of a finished local audio file in app-private staging.</summary>
    Task<string> FetchAsync(
        DownloadQueueItem item,
        AudibleDownloadQuality quality,
        IProgress<DownloadQueueProgress>? progress,
        CancellationToken cancellationToken = default);
}

/// <summary>A failure whose message is already safe to store and show to the user.</summary>
public class DownloadFailureException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>Builds short failure text that names the stage and error type but never secrets.</summary>
public static partial class DownloadDiagnostics
{
    public static string Describe(string stage, Exception exception)
    {
        var detail = exception.Message ?? string.Empty;
        detail = UrlPattern().Replace(detail, "<url>");
        detail = HexPattern().Replace(detail, "<hex>");
        detail = detail.Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (detail.Length > 140) detail = detail[..140];
        var text = $"{stage} failed ({exception.GetType().Name}";
        return detail.Length == 0 ? text + ")." : $"{text}: {detail}).";
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"https?://\S+")]
    private static partial System.Text.RegularExpressions.Regex UrlPattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"[0-9a-fA-F]{16,}")]
    private static partial System.Text.RegularExpressions.Regex HexPattern();
}

/// <summary>Catalogue details used to tag a downloaded audiobook.</summary>
public sealed record DirectBookInfo(
    string Title,
    string Author,
    string Narrator,
    string Series,
    string Description,
    string CoverUrl);

public static partial class CoverUrls
{
    /// <summary>Audible cover URLs carry a size such as _SL250_. Ask for 500 pixels.</summary>
    public static string Upgrade(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        return SizePattern().Replace(url, "_SL500_");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"_SL\d+_")]
    private static partial System.Text.RegularExpressions.Regex SizePattern();
}
