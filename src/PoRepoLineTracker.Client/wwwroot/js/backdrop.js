// Animated background: one fixed canvas behind the app shell, drawn with WebGPU where the browser
// has it and WebGL2 otherwise.
//
// WebGPU adds three passes the WebGL2 path does not have: a signed bloom (the aurora's departure
// from the page colour, blurred at an eighth of the viewport and added back, so curtains glow on a
// dark page and haze on a light one), a soft light that follows the pointer across the well, and a
// vignette that pulls the eye to the content column (strong on dark, barely there on light). The
// aurora shader is the same in both. If adapter, device or pipeline creation fails, the WebGL2
// path starts instead, on a fresh canvas. localStorage 'backdrop-gpu' = 'off' forces WebGL2.
//
// ON by default; the Settings "Visual effects" switch turns it off. localStorage 'backdrop' = 'off'
// — set by hand in devtools — is the only way to disable it. Under prefers-reduced-motion it is
// one still frame, redrawn only when the theme, the size or the mood changes, and no shockwave.
// Without WebGL2 it does not start — the app's ordinary CSS background stays exactly as it is,
// because the rules that let the canvas show through (app.css, `data-backdrop`) only apply
// once a first frame has actually been drawn. Nothing here is required by anything else: every
// entry point is wrapped, and a failure leaves the page as if this file had not loaded.
//
// Two inputs from the app, both through window.backdrop (no-ops when the backdrop is not running):
//   - mood(energy, heat), 0-1 each, from the portfolio's last 30 days (Repositories page): energy
//     is how many days had commits and speeds the aurora up and brightens it; heat is how much
//     code was added relative to the portfolio's size and warms it toward the accent colour.
//     Remembered in localStorage 'backdrop-mood' so every page, and the next visit, opens on it.
//   - pulse(x, y), viewport pixels: a shockwave ring that refracts the aurora as it spreads
//     (fx.js, when an analysis finishes or a total crosses a milestone).
(function () {
    var canvas = null, gl = null, gpu = null, uniforms = null, observer = null, timer = 0, frameRequest = 0, last = 0;
    var colours = { base: [1, 1, 1], tintA: [0.4, 0.3, 0.6], tintB: [0.7, 0.2, 0.5] };
    // The pointer light (WebGPU only): eased toward the pointer; strength fades in on movement.
    var light = { x: -1, y: -1, s: 0 }, lightTarget = { x: -1, y: -1, s: 0 }, lightMovedAt = -1e9;
    var mood = [0.3, 0.2], target = [0.3, 0.2], pulseStart = -1, still = false;
    var SCALE = 0.5, PULSE_MS = 1700;

    // One triangle covering the viewport, generated from gl_VertexID — no buffers to manage.
    var VERTEX = '#version 300 es\n' +
        'void main(){gl_Position=vec4(gl_VertexID==1?3.:-1.,gl_VertexID==2?3.:-1.,0.,1.);}';

    // The page's surface colour with an aurora of the brand colours over it. The aurora is fbm
    // noise domain-warped twice (Inigo Quilez's "warp" construction: noise of noise of noise),
    // which is what turns soft blobs into folded, curtain-like bands; a sine across x stretches
    // them into vertical drapes. Strength stays low (7-15% at a curtain's core) so the well still
    // reads as the same surface; cards are opaque and sit above it.
    //
    // The pulse displaces the sample point outward along a gaussian ring and samples the aurora
    // three times with slightly different displacement for red, green and blue: chromatic
    // aberration, the rainbow fringe real refraction has. The extra samples are taken only inside
    // the ring. The last line is half a step of noise, which stops a gradient this shallow banding.
    var FRAGMENT = '#version 300 es\n' +
        'precision highp float;' +
        'uniform vec2 size,mood;uniform vec4 pulse;uniform float time;uniform vec3 base,tintA,tintB;out vec4 colour;' +
        'float hash(vec2 p){return fract(sin(dot(p,vec2(127.1,311.7)))*43758.5453);}' +
        'float noise(vec2 p){vec2 i=floor(p),f=fract(p),u=f*f*(3.-2.*f);' +
        'return mix(mix(hash(i),hash(i+vec2(1,0)),u.x),mix(hash(i+vec2(0,1)),hash(i+vec2(1,1)),u.x),u.y);}' +
        'float fbm(vec2 p){float v=0.,a=.5;mat2 r=mat2(.8,.6,-.6,.8);for(int i=0;i<5;i++){v+=a*noise(p);p=r*p*2.03;a*=.5;}return v;}' +
        'vec3 aurora(vec2 p,float t){' +
        'vec2 q=vec2(fbm(p+vec2(0.,t*.05)),fbm(p+vec2(5.2,1.3)-t*.04));' +
        'vec2 r=vec2(fbm(p+3.*q+vec2(1.7,9.2)+t*.06),fbm(p+3.*q+vec2(8.3,2.8)));' +
        'float f=fbm(p+3.*r);' +
        'float drape=smoothstep(.3,.85,f)*(.55+.45*sin(p.x*3.1+r.y*4.+t*.2));' +
        'vec3 tint=mix(tintA,tintB,clamp(r.x*1.2-.35+mood.y*.7,0.,1.));' +
        'return mix(base,tint,(.07+.08*mood.x)*drape+.025*f);}' +
        'void main(){' +
        'vec2 frag=gl_FragCoord.xy;float t=time*(.5+1.5*mood.x);float unit=size.y*.55;' +
        'vec2 p=frag/unit;vec3 c;' +
        'float ring=0.;vec2 dir=vec2(0.);' +
        'if(pulse.z>=0.){vec2 d=frag-pulse.xy;float dist=length(d);float radius=pulse.z*length(size)*.75;float w=length(size)*.05;' +
        'ring=exp(-pow((dist-radius)/w,2.))*(1.-pulse.z/1.7);dir=d/max(dist,1.);}' +
        'if(ring>.003){vec2 s=dir*ring*.22;' +
        'c=vec3(aurora(p-s,t).r,aurora(p-s*1.25,t).g,aurora(p-s*1.5,t).b);' +
        'c+=ring*.18*mix(tintA,tintB,.5)+ring*.06;}' +
        'else c=aurora(p,t);' +
        'c+=(fract(sin(dot(frag,vec2(12.9898,78.233)))*43758.5453)-.5)/255.;' +
        'colour=vec4(c,1.);}';

    // Resolved through the canvas's own `color`, so any CSS colour syntax a token uses comes
    // back as rgb(r, g, b).
    function token(name) {
        canvas.style.color = 'var(' + name + ')';
        var parts = getComputedStyle(canvas).color.match(/[\d.]+/g) || [0, 0, 0];
        return [parts[0] / 255, parts[1] / 255, parts[2] / 255];
    }

    function readColours() {
        colours = { base: token('--bg-secondary'), tintA: token('--primary-color'), tintB: token('--accent-secondary') };
        if (gl) {
            gl.uniform3fv(uniforms.base, colours.base);
            gl.uniform3fv(uniforms.tintA, colours.tintA);
            gl.uniform3fv(uniforms.tintB, colours.tintB);
        }
    }

    function draw(now) {
        last = now;
        // Eased toward the target rather than jumped, so a new mood drifts in over a few seconds.
        // A still frame has no next frame to drift over, so it takes the target at once.
        var ease = still ? 1 : 0.04;
        mood[0] += (target[0] - mood[0]) * ease;
        mood[1] += (target[1] - mood[1]) * ease;
        var age = pulseStart < 0 ? -1 : (now - pulseStart) / 1000;
        if (gpu) {
            var k = still ? 1 : 0.18;
            light.x += (lightTarget.x - light.x) * k;
            light.y += (lightTarget.y - light.y) * k;
            // The light fades out a few seconds after the pointer stops, so a parked mouse leaves no hot spot.
            lightTarget.s = still ? 0 : Math.max(0, 1 - (now - lightMovedAt) / 4000);
            light.s += (lightTarget.s - light.s) * (still ? 1 : 0.08);
            gpu.render(now / 1000, age);
            return;
        }
        if (!gl) return;
        gl.uniform2f(uniforms.mood, mood[0], mood[1]);
        gl.uniform1f(uniforms.time, now / 1000);
        gl.uniform4f(uniforms.pulse, pulse.x * SCALE, (window.innerHeight - pulse.y) * SCALE, age, 0); // GL's y runs up
        gl.drawArrays(gl.TRIANGLES, 0, 3);
    }

    // A backdrop this soft gains nothing from native resolution: drawn at half the CSS size and
    // scaled up by the browser, a quarter of the pixels of the old 1x-1.5x canvas.
    function resize() {
        canvas.width = Math.max(1, Math.round(window.innerWidth * SCALE));
        canvas.height = Math.max(1, Math.round(window.innerHeight * SCALE));
        if (gl) {
            gl.viewport(0, 0, canvas.width, canvas.height);
            gl.uniform2f(uniforms.size, canvas.width, canvas.height);
        }
        if (gpu) gpu.resize();
        draw(last); // sizing clears the canvas; repaint now rather than show a blank frame
    }

    // ~10fps on a timer, not a requestAnimationFrame loop: at rest the aurora moves well under one
    // colour level per frame. Only while a pulse is spreading does it run at the display's rate,
    // for under two seconds, then drop back.
    function frame() {
        var now = performance.now();
        draw(now);
        // The display-rate loop runs while a pulse spreads or the pointer light is moving or fading.
        var lightLive = gpu && (now - lightMovedAt < 600 || Math.abs(light.s - lightTarget.s) > 0.01);
        if ((pulseStart >= 0 && now - pulseStart < PULSE_MS) || lightLive) {
            frameRequest = requestAnimationFrame(frame);
        } else {
            if (pulseStart >= 0 && now - pulseStart >= PULSE_MS) pulseStart = -1;
            timer = setTimeout(frame, 100);
        }
    }

    function halt() {
        clearTimeout(timer);
        cancelAnimationFrame(frameRequest);
    }

    function onVisibility() {
        halt();
        if (document.hidden) return;
        if (still) draw(performance.now());
        else frame();
    }

    function compile(type, source) {
        var shader = gl.createShader(type);
        gl.shaderSource(shader, source);
        gl.compileShader(shader);
        return shader;
    }

    function stop() {
        halt();
        window.removeEventListener('resize', resize);
        window.removeEventListener('pointermove', onPointer);
        document.removeEventListener('visibilitychange', onVisibility);
        if (observer) observer.disconnect();
        document.documentElement.removeAttribute('data-backdrop');
        if (gl) {
            // Browsers cap live WebGL contexts per page; dropping the canvas alone leaves this
            // one counted until garbage collection gets round to it.
            var lose = gl.getExtension('WEBGL_lose_context');
            if (lose) lose.loseContext();
        }
        if (gpu) gpu.destroy();
        if (canvas) canvas.remove();
        canvas = gl = gpu = uniforms = observer = null;
    }

    var pulse = { x: 0, y: 0 };

    window.backdrop = {
        mood: function (energy, heat) {
            target = [Math.max(0, Math.min(1, +energy || 0)), Math.max(0, Math.min(1, +heat || 0))];
            try { localStorage.setItem('porepolinetracker:backdrop-mood', JSON.stringify(target)); } catch (e) { }
            if (gl && still) draw(performance.now());
        },
        pulse: function (x, y) {
            if ((!gl && !gpu) || still || document.hidden) return;
            pulse.x = x; // CSS pixels; each renderer converts
            pulse.y = y;
            pulseStart = performance.now();
            halt();
            frame();
        }
    };

    function onPointer(e) {
        if (still || e.pointerType === 'touch') return;
        lightTarget.x = e.clientX;
        lightTarget.y = e.clientY;
        if (light.x < 0) { light.x = e.clientX; light.y = e.clientY; }
        var idle = performance.now() - lightMovedAt > 600;
        lightMovedAt = performance.now();
        if (idle && !document.hidden) { halt(); frame(); } // wake the display-rate loop
    }

    function newCanvas() {
        canvas = document.createElement('canvas');
        canvas.id = 'backdrop';
        canvas.setAttribute('aria-hidden', 'true');
    }

    // Shared by both renderers once one of them can draw.
    function attach(lostEvent) {
        // In the document before the colours are read: var() only resolves on an attached element.
        document.body.prepend(canvas);
        readColours();
        resize();

        // A lost context (GPU reset, driver update) is not worth restoring for decoration.
        canvas.addEventListener(lostEvent, stop);
        window.addEventListener('resize', resize);
        document.addEventListener('visibilitychange', onVisibility);
        // The device switching between light and dark repaints in the new colours.
        var scheme = window.matchMedia('(prefers-color-scheme: dark)');
        var onScheme = function () { readColours(); draw(last); };
        scheme.addEventListener('change', onScheme);
        observer = { disconnect: function () { scheme.removeEventListener('change', onScheme); } };

        // Only now: this is what makes the shell's own backgrounds transparent.
        document.documentElement.setAttribute('data-backdrop', 'on');
        onVisibility();
    }

    function start() {
        // index.html's global, defined by the inline boot script before this deferred file runs.
        still = prefersReducedMotion();
        try {
            var saved = JSON.parse(localStorage.getItem('porepolinetracker:backdrop-mood'));
            if (saved && saved.length === 2) mood = target = [+saved[0] || 0, +saved[1] || 0];
            mood = mood.slice();
        } catch (e) { }

        var gpuOff = false;
        try { gpuOff = localStorage.getItem('porepolinetracker:backdrop-gpu') === 'off'; } catch (e) { }
        if (navigator.gpu && !gpuOff) {
            newCanvas();
            createGpu(canvas).then(function (renderer) {
                gpu = renderer;
                window.addEventListener('pointermove', onPointer, { passive: true });
                attach('gpulost');
            }).catch(function () {
                if (gpu) gpu.destroy();
                gpu = null;
                if (canvas) canvas.remove();
                canvas = null;
                startGl();
            });
            return;
        }
        startGl();
    }

    function startGl() {
        try {
            newCanvas();
            gl = canvas.getContext('webgl2', { alpha: false, antialias: false, powerPreference: 'low-power' });
            if (!gl) { canvas = null; return; }

            var program = gl.createProgram();
            gl.attachShader(program, compile(gl.VERTEX_SHADER, VERTEX));
            gl.attachShader(program, compile(gl.FRAGMENT_SHADER, FRAGMENT));
            gl.linkProgram(program);
            if (!gl.getProgramParameter(program, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(program));
            gl.useProgram(program);

            uniforms = {};
            ['size', 'time', 'base', 'tintA', 'tintB', 'mood', 'pulse'].forEach(function (name) {
                uniforms[name] = gl.getUniformLocation(program, name);
            });

            attach('webglcontextlost');
        } catch (e) {
            stop();
        }
    }

    // ── WebGPU renderer ─────────────────────────────────────────────────────────────────────
    //
    // Five passes per frame, all full-screen triangles:
    //   1. scene    the aurora (the WebGL2 shader, ported) into a half-res rgba16float texture;
    //   2. bright   signed departure from the page colour, at a quarter of that size;
    //   3-4. blur   9-tap gaussian, horizontal then vertical (ping-pong);
    //   5. present  scene + bloom, the pointer light and the vignette, to the canvas.
    // Uniforms: size, mood, pulse, base, tintA, tintB, light (x, y, strength, time) = 7 vec4s.
    var WGSL = [
        'struct U { size: vec2f, mood: vec2f, pulse: vec4f, base: vec4f, tintA: vec4f, tintB: vec4f, light: vec4f };',
        '@group(0) @binding(0) var<uniform> u: U;',
        '@group(0) @binding(1) var samp: sampler;',
        '@group(0) @binding(2) var src: texture_2d<f32>;',
        '@group(0) @binding(3) var bloom: texture_2d<f32>;',
        '@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {',
        '  return vec4f(select(-1.0, 3.0, i == 1u), select(-1.0, 3.0, i == 2u), 0.0, 1.0); }',
        'fn hash(p: vec2f) -> f32 { return fract(sin(dot(p, vec2f(127.1, 311.7))) * 43758.5453); }',
        'fn noise(p: vec2f) -> f32 { let i = floor(p); let f = fract(p); let w = f * f * (3.0 - 2.0 * f);',
        '  return mix(mix(hash(i), hash(i + vec2f(1.0, 0.0)), w.x), mix(hash(i + vec2f(0.0, 1.0)), hash(i + vec2f(1.0, 1.0)), w.x), w.y); }',
        'fn fbm(p0: vec2f) -> f32 { var v = 0.0; var a = 0.5; var p = p0; let r = mat2x2f(0.8, 0.6, -0.6, 0.8);',
        '  for (var i = 0; i < 5; i++) { v += a * noise(p); p = r * p * 2.03; a *= 0.5; } return v; }',
        'fn aurora(p: vec2f, t: f32) -> vec3f {',
        '  let q = vec2f(fbm(p + vec2f(0.0, t * 0.05)), fbm(p + vec2f(5.2, 1.3) - t * 0.04));',
        '  let r = vec2f(fbm(p + 3.0 * q + vec2f(1.7, 9.2) + t * 0.06), fbm(p + 3.0 * q + vec2f(8.3, 2.8)));',
        '  let f = fbm(p + 3.0 * r);',
        '  let drape = smoothstep(0.3, 0.85, f) * (0.55 + 0.45 * sin(p.x * 3.1 + r.y * 4.0 + t * 0.2));',
        '  let tint = mix(u.tintA.rgb, u.tintB.rgb, clamp(r.x * 1.2 - 0.35 + u.mood.y * 0.7, 0.0, 1.0));',
        '  return mix(u.base.rgb, tint, (0.07 + 0.08 * u.mood.x) * drape + 0.025 * f); }',
        // y flipped so the aurora and the pulse sit where the WebGL2 path puts them.
        '@fragment fn scene(@builtin(position) pos: vec4f) -> @location(0) vec4f {',
        '  let frag = vec2f(pos.x, u.size.y - pos.y);',
        '  let t = u.light.w * (0.5 + 1.5 * u.mood.x); let unit = u.size.y * 0.55; let p = frag / unit;',
        '  var c: vec3f; var ring = 0.0; var dir = vec2f(0.0);',
        '  if (u.pulse.z >= 0.0) { let d = frag - u.pulse.xy; let dist = length(d); let radius = u.pulse.z * length(u.size) * 0.75;',
        '    let w = length(u.size) * 0.05; ring = exp(-pow((dist - radius) / w, 2.0)) * (1.0 - u.pulse.z / 1.7); dir = d / max(dist, 1.0); }',
        '  if (ring > 0.003) { let s = dir * ring * 0.22;',
        '    c = vec3f(aurora(p - s, t).r, aurora(p - s * 1.25, t).g, aurora(p - s * 1.5, t).b);',
        '    c += ring * 0.18 * mix(u.tintA.rgb, u.tintB.rgb, 0.5) + ring * 0.06; }',
        '  else { c = aurora(p, t); }',
        '  return vec4f(c, 1.0); }',
        // Signed: positive where the aurora is brighter than the page, negative where darker.
        '@fragment fn bright(@builtin(position) pos: vec4f) -> @location(0) vec4f {',
        '  let uv = pos.xy * 4.0 / vec2f(textureDimensions(src));',
        '  let c = textureSampleLevel(src, samp, uv, 0.0).rgb; let e = c - u.base.rgb;',
        '  let m = smoothstep(0.015, 0.09, length(e));',
        '  return vec4f(e * m * 2.6, 1.0); }',
        'fn blur(pos: vec2f, step: vec2f) -> vec4f { let dim = vec2f(textureDimensions(src)); let uv = pos / dim;',
        '  let w = array<f32, 5>(0.2270270, 0.1945946, 0.1216216, 0.0540541, 0.0162162);',
        '  var acc = textureSampleLevel(src, samp, uv, 0.0).rgb * w[0];',
        '  for (var i = 1; i < 5; i++) { let o = step * f32(i) * 1.5 / dim;',
        '    acc += (textureSampleLevel(src, samp, uv + o, 0.0).rgb + textureSampleLevel(src, samp, uv - o, 0.0).rgb) * w[i]; }',
        '  return vec4f(acc, 1.0); }',
        '@fragment fn blurH(@builtin(position) pos: vec4f) -> @location(0) vec4f { return blur(pos.xy, vec2f(1.0, 0.0)); }',
        '@fragment fn blurV(@builtin(position) pos: vec4f) -> @location(0) vec4f { return blur(pos.xy, vec2f(0.0, 1.0)); }',
        '@fragment fn present(@builtin(position) pos: vec4f) -> @location(0) vec4f {',
        '  let uv = pos.xy / u.size;',
        '  var c = textureSampleLevel(src, samp, uv, 0.0).rgb;',
        '  let dark = dot(u.base.rgb, vec3f(0.299, 0.587, 0.114)) < 0.5;',
        '  c += textureSampleLevel(bloom, samp, uv, 0.0).rgb * select(0.55, 1.1, dark);',
        '  if (u.light.z > 0.001) { let d = distance(pos.xy, u.light.xy) / (u.size.y * 0.42);',
        '    let l = u.light.z * exp(-d * d);',
        '    c += l * (mix(u.tintA.rgb, u.tintB.rgb, 0.4) - u.base.rgb) * select(0.05, 0.09, dark) + l * select(0.004, 0.018, dark); }',
        '  let q = (uv - 0.5) * vec2f(u.size.x / u.size.y, 1.0);',
        '  let v = smoothstep(0.45, 1.15, length(q) * 1.25);',
        '  c = mix(c, c * select(0.94, 0.62, dark), v);',
        '  c += (fract(sin(dot(pos.xy, vec2f(12.9898, 78.233))) * 43758.5453) - 0.5) / 255.0;',
        '  return vec4f(c, 1.0); }'
    ].join('\n');

    function createGpu(target) {
        return navigator.gpu.requestAdapter({ powerPreference: 'low-power' }).then(function (adapter) {
            if (!adapter) throw new Error('no adapter');
            return adapter.requestDevice();
        }).then(function (device) {
            var context = target.getContext('webgpu');
            if (!context) { device.destroy(); throw new Error('no context'); }
            var format = navigator.gpu.getPreferredCanvasFormat();
            context.configure({ device: device, format: format, alphaMode: 'opaque' });

            device.pushErrorScope('validation');
            var module = device.createShaderModule({ code: WGSL });
            var layout = device.createBindGroupLayout({
                entries: [
                    { binding: 0, visibility: GPUShaderStage.FRAGMENT, buffer: {} },
                    { binding: 1, visibility: GPUShaderStage.FRAGMENT, sampler: {} },
                    { binding: 2, visibility: GPUShaderStage.FRAGMENT, texture: {} },
                    { binding: 3, visibility: GPUShaderStage.FRAGMENT, texture: {} }
                ]
            });
            var pipelineLayout = device.createPipelineLayout({ bindGroupLayouts: [layout] });
            var HDR = 'rgba16float';
            function pipeline(entry, fmt) {
                return device.createRenderPipeline({
                    layout: pipelineLayout,
                    vertex: { module: module, entryPoint: 'vs' },
                    fragment: { module: module, entryPoint: entry, targets: [{ format: fmt }] },
                    primitive: { topology: 'triangle-list' }
                });
            }
            var pipes = {
                scene: pipeline('scene', HDR), bright: pipeline('bright', HDR),
                blurH: pipeline('blurH', HDR), blurV: pipeline('blurV', HDR), present: pipeline('present', format)
            };
            var ubo = device.createBuffer({ size: 112, usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST });
            var data = new Float32Array(28);
            var samp = device.createSampler({ magFilter: 'linear', minFilter: 'linear', addressModeU: 'clamp-to-edge', addressModeV: 'clamp-to-edge' });
            var dummy = device.createTexture({ size: [1, 1], format: HDR, usage: GPUTextureUsage.TEXTURE_BINDING });
            var textures = null, groups = null, broken = false;

            device.lost.then(function () { if (!broken && target.isConnected) target.dispatchEvent(new Event('gpulost')); });

            function texture(w, h) {
                return device.createTexture({ size: [Math.max(1, w), Math.max(1, h)], format: HDR, usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.TEXTURE_BINDING });
            }
            function group(src, glow) {
                return device.createBindGroup({
                    layout: layout,
                    entries: [
                        { binding: 0, resource: { buffer: ubo } }, { binding: 1, resource: samp },
                        { binding: 2, resource: src.createView() }, { binding: 3, resource: glow.createView() }
                    ]
                });
            }
            function resize() {
                if (broken) return;
                if (textures) for (var k in textures) textures[k].destroy();
                var w = target.width, h = target.height;
                var bw = Math.ceil(w / 4), bh = Math.ceil(h / 4);
                textures = { scene: texture(w, h), a: texture(bw, bh), b: texture(bw, bh) };
                groups = {
                    scene: group(dummy, dummy), bright: group(textures.scene, dummy),
                    blurH: group(textures.a, dummy), blurV: group(textures.b, dummy), present: group(textures.scene, textures.a)
                };
            }
            function pass(encoder, pipe, bindGroup, view) {
                var p = encoder.beginRenderPass({ colorAttachments: [{ view: view, loadOp: 'clear', storeOp: 'store', clearValue: { r: 0, g: 0, b: 0, a: 1 } }] });
                p.setPipeline(pipe);
                p.setBindGroup(0, bindGroup);
                p.draw(3);
                p.end();
            }
            function render(time, age) {
                if (broken || !textures) return;
                var w = target.width, h = target.height;
                data.set([w, h, mood[0], mood[1], pulse.x * SCALE, h - pulse.y * SCALE, age, 0], 0);
                data.set(colours.base, 8); data[11] = 1;
                data.set(colours.tintA, 12); data[15] = 1;
                data.set(colours.tintB, 16); data[19] = 1;
                data.set([light.x * SCALE, light.y * SCALE, light.s, time], 20);
                device.queue.writeBuffer(ubo, 0, data);
                var encoder = device.createCommandEncoder();
                pass(encoder, pipes.scene, groups.scene, textures.scene.createView());
                pass(encoder, pipes.bright, groups.bright, textures.a.createView());
                pass(encoder, pipes.blurH, groups.blurH, textures.b.createView());
                pass(encoder, pipes.blurV, groups.blurV, textures.a.createView());
                pass(encoder, pipes.present, groups.present, context.getCurrentTexture().createView());
                device.queue.submit([encoder.finish()]);
            }

            return device.popErrorScope().then(function (error) {
                if (error) { broken = true; device.destroy(); throw error; }
                return {
                    render: render,
                    resize: resize,
                    destroy: function () {
                        if (broken) return;
                        broken = true;
                        try { context.unconfigure(); } catch (e) { }
                        device.destroy();
                    }
                };
            });
        });
    }

    var off = false;
    try { off = localStorage.getItem('porepolinetracker:backdrop') === 'off'; } catch (e) { }
    if (!off) start();
})();
