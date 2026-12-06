using System.Globalization;
using PoMode.Mobile.Services;
using PoMode.Shared.Analysis;

namespace PoMode.Mobile.Pages;

/// <summary>
/// Pitch-vs-time chart for the mobile 5-note voice skill test: draws the 5 target half/whole note
/// bars and overlays the singer's live or evaluated pitch contour colored by cents error.
/// </summary>
public sealed class VoiceSkillPlot : IDrawable
{
    private readonly Lock _gate = new();
    private IReadOnlyList<VoiceSkillTargetNote> _targets = [];
    private List<VoiceSkillTracePoint> _trace = [];
    private double _playhead = -1;

    public void Prepare(IReadOnlyList<VoiceSkillTargetNote> targets)
    {
        lock (_gate)
        {
            _targets = targets;
            _trace = [];
            _playhead = -1;
        }
    }

    public void AddLive(double sec, double midi)
    {
        lock (_gate)
        {
            if (!double.IsNaN(midi) && sec >= 0)
            {
                _trace.Add(new VoiceSkillTracePoint(sec, midi));
            }
        }
    }

    public void SetResult(IReadOnlyList<VoiceSkillTracePoint> trace)
    {
        lock (_gate)
        {
            _trace = [.. trace];
            _playhead = -1;
        }
    }

    public void SetPlayhead(double sec)
    {
        lock (_gate)
        {
            _playhead = sec;
        }
    }

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        RectF rect = dirtyRect;
        lock (_gate)
        {
            canvas.FillColor = Colors.Gray.WithAlpha(0.08f);
            canvas.FillRectangle(rect);
            if (_targets.Count == 0)
            {
                return;
            }

            double minMidi = _targets.Min(n => n.MidiPitch) - 2.5;
            double maxMidi = _targets.Max(n => n.MidiPitch) + 2.5;
            foreach (VoiceSkillTracePoint p in _trace)
            {
                if (p.MidiPitch >= minMidi - 5 && p.MidiPitch <= maxMidi + 5)
                {
                    minMidi = Math.Min(minMidi, p.MidiPitch - 1);
                    maxMidi = Math.Max(maxMidi, p.MidiPitch + 1);
                }
            }

            double totalSec = Math.Max(_targets[^1].StartSec + _targets[^1].DurationSec + 0.45, 1.0);
            const float padLeft = 34;
            const float padRight = 10;
            const float padTop = 14;
            const float padBottom = 16;
            float plotW = Math.Max(10, rect.Width - padLeft - padRight);
            float plotH = Math.Max(10, rect.Height - padTop - padBottom);

            float X(double sec) => rect.Left + padLeft + (float)(sec / totalSec * plotW);
            float Y(double midi) => rect.Top + padTop + (float)((maxMidi - midi) / Math.Max(1, maxMidi - minMidi) * plotH);

            // Pitch reference lines + labels.
            canvas.StrokeColor = Colors.Gray.WithAlpha(0.25f);
            canvas.StrokeSize = 1;
            canvas.FontColor = Colors.Gray;
            canvas.FontSize = 10;
            foreach (VoiceSkillTargetNote unique in _targets.DistinctBy(n => n.MidiPitch))
            {
                float y = Y(unique.MidiPitch);
                canvas.DrawLine(rect.Left + padLeft, y, rect.Right - padRight, y);
                canvas.DrawString(unique.Label, rect.Left + 2, y - 6, padLeft - 6, 12, HorizontalAlignment.Right, VerticalAlignment.Center);
            }

            // 5 target note blocks sized proportionally to their half/whole note durations.
            float barH = Math.Clamp(plotH / Math.Max(4f, (float)(maxMidi - minMidi)) * 0.9f, 14f, 24f);
            foreach (VoiceSkillTargetNote n in _targets)
            {
                float x = X(n.StartSec);
                float bw = Math.Max(8, X(n.StartSec + n.DurationSec) - x);
                float y = Y(n.MidiPitch) - (barH / 2);
                bool active = _playhead >= n.StartSec && _playhead <= n.StartSec + n.DurationSec;

                canvas.FillColor = Ui.Accent.WithAlpha(active ? 0.45f : 0.20f);
                canvas.StrokeColor = Ui.Accent.WithAlpha(0.65f);
                canvas.StrokeSize = active ? 2 : 1;
                canvas.FillRoundedRectangle(x, y, bw, barH, 4);
                canvas.DrawRoundedRectangle(x, y, bw, barH, 4);

                canvas.FontColor = Ui.AccentText;
                canvas.DrawString(n.Label, x, y, bw, barH, HorizontalAlignment.Center, VerticalAlignment.Center);
            }

            // Sung pitch contour colored strictly against the nearest target note in time.
            canvas.StrokeSize = 2.5f;
            for (int i = 1; i < _trace.Count; i++)
            {
                VoiceSkillTracePoint prev = _trace[i - 1];
                VoiceSkillTracePoint curr = _trace[i];
                if (curr.TimeSec - prev.TimeSec > 0.14 || Math.Abs(curr.MidiPitch - prev.MidiPitch) > 4)
                {
                    continue;
                }

                VoiceSkillTargetNote nearest = _targets.MinBy(n => Math.Abs(curr.TimeSec - (n.StartSec + (n.DurationSec / 2))))!;
                double cents = Math.Abs(curr.MidiPitch - nearest.MidiPitch) * 100;
                canvas.StrokeColor = cents <= 25 ? Ui.Good : cents <= 55 ? Ui.Warn : Ui.Bad;
                canvas.DrawLine(
                    X(prev.TimeSec), Math.Clamp(Y(prev.MidiPitch), rect.Top + padTop, rect.Top + padTop + plotH),
                    X(curr.TimeSec), Math.Clamp(Y(curr.MidiPitch), rect.Top + padTop, rect.Top + padTop + plotH));
            }

            if (_playhead >= 0 && _playhead <= totalSec)
            {
                float px = X(_playhead);
                canvas.StrokeColor = Ui.Bad;
                canvas.StrokeSize = 2;
                canvas.DrawLine(px, rect.Top + padTop - 4, px, rect.Bottom - padBottom + 4);
            }
        }
    }
}

