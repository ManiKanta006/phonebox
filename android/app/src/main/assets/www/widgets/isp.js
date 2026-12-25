import { LOCALE, api, curPage, degText, fmtDur, fmtHM, fmtRate, h, pages, rateStr, shortDur, t, tp } from '../main.js';
import { W } from '../registry.js';
import { every } from './helpers.js';

// ---------------------------------------------------------------- the internet provider's box
// The agent reads the box (Settings › Connections › Internet box) only while a widget on screen asks for a view, and the
// widget has no controls. It reads /api/isp: figures and names, never a token, a MAC address or a serial number. Down is what
// a device downloads, everywhere: the agent has already turned the box's own point of view around.

const REFRESH = { wifi: 10_000, system: 10_000, history: 60_000 }; // else every 3 seconds
// what each provider's reader can show, and its own words for what is missing; the option is not in the catalog while there is one
const PROVIDERS = { freebox: { views: ['overview', 'connection', 'devices', 'ports', 'wifi', 'system', 'history'], says: 'w.freebox.' } };
const ERRORS = { network: 'network', timeout: 'network', refused: 'network', notLocal: 'network', auth: 'auth', rate: 'rate', appsDenied: 'appsDenied' };
const TYPES = { workstation: '🖥️', laptop: '💻', smartphone: '📱', tablet: '📱', printer: '🖨️', vg_console: '🎮', television: '📺', nas: '🗄️',
  ip_camera: '📹', ip_phone: '☎️', freebox_player: '📺', freebox_hd: '📺', freebox_delta: '📡', freebox_mini: '📺', networking_device: '📡', multimedia_device: '🔊', car: '🚗', watch: '⌚', light: '💡', outlet: '🔌' };
const BANDS = { '2d4g': '2.4 GHz', '5g': '5 GHz', '6g': '6 GHz', '60g': '60 GHz' };

/** Bytes in powers of 1000, as the box and every provider count them. */
function amount(b) {
  if (b == null) return '—';
  for (const [unit, n] of [['TB', 1e12], ['GB', 1e9], ['MB', 1e6]]) if (b >= n) return (b / n).toFixed(b / n >= 100 ? 0 : 1) + ' ' + tp(unit);
  return Math.round(b / 1e3) + ' ' + tp('KB');
}
/** Megabits a second, as an Ethernet or a Wi-Fi link is named. */
const link = (mbps) => (mbps == null ? null : mbps >= 1000 ? +(mbps / 1000).toFixed(1) + ' ' + tp('Gbps') : Math.round(mbps) + ' ' + tp('Mbps'));
const share = (rate, bits) => (rate != null && bits > 0 ? Math.max(0, Math.min(100, rate * 800 / bits)) : null);

function rate(dir, value, bits) {
  const [n, unit] = fmtRate(value), pct = share(value, bits);
  const el = h('div', 'ib-rate ' + dir, h('div', 'ib-big', h('span', 'ib-arrow', dir === 'down' ? '↓' : '↑'), h('b', null, n), h('small', null, unit)));
  if (pct != null) {
    const fill = h('i');
    fill.style.width = pct + '%';
    el.append(h('div', 'ib-bar', fill), h('div', 'ib-meta', t('w.isp.ofLine', { rate: rateStr(bits / 8) })));
  }
  return el;
}
const pair = (label, value, cls = '') => (value == null || value === '' ? null : h('div', 'ib-pair ' + cls, h('span', 'ib-meta', label), h('b', null, value)));
const both = (down, up) => h('span', 'ib-both', h('span', 'down', '↓ ' + rateStr(down)), h('span', 'up', '↑ ' + rateStr(up)));
const dot = (ok) => h('span', 'ib-dot ' + (ok ? 'ok' : 'off'));
const state = (d) => h('div', 'ib-state', dot(d.up), h('b', null, t(d.up ? 's.cd.connected' : 'w.isp.down')));
const uptime = (s) => (s == null ? null : t('w.truenas.up', { dur: fmtDur(s * 1000) }));

