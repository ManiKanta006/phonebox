const { test, expect } = require('@playwright/test');

// Streaks on the checklist: a daily list that also counts the days in a row each row was ticked.
const NOON = new Date('2026-03-10T12:00:00');

async function open(page, options, state, display) {
  await page.clock.setFixedTime(NOON);
  await page.goto('/panel/style.css');
  await page.evaluate(({ options, state, display }) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, ...(display ? { display } : {}), pages: [{ id: 'test', title: 'Test', enabled: true, widgets: [{ id: 'cl', type: 'checklist', x: 0, y: 0, w: 12, h: 6, options }] }], shortcuts: [] }));
    if (state) localStorage.setItem('cl:test/cl', JSON.stringify(state));
  }, { options, state, display });
  await page.goto('/panel/');
  await expect(page.locator('.cl-i').first()).toBeVisible();
}
const TODAY = Date.UTC(2026, 2, 10) / 864e5;
const runs = (page) => page.locator('.cl-run');
const saved = (page) => page.evaluate(() => JSON.parse(localStorage.getItem('cl:test/cl')));
// the panel opened again `days` days after the first time, or before it
const later = async (page, days) => {
  await page.clock.setFixedTime(new Date(NOON.getTime() + days * 864e5));
  await page.reload();
  await expect(page.locator('.cl-i').first()).toBeVisible();
};

test('a streak grows day by day, survives an unfinished day and restarts after a missed one', async ({ page }) => {
  const errors = []; page.on('pageerror', (e) => errors.push(String(e)));
  await open(page, { items: 'Walk\nRead', streaks: true });
  const walk = page.locator('.cl-i').nth(0);
  await expect(walk.locator('.cl-run')).toHaveText('0');
  await walk.click();
  await expect(walk.locator('.cl-run')).toHaveText('1');
  await later(page, 1);
  await expect(walk).not.toHaveClass(/done/);
  await expect(walk.locator('.cl-run')).toHaveText('1');
  await walk.click();
  await expect(walk.locator('.cl-run')).toHaveText('2');
  // a tick taken back leaves yesterday's streak
  await walk.click();
  await expect(walk.locator('.cl-run')).toHaveText('1');
  await walk.click();
  await expect(walk.locator('.cl-run')).toHaveText('2');
  await expect(walk.locator('.cl-days .on')).toHaveCount(2);
  await later(page, 3);
  await expect(walk.locator('.cl-run')).toHaveText('0');
  await walk.click();
  await expect(walk.locator('.cl-run')).toHaveText('1');
  await expect(walk.locator('.cl-days .on')).toHaveCount(3);
  await expect(page.locator('.cl-i').nth(1).locator('.cl-run')).toHaveText('0');
  expect(errors).toEqual([]);
});

test('a streak follows its row when the list is reordered', async ({ page }) => {
  const streak = { end: TODAY - 1, run: 40, days: [TODAY - 2, TODAY - 1] };
  await open(page, { items: 'Read\nCall home\nWalk', streaks: true }, { day: 'Mon Mar 09 2026', done: [0], items: ['Walk', 'Read'], streaks: [streak, null] });
  await expect(page.locator('.cl-run')).toHaveText(['0', '0', '40']);
  await page.locator('.cl-i').nth(2).click();
  await expect(page.locator('.cl-run')).toHaveText(['0', '0', '41']);
});

test('without the option, or without the daily reset, the list looks as before', async ({ page }) => {
  await open(page, { items: 'Walk' });
  await expect(page.locator('.cl-run')).toHaveCount(0);
  await open(page, { items: 'Walk', streaks: true, daily: false });
  await expect(page.locator('.cl-run')).toHaveCount(0);
});

