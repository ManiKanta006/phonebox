// Phone battery widget: the time left, or until the battery is full, from the pace of the last hour (#644).
const { test, expect } = require('@playwright/test');

const MIN = 60_000;
/** Feeds readings, one a minute, to the pace: `levels` as [minutes, level at the end of them] legs from `level`. */
const pace = (page, { level, plugged, legs, gapAt = -1 }) => page.evaluate(async ({ level, plugged, legs, gapAt }) => {
  const { batteryStep, batteryTime } = await import('/panel/widgets/battery-pace.js');
  let rec = null, now = 1_800_000_000_000, from = level, minute = 0;
  rec = batteryStep(rec, { level, plugged }, now);
  for (const [minutes, to] of legs) {
    for (let i = 1; i <= minutes; i++) {
      now += 60_000; minute++;
      if (gapAt >= 0 && minute > gapAt && minute < gapAt + 20) continue; // the panel was closed
      const exact = from + (to - from) * i / minutes;
      rec = batteryStep(rec, { level: to < from ? Math.ceil(exact) : Math.floor(exact), plugged }, now);
    }
    from = to;
  }
  const est = batteryTime(rec, now);
  return est && { kind: est.kind, min: est.ms == null ? null : Math.round(est.ms / 60_000) };
}, { level, plugged, legs, gapAt });

test.describe('the pace', () => {
  test.beforeEach(({ page }) => page.goto('/panel/'));

  test('on battery: the time left', async ({ page }) => {
    const r = await pace(page, { level: 80, plugged: false, legs: [[60, 60]] }); // 20 % an hour, 60 left
    expect(r.kind).toBe('left');
    expect(Math.abs(r.min - 180)).toBeLessThan(10);
  });
  test('charging: the time until it is full, also right after a level change', async ({ page }) => {
    const r = await pace(page, { level: 40, plugged: true, legs: [[50, 70]] });
    expect(r.kind).toBe('full');
    expect(Math.abs(r.min - 50)).toBeLessThan(5);
  });
  test('a cable that does not keep up says so', async ({ page }) => {
    expect((await pace(page, { level: 50, plugged: true, legs: [[60, 40]] })).kind).toBe('drain');
  });
  test('too little to go by yet, and a full battery', async ({ page }) => {
    expect(await pace(page, { level: 50, plugged: false, legs: [[5, 49]] })).toEqual({ kind: 'wait', min: null });
    expect(await pace(page, { level: 100, plugged: true, legs: [[5, 100]] })).toBe(null);
  });
  test('a level that stands still says nothing in the end', async ({ page }) => {
    expect(await pace(page, { level: 80, plugged: true, legs: [[90, 80]] })).toBe(null);
    expect(await pace(page, { level: 70, plugged: true, legs: [[20, 80], [15, 80]] })).toBe(null); // held at 80 %
  });
  test('the other way round starts over', async ({ page }) => {
    const r = await pace(page, { level: 60, plugged: true, legs: [[40, 50], [20, 60]] });
    expect(r.kind).toBe('full');
    expect(Math.abs(r.min - 80)).toBeLessThan(10);
  });
  test('a change while the panel was closed is not timed', async ({ page }) => {
    const r = await pace(page, { level: 80, plugged: false, legs: [[60, 50]], gapAt: 20 });
    expect(r.kind).toBe('left');
    expect(Math.abs(r.min - 100)).toBeLessThan(10);
  });
});

test('the widget shows it, and keeps the pace across a restart', async ({ page }) => {
  await page.clock.install({ time: new Date(2026, 5, 15, 12, 0, 0) });
  await page.addInitScript(() => {
    const start = Number(localStorage.getItem('t0') || Date.now());
    localStorage.setItem('t0', start);
    window.Android = { transport: () => 'usb', battery: () => JSON.stringify({ level: 80 - Math.floor((Date.now() - start) / 300_000), plugged: false, temp: 30 }) };
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en', idleReturnSec: 0 },
      pages: [{ id: 'p', title: 'P', enabled: true, widgets: [{ id: 'b', type: 'battery', x: 0, y: 0, w: 2, h: 3, options: {} }, { id: 's', type: 'battery', x: 2, y: 0, w: 2, h: 2, options: {} }] }] }));
  });
  await page.goto('/panel/');
  const time = page.locator('[data-wid="b"] .bat-time');
  await expect(time).toHaveText('calculating…');
  await page.clock.runFor(21 * MIN);
  await expect(time).toHaveText(/^≈ 6 h \d+ min left$/);
  await page.reload();
  await expect(time).toHaveText(/^≈ 6 h \d+ min left$/);
  // both sizes hold everything inside the card, with a ring that can still be read
  for (const id of ['b', 's']) expect(await page.locator(`[data-wid="${id}"]`).evaluate((box) => {
    const b = box.getBoundingClientRect();
    return [...box.querySelectorAll('.g-dial, .g-label, .g-sub')].every((el) => { const r = el.getBoundingClientRect(); return !r.height || (r.top >= b.top - 1 && r.bottom <= b.bottom + 1 && (!el.matches('.g-sub') || el.scrollHeight <= el.clientHeight + 2)); })
      && box.querySelector('.g-dial').getBoundingClientRect().height >= 40;
  }), id).toBe(true);
  if (process.env.SHOT) await page.screenshot({ path: process.env.SHOT, clip: { x: 0, y: 0, width: 300, height: 250 } });
});
