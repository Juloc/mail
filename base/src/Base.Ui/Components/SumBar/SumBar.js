// SumBar with data-follow: asks the part again every two seconds while something runs and puts the new figures in place; data-done loads the page again. Without script the page says what stood when it was written.
import { fragment } from './dom.js';

async function tick() {
  const bar = document.querySelector('.sum-bar[data-follow]');
  if (!bar) return;
  try {
    const url = new URL(bar.dataset.follow, location.href);
    if (url.origin !== location.origin) return;
    const answer = await fetch(url, { credentials: 'same-origin', headers: { Accept: 'text/html', 'X-Base-Part': '1' }, redirect: 'error', signal: AbortSignal.timeout(20000) });
    if (!answer.ok) throw new Error('status ' + answer.status);
    const next = fragment(await answer.text()).querySelector('.sum-bar');
    if (next) {
      const done = next.dataset.done;
      if (done && new URL(done, location.href).origin === location.origin) { location.replace(done); return; }
      // the keys keep the focus: only figures and tracks are replaced
      for (const part of ['.sum-figure', '.sum-track']) {
        const now = bar.querySelector(part), then = next.querySelector(part);
        if (now && then && now.outerHTML !== then.outerHTML) now.replaceWith(then);
      }
    }
  } catch { /* the next turn asks again */ }
  setTimeout(tick, 2000);
}
setTimeout(tick, 2000);
