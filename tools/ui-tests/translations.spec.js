// Settings › System › Translations: the interface texts of one language. It lists the strings the language ships no
// translation of, those that read the same as in English (names left out), and those whose English text it translates
// in more than one way, and corrects them: text only, saved with the settings (TranslationOverrides.cs), shown in the
// panel preview while they are edited, and once saved on the settings page and in the panel the phones and the browser
// load (/api/config sends the text alone). A context note (translation-notes.js) explains a text that can be read two
// ways, and Export saves the ready corrections as { language: { entry: text } }, which tools/merge-translations.js
// writes into the locale files.
const { test, expect } = require('@playwright/test');
const fs = require('fs');
const os = require('os');
const path = require('path');
const vm = require('vm');
const { spawnSync } = require('child_process');

async function openReport(page) {
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto('/settings/#s/system/translations');
  await expect(page.locator('#trLang')).toBeVisible();
  await page.locator('#trLang').selectOption('fr');
  await expect(page.locator('.tr-row').first()).toBeVisible();
}
const row = (page, key) => page.locator(`.tr-row[data-key="${key}"]`);
const chipCount = async (page, filter) => Number((await page.locator(`#translationsSettings .pal-chip[data-filter="${filter}"] .pal-chip-n`).textContent()).replace(/\D/g, ''));

test('the report opened by its own link draws its list without an error', async ({ page }) => {
  const errors = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto('/settings/#s/system/translations');
  await expect(page.locator('.tr-row').first()).toBeVisible();
  // the page is in English: the report starts on the first other language
  const first = await page.evaluate(() => window.PhoneBoxI18n.LANGUAGES.find((l) => l.code !== 'en').code);
  await expect(page.locator('#trLang')).toHaveValue(first);
  expect(errors).toEqual([]);
});

test('the report follows the page language until another one is picked', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto('/settings/#s/system/translations');
  await expect(page.locator('.tr-row').first()).toBeVisible();
  // as when the saved language arrives with the settings, or the user changes the page's language
  await page.evaluate(() => applyLanguageUi('vi'));
  await expect(page.locator('#trLang')).toHaveValue('vi');
  await page.locator('#trLang').selectOption('de');
  await page.evaluate(() => applyLanguageUi('fr'));
  await expect(page.locator('#trLang')).toHaveValue('de');
});

test('an entry the language does not translate is not counted as one of its translations', async ({ page }) => {
  await openReport(page);
  // an English text that a language translates in one entry and leaves in English in another: read from the shipped
  // translations, since a language that translates everything has none
  const pair = await page.evaluate(() => {
    const by = new Map();
    for (const k of trKeys()) (by.get(trEnglish(k)) || by.set(trEnglish(k), []).get(trEnglish(k))).push(k);
    for (const { code } of PhoneBoxI18n.LANGUAGES.filter((l) => l.code !== 'en'))
      for (const keys of by.values()) {
        const shipped = keys.filter((k) => trShippedOwn(code, k) !== undefined);
        const missing = keys.filter((k) => trShippedOwn(code, k) === undefined && !trNames().has(k));
        if (shipped.length === 1 && missing.length) return { lang: code, shipped: shipped[0], missing: missing[0] };
      }
    return null;
  });
  expect(pair).not.toBeNull();
  await page.locator('#trLang').selectOption(pair.lang);
  const info = (key) => page.evaluate((key) => { const x = trInfo(key, trVariants()); return { missing: x.missing, inconsistent: x.inconsistent }; }, key);
  expect(await info(pair.shipped)).toEqual({ missing: false, inconsistent: false });
  expect(await info(pair.missing)).toEqual({ missing: true, inconsistent: false });
  await page.locator('#trSearch').fill(pair.missing);
  await expect(row(page, pair.missing)).toContainText('Not translated yet');
  await expect(row(page, pair.missing).locator('.tr-incon')).toHaveCount(0);
});

