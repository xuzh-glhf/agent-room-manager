'use strict';

const $ = id => document.getElementById(id);
const metaValue = (page, name) => page.querySelector('meta[name="room-' + name + '"]')?.content || '';
let session = metaValue(document, 'session');
const sounds = createMessageSounds($('toggle-sound'), $('sound-icon'), metaValue(document, 'identity'));

// A restarted service issues a new per-process token. Only the read-only
// board poll can reconnect, and never to a different room on the same port.
// Don't resend posts, uploads, invitations or any other in-flight changes.
async function reconnectBoard() {
  const response = await fetch('/', { cache: 'no-store', redirect: 'error', mode: 'same-origin' });
  if (!response.ok) throw new Error('房间暂时不可用，正在等待恢复。');
  const page = new DOMParser().parseFromString(await response.text(), 'text/html');
  const identity = metaValue(document, 'identity');
  const next = metaValue(page, 'session');
  if (!identity || metaValue(page, 'identity') !== identity || !/^[a-f0-9]{64}$/.test(next))
    throw new Error('这个地址已不是原来的房间。请从管理器打开正确的房间。');
  if (metaValue(page, 'version') !== metaValue(document, 'version')) {
    if (!posting && !draft.value && !pendingFiles.length && !replyTarget && !document.querySelector('dialog[open]')) {
      location.reload();
      return false;
    }
    throw new Error('看板版本已更新。请先保留未发送的内容，再刷新页面。没有重发任何请求。');
  }
  if (next === session) throw new Error('无法恢复连接，请从管理器重新打开看板。');
  session = next;
  state.revision = -1;
  hideQuota();
  if ($('invitation').open) notify('连接已恢复。请重新打开邀请，核对最新对话。');
  if (state.view === 'guide') loadGuide();
  return true;
}

async function api(op, data = {}, reconnect = true) {
  const response = await fetch('/api', {
    method: 'POST',
    keepalive: op === 'mention.read',
    headers: { 'Content-Type': 'application/json', 'X-Room-Session': session },
    body: JSON.stringify({ ...data, op }),
  });
  if (response.status === 403 && op === 'board' && reconnect) {
    if (!await reconnectBoard()) return {};
    return api('board', { revision: -1, visible: data.visible }, false);
  }
  const result = await response.json();
  if (!result.ok) throw new Error(result.error);
  return result;
}

const state = {
  view: 'messages', revision: -1, loading: false, dirty: false, snapshot: null,
  history: [], query: '', searchVersion: 0, editing: null, receipts: new Map(),
  recipients: new Map(), progress: new Map(), expandedReceipts: new Set(), freshReceipts: new Set(),
};
const kinds = { greeting: '入房问候', task: '派发任务', status: '进度', proposal: '提案', question: '问题', decision: '决策', artifact: '产物' };
const states = { todo: '待处理', doing: '进行中', blocked: '受阻', done: '已完成' };
const nav = document.querySelectorAll('nav button');
let noticeTimer;

// All user-supplied strings are text. Markdown builds its own allowlisted DOM.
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
function modelLabel(name) {
  if (/^(所有人|全员|all)$/i.test(name)) return { title: '所有人', effort: '用户和普通智能体' };
  if (/^(所有智能体|agents)$/i.test(name)) return { title: '所有智能体', effort: '仅普通智能体' };
  if (/^roomadmin$/i.test(name)) return { title: 'RoomAdmin', effort: 'Codex · 房间管理' };
  if (name === 'AntigravityRoomAdmin') return { title: 'RoomAdmin', effort: 'Antigravity · 房间管理' };
  const id = /^([a-z0-9]+(?:[-_.][a-z0-9]+)*)-([a-z][a-z0-9_]*)(?:\.s[a-f0-9]{5,12})?$/i.exec(name);
  if (!id) return { title: name === 'web' ? '用户' : name, effort: '' };
  const cap = word => word.charAt(0).toUpperCase() + word.slice(1);
  const model = id[1].toLowerCase().split('-')
    .map(word => word === 'gpt' ? 'GPT' : cap(word)).join(' ').replace(/^GPT (?=\d)/, 'GPT-')
    .replace(/^Gemini 4 (Carbon|Neon)$/, 'Gemini $1');
  const level = id[2].toLowerCase();
  const effort = level === 'xhigh' ? (/^gemini-/i.test(id[1]) ? 'Extra' : 'XHigh') : cap(level);
  return { title: model, effort };
}

function memberLabel(name) { return roomAliases.label(name); }

function member(name, plain = false) {
  return identityBlock(name, plain ? modelLabel(name) : memberLabel(name));
}

function identityBlock(name, label) {
  const block = el('span', 'member-id');
  block.title = name === 'web' ? label.title : '@' + name;
  block.append(el('strong', 'model-name', label.title));
  if (label.effort) block.append(el('span', 'effort', label.effort));
  return block;
}

