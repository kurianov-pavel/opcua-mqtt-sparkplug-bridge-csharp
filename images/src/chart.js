// Small helpers for the article pictures. Each page draws one SVG; render.ps1 turns it into a PNG.
const NS = 'http://www.w3.org/2000/svg';

function el(parent, name, attrs = {}, text) {
  const e = document.createElementNS(NS, name);
  for (const [key, value] of Object.entries(attrs)) e.setAttribute(key, value);
  if (text !== undefined) e.textContent = text;
  parent.appendChild(e);
  return e;
}

function svg(width, height) {
  return el(document.body, 'svg', { width, height, viewBox: `0 0 ${width} ${height}` });
}

function text(parent, x, y, cls, content, attrs = {}) {
  return el(parent, 'text', { x, y, class: cls, ...attrs }, content);
}

// A horizontal bar: square at the baseline, rounded at the data end.
function hbar(parent, x, y, length, thickness, fill, r = 4) {
  const len = Math.max(length, r);
  const d = `M${x},${y} h${len - r} a${r},${r} 0 0 1 ${r},${r} v${thickness - 2 * r} ` +
            `a${r},${r} 0 0 1 ${-r},${r} h${-(len - r)} z`;
  return el(parent, 'path', { d, fill });
}

// A meter: a light track for the whole, a fill for the part.
function meter(parent, x, y, length, thickness, share, fill, track) {
  el(parent, 'rect', { x, y, width: length, height: thickness, rx: 4, fill: track });
  if (share > 0) el(parent, 'rect', { x, y, width: Math.max(length * share, 8), height: thickness, rx: 4, fill });
}

function arrow(parent, x1, y1, x2, y2, stroke = '#666666', width = 2) {
  const angle = Math.atan2(y2 - y1, x2 - x1), head = 7;
  el(parent, 'line', { x1, y1, x2: x2 - Math.cos(angle) * 3, y2: y2 - Math.sin(angle) * 3, stroke, 'stroke-width': width, 'stroke-linecap': 'round' });
  const p = a => `${x2 - head * Math.cos(angle + a)},${y2 - head * Math.sin(angle + a)}`;
  el(parent, 'polygon', { points: `${x2},${y2} ${p(0.45)} ${p(-0.45)}`, fill: stroke });
}

const number = n => n.toLocaleString('en-US');
