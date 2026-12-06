using PoMode.Api.Audio;
using PoMode.Api.Features.PitchTracking;
using PoMode.Api.Features.SongStatistics;
using PoMode.Shared.Analysis;

namespace PoMode.Api.Features.VoiceSkill;

/// <summary>
/// Judges a hummed recording against a sequence of slow target notes for pitch accuracy (cents off
/// true pitch and steadiness, strictly in the target octave) and timing accuracy (onset early/late
/// in ms and half/whole note hold length). Pure DSP built on
/// <see cref="YinMelodyTranscriber.TrackFrames"/> — deterministic, model-free, never uses mock data.
/// </summary>
public static class VoiceSkillEvaluator
{
    /// <summary>Recordings quieter than this peak amplitude are treated as silence.</summary>
    private const float MinAudioPeak = 0.006f;

    /// <summary>Minimum voiced run length (~93 ms) to count as a sung note rather than a breath blip.</summary>
    private const int MinNoteFrames = 4;

    /// <summary>Within ±25 cents counts as solidly in tune.</summary>
    public const double InTuneCentsThreshold = 25.0;

    /// <summary>Within ±100 ms of the target beat counts as on time.</summary>
    public const double OnTimeMsThreshold = 100.0;

    public static VoiceSkillResultDto Evaluate(AudioBuffer audio, IReadOnlyList<VoiceSkillTargetNote> targets)
    {
        if (targets.Count == 0)
        {
            throw new ArgumentException("At least one target note is required.", nameof(targets));
        }

        var ordered = targets.OrderBy(t => t.StartSec).ToArray();
        var mono = AudioDecoder.ToMono(audio);
        var peak = FindPeak(mono.Samples);
        if (peak < MinAudioPeak)
        {
            return EmptyResult(ordered, "No singing was detected. Try humming a little louder and closer to the microphone.");
        }

        // Gently boost quiet hums (capped at 4×) so soft voices still clear YIN's silence floor
        // without amplifying pure room noise into fake pitch.
        var normalized = NormalizeIfQuiet(mono, peak);
        var frames = YinMelodyTranscriber.TrackFrames(normalized, tuningOffsetCents: 0.0, silenceRms: 0.008);
        if (frames.Count == 0 || frames.All(f => f.MidiPitch is null))
        {
            return EmptyResult(ordered, "Could not detect steady pitched humming. Hum clearly on one syllable like \"mmm\" or \"la\".");
        }

        var boundaries = FindSlotBoundaries(frames, ordered);

        var noteResults = new List<VoiceSkillNoteResultDto>(ordered.Length);
        for (var i = 0; i < ordered.Length; i++)
        {
            var target = ordered[i];
            var (slotStart, slotEnd) = boundaries[i];
            noteResults.Add(JudgeNote(frames, target, slotStart, slotEnd));
        }

        var trace = BuildTrace(frames, ordered[^1].StartSec + ordered[^1].DurationSec + 0.6);
        return Summarize(noteResults, trace);
    }

