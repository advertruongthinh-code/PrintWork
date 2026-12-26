// Pure ES2020 GitHub-style filter engine for PrintWork Client v2.
// Compatible with Chrome 109 and Node >= 20. Zero DOM dependencies.
//
// Row contract (WebOrderRow of PrintWork.Core; projectOrders() builds the same row from API orders): display text under
// each column key, with raw values in area_sort (mm2), due_sort (epoch s), doneAt_sort and seenAt_sort (epoch ms),
// received_sort (YYYY-MM-DD), version_sort and qty. status is a filter group, finishes a string array, and @me reads
// performer_username / assignee_username. Free text searches the display text. A row's normalized text is cached until
// its cell value is replaced, so assign a new finishes array instead of mutating it.

const NON_SPACING_MARK_RE = /^\p{Mn}$/u;
const DATE_ISO_RE = /^(\d{4})-(\d{2})-(\d{2})$/;
const TODAY_CONST_RE = /^@today(?:([+-])(\d+))?$/i;
const QTY_RE = /^\d+$/;
const AREA_RE = /^\d+(?:\.(\d{1,6}))?$/;
const VERSION_RE = /^v?0*(\d+)$/i;
const FIELD_NAME_RE = /^[a-z0-9_]+$/i;
const VN_OFFSET_MS = 7 * 60 * 60 * 1000;
const DAY_MS = 24 * 60 * 60 * 1000;

export const ORDER_FILTER_FIELDS = Object.freeze([
  Object.freeze({ token: 'trang_thai', colKey: 'status', valueType: 'enum', showValueList: true }),
  Object.freeze({ token: 'may_in', colKey: 'printer', valueType: 'enum', showValueList: true }),
  Object.freeze({ token: 'vat_lieu', colKey: 'material', valueType: 'enum', showValueList: true }),
  Object.freeze({ token: 'tho_in', colKey: 'performer', valueType: 'enum', showValueList: true, meRoles: Object.freeze(['operator']) }),
  Object.freeze({ token: 'phu_trach', colKey: 'assignee', valueType: 'enum', showValueList: true, meRoles: Object.freeze(['coordinator', 'manager']) }),
  Object.freeze({ token: 'khach_hang', colKey: 'customer', valueType: 'text', showValueList: false }),
  Object.freeze({ token: 'ma_lenh', colKey: 'code', valueType: 'text', showValueList: false }),
  Object.freeze({ token: 'phien_ban', colKey: 'version', valueType: 'enum', showValueList: true }),
  Object.freeze({ token: 'dien_tich', colKey: 'area', valueType: 'number', showValueList: false }),
  Object.freeze({ token: 'so_luong', colKey: 'qty', valueType: 'number', showValueList: false }),
  Object.freeze({ token: 'kich_thuoc', colKey: 'dims', valueType: 'text', showValueList: false }),
  Object.freeze({ token: 'gia_cong', colKey: 'finishes', valueType: 'enum', showValueList: true, isMultiTag: true }),
  Object.freeze({ token: 'ngay_nhan', colKey: 'received', valueType: 'date', showValueList: false }),
  Object.freeze({ token: 'giao_du_kien', colKey: 'due', valueType: 'date', showValueList: false }),
  Object.freeze({ token: 'hoan_thanh', colKey: 'doneAt', valueType: 'date', showValueList: false }),
  Object.freeze({ token: 'tep_ds923', colKey: 'ds923', valueType: 'enum', showValueList: true }),
  Object.freeze({ token: 'dong_bo_ds918', colKey: 'ds918', valueType: 'enum', showValueList: true }),
  Object.freeze({ token: 'da_xem_xuong', colKey: 'seenAt', valueType: 'text', showValueList: false }),
  Object.freeze({ token: 'ghi_chu', colKey: 'note', valueType: 'text', showValueList: false }),
  Object.freeze({ token: 'nguon', colKey: 'zone', valueType: 'enum', showValueList: true, managerOnly: true }),
]);

const FIELD_BY_TOKEN = new Map();
for (let i = 0; i < ORDER_FILTER_FIELDS.length; i++) {
  FIELD_BY_TOKEN.set(ORDER_FILTER_FIELDS[i].token, ORDER_FILTER_FIELDS[i]);
}