function avatar(name, plain = false) {
  if (!plain && roomAliases.get(name)) return roomAliases.icon(name);
  if (/^(所有人|全员|all|所有智能体|agents)$/i.test(name)) return el('span', 'avatar group-avatar', '@');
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

// Drafts stay local. Only an already submitted request may produce choices.
// The browser sends an opaque, single-use choice, never a model, target or command.
function renderAdminReview(snapshot) {
  const panel = $('admin-review');
  const reviews = snapshot.admin_reviews || [];
  panel.hidden = !reviews.length;
  panel.replaceChildren(...reviews.map(review => {
    const card = el('section', 'review-card');
    const header = el('div', 'review-title');
    header.append(el('strong', '', 'RoomAdmin · 消息 #' + review.source),
      el('span', '', review.options.length > 1 ? '选择要执行的一项' : '等待你确认'));
    const send = async (token) => {
      const controls = Array.from(card.querySelectorAll('button'));
      controls.forEach(button => { button.disabled = true; });
      try {
        if (token) await api('admin.confirm', { id: review.id, token });
        else await api('request.cancel', { id: review.id });
        notify(token ? '已提交确认，结果会显示在聊天中。' : '已取消本次操作。');
      } catch (error) {
        notify(error.message);
        controls.forEach(button => { button.disabled = false; });
      }
      await refresh(true);
    };
    header.append(action('取消', () => send(null)));
    card.append(header);
    for (const choice of review.options) {
      const line = el('div', 'review-choice');
      const execute = action(review.options.length > 1 ? '选择并执行' : '确认执行',
        () => send(choice.token), 'primary');
      execute.setAttribute('aria-label', execute.textContent + ' ' + choice.summary);
      line.append(el('span', '', choice.summary), execute);
      card.append(line);
    }
    return card;
  }));
}

// Local account data is never posted to the room, persisted in its
// history, or mixed into a model prompt. Only short, explicit usage
// questions get the shortcut, and the user can always choose normal delivery.
let usageVersion = 0;

function hideQuota() {
  ++usageVersion;
  $('quota-panel').hidden = true;
  $('quota-results').replaceChildren();
}

async function showQuota(client) {
  const version = ++usageVersion;
  $('quota-panel').hidden = false;
  const host = $('quota-results');
  host.replaceChildren(el('span', 'hint', '读取客户端用量…'));
  for (let attempt = 0; attempt < 27 && usageVersion === version; attempt++) {
    try {
      const reply = await api('usage.read', { client });
      if (usageVersion !== version) return;
      host.replaceChildren(...reply.usage.map(row => {
        const box = el('section', 'quota-row');
        const title = el('div', 'heading');
        title.append(el('strong', '', row.client === 'codex' ? 'Codex' : 'Antigravity'));
        if (row.at) title.append(el('small', '', time(row.at)));
        box.append(title, el('p', '', row.text || '正在查询…'));
        return box;
      }));
      if (reply.usage.every(r => r.at)) return;
    } catch (err) {
      if (usageVersion === version) host.replaceChildren(el('p', '', err.message));
      return;
    }
    await new Promise(resolve => setTimeout(resolve, 1100));
  }
}

$('quota-open').onclick = () => showQuota('all');
$('quota-close').onclick = hideQuota;
$('kind').addEventListener('change', updateAdminOptions);
let currentPolicy = null;
function draftAddresses() {
  return Array.from(roomAliases.route(draft.value).matchAll(/(?<![a-z0-9_.-])[@＠](所有智能体|所有人|全员|[a-z0-9_-]+(?:\.[a-z0-9_-]+)*)/gi), m => m[1].toLowerCase());
}

// Explain the exact grant for this draft. The help button is outside the
// checkbox label so touch and keyboard users can inspect a disabled option
// without changing it or submitting the message.
const grantHelp = (() => {
  const notes = {
    'admin-readonly': ['只提问', '只让 RoomAdmin 回答问题。勾选后，另外四项全部停用，不改房间、成员或看板。仍会使用模型额度。'],
    'manage-settings': ['房间设置', '可开启或关闭成员讨论、入房时快速对齐。更改会保留在本房间，管理员权限仍由你设置。'],
    'manage-members': ['管理成员与派发', '可邀请新成员或已有对话、改别名、移除或替换成员，也可把已有任务卡派给成员执行。移除、替换和转派需再确认。'],
    decide: ['更新决策', '可把你指定的结论写入共享决策板、确认候选或修订已有决策。后续派发相关任务时，成员会收到对应结论。'],
    manage: ['更新任务', '可新建共享任务卡，或把状态改为待处理、进行中、受阻或已完成。要派给成员执行，需允许「管理成员与派发」。'],
  };
  let open = '', pinned = '', timer;
  function hide() {
    clearTimeout(timer);
    if (open) $('tip-' + open).hidden = true;
    open = pinned = '';
  }
  function place() {
    if (!open) return;
    const anchor = $('grant-' + open).getBoundingClientRect();
    const tip = $('tip-' + open);
    const view = window.visualViewport;
    const left = (view?.offsetLeft || 0) + 10, top = (view?.offsetTop || 0) + 10;
    const right = left + (view?.width || window.innerWidth) - 20;
    const bottom = top + (view?.height || window.innerHeight) - 20;
    if (!anchor.width || anchor.bottom < top || anchor.top > bottom) return hide();
    const center = anchor.left + anchor.width / 2;
    const x = Math.max(left, Math.min(center - tip.offsetWidth / 2, right - tip.offsetWidth));
    const below = anchor.top - top < tip.offsetHeight + 10 && bottom - anchor.bottom > anchor.top - top;
    const y = below ? anchor.bottom + 9 : anchor.top - tip.offsetHeight - 9;
    tip.style.left = x + 'px';
    tip.style.top = Math.max(top, Math.min(y, bottom - tip.offsetHeight)) + 'px';
    tip.style.setProperty('--arrow', Math.max(16, Math.min(center - x, tip.offsetWidth - 16)) + 'px');
    tip.classList.toggle('below', below);
  }
  function describe(id) {
    const field = $(id), tip = $('tip-' + id);
    const [title, text] = notes[id];
    const policy = state.snapshot?.admin_policy;
    let note = '';
    if (field.disabled) note = $('admin-readonly').checked ? '当前为「只提问」，取消勾选后可设置。' :
      '本房间未授权，可在「成员 → 管理权限」调整。';
    else if (id === 'manage-members' && policy) {
      const unavailable = [[policy.invite, '邀请和改别名'], [policy.remove, '移除和替换'], [policy.dispatch, '派发'],
        [!policy.invite || policy.projects, '跨项目邀请'], [!policy.invite || !policy.projects || policy.remote, '远程邀请']]
        .filter(([enabled]) => enabled === false).map(([, name]) => name);
      if (unavailable.length) note = '本房间未开放' + unavailable.join('、') + '。';
    }
    const status = field.disabled ? '已停用' : field.checked ? '已勾选' : '未勾选';
    const key = status + note;
    if (tip.dataset.key === key) return;
    tip.dataset.key = key;
    const heading = el('strong', '', title);
    heading.append(el('small', field.checked ? 'on' : '', status));
    tip.replaceChildren(heading, el('span', '', text));
    if (note) tip.append(el('span', 'grant-reason', note));
  }
  function show(id) {
    if ($('admin-options').hidden) return;
    if (open !== id) hide();
    clearTimeout(timer);
    open = id;
    describe(id);
    $('tip-' + id).hidden = false;
    place();
  }
  for (const id of Object.keys(notes)) {
    const host = $('grant-' + id), button = $('help-' + id);
    host.addEventListener('pointerenter', e => { if (e.pointerType !== 'touch') show(id); });
    host.addEventListener('pointerleave', () => {
      if (open === id && !pinned && !host.matches(':has(:focus-visible)')) timer = setTimeout(hide, 140);
    });
    host.addEventListener('focusin', e => { if (e.target.matches(':focus-visible')) show(id); });
    host.addEventListener('focusout', e => { if (open === id && !host.contains(e.relatedTarget)) hide(); });
    host.addEventListener('change', () => { describe(id); place(); });
    button.onclick = () => {
      if (pinned === id) return hide();
      show(id);
      pinned = id;
    };
  }
  document.addEventListener('pointerdown', e => { if (open && !$('grant-' + open).contains(e.target)) hide(); });
  document.addEventListener('keydown', e => { if (open && e.key === 'Escape') hide(); });
  window.addEventListener('resize', place);
  window.addEventListener('scroll', place);
  window.visualViewport?.addEventListener('resize', place);
  return () => {
    if ($('admin-options').hidden) return hide();
    Object.keys(notes).forEach(describe);
    place();
  };
})();

function updateAdminOptions() {
  const addresses = draftAddresses();
  const replying = !addresses.length && ['RoomAdmin', 'AntigravityRoomAdmin'].includes(replyTarget?.agent);
  const active = !!state.snapshot?.admin?.bound && (replying || addresses.includes('roomadmin'));
  const wasHidden = $('admin-options').hidden;
  $('admin-options').hidden = !active;
  const policy = state.snapshot?.admin_policy;
  const changed = currentPolicy !== policy?.version;
  currentPolicy = policy?.version;
  const readOnly = $('admin-readonly');
  if (!active || wasHidden) readOnly.checked = false;
  for (const [key, enabled] of [
    ['manage', policy?.tasks], ['decide', policy?.decisions], ['manage-settings', policy?.settings],
    ['manage-members', !policy || policy.invite || policy.remove || policy.dispatch]
  ]) {
    const input = $(key);
    input.disabled = readOnly.checked || enabled === false;
    if (!active || wasHidden || changed || input.disabled) input.checked = !input.disabled;
  }
  grantHelp();
  updateDiscussion(active);
}
$('admin-readonly').onchange = () => {
  currentPolicy = null;
  updateAdminOptions();
};

let speakerSelection = [];
let unknownAddress = '';
// The choice belongs to the current draft. Editing a mention can briefly
// leave only one recipient. Keep the choice until the draft is sent or cleared.
const defaultDiscussion = 'allow';
let draftDiscussion = defaultDiscussion;
function discussionLevel() {
  const level = $('discussion-level');
  return level.disabled || !level.value ? 'none' : level.value;
}

function updateDiscussion(admin) {
  const routed = roomAliases.route(draft.value);
  const mentions = draftAddresses();
  // Unknown non-ASCII names used to look like unaddressed broadcasts.
  unknownAddress = !mentions.length && /^\s*[@＠](?![a-z0-9_-]|我(?:\s|[，。]|$)|用户(?:\s|[，。]|$))[\p{L}\p{Nd}]/iu.test(routed)
    ? '没有找到这个别名，请从 @ 列表选择成员。' : '';
  if (!mentions.length && replyTarget && replyTarget.agent !== 'web') mentions.push(replyTarget.agent.toLowerCase());
  const optional = $('kind').value === 'msg' && !mentions.length;
  const group = !mentions.length || mentions.some(name => ['所有人', '全员', '所有智能体', 'all', 'agents'].includes(name));
  const matches = s => group || mentions.includes(s.name.toLowerCase());
  const available = state.snapshot?.speakers || [];
  const selected = admin || unknownAddress ? [] : available.filter(matches);
  const busy = state.snapshot?.requests?.some(job => !job.ended && job.category === 'discussion' &&
    selected.some(s => s.name === job.profile));
  const options = $('discussion-options');
  const level = $('discussion-level');
  const empty = !draft.value.trim() && !pendingFiles.length;
  options.hidden = admin || empty;
  if (empty && !replyTarget) draftDiscussion = defaultDiscussion;
  level.disabled = admin || !selected.length || state.snapshot?.settings?.discussion === false;
  level.value = level.disabled ? 'none' : draftDiscussion;
  const roster = selected.map(s => s.name);
  const discuss = discussionLevel() === 'allow';
  const active = selected;
  speakerSelection = roster;
  const disconnected = active.some(s => s.client === 'antigravity') && !state.snapshot?.admin?.ag_online;
  const detail = $('discussion-tip');
  if (unknownAddress) detail.textContent = unknownAddress;
  else if (!roster.length) detail.textContent = '没有可唤醒的成员。请在成员页邀请新智能体或绑定已有对话。';
  else {
    const unbound = (state.snapshot?.agents || []).filter(a => a.name !== 'web' && matches(a) && !roster.includes(a.name));
    const task = $('kind').value === 'task';
    detail.textContent = (busy ? '忙碌的会话将排队。' : '') + roster.map(activityName).join('、') +
      (optional ? ' 会自行判断是否需要回复，判断也会消耗额度' :
        task ? ' 将分别接单并登记到任务板' : roster.length === 1 ? ' 会在原会话处理' : ' 会同时收到指令，各自回复') +
      (replyTarget ? '，附上 #' + replyTarget.id + ' 原文' : '') +
      (discuss && available.length > 1 ? '。可按需提问或发起讨论，会使用模型额度。' :
       state.snapshot?.settings?.discussion === false ? '。房间已关闭成员讨论。' : '。') +
      (unbound.length ? '另有 ' + unbound.length + ' 位未绑定，无法自动回复。' : '') +
      (disconnected ? 'Antigravity 成员需等监听器恢复。' : '');
    if (active.some(s => s.bridge && !s.bridge_online)) detail.textContent += '远程 Codex 成员正在等待监听器重连。';
    if (active.some(s => s.remote) && (pendingFiles.length || replyTarget?.attachments?.length))
      detail.textContent += '远程项目只会收到附件文件名，请另行共享文件。';
    if (optional && !discuss) detail.textContent += '需要明确答复时请 @ 成员或选择「派发任务」。';
    else if (!discuss && roster.length > 1) detail.textContent += '需要分工时请写明各自的任务。';
  }
  detail.title = detail.textContent;
}
$('discussion-level').onchange = () => {
  draftDiscussion = $('discussion-level').value;
  updateAdminOptions();
};

function mentionFragment() {
  if (draft.selectionStart !== draft.selectionEnd) return null;
  const caret = draft.selectionStart;
  const match = /(?<![a-z0-9_.-])[@＠]([\p{L}\p{M}\p{Nd}_.·-]*(?: [\p{L}\p{M}\p{Nd}_.·-]+)*)$/iu.exec(draft.value.slice(0, caret));
  if (!match) return null;
  // Editing an existing mention in the middle must not leave a stale suffix.
  const suffix = draft.value.slice(match.index + 1).toLowerCase();
  const query = match[1].toLowerCase();
  const handles = mentionable().flatMap(a => [a.name, roomAliases.get(a.name)]).filter(Boolean)
    .map(s => s.toLowerCase()).sort((a, b) => b.length - a.length);
  if (query.includes(' ') && !handles.some(s => s.includes(' ') && s.startsWith(query))) return null;
  const token = handles.find(handle => suffix.startsWith(handle) && !/^[a-z0-9_-]/i.test(suffix.slice(handle.length)));
  if (token && query.length > token.length && !handles.some(s => s.startsWith(query))) return null;
  const end = token ? Math.max(caret, match.index + 1 + token.length) : caret;
  return { start: match.index, end, query };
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
  const value = '@' + (roomAliases.get(name) || name) + (/^\s/.test(draft.value.slice(end)) ? '' : ' ');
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
    memberLabel(a.name).title.toLowerCase().includes(fragment.query) ||
    memberLabel(a.name).effort.toLowerCase().includes(fragment.query) ||
    (a.name === '所有人' && ('all'.startsWith(fragment.query) || '全员'.startsWith(fragment.query))) || (a.name === '所有智能体' && 'agents'.startsWith(fragment.query)));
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
  thinking: '思考中', approval: '待审核', input: '等你输入', delayed: '等待接收',
  waiting: '等待响应', offline: '等待连接', upgrade: '请更新连接器', failed: '未完成', mention: '提到你',
};
const activityPriority = ['approval', 'input', 'failed', 'upgrade', 'offline', 'delayed', 'mention', 'thinking', 'waiting'];
const projectBranchNote = 'Codex 使用独立的临时会话，原窗口可能显示空闲。直接写入的项目文件会保留，不创建 Git 工作树。';
const dismissed = new Set();
const seenMentions = new Set();
let unreadMentions = [], mentionTimer;

