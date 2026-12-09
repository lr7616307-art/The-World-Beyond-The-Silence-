using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One file inside a torrent, with an explicit indication of whether the downloader selected it.</summary>
public sealed class TorrentFileRow(TorrentFileInfo file, bool selectedForDownload = false)
{
    public string Name { get; } = file.Path;
    public bool IsSelectedForDownload { get; } = selectedForDownload;
    public string SelectionLabel => IsSelectedForDownload ? "Selected" : "Not selected";
    public string SizeLabel { get; } = file.Size < 1024L * 1024 ? $"{Math.Max(1, file.Size / 1024)} KB"
        : file.Size < 1024L * 1024 * 1024 ? $"{file.Size / (1024d * 1024):0.0} MB" : $"{file.Size / (1024d * 1024 * 1024):0.00} GB";
}
