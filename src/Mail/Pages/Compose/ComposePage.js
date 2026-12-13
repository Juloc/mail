// The compose form: a file input can only send its files in a multipart form, so the form is made one here, and the chosen files are shown as chips with a remove button.
(() => {
  const form = document.getElementById('compose');
  const input = document.getElementById('compose-files');
  const list = form && form.querySelector('.mc-chips');
  if (!form || !input || !list) return;
  form.enctype = 'multipart/form-data';
  let files = [];
  const size = (n) => n < 1024 ? n + ' B' : n < 1048576 ? Math.round(n / 1024) + ' KB' : (n / 1048576).toFixed(1) + ' MB';
  const show = () => {
    list.replaceChildren(...files.map((f, i) => {
      const chip = document.createElement('span');
      chip.className = 'chip';
      const remove = document.createElement('button');
      remove.type = 'button';
      remove.className = 'chip-x';
      remove.textContent = '×';
      remove.setAttribute('aria-label', list.dataset.remove || '');
      remove.addEventListener('click', () => { files.splice(i, 1); sync(); });
      chip.append(document.createTextNode(f.name + ' · ' + size(f.size)), remove);
      return chip;
    }));
  };
  const sync = () => {
    const all = new DataTransfer();
    files.forEach((f) => all.items.add(f));
    input.files = all.files;
    show();
  };
  input.addEventListener('change', () => { files = files.concat(Array.from(input.files)); sync(); });
})();
