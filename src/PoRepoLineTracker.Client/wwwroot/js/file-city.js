// Repository detail: the repository as a city. One tower per file (the largest 1500), height by
// code lines (square-root scale, so one huge file does not flatten the rest), colour by commits in
// the page's range, cool to hot. Towers are grouped into districts, one per top-level directory,
// each a square-ish block, and the blocks are shelf-packed with streets between them. Imported by
// Features/Repositories/FileCityCard.razor only, so no other page pays for it.
//
// A sibling of city.js (the Insights year view), not a generalisation of it: the same WebGL2
// instanced cubes, damped-spring rise, light, fake AO, Blinn-Phong highlight, fresnel rim and lit
// windows, but each tower also carries a pose (centre + quaternion) so the collapse below can
// drive it, and a footprint so a district's plate is the same mesh.
//
// collapse(): when the repository is deleted, the towers become Rapier rigid bodies and topple
// for about 1.5 s. Physics runs in a Web Worker (file-city-worker.js, Rapier vendored under
// lib/rapier/); this thread only uploads the poses the worker posts back. It resolves false at
// once (and the page deletes without it) under reduced motion, with effects switched off, without
// WebGL2 or Workers, when the city is mostly off screen, or when the worker and its WASM are not
// ready 500 ms after the call. prepare() starts loading the worker early (on the Delete click,
// while the confirmation dialog is open), so the 500 ms is normally spent long before.
//
// Under reduced motion it is a still picture: fully built, no orbit, one frame per change.
// mount() always returns a controller; without WebGL2 every method is a no-op.

const TOWER_VERTEX = `#version 300 es
layout(location=0) in vec3 pos;
layout(location=1) in vec3 nrm;
layout(location=2) in vec4 pose;   // centre x, y, z (y only while physics drives it), height
layout(location=3) in vec4 quat;   // rotation: identity until the collapse
layout(location=4) in vec4 info;   // footprint x, footprint z, heat 0..1 (-1 = district plate), rise delay
uniform mat4 viewProj;
uniform float time, physics, hover;
out vec3 vN, vW, vL, vLN;
out float vFoot, vH, vHeat, vHover, vSeed;
vec3 rot(vec4 q, vec3 v){ return v + 2. * cross(q.xyz, cross(q.xyz, v) + q.w * v); }
void main(){
    float t = max(time - info.w, 0.);
    float rise = physics > .5 ? 1. : (t <= 0. ? 0. : 1. - exp(-5. * t) * cos(10. * t));   // damped spring
    float h = pose.w * rise;
    vec3 centre = physics > .5 ? pose.xyz : vec3(pose.x, h * .5, pose.z);
    vec3 local = vec3(pos.x * info.x, (pos.y - .5) * h, pos.z * info.y);
    vW = centre + rot(quat, local);
    vL = local + vec3(0., h * .5, 0.);
    vN = rot(quat, nrm);
    vLN = nrm;
    vFoot = pos.y;
    vH = pose.w;
    vHeat = info.z;
    vHover = float(gl_InstanceID) == hover ? 1. : 0.;
    vSeed = float(gl_InstanceID);
    gl_Position = viewProj * vec4(vW, 1.);
}`;

const TOWER_FRAGMENT = `#version 300 es
precision highp float;
in vec3 vN, vW, vL, vLN;
in float vFoot, vH, vHeat, vHover, vSeed;
uniform vec3 camPos, cool, warm, hot, plate, glow;
uniform float maxH, fogK, fade;
out vec4 o;
float hash(vec3 p){ return fract(sin(dot(p, vec3(12.9898, 78.233, 37.719))) * 43758.5453); }
void main(){
    vec3 n = normalize(vN);
    bool isPlate = vHeat < 0.;
    float k = clamp(vH / maxH, 0., 1.);
    vec3 base = isPlate ? plate : vHeat < .5 ? mix(cool, warm, vHeat * 2.) : mix(warm, hot, vHeat * 2. - 1.);
    vec3 L = normalize(vec3(-.4, .9, .35));
    vec3 V = normalize(camPos - vW);
    float diffuse = max(dot(n, L), 0.) * .55 + .45;
    float ao = isPlate ? 1. : mix(.35, 1., smoothstep(0., .6, vFoot));
    float spec = pow(max(dot(n, normalize(L + V)), 0.), 48.) * .5;
    float rim = pow(1. - max(dot(n, V), 0.), 3.) * .6;
    vec3 c = base * diffuse * ao + spec + rim * base;
    if (!isPlate && abs(vLN.y) < .5) {
        vec3 cell = floor(vec3(vL.x * 5., vL.y * 3., vL.z * 5.)) + vSeed * 7.31;
        vec2 f = fract(vec2((vL.x + vL.z) * 5., vL.y * 3.));
        float lit = step(.55 - k * .35, hash(cell)) * step(.25, f.x) * step(f.x, .75) * step(.3, f.y) * step(f.y, .7);
        c += lit * vec3(1., .85, .55) * (.3 + .45 * k);
    }
    c += vHover * glow * (.5 + .6 * vFoot);
    float fog = exp(-length(camPos - vW) * fogK);
    float a = (isPlate ? .55 : .94) * fog * fade;
    o = vec4(c * a, a);
}`;

