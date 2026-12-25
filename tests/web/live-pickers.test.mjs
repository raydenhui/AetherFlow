import test from 'node:test';
import assert from 'node:assert/strict';
import {
  escapeRegexPattern,
  parseConfigValue
} from '../../src/AetherFlow.Plugin/Resources/Web/graph-store.js';

function createRng(seed) {
  let state = seed >>> 0;
  return () => {
    state = (Math.imul(1664525, state) + 1013904223) >>> 0;
    return state / 0x100000000;
  };
}

test('escapeRegexPattern escapes regex metacharacters while preserving CJK text', () => {
  assert.equal(escapeRegexPattern('Turn in (HQ) [1]'), 'Turn in \\(HQ\\) \\[1\\]');
  assert.equal(escapeRegexPattern('製作委託 (HQ) [1]'), '製作委託 \\(HQ\\) \\[1\\]');
  assert.equal(escapeRegexPattern('リーヴ受注 +100% $5.00?'), 'リーヴ受注 \\+100% \\$5\\.00\\?');
  assert.equal(escapeRegexPattern('a*b^c{1,2}|d\\e'), 'a\\*b\\^c\\{1,2\\}\\|d\\\\e');
  assert.equal(escapeRegexPattern(''), '');
  assert.equal(escapeRegexPattern(null), '');
  assert.equal(escapeRegexPattern(undefined), '');
});

test('parseConfigValue coerces levePicker integers and preserves template expressions', () => {
  assert.equal(parseConfigValue('1658', 'levePicker'), 1658);
  assert.equal(parseConfigValue(1658, 'levePicker'), 1658);
  assert.equal(parseConfigValue('{{ vars.leveId }}', 'levePicker'), '{{ vars.leveId }}');
  assert.equal(parseConfigValue('製作委託 \\(HQ\\)', 'menuPicker'), '製作委託 \\(HQ\\)');
});

test('seeded property: escaped regex pattern always compiles and matches the exact original string', () => {
  const rng = createRng(20260432);
  const alphabet = 'abcABC0123 .*+?^${}()|[]\\製作委託高茶リーヴ受注';

  for (let trial = 0; trial < 100; trial++) {
    const len = 1 + Math.floor(rng() * 32);
    let text = '';
    for (let i = 0; i < len; i++) {
      text += alphabet[Math.floor(rng() * alphabet.length)];
    }

    const escaped = escapeRegexPattern(text);
    const re = new RegExp(`^${escaped}$`);
    assert.equal(re.test(text), true, `Expected escaped pattern /${escaped}/ to match "${text}"`);
  }
});