// Matches VietnameseTextNormalizer.cs: iterate UTF-16 code units after FormD.
export function normalizeVietnamese(input) {
  if (input === null || input === undefined || input === '') return '';
  const decomposed = String(input).normalize('NFD');
  let out = '';
  for (let i = 0; i < decomposed.length; i++) {
    const ch = decomposed[i];
    if (ch > '\u007f' && NON_SPACING_MARK_RE.test(ch)) continue;
    if (ch === '\u0111' || ch === '\u0110') {
      out += 'd';
    } else {
      out += ch.toLowerCase();
    }
  }
  return out;
}

function makeError(code, offset) {
  return { ok: false, code, offset };
}

// Fail closed: a list that is present but not an Array or Set allows nothing.
function listAllows(options, name, colKey) {
  if (!(name in options)) return true;
  const list = options[name];
  return Array.isArray(list) ? list.includes(colKey) : list instanceof Set && list.has(colKey);
}

function isFieldAllowed(field, options) {
  const role = options.actor ? options.actor.role : '';
  if (field.managerOnly && role !== 'manager') return false;
  return listAllows(options, 'allowedFields', field.colKey);
}

function isFieldVisible(field, options) {
  return isFieldAllowed(field, options) && listAllows(options, 'visibleFields', field.colKey);
}

function pad2(n) {
  return n < 10 ? '0' + String(n) : String(n);
}

function isValidTimeMs(ms) {
  return Number.isFinite(ms) && !Number.isNaN(new Date(ms).getTime());
}

function formatUtcDayMs(ms) {
  if (!isValidTimeMs(ms)) return null;
  const d = new Date(ms);
  return String(d.getUTCFullYear()) + '-' + pad2(d.getUTCMonth() + 1) + '-' + pad2(d.getUTCDate());
}

function parseIsoDayMs(iso) {
  const m = DATE_ISO_RE.exec(String(iso || ''));
  if (!m) return null;
  const y = Number(m[1]);
  const mo = Number(m[2]);
  const da = Number(m[3]);
  if (mo < 1 || mo > 12 || da < 1 || da > 31) return null;
  const ms = Date.UTC(y, mo - 1, da);
  if (formatUtcDayMs(ms) !== iso) return null;
  return ms;
}

function resolveDateExpr(raw, todayMs) {
  const s = String(raw || '').trim();
  const tm = TODAY_CONST_RE.exec(s);
  if (tm) {
    if (todayMs === null) return null;
    if (!tm[1]) {
      const iso = formatUtcDayMs(todayMs);
      return iso ? { kind: 'day', iso } : null;
    }
    const delta = Number(tm[2]);
    if (!Number.isSafeInteger(delta)) return null;
    const sign = tm[1] === '-' ? -1 : 1;
    const targetMs = todayMs + sign * delta * DAY_MS;
    const iso = formatUtcDayMs(targetMs);
    return iso ? { kind: 'day', iso } : null;
  }
  if (s.toLowerCase() === '@week') {
    if (todayMs === null) return null;
    const dow = new Date(todayMs).getUTCDay(); // 0=Sun..6=Sat
    const daysSinceMon = dow === 0 ? 6 : dow - 1;
    const monMs = todayMs - daysSinceMon * DAY_MS;
    const sunMs = monMs + 6 * DAY_MS;
    const from = formatUtcDayMs(monMs);
    const to = formatUtcDayMs(sunMs);
    return from && to ? { kind: 'range', from, to } : null;
  }
  if (parseIsoDayMs(s) !== null) {
    return { kind: 'day', iso: s };
  }
  return null;
}

function formatVnDateTime(ms) {
  const d = new Date(ms + VN_OFFSET_MS);
  const hh24 = d.getUTCHours();
  const suffix = hh24 >= 12 ? 'PM' : 'AM';
  const hh12 = hh24 % 12 === 0 ? 12 : hh24 % 12;
  return (
    pad2(d.getUTCDate()) + '/' +
    pad2(d.getUTCMonth() + 1) + '/' +
    String(d.getUTCFullYear()) + ' ' +
    pad2(hh12) + ':' +
    pad2(d.getUTCMinutes()) + ' ' +
    suffix
  );
}

function statusGroup(order) {
  if (order.status !== 'pending') return order.status;
  if (order.published_at === null) return 'draft';
  return order.nas_status.ds918 === 'ready' ? 'ready' : 'sync';
}

function textOrNull(value) {
  return value === null || value === undefined || value.trim() === '' ? null : value;
}

function formatVnDay(iso) {
  return iso.slice(8) + '/' + iso.slice(5, 7) + '/' + iso.slice(0, 4);
}

