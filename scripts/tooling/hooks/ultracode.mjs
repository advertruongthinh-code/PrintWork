// HK11 (design question 6, owner 2026-12-06): the Workflow tool (ultracode) runs only while the owner's latest message
// contains "dùng ultracode", anywhere and in any case; the word "ultracode" alone does not count. The permission ends
// with his next message. The guard blocks when it cannot decide (pre-tool-guard.mjs, MESSAGES.hk11Error).
import { hookMessage as message } from '../pre-tool-guard.mjs';

// "đừng dùng ultracode", "không dùng ultracode" say the opposite.
export const PHRASE = /(?<!(?:đừng|không|chưa|chẳng)\s+)dùng ultracode/iu;
export const MESSAGES = { missing: 'Blocked HK11 ultracode: the owner\'s latest message does not say "dùng ultracode"' };

export const ultracodeVerdict = (owner) => (PHRASE.test(String(owner ?? '').normalize('NFC')) ? null
  : message('HK11', MESSAGES.missing, 'Do the work without the Workflow tool, or ask the owner to write "dùng ultracode"'));
