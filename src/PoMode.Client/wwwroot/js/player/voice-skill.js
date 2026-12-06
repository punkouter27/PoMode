// Voice skill test audio & pitch-plot engine.
// Plays 5 slow reference notes with varied half/whole rhythms using a clean, zero-vibrato tone,
// gives a 4-beat count-in at the same tempo, records the user humming them back on the shared
// AudioContext clock, trims out browser + device round-trip latency, and draws the pitch chart.

import { encodeWav } from '../capture/wav.js';
import { detectPitch } from '../capture/live-pitch.js';
import { getSharedContext } from './modal-player.js';
import { bus } from './voices.js';
import { click } from './click-track.js';

const FRAME_SIZE = 2048;
const RECORD_GRACE_SEC = 0.45;
const MIN_CAPTURE_SEC = 0.35;

let outBus = null;
let outBusCtx = null;
let activeNodes = [];
let animFrameId = null;
let mediaStream = null;
let inputNode = null;
let processorNode = null;
let silentSink = null;
let reviewSource = null;

let state = 'idle'; // idle | playing | counting | recording | reviewing
let runToken = 0;
let stopEarlyResolve = null;
let lastChart = null;
let resizeObserver = null;
let observedCanvas = null;

function publishState(extra = {}) {
    try {
        const el = document.body;
        if (!el) return;
        el.dataset.voiceSkillState = state;
        if (extra.activeNote !== undefined) {
            el.dataset.voiceSkillNote = String(extra.activeNote);
        }
    } catch { }
}

function midiToFreq(midi) {
    return 440 * Math.pow(2, (midi - 69) / 12);
}

function getBus(ctx) {
    if (outBus && outBusCtx === ctx) {
        return outBus;
    }
    outBusCtx = ctx;
    outBus = bus(ctx, ctx.destination, 0.16);
    return outBus;
}

/// Clean, warm sine+triangle tone with zero vibrato so the singer hears the exact reference pitch.
function scheduleReferenceNote(ctx, midi, when, duration, level = 0.28) {
    const freq = midiToFreq(midi);
    const len = Math.max(0.1, duration);
    const dest = getBus(ctx);

    const fundamental = ctx.createOscillator();
    fundamental.type = 'sine';
    fundamental.frequency.setValueAtTime(freq, when);

    const harmonic = ctx.createOscillator();
    harmonic.type = 'triangle';
    harmonic.frequency.setValueAtTime(freq * 2, when);

    const harmonicGain = ctx.createGain();
    harmonicGain.gain.value = 0.14;

    const filter = ctx.createBiquadFilter();
    filter.type = 'lowpass';
    filter.frequency.value = Math.min(freq * 4, 4200);
    filter.Q.value = 0.7;

    const env = ctx.createGain();
    env.gain.setValueAtTime(0.0001, when);
    env.gain.exponentialRampToValueAtTime(level, when + 0.03);
    env.gain.setValueAtTime(level * 0.88, when + Math.max(len - 0.05, 0.04));
    env.gain.exponentialRampToValueAtTime(0.0001, when + len + 0.06);

    fundamental.connect(filter);
    harmonic.connect(harmonicGain);
    harmonicGain.connect(filter);
    filter.connect(env);
    env.connect(dest);

    const stopAt = when + len + 0.1;
    fundamental.start(when);
    harmonic.start(when);
    fundamental.stop(stopAt);
    harmonic.stop(stopAt);

    fundamental.onended = () => {
        try { env.disconnect(); filter.disconnect(); harmonicGain.disconnect(); } catch { }
    };
    activeNodes.push(fundamental, harmonic);
}

function stopScheduledAudio() {
    for (const node of activeNodes) {
        try { node.stop(); } catch { }
        try { node.disconnect(); } catch { }
    }
    activeNodes = [];
    if (reviewSource) {
        reviewSource.onended = null;
        try { reviewSource.stop(); } catch { }
        try { reviewSource.disconnect(); } catch { }
        reviewSource = null;
    }
    if (animFrameId) {
        cancelAnimationFrame(animFrameId);
        animFrameId = null;
    }
}

