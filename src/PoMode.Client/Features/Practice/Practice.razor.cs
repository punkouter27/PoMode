using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Radzen;
using PoMode.Client.Features.Shared;
using PoMode.Client.Features.Practice;
using PoMode.Client.Services;
using PoMode.Shared.Analysis;

namespace PoMode.Client.Features.Practice;

public partial class Practice
{
    /// <summary>A song page's "Sing over it": the mode to open on (<see cref="ModeLink"/>).</summary>
    [SupplyParameterFromQuery] public int? Tonic { get; set; }

    [SupplyParameterFromQuery] public string? Mode { get; set; }

    /// <summary>A song page's loop (<see cref="SongLoops"/>): sing over the song's own chords.</summary>
    [SupplyParameterFromQuery] public string? Loop { get; set; }

    /// <summary>The tab's address: none for Sing, "voice-test", "takes" or "jam" (<see cref="TabPaths"/>).</summary>
    [Parameter] public string? Tab { get; set; }

    /// <summary>Where a take is in its cycle — one answer to "what is happening" rather than four
    /// booleans that can disagree. Mirrors the Mode Lab's hum states, whose flow this reuses.</summary>
    private enum TakeState { Idle, CountingIn, Recording, Captured }

    /// <summary>Beats of count-in before the loop starts, so the singer has the pulse before bar one.
    /// The recorder trims them back off the front of the take.</summary>
    private const int CountInBeats = 4;

    /// <summary>Ceiling on one take. The loop runs until Stop and the browser holds raw PCM the whole
    /// time, so this bounds memory rather than musical patience.</summary>
    private const double MaxTakeSeconds = 300.0;

    /// <summary>The voice test is the second tab; the jam is the fourth.</summary>
    private const int VoiceTestTab = 1;
    private const int JamTab = 3;

    private IJSObjectReference? _hum;
    private VoiceSkillTest? _voiceTest;
    private ChordJam? _jam;
    private int _tab;

    /// <summary>The count is on the tab, so how many takes there are is known without opening it.</summary>
    private string TakesTabLabel => _history is { Takes.Count: > 0 } history ? $"Your takes ({history.Takes.Count})" : "Your takes";

    /// <summary>Each tab's address under /practice, in tab order.</summary>
    private static readonly string[] TabPaths = ["practice", "practice/voice-test", "practice/takes", "practice/jam"];

    /// <summary>The tab the address names.</summary>
    private int TabFromAddress => Tab?.ToLowerInvariant() switch
    {
        "voice-test" => VoiceTestTab,
        "takes" => 2,
        "jam" => JamTab,
        _ => 0,
    };

    /// <summary>A link or the back button chose the tab: the same switch a click makes.</summary>
    protected override Task OnParametersSetAsync() => SwitchTabAsync(TabFromAddress);

    /// <summary>A click on a tab: it becomes the address, so it can be linked, bookmarked and gone back from.</summary>
    private async Task OnTabChangedAsync(int index)
    {
        await SwitchTabAsync(index);
        Navigation.NavigateTo(TabPaths[index]);
    }

    /// <summary>A jam or voice test left running on a hidden tab would keep playing under whatever is shown.</summary>
    private async Task SwitchTabAsync(int index)
    {
        if (_tab == VoiceTestTab && index != VoiceTestTab && _voiceTest is not null)
        {
            await _voiceTest.StopAsync();
        }
        if (_tab == JamTab && index != JamTab && _jam is not null)
        {
            await _jam.StopAsync();
        }
        _tab = index;
        if (index == VoiceTestTab && _voiceTest is not null)
        {
            await _voiceTest.RefreshCanvasAsync();
        }
    }
    private IJSObjectReference? _player;
    private IJSObjectReference? _plot;
    private DotNetObjectReference<Practice>? _selfRef;
    private ElementReference _plotCanvas;
    private bool _plotOn;
    private bool _plotChecked;

    private List<ChordProgressionDefinition> _progressions = [];

    /// <summary>The tempo a page starts on, and the one a remembered tempo that is not a number
    /// falls back to. Named so restoring and the initial value cannot drift apart.</summary>
    private const double DefaultBpm = 92;
    private GeneratedMelodyDto? _melody;

    private ScaleMode _mode = ScaleMode.Dorian;
    private int _tonic = 2;                 // the parent key: Dorian in D, so E Dorian chords
    private string _progressionId = "";
    private double _bpm = DefaultBpm;
    private bool _click = true;

