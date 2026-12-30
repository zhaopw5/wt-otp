'use strict';

const layout = new PaneLayout();
const dividers = new Map();
let geometry = {panes: new Map(), bars: new Map()};
let drag, frame, lastFit = 0, screenMode = '', toolsTimer;

function setRect(el, box) {
  for (const key of ['left', 'top', 'width', 'height']) {
    const value = box[key] + 'px';
    if (el.style[key] !== value) el.style[key] = value;
  }
}

function scheduleLayout() {
  if (frame) return;
  frame = requestAnimationFrame(now => {
    frame = null;
    if (!active) return;
    positionPanes();
    // Move the divider every frame. Reflow scrollback at most once per 80 ms
    // while dragging, then always send the exact final size on release.
    if (drag && now - lastFit < 80) return;
    lastFit = now;
    const changes = [];
    for (const id of geometry.panes.keys()) {
      const tab = tabs.get(id);
      if (!tab.surface.clientWidth || !tab.surface.clientHeight) continue;
      const size = tab.fit.proposeDimensions();
      if (!size || !Number.isFinite(size.cols) || !Number.isFinite(size.rows)) continue;
      const cols = Math.min(512, size.cols), rows = Math.min(240, size.rows);
      if (tab.term.cols !== cols || tab.term.rows !== rows) changes.push({id, cols, rows});
    }
    for (const change of changes) {
      const tab = tabs.get(change.id);
      tab.term.resize(change.cols, change.rows);
      if (!tab.ended && tab.state !== 'checking') post('resize', change);
    }
  });
}

function positionPanes() {
  const area = $('#panes');
  const next = layout.arrange(active, area.clientWidth, area.clientHeight, screenMode === 'single');
  for (const id of geometry.panes.keys()) {
    if (!next.panes.has(id) && tabs.has(id)) tabs.get(id).pane.hidden = true;
  }
  for (const [node, el] of dividers) {
    if (next.bars.has(node)) continue;
    if (drag?.node === node) finishDrag();
    el.remove();
    dividers.delete(node);
  }
  geometry = next;
  for (const [id, box] of next.panes) {
    const tab = tabs.get(id);
    tab.pane.hidden = false;
    tab.pane.classList.toggle('focused', id === active);
    tab.header.hidden = next.panes.size === 1;
    setRect(tab.pane, box);
  }
  for (const [node, bar] of next.bars) {
    if (!dividers.has(node)) dividers.set(node, createDivider(node));
    const el = dividers.get(node);
    el.title = label('divider');
    el.setAttribute('aria-label', el.title);
    el.setAttribute('aria-valuenow', Math.round(100 * bar.offset / (bar.available || 1)));
    setRect(el, bar.rect);
  }
}

function finishDrag() {
  if (!drag) return;
  const {el, pointerId} = drag;
  drag = null;
  el.classList.remove('dragging');
  if (el.hasPointerCapture(pointerId)) el.releasePointerCapture(pointerId);
  scheduleLayout();
}

function createDivider(node) {
  const horizontal = node.axis === 'x';
  const el = document.createElement('div');
  el.className = 'divider ' + node.axis;
  el.tabIndex = 0;
  el.setAttribute('role', 'separator');
  el.setAttribute('aria-orientation', horizontal ? 'vertical' : 'horizontal');
  const point = e => horizontal ? e.clientX : e.clientY;
  function resize(offset) {
    const bar = geometry.bars.get(node);
    if (!bar?.available) return;
    node.ratio = Math.max(bar.min, Math.min(bar.max, offset)) / bar.available;
    scheduleLayout();
  }
  el.onpointerdown = e => {
    if (e.button !== 0 || drag) return;
    e.preventDefault();
    closePicker();
    el.setPointerCapture(e.pointerId);
    el.classList.add('dragging');
    drag = {node, el, pointerId: e.pointerId, start: point(e), offset: geometry.bars.get(node).offset};
  };
  el.onpointermove = e => {
    if (drag?.el === el && drag.pointerId === e.pointerId)
      resize(drag.offset + point(e) - drag.start);
  };
  el.onpointerup = el.onpointercancel = el.onlostpointercapture = e => {
    if (drag?.el !== el || drag.pointerId !== e.pointerId) return;
    if (e.type === 'pointerup' && point(e) !== drag.start)
      resize(drag.offset + point(e) - drag.start);
    finishDrag();
    tabs.get(active)?.term.focus();
  };
  el.ondblclick = () => { node.ratio = .5; scheduleLayout(); };
  el.onkeydown = e => {
    const keys = horizontal ? ['ArrowLeft', 'ArrowRight'] : ['ArrowUp', 'ArrowDown'];
    if (e.key === 'Enter') el.ondblclick();
    else if (keys.includes(e.key)) resize(geometry.bars.get(node).offset + (keys[0] === e.key ? -16 : 16));
    else return;
    e.preventDefault();
  };
  $('#panes').append(el);
  return el;
}