function teardownMic() {
    if (processorNode) {
        processorNode.onaudioprocess = null;
        try { processorNode.disconnect(); } catch { }
        processorNode = null;
    }
    if (inputNode) { try { inputNode.disconnect(); } catch { } inputNode = null; }
    if (silentSink) { try { silentSink.disconnect(); } catch { } silentSink = null; }
    if (mediaStream) {
        mediaStream.getTracks().forEach((t) => t.stop());
        mediaStream = null;
    }
}

function roundTripLatency(ctx) {
    let input = 0;
    try { input = mediaStream?.getAudioTracks()[0]?.getSettings().latency || 0; } catch { }
    return (ctx?.baseLatency || 0) + (ctx?.outputLatency || 0) + input;
}

function trimLeading(all, skip) {
    const kept = [];
    let remaining = skip;
    for (const chunk of all) {
        if (remaining >= chunk.length) {
            remaining -= chunk.length;
            continue;
        }
        kept.push(remaining > 0 ? chunk.subarray(remaining) : chunk);
        remaining = 0;
    }
    return kept;
}

function activeNoteAt(notes, elapsedSec) {
    for (let i = 0; i < notes.length; i++) {
        const n = notes[i];
        const nextStart = i + 1 < notes.length ? notes[i + 1].startSec : n.startSec + n.durationSec + 0.35;
        if (elapsedSec >= n.startSec && elapsedSec < nextStart) {
            return i;
        }
    }
    return -1;
}

/// Plays the 5 target notes slowly so the singer can hear the pitches and half/whole rhythm.
export async function playPreview(notes, totalDurationSec, canvasEl, dotNetHelper) {
    cancel();
    const ctx = getSharedContext();
    if (!ctx || !notes || notes.length === 0) return;
    if (ctx.state === 'suspended') {
        await ctx.resume().catch(() => { });
    }

    const token = ++runToken;
    state = 'playing';
    publishState({ activeNote: 0 });

    const startAt = ctx.currentTime + 0.12;
    for (const n of notes) {
        scheduleReferenceNote(ctx, n.midiPitch, startAt + n.startSec, n.durationSec, 0.28);
    }

    let lastNote = -1;
    const step = () => {
        if (token !== runToken) return;
        const elapsed = ctx.currentTime - startAt;
        if (elapsed >= totalDurationSec) {
            stopScheduledAudio();
            state = 'idle';
            publishState({ activeNote: -1 });
            drawChart(canvasEl, notes, [], -1);
            try { dotNetHelper?.invokeMethodAsync('OnPreviewEnded'); } catch { }
            return;
        }
        const active = activeNoteAt(notes, elapsed);
        if (active !== lastNote) {
            lastNote = active;
            publishState({ activeNote: active });
            try { dotNetHelper?.invokeMethodAsync('OnActiveNoteChanged', active); } catch { }
        }
        drawChart(canvasEl, notes, [], Math.max(0, elapsed));
        animFrameId = requestAnimationFrame(step);
    };
    animFrameId = requestAnimationFrame(step);
}

