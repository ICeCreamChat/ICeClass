export async function readJson(url, options) {
  const response = await fetch(url, options);
  let result = {};
  try { result = await response.json(); } catch (_) { }
  if (!response.ok) throw Object.assign(new Error(result.error || (response.status === 401 ? '配对已经失效，请重新扫描电脑中的二维码。' : '连接服务没有响应，请检查网络后重试。')), { status: response.status });
  return result;
}
export function cameraError(error) {
  const name = error && error.name;
  if (name === 'NotAllowedError' || name === 'SecurityError') return '摄像头权限未获允许。请在浏览器或系统设置中允许此页面使用摄像头。';
  if (name === 'NotFoundError' || name === 'DevicesNotFoundError') return '没有找到摄像头。请接入设备后刷新列表。';
  if (name === 'NotReadableError' || name === 'TrackStartError') return '无法打开摄像头，它可能被其他程序占用。关闭对应程序后重试。';
  if (name === 'OverconstrainedError') return '此摄像头不支持当前要求，请尝试其他摄像头或重新连接。';
  return error && error.message || '摄像头连接失败，请重新连接。';
}
export function stopTracks(stream) { if (stream) stream.getTracks().forEach(track => track.stop()); }
export function inWeChat() { return /MicroMessenger/i.test(navigator.userAgent); }
export function browserOpenHint() {
  return inWeChat() ? '请点微信右上角“…”选择用浏览器打开；也可以退出微信，用手机系统相机重新扫描电脑上的摄像头码。'
    : '请用较新的 Safari、Chrome、Edge 或系统浏览器重新扫描电脑上的摄像头码。';
}
export function reportPhoneStep(stage, error) {
  const query = new URLSearchParams(location.search);
  if (!query.get('room') || !query.get('join')) return;
  fetch('api/phone-status?' + query, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({
    stage, secureContext: !!window.isSecureContext, cameraApi: !!navigator.mediaDevices?.getUserMedia,
    webRtc: !!window.RTCPeerConnection, errorName: error?.name || null
  }) }).catch(() => {});
}
export function requireCamera() {
  if (!window.isSecureContext) throw Object.assign(new Error('尚未打开安全的摄像头页面，请重新扫描电脑上的摄像头码。'), { name: 'InsecureContextError' });
  if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia)
    throw Object.assign(new Error((inWeChat() ? '当前微信不能调用实时摄像头。' : '当前浏览器不能调用实时摄像头。') + browserOpenHint()), { name: 'CameraUnavailableError' });
}
export async function capturePhoneCamera(mode, previousTrack, isCurrent) {
  requireCamera();
  const facingMode = { ideal: mode };
  async function open() {
    for (const [width, height] of [[1920, 1080], [1280, 720]]) {
      for (const frameRate of [{ min: 24, ideal: 30, max: 30 }, { ideal: 30, max: 30 }]) {
        try {
          return await navigator.mediaDevices.getUserMedia({ audio: false, video: {
            facingMode, width: { ideal: width }, height: { ideal: height }, frameRate
          } });
        } catch (error) {
          if (error.name !== 'OverconstrainedError' || !isCurrent()) throw error;
        }
      }
    }
    return navigator.mediaDevices.getUserMedia({ audio: false, video: { facingMode } });
  }
  let stream;
  try { stream = await open(); }
  catch (error) {
    // Some phones can only open one camera at a time. Keep the transport while changing devices.
    if (previousTrack?.readyState !== 'live' || !isCurrent() || !['NotReadableError', 'TrackStartError', 'AbortError'].includes(error.name)) throw error;
    previousTrack.stop();
    stream = await open();
  }
  const track = stream.getVideoTracks()[0];
  try {
    if (isCurrent() && track?.getCapabilities?.().focusMode?.includes('continuous')) {
      const constraints = track.getConstraints?.() || {};
      await track.applyConstraints({ ...constraints, advanced: [...(constraints.advanced || []), { focusMode: 'continuous' }] });
    }
  } catch (_) { /* The camera is usable even if it rejects continuous focus. */ }
  return stream;
}

const LAN_BITRATE = 8_000_000;
const DIRECT_BITRATE = 5_000_000;
// Shanghai TURN/UDP, three 60 s noisy 1080p A4 runs at each cap. 2.8 Mbps was the highest with zero freezes in all three.
export const RELAY_BITRATE = 2_800_000;
const LAN_START_KBPS = 2500;
const ONLINE_START_KBPS = 1500;
// Shanghai TURN/UDP: 300 avoided the 30 kbps cliff in both delay-pulse trials and held up at 375 kbps.
const ONLINE_MIN_KBPS = 300;
const TURN_REISSUE_MS = 60 * 60 * 1000;
export const RECOVERY_FRAME_TIMEOUT_MS = 4500;

export function videoRouteBitrate(stats, fallback = RELAY_BITRATE) {
  if (stats?.route === 'relay') return RELAY_BITRATE;
  if (stats?.route !== 'direct') return fallback;
  return stats.localType === 'host' && stats.remoteType === 'host' ? LAN_BITRATE : DIRECT_BITRATE;
}

export function usableIceCandidate(line) {
  const host = /^(?:a=)?candidate:\S+\s+\d+\s+\S+\s+\d+\s+(\S+)\s+\d+\s+typ\s+host(?:\s|$)/i.exec(line);
  return !host || !/^(?:::ffff:)?(?:198\.(?:18|19)|169\.254)\.\d{1,3}\.\d{1,3}$/i.test(host[1]);
}

