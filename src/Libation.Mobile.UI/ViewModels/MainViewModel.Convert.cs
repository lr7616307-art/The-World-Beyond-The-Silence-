using Libation.Mobile.Core;
using Libation.Mobile.Core.Conversion;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private Audiobook? _convertBook;
    private bool _isConvertPageVisible;
    private string _convertOperation = "compress";
    private ConvertFormat _convertFormat = ConvertFormat.M4b;
    private ConvertQuality _convertQuality = ConvertQuality.Normal;
    private int _convertCustomKbps = 64;
    private bool _convertKeepMetadata = true;
    private bool _convertReplace;
    private bool _convertBusy;
    private string _convertStatus = string.Empty;
    private readonly Dictionary<int, CancellationTokenSource> _convertJobs = new();
    private HashSet<string> _autoSnapshot = new();

    public bool IsConvertPageVisible => _isConvertPageVisible;
    public Audiobook? ConvertBook => _convertBook;
    public bool ConvertIsCompress => _convertOperation == "compress";
    public bool ConvertIsConvert => _convertOperation == "convert";
    public bool ConvertFormatM4b => _convertFormat == ConvertFormat.M4b;
    public bool ConvertFormatMp3 => _convertFormat == ConvertFormat.Mp3;
    public bool ConvertFormatM4a => _convertFormat == ConvertFormat.M4a;
    public bool ConvertFormatOpus => _convertFormat == ConvertFormat.Opus;
    public bool ConvertFormatFlac => _convertFormat == ConvertFormat.Flac;
    public bool ConvertFormatWav => _convertFormat == ConvertFormat.Wav;
    public bool ConvertHasBitrate => !AudioConversion.IsLossless(_convertFormat);
    public bool ConvertIsLossless => AudioConversion.IsLossless(_convertFormat);
    public string ConvertLosslessNote => _convertFormat == ConvertFormat.Wav
        ? "Lossless: keeps the decoded audio as it is. Very large files, and WAV cannot keep the cover or chapters. Files over 4 GB are not possible."
        : "Lossless: keeps the decoded audio as it is. Much larger than the original, with no gain in quality.";
    public bool ConvertQualitySmall => _convertQuality == ConvertQuality.Small;
    public bool ConvertQualityNormal => _convertQuality == ConvertQuality.Normal;
    public bool ConvertQualityHigh => _convertQuality == ConvertQuality.High;
    public bool ConvertQualityCustom => _convertQuality == ConvertQuality.Custom;
    public string ConvertSmallLabel => QualityLine(ConvertQuality.Small);
    public string ConvertNormalLabel => QualityLine(ConvertQuality.Normal);
    public string ConvertHighLabel => QualityLine(ConvertQuality.High);
    public string ConvertCustomLabel => $"Custom – {_convertCustomKbps} kbps";
    public bool ConvertKeepMetadata => _convertKeepMetadata;
    public bool ConvertReplace => _convertReplace;
    public bool ConvertBusy => _convertBusy;
    public bool ConvertIdle => !_convertBusy;
    public string ConvertStatus => _convertStatus;
    public string ConvertTitle => _convertBook?.Title ?? string.Empty;
    public string ConvertAuthor => _convertBook?.Author ?? string.Empty;
    public string ConvertOriginalLine
    {
        get
        {
            if (_convertBook is null) return string.Empty;
            var ms = ChapterImportRules.LocalDurationMs(_convertBook);
            var t = TimeSpan.FromMilliseconds(ms);
            var size = _convertBook.FileSizeBytes > 0 ? " · " + AudioConversion.FormatSize(_convertBook.FileSizeBytes) : string.Empty;
            return $"Original: {AudioConversion.SourceLabel(_convertBook.AudioFilePath is { } p ? ConvertSourceName(p) : null)} · {(int)t.TotalHours}h {t.Minutes}m{size}";
        }
    }
    public string ConvertEstimate
    {
        get
        {
            if (_convertBook is null) return string.Empty;
            var ms = ChapterImportRules.LocalDurationMs(_convertBook);
            if (AudioConversion.IsLossless(_convertFormat))
                return _convertFormat == ConvertFormat.Wav ? "Estimated size: about 160–640 MB per hour" : "Estimated size: about 60–300 MB per hour";
            var est = AudioConversion.EstimateBytes(ms, CurrentKbps());
            if (est <= 0) return "Estimated size: unknown";
            var text = "Estimated size: ≈ " + AudioConversion.FormatSize(est);
            if (_convertBook.FileSizeBytes > 0)
            {
                var pct = (int)Math.Round((1d - (double)est / _convertBook.FileSizeBytes) * 100);
                text += pct >= 0 ? $" (↓ {pct}%)" : " (bigger than the original)";
            }
            return text;
        }
    }

    private static string ConvertSourceName(string path)
    {
        try { return AudioPath.FileName(path, path); } catch (Exception) { return path; }
    }

    private int CurrentKbps() => _convertQuality == ConvertQuality.Custom
        ? AudioConversion.ClampKbps(_convertCustomKbps)
        : AudioConversion.PresetKbps(_convertFormat, _convertQuality);

    private string QualityLine(ConvertQuality q)
    {
        var kbps = AudioConversion.PresetKbps(_convertFormat, q);
        var name = q.ToString();
        var est = _convertBook is null ? 0 : AudioConversion.EstimateBytes(ChapterImportRules.LocalDurationMs(_convertBook), kbps);
        return $"{name} – {kbps} kbps" + (est > 0 ? $" (≈ {AudioConversion.FormatSize(est)})" : string.Empty);
    }

    private void RaiseConvert()
    {
        foreach (var n in new[] { nameof(IsConvertPageVisible), nameof(ConvertBook), nameof(ConvertIsCompress), nameof(ConvertIsConvert),
            nameof(ConvertFormatM4b), nameof(ConvertFormatMp3), nameof(ConvertFormatM4a), nameof(ConvertFormatOpus),
            nameof(ConvertFormatFlac), nameof(ConvertFormatWav), nameof(ConvertHasBitrate), nameof(ConvertIsLossless), nameof(ConvertLosslessNote),
            nameof(ConvertQualitySmall), nameof(ConvertQualityNormal), nameof(ConvertQualityHigh), nameof(ConvertQualityCustom),
            nameof(ConvertSmallLabel), nameof(ConvertNormalLabel), nameof(ConvertHighLabel), nameof(ConvertCustomLabel),
            nameof(ConvertKeepMetadata), nameof(ConvertReplace), nameof(ConvertBusy), nameof(ConvertIdle), nameof(ConvertStatus),
            nameof(ConvertTitle), nameof(ConvertAuthor), nameof(ConvertOriginalLine), nameof(ConvertEstimate) })
            OnPropertyChanged(n);
    }

    public bool IsConvertible(Audiobook? b) => b is not null && !string.IsNullOrWhiteSpace(b.AudioFilePath) && AudioPath.CanRead(b.AudioFilePath)
        && AudioConversion.Transcoder is not null;
    public bool MenuCanConvert => IsConvertible(_menuBook);

    public void OpenConvertPage(string audiobookId)
    {
        var book = _allBooks.FirstOrDefault(b => b.Id == audiobookId);
        if (book is null) return;
        _convertBook = book;
        var ext = Path.GetExtension(ConvertSourceName(book.AudioFilePath ?? string.Empty)).ToLowerInvariant();
        _convertOperation = "compress";
        _convertFormat = ext == ".mp3" ? ConvertFormat.Mp3 : ConvertFormat.M4b;
        _convertQuality = ConvertQuality.Normal;
        _convertCustomKbps = 64;
        _convertKeepMetadata = true; _convertReplace = false; _convertStatus = string.Empty;
        _isConvertPageVisible = true;
        _isBookMenuVisible = false; OnPropertyChanged(nameof(IsBookMenuVisible));
        RaiseConvert();
    }

    public void CloseConvertPage() { if (_convertBusy) { } _isConvertPageVisible = false; RaiseConvert(); }
    public void SetConvertOperation(string op)
    {
        _convertOperation = op;
        if (op == "compress")
        {
            _convertQuality = ConvertQuality.Normal;
            if (AudioConversion.IsLossless(_convertFormat)) _convertFormat = ConvertFormat.M4b;
        }
        else { _convertQuality = ConvertQuality.High; if (_convertFormat == ConvertFormat.M4b) _convertFormat = ConvertFormat.Mp3; }
        RaiseConvert();
    }
    public void SetConvertFormat(ConvertFormat f)
    {
        _convertFormat = f;
        if (AudioConversion.IsLossless(f)) _convertOperation = "convert";
        RaiseConvert();
    }
    public void SetConvertQuality(ConvertQuality q) { _convertQuality = q; RaiseConvert(); }
    public void StepConvertCustom(int delta) { _convertQuality = ConvertQuality.Custom; _convertCustomKbps = AudioConversion.ClampKbps(_convertCustomKbps + delta); RaiseConvert(); }
    public void ToggleConvertKeepMetadata() { _convertKeepMetadata = !_convertKeepMetadata; RaiseConvert(); }
    public void ToggleConvertReplace() { _convertReplace = !_convertReplace; RaiseConvert(); }

    public async Task StartConvertAsync()
    {
        if (_convertBook is null || _convertBusy) return;
        var book = _convertBook;
        var format = _convertFormat; var kbps = CurrentKbps();
        var mono = _convertQuality is ConvertQuality.Small or ConvertQuality.Normal || (_convertQuality == ConvertQuality.Custom && kbps <= 64);
        // Lossless keeps the source channels and has no bitrate.
        if (AudioConversion.IsLossless(format)) { mono = false; kbps = 0; }
        var keepMeta = _convertKeepMetadata; var replace = _convertReplace;
        _convertBusy = true; _convertStatus = string.Empty;
        // Everything from here on is shown in the notification, so the page closes at once.
        _isConvertPageVisible = false; RaiseConvert();
        var ok = await ConvertBookAsync(book, format, kbps, mono, keepMeta, replace);
        _convertBusy = false;
        _convertStatus = ok.Message;
        AudioImportStatus = ok.Message;
        RaiseConvert();
    }

    /// <summary>Runs one conversion with a download-style notification. Returns success and a short message.</summary>
    public async Task<(bool Success, string Message)> ConvertBookAsync(Audiobook book, ConvertFormat format, int kbps, bool mono, bool keepMeta, bool replace)
    {
        var transcode = AudioConversion.Transcoder;
        if (transcode is null) return (false, "Conversion is not available on this device.");
        if (format == ConvertFormat.Mp3 && AudioConversion.Mp3Available?.Invoke() == false)
            return (false, "MP3 is not available in this build. Choose M4B, M4A or Opus.");
        if (format == ConvertFormat.Flac && AudioConversion.FlacAvailable?.Invoke() == false)
            return (false, "FLAC is not available in this build.");
        HookNotificationActions();
        var notify = Views.MainView.PlatformDownloadNotificationAction;
        var notificationId = 7000 + Math.Abs(book.Id.GetHashCode() % 900);
        var cts = new CancellationTokenSource();
        lock (_convertJobs) _convertJobs[notificationId] = cts;
        var started = DateTime.UtcNow;
        var label = AudioConversion.Label(format);
        var rateText = AudioConversion.IsLossless(format) ? "lossless" : kbps + " kbps";
        var created = new List<string>();
        try
        {
            var sources = book.Tracks.Count > 0 ? book.Tracks.Select(t => t.Path).ToList() : new List<string> { book.AudioFilePath! };
            var totalMs = ChapterImportRules.LocalDurationMs(book);
            var dir = AudioConversion.OutputDirectory?.Invoke() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "converted");
            Directory.CreateDirectory(dir);
            var cover = ReadCoverBytes(book);
            var asin = AudiobookIds.IsAudible(book.Id) ? book.Id[AudiobookIds.AudiblePrefix.Length..] : string.Empty;
            var tags = new ConvertTags(book.Title, book.Author, book.Narrator, book.Series, book.Description, book.Genre, book.ReleaseDate,
                asin, book.Chapters, cover, totalMs);
            var stem = AudioConversion.SafeName(book.Title) + " (" + label + (AudioConversion.IsLossless(format) ? "" : " " + kbps + "k") + ")";
            var newTracks = new List<AudioTrack>();
            for (var i = 0; i < sources.Count; i++)
            {
                var name = sources.Count > 1 ? $"{stem} {i + 1:00}" : stem;
                var output = Path.Combine(dir, name + AudioConversion.Extension(format));
                var n = 1; while (File.Exists(output)) output = Path.Combine(dir, $"{name} ({++n}){AudioConversion.Extension(format)}");
                created.Add(output);
                var index = i; var count = sources.Count;
                var job = new TranscodeJob(sources[i], output, format, kbps, mono, keepMeta ? tags : tags with { Cover = null, Chapters = Array.Empty<AudiobookChapter>(), Description = string.Empty });
                long lastNotifyTick = 0;
                var progress = new Progress<double>(fraction =>
                {
                    if (fraction < 1 && Environment.TickCount64 - lastNotifyTick < 1500) return;
                    lastNotifyTick = Environment.TickCount64;
                    var overall = (index + Math.Clamp(fraction, 0, 1)) / count;
                    var pct = (int)(overall * 100);
                    var elapsed = (DateTime.UtcNow - started).TotalSeconds;
                    var left = overall > 0.02 && elapsed > 3 ? TimeSpan.FromSeconds(elapsed / overall - elapsed) : (TimeSpan?)null;
                    var text = $"Converting to {label} ({rateText}) · {pct}%" + (left is { } l ? $" · {(int)l.TotalMinutes}:{l.Seconds:00} left" : string.Empty);
                    notify?.Invoke(notificationId, book.Title, text, true, null, null);
                    OnUi(() => { _convertStatus = $"Converting… {pct}%"; OnPropertyChanged(nameof(ConvertStatus)); });
                });
                notify?.Invoke(notificationId, book.Title, $"Converting to {label} ({rateText}) · 0%", true, null, null);
                await transcode(job, progress, cts.Token);
                // Opus writes its own tags while encoding; WAV has no reliable place for a cover or chapters.
                if (format is not (ConvertFormat.Opus or ConvertFormat.Wav) && keepMeta)
                {
                    try
                    {
                        ConversionTagWriter.Write(output, sources.Count > 1 ? tags with { Chapters = Array.Empty<AudiobookChapter>() } : tags, includeChapters: sources.Count == 1);
                    }
                    // A finished FLAC is still good audio without its tags; the check below confirms the file itself.
                    catch (Exception ex) when (format == ConvertFormat.Flac)
                    {
                        DiagnosticLog.Write("convert: FLAC tags not written: " + ex.Message);
                    }
                }
                var expected = book.Tracks.Count > 0 ? book.Tracks[i].SafeDuration : totalMs;
                var check = ConversionTagWriter.Verify(output, expected, sources.Count == 1 ? book.Chapters.Count(c => !c.IsSection) : 0);
                DiagnosticLog.Write($"convert: {label} {kbps}k mono={mono} part {i + 1}/{count} verify={(check.Ok ? "ok" : "FAILED")} {check.Detail}");
                if (!check.Ok) throw new IOException("The converted file did not pass the check: " + check.Detail);
                newTracks.Add(new AudioTrack(output, expected, book.Tracks.Count > 0 ? book.Tracks[i].Title : string.Empty));
            }
            var size = created.Sum(f => new FileInfo(f).Length);
            Audiobook result;
            if (replace)
            {
                result = book with { AudioFilePath = created[0], FileSizeBytes = size, Tracks = book.Tracks.Count > 0 ? newTracks : Array.Empty<AudioTrack>() };
            }
            else
            {
                result = book with
                {
                    Id = "converted:" + Guid.NewGuid().ToString("N"),
                    AudioFilePath = created[0], FileSizeBytes = size,
                    Tracks = book.Tracks.Count > 0 ? newTracks : Array.Empty<AudioTrack>(),
                    ProtectedAudioFileName = null
                };
            }
            await _repository.UpsertAsync(result);
            if (replace)
            {
                foreach (var old in sources) DeleteOldFile(old);
            }
            _allBooks = await _repository.GetBooksAsync();
            OnUi(() => ApplyFilter(_allBooks));
            var done = $"Converted to {label} · {AudioConversion.FormatSize(size)}";
            notify?.Invoke(notificationId, book.Title, done, false, null, null);
            DiagnosticLog.Write($"convert finished: {book.Title} -> {label} {kbps}k {AudioConversion.FormatSize(size)} in {(int)(DateTime.UtcNow - started).TotalSeconds}s");
            return (true, done);
        }
        catch (OperationCanceledException)
        {
            foreach (var f in created) TryDeleteFile(f);
            notify?.Invoke(notificationId, book.Title, "Conversion cancelled.", false, null, null);
            return (false, "Conversion cancelled.");
        }
        catch (Exception ex)
        {
            foreach (var f in created) TryDeleteFile(f);
            DiagnosticLog.Write("convert failed: " + ex.GetType().Name + ": " + ex.Message);
            var msg = "Conversion failed: " + ex.Message;
            notify?.Invoke(notificationId, book.Title, msg, false, null, null);
            return (false, msg);
        }
        finally { lock (_convertJobs) _convertJobs.Remove(notificationId); }
    }

    public void CancelCurrentConvert()
    {
        lock (_convertJobs) foreach (var c in _convertJobs.Values) { try { c.Cancel(); } catch (Exception) { } }
    }

    /// <summary>Called by notification buttons; both Pause and Remove cancel a conversion.</summary>
    private bool CancelConvertJob(int id, string op)
    {
        CancellationTokenSource? cts;
        lock (_convertJobs) _convertJobs.TryGetValue(id, out cts);
        if (cts is null) return false;
        if (op is "pause" or "remove") { try { cts.Cancel(); } catch (Exception) { } }
        return true;
    }

    private static byte[]? ReadCoverBytes(Audiobook book)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(book.CoverImagePath)) return null;
            if (AudioPath.IsReference(book.CoverImagePath)) { using var s = AudioPath.OpenRead(book.CoverImagePath); using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }
            return File.Exists(book.CoverImagePath) ? File.ReadAllBytes(book.CoverImagePath) : null;
        }
        catch (Exception) { return null; }
    }

    private static void TryDeleteFile(string path) { try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { } }
    private static void DeleteOldFile(string path)
    {
        try { if (AudioPath.IsReference(path)) AudioPath.ReferenceDeleter?.Invoke(path); else TryDeleteFile(path); } catch (Exception) { }
    }

    // ---- Automatic conversion after a download (Settings → Conversion) ----

    /// <summary>Remembers which books already have audio, so only books that arrive afterwards are converted.</summary>
    public void SnapshotForAutoConvert()
    {
        if (!FeatureSettingsStore.Current.AutoConvert) return;
        _autoSnapshot = _allBooks.Where(b => !string.IsNullOrWhiteSpace(b.AudioFilePath)).Select(b => b.Id).ToHashSet();
    }

    public async Task AutoConvertNewAsync()
    {
        var s = FeatureSettingsStore.Current;
        if (!s.AutoConvert) return;
        var fresh = _allBooks.Where(b => !string.IsNullOrWhiteSpace(b.AudioFilePath) && !_autoSnapshot.Contains(b.Id)
            && !b.Id.StartsWith("converted:", StringComparison.Ordinal) && IsConvertible(b)).ToList();
        foreach (var book in fresh)
        {
            _autoSnapshot.Add(book.Id);
            if (s.AutoOnlyAboveSize && book.FileSizeBytes < s.AutoMinSizeMb * 1024L * 1024) continue;
            if (s.AutoOnlyWhileCharging && AudioConversion.IsCharging?.Invoke() == false)
            {
                DiagnosticLog.Write("auto-convert skipped (not charging): " + book.Title);
                continue;
            }
            var kbps = AudioConversion.PresetKbps(s.AutoFormat, s.AutoQuality);
            await ConvertBookAsync(book, s.AutoFormat, kbps, AudioConversion.PresetMono(s.AutoQuality), true, replace: !s.AutoKeepOriginal);
        }
    }
}

