'use strict';

const $ = selector => document.querySelector(selector);
const web = window.chrome.webview;
const post = (type, fields = {}) => web.postMessage({type, ...fields});
const tabs = new Map();
let active = null, selected = '', labels = {}, profiles = [], hideNotice, countdownTimer, nextNumber = 1;
const label = key => labels[key] || key;
const text = (selector, value) => { $(selector).textContent = value; };
const profile = () => profiles.find(p => p.name === selected);

function icon(name) {
  const ns = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(ns, 'svg');
  const use = document.createElementNS(ns, 'use');
  use.setAttribute('href', '#i-' + name);
  svg.append(use);
  return svg;
}
function button(name, action) {
  const b = document.createElement('button');
  b.title = name;
  b.setAttribute('aria-label', name);
  b.onclick = action;
  return b;
}
function span(value, className = '') {
  const s = document.createElement('span');
  s.className = className;
  s.textContent = value;
  return s;
}
function notice(key) {
  clearTimeout(hideNotice);
  text('#notice', label(key));
  $('#notice').hidden = false;
  hideNotice = setTimeout(() => $('#notice').hidden = true, 3100);
}
function windowState(maximized) {
  $('#windowButtons').classList.toggle('maximized', Boolean(maximized));
  const toggle = $('[data-window="maximize"]');
  toggle.title = label(maximized ? 'restoreWindow' : 'maximize');
  toggle.setAttribute('aria-label', toggle.title);
}
function setLanguage(m) {
  labels = m.labels;
  document.documentElement.lang = m.language;
  document.querySelectorAll('[data-label]').forEach(el => el.textContent = label(el.dataset.label));
  document.querySelectorAll('[data-title]').forEach(el => {
    el.title = label(el.dataset.title);
    el.setAttribute('aria-label', el.title);
  });
  $('#filter').placeholder = label('search');
  $('#filter').setAttribute('aria-label', label('search'));
  windowState($('#windowButtons').classList.contains('maximized'));
  text('#warning', label('unreadable').replace('{0}', $('#warning').dataset.count));
}
function loadProfiles(m) {
  closePicker();
  profiles = m.profiles;
  $('#warning').dataset.count = m.unreadable || 0;
  $('#warning').hidden = !m.unreadable;
  setLanguage(m);
  if (!$('#settings').open) loadSettings(m.settings);
  document.body.classList.toggle('merged', Boolean(m.merged));
  $('#windowButtons').hidden = !m.merged;
  text('#version', m.merged ? m.version : '');
  windowState(m.maximized);
  if (m.select) {
    selected = m.select;
    $('#filter').value = '';
    active = null;
  }
  if (!profile()) selected = profiles[0]?.name || '';
  render();
}
function drawList() {
  const query = $('#filter').value.trim().toLowerCase();
  text('#count', profiles.length);
  const list = $('#list');
  list.replaceChildren();
  const running = new Map();
  for (const tab of tabs.values()) if (!tab.ended) running.set(tab.name, tab.state);
  for (const p of profiles) {
    if (![p.name,p.account,p.issuer].join(' ').toLowerCase().includes(query)) continue;
    const b = button(p.name, () => { selected = p.name; activate(null); });
    b.append(icon('server'), span(p.name));
    if (!active && p.name === selected) b.className = 'selected';
    if (running.has(p.name)) b.append(span('', 'dot ' + running.get(p.name)));
    list.append(b);
  }
  if (!list.childElementCount) {
    const hint = document.createElement('p');
    hint.textContent = label(profiles.length ? 'noMatch' : 'noProfiles');
    list.append(hint);
  }
}
function desk() {
  const p = profile();
  const hasCode = p?.hasAuthenticator ?? (p?.period > 0);
  $('#codeRow').hidden = !hasCode;
  $('#secondary').hidden = Boolean(p && !p.canConnect && !hasCode);
  $('#info').hidden = !p;
  $('#first').hidden = Boolean(p);
  text('#kind', label(!p ? 'welcome' : p.canConnect ? 'server' : 'local'));
  text('#title', p?.name || label('start'));
  const account = p && [...new Set([p.destination, p.account, p.issuer].filter(Boolean))].join('  ·  ');
  text('#subtitle', !p ? label('intro') : p.canConnect ? account || label('standalone')
    : label(p.hasCommand ? 'unsupported' : 'noCommand'));
  text('#primary span', label(!p ? 'first' : p.canConnect ? 'connect' : 'edit'));
  $('#primary use').setAttribute('href', '#i-' + (!p ? 'add' : p.canConnect ? 'prompt' : 'edit'));
  $('#primary').onclick = () => post(!p ? 'add' : p.canConnect ? 'connect' : 'edit', {name: selected});
  text('#secondary span', label(!p ? 'import' : p.canConnect ? 'edit' : 'copyCode'));
  $('#secondary').onclick = () => post(!p ? 'import' : p.canConnect ? 'edit' : 'code', {name: selected});
  if (p) {
    text('#pwDetail', label(p.saved ? 'savedPassword' : 'manualPassword'));
    countdown();
  }
}
function countdown() {
  const p = profile();
  if (active || !p || p.hasAuthenticator === false || p.period < 1) return;
  const seconds = p.period - Math.floor(Date.now()/1000) % p.period;
  text('#period', label('remaining').replace('{0}', seconds));
}
function drawTabs() {
  $('#home').classList.toggle('selected', !active);
  const strip = $('#tabs');
  for (const [id, tab] of tabs) {
    if (!tab.strip) {
      const el = document.createElement('div');
      const select = button(tab.name, () => activate(id));
      el.dataset.id = id;
      allowTabDrag(el, select);
      select.ondblclick = () => toggleScreen(id);
      select.append(span('', 'dot'), span(tab.name), span(String(tab.number), 'index'));
      const close = button('', () => post('close', {id}));
      close.append(icon('close'));
      el.append(select, close);
      strip.append(el);
      tab.strip = el;
    }
    const el = tab.strip;
    el.className = 'tab' + (id === active ? ' selected' : '');
    if (active && id !== active && layout.root(id) === layout.root(active)) el.classList.add('sibling');
    const [select, close] = el.children;
    const caption = label('tab').replace('{0}', tab.number) + ' · ' + tab.name;
    select.title = caption + ' · ' + label(tab.state) + ' · ' + label('dragTab');
    select.setAttribute('aria-label', select.title);
    select.firstChild.className = 'dot ' + tab.state;
    close.title = label('close') + ' · ' + caption;
    close.setAttribute('aria-label', close.title);
  }
  revealTab();
}
function revealTab() {
  if (tabDrag) return;
  tabs.get(active)?.strip.scrollIntoView({block: 'nearest', inline: 'nearest'});
}
function render() {
  drawList();
  drawTabs();
  const tab = tabs.get(active);
  if (!tab) {
    setScreen('');
    document.body.classList.remove('expanded');
  }
  clearInterval(countdownTimer);
  if (!tab && profile()?.hasAuthenticator !== false && profile()?.period > 0)
    countdownTimer = setInterval(countdown, 1000);
  $('#expand').hidden = !tab;
  $('#expand').title = label(document.body.classList.contains('expanded') ? 'showSidebar' : 'hideSidebar');
  $('#expand').setAttribute('aria-label', $('#expand').title);
  $('#desk').hidden = Boolean(tab);
  $('#work').hidden = !tab;
  for (const item of tabs.values()) describePane(item);
  if (!tab) { positionPanes(); desk(); return; }
  text('#screenName', tab.name);
  $('#screenGroup').hidden = !layout.leaves.get(active).parent;
  text('#screenGroup span', label(screenMode === 'single' ? 'showGroup' : 'showOne'));
  $('.bar .dot').className = 'dot ' + tab.state;
  const manual = tab.mode === 'manual' && tab.state === 'running';
  text('#state', label(manual ? 'manual' : tab.state));
  $('#paste').disabled = !acceptsInput(tab);
  text('#disconnect span', label(tab.ended ? 'close' : 'disconnect'));
  $('#disconnect').title = label(tab.ended ? 'close' : 'disconnect') + ' · ' + tab.name;
  $('.exit').hidden = !tab.ended;
  if (tab.ended) {
    let message = label(tab.reason || (tab.code === 0 ? 'complete' : 'exitFailure'));
    if (!tab.reason && tab.code !== 0) {
      const hint = labels['hint' + tab.hint];
      if (hint) message = label('exitCode') + ' ' + hint;
      if (tab.check && tab.check !== 'not-run' && tab.check !== 'cancelled' && (tab.hint === 'NoText' || tab.check !== 'passed'))
        message += ' ' + label(tab.check === 'passed' ? 'checkPassed' : 'checkFailed');
    }
    text('#detail', message.replace('{0}', tab.code));
    $('#diagnostics').hidden = !tab.report || tab.state !== 'failed';
    $('#retry').hidden = !profiles.some(p => p.name === tab.name && p.canConnect);
  }
  positionPanes();
  scheduleLayout();
}
function activate(id, focus = true) {
  if (id && !tabs.has(id)) return;
  if (id !== active) closePicker();
  active = id;
  render();
  if (id && focus) tabs.get(id).term.focus();
}
function copy() {
  const selection = tabs.get(active)?.term.getSelection();
  if (!selection) { notice('selectText'); return; }
  if (selection.length > 65536) { notice('tooLarge'); return; }
  post('copy', {data: selection});
}
function acceptsInput(tab) {
  return tab && !tab.ended && !tab.term.options.disableStdin;
}
function paste() {
  const tab = tabs.get(active);
  if (acceptsInput(tab)) post('paste', {id: active, generation: tab.generation});
}
function openTab(m) {
  if (tabs.has(m.id)) return;
  finishTabDrag();
  closePicker();
  const term = new Terminal({
    cols: 100, rows: 30, scrollback: 5000,
    fontFamily: '"Cascadia Mono", Consolas, "Microsoft YaHei UI", monospace',
    lineHeight: 1.12, allowProposedApi: false, allowTransparency: false,
    ...terminalOptions()
  });
  const addon = new FitAddon.FitAddon();
  term.loadAddon(addon);
  const tab = {id: m.id, number: nextNumber++, name: m.name, state: 'starting', term, fit: addon, ended: false};
  tabs.set(m.id, tab);
  layout.add(m.id);
  if (m.placement !== 'replace' || tabs.get(m.anchor)?.ended)
    layout.place(m.anchor, m.id, m.placement);
  createPane(tab);
  $('#work').hidden = false;
  term.open(tab.surface);
  // Remote output never controls the system clipboard, window title or file links.
  term.parser.registerOscHandler(52, () => true);
  term.parser.registerOscHandler(8, () => true);
  term.onData(data => {
    if (data && acceptsInput(tab)) {
      const message = {id: m.id, data};
      if (tab.generation) message.generation = tab.generation;
      post('input', message);
    }
  });
  term.attachCustomKeyEventHandler(event => {
    if (!event.ctrlKey || !event.shiftKey || !['KeyC','KeyV'].includes(event.code)) return true;
    event.preventDefault();
    if (event.type === 'keydown') event.code === 'KeyC' ? copy() : paste();
    return false;
  });
  activate(m.id);
}
function receive({data: m}) {
  if (m.type === 'profiles') return loadProfiles(m);
  if (m.type === 'settingsSaved' || m.type === 'settingsFailed') return settingsResult(m);
  if (m.type === 'windowState') return windowState(m.maximized);
  if (m.type === 'notice') return notice(m.key);
  if (m.type === 'open') return openTab(m);
  const tab = tabs.get(m.id);
  if (!tab) return;
  switch (m.type) {
    case 'data':
      tab.term.write(Uint8Array.fromBase64 ? Uint8Array.fromBase64(m.data) :
        Uint8Array.from(atob(m.data), c => c.charCodeAt(0)), () => post('ack', {id:m.id}));
      return;
    case 'paste':
      if (active === m.id && acceptsInput(tab) && (m.generation || 0) === (tab.generation || 0)) {
        tab.term.focus();
        tab.term.paste(m.data);
      }
      return;
    case 'retrying':
      tab.term.options.disableStdin = true;
      tab.state = 'retrying';
      tab.retry = m;
      break;
    case 'restarting':
      tab.visible = false;
      tab.state = 'starting';
      // Reset parser, alternate screen and input modes before the next client can send data.
      tab.term.reset();
      tab.term.options.disableStdin = true;
      break;
    case 'checking':
      tab.state = 'checking';
      tab.term.options.disableStdin = true;
      break;
    case 'visible':
      tab.visible = true;
      describePane(tab);
      return;
    case 'running':
      tab.generation = m.generation || 0;
      tab.term.options.disableStdin = false;
      tab.mode = m.mode;
      tab.state = 'running';
      break;
    case 'exit':
      tab.ended = true;
      tab.term.options.disableStdin = true;
      tab.state = (m.code === 0 && !m.reason) || m.reason === 'retryCancelled' ? 'ended' : 'failed';
      tab.reason = m.reason;
      tab.code = m.code;
      tab.hint = m.hint;
      tab.check = m.check;
      tab.report = m.report;
      break;
    case 'closed': {
      finishTabDrag();
      closePicker();
      const neighbor = layout.remove(m.id);
      const ids = [...tabs.keys()];
      const index = ids.indexOf(m.id);
      tabs.delete(m.id);
      tab.term.dispose();
      tab.pane.remove();
      tab.strip.remove();
      if (active === m.id) {
        setScreen('');
        return activate(neighbor || ids[index + 1] || ids[index - 1] || null);
      }
      break;
    }
  }
  render();
}

