using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using PoMode.Api.Audio;
using PoMode.Api.Features.Analysis;
using PoMode.Api.Features.VoiceSkill;
using PoMode.Shared.Analysis;
using PoMode.Shared.Serialization;
using Xunit;

namespace PoMode.Integration;

public sealed class VoiceSkillIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"pomode-vskill-{Guid.NewGuid():N}");
    private readonly string _modelsRoot = Path.Combine(Path.GetTempPath(), $"pomode-vskill-models-{Guid.NewGuid():N}");

    public void Dispose()
    {
        foreach (var dir in new[] { _root, _root + "-voice-skill", _modelsRoot })
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private VoiceSkillHistoryStore NewStore() => new(
        new JobStore(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Jobs:RootPath"] = _root }).Build(), TimeProvider.System),
        TimeProvider.System);

    [Fact]
    public async Task VoiceSkillHistoryStore_persists_attempts_per_owner_computes_bests_and_deletes_cleanly()
    {
        var ct = CancellationToken.None;
        var store = NewStore();

        var first = DummyResult(overall: 74, pitch: 70, timing: 80, avgCents: 28.4, signedCents: 14.0, avgMs: 75);
        var second = DummyResult(overall: 92, pitch: 94, timing: 89, avgCents: 11.2, signedCents: -4.0, avgMs: 40);

        await store.RecordAsync("initials:AAA", VoiceSkillDifficulty.Easy, VoiceSkillRange.Medium, first, ct);
        await store.RecordAsync("initials:AAA", VoiceSkillDifficulty.Medium, VoiceSkillRange.Medium, second, ct);
        await store.RecordAsync("initials:BBB", VoiceSkillDifficulty.Hard, VoiceSkillRange.High, first, ct);

        // Fresh store over the same folder simulates a restart or another device under the same initials.
        var reloaded = await NewStore().GetHistoryAsync("initials:AAA", ct);
        Assert.Equal(2, reloaded.TotalAttempts);
        Assert.Equal(92, reloaded.BestScore);
        Assert.Equal(83.0, reloaded.AverageScore);
        Assert.Equal(11.2, reloaded.BestAvgCents);
        Assert.Equal(2, reloaded.Recent.Count);

        // Owners are strictly isolated.
        var bob = await NewStore().GetHistoryAsync("initials:BBB", ct);
        Assert.Equal(1, bob.TotalAttempts);
        Assert.Equal(74, bob.BestScore);

        // Deleting account data wipes only that owner's history.
        await store.RemoveAllAsync("initials:AAA", ct);
        Assert.Equal(0, (await NewStore().GetHistoryAsync("initials:AAA", ct)).TotalAttempts);
        Assert.Equal(1, (await NewStore().GetHistoryAsync("initials:BBB", ct)).TotalAttempts);
    }

    [Fact]
    public async Task VoiceSkill_endpoints_generate_evaluate_and_save_history_per_user()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b
                .UseEnvironment("Test")
                .UseSetting("Jobs:RootPath", _root)
                .UseSetting("Jobs:Storage:Mode", "FileSystem")
                .UseSetting("Models:RootPath", _modelsRoot)
                .UseSetting("Models:AutoDownload", "false"));

        using var anonClient = factory.CreateClient();
        var challenge = await anonClient.GetFromJsonAsync(
            "/api/voice-skill/challenge?range=Medium&difficulty=Easy&seed=12",
            PoModeJsonContext.Default.VoiceSkillChallengeDto);
        Assert.NotNull(challenge);
        Assert.Equal(5, challenge.Notes.Count);
        Assert.Equal(VoiceSkillDifficulty.Easy, challenge.Difficulty);

        // Unauthenticated history and evaluate requests are refused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync("/api/voice-skill/history")).StatusCode);

        // Authenticated caller (FakeAuth header in Test environment) evaluates a clean 5-note WAV.
        using var authedClient = factory.CreateClient();
        authedClient.DefaultRequestHeaders.Add("X-Fake-User", "singer-one");

        var wavBytes = SynthesizeWav(challenge.Notes);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wavBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "voice-skill.wav");
        form.Add(new StringContent(JsonSerializer.Serialize([.. challenge.Notes], PoModeJsonContext.Default.ListVoiceSkillTargetNote)), "targets");
        form.Add(new StringContent("Easy"), "difficulty");
        form.Add(new StringContent("Medium"), "range");

        using var evalResponse = await authedClient.PostAsync("/api/voice-skill/evaluate", form);
        Assert.Equal(HttpStatusCode.OK, evalResponse.StatusCode);

        var result = await evalResponse.Content.ReadFromJsonAsync(PoModeJsonContext.Default.VoiceSkillResultDto);
        Assert.NotNull(result);
        Assert.Equal(5, result.NotesHit);
        Assert.True(result.OverallScore >= 85, $"Expected >= 85 on clean WAV, got {result.OverallScore}");

        // History reflects the saved attempt for this user only.
        var history = await authedClient.GetFromJsonAsync("/api/voice-skill/history", PoModeJsonContext.Default.VoiceSkillHistoryDto);
        Assert.NotNull(history);
        Assert.Equal(1, history.TotalAttempts);
        Assert.Equal(result.OverallScore, history.BestScore);
    }

    private static VoiceSkillResultDto DummyResult(int overall, int pitch, int timing, double avgCents, double signedCents, double avgMs) => new(
        OverallScore: overall,
        PitchScore: pitch,
        TimingScore: timing,
        Verdict: "Solid match",
        Summary: "Matched 5 of 5 notes.",
        NotesHit: 5,
        TotalNotes: 5,
        InTuneCount: 5,
        OnTimeCount: 5,
        AverageAbsPitchErrorCents: avgCents,
        MeanSignedPitchOffsetCents: signedCents,
        AverageStabilityCents: 10.0,
        AverageAbsTimingErrorMs: avgMs,
        MeanSignedTimingOffsetMs: 12.0,
        AverageDurationErrorMs: 45.0,
        Notes: [],
        Trace: []);

    private static byte[] SynthesizeWav(IReadOnlyList<VoiceSkillTargetNote> notes)
    {
        const int sr = 22050;
        var totalSec = notes[^1].StartSec + notes[^1].DurationSec + 0.4;
        var samples = new float[(int)Math.Ceiling(totalSec * sr)];
        foreach (var note in notes)
        {
            var freq = 440.0 * Math.Pow(2.0, (note.MidiPitch - 69.0) / 12.0);
            var start = (int)(note.StartSec * sr);
            var end = Math.Min(samples.Length, (int)((note.StartSec + note.DurationSec) * sr));
            for (var s = start; s < end; s++)
            {
                samples[s] = (float)(0.35 * Math.Sin(2.0 * Math.PI * freq * (s - start) / sr));
            }
        }
        var temp = Path.Combine(Path.GetTempPath(), $"pomode-vskill-test-{Guid.NewGuid():N}.wav");
        try
        {
            WavWriter.Write(temp, new AudioBuffer(samples, sr, 1));
            return File.ReadAllBytes(temp);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
