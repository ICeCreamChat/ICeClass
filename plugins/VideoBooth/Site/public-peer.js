import { filterIceDescription, preferVideoCodecs, tuneVideoReceiver, usableIceCandidate } from './shared.js';

function candidateParts(candidate) {
  if (!usableIceCandidate(candidate)) return [];
  const parts = candidate.trim().split(/\s+/);
  return /^(?:a=)?candidate:/.test(parts[0]) && parts[1] === '1' && parts[6] === 'typ' ? parts : [];
}
function isLanHost(parts) {
  return /^udp$/i.test(parts[2]) && parts[7] === 'host' &&
    /^(?:10\.\d+\.\d+|192\.168\.\d+|172\.(?:1[6-9]|2\d|3[01])\.\d+)\.\d+$/.test(parts[4]);
}
export function gatherIce(peer, { localOnly = false, signal } = {}) {
  const config = peer.getConfiguration();
  const relayOnly = config.iceTransportPolicy === 'relay';
  const fast = localOnly && !relayOnly && !config.iceServers?.length;
  const candidates = () => (peer.localDescription?.sdp || '').split('\n').map(candidateParts);
  const usable = parts => parts.length && (!relayOnly || parts[7] === 'relay') &&
    !/^(?:0\.0\.0\.0|127\.|::(?:1)?$)/.test(parts[4]) && Number(parts[5]) > 0;
  return new Promise((resolve, reject) => {
    let quickTimer;
    const timer = setTimeout(() => finish(candidates().some(usable) ? null : new Error('连接准备超时，请重试。')), 12000);
    function finish(error) {
      clearTimeout(timer); clearTimeout(quickTimer);
      peer.removeEventListener('icegatheringstatechange', changed);
      peer.removeEventListener('icecandidate', candidate);
      signal?.removeEventListener('abort', aborted);
      if (error) reject(error); else resolve();
    }
    function aborted() { finish(new DOMException('连接准备已取消。', 'AbortError')); }
    function changed() {
      if (peer.iceGatheringState !== 'complete') return;
      if (candidates().some(usable)) finish();
      else finish(new Error(relayOnly ? '中转连接未准备好，请重试。' : '没有可用的连接地址，请检查网络后重试。'));
    }
    function startQuickTimer() {
      quickTimer ??= setTimeout(() => { if (candidates().some(isLanHost)) finish(); }, 200);
    }
    function candidate(event) { if (isLanHost(candidateParts(event.candidate?.candidate || ''))) startQuickTimer(); }
    peer.addEventListener('icegatheringstatechange', changed);
    if (fast) {
      peer.addEventListener('icecandidate', candidate);
      if (candidates().some(isLanHost)) startQuickTimer();
    }
    if (signal?.aborted) aborted();
    else { signal?.addEventListener('abort', aborted, { once: true }); changed(); }
  });
}

export function watchConnection(peer, notify) {
  let timer, active = true;
  const changed = () => {
    if (!active) return;
    const state = peer.connectionState;
    if (state === 'disconnected') {
      timer ??= setTimeout(() => {
        timer = undefined;
        if (active && peer.connectionState === state) notify(state);
      }, 5000);
    } else {
      clearTimeout(timer); timer = undefined; notify(state);
    }
  };
  peer.onconnectionstatechange = changed;
  return () => {
    active = false; clearTimeout(timer);
    if (peer.onconnectionstatechange === changed) peer.onconnectionstatechange = null;
  };
}

async function request(url, options, signal) {
  const controller = new AbortController();
  const cancelled = new DOMException('连接请求超时或已取消。', 'AbortError');
  let abort;
  const cancellation = new Promise((_, reject) => {
    abort = () => { controller.abort(); reject(cancelled); };
  });
  if (signal.aborted) throw cancelled;
  const timer = setTimeout(abort, 5000);
  signal.addEventListener('abort', abort, { once: true });
  try {
    const received = fetch(url, { ...options, cache: 'no-store', signal: controller.signal }).then(async response => {
      const data = response.status === 200 || response.status === 400 ? await response.json().catch(error => {
        if (error.name !== 'SyntaxError') throw error;
        return null;
      }) : null;
      return { status: response.status, data };
    });
    return await Promise.race([received, cancellation]);
  } finally {
    clearTimeout(timer); signal.removeEventListener('abort', abort);
  }
}

export class PublicReceiver {
  constructor(config, api, callbacks) {
    this.config = config; this.api = api; this.callbacks = callbacks;
    this.disposed = false; this.accepted = false; this.stream = null;
    this.cancellation = new AbortController();
    this.peer = new RTCPeerConnection({ iceServers: [] });
    this.control = this.peer.createDataChannel('videobooth-control');
    this.control.onopen = () => { if (!this.disposed) callbacks.open(); };
    this.control.onmessage = event => {
      if (this.disposed || typeof event.data !== 'string' || event.data.length > 4096) return;
      try { callbacks.message(JSON.parse(event.data)); } catch (_) { }
    };
    this.peer.ontrack = event => {
      if (this.disposed || event.track.kind !== 'video') return;
      tuneVideoReceiver(event.receiver);
      this.stream = event.streams[0] || new MediaStream([event.track]);
      callbacks.stream(this.stream);
      event.track.onunmute = () => { if (!this.disposed) callbacks.stream(this.stream); };
    };
    this.stopWatching = watchConnection(this.peer, state => callbacks.state(state));
    this.prepare().catch(error => this.fail(error));
  }
  async prepare() {
    const transceiver = this.peer.addTransceiver('video', { direction: 'recvonly' });
    preferVideoCodecs(transceiver);
    await this.peer.setLocalDescription(await this.peer.createOffer());
    await gatherIce(this.peer, { localOnly: true, signal: this.cancellation.signal });
    if (this.disposed) return;
    const { status, data: config } = await request(this.api('/api/public-phone/offer'), { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ generation: this.config.publicPhone.generation, offer: filterIceDescription(this.peer.localDescription) }) }, this.cancellation.signal);
    if (status !== 200 || !config) throw new Error(config?.error || '二维码准备失败，请点“更换配对”重试。');
    if (this.disposed) return;
    this.callbacks.prepared(config);
    if (!this.disposed) this.timer = setInterval(() => this.poll(), 450);
  }
  async poll() {
    if (this.disposed || this.polling || this.accepted) return;
    this.polling = true;
    try {
      const { status, data } = await request(this.api('/api/public-phone/answer?generation=' + encodeURIComponent(this.config.publicPhone.generation)),
        {}, this.cancellation.signal);
      if (this.disposed) return;
      if (status === 401 || status === 403) {
        this.fail(new Error('配对已经失效，请重新扫描电脑中的二维码。'));
        return;
      }
      if (status !== 200) return;
      try {
        if (data?.type !== 'answer' || typeof data.sdp !== 'string') throw new Error();
        await this.peer.setRemoteDescription(data);
        this.accepted = true; clearInterval(this.timer);
      } catch (_) { this.fail(new Error('手机连接信息无效，请重新配对。')); }
    } catch (_) { /* A later poll can recover from a transient network error. */ }
    finally { this.polling = false; }
  }
  send(type, payload) {
    if (this.control.readyState !== 'open') return false;
    this.control.send(JSON.stringify({ type, payload })); return true;
  }
  close() { /* Camera pause uses the data channel, leaving this reusable pairing open. */ }
  fail(error) {
    if (this.disposed) return;
    this.dispose(); this.callbacks.error(error);
  }
  dispose() {
    if (this.disposed) return;
    this.disposed = true; clearInterval(this.timer);
    this.cancellation.abort(); this.stopWatching(); this.peer.close(); this.stream = null;
  }
}
