// LCD image retention (#642): the open page swaps its widgets' places left to right every ten minutes, never the widgets.
const { test, expect } = require('@playwright/test');

const note = (id, x, y, w, h) => ({ id, type: 'note', x, y, w, h, options: { text: id } });
async function show(page, display) {
  await page.clock.install({ time: new Date('2026-01-01T12:00:05Z') });
  await page.goto('/panel/style.css');
  await page.evaluate(([display, widgets]) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [], shortcuts: [],
      display: { language: 'en', idleReturnSec: 0, ...display },
      pages: [{ id: 'one', title: 'One', widgets }, { id: 'two', title: 'Two', widgets: [{ ...widgets[0], id: 'other' }] }] }));
  }, [display, [note('wide', 0, 0, 8, 3), note('small', 8, 0, 4, 3),
    { id: 'st', type: 'stack', x: 0, y: 3, w: 3, h: 3, options: { interval: 0, widgets: [{ type: 'note', options: { text: 'in the stack' } }] } }]]);
  await page.goto('/panel/');
  await expect(page.locator('[data-wid="wide"]')).toBeVisible();
  await expect(page.locator('body')).not.toHaveClass(/night/);
  await expect(page.locator('body')).toHaveClass(/shifted/); // its first second is counted: the clock may jump now
}
const places = (page) => page.evaluate(() => Object.fromEntries([...document.querySelectorAll('#pager [data-wid]')].map((e) => [e.dataset.wid, e.style.gridArea.replace(/\s+/g, ' ')])));
const own = { wide: '1 / 1 / span 3 / span 8', small: '1 / 9 / span 3 / span 4', st: '4 / 1 / span 3 / span 3', other: '1 / 1 / span 3 / span 8' };
const swapped = { ...own, wide: '1 / 5 / span 3 / span 8', small: '1 / 1 / span 3 / span 4', st: '4 / 10 / span 3 / span 3' };

test('off by default: the places stay', async ({ page }) => {
  await show(page, { pixelShift: true });
  await page.clock.fastForward(610_000);
  expect(await places(page)).toEqual(own);
});

for (const language of ['en', 'ar']) {
  test(`every ten minutes the open page swaps its places, and nothing inside them (${language})`, async ({ page }) => {
    await show(page, { lcdRetention: true, language });
    const inside = () => page.locator('#pager .page').first().locator('[data-wid]').evaluateAll((all) => all.map((e) => e.innerHTML));
    const before = await inside();
    expect(await places(page)).toEqual(own);
    await page.clock.fastForward(605_000);
    await expect.poll(() => places(page)).toEqual(swapped);
    expect(await inside()).toEqual(before);
    await page.clock.fastForward(600_000);
    await expect.poll(() => places(page)).toEqual(own);
  });
}

test('a touch holds it back, another page starts the count again, and switching it off puts all back', async ({ page }) => {
  await show(page, { lcdRetention: true });
  await page.clock.fastForward(590_000);
  await page.mouse.click(600, 260); // an empty part of the page
  await page.clock.fastForward(20_000);
  expect(await places(page)).toEqual(own);
  await page.clock.fastForward(20_000);
  await expect.poll(() => places(page)).toEqual(swapped);

  await page.evaluate(async () => (await import('/panel/main.js')).goPage(1, true));
  await page.clock.fastForward(2_000);
  await expect.poll(() => places(page)).toEqual(own);
  await page.evaluate(async () => (await import('/panel/main.js')).goPage(0, true));
  await page.clock.fastForward(2_000);
  await page.clock.fastForward(590_000);
  expect(await places(page)).toEqual(own);
  await page.clock.fastForward(40_000);
  await expect.poll(() => places(page)).toEqual(swapped);

  await page.evaluate(async () => { const m = await import('/panel/main.js'); m.cfg.display.lcdRetention = false; m.applyBurnIn(); });
  expect(await places(page)).toEqual(own);
});

test('cards being moved are in their own places, and stay there for a while after Done', async ({ page }) => {
  await show(page, { lcdRetention: true });
  await page.clock.fastForward(605_000);
  await expect.poll(() => places(page)).toEqual(swapped);
  await page.evaluate(() => document.body.classList.add('card-edit'));
  await page.clock.fastForward(2_000);
  expect(await places(page)).toEqual(own);
  await page.evaluate(() => document.body.classList.remove('card-edit'));
  await page.mouse.click(600, 260);
  await page.clock.fastForward(10_000);
  expect(await places(page)).toEqual(own);
  await page.clock.fastForward(25_000);
  await expect.poll(() => places(page)).toEqual(swapped);
});

test('the shift that comes with it waits for the finger too', async ({ page }) => {
  await show(page, { lcdRetention: true });
  const shift = () => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--shift-x') + getComputedStyle(document.documentElement).getPropertyValue('--shift-y'));
  await page.clock.fastForward(110_000);
  const before = await shift();
  await page.mouse.click(600, 260);
  await page.clock.fastForward(15_000);
  expect(await shift()).toBe(before);
  await page.clock.fastForward(20_000);
  await expect.poll(shift).not.toBe(before);
});
