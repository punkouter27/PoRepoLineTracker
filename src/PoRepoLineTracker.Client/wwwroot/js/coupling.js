// Change-coupling graph: files that change in the same commits, pulled together by springs.
// Imported by Features/Repositories/ChangeCouplingCard.razor only.
//
// Layout is Fruchterman-Reingold with a cooling step cap over CSR adjacency (at most 300 nodes,
// so CPU steps take a few milliseconds with no GPU setup or readback). Drawing is canvas 2D.
// Under reduced motion the layout runs to convergence before anything is drawn, then draws once.

const ITERATIONS = 300;
const STEPS_PER_FRAME = 4;
const START_TEMP = 0.1;
const COOLING = Math.pow(0.002 / START_TEMP, 1 / ITERATIONS); // ends at 2% of the start step
const GRAVITY = 1.5;

export function mount(canvas, tip, graphJson, slotsCsv, dotnet) {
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
    let scratch = new Float32Array(2 * n);
    for (let i = 0; i < n; i++) {
        const r = 0.5 * Math.sqrt((i + 0.5) / n), a = i * 2.399963;
        pos[2 * i] = r * Math.cos(a); pos[2 * i + 1] = r * Math.sin(a);
    }

    let temp = START_TEMP, iteration = 0, disposed = false, frame = 0;
    let hovered = -1, selected = -1, colours = readColours();
    const ctx = canvas.getContext('2d');
    const still = window.matchMedia('(prefers-reduced-motion: reduce)').matches;

    function step(count) {
        count = Math.min(count, ITERATIONS - iteration);
        for (let s = 0; s < count; s++) {
            for (let i = 0; i < n; i++) {
                const px = pos[2 * i], py = pos[2 * i + 1];
                let fx = 0, fy = 0;
                for (let j = 0; j < n; j++) {
                    if (j === i) continue;
                    const dx = px - pos[2 * j], dy = py - pos[2 * j + 1];
                    const scale = k * k / Math.max(dx * dx + dy * dy, 1e-6);
                    fx += dx * scale; fy += dy * scale;
                }
                for (let e = offsets[i]; e < offsets[i + 1]; e++) {
                    const dx = pos[2 * nbr[e]] - px, dy = pos[2 * nbr[e] + 1] - py;
                    const scale = Math.hypot(dx, dy) / k * wts[e];
                    fx += dx * scale; fy += dy * scale;
                }
                fx -= px * GRAVITY; fy -= py * GRAVITY;
                const len = Math.hypot(fx, fy);
                const m = len > 0 ? Math.min(len, temp) / len : 0;
                scratch[2 * i] = px + fx * m; scratch[2 * i + 1] = py + fy * m;
            }
            const tmp = pos; pos = scratch; scratch = tmp;
            temp *= COOLING; iteration++;
        }
    }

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
        if (w === 0 || h === 0) return;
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
        for (let i = n - 1; i >= 0; i--) {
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

    if (still) {
        step(ITERATIONS);
        draw();
    } else {
        const tick = () => {
            if (disposed) return;
            step(STEPS_PER_FRAME);
            draw();
            if (!settled()) frame = requestAnimationFrame(tick);
        };
        frame = requestAnimationFrame(tick);
    }

    return {
        select,
        dispose() {
            disposed = true;
            cancelAnimationFrame(frame);
            resize.disconnect();
            scheme.removeEventListener('change', onScheme);
            canvas.removeEventListener('pointermove', onMove);
            canvas.removeEventListener('pointerleave', onLeave);
            canvas.removeEventListener('click', onClick);
        }
    };
}

function inert() { return { select() { }, dispose() { } }; }
