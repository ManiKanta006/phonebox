// Settings › AI quotas & CodexBar: one CLI poll interval, and a 2×2 AI quotas tile.
const { test, expect } = require('@playwright/test');

test('the CLI interval field is shown and saved', async ({ page }) => {
  await page.goto('/settings/#general');
  const interval = page.locator('[data-bind="codexBar.cliIntervalMinutes"]');
  await expect(interval).toBeVisible();
  await expect(interval).toHaveValue('3');
  await expect(interval).toHaveAttribute('min', '3');
  await expect(interval).toHaveAttribute('max', '60');
  await expect(page.locator('label[for="cliIntervalMinutes"]')).toHaveText('Run these command-line tools every (minutes)');

  await page.evaluate(() => {
    const original = window.fetch;
    window.__savedBodies = [];
    window.fetch = (url, options) => {
      if (String(url).includes('/api/settings') && options?.method === 'PUT') window.__savedBodies.push(options.body);
      return original(url, options);
    };
  });
  await interval.fill('7');
  await page.locator('#save').click();
  await expect(page.locator('#toast')).toHaveText(/^Saved/);
  const saved = JSON.parse((await page.evaluate(() => window.__savedBodies))[0]);
  expect(saved.codexBar.cliIntervalMinutes).toBe(7);
});

async function showQuotas(page, { rotate, providers, language = 'en', viewport = { width: 780, height: 360 } }) {
  const now = Date.now();
  await page.addInitScript(() => {
    const orig = window.fetch.bind(window);
    const isQuotas = (u) => String(u && u.url ? u.url : u).includes('/quotas');
    let wrapped = (u, o) => (isQuotas(u) ? Promise.reject(new Error('offline')) : orig(u, o));
    Object.defineProperty(window, 'fetch', {
      configurable: true,
      get: () => wrapped,
      set: (fn) => { wrapped = (u, o) => (isQuotas(u) ? Promise.reject(new Error('offline')) : fn(u, o)); },
    });
  });
  await page.setViewportSize(viewport);
  await page.goto('/panel/style.css');
  await page.evaluate(({ rotate, providers, language }) => {
    localStorage.clear();
    localStorage.setItem('pb-lang', language);
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { idleReturnSec: 0, language },
      pages: [{ id: 'p', title: 'P', widgets: [{ id: 'w', x: 0, y: 0, w: 2, h: 2, type: 'quotas', options: { providers, rotate, pageSize: 2 } }] }],
    }));
  }, { rotate, providers: providers.map((p) => p.id), language });
  await page.goto('/panel/');
  await expect(page.locator('.w-quotas')).toHaveCount(1);
  await page.evaluate(async (quotas) => {
    const { D, emit } = await import('/panel/main.js');
    D.quotas = quotas;
    emit('quotas');
  }, { providers });
  return now;
}

async function expectTileFits(page) {
  const tile = page.locator('.w-quotas');
  const card = page.locator('.w-quotas .q-card');
  await expect(card).toHaveCount(1);
  const overflow = await tile.evaluate((el) => {
    const box = el.getBoundingClientRect();
    const cards = [...el.querySelectorAll('.q-card, .q-label, .q-name, .q-pct, .q-err')];
    return {
      scroll: el.scrollHeight > el.clientHeight + 1 || el.scrollWidth > el.clientWidth + 1,
      outside: cards.some((node) => {
        const r = node.getBoundingClientRect();
        return r.width > 0 && (r.left < box.left - 1 || r.right > box.right + 1 || r.top < box.top - 1 || r.bottom > box.bottom + 1);
      }),
    };
  });
  expect(overflow.scroll).toBe(false);
  expect(overflow.outside).toBe(false);
}

const several = (now) => [
  { id: 'claude', name: 'Claude', plan: 'Max', updatedAt: now, limits: [
    { label: '5-hour session', percent: 40, resetsAt: now + 3600_000, windowSec: 18000 },
    { label: 'Weekly', percent: 22, resetsAt: now + 86400_000, windowSec: 604800 },
    { label: 'Weekly · Fable', percent: 9, resetsAt: now + 86400_000, windowSec: 604800 },
  ] },
  { id: 'codex', name: 'Codex', plan: 'Pro', updatedAt: now, limits: [{ label: '5-hour', percent: 55, resetsAt: now + 3600_000, windowSec: 18000 }] },
  { id: 'grok', name: 'Grok', plan: 'Premium', updatedAt: now, limits: [{ label: 'Weekly', percent: 69, resetsAt: now + 3600_000, windowSec: 604800 }] },
];

