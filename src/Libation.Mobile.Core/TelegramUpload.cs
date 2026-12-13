namespace Libation.Mobile.Core;

/// <summary>What gets sent to a Telegram channel or group for one audiobook.</summary>
public sealed record TelegramUploadRequest(
    string Title,
    string Author,
    string Narrator,
    string Length,
    string SizeLabel,
    string Description,
    string? CoverPath,
    IReadOnlyList<string> AudioPaths)
{
    /// <summary>Send the files as they are, with no details message first (a normal chat attachment).</summary>
    public bool PlainFile { get; init; }
    /// <summary>The details message (cover + about) was already sent; a resumed upload must not send it twice.</summary>
    public bool DetailsAlreadySent { get; init; }
    /// <summary>Audio parts before this index were already sent and are skipped.</summary>
    public int StartPart { get; init; }
    /// <summary>Called after the details message and after each finished part (1-based count of parts sent).</summary>
    public Action? OnDetailsSent { get; init; }
    public Action<int>? OnPartSent { get; init; }
}

/// <summary>Sends an audiobook to a channel or group. The real one lives in Libation.Mobile.Telegram.</summary>
public interface ITelegramUploader
{
    Task UploadAsync(long chatId, TelegramUploadRequest request, IProgress<string> status, CancellationToken cancellationToken = default);
}

/// <summary>The first message of an upload: details, with the "about" text as a quoted block at the bottom.</summary>
public sealed record TelegramCaption(string Text, int QuoteOffset, int QuoteLength);

public static class TelegramUploadCaption
{
    /// <summary>Telegram allows 1024 characters under a photo.</summary>
    public const int MaxLength = 1024;

        /// <summary>Removes tags such as &lt;p&gt;, &lt;/p&gt; and &lt;br&gt; (also stray "।&lt;/p&gt;") and decodes entities.</summary>
    public static string StripHtml(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var t = System.Text.RegularExpressions.Regex.Replace(text, @"<\s*br\s*/?>|<\s*/\s*p\s*>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        t = System.Text.RegularExpressions.Regex.Replace(t, @"<[^>]*>", string.Empty);
        t = System.Net.WebUtility.HtmlDecode(t);
        t = System.Text.RegularExpressions.Regex.Replace(t, @"[ \t]+\n", "\n");
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\n{3,}", "\n\n");
        return t.Trim();
    }

public static TelegramCaption Build(TelegramUploadRequest request, int maxLength = MaxLength)
    {
        var lines = new List<string> { "📖 " + request.Title.Trim() };
        if (!string.IsNullOrWhiteSpace(request.Author)) lines.Add("✍️ Author: " + request.Author.Trim());
        if (!string.IsNullOrWhiteSpace(request.Narrator)) lines.Add("🎙 Narrator: " + request.Narrator.Trim());
        if (!string.IsNullOrWhiteSpace(request.Length)) lines.Add("⏱ Length: " + request.Length.Trim());
        if (!string.IsNullOrWhiteSpace(request.SizeLabel)) lines.Add("💾 Size: " + request.SizeLabel.Trim());
        var head = string.Join("\n", lines);
        if (head.Length > maxLength) head = head[..(maxLength - 1)].TrimEnd() + "…";

        var about = StripHtml(request.Description).Trim().Replace("\r", string.Empty);
        // Room left after the details and a blank line; keep a few characters for the ellipsis.
        var room = maxLength - head.Length - 2;
        if (about.Length == 0 || room < 40) return new TelegramCaption(head, 0, 0);
        if (about.Length > room) about = about[..(room - 1)].TrimEnd() + "…";
        return new TelegramCaption(head + "\n\n" + about, head.Length + 2, about.Length);
    }
}