public sealed partial class MainViewModel
{
    public bool IsConversionSettingsPageVisible => IsSettingsTab && _settingsSubPage == "conversion" && !_isDownloadsPageVisible;

    public void OpenConversionSettingsPage() => OpenSettingsSubPage("conversion");
    private void OpenSettingsSubPage(string page)
    {
        _selectedTabIndex = 3;
        _isDownloadsPageVisible = false;
        _settingsSubPage = page;
        ScheduleUiStateSave();
        RaiseNavigationState();
        RaiseSettingsNavigation();
        RaiseFeatureSettings();
    }

    public string ConvertKeepMetadataLabel => _convertKeepMetadata ? "On" : "Off";
    public string ConvertReplaceLabel => _convertReplace ? "On" : "Off";
    public string AutoConvertLabel => FeatureSettingsStore.Current.AutoConvert ? "On" : "Off";
    public string AutoFormatLabel => AudioConversion.Label(FeatureSettingsStore.Current.AutoFormat);
    public string AutoQualityLabel => $"{FeatureSettingsStore.Current.AutoQuality} – {AudioConversion.PresetKbps(FeatureSettingsStore.Current.AutoFormat, FeatureSettingsStore.Current.AutoQuality)} kbps";
    public string AutoSizeLabel => FeatureSettingsStore.Current.AutoOnlyAboveSize ? $"Over {FeatureSettingsStore.Current.AutoMinSizeMb} MB" : "Off";
    public string AutoChargingLabel => FeatureSettingsStore.Current.AutoOnlyWhileCharging ? "On" : "Off";
    public string AutoKeepLabel => FeatureSettingsStore.Current.AutoKeepOriginal ? "On" : "Off";