const MM_PER_UNIT = { mm: 1, cm: 10, m: 1000 };

function formatDims(order) {
  if (order.width_mm === null || order.height_mm === null) return null;
  const perUnit = MM_PER_UNIT[order.dim_unit];
  return String(order.width_mm / perUnit) + '\u00d7' + String(order.height_mm / perUnit) + ' ' + order.dim_unit;
}

// The only place that reads API field names: items of GET /api/orders plus catalogs.post_processes -> filter rows.
export function projectOrders(orders, catalogs) {
  const finishNames = new Map(catalogs.post_processes.map((p) => [p.id, p.name]));
  return orders.map((o) => {
    const draft = o.published_at === null || o.file_version < 1;
    const received = parseIsoDayMs(o.received_date) === null ? null : o.received_date;
    return {
      id: o.id,
      revision: o.revision,
      code: o.code,
      version: draft ? null : 'V' + String(o.file_version),
      version_sort: draft ? 0 : o.file_version,
      customer: textOrNull(o.customer_name),
      status: statusGroup(o),
      printer: textOrNull(o.printer_name) || textOrNull(o.printer_code),
      material: textOrNull(o.material_name),
      performer: textOrNull(o.performer_display_name) || textOrNull(o.performer_username),
      performer_username: o.performer_username,
      assignee: textOrNull(o.assignee_display_name) || textOrNull(o.assignee_username),
      assignee_username: o.assignee_username,
      area: o.area_mm2 === null ? null : (Math.round(o.area_mm2 / 10000) / 100).toFixed(2),
      area_sort: o.area_mm2,
      qty: o.quantity,
      dims: formatDims(o),
      finishes: o.post_process_ids.map((id) => finishNames.get(id) || '#' + String(id)),
      received: received === null ? null : formatVnDay(received),
      received_sort: received,
      due: o.expected_delivery_at === null ? null : formatVnDateTime(o.expected_delivery_at * 1000),
      due_sort: o.expected_delivery_at,
      doneAt: o.done_at === null ? null : formatVnDateTime(o.done_at),
      doneAt_sort: o.done_at,
      seenAt: o.seen_at === null ? null : formatVnDateTime(o.seen_at),
      seenAt_sort: o.seen_at,
      ds923: o.nas_status.ds923,
      ds918: o.nas_status.ds918,
      note: textOrNull(o.notes),
      zone: o.last_network_zone,
    };
  });
}

function vnDayOf(ms) {
  return Number.isFinite(ms) ? formatUtcDayMs(ms + VN_OFFSET_MS) : null;
}

// The value a condition compares: raw for numbers, dates and versions, display text for the rest.
function filterValue(row, colKey) {
  switch (colKey) {
    case 'version':
      return row.version_sort;
    case 'area':
      return Number.isInteger(row.area_sort) ? BigInt(row.area_sort) : null;
    case 'qty':
      return Number.isInteger(row.qty) ? BigInt(row.qty) : null;
    case 'received':
      return row.received_sort;
    case 'due':
      return Number.isFinite(row.due_sort) ? vnDayOf(row.due_sort * 1000) : null;
    case 'doneAt':
      return vnDayOf(row.doneAt_sort);
    default:
      return row[colKey];
  }
}

// Dimensions read "1000\u00d7500 mm" or "1000 x 500 mm"; people type 1000x500.
function normalizeCell(colKey, text) {
  const norm = normalizeVietnamese(text);
  return colKey === 'dims' ? norm.replace(/\s*[x\u00d7]\s*/g, 'x') : norm;
}

const CELL_CACHE = new WeakMap();

function cellsOf(row) {
  let cells = CELL_CACHE.get(row);
  if (!cells) {
    cells = {};
    CELL_CACHE.set(row, cells);
  }
  return cells;
}

function normalizedCells(row, cells, colKey) {
  const raw = row[colKey];
  let cell = cells[colKey];
  if (!cell || cell.raw !== raw) {
    const list = Array.isArray(raw) ? raw : [raw];
    cell = {
      raw,
      norms: list.filter((v) => v !== null && v !== undefined).map((v) => normalizeCell(colKey, v)),
    };
    cells[colKey] = cell;
  }
  return cell.norms;
}

// options.labels = {colKey: {key: label}} -> Map(colKey -> Map(key -> normalized label)).
function normalizeLabels(labels) {
  return new Map(Object.entries(labels || {}).map(([colKey, byKey]) => [
    colKey,
    new Map(Object.entries(byKey).map(([key, label]) => [key, normalizeVietnamese(label)])),
  ]));
}

