import { $, API, LOCALE, PANEL_HEADERS, PREVIEW, cfg, h, ringSvg, safeFetch, sizeCanvas, store } from '../main.js';

// ---------------------------------------------------------------- more widgets: helpers
/**
 * A song's title, whole where it can be (#643): one that is cut at its usual size gets smaller until it fits the room that
 * size takes, with more lines if there may be several, and never under 11 px, where it ends in an ellipsis. A title that
 * fits stays as the style sheet has it. Returns a function that shows a text; the title is fitted again when its card
 * changes size or another font changes its own, until its stop() is called with the widget's destroy().
 */
export function wholeTitle(el, card) {
  const cut = () => el.scrollHeight > el.clientHeight + 1 || el.scrollWidth > el.clientWidth + 1;
  const fit = () => {
    el.style.fontSize = el.style.webkitLineClamp = '';
    if (!el.clientWidth || !cut()) return;
    const css = getComputedStyle(el), usual = parseFloat(css.fontSize), lines = parseInt(css.webkitLineClamp, 10) || 1;
    const ratio = (parseFloat(css.lineHeight) || usual * 1.2) / usual, room = lines * usual * ratio;
    for (let size = Math.ceil(usual) - 1; size >= 11; size--) {
      el.style.fontSize = size + 'px';
      if (lines > 1) el.style.webkitLineClamp = String(Math.max(lines, Math.floor(room / (size * ratio) + 0.05)));
      if (!cut()) return;
    }
  };
  const watch = typeof ResizeObserver === 'function' ? new ResizeObserver(fit) : null;
  watch?.observe(card);
  watch?.observe(el);
  window.addEventListener('phonebox-fontstyle', fit);
  const show = (text) => { if (el.textContent !== text) { el.textContent = text; fit(); } };
  show.stop = () => { watch?.disconnect(); window.removeEventListener('phonebox-fontstyle', fit); };
  return show;
}

/** The widget's "Hide when ..." option (autoHide) (off by default): a widget with nothing to show hides itself, the way the Discord
 *  bar does, and the page gives its cells to a neighbour (reflowPage; the widget's "Give its space to" picks which one).
 *  The settings preview keeps it in place so the layout can still be arranged. Returns a function: call it with
 *  true when there is nothing to show and with false when there is something. */
export function emptyHider({ o, box, reflow }) {
  const can = o.autoHide === true && !!reflow && !PREVIEW;
  return (empty) => {
    if (!can) return;
    const on = !!empty;
    if (box.hidden === on) return;
    box.hidden = on;
    // later: the first call can come while the widget is being created, before the page knows it is there
    queueMicrotask(reflow);
  };
}

const PICTURE_RETRY_MS = 60_000;
// over USB the app gives the agent 4 s less than this, which must still be more than the agent gives the server (8 s)
export const PICTURE_TIMEOUT_MS = 15_000;
/** Pictures the agent serves, the last `max` kept as object URLs. Returns a function: call it with the picture's key and its
 *  path under the API. Its answer has `url` once loaded, `ready` (a promise of the URL, or of null) and `failedAt`; a
 *  failed picture is asked for again after a minute. */
export function agentPictures(max) {
  const pictures = new Map();
  return (key, path) => {
    const kept = pictures.get(key);
    if (kept && !(kept.failedAt && Date.now() - kept.failedAt > PICTURE_RETRY_MS)) {
      pictures.delete(key); // the last one used goes to the end, the first one is dropped when there are too many
      pictures.set(key, kept);
      return kept;
    }
    const entry = { url: null, failedAt: 0, ready: null };
    // fetch, not <img src>: only the panel's own requests carry its header, so a Custom HTML widget can't read the pictures
    const ctl = new AbortController();
    const picture = fetch(API + path, { cache: 'no-store', signal: ctl.signal, headers: { ...PANEL_HEADERS, 'X-PhoneBox-Timeout': String(PICTURE_TIMEOUT_MS) } })
      .then((r) => { if (!r.ok) throw new Error('HTTP ' + r.status); return r.blob(); });
    // as in api(): the deadline rejects by itself, since aborting doesn't always settle a body that stalled half-way
    let late;
    const deadline = new Promise((_, fail) => { late = setTimeout(() => { ctl.abort(); fail(new Error('timeout')); }, PICTURE_TIMEOUT_MS); });
    entry.ready = Promise.race([picture, deadline])
      .then((blob) => { entry.url = URL.createObjectURL(blob); return entry.url; })
      .catch(() => { entry.failedAt = Date.now(); return null; })
      .finally(() => clearTimeout(late));
    pictures.set(key, entry);
    if (pictures.size > max) {
      const [oldest, dropped] = pictures.entries().next().value;
      pictures.delete(oldest);
      dropped.ready.then((url) => { if (url) URL.revokeObjectURL(url); });
    }
    return entry;
  };
}