/// <summary>Chronological Overall + Pitch score sparkline shown once 3+ voice tests are saved.</summary>
public sealed class VoiceSkillTrendPlot(IReadOnlyList<VoiceSkillAttemptDto> chronological) : IDrawable
{
    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        RectF rect = dirtyRect;
        canvas.FillColor = Colors.Gray.WithAlpha(0.08f);
        canvas.FillRectangle(rect);
        if (chronological.Count < 3)
        {
            return;
        }

        const float padX = 12;
        const float padY = 10;
        float plotW = Math.Max(10, rect.Width - (2 * padX));
        float plotH = Math.Max(10, rect.Height - (2 * padY));

        float X(int index) => rect.Left + padX + (plotW * index / (chronological.Count - 1));
        float Y(int score) => rect.Top + padY + ((100f - Math.Clamp(score, 0, 100)) / 100f * plotH);

        // Reference lines at 50 and 75.
        canvas.StrokeColor = Colors.Gray.WithAlpha(0.28f);
        canvas.StrokeSize = 1;
        canvas.DrawLine(rect.Left + padX, Y(75), rect.Right - padX, Y(75));
        canvas.DrawLine(rect.Left + padX, Y(50), rect.Right - padX, Y(50));

        // Pitch score trend (green).
        canvas.StrokeColor = Ui.Good;
        canvas.StrokeSize = 1.8f;
        for (int i = 1; i < chronological.Count; i++)
        {
            canvas.DrawLine(X(i - 1), Y(chronological[i - 1].PitchScore), X(i), Y(chronological[i].PitchScore));
        }

        // Overall score trend (accent) with data dots.
        canvas.StrokeColor = Ui.AccentText;
        canvas.StrokeSize = 2.6f;
        for (int i = 1; i < chronological.Count; i++)
        {
            canvas.DrawLine(X(i - 1), Y(chronological[i - 1].OverallScore), X(i), Y(chronological[i].OverallScore));
        }

