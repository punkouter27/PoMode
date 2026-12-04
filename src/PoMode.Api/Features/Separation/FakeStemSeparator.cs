using PoMode.Api.Audio;
using PoMode.Api.Pipeline;
using PoMode.Shared.Analysis;

namespace PoMode.Api.Features.Separation;

/// <summary>Phase-2 stand-in: copies the input as both stems so downstream stages have real WAV files.</summary>
public sealed class FakeStemSeparator : IStemSeparator
{
    public string Name => nameof(FakeStemSeparator);
    public ExecutionTier Tier => ExecutionTier.Local;
    public bool IsPlaceholder => true;
    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(true);

    public Task SeparateAsync(StageContext context, CancellationToken ct)
    {
        var vocalsPath = Path.Combine(context.JobDir, "vocals.wav");
        var instrumentalPath = Path.Combine(context.JobDir, "instrumental.wav");
        if (string.Equals(Path.GetExtension(context.InputPath), ".wav", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(context.InputPath, vocalsPath, overwrite: true);
            File.Copy(context.InputPath, instrumentalPath, overwrite: true);
        }
        else
        {
            // Never copy raw MP3 bytes into .wav files served as audio/wav.
            var decoded = AudioDecoder.Decode(context.InputPath);
            WavWriter.Write(vocalsPath, decoded);
            File.Copy(vocalsPath, instrumentalPath, overwrite: true);
        }
        return Task.CompletedTask;
    }
}