    private TakeState _state = TakeState.Idle;
    private byte[]? _take;
    private ModalMelodyRequest? _backing;
    private double _takeSec;
    private double _elapsedSec;
    private bool _previewing;

    /// <summary>Nothing has been played or sung on this visit yet, so the plot is still empty and
    /// carries a line saying what it will show.</summary>
    private bool _plotUntouched = true;
    private bool _reviewing;
    private bool _sending;
    private string? _error;
    private string? _loadError;

    private TakeHistoryDto? _history;
    private VocalRangeDto? _voice;

    /// <summary>Which backing <see cref="_history"/> describes. Key and tempo are not part of it —
    /// the server matches takes across both — so moving either leaves the history where it is.</summary>
    private string? _historyFor;

    /// <summary>The fit only while it is for the mode on screen; a mode change refetches it, and until
    /// then the previous mode's key would be the wrong answer.</summary>
    private VoiceFitDto? FitForMode => _voice?.Fit is { } fit && fit.Mode == _mode ? fit : null;

    /// <summary>Settings are locked while the microphone is open: changing the chords underneath a
    /// take in progress would leave the singer's melody filed against chords they never heard.</summary>
    private bool Busy => _state is not TakeState.Idle || _sending;

    /// <summary>One pass of the progression. Taken from the last chord's end rather than from a bar
    /// count, so a progression of any length loops at the point the server actually ended it.</summary>
    private double LoopSeconds
        => _melody is { Chords.Count: > 0 } melody ? melody.Chords[^1].EndSec : 0;

    /// <summary>The server down or restarting is the page's own message, not the app's error panel:
    /// reloading in a moment is all it takes.</summary>
    private const string Unreachable = "The server could not be reached. Reload the page in a moment.";

    private static bool IsUnreachable(Exception ex)
        => ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException;

    protected override async Task OnInitializedAsync()
    {
        // Before the first await: the page first renders while this loads, and the tabs take their
        // starting tab from that render, before OnParametersSetAsync has run.
        _tab = TabFromAddress;
        _nudgeMs = await VoiceTiming.LoadAsync(Prefs);
        try
        {
            _progressions = await Analysis.GetModalProgressionsAsync() ?? [];
        }
        catch (Exception ex) when (IsUnreachable(ex))
        {
            _loadError = Unreachable;
            return;
        }
        if (_progressions.Count == 0)
        {
            _loadError = "No chord progressions are available.";
            return;
        }
        // Start on the mode's own signature cadence — a mode is a tonal centre, and rooting the first
        // thing the singer hears on the parent key would put the wrong note under it.
        _progressionId = SignatureIdFor(_mode) ?? _progressions[0].Id;
        await RestoreSettingsAsync();
        // A song page's "Sing over it" outranks the backing left last time: it is what was asked for.
        if (ModeLink.TryRead(Tonic, Mode, out var parent, out var linked))
        {
            (_tonic, _mode) = (parent, linked);
            _progressionId = SignatureIdFor(linked) ?? _progressionId;
        }
        if (SongLoops.Definition(Loop) is { } songLoop)
        {
            _progressions.Insert(0, songLoop);
            (_progressionId, _bpm) = (songLoop.Id, Math.Clamp(songLoop.DefaultBpm, BackingControls.MinBpm, BackingControls.MaxBpm));
        }
        await ReloadAsync();
        await LoadVoiceAsync();
    }

    /// <summary>The backing as it was left: a singer who found their key should come back to it.
    /// Anything unreadable or out of range is ignored and the defaults stand. NaN and infinity pass
    /// <c>Math.Clamp</c> straight through, so they are caught here — a backing of NaN BPM renders as
    /// "NaN BPM" and plays nothing.</summary>
    private async Task RestoreSettingsAsync()
    {
        if (await Prefs.GetAsync(BrowserPrefs.PracticeBackingKey, PrefsJsonContext.Default.PracticeBacking) is
            { TonicPitchClass: >= 0 and < 12 } saved
            && Enum.IsDefined(saved.Mode)
            && _progressions.Any(p => p.Id == saved.ProgressionId))
        {
            (_tonic, _mode, _progressionId, _click) = (saved.TonicPitchClass, saved.Mode, saved.ProgressionId, saved.Click);
            _bpm = double.IsFinite(saved.Bpm)
                ? Math.Clamp(saved.Bpm, BackingControls.MinBpm, BackingControls.MaxBpm)
                : DefaultBpm;
        }
    }

