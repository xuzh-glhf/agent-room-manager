// Optional Chromium smoke test. This runs against the packaged assets with
// a local fixture, never against a real room or model.
'use strict';

(() => {
  const root = document.getElementById.bind(document);
  const calls = [];

  window.fetch = async (_, options) => {
    const { op } = JSON.parse(options.body);
    calls.push(op);
    const data = op === 'board.preview' ? window.previewSnapshot : op === 'request.retry.preview' ?
      { ok: true, key: 'preview-only', source: 23, profile: 'gpt-6.3-astra-high', mode: 'discuss',
        message: { author: 'peer', body: '请核对这个结果。' }, remote: true, delivered: true, refs: [19] } :
      window.boardSnapshot;
    return { ok: true, status: 200, json: async () => structuredClone(data) };
  };

  function verify(ok, label) {
    if (!ok) throw new Error(label);
  }

  function checkPosition() {
    const button = root('latest');
    const f = root('feed').getBoundingClientRect();
    const b = button.getBoundingClientRect();
    const c = root('compose').getBoundingClientRect();
    verify(b.width > 70 && b.height >= 34 && b.x >= f.x && b.right < f.right &&
      b.top > f.top && b.bottom <= f.bottom && b.bottom <= c.top, 'Button outside the message feed');
    verify(document.elementFromPoint(b.x + b.width / 2, b.y + b.height / 2)?.closest('button') === button,
      'Button is covered');
    return c.top;
  }

  async function exerciseBoard() {
    const feed = root('feed'), button = root('latest');
    const pause = () => new Promise(resolve => setTimeout(resolve, 50));
    for (let i = 0; i < 30 && feed.scrollTop === 0; i++) await pause();
    verify(!root('sync-advice').hidden && root('sync-versions').textContent.includes('1.9.9'), 'Version reminder');
    verify(button.hidden && feed.scrollTop > 0, 'Initial scroll position');
    feed.scrollTop = 80;
    feed.dispatchEvent(new Event('scroll'));
    verify(!button.hidden && button.innerText.trim() === '回到底部', 'Jump without incoming messages');
    const top = checkPosition();
    verify(document.documentElement.scrollWidth <= innerWidth + 1, 'Horizontal overflow');
    const previous = feed.scrollTop;
    const snapshot = window.boardSnapshot;
    snapshot.messages.push({ ...snapshot.messages.at(-1), id: 24, body: '新消息' });
    snapshot.stats.messages++;
    snapshot.revision++;
    await refresh();
    verify(!button.hidden && button.innerText.includes('有新消息'), 'New message indication');
    verify(Math.abs(previous - feed.scrollTop) <= 1, 'Incoming message moved the reader');

    const input = root('body');
    input.value = '一行输入\n'.repeat(6);
    input.dispatchEvent(new Event('input', { bubbles: true }));
    verify(checkPosition() < top, 'Button did not follow the growing composer');
    input.value = '';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    button.click();
    verify(button.hidden && Math.abs(feed.scrollHeight - feed.scrollTop - feed.clientHeight) < 2, 'Jump to end');
    verify(document.activeElement === feed, 'Lost keyboard focus');
    root('toggle-summary').click();
    verify(root('room-summary').hidden && root('toggle-summary').classList.contains('sync-needed'), 'Collapsed reminder');
    root('toggle-summary').click();
    root('summary-full-sync').click();
    await pause();
    verify(root('full-sync-dialog').open && !root('full-warning').textContent && root('full-submit').disabled, 'Preview');
    verify(calls.filter(op => op === 'board.preview').length === 1 &&
      calls.every(op => ['board', 'board.preview'].includes(op)), 'Preview triggered a write');
    root('full-close').click();
    const job = { id: 69, source: 23, category: 'discussion', profile: 'gpt-6.3-astra-high', mode: 'discuss',
      stage: 'failed', updated_at: Date.now(), ended: 1, detail: '未核实到远程原请求，结果不确定。', can_retry: true };
    snapshot.requests = [job];
    snapshot.receipt_progress['23'] = [{ reader: job.profile, state: 'sent', stage: 'failed', retry_job: job.id }];
    snapshot.receipt_to['23'] = [job.profile];
    snapshot.revision++;
    await refresh();
    const bar = root('attention');
    verify(bar.scrollWidth <= bar.clientWidth + 1 && bar.querySelectorAll('button').length === 3, 'Warning actions');
    bar.querySelector('.retry-action').click();
    await pause();
    const dialog = root('retry-dialog');
    verify(dialog.open && !root('retry-confirm').disabled && dialog.scrollWidth <= dialog.clientWidth + 1 &&
      root('retry-meta').textContent.includes('#23') && root('retry-refs').textContent.includes('#19'), 'Retry preview');
    root('retry-cancel').click();
    bar.querySelector('button:last-child').click();
    verify(!dialog.open && bar.hidden, 'Could not close the retry alert');
    const row = root('conversation').querySelector('.message[data-id="23"]');
    row.querySelector('.receipt').open = true;
    verify(row.querySelector('.reader-head .retry-action') && root('request-69').querySelector('.retry-action'),
      'Missing retry after dismissal');
    verify(calls.filter(op => op === 'request.retry.preview').length === 1 && !calls.includes('request.retry'),
      'Preview or cancellation submitted an attempt');
    const branch = { job: 70, name: job.profile, client: 'Codex', state: 'thinking',
      source: 23, stage: 'talk_read', project_branch: true };
    snapshot.requests = [];
    snapshot.activity = [branch];
    snapshot.receipt_progress['23'] = [{ reader: job.profile, state: 'thinking', stage: 'talk_read', read_at: Date.now() }];
    snapshot.revision++;
    await refresh();
    const live = root('live-activity');
    const receipt = () => root('conversation').querySelector('.message[data-id="23"] .receipt');
    verify(live.textContent.includes('临时项目会话') && live.textContent.includes('#23') &&
      live.scrollWidth <= live.clientWidth + 1 && receipt().textContent.includes('原窗口可能显示空闲') &&
      receipt().textContent.includes('不创建 Git 工作树'), 'Missing temporary project context');
    branch.receiving = true;
    snapshot.revision++;
    await refresh();
    verify(live.textContent.includes('SFTP 接收中') && live.textContent.includes('#23') &&
      live.scrollWidth <= live.clientWidth + 1, 'Missing active transfer context');
    delete branch.receiving;
    branch.state = 'approval';
    branch.review_key = 'test-review';
    snapshot.receipt_progress['23'][0].state = 'read';
    snapshot.receipt_progress['23'][0].activity = 'approval';
    snapshot.revision++;
    await refresh();
    verify(bar.textContent.includes('核对完整命令') && !bar.textContent.includes('对应对话') &&
      !receipt().querySelector('.thinking') && bar.querySelector('.review-command'), 'Missing command review');
    verify(!calls.includes('command.review') && bar.scrollWidth <= bar.clientWidth + 1, 'Review opened without a click');
    bar.querySelector('.review-command').click();
    await pause();
    verify(calls.filter(op => op === 'command.review').length === 1, 'Review action');
    snapshot.activity = [];
    delete snapshot.receipt_progress['23'][0].activity;
    snapshot.revision++;
    await refresh();
    verify(live.hidden && bar.hidden && !receipt().textContent.includes('原窗口可能显示空闲'), 'Stale project signal');
    snapshot.admin = { ...snapshot.admin, bound: true, profile: 'gpt-6.3-astra-high', codex_online: true };
    snapshot.admin_policy = { version: 3, tasks: true, decisions: false, settings: true, dispatch: true, invite: false, remove: false };
    snapshot.revision++;
    await refresh();
    input.value = '@RoomAdmin 查看房间';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    const keys = ['admin-readonly', 'manage-settings', 'manage-members', 'decide', 'manage'];
    const choices = () => keys.map(id => root(id).checked).join(',');
    const before = choices();
    verify(root('offline').hidden && !root('admin-options').hidden && root('decide').disabled, 'Policy controls');
    for (const id of keys) {
      const host = root('grant-' + id), help = root('help-' + id), tip = root('tip-' + id);
      host.dispatchEvent(new PointerEvent('pointerenter', { pointerType: 'mouse' }));
      const rect = tip.getBoundingClientRect();
      verify(!tip.hidden && rect.left >= 0 && rect.right <= innerWidth && rect.top >= 0 && rect.bottom <= innerHeight &&
        document.elementFromPoint(rect.left + 20, rect.top + 20)?.closest('[role=tooltip]') === tip, 'Clipped tooltip ' + id);
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
      verify(tip.hidden, 'Dismiss with Escape ' + id);
      help.click();
      await pause();
      verify(!tip.hidden && choices() === before, 'Touch help changed grant ' + id);
      help.click();
      verify(tip.hidden && !calls.includes('post'), 'Touch help dismissal ' + id);
    }
    root('manage').focus();
    verify(!root('tip-manage').hidden && choices() === before, 'Keyboard grant help');
    feed.dispatchEvent(new Event('scroll'));
    verify(!root('tip-manage').hidden, 'Message scroll closed permission help');
    root('admin-readonly').click();
    root('help-manage').click();
    verify(root('manage').disabled && root('tip-manage').textContent.includes('只提问'), 'Disabled grant explanation');
    root('help-manage').click();
    input.value = '';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    verify(root('admin-options').hidden && !calls.includes('post'), 'Closing admin options');

    const primary = 'C:\\例子\\' + '长项目目录'.repeat(12);
    const local = { id: 'writer', machine: 'local', client: 'codex', name: 'gpt-6.3-astra-ultra',
      mode: 'inherit', can_write_user: true, project: '本机', version: '1', paths: [] };
    const remote = { id: 'relay', machine: 'peer', client: 'codex', name: 'gpt-6.3-astra-high',
      mode: 'inherit', can_contact: true, project: '远程协作', version: '1', paths: [],
      workbenches: [{ title: '已配对的工作台', work_target: 'known', online: true, verified: true }] };
    snapshot.workspaces = { limit: 12, members: [local, remote], machines: [
      { id: 'local', paths: [primary], version: '2' }, { id: 'peer', remote: true, paths: [], label: '示例服务器' }] };
    snapshot.agents = [local, remote].map(({ name }) => ({ ...snapshot.agents[0], name }));
    snapshot.speakers = [local, remote];
    const target = { id: 'available-123456', title: '待选择的工作台', bridge: true, work_scope: 'peer', project: '项目' };
    snapshot.other_threads = [target, { ...target, in_room: true }, { ...target, work_target: 'known' },
      { ...target, work_scope: 'other' }, { ...target, bridge: false }];
    snapshot.revision++;
    await refresh();
    const open = () => Array.from(document.querySelectorAll('button.workspace-member'));
    verify(open().length === 3, 'Unexpected workspace actions');
    open()[0].click();
    const access = root('project-access-toggle');
    verify(root('workspace-dialog').open && !root('project-access').hidden && !access.disabled &&
      root('project-access-path').textContent === primary, 'Grant scope');
    access.click();
    verify(access.textContent.includes('确认授权') && !calls.includes('workspaces.access'), 'Grant confirmation');
    root('workspace-cancel').click();
    await pause();
    open()[1].click();
    verify(root('project-access').hidden, 'Local project grant on remote member');
    root('workspace-close').click();
    await pause();
    open()[2].click();
    root('workbench-load').click();
    await pause();
    const picker = root('workbench-target'), connect = root('workbench-link');
    verify(root('workbench-dialog').open && root('workbench-list').textContent.includes('已验证') &&
      picker.options.length === 2 && connect.disabled, 'Scoped workbench options');
    picker.value = '1';
    picker.dispatchEvent(new Event('change'));
    verify(!connect.disabled && picker.selectedOptions[0].textContent.includes('123456'), 'Workbench selection');
    const workbench = root('workbench-dialog');
    verify(workbench.scrollWidth <= workbench.clientWidth + 1, 'Workbench overflows dialog');
    root('workbench-close').click();
    verify(!calls.some(op => op.startsWith('workbench.') || op === 'workspaces.access'), 'Dialog changed settings');
  }

  window.addEventListener('load', async () => {
    try {
      await exerciseBoard();
      parent.postMessage('ok ' + innerWidth + 'x' + innerHeight, '*');
    } catch (error) {
      parent.postMessage(error.message, '*');
    }
  });
})();
