// "Verschieben" asks which folder over the page (base's DialogHost), from a row's menu and from an opened mail as it does for chosen mails. Without script the question is a page of its own.
document.addEventListener('submit', (event) => {
  const form = event.target;
  if (!(form instanceof HTMLFormElement) || event.defaultPrevented) return;
  const data = new FormData(form, event.submitter);
  // the question: base's dialog takes the post of a button that says so
  if (data.get('do') === 'move') event.submitter?.setAttribute('data-dialog', '');
  // the answer for an opened mail goes out as an ordinary post, so the browser follows it to the list (base's dialog would load the mail's page again)
  else if (data.get('do') === 'move_to' && data.has('account')) event.stopPropagation();
}, true);
