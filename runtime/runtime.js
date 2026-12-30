(async function (spec) {
  // Switches Claude's own locale store to zh-Hans in memory. Never touches page text.
  var G = '__claudeI18n';
  var target = spec.locale || 'zh-Hans';
  var timeout = spec.timeoutMs || 15000;
  var origin = location.protocol + '//' + location.host;
  var KEYS = ['spa:locale', 'spa:account-locale', 'spa:locale-source', 'spa:kept-catalog'];
  var TAG = /^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$/;

  function out(ok, code, locale, prev) { return { ok: ok, code: code, locale: locale || null, previousLocale: prev || null }; }
  function sleep(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }
  async function until(fn, ms) {
    var end = Date.now() + ms;
    for (;;) {
      if (fn()) return true;
      if (Date.now() >= end) return false;
      await sleep(50);
    }
  }
  function limit(p, ms) {
    return Promise.race([Promise.resolve(p).catch(function () { return null; }), sleep(ms).then(function () { return null; })]);
  }
  function usable(l) { return typeof l === 'string' && TAG.test(l) && l.toLowerCase() !== target.toLowerCase(); }

  function getItem(k) { try { return localStorage.getItem(k); } catch (e) { return null; } }
  function putItem(k, v) {
    try {
      if (localStorage.getItem(k) === v) return;
      if (v === null) localStorage.removeItem(k); else localStorage.setItem(k, v);
    } catch (e) {}
  }
  function getCookie() {
    try {
      var m = /(?:^|;\s*)signin-locale=([^;]*)/.exec(document.cookie || '');
      return m ? m[1] : null;
    } catch (e) { return null; }
  }
  function putCookie(v) {
    try {
      if (getCookie() === v) return;
      document.cookie = 'signin-locale=' + (v || '') + '; Path=/; Max-Age=' + (v === null ? 0 : 31536000) + '; SameSite=Lax; Secure';
    } catch (e) {}
  }

  function shell() {
    var h = window['claude.hybrid'];
    return (h && h.DesktopIntl) || window.electronIntl || null;
  }
  async function shellLocale() {
    try {
      var s = shell();
      if (!s || !s.getInitialLocale) return null;
      var r = await limit(s.getInitialLocale(), 2000);
      return r && typeof r.locale === 'string' ? r.locale : null;
    } catch (e) { return null; }
  }
  async function setShell(l) {
    try {
      var s = shell();
      if (!s || !s.requestLocaleChange || !l) return;
      if ((await shellLocale()) === l) return;
      await limit(s.requestLocaleChange(l), 2000);
    } catch (e) {}
  }

  function isStore(s) {
    try { return !!s && typeof s.getState === 'function' && typeof s.getState().setLocaleOverride === 'function'; } catch (e) { return false; }
  }

  try {
    if (origin !== (spec.expectedOrigin || 'app://localhost')) return out(false, 'wrong-origin');
    var cur = window[G];
    if (cur) {
      var cs = cur.status();
      if (cs.active) return out(true, 'already-active', cs.locale, cs.previousLocale);
      await cur.restore();
    }
    if (!spec.base || typeof spec.moduleUrl !== 'string' || spec.moduleUrl.charAt(0) !== '/' || spec.moduleUrl.charAt(1) === '/') return out(false, 'error');

    var origFetch = window.fetch;
    var resp = await origFetch.call(window, spec.moduleUrl);
    if (!resp.ok) return out(false, 'module-mismatch');
    if (spec.moduleSha256) {
      var dig = new Uint8Array(await crypto.subtle.digest('SHA-256', await resp.arrayBuffer()));
      var hex = '';
      for (var i = 0; i < dig.length; i++) hex += (dig[i] < 16 ? '0' : '') + dig[i].toString(16);
      if (hex !== spec.moduleSha256) return out(false, 'module-mismatch');
    }
    var mod = await import(spec.moduleUrl);
    var store = mod[spec.storeExport];
    var view = store;
    if (spec.unwrapExport && typeof mod[spec.unwrapExport] === 'function') {
      try { var u = mod[spec.unwrapExport](store); if (isStore(u)) view = u; } catch (e) {}
    }
    if (!isStore(view)) {
      view = store = null;
      var names = Object.keys(mod);
      for (var j = 0; j < names.length; j++) {
        var c = mod[names[j]];
        if (c && (typeof c === 'function' || typeof c === 'object') && isStore(c)) { view = store = c; break; }
      }
    }
    if (!view) return out(false, 'store-not-found');
    var st = function () { return view.getState(); };

    await until(function () { return !!st().messagesLocale; }, Math.min(timeout, 8000));

    var s0 = st();
    var saved = { override: s0.localeOverride == null ? null : s0.localeOverride, choice: s0.localeChoice == null ? null : s0.localeChoice };
    var picks0 = s0.localePickCount || 0, seq0 = s0.localeSwitchSeq || 0;
    var snap = {};
    KEYS.forEach(function (k) { snap[k] = getItem(k); });
    var cookie0 = getCookie();
    var shell0 = await shellLocale();
    var fallback = usable(spec.previousLocale) ? spec.previousLocale : 'en-US';
    var stale = (snap['spa:locale'] && !usable(snap['spa:locale'])) || (shell0 && !usable(shell0));
    var prev = usable(saved.override) ? saved.override
      : stale ? fallback
      : usable(s0.messagesLocale) ? s0.messagesLocale
      : usable(shell0) ? shell0 : fallback;
    var shellPrev = usable(shell0) ? shell0 : prev;
    if (stale && usable(spec.previousLocale) && !usable(saved.override)) shellPrev = fallback;
    ['spa:locale', 'spa:account-locale'].forEach(function (k) { if (snap[k] !== null && !usable(snap[k])) snap[k] = prev; });
    if (cookie0 !== null && !usable(cookie0)) cookie0 = prev;
    if (saved.override !== null && !usable(saved.override)) { saved.override = null; saved.choice = null; }
    var lang0 = document.documentElement.lang;

    var keepStorage = function () {
      KEYS.forEach(function (k) { putItem(k, snap[k]); });
      putCookie(cookie0);
    };

    var meta = document.querySelector('meta[name="i18n-catalogs"]');
    var madeMeta = !meta;
    if (madeMeta) { meta = document.createElement('meta'); meta.setAttribute('name', 'i18n-catalogs'); document.head.appendChild(meta); }
    var meta0 = meta.getAttribute('data-i18n-catalogs');
    var cut = meta.getAttribute('data-i18n-cut') || '';
    var entry = target + ':claudei18n.claudei18n';
    var list = (meta0 || '').split(',').filter(function (x) { return x && x.split(':')[0] !== target; });
    list.push(entry);

    var bodies = {};
    var dyn = spec.dynamic || {};
    var merged = Object.assign({}, spec.base);
    Object.keys(dyn).forEach(function (k) { if (k.indexOf('dynamic:') === 0) merged[k] = dyn[k]; });
    var baseBody = JSON.stringify(merged);
    merged = null;
    bodies['/i18n/' + cut + target + '.json'] = baseBody;
    bodies['/i18n/' + target + '.json'] = baseBody;
    bodies['/i18n/s/' + target + '.json'] = baseBody;
    bodies['/i18n/dynamic/' + target + '.json'] = JSON.stringify(spec.dynamic || {});

    var active = true, serving = true, unsub = null, timer = null, retries = 0, restoring = null;
    var needle = target + '.json';
    var wrapped = function fetch(input, init) {
      if (serving) {
        var raw = typeof input === 'string' ? input : input && (typeof input.href === 'string' ? input.href : input.url);
        if (typeof raw === 'string' && raw.indexOf(needle) >= 0) {
          try {
            var url = new URL(raw, location.href);
            var method = String((init && init.method) || (input && input.method) || 'GET').toUpperCase();
            if (method === 'GET' && url.protocol + '//' + url.host === origin && Object.prototype.hasOwnProperty.call(bodies, url.pathname))
              return Promise.resolve(new Response(bodies[url.pathname], { status: 200, headers: { 'content-type': 'application/json; charset=utf-8' } }));
          } catch (e) {}
        }
      }
      return origFetch.apply(this === undefined || this === null ? window : this, arguments);
    };

    var applied = function (l) {
      var s = st();
      if (s.messagesLocale !== l) return false;
      return s.appliedCatalogLocale === undefined || s.appliedCatalogLocale === l;
    };
    var select = function () {
      st().setLocaleOverride(target);
      keepStorage();
    };
    var stopWatching = function () {
      if (unsub) { try { unsub(); } catch (e) {} unsub = null; }
      if (timer) { clearTimeout(timer); timer = null; }
    };
    var teardown = function () {
      stopWatching();
      active = false;
      serving = false;
      bodies = {};
      baseBody = null;
      if (window.fetch === wrapped) window.fetch = origFetch;
      if (madeMeta) meta.remove();
      else if (meta0 === null) meta.removeAttribute('data-i18n-catalogs');
      else meta.setAttribute('data-i18n-catalogs', meta0);
      if (window[G] === api) delete window[G];
    };

    var doRestore = async function () {
      stopWatching();
      active = false;
      var ok = true;
      try {
        st().setLocaleOverride(usable(saved.choice) ? saved.choice : prev);
        var want = st().localeOverride || prev;
        ok = await until(function () { return applied(want); }, timeout);
        if (saved.override === null && stale && usable(s0.messagesLocale) && s0.messagesLocale !== want) {
          // The page booted in another language, so the explicit choice has to stay.
        } else if (saved.override === null) {
          st().setLocaleOverride(null);
          await sleep(300);
        } else if (store && typeof store.setState === 'function') {
          store.setState({ localeOverride: saved.override, localeChoice: saved.choice });
        }
        await setShell(shellPrev);
      } catch (e) { ok = false; }
      teardown();
      keepStorage();
      try { if (document.documentElement.lang === target) document.documentElement.lang = usable(lang0) ? lang0 : prev; } catch (e) {}
      return { ok: ok, code: ok ? 'restored' : 'timeout', locale: st().messagesLocale || prev };
    };

    var api = {
      status: function () { return { active: active, locale: st().messagesLocale, previousLocale: prev }; },
      restore: function () {
        if (!restoring) restoring = doRestore();
        return restoring;
      }
    };

    var onChange = function () {
      if (!active || timer) return;
      var s = st();
      var picked = (s.localePickCount || 0) > picks0 || (s.localeSwitchSeq || 0) > seq0;
      if (!picked && s.localeOverride === target) return;
      timer = setTimeout(function () {
        timer = null;
        if (!active) return;
        var n = st();
        if ((n.localePickCount || 0) > picks0 || (n.localeSwitchSeq || 0) > seq0) {
          // The user chose a language themselves.
          active = false;
          restoring = until(function () { return st().localeOverride !== target; }, 10000).then(function () {
            teardown();
            return { ok: true, code: 'not-active', locale: st().messagesLocale };
          });
          return;
        }
        if (n.localeOverride === target) return;
        if (retries >= 5) { restoring = doRestore(); return; }
        retries++;
        if (usable(n.localeOverride)) { saved.override = n.localeOverride; saved.choice = n.localeChoice; prev = shellPrev = n.localeOverride; }
        KEYS.forEach(function (k) { var v = getItem(k); if (v === null || k === 'spa:locale-source' || k === 'spa:kept-catalog' || usable(v)) snap[k] = v; });
        select();
      }, 100);
    };

    try {
      meta.setAttribute('data-i18n-catalogs', list.join(','));
      origFetch = window.fetch;
      window.fetch = wrapped;
      window[G] = api;
      select();
      if (st().localeOverride !== target) { teardown(); keepStorage(); return out(false, 'store-not-found'); }
      var done = await until(function () {
        var s = st();
        if (s.localeOverride !== target && retries < 5) { retries++; if (usable(s.localeOverride)) { saved.override = s.localeOverride; saved.choice = s.localeChoice; prev = shellPrev = s.localeOverride; } select(); }
        return applied(target);
      }, timeout);
      if (!done) { restoring = doRestore(); await restoring; return out(false, 'timeout'); }
      await setShell(target);
      keepStorage();
      if (typeof view.subscribe === 'function') unsub = view.subscribe(onChange);
      return out(true, 'applied', target, prev);
    } catch (e) {
      if (!restoring) restoring = doRestore();
      await restoring;
      return out(false, 'error');
    }
  } catch (e) {
    return out(false, 'error');
  }
})
