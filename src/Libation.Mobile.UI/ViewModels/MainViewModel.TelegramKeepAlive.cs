using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _telegramKeepAlive;

    /// <summary>While the app is open and Telegram is signed in, quietly check the connection and rebuild it if it dropped.</summary>
    private void StartTelegramKeepAlive()
    {
        if (_telegramKeepAlive is not null || _telegramAccount is null) return;
        var cts = _telegramKeepAlive = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(45), cts.Token);
                    if (_isTelegramScanning || _telegramAccount is null) continue;
                    bool online;
                    try { online = await _telegramAccount.CheckConnectionAsync(cts.Token); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { online = false; }
                    var state = online ? null : await _telegramAccount.GetStateAsync(cts.Token);
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (state is not null && state.Step != TelegramLoginStep.SignedIn)
                        {
                            ApplyTelegramState(state with { Message = "The saved Telegram login on this device could not be restored. Connect Telegram again in Account." });
                            StopTelegramKeepAlive();
                            return;
                        }
                        if (_telegramConnectionOnline == online) return;
                        _telegramConnectionOnline = online;
                        _telegramConnectionStatus = online ? "Connected" : "Connection unavailable — tap Sync to retry";
                        OnPropertyChanged(nameof(IsTelegramConnectionOnline));
                        OnPropertyChanged(nameof(TelegramConnectionStatus));
                        OnPropertyChanged(nameof(TelegramAccountStatus));
                        OnPropertyChanged(nameof(TelegramOnlineLabel));
                    });
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private void StopTelegramKeepAlive()
    {
        var cts = _telegramKeepAlive;
        _telegramKeepAlive = null;
        try { cts?.Cancel(); cts?.Dispose(); } catch (Exception) { }
    }
}
