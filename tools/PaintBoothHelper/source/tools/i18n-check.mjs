import fs from 'node:fs';
import path from 'node:path';
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const en = JSON.parse(fs.readFileSync(path.join(root, 'src/locales/en.json'), 'utf8'));
const keys = Object.keys(en).sort();
const placeholders = text => (text.match(/\{\w+\}/g) || []).sort();
const languages = ['en', 'nl', 'de', 'fr', 'es', 'it', 'pl', 'ko', 'ru', 'pt'];
let count = 0;
for (const language of languages) {
  const rows = JSON.parse(fs.readFileSync(path.join(root, 'src/locales', language + '.json'), 'utf8'));
  assert.deepEqual(Object.keys(rows).sort(), keys, language + ' coverage');
  for (const key of keys) { assert.equal(typeof rows[key], 'string'); assert.ok(rows[key].trim()); assert.deepEqual(placeholders(rows[key]), placeholders(en[key]), language + ' ' + key); count++; }
}
for (const name of fs.readdirSync(path.join(root, 'src')).filter(name => name.endsWith('.js'))) {
  const source = fs.readFileSync(path.join(root, 'src', name), 'utf8');
  for (const match of source.matchAll(/\bpt\(["']([^"']+)["']/g)) assert.ok(en[match[1]], name + ' unknown key ' + match[1]);
}
console.log(`PAINTBOOTH_I18N ${languages.length} languages; ${keys.length} keys; ${count} checked values`);
