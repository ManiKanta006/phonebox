const { test, expect } = require('@playwright/test');
const fs = require('fs');
const path = require('path');

async function notify(page, display = {}, payload = { title: 'Build', text: 'done' }) {
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto('/panel/style.css');
  await page.evaluate((extra) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [],
      display: { idleReturnSec: 0, ...extra },
      pages: [{ id: 'p', title: 'P', widgets: [{ id: 'n', type: 'note', x: 0, y: 0, w: 12, h: 6, options: { text: 'Note' } }] }],
    }));
  }, display);
  await page.goto('/panel/');
  await expect(page.locator('.w-note')).toBeVisible();
  await page.evaluate((body) => fetch('/api/notify', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }), payload);
  await expect(page.locator('#toast.on')).toBeVisible();
}

const css = (locator, prop) => locator.evaluate((el, p) => getComputedStyle(el)[p], prop);
const px = async (locator, prop) => parseFloat(await css(locator, prop));

test('the default banner keeps its sizes and colours', async ({ page }) => {
  await notify(page);
  const t = page.locator('#toast');
  expect(await px(t, 'fontSize')).toBe(13);
  expect(await px(page.locator('#toast b'), 'fontSize')).toBe(13.5);
  expect([await px(t, 'paddingTop'), await px(t, 'paddingLeft'), await px(t, 'bottom')]).toEqual([8, 16, 24]);
  expect(await css(t, 'backgroundColor')).toBe('rgba(20, 24, 30, 0.97)');
  expect(await page.evaluate(() => document.body.style.getPropertyValue('--toast-text-scale'))).toBe('');
});

test('text size and banner size scale separately', async ({ page }) => {
  await notify(page, { toastTextSize: 200, toastSize: 150 });
  const t = page.locator('#toast');
  expect(await px(t, 'fontSize')).toBe(26);
  expect(await px(page.locator('#toast b'), 'fontSize')).toBe(27);
  expect([await px(t, 'paddingTop'), await px(t, 'paddingLeft'), await px(t, 'bottom'), await px(t, 'borderTopLeftRadius')]).toEqual([12, 24, 36, 18]);
});

test('out-of-range sizes read as 100 %', async ({ page }) => {
  await notify(page, { toastTextSize: 500, toastSize: 50 });
  const t = page.locator('#toast');
  expect(await px(t, 'fontSize')).toBe(13);
  expect(await px(t, 'paddingTop')).toBe(8);
});

test('custom colours paint a plain banner and a level keeps its own text colour', async ({ page }) => {
  await notify(page, { toastBackground: '#33191f', toastTextColor: '#ff1f3d' });
  const t = page.locator('#toast');
  expect(await css(t, 'backgroundColor')).toBe('rgb(51, 25, 31)');
  expect(await css(t, 'color')).toBe('rgb(255, 31, 61)');
  await page.evaluate(() => fetch('/api/notify', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ title: 'CI', text: 'failed', level: 'error' }) }));
  await expect(page.locator('#toast.err')).toBeVisible();
  expect(await css(t, 'color')).toBe('rgb(254, 202, 202)');
  expect(await css(t, 'backgroundColor')).toBe('rgb(51, 25, 31)');
});

test('anything but a six-digit hex colour is ignored', async ({ page }) => {
  await notify(page, { toastBackground: 'url(https://example.com/x)', toastTextColor: 'red' });
  const t = page.locator('#toast');
  expect(await css(t, 'backgroundColor')).toBe('rgba(20, 24, 30, 0.97)');
  expect(await page.evaluate(() => [document.body.classList.contains('toast-bg'), document.body.classList.contains('toast-fg')])).toEqual([false, false]);
});

test('the custom background also wins over the white theme', async ({ page }) => {
  await notify(page, { theme: 'white', toastBackground: '#1c1a2b' });
  expect(await css(page.locator('#toast'), 'backgroundColor')).toBe('rgb(28, 26, 43)');
  expect(await css(page.locator('#toast'), 'color')).toBe('rgb(238, 242, 246)');
});