function isEmptyValue(val) {
  if (val === null || val === undefined) return true;
  if (typeof val === 'bigint' || typeof val === 'number') return false;
  if (Array.isArray(val)) {
    for (let i = 0; i < val.length; i++) {
      if (val[i] !== null && val[i] !== undefined && String(val[i]).trim() !== '') return false;
    }
    return true;
  }
  return String(val).trim() === '';
}

function matchGlobParts(normalizedText, parts) {
  if (parts.length === 0) return true;
  let pos = 0;
  const first = parts[0];
  if (first !== '') {
    if (!normalizedText.startsWith(first)) return false;
    pos = first.length;
  }
  for (let i = 1; i < parts.length - 1; i++) {
    const seg = parts[i];
    if (seg === '') continue;
    const idx = normalizedText.indexOf(seg, pos);
    if (idx < 0) return false;
    pos = idx + seg.length;
  }
  if (parts.length > 1) {
    const last = parts[parts.length - 1];
    if (last !== '') {
      if (!normalizedText.endsWith(last)) return false;
      if (normalizedText.length - last.length < pos) return false;
    }
  }
  return true;
}

function matchTextItem(norm, item) {
  if (item.mode === 'exact') return norm === item.norm;
  if (item.mode === 'starts') return norm.startsWith(item.norm);
  if (item.mode === 'ends') return norm.endsWith(item.norm);
  if (item.mode === 'glob') return matchGlobParts(norm, item.normParts);
  return norm.indexOf(item.norm) >= 0;
}

function parseAreaMm2(str) {
  const m = AREA_RE.exec(str);
  if (!m) return null;
  const dotIdx = str.indexOf('.');
  if (dotIdx < 0) return BigInt(str) * 1000000n;
  const whole = str.slice(0, dotIdx);
  const frac = m[1].padEnd(6, '0');
  return BigInt(whole) * 1000000n + BigInt(frac);
}

function parseNumberScalar(colKey, str) {
  if (colKey === 'qty') {
    return QTY_RE.test(str) ? BigInt(str) : null;
  }
  return parseAreaMm2(str);
}

// Parse a single quoted/unquoted value segment up to whitespace or comma.
// Returns segments so caller knows whether `*` or `=` appeared outside quotes.
function readValueSegments(str, start, stopAtComma) {
  let i = start;
  const len = str.length;
  const segs = [];
  let rawStart = i;
  while (i < len) {
    const ch = str[i];
    if (/\s/.test(ch)) break;
    if (stopAtComma && ch === ',') break;
    if (ch === '"') {
      const qStart = i;
      i++;
      let text = '';
      let closed = false;
      while (i < len) {
        const qc = str[i];
        if (qc === '\\') {
          if (i + 1 >= len) return makeError('bad_escape', i);
          const next = str[i + 1];
          if (next === '"' || next === '\\') {
            text += next;
            i += 2;
            continue;
          }
          return makeError('bad_escape', i);
        }
        if (qc === '"') {
          closed = true;
          i++;
          break;
        }
        text += qc;
        i++;
      }
      if (!closed) return makeError('unclosed_quote', qStart);
      segs.push({ quoted: true, text, offset: qStart });
    } else {
      const uStart = i;
      let text = '';
      while (i < len) {
        const uc = str[i];
        if (/\s/.test(uc) || uc === '"') break;
        if (uc === '(' || uc === ')') return makeError('unquoted_paren', i);
        if (stopAtComma && uc === ',') break;
        if (uc === '\\') {
          if (i + 1 >= len) return makeError('bad_escape', i);
          const next = str[i + 1];
          if (next === '"' || next === '\\') {
            text += next;
            i += 2;
            continue;
          }
          return makeError('bad_escape', i);
        }
        text += uc;
        i++;
      }
      segs.push({ quoted: false, text, offset: uStart });
    }
  }
  return { ok: true, segs, nextIndex: i, raw: str.slice(rawStart, i) };
}