$('#expand').onclick = () => {
  document.body.classList.toggle('expanded');
  activate(active);
};
$('#splitX').onclick = () => chooseSplit('x');
$('#splitY').onclick = () => chooseSplit('y');
$('#fullscreen').onclick = () => toggleScreen(active);
$('#screenGroup').onclick = () => toggleScreen(active, screenMode === 'single');
$('#restore').onclick = () => { setScreen(''); activate(active); };
$('#home').onclick = () => activate(null);
$('#tabs').addEventListener('wheel', e => {
  const strip = e.currentTarget;
  if (e.ctrlKey || e.deltaX || tabDrag || strip.scrollWidth <= strip.clientWidth) return;
  e.preventDefault();
  strip.scrollLeft += e.deltaY * (e.deltaMode === 1 ? 16 : 1);
}, {passive: false});
$('#filter').oninput = drawList;
$('#filter').onkeydown = e => { if (e.key === 'Enter') $('#list button')?.click(); };
$('#copy').onclick = () => { copy(); tabs.get(active)?.term.focus(); };
$('#paste').onclick = paste;
$('#disconnect').onclick = () => post('close', {id: active});
$('#copyReport').onclick = $('#diagnostics').onclick = () => post('diagnostics', {id: active || ''});
document.querySelectorAll('[data-window]').forEach(el => {
  el.onclick = () => post('window', {action: el.dataset.window});
});
$('#retry').onclick = () => post('connect', {name: tabs.get(active).name, anchor: active, placement: 'replace'});
document.querySelectorAll('[data-action]').forEach(el => {
  el.onclick = () => post(el.dataset.action, {name: selected});
});
document.addEventListener('paste', e => {
  if (!active || !$('#panes').contains(e.target)) return;
  e.preventDefault();
  e.stopImmediatePropagation();
  paste();
}, true);
document.addEventListener('pointerdown', e => {
  if (!$('#picker').hidden && !e.target.closest('#picker,#splitX,#splitY')) closePicker();
}, true);
document.addEventListener('focusin', e => {
  if (!$('#picker').hidden && !e.target.closest('#picker,#splitX,#splitY')) closePicker();
});
document.addEventListener('keydown', e => {
  if ($('#settings').open) return;
  if (e.key === 'Escape' && tabDrag) {
    e.preventDefault();
    e.stopPropagation();
    finishTabDrag();
    return;
  }
  if (e.ctrlKey && !e.altKey && !e.shiftKey && !e.metaKey && e.code === 'Comma') {
    e.preventDefault();
    e.stopPropagation();
    if (!e.repeat) openSettings();
    return;
  }
  if (!$('#picker').hidden) {
    if (e.key === 'Escape') {
      e.preventDefault();
      e.stopPropagation();
      closePicker();
      tabs.get(active)?.term.focus();
      return;
    }
    if (['ArrowUp', 'ArrowDown'].includes(e.key)) {
      const buttons = [...$('#picker').querySelectorAll('button')];
      const step = e.key === 'ArrowUp' ? -1 : 1;
      e.preventDefault();
      buttons[(buttons.indexOf(e.target) + step + buttons.length) % buttons.length].focus();
      return;
    }
  }
  if (e.key === 'F11' && active && !e.ctrlKey && !e.altKey && !e.metaKey) {
    e.preventDefault();
    e.stopPropagation();
    if (!e.repeat) {
      if (screenMode && !e.shiftKey) $('#restore').click();
      else toggleScreen(active, e.shiftKey);
    }
    return;
  }
  if (e.ctrlKey && e.shiftKey && e.code === 'KeyF') {
    e.preventDefault();
    e.stopPropagation();
    if (screenMode) $('#restore').click();
    if (document.body.classList.contains('expanded')) $('#expand').click();
    $('#filter').select();
  }
  if (e.ctrlKey && e.key === 'Tab' && tabs.size) {
    e.preventDefault();
    e.stopPropagation();
    const keys = [...tabs.keys()];
    if (!screenMode) keys.unshift(null);
    activate(keys[(keys.indexOf(active) + (e.shiftKey ? -1 : 1) + keys.length) % keys.length]);
    if (screenMode) showScreenTools();
  }
}, true);
window.addEventListener('blur', finishDrag);
window.addEventListener('blur', () => finishTabDrag());
initSettings();
new ResizeObserver(revealTab).observe($('#tabs'));
new ResizeObserver(scheduleLayout).observe($('#panes'));
web.addEventListener('message', receive);
post('ready');
