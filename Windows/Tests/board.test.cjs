// Dependency-free checks of the invitation form and @ picker event handlers.
// Run with node --test Windows/Tests/board.test.cjs. No browser or network.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const vm = require('node:vm');
const source = file => readFileSync(join(__dirname, '..', 'Board', file), 'utf8');
const memberId = 'a88cbd25-9c55-49d4-b10e-20ded3e1a922';

function fixture(manual = false) {
  const doc = {};
  class Element {
    constructor(tag, value = '') {
      this.tag = tag;
      this.children = [];
      this.dataset = {};
      this.value = value;
      this.classList = { add() {}, remove() {}, toggle() {} };
      this.maxLength = 8000;
    }
    append(...children) { this.children.push(...children); }
    replaceChildren(...children) {
      this.children = children;
      if (this.tag === 'select') this.value = children[0]?.value || '';
    }
    reset() {}
    querySelectorAll() { return this.children; }
    setAttribute(k, v) { this[k] = v; }
    removeAttribute(k) { delete this[k]; }
    showModal() { this.open = true; }
    close() { this.open = false; this.onclose?.(); }
    addEventListener(k, fn) { this['on' + k] = fn; }
    focus() { doc.activeElement = this; }
    setRangeText(v, a, b) { this.value = this.value.slice(0, a) + v + this.value.slice(b); }
    scrollIntoView() {}
    get options() { return this.children; }
    get childElementCount() { return this.children.length; }
  }
  const nodes = {};
  for (const match of source('board.html').matchAll(/<([a-z0-9]+)[^>]*\bid="([^"]+)"[^>]*>/gi))
    nodes[match[2]] = new Element(match[1]);
  nodes['invite-client'].value = 'codex';
  nodes.kind.value = 'msg';
  nodes['invite-review'].value = 'auto';
  const modes = [new Element('button', 'new'), new Element('button', 'existing')];
  nodes['invite-modes'].append(...modes);
  Object.assign(doc, {
    getElementById: id => nodes[id],
    createElement: tag => new Element(tag),
    querySelector: () => ({ content: 'test' }),
    querySelectorAll: () => [],
    addEventListener() {},
  });
  const catalog = {
    session: 'unit', manual, error: '',
    codex: [{ model: 'gpt-6.3-astra', efforts: ['high', 'ultra'] }],
    antigravity: [{ model: 'gemini-helium', efforts: ['medium', 'high'] }],
    codex_threads: [{ id: memberId, title: 'Review', profile: 'gpt-6.3-astra-ultra' }],
    antigravity_threads: [],
  };
  const calls = [];
  const globals = {
    document: doc, Option: Element, window: { addEventListener() {} },
    setInterval() {}, setTimeout() {}, clearTimeout() {},
    fetch: async (path, opts) => {
      const args = JSON.parse(opts.body);
      calls.push(args);
      return { json: async () => ({ ok: true, ...(args.op === 'invite.catalog' ? catalog :
        { request: { id: 1, manual, prompt: '只读提示' } }) }) };
    },
  };
  // The production bundle is a single script, as served by Board.cs.
  const bundle = ['files.js', 'markdown.js', 'aliases.js', 'workflow.js', 'tasks.js', 'board-sync.js', 'workspaces.js', 'sound.js', 'board.js', 'invite.js']
    .map(source).join('\n');
  const context = vm.createContext(globals);
  new vm.Script(bundle.replace('switchView(location.hash.slice(1));\nrefresh();', '') +
    '\nstate.snapshot={agents:[],admin:{bound:true,delegate:true,ag_online:true}};').runInContext(context);
  return { nodes, modes, calls, context };
}

test('new invite uses selected model, effort and note', async () => {
  const { nodes: n, calls } = fixture();
  await n.invite.onclick();
  assert.equal(n['invite-effort'].value, 'high');
  n['invite-effort'].value = 'ultra';
  n['invite-effort'].onchange();
  n['invite-note'].value = '  测试  ';
  await n['invite-form'].onsubmit({ preventDefault() {} });
  assert.deepEqual(calls.find(c => c.op === 'invite.add'), { mode: 'new', client: 'codex', target: '',
    model: 'gpt-6.3-astra', effort: 'ultra', note: '测试', session: 'unit', op: 'invite.add' });
});

