(function (cfg, runtime) {
  // Transport and status wrapper around runtime.js. Carries only status codes.
  var MARK = 'claude-i18n-marker';
  var KEY = '__claudeI18nHost';
  var CH = 'claude-i18n-data';

  function marker(state) {
    var e = document.getElementById(MARK);
    if (!e) {
      e = document.createElement('div');
      e.id = MARK;
      e.setAttribute('role', 'img');
      e.setAttribute('aria-live', 'off');
      new MutationObserver(function () { if (e.hasAttribute('aria-hidden')) e.removeAttribute('aria-hidden'); if (e.hasAttribute('inert')) e.removeAttribute('inert'); })
        .observe(e, { attributes: true, attributeFilter: ['aria-hidden', 'inert'] });
      e.style.cssText = 'position:fixed;left:0;bottom:0;width:1px;height:1px;overflow:hidden;opacity:0.01;pointer-events:none;z-index:2147483647';
      (document.body || document.documentElement).appendChild(e);
    }
    var h = window[KEY];
    e.setAttribute('aria-label', 'ci18n|' + (h ? h.run : '0') + '|' + state);
  }
  function dropMarker() {
    var e = document.getElementById(MARK);
    if (e) e.remove();
  }
  function code(c) { return String(c || 'error').replace(/[^a-z0-9-]/gi, '').slice(0, 40) || 'error'; }

  function cleanup() {
    var h = window[KEY];
    if (!h) return;
    try { if (h.ch) h.ch.close(); } catch (e) {}
    if (h.timer) clearInterval(h.timer);
    if (h.input) h.input.remove();
    h.data = null;
    delete window[KEY];
  }

  function hex(buf) {
    var a = new Uint8Array(buf), s = '';
    for (var i = 0; i < a.length; i++) s += (a[i] < 16 ? '0' : '') + a[i].toString(16);
    return s;
  }

  function askPeers(h) {
    return new Promise(function (resolve) {
      var done = false;
      function fin(v) { if (!done) { done = true; resolve(v); } }
      h.ch.onmessage = function (ev) {
        var m = ev.data;
        if (m && m.t === 'data' && m.sha === cfg.sha && m.data && m.data.base) fin(m.data);
      };
      h.ch.postMessage({ t: 'want', sha: cfg.sha });
      setTimeout(function () { fin(null); }, 2000);
    });
  }

  function pick(h) {
    return new Promise(function (resolve, reject) {
      var i = document.createElement('input');
      i.type = 'file';
      i.accept = '.gz';
      i.style.display = 'none';
      h.input = i;
      i.addEventListener('change', function (ev) {
        ev.stopPropagation();
        var f = i.files && i.files[0];
        i.remove(); h.input = null;
        if (f) resolve(f); else reject('cancelled');
      });
      i.addEventListener('cancel', function (ev) {
        ev.stopPropagation();
        i.remove(); h.input = null;
        reject('cancelled');
      });
      document.body.appendChild(i);
      marker('pick');
      i.click();
    });
  }

  async function decode(file) {
    var buf = await file.arrayBuffer();
    if (hex(await crypto.subtle.digest('SHA-256', buf)) !== cfg.sha) throw 'data-mismatch';
    var stream = new Blob([buf]).stream().pipeThrough(new DecompressionStream('gzip'));
    var d = JSON.parse(await new Response(stream).text());
    if (!d || !d.base) throw 'data-invalid';
    return { base: d.base, dynamic: d.dynamic || {} };
  }

  function serve(h) {
    h.ch.onmessage = function (ev) {
      var m = ev.data;
      if (!m) return;
      if (m.t === 'want' && m.sha === cfg.sha && h.data) h.ch.postMessage({ t: 'data', sha: cfg.sha, data: h.data });
      if (m.t === 'restore') restoreSelf();
    };
    h.timer = setInterval(function () {
      var r = window.__claudeI18n, st = null;
      try { st = r && r.status(); } catch (e) {}
      if (h.restoring) return;
      if (!st || !st.active) { marker('off'); cleanup(); return; }
      if (!document.getElementById(MARK)) marker('ok|applied');
    }, 2000);
  }

  async function restoreSelf() {
    var h = window[KEY];
    if (h) h.restoring = true;
    var res = { ok: true, code: 'not-active' };
    try {
      if (window.__claudeI18n) res = await window.__claudeI18n.restore();
    } catch (e) { res = { ok: false, code: 'error' }; }
    cleanup();
    return res || { ok: false, code: 'error' };
  }

  async function apply() {
    var prev = window[KEY];
    var run = String(Date.now() % 100000000) + String(Math.floor(Math.random() * 1000));
    if (prev && prev.busy && !prev.input) { prev.run = run; marker('load'); return; }
    var r = window.__claudeI18n;
    if (prev && r && r.status().active) { prev.run = run; marker('ok|already-active'); return; }
    cleanup();
    var h = { run: run, busy: true, ch: new BroadcastChannel(CH), data: null };
    window[KEY] = h;
    marker('load');
    try {
      if (location.protocol + '//' + location.host !== 'app://localhost') throw 'wrong-origin';
      if (!document.body) throw 'not-ready';
      var data;
      if (cfg.peers) {
        data = await askPeers(h);
        if (!data) throw 'no-peer';
      } else {
        var f = await pick(h);
        marker('load');
        data = await decode(f);
      }
      var spec = Object.assign({}, cfg.spec, { base: data.base, dynamic: data.dynamic });
      var res = await runtime(spec);
      if (!res || !res.ok) throw (res && res.code) || 'error';
      h.data = data;
      h.busy = false;
      serve(h);
      marker('ok|' + code(res.code));
    } catch (e) {
      marker('fail|' + code(typeof e === 'string' ? e : 'error'));
      cleanup();
    }
  }

  async function restore() {
    var run = String(Date.now() % 100000000) + String(Math.floor(Math.random() * 1000));
    var h = window[KEY];
    if (!h) { h = window[KEY] = {}; }
    h.run = run;
    h.restoring = true;
    marker('load');
    try { var c = new BroadcastChannel(CH); c.postMessage({ t: 'restore' }); setTimeout(function () { c.close(); }, 200); } catch (e) {}
    var res = await restoreSelf();
    window[KEY] = { run: run };
    marker((res.ok ? 'done|' : 'fail|') + code(res.code));
    delete window[KEY];
    setTimeout(dropMarker, 8000);
  }

  if (cfg.mode === 'restore') restore(); else apply();
})
