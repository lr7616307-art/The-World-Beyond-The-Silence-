using Android.Content;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

public sealed class AndroidAudibleLibraryAddPage(Context context, Func<string> marketplaceProvider) : IAudibleLibraryAddPage
{
    internal const string AsinExtra = "audible.library_add.asin";
    internal const string MarketplaceExtra = "audible.library_add.marketplace";
    internal const string TitleExtra = "audible.library_add.title";
    internal const string RequestIdExtra = "audible.library_add.request_id";

    private static readonly SemaphoreSlim OpenGate = new(1, 1);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, TaskCompletionSource<bool>> Pending = new(StringComparer.Ordinal);

    private readonly Context _context = context ?? throw new ArgumentNullException(nameof(context));
    private readonly Func<string> _marketplaceProvider = marketplaceProvider ?? throw new ArgumentNullException(nameof(marketplaceProvider));

    public Task<bool> OpenAsync(string asin, CancellationToken cancellationToken = default) => OpenAsync(asin, string.Empty, cancellationToken);

    public async Task<bool> OpenAsync(string asin, string title, CancellationToken cancellationToken = default)
    {
        var marketplace = _marketplaceProvider();
        _ = AudibleMarketplacePageAddress.CreateTitlePageUri(asin, marketplace);
        await OpenGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate) Pending.Add(requestId, completion);

        try
        {
            var intent = new Intent(_context, typeof(AudibleLibraryActivity));
            intent.PutExtra(AsinExtra, asin.Trim().ToUpperInvariant());
            intent.PutExtra(MarketplaceExtra, marketplace.Trim().ToLowerInvariant());
            intent.PutExtra(TitleExtra, title ?? string.Empty);
            intent.PutExtra(RequestIdExtra, requestId);
            intent.AddFlags(ActivityFlags.NewTask);
            _context.StartActivity(intent);

            using var registration = cancellationToken.Register(() => Complete(requestId, false));
            return await completion.Task.WaitAsync(TimeSpan.FromMinutes(20), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Complete(requestId, false);
            AudibleLibraryActivity.Cancel(requestId);
            lock (Gate) Pending.Remove(requestId);
            OpenGate.Release();
        }
    }

    internal static void Complete(string requestId, bool userReturned)
    {
        TaskCompletionSource<bool>? completion;
        lock (Gate)
        {
            if (!Pending.TryGetValue(requestId, out completion)) return;
        }
        completion.TrySetResult(userReturned);
    }
}
