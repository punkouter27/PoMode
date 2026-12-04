using PoMode.Api.Infrastructure.Models;
using PoMode.Api.Audio;
using PoMode.Api.Features.Analysis;
using PoMode.Api.Features.PitchTracking;
using PoMode.Api.Pipeline;
using PoMode.Shared.Analysis;

namespace PoMode.Api.Features.Separation;

/// <summary>The vocal stem the browser separated, already validated and written into the job folder.</summary>
public sealed record ClientStems(string VocalsPath);

/// <summary>
/// Tier 2 separation: the user's browser runs UVR's MDX-Net Voc_FT
/// (<see cref="Infrastructure.ModelCatalog.MdxVocals"/>) on WebGPU and posts the vocal stem to
/// <c>client-stems</c>. It exists for the host that cannot run HTDemucs — the Azure plan has neither
/// the memory nor the CPU — where the only other separator is the placeholder that copies the mix
/// into both stems, which is what put the mock-data banner on every hosted analysis.
///
/// <para>Parks exactly like <see cref="ClientDelegatedPitchTracker"/>, and a browser too slow to do
/// the work declines at once rather than letting the job wait out the timeout. Only the vocals
/// travel: MDX-Net's instrumental is by construction the mix minus its vocals, so it is derived here
/// from the upload, which halves what a browser has to send.</para>
/// </summary>
public sealed class ClientDelegatedStemSeparator(
    ClientWorkRegistry<ClientStems> registry,
    JobStore store,
    IAnalysisNotifier notifier,
    IConfiguration configuration,
    ILogger<ClientDelegatedStemSeparator> logger) : IStemSeparator
{
    /// <summary>Separation takes a browser minutes where pitch takes seconds, so it gets its own guard.</summary>
    private const int DefaultTimeoutSeconds = 900;

    public string Name => nameof(ClientDelegatedStemSeparator);
    public ExecutionTier Tier => ExecutionTier.ClientDelegated;

    public Task<bool> IsAvailableAsync(CancellationToken ct)
        => Task.FromResult(configuration.GetValue("Tier2:Enabled", defaultValue: true));

    public async Task SeparateAsync(StageContext context, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(
            configuration.GetValue("Tier2:SeparationTimeoutSeconds", DefaultTimeoutSeconds));

        // Register before announcing, so a very fast browser cannot post before anyone is waiting.
        var wait = registry.WaitAsync(context.JobId, timeout, ct);
        await ClientDelegatedPitchTracker.AnnounceAsync(store, notifier, context.JobId, ct);
        logger.LogInformation("Job {JobId} is awaiting browser stem separation.", context.JobId);
        ClientStems stems;
        try
        {
            stems = await wait;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            // No placeholder takes over any more (AnalysisPipeline.RunWithFallbackAsync), so this
            // message is what the user reads as "Analysis failed: ...". The two cases:
            //   TimeoutException          — the tab was closed, slept, or never finished in `timeout`.
            //   InvalidOperationException — the browser declined; ex.Message is
            //                               "The browser declined: <reason from separation.js>",
            //                               e.g. "no WebGPU to separate 214 s of audio in time".
            const string DeclinedPrefix = "The browser declined: ";
            throw ex is TimeoutException
                ? new InvalidOperationException(
                    $"Your browser didn't finish separating the vocals within {timeout.TotalMinutes:0} minutes. " +
                    "Keep the PoMode tab open and in front until the analysis finishes, then try again.", ex)
                : new InvalidOperationException(
                    "Your browser couldn't separate the vocals: "
                    + (ex.Message.StartsWith(DeclinedPrefix, StringComparison.Ordinal) ? ex.Message[DeclinedPrefix.Length..] : ex.Message)
                    + (ex.Message.Contains("no WebGPU", StringComparison.Ordinal)
                        ? ". Use Chrome or Edge on a computer with WebGPU, or upload a clip under 60 seconds."
                        : "."), ex);
        }

        var vocals = AudioDecoder.Decode(stems.VocalsPath);
        var mix = Stereo(AudioDecoder.Decode(context.InputPath), vocals.SampleRate);
        // Subtract in-place into vocals.Samples to avoid allocating a third full-song LOH array.
        var samples = vocals.Samples;
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (i < mix.Length ? mix[i] : 0f) - samples[i];
        }
        WavWriter.Write(Path.Combine(context.JobDir, "instrumental.wav"), new AudioBuffer(samples, vocals.SampleRate, 2));
        logger.LogInformation("Job {JobId} received browser-separated vocals ({Seconds:0.0} s).",
            context.JobId, vocals.DurationSeconds);
    }

    /// <summary>The upload as interleaved stereo at <paramref name="sampleRate"/>, each channel
    /// resampled on its own because the band-limited resampler takes one channel at a time.</summary>
    private static float[] Stereo(AudioBuffer mix, int sampleRate)
    {
        if (mix.Channels == 2 && mix.SampleRate == sampleRate)
        {
            return mix.Samples;
        }
        var frames = mix.Samples.Length / mix.Channels;
        var channels = new float[2][];
        for (var channel = 0; channel < 2; channel++)
        {
            var source = Math.Min(channel, mix.Channels - 1);
            var mono = new float[frames];
            for (var frame = 0; frame < frames; frame++)
            {
                mono[frame] = mix.Samples[(frame * mix.Channels) + source];
            }
            channels[channel] = AudioDecoder.ResampleBandLimited(new AudioBuffer(mono, mix.SampleRate, 1), sampleRate).Samples;
        }

        var interleaved = new float[channels[0].Length * 2];
        for (var frame = 0; frame < channels[0].Length; frame++)
        {
            interleaved[2 * frame] = channels[0][frame];
            interleaved[(2 * frame) + 1] = channels[1][frame];
        }
        return interleaved;
    }
}
