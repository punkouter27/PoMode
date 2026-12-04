using System.Collections.Concurrent;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PoMode.Api.Audio;
using PoMode.Api.Infrastructure;
using PoMode.Api.Infrastructure.Models;
using PoMode.Api.Pipeline;
using PoMode.Shared.Analysis;

namespace PoMode.Api.Features.BeatTracking;

/// <summary>
/// Neural beat and downbeat tracking with Beat This! (CPJKU, MIT) on the ONNX CPU provider. The
/// classic tracker finds one tempo and a phase by autocorrelating onset energy, which is why it can
/// report a tempo but not where bar one is; this model was trained on annotated beats and downbeats
/// and answers both, so measure numbers can follow the music instead of assuming 4/4 from t=0.
///
/// <para>Every front-end detail follows the reference <c>LogMelSpect</c> exactly, because the export's
/// own card warns that small differences move beats: 22.05 kHz mono (arithmetic-mean downmix), STFT
/// 1024 / hop 441 with a periodic Hann window, reflect-padded and centred, magnitudes scaled by
/// 1/√1024, projected onto the shipped filterbank, then <c>log1p(1000·x)</c>. Chunking reproduces
/// <c>split_piece</c> / <c>aggregate_prediction</c> with <c>keep_first</c>.</para>
/// </summary>
public sealed class BeatThisBeatTracker(ModelRegistry registry, ILogger<BeatThisBeatTracker> logger) : IBeatTracker
{
    private const int FftSize = 1024;
    private const int Hop = 441;
    private const int MelBands = 128;
    private const float LogMultiplier = 1000f;
    private const int ChunkFrames = 1500;
    private const int BorderFrames = 6;
    private const float NoPrediction = -1000f;

    // Sparse per-band filterbank layout cached per path (eliminates per-job disk reads and ~95% zero multiplies).
    private readonly record struct MelBandWeights(int StartBin, float[] Weights);
    private static readonly ConcurrentDictionary<string, MelBandWeights[]> FilterbankCache = new(StringComparer.Ordinal);

    public string Name => nameof(BeatThisBeatTracker);
    public ExecutionTier Tier => ExecutionTier.Local;
    public bool UsesLocalModel => true;

    public Task<bool> IsAvailableAsync(CancellationToken ct) =>
        Task.FromResult(!EnvironmentDetector.IsAzureHosted()
            && registry.IsDownloaded(ModelCatalog.BeatThis)
            && registry.IsDownloaded(ModelCatalog.BeatThisMelFilterbank));

    public async Task<BeatTrackResult> TrackBeatsAsync(StageContext context, CancellationToken ct)
    {
        var modelPath = await registry.EnsureAsync(ModelCatalog.BeatThis, ct);
        var filterbankPath = await registry.EnsureAsync(ModelCatalog.BeatThisMelFilterbank, ct);
        var samples = context.DecodePreferredMono22050();
        return await Task.Run(() => Track(modelPath, filterbankPath, samples, ct), ct);
    }

    private BeatTrackResult Track(string modelPath, string filterbankPath, float[] samples, CancellationToken ct)
    {
        var spect = LogMel(samples, FilterbankCache.GetOrAdd(filterbankPath, LoadFilterbank));
        var frameCount = spect.Length / MelBands;

        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
        };
        using var session = new InferenceSession(modelPath, options);

        var beatLogits = new float[frameCount];
        var downbeatLogits = new float[frameCount];
        Array.Fill(beatLogits, NoPrediction);
        Array.Fill(downbeatLogits, NoPrediction);

        // split_piece: starts step by chunk - 2·border from -border; the last start is pulled back so
        // the final chunk is full length rather than a short tail.
        var step = ChunkFrames - (2 * BorderFrames);
        var starts = new List<int>();
        for (var start = -BorderFrames; start < frameCount - BorderFrames; start += step)
        {
            starts.Add(start);
        }
        if (frameCount > step)
        {
            starts[^1] = frameCount - (ChunkFrames - BorderFrames);
        }

