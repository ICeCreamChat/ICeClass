'use strict';

class BanbanPcmCapture extends AudioWorkletProcessor {
  constructor() {
    super();
    this.reset();
    this.port.onmessage = () => {
      this.flush();
      this.finished = true;
      this.port.postMessage({finished: true});
    };
  }

  reset() {
    this.buffer = new DataView(new ArrayBuffer(2048));
    this.length = 0;
  }

  flush() {
    if (!this.length) return;
    const pcm = this.length === this.buffer.byteLength ? this.buffer.buffer : this.buffer.buffer.slice(0, this.length);
    this.port.postMessage({pcm}, [pcm]);
    this.reset();
  }

  process(inputs) {
    if (this.finished) return false;
    const channel = inputs[0]?.[0];
    if (!channel) return true;
    for (const sample of channel) {
      this.buffer.setInt16(this.length, Math.round(Math.max(-1, Math.min(1, sample)) * 32767), true);
      this.length += 2;
      if (this.length === this.buffer.byteLength) this.flush();
    }
    return true;
  }
}

registerProcessor('banban-pcm', BanbanPcmCapture);
