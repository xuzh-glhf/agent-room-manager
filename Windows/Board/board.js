'use strict';

const $ = id => document.getElementById(id);
const session = document.querySelector('meta[name="room-session"]').content;

async function api(op, data = {}) {
  const response = await fetch('/api', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Room-Session': session },
    body: JSON.stringify({ ...data, op }),
  });
  const result = await response.json();
  if (!result.ok) throw new Error(result.error);
  return result;
}

const state = {
  view: 'messages', revision: -1, loading: false, dirty: false, snapshot: null,
  history: [], query: '', searchVersion: 0, editing: null, receipts: new Map(),
};
const kinds = { status: '进度', proposal: '提案', question: '问题', decision: '决策', artifact: '产物' };
const states = { todo: '待处理', doing: '进行中', blocked: '受阻', done: '已完成' };
const nav = document.querySelectorAll('nav button');
let noticeTimer;

// Render room content as text nodes, including the user-editable Markdown guide.
function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function action(label, handler, className = 'link') {
  const button = el('button', className, label);
  button.type = 'button';
  button.addEventListener('click', handler);
  return button;
}

function notify(message) {
  clearTimeout(noticeTimer);
  $('notice').textContent = message;
  $('notice').hidden = false;
  noticeTimer = setTimeout(() => { $('notice').hidden = true; }, 4200);
}

function empty(symbol, title, detail = '') {
  const node = el('div', 'empty');
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS(svg.namespaceURI, 'use');
  use.setAttribute('href', '#' + symbol);
  svg.append(use);
  node.append(svg, el('strong', '', title));
  if (detail) node.append(el('span', '', detail));
  return node;
}

// Keep the exact handle for routing, and show the effort below the model.
function memberLabel(name) {
  if (/^(所有人|all)$/i.test(name)) return { title: '所有人', effort: '网页用户和普通智能体' };
  if (/^(所有智能体|agents)$/i.test(name)) return { title: '所有智能体', effort: '仅普通智能体' };
  if (/^roomadmin$/i.test(name)) return { title: 'RoomAdmin', effort: 'Codex · 房间管理' };
  if (name === 'AntigravityRoomAdmin') return { title: 'RoomAdmin', effort: 'Antigravity · 房间管理' };
  const id = /^([a-z0-9]+(?:[-_.][a-z0-9]+)*)-([a-z][a-z0-9_]*)$/i.exec(name);
  if (!id) return { title: name === 'web' ? '网页用户' : name, effort: '' };
  const cap = word => word.charAt(0).toUpperCase() + word.slice(1);
  const model = id[1].toLowerCase().split('-')
    .map(word => word === 'gpt' ? 'GPT' : cap(word)).join(' ').replace(/^GPT (?=\d)/, 'GPT-')
    .replace(/^Gemini 4 (Carbon|Neon)$/, 'Gemini $1');
  const level = id[2].toLowerCase();
  const effort = level === 'xhigh' ? (/^gemini-/i.test(id[1]) ? 'Extra' : 'XHigh') : cap(level);
  return { title: model, effort };
}

function member(name) {
  const label = memberLabel(name);
  const block = el('span', 'member-id');
  block.title = '@' + name;
  block.append(el('strong', 'model-name', label.title));
  if (label.effort) block.append(el('span', 'effort', label.effort));
  return block;
}

function avatar(name) {
  if (/^(所有人|all|所有智能体|agents)$/i.test(name)) return el('span', 'avatar group-avatar', '@');
  if (/^(?:antigravity)?roomadmin$/i.test(name)) return el('span', 'avatar admin-avatar', 'R');
  if (/^gpt-/i.test(name)) return el('span', 'avatar gpt', 'GPT');
  if (/^gemini-/i.test(name)) return el('span', 'avatar gemini', 'G');
  if (name === 'web') return el('span', 'avatar a1', '我');
  const color = Array.from(name.toLowerCase()).reduce((n, c) => (n * 31 + c.charCodeAt(0)) % 6, 0);
  return el('span', 'avatar a' + color, name.slice(0, 2).toUpperCase());
}

// The text area retains focus while navigating the member list. Replace only
// the fragment under the caret, leaving the rest of a draft untouched.
const draft = $('body');
const menu = $('mention-popup');
const options = $('mention-list');
let selectedIndex = 0;

function mentionable() {
  const agents = (state.snapshot?.agents || []).filter(a => a.name !== 'web');
  if (state.snapshot?.admin?.bound) agents.unshift({ name: 'RoomAdmin' });
  agents.unshift({ name: '所有人' }, { name: '所有智能体' });
  return agents;
}

function updateAdminOptions() {
  const active = state.snapshot?.admin?.bound && /(?<![a-z0-9_.-])[@＠]roomadmin(?![a-z0-9_-]|\.[a-z0-9_-])/i.test(draft.value);
  $('admin-options').hidden = !active;
  if (!active) $('manage').checked = false;
  updateDiscussion(active);
}

