// A changed setting builds only the widgets it touches: the others keep their box, their frame and their state.
const { test, expect } = require('@playwright/test');

const page1 = () => ({ id: 'one', title: 'One', enabled: true, widgets: [
  { id: 'c', type: 'clock', x: 0, y: 0, w: 4, h: 2, options: {} },
  { id: 'n', type: 'note', x: 4, y: 0, w: 4, h: 2, options: { text: 'Before' } },
  { id: 'h', type: 'html', x: 8, y: 0, w: 4, h: 2, options: { html: '<p>frame</p>' } },
  { id: 'l', type: 'checklist', x: 4, y: 2, w: 4, h: 2, options: { items: ['A'] } }] });
const page2 = () => ({ id: 'two', title: 'Two', enabled: true, widgets: [{ id: 'c', type: 'clock', x: 0, y: 0, w: 4, h: 2, options: {} }] });

async function open(page) {
  await page.goto('/panel/style.css');
  await page.evaluate((pages) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [], shortcuts: [], display: { idleReturnSec: 0, language: 'en' }, pages }));
  }, [page1(), page2()]);
  await page.goto('/panel/');
  await expect(page.locator('.w')).toHaveCount(5);
  await expect(page.locator('.w-html iframe')).toHaveCount(1);
  await page.waitForTimeout(500);
  await page.evaluate(() => {
    window.__loads = 0;
    document.querySelector('.w-html iframe').addEventListener('load', () => { window.__loads++; });
    document.querySelectorAll('.w').forEach((el) => { el.__old = true; });
  });
}

/** Applies a change to a fresh copy of the settings, as a save does, and says which boxes are still the old ones. */
const change = (page, edit) => page.evaluate(async (src) => {
  const m = await import('/panel/main.js');
  const next = JSON.parse(JSON.stringify({ pages: m.cfg.pages, display: m.cfg.display }));
  (0, eval)('(' + src + ')')(next);
  Object.assign(m.cfg, next);
  m.buildLayout();
  await new Promise((r) => setTimeout(r, 100));
  return {
    kept: [...document.querySelectorAll('.grid > .w')].map((el) => `${el.closest('.page').dataset.id}/${el.dataset.wid}:${el.__old ? 'kept' : 'new'}`),
    samePage: m.mounted.every((x) => m.pages[x.pi] === x.ctx.page),
    inOrder: m.mounted.map((x) => x.ctx.box).every((el, i) => el === document.querySelectorAll('.grid > .w')[i]),
    loads: window.__loads,
  };
}, edit.toString());

test('one changed option builds one widget, in its old place', async ({ page }) => {
  await open(page);
  const r = await change(page, (c) => { c.pages[0].widgets[1].options.text = 'After'; });
  expect(r.kept).toEqual(['one/c:kept', 'one/n:new', 'one/h:kept', 'one/l:kept', 'two/c:kept']);
  expect(r).toMatchObject({ samePage: true, inOrder: true, loads: 0 });
  await expect(page.locator('.w-note')).toContainText('After');
});

test('a kept widget still hears of new data, and knows that its page is in sight', async ({ page }) => {
  await open(page);
  await change(page, (c) => { c.pages[0].widgets[1].options.text = 'After'; });
  const clock = page.locator('[data-id="one"] .w-clock .clock');
  const before = await clock.innerHTML();
  await expect.poll(() => clock.innerHTML(), { timeout: 70_000 }).not.toBe(before);
  expect(await page.evaluate(async () => { const m = await import('/panel/main.js'); return m.mounted[0].ctx.page === m.pages[m.curPage]; })).toBe(true);
});

test('a note edited on the phone is not taken for the one it was built as', async ({ page }) => {
  await open(page);
  // the phone's own save leaves the new text in the widget; Settings then goes back to the old text
  const r = await change(page, (c) => { c.pages[0].widgets[3].options.items = ['A', 'B']; });
  expect(r.kept[1]).toBe('one/n:kept');
  await page.evaluate(async () => {
    const m = await import('/panel/main.js');
    m.cfg.pages = JSON.parse(JSON.stringify(m.cfg.pages)); // the saved settings still say "Before"
    m.mounted[1].ctx.o.text = 'Edited';
  });
  const r2 = await change(page, (c) => { c.pages[0].widgets[3].options.items = ['A']; });
  expect(r2.kept[1]).toBe('one/n:new');
  await expect(page.locator('.w-note')).toContainText('Before');
});

