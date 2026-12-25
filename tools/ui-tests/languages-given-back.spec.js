// The panel keeps only its own language's texts once it has settled; another language chosen later loads the page again.
const { test, expect } = require('@playwright/test');

const languages = (page) => page.evaluate(() => ['STRINGS', 'CATALOG', 'PANEL'].map((d) => Object.keys(window.PhoneBoxI18n[d]).filter((l) => l !== 'en').join()));

test('a settled panel holds its own language only, and still changes to another', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.setItem('pb-lang', 'de');
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [], display: { language: 'de' },
      pages: [{ id: 'one', title: 'Eins', enabled: true, widgets: [{ id: 'm', type: 'meters', x: 0, y: 0, w: 3, h: 2, options: {} }] }] }));
  });
  await page.clock.install();
  await page.goto('/panel/');
  await expect(page.locator('.w-meters')).toBeVisible();
  await page.waitForFunction(() => window.__pbLocalesReady === true);
  expect((await languages(page))[0].split(',').length).toBeGreaterThan(20);
  const before = await page.evaluate(() => [PhoneBoxI18n.t('panel.close'), PhoneBoxI18n.tp('RAM'), PhoneBoxI18n.tc('Clock')]);

  await page.clock.fastForward(6 * 60000);
  await expect.poll(() => languages(page)).toEqual(['de', 'de', 'de']);
  expect(await page.evaluate(() => [PhoneBoxI18n.t('panel.close'), PhoneBoxI18n.tp('RAM'), PhoneBoxI18n.tc('Clock')])).toEqual(before);

  // English is always there and needs no new start; a language that is gone does, and is on screen after it
  await page.evaluate(() => { window.sameLoad = true; PhoneBoxI18n.setLang('en'); PhoneBoxI18n.setLang('de'); });
  expect(await page.evaluate(() => window.sameLoad)).toBe(true);
  await page.evaluate(() => {
    const cfg = JSON.parse(localStorage.getItem('pb-demo-config')); cfg.display.language = 'fr';
    localStorage.setItem('pb-demo-config', JSON.stringify(cfg));
  });
  await Promise.all([page.waitForEvent('load'), page.evaluate(() => { PhoneBoxI18n.setLang('fr'); })]);
  await expect(page.locator('html')).toHaveAttribute('lang', 'fr');
  expect(await page.evaluate(() => [window.sameLoad, PhoneBoxI18n.t('panel.close')])).toEqual([undefined, 'Fermer']);
});
