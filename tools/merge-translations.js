// Writes the corrections exported from Settings › System › Translations into the locale files, so that a pull request
// shows them as an ordinary diff per language:
//
//   node tools/merge-translations.js phonebox-translations.json [--dry-run]
//
// The export is { language: { entry: text } }, its entries keyed as the settings save them: dictionary keys as they are,
// catalog and panel entries as "tc:" and "tp:" followed by their English text. Each text is checked again as the agent
// and the panel check a correction (overrideProblem in i18n.js: text only, the placeholders of its English text).
//
// A translation the interface already ships is changed where it is written, in a locale-*.js file or in i18n.js. To find
// that place, the dictionaries are loaded as settings.html loads them, with every string literal that holds the shipped
// text marked: the mark the language then shows is its literal. A literal that another text also comes from is left
// alone. A missing translation is added to a locale-*.js file that translates the same entry for other languages, or
// to the file that holds the language. The dictionaries are loaded once more at the end: each correction must show and
// no other text may change, or nothing is written. The corrections that cannot be merged are listed with the reason,
// and the script then exits with 1.
'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const ROOT = path.resolve(__dirname, '..');
const WWW = path.join(ROOT, 'android/app/src/main/assets/www');
const SETTINGS = path.join(ROOT, 'agent/PhoneBox.Agent/settings.html');
const DICTS = { strings: 'STRINGS', catalog: 'CATALOG', panel: 'PANEL' };
const MARK = '\u0001'; // no text of the interface holds it
const has = (o, k) => !!o && typeof o === 'object' && Object.prototype.hasOwnProperty.call(o, k);

// the dictionary scripts, in the order settings.html loads them
function scriptNames() {
  const html = fs.readFileSync(SETTINGS, 'utf8');
  return [...html.matchAll(/<script src="\.\.\/panel\/((?:locale-[\w-]+|i18n)\.js)"><\/script>/g)].map((m) => m[1]);
}

// PhoneBoxI18n as these sources build it (a Map of file name to text, in loading order)
function load(sources) {
  const sandbox = { localStorage: { getItem: () => null, setItem() {} }, navigator: { languages: ['en'], language: 'en' } };
  sandbox.window = sandbox;
  vm.createContext(sandbox);
  for (const [name, text] of sources) vm.runInContext(text, sandbox, { filename: name });
  return sandbox.PhoneBoxI18n;
}

const entryOf = (key) => (key.startsWith('tc:') ? { dict: 'catalog', k: key.slice(3) }
  : key.startsWith('tp:') ? { dict: 'panel', k: key.slice(3) } : { dict: 'strings', k: key });
// "panel fr Clock" → "fr tp:Clock"
const nameOf = (id) => { const [dict, lang, ...k] = id.split(' '); return `${lang} ${{ strings: '', catalog: 'tc:', panel: 'tp:' }[dict]}${k.join(' ')}`; };
const shipped = (I, lang, e) => (has(I[DICTS[e.dict]][lang], e.k) ? I[DICTS[e.dict]][lang][e.k] : undefined);

// every text of every language: "dict lang key" → text
function snapshot(I) {
  const out = new Map();
  for (const [dict, name] of Object.entries(DICTS))
    for (const [lang, map] of Object.entries(I[name])) for (const [k, v] of Object.entries(map || {})) out.set(`${dict} ${lang} ${k}`, v);
  return out;
}

// The string literals of a script, as [start, end]. Comments, template literals and regular expressions are skipped;
// a literal missed here is reported as one the script cannot find.
function literals(src) {
  const out = [];
  let i = 0, prev = '';
  while (i < src.length) {
    const c = src[i], d = src[i + 1];
    if (c === '/' && d === '/') { const e = src.indexOf('\n', i); i = e < 0 ? src.length : e; continue; }
    if (c === '/' && d === '*') { const e = src.indexOf('*/', i + 2); i = e < 0 ? src.length : e + 2; continue; }
    if (c === '"' || c === "'" || c === '`') {
      let j = i + 1;
      while (j < src.length && src[j] !== c && (c === '`' || src[j] !== '\n')) j += src[j] === '\\' ? 2 : 1;
      if (c !== '`' && src[j] === c) out.push([i, j + 1]);
      i = j + 1; prev = 'x'; continue;
    }
    if (c === '/' && (prev === '' || '(,=:[!&|?{};+-*%<>~^'.includes(prev))) {
      let j = i + 1, inClass = false;
      for (; j < src.length && src[j] !== '\n' && (inClass || src[j] !== '/'); j++) {
        if (src[j] === '\\') j++; else if (src[j] === '[') inClass = true; else if (src[j] === ']') inClass = false;
      }
      i = j + 1; prev = 'x'; continue;
    }
    if (!/\s/.test(c)) prev = c;
    i++;
  }
  return out;
}

