import { mediaChannel, snapshot } from './booth-media.js';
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
const storageKey = 'booth-control:' + query.get('room');
let controllerToken = '', approved = false, board = null, command = null, upload = null;
let thumbUrl = '', questionUrl = '', question = null, picture = null, crop = null, anchor = null;
let previewOnly = false, iceRefreshTimer, stoppedManually = false;
try { controllerToken = sessionStorage.getItem(storageKey) || ''; } catch { /* In-memory authorization works too. */ }
const held = () => board?.phase === 'frozen';
const canListen = () => board ? ['live', 'frozen'].includes(board.phase) && !board.review : live;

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
  $('phoneSheet').hidden = !config || fatal || (config.requireApproval && !approved);
  $('phoneEmpty').hidden = !!stream;
  $('phoneOnBoard').hidden = !stream || !live;
  $('phoneOnBoard').textContent = microphone ? '白板展示中 · 手机收音中（不外放）' : '白板展示中 · 仅画面静音';
  $('phoneAudio').hidden = !stream;
  $('phoneAudio').disabled = !microphone && (!canListen() || !!microphoneRequest || !!command);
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
  if (config?.requireApproval) renderBoard();
}
let expandedTopics = false, topicGeneration;
function renderTopics() {
  const feedback = board?.review;
  const points = Array.isArray(feedback?.points) ? feedback.points : [];
  const toggle = $('mobileTopicsToggle');
  if (feedback?.state !== 'complete' || topicGeneration !== board?.generation || points.length <= 3) expandedTopics = false;
  topicGeneration = board?.generation;
  const shown = expandedTopics || !toggle ? points : points.slice(0, 3);
  $('mobileTopics').textContent = [feedback?.label, ...shown].filter(Boolean).join(' · ');
  if (!toggle) return;
  toggle.hidden = points.length <= 3 || feedback?.state !== 'complete';
  if (toggle.hidden) return;
  toggle.textContent = expandedTopics ? '收起知识点' : `+${points.length - 3}`;
  toggle.setAttribute('aria-expanded', String(expandedTopics));
  toggle.setAttribute('aria-label', expandedTopics ? '收起更多知识点' : `展开其余 ${points.length - 3} 个知识点`);
}
$('mobileTopicsToggle')?.addEventListener('click', () => {
  expandedTopics = !expandedTopics;
  renderTopics();
});
function renderBoard() {
  const active = !!(stream && ready && board && approved && !fatal);
  const preparing = !board || board.phase === 'preview_ready';
  const waiting = board && ['resuming', 'starting'].includes(board.phase);
  const locked = held() || board?.phase === 'resuming';
  $('mobileActions').hidden = !active;
  $('displayAction').disabled = !!command || waiting || !active;
  $('displayAction').setAttribute('aria-busy', String(!!command || !!waiting));
  $('displayAction').textContent = waiting ? '正在连接…' : preparing ? '开始展示' : locked ? '继续展示' : '定格';
  $('mobileReview').hidden = !board?.managed || preparing || waiting || !!(board.review && board.review.state !== 'error');
  $('mobileReview').disabled = !!command;
  $('mobileReview').textContent = board?.review?.state === 'error' ? '重试点评' : 'AI 点评';
  $('phoneAudio').hidden = !active || !board.managed || !canListen();
  $('phoneAudio').textContent = microphone ? '结束收音' : '听讲题';
  if (microphone) $('phoneAudioStatus').textContent = board?.audio?.status === 'recording' ? '正在收音 · 白板不外放' : board?.audio?.notice || '正在连接收音…';
  $('phoneOnBoard').hidden = !active;
  $('phoneOnBoard').toggleAttribute('data-held', locked);
  $('phoneOnBoard').textContent = locked ? '大屏已定格原作业' : preparing ? '仅自己可见' : waiting ? '等待大屏确认' : '白板展示中';
  $('frozenThumb').hidden = !locked || !thumbUrl;
  const feedback = board?.review;
  $('mobileFeedback').hidden = !feedback;
  $('mobileVerdict').textContent = feedback?.title || (feedback?.state === 'error' ? '点评未完成' : 'AI 点评');
  $('mobileText').textContent = feedback?.message || (feedback ? '正在准备点评…' : '');
  renderTopics();
  const dismiss = $('dismissReview'), complete = feedback?.state === 'complete';
  const collapsed = complete && feedback.collapsed === true;
  if (collapsed && $('mobileDetails').contains(document.activeElement)) dismiss.focus({ preventScroll: true });
  $('mobileDetails').hidden = collapsed;
  dismiss.hidden = !complete && !['preparing', 'analysing', 'awaiting_selection'].includes(feedback?.state);
  dismiss.disabled = !!command || !!waiting;
  dismiss.textContent = complete ? (collapsed ? '展开点评' : '收起点评') : '取消点评';
  if (complete) {
    dismiss.setAttribute('aria-controls', 'mobileDetails');
    dismiss.setAttribute('aria-expanded', String(!collapsed));
  } else {
    dismiss.removeAttribute('aria-controls'); dismiss.removeAttribute('aria-expanded');
  }
  $('selectQuestion').hidden = !questionUrl || question?.reviewId !== feedback?.reviewId;
  if (feedback?.state === 'awaiting_selection' && !questionUrl) $('mobileText').textContent = '请在白板上框选本题。';
  if (active && !waiting) connection(locked ? '大屏已定格' : preparing ? '取景准备' : '正在展示', locked || !preparing ? 'live' : 'connected');
}
function clearPictures(all = true) {
  if (all && thumbUrl) { URL.revokeObjectURL(thumbUrl); thumbUrl = ''; $('thumbImage').removeAttribute('src'); }
  if (questionUrl) URL.revokeObjectURL(questionUrl);
  questionUrl = ''; question = null;
  if (all || crop) closePicture();
}
function receivePicture(header, blob) {
  if (!approved || !ready || !held() || header.workItemId !== board.workItemId) return;
  if (header.kind === 'freeze_thumb') {
    if (thumbUrl) URL.revokeObjectURL(thumbUrl);
    thumbUrl = URL.createObjectURL(blob); $('thumbImage').src = thumbUrl;
  } else if (board.review?.state === 'awaiting_selection' && board.review.reviewId && header.reviewId === board.review.reviewId &&
      [header.width, header.height].every(n => Number.isInteger(n) && n > 0 && n <= 1920)) {
    clearPictures(false);
    questionUrl = URL.createObjectURL(blob); question = header;
  }
  renderBoard();
}
function sendControl(action, payload) {
  if (!approved || !ready || !board || command || !signal?.connected) return false;
  const cmdId = crypto.randomUUID?.() || Array.from(crypto.getRandomValues(new Uint32Array(4))).join('-');
  const workItemId = board.workItemId;
  const photo = action === 'freeze' ? snapshot(video, 'freeze_hq_frame').catch(() => null) : null;
  if (!signal.send('control_cmd', { cmdId, action, workItemId, baseStateVersion: board.stateVersion, payload })) return false;
  command = { cmdId, action, timer: setTimeout(() => {
    command = null;
    if (action === 'audio_start') stopMicrophone(false);
    status('未收到白板确认，请重试。', true); render();
  }, 6000) };
  if (photo) void photo.then(blob => upload?.({ kind: 'freeze_hq_frame', workItemId, cmdId }, blob,
    () => approved && board?.workItemId === workItemId));
  render(); return true;
}
function acceptBoard(value) {
  if (!approved || !Number.isSafeInteger(value?.stateVersion) || !Number.isSafeInteger(value.workItemId) ||
      !['preview_ready', 'starting', 'live', 'frozen', 'resuming'].includes(value.phase) || value.stateVersion < (board?.stateVersion ?? 0)) return;
  const old = board; board = value;
  if ((!held() && board.phase !== 'resuming') || old?.workItemId !== board.workItemId) clearPictures();
  else if (board.review?.reviewId !== question?.reviewId) clearPictures(false);
  if (board.review || board.phase === 'resuming' || old?.workItemId !== board.workItemId ||
      (!board.audio?.enabled && command?.action !== 'audio_start')) stopMicrophone(false);
  const changed = old?.phase !== board.phase;
  previewOnly = board.phase === 'preview_ready';
  if (held() && changed) {
    if (old?.phase === 'live' && board.hqId && board.hqId !== command?.cmdId && stream && upload) {
      const { workItemId, hqId: cmdId } = board;
      void snapshot(video, 'freeze_hq_frame').then(blob => upload?.({ kind: 'freeze_hq_frame', workItemId, cmdId }, blob,
        () => approved && held() && board?.workItemId === workItemId && board.hqId === cmdId)).catch(() => {});
    }
    if (media?.peer) void media.suspendVideo();
    if (old?.phase === 'live') navigator.vibrate?.(25);
    status('可移动手机，白板画面不变。');
  } else if (changed && (board.phase === 'starting' || board.phase === 'resuming') && stream) {
    void offer();
  } else if (changed && board.phase === 'live') status('');
  if (previewOnly && changed && old && media.peer) media.close();
  if (previewOnly && stream) status('对准作业后点「开始展示」。');
  render();
}
const canvas = $('questionCanvas');
function drawQuestion() {
  const ctx = canvas.getContext('2d');
  ctx.drawImage(picture, 0, 0, canvas.width, canvas.height);
  if (!crop) return;
  const { x, y, width, height } = crop;
  ctx.fillStyle = 'rgba(10, 35, 60, .36)';
  ctx.beginPath(); ctx.rect(0, 0, canvas.width, canvas.height); ctx.rect(x, y, width, height); ctx.fill('evenodd');
  ctx.strokeStyle = '#0876de'; ctx.lineWidth = Math.max(3, canvas.width / 160); ctx.strokeRect(x, y, width, height);
}
async function openPicture(select) {
  const url = select ? questionUrl : thumbUrl;
  if (!url) return;
  const image = new Image(); image.src = url;
  try { await image.decode(); } catch { return; }
  if (url !== (select ? questionUrl : thumbUrl)) return;
  picture = image;
  canvas.width = select ? question.width : image.naturalWidth;
  canvas.height = select ? question.height : image.naturalHeight;
  crop = select ? { x: 0, y: 0, width: canvas.width, height: canvas.height } : null;
  $('pictureTitle').textContent = select ? '拖动框选本题' : '大屏已定格';
  $('submitQuestion').hidden = !select;
  drawQuestion(); $('pictureDialog').showModal(); canvas.focus();
}
function closePicture() {
  picture = crop = anchor = null; canvas.width = canvas.height = 1;
  if ($('pictureDialog').open) $('pictureDialog').close();
}
function point(e) {
  const r = canvas.getBoundingClientRect();
  return { x: Math.max(0, Math.min(canvas.width - 1, Math.floor((e.clientX - r.left) * canvas.width / r.width))),
    y: Math.max(0, Math.min(canvas.height - 1, Math.floor((e.clientY - r.top) * canvas.height / r.height))) };
}
canvas.onpointerdown = e => { if (crop && e.isPrimary) { anchor = point(e); canvas.setPointerCapture(e.pointerId); } };
canvas.onpointermove = e => {
  if (!anchor || !e.isPrimary) return;
  const end = point(e);
  crop = { x: Math.min(anchor.x, end.x), y: Math.min(anchor.y, end.y), width: Math.abs(anchor.x - end.x) + 1, height: Math.abs(anchor.y - end.y) + 1 };
  drawQuestion();
};
canvas.onpointerup = canvas.onpointercancel = () => { anchor = null; };
canvas.onkeydown = e => {
  if (!crop || !['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(e.key)) return;
  e.preventDefault();
  const horizontal = ['ArrowLeft', 'ArrowRight'].includes(e.key), pos = horizontal ? 'x' : 'y', size = horizontal ? 'width' : 'height';
  const key = e.shiftKey ? size : pos, max = canvas[size] - crop[e.shiftKey ? pos : size];
  crop[key] = Math.min(max, Math.max(e.shiftKey ? 1 : 0, crop[key] + (['ArrowLeft', 'ArrowUp'].includes(e.key) ? -8 : 8)));
  drawQuestion();
};
$('closePicture').onclick = $('pictureDialog').oncancel = closePicture;
$('submitQuestion').onclick = () => { if (crop && question && sendControl('select_question', { ...crop, reviewId: question.reviewId })) closePicture(); };
$('selectQuestion').onclick = () => openPicture(true);
$('frozenThumb').onclick = () => openPicture(false);
$('dismissReview').onclick = () => {
  const feedback = board?.review;
  if (feedback?.state === 'complete') sendControl('review_collapse', { collapsed: !feedback.collapsed });
  else if (['preparing', 'analysing', 'awaiting_selection'].includes(feedback?.state)) sendControl('review_cancel');
};
$('displayAction').onclick = () => sendControl(held() ? 'resume_live' : board.phase === 'live' ? 'freeze' : 'start_display');
$('mobileReview').onclick = () => sendControl(board.review?.state === 'error' ? 'review_retry' : 'review_start');

function release(retryPending = false) {
  ++epoch;
  // A manual permission prompt may never settle. The epoch owns its late result,
  // not the controls for the next camera attempt.
  if (retryPending) busy = false;
  if (autoAttempt) {
    clearTimeout(autoAttempt.timer);
    if (retryPending) autoAttempt = null;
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
function stopMicrophone(notify = true) {
  const pendingTrack = microphoneRequest?.track;
  microphoneRequest = null;
  $('phoneAudioStatus').textContent = '';
  pendingTrack?.stop();
  if (microphone || pendingTrack) void media.replacePhoneAudio(null);
  if (!microphone) return;
  microphone.stop();
  microphone = null;
  if (config?.requireApproval) { if (notify) sendControl('audio_stop'); }
  else signal?.send('state', { stage: 'phone-audio', enabled: false });
}
async function toggleMicrophone() {
  if (microphone) { stopMicrophone(); render(); return; }
  if (!allowed() || !canListen() || !stream || microphoneRequest) return;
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
    if (config.requireApproval) {
      if (!canListen() || !sendControl('audio_start')) stopMicrophone(false);
    } else signal.send('state', { stage: 'phone-audio', enabled: true });
  } catch {
    if (microphoneRequest === request) $('phoneAudioStatus').textContent = '手机未能开启收音，画面继续展示。';
  } finally {
    if (track !== microphone) track?.stop();
    if (microphoneRequest === request) { microphoneRequest = null; render(); }
  }
}
function report(message, stage) { if (signal) signal.send('state', { stage, streaming: !!stream, message }); }
function allowed() {
  return (!config?.requireApproval || approved) && wanted && viewer && ready && signal?.connected && !foregroundResume && !cameraInterrupted && !document.hidden && !fatal;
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
  if (config.requireApproval && (!board || previewOnly)) { status('对准作业后点「开始展示」。'); return; }
  const suspended = held();
  if (suspended && media.peer && media.peer.connectionState === 'connected') return;
  if (negotiating) { offerAgain = true; return; }
  const operation = negotiating = {};
  live = false; mediaFailed = false; lowSourceSamples = 0;
  bandwidthRecovery.interrupt();
  connection(retry ? '正在重连画面…' : '正在连接电脑画面…');
  status(retry ? '正在重新连接，请保持此页打开。' : '正在把手机画面传到电脑…');
  report('正在连接手机画面…', 'connecting');
  render();
  try { await media.offer(stream, { force: !!retry, automatic: retry === 'automatic', waitForFrame: frameAck,
    watchBandwidth: !suspended && canRecoverBandwidth, phoneAudio: phoneAudioSupported, suspended, resumeId: board?.resumeId }); }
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
    const reused = previous && (held() || previewOnly || await media.replaceVideoTrack(track));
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
    if (reused && (held() || previewOnly)) { status(held() ? '大屏仍显示原作业。' : '对准作业后点「开始展示」。'); }
    else if (reused) {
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
  if (held()) return;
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
  if (held()) return;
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
  ready = false; clearPictures(false); release(); status(message); render();
}
async function readPairing() {
  const timeout = 5000;
  if (typeof AbortSignal.timeout === 'function') {
    return readJson(approved ? phoneApi + '&resume=1' : phoneApi, { cache: 'no-store', signal: AbortSignal.timeout(timeout) });
  }
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeout);
  try {
    return await readJson(approved ? phoneApi + '&resume=1' : phoneApi, { cache: 'no-store', signal: controller.signal });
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
    config = next; fatal = false; autoStart = !config.requireApproval && !!config.online;
    phoneNotice(''); reportPhoneStep('phone-opened');
    signal = new Signal(config, 'sender', {
      open() {
        connection('等待电脑连接', 'waiting');
        if (config.requireApproval) { signal.send('auth_request', { controllerToken }); return; }
        reportOrientation();
      },
      async message(message) {
        if (message.type === 'auth_pending') {
          connection('等待白板允许', 'waiting'); phoneNotice(`核对码 ${message.payload.code} · 请在白板上点「允许本次控制」`); return;
        }
        if (message.type === 'auth_busy') { phoneNotice('当前白板已有老师连接。'); return; }
        if (message.type === 'auth_granted') {
          controllerToken = message.payload.controllerToken;
          try { sessionStorage.setItem(storageKey, controllerToken); } catch { /* Same-page reconnect still works. */ }
          config.iceServers = message.payload.iceServers || [];
          clearInterval(iceRefreshTimer);
          if (config.online) iceRefreshTimer = setInterval(() => signal.send('ice_refresh'), 3600000);
          approved = true; autoStart = !wanted && !stoppedManually; phoneNotice(''); render(); return;
        }
        if (message.type === 'ice_update') { config.iceServers = message.payload; return; }
        if (message.type === 'board_state') { acceptBoard(message.payload); return; }
        if (message.type === 'cmd_ack') {
          if (!command || command.cmdId !== message.payload?.cmdId) return;
          const action = command.action;
          clearTimeout(command.timer); command = null;
          if (!message.payload.ok) {
            if (action === 'audio_start') stopMicrophone(false);
            status('白板状态已变化，请再点一次。', true);
          }
          render(); return;
        }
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
      lost() { clearTimeout(command?.timer); command = null; viewer = false; connection('正在重新连接'); pause(true, config.online ? '连接中断，正在自动重连。请保持手机和电脑可以上网。' : '连接中断，正在自动重连。请检查 Wi-Fi 或热点。'); },
      validate: readPairing,
      error(error) {
        if (error.status === 401 || /配对已经失效/.test(error.message)) { endPair('配对已失效'); return; }
        if (stream) mediaUnavailable();
        else status(error.message, true);
      },
      replaced(code) {
        if (code !== 4001) { try { sessionStorage.removeItem(storageKey); } catch { /* no storage */ } }
        endPair(code === 4004 ? '本次授权已结束' : code === 4003 ? '未获控制授权' : '此连接已结束');
        if (code === 4003) phoneNotice('白板已有老师连接或未批准本次控制。');
      }
    });
    media = new MediaPeer(config, signal, {
      channel: config.requireApproval ? (channel, peer) => {
        upload = mediaChannel(channel, true, () => media.peer === peer && approved && !disposed, receivePicture);
      } : null,
      state(state) {
        if (recoveringBandwidth || !live || !['failed', 'disconnected'].includes(state)) return;
        bandwidthRecovery.interrupt();
        live = false; lowSourceSamples = 0;
        connection('正在恢复画面…');
        status('正在恢复视频，请保持此页打开。');
        render();
      },
      live() {
        if (held()) { live = true; status('大屏仍显示原作业。'); render(); return; }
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
  clearInterval(iceRefreshTimer);
  clearTimeout(command?.timer); command = board = null; approved = false; clearPictures();
  fatal = true; autoStart = false; wanted = false; viewer = false; ready = false;
  stopCertificateMaintenance(); release();
  connection(message, 'error'); invalidPair();
}
$('startPhone').onclick = async () => {
  if (!config || fatal || busy && !autoAttempt?.showButton || stream) return;
  if (autoAttempt) release(true);
  stoppedManually = false; autoStart = false;
  cameraInterrupted = false; cameraRecoveries = 0; lastCameraRecoveryAt = -Infinity;
  bandwidthRecovery = new RelayBandwidthRecovery();
  wanted = true; render();
  if (!viewer) { status(config.online ? '等待电脑连接。请在电脑端保持视频展台打开。' : '等待电脑连接。请让手机与电脑连接同一 Wi-Fi。'); return; }
  // Explicitly starting after a desktop stop reselects the phone source.
  if (!ready) signal.send('state', { streaming: false, requestStart: true, message: '手机请求开始展示。' });
  else await resume();
};
$('stopPhone').onclick = () => {
  // Closing a local camera must never depend on a round trip to the board.
  stoppedManually = true; autoStart = wanted = cameraInterrupted = false;
  clearTimeout(command?.timer); command = null;
  if (approved && board) sendControl('stop_display');
  release(true);
  if (viewer) connection('电脑已连接', 'connected');
  reportPhoneStep('stopped'); status('画面已停止，摄像头已释放。');
  report('手机已停止展示，点手机上的「开启摄像头」可重新连接。', 'stopped');
};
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
window.addEventListener('pagehide', () => { disposed = true; clearInterval(iceRefreshTimer); clearPictures(); certificateUnavailable = true; stopCertificateMaintenance(); orientation.dispose(); wanted = false; release(); report('手机页面已关闭。', 'stopped'); if (signal) signal.stop(); });
window.phoneBooth = { diagnostics() { return { wanted, viewer, ready, busy: !!busy, fatal, live: !!stream, facing, width: video.videoWidth, height: video.videoHeight, orientation: { ...orientation.state }, display: orientation.dimensions(), recoveries: bandwidthRecovery.recoveries, bandwidthRecoveryFused: bandwidthRecovery.fused }; } };
connect();
