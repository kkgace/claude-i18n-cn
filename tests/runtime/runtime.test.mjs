// node --test tests/runtime/runtime.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import crypto from 'node:crypto';

const dir = new URL('../../runtime/', import.meta.url);
const oneLine = (s) => s.replace(/^\uFEFF/, '').split('\n').map((l) => l.trim()).filter((l) => l && !l.startsWith('//')).join(' ').replace(/;$/, '');
const SRC = oneLine(fs.readFileSync(new URL('runtime.js', dir), 'utf8'));
const LOADER = oneLine(fs.readFileSync(new URL('loader.js', dir), 'utf8'));
const MOD = 'export var x=1;';
const SHA = crypto.createHash('sha256').update(MOD).digest('hex');

function makeEnv(o = {}) {
  const ls = new Map(Object.entries(o.storage || { 'spa:locale': 'en-US', 'spa:account-locale': 'en-US' }));
  const attrs = new Map([['data-i18n-catalogs', 'de-DE:a.b,ja-JP:c.d']]);
  const meta = { getAttribute: (k) => (attrs.has(k) ? attrs.get(k) : null), setAttribute: (k, v) => attrs.set(k, v), removeAttribute: (k) => attrs.delete(k), remove() {} };
  const known = () => ['en-US', ...attrs.get('data-i18n-catalogs').split(',').map((x) => x.split(':')[0])];
  const norm = (l) => (known().includes(l) ? l : 'en-US');
  const boot = o.boot || 'en-US';
  const shell = { locale: o.shell || boot };
  const calls = [];
  const env = { calls, ls, attrs, shell, passed: [] };
  const g = {
    URL, Response, Promise, setTimeout, clearTimeout, crypto: crypto.webcrypto, Uint8Array,
    location: { protocol: o.protocol || 'app:', host: 'localhost', href: 'app://localhost/new' },
    localStorage: { getItem: (k) => (ls.has(k) ? ls.get(k) : null), setItem: (k, v) => ls.set(k, String(v)), removeItem: (k) => ls.delete(k) },
    document: { cookie: '', documentElement: { lang: boot }, querySelector: () => meta, head: {} },
    fetch: async function (u) {
      env.passed.push(u);
      if (u === '/m.js') return new Response(MOD);
      if (String(u).startsWith('/i18n/')) return known().some((k) => u.includes('/' + k + '.json')) && !u.includes('zh-Hans') ? new Response('{}') : new Response('', { status: 404 });
      return new Response('other');
    },
    'claude.hybrid': { DesktopIntl: { getInitialLocale: async () => ({ locale: shell.locale }), requestLocaleChange: async (l) => { shell.locale = l; } } },
  };
  g.window = g;
  const subs = new Set();
  let state;
  const set = (p) => { const old = state; state = { ...state, ...p }; subs.forEach((f) => f(state, old)); };
  const load = async () => {
    const l = state.localeOverride || boot;
    if (o.hang) return;
    if (l !== 'en-US') {
      const r = await g.fetch('/i18n/' + l + '.json?v=1');
      if (!r.ok) return;
      env.catalog = await r.json();
      await g.fetch('/i18n/dynamic/' + l + '.json?v=1');
    }
    if ((state.localeOverride || boot) !== l) return;
    set({ messagesLocale: l, appliedCatalogLocale: l });
    shell.locale = l;
  };
  state = {
    messagesLocale: boot, appliedCatalogLocale: boot, localeOverride: o.override || null, localeChoice: o.override || null, localePickCount: 0, localeSwitchSeq: 0,
    setLocaleOverride: (t) => { calls.push(t); const n = t === null ? null : norm(t); if (t) ls.set('spa:locale', t); set({ localeOverride: n, localeChoice: t }); setTimeout(load, 5); },
  };
  env.store = { getState: () => state, setState: set, subscribe: (f) => { subs.add(f); return () => subs.delete(f); } };
  env.subs = subs;
  g.__imp = async () => ({ [o.exportName || 'sI']: env.store });
  env.g = g;
  env.fetch0 = g.fetch;
  env.run = (extra) => vm.runInNewContext('(' + SRC.replace('import(spec.moduleUrl)', '__imp(spec.moduleUrl)') + ')', g)({ moduleUrl: '/m.js', storeExport: 'sI', moduleSha256: SHA, locale: 'zh-Hans', previousLocale: 'en-US', base: { a: 'A' }, dynamic: {}, timeoutMs: 600, ...extra });
  return env;
}
const wait = (ms) => new Promise((r) => setTimeout(r, ms));