    private static float FindPeak(float[] samples)
    {
        var peak = 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            var abs = Math.Abs(samples[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }
        return peak;
    }

    private static AudioBuffer NormalizeIfQuiet(AudioBuffer mono, float peak)
    {
        if (peak >= 0.25f)
        {
            return mono;
        }
        var gain = Math.Min(4.0f, 0.35f / peak);
        var scaled = new float[mono.Samples.Length];
        for (var i = 0; i < mono.Samples.Length; i++)
        {
            scaled[i] = Math.Clamp(mono.Samples[i] * gain, -1f, 1f);
        }
        return new AudioBuffer(scaled, mono.SampleRate, 1);
    }

    /// <summary>
    /// Partitions the recording into one time window per target note. Handles both detached humming
    /// (with silent gaps between notes) and legato humming (continuous voice moving from pitch A to B)
    /// across varied half-note and whole-note durations.
    /// </summary>
    private static (double Start, double End)[] FindSlotBoundaries(
        IReadOnlyList<PitchFrame> frames, VoiceSkillTargetNote[] targets)
    {
        var splitTimes = new double[targets.Length + 1];
        splitTimes[0] = Math.Max(0.0, targets[0].StartSec - 0.35);
        splitTimes[targets.Length] = targets[^1].StartSec + targets[^1].DurationSec + 0.55;

        for (var i = 1; i < targets.Length; i++)
        {
            var prev = targets[i - 1];
            var curr = targets[i];
            var prevEnd = prev.StartSec + prev.DurationSec;
            var defaultMid = (prevEnd + curr.StartSec) / 2.0;

            var searchFrom = prev.StartSec + (prev.DurationSec * 0.45);
            var searchTo = curr.StartSec + (curr.DurationSec * 0.55);

            var startIdx = FrameIndexAtOrAfter(frames, searchFrom);
            var endIdx = FrameIndexAtOrBefore(frames, searchTo);
            if (endIdx <= startIdx + 1)
            {
                splitTimes[i] = defaultMid;
                continue;
            }

            // 1. Prefer a real silence/breath gap near the expected boundary.
            var bestGapTime = FindBestUnvoicedGap(frames, startIdx, endIdx, defaultMid);
            if (bestGapTime is { } gapTime)
            {
                splitTimes[i] = gapTime;
                continue;
            }

            // 2. Legato humming (no silence gap): find the exact pitch transition frame (or loudness
            // dip if the two adjacent targets are the same pitch).
            splitTimes[i] = prev.MidiPitch != curr.MidiPitch
                ? FindPitchSplit(frames, startIdx, endIdx, prev.MidiPitch, curr.MidiPitch)
                : FindRmsDipSplit(frames, startIdx, endIdx, defaultMid);
        }

        var bounds = new (double Start, double End)[targets.Length];
        for (var i = 0; i < targets.Length; i++)
        {
            var start = splitTimes[i];
            var end = Math.Max(start + 0.1, splitTimes[i + 1]);
            bounds[i] = (start, end);
        }
        return bounds;
    }

    private static double? FindBestUnvoicedGap(
        IReadOnlyList<PitchFrame> frames, int startIdx, int endIdx, double preferredTime)
    {
        double? bestCenter = null;
        var bestDist = double.MaxValue;
        var runStart = -1;

        for (var idx = startIdx; idx <= endIdx + 1; idx++)
        {
            var unvoiced = idx <= endIdx && frames[idx].MidiPitch is null;
            if (unvoiced && runStart < 0)
            {
                runStart = idx;
            }
            else if (!unvoiced && runStart >= 0)
            {
                var runLen = idx - runStart;
                // Two consecutive unvoiced frames (~46 ms) reliably separate two detached hums.
                if (runLen >= 2)
                {
                    var center = (frames[runStart].TimeSec + frames[idx - 1].TimeSec + YinMelodyTranscriber.HopSeconds) / 2.0;
                    var dist = Math.Abs(center - preferredTime);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestCenter = center;
                    }
                }
                runStart = -1;
            }
        }
        return bestCenter;
    }

    private static double FindPitchSplit(
        IReadOnlyList<PitchFrame> frames, int startIdx, int endIdx, int prevPitch, int currPitch)
    {
        var bestSplit = (startIdx + endIdx) / 2;
        var bestCost = double.MaxValue;

        for (var split = startIdx + 1; split <= endIdx; split++)
        {
            var cost = 0.0;
            for (var j = startIdx; j < split; j++)
            {
                if (frames[j].MidiPitch is { } m)
                {
                    cost += Math.Min(Math.Abs(m - prevPitch), 4.0);
                }
            }
            for (var j = split; j <= endIdx; j++)
            {
                if (frames[j].MidiPitch is { } m)
                {
                    cost += Math.Min(Math.Abs(m - currPitch), 4.0);
                }
            }
            if (cost < bestCost)
            {
                bestCost = cost;
                bestSplit = split;
            }
        }
        return frames[bestSplit].TimeSec;
    }

    private static double FindRmsDipSplit(
        IReadOnlyList<PitchFrame> frames, int startIdx, int endIdx, double defaultMid)
    {
        var minIdx = -1;
        var minRms = double.MaxValue;
        var maxRms = 0.0;
        for (var j = startIdx; j <= endIdx; j++)
        {
            if (frames[j].Rms > maxRms)
            {
                maxRms = frames[j].Rms;
            }
            if (frames[j].Rms < minRms)
            {
                minRms = frames[j].Rms;
                minIdx = j;
            }
        }
        return minIdx >= 0 && maxRms > 0 && minRms < maxRms * 0.65
            ? frames[minIdx].TimeSec
            : defaultMid;
    }

