import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  DEFAULT_STUDIO_SETTINGS,
  VALID_LANGUAGES,
  escapeRegexPattern,
  formatI18n,
  normalizeLanguageSetting,
  normalizeLocaleKey,
  normalizeSettings,
  parseLocalePatterns,
  upsertLocalePattern
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '../..');

test('normalizeLanguageSetting maps supported locales and defaults unknown to auto', () => {
  assert.deepEqual(VALID_LANGUAGES, ['auto', 'en', 'zh-TW', 'zh-CN', 'ja']);
  assert.equal(DEFAULT_STUDIO_SETTINGS.language, 'auto');

  assert.equal(normalizeLanguageSetting(null), 'auto');
  assert.equal(normalizeLanguageSetting(''), 'auto');
  assert.equal(normalizeLanguageSetting('AUTO'), 'auto');
  assert.equal(normalizeLanguageSetting('en'), 'en');
  assert.equal(normalizeLanguageSetting('en_US'), 'en');
  assert.equal(normalizeLanguageSetting('zh-tw'), 'zh-TW');
  assert.equal(normalizeLanguageSetting('zh_Hant'), 'zh-TW');
  assert.equal(normalizeLanguageSetting('zh-HK'), 'zh-TW');
  assert.equal(normalizeLanguageSetting('zh-cn'), 'zh-CN');
  assert.equal(normalizeLanguageSetting('zh_Hans'), 'zh-CN');
  assert.equal(normalizeLanguageSetting('zh-SG'), 'zh-CN');
  assert.equal(normalizeLanguageSetting('ja'), 'ja');
  assert.equal(normalizeLanguageSetting('ja_JP'), 'ja');
  assert.equal(normalizeLanguageSetting('Japanese'), 'ja');
  assert.equal(normalizeLanguageSetting('klingon'), 'auto');

  const normalized = normalizeSettings({ language: 'zh_Hant', theme: 'light' });
  assert.equal(normalized.language, 'zh-TW');
  assert.equal(normalized.theme, 'light');
});

test('formatI18n resolves keys, falls back cleanly, and interpolates array and named params', () => {
  const dict = {
    'nav.workflows': '工作流程',
    'empty.val': '',
    'fmt.indexed': 'Captured [{0}] ({1})',
    'fmt.named': '{count} selected in {view}'
  };

  assert.equal(formatI18n(dict, 'nav.workflows'), '工作流程');
  assert.equal(formatI18n(dict, 'empty.val', null, 'Fallback'), 'Fallback');
  assert.equal(formatI18n(dict, 'missing.key', null, 'Fallback Text'), 'Fallback Text');
  assert.equal(formatI18n(dict, 'missing.key'), 'missing.key');
  assert.equal(formatI18n(null, 'missing.key'), 'missing.key');

  assert.equal(formatI18n(dict, 'fmt.indexed', [2, 'ja']), 'Captured [2] (ja)');
  assert.equal(formatI18n(dict, 'fmt.indexed', [2]), 'Captured [2] ({1})');
  assert.equal(formatI18n(dict, 'fmt.named', { count: 4, view: 'Canvas' }), '4 selected in Canvas');
  assert.equal(formatI18n(dict, 'fmt.named', { count: 4 }), '4 selected in {view}');
});

test('upsertLocalePattern preserves other locales, updates in place, and supports JSON maps', () => {
  assert.equal(normalizeLocaleKey('zh_Hant'), 'zh-TW');
  assert.equal(normalizeLocaleKey('zh_Hans'), 'zh-CN');
  assert.equal(normalizeLocaleKey('Japanese'), 'ja');

  // Empty -> first entry
  const step1 = upsertLocalePattern('', 'en', escapeRegexPattern('Tradecraft Leves (All)'));
  assert.equal(step1, 'en=Tradecraft Leves \\(All\\)');

  // Add zh-TW and ja without overwriting en
  const step2 = upsertLocalePattern(step1, 'zh-TW', '製作理符');
  const step3 = upsertLocalePattern(step2, 'ja', '製作稼業');
  assert.equal(step3, 'en=Tradecraft Leves \\(All\\)\nzh-TW=製作理符\nja=製作稼業');

  // Update zh-TW in place — must never overwrite zh-CN or duplicate zh-TW
  const step4 = upsertLocalePattern(step3, 'zh-Hant', '製作理符 \\(HQ\\)');
  assert.equal(step4, 'en=Tradecraft Leves \\(All\\)\nzh-TW=製作理符 \\(HQ\\)\nja=製作稼業');

  const parsed = parseLocalePatterns(step4);
  assert.equal(parsed.en, 'Tradecraft Leves \\(All\\)');
  assert.equal(parsed['zh-TW'], '製作理符 \\(HQ\\)');
  assert.equal(parsed.ja, '製作稼業');
  assert.equal(parsed['zh-CN'], undefined);

  // JSON map input preserves JSON format cleanly
  const jsonUpdated = upsertLocalePattern('{"en":"Tradecraft","ja":"製作稼業"}', 'zh-CN', '制作理符');
  const jsonParsed = JSON.parse(jsonUpdated);
  assert.deepEqual(jsonParsed, { en: 'Tradecraft', ja: '製作稼業', 'zh-CN': '制作理符' });
});

test('embedded localization JSON dictionaries have full key parity and work with formatI18n', () => {
  const locDir = path.join(repoRoot, 'src', 'AetherFlow.Core', 'Localization');
  const en = JSON.parse(fs.readFileSync(path.join(locDir, 'en.json'), 'utf8'));
  const enKeys = Object.keys(en).sort();
  assert.ok(enKeys.length >= 100, `Expected >= 100 keys in en.json, found ${enKeys.length}`);

  for (const lang of ['en', 'zh-TW', 'zh-CN', 'ja']) {
    const dict = JSON.parse(fs.readFileSync(path.join(locDir, `${lang}.json`), 'utf8'));
    assert.deepEqual(Object.keys(dict).sort(), enKeys, `${lang}.json keys must match en.json`);
    for (const k of enKeys) {
      assert.ok(typeof dict[k] === 'string' && dict[k].trim().length > 0, `${lang}.json[${k}] must be non-empty`);
    }
    assert.equal(formatI18n(dict, 'nav.workflows'), dict['nav.workflows']);
  }
});
