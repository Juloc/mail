// The mark of a machine drawn in the browser, the same result as ServerMark.cs (decision 963; tests/Base.Tests/js/server-mark-examples.json checks both). The stylesheet draws the label from data-l.
import { h, icon } from './dom.js';

export function colourOf(key, chosen) {
  if (/^[0-9]$/.test(chosen ?? '')) return Number(chosen);
  let hash = 2166136261;
  for (let i = 0; i < key.length; i++) hash = Math.imul(hash ^ key.charCodeAt(i), 16777619) >>> 0;
  return hash % 10;
}

// a chosen label counts when it has at most three visible characters
function cleanLabel(text) {
  const label = String(text ?? '').trim();
  if (!label || label.length > 12 || /\p{Cc}/u.test(label)) return '';
  return [...new Intl.Segmenter().segment(label)].length <= 3 ? label : '';
}

export function labelOf(name, chosen) {
  const own = cleanLabel(chosen);
  if (own) return own;
  // words stand apart by a space ("Home Assistant": HA); a single one gives three letters ("Dev-Desktop": DEV)
  const words = String(name ?? '').normalize('NFC').split(/\s+/u).map((w) => w.replace(/[^\p{L}\p{Nd}]+/gu, '')).filter(Boolean);
  if (!words.length) return '?';
  const two = words.length > 1 ? [[...words[0]][0], [...words[1]][0]] : [...words[0]].slice(0, 3);
  // one character in, one out (as the server's invariant capitals): a sharp s stays
  return two.map((c) => { const up = c.toUpperCase(); return [...up].length === 1 ? up : c; }).join('');
}

/** The mark as an element. `of`: { key, name, sign, colour, label, small }; `host` carries the sprite's address (data-icons, data-pack). */
export function serverMark({ key, name, sign, colour, label, small }, host) {
  return h('span', { class: `mk cat-${colourOf(key, colour)}${small ? ' mk-s' : ''}`, 'data-l': labelOf(name, label), 'aria-hidden': 'true' }, h('i', null, icon(host, sign)));
}
