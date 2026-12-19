using System.Text.Json;
using System.Text.Json.Nodes;
using Libation.Mobile.Core;
using Libation.Mobile.Rust;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudiobookDownloaderTests : IDisposable
{
    private const string Key = "00112233445566778899aabbccddeeff";
    private const string Iv = "ffeeddccbbaa99887766554433221100";
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dl-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private static AudiobookMetadata Metadata(string asin = "B0ABCDEF12") =>
        new(asin, "A Title", "An Author", "A Narrator", "A Series", "About it", "", 600);

    // ---- licence parsing ----

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void ParseLicense_ReadsAaxcLicense()
    {
        var license = RustAudiobookDownloader.ParseLicense(Json($$$"""
            {"download_url":"https://cdn.audible.com/x","total_bytes":123,"file_type":"AAXC","file_extension":"aaxc",
             "aaxc_key":"{{{Key}}}","aaxc_iv":"{{{Iv}}}","request_headers":{"User-Agent":"Audible"}}
            """));
        Assert.Equal("aaxc", license.FileType);
        Assert.Equal(123, license.TotalBytes);
        Assert.Equal(Key, license.AaxcKey);
        Assert.Equal("Audible", license.RequestHeaders["user-agent"]);
        Assert.False(license.IsPlainAudio);
    }

    [Theory]
    [InlineData("""{"download_url":"http://x/y","file_type":"aaxc","aaxc_key":"a","aaxc_iv":"b"}""")]
    [InlineData("""{"download_url":"https://x/y","file_type":"flac"}""")]
    [InlineData("""{"download_url":"https://x/y","file_type":"aaxc"}""")]
    [InlineData("""{"download_url":"https://x/y","file_type":"aax"}""")]
    [InlineData("""{}""")]
    public void ParseLicense_RejectsUnusableLicences(string json)
    {
        Assert.Throws<InvalidOperationException>(() => RustAudiobookDownloader.ParseLicense(Json(json)));
    }

    // ---- downloader ----

    private async Task<(RustAudiobookDownloader Downloader, DownloadBridge Bridge, FakeDecryptor Decryptor)> Create(
        DownloadBridge? bridge = null, FakeDecryptor? decryptor = null)
    {
        bridge ??= new DownloadBridge();
        decryptor ??= new FakeDecryptor();
        var accounts = new RustAccountStore(new MemorySecrets());
        await accounts.SaveAsync(new JsonObject
        {
            ["identity"] = new JsonObject
            {
                ["access_token"] = new JsonObject { ["expires_at"] = Now.AddHours(5).ToString("O") }
            }
        });
        var downloader = new RustAudiobookDownloader(
            bridge, accounts, decryptor, Path.Combine(_folder, "db.sqlite"), _folder,
            new FixedClock(Now), pollInterval: TimeSpan.FromMilliseconds(5))
        {
            NetworkPatience = TimeSpan.FromMilliseconds(50)
        };
        return (downloader, bridge, decryptor);
    }

    [Fact]
    public async Task Download_LicensesDownloadsDecryptsAndValidates()
    {
        var (downloader, bridge, decryptor) = await Create();
        var reports = new List<AudiobookDownloadProgress>();

        var result = await downloader.DownloadAsync(
            new AudiobookDownloadRequest(Metadata()), new ListProgress(reports));

        Assert.Equal(Path.Combine(_folder, "B0ABCDEF12.m4b"), result.FilePath);
        Assert.True(File.Exists(result.FilePath));
        Assert.False(File.Exists(Path.Combine(_folder, "B0ABCDEF12.aaxc")));
        Assert.Equal(["GetDownloadLicense", "InitDatabase", "ListDownloadTasks", "CancelDownload", "EnqueueDownload",
                "StartPendingDownloads", "GetDownloadTask"],
            bridge.Calls.Distinct().ToArray());
        // The earlier attempt's task and this one are both removed from Rust's download table.
        Assert.Contains("old-task", bridge.CancelledTaskIds);
        Assert.Contains("task-1", bridge.CancelledTaskIds);
        Assert.Single(decryptor.Requests);
        Assert.Equal(Key, decryptor.Requests[0].AaxcKey);
        Assert.Equal(Iv, decryptor.Requests[0].AaxcIv);
        Assert.Equal(1, decryptor.Validations);
        Assert.Contains(reports, r => r.Stage == DownloadStage.Licensing);
        Assert.Contains(reports, r => r.Stage == DownloadStage.Downloading);
        Assert.Contains(reports, r => r.Stage == DownloadStage.Decrypting);
        Assert.Contains(reports, r => r.Stage == DownloadStage.Validating);
        Assert.DoesNotContain(Directory.GetFiles(_folder), f => f.EndsWith(".progress") || f.EndsWith(".cover.jpg"));
    }

    [Fact]
    public async Task Download_RejectsBadAsinWithoutCallingRust()
    {
        var (downloader, bridge, _) = await Create();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata("../x"))));
        Assert.Empty(bridge.Calls);
    }

    [Fact]
    public async Task Download_ThrottledLicenceIsReportedAsThrottled()
    {
        var (downloader, _, _) = await Create(new DownloadBridge { LicenseErrorCode = "license_throttled" });
        var ex = await Assert.ThrowsAsync<AudibleLicenseException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata())));
        Assert.True(ex.IsThrottled);
    }

    [Fact]
    public async Task Download_FailedTransferThrowsAndLeavesNoFiles()
    {
        var (downloader, _, _) = await Create(new DownloadBridge { FinalStatus = "failed" });
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata())));
        Assert.DoesNotContain(Directory.GetFiles(_folder), f => f.Contains("B0ABCDEF12"));
    }

    [Fact]
    public async Task Download_DecryptFailureDeletesEncryptedAndOutputFiles()
    {
        var (downloader, _, _) = await Create(decryptor: new FakeDecryptor { FailDecrypt = true });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata())));
        Assert.DoesNotContain(Directory.GetFiles(_folder), f => f.Contains("B0ABCDEF12"));
    }

    [Fact]
    public async Task Download_ValidationErrorDeletesOutput()
    {
        var (downloader, _, _) = await Create(decryptor: new FakeDecryptor { FailValidate = true });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata())));
        Assert.DoesNotContain(Directory.GetFiles(_folder), f => f.Contains("B0ABCDEF12"));
    }

    [Fact]
    public async Task Download_TinyFileIsTreatedAsIncomplete()
    {
        var (downloader, _, _) = await Create(new DownloadBridge { FileBytes = 100 });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata())));
    }

    [Fact]
    public async Task Download_CancelStopsRustDownload()
    {
        var bridge = new DownloadBridge { FinalStatus = "downloading" };
        var (downloader, _, _) = await Create(bridge);
        using var cts = new CancellationTokenSource();
        var cancelWhenTransferStarts = new CancelOnStageProgress(cts, DownloadStage.Downloading);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata()), cancelWhenTransferStarts, cts.Token));
        Assert.Contains("EnqueueDownload", bridge.Calls);
        Assert.Contains("CancelDownload", bridge.Calls);
    }

    [Fact]
    public async Task Download_PauseKeepsPartialFileAndResumeReusesIt()
    {
        var paused = new DownloadBridge { FinalStatus = "downloading", WritePartialFile = true };
        var (downloader, _, _) = await Create(paused);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata()), cancellationToken: cts.Token));

        Assert.Contains("PauseDownload", paused.Calls);
        Assert.DoesNotContain("CancelDownload", paused.Calls.Skip(paused.Calls.ToList().IndexOf("EnqueueDownload") + 1));
        Assert.True(File.Exists(Path.Combine(_folder, "B0ABCDEF12.aaxc")));

        var resumed = new DownloadBridge { ExistingStatus = "paused", ExistingPath = Path.Combine(_folder, "B0ABCDEF12.aaxc") };
        var (second, _, _) = await Create(resumed);
        var result = await second.DownloadAsync(new AudiobookDownloadRequest(Metadata()));

        Assert.True(File.Exists(result.FilePath));
        Assert.Contains("ResumeDownload", resumed.Calls);
        Assert.DoesNotContain("EnqueueDownload", resumed.Calls);
    }

    [Fact]
    public async Task Download_PlainMp3SkipsDecryption()
    {
        var (downloader, _, decryptor) = await Create(new DownloadBridge { FileType = "mp3", Extension = "mp3" });
        var result = await downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata()));
        Assert.EndsWith(".mp3", result.FilePath);
        Assert.Empty(decryptor.Requests);
    }

    // ---- fakes ----

    private sealed class ListProgress(List<AudiobookDownloadProgress> list) : IProgress<AudiobookDownloadProgress>
    {
        public void Report(AudiobookDownloadProgress value) { lock (list) list.Add(value); }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new();
        public Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
        { _values[key] = value; return Task.CompletedTask; }
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(_values.TryGetValue(key, out var v) ? v : null);
        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        { _values.Remove(key); return Task.CompletedTask; }
    }

    private sealed class CancelOnStageProgress(CancellationTokenSource cancellation, DownloadStage target) : IProgress<AudiobookDownloadProgress>
    {
        public void Report(AudiobookDownloadProgress value)
        {
            if (value.Stage == target) cancellation.Cancel();
        }
    }

    private sealed class FakeDecryptor : IAudiobookDecryptor
    {
        public List<DecryptRequest> Requests { get; } = [];
        public int Validations { get; private set; }
        public bool FailDecrypt { get; init; }
        public bool FailValidate { get; init; }

        public Task DecryptAsync(DecryptRequest request, IProgress<double>? percent, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (FailDecrypt) throw new InvalidDataException("bad key");
            percent?.Report(50);
            File.WriteAllBytes(request.OutputPath, new byte[2048]);
            return Task.CompletedTask;
        }

        public Task ValidateAsync(string path, CancellationToken cancellationToken = default)
        {
            Validations++;
            if (FailValidate) throw new InvalidDataException("The decrypted audio failed validation.");
            return Task.CompletedTask;
        }
    }

    private sealed class DownloadBridge : IRustNativeBridge
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];
        private string _downloadPath = "";
        private string DownloadPath => _downloadPath.Length > 0 ? _downloadPath : ExistingPath ?? "";
        public string[] Calls { get { lock (_gate) return _calls.ToArray(); } }
        public List<string> CancelledTaskIds { get; } = [];
        public string? LicenseErrorCode { get; init; }
        public string FinalStatus { get; init; } = "completed";
        public bool WritePartialFile { get; init; }
        public string? ExistingStatus { get; init; }
        public string? ExistingPath { get; init; }
        public int FileBytes { get; init; } = 200 * 1024;
        public string FileType { get; init; } = "aaxc";
        public string Extension { get; init; } = "aaxc";

        public string Invoke(string function, string parametersJson)
        {
            lock (_gate) _calls.Add(function);
            var p = JsonNode.Parse(parametersJson);
            switch (function)
            {
                case "GetDownloadLicense":
                    if (LicenseErrorCode is not null)
                        return $$"""{"success":false,"error":"nope","error_code":"{{LicenseErrorCode}}"}""";
                    return $$$"""
                        {"success":true,"data":{"download_url":"https://cdn.audible.com/book","total_bytes":{{{FileBytes}}},
                        "file_type":"{{{FileType}}}","file_extension":"{{{Extension}}}","aaxc_key":"{{{Key}}}","aaxc_iv":"{{{Iv}}}"}}
                        """;
                case "ListDownloadTasks":
                    // One stale task for the same book from an earlier attempt.
                    return """{"success":true,"data":{"tasks":[{"task_id":"old-task","asin":"B0ABCDEF12","status":"__S__"}]}}""".Replace("__S__", ExistingStatus ?? "queued");
                case "InitDatabase":
                case "StartPendingDownloads":
                case "PauseDownload":
                case "ResumeDownload":
                case "CancelDownload":
                    if (function == "CancelDownload") CancelledTaskIds.Add(p!["task_id"]!.GetValue<string>());
                    return """{"success":true,"data":{}}""";
                case "EnqueueDownload":
                    _downloadPath = p!["download_path"]!.GetValue<string>();
                    return """{"success":true,"data":{"task_id":"task-1"}}""";
                case "GetDownloadTask":
                    if (FinalStatus == "completed") File.WriteAllBytes(DownloadPath, new byte[FileBytes]);
                    else if (WritePartialFile) File.WriteAllBytes(DownloadPath, new byte[1000]);
                    return $$$"""{"success":true,"data":{"status":"{{{FinalStatus}}}","bytes_downloaded":{{{FileBytes / 2}}},"total_bytes":{{{FileBytes}}} }}""";
                default:
                    return """{"success":false,"error":"unexpected call"}""";
            }
        }
    }
}