function createPane(tab) {
  const pane = document.createElement('div');
  pane.className = 'pane';
  pane.dataset.id = tab.id;
  const header = document.createElement('div');
  header.className = 'paneHead';
  const name = button(tab.name, () => activate(tab.id));
  name.className = 'paneName';
  name.append(span('', 'dot'), span(tab.name), span(String(tab.number), 'index'));
  name.ondblclick = () => toggleScreen(tab.id);
  const detach = button(label('detach'), () => {
    layout.detach(tab.id);
    setScreen('');
    activate(tab.id);
  });
  detach.append(icon('detach'));
  const full = button(label('fullHint'), () => toggleScreen(tab.id));
  full.append(icon('full'));
  header.append(name, detach, full);
  const surface = document.createElement('div');
  surface.className = 'surface';
  const pending = document.createElement('div');
  pending.className = 'pending';
  pending.setAttribute('role', 'status');
  const cancel = button('', () => post('cancelRetry', {id: tab.id}));
  pending.append(icon('prompt'), span(''), cancel);
  pane.append(header, surface, pending);
  pane.addEventListener('pointerdown', e => {
    if (header.contains(e.target) || pending.contains(e.target)) return;
    if (active !== tab.id) activate(tab.id, false);
    tab.term.focus();
  }, true);
  surface.addEventListener('focusin', () => {
    if (active !== tab.id && !pane.hidden) activate(tab.id, false);
  });
  Object.assign(tab, {pane, header, surface, pending, detach, full});
  $('#panes').append(pane);
}

function describePane(tab) {
  const {state, pending, header} = tab;
  header.querySelector('.dot').className = 'dot ' + state;
  header.querySelector('.paneName').title = tab.name + ' · ' + label(state);
  for (const [button, key] of [[tab.detach, 'detach'], [tab.full, 'fullHint']]) {
    button.title = label(key);
    button.setAttribute('aria-label', button.title);
  }
  const retrying = state === 'retrying';
  pending.hidden = tab.ended || (tab.visible && state !== 'checking' && !retrying);
  pending.classList.toggle('retrying', retrying);
  const cancel = pending.querySelector('button');
  cancel.hidden = !retrying;
  cancel.textContent = cancel.title = label('cancelRetry');
  cancel.setAttribute('aria-label', cancel.title);
  pending.querySelector('span').textContent = retrying
    ? label('retryIn').replace('{0}', Math.max(1, Math.round(tab.retry.wait / 1000)))
        .replace('{1}', tab.retry.next).replace('{2}', tab.retry.limit)
    : label(state === 'checking' ? 'checking' : 'pending');
  if (tab.id === active) pending.id = 'pending';
  else pending.removeAttribute('id');
}

function setScreen(mode) {
  if (mode === screenMode) return;
  closePicker();
  finishDrag();
  if (Boolean(mode) !== Boolean(screenMode)) post('fullscreen', {enabled: Boolean(mode)});
  screenMode = mode;
  document.body.classList.toggle('fullscreen', Boolean(mode));
  $('#screenTools').hidden = !mode;
  showScreenTools();
}

function toggleScreen(id, group = false) {
  if (!tabs.has(id)) return;
  const requested = group && layout.leaves.get(id).parent ? 'group' : 'single';
  setScreen(screenMode === requested ? '' : requested);
  activate(id);
}

function showScreenTools() {
  clearTimeout(toolsTimer);
  const tools = $('#screenTools');
  tools.classList.toggle('reveal', Boolean(screenMode));
  if (screenMode) toolsTimer = setTimeout(() => tools.classList.remove('reveal'), 1800);
}

function closePicker() {
  $('#picker').hidden = true;
  $('#picker').replaceChildren();
  for (const b of [$('#splitX'), $('#splitY')]) b.setAttribute('aria-expanded', 'false');
}

function chooseSplit(axis) {
  const anchor = active;
  const trigger = $(axis === 'x' ? '#splitX' : '#splitY');
  const wasOpen = trigger.getAttribute('aria-expanded') === 'true';
  closePicker();
  if (!anchor || wasOpen) return tabs.get(anchor)?.term.focus();
  if (!layout.canSplit(geometry.panes.get(anchor), axis)) {
    notice('noRoom');
    tabs.get(anchor).term.focus();
    return;
  }
  const picker = $('#picker');
  const existing = [...tabs.values()].filter(t => layout.root(t.id) !== layout.root(anchor));
  const available = profiles.filter(p => p.canConnect);
  if (!existing.length && !available.length) return notice('noPane');
  if (existing.length) picker.append(span(label('moveTab'), 'pickerTitle'));
  for (const tab of existing) {
    const b = button(tab.name + ' · ' + label(tab.state), () => {
      closePicker();
      layout.place(anchor, tab.id, axis);
      activate(tab.id);
    });
    b.dataset.tab = tab.id;
    b.append(span('', 'dot ' + tab.state), span(tab.name), span(label('tab').replace('{0}', tab.number), 'index'));
    picker.append(b);
  }
  if (available.length) picker.append(span(label('newPane'), 'pickerTitle'));
  for (const p of available) {
    const b = button(p.name, () => {
      closePicker();
      tabs.get(anchor)?.term.focus();
      post('connect', {name: p.name, anchor, placement: axis});
    });
    b.dataset.profile = p.name;
    b.append(icon('add'), span(p.name));
    picker.append(b);
  }
  trigger.setAttribute('aria-expanded', 'true');
  picker.setAttribute('aria-label', trigger.title);
  picker.hidden = false;
  picker.style.left = Math.max(6, Math.min(trigger.offsetLeft,
    $('#work').clientWidth - picker.offsetWidth - 8)) + 'px';
  picker.style.top = $('.bar').offsetHeight + 'px';
  picker.querySelector('button').focus();
}
