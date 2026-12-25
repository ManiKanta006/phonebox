const { test, expect } = require('@playwright/test');

// 配額卡有三個圓環（例如 Antigravity）時：每欄很窄、標籤行數也不同。圓環要同大小、頂端對齊，標籤不能超出自己的欄位。
// A quota card with three rings (Antigravity has three): the columns are narrow and their labels differ in length. The rings
// must be the same size and top-aligned, and no label may spill out of its own column.
const NOW = Date.now();
const quotas = {
  providers: [{
    id: 'antigravity', name: 'Antigravity', plan: 'Antigravity', updatedAt: NOW,
    limits: [
      { label: 'Weekly (Gemini)', percent: 26, resetsAt: NOW + 7 * 86400_000 },
      { label: '5 hour (Claude/GPT)', percent: 0, resetsAt: null },
      { label: 'Weekly (Claude/GPT)', percent: 0, resetsAt: null },
    ],
  }],
};

async function load(page, size) {
  await page.setViewportSize(size);
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { idleReturnSec: 0 },
      pages: [{ id: 'q', title: 'Quotas', widgets: [{ id: 'q1', type: 'quotas', x: 0, y: 0, w: 6, h: 6, options: { providers: ['antigravity'] } }] }] }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.w-quotas')).toHaveCount(1);
  await page.evaluate(async (q) => {
    const { D, emit } = await import('/panel/main.js');
    D.quotas = q;
    emit('quotas');
  }, quotas);
  await expect(page.locator('.q-dial')).toHaveCount(3);
}

for (const size of [{ width: 780, height: 360 }, { width: 750, height: 420 }]) {
  test(`three rings stay aligned and inside their columns at ${size.width}x${size.height}`, async ({ page }) => {
    await load(page, size);
    const boxes = await page.locator('.q-dial').evaluateAll((els) => els.map((e) => { const r = e.getBoundingClientRect(); return { top: r.top, w: r.width }; }));
    for (const b of boxes) {
      expect(Math.abs(b.top - boxes[0].top)).toBeLessThanOrEqual(1); // same top / 頂端對齊
      expect(Math.abs(b.w - boxes[0].w)).toBeLessThanOrEqual(1);     // same size / 同樣大小
    }
    // 每個標籤的左右邊都要落在自己那一欄裡 / every label sits inside its own ring column
    // .q-ring is display: contents (its dial and labels are cells of the card's grid), so .q-meta is the labels' column
    const spill = await page.locator('.q-meta').evaluateAll((cols) => cols.flatMap((col) => {
      const c = col.getBoundingClientRect();
      return [...col.querySelectorAll('.q-label, .q-left, .q-reset, .q-pace')].map((e) => {
        const r = e.getBoundingClientRect();
        return r.left < c.left - 1 || r.right > c.right + 1 || e.scrollWidth > e.clientWidth + 1;
      });
    }));
    expect(spill.every((s) => !s)).toBe(true);
  });
}

// The Quota ring shows when the limit resets as a clock time in the phone's zone and language, then the time left.
for (const { language, left } of [{ language: 'en', left: /in 2 h/ }, { language: 'de', left: /in 2/ }]) {
  test(`the quota ring shows the reset clock time in the phone's zone (${language})`, async ({ browser }) => {
    const context = await browser.newContext({ timezoneId: 'Asia/Kolkata', viewport: { width: 780, height: 360 } });
    const page = await context.newPage();
    await page.goto('/panel/style.css');
    await page.evaluate((language) => {
      localStorage.clear();
      localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { idleReturnSec: 0, language, hour12: false },
        pages: [{ id: 'r', title: 'Ring', widgets: [{ id: 'r1', type: 'quotaring', x: 0, y: 0, w: 6, h: 6, options: { provider: 'claude', limit: '0' } }] }] }));
    }, language);
    await page.goto('/panel/');
    await expect(page.locator('.w-quotaring')).toHaveCount(1);
    // two hours from now, as a clock time in the browser's zone
    const clock = await page.evaluate(async () => {
      const { D, emit } = await import('/panel/main.js');
      const resetsAt = Date.now() + 2 * 3600_000 + 30_000;
      D.quotas = { providers: [{ id: 'claude', name: 'Claude', updatedAt: Date.now(), limits: [{ label: '5-hour session', percent: 17, resetsAt }] }] };
      emit('quotas');
      return new Intl.DateTimeFormat('en-GB', { timeZone: 'Asia/Kolkata', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).format(resetsAt);
    });
    await expect(page.locator('.w-quotaring .g-sub')).toContainText(clock);
    await expect(page.locator('.w-quotaring .g-sub')).toContainText(left);
    await expect(page.locator('.w-quotaring .g-sub')).not.toContainText('resets in');
    await context.close();
  });
}

