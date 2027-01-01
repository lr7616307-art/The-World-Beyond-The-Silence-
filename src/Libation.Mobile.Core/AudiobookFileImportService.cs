using System.Security.Cryptography;
using System.Text;
using ATL.AudioData;
using ATL;

namespace Libation.Mobile.Core;

public sealed record AudiobookImportResult(
    string AudioFilePath,
    string Title,
    string Author,
    string Narrator,
    string Length,
    string Description,
    long FileSizeBytes,
    string? CoverImagePath,
    IReadOnlyList<AudiobookChapter> Chapters)
{
    /// <summary>Ordered files when the book is made of several; empty for a single file.</summary>
    public IReadOnlyList<AudioTrack> Tracks { get; init; } = Array.Empty<AudioTrack>();

    /// <summary>Duration read from the file, 0 when unknown.</summary>
    public long DurationMilliseconds { get; init; }

    /// <summary>The file's own embedded title tag (empty when it has none).</summary>
    public string TrackTitle { get; init; } = string.Empty;
}

/// <summary>One file of a multi-file book offered to the importer.</summary>
public sealed record AudioTrackSource(string FileName, string Reference, Stream Source);

/// <summary>
/// Imports a selected audiobook as one item and reads only metadata actually
/// embedded in that file. ATL reads tags, embedded pictures and chapter markers.
/// </summary>
public sealed class AudiobookFileImportService(LocalAudioImportService audioImport, string coverDirectory)
{
    private readonly LocalAudioImportService _audioImport = audioImport ?? throw new ArgumentNullException(nameof(audioImport));
    private readonly string _coverDirectory = Path.GetFullPath(coverDirectory ?? throw new ArgumentNullException(nameof(coverDirectory)));

    public async Task<AudiobookImportResult> ImportAsync(
        string audiobookId,
        string fileName,
        Stream source,
        CancellationToken cancellationToken = default)
    {
        var audioPath = await _audioImport.ImportAsync(audiobookId, fileName, source, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var fallbackTitle = Path.GetFileNameWithoutExtension(fileName);
        try
        {
            return await Task.Run(() => ReadMetadata(audiobookId, audioPath, fallbackTitle), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteImportedFile(audioPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteImportedFile(audioPath);
            throw new InvalidDataException("The selected file could not be read as a supported audiobook.", ex);
        }
    }

    /// <summary>
    /// Re-reads embedded metadata from an audio file already stored in the app.
    /// This supports older library entries imported before chapter extraction was available,
    /// without copying or re-importing the audio file.
    /// </summary>
    public Task<AudiobookImportResult> ReadExistingAsync(
        string audiobookId,
        string audioPath,
        string fallbackTitle,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audiobookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(audioPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackTitle);
        if (!AudioPath.Exists(audioPath) || AudioPath.IsReference(audioPath))
            throw new FileNotFoundException("Imported audiobook audio was not found.", audioPath);

        return Task.Run(() => ReadMetadata(audiobookId, audioPath, fallbackTitle), cancellationToken);
    }

    private static void TryDeleteImportedFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception) { /* Cleanup is best-effort; the import still reports failure. */ }
    }

    /// <summary>
    /// Registers an audiobook that stays where it is (the user's folder). Only its embedded
    /// metadata is read; the audio is never copied into the app. The reference (a content://
    /// address) becomes the book's audio path.
    /// </summary>
    public async Task<AudiobookImportResult> ImportReferenceAsync(
        string audiobookId,
        string fileName,
        string reference,
        Stream source,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audiobookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        // Some file managers give a name without an audio extension: go by the file's content then.
        var knownName = LocalAudioImportService.IsSupportedFileName(fileName);
        var fallbackTitle = knownName ? Path.GetFileNameWithoutExtension(fileName) : fileName;
        string? detected;
        using (var probe = source.CanSeek ? null : AudioPath.TryOpenSeekable(reference))
            detected = AudioSniffer.DetectExtension(probe ?? (source.CanSeek ? source : null));
        if (!knownName && detected is not null) fileName += detected;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { if (AudioPath.IsReference(reference)) AudioPath.ReferencePersister?.Invoke(reference); } catch (Exception) { }
        var persistMs = clock.ElapsedMilliseconds;
        AudiobookImportResult Read()
        {
            // Prefer a real seekable descriptor over the picker's stream: some providers hand back
            // non-seekable streams, which used to force a full temporary copy of the audio file.
            using var seekable = source.CanSeek ? null : AudioPath.TryOpenSeekable(reference);
            if (seekable is not null)
            {
                try
                {
                    return ReadMetadata(audiobookId, reference, fallbackTitle,
                        new Track(seekable, MimeFor(fileName)), seekable.Length, seekable, fileName);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            }
            if (source.CanSeek)
            {
                try
                {
                    source.Position = 0;
                    return ReadMetadata(audiobookId, reference, fallbackTitle,
                        new Track(source, MimeFor(fileName)), source.Length, source, fileName);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    source.Position = 0; // fall through to the temporary-file route
                }
            }

            // Some providers give a non-seekable stream. Read the tags from a short-lived
            // temporary copy, then delete it. The audio itself stays in the user's folder.
            var temporary = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + Path.GetExtension(fileName));
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                    source.CopyTo(output, 64 * 1024);
                using var tempRaw = File.OpenRead(temporary);
                return ReadMetadata(audiobookId, reference, fallbackTitle,
                    new Track(temporary), new FileInfo(temporary).Length, tempRaw, fileName);
            }
            finally
            {
                try { File.Delete(temporary); } catch (Exception) { }
            }
        }

        var result = await Task.Run(() =>
        {
            try { return Read(); }
            catch (Exception ex) when (detected is not null && !cancellationToken.IsCancellationRequested)
            {
                // The content is recognisably audio, so unreadable tags must not block the import.
                DiagnosticLog.Write($"import without tags {fileName}: {ex.GetType().Name}: {ex.Message}");
                long size = 0;
                try { if (source.CanSeek) size = source.Length; } catch (Exception) { }
                var named = BookNameResolver.Resolve(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, fileName);
                return new AudiobookImportResult(reference, named.Title, named.Author, string.Empty, string.Empty,
                    string.Empty, size, null, Array.Empty<AudiobookChapter>());
            }
        }, cancellationToken);
        DiagnosticLog.Write($"import timing {fileName}: persist={persistMs}ms metadata+cover+chapters={clock.ElapsedMilliseconds - persistMs}ms total={clock.ElapsedMilliseconds}ms chapters={result.Chapters.Count}");
        // Every imported book must be playable: fail loudly now rather than add a silent dead entry.
        if (AudioPath.IsReference(reference) && !AudioPath.CanRead(reference))
            throw new IOException("The audiobook was registered but Android will not let the player open it.");
        return result;
    }

