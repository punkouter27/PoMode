using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using PoMode.Client.Services;
using PoMode.Shared.Analysis;

namespace PoMode.Client.Features.Practice;

public partial class VoiceSkillTest
{
    [Parameter] public bool Disabled { get; set; }

    /// <summary>Raised before this tab plays or records audio, so the parent Practice page can stop
    /// its own chords or guitar jam.</summary>
    [Parameter] public EventCallback Started { get; set; }

    private enum TestPhase { Idle, Previewing, Playing, CountingIn, Recording, Judging, Reviewing }

    private sealed record RangeOption(VoiceSkillRange Value, string Label);
    private sealed record DifficultyOption(VoiceSkillDifficulty Value, string Label);

    private static readonly DifficultyOption[] DifficultyOptions =
    [
        new(VoiceSkillDifficulty.Easy, "Easy · steps"),
        new(VoiceSkillDifficulty.Medium, "Medium · skips"),
        new(VoiceSkillDifficulty.Hard, "Hard · leaps & chromatics"),
    ];

    private static readonly RangeOption[] RangeOptions =
    [
        new(VoiceSkillRange.Low, "Low (C3–A3)"),
        new(VoiceSkillRange.Medium, "Medium (G3–E4)"),
        new(VoiceSkillRange.High, "High (C4–A4)"),
    ];

    private IJSObjectReference? _js;
    private DotNetObjectReference<VoiceSkillTest>? _selfRef;
    private ElementReference _canvas;

    private VoiceSkillDifficulty _difficulty = VoiceSkillDifficulty.Easy;
    private VoiceSkillRange _range = VoiceSkillRange.Medium;
    private VoiceSkillChallengeDto? _challenge;
    private VoiceSkillResultDto? _result;
    private VoiceSkillHistoryDto? _history;
    private byte[]? _lastWav;

    /// <summary>On by default: keeps a steady beat click while you hum (pitched above YIN's
    /// vocal ceiling so it never interferes with pitch detection) to make timing easier.</summary>
    private bool _withClick = true;
    private int _nudgeMs;

    private TestPhase _phase = TestPhase.Idle;
    private int _activeNote = -1;
    private int _countBeat;
    private string? _error;
    private bool _needsDraw;

    private bool Busy => _phase is not TestPhase.Idle;

    protected override async Task OnInitializedAsync()
    {
        Session.Changed += OnSessionChanged;
        _nudgeMs = await VoiceTiming.LoadAsync(Prefs);
        await LoadChallengeAsync();
        await LoadHistoryAsync();
    }