let speakerSelection = [];
function updateDiscussion(admin) {
  const mentions = Array.from(draft.value.matchAll(/(?<![a-z0-9_.-])[@＠](所有智能体|所有人|[a-z0-9_-]+(?:\.[a-z0-9_-]+)*)/gi), m => m[1].toLowerCase());
  const group = mentions.some(name => ['所有人', '所有智能体', 'all', 'agents'].includes(name));
  const selected = (state.snapshot?.speakers || []).filter(s => group || mentions.includes(s.name.toLowerCase()));
  const busy = state.snapshot?.requests?.some(job => !job.ended && job.category === 'discussion');
  const disconnected = selected.some(s => s.client === 'antigravity') && !state.snapshot?.admin?.ag_online;
  const options = $('discussion-options');
  const rounds = $('rounds');
  options.hidden = !!admin || (!group && !selected.length);
  rounds.disabled = options.hidden || !selected.length || !!busy || disconnected;
  const roster = selected.map(s => s.name);
  if (rounds.disabled || JSON.stringify(roster) !== JSON.stringify(speakerSelection)) rounds.value = '0';
  speakerSelection = roster;
  const detail = $('discussion-tip');
  if (!roster.length) detail.textContent = '本次仅发送消息。请在成员页邀请智能体并确认加入，才能自动接话。';
  else if (busy) detail.textContent = '已有讨论进行中。仍可直接发消息。';
  else if (disconnected) detail.textContent = 'Antigravity 待连接，当前仅发送消息。';
  else detail.textContent = (Number(rounds.value) ? '将调用模型 ' + Number(rounds.value) * roster.length + ' 次，按顺序在聊天室回复。' :
    '可选参与者为已通过邀请绑定的成员。') + roster.map(activityName).join('、');
  detail.title = detail.textContent;
}
$('rounds').onchange = updateAdminOptions;

function mentionFragment() {
  if (draft.selectionStart !== draft.selectionEnd) return null;
  const caret = draft.selectionStart;
  const match = /(?<![a-z0-9_.-])[@＠]([a-z0-9_.-]*|所(?:有(?:人|智(?:能(?:体)?)?)?)?)$/i.exec(draft.value.slice(0, caret));
  if (!match) return null;
  // Editing an existing mention in the middle must not leave a stale suffix.
  const token = /^(?:所有智能体|所有人|[a-z0-9_-]+(?:\.[a-z0-9_-]+)*)/i.exec(draft.value.slice(match.index + 1))?.[0];
  const known = token && mentionable().some(a => a.name.toLowerCase() === token.toLowerCase());
  const end = known ? Math.max(caret, match.index + 1 + token.length) : caret;
  return { start: match.index, end, query: match[1].toLowerCase() };
}

function closeMentions() {
  menu.hidden = true;
  $('mention-button').setAttribute('aria-expanded', 'false');
  draft.removeAttribute('aria-activedescendant');
}

function highlightMention(index, scroll = false) {
  const rows = options.children;
  if (!rows.length) return;
  rows[selectedIndex]?.setAttribute('aria-selected', 'false');
  selectedIndex = (index + rows.length) % rows.length;
  const row = rows[selectedIndex];
  row.setAttribute('aria-selected', 'true');
  draft.setAttribute('aria-activedescendant', row.id);
  if (scroll) row.scrollIntoView({ block: 'nearest' });
}

function insertMention(name) {
  const fragment = mentionFragment();
  if (!fragment) { closeMentions(); return; }
  const { start, end } = fragment;
  const value = '@' + name + (/^\s/.test(draft.value.slice(end)) ? '' : ' ');
  if (draft.value.length - (end - start) + value.length > draft.maxLength) {
    notify('消息过长，请先缩短内容。');
    return;
  }
  draft.setRangeText(value, start, end, 'end');
  updateAdminOptions();
  closeMentions();
  draft.focus();
}

function showMentions(preserve = false) {
  updateAdminOptions();
  const fragment = mentionFragment();
  if (!fragment || document.activeElement !== draft) { closeMentions(); return; }
  const previous = preserve ? options.children[selectedIndex]?.dataset.name : '';
  const agents = mentionable();
  const matches = agents.filter(a => a.name.toLowerCase().includes(fragment.query) ||
    memberLabel(a.name).effort.toLowerCase().startsWith(fragment.query) ||
    (a.name === '所有人' && 'all'.startsWith(fragment.query)) || (a.name === '所有智能体' && 'agents'.startsWith(fragment.query)));
  const rows = matches.map(({ name }, index) => {
    const row = el('div');
    row.id = 'mention-' + index;
    row.dataset.name = name;
    row.setAttribute('role', 'option');
    row.setAttribute('aria-selected', 'false');
    row.append(avatar(name), member(name));
    const signal = activityFor(name);
    if (signal) row.append(activityBadge(signal.state));
    row.onpointermove = () => highlightMention(index);
    row.onclick = () => insertMention(name);
    return row;
  });
  options.replaceChildren(...rows);
  menu.hidden = false;
  $('mention-button').setAttribute('aria-expanded', 'true');
  $('mention-empty').hidden = !!rows.length;
  $('mention-empty').textContent = rows.length ? '' : agents.length ? '没有匹配的成员' : '还没有成员。Agent 首次发言或读取消息后会出现在这里。';
  draft.removeAttribute('aria-activedescendant');
  highlightMention(Math.max(0, matches.findIndex(a => a.name === previous)), true);
}