        canvas.FillColor = Ui.AccentText;
        for (int i = 0; i < chronological.Count; i++)
        {
            canvas.FillCircle(X(i), Y(chronological[i].OverallScore), 3.2f);
        }
    }
}

public sealed partial class PracticePage
{
    private const string VoiceTimingPrefKey = "pomode_voice_timing_ms";
    private readonly VoiceSkillPlot _vskillPlot = new();
    private GraphicsView? _vskillPlotView;
    private readonly Label _vskillStatus = Ui.Muted("");
    private readonly MemoryStream _vskillPcm = new();
    private readonly PitchTracker _vskillTracker = new();

    private VoiceSkillDifficulty _vskillDifficulty = VoiceSkillDifficulty.Easy;
    private VoiceSkillRange _vskillRange = VoiceSkillRange.Medium;
    private bool _vskillClick = true;
    private int _vskillNudgeMs = Preferences.Default.Get(VoiceTimingPrefKey, 0);
    private VoiceSkillChallengeDto? _vskillChallenge;
    private VoiceSkillResultDto? _vskillResult;
    private VoiceSkillHistoryDto? _vskillHistory;
    private bool _vskillRunning;
    private bool _vskillJudging;
    private double _vskillRecordStart;
    private double _vskillRecordEnd;
    private IDispatcherTimer? _vskillTimer;

    private static readonly string[] DiffLabels = ["Easy · steps", "Medium · skips", "Hard · leaps & chromatics"];
    private static readonly string[] RangeLabels = ["Low (C3–A3)", "Medium (G3–E4)", "High (C4–A4)"];