test('names are not counted as strings left in English, and a translation that reads like the English one is', async ({ page }) => {
  await openReport(page);
  const info = (key) => page.evaluate((key) => { const x = trInfo(key, trVariants()); return { missing: x.missing, same: x.same }; }, key);
  // a name, a product and a unit: no language translates them
  for (const key of ['tc:Claude', 'tc:Jellyfin', 'tp:CPU']) expect(await info(key)).toEqual({ missing: false, same: false });
  // a French word that reads like the English one may be right: it is listed, but as a translation
  expect(await info('s.mqtt.payload')).toEqual({ missing: false, same: true });
  const counts = await page.evaluate(() => {
    const all = trAll();
    return { all: all.length, missing: all.filter((x) => x.missing).length, unshipped: all.filter((x) => x.missing && trShippedOwn('fr', x.key) !== undefined).length };
  });
  expect(counts.unshipped).toBe(0);
  await expect(page.locator('.tr-meter-text')).toContainText(`${Math.floor((counts.all - counts.missing) / counts.all * 100)}%`);
});

test('each filter lists its strings, and the search and the place narrow the list', async ({ page }) => {
  await openReport(page);
  const total = async () => Number((await page.locator('#translationsSettings .pal-count').textContent()).split(' of ')[1].replace(/\D/g, ''));

  // a language with strings it does not translate yet (French has none left)
  const untranslated = await page.evaluate(() => PhoneBoxI18n.LANGUAGES.map((l) => l.code)
    .find((code) => code !== 'en' && trKeys().some((k) => trShippedOwn(code, k) === undefined && !trNames().has(k))));
  expect(untranslated).toBeTruthy();
  await page.locator('#trLang').selectOption(untranslated);
  await page.locator('#translationsSettings .pal-chip[data-filter="missing"]').click();
  expect(await total()).toBe(await chipCount(page, 'missing'));
  const missing = page.locator('.tr-row .tr-badge');
  await expect(missing.first()).toHaveText('Not translated yet');
  expect(await page.locator('.tr-row').count()).toBe(await page.locator('.tr-row .tr-badge.en').count());
  await page.locator('#trLang').selectOption('fr');

  await page.locator('#translationsSettings .pal-chip[data-filter="same"]').click();
  expect(await total()).toBe(await chipCount(page, 'same'));
  await expect(page.locator('.tr-row').first()).toContainText('Same as English');

  // "Clear" is a weather word and a button: the weather one is listed with the other translation
  await page.locator('#translationsSettings .pal-chip[data-filter="inconsistent"]').click();
  expect(await total()).toBe(await chipCount(page, 'inconsistent'));
  await page.locator('#trSearch').fill('wx.clear');
  const button = await page.evaluate(() => window.PhoneBoxI18n.STRINGS.fr['s.idx.clear']);
  await expect(row(page, 'wx.clear')).toContainText('“Clear” is also translated:');
  await expect(row(page, 'wx.clear').locator('.tr-incon q', { hasText: button })).toHaveCount(1);
  await expect(row(page, 'wx.clear')).toContainText('Widget: ');

  await page.locator('#translationsSettings .pal-chip[data-filter="all"]').click();
  await page.locator('#trSearch').fill('');
  await page.locator('#trArea').selectOption('catalog');
  expect(await page.evaluate(() => [...document.querySelectorAll('.tr-row')].every((r) => r.dataset.key.startsWith('tc:')))).toBe(true);
  await page.locator('#trSearch').fill('zzz no such string zzz');
  await expect(page.locator('.tr-list')).toContainText('No string matches.');
});

test('placeholders and tags are marked in the English text and in the translation', async ({ page }) => {
  await openReport(page);
  const key = await page.evaluate(() => trKeys().find((k) => /\{\w+\}/.test(trEnglish(k)) && trShippedOwn('fr', k) !== undefined && !k.startsWith('t')));
  await page.locator('#trSearch').fill(key);
  const token = await page.evaluate((key) => trEnglish(key).match(/\{\w+\}/)[0], key);
  await expect(row(page, key).locator('.tr-en mark', { hasText: token }).first()).toBeVisible();
  await expect(row(page, key).locator('.tr-text mark', { hasText: token }).first()).toBeVisible();
  await page.locator('#trSearch').fill('s.cal.hint');
  await expect(row(page, 's.cal.hint').locator('.tr-en mark.tag', { hasText: '<b>' }).first()).toBeVisible();
});