// Two cards stacked in a narrow widget used to get rings sized for the whole widget's height: they spilled out of their
// half-height cards and ran over Codex's session details. Each card now sizes its rings to itself, so at any widget size
// every ring stays inside its card and clear of every line of text, and the rings grow with a larger widget.
const pair = {
  providers: [
    { id: 'claude', name: 'Claude', plan: 'Pro', updatedAt: NOW, limits: [
      { label: '5-hour session', percent: 6, resetsAt: NOW + 2.6 * 3600_000, windowSec: 18000 },
      { label: 'Weekly', percent: 43, resetsAt: NOW + 3.2 * 86400_000, windowSec: 604800 }] },
    { id: 'codex', name: 'Codex', plan: 'Plus', updatedAt: NOW, extra: 'Credits not enabled',
      codex: { model: 'codex-auto-review', effort: 'low', totalTokens: 20800, totalInput: 14700, totalOutput: 167, totalCached: 6000, totalReasoning: 102, lastInput: 14700, contextWindow: 258400 },
      limits: [{ label: '5-hour session', percent: 9, resetsAt: NOW + 4.1 * 3600_000, windowSec: 18000 },
        { label: 'Weekly', percent: 31, resetsAt: NOW + 5.5 * 86400_000, windowSec: 604800 }] },
  ],
};

async function ringsAt(page, size) {
  await page.setViewportSize(size);
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { idleReturnSec: 0 },
      pages: [{ id: 'q', title: 'Quotas', widgets: [{ id: 'q1', type: 'quotas', x: 0, y: 0, w: 12, h: 6, options: { rotate: false, pageSize: 0, providers: ['claude', 'codex'] } }] }] }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.w-quotas')).toHaveCount(1);
  await page.evaluate(async (q) => {
    const { D, emit } = await import('/panel/main.js');
    D.quotas = q;
    emit('quotas');
  }, pair);
  await expect(page.locator('.q-dial')).toHaveCount(4);
  return page.evaluate(() => {
    const R = (e) => e.getBoundingClientRect();
    const shown = (e) => e.getClientRects().length > 0 && R(e).height > 0;
    const hit = (a, b) => a.left < b.right - 1 && b.left < a.right - 1 && a.top < b.bottom - 1 && b.top < a.bottom - 1;
    const problems = [], sizes = [];
    for (const card of document.querySelectorAll('.q-card')) {
      const c = R(card);
      const texts = [...card.querySelectorAll('.q-head, .q-label, .q-left, .q-reset, .q-pace, .q-detail, .q-foot')].filter(shown);
      for (const svg of card.querySelectorAll('.q-dial svg')) {
        const d = R(svg);
        sizes.push(d.width);
        if (d.left < c.left || d.right > c.right || d.top < c.top || d.bottom > c.bottom) problems.push('ring outside its card');
        for (const t of texts) if (hit(d, R(t))) problems.push(`ring over ${t.className}`);
      }
      for (const t of texts) if (R(t).bottom > c.bottom + 1) problems.push(`${t.className} below its card`);
    }
    return { problems, ring: Math.min(...sizes) };
  });
}

for (const size of [{ width: 400, height: 340 }, { width: 300, height: 200 }, { width: 250, height: 500 }, { width: 780, height: 360 }, { width: 1200, height: 700 }]) {
  test(`stacked or side by side, the rings stay inside their cards at ${size.width}x${size.height}`, async ({ page }) => {
    const { problems, ring } = await ringsAt(page, size);
    expect(problems).toEqual([]);
    expect(ring).toBeGreaterThan(30);
  });
}

test('the rings grow with the widget', async ({ page }) => {
  const small = (await ringsAt(page, { width: 780, height: 360 })).ring;
  const large = (await ringsAt(page, { width: 1200, height: 700 })).ring;
  expect(large).toBeGreaterThan(small * 1.3);
});