    private async Task<View> VoiceTestAsync()
    {
        _vskillPlotView ??= new GraphicsView { Drawable = _vskillPlot, HeightRequest = 175 };

        if (_vskillChallenge is null)
        {
            await LoadVoiceSkillChallengeAsync();
        }

        if (_vskillHistory is null)
        {
            await LoadVoiceSkillHistoryAsync();
        }

        Picker diffPicker = new() { Title = "Difficulty", ItemsSource = DiffLabels, SelectedIndex = (int)_vskillDifficulty, IsEnabled = !_vskillRunning && !_vskillJudging };
        Picker rangePicker = new() { Title = "Range", ItemsSource = RangeLabels, SelectedIndex = (int)_vskillRange, IsEnabled = !_vskillRunning && !_vskillJudging };

        diffPicker.SelectedIndexChanged += async (_, _) =>
        {
            if (diffPicker.SelectedIndex >= 0 && !_vskillRunning && !_vskillJudging)
            {
                _vskillDifficulty = (VoiceSkillDifficulty)diffPicker.SelectedIndex;
                await LoadVoiceSkillChallengeAsync();
                await ShowAsync();
            }
        };

        rangePicker.SelectedIndexChanged += async (_, _) =>
        {
            if (rangePicker.SelectedIndex >= 0 && !_vskillRunning && !_vskillJudging)
            {
                _vskillRange = (VoiceSkillRange)rangePicker.SelectedIndex;
                await LoadVoiceSkillChallengeAsync();
                await ShowAsync();
            }
        };

        Slider nudgeSlider = new()
        {
            Minimum = -200,
            Maximum = 500,
            Value = Math.Clamp(_vskillNudgeMs, -200, 500),
            WidthRequest = 160,
            IsEnabled = !_vskillRunning && !_vskillJudging,
        };
        Label nudgeLabel = Ui.Muted(FormatNudge(_vskillNudgeMs), 12);
        nudgeSlider.ValueChanged += (_, e) =>
        {
            int snapped = Math.Clamp((int)Math.Round(e.NewValue / 10.0) * 10, -200, 500);
            _vskillNudgeMs = snapped;
            nudgeLabel.Text = FormatNudge(snapped);
        };
        nudgeSlider.DragCompleted += (_, _) => Preferences.Default.Set(VoiceTimingPrefKey, _vskillNudgeMs);

        VerticalStackLayout stack = Ui.Stack(10,
            Ui.H2("5-note voice skill test"),
            Ui.Text("Listen to 5 slow notes (half and whole notes), then hum them back in the exact octave right after 4 count-in clicks."),
            Ui.Field("Difficulty", diffPicker),
            Ui.Field("Range", rangePicker),
            Ui.Field("Metronome while humming", Ui.Toggle(_vskillClick, on =>
            {
                _vskillClick = on;
                return Task.CompletedTask;
            })),
            Ui.Field("Headphone timing", Ui.Row(nudgeSlider, nudgeLabel)));

        if (_vskillChallenge is { } challenge)
        {
            // The 5 target notes in a compact row.
            Grid noteRow = new()
            {
                ColumnDefinitions = [new(GridLength.Star), new(GridLength.Star), new(GridLength.Star), new(GridLength.Star), new(GridLength.Star)],
                ColumnSpacing = 6,
            };
            for (int i = 0; i < challenge.Notes.Count; i++)
            {
                VoiceSkillTargetNote note = challenge.Notes[i];
                VoiceSkillNoteResultDto? judged = _vskillResult is { } res && i < res.Notes.Count ? res.Notes[i] : null;
                Color? stripe = judged is null ? null : NoteColor(judged);
                string sub = judged is null
                    ? note.RhythmLabel
                    : (judged.Detected && judged.PitchOffsetCents is { } c
                        ? string.Create(CultureInfo.InvariantCulture, $"{(c >= 0 ? "+" : "")}{c:0}¢")
                        : "Miss");

                noteRow.Add(Ui.Card(Ui.Stack(2,
                    Ui.Muted($"#{note.Index}", 11),
                    new Label { Text = note.Label, FontSize = 16, FontAttributes = FontAttributes.Bold, HorizontalTextAlignment = TextAlignment.Center },
                    Ui.Muted(sub, 11)), stripe: stripe), i);
            }

            stack.Add(noteRow);
            stack.Add(_vskillPlotView);
            stack.Add(Ui.Muted("target notes · your hum (green ≤ 25¢, amber ≤ 55¢)"));
            stack.Add(_vskillStatus);

            if (_vskillRunning)
            {
                stack.Add(Ui.Row(
                    Ui.Danger("Finish now", FinishVoiceSkillAsync),
                    Ui.Secondary("Cancel", CancelVoiceSkillAsync)));
            }
            else if (_vskillJudging)
            {
                stack.Add(Ui.Muted("Measuring your pitch and timing…"));
            }
            else
            {
                stack.Add(Ui.Row(
                    Ui.Secondary("Hear 5 notes", PreviewVoiceSkillAsync),
                    Ui.Secondary("New 5 notes", async () =>
                    {
                        int nextSeed = ((challenge.Seed * 1103515245 + 12345) & 0x7fffffff) % 99_999 + 1;
                        await LoadVoiceSkillChallengeAsync(nextSeed);
                        await ShowAsync();
                    })));
                stack.Add(Ui.Primary(_vskillResult is null ? "Start voice test" : "Try again", StartVoiceSkillAsync));
            }
        }

        if (_vskillResult is { } result)
        {
            stack.Add(BuildVoiceSkillResultCard(result));
        }

        if (_vskillHistory is { TotalAttempts: > 0 } history)
        {
            stack.Add(BuildVoiceSkillHistoryCard(history));
        }

        return stack;
    }

    private async Task LoadVoiceSkillChallengeAsync(int? seed = null)
    {
        StopVoiceSkillPlayback();
        _vskillChallenge = await _api.GetVoiceSkillChallengeAsync(_vskillRange, _vskillDifficulty, seed);
        _vskillResult = null;
        _vskillStatus.Text = "";
        if (_vskillChallenge is not null)
        {
            _vskillPlot.Prepare(_vskillChallenge.Notes);
            _vskillPlotView?.Invalidate();
        }
    }

    private async Task LoadVoiceSkillHistoryAsync()
    {
        try
        {
            _vskillHistory = await _api.GetVoiceSkillHistoryAsync();
        }
        catch (HttpRequestException)
        {
            _vskillHistory = null;
        }
    }

