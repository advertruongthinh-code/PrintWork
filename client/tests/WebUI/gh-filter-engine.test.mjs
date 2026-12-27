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
const rows = engine.projectOrders(fixture.orders, fixture.catalogs);

function optionsFor(actorId, extra) {
  return { todayIso: fixture.todayIso, actor: actorById(actorId), labels: fixture.labels, ...extra };
}

function idsOf(query, options, source = rows) {
  const compiled = engine.compile(query, options);
  assert.equal(compiled.ok, true, query + ': ' + compiled.code + ' at ' + compiled.offset);
  return engine.filterRows(source, compiled).map((row) => row.id);
}

function actorById(id) {
  const actor = fixture.actors.find((a) => a.id === id);
  assert.ok(actor, 'missing fixture actor: ' + id);
  return actor;
}

test('each query token maps to its column, and ten columns offer a value list', () => {
  const withList = {
    trang_thai: 'status', may_in: 'printer', vat_lieu: 'material', tho_in: 'performer', phu_trach: 'assignee',
    phien_ban: 'version', gia_cong: 'finishes', tep_ds923: 'ds923', dong_bo_ds918: 'ds918', nguon: 'zone',
  };
  const typed = {
    khach_hang: 'customer', ma_lenh: 'code', dien_tich: 'area', so_luong: 'qty', kich_thuoc: 'dims',
    ngay_nhan: 'received', giao_du_kien: 'due', hoan_thanh: 'doneAt', da_xem_xuong: 'seenAt', ghi_chu: 'note',
  };
  const pairs = (list) => Object.fromEntries(
    engine.ORDER_FILTER_FIELDS.filter((f) => f.showValueList === list).map((f) => [f.token, f.colKey])
  );
  assert.deepEqual(pairs(true), withList);
  assert.deepEqual(pairs(false), typed);
  assert.equal(engine.ORDER_FILTER_FIELDS.length, 20);
});

test('projectOrders maps the API order JSON to the row the page receives', () => {
  assert.deepEqual(rows[4], {
    id: 5, revision: 2, code: 'PW-005', version: 'V1', version_sort: 1, customer: fixture.orders[4].customer_name,
    status: 'done', printer: 'Mimaki JV100', material: 'Decal trong',
    performer: fixture.actors[2].display_name, performer_username: 'an.nv',
    assignee: fixture.actors[1].display_name, assignee_username: 'ha.lt',
    area: '2.00', area_sort: 2000000, qty: 4, dims: '1000\u00d7500 mm',
    finishes: [fixture.catalogs.post_processes[fixture.orders[4].post_process_ids[0] - 1].name],
    received: '10/12/2026', received_sort: '2026-12-10', due: null, due_sort: null,
    doneAt: '15/12/2026 11:59 PM', doneAt_sort: 1797353999000, seenAt: '11/12/2026 09:00 AM', seenAt_sort: 1796954400000,
    ds923: 'cleaned_or_missing', ds918: 'cleaned_or_missing', note: null, zone: 'workshop_lan',
  });
  assert.deepEqual([rows[4], rows[13], rows[7]].map((row) => row.dims), ['1000\u00d7500 mm', '200\u00d7100 cm', '1.5\u00d71 m']);
  assert.equal(rows[0].version, null);
  assert.equal(rows[0].due, '16/12/2026 10:00 AM');

  const [sparse] = engine.projectOrders([{
    ...fixture.orders[0], printer_name: '  ', received_date: 'soon', width_mm: null, area_mm2: null, post_process_ids: [99],
  }], fixture.catalogs);
  assert.equal(sparse.printer, 'TAIMES');
  assert.equal(sparse.received_sort, null);
  assert.equal(sparse.dims, null);
  assert.equal(sparse.area, null);
  assert.deepEqual(sparse.finishes, ['#99']);
});