test('a day after a clock that ran ahead or a flight west neither breaks a streak nor pads it', async ({ page }) => {
  const days = Array.from({ length: 14 }, (_, i) => TODAY - 14 + i);
  await open(page, { items: 'Walk', streaks: true }, { day: 'Mon Mar 09 2026', done: [0], items: ['Walk'], streaks: [{ end: TODAY - 1, run: 20, days }] });
  const row = page.locator('.cl-i');
  await row.click();
  await expect(runs(page)).toHaveText('21');
  // the clock jumps a year ahead, and the row is ticked there
  await later(page, 365);
  await expect(runs(page)).toHaveText('0');
  await row.click();
  await expect(runs(page)).toHaveText('1');
  // put right the next day: the streak is where it was, and goes on
  await later(page, 1);
  await expect(row).not.toHaveClass(/done/);
  await expect(runs(page)).toHaveText('13');
  await row.click();
  await expect(runs(page)).toHaveText('14');
  await expect(page.locator('.cl-days .on')).toHaveCount(14);
});

test('the ticks and the streak agree when the same day comes again', async ({ page }) => {
  await open(page, { items: 'Walk\nRead', streaks: true });
  const walk = page.locator('.cl-i').nth(0);
  await walk.click();
  await later(page, 1);
  await walk.click();
  await expect(runs(page)).toHaveText(['2', '0']);
  await later(page, 0);
  await expect(walk).toHaveClass(/done/);
  await expect(page.locator('.w-sub')).toHaveText('1 / 2');
  await expect(runs(page)).toHaveText(['1', '0']);
  await later(page, 1);
  await expect(walk).toHaveClass(/done/);
  await expect(runs(page)).toHaveText(['2', '0']);
});

test('a clock that was never set ticks a row without touching its streak', async ({ page }) => {
  const streak = { end: TODAY - 1, run: 3, days: [TODAY - 3, TODAY - 2, TODAY - 1] };
  await open(page, { items: 'Walk', streaks: true }, { day: 'Mon Mar 09 2026', done: [0], items: ['Walk'], streaks: [streak] });
  await later(page, -20000);
  await page.locator('.cl-i').click();
  await expect(page.locator('.cl-i')).toHaveClass(/done/);
  expect((await saved(page)).streaks).toEqual([streak]);
  await later(page, 0);
  await expect(runs(page)).toHaveText('3');
});

test('a rename keeps the streak, and a removed item takes its own away', async ({ page }) => {
  const run = (n) => ({ end: TODAY, run: n, days: [TODAY] });
  await open(page, { items: ['Walk', 'Read', 'Swim'], streaks: true }, { day: 'Tue Mar 10 2026', done: [0, 1, 2], items: ['Walk', 'Read', 'Swim'], streaks: [run(5), run(6), run(7)] });
  await page.getByRole('button', { name: 'Edit the list' }).click();
  await page.locator('.cl-ed-t').nth(1).click();
  await page.locator('.cl-ed-row.editing input').fill('Read a book');
  await page.locator('.cl-ed-row.editing').getByRole('button', { name: 'Save' }).click();
  await expect(page.locator('.cl-ed-t')).toHaveText(['Walk', 'Read a book', 'Swim']);
  await page.getByRole('button', { name: 'Remove' }).nth(0).click();
  await expect(page.locator('.cl-ed-t')).toHaveText(['Read a book', 'Swim']);
  await page.getByRole('button', { name: 'Done' }).click();
  await expect(runs(page)).toHaveText(['6', '7']);
  expect((await saved(page)).streaks).toEqual([run(6), run(7)]);
});

test('ticks saved before the option was on stay, and count from today', async ({ page }) => {
  await open(page, { items: 'Walk\nRead', streaks: true }, { day: 'Tue Mar 10 2026', done: [0], items: ['Walk', 'Read'] });
  await expect(page.locator('.cl-i').nth(0)).toHaveClass(/done/);
  await expect(runs(page)).toHaveText(['1', '0']);
  await later(page, 1);
  await expect(runs(page)).toHaveText(['1', '0']);
});

