// Independent check of Discovery's result.
// Reads the asar (or unpacked dir) on its own, evaluates candidate modules in V8 with stubbed
// browser globals, and finds the store by inspecting live exported objects.
// Usage: node --experimental-vm-modules verify-export.mjs <ion-dist> [storeExport] [unwrapExport|-] [sha256] [moduleUrl]
import fs from 'node:fs';
import vm from 'node:vm';
import path from 'node:path';
import crypto from 'node:crypto';

const [dist, wantStore, wantUnwrap, wantSha, wantUrl] = process.argv.slice(2);
if (!dist) { console.error('usage: verify-export.mjs <ion-dist> [storeExport] [unwrapExport|-] [sha256] [moduleUrl]'); process.exit(2); }

function openDist(p) {
  const files = new Map();
  if (fs.statSync(p).isDirectory()) {
    const walk = (rel) => {
      for (const d of fs.readdirSync(path.join(p, rel), { withFileTypes: true })) {
        const r = rel ? rel + '/' + d.name : d.name;
        if (d.isDirectory()) walk(r); else files.set(r, () => fs.readFileSync(path.join(p, r)));
      }
    };
    walk('');
    return files;
  }
  const fd = fs.openSync(p, 'r');
  const read = (off, len) => { const b = Buffer.alloc(len); fs.readSync(fd, b, 0, len, off); return b; };
  const pre = read(0, 16);
  const base = 8 + pre.readUInt32LE(4);
  const hdr = JSON.parse(read(16, pre.readUInt32LE(12)).toString('utf8'));
  const walk = (node, rel) => {
    for (const [k, v] of Object.entries(node.files)) {
      const r = rel ? rel + '/' + k : k;
      if (v.files) walk(v, r);
      else if (v.unpacked) files.set(r, () => fs.readFileSync(path.join(p + '.unpacked', r)));
      else if ('offset' in v) files.set(r, () => read(base + Number(v.offset), v.size));
    }
  };
  walk(hdr, '');
  return files;
}

function stub() {
  const cache = new Map();
  return new Proxy(function () {}, {
    get(t, k) {
      if (k === Symbol.toPrimitive) return () => '';
      if (k === Symbol.iterator) return function* () {};
      if (k === 'then') return undefined;
      if (k === 'toString' || k === 'valueOf') return () => '';
      if (k === 'length') return 0;
      if (k === 'dataset') return {};
      if (!cache.has(k)) cache.set(k, stub());
      return cache.get(k);
    },
    set(t, k, v) { cache.set(k, v); return true; },
    apply() { return stub(); },
    construct() { return stub(); },
    has() { return false; },
  });
}

function makeContext() {
  const mem = new Map();
  const storage = { getItem: k => mem.has(k) ? mem.get(k) : null, setItem: (k, v) => { mem.set(k, String(v)); }, removeItem: k => { mem.delete(k); }, clear: () => mem.clear(), key: () => null, length: 0 };
  const location = Object.assign(new URL('https://localhost/'), { assign() {}, replace() {}, reload() {}, ancestorOrigins: [] });
  const document = stub();
  Object.assign(document, { querySelector: () => null, querySelectorAll: () => [], getElementsByTagName: () => [], cookie: '', readyState: 'complete' });
  const noop = () => {};
  const quiet = { log: noop, info: noop, warn: noop, error: noop, debug: noop, trace: noop, group: noop, groupEnd: noop, groupCollapsed: noop, table: noop, time: noop, timeEnd: noop, assert: noop, count: noop, dir: noop };
  const g = {
    console: quiet, setTimeout, clearTimeout, setInterval, clearInterval, queueMicrotask, structuredClone, URL, URLSearchParams,
    TextEncoder, TextDecoder, AbortController, AbortSignal, EventTarget, Event, CustomEvent, performance, crypto: globalThis.crypto, atob, btoa,
    Blob, FormData, Headers, Request, Response, ReadableStream, WritableStream, TransformStream, MessageChannel, DOMException,
    CompressionStream, DecompressionStream,
    BroadcastChannel: class extends EventTarget { postMessage() {} close() {} },
    fetch: () => new Promise(() => {}),
    localStorage: storage, sessionStorage: storage,
    navigator: { userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/140', language: 'en-US', languages: ['en-US'], platform: 'Win32',
      userAgentData: { platform: 'Windows', brands: [] }, sendBeacon: noop, mediaDevices: stub(), permissions: stub(), clipboard: stub(), locks: stub(), storage: stub() },
    location, document, history: stub(),
    addEventListener: noop, removeEventListener: noop, dispatchEvent: () => true,
    matchMedia: () => ({ matches: false, addEventListener: noop, removeEventListener: noop, addListener: noop, removeListener: noop }),
    requestAnimationFrame: () => 0, cancelAnimationFrame: noop, requestIdleCallback: () => 0, cancelIdleCallback: noop,
    getComputedStyle: () => stub(),
    innerWidth: 1200, innerHeight: 800, devicePixelRatio: 1, isSecureContext: true, origin: 'https://localhost',
    screen: { width: 1200, height: 800 },
  };
  for (const n of ('MutationObserver ResizeObserver IntersectionObserver PerformanceObserver ReportingObserver HTMLElement Element Node ' +
    'HTMLIFrameElement HTMLInputElement HTMLTextAreaElement HTMLCanvasElement HTMLDivElement HTMLButtonElement HTMLAnchorElement ' +
    'HTMLImageElement HTMLFormElement HTMLSelectElement HTMLVideoElement HTMLMediaElement HTMLScriptElement HTMLLinkElement ' +
    'HTMLStyleElement HTMLTemplateElement SVGElement Document DocumentFragment ShadowRoot Image Worker SharedWorker WebSocket ' +
    'EventSource XMLHttpRequest DOMParser Notification Audio AudioContext FileReader KeyboardEvent MouseEvent FocusEvent ' +
    'PointerEvent MessageEvent StorageEvent ErrorEvent PopStateEvent InputEvent UIEvent ClipboardEvent DragEvent WheelEvent ' +
    'TouchEvent Window NodeFilter CSSStyleSheet Range Selection Text indexedDB caches OffscreenCanvas FontFace MediaQueryList ' +
    'visualViewport navigation trustedTypes').split(' ')) g[n] = stub();
  g.CSS = { supports: () => false, escape: s => s };
  const ctx = vm.createContext(g);
  vm.runInContext('globalThis.window = globalThis.self = globalThis.top = globalThis.parent = globalThis;', ctx);
  return ctx;
}