const LONG = 'The nightly backup finished with two warnings, open the log on the computer for the details. '.repeat(6);
const lines = (locator) => locator.evaluate((el) => {
  const range = document.createRange();
  range.selectNodeContents(el);
  const box = el.getBoundingClientRect();
  const rects = [...range.getClientRects()].filter((r) => r.width > 0 && r.bottom <= box.bottom + 2).sort((a, b) => a.bottom - b.bottom);
  // the bold title and the text end a pixel or two apart on one line, and the banner is still sliding in: compare with the
  // line before, not with fixed steps on the screen
  return rects.filter((r, i) => i === 0 || r.bottom - rects[i - 1].bottom > r.height / 2).length;
});

test('a long message stays on one line at the default text size', async ({ page }) => {
  await notify(page, { toastSize: 200 }, { title: 'Backup', text: LONG });
  const line = page.locator('#toast > span');
  expect(await css(line, 'whiteSpace')).toBe('nowrap');
  expect(await line.evaluate((el) => el.clientHeight)).toBeLessThan(26);
});

test('a larger text size wraps a long message, up to three lines', async ({ page }) => {
  await notify(page, { toastTextSize: 200 }, { title: 'Backup', text: LONG });
  const line = page.locator('#toast > span');
  expect(await lines(line)).toBe(3);
  expect(await line.evaluate((el) => el.scrollHeight > el.clientHeight)).toBe(true);
  const box = await page.locator('#toast').boundingBox();
  expect(Math.round(box.width)).toBe(1024);
  expect(Math.round(box.x)).toBe(128);
});

test('a short message at a larger text size stays on one line and hugs its text', async ({ page }) => {
  await notify(page, { toastTextSize: 200 });
  expect(await lines(page.locator('#toast > span'))).toBe(1);
  expect((await page.locator('#toast').boundingBox()).width).toBeLessThan(300);
});

test('a tappable message wraps too and keeps its chevron', async ({ page }) => {
  await notify(page, { toastTextSize: 200 });
  await page.evaluate(async (text) => (await import('/panel/main.js')).toast(text, 'ok', 'Backup', 20, () => {}), LONG);
  await expect(page.locator('#toast.tap .tmsg')).toBeVisible();
  expect(await lines(page.locator('#toast .tmsg'))).toBe(3);
  const toast = await page.locator('#toast').boundingBox();
  const chevron = await page.locator('#toast .tchev').boundingBox();
  expect(chevron.width).toBeGreaterThan(5);
  expect(chevron.x + chevron.width).toBeLessThan(toast.x + toast.width);
});

test('the depth theme gives up its pill shape once the text can wrap', async ({ page }) => {
  await notify(page, { theme: 'depth' }, { title: 'Backup', text: LONG });
  expect(await px(page.locator('#toast'), 'borderTopLeftRadius')).toBe(999);
  await notify(page, { theme: 'depth', toastTextSize: 200, toastSize: 150 }, { title: 'Backup', text: LONG });
  expect(await px(page.locator('#toast'), 'borderTopLeftRadius')).toBe(36);
});

const contrast = (locator) => locator.evaluate((el) => {
  const light = (colour) => {
    const [r, g, b] = colour.match(/[\d.]+/g).slice(0, 3).map((v) => v / 255).map((v) => (v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4));
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  };
  const [a, b] = [light(getComputedStyle(el).color), light(getComputedStyle(document.getElementById('toast')).backgroundColor)];
  return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
});
const show = (page, kind) => page.evaluate(async (k) => (await import('/panel/main.js')).toast('Message', k, 'Title', 20), kind);

for (const theme of ['default', 'white', 'depth']) {
  test(`every message stays readable on a custom background, ${theme} theme`, async ({ page }) => {
    for (const toastBackground of ['#1c1a2b', '#ffffff', '#808080', '#ff1f3d']) {
      await notify(page, { theme, toastBackground });
      for (const kind of ['', 'ok', 'warn', 'err']) {
        await show(page, kind);
        expect(await contrast(page.locator('#toast')), `${toastBackground} ${kind || 'plain'}`).toBeGreaterThanOrEqual(4.5);
      }
    }
  });
}

async function openList(page, count = 2) {
  await page.evaluate(async (n) => {
    const { notifyTransitions } = await import('/panel/main.js');
    window.onAppPause(true);
    const row = { id: 'workbuddy:look', tool: 'workbuddy', name: 'Night build', recent: true };
    const at = 1_700_000_000_000;
    const names = Array.from({ length: n }, (_, i) => ({ name: `file${i}.js`, action: i % 2 ? 'create' : 'modify', additions: 4, deletions: 2 }));
    notifyTransitions([{ ...row, status: 'busy', since: at - 1 }]);
    notifyTransitions([{ ...row, status: 'completed' }], { [row.id]: { files: n, additions: 4 * n, deletions: 2 * n, at, names } });
  }, count);
  await page.locator('#toast.tap').click();
  await expect(page.locator('#toast .tchg-row').first()).toBeVisible();
}

