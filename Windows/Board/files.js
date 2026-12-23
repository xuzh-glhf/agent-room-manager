'use strict';

const pendingFiles = [];
const MiB = 1024 * 1024;
let posting = false;

function fileSize(bytes) {
  if (bytes < 1024) return bytes + ' B';
  return (bytes / (bytes < MiB ? 1024 : MiB)).toFixed(1) + (bytes < MiB ? ' KiB' : ' MiB');
}

function previewImage(src, name) {
  $('image-label').textContent = name;
  $('large-image').src = src;
  $('large-image').alt = name;
  $('image-viewer').showModal();
}

function fileChip(file, pending = false) {
  const chip = el('div', 'file-chip');
  const extension = file.name.split('.').at(-1).toUpperCase();
  const image = pending ? file.preview : file.mime.startsWith('image/') ? '/preview/' + file.id : '';
  if (image) {
    const open = action('', () => previewImage(image, file.name), 'thumb');
    open.title = '放大预览';
    const img = el('img');
    img.alt = file.name;
    img.loading = 'lazy';
    img.src = image;
    open.append(img);
    chip.append(open);
    if (!pending) chip.classList.add('picture-chip');
  } else chip.append(el('span', 'doc-type', extension));
  const info = el('div', 'file-info');
  const name = el(pending ? 'span' : 'a', 'file-name', file.name);
  name.title = file.name;
  if (!pending) {
    name.href = '/download/' + file.id;
    name.download = file.name;
  }
  info.append(name, el('small', '', fileSize(file.size) + (pending ? '' : ' · 点击文件名下载')));
  chip.append(info);
  if (pending) {
    const remove = action('×', () => {
      if (posting) return;
      const index = pendingFiles.indexOf(file);
      if (index >= 0) pendingFiles.splice(index, 1);
      if (file.preview) URL.revokeObjectURL(file.preview);
      renderPendingFiles();
    }, 'link discard-file');
    remove.setAttribute('aria-label', '移除 ' + file.name);
    chip.append(remove);
  }
  return chip;
}

function renderPendingFiles() {
  const list = $('pending-files');
  list.hidden = !pendingFiles.length;
  list.replaceChildren(...pendingFiles.map(file => fileChip(file, true)));
  draft.required = !pendingFiles.length;
  updateAdminOptions();
  $('attach').setAttribute('aria-label', pendingFiles.length ? '添加附件，已选 ' + pendingFiles.length + ' 个' : '添加图片或文档');
}

function addFiles(files) {
  if (posting) return;
  let size = pendingFiles.reduce((total, f) => total + f.size, 0);
  let reason = '';
  for (const file of files) {
    if (pendingFiles.length >= 6) { reason = '每条消息最多 6 个附件。'; break; }
    if (!/\.(png|jpe?g|gif|webp|pdf|docx?|xlsx?|pptx?|txt|md|csv|tsv|json|rtf|odt|ods|odp)$/i.test(file.name)) {
      reason = '请选择常用图片、PDF、Office 文档或文本文件。';
      continue;
    }
    if (!file.size || file.size > 16 * MiB || size + file.size > 32 * MiB) {
      reason = '附件不能为空。每个最多 16 MiB，每条消息合计 32 MiB。';
      continue;
    }
    size += file.size;
    const preview = /\.(png|jpe?g|gif|webp)$/i.test(file.name) ? URL.createObjectURL(file) : '';
    pendingFiles.push({ file, preview, name: file.name, size: file.size });
  }
  renderPendingFiles();
  if (reason) notify('部分附件未添加。' + reason);
  draft.focus();
}

function setupUploads() {
  $('attach').onclick = () => $('files').click();
  $('files').onchange = event => { addFiles(event.target.files); event.target.value = ''; };
  $('image-close').onclick = () => $('image-viewer').close();
  $('image-viewer').onclose = () => $('large-image').removeAttribute('src');
  const panel = $('messages');
  panel.addEventListener('paste', event => {
    if (!event.clipboardData?.files.length || event.target === $('query')) return;
    event.preventDefault();
    addFiles(event.clipboardData.files);
  });
  panel.addEventListener('dragover', event => {
    if (!event.dataTransfer.types.includes('Files')) return;
    event.preventDefault();
    $('compose').classList.add('drop');
  });
  panel.addEventListener('dragleave', event => {
    if (!panel.contains(event.relatedTarget)) $('compose').classList.remove('drop');
  });
  panel.addEventListener('drop', event => {
    $('compose').classList.remove('drop');
    if (!event.dataTransfer.files.length) return;
    event.preventDefault();
    addFiles(event.dataTransfer.files);
  });
}

async function sendPost(input) {
  if (!pendingFiles.length) return api('post', input);
  const files = pendingFiles.map(({ name, size }) => ({ name, size }));
  const header = new TextEncoder().encode(JSON.stringify({ ...input, files }));
  const prefix = new ArrayBuffer(4);
  new DataView(prefix).setUint32(0, header.byteLength, true);
  const response = await fetch('/api/upload', {
    method: 'POST',
    headers: { 'Content-Type': 'application/octet-stream', 'X-Room-Session': session },
    body: new Blob([prefix, header, ...pendingFiles.map(item => item.file)]),
  });
  let result;
  try { result = await response.json(); }
  catch { throw new Error('未收到上传回执。请先查看房间消息，确认后再重试。'); }
  if (!result.ok) throw new Error(result.error);
  for (const item of pendingFiles) if (item.preview) URL.revokeObjectURL(item.preview);
  pendingFiles.length = 0;
  renderPendingFiles();
  return result;
}
