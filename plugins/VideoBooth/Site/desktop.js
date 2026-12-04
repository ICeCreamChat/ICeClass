import { readJson, cameraError, stopTracks, requireCamera, Signal, MediaPeer } from '/assets/shared.js';
import { PublicReceiver } from '/assets/public-peer.js';
import { VideoOrientation, orientationState } from '/assets/orientation.js';
import { captureFrame, ManagedReview } from '/assets/managed-review.js';

const $ = id => document.getElementById(id);
const query = new URLSearchParams(location.search), managed = query.get('managed') === '1';
const api = path => path + (path.includes('?') ? '&' : '?') + 'key=' + encodeURIComponent(query.get('key') || '');
const video = $('video');
let config, selected = 'local', stream = null, signal = null, remote = null, operation = 0, connecting = false;
let lastFrameAt = -Infinity, frameCallback = null, framesReady = false, previousFrames = 0, pausedFrame = null;
let visibleSince = performance.now();
let phoneArmed = false, phonePreparing = false, configPending = false, transportKey = '', transportEpoch = 0, publicStreaming = false;
let phonePreparationError = '';
let reviewView = { active: false, frame: null, title: '', message: '', knowledgePoints: [] };
let lastAspect = 0, disposed = false;
let localCameraAccess;
let hostedCamera, preparedHostedPeer, hostedDevices = [], hostedDeviceList;
let sourceTrigger = null, controlsTimer = null, resizePointer = null;
const controlsDelay = 3500;
const frameStates = {
  idle: ['待机', '准备就绪'],
  connecting: ['连接中', '正在打开摄像头'],
  live: ['展示中', '正在展示'],
  frozen: ['已定格', '画面已固定']
};
const reviewPhases = { preparing: '准备中…', analysing: '分析中…', awaiting_selection: '待框选' };
const reviewIcons = { correct: '#i-check', incorrect: '#i-alert', incomplete: '#i-alert', uncertain: '#i-question' };