function compileTextValue(field, segs, valOffset, options) {
  let plain = '';
  let hasUnquotedStar = false;
  let hasUnquotedEqPrefix = false;
  const starPieces = [''];

  for (let s = 0; s < segs.length; s++) {
    const seg = segs[s];
    if (seg.quoted) {
      plain += seg.text;
      starPieces[starPieces.length - 1] += seg.text;
    } else {
      let t = seg.text;
      if (s === 0 && t.startsWith('=')) {
        hasUnquotedEqPrefix = true;
        t = t.slice(1);
      }
      for (let k = 0; k < t.length; k++) {
        const c = t[k];
        if (c === '*') {
          hasUnquotedStar = true;
          starPieces.push('');
        } else {
          plain += c;
          starPieces[starPieces.length - 1] += c;
        }
      }
    }
  }

  if (field.colKey === 'version') {
    if (hasUnquotedStar) return makeError('invalid_value', valOffset);
    const vm = VERSION_RE.exec(plain.trim());
    if (!vm) return makeError('invalid_value', valOffset);
    return { ok: true, item: { mode: 'exact', value: vm[1] } };
  }

  if (plain.toLowerCase() === '@me' && !hasUnquotedStar && !hasUnquotedEqPrefix && segs.every((x) => !x.quoted)) {
    const role = options && options.actor ? options.actor.role : '';
    const allowed = Array.isArray(field.meRoles) && field.meRoles.indexOf(role) >= 0;
    if (!allowed) return makeError('invalid_value', valOffset);
    const username = options && options.actor && options.actor.username ? String(options.actor.username).toLowerCase() : '';
    return { ok: true, item: { mode: 'me', value: '@me', username } };
  }

  if (hasUnquotedEqPrefix && hasUnquotedStar) {
    return makeError('invalid_value', valOffset);
  }
  if (hasUnquotedEqPrefix) {
    if (plain === '') return makeError('missing_value', valOffset);
    return { ok: true, item: { mode: 'exact', value: plain, norm: normalizeCell(field.colKey, plain) } };
  }
  if (hasUnquotedStar) {
    if (starPieces.length === 2 && starPieces[0] !== '' && starPieces[1] === '') {
      return { ok: true, item: { mode: 'starts', value: starPieces[0], norm: normalizeCell(field.colKey, starPieces[0]) } };
    }
    if (starPieces.length === 2 && starPieces[0] === '' && starPieces[1] !== '') {
      return { ok: true, item: { mode: 'ends', value: starPieces[1], norm: normalizeCell(field.colKey, starPieces[1]) } };
    }
    return {
      ok: true,
      item: {
        mode: 'glob',
        parts: starPieces.slice(),
        value: starPieces.join('*'),
        normParts: starPieces.map((p) => normalizeCell(field.colKey, p)),
      },
    };
  }
  if (plain === '') return makeError('missing_value', valOffset);
  return { ok: true, item: { mode: 'contains', value: plain, norm: normalizeCell(field.colKey, plain) } };
}

function compileNumberValue(field, raw, valOffset) {
  if (raw === '') return makeError('missing_value', valOffset);
  const rangeIdx = raw.indexOf('..');
  if (rangeIdx >= 0) {
    const leftStr = raw.slice(0, rangeIdx);
    const rightStr = raw.slice(rangeIdx + 2);
    if (leftStr === '' || rightStr === '') return makeError('invalid_range', valOffset);
    // An open end is a plain comparison; the offsets still point at the number.
    if (leftStr === '*') return compileNumberValue(field, '<=' + rightStr, valOffset + 1);
    if (rightStr === '*') return compileNumberValue(field, '>=' + leftStr, valOffset - 2);
    const left = parseNumberScalar(field.colKey, leftStr);
    if (left === null) return makeError('invalid_number', valOffset);
    const right = parseNumberScalar(field.colKey, rightStr);
    if (right === null) return makeError('invalid_number', valOffset + rangeIdx + 2);
    if (left > right) return makeError('invalid_range', valOffset);
    return { ok: true, item: { op: '..', min: left, max: right, value: raw } };
  }
  const opMatch = /^(>=|<=|>|<|=)(.*)$/.exec(raw);
  const op = opMatch ? opMatch[1] : '=';
  const numStr = opMatch ? opMatch[2] : raw;
  const numOff = opMatch ? valOffset + opMatch[1].length : valOffset;
  if (numStr === '') return makeError('missing_value', numOff);
  const val = parseNumberScalar(field.colKey, numStr);
  if (val === null) return makeError('invalid_number', numOff);
  return { ok: true, item: { op, target: val, value: numStr } };
}