const NS = 'http://www.w3.org/2000/svg';
/** Lines over the same time and scale; a missing value breaks its line. Each series: { cls, values }, times in ms. */
function plot(times, series, { from = 0 } = {}) {
  const all = series.flatMap((s) => s.values).filter((v) => v != null);
  const svg = document.createElementNS(NS, 'svg');
  svg.setAttribute('viewBox', '0 0 100 30');
  svg.setAttribute('preserveAspectRatio', 'none');
  svg.setAttribute('class', 'ib-plot');
  if (times.length < 2 || !all.length) return svg;
  const low = from ?? Math.min(...all) - 1, high = Math.max(...all, low + 1), t0 = times[0], span = times[times.length - 1] - t0 || 1;
  for (const s of series) {
    let d = '', pen = false;
    s.values.forEach((v, i) => {
      if (v == null) { pen = false; return; }
      d += (pen ? 'L' : 'M') + ((times[i] - t0) / span * 100).toFixed(2) + ' ' + (29 - (v - low) / (high - low) * 28).toFixed(2);
      pen = true;
    });
    const path = document.createElementNS(NS, 'path');
    path.setAttribute('d', d);
    path.setAttribute('class', s.cls);
    svg.append(path);
  }
  return svg;
}

// the last five minutes of the connection, shared by every overview on the panel; after a gap the line starts again
let past = [];
function remember(at, d) {
  const last = past.length ? past[past.length - 1] : null;
  if (last?.at === at) return;
  if (last && (at < last.at || at - last.at > 30_000)) past = [];
  past = [...past.filter((x) => at - x.at <= 300_000), { at, down: d.rateDown, up: d.rateUp }];
}

