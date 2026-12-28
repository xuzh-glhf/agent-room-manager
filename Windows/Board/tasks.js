// One grouping choice spans both boards. Collapsed groups are a viewer
// preference only. A direct link always reveals its target.
const boardGroups = (() => {
  const modes = { default: '总览', topic: '按主题', member: '按成员', state: '按状态', scope: '按范围' };
  const folded = new Set();
  let mode = 'default', editing = null;
  function refreshBoards() {
    if (!state.snapshot) return;
    renderTasks(state.snapshot.tasks);
    roomWorkflow.render(state.snapshot.decisions);
  }
  function controls(type, rows) {
    const container = $(type + '-groups');
    const buttons = el('div', 'group-choices');
    for (const [value, title] of Object.entries(modes)) {
      const button = action(title, () => {
        mode = value;
        refreshBoards();
        container.querySelector('[aria-pressed=true]')?.focus({ preventScroll: true });
      }, 'group-choice');
      button.setAttribute('aria-pressed', String(value === mode));
      buttons.append(button);
    }
    container.replaceChildren(buttons, summary(type, rows));
  }
  function summary(type, rows) {
    const task = type === 'task';
    const complete = rows.filter(r => task ? r.state === 'done' : r.status === 'confirmed').length;
    const waiting = rows.filter(r => task ? r.state === 'blocked' : r.status === 'proposed').length;
    const total = rows.length;
    const text = task ? complete + '/' + total + ' 已完成' :
      total + ' 条 · 已确认 ' + complete;
    const bar = el('div', 'group-stats');
    if (task && total) {
      const meter = el('progress');
      meter.max = total;
      meter.value = complete;
      meter.setAttribute('aria-label', '任务完成进度');
      bar.append(meter);
    }
    bar.append(el('span', '', text));
    if (waiting) bar.append(el('span', 'attention', (task ? '受阻 ' : '待确认 ') + waiting));
    const submitted = task && rows.filter(r => r.state === 'doing' && r.result_id).length;
    if (submitted) bar.append(el('span', 'review-count', '待验收 ' + submitted));
    if (task) {
      const reviewing = rows.filter(r => r.exchanges?.some(q => q.purpose === 'review' && q.replies.some(a => a.pending))).length;
      if (reviewing) bar.append(el('span', 'review-count', '复核中 ' + reviewing));
    } else {
      const consensus = rows.filter(r => r.status === 'consensus').length;
      if (consensus) bar.append(el('span', 'review-count', '成员共识 ' + consensus));
    }
    return bar;
  }
  function by(type, record) {
    if (mode === 'state') return record.state || record.status;
    if (mode === 'scope') return record.visibility || 'shared';
    if (mode === 'member') return type === 'task' ? record.owner || '' : record.agent;
    return record.group_name || '';
  }
  function title(key, labels) {
    if (mode === 'state') return labels[key] || key;
    if (mode === 'scope') return key === 'personal' ? '个人记录' : '共享看板';
    if (mode === 'member') return key ? activityName(key) : '未分配';
    return key || '未分组';
  }
  function render(type, items, labels, node) {
    controls(type, items);
    const container = $(type + '-list');
    container.classList.toggle('grouped-board', mode !== 'default' && !!items.length);
    if (mode === 'default' || !items.length) return false;
    const buckets = new Map();
    for (const item of items) {
      const id = by(type, item);
      if (!buckets.has(id)) buckets.set(id, []);
      buckets.get(id).push(item);
    }
    const keys = Array.from(buckets.keys()).sort((a, b) => mode === 'state' ?
      Object.keys(labels).indexOf(a) - Object.keys(labels).indexOf(b) :
      !b ? -1 : !a ? 1 : title(a, labels).localeCompare(title(b, labels), 'zh-CN', { numeric: true }));
    container.replaceChildren(...keys.map(key => {
      const details = el('details', 'group-section');
      const saved = [type, mode, key].join('|');
      details.open = !folded.has(saved);
      details.ontoggle = () => {
        if (details.isConnected) details.open ? folded.delete(saved) : folded.add(saved);
      };
      const heading = el('summary');
      const rows = buckets.get(key);
      heading.append(el('strong', '', title(key, labels)), summary(type, rows));
      const grid = el('div', 'group-cards ' + type + '-cards');
      grid.append(...rows.map(node));
      details.append(heading, grid);
      return details;
    }));
    return true;
  }
  function names() {
    const names = new Set([...(state.snapshot?.tasks || []), ...(state.snapshot?.decisions || [])]
      .map(row => row.group_name).filter(Boolean));
    $('group-suggestions').replaceChildren(...Array.from(names).sort().map(name => new Option(name, name)));
  }
  function badge(type, item) {
    const button = action(item.group_name || '设置分组', () => {
      editing = { type, id: item.id, version: item.version };
      names();
      $('group-name').value = item.group_name || '';
      $('group-heading').textContent = (type === 'task' ? '任务' : '决策') + ' #' + item.id + ' 的主题分组';
      $('group-error').textContent = '';
      $('group-editor').showModal();
      $('group-name').focus();
    }, 'group-badge');
    button.title = item.group_name ? '调整主题分组 · ' + item.group_name : '选择或新建主题分组';
    if (type === 'task' && item.dispatch_active) {
      button.disabled = true;
      button.title = '执行中的任务待本次交付后调整分组';
    }
    return button;
  }
  function setup() {
    $('group-cancel').onclick = () => $('group-editor').close();
    $('group-form').onsubmit = async event => {
      event.preventDefault();
      const button = event.currentTarget.querySelector('[type=submit]');
      if (button.disabled) return;
      button.disabled = true;
      try {
        await api('card.group', { ...editing, group_name: $('group-name').value.trim() });
        $('group-editor').close();
        notify('已更新主题分组');
        await refresh(true);
      } catch (error) { $('group-error').textContent = error.message; }
      finally { button.disabled = false; }
    };
  }
  function reveal(node) {
    const section = node?.closest('.group-section');
    if (section) section.open = true;
  }
  return { render, badge, setup, reveal, names };
})();