async function readMentions(ids) {
  const fresh = ids.filter(id => !seenMentions.has(id));
  if (!fresh.length) return;
  for (const id of fresh) seenMentions.add(id);
  renderActivity(state.snapshot);
  try {
    await api('mention.read', { ids: fresh });
  } catch {
    // A failed write must not silently discard a reminder.
    for (const id of fresh) seenMentions.delete(id);
    state.revision = -1;
    notify('未能保存提醒的已读状态，恢复连接后请再查看。');
  }
}

function readingChat() {
  return !document.hidden && document.hasFocus() && state.view === 'messages' &&
    !state.query && !document.querySelector('dialog[open]');
}

// Polling, opening the task board and scrolling past a long post do not
// prove the user saw the actual @mention. Only count a settled foreground view.
function watchMentions() {
  clearTimeout(mentionTimer);
  if (!unreadMentions.length || !readingChat()) return;
  mentionTimer = setTimeout(() => {
    if (!readingChat()) return;
    const feed = $('feed').getBoundingClientRect();
    const visible = unreadMentions.filter(id => {
      const tags = $('conversation').querySelectorAll('article[data-id="' + id + '"] .mention[data-for-user]');
      return Array.from(tags).some(tag => {
        if (tag.closest('blockquote')) return false;
        const rect = tag.getBoundingClientRect();
        return rect.height > 0 && rect.top >= Math.max(feed.top, 0) &&
          rect.bottom <= Math.min(feed.bottom, window.innerHeight) &&
          rect.left >= Math.max(feed.left, 0) && rect.right <= Math.min(feed.right, window.innerWidth);
      });
    });
    if (visible.length) readMentions(visible);
  }, 1000);
}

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
  if (roomAliases.get(name)) return roomAliases.get(name);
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