/// Full voice skill test cycle:
/// 1) Open microphone first so permission prompts never interrupt listening -> humming
/// 2) Play all 5 target notes slowly (with varied half/whole durations)
/// 3) Play 4 count-in clicks at `beatDurationSec` (exact tempo)
/// 4) Record the user humming over the exact phrase window (+ grace tail), silent by default
///    unless `withClick` is switched on
/// 5) Trim to note-1 downbeat minus round-trip latency, encode mono WAV and return bytes to Blazor.
export async function runTest(notes, totalDurationSec, beatDurationSec, nudgeSeconds, withClick, canvasEl, dotNetHelper) {
    cancel();
    const ctx = getSharedContext();
    if (!ctx || !notes || notes.length === 0) return new Uint8Array(0);
    if (ctx.state === 'suspended') {
        await ctx.resume().catch(() => { });
    }

    const token = ++runToken;

    try {
        mediaStream = await navigator.mediaDevices.getUserMedia({
            audio: {
                channelCount: 1,
                echoCancellation: true,
                autoGainControl: true,
                // Keep noise suppression OFF: speech noise gates often suppress sustained humming.
                noiseSuppression: false,
            },
        });
    } catch {
        state = 'idle';
        publishState({ activeNote: -1 });
        return null;
    }

    if (token !== runToken) {
        teardownMic();
        return new Uint8Array(0);
    }

    const sampleRate = ctx.sampleRate;
    const chunks = [];
    const liveTrace = [];
    let captureStartTime = null;

    const beatSec = beatDurationSec > 0 ? beatDurationSec : 0.6;
    const countInBeats = 4;
    const playStart = ctx.currentTime + 0.18;
    const countInStart = playStart + totalDurationSec;
    const recordStart = countInStart + (countInBeats * beatSec);
    const recordEnd = recordStart + totalDurationSec + RECORD_GRACE_SEC;

    inputNode = ctx.createMediaStreamSource(mediaStream);
    processorNode = ctx.createScriptProcessor(FRAME_SIZE, 1, 1);
    processorNode.onaudioprocess = (event) => {
        if (token !== runToken) return;
        const frame = event.inputBuffer.getChannelData(0);
        if (captureStartTime === null) {
            captureStartTime = ctx.currentTime - (frame.length / sampleRate);
        }
        chunks.push(new Float32Array(frame));

        const elapsed = ctx.currentTime - recordStart;
        if (elapsed >= 0 && elapsed <= totalDurationSec + RECORD_GRACE_SEC) {
            const midi = detectPitch(frame, sampleRate);
            if (midi !== null) {
                liveTrace.push({ timeSec: elapsed, midiPitch: midi });
            }
        }
    };

    silentSink = ctx.createGain();
    silentSink.gain.value = 0;
    inputNode.connect(processorNode);
    processorNode.connect(silentSink);
    silentSink.connect(ctx.destination);

    // Phase 1: the 5 slow reference notes.
    for (const n of notes) {
        scheduleReferenceNote(ctx, n.midiPitch, playStart + n.startSec, n.durationSec, 0.28);
    }

    // Phase 2: 4 count-in clicks at exact tempo so note 1 lands squarely on beat 5.
    for (let b = 0; b < countInBeats; b++) {
        activeNodes.push(click(ctx, countInStart + (b * beatSec), b === 0));
    }

    // Optional soft beat pulse during Phase 3 (off by default; 1050/1600 Hz sits above YIN's ceiling).
    if (withClick) {
        const totalBeats = Math.ceil(totalDurationSec / beatSec);
        for (let b = 0; b < totalBeats; b++) {
            activeNodes.push(click(ctx, recordStart + (b * beatSec), b % 4 === 0));
        }
    }

    let lastPhase = '';
    let lastIndex = -99;

    const notifyPhase = (phase, detail) => {
        if (phase !== lastPhase || detail !== lastIndex) {
            lastPhase = phase;
            lastIndex = detail;
            try { dotNetHelper?.invokeMethodAsync('OnTestProgress', phase, detail); } catch { }
        }
    };

    state = 'playing';
    publishState({ activeNote: 0 });
    notifyPhase('Playing', 0);

    await new Promise((resolve) => {
        stopEarlyResolve = resolve;
        const loop = () => {
            if (token !== runToken) {
                resolve();
                return;
            }
            const now = ctx.currentTime;
            if (now < countInStart) {
                const elapsed = Math.max(0, now - playStart);
                const idx = activeNoteAt(notes, elapsed);
                state = 'playing';
                publishState({ activeNote: idx });
                notifyPhase('Playing', idx);
                drawChart(canvasEl, notes, [], elapsed);
            } else if (now < recordStart) {
                const beat = Math.min(countInBeats, Math.floor((now - countInStart) / beatSec) + 1);
                state = 'counting';
                publishState({ activeNote: -1 });
                notifyPhase('CountingIn', beat);
                drawChart(canvasEl, notes, [], -1);
            } else if (now < recordEnd) {
                const elapsed = now - recordStart;
                const idx = activeNoteAt(notes, elapsed);
                state = 'recording';
                publishState({ activeNote: idx });
                notifyPhase('Recording', idx);
                drawChart(canvasEl, notes, liveTrace, elapsed);
            } else {
                resolve();
                return;
            }
            animFrameId = requestAnimationFrame(loop);
        };
        animFrameId = requestAnimationFrame(loop);
    });

    stopEarlyResolve = null;

    if (token !== runToken) {
        teardownMic();
        stopScheduledAudio();
        return new Uint8Array(0);
    }

    const latency = roundTripLatency(ctx);
    stopScheduledAudio();
    teardownMic();
    state = 'idle';
    publishState({ activeNote: -1 });

    let totalFrames = 0;
    for (const c of chunks) totalFrames += c.length;
    if (captureStartTime === null || totalFrames === 0) {
        return new Uint8Array(0);
    }

    const rawSkipSec = (recordStart - captureStartTime) + latency + (Number(nudgeSeconds) || 0);
    const skipFrames = Math.min(Math.max(0, Math.round(rawSkipSec * sampleRate)), totalFrames);
    const keptFrames = totalFrames - skipFrames;
    if (keptFrames < MIN_CAPTURE_SEC * sampleRate) {
        return new Uint8Array(0);
    }

    return encodeWav(trimLeading(chunks, skipFrames), keptFrames, sampleRate);
}

