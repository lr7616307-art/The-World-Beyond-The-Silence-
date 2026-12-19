namespace Libation.Mobile.Core;

/// <summary>Where a library entry comes from. Derived from the book id, so no stored field and no data migration.</summary>
public enum AudiobookSource
{
    /// <summary>Imported or scanned from a file on this device (random-hex ids and legacy manual entries).</summary>
    Local = 0,
    /// <summary>An Audible catalogue title ("provider:&lt;ASIN&gt;").</summary>
    Audible = 1,
    /// <summary>A Telegram message or media group ("telegram:&lt;chat&gt;:&lt;message&gt;").</summary>
    Telegram = 2,
    /// <summary>A magnet / .torrent download ("torrent:&lt;infohash&gt;").</summary>
    Torrent = 3,
    /// <summary>A public-domain catalogue title from LibriVox ("librivox:&lt;id&gt;").</summary>
    LibriVox = 4
}

/// <summary>Id prefixes per source. "provider:" is kept for Audible so existing data and queues stay valid.</summary>
public static class AudiobookIds
{
    public const string AudiblePrefix = "provider:";
    public const string TelegramPrefix = "telegram:";
    public const string TorrentPrefix = "torrent:";
    public const string LibriVoxPrefix = "librivox:";

    public static bool IsAudible(string? id) => id is not null && id.StartsWith(AudiblePrefix, StringComparison.Ordinal);
    public static bool IsTelegram(string? id) => id is not null && id.StartsWith(TelegramPrefix, StringComparison.Ordinal);
    public static bool IsTorrent(string? id) => id is not null && id.StartsWith(TorrentPrefix, StringComparison.Ordinal);
    public static bool IsLibriVox(string? id) => id is not null && id.StartsWith(LibriVoxPrefix, StringComparison.Ordinal);

    public static AudiobookSource SourceOf(string? id) =>
        IsAudible(id) ? AudiobookSource.Audible
        : IsTelegram(id) ? AudiobookSource.Telegram
        : IsTorrent(id) ? AudiobookSource.Torrent
        : IsLibriVox(id) ? AudiobookSource.LibriVox
        : AudiobookSource.Local;

    public static string ForAudible(string asin) => AudiblePrefix + asin;
    public static string ForTelegram(long chatId, long messageOrGroupId) => $"{TelegramPrefix}{chatId}:{messageOrGroupId}";
    public static string ForTorrent(string infoHash) => TorrentPrefix + infoHash.Trim().ToLowerInvariant();
    public static string ForLibriVox(string librivoxId) => LibriVoxPrefix + librivoxId.Trim();
}