export function filterIceDescription({ type, sdp }) {
  return { type, sdp: sdp.replace(/^(a=candidate:[^\r\n]*)(?:\r?\n|$)/gm,
    (line, candidate) => usableIceCandidate(candidate) ? line : '') };
}

export function withVideoBitrateHints(sdp, startKbps = LAN_START_KBPS, minKbps) {
  return sdp.split(/(?=^m=)/m).map(section => {
    if (!section.startsWith('m=video ')) return section;
    const payloads = new Set([...section.matchAll(/^a=rtpmap:(\d+)[ \t]+(?:H264|VP8|VP9|AV1)\/90000\r?$/gim)]
      .map(match => match[1]));
    return section.replace(/^(a=fmtp:(\d+)[ \t]+[^\r\n]+)(\r?)$/gm, (original, line, payload, ending) => {
      if (!payloads.has(payload)) return original;
      const hints = [];
      if (!/(?:[; \t])x-google-start-bitrate\s*=/i.test(line)) hints.push(`x-google-start-bitrate=${startKbps}`);
      if (minKbps && !/(?:[; \t])x-google-min-bitrate\s*=/i.test(line)) hints.push(`x-google-min-bitrate=${minKbps}`);
      if (!hints.length) return original;
      const separator = line.trimEnd().endsWith(';') ? '' : ';';
      return `${line}${separator}${hints.join(';')}${ending}`;
    });
  }).join('');
}

function withPhoneOpus(sdp) {
  return sdp.split(/(?=^m=)/m).map(section => {
    if (!section.startsWith('m=audio ')) return section;
    const opus = /^a=rtpmap:(\d+) opus\/48000\/2(\r?\n)/im.exec(section);
    if (!opus) return section;
    const prefix = 'a=fmtp:' + opus[1] + ' ';
    const parameters = 'maxaveragebitrate=24000;usedtx=1;stereo=0';
    const fmtp = section.split(/\r?\n/).find(line => line.startsWith(prefix));
    if (!fmtp) return section.replace(opus[0], opus[0] + prefix + parameters + opus[2]);
    const kept = fmtp.slice(prefix.length).split(';').filter(part => !/^\s*(?:maxaveragebitrate|usedtx|stereo)\s*=/i.test(part));
    return section.replace(fmtp, prefix + [...kept, parameters].join(';'));
  }).join('');
}

function onlyTcpTurn(iceServers) {
  const turnUrls = (iceServers || []).flatMap(server => server.urls || []).filter(url => /^turns?:/i.test(url));
  return turnUrls.length > 0 && turnUrls.every(url => {
    const transport = /[?&]transport=(udp|tcp)(?:&|$)/i.exec(url)?.[1]?.toLowerCase();
    return transport ? transport === 'tcp' : /^turns:/i.test(url);
  });
}

export function preferVideoCodecs(transceiver) {
  if (transceiver?.receiver?.track?.kind !== 'video') return;
  try {
    const receiver = globalThis.RTCRtpReceiver;
    const sender = globalThis.RTCRtpSender;
    const [primary, alternate] = transceiver.direction === 'sendonly' ? [sender, receiver] : [receiver, sender];
    const codecs = primary?.getCapabilities?.('video')?.codecs || alternate?.getCapabilities?.('video')?.codecs;
    if (!codecs?.length) return;
    function rank({ mimeType, sdpFmtpLine }) {
      const fmtp = sdpFmtpLine || '';
      switch (mimeType.toLowerCase()) {
        case 'video/h264':
          if (!/(?:^|;)\s*packetization-mode\s*=\s*1\s*(?:;|$)/i.test(fmtp)) return 2;
          return /(?:^|;)\s*profile-level-id\s*=\s*42e0[\da-f]{2}\s*(?:;|$)/i.test(fmtp) ? 0 : 1;
        case 'video/vp9': return 3;
        case 'video/vp8': return 4;
        default: return 5;
      }
    }
    transceiver.setCodecPreferences?.([...codecs].sort((a, b) => rank(a) - rank(b)));
  } catch (_) { /* Use native negotiation when the browser does not accept codec preferences. */ }
}

export function clearCameraContentHint(track) {
  try { track.contentHint = ''; } catch (_) { /* Older browsers may not expose a setter. */ }
}

export async function tuneVideoSender(sender, maxBitrate = RELAY_BITRATE) {
  if (sender?.track?.kind !== 'video') return false;
  clearCameraContentHint(sender.track);
  for (const mode of ['balanced-30', '30-fps', 'balanced', 'bitrate']) {
    try {
      const parameters = sender.getParameters();
      if (!parameters.encodings?.length) return false;
      if (mode === 'balanced-30' || mode === 'balanced') parameters.degradationPreference = 'balanced';
      else delete parameters.degradationPreference;
      for (const encoding of parameters.encodings) {
        encoding.maxBitrate = maxBitrate;
        if (mode === 'balanced-30' || mode === '30-fps') encoding.maxFramerate = 30;
        else delete encoding.maxFramerate;
      }
      await sender.setParameters(parameters);
      return true;
    } catch (_) { /* Retry with one optional setting removed before falling back to bitrate only. */ }
  }
  return false;
}

