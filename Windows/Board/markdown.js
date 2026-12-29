'use strict';

// Parse only. Room data never becomes HTML or executable attributes.
// Keep the source string intact for copy, replies, search and model input.
const RoomMarkdown = (() => {
  let parser;
  const mention = /(?<![a-zA-Z0-9_.-])([@＠](?:所有智能体|所有人|全员|(?:网页)?用户(?![\p{L}\p{N}_-]|\.\w)|[a-zA-Z0-9_-]+(?:\.[a-zA-Z0-9_-]+)*))/gu;
  const tags = new Set(['p', 'strong', 'em', 's', 'blockquote', 'ul', 'ol', 'li',
    'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'table', 'thead', 'tbody', 'tr', 'th', 'td']);
  const maxFormula = 5000;

  function webLink(raw) {
    if (!/^https?:\/\//i.test(raw) || /[\u0000-\u0020\\\u007f]/.test(raw)) return null;
    try {
      const url = new URL(raw);
      if (url.username || url.password || !url.hostname) return null;
      return url.href;
    } catch { return null; }
  }

  // Math must be recognized before Markdown consumes escapes and underscores.
  // Neither code spans nor fences pass through these rules.
  function inlineMath(state, silent) {
    const start = state.pos;
    const source = state.src;
    const pair = source.slice(start, start + 2);
    const close = pair === '\\(' ? '\\)' : pair === '\\[' ? '\\]' :
      pair === '$$' ? '$$' : source[start] === '$' ? '$' : '';
    if (!close) return false;
    const body = start + close.length;
    const single = close === '$';
    if (single && (/\s/.test(source[body]) || source[start - 1] === '$')) return false;
    const limit = Math.min(state.posMax, body + maxFormula + close.length);
    for (let end = body; end + close.length <= limit; end++) {
      if (single && source[end] === '\n') return false;
      if (!source.startsWith(close, end)) {
        if (source[end] === '\\') end++;
        continue;
      }
      if (end === body || (single && (/\s/.test(source[end - 1]) || /\d/.test(source[end + 1])))) return false;
      if (!silent) {
        const token = state.push('room_math', 'math', 0);
        token.content = source.slice(body, end);
        token.markup = source.slice(start, body);
        token.meta = { display: close === '$$' || close === '\\]', raw: source.slice(start, end + close.length) };
      }
      state.pos = end + close.length;
      return true;
    }
    return false;
  }

  function blockMath(state, first, last, silent) {
    if (state.sCount[first] - state.blkIndent >= 4) return false;
    const line = i => state.src.slice(state.bMarks[i] + state.tShift[i], state.eMarks[i]).trimEnd();
    const open = line(first).slice(0, 2);
    const close = open === '$$' ? '$$' : open === '\\[' ? '\\]' : '';
    if (!close) return false;
    const parts = [];
    let length = 0;
    for (let i = first; i < last; i++) {
      if (i > first && state.sCount[i] < state.blkIndent && !state.isEmpty(i)) return false;
      const part = line(i).slice(i === first ? 2 : 0);
      length += part.length + 1;
      if (length > maxFormula) return false;
      if (!part.endsWith(close)) {
        if (part.includes(close)) return false;
        parts.push(part);
        continue;
      }
      if (part.slice(0, -2).includes(close)) return false;
      parts.push(part.slice(0, -2));
      const value = parts.join('\n');
      if (!value.trim()) return false;
      if (silent) return true;
      const token = state.push('room_math', 'math', 0);
      token.block = true;
      token.map = [first, i + 1];
      token.content = value.trim();
      token.meta = { display: true, raw: open + value + close };
      state.line = i + 1;
      return true;
    }
    return false;
  }

  function parse(source) {
    if (!parser) {
      const md = new globalThis.markdownit({ html: false, breaks: true, linkify: true, typographer: false, maxNesting: 32 });
      // A version, path or source file name should not turn into a domain.
      md.linkify.set({ fuzzyLink: false, fuzzyEmail: false });
      md.inline.ruler.before('escape', 'room_math', inlineMath);
      md.block.ruler.before('fence', 'room_math', blockMath, { alt: ['paragraph', 'blockquote', 'list'] });
      parser = md;
    }
    return parser.parse(source, {});
  }

  function formula(token, context) {
    const display = token.meta.display;
    const box = el(token.block ? 'div' : 'span', display ? 'md-equation' : 'md-math');
    try {
      if (++context.formulas > 120 || !globalThis.katex) throw new Error('math unavailable');
      // Ask KaTeX only for native MathML. No remote fonts, trusted TeX
      // commands, HTML extensions or document-wide macros.
      const host = el('span');
      globalThis.katex.render(token.content, host, {
        output: 'mathml', displayMode: display, throwOnError: true, trust: false,
        strict: 'ignore', maxSize: 16, maxExpand: 600, globalGroup: false,
      });
      const math = host.querySelector('math');
      if (!math || math.querySelector('a, img, script, style, [href], [src], annotation-xml')) throw new Error('unsupported math');
      math.setAttribute('display', display ? 'block' : 'inline');
      box.title = token.content;
      box.append(math);
    } catch {
      box.classList.add('md-math-source');
      box.textContent = token.meta.raw;
    }
    return box;
  }

  function addText(parent, text, formatMentions) {
    if (!formatMentions || (!text.includes('@') && !text.includes('＠'))) {
      parent.append(text);
      return;
    }
    for (const [i, part] of text.split(mention).entries()) {
      if (!(i % 2)) { parent.append(part); continue; }
      const label = memberLabel(/^[@＠](?:网页用户|用户|web)$/i.test(part) ? 'web' : part.slice(1));
      const tag = el('span', 'mention', '@' + label.title);
      if (mentionsUser(part, true)) tag.dataset.forUser = '1';
      tag.title = part + (label.effort ? ' · ' + label.effort : '');
      parent.append(tag);
    }
  }

  // Keep syntax work off the board thread. Work on one visible document's
  // code at a time and bound the time any individual grammar can take.
  const jobs = [];
  let worker = null, highlighting = false, disabled = false;
  function nextHighlight() {
    if (highlighting || disabled) return;
    let job;
    do { job = jobs.shift(); } while (job && !job.node.isConnected);
    if (!job) return;
    const { node, source, language } = job;
    highlighting = true;
    let timer = 0;
    const finish = stop => {
      clearTimeout(timer);
      if (stop) { worker?.terminate(); worker = null; }
      highlighting = false;
      if (disabled) jobs.length = 0;
      else queueMicrotask(nextHighlight);
    };
    try {
      worker ??= new Worker('/highlight.js');
      worker.onerror = () => { disabled = true; finish(true); };
      worker.onmessage = ({ data }) => {
        try {
          if (!node.isConnected || !Array.isArray(data) || node.textContent !== source ||
              data.map(item => item[1]).join('') !== source) return;
          const runs = document.createDocumentFragment();
          for (const [type, text] of data) {
            if (/^[\w-]{1,40}$/.test(type)) runs.append(el('span', 'syntax-' + type, text));
            else runs.append(text);
          }
          node.replaceChildren(runs);
        } finally { finish(false); }
      };
      timer = setTimeout(() => finish(true), 1500);
      worker.postMessage({ source, language });
    } catch { disabled = true; finish(true); }
  }

  function codeBlock(token) {
    const raw = token.content.replace(/\n$/, '');
    const name = token.info?.trim().split(/\s+/, 1)[0] || '';
    const language = /^[\w.+#-]{1,32}$/.test(name) ? name : '';
    const figure = el('figure', 'md-code');
    const toolbar = el('figcaption', 'md-code-tools');
    const pre = el('pre');
    pre.tabIndex = 0;
    pre.setAttribute('aria-label', (language || '文本') + '代码块');
    const code = el('code', '', raw);
    pre.append(code);
    const wrap = action('自动换行', () => {
      const on = pre.classList.toggle('md-wrapped');
      wrap.setAttribute('aria-pressed', String(on));
    }, 'md-tool');
    wrap.setAttribute('aria-pressed', 'false');
    toolbar.append(el('span', 'md-language', language || '代码'), wrap,
      action('复制代码', event => copyCode(raw, event.currentTarget), 'md-tool'));
    figure.append(toolbar, pre);
    if (!disabled && language && !/^(?:text|plaintext|txt)$/i.test(language) && raw.length && raw.length <= 24000) {
      jobs.push({ node: code, source: raw, language: language.toLowerCase() });
      queueMicrotask(nextHighlight);
    }
    return figure;
  }

  function link(raw, title) {
    const href = webLink(raw);
    if (!href) return el('span', 'md-inert-link');
    const anchor = el('a');
    anchor.href = href;
    anchor.target = '_blank';
    anchor.rel = 'noopener noreferrer nofollow';
    anchor.referrerPolicy = 'no-referrer';
    anchor.title = title ? title + '\n' + href : href;
    return anchor;
  }

  // A local path is useful even when the browser cannot navigate to it.
  // Keep it selectable as text and never hand it to the OS automatically.
  function localPath(raw) {
    if (!raw || raw.length > 2048 || /^(?:[a-z][\w+.-]{1,}:|\/\/|#)/i.test(raw)) return '';
    let path = raw;
    try { path = decodeURIComponent(raw); } catch { /* retain undecodable percent signs */ }
    if (/[\u0000-\u001f\u007f\u202a-\u202e\u2066-\u2069]/.test(path)) return '';
    return path;
  }

  function plain(tokens) {
    const parts = [];
    for (const token of tokens) {
      if (token.type === 'inline' || token.type === 'image') parts.push(plain(token.children || []) || token.content);
      else if (token.type === 'hardbreak' || token.type === 'softbreak' || token.nesting === -1 && token.block) parts.push(' ');
      else if (token.nesting === 0) parts.push(token.content);
    }
    return parts.join('');
  }

  function preview(source) {
    const short = source.slice(0, 700);
    try { return plain(parse(short)).replace(/\s+/g, ' ').trim() || short; }
    catch { return short.replace(/\s+/g, ' ').trim(); }
  }

  function markTask(li, inline) {
    const first = inline?.children?.[0];
    if (first?.type !== 'text') return;
    const match = /^\[([ xX])\](?:[ \t]+|$)/.exec(first.content);
    if (!match || !inline.content.startsWith('[')) return;
    const checked = match[1] !== ' ';
    li.classList.add('md-task');
    const check = el('span', checked ? 'md-check checked' : 'md-check', checked ? '✓' : '');
    check.setAttribute('role', 'checkbox');
    check.setAttribute('aria-label', '清单项');
    check.setAttribute('aria-checked', String(checked));
    check.setAttribute('aria-disabled', 'true');
    li.append(check);
    first.content = first.content.slice(match[0].length);
  }

  function build(parent, tokens, context) {
    const parents = [];
    let inLink = false;
    for (let i = 0; i < tokens.length; i++) {
      const token = tokens[i];
      if (token.hidden) continue;
      if (token.nesting === -1) {
        if (token.type === 'link_close') inLink = false;
        const frame = parents.pop();
        if (!frame) throw new Error('unbalanced markup');
        if (frame.path && frame.path !== parent.textContent) {
          const path = el('code', 'md-inline md-file-path', frame.path);
          path.title = '本地文件路径';
          parent.append(' ', path);
        }
        if (frame.prompt) {
          parent.append(action('复制提示', event => copyCode(frame.prompt, event.currentTarget), 'link'));
        }
        parent = frame.parent;
        continue;
      }

      if (token.nesting === 1) {
        const frame = { parent };
        let node;
        if (token.type === 'link_open') {
          const raw = token.attrGet('href') || '';
          node = link(raw, token.attrGet('title'));
          if (!node.href) frame.path = localPath(raw);
          inLink = true;
        } else {
          if (!tags.has(token.tag)) throw new Error('unrecognized markup');
          node = el(token.tag);
        }
        if (token.tag === 'ol' && token.attrGet('start') !== null)
          node.start = Number(token.attrGet('start'));
        if (token.tag === 'li' && tokens[i + 1]?.type === 'paragraph_open')
          markTask(node, tokens[i + 2]);
        if (token.tag === 'blockquote' && context.guide && !parents.length && token.map) {
          frame.prompt = context.lines.slice(...token.map).map(line => line.replace(/^ {0,3}> ?/, '')).join('\n');
        }
        if (token.tag === 'th' || token.tag === 'td') {
          if (token.tag === 'th') node.scope = 'col';
          const align = token.attrGet('style');
          if (align === 'text-align:right') node.classList.add('md-right');
          if (align === 'text-align:center') node.classList.add('md-center');
        }
        if (token.tag === 'table') {
          const scroll = el('div', 'md-table');
          scroll.tabIndex = 0;
          scroll.setAttribute('role', 'region');
          scroll.setAttribute('aria-label', '表格，可横向滚动');
          scroll.append(node);
          parent.append(scroll);
        } else parent.append(node);
        parents.push(frame);
        parent = node;
        continue;
      }

      switch (token.type) {
        case 'inline': build(parent, token.children || [], context); break;
        case 'text': case 'text_special':
          addText(parent, token.content, context.mentions && !inLink);
          break;
        case 'softbreak': case 'hardbreak': parent.append(el('br')); break;
        case 'hr': parent.append(el('hr')); break;
        case 'code_inline': parent.append(el('code', 'md-inline', token.content)); break;
        case 'fence': case 'code_block': parent.append(codeBlock(token)); break;
        case 'room_math': parent.append(formula(token, context)); break;
        case 'image': {
          // Only real room attachments use the authenticated image preview.
          // Never contact a remote host just because a message was displayed.
          const target = inLink ? el('span') : link(token.attrGet('src') || '', token.attrGet('title'));
          target.classList.add('md-image-link');
          const description = plain(token.children || []) || token.content;
          target.textContent = '图片 · ' + (description || (target.href ? '查看原图' : '原图未加载'));
          const path = !target.href && localPath(token.attrGet('src'));
          if (path && path !== description) target.append(' ', el('code', 'md-inline md-file-path', path));
          parent.append(target);
          break;
        }
        default: parent.append(token.content || '');
      }
    }
    if (parents.length) throw new Error('unbalanced markup');
  }

  function render(source, { guide = false, mentions = !guide } = {}) {
    const content = el('div', 'md-content');
    try {
      build(content, parse(source), { guide, mentions, lines: guide ? source.split(/\r?\n/) : [], formulas: 0 });
    } catch {
      // A malformed document or missing optional library cannot break polling,
      // hide the message, or make the original source unavailable.
      content.replaceChildren();
      content.classList.add('md-source');
      addText(content, source, mentions);
    }
    return content;
  }

  return Object.freeze({ render, preview });
})();
