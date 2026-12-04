using System.Numerics;
using PoMode.Api.Audio;

namespace PoMode.Api.Features.ChordRecognition;

/// <summary>A sequence of 12-bin chroma vectors sampled at a fixed hop rate.</summary>
public sealed record ChromaGram(float[][] Frames, double FramesPerSecond);

/// <summary>
/// Extracts pitch-class ("chroma") energy vectors from audio: Hann-windowed FFT magnitude spectra
/// folded into 12 semitone bins (one per pitch class), L2-normalised.
///
/// <para>The original 4096-sample window at 44.1 kHz gave ~10.8 Hz bin spacing,
/// which cannot separate adjacent semitones in the bass register — the measured cause of the
/// A#/A#m ghost chords on the real-track check. Two changes address it: <see cref="Compute"/>
/// resamples to 22.05 kHz and uses an 8192-sample window (~2.7 Hz spacing, ~4× finer), and
/// <see cref="Frame"/> maps each FFT bin into log-frequency (semitone) space with a triangular
/// split between the two nearest semitones instead of hard-rounding a smeared bin into one
/// pitch class.</para>
/// </summary>
public static class ChromaExtractor
{
    private const int PitchClasses = 12;
    private const double MinFrequencyHz = 55.0; // below A1; excludes rumble/DC from skewing the chroma

    /// <summary>
    /// Upper limit of the gathered band. Above ~2 kHz the spectrum is dominated by high harmonics
    /// (5th, 7th…) that land on non-chord pitch classes and by percussive noise; chord identity
    /// lives in the fundamentals and low harmonics below it.
    /// </summary>
    private const double MaxFrequencyHz = 2000.0;

    /// <summary>The chromagram's fixed analysis rate, and the resample target.</summary>
    public const int TargetSampleRate = 22050;

    private readonly record struct BinMapping(int Bin, int LowerPc, int UpperPc, double LowerWeight, double UpperWeight);

    /// <summary>Computes a chroma vector for one frame of samples. All-zero input yields an all-zero vector.</summary>
    public static float[] Frame(ReadOnlySpan<float> samples, int sampleRate, double tuningOffsetCents = 0.0)
        => Frame(samples, new Complex[samples.Length], Fft.HannWindow(samples.Length),
            BuildBinMappings(samples.Length, sampleRate, tuningOffsetCents));

    private static BinMapping[] BuildBinMappings(int n, int sampleRate, double tuningOffsetCents)
    {
        var nyquist = sampleRate / 2.0;
        var halfN = n / 2;
        var mappings = new List<BinMapping>();
        var tuningSemitones = tuningOffsetCents / 100.0;
        for (var bin = 1; bin < halfN; bin++)
        {
            var frequency = bin * sampleRate / (double)n;
            if (frequency < MinFrequencyHz || frequency > MaxFrequencyHz || frequency >= nyquist)
            {
                continue;
            }
            var midi = PoMode.Shared.Analysis.ScaleModes.MidiFromFrequency(frequency) - tuningSemitones;
            var lower = (int)Math.Floor(midi);
            var fraction = midi - lower;
            mappings.Add(new BinMapping(bin, PitchClass(lower), PitchClass(lower + 1), 1.0 - fraction, fraction));
        }
        return [.. mappings];
    }

    private static float[] Frame(
        ReadOnlySpan<float> samples, Complex[] buffer, double[] hannWindow, BinMapping[] binMappings)
    {
        var n = samples.Length;
        for (var i = 0; i < n; i++)
        {
            buffer[i] = new Complex(samples[i] * hannWindow[i], 0);
        }

        Fft.Transform(buffer);

        var chroma = new double[PitchClasses];
        foreach (var mapping in binMappings)
        {
            var magnitude = buffer[mapping.Bin].Magnitude;
            chroma[mapping.LowerPc] += magnitude * mapping.LowerWeight;
            chroma[mapping.UpperPc] += magnitude * mapping.UpperWeight;
        }

        var normSquared = 0.0;
        for (var i = 0; i < PitchClasses; i++)
        {
            normSquared += chroma[i] * chroma[i];
        }

        var norm = Math.Sqrt(normSquared);
        var result = new float[PitchClasses];
        if (norm > 0)
        {
            for (var i = 0; i < PitchClasses; i++)
            {
                result[i] = (float)(chroma[i] / norm);
            }
        }
        return result;
    }

    private static int PitchClass(int midi) => ((midi % PitchClasses) + PitchClasses) % PitchClasses;

    /// <summary>
    /// Computes a chroma vector every <paramref name="hopSize"/> samples across the whole buffer,
    /// after downmixing to mono and resampling to <see cref="TargetSampleRate"/>. The 8192-sample
    /// default window at 22.05 kHz spans ~371 ms — long enough to resolve bass semitones
    /// (~2.7 Hz bins), still well under a beat at any plausible tempo.
    /// </summary>
    public static ChromaGram Compute(
        AudioBuffer buffer, double tuningOffsetCents = 0.0, int windowSize = 8192, int hopSize = 2048)
    {
        if (windowSize <= 0 || (windowSize & (windowSize - 1)) != 0)
        {
            throw new ArgumentException("windowSize must be a power of two.", nameof(windowSize));
        }

        var mono = AudioDecoder.ToMono(buffer);
        if (mono.SampleRate != TargetSampleRate)
        {
            mono = AudioDecoder.Resample(mono, TargetSampleRate);
        }
        var samples = mono.Samples;

        var frames = new List<float[]>();
        var windowed = new float[windowSize];
        var fftBuffer = new Complex[windowSize];
        var hannWindow = Fft.HannWindow(windowSize);
        var binMappings = BuildBinMappings(windowSize, mono.SampleRate, tuningOffsetCents);
        for (var start = 0; start < samples.Length; start += hopSize)
        {
            var available = Math.Min(windowSize, samples.Length - start);
            Array.Copy(samples, start, windowed, 0, available);
            if (available < windowSize)
            {
                Array.Clear(windowed, available, windowSize - available);
            }
            frames.Add(Frame(windowed, fftBuffer, hannWindow, binMappings));
        }

        var framesPerSecond = mono.SampleRate / (double)hopSize;
        return new ChromaGram([.. frames], framesPerSecond);
    }
}