    private async Task PreviewVoiceSkillAsync()
    {
        if (_vskillChallenge is null || _vskillRunning)
        {
            return;
        }

        if (_player?.IsPlaying == true)
        {
            StopVoiceSkillPlayback();
            return;
        }

        StopPlayback();
        StopVoiceSkillPlayback();

        VoiceSkillChallengeDto challenge = _vskillChallenge;
        byte[] wav = await Task.Run(() => Render.VoiceSkillPreview(challenge.Notes, challenge.TotalDurationSec));
        string path = Path.Combine(FileSystem.CacheDirectory, "vskill-preview.wav");
        await File.WriteAllBytesAsync(path, wav);

        _vskillPlot.Prepare(challenge.Notes);
        _player = _players.Create();
        _player.Load(path);
        _player.Play();
        _vskillStatus.Text = "Listen closely to the 5 notes…";

        _vskillTimer = Dispatcher.CreateTimer();
        _vskillTimer.Interval = TimeSpan.FromMilliseconds(50);
        _vskillTimer.Tick += (_, _) =>
        {
            if (_player is null || !_player.IsPlaying)
            {
                _vskillTimer?.Stop();
                _vskillPlot.SetPlayhead(-1);
                _vskillPlotView?.Invalidate();
                _vskillStatus.Text = "";
                return;
            }

            _vskillPlot.SetPlayhead(_player.PositionSec);
            _vskillPlotView?.Invalidate();
        };
        _vskillTimer.Start();
    }

    private async Task StartVoiceSkillAsync()
    {
        if (_vskillChallenge is null || _vskillRunning || _vskillJudging)
        {
            return;
        }

        if (await Permissions.RequestAsync<Permissions.Microphone>() != PermissionStatus.Granted)
        {
            await Ui.Toast("PoMode needs the microphone to hear you hum.");
            return;
        }

        StopPlayback();
        StopVoiceSkillPlayback();

        VoiceSkillChallengeDto challenge = _vskillChallenge;
        _vskillResult = null;
        _vskillStatus.Text = "Getting the 5 notes ready…";
        (byte[] wav, double recStart, double recEnd) = await Task.Run(() =>
            Render.VoiceSkillSession(challenge.Notes, challenge.TotalDurationSec, challenge.BeatDurationSec, _vskillClick));
        string path = Path.Combine(FileSystem.CacheDirectory, "vskill-session.wav");
        await File.WriteAllBytesAsync(path, wav);

        _vskillRecordStart = recStart;
        _vskillRecordEnd = recEnd;
        _vskillPcm.SetLength(0);
        _vskillTracker.Reset();
        _vskillPlot.Prepare(challenge.Notes);

        _player = _players.Create();
        _player.Load(path);

        if (!await _mic.StartAsync(OnVoiceSkillMic, voiceProcessing: true))
        {
            await Ui.Toast("The microphone could not be opened.");
            return;
        }

        _vskillRunning = true;
        _player.Play();
        Haptics.Tap();
        _vskillStatus.Text = "Listen closely to the 5 notes…";

        double countInStart = 0.15 + challenge.TotalDurationSec;
        _vskillTimer = Dispatcher.CreateTimer();
        _vskillTimer.Interval = TimeSpan.FromMilliseconds(50);
        _vskillTimer.Tick += (_, _) =>
        {
            double pos = _player?.PositionSec ?? 0;
            if (pos < countInStart)
            {
                _vskillStatus.Text = "Listen closely to the 5 notes…";
                _vskillPlot.SetPlayhead(Math.Max(0, pos - 0.15));
            }
            else if (pos < _vskillRecordStart)
            {
                int beat = Math.Clamp((int)((pos - countInStart) / challenge.BeatDurationSec) + 1, 1, 4);
                _vskillStatus.Text = $"Get ready to hum… beat {beat} of 4";
                _vskillPlot.SetPlayhead(-1);
            }
            else
            {
                double elapsed = pos - _vskillRecordStart;
                _vskillStatus.Text = string.Create(CultureInfo.InvariantCulture, $"● Hum the 5 notes now · {elapsed:0.0}s");
                _vskillPlot.SetPlayhead(elapsed);
            }

            _vskillPlotView?.Invalidate();

            if (pos >= _vskillRecordEnd || _player?.IsPlaying == false)
            {
                _ = FinishVoiceSkillAsync();
            }
        };
        _vskillTimer.Start();
        await ShowAsync();
    }

