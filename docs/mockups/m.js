// Mockup helper: builds the app shell around <template id="main"> and turns <i data-i="name"> into kit icons.
// Nothing here belongs to the app. ?dark shows the dark scheme.
(function () {
  if (/dark/.test(location.search)) document.documentElement.dataset.scheme = 'dark';
  const I = n => `<svg class="icon" aria-hidden="true" focusable="false"><use href="kit/icons.svg#${n}"></use></svg>`;
  const b = document.body.dataset;
  const app = b.app || 'Mail', appIcon = b.appIcon || 'mail';
  const places = JSON.parse(b.places || '[["inbox","Posteingang"],["file","Entwürfe"],["upload","Gesendet"],["folder","Ordner"],["star","Markiert"],["trash","Papierkorb"]]');
  const pill = JSON.parse(b.pill || '[["inbox","Posteingang"],["file","Entwürfe"],["upload","Gesendet"],["folder","Ordner"],["more","Mehr"]]');
  const cur = +(b.cur || 0);
  const navItems = places.map((p, i) => `<a class="nav-item" href="#"${i === cur ? ' aria-current="page"' : ''}>${I(p[0])}<span>${p[1]}</span>${p[2] ? `<span class="grow"></span><span class="bell-count">${p[2]}</span>` : ''}</a>`).join('');
  const tabs = pill.map((p, i) => `<a class="tab" href="#"${i === cur ? ' aria-current="page"' : ''}><span class="tab-pill">${I(p[0])}</span><span>${p[1]}</span></a>`).join('');
  const back = b.back ? `<a class="btn ghost icon-only" href="#" aria-label="Zurück" title="Zurück">${I('left')}</a>` : '';
  const main = document.getElementById('main').innerHTML.replace(/<i data-i="([a-z-]+)"><\/i>/g, (_, n) => I(n));
  const tail = (document.getElementById('tail') || { innerHTML: '' }).innerHTML.replace(/<i data-i="([a-z-]+)"><\/i>/g, (_, n) => I(n));
  document.body.insertAdjacentHTML('afterbegin', `<div class="shell">
<aside class="side"><a class="brand" href="#"><span class="btile">${I(appIcon)}</span><b>${app}</b></a><nav class="nav" aria-label="Orte">${navItems}</nav><nav class="nav nav-foot" aria-label="Einstellungen"><a class="nav-item" href="#">${I('bell')}<span>Mitteilungen</span></a><a class="nav-item" href="#">${I('sliders')}<span>Einstellungen</span></a><a class="person" href="#"><span class="avatar">M</span><span class="person-name">Max Beispiel</span></a></nav></aside>
<div class="shell-body">
<header class="shell-head${b.back ? ' has-back' : ''}">${back}<a class="head-brand" href="#"><span class="btile">${I(appIcon)}</span><b>${app}</b></a><div class="shell-title">${b.title || ''}</div><span class="grow"></span><a class="bell head-bell" href="#" aria-label="Mitteilungen">${I('bell')}</a><a class="person-button" href="#" aria-label="Konto"><span class="avatar">M</span></a><button class="btn ghost icon-only head-more" type="button" aria-label="Mehr" title="Mehr">${I('more')}</button></header>
<main class="shell-main" id="main-out">${main}</main>
</div>
${b.nopill ? '' : `<div class="pill"><nav class="shell-tabs" aria-label="Orte"><div class="tabs-scroll">${tabs}</div></nav></div>`}
${tail}
</div>`);
})();
