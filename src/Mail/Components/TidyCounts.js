// Aufräumen, the mails of a group: the boxes post by themselves (base's TickRows.js). Here the figures follow: the sender's, "all senders", the bar, and "Übernehmen" switches the group off when nothing is left.
const senders = () => [...document.querySelectorAll('#tidy-senders .tickrow')];
const mails = () => document.querySelectorAll('#tidy-mails .tickrow');
const format = new Intl.NumberFormat(document.documentElement.lang || undefined);

const tick = (row, on) => {
  row.classList.toggle('off', !on);
  row.querySelector('.tickrow-box')?.setAttribute('aria-checked', on ? 'true' : 'false');
};
const left = (row) => (row.dataset.left === undefined ? (row.classList.contains('off') ? 0 : Number(row.dataset.count)) : Number(row.dataset.left));
const set = (row, n) => {
  row.dataset.left = String(n);
  const end = row.querySelector('.tickrow-end');
  if (end) end.textContent = format.format(n);
};

function count() {
  let total = 0;
  const [all, ...rows] = senders();
  for (const row of rows) total += left(row);
  if (all) { set(all, total); tick(all, total > 0); }
  const figure = document.querySelector('.sum-bar .sum-figure b');
  if (figure) figure.textContent = format.format(total);
  const take = document.querySelector('.sum-bar a.btn');
  if (take && take.dataset.group) {
    const url = new URL(take.href, location.href);
    const off = new Set((url.searchParams.get('off') || '').split(',').filter(Boolean));
    if (total === 0) off.add(take.dataset.group); else off.delete(take.dataset.group);
    if (off.size) url.searchParams.set('off', [...off].join(',')); else url.searchParams.delete('off');
    take.href = url.pathname + url.search;
  }
}

document.addEventListener('tickrow', (e) => {
  const { row, on } = e.detail;
  const list = row.closest('ul').id;
  const [all, ...rows] = senders();
  if (list === 'tidy-mails') {
    const who = rows.find((r) => r.dataset.key === row.dataset.key);
    if (who) { const n = Math.max(0, Math.min(Number(who.dataset.count), left(who) + (on ? 1 : -1))); set(who, n); tick(who, n > 0); }
  } else if (row === all) {
    for (const r of rows) { set(r, on ? Number(r.dataset.count) : 0); tick(r, on); }
    for (const r of mails()) tick(r, on);
  } else {
    set(row, on ? Number(row.dataset.count) : 0);
    for (const r of mails()) if (r.dataset.key === row.dataset.key) tick(r, on);
  }
  count();
});