test('existing profiles lock, switching clients clears the previous window', async () => {
  const { nodes: n, modes, calls } = fixture();
  await n.invite.onclick();
  await modes[1].onclick();
  assert.equal(n['invite-confirm'].disabled, true);
  n['invite-thread'].value = memberId;
  n['invite-thread'].onchange();
  assert.equal(n['invite-model'].disabled, true);
  assert.equal(n['invite-effort'].disabled, true);
  assert.equal(n['invite-effort'].value, 'ultra');
  assert.equal(n['invite-confirm'].disabled, false);
  n['invite-client'].value = 'antigravity';
  n['invite-client'].onchange();
  assert.equal(n['invite-model'].disabled, false);
  assert.equal(n['invite-confirm'].disabled, true);
  n['invite-uuid'].value = 'http://127.0.0.1:5000/c/' + memberId + '?project=example';
  n['invite-uuid'].oninput();
  assert.equal(n['invite-confirm'].disabled, false);
  await n['invite-form'].onsubmit({ preventDefault() {} });
  const input = calls.find(c => c.op === 'invite.add');
  assert.equal(input.client, 'antigravity');
  assert.equal(input.mode, 'existing');
  assert.equal(input.target, memberId);
  assert.equal(input.model, 'gemini-helium');
});

test('unbound room offers copyable invitation without claiming anyone joined', async () => {
  const { nodes: n } = fixture(true);
  await n.invite.onclick();
  assert.equal(n['invite-confirm'].textContent, '生成邀请提示');
  await n['invite-form'].onsubmit({ preventDefault() {} });
  assert.equal(n['manual-invite'].hidden, false);
  assert.equal(n['manual-text'].value, '只读提示');
  assert.equal(n.invitation.open, true);
});

test('RoomAdmin is selectable, write permission is optional and resets on removal', () => {
  const { nodes: n } = fixture();
  n.body.value = '你好 @roo';
  n.body.selectionStart = n.body.selectionEnd = n.body.value.length;
  n.body.focus();
  n.body.oninput({});
  const row = n['mention-list'].children[0];
  assert.equal(row.dataset.name, 'RoomAdmin');
  row.onclick();
  assert.equal(n.body.value, '你好 @RoomAdmin ');
  assert.equal(n['admin-options'].hidden, false);
  assert.equal(n.manage.checked, true);
  n.manage.checked = false;
  n.body.value = 'abc@RoomAdmin @RoomAdmin.ext';
  n.body.oninput({});
  assert.equal(n['admin-options'].hidden, true);
  assert.equal(n.manage.checked, true);
});

test('editing a free-form admin request or quota question does not interpret or send it', () => {
  const { nodes: n, context, calls } = fixture();
  vm.runInContext("state.snapshot.speakers=[{name:'gemini-4-carbon-high',client:'antigravity'}]", context);
  for (const body of [
    '我的账号余额',
    '@所有智能体 还剩多少额度？',
    '@RoomAdmin 拉一个 Gemini Neon high 进来，别称氖猫思考，分工等我发工作目标再定',
    '@RoomAdmin 只是举个例子，不要拉人',
  ]) {
    n.body.value = body;
    n.body.oninput({});
    assert.equal(n.body.value, body);
    assert.equal(n['admin-options'].hidden, !body.startsWith('@RoomAdmin'));
  }
  assert.equal(calls.length, 0);
});

test('only the named agent gets a quoted assignment, with peer questions on by default', () => {
  const { nodes: n, context } = fixture();
  vm.runInContext("state.snapshot.speakers=[{name:'a-high',client:'codex'}," +
    "{name:'b-medium',client:'antigravity'}];replyTarget={agent:'a-high',id:8};", context);
  n.body.value = '@b-medium 按这条消息排查';
  n.body.oninput({});
  assert.equal(n['discussion-level'].value, 'allow');
  assert.equal(vm.runInContext('speakerSelection.join(",")', context), 'b-medium');
  n['discussion-level'].value = 'none';
  n['discussion-level'].onchange();
  assert.equal(vm.runInContext('speakerSelection.join(",")', context), 'b-medium');
});

test('a session restart retries only the board read and never replays a post', async () => {
  const { context, nodes } = fixture();
  nodes.body.value = '未发送的草稿';
  const ops = [];
  context.DOMParser = class {
    parseFromString() {
      return { querySelector: k => ({ content: k.includes('session') ? 'a'.repeat(64) : 'test' }) };
    }
  };
  context.fetch = async (url, options) => {
    if (url === '/') {
      ops.push('page');
      return { ok: true, text: async () => '' };
    }
    const { op } = JSON.parse(options.body);
    ops.push(op);
    const ok = op === 'board' && options.headers['X-Room-Session'] === 'a'.repeat(64);
    return { status: ok ? 200 : 403, json: async () => ({ ok, error: 'expired' }) };
  };
  await assert.rejects(vm.runInContext("api('post')", context), /expired/);
  await vm.runInContext("api('board')", context);
  assert.deepEqual(ops, ['post', 'board', 'page', 'board']);
  assert.equal(nodes.body.value, '未发送的草稿');
});

