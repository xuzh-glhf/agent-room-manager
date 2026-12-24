// This resource is served with board.js. Keep invitation state independent of
// the board poll so an incoming message never resets the user's form.
function renderAdministration(snapshot) {
  const admin = snapshot.admin || {};
  $('member-total').textContent = snapshot.agents.length;
  $('ask-admin').hidden = !admin.bound;
  const team = $('admin-team');
  team.replaceChildren();
  function adminRow(client, profile, title, active) {
    const row = el('div', 'admin-row');
    const info = el('div', 'admin-info');
    info.append(el('strong', '', client + ' RoomAdmin'), member(profile));
    info.title = title || '';
    const status = el('span', 'badge admin-online' + (active ? ' connected' : ''), active ? '在线' : '离线');
    status.setAttribute('aria-label', client + ' RoomAdmin ' + status.textContent);
    row.append(avatar(profile), info, status);
    team.append(row);
  }
  if (admin.bound) {
    adminRow('Codex', admin.profile, admin.title, admin.codex_online);
    if (admin.delegate) {
      adminRow('Antigravity', admin.ag_profile, admin.ag_title, admin.ag_online);
    }
    if (admin.delegate && admin.ag_upgrade) {
      const upgrade = action('更新监听器', async () => {
        if (upgrade.disabled) return;
        upgrade.disabled = true;
        try {
          await api('admin.upgrade');
          notify('已提交监听器升级请求。');
          await refresh(true);
        } catch (error) { notify(error.message); upgrade.disabled = false; }
      });
      upgrade.disabled = snapshot.requests.some(j => j.category === 'connector' && !j.ended);
      if (upgrade.disabled) upgrade.textContent = '正在更新监听器…';
      team.append(upgrade, el('small', 'admin-help', '将调用两位管理员并使用模型额度。'));
    }
    if (admin.delegate && (!admin.ag_online || !admin.ag_auto) && admin.reconnect) {
      const restore = action('复制 Antigravity 连接命令', () => copyCode(admin.reconnect));
      restore.title = '在指定的 Antigravity 管理对话的托管后台终端运行，并保留该终端';
      team.append(restore);
    }
  } else {
    team.append(el('p', 'admin-help', admin.error || '此房间尚未绑定 RoomAdmin。可以先复制邀请提示，交给目标对话确认。'),
      action('查看接入说明 →', () => switchView('guide')));
  }
  const jobs = (snapshot.requests || []).map(job => {
    const node = el('article', 'job');
    node.id = 'request-' + job.id;
    node.tabIndex = -1;
    const heading = el('div', 'job-title');
    const labels = { done: '已完成', joined: '已加入', declined: '未接受', cancelled: '已取消', failed: '未完成',
      queued: '排队中', codex_ready: '待邀请', reviewing: '待取件', review_dispatch: '待接收', review_read: '判断中', forwarded: '待转交',
      ag_wait: '已转交', ag_read: '已领取', approved: '已确认', inviting: '邀请中', accepting: '等候加入',
      talk_queued: '排队中', talk_ready: '待连接', talk_wait: '待接收', talk_read: '已读', ag_starting: '等待接管', reconciling: '核对回执' };
    const subject = job.category === 'test' ? '双端联通测试' :
      job.category === 'connector' ? '更新 Antigravity 监听器' :
      job.category === 'alignment' ? 'RoomAdmin 状态对齐 · 问候 #' + job.source :
      job.category === 'discussion' ? ({ direct: '处理消息', light: '少量讨论', deep: '大量讨论',
        align_share: '补充进度并确认分工', align_join: '接收交接并确认分工' }[job.mode] || '自动讨论') + ' · 消息 #' + job.source :
      job.category === 'members' ? '成员管理 · 消息 #' + job.source :
      job.category === 'mention' ? '提及 RoomAdmin · 消息 #' + job.source :
      (job.mode === 'new' ? '新建智能体' : job.mode === 'resume' ? '恢复空会话邀请' : '邀请已有智能体');
    const badge = el('span', 'badge', labels[job.stage] || job.stage);
    if (['done', 'joined'].includes(job.stage)) badge.classList.add('connected');
    if (['failed', 'declined'].includes(job.stage)) badge.classList.add('warning');
    const signal = snapshot.activity?.find(item => item.job === job.id);
    heading.append(el('strong', '', subject), signal && signal.state !== 'waiting' ? activityBadge(signal.state) : badge);
    node.append(heading);
    if (job.profile) {
      const target = el('div', 'job-target');
      target.append(member(job.profile), el('span', '', job.client === 'codex' ? 'Codex' :
        'Antigravity' + (job.review === 'auto' ? ' · Auto' : job.review === 'inherit' ? ' · 沿用项目设置' : '')));
      node.append(target);
    }
    node.append(el('p', '', job.detail));
    if (job.mcp?.length) {
      const steps = job.mcp.map(event => (event.client === 'codex' ? 'Codex' : 'Antigravity') + ' ' +
        ({ room_admin_inbox: '取件', room_admin_route: '判断', room_admin_receipt: '回执' }[event.tool] || event.tool));
      const line = el('small', 'job-steps', steps.join(' → '));
      line.title = job.mcp.map(event => time(event.created_at) + ' · ' + event.tool).join('\n');
      node.append(line);
    }
    const foot = el('div', 'job-foot');
    foot.append(el('time', '', '#' + job.id + ' · ' + time(job.updated_at)));
    if (job.can_verify) {
      const verify = action('核对回执并继续入房', async () => {
        verify.disabled = true;
        try { await api('invite.verify', { id: job.id, align: true }); await refresh(true); }
        catch (error) { notify(error.message); }
        finally { verify.disabled = false; }
      });
      verify.title = '不重发邀请。核对到入房问候后，会继续发起交接并使用模型额度。';
      foot.append(verify);
    }
    if (!job.ended) {
      const cancel = action(job.category === 'discussion' ? '取消 #' + job.source + ' 的后续处理' : '取消请求', async () => {
        cancel.disabled = true;
        try { await api('request.cancel', { id: job.id }); await refresh(true); }
        catch (error) { notify(error.message); }
        finally { cancel.disabled = false; }
      });
      foot.append(cancel);
    }
    node.append(foot);
    return node;
  });
  if (!jobs.length) jobs.push(el('p', 'admin-help', '暂无请求。邀请或提及 RoomAdmin 后，处理进度会显示在这里。'));
  $('request-list').replaceChildren(...jobs);
}