test('the report changes nothing: filters, search, place and language leave no unsaved change', async ({ page }) => {
  const writes = [];
  page.on('request', (r) => { if (r.method() !== 'GET' && r.url().includes('/api/')) writes.push(r.method() + ' ' + r.url()); });
  await openReport(page);
  await expect(page.locator('#save')).toBeDisabled();
  await page.locator('#translationsSettings .pal-chip[data-filter="inconsistent"]').click();
  await page.locator('#trSearch').fill('clock');
  await page.locator('#trArea').selectOption('');
  await page.locator('#trLang').selectOption('tr');
  await page.locator('#translationsSettings .pal-chip[data-filter="all"]').click();
  await page.locator('#trSearch').fill('');
  await page.locator('.tr-more button').click();
  await expect(page.locator('.tr-row')).toHaveCount(120);
  await expect(page.locator('#save')).toBeDisabled();
  expect(writes).toEqual([]);
});

// a dictionary string with a placeholder that French translates
const withPlaceholder = (page) => page.evaluate(() => trKeys().find((k) => /\{\w+\}/.test(trEnglish(k)) && trShippedOwn('fr', k) !== undefined && !k.startsWith('t')));

test('a correction is typed in its field, saved with the settings, and shown on the page once saved', async ({ page }) => {
  await openReport(page);
  const shipped = await page.evaluate(() => trShippedOwn('fr', 's.tr.title'));
  await page.locator('#trSearch').fill('s.tr.title');
  await row(page, 's.tr.title').locator('[data-act="correct"]').click();
  const field = row(page, 's.tr.title').locator('textarea');
  await expect(field).toBeFocused();
  await expect(field).toHaveValue(shipped);
  await field.fill('Traductions de l’interface');
  await expect(row(page, 's.tr.title')).toContainText('Not saved');
  await expect(row(page, 's.tr.title').locator('.tr-ship')).toContainText(shipped);
  expect(await chipCount(page, 'override')).toBe(1);
  expect(await page.evaluate(() => cfg.translations.fr['s.tr.title'])).toEqual({ text: 'Traductions de l’interface', source: 'Translations', shipped });
  await page.locator('#save').click();
  await expect(page.locator('#save')).toBeDisabled();
  await expect(row(page, 's.tr.title')).not.toContainText('Not saved');
  await expect(row(page, 's.tr.title').locator('.tr-badge')).toHaveText('Your correction');
  // the page in French shows the saved correction
  await page.evaluate(() => applyLanguageUi('fr'));
  await expect(page.locator('#translationsSettings h3')).toHaveText('Traductions de l’interface');
  // the shipped text again: the correction is removed
  await row(page, 's.tr.title').locator('[data-act="reset"]').click();
  expect(await page.evaluate(() => cfg.translations.fr)).toBeUndefined();
  await expect(page.locator('#save')).toBeEnabled();
});

test('a broken correction is marked, listed under To fix, and Save waits until it is fixed', async ({ page }) => {
  await openReport(page);
  const key = await withPlaceholder(page);
  const token = await page.evaluate((key) => trEnglish(key).match(/\{\w+\}/)[0], key);
  await page.locator('#trSearch').fill(key);
  await row(page, key).locator('[data-act="correct"]').click();
  const field = row(page, key).locator('textarea');
  await field.fill('sans la variable');
  await expect(row(page, key).locator('.tr-err')).toContainText(`Keep ${token}`);
  await expect(field).toHaveAttribute('aria-invalid', 'true');
  await field.fill(`${token} <img src=x onerror=alert(1)>`);
  await expect(row(page, key).locator('.tr-err')).toContainText('Text only');
  expect(await chipCount(page, 'invalid')).toBe(1);
  await page.locator('#trSearch').fill('');
  await page.locator('#save').click();
  await expect(page.locator('#toast')).toContainText('Fix the corrections marked in red before saving (1)');
  await expect(page.locator('#translationsSettings .pal-chip[data-filter="invalid"]')).toHaveAttribute('aria-pressed', 'true');
  await expect(page.locator('.tr-row')).toHaveCount(1);
  await expect(page.locator('#save')).toBeEnabled(); // not saved
  await row(page, key).locator('[data-act="undo"]').click();
  await expect(page.locator('#translationsSettings .pal-chip[data-filter="invalid"]')).toHaveCount(0);
  await expect(page.locator('#save')).toBeDisabled();
});

