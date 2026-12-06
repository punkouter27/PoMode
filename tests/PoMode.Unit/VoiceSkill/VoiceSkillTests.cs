using PoMode.Api.Audio;
using PoMode.Api.Features.VoiceSkill;
using PoMode.Shared.Analysis;
using Xunit;

namespace PoMode.Unit.VoiceSkill;

public class VoiceSkillTests
{
    private const int SampleRate = 22050;

    [Fact]
    public void Generator_builds_five_slow_notes_with_difficulty_contours_and_varied_rhythms()
    {
        var easy = VoiceSkillGenerator.Generate(VoiceSkillRange.Medium, VoiceSkillDifficulty.Easy, seed: 42);
        var medium = VoiceSkillGenerator.Generate(VoiceSkillRange.Low, VoiceSkillDifficulty.Medium, seed: 42);
        var hard = VoiceSkillGenerator.Generate(VoiceSkillRange.High, VoiceSkillDifficulty.Hard, seed: 42);

        // Always 5 notes, deterministic for a seed, mixing half (2 beats) and whole (4 beats) rhythms.
        Assert.Equal(5, easy.Notes.Count);
        Assert.Equal(easy.Notes, VoiceSkillGenerator.Generate(VoiceSkillRange.Medium, VoiceSkillDifficulty.Easy, seed: 42).Notes);
        Assert.Contains(easy.Notes, n => n.Beats == 2 && n.RhythmLabel == "Half");
        Assert.Contains(easy.Notes, n => n.Beats == 4 && n.RhythmLabel == "Whole");
        Assert.True(easy.TotalDurationSec > 6.0);

        // Easy stays stepwise (every adjacent interval <= 2 semitones); Hard includes wider leaps (> 3 semitones).
        for (var i = 1; i < easy.Notes.Count; i++)
        {
            Assert.True(Math.Abs(easy.Notes[i].MidiPitch - easy.Notes[i - 1].MidiPitch) <= 2);
        }
        Assert.Contains(Enumerable.Range(1, hard.Notes.Count - 1),
            i => Math.Abs(hard.Notes[i].MidiPitch - hard.Notes[i - 1].MidiPitch) >= 4);

        // Vocal register separation: Low sits below High.
        Assert.True(medium.Notes.Average(n => n.MidiPitch) < hard.Notes.Average(n => n.MidiPitch));
    }

    [Fact]
    public void Evaluator_scores_in_tune_on_time_recording_high_and_detects_sharp_and_late_offsets()
    {
        var challenge = VoiceSkillGenerator.Generate(VoiceSkillRange.Medium, VoiceSkillDifficulty.Easy, seed: 101);

        var spotOn = RenderHum(challenge.Notes, centsOffset: 0.0, timingOffsetSec: 0.0);
        var spotOnResult = VoiceSkillEvaluator.Evaluate(spotOn, challenge.Notes);

        Assert.Equal(5, spotOnResult.NotesHit);
        Assert.Equal(5, spotOnResult.InTuneCount);
        Assert.Equal(5, spotOnResult.OnTimeCount);
        Assert.True(spotOnResult.OverallScore >= 90, $"Expected >= 90, got {spotOnResult.OverallScore}");
        Assert.True(spotOnResult.AverageAbsPitchErrorCents < 10.0, $"Expected < 10c, got {spotOnResult.AverageAbsPitchErrorCents}");
        Assert.True(spotOnResult.AverageAbsTimingErrorMs < 60.0, $"Expected < 60ms, got {spotOnResult.AverageAbsTimingErrorMs}");
        Assert.NotEmpty(spotOnResult.Trace);

        // Sing +38 cents sharp and +150 ms late on every note.
        var sharpLate = RenderHum(challenge.Notes, centsOffset: 38.0, timingOffsetSec: 0.15);
        var sharpLateResult = VoiceSkillEvaluator.Evaluate(sharpLate, challenge.Notes);

        Assert.Equal(5, sharpLateResult.NotesHit);
        Assert.True(sharpLateResult.MeanSignedPitchOffsetCents is > 28.0 and < 48.0,
            $"Expected ~+38c sharp, got {sharpLateResult.MeanSignedPitchOffsetCents}");
        Assert.True(sharpLateResult.MeanSignedTimingOffsetMs is > 90.0 and < 210.0,
            $"Expected ~+150ms late, got {sharpLateResult.MeanSignedTimingOffsetMs}");
        Assert.True(sharpLateResult.OverallScore < spotOnResult.OverallScore - 15);
    }

