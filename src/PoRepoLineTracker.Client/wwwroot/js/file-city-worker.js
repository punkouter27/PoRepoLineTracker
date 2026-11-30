// The file city's collapse: a module worker started by js/file-city.js. A shock wave runs out from
// the centre and tips each tower outward on a hinge about its outer foot edge as it passes; the
// angle grows like a falling stick's (faster for short towers) until the tower lies on its side.
// Steps at 60 Hz in real time and posts every frame's poses (x, y, z, qx, qy, qz, qw per tower)
// back to the page, which only draws them. Nothing here touches the DOM or the delete; the page
// never waits on it for more than 2 s. (It used to drive the tallest towers with the Rapier
// physics engine: 4 MB of WASM for one 1.5 s animation.)

const STEP = 1 / 60;

postMessage({ type: 'ready' });

self.onmessage = ({ data }) => {
    if (data.type !== 'collapse') return;
    const t = data.towers, n = t.length / 4;

    const towers = [];
    let maxDist = 1e-3;
    for (let i = 0; i < n; i++) {
        const x = t[i * 4], z = t[i * 4 + 1], h = t[i * 4 + 2], w = t[i * 4 + 3], d = Math.hypot(x, z);
        maxDist = Math.max(maxDist, d);
        // Outward, with a little scatter so the city does not fall like a drawn diagram.
        const a = (d > 1e-3 ? Math.atan2(z, x) : Math.random() * 2 * Math.PI) + (Math.random() - 0.5) * 0.7;
        towers.push({ i, x, z, h, w, d, ox: Math.cos(a), oz: Math.sin(a), kickedAt: -1 });
    }

    const poses = clock => {
        const out = new Float32Array(n * 7);
        for (const tw of towers) {
            const o = tw.i * 7;
            const since = tw.kickedAt < 0 ? 0 : clock - tw.kickedAt;
            const angle = Math.min(Math.PI / 2, 0.5 * (40 / Math.max(tw.h, 0.5)) * since * since);
            const ax = tw.oz, az = -tw.ox, s = Math.sin(angle), c = Math.cos(angle);
            // Centre relative to the hinge (-ox*w/2, h/2, -oz*w/2), rotated by angle about the axis
            // k = (ax, 0, az) (Rodrigues: r c + (k x r) s + k (k.r)(1 - c)); the top swings outward.
            const rx = -tw.ox * tw.w / 2, ry = tw.h / 2, rz = -tw.oz * tw.w / 2;
            const kd = ax * rx + az * rz;
            const cx = rx * c - az * ry * s + ax * kd * (1 - c);
            const cy = ry * c + (az * rx - ax * rz) * s;
            const cz = rz * c + ax * ry * s + az * kd * (1 - c);
            out[o] = tw.x + tw.ox * tw.w / 2 + cx; out[o + 1] = cy; out[o + 2] = tw.z + tw.oz * tw.w / 2 + cz;
            out[o + 3] = ax * Math.sin(angle / 2); out[o + 4] = 0; out[o + 5] = az * Math.sin(angle / 2); out[o + 6] = Math.cos(angle / 2);
        }
        return out;
    };

    const steps = Math.round(data.seconds / STEP);
    const start = performance.now();
    const tick = () => {
        const done = Math.min(steps, Math.floor((performance.now() - start) / 1000 / STEP) + 1);
        const clock = done * STEP;
        for (const tw of towers) {
            if (tw.kickedAt < 0 && clock >= 0.45 * tw.d / maxDist) tw.kickedAt = clock;
        }
        const frame = poses(clock);
        postMessage({ type: 'frame', poses: frame }, [frame.buffer]);
        if (done >= steps) {
            postMessage({ type: 'done' });
            return;
        }
        setTimeout(tick, Math.max(0, start + done * STEP * 1000 - performance.now()));
    };
    tick();
};