    private void OnSessionChanged() => _ = InvokeAsync(async () =>
    {
        await LoadHistoryAsync();
        StateHasChanged();
    });

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_needsDraw && _challenge is not null)
        {
            _needsDraw = false;
            await DrawCanvasAsync();
        }
    }

    /// <summary>Called by the parent Practice page when switching away from this tab or starting
    /// another audio loop.</summary>
    public async Task StopAsync()
    {
        await CancelAsync();
    }

    /// <summary>Redraws the pitch chart when this tab becomes visible (RadzenTabs keeps hidden tabs at 0 px width).</summary>
    public Task RefreshCanvasAsync() => DrawCanvasAsync();

    private async Task LoadChallengeAsync(int? seed = null)
    {
        _error = null;
        try
        {
            _challenge = await Analysis.GetVoiceSkillChallengeAsync(_range, _difficulty, seed);
            _result = null;
            _lastWav = null;
            _activeNote = -1;
            _needsDraw = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            _error = "Could not load a 5-note phrase from the server. Reload in a moment.";
        }
    }

    private async Task LoadHistoryAsync()
    {
        try
        {
            _history = await Analysis.GetVoiceSkillHistoryAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            // Auxiliary to running a test; leave history hidden when unreachable.
            _history = null;
        }
    }

    private async Task OnDifficultyChangedAsync(VoiceSkillDifficulty difficulty)
    {
        if (Busy)
        {
            return;
        }
        _difficulty = difficulty;
        await CancelAsync();
        await LoadChallengeAsync();
    }

    private async Task OnRangeChangedAsync(VoiceSkillRange range)
    {
        if (Busy)
        {
            return;
        }
        _range = range;
        await CancelAsync();
        await LoadChallengeAsync();
    }

    private async Task NewChallengeAsync()
    {
        if (Busy)
        {
            return;
        }
        await CancelAsync();
        var nextSeed = _challenge is { } current ? ((current.Seed * 1103515245 + 12345) & 0x7fffffff) % 99_999 + 1 : (int?)null;
        await LoadChallengeAsync(nextSeed);
    }

    private Task ToggleClickAsync()
    {
        _withClick = !_withClick;
        return Task.CompletedTask;
    }

    private Task SetNudgeAsync(int ms)
    {
        _nudgeMs = ms;
        return Task.CompletedTask;
    }

    private async Task TogglePreviewAsync()
    {
        if (_phase == TestPhase.Previewing)
        {
            await CancelAsync();
            return;
        }
        if (_challenge is null || Busy)
        {
            return;
        }
        await Started.InvokeAsync();
        await EnsureJsAsync();
        if (_js is null)
        {
            return;
        }
        _error = null;
        _phase = TestPhase.Previewing;
        _activeNote = 0;
        await _js.InvokeVoidAsync("playPreview", _challenge.Notes, _challenge.TotalDurationSec, _canvas, _selfRef);
    }

    private async Task StartTestAsync()
    {
        if (_challenge is null || Busy)
        {
            return;
        }
        await Started.InvokeAsync();
        await EnsureJsAsync();
        if (_js is null)
        {
            return;
        }

        _error = null;
        _result = null;
        _lastWav = null;
        _activeNote = 0;
        _countBeat = 0;
        _phase = TestPhase.Playing;
        StateHasChanged();

        byte[]? wav;
        try
        {
            wav = await _js.InvokeAsync<byte[]?>(
                "runTest",
                _challenge.Notes,
                _challenge.TotalDurationSec,
                _challenge.BeatDurationSec,
                _nudgeMs / 1000.0,
                _withClick,
                _canvas,
                _selfRef);
        }
        catch (JSDisconnectedException)
        {
            return;
        }
        catch (Exception ex)
        {
            _phase = TestPhase.Idle;
            _activeNote = -1;
            _error = ex.Message;
            return;
        }

        if (_phase is TestPhase.Idle)
        {
            return;
        }

        if (wav is null)
        {
            _phase = TestPhase.Idle;
            _activeNote = -1;
            _error = "The microphone could not be opened. Check the browser's microphone permission for this site.";
            return;
        }

        if (wav.Length == 0)
        {
            _phase = TestPhase.Idle;
            _activeNote = -1;
            _error = "Nothing was captured. Try again and hum right after the 4 count-in clicks.";
            return;
        }

        _lastWav = wav;
        _phase = TestPhase.Judging;
        _activeNote = -1;
        StateHasChanged();

        try
        {
            var (result, error) = await Analysis.EvaluateVoiceSkillAsync(wav, _challenge.Notes, _difficulty, _range);
            if (result is not null)
            {
                _result = result;
                _error = null;
                _needsDraw = true;
                await LoadHistoryAsync();
            }
            else
            {
                _error = error ?? "Could not evaluate the recording.";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            _error = "The server could not evaluate the take right now. Try again in a moment.";
        }
        finally
        {
            _phase = TestPhase.Idle;
        }
    }

    private async Task FinishEarlyAsync()
    {
        if (_phase == TestPhase.Recording && _js is not null)
        {
            await _js.InvokeVoidAsync("stopEarly");
        }
    }

    private async Task ToggleReviewAsync()
    {
        if (_phase == TestPhase.Reviewing)
        {
            await CancelAsync();
            return;
        }
        if (_challenge is null || _lastWav is null || Busy)
        {
            return;
        }
        await Started.InvokeAsync();
        await EnsureJsAsync();
        if (_js is null)
        {
            return;
        }
        _phase = TestPhase.Reviewing;
        await _js.InvokeVoidAsync(
            "playReview",
            _challenge.Notes,
            _lastWav,
            _challenge.TotalDurationSec,
            _result?.Trace ?? [],
            _canvas,
            _selfRef);
    }

    private async Task CancelAsync()
    {
        _phase = TestPhase.Idle;
        _activeNote = -1;
        _countBeat = 0;
        try
        {
            if (_js is not null)
            {
                await _js.InvokeVoidAsync("cancel");
            }
        }
        catch (JSDisconnectedException)
        {
        }
        _needsDraw = true;
    }

    private async Task EnsureJsAsync()
    {
        _selfRef ??= DotNetObjectReference.Create(this);
        _js ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/player/voice-skill.js");
    }

    private async Task DrawCanvasAsync()
    {
        if (_challenge is null)
        {
            return;
        }
        try
        {
            await EnsureJsAsync();
            if (_js is not null)
            {
                await _js.InvokeVoidAsync(
                    "drawChart",
                    _canvas,
                    _challenge.Notes,
                    _result?.Trace ?? [],
                    -1);
            }
        }
        catch (JSDisconnectedException)
        {
        }
    }

    // ---- JS callbacks ----------------------------------------------------------------------------

    [JSInvokable]
    public void OnActiveNoteChanged(int index)
    {
        _activeNote = index;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnPreviewEnded()
    {
        if (_phase == TestPhase.Previewing)
        {
            _phase = TestPhase.Idle;
            _activeNote = -1;
            StateHasChanged();
        }
    }

    [JSInvokable]
    public void OnReviewEnded()
    {
        if (_phase == TestPhase.Reviewing)
        {
            _phase = TestPhase.Idle;
            StateHasChanged();
        }
    }

    [JSInvokable]
    public void OnTestProgress(string phase, int detail)
    {
        if (_phase is TestPhase.Idle or TestPhase.Judging)
        {
            return;
        }
        switch (phase)
        {
            case "Playing":
                _phase = TestPhase.Playing;
                _activeNote = detail;
                break;
            case "CountingIn":
                _phase = TestPhase.CountingIn;
                _activeNote = -1;
                _countBeat = detail;
                break;
            case "Recording":
                _phase = TestPhase.Recording;
                _activeNote = detail;
                break;
        }
        StateHasChanged();
    }

    // ---- Formatting helpers ----------------------------------------------------------------------

    private string PhaseCssClass => _phase switch
    {
        TestPhase.Recording => "recording",
        TestPhase.CountingIn => "counting",
        TestPhase.Judging => "judging",
        _ => "listening",
    };

    private string StatusMessage => _phase switch
    {
        TestPhase.Previewing or TestPhase.Playing => _activeNote >= 0 && _challenge is not null && _activeNote < _challenge.Notes.Count
            ? $"Listen closely — note {_activeNote + 1} of {_challenge.Notes.Count} ({_challenge.Notes[_activeNote].Label}, {_challenge.Notes[_activeNote].RhythmLabel.ToLowerInvariant()})"
            : "Listen closely to the 5 notes…",
        TestPhase.CountingIn => $"Get ready to hum… beat {_countBeat} of 4",
        TestPhase.Recording => _activeNote >= 0 && _challenge is not null && _activeNote < _challenge.Notes.Count
            ? $"Hum now — note {_activeNote + 1} of {_challenge.Notes.Count} ({_challenge.Notes[_activeNote].Label}, {_challenge.Notes[_activeNote].RhythmLabel.ToLowerInvariant()})"
            : "Hum the 5 notes now…",
        TestPhase.Judging => "Measuring your pitch and timing…",
        TestPhase.Reviewing => "Playing back your hum against the 5 notes…",
        _ => "",
    };

    private static string BannerTone(VoiceSkillResultDto result) => result.OverallScore switch
    {
        >= 75 => "ok",
        >= 45 => "warn",
        _ => "bad",
    };

    private static string ScorePillClass(int score) => score switch
    {
        >= 75 => "po-badge--ok",
        >= 45 => "po-badge--warn",
        _ => "po-badge--bad",
    };

    private static string NoteBadgeClass(VoiceSkillNoteResultDto note)
    {
        if (!note.Detected)
        {
            return "missed";
        }
        var avg = (note.PitchScore + note.TimingScore) / 2.0;
        return avg >= 75 ? "hit-ok" : avg >= 45 ? "hit-warn" : "hit-bad";
    }

    private static string NotePillClass(VoiceSkillNoteResultDto note)
    {
        if (!note.Detected)
        {
            return "po-badge--bad";
        }
        var avg = (note.PitchScore + note.TimingScore) / 2.0;
        return avg >= 75 ? "po-badge--ok" : avg >= 45 ? "po-badge--warn" : "po-badge--bad";
    }

    private static string ShortReading(VoiceSkillNoteResultDto note)
    {
        if (!note.Detected || note.PitchOffsetCents is null)
        {
            return "Missed";
        }
        var c = note.PitchOffsetCents.Value;
        return $"{(c >= 0 ? "+" : "")}{c:0}¢";
    }

    private static string FormatCents(double? cents) => cents is { } v ? $"{v:0.#} cents" : "—";

    private static string FormatMs(double? ms) => ms is { } v ? $"{v:0} ms" : "—";

    private static string FormatSignedCents(double? cents) => cents is { } v
        ? (Math.Abs(v) < 0.5 ? "0¢" : $"{(v > 0 ? "+" : "")}{v:0.#}¢")
        : "—";

    private static string FormatSignedMs(double? ms) => ms is { } v
        ? (Math.Abs(v) < 1 ? "0 ms" : $"{(v > 0 ? "+" : "")}{v:0} ms")
        : "—";

    private static string FormatHold(double? actualSec, double? diffMs)
    {
        if (actualSec is not { } sec || diffMs is not { } diff)
        {
            return "—";
        }
        var sign = diff > 0 ? "+" : "";
        return $"{sec:0.00}s ({sign}{diff:0} ms)";
    }

    private static string PitchTendency(double? meanSignedCents) => meanSignedCents switch
    {
        null => "no pitched notes",
        double v when Math.Abs(v) <= 8.0 => "centred on pitch",
        double v when v > 0 => $"avg +{v:0.#}¢ sharp",
        double v => $"avg {v:0.#}¢ flat",
    };

    private static string TimingTendency(double? meanSignedMs) => meanSignedMs switch
    {
        null => "no timed notes",
        double v when Math.Abs(v) <= 25.0 => "right on the beat",
        double v when v > 0 => $"avg +{v:0} ms late",
        double v => $"avg {v:0} ms early",
    };

    private sealed record TrendDot(string X, string Y, string Tooltip);
    private sealed record TrendChart(string OverallPoints, string PitchPoints, TrendDot[] Dots, string DeltaLabel, string AriaLabel);

    /// <summary>Builds a chronological sparkline once a singer has at least 3 saved attempts.</summary>
    private static TrendChart? TrendGeometry(VoiceSkillHistoryDto history)
    {
        if (history.Recent.Count < 3)
        {
            return null;
        }
        var ordered = history.Recent.Reverse().ToArray();
        const double padX = 12.0;
        const double width = 360.0 - (2 * padX);
        const double topY = 10.0;
        const double height = 76.0;

        static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        double XOf(int i) => padX + (ordered.Length == 1 ? width / 2.0 : width * i / (ordered.Length - 1));
        static double YOf(int score) => topY + ((100.0 - Math.Clamp(score, 0, 100)) / 100.0 * height);

        var overallPts = new string[ordered.Length];
        var pitchPts = new string[ordered.Length];
        var dots = new TrendDot[ordered.Length];

        for (var i = 0; i < ordered.Length; i++)
        {
            var item = ordered[i];
            var x = F(XOf(i));
            var yOverall = F(YOf(item.OverallScore));
            var yPitch = F(YOf(item.PitchScore));
            overallPts[i] = $"{x},{yOverall}";
            pitchPts[i] = $"{x},{yPitch}";
            dots[i] = new TrendDot(x, yOverall, $"{item.TakenAt.ToLocalTime():MMM d, HH:mm}: Overall {item.OverallScore}/100 (Pitch {item.PitchScore}, Timing {item.TimingScore})");
        }

        var delta = ordered[^1].OverallScore - ordered[0].OverallScore;
        var deltaLabel = delta switch
        {
            > 0 => $"+{delta} pts over last {ordered.Length} tests",
            < 0 => $"{delta} pts over last {ordered.Length} tests",
            _ => $"Steady across last {ordered.Length} tests",
        };
        var aria = $"Score trend across your last {ordered.Length} attempts: started at {ordered[0].OverallScore} and latest is {ordered[^1].OverallScore} out of 100.";
        return new TrendChart(string.Join(' ', overallPts), string.Join(' ', pitchPts), dots, deltaLabel, aria);
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        Session.Changed -= OnSessionChanged;
        try
        {
            if (_js is not null)
            {
                await _js.InvokeVoidAsync("dispose");
                await _js.DisposeAsync();
            }
        }
        catch (JSDisconnectedException)
        {
        }
        _selfRef?.Dispose();
    }
}
