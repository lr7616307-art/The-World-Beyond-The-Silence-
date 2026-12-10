namespace Libation.Mobile.Core;

/// <summary>
/// The optional Telegram X add-on: a separate app the user installs only if they want it.
/// The main app never contains Telegram X code; it only detects and opens the add-on.
/// </summary>
public interface ITelegramXAddon
{
    /// <summary>Android package id of the add-on.</summary>
    string PackageName { get; }
    bool IsInstalled { get; }
    /// <summary>Opens the add-on's full Telegram X app. False when it is not installed or cannot start.</summary>
    bool TryOpen();
    /// <summary>Opens the page where the add-on file is downloaded.</summary>
    bool TryOpenDownloadPage();
}