    private void OnVoiceSkillMic(byte[] frame)
    {
        lock (_vskillPcm)
        {
            _vskillPcm.Write(frame);
        }

        foreach (PitchPoint p in _vskillTracker.Push(frame))
        {
            double elapsed = p.Sec - _vskillRecordStart;
            if (elapsed >= 0)
            {
                _vskillPlot.AddLive(elapsed, p.Midi);
            }
        }
    }

    private async Task FinishVoiceSkillAsync()
    {
        if (!_vskillRunning || _vskillChallenge is null)
        {
            return;
        }

        _vskillRunning = false;
        _vskillTimer?.Stop();
        _player?.Pause();
        _mic.Stop();
        Haptics.Tap();

        byte[] pcm;
        lock (_vskillPcm)
        {
            pcm = _vskillPcm.ToArray();
        }

        double trimSec = Math.Max(0.0, _vskillRecordStart + (_vskillNudgeMs / 1000.0));
        int leadBytes = Math.Min(pcm.Length, (int)(trimSec * Wav.Rate) * 2);
        byte[] trimmed = pcm[leadBytes..];
        if (trimmed.Length < Wav.Rate * 2 / 2)
        {
            _vskillStatus.Text = "Nothing was captured. Try humming right after the 4 count-in clicks.";
            await ShowAsync();
            return;
        }

        _vskillJudging = true;
        _vskillStatus.Text = "Measuring your pitch and timing…";
        await ShowAsync();

        try
        {
            byte[] wav = Wav.Build(trimmed);
            (VoiceSkillResultDto? result, string? error) = await _api.EvaluateVoiceSkillAsync(
                wav, _vskillChallenge.Notes, _vskillDifficulty, _vskillRange);

            if (result is not null)
            {
                _vskillResult = result;
                _vskillPlot.SetResult(result.Trace);
                _vskillPlotView?.Invalidate();
                _vskillStatus.Text = "";
                await LoadVoiceSkillHistoryAsync();
            }
            else
            {
                _vskillStatus.Text = error ?? "Could not evaluate your recording.";
            }
        }
        catch (HttpRequestException ex)
        {
            _vskillStatus.Text = $"Could not reach the server: {ex.Message}";
        }
        finally
        {
            _vskillJudging = false;
            await ShowAsync();
        }
    }

    private async Task CancelVoiceSkillAsync()
    {
        StopVoiceSkillPlayback();
        _vskillStatus.Text = "";
        await ShowAsync();
    }

    private void StopVoiceSkillPlayback()
    {
        if (_vskillRunning)
        {
            _vskillRunning = false;
            _mic.Stop();
        }

        _vskillTimer?.Stop();
        _vskillTimer = null;
        _player?.Pause();
        _player?.Dispose();
        _player = null;
    }

    private static View BuildVoiceSkillResultCard(VoiceSkillResultDto result)
    {
        Color tone = ScoreColor(result.OverallScore);
        string avgCents = result.AverageAbsPitchErrorCents is { } c
            ? string.Create(CultureInfo.InvariantCulture, $"{c:0.#}¢")
            : "—";
        string avgMs = result.AverageAbsTimingErrorMs is { } ms
            ? string.Create(CultureInfo.InvariantCulture, $"{ms:0} ms")
            : "—";
        string avgDur = result.AverageDurationErrorMs is { } dur
            ? string.Create(CultureInfo.InvariantCulture, $"{dur:0} ms")
            : "—";
        string pitchBias = BiasText(result.MeanSignedPitchOffsetCents, "¢", "sharp", "flat", 8);
        string timeBias = BiasText(result.MeanSignedTimingOffsetMs, " ms", "late", "early", 25);

        VerticalStackLayout body = Ui.Stack(8,
            Ui.Colored($"{result.Verdict} · Overall {result.OverallScore}/100 (Pitch {result.PitchScore} · Timing {result.TimingScore})", tone, 15),
            Ui.Text(result.Summary),
            Ui.Muted($"Avg pitch error: {avgCents} ({pitchBias}) · Avg timing error: {avgMs} ({timeBias})"),
            Ui.Muted($"Hold length error: {avgDur} · Matched {result.NotesHit}/{result.TotalNotes} ({result.InTuneCount} in tune · {result.OnTimeCount} on time)"));

        foreach (VoiceSkillNoteResultDto n in result.Notes)
        {
            string line = n.Detected
                ? string.Create(CultureInfo.InvariantCulture,
                    $"#{n.Index} {n.TargetLabel} ({n.RhythmLabel}) → {n.SungLabel} · {(n.PitchOffsetCents >= 0 ? "+" : "")}{n.PitchOffsetCents:0.#}¢ · {(n.TimingOffsetMs >= 0 ? "+" : "")}{n.TimingOffsetMs:0} ms · {n.Verdict}")
                : $"#{n.Index} {n.TargetLabel} ({n.RhythmLabel}) → Missed";
            body.Add(Ui.Colored(line, NoteColor(n), 13));
        }

        return Ui.Card(body, stripe: tone);
    }

