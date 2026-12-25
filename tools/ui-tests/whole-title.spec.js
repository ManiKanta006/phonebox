// A long song title gets smaller until it fits instead of being cut; a short one keeps its size (#643).
const { test, expect } = require('@playwright/test');

const LONG = 'Symphony No. 9 in D minor, Op. 125: Ode an die Freude (Live at the Berlin Philharmonie)';
const ARABIC = 'أغنية طويلة جدًا عن المطر والمدينة القديمة والأصدقاء الذين رحلوا ثم عادوا (حي)';

async function open(page, w, h, language = 'en') {
  await page.goto('/panel/style.css');
  await page.evaluate((cfg) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(cfg)); }, {
    night: { enabled: false }, rules: [], shortcuts: [], display: { language, idleReturnSec: 0 },
    pages: [{ id: 'one', title: 'One', widgets: [{ id: 'm', type: 'media', x: 0, y: 0, w, h, options: {} }] }],
  });
  await page.goto('/panel/');
  await expect(page.locator('.w-media .m-title')).toBeVisible();
  await page.evaluate(() => window.onAppPause(true)); // the demo's own state would replace the song
}
const play = (page, title) => page.evaluate(async (title) => {
  const main = await import('/panel/main.js');
  main.applyState({ ts: 9e12 + (window.__n = (window.__n || 0) + 1), evSeq: 0, media: { app: 'Spotify', title, artist: 'A', album: '', playing: true, posMs: 1000, durMs: 200000, canSeek: true, ageMs: 0 } });
}, title);
const look = (page) => page.locator('.w-media .m-title').evaluate((el) => ({
  size: parseFloat(getComputedStyle(el).fontSize), own: el.style.fontSize, height: el.clientHeight, cut: el.scrollHeight > el.clientHeight + 1 }));

for (const [name, language, title] of [['English', 'en', LONG], ['Arabic', 'ar', ARABIC]]) {
  test(`a long title is whole, in the room two lines take, and a short one keeps its size (${name})`, async ({ page }) => {
    await open(page, 6, 4, language);
    await play(page, 'Short');
    const short = await look(page);
    expect(short.own).toBe('');
    await play(page, title);
    const long = await look(page);
    expect(long.cut).toBe(false);
    expect(long.size).toBeLessThan(short.size);
    expect(long.size).toBeGreaterThanOrEqual(11);
    expect(long.height).toBeLessThanOrEqual(Math.ceil(short.size * 1.2 * 2) + 2);
    await play(page, 'Short again');
    expect(await look(page)).toMatchObject({ own: '', size: short.size });
  });
}

test('in the smallest card a title never gets under 11 px and ends in an ellipsis', async ({ page }) => {
  await open(page, 4, 3); // two rows show no title at all
  await play(page, `${LONG} `.repeat(6));
  expect(await look(page)).toMatchObject({ size: 11, cut: true });
  await expect(page.locator('.w-media .m-title')).toHaveCSS('-webkit-line-clamp', /^[2-9]$/); // the ellipsis
});

test('a card that gets wider gives the title its size back', async ({ page }) => {
  await open(page, 4, 4);
  await play(page, LONG.slice(0, 70));
  const narrow = await look(page);
  await page.locator('.w-media').evaluate((el) => { el.style.width = '700px'; });
  await expect.poll(async () => (await look(page)).size).toBeGreaterThan(narrow.size);
  expect((await look(page)).cut).toBe(false);
});

test('the Control Deck\'s media remote does the same on its one line', async ({ page }) => {
  await page.addInitScript(() => {
    window.remoteTitle = 'Short';
    addEventListener('DOMContentLoaded', () => {
      const demo = window.fetch;
      window.fetch = async (url, init) => {
        const r = await demo(url, init);
        if (!String(url).includes('/controls/state')) return r;
        const data = await r.json();
        for (const player of data.media || []) player.title = window.remoteTitle;
        return new Response(JSON.stringify(data), { headers: { 'Content-Type': 'application/json' } });
      };
    });
  });
  await page.goto('/panel/style.css');
  await page.evaluate(() => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en', idleReturnSec: 0 },
    pages: [{ id: 'one', title: 'One', widgets: [{ id: 'r', type: 'media-remote', x: 0, y: 0, w: 5, h: 3, options: {} }] }] })); });
  await page.goto('/panel/');
  const track = page.locator('.w-media-remote .deck-track');
  const seen = () => track.evaluate((el) => ({ text: el.textContent, own: el.style.fontSize, size: parseFloat(getComputedStyle(el).fontSize), cut: el.scrollWidth > el.clientWidth + 1 }));
  await expect(track).toHaveText('Short');
  const short = await seen();
  expect(short.own).toBe('');
  const title = 'An evening by the old harbour';
  await page.evaluate((title) => { window.remoteTitle = title; }, title);
  await page.setViewportSize({ width: 560, height: 360 });
  await expect(track).toHaveText(title);
  const long = await seen();
  expect(long.cut).toBe(false);
  expect(long.size).toBeGreaterThanOrEqual(11);
  expect(long.own).not.toBe('');
  await page.evaluate((title) => { window.remoteTitle = title.repeat(9); }, title);
  await expect(track).toHaveText(title.repeat(9));
  expect(await seen()).toMatchObject({ size: 11, cut: true });
});

test('another font fits the title again', async ({ page }) => {
  await open(page, 6, 4);
  await play(page, LONG);
  // in one go, so that only the event can have fitted it
  expect(await page.locator('.w-media .m-title').evaluate((el) => {
    const cut = () => el.scrollHeight > el.clientHeight + 1;
    el.style.webkitLineClamp = '1';
    const before = cut();
    window.dispatchEvent(new Event('phonebox-fontstyle'));
    return [before, cut()];
  })).toEqual([true, false]);
});
