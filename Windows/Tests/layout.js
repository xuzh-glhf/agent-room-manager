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
