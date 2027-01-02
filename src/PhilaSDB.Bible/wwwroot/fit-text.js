// <fit-text>: on a display set to fill the screen, makes the verse inside as large as fits.
// The server renders the verse and patches in each new one; only the browser knows how big the
// screen is, so sizing the text to it is the one bit of layout done here. Elsewhere it does nothing.
const fills = () => document.documentElement.dataset.size === "fill";

class FitText extends HTMLElement {
  connectedCallback() {
    if (!fills()) return;
    this.fit = this.fit.bind(this);
    // Refit when the screen changes size or a new verse is patched in
    this.resizes = new ResizeObserver(this.fit);
    this.resizes.observe(this);
    this.changes = new MutationObserver(this.fit);
    this.changes.observe(this, { childList: true, subtree: true, characterData: true });
    this.fit();
  }

  disconnectedCallback() {
    this.resizes?.disconnect();
    this.changes?.disconnect();
  }

  fits(content) {
    return content.scrollHeight <= this.clientHeight && content.scrollWidth <= this.clientWidth;
  }

  // Binary search for the largest font size that fits, between a floor and a cap that keeps a
  // three-word verse from becoming a few giant words
  fit() {
    const content = this.firstElementChild;
    if (!content || this.clientHeight === 0) return;
    const viewport = Math.min(window.innerHeight, window.innerWidth * 0.5625);
    let low = viewport * 0.02;
    let high = viewport * 0.12;
    for (let i = 0; i < 12; i++) {
      const size = (low + high) / 2;
      content.style.fontSize = `${size}px`;
      if (this.fits(content)) low = size;
      else high = size;
    }
    content.style.fontSize = `${low}px`;
  }
}

customElements.define("fit-text", FitText);