test('the opened file list follows the text size and the colours', async ({ page }) => {
  await notify(page, { toastTextSize: 200, toastBackground: '#ffffff' });
  await openList(page);
  const row = page.locator('#toast .tchg-row').first();
  expect(await px(row, 'fontSize')).toBe(24);
  expect(await px(row.locator('.tchg-a'), 'fontSize')).toBe(20);
  for (const part of ['.tchg-n', '.tchg-a', '.add', '.del']) expect(await contrast(row.locator(part)), part).toBeGreaterThanOrEqual(4.5);
});

test('the opened file list scrolls inside a short screen, under its header', async ({ page }) => {
  await notify(page, { toastTextSize: 200, toastSize: 200 });
  await page.setViewportSize({ width: 640, height: 300 });
  await openList(page, 12);
  await page.waitForTimeout(400);
  const header = page.locator('#toast > .tmsg-row'), list = page.locator('#toast .tchg');
  expect((await page.locator('#toast').boundingBox()).y).toBeGreaterThanOrEqual(11.5);
  expect(await header.evaluate((e) => e.clientHeight >= e.scrollHeight)).toBe(true);
  expect(await list.evaluate((e) => e.scrollHeight > e.clientHeight)).toBe(true);
  await list.hover();
  await page.mouse.wheel(0, 1000);
  const last = page.locator('#toast .tchg-row').last();
  await expect.poll(async () => { const b = await last.boundingBox(); return b.y + b.height; }).toBeLessThanOrEqual(300 - 48);
  await expect(page.locator('#toast.open')).toBeVisible();
  await expect(header).toBeInViewport({ ratio: 1 });
});

test('the opened file list scrolls with a finger', async ({ browser }) => {
  const page = await browser.newPage({ hasTouch: true });
  await notify(page, { toastTextSize: 200, toastSize: 200 });
  await page.setViewportSize({ width: 640, height: 300 });
  await openList(page, 12);
  await page.waitForTimeout(400);
  const list = page.locator('#toast .tchg');
  const box = await list.boundingBox();
  const cdp = await page.context().newCDPSession(page);
  const x = Math.round(box.x + box.width / 2), y = Math.round(box.y + box.height / 2) + 40;
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] });
  for (let i = 1; i <= 10; i++) await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x, y: y - i * 10 }] });
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await expect.poll(() => list.evaluate((e) => e.scrollTop)).toBeGreaterThan(20);
  await expect(page.locator('#toast.open')).toBeVisible();
  await page.close();
});

test('the opened file list keeps its full height where it fits', async ({ page }) => {
  await notify(page, {});
  await openList(page, 12);
  expect(await page.locator('#toast .tchg').evaluate((e) => e.scrollHeight - e.clientHeight)).toBe(0);
});

test('the body.toast-bg, body.toast-fg and body.toast-wrap rules use no :is() or :where(), which Chromium before 88 drops', () => {
  const sheet = fs.readFileSync(path.join(__dirname, '../../android/app/src/main/assets/www/style.css'), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
  const selectors = (sheet.match(/[^{};]+(?=\{)/g) || []).map((s) => s.trim()).filter((s) => /body\.toast-(bg|fg|wrap)/.test(s));
  expect(selectors.length).toBeGreaterThan(5);
  expect(selectors.filter((s) => /:(is|where)\(/.test(s))).toEqual([]);
});

test('Theme colours is off until a colour is chosen, and clears both', async ({ page }) => {
  await page.goto('/settings/#general');
  const reset = page.locator('#toastColorsReset');
  await expect(reset).toBeVisible();
  await expect(reset).toBeDisabled();
  await page.locator('#toastTextColor').fill('#ff2d55');
  await expect(reset).toBeEnabled();
  await page.locator('#toastBackground').fill('#33191f');
  await reset.click();
  await expect(reset).toBeDisabled();
  expect(await page.evaluate(() => [cfg.display.toastBackground, cfg.display.toastTextColor])).toEqual(['', '']);
});