    /// <summary>
    /// Registers several files (a folder of MP3 parts, say) as ONE book. Files are put in natural
    /// name order, metadata comes from the first file, each file becomes a chapter unless the
    /// first file already carries its own markers and there is only that file's worth of chapters.
    /// A single file is imported exactly as before (no Tracks).
    /// </summary>
    public async Task<AudiobookImportResult> ImportTracksReferenceAsync(
        string audiobookId,
        IReadOnlyList<AudioTrackSource> files,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) throw new ArgumentException("At least one file is required.", nameof(files));
        var ordered = AudioTrackTimeline.NaturalOrder(files, f => f.FileName);
        if (ordered.Count == 1)
            return await ImportReferenceAsync(audiobookId, ordered[0].FileName, ordered[0].Reference, ordered[0].Source, cancellationToken);

        var tracks = new List<AudioTrack>(ordered.Count);
        AudiobookImportResult? first = null;
        long totalSize = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = ordered[i];
            var result = await ImportReferenceAsync(audiobookId, file.FileName, file.Reference, file.Source, cancellationToken);
            first ??= result;
            totalSize += result.FileSizeBytes;
            tracks.Add(new AudioTrack(file.Reference, result.DurationMilliseconds, !string.IsNullOrWhiteSpace(result.TrackTitle) ? result.TrackTitle : Path.GetFileNameWithoutExtension(file.FileName)));
        }
        var total = AudioTrackTimeline.TotalDuration(tracks);
        return first! with
        {
            AudioFilePath = tracks[0].Path,
            FileSizeBytes = totalSize,
            Length = total > 0 ? FormatDuration(total) : string.Empty,
            Chapters = AudioTrackTimeline.ChaptersFromTracks(tracks),
            DurationMilliseconds = total,
            Tracks = tracks
        };
    }

    private static string MimeFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg",
        ".m4a" or ".m4b" => "audio/mp4",
        ".aac" => "audio/aac",
        ".flac" => "audio/flac",
        ".ogg" or ".opus" => "audio/ogg",
        ".wav" => "audio/wav",
        _ => "audio/mpeg"
    };

    private AudiobookImportResult ReadMetadata(string id, string audioPath, string fallbackTitle)
    {
        using var raw = AudioPath.TryOpenSeekable(audioPath);
        return ReadMetadata(id, audioPath, fallbackTitle, new Track(audioPath), new FileInfo(audioPath).Length, raw, Path.GetFileName(audioPath));
    }

    private AudiobookImportResult ReadMetadata(
        string id, string audioPath, string fallbackTitle, Track track, long fileSizeBytes,
        Stream? raw = null, string? fileName = null)
    {
        var resolved = BookNameResolver.Resolve(track.Title, track.Album, track.Artist, track.AlbumArtist, track.Composer,
            fileName ?? fallbackTitle);
        var title = resolved.Title;
        var author = resolved.Author;
        var narrator = track.AdditionalFields
            .Where(pair => pair.Key.Contains("narrator", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

        var durationMs = double.IsFinite(track.DurationMs) && track.DurationMs > 0
            ? (long)Math.Round(track.DurationMs) : 0;
        var length = durationMs > 0 ? FormatDuration(durationMs) : string.Empty;

        var description = PickDescription(track, title);

        var chapters = ResolveChapters(track, raw, fileName ?? fallbackTitle);

        var coverPath = SaveEmbeddedCover(id, track.EmbeddedPictures.FirstOrDefault()?.PictureData);
        return new AudiobookImportResult(audioPath, title, author, narrator, length, description, fileSizeBytes, coverPath, chapters)
        {
            DurationMilliseconds = durationMs,
            TrackTitle = track.Title?.Trim() ?? string.Empty
        };
    }

    /// <summary>
    /// Own header-level extractor first (ID3 CHAP, MP4 chpl, Vorbis tags, CUE), then ATL's reader.
    /// Whichever finds more genuine chapters wins; nothing is ever invented.
    /// </summary>
    private static AudiobookChapter[] ResolveChapters(Track track, Stream? raw, string? fileName)
    {
        IReadOnlyList<Chapters.FoundChapter> own = [];
        try { if (raw is not null) own = Chapters.ChapterExtractor.Extract(raw, fileName); } catch (Exception) { }
        if (own.Count == 0)
        {
            try { own = Chapters.ChapterExtractor.FromTagFields(track.AdditionalFields); } catch (Exception) { }
        }

        var atl = new List<Chapters.FoundChapter>();
        try
        {
            foreach (var chapter in track.Chapters)
                if (chapter.StartTime >= 0)
                    atl.Add(new Chapters.FoundChapter((chapter.Title ?? string.Empty).Trim(), Convert.ToInt64(chapter.StartTime)));
        }
        catch (Exception) { }
        var atlNormalized = Chapters.ChapterExtractor.Normalize(atl);

        var best = atlNormalized.Count > own.Count ? atlNormalized : own;
        return best.Select(c => new AudiobookChapter(c.Title, c.StartMs)).ToArray();
    }

    private static readonly string[] DescriptionKeys = ["description", "synopsis", "summary", "ldes", "desc", "about", "blurb"];

    /// <summary>The best "about" text: real description fields first, then the comment, ignoring encoder/URL junk.</summary>
    private static string PickDescription(Track track, string title)
    {
        var candidates = new List<string>();
        void Add(string? text)
        {
            var clean = CleanText(text);
            if (IsUsefulDescription(clean, title)) candidates.Add(clean);
        }

        foreach (var pair in track.AdditionalFields)
            if (DescriptionKeys.Any(k => pair.Key.Contains(k, StringComparison.OrdinalIgnoreCase)))
                Add(pair.Value);
        Add(track.Description);
        if (candidates.Count > 0) return candidates.OrderByDescending(c => c.Length).First();

        foreach (var pair in track.AdditionalFields)
            if (pair.Key.Contains("comment", StringComparison.OrdinalIgnoreCase) || pair.Key.Contains("cmt", StringComparison.OrdinalIgnoreCase))
                Add(pair.Value);
        Add(track.Comment);
        return candidates.Count == 0 ? string.Empty : candidates.OrderByDescending(c => c.Length).First();
    }

    private static bool IsUsefulDescription(string text, string title)
    {
        if (text.Length < 12) return false;
        if (string.Equals(text, title, StringComparison.OrdinalIgnoreCase)) return false;
        if (System.Text.RegularExpressions.Regex.IsMatch(text,
                @"^(https?://|www\.)\S+$|^(encoded|ripped|converted|created|tagged|produced)\s+(by|with|using)\b|^(visit|downloaded from)\b|^\d+\s*kbps",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return false;
        return text.Any(char.IsLetter);
    }

    private string? SaveEmbeddedCover(string id, byte[]? bytes)
    {
        if (bytes is not { Length: > 12 } || bytes.Length > 15 * 1024 * 1024) return null;
        var extension = DetectImageExtension(bytes);
        if (extension is null) return null;

        Directory.CreateDirectory(_coverDirectory);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).ToLowerInvariant();
        var path = Path.Combine(_coverDirectory, hash + extension);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string? DetectImageExtension(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ".jpg";
        if (data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ".png";
        if (data.Length >= 12 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return ".webp";
        return null;
    }

    /// <summary>Strips markup such as &lt;p&gt; and decodes entities such as &amp;#8212;.</summary>
    internal static string CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var t = System.Text.RegularExpressions.Regex.Replace(text, @"<\s*br\s*/?>|<\s*/\s*p\s*>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        t = System.Text.RegularExpressions.Regex.Replace(t, @"<[^>]*>", string.Empty);
        t = System.Net.WebUtility.HtmlDecode(t).Replace('\u00A0', ' ');
        t = System.Text.RegularExpressions.Regex.Replace(t, @"[ \t]+\n", "\n");
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\n{3,}", "\n\n");
        return t.Trim();
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;

    private static string FormatDuration(long milliseconds)
    {
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}h {duration.Minutes:D2}m"
            : $"{duration.Minutes}m {duration.Seconds:D2}s";
    }
}