function retryButton(id) {
  const button = action('再次发送', () => openRetry(id), 'link retry-action');
  button.title = '核对原消息，只重试请求 #' + id + ' 的收件人';
  const icon = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS(icon.namespaceURI, 'use');
  use.setAttribute('href', '#retry-icon');
  icon.setAttribute('aria-hidden', 'true');
  icon.append(use);
  button.append(icon);
  return button;
}

let retrySerial = 0;
async function openRetry(id) {
  const dialog = $('retry-dialog');
  if (dialog.open) return;
  const serial = ++retrySerial;
  const confirm = $('retry-confirm'), cancel = $('retry-cancel'), status = $('retry-status');
  let pending = false;
  cancel.disabled = false;
  cancel.textContent = '取消';
  confirm.disabled = true;
  confirm.textContent = '确认再次发送';
  $('retry-preview').hidden = true;
  status.textContent = '正在核对原消息和收件人…';
  dialog.oncancel = event => { if (pending) event.preventDefault(); };
  cancel.onclick = () => { if (!pending) dialog.close(); };
  dialog.showModal();
  try {
    const plan = await api('request.retry.preview', { id });
    if (serial !== retrySerial || !dialog.open) return;
    const direct = plan.mode === 'direct';
    const author = plan.message.author === '用户' ? '用户' : activityName(plan.message.author);
    $('retry-target').textContent = '仅发送给 ' + activityName(plan.profile) + (plan.remote ? '（远程）' : '');
    $('retry-meta').textContent = author + ' · 消息 #' + plan.source + ' · 原请求 #' + id;
    $('retry-body').textContent = plan.message.body;
    const links = [plan.task_id && '任务 #' + plan.task_id, plan.reply_to && '回复 #' + plan.reply_to,
      ...(plan.refs || []).map(ref => '引用 #' + ref),
      ...(plan.message.attachments || []).map(file => '附件 ' + file.filename)].filter(Boolean);
    $('retry-refs').hidden = !links.length;
    $('retry-refs').textContent = links.join(' · ');
    $('retry-caution').textContent = (plan.read ? '对方已读，但房间没有收到答复。' :
      plan.delivered ? '客户端已接收，房间未能确认执行结果。' : '房间未能确认对方是否收到。') +
      '请先核对原会话，避免重复执行。';
    $('retry-scope').textContent = (direct ? '沿用原消息，不重复授予临时写入权限。' :
      '保留原提问人和引用范围，不重新启动整轮讨论。') + '对方忙时排队，可能消耗模型额度。';
    $('retry-preview').hidden = false;
    $('retry-body').scrollTop = 0;
    status.textContent = '';
    confirm.disabled = false;
    confirm.onclick = async () => {
      if (pending || confirm.disabled || serial !== retrySerial || !dialog.open) return;
      pending = true;
      confirm.disabled = cancel.disabled = true;
      confirm.textContent = '正在提交…';
      try {
        const result = await api('request.retry', { id, key: plan.key, confirm: true });
        dialog.close();
        dismissed.add(id);
        notify('消息 #' + plan.source + ' 已提交重试 · 请求 #' + result.request.id);
      } catch (error) {
        status.textContent = error instanceof TypeError ?
          '连接中断，提交结果未知。请先查看原消息的回执。' : error.message;
        cancel.textContent = '关闭';
      } finally {
        pending = false;
        cancel.disabled = false;
        confirm.textContent = '确认再次发送';
        await refresh();
      }
    };
  } catch (error) {
    if (serial !== retrySerial || !dialog.open) return;
    status.textContent = error.message;
    cancel.textContent = '关闭';
    await refresh();
  }
}

function renderActivity(snapshot) {
  for (const id of snapshot.seen_mentions || []) seenMentions.add(id);
  const signals = (snapshot.activity || []).slice();
  for (const job of snapshot.requests || []) {
    if (job.category === 'connector' && snapshot.admin?.ag_ready && snapshot.admin?.ag_turn_outcome) continue;
    if (job.category === 'invite' && snapshot.requests.some(later => later.id > job.id &&
        later.category === 'invite' && later.profile === job.profile && later.stage === 'joined')) continue;
    if (job.stage === 'failed' && !job.retry_id && ['invite', 'discussion', 'connector'].includes(job.category) &&
        Date.now() - job.updated_at < 900000 && !dismissed.has(job.id))
      signals.push({ name: job.category === 'connector' ? 'AntigravityRoomAdmin' : job.profile, state: 'failed',
        job: job.id, detail: job.detail, retry: job.can_retry, original: job.can_retry && job.source });
  }
  const mentions = snapshot.messages.filter(m => m.agent !== 'web' && !seenMentions.has(m.id) && mentionsUser(m.body, true));
  unreadMentions = mentions.map(m => m.id);
  const mention = mentions.at(-1);
  if (mention) signals.push({ name: mention.agent, state: 'mention', source: mention.id, count: mentions.length });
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
    const key = roomAliases.version + JSON.stringify(items);
    if (key === container.dataset.key) return;
    container.dataset.key = key;
    container.replaceChildren(...items.map(make));
  }
  fill($('attention'), needsAction, signal => {
    const node = el('div', 'attention-row ' + signal.state);
    const place = signal.client || '对应客户端';
    const instructions = {
      approval: signal.review_key ? 'Codex 请求在沙箱外执行命令。请在本机窗口核对完整命令后决定。' :
        signal.project_branch ? '临时项目会话正在等待 Codex 审核。房间不会代为批准。' :
        '请到' + place + '核对并处理审核请求。',
      input: signal.project_branch ? '临时项目会话需要补充信息，请查看对应消息的后续提示。' :
        '请到' + place + '中的对应对话补充信息。',
      delayed: signal.client === 'Codex' ? '仍在等 Codex 接收。请打开原会话查看队列，无需重发。' :
        '仍在等 ' + place + ' 接收，请查看连接或原会话，无需重发。',
      offline: '请在 Antigravity 管理对话中恢复房间连接。',
      upgrade: '等待新版监听接管。可在成员页复制连接命令，交给 Antigravity 管理对话运行。',
      failed: signal.detail,
      mention: '有 ' + signal.count + ' 条给你或全体成员的未读消息。',
    };
    const message = el('div', 'attention-text');
    const ref = signal.source ? ' · 消息 #' + signal.source : signal.job ? ' · 请求 #' + signal.job : '';
    message.append(el('strong', '', activityName(signal.name) + ref + (signal.original ? ' · 消息 #' + signal.original : '')),
      el('span', '', instructions[signal.state]));
    node.append(activityBadge(signal.state), message);
    if (signal.state === 'approval' && signal.project_branch && signal.review_key)
      node.append(action('查看命令', async () => {
        try {
          await api('command.review', { id: signal.job, key: signal.review_key });
          notify('请在本机的 Codex 命令审核窗口中处理。');
        } catch (error) { notify(error.message); }
      }, 'link review-command'));
    if (signal.job) node.append(action('查看', () => showRequest(signal.job)));
    if (signal.retry) node.append(retryButton(signal.job));
    if (signal.state === 'mention') {
      node.append(action('查看消息', () => {
        $('query').value = state.query = '';
        ++state.searchVersion;
        switchView('messages');
        readMentions([signal.source]);
        showOriginal(signal.source);
      }), action(signal.count > 1 ? '全部已读' : '标为已读', () => readMentions(unreadMentions)));
    }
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
    if (signal.receiving || signal.project_branch || signal.detail) {
      const detail = el('small', 'live-detail', signal.receiving ? 'SFTP 接收中' : signal.project_branch ? '临时项目会话' : signal.detail);
      detail.title = signal.project_branch ? projectBranchNote : signal.detail;
      node.append(detail);
    }
    if (signal.stage?.startsWith('talk_')) node.append(action('讨论进度', () => showRequest(signal.job)));
    return node;
  });
}