function compileDateValue(raw, valOffset, todayMs) {
  if (raw === '') return makeError('missing_value', valOffset);
  const rangeIdx = raw.indexOf('..');
  if (rangeIdx >= 0) {
    const leftStr = raw.slice(0, rangeIdx);
    const rightStr = raw.slice(rangeIdx + 2);
    if (leftStr === '' || rightStr === '') return makeError('invalid_range', valOffset);
    const left = resolveDateExpr(leftStr, todayMs);
    if (!left) return makeError('invalid_date', valOffset);
    const right = resolveDateExpr(rightStr, todayMs);
    if (!right) return makeError('invalid_date', valOffset + rangeIdx + 2);
    const fromIso = left.kind === 'day' ? left.iso : left.from;
    const toIso = right.kind === 'day' ? right.iso : right.to;
    if (fromIso > toIso) return makeError('invalid_range', valOffset);
    return { ok: true, item: { op: '..', from: fromIso, to: toIso, value: raw } };
  }
  const opMatch = /^(>=|<=|>|<|=)(.*)$/.exec(raw);
  const op = opMatch ? opMatch[1] : '=';
  const dateStr = opMatch ? opMatch[2] : raw;
  const dateOff = opMatch ? valOffset + opMatch[1].length : valOffset;
  if (dateStr === '') return makeError('missing_value', dateOff);
  const resolved = resolveDateExpr(dateStr, todayMs);
  if (!resolved) return makeError('invalid_date', dateOff);
  if (resolved.kind === 'range') {
    if (op !== '=') return makeError('invalid_date', dateOff);
    return { ok: true, item: { op: '..', from: resolved.from, to: resolved.to, value: dateStr } };
  }
  return { ok: true, item: { op, target: resolved.iso, value: dateStr } };
}

function evalNumber(rowVal, item) {
  if (rowVal === null || rowVal === undefined) return false;
  if (item.op === '..') return rowVal >= item.min && rowVal <= item.max;
  if (item.op === '=') return rowVal === item.target;
  if (item.op === '<') return rowVal < item.target;
  if (item.op === '<=') return rowVal <= item.target;
  if (item.op === '>') return rowVal > item.target;
  if (item.op === '>=') return rowVal >= item.target;
  return false;
}

function evalDate(rowIso, item) {
  if (rowIso === null || rowIso === undefined) return false;
  if (item.op === '..') return rowIso >= item.from && rowIso <= item.to;
  if (item.op === '=') return rowIso === item.target;
  if (item.op === '<') return rowIso < item.target;
  if (item.op === '<=') return rowIso <= item.target;
  if (item.op === '>') return rowIso > item.target;
  if (item.op === '>=') return rowIso >= item.target;
  return false;
}

function evalFieldToken(row, token, labels) {
  const value = filterValue(row, token.colKey);
  if (token.mod === 'no') return isEmptyValue(value);
  if (token.mod === 'has') return !isEmptyValue(value);

  const matched = token.values.some((item) => {
    if (token.valueType === 'number') return evalNumber(value, item);
    if (token.valueType === 'date') return evalDate(value, item);
    if (token.colKey === 'version') return String(value) === item.value;
    if (item.mode === 'me') {
      const username = token.colKey === 'performer' ? row.performer_username : row.assignee_username;
      return Boolean(username) && username.toLowerCase() === item.username;
    }
    const byKey = labels.get(token.colKey);
    const label = byKey && byKey.get(value);
    const norms = normalizedCells(row, cellsOf(row), token.colKey);
    if (label === undefined) return norms.some((norm) => matchTextItem(norm, item));
    // The key is hidden, so only the whole key counts: "an" must not match "cancelled".
    return norms[0] === item.norm || matchTextItem(label, item);
  });

  return token.mod === 'neg' ? !matched : matched;
}

function evalPlainToken(row, token, searchableFields) {
  const cells = cellsOf(row);
  for (let i = 0; i < searchableFields.length; i++) {
    const { colKey, byKey } = searchableFields[i];
    const needle = colKey === 'dims' ? token.dimsNorm : token.norm;
    // People see the label, not its key: "an" must not find every "cancelled" row.
    const label = byKey && byKey.get(row[colKey]);
    if (label !== undefined) {
      if (label.includes(needle)) return true;
      continue;
    }
    const norms = normalizedCells(row, cells, colKey);
    for (let j = 0; j < norms.length; j++) {
      if (norms[j].includes(needle)) return true;
    }
  }
  return false;
}

function plainToken(value) {
  return { kind: 'plain', value, norm: normalizeVietnamese(value), dimsNorm: normalizeCell('dims', value) };
}

