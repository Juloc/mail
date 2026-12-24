// <b-locked>: a locked frame with a second address (LockedFrame.ReplacedBy). The first frame is there at once; the second loads behind it and takes its place when it has loaded. Without script the browser reads the noscript inside and
// loads the second alone. Sandbox and title come from data- attributes the server wrote; the addresses are paths of this server, checked by the server.
class BLocked extends HTMLElement {
  connectedCallback() {
    if (this.dataset.started) return;
    this.dataset.started = '1';
    const first = this.#frame(this.dataset.first);
    const second = this.#frame(this.dataset.then);
    second.classList.add('locked-behind');
    second.tabIndex = -1;
    second.setAttribute('aria-hidden', 'true');
    second.addEventListener('load', () => {
      // a frame without an origin tells nothing of itself; where the browser notes the status of the request (not every browser does), an error answer keeps the readable first frame
      const answer = performance.getEntriesByName(second.src).pop();
      if (answer?.responseStatus >= 400) return second.remove();
      first.remove();
      second.classList.remove('locked-behind');
      second.removeAttribute('tabindex');
      second.removeAttribute('aria-hidden');
    }, { once: true });
    this.replaceChildren(first, second);
  }

  #frame(address) {
    const frame = document.createElement('iframe');
    frame.className = 'locked-frame';
    frame.setAttribute('sandbox', this.dataset.sandbox);
    frame.setAttribute('referrerpolicy', 'no-referrer');
    frame.setAttribute('loading', 'lazy');
    frame.title = this.dataset.title;
    frame.src = address;
    return frame;
  }
}

customElements.define('b-locked', BLocked);
