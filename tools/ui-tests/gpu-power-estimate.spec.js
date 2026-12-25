// A card that tells its load and power limit but not its power: an estimate on the tile, and nowhere else (#644).
const { test, expect } = require('@playwright/test');

test('the estimate is text only, and never replaces a reading', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en', idleReturnSec: 0 },
      pages: [{ id: 'p', title: 'P', widgets: [{ id: 'g', type: 'stat', x: 0, y: 0, w: 4, h: 3, options: { metric: 'gpu' } }, { id: 'w', type: 'stat', x: 4, y: 0, w: 4, h: 3, options: { metric: 'gpupower' } }] }] }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.w')).toHaveCount(2);
  const text = await page.evaluate(async () => {
    const { gpuPower } = await import('/panel/main.js');
    return [
      { util: 45, powerLimit: 115 }, { util: 130, powerLimit: 100 }, { util: 45, powerLimit: 115, power: 61.4 }, { util: 45, powerLimit: 115, powerPct: 40 },
      { util: 3, powerLimit: 115 }, { util: 45 }, { powerLimit: 115 }, null,
    ].map(gpuPower);
  });
  expect(text).toEqual(['≈ 52 W', '≈ 100 W', '61 W', '40% power', null, null, null, null]);

  // on the tile, while the power metric and its history still say that there is no reading
  const seen = await page.evaluate(async () => {
    const m = await import('/panel/main.js');
    const gpu = { name: 'NVIDIA GeForce RTX 4060', util: 45, temp: 50, power: null, powerPct: null, powerLimit: 115 };
    const s = { ...m.D.state, ts: Date.now() + 500, events: [], pc: { ...m.D.state.pc, seq: (m.D.state.pc.seq ?? 0) + 1000, gpu, gpus: [gpu] } };
    m.applyState(s);
    return { gpu: document.querySelector('[data-wid="g"]').textContent, power: document.querySelector('[data-wid="w"]').textContent, history: m.hist.gpupower[m.hist.gpupower.length - 1] };
  });
  expect(seen.gpu).toContain('≈ 52 W');
  expect(seen.power).not.toContain('52');
  expect(seen.power).toContain('No power data');
  expect(seen.history).toBe(0); // what "no reading" has always been there
});