    [Fact]
    public void Evaluator_judges_strict_exact_octave_and_handles_silence()
    {
        var challenge = VoiceSkillGenerator.Generate(VoiceSkillRange.High, VoiceSkillDifficulty.Medium, seed: 7);

        // Singing cleanly one octave lower must count as wrong pitch under strict exact-octave rules.
        var octaveLow = RenderHum(challenge.Notes, centsOffset: -1200.0, timingOffsetSec: 0.0);
        var octaveResult = VoiceSkillEvaluator.Evaluate(octaveLow, challenge.Notes);

        Assert.Equal(5, octaveResult.NotesHit);
        Assert.Equal(0, octaveResult.InTuneCount);
        Assert.True(octaveResult.PitchScore <= 5, $"Expected strict octave penalty, got PitchScore {octaveResult.PitchScore}");
        Assert.True(octaveResult.MeanSignedPitchOffsetCents < -1100.0);

        // Pure silence produces a clean 0-hit result rather than throwing or guessing.
        var silence = new AudioBuffer(new float[SampleRate * 4], SampleRate, 1);
        var silentResult = VoiceSkillEvaluator.Evaluate(silence, challenge.Notes);

        Assert.Equal(0, silentResult.NotesHit);
        Assert.Equal(0, silentResult.OverallScore);
        Assert.Equal("No singing detected", silentResult.Verdict);
        Assert.Null(silentResult.AverageAbsPitchErrorCents);
    }

    [Fact]
    public void Evaluator_segments_legato_varied_rhythm_humming_accurately()
    {
        var challenge = VoiceSkillGenerator.Generate(VoiceSkillRange.Medium, VoiceSkillDifficulty.Hard, seed: 19);

        // Continuous legato hum (zero silence between notes, holding each note straight into the next).
        var legato = RenderHum(challenge.Notes, centsOffset: -12.0, timingOffsetSec: 0.0, legato: true);
        var result = VoiceSkillEvaluator.Evaluate(legato, challenge.Notes);

        Assert.Equal(5, result.NotesHit);
        Assert.True(result.PitchScore >= 80, $"Expected legato PitchScore >= 80, got {result.PitchScore}");
        Assert.True(result.AverageAbsPitchErrorCents < 22.0, $"Expected < 22c, got {result.AverageAbsPitchErrorCents}");
        Assert.True(result.MeanSignedPitchOffsetCents is < -2.0 and > -25.0);
    }

    /// <summary>Synthesizes a warm voice-like hum (fundamental + 2nd harmonic) at the exact times and pitches requested.</summary>
    private static AudioBuffer RenderHum(
        IReadOnlyList<VoiceSkillTargetNote> notes,
        double centsOffset,
        double timingOffsetSec,
        bool legato = false)
    {
        var totalSec = notes[^1].StartSec + notes[^1].DurationSec + Math.Max(0.4, timingOffsetSec + 0.35);
        var samples = new float[(int)Math.Ceiling(totalSec * SampleRate)];
        var phase = 0.0;

        for (var i = 0; i < notes.Count; i++)
        {
            var note = notes[i];
            var startSec = Math.Max(0.0, note.StartSec + timingOffsetSec);
            var endSec = legato && i + 1 < notes.Count
                ? Math.Max(startSec + 0.1, notes[i + 1].StartSec + timingOffsetSec)
                : startSec + note.DurationSec;

            var midi = note.MidiPitch + (centsOffset / 100.0);
            var freq = 440.0 * Math.Pow(2.0, (midi - 69.0) / 12.0);

            var startSample = Math.Clamp((int)(startSec * SampleRate), 0, samples.Length);
            var endSample = Math.Clamp((int)(endSec * SampleRate), startSample, samples.Length);
            var fadeSamples = Math.Min((int)(0.02 * SampleRate), Math.Max(1, (endSample - startSample) / 4));

            for (var s = startSample; s < endSample; s++)
            {
                var env = 1.0;
                if (!legato)
                {
                    if (s - startSample < fadeSamples)
                    {
                        env = (s - startSample) / (double)fadeSamples;
                    }
                    else if (endSample - s < fadeSamples)
                    {
                        env = (endSample - s) / (double)fadeSamples;
                    }
                }
                phase += 2.0 * Math.PI * freq / SampleRate;
                var value = (0.32 * Math.Sin(phase)) + (0.09 * Math.Sin(2.0 * phase));
                samples[s] = (float)(value * env);
            }
        }

        return new AudioBuffer(samples, SampleRate, 1);
    }
}