/// Finishes an active recording early and resolves runTest with what was captured so far.
export function stopEarly() {
    if (stopEarlyResolve) {
        const resolve = stopEarlyResolve;
        stopEarlyResolve = null;
        resolve();
    }
}

/// Plays back the recorded hum alongside quiet reference notes so the singer can hear their match.
export async function playReview(notes, wavBytes, totalDurationSec, tracePoints, canvasEl, dotNetHelper) {
    cancel();
    const ctx = getSharedContext();
    if (!ctx || !wavBytes || wavBytes.length === 0) return;
    if (ctx.state === 'suspended') {
        await ctx.resume().catch(() => { });
    }

    let buffer;
    try {
        buffer = await ctx.decodeAudioData(wavBytes.slice().buffer);
    } catch {
        return;
    }

    const token = ++runToken;
    state = 'reviewing';
    publishState({ activeNote: -1 });

    const startAt = ctx.currentTime + 0.12;
    for (const n of notes) {
        scheduleReferenceNote(ctx, n.midiPitch, startAt + n.startSec, n.durationSec, 0.15);
    }

    reviewSource = ctx.createBufferSource();
    reviewSource.buffer = buffer;
    reviewSource.connect(ctx.destination);
    reviewSource.onended = () => {
        if (token !== runToken) return;
        stopScheduledAudio();
        state = 'idle';
        publishState({ activeNote: -1 });
        drawChart(canvasEl, notes, tracePoints || [], -1);
        try { dotNetHelper?.invokeMethodAsync('OnReviewEnded'); } catch { }
    };
    reviewSource.start(startAt);

    const step = () => {
        if (token !== runToken) return;
        const elapsed = ctx.currentTime - startAt;
        if (elapsed <= Math.max(totalDurationSec, buffer.duration) + 0.1) {
            drawChart(canvasEl, notes, tracePoints || [], Math.max(0, elapsed));
            animFrameId = requestAnimationFrame(step);
        }
    };
    animFrameId = requestAnimationFrame(step);
}

export function cancel() {
    runToken++;
    if (stopEarlyResolve) {
        const resolve = stopEarlyResolve;
        stopEarlyResolve = null;
        resolve();
    }
    stopScheduledAudio();
    teardownMic();
    state = 'idle';
    publishState({ activeNote: -1 });
}

export function dispose() {
    cancel();
    if (resizeObserver) {
        try { resizeObserver.disconnect(); } catch { }
        resizeObserver = null;
        observedCanvas = null;
    }
    lastChart = null;
}

