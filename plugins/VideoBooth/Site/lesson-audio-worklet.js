/* global AudioWorkletProcessor, registerProcessor, sampleRate, currentFrame */
const blockSize = 4000;
class LessonPcm extends AudioWorkletProcessor {
  constructor() {
    super();
    this.block = new Int16Array(blockSize);
    this.offset = this.phase = this.sum = this.count = this.energy = this.tail = 0;
  }
  process(inputs) {
    const channel = inputs[0]?.[0];
    if (!channel) return true;
    for (let i = 0; i < channel.length; i++) {
      this.sum += channel[i]; this.count++;
      this.phase += 16000;
      if (this.phase < sampleRate) continue;
      this.phase -= sampleRate;
      const value = Math.max(-1, Math.min(1, this.sum / this.count));
      this.sum = this.count = 0;
      this.block[this.offset++] = Math.round(value * 32767);
      this.energy += value * value;
      if (this.offset !== blockSize) continue;
      // Keep 1.5 seconds of tail so the host VAD can close an utterance.
      if (this.energy / blockSize > .000009) this.tail = 6;
      else if (this.tail) this.tail--;
      else { this.offset = this.energy = 0; continue; }
      const pcm = this.block.buffer;
      this.port.postMessage({ pcm, end: (currentFrame + i + 1) / sampleRate }, [pcm]);
      this.block = new Int16Array(blockSize);
      this.offset = this.energy = 0;
    }
    return true;
  }
}
registerProcessor('lesson-pcm', LessonPcm);