function selectedPair(stats, transport) {
  const pair = stats.get(transport?.selectedCandidatePairId);
  if (pair) return pair;
  const pairs = [...stats.values()].filter(item => item.type === 'candidate-pair'
    && (!transport || !item.transportId || item.transportId === transport.id));
  const nominated = pairs.filter(item => item.nominated && item.state === 'succeeded');
  return pairs.find(item => item.selected === true) || (nominated.length === 1 ? nominated[0] : null);
}

function negotiatedH264Profile(peer, codec) {
  if (codec?.mimeType?.toLowerCase() !== 'video/h264') return null;
  let fmtp = codec.sdpFmtpLine;
  if (!fmtp && Number.isInteger(codec.payloadType)) {
    const answer = [peer.localDescription, peer.remoteDescription].find(description => description?.type === 'answer');
    const prefix = `a=fmtp:${codec.payloadType} `;
    fmtp = answer?.sdp?.split(/\r?\n/).find(line => line.startsWith(prefix))?.slice(prefix.length);
  }
  return fmtp?.match(/(?:^|;)\s*profile-level-id\s*=\s*([0-9a-f]{6})(?:\s*(?:;|$))/i)?.[1].toLowerCase() ?? null;
}

export async function videoStats(peer, outbound = false) {
  if (!peer || peer.connectionState === 'closed') return null;
  try {
    const report = await peer.getStats();
    const entries = [...report.values()];
    const rtp = entries.find(item => item.type === (outbound ? 'outbound-rtp' : 'inbound-rtp')
      && (item.kind || item.mediaType) === 'video' && item.active !== false);
    const transport = report.get(rtp?.transportId) || entries.find(item => item.type === 'transport' && item.selectedCandidatePairId);
    const pair = selectedPair(report, transport);
    const local = report.get(pair?.localCandidateId), remote = report.get(pair?.remoteCandidateId);
    const localType = local?.candidateType, remoteType = remote?.candidateType;
    const route = localType === 'relay' || remoteType === 'relay' ? 'relay'
      : [localType, remoteType].every(value => ['host', 'srflx', 'prflx'].includes(value)) ? 'direct' : null;
    const codec = report.get(rtp?.codecId);
    const peerReceiver = outbound && rtp ? report.get(rtp.remoteId)
      || entries.find(item => item.type === 'remote-inbound-rtp' && item.localId === rtp.id) : rtp;
    const source = outbound && (report.get(rtp?.mediaSourceId)
      || entries.find(item => item.type === 'media-source' && item.kind === 'video'));
    return {
      route, localType, remoteType, relayProtocol: local?.relayProtocol ?? remote?.relayProtocol ?? null,
      codec: codec?.mimeType ?? null,
      h264ProfileLevelId: negotiatedH264Profile(peer, codec),
      streamId: rtp?.id, timestamp: rtp?.timestamp,
      bytes: outbound ? rtp?.bytesSent : rtp?.bytesReceived,
      frames: outbound ? rtp?.framesEncoded : rtp?.framesDecoded,
      framesEncoded: outbound ? rtp?.framesEncoded ?? null : null,
      sourceFps: source?.framesPerSecond ?? null, sourceWidth: source?.width ?? null, sourceHeight: source?.height ?? null,
      frameWidth: rtp?.frameWidth ?? null, frameHeight: rtp?.frameHeight ?? null,
      availableOutgoingBitrate: outbound ? pair?.availableOutgoingBitrate ?? null : null,
      targetBitrate: outbound ? rtp?.targetBitrate ?? null : null,
      packetsSent: outbound ? rtp?.packetsSent ?? null : null,
      retransmittedPacketsSent: outbound ? rtp?.retransmittedPacketsSent ?? null : null,
      remoteTimestamp: outbound ? peerReceiver?.timestamp ?? null : null,
      fractionLost: outbound ? peerReceiver?.fractionLost ?? null : null,
      fps: rtp?.framesPerSecond ?? null, framesDropped: rtp?.framesDropped ?? null,
      freezeCount: rtp?.freezeCount ?? null, totalFreezesDuration: rtp?.totalFreezesDuration ?? null,
      jitterBufferDelayMs: rtp?.jitterBufferEmittedCount > 0 && Number.isFinite(rtp.jitterBufferDelay)
        ? rtp.jitterBufferDelay * 1000 / rtp.jitterBufferEmittedCount : null,
      packetsLost: peerReceiver?.packetsLost ?? null, nackCount: rtp?.nackCount ?? null, pliCount: rtp?.pliCount ?? null,
      qualityLimitationReason: rtp?.qualityLimitationReason ?? null,
      implementation: (outbound ? rtp?.encoderImplementation : rtp?.decoderImplementation) ?? null,
      powerEfficient: (outbound ? rtp?.powerEfficientEncoder : rtp?.powerEfficientDecoder) ?? null
    };
  } catch (_) {
    return null; // A closed or optional statistics API cannot interrupt playback.
  }
}

function counterChange(previous, current) {
  return Number.isFinite(previous) && Number.isFinite(current) && current >= previous ? current - previous : null;
}