test('added, removed and moved widgets leave the others alone', async ({ page }) => {
  await open(page);
  const r = await change(page, (c) => {
    c.pages[0].widgets.splice(1, 1);
    c.pages[0].widgets.splice(1, 0, { id: 'x', type: 'note', x: 4, y: 0, w: 2, h: 2, options: { text: 'New' } });
    c.pages[0].widgets[3].y = 3;
  });
  expect(r.kept).toEqual(['one/c:kept', 'one/x:new', 'one/h:kept', 'one/l:new', 'two/c:kept']);
  expect(r).toMatchObject({ samePage: true, inOrder: true, loads: 0 });
  await expect(page.locator('[data-wid="l"]')).toHaveCSS('grid-row-start', '4');
});

test('a rebuilt widget takes the cells a hidden one gave away', async ({ page }) => {
  await open(page);
  await page.evaluate(async () => {
    const m = await import('/panel/main.js');
    m.mounted[1].ctx.box.hidden = true;
    m.reflowPage(0);
  });
  await expect(page.locator('[data-wid="l"]')).toHaveCSS('grid-row-start', '1');
  const r = await change(page, (c) => { c.pages[0].widgets[3].options.items = ['A', 'B']; });
  expect(r.kept).toContain('one/n:kept');
  expect(r.kept).toContain('one/l:new');
  await expect(page.locator('[data-wid="l"]')).toHaveCSS('grid-row-start', '1');
});

test('a changed shortcut builds only the widgets that show shortcuts', async ({ page }) => {
  await open(page);
  const card = (id, type, options) => ({ id, type, enabled: true, options });
  await page.evaluate((extra) => { window.__extra = extra; }, [
    { id: 'k', type: 'shortcuts', x: 0, y: 2, w: 2, h: 2, options: {} }, { id: 'b', type: 'button', x: 2, y: 2, w: 2, h: 2, options: { id: 'a' } },
    { id: 's', type: 'stack', x: 8, y: 2, w: 2, h: 2, options: { widgets: JSON.stringify([card('1', 'clock', {}), card('2', 'button', { id: 'a' })]) } },
    { id: 't', type: 'stack', x: 10, y: 2, w: 2, h: 2, options: { widgets: [card('1', 'clock', {}), card('2', 'pagebuttons', {})] } },
    { id: 'u', type: 'stack', x: 0, y: 4, w: 2, h: 2, options: { widgets: 'clock,button' } },
    { id: 'v', type: 'stack', x: 2, y: 4, w: 2, h: 2, options: { widgets: 'clock\nbutton' } }]);
  await change(page, (c) => { c.pages[0].widgets.push(...window.__extra); });
  await page.evaluate(async () => {
    const m = await import('/panel/main.js');
    m.cfg.shortcuts = [{ id: 'a', label: 'Old', icon: 'A', action: 'open', target: 'x' }];
    m.buildLayout();
    document.querySelectorAll('.w').forEach((el) => { el.__old = true; });
    m.cfg.shortcuts = [{ id: 'a', label: 'Renamed', icon: 'A', action: 'open', target: 'x' }];
  });
  const r = await change(page, () => {});
  expect(r.kept).toEqual(['one/c:kept', 'one/n:kept', 'one/h:kept', 'one/l:kept', 'one/k:new', 'one/b:new', 'one/s:new', 'one/t:kept', 'one/u:new', 'one/v:new', 'two/c:kept']);
  expect(r).toMatchObject({ samePage: true, inOrder: true, loads: 0 });
  await expect(page.locator('[data-wid="b"]')).toContainText('Renamed');
});

for (const [what, edit] of [
  ['the theme', (c) => { c.display.theme = 'amoled'; }],
  ['the order of the pages', (c) => { c.pages.reverse(); }],
  ['another page', (c) => { c.pages.push({ id: 'three', title: 'Three', enabled: true, widgets: [] }); }],
  ['the look of a page', (c) => { c.pages[0].appearance = { style: 'glass' }; }],
  ['the order of the widgets', (c) => { c.pages[0].widgets.reverse(); }],
  ['two widgets with one id', (c) => { c.pages[0].widgets[1].id = 'c'; }],
]) test(`a change of ${what} builds everything again`, async ({ page }) => {
  await open(page);
  const r = await change(page, edit);
  expect(r.kept).toHaveLength(5);
  expect(r.kept.filter((x) => x.endsWith(':kept'))).toEqual([]);
  expect(r).toMatchObject({ samePage: true, inOrder: true });
});
