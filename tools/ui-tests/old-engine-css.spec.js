// The panel runs on Android System WebViews from Chromium 80 (index.html lets them in). An engine drops a whole style
// rule, every selector of its list, when one selector uses a pseudo-class it does not know: :is(), :where() and
// :not() with a list are Chromium 88, :focus-visible is 86 and :has() is 105. Safe graphics, right-to-left numbers,
// the White theme, e-ink and the widget surfaces were lost that way on those phones. The panel's styles write
// :is() and :where() out as plain selector lists and :not(a, b) as :not(a):not(b); a :focus-visible rule stands alone
// with a .pb-focus-visible twin that compat.js sets from the keyboard; :has() is kept only where losing the rule on
// an older engine costs nothing that matters (ACCEPTED_HAS). The same selectors in a string in the panel's code would
// throw from querySelector or closest on those engines. The logical shorthands margin-inline, padding-block,
// border-inline and their kin are Chromium 87 too (their -start and -end longhands are 69), so the panel writes the
// longhands; `inset` has its own test in legacy-css.spec.js.
const { test, expect } = require('@playwright/test');
const fs = require('fs');
const path = require('path');

const WWW = path.join(__dirname, '../../android/app/src/main/assets/www');

// :has() rules whose loss on an engine before Chromium 105 only changes a gap or a size, or belongs to a feature that
// engine lacks anyway (@container, container units): reviewed one by one when the panel's selectors were written out.
const ACCEPTED_HAS = [
  'controls.css .w-media-remote:has(>.deck-media-header)',
  'style.css .kp-card:has(.kp-mini) .kp-status',
  'style.css .gd-temp.gd-compact:has(> span)',
  'style.css .gd-rows:has(.meter:nth-child(4)) + .gd-chips',
  'theme-depth.css html[data-theme="depth"] body:has(#approval:not([hidden])) #pager',
  'theme-depth.css html[data-theme="depth"] body:has(#overview:not([hidden])) #pager',
];