test('a text drawn as HTML is listed but has no field: it is corrected in a pull request', async ({ page }) => {
  await openReport(page);
  await page.locator('#trSearch').fill('s.cal.hint');
  await expect(row(page, 's.cal.hint').locator('.tr-text mark.tag').first()).toBeVisible();
  await expect(row(page, 's.cal.hint')).toContainText('This text holds HTML: correct it in a pull request.');
  await expect(row(page, 's.cal.hint').locator('textarea, [data-act="correct"]')).toHaveCount(0);
});

test('Needs review lists the corrections an update made doubtful, with what changed', async ({ page }) => {
  await openReport(page);
  const shipped = await page.evaluate(() => ({ title: trShippedOwn('fr', 's.tr.title'), clear: trShippedOwn('fr', 'w.a.clear'), idx: trShippedOwn('fr', 's.idx.clear') }));
  const strings = await page.evaluate(() => trKeys().length);
  // as if saved by an older version: its English text, its shipped translation, a text that is now shipped, or one that
  // is gone
  await page.evaluate((shipped) => {
    cfg.translations = { fr: {
      's.tr.title': { text: 'Mes traductions', source: 'Interface texts', shipped: shipped.title },
      'w.a.clear': { text: 'Vider', source: 'Clear', shipped: 'Nettoyer' },
      's.idx.clear': { text: shipped.idx, source: 'Clear', shipped: 'Supprimer' },
      'w.gone.label': { text: 'Disparu', source: 'Gone', shipped: null },
    } };
    saved = JSON.stringify(cfg); changed(); trDrawList();
  }, shipped);
  expect(await chipCount(page, 'review')).toBe(4);
  // the gone one is listed, not counted among the strings of the interface
  await expect(page.locator('.tr-meter-text')).toContainText(`${strings.toLocaleString('en')} strings`);
  await page.locator('#translationsSettings .pal-chip[data-filter="review"]').click();
  await expect(row(page, 's.tr.title').locator('.tr-badge')).toHaveText('English changed');
  await expect(row(page, 's.tr.title').locator('.tr-was s')).toHaveText('Interface texts');
  await expect(row(page, 'w.a.clear').locator('.tr-badge')).toHaveText('Shipped text changed');
  await expect(row(page, 'w.a.clear').locator('.tr-was')).toContainText(shipped.clear);
  await expect(row(page, 's.idx.clear').locator('.tr-badge')).toHaveText('Now shipped');
  await expect(row(page, 'w.gone.label').locator('.tr-badge')).toHaveText('No longer in the interface');
  await expect(row(page, 'w.gone.label').locator('textarea, [data-act="correct"]')).toHaveCount(0);
  await row(page, 'w.gone.label').locator('[data-act="reset"]').click();
  // Keep my text: made against this version's English, it no longer needs a review
  await row(page, 's.tr.title').locator('[data-act="keep"]').click();
  expect(await page.evaluate(() => cfg.translations.fr['s.tr.title'].source)).toBe('Translations');
  // Use the new shipped text, Remove the correction: both remove it
  await row(page, 'w.a.clear').locator('[data-act="reset"]').click();
  await row(page, 's.idx.clear').locator('[data-act="reset"]').click();
  expect(await chipCount(page, 'review')).toBe(0);
  expect(Object.keys(await page.evaluate(() => cfg.translations.fr))).toEqual(['s.tr.title']);
});

