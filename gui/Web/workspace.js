'use strict';

const $ = selector => document.querySelector(selector);
const web = window.chrome.webview;
const post = (type, fields = {}) => web.postMessage({type, ...fields});
const tabs = new Map();
let active = null, selected = '', labels = {}, profiles = [], hideNotice, resizeFrame;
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
function loadProfiles(m) {
  labels = m.labels;
  profiles = m.profiles;
  document.documentElement.lang = m.language;
  document.querySelectorAll('[data-label]').forEach(el => el.textContent = label(el.dataset.label));
  document.querySelectorAll('[data-title]').forEach(el => {
    el.title = label(el.dataset.title);
    el.setAttribute('aria-label', el.title);
  });
  $('#filter').placeholder = label('search');
  $('#filter').setAttribute('aria-label', label('search'));
  $('#warning').hidden = !m.unreadable;
  text('#warning', label('unreadable').replace('{0}', m.unreadable));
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
  for (const p of profiles) {
    if (![p.name,p.account,p.issuer].join(' ').toLowerCase().includes(query)) continue;
    const b = button(p.name, () => { selected = p.name; activate(null); });
    b.append(icon('server'), span(p.name));
    if (!active && p.name === selected) b.className = 'selected';
    const sessions = [...tabs.values()].filter(tab => tab.name === p.name && !tab.ended);
    if (sessions.length) b.append(span('', 'dot ' + sessions[0].state));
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
  if (active || !p || p.period < 1) return;
  const seconds = p.period - Math.floor(Date.now()/1000) % p.period;
  text('#period', label('remaining').replace('{0}', seconds));
}
function drawTabs() {
  $('#home').classList.toggle('selected', !active);
  const strip = $('#tabs');
  strip.replaceChildren();
  for (const [id, tab] of tabs) {
    const el = document.createElement('div');
    el.className = 'tab' + (id === active ? ' selected' : '');
    const select = button(tab.name + ' · ' + label(tab.state), () => activate(id));
    select.append(span('', 'dot ' + tab.state),span(tab.name));
    const close = button(label('close') + ' ' + tab.name, () => post('close', {id}));
    close.append(icon('close'));
    el.append(select,close);
    strip.append(el);
  }
  $('#tabs .selected')?.scrollIntoView({block: 'nearest', inline: 'nearest'});
}
function render() {
  drawList();
  drawTabs();
  const tab = tabs.get(active);
  if (!tab) document.body.classList.remove('expanded');
  $('#expand').hidden = !tab;
  $('#expand').title = label(document.body.classList.contains('expanded') ? 'showSidebar' : 'hideSidebar');
  $('#expand').setAttribute('aria-label', $('#expand').title);
  $('#desk').hidden = Boolean(tab);
  $('#work').hidden = !tab;
  for (const [id, item] of tabs) item.pane.hidden = id !== active;
  if (!tab) { desk(); return; }
  $('.bar .dot').className = 'dot ' + tab.state;
  const manual = tab.mode === 'manual' && tab.state === 'running';
  text('#state', label(manual ? 'manual' : tab.state));
  $('#pending').hidden = tab.ended || (tab.visible && tab.state !== 'checking');
  text('#pending span', label(tab.state === 'checking' ? 'checking' : 'pending'));
  $('#paste').disabled = tab.ended || tab.state === 'checking';
  text('#disconnect span', label(tab.ended ? 'close' : 'disconnect'));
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
  fit();
}
function fit() {
  cancelAnimationFrame(resizeFrame);
  resizeFrame = requestAnimationFrame(() => {
    const tab = tabs.get(active);
    if (!tab || !tab.pane.clientWidth || !tab.pane.clientHeight) return;
    const size = tab.fit.proposeDimensions();
    if (!size) return;
    const cols = Math.min(512, size.cols), rows = Math.min(240, size.rows);
    if (tab.term.cols === cols && tab.term.rows === rows) return;
    tab.term.resize(cols, rows);
    if (!tab.ended) post('resize', {id: active, cols, rows});
  });
}
function activate(id) {
  active = id;
  render();
  if (id) tabs.get(id).term.focus();
}
function copy() {
  const selection = tabs.get(active)?.term.getSelection();
  if (!selection) { notice('selectText'); return; }
  if (selection.length > 65536) { notice('tooLarge'); return; }
  post('copy', {data: selection});
}
function paste() {
  if (active && !tabs.get(active).ended) post('paste', {id: active});
}
function openTab(m) {
  const pane = document.createElement('div');
  pane.className = 'pane';
  $('#panes').append(pane);
  const term = new Terminal({
    cols: 100, rows: 30, cursorBlink: true, cursorStyle: 'bar', scrollback: 5000,
    fontFamily: '"Cascadia Mono", Consolas, "Microsoft YaHei UI", monospace', fontSize: 15,
    lineHeight: 1.12, allowProposedApi: false, allowTransparency: false,
    theme: {background: '#0f1923', foreground: '#deebf2', cursor: '#93f6d8',
      selectionBackground: '#315267', blue: '#70aff6', green: '#72dfb9', red: '#ff9287'}
  });
  const addon = new FitAddon.FitAddon();
  term.loadAddon(addon);
  const tab = {name: m.name, state: 'starting', pane, term, fit: addon, ended: false};
  tabs.set(m.id,tab);
  $('#work').hidden = false;
  term.open(pane);
  // Remote output never controls the system clipboard, window title or file links.
  term.parser.registerOscHandler(52, () => true);
  term.parser.registerOscHandler(8, () => true);
  term.onData(data => {
    if (data && !tab.ended) post('input', {id: m.id, data});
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
  if (m.type === 'notice') return notice(m.key);
  if (m.type === 'open') return openTab(m);
  const tab = tabs.get(m.id);
  if (!tab) return;
  switch (m.type) {
    case 'data':
      tab.term.write(Uint8Array.from(atob(m.data), c => c.charCodeAt(0)), () => post('ack', {id:m.id}));
      return;
    case 'paste':
      if (active === m.id && !tab.ended) { tab.term.focus(); tab.term.paste(m.data); }
      return;
    case 'checking':
      tab.state = 'checking';
      tab.term.options.disableStdin = true;
      break;
    case 'visible':
      tab.visible = true;
      break;
    case 'running':
      tab.mode = m.mode;
      tab.state = 'running';
      break;
    case 'exit':
      tab.ended = true;
      tab.term.options.disableStdin = true;
      tab.state = m.code === 0 && !m.reason ? 'ended' : 'failed';
      tab.reason = m.reason;
      tab.code = m.code;
      tab.hint = m.hint;
      tab.check = m.check;
      tab.report = m.report;
      break;
    case 'closed': {
      const ids = [...tabs.keys()];
      const index = ids.indexOf(m.id);
      tabs.delete(m.id);
      tab.term.dispose();
      tab.pane.remove();
      if (active === m.id) return activate(ids[index + 1] || ids[index - 1] || null);
      break;
    }
  }
  render();
}

$('#expand').onclick = () => {
  document.body.classList.toggle('expanded');
  activate(active);
};
$('#home').onclick = () => activate(null);
$('#filter').oninput = drawList;
$('#filter').onkeydown = e => { if (e.key === 'Enter') $('#list button')?.click(); };
$('#copy').onclick = () => { copy(); tabs.get(active)?.term.focus(); };
$('#paste').onclick = paste;
$('#disconnect').onclick = () => post('close', {id: active});
$('#diagnostics').onclick = () => {
  const report = tabs.get(active)?.report;
  if (report) post('copy', {data: report});
};
$('#retry').onclick = () => post('connect', {name: tabs.get(active).name});
document.querySelectorAll('[data-action]').forEach(el => {
  el.onclick = () => post(el.dataset.action, {name: selected});
});
document.addEventListener('paste', e => {
  if (!active || !$('#panes').contains(e.target)) return;
  e.preventDefault();
  e.stopImmediatePropagation();
  paste();
}, true);
document.addEventListener('keydown', e => {
  if (e.ctrlKey && e.shiftKey && e.code === 'KeyF') {
    e.preventDefault();
    if (document.body.classList.contains('expanded')) $('#expand').click();
    $('#filter').select();
  }
  if (e.ctrlKey && e.key === 'Tab' && tabs.size) {
    e.preventDefault();
    const keys = [null,...tabs.keys()];
    activate(keys[(keys.indexOf(active) + (e.shiftKey ? -1 : 1) + keys.length) % keys.length]);
  }
}, true);
new ResizeObserver(fit).observe($('#panes'));
setInterval(countdown,1000);
web.addEventListener('message', receive);
post('ready');