test('stored messages are unread while queued, even when that reader is thinking elsewhere', () => {
  const { context } = fixture();
  vm.runInContext(`
    state.snapshot.activity = [{ source: 5, name: 'peer', state: 'thinking' }];
    state.progress.set(6, [{ reader: 'peer', state: 'sent', stage: 'talk_queued' }]);
    state.progress.set(7, [{ reader: 'peer', state: 'sent', stage: 'talk_busy' }]);
    state.progress.set(5, [{ reader: 'peer', state: 'thinking', read_at: 99 }]);
    state.freshReceipts.add(5);
  `, context);
  const row = id => vm.runInContext("receiptRows(" + id + ", 'writer')[0]", context);
  assert.equal(row(5).state, 'thinking');
  assert.equal(row(7).state, 'sent');
  assert.equal(row(7).hint, '排队中');
  assert.equal(row(6).state, 'sent');
  assert.equal(row(6).hint, '排队中');
  assert.equal(vm.runInContext('receiptLabels.sent', context), '未读');
  vm.runInContext('state.freshReceipts.clear()', context);
  assert.equal(row(5).state, 'read');
});

test('terminal pickup failures and cancellations are distinct from queued messages and later context reads', () => {
  const { context } = fixture();
  const row = values => {
    context.entry = { reader: 'reviewer', state: 'sent', stage: 'failed', stopped_at: 80, ...values };
    return vm.runInContext('state.progress.set(88, [entry]); receiptRows(88, "author")[0]', context);
  };
  assert.equal(row({}).state, 'undelivered');
  assert.equal(row({ delivered_at: 42 }).state, 'unconfirmed');
  assert.equal(row({ stage: 'cancelled' }).state, 'cancelled');
  assert.equal(row({ state: 'read', read_at: 41 }).hint, '处理未完成');
  const later = row({ state: 'read', read_at: 96 });
  assert.equal(later.state, 'read');
  assert.equal(later.hint, '后续已读');
  assert.equal(later.response_id, undefined);
  assert.equal(row({ state: 'read', skipped: true }).state, 'read');
  assert.equal(row({ state: 'read', synchronized: true }).state, 'read');
  assert.equal(row({ stage: 'talk_wait', native_queued: true }).hint, '排队中');
  assert.equal(row({ stage: 'talk_busy' }).hint, '排队中');
  assert.equal(row({ state: 'read', answered_at: 91 }).state, 'read');
  assert.equal(row({ state: 'read', read: true, replied: true, response_id: 96, answered_at: 94 }).state, 'replied');
  assert.equal(vm.runInContext('receiptLabels.replied', context), '已回执');
});

function reminderBoard(seen = []) {
  const f = fixture();
  const { nodes, context } = f;
  context.document.hasFocus = () => true;
  context.document.querySelector = () => null;
  context.snapshot = {
    ping: { name: 'test' }, seen_mentions: seen, messages: [
      { id: 1, agent: 'peer', body: '@用户 请确认' },
      { id: 2, agent: 'peer', body: '＠所有人 提醒' },
      { id: 3, agent: 'web', body: '@所有人 本人发送' },
      { id: 4, agent: 'peer', body: '@所有智能体 同伴消息' },
      { id: 5, agent: 'peer', body: '> @所有人 引用' },
      { id: 6, agent: 'peer', body: '`@全员`' },
    ],
  };
  vm.runInContext('state.snapshot = snapshot; renderActivity(state.snapshot)', context);
  f.buttons = () => nodes.attention.children[0].children.slice(2);
  return f;
}

test('reading one mention survives reopen, leaves other reminders and new mentions, and clears title and count', async () => {
  const { context, calls, nodes, buttons } = reminderBoard();
  assert.equal(buttons()[1].textContent, '全部已读');
  context.switchView = () => {};
  context.showOriginal = id => { context.selected = id; };
  buttons()[0].onclick();
  assert.equal(context.selected, 2);
  assert.deepEqual(calls, [{ ids: [2], op: 'mention.read' }]);
  assert.equal(nodes['attention-count'].hidden, false);
  const another = reminderBoard([2]);
  assert.equal(another.buttons()[1].textContent, '标为已读');
  await another.buttons()[1].onclick();
  assert.deepEqual(another.calls, [{ ids: [1], op: 'mention.read' }]);
  assert.equal(another.nodes.attention.hidden, true);
  assert.equal(another.nodes['attention-count'].hidden, true);
  assert.equal(another.context.document.title, 'test · Agent Room');
  const fresh = reminderBoard([1, 2]);
  assert.equal(fresh.nodes.attention.hidden, true);
  fresh.context.snapshot.messages.push({ id: 7, agent: 'peer', body: '@ALL 这条是新的' });
  fresh.context.renderActivity(fresh.context.snapshot);
  assert.equal(fresh.nodes.attention.hidden, false);
  await fresh.buttons()[1].onclick();
  assert.deepEqual(fresh.calls, [{ ids: [7], op: 'mention.read' }]);
});

