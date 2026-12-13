// Decode an already received WebRTC track. The worklet sends PCM to the host
// and leaves all output channels silent.
export class PhoneLessonAudio {
  constructor(changed, receive) { this.changed = changed; this.receive = receive; }
  get active() { return !!this.node && this.context?.state === 'running'; }
  resume() {
    if (!window.AudioContext) return null;
    try {
      if (!this.context) {
        const context = this.context = new AudioContext();
        this.module = context.audioWorklet.addModule('/assets/lesson-audio-worklet.js').catch(() => false);
        context.addEventListener('statechange', this.changed);
      }
      if (this.context.state === 'suspended') void this.context.resume().catch(() => {});
      return this.context;
    } catch { return null; }
  }
  use(track) {
    if ((this.track ?? null) === track) return;
    this.track = track;
    this.source?.disconnect();
    if (this.node) {
      this.node.port.onmessage = null;
      this.node.port.close();
      this.node.disconnect();
    }
    if (this.element) this.element.srcObject = null;
    this.node = this.source = null;
    if (track) void this.connect(track);
  }
  async connect(track) {
    const context = this.resume();
    if (!context) return;
    const setup = this.setup = {};
    try {
      if (await this.module === false || this.setup !== setup || this.track !== track) return;
      const stream = new MediaStream([track]);
      // Chromium needs a playing media element to drive remote WebRTC audio.
      this.element ??= new Audio();
      this.element.muted = true;
      this.element.srcObject = stream;
      void this.element.play().catch(() => {});
      const node = new AudioWorkletNode(context, 'lesson-pcm', { channelCount: 1, channelCountMode: 'explicit' });
      this.node = node;
      this.source = context.createMediaStreamSource(stream);
      this.source.connect(node);
      node.connect(context.destination);
      node.port.onmessage = event => {
        if (node !== this.node || !this.active) return;
        const bytes = new Uint8Array(event.data.pcm);
        let binary = '';
        for (let offset = 0; offset < bytes.length; offset += 1024)
          binary += String.fromCharCode(...bytes.subarray(offset, offset + 1024));
        // Use the audio clock rather than arrival time if the UI thread was busy.
        const delay = Math.max(0, context.currentTime - event.data.end);
        this.receive(btoa(binary), Date.now() - Math.round(delay * 1000));
      };
      this.changed();
    } catch {
      // Do not fall back to the classroom microphone without an explicit action.
      this.source?.disconnect(); this.node?.disconnect();
      this.source = this.node = null;
      if (this.element) this.element.srcObject = null;
      this.changed();
    }
  }
  dispose() {
    this.use(null);
    this.context?.removeEventListener('statechange', this.changed);
    void this.context?.close().catch(() => {});
  }
}