// Cards, dispatches and delivery cursors use the same room snapshot. Capture
// versions when the user opens a dialog so a poll cannot retarget a submission.
function showTask(id) {
  switchView('tasks');
  const card = id && $('task-' + id);
  if (!card) { notify('当前列表里没有这张任务卡'); return; }
  boardGroups.reveal(card);
  card.focus({ preventScroll: true });
  card.scrollIntoView({ block: 'center' });
}

function taskNode(task) {
  const card = el('article', 'task');
  card.id = 'task-' + task.id;
  card.tabIndex = -1;
  const meta = el('div', 'meta');
  meta.append(el('span', '', '#' + task.id), el('span', '', '创建人'), member(task.creator));
  if (task.visibility === 'personal') meta.append(el('span', 'workflow-tag personal', '个人'));
  meta.append(boardGroups.badge('task', task));
  if ($('task-list').classList.contains('grouped-board')) meta.append(el('span', 'task-state ' + task.state, states[task.state]));
  card.append(meta, el('h3', '', task.title));
  if (task.description) card.append(RoomMarkdown.render(task.description));
  const links = el('div', 'task-links');
  const jump = id => { switchView('messages'); showOriginal(id); };
  if (task.origin_id && task.origin_id !== task.message_id)
    links.append(action('原文 #' + task.origin_id, () => jump(task.origin_id)));
  if (task.message_id) {
    links.append(action('指令 #' + task.message_id, () => jump(task.message_id)));
    if (task.result_id) {
      links.append(action('查看结果 #' + task.result_id, () => jump(task.result_id)));
      if (task.state === 'doing') links.append(el('span', 'badge', '待验收'));
    } else if (task.dispatch_active) links.append(el('span', 'badge', task.dispatch_stage === 'peer_wait' ? '等待同伴' : task.dispatch_stage === 'talk_queued' ? '排队中' :
      task.activity === 'approval' ? '待审核' : task.activity === 'input' ? '等你输入' :
      task.dispatch_stage === 'talk_read' ? '处理中' : '等待接收'));
  }
  if (task.message_id || task.origin_id) card.append(links);
  if (task.dispatch_error) card.append(el('p', 'dispatch-error', task.dispatch_error));
  roomWorkflow.taskDetails(card, task);
  if (task.history?.length) {
    const past = el('details', 'task-history');
    past.append(el('summary', '', '历史派发 · ' + task.history.length));
    for (const entry of task.history) {
      const row = el('div', 'task-links');
      row.append(el('span', '', activityName(entry.reader)),
        action('指令 #' + entry.message_id, () => jump(entry.message_id)));
      if (entry.result_id) row.append(action('结果 #' + entry.result_id, () => jump(entry.result_id)));
      else row.append(el('span', '', entry.stage === 'cancelled' ? '已取消' : '未交付'));
      past.append(row);
    }
    card.append(past);
  }
  const version = { id: task.id, version: task.version };
  const controls = el('div', 'heading');
  if (!task.owner && task.state !== 'done')
    controls.append(action('自己认领', () => change('task.claim', version, '已由用户认领')));
  else if (task.owner) {
    const owner = member(task.owner);
    owner.title = '负责人 · ' + owner.title;
    controls.append(owner);
  } else controls.append(el('span', '', '未分配'));
  const select = el('select');
  select.setAttribute('aria-label', '任务 ' + task.id + ' 的状态');
  for (const [key, label] of Object.entries(states)) {
    const option = new Option(label, key);
    if (task.dispatch_active && key === 'done') option.disabled = true;
    select.add(option);
  }
  select.value = task.state;
  select.onchange = () => {
    select.disabled = true;
    change('task.update', { ...version, state: select.value }, '已更新任务状态');
  };
  controls.append(select);
  card.append(controls);
  if (task.visibility !== 'personal' && !task.dispatch_active && task.state !== 'done') {
    const buttons = el('div', 'task-actions');
    buttons.append(action(task.dispatch_id ? '再次派发' : '派发任务', () => edit('task', task), 'dispatch-button'));
    if (task.result_id) buttons.append(action('验收完成',
      () => change('task.update', { ...version, state: 'done' }, '已验收任务 #' + task.id), 'accept-button'));
    card.append(buttons);
  }
  return card;
}

function renderTasks(tasks) {
  if (boardGroups.render('task', tasks, states, taskNode)) return;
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

function renderTaskSync(snapshot) {
  const rows = snapshot.task_sync || [];
  const container = $('task-sync-status');
  const title = el('span', 'sync-help', rows.length ? '任务变化会随下次收件同步' : '邀请并绑定成员后，即可派发任务和同步进度。');
  container.replaceChildren(title);
  for (const row of rows) {
    const count = row.updates.length;
    const item = el('span', 'sync-member' + (!count ? ' current' : ''), activityName(row.name) + ' · ' +
      (count ? '待同步 ' + count + (count === 12 ? '+' : '') : '无待同步'));
    item.title = (row.busy ? '对话正在处理消息。' : '') +
      (row.last_seen ? '上次同步 ' + new Date(row.last_seen).toLocaleString('zh-CN') : '暂无任务同步记录');
    container.append(item);
  }
  $('sync-tasks').disabled = !rows.some(row => row.updates.length && !row.busy);
  $('sync-tasks').title = $('sync-tasks').disabled ? '有任务更新且成员空闲时可用' : '选择成员并核对摘要';
}

function edit(type, card = null, origin = null, relatedTask = null) {
  const task = type === 'task';
  const rows = state.snapshot?.task_sync || [];
  state.editing = { type, card, origin, rows };
  $('edit-form').reset();
  const dispatch = task && !!card;
  $('edit-title').textContent = !task ? (card ? '核对决策 #' + card.id : '记录决策') :
    dispatch ? '派发任务 #' + card.id : origin ? '将消息转为任务' : '新建任务';
  $('edit-label').textContent = task ? '任务说明（可选）' : '决策正文';
  $('description').required = !task;
  $('description').maxLength = task ? 4000 : 8000;
  $('title').readOnly = $('description').readOnly = dispatch;
  $('title').value = card?.title || '';
  boardGroups.names();
  $('edit-group-label').hidden = !!card;
  const group = $('edit-group');
  group.value = card?.group_name || relatedTask?.group_name || '';
  const related = $('decision-task');
  $('decision-task-label').hidden = task || !!card;
  if (!task && !card) {
    const available = state.snapshot.tasks.filter(t => t.visibility !== 'personal');
    related.replaceChildren(new Option('独立记录', ''),
      ...available.map(t => new Option('#' + t.id + ' · ' + t.title, t.id)));
    let inherited = group.value;
    related.value = relatedTask?.id || '';
    related.onchange = () => {
      const next = available.find(t => t.id === Number(related.value))?.group_name || '';
      if (group.value === inherited) group.value = next;
      inherited = next;
    };
  }
  $('task-chat-label').hidden = !task;
  $('task-chat').value = state.snapshot?.settings?.discussion === false ? 'none' : 'allow';
  $('task-chat').disabled = state.snapshot?.settings?.discussion === false;
  $('description').value = (task ? card?.description : card?.body) || '';
  if (origin?.agent === 'web') $('title').value = Array.from((origin.body || '').trim().split('\n')[0]).slice(0, 90).join('');
  $('task-origin').hidden = !(origin || card?.origin_id);
  $('task-origin').textContent = origin ? '将引用消息 #' + origin.id + ' 的原文。请在下面写明你要派发的任务。' :
    card?.origin_id ? '原始引用 · 消息 #' + card.origin_id : '';
  $('task-fields').hidden = !task;
  $('instruction-label').hidden = !dispatch;
  $('dispatch-instruction').value = '';
  const recipient = $('task-recipient');
  recipient.replaceChildren(new Option(card ? '选择一位执行者' : '暂不派发，只保存任务卡', ''),
    ...rows.map(row => new Option(activityName(row.name) + (row.busy ? ' · 排队处理' : ''), row.name)));
  recipient.required = dispatch;
  if (card && rows.some(row => row.name === card.owner)) recipient.value = card.owner;
  recipient.onchange = () => {
    const selected = recipient.value;
    $('task-write').checked = false;
    $('task-chat-label').hidden = !task || !selected;
    roomWorkspaces.task(task && selected);
    $('edit-submit').textContent = !task ? '确认决策' : dispatch ? '确认派发' : selected ? '保存并派发' : '保存';
    $('edit-submit').disabled = dispatch && !selected;
    $('task-notice').textContent = !rows.length ? '暂无已绑定成员，可先在成员页邀请。' : selected ?
      ((card?.owner && card.owner !== selected ? '负责人将从 ' + activityName(card.owner) + ' 改为 ' + activityName(selected) + '。' : '') +
        '会将本卡内容和原始引用发送给执行者，使用模型额度。结果会回到这张卡，等待你验收。') :
      card ? '指定一位执行者。之前的派发和结果会保留。' : '保存后可随时派发。普通的进度同步不会启动任务。';
  };
  recipient.onchange();
  roomWorkflow.configure(task, card);
  $('form-error').textContent = '';
  $('editor').showModal();
  (dispatch ? recipient : $('title')).focus();
}

function setupTasks() {
  boardSync.setup();
  boardGroups.setup();
  $('new-task').onclick = () => edit('task');
  $('new-decision').onclick = () => edit('decision');
  $('cancel').onclick = () => $('editor').close();
  $('edit-form').onsubmit = async event => {
    event.preventDefault();
    const button = $('edit-submit');
    const title = $('title').value.trim();
    const body = $('description').value.trim();
    if (button.disabled) return;
    button.disabled = true;
    const { type, card, origin, rows } = state.editing;
    try {
      const group_name = $('edit-group').value.trim();
      const actor = type === 'task' && rows.find(r => r.name === $('task-recipient').value);
      if (type === 'task') {
        const data = card ? { id: card.id, version: card.version, instruction: $('dispatch-instruction').value.trim() } :
          { title, group_name, desc: body, origin_id: origin?.id };
        Object.assign(data, roomWorkflow.selection());
        if (actor) Object.assign(data, { discussion: $('task-chat').value, assignee: actor.name, contact: actor.contact, work_binding: roomWorkspaces.binding(actor.name) });
        if (actor && !$('task-write-label').hidden && $('task-write').checked &&
            $('task-write').dataset.binding === data.work_binding) data.workspace_write = true;
        await api(card ? 'task.dispatch' : 'task.add', data);
      } else {
        const record = { title, body, group_name, scope: $('decision-room').checked ? 'room' : 'related' };
        if (!card && $('decision-task').value) record.task_id = Number($('decision-task').value);
        if (card) Object.assign(record, { id: card.id, version: card.version, status: 'confirmed' });
        await api(card ? 'decision.review' : 'decision.add', record);
      }
      $('editor').close();
      notify(actor ? '已派发给 ' + activityName(actor.name) : type === 'task' ? '已保存到任务板' : '已记录决策');
      await refresh(true);
    } catch (error) { $('form-error').textContent = error.message; }
    finally { button.disabled = false; }
  };

  const dialog = $('task-sync-dialog');
  const send = $('sync-submit');
  let choices = [];
  const update = () => { send.disabled = !choices.some(item => item.check.checked); };
  $('sync-cancel').onclick = () => dialog.close();
  $('sync-tasks').onclick = () => {
    choices = [];
    $('sync-error').textContent = '';
    const list = $('task-sync-choices');
    list.replaceChildren();
    for (const row of state.snapshot.task_sync || []) {
      if (!row.updates.length) continue;
      const label = el('label', 'check-row');
      const check = el('input');
      check.type = 'checkbox';
      check.disabled = row.busy;
      check.checked = !row.busy;
      check.onchange = update;
      const info = el('span');
      info.append(el('strong', '', activityName(row.name) + (row.busy ? ' · 正在处理消息' : '')));
      for (const task of row.updates) info.append(el('small', '', '#' + task.id + ' ' + task.title + ' · ' +
        (task.owner ? activityName(task.owner) : '未指派') + ' · ' + task.status + (task.progress ? ' · ' + task.progress : '') + (task.result_id ? ' · 结果 #' + task.result_id : '')));
      label.append(check, info);
      list.append(label);
      choices.push({ check, row });
    }
    update();
    dialog.showModal();
  };
  $('task-sync-form').onsubmit = async event => {
    event.preventDefault();
    if (send.disabled) return;
    const recipients = choices.filter(c => c.check.checked && !c.check.disabled)
      .map(({ row }) => ({ name: row.name, contact: row.contact, signature: row.signature }));
    send.disabled = true;
    try {
      await api('task.sync', { recipients });
      dialog.close();
      notify('已请求同步任务摘要，可在聊天中查看回执。');
      await refresh(true);
    } catch (error) { $('sync-error').textContent = error.message; }
    finally { update(); }
  };
}