test('the panel preview shows the corrections as text, never as HTML, and ignores a broken one', async ({ page }) => {
  await page.goto('/panel/');
  await page.evaluate(() => {
    const iframe = document.createElement('iframe');
    iframe.id = 'tr-preview';
    iframe.style.cssText = 'width:780px;height:360px;border:0';
    iframe.src = '/panel/?preview=1';
    document.body.appendChild(iframe);
    window.addEventListener('message', (e) => {
      if (e.data?.type !== 'phonebox-preview-ready') return;
      iframe.contentWindow.postMessage({ type: 'phonebox-preview', page: 0, config: {
        display: { language: 'fr' },
        translations: { fr: {
          // a quote must not end the button's attribute (main.js mediaHtml)
          'w.mediaSwitch': { text: 'Basculer "PC" / téléphone', source: 'Switch between computer and phone' },
          'w.startOnPc': 'Lancez la musique',
          'w.nothingPlaying': { text: '<img src=x onerror="window.__pwned=1">', source: 'Nothing playing' },
        } },
        pages: [{ id: 'home', title: 'Home', enabled: true, widgets: [{ id: 'm', type: 'media', x: 0, y: 0, w: 6, h: 4, options: {} }] }],
      } }, location.origin);
    });
  });
  const frame = page.frameLocator('#tr-preview');
  await expect(frame.locator('.m-swap')).toHaveAttribute('aria-label', 'Basculer "PC" / téléphone');
  await expect(frame.locator('.m-swap')).toHaveAttribute('title', 'Basculer "PC" / téléphone');
  const preview = page.frames().find((f) => f.url().includes('preview=1'));
  const shown = await preview.evaluate(() => ({
    start: PhoneBoxI18n.t('w.startOnPc'), nothing: PhoneBoxI18n.t('w.nothingPlaying'), shipped: PhoneBoxI18n.STRINGS.fr['w.nothingPlaying'],
    attrs: [...document.querySelector('.m-swap').attributes].map((a) => a.name).sort(), pwned: window.__pwned,
  }));
  expect(shown.start).toBe('Lancez la musique');
  expect(shown.nothing).toBe(shown.shipped); // markup: refused, the shipped text shows
  expect(shown.attrs).toEqual(['aria-label', 'class', 'data-i18n-aria', 'data-i18n-title', 'hidden', 'title']);
  expect(shown.pwned).toBeUndefined();
});

test('a saved correction reaches the panel the phones and the browser load, as text, and a broken one does not', async ({ page }) => {
  // a French panel with a media card; kept once the settings page has saved over it
  await page.addInitScript(() => {
    if (localStorage.getItem('pb-demo-config')) return;
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'fr' },
      pages: [{ id: 'home', title: 'Home', widgets: [{ id: 'm', type: 'media', x: 0, y: 0, w: 6, h: 4, options: {} }] }],
    }));
  });
  await openReport(page);
  await page.locator('#trSearch').fill('w.mediaSwitch');
  await row(page, 'w.mediaSwitch').locator('[data-act="correct"]').click();
  // a quote must not end the button's attribute (main.js mediaHtml)
  await row(page, 'w.mediaSwitch').locator('textarea').fill('Basculer "PC" / téléphone');
  await page.locator('#save').click();
  await expect(page.locator('#save')).toBeDisabled();

  await page.goto('/panel/');
  await expect(page.locator('.m-swap')).toHaveAttribute('aria-label', 'Basculer "PC" / téléphone');
  await expect(page.locator('.m-swap')).toHaveAttribute('title', 'Basculer "PC" / téléphone');
  // a hand-edited config.json with markup: the panel shows the shipped text
  await page.evaluate(() => {
    const c = JSON.parse(localStorage.getItem('pb-demo-config'));
    c.translations.fr['w.nothingPlaying'] = { text: '<img src=x onerror="window.__pwned=1">', source: 'Nothing playing' };
    localStorage.setItem('pb-demo-config', JSON.stringify(c));
  });
  await page.reload();
  await expect(page.locator('.m-swap')).toHaveAttribute('aria-label', 'Basculer "PC" / téléphone');
  const shown = await page.evaluate(() => ({ nothing: PhoneBoxI18n.t('w.nothingPlaying'), shipped: PhoneBoxI18n.STRINGS.fr['w.nothingPlaying'], pwned: window.__pwned }));
  expect(shown.nothing).toBe(shown.shipped);
  expect(shown.pwned).toBeUndefined();
});

