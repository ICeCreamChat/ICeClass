(() => {
  const tracks = new Set(), recorders = new Set(), pending = new Set();
  const id = crypto.randomUUID();
  let previous, hidden = false;
  const emit = busy => {
    if (busy === previous) return;
    previous = busy;
    window.chrome.webview.postMessage({type: "iceclass-update-work", id, busy});
  };
  const report = () => !hidden && emit(tracks.size + recorders.size + pending.size > 0 ||
    [...document.querySelectorAll('dialog[open], [role="dialog"]:not([hidden])')].some(dialog => dialog.getClientRects().length > 0));
  new MutationObserver(report).observe(document, {subtree: true, childList: true, attributes: true,
    attributeFilter: ["open", "hidden", "class", "style", "role"]});
  window.addEventListener("pagehide", () => { hidden = true; emit(false); });
  window.addEventListener("pageshow", () => { hidden = false; report(); });
  const devices = navigator.mediaDevices;
  if (devices?.getUserMedia) {
    const original = devices.getUserMedia;
    devices.getUserMedia = async function(...args) {
      const request = {}; pending.add(request); report();
      try {
        const stream = await original.apply(this, args);
        for (const track of stream.getTracks()) {
          tracks.add(track);
          const clear = () => { tracks.delete(track); report(); };
          track.addEventListener("ended", clear, {once: true});
          const stop = track.stop;
          track.stop = function() { try { return stop.call(this); } finally { clear(); } };
        }
        return stream;
      } finally { pending.delete(request); report(); }
    };
  }
  if (typeof MediaRecorder !== "undefined") {
    const start = MediaRecorder.prototype.start;
    MediaRecorder.prototype.start = function(...args) {
      // A failed second start must leave the active recording registered.
      const result = start.apply(this, args);
      if (!recorders.has(this)) {
        const clear = () => {
          // A previous stop event may arrive after the recorder was restarted.
          if (this.state === "recording" || this.state === "paused") return;
          this.removeEventListener("stop", clear);
          this.removeEventListener("error", clear);
          recorders.delete(this);
          report();
        };
        this.addEventListener("stop", clear);
        this.addEventListener("error", clear);
        recorders.add(this);
        report();
      }
      return result;
    };
  }
})();