export const inflight = {};
// The old copies cached() handed back because the refresh failed. A widget that shows one returns fresh(d) from its
// every() load, so a panel that started before its network was up retries within a minute instead of showing stale
// prices or rates for the whole interval.
const staleAnswers = new WeakSet();
export const fresh = (data) => !staleAnswers.has(data);
const staleDaily = new Set();
export const dailyFresh = (key) => !staleDaily.has(key);
/** fetch() + JSON with a localStorage cache; returns stale data when offline (fresh() tells it apart). */
export function cached(key, url, maxAgeMs) {
  const c = store.get('nc:' + key, null);
  if (c && Date.now() - c.at < maxAgeMs) return Promise.resolve(c.data);
  if (inflight[key]) return inflight[key];
  const ctl = new AbortController();
  let timer;
  const deadline = new Promise((_, reject) => {
    timer = setTimeout(() => { ctl.abort(); reject(new Error('timeout')); }, 10_000);
  });
  const request = safeFetch(url, { signal: ctl.signal })
    .then((r) => { if (!r.ok) throw new Error('HTTP ' + r.status); return r.json(); });
  inflight[key] = Promise.race([request, deadline])
    .then((data) => { store.set('nc:' + key, { at: Date.now(), data }); return data; })
    .catch((e) => {
      if (!c) throw e;
      if (c.data && typeof c.data === 'object') staleAnswers.add(c.data);
      return c.data;
    })
    .finally(() => { clearTimeout(timer); delete inflight[key]; });
  return inflight[key];
}


// The agent's feed proxy gives the central banks 18 s; the panel waits a little longer, never more than 20 s.
const PROVIDER_WAIT_MS = 20_000;

/** Fetches and caches validated text responses for a bounded interval; stale data is marked for retry. */
export function cachedText(key, url, maxAgeMs, validate = null) {
  const cacheKey = 'nc:' + key;
  const c = store.get(cacheKey, null);
  const cachedData = typeof c?.data?.text === 'string' ? c.data : null;
  if (cachedData && c.url === url && Date.now() - c.at < maxAgeMs) return Promise.resolve(cachedData);
  if (inflight[key]) return inflight[key];
  const ctl = new AbortController();
  let timer;
  const deadline = new Promise((_, reject) => {
    timer = setTimeout(() => { ctl.abort(); reject(new Error('timeout')); }, PROVIDER_WAIT_MS);
  });
  const request = safeFetch(url, { signal: ctl.signal })
    .then((r) => { if (!r.ok) throw new Error('HTTP ' + r.status); return r.text(); })
    .then((text) => {
      if (validate) validate(text);
      return { text };
    });
  inflight[key] = Promise.race([request, deadline])
    .then((data) => { store.set(cacheKey, { at: Date.now(), url, data }); return data; })
    .catch((e) => {
      if (cachedData) { staleAnswers.add(cachedData); return cachedData; }
      throw e;
    })
    .finally(() => { clearTimeout(timer); delete inflight[key]; });
  return inflight[key];
}

