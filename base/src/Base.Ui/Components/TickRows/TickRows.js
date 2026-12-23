// TickRows: a press on a box posts the form in the background and the row turns at once; the page hears "tickrow" (detail: { row, on }) and counts along. Without script the button posts the whole page.
document.addEventListener('click', async (e) => {
  const box = e.target.closest?.('.tickrow-list .tickrow-box');
  if (!box || !box.form || box.dataset.busy) return;
  e.preventDefault();
  const row = box.closest('.tickrow');
  const on = box.getAttribute('aria-checked') === 'false';
  const paint = (now) => { box.setAttribute('aria-checked', now ? 'true' : 'false'); row.classList.toggle('off', !now); };
  paint(on);
  box.dataset.busy = '1';
  try {
    const body = new URLSearchParams(new FormData(box.form));
    body.set(box.name, box.value);
    body.set('tick', on ? '1' : '0');          // which way the box was turned; without script the box was on, so a press means "take it off"
    const answer = await fetch(box.form.action, { method: 'POST', body, credentials: 'same-origin', redirect: 'manual', signal: AbortSignal.timeout(20000) });
    if (!answer.ok && answer.type !== 'opaqueredirect') throw new Error('status ' + answer.status);
    row.dispatchEvent(new CustomEvent('tickrow', { bubbles: true, detail: { row, on } }));
  } catch {
    paint(!on);
  } finally {
    delete box.dataset.busy;
  }
});