    private Task SaveSettingsAsync()
        => Prefs.SetAsync(BrowserPrefs.PracticeBackingKey, new PracticeBacking(_tonic, _mode, _progressionId, _bpm, _click),
            PrefsJsonContext.Default.PracticeBacking);

    /// <summary>
    /// The progression that states this mode, if the catalog has one.
    /// </summary>
    /// <remarks>
    /// <see cref="ProgressionCatalog.SignatureFor"/> is the shared lookup the Mode Lab's "Match to
    /// mode" toggle uses, so the two pages cannot disagree about which cadence states a mode — and
    /// choosing one here by name would be the client making that call itself.
    /// </remarks>
    private string? SignatureIdFor(ScaleMode mode) => _progressions.SignatureFor(mode)?.Id;

    /// <summary>The key shown is the mode's own root, so a new mode keeps it: E Dorian to E Lydian, not
    /// to G Lydian, which is what keeping the parent key would play.</summary>
    private async Task OnModePickedAsync(ScaleMode mode)
    {
        var root = (_tonic + ScaleModes.ModeDegreeOffset(_mode)) % 12;
        _tonic = ScaleModes.ParentTonic(root, mode);
        _mode = mode;
        await OnModeChangedAsync();
    }

    private async Task OnTonicPickedAsync(int tonic)
    {
        _tonic = tonic;
        await ReloadAsync();
    }

    private async Task OnProgressionPickedAsync(string id)
    {
        _progressionId = id;
        await ReloadAsync();
    }

    private async Task OnTempoPickedAsync(double bpm)
    {
        _bpm = bpm;
        await ReloadAsync();
    }

    /// <summary>A different mode brings its own signature cadence with it, matching the Mode Lab's
    /// "Chords follow mode" default — otherwise picking Phrygian would leave Dorian's chords
    /// playing. The tempo is left alone, exactly as it is there: speed is the user's to set.</summary>
    private async Task OnModeChangedAsync()
    {
        // A song's loop stays under every mode: hearing the song's chords take another home note
        // is why it was brought here.
        if (SongLoops.Definition(_progressionId) is null && SignatureIdFor(_mode) is { } id)
        {
            _progressionId = id;
        }
        await ReloadAsync();
        await LoadVoiceAsync();
    }

    /// <summary>Applies the key the server chose for this mode and this voice. The page does no
    /// transposing of its own — the returned key simply replaces the one in the request.</summary>
    private async Task FitToVoiceAsync()
    {
        if (FitForMode is not { } fit || Busy)
        {
            return;
        }
        _tonic = fit.TonicPitchClass;
        await ReloadAsync();
    }

    /// <summary>
    /// The singer's range and the key that fits the current mode to it. Auxiliary to the exercise, so
    /// a failure leaves the line off the page rather than getting in the way of singing.
    /// </summary>
    private async Task LoadVoiceAsync()
    {
        try
        {
            _voice = await Analysis.GetVocalRangeAsync(_mode);
        }
        catch (HttpRequestException)
        {
            _voice = null;
        }
    }

    /// <summary>A take deleted from the list: the tally and the tab's count are read again without it,
    /// and so is the range, which is pooled from the takes.</summary>
    private async Task OnTakeDeletedAsync(string jobId)
    {
        _historyFor = null;
        await LoadHistoryAsync();
        await LoadVoiceAsync();
    }

    /// <summary>The earlier takes over the current mode and progression, fetched only when one of those
    /// changed. Like the range, a failure hides the card rather than blocking the page.</summary>
    private async Task LoadHistoryAsync()
    {
        var request = CurrentRequest();
        var key = $"{request.Mode}|{request.ProgressionId}|{request.TargetPurity}";
        if (key == _historyFor)
        {
            return;
        }
        try
        {
            _history = await Analysis.GetTakeHistoryAsync(request);
            _historyFor = key;
        }
        catch (HttpRequestException)
        {
            _history = null;
            _historyFor = null;
        }
    }

    /// <summary>A different progression in the same key and tempo. The key is deliberately left
    /// alone: a singer picks a key for their own range, not for variety.</summary>
    private async Task RerollAsync()
    {
        if (_progressions.Count > 1)
        {
            var current = _progressions.FindIndex(p => p.Id == _progressionId);
            var step = Random.Shared.Next(1, _progressions.Count);
            _progressionId = _progressions[(Math.Max(current, 0) + step) % _progressions.Count].Id;
        }
        await ReloadAsync();
    }