    private static VoiceSkillNoteResultDto JudgeNote(
        IReadOnlyList<PitchFrame> frames,
        VoiceSkillTargetNote target,
        double slotStart,
        double slotEnd)
    {
        var runs = ExtractVoicedRuns(frames, slotStart, slotEnd);
        var expectedCenter = target.StartSec + (target.DurationSec / 2.0);
        var best = runs
            .Where(r => r.Frames.Count >= MinNoteFrames)
            .OrderByDescending(r => r.Frames.Count)
            .ThenBy(r => Math.Abs(((r.StartSec + r.EndSec) / 2.0) - expectedCenter))
            .FirstOrDefault();

        if (best is null)
        {
            return new VoiceSkillNoteResultDto(
                Index: target.Index,
                TargetMidi: target.MidiPitch,
                TargetLabel: target.Label,
                TargetStartSec: target.StartSec,
                TargetDurationSec: target.DurationSec,
                Beats: target.Beats,
                RhythmLabel: target.RhythmLabel,
                Detected: false,
                SungMidi: null,
                SungLabel: null,
                PitchOffsetCents: null,
                AbsPitchErrorCents: null,
                StabilityCents: null,
                ActualStartSec: null,
                ActualDurationSec: null,
                TimingOffsetMs: null,
                DurationOffsetMs: null,
                PitchScore: 0,
                TimingScore: 0,
                Verdict: "Missed");
        }

        // Trim the first and last 20% of the held note so natural attack scoop and release taper
        // do not unfairly penalise pitch accuracy (same principle as IntonationMeter).
        var voiced = best.Frames;
        var trim = voiced.Count >= 6 ? (int)Math.Floor(voiced.Count * 0.2) : 0;
        var core = voiced.Skip(trim).Take(Math.Max(1, voiced.Count - (2 * trim)))
            .Select(f => f.MidiPitch!.Value)
            .Order()
            .ToArray();

        var sungMidi = core[core.Length / 2];
        var meanMidi = core.Average();
        var stabilityCents = Math.Sqrt(core.Sum(m => (m - meanMidi) * (m - meanMidi)) / core.Length) * 100.0;

        // Strict exact octave: compare directly against the target MIDI pitch.
        var pitchOffsetCents = (sungMidi - target.MidiPitch) * 100.0;
        var absPitchCents = Math.Abs(pitchOffsetCents);

        var actualStart = best.StartSec;
        var actualDuration = best.EndSec - best.StartSec;
        var timingOffsetMs = (actualStart - target.StartSec) * 1000.0;
        var durationOffsetMs = (actualDuration - target.DurationSec) * 1000.0;

        var pitchScore = ComputePitchScore(absPitchCents, stabilityCents);
        var timingScore = ComputeTimingScore(Math.Abs(timingOffsetMs), Math.Abs(durationOffsetMs));

        var roundedMidi = Math.Clamp((int)Math.Round(sungMidi), 0, 127);
        var verdict = BuildNoteVerdict(pitchOffsetCents, timingOffsetMs);

        return new VoiceSkillNoteResultDto(
            Index: target.Index,
            TargetMidi: target.MidiPitch,
            TargetLabel: target.Label,
            TargetStartSec: target.StartSec,
            TargetDurationSec: target.DurationSec,
            Beats: target.Beats,
            RhythmLabel: target.RhythmLabel,
            Detected: true,
            SungMidi: Math.Round(sungMidi, 3),
            SungLabel: SongStatsBuilder.PitchLabel(roundedMidi),
            PitchOffsetCents: Math.Round(pitchOffsetCents, 1),
            AbsPitchErrorCents: Math.Round(absPitchCents, 1),
            StabilityCents: Math.Round(stabilityCents, 1),
            ActualStartSec: Math.Round(actualStart, 3),
            ActualDurationSec: Math.Round(actualDuration, 3),
            TimingOffsetMs: Math.Round(timingOffsetMs, 0),
            DurationOffsetMs: Math.Round(durationOffsetMs, 0),
            PitchScore: pitchScore,
            TimingScore: timingScore,
            Verdict: verdict);
    }

    private sealed record VoicedRun(List<PitchFrame> Frames, double StartSec, double EndSec);

