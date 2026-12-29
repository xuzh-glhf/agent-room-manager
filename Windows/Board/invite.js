// This resource is served with board.js. Keep invitation state independent of
// the board poll so an incoming message never resets the user's form.
function renderAdministration(snapshot) {
  const admin = snapshot.admin || {};
  state.directoryProgress?.(snapshot);
  $('member-total').textContent = snapshot.agents.length;
  $('ask-admin').hidden = !admin.bound;
  $('admin-permissions').hidden = !admin.bound || !snapshot.admin_policy;
  const team = $('admin-team');
  team.replaceChildren();
  function adminRow(client, profile, title, active, error) {
    const row = el('div', 'admin-row');
    const info = el('div', 'admin-info');
    const handle = client === 'Codex' ? 'RoomAdmin' : 'AntigravityRoomAdmin';
    info.append(el('strong', '', client + ' RoomAdmin'), roomAliases.get(handle) ? member(handle) : member(profile, true),
      roomAliases.button(handle));
    info.title = title || '';
    const checking = client === 'Codex' && admin.codex_checking;
    const status = el('span', 'badge admin-online' + (active ? ' connected' : ''), active ? '在线' : checking ? '检查中' : '离线');
    if (!active && error) status.title = error;
    status.setAttribute('aria-label', [client, 'RoomAdmin', status.textContent, status.title].filter(Boolean).join(' '));
    row.append(roomAliases.get(handle) ? avatar(handle) : avatar(profile, true), info, status);
    team.append(row);
  }
  if (admin.bound) {
    adminRow('Codex', admin.profile, admin.title, admin.codex_online, admin.codex_error);
    if (admin.delegate) {
      adminRow('Antigravity', admin.ag_profile, admin.ag_title, admin.ag_online);
    }
    if (admin.delegate && admin.ag_online && (admin.ag_upgrade || admin.ag_projects === false ||
      admin.ag_progress === false || admin.ag_turn_outcome === false)) {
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
      team.append(upgrade, el('small', 'admin-help', (admin.ag_upgrade ? '' :
        admin.ag_projects === false ? '接入其他 Antigravity 项目需新版。' :
          admin.ag_progress === false ? '新版可在任务执行中回传里程碑。' : '新版可在中间步骤出错后继续跟踪最终答复。') +
        '将调用两位管理员并使用模型额度。'));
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
      await_user: '待确认', clarify: '待补充', queued: '排队中', codex_ready: '待邀请', reviewing: '待取件', review_dispatch: '待接收', review_read: '判断中', forwarded: '待转交',
      ag_wait: '已转交', ag_read: '已领取', approved: '已确认', inviting: '邀请中', accepting: '等候加入',
      peer_wait: '等待同伴答复', talk_queued: '排队中', talk_busy: '等待会话空闲', talk_ready: '待连接', talk_wait: '待接收', talk_read: '已读', ag_starting: '等待接管', reconciling: '核对回执' };
    labels.contact_wait = '联系中';
    const subject = job.category === 'workbench' ? (job.mode === 'message' ? '工作台通信' : '工作台连接核对') :
      job.category === 'test' ? '双端联通测试' :
      job.category === 'connector' ? '更新 Antigravity 监听器' :
      job.category === 'directory' ? '同步 Codex 远程目录' :
      job.category === 'alignment' ? 'RoomAdmin 状态对齐 · 问候 #' + job.source :
      job.category === 'discussion' ? ({ direct: '处理消息', ask: '成员提问', discuss: '主动讨论',
        task_sync: '同步任务板', align_share: '补充进度并确认分工', align_join: '接收交接并确认分工' }[job.mode] || '成员交流') + ' · 消息 #' + job.source :
      job.category === 'members' ? '管理操作 · 消息 #' + job.source :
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
    if (job.retry_of) node.append(el('small', 'job-steps', '重试请求 #' + job.retry_of + ' · 仅此成员'));
    if (job.retry_id) foot.append(action('已重试 · 查看 #' + job.retry_id, () => showRequest(job.retry_id)));
    else if (job.can_retry) foot.append(retryButton(job.id));
    if (job.can_verify) {
      if (job.client === 'codex') node.append(el('small', 'job-steps',
        '可从原管理对话核对问候，无需重发邀请。成功后会发起分工交接并使用模型额度。'));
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
      const cancel = action(job.retry_of ? '取消本次重试' :
        job.category === 'discussion' ? '取消 #' + job.source + ' 的后续处理' : '取消请求', async () => {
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

function setupRoomPreferences() {
  const dialog = $('preferences-dialog');
  let version;
  $('preferences-open').onclick = () => {
    const settings = state.snapshot?.settings;
    if (!settings) return;
    version = settings.version;
    for (const key of ['discussion', 'onboarding']) $('preferences-' + key).checked = settings[key];
    $('preferences-error').textContent = '';
    dialog.showModal();
  };
  $('preferences-cancel').onclick = () => dialog.close();
  $('preferences-form').onsubmit = async event => {
    event.preventDefault();
    const button = event.currentTarget.querySelector('[type=submit]');
    if (button.disabled) return;
    button.disabled = true;
    try {
      await api('room.settings', { version, discussion: $('preferences-discussion').checked, onboarding: $('preferences-onboarding').checked });
      dialog.close();
      notify('已保存本房间的协作设置');
      await refresh(true);
    } catch (error) { $('preferences-error').textContent = error.message; }
    finally { button.disabled = false; }
  };
}

function setupAdminPermissions() {
  const rights = [
    ['settings', '房间设置', '调整成员讨论和入房对齐。管理权限始终由你决定。'],
    ['invite', '邀请和别名', '新建智能体、邀请已有对话，或设置普通成员的房间别名。'],
    ['projects', '跨项目邀请', '允许在当前项目之外查找并邀请已有对话。'],
    ['remote', '远程邀请', '可用 Codex Remote Control 直接邀请已有对话，也可另选 SSH。'],
    ['remove', '移除和替换', '需要用户核对变更。保留原对话和房间记录。'],
    ['tasks', '维护任务板', '按用户要求新建任务卡或更新状态。'],
    ['dispatch', '派发任务', '将指定的任务卡发给指定成员，会使用模型额度。'],
    ['decisions', '维护决策', '按用户要求记录决策，或按编号更新已有决策。']
  ];
  const dialog = $('rights-dialog');
  let selected, version;
  function dependencies() {
    selected.projects.disabled = !selected.invite.checked;
    selected.remote.disabled = !selected.invite.checked || !selected.projects.checked;
  }
  $('admin-permissions').onclick = () => {
    const policy = state.snapshot.admin_policy;
    if (!policy) return;
    selected = {};
    version = policy.version;
    $('rights-error').textContent = '';
    $('rights-list').replaceChildren(...rights.map(([key, title, detail]) => {
      const label = el('label', 'check-row');
      const input = selected[key] = el('input');
      input.type = 'checkbox';
      input.checked = policy[key];
      input.onchange = dependencies;
      const info = el('span');
      info.append(el('strong', '', title), el('small', '', detail));
      label.append(input, info);
      return label;
    }));
    dependencies();
    dialog.showModal();
  };
  $('rights-cancel').onclick = () => dialog.close();
  $('rights-form').onsubmit = async event => {
    event.preventDefault();
    const button = event.currentTarget.querySelector('[type=submit]');
    if (button.disabled) return;
    button.disabled = true;
    try {
      const values = Object.fromEntries(rights.map(([key]) => [key, selected[key].checked]));
      await api('admin.policy', { version, rights: values });
      dialog.close();
      notify('已更新本房间的管理权限');
      await refresh(true);
    } catch (error) { $('rights-error').textContent = error.message; }
    finally { button.disabled = false; }
  };
}

function setupInvitations() {
  setupAdminPermissions();
  setupRoomPreferences();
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
  let loadingProjects = false, filteredThreads = [], projectError = '', replacement = '';
  let directoryJob = 0, sendingSync = false, reloadDirectory = false, policyVersion;

  function updateDirectoryProgress(snapshot) {
    if (!dialog.open) return;
    if (snapshot.admin_policy?.version !== policyVersion) {
      dialog.close();
      notify('管理权限已变更，请重新打开邀请。');
      return;
    }
    const jobs = (snapshot.requests || []).filter(j => j.category === 'directory');
    const active = jobs.find(j => !j.ended);
    const tracked = jobs.find(j => j.id === directoryJob);
    const button = $('directory-sync');
    button.disabled = !!active || sendingSync || loadingProjects || pending;
    button.textContent = active || sendingSync ? '正在同步…' : '请 RoomAdmin 同步（消耗额度）';
    if (active) directoryJob = active.id;
    if (active || tracked) $('directory-progress').textContent = (active || tracked).detail;
    if (!active && tracked?.ended) {
      directoryJob = 0;
      if (tracked.stage === 'done') reloadDirectory = true;
    }
    if (reloadDirectory && catalog && !loadingProjects && !pending && mode === 'existing' && client.value === 'codex') {
      reloadDirectory = false;
      catalog.external = false;
      readProjects();
    }
  }
  state.directoryProgress = updateDirectoryProgress;

  $('ask-admin').onclick = () => {
    switchView('messages');
    if (!/(?<![a-z0-9_.-])@roomadmin(?![a-z0-9_-]|\.[a-z0-9_-])/i.test(roomAliases.route(draft.value)))
      draft.value = '@' + (roomAliases.get('RoomAdmin') || 'RoomAdmin') + ' ' + draft.value;
    updateAdminOptions();
    draft.focus();
    draft.setSelectionRange(draft.value.length, draft.value.length);
  };

  function selected() {
    const option = thread.selectedOptions?.[0]?.dataset;
    return mode === 'existing' && filteredThreads.find(row => row.id === thread.value &&
      (row.workspace || '') === (option?.workspace || '') && (!option?.project || option.project === projectKey(row)));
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
    const policy = state.snapshot?.admin_policy;
    const cross = $('ag-cross-project');
    $('ag-project-field').hidden = !(ag && existing && !catalog.manual);
    cross.disabled = !state.snapshot?.admin?.ag_projects || policy?.projects === false;
    if (cross.disabled) cross.checked = false;
    $('ag-project-note').textContent = policy?.projects === false ? '管理权限中已关闭跨项目邀请。' :
      cross.disabled ? '跨项目接入需连接 v1.11.0 或更高版本的监听器。' :
      '监听器会核对对话 ID，并将后续派发固定到同一个项目。';
    const separate = existing && chosen?.bridge && present;
    const replaces = existing && !chosen?.bridge && !chosen?.directory_only && currentTarget() && state.snapshot?.speakers?.some(s => s.name === profile);
    const key = replaces ? [client.value, currentTarget(), chosen?.workspace, profile].join('|') : '';
    if (key !== replacement) $('invite-replace').checked = false;
    replacement = key;
    $('replace-field').hidden = !replaces;
    let issue = '';
    if (!catalog.manual && policy?.invite === false) issue = '邀请权限已关闭。可在成员页的管理权限中调整。';
    else if (chosen?.control && !catalog.external && !loadingProjects) issue = '项目列表未完整加载，请刷新列表后再邀请。';
    else if (chosen?.directory_only) issue = loadingProjects ? '正在核对这个远程对话…' :
      '缺少对话的项目归属或模型信息。请在「Codex 远程目录」同步标题。';
    else if (chosen?.remote && policy?.remote === false) issue = '远程邀请权限已关闭。';
    else if (replaces && policy?.remove === false) issue = '该身份已有绑定，替换权限已关闭。';
    else if (replaces && !$('invite-replace').checked) issue = '该身份已有绑定，请先核对要替换的对话。';
    else if (!catalog.manual && ag && !state.snapshot.admin.delegate) issue = '请先关联 Antigravity RoomAdmin。';
    else if (!review.disabled && review.value === 'auto' && state.snapshot.admin.ag_online &&
        !state.snapshot.admin.ag_auto && !state.snapshot.admin.ag_upgrade)
      issue = '当前监听器缺少 Auto 所需的客户端环境，请在管理对话中重新连接，或选择沿用项目设置。';
    else if (!ag && existing && loadingProjects && !chosen) issue = '';
    else if (!ag && existing && !chosen && !filteredThreads.length && !$('invite-search').value.trim() &&
        catalog.projects?.some(p => p.bridge_managed && p.project_key === $('invite-project').value))
      issue = '监听器尚未列出这个项目的可邀请对话。请检查服务状态并刷新。';
    else if (!ag && existing && !chosen && !filteredThreads.length && !$('invite-search').value.trim() &&
        catalog.projects?.some(p => p.desktop && p.project_key === $('invite-project').value))
      issue = '项目已找到。可直接在聊天中请 @RoomAdmin 按项目和对话标题邀请，或同步远程目录。';
    else if (!ag && catalog.error && !chosen && (!existing || !filteredThreads.length)) issue = catalog.error;
    else if (!catalog.manual && existing && !currentTarget())
      issue = ag ? '请提供有效的对话 ID。' : thread.options.length > 1 ? '请选择要邀请的对话。' : '没有匹配的 Codex 对话。请调整项目或搜索条件。';
    else if (!model.value || !effort.value) issue = '请确认模型和推理强度。';
    else if (available && available !== 'unavailable' && !chosen && !available.split(',').includes(profile))
      issue = '当前 Antigravity 账号没有列出这个模型和强度。请核对客户端的模型列表。';
    else if (!existing && present && !catalog.manual) issue = '已有同名成员。请换一个模型或强度，或邀请已有智能体。';
    summary.replaceChildren();
    summary.hidden = !model.value || !effort.value;
    if (!summary.hidden) summary.append(avatar(profile, true), member(profile, true),
      el('small', '', separate ? '独立成员' : present ? '沿用现有身份' : '加入后显示'));
    $('invite-error').textContent = issue;
    let tip = catalog.manual ?
      '未绑定 RoomAdmin。请选择与目标一致的模型和强度，再将邀请提示发到' + (existing ? '已有对话。' : '新对话。') :
      '提交后由 Codex RoomAdmin 判断' + (ag ? '，通过 MCP 转交 Antigravity。' : '。') +
        '入房后，RoomAdmin 和每位已绑定成员会各进行一次交接，消耗模型额度。';
    if (chosen?.directory_only) tip = projectLabel(chosen) + ' / ' + chosen.title + '。同步不会发送邀请。';
    else if (chosen?.bridge) tip = projectLabel(chosen) + ' / ' + chosen.title +
      '。通过审核后，监听器会核对并自动登记这个原会话。后续消息直达该服务器，文件仍在远端编辑。' +
      (separate ? '同模型成员将保留，新成员优先使用可用的短标题作别名，可在成员页修改。' : '') + tip;
    else if (chosen?.control) tip = projectLabel(chosen) + ' / ' + chosen.title +
      '。邀请可由 RoomAdmin 通过 Remote Control 转交，可能使用管理员额度。' +
      '后续消息、引用、任务摘要和交接需要远程监听器或桌面直连工具，不经管理员转发。' + tip;
    else if (chosen) tip = (ag ? '' : projectLabel(chosen) + ' / ' + chosen.title + '。') +
      '保留原会话上下文、模型和权限。' + (chosen.remote ? '后续指令、引用和任务摘要会传给远程会话。' : '') + tip;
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
    roomWorkspaces.invitation(catalog.manual, ag, existing, chosen);
    submit.disabled = !!issue || pending || (loadingProjects && existing && !ag);
    submit.textContent = catalog.manual ? '生成邀请提示' : pending ? '提交中…' : chosen?.bridge ? '通过监听器邀请' :
      chosen?.control ? '通过 Codex 邀请' : '提交邀请';
  }

  function fillEfforts() {
    const fixed = selected();
    const preset = catalog[client.value].find(row => row.model === model.value);
    const list = fixed ? (fixed.profile ? [fixed.profile.split('-').at(-1)] : []) : (preset?.efforts || []);
    effort.replaceChildren(...list.map(name => new Option(modelLabel(model.value + '-' + name).effort, name)));
    const preferred = preset?.default_effort || 'high';
    if (list.includes(preferred)) effort.value = preferred;
    effort.disabled = !!fixed || !list.length;
    preview();
  }

  function fillModels() {
    const fixed = selected();
    const list = fixed ? (fixed.profile ? [fixed.profile.split('-').slice(0, -1).join('-')] : []) : catalog[client.value].map(row => row.model);
    model.replaceChildren(...list.map(name => new Option(modelLabel(name + '-high').title, name)));
    if (list.includes('gpt-6.3-astra')) model.value = 'gpt-6.3-astra';
    model.disabled = !!fixed || !list.length;
    const custom = mode === 'existing' && !catalog.manual && thread.value === 'custom';
    $('uuid-field').hidden = !custom;
    $('invite-uuid').disabled = !custom;
    fillEfforts();
  }

  function projectLabel(row) {
    const host = row.host_display || row.host;
    return (row.remote ? '远程 · ' + host : '本机') + ' / ' +
      (row.project || state.snapshot.admin?.project || '当前项目');
  }

  function projectKey(row) {
    return row.project_key || row.workspace || 'current';
  }

  function allThreads() {
    if (!catalog) return [];
    const rows = catalog[client.value + '_threads'] || [];
    if (client.value !== 'codex' || state.snapshot?.admin_policy?.projects === false) return rows;
    const remote = state.snapshot?.admin_policy?.remote !== false;
    return rows.concat(catalog.other_threads || [], catalog.control_threads || [], catalog.directory_threads || [])
      .filter(row => remote || !row.remote);
  }

  function fillThreads(keep) {
    const all = allThreads();
    const codex = client.value === 'codex';
    const query = $('invite-search').value.trim().toLowerCase();
    const project = $('invite-project').value;
    const group = catalog.projects?.find(p => projectKey(p) === project);
    const matches = all.filter(row => !codex || ((!project || project === projectKey(row)) &&
      (!query || [row.title, row.project, row.id, row.profile, row.host, row.host_display, row.root, activityName(row.profile)]
        .join(' ').toLowerCase().includes(query))));
    const items = matches.map(row => {
      const identity = modelLabel(row.profile || '');
      const label = row.profile ? ' · ' + [identity.title, identity.effort].filter(Boolean).join(' · ') : '';
      const prefix = row.bridge ? '监听器 · ' : row.directory_only ? '待同步 · ' :
        row.control ? 'Remote Control · ' : row.remote ? 'SSH · ' : '';
      const option = new Option(prefix + (codex && !project ? projectLabel(row) + ' / ' : '') + row.title + label, row.id);
      option.title = [row.root, row.id].filter(Boolean).join(' · ');
      option.dataset.workspace = row.workspace || '';
      option.dataset.project = projectKey(row);
      return option;
    });
    filteredThreads = matches;
    if (!codex) items.push(new Option('粘贴其他对话 ID 或链接', 'custom'));
    if (items.length !== 1 || items[0]?.value !== 'custom') items.unshift(new Option('请选择已有对话', ''));
    thread.replaceChildren(...items);
    if (keep?.id && codex) {
      const same = matches.filter(t => keep.id === t.id && projectKey(keep) === projectKey(t) &&
        (keep.directory_only || keep.workspace === t.workspace));
      if (same.length === 1) thread.selectedIndex = matches.indexOf(same[0]) + 1;
    }
    const policy = state.snapshot?.admin_policy;
    const listed = matches.filter(t => t.directory_only).length;
    const status = [];
    if (codex && !project && catalog.remote_count) status.push(catalog.remote_count + ' 个远程项目');
    status.push((matches.length - listed) + ' 个可邀请对话');
    const viaBridge = matches.filter(t => t.bridge).length;
    if (viaBridge) status.push(viaBridge + ' 个支持自动登记');
    if (listed) status.push(listed + ' 个待同步');
    $('ssh-projects').hidden = !codex || policy?.invite === false || policy?.projects === false || policy?.remote === false;
    $('invite-ssh').disabled = loadingProjects || pending;
    if (loadingProjects) status.push('正在核对连接…');
    else if (policy?.projects === false) status.push('跨项目邀请已关闭');
    else if (policy?.remote === false) status.push('远程邀请已关闭');
    else if (catalog.project_errors && (!group || group.remote)) status.push('部分主机不可用 · ' + catalog.project_errors);
    if (projectError) status.push(projectError);
    $('catalog-status').textContent = status.join(' · ');
    const info = $('desktop-directory');
    info.hidden = !codex || !catalog.desktop_count || policy?.remote === false || policy?.projects === false ||
      (!!group && (!group.desktop || group.bridge_managed));
    if (!info.hidden) {
      const at = Number(catalog.directory_at);
      const date = at ? new Date(at).toLocaleString('zh-CN', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' }) : '';
      $('directory-time').textContent = [catalog.directory_warning, date ? '标题同步于 ' + date : '尚未同步对话标题']
        .filter(Boolean).join(' · ');
    }
    fillModels();
  }

  function fillProjects(preserve = false) {
    const oldProject = preserve ? $('invite-project').value : '';
    const keep = preserve ? selected() : null;
    const list = new Map();
    const policy = state.snapshot?.admin_policy;
    if (client.value === 'codex' && policy?.projects !== false) {
      for (const p of catalog.projects || []) {
        if (!p.remote || policy?.remote !== false) list.set(projectKey(p), p);
      }
    }
    for (const row of allThreads()) if (!list.has(projectKey(row))) list.set(projectKey(row), row);
    const order = row => projectKey(row) === 'current' ? 0 : row.remote ? 1 : 2;
    const groups = [...list.values()].sort((a, b) => order(a) - order(b) ||
      projectLabel(a).localeCompare(projectLabel(b), 'zh-CN', { numeric: true }));
    const options = groups.map(p => {
      const option = new Option(projectLabel(p), projectKey(p));
      option.title = p.root || '';
      return option;
    });
    $('invite-project').replaceChildren(new Option('全部项目', ''), ...options);
    if (oldProject && list.has(oldProject)) $('invite-project').value = oldProject;
    fillThreads(keep);
  }

  async function readProjects(force = false) {
    if (!catalog || catalog.manual || loadingProjects || mode !== 'existing' || client.value !== 'codex') return;
    if (!force && (catalog.external || state.snapshot?.admin_policy?.projects === false)) return;
    const current = version;
    loadingProjects = true;
    projectError = '';
    $('refresh-projects').disabled = true;
    $('directory-sync').disabled = true;
    $('invite-ssh').disabled = true;
    $('catalog-status').textContent = '正在读取项目目录…';
    submit.disabled = true;
    try {
      if (!catalog.external && state.snapshot?.admin_policy?.remote !== false) {
        // Preview desktop projects immediately; the full catalog issues the invitation session.
        const index = await api('invite.catalog', { directory: true }).catch(() => null);
        if (current !== version) return;
        if (index?.projects && index.desktop_count) {
          catalog = { ...catalog, ...index, other_threads: (catalog.other_threads || []).filter(row => !row.control) };
          if (mode === 'existing' && client.value === 'codex') fillProjects(true);
        }
      }
      const response = await api('invite.catalog', { external: true, refresh: force, ssh: $('invite-ssh').checked });
      if (current !== version) return;
      catalog = response;
      $('invite-ssh').checked = !!catalog.includes_ssh;
    } catch (error) {
      if (current === version) {
        projectError = error.message;
        $('invite-ssh').checked = !!catalog.includes_ssh;
      }
    } finally {
      if (current === version) {
        $('refresh-projects').disabled = $('invite-ssh').disabled = loadingProjects = false;
        if (mode === 'existing' && client.value === 'codex') fillProjects(true);
        else preview();
        updateDirectoryProgress(state.snapshot);
      }
    }
  }

  function selectMode(next) {
    mode = next;
    for (const button of buttons) button.setAttribute('aria-pressed', button.value === mode ? 'true' : 'false');
    if (!catalog) return;
    const existing = mode === 'existing' && !catalog.manual;
    $('thread-field').hidden = !existing;
    $('project-filters').hidden = !existing || client.value !== 'codex';
    $('invite-search').value = '';
    fillProjects();
    if (existing) return readProjects();
  }

  $('directory-sync').onclick = async () => {
    if ($('directory-sync').disabled || sendingSync || loadingProjects || pending || !catalog?.desktop_count) return;
    sendingSync = true;
    const current = version;
    $('directory-progress').textContent = '正在提交同步请求…';
    updateDirectoryProgress(state.snapshot);
    try {
      const { request } = await api('admin.directory', { confirm: true });
      if (current === version) directoryJob = request.id;
      await refresh(true);
    } catch (error) {
      if (current === version) $('directory-progress').textContent = error.message;
    } finally {
      sendingSync = false;
      if (current === version) updateDirectoryProgress(state.snapshot);
    }
  };
  $('directory-copy').onclick = () => copyCode(
    '请只同步这台 Windows 电脑上的 Agent Room 远程对话目录。使用 Codex 桌面工具 list_projects 读取 remote-control: 主机上的远程项目。' +
    '对这些主机分别用 list_threads（mode=history、source=codex、archived=false、limit=50，按 nextCursor 翻页）读取标题元数据。' +
    '仅保留项目的 hostId、projectId、hostDisplayName 和同主机同项目对话的 id、hostId、projectId、title、model、reasoningEffort。' +
    '确认所有主机都返回完整清单后，将 {projects:[…],threads:[…]} 作为 UTF-8 JSON 从标准输入传给本机已安装的 room.exe codex-directory import --json（默认位于 %LOCALAPPDATA%\\Programs\\AgentRoom-Windows）。' +
    '不要读取对话内容、保存未加密的清单、发消息、邀请或修改客户端设置。只报告项目和对话数量。', $('directory-copy'));
  $('invite-project').onchange = () => fillThreads();
  $('invite-search').oninput = () => fillThreads();
  $('refresh-projects').onclick = () => readProjects(true);
  $('invite-ssh').onchange = () => readProjects(true);
  $('invite-replace').onchange = preview;
  $('ag-cross-project').onchange = preview;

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
    reloadDirectory = false;
    policyVersion = state.snapshot.admin_policy?.version;
    $('directory-progress').textContent = '';
    replacement = projectError = '';
    $('refresh-projects').disabled = loadingProjects = false;
    form.reset();
    $('invite-ssh').checked = false;
    selectMode('new');
    $('invite-error').textContent = '';
    $('invite-fields').hidden = $('manual-invite').hidden = true;
    $('invite-loading').hidden = $('invite-modes').hidden = submit.hidden = false;
    $('invite-cancel').textContent = '取消';
    $('copy-invite').textContent = '复制邀请提示';
    submit.disabled = true;
    submit.textContent = '提交邀请';
    dialog.showModal();
    updateDirectoryProgress(state.snapshot);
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
    if (!catalog || pending || submit.disabled || selected()?.directory_only) return;
    const input = { mode, client: client.value, target: currentTarget(), model: model.value,
      effort: effort.value, note: $('invite-note').value.trim(), session: catalog.session };
    if (!review.disabled) input.review = review.value;
    if (selected()?.workspace) input.workspace = selected().workspace;
    if (!$('ag-project-field').hidden && $('ag-cross-project').checked && !$('ag-cross-project').disabled)
      input.cross_project = true;
    if (replacement && $('invite-replace').checked) input.replace = true;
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
