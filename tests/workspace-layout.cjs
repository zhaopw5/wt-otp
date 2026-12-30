'use strict';

const assert = require('node:assert/strict');
const PaneLayout = require('../gui/Web/layout.js');

const layout = new PaneLayout();
const ids = Array.from({length: 12}, (_, i) => 'tab-' + i);
for (const id of ids) layout.add(id);

// Reproducible sequence of moves, changes of active tab, detachments and closes.
let seed = 43;
function next(n) {
  seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
  return Math.floor(n * (seed / 4294967296));
}
for (let i = 0; i < 5000; i++) {
  const a = ids[next(ids.length)], b = ids[next(ids.length)];
  switch (next(8)) {
    case 0: layout.detach(b); break;
    case 1: layout.remove(b); layout.add(b); break;
    case 2: layout.place(a, b, 'replace'); break;
    default: layout.place(a, b, next(2) ? 'x' : 'y'); break;
  }
  const width = 160 + next(2000), height = 100 + next(1200);
  const view = layout.arrange(a, width, height);
  const expected = ids.filter(id => layout.root(id) === layout.root(a));
  assert.deepEqual([...view.panes.keys()].sort(), expected.sort());
  assert.equal(view.bars.size, expected.length - 1);
  const rects = [...view.panes.values(), ...Array.from(view.bars.values(), b => b.rect)];
  let area = 0;
  for (const box of rects) {
    assert(box.width >= 0 && box.height >= 0 && box.left >= 0 && box.top >= 0);
    assert(box.left + box.width <= width && box.top + box.height <= height);
    area += box.width * box.height;
  }
  assert.equal(area, width * height);
  const solo = layout.arrange(a, width, height, true);
  assert.deepEqual([...solo.panes.keys()], [a]);
  assert.equal(solo.bars.size, 0);
  assert.deepEqual(layout.arrange(a, width, height).panes, view.panes);
  for (const node of view.bars.keys()) node.ratio = next(101) / 100;
}
for (const id of ids) layout.remove(id);
assert.equal(layout.leaves.size, 0);
console.log('PASS 5000 mixed layout changes and full-screen round trips');
