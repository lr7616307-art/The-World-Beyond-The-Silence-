namespace Libation.Mobile.Rust;

/// <summary>What to unlock: the downloaded Audible file and the key material from the licence.</summary>
public sealed record DecryptRequest(
    string InputPath,
    string OutputPath,
    string? ActivationBytes,
    string? AaxcKey,
    string? AaxcIv);

/// <summary>Turns a downloaded Audible file (AAX or AAXC) into a plain, playable M4B.</summary>
public interface IAudiobookDecryptor
{
    /// <summary>Reports the percentage finished (0 to 100) as the book is unlocked.</summary>
    Task DecryptAsync(DecryptRequest request, IProgress<double>? percent, CancellationToken cancellationToken = default);

    /// <summary>Throws <see cref="InvalidDataException"/> if the unlocked file is not a complete, readable M4B.</summary>
    Task ValidateAsync(string path, CancellationToken cancellationToken = default);
}
