// The Notifications widget says how many notifications are new, marks them, and, with its option on, tells it on the page
// dots and the night screen as well (#991).
const { test, expect } = require('@playwright/test');

const inbox = (options = {}) => ({ id: 'n', type: 'inbox', x: 0, y: 0, w: 6, h: 4, options });

async function open(page, options, notes) {
  await page.goto('/panel/style.css');
  await page.evaluate(([widget, notes]) => {
    localStorage.clear();
    if (notes) localStorage.setItem('notes', JSON.stringify(notes));
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en', idleReturnSec: 0, notifySound: false },
      pages: [
        { id: 'home', title: 'Home', enabled: true, widgets: [{ id: 'c', type: 'clock', x: 0, y: 0, w: 6, h: 3, options: { weather: false } }] },
        { id: 'news', title: 'News', enabled: true, widgets: [widget] },
      ],
    }));
  }, [inbox(options), notes]);
  await start(page);
}
async function start(page) {
  await page.goto('/panel/');
  await expect(page.locator('#dots .dot')).toHaveCount(2);
  await expect.poll(() => page.evaluate(async () => (await import('/panel/main.js')).pushVersion)).not.toBeNull();
}
const send = (page, ...list) => page.evaluate(async (list) => {
  const main = await import('/panel/main.js');
  for (const data of list) main.handleEvent({ kind: 'notify', data });
}, list);
const go = (page, i) => page.evaluate(async (i) => (await import('/panel/main.js')).goPage(i, true), i);

test('new notifications are counted and marked until the widget has shown them for a moment', async ({ page }) => {
  await open(page);
  await send(page, { title: 'Site down', level: 'error' }, { title: 'Backup done', level: 'ok' });
  const box = page.locator('.w-inbox');
  await expect(box.locator('.ib-n')).toHaveText('2');
  await expect(box.locator('.ib-wrap.ib-new')).toHaveCount(2);
  // not in sight on this page: still new, and kept over a new start
  await page.waitForTimeout(3500);
  await start(page);
  await expect(box.locator('.ib-n')).toHaveText('2');
  // the option is off: nothing on the dots
  await expect(page.locator('#dots .dot.has-alert')).toHaveCount(0);

  await go(page, 1);
  await page.evaluate(async () => { const m = await import('/panel/main.js'); for (let i = 0; i < 6; i++) m.emit('tick'); });
  await expect(box.locator('.ib-wrap.ib-new')).toHaveCount(2); // a glance in passing is not enough
  // behind the overview of all pages it is not in sight
  await page.evaluate(async () => (await import('/panel/main.js')).openOverview());
  await page.waitForTimeout(4500);
  await expect(box.locator('.ib-n')).toHaveText('2');
  await page.evaluate(async () => (await import('/panel/main.js')).closeOverview());
  await expect(box.locator('.ib-n')).toHaveText('', { timeout: 8000 });
  await expect(box.locator('.ib-wrap')).toHaveCount(2);
  await expect(box.locator('.ib-wrap.ib-new')).toHaveCount(0);

  await send(page, { title: 'Again', level: 'warn' });
  await expect(box.locator('.ib-n')).toHaveText('1');
  await box.locator('.ib-i').first().click();
  await expect(box.locator('.ib-n')).toHaveText('', { timeout: 1000 });
  await start(page);
  await expect(box.locator('.ib-wrap')).toHaveCount(3);
  await expect(box.locator('.ib-n')).toHaveText('');
});

test('notifications stored before this version count as read', async ({ page }) => {
  await open(page, {}, [{ title: 'Old', text: '', level: 'error', at: 1700000000000 }]);
  await expect(page.locator('.w-inbox .ib-wrap')).toHaveCount(1);
  await expect(page.locator('.w-inbox .ib-n')).toHaveText('');
});

test('with the option on, unread warnings and errors show on the page\'s dot and the night screen', async ({ page }) => {
  await open(page, { tellUnread: true });
  const dot = page.locator('#dots .dot').nth(1), night = page.locator('#nNotes');
  await send(page, { title: 'Just so you know', level: 'info' });
  await expect(page.locator('.w-inbox .ib-n')).toHaveText('1');
  await expect(dot).not.toHaveClass(/has-alert/);

  await send(page, { title: 'Disk nearly full', level: 'warn' }, { title: 'Site down', level: 'error' });
  await expect(dot).toHaveClass(/has-alert/);
  await expect(dot).toHaveAttribute('aria-label', '2 · News · 2 unread');
  await expect(page.locator('#dots .dot').first()).not.toHaveClass(/has-alert/);
  await page.evaluate(async () => (await import('/panel/main.js')).setAod(true));
  await expect(night).toBeVisible();
  await expect(night).toHaveText('2'); // the number only, never what a notification says
  // a widget in sight behind the night screen is not seen
  await go(page, 1);
  await page.waitForTimeout(3500);
  await expect(night).toHaveText('2');

  await page.evaluate(async () => (await import('/panel/main.js')).setAod(false));
  await expect(dot).not.toHaveClass(/has-alert/, { timeout: 8000 });
  await expect(dot).toHaveAttribute('aria-label', '2 · News');
  await expect(night).toBeHidden();
});

test('a level that is not a word does not stop the panel, sent now or kept from before', async ({ page }) => {
  const odd = { toString: null, valueOf: null };
  await open(page, { tellUnread: true }, [{ title: 'Kept', text: '', level: odd, at: 1700000000000, isNew: true }]);
  await send(page, { title: 'Sent', level: odd }, { title: 'Real', level: 'error' });
  await expect(page.locator('.w-inbox .ib-wrap')).toHaveCount(3);
  await expect(page.locator('#dots .dot').nth(1)).toHaveAttribute('aria-label', '2 · News · 1 unread');
  await start(page);
  await expect(page.locator('.w-inbox .ib-wrap')).toHaveCount(3);
});

test('each notification has its own time in sight, and the night screen is not part of it', async ({ page }) => {
  await open(page);
  await send(page, { title: 'First' });
  await go(page, 1);
  await page.waitForTimeout(1500);
  await page.evaluate(async () => (await import('/panel/main.js')).setAod(true));
  await page.waitForTimeout(3500);
  await page.evaluate(async () => { const m = await import('/panel/main.js'); m.setAod(false); m.emit('tick'); });
  await expect(page.locator('.w-inbox .ib-n')).toHaveText('1');
  // notifications that keep coming do not hold the earlier one back
  await send(page, { title: 'Second' });
  await expect(page.locator('.w-inbox .ib-n')).toHaveText('2');
  await expect(page.locator('.w-inbox .ib-n')).toHaveText('1', { timeout: 6000 });
  await expect(page.locator('.w-inbox .ib-wrap.ib-new')).toContainText('Second');
});