    /// <summary>
    /// Fetches the backing for the current settings. Any captured take is dropped with it — a take
    /// belongs to the chords it was sung over, and keeping it on screen under a different progression
    /// would offer to file it against chords nobody sang.
    /// </summary>
    private async Task ReloadAsync()
    {
        _error = null;
        await StopEverythingAsync();
        DiscardTakeState();

        var request = CurrentRequest();
        GeneratedMelodyDto? melody;
        try
        {
            melody = await Analysis.GenerateModalMelodyAsync(request);
        }
        catch (Exception ex) when (IsUnreachable(ex))
        {
            _loadError = Unreachable;
            return;
        }
        if (request != CurrentRequest())
        {
            // A slider drag fires one reload per step; only the latest may set the chords, or a
            // take could be filed against a tempo the singer never heard.
            return;
        }
        _melody = melody;
        if (_melody is null)
        {
            _loadError = "Could not load a chord progression.";
            return;
        }
        _loadError = null;
        await SaveSettingsAsync();
        await LoadHistoryAsync();
        // The generated melody is ignored on purpose. /generate returns one because the Mode Lab
        // wants it; here the melody is the singer's job, and playing the server's would be handing
        // them the answer to the question the analyzer is about to be asked.
    }

    /// <summary>The settings as the server's request shape. One copy, so the preview, the take and
    /// the upload can never describe three different progressions.</summary>
    private ModalMelodyRequest CurrentRequest()
        => new(TonicPitchClass: _tonic, Mode: _mode, ProgressionId: _progressionId, Bpm: _bpm);

    private async Task ToggleClickAsync()
    {
        _click = !_click;
        await SyncClickAsync();
        await SaveSettingsAsync();
    }

    /// <summary>The player's click to match the toggle and the tempo the chords were voiced at.</summary>
    private async Task SyncClickAsync()
    {
        if (_player is not null)
        {
            await _player.InvokeVoidAsync("setClick", _click ? _bpm : 0);
        }
    }

    // ---- Preview ----

    private async Task TogglePreviewAsync()
    {
        if (_previewing)
        {
            await StopEverythingAsync();
            return;
        }
        if (_melody is null)
        {
            return;
        }
        await EnsurePlayerAsync();
        if (_player is null)
        {
            return;
        }
        await _player.InvokeVoidAsync("setLooping", true);
        await SyncClickAsync();
        // Chords only — an empty melody list, the same call the Mode Lab makes while a take runs.
        await _player.InvokeVoidAsync(
            "play", Array.Empty<NoteEvent>(), _melody.BackingNotes, LoopSeconds, _selfRef);
        _previewing = true;
        _plotUntouched = false;
    }

    // ---- Take ----

    private async Task StartTakeAsync()
    {
        if (_melody is null || _state is not TakeState.Idle)
        {
            return;
        }
        _plotUntouched = false;
        _state = TakeState.CountingIn;
        _error = null;
        try
        {
            await EnsurePlayerAsync();
            await EnsureHumAsync();
            if (_hum is null || _player is null)
            {
                _state = TakeState.Idle;
                return;
            }

            await StopEverythingAsync();
            _backing = CurrentRequest();
            _take = null;
            _elapsedSec = 0;
            await _player.InvokeVoidAsync("setLooping", true);
            await SyncClickAsync();

            // Microphone before the clicks: the first take of a session raises the permission
            // prompt, and counting down to a dialog box helps nobody.
            if (!await _hum.InvokeAsync<bool>("beginCapture"))
            {
                _state = TakeState.Idle;
                _error = "The microphone could not be opened.";
                return;
            }

            await _hum.InvokeVoidAsync("countIn", _bpm, CountInBeats);

            _state = TakeState.Recording;
            if (_plotOn && _plot is not null)
            {
                // Chord bands now, the sung line as it arrives. The recorder pushes pitch straight
                // into the module, so nothing per-frame crosses back into here.
                await _plot.InvokeVoidAsync("prepareLive", _melody.BackingNotes, LoopSeconds, MaxTakeSeconds);
            }
            await _player.InvokeVoidAsync(
                "play", Array.Empty<NoteEvent>(), _melody.BackingNotes, LoopSeconds, _selfRef);
        }
        catch (Exception ex)
        {
            _state = TakeState.Idle;
            await CancelCaptureAsync();
            _error = ex.Message;
        }
    }