// ---------------------------------------------------------------- the views: each returns the tile's rows
const VIEWS = {
  overview(d, o, at) {
    remember(at, d);
    return [h('div', 'ib-head', state(d), h('span', 'ib-meta', d.model || '')),
      h('div', 'ib-rates', rate('down', d.rateDown, d.maxDown), rate('up', d.rateUp, d.maxUp)),
      plot(past.map((x) => x.at), [{ cls: 'down', values: past.map((x) => x.down) }, { cls: 'up', values: past.map((x) => x.up) }]),
      h('div', 'ib-foot', h('span', null, t('w.isp.online', { n: d.online })), h('span', null, uptime(d.uptime) || ''), h('span', null, d.temp == null ? '' : degText(d.temp)))];
  },
  connection(d, o) {
    const f = d.fibre, dbm = (v) => (v == null ? null : v.toLocaleString(LOCALE, { maximumFractionDigits: 1 }) + ' dBm');
    return [h('div', 'ib-head', state(d), h('span', 'ib-meta', ({ ftth: 'FTTH', ethernet: 'Ethernet', xdsl: 'xDSL', backup_4g: '4G' })[d.media] || d.media || '')),
      h('div', 'ib-rates', rate('down', d.rateDown, d.maxDown), rate('up', d.rateUp, d.maxUp)),
      h('div', 'ib-pairs', pair(t('w.isp.received'), amount(d.bytesDown)), pair(t('w.isp.sent'), amount(d.bytesUp)),
        f && pair(t('w.isp.fibre'), t(f.link && f.signal !== false ? 's.cd.connected' : 'w.isp.noSignal'), f.link && f.signal !== false ? '' : 'err'),
        f && pair(t('w.isp.lightIn'), dbm(f.rx)), f && pair(t('w.isp.lightOut'), dbm(f.tx)),
        // the answer is shared: another widget's option may have asked for the addresses
        o.ip === true && pair('IPv4', d.ipv4, 'wide'), o.ip === true && pair('IPv6', d.ipv6, 'wide'))];
  },
  devices(d, o) {
    const list = d.devices.filter((x) => x.online || o.offline === true);
    return [h('div', 'ib-head', h('b', null, t('w.isp.online', { n: d.online }))),
      h('div', 'ib-list', ...list.map((x) => h('div', 'ib-row' + (x.online ? '' : ' gone'), h('span', 'ib-ico', TYPES[x.type] || '🔹'),
        h('div', 'ib-main', h('div', 'ib-name', x.name), h('div', 'ib-meta', !x.online ? (x.seen ? t('w.steam.lastSeen', { time: shortDur(Date.now() - x.seen) }) : t('w.offline'))
          : [x.link === 'wifi' ? 'Wi-Fi' : x.link === 'ethernet' ? 'Ethernet' : null, x.signal == null ? null : Math.round(x.signal) + ' dBm', link(x.linkRate),
            x.bytesDown == null ? null : '↓ ' + amount(x.bytesDown) + ' ↑ ' + amount(x.bytesUp), x.connected == null ? null : shortDur(x.connected * 1000)].filter(Boolean).join(' · '))),
        x.online && (x.down != null || x.up != null) ? both(x.down, x.up) : null)))];
  },
  ports(d) {
    return [h('div', 'ib-list', ...d.ports.map((p) => h('div', 'ib-row' + (p.up ? '' : ' gone'), dot(p.up),
      h('div', 'ib-main', h('div', 'ib-name', p.name || t('w.isp.port', { n: p.id })), h('div', 'ib-meta' + (p.errors > 0 ? ' warn' : ''), !p.up ? t('w.isp.free')
        : [link(p.speed), ...p.devices, p.errors > 0 ? t('w.truenas.errors', { n: p.errors }) : null].filter(Boolean).join(' · '))),
      p.up ? both(p.down, p.upload) : null)))];
  },
  wifi(d, o) {
    if (d.enabled === false) return [h('div', 'empty', t('w.isp.wifiOff'))];
    if (!d.bands.length) return [h('div', 'empty', t('w.jellyfin.nothing'))];
    return [h('div', 'ib-list', ...d.bands.map((b) => {
      const usage = h('div', 'ib-usage', ...b.usage.map((u) => {
        const bar = h('i', u.channel === b.channel ? 'on' : '');
        bar.style.height = Math.max(4, Math.min(100, u.busy ?? 0)) + '%';
        return bar;
      }));
      return h('div', 'ib-band', h('div', 'ib-head', h('b', null, BANDS[b.band] || b.band || 'Wi-Fi'), h('span', 'ib-meta', b.networks.join(' · '))),
        h('div', 'ib-meta', [b.channel ? t('w.isp.channel', { n: b.channel }) : null, b.width ? Math.round(b.width) + ' MHz' : null,
          b.busy == null ? null : t('w.isp.busy', { pct: Math.round(b.busy) }), b.state === 'disabled' ? t('w.isp.wifiOff') : null].filter(Boolean).join(' · ')),
        b.usage.length ? usage : null,
        h('div', 'ib-meta', [b.state === 'disabled' ? null : t('w.isp.online', { n: b.devices }), t('w.isp.near', { n: b.neighbors })].filter(Boolean).join(' · ')),
        // the answer is shared: another widget's option may have asked for the names
        ...(o.near === true ? b.near : []).map((n) => h('div', 'ib-near ib-meta', h('span', 'ib-name', n.name || '—'), h('span', null, [n.channel ? t('w.isp.channel', { n: n.channel }) : null, n.signal == null ? null : Math.round(n.signal) + ' dBm'].filter(Boolean).join(' · ')))));
    }))];
  },
  system(d) {
    return [h('div', 'ib-head', h('b', null, d.model || ''), h('span', 'ib-meta', d.firmware || '')),
      h('div', 'ib-state', h('b', null, uptime(d.uptime) || '')),
      h('div', 'ib-pairs', ...d.temps.map((x) => pair(x.name, degText(x.value))), ...d.fans.map((x) => pair(x.name === 'Fan' ? t('w.isp.fan') : x.name, Math.round(x.value).toLocaleString(LOCALE) + ' rpm')))];
  },
  history(d) {
    const temp = d.history === 'temp';
    const name = (n) => (n === 'rate_down' ? '↓' : n === 'rate_up' ? '↑' : temp ? n.replace(/^temp_?/, '').toUpperCase() : `${n.startsWith('tx') ? '↓' : '↑'} ${t('w.isp.port', { n: n.slice(3) })}`);
    const show = (v) => (v == null ? '—' : temp ? degText(v) : rateStr(v));
    // a port with nothing on it for the whole period only adds a flat line and a name
    const series = d.series.filter((s) => d.history !== 'ports' || s.peak > 0);
    if (d.times.length < 2 || !series.length) return [h('div', 'empty', t('w.jellyfin.nothing'))];
    const cls = (s, i) => (s.name === 'rate_down' ? 'down' : s.name === 'rate_up' ? 'up' : 's' + (i % 8));
    const when = (ms) => { const at = new Date(ms); return d.period === 'week' ? at.toLocaleDateString(LOCALE, { weekday: 'short', day: 'numeric' }) : (d.period === 'day' ? at.toLocaleDateString(LOCALE, { weekday: 'short' }) + ' ' : '') + fmtHM(at); };
    // the line's points are means: the peak and the last reading come from the agent
    return [h('div', 'ib-legend', ...series.map((s, i) => h('span', cls(s, i), h('b', null, name(s.name)), ' ' + show(s.last),
      h('small', null, ' · ' + t('w.isp.peak', { value: show(s.peak) }))))), plot(d.times, series.map((s, i) => ({ cls: cls(s, i), values: s.values })), { from: temp ? null : 0 }),
    h('div', 'ib-foot', h('span', null, when(d.times[0])), h('span', null, when(d.times[d.times.length - 1])))];
  },
};

