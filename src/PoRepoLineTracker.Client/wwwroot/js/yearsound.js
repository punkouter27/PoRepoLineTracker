// Year in Review sound: the year's days played as notes while the city's towers rise. Imported by
// Features/Insights/Insights.razor only once the hero's sound toggle is on, and it loads Tone.js
// (lib/tone/Tone.js, 15.1.22 from the npm registry, MIT) only when start() runs, so a visit that
// never turns sound on fetches neither.
//
// One note per day with commits, at the moment that day's tower starts to rise (city.js replay):
// velocity from the day's commits, pitch from its lines changed on a pentatonic scale (so any
// two days sound fine together), silence for a day without commits. A soft triangle PolySynth into
// a reverb, quiet. stop() closes the AudioContext, which ends every scheduled note at once.
//
// Decoration only: every failure is swallowed, and the page is the same without it.

const SCALE = ['C3', 'D3', 'E3', 'G3', 'A3', 'C4', 'D4', 'E4', 'G4', 'A4', 'C5', 'D5', 'E5'];
const GESTURES = ['pointerdown', 'keydown'];

let session = null;
let loading = null;

// A classic script (the UMD build sets window.Tone), not import(): the ESM build imports bare
// package names a browser cannot resolve. Same origin, so the CSP's script-src 'self' allows it.
function loadTone() {
    if (window.Tone) return Promise.resolve(window.Tone);
    return loading ??= new Promise((resolve, reject) => {
        const script = document.createElement('script');
        script.src = 'lib/tone/Tone.js';
        script.onload = () => resolve(window.Tone);
        script.onerror = () => { loading = null; script.remove(); reject(new Error('Tone.js did not load')); };
        document.head.appendChild(script);
    });
}

// The context exists before Tone does, created and resumed inside the click that turned sound on
// (start() is called synchronously from that handler): browsers only let audio start from a user
// gesture, and the gesture is over by the time Tone.js has downloaded. When start() runs without
// one (sound was left on, the page reloaded) it waits for the next pointer or key press.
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
    const Tone = await loadTone();
    await Promise.race([s.ctx.resume(), new Promise(r => setTimeout(r, 300))]);
    await unlocked(s);
    if (session !== s) return;

    // 'timeout' rather than Tone's default Web Worker clock: that worker comes from a blob: URL,
    // which the CSP's worker-src 'self' refuses.
    // Tone builds a default context of its own as the script loads (its worker clock is the one
    // CSP report that load leaves in the console); it is replaced here, and closed.
    const tone = new Tone.Context({ context: s.ctx, clockSource: 'timeout', lookAhead: 0.05 });
    const previous = Tone.getContext();
    Tone.setContext(tone);
    try { if (previous.rawContext.state !== 'closed') previous.dispose(); } catch (e) { }
    s.cleanup.push(() => tone.dispose()); // its clock is a setTimeout loop that outlives a closed context
    Tone.getDestination().volume.value = -16;
    const reverb = new Tone.Reverb({ decay: 3.5, wet: 0.4 }).toDestination();
    await reverb.ready;
    if (session !== s) return;
    const synth = new Tone.PolySynth(Tone.Synth, {
        oscillator: { type: 'triangle' },
        envelope: { attack: 0.02, decay: 0.35, sustain: 0.05, release: 1.4 },
        volume: -8
    }).connect(reverb);
    synth.maxPolyphony = 48;

    const commits = (daily || '').split(',').map(Number);
    const changed = (lines || '').split(',').map(Number);
    const maxCommits = Math.max(1, ...commits);
    const maxLines = Math.log1p(Math.max(1, ...changed));
    // About 0.08 s a day, the towers' rise slowed to match: a year is just under half a minute.
    const seconds = 365 * 0.08;
    const events = [];
    commits.forEach((c, d) => {
        if (!(c > 0)) return; // a day off is a rest
        const step = Math.round(Math.log1p(Math.max(0, changed[d] || 0)) / maxLines * (SCALE.length - 1));
        events.push([d / 365 * seconds, // the same per-day delay as city.js's shader
            { note: SCALE[step], velocity: 0.2 + 0.8 * Math.sqrt(c / maxCommits) }]);
    });

    const part = new Tone.Part((time, e) => synth.triggerAttackRelease(e.note, 0.3, time, e.velocity), events).start(0);
    const transport = Tone.getTransport();
    const at = Tone.now() + 0.1;
    transport.start(at);
    // On the frame the first note sounds, the city rebuilds from flat over the same span.
    Tone.getDraw().schedule(() => { try { city.replay(seconds); } catch (e) { } }, at);
    const done = setTimeout(() => { if (session === s) stop(); }, (seconds + 4) * 1000);
    s.cleanup.unshift(() => {
        clearTimeout(done);
        transport.stop();
        transport.cancel();
        Tone.getDraw().cancel();
        part.dispose();
        synth.dispose();
        reverb.dispose();
    });
}

export function stop() {
    const s = session;
    session = null;
    if (!s) return;
    for (const f of s.cleanup) { try { f(); } catch (e) { } }
    if (s.ctx.state !== 'closed') s.ctx.close().catch(() => { });
}
