namespace Libation.Mobile.Core.ArchiveOrg;

/// <summary>
/// Conservatively evaluates Archive.org metadata. Licence text is retained as
/// descriptive metadata and is never treated as an access grant.
/// </summary>
public sealed class ArchiveOrgAccessService : IArchiveOrgAccessService
{
    public Task<ArchiveOrgAccessDecision> EvaluateItemAccessAsync(
        ArchiveOrgItemMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        cancellationToken.ThrowIfCancellationRequested();

        var itemUri = BuildItemUri(metadata.Identifier);
        var signals = ReadSignals(metadata.AdditionalMetadata);

        if (metadata.AccessStatus == ArchiveOrgAccessStatus.Unavailable || signals.Unavailable)
            return Result(ArchiveOrgAccessStatus.Unavailable, false,
                "Archive.org reports this item as unavailable.", itemUri);

        if (metadata.AccessStatus == ArchiveOrgAccessStatus.Restricted || signals.Restricted)
            return Result(ArchiveOrgAccessStatus.Restricted, false,
                "The item is restricted. Use the official Archive.org item page.", itemUri);

        if (signals.BorrowRequired || metadata.AccessStatus == ArchiveOrgAccessStatus.Authenticated)
            return Task.FromResult(new ArchiveOrgAccessDecision(
                ArchiveOrgAccessStatus.Authenticated, false,
                signals.BorrowRequired
                    ? "Borrowing or an authenticated loan is required; restricted media will not be extracted."
                    : "Authentication is required. No download permission has been established.",
                RequiresAuthentication: true, AccessUri: itemUri));

        if (signals.Downloadable || signals.Streamable)
            return Result(ArchiveOrgAccessStatus.Public, true,
                signals.Downloadable
                    ? "Explicit metadata indicates direct public file access."
                    : "Explicit metadata indicates streaming access only.",
                itemUri);

        return Result(ArchiveOrgAccessStatus.Unknown, false,
            "Available metadata does not establish download, streaming, or borrowing permission.",
            itemUri);
    }

    public async Task<ArchiveOrgAccessDecision> EvaluateFileAccessAsync(
        ArchiveOrgItemMetadata metadata,
        ArchiveOrgFile file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(file);
        cancellationToken.ThrowIfCancellationRequested();

        var itemUri = BuildItemUri(metadata.Identifier);
        if (string.IsNullOrWhiteSpace(file.Name))
            return await Result(ArchiveOrgAccessStatus.Unknown, false,
                "The file has no usable name or stable file reference.", itemUri).ConfigureAwait(false);

        if (file.IsPrivate == true || IsTrue(file.AdditionalMetadata, "private", "is_private"))
            return await Result(ArchiveOrgAccessStatus.Restricted, false,
                "Archive.org marks this file as private.", itemUri).ConfigureAwait(false);

        if (file.IsEncrypted == true || IsTrue(file.AdditionalMetadata, "encrypted", "is_encrypted", "is_dark"))
            return await Result(ArchiveOrgAccessStatus.Restricted, false,
                "The file is marked encrypted or dark/restricted; no extraction or DRM circumvention is attempted.",
                itemUri).ConfigureAwait(false);

        var fileSignals = ReadSignals(file.AdditionalMetadata);
        if (fileSignals.BorrowRequired)
            return new ArchiveOrgAccessDecision(
                ArchiveOrgAccessStatus.Authenticated, false,
                "This file requires an authenticated Archive.org loan.",
                RequiresAuthentication: true, AccessUri: itemUri);

        if (fileSignals.Restricted)
            return await Result(ArchiveOrgAccessStatus.Restricted, false,
                "File metadata indicates restricted access.", itemUri).ConfigureAwait(false);

        if (fileSignals.Unavailable)
            return await Result(ArchiveOrgAccessStatus.Unavailable, false,
                "File metadata indicates that this resource is unavailable.", itemUri).ConfigureAwait(false);

        var itemDecision = await EvaluateItemAccessAsync(metadata, cancellationToken).ConfigureAwait(false);
        if (itemDecision.Status is ArchiveOrgAccessStatus.Restricted or
            ArchiveOrgAccessStatus.Authenticated or ArchiveOrgAccessStatus.Unavailable)
            return itemDecision with
            {
                Reason = "Item-level restrictions take precedence over file metadata. " + itemDecision.Reason,
                AccessUri = itemUri
            };

        // An explicit file-level grant is sufficient when the item is otherwise unknown;
        // item-level visibility alone is never sufficient to grant access to a file.
        if (fileSignals.Downloadable || fileSignals.Streamable)
            return new ArchiveOrgAccessDecision(
                ArchiveOrgAccessStatus.Public, true,
                fileSignals.Downloadable
                    ? "Explicit file metadata indicates direct download access."
                    : "Explicit file metadata indicates streaming access.",
                RequiresAuthentication: false, AccessUri: itemUri);

        return await Result(ArchiveOrgAccessStatus.Unknown, false,
            "Item metadata may be accessible, but this file has no explicit access indicator.",
            itemUri).ConfigureAwait(false);
    }

    private static ItemSignals ReadSignals(IReadOnlyDictionary<string, string>? values)
    {
        var restricted = IsTrue(values, "restricted", "access_restricted", "is_restricted", "is_dark");
        var unavailable = IsTrue(values, "unavailable", "is_unavailable", "deleted", "is_deleted");
        var borrow = IsTrue(values, "borrow_required", "loan_required", "is_lendable", "lending_required") ||
                     IsBorrowValue(GetValue(values, "access", "access_type", "availability"));
        var downloadable = IsTrue(values, "downloadable", "download_allowed", "allow_download", "public_download");
        var streamable = IsTrue(values, "streamable", "stream_allowed", "allow_stream", "public_stream");
        return new ItemSignals(restricted, unavailable, borrow, downloadable, streamable);
    }

    private static Task<ArchiveOrgAccessDecision> Result(
        ArchiveOrgAccessStatus status, bool allowed, string reason, Uri itemUri)
        => Task.FromResult(new ArchiveOrgAccessDecision(
            status, allowed, reason, RequiresAuthentication: false, AccessUri: itemUri));

    private static Uri BuildItemUri(string identifier)
        => new("https://archive.org/details/" + Uri.EscapeDataString(identifier?.Trim() ?? string.Empty));

    private static bool IsTrue(IReadOnlyDictionary<string, string>? values, params string[] keys)
    {
        var value = GetValue(values, keys);
        return value is not null &&
            (value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
             value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
             value.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBorrowValue(string? value)
        => value is not null &&
           (value.Equals("borrow", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("loan", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("borrow-only", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("borrow_only", StringComparison.OrdinalIgnoreCase));

    private static string? GetValue(IReadOnlyDictionary<string, string>? values, params string[] keys)
    {
        if (values is null) return null;
        foreach (var key in keys)
            foreach (var pair in values)
                if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(pair.Value))
                    return pair.Value.Trim();
        return null;
    }

    private sealed record ItemSignals(
        bool Restricted, bool Unavailable, bool BorrowRequired, bool Downloadable, bool Streamable);
}
