// Room history stays local. A preview is bound to the exact membership,
// archive epoch, card versions and source IDs. No mutation is retried.
const boardSync = (() => {
  let choices = [], preview = null, serial = 0, busy = false;
  const selected = () => choices.filter(({ check }) => check.checked && !check.disabled);
  const when = date => new Date(date).toLocaleString('zh-CN', { hour12: false });
  const titles = { confirmed: '已确认', archived: '已归档', consensus: '成员共识', proposed: '待确认' };
  function receipt(job) {
    const count = job.received + '/' + job.parts + ' 批';
    return activityName(job.profile) + ' · ' + count + ' · ' +
      (job.stage === 'done' ? '同步完成' : job.ended ? (job.stage === 'cancelled' ? '已取消' : '未完成') : '同步中');
  }
  function status(info) {
    const version = info?.client_sync;
    const needed = Boolean(version?.needs_full_sync);
    const advice = $('sync-advice');
    advice.hidden = !needed;
    $('toggle-summary').classList.toggle('sync-needed', needed);
    if (!info) return;
    const jobs = info.jobs || [];
    const last = info.last;
    if (needed) {
      const pending = version.remaining || [];
      const oldest = version.oldest_client_version;
      $('sync-versions').textContent = (oldest ? '最早版本 ' + oldest : '旧版本未记录') +
        ' · 当前 ' + version.current_client_version;
      const running = jobs.filter(j => !j.ended && pending.includes(j.profile)).length;
      $('sync-remaining').textContent = pending.length
        ? pending.length + ' 位成员尚未完成同步' + (running ? '，其中 ' + running + ' 位正在同步。' : '。') +
          '完整同步会发送新版协作说明、任务和决策。'
        : '接入成员后，可手动同步新版协作说明和完整看板。';
      $('summary-full-sync').textContent = running ? '查看同步进度' : '预览完整同步';
    }
    for (const id of ['task-history-status', 'decision-history-status']) {
      const node = $(id);
      node.hidden = !needed && !last && !jobs.length && !info.pending;
      node.replaceChildren();
      if (needed) node.append(action('版本有变化，建议完整同步', () => open()));
      if (last) node.append(el('span', '', (last.reason === 'upgrade' ? '升级前已归档 · ' : '上次归档 · ') + when(last.created_at)));
      for (const row of jobs) node.append(el('span', row.ended && row.stage !== 'done' ? 'sync-alert' : '', receipt(row)));
      if (info.pending) node.append(action(info.pending + ' 项差异待复核', () => open(true)));
      if (last?.missing) node.append(el('span', 'sync-alert', last.missing + ' 个附件缺失或大小不符'));
    }
    if ($('full-sync-dialog').open) jobRows(info);
  }
  function jobRows(info) {
    const node = $('full-jobs');
    node.replaceChildren();
    for (const row of info.jobs || []) {
      const line = el('div', 'workflow-links');
      line.append(action('#' + row.source, () => {
        $('full-sync-dialog').close();
        switchView('messages');
        showOriginal(row.source);
      }), el('span', '', receipt(row)));
      if (row.ended && row.stage !== 'done') line.append(el('small', 'sync-alert', row.detail));
      node.append(line);
    }
    if (info.pending && info.pending !== preview?.history.pending)
      node.append(action('查看最新差异 · ' + info.pending, () => load(true)));
  }
  function suggestions({ suggestions: rows, history }) {
    $('full-review').hidden = !rows.length;
    $('full-review-title').textContent = '同步差异 · 待复核 ' + history.pending +
      (history.pending > rows.length ? '（先显示 ' + rows.length + ' 项）' : '');
    $('full-changes').replaceChildren(...rows.map(item => {
      const task = item.card === 'task', before = item.before, change = item.proposal;
      const node = el('details', 'sync-change');
      const label = (item.card_id ? (task ? '任务 #' : '决策 #') + item.card_id : task ? '新增任务' : '新增决策');
      const heading = before?.title || change.title || '';
      node.append(el('summary', '', label + ' · ' + heading));
      node.append(el('small', '', activityName(item.reader) + ' · 同步 #' + item.source + ' · ' + when(item.created_at)));
      if (before) node.append(el('p', '', '当前 v' + before.version + ' · ' + (task ? states[before.state] :
        titles[before.status] + ' · ' + before.body)));
      const proposed = change.state ? states[change.state] : change.archive ? '归档' : change.title + '\n' + change.body;
      node.append(el('p', 'sync-proposed', '建议 · ' + proposed), el('p', '', '依据 · ' + change.note));
      const controls = el('div', 'workflow-links');
      if (item.stale) controls.append(el('span', 'sync-alert', '卡片已更新或正在执行，请保留当前进度。'));
      else controls.append(action(task ? (item.card_id ? '改为' + states[change.state] : '新建待办') :
        change.archive ? '确认归档' : '确认并保存决策', () => decide(item.id, 'accept'), 'review-button'));
      controls.append(action('忽略', () => decide(item.id, 'dismiss')));
      node.append(controls);
      return node;
    }));
  }
  function updateButton() {
    const parts = selected().reduce((sum, it) => sum + it.row.parts, 0);
    const button = $('full-submit');
    button.disabled = busy || !preview || !parts;
    button.textContent = parts ? '归档并同步 · ' + parts + ' 批' : '开始完整同步';
  }
  function options() {
    const data = { audit: $('full-audit').checked };
    const input = $('full-refs').value.trim();
    if (input) {
      const ids = input.split(/[\s,，、]+/).map(v => v.replace(/^#/, ''));
      if (ids.length > 3 || ids.some(v => !/^[1-9]\d{0,8}$/.test(v)) || new Set(ids).size !== ids.length)
        throw new Error('请使用 1 至 3 个不同的消息编号。');
      data.refs = ids.map(Number);
    }
    return data;
  }
  async function load(focusReview = false) {
    const ticket = ++serial;
    const checked = new Set(selected().map(it => it.row.contact));
    $('full-warning').textContent = '';
    preview = null;
    updateButton();
    try {
      const result = await api('board.preview', options());
      if (ticket !== serial || !$('full-sync-dialog').open) return;
      preview = result;
      const { stats, members, references, history } = result;
      $('full-notice-text').textContent = result.notice;
      const last = history.last;
      $('full-inventory').textContent = stats.messages + ' 条消息 · ' + stats.tasks + ' 张任务卡 · ' + stats.decisions + ' 张决策卡' +
        (last ? '\n最近归档 · archives/' + last.folder + ' · ' + last.files + ' 个附件' +
          (last.missing ? ' · 缺失 ' + last.missing + ' 个' : '') : '');
      jobRows(history);
      suggestions(result);
      const list = $('full-choices');
      list.replaceChildren();
      choices = members.map(row => {
        const label = el('label', 'check-row'), check = el('input'), info = el('span');
        check.type = 'checkbox';
        check.disabled = row.busy || !row.parts;
        check.checked = !check.disabled && checked.has(row.contact);
        check.onchange = updateButton;
        const sync = history.client_sync;
        const versionLabel = sync?.needs_full_sync ? (sync.remaining?.includes(row.name) ? ' · 待同步' : ' · 本版已同步') : '';
        info.append(el('strong', '', activityName(row.name) + versionLabel + (row.busy ? ' · 忙碌' : '')),
          el('small', '', row.tasks || row.decisions ?
            row.tasks + ' 项任务 · ' + row.decisions + ' 条决策 · 其中个人记录 ' + row.personal + ' 项 · ' + row.parts + ' 批' :
            '暂无卡片 · 同步协作说明' + (references.length ? '和所选原文' : '') + ' · 1 批'));
        label.append(check, info);
        list.append(label);
        return { row, check };
      });
      if (!members.length) list.append(el('p', 'dialog-help', '尚无绑定会话，可先在本机归档。'));
      $('full-originals').replaceChildren(...references.map(r => el('p', 'dialog-help', '#' + r.id + ' · ' + r.author + ' · ' + r.excerpt)));
      updateButton();
      if (focusReview && history.pending) $('full-review').scrollIntoView({ block: 'start' });
    } catch (error) { if (ticket === serial) $('full-warning').textContent = error.message; }
  }
  function open(review = false) {
    if (busy) return;
    choices = [];
    $('full-sync-form').reset();
    $('full-notice').open = false;
    $('full-notice-text').textContent = '';
    $('full-evidence').open = false;
    $('full-review').hidden = true;
    $('full-choices').replaceChildren();
    $('full-originals').replaceChildren();
    $('full-jobs').replaceChildren();
    $('full-inventory').textContent = '正在核对当前房间…';
    $('full-sync-dialog').showModal();
    load(review);
  }
  async function submit(op, data) {
    if (busy) return;
    busy = true;
    ++serial;
    $('full-archive').disabled = $('full-check').disabled = true;
    updateButton();
    $('full-warning').textContent = '';
    try {
      const result = await api(op, data, false);
      if (op === 'board.sync') {
        $('full-sync-dialog').close();
        notify('已归档并开始完整同步 · 消息 #' + result.message_id);
      } else {
        if (op === 'board.archive') notify('已在本机归档，未发送消息。');
        if ($('full-sync-dialog').open) await load(op === 'board.review');
      }
      await refresh(true);
    } catch (error) {
      if ($('full-sync-dialog').open) $('full-warning').textContent = error.message;
      else notify(error.message);
    } finally {
      busy = false;
      $('full-archive').disabled = $('full-check').disabled = false;
      updateButton();
    }
  }
  function decide(id, action) { return submit('board.review', { id, action }); }
  function setup() {
    $('summary-full-sync').onclick = $('tasks-full-sync').onclick = $('decisions-full-sync').onclick = () => open();
    $('full-close').onclick = () => $('full-sync-dialog').close();
    $('full-check').onclick = $('full-audit').onchange = () => load();
    $('full-refs').oninput = () => {
      ++serial;
      preview = null;
      $('full-originals').replaceChildren();
      $('full-warning').textContent = '历史引用已变化，请核对原文与批次。';
      updateButton();
    };
    $('full-archive').onclick = () => submit('board.archive', {});
    $('full-sync-form').onsubmit = event => {
      event.preventDefault();
      if ($('full-submit').disabled || !preview) return;
      const recipients = selected().map(({ row }) => ({ name: row.name, contact: row.contact, signature: row.signature }));
      submit('board.sync', { ...options(), recipients });
    };
  }
  return { setup, status };
})();