    private void RaiseFeatureSettings()
    {
        foreach (var n in new[] { nameof(AutoConvertLabel), nameof(AutoFormatLabel), nameof(AutoQualityLabel), nameof(AutoSizeLabel),
            nameof(AutoChargingLabel), nameof(AutoKeepLabel),
            nameof(IsConversionSettingsPageVisible) })
            OnPropertyChanged(n);
    }

    public void ToggleAutoConvert() { FeatureSettingsStore.Update(s => s with { AutoConvert = !s.AutoConvert }); RaiseFeatureSettings(); }
    public void CycleAutoFormat()
    {
        FeatureSettingsStore.Update(s => s with { AutoFormat = s.AutoFormat switch { ConvertFormat.Mp3 => ConvertFormat.M4b, ConvertFormat.M4b => ConvertFormat.M4a, ConvertFormat.M4a => ConvertFormat.Opus, _ => ConvertFormat.Mp3 } });
        RaiseFeatureSettings();
    }
    public void CycleAutoQuality()
    {
        FeatureSettingsStore.Update(s => s with { AutoQuality = s.AutoQuality switch { ConvertQuality.Small => ConvertQuality.Normal, ConvertQuality.Normal => ConvertQuality.High, _ => ConvertQuality.Small } });
        RaiseFeatureSettings();
    }
    public void CycleAutoSize()
    {
        FeatureSettingsStore.Update(s => !s.AutoOnlyAboveSize ? s with { AutoOnlyAboveSize = true, AutoMinSizeMb = 50 }
            : s.AutoMinSizeMb switch { 50 => s with { AutoMinSizeMb = 100 }, 100 => s with { AutoMinSizeMb = 250 }, 250 => s with { AutoMinSizeMb = 500 }, _ => s with { AutoOnlyAboveSize = false } });
        RaiseFeatureSettings();
    }
    public void ToggleAutoCharging() { FeatureSettingsStore.Update(s => s with { AutoOnlyWhileCharging = !s.AutoOnlyWhileCharging }); RaiseFeatureSettings(); }
    public void ToggleAutoKeep() { FeatureSettingsStore.Update(s => s with { AutoKeepOriginal = !s.AutoKeepOriginal }); RaiseFeatureSettings(); }
}