    private async Task StopTakeAsync()
    {
        if (_state is not TakeState.Recording)
        {
            return;
        }
        // Claim the transition before the first await, so a take that hits the length cap on one
        // playhead tick cannot also be stopped by the next one.
        _state = TakeState.Captured;
        _takeSec = _elapsedSec;

        try
        {
            // finishCapture reads the player's downbeat to trim the take to bar one, so it has to run
            // while the transport is still going.
            var take = _hum is null ? [] : await _hum.InvokeAsync<byte[]>("finishCapture", null, _nudgeMs / 1000.0);
            await StopEverythingAsync();

            // Empty covers both "the microphone gave us nothing" and "the take was all count-in" —
            // the recorder refuses to encode either, so neither reaches the analyzer.
            if (take.Length == 0)
            {
                _state = TakeState.Idle;
                _error = "Nothing was recorded. Try again a little louder.";
                return;
            }
            _take = take;
        }
        catch (Exception ex)
        {
            _state = TakeState.Idle;
            _error = ex.Message;
        }
    }

    private async Task ToggleReviewAsync()
    {
        if (_hum is null || _melody is null)
        {
            return;
        }
        if (_reviewing)
        {
            _reviewing = false;
            await _hum.InvokeVoidAsync("stopReview");
            return;
        }
        _reviewing = true;
        await EnsurePlayerAsync();
        await SyncClickAsync();
        // Hearing the voice alone says nothing about whether the phrase landed; the question is how
        // it sits against the harmony, so the take and the chords are scheduled from one instant.
        var seconds = await _hum.InvokeAsync<double>(
            "reviewTake", _melody.BackingNotes, LoopSeconds, _selfRef);
        if (seconds <= 0)
        {
            _reviewing = false;
        }
    }

    /// <summary>
    /// Hands the take to the analyzer and goes to the result.
    /// </summary>
    /// <remarks>
    /// The backing rides along as the request that generated it rather than as a copy of the notes,
    /// which is what lets <c>HumTakeSeeder</c> regenerate the exact progression server-side and seed
    /// it as the job's chord track. So the melody analyzed is the singer's and the harmony under it is
    /// real — and the mode the job reports is a reading of the voice, not an echo of the chords it was
    /// sung over.
    /// </remarks>
    private async Task AnalyzeTakeAsync()
    {
        if (_take is null || _backing is null || _sending)
        {
            return;
        }
        _sending = true;
        _error = null;
        try
        {
            await StopEverythingAsync();
            var job = await Analysis.UploadHumTakeAsync(_take, _backing);
            if (job is not null && !string.IsNullOrEmpty(job.JobId))
            {
                DiscardTakeState();
                NotificationService.Notify(
                    NotificationSeverity.Success, "Practice",
                    "Take saved — reading the mode of your melody.");
                Navigation.NavigateTo($"/song/{job.JobId}");
            }
            else
            {
                _error = "The analyzer would not accept the take.";
            }
        }
        catch (JSDisconnectedException)
        {
            // Navigated away mid-send.
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _sending = false;
        }
    }

    /// <summary>How far the voice is moved earlier to undo this device's headphone and microphone delay
    /// (see <see cref="Components.Practice.VoiceTiming"/>), shared with the guitar jam.</summary>
    private int _nudgeMs;

    /// <summary>Re-cuts the take at the new timing from its raw recording and, if it was playing back,
    /// plays it again so the change is heard.</summary>
    private async Task SetNudgeAsync(int ms)
    {
        _nudgeMs = ms;
        if (_take is null || _hum is null)
        {
            return;
        }
        var wasReviewing = _reviewing;
        await StopEverythingAsync();
        var take = await _hum.InvokeAsync<byte[]>("retrim", ms / 1000.0);
        if (take.Length == 0)
        {
            _error = "That timing leaves nothing of the take; move the slider back.";
            return;
        }
        (_take, _error) = (take, null);
        // 16-bit mono WAV: the sample rate at byte 24, the samples after the 44-byte header.
        _takeSec = Math.Round((take.Length - 44) / 2.0 / Math.Max(1, BitConverter.ToInt32(take, 24)), 1);
        if (wasReviewing)
        {
            await ToggleReviewAsync();
        }
    }

    private async Task SingAgainAsync()
    {
        await DiscardTakeAsync();
        await StartTakeAsync();
    }

