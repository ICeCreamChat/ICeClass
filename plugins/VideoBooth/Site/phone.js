import { readJson, cameraError, stopTracks, requireCamera, capturePhoneCamera, Signal, MediaPeer, RelayBandwidthRecovery, reportPhoneStep, inWeChat, browserOpenHint, videoStats } from './shared.js';
import { VideoOrientation, renderOrientationControls } from './orientation.js';
import { cameraHardware, invalidPair, phoneNotice, screenWakeLock } from './phone-camera.js';

const $ = id => document.getElementById(id);
const video = $('phoneVideo');
const query = new URLSearchParams(location.search);
const phoneApi = 'api/phone?room=' + encodeURIComponent(query.get('room') || '') + '&join=' + encodeURIComponent(query.get('join') || '');
const hardware = cameraHardware();
let wakeState = 'idle', statusMessage = '', statusError = false;
const wake = screenWakeLock(state => { wakeState = state; renderStatus(); });
let config, signal, media, stream = null, pendingStream = null, facing = 'environment';
let wanted = false, viewer = false, everConnected = false, ready = false, busy = false, negotiating = null, offerAgain = false;
let epoch = 0, fatal = false, live = false, frameAck = false, mediaFailed = false, loading = false, disposed = false;
let autoStart = false, autoAttempt = null;
let cameraInterrupted = false, foregroundResume = null;
let lowSourceSamples = 0, cameraRecoveries = 0, lastCameraRecoveryAt = -Infinity;
let canRecoverBandwidth = false, recoveringBandwidth = false, bandwidthRecovery = new RelayBandwidthRecovery();
let certificateTimer, certificateRequest, certificateUnavailable = false;
let phoneAudioSupported = false, microphone = null, microphoneRequest = null;
const orientation = new VideoOrientation(video, (state, changed) => {
  renderOrientationControls(state, !!stream && !busy && !fatal);
  if (changed) reportOrientation();
}, true);
function reportOrientation() { signal?.send('orientation', { state: orientation.state }); }