test('sources survive one-line joining', () => {
  for (const f of ['runtime.js', 'loader.js']) {
    const raw = fs.readFileSync(new URL(f, dir), 'utf8');
    assert.ok(!raw.includes('`'), f + ' has template literal');
    assert.ok(!/[^\x00-\x7e]/.test(raw), f + ' is not ASCII');
    for (const l of raw.split('\n')) if (!l.trim().startsWith('//')) assert.ok(!/\s\/\/\s/.test(l), 'trailing comment: ' + l);
  }
  new vm.Script('(' + SRC + ')');
  new vm.Script('(' + LOADER + ')');
});

test('apply and restore', async () => {
  const e = makeEnv();
  const r = await e.run({ dynamic: { 'dynamic:x': 'X', raw: 'R' } });
  assert.equal(r.code, 'applied');
  assert.equal(e.catalog['dynamic:x'], 'X');
  assert.equal(e.catalog.raw, undefined);
  assert.equal(e.store.getState().messagesLocale, 'zh-Hans');
  assert.equal(e.catalog.a, 'A');
  assert.equal(e.ls.get('spa:locale'), 'en-US');
  assert.equal(await (await e.g.fetch('/api/x')).text(), 'other');
  assert.equal((await e.run()).code, 'already-active');
  const api = e.g.__claudeI18n;
  assert.equal((await api.restore()).code, 'restored');
  assert.equal((await api.restore()).code, 'restored');
  assert.deepEqual(e.calls, ['zh-Hans', 'en-US', null]);
  assert.equal(e.shell.locale, 'en-US');
  assert.equal(e.g.fetch, e.fetch0);
  assert.equal(e.attrs.get('data-i18n-catalogs'), 'de-DE:a.b,ja-JP:c.d');
  assert.equal(e.g.__claudeI18n, undefined);
  assert.equal(e.subs.size, 0);
});

test('keeps an existing override', async () => {
  const e = makeEnv({ boot: 'ja-JP', override: 'ja-JP', storage: { 'spa:locale': 'ja-JP' } });
  assert.equal((await e.run()).previousLocale, 'ja-JP');
  await e.g.__claudeI18n.restore();
  assert.equal(e.store.getState().localeOverride, 'ja-JP');
  assert.equal(e.shell.locale, 'ja-JP');
});

test('stale zh-Hans falls back to recorded locale', async () => {
  const e = makeEnv({ shell: 'zh-Hans', storage: { 'spa:locale': 'zh-Hans' } });
  assert.equal((await e.run({ previousLocale: 'de-DE' })).previousLocale, 'de-DE');
  await e.g.__claudeI18n.restore();
  assert.equal(e.shell.locale, 'de-DE');
  assert.equal(e.ls.get('spa:locale'), 'de-DE');
  assert.equal(e.store.getState().messagesLocale, 'de-DE');
});

test('re-applies after automatic override, yields to user pick', async () => {
  const e = makeEnv();
  await e.run();
  e.store.getState().setLocaleOverride('de-DE');
  await wait(250);
  assert.equal(e.store.getState().messagesLocale, 'zh-Hans');
  e.store.setState({ localeSwitchSeq: 1, localePickCount: 1 });
  e.store.getState().setLocaleOverride('ja-JP');
  await wait(300);
  assert.equal(e.g.__claudeI18n, undefined);
  assert.equal(e.store.getState().messagesLocale, 'ja-JP');
  assert.equal(e.ls.get('spa:locale'), 'ja-JP');
});

test('failures roll back', async () => {
  assert.equal((await makeEnv({ protocol: 'https:' }).run()).code, 'wrong-origin');
  assert.equal((await makeEnv().run({ moduleSha256: '00' })).code, 'module-mismatch');
  assert.equal((await makeEnv({ exportName: 'zz' }).run()).code, 'applied');
  const e = makeEnv({ hang: true });
  assert.equal((await e.run({ timeoutMs: 150 })).code, 'timeout');
  assert.equal(e.g.fetch, e.fetch0);
  assert.equal(e.g.__claudeI18n, undefined);
  assert.equal(e.ls.get('spa:locale'), 'en-US');
});
