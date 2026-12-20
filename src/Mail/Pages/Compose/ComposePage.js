// The compose form: a file input can only send its files in a multipart form, so the form is made one here.
(() => {
  const form = document.getElementById('compose');
  if (form) form.enctype = 'multipart/form-data';
})();
