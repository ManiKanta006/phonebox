// The Internet box widget: its views from /api/isp (the demo answers as the agent would, from a made-up box), what it
// says when something is missing, and Settings › Connections › Internet box, where the box itself grants the access.
const { test, expect } = require('@playwright/test');

const config = (options = {}, { enabled = true, language = 'en', size = { w: 6, h: 6 } } = {}) => ({
  night: { enabled: false }, rules: [], shortcuts: [], display: { language }, isp: { freebox: { enabled } },
  pages: [{ id: 'one', title: 'One', widgets: [{ id: 'fb', type: 'isp', x: 0, y: 0, ...size, options }] }],
});
async function open(page, cfg, at = '/panel/', paired = 'on') {
  await page.goto('/panel/');
  await page.evaluate(([c, p]) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(c)); localStorage.setItem('pb-demo-freebox', JSON.stringify(p)); }, [cfg, paired]);
  await page.goto(at);
  await page.reload();
}
const tile = (page) => page.locator('.w-isp');

test('the overview shows both rates, the line, the devices and the box', async ({ page }) => {
  await open(page, config());
  await expect(tile(page).locator('.ib-state')).toHaveText('Connected');
  await expect(tile(page).locator('.ib-rate.down')).toContainText(/MB\/s.*of 625 MB\/s/);
  await expect(tile(page).locator('.ib-foot')).toContainText('Devices online: 7');
  await expect(tile(page).locator('.ib-foot')).toContainText('58°C');
  await expect(tile(page).locator('.ib-plot path')).toHaveCount(2, { timeout: 12_000 }); // from the second reading on
});

test('the public addresses show only with the option', async ({ page }) => {
  await open(page, config({ show: 'connection' }));
  await expect(tile(page)).toContainText('Light received-17.4 dBm');
  await expect(tile(page)).not.toContainText('203.0.113.42');
  await open(page, config({ show: 'connection', ip: true }));
  await expect(tile(page)).toContainText('203.0.113.42');
});

test('one widget\'s option never shows the public addresses in another', async ({ page }) => {
  const cfg = config();
  cfg.pages[0].widgets = [['with', { ip: true }], ['without', {}]].map(([id, options], i) => (
    { id, type: 'isp', x: i * 6, y: 0, w: 6, h: 6, options: { show: 'connection', ...options } }));
  await open(page, cfg);
  await expect(tile(page)).toHaveCount(2);
  await expect(tile(page).first()).toContainText('203.0.113.42');
  await expect(tile(page).first()).toContainText('2001:db8:42::1');
  await expect(tile(page).last()).toContainText('Light received-17.4 dBm'); // drawn, from the same answer
  await expect(tile(page).last()).not.toContainText(/IPv[46]|203\.0\.113\.42|2001:db8/);
});

test('the devices show their own rates, and those that left only on demand', async ({ page }) => {
  await open(page, config({ show: 'devices' }));
  await expect(tile(page).locator('.ib-row')).toHaveCount(7);
  await expect(tile(page).locator('.ib-row').filter({ hasText: 'Living room TV' })).toContainText(/Wi-Fi · -52 dBm.*↓ .*MB\/s/);
  await open(page, config({ show: 'devices', offline: true }));
  await expect(tile(page).locator('.ib-row.gone')).toHaveCount(2);
});

test('ports, Wi-Fi, system and history', async ({ page }) => {
  await open(page, config({ show: 'ports' }));
  await expect(tile(page).locator('.ib-row')).toHaveCount(4);
  await expect(tile(page).locator('.ib-row').nth(1)).toContainText('1 Gbps · NAS · Errors: 3');
  await expect(tile(page).locator('.ib-row').nth(3)).toContainText('Nothing connected');
  await open(page, config({ show: 'wifi' }));
  await expect(tile(page).locator('.ib-band').nth(1)).toContainText('Channel 44 · 160 MHz · 12% busy');
  await expect(tile(page).locator('.ib-usage i.on')).toHaveCount(2);
  await open(page, config({ show: 'system' }));
  await expect(tile(page)).toContainText('Freebox Pop');
  await expect(tile(page)).toContainText('1,620 rpm');
  for (const [history, lines] of [['net', 2], ['ports', 4], ['temp', 2]]) {
    await open(page, config({ show: 'history', history, period: 'week' }));
    await expect(tile(page).locator('.ib-plot path')).toHaveCount(lines);
  }
});

test('the names of nearby networks show only in the widget with the option', async ({ page }) => {
  const cfg = config();
  cfg.pages[0].widgets = [['with', { near: true }], ['without', {}]].map(([id, options], i) => (
    { id, type: 'isp', x: i * 6, y: 0, w: 6, h: 6, options: { show: 'wifi', ...options } }));
  await open(page, cfg);
  await expect(tile(page).first()).toContainText('Neighbour');
  await expect(tile(page).last()).toContainText('Networks nearby: 11');
  await expect(tile(page).last()).not.toContainText('Neighbour');
});

