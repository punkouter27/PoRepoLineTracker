// The file city's collapse, as physics: a module worker started by js/file-city.js. The tallest
// towers become Rapier boxes standing on a fixed ground; a shock wave runs out from the centre and
// tips each tower outward as it passes, and the neighbours do the rest. Steps at 60 Hz in real
// time and posts every frame's poses (x, y, z, qx, qy, qz, qw per tower) back to the page, which
// only draws them. Nothing here touches the DOM or the delete; the page never waits on it for
// more than 2 s.
//
// ponytail: only the tallest MAX_BODIES towers are rigid bodies. 1500 boxes in contact measured
// 50-70 ms a step (Node 22, Rapier 0.21), 400 about 9 ms; the short towers, which hide behind the
// tall ones anyway, tip over on a scripted hinge instead. Raise it when Rapier gets faster.
//
// Rapier: @dimforge/rapier3d-compat 0.21.0 (Apache-2.0, lib/rapier/LICENSE), dist/rapier.mjs
// copied unmodified from https://registry.npmjs.org/@dimforge/rapier3d-compat/-/rapier3d-compat-0.21.0.tgz
// (sha512-tCl1HPGwOhn5aCQbgqWbOH+Nx/5fnr3IPAnzQuR7zIhC/raqi2yxC6LhvZqjdI2El5hQgY5RDAwDrAjAi2FdPA==).
// The compat build carries its WASM inline as base64, so there is no second fetch; compiling it
// needs CSP 'wasm-unsafe-eval', which production's script-src has. .mjs on purpose: the service
// worker precaches *.js, and 4 MB of physics is fetched only when someone deletes a repository.

import * as RAPIER from '../lib/rapier/rapier.mjs';

const STEP = 1 / 60, MAX_BODIES = 400, GRAVITY = -30;   // heavy gravity: a 12-unit tower falls inside 1.5 s

// Ready once the WASM is instantiated and warmed: the first step of a fresh module took ~200 ms
// (tier-up), which would have frozen the collapse's first frame. A throwaway world eats it here,
// on the Delete click, instead.
const ready = RAPIER.init().then(() => {
    const w = new RAPIER.World({ x: 0, y: GRAVITY, z: 0 });
    w.createCollider(RAPIER.ColliderDesc.cuboid(50, 0.5, 50).setTranslation(0, -0.5, 0));
    for (let i = 0; i < 64; i++) {
        const b = w.createRigidBody(RAPIER.RigidBodyDesc.dynamic().setTranslation(i % 8, 1, Math.floor(i / 8)));
        w.createCollider(RAPIER.ColliderDesc.cuboid(0.4, 1, 0.4), b);
    }
    for (let s = 0; s < 4; s++) w.step();
    w.free();
});
ready.then(() => postMessage({ type: 'ready' }), e => postMessage({ type: 'error', message: String(e) }));

self.onmessage = async ({ data }) => {
    if (data.type !== 'collapse') return;
    await ready;
    const t = data.towers, n = t.length / 4;
    const world = new RAPIER.World({ x: 0, y: GRAVITY, z: 0 });
    world.timestep = STEP;
    world.numSolverIterations = 2;
    world.createCollider(RAPIER.ColliderDesc.cuboid(2000, 0.5, 2000).setTranslation(0, -0.5, 0).setFriction(0.9));

    const towers = [];
    let maxDist = 1e-3;
    for (let i = 0; i < n; i++) {
        const x = t[i * 4], z = t[i * 4 + 1], h = t[i * 4 + 2], w = t[i * 4 + 3], d = Math.hypot(x, z);
        maxDist = Math.max(maxDist, d);
        // Outward, with a little scatter so the city does not fall like a drawn diagram.
        const a = (d > 1e-3 ? Math.atan2(z, x) : Math.random() * 2 * Math.PI) + (Math.random() - 0.5) * 0.7;
        towers.push({ i, x, z, h, w, d, ox: Math.cos(a), oz: Math.sin(a), body: null, kickedAt: -1 });
    }
    for (const tw of [...towers].sort((a, b) => b.h - a.h).slice(0, MAX_BODIES)) {
        tw.body = world.createRigidBody(RAPIER.RigidBodyDesc.dynamic().setTranslation(tw.x, tw.h / 2, tw.z));
        world.createCollider(RAPIER.ColliderDesc.cuboid(tw.w / 2, tw.h / 2, tw.w / 2).setFriction(0.6).setRestitution(0.05), tw.body);
    }

    const poses = () => {
        const out = new Float32Array(n * 7);
        for (const tw of towers) {
            const o = tw.i * 7;
            if (tw.body) {
                const p = tw.body.translation(), q = tw.body.rotation();
                out[o] = p.x; out[o + 1] = p.y; out[o + 2] = p.z;
                out[o + 3] = q.x; out[o + 4] = q.y; out[o + 5] = q.z; out[o + 6] = q.w;
                continue;
            }
            // Scripted hinge about the outer foot edge: angle grows like a falling stick's,
            // faster for short towers, and stops lying on its side.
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
    let done = 0, clock = 0;
    const tick = () => {
        const due = Math.min(steps, Math.floor((performance.now() - start) / 1000 / STEP) + 1);
        // At most three steps per tick: a slow machine plays the collapse slower rather than
        // spiralling, and the page's 2 s guard ends it either way.
        for (let s = 0; done < due && s < 3; s++, done++) {
            clock = done * STEP;
            for (const tw of towers) {
                if (tw.kickedAt >= 0 || clock < 0.45 * tw.d / maxDist) continue;
                tw.kickedAt = clock;
                if (!tw.body) continue;
                const push = 1.5 + Math.random() * 2.5, spin = (1.2 + Math.random() * 1.6) * Math.min(1, 6 / tw.h + 0.4);
                tw.body.setLinvel({ x: tw.ox * push, y: 1 + Math.random(), z: tw.oz * push }, true);
                // Spin about the horizontal axis at right angles to "outward", so the top swings out.
                tw.body.setAngvel({ x: tw.oz * spin, y: (Math.random() - 0.5) * 0.8, z: -tw.ox * spin }, true);
            }
            world.step();
        }
        const frame = poses();
        postMessage({ type: 'frame', poses: frame }, [frame.buffer]);
        if (done >= steps) {
            world.free();
            postMessage({ type: 'done' });
            return;
        }
        setTimeout(tick, Math.max(0, start + done * STEP * 1000 - performance.now()));
    };
    tick();
};
