using AAXClean;
using Libation.Mobile.Core;

namespace Libation.Mobile.Rust;

/// <summary>
/// Unlocks Audible books in managed code with AAXClean (the library Libation itself uses). The audio
/// is decrypted frame by frame and copied, never re-encoded, and no native converter is loaded, so
/// nothing can stall the app's runtime the way a long in-process ffmpeg call did.
/// </summary>
public sealed class AaxCleanDecryptor : IAudiobookDecryptor
{
    private const int BufferSize = 128 * 1024;

    public Task DecryptAsync(DecryptRequest request, IProgress<double>? percent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(async () =>
        {
            await using var input = new FileStream(
                request.InputPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
            using var file = new AaxFile(input);
            DiagnosticLog.Write($"AAXClean opened file type={file.FileType} duration={file.Duration}");
            if (file.FileType == FileType.Aax && !string.IsNullOrEmpty(request.ActivationBytes))
                file.SetDecryptionKey(request.ActivationBytes);
            else if (file.FileType == FileType.Aaxc && !string.IsNullOrEmpty(request.AaxcKey) && !string.IsNullOrEmpty(request.AaxcIv))
                file.SetDecryptionKey(request.AaxcKey, request.AaxcIv);
            else
                throw new InvalidDataException($"The licence has no key that unlocks this {file.FileType} audiobook.");

            var output = new FileStream(
                request.OutputPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize);
            var operation = file.ConvertToMp4aAsync(output);
            var last = -1d;
            operation.ConversionProgressUpdate += (_, update) =>
            {
                var value = Math.Clamp(update.FractionCompleted * 100d, 0d, 100d);
                if (value - last < 0.5) return;
                last = value;
                percent?.Report(value);
            };
            using var registration = cancellationToken.Register(() => _ = operation.CancelAsync());
            try
            {
                await operation;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            finally
            {
                // Safe to call twice; covers failures where AAXClean did not close it.
                try { output.Dispose(); } catch (Exception) { }
            }
            // AAXClean closes the output stream itself when the conversion ends, so it is not touched here.
            DiagnosticLog.Write($"AAXClean unlock done output={new FileInfo(request.OutputPath).Length}B");
        }, CancellationToken.None);
    }

    public Task ValidateAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize);
                using var file = new Mp4File(stream, stream.Length);
                if (file.FileType != FileType.Mpeg4)
                    throw new InvalidDataException("The unlocked file is still protected.");
                if (file.Duration < TimeSpan.FromSeconds(1))
                    throw new InvalidDataException("The unlocked file has no audio.");
            }
            catch (InvalidDataException) { throw; }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new InvalidDataException("The decrypted audio failed validation: " + exception.Message, exception);
            }
        }, CancellationToken.None);
    }
}