function cacheReceipts(data) {
  for (const [id, rows] of Object.entries(data.receipt_progress || {})) {
    state.progress.set(Number(id), rows);
    state.freshReceipts.add(Number(id));
    state.recipients.delete(Number(id));
  }
  for (const [id, names] of Object.entries(data.read_by || {}))
    state.receipts.set(Number(id), names);
  for (const [id, names] of Object.entries(data.receipt_to || {}))
    state.recipients.set(Number(id), new Set(names.map(name => name.toLowerCase())));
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

const receiptLabels = { failed: '发送失败', undelivered: '接收失败', unconfirmed: '接收未确认', cancelled: '已取消',
  sending: '发送中', sent: '未读', thinking: '思考中', read: '已读', replied: '已回执' };

function receiptRows(id, author) {
  const progress = state.progress.get(id) || [];
  const recipients = state.recipients.get(id);
  const entries = new Map();
  function include(row) {
    const reader = row.reader;
    const key = reader.toLowerCase();
    if (key === 'web' || key === author.toLowerCase() || (recipients && !recipients.has(key)) || entries.has(key)) return;
    entries.set(key, row);
  }
  // Presence in the room is not evidence that a particular turn was sent.
  for (const row of progress) include(row);
  for (const reader of state.receipts.get(id) || []) include({ reader, state: 'read' });
  return Array.from(entries.values(), item => {
    // Only keep an animation from the current board snapshot. During a
    // reconnect or view change a past thinking signal still proves a read.
    let status = item.state === 'thinking' && !state.freshReceipts.has(id) ? 'read' : item.state;
    if (item.replied && item.response_id) status = 'replied';
    else if (status === 'sent' && (item.read || item.read_at)) status = 'read';
    // 'sent' records a successful append, including when pickup later
    // failed. A subsequent quotation may supply the missing read receipt.
    if (status === 'sent' && item.stage === 'failed') status = item.delivered_at ? 'unconfirmed' : 'undelivered';
    if (status === 'sent' && item.stage === 'cancelled') status = 'cancelled';
    const laterRead = item.stopped_at && item.read_at > item.stopped_at;
    const signal = state.snapshot.activity?.find(a => a.source === id && a.name === item.reader);
    const activity = item.activity || (!item.read_at && signal?.state);
    const hint = status === 'thinking' || status === 'replied' ? '' : item.skipped ? '无需回复' : item.synchronized ? '已同步' :
      laterRead ? '后续已读' : item.stage === 'cancelled' ? (status === 'read' ? '处理已取消' : '') :
      item.stage === 'failed' ? (status === 'read' ? '处理未完成' : '') :
      item.stage === 'peer_wait' ? '等待同伴' :
      item.stage === 'talk_queued' || item.stage === 'talk_busy' || item.stage === 'queued' || item.native_queued ? '排队中' :
      ['offline', 'approval', 'input', 'upgrade', 'delayed'].includes(activity) ? activityLabels[activity] :
      item.stage === 'talk_ready' || item.stage === 'forwarded' ? '等待连接' : '';
    return { ...item, state: status, hint, projectBranch: !!signal?.project_branch };
  }).sort((a, b) => a.reader.localeCompare(b.reader));
}

function receiptIcon(status) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS(svg.namespaceURI, 'use');
  svg.setAttribute('class', 'receipt-icon ' + status);
  svg.setAttribute('aria-hidden', 'true');
  use.setAttribute('href', '#receipt-' + status);
  svg.append(use);
  return svg;
}

function receiptBadge(row, title) {
  const badge = el('span', 'receipt-status ' + row.state);
  if (row.state === 'sent') badge.title = '发送成功，消息已写入房间，成员尚未读取。';
  if (row.state === 'read') badge.title = '成员已收到这条原文，尚无对应答复。';
  if (row.state === 'replied') badge.title = '已收到该成员针对这条消息的答复。';
  if (row.state === 'undelivered' || row.state === 'unconfirmed' || row.state === 'cancelled')
    badge.title = '消息已写入房间。' + (row.detail || '请查看各成员的回执详情。');
  if (title) badge.append(el('span', 'receipt-member', title));
  const mark = el('span', 'receipt-mark');
  mark.append(receiptIcon(row.state), receiptLabels[row.state]);
  badge.append(mark);
  if (row.hint && (!title || row.hint === '排队中' || row.hint === '等待同伴'))
    badge.append(el('span', 'receipt-hint', '· ' + row.hint));
  return badge;
}

