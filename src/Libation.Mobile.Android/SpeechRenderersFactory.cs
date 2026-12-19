using Android.Content;
using AndroidX.Media3.Common.Audio;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Audio;
using Libation.Mobile.Core;

namespace Libation.Mobile.Android;

/// <summary>
/// ExoPlayer renderers whose audio sink uses a speech-tuned silence skipper.
/// The stock skipper removes pauses as short as 100 ms, which would eat the natural gaps
/// between sentences, so the thresholds come from <see cref="SilenceTrimmingProfile"/>.
/// The Sonic processor stays in the chain: it is what stretches time without changing pitch.
/// Skipping is still switched on and off through <c>IExoPlayer.SkipSilenceEnabled</c>.
/// </summary>
internal sealed class SpeechRenderersFactory : DefaultRenderersFactory
{
    private readonly SilenceTrimmingProfile _profile;

    public SpeechRenderersFactory(Context context, SilenceTrimmingProfile profile) : base(context)
        => _profile = profile;

    protected override IAudioSink? BuildAudioSink(Context? context, bool enableFloatOutput, bool enableAudioOutputPlaybackParams)
    {
        var silenceSkipper = new SilenceSkippingAudioProcessor(
            _profile.MinimumSilenceMicroseconds,
            _profile.RetentionRatio,
            _profile.MaxSilenceToKeepMicroseconds,
            _profile.MinVolumeToKeepPercentage,
            _profile.ThresholdLevel);
        var chain = new DefaultAudioSink.DefaultAudioProcessorChain(
            Array.Empty<IAudioProcessor>(), silenceSkipper, new SonicAudioProcessor());
        var builder = new DefaultAudioSink.Builder(context!);
        builder.SetAudioProcessorChain(chain);
        return builder.Build();
    }
}
