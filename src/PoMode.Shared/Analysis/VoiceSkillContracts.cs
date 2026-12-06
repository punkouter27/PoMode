namespace PoMode.Shared.Analysis;

/// <summary>
/// Vocal register preset for the 5-note voice skill test, so any singer starts inside a comfortable
/// range before humming back the phrase in the exact octave.
/// </summary>
public enum VoiceSkillRange
{
    Low,
    Medium,
    High,
}

/// <summary>
/// Melodic difficulty tier for the 5-note voice skill test: stepwise motion, diatonic skips,
/// or wider leaps and chromatic pitches.
/// </summary>
public enum VoiceSkillDifficulty
{
    Easy,
    Medium,
    Hard,
}

/// <summary>One target note in a 5-note voice skill test phrase, including its rhythm value (half or whole note).</summary>
public sealed record VoiceSkillTargetNote(
    int Index,
    int MidiPitch,
    string Label,
    double StartSec,
    double DurationSec,
    int Beats,
    string RhythmLabel);

/// <summary>
/// A 5-note slow vocal matching challenge generated server-side: exact target pitches, note labels,
/// varied half/whole note durations, and beat tempo for the 4-beat count-in.
/// </summary>
public sealed record VoiceSkillChallengeDto(
    int Seed,
    VoiceSkillRange Range,
    string RangeLabel,
    VoiceSkillDifficulty Difficulty,
    string DifficultyLabel,
    double Bpm,
    double BeatDurationSec,
    double TotalDurationSec,
    IReadOnlyList<VoiceSkillTargetNote> Notes);

/// <summary>Detailed pitch and timing breakdown for one of the 5 target notes.</summary>
public sealed record VoiceSkillNoteResultDto(
    int Index,
    int TargetMidi,
    string TargetLabel,
    double TargetStartSec,
    double TargetDurationSec,
    int Beats,
    string RhythmLabel,
    bool Detected,
    double? SungMidi,
    string? SungLabel,
    double? PitchOffsetCents,
    double? AbsPitchErrorCents,
    double? StabilityCents,
    double? ActualStartSec,
    double? ActualDurationSec,
    double? TimingOffsetMs,
    double? DurationOffsetMs,
    int PitchScore,
    int TimingScore,
    string Verdict);

/// <summary>One continuous pitch sample from the singer's take, for plotting target vs. hummed pitch.</summary>
public sealed record VoiceSkillTracePoint(double TimeSec, double MidiPitch);

/// <summary>
/// Full judgment of a 5-note voice skill test: overall, pitch and timing scores, plain-English
/// summary, aggregate pitch/timing error statistics, per-note breakdown, and the sung pitch trace.
/// Pitch is judged strictly against the target octave.
/// </summary>
public sealed record VoiceSkillResultDto(
    int OverallScore,
    int PitchScore,
    int TimingScore,
    string Verdict,
    string Summary,
    int NotesHit,
    int TotalNotes,
    int InTuneCount,
    int OnTimeCount,
    double? AverageAbsPitchErrorCents,
    double? MeanSignedPitchOffsetCents,
    double? AverageStabilityCents,
    double? AverageAbsTimingErrorMs,
    double? MeanSignedTimingOffsetMs,
    double? AverageDurationErrorMs,
    IReadOnlyList<VoiceSkillNoteResultDto> Notes,
    IReadOnlyList<VoiceSkillTracePoint> Trace);

/// <summary>One saved voice skill test attempt stored server-side under the user's initials.</summary>
public sealed record VoiceSkillAttemptDto(
    string Id,
    DateTimeOffset TakenAt,
    VoiceSkillDifficulty Difficulty,
    VoiceSkillRange Range,
    int OverallScore,
    int PitchScore,
    int TimingScore,
    double? AverageAbsPitchErrorCents,
    double? MeanSignedPitchOffsetCents,
    double? AverageAbsTimingErrorMs,
    int NotesHit,
    int TotalNotes,
    string Verdict);

/// <summary>Summary and recent attempts for the signed-in guest's voice skill test history.</summary>
public sealed record VoiceSkillHistoryDto(
    int TotalAttempts,
    int? BestScore,
    double? AverageScore,
    double? BestAvgCents,
    IReadOnlyList<VoiceSkillAttemptDto> Recent);