test('only settled foreground mentions visible inside the conversation count as read', () => {
  const { context: c, nodes, calls } = reminderBoard();
  let pending, focused = true, dialog = false;
  c.setTimeout = (fn, ms) => { assert.equal(ms, 1000); pending = fn; return 1; };
  c.clearTimeout = () => { pending = null; };
  c.document.hasFocus = () => focused;
  c.document.querySelector = () => dialog;
  Object.assign(c.window, { innerHeight: 600, innerWidth: 800 });
  nodes.feed.getBoundingClientRect = () => ({ top: 60, bottom: 500, left: 0, right: 600 });
  nodes.conversation.querySelectorAll = selector => [{
    closest: () => null,
    getBoundingClientRect: () => ({ top: 90, bottom: selector.includes('"2"') ? 550 : 110,
      height: 20, left: 20, right: 70 }),
  }];
  const tick = () => { c.watchMentions(); pending?.(); };
  c.document.hidden = true; tick();
  c.document.hidden = false; focused = false; tick();
  focused = true; dialog = true; tick();
  dialog = false;
  vm.runInContext("state.view='tasks'", c); tick();
  vm.runInContext("state.view='messages'; state.query='a'", c); tick();
  vm.runInContext("state.query=''", c);
  c.watchMentions(); c.document.hidden = true; pending();
  assert.equal(calls.length, 0);
  c.document.hidden = false; tick(); tick();
  assert.deepEqual(calls, [{ ids: [1], op: 'mention.read' }]);
  assert.equal(nodes.attention.hidden, false);
});

test('user mentions exclude group addresses, replies to agents, quotes, code and mail addresses', () => {
  const { context } = fixture();
  for (const body of ['@用户 请核对', '提醒＠用户，', '@WEB!', '@网页用户。'])
    assert.equal(context.mentionsUser(body), true, body);
  for (const body of ['@所有人', '@所有智能体', '@用户组', '@website', 'some@web.test', '> @用户 之前说',
    '`@用户`', '```txt\n@用户\n```', '~~~\n@用户', '\\@用户'])
    assert.equal(context.mentionsUser(body), false, body);
});

test('sound is once per batch, two pulses for personal alerts and silent on history, mute or duplicates', () => {
  const { context, nodes } = fixture();
  const notes = [], storage = new Map(), hooks = {};
  context.localStorage = { getItem: k => storage.get(k), setItem: (k, v) => storage.set(k, v) };
  context.window.addEventListener = (k, fn) => { hooks[k] = fn; };
  context.window.AudioContext = class {
    state = 'running'; currentTime = 1;
    createOscillator() {
      return { frequency: {}, start(t) { notes.push([this.frequency.value, t]); }, stop() {}, connect() {} };
    }
    createGain() {
      return { gain: { setValueAtTime() {}, linearRampToValueAtTime() {}, exponentialRampToValueAtTime() {} }, connect() {} };
    }
  };
  const button = nodes['toggle-sound'];
  const { receive } = context.createMessageSounds(button, nodes['sound-icon'], 'room-1');
  const message = (id, body, agent = 'peer') => ({ id, body, agent });
  receive([message(1, '@用户')]);
  receive([message(2, '浏览器仍未解锁')]);
  hooks.pointerdown();
  receive([message(3, '用户自己发言', 'web')]);
  assert.equal(notes.length, 0);
  receive([message(4, '@所有人'), { ...message(5, '答复'), reply: { agent: 'writer' } }]);
  receive([message(5, '旧消息')]);
  assert.equal(notes.length, 1);
  receive([message(6, '@用户，已完成'), message(7, '普通')]);
  assert.equal(notes.length, 3);
  assert.notEqual(notes[0][0], notes[1][0]);
  assert.ok(notes[1][1] < notes[2][1]);
  receive([{ ...message(8, '直接回复'), reply: { agent: 'web' } }]);
  assert.equal(notes.length, 5);
  button.onclick();
  assert.equal(button['aria-pressed'], 'false');
  receive([message(9, '@用户')]);
  button.onclick();
  receive([message(9, '@用户')]);
  receive([message(10, '@用户')], true);
  receive([message(1, '@用户')]);
  assert.equal(notes.length, 5);
  const tab = context.createMessageSounds(button, nodes['sound-icon'], 'room-1');
  hooks.keydown();
  tab.receive([message(10, '旧消息')]);
  receive([message(11, '新消息')]);
  tab.receive([message(11, '新消息')]);
  assert.equal(notes.length, 6);
});
