// Back to the same row (LIST-01): a list that goes on by itself remembers the row the person left from and where it stood, and puts it there again when the person comes back: by the browser's Back, by the page's own back link or
// by a soft page change. A classic script the head waits for: <b-listback> stands at the end of the list's pager, so the place is set before the first paint. Rows that were added in place are asked again by Pager.js first (the list
// stays unseen for that moment). Kept per list in sessionStorage; nothing is sent anywhere.
(() => {
  if (customElements.get('b-listback')) return;
  const KEY = 'base.back:';
  const KEPT_MS = 30 * 60 * 1000;

  // the element the rows of a pager are added to, in the page or in a fetched one
  const listOf = (pager, doc) => {
    const into = pager.dataset.into;
    if (into) return doc.getElementById(into);
    if (!('whole' in pager.dataset)) return pager.previousElementSibling;
    const table = pager.closest('b-table') ?? pager.previousElementSibling;
    const body = table?.querySelector('tbody');
    if (!body || doc === document) return body ?? null;
    return doc.querySelectorAll('tbody')[[...document.querySelectorAll('tbody')].indexOf(body)] ?? null;
  };

  // the nearest area around an element that scrolls up and down by itself; null is the page
  const scrollerOf = (element) => {
    for (let box = element.parentElement; box && box !== document.body && box !== document.documentElement; box = box.parentElement) {
      if (/auto|scroll/.test(getComputedStyle(box).overflowY) && box.scrollHeight > box.clientHeight + 1) return box;
    }
    return null;
  };

  // what names a row: its id, else where its first link leads
  const rowKey = (row) => row.id || row.dataset?.id || row.querySelector?.('[id^="row-"]')?.id || row.querySelector?.('a[href]')?.getAttribute('href') || '';

  const addressOf = (pager) => {
    if (pager.dataset.back) return pager.dataset.back;
    const url = new URL(location.href);
    url.searchParams.delete('page');
    url.searchParams.delete('size');
    return url.pathname + url.search;
  };

  const read = (address) => { try { return JSON.parse(sessionStorage.getItem(KEY + address) ?? 'null'); } catch { return null; } };
  const write = (address, state) => { try { sessionStorage.setItem(KEY + address, JSON.stringify(state)); } catch { /* storage is off: the browser does what it does */ } };
  const forget = (address) => { try { sessionStorage.removeItem(KEY + address); } catch { /* as above */ } };

  const topOf = (box) => (box ? box.getBoundingClientRect().top : 0);

  const remember = (pager, row, list, click) => {
    const box = scrollerOf(list);
    write(addressOf(pager), { row: rowKey(row), off: row.getBoundingClientRect().top - topOf(box), from: Number(pager.dataset.lo || pager.dataset.page || 1), at: Date.now(), click });
  };

  // the first row that is still seen
  const firstSeen = (list) => {
    const top = Math.max(topOf(scrollerOf(list)), 0);
    return [...list.children].find((row) => row.getBoundingClientRect().bottom > top + 1);
  };

  // puts the row where it stood; false while the rows it needs are not there (the area cannot scroll that far yet)
  const place = (pager, state, sure) => {
    const list = listOf(pager, document);
    const row = list && [...list.children].find((r) => rowKey(r) === state.row);
    if (!row) return false;
    const box = scrollerOf(list);
    const by = row.getBoundingClientRect().top - topOf(box) - state.off;
    if (box) {
      if (!sure && box.scrollTop + by > box.scrollHeight - box.clientHeight + 1) return false;
      box.scrollTop += by;
    } else {
      if (!sure && scrollY + by > document.documentElement.scrollHeight - innerHeight + 1) return false;
      scrollBy({ top: by, behavior: 'instant' });
    }
    return true;
  };

  window.baseList = { listOf, scrollerOf, rowKey, addressOf, firstSeen, remember };

  customElements.define('b-listback', class extends HTMLElement {
    connectedCallback() {
      const pager = this.closest('b-pager');
      if (!pager) return;
      const address = addressOf(pager);
      const state = read(address);
      if (!state?.row || Date.now() - state.at > KEPT_MS) return;
      const type = performance.getEntriesByType('navigation')[0]?.type;
      if (!state.click && type !== 'back_forward' && type !== 'reload') return;
      // a list with page numbers begins at the page the first row in place was on
      if (pager.dataset.page && state.from !== Number(pager.dataset.page)) {
        const url = new URL(location.href);
        if (state.from > 1) url.searchParams.set('page', state.from); else url.searchParams.delete('page');
        write(address, { ...state, click: true });
        location.replace(url);
        return;
      }
      forget(address);
      history.scrollRestoration = 'manual';
      const settle = () => {
        const again = () => place(pager, state, true);
        again();
        window.navigation?.transition?.finished.then(again, () => {});
        if (document.readyState !== 'complete') addEventListener('load', again, { once: true });
      };
      if (place(pager, state, false)) { settle(); return; }
      // the rows come first: the list stays unseen, never longer than a moment
      const root = document.documentElement;
      const show = () => root.classList.remove('b-returning');
      root.classList.add('b-returning');
      setTimeout(show, 4000);
      pager.back = {
        ready: () => place(pager, state, false),
        done: () => { settle(); show(); pager.back = null; },
      };
      pager.comeBack?.();          // a soft page change: the pager is already awake
    }
  });

  // the row a person leaves from
  document.addEventListener('click', (e) => {
    const link = e.target instanceof Element ? e.target.closest('a[href]') : null;
    if (!link || e.button || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
    for (const pager of document.querySelectorAll('b-pager')) {
      const list = listOf(pager, document);
      if (!list?.contains(link)) continue;
      const row = [...list.children].find((r) => r.contains(link));
      if (row) remember(pager, row, list, true);
    }
  }, true);

  // leaving by any other way: the browser's Back finds the place again
  addEventListener('pagehide', () => {
    for (const pager of document.querySelectorAll('b-pager')) {
      const list = listOf(pager, document);
      if (!list || read(addressOf(pager))?.click) continue;
      const row = firstSeen(list);
      if (row && (scrollY > 0 || scrollerOf(list))) remember(pager, row, list, false);
    }
  });
})();
