// Pure ES2020 GitHub-style filter engine for PrintWork Client v2.
// Compatible with Chrome 109 and Node >= 20. Zero DOM dependencies.

const NON_SPACING_MARK_RE = /^\p{Mn}$/u;
const DATE_ISO_RE = /^(\d{4})-(\d{2})-(\d{2})$/;
const TODAY_CONST_RE = /^@today(?:([+-])(\d+))?$/i;
const QTY_RE = /^\d+$/;
const AREA_RE = /^\d+(?:\.(\d{1,6}))?$/;
const VERSION_RE = /^v?(\d+)$/i;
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
    if (NON_SPACING_MARK_RE.test(ch)) continue;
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

function isFieldAllowed(field, options) {
  const role = options && options.actor ? options.actor.role : '';
  if (field.managerOnly && role !== 'manager') return false;
  if (options && Array.isArray(options.allowedFields)) {
    return options.allowedFields.indexOf(field.colKey) >= 0;
  }
  if (options && options.allowedFields instanceof Set) {
    return options.allowedFields.has(field.colKey);
  }
  return true;
}

function isFieldVisible(field, options) {
  if (!isFieldAllowed(field, options)) return false;
  if (options && Array.isArray(options.visibleFields)) {
    return options.visibleFields.indexOf(field.colKey) >= 0;
  }
  if (options && options.visibleFields instanceof Set) {
    return options.visibleFields.has(field.colKey);
  }
  return true;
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

function deriveStatusGroup(row) {
  if (row.filter_status) return String(row.filter_status);
  const st = row.status;
  if (st === 'done') return 'done';
  if (st === 'cancelled') return 'cancelled';
  if (st === 'pending') {
    if (row.published_at === null || row.published_at === undefined) return 'draft';
    if (row.ds918_synced === true || row.ds918_status === 'synced') return 'ready';
    return 'sync';
  }
  return st === null || st === undefined ? '' : String(st);
}

function extractRawFieldValue(row, colKey) {
  if (!row) return null;
  switch (colKey) {
    case 'code':
      return row.order_code !== undefined ? row.order_code : (row.code !== undefined ? row.code : null);
    case 'version':
      return row.file_version !== undefined ? row.file_version : (row.version !== undefined ? row.version : null);
    case 'customer':
      return row.customer_name !== undefined ? row.customer_name : (row.customer !== undefined ? row.customer : null);
    case 'status':
      return deriveStatusGroup(row);
    case 'printer':
      return row.printer_name !== undefined ? row.printer_name : (row.printer !== undefined ? row.printer : null);
    case 'material':
      return row.material_name !== undefined ? row.material_name : (row.material !== undefined ? row.material : null);
    case 'performer':
      return row.performer_display_name !== undefined
        ? row.performer_display_name
        : (row.performer !== undefined ? row.performer : null);
    case 'assignee':
      return row.assignee_display_name !== undefined
        ? row.assignee_display_name
        : (row.assignee !== undefined ? row.assignee : null);
    case 'area':
      return toSafeBigInt(row.area_mm2);
    case 'qty':
      return row.quantity !== undefined ? toSafeBigInt(row.quantity) : toSafeBigInt(row.qty);
    case 'dims':
      if (row.dims !== undefined && row.dims !== null) return String(row.dims);
      if (row.length_mm !== undefined && row.length_mm !== null && row.width_mm !== undefined && row.width_mm !== null) {
        return String(row.length_mm) + 'x' + String(row.width_mm);
      }
      return null;
    case 'finishes':
      if (Array.isArray(row.post_process_names)) return row.post_process_names;
      if (Array.isArray(row.finishes)) return row.finishes;
      return null;
    case 'received': {
      const r = row.received_date !== undefined ? row.received_date : row.received;
      if (r === null || r === undefined || String(r).trim() === '') return null;
      return parseIsoDayMs(String(r).trim()) !== null ? String(r).trim() : null;
    }
    case 'due': {
      const sec = row.expected_delivery_at !== undefined ? row.expected_delivery_at : row.due;
      if (sec === null || sec === undefined || sec === '') return null;
      const n = Number(sec);
      if (!Number.isFinite(n)) return null;
      return formatUtcDayMs(n * 1000 + VN_OFFSET_MS);
    }
    case 'doneAt': {
      const ms = row.done_at !== undefined ? row.done_at : row.doneAt;
      if (ms === null || ms === undefined || ms === '') return null;
      const n = Number(ms);
      if (!Number.isFinite(n)) return null;
      return formatUtcDayMs(n + VN_OFFSET_MS);
    }
    case 'seenAt': {
      const seen = row.seen_at !== undefined ? row.seen_at : row.seenAt;
      if (seen === null || seen === undefined || seen === '') return null;
      if (typeof seen === 'number') return formatVnDateTime(seen);
      return String(seen);
    }
    case 'ds923':
      return row.ds923_status !== undefined ? row.ds923_status : (row.ds923 !== undefined ? row.ds923 : null);
    case 'ds918':
      return row.ds918_status !== undefined ? row.ds918_status : (row.ds918 !== undefined ? row.ds918 : null);
    case 'note':
      return row.note !== undefined ? row.note : null;
    case 'zone':
      return row.last_network_zone !== undefined ? row.last_network_zone : (row.zone !== undefined ? row.zone : null);
    default:
      return null;
  }
}

function toSafeBigInt(val) {
  if (val === null || val === undefined) return null;
  if (typeof val === 'bigint') return val;
  if (typeof val === 'number') return Number.isInteger(val) ? BigInt(val) : null;
  if (typeof val === 'string') {
    const t = val.trim();
    return /^-?\d+$/.test(t) ? BigInt(t) : null;
  }
  return null;
}

function formatBigIntAreaM2(mm2) {
  const neg = mm2 < 0n ? '-' : '';
  const abs = mm2 < 0n ? -mm2 : mm2;
  const whole = abs / 1000000n;
  const frac = (abs % 1000000n).toString().padStart(6, '0').replace(/0+$/, '');
  return frac ? neg + whole.toString() + '.' + frac : neg + whole.toString();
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

function matchTextItem(rawCandidate, item) {
  const norm = normalizeVietnamese(rawCandidate);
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
    return {
      ok: true,
      item: { mode: 'exact', value: String(Number(vm[1])), versionNum: Number(vm[1]) },
    };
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
    return { ok: true, item: { mode: 'exact', value: plain, norm: normalizeVietnamese(plain) } };
  }
  if (hasUnquotedStar) {
    if (starPieces.length === 2 && starPieces[0] !== '' && starPieces[1] === '') {
      return { ok: true, item: { mode: 'starts', value: starPieces[0], norm: normalizeVietnamese(starPieces[0]) } };
    }
    if (starPieces.length === 2 && starPieces[0] === '' && starPieces[1] !== '') {
      return { ok: true, item: { mode: 'ends', value: starPieces[1], norm: normalizeVietnamese(starPieces[1]) } };
    }
    return {
      ok: true,
      item: {
        mode: 'glob',
        parts: starPieces.slice(),
        value: starPieces.join('*'),
        normParts: starPieces.map(normalizeVietnamese),
      },
    };
  }
  if (plain === '') return makeError('missing_value', valOffset);
  return { ok: true, item: { mode: 'contains', value: plain, norm: normalizeVietnamese(plain) } };
}

function compileNumberValue(field, raw, valOffset) {
  if (raw === '') return makeError('missing_value', valOffset);
  const rangeIdx = raw.indexOf('..');
  if (rangeIdx >= 0) {
    const leftStr = raw.slice(0, rangeIdx);
    const rightStr = raw.slice(rangeIdx + 2);
    if (leftStr === '' || rightStr === '') return makeError('invalid_range', valOffset);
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

function evalFieldToken(row, token) {
  const raw = extractRawFieldValue(row, token.colKey);
  if (token.mod === 'no') return isEmptyValue(raw);
  if (token.mod === 'has') return !isEmptyValue(raw);

  const matched = token.values.some((item) => {
    if (token.valueType === 'number') return evalNumber(raw, item);
    if (token.valueType === 'date') return evalDate(raw, item);
    if (token.colKey === 'version') {
      if (raw === null || raw === undefined) return false;
      return Number(raw) === item.versionNum;
    }
    if (item.mode === 'me') {
      const userKey = token.colKey === 'performer' ? 'performer_username' : 'assignee_username';
      const u = row && row[userKey];
      if (u === null || u === undefined || u === '') return false;
      return String(u).toLowerCase() === item.username;
    }
    if (raw === null || raw === undefined) return false;
    if (Array.isArray(raw)) {
      return raw.some((el) => el !== null && el !== undefined && matchTextItem(el, item));
    }
    return matchTextItem(raw, item);
  });

  return token.mod === 'neg' ? !matched : matched;
}

function evalPlainToken(row, token, searchableFields) {
  const needle = token.norm;
  for (let i = 0; i < searchableFields.length; i++) {
    const field = searchableFields[i];
    const raw = extractRawFieldValue(row, field.colKey);
    if (raw === null || raw === undefined) continue;
    if (Array.isArray(raw)) {
      for (let j = 0; j < raw.length; j++) {
        if (raw[j] !== null && raw[j] !== undefined && normalizeVietnamese(raw[j]).indexOf(needle) >= 0) {
          return true;
        }
      }
    } else if (field.colKey === 'area') {
      const m2 = formatBigIntAreaM2(raw);
      if (m2.indexOf(needle) >= 0) return true;
    } else if (normalizeVietnamese(raw).indexOf(needle) >= 0) {
      return true;
    }
  }
  return false;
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
      const text = quoted.segs.map((s) => s.text).join('');
      tokens.push({ kind: 'plain', value: text, norm: normalizeVietnamese(text) });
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
      tokens.push({ kind: 'op', op: upper, offset: start });
    } else if (plainRes.segs.length === 1 && !plainRes.segs[0].quoted && (rawWord === '(' || rawWord === ')')) {
      return makeError('bad_operator', start);
    } else {
      tokens.push({ kind: 'plain', value: rawWord, norm: normalizeVietnamese(rawWord) });
    }
    i = plainRes.nextIndex;
  }

  // Validate operator placement and reject leading/trailing/consecutive operators.
  for (let t = 0; t < tokens.length; t++) {
    if (tokens[t].kind === 'op') {
      if (t === 0 || t === tokens.length - 1 || tokens[t - 1].kind === 'op') {
        return makeError('bad_operator', tokens[t].offset);
      }
    }
  }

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

  const searchableFields = ORDER_FILTER_FIELDS.filter((f) => isFieldVisible(f, opts));
  const orGroups = buildDisjunction(parsed.tokens);

  const matches = (row) => {
    for (let g = 0; g < orGroups.length; g++) {
      const andTerms = orGroups[g];
      let groupOk = true;
      for (let t = 0; t < andTerms.length; t++) {
        const tk = andTerms[t];
        const ok = tk.kind === 'plain'
          ? evalPlainToken(row, tk, searchableFields)
          : evalFieldToken(row, tk);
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
  return needsQuotes(item.value) ? escapeQuoted(item.value) : item.value;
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
