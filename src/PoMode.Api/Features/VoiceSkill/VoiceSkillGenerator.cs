using PoMode.Api.Features.SongStatistics;
using PoMode.Shared.Analysis;

namespace PoMode.Api.Features.VoiceSkill;

/// <summary>
/// Generates a slow 5-note vocal skill challenge with varied half-note (2-beat) and whole-note
/// (4-beat) rhythms across three melodic difficulty tiers: Easy (steps), Medium (skips), and
/// Hard (wider leaps and chromatics).
/// </summary>
public static class VoiceSkillGenerator
{
    public const int NoteCount = 5;

    /// <summary>Beat pulse: 100 BPM (0.60 s per beat). Half notes span 2 beats (1.20 s) and whole
    /// notes span 4 beats (2.40 s), so every phrase unfolds slowly with clear rhythmic contrast.</summary>
    public const double BeatBpm = 100.0;
    public const double BeatDurationSec = 60.0 / BeatBpm; // 0.60 s

    private const double HalfHoldSec = 0.95;   // 2 beats = 1.20 s slot (0.25 s breath)
    private const double WholeHoldSec = 2.05;  // 4 beats = 2.40 s slot (0.35 s breath)

    /// <summary>Stepwise major-scale phrases (adjacent intervals ≤ 2 semitones).</summary>
    private static readonly int[][] EasyContours =
    [
        [0, 2, 4, 2, 0],
        [0, 2, 4, 5, 4],
        [4, 2, 0, 2, 4],
        [2, 4, 5, 4, 2],
        [5, 4, 2, 0, 2],
        [0, 2, 0, 2, 4],
        [4, 5, 4, 2, 0],
        [2, 0, 2, 4, 5],
    ];

    /// <summary>Diatonic skips and triadic turns (thirds and fourths, max leap 5 semitones).</summary>
    private static readonly int[][] MediumContours =
    [
        [0, 4, 7, 4, 2],
        [0, 2, 5, 4, 7],
        [7, 4, 2, 5, 4],
        [0, 5, 4, 7, 5],
        [4, 7, 5, 2, 0],
        [0, 4, 2, 5, 0],
        [2, 5, 7, 4, 2],
        [7, 4, 5, 2, 0],
    ];

    /// <summary>Wider leaps (fifths, sixths, minor sevenths) and chromatic colour tones.</summary>
    private static readonly int[][] HardContours =
    [
        [0, 7, 3, 6, 7],
        [0, 6, 4, 9, 7],
        [7, 1, 4, 8, 7],
        [0, 8, 5, 10, 7],
        [2, 9, 6, 1, 4],
        [0, 5, 10, 6, 9],
        [9, 3, 7, 1, 4],
        [0, 9, 4, 10, 6],
    ];

    /// <summary>Varied 5-note rhythm patterns mixing half notes (2 beats) and whole notes (4 beats).</summary>
    private static readonly int[][] RhythmPatterns =
    [
        [2, 2, 4, 2, 4],
        [4, 2, 2, 4, 2],
        [2, 4, 2, 2, 4],
        [2, 2, 2, 4, 4],
        [4, 2, 4, 2, 2],
        [2, 4, 2, 4, 2],
    ];

    public static VoiceSkillChallengeDto Generate(
        VoiceSkillRange range = VoiceSkillRange.Medium,
        VoiceSkillDifficulty difficulty = VoiceSkillDifficulty.Easy,
        int? seed = null)
    {
        var actualSeed = seed ?? Random.Shared.Next(1, 100_000);
        var rng = new Random(actualSeed);

        var (baseMidi, rangeLabel) = range switch
        {
            VoiceSkillRange.Low => (48, "Low (C3–A3)"),
            VoiceSkillRange.High => (60, "High (C4–A4)"),
            _ => (55, "Medium (G3–E4)"),
        };

        var (contours, difficultyLabel) = difficulty switch
        {
            VoiceSkillDifficulty.Medium => (MediumContours, "Medium · skips"),
            VoiceSkillDifficulty.Hard => (HardContours, "Hard · leaps & chromatics"),
            _ => (EasyContours, "Easy · steps"),
        };

        // Shift the phrase root 0–2 semitones inside the chosen register so consecutive phrases
        // vary while keeping even Hard contours comfortably singable in the exact octave.
        var rootMidi = baseMidi + rng.Next(0, 3);
        var contour = contours[rng.Next(contours.Length)];
        var rhythm = RhythmPatterns[rng.Next(RhythmPatterns.Length)];

        var notes = new VoiceSkillTargetNote[NoteCount];
        var cursorSec = 0.0;
        for (var i = 0; i < NoteCount; i++)
        {
            var midi = rootMidi + contour[i];
            var beats = rhythm[i];
            var isWhole = beats >= 4;
            var holdSec = isWhole ? WholeHoldSec : HalfHoldSec;
            var slotSec = beats * BeatDurationSec;

            notes[i] = new VoiceSkillTargetNote(
                Index: i + 1,
                MidiPitch: midi,
                Label: SongStatsBuilder.PitchLabel(midi),
                StartSec: Math.Round(cursorSec, 3),
                DurationSec: holdSec,
                Beats: beats,
                RhythmLabel: isWhole ? "Whole" : "Half");

            cursorSec += slotSec;
        }

        return new VoiceSkillChallengeDto(
            Seed: actualSeed,
            Range: range,
            RangeLabel: rangeLabel,
            Difficulty: difficulty,
            DifficultyLabel: difficultyLabel,
            Bpm: BeatBpm,
            BeatDurationSec: BeatDurationSec,
            TotalDurationSec: Math.Round(cursorSec, 3),
            Notes: notes);
    }
}