/** Fetches a provider history at most once per local calendar day after a successful response. */
export function cachedDaily(key, url, responseType = 'json', validate = null) {
  const now = new Date();
  const day = `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
  const cacheKey = 'nc:' + key;
  const c = store.get(cacheKey, null);
  if (c?.day === day && c.data) { staleDaily.delete(key); return Promise.resolve(c.data); }
  if (inflight[key]) return inflight[key];
  // Do not cache an attempt before it succeeds: transient network/provider failures must be retryable.
  const ctl = new AbortController();
  let timer;
  const deadline = new Promise((_, reject) => {
    timer = setTimeout(() => { ctl.abort(); reject(new Error('timeout')); }, PROVIDER_WAIT_MS);
  });
  const request = safeFetch(url, { signal: ctl.signal })
    .then((r) => { if (!r.ok) throw new Error('HTTP ' + r.status); return responseType === 'text' ? r.text() : r.json(); });
  inflight[key] = Promise.race([request, deadline])
    .then((data) => {
      if (validate) validate(data);
      store.set(cacheKey, { day, data });
      staleDaily.delete(key);
      return data;
    })
    .catch((e) => {
      // Keep any older successful cache untouched, but expose its stale status so the widget retries soon.
      if (c?.data) { staleDaily.add(key); return c.data; }
      staleDaily.delete(key);
      throw e;
    })
    .finally(() => { clearTimeout(timer); delete inflight[key]; });
  return inflight[key];
}

/** Calls load() now and then every intervalMs while the widget is on a visible page. */
export function every(intervalMs, load, retryMs = 60_000) {
  let next = 0;
  return () => {
    if (Date.now() < next) return;
    next = Date.now() + intervalMs;
    // a load that returns false failed (offline, service down): try again soon, not after the whole interval
    Promise.resolve(load()).then((ok) => { if (ok === false) next = Math.min(next, Date.now() + retryMs); }, () => {});
  };
}

export function sparkLine(canvas, data, col) {
  if (!canvas.clientWidth || !data || data.length < 2) return;
  const [g, w, hh, dpr] = sizeCanvas(canvas);
  g.clearRect(0, 0, w, hh);
  const min = Math.min(...data), max = Math.max(...data), span = max - min || 1;
  g.beginPath();
  data.forEach((v, i) => { const x = (i / (data.length - 1)) * w, y = hh - 2 * dpr - ((v - min) / span) * (hh - 4 * dpr); i ? g.lineTo(x, y) : g.moveTo(x, y); });
  g.strokeStyle = col; g.lineWidth = 1.5 * dpr; g.lineJoin = 'round'; g.stroke();
}

// below 0.000001 toPrecision switches to an exponent ("3.944e-7"): those numbers keep their four digits, written out
const fourDigits = (v) => { const s = v.toPrecision(4), e = s.split('e-')[1]; return e ? v.toFixed(Math.min(100, 3 + Number(e))) : s; };
export const fmtNum = (v) => (v == null ? '—' : v >= 1000 ? v.toLocaleString(LOCALE, { maximumFractionDigits: 0 }) : v >= 10 ? v.toFixed(2) : fourDigits(v));
export const pctSpan = (p) => { const e = h('span', 'chg ' + (p >= 0 ? 'up' : 'down'), `${p >= 0 ? '▲' : '▼'} ${Math.abs(p).toFixed(2)}%`); return e; };
export const lines = (v, d) => (Array.isArray(v) ? v : typeof v === 'string' ? v.split('\n') : d).map((x) => String(x).trim()).filter(Boolean);

/** Gauge-style dial used by several widgets. */
export function dialEl() {
  const dial = h('div', 'g-dial'), val = h('div', 'g-val');
  dial.append(val);
  let svg = null;
  dial.set = (pct, text, unit, elapsed) => {
    if (svg) svg.remove();
    dial.insertAdjacentHTML('afterbegin', ringSvg(pct, elapsed)); // numbers only
    svg = dial.firstElementChild;
    val.replaceChildren(String(text), unit ? h('small', null, unit) : '');
  };
  return dial;
}

// Ending processes is allowed by a Processes widget, or an enabled Smart Stack card, of an enabled page: on when it says
// nothing, and only true otherwise (a hand-written value that isn't true or false is off), as the agent reads it.
export function canKillAnywhere() {
  const allows = (w) => w && w.type === 'processes' && (w.options?.allowKill === undefined || w.options.allowKill === true);
  const cards = (w) => {
    if (!w || w.type !== 'stack') return [];
    let raw = w.options?.widgets;
    if (typeof raw === 'string') { try { raw = JSON.parse(raw); } catch (e) { return []; } }
    return Array.isArray(raw) ? raw.filter((c) => c && typeof c === 'object' && c.enabled !== false && c.active !== false) : [];
  };
  return (cfg.pages || []).some((p) => p.enabled !== false && (p.widgets || []).some((w) => allows(w) || cards(w).some(allows)));
}
