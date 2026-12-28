'use strict';

const $ = id => document.getElementById(id);
const metaValue = (page, name) => page.querySelector('meta[name="room-' + name + '"]')?.content || '';
let session = metaValue(document, 'session');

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
  if (memberDraft) { clearTimeout(memberDraft.timer); memberDraft = null; }
  hideQuota();
  if ($('invitation').open) notify('连接已恢复。请重新打开邀请，核对最新对话。');
  if (state.view === 'guide') loadGuide();
  return true;
}

async function api(op, data = {}, reconnect = true) {
  const response = await fetch('/api', {
    method: 'POST',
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

let memberDraft = null;
function previewNewMembers(preview, result) {
  const groups = new Map();
  for (const member of result.new_members) {
    if (!groups.has(member.duty)) groups.set(member.duty, []);
    groups.get(member.duty).push(member.title + (member.auto ? '（Auto）' : ''));
  }
  const origin = result.original ? ' · 沿用你的消息 #' + result.original : '';
  const list = el('span', 'new-invites');
  list.append(el('strong', '', '新建并邀请 ' + result.new_members.length + ' 位成员' + origin));
  for (const [duty, names] of groups) {
    const row = el('span', 'new-invite-group');
    row.append(el('span', 'new-invite-names', names.join('、')));
    if (duty) row.append(el('span', '', duty));
    list.append(row);
  }
  if (result.common_duty) list.append(el('span', '', result.common_duty));
  list.append(el('span', 'invite-onboarding', '入房后问候并对齐分工，项目任务另行派发。'));
  preview.replaceChildren(list);
}

function resolveMembers(entry) {
  if (entry.promise) return entry.promise;
  clearTimeout(entry.timer);
  entry.promise = api('admin.plan', { body: roomAliases.route(entry.body), reply_to: entry.parent, refresh: entry.refresh,
    choice: entry.choice?.id, workspace: entry.choice?.workspace, client: entry.choice?.client })
    .catch(error => ({ hint: error.message, error: true }))
    .then(result => {
      if (memberDraft !== entry) return null;
      entry.plan = result.plan || '';
      entry.confirm = !!result.confirm;
      entry.choices = result.choices || [];
      entry.hint = result.hint || '';
      entry.blocked = result.blocked || (result.error && /邀请|拉(?!取)|招募|新建.*(?:成员|智能体|模型)|\binvite\b/i.test(entry.body));
      $('allow-members').hidden = !entry.plan;
      $('manage-members').checked = !entry.confirm;
      $('plan-action').textContent = entry.confirm ? '确认执行变更' : result.new_members?.length ? '发送时邀请' : '按清单执行';
      $('member-plan').classList.toggle('issue', !entry.plan || entry.confirm);
      const preview = $('member-preview');
      preview.replaceChildren(el('span', '', result.summary || entry.hint || '未匹配到管理操作。'));
      if (result.new_members?.length) {
        previewNewMembers(preview, result);
      } else if (entry.choices.length) {
        const list = el('div', 'candidate-list');
        for (const choice of entry.choices) list.append(action(choice.label, () => {
          if (entry !== memberDraft) return;
          const next = memberDraft = { body: entry.body, parent: entry.parent, choice, created: Date.now() };
          preview.textContent = '正在核对选中的对话…';
          resolveMembers(next);
        }, 'candidate'));
        preview.append(list);
      } else if (entry.blocked) {
        const retry = action('重新核对', () => {
          if (entry !== memberDraft) return;
          const next = memberDraft = { body: entry.body, parent: entry.parent, choice: entry.choice, refresh: true, created: Date.now() };
          preview.textContent = '正在重新核对…';
          resolveMembers(next);
        });
        preview.append(retry, action('改为仅提问', () => {
          if (entry !== memberDraft) return;
          entry.blocked = false;
          entry.hint = '用户选择仅提问，不发起邀请。';
          preview.replaceChildren(el('span', '', '本次仅向管理员提问，不发起邀请。'), retry);
          draft.focus();
        }));
      } else if (!entry.plan) preview.append(el('span', '', ' 发送后只向管理员提问。'));
      return entry.plan;
    });
  return entry.promise;
}

function previewMembers(active) {
  const body = draft.value.trim();
  const parent = replyTarget?.id || 0;
  const resolved = roomAliases.route(body);
  const subject = resolved.replace(/(?:新建|创建|添加|新增|删除|移除)\s*(?:一个|一项|一条)?\s*(?:任务|决策)/g, '');
  const continuation = /(?:^|[@＠]roomadmin\s*)[，,：:\s]*(?:确认|确定|没错|就是|是的|对(?:[，,。！!\s]|$)|(?:本机|本地|远程|另一个|那个)?(?:项目|工作区|对话)|链接|编号|id\b|选择|选第|用第|没有\s*id|我没.{0,3}id|是[「“"])/i.test(resolved);
  if (!active || (!continuation && !/移除|移出|踢|删除|请出|移走|邀请|新建|创建|招募|添加|新增|拉(?!取)|叫|喊|请来|请进|进群|进来|加入|入群|接入|加上|派给|派发|分配给|交给|指派|转交给|让.+(?:执行|处理|接手)|[找加](?=\s*(?:一个|一名|一位|个|位|[a-z0-9]))|\b(?:remove|kick|invite|add|bring|assign|dispatch)\b/i.test(subject))) {
    if (memberDraft) clearTimeout(memberDraft.timer);
    memberDraft = null;
    $('member-plan').hidden = true;
    $('manage-members').checked = true;
    return;
  }
  if (memberDraft?.body === body && memberDraft.parent === parent && Date.now() - memberDraft.created < 540000) return;
  if (memberDraft) clearTimeout(memberDraft.timer);
  $('member-plan').hidden = false;
  $('member-plan').classList.toggle('issue', false);
  $('allow-members').hidden = true;
  $('member-preview').textContent = '正在核对管理权限和目标…';
  const entry = memberDraft = { body, parent, created: Date.now() };
  entry.timer = setTimeout(() => resolveMembers(entry), 450);
}

async function membershipForSend(body) {
  const entry = memberDraft;
  if (!entry) return '';
  const key = await resolveMembers(entry);
  if (entry !== memberDraft || entry.body !== body || entry.parent !== (replyTarget?.id || 0))
    throw new Error('请核对最新的管理操作清单。');
  if (entry.blocked) throw new Error('邀请未提交。' + entry.hint);
  if (entry.choices?.length) throw new Error('请点选一个匹配的对话后再发送。');
  if (entry.confirm && !$('manage-members').checked) throw new Error('请核对并勾选确认，再发送这项变更。');
  return $('manage-members').checked ? key : '';
}

// Local account data is never posted to the room, persisted in its
// history, or mixed into a model prompt. Only short, explicit usage
// questions get the shortcut, and the user can always choose normal delivery.
let usageVersion = 0, normalDraft = '';
function quotaIntent() {
  const raw = roomAliases.route(draft.value.trim());
  if (!raw || raw.length > 90 || draft.value.trim() === normalDraft || pendingFiles.length ||
      !['msg', 'question'].includes($('kind').value)) return '';
  const text = raw.replace(/[@＠](?:所有人|全员|所有智能体|[a-z0-9_.-]+)/gi, '').replace(/[\s，,。！？?!、：:]/g, '').toLowerCase();
  const command = /^\/(?:quota|usage|status)$/.test(text);
  if (!command) {
    if (!/(?:余额|额度|配额|用量|限额|积分|quota|usage)/.test(text)) return '';
    // Match only whole usage questions. Unknown words (such as “实现” or
    // “修复”) keep the entire instruction on its original delivery route.
    const left = text
      .replace(/你们好|你好|大家好|我问的是|帮我|看一下|查一下|查询|查看|查查|看看|能不能|可以|请问|告诉我|请|各自|分别|你们|我们|我|你|大家/g, '')
      .replace(/antigravity|gemini|codex|gpt|本机|登录|模型|账户|账号|套餐|本周|今天|本月|当前|现在|目前|可用|剩余|剩下|余额|额度|配额|用量|限额|积分|quota|usage/g, '')
      .replace(/什么时候重置|重置时间|怎么样|还能用|还剩下|多少次|多少|情况|如何|还|剩|有|是|的|和|呢|吗|了/g, '');
    if (left) return '';
  }
  const targets = (state.snapshot?.speakers || []).filter(s => raw.toLowerCase().includes('@' + s.name.toLowerCase()) ||
    raw.toLowerCase().includes('＠' + s.name.toLowerCase()));
  if (!targets.length && replyTarget) {
    const actor = state.snapshot?.speakers?.find(s => s.name === replyTarget.agent);
    if (actor) targets.push(actor);
  }
  const providers = new Set(targets.map(s => s.client));
  if (/(codex|gpt)/i.test(text)) providers.add('codex');
  if (/(gemini|antigravity)/i.test(text)) providers.add('antigravity');
  if (/[@＠](?:所有人|全员|所有智能体|all|agents)/i.test(raw)) return 'all';
  return providers.size === 1 ? [...providers][0] : 'all';
}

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
$('quota-normal').onclick = () => {
  normalDraft = draft.value.trim();
  updateAdminOptions();
  draft.focus();
};
$('kind').addEventListener('change', updateAdminOptions);
draft.addEventListener('input', () => { if (normalDraft !== draft.value.trim()) normalDraft = ''; });

let currentPolicy = null;
function updateAdminOptions() {
  // An automatically inserted admin mention should not hijack a quote
  // forwarded to an ordinary member. Keep any mentions the user typed.
  if (replyPrefix && roomAliases.route(replyPrefix) === '@RoomAdmin ' && draft.value.startsWith(replyPrefix) &&
      !/任务\s*[#＃]?\s*\d+|派给|派发|分配给|指派|移除|踢出|邀请|拉入|接入|更新决策/i.test(draft.value) &&
      Array.from(roomAliases.route(draft.value.slice(replyPrefix.length)).matchAll(/(?<![a-z0-9_.-])[@＠](所有人|全员|所有智能体|[a-z0-9_-]+(?:\.[a-z0-9_-]+)*)/gi))
        .some(m => mentionable().some(a => a.name !== 'RoomAdmin' && a.name.toLowerCase() === m[1].toLowerCase()))) {
    const pos = draft.selectionStart - replyPrefix.length, end = draft.selectionEnd - replyPrefix.length;
    draft.value = draft.value.slice(replyPrefix.length);
    draft.setSelectionRange(Math.max(0, pos), Math.max(0, end));
    replyPrefix = '';
  }
  const query = quotaIntent();
  $('quota-mode').hidden = !query;
  const active = !query && !!state.snapshot?.admin?.bound && /(?<![a-z0-9_.-])[@＠]roomadmin(?![a-z0-9_-]|\.[a-z0-9_-])/i.test(roomAliases.route(draft.value));
  $('admin-options').hidden = !active;
  const policy = state.snapshot?.admin_policy;
  if (currentPolicy !== policy?.version) {
    currentPolicy = policy?.version;
    if (memberDraft) clearTimeout(memberDraft.timer);
    memberDraft = null;
    $('manage').checked = policy?.tasks !== false;
    $('decide').checked = policy?.decisions !== false;
  }
  for (const [key, enabled] of [['manage', policy?.tasks], ['decide', policy?.decisions]]) {
    $(key).disabled = enabled === false;
    if (!active || !enabled) $(key).checked = enabled !== false;
  }
  previewMembers(active);
  updateDiscussion(active);
  if (query) $('discussion-options').hidden = true;
}

let speakerSelection = [];
let unknownAddress = '';
// The choice belongs to the current draft. Editing a mention can briefly
// leave only one recipient. Keep the choice until the draft is sent or cleared.
const defaultDiscussion = 'light';
let draftDiscussion = defaultDiscussion;
function discussionLevel() {
  const level = $('discussion-level');
  return level.disabled || !level.value ? 'none' : level.value;
}

function updateDiscussion(admin) {
  const routed = roomAliases.route(draft.value);
  const mentions = Array.from(routed.matchAll(/(?<![a-z0-9_.-])[@＠](所有智能体|所有人|全员|[a-z0-9_-]+(?:\.[a-z0-9_-]+)*)/gi), m => m[1].toLowerCase());
  // Unknown non-ASCII names used to look like unaddressed broadcasts.
  unknownAddress = !mentions.length && /^\s*[@＠](?![a-z0-9_-]|我(?:\s|[，。]|$)|用户(?:\s|[，。]|$))[\p{L}\p{Nd}]/iu.test(routed)
    ? '没有找到这个别名，请从 @ 列表选择成员。' : '';
  if (!mentions.length && replyTarget && replyTarget.agent !== 'web') mentions.push(replyTarget.agent.toLowerCase());
  const optional = $('kind').value === 'msg' && !mentions.length;
  const group = !mentions.length || mentions.some(name => ['所有人', '全员', '所有智能体', 'all', 'agents'].includes(name));
  const matches = s => group || mentions.includes(s.name.toLowerCase());
  const available = state.snapshot?.speakers || [];
  const selected = admin || unknownAddress ? [] : available.filter(matches);
  const parent = !admin && replyTarget && available.find(s => s.name === replyTarget.agent);
  const crossReply = !!parent && selected.some(s => s !== parent) && mentions.length > 0;
  const addParent = crossReply && !selected.includes(parent);
  const participants = addParent ? [parent, ...selected] : selected;
  const busy = state.snapshot?.requests?.some(job => !job.ended && job.category === 'discussion' &&
    selected.some(s => s.name === job.profile));
  const options = $('discussion-options');
  const level = $('discussion-level');
  const empty = !draft.value.trim() && !pendingFiles.length;
  options.hidden = admin || empty;
  if (empty && !replyTarget) draftDiscussion = defaultDiscussion;
  level.disabled = participants.length < 2;
  level.value = level.disabled ? 'none' : draftDiscussion;
  const roster = selected.map(s => s.name);
  const intensity = discussionLevel();
  const discuss = intensity !== 'none';
  const active = discuss ? participants : selected;
  speakerSelection = active.map(s => s.name);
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
      (discuss ? (addParent ? '。随后与 ' + activityName(parent.name) : optional ? '。至少两位回复后，可继续' : '。随后由成员') +
        (intensity === 'light' ? ' 核对分歧' : ' 深入讨论') + '，自行决定何时收尾。' :
        roster.length > 1 ? '，不互相接话。' : '。') +
      (unbound.length ? '另有 ' + unbound.length + ' 位未绑定，无法自动回复。' : '') +
      (disconnected ? 'Antigravity 成员需等监听器恢复。' : '');
    if (active.some(s => s.bridge && !s.bridge_online)) detail.textContent += '远程 Codex 成员正在等待监听器重连。';
    if (active.some(s => s.remote) && (pendingFiles.length || replyTarget?.attachments?.length))
      detail.textContent += '远程项目只会收到附件文件名，请另行共享文件。';
    if (optional && !discuss) detail.textContent += '需要明确答复时请 @ 成员或选择「派发任务」。';
    else if (!discuss && roster.length > 1) detail.textContent += '需要分工时请写明各自的任务。';
  }
  const budget = roster.length + (intensity === 'light' ? 2 : intensity === 'deep' ? 10 : 0) * active.length;
  detail.title = detail.textContent + (budget ? '本条最多调用模型 ' + budget + ' 次。' : '');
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

function renderActivity(snapshot) {
  const signals = (snapshot.activity || []).slice();
  for (const job of snapshot.requests || []) {
    if (job.category === 'connector' && snapshot.admin?.ag_ready && snapshot.admin?.ag_progress) continue;
    if (job.category === 'invite' && snapshot.requests.some(later => later.id > job.id &&
        later.category === 'invite' && later.profile === job.profile && later.stage === 'joined')) continue;
    if (job.stage === 'failed' && ['invite', 'discussion', 'connector'].includes(job.category) &&
        Date.now() - job.updated_at < 900000 && !dismissed.has(job.id))
      signals.push({ name: job.category === 'connector' ? 'AntigravityRoomAdmin' : job.profile, state: 'failed', job: job.id, detail: job.detail });
  }
  const mention = snapshot.messages.slice().reverse().find(m => m.agent !== 'web' && m.id > seenMention &&
    /(?<![a-z0-9_.-])[@＠](?:所有人|全员|(?:all|web)(?![a-z0-9_-]|\.[a-z0-9_-]))/i.test(m.body));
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
    const key = roomAliases.version + JSON.stringify(items);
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
      delayed: signal.client === 'Codex' ? '仍在等 Codex 接收。请打开原会话查看队列，无需重发。' :
        '仍在等 ' + place + ' 接收，请查看连接或原会话，无需重发。',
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
    if (signal.detail) {
      const detail = el('small', 'live-detail', signal.detail);
      detail.title = signal.detail;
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

const receiptLabels = { failed: '发送失败', sending: '发送中', sent: '发送成功', read: '已读', thinking: '思考中' };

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
    const status = item.state === 'thinking' && !state.freshReceipts.has(id) ? 'read' : item.state;
    const activity = item.activity || (!item.read_at &&
      state.snapshot.activity?.find(a => a.source === id && a.name === item.reader)?.state);
    const hint = status === 'thinking' ? '' : item.skipped ? '无需回复' : item.synchronized ? '已同步' :
      item.stage === 'cancelled' ? '已取消' : item.stage === 'failed' && status === 'read' ? '处理未完成' :
      item.stage === 'talk_queued' || item.stage === 'queued' ? '排队中' :
      ['offline', 'approval', 'input', 'upgrade', 'delayed'].includes(activity) ? activityLabels[activity] :
      item.stage === 'talk_ready' || item.stage === 'forwarded' ? '等待连接' : '';
    return { ...item, state: status, hint };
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
  if (title) badge.append(el('span', 'receipt-member', title));
  const mark = el('span', 'receipt-mark');
  mark.append(receiptIcon(row.state), receiptLabels[row.state]);
  badge.append(mark);
  if (!title && row.hint) badge.append(el('span', 'receipt-hint', '· ' + row.hint));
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
      summary.append(receiptBadge({ state }, group.length + ' 人'));
    }
  }

  const list = details.querySelector('.reader-list');
  list.replaceChildren();
  for (const row of rows) {
    const line = el('div', 'reader-group');
    const header = el('div', 'reader-head');
    header.append(el('strong', '', activityName(row.reader)), receiptBadge(row));
    if (row.response_id) header.append(action('查看回复 #' + row.response_id, () => showOriginal(row.response_id)));
    line.append(header);
    const milestones = [['提交', submitted], [receiptLabels.sent, row.sent_at], [receiptLabels.read, row.read_at],
      [row.stage === 'cancelled' ? '取消' : row.state === 'failed' ? '发送失败' : '处理中断', row.stopped_at]];
    line.append(el('div', 'receipt-times', milestones.filter(([, at]) => at)
      .map(([label, at]) => label + ' ' + receiptTime(at)).join('  ·  ')));
    if (row.detail && !row.response_id) line.append(el('div', 'receipt-note', row.detail));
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
    if (signal && author.dataset.state !== signal.state) {
      author.dataset.state = signal.state;
      author.replaceChildren(activityBadge(signal.state));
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
let replyPrefix = '';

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
    const prefix = '@' + (roomAliases.get('RoomAdmin') || 'RoomAdmin') + ' ';
    if (['RoomAdmin', 'AntigravityRoomAdmin'].includes(message.agent) &&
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
    $('latest').hidden = true;
  } else $('latest').hidden = false;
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
  if (snapshot.after && previous && snapshot.messages.length < 80) {
    snapshot.messages = previous.messages.concat(snapshot.messages).slice(-80);
  }
  state.snapshot = snapshot;
  const renamed = roomAliases.update(snapshot);
  if (renamed) {
    renderedMessages = new WeakMap();
    if (memberDraft) clearTimeout(memberDraft.timer);
    memberDraft = null;
    if (replyTarget) $('reply-draft').querySelector('.reply-quote')?.replaceWith(replyQuote(replyTarget));
  }
  state.freshReceipts.clear();
  cacheReceipts(snapshot);
  state.revision = snapshot.revision;
  $('room-name').textContent = snapshot.ping.name;
  $('address').textContent = location.host;
  renderActivity(snapshot);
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
  const taskChanged = !previous || renamed || force || JSON.stringify(previous.tasks) !== JSON.stringify(snapshot.tasks);
  const decisionsChanged = !previous || renamed || force || JSON.stringify(previous.decisions) !== JSON.stringify(snapshot.decisions);
  if (taskChanged) renderTasks(snapshot.tasks);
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
    const local = quotaIntent();
    if (local) {
      draft.value = '';
      clearReply();
      updateAdminOptions();
      showQuota(local);
      draft.focus();
      return;
    }
    normalDraft = '';
    const admin = !$('admin-options').hidden;
    const discussion = discussionLevel();
    if (unknownAddress) throw new Error(unknownAddress);
    const speakers = speakerSelection.slice();
    if ($('kind').value === 'task' && (admin || !speakers.length))
      throw new Error('请为任务选择已关联的普通成员，管理员请求可用普通消息。');
    const aliasVersion = roomAliases.version;
    const plan = admin ? await membershipForSend(text.trim()) : '';
    if (aliasVersion !== roomAliases.version) throw new Error('成员或别名已经变化，请核对收件人后再发送。');
    if (draft.value !== text) throw new Error('消息已修改，请确认后重新发送。');
    const routed = roomAliases.route(text.trim());
    if (routed.length > draft.maxLength) throw new Error('消息展开成员提及后超出长度限制，请缩短后发送。');
    button.replaceChildren(receiptIcon('sending'), receiptLabels.sending);
    button.setAttribute('aria-busy', 'true');
    const result = await sendPost({ body: routed, alias_version: routed !== text.trim() ? state.snapshot.alias_version : undefined, kind: $('kind').value, reply_to: replyTarget?.id,
      manage: admin && $('manage').checked, decide: admin && $('decide').checked, member_plan: memberDraft ? plan : undefined,
      confirm_change: !!plan && memberDraft?.confirm === true && $('manage-members').checked,
      plan_hint: admin && !plan && memberDraft ? memberDraft.hint || '用户未选择执行变更。' : '',
      work_bindings: speakers.length ? Object.fromEntries(speakers.map(name => [name, roomWorkspaces.binding(name)])) : undefined,
      discussion, speakers });
    posted = true;
    button.replaceChildren(...previousContents);
    button.removeAttribute('aria-busy');
    $('manage').checked = state.snapshot?.admin_policy?.tasks !== false;
    $('decide').checked = state.snapshot?.admin_policy?.decisions !== false;
    draftDiscussion = defaultDiscussion;
    if (result.queued_count) notify(result.queued_count + ' 位成员正在排队，空闲后自动发送。');
    else if ($('kind').value === 'task') notify('已派发到原会话，可在任务板跟踪。');
    else if (result.request?.category === 'members') notify('清单已提交给 RoomAdmin，处理结果会回复到这条消息。');
    else if (result.optional_reply) notify('成员会自行判断是否需要回复。');
    else if (discussion !== 'none') notify('成员先各自回答，再自行讨论。');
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
    if (memberDraft && !memberDraft.choices?.length && !memberDraft.confirm) { clearTimeout(memberDraft.timer); memberDraft = null; updateAdminOptions(); }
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
roomAliases.setup();
roomWorkspaces.setup();
setupInvitations();
switchView(location.hash.slice(1));
refresh();
setInterval(() => { if (!document.hidden) refresh(); }, 2500);