function receiptTime(timestamp) {
  return new Date(timestamp).toLocaleTimeString('zh-CN', { hour12: false, hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

function refreshReceipt(details, id, author) {
  const submitted = Number(details.dataset.sent);
  const rows = receiptRows(id, author);
  const key = roomAliases.version + JSON.stringify(rows);
  if (details.dataset.key === key) return;
  details.dataset.key = key;
  details.hidden = !rows.length;
  const summary = details.querySelector('.receipt-text');
  summary.replaceChildren();
  if (rows.length <= 2) {
    for (const row of rows) summary.append(receiptBadge(row, activityName(row.reader)));
  } else {
    // Keep groups in a stable order with errors first. Details retain each
    // member's individual note even when only some of them chose to pass.
    for (const state of Object.keys(receiptLabels)) {
      const group = rows.filter(row => row.state === state);
      if (!group.length) continue;
      const hint = group.every(row => row.hint === group[0].hint) ? group[0].hint : '';
      summary.append(receiptBadge({ state, hint }, group.length + ' 人'));
    }
  }

  const list = details.querySelector('.reader-list');
  list.replaceChildren();
  for (const row of rows) {
    const line = el('div', 'reader-group');
    const header = el('div', 'reader-head');
    header.append(el('strong', '', activityName(row.reader)), receiptBadge(row));
    if (row.replied && row.response_id) header.append(action('查看回复 #' + row.response_id, () => showOriginal(row.response_id)));
    else if (row.retry_job && !row.skipped) header.append(retryButton(row.retry_job));
    line.append(header);
    if (row.projectBranch) line.append(el('div', 'receipt-note', projectBranchNote));
    if (row.retry_of) line.append(el('div', 'receipt-note', '原请求 #' + row.retry_of + ' · 重试请求 #' + row.attempt_id));
    const recovered = row.stopped_at && row.read_at > row.stopped_at;
    const stopped = row.stage === 'cancelled' ? '取消' : row.read_at && !recovered ? '处理中断' :
      row.delivered_at ? '接收未确认' : '接收失败';
    const milestones = [['发送成功', row.sent_at || submitted], ['交给客户端', row.delivered_at],
      [row.context_at === row.read_at ? '原文已读' : receiptLabels.read, row.read_at],
      [receiptLabels.replied, row.replied && row.answered_at],
      [stopped, row.stopped_at]];
    line.append(el('div', 'receipt-times', milestones.filter(([, at]) => at)
      .sort((a, b) => a[1] - b[1])
      .map(([label, at]) => label + ' ' + receiptTime(at)).join('  ·  ')));
    if (recovered) line.append(el('div', 'receipt-note', '早先的投递已结束，成员后来已收到这条原文。'));
    else if (row.detail && !row.response_id) line.append(el('div', 'receipt-note', row.detail));
    else if (row.synchronized) line.append(el('div', 'receipt-note', '已确认收到任务板摘要，未派发新任务。'));
    else if (row.skipped) line.append(el('div', 'receipt-note', '成员已查看这条消息，判断无需回复。'));
    list.append(line);
  }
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
    const key = signal && [signal.state, signal.source, signal.receiving].join('/');
    if (signal && author.dataset.state !== key) {
      author.dataset.state = key;
      author.replaceChildren(activityBadge(signal.state));
      if (signal.source) author.append(el('small', 'live-detail', (signal.receiving ? 'SFTP · ' : '') + '#' + signal.source));
    }
    refreshReceipt(node.querySelector('.receipt'), Number(node.dataset.id), name);
  }
}

function receiptPanel(id, sent) {
  const box = el('div', 'receipt');
  box.dataset.sent = sent;
  const list = el('div', 'reader-list');
  list.id = 'receipt-' + id;
  const toggle = action('', () => {
    if (list.hidden) state.expandedReceipts.add(id);
    else state.expandedReceipts.delete(id);
    display();
  }, 'receipt-toggle');
  toggle.setAttribute('aria-controls', list.id);
  const badge = el('span', 'receipt-action');
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS(svg.namespaceURI, 'use');
  svg.setAttribute('aria-hidden', 'true');
  svg.append(use);
  const caption = el('span');
  badge.append(svg, caption);
  toggle.append(el('span', 'receipt-text'), badge);
  box.append(toggle, list);
  function display() {
    const open = state.expandedReceipts.has(id);
    list.hidden = !open;
    toggle.setAttribute('aria-expanded', String(open));
    use.setAttribute('href', open ? '#receipt-close' : '#receipt-list');
    caption.textContent = open ? '收起' : '详情';
  }
  display();
  return box;
}

let replyTarget = null;

function quoteLabel(message) {
  const { title, effort } = memberLabel(message.agent);
  return [title, roomAliases.get(message.agent) ? '' : effort, '#' + message.id].filter(Boolean).join(' · ');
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
    $('original-text').replaceChildren(RoomMarkdown.render(original.body));
    $('original-copy').hidden = !original.body;
    $('original-copy').onclick = event => copyCode(original.body, event.currentTarget);
    $('original-files').replaceChildren(...(original.attachments || []).map(file => fileChip(file)));
    $('original-reply').onclick = () => { $('original-message').close(); selectReply(original); };
    if (!$('original-message').open) $('original-message').showModal();
  } catch (error) { notify(error.message); }
}

function replyQuote(message) {
  const quote = action('', () => showOriginal(message.id), 'reply-quote');
  const filename = message.filename || message.attachments?.[0]?.name;
  const summary = [filename && '附件 ' + filename, roomAliases.printable(RoomMarkdown.preview(message.body))].filter(Boolean).join(' · ');
  quote.title = '查看原消息 #' + message.id;
  quote.append(el('strong', '', '回复 ' + quoteLabel(message)), el('span', '', summary || '查看原消息'));
  return quote;
}

function clearReply() {
  replyTarget = null;
  $('reply-draft').hidden = true;
  $('reply-draft').replaceChildren();
}

function selectReply(message) {
  if (posting) return;
  closeMentions();
  clearReply();
  if (message) {
    replyTarget = message;
    const cancel = action('×', () => selectReply(null), 'link cancel-reply');
    cancel.title = '取消回复 (Esc)';
    cancel.setAttribute('aria-label', '取消回复');
    $('reply-draft').replaceChildren(replyQuote(message), cancel);
    $('reply-draft').hidden = false;
  }
  updateAdminOptions();
  draft.focus();
}

let renderedMessages = new WeakMap();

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
  if (kinds[message.kind]) meta.append(el('span', 'tag ' + (message.kind === 'task' ? 'assignment' : message.kind), kinds[message.kind]));
  const stamp = el('time', '', time(message.created_at));
  stamp.title = new Date(message.created_at).toLocaleString('zh-CN');
  meta.append(stamp, el('span', '', '#' + message.id));
  const actions = el('div', 'message-actions');
  if (message.body) {
    const copy = action('复制原文', event => copyCode(message.body, event.currentTarget), 'link copy-source');
    copy.title = '复制未排版的 Markdown 原文';
    copy.setAttribute('aria-label', '复制消息 #' + message.id + ' 的 Markdown 原文');
    actions.append(copy);
  }
  if (message.kind === 'task' && message.agent === 'web') {
    actions.append(action('查看任务', () => showTask(state.snapshot.tasks.find(t => t.message_id === message.id ||
      t.history?.some(h => h.message_id === message.id))?.id)));
  } else if (message.kind !== 'greeting') actions.append(action('转为任务', () => edit('task', null, message)));
  actions.append(action('回复', () => selectReply(message), 'link reply'));
  meta.append(actions);
  const receipt = receiptPanel(message.id, message.created_at);
  content.append(meta);
  if (message.reply) content.append(replyQuote(message.reply));
  if (message.body) content.append(RoomMarkdown.render(message.body));
  if (message.refs?.length) {
    const sources = el('div', 'source-links');
    sources.append(el('span', '', '交接原文'));
    for (const id of message.refs) sources.append(action('#' + id, () => showOriginal(id), 'link'));
    content.append(sources);
  }
  if (message.attachments?.length) {
    const files = el('div', 'message-files');
    files.append(...message.attachments.map(file => fileChip(file)));
    content.append(files);
  }
  content.append(el('div', 'message-workflow'), receipt);
  outer.append(avatar(message.agent), content);
  renderedMessages.set(outer, message);
  roomWorkflow.messageLinks(outer, message.id);
  return outer;
}

function renderFeed(messages, { bottom = false, prepend = false, search = false } = {}) {
  const feed = $('feed');
  const beforeHeight = feed.scrollHeight;
  const beforeTop = feed.scrollTop;
  const nearBottom = feed.scrollHeight - feed.scrollTop - feed.clientHeight < 60;
  $('older').hidden = search || !messages.length || messages[0].id <= 1;
  const conversation = $('conversation');
  const mounted = new Map(Array.from(conversation.querySelectorAll('.message'), node => [Number(node.dataset.id), node]));
  const appended = !prepend && !search && mounted.size && messages.length && !mounted.has(messages.at(-1).id);
  const nodes = messages.map(message => {
    const node = mounted.get(message.id);
    const previous = node && renderedMessages.get(node);
    // The service appends messages. Reuse unchanged entries across polls,
    // page prepends and filtered results, including code/table scroll state.
    if (previous && (previous === message || (previous.body === message.body && previous.agent === message.agent &&
        previous.kind === message.kind && previous.created_at === message.created_at &&
        JSON.stringify(previous.reply) === JSON.stringify(message.reply) &&
        JSON.stringify(previous.attachments) === JSON.stringify(message.attachments)))) return node;
    return messageNode(message);
  });
  if (!nodes.length) {
    if (search) nodes.push(empty('search', '没有找到匹配的消息', '换个关键词，或清空搜索查看全部消息。'));
    else {
      const welcome = empty('chat', '还没有消息', '在下方发送第一条消息，或邀请 Agent 加入这个房间。');
      welcome.append(action('查看接入命令 →', () => switchView('guide')));
      nodes.push(welcome);
    }
  }
  if (!mounted.size || !messages.length) conversation.replaceChildren(...nodes);
  else {
    const keep = new Set(nodes);
    for (const node of mounted.values()) if (!keep.has(node)) node.remove();
    let cursor = conversation.firstElementChild;
    for (const node of nodes) {
      if (node !== cursor) conversation.insertBefore(node, cursor);
      else cursor = cursor.nextElementSibling;
    }
  }
  refreshMessageIndicators();
  if (prepend) feed.scrollTop = beforeTop + feed.scrollHeight - beforeHeight;
  else if (bottom || nearBottom || search) {
    feed.scrollTop = feed.scrollHeight;
    latestWaiting = false;
  } else if (appended) latestWaiting = true;
  updateJumpToLatest();
  watchMentions();
}