function setupInvitations() {
  const dialog = $('invitation');
  const form = $('invite-form');
  const client = $('invite-client');
  const thread = $('invite-thread');
  const model = $('invite-model');
  const effort = $('invite-effort');
  const review = $('invite-review');
  const submit = $('invite-confirm');
  const buttons = $('invite-modes').querySelectorAll('button');
  let catalog, mode, version = 0, pending = false;

  $('ask-admin').onclick = () => {
    switchView('messages');
    if (!/(?<![a-z0-9_.-])@roomadmin(?![a-z0-9_-]|\.[a-z0-9_-])/i.test(draft.value))
      draft.value = '@RoomAdmin ' + draft.value;
    updateAdminOptions();
    draft.focus();
    draft.setSelectionRange(draft.value.length, draft.value.length);
  };

  function selected() {
    return mode === 'existing' && catalog?.[client.value + '_threads']?.find(row => row.id === thread.value);
  }

  function currentTarget() {
    if (mode !== 'existing' || catalog.manual) return '';
    if (thread.value !== 'custom') return thread.value;
    const value = $('invite-uuid').value.trim();
    const id = /^(?:https?:\/\/(?:127\.0\.0\.1|localhost)(?::\d+)?\/c\/)?([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})(?:\?.*)?$/i.exec(value);
    return id?.[1].toLowerCase() || '';
  }

  function preview() {
    const summary = $('invite-summary');
    const chosen = selected();
    const ag = client.value === 'antigravity';
    const existing = mode === 'existing';
    $('review-field').hidden = review.disabled = !ag || existing || catalog.manual;
    const profile = model.value + '-' + effort.value;
    const available = !catalog.manual && ag && state.snapshot.admin.ag_online && !state.snapshot.admin.ag_upgrade &&
      state.snapshot.admin.ag_models;
    const present = state.snapshot?.agents.some(a => a.name === profile);
    let issue = '';
    if (!catalog.manual && ag && !state.snapshot.admin.delegate) issue = '请先关联 Antigravity RoomAdmin。';
    else if (!review.disabled && review.value === 'auto' && state.snapshot.admin.ag_online &&
        !state.snapshot.admin.ag_auto && !state.snapshot.admin.ag_upgrade)
      issue = '当前监听器缺少 Auto 所需的客户端环境，请在管理对话中重新连接，或选择沿用项目设置。';
    else if (!ag && catalog.error && !chosen && (!model.value || existing)) issue = catalog.error;
    else if (!catalog.manual && existing && !currentTarget())
      issue = ag ? '请提供有效的对话 ID。' : thread.options.length > 1 ? '请选择要邀请的对话。' : '此项目中还没有可邀请的 Codex 对话。';
    else if (!model.value || !effort.value) issue = '请确认模型和推理强度。';
    else if (available && available !== 'unavailable' && !chosen && !available.split(',').includes(profile))
      issue = '当前 Antigravity 账号没有列出这个模型和强度。请核对客户端的模型列表。';
    else if (!existing && present && !catalog.manual) issue = '已有同名成员。请换一个模型或强度，或邀请已有智能体。';
    summary.replaceChildren();
    summary.hidden = !model.value || !effort.value;
    if (!summary.hidden) summary.append(avatar(profile), member(profile),
      el('small', '', present ? '沿用现有身份' : '加入后显示'));
    $('invite-error').textContent = issue;
    let tip = catalog.manual ?
      '未绑定 RoomAdmin。请选择与目标一致的模型和强度，再将邀请提示发到' + (existing ? '已有对话。' : '新对话。') :
      '提交后由 Codex RoomAdmin 判断' + (ag ? '，通过 MCP 转交 Antigravity。' : '。') +
        '入房后，RoomAdmin 和每位已绑定成员会各进行一次交接，消耗模型额度。';
    if (chosen) tip = '沿用此对话的模型和强度。' + tip;
    else if (ag && existing && !catalog.manual) tip = '请按目标对话当前的实际模型和强度填写。' + tip;
    if (!review.disabled && review.value === 'auto') {
      tip += '只为这个新对话设置 Auto，敏感操作仍可能需要你确认。';
      if (state.snapshot.admin.ag_upgrade && !state.snapshot.admin.ag_auto)
        tip += '旧版监听需要升级。确认后将提示管理对话启动新版，或在成员页复制连接命令。';
    }
    if (ag && existing) tip += '已有对话的审核权限保持不变。';
    if (ag && !catalog.manual && state.snapshot.admin.delegate && !state.snapshot.admin.ag_online)
      tip += '当前待连接，请在 15 分钟内连接。';
    $('invite-tip').textContent = tip;
    submit.disabled = !!issue || pending;
    submit.textContent = catalog.manual ? '生成邀请提示' : pending ? '提交中…' : '提交邀请';
  }

  function fillEfforts() {
    const fixed = selected();
    const preset = catalog[client.value].find(row => row.model === model.value);
    const list = fixed ? [fixed.profile.split('-').at(-1)] : (preset?.efforts || []);
    effort.replaceChildren(...list.map(name => new Option(memberLabel(model.value + '-' + name).effort, name)));
    const preferred = preset?.default_effort || 'high';
    if (list.includes(preferred)) effort.value = preferred;
    effort.disabled = !!fixed || !list.length;
    preview();
  }

  function fillModels() {
    const fixed = selected();
    const list = fixed ? [fixed.profile.split('-').slice(0, -1).join('-')] : catalog[client.value].map(row => row.model);
    model.replaceChildren(...list.map(name => new Option(memberLabel(name + '-high').title, name)));
    if (list.includes('gpt-6.3-astra')) model.value = 'gpt-6.3-astra';
    model.disabled = !!fixed || !list.length;
    const custom = mode === 'existing' && !catalog.manual && thread.value === 'custom';
    $('uuid-field').hidden = !custom;
    $('invite-uuid').disabled = !custom;
    fillEfforts();
  }

  function selectMode(next) {
    mode = next;
    for (const button of buttons) button.setAttribute('aria-pressed', button.value === mode ? 'true' : 'false');
    if (!catalog) return;
    const existing = mode === 'existing' && !catalog.manual;
    $('thread-field').hidden = !existing;
    const threads = catalog[client.value + '_threads'];
    const items = threads.map(row => new Option(row.title + ' · ' + memberLabel(row.profile).effort, row.id));
    if (client.value === 'antigravity') items.push(new Option('粘贴其他对话 ID 或链接', 'custom'));
    if (items.length !== 1 || items[0]?.value !== 'custom') items.unshift(new Option('请选择已有对话', ''));
    thread.replaceChildren(...items);
    fillModels();
  }

  for (const button of buttons) button.onclick = () => selectMode(button.value);
  client.onchange = () => selectMode(mode);
  thread.onchange = fillModels;
  model.onchange = fillEfforts;
  effort.onchange = preview;
  review.onchange = preview;
  $('invite-uuid').oninput = preview;
  $('invite-close').onclick = $('invite-cancel').onclick = () => dialog.close();
  dialog.onclose = () => { ++version; };
  $('copy-invite').onclick = async () => {
    const field = $('manual-text');
    try { await navigator.clipboard.writeText(field.value); $('copy-invite').textContent = '已复制'; }
    catch { field.select(); $('invite-error').textContent = '请按 Ctrl + C 复制选中的邀请提示。'; }
  };
  $('invite').onclick = async () => {
    if (pending || !state.snapshot) return;
    const current = ++version;
    catalog = null;
    form.reset();
    selectMode('new');
    $('invite-error').textContent = '';
    $('invite-fields').hidden = $('manual-invite').hidden = true;
    $('invite-loading').hidden = $('invite-modes').hidden = submit.hidden = false;
    $('invite-cancel').textContent = '取消';
    $('copy-invite').textContent = '复制邀请提示';
    submit.disabled = true;
    submit.textContent = '提交邀请';
    dialog.showModal();
    try {
      const response = await api('invite.catalog');
      if (current !== version) return;
      catalog = response;
      $('invite-fields').hidden = false;
      selectMode(mode);
    } catch (error) {
      if (current === version) $('invite-error').textContent = error.message;
    } finally { if (current === version) $('invite-loading').hidden = true; }
  };
  form.onsubmit = async event => {
    event.preventDefault();
    if (!catalog || pending || submit.disabled) return;
    const input = { mode, client: client.value, target: currentTarget(), model: model.value,
      effort: effort.value, note: $('invite-note').value.trim(), session: catalog.session };
    if (!review.disabled) input.review = review.value;
    pending = true;
    submit.disabled = true;
    submit.textContent = '提交中…';
    try {
      const { request } = await api('invite.add', input);
      if (request.manual) {
        $('invite-fields').hidden = $('invite-modes').hidden = submit.hidden = true;
        $('manual-text').value = request.prompt;
        $('manual-invite').hidden = false;
        $('invite-cancel').textContent = '完成';
      } else {
        dialog.close();
        notify('邀请已提交，等待 Codex RoomAdmin 判断');
        await refresh(true);
      }
    } catch (error) {
      $('invite-error').textContent = error.message;
      submit.disabled = false;
      submit.textContent = '重新提交';
    } finally { pending = false; }
  };
}