    private static List<VoicedRun> ExtractVoicedRuns(
        IReadOnlyList<PitchFrame> frames, double slotStart, double slotEnd)
    {
        var runs = new List<VoicedRun>();
        List<PitchFrame>? current = null;
        var unvoicedGap = 0;

        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (f.TimeSec < slotStart)
            {
                continue;
            }
            if (f.TimeSec > slotEnd)
            {
                break;
            }

            if (f.MidiPitch is not null)
            {
                current ??= [];
                current.Add(f);
                unvoicedGap = 0;
            }
            else if (current is not null)
            {
                unvoicedGap++;
                if (unvoicedGap > 1)
                {
                    runs.Add(new VoicedRun(current, current[0].TimeSec, current[^1].TimeSec + YinMelodyTranscriber.HopSeconds));
                    current = null;
                    unvoicedGap = 0;
                }
            }
        }

        if (current is not null)
        {
            runs.Add(new VoicedRun(current, current[0].TimeSec, current[^1].TimeSec + YinMelodyTranscriber.HopSeconds));
        }
        return runs;
    }

    private static int ComputePitchScore(double absCents, double stabilityCents)
    {
        var accuracy = 100.0 * Math.Exp(-Math.Pow(absCents / 75.0, 1.5));
        var wobblePenalty = Math.Max(0.0, stabilityCents - 25.0) * 0.25;
        return (int)Math.Round(Math.Clamp(accuracy - wobblePenalty, 0.0, 100.0));
    }

    private static int ComputeTimingScore(double absOnsetMs, double absDurationMs)
    {
        var onset = 100.0 * Math.Exp(-Math.Pow(absOnsetMs / 180.0, 1.5));
        var duration = 100.0 * Math.Exp(-Math.Pow(absDurationMs / 320.0, 1.5));
        return (int)Math.Round(Math.Clamp((0.65 * onset) + (0.35 * duration), 0.0, 100.0));
    }

    private static string BuildNoteVerdict(double pitchOffsetCents, double timingOffsetMs)
    {
        var absCents = Math.Abs(pitchOffsetCents);
        var pitchWord = absCents <= 15.0 ? "Spot on"
            : absCents <= InTuneCentsThreshold ? "In tune"
            : absCents <= 55.0 ? (pitchOffsetCents > 0 ? "Slightly sharp" : "Slightly flat")
            : absCents >= 1000.0 ? (pitchOffsetCents > 0 ? "Octave high" : "Octave low")
            : (pitchOffsetCents > 0 ? "Sharp" : "Flat");

        var absMs = Math.Abs(timingOffsetMs);
        var timeWord = absMs <= 45.0 ? "right on time"
            : absMs <= OnTimeMsThreshold ? "on time"
            : absMs <= 200.0 ? (timingOffsetMs > 0 ? "slightly late" : "slightly early")
            : (timingOffsetMs > 0 ? "late" : "early");

        return $"{pitchWord} · {timeWord}";
    }

    private static VoiceSkillResultDto Summarize(
        List<VoiceSkillNoteResultDto> notes, List<VoiceSkillTracePoint> trace)
    {
        var hit = notes.Where(n => n.Detected).ToList();
        if (hit.Count == 0)
        {
            return EmptyResult(notes, "No singing matched the 5 note slots. Try humming right after the 4 count-in clicks.", trace);
        }

        var pitchScore = (int)Math.Round(notes.Average(n => (double)n.PitchScore));
        var timingScore = (int)Math.Round(notes.Average(n => (double)n.TimingScore));
        var overall = (int)Math.Round((pitchScore * 0.60) + (timingScore * 0.40));

        var avgAbsCents = Math.Round(hit.Average(n => n.AbsPitchErrorCents!.Value), 1);
        var meanSignedCents = Math.Round(hit.Average(n => n.PitchOffsetCents!.Value), 1);
        var avgStability = Math.Round(hit.Average(n => n.StabilityCents!.Value), 1);
        var avgAbsTiming = Math.Round(hit.Average(n => Math.Abs(n.TimingOffsetMs!.Value)), 0);
        var meanSignedTiming = Math.Round(hit.Average(n => n.TimingOffsetMs!.Value), 0);
        var avgDurationErr = Math.Round(hit.Average(n => Math.Abs(n.DurationOffsetMs!.Value)), 0);

        var inTuneCount = hit.Count(n => n.AbsPitchErrorCents!.Value <= InTuneCentsThreshold);
        var onTimeCount = hit.Count(n => Math.Abs(n.TimingOffsetMs!.Value) <= OnTimeMsThreshold);

        var verdict = overall switch
        {
            >= 90 => "Spot on",
            >= 80 => "Strong ear & timing",
            >= 65 => "Solid match",
            >= 45 => "Getting there",
            _ => "Keep practicing",
        };

        var pitchTendency = Math.Abs(meanSignedCents) <= 8.0
            ? "centred"
            : meanSignedCents > 0 ? $"tending +{meanSignedCents:0.#}¢ sharp" : $"tending {meanSignedCents:0.#}¢ flat";
        var timeTendency = Math.Abs(meanSignedTiming) <= 25.0
            ? "locked to the pulse"
            : meanSignedTiming > 0 ? $"tending +{meanSignedTiming:0} ms late" : $"tending {meanSignedTiming:0} ms early";

        var summary = $"Matched {hit.Count} of {notes.Count} notes — averaging {avgAbsCents:0.#} cents off pitch ({pitchTendency}) "
            + $"and {avgAbsTiming:0} ms off the beat ({timeTendency}).";

        return new VoiceSkillResultDto(
            OverallScore: overall,
            PitchScore: pitchScore,
            TimingScore: timingScore,
            Verdict: verdict,
            Summary: summary,
            NotesHit: hit.Count,
            TotalNotes: notes.Count,
            InTuneCount: inTuneCount,
            OnTimeCount: onTimeCount,
            AverageAbsPitchErrorCents: avgAbsCents,
            MeanSignedPitchOffsetCents: meanSignedCents,
            AverageStabilityCents: avgStability,
            AverageAbsTimingErrorMs: avgAbsTiming,
            MeanSignedTimingOffsetMs: meanSignedTiming,
            AverageDurationErrorMs: avgDurationErr,
            Notes: notes,
            Trace: trace);
    }

    private static List<VoiceSkillTracePoint> BuildTrace(IReadOnlyList<PitchFrame> frames, double maxSec)
    {
        var points = new List<VoiceSkillTracePoint>();
        foreach (var frame in frames)
        {
            if (frame.TimeSec > maxSec)
            {
                break;
            }
            if (frame.MidiPitch is { } midi)
            {
                points.Add(new VoiceSkillTracePoint(Math.Round(frame.TimeSec, 3), Math.Round(midi, 2)));
            }
        }
        return points;
    }

    private static VoiceSkillResultDto EmptyResult(VoiceSkillTargetNote[] targets, string summary)
    {
        var missed = targets.Select(t => new VoiceSkillNoteResultDto(
            Index: t.Index,
            TargetMidi: t.MidiPitch,
            TargetLabel: t.Label,
            TargetStartSec: t.StartSec,
            TargetDurationSec: t.DurationSec,
            Beats: t.Beats,
            RhythmLabel: t.RhythmLabel,
            Detected: false,
            SungMidi: null,
            SungLabel: null,
            PitchOffsetCents: null,
            AbsPitchErrorCents: null,
            StabilityCents: null,
            ActualStartSec: null,
            ActualDurationSec: null,
            TimingOffsetMs: null,
            DurationOffsetMs: null,
            PitchScore: 0,
            TimingScore: 0,
            Verdict: "Missed")).ToList();
        return EmptyResult(missed, summary, []);
    }

    private static VoiceSkillResultDto EmptyResult(
        List<VoiceSkillNoteResultDto> notes, string summary, List<VoiceSkillTracePoint> trace)
        => new(
            OverallScore: 0,
            PitchScore: 0,
            TimingScore: 0,
            Verdict: "No singing detected",
            Summary: summary,
            NotesHit: 0,
            TotalNotes: notes.Count,
            InTuneCount: 0,
            OnTimeCount: 0,
            AverageAbsPitchErrorCents: null,
            MeanSignedPitchOffsetCents: null,
            AverageStabilityCents: null,
            AverageAbsTimingErrorMs: null,
            MeanSignedTimingOffsetMs: null,
            AverageDurationErrorMs: null,
            Notes: notes,
            Trace: trace);

    private static int FrameIndexAtOrAfter(IReadOnlyList<PitchFrame> frames, double sec)
    {
        for (var i = 0; i < frames.Count; i++)
        {
            if (frames[i].TimeSec >= sec)
            {
                return i;
            }
        }
        return frames.Count - 1;
    }

    private static int FrameIndexAtOrBefore(IReadOnlyList<PitchFrame> frames, double sec)
    {
        for (var i = frames.Count - 1; i >= 0; i--)
        {
            if (frames[i].TimeSec <= sec)
            {
                return i;
            }
        }
        return 0;
    }
}
