namespace Libation.Mobile.Core.ArchiveOrg;

/// <summary>Reads search results and complete item metadata from Archive.org.</summary>
public interface IArchiveOrgCatalogueService
{
    Task<ArchiveOrgSearchPage> SearchAsync(
        ArchiveOrgSearchQuery query,
        CancellationToken cancellationToken = default);

    Task<ArchiveOrgItemMetadata> GetMetadataAsync(
        string identifier,
        CancellationToken cancellationToken = default);
}

/// <summary>Evaluates item-level and file-level availability without bypassing restrictions.</summary>
public interface IArchiveOrgAccessService
{
    Task<ArchiveOrgAccessDecision> EvaluateItemAccessAsync(
        ArchiveOrgItemMetadata metadata,
        CancellationToken cancellationToken = default);

    Task<ArchiveOrgAccessDecision> EvaluateFileAccessAsync(
        ArchiveOrgItemMetadata metadata,
        ArchiveOrgFile file,
        CancellationToken cancellationToken = default);
}

/// <summary>Finds supported audio resources and preserves their intended chapter order.</summary>
public interface IArchiveOrgFileResolver
{
    IReadOnlyList<ArchiveOrgAudioTrack> ResolveAudioTracks(ArchiveOrgItemMetadata metadata);
}

/// <summary>Resolves a playable stream URI for a previously selected, permitted audio track.</summary>
public interface IArchiveOrgStreamingService
{
    Task<Uri> ResolveStreamUriAsync(
        ArchiveOrgItemMetadata metadata,
        ArchiveOrgAudioTrack track,
        CancellationToken cancellationToken = default);
}
