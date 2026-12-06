// Year in Review sound: the year's days played as notes while the city's towers rise. Imported by
// Features/Insights/Insights.razor only once the hero's sound toggle is on.
//
// One note per day with commits, at the moment that day's tower starts to rise (city.js replay):
// velocity from the day's commits, pitch from its lines changed on a pentatonic scale (so any
// two days sound fine together), silence for a day without commits. Native Web Audio triangle
// oscillators into a soft stereo convolver reverb (no external library, no blob worker).
// stop() closes the AudioContext, which ends every scheduled note at once.
//
// Decoration only: every failure is swallowed, and the page is the same without it.

// C3, D3, E3, G3, A3, C4, D4, E4, G4, A4, C5, D5, E5
const SCALE = [130.81, 146.83, 164.81, 196.00, 220.00, 261.63, 293.66, 329.63, 392.00, 440.00, 523.25, 587.33, 659.25];
const GESTURES = ['pointerdown', 'keydown'];

let session = null;

function makeReverb(ctx, decay) {
    const rate = ctx.sampleRate;
    const length = Math.max(1, Math.floor(rate * decay));
    const buffer = ctx.createBuffer(2, length, rate);
    for (let ch = 0; ch < 2; ch++) {
        const data = buffer.getChannelData(ch);
        for (let i = 0; i < length; i++) {
            data[i] = (Math.random() * 2 - 1) * Math.pow(1 - i / length, 2.6);
        }
    }
    const conv = ctx.createConvolver();
    conv.buffer = buffer;
    return conv;
}

// The context is created and resumed inside the click that turned sound on. When start() runs
// without a gesture (sound was left on and the page reloaded), wait for the next pointer or key press.
function unlocked(s) {
    if (s.ctx.state === 'running') return Promise.resolve();
    return new Promise(resolve => {
        const off = () => GESTURES.forEach(e => document.removeEventListener(e, go, true));
        const go = () => { off(); s.ctx.resume().then(resolve, resolve); };
        GESTURES.forEach(e => document.addEventListener(e, go, true));
        s.cleanup.push(off);
    });
}

/**
 * city: the city.js controller. daily, lines: commits and lines changed per day of the year,
 * comma-separated. Plays once; calling it again (or stop()) ends the previous run.
 */
export function start(city, daily, lines) {
    stop();
    const Ctx = window.AudioContext || window.webkitAudioContext;
    if (!Ctx) return;
    const s = session = { ctx: new Ctx({ latencyHint: 'playback' }), cleanup: [] };
    s.ctx.resume().catch(() => { });
    play(s, city, daily, lines).catch(() => { if (session === s) stop(); });
}

async function play(s, city, daily, lines) {
    await Promise.race([s.ctx.resume(), new Promise(r => setTimeout(r, 300))]);
    await unlocked(s);
    if (session !== s) return;

    const ctx = s.ctx;
    const master = ctx.createGain();
    master.gain.value = 0.16; // ~ -16 dB
    master.connect(ctx.destination);

    const dry = ctx.createGain();
    dry.gain.value = 0.6;
    dry.connect(master);

    const wet = ctx.createGain();
    wet.gain.value = 0.4;
    const reverb = makeReverb(ctx, 3.5);
    reverb.connect(wet);
    wet.connect(master);

    const commits = (daily || '').split(',').map(Number);
    const changed = (lines || '').split(',').map(Number);
    const maxCommits = Math.max(1, ...commits);
    const maxLines = Math.log1p(Math.max(1, ...changed));
    // About 0.08 s a day, the towers' rise slowed to match: a year is just under half a minute.
    const seconds = 365 * 0.08;
    const startAt = ctx.currentTime + 0.1;

    commits.forEach((c, d) => {
        if (!(c > 0)) return; // a day off is a rest
        const step = Math.round(Math.log1p(Math.max(0, changed[d] || 0)) / maxLines * (SCALE.length - 1));
        const freq = SCALE[step];
        const vel = 0.2 + 0.8 * Math.sqrt(c / maxCommits);
        const t = startAt + d / 365 * seconds;
        const peak = 0.35 * vel;

        const osc = ctx.createOscillator();
        osc.type = 'triangle';
        osc.frequency.setValueAtTime(freq, t);

        const env = ctx.createGain();
        env.gain.setValueAtTime(0.0001, t);
        env.gain.linearRampToValueAtTime(peak, t + 0.02);
        env.gain.exponentialRampToValueAtTime(Math.max(0.0001, peak * 0.12), t + 0.35);
        env.gain.exponentialRampToValueAtTime(0.0001, t + 1.5);

        osc.connect(env);
        env.connect(dry);
        env.connect(reverb);
        osc.start(t);
        osc.stop(t + 1.55);
    });

    // On the frame the first note sounds, the city rebuilds from flat over the same span.
    const kick = setTimeout(() => {
        if (session === s) { try { city.replay(seconds); } catch (e) { } }
    }, 100);
    const done = setTimeout(() => { if (session === s) stop(); }, (seconds + 4) * 1000);
    s.cleanup.unshift(() => {
        clearTimeout(kick);
        clearTimeout(done);
    });
}

export function stop() {
    const s = session;
    session = null;
    if (!s) return;
    for (const f of s.cleanup) { try { f(); } catch (e) { } }
    if (s.ctx.state !== 'closed') s.ctx.close().catch(() => { });
}
