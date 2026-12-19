using Libation.Mobile.Core.ArchiveOrg;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class ArchiveOrgAccessServiceTests
{
    private readonly ArchiveOrgAccessService _service = new();

    [Fact]
    public async Task PublicFileManifest_AllowsDownloadAndStreaming()
    {
        var metadata = new ArchiveOrgItemMetadata("public-book",
            Files: [new ArchiveOrgFile("01.mp3")]);
        var decision = await _service.EvaluateItemAccessAsync(metadata);
        Assert.True(decision.AllowsDownload);
        Assert.True(decision.AllowsStreaming);
    }

    [Fact]
    public async Task StreamOnlyCollection_AllowsStreamingButBlocksDownload()
    {
        var metadata = new ArchiveOrgItemMetadata("stream-only",
            Collections: ["audio", "stream_only"],
            Files: [new ArchiveOrgFile("01.mp3")]);
        var decision = await _service.EvaluateItemAccessAsync(metadata);
        Assert.True(decision.IsAllowed);
        Assert.True(decision.AllowsStreaming);
        Assert.False(decision.AllowsDownload);
    }

    [Fact]
    public async Task ItemAccessRestrictedMarkerBlocksBothOperations()
    {
        var metadata = new ArchiveOrgItemMetadata("restricted",
            AdditionalMetadata: new Dictionary<string, string> { ["access-restricted-item"] = "true" },
            Files: [new ArchiveOrgFile("01.mp3")]);
        var decision = await _service.EvaluateItemAccessAsync(metadata);
        Assert.False(decision.IsAllowed);
        Assert.False(decision.AllowsDownload);
        Assert.False(decision.AllowsStreaming);
        Assert.Equal(ArchiveOrgAccessStatus.Restricted, decision.Status);
    }

    [Fact]
    public async Task PrivateOrEncryptedFileOverridesPublicItemManifest()
    {
        var metadata = new ArchiveOrgItemMetadata("public-book",
            Files: [new ArchiveOrgFile("01.mp3")]);
        var privateFile = await _service.EvaluateFileAccessAsync(metadata,
            new ArchiveOrgFile("private.mp3", IsPrivate: true));
        var encryptedFile = await _service.EvaluateFileAccessAsync(metadata,
            new ArchiveOrgFile("encrypted.mp3", IsEncrypted: true));

        Assert.False(privateFile.AllowsDownload);
        Assert.False(privateFile.AllowsStreaming);
        Assert.False(encryptedFile.AllowsDownload);
        Assert.False(encryptedFile.AllowsStreaming);
    }

    [Fact]
    public async Task ExplicitFileStreamOnlyGrantCannotBeDownloaded()
    {
        var metadata = new ArchiveOrgItemMetadata("public-book",
            Files: [new ArchiveOrgFile("stream.mp3", AdditionalMetadata:
                new Dictionary<string, string> { ["streamable"] = "true", ["downloadable"] = "false" })]);
        var decision = await _service.EvaluateFileAccessAsync(metadata,
            metadata.Files![0]);
        Assert.True(decision.AllowsStreaming);
        Assert.False(decision.AllowsDownload);
    }
}