    private static View BuildVoiceSkillHistoryCard(VoiceSkillHistoryDto history)
    {
        string bestCents = history.BestAvgCents is { } bc
            ? string.Create(CultureInfo.InvariantCulture, $" · Best avg {bc:0.#}¢")
            : "";
        string summary = string.Create(CultureInfo.InvariantCulture,
            $"{history.TotalAttempts} attempts · Best {history.BestScore}/100 · Avg {history.AverageScore:0.#}/100{bestCents}");

        VerticalStackLayout list = Ui.Stack(6,
            Ui.H2("Your voice test history"),
            Ui.Muted(summary));

        if (history.Recent.Count >= 3)
        {
            VoiceSkillAttemptDto[] chronological = [.. history.Recent.Reverse()];
            int delta = chronological[^1].OverallScore - chronological[0].OverallScore;
            string deltaText = delta > 0
                ? string.Create(CultureInfo.InvariantCulture, $"+{delta} pts over last {chronological.Length} tests")
                : delta < 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{delta} pts over last {chronological.Length} tests")
                    : string.Create(CultureInfo.InvariantCulture, $"Steady across last {chronological.Length} tests");
            list.Add(Ui.Muted($"Trend (Overall · Pitch) — {deltaText}", 12));
            list.Add(new GraphicsView { Drawable = new VoiceSkillTrendPlot(chronological), HeightRequest = 92 });
        }

        foreach (VoiceSkillAttemptDto item in history.Recent.Take(8))
        {
            string cents = item.AverageAbsPitchErrorCents is { } c
                ? string.Create(CultureInfo.InvariantCulture, $" · {c:0.#}¢")
                : "";
            string row = string.Create(CultureInfo.InvariantCulture,
                $"{item.TakenAt.ToLocalTime():MMM d, HH:mm} · {item.Difficulty} · {item.OverallScore}/100 (P {item.PitchScore} · T {item.TimingScore}){cents}");
            list.Add(Ui.Colored(row, ScoreColor(item.OverallScore), 13));
        }

        return Ui.Card(list);
    }

    private static Color ScoreColor(int score) => score >= 75 ? Ui.Good : score >= 45 ? Ui.Warn : Ui.Bad;

    private static Color NoteColor(VoiceSkillNoteResultDto note)
        => !note.Detected ? Ui.Bad : ScoreColor((int)Math.Round((note.PitchScore + note.TimingScore) / 2.0));

    private static string FormatNudge(int ms) => ms switch
    {
        0 => "As recorded",
        > 0 => string.Create(CultureInfo.InvariantCulture, $"{ms} ms earlier"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{-ms} ms later"),
    };

    private static string BiasText(double? value, string unit, string pos, string neg, double neutral) => value switch
    {
        null => "—",
        double v when Math.Abs(v) <= neutral => "centred",
        double v when v > 0 => string.Create(CultureInfo.InvariantCulture, $"+{v:0.#}{unit} {pos}"),
        double v => string.Create(CultureInfo.InvariantCulture, $"{v:0.#}{unit} {neg}"),
    };
}