export class RelayBandwidthRecovery {
  constructor() {
    this.recoveries = 0; this.attempts = 0; this.recoveredAt = -Infinity; this.fused = false;
    this.interrupt();
  }
  interrupt() {
    this.previous = null; this.cleanAt = -Infinity; this.stableSince = null;
    this.darkMs = 0; this.darkHighBps = 0; this.cliff = false; this.fastMs = 0; this.slowMs = 0;
  }
  sample(stats, now) {
    if (this.fused || stats?.route !== 'relay' || ['tcp', 'tls'].includes(stats.relayProtocol) ||
        Number.isFinite(stats.sourceFps) && stats.sourceFps < 20 || !stats.streamId) {
      this.interrupt(); return false;
    }
    const previous = this.previous, interval = now - previous?.at;
    const before = previous?.stats, elapsed = stats.timestamp - before?.timestamp;
    const bytes = counterChange(before?.bytes, stats.bytes);
    if (stats.streamId !== before?.streamId || !(interval > 0 && interval <= 3000 && elapsed > 0) || bytes === null) {
      this.interrupt(); this.previous = { stats, at: now }; return false;
    }
    this.previous = { stats, at: now };
    const bps = bytes * 8000 / elapsed;
    const sent = counterChange(before.packetsSent, stats.packetsSent);
    const lost = Number.isFinite(stats.packetsLost) && Number.isFinite(before.packetsLost)
      ? Math.max(0, stats.packetsLost - before.packetsLost) : null;
    const fraction = Number.isFinite(stats.fractionLost) && stats.fractionLost >= 0 && stats.fractionLost <= 1
      ? stats.fractionLost : null;
    const lossRate = sent > 0 && lost !== null ? Math.max(lost / sent, fraction ?? 0) : fraction;
    // NACK is the loss/retransmission signal on browsers without a retransmitted-packet counter.
    const retransmitted = counterChange(before.retransmittedPacketsSent, stats.retransmittedPacketsSent) ??
      counterChange(before.nackCount, stats.nackCount);
    const heavyLoss = lossRate >= 0.05;
    const unsafe = lossRate >= 0.03 || sent > 0 && retransmitted !== null && retransmitted / sent >= 0.05;
    const fresh = !Number.isFinite(stats.remoteTimestamp) || !Number.isFinite(before.remoteTimestamp) ||
      stats.remoteTimestamp > before.remoteTimestamp;
    if (unsafe || fresh && (lossRate === null || !sent)) this.cleanAt = -Infinity;
    else if (fresh) this.cleanAt = now;
    const clean = !!sent && now - this.cleanAt <= 2000;
    const bandwidth = stats.qualityLimitationReason === 'bandwidth';
    const available = stats.availableOutgoingBitrate;
    const lowEstimate = limit => Number.isFinite(available) && available < limit;
    const width = Math.max(stats.frameWidth || 0, stats.frameHeight || 0);
    if (now - this.recoveredAt <= 8000) {
      if (heavyLoss || bandwidth && bps < 500000) this.fused = true;
      return false;
    }
    if (!bandwidth && width >= 1920 && Math.min(stats.frameWidth, stats.frameHeight) >= 1080) {
      this.stableSince ??= previous.at;
      if (now - this.stableSince >= 30000) this.attempts = 0;
    } else this.stableSince = null;
    if (!bandwidth) {
      if (bps < 80000) {
        this.darkMs += interval;
        this.darkHighBps = Math.max(this.darkHighBps, before.availableOutgoingBitrate || 0, available || 0);
        this.cliff ||= this.darkHighBps >= 600000 && lowEstimate(300000);
      } else { this.darkMs = 0; this.darkHighBps = 0; this.cliff = false; }
    }
    const limited = bandwidth && clean;
    const afterDark = this.darkMs >= 4000 && lowEstimate(450000) && (this.cliff || bps >= 15000);
    this.fastMs = limited && afterDark ? this.fastMs + interval : 0;
    this.slowMs = limited && (lowEstimate(500000) || width > 0 && width < 1280 && bps < 750000) ? this.slowMs + interval : 0;
    if (now - this.recoveredAt < 30000 || this.attempts >= 3 || this.fastMs < 2000 && this.slowMs < 3500) return false;
    ++this.recoveries; ++this.attempts; this.recoveredAt = now; this.interrupt();
    return true;
  }
}