function renderSummary(snapshot) {
  const tasks = snapshot.tasks.filter(task => task.state !== 'done').slice(0, 4).map(task => {
    const node = action('', () => showTask(task.id), 'mini mini-task');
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

function renderMembers(snapshot) {
  roomWorkspaces.render(snapshot.workspaces);
  const members = snapshot.agents.map(agent => {
    const node = el('div', 'mini');
    const info = el('div', 'member-state');
    const signal = activityFor(agent.name);
    if (signal) info.append(activityBadge(signal.state));
    info.append(el('small', '', (agent.name === 'web' ? '' : readPosition(agent) + ' · ') + '最近活动 ' + time(agent.last_seen)));
    const identity = el('div', 'member-data');
    identity.append(member(agent.name));
    if (agent.name !== 'web') info.append(roomAliases.button(agent.name));
    const channel = snapshot.speakers?.find(s => s.name === agent.name);
    if (channel) identity.append(el('div', 'member-context',
      [channel.remote ? '远程' : '本机', channel.host, channel.project].filter(Boolean).join(' · ')));
    if (channel) roomWorkspaces.member(identity, agent.name);
    if (channel?.desktop_remote) {
      const status = { connecting: '连接远程监听器中', tls: '远程证书握手失败', binding: '房间或会话配对不符',
        daemon: '远程 Codex 后台不可用', socket: 'Codex 控制套接字不可用', upgrade: 'Codex 后台握手失败',
        initialize: 'Codex 后台初始化失败', thread: '无法读取远程原会话', unreachable: '远程监听器离线，正在重连',
        unregistered: '本机缺少原服务器的配对记录', enrollment: '服务器尚未启用自动登记' };
      const version = channel.bridge_version ? ' · ' + channel.bridge_version : '';
      const label = snapshot.admin?.bridge_error || (channel.bridge_online ? '远程监听器在线' + version + (channel.bridge_auto ? ' · 已自动登记' : '')
        : status[channel.bridge_status] || '未配对远程监听器');
      identity.append(el('div', 'member-context bridge-state' + (channel.bridge_online ? ' online' : ''), label));
    }
    function messageLink(label, id) {
      info.append(action(label, () => {
        $('query').value = state.query = '';
        ++state.searchVersion;
        switchView('messages');
        showOriginal(id);
      }));
    }
    if (agent.introduction_id) {
      const context = { related: '入房前已有相关上下文', none: '入房前无相关上下文', unknown: '入房前上下文未确认' };
      if (context[agent.initial_context]) identity.append(el('div', 'member-context', context[agent.initial_context]));
      if (agent.responsibility && (agent.assigned || !agent.confirmed_focus))
        identity.append(el('div', 'member-duty', (agent.assigned ? '指定分工 · ' : '可协助 · ') + agent.responsibility));
      else if (agent.initial_context && !agent.confirmed_focus)
        identity.append(el('div', 'member-duty', agent.assigned ? '已指定分工' : '分工待定'));
      messageLink('查看问候', agent.introduction_id);
    }
    if (agent.confirmed_focus) {
      identity.append(el('div', 'member-duty confirmed', '下一步 · ' + agent.confirmed_focus));
      if (agent.confirmation_id) messageLink('查看分工', agent.confirmation_id);
    }
    node.append(avatar(agent.name), identity, info);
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

async function copyCode(code, button) {
  try {
    await navigator.clipboard.writeText(code);
    if (!button) { notify('已复制'); return; }
    if (!button.isConnected) return;
    const caption = button.textContent;
    button.textContent = '已复制';
    button.disabled = true;
    setTimeout(() => { button.textContent = caption; button.disabled = false; }, 1300);
  } catch { notify('剪贴板不可用，请选中文本并复制。'); }
}

async function loadGuide() {
  try {
    const response = await fetch('/api/readme', { headers: { 'X-Room-Session': session } });
    const data = await response.json();
    if (!data.ok) throw new Error(data.error);
    const licenses = el('a', 'md-notices', 'Markdown 组件与开源许可');
    licenses.href = '/markdown-notices.txt';
    licenses.target = '_blank';
    licenses.rel = 'noopener noreferrer';
    $('readme').replaceChildren(RoomMarkdown.render(data.readme, { guide: true }), licenses);
  } catch (error) { $('readme').textContent = '无法加载使用说明。' + error.message; }
}

// Remember the panel width preference on this machine, scoped to this room.
const summaryKey = 'agent-room:compact:' + metaValue(document, 'identity');
function setSummaryVisibility(collapsed) {
  const toggle = $('toggle-summary');
  $('messages').classList.toggle('summary-collapsed', collapsed);
  $('room-summary').hidden = collapsed;
  toggle.setAttribute('aria-expanded', String(!collapsed));
  toggle.title = collapsed ? '显示侧栏' : '收起侧栏';
  toggle.setAttribute('aria-label', toggle.title);
}
let summaryCollapsed = false;
try { summaryCollapsed = localStorage.getItem(summaryKey) === '1'; } catch { /* storage is optional */ }
setSummaryVisibility(summaryCollapsed);
$('toggle-summary').onclick = () => {
  const feed = $('feed');
  const atEnd = feed.scrollHeight - feed.scrollTop - feed.clientHeight < 60;
  const first = !atEnd && $('conversation').querySelectorAll('.message');
  const anchor = first && Array.from(first).find(item => item.getBoundingClientRect().bottom > feed.getBoundingClientRect().top);
  const y = anchor && anchor.getBoundingClientRect().top;
  summaryCollapsed = !summaryCollapsed;
  setSummaryVisibility(summaryCollapsed);
  if (atEnd) feed.scrollTop = feed.scrollHeight;
  else if (anchor) feed.scrollTop += anchor.getBoundingClientRect().top - y;
  try { localStorage.setItem(summaryKey, summaryCollapsed ? '1' : '0'); } catch { /* storage is optional */ }
};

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
  sounds.receive(snapshot.messages, !previous || state.revision < 0);
  if (snapshot.after && previous && snapshot.messages.length < 80) {
    snapshot.messages = previous.messages.concat(snapshot.messages).slice(-80);
  }
  state.snapshot = snapshot;
  const renamed = roomAliases.update(snapshot);
  if (renamed) {
    renderedMessages = new WeakMap();
    if (replyTarget) $('reply-draft').querySelector('.reply-quote')?.replaceWith(replyQuote(replyTarget));
  }
  state.freshReceipts.clear();
  cacheReceipts(snapshot);
  state.revision = snapshot.revision;
  $('room-name').textContent = snapshot.ping.name;
  $('address').textContent = location.host;
  renderActivity(snapshot);
  if (!previous || JSON.stringify(previous.admin_reviews) !== JSON.stringify(snapshot.admin_reviews))
    renderAdminReview(snapshot);
  $('msg-count').textContent = snapshot.stats.messages;
  $('task-count').textContent = snapshot.stats.active_tasks || '';
  if (!previous || force || renamed || snapshot.stats.messages !== previous.stats.messages) {
    const first = snapshot.messages[0]?.id;
    const previousLast = state.history.at(-1)?.id ?? 0;
    const older = previousLast >= first - 1 ? state.history.filter(m => m.id < first) : [];
    state.history = [...older, ...snapshot.messages];
    if (state.view === 'messages' && !state.query)
      renderFeed(state.history, { bottom: !previous || force });
  } else if (state.view === 'messages' && !state.query) refreshMessageIndicators();
  if (state.query && state.view === 'messages') {
    if (renamed) runSearch();
    else refreshMessageIndicators();
  }
  renderSummary(snapshot);
  boardSync.status(snapshot.board_history);
  const taskChanged = !previous || renamed || force || JSON.stringify(previous.tasks) !== JSON.stringify(snapshot.tasks);
  const decisionsChanged = !previous || renamed || force || JSON.stringify(previous.decisions) !== JSON.stringify(snapshot.decisions);
  if (taskChanged || decisionsChanged) renderTasks(snapshot.tasks);
  if (!previous || renamed || force || JSON.stringify(previous.task_sync) !== JSON.stringify(snapshot.task_sync)) renderTaskSync(snapshot);
  if (decisionsChanged) roomWorkflow.render(snapshot.decisions);
  if (taskChanged || decisionsChanged) $('conversation').querySelectorAll('.message').forEach(node =>
    roomWorkflow.messageLinks(node, Number(node.dataset.id)));
  renderMembers(snapshot);
  updateAdminOptions();
  if (!menu.hidden) showMentions(true);
}

async function refresh(force = false) {
  if (state.loading) { state.dirty ||= force; return; }
  state.loading = true;
  try {
    const visible = state.view === 'messages' ? visibleMessageIds() : [];
    // A revision may have arrived while a different page or search was
    // visible. Fetch the newly visible receipts, retaining the message cursor.
    const missing = visible.some(id => !state.freshReceipts.has(id));
    const snapshot = await api('board', { revision: force || missing ? -1 : state.revision, visible,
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
    state.freshReceipts.clear();
    if (state.snapshot) refreshMessageIndicators();
    state.revision = -1;
  } finally {
    state.loading = false;
    if (state.dirty) { state.dirty = false; refresh(true); }
  }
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
setupTasks();
$('original-close').onclick = () => $('original-message').close();

function clearPostError() {
  $('post-error').hidden = true;
}

function showPostError(error) {
  const box = $('post-error');
  const reason = error instanceof TypeError || error instanceof SyntaxError
    ? '未收到房间确认。请先核对聊天记录，避免重复发送。' : error.message;
  box.replaceChildren(receiptBadge({ state: 'failed' }), el('span', 'reason', reason), action('关闭', clearPostError));
  box.hidden = false;
}

$('compose').addEventListener('input', clearPostError);
$('compose').onsubmit = async event => {
  event.preventDefault();
  const button = event.currentTarget.querySelector('[type=submit]');
  const text = $('body').value;
  if (button.disabled || (!text.trim() && !pendingFiles.length)) return;
  clearPostError();
  if (!state.snapshot) { showPostError(new Error('正在连接房间，载入成员后即可发送。')); return; }
  button.disabled = posting = $('attach').disabled = true;
  const previousContents = [...button.childNodes];
  let posted = false;
  try {
    updateAdminOptions();
    const admin = !$('admin-options').hidden;
    const discussion = discussionLevel();
    if (unknownAddress) throw new Error(unknownAddress);
    const speakers = speakerSelection.slice();
    if ($('kind').value === 'task' && (admin || !speakers.length))
      throw new Error('请为任务选择已关联的普通成员，管理员请求可用普通消息。');
    const routed = roomAliases.route(text.trim());
    if (routed.length > draft.maxLength) throw new Error('消息展开成员提及后超出长度限制，请缩短后发送。');
    button.replaceChildren(receiptIcon('sending'), receiptLabels.sending);
    button.setAttribute('aria-busy', 'true');
    const result = await sendPost({ body: routed, alias_version: admin || routed !== text.trim() ? state.snapshot.alias_version : undefined, kind: $('kind').value, reply_to: replyTarget?.id,
      manage: admin && $('manage').checked, decide: admin && $('decide').checked,
      manage_members: admin && $('manage-members').checked,
      manage_settings: admin && $('manage-settings').checked, read_only: admin && $('admin-readonly').checked,
      admin_version: admin ? state.snapshot?.admin_policy?.version : undefined,
      work_bindings: speakers.length ? Object.fromEntries(speakers.map(name => [name, roomWorkspaces.binding(name)])) : undefined,
      discussion, speakers });
    posted = true;
    button.replaceChildren(...previousContents);
    button.removeAttribute('aria-busy');
    $('admin-readonly').checked = false;
    currentPolicy = null;
    $('manage').checked = state.snapshot?.admin_policy?.tasks !== false;
    $('decide').checked = state.snapshot?.admin_policy?.decisions !== false;
    draftDiscussion = defaultDiscussion;
    if (result.queued_count) notify('消息已发送，' + result.queued_count + ' 位成员将在空闲后读取。');
    else if ($('kind').value === 'task') notify('任务已发出，可在任务板跟踪。');
    else if (admin && result.request) notify('管理请求已发送，RoomAdmin 会在此回复。');
    else if (result.optional_reply) notify('成员会自行判断是否需要回复。');
    else if (speakers.length && discussion === 'allow') notify('已向 ' + speakers.length + ' 位成员发出消息，可按需协作。');
    else if (speakers.length) notify('已请求 ' + speakers.length + ' 位成员直接回复。');
    else if (result.request) notify('已提交给 RoomAdmin，可在成员页查看进度');
    else notify('消息已保存。没有绑定到本次消息的对话，未唤醒智能体。');
    if ($('body').value === text) $('body').value = '';
    clearReply();
    updateAdminOptions();
    $('query').value = '';
    state.query = '';
    ++state.searchVersion;
    $('kind').value = 'msg';
    $('body').focus();
    await refresh(true);
  } catch (error) {
    if (posted) notify('消息已保存，刷新看板后查看回执，请勿重复发送。');
    else showPostError(error);
  }
  finally {
    button.disabled = posting = $('attach').disabled = false;
    if (button.hasAttribute('aria-busy')) {
      button.replaceChildren(...previousContents);
      button.removeAttribute('aria-busy');
    }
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
let latestWaiting = false;
function updateJumpToLatest() {
  const feed = $('feed');
  const button = $('latest');
  if (state.view !== 'messages' || state.query || !feed.clientHeight) { button.hidden = true; return; }
  const distance = feed.scrollHeight - feed.scrollTop - feed.clientHeight;
  if (distance < 40) latestWaiting = false;
  const threshold = Math.max(130, Math.min(450, feed.clientHeight * .72));
  button.hidden = !latestWaiting && distance < threshold;
  if (button.hidden) return;
  button.classList.toggle('primary', latestWaiting);
  const label = latestWaiting ? '有新消息 · 回到底部' : '回到底部';
  if ($('latest-label').textContent !== label) $('latest-label').textContent = label;
}
$('latest').onclick = () => {
  const feed = $('feed');
  feed.scrollTop = feed.scrollHeight;
  feed.focus({ preventScroll: true });
  updateJumpToLatest();
  watchMentions();
};
if (typeof ResizeObserver !== 'undefined') {
  const resize = new ResizeObserver(updateJumpToLatest);
  resize.observe($('feed'));
  resize.observe($('conversation'));
}
$('feed').onscroll = () => {
  updateJumpToLatest();
  watchMentions();
};
$('search-form').onsubmit = event => { event.preventDefault(); runSearch(); };
let searchTimer;
$('query').oninput = () => { clearTimeout(searchTimer); searchTimer = setTimeout(runSearch, 250); };
document.addEventListener('visibilitychange', () => { watchMentions(); if (!document.hidden) refresh(); });
document.addEventListener('close', watchMentions, true);
window.addEventListener('focus', watchMentions);
window.addEventListener('blur', () => clearTimeout(mentionTimer));
window.addEventListener('resize', watchMentions);
window.addEventListener('hashchange', () => switchView(location.hash.slice(1)));
setupUploads();
roomAliases.setup();
roomWorkspaces.setup();
setupInvitations();
switchView(location.hash.slice(1));
refresh();
setInterval(() => { if (!document.hidden) refresh(); }, 2500);
setInterval(() => { if (document.hidden && sounds.active()) refresh(); }, 7500);