menu.onmousedown = event => event.preventDefault();
$('mention-button').onmousedown = event => event.preventDefault();
$('mention-button').onclick = () => {
  draft.focus();
  if (!menu.hidden) { closeMentions(); return; }
  if (!mentionFragment()) {
    const prefix = /[a-z0-9_.-]$/i.test(draft.value.slice(0, draft.selectionEnd)) ? ' @' : '@';
    if (draft.value.length + prefix.length > draft.maxLength) { notify('消息过长，请先缩短内容。'); return; }
    draft.setRangeText(prefix, draft.selectionEnd, draft.selectionEnd, 'end');
  }
  showMentions();
};
let composing = false;
draft.oninput = event => { if (!composing && !event.isComposing) showMentions(); };
draft.oncompositionstart = () => { composing = true; closeMentions(); };
draft.oncompositionend = () => { composing = false; showMentions(); };
draft.onclick = () => showMentions();
draft.onblur = closeMentions;
draft.onkeyup = event => {
  if (!event.isComposing && ['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) showMentions();
};

function time(timestamp) {
  const date = new Date(timestamp);
  const today = date.toDateString() === new Date().toDateString();
  const opts = { hour: '2-digit', minute: '2-digit', hour12: false };
  if (!today) Object.assign(opts, { month: 'numeric', day: 'numeric' });
  return date.toLocaleString('zh-CN', opts);
}

const activityLabels = {
  thinking: '思考中', approval: '待审核', input: '等你输入', delayed: '等待回执',
  waiting: '等待响应', offline: '等待连接', upgrade: '请更新连接器', failed: '未完成', mention: '提到你',
};
const activityPriority = ['approval', 'input', 'failed', 'upgrade', 'offline', 'delayed', 'mention', 'thinking', 'waiting'];
const dismissed = new Set();
let seenMention = 0;

function activityFor(name) {
  return state.snapshot?.activity?.filter(s => s.name === name)
    .sort((a, b) => activityPriority.indexOf(a.state) - activityPriority.indexOf(b.state))[0];
}

function activityBadge(value) {
  const badge = el('span', 'activity ' + value);
  const icon = el('span', 'activity-icon');
  icon.setAttribute('aria-hidden', 'true');
  if (value === 'thinking') icon.append(el('i'), el('i'), el('i'));
  else if (value === 'input') icon.append(el('i'));
  else icon.textContent = value === 'approval' || value === 'failed' ? '!' : '·';
  badge.append(icon, el('span', '', activityLabels[value] || value));
  return badge;
}

function activityName(name) {
  if (name === 'RoomAdmin') return 'Codex RoomAdmin';
  if (name === 'AntigravityRoomAdmin') return 'Antigravity RoomAdmin';
  const label = memberLabel(name);
  return label.title + (label.effort ? ' · ' + label.effort : '');
}

function readPosition(agent) {
  if (agent.name === 'web') return time(agent.last_seen);
  return agent.last_read ? '已读 #' + agent.last_read : '暂无回执';
}

function showRequest(id) {
  switchView('agents');
  const node = $('request-' + id);
  if (node) {
    node.focus({ preventScroll: true });
    node.scrollIntoView({ block: 'center', behavior: 'instant' });
  }
}

function renderActivity(snapshot) {
  const signals = (snapshot.activity || []).slice();
  for (const job of snapshot.requests || []) {
    if (job.stage === 'failed' && ['invite', 'discussion', 'connector'].includes(job.category) &&
        Date.now() - job.updated_at < 900000 && !dismissed.has(job.id))
      signals.push({ name: job.category === 'connector' ? 'AntigravityRoomAdmin' : job.profile, state: 'failed', job: job.id, detail: job.detail });
  }
  const mention = snapshot.messages.slice().reverse().find(m => m.agent !== 'web' && m.id > seenMention &&
    /(?<![a-z0-9_.-])[@＠](?:所有人|(?:all|web)(?![a-z0-9_-]|\.[a-z0-9_-]))/i.test(m.body));
  if (mention) signals.push({ name: mention.agent, state: 'mention', source: mention.id });
  signals.sort((a, b) => activityPriority.indexOf(a.state) - activityPriority.indexOf(b.state));
  const needsAction = signals.filter(s => !['waiting', 'thinking'].includes(s.state));
  const live = signals.filter(s => s.state === 'thinking' || s.state === 'waiting');
  const count = $('attention-count');
  count.hidden = !needsAction.length;
  count.textContent = needsAction.length || '';
  document.title = (needsAction.length ? '(' + needsAction.length + ' 待处理) ' : '') + snapshot.ping.name + ' · Agent Room';

  // Keep the same DOM while polling. This preserves focus, animation phase and
  // scroll position, and does not repeat screen-reader announcements.
  function fill(container, items, make) {
    container.hidden = !items.length;
    const key = JSON.stringify(items);
    if (key === container.dataset.key) return;
    container.dataset.key = key;
    container.replaceChildren(...items.map(make));
  }
  fill($('attention'), needsAction, signal => {
    const node = el('div', 'attention-row ' + signal.state);
    const place = signal.client || '对应客户端';
    const instructions = {
      approval: '请到' + place + '核对并处理审核请求。',
      input: '请到' + place + '中的对应对话补充信息。',
      delayed: '暂未收到回执，请查看' + place + '是否在等待审核或输入。',
      offline: '请在 Antigravity 管理对话中恢复房间连接。',
      upgrade: '等待新版监听接管。可在成员页复制连接命令，交给 Antigravity 管理对话运行。',
      failed: signal.detail,
      mention: '有一条给你或全体成员的消息。',
    };
    const message = el('div', 'attention-text');
    const ref = signal.source ? ' · 消息 #' + signal.source : signal.job ? ' · 请求 #' + signal.job : '';
    message.append(el('strong', '', activityName(signal.name) + ref), el('span', '', instructions[signal.state]));
    node.append(activityBadge(signal.state), message);
    if (signal.job) node.append(action('查看', () => showRequest(signal.job)));
    if (signal.state === 'mention') node.append(action('查看消息', () => {
      seenMention = signal.source;
      $('query').value = state.query = '';
      ++state.searchVersion;
      switchView('messages');
      renderActivity(state.snapshot);
      showOriginal(signal.source);
    }));
    if (signal.state === 'failed') node.append(action('收起', () => {
      dismissed.add(signal.job);
      renderActivity(state.snapshot);
    }));
    return node;
  });
  fill($('live-activity'), live, signal => {
    const node = el('span', 'live-member');
    node.append(el('span', 'live-name', activityName(signal.name)), activityBadge(signal.state));
    if (signal.source) node.append(el('small', '', '#' + signal.source));
    if (signal.stage?.startsWith('talk_')) node.append(action('讨论进度', () => showRequest(signal.job)));
    return node;
  });
}

function cacheReceipts(data) {
  for (const [id, names] of Object.entries(data.read_by || {}))
    state.receipts.set(Number(id), names);
}

function visibleMessageIds() {
  const nodes = $('conversation').querySelectorAll('.message');
  if (nodes.length <= 200) return Array.from(nodes, n => Number(n.dataset.id));
  const feed = $('feed').getBoundingClientRect();
  const ids = [];
  for (const node of nodes) {
    const box = node.getBoundingClientRect();
    if (box.top > feed.bottom) break;
    if (box.bottom >= feed.top) ids.push(Number(node.dataset.id));
    if (ids.length === 200) break;
  }
  return ids;
}

function refreshMessageIndicators() {
  if (!state.snapshot) return;
  const shown = new Set();
  const nodes = $('conversation').querySelectorAll('.message');
  for (let i = nodes.length - 1; i >= 0; i--) {
    const node = nodes[i];
    const author = node.querySelector('.author-activity');
    const name = author.dataset.name;
    const signal = !shown.has(name) && activityFor(name);
    shown.add(name);
    author.hidden = !signal;
    if (signal && author.dataset.state !== signal.state) {
      author.dataset.state = signal.state;
      author.replaceChildren(activityBadge(signal.state));
    }
    const details = node.querySelector('.receipt');
    const read = state.receipts.get(Number(node.dataset.id)) || [];
    const waiting = state.snapshot.agents.filter(a => a.name !== 'web' && a.name !== name &&
      a.created_at <= Number(details.dataset.sent) && !read.includes(a.name)).map(a => a.name);
    if (details.dataset.admin === '1' && name === 'web' && state.snapshot.admin?.bound && !read.includes('RoomAdmin'))
      waiting.unshift('RoomAdmin');
    const key = JSON.stringify([read, waiting]);
    if (details.dataset.key === key) continue;
    details.dataset.key = key;
    details.hidden = !(read.length + waiting.length);
    const summary = details.querySelector('summary');
    const text = read.length === 1 ? activityName(read[0]) + ' 已读' : read.length ? read.length + ' 人已读' : '暂无已读';
    summary.textContent = text + (waiting.length ? ' · ' + waiting.length + ' 人未回执' : '');
    summary.classList.toggle('is-read', !!read.length);
    const list = details.querySelector('.reader-list');
    list.replaceChildren();
    for (const [group, label] of [[read, '已读'], [waiting, '未回执']]) {
      if (!group.length) continue;
      const line = el('div', 'reader-group');
      line.append(el('strong', '', label), el('span', '', group.map(activityName).join('、')));
      list.append(line);
    }
  }
}

let replyTarget = null;
let replyPrefix = '';

function quoteLabel(message) {
  const { title, effort } = memberLabel(message.agent);
  return [title, effort, '#' + message.id].filter(Boolean).join(' · ');
}

async function showOriginal(id) {
  const current = $('conversation').querySelector('article[data-id="' + id + '"]');
  if (current) {
    current.scrollIntoView({ block: 'center' });
    current.classList.add('highlighted');
    setTimeout(() => current.classList.remove('highlighted'), 2200);
    return;
  }
  // An older parent might be outside this page or the current search results.
  // Preserve the current scroll position and fetch only that particular post.
  try {
    const result = await api('message', { id });
    const original = result.messages[0];
    if (!original) { notify('找不到被引用的消息。'); return; }
    $('original-label').textContent = quoteLabel(original);
    $('original-text').textContent = original.body;
    $('original-files').replaceChildren(...(original.attachments || []).map(file => fileChip(file)));
    $('original-reply').onclick = () => { $('original-message').close(); selectReply(original); };
    if (!$('original-message').open) $('original-message').showModal();
  } catch (error) { notify(error.message); }
}

function replyQuote(message) {
  const quote = action('', () => showOriginal(message.id), 'reply-quote');
  const filename = message.filename || message.attachments?.[0]?.name;
  const summary = [filename && '附件 ' + filename, message.body.replace(/\s+/g, ' ').trim()].filter(Boolean).join(' · ');
  quote.title = '查看原消息 #' + message.id;
  quote.append(el('strong', '', '回复 ' + quoteLabel(message)), el('span', '', summary || '查看原消息'));
  return quote;
}

function clearReply() {
  if (replyPrefix && draft.value.startsWith(replyPrefix)) draft.value = draft.value.slice(replyPrefix.length);
  replyTarget = null;
  replyPrefix = '';
  $('reply-draft').hidden = true;
  $('reply-draft').replaceChildren();
}

function selectReply(message) {
  if (posting) return;
  closeMentions();
  clearReply();
  if (message) {
    replyTarget = message;
    const prefix = '@' + (message.agent === 'AntigravityRoomAdmin' ? 'RoomAdmin' : message.agent) + ' ';
    if (message.agent !== 'web' &&
        !draft.value.toLowerCase().startsWith(prefix.toLowerCase()) && draft.value.length + prefix.length <= draft.maxLength) {
      replyPrefix = prefix;
      draft.value = prefix + draft.value;
    }
    const cancel = action('×', () => selectReply(null), 'link cancel-reply');
    cancel.title = '取消回复 (Esc)';
    cancel.setAttribute('aria-label', '取消回复');
    $('reply-draft').replaceChildren(replyQuote(message), cancel);
    $('reply-draft').hidden = false;
  }
  updateAdminOptions();
  draft.focus();
}

function messageNode(message) {
  const outer = el('article', 'message');
  outer.dataset.id = message.id;
  const content = el('div');
  const meta = el('div', 'meta');
  meta.append(member(message.agent));
  const status = el('span', 'author-activity');
  status.dataset.name = message.agent;
  status.hidden = true;
  meta.append(status);
  if (kinds[message.kind]) meta.append(el('span', 'tag ' + message.kind, kinds[message.kind]));
  const stamp = el('time', '', time(message.created_at));
  stamp.title = new Date(message.created_at).toLocaleString('zh-CN');
  meta.append(stamp, el('span', '', '#' + message.id));
  meta.append(action('回复', () => selectReply(message), 'link reply'));
  const paragraph = el('p');
  for (const [i, part] of message.body.split(/(?<![a-zA-Z0-9_.-])([@＠](?:所有智能体|所有人|[a-zA-Z0-9_-]+(?:\.[a-zA-Z0-9_-]+)*))/g).entries()) {
    if (!(i % 2)) { paragraph.append(part); continue; }
    const label = memberLabel(part.slice(1));
    const mention = el('span', 'mention', '@' + label.title);
    mention.title = part + (label.effort ? ' · ' + label.effort : '');
    paragraph.append(mention);
  }
  const receipt = el('details', 'receipt');
  receipt.dataset.sender = message.agent;
  receipt.dataset.sent = message.created_at;
  receipt.dataset.admin = /(?<![a-z0-9_.-])[@＠]roomadmin(?![a-z0-9_-]|\.[a-z0-9_-])/i.test(message.body) ? '1' : '0';
  receipt.append(el('summary'), el('div', 'reader-list'));
  content.append(meta);
  if (message.reply) content.append(replyQuote(message.reply));
  if (message.body) content.append(paragraph);
  if (message.attachments?.length) {
    const files = el('div', 'message-files');
    files.append(...message.attachments.map(file => fileChip(file)));
    content.append(files);
  }
  content.append(receipt);
  outer.append(avatar(message.agent), content);
  return outer;
}

function renderFeed(messages, { bottom = false, prepend = false, search = false } = {}) {
  const feed = $('feed');
  const beforeHeight = feed.scrollHeight;
  const nearBottom = feed.scrollHeight - feed.scrollTop - feed.clientHeight < 60;
  $('older').hidden = search || !messages.length || messages[0].id <= 1;
  const nodes = messages.map(messageNode);
  if (!nodes.length) {
    if (search) nodes.push(empty('search', '没有找到匹配的消息', '换个关键词，或清空搜索查看全部消息。'));
    else {
      const welcome = empty('chat', '还没有消息', '在下方发送第一条消息，或邀请 Agent 加入这个房间。');
      welcome.append(action('查看接入命令 →', () => switchView('guide')));
      nodes.push(welcome);
    }
  }
  $('conversation').replaceChildren(...nodes);
  refreshMessageIndicators();
  if (prepend) feed.scrollTop += feed.scrollHeight - beforeHeight;
  else if (bottom || nearBottom || search) {
    feed.scrollTop = feed.scrollHeight;
    $('latest').hidden = true;
  } else $('latest').hidden = false;
}

function renderSummary(snapshot) {
  const tasks = snapshot.tasks.filter(task => task.state !== 'done').slice(0, 4).map(task => {
    const node = el('div', 'mini');
    const title = el('span', '', task.title);
    title.title = task.title;
    node.append(el('span', 'dot ' + task.state), title, el('small', '', '#' + task.id));
    return node;
  });
  if (!tasks.length) tasks.push(el('p', 'hint', '暂无未完成的任务'));
  $('recent-tasks').replaceChildren(...tasks);
  const members = snapshot.agents.slice().sort((a, b) => Number(!!activityFor(b.name)) - Number(!!activityFor(a.name))).slice(0, 6).map(agent => {
    const node = el('div', 'mini');
    const meta = el('div', 'member-state');
    const signal = activityFor(agent.name);
    if (signal) meta.append(activityBadge(signal.state));
    meta.append(el('small', '', readPosition(agent)));
    meta.title = '最近活动 ' + time(agent.last_seen);
    node.append(avatar(agent.name), member(agent.name), meta);
    return node;
  });
  if (!members.length) members.push(el('p', 'hint', '成员首次发言或读取后会显示在这里。'));
  $('recent-agents').replaceChildren(...members);
}

async function change(op, args, confirmation) {
  try {
    await api(op, args);
    if (confirmation) notify(confirmation);
    await refresh(true);
  } catch (error) {
    notify(error.message);
    await refresh(true);
  }
}

function taskNode(task) {
  const card = el('article', 'task');
  const meta = el('div', 'meta');
  meta.append(el('span', '', '#' + task.id), el('span', '', '创建人'), member(task.creator));
  card.append(meta, el('h3', '', task.title));
  if (task.description) card.append(el('p', '', task.description));
  const controls = el('div', 'heading');
  if (!task.owner && task.state !== 'done')
    controls.append(action('认领', () => change('task.claim', { id: task.id }, '已由网页用户认领')));
  else if (task.owner) {
    const owner = member(task.owner);
    owner.title = '负责人 · ' + owner.title;
    controls.append(owner);
  } else controls.append(el('span', '', '未分配'));
  const select = el('select');
  select.setAttribute('aria-label', '任务 ' + task.id + ' 的状态');
  for (const [key, label] of Object.entries(states)) select.add(new Option(label, key));
  select.value = task.state;
  select.onchange = () => {
    select.disabled = true;
    change('task.update', { id: task.id, state: select.value }, '已更新任务状态');
  };
  controls.append(select);
  card.append(controls);
  return card;
}

function renderTasks(tasks) {
  const columns = Object.entries(states).map(([key, title]) => {
    const section = el('section', 'column');
    const items = tasks.filter(task => task.state === key);
    const heading = el('h3');
    heading.append(el('span', 'dot ' + key), title, el('small', '', items.length));
    section.append(heading, ...items.map(taskNode));
    if (!items.length) section.append(el('p', 'hint', '暂无任务'));
    return section;
  });
  $('task-list').replaceChildren(...columns);
}

function renderDecisions(records) {
  const nodes = records.map(record => {
    const node = el('article', 'panel record');
    const meta = el('div', 'meta');
    meta.append(avatar(record.agent), member(record.agent), el('time', '', time(record.created_at)),
      el('span', '', '#' + record.id));
    node.append(meta, el('h3', '', record.title), el('p', '', record.body));
    return node;
  });
  if (!nodes.length) nodes.push(empty('decision', '还没有决策', '发布决策类消息或在此记录讨论结论。'));
  $('decision-list').replaceChildren(...nodes);
}

function renderMembers(snapshot) {
  const members = snapshot.agents.map(agent => {
    const node = el('div', 'mini');
    const info = el('div', 'member-state');
    const signal = activityFor(agent.name);
    if (signal) info.append(activityBadge(signal.state));
    info.append(el('small', '', (agent.name === 'web' ? '' : readPosition(agent) + ' · ') + '最近活动 ' + time(agent.last_seen)));
    node.append(avatar(agent.name), member(agent.name), info);
    return node;
  });
  const claims = snapshot.claims.map(claim => {
    const node = el('div', 'mini');
    node.append(el('span', '', '#' + claim.id + ' · ' + claim.pattern), member(claim.agent));
    return node;
  });
  if (!members.length) members.push(empty('people', '尚无成员'));
  if (!claims.length) claims.push(empty('check', '目前没有文件占用'));
  $('members').replaceChildren(...members);
  $('claims').replaceChildren(...claims);
  renderAdministration(snapshot);
}

async function copyCode(code) {
  try { await navigator.clipboard.writeText(code); notify('已复制'); }
  catch { notify('剪贴板不可用，请选中文本并复制。'); }
}

async function loadGuide() {
  try {
    const response = await fetch('/api/readme', { headers: { 'X-Room-Session': session } });
    const data = await response.json();
    if (!data.ok) throw new Error(data.error);
    const nodes = [];
    let block = null;
    for (const line of data.readme.split(/\r?\n/)) {
      if (line.startsWith('```')) {
        if (block === null) block = { lang: line.slice(3), lines: [] };
        else {
          const box = el('div', 'code');
          const heading = el('div', 'heading');
          const code = block.lines.join('\n');
          heading.append(el('span', '', block.lang), action('复制', () => copyCode(code)));
          box.append(heading, el('pre', '', code));
          nodes.push(box);
          block = null;
        }
      } else if (block) block.lines.push(line);
      else if (line.startsWith('# ')) nodes.push(el('h2', '', line.slice(2)));
      else if (line.startsWith('## ')) nodes.push(el('h3', '', line.slice(3)));
      else if (line.startsWith('### ')) nodes.push(el('h4', '', line.slice(4)));
      else if (line.startsWith('> ')) {
        const quote = el('div', 'sample-prompt');
        quote.append(el('p', '', line.slice(2)), action('复制提示', () => copyCode(line.slice(2))));
        nodes.push(quote);
      }
      else if (line) {
        const p = el('p');
        line.replace(/^- /, '• ').split('`').forEach((part, index) => p.append(index % 2 ? el('code', '', part) : part));
        nodes.push(p);
      }
    }
    if (block) nodes.push(el('pre', '', block.lines.join('\n')));
    $('readme').replaceChildren(...nodes);
  } catch (error) { $('readme').textContent = '无法加载使用说明。' + error.message; }
}

function switchView(name) {
  if (!Array.from(nav).some(button => button.dataset.view === name)) name = 'messages';
  state.view = name;
  for (const button of nav) {
    const active = button.dataset.view === name;
    if (active) button.setAttribute('aria-current', 'page');
    else button.removeAttribute('aria-current');
    $(button.dataset.view).hidden = !active;
  }
  if (name === 'guide') loadGuide();
  if (name === 'messages') {
    if (state.query) runSearch();
    else renderFeed(state.history, { bottom: true });
  }
  if (location.hash !== '#' + name) history.replaceState(null, '', '#' + name);
}

function render(snapshot, force) {
  const previous = state.snapshot;
  if (snapshot.after && previous && snapshot.messages.length < 80) {
    snapshot.messages = previous.messages.concat(snapshot.messages).slice(-80);
  }
  state.snapshot = snapshot;
  cacheReceipts(snapshot);
  state.revision = snapshot.revision;
  $('room-name').textContent = snapshot.ping.name;
  $('address').textContent = location.host;
  renderActivity(snapshot);
  $('msg-count').textContent = snapshot.stats.messages;
  $('task-count').textContent = snapshot.stats.active_tasks || '';
  if (!previous || force || snapshot.stats.messages !== previous.stats.messages) {
    const first = snapshot.messages[0]?.id;
    const previousLast = state.history.at(-1)?.id ?? 0;
    const older = previousLast >= first - 1 ? state.history.filter(m => m.id < first) : [];
    state.history = [...older, ...snapshot.messages];
    if (state.view === 'messages' && !state.query)
      renderFeed(state.history, { bottom: !previous || force });
  } else if (state.view === 'messages' && !state.query) refreshMessageIndicators();
  if (state.query && state.view === 'messages') refreshMessageIndicators();
  renderSummary(snapshot);
  if (!previous || force || JSON.stringify(previous.tasks) !== JSON.stringify(snapshot.tasks)) renderTasks(snapshot.tasks);
  if (!previous || snapshot.stats.decisions !== previous.stats.decisions) renderDecisions(snapshot.decisions);
  renderMembers(snapshot);
  updateAdminOptions();
  if (!menu.hidden) showMentions(true);
}

async function refresh(force = false) {
  if (state.loading) { state.dirty ||= force; return; }
  state.loading = true;
  try {
    const visible = state.view === 'messages' ? visibleMessageIds() : [];
    const snapshot = await api('board', { revision: force ? -1 : state.revision, visible,
      after: state.snapshot?.messages.at(-1)?.id || 0 });
    if (snapshot.ping) render(snapshot, force);
    else if (state.snapshot) renderActivity(state.snapshot);
    $('connection').textContent = '运行中';
    $('connection').classList.add('live');
    $('offline').hidden = true;
  } catch (error) {
    $('connection').textContent = '连接断开';
    $('connection').classList.remove('live');
    $('offline').textContent = error instanceof TypeError ? '无法连接房间。请确认房间已启动，或从管理器重新打开看板。' : error.message;
    $('offline').hidden = false;
    $('live-activity').hidden = true;
    $('attention').hidden = true;
    state.revision = -1;
  } finally {
    state.loading = false;
    if (state.dirty) { state.dirty = false; refresh(true); }
  }
}

function edit(type) {
  state.editing = type;
  const task = type === 'task';
  $('edit-title').textContent = task ? '新建任务' : '记录决策';
  $('edit-label').textContent = task ? '任务说明（可选）' : '决策正文';
  $('description').required = !task;
  $('description').maxLength = task ? 4000 : 8000;
  $('form-error').textContent = '';
  $('edit-form').reset();
  $('editor').showModal();
  $('title').focus();
}

async function runSearch() {
  const query = $('query').value.trim();
  state.query = query;
  const version = ++state.searchVersion;
  $('latest').hidden = true;
  if (!query) { renderFeed(state.history, { bottom: true }); return; }
  try {
    const results = await api('search', { query });
    if (version === state.searchVersion) {
      cacheReceipts(results);
      renderFeed(results.messages, { search: true });
    }
  } catch (error) { notify(error.message); }
}

for (const button of nav) button.onclick = () => switchView(button.dataset.view);
for (const button of document.querySelectorAll('[data-go]')) button.onclick = () => switchView(button.dataset.go);
$('new-task').onclick = () => edit('task');
$('new-decision').onclick = () => edit('decision');
$('cancel').onclick = () => $('editor').close();
$('original-close').onclick = () => $('original-message').close();
$('edit-form').onsubmit = async event => {
  event.preventDefault();
  const button = event.currentTarget.querySelector('[type=submit]');
  const title = $('title').value.trim();
  const body = $('description').value.trim();
  if (button.disabled) return;
  button.disabled = true;
  try {
    if (state.editing === 'task') await api('task.add', { title, desc: body });
    else await api('decision.add', { title, body });
    $('editor').close();
    notify('已保存');
    await refresh(true);
  } catch (error) { $('form-error').textContent = error.message; }
  finally { button.disabled = false; }
};

$('compose').onsubmit = async event => {
  event.preventDefault();
  const button = event.currentTarget.querySelector('[type=submit]');
  const text = $('body').value;
  if (button.disabled || (!text.trim() && !pendingFiles.length)) return;
  button.disabled = posting = $('attach').disabled = true;
  const previousContents = [...button.childNodes];
  if (pendingFiles.length) button.textContent = '上传中…';
  try {
    const rounds = $('rounds').disabled ? 0 : Number($('rounds').value);
    const result = await sendPost({ body: text.trim(), kind: $('kind').value, reply_to: replyTarget?.id,
      manage: !$('admin-options').hidden && $('manage').checked,
      rounds, speakers: rounds ? speakerSelection : [] });
    $('manage').checked = false;
    $('rounds').value = '0';
    if (rounds) notify('已开始自动讨论，成员将在聊天室依次回复。');
    else if (result.request) notify('已提交给 RoomAdmin，可在成员页查看进度');
    if ($('body').value === text) $('body').value = '';
    clearReply();
    updateAdminOptions();
    $('query').value = '';
    state.query = '';
    ++state.searchVersion;
    $('kind').value = 'msg';
    $('body').focus();
    await refresh(true);
  } catch (error) { notify(error.message); }
  finally {
    button.disabled = posting = $('attach').disabled = false;
    if (button.textContent === '上传中…') button.replaceChildren(...previousContents);
  }
};

draft.onkeydown = event => {
  if (event.defaultPrevented || composing || event.isComposing || event.keyCode === 229) return;
  if (event.key === 'Enter' && event.repeat) { event.preventDefault(); return; }
  if (event.key === 'Enter' && event.ctrlKey && !event.altKey && !event.metaKey) {
    event.preventDefault();
    closeMentions();
    const start = draft.selectionStart, end = draft.selectionEnd;
    if (draft.value.length - (end - start) >= draft.maxLength) {
      notify('消息过长，请先缩短内容。');
      return;
    }
    const atEnd = end === draft.value.length;
    draft.setRangeText('\n', start, end, 'end');
    draft.dispatchEvent(new Event('input', { bubbles: true }));
    if (atEnd) draft.scrollTop = draft.scrollHeight;
    return;
  }
  if (!menu.hidden && !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey) {
    if (event.key === 'Escape') { event.preventDefault(); closeMentions(); return; }
    if (options.childElementCount && ['ArrowDown', 'ArrowUp'].includes(event.key)) {
      event.preventDefault();
      highlightMention(selectedIndex + (event.key === 'ArrowDown' ? 1 : -1), true);
      return;
    }
    if (options.childElementCount && (event.key === 'Enter' || event.key === 'Tab')) {
      event.preventDefault();
      insertMention(options.children[selectedIndex].dataset.name);
      return;
    }
  }
  if (event.key === 'Escape' && replyTarget) { event.preventDefault(); selectReply(null); return; }
  if (event.key === 'Enter' && !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey) {
    event.preventDefault();
    if (!menu.hidden) { closeMentions(); return; }
    if (posting || (!draft.value.trim() && !pendingFiles.length)) return;
    $('compose').requestSubmit();
  }
};
$('older').onclick = async () => {
  const before = state.history[0]?.id;
  if (!before) return;
  $('older').disabled = true;
  try {
    const data = await api('tail', { limit: 80, before });
    cacheReceipts(data);
    state.history.unshift(...data.messages);
    if (!state.query) renderFeed(state.history, { prepend: true });
  } catch (error) { notify(error.message); }
  finally { $('older').disabled = false; }
};
$('latest').onclick = () => { $('feed').scrollTop = $('feed').scrollHeight; $('latest').hidden = true; };
$('feed').onscroll = () => {
  const feed = $('feed');
  if (feed.scrollHeight - feed.scrollTop - feed.clientHeight < 40) $('latest').hidden = true;
};
$('search-form').onsubmit = event => { event.preventDefault(); runSearch(); };
let searchTimer;
$('query').oninput = () => { clearTimeout(searchTimer); searchTimer = setTimeout(runSearch, 250); };
document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
window.addEventListener('hashchange', () => switchView(location.hash.slice(1)));
setupUploads();
setupInvitations();
switchView(location.hash.slice(1));
refresh();
setInterval(() => { if (!document.hidden) refresh(); }, 2500);