export function tuneVideoReceiver(receiver) {
  if (receiver?.track?.kind !== 'video') return;
  // Shanghai UDP at 2.8 Mbps had zero freezes with either setting. Adaptive averaged 62 ms vs 159 ms.
  try { if ('jitterBufferTarget' in receiver && receiver.jitterBufferTarget !== null) receiver.jitterBufferTarget = null; } catch (_) { }
  try { if ('playoutDelayHint' in receiver && receiver.playoutDelayHint !== null) receiver.playoutDelayHint = null; } catch (_) { }
}
export class Signal {
  constructor(config, role, callbacks) {
    this.config = config; this.role = role; this.callbacks = callbacks; this.socket = null;
    this.closed = false; this.attempt = 0; this.timer = null;
    this.lastReceivedAt = 0; this.pendingProbe = null;
    this.connect();
    this.ping = setInterval(() => this.send('ping'), 15000);
  }
  connect() {
    if (this.closed) return;
    const url = new URL(this.config.signalUrl);
    url.searchParams.set('room', this.config.room); url.searchParams.set('role', this.role); url.searchParams.set('key', this.config.key);
    const socket = new WebSocket(url.toString());
    this.socket = socket;
    this.lastReceivedAt = 0;
    socket.onopen = () => {
      if (this.socket !== socket) return;
      this.attempt = 0;
      if (this.callbacks.open) this.callbacks.open();
    };
    socket.onmessage = event => {
      if (this.socket !== socket || this.closed) return;
      let message; try { message = JSON.parse(event.data); } catch (_) { return; }
      if (!message || typeof message.type !== 'string') return;
      this.lastReceivedAt = Date.now();
      this.finishProbe(true);
      if (message.type === 'pong') return;
      Promise.resolve(this.callbacks.message(message)).catch(error => { if (this.callbacks.error) this.callbacks.error(error); });
    };
    socket.onclose = async event => {
      if (this.socket !== socket || this.closed) return;
      const probing = !!this.pendingProbe;
      this.socket = null;
      this.finishProbe(false);
      if ([4001, 4003, 4004].includes(event.code)) {
        this.stop();
        if (this.callbacks.replaced) this.callbacks.replaced(event.code);
        return;
      }
      if (this.callbacks.lost) this.callbacks.lost();
      if (probing) { this.connect(); return; }
      if (this.callbacks.validate) {
        try { await this.callbacks.validate(); }
        catch (error) {
          // A stale QR is permanent; a temporarily unavailable server is retried.
          if (/配对已经失效/.test(error.message)) { this.stop(); if (this.callbacks.error) this.callbacks.error(error); return; }
        }
      }
      if (!this.closed) this.timer = setTimeout(() => this.connect(), Math.min(5000, 350 * Math.pow(1.6, this.attempt++)));
    };
    socket.onerror = () => {};
  }
  get connected() { return !this.closed && this.socket?.readyState === WebSocket.OPEN; }
  probe() {
    if (this.pendingProbe) return this.pendingProbe.promise;
    if (!this.connected) return Promise.resolve(false);
    const socket = this.socket;
    let resolve;
    const promise = new Promise(done => { resolve = done; });
    const timer = setTimeout(() => {
      this.finishProbe(false);
      // Retire a half-open socket immediately. Its close event may never arrive.
      this.socket = null;
      socket.close();
      this.callbacks.lost?.();
      this.connect();
    }, 1500);
    this.pendingProbe = { promise, resolve, timer };
    try { this.send('ping'); } catch (_) { /* The timeout covers a failed send too. */ }
    return promise;
  }
  finishProbe(alive) {
    if (!this.pendingProbe) return;
    const { timer, resolve } = this.pendingProbe;
    this.pendingProbe = null;
    clearTimeout(timer);
    resolve(alive);
  }
  send(type, payload) {
    if (this.connected) {
      this.socket.send(JSON.stringify({ type, payload })); return true;
    }
    return false;
  }
  stop() {
    this.closed = true;
    clearTimeout(this.timer); clearInterval(this.ping);
    this.finishProbe(false);
    this.socket?.close();
  }
}

