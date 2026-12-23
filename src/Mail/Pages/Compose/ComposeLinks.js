// The writing window (base's b-window) and the links that open it. A link to /compose (new, reply, forward, a draft) puts that mail into the window over the page the person is on: the link's own address is posted to
// /compose/open and the page is loaded again, where it was. Without this file the link leads to the page /compose. Chosen files are kept at once (the window's own background save takes no files), and the address
// fields suggest people from the own mail.
(() => {
  if (window.mailCompose) return;          // written by the list and by the window: once is enough
  window.mailCompose = true;

  const OPENS = (url) => url.origin === location.origin && url.pathname === '/compose' && !url.searchParams.has('outbox');
  const WINDOW = 'compose-window';
  const SCROLL = 'mail.scroll';

  const here = () => location.pathname + location.search;

  async function post(url, body, headers) {
    const answer = await fetch(url, { method: 'POST', body, credentials: 'same-origin', redirect: 'manual', headers: { 'X-Base': '1', ...headers } });
    return answer.type === 'opaqueredirect' || answer.ok;
  }

  const fieldsOf = (form) => {
    const body = new URLSearchParams();
    for (const [name, value] of new FormData(form)) if (typeof value === 'string') body.append(name, value);
    return body;
  };

  // what stands in the window is kept before the next mail takes its place
  const keep = () => {
    const form = document.getElementById(WINDOW);
    return form ? post('/compose?w=save', fieldsOf(form), { 'X-Base-Save': '1' }).catch(() => false) : Promise.resolve(true);
  };

  let busy = false;
  document.addEventListener('click', (event) => {
    if (event.defaultPrevented || event.button || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    const link = event.target instanceof Element ? event.target.closest('a[href]') : null;
    if (!link || link.target) return;
    const url = new URL(link.href);
    if (!OPENS(url) || location.pathname === '/compose') return;
    event.preventDefault();
    if (busy) return;
    busy = true;
    keep().then(() => post('/compose/open' + url.search, new URLSearchParams({ next: here() })))
      .then((ok) => { if (ok) location.reload(); else location.assign(url.href); }, () => location.assign(url.href));
  }, true);

  // the page behind stays where it was over a post of the window
  document.addEventListener('submit', (event) => {
    const form = event.target;
    if (form.id !== WINDOW && !form.classList.contains('cw-state')) return;
    try { sessionStorage.setItem(SCROLL, JSON.stringify([here(), window.scrollY])); } catch { /* a closed store: the page starts at its top */ }
  }, true);
  try {
    const kept = JSON.parse(sessionStorage.getItem(SCROLL) || 'null');
    sessionStorage.removeItem(SCROLL);
    if (kept && kept[0] === here()) window.scrollTo(0, kept[1]);
  } catch { /* nothing kept */ }

  // chosen files go to the server at once; the page comes back with them as chips of the window (base's file pick says "b-pick" after each choice)
  document.addEventListener('b-pick', (event) => {
    const form = document.getElementById(WINDOW);
    const input = event.target.querySelector('input[type="file"]');
    if (busy || !form || !form.contains(event.target) || !input?.files.length) return;
    busy = true;
    post('/compose?w=save', new FormData(form)).then((ok) => { if (ok) location.reload(); else busy = false; }, () => { busy = false; });
  });

  // what was said about the recipients goes as soon as one of them is changed: the window's notice, and on the page the red of the field
  document.addEventListener('input', (event) => {
    const field = event.target;
    if (!(field instanceof HTMLInputElement) || !/^w?(to|cc|bcc)$/.test(field.name)) return;
    (field.closest('b-window') ?? field.closest('form'))?.querySelector('.notice.danger')?.remove();
    const wrong = field.closest('.field.invalid');
    if (!wrong) return;
    wrong.classList.remove('invalid');
    wrong.querySelector('.field-error')?.remove();
    field.removeAttribute('aria-invalid');
  });

  // people of the own mail for the address fields
  const ADDRESS = /^w?(to|cc|bcc)$/;
  let timer = 0, list = null;
  document.addEventListener('input', (event) => {
    const field = event.target;
    if (!(field instanceof HTMLInputElement) || !ADDRESS.test(field.name) || !field.closest('form')) return;
    clearTimeout(timer);
    const value = field.value;
    const cut = value.lastIndexOf(',') + 1;
    const head = value.slice(0, cut) + (cut ? ' ' : '');
    const word = value.slice(cut).trim();
    if (word.length < 2 || word.includes('@') && word.includes('.') && word.endsWith('.com')) return;
    timer = setTimeout(async () => {
      try {
        const answer = await fetch('/compose/people?q=' + encodeURIComponent(word), { credentials: 'same-origin', headers: { 'X-Base': '1' } });
        if (!answer.ok || field.value !== value) return;
        const found = new DOMParser().parseFromString(await answer.text(), 'text/html').querySelectorAll('option');
        if (!list) { list = document.createElement('datalist'); list.id = 'compose-people'; document.body.append(list); }
        list.replaceChildren(...[...found].slice(0, 8).map((o) => {
          const option = document.createElement('option');
          option.value = head + o.value;
          option.label = head + (o.textContent || o.value);
          return option;
        }));
        field.setAttribute('list', list.id);
      } catch { /* no suggestions this time */ }
    }, 200);
  });

})();
