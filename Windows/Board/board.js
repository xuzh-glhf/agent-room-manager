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
  history: [], query: '', searchVersion: 0, editing: null,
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
  if (/^roomadmin$/i.test(name)) return { title: 'RoomAdmin', effort: 'Codex · 房间管理' };
  const id = /^([a-z0-9]+(?:[-_.][a-z0-9]+)*)-([a-z][a-z0-9_]*)$/i.exec(name);
  if (!id) return { title: name === 'web' ? '网页用户' : name, effort: '' };
  const cap = word => word.charAt(0).toUpperCase() + word.slice(1);
  const model = id[1].toLowerCase().split('-')
    .map(word => word === 'gpt' ? 'GPT' : cap(word)).join(' ').replace(/^GPT (?=\d)/, 'GPT-');
  return { title: model, effort: cap(id[2].toLowerCase()) };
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
  if (/^roomadmin$/i.test(name)) return el('span', 'avatar admin-avatar', 'R');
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
  return agents;
}

function updateAdminOptions() {
  const active = state.snapshot?.admin?.bound && /(?<![a-z0-9_.-])@roomadmin(?![a-z0-9_-]|\.[a-z0-9_-])/i.test(draft.value);
  $('admin-options').hidden = !active;
  if (!active) $('manage').checked = false;
}

function mentionFragment() {
  if (draft.selectionStart !== draft.selectionEnd) return null;
  const caret = draft.selectionStart;
  const match = /(?<![a-z0-9_.-])[@＠]([a-z0-9_.-]*)$/i.exec(draft.value.slice(0, caret));
  if (!match) return null;
  // Editing an existing mention in the middle must not leave a stale suffix.
  const token = /^[a-z0-9_-]+(?:\.[a-z0-9_-]+)*/i.exec(draft.value.slice(match.index + 1))?.[0];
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
  const matches = agents.filter(a => a.name.toLowerCase().includes(fragment.query));
  const rows = matches.map(({ name }, index) => {
    const row = el('div');
    row.id = 'mention-' + index;
    row.dataset.name = name;
    row.setAttribute('role', 'option');
    row.setAttribute('aria-selected', 'false');
    row.append(avatar(name), member(name));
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
draft.oninput = event => { if (!event.isComposing) showMentions(); };
draft.oncompositionstart = closeMentions;
draft.oncompositionend = () => showMentions();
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

function messageNode(message) {
  const outer = el('article', 'message');
  outer.dataset.id = message.id;
  const content = el('div');
  const meta = el('div', 'meta');
  meta.append(member(message.agent));
  if (kinds[message.kind]) meta.append(el('span', 'tag ' + message.kind, kinds[message.kind]));
  const stamp = el('time', '', time(message.created_at));
  stamp.title = new Date(message.created_at).toLocaleString('zh-CN');
  meta.append(stamp, el('span', '', '#' + message.id));
  if (message.agent !== 'web') {
    meta.append(action('回复', () => {
      const input = $('body');
      input.value = '@' + message.agent + ' ' + input.value;
      updateAdminOptions();
      input.focus();
    }, 'link reply'));
  }
  const paragraph = el('p');
  for (const [i, part] of message.body.split(/(?<![a-zA-Z0-9_.-])(@[a-zA-Z0-9_-]+(?:\.[a-zA-Z0-9_-]+)*)/g).entries()) {
    if (!(i % 2)) { paragraph.append(part); continue; }
    const label = memberLabel(part.slice(1));
    const mention = el('span', 'mention', '@' + label.title);
    mention.title = part + (label.effort ? ' · ' + label.effort : '');
    paragraph.append(mention);
  }
  content.append(meta, paragraph);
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
  const members = snapshot.agents.slice(0, 6).map(agent => {
    const node = el('div', 'mini');
    node.append(avatar(agent.name), member(agent.name), el('small', '', time(agent.last_seen)));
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
    const progress = agent.cursor ? '已读至 #' + agent.cursor : '尚未读取';
    const info = '最近活动 ' + time(agent.last_seen) + (agent.name === 'web' ? '' : ' · ' + progress);
    node.append(avatar(agent.name), member(agent.name), el('small', '', info));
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
  state.snapshot = snapshot;
  state.revision = snapshot.revision;
  $('room-name').textContent = snapshot.ping.name;
  $('address').textContent = location.host;
  document.title = snapshot.ping.name + ' · Agent Room';
  $('msg-count').textContent = snapshot.stats.messages;
  $('task-count').textContent = snapshot.stats.active_tasks || '';
  if (!previous || force || snapshot.stats.messages !== previous.stats.messages) {
    const first = snapshot.messages[0]?.id;
    const previousLast = state.history.at(-1)?.id ?? 0;
    const older = previousLast >= first - 1 ? state.history.filter(m => m.id < first) : [];
    state.history = [...older, ...snapshot.messages];
    if (state.view === 'messages' && !state.query)
      renderFeed(state.history, { bottom: !previous || force });
  }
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
    const snapshot = await api('board', { revision: force ? -1 : state.revision });
    if (snapshot.ping) render(snapshot, force);
    $('connection').textContent = '运行中';
    $('connection').classList.add('live');
    $('offline').hidden = true;
  } catch (error) {
    $('connection').textContent = '连接断开';
    $('connection').classList.remove('live');
    $('offline').textContent = error instanceof TypeError ? '无法连接房间。请确认房间已启动，或从管理器重新打开看板。' : error.message;
    $('offline').hidden = false;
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
    if (version === state.searchVersion) renderFeed(results.messages, { search: true });
  } catch (error) { notify(error.message); }
}

for (const button of nav) button.onclick = () => switchView(button.dataset.view);
for (const button of document.querySelectorAll('[data-go]')) button.onclick = () => switchView(button.dataset.go);
$('new-task').onclick = () => edit('task');
$('new-decision').onclick = () => edit('decision');
$('cancel').onclick = () => $('editor').close();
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
  if (button.disabled || !text.trim()) return;
  button.disabled = true;
  try {
    const result = await api('post', { body: text.trim(), kind: $('kind').value,
      manage: !$('admin-options').hidden && $('manage').checked });
    $('manage').checked = false;
    if (result.request) notify('已提交给 RoomAdmin，可在成员页查看进度');
    if ($('body').value === text) $('body').value = '';
    updateAdminOptions();
    $('query').value = '';
    state.query = '';
    ++state.searchVersion;
    $('kind').value = 'msg';
    $('body').focus();
    await refresh(true);
  } catch (error) { notify(error.message); }
  finally { button.disabled = false; }
};

draft.onkeydown = event => {
  if (event.isComposing || event.keyCode === 229) return;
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
  if ((event.ctrlKey || event.metaKey) && event.key === 'Enter') {
    event.preventDefault();
    closeMentions();
    $('compose').requestSubmit();
  }
};
$('older').onclick = async () => {
  const before = state.history[0]?.id;
  if (!before) return;
  $('older').disabled = true;
  try {
    const data = await api('tail', { limit: 80, before });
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
setupInvitations();
switchView(location.hash.slice(1));
refresh();
setInterval(() => { if (!document.hidden) refresh(); }, 2500);