const GROUND_VERTEX = `#version 300 es
uniform mat4 viewProj;
uniform float extent;
out vec2 vXZ;
void main(){
    vec2 corner = vec2(gl_VertexID == 1 || gl_VertexID == 2 || gl_VertexID == 4 ? 1. : -1., gl_VertexID >= 2 && gl_VertexID <= 4 ? 1. : -1.);
    vXZ = corner * extent;
    gl_Position = viewProj * vec4(vXZ.x, 0., vXZ.y, 1.);
}`;

const GROUND_FRAGMENT = `#version 300 es
precision highp float;
in vec2 vXZ;
uniform vec3 cool;
uniform float extent, fade;
out vec4 o;
void main(){
    vec2 g = abs(fract(vXZ * .5 + .5) - .5) / fwidth(vXZ * .5);
    float line = 1. - min(min(g.x, g.y), 1.);
    float fall = exp(-length(vXZ) / extent * 3.);
    float a = (.04 + line * .22) * fall * fade;
    o = vec4(cool * a, a);
}`;

// 36 vertices of a unit cube with its foot on y = 0, interleaved position + normal. All six
// faces: a toppled tower shows its underside.
function cube() {
    const faces = [
        [[1, 0, 0], [[.5, 0, -.5], [.5, 1, -.5], [.5, 1, .5], [.5, 0, .5]]],
        [[-1, 0, 0], [[-.5, 0, .5], [-.5, 1, .5], [-.5, 1, -.5], [-.5, 0, -.5]]],
        [[0, 1, 0], [[-.5, 1, -.5], [-.5, 1, .5], [.5, 1, .5], [.5, 1, -.5]]],
        [[0, -1, 0], [[-.5, 0, .5], [-.5, 0, -.5], [.5, 0, -.5], [.5, 0, .5]]],
        [[0, 0, 1], [[.5, 0, .5], [.5, 1, .5], [-.5, 1, .5], [-.5, 0, .5]]],
        [[0, 0, -1], [[-.5, 0, -.5], [-.5, 1, -.5], [.5, 1, -.5], [.5, 0, -.5]]]
    ];
    const out = [];
    for (const [n, q] of faces) for (const i of [0, 1, 2, 0, 2, 3]) out.push(...q[i], ...n);
    return new Float32Array(out);
}

const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const norm = v => { const l = Math.hypot(...v) || 1; return [v[0] / l, v[1] / l, v[2] / l]; };
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

function perspective(fov, aspect, near, far) {
    const f = 1 / Math.tan(fov / 2), r = 1 / (near - far);
    return [f / aspect, 0, 0, 0, 0, f, 0, 0, 0, 0, (far + near) * r, -1, 0, 0, 2 * far * near * r, 0];
}

function lookAt(eye, at) {
    const z = norm(sub(eye, at)), x = norm(cross([0, 1, 0], z)), y = cross(z, x);
    return [x[0], y[0], z[0], 0, x[1], y[1], z[1], 0, x[2], y[2], z[2], 0, -dot(x, eye), -dot(y, eye), -dot(z, eye), 1];
}

function multiply(a, b) {
    const out = new Array(16);
    for (let c = 0; c < 4; c++) for (let r = 0; r < 4; r++) {
        let s = 0;
        for (let k = 0; k < 4; k++) s += a[k * 4 + r] * b[c * 4 + k];
        out[c * 4 + r] = s;
    }
    return out;
}

