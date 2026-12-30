'use strict';

let tabDrag;

function allowTabDrag(el, handle) {
  // Capture only the label. The close button and the window's drag region stay independent.
  let suppressClick = false;
  const owns = e => tabDrag?.el === el && tabDrag.pointerId === e.pointerId;
  handle.onpointerdown = e => {
    if (!e.isPrimary || e.button !== 0 || tabDrag || drag) return;
    suppressClick = false;
    e.preventDefault();
    if (tabs.size < 2) return;
    handle.setPointerCapture(e.pointerId);
    tabDrag = {el, handle, pointerId: e.pointerId, start: e.clientX, x: e.clientX,
      scroll: $('#tabs').scrollLeft, moving: false, frame: 0};
  };
  handle.onpointermove = e => {
    if (!owns(e)) return;
    if (!tabDrag.moving && Math.abs(e.clientX - tabDrag.start) < 5) return;
    tabDrag.moving = suppressClick = true;
    tabDrag.x = e.clientX;
    if (!tabDrag.frame) tabDrag.frame = requestAnimationFrame(updateTabDrag);
  };
  handle.onpointerup = e => {
    if (owns(e)) finishTabDrag(true, e.clientX);
  };
  handle.onpointercancel = handle.onlostpointercapture = e => {
    if (owns(e)) finishTabDrag();
  };
  for (const event of ['click', 'dblclick']) handle.addEventListener(event, e => {
    if (suppressClick && e.detail) {
      e.preventDefault();
      e.stopImmediatePropagation();
    }
  }, true);
}

function targetTab(el, x) {
  // A drop on the center of either neighbor should swap the tabs, even
  // though the close button shifts the center of the label to the left.
  let threshold = 2 / 3;
  for (const sibling of el.parentNode.children) {
    if (sibling === el) {
      threshold = 1 / 3;
      continue;
    }
    const rect = sibling.getBoundingClientRect();
    if (x < rect.left + rect.width * threshold) return sibling;
  }
  return null;
}

function updateTabDrag() {
  const {el, x, start, scroll} = tabDrag;
  const strip = $('#tabs');
  const {left, right} = strip.getBoundingClientRect();
  const speed = x < left + 24 ? -10 : x > right - 24 ? 10 : 0;
  const old = strip.scrollLeft;
  if (speed) strip.scrollLeft += speed;
  tabDrag.frame = old === strip.scrollLeft ? 0 : requestAnimationFrame(updateTabDrag);

  const before = targetTab(el, x);
  const last = strip.lastElementChild;
  const edge = before || (last === el ? el.previousElementSibling : last);
  if (tabDrag.marker) delete tabDrag.marker.dataset.drop;
  tabDrag.marker = edge;
  edge.dataset.drop = before ? 'before' : 'after';
  const shift = x - start + strip.scrollLeft - scroll;
  const origin = el.offsetLeft - strip.scrollLeft;
  const offset = Math.max(-origin, Math.min(strip.clientWidth - el.offsetWidth - origin, shift));
  el.style.transform = 'translateX(' + offset + 'px)';
  el.dataset.dragging = '';
}

function finishTabDrag(commit = false, x) {
  if (!tabDrag) return;
  const {el, handle, pointerId, moving, frame, marker} = tabDrag;
  tabDrag = null;
  cancelAnimationFrame(frame);
  if (handle.hasPointerCapture(pointerId)) handle.releasePointerCapture(pointerId);
  if (!moving) return;
  if (marker) delete marker.dataset.drop;
  delete el.dataset.dragging;
  el.style.removeProperty('transform');
  if (commit) {
    const strip = $('#tabs');
    strip.insertBefore(el, targetTab(el, x));
    // Keyboard traversal and close-neighbor selection use this same order.
    // Never reparent the terminal itself: its buffer and split tree stay intact.
    const order = [...strip.children].map(node => tabs.get(node.dataset.id));
    tabs.clear();
    for (const tab of order) tabs.set(tab.id, tab);
  }
  revealTab();
  tabs.get(active)?.term.focus();
}