function decode(lit) {
  try {
    if (lit[0] === '"') return JSON.parse(lit);
    return JSON.parse('"' + lit.slice(1, -1).replace(/\\'/g, "'").replace(/"/g, '\\"') + '"');
  } catch (_) {
    try { return vm.runInNewContext(lit); } catch (_) { return undefined; }
  }
}

// a literal for text, in the quotes of the one it replaces
function encode(text, quote) {
  const json = JSON.stringify(text);
  return quote === '"' ? json : "'" + json.slice(1, -1).replace(/\\"/g, '"').replace(/'/g, "\\'") + "'";
}

// The JSON literal of a locale pack, read the way check-release.py reads it
const packCache = new Map();
function packLiteral(text) {
  if (packCache.has(text)) return packCache.get(text);
  const start = text.indexOf('{', text.indexOf('{', text.indexOf('window.PhoneBoxLocaleData = ')) + 1);
  const end = text.lastIndexOf('}') + 1;
  const lit = { start, end, data: JSON.parse(text.slice(start, end)) };
  packCache.set(text, lit);
  return lit;
}
// a pack merged deeply into the others (pbNightMerge and its kind): a language it adds does not replace the language
const deepPack = (text) => /Object\.assign\(\s*pb\w*Merge\(/.test(text);

// The objects of a pack's literal by path ('' the whole, 'fr', 'fr strings'): where each opens and where its last member
// ends, which is where a member is added
function objects(text, start) {
  const out = new Map();
  let i = start;
  const ws = () => { while (/\s/.test(text[i])) i++; };
  const str = () => { const s = i++; while (text[i] !== '"') i += text[i] === '\\' ? 2 : 1; i++; return JSON.parse(text.slice(s, i)); };
  const value = (p, depth) => {
    ws();
    if (text[i] === '{' || text[i] === '[') {
      const close = text[i] === '{' ? '}' : ']', o = { open: i, last: -1 };
      i++; ws();
      while (text[i] !== close) {
        let k = null;
        if (close === '}') { k = str(); ws(); i++; }
        value(close === '}' && depth < 2 && p !== null ? (p ? p + ' ' : '') + k : null, depth + 1);
        o.last = i; ws();
        if (text[i] === ',') i++;
        ws();
      }
      i++;
      if (p !== null) out.set(p, o);
    } else if (text[i] === '"') str();
    else while (!/[\s,}\]]/.test(text[i])) i++;
  };
  value('', 0);
  return out;
}
// the indentation of the line that holds the character before `at`
const indentAt = (text, at) => text.slice(text.lastIndexOf('\n', at - 1) + 1).match(/^ */)[0];

// Adds lang → dict → k: text to a pack, in the object that should hold it: undefined when the pack has no place for it
function insert(text, lang, dict, k, value) {
  const lit = packLiteral(text), objs = objects(text, lit.start);
  const member = (ind) => `${ind}${JSON.stringify(k)}: ${JSON.stringify(value)}`;
  const section = objs.get(`${lang} ${dict}`), block = objs.get(lang), top = objs.get('');
  if (section && section.last >= 0) {
    const ind = indentAt(text, section.last);
    return text.slice(0, section.last) + ',\n' + member(ind) + text.slice(section.last);
  }
  if (!section && block && block.last >= 0) {
    const ind = indentAt(text, block.last);
    return text.slice(0, block.last) + `,\n${ind}${JSON.stringify(dict)}: {\n${member(ind + '  ')}\n${ind}}` + text.slice(block.last);
  }
  if (!block && top.last >= 0 && deepPack(text)) {
    const ind = indentAt(text, top.last);
    return text.slice(0, top.last) + `,\n${ind}${JSON.stringify(lang)}: {\n${ind}  ${JSON.stringify(dict)}: {\n${member(ind + '    ')}\n${ind}  }\n${ind}}` + text.slice(top.last);
  }
  return undefined;
}

