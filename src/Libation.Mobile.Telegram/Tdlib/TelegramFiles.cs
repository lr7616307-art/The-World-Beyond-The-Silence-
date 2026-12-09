using System.Text.Json;
using Libation.Mobile.Core;

namespace Libation.Mobile.Telegram.Tdlib;

/// <summary>Downloads one file through TDLib into its own cache and tells the caller where it is.</summary>
internal static class TelegramFiles
{
    /// <summary>Returns the local path of the finished file, or null when Telegram could not provide it.</summary>
    public static async Task<string?> DownloadAsync(TelegramAccountService account, TdClient client, int fileId,
        IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnUpdate(JsonElement update)
        {
            if (Td.Type(update) != "updateFile") return;
            var file = Td.Get(update, "file");
            if (Td.Int(file, "id") != fileId) return;
            Inspect(file);
        }
        void Inspect(JsonElement file)
        {
            var local = Td.Get(file, "local");
            progress?.Report(Td.Long(local, "downloaded_size"));
            if (Td.Bool(local, "is_downloading_completed")) done.TrySetResult(Td.Str(local, "path"));
            else if (!Td.Bool(local, "is_downloading_active") && !Td.Bool(local, "can_be_downloaded") && Td.Long(local, "downloaded_size") == 0)
                done.TrySetResult(null);
        }
        account.RawUpdate += OnUpdate;
        try
        {
            var file = await client.SendAsync(Td.Request("downloadFile", ("file_id", fileId), ("priority", 16), ("offset", 0), ("limit", 0), ("synchronous", false)), cancellationToken);
            Inspect(file);
            using var registration = cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
            return await done.Task;
        }
        catch (OperationCanceledException)
        {
            try { await client.SendAsync(Td.Request("cancelDownloadFile", ("file_id", fileId), ("only_if_pending", false))); } catch (Exception) { }
            throw;
        }
        finally { account.RawUpdate -= OnUpdate; }
    }
}