async function expectShortLabels(page, full, { nameFits = true } = {}) {
  const labels = page.locator('.w-quotas .q-label');
  await expect(labels).toHaveText(['5h', '7d', 'Fable']);
  await expect(labels.nth(0)).toHaveAttribute('aria-label', full[0]);
  await expect(labels.nth(1)).toHaveAttribute('aria-label', full[1]);
  await expect(labels.nth(2)).toHaveAttribute('aria-label', full[2]);
  const layout = await page.locator('.w-quotas').evaluate((tile) => {
    const name = tile.querySelector('.q-name').getBoundingClientRect();
    const dots = tile.querySelector('.q-dots').getBoundingClientRect();
    const labels = [...tile.querySelectorAll('.q-label')].map((el) => ({
      visible: el.getClientRects().length > 0 && el.getBoundingClientRect().height > 0,
      lines: el.getClientRects().length,
      clipped: el.scrollWidth > el.clientWidth + 1,
    }));
    const nameEl = tile.querySelector('.q-name');
    return { nameBeforeDots: name.right <= dots.left + 1, nameFits: nameEl.scrollWidth <= nameEl.clientWidth + 1, labels };
  });
  expect(layout.nameBeforeDots).toBe(true);
  if (nameFits) expect(layout.nameFits).toBe(true);
  expect(layout.labels.every((label) => label.visible && label.lines === 1)).toBe(true);
  // on the shortest screen a wide font may end a model name with an ellipsis; the window names always fit
  expect((nameFits ? layout.labels : layout.labels.slice(0, 2)).some((label) => label.clipped)).toBe(false);
  await expectTileFits(page);
}

test('a 2 by 2 tile with several providers shows one card and keeps the window labels', async ({ page }) => {
  const now = Date.now();
  await showQuotas(page, { rotate: true, providers: several(now) });
  await expect(page.locator('.w-quotas .q-name')).toHaveText('Claude');
  await expectShortLabels(page, ['5-hour session', 'Weekly', 'Weekly · Fable']);
});

test('a 2 by 2 tile keeps the short window names on a short screen and in German', async ({ page }) => {
  const now = Date.now();
  await showQuotas(page, { rotate: true, providers: several(now), viewport: { width: 700, height: 320 } });
  await expectShortLabels(page, ['5-hour session', 'Weekly', 'Weekly · Fable'], { nameFits: false });

  await showQuotas(page, { rotate: true, providers: several(now), language: 'de' });
  await expect(page.locator('.w-quotas .q-name')).toHaveText('Claude');
  await expectShortLabels(page, ['5-stündige Sitzung', 'Wöchentlich', 'Wöchentlich · Fable']);
});

test('a 2 by 2 tile with rotate off still shows one card', async ({ page }) => {
  const now = Date.now();
  await showQuotas(page, { rotate: false, providers: several(now) });
  await expect(page.locator('.w-quotas .q-card')).toHaveCount(1);
  await expectTileFits(page);
});

test('a 2 by 2 tile keeps a provider error inside the card', async ({ page }) => {
  const now = Date.now();
  await showQuotas(page, { rotate: true, providers: [
    { id: 'grok', name: 'Grok', plan: 'Premium', updatedAt: now, limits: [], error: 'Could not read Grok usage from the Grok CLI' },
    { id: 'claude', name: 'Claude', plan: 'Max', updatedAt: now, limits: [{ label: 'Weekly', percent: 10, resetsAt: now + 3600_000, windowSec: 604800 }] },
  ] });
  await expect(page.locator('.w-quotas .q-err')).toHaveText('Could not read Grok usage from the Grok CLI');
  await expectTileFits(page);
});

test('a 2 by 2 tile with many providers counts them instead of drawing dots over the name', async ({ page }) => {
  const now = Date.now();
  const many = [...several(now), ...['vibe', 'copilot', 'kimi'].map((id) => ({ ...several(now)[1], id, name: id }))];
  await showQuotas(page, { rotate: false, providers: many });
  const tile = page.locator('.w-quotas');
  await expect(tile.locator('.q-place')).toHaveText('1/6');
  await expect(tile.locator('.q-dot')).toHaveCount(0);
  await expectShortLabels(page, ['5-hour session', 'Weekly', 'Weekly · Fable']);
  await tile.locator('.q-grid').click();
  await expect(tile.locator('.q-place')).toHaveText('2/6');
  await expect(tile.locator('.q-name')).toHaveText('Codex');
});