// the packs where a missing translation may go, best first: those that translate the entry for other languages (and
// already have the language, or merge deeply), then those that hold the language
function placesFor(sources, lang, e) {
  const first = [], then = [];
  for (const [name, text] of sources) {
    if (name === 'i18n.js') continue;
    const data = packLiteral(text).data;
    const deep = deepPack(text);
    if (Object.entries(data).some(([l, pack]) => l !== lang && has(pack[e.dict], e.k)) && (deep || has(data, lang)))
      first.push({ name, score: has(data[lang], e.dict) ? 2 : has(data, lang) ? 1 : 0 });
    else if (has(data, lang)) then.push({ name, score: deep ? 0 : 1 });
  }
  const best = (a, b) => b.score - a.score; // the later file wins a tie: it is the more specific one
  return [...first.reverse().sort(best), ...then.reverse().sort(best)].map((p) => p.name);
}

const PROBLEMS = {
  empty: () => 'it is empty',
  html: () => 'its English text holds a tag: correct it in a pull request by hand',
  long: (p) => `it is longer than ${p.max} characters`,
  keep: (p) => `it lost the placeholders ${p.tokens.join(', ')}`,
  remove: (p) => `it adds the placeholders ${p.tokens.join(', ')}`,
  markup: () => 'it holds something that opens markup (<)',
  unclosed: () => 'it holds a brace that makes a placeholder',
};

function lineOf(text, at) { let n = 1; for (let i = text.indexOf('\n'); i >= 0 && i < at; i = text.indexOf('\n', i + 1)) n++; return n; }

const USAGE = 'Usage: node tools/merge-translations.js phonebox-translations.json [--dry-run]';

