// Exercise the real storage helpers without loading the UI or touching user data.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { setImmediate as nextTurn } from 'node:timers/promises';
import vm from 'node:vm';

const source = readFileSync(new URL('../src/main.js', import.meta.url), 'utf8');
const start = source.indexOf('function idb() {');
const end = source.indexOf('async function idbGet(', start);
assert.ok(start >= 0 && end > start, 'storage helpers must be found in main.js');

async function startWrite({ openError, putError } = {}) {
  const writes = [];
  const transaction = {
    error: null,
    objectStore(name) {
      assert.equal(name, 'kv');
      return { put(value, key) {
        if (putError) throw putError;
        writes.push({ key, value });
        return {}; // A successful put request is not yet a committed transaction.
      } };
    },
  };
  const db = {
    transaction(name, mode) {
      assert.equal(name, 'kv');
      assert.equal(mode, 'readwrite');
      return transaction;
    },
  };
  const indexedDB = {
    open(name, version) {
      assert.equal(name, 'livery-paint');
      assert.equal(version, 1);
      const request = { result: db, error: openError };
      queueMicrotask(() => openError ? request.onerror() : request.onsuccess());
      return request;
    },
  };
  const idbSet = vm.runInNewContext(`${source.slice(start, end)}\nidbSet;`, { indexedDB, DOMException });
  const value = { layers: ['synthetic paint'] };
  let outcome = { status: 'pending' };
  // Observe rejection immediately, so failures cannot become unhandled rejections.
  idbSet('autosave2:test-car', value).then(
    () => { outcome = { status: 'fulfilled' }; },
    error => { outcome = { status: 'rejected', error }; },
  );
  await nextTurn();
  return { transaction, writes, value, outcome: () => outcome };
}

test('idbSet rejects a commit abort without a transaction error event', async () => {
  const write = await startWrite();
  const error = new DOMException('Commit failed', 'AbortError');
  write.transaction.error = error;
  write.transaction.onabort?.();
  await nextTurn();
  assert.equal(write.outcome().status, 'rejected', 'commit abort must not leave autosave pending');
  assert.equal(write.outcome().error, error);
});

test('idbSet rejects an abort even when transaction.error is null', async () => {
  const write = await startWrite();
  write.transaction.onabort?.();
  await nextTurn();
  assert.equal(write.outcome().status, 'rejected', 'abort without an error must not leave autosave pending');
  assert.ok(write.outcome().error instanceof DOMException);
  assert.equal(write.outcome().error.name, 'AbortError');
});

test('idbSet writes the requested value and waits for transaction completion', async () => {
  const write = await startWrite();
  assert.deepEqual(write.writes, [{ key: 'autosave2:test-car', value: write.value }]);
  assert.equal(write.outcome().status, 'pending', 'put alone must not report a successful save');
  write.transaction.oncomplete();
  await nextTurn();
  assert.equal(write.outcome().status, 'fulfilled');
});

test('idbSet preserves ordinary transaction errors', async () => {
  const write = await startWrite();
  const error = new DOMException('Storage full', 'QuotaExceededError');
  write.transaction.error = error;
  write.transaction.onerror();
  await nextTurn();
  assert.equal(write.outcome().status, 'rejected');
  assert.equal(write.outcome().error, error);
});

test('idbSet preserves database open errors', async () => {
  const error = new DOMException('Storage unavailable', 'UnknownError');
  const write = await startWrite({ openError: error });
  assert.equal(write.outcome().status, 'rejected');
  assert.equal(write.outcome().error, error);
  assert.equal(write.writes.length, 0);
});

test('idbSet preserves synchronous put errors', async () => {
  const error = new DOMException('Value cannot be cloned', 'DataCloneError');
  const write = await startWrite({ putError: error });
  assert.equal(write.outcome().status, 'rejected');
  assert.equal(write.outcome().error, error);
  assert.equal(write.writes.length, 0);
});
