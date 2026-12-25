const { test, expect } = require('@playwright/test');

async function show(page, options = {}) {
  await page.goto('/panel/style.css');
  await page.evaluate((options) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [],
      pages: [{ id: 'games-page', title: 'Games', widgets: [{ id: 'games', type: 'games', x: 0, y: 0, w: 12, h: 6, options }] }],
    }));
  }, options);
  await page.goto('/panel/');
  await expect(page.locator('[data-id="games-page"] .w-games')).toBeVisible();
}

test('RTSS buttons work and keep their DOM element identity across state updates', async ({ page }) => {
  await show(page, { source: 'rtss' });
  const w = page.locator('[data-id="games-page"] .w-games');

  const btnMeasure = w.locator('[data-rtss-action="measure"]');
  const btnPause = w.locator('[data-rtss-action="pause"]');
  const btnNew = w.locator('[data-rtss-action="new"]');

  await expect(btnMeasure).toBeVisible();
  await expect(btnPause).toBeDisabled();
  await expect(btnNew).toBeEnabled();

  // Save original DOM element references before any updates.
  await page.evaluate(() => {
    window.__rtssBtnM = document.querySelector('[data-rtss-action="measure"]');
    window.__rtssBtnP = document.querySelector('[data-rtss-action="pause"]');
    window.__rtssBtnN = document.querySelector('[data-rtss-action="new"]');
  });

  // Measure -> Measuring state; Pause becomes enabled.
  await btnMeasure.click();
  await expect(w.locator('.gm-rtss-state')).toHaveText('Measuring');
  await expect(btnPause).toBeEnabled();
  await expect(btnMeasure).toHaveAttribute('aria-pressed', 'true');

  // Wait for an observable state update (elapsed measurement timer) before checking DOM identity.
  await expect(w.locator('.gm-tags')).toContainText(/\d+:\d{2}/);
  const sameAfterTick = await page.evaluate(() => (
    document.querySelector('[data-rtss-action="measure"]') === window.__rtssBtnM
    && document.querySelector('[data-rtss-action="pause"]') === window.__rtssBtnP
    && document.querySelector('[data-rtss-action="new"]') === window.__rtssBtnN
  ));
  expect(sameAfterTick).toBe(true);

  // Pause -> Paused state.
  await btnPause.click();
  await expect(w.locator('.gm-rtss-state')).toHaveText('Paused');
  await expect(btnPause).toHaveAttribute('aria-pressed', 'true');

  // New -> Idle state and clears stats.
  await btnNew.click();
  await expect(w.locator('.gm-rtss-state')).toHaveText('Idle');
  await expect(btnPause).toBeDisabled();

  const sameAfterNew = await page.evaluate(() => (
    document.querySelector('[data-rtss-action="measure"]') === window.__rtssBtnM
    && document.querySelector('[data-rtss-action="pause"]') === window.__rtssBtnP
    && document.querySelector('[data-rtss-action="new"]') === window.__rtssBtnN
  ));
  expect(sameAfterNew).toBe(true);
});

test('RTSS not_running state renders translated text from status code', async ({ page }) => {
  await page.addInitScript(() => {
    window.__demoRtss = {
      status: 'not_running',
      message: '',
      state: 'idle',
      fps: null,
      frameTimeMs: null,
      avg: null,
      low1: null,
      low01: null,
      max: null,
      app: null,
      processId: null,
      samples: 0,
      measuredSec: 0,
      hist: [],
      updatedAt: Date.now(),
    };
  });
  await show(page, { source: 'rtss' });
  const w = page.locator('[data-id="games-page"] .w-games');
  await expect(w.locator('.gm-rtss-note')).toHaveText('RTSS not running');
});

test('collector mode still renders FPS and painted chart after drawChart update', async ({ page }) => {
  await show(page);
  await page.evaluate(async () => {
    await fetch('/api/push/game', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        on: true, t: Date.now(),
        g: { id: 730, n: 'Counter-Strike 2', exe: 'cs2', store: 'Steam', appid: 730, img: '', icon: '', start: Date.now() - 60000, steamMin: 1200 },
        front: true, fps: 144, ft: 6.9, low1: 120, low01: 100, avg: 140, max: 180, min: 90, api: 'DXGI',
        hist: Array.from({ length: 60 }, (_, i) => 130 + (i % 20)),
        cpu: 12, ram: 3.2, gpu: 55, sec: 60, today: 600,
        week: [], recent: [], background: [],
      }),
    });
  });
  const w = page.locator('[data-id="games-page"] .w-games');
  await expect(w.locator('.gm-name')).toHaveText('Counter-Strike 2');
  await expect(w.locator('.gm-fps')).toHaveText('144');
  await expect.poll(() => w.locator('.gm-canvas').evaluate((cv) => {
    const ctx = cv.getContext('2d');
    if (!ctx || !cv.width) return 0;
    const data = ctx.getImageData(0, 0, cv.width, cv.height).data;
    let painted = 0;
    for (let i = 3; i < data.length; i += 4) if (data[i] > 0) painted++;
    return painted;
  })).toBeGreaterThan(100);
});