function main(argv) {
  const dry = argv.includes('--dry-run');
  // an option it does not know is refused before anything is read: --dryrun must not write the files
  const unknown = argv.filter((a) => a.startsWith('-') && a !== '--dry-run');
  if (unknown.length) {
    console.error(`Unknown option ${unknown[0]}. ${USAGE}`);
    return 2;
  }
  const files = argv.filter((a) => !a.startsWith('-'));
  if (files.length !== 1) {
    console.error(USAGE);
    return 2;
  }
  let input;
  try { input = JSON.parse(fs.readFileSync(files[0], 'utf8')); } catch (e) { console.error(`Cannot read ${files[0]}: ${e.message}`); return 2; }
  if (!input || typeof input !== 'object' || Array.isArray(input)) { console.error('The file is not { language: { entry: text } }.'); return 2; }

  const names = scriptNames();
  const original = new Map(names.map((n) => [n, fs.readFileSync(path.join(WWW, n), 'utf8')]));
  const I = load(original);
  const before = snapshot(I);
  const codes = new Set(I.LANGUAGES.map((l) => l.code));
  const known = (e) => (e.dict === 'strings' ? has(I.STRINGS.en, e.k) : Object.values(I[DICTS[e.dict]]).some((m) => has(m, e.k)));

  const skipped = [], todo = [];
  let same = 0;
  for (const [lang, map] of Object.entries(input)) {
    if (lang === 'en') { skipped.push([lang, '*', 'English is the source text: change it in the code']); continue; }
    if (!codes.has(lang)) { skipped.push([lang, '*', 'not a language of the interface']); continue; }
    if (!map || typeof map !== 'object' || Array.isArray(map)) { skipped.push([lang, '*', 'not { entry: text }']); continue; }
    for (const [key, text] of Object.entries(map)) {
      const e = entryOf(key);
      if (!e.k || !known(e)) { skipped.push([lang, key, 'not an entry of the interface']); continue; }
      const english = e.dict === 'strings' ? I.STRINGS.en[e.k] : e.k;
      const problem = typeof text === 'string' ? I.overrideProblem(english, text) : { kind: 'empty' };
      if (problem) { skipped.push([lang, key, (PROBLEMS[problem.kind] || (() => problem.kind))(problem)]); continue; }
      const now = shipped(I, lang, e);
      if (now === text) { same++; continue; }
      todo.push({ lang, key, e, text, now });
    }
  }

  // which literal each shipped translation comes from: mark every literal that holds it, and look at what shows
  const wanted = new Set(todo.filter((c) => c.now !== undefined).map((c) => c.now));
  const candidates = []; // { name, start, end }
  for (const [name, text] of original)
    for (const [start, end] of literals(text)) {
      const raw = text.slice(start, end);
      // a key of an object (after { or , and before :) names an entry, it is not its text: a catalog or panel entry
      // shipped as its English ("Moon": "Moon") would otherwise be renamed by its mark, and never found
      const before = text.slice(0, start).trimEnd().slice(-1), after = text.slice(end).trimStart()[0];
      if ((before === '{' || before === ',') && after === ':') continue;
      if (raw.length > 2 && wanted.has(decode(raw))) candidates.push({ name, start, end, value: decode(raw) });
    }
  const marked = (list) => {
    const sources = new Map(original);
    const byFile = new Map();
    for (const c of list) (byFile.get(c.name) || byFile.set(c.name, []).get(c.name)).push(c);
    for (const [name, cs] of byFile) {
      let text = sources.get(name);
      for (const c of [...cs].sort((a, b) => b.start - a.start)) text = text.slice(0, c.start) + `"\\u0001${candidates.indexOf(c)}\\u0001"` + text.slice(c.end);
      sources.set(name, text);
    }
    return load(sources);
  };
  const sourceOf = new Map(); // correction → candidate, or the reason there is none
  const changes = todo.filter((c) => c.now !== undefined);
  const settle = (cs, M) => {
    const users = new Map(); // candidate index → the texts that show its mark
    for (const [id, v] of snapshot(M)) for (const m of String(v).matchAll(/\u0001(\d+)\u0001/g)) (users.get(+m[1]) || users.set(+m[1], []).get(+m[1])).push(id);
    for (const c of cs) {
      const v = shipped(M, c.lang, c.e);
      const m = typeof v === 'string' && v.match(/^\u0001(\d+)\u0001$/);
      if (!m) { sourceOf.set(c, typeof v === 'string' && v.includes(MARK) ? 'it is built from several texts: change it by hand' : 'cannot find where it is written: change it by hand'); continue; }
      const others = users.get(+m[1]).filter((id) => !changes.some((o) => o.text === c.text && id === `${o.e.dict} ${o.lang} ${o.e.k}`));
      sourceOf.set(c, others.length ? `the same literal also gives ${others.slice(0, 3).map(nameOf).join(', ')}${others.length > 3 ? ` and ${others.length - 3} more` : ''}: change it by hand` : candidates[+m[1]]);
    }
  };
  if (changes.length) {
    try { settle(changes, marked(candidates)); } catch (_) {
      // a mark broke a script: one correction at a time, then one literal at a time
      for (const c of changes) {
        const mine = candidates.filter((x) => x.value === c.now);
        try { settle([c], marked(mine)); } catch (_) {
          sourceOf.set(c, 'cannot find where it is written: change it by hand');
          for (const x of mine) { try { const M = marked([x]); if (shipped(M, c.lang, c.e) === `${MARK}${candidates.indexOf(x)}${MARK}`) { settle([c], M); break; } } catch (_) { } }
        }
      }
    }
  }

  // the edits: each literal once, in its own quotes; then the missing translations
  const sources = new Map(original);
  const done = [], edits = new Map();
  for (const c of changes) {
    const src = sourceOf.get(c);
    if (typeof src === 'string') { skipped.push([c.lang, c.key, src]); continue; }
    edits.set(src, c.text);
    done.push({ ...c, how: 'changed', where: `${src.name}:${lineOf(original.get(src.name), src.start)}` });
  }
  for (const name of new Set([...edits.keys()].map((s) => s.name))) {
    let text = sources.get(name);
    for (const s of [...edits.keys()].filter((x) => x.name === name).sort((a, b) => b.start - a.start))
      text = text.slice(0, s.start) + encode(edits.get(s), text[s.start]) + text.slice(s.end);
    sources.set(name, text);
  }
  const expected = new Map(before);
  for (const c of done) expected.set(`${c.e.dict} ${c.lang} ${c.e.k}`, c.text);
  const differences = (M) => {
    const now = snapshot(M), out = [];
    for (const id of new Set([...expected.keys(), ...now.keys()])) if (expected.get(id) !== now.get(id)) out.push(id);
    return out;
  };
  // The missing translations, each in the first pack that can take it: all at once, checked together, and one at a time
  // through the other packs only when that fails
  const additions = todo.filter((x) => x.now === undefined);
  const idOf = (c) => `${c.e.dict} ${c.lang} ${c.e.k}`;
  const shows = (trial) => { try { return !differences(load(trial)).length; } catch (_) { return false; } };
  const together = new Map(sources), first = [];
  for (const c of additions)
    for (const name of placesFor(together, c.lang, c.e)) {
      const text = insert(together.get(name), c.lang, c.e.dict, c.e.k, c.text);
      if (text !== undefined) { together.set(name, text); first.push([c, name]); break; }
    }
  for (const [c] of first) expected.set(idOf(c), c.text);
  let checked = null; // the sources last loaded and found right
  if (additions.length && first.length === additions.length && shows(together)) {
    for (const [name, text] of together) sources.set(name, text);
    checked = together;
    for (const [c, name] of first) done.push({ ...c, how: 'added', where: name });
  } else {
    for (const [c] of first) expected.delete(idOf(c));
    for (const c of additions) {
      let placed = null;
      expected.set(idOf(c), c.text);
      for (const name of placesFor(sources, c.lang, c.e)) {
        const text = insert(sources.get(name), c.lang, c.e.dict, c.e.k, c.text);
        const trial = text === undefined ? null : new Map(sources).set(name, text);
        if (trial && shows(trial)) { sources.set(name, text); placed = name; checked = trial; break; }
      }
      if (placed) done.push({ ...c, how: 'added', where: placed });
      else { expected.delete(idOf(c)); skipped.push([c.lang, c.key, 'no locale file can take it without changing another text: add it by hand']); }
    }
  }

  // all of it together, once more
  const changed = [...sources].filter(([name, text]) => text !== original.get(name)).map(([name]) => name);
  if (changed.length) {
    let wrong;
    try {
      wrong = checked && [...sources].every(([name, text]) => checked.get(name) === text) ? [] : differences(load(sources));
      for (const name of changed) if (name !== 'i18n.js') packLiteral(sources.get(name)); // still JSON for check-release.py
    } catch (e) { wrong = [e.message]; }
    if (wrong.length) {
      console.error(`Nothing written: the result would not be what the corrections ask, for example ${wrong.slice(0, 3).join('; ')}.`);
      return 1;
    }
  }

  const byLang = new Map();
  for (const c of done) (byLang.get(c.lang) || byLang.set(c.lang, []).get(c.lang)).push(c);
  for (const [lang, cs] of byLang) {
    const n = (how) => cs.filter((c) => c.how === how).length;
    console.log(`${lang}: ${n('changed')} changed, ${n('added')} added`);
    for (const c of cs) console.log(`  ${c.how === 'changed' ? '~' : '+'} ${c.key}  (${c.where})`);
  }
  if (same) console.log(`${same} already shipped as they are: nothing to do for them.`);
  if (skipped.length) {
    console.log(`Left out (${skipped.length}):`);
    for (const [lang, key, why] of skipped) console.log(`  ${lang} ${key}: ${why}`);
  }
  if (!changed.length) console.log('No file to change.');
  else if (dry) console.log(`Would change ${changed.length} file(s): ${changed.join(', ')} (--dry-run: nothing written).`);
  else {
    for (const name of changed) fs.writeFileSync(path.join(WWW, name), sources.get(name));
    console.log(`Changed ${changed.length} file(s): ${changed.join(', ')}. Run python tools/check-release.py and the localization tests next.`);
  }
  return skipped.length ? 1 : 0;
}

if (require.main === module) process.exitCode = main(process.argv.slice(2));
module.exports = { main };
