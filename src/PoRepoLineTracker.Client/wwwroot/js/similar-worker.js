// Module worker for the "Similar repositories" card: sentence embeddings, off the UI thread.
//
// Vendored in ../lib/transformers (no CDN):
//   @huggingface/transformers 4.3.2   dist/transformers.min.js            (Apache-2.0, LICENSE)
//   onnxruntime-web 1.31.0-dev.20260914-8d85527a0
//                                     dist/ort-wasm-simd-threaded.asyncify.{mjs,wasm}  (MIT, LICENSE-onnxruntime-web)
// The asyncify build is the one transformers.js 4 uses for both the WebGPU and the WASM backends.
//
// The model (Xenova/all-MiniLM-L6-v2, 8-bit quantized, ~23 MB) is fetched from huggingface.co at a
// pinned revision and kept by transformers.js in the browser's Cache Storage, so it downloads once.
//
// Messages in:  { id, texts: string[], wasm?: true }
// Messages out: { id, type: 'progress', percent } | { id, type: 'computing' }
//             | { id, type: 'done', vectors: number[][] } | { id, type: 'error', message, retryWasm }

import { pipeline, env } from '../lib/transformers/transformers.min.js';

const MODEL = 'Xenova/all-MiniLM-L6-v2';
const REVISION = '751bff37182d3f1213fa05d7196b954e230abad9';
const BATCH = 8;

const lib = new URL('../lib/transformers/', import.meta.url).href;
env.allowLocalModels = false;
// Off: on non-Chromium engines it re-imports the runtime from a blob: URL, which the CSP forbids.
env.useWasmCache = false;
env.backends.onnx.wasm.wasmPaths = {
    mjs: lib + 'ort-wasm-simd-threaded.asyncify.mjs',
    wasm: lib + 'ort-wasm-simd-threaded.asyncify.wasm',
};
// The page is not cross-origin isolated, so there is no SharedArrayBuffer for threads anyway.
env.backends.onnx.wasm.numThreads = 1;

let extractor = null;

async function load(report) {
    if (extractor) return extractor;
    // The bar follows the .onnx weights only: they are ~97% of the bytes, and the small JSON files
    // finish first, which made a summed bar read 100% before the weights had started.
    const progress_callback = p => {
        if (p.status === 'progress' && p.total && String(p.file).endsWith('.onnx'))
            report(Math.min(100, Math.round(p.loaded * 100 / p.total)));
    };
    // navigator.gpu exists on machines with no usable adapter (headless, blocklisted drivers), so
    // ask for one first. A failed WebGPU start poisons the runtime for this worker (a later 'wasm'
    // session reports the same backend error), so the page retries in a fresh worker with wasm.
    const device = !forceWasm && await hasGpuAdapter() ? 'webgpu' : 'wasm';
    triedGpu = device === 'webgpu';
    extractor = await pipeline('feature-extraction', MODEL, { dtype: 'q8', revision: REVISION, progress_callback, device });
    return extractor;
}

async function hasGpuAdapter() {
    try {
        return !!(await self.navigator?.gpu?.requestAdapter());
    } catch {
        return false;
    }
}

let forceWasm = false;
let triedGpu = false;

self.onmessage = async ({ data: { id, texts, wasm } }) => {
    forceWasm = !!wasm;
    try {
        let last = -1;
        const fe = await load(percent => {
            if (percent !== last) { last = percent; self.postMessage({ id, type: 'progress', percent }); }
        });
        self.postMessage({ id, type: 'computing' });
        const vectors = [];
        for (let i = 0; i < texts.length; i += BATCH) {
            const out = await fe(texts.slice(i, i + BATCH), { pooling: 'mean', normalize: true });
            vectors.push(...out.tolist());
        }
        self.postMessage({ id, type: 'done', vectors });
    } catch (e) {
        self.postMessage({ id, type: 'error', message: String(e?.message ?? e), retryWasm: triedGpu });
    }
};
