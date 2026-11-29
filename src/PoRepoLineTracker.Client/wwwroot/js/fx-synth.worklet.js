// The sound effects' synthesiser, on the audio rendering thread (an AudioWorklet), loaded by fx.js.
//
// One persistent node replaces the oscillator + gain (+ filter) graph fx.js used to build per note:
// nothing is allocated per cue, nothing waits on the main thread, and a burst of cues during a
// Blazor render cannot stutter. Voices are scheduled by the main thread with an exact start time
// (AudioContext seconds) and rendered sample-accurately here.
//
// Two kinds of voice, both with the same envelope (a short linear attack, then an exponential decay
// that reaches -80 dB at the end of the note, the shape fx.js's exponentialRamp envelopes had):
//   - tone:  sine or triangle, optional exponential glide to a second pitch;
//   - noise: white noise through a state-variable filter (lowpass, bandpass or highpass) whose
//            cutoff glides exponentially, which is what the clicks, whooshes and thuds are.
// Each voice is panned (equal power, -1 left to +1 right) and can feed the reverb send.
//
// Outputs: 0 is the dry stereo mix (to the compressor), 1 the reverb send (to the convolver).

const MAX_VOICES = 48;

class FxSynth extends AudioWorkletProcessor {
    constructor() {
        super();
        this.voices = [];
        this.port.onmessage = (e) => {
            const v = e.data;
            if (!v || (v.kind !== 'tone' && v.kind !== 'noise')) return;
            if (this.voices.length >= MAX_VOICES) this.voices.shift(); // the oldest gives way
            const start = Math.max(0, Math.round(v.when * sampleRate));
            const length = Math.max(8, Math.round(v.length * sampleRate));
            const attack = Math.max(1, Math.min(length - 1, Math.round((v.attack || 0.02) * sampleRate)));
            const peak = Math.max(0.0002, Math.min(1, v.peak));
            const pan = Math.max(-1, Math.min(1, v.pan || 0));
            const angle = (pan + 1) * Math.PI / 4;
            this.voices.push({
                kind: v.kind, start, length, attack, peak,
                decay: Math.log(peak / 0.0001) / Math.max(1, length - attack),
                wave: v.wave === 'triangle' ? 1 : 0,
                from: v.from, to: v.to || v.from,
                filter: v.filter === 'highpass' ? 2 : v.filter === 'bandpass' ? 1 : 0,
                damping: 1 / Math.max(0.5, v.q || 1),
                left: Math.cos(angle), right: Math.sin(angle),
                reverb: v.reverb ? 1 : 0,
                phase: 0, low: 0, band: 0
            });
        };
    }

    process(inputs, outputs) {
        const dry = outputs[0], send = outputs[1];
        const dl = dry[0], dr = dry[1] || dry[0], sl = send[0], sr = send[1] || send[0];
        const frames = dl.length;
        const now = Math.round(currentTime * sampleRate);
        const voices = this.voices;

        for (let n = voices.length - 1; n >= 0; n--) {
            const v = voices[n];
            if (now >= v.start + v.length) { voices.splice(n, 1); continue; }
            if (now + frames <= v.start) continue;

            for (let i = 0; i < frames; i++) {
                const t = now + i - v.start;
                if (t < 0 || t >= v.length) continue;
                const env = t < v.attack ? v.peak * (t / v.attack) : v.peak * Math.exp(-v.decay * (t - v.attack));
                const progress = t / v.length;
                const freq = v.from * Math.pow(v.to / v.from, progress);
                let x;
                if (v.kind === 'tone') {
                    v.phase += freq / sampleRate;
                    v.phase -= Math.floor(v.phase);
                    x = v.wave ? 1 - 4 * Math.abs(v.phase - 0.5) : Math.sin(2 * Math.PI * v.phase);
                } else {
                    // Chamberlin state-variable filter; f is clamped where the structure stays stable.
                    const f = Math.min(1.2, 2 * Math.sin(Math.PI * Math.min(freq, sampleRate / 6) / sampleRate));
                    const input = Math.random() * 2 - 1;
                    v.low += f * v.band;
                    const high = input - v.low - v.damping * v.band;
                    v.band += f * high;
                    x = v.filter === 0 ? v.low : v.filter === 1 ? v.band : high;
                }
                const s = x * env;
                dl[i] += s * v.left;
                dr[i] += s * v.right;
                if (v.reverb) { sl[i] += s * v.left; sr[i] += s * v.right; }
            }
        }
        return true; // persistent: the node lives as long as the page's AudioContext
    }
}

registerProcessor('fx-synth', FxSynth);
