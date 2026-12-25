import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '../../..');
const enginePath = path.join(repoRoot, 'client/src/PrintWork.Desktop/WebUI/js/gh-filter-engine.js');
const fixturePath = path.join(repoRoot, 'client/tests/fixtures/gh-filter-orders-fixture.json');

// Load standalone browser ES module via UTF-8 data URL (no package.json required).
const engineSource = fs.readFileSync(enginePath, 'utf8');
const engineUrl = 'data:text/javascript;base64,' + Buffer.from(engineSource, 'utf8').toString('base64');
const engine = await import(engineUrl);
const fixture = JSON.parse(fs.readFileSync(fixturePath, 'utf8'));

function actorById(id) {
  const actor = fixture.actors.find((a) => a.id === id);
  assert.ok(actor, 'missing fixture actor: ' + id);
  return actor;
}

test('schema defines 20 field mappings and 10 value-list fields', () => {
  assert.equal(engine.ORDER_FILTER_FIELDS.length, 20);
  const listFields = engine.ORDER_FILTER_FIELDS.filter((f) => f.showValueList);
  assert.equal(listFields.length, 10);
  const expectedColKeys = new Set([
    'status', 'printer', 'material', 'performer', 'assignee',
    'customer', 'code', 'version', 'area', 'qty',
    'dims', 'finishes', 'received', 'due', 'doneAt',
    'ds923', 'ds918', 'seenAt', 'note', 'zone',
  ]);
  for (const f of engine.ORDER_FILTER_FIELDS) {
    assert.ok(expectedColKeys.has(f.colKey), 'unexpected colKey: ' + f.colKey);
    expectedColKeys.delete(f.colKey);
  }
  assert.equal(expectedColKeys.size, 0);
});

test('normalization_vectors match VietnameseTextNormalizer semantics', () => {
  for (const vec of fixture.normalization_vectors) {
    assert.equal(engine.normalizeVietnamese(vec.input), vec.expected, 'input=' + JSON.stringify(vec.input));
  }
});

test('all fixture cases match expected IDs or errors with exact UTF-16 offsets', () => {
  for (const c of fixture.cases) {
    const actor = actorById(c.actor);
    const compiled = engine.compile(c.query, {
      todayIso: fixture.todayIso,
      actor,
    });
    if (c.expected_error) {
      assert.equal(compiled.ok, false, c.id + ': expected error ' + c.expected_error);
      assert.equal(compiled.code, c.expected_error, c.id + ': wrong error code');
      assert.equal(compiled.offset, c.offset, c.id + ': wrong error offset');
      continue;
    }
    if (!compiled.ok) {
      assert.fail(c.id + ': unexpected error ' + compiled.code + ' at ' + compiled.offset + ' for ' + c.query);
    }
    const snapshot = fixture.orders.map((o) => o.id);
    const matched = engine.filterRows(fixture.orders, compiled);
    assert.deepEqual(matched.map((o) => o.id), c.expected_ids, c.id + ': query=' + c.query);
    assert.deepEqual(fixture.orders.map((o) => o.id), snapshot, c.id + ': input mutated');

    // Serialize round-trip preserves matched IDs.
    const roundTripQuery = engine.serialize(compiled.tokens);
    const recompiled = engine.compile(roundTripQuery, {
      todayIso: fixture.todayIso,
      actor,
    });
    assert.equal(recompiled.ok, true, c.id + ': round-trip failed for ' + roundTripQuery);
    assert.deepEqual(
      engine.filterRows(fixture.orders, recompiled).map((o) => o.id),
      c.expected_ids,
      c.id + ': round-trip mismatch for ' + roundTripQuery
    );
  }
});

test('hidden fields are excluded from free-text search', () => {
  const op = actorById('op-1');
  const compiled = engine.compile('external_internet', {
    todayIso: fixture.todayIso,
    actor: op,
  });
  assert.equal(compiled.ok, true);
  assert.deepEqual(engine.filterRows(fixture.orders, compiled), []);

  const mgr = actorById('mgr-1');
  const compiledMgr = engine.compile('external_internet', {
    todayIso: fixture.todayIso,
    actor: mgr,
    visibleFields: ['code', 'customer'],
  });
  assert.equal(compiledMgr.ok, true);
  assert.deepEqual(engine.filterRows(fixture.orders, compiledMgr), []);
});

test('fixture archives isolate duplicate order IDs', () => {
  assert.equal(fixture.archives.length, 2);
  assert.equal(fixture.archives[0].orders[0].id, 101);
  assert.equal(fixture.archives[1].orders[0].id, 101);
  assert.notEqual(
    fixture.archives[0].details['101'].order.customer_name,
    fixture.archives[1].details['101'].order.customer_name
  );
});

test('RBAC modifiers, allowedFields, and @me role checks fail closed', () => {
  const coord = actorById('coord-1');
  const op = actorById('op-1');
  const mgr = actorById('mgr-1');

  for (const q of ['no:nguon', 'has:nguon', '-nguon:office_lan']) {
    const res = engine.compile(q, { todayIso: fixture.todayIso, actor: coord });
    assert.equal(res.ok, false, q);
    assert.equal(res.code, 'unknown_field', q);
  }

  const restrictedMgr = engine.compile('may_in:Taimes', {
    todayIso: fixture.todayIso,
    actor: mgr,
    allowedFields: ['code', 'customer'],
  });
  assert.equal(restrictedMgr.ok, false);
  assert.equal(restrictedMgr.code, 'unknown_field');

  assert.equal(engine.compile('phu_trach:@me', { todayIso: fixture.todayIso, actor: op }).code, 'invalid_value');
  assert.equal(engine.compile('tho_in:@me', { todayIso: fixture.todayIso, actor: coord }).code, 'invalid_value');
});

test('operator errors, date overflow, ranges, and glob/AND/OR round-trips', () => {
  const coord = actorById('coord-1');
  const opts = { todayIso: fixture.todayIso, actor: coord };

  assert.equal(engine.compile('ma_lenh:PW-001 OR', opts).code, 'bad_operator');
  assert.equal(engine.compile('ma_lenh:PW-001 AND OR ma_lenh:PW-002', opts).code, 'bad_operator');
  assert.equal(engine.compile('ngay_nhan:@today+99999999999', opts).code, 'invalid_date');
  assert.equal(engine.compile('dien_tich:1..5', opts).ok, true);
  assert.equal(engine.compile('so_luong:2..5', opts).ok, true);
  assert.equal(engine.compile('giao_du_kien:@today..@today+7', opts).ok, true);
  assert.equal(engine.compile('ngay_nhan:>=@today-7', opts).ok, true);

  for (const q of ['ghi_chu:"in m\\u00e0u"*"\\u0111\\u1eb9p"', 'ghi_chu:"a*b"*c', 'ghi_chu:"a,b"*c', '"AND"', '"OR"']) {
    const decoded = q.replace(/\\u([0-9a-f]{4})/gi, (_, h) => String.fromCharCode(parseInt(h, 16)));
    const c1 = engine.compile(decoded, opts);
    assert.equal(c1.ok, true, 'compile failed: ' + decoded);
    const ids1 = engine.filterRows(fixture.orders, c1).map((o) => o.id);
    const rt = engine.serialize(c1.tokens);
    const c2 = engine.compile(rt, opts);
    assert.equal(c2.ok, true, 'round-trip compile failed: ' + rt);
    assert.deepEqual(engine.filterRows(fixture.orders, c2).map((o) => o.id), ids1, 'round-trip ids mismatch: ' + rt);
  }
});
