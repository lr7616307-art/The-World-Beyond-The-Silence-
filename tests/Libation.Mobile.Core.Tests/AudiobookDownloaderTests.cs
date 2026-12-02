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

    // ---- command builder ----

    [Fact]
    public void BuildDecrypt_Aaxc_PutsKeyAndIvBeforeInputAndCopiesAudio()
    {
        var args = FfmpegCommandBuilder.BuildDecrypt(new DecryptOptions(
            "in.aaxc", "out.m4b", Key, Iv, null, null, null, Metadata()));

        var input = args.ToList().IndexOf("-i");
        Assert.True(args.ToList().IndexOf("-audible_key") < input);
        Assert.True(args.ToList().IndexOf("-audible_iv") < input);
        Assert.Equal(Key, args[args.ToList().IndexOf("-audible_key") + 1]);
        Assert.Contains("-vn", args);
        Assert.Equal("copy", args[args.ToList().IndexOf("-c:a") + 1]);
        Assert.Equal("out.m4b", args[^1]);
        Assert.Contains("grouping=B0ABCDEF12", args);
        Assert.Contains("album=A Series", args);
    }

    [Fact]
    public void BuildDecrypt_Aax_UsesActivationBytes()
    {
        var args = FfmpegCommandBuilder.BuildDecrypt(new DecryptOptions(
            "in.aax", "out.m4b", null, null, "1a2b3c4d", null, null, Metadata()));
        Assert.Equal("1a2b3c4d", args[args.ToList().IndexOf("-activation_bytes") + 1]);
        Assert.DoesNotContain("-audible_key", args);
    }

    [Fact]
    public void BuildDecrypt_WithCoverAndProgress_AttachesPictureAndReportsProgress()
    {
        var args = FfmpegCommandBuilder.BuildDecrypt(new DecryptOptions(
            "in.aaxc", "out.m4b", Key, Iv, null, "cover.jpg", "p.txt", Metadata()));
        Assert.Equal(2, args.Count(a => a == "-i"));
        Assert.Contains("attached_pic", args);
        Assert.DoesNotContain("-vn", args);
        Assert.Equal("p.txt", args[args.ToList().IndexOf("-progress") + 1]);
    }

    [Theory]
    [InlineData("short", Iv)]
    [InlineData(Key, "zz")]
    [InlineData(null, null)]
    public void BuildDecrypt_RejectsBadKeys(string? key, string? iv)
    {
        Assert.Throws<ArgumentException>(() => FfmpegCommandBuilder.BuildDecrypt(new DecryptOptions(
            "in", "out", key, iv, null, null, null, Metadata())));
    }

    [Fact]
    public void BuildDecrypt_RejectsBadActivationBytes()
    {
        Assert.Throws<ArgumentException>(() => FfmpegCommandBuilder.BuildDecrypt(new DecryptOptions(
            "in", "out", null, null, "xyz", null, null, Metadata())));
    }

    [Fact]
    public void BuildValidate_DecodesToNullMuxer()
    {
        var args = FfmpegCommandBuilder.BuildValidate("book.m4b");
        Assert.Equal(["-v", "error", "-nostdin", "-threads", "1", "-i", "book.m4b", "-map", "0:a", "-t", "60", "-f", "null", "-"], args);
    }

    // ---- progress reader ----

    [Fact]
    public void ProgressReader_ReturnsLatestOutTime()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "p.txt");
        File.WriteAllText(path, "out_time_us=1000000\nprogress=continue\nout_time_us=5500000\nprogress=continue\n");
        Assert.Equal(5.5, FfmpegProgressReader.TryReadSeconds(path));
    }

    [Fact]
    public void ProgressReader_MissingOrEmptyFileIsNull()
    {
        Directory.CreateDirectory(_folder);
        Assert.Null(FfmpegProgressReader.TryReadSeconds(Path.Combine(_folder, "none.txt")));
        var empty = Path.Combine(_folder, "empty.txt");
        File.WriteAllText(empty, "");
        Assert.Null(FfmpegProgressReader.TryReadSeconds(empty));
    }

    [Fact]
    public void ProgressReader_IgnoresNotAvailableValues()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "p.txt");
        File.WriteAllText(path, "out_time_us=N/A\n");
        Assert.Null(FfmpegProgressReader.TryReadSeconds(path));
    }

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

    [Theory]
    [InlineData("ffmpeg: Invalid data found when processing input", true)]
    [InlineData("Error while decoding stream #0:0", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ContainsDecodeError_FlagsErrors(string? log, bool expected)
    {
        Assert.Equal(expected, RustAudiobookDownloader.ContainsDecodeError(log));
    }

    // ---- downloader ----

    private async Task<(RustAudiobookDownloader Downloader, DownloadBridge Bridge, FakeFfmpeg Ffmpeg)> Create(
        DownloadBridge? bridge = null, FakeFfmpeg? ffmpeg = null)
    {
        bridge ??= new DownloadBridge();
        ffmpeg ??= new FakeFfmpeg();
        var accounts = new RustAccountStore(new MemorySecrets());
        await accounts.SaveAsync(new JsonObject
        {
            ["identity"] = new JsonObject
            {
                ["access_token"] = new JsonObject { ["expires_at"] = Now.AddHours(5).ToString("O") }
            }
        });
        var downloader = new RustAudiobookDownloader(
            bridge, accounts, ffmpeg, Path.Combine(_folder, "db.sqlite"), _folder,
            new FixedClock(Now), pollInterval: TimeSpan.FromMilliseconds(5));
        return (downloader, bridge, ffmpeg);
    }

    [Fact]
    public async Task Download_LicensesDownloadsDecryptsAndValidates()
    {
        var (downloader, bridge, ffmpeg) = await Create();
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
        Assert.Equal(2, ffmpeg.Runs.Count);
        Assert.Contains("-audible_key", ffmpeg.Runs[0]);
        Assert.Equal("null", ffmpeg.Runs[1][ffmpeg.Runs[1].ToList().IndexOf("-f") + 1]);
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
        var (downloader, _, _) = await Create(ffmpeg: new FakeFfmpeg { DecryptExitCode = 1 });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata())));
        Assert.DoesNotContain(Directory.GetFiles(_folder), f => f.Contains("B0ABCDEF12"));
    }

    [Fact]
    public async Task Download_ValidationErrorDeletesOutput()
    {
        var (downloader, _, _) = await Create(ffmpeg: new FakeFfmpeg { ValidateLog = "Error while decoding" });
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
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata()), cancellationToken: cts.Token));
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
        var (downloader, _, ffmpeg) = await Create(new DownloadBridge { FileType = "mp3", Extension = "mp3" });
        var result = await downloader.DownloadAsync(new AudiobookDownloadRequest(Metadata()));
        Assert.EndsWith(".mp3", result.FilePath);
        Assert.Empty(ffmpeg.Runs);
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

    private sealed class FakeFfmpeg : IFfmpegRunner
    {
        public List<string[]> Runs { get; } = [];
        public int DecryptExitCode { get; init; }
        public string ValidateLog { get; init; } = "";

        public Task<FfmpegResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Runs.Add(arguments.ToArray());
            if (arguments.Contains("-activation_bytes") || arguments.Contains("-audible_key"))
            {
                if (DecryptExitCode == 0) File.WriteAllBytes(arguments[^1], new byte[2048]);
                return Task.FromResult(new FfmpegResult(DecryptExitCode, ""));
            }
            return Task.FromResult(new FfmpegResult(0, ValidateLog));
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
