// Turns the band's chroma (GET /api/analysis/{id}/chroma: 12 pitch-class energies per frame, row 0
// the song's tonic) into one 2D image of the whole song, which canvas.js slices to the visible time
// range and lays under the chord blocks. Rendered once per song, never per frame.

/// Fetches and renders the chroma for a job. Answers { image, durationSec } or null.
export async function load(jobId, colours) {
    let chroma;
    try {
        const response = await fetch(`api/analysis/${jobId}/chroma`);
        if (!response.ok) {
            return null;
        }
        chroma = await response.json();
    } catch {
        return null;
    }
    const frames = chroma.frames;
    if (!frames) {
        return null;
    }
    const energy = Uint8Array.from(atob(chroma.energy), (c) => c.charCodeAt(0));
    const low = parse(colours.lane);
    const high = parse(colours.accent);
    return { image: renderCpu(energy, frames, low, high), durationSec: frames / chroma.framesPerSecond };
}

function parse(colour) {
    const probe = document.createElement('canvas').getContext('2d');
    probe.fillStyle = colour || '#888';
    const hex = probe.fillStyle;
    if (hex.startsWith('#')) {
        return [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255);
    }
    const parts = hex.match(/[\d.]+/g)?.map(Number) ?? [136, 136, 136];
    return parts.slice(0, 3).map((value) => value / 255);
}

/// One pixel per frame and pitch class, rows flipped so the tonic is at the bottom.
function renderCpu(energy, frames, low, high) {
    const canvas = document.createElement('canvas');
    canvas.width = frames;
    canvas.height = 12;
    const ctx = canvas.getContext('2d');
    const pixels = ctx.createImageData(frames, 12);
    for (let f = 0; f < frames; f++) {
        for (let row = 0; row < 12; row++) {
            const t = ramp(energy[f * 12 + row] / 255);
            const at = ((11 - row) * frames + f) * 4;
            pixels.data[at] = 255 * (low[0] + (high[0] - low[0]) * t);
            pixels.data[at + 1] = 255 * (low[1] + (high[1] - low[1]) * t);
            pixels.data[at + 2] = 255 * (low[2] + (high[2] - low[2]) * t);
            pixels.data[at + 3] = 255 * t;
        }
    }
    ctx.putImageData(pixels, 0, 0);
    return canvas;
}

/// Weak energy is mostly leakage from neighbours; the ramp keeps it near the ground colour.
function ramp(value) {
    return Math.min(1, Math.max(0, (value - 0.25) / 0.75)) ** 1.5;
}
