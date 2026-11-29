// "Similar repositories" card (Features/Repositories/SimilarRepositoriesCard.razor).
//
// observe(): calls back once the card scrolls into view, so nothing below loads before then.
// embed():   one vector per text. Cached in IndexedDB under [repo id, SHA-256 of model + text], so
//            only new or changed repositories reach the worker; the worker (and the model) start
//            only for those, and the worker is terminated when it is done.
// Storage is best effort: with IndexedDB or crypto.subtle unavailable everything is recomputed.
// Strings in and out (records separated by \x1e, vectors by ';' and ','), like the app's other interop.

const MODEL_KEY = 'Xenova/all-MiniLM-L6-v2@751bff37|q8|mean-norm';
const SEP = '\x1e';

export function observe(element, dotnet) {
    if (!('IntersectionObserver' in window)) {
        dotnet.invokeMethodAsync('OnVisible');
        return { dispose() { } };
    }
    const io = new IntersectionObserver(entries => {
        if (entries.some(e => e.isIntersecting)) {
            io.disconnect();
            dotnet.invokeMethodAsync('OnVisible');
        }
    }, { rootMargin: '200px' });
    io.observe(element);
    return { dispose() { io.disconnect(); } };
}

let worker = null;

export function dispose() {
    worker?.terminate();
    worker = null;
}

export async function embed(idsPacked, textsPacked, dotnet) {
    const ids = idsPacked.split(SEP);
    const texts = textsPacked.split(SEP);
    const db = await openDb();
    const hashes = await Promise.all(texts.map(t => sha256(MODEL_KEY + '\n' + t)));
    const vectors = await readCached(db, ids, hashes);

    const missing = vectors.flatMap((v, i) => v ? [] : [i]);
    if (missing.length > 0) {
        const pending = missing.map(i => texts[i]);
        let fresh;
        try {
            fresh = await runWorker(pending, dotnet, false);
        } catch (e) {
            // WebGPU was picked but failed: once more on WASM, in a fresh worker.
            if (!e.retryWasm) throw e;
            console.warn('similar: WebGPU failed, retrying on WASM', e.message);
            fresh = await runWorker(pending, dotnet, true);
        }
        const writes = [];
        missing.forEach((i, k) => {
            vectors[i] = fresh[k];
            if (hashes[i]) writes.push([ids[i], hashes[i], Float32Array.from(fresh[k])]);
        });
        await writeCached(db, writes);
    }
    try { db?.close(); } catch { }
    return vectors.map(v => Array.from(v, x => +x.toFixed(6)).join(',')).join(';');
}

function runWorker(texts, dotnet, wasm) {
    return new Promise((resolve, reject) => {
        try {
            worker?.terminate();
            worker = new Worker(new URL('./similar-worker.js', import.meta.url), { type: 'module' });
        } catch (e) {
            reject(e);
            return;
        }
        const w = worker;
        const finish = () => { w.terminate(); if (worker === w) worker = null; };
        w.onerror = e => { finish(); reject(new Error(e.message || 'The embedding worker failed to start.')); };
        w.onmessage = ({ data }) => {
            switch (data.type) {
                case 'progress': dotnet.invokeMethodAsync('OnModelProgress', data.percent).catch(() => { }); break;
                case 'computing': dotnet.invokeMethodAsync('OnComputing').catch(() => { }); break;
                case 'done': finish(); resolve(data.vectors); break;
                case 'error': finish(); reject(Object.assign(new Error(data.message), { retryWasm: data.retryWasm })); break;
            }
        };
        w.postMessage({ id: 1, texts, wasm });
    });
}

async function sha256(text) {
    try {
        const bytes = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
        return Array.from(new Uint8Array(bytes), b => b.toString(16).padStart(2, '0')).join('');
    } catch {
        return null;
    }
}

function openDb() {
    return new Promise(resolve => {
        try {
            const req = indexedDB.open('porepo-similar', 1);
            req.onupgradeneeded = () => req.result.createObjectStore('embeddings');
            req.onsuccess = () => resolve(req.result);
            req.onerror = () => resolve(null);
            req.onblocked = () => resolve(null);
        } catch {
            resolve(null);
        }
    });
}

function readCached(db, ids, hashes) {
    const none = ids.map(() => null);
    if (!db) return Promise.resolve(none);
    return new Promise(resolve => {
        try {
            const store = db.transaction('embeddings', 'readonly').objectStore('embeddings');
            const out = [...none];
            let pending = ids.length;
            if (pending === 0) resolve(out);
            ids.forEach((id, i) => {
                if (!hashes[i]) { if (--pending === 0) resolve(out); return; }
                const req = store.get([id, hashes[i]]);
                req.onsuccess = () => { out[i] = req.result ?? null; if (--pending === 0) resolve(out); };
                req.onerror = () => { if (--pending === 0) resolve(out); };
            });
        } catch {
            resolve(none);
        }
    });
}

function writeCached(db, writes) {
    if (!db || writes.length === 0) return Promise.resolve();
    return new Promise(resolve => {
        try {
            const tx = db.transaction('embeddings', 'readwrite');
            const store = tx.objectStore('embeddings');
            for (const [id, hash, vector] of writes) {
                // Drop the repository's older entries (its text changed), then store the new one.
                // Arrays sort after strings, so [id, []] bounds every [id, <hash>] key.
                store.delete(IDBKeyRange.bound([id, ''], [id, []]));
                store.put(vector, [id, hash]);
            }
            tx.oncomplete = tx.onerror = tx.onabort = () => resolve();
        } catch {
            resolve();
        }
    });
}