export class MediaPeer {
  constructor(config, signal, handlers) {
    this.config = config; this.signal = signal; this.handlers = handlers;
    this.peer = null; this.id = null; this.pending = new Map(); this.sequence = 0; this.operation = 0;
    this.attempt = null; this.retryUsed = false; this.iceRefreshedAt = 0;
  }
  get online() { return !!(this.config.online || this.config.relayUrl || this.config.iceTransportPolicy === 'relay'); }
  get localOnly() { return !this.online && !this.config.iceServers?.length; }
  get playbackPeer() { return this.attempt?.previous?.peer ?? this.peer; }
  make(id, keepPrevious = false) {
    const previous = this.peer;
    const peer = new RTCPeerConnection({ iceServers: this.config.iceServers || [], iceTransportPolicy: this.config.iceTransportPolicy || 'all' });
    this.peer = peer; this.id = id;
    if (!keepPrevious) previous?.close();
    peer.onicecandidate = ({ candidate }) => {
      if (!candidate || this.peer !== peer || !usableIceCandidate(candidate.candidate)) return;
      if (this.attempt?.peer === peer && (candidate.type === 'relay' || /\btyp relay\b/.test(candidate.candidate))) this.attempt.relay = true;
      this.signal.send('candidate', { id, candidate: candidate.toJSON ? candidate.toJSON() : candidate });
    };
    if (this.handlers.channel) peer.ondatachannel = event => {
      if (this.peer === peer && event.channel.label === 'booth-media') this.handlers.channel(event.channel, peer);
      else event.channel.close();
    };
    peer.ontrack = event => {
      if (this.peer !== peer) return;
      if (event.track.kind === 'audio') { this.handlers.audio?.(event.track, peer); return; }
      if (event.track.kind !== 'video') return;
      tuneVideoReceiver(event.receiver);
      this.handlers.stream?.(event.streams[0] || new MediaStream([event.track]), id);
    };
    peer.onconnectionstatechange = () => {
      if (this.peer !== peer) return;
      const state = peer.connectionState;
      this.handlers.state?.(state);
      const attempt = this.attempt;
      if (attempt?.peer !== peer) return;
      if (state === 'connected') {
        this.watchRoute(attempt);
        if (attempt.frame) this.confirmPlayback(attempt);
        else if (attempt.previous) {
          if (attempt.firstFrameReady) this.recoveryFrameReady(id);
        } else if (attempt.deadline && !attempt.failed) this.arm(attempt, Math.max(0, attempt.deadline - Date.now()));
      } else if (state === 'failed' || state === 'disconnected') {
        clearInterval(attempt.routeTimer); attempt.routeTimer = null;
        attempt.live = false;
        if (attempt.previous) {
          if (state === 'failed') this.recover(attempt);
        } else this.arm(attempt, state === 'failed' ? 800 : 3500);
      }
    };
    return peer;
  }
  arm(attempt, delay) {
    clearTimeout(attempt.timer);
    if (!attempt.failed) attempt.timer = setTimeout(() => this.recover(attempt), delay);
  }
  recover(attempt) {
    if (this.attempt !== attempt || attempt.failed) return;
    attempt.failed = true;
    if (attempt.previous) {
      // After authorizing a switch, ask the viewer which peer it actually presented.
      if (attempt.announced) this.signal.send('state', { stage: 'recovery-cancel', id: attempt.id });
      if (attempt.switchAllowed) void this.signal.probe();
      else this.rejectRecovery(attempt.id);
    } else if (!this.retryUsed && this.handlers.retry) {
      this.retryUsed = true;
      this.handlers.retry();
    } else this.handlers.unavailable?.({ relay: attempt.relay });
  }
  confirmPlayback(attempt) {
    clearTimeout(attempt.timer);
    if (attempt.live) return;
    attempt.previous?.peer.close();
    attempt.previous = null;
    attempt.failed = false; attempt.live = true; this.retryUsed = false;
    this.handlers.live?.();
  }
  watchRoute(attempt) {
    if (attempt.suspended || !attempt.sender || attempt.routeTimer != null) return;
    attempt.routeTimer = setInterval(() => void this.updateRoute(attempt), attempt.watchBandwidth ? 1250 : 3000);
    void this.updateRoute(attempt);
  }
  recoveryFrameReady(id) {
    const attempt = this.attempt;
    if (!attempt?.previous || attempt.id !== id || attempt.failed || attempt.switchAllowed) return;
    attempt.firstFrameReady = true;
    if (attempt.peer?.connectionState !== 'connected') return;
    if (Date.now() >= attempt.deadline) { this.recover(attempt); return; }
    attempt.switchAllowed = this.signal.send('state', { stage: 'recovery-switch', id });
  }
  rejectRecovery(id) {
    const attempt = this.attempt, previous = attempt?.previous;
    if (!previous || attempt.id !== id) return;
    ++this.operation;
    clearTimeout(attempt.timer);
    clearInterval(attempt.routeTimer);
    this.pending.delete(id);
    this.attempt = previous.attempt; this.peer = previous.peer; this.id = previous.id;
    attempt.peer?.close();
    const connected = this.peer.connectionState === 'connected';
    this.attempt.live = connected;
    if (connected) this.watchRoute(this.attempt);
    this.handlers.recoveryRejected?.(connected);
  }
  tuneAttempt(attempt) {
    attempt.tuning = (attempt.tuning || Promise.resolve()).then(() => {
      if (this.attempt !== attempt || this.peer !== attempt.peer || attempt.appliedBitrate === attempt.maxBitrate) return;
      const bitrate = attempt.maxBitrate;
      return tuneVideoSender(attempt.sender, bitrate).then(applied => { if (applied) attempt.appliedBitrate = bitrate; });
    });
    return attempt.tuning;
  }
  async updateRoute(attempt) {
    const { peer } = attempt;
    if (attempt.sampling) return;
    attempt.sampling = true;
    const stats = await videoStats(peer, true);
    attempt.sampling = false;
    if (this.attempt !== attempt || this.peer !== peer || peer.connectionState !== 'connected') return;
    if (attempt.live && attempt.watchBandwidth) this.handlers.bandwidthStats?.(stats);
    if (this.attempt !== attempt) return;
    const now = performance.now(), due = attempt.routeDue ?? now;
    if (now < due) return;
    attempt.routeDue = now - (now - due) % 3000 + 3000;
    if (attempt.live) this.handlers.videoStats?.(stats);
    attempt.maxBitrate = videoRouteBitrate(stats, attempt.maxBitrate);
    if (attempt.maxBitrate !== attempt.appliedBitrate) await this.tuneAttempt(attempt);
  }
  frameReceived(id) {
    const attempt = this.attempt;
    if (!attempt?.peer || attempt.peer !== this.peer || this.id !== id) return;
    if (attempt.previous && !attempt.switchAllowed) return;
    attempt.frame = true;
    const state = attempt.peer.connectionState;
    if (attempt.previous || state === 'connected') this.confirmPlayback(attempt);
    if (attempt.live && ['failed', 'disconnected'].includes(state)) {
      attempt.live = false;
      this.handlers.state?.(state);
      this.arm(attempt, state === 'failed' ? 800 : 3500);
    }
  }
  async offer(stream, { force = false, automatic = false, waitForFrame = false, recovery = false, watchBandwidth = false,
    phoneAudio = false, suspended = false, resumeId } = {}) {
    if (this.attempt?.previous) return;
    const previous = recovery ? { peer: this.peer, id: this.id, attempt: this.attempt } : null;
    if (previous && (!previous.attempt?.live || previous.peer?.connectionState !== 'connected')) {
      this.handlers.recoveryRejected?.(false);
      return;
    }
    const operation = ++this.operation;
    clearTimeout(this.attempt?.timer);
    clearInterval(this.attempt?.routeTimer);
    if (this.attempt) this.attempt.routeTimer = null;
    if (!automatic) this.retryUsed = false;
    const id = Date.now().toString(36) + '-' + (++this.sequence);
    const attempt = this.attempt = { id, previous, suspended, frame: suspended || (!recovery && !waitForFrame), relay: false,
      watchBandwidth: watchBandwidth && !onlyTcpTurn(this.config.iceServers) };
    try {
      if (!recovery || Date.now() - this.iceRefreshedAt >= TURN_REISSUE_MS) await this.refreshIce(force);
      if (operation !== this.operation) return;
      if (!stream.getVideoTracks().some(track => track.readyState === 'live')) {
        if (previous) this.rejectRecovery(id);
        return;
      }
      attempt.maxBitrate = this.localOnly ? LAN_BITRATE : RELAY_BITRATE;
      const peer = attempt.peer = this.make(id, recovery);
      if (this.handlers.channel && peer.createDataChannel) {
        try { this.handlers.channel(peer.createDataChannel('booth-media'), peer); } catch { /* Optional snapshots only. */ }
      }
      for (const track of stream.getVideoTracks()) {
        clearCameraContentHint(track);
        attempt.sender = peer.addTrack(track, stream);
        if (suspended) await attempt.sender.replaceTrack(null);
      }
      for (const transceiver of peer.getTransceivers?.() || []) {
        if (transceiver.sender === attempt.sender && transceiver.direction === 'sendrecv') transceiver.direction = 'sendonly';
        preferVideoCodecs(transceiver);
      }
      if (phoneAudio) {
        try {
          // Negotiate an empty slot. Adding or removing the mic never rebuilds video.
          const audio = peer.addTransceiver('audio', { direction: 'sendonly', sendEncodings: [{ maxBitrate: 24000 }] });
          attempt.audioSender = audio.sender;
          const opus = globalThis.RTCRtpSender?.getCapabilities?.('audio')?.codecs.filter(codec => codec.mimeType.toLowerCase() === 'audio/opus');
          if (opus?.length) audio.setCodecPreferences?.(opus);
        } catch { /* Video still works on a browser without an audio transceiver. */ }
        if (this.phoneAudioTrack?.readyState === 'live') {
          try { await attempt.audioSender?.replaceTrack(this.phoneAudioTrack); } catch { /* Keep the video offer. */ }
        }
      }
      await this.tuneAttempt(attempt);
      if (operation !== this.operation) return;
      const offer = await peer.createOffer();
      if (operation !== this.operation) return;
      await peer.setLocalDescription(offer);
      if (operation !== this.operation) return;
      await this.tuneAttempt(attempt);
      if (operation !== this.operation) return;
      const timeout = recovery ? RECOVERY_FRAME_TIMEOUT_MS : 9000;
      attempt.deadline = Date.now() + timeout;
      this.arm(attempt, timeout);
      attempt.announced = this.signal.send('offer', { id, description: filterIceDescription(peer.localDescription), ...(force ? { retry: true } : {}),
        ...(recovery ? { recovery: true } : {}), ...(suspended ? { suspended: true } : {}), ...(resumeId ? { resumeId } : {}) });
      if (recovery && !attempt.announced) this.rejectRecovery(id);
    } catch (_) {
      if (operation !== this.operation) return;
      if (recovery) this.recover(attempt);
      else this.arm(attempt, 800);
    }
  }
  async suspendVideo() {
    const attempt = this.attempt, sender = attempt?.sender;
    if (!sender) return;
    attempt.suspended = attempt.frame = true;
    clearTimeout(attempt.timer);
    clearInterval(attempt.routeTimer);
    try {
      const parameters = sender.getParameters();
      if (parameters.encodings?.length) {
        for (const encoding of parameters.encodings) encoding.active = false;
        await sender.setParameters(parameters);
        return;
      }
    } catch { /* Older mobile engines can still detach only the video track. */ }
    try { await sender.replaceTrack(null); }
    catch { if (this.attempt === attempt) this.close(); }
  }
  async replaceVideoTrack(track) {
    const peer = this.peer;
    if (!peer?.remoteDescription || ['failed', 'closed'].includes(peer.connectionState)) return false;
    const sender = peer.getSenders().find(value => value.track?.kind === 'video');
    if (!sender) return false;
    clearCameraContentHint(track);
    try { await sender.replaceTrack(track); } catch (_) { return false; }
    return this.peer === peer;
  }
  async replacePhoneAudio(track) {
    this.phoneAudioTrack = track;
    const attempt = this.attempt;
    const senders = [attempt?.audioSender, attempt?.previous?.attempt?.audioSender].filter(Boolean);
    if (!senders.length) return false;
    const results = await Promise.allSettled(senders.map(sender => sender.replaceTrack(track)));
    return results[0].status === 'fulfilled';
  }
  async acceptOffer(payload) {
    if (typeof payload?.id !== 'string' || !payload.description) return;
    const operation = ++this.operation;
    if (payload.recovery !== true || Date.now() - this.iceRefreshedAt >= TURN_REISSUE_MS)
      await this.refreshIce(payload.retry === true);
    if (operation !== this.operation) return;
    const peer = this.make(payload.id);
    await peer.setRemoteDescription(payload.description);
    if (this.peer !== peer || operation !== this.operation) return;
    await this.flush(peer, payload.id);
    if (this.peer !== peer || operation !== this.operation) return;
    for (const transceiver of peer.getTransceivers?.() || []) preferVideoCodecs(transceiver);
    const answer = await peer.createAnswer();
    if (this.peer !== peer) return;
    await peer.setLocalDescription(answer);
    if (this.peer === peer && operation === this.operation)
      this.signal.send('answer', { id: payload.id, description: filterIceDescription(peer.localDescription) });
  }
  async acceptAnswer(payload) {
    if (!this.peer || this.id !== payload.id) return;
    const peer = this.peer, operation = this.operation;
    const original = payload.description;
    let description = original;
    // Chromium uses the negotiated codec parameters to seed its send bitrate estimate.
    if (this.attempt?.sender && this.attempt.peer === peer && original?.type === 'answer' && typeof original.sdp === 'string') {
      let sdp = original.sdp;
      if (!onlyTcpTurn(this.config.iceServers)) {
        const stats = this.localOnly || !peer.currentRemoteDescription ? null : await videoStats(peer, true);
        if (this.peer !== peer || operation !== this.operation) return;
        if (stats?.route !== 'relay' || !['tcp', 'tls'].includes(stats.relayProtocol))
          sdp = withVideoBitrateHints(sdp, this.localOnly ? LAN_START_KBPS : ONLINE_START_KBPS, this.online ? ONLINE_MIN_KBPS : null);
      }
      if (this.attempt.audioSender) sdp = withPhoneOpus(sdp);
      if (sdp !== original.sdp) description = { type: original.type, sdp };
    }
    try {
      try { await peer.setRemoteDescription(description); }
      catch (error) {
        if (description === original) throw error;
        if (this.peer !== peer || operation !== this.operation) return;
        await peer.setRemoteDescription(original);
      }
    } catch (error) {
      if (this.peer !== peer || operation !== this.operation) return;
      if (!this.attempt?.previous) throw error;
      this.recover(this.attempt);
      return;
    }
    if (this.peer === peer) {
      if (this.attempt?.peer === peer && this.attempt.appliedBitrate !== this.attempt.maxBitrate) await this.tuneAttempt(this.attempt);
      await this.flush(peer, payload.id);
    }
  }
  async refreshIce(force = false) {
    if (!this.config.iceRefreshUrl || (!force && Date.now() - (this.iceRefreshedAt || 0) < 60000)) return;
    if (!force && this.config.iceServers?.length && !this.iceRefreshedAt) {
      // Both online entry points already receive ICE servers with the pairing.
      this.iceRefreshedAt = Date.now();
      return;
    }
    const cancellation = new AbortController();
    const timeout = setTimeout(() => cancellation.abort(), 5000);
    try {
      const response = await readJson(this.config.iceRefreshUrl, { cache: 'no-store', signal: cancellation.signal });
      if (Array.isArray(response.iceServers)) {
        this.config.iceServers = response.iceServers;
        this.iceRefreshedAt = Date.now();
      }
    } catch (_) { /* A transient refresh failure leaves the last ICE configuration usable. */ }
    finally { clearTimeout(timeout); }
  }
  async candidate(payload) {
    if (!payload || !payload.candidate) return;
    if (this.peer && this.id === payload.id && this.peer.remoteDescription) await this.addCandidate(this.peer, payload.candidate);
    else {
      if (!this.pending.has(payload.id)) this.pending.set(payload.id, []);
      const list = this.pending.get(payload.id);
      if (list.length < 100) list.push(payload.candidate);
      if (this.pending.size > 4) this.pending.delete(this.pending.keys().next().value);
    }
  }
  async addCandidate(peer, candidate) {
    try { await peer.addIceCandidate(candidate); } catch (_) { /* Other candidates can still connect. */ }
  }
  async flush(peer, id) {
    const pending = this.pending.get(id) || [];
    this.pending.delete(id);
    for (const candidate of pending) { if (this.peer !== peer) return; await this.addCandidate(peer, candidate); }
  }
  async diagnostics() {
    const peer = this.peer;
    if (!peer) return null;
    const stats = await peer.getStats();
    return { state: peer.connectionState, ice: peer.iceConnectionState, gathering: peer.iceGatheringState, signaling: peer.signalingState,
      candidates: [...stats.values()].filter(s => ['local-candidate', 'remote-candidate', 'candidate-pair'].includes(s.type)),
      video: [...stats.values()].filter(s => s.type === 'transport' ||
        s.type === 'codec' && s.mimeType?.startsWith('video/') ||
        ['inbound-rtp', 'outbound-rtp', 'remote-inbound-rtp', 'media-source'].includes(s.type) && (s.kind ?? s.mediaType) === 'video'),
      tracks: peer.getTransceivers().filter(t => t.receiver.track?.kind === 'video')
        .map(t => ({ direction: t.direction, current: t.currentDirection, state: t.receiver.track?.readyState, muted: t.receiver.track?.muted })) };
  }
  close() {
    ++this.operation;
    const previous = this.attempt?.previous?.peer;
    clearInterval(this.attempt?.routeTimer);
    clearTimeout(this.attempt?.timer); this.attempt = null; this.retryUsed = false;
    const peer = this.peer;
    this.peer = null; this.id = null; this.pending.clear();
    peer?.close();
    if (previous !== peer) previous?.close();
  }
}
