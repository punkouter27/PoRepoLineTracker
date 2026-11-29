// Change-coupling graph: files that change in the same commits, pulled together by springs.
// Imported by Features/Repositories/ChangeCouplingCard.razor only.
//
// Layout is Fruchterman-Reingold with a cooling step cap: every node repels every other (k²/d),
// each edge pulls its ends together (d²/k, scaled by coupling weight), and a weak pull to the
// origin keeps disconnected clusters on screen. One iteration per compute dispatch in WGSL when
// navigator.gpu is there (positions ping-pong between two storage buffers; adjacency is CSR),
// otherwise the SAME arithmetic in a JS loop. Drawing is canvas 2D either way: positions are read
// back each frame anyway for hover hit-testing, so a GPU render pass would buy nothing.
//
// Under reduced motion the layout runs to convergence before anything is drawn, then draws once.
// mount() always returns a controller. A failed adapter, a lost device or a rejected readback
// drops to the CPU path from the last positions it has; nothing here throws into Blazor.

const ITERATIONS = 300;
const STEPS_PER_FRAME = 4;
const START_TEMP = 0.1;
const COOLING = Math.pow(0.002 / START_TEMP, 1 / ITERATIONS); // ends at 2% of the start step
const GRAVITY = 1.5;

const SHADER = /* wgsl */ `
struct Params { n: u32, k: f32, temp: f32, gravity: f32 };
@group(0) @binding(0) var<uniform> p: Params;
@group(0) @binding(1) var<storage, read> posIn: array<vec2f>;
@group(0) @binding(2) var<storage, read_write> posOut: array<vec2f>;
@group(0) @binding(3) var<storage, read> offsets: array<u32>;
@group(0) @binding(4) var<storage, read> nbr: array<u32>;
@group(0) @binding(5) var<storage, read> wts: array<f32>;

@compute @workgroup_size(64)
fn main(@builtin(global_invocation_id) id: vec3u) {
    let i = id.x;
    if (i >= p.n) { return; }
    let pi = posIn[i];
    var f = vec2f(0.0);
    for (var j = 0u; j < p.n; j++) {
        if (j == i) { continue; }
        let d = pi - posIn[j];
        f += d * (p.k * p.k / max(dot(d, d), 1e-6));
    }
    for (var e = offsets[i]; e < offsets[i + 1u]; e++) {
        let d = posIn[nbr[e]] - pi;
        f += d * (length(d) / p.k) * wts[e];
    }
    f -= pi * p.gravity;
    let len = length(f);
    posOut[i] = select(pi, pi + f / len * min(len, p.temp), len > 0.0);
}`;

