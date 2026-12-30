'use strict';

// A leaf represents one live or finished tab. Splitting only changes references.
// Terminal buffers, focus targets and worker IDs stay with their original tabs.
class PaneLayout {
  static gap = 9;
  static minWidth = 184;
  static minHeight = 112;

  leaves = new Map();

  add(id) {
    this.leaves.set(id, {id, parent: null, width: PaneLayout.minWidth, height: PaneLayout.minHeight});
  }

  root(id) {
    let node = this.leaves.get(id);
    while (node?.parent) node = node.parent;
    return node;
  }

  substitute(old, next) {
    const parent = old.parent;
    if (parent) parent[parent.first === old ? 'first' : 'second'] = next;
    next.parent = parent;
    old.parent = null;
  }

  detach(id) {
    const leaf = this.leaves.get(id);
    const parent = leaf?.parent;
    if (!parent) return null;
    let neighbor = parent.first === leaf ? parent.second : parent.first;
    this.substitute(parent, neighbor);
    leaf.parent = null;
    while (!neighbor.id) neighbor = neighbor.first;
    return neighbor.id;
  }

  remove(id) {
    const next = this.detach(id);
    this.leaves.delete(id);
    return next;
  }

  place(anchor, id, axis) {
    const first = this.leaves.get(anchor), second = this.leaves.get(id);
    if (!first || !second || anchor === id || !['x', 'y', 'replace'].includes(axis)) return;
    this.detach(id);
    if (axis === 'replace') {
      this.substitute(first, second);
      return;
    }
    const pair = {first, second, axis, ratio: .5};
    this.substitute(first, pair);
    first.parent = second.parent = pair;
  }

  canSplit(box, axis) {
    if (!box) return false;
    const horizontal = axis === 'x';
    return (horizontal ? box.width : box.height) >= PaneLayout.gap +
      2 * (horizontal ? PaneLayout.minWidth : PaneLayout.minHeight);
  }

  // Minimum size includes the entire subtree on both sides of a divider.
  measure(node) {
    if (node.id) return;
    const {first, second, axis} = node;
    this.measure(first);
    this.measure(second);
    for (const dim of ['width', 'height']) {
      node[dim] = (dim === 'width') === (axis === 'x')
        ? first[dim] + second[dim] + PaneLayout.gap : Math.max(first[dim], second[dim]);
    }
  }

  arrange(id, width, height, solo = false) {
    const panes = new Map(), bars = new Map();
    const root = solo ? this.leaves.get(id) : this.root(id);
    if (root) {
      this.measure(root);
      visit(root, {left: 0, top: 0, width, height});
    }
    return {panes, bars};

    function visit(node, box) {
      if (node.id) {
        panes.set(node.id, box);
        return;
      }
      const {first, second, axis, ratio} = node;
      const size = axis === 'x' ? 'width' : 'height';
      const start = axis === 'x' ? 'left' : 'top';
      const gap = Math.min(PaneLayout.gap, Math.floor(box[size] / 3));
      const available = Math.max(0, box[size] - gap);
      // Temporarily compress a layout if the window shrinks. Keep its chosen ratio.
      const scale = Math.min(1, available / (first[size] + second[size]));
      const min = Math.round(first[size] * scale);
      const max = Math.max(min, available - Math.round(second[size] * scale));
      const offset = Math.min(max, Math.max(min, Math.round(available * ratio)));
      const edge = box[start] + offset;
      bars.set(node, {rect: {...box, [start]: edge, [size]: gap}, available, min, max, offset});
      visit(first, {...box, [size]: offset});
      visit(second, {...box, [start]: edge + gap, [size]: available - offset});
    }
  }
}

if (typeof module !== 'undefined') module.exports = PaneLayout;
