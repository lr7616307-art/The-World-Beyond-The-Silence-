using System.Collections.ObjectModel;
using System.Text.Json;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<TelegramUploadRow> TelegramUploads { get; } = [];
    public bool HasTelegramUploads => TelegramUploads.Count > 0;

    private static string UploadStorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "telegram", "uploads.json");
    private readonly object _uploadStoreGate = new();

    private void SaveUploads()
    {
        try
        {
            lock (_uploadStoreGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UploadStorePath)!);
                File.WriteAllText(UploadStorePath, JsonSerializer.Serialize(TelegramUploads.Select(r => r.Record).ToList()));
            }
        }
        catch (Exception) { }
    }

    private sealed class DownloadRecord
    {
        public int Id { get; set; }
        public long MessageId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? CoverPath { get; set; }
        public string State { get; set; } = nameof(TelegramDownloadState.Paused);
        public string SavedUri { get; set; } = string.Empty;
        public long BytesDone { get; set; }
        public TelegramMediaItem? File { get; set; }
    }

    private static string DownloadStorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "telegram", "downloads.json");

    /// <summary>Remembers the download list, so a closed app resumes where it stopped.</summary>
    public void SaveTelegramDownloads()
    {
        try
        {
            var records = TelegramDownloads.Select(d => new DownloadRecord
            {
                Id = d.NotificationId, MessageId = d.MessageId, Name = d.Name, Title = d.DisplayName, CoverPath = d.CoverPath,
                State = d.State.ToString(), SavedUri = d.SavedUri ?? string.Empty, BytesDone = d.BytesDone, File = d.File
            }).ToList();
            lock (_uploadStoreGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DownloadStorePath)!);
                File.WriteAllText(DownloadStorePath, JsonSerializer.Serialize(records));
            }
        }
        catch (Exception) { }
    }

    private void RestoreTelegramDownloads()
    {
        try
        {
            if (!File.Exists(DownloadStorePath)) return;
            var records = JsonSerializer.Deserialize<List<DownloadRecord>>(File.ReadAllText(DownloadStorePath)) ?? [];
            foreach (var r in records)
            {
                if (r.File is null) continue;
                if (r.Id >= _uploadNotificationCounter) _uploadNotificationCounter = r.Id + 1;
                var row = new TelegramDownloadRow(r.MessageId, r.File, r.Name, r.Id, r.Title) { CoverPath = r.CoverPath };
                var done = r.State == nameof(TelegramDownloadState.Done);
                row.SavedUri = r.SavedUri;
                row.BytesDone = r.BytesDone;
                row.State = done ? TelegramDownloadState.Done
                    : r.State == nameof(TelegramDownloadState.Failed) ? TelegramDownloadState.Failed : TelegramDownloadState.Paused;
                TelegramDownloads.Add(row);
                if (row.State == TelegramDownloadState.Paused)
                    Views.MainView.PlatformDownloadNotificationAction?.Invoke(r.Id, row.DisplayName, "Paused", false, null, null);
            }
            OnPropertyChanged(nameof(HasTelegramDownloads));
            HookNotificationActions();
        }
        catch (Exception) { }
    }

    /// <summary>Brings back uploads that were paused (or interrupted) earlier; they wait, paused, until the user resumes them.</summary>
    public void RestoreTelegramUploads()
    {
        RestoreTelegramDownloads();
        try
        {
            if (!File.Exists(UploadStorePath)) return;
            var records = JsonSerializer.Deserialize<List<TelegramUploadRecord>>(File.ReadAllText(UploadStorePath)) ?? [];
            foreach (var record in records)
            {
                if (record.State is nameof(TelegramUploadState.Uploading) or nameof(TelegramUploadState.Queued)) record.State = nameof(TelegramUploadState.Paused);
                if (record.State == nameof(TelegramUploadState.Done)) continue;
                if (record.Id >= _uploadNotificationCounter) _uploadNotificationCounter = record.Id + 1;
                var row = new TelegramUploadRow(record);
                TelegramUploads.Add(row);
                if (row.State == TelegramUploadState.Paused)
                    Views.MainView.PlatformDownloadNotificationAction?.Invoke(record.Id, record.Title, "Paused", false, null, null);
            }
            OnPropertyChanged(nameof(HasTelegramUploads));
            HookNotificationActions();
        }
        catch (Exception) { }
    }

    private void HookNotificationActions()
    {
        Views.MainView.PlatformDownloadActionReceived = (id, op) => OnUi(() =>
        {
            var download = TelegramDownloads.FirstOrDefault(d => d.NotificationId == id);
            if (download is not null)
            {
                if (op == "pause") PauseTelegramDownload(download);
                else if (op == "resume") ResumeTelegramDownload(download);
                else if (op == "remove") RemoveTelegramDownload(download);
                return;
            }
            var upload = TelegramUploads.FirstOrDefault(u => u.Record.Id == id);
            if (upload is null) return;
            if (op == "pause") PauseTelegramUpload(upload);
            else if (op == "resume") ResumeTelegramUpload(upload);
            else if (op == "remove") RemoveTelegramUpload(upload);
        });
    }

    /// <summary>Adds an upload to the list and starts it.</summary>
    public TelegramUploadRow QueueTelegramUpload(TelegramUploadRecord record)
    {
        var row = new TelegramUploadRow(record);
        TelegramUploads.Add(row);
        OnPropertyChanged(nameof(HasTelegramUploads));
        HookNotificationActions();
        SaveUploads();
        StartTelegramUpload(row);
        return row;
    }

    public void PauseTelegramUpload(TelegramUploadRow row)
    {
        if (!row.CanPause) return;
        row.State = TelegramUploadState.Paused; // set first, so a late progress report cannot undo it
        try { row.Cts?.Cancel(); } catch (Exception) { }
        Views.MainView.PlatformDownloadNotificationAction?.Invoke(row.Record.Id, row.Title, "Paused", false, null, null);
        SaveUploads();
    }

    public void ResumeTelegramUpload(TelegramUploadRow row)
    {
        if (!row.CanResume) return;
        StartTelegramUpload(row);
    }

    public void RemoveTelegramUpload(TelegramUploadRow row)
    {
        try { row.Cts?.Cancel(); } catch (Exception) { }
        Views.MainView.PlatformCancelNotificationAction?.Invoke(row.Record.Id);
        TelegramUploads.Remove(row);
        OnPropertyChanged(nameof(HasTelegramUploads));
        SaveUploads();
    }

    private void StartTelegramUpload(TelegramUploadRow row)
    {
        if (TelegramUploader is not { } uploader) { row.Status = "Telegram is not signed in."; row.State = TelegramUploadState.Failed; return; }
        var record = row.Record;
        var notify = Views.MainView.PlatformDownloadNotificationAction;
        row.Status = string.Empty;
        row.State = TelegramUploadState.Uploading;
        var cts = new CancellationTokenSource();
        row.Cts = cts;
        notify?.Invoke(record.Id, record.Title, $"Uploading to {record.Destination}…", true, null, null);

        var request = new TelegramUploadRequest(record.Title, record.Author, record.Narrator, record.Length, record.SizeLabel,
            record.Description, record.CoverPath, record.AudioPaths)
        {
            PlainFile = record.PlainFile,
            DetailsAlreadySent = record.DetailsSent,
            StartPart = record.PartsSent,
            OnDetailsSent = () => { record.DetailsSent = true; SaveUploads(); },
            OnPartSent = n => { record.PartsSent = n; SaveUploads(); OnUi(() => row.Status = $"Uploading · {n} of {record.AudioPaths.Count} files sent"); }
        };
        _ = Task.Run(async () =>
        {
            try
            {
                await uploader.UploadAsync(record.ChatId, request, new DirectProgress(text =>
                {
                    if (cts.IsCancellationRequested || row.State != TelegramUploadState.Uploading) return;
                    OnUi(() => row.Status = text);
                    notify?.Invoke(record.Id, record.Title, text, true, null, null);
                }), cts.Token);
                OnUi(() => { row.State = TelegramUploadState.Done; });
                notify?.Invoke(record.Id, record.Title, $"Uploaded to {record.Destination}.", false, null, null);
                OnUi(() => { TelegramUploads.Remove(row); OnPropertyChanged(nameof(HasTelegramUploads)); SaveUploads(); });
            }
            catch (OperationCanceledException) { /* paused or removed: the state was already set */ }
            catch (Exception ex)
            {
                if (cts.IsCancellationRequested) return;
                var message = TelegramErrorMessages.DescribeUpload(ex);
                DiagnosticLog.Write("Telegram upload failed: " + ex.GetType().Name + ": " + ex.Message);
                OnUi(() => { row.Status = message; row.State = TelegramUploadState.Failed; SaveUploads(); });
                notify?.Invoke(record.Id, record.Title, "Upload failed: " + message, false, null, null);
            }
        });
    }
}
