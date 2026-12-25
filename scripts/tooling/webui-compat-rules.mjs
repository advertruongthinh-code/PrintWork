// Static rules for WebUI sources: Chrome 109 support, CSP and HTML sinks. Chrome versions: MDN browser-compat-data.
// shortcut: regex rules over comment-free text, not a parser; they miss names built at run time and code inside nested
// template literals. Move to a real parser once one is an approved dependency.

const call = (names) => new RegExp('\\.(?:' + names + ')\\s*(?:\\?\\.\\s*)?\\(');
const ASSIGN = '\\s*(?:\\+|\\|\\||&&|\\?\\?)?=(?!=)';
const HTML_PROPS = '(?:innerHTML|outerHTML|srcdoc)';

const JS_FORBIDDEN = [
  { re: /\bObject\.groupBy\s*\(/, reason: 'Object.groupBy needs Chrome 117' },
  { re: /\bMap\.groupBy\s*\(/, reason: 'Map.groupBy needs Chrome 117' },
  { re: /\bPromise\.withResolvers\s*\(/, reason: 'Promise.withResolvers needs Chrome 119' },
  { re: /\bPromise\.try\s*\(/, reason: 'Promise.try needs Chrome 128' },
  { re: /\bArray\.fromAsync\s*\(/, reason: 'Array.fromAsync needs Chrome 121' },
  { re: /\bURL\.canParse\s*\(/, reason: 'URL.canParse needs Chrome 120' },
  { re: /\bURL\.parse\s*\(/, reason: 'URL.parse needs Chrome 126' },
  { re: call('toSorted|toReversed|toSpliced|with'), reason: 'Array copy methods (toSorted, toReversed, toSpliced, with) need Chrome 110' },
  { re: call('findLast|findLastIndex'), reason: 'findLast is ES2023; the approved design caps the WebUI at ES2020' },
  {
    re: call('union|intersection|difference|symmetricDifference|isSubsetOf|isSupersetOf|isDisjointFrom'),
    reason: 'Set methods need Chrome 122',
  },
  { re: call('showPopover|hidePopover|togglePopover'), reason: 'the popover API needs Chrome 114' },
  {
    re: /(?:\bfrom|\bimport)\s*(['"])[^'"\n]*\1\s*(?:with|assert)\s*\{|\bimport\s*\([^)]*,\s*\{\s*(?:with|assert)\s*:/,
    reason: 'import attributes need Chrome 123',
  },
  {
    re: /\bRegExp\s*\((?:'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|`(?:\\.|[^`\\])*`|[^,'"`;])+,\s*(['"`])[dgimsuy]*v[dgimsuy]*\1/,
    reason: 'the RegExp v flag needs Chrome 112',
  },
  { re: new RegExp('\\.' + HTML_PROPS + ASSIGN), reason: 'assigning innerHTML, outerHTML or srcdoc is forbidden (use textContent/DOM APIs)' },
  {
    re: new RegExp('\\[\\s*([\'"`])' + HTML_PROPS + '\\1\\s*\\]' + ASSIGN),
    reason: 'assigning innerHTML, outerHTML or srcdoc by bracket is forbidden (use textContent/DOM APIs)',
  },
  {
    re: new RegExp('[{,]\\s*[\'"]?' + HTML_PROPS + '[\'"]?\\s*:|\\bObject\\.assign\\s*\\([^;]*[{,]\\s*' + HTML_PROPS + '\\s*[,}]'),
    reason: 'an innerHTML, outerHTML or srcdoc property in an object literal is forbidden (use textContent/DOM APIs)',
  },
  { re: /\.setAttribute\s*\(\s*(['"`])(?:srcdoc|style|on[a-z]+)\1/i, reason: 'setting srcdoc, style or an event handler by attribute is forbidden' },
  { re: call('insertAdjacentHTML'), reason: 'insertAdjacentHTML is forbidden' },
  { re: call('setHTMLUnsafe|parseHTMLUnsafe|setHTML|createContextualFragment'), reason: 'parsing HTML from a string is forbidden (use DOM APIs)' },
  { re: /\bdocument\.write(?:ln)?\s*\(/, reason: 'document.write is forbidden' },
  { re: /\beval\s*\(/, reason: 'eval is forbidden under CSP' },
  { re: /\bnew\s+Function\s*\(/, reason: 'Function constructor is forbidden under CSP' },
];

const CSS_FORBIDDEN = [
  { re: /:has\s*\(/i, reason: ':has() is excluded by the approved design' },
  { re: /:popover-open\b/i, reason: ':popover-open needs Chrome 114' },
  { re: /(?<![-\w])color-mix\s*\(/i, reason: 'color-mix() needs Chrome 111' },
  { re: /(?<![-\w])(?:lab|lch|oklab|oklch|color)\s*\(/i, reason: 'lab(), lch(), oklab(), oklch() and color() need Chrome 111' },
  { re: /(?<![-\w])light-dark\s*\(/i, reason: 'light-dark() needs Chrome 123' },
  { re: /(?<![-\w])(?:rgb|hsl|hwb)a?\(\s*from\s/i, reason: 'relative color syntax needs Chrome 119' },
  { re: /(?<![-\w])subgrid(?![-\w])/i, reason: 'subgrid needs Chrome 117' },
  { re: /@starting-style\b/i, reason: '@starting-style needs Chrome 117' },
  { re: /(?<![-\w])text-wrap(?:-mode|-style)?\s*:/i, reason: 'text-wrap needs Chrome 114' },
  { re: /@scope\b/i, reason: '@scope needs Chrome 118' },
  { re: /(?<![-\w])scrollbar-gutter\s*:\s*stable\b/i, reason: 'scrollbar-gutter: stable is excluded by the approved design' },
];

// Matched after attribute values are blanked, so class="popover" is not the popover attribute.
const HTML_FORBIDDEN = [
  { re: /<script(?![^>]*\s+src\s*=)[^>]*>/i, reason: 'inline <script> is forbidden under CSP' },
  { re: /<style\b/i, reason: 'inline <style> is blocked by CSP style-src self' },
  { re: /<[a-z][^>]*\sstyle\s*=/i, reason: 'a style attribute is blocked by CSP style-src self' },
  { re: /<[a-z][^>]*\ssrcdoc\s*=/i, reason: 'srcdoc is forbidden' },
  { re: /<[a-z][^>]*\spopover(?:target(?:action)?)?(?=[\s=>/])/i, reason: 'the popover attribute needs Chrome 114' },
  { re: /(?<![-\w])on[a-z]+\s*=/i, reason: 'inline event handler attribute is forbidden under CSP' },
];

const JS_TOKEN = /\/\/[^\n]*|\/\*[\s\S]*?\*\/|'(?:\\[\s\S]|[^'\\\n])*'|"(?:\\[\s\S]|[^"\\\n])*"|`(?:\\[\s\S]|[^`\\])*`|\/(?:\\.|\[(?:\\.|[^\]\\\n])*\]|[^/\\\n[])+\/([a-z]*)/g;
const VALUE_BEFORE = /[\w$)\]]\s*$/;
const KEYWORD_BEFORE = /(?:^|[^\w$.])(?:return|typeof|case|in|of|delete|void|throw|new|else|do|await|yield)\s*$/;

// Blanks comments, leaves strings and regex literals alone, and reports whether a regex literal has the v flag.
function readJs(source) {
  let code = '';
  let vFlag = false;
  let from = 0;
  let match;
  JS_TOKEN.lastIndex = 0;
  while ((match = JS_TOKEN.exec(source)) !== null) {
    const token = match[0];
    const isComment = token.startsWith('//') || token.startsWith('/*');
    if (!isComment && token[0] === '/') {
      const before = code.slice(-24) + source.slice(from, match.index).slice(-24);
      if (VALUE_BEFORE.test(before) && !KEYWORD_BEFORE.test(before)) {
        JS_TOKEN.lastIndex = match.index + 1; // a division sign, not a regex literal
        continue;
      }
      if (match[1].includes('v')) vFlag = true;
    }
    code += source.slice(from, match.index) + (isComment ? ' ' : token);
    from = JS_TOKEN.lastIndex;
  }
  return { code: code + source.slice(from), vFlag };
}

// Drops comments, string contents and url() contents.
function readCss(source) {
  return source.replace(/\/\*[\s\S]*?\*\/|"(?:\\[\s\S]|[^"\\])*"|'(?:\\[\s\S]|[^'\\])*'|url\(\s*[^'")\s][^)]*\)/gi, (token) =>
    (token.startsWith('/*') ? ' ' : '""'));
}

// Nesting (Chrome 112): a rule or a conditional at-rule inside a style rule, with or without &.
function hasCssNesting(css) {
  if (css.includes('&')) return true;
  const styleRule = []; // one entry per open block: is it a style rule?
  for (const [, prelude, brace] of css.matchAll(/([^{};]*)([{};])/g)) {
    if (brace === '}') styleRule.pop();
    if (brace !== '{') continue;
    if (styleRule[styleRule.length - 1]) return true;
    styleRule.push(!prelude.trim().startsWith('@'));
  }
  return false;
}

const reasonsOf = (rules, text) => rules.filter((rule) => rule.re.test(text)).map((rule) => rule.reason);

// Returns {code, reasons}: the source without comments, and why it may not ship.
export function checkSource(ext, source) {
  if (ext === '.css') {
    const code = readCss(source);
    const reasons = reasonsOf(CSS_FORBIDDEN, code);
    if (hasCssNesting(code)) reasons.push('CSS nesting needs Chrome 112');
    return { code, reasons };
  }
  if (ext === '.html') {
    const code = source.replace(/<!--[\s\S]*?-->/g, ' ');
    const reasons = reasonsOf(HTML_FORBIDDEN, code.replace(/=\s*(?:"[^"]*"|'[^']*')/g, '=""'));
    if (/javascript\s*:/i.test(code)) reasons.push('javascript: URL is forbidden under CSP');
    return { code, reasons };
  }
  const { code, vFlag } = readJs(source);
  const reasons = reasonsOf(JS_FORBIDDEN, code);
  if (vFlag) reasons.push('the RegExp v flag needs Chrome 112');
  return { code, reasons };
}
