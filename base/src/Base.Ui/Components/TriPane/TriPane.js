// TriPane: a row with data-pane asks for what it opens and puts it into the third area, without a new page; the step follows (s2), and a way back with data-step only turns the step. Without script every one of these is a plain link.
import { fragment, styled } from './dom.js';

const plain = (e) => e.button === 0 && !e.ctrlKey && !e.metaKey && !e.shiftKey && !e.altKey;
const step = (pane, n) => { pane.classList.remove('s0', 's1', 's2'); pane.classList.add('s' + n); };
let asked = 0;

document.addEventListener('click', async (e) => {
  if (!plain(e)) return;
  const pane = e.target.closest?.('.tri-pane');
  if (!pane) return;
  const back = e.target.closest('[data-step]');
  if (back) { e.preventDefault(); step(pane, Number(back.dataset.step)); return; }
  const link = e.target.closest('a[data-pane], .tickrow[data-pane] a.tickrow-body');
  if (!link) return;
  const address = link.dataset.pane ?? link.closest('[data-pane]').dataset.pane;
  const url = new URL(address, location.href);
  if (url.origin !== location.origin) return;
  e.preventDefault();
  for (const row of pane.querySelectorAll('.a2 .tickrow.current')) row.classList.remove('current');
  link.closest('.tickrow')?.classList.add('current');
  if (e.isTrusted) step(pane, 2);
  history.replaceState(history.state, '', link.href);
  const turn = ++asked;
  const into = pane.querySelector('.a3 > .tri-scroll');
  try {
    const answer = await fetch(url, { credentials: 'same-origin', headers: { Accept: 'text/html', 'X-Base-Part': '1' }, redirect: 'error', signal: AbortSignal.timeout(20000) });
    if (!answer.ok) throw new Error('status ' + answer.status);
    await styled(answer);
    const markup = await answer.text();
    if (turn !== asked) return;
    into.replaceChildren(fragment(markup));
    into.scrollTop = 0;
  } catch {
    if (turn === asked) location.href = link.href;
  }
});

// a wide screen with nothing open yet: the first row of the second area is opened, so the third is not empty (only where the page asks: data-auto)
for (const pane of document.querySelectorAll('.tri-pane[data-auto]')) {
  if (matchMedia('(min-width: 1251px)').matches) pane.querySelector('.a2 [data-pane] a.tickrow-body')?.click();
}
