using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

[Activity(
    Exported = false,
    Label = "Audible · Add to Library",
    Theme = "@android:style/Theme.Material.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
public sealed class AudibleLibraryActivity : Activity
{
    private static readonly object ActiveGate = new();
    private static readonly Dictionary<string, WeakReference<AudibleLibraryActivity>> ActiveActivities = new(StringComparer.Ordinal);

    private WebView? _webView;
    private TextView? _status;
    private string _requestId = string.Empty;
    private string _marketplace = "in";
    private Uri? _productUri;
    private string _titleText = string.Empty;
    private bool _triedSearch;
    private AndroidAudibleWebSessionStore? _sessionStore;
    private bool _finished;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.SetStatusBarColor(Color.Rgb(25, 22, 34));
        Window?.SetNavigationBarColor(Color.Black);

        var asin = Intent?.GetStringExtra(AndroidAudibleLibraryAddPage.AsinExtra);
        _marketplace = Intent?.GetStringExtra(AndroidAudibleLibraryAddPage.MarketplaceExtra) ?? "in";
        _titleText = Intent?.GetStringExtra(AndroidAudibleLibraryAddPage.TitleExtra) ?? string.Empty;
        _requestId = Intent?.GetStringExtra(AndroidAudibleLibraryAddPage.RequestIdExtra) ?? string.Empty;
        try { _productUri = AudibleMarketplacePageAddress.CreateTitlePageUri(asin ?? string.Empty, _marketplace); }
        catch (ArgumentException) { FinishPage(false); return; }
        if (string.IsNullOrWhiteSpace(_requestId)) { FinishPage(false); return; }

        lock (ActiveGate) ActiveActivities[_requestId] = new WeakReference<AudibleLibraryActivity>(this);

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(Color.Rgb(15, 13, 20));
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(10, 8, 10, 8);
        header.SetBackgroundColor(Color.Rgb(38, 32, 51));

        var back = new Button(this) { Text = "‹" };
        back.SetAllCaps(false);
        back.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 22);
        back.SetTextColor(Color.White);
        back.SetBackgroundColor(Color.Transparent);
        back.Click += (_, _) => GoBackOrClose();
        header.AddView(back, new LinearLayout.LayoutParams(52, ViewGroup.LayoutParams.WrapContent));

        var heading = new LinearLayout(this) { Orientation = Orientation.Vertical };
        heading.SetPadding(4, 0, 4, 0);
        var title = new TextView(this) { Text = "Audible · Add to Library", TextSize = 16 };
        title.SetTextColor(Color.White);
        var subtitle = new TextView(this) { Text = $"Marketplace · {_marketplace.ToUpperInvariant()}", TextSize = 11 };
        subtitle.SetTextColor(Color.Rgb(195, 185, 213));
        heading.AddView(title, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        heading.AddView(subtitle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        header.AddView(heading, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));

        var done = new Button(this) { Text = "Done" };
        done.SetAllCaps(false);
        done.SetTextColor(Color.Rgb(226, 215, 255));
        done.SetBackgroundColor(Color.Transparent);
        done.Click += (_, _) => FinishPage(true);
        header.AddView(done, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _status = new TextView(this)
        {
            Text = "Use the same Audible account connected in VØRATH. Add the title on Audible, then tap Done.",
            TextSize = 12
        };
        _status.SetTextColor(Color.Rgb(205, 196, 220));
        _status.SetPadding(14, 8, 14, 8);
        root.AddView(_status, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _webView = new WebView(this);
        _webView.Settings.JavaScriptEnabled = true;
        _webView.Settings.DomStorageEnabled = true;
        _webView.Settings.AllowFileAccess = false;
        _webView.Settings.AllowContentAccess = false;
        _webView.Settings.MixedContentMode = MixedContentHandling.NeverAllow;
        _webView.Settings.SetSupportMultipleWindows(false);
        // A plain mobile-browser identity: the "wv" marker makes some store pages render blank or "unavailable".
        _webView.Settings.UserAgentString = (_webView.Settings.UserAgentString ?? string.Empty).Replace("; wv", string.Empty);
        _webView.Settings.JavaScriptCanOpenWindowsAutomatically = false;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O) _webView.Settings.SafeBrowsingEnabled = true;

        var cookies = CookieManager.Instance;
        cookies.SetAcceptCookie(true);
        cookies.SetAcceptThirdPartyCookies(_webView, true);
        _sessionStore = new AndroidAudibleWebSessionStore(new AndroidSecretStore(this));
        _webView.SetWebViewClient(new AudibleLibraryWebViewClient(_marketplace, () =>
        {
            if (_status is not null) _status.Text = "Blocked navigation outside the official Audible/Amazon marketplace.";
        }, PersistCookies, ShowSearchInstead));
        root.AddView(_webView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        SetContentView(root);
        _ = RestoreSessionAndLoadAsync();
    }

    private async Task RestoreSessionAndLoadAsync()
    {
        if (_webView is null || _productUri is null || _sessionStore is null || _finished) return;
        try { await _sessionStore.RestoreAsync(_marketplace, CookieManager.Instance); }
        catch (Exception exception)
        {
            DiagnosticLog.Write("audible web session restore failed: " + exception.GetType().Name);
            if (_status is not null) _status.Text = "Saved website sign-in could not be restored. Sign in below using the same account connected in VØRATH.";
        }
        if (!_finished && _webView is not null)
        {
            CookieManager.Instance.Flush();
            _webView.LoadUrl(_productUri.AbsoluteUri);
        }
    }

    /// <summary>The direct title page is not sold in this store: show the store's own search for the title instead.</summary>
    private void ShowSearchInstead()
    {
        if (_finished || _triedSearch || _webView is null || string.IsNullOrWhiteSpace(_titleText)) return;
        _triedSearch = true;
        if (_status is not null) _status.Text = "That page is not available in your Audible store, so here is a search for the title. Add it from the result, then tap Done.";
        _webView.LoadUrl(AudibleMarketplacePageAddress.CreateSearchPageUri(_titleText, _marketplace).AbsoluteUri);
    }

    private void PersistCookies()
    {
        if (_finished || _sessionStore is null) return;
        try { _sessionStore.Save(_marketplace, CookieManager.Instance); }
        catch (Exception exception) { DiagnosticLog.Write("audible web session save failed: " + exception.GetType().Name); }
    }

    private void GoBackOrClose()
    {
        if (_webView is not null && _webView.CanGoBack()) _webView.GoBack();
        else FinishPage(false);
    }

    private void FinishPage(bool userReturned)
    {
        if (_finished) return;
        PersistCookies();
        _finished = true;
        AndroidAudibleLibraryAddPage.Complete(_requestId, userReturned);
        Finish();
    }

    internal static void Cancel(string requestId)
    {
        AudibleLibraryActivity? activity = null;
        lock (ActiveGate)
        {
            if (ActiveActivities.TryGetValue(requestId, out var weak))
            {
                if (weak.TryGetTarget(out var found)) activity = found;
                else ActiveActivities.Remove(requestId);
            }
        }
        if (activity is { } target) target.RunOnUiThread(() => target.FinishPage(false));
    }

    private void CleanupWebView()
    {
        if (_webView is null) return;
        try { _webView.StopLoading(); _webView.RemoveAllViews(); _webView.Destroy(); }
        catch (Exception) { }
        _webView = null;
    }

    protected override void OnPause()
    {
        PersistCookies();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        if (!_finished) FinishPage(false);
        PersistCookies();
        lock (ActiveGate)
        {
            if (ActiveActivities.TryGetValue(_requestId, out var weak)
                && weak.TryGetTarget(out var active)
                && ReferenceEquals(active, this))
                ActiveActivities.Remove(_requestId);
        }
        CleanupWebView();
        base.OnDestroy();
    }

    public override void OnBackPressed() => GoBackOrClose();

    private sealed class AudibleLibraryWebViewClient(
        string marketplace,
        Action blocked,
        Action pageLoaded,
        Action unavailable) : WebViewClient
    {
        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
        {
            var raw = request?.Url?.ToString();
            return !string.IsNullOrWhiteSpace(raw) && !ShouldAllow(raw);
        }

        public override bool ShouldOverrideUrlLoading(WebView? view, string? url)
            => !string.IsNullOrWhiteSpace(url) && !ShouldAllow(url);

        private bool ShouldAllow(string raw)
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                || !AudibleMarketplacePageAddress.IsAllowedNavigation(uri, marketplace))
            {
                blocked();
                return false;
            }
            return true;
        }

        public override void OnPageFinished(WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            pageLoaded();
            if (view is not null && url?.Contains("/pd/", StringComparison.Ordinal) == true)
                view.EvaluateJavascript("(document.body&&document.body.innerText||'').toLowerCase().indexOf(\"product isn't available\")>=0", new UnavailableCallback(unavailable));
        }

        public override void OnReceivedHttpError(WebView? view, IWebResourceRequest? request, WebResourceResponse? errorResponse)
        {
            base.OnReceivedHttpError(view, request, errorResponse);
            if (request?.IsForMainFrame == true && errorResponse?.StatusCode is 404 or 410) unavailable();
        }

        public override void OnReceivedSslError(WebView? view, SslErrorHandler? handler, global::Android.Net.Http.SslError? error)
            => handler?.Cancel();
    }

    private sealed class UnavailableCallback(Action unavailable) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value)
        {
            if (string.Equals(value?.ToString(), "true", StringComparison.OrdinalIgnoreCase)) unavailable();
        }
    }
}