    private async Task DiscardTakeAsync()
    {
        await StopEverythingAsync();
        if (_hum is not null)
        {
            await _hum.InvokeVoidAsync("clearTake");
        }
        DiscardTakeState();
    }

    private void DiscardTakeState()
    {
        _state = TakeState.Idle;
        _take = null;
        _backing = null;
        _takeSec = 0;
        _elapsedSec = 0;
        _reviewing = false;
    }

    // ---- Transport plumbing ----

    private async Task StopEverythingAsync()
    {
        try
        {
            if (_reviewing && _hum is not null)
            {
                await _hum.InvokeVoidAsync("stopReview");
            }
            if (_player is not null)
            {
                await _player.InvokeVoidAsync("stop");
            }
        }
        catch (JSDisconnectedException)
        {
            // Torn down; nothing is playing either way.
        }
        _previewing = false;
        _reviewing = false;
    }

    private async Task CancelCaptureAsync()
    {
        try
        {
            if (_hum is not null)
            {
                await _hum.InvokeVoidAsync("cancelCapture");
            }
        }
        catch (JSDisconnectedException)
        {
            // Already gone.
        }
    }

    /// <summary>Every way this page starts its own chords (preview, take, review) comes through here,
    /// so it is where the jam and voice test are stopped: two loops on one clock would play over each other.</summary>
    private async Task EnsurePlayerAsync()
    {
        if (_voiceTest is not null)
        {
            await _voiceTest.StopAsync();
        }
        if (_jam is not null)
        {
            await _jam.StopAsync();
        }
        _selfRef ??= DotNetObjectReference.Create(this);
        _player ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/player/modal-player.js");
    }

    /// <summary>The jam is starting: the page's own chords and voice test stop first.</summary>
    private async Task StopForJamAsync()
    {
        if (_voiceTest is not null)
        {
            await _voiceTest.StopAsync();
        }
        if (_previewing || _reviewing)
        {
            await StopEverythingAsync();
        }
    }

    /// <summary>The voice test is starting: the page's own chords and jam stop first.</summary>
    private async Task StopForSubTabAsync()
    {
        if (_jam is not null)
        {
            await _jam.StopAsync();
        }
        if (_previewing || _reviewing)
        {
            await StopEverythingAsync();
        }
    }

    private async Task EnsureHumAsync()
        => _hum ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/capture/hum-recorder.js");

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // The canvas only exists once a progression has rendered, so this cannot move into
        // OnInitializedAsync — and it must survive a reload, hence the flag.
        if (_melody is null || _plotOn)
        {
            return;
        }
        try
        {
            _plot ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/player/take-plot.js");
            var on = await _plot.InvokeAsync<bool>("init", _plotCanvas);
            if (on != _plotOn || !_plotChecked)
            {
                _plotOn = on;
                _plotChecked = true;
                StateHasChanged();
            }
        }
        catch (JSDisconnectedException)
        {
            // Navigated away mid-render.
        }
    }

    /// <summary>Called from modal-player.js once per animation frame while the loop runs. The take's
    /// own length is tracked here rather than in JS so the cap lives beside the state machine.</summary>
    [JSInvokable]
    public async Task OnPlayheadUpdated(double positionSec)
    {
        _ = positionSec;
        if (_state is not TakeState.Recording || _hum is null)
        {
            return;
        }
        _elapsedSec = await _hum.InvokeAsync<double>("capturedSeconds");
        if (_elapsedSec >= MaxTakeSeconds)
        {
            await StopTakeAsync();
        }
        StateHasChanged();
    }

    [JSInvokable]
    public void OnPlaybackEnded()
    {
        _previewing = false;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnHumReviewEnded()
    {
        _reviewing = false;
        StateHasChanged();
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        try
        {
            // Before the player, so a take still running when the page is left releases the
            // microphone — otherwise the browser's recording indicator stays lit for the session.
            if (_hum is not null)
            {
                await _hum.InvokeVoidAsync("dispose");
                await _hum.DisposeAsync();
            }
            if (_player is not null)
            {
                await _player.InvokeVoidAsync("dispose");
                await _player.DisposeAsync();
            }
            if (_plot is not null)
            {
                await _plot.InvokeVoidAsync("dispose");
                await _plot.DisposeAsync();
            }
        }
        catch (JSDisconnectedException)
        {
            // The circuit is already gone during teardown.
        }
        _selfRef?.Dispose();
    }
}
