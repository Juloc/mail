// <mail-rows> (stopgap, to base): base's LiveRegion and base's numbered Pager together for a list of mail. It stands in the region after the rows.
// 1. base's Table gives its tbody no id, but a pager with page numbers names its rows by one: the tbody gets "mail-rows", and the pager is told where the rows of a fetched page are. (Set here and not by the server's
//    markup: the region compares its own copy, taken before this runs.)
// 2. The region writes what the server's page holds now, so new mail pushes the last rows of that page out, although the rows after them are on the screen: they are put back.
// 3. A mail the pager had added and the server now holds in its page stands once.
// 4. A person who has scrolled keeps the row under their eyes where it was.
const rowsOf = (region) => region.querySelector('b-table tbody, ul.split-list');
const keyOf = (row) => window.baseList.rowKey(row);

const listOf = window.baseList.listOf;
window.baseList.listOf = (pager, doc) => (pager.dataset.into === 'mail-rows' ? doc.querySelector('b-table[data-key="mail"] tbody') : listOf(pager, doc));

function watch(region, start) {
  let order = [];          // the rows as they stood last
  let anchor = null;       // the first row seen, and where

  const rows = () => {
    const list = rowsOf(region);
    if (!list) return [];
    if (list.localName === 'tbody') list.id = 'mail-rows';
    return [...list.children];
  };

  const look = () => {
    const list = rowsOf(region);
    if (!list) return;
    const box = window.baseList.scrollerOf(list);
    const top = box ? box.getBoundingClientRect().top : Math.max(0, document.querySelector('.shell-head')?.getBoundingClientRect().bottom ?? 0);
    const scrolled = (box ? box.scrollTop : scrollY) > 0 && list.getBoundingClientRect().top < top;
    const row = scrolled ? [...list.children].find((r) => r.getBoundingClientRect().bottom > top + 8) : null;
    anchor = row ? { row, box, top: row.getBoundingClientRect().top } : null;
  };

  // the row as it stands now: the region may have written it anew; when its mail is gone, the next one that is still there takes its place
  const still = (row) => {
    if (row.isConnected) return row;
    const now = new Map(rows().map((r) => [keyOf(r), r]));
    for (let i = order.indexOf(row); i >= 0 && i < order.length; i++) {
      const r = order[i].isConnected ? order[i] : now.get(keyOf(order[i]));
      if (r) return r;
    }
    return null;
  };

  const changed = () => {
    const now = rows();
    const known = new Set(order);
    const born = now.filter((r) => !known.has(r));
    // the pager only adds rows, each marked with its page; anything else is the region's doing
    if (order.some((r) => !r.isConnected) || born.some((r) => !r.dataset.pg)) {
      const list = rowsOf(region);
      for (const r of born) r.dataset.pg = r.dataset.pg || start;
      const again = new Set(born.map(keyOf).filter(Boolean));
      for (const r of order) if (r.isConnected && again.has(keyOf(r))) r.remove();
      // the rows of the server's page that fell off its end, one for each row that came in above them
      const page = order.filter((r) => r.dataset.pg === start);
      let kept = page.length;
      while (kept > 0 && !page[kept - 1].isConnected && !again.has(keyOf(page[kept - 1]))) kept--;
      const last = page[kept - 1];
      const above = born.filter((r) => !last || !last.isConnected || r.compareDocumentPosition(last) & Node.DOCUMENT_POSITION_FOLLOWING).length;
      const back = page.slice(kept, kept + above);
      if (back.length && list) {
        const next = [...list.children].find((r) => Number(r.dataset.pg) > Number(start));
        for (const r of back) list.insertBefore(r, next ?? null);
        list.dispatchEvent(new CustomEvent('b-updated', { bubbles: true }));
      }
      const held = anchor && still(anchor.row);
      if (held) {
        const by = held.getBoundingClientRect().top - anchor.top;
        if (by && anchor.box) anchor.box.scrollTop += by; else if (by) scrollBy({ top: by, behavior: 'instant' });
      }
    }
    order = rows();
    look();
  };

  order = rows();
  for (const r of order) r.dataset.pg = r.dataset.pg || start;
  new MutationObserver(changed).observe(region, { childList: true, subtree: true });
  let frame = 0;
  addEventListener('scroll', () => { if (!frame) frame = requestAnimationFrame(() => { frame = 0; if (region.isConnected) look(); }); }, { capture: true, passive: true });
}

customElements.define('mail-rows', class extends HTMLElement {
  connectedCallback() {
    const region = this.closest('b-region');
    if (!region || region.mailRows) return;
    region.mailRows = true;
    watch(region, this.dataset.page);
  }
});