// A short, narrow card (one provider in a 2x2 widget) keeps the window names under the stacked rings, and every ring stays visible.
test('a short, narrow card keeps every stacked ring visible', async ({ page }) => {
  await page.setViewportSize({ width: 668, height: 439 });
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { idleReturnSec: 0 },
      pages: [{ id: 'q', title: 'Quotas', widgets: [{ id: 'q1', type: 'quotas', x: 0, y: 0, w: 2, h: 2, options: { rotate: false, pageSize: 0, providers: ['claude'] } }] }] }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.w-quotas')).toHaveCount(1);
  await page.evaluate(async (q) => {
    const { D, emit } = await import('/panel/main.js');
    D.quotas = { providers: [q.providers[0]] };
    emit('quotas');
  }, pair);
  await expect(page.locator('.q-dial')).toHaveCount(2);
  const cards = await page.locator('.q-card').evaluateAll((cs) => cs.map((c) => {
    const r = c.getBoundingClientRect();
    return { w: r.width, h: r.height, meta: [...c.querySelectorAll('.q-meta')].some((m) => m.getClientRects().length > 0),
      rings: [...c.querySelectorAll('.q-dial')].map((d) => ({ top: d.getBoundingClientRect().top, svg: d.querySelector('svg').getBoundingClientRect().height })) };
  }));
  for (const c of cards) {
    expect(c.meta, `window labels missing in a ${Math.round(c.w)}x${Math.round(c.h)} card`).toBe(true);
    expect(c.rings[1].top, 'rings stacked').toBeGreaterThan(c.rings[0].top);
    for (const r of c.rings) expect(r.svg).toBeGreaterThan(10);
  }
});

// The Overview card has no rings, so the ring cards' height steps (details gone at 300 px, footer at 175 px) are not its
// own: it keeps its details and footer down to a 200 px card, as before the rings were sized per card, and only then
// drops them, with no line of text below the card at either height.
const overview = { windowDays: 30, updatedAt: NOW, totalCost: 42.5, currencyCode: 'USD', totalTokens: 1_250_000, providerCount: 2,
  subscriptions: [{ name: 'Claude', tokens: 900_000, cost: 30 }, { name: 'Codex', tokens: 350_000, cost: 12.5 }],
  topModels: [{ modelName: 'claude-sonnet', cost: 28 }] };

async function overviewAt(page, size) {
  await page.setViewportSize(size);
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, shortcuts: [], display: { idleReturnSec: 0 },
      pages: [{ id: 'q', title: 'Quotas', widgets: [{ id: 'q1', type: 'quotas', x: 0, y: 0, w: 12, h: 6, options: { rotate: false, pageSize: 0, showOverview: true, providers: ['claude'] } }] }] }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.w-quotas')).toHaveCount(1);
  await page.evaluate(async ({ q, ov }) => {
    const { D, emit } = await import('/panel/main.js');
    D.quotas = { providers: [q.providers[0]], overview: ov };
    emit('quotas');
  }, { q: pair, ov: overview });
  await expect(page.locator('.q-overview-card')).toHaveCount(1);
  return page.locator('.q-overview-card').evaluate((card) => {
    const R = (e) => e.getBoundingClientRect();
    const shown = (sel) => { const e = card.querySelector(sel); return !!e && e.getClientRects().length > 0 && R(e).height > 0; };
    const below = [...card.querySelectorAll('.q-head, .q-ov-stat, .q-detail, .q-foot')]
      .filter((e) => e.getClientRects().length > 0 && R(e).bottom > R(card).bottom + 1).map((e) => e.className);
    return { h: R(card).height, details: shown('.q-details'), foot: shown('.q-foot'), below };
  });
}

// side by side with Claude (213 and 293 px cards), and stacked above it in a narrow widget (235 px)
for (const size of [{ width: 1000, height: 240 }, { width: 1000, height: 320 }, { width: 400, height: 620 }]) {
  test(`the Overview card keeps its details and footer at ${size.width}x${size.height}`, async ({ page }) => {
    const c = await overviewAt(page, size);
    expect(c.h).toBeGreaterThan(200);
    expect(c.details, `details in a ${Math.round(c.h)}px card`).toBe(true);
    expect(c.foot, `footer in a ${Math.round(c.h)}px card`).toBe(true);
    expect(c.below).toEqual([]);
  });
}

test('the Overview card drops its details and footer only below 200px', async ({ page }) => {
  // a 188 px card
  const c = await overviewAt(page, { width: 1000, height: 215 });
  expect(c.h).toBeLessThanOrEqual(200);
  expect(c.details).toBe(false);
  expect(c.foot).toBe(false);
  expect(c.below).toEqual([]);
});