function parseTokens(query, options) {
  const str = String(query === null || query === undefined ? '' : query);
  const len = str.length;
  const todayMs = options && options.todayIso ? parseIsoDayMs(options.todayIso) : null;
  const tokens = [];
  let i = 0;

  while (i < len) {
    if (/\s/.test(str[i])) {
      i++;
      continue;
    }
    const start = i;

    if (str[i] === '"') {
      const quoted = readValueSegments(str, i, false);
      if (!quoted.ok) return quoted;
      tokens.push(plainToken(quoted.segs.map((s) => s.text).join('')));
      i = quoted.nextIndex;
      continue;
    }

    // Check for field operator syntax: (no|has):name or (-)?name:values
    const tail = str.slice(i);
    const colonIdx = tail.search(/[\s"]/);
    const headChunk = colonIdx < 0 ? tail : tail.slice(0, colonIdx);
    const firstColon = headChunk.indexOf(':');
    if (firstColon >= 0) {
      const rawPrefix = headChunk.slice(0, firstColon);
      if (rawPrefix === '') return makeError('bad_operator', start);
      const paren = rawPrefix.search(/[()]/);
      if (paren >= 0) return makeError('unquoted_paren', start + paren);
      const isNeg = rawPrefix.startsWith('-');
      const nameRaw = isNeg ? rawPrefix.slice(1) : rawPrefix;
      const nameLower = nameRaw.toLowerCase();
      const nameOffset = start + (isNeg ? 1 : 0);

      if (!isNeg && (nameLower === 'no' || nameLower === 'has')) {
        const targetStart = start + firstColon + 1;
        const targetRes = readValueSegments(str, targetStart, false);
        if (!targetRes.ok) return targetRes;
        const targetName = targetRes.segs.map((s) => s.text).join('').toLowerCase();
        if (targetName === '') return makeError('missing_value', targetStart);
        const field = FIELD_BY_TOKEN.get(targetName);
        if (!field || !isFieldAllowed(field, options)) return makeError('unknown_field', targetStart);
        tokens.push({
          kind: 'field',
          mod: nameLower,
          fieldToken: field.token,
          colKey: field.colKey,
          valueType: field.valueType,
          values: [],
        });
        i = targetRes.nextIndex;
        continue;
      }

      if (!FIELD_NAME_RE.test(nameRaw)) {
        return makeError('unknown_field', nameOffset);
      }
      const field = FIELD_BY_TOKEN.get(nameLower);
      if (!field || !isFieldAllowed(field, options)) {
        return makeError('unknown_field', nameOffset);
      }

      i = start + firstColon + 1;
      if (i >= len || /\s/.test(str[i])) {
        return makeError('missing_value', i);
      }

      const values = [];
      let expectValue = true;
      while (i < len && !/\s/.test(str[i])) {
        if (str[i] === ',') {
          if (expectValue) return makeError('missing_value', i);
          i++;
          expectValue = true;
          continue;
        }
        const valOff = i;
        const segRes = readValueSegments(str, i, true);
        if (!segRes.ok) return segRes;
        let compiledVal;
        if (field.valueType === 'number') {
          if (segRes.segs.some((s) => s.quoted)) return makeError('invalid_number', valOff);
          compiledVal = compileNumberValue(field, segRes.raw, valOff);
        } else if (field.valueType === 'date') {
          if (segRes.segs.some((s) => s.quoted)) return makeError('invalid_date', valOff);
          compiledVal = compileDateValue(segRes.raw, valOff, todayMs);
        } else {
          compiledVal = compileTextValue(field, segRes.segs, valOff, options);
        }
        if (!compiledVal.ok) return compiledVal;
        values.push(compiledVal.item);
        i = segRes.nextIndex;
        expectValue = false;
      }
      if (expectValue) return makeError('missing_value', i);

      tokens.push({
        kind: 'field',
        mod: isNeg ? 'neg' : '',
        fieldToken: field.token,
        colKey: field.colKey,
        valueType: field.valueType,
        values,
      });
      continue;
    }

    const plainRes = readValueSegments(str, i, false);
    if (!plainRes.ok) return plainRes;
    const rawWord = plainRes.segs.map((s) => s.text).join('');
    const upper = rawWord.toUpperCase();
    if (plainRes.segs.length === 1 && !plainRes.segs[0].quoted && (upper === 'AND' || upper === 'OR')) {
      if (tokens.length === 0 || tokens[tokens.length - 1].kind === 'op') return makeError('bad_operator', start);
      tokens.push({ kind: 'op', op: upper, offset: start });
    } else {
      tokens.push(plainToken(rawWord));
    }
    i = plainRes.nextIndex;
  }

  const last = tokens[tokens.length - 1];
  if (last && last.kind === 'op') return makeError('bad_operator', last.offset);

  return { ok: true, tokens };
}

function buildDisjunction(tokens) {
  const orGroups = [];
  let currentAnd = [];
  for (let i = 0; i < tokens.length; i++) {
    const tk = tokens[i];
    if (tk.kind === 'op') {
      if (tk.op === 'OR') {
        orGroups.push(currentAnd);
        currentAnd = [];
      }
      continue;
    }
    currentAnd.push(tk);
  }
  orGroups.push(currentAnd);
  return orGroups;
}

export function compile(query, options) {
  const opts = options || {};
  const raw = String(query === null || query === undefined ? '' : query);
  if (raw.trim() === '') {
    return { ok: true, tokens: [], matches: () => true };
  }
  const parsed = parseTokens(raw, opts);
  if (!parsed.ok) return parsed;

  const orGroups = buildDisjunction(parsed.tokens);
  const labels = normalizeLabels(opts.labels);
  const searchableFields = ORDER_FILTER_FIELDS
    .filter((f) => isFieldVisible(f, opts))
    .map((f) => ({ colKey: f.colKey, byKey: labels.get(f.colKey) }));

  const matches = (row) => {
    for (let g = 0; g < orGroups.length; g++) {
      const andTerms = orGroups[g];
      let groupOk = true;
      for (let t = 0; t < andTerms.length; t++) {
        const tk = andTerms[t];
        const ok = tk.kind === 'plain'
          ? evalPlainToken(row, tk, searchableFields)
          : evalFieldToken(row, tk, labels);
        if (!ok) {
          groupOk = false;
          break;
        }
      }
      if (groupOk) return true;
    }
    return false;
  };

  return { ok: true, tokens: parsed.tokens, matches };
}

export function filterRows(rows, compiled) {
  if (!Array.isArray(rows) || !compiled || !compiled.ok) return [];
  const out = [];
  for (let i = 0; i < rows.length; i++) {
    if (compiled.matches(rows[i])) out.push(rows[i]);
  }
  return out;
}

function escapeQuoted(val) {
  return '"' + String(val).replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"';
}

function needsQuotes(val) {
  return /[\s,"\\:*=()]/.test(val);
}

function serializeValueItem(item, valueType) {
  if (valueType === 'number' || valueType === 'date') {
    if (item.op === '..') return item.value;
    if (item.op && item.op !== '=') return item.op + item.value;
    return item.value;
  }
  if (item.mode === 'me') return '@me';
  if (item.mode === 'exact') {
    return '=' + (needsQuotes(item.value) ? escapeQuoted(item.value) : item.value);
  }
  if (item.mode === 'starts') {
    return (needsQuotes(item.value) ? escapeQuoted(item.value) : item.value) + '*';
  }
  if (item.mode === 'ends') {
    return '*' + (needsQuotes(item.value) ? escapeQuoted(item.value) : item.value);
  }
  if (item.mode === 'glob') {
    const segs = Array.isArray(item.parts) ? item.parts : [item.value];
    return segs.map((p) => (p === '' ? '' : (needsQuotes(p) ? escapeQuoted(p) : p))).join('*');
  }
  return needsQuotes(item.value) || /^@me$/i.test(item.value) ? escapeQuoted(item.value) : item.value;
}

export function serialize(tokens) {
  if (!Array.isArray(tokens) || tokens.length === 0) return '';
  const parts = [];
  for (let i = 0; i < tokens.length; i++) {
    const tk = tokens[i];
    if (!tk) continue;
    if (tk.kind === 'op') {
      parts.push(tk.op);
    } else if (tk.kind === 'plain') {
      const mustQuote = tk.value === '' || /^(?:AND|OR)$/i.test(tk.value) || needsQuotes(tk.value);
      parts.push(mustQuote ? escapeQuoted(tk.value) : tk.value);
    } else if (tk.mod === 'no' || tk.mod === 'has') {
      parts.push(tk.mod + ':' + tk.fieldToken);
    } else {
      const prefix = (tk.mod === 'neg' ? '-' : '') + tk.fieldToken + ':';
      const vals = (tk.values || []).map((v) => serializeValueItem(v, tk.valueType)).join(',');
      parts.push(prefix + vals);
    }
  }
  return parts.join(' ');
}
