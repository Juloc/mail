// The keys of a number field (b-steps, FormControl.Steps): one step a press, held down it goes on; the field keeps its limits (stepUp and stepDown).
customElements.define('b-steps', class extends HTMLElement {
  #stop = null;
  #timer = 0;
  #held = false;

  connectedCallback() {
    this.#stop = new AbortController();
    const on = (target, type, run) => target.addEventListener(type, run, { signal: this.#stop.signal });
    const end = () => clearTimeout(this.#timer);
    on(this, 'pointerdown', (e) => {
      this.#held = false;
      const key = this.#key(e);
      if (!key || e.button !== 0) return;
      end();
      const again = (wait) => { this.#timer = setTimeout(() => { this.#held = true; if (this.#step(key)) again(80); }, wait); };
      again(450);
    });
    for (const type of ['pointerup', 'pointercancel', 'blur']) on(window, type, end);
    // a finger that slides off the key lets go
    on(this, 'pointerout', (e) => { const key = this.#key(e); if (key && !key.contains(e.relatedTarget)) end(); });
    // the step comes with the click, so a finger that only scrolls the page changes nothing; the click that ends a long press is no step more
    on(this, 'click', (e) => { const key = this.#key(e); if (key && !(this.#held && e.detail)) this.#step(key); });
    on(this, 'contextmenu', (e) => { if (this.#key(e)) e.preventDefault(); });
  }

  disconnectedCallback() { clearTimeout(this.#timer); this.#stop?.abort(); }

  #key(e) { return e.target instanceof Element ? e.target.closest('button[data-by]') : null; }

  #step(key) {
    const input = this.querySelector('input');
    if (!input || input.disabled || input.readOnly) return false;
    const was = input.value;
    if (key.dataset.by === '1') input.stepUp(); else input.stepDown();
    if (input.value === was) return false;
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
    return true;
  }
});