async function evaluate(files, entry) {
  const ctx = makeContext();
  const mods = new Map();
  const load = (rel) => {
    if (mods.has(rel)) return mods.get(rel);
    const get = files.get(rel);
    if (!get) throw new Error('missing module ' + rel);
    const m = new vm.SourceTextModule(get().toString('utf8'), {
      context: ctx, identifier: rel,
      initializeImportMeta(meta) { meta.url = 'https://localhost/' + rel; },
      importModuleDynamically: () => new Promise(() => {}),
    });
    mods.set(rel, m);
    return m;
  };
  const m = load(entry);
  await m.link((spec, ref) => load(path.posix.join(path.posix.dirname(ref.identifier), spec)));
  let timer;
  await Promise.race([m.evaluate(), new Promise((_, rej) => { timer = setTimeout(() => rej(new Error('evaluation timed out')), 15000); })]);
  clearTimeout(timer);
  return { ns: m.namespace, src: files.get(entry).toString('utf8') };
}

function isStore(v) {
  try {
    if (!v || typeof v.getState !== 'function') return false;
    const s = v.getState();
    return !!s && 'messagesLocale' in s && typeof s.setLocaleOverride === 'function';
  } catch { return false; }
}

// A helper counts only if calling it on the live store yields a different view of the same state.
function findUnwrap(ns, store) {
  const out = [];
  for (const k of Object.keys(ns)) {
    const f = ns[k];
    if (typeof f !== 'function' || f === store || f.length !== 1) continue;
    const body = Function.prototype.toString.call(f);
    if (body.length > 120 || !/\.get\(/.test(body)) continue;
    try {
      const r = f(store);
      if (r && r !== store && typeof r.getState === 'function' && r.getState() === store.getState()) out.push(k);
    } catch {}
  }
  return out;
}

process.on('uncaughtException', () => {});
process.on('unhandledRejection', () => {});

const files = openDist(dist);
const candidates = [...files.keys()].filter(f => f.startsWith('assets/') && /\.m?js$/.test(f))
  .filter(f => { const b = files.get(f)(); return b.includes('setLocaleOverride') && b.includes('messagesLocale'); })
  .sort((a, b) => (b.includes('/shared-') - a.includes('/shared-')) || a.localeCompare(b));

let found = null;
const errors = [];
for (const c of candidates) {
  try {
    const { ns } = await evaluate(files, c);
    const hits = Object.keys(ns).filter(k => isStore(ns[k]));
    if (hits.length) {
      const unwrap = findUnwrap(ns, ns[hits[0]]);
      found = { moduleUrl: '/' + c, storeExports: hits, unwrapExports: unwrap, sha256: crypto.createHash('sha256').update(files.get(c)()).digest('hex'), hasSetState: typeof ns[hits[0]].setState === 'function' };
      break;
    }
  } catch (e) { errors.push(c + ': ' + (e && e.message)); }
}
if (!found) { console.error('FAIL no live store found. ' + errors.join('; ')); process.exit(1); }
console.log(JSON.stringify(found));
if (wantStore !== undefined) {
  const problems = [];
  if (found.storeExports.length !== 1 || found.storeExports[0] !== wantStore) problems.push('store export');
  const u = found.unwrapExports.length ? found.unwrapExports.join(',') : '-';
  if (wantUnwrap !== undefined && u !== wantUnwrap) problems.push('unwrap export');
  if (wantSha !== undefined && found.sha256 !== wantSha) problems.push('sha256');
  if (wantUrl !== undefined && found.moduleUrl !== wantUrl) problems.push('module url');
  if (problems.length) { console.error('FAIL mismatch: ' + problems.join(', ')); process.exit(1); }
  console.log('OK independent check matches');
}
process.exit(0);