function program(gl, vertex, fragment) {
    const p = gl.createProgram();
    for (const [type, source] of [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]]) {
        const s = gl.createShader(type);
        gl.shaderSource(s, source);
        gl.compileShader(s);
        if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s));
        gl.attachShader(p, s);
    }
    gl.linkProgram(p);
    if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(p));
    const u = {};
    const n = gl.getProgramParameter(p, gl.ACTIVE_UNIFORMS);
    for (let i = 0; i < n; i++) { const name = gl.getActiveUniform(p, i).name; u[name] = gl.getUniformLocation(p, name); }
    return { p, u };
}

const GAP = 1.6, WIDTH = 0.78, MAX_H = 12.25;

// Towers on a unit grid, a square-ish block per top-level directory, blocks shelf-packed (tallest
// rows first) into a roughly square city centred on the origin. Returns per-tower x, z, height,
// heat, plus one plate per district.
function layout(paths, lines, churn) {
    const maxLines = lines.reduce((m, v) => Math.max(m, v), 1);
    const maxChurn = churn.reduce((m, v) => Math.max(m, v), 0);
    const groups = new Map();
    paths.forEach((p, i) => {
        const slash = p.indexOf('/');
        const name = slash < 0 ? '/' : p.slice(0, slash);
        if (!groups.has(name)) groups.set(name, []);
        groups.get(name).push(i);
    });
    const districts = [...groups].map(([name, files]) => {
        files.sort((a, b) => lines[b] - lines[a]);
        const cols = Math.ceil(Math.sqrt(files.length));
        return { name, files, cols, rows: Math.ceil(files.length / cols) };
    }).sort((a, b) => b.rows - a.rows || b.files.length - a.files.length);

    const area = districts.reduce((s, d) => s + (d.cols + GAP) * (d.rows + GAP), 0);
    const rowWidth = Math.max(Math.sqrt(area) * 1.15, districts[0].cols);
    let x = 0, z = 0, shelf = 0, width = 0;
    for (const d of districts) {
        if (x > 0 && x + d.cols > rowWidth) { x = 0; z += shelf + GAP; shelf = 0; }
        d.x = x; d.z = z;
        x += d.cols + GAP;
        width = Math.max(width, d.x + d.cols);
        shelf = Math.max(shelf, d.rows);
    }
    const depth = z + shelf, ox = width / 2, oz = depth / 2;

    const towers = new Array(paths.length);
    const plates = [];
    for (const d of districts) {
        d.files.forEach((f, j) => {
            towers[f] = {
                x: d.x + (j % d.cols) + 0.5 - ox,
                z: d.z + Math.floor(j / d.cols) + 0.5 - oz,
                h: 0.25 + (MAX_H - 0.25) * Math.sqrt(lines[f] / maxLines),
                heat: churn[f] > 0 ? 0.15 + 0.85 * Math.sqrt(churn[f] / Math.max(1, maxChurn)) : 0,
                district: d.name
            };
        });
        plates.push({ x: d.x + d.cols / 2 - ox, z: d.z + d.rows / 2 - oz, sx: d.cols + 0.5, sz: d.rows + 0.5 });
    }
    return { towers, plates, districts: districts.length, size: Math.max(width, depth) };
}

// app.css's --series-6, --series-1 and --series-2 (the card's legend draws the same ramp).
const COOL = [0.353, 0.663, 1.0], WARM = [0.831, 0.416, 0.91], HOT = [1.0, 0.478, 0.349], PLATE = [0.45, 0.42, 0.7], GLOW = [1.0, 0.85, 0.45];
const NONE = { prepare: () => { }, collapse: () => Promise.resolve(false), reset: () => { }, dispose: () => { } };

function effectsOff() {
    try { return localStorage.getItem('porepolinetracker:fx') === 'off'; } catch (e) { return false; }
}