        // keep_first: later chunks are written first so earlier ones overwrite the overlap.
        for (var s = starts.Count - 1; s >= 0; s--)
        {
            ct.ThrowIfCancellationRequested();
            var start = starts[s];
            var from = Math.Max(start, 0);
            var to = Math.Min(start + ChunkFrames, frameCount);
            var leftPad = Math.Max(0, -start);
            var rightPad = Math.Max(0, Math.Min(BorderFrames, start + ChunkFrames - frameCount));
            var length = leftPad + (to - from) + rightPad;

            var input = new float[length * MelBands];
            Array.Copy(spect, from * MelBands, input, leftPad * MelBands, (to - from) * MelBands);

            using var results = session.Run(
                [NamedOnnxValue.CreateFromTensor("spect", new DenseTensor<float>(input, [1, length, MelBands]))],
                ["beat", "downbeat"]);
            var beat = results[0].AsTensor<float>().ToDenseTensor().Buffer.Span;
            var downbeat = results[1].AsTensor<float>().ToDenseTensor().Buffer.Span;

            // Discard the border frames each side; chunk frame f lands on piece frame start + f.
            for (var f = BorderFrames; f < length - BorderFrames; f++)
            {
                var frame = start + f;
                if (frame >= 0 && frame < frameCount)
                {
                    beatLogits[frame] = beat[f];
                    downbeatLogits[frame] = downbeat[f];
                }
            }
        }

        var (beats, downbeats) = BeatThisDecoder.Decode(beatLogits, downbeatLogits);
        var result = BeatThisDecoder.Summarize(beats, downbeats, Name);
        logger.LogInformation(
            "Beat This!: {Frames} frames, {Beats} beats, {Downbeats} downbeats, {Bpm} BPM (regularity {Confidence}).",
            frameCount, beats.Length, downbeats.Length, result.Grid.Bpm, result.Grid.Confidence);
        return result;
    }

    /// <summary>Log-mel frames, row-major <c>[frames × 128]</c> — the model's input layout.</summary>
    private static float[] LogMel(float[] samples, MelBandWeights[] filterbank)
    {
        var spectrum = MelSpectrogram.StftMagnitudes(samples, FftSize, Hop, scale: 1.0 / Math.Sqrt(FftSize));
        var spect = new float[spectrum.Length * MelBands];
        Parallel.For(0, spectrum.Length, frame =>
        {
            var magnitudes = spectrum[frame];
            var frameOffset = frame * MelBands;
            for (var band = 0; band < MelBands; band++)
            {
                var (startBin, weights) = filterbank[band];
                var sum = 0f;
                for (var i = 0; i < weights.Length; i++)
                {
                    sum += magnitudes[startBin + i] * weights[i];
                }
                spect[frameOffset + band] = MathF.Log(1f + (LogMultiplier * sum));
            }
        });
        return spect;
    }

    /// <summary>Raw little-endian float32, row-major <c>[513 × 128]</c>, compacted into contiguous non-zero slices per band.</summary>
    private static MelBandWeights[] LoadFilterbank(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var bins = (FftSize / 2) + 1;
        var expected = bins * MelBands;
        if (bytes.Length != expected * sizeof(float))
        {
            throw new InvalidOperationException(
                $"Beat This! filterbank at '{path}' is {bytes.Length} bytes; expected {expected * sizeof(float)}.");
        }
        var raw = new float[expected];
        Buffer.BlockCopy(bytes, 0, raw, 0, bytes.Length);
        var bands = new MelBandWeights[MelBands];
        for (var band = 0; band < MelBands; band++)
        {
            var first = bins;
            var last = -1;
            for (var k = 0; k < bins; k++)
            {
                if (raw[(k * MelBands) + band] != 0f)
                {
                    if (first == bins) first = k;
                    last = k;
                }
            }
            if (last < first)
            {
                bands[band] = new MelBandWeights(0, []);
            }
            else
            {
                var weights = new float[last - first + 1];
                for (var k = first; k <= last; k++)
                {
                    weights[k - first] = raw[(k * MelBands) + band];
                }
                bands[band] = new MelBandWeights(first, weights);
            }
        }
        return bands;
    }
}