function send(type, payload = {}) { window.chrome?.webview?.postMessage({ type, payload }); }
function desktopCameraError(error) {
  if (error?.name === 'NotAllowedError' || error?.name === 'SecurityError')
    return '摄像头权限未获允许。请在 Windows 隐私设置的“摄像头”中允许桌面应用访问。';
  if (error?.name === 'CameraUnavailableError' || error?.name === 'InsecureContextError')
    return '当前视频展台无法调用摄像头，请重新打开视频展台后重试。';
  return cameraError(error);
}
function status(message, kind = '') {
  const label = $('status');
  label.textContent = message;
  label.classList.toggle('error', kind === 'error');
  label.classList.toggle('routine', kind === 'routine');
  if (kind === 'error' && document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  else scheduleControlsHide();
}
function hasVideo() { return !!(stream && framesReady && performance.now() - lastFrameAt <= 2000 && video.videoWidth && stream.getVideoTracks().some(track => track.readyState === 'live')); }
function updateReviewScroll() {
  const copy = $('reviewCopy');
  const end = copy.scrollHeight - copy.clientHeight;
  const scrollable = copy.clientHeight > 0 && end > 1;
  copy.tabIndex = scrollable ? 0 : -1;
  $('reviewDetails').classList.toggle('has-more', scrollable && copy.scrollTop < end - 1);
}
function setReviewCollapsed(collapsed) {
  const toggle = $('toggleReview');
  $('reviewPanel').classList.toggle('is-collapsed', collapsed);
  $('reviewDetails').hidden = collapsed;
  $('reviewQuestion').hidden = collapsed || $('reviewQuestion').disabled;
  toggle.setAttribute('aria-expanded', String(!collapsed));
  toggle.title = collapsed ? '展开点评' : '收起点评';
  toggle.setAttribute('aria-label', toggle.title);
  toggle.querySelector('span').textContent = collapsed ? '展开' : '收起';
  toggle.querySelector('use').setAttribute('href', collapsed ? '#i-up' : '#i-down');
  updateReviewScroll();
}
function renderReview(view) {
  const wasActive = reviewView.active;
  reviewView = view;
  $('reviewPanel').hidden = !view.active;
  const verdict = $('reviewVerdict'), phase = reviewPhases[view.state] || '';
  verdict.hidden = !view.title && !phase;
  verdict.dataset.tone = view.verdict || 'working';
  verdict.querySelector('use').setAttribute('href', reviewIcons[view.verdict] || '#i-clock');
  $('reviewTitle').textContent = view.title;
  $('reviewTitle').hidden = !view.title;
  $('reviewPhase').textContent = phase;
  $('reviewPhase').hidden = !phase;
  $('reviewMessage').textContent = view.message;
  $('reviewKnowledge').replaceChildren(...view.knowledgePoints.map(point => { const item = document.createElement('li'); item.textContent = point; return item; }));
  $('reviewQuestion').disabled = !view.frame || view.busy;
  $('reviewCopy').scrollTop = 0;
  setReviewCollapsed(wasActive && view.active && $('reviewPanel').classList.contains('is-collapsed'));
  if (view.active) status(view.frame ? '画面已固定' : '正在准备点评…', 'routine');
  else if (wasActive && hasVideo()) status('正在展示', 'routine');
  render();
}
const review = new ManagedReview((type, payload) => { if (managed) send(type, payload); }, renderReview, Date.now());
const orientation = new VideoOrientation(video, () => {
  const size = orientation.dimensions(), aspect = size.height ? size.width / size.height : 0;
  if (aspect > 0 && aspect !== lastAspect) { lastAspect = aspect; send('video_aspect', { aspect }); }
});
function render() {
  const live = hasVideo(), frozen = reviewView.frame || pausedFrame;
  const stage = $('stage'), hadPicture = stage.matches('.has-video, .is-frozen');
  stage.classList.toggle('has-video', live);
  stage.classList.toggle('is-frozen', !!frozen);
  $('frozenFrame').hidden = !frozen;
  if (frozen) { if ($('frozenFrame').getAttribute('src') !== frozen.dataUrl) $('frozenFrame').src = frozen.dataUrl; }
  else $('frozenFrame').removeAttribute('src');
  $('empty').hidden = live || !!frozen;
  $('requestReview').hidden = reviewView.active;
  $('requestReview').disabled = !live && !pausedFrame;
  $('resumeReview').hidden = !reviewView.active;
  $('pauseVideo').disabled = (!live && !pausedFrame) || reviewView.active;
  $('pauseVideo').setAttribute('aria-label', pausedFrame ? '取消定格' : '定格画面');
  $('pauseVideo').title = pausedFrame ? '取消定格' : '定格画面';
  $('pauseVideo').querySelector('use').setAttribute('href', pausedFrame ? '#i-play' : '#i-pause');
  for (const id of ['rotateVideo', 'mirrorVideo']) $(id).disabled = !live;
  $('stopVideo').disabled = !stream && !connecting && selected !== 'phone' && !reviewView.active;
  $('startCamera').disabled = connecting;
  $('connectCamera').disabled = connecting;
  const frameState = $('frameState'), nextState = frozen ? 'frozen' : live ? 'live' : connecting ? 'connecting' : 'idle';
  if (frameState.dataset.state !== nextState) {
    const [label, description] = frameStates[nextState];
    frameState.dataset.state = nextState;
    frameState.title = description;
    $('frameLabel').textContent = label;
  }
  const floating = document.body.classList.contains('floating');
  const picture = live || !!frozen;
  const workshopOnly = floating && !picture && !reviewView.active;
  $('moreButton').hidden = workshopOnly;
  $('openWorkshopEmpty').hidden = !workshopOnly;
  $('sourceButton').hidden = floating && !picture;
  if (workshopOnly) closePanel('more');
  const canHideControls = floating && picture && !reviewView.active;
  $('toggleControls').hidden = !canHideControls;
  if (!canHideControls && document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  else if (!hadPicture && picture) showCleanPicture();
  else scheduleControlsHide();
}
function invalidate(reason) { pausedFrame = null; review.invalidate(reason); }
function watchFrames(next) {
  if (frameCallback !== null) video.cancelVideoFrameCallback?.(frameCallback);
  frameCallback = null; framesReady = false; lastFrameAt = -Infinity;
  previousFrames = video.getVideoPlaybackQuality?.().totalVideoFrames || 0;
  if (video.requestVideoFrameCallback) {
    const received = () => {
      if (stream !== next) return;
      const wasReady = framesReady;
      lastFrameAt = performance.now(); framesReady = true;
      if (!wasReady) { status('正在展示', 'routine'); render(); orientation.refresh(); }
      frameCallback = video.requestVideoFrameCallback(received);
    };
    frameCallback = video.requestVideoFrameCallback(received);
  }
}
function clearStream() {
  if (frameCallback !== null) video.cancelVideoFrameCallback?.(frameCallback);
  frameCallback = null; framesReady = false; lastFrameAt = -Infinity;
  const previous = stream; stream = null; video.srcObject = null;
  // A remote replaceTrack reuses its receiving track; stopping it would prevent recovery.
  if (selected === 'local') stopTracks(previous);
  render();
}
function disconnectPhone() {
  ++transportEpoch;
  signal?.send('pause', { resume: false });
  signal?.stop?.(); remote?.dispose?.(); remote?.close?.();
  signal = remote = null; transportKey = ''; publicStreaming = false;
}
async function attach(next, epoch) {
  if (epoch !== operation || disposed) { stopTracks(next); return; }
  if (stream === next) return;
  if (stream) { invalidate('采集画面已改变'); clearStream(); }
  stream = next; video.srcObject = next; watchFrames(next);
  next.getVideoTracks().forEach(track => track.addEventListener('ended', () => {
    if (stream !== next) return;
    if (hostedCamera) { failHostedCamera(hostedCamera, '摄像头已断开，请重新连接。'); return; }
    if (!pausedFrame) invalidate('摄像头已断开');
    clearStream(); status('摄像头已断开，请重新连接。', 'error');
  }, { once: true }));
  try { await video.play(); }
  catch (error) { if (stream === next) { invalidate('画面播放失败'); clearStream(); } throw error; }
  if (epoch !== operation || stream !== next) { stopTracks(next); return; }
  orientation.refresh(); render();
}
async function listDevices() {
  if (window.nativeBooth?.hostCamera) {
    if (hostedDeviceList) return;
    const id = crypto.randomUUID().replaceAll('-', '');
    hostedDeviceList = { id, timer: setTimeout(() => finishHostedDeviceList({ id, error: '读取摄像头超时，请刷新重试。' }), 12000) };
    $('refreshDevices').setAttribute('aria-disabled', 'true');
    $('cameraStatus').classList.remove('error');
    $('cameraStatus').textContent = '正在查找摄像头…';
    send('list_cameras', { id });
    return;
  }
  if (!navigator.mediaDevices?.enumerateDevices) return;
  try {
    const devices = (await navigator.mediaDevices.enumerateDevices()).filter(device => device.kind === 'videoinput');
    showDevices(devices.map(device => ({ id: device.deviceId, label: device.label })));
    $('cameraStatus').classList.toggle('error', !devices.length);
    $('cameraStatus').textContent = devices.length ? '' : '未找到可用摄像头，接入后请刷新。';
  } catch (error) {
    $('cameraStatus').classList.add('error');
    $('cameraStatus').textContent = '无法读取摄像头列表，请检查权限后刷新。';
  }
}
function finishHostedDeviceList({ id, error, devices }) {
  if (hostedDeviceList?.id !== id) return;
  clearTimeout(hostedDeviceList.timer);
  hostedDeviceList = null;
  $('refreshDevices').removeAttribute('aria-disabled');
  const feedback = $('cameraStatus');
  if (error || !Array.isArray(devices)) {
    feedback.classList.add('error');
    feedback.textContent = error || '无法读取摄像头列表，请刷新重试。';
    return;
  }
  const current = $('cameraSelect').value;
  hostedDevices = devices;
  showDevices(devices);
  feedback.textContent = !devices.length ? '未找到可用摄像头，接入后请刷新。' :
    current && current !== $('cameraSelect').value ? '所选摄像头已不可用，请重新选择。' : '';
}
function showDevices(devices) {
  const select = $('cameraSelect'), current = select.value;
  select.replaceChildren(new Option('默认摄像头', ''), ...devices.map((device, index) => new Option(device.label || `摄像头 ${index + 1}`, device.id)));
  if ([...select.options].some(option => option.value === current)) select.value = current;
  updateCameraCaption();
}
function updateCameraCaption() {
  const picker = $('cameraSelect');
  const label = picker.value ? picker.selectedOptions[0].text : '';
  picker.title = picker.selectedOptions[0]?.text || '选择摄像头';
  for (const [button, caption, action, fallback] of [
    [$('startCamera'), $('startCameraCaption'), '打开', '打开摄像头'],
    [$('connectCamera'), $('connectCameraCaption'), '开始展示', '开始展示']
  ]) {
    caption.textContent = button.title = label ? action + ' ' + label : fallback;
    button.setAttribute('aria-label', button.title);
  }
}
function setSourceName(name = '') {
  const button = $('sourceButton');
  $('sourceName').textContent = name || '选择来源';
  button.title = name ? '选择画面来源：' + name : '选择画面来源';
  button.setAttribute('aria-label', name ? name + '，选择画面来源' : button.title);
}
function selectLocal() {
  if (selected !== 'local') {
    ++operation; invalidate('切换画面来源'); disconnectPhone(); clearStream(); selected = 'local'; connecting = false;
    orientation.set({ locked: false, rotation: 0, baseAngle: 0, sourceAngle: 0 }); orientation.mirror = false;
    $('mirrorVideo').setAttribute('aria-pressed', 'false');
    setSourceName('电脑 / USB'); $('emptyTitle').textContent = '打开电脑摄像头'; status('已选择电脑摄像头。', 'routine');
  }
  $('localPanel').hidden = false; $('phonePanel').hidden = true;
  $('localSource').setAttribute('aria-pressed', 'true'); $('phoneSource').setAttribute('aria-pressed', 'false');
  render();
}
function authorizeLocalCamera(id, label, capture = {}) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => finishLocalCameraAccess(null, new Error('切换摄像头未获确认，请重试。')), 20000);
    localCameraAccess = { id, timer, resolve, reject };
    send('camera_requested', { id, label, ...capture });
  });
}
function finishLocalCameraAccess(value, error) {
  if (!localCameraAccess) return;
  const { timer, resolve, reject } = localCameraAccess;
  clearTimeout(timer);
  localCameraAccess = null;
  if (error) reject(error);
  else resolve(value);
}
function closeHostedCamera() {
  if (!hostedCamera) return;
  const { id, peer } = hostedCamera;
  hostedCamera = null;
  peer.close();
  send('camera_stopped', { id });
}
function failHostedCamera(capture, message) {
  if (hostedCamera !== capture) return;
  ++operation; connecting = false;
  finishLocalCameraAccess(null); closeHostedCamera();
  invalidate('摄像头已断开'); clearStream();
  $('emptyTitle').textContent = '摄像头已断开';
  status(message, 'error');
}
async function prepareHostedOffer(peer) {
  try {
    peer.addTransceiver('video', { direction: 'recvonly' });
    await peer.setLocalDescription(await peer.createOffer());
    if (peer.iceGatheringState !== 'complete') await new Promise(resolve => {
      // This peer gathers without STUN/TURN. The host still validates all offer addresses against this PC.
      const numericHost = /^(?:a=)?candidate:\S+ +\d+ +\S+ +\d+ +(?:(?:\d{1,3}\.){3}\d{1,3}|[\da-f:.]*:[\da-f:.]+(?:%\d+)?) +\d+ +typ host(?:\s|$)/im;
      const timeout = setTimeout(finish, 1800);
      let settle;
      function finish() {
        clearTimeout(timeout);
        clearTimeout(settle);
        peer.removeEventListener('icecandidate', onCandidate);
        peer.removeEventListener('icegatheringstatechange', onState);
        resolve();
      }
      function acceptCandidate(sdp) {
        if (settle === undefined && numericHost.test(sdp)) settle = setTimeout(finish, 120);
      }
      function onCandidate({ candidate }) {
        if (candidate === null) finish();
        else acceptCandidate(candidate.candidate);
      }
      function onState() { if (peer.iceGatheringState === 'complete') finish(); }
      peer.addEventListener('icecandidate', onCandidate);
      peer.addEventListener('icegatheringstatechange', onState);
      acceptCandidate(peer.localDescription.sdp);
      onState();
    });
    return true;
  } catch {
    return false;
  }
}
async function hostedCapture(deviceId, epoch) {
  const id = crypto.randomUUID().replaceAll('-', '');
  const peer = preparedHostedPeer ?? new RTCPeerConnection();
  preparedHostedPeer = null;
  const capture = { id, peer, label: '' };
  hostedCamera = capture;
  const received = new Promise(resolve => {
    peer.ontrack = event => resolve(event.streams[0] || new MediaStream([event.track]));
  });
  peer.onconnectionstatechange = () => {
    if (peer.connectionState === 'failed') failHostedCamera(capture, '摄像头已断开，请重新连接。');
  };
  try {
    const offerPrepared = await prepareHostedOffer(peer);
    if (epoch !== operation) return;
    if (!offerPrepared) throw new Error('本机摄像头的视频连接未就绪，请重试。');
    const label = hostedDevices.find(item => item.id === deviceId)?.label || '';
    const access = await authorizeLocalCamera(id, label.slice(0, 256), { deviceId, offer: peer.localDescription.sdp });
    if (!access || epoch !== operation) return;
    const result = access.capture;
    if (!result?.sdp) throw new Error('未收到教室端的摄像头画面，请重试。');
    capture.label = result.label || '';
    setSourceName(capture.label || '电脑 / USB');
    if (access.released) status('已暂停纸卡收答，正在开启展台摄像头…');
    await peer.setRemoteDescription({ type: 'answer', sdp: result.sdp });
    let timer;
    try {
      await Promise.race([
        received.then(next => attach(next, epoch)),
        new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('摄像头已打开，但画面连接超时，请重试。')), 6000); })
      ]);
    } finally { clearTimeout(timer); }
  } finally { send('camera_settled', { id }); }
}
async function startCamera() {
  if (connecting) return;
  selectLocal(); ++operation; const epoch = operation;
  invalidate('重新打开摄像头'); closeHostedCamera(); clearStream(); connecting = true; status('正在打开摄像头…'); render();
  let request;
  try {
    let id = $('cameraSelect').value;
    if (window.nativeBooth?.hostCamera) {
      await hostedCapture(id, epoch);
      if (epoch === operation) finishSourceStart();
      return;
    }
    requireCamera();
    if (window.nativeBooth?.cameraHandoff) {
      const inputs = (await navigator.mediaDevices.enumerateDevices?.().catch(() => []) || []).filter(item => item.kind === 'videoinput');
      if (epoch !== operation) return;
      const device = id ? inputs.find(item => item.deviceId === id) : inputs.length === 1 ? inputs[0] : null;
      if (device?.deviceId) id = device.deviceId;
      request = crypto.randomUUID().replaceAll('-', '');
      const access = await authorizeLocalCamera(request, device?.label?.slice(0, 256) || '');
      if (!access || epoch !== operation) return;
      if (access.released) status('已暂停纸卡收答，正在开启展台摄像头…');
    }
    const next = await navigator.mediaDevices.getUserMedia({ audio: false, video: { ...(id ? { deviceId: { exact: id } } : {}), width: { ideal: 1920 }, height: { ideal: 1080 }, frameRate: { ideal: 24, max: 30 } } });
    if (epoch !== operation) { stopTracks(next); return; }
    setSourceName(next.getVideoTracks()[0]?.label || '电脑 / USB');
    const playing = attach(next, epoch);
    if (request) { send('camera_settled', { id: request }); request = undefined; }
    await playing;
    if (epoch === operation) { await listDevices(); if (epoch === operation) finishSourceStart(); }
  } catch (error) {
    if (epoch === operation) {
      if (hostedCamera) { closeHostedCamera(); clearStream(); }
      status(desktopCameraError(error), 'error'); $('emptyTitle').textContent = '摄像头未能打开';
    }
  }
  finally {
    if (request) send('camera_settled', { id: request });
    if (epoch === operation) { connecting = false; render(); }
  }
}
function selectPhone() {
  if (selected !== 'phone') {
    finishLocalCameraAccess(null); closeHostedCamera();
    ++operation; invalidate('切换手机画面'); clearStream(); connecting = false; selected = 'phone';
    orientation.set({ locked: false, rotation: 0, baseAngle: 0, sourceAngle: 0 }); orientation.mirror = false;
    $('mirrorVideo').setAttribute('aria-pressed', 'false');
    phoneArmed = !!(config?.equipment?.certificateReady || config?.equipment?.phonePreparation || config?.publicPhone?.enabled || config?.relayUrl);
  }
  setSourceName('手机'); $('emptyTitle').textContent = '连接手机摄像头';
  $('localPanel').hidden = true; $('phonePanel').hidden = false;
  $('localSource').setAttribute('aria-pressed', 'false'); $('phoneSource').setAttribute('aria-pressed', 'true');
  status(phoneArmed ? '等待手机扫码连接。' : '请先准备手机连接。');
  if (config) applyConfig(config); refreshConfig(); render();
}
function phoneLost(message) {
  if (selected !== 'phone') return;
  invalidate('手机画面已中断'); clearStream(); status(message, 'error');
}
function receiveOrientation(payload) {
  const state = orientationState(payload?.state);
  if (!state || selected !== 'phone') return;
  if (JSON.stringify(state) !== JSON.stringify(orientation.state)) { invalidate('手机画面方向改变'); orientation.set(state); }
}
function connectPhone(next) {
  disconnectPhone(); const token = transportEpoch, epoch = operation;
  const current = () => token === transportEpoch && selected === 'phone' && !disposed;
  const receive = nextStream => {
    if (!current()) { stopTracks(nextStream); return; }
    attach(nextStream, epoch).then(() => { if (current()) finishSourceStart(); }).catch(error => status(error.message, 'error'));
  };
  const onState = state => { if (current() && ['failed', 'disconnected', 'closed'].includes(state)) phoneLost('手机连接中断，请保持手机页面打开。'); };
  if (next.publicPhone?.enabled) {
    remote = new PublicReceiver(next, api, {
      prepared(value) { if (current()) { config = value; renderPhoneConfig(value); } },
      open() { if (current()) { signal.send('ready'); status('手机已连接，等待画面…'); } },
      stream(value) { if (current() && publicStreaming) receive(value); },
      message(message) {
        if (!current()) return;
        if (message.type === 'orientation') return receiveOrientation(message.payload);
        if (message.type !== 'state' || !message.payload) return;
        const value = message.payload;
        if (value.requestStart) { signal.send('ready'); return; }
        publicStreaming = !!value.streaming;
        if (!publicStreaming) phoneLost(value.message || '手机已停止展示。');
        else if (remote.stream) receive(remote.stream);
        if (value.message) status(value.message);
        if (value.report) fetch(api('/api/public-phone/state?generation=' + encodeURIComponent(next.publicPhone.generation)), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(value.report) }).catch(() => {});
      }, state: onState, error(error) { if (current()) { phoneLost(error.message); $('phoneStatus').textContent = error.message; } }
    });
    signal = { send(type, payload) { return remote?.send(type, payload); }, stop() {} };
  } else {
    signal = new Signal(next, 'viewer', {
      open() { if (current()) status('等待手机扫码连接。'); },
      async message(message) {
        if (!current()) return;
        if (message.type === 'peer') { if (message.present) signal.send('ready'); else { remote.close(); phoneLost('等待手机重新连接。'); } }
        else if (message.type === 'offer') await remote.acceptOffer(message.payload);
        else if (message.type === 'candidate') await remote.candidate(message.payload);
        else if (message.type === 'orientation') receiveOrientation(message.payload);
        else if (message.type === 'state' && message.payload) {
          if (message.payload.requestStart) signal.send('ready');
          else if (message.payload.streaming === false) { remote.close(); phoneLost(message.payload.message || '手机已停止展示。'); }
          else if (message.payload.message) status(message.payload.message);
        }
      },
      lost() { if (current()) { remote.close(); phoneLost('手机连接中断，正在重连…'); } },
      replaced() { if (current()) phoneLost('连接已被另一工作台接管，请重新打开展台。'); },
      error(error) { if (current()) phoneLost(error.message); }
    });
    remote = new MediaPeer(next, signal, { stream: receive, state: onState, retry() { if (current()) signal.send('ready'); } });
  }
}
function configIdentity(value) { return JSON.stringify([value.room, value.key, value.signalUrl, value.iceServers, value.iceRefreshUrl, value.publicPhone?.enabled, value.publicPhone?.generation]); }
function applyConfig(next) {
  config = next;
  if (selected !== 'phone') return;
  const identity = configIdentity(next);
  if (phoneArmed && identity !== transportKey) {
    if (transportKey) { invalidate('手机配对已更新'); clearStream(); }
    connectPhone(next); transportKey = identity;
  }
  renderPhoneConfig(next);
}
function qr(id, figure, url, revision, visible) {
  $(figure).hidden = !visible;
  if (!visible) { $(id).removeAttribute('src'); return; }
  const next = new URL(url, location.href); next.searchParams.set('revision', revision);
  if ($(id).getAttribute('src') !== next.href) $(id).src = next.href;
}
function showQrStep(code) {
  $('phonePanel').dataset.code = code;
  $('wifiStep').setAttribute('aria-pressed', String(code === 'wifi'));
  $('cameraStep').setAttribute('aria-pressed', String(code === 'camera'));
}
function updateQrSteps() {
  const both = !$('wifiFigure').hidden && !$('cameraFigure').hidden;
  const steps = $('qrSteps');
  if (both && !$('phonePanel').dataset.code) showQrStep('wifi');
  if (!both) {
    delete $('phonePanel').dataset.code;
    if (steps.contains(document.activeElement)) $('phoneSource').focus();
  }
  steps.hidden = !both;
}
function renderPhoneConfig(next) {
  const connection = next.connection || {}, preparation = next.equipment?.preparation;
  const error = phonePreparationError || next.publicPhone?.error || connection.error || (preparation?.status === 'failed' ? preparation.message : '');
  const available = phoneArmed && !phonePreparing && !!next.networkAvailable && !next.connectionAssessment?.switching && !error;
  const cameraReady = available && (!next.publicPhone?.enabled || !!next.publicPhone.ready);
  const revision = next.joinUrl + '|' + (next.publicPhone?.generation || '') + '|' + (next.equipment?.cameraHost || '');
  qr('phoneQr', 'cameraFigure', next.qrUrl, revision, cameraReady && !!next.qrUrl);
  qr('wifiQr', 'wifiFigure', next.wifiQrUrl, revision, available && !!connection.ssid && !!connection.ready && !!next.wifiQrUrl);
  $('phoneStatus').textContent = error || (phonePreparing ? '准备连接中…' : cameraReady ?
    (connection.ssid ? `Wi-Fi · ${connection.ssid}` : '连接同一网络后扫码。') : preparation?.message || '');
  $('phoneStatus').classList.toggle('error', !!error);
  $('preparePhone').disabled = phonePreparing;
  $('preparePhone').textContent = phonePreparing ? '正在准备…' : phoneArmed ? '重新准备连接' : '准备手机连接';
  updateQrSteps();
}
async function refreshConfig() {
  if (configPending || disposed) return;
  configPending = true;
  try {
    applyConfig(await readJson(api('/api/desktop'), { cache: 'no-store', signal: AbortSignal.timeout(5000) }));
    if (!window.booth.ready) {
      window.booth.ready = true;
      send('ready');
    }
  } catch (error) {
    if (!config || selected === 'phone') status(error.message, 'error');
    if (selected === 'phone') { $('cameraFigure').hidden = true; $('wifiFigure').hidden = true; $('phoneStatus').textContent = '连接信息未能更新，请重试。'; updateQrSteps(); }
  } finally { configPending = false; }
}
function freezeFrame(payload) {
  if (!managed) throw new Error('请从创意工坊启动 AI 点评。');
  review.requireCurrent(payload);
  if (review.frame) return review.frame;
  if (payload.acceptHeldFrame === true) {
    if (!pausedFrame) throw new Error('定格画面已变化，请重新定格后点评。');
    return review.freeze(pausedFrame, payload);
  }
  if (pausedFrame) throw new Error('请重新点击 AI 点评，确认当前定格作答。');
  if (!hasVideo()) throw new Error('当前没有新鲜画面，请等待摄像头恢复后重试。');
  return review.freeze(captureFrame(video, { rotation: orientation.angle, mirrored: orientation.mirror, lastFrameAt }), payload);
}
function resume() {
  pausedFrame = null;
  if (reviewView.active) review.resume();
  render();
  if (hasVideo()) status('正在展示', 'routine');
  else status('等待新画面。');
  showCleanPicture();
}
function stop() {
  finishLocalCameraAccess(null); closeHostedCamera();
  ++operation; connecting = false; invalidate('停止展示'); disconnectPhone(); clearStream();
  selected = 'local'; phoneArmed = false; phonePreparing = false;
  setSourceName(); $('emptyTitle').textContent = '选择画面来源';
  $('cameraFigure').hidden = $('wifiFigure').hidden = true;
  updateQrSteps();
  closePanel('source'); closePanel('more'); status('展示已停止，摄像头已释放。'); render(); return {};
}
function openPanel(name, trigger = $(name + 'Button')) {
  if (document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  closePanel(name === 'source' ? 'more' : 'source');
  $(name + 'Panel').hidden = false; $(name + 'Button').setAttribute('aria-expanded', 'true');
  if (name === 'source') {
    sourceTrigger = trigger;
    for (const id of ['choosePhone', 'chooseCamera']) $(id).setAttribute('aria-expanded', 'true');
    $(selected + 'Source').focus();
  } else $(name + 'Panel').querySelector('button:not(:disabled)')?.focus();
  scheduleControlsHide();
}
function closePanel(name, focus = false) {
  const panel = $(name + 'Panel'), trigger = $(name + 'Button');
  if (panel.hidden) return;
  panel.hidden = true;
  trigger.setAttribute('aria-expanded', 'false');
  if (name === 'source') {
    for (const id of ['choosePhone', 'chooseCamera']) $(id).setAttribute('aria-expanded', 'false');
    if (focus) (sourceTrigger && !sourceTrigger.closest('[hidden]') ? sourceTrigger : trigger.hidden ? $('chooseCamera') : trigger).focus();
    sourceTrigger = null;
  } else if (focus) trigger.focus();
  scheduleControlsHide();
}
function finishSourceStart() {
  const hadSourcePanel = !$('sourcePanel').hidden;
  closePanel('source');
  if (hadSourcePanel) showCleanPicture();
}
function canHideControls() {
  return !$('toggleControls').hidden && $('sourcePanel').hidden && $('morePanel').hidden &&
    !$('status').classList.contains('error');
}
function hasControlFocus() {
  const focused = document.activeElement;
  return !!(focused?.matches(':focus-visible') && focused.closest('.topbar, #toolbar, #resizeGrip'));
}
function scheduleControlsHide() {
  clearTimeout(controlsTimer);
  if (document.body.classList.contains('controls-collapsed') || !canHideControls() || pausedFrame || resizePointer || hasControlFocus()) return;
  controlsTimer = setTimeout(() => {
    if (canHideControls() && !pausedFrame && !resizePointer && !hasControlFocus()) setControlsCollapsed(true);
  }, controlsDelay);
}
function showCleanPicture() {
  if (canHideControls() && !pausedFrame) setControlsCollapsed(true);
}
function setControlsCollapsed(collapsed) {
  const toggle = $('toggleControls');
  const focusedTool = document.activeElement?.closest('.topbar, .toolbar');
  document.body.classList.toggle('controls-collapsed', collapsed);
  document.querySelector('.source-and-window').inert = $('toolbar').inert = collapsed;
  const label = collapsed ? '显示展台工具栏' : '隐藏工具栏';
  toggle.title = label;
  toggle.setAttribute('aria-label', label);
  toggle.setAttribute('aria-expanded', String(!collapsed));
  toggle.querySelector('use').setAttribute('href', collapsed ? '#i-show-tools' : '#i-hide-tools');
  if (collapsed && focusedTool) toggle.focus();
  scheduleControlsHide();
}
$('sourceButton').onclick = () => {
  if (!$('sourcePanel').hidden) { closePanel('source', true); return; }
  selected === 'phone' ? selectPhone() : selectLocal();
  openPanel('source');
  if (selected === 'local') listDevices();
};
$('closeSource').onclick = () => closePanel('source', true);
$('localSource').onclick = () => { selectLocal(); listDevices(); };
$('phoneSource').onclick = selectPhone;
$('choosePhone').onclick = () => { selectPhone(); openPanel('source', $('choosePhone')); };
$('chooseCamera').onclick = () => { selectLocal(); openPanel('source', $('chooseCamera')); listDevices(); };
$('startCamera').onclick = $('connectCamera').onclick = startCamera;
$('cameraSelect').onchange = updateCameraCaption;
$('refreshDevices').onclick = listDevices;
$('preparePhone').onclick = () => {
  if (phonePreparing) return;
  if (!window.chrome?.webview) { $('phoneStatus').textContent = '请从视频展台窗口准备手机连接。'; return; }
  phoneArmed = true; phonePreparing = true; phonePreparationError = ''; renderPhoneConfig(config || {}); send('prepare_phone');
};
for (const id of ['phoneQr', 'wifiQr']) $(id).onerror = () => { $(id).parentElement.hidden = true; $('phoneStatus').textContent = '二维码未能加载，请重新准备连接。'; updateQrSteps(); };
$('wifiStep').onclick = () => showQrStep('wifi');
$('cameraStep').onclick = () => showQrStep('camera');
$('moreButton').onclick = () => $('morePanel').hidden ? openPanel('more') : closePanel('more', true);
$('pauseVideo').onclick = () => {
  try { if (pausedFrame) resume(); else { pausedFrame = captureFrame(video, { rotation: orientation.angle, mirrored: orientation.mirror, lastFrameAt }); render(); status('画面已定格'); } }
  catch (error) { status(error.message, 'error'); }
};
$('rotateVideo').onclick = () => { invalidate('画面方向改变'); orientation.rotate(); closePanel('more', true); };
$('mirrorVideo').onclick = () => { invalidate('画面镜像改变'); orientation.mirror = !orientation.mirror; orientation.refresh(); $('mirrorVideo').setAttribute('aria-pressed', String(orientation.mirror)); closePanel('more', true); };
$('requestReview').onclick = () => {
  if (!managed) { status('请从创意工坊启动 AI 点评。'); return; }
  if (pausedFrame) { review.request({ capturedAt: pausedFrame.capturedAt, selectedAt: Date.now() }); return; }
  if (!hasVideo()) { status('等待摄像头恢复后再点评。', 'error'); return; }
  review.request();
};
$('resumeReview').onclick = resume;
$('reviewQuestion').onclick = () => review.question();
$('toggleReview').onclick = () => setReviewCollapsed(!$('reviewPanel').classList.contains('is-collapsed'));
$('reviewCopy').addEventListener('scroll', updateReviewScroll);
const reviewObserver = new ResizeObserver(updateReviewScroll);
reviewObserver.observe($('reviewCopy'));
$('stopVideo').onclick = () => { stop(); $('startCamera').focus(); };
$('openWorkshop').onclick = $('openWorkshopEmpty').onclick = () => { send('open_workshop'); closePanel('more', true); };
$('toggleControls').onclick = () => {
  if (document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  else if (canHideControls()) setControlsCollapsed(true);
};
function isPictureTarget(target) { return target === $('stage') || target === video || target === $('frozenFrame'); }
$('stage').addEventListener('click', event => {
  if (!isPictureTarget(event.target)) return;
  if (!$('sourcePanel').hidden) closePanel('source');
  else if (!$('morePanel').hidden) closePanel('more');
  else $('toggleControls').click();
});
for (const [id, action] of [['floatWindow', 'float'], ['restoreWindow', 'restore'], ['minimizeWindow', 'minimize'], ['closeWindow', 'close']]) $(id).onclick = () => send('window', { action });
$('dragHandle').onpointerdown = event => { if (event.button === 0) send('window', { action: 'drag' }); };
const resizeGrip = $('resizeGrip');
function sendResize(phase, dx = 0, dy = 0) { send('window', { action: 'resize', phase, dx, dy }); }
resizeGrip.addEventListener('pointerdown', event => {
  if (!event.isPrimary || event.button !== 0 || resizePointer) return;
  resizeGrip.setPointerCapture(event.pointerId);
  resizePointer = { id: event.pointerId, x: event.screenX, y: event.screenY, dx: 0, dy: 0 };
  sendResize('start');
  scheduleControlsHide();
});
function moveResize(event) {
  if (resizePointer?.id !== event.pointerId) return;
  const dx = Math.round(event.screenX - resizePointer.x), dy = Math.round(event.screenY - resizePointer.y);
  if (dx === resizePointer.dx && dy === resizePointer.dy) return;
  Object.assign(resizePointer, { dx, dy });
  sendResize('move', dx, dy);
}
function finishResize() {
  if (!resizePointer) return;
  const { id, dx, dy } = resizePointer;
  resizePointer = null;
  sendResize('end', dx, dy);
  if (resizeGrip.hasPointerCapture(id)) resizeGrip.releasePointerCapture(id);
  scheduleControlsHide();
}
resizeGrip.addEventListener('pointermove', moveResize);
resizeGrip.addEventListener('pointerup', event => {
  if (resizePointer?.id !== event.pointerId) return;
  moveResize(event);
  finishResize();
});
for (const type of ['pointercancel', 'lostpointercapture']) resizeGrip.addEventListener(type, event => {
  if (resizePointer?.id === event.pointerId) finishResize();
});
const resizeSteps = { ArrowLeft: [-16, 0], ArrowRight: [16, 0], ArrowUp: [0, -16], ArrowDown: [0, 16] };
resizeGrip.addEventListener('keydown', event => {
  if (resizePointer || event.altKey || event.ctrlKey || event.metaKey || !Object.hasOwn(resizeSteps, event.key)) return;
  event.preventDefault();
  sendResize('step', ...resizeSteps[event.key]);
});
document.addEventListener('keydown', event => {
  if (event.key !== 'Escape' || event.defaultPrevented) return;
  if (!$('sourcePanel').hidden) closePanel('source', true);
  else if (!$('morePanel').hidden) closePanel('more', true);
  else if (document.body.classList.contains('floating')) send('window', { action: 'minimize' });
});
function dismissPanels(event) {
  if (isPictureTarget(event.target)) return;
  if (!event.target.closest('#sourcePanel, #sourceButton, #chooseCamera, #choosePhone')) closePanel('source');
  if (!$('morePanel').contains(event.target) && !$('moreButton').contains(event.target)) closePanel('more');
}
document.addEventListener('pointerdown', dismissPanels);
document.addEventListener('focusin', dismissPanels);
document.addEventListener('focusin', scheduleControlsHide);
document.addEventListener('focusout', () => queueMicrotask(scheduleControlsHide));
for (const section of document.querySelectorAll('.topbar, #toolbar')) {
  section.addEventListener('pointermove', scheduleControlsHide, { passive: true });
}
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) visibleSince = performance.now();
});
const frameTimer = setInterval(() => {
  // A minimized WebView can stop presenting frames while the camera is still live.
  if (!stream || document.hidden) return;
  if (!video.requestVideoFrameCallback) {
    const count = video.getVideoPlaybackQuality?.().totalVideoFrames || 0;
    if (count > previousFrames) { lastFrameAt = performance.now(); if (!framesReady) { framesReady = true; status('正在展示', 'routine'); render(); } }
    previousFrames = count;
  }
  if (framesReady && performance.now() - Math.max(lastFrameAt, visibleSince) > 2000) {
    framesReady = false;
    if (!pausedFrame) invalidate('超过两秒未收到新画面');
    render(); status('画面已中断，等待摄像头恢复。', 'error');
  }
}, 300);
const configTimer = setInterval(() => { if (selected === 'phone') refreshConfig(); }, 2000);
window.booth = {
  ready: false, freezeFrame,
  resumeReview(payload) { review.hostResume(payload); pausedFrame = null; render(); showCleanPicture(); return {}; },
  setReviewState(payload) { review.update(payload); return {}; }, stop,
  cameraAccess({ id, released, error, capture }) {
    const failure = typeof error === 'string' && error ? new Error(error) : null;
    if (localCameraAccess?.id === id) finishLocalCameraAccess({ released, capture }, failure);
    else if (failure && hostedCamera?.id === id) failHostedCamera(hostedCamera, failure.message);
    return {};
  },
  cameraDevices(payload) { finishHostedDeviceList(payload); return {}; },
  releaseLocalCamera({ label }) {
    const track = selected === 'local' && stream?.getVideoTracks().find(item => item.readyState === 'live');
    const activeLabel = (hostedCamera?.label || track?.label)?.trim().toLowerCase();
    if (!track || (activeLabel && label && activeLabel !== label.toLowerCase())) return { released: false };
    stop();
    status('已为纸卡收答释放本机摄像头。');
    return { released: true };
  },
  setFloating(value) {
    if (typeof value !== 'boolean') throw new Error('窗口状态无效。');
    document.body.classList.toggle('floating', value); $('floatWindow').hidden = value; $('restoreWindow').hidden = !value;
    $('resizeGrip').hidden = $('toggleReview').hidden = !value;
    setControlsCollapsed(false);
    if (!value) { finishResize(); setReviewCollapsed(false); }
    const minimize = value ? '收起展台' : '最小化';
    $('minimizeWindow').title = minimize;
    $('minimizeWindow').setAttribute('aria-label', minimize);
    closePanel('source'); closePanel('more'); orientation.refresh(); render();
    if (value && !$('empty').hidden && !$('startCamera').disabled) $('startCamera').focus();
    else if (value && canHideControls()) showCleanPicture();
    else $(value ? 'restoreWindow' : 'floatWindow').focus();
    return {};
  },
  setNativeStatus(message) {
    if (typeof message !== 'string') throw new Error('窗口状态文字无效。');
    status(message, /失败|错误|无法/.test(message) ? 'error' : '');
    phonePreparing = /正在准备/.test(message);
    phonePreparationError = /失败|错误|无法/.test(message) ? message : '';
    if (selected === 'phone') renderPhoneConfig(config || {});
    if (!phonePreparing && selected === 'phone') { $('preparePhone').disabled = false; refreshConfig(); }
    return {};
  }
};
window.addEventListener('pagehide', () => {
  disposed = true;
  preparedHostedPeer?.close();
  finishResize(); stop(); clearInterval(frameTimer); clearInterval(configTimer); orientation.dispose(); reviewObserver.disconnect();
  clearTimeout(controlsTimer);
});
navigator.mediaDevices?.addEventListener?.('devicechange', () => {
  if (!window.nativeBooth?.hostCamera) listDevices();
});
if (window.nativeBooth?.floating) window.booth.setFloating(true);
refreshConfig();
if (window.nativeBooth?.hostCamera) setTimeout(() => {
  if (disposed || hostedCamera) return;
  // Initialize the browser's WebRTC engine during placement. SDP and capture wait for Start.
  try { preparedHostedPeer = new RTCPeerConnection(); } catch { /* Allow the manual start path to report the error. */ }
}, 0);
