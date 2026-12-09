import { gunzipSync, gzipSync, strToU8, strFromU8 } from './fflate.js';
import { cameraError, requireCamera, capturePhoneCamera, stopTracks, inWeChat, browserOpenHint, preferVideoCodecs,
  clearCameraContentHint, filterIceDescription, RELAY_BITRATE, tuneVideoSender, videoRouteBitrate, videoStats } from './shared.js';
import { gatherIce, watchConnection } from './public-peer.js';
import { VideoOrientation, renderOrientationControls } from './orientation.js';
import { cameraHardware, invalidPair, phoneNotice, screenWakeLock } from './phone-camera.js';

const $ = id => document.getElementById(id), video = $('phoneVideo');
const hardware = cameraHardware(), wake = screenWakeLock();
let config, endpoint, peer, control, sender, stream = null, pendingStream = null, facing = 'environment';
let wanted = false, allowed = true, paired = false, busy = false, fatal = false, epoch = 0, connectTimer;
let stopWatching, pairCancellation, routeTimer;
const orientation = new VideoOrientation(video, (state, changed) => {
  renderOrientationControls(state, !!stream && !busy && !fatal);
  if (changed) reportOrientation();
}, true);
function reportOrientation() { if (control?.readyState === 'open') control.send(JSON.stringify({ type: 'orientation', payload: { state: orientation.state } })); }
function status(message, error = false) { $('phoneStatus').textContent = message; $('phoneStatus').classList.toggle('error', error); }
function connection(message, state = 'connecting') {
  const badge = $('phoneConnection');
  badge.dataset.state = state;
  badge.textContent = message;
}
function render() {
  $('phoneSheet').hidden = !config || fatal;
  $('phoneOnBoard').hidden = !paired || !stream;
  hardware(stream?.getVideoTracks()[0], busy || fatal);
  $('phoneEmpty').hidden = !!stream; video.parentElement.classList.toggle('has-video', !!stream);
  orientation.mirror = facing === 'user'; orientation.refresh();
  $('facingControls').hidden = !stream;
  $('startPhone').hidden = fatal || busy || !!stream || wanted && !allowed;
  $('startPhone').disabled = busy || fatal;
  $('stopPhone').disabled = !stream && !wanted;
  $('phoneEmptyTitle').textContent = fatal ? '暂时无法连接' : !allowed ? '电脑正在使用其他摄像头' : '摄像头已停止';
  $('phoneEmptyMessage').textContent = !fatal && !allowed ? '电脑切回手机后继续展示。' : '';
  for (const name of ['backCamera', 'frontCamera']) {
    const selected = (name === 'backCamera') === (facing === 'environment');
    $(name).classList.toggle('selected', selected); $(name).setAttribute('aria-pressed', String(selected)); $(name).disabled = busy;
  }
}
function sendState(stage, message, error) {
  if (control?.readyState === 'open') control.send(JSON.stringify({ type: 'state', payload: { stage, streaming: !!stream, message,
    report: { stage, secureContext: isSecureContext, cameraApi: !!navigator.mediaDevices?.getUserMedia, webRtc: !!window.RTCPeerConnection, errorName: error?.name } } }));
}
function release() {
  ++epoch;
  const previous = stream;
  stream = null; video.srcObject = null;
  stopTracks(pendingStream); pendingStream = null;
  stopTracks(previous);
  wake(false);
  render();
  sender?.replaceTrack(null).catch(() => {});
}
function disposePair() {
  clearTimeout(connectTimer);
  clearInterval(routeTimer); routeTimer = null;
  stopWatching?.(); stopWatching = null;
  pairCancellation?.abort(); pairCancellation = null;
  const previousPeer = peer, previousControl = control;
  peer = null; control = null; sender = null; paired = false;
  $('connectComputer').disabled = true; $('connectComputer').hidden = true;
  endpoint?.searchParams.delete('payload'); endpoint?.searchParams.delete('signature');
  if (previousControl) {
    previousControl.onopen = previousControl.onmessage = previousControl.onclose = previousControl.onerror = null;
    previousControl.close();
  }
  if (previousPeer) { previousPeer.ondatachannel = previousPeer.onconnectionstatechange = null; previousPeer.close(); }
}
function terminate() {
  if (fatal) return;
  fatal = true; wanted = false; allowed = false; busy = false;
  // Invalidate pending capture/wake-lock work and release devices before closing transport.
  release(); disposePair();
  $('browserHelp').hidden = true;
  connection('连接已中断', 'error'); phoneNotice('请在电脑上点“停止”，再点“连接手机”并重新扫码。', 'error');
  status('请在电脑上点“停止”，再点“连接手机”并重新扫码。', true);
}
async function resume(nextFacing) {
  if (busy || stream && !nextFacing || fatal || !wanted || !allowed || document.hidden) { render(); return; }
  const previous = stream, previousTrack = previous?.getVideoTracks()[0], previousEnded = previousTrack?.onended;
  const current = ++epoch;
  const isCurrent = () => current === epoch && wanted && allowed && !fatal && !document.hidden;
  let next, restored = false;
  busy = true;
  if (previous) {
    previousTrack.onended = null;
    sendState('switching', '正在切换手机摄像头…'); status('正在切换手机摄像头…');
  } else status('正在打开摄像头，请点“允许”…');
  render();
  async function open(mode) {
    next = await capturePhoneCamera(mode, previousTrack, isCurrent);
    if (!isCurrent()) return;
    pendingStream = next;
    const currentSender = sender;
    if (!currentSender) return;
    const track = next.getVideoTracks()[0];
    clearCameraContentHint(track);
    await currentSender.replaceTrack(track);
  }
  try {
    try { await open(nextFacing || facing); }
    catch (error) {
      if (!previous || !isCurrent()) throw error;
      stopTracks(next); next = null; pendingStream = null;
      if (previousTrack.readyState === 'live') {
        status('切换未成功，仍在使用原摄像头。'); sendState('live', '手机正在展示。'); return;
      }
      await open(facing);
      restored = true;
    }
    if (!isCurrent()) return;
    const track = next.getVideoTracks()[0];
    pendingStream = null;
    stream = next; video.srcObject = next;
    if (previousTrack?.readyState === 'live') stopTracks(previous);
    facing = track.getSettings().facingMode || (restored ? facing : nextFacing || facing);
    track.onended = () => { if (stream !== next) return; wanted = false; release(); status('摄像头已中断，请点“开始展示”恢复。', true); sendState('stopped', '手机摄像头已中断。'); };
    await video.play();
    if (!isCurrent()) return;
    if (!sender) await preparePair(next, current);
    if (!isCurrent()) return;
    render();
    status(restored ? '切换未成功，已恢复原摄像头。' : paired ? '画面正在传送到电脑。请保持此页面在前台。' : '摄像头已打开，请点“连接电脑”。');
    sendState(paired ? 'live' : 'camera-ready', '手机摄像头已打开。');
    wake(true);
  } catch (error) {
    if (current === epoch) { wanted = false; if (!paired) disposePair(); release(); status(cameraError(error), true); sendState('camera-error', cameraError(error), error); }
  } finally {
    if (pendingStream === next) pendingStream = null;
    if (next !== stream && next?.getVideoTracks()[0]?.readyState === 'live') stopTracks(next);
    if (stream === previous && previousTrack?.readyState === 'live') {
      previousTrack.onended = previousEnded;
      if (isCurrent()) wake(true);
    }
    busy = false; render();
    if (current !== epoch && wanted && allowed && !stream && !document.hidden) resume();
  }
}
async function preparePair(next, current) {
  if (!window.RTCPeerConnection) throw new Error('此浏览器暂不支持实时视频。' + browserOpenHint());
  const preparing = peer = new RTCPeerConnection({ iceServers: [] });
  const cancellation = pairCancellation = new AbortController();
  const ownsPeer = () => peer === preparing && !fatal;
  const currentPair = () => {
    if (current === epoch && ownsPeer()) return true;
    if (peer === preparing) disposePair();
    return false;
  };
  let appliedBitrate, checkingRoute = false;
  async function applyBitrate(bitrate) {
    if (ownsPeer() && bitrate !== appliedBitrate && await tuneVideoSender(sender, bitrate)) appliedBitrate = bitrate;
  }
  async function updateRoute() {
    if (!ownsPeer() || !sender?.track || checkingRoute) return;
    checkingRoute = true;
    try {
      const stats = await videoStats(preparing, true);
      if (preparing.connectionState === 'connected') await applyBitrate(videoRouteBitrate(stats, appliedBitrate));
    } finally { checkingRoute = false; }
  }
  $('connectComputer').hidden = false; $('connectComputer').disabled = true;
  preparing.ondatachannel = event => {
    if (!ownsPeer()) { event.channel.close(); return; }
    const channel = control = event.channel;
    const ownsControl = () => ownsPeer() && control === channel;
    channel.onopen = () => { if (!ownsControl()) return; paired = true; clearTimeout(connectTimer); $('connectComputer').hidden = true; connection(stream ? '正在展示' : '电脑已连接', stream ? 'live' : 'connected'); render(); reportOrientation(); sendState(stream ? 'live' : 'stopped', stream ? '手机正在展示。' : '手机尚未开始展示。'); };
    channel.onclose = channel.onerror = () => { if (ownsControl()) terminate(); };
    channel.onmessage = async event => {
      if (!ownsControl()) return;
      if (typeof event.data !== 'string' || event.data.length > 4096) return;
      let message; try { message = JSON.parse(event.data); } catch (_) { return; }
      if (message.type === 'orientation') {
        if (message.payload?.action === 'lock') orientation.toggle();
        else if (message.payload?.action === 'rotate') orientation.rotate();
      }
      else if (message.type === 'ready') { allowed = true; reportOrientation(); if (wanted) await resume(); else { status('电脑已就绪，点击“开始展示”。'); render(); } }
      else if (message.type === 'pause') {
        allowed = false; if (!message.payload?.resume) wanted = false;
        release();
        if (!ownsControl()) return;
        status(message.payload?.resume ? '电脑正在使用其他摄像头，切回手机后会恢复。' : '电脑已停止展示，点击“开始展示”可继续。');
        sendState('stopped', '手机摄像头已释放。');
      } else if (message.type === 'media-stats' && message.payload?.request === true && typeof message.payload.id === 'string') {
        const stats = await videoStats(preparing, true);
        if (ownsControl()) channel.send(JSON.stringify({ type: 'media-stats', payload: { id: message.payload.id, stats } }));
      }
    };
  };
  stopWatching = watchConnection(preparing, state => {
    if (!ownsPeer()) return;
    if (state === 'connected') {
      void updateRoute();
      routeTimer ??= setInterval(updateRoute, 3000);
      if (stream) { connection('正在展示', 'live'); if (!busy) status('展示时保持此页在前台。'); }
    }
    else if (['failed', 'disconnected', 'closed'].includes(state)) terminate();
  });
  await preparing.setRemoteDescription(config.offer);
  if (!currentPair()) return;
  const track = next.getVideoTracks()[0];
  clearCameraContentHint(track);
  sender = preparing.addTrack(track, next);
  for (const transceiver of preparing.getTransceivers()) preferVideoCodecs(transceiver);
  await applyBitrate(RELAY_BITRATE);
  if (!currentPair()) return;
  await preparing.setLocalDescription(await preparing.createAnswer());
  await gatherIce(preparing, { localOnly: true, signal: cancellation.signal });
  if (!currentPair()) return;
  await applyBitrate(RELAY_BITRATE);
  if (!currentPair()) return;
  const answer = filterIceDescription(preparing.localDescription);
  const payload = encode(gzipSync(strToU8(JSON.stringify({ nonce: config.nonce, answer }))));
  const key = await crypto.subtle.importKey('raw', decode(config.key), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  const signature = encode(new Uint8Array(await crypto.subtle.sign('HMAC', key, strToU8(payload))));
  if (!currentPair()) return;
  endpoint.searchParams.set('payload', payload); endpoint.searchParams.set('signature', signature);
  $('connectComputer').disabled = false;
}
function decode(value) { return Uint8Array.from(atob(value.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0)); }
function encode(bytes) { return btoa(String.fromCharCode(...bytes)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_'); }
function validateEndpoint(value) {
  const url = new URL(value), parts = url.hostname.split('.').map(Number);
  const local = parts.length === 4 && parts.every(n => Number.isInteger(n) && n >= 0 && n <= 255)
    && (parts[0] === 10 || parts[0] === 192 && parts[1] === 168 || parts[0] === 172 && parts[1] >= 16 && parts[1] <= 31);
  if (!local || url.protocol !== 'http:' || url.pathname !== '/pair-phone' || url.username || url.password || url.search || url.hash)
    throw new Error('二维码中的电脑地址无效，请重新扫描展台上的第 2 张码。');
  return url;
}
$('connectComputer').onclick = () => {
  if (fatal || $('connectComputer').disabled) return;
  const popup = window.open(endpoint.href, 'videobooth-pair');
  if (!popup) { status('未能打开连接窗口。' + browserOpenHint(), true); return; }
  connection('正在连接电脑'); status('正在连接，完成后会返回摄像头页面。');
  clearTimeout(connectTimer);
  connectTimer = setTimeout(() => { if (!paired) status('请保持展台 Wi-Fi。若打开了新页面，请返回本摄像头页面；仍无画面时用系统相机重新扫码。', true); }, 12000);
};
$('startPhone').onclick = async () => {
  if (fatal || busy || stream) return;
  wanted = true;
  if (paired && !allowed) { control.send(JSON.stringify({ type: 'state', payload: { requestStart: true, streaming: false } })); status('等待电脑切回手机画面…'); }
  else { allowed = true; await resume(); }
};
$('stopPhone').onclick = () => { wanted = false; release(); if (fatal) return; if (paired) connection('电脑已连接', 'connected'); status('已停止展示，摄像头已释放。'); sendState('stopped', '手机已停止展示。'); };
async function switchFacing(next) { if (stream && next !== facing) await resume(next); }
$('backCamera').onclick = () => switchFacing('environment'); $('frontCamera').onclick = () => switchFacing('user');
$('lockOrientation').onclick = () => orientation.toggle(); $('rotateVideo').onclick = () => orientation.rotate();
document.addEventListener('visibilitychange', () => {
  if (document.hidden && (stream || busy)) { release(); if (fatal) return; status('回到此页面后继续展示。'); sendState('background', '手机页面已切到后台，回到手机页面后恢复。'); }
  else if (!document.hidden && wanted && allowed) resume();
});
window.addEventListener('pagehide', () => { orientation.dispose(); sendState('stopped', '手机页面已关闭。'); terminate(); });
window.phoneBooth = { diagnostics() { return { wanted, viewer: paired, ready: allowed, busy, fatal, live: !!stream, facing, width: video.videoWidth, height: video.videoHeight, secureContext: isSecureContext, orientation: { ...orientation.state }, display: orientation.dimensions() }; } };
try {
  const packed = new URLSearchParams(location.hash.slice(1)).get('pair');
  if (!packed || packed.length > 2300) throw new Error('请用手机扫描电脑展台中的第 2 张码。');
  config = JSON.parse(strFromU8(gunzipSync(decode(packed))));
  if (config.v !== 1 || typeof config.nonce !== 'string' || config.nonce.length !== 48 || typeof config.key !== 'string' || decode(config.key).length !== 32)
    throw new Error('二维码不完整，请重新扫描。');
  endpoint = validateEndpoint(config.endpoint);
  // Keep the fragment for “open in browser” in WeChat; it is never sent in HTTP requests.
  requireCamera();
  $('browserHelp').hidden = !inWeChat();
  $('browserHelp').textContent = '微信中无法出画面时，' + browserOpenHint();
  connection('等待连接', 'waiting'); render(); status('点击“开始展示”，并允许访问摄像头。');
} catch (error) {
  fatal = true; wanted = false; release(); connection('未连接', 'waiting');
  if (/UnavailableError|InsecureContextError/.test(error.name)) phoneNotice(inWeChat() ? browserOpenHint() : cameraError(error), 'error');
  else invalidPair();
}
