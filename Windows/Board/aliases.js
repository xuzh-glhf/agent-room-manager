// Keep aliases out of the membership, credential and task APIs. At the board
// boundary only explicit @mentions resolve to the existing routing handle.
const roomAliases = (() => {
  let byName = new Map(), byAlias = new Map(), matcher = null, signature = '', generation = 0;
  const find = name => byName.get(String(name).toLowerCase());
  const get = name => find(name)?.alias || '';
  const admin = name => /^(?:antigravity)?roomadmin$/i.test(name);
  function profile(name) {
    const team = state.snapshot?.admin;
    if (/^roomadmin$/i.test(name)) return team?.profile || name;
    if (/^antigravityroomadmin$/i.test(name)) return team?.ag_profile || name;
    return name;
  }
  function route(text) {
    if (!matcher || !/[@＠]/.test(text)) return text;
    return text.replace(matcher, (token, alias) => {
      const actor = byAlias.get(alias.toLowerCase());
      return actor ? '@' + (admin(actor.name) ? 'RoomAdmin' : actor.name) : token;
    });
  }
  function printable(text) {
    if (!byAlias.size) return text;
    return text.replace(/(?<![a-z0-9_.-])[@＠]([a-z0-9_-]+(?:\.[a-z0-9_-]+)*)/gi,
      (whole, id) => get(id) ? '@' + get(id) : whole);
  }
  function update(snapshot) {
    const rows = snapshot.aliases || [];
    const key = JSON.stringify([rows, snapshot.admin?.profile, snapshot.admin?.ag_profile]);
    if (key === signature) return false;
    const prior = signature && route(draft.value);
    signature = key;
    generation++;
    byName = new Map(rows.map(row => [row.name.toLowerCase(), row]));
    byAlias = new Map(rows.filter(row => row.alias).map(row => [row.alias.toLowerCase(), row]));
    const escaped = Array.from(byAlias.keys()).sort((a, b) => b.length - a.length)
      .map(alias => alias.replace(/[.*+?^$()|[\]\\]/g, '\\$&'));
    matcher = escaped.length ? new RegExp('(?<![a-z0-9_.-])[@＠](?!所有人|所有智能体|全员)(' + escaped.join('|') + ')(?![a-z0-9_-]|\\.[a-z0-9_-])', 'gi') : null;
    // A rename in another tab must not silently redirect an unfinished draft.
    if (prior && prior !== route(draft.value)) {
      if (prior !== draft.value) draft.value = prior;
      notify('别名已变化，请核对草稿中的收件人。');
    }
    return true;
  }

  function label(name, alias = get(name)) {
    if (!alias) return modelLabel(name);
    const model = modelLabel(profile(name));
    return { title: alias, effort: [model.title, model.effort].filter(Boolean).join(' · ') };
  }

  function icon(name, alias = get(name)) {
    const model = profile(name);
    const cls = /^gpt-/i.test(model) ? 'gpt' : /^gemini-/i.test(model) ? 'gemini' : 'admin-avatar';
    const initial = Array.from(alias)[0] || '';
    return el('span', 'avatar alias-avatar ' + cls, initial.toUpperCase());
  }

  // The form lives outside the periodically refreshed roster.
  let editing = null, saving = false;
  function preview() {
    const name = editing.name;
    const value = $('alias-input').value.trim();
    const original = profile(name);
    $('alias-preview').replaceChildren(value ? icon(name, value) : avatar(original, true),
      identityBlock(name, value ? label(name, value) : modelLabel(original)));
    $('alias-error').textContent = '';
  }
  function open(name) {
    editing = find(name);
    if (!editing || saving) return;
    $('alias-title').textContent = editing.alias ? '修改别名' : '设置别名';
    $('alias-input').value = editing.alias;
    $('alias-clear').hidden = !editing.alias;
    $('alias-help').textContent = '仅在本房间显示，最多 24 个字符。' + (admin(name) ?
      '管理请求仍发给 @RoomAdmin，由 Codex 统一处理。' : '可以在聊天里直接 @别名，也能按模型搜索。');
    preview();
    $('alias-dialog').showModal();
    $('alias-input').select();
  }
  function button(name) {
    const link = action(get(name) ? '修改别名' : '设置别名', () => open(name), 'link alias-edit');
    link.setAttribute('aria-label', '为' + activityName(name) + '设置别名');
    return link;
  }
  function setup() {
    const form = $('alias-form'), dialog = $('alias-dialog'), input = $('alias-input');
    input.oninput = preview;
    $('alias-clear').onclick = () => { input.value = ''; preview(); input.focus(); };
    $('alias-cancel').onclick = () => dialog.close();
    dialog.oncancel = event => { if (saving) event.preventDefault(); };
    form.onsubmit = async event => {
      event.preventDefault();
      if (saving || !editing) return;
      saving = true;
      for (const field of form.elements) field.disabled = true;
      try {
        const response = await api('member.alias', { name: editing.name, stamp: editing.stamp, alias: input.value.trim() });
        dialog.close();
        await refresh(true);
        notify(response.member.alias ? '已保存别名「' + response.member.alias + '」' : '已恢复原来的显示名称');
      } catch (error) {
        $('alias-error').textContent = error.message;
      } finally {
        saving = false;
        for (const field of form.elements) field.disabled = false;
        if (dialog.open) input.focus();
      }
    };
  }
  return { update, setup, get, profile, route, printable, label, icon, button, get version() { return generation; } };
})();