test('a WebOrderRow from PrintWork.Core filters without another projection', () => {
  // Values as WebOrderProjector writes them, including its "w x h unit" text and an omitted zone.
  const row = {
    id: 7, revision: 1, file_version: 2, path_source_type: 'dropzone', code: 'PW-7', version: 'V2', version_sort: 2,
    customer: 'ACME', status: 'ready', printer: 'Taimes T5', material: 'Canvas', performer: 'An', area: '2.50',
    area_sort: 2500001, due: '16/12/2026 12:00 AM', due_sort: 1797354000, seenAt: '16/12/2026 08:30 AM',
    seenAt_sort: 1797384600000, received: '16/12/2026', received_sort: '2026-12-16', doneAt: null, doneAt_sort: null,
    dims: '1000 x 500 mm', qty: 5, finishes: ['Hem', 'Eyelets'], assignee: 'Ha', ds923: 'ready', ds918: 'ready',
    note: null, performer_username: 'AN.NV', assignee_username: 'ha.lt',
  };
  const coord = optionsFor('coord-1');
  for (const q of [
    'phien_ban:v2', 'dien_tich:2.500001', 'giao_du_kien:@today', 'ngay_nhan:@today', 'so_luong:5', 'no:hoan_thanh',
    'kich_thuoc:1000x500', 'kich_thuoc:"1000 x 500"', 'gia_cong:=eyelets', 'phu_trach:@me', 'da_xem_xuong:"08:30 AM"',
    'trang_thai:"' + fixture.labels.status.ready + '"', '2.50 v2 1000x500',
  ]) {
    assert.deepEqual(idsOf(q, coord, [row]), [7], q);
  }
  assert.deepEqual(idsOf('tho_in:@me', optionsFor('op-1'), [row]), [7]);
  assert.deepEqual(idsOf('has:nguon', optionsFor('mgr-1'), [row]), []);
  assert.deepEqual(idsOf('dien_tich:2.5', coord, [row]), []);
});

test('normalization_vectors match VietnameseTextNormalizer semantics', () => {
  for (const vec of fixture.normalization_vectors) {
    assert.equal(engine.normalizeVietnamese(vec.input), vec.expected, 'input=' + JSON.stringify(vec.input));
  }
});

test('all fixture cases match expected IDs or errors with exact UTF-16 offsets', () => {
  for (const c of fixture.cases) {
    const options = optionsFor(c.actor, c.todayIso ? { todayIso: c.todayIso } : {});
    const compiled = engine.compile(c.query, options);
    if (c.expected_error) {
      assert.equal(compiled.ok, false, c.id + ': expected error ' + c.expected_error);
      assert.equal(compiled.code, c.expected_error, c.id + ': wrong error code');
      assert.equal(compiled.offset, c.offset, c.id + ': wrong error offset');
      continue;
    }
    const archive = c.archive_id && fixture.archives.find((x) => x.archive_id === c.archive_id);
    const source = archive ? engine.projectOrders(archive.orders, fixture.catalogs) : rows;
    const before = JSON.stringify(source);
    assert.deepEqual(idsOf(c.query, options, source), c.expected_ids, c.id + ': query=' + c.query);
    assert.equal(JSON.stringify(source), before, c.id + ': input mutated');

    // Serialize round-trip preserves matched IDs.
    const roundTripQuery = engine.serialize(compiled.tokens);
    assert.deepEqual(idsOf(roundTripQuery, options, source), c.expected_ids, c.id + ': round-trip mismatch for ' + roundTripQuery);

    if (c.expected_detail) {
      const detail = archive.details[String(c.expected_ids[0])];
      assert.equal(detail.order.customer_name, c.expected_detail.customer_name, c.id);
      assert.deepEqual(detail.events.map((e) => e.reason_text), c.expected_detail.event_reasons, c.id);
    }
  }
});