test('the history names the real peak, not the highest mean of its line', async ({ page }) => {
  await open(page, config({ show: 'history' }));
  await expect(tile(page).locator('.ib-legend .down')).toContainText('max 75.1 MB/s');
  await open(page, config({ show: 'history', history: 'constructor', period: 'constructor' }));
  await expect(tile(page).locator('.ib-plot path')).toHaveCount(2);
});

test('an unknown view or provider falls back to what there is', async ({ page }) => {
  await open(page, config({ show: 'constructor', provider: 'constructor' }));
  await expect(tile(page).locator('.ib-body')).toHaveClass(/ib-overview/);
});

test('searching for Freebox finds the widget and its settings', async ({ page }) => {
  await open(page, config(), '/settings/#s/connections/isp');
  await expect(page.locator('#ispCard h3')).toHaveText('Internet box');
  await expect(page.locator('#ispCard')).toHaveAttribute('data-keywords', /freebox/);
  const entry = await page.evaluate(async () => (await (await fetch('/widgets.json')).json()).find((w) => w.type === 'isp'));
  expect(entry.category).toBe('Web & data');
  expect(entry.desc).toContain('Freebox');
});

test('it says what is missing', async ({ page }) => {
  await open(page, config({}, { enabled: false }));
  await expect(tile(page).locator('.empty')).toHaveText('Turn on the Freebox in Settings › Connections › Internet box');
  await open(page, config(), '/panel/', 'off');
  await expect(tile(page).locator('.empty')).toHaveText('Connect the Freebox in Settings › Connections › Internet box');
});

test('nothing runs out of the smallest tile, also in a long language', async ({ page }) => {
  for (const show of ['overview', 'connection', 'devices', 'ports', 'wifi', 'system', 'history']) {
    await open(page, config({ show }, { language: 'de', size: { w: 2, h: 2 } }));
    await expect(tile(page).locator('.ib-body > :not(.empty)').first()).toBeVisible();
    const wide = await tile(page).evaluate((el) => { const r = el.getBoundingClientRect(); return [...el.querySelectorAll('.ib-body > *')].filter((x) => x.getBoundingClientRect().right > r.right + 1).map((x) => x.className); });
    expect(wide, show).toEqual([]);
  }
});

test('Settings asks the box, waits for it, and can forget it', async ({ page }) => {
  await open(page, config(), '/settings/#s/connections/isp', 'off');
  const card = page.locator('#ispCard');
  await expect(card.locator('#freeboxDisconnect')).toBeHidden();
  await card.locator('#freeboxConnect').click();
  await expect(card.locator('#freeboxState')).toHaveText('Accept the request on the Freebox itself');
  await expect(card.locator('#freeboxState')).toHaveText('Connected', { timeout: 6000 });
  await card.locator('#freeboxDisconnect').click();
  await expect(card.locator('#freeboxState')).toHaveText('');
  await expect(card.locator('#freeboxDisconnect')).toBeHidden();
});

test('a state read before Forget never brings Connected back', async ({ page }) => {
  await open(page, config(), '/settings/#s/connections/isp');
  const card = page.locator('#ispCard');
  await expect(card.locator('#freeboxState')).toHaveText('Connected');
  await page.evaluate(() => {
    const real = window.fetch;
    window.fetch = async (url, init) => {
      const answer = await real(url, init);
      if (String(url).endsWith('/isp/freebox/pair') && init?.method === 'GET') await new Promise((go) => { window.letGo = go; });
      return answer;
    };
    window.late = readFreeboxPairing(); // as Revert does
  });
  await page.waitForFunction(() => window.letGo);
  await card.locator('#freeboxDisconnect').click();
  await expect(card.locator('#freeboxDisconnect')).toBeHidden();
  await page.evaluate(() => { window.letGo(); return window.late; });
  await expect(card.locator('#freeboxDisconnect')).toBeHidden();
  await expect(card.locator('#freeboxState')).toHaveText('');
});

test('a Forget that fails can be tried again', async ({ page }) => {
  await open(page, config(), '/settings/#s/connections/isp');
  const card = page.locator('#ispCard');
  await expect(card.locator('#freeboxState')).toHaveText('Connected');
  await page.evaluate(() => {
    const real = window.fetch;
    window.fetch = async (url, init) => {
      if (init?.method !== 'DELETE') return real(url, init);
      window.fetch = real;
      return new Response('', { status: 500 });
    };
  });
  await card.locator('#freeboxDisconnect').click();
  await expect(card.locator('#freeboxState')).not.toHaveText('Connected');
  await expect(card.locator('#freeboxDisconnect')).toBeVisible();
  await card.locator('#freeboxDisconnect').click();
  await expect(card.locator('#freeboxDisconnect')).toBeHidden();
});
