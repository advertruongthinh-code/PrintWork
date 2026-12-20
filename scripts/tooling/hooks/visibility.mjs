// HK3 visibility (owner 2026-12-13): the agent may change the repository's visibility only while the owner's latest message
// says "đổi repo sang public" or "đổi repo sang private" ("sang" optional, any case); a negation in front does not count.
// The permission ends with his next message. When the transcript cannot be read the block stays (pre-tool-guard.mjs decide).
export const PHRASE = /(?<!(?:đừng|không|chưa|chẳng)\s+)đổi repo (?:sang )?(?:public|private)/iu;

export const visibilityAllowed = (owner) => PHRASE.test(String(owner ?? '').normalize('NFC'));