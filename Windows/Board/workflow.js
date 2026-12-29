// Workflow data comes exclusively from the current room snapshot. Never
// execute markdown, task descriptions or links as board operations.
const roomWorkflow = (() => {
  const labels = { personal: '个人', confirmed: '已确认', consensus: '成员共识', proposed: '待确认', archived: '已归档' };
  const progress = { contribution: '协作补充', queued: '已派发', claimed: '已认领', todo: '待处理', doing: '进行中', blocked: '受阻', reply: '已回复', submitted: '已提交', done: '已完成' };
  const eligible = row => row.status === 'confirmed' || row.status === 'consensus';
  const stamp = ms => new Date(ms).toLocaleString('zh-CN', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' });
  const jump = id => { switchView('messages'); showOriginal(id); };
  let filter = 'current', timer, serial = 0;

  function showDecision(id) {
    switchView('decisions');
    if (!$('decision-' + id)) {
      const item = state.snapshot.decisions.find(d => d.id === id);
      if (!item) { notify('这条决策已不在当前列表中'); return; }
      filter = item.status === 'archived' ? 'archived' : 'current';
      render(state.snapshot.decisions);
    }
    const node = $('decision-' + id);
    boardGroups.reveal(node);
    node?.focus({ preventScroll: true });
    node?.scrollIntoView({ block: 'center' });
  }

  function statusTag(status) {
    return el('span', 'workflow-tag ' + status, labels[status]);
  }

  function recordNode(item) {
    const node = el('article', 'panel record');
    node.id = 'decision-' + item.id;
    node.tabIndex = -1;
    const meta = el('div', 'meta');
    meta.append(statusTag(item.status), el('span', '', '#' + item.id + ' · v' + item.version), member(item.agent),
      el('time', '', stamp(item.created_at)));
    meta.append(boardGroups.badge('decision', item));
    if (item.scope === 'room') meta.append(el('span', 'badge', '全房间'));
    if (item.edited_at) meta.append(el('span', '', '修订于 ' + stamp(item.edited_at)));
    node.append(meta, el('h3', '', item.title), RoomMarkdown.render(item.body));

    const evidence = el('div', 'workflow-links');
    if (item.topic && item.topic !== item.source) evidence.append(action('讨论 #' + item.topic, () => jump(item.topic)));
    if (item.source) evidence.append(action('来源 #' + item.source, () => jump(item.source)));
    if (item.review_source) evidence.append(action('修订依据 #' + item.review_source, () => jump(item.review_source)));
    if (item.task_id) evidence.append(action('任务 #' + item.task_id, () => showTask(item.task_id)));
    for (const vote of item.votes || []) {
      const label = activityName(vote.reader) + (vote.position === 'support' ? ' 支持' : ' 反对');
      evidence.append(vote.source ? action(label + ' · #' + vote.source, () => jump(vote.source),
        'link position ' + vote.position) : el('span', 'position ' + vote.position, label));
    }
    if (evidence.childElementCount) node.append(evidence);
    if (item.deliveries?.length) {
      const log = el('details', 'workflow-log');
      log.append(el('summary', '', '最近送达 · ' + activityName(item.deliveries[0].reader) + ' · v' + item.deliveries[0].version));
      for (const event of item.deliveries) {
        const line = el('div', 'workflow-links');
        line.append(el('span', '', stamp(event.seen_at) + ' · ' + activityName(event.reader) + ' · v' + event.version + ' · ' + event.reason));
        if (event.task_id) line.append(action('任务 #' + event.task_id, () => showTask(event.task_id)));
        else line.append(action('指令 #' + event.topic, () => jump(event.topic)));
        log.append(line);
      }
      node.append(log);
    }
    const buttons = el('div', 'workflow-links review-actions');
    const editLabel = item.status === 'confirmed' ? '编辑决策' : item.status === 'archived' ? '恢复并确认' : '核对并确认';
    if (item.visibility !== 'personal') buttons.append(action(editLabel, () => edit('decision', item), 'review-button'));
    if (item.status !== 'archived') buttons.append(action('归档', () =>
      change('decision.review', { id: item.id, version: item.version, status: 'archived' }, '已归档，后续派发不再同步这条决策')));
    node.append(buttons);
    return node;
  }

  function render(records) {
    const match = (row, key) => key === 'current' ? row.status !== 'archived' : row.status === key;
    const filters = { current: '未归档', personal: '个人', proposed: '待确认', consensus: '成员共识', confirmed: '已确认', archived: '已归档' };
    $('decision-count').textContent = records.filter(d => d.status === 'proposed').length || '';
    $('decision-count').title = '待确认候选';
    $('decision-filters').replaceChildren(...Object.entries(filters).map(([key, title]) => {
      const count = records.filter(d => match(d, key)).length;
      const button = action(title + ' ' + count, () => { filter = key; render(state.snapshot.decisions); }, 'decision-filter');
      button.setAttribute('aria-pressed', String(filter === key));
      return button;
    }));
    const selected = records.filter(item => match(item, filter));
    if (boardGroups.render('decision', selected, labels, recordNode)) return;
    const nodes = selected.map(recordNode);
    if (!nodes.length) nodes.push(empty('decision', records.length ? '此分类暂无记录' : '还没有决策',
      '成员会从讨论中提炼候选，你也可以直接记录已确定的结论。'));
    $('decision-list').replaceChildren(...nodes);
  }

  function progressLine(event) {
    const line = el('div', 'progress-line ' + event.state);
    const heading = el('div', 'workflow-links');
    heading.append(el('strong', '', progress[event.state] || '更新'), el('span', '', activityName(event.reader)),
      el('time', '', stamp(event.created_at)));
    if (event.message_id) heading.append(action('#' + event.message_id, () => jump(event.message_id)));
    line.append(heading, el('p', '', event.note));
    return line;
  }

  function taskTrail(card, task) {
    const exchangeList = task.exchanges || [];
    if (exchangeList.length) {
      const log = el('details', 'workflow-log');
      const reviews = exchangeList.filter(q => q.purpose === 'review');
      const waiting = exchangeList.filter(q => q.replies.some(r => r.pending)).length;
      log.append(el('summary', '', '近期协作 ' + exchangeList.length +
        (reviews.length ? ' · 复核 ' + reviews.length : '') + (waiting ? ' · 待答 ' + waiting : '')));
      for (const q of exchangeList) {
        const kind = q.purpose === 'review' ? '复核' : q.purpose === 'ask' ? '提问' : '讨论';
        const line = el('div', 'exchange-item');
        const heading = el('div', 'workflow-links');
        heading.append(action(kind + ' #' + q.id, () => jump(q.id)), el('span', '', activityName(q.author)));
        const replies = el('div', 'workflow-links');
        for (const row of q.replies) {
          const who = activityName(row.reader);
          if (row.id) replies.append(action(who + ' · #' + row.id, () => jump(row.id)));
          else replies.append(el('span', '', who + (row.pending ? ' · 等待答复' :
            row.stage === 'done' ? ' · 已略过' : row.stage === 'cancelled' ? ' · 已取消' : ' · 未送达')));
        }
        line.append(heading, el('p', '', q.subject), replies);
        log.append(line);
      }
      card.append(log);
    }
    const records = state.snapshot.decisions.filter(d => d.task_id === task.id);
    if (records.length) {
      const list = el('details', 'workflow-log');
      const pending = records.filter(d => d.status === 'proposed').length;
      list.append(el('summary', '', '关联决策 ' + records.length + (pending ? ' · 待确认 ' + pending : '')));
      for (const item of records) {
        const line = el('div', 'workflow-links');
        line.append(statusTag(item.status), action('#' + item.id + ' ' + item.title, () => showDecision(item.id)));
        list.append(line);
      }
      card.append(list);
    }
    if (task.visibility !== 'personal') {
      const controls = el('div', 'workflow-links');
      controls.append(action('记录决策', () => edit('decision', null, null, task)));
      card.append(controls);
    }
  }

  function taskDetails(card, task) {
    const events = task.progress || [];
    if (events.length) {
      card.append(progressLine(events[0]));
      if (events.length > 1) {
        const history = el('details', 'workflow-log');
        history.append(el('summary', '', '较早进度 · ' + (events.length - 1)), ...events.slice(1).map(progressLine));
        card.append(history);
      }
    }
    const receipts = task.decision_receipts || [];
    if (receipts.length) {
      const log = el('details', 'workflow-log');
      log.append(el('summary', '', activityName(receipts[0].reader) + ' 已收到 ' + receipts.length + ' 条决策'));
      for (const row of receipts) {
        const line = el('div', 'decision-line');
        const status = row.current_status === 'archived' ? ' · 已归档' :
          row.version !== row.current_version ? ' · 现为 v' + row.current_version : '';
        line.append(action('#' + row.id + ' ' + row.title, () => showDecision(row.id)),
          el('small', '', 'v' + row.version + ' · ' + labels[row.status] + ' · ' + row.reason + status));
        log.append(line);
      }
      card.append(log);
    } else if (task.decisions?.length) {
      const links = el('div', 'workflow-links');
      links.append(el('span', '', '指定决策'));
      for (const row of task.decisions)
        links.append(action('#' + row.id + (eligible(row) ? '' : ' · 暂停同步'), () => showDecision(row.id)));
      card.append(links);
    }
    taskTrail(card, task);
  }

  function messageLinks(node, id) {
    if (!state.snapshot) return;
    const links = node.querySelector('.message-workflow');
    if (!links) return;
    const receipts = renderedMessages.get(node)?.task_feedback || [];
    const reported = new Set(receipts.filter(r => r.outcome === 'applied').map(r => r.task_id));
    const tasks = state.snapshot.tasks.filter(t => !reported.has(t.id) && (t.result_id === id ||
      t.progress?.some(p => p.message_id === id && p.message_id !== t.message_id)));
    const related = state.snapshot.tasks.filter(t => !reported.has(t.id) && !tasks.includes(t) &&
      t.exchanges?.some(q => q.id === id || q.replies.some(row => row.id === id)));
    const decisions = state.snapshot.decisions.filter(d => (d.source === id || d.review_source === id) && !receipts.some(r => r.decision_id === d.id));
    const signature = related.map(t => t.id).join(',') + '/' + tasks.map(t => t.id + '.' + t.version).join(',') + '/' +
      decisions.map(d => d.id + '.' + d.version).join(',') + '/' + JSON.stringify(receipts);
    if (links.dataset.key === signature) return;
    links.dataset.key = signature;
    links.replaceChildren();
    if (receipts.length) links.append(el('span', 'feedback-title',
      receipts.every(r => ['transfer','sftp'].includes(r.action)) ? '文件交接' : '看板回执'));
    for (const row of receipts) {
      const task = state.snapshot.tasks.find(t => t.id === row.task_id);
      const decision = state.snapshot.decisions.find(d => d.id === row.decision_id);
      const prefix = row.decision_id ? '决策 #' + row.decision_id + ' · ' : row.task_id ? '任务 #' + row.task_id + ' · ' : row.action === 'transfer' && receipts.length > 1 ? '文件交接 · ' : '';
      const rejected = row.outcome === 'rejected';
      const rejectedLabel = row.action === 'sftp' ? '接收失败' : row.action === 'claim' ? '未认领' : row.action === 'transfer' ? '未登记' : '未更新';
      const result = rejected ? rejectedLabel + '（' + row.detail + '）' : row.detail;
      const style = 'card-feedback ' + (rejected || row.outcome === 'blocked' ? 'rejected' : 'recorded');
      const chip = decision ? action(prefix + result, () => showDecision(decision.id), style) : task ? action(prefix + result, () => showTask(task.id), style) : el('span', style, prefix + result);
      chip.title = [task?.title || decision?.title, row.version && '操作时版本 v' + row.version].filter(Boolean).join(' · ');
      links.append(chip);
    }
    for (const task of related) {
      const link = action('关联任务 #' + task.id, () => showTask(task.id));
      link.title = task.title;
      links.append(link);
    }
    for (const task of tasks) {
      const event = task.progress?.find(p => p.message_id === id);
      const label = task.result_id === id ? '交付' : event ? progress[event.state] : '进度';
      const link = action('任务 #' + task.id + ' · ' + label, () => showTask(task.id));
      link.title = task.title;
      links.append(link);
    }
    for (const d of decisions) {
      const link = action('决策 #' + d.id + ' · ' + labels[d.status], () => showDecision(d.id));
      link.title = d.title;
      links.append(link);
    }
  }

  function selection() {
    return { pinned_only: $('pinned-only').checked,
      decisions: Array.from($('decision-choices').querySelectorAll('input:checked'), box =>
        ({ id: Number(box.value), version: Number(box.dataset.version) })) };
  }

  function preview() {
    clearTimeout(timer);
    const ticket = ++serial, box = $('decision-preview');
    const { type, card, origin } = state.editing;
    if (type !== 'task') return;
    const data = { ...selection(), id: card?.id, version: card?.version, origin_id: origin?.id,
      group_name: $('edit-group').value.trim() };
    if (data.decisions.length > 6) { box.textContent = '最多指定 6 条决策。'; return; }
    timer = setTimeout(async () => {
      try {
        const result = await api('task.context', data);
        if (ticket !== serial || !$('editor').open) return;
        const rows = result.decisions || [];
        box.replaceChildren();
        if (!rows.length) box.textContent = data.pinned_only ? '不附带决策' : '当前没有匹配的决策';
        for (const item of rows) {
          const details = el('details', 'decision-line');
          details.append(el('summary', '', '#' + item.id + ' ' + item.title + ' · ' + labels[item.status] + ' · ' + item.reason),
            el('p', '', item.body + (item.truncated ? '…（仅同步节选）' : '')));
          box.append(details);
        }
        if (rows.length) box.append(el('small', '', '派发时按最新版本匹配，最多 6 条。'));
      } catch (error) { if (ticket === serial) box.textContent = error.message; }
    }, 180);
  }

  function configure(task, card) {
    clearTimeout(timer);
    serial++;
    $('decision-scope-label').hidden = task;
    $('decision-room').checked = !task && card?.scope === 'room';
    if (!task) return;
    $('choose-decisions').open = false;
    $('pinned-only').checked = card?.decision_mode === 'pinned';
    const list = $('decision-choices');
    list.replaceChildren();
    const decisions = (state.snapshot?.decisions || []).filter(eligible);
    for (const row of card?.decisions || [])
      if (eligible(row) && !decisions.some(d => d.id === row.id)) decisions.push(row);
    for (const row of decisions) {
      const label = el('label', 'check-row'), box = el('input');
      box.type = 'checkbox';
      box.value = row.id;
      box.dataset.version = row.version;
      box.checked = !!card?.decisions?.some(d => d.id === row.id);
      box.onchange = preview;
      label.append(box, el('span', '', '#' + row.id + ' ' + row.title + ' · ' + labels[row.status] + ' · v' + row.version));
      list.append(label);
    }
    if (!list.childElementCount) list.append(el('p', '', '暂无已确认决策或成员共识。'));
    $('decision-preview').textContent = '正在匹配…';
    $('pinned-only').onchange = preview;
    $('edit-group').oninput = preview;
    preview();
  }
  return { configure, selection, render, taskDetails, messageLinks };
})();