function renderStatus() {
  let hint = '';
  if (!statusError && wakeState === 'needs-tap') hint = '轻点屏幕任意位置，保持常亮不黑屏';
  else if (!statusError && wakeState === 'unavailable') hint = inWeChat()
    ? '请点微信右上角「…」，用浏览器打开以保持屏幕常亮。'
    : '无法保持常亮，请关闭省电模式或调长手机自动息屏时间。';
  $('phoneStatus').textContent = [statusMessage, hint].filter(Boolean).join(' ');
  $('phoneStatus').classList.toggle('error', statusError);
}
function status(message, error) { statusMessage = message || ''; statusError = !!error; renderStatus(); }
function connection(message, state = 'connecting') {
  const badge = $('phoneConnection');
  badge.dataset.state = state;
  badge.textContent = message;
}
function render() {
  wake((wanted || !!stream) && !fatal && !disposed);
  const manualStart = cameraInterrupted || !!autoAttempt?.showButton;
  $('phoneSheet').hidden = !config || fatal;
  $('phoneEmpty').hidden = !!stream;
  $('phoneOnBoard').hidden = !stream || !live;
  $('phoneOnBoard').textContent = microphone ? '白板展示中 · 手机收音中（不外放）' : '白板展示中 · 仅画面静音';
  $('phoneAudio').hidden = !stream;
  $('phoneAudio').disabled = !microphone && (!live || !!microphoneRequest);
  $('phoneAudio').setAttribute('aria-pressed', String(!!microphone));
  hardware(stream?.getVideoTracks()[0], busy || fatal);
  video.parentElement.classList.toggle('has-video', !!stream);
  orientation.mirror = facing === 'user'; orientation.refresh();
  $('startPhone').disabled = !config || fatal || busy && !manualStart || !!stream;
  $('startPhone').hidden = fatal || !!stream || (wanted || busy) && !manualStart;
  $('facingControls').hidden = !stream;
  $('phoneEmptyTitle').textContent = fatal ? '暂时无法连接' : !wanted || manualStart ? '摄像头未开启' : ready ? '正在打开摄像头' : '等待电脑连接';
  $('phoneEmptyMessage').textContent = !fatal && wanted && !ready ? '保持此页打开' : '';
  $('stopPhone').disabled = !wanted && !stream;
  const retry = $('retryVideo');
  retry.hidden = !mediaFailed || !stream;
  retry.disabled = busy;
  if (retry.hidden && stream && document.activeElement === retry) $('stopPhone').focus();
  for (const name of ['backCamera', 'frontCamera']) {
    const selected = (name === 'backCamera') === (facing === 'environment');
    $(name).classList.toggle('selected', selected); $(name).setAttribute('aria-pressed', String(selected));
    $(name).disabled = busy || fatal || recoveringBandwidth;
  }
}
function release(retryPending = false) {
  ++epoch;
  if (autoAttempt) {
    clearTimeout(autoAttempt.timer);
    if (retryPending) { autoAttempt = null; busy = false; }
    else if (busy && !stream) autoAttempt.showButton = true;
    else autoAttempt = null;
  }
  live = false; mediaFailed = false; negotiating = null; offerAgain = false; lowSourceSamples = 0;
  recoveringBandwidth = false; bandwidthRecovery.interrupt();
  stopMicrophone();
  if (media) media.close();
  stopTracks(pendingStream); pendingStream = null;
  stopTracks(stream); stream = null; video.srcObject = null;
  render();
}
function stopMicrophone() {
  const pendingTrack = microphoneRequest?.track;
  microphoneRequest = null;
  $('phoneAudioStatus').textContent = '';
  pendingTrack?.stop();
  if (microphone || pendingTrack) void media.replacePhoneAudio(null);
  if (!microphone) return;
  microphone.stop();
  microphone = null;
  signal?.send('state', { stage: 'phone-audio', enabled: false });
}
async function toggleMicrophone() {
  if (microphone) { stopMicrophone(); render(); return; }
  if (!allowed() || !live || !stream || microphoneRequest) return;
  if (!phoneAudioSupported) { $('phoneAudioStatus').textContent = '当前白板连接仅支持画面。'; return; }
  const request = microphoneRequest = {};
  $('phoneAudioStatus').textContent = '';
  render();
  let track;
  try {
    const audio = await navigator.mediaDevices.getUserMedia({
      video: false, audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true }
    });
    track = audio.getAudioTracks()[0];
    if (microphoneRequest !== request || !allowed()) return;
    request.track = track;
    if (!track || !await media.replacePhoneAudio(track)) throw new Error('Audio sender not available');
    if (microphoneRequest !== request || !allowed()) return;
    microphone = track;
    track.addEventListener('ended', () => { if (microphone === track) { stopMicrophone(); render(); } }, { once: true });
    signal.send('state', { stage: 'phone-audio', enabled: true });
  } catch {
    if (microphoneRequest === request) $('phoneAudioStatus').textContent = '手机未能开启收音，画面继续展示。';
  } finally {
    if (track !== microphone) track?.stop();
    if (microphoneRequest === request) { microphoneRequest = null; render(); }
  }
}
function report(message, stage) { if (signal) signal.send('state', { stage, streaming: !!stream, message }); }
function allowed() {
  return wanted && viewer && ready && signal?.connected && !foregroundResume && !cameraInterrupted && !document.hidden && !fatal;
}
function promptForCamera() {
  status('点击下方按钮开启摄像头');
  signal?.send('state', { message: '请在手机上点「开启摄像头」。' });
}
function resumeWhenReady() {
  if (!viewer || !ready || !signal?.connected || foregroundResume || cameraInterrupted || document.hidden || fatal || stream || busy) return;
  if (autoStart) {
    autoStart = false;
    wanted = true;
    return resume(undefined, { automatic: true });
  }
  if (wanted) return resume();
}
async function offer(retry = '') {
  if (!allowed() || !stream || recoveringBandwidth) return;
  if (negotiating) { offerAgain = true; return; }
  const operation = negotiating = {};
  live = false; mediaFailed = false; lowSourceSamples = 0;
  bandwidthRecovery.interrupt();
  connection(retry ? '正在重连画面…' : '正在连接电脑画面…');
  status(retry ? '正在重新连接，请保持此页打开。' : '正在把手机画面传到电脑…');
  report('正在连接手机画面…', 'connecting');
  render();
  try { await media.offer(stream, { force: !!retry, automatic: retry === 'automatic', waitForFrame: frameAck,
    watchBandwidth: canRecoverBandwidth, phoneAudio: phoneAudioSupported }); }
  finally {
    if (negotiating === operation) {
      negotiating = null;
      if (offerAgain) { offerAgain = false; void offer(); }
    }
  }
}
function mediaUnavailable() {
  if (!allowed() || !stream) return;
  live = false; mediaFailed = true;
  connection('画面连接超时', 'error');
  status(inWeChat() ? '请点「重试画面」，或点微信右上角「…」选择用浏览器打开。'
    : '请检查手机和电脑网络，再点「重试画面」。', true);
  reportPhoneStep('transport-error');
  report('收不到手机画面。', 'transport-error');
  render();
}
function cameraEnded(active) {
  if (stream !== active) return;
  // The OS can end the track before dispatching the visibility event.
  cameraInterrupted = !document.hidden;
  release();
  if (!cameraInterrupted) return;
  status('摄像头已中断，点「开启摄像头」可重试。', true);
  reportPhoneStep('stopped'); report('手机摄像头已中断，请在手机上重新开始。', 'stopped');
}
async function resume(nextFacing, { automatic = false, recover = false } = {}) {
  if (!allowed() || busy || recoveringBandwidth) { render(); return; }
  if (stream && !nextFacing) { await offer(); return; }
  const previous = stream, previousTrack = previous?.getVideoTracks()[0], previousEnded = previousTrack?.onended;
  const hardwareConstraints = recover ? previousTrack?.getConstraints?.().advanced?.filter(value => 'zoom' in value || 'torch' in value) : null;
  const current = ++epoch;
  const isCurrent = () => current === epoch && allowed();
  let next, restored = false;
  busy = current;
  lowSourceSamples = 0;
  bandwidthRecovery.interrupt();
  const attempt = automatic ? { showButton: false, timer: null } : null;
  if (attempt) {
    autoAttempt = attempt;
    // A browser can leave the permission request pending. A late grant can
    // still start the camera unless the teacher has stopped or tapped to retry.
    attempt.timer = setTimeout(() => {
      if (!isCurrent() || stream) return;
      attempt.showButton = true;
      promptForCamera(); render();
    }, 2500);
  }
  if (previous) {
    previousTrack.onended = null;
    if (!recover) {
      reportPhoneStep('switching'); report('正在切换手机摄像头…', 'switching');
      status('正在切换手机摄像头…');
    }
  } else {
    reportPhoneStep('camera-requested'); status('正在打开摄像头，请允许浏览器访问…');
  }
  render();
  try {
    try { next = await capturePhoneCamera(nextFacing || facing, previousTrack, isCurrent); }
    catch (error) {
      if (!previous || !isCurrent()) throw error;
      if (previousTrack.readyState === 'live') {
        if (!recover) {
          status('切换未成功，仍在使用原摄像头。');
          if (live) { reportPhoneStep('live'); report('手机正在展示。', 'live'); }
        }
        return;
      }
      if (recover) throw error;
      next = await capturePhoneCamera(facing, null, isCurrent);
      restored = true;
    }
    if (!isCurrent()) return;
    const track = next.getVideoTracks()[0];
    pendingStream = next;
    if (hardwareConstraints?.length) {
      try {
        const constraints = track.getConstraints();
        await track.applyConstraints({ ...constraints, advanced: [...(constraints.advanced || []), ...hardwareConstraints] });
      } catch (_) { /* Keep the replacement track when optional camera controls cannot be restored. */ }
      if (!isCurrent()) return;
    }
    const reused = previous && await media.replaceVideoTrack(track);
    if (!isCurrent()) return;
    if (recover && !reused && previousTrack?.readyState === 'live') return;
    pendingStream = null;
    stream = next; video.srcObject = stream;
    if (previousTrack?.readyState === 'live') stopTracks(previous);
    reportPhoneStep('camera-ready');
    facing = track.getSettings().facingMode || (restored ? facing : nextFacing || facing);
    track.onended = () => cameraEnded(next);
    await video.play();
    if (!isCurrent()) return;
    render();
    if (reused) {
      if (live && !recover) {
        status(restored ? '切换未成功，已恢复原摄像头。' : '');
        reportPhoneStep('live'); report('手机正在展示。', 'live');
      } else if (mediaFailed) mediaUnavailable();
      else if (!live) status('正在把手机画面传到电脑…');
    } else await offer();
  } catch (error) {
    if (isCurrent()) {
      if (recover && stream) { cameraEnded(stream); return; }
      wanted = false; release();
      if (automatic) promptForCamera();
      else {
        const message = cameraError(error);
        reportPhoneStep('camera-error', error); status(message, true); report(message, 'camera-error');
      }
    }
  } finally {
    if (pendingStream === next) pendingStream = null;
    if (next !== stream && next?.getVideoTracks()[0]?.readyState === 'live') stopTracks(next);
    if (stream === previous && previousTrack?.readyState === 'live') {
      previousTrack.onended = previousEnded;
    }
    if (attempt) clearTimeout(attempt.timer);
    if (busy === current) {
      autoAttempt = null;
      busy = false; render();
      // A pause/reconnect may arrive while the permission prompt is still open.
      if (current !== epoch && allowed() && !stream) resumeWhenReady();
    }
  }
}
function checkCameraRate(stats) {
  if (!live || !allowed() || busy || negotiating || recoveringBandwidth || !stream || !Number.isFinite(stats?.sourceFps) || stats.sourceFps >= 20 ||
      stats.qualityLimitationReason === 'bandwidth') {
    lowSourceSamples = 0;
    return;
  }
  lowSourceSamples = Math.min(3, lowSourceSamples + 1);
  const now = performance.now();
  if (lowSourceSamples < 3 || cameraRecoveries >= 2 || now - lastCameraRecoveryAt < 60000) return;
  ++cameraRecoveries; lastCameraRecoveryAt = now;
  void resume(facing, { recover: true });
}
function checkBandwidth(stats) {
  if (!canRecoverBandwidth || !live || !allowed() || busy || negotiating || recoveringBandwidth ||
      media.peer?.connectionState !== 'connected' || stream?.getVideoTracks()[0]?.readyState !== 'live') {
    bandwidthRecovery.interrupt(); return;
  }
  if (!bandwidthRecovery.sample(stats, performance.now())) return;
  recoveringBandwidth = true; lowSourceSamples = 0;
  render();
  void media.offer(stream, { recovery: true, watchBandwidth: true, waitForFrame: true, phoneAudio: phoneAudioSupported });
}
function pause(resumeLater, message) {
  if (!resumeLater) { autoStart = false; wanted = false; cameraInterrupted = false; bandwidthRecovery = new RelayBandwidthRecovery(); }
  ready = false; release(); status(message); render();
}
async function readPairing() {
  const timeout = 5000;
  if (typeof AbortSignal.timeout === 'function') {
    return readJson(phoneApi, { cache: 'no-store', signal: AbortSignal.timeout(timeout) });
  }
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeout);
  try {
    return await readJson(phoneApi, { cache: 'no-store', signal: controller.signal });
  } finally {
    clearTimeout(timer);
  }
}
async function connect() {
  if (loading || disposed) return;
  if (!query.get('room') || !query.get('join')) { fatal = true; connection('未连接', 'waiting'); invalidPair(); return; }
  loading = true;
  connection('连接中…'); phoneNotice('正在连接电脑…');
  try {
    const next = await readPairing();
    if (disposed) return;
    requireCamera();
    if (!window.RTCPeerConnection) throw Object.assign(new Error('当前浏览器不支持实时视频连接。' + browserOpenHint()), { name: 'WebRtcUnavailableError' });
    config = next; fatal = false; autoStart = !!config.online;
    phoneNotice(''); reportPhoneStep('phone-opened');
    signal = new Signal(config, 'sender', {
      open() { connection('等待电脑连接', 'waiting'); reportOrientation(); },
      async message(message) {
        if (message.type === 'peer') {
          viewer = !!message.present;
          if (!viewer) {
            connection('等待电脑连接', 'waiting');
            pause(true, everConnected ? '电脑已断开，恢复连接后会继续展示。' : '等待电脑端连接，请保持此页打开。');
          } else {
            everConnected = true;
            if (!stream) connection('电脑已连接', 'connected');
            if (!wanted && !autoStart) promptForCamera();
          }
        } else if (message.type === 'ready') {
          viewer = true; everConnected = true; ready = true;
          frameAck = message.payload?.frameAck === true;
          canRecoverBandwidth = frameAck && message.payload?.softRecovery === true;
          phoneAudioSupported = message.payload?.phoneAudio === true;
          if (!phoneAudioSupported) stopMicrophone();
          if (!stream) connection('电脑已连接', 'connected');
          reportOrientation();
          await resumeWhenReady();
          render();
        } else if (message.type === 'pause') {
          const resumeLater = !!(message.payload && message.payload.resume);
          pause(resumeLater, resumeLater ? '电脑正在使用其他摄像头。切回手机后可继续展示。' : '电脑已停止展示，点「开启摄像头」可重新连接。');
          connection('电脑已连接', 'connected');
        } else if (message.type === 'orientation') {
          if (message.payload?.action === 'lock') orientation.toggle();
          else if (message.payload?.action === 'rotate') orientation.rotate();
        } else if (message.type === 'state' && message.payload?.stage === 'frame-received') {
          media.frameReceived(message.payload.id);
        } else if (message.type === 'state' && message.payload?.stage === 'recovery-frame') {
          media.recoveryFrameReady(message.payload.id);
        } else if (message.type === 'state' && message.payload?.stage === 'recovery-rejected') {
          media.rejectRecovery(message.payload.id);
        } else if (message.type === 'answer') await media.acceptAnswer(message.payload);
        else if (message.type === 'candidate') await media.candidate(message.payload);
        else if (message.type === 'media-stats' && message.payload?.request === true) {
          try {
            if (typeof message.payload.id === 'string') {
              const peer = media.playbackPeer;
              const stats = await videoStats(peer, true);
              if (peer && peer === media.playbackPeer) signal.send('media-stats', { id: message.payload.id,
                stats: stats && { ...stats, recoveries: bandwidthRecovery.recoveries } });
            } else {
              const stats = await media.diagnostics();
              signal.send('media-stats', { at: Date.now(), video: stats?.video.filter(s => ['outbound-rtp', 'remote-inbound-rtp', 'media-source', 'codec'].includes(s.type)) });
            }
          } catch (_) { /* Optional measurement must not interrupt a stopped camera. */ }
        }
      },
      lost() { viewer = false; connection('正在重新连接'); pause(true, config.online ? '连接中断，正在自动重连。请保持手机和电脑可以上网。' : '连接中断，正在自动重连。请检查 Wi-Fi 或热点。'); },
      validate: readPairing,
      error(error) {
        if (error.status === 401 || /配对已经失效/.test(error.message)) { endPair('配对已失效'); return; }
        if (stream) mediaUnavailable();
        else status(error.message, true);
      },
      replaced() { endPair('已被其他手机接管'); }
    });
    media = new MediaPeer(config, signal, {
      state(state) {
        if (recoveringBandwidth || !live || !['failed', 'disconnected'].includes(state)) return;
        bandwidthRecovery.interrupt();
        live = false; lowSourceSamples = 0;
        connection('正在恢复画面…');
        status('正在恢复视频，请保持此页打开。');
        render();
      },
      live() {
        const resumedBandwidth = recoveringBandwidth;
        recoveringBandwidth = false;
        if (resumedBandwidth) bandwidthRecovery.recoveredAt = performance.now();
        live = true; mediaFailed = false;
        connection('正在展示', 'live'); status('');
        if (!resumedBandwidth) { reportPhoneStep('live'); report('手机正在展示。', 'live'); }
        render();
      },
      recoveryRejected(connected) {
        recoveringBandwidth = false; bandwidthRecovery.fused = true;
        if (connected) render();
        else mediaUnavailable();
      },
      retry() { void offer('automatic'); },
      unavailable: mediaUnavailable,
      videoStats: checkCameraRate,
      bandwidthStats: checkBandwidth
    });
    render();
    if (!config.online) scheduleCertificateMaintenance();
  } catch (error) {
    if (disposed) return;
    if ([401, 403, 404].includes(error.status)) { endPair('配对已失效'); return; }
    const unsupported = /UnavailableError|InsecureContextError/.test(error.name);
    if (unsupported) reportPhoneStep('unsupported', error);
    fatal = true; connection('连接异常', 'error'); render();
    if (unsupported) phoneNotice(inWeChat() ? browserOpenHint() : error.message, 'error');
    else phoneNotice(error.status === 503 ? '连接暂时不可用。请重试，或在电脑端点「刷新二维码」后扫新码。'
      : '未能连接展台。请检查手机网络后重试。', 'error', connect);
  } finally { loading = false; }
}
function endPair(message) {
  fatal = true; autoStart = false; wanted = false; viewer = false; ready = false;
  stopCertificateMaintenance(); release();
  connection(message, 'error'); invalidPair();
}
$('startPhone').onclick = async () => {
  if (!config || fatal || busy && !autoAttempt?.showButton || stream) return;
  if (autoAttempt) release(true);
  autoStart = false;
  cameraInterrupted = false; cameraRecoveries = 0; lastCameraRecoveryAt = -Infinity;
  bandwidthRecovery = new RelayBandwidthRecovery();
  wanted = true; render();
  if (!viewer) { status(config.online ? '等待电脑连接。请在电脑端保持视频展台打开。' : '等待电脑连接。请让手机与电脑连接同一 Wi-Fi。'); return; }
  // Explicitly starting after a desktop stop reselects the phone source.
  if (!ready) signal.send('state', { streaming: false, requestStart: true, message: '手机请求开始展示。' });
  else await resume();
};
$('stopPhone').onclick = () => { autoStart = false; wanted = false; cameraInterrupted = false; release(); if (viewer) connection('电脑已连接', 'connected'); reportPhoneStep('stopped'); status('画面已停止，摄像头已释放。'); report('手机已停止展示，点手机上的「开启摄像头」可重新连接。', 'stopped'); };
$('retryVideo').onclick = () => { if (mediaFailed && !busy) void offer('manual'); };
$('phoneAudio').onclick = toggleMicrophone;
async function switchFacing(next) {
  if (next === facing || busy || recoveringBandwidth) return;
  if (stream) await resume(next);
}
$('backCamera').onclick = () => switchFacing('environment');
$('frontCamera').onclick = () => switchFacing('user');
$('lockOrientation').onclick = () => orientation.toggle();
$('rotateVideo').onclick = () => orientation.rotate();
document.addEventListener('visibilitychange', () => {
  if (document.hidden) {
    foregroundResume = null;
    stopCertificateMaintenance();
    if (stream || busy || wanted) { release(); reportPhoneStep('background'); status('回到此页面后继续展示。'); report('手机页面已切到后台，回到手机页面后会恢复。', 'background'); }
  } else {
    if (config && !config.online) scheduleCertificateMaintenance();
    wake((wanted || !!stream) && !fatal && !disposed);
    if (!signal || fatal || !(wanted || autoStart) || foregroundResume) return;
    cameraInterrupted = false;
    const resuming = foregroundResume = {};
    const settle = new Promise(resolve => setTimeout(resolve, 300));
    void Promise.all([settle, signal.probe()]).then(() => {
      if (foregroundResume !== resuming) return;
      foregroundResume = null;
      // A timed-out probe clears ready while connecting; the new socket's ready
      // will start capture if it has not already arrived during this wait.
      void resumeWhenReady();
    });
  }
});
function stopCertificateMaintenance() {
  clearTimeout(certificateTimer); certificateTimer = null;
  certificateRequest?.abort(); certificateRequest = null;
}
function scheduleCertificateMaintenance() {
  if (!config || config.online || fatal || document.hidden || certificateUnavailable || certificateTimer || certificateRequest) return;
  certificateTimer = setTimeout(async () => {
    certificateTimer = null;
    const request = certificateRequest = new AbortController();
    try {
      const { maintainPhoneCertificate } = await import('./preparation-client.js');
      if (request.signal.aborted) return;
      const next = await maintainPhoneCertificate(query, request.signal);
      if (request.signal.aborted) return;
      certificateUnavailable = !!next.unavailable;
      if (next.phoneUrl && next.phoneUrl.origin !== location.origin) {
        certificateUnavailable = true; release(); location.replace(next.phoneUrl.href);
      }
    } finally {
      if (certificateRequest === request) certificateRequest = null;
      scheduleCertificateMaintenance();
    }
  }, 60000);
}
window.addEventListener('pagehide', () => { disposed = true; certificateUnavailable = true; stopCertificateMaintenance(); orientation.dispose(); wanted = false; release(); report('手机页面已关闭。', 'stopped'); if (signal) signal.stop(); });
window.phoneBooth = { diagnostics() { return { wanted, viewer, ready, busy: !!busy, fatal, live: !!stream, facing, width: video.videoWidth, height: video.videoHeight, orientation: { ...orientation.state }, display: orientation.dimensions(), recoveries: bandwidthRecovery.recoveries, bandwidthRecoveryFused: bandwidthRecovery.fused }; } };
connect();
