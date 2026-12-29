'use strict';

// The editable scope is supplied by the service. Never infer a server from
// its label, a model name, an alias, or a path pasted by the user.
const roomWorkspaces = (() => {
  let view, draft, pending = false, previous = '', invitationTarget;
  const findMachine = id => view?.machines.find(machine => machine.id === id);
  const findMember = name => view?.members.find(actor => actor.name === name);
  const effective = (actor, machine) => !actor || actor.mode === 'inherit' ? machine.paths : actor.paths;
  const caption = machine => machine.remote ? '远程 · ' + machine.label : '本机 · Windows';
  const details = paths => paths.map((path, index) => (index ? '附加目录 ' : '主目录 ') + path).join('\n');
  const summary = paths => paths.length ? paths[0] + (paths.length > 1 ? '  ＋' + (paths.length - 1) : '') : '沿用原对话';
  const pathLine = path => {
    const node = el('span', 'workspace-path', path);
    node.dir = 'ltr';
    node.title = path;
    return node;
  };

  function icon(id) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    const use = document.createElementNS(svg.namespaceURI, 'use');
    use.setAttribute('href', '#' + id);
    svg.setAttribute('aria-hidden', 'true');
    svg.append(use);
    return svg;
  }

  function render(settings) {
    view = settings;
    $('workspace-panel').hidden = !view;
    if (!view) return;
    const key = JSON.stringify(view);
    if (previous === key) return;
    previous = key;
    $('workspace-machines').replaceChildren(...view.machines.map(machine => {
      const row = el('div', 'workspace-machine');
      const symbol = el('span', 'workspace-device');
      symbol.append(icon(machine.remote ? 'server' : 'machine'));
      const info = el('div', 'workspace-info');
      const title = el('div', 'workspace-label');
      title.append(el('strong', '', caption(machine)));
      if (machine.paths.length) title.append(el('small', '', machine.paths.length + ' 个目录'));
      const preview = pathLine(machine.paths[0] || '沿用各自的项目');
      preview.title = details(machine.paths) || '尚未设置共享目录';
      info.append(title, preview);
      const edit = action('设置', () => open(machine));
      edit.setAttribute('aria-label', '设置' + caption(machine) + '的工作目录');
      row.append(symbol, info, edit);
      return row;
    }));
    if ($('editor').open && state.editing?.type === 'task') task($('task-recipient').value);
    if ($('invitation').open && invitationTarget) invitation(...invitationTarget);
    if ($('workspace-dialog').open && draft && !pending) {
      const current = [...view.members, ...view.machines].find(item => item.id === draft.item.id);
      if (!current || current.version !== draft.item.version ||
          findMachine(draft.machine.id)?.version !== draft.machine.version) {
        draft.stale = true;
        $('workspace-save').disabled = true;
        $('project-access-toggle').disabled = true;
        $('sftp-save').disabled = $('sftp-disable').disabled = true;
        error('成员或目录已在其他窗口变化。请保留输入，关闭后重新打开。');
      }
    }
  }

  function member(container, name) {
    const actor = findMember(name);
    const machine = actor && findMachine(actor.machine);
    if (!machine) return;
    const paths = effective(actor, machine);
    const scope = actor.mode === 'custom' ? '单独设置' : actor.mode === 'native' ? '原对话' : '跟随机器';
    const button = action('', () => open(actor), 'link workspace-member');
    button.append(icon('folder'), el('span', '', paths.length ? summary(paths) : '工作目录 · ' + scope));
    if (actor.user_write) button.append(el('small', 'workspace-grant', actor.sftp ? '可写 · SFTP 接收' : '主目录可写'));
    button.title = [scope, details(paths) || actor.cwd || actor.project, actor.user_write ? '用户直接派发时主目录可写，点击可撤销' : '点击设置工作目录'].filter(Boolean).join('\n');
    button.setAttribute('aria-label', '设置' + activityName(actor.name) + '的工作目录' + (actor.user_write ? '，已授权主目录写入' : ''));
    container.append(button);
    if (actor.can_contact || actor.workbenches?.length) {
      const count = actor.workbenches?.filter(item => item.verified).length || 0;
      container.append(action('联系工作台' + (count ? ' · ' + count : ''), () => openWorkbench(actor), 'link workspace-member'));
    }
  }

  function openWorkbench(actor) {
    const dialog = $('workbench-dialog'), select = $('workbench-target');
    const status = message => { $('workbench-error').textContent = message || ''; };
    const load = $('workbench-load'), link = $('workbench-link');
    let waiting = false;
    function controls(on) {
      waiting = on;
      for (const node of dialog.querySelectorAll('button,select')) node.disabled = on;
      link.disabled = on || !select.value;
    }
    $('workbench-sender').textContent = '发信成员 · ' + activityName(actor.name) + ' · ' + actor.project;
    $('workbench-close').onclick = () => dialog.close();
    dialog.oncancel = e => { if (waiting) e.preventDefault(); };
    $('workbench-choice').hidden = true;
    load.hidden = !actor.can_contact;
    select.replaceChildren(new Option('请选择已有对话', ''));
    const apply = async (op, data) => {
      if (waiting) return;
      controls(true);
      status();
      try {
        const result = await api('workbench.' + op, { id: actor.id, binding: actor.binding, confirm: true, ...data });
        dialog.close();
        notify(result.request ? '已提交工作台联系请求 #' + result.request.id + '，请查看请求记录。' : '已解除工作台联系。');
        refresh(true);
      } catch (err) { status(err.message || '未核实结果，请查看请求记录后再试。'); }
      finally { controls(false); }
    };
    $('workbench-list').replaceChildren(...(actor.workbenches || []).map(item => {
      const row = el('div');
      row.append(el('strong', '', item.title + ' · ' + (!item.online ? '离线' : item.verified ? '已验证' : '待验证')));
      if (actor.can_contact) row.append(action('核对通信', () => apply('check', { route: item.route })));
      row.append(action('解除联系', () => apply('unlink', { route: item.route })));
      return row;
    }));
    load.onclick = async () => {
      if (waiting) return;
      controls(true);
      status();
      load.textContent = '正在核对监听器目录…';
      $('workbench-choice').hidden = true;
      try {
        const catalog = await api('invite.catalog', { external: true, refresh: true, ssh: false });
        const linked = new Set((actor.workbenches || []).map(item => item.work_target).filter(Boolean));
        const list = (catalog.other_threads || []).filter(t => t.bridge && t.work_scope === actor.machine &&
          !t.in_room && !linked.has(t.work_target));
        if (!list.length) throw new Error('此监听器下没有可新增的对话。已入房或已关联的工作台不在列表内。');
        select.replaceChildren(new Option('请选择已有对话', ''), ...list.map((t, i) =>
          new Option(t.project + ' · ' + t.title + ' · ' + t.id.slice(-6), String(i + 1))));
        select.onchange = () => { link.disabled = !select.value; };
        link.onclick = () => {
          const target = list[Number(select.value) - 1];
          if (target) apply('link', { session: catalog.session, workspace: target.workspace, target: target.id,
            title: target.title, profile: target.profile });
        };
        $('workbench-choice').hidden = false;
      } catch (err) { status(err.message || '目录暂时不可用。'); }
      finally { load.textContent = '选择同机 Codex 对话'; controls(false); }
    };
    status();
    controls(false);
    dialog.showModal();
  }

  function preview(id, title, paths, fallback, note = '') {
    const box = $(id);
    box.hidden = !title;
    box.replaceChildren();
    if (!title) return;
    const info = el('div', 'workspace-info');
    info.append(el('strong', '', title));
    if (paths.length > 1) {
      const all = el('details');
      const first = el('summary', '', summary(paths));
      first.title = details(paths);
      all.append(first, ...paths.slice(1).map(pathLine));
      info.append(all);
    } else info.append(pathLine(paths[0] || fallback));
    if (note) info.append(el('small', '', note));
    box.append(icon('folder'), info);
  }

  function task(name) {
    const actor = findMember(name);
    const machine = actor && findMachine(actor.machine);
    const toggle = $('task-write');
    if (!actor?.can_write_task || toggle.dataset.binding !== actor.binding) toggle.checked = false;
    toggle.dataset.binding = actor?.binding || '';
    $('task-write-label').hidden = !actor?.can_write_task;
    if (!machine) return preview('task-workspace');
    preview('task-workspace', caption(machine) + ' · ' + (actor.mode === 'custom' ? '单独设置' : '工作目录'),
      effective(actor, machine), actor.cwd || '沿用原对话',
      actor.user_write ? '本次可写入已授权的主目录。附加目录沿用原权限。' : '');
  }

  function invitation(manual, ag, existing, chosen) {
    invitationTarget = [manual, ag, existing, chosen];
    if (manual || !view || (!ag && existing && (!chosen || chosen.directory_only))) return preview('invite-workspace');
    const remote = !!chosen?.remote;
    const machine = findMachine(remote ? chosen.work_scope : 'local');
    const native = !existing && !ag;
    const fallback = native ? machine?.project : !remote && !ag && chosen?.root;
    const title = remote ? '远程 · ' + (machine?.label || chosen.host_display || chosen.host || '原项目') : '本机';
    preview('invite-workspace', title + ' · 工作目录', machine?.paths || [],
      fallback || (ag && !existing ? '沿用 Antigravity 项目' : '沿用原对话'),
      native ? '新对话以主目录启动，附加目录交给 Codex 处理。' :
        '保留客户端原项目和权限。目录随任务发送，入房后可单独设置。');
  }

  function error(message = '') {
    $('workspace-error').textContent = message;
  }

  function feedback(message = '') {
    $('workspace-feedback').textContent = message;
  }

  function editable() {
    return !draft.personal || draft.mode === 'custom';
  }

  function open(item) {
    const personal = !!item.machine;
    const machine = personal ? findMachine(item.machine) : item;
    if (!machine) return;
    const mode = personal ? item.mode : 'custom';
    draft = { item, machine, personal, mode, paths: [...effective(personal && item, machine)], stale: false };
    const { remote } = machine;
    $('workspace-symbol').replaceChildren(icon(remote ? 'server' : 'machine'));
    $('workspace-target').textContent = personal ? activityName(item.name) : caption(machine);
    const affected = view.members.filter(a => a.machine === machine.id && a.mode === 'inherit').length;
    $('workspace-audience').textContent = personal
      ? caption(machine) + ' · ' + (item.cwd || item.project || '原项目')
      : '本房间 ' + affected + ' 位成员跟随此设置，新加入的同机成员也会沿用。';
    $('workspace-modes').hidden = !personal;
    $('workspace-pick').hidden = remote;
    $('workspace-input').placeholder = remote ? '例如 /srv/project 或 /data/outputs' : '例如 D:\\Projects\\app 或 D:\\Data';
    $('workspace-hint').textContent = '每行一个绝对路径，最多 ' + view.limit + ' 个。' +
      (remote ? '远程路径由成员接到任务后核实。' : '可按 Ctrl 多选文件夹。');
    $('workspace-effect').textContent = (personal || remote ? '下次派发时生效。' :
      '新建本机 Codex 对话会使用这些目录启动。') +
      '仅设置目录不会扩大权限。修改生效目录会撤销对应的项目写入授权。';
    $('workspace-input').value = '';
    prepareSftp(item);
    $('workspace-save').disabled = false;
    error();
    feedback();
    draw();
    $('workspace-dialog').showModal();
    if (editable()) $('workspace-input').focus({ preventScroll: true });
    else $('workspace-modes').querySelector('[aria-pressed="true"]').focus();
  }

  function draw() {
    const canEdit = editable();
    const paths = canEdit ? draft.paths : draft.mode === 'inherit' ? draft.machine.paths : [];
    const list = $('workspace-list');
    list.replaceChildren();
    for (const button of $('workspace-modes').children) {
      button.setAttribute('aria-pressed', String(button.dataset.wmode === draft.mode));
    }
    $('workspace-add').hidden = !canEdit;
    $('workspace-reset').hidden = draft.personal ? draft.mode === 'inherit' : !paths.length;
    $('workspace-reset').textContent = draft.personal ? '跟随机器' : '清空目录';
    drawAccess();
    if (!paths.length) {
      const info = el('p', 'workspace-original');
      const original = draft.personal ? draft.item.cwd : draft.machine.project;
      info.append(document.createTextNode(draft.personal ? '使用会话原项目' : '未设置时沿用各自的项目'));
      if (original) info.append(pathLine((draft.personal ? '' : '新建 Codex · ') + original));
      list.append(info);
    }
    paths.forEach((path, index) => {
      const row = el('div', 'workspace-path-row');
      row.append(el('small', index ? '' : 'main-root', index ? '附加目录' : '主目录'), pathLine(path));
      if (canEdit) {
        if (index) {
          const first = action('设为主目录', () => {
            draft.paths.unshift(...draft.paths.splice(index, 1));
            error();
            feedback('已置于首位，保存后生效。');
            draw();
            list.scrollTop = 0;
            list.querySelector('button')?.focus();
          });
          first.setAttribute('aria-label', '将 ' + path + ' 设为主目录');
          row.append(first);
        }
        const remove = action('', () => {
          draft.paths.splice(index, 1);
          error();
          feedback(!index && draft.paths.length ? '下一项已成为主目录。' : '已从列表移除。磁盘文件不受影响。');
          draw();
          (list.children[Math.min(index, paths.length - 1)]?.querySelector('.workspace-remove') ||
            $('workspace-input')).focus();
        }, 'link workspace-remove');
        remove.append(icon('receipt-close'));
        remove.title = '移除目录';
        remove.setAttribute('aria-label', '移除 ' + path);
        row.append(remove);
      }
      list.append(row);
    });
  }

  function savedSelection() {
    if (!draft?.personal || draft.item.mode !== draft.mode || draft.stale) return false;
    return !editable() || (!$('workspace-input').value.trim() &&
      JSON.stringify(draft.paths) === JSON.stringify(draft.item.paths));
  }

  function drawAccess() {
    const box = $('project-access');
    draft.confirmGrant = false;
    const actor = draft.item;
    box.hidden = !draft.personal || actor.client !== 'codex' || draft.machine.remote;
    $('sftp-panel').hidden = box.hidden || !actor.user_write || !savedSelection();
    if (box.hidden) return;
    const enabled = !!actor.user_write;
    box.dataset.enabled = String(enabled);
    const saved = savedSelection();
    $('project-access-state').textContent = enabled ? '已启用' : '沿用原权限';
    $('project-access-path').textContent = actor.can_write_user ? effective(actor, draft.machine)[0] : '';
    $('project-access-note').textContent = !saved || !actor.can_write_user
      ? (enabled ? '更改目录将自动撤销授权。' : '') + '请先保存主目录，重新打开后再授权。'
      : '仅限你直接发送的消息和派发的任务。文件写入实际主目录，原会话权限不变。其他成员、管理员派发和讨论不获得项目写权限。' +
        (enabled ? '撤销后新回合不再获权，已开始的编辑不会回滚。撤销写入会同时关闭 SFTP 接收。' : '保留 Codex 沙箱和审批。');
    const toggle = $('project-access-toggle');
    toggle.hidden = !saved || !actor.can_write_user;
    toggle.disabled = pending || draft.stale;
    toggle.textContent = enabled ? '撤销写入授权' : '授权主目录写入';
  }

  function prepareSftp(actor) {
    const config = actor.sftp;
    const panel = $('sftp-panel');
    panel.open = false;
    panel.dataset.enabled = String(!!config);
    $('sftp-state').textContent = config ? '已启用 · ' + config.inbox : actor.sftp_expired ? '需重新授权' : '未启用';
    $('sftp-route').textContent = config ? config.login + '@' + config.address + ' → ' + config.inbox : '';
    $('sftp-address').value = config?.address || '';
    $('sftp-port').value = config?.port || 22;
    $('sftp-login').value = config?.login || '';
    $('sftp-pin').value = config?.fingerprint || '';
    $('sftp-roots').value = config?.sources.join('\n') || '';
    $('sftp-inbox').value = config?.inbox || '中转文件';
    const partners = $('sftp-partner');
    partners.replaceChildren(new Option('仅限我直接派发', ''));
    for (const member of view.members.filter(m => findMachine(m.machine)?.remote))
      partners.add(new Option(activityName(member.name) + ' · ' + member.project, member.id));
    partners.value = config?.partner || '';
    if (partners.selectedIndex < 0) {
      partners.selectedIndex = 0;
      $('sftp-state').textContent = '原交接人已离开 · 仅本人派发';
    }
    $('sftp-save').textContent = config ? '更新接收授权' : '启用接收';
    $('sftp-disable').hidden = !config && !actor.sftp_expired;
    $('sftp-save').disabled = $('sftp-disable').disabled = false;
  }

  async function saveSftp(enabled) {
    if (pending || !savedSelection() || !draft.item.user_write) return;
    const actor = draft.item;
    const route = enabled ? {
      address: $('sftp-address').value.trim(), port: Number($('sftp-port').value),
      login: $('sftp-login').value.trim(), fingerprint: $('sftp-pin').value.trim(),
      sources: $('sftp-roots').value.split('\n').map(s => s.trim()).filter(Boolean),
      inbox: $('sftp-inbox').value.trim(), partner: $('sftp-partner').value
    } : undefined;
    busy(true);
    error();
    try {
      await api('workspaces.sftp', { id: actor.id, version: actor.version, binding: actor.binding,
        primary: effective(actor, draft.machine)[0], machine_version: draft.machine.version, enabled, route });
      $('workspace-dialog').close();
      notify(enabled ? '已为该成员启用 SFTP 接收。' : 'SFTP 已关闭，项目写入授权保留。');
      refresh(true);
    } catch (err) {
      error(err.message || '无法确认接收设置，请刷新后核对。');
      $('workspace-error').scrollIntoView({ block: 'nearest' });
    } finally { busy(false); }
  }

  function setMode(mode) {
    draft.mode = mode;
    error();
    feedback();
    draw();
  }

  function add(paths) {
    const remote = draft.machine.remote;
    const normalize = path => remote ? path.replace(/\/+$/, '') : path.replace(/\//g, '\\').replace(/\\+$/, '').toLowerCase();
    const seen = new Set(draft.paths.map(normalize));
    const next = [];
    let duplicates = 0;
    for (const raw of paths) {
      // Windows Explorer's "Copy as path" wraps each item in quotes.
      const text = raw.trim();
      const path = !remote && /^".*"$/.test(text) ? text.slice(1, -1) : text;
      if (!path) continue;
      if (remote ? !/^\/[^/]/.test(path) : !/^[A-Za-z]:[\\/].+/.test(path)) {
        error(remote ? '请填写远程 Linux 绝对路径，例如 /srv/project。' : '请填写本机文件夹的完整路径，例如 D:\\Projects\\app。');
        return false;
      }
      const key = normalize(path);
      if (seen.has(key)) { duplicates++; continue; }
      seen.add(key);
      next.push(path);
    }
    if (draft.paths.length + next.length > view.limit) {
      error('最多可设置 ' + view.limit + ' 个目录，请减少后再添加。');
      return false;
    }
    draft.paths.push(...next);
    error();
    feedback(duplicates ? '已忽略 ' + duplicates + ' 个重复目录。' : '');
    draw();
    const list = $('workspace-list');
    if (next.length) list.scrollTop = list.scrollHeight;
    return true;
  }

  function appendInput() {
    const input = $('workspace-input');
    if (!add(input.value.split(/\r\n?|\n/))) { input.focus(); return false; }
    input.value = '';
    return true;
  }

  function busy(on) {
    pending = on;
    $('workspace-form').setAttribute('aria-busy', String(on));
    for (const control of $('workspace-form').querySelectorAll('button,textarea,input,select')) control.disabled = on;
    $('workspace-save').disabled = on || !!draft?.stale;
    $('project-access-toggle').disabled = on || !!draft?.stale;
  }

  function setup() {
    const dialog = $('workspace-dialog');
    const input = $('workspace-input');
    input.oninput = () => { if (draft) drawAccess(); };
    $('sftp-save').onclick = () => saveSftp(true);
    $('sftp-disable').onclick = () => saveSftp(false);
    $('sftp-panel').onkeydown = event => {
      if (event.key === 'Enter' && event.target.tagName === 'INPUT') event.preventDefault();
    };
    $('project-access-toggle').onclick = async () => {
      if (pending || !savedSelection() || !draft.item.can_write_user) return;
      const actor = draft.item;
      if (!actor.user_write && !draft.confirmGrant) {
        draft.confirmGrant = true;
        $('project-access-toggle').textContent = '确认授权给此成员';
        $('project-access-note').textContent = '授权后，本成员可在处理你今后的消息和任务时写入上方主目录，直至撤销或目录变更。附加目录不扩权。如需放弃，点击取消。';
        return;
      }
      const enabled = !actor.user_write;
      busy(true);
      error();
      try {
        await api('workspaces.access', { id: actor.id, version: actor.version, binding: actor.binding,
          primary: effective(actor, draft.machine)[0], machine_version: draft.machine.version, enabled });
        dialog.close();
        notify(enabled ? '已为此成员启用主目录写入。' : '已撤销此成员的项目写入授权。');
        refresh(true);
      } catch (err) {
        drawAccess();
        error(err.message || '未收到授权结果，请重新打开核对。');
      } finally { busy(false); }
    };
    $('workspace-close').onclick = $('workspace-cancel').onclick = () => dialog.close();
    dialog.oncancel = event => { if (pending) event.preventDefault(); };
    dialog.onclose = () => { draft = null; };
    for (const button of $('workspace-modes').children) {
      button.onclick = () => setMode(button.dataset.wmode);
    }
    $('workspace-append').onclick = () => {
      if (input.value.trim()) appendInput();
      else error('请填写目录后添加。');
      input.focus();
    };
    input.onkeydown = event => {
      if (event.key === 'Enter' && !event.isComposing && !event.shiftKey && !event.ctrlKey) {
        event.preventDefault();
        if (input.value.trim()) appendInput();
      }
    };
    $('workspace-pick').onclick = async () => {
      if (pending || !editable() || draft.machine.remote || (input.value.trim() && !appendInput())) return;
      busy(true);
      error();
      feedback('请在 Windows 窗口中选择文件夹…');
      try {
        const result = await api('workspaces.pick');
        feedback();
        if (result.paths.length) add(result.paths);
      } catch (err) {
        feedback();
        error(err.message || '无法选择文件夹，请粘贴绝对路径。');
      } finally { busy(false); }
    };
    $('workspace-reset').onclick = () => {
      input.value = '';
      if (draft.personal) setMode('inherit');
      else {
        draft.paths.length = 0;
        setMode('custom');
        feedback('保存后沿用原项目。磁盘文件不受影响。');
      }
    };
    $('workspace-form').onsubmit = async event => {
      event.preventDefault();
      if (pending || draft.stale) return;
      if (editable() && input.value.trim() && !appendInput()) return;
      const paths = editable() ? draft.paths : [];
      if (draft.personal && draft.mode === 'custom' && !paths.length) {
        error('请先添加目录，或选择「沿用原对话」。');
        input.focus();
        return;
      }
      const mode = draft.personal ? draft.mode : paths.length ? 'custom' : 'native';
      const { id, version } = draft.item;
      busy(true);
      error();
      feedback();
      try {
        await api('workspaces.save', { id, version, mode, paths, machine_version: draft.machine.version });
        dialog.close();
        notify('工作目录已保存，将用于后续任务。');
        refresh(true);
      } catch (err) {
        error(err.message || '未收到保存确认，请重新打开设置核对。');
      } finally { busy(false); }
    };
  }

  const binding = name => findMember(name)?.binding;
  return { setup, render, member, task, invitation, binding };
})();