test('a context note explains a text that can be read two ways, each entry its own, and the search finds it', async ({ page }) => {
  await openReport(page);
  const notes = await page.evaluate(() => window.PhoneBoxTranslationNotes);
  expect(notes['tc:Clock']).not.toBe(notes['tp:Clock']);
  for (const key of ['tc:Clock', 'tp:Clock']) {
    await page.locator('#trSearch').fill(key);
    await expect(row(page, key).locator('.tr-note')).toHaveText('Context: ' + notes[key]);
    await expect(row(page, key).locator('.tr-note span')).toHaveAttribute('lang', 'en');
  }
  await page.locator('#trSearch').fill('clock speed');
  await expect(row(page, 'tp:Clock')).toBeVisible();
  await page.locator('#trSearch').fill('s.tr.title');
  await expect(row(page, 's.tr.title')).toBeVisible();
  await expect(row(page, 's.tr.title').locator('.tr-note')).toHaveCount(0);
  // the label follows the page's language, the note stays in English
  await page.evaluate(() => applyLanguageUi('fr'));
  await page.locator('#trSearch').fill('tc:Clock');
  await expect(row(page, 'tc:Clock').locator('.tr-note')).toHaveText('Contexte : ' + notes['tc:Clock']);
});

test('every context note names a text of the interface, in plain text', async ({ page }) => {
  await openReport(page);
  const bad = await page.evaluate(() => Object.entries(window.PhoneBoxTranslationNotes)
    .filter(([key, note]) => !trKeySet().has(key) || typeof note !== 'string' || !note.trim() || /[<>]/.test(note)).map(([key]) => key));
  expect(bad).toEqual([]);
  expect(await page.evaluate(() => Object.keys(window.PhoneBoxTranslationNotes).length)).toBeGreaterThan(0);
});

test('Export saves the ready corrections of every language by entry, and leaves out those to fix or to review', async ({ page }) => {
  await openReport(page);
  const shipped = await page.evaluate(() => ({ save: trShippedOwn('de', 's.save'), tc: trShippedOwn('fr', 'tc:Clock'), tp: trShippedOwn('fr', 'tp:Clock'),
    title: trShippedOwn('fr', 's.tr.title'), clear: trShippedOwn('fr', 'w.a.clear'), saveEn: trEnglish('s.save') }));
  await page.evaluate((x) => {
    cfg.translations = {
      fr: {
        'tp:Clock': { text: 'Fréquence d’horloge', source: 'Clock', shipped: x.tp },
        'tc:Clock': { text: 'Pendule', source: 'Clock', shipped: x.tc },
        's.tr.title': { text: 'Mes traductions', source: 'Interface texts', shipped: x.title }, // its English changed: to review
        'w.a.clear': { text: '<b>Vider</b>', source: 'Clear', shipped: x.clear }, // to fix
        'w.gone.label': { text: 'Disparu', source: 'Gone', shipped: null }, // no longer in the interface
      },
      de: { 's.save': { text: 'Sichern', source: x.saveEn, shipped: x.save } },
    };
    changed(); trDrawList();
  }, shipped);
  await expect(page.locator('#trExport')).toHaveText('Export the corrections (3)');
  await expect(page.locator('#trExport')).toBeEnabled();
  const download = page.waitForEvent('download');
  await page.locator('#trExport').click();
  const file = await download;
  expect(file.suggestedFilename()).toBe('phonebox-translations.json');
  const data = JSON.parse(fs.readFileSync(await file.path(), 'utf8'));
  // the languages in the interface's order, the entries as the list shows them
  expect(data).toEqual({ de: { 's.save': 'Sichern' }, fr: { 'tc:Clock': 'Pendule', 'tp:Clock': 'Fréquence d’horloge' } });
  expect(Object.keys(data)).toEqual(['de', 'fr']);
  expect(Object.keys(data.fr)).toEqual(['tc:Clock', 'tp:Clock']);
  // the shape the panel takes too
  expect(await page.evaluate((data) => { PhoneBoxI18n.setOverrides(data); PhoneBoxI18n.setLang('de'); const s = PhoneBoxI18n.t('s.save'); PhoneBoxI18n.setOverrides({}); PhoneBoxI18n.setLang('en'); return s; }, data)).toBe('Sichern');
  await page.evaluate(() => { cfg.translations = {}; changed(); trDrawList(); });
  await expect(page.locator('#trExport')).toBeDisabled();
  // a language the interface does not have (an applied settings file can hold one) is neither saved nor counted
  await page.evaluate(() => { cfg.translations = { xx: { 'tc:Clock': { text: 'Pendule', source: 'Clock', shipped: null } } }; changed(); trDrawList(); });
  expect(await page.evaluate(() => trExport())).toEqual({});
  await expect(page.locator('#trExport')).toHaveText('Export the corrections (0)');
  await expect(page.locator('#trExport')).toBeDisabled();
});

