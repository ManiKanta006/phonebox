const { test, expect } = require('@playwright/test');

// A DSH row sits in the same sessions widget as the other tools' rows: its own glyph and name, the model and counters
// DSH's log reports, and a details panel that names the tool the row came from.
async function load(page) {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en' },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 's', type: 'sessions', x: 0, y: 0, w: 7, h: 6, options: {} }] }],
    }));
  });
  await page.reload();
}

const setWork = (page, sessions) => page.evaluate(async (list) => {
  const { D, emit, agentClock } = await import('/panel/main.js');
  window.onAppPause(true); // the demo's own feed stays out of it: its next poll would replace these rows
  const now = agentClock();
  D.work = {
    sessions: list.map((s) => ({ ...s, since: now - 60_000, startedAt: now - 120_000 })),
    github: { user: null, notifications: 0, reviewRequests: [], myPrs: [], error: null },
    workbuddy: { installed: false, approvals: false, sessions: false },
  };
  emit('work');
}, sessions);

// what the DSH session reader reports for a busy session
const dshRow = {
  id: 'dsh:session-a1b2c3d4', tool: 'dsh', name: 'phonebox-a1b2', project: 'phonebox', status: 'busy',
  waitingFor: null, model: 'deepseek-flash', effort: 'high', totalTokens: 30800, inputTokens: 15400,
  outputTokens: 246, cachedInputTokens: 15100, reasoningTokens: 0, contextWindow: 256000, lastTool: 'pwsh',
};

const row = (page) => page.locator('button.sess', { has: page.locator('.tl.dsh') });

test('a DSH row shows its own glyph, name and model', async ({ page }) => {
  await load(page);
  await setWork(page, [dshRow]);
  await expect(row(page)).toHaveCount(1);
  await expect(row(page).locator('.tl.dsh')).toHaveText('✦');
  // without a shared title the row is the project and four chars of the session id (the name the agent sends)
  await expect(row(page).locator('.nm')).toHaveText('phonebox-a1b2');
  await expect(row(page).locator('.sess-meta')).toContainText('deepseek-flash');
});

test('the details panel names DeepSeek Harness, not another agent', async ({ page }) => {
  await load(page);
  await setWork(page, [dshRow]);
  await expect(row(page)).toHaveCount(1);
  await row(page).click();
  await expect(page.locator('.session-panel-head')).toContainText('DeepSeek Harness');
});

test('the details panel shows the counters with the local-session note', async ({ page }) => {
  await load(page);
  await setWork(page, [dshRow]);
  await row(page).click();
  // DSH's usage counts what DSH reported, so the note that it is not the account allowance has to be there
  await expect(page.locator('.session-note')).toContainText('Token totals are for this local session');
  await expect(page.locator('.session-grid')).toContainText('deepseek-flash');
  await expect(page.locator('.session-grid')).toContainText('pwsh');
});

test('Settings: the DSH switches are off by default and save where they belong', async ({ page }) => {
  await page.goto('/settings/');
  await page.waitForFunction(() => typeof cfg === 'object' && cfg);
  const sessions = page.locator('input[data-bind="dsh.sessions"]');
  const titles = page.locator('input[data-bind="dsh.shareSessionTitles"]');
  const conversation = page.locator('input[data-bind="dsh.shareConversation"]');

  await expect(sessions).not.toBeChecked();
  await expect(titles).not.toBeChecked();
  await expect(conversation).not.toBeChecked();

  const claudeBefore = await page.evaluate(() => cfg.claude?.phoneApprovals);
  await sessions.evaluate((el) => { el.checked = true; el.dispatchEvent(new Event('change')); });
  expect(await page.evaluate(() => cfg.dsh?.sessions)).toBe(true);
  // DSH keeps its own switches: turning one on must not touch Claude Code's
  expect(await page.evaluate(() => cfg.claude?.phoneApprovals)).toBe(claudeBefore);
});