const NEWER = /:is\(|:where\(|:has\(|:focus-visible|:not\([^()]*,/;

/** The selector list split at its top-level commas. */
function splitList(list) {
  const parts = []; let depth = 0, quote = null, start = 0;
  for (let i = 0; i < list.length; i++) {
    const c = list[i];
    if (quote) { if (c === '\\') i++; else if (c === quote) quote = null; continue; }
    if (c === '"' || c === "'") quote = c;
    else if (c === '(' || c === '[') depth++;
    else if (c === ')' || c === ']') depth--;
    else if (c === ',' && depth === 0) { parts.push(list.slice(start, i)); start = i + 1; }
  }
  parts.push(list.slice(start));
  return parts.map((s) => s.replace(/\s+/g, ' ').trim());
}

/** Every style rule of `css`: its selectors, its declarations, the at-rules around it and the @supports that guards it. */
function rules(css) {
  const src = css.replace(/\/\*[\s\S]*?\*\//g, (c) => c.replace(/[^\n]/g, ' '));
  const out = [], stack = [];
  let start = 0;
  for (let i = 0; i < src.length; i++) {
    const c = src[i];
    if (c === '"' || c === "'") { const end = src.indexOf(c, i + 1); if (end > 0) i = end; continue; }
    if (c === '{') {
      const prelude = src.slice(start, i).trim();
      const line = src.slice(0, start).split('\n').length + (src.slice(start, i).match(/^\s*/)[0].split('\n').length - 1);
      if (prelude.startsWith('@')) stack.push({ at: prelude });
      else {
        const end = src.indexOf('}', i);
        out.push({
          selectors: splitList(prelude), line,
          body: src.slice(i + 1, end).split(';').map((d) => d.replace(/\s+/g, ' ').trim()).filter(Boolean).join('; '),
          // @supports selector(...) guards what it names; an engine that knows aspect-ratio is Chromium 88 or later, which
          // also knows :is(), :where(), :not(a, b) and :focus-visible (not :has(), which is 105). Only a condition that
          // is that alone: with `or` an older engine can come in through the other branch
          guarded: stack.some((s) => /^@supports\s*selector\(/.test(s.at) && !/\)\s*or\b/i.test(s.at)),
          chromium88: stack.some((s) => /^@supports\s*\(\s*aspect-ratio\s*:[^()]*\)\s*$/i.test(s.at)),
          at: stack.map((s) => s.at.replace(/\s+/g, ' ')).join(' | '),
        });
        i = end; start = end + 1; continue;
      }
      start = i + 1;
    } else if (c === '}') { stack.pop(); start = i + 1; }
    else if (c === ';' && stack.length === 0) start = i + 1;
  }
  return out;
}

/** What is wrong with the selectors of one stylesheet, file:line first. */
function problems(name, css) {
  const found = [];
  const all = rules(css);
  for (const r of all) {
    if (r.guarded || !r.selectors.some((s) => NEWER.test(s))) continue;
    const where = `${name}:${r.line}`;
    for (const s of r.selectors) {
      if (r.chromium88 && !/:has\(/.test(s)) continue;
      if (/:is\(|:where\(/.test(s)) found.push(`${where} ${s}: write :is() and :where() out as a selector list`);
      if (/:not\([^()]*,/.test(s)) found.push(`${where} ${s}: write :not(a, b) as :not(a):not(b)`);
      if (/:has\(/.test(s) && !ACCEPTED_HAS.includes(`${name} ${s}`)) found.push(`${where} ${s}: :has() is Chromium 105; drop it, or review it into ACCEPTED_HAS`);
    }
    if (!r.chromium88 && r.selectors.some((s) => s.includes(':focus-visible'))) {
      if (r.selectors.some((s) => !s.includes(':focus-visible'))) found.push(`${where} ${r.selectors.join(', ')}: a :focus-visible rule takes the other selectors of its list down with it on Chromium < 86`);
      const twin = r.selectors.map((s) => s.split(':focus-visible').join('.pb-focus-visible')).join(', ');
      if (!all.some((t) => t.selectors.join(', ') === twin && t.body === r.body && t.at === r.at)) found.push(`${where} ${r.selectors.join(', ')}: no ${twin} twin with the same declarations and at-rules`);
    }
  }
  return found;
}

const sheets = () => fs.readdirSync(WWW).filter((n) => n.endsWith('.css')).map((n) => [n, fs.readFileSync(path.join(WWW, n), 'utf8')]);

test('the matcher finds what an old engine drops and lets the rewritten forms through', () => {
  expect(problems('t.css', 'a :is(.b, .c) { color: red }')).toHaveLength(1);
  expect(problems('t.css', '[dir="rtl"] :where(canvas, .bar) { direction: ltr }')).toHaveLength(1);
  expect(problems('t.css', '.w:not(.a, .b) { color: red }')).toHaveLength(1);
  expect(problems('t.css', '.x:has(.y) { gap: 0 }')).toHaveLength(1);
  expect(problems('t.css', '.d.aim, .d:focus-visible { color: red }\n.d.aim, .d.pb-focus-visible { color: red }')).toHaveLength(1);
  expect(problems('t.css', '.d:focus-visible { color: red }')).toHaveLength(1);
  expect(problems('t.css', '.d:focus-visible { color: red }\n.d.pb-focus-visible { color: blue }')).toHaveLength(1);
  expect(problems('t.css', '.d:focus-visible { color: red; }\n.d.pb-focus-visible { color: red }')).toEqual([]);
  expect(problems('t.css', 'a .b:not(._), a .c, .w:not(.a):not(.b) { color: red }')).toEqual([]);
  expect(problems('t.css', '@supports selector(:has(a)) { .x:has(.y) { gap: 0 } }')).toEqual([]);
  expect(problems('t.css', '@media (min-width: 1px) { .x :is(.y) { gap: 0 } }')).toHaveLength(1);
  expect(problems('t.css', '@supports (aspect-ratio: 1) { .w:not(.a, .b) { gap: 0 } }')).toEqual([]);
  expect(problems('t.css', '@supports (aspect-ratio: 1) { .x:has(.y) { gap: 0 } }')).toHaveLength(1);
  expect(problems('t.css', '@supports not (aspect-ratio: 1) { .w:not(.a, .b) { gap: 0 } }')).toHaveLength(1);
  expect(problems('t.css', '@supports (aspect-ratio: 1) or (display: grid) { .w:not(.a, .b) { gap: 0 } }')).toHaveLength(1);
  expect(problems('t.css', '@supports selector(:has(a)) or (display: grid) { .x:has(.y) { gap: 0 } }')).toHaveLength(1);
  expect(problems('t.css', '@media (min-width: 1px) { .d:focus-visible { color: red } }\n.d.pb-focus-visible { color: red }')).toHaveLength(1);
  expect(problems('t.css', '@media (min-width: 1px) { .d:focus-visible { color: red } .d.pb-focus-visible { color: red } }')).toEqual([]);
  expect(problems('t.css', '/* :is(.a, .b) */ .x { content: ":is(" }')).toEqual([]);
});

test('the panel\'s styles use no selector that Chromium 80 drops, apart from the reviewed :has() rules', () => {
  const found = sheets().flatMap(([name, css]) => problems(name, css));
  expect(found).toEqual([]);
  // every accepted :has() rule still exists, so the list cannot hide a new one under an old name
  const has = sheets().flatMap(([name, css]) => rules(css).flatMap((r) => r.selectors.filter((s) => s.includes(':has(')).map((s) => `${name} ${s}`)));
  expect([...new Set(has)].sort()).toEqual([...ACCEPTED_HAS].sort());
});

test('the panel\'s code passes no such selector to querySelector, closest or matches', () => {
  const files = (dir) => fs.readdirSync(dir, { withFileTypes: true }).flatMap((e) =>
    e.isDirectory() ? (e.name === 'fonts' ? [] : files(path.join(dir, e.name))) : e.name.endsWith('.js') && !e.name.startsWith('locale') ? [path.join(dir, e.name)] : []);
  const found = [];
  for (const file of files(WWW)) {
    if (path.basename(file) === 'compat.js') continue; // it asks the engine about :focus-visible, inside a try
    fs.readFileSync(file, 'utf8').split('\n').forEach((line, i) => {
      const code = line.replace(/\/\/.*$/, '');
      if (/['"`][^'"`]*(:is\(|:where\(|:has\(|:focus-visible|:not\([^()'"`]*,)/.test(code)) found.push(`${path.relative(WWW, file)}:${i + 1}`);
    });
  }
  expect(found).toEqual([]);
});

// margin-inline, padding-block, border-inline, border-block-color, ...: not the -start/-end longhands, and not a custom
// property such as --margin-inline
const LOGICAL_SHORTHAND = /(^|[\s;{'"`])(margin|padding|border)-(inline|block)(-(width|style|color))?\s*:/;
const LOGICAL_SHORTHAND_JS = /\.style\.(margin|padding|border)(Inline|Block)(Width|Style|Color)?\b/;

test('the shorthand matcher tells margin-inline from its longhands and from custom properties', () => {
  expect(LOGICAL_SHORTHAND.test('a { padding-inline: 4px 6px }')).toBe(true);
  expect(LOGICAL_SHORTHAND.test('a{margin-block:auto}')).toBe(true);
  expect(LOGICAL_SHORTHAND.test('a { border-inline-color: red }')).toBe(true);
  expect(LOGICAL_SHORTHAND.test("el.style.cssText = 'padding-block: 2px'")).toBe(true);
  expect(LOGICAL_SHORTHAND.test('a { padding-inline-start: 4px; margin-block-end: 2px; border-inline-start: 1px solid }')).toBe(false);
  expect(LOGICAL_SHORTHAND.test('a { --margin-inline: 4px }')).toBe(false);
  expect(LOGICAL_SHORTHAND_JS.test('el.style.paddingInline = "4px"')).toBe(true);
  expect(LOGICAL_SHORTHAND_JS.test('el.style.paddingInlineStart = "4px"')).toBe(false);
});

test('the panel writes the logical longhands, which Chromium 80 knows, not the shorthands of Chromium 87', () => {
  const found = [];
  const strip = (s) => s.replace(/\/\*[\s\S]*?\*\//g, (c) => c.replace(/[^\n]/g, ' '));
  for (const [name, css] of sheets())
    strip(css).split('\n').forEach((line, i) => { if (LOGICAL_SHORTHAND.test(line)) found.push(`${name}:${i + 1}`); });
  const files = (dir) => fs.readdirSync(dir, { withFileTypes: true }).flatMap((e) =>
    e.isDirectory() ? (e.name === 'fonts' ? [] : files(path.join(dir, e.name))) : e.name.endsWith('.js') && !e.name.startsWith('locale') ? [path.join(dir, e.name)] : []);
  for (const file of files(WWW))
    fs.readFileSync(file, 'utf8').split('\n').forEach((line, i) => {
      const code = line.replace(/\/\/.*$/, '');
      if (LOGICAL_SHORTHAND_JS.test(code) || /['"`][^'"`]*(margin|padding|border)-(inline|block)(-(width|style|color))?\s*:/.test(code)) found.push(`${path.relative(WWW, file)}:${i + 1}`);
    });
  expect(found).toEqual([]);
});

test('without :focus-visible, a focus from the keyboard gets .pb-focus-visible and a tap does not', async ({ page }) => {
  await page.addInitScript(() => {
    const query = Document.prototype.querySelector;
    Document.prototype.querySelector = function (s) {
      if (s === ':focus-visible') throw new DOMException(`'${s}' is not a valid selector.`, 'SyntaxError');
      return query.call(this, s);
    };
  });
  await page.goto('/panel/');
  const button = page.locator('#pager button:visible').first();
  await expect(button).toBeVisible();
  await page.keyboard.press('Shift');
  await button.evaluate((b) => b.focus());
  await expect(button).toHaveClass(/\bpb-focus-visible\b/);
  await button.evaluate((b) => b.blur());
  await expect(button).not.toHaveClass(/\bpb-focus-visible\b/);
  await page.mouse.move(1, 1);
  await page.mouse.down();
  await page.mouse.up();
  await button.evaluate((b) => b.focus());
  await expect(button).not.toHaveClass(/\bpb-focus-visible\b/);
  // tapped first, then a key on the element that has the focus: its ring shows
  await page.keyboard.press('Shift');
  await expect(button).toBeFocused();
  await expect(button).toHaveClass(/\bpb-focus-visible\b/);
  // reached by the keyboard, then tapped where it is: the ring goes, the focus stays
  await button.evaluate((b) => b.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true })));
  await expect(button).toBeFocused();
  await expect(button).not.toHaveClass(/\bpb-focus-visible\b/);
});

test('with :focus-visible the engine draws the ring itself and compat.js sets no class', async ({ page }) => {
  await page.goto('/panel/');
  const button = page.locator('#pager button:visible').first();
  await page.keyboard.press('Shift');
  await button.evaluate((b) => b.focus());
  await expect(button).not.toHaveClass(/\bpb-focus-visible\b/);
});