test('free text searches only the columns the user sees', () => {
  const zoneLabel = fixture.labels.zone.external_internet;
  const query = '"' + zoneLabel + '"';
  assert.deepEqual(idsOf(query, optionsFor('mgr-1')), [6, 11, 16]);
  assert.deepEqual(idsOf(query, optionsFor('op-1')), []);
  assert.deepEqual(idsOf(query, optionsFor('mgr-1', { visibleFields: ['code', 'customer'] })), []);
  assert.deepEqual(idsOf(query, optionsFor('mgr-1', { visibleFields: new Set(['zone']) })), [6, 11, 16]);
  // Without a label the key is the text.
  assert.deepEqual(idsOf('external_internet', optionsFor('mgr-1', { labels: undefined })), [6, 11, 16]);
});

test('a malformed column list denies every column', () => {
  for (const bad of [null, undefined, 'code', {}, { code: true }]) {
    const label = String(bad);
    const denied = engine.compile('ma_lenh:PW', optionsFor('mgr-1', { allowedFields: bad }));
    assert.equal(denied.ok, false, label);
    assert.equal(denied.code, 'unknown_field', label);
    assert.deepEqual(idsOf('PW', optionsFor('mgr-1', { allowedFields: bad })), [], label);
    assert.deepEqual(idsOf('PW', optionsFor('mgr-1', { visibleFields: bad })), [], label);
  }
  assert.deepEqual(idsOf('ma_lenh:PW-001', optionsFor('coord-1', { allowedFields: new Set(['code']) })), [1]);
});

test('replacing a cell value is seen by the next pass', () => {
  const row = { ...rows[0] };
  const compiled = engine.compile('acme', optionsFor('coord-1'));
  assert.equal(compiled.matches(row), false);
  row.customer = 'ACME';
  assert.equal(compiled.matches(row), true);
});

test('serialize keeps a quoted @me and long version numbers', () => {
  const options = optionsFor('coord-1');
  const roundTrip = (q) => engine.serialize(engine.compile(q, options).tokens);
  assert.equal(roundTrip('phu_trach:"@me"'), 'phu_trach:"@me"');
  assert.equal(roundTrip('ghi_chu:"@ME",@me2'), 'ghi_chu:"@ME",@me2');
  assert.equal(roundTrip('phu_trach:@me'), 'phu_trach:@me');
  assert.equal(roundTrip('phien_ban:v0099999999999999999999999'), 'phien_ban:=99999999999999999999999');
  assert.equal(roundTrip('phien_ban:v00'), 'phien_ban:=0');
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
  // An open end is a plain comparison; both ends open, and an open end on a date, stay errors.
  const qty = (q) => idsOf(q, opts);
  assert.deepEqual([qty('so_luong:*..2'), qty('so_luong:2..*')], [qty('so_luong:<=2'), qty('so_luong:>=2')]);
  assert.deepEqual([engine.compile('so_luong:*..*', opts).code, engine.compile('so_luong:*..x', opts).offset], ['invalid_number', 12]);
  assert.equal(engine.compile('giao_du_kien:@today..@today+7', opts).ok, true);
  assert.equal(engine.compile('ngay_nhan:>=@today-7', opts).ok, true);

  for (const q of ['ghi_chu:"in m\\u00e0u"*"\\u0111\\u1eb9p"', 'ghi_chu:"a*b"*c', 'ghi_chu:"a,b"*c', '"AND"', '"OR"']) {
    const decoded = q.replace(/\\u([0-9a-f]{4})/gi, (_, h) => String.fromCharCode(parseInt(h, 16)));
    const c1 = engine.compile(decoded, opts);
    assert.equal(c1.ok, true, 'compile failed: ' + decoded);
    const ids1 = engine.filterRows(rows, c1).map((o) => o.id);
    const rt = engine.serialize(c1.tokens);
    const c2 = engine.compile(rt, opts);
    assert.equal(c2.ok, true, 'round-trip compile failed: ' + rt);
    assert.deepEqual(engine.filterRows(rows, c2).map((o) => o.id), ids1, 'round-trip ids mismatch: ' + rt);
  }
});