export async function mount(canvas, tip, graphJson, slotsCsv, dotnet) {
    let graph;
    try { graph = JSON.parse(graphJson); } catch { return inert(); }
    const nodes = graph.nodes ?? [], edges = graph.edges ?? [];
    const n = nodes.length;
    if (!canvas || n === 0) return inert();

    const slots = slotsCsv.split(',').map(Number);
    const maxChanges = Math.max(1, ...nodes.map(x => x.changes));
    const maxWeight = Math.max(1, ...edges.map(e => e.weight));
    const k = 1 / Math.sqrt(n);

    // CSR adjacency, both directions; weights as 0..1 so the heaviest link has a unit spring.
    const degree = new Uint32Array(n);
    for (const e of edges) { degree[e.source]++; degree[e.target]++; }
    const offsets = new Uint32Array(n + 1);
    for (let i = 0; i < n; i++) offsets[i + 1] = offsets[i] + degree[i];
    const nbr = new Uint32Array(Math.max(1, offsets[n]));
    const wts = new Float32Array(Math.max(1, offsets[n]));
    const fill = offsets.slice(0, n);
    const coupling = new Array(n).fill(0);
    for (const e of edges) {
        const w = Math.sqrt(e.weight / maxWeight);
        nbr[fill[e.source]] = e.target; wts[fill[e.source]++] = w;
        nbr[fill[e.target]] = e.source; wts[fill[e.target]++] = w;
        coupling[e.source] += e.weight; coupling[e.target] += e.weight;
    }

    // Golden-angle spiral, busiest files (index 0) at the centre: deterministic, no symmetry to break.
    let pos = new Float32Array(2 * n);
    for (let i = 0; i < n; i++) {
        const r = 0.5 * Math.sqrt((i + 0.5) / n), a = i * 2.399963;
        pos[2 * i] = r * Math.cos(a); pos[2 * i + 1] = r * Math.sin(a);
    }

    let temp = START_TEMP, iteration = 0, disposed = false, frame = 0;
    let hovered = -1, selected = -1, colours = readColours();
    const ctx = canvas.getContext('2d');
    const still = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    let gpu = await initGpu().catch(() => null);

    // ── Layout ─────────────────────────────────────────────────────────────────────────────
    function cpuStep() {
        const out = new Float32Array(2 * n);
        for (let i = 0; i < n; i++) {
            const px = pos[2 * i], py = pos[2 * i + 1];
            let fx = 0, fy = 0;
            for (let j = 0; j < n; j++) {
                if (j === i) continue;
                const dx = px - pos[2 * j], dy = py - pos[2 * j + 1];
                const s = k * k / Math.max(dx * dx + dy * dy, 1e-6);
                fx += dx * s; fy += dy * s;
            }
            for (let e = offsets[i]; e < offsets[i + 1]; e++) {
                const dx = pos[2 * nbr[e]] - px, dy = pos[2 * nbr[e] + 1] - py;
                const s = Math.hypot(dx, dy) / k * wts[e];
                fx += dx * s; fy += dy * s;
            }
            fx -= px * GRAVITY; fy -= py * GRAVITY;
            const len = Math.hypot(fx, fy);
            const m = len > 0 ? Math.min(len, temp) / len : 0;
            out[2 * i] = px + fx * m; out[2 * i + 1] = py + fy * m;
        }
        pos = out;
    }

    async function initGpu() {
        if (!navigator.gpu) return null;
        const adapter = await navigator.gpu.requestAdapter();
        if (!adapter) return null;
        const device = await adapter.requestDevice();
        const S = GPUBufferUsage.STORAGE, D = GPUBufferUsage.COPY_DST, C = GPUBufferUsage.COPY_SRC;
        const buffer = (data, usage) => {
            const b = device.createBuffer({ size: Math.max(16, data.byteLength), usage: usage | D });
            device.queue.writeBuffer(b, 0, data);
            return b;
        };
        const params = device.createBuffer({ size: 16, usage: GPUBufferUsage.UNIFORM | D });
        const posBuffers = [buffer(pos, S | C), buffer(pos, S | C)];
        const csr = [buffer(offsets, S), buffer(nbr, S), buffer(wts, S)];
        const readback = device.createBuffer({ size: pos.byteLength, usage: GPUBufferUsage.MAP_READ | D });
        const pipeline = device.createComputePipeline({
            layout: 'auto',
            compute: { module: device.createShaderModule({ code: SHADER }), entryPoint: 'main' }
        });
        const bind = (from, to) => device.createBindGroup({
            layout: pipeline.getBindGroupLayout(0),
            entries: [params, posBuffers[from], posBuffers[to], ...csr].map((b, i) => ({ binding: i, resource: { buffer: b } }))
        });
        const state = { device, params, posBuffers, readback, pipeline, groups: [bind(0, 1), bind(1, 0)], current: 0 };
        device.lost.then(() => { if (!disposed && gpu === state) gpu = null; });
        return state;
    }

    /** Runs `count` iterations on the GPU, then reads the positions back into `pos`. */
    async function gpuSteps(count) {
        const g = gpu;
        const header = new ArrayBuffer(16);
        for (let s = 0; s < count; s++) {
            new Uint32Array(header, 0, 1)[0] = n;
            new Float32Array(header, 4, 3).set([k, temp, GRAVITY]);
            // writeBuffer is ordered with submit on the queue timeline, so each dispatch sees its own temperature.
            g.device.queue.writeBuffer(g.params, 0, header);
            const encoder = g.device.createCommandEncoder();
            const pass = encoder.beginComputePass();
            pass.setPipeline(g.pipeline);
            pass.setBindGroup(0, g.groups[g.current]);
            pass.dispatchWorkgroups(Math.ceil(n / 64));
            pass.end();
            g.device.queue.submit([encoder.finish()]);
            g.current ^= 1;
            temp *= COOLING; iteration++;
        }
        const encoder = g.device.createCommandEncoder();
        encoder.copyBufferToBuffer(g.posBuffers[g.current], 0, g.readback, 0, pos.byteLength);
        g.device.queue.submit([encoder.finish()]);
        await g.readback.mapAsync(GPUMapMode.READ);
        pos = new Float32Array(g.readback.getMappedRange().slice(0));
        g.readback.unmap();
    }

    async function step(count) {
        count = Math.min(count, ITERATIONS - iteration);
        if (count <= 0) return;
        if (gpu) {
            try { await gpuSteps(count); return; }
            catch { gpu = null; } // device lost mid-run: carry on from the last readback
        }
        for (let s = 0; s < count && iteration < ITERATIONS; s++) { cpuStep(); temp *= COOLING; iteration++; }
    }

    // ── Drawing ────────────────────────────────────────────────────────────────────────────
    function readColours() {
        const css = getComputedStyle(canvas);
        const v = name => css.getPropertyValue(name).trim();
        return {
            slots: Array.from({ length: 9 }, (_, i) => v(`--cc-${i}`) || '#888'),
            edge: v('--cc-edge') || '#888', surface: v('--cc-surface') || '#fff',
            accent: v('--cc-accent') || '#4f46e5', text: v('--cc-text') || '#111'
        };
    }

    let view = { scale: 1, ox: 0, oy: 0 };
    const radius = i => 3 + 7 * Math.sqrt(nodes[i].changes / maxChanges);

    function fitView(w, h) {
        let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
        for (let i = 0; i < n; i++) {
            minX = Math.min(minX, pos[2 * i]); maxX = Math.max(maxX, pos[2 * i]);
            minY = Math.min(minY, pos[2 * i + 1]); maxY = Math.max(maxY, pos[2 * i + 1]);
        }
        const pad = 16;
        const scale = Math.min((w - 2 * pad) / Math.max(maxX - minX, 1e-3), (h - 2 * pad) / Math.max(maxY - minY, 1e-3));
        view = { scale, ox: w / 2 - scale * (minX + maxX) / 2, oy: h / 2 - scale * (minY + maxY) / 2 };
    }
    const sx = i => view.ox + view.scale * pos[2 * i];
    const sy = i => view.oy + view.scale * pos[2 * i + 1];

    function neighbourSet(i) {
        const set = new Set([i]);
        if (i >= 0) for (let e = offsets[i]; e < offsets[i + 1]; e++) set.add(nbr[e]);
        return set;
    }

    function draw() {
        const dpr = window.devicePixelRatio || 1;
        const w = canvas.clientWidth, h = canvas.clientHeight;
        if (w === 0 || h === 0) return; // hidden tab: the resize observer draws when it shows
        if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
            canvas.width = Math.round(w * dpr); canvas.height = Math.round(h * dpr);
        }
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        ctx.clearRect(0, 0, w, h);
        fitView(w, h);

        const focus = selected >= 0 ? neighbourSet(selected) : null;
        for (const e of edges) {
            const t = Math.sqrt(e.weight / maxWeight);
            const lit = focus && (e.source === selected || e.target === selected);
            ctx.globalAlpha = focus ? (lit ? 0.85 : 0.04) : 0.08 + 0.45 * t;
            ctx.strokeStyle = lit ? colours.accent : colours.edge;
            ctx.lineWidth = lit ? 1 + 2.5 * t : 0.5 + 1.5 * t;
            ctx.beginPath(); ctx.moveTo(sx(e.source), sy(e.source)); ctx.lineTo(sx(e.target), sy(e.target)); ctx.stroke();
        }

        ctx.lineWidth = 1.5;
        ctx.strokeStyle = colours.surface;
        for (let i = n - 1; i >= 0; i--) { // smallest last-ranked first, so busy files sit on top
            ctx.globalAlpha = focus && !focus.has(i) ? 0.2 : 1;
            ctx.fillStyle = colours.slots[slots[i]] ?? colours.slots[8];
            ctx.beginPath(); ctx.arc(sx(i), sy(i), radius(i), 0, 2 * Math.PI); ctx.fill(); ctx.stroke();
        }
        ctx.globalAlpha = 1;

        for (const i of [selected, hovered]) {
            if (i < 0) continue;
            ctx.strokeStyle = colours.accent; ctx.lineWidth = 2.5;
            ctx.beginPath(); ctx.arc(sx(i), sy(i), radius(i) + 3, 0, 2 * Math.PI); ctx.stroke();
        }
        if (selected >= 0) {
            ctx.font = '600 12px Inter, system-ui, sans-serif';
            ctx.fillStyle = colours.text;
            ctx.textAlign = sx(selected) > w * 0.7 ? 'right' : 'left';
            const dx = ctx.textAlign === 'right' ? -radius(selected) - 6 : radius(selected) + 6;
            const path = nodes[selected].path;
            ctx.fillText(path.slice(path.lastIndexOf('/') + 1), sx(selected) + dx, sy(selected) + 4);
        }
    }

    // ── Interaction ────────────────────────────────────────────────────────────────────────
    function hit(event) {
        const rect = canvas.getBoundingClientRect();
        const x = event.clientX - rect.left, y = event.clientY - rect.top;
        let best = -1, bestD = Infinity;
        for (let i = 0; i < n; i++) {
            const d = Math.hypot(sx(i) - x, sy(i) - y);
            if (d <= radius(i) + 5 && d < bestD) { best = i; bestD = d; }
        }
        return { best, x, y };
    }

    function onMove(event) {
        const { best, x, y } = hit(event);
        if (tip) {
            if (best >= 0) {
                const links = offsets[best + 1] - offsets[best];
                tip.textContent = `${nodes[best].path}\n${nodes[best].changes} changes · coupled to ${links} file${links === 1 ? '' : 's'} (${coupling[best]} co-changes)`;
                tip.style.left = `${x + 12}px`; tip.style.top = `${y + 12}px`;
                tip.hidden = false;
            } else tip.hidden = true;
        }
        canvas.style.cursor = best >= 0 ? 'pointer' : 'default';
        if (best !== hovered) { hovered = best; if (settled()) draw(); }
    }

    function onLeave() { if (tip) tip.hidden = true; if (hovered >= 0) { hovered = -1; if (settled()) draw(); } }

    function onClick(event) {
        const { best } = hit(event);
        select(best);
        dotnet?.invokeMethodAsync('OnNodeSelected', best).catch(() => { });
    }

    function select(i) { selected = Number.isInteger(i) && i >= 0 && i < n ? i : -1; if (settled()) draw(); }

    const settled = () => iteration >= ITERATIONS;

    canvas.addEventListener('pointermove', onMove);
    canvas.addEventListener('pointerleave', onLeave);
    canvas.addEventListener('click', onClick);
    const resize = new ResizeObserver(() => { if (settled()) draw(); });
    resize.observe(canvas);
    const scheme = window.matchMedia('(prefers-color-scheme: dark)');
    const onScheme = () => { colours = readColours(); if (settled()) draw(); };
    scheme.addEventListener('change', onScheme);

    // ── Run ────────────────────────────────────────────────────────────────────────────────
    const engine = () => gpu ? 'WebGPU' : 'CPU';
    if (still) {
        try { await step(ITERATIONS); } catch { /* the positions it reached are still drawable */ }
        iteration = ITERATIONS;
        draw();
    } else {
        const tick = async () => {
            if (disposed) return;
            try { await step(STEPS_PER_FRAME); } catch { iteration = ITERATIONS; }
            if (disposed) return;
            draw();
            if (!settled()) frame = requestAnimationFrame(tick);
        };
        frame = requestAnimationFrame(tick);
    }

    return {
        engine,
        select,
        dispose() {
            disposed = true;
            cancelAnimationFrame(frame);
            resize.disconnect();
            scheme.removeEventListener('change', onScheme);
            canvas.removeEventListener('pointermove', onMove);
            canvas.removeEventListener('pointerleave', onLeave);
            canvas.removeEventListener('click', onClick);
            try { gpu?.device.destroy(); } catch { }
            gpu = null;
        }
    };
}

function inert() { return { engine: () => 'none', select() { }, dispose() { } }; }