for (const eInk of [false, true]) {
  test(`a long name stays whole beside its streak, and a missed day is hollow${eInk ? ' (e-ink)' : ''}`, async ({ page }) => {
    const text = 'Practise the difficult second movement slowly with the metronome before breakfast';
    await open(page, { items: [text], streaks: true }, { day: 'Tue Mar 10 2026', done: [0], items: [text], streaks: [{ end: TODAY, run: 128, days: [TODAY - 2, TODAY] }] }, { eInk });
    await expect(page.locator('body')).toHaveClass(eInk ? /\be-ink\b/ : /^(?!.*\be-ink\b)/);
    const row = page.locator('.cl-i');
    await expect(row).toHaveAccessibleName(`${text} Days in a row: 128`);
    const fits = await row.locator('.cl-t').evaluate((el) => el.scrollWidth <= el.clientWidth && el.clientWidth > 80);
    expect(fits).toBe(true);
    const fill = (nth) => row.locator('.cl-days i').nth(nth).evaluate((el) => getComputedStyle(el).backgroundColor);
    expect(await fill(12)).toBe('rgba(0, 0, 0, 0)');
    expect(await fill(13)).not.toBe('rgba(0, 0, 0, 0)');
  });
}

test('it works inside a Smart Stack', async ({ page }) => {
  await page.clock.setFixedTime(NOON);
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, pages: [{ id: 'test', title: 'Test', enabled: true, widgets: [{ id: 'stk', type: 'stack', x: 0, y: 0, w: 6, h: 6, options: { interval: 0, widgets: [{ id: 'inner', type: 'checklist', enabled: true, options: { items: ['Walk'], streaks: true } }] } }] }], shortcuts: [] }));
  });
  await page.goto('/panel/');
  await page.locator('.cl-i').click();
  await expect(runs(page)).toHaveText('1');
  await later(page, 1);
  await expect(runs(page)).toHaveText('1');
  await page.locator('.cl-i').click();
  await expect(runs(page)).toHaveText('2');
});

test('Settings offers streaks only with the daily reset on', async ({ page }) => {
  await page.goto('/settings/#pages');
  await page.waitForFunction(() => cfg && cfg.pages);
  await page.evaluate(() => {
    const p = curPage();
    p.widgets.push({ id: 'cl-test', type: 'checklist', x: 0, y: 0, w: 6, h: 4, options: { items: ['Walk'] } });
    selWidget = p.widgets.length - 1;
    renderInspector();
  });
  const inspector = page.locator('#inspector');
  const daily = inspector.getByLabel('Untick everything every day');
  const streaks = inspector.getByLabel(/^Show streaks/);
  await expect(streaks).not.toBeChecked();
  await daily.uncheck();
  await expect(streaks).toHaveCount(0);
  await daily.check();
  await expect(streaks).toBeVisible();
});

test('rows of the same name keep their own streaks when the list is reordered', async ({ page }) => {
  const s = (run) => ({ end: TODAY - 1, run, days: [TODAY - 2, TODAY - 1] });
  await open(page, { items: 'Read\nWalk\nWalk', streaks: true }, { day: 'Tue Mar 10 2026', done: [], items: ['Walk', 'Walk', 'Read'], streaks: [s(40), s(30), null] });
  await expect(page.locator('.cl-run')).toHaveText(['0', '30', '40']); // the second row still says Walk, so it stays
});

test('a row unticked while streaks were off does not count today once they are on again', async ({ page }) => {
  const streak = { end: TODAY, run: 2, days: [TODAY - 1, TODAY] };
  await open(page, { items: 'Walk', streaks: true }, { day: 'Tue Mar 10 2026', done: [], items: ['Walk'], streaks: [streak] });
  await expect(page.locator('.cl-run')).toHaveText(['1']);
  await expect(page.locator('.cl-days .on')).toHaveCount(1);
});

test('a tick and its streak move together among rows of the same name', async ({ page }) => {
  await open(page, { items: 'Read\nWalk\nWalk', streaks: true }, { day: 'Tue Mar 10 2026', done: [0], items: ['Walk', 'Walk', 'Read'],
    streaks: [{ end: TODAY, run: 40, days: [TODAY - 1, TODAY] }, { end: TODAY - 1, run: 30, days: [TODAY - 1] }, null] });
  await expect(page.locator('.cl-run')).toHaveText(['0', '30', '40']);
  await expect(page.locator('.cl-i').nth(2)).toHaveClass(/done/);
  await expect(page.locator('.cl-i').nth(1)).not.toHaveClass(/done/);
});