/// Renders the 5 target notes (sized by their half/whole durations) and the singer's continuous
/// pitch trace onto the canvas. Reads all colours from CSS custom properties for light/dark themes.
export function drawChart(canvasEl, notes, tracePoints, playheadSec = -1) {
    if (!canvasEl || !notes || notes.length === 0) return;
    lastChart = { canvasEl, notes, tracePoints, playheadSec };
    if (observedCanvas !== canvasEl && typeof ResizeObserver !== 'undefined') {
        if (resizeObserver) {
            try { resizeObserver.disconnect(); } catch { }
        }
        observedCanvas = canvasEl;
        resizeObserver = new ResizeObserver(() => {
            if (lastChart && lastChart.canvasEl === canvasEl) {
                const r = canvasEl.getBoundingClientRect();
                if (r.width >= 10 && r.height >= 10) {
                    drawChart(lastChart.canvasEl, lastChart.notes, lastChart.tracePoints, lastChart.playheadSec);
                }
            }
        });
        resizeObserver.observe(canvasEl);
    }
    const rect = canvasEl.getBoundingClientRect();
    if (rect.width < 10 || rect.height < 10) return;

    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const w = Math.round(rect.width * dpr);
    const h = Math.round(rect.height * dpr);
    if (canvasEl.width !== w || canvasEl.height !== h) {
        canvasEl.width = w;
        canvasEl.height = h;
    }

    const ctx = canvasEl.getContext('2d');
    if (!ctx) return;
    ctx.save();
    ctx.scale(dpr, dpr);

    const width = rect.width;
    const height = rect.height;
    const styles = getComputedStyle(document.documentElement);
    const bg = styles.getPropertyValue('--pm-lane-bg').trim() || '#fbfbfd';
    const border = styles.getPropertyValue('--pm-border').trim() || '#dcdfe8';
    const fg = styles.getPropertyValue('--pm-fg').trim() || '#141826';
    const muted = styles.getPropertyValue('--pm-fg-muted').trim() || '#596075';
    const keySoft = styles.getPropertyValue('--pm-key-soft').trim() || 'rgba(79,70,229,0.14)';
    const keyEdge = styles.getPropertyValue('--pm-key-edge').trim() || 'rgba(79,70,229,0.45)';
    const okColor = styles.getPropertyValue('--pm-ok').trim() || '#157f3d';
    const cautionColor = styles.getPropertyValue('--pm-caution').trim() || '#9a5b00';
    const dangerColor = styles.getPropertyValue('--pm-danger').trim() || '#c0262d';
    const playheadColor = styles.getPropertyValue('--pm-playhead').trim() || '#e11d48';

    ctx.fillStyle = bg;
    ctx.fillRect(0, 0, width, height);

    const targetMidis = notes.map((n) => n.midiPitch);
    let minMidi = Math.min(...targetMidis) - 2.5;
    let maxMidi = Math.max(...targetMidis) + 2.5;

    if (tracePoints && tracePoints.length > 0) {
        for (const p of tracePoints) {
            if (p.midiPitch >= minMidi - 6 && p.midiPitch <= maxMidi + 6) {
                minMidi = Math.min(minMidi, p.midiPitch - 1);
                maxMidi = Math.max(maxMidi, p.midiPitch + 1);
            }
        }
    }

    const totalSec = Math.max(
        notes[notes.length - 1].startSec + notes[notes.length - 1].durationSec + 0.45,
        1.0);
    const padLeft = 40;
    const padRight = 14;
    const padTop = 18;
    const padBottom = 22;
    const plotW = Math.max(10, width - padLeft - padRight);
    const plotH = Math.max(10, height - padTop - padBottom);

    const xOf = (sec) => padLeft + ((sec / totalSec) * plotW);
    const yOf = (midi) => padTop + (((maxMidi - midi) / Math.max(1, maxMidi - minMidi)) * plotH);

    // Subtle horizontal lanes for each distinct target pitch.
    const seen = new Map();
    for (const n of notes) {
        seen.set(n.midiPitch, n.label);
    }
    ctx.font = '11px Inter, system-ui, sans-serif';
    ctx.textBaseline = 'middle';
    for (const [midi, label] of seen.entries()) {
        const y = yOf(midi);
        ctx.strokeStyle = border;
        ctx.lineWidth = 1;
        ctx.beginPath();
        ctx.moveTo(padLeft, y);
        ctx.lineTo(width - padRight, y);
        ctx.stroke();

        ctx.fillStyle = muted;
        ctx.textAlign = 'right';
        ctx.fillText(label, padLeft - 6, y);
    }

    // Draw the 5 target note blocks proportional to their half/whole durations.
    const barH = Math.max(16, Math.min(26, (plotH / Math.max(4, maxMidi - minMidi)) * 0.9));
    for (let i = 0; i < notes.length; i++) {
        const n = notes[i];
        const x = xOf(n.startSec);
        const bw = Math.max(8, xOf(n.startSec + n.durationSec) - x);
        const y = yOf(n.midiPitch) - (barH / 2);
        const isActive = playheadSec >= n.startSec && playheadSec <= n.startSec + n.durationSec;

        ctx.fillStyle = isActive ? keyEdge : keySoft;
        ctx.strokeStyle = keyEdge;
        ctx.lineWidth = isActive ? 2 : 1.2;
        roundRect(ctx, x, y, bw, barH, 5);
        ctx.fill();
        ctx.stroke();

        ctx.fillStyle = fg;
        ctx.textAlign = 'center';
        ctx.font = '600 11px Inter, system-ui, sans-serif';
        ctx.fillText(n.label, x + (bw / 2), y + (barH / 2));
    }

    // Draw note markers along the bottom axis.
    ctx.fillStyle = muted;
    ctx.font = '11px Inter, system-ui, sans-serif';
    ctx.textAlign = 'center';
    for (let i = 0; i < notes.length; i++) {
        const n = notes[i];
        ctx.fillText(`#${n.index}`, xOf(n.startSec + (n.durationSec / 2)), height - 9);
    }

    // Draw sung pitch contour colored strictly against the target octave.
    if (tracePoints && tracePoints.length > 0) {
        ctx.lineWidth = 2.6;
        ctx.lineCap = 'round';
        for (let i = 0; i < tracePoints.length; i++) {
            const p = tracePoints[i];
            if (p.timeSec < 0 || p.timeSec > totalSec) continue;
            const px = xOf(p.timeSec);
            const py = Math.max(padTop, Math.min(padTop + plotH, yOf(p.midiPitch)));

            let nearest = notes[0];
            let bestDist = Infinity;
            for (const n of notes) {
                const center = n.startSec + (n.durationSec / 2);
                const d = Math.abs(p.timeSec - center);
                if (d < bestDist) {
                    bestDist = d;
                    nearest = n;
                }
            }
            const cents = Math.abs(p.midiPitch - nearest.midiPitch) * 100;
            const color = cents <= 25 ? okColor : cents <= 55 ? cautionColor : dangerColor;

            if (i > 0) {
                const prev = tracePoints[i - 1];
                if (p.timeSec - prev.timeSec <= 0.14 && Math.abs(p.midiPitch - prev.midiPitch) <= 4) {
                    ctx.strokeStyle = color;
                    ctx.beginPath();
                    ctx.moveTo(xOf(prev.timeSec), Math.max(padTop, Math.min(padTop + plotH, yOf(prev.midiPitch))));
                    ctx.lineTo(px, py);
                    ctx.stroke();
                    continue;
                }
            }
            ctx.fillStyle = color;
            ctx.beginPath();
            ctx.arc(px, py, 2.2, 0, Math.PI * 2);
            ctx.fill();
        }
    }

    if (playheadSec >= 0 && playheadSec <= totalSec) {
        const x = xOf(playheadSec);
        ctx.strokeStyle = playheadColor;
        ctx.lineWidth = 2;
        ctx.beginPath();
        ctx.moveTo(x, padTop - 4);
        ctx.lineTo(x, height - padBottom + 4);
        ctx.stroke();
    }

    ctx.restore();
}

function roundRect(ctx, x, y, w, h, r) {
    const radius = Math.min(r, w / 2, h / 2);
    ctx.beginPath();
    ctx.moveTo(x + radius, y);
    ctx.arcTo(x + w, y, x + w, y + h, radius);
    ctx.arcTo(x + w, y + h, x, y + h, radius);
    ctx.arcTo(x, y + h, x, y, radius);
    ctx.arcTo(x, y, x + w, y, radius);
    ctx.closePath();
}
