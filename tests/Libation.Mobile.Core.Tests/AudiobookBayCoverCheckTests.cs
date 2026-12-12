using Libation.Mobile.Core;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class AudiobookBayCoverCheckTests
{
    private static byte[] Padded(params byte[] head) { var b = new byte[4096]; head.CopyTo(b, 0); return b; }

    [Fact] public void JpegIsAccepted() => Assert.Equal(".jpg", AudiobookBayCoverCheck.ExtensionFor(Padded(0xFF, 0xD8, 0xFF, 0xE0)));
    [Fact] public void PngIsAccepted() => Assert.Equal(".png", AudiobookBayCoverCheck.ExtensionFor(Padded(0x89, 0x50, 0x4E, 0x47)));
    [Fact] public void HtmlErrorPageIsRejected() => Assert.Null(AudiobookBayCoverCheck.ExtensionFor(Padded((byte)'<', (byte)'h', (byte)'t', (byte)'m', (byte)'l')));
    [Fact] public void TinyPlaceholderIsRejected() => Assert.Null(AudiobookBayCoverCheck.ExtensionFor(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 }));
}
