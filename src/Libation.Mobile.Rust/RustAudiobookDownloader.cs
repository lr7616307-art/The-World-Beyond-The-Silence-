using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Libation.Mobile.Core;

namespace Libation.Mobile.Rust;

/// <summary>
/// Downloads one purchased audiobook the way LibriSync does: ask Audible for a licence, fetch the
/// encrypted file with the Rust download manager, unlock it with ffmpeg (audio copied, not
/// re-encoded), tag it, and verify it plays through. The result is a plain M4B in the working folder.
/// </summary>
public sealed partial class RustAudiobookDownloader(
    IRustNativeBridge bridge,
    RustAccountStore accounts,
    IFfmpegRunner ffmpeg,
    string databasePath,
    string workDirectory,
    TimeProvider clock,
    HttpClient? coverClient = null,
    TimeSpan? pollInterval = null,
    IRustAccountSource? accountSource = null)
{
    // Audiobooks are far larger than this; a smaller file is an empty or error response.
    private const long MinimumEncryptedBytes = 64 * 1024;
    private const long MaximumCoverBytes = 10 * 1024 * 1024;
    private static readonly HttpClient SharedCoverClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);

    public async Task<DownloadedAudiobook> DownloadAsync(
        AudiobookDownloadRequest request,
        IProgress<AudiobookDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var metadata = request.Metadata;
        if (!AsinPattern().IsMatch(metadata.Asin))
            throw new ArgumentException("The Audible product id is not valid.", nameof(request));

        Directory.CreateDirectory(workDirectory);
        DiagnosticLog.Phase = "licence";
        DiagnosticLog.Write($"download start asin={metadata.Asin} {DiagnosticLog.Memory()} {DiagnosticLog.FreeSpace(workDirectory)}");
        progress?.Report(new AudiobookDownloadProgress(DownloadStage.Licensing, null));

        var account = await LoadFreshAccountAsync(cancellationToken).ConfigureAwait(false);
        var license = await RequestLicenseAsync(account, request, cancellationToken).ConfigureAwait(false);

        DiagnosticLog.Write($"licence ok ext={license.FileExtension} bytes={license.TotalBytes} plain={license.IsPlainAudio}");
        var encryptedPath = Path.Combine(workDirectory, $"{metadata.Asin}.{license.FileExtension}");
        var outputPath = Path.Combine(workDirectory, $"{metadata.Asin}.{(license.IsPlainAudio ? "mp3" : "m4b")}");
        var coverPath = Path.Combine(workDirectory, $"{metadata.Asin}.cover.jpg");
        var progressPath = Path.Combine(workDirectory, $"{metadata.Asin}.progress");

        var task = new ResumeState();
        var keepForResume = false;
        var allowResume = true;
        try
        {
            while (true)
            {
                try
                {
                    DiagnosticLog.Phase = "download";
                    await DownloadEncryptedFileAsync(license, metadata, encryptedPath, task, allowResume, progress, cancellationToken)
                        .ConfigureAwait(false);
                    DiagnosticLog.Write($"download finished {DiagnosticLog.Memory()}");

                    if (license.IsPlainAudio)
                    {
                        // Podcast-style MP3 downloads carry no DRM, so there is nothing to unlock.
                        if (!string.Equals(encryptedPath, outputPath, StringComparison.Ordinal))
                            File.Move(encryptedPath, outputPath, overwrite: true);
                    }
                    else
                    {
                        var hasCover = await TryDownloadCoverAsync(metadata.CoverUrl, coverPath, cancellationToken)
                            .ConfigureAwait(false);
                        DiagnosticLog.Phase = "unlock";
                        await DecryptAsync(license, metadata, encryptedPath, outputPath,
                            hasCover ? coverPath : null, progressPath, progress, cancellationToken).ConfigureAwait(false);
                        TryDelete(encryptedPath);
                        DiagnosticLog.Write($"unlock finished output={SafeLength(outputPath)}B {DiagnosticLog.Memory()}");

                        progress?.Report(new AudiobookDownloadProgress(DownloadStage.Validating, null));
                        DiagnosticLog.Phase = "validate";
                        await ValidateAsync(outputPath, cancellationToken).ConfigureAwait(false);
                        DiagnosticLog.Write("validate finished");
                    }

                    DiagnosticLog.Phase = "handover";
                    return new DownloadedAudiobook(outputPath, new FileInfo(outputPath).Length);
                }
                catch (Exception) when (allowResume && !cancellationToken.IsCancellationRequested && task.ResumedFromEarlierAttempt)
                {
                    // A leftover from an earlier attempt did not work out (expired link, different key).
                    // Throw it away and download the book again from the start, once.
                    allowResume = false;
                    TryDelete(outputPath);
                    TryDelete(encryptedPath);
                    if (task.Value is { } staleId) await TryCancelTaskAsync(staleId).ConfigureAwait(false);
                    task.Value = null;
                    task.ResumedFromEarlierAttempt = false;
                    progress?.Report(new AudiobookDownloadProgress(DownloadStage.Licensing, null));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DiagnosticLog.Write("download paused/cancelled");
            // Pause: keep what has been downloaded so Resume carries on from the same spot.
            keepForResume = task.Value is not null && File.Exists(encryptedPath);
            if (keepForResume) await TryPauseTaskAsync(task.Value!).ConfigureAwait(false);
            TryDelete(outputPath);
            if (!keepForResume) TryDelete(encryptedPath);
            throw;
        }
        catch (Exception failure)
        {
            DiagnosticLog.Write($"download failed phase={DiagnosticLog.Phase}: {failure.GetType().Name}: {failure.Message}");
            // A half-finished book is useless and a retry starts clean.
            TryDelete(outputPath);
            TryDelete(encryptedPath);
            throw;
        }
        finally
        {
            TryDelete(coverPath);
            TryDelete(progressPath);
            // Rust keeps every task row (and its file) until told otherwise; cancelling removes both.
            if (!keepForResume && task.Value is { } taskId) await TryCancelTaskAsync(taskId).ConfigureAwait(false);
        }
    }

    private async Task TryPauseTaskAsync(string taskId)
    {
        try
        {
            await bridge.CallAsync("PauseDownload", new JsonObject
            {
                ["db_path"] = databasePath,
                ["task_id"] = taskId
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) { /* The row stays resumable either way. */ }
    }

    private async Task TryCancelTaskAsync(string taskId)
    {
        try
        {
            await bridge.CallAsync("CancelDownload", new JsonObject
            {
                ["db_path"] = databasePath,
                ["task_id"] = taskId
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) { /* Best effort: the row may already be gone. */ }
    }

    private readonly record struct ExistingTask(string TaskId, string Status);

    private sealed class ResumeState
    {
        public string? Value { get; set; }
        public bool ResumedFromEarlierAttempt { get; set; }
    }

    /// <summary>Finds a paused or interrupted transfer of this book whose file is still on disk.</summary>
    private async Task<ExistingTask?> FindResumableTaskAsync(string asin, string encryptedPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(encryptedPath)) return null;
        JsonElement listing;
        try
        {
            listing = await bridge.CallAsync("ListDownloadTasks", new JsonObject { ["db_path"] = databasePath },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RustBridgeException) { return null; }

        if (!listing.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array) return null;
        ExistingTask? match = null;
        foreach (var task in tasks.EnumerateArray())
        {
            if (!task.TryGetProperty("asin", out var a)
                || !string.Equals(a.GetString(), asin, StringComparison.OrdinalIgnoreCase)) continue;
            if (!task.TryGetProperty("task_id", out var id) || id.GetString() is not { } taskId) continue;
            var status = task.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            if (match is null && status is "paused" or "queued" or "downloading" or "failed" or "completed")
            {
                match = new ExistingTask(taskId, status);
                continue;
            }
            // Any extra rows for the same book are noise; remove them.
            await TryCancelTaskAsync(taskId).ConfigureAwait(false);
        }
        return match;
    }

    /// <summary>Removes leftovers from an earlier attempt so Rust cannot restart a stale transfer.</summary>
    private async Task ClearStaleTasksAsync(string asin, CancellationToken cancellationToken)
    {
        JsonElement listing;
        try
        {
            listing = await bridge.CallAsync("ListDownloadTasks", new JsonObject { ["db_path"] = databasePath },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RustBridgeException) { return; }

        if (!listing.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array) return;
        foreach (var task in tasks.EnumerateArray())
        {
            var sameBook = task.TryGetProperty("asin", out var a)
                && string.Equals(a.GetString(), asin, StringComparison.OrdinalIgnoreCase);
            if (sameBook && task.TryGetProperty("task_id", out var id) && id.GetString() is { } taskId)
                await TryCancelTaskAsync(taskId).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject> LoadFreshAccountAsync(CancellationToken cancellationToken)
    {
        if (accountSource is not null)
            return await accountSource.LoadFreshAsync(cancellationToken).ConfigureAwait(false);

        var account = await accounts.LoadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No saved Audible identity was found. Sign in to Audible first.");
        return RustTokenRefresher.NeedsRefresh(account, clock)
            ? await RustTokenRefresher.RefreshAsync(bridge, accounts, account, clock, cancellationToken).ConfigureAwait(false)
            : account;
    }

    private async Task<AudiobookLicense> RequestLicenseAsync(
        JsonObject account, AudiobookDownloadRequest request, CancellationToken cancellationToken)
    {
        JsonElement data;
        try
        {
            data = await bridge.CallAsync("GetDownloadLicense", new JsonObject
            {
                ["accountJson"] = account.ToJsonString(),
                ["asin"] = request.Metadata.Asin,
                ["quality"] = request.Quality
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RustBridgeException exception) when (exception.ErrorCode?.StartsWith("license_", StringComparison.Ordinal) == true)
        {
            var throttled = exception.ErrorCode == "license_throttled";
            throw new AudibleLicenseException(
                throttled
                    ? "Audible is limiting download requests right now. Try again in a while."
                    : "Audible refused to license this title for download.",
                throttled);
        }

        return ParseLicense(data);
    }

    public static AudiobookLicense ParseLicense(JsonElement data)
    {
        string Text(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty : string.Empty;

        if (!Uri.TryCreate(Text("download_url"), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Audible returned an invalid download address.");

        var fileType = Text("file_type").ToLowerInvariant();
        if (fileType is not ("aaxc" or "aax" or "mp3"))
            throw new InvalidOperationException("Audible returned an unsupported file type.");

        var extension = Text("file_extension").ToLowerInvariant();
        if (!ExtensionPattern().IsMatch(extension))
            extension = fileType == "mp3" ? "mp3" : "aax";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (data.TryGetProperty("request_headers", out var h) && h.ValueKind == JsonValueKind.Object)
            foreach (var header in h.EnumerateObject())
                if (header.Value.ValueKind == JsonValueKind.String)
                    headers[header.Name] = header.Value.GetString() ?? string.Empty;

        var totalBytes = data.TryGetProperty("total_bytes", out var t) && t.TryGetInt64(out var bytes) && bytes > 0 ? bytes : 0;
        var key = Text("aaxc_key");
        var iv = Text("aaxc_iv");
        var activation = Text("activation_bytes");

        if (fileType == "aaxc" && (key.Length == 0 || iv.Length == 0))
            throw new InvalidOperationException("Audible did not return a decryption key for this title.");
        if (fileType == "aax" && activation.Length == 0)
            throw new InvalidOperationException("Audible did not return activation bytes for this title.");

        return new AudiobookLicense(
            uri, totalBytes, fileType, extension,
            key.Length == 0 ? null : key,
            iv.Length == 0 ? null : iv,
            activation.Length == 0 ? null : activation,
            headers);
    }

    private async Task DownloadEncryptedFileAsync(
        AudiobookLicense license,
        AudiobookMetadata metadata,
        string encryptedPath,
        ResumeState taskHolder,
        bool allowResume,
        IProgress<AudiobookDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        await bridge.CallAsync("InitDatabase", new JsonObject { ["db_path"] = databasePath }, cancellationToken)
            .ConfigureAwait(false);
        var existing = allowResume
            ? await FindResumableTaskAsync(metadata.Asin, encryptedPath, cancellationToken).ConfigureAwait(false)
            : null;
        if (existing is null)
            await ClearStaleTasksAsync(metadata.Asin, cancellationToken).ConfigureAwait(false);

        string taskId;
        if (existing is { } found)
        {
            taskId = found.TaskId;
            taskHolder.Value = taskId;
            taskHolder.ResumedFromEarlierAttempt = true;
            if (found.Status == "completed")
            {
                var done = new FileInfo(encryptedPath);
                progress?.Report(new AudiobookDownloadProgress(DownloadStage.Downloading, 100, done.Length, done.Length));
                return;
            }
            if (found.Status is "paused" or "failed")
                await bridge.CallAsync("ResumeDownload", new JsonObject
                {
                    ["db_path"] = databasePath,
                    ["task_id"] = taskId
                }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // A fresh transfer must not start on top of a stale partial file from an earlier attempt.
            TryDelete(encryptedPath);
            var headers = new JsonObject();
            foreach (var (name, value) in license.RequestHeaders) headers[name] = value;

            var enqueued = await bridge.CallAsync("EnqueueDownload", new JsonObject
            {
                ["db_path"] = databasePath,
                ["asin"] = metadata.Asin,
                ["title"] = metadata.Title,
                ["download_url"] = license.DownloadUri.AbsoluteUri,
                ["total_bytes"] = license.TotalBytes,
                ["download_path"] = encryptedPath,
                // Left empty on purpose: the file is not a finished book until it has been unlocked.
                ["output_path"] = string.Empty,
                ["request_headers"] = headers
            }, cancellationToken).ConfigureAwait(false);

            taskId = enqueued.GetProperty("task_id").GetString()
                ?? throw new InvalidOperationException("The download manager returned no task id.");
            taskHolder.Value = taskId;
        }

        {
            await bridge.CallAsync("StartPendingDownloads", new JsonObject { ["db_path"] = databasePath },
                cancellationToken).ConfigureAwait(false);

            progress?.Report(new AudiobookDownloadProgress(DownloadStage.Downloading, 0, 0, license.TotalBytes > 0 ? license.TotalBytes : null));
            while (true)
            {
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
                var task = await bridge.CallAsync("GetDownloadTask", new JsonObject
                {
                    ["db_path"] = databasePath,
                    ["task_id"] = taskId
                }, cancellationToken).ConfigureAwait(false);

                var status = task.TryGetProperty("status", out var s) ? s.GetString() : null;
                var received = task.TryGetProperty("bytes_downloaded", out var b) && b.TryGetInt64(out var r) ? r : 0;
                var total = task.TryGetProperty("total_bytes", out var tb) && tb.TryGetInt64(out var tt) && tt > 0 ? tt
                    : license.TotalBytes > 0 ? license.TotalBytes : 0;

                switch (status)
                {
                    case "completed":
                        var info = new FileInfo(encryptedPath);
                        if (!info.Exists || info.Length < MinimumEncryptedBytes)
                            throw new InvalidDataException("The download finished but the file is empty or incomplete.");
                        progress?.Report(new AudiobookDownloadProgress(DownloadStage.Downloading, 100, info.Length, info.Length));
                        return;
                    case "failed":
                        // The Rust error text can include signed URLs, so it is not surfaced.
                        throw new HttpRequestException("The download failed.");
                    case "cancelled":
                        throw new OperationCanceledException("The download was cancelled.");
                    default:
                        progress?.Report(new AudiobookDownloadProgress(
                            DownloadStage.Downloading,
                            total > 0 ? Math.Min(100d, received * 100d / total) : null,
                            received,
                            total > 0 ? total : null));
                        break;
                }
            }
        }
    }

    private async Task DecryptAsync(
        AudiobookLicense license,
        AudiobookMetadata metadata,
        string encryptedPath,
        string outputPath,
        string? coverPath,
        string progressPath,
        IProgress<AudiobookDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        TryDelete(progressPath);
        var arguments = FfmpegCommandBuilder.BuildDecrypt(new DecryptOptions(
            encryptedPath, outputPath, license.AaxcKey, license.AaxcIv, license.ActivationBytes,
            coverPath, progressPath, metadata));

        DiagnosticLog.Write($"ffmpeg unlock start input={SafeLength(encryptedPath)}B cover={coverPath is not null} durationSeconds={metadata.DurationSeconds}");
        progress?.Report(new AudiobookDownloadProgress(DownloadStage.Decrypting, 0));
        using var stopMonitor = new CancellationTokenSource();
        var monitor = MonitorProgressAsync(progressPath, metadata.DurationSeconds, encryptedPath, outputPath, progress, stopMonitor.Token);
        using var ffmpegCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stalled = false;
        var guard = Task.Run(async () =>
        {
            // If the unlocked file stops growing for a full minute, the phone's storage or ffmpeg is
            // stuck. Stop it and fail clearly instead of leaving the book "Unlocking" forever.
            long lastLength = -1;
            var lastGrowth = DateTime.UtcNow;
            try
            {
                while (!stopMonitor.IsCancellationRequested)
                {
                    await Task.Delay(2000, stopMonitor.Token).ConfigureAwait(false);
                    var length = SafeLength(outputPath);
                    if (length != lastLength) { lastLength = length; lastGrowth = DateTime.UtcNow; continue; }
                    if (DateTime.UtcNow - lastGrowth < TimeSpan.FromSeconds(60)) continue;
                    stalled = true;
                    DiagnosticLog.Write($"unlock stalled: output stuck at {length}B for 60s, stopping ffmpeg");
                    await ffmpegCancellation.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
            catch (OperationCanceledException) { }
        });
        FfmpegResult result;
        try
        {
            result = await ffmpeg.RunAsync(arguments, ffmpegCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stalled && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidDataException("Unlocking stopped making progress, so it was cancelled. Free some storage space and retry.");
        }
        finally
        {
            await stopMonitor.CancelAsync().ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
            await guard.ConfigureAwait(false);
        }

        DiagnosticLog.Write($"ffmpeg unlock exit={result.ExitCode} logTail={Tail(result.Log)}");
        if (!result.Succeeded || !File.Exists(outputPath))
            throw new InvalidDataException($"The audiobook could not be unlocked (ffmpeg code {result.ExitCode}). The download may be corrupt.");
        progress?.Report(new AudiobookDownloadProgress(DownloadStage.Decrypting, 100));
    }

    private static async Task MonitorProgressAsync(
        string progressPath, double? durationSeconds, string inputPath, string outputPath,
        IProgress<AudiobookDownloadProgress>? progress, CancellationToken stop)
    {
        if (progress is null) return;
        try
        {
            long inputLength = 0;
            try { inputLength = new FileInfo(inputPath).Length; } catch (IOException) { }
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(500, stop).ConfigureAwait(false);
                double? percent = null;
                if (durationSeconds is > 0 && FfmpegProgressReader.TryReadSeconds(progressPath) is { } seconds)
                    percent = seconds / durationSeconds.Value * 100d;
                else if (inputLength > 0)
                {
                    // The audio is copied, not re-encoded, so the unlocked file ends up about as big
                    // as the download. Its growth is a steady measure of progress.
                    try { percent = new FileInfo(outputPath).Length * 100d / inputLength; }
                    catch (IOException) { }
                }
                DiagnosticLog.Write($"unlock tick output={SafeLength(outputPath)}B percent={percent?.ToString("0.0") ?? "?"} {DiagnosticLog.Memory()}");
                if (percent is { } p)
                    progress.Report(new AudiobookDownloadProgress(DownloadStage.Decrypting, Math.Clamp(p, 0d, 99d)));
            }
        }
        catch (OperationCanceledException) { /* Normal: decrypt finished. */ }
    }

    private async Task ValidateAsync(string outputPath, CancellationToken cancellationToken)
    {
        DiagnosticLog.Write("ffmpeg validate start");
        var result = await ffmpeg.RunAsync(FfmpegCommandBuilder.BuildValidate(outputPath), cancellationToken)
            .ConfigureAwait(false);
        DiagnosticLog.Write($"ffmpeg validate exit={result.ExitCode} logTail={Tail(result.Log)}");
        if (!result.Succeeded || ContainsDecodeError(result.Log))
            throw new InvalidDataException("The decrypted audio failed validation.");
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch (Exception) { return -1; }
    }

    private static string Tail(string? log)
    {
        if (string.IsNullOrWhiteSpace(log)) return "(none)";
        var text = log.Replace('\r', ' ').Replace('\n', ' ');
        return text.Length <= 300 ? text : "…" + text[^300..];
    }

    public static bool ContainsDecodeError(string? log)
        => !string.IsNullOrWhiteSpace(log) && DecodeErrorPattern().IsMatch(log);

    private async Task<bool> TryDownloadCoverAsync(string url, string path, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        try
        {
            var client = coverClient ?? SharedCoverClient;
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            if (response.Content.Headers.ContentLength > MaximumCoverBytes) return false;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var target = File.Create(path);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaximumCoverBytes) { target.Close(); TryDelete(path); return false; }
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return total > 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // The cover is optional; the book is still worth having without it.
            TryDelete(path);
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [GeneratedRegex("^[A-Za-z0-9]{6,20}$")]
    private static partial Regex AsinPattern();

    [GeneratedRegex("^[a-z0-9]{1,8}$")]
    private static partial Regex ExtensionPattern();

    [GeneratedRegex("error|invalid|corrupt|failed|truncated", RegexOptions.IgnoreCase)]
    private static partial Regex DecodeErrorPattern();
}
