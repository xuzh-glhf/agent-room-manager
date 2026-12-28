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
  const bundle = ['files.js', 'markdown.js', 'aliases.js', 'workflow.js', 'tasks.js', 'workspaces.js', 'board.js', 'invite.js']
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

test('ordinary quota questions stay local, work requests retain their target', () => {
  const { nodes: n, context, calls } = fixture();
  vm.runInContext("state.snapshot.speakers=[{name:'gemini-4-carbon-high',client:'antigravity'}]", context);
  for (const [body, client] of [
    ['你们好，你们现在的剩余额度还有多少', 'all'],
    ['@所有智能体 你们的剩余额度还有多少', 'all'],
    ['我的账号余额', 'all'],
    ['@gemini-4-carbon-high 还剩多少额度？', 'antigravity'],
    ['Codex 当前用量', 'codex'],
    ['帮我修复查额度功能', ''],
    ['查一下余额，然后更新决策', ''],
  ]) {
    n.body.value = body;
    assert.equal(vm.runInContext('quotaIntent()', context), client);
  }
  n.body.value = '我的账号余额';
  n['quota-normal'].onclick();
  assert.equal(vm.runInContext('quotaIntent()', context), '');
  n.kind.value = 'task';
  n.body.value = '额度';
  assert.equal(vm.runInContext('quotaIntent()', context), '');
  assert.equal(calls.length, 0);
});

test('reply to another agent defaults to a light discussion unless turned off', () => {
  const { nodes: n, context } = fixture();
  vm.runInContext("state.snapshot.speakers=[{name:'a-high',client:'codex'}," +
    "{name:'b-medium',client:'antigravity'}];replyTarget={agent:'a-high',id:8};", context);
  n.body.value = '@b-medium 按这条消息排查';
  n.body.oninput({});
  assert.equal(n['discussion-level'].value, 'light');
  assert.equal(vm.runInContext('speakerSelection.join(",")', context), 'a-high,b-medium');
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
