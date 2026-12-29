'use strict';

// Only the author's own text can address the user. A quote in a message or a
// code sample is different from a reply link to a message written by the user.
function mentionsUser(body, includeEveryone = false) {
  if (!/[@＠]/.test(body)) return false;
  const text = body.replace(/^(?: {0,3})(`{3,}|~{3,})[^\n]*\n[\s\S]*?(?:^ {0,3}\1[ \t]*$|(?![\s\S]))/gm, ' ')
    .replace(/^\s*>.*$/gm, ' ').replace(/`+[^`\n]*`+/g, ' ');
  return /(?<![\w.@＠\\-])[@＠](?:用户|网页用户|web)(?![\p{L}\p{N}_-]|\.\w)/iu.test(text) ||
    (includeEveryone && /(?<![\w.@＠\\-])[@＠](?:所有人|全员|all(?![\w-]|\.\w))/i.test(text));
}

function createMessageSounds(button, icon, identity) {
  const key = 'agent-room:sound:' + identity;
  const Audio = window.AudioContext || window.webkitAudioContext;
  let context, enabled = true, cursor = null;
  try { enabled = localStorage.getItem(key) !== 'off'; } catch { /* private browsing */ }

  function display() {
    button.hidden = !Audio;
    button.setAttribute('aria-pressed', String(enabled));
    button.title = enabled ? '关闭提示音（普通消息一声，提及或回复你两声）' : '开启消息提示音';
    icon.setAttribute('href', enabled ? '#sound-on' : '#sound-off');
  }

  // Browsers require user activation. Never queue an old sound to play on unlock.
  function unlock() {
    if (!enabled || !Audio) return;
    try {
      if (!context || context.state === 'closed') context = new Audio();
      if (context.state === 'suspended') context.resume().catch(() => {});
    } catch { /* Audio is optional. Message delivery must keep working. */ }
  }

  function ping(direct) {
    const start = context.currentTime;
    for (const offset of direct ? [0, 0.14] : [0]) {
      const at = start + offset;
      const tone = context.createOscillator();
      const gain = context.createGain();
      tone.type = 'sine';
      tone.frequency.value = direct ? 880 : 570;
      gain.gain.setValueAtTime(0, at);
      gain.gain.linearRampToValueAtTime(direct ? 0.085 : 0.055, at + 0.008);
      gain.gain.exponentialRampToValueAtTime(0.0001, at + 0.11);
      tone.connect(gain);
      gain.connect(context.destination);
      tone.start(at);
      tone.stop(at + 0.12);
    }
  }

  function active() { return enabled && context?.state === 'running'; }

  // One alert per poll. A direct reply wins over simultaneous conversation.
  // The cursor advances even while muted, so old messages are never replayed.
  function receive(messages, reset = false) {
    const after = cursor;
    const latest = messages.at(-1)?.id || 0;
    cursor = reset || after === null ? latest : Math.max(after, latest);
    if (after === null || reset || latest <= after || !active()) return;
    let heard = after;
    try { heard = Math.max(heard, Number(localStorage.getItem(key + ':heard')) || 0); } catch {}
    const incoming = messages.filter(m => m.id > heard && m.agent !== 'web');
    if (!incoming.length) return;
    try { ping(incoming.some(m => m.reply?.agent === 'web' || mentionsUser(m.body))); }
    catch { return; }
    try { localStorage.setItem(key + ':heard', String(latest)); } catch {}
  }

  display();
  window.addEventListener('pointerdown', unlock, true);
  window.addEventListener('keydown', unlock, true);
  window.addEventListener('storage', event => {
    if (event.key !== key) return;
    enabled = event.newValue !== 'off';
    display();
  });
  button.onclick = () => {
    enabled = !enabled;
    display();
    try { localStorage.setItem(key, enabled ? 'on' : 'off'); } catch {}
    if (enabled) unlock();
  };
  return { active, receive };
}