// paths: newline-joined (a path cannot hold a newline in any repository this app counts);
// lines, churn: comma-joined, one per path. tip: the element the hover tooltip is written into.
export function mount(canvas, paths, lines, churn, tip) {
    if (!canvas) return NONE;
    const still = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    const gl = canvas.getContext('webgl2', { premultipliedAlpha: true, antialias: true });
    if (!gl) return NONE;

    try {
        const names = (paths || '').split('\n');
        const lineCounts = (lines || '').split(',').map(Number);
        const commits = (churn || '').split(',').map(Number);
        if (!names.length || !names[0]) return NONE;
        const city = layout(names, lineCounts, commits);
        const n = names.length, total = n + city.plates.length;

        // Per instance: pose (centre xyz, height), quaternion, info (footprint x, z, heat, delay).
        const maxDist = city.towers.reduce((m, t) => Math.max(m, Math.hypot(t.x, t.z)), 1);
        const poses = new Float32Array(total * 8);
        const info = new Float32Array(total * 4);
        city.towers.forEach((t, i) => {
            poses.set([t.x, t.h / 2, t.z, t.h, 0, 0, 0, 1], i * 8);
            info.set([WIDTH, WIDTH, t.heat, 0.1 + 1.1 * Math.hypot(t.x, t.z) / maxDist], i * 4);
        });
        city.plates.forEach((p, j) => {
            poses.set([p.x, 0.03, p.z, 0.06, 0, 0, 0, 1], (n + j) * 8);
            info.set([p.sx, p.sz, -1, 0], (n + j) * 4);
        });
        const restPoses = poses.slice();

        const tower = program(gl, TOWER_VERTEX, TOWER_FRAGMENT);
        const ground = program(gl, GROUND_VERTEX, GROUND_FRAGMENT);

        const vao = gl.createVertexArray();
        gl.bindVertexArray(vao);
        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
        gl.bufferData(gl.ARRAY_BUFFER, cube(), gl.STATIC_DRAW);
        gl.enableVertexAttribArray(0);
        gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 24, 0);
        gl.enableVertexAttribArray(1);
        gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 24, 12);
        const poseBuffer = gl.createBuffer();
        gl.bindBuffer(gl.ARRAY_BUFFER, poseBuffer);
        gl.bufferData(gl.ARRAY_BUFFER, poses, gl.DYNAMIC_DRAW);
        gl.enableVertexAttribArray(2);
        gl.vertexAttribPointer(2, 4, gl.FLOAT, false, 32, 0);
        gl.vertexAttribDivisor(2, 1);
        gl.enableVertexAttribArray(3);
        gl.vertexAttribPointer(3, 4, gl.FLOAT, false, 32, 16);
        gl.vertexAttribDivisor(3, 1);
        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
        gl.bufferData(gl.ARRAY_BUFFER, info, gl.STATIC_DRAW);
        gl.enableVertexAttribArray(4);
        gl.vertexAttribPointer(4, 4, gl.FLOAT, false, 0, 0);
        gl.vertexAttribDivisor(4, 1);
        gl.bindVertexArray(null);

        gl.enable(gl.BLEND);
        gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);

        const dist = city.size * 0.9 + 10, extent = city.size * 0.8 + 16, fov = 0.75;
        let az = -0.7, start = performance.now(), last = start, frame = 0, disposed = false;
        let hover = -1, visible = true, physics = false, collapseStart = 0, posesDirty = false;
        let eye = [0, 0, 0], target = [0, 0, 0];

        const resize = () => {
            const dpr = Math.min(window.devicePixelRatio || 1, 2);
            canvas.width = Math.max(1, Math.round(canvas.clientWidth * dpr));
            canvas.height = Math.max(1, Math.round(canvas.clientHeight * dpr));
            gl.viewport(0, 0, canvas.width, canvas.height);
        };
        const observer = new ResizeObserver(() => { resize(); redraw(); });
        observer.observe(canvas);
        resize();
        // Off screen (scrolled past, or the tab hidden) the loop idles instead of drawing 1500 towers a frame.
        const seen = new IntersectionObserver(entries => { visible = entries[entries.length - 1].isIntersecting; if (visible) redraw(); });
        seen.observe(canvas);

        let controller = null;
        const draw = now => {
            frame = 0;
            if (disposed) return;
            if (!canvas.isConnected) { controller.dispose(); return; }
            const animating = !still || physics;
            if (animating && visible) frame = requestAnimationFrame(draw);
            if (document.hidden || !visible) return;
            const dt = Math.min(0.05, (now - last) / 1000);
            last = now;
            const t = still ? 100 : (now - start) / 1000;
            if (!still && hover < 0 && !physics) az += dt * 0.06;

            target = [0, MAX_H * 0.05, 0];
            const el = 0.62, aspect = canvas.width / canvas.height;
            // Back off on a narrow canvas (a phone) so the whole city still fits across.
            const d = Math.max(dist, city.size * 0.75 / (Math.tan(fov / 2) * aspect));
            eye = [Math.sin(az) * Math.cos(el) * d, target[1] + Math.sin(el) * d, Math.cos(az) * Math.cos(el) * d];
            const viewProj = multiply(perspective(fov, aspect, 0.5, d * 4), lookAt(eye, target));
            const fade = physics ? 1 - Math.min(1, Math.max(0, ((now - collapseStart) / 1000 - 1.05) / 0.45)) : 1;

            if (posesDirty) {
                gl.bindBuffer(gl.ARRAY_BUFFER, poseBuffer);
                gl.bufferSubData(gl.ARRAY_BUFFER, 0, poses);
                posesDirty = false;
            }

            gl.clearColor(0, 0, 0, 0);
            gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);

            gl.disable(gl.DEPTH_TEST);
            gl.useProgram(ground.p);
            gl.uniformMatrix4fv(ground.u.viewProj, false, viewProj);
            gl.uniform3fv(ground.u.cool, COOL);
            gl.uniform1f(ground.u.extent, extent);
            gl.uniform1f(ground.u.fade, fade);
            gl.drawArrays(gl.TRIANGLES, 0, 6);

            gl.enable(gl.DEPTH_TEST);
            gl.useProgram(tower.p);
            gl.uniformMatrix4fv(tower.u.viewProj, false, viewProj);
            gl.uniform1f(tower.u.time, t);
            gl.uniform1f(tower.u.physics, physics ? 1 : 0);
            gl.uniform1f(tower.u.hover, hover);
            gl.uniform1f(tower.u.maxH, MAX_H);
            gl.uniform1f(tower.u.fogK, 0.3 / d);   // light fog: heavier washed the towers out on the light-mode card
            gl.uniform1f(tower.u.fade, fade);
            gl.uniform3fv(tower.u.camPos, eye);
            gl.uniform3fv(tower.u.cool, COOL);
            gl.uniform3fv(tower.u.warm, WARM);
            gl.uniform3fv(tower.u.hot, HOT);
            gl.uniform3fv(tower.u.plate, PLATE);
            gl.uniform3fv(tower.u.glow, GLOW);
            gl.bindVertexArray(vao);
            gl.drawArraysInstanced(gl.TRIANGLES, 0, 36, total);
            gl.bindVertexArray(null);
        };
        const redraw = () => { if (!frame && !disposed) frame = requestAnimationFrame(draw); };
        const onVisibility = () => { if (!document.hidden) redraw(); };
        document.addEventListener('visibilitychange', onVisibility);
        redraw();

        // Hover: a ray from the camera through the pointer, tested against every tower's box
        // (1500 slab tests, well under a millisecond). The nearest hit lights up and fills the tip.
        const pick = (px, py) => {
            const w = canvas.clientWidth, h = canvas.clientHeight;
            if (!w || !h) return -1;
            const f = norm(sub(target, eye)), r = norm(cross(f, [0, 1, 0])), u = cross(r, f);
            const th = Math.tan(fov / 2), sx = (px / w * 2 - 1) * th * w / h, sy = (1 - py / h * 2) * th;
            const d = [f[0] + r[0] * sx + u[0] * sy, f[1] + r[1] * sx + u[1] * sy, f[2] + r[2] * sx + u[2] * sy];
            let best = -1, bestT = Infinity;
            const hw = WIDTH / 2;
            city.towers.forEach((tw, i) => {
                let t0 = 0, t1 = bestT;
                const lo = [tw.x - hw, 0, tw.z - hw], hi = [tw.x + hw, tw.h, tw.z + hw];
                for (let a = 0; a < 3; a++) {
                    if (Math.abs(d[a]) < 1e-9) { if (eye[a] < lo[a] || eye[a] > hi[a]) return; continue; }
                    let ta = (lo[a] - eye[a]) / d[a], tb = (hi[a] - eye[a]) / d[a];
                    if (ta > tb) [ta, tb] = [tb, ta];
                    t0 = Math.max(t0, ta); t1 = Math.min(t1, tb);
                    if (t0 > t1) return;
                }
                best = i; bestT = t0;
            });
            return best;
        };
        const showTip = (i, px, py) => {
            if (!tip) return;
            if (i < 0) { tip.hidden = true; return; }
            tip.replaceChildren();
            const path = document.createElement('strong');
            path.textContent = names[i];
            const meta = document.createElement('span');
            const c = commits[i];
            meta.textContent = `${lineCounts[i].toLocaleString()} lines · ${c.toLocaleString()} commit${c === 1 ? '' : 's'} in range`;
            tip.append(path, meta);
            tip.hidden = false;
            const left = Math.min(px + 14, canvas.clientWidth - tip.offsetWidth - 4);
            tip.style.left = `${Math.max(4, left)}px`;
            tip.style.top = `${Math.max(4, py - tip.offsetHeight - 10)}px`;
        };
        const onPointer = e => {
            if (physics) return;
            const rect = canvas.getBoundingClientRect();
            const px = e.clientX - rect.left, py = e.clientY - rect.top;
            const i = pick(px, py);
            if (i !== hover) { hover = i; redraw(); }
            showTip(i, px, py);
        };
        const onLeave = () => { hover = -1; showTip(-1); redraw(); };
        canvas.addEventListener('pointermove', onPointer);
        canvas.addEventListener('pointerdown', onPointer);
        canvas.addEventListener('pointerleave', onLeave);

        // The collapse's worker: started by prepare() or collapse(), whichever comes first, and
        // reused; ready settles once Rapier's WASM is instantiated (or the worker failed).
        let worker = null, ready = null, onWorker = null;
        const startWorker = () => {
            if (ready) return ready;
            ready = new Promise((resolve, reject) => {
                worker = new Worker(new URL('./file-city-worker.js', import.meta.url), { type: 'module' });
                worker.onmessage = e => {
                    if (e.data.type === 'ready') resolve();
                    else if (e.data.type === 'error') reject(new Error(e.data.message));
                    else if (onWorker) onWorker(e.data);
                };
                worker.onerror = e => { e.preventDefault(); reject(new Error(e.message || 'worker failed')); };
            });
            ready.catch(() => { });
            return ready;
        };
        const canCollapse = () => {
            if (still || effectsOff() || disposed || physics || typeof Worker === 'undefined') return false;
            if (!canvas.isConnected || document.hidden) return false;
            const r = canvas.getBoundingClientRect();
            const shown = Math.max(0, Math.min(r.bottom, window.innerHeight) - Math.max(r.top, 0)) * Math.max(0, Math.min(r.right, window.innerWidth) - Math.max(r.left, 0));
            return r.width > 0 && r.height > 0 && shown / (r.width * r.height) >= 0.25;
        };

        return controller = {
            prepare() {
                if (still || effectsOff() || typeof Worker === 'undefined') return;
                try { startWorker(); } catch (e) { ready = Promise.reject(e); ready.catch(() => { }); }
            },
            // Resolves true when the collapse has played (about 1.5 s), false when it did not start.
            async collapse() {
                if (!canCollapse()) return false;
                try {
                    await Promise.race([startWorker(), new Promise((_, reject) => setTimeout(() => reject(new Error('slow')), 500))]);
                } catch (e) {
                    return false;
                }
                if (!canCollapse()) return false;
                hover = -1; showTip(-1);
                const towers = new Float32Array(n * 4);
                city.towers.forEach((t, i) => towers.set([t.x, t.z, t.h, WIDTH], i * 4));
                physics = true;
                collapseStart = performance.now();
                redraw();
                return new Promise(resolve => {
                    const finish = () => { onWorker = null; clearTimeout(guard); resolve(true); };
                    const guard = setTimeout(finish, 2000);   // a stalled worker never holds the delete
                    onWorker = msg => {
                        if (msg.type === 'frame') {
                            const p = msg.poses;
                            for (let i = 0; i < n; i++) {
                                poses.set(p.subarray(i * 7, i * 7 + 3), i * 8);
                                poses.set(p.subarray(i * 7 + 3, i * 7 + 7), i * 8 + 4);
                            }
                            posesDirty = true;
                        } else if (msg.type === 'done') finish();
                    };
                    worker.postMessage({ type: 'collapse', towers, seconds: 1.5 }, [towers.buffer]);
                });
            },
            // The delete failed after the collapse: rebuild the city with its rise.
            reset() {
                if (disposed) return;
                onWorker = null;
                physics = false;
                poses.set(restPoses);
                posesDirty = true;
                start = performance.now();
                redraw();
            },
            dispose() {
                if (disposed) return;
                disposed = true;
                cancelAnimationFrame(frame);
                observer.disconnect();
                seen.disconnect();
                document.removeEventListener('visibilitychange', onVisibility);
                canvas.removeEventListener('pointermove', onPointer);
                canvas.removeEventListener('pointerdown', onPointer);
                canvas.removeEventListener('pointerleave', onLeave);
                if (worker) worker.terminate();
                const lose = gl.getExtension('WEBGL_lose_context');
                if (lose) lose.loseContext();
            }
        };
    } catch (e) {
        return NONE;
    }
}