W.isp = {
  needs: ['tick'],
  create(box, { o, page }) {
    const provider = Object.prototype.hasOwnProperty.call(PROVIDERS, o.provider) ? o.provider : 'freebox', { views, says } = PROVIDERS[provider];
    const show = views.includes(o.show) ? o.show : views[0];
    const path = '/isp?provider=' + provider + '&show=' + show
      + (show === 'history' ? '&history=' + encodeURIComponent(o.history || 'net') + '&period=' + encodeURIComponent(o.period || 'day') : '');
    const body = h('div', 'ib-body ib-' + show, h('div', 'empty', t('w.loading')));
    box.append(body);
    const text = (a) => (!a ? t('w.unavailable') : a.state === 'off' ? t(says + 'turnOn') : a.state === 'setup' ? t(says + 'setup')
      : a.errorKind === 'missing' ? t('w.jellyfin.nothing') : t(says + 'err.' + (ERRORS[a.errorKind] || 'other')));
    const draw = (a) => {
      // the list stays where the reader left it: only its rows are new
      const top = body.querySelector('.ib-list')?.scrollTop || 0;
      // a failed read never leaves the last figures up as if they were current
      body.replaceChildren(...(a?.state === 'ok' && a.data ? VIEWS[show](a.data, o, a.at) : [h('div', 'empty', text(a))]).filter(Boolean));
      const list = body.querySelector('.ib-list');
      if (list) list.scrollTop = top;
    };
    // ticks also reach the neighbouring pages and the Smart Stack cards that aren't showing: the box is not asked for those
    const visible = () => box.isConnected && !document.hidden && !document.body.classList.contains('night')
      && pages[curPage] === page && !box.closest('.stack-item:not(.active)');
    let busy = false; // one read at a time, so an older answer never lands last
    const tick = every(REFRESH[show] || 3000, async () => {
      busy = true;
      try { draw(await api(path, 'GET', 12_000).catch(() => null)); } finally { busy = false; }
    });
    return { update: () => { if (!busy && visible()) tick(); } };
  },
};
