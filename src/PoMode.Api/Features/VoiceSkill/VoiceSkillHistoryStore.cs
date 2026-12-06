using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PoMode.Api.Features.Analysis;
using PoMode.Shared.Analysis;

namespace PoMode.Api.Features.VoiceSkill;

/// <summary>
/// Persists voice skill test attempts per owner (guest initials), following the exact storage
/// pattern of <see cref="Push.PushSubscriptionStore"/>: one JSON file per hashed owner id under
/// <c>{jobs root}-voice-skill</c>, mirrored to the job blob container under <c>voice-skill-history/</c>
/// so progress syncs across devices and survives restarts.
/// </summary>
public sealed class VoiceSkillHistoryStore(JobStore jobs, TimeProvider time, JobBlobStorage? blobs = null) : IDisposable
{
    private const string BlobPrefix = "voice-skill-history";
    private const int MaxStoredPerOwner = 50;
    private const int RecentDisplayCount = 12;

    private readonly SemaphoreSlim _gate = new(1, 1);

    private string RootPath => jobs.SiblingPath("voice-skill");

    public async Task<VoiceSkillHistoryDto> GetHistoryAsync(string ownerId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return Summarize(await ReadAsync(ownerId, ct));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VoiceSkillAttemptDto> RecordAsync(
        string ownerId,
        VoiceSkillDifficulty difficulty,
        VoiceSkillRange range,
        VoiceSkillResultDto result,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var attempt = new VoiceSkillAttemptDto(
                Id: Guid.NewGuid().ToString("N")[..12],
                TakenAt: time.GetUtcNow(),
                Difficulty: difficulty,
                Range: range,
                OverallScore: result.OverallScore,
                PitchScore: result.PitchScore,
                TimingScore: result.TimingScore,
                AverageAbsPitchErrorCents: result.AverageAbsPitchErrorCents,
                MeanSignedPitchOffsetCents: result.MeanSignedPitchOffsetCents,
                AverageAbsTimingErrorMs: result.AverageAbsTimingErrorMs,
                NotesHit: result.NotesHit,
                TotalNotes: result.TotalNotes,
                Verdict: result.Verdict);

            var existing = await ReadAsync(ownerId, ct);
            var updated = new List<VoiceSkillAttemptDto>(Math.Min(existing.Count + 1, MaxStoredPerOwner))
            {
                attempt,
            };
            updated.AddRange(existing.OrderByDescending(a => a.TakenAt).Take(MaxStoredPerOwner - 1));

            await WriteAsync(ownerId, updated, ct);
            return attempt;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes all saved voice skill attempts for this owner (account data deletion).</summary>
    public async Task RemoveAllAsync(string ownerId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await WriteAsync(ownerId, [], ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static VoiceSkillHistoryDto Summarize(List<VoiceSkillAttemptDto> attempts)
    {
        if (attempts.Count == 0)
        {
            return new VoiceSkillHistoryDto(0, null, null, null, []);
        }

        var ordered = attempts.OrderByDescending(a => a.TakenAt).ToList();
        var bestScore = ordered.Max(a => a.OverallScore);
        var avgScore = Math.Round(ordered.Average(a => a.OverallScore), 1);
        var centsValues = ordered.Where(a => a.AverageAbsPitchErrorCents is not null)
            .Select(a => a.AverageAbsPitchErrorCents!.Value)
            .ToList();
        double? bestCents = centsValues.Count > 0 ? Math.Round(centsValues.Min(), 1) : null;

        return new VoiceSkillHistoryDto(
            TotalAttempts: ordered.Count,
            BestScore: bestScore,
            AverageScore: avgScore,
            BestAvgCents: bestCents,
            Recent: [.. ordered.Take(RecentDisplayCount)]);
    }

    private static string FileNameOf(string ownerId)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ownerId))) + ".json";

    private async Task<List<VoiceSkillAttemptDto>> ReadAsync(string ownerId, CancellationToken ct)
    {
        var fileName = FileNameOf(ownerId);
        var path = Path.Combine(RootPath, fileName);
        if (!File.Exists(path))
        {
            if (blobs is null || await blobs.TryDownloadAsync(BlobPrefix, fileName, ct) is not { } restored)
            {
                return [];
            }
            Directory.CreateDirectory(RootPath);
            await File.WriteAllBytesAsync(path, restored, ct);
        }
        try
        {
            return JsonSerializer.Deserialize<List<VoiceSkillAttemptDto>>(
                await File.ReadAllTextAsync(path, ct), JobStore.JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task WriteAsync(string ownerId, List<VoiceSkillAttemptDto> attempts, CancellationToken ct)
    {
        var fileName = FileNameOf(ownerId);
        var path = Path.Combine(RootPath, fileName);
        if (attempts.Count == 0)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            blobs?.DeleteBlob(BlobPrefix, fileName);
            return;
        }
        Directory.CreateDirectory(RootPath);
        var tempPath = path + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(attempts, JobStore.JsonOptions), ct);
        File.Move(tempPath, path, overwrite: true);
        if (blobs is not null)
        {
            await blobs.MirrorFileAsync(BlobPrefix, fileName, path, ct);
        }
    }

    public void Dispose() => _gate.Dispose();
}
