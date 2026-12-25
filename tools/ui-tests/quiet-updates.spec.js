// A reading that says the same as the one before must not touch the page: each new text node lays the whole panel out
// again, once a second, on a phone that is on all day.
const { test, expect } = require('@playwright/test');

const w = (type, x, y, options = {}) => ({ id: `${type}-${x}-${y}`, type, x, y, w: 3, h: 2, options });

test('the same state again changes nothing in the computer\'s tiles and the status line', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate((cfg) => localStorage.setItem('pb-demo-config', JSON.stringify(cfg)), {
    night: { enabled: false }, rules: [], display: { language: 'en' },
    pages: [{ id: 'one', title: 'One', enabled: true, widgets: [
      w('stat', 0, 0, { metric: 'cpu' }), w('stat', 3, 0, { metric: 'gpu' }), w('stat', 6, 0, { metric: 'ram' }), w('gauge', 9, 0, { metric: 'cpu' }),
      w('meters', 0, 2), w('clock', 3, 2, { weather: false }), w('gauge', 6, 2, { metric: 'disk' }),
    ] }],
  });
  await page.goto('/panel/');
  await expect(page.locator('.w-meters .meter').first()).toBeVisible();
  await expect(page.locator('.w-stat')).toHaveCount(3);
  await expect(page.locator('.w-clock .status b, .w-clock .status span').first()).toBeVisible();
  const changes = await page.evaluate(async () => {
    const { emit } = await import('/panel/main.js');
    emit('state');
    const seen = [];
    const watch = new MutationObserver((list) => seen.push(...list.map((m) => `${m.target.closest?.('.w')?.className || m.target.parentElement?.className}: ${m.target.className || m.target.nodeName}`)));
    for (const el of document.querySelectorAll('.w')) watch.observe(el, { childList: true, characterData: true, subtree: true });
    emit('state'); emit('state');
    seen.push(...watch.takeRecords().map((m) => `${m.target.closest?.('.w')?.className}: ${m.target.className || m.target.nodeName}`));
    watch.disconnect();
    return seen;
  });
  expect(changes).toEqual([]);
});

test('a status line in another width is drawn again', async ({ page }) => {
  await page.goto('/panel/');
  const kept = await page.evaluate(async () => {
    const { renderStatus } = await import('/panel/main.js');
    const el = document.createElement('div'); el.style.width = '400px'; document.body.append(el);
    renderStatus(el, {}); renderStatus(el, {}); // the empty line had no height yet
    const first = el.firstChild;
    renderStatus(el, {}); const same = el.firstChild === first;
    el.style.width = '90px';
    await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
    renderStatus(el, {}); const other = el.firstChild !== first;
    el.remove();
    return { same, other };
  });
  expect(kept).toEqual({ same: true, other: true });
});

test('a centered clock shows its quota readings again when its card gets wider', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate((cfg) => localStorage.setItem('pb-demo-config', JSON.stringify(cfg)), {
    night: { enabled: false }, rules: [], display: { language: 'en' },
    pages: [{ id: 'one', title: 'One', enabled: true, widgets: [w('clock', 0, 0, { weather: false, align: 'center' })] }],
  });
  await page.goto('/panel/');
  const card = page.locator('.w-clock'), quotas = card.locator('.status .qm');
  const width = (px) => card.evaluate((el, px) => { el.style.width = px; }, px);
  await width('600px');
  await expect(quotas.first()).toBeVisible();
  const all = await quotas.count();
  await width('150px');
  await expect(quotas).toHaveCount(0);
  await width('600px');
  await expect(quotas).toHaveCount(all);
});