// The dictionaries of a copy of the repository, loaded as settings.html loads them
function loadDictionaries(root) {
  const www = path.join(root, 'android/app/src/main/assets/www');
  const html = fs.readFileSync(path.join(root, 'agent/PhoneBox.Agent/settings.html'), 'utf8');
  const sandbox = { localStorage: { getItem: () => null, setItem() {} }, navigator: { languages: ['en'], language: 'en' } };
  sandbox.window = sandbox;
  vm.createContext(sandbox);
  for (const [, name] of html.matchAll(/<script src="\.\.\/panel\/((?:locale-[\w-]+|i18n)\.js)"><\/script>/g))
    vm.runInContext(fs.readFileSync(path.join(www, name), 'utf8'), sandbox, { filename: name });
  return sandbox.PhoneBoxI18n;
}

test('tools/merge-translations.js writes an export where each text is written, adds a missing one, and leaves out what it cannot merge', async () => {
  test.setTimeout(180_000);
  const repo = path.resolve(__dirname, '..', '..');
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'pb-merge-'));
  const www = path.join(tmp, 'android/app/src/main/assets/www');
  fs.mkdirSync(path.join(tmp, 'tools'));
  fs.mkdirSync(path.join(tmp, 'agent/PhoneBox.Agent'), { recursive: true });
  fs.mkdirSync(www, { recursive: true });
  fs.copyFileSync(path.join(repo, 'tools/merge-translations.js'), path.join(tmp, 'tools/merge-translations.js'));
  for (const name of fs.readdirSync(path.join(repo, 'android/app/src/main/assets/www')).filter((n) => n.endsWith('.js')))
    fs.copyFileSync(path.join(repo, 'android/app/src/main/assets/www', name), path.join(www, name));
  // a pack of the copy's own, merged deeply: an entry Turkish and German translate, French not, a German block without
  // a catalog, and an entry Turkish ships as its English (its key and its text are the same string)
  fs.writeFileSync(path.join(www, 'locale-zz-merge-test.js'), `window.PhoneBoxLocaleData = Object.assign(pbNightMerge(window.PhoneBoxLocaleData || {}, {
  "tr": {
    "catalog": {
      "Merge test widget": "Birleştirme deneme aracı"
    },
    "panel": {
      "Merge test state": "Birleştirme durumu",
      "Merge test name": "Merge test name"
    }
  },
  "de": {
    "panel": {
      "Merge test state": "Zusammenführungsstand"
    }
  }
}));
`);
  const html = fs.readFileSync(path.join(repo, 'agent/PhoneBox.Agent/settings.html'), 'utf8')
    .replace('<script src="../panel/i18n.js"></script>', '<script src="../panel/locale-zz-merge-test.js"></script>\n<script src="../panel/i18n.js"></script>');
  fs.writeFileSync(path.join(tmp, 'agent/PhoneBox.Agent/settings.html'), html);
  const files = () => new Map(fs.readdirSync(www).map((n) => [n, fs.readFileSync(path.join(www, n), 'utf8')]));
  const before = files();
  const good = {
    fr: {
      's.save': 'Sauvegarder', // in i18n.js
      'w.numpad.controlOff': 'Activez « Envoyer les touches du pavé numérique à l’ordinateur » dans les options du widget', // in a pack
      'w.haVoice.tap': 'Touchez pour parler à Home Assistant !', // one of a list of texts in i18n.js
      'tp:Merge test state': 'État du test de fusion', // missing: the pack gets a French block
    },
    de: { 'tc:Merge test widget': 'Zusammenführungs-Widget' }, // missing: the German block gets a catalog
    tr: { 'tp:Merge test name': 'Birleştirme adı' }, // shipped as its English: the text changes, not the entry's key
  };
  const bad = {
    fr: { 's.tr.title': '<b>Traductions</b>', 'w.nope': 'Rien', 'tc:Cline': 'Cline CLI' },
    en: { 's.save': 'Store' },
    xx: { 's.save': '?' },
  };
  const input = path.join(tmp, 'phonebox-translations.json');
  fs.writeFileSync(input, JSON.stringify({ ...bad, fr: { ...good.fr, ...bad.fr }, de: { ...good.de, 's.save': loadDictionaries(tmp).STRINGS.de['s.save'] }, tr: good.tr }));
  const run = (...args) => spawnSync(process.execPath, [path.join(tmp, 'tools/merge-translations.js'), input, ...args], { cwd: tmp, encoding: 'utf8' });

  // --dry-run says what it would do and writes nothing
  let r = run('--dry-run');
  expect(r.stderr).toBe('');
  expect(r.stdout).toContain('fr: 3 changed, 1 added');
  expect(r.stdout).toContain('nothing written');
  expect(files()).toEqual(before);
  // an option it does not know is refused before anything is read: a mistyped --dry-run must not write the files
  for (const option of ['--dryrun', '-n']) {
    r = run(option);
    expect(r.status).toBe(2);
    expect(r.stderr).toContain(`Unknown option ${option}.`);
    expect(r.stdout).toBe('');
    expect(files()).toEqual(before);
  }

  r = run();
  expect(r.status).toBe(1); // some were left out
  expect(r.stdout).toContain('fr: 3 changed, 1 added');
  expect(r.stdout).toContain('de: 0 changed, 1 added');
  expect(r.stdout).toContain('tr: 1 changed, 0 added');
  expect(r.stdout).toContain('1 already shipped');
  expect(r.stdout).toContain('fr s.tr.title: it holds something that opens markup (<)');
  expect(r.stdout).toContain('fr w.nope: not an entry of the interface');
  expect(r.stdout).toMatch(/fr tc:Cline: the same literal also gives \S+ tc:Cline/);
  expect(r.stdout).toContain('en *: English is the source text');
  expect(r.stdout).toContain('xx *: not a language of the interface');

  // each text is where it was, the missing ones where the entry is, and nothing else changed
  const after = files();
  const changedLines = (name) => {
    const a = before.get(name).split('\n'), b = after.get(name).split('\n');
    return b.filter((line, i) => line !== a[i]).length + Math.max(0, a.length - b.length);
  };
  expect([...after.keys()].filter((n) => after.get(n) !== before.get(n)).sort()).toEqual(['i18n.js', 'locale-zz-merge-test.js', 'locale-zz-numpad.js']);
  expect(changedLines('i18n.js')).toBe(2);
  expect(changedLines('locale-zz-numpad.js')).toBe(1);
  expect(after.get('locale-zz-merge-test.js')).toContain(`  "de": {
    "panel": {
      "Merge test state": "Zusammenführungsstand"
    },
    "catalog": {
      "Merge test widget": "Zusammenführungs-Widget"
    }
  },
  "fr": {
    "panel": {
      "Merge test state": "État du test de fusion"
    }
  }
}));`);
  const I = loadDictionaries(tmp);
  expect(I.STRINGS.fr['s.save']).toBe(good.fr['s.save']);
  expect(I.STRINGS.fr['w.numpad.controlOff']).toBe(good.fr['w.numpad.controlOff']);
  expect(I.STRINGS.fr['w.haVoice.tap']).toBe(good.fr['w.haVoice.tap']);
  expect(I.PANEL.fr['Merge test state']).toBe(good.fr['tp:Merge test state']);
  expect(I.CATALOG.de['Merge test widget']).toBe(good.de['tc:Merge test widget']);
  expect(I.PANEL.tr['Merge test name']).toBe(good.tr['tp:Merge test name']);
  expect(after.get('locale-zz-merge-test.js')).toContain('"Merge test name": "Birleştirme adı"');
  // the packs are still the JSON check-release.py reads
  for (const name of after.keys()) if (name.startsWith('locale-')) {
    const text = after.get(name), start = text.indexOf('{', text.indexOf('{', text.indexOf('window.PhoneBoxLocaleData = ')) + 1);
    expect(() => JSON.parse(text.slice(start, text.lastIndexOf('}') + 1)), name).not.toThrow();
  }

  // run again with the ones it merged: nothing left to do
  fs.writeFileSync(input, JSON.stringify(good));
  r = run();
  expect(r.status).toBe(0);
  expect(r.stdout).toContain('6 already shipped');
  expect(r.stdout).toContain('No file to change.');
  fs.rmSync(tmp, { recursive: true, force: true });
});
