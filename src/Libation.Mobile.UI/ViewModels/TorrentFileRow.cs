using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One file inside a torrent, for the details page.</summary>
public sealed class TorrentFileRow(TorrentFileInfo file)
{
    public string Name { get; } = file.Path;
    public string SizeLabel { get; } = file.Size < 1024L * 1024 ? $"{Math.Max(1, file.Size / 1024)} KB"
        : file.Size < 1024L * 1024 * 1024 ? $"{file.Size / (1024d * 1024):0.0} MB" : $"{file.Size / (1024d * 1024 * 1024):0.00} GB";
}
