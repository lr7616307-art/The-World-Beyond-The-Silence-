namespace Libation.Mobile.Rust;

/// <summary>Result of one ffmpeg run. <see cref="Log"/> holds only what ffmpeg printed.</summary>
public sealed record FfmpegResult(int ExitCode, string Log)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>
/// Runs ffmpeg with an argument list (no shell, so no quoting). On Android this is the
/// ffmpeg-kit library that LibriSync ships; tests substitute a fake.
/// </summary>
public interface IFfmpegRunner
{
    /// <summary>Cancelling the token stops the running ffmpeg process.</summary>
    Task<FfmpegResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
}
