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
const earlyPictures = new Map();
let boardHQ = null, withdrawnReviewId = null;
let thumbUrl = '', questionUrl = '', question = null, picture = null, crop = null, anchor = null;
let pictureMode = '', pictureOrigin = null, focusDrag = null, pendingFocus = null;
let previewOnly = false, iceRefreshTimer, stoppedManually = false, waitingForPreview = false, stopRequest = null;
try { controllerToken = sessionStorage.getItem(storageKey) || ''; } catch { /* In-memory authorization works too. */ }
const held = () => board?.phase === 'frozen';
const canListen = () => board ? ['live', 'frozen'].includes(board.phase) && !board.review : live;
const boardActive = () => !!(stream && board && approved && ready && signal?.connected && !fatal && !disposed && !document.hidden);
const hasTools = () => boardActive() && board.boothTools === 1 && board.managed === true;
const canFocus = () => hasTools() && board.canFocus === true && canListen() && !busy && !mediaFailed;
const pending = () => !!command || !!pendingFocus;
const reviewBusy = () => ['preparing', 'analysing', 'awaiting_selection', 'analysing_selection'].includes(board?.review?.state);
const canShareQuestion = () => boardActive() && board.managed === true &&
  (board.allowPhoneQuestion === undefined || board.allowPhoneQuestion === true);
const invited = header => canShareQuestion() && held() && board.review?.state === 'awaiting_selection' &&
  !!header?.reviewId && header.reviewId === board.review.reviewId && header.workItemId === board.workItemId;
const canSelectQuestion = () => !!questionUrl && invited(question);
function selectedFocus() {
  const rect = hasTools() && held() && board.focus;
  if (!rect) return null;
  const { x, y, width, height } = rect;
  return [x, y, width, height].every(Number.isInteger) && x >= 0 && y >= 0 && width > 0 && height > 0 &&
    x + width <= 10000 && y + height <= 10000 ? rect : null;
}

const orientation = new VideoOrientation(video, (state, changed) => {
  renderOrientationControls(state, !!stream && !busy && !fatal);
  if (changed) {
    if (focusDrag || pendingFocus) { cancelFocus(); render(); }
    reportOrientation();
  }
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
  $('phoneAudio').disabled = !microphone && (!canListen() || !!microphoneRequest || pending());
  $('phoneAudio').setAttribute('aria-pressed', String(!!microphone));
  const micLabel = config?.requireApproval ? (microphone ? '结束收音' : '听讲题') : '手机收音';
  $('phoneAudio').title = micLabel;
  $('phoneAudio').setAttribute('aria-label', micLabel);
  if (microphone) {
    const notice = board?.audio?.status === 'recording' ? '正在收音，白板不外放。' : board?.audio?.notice ||
      (board ? '正在连接收音…' : '正在收音，白板不外放。');
    $('phoneAudioStatus').textContent = notice + ' 可以说「班班，请重点看第二步」。';
  }
  $('phoneMore').hidden = !stream;
  if (!stream) showTools(false);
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
function showTools(open) {
  $('phoneMore').setAttribute('aria-expanded', String(open));
  $('phoneTools').hidden = !open;
}
$('phoneMore').onclick = () => showTools($('phoneTools').hidden);
document.addEventListener('keydown', e => {
  if (e.key !== 'Escape' || $('pictureDialog').open) return;
  if (focusDrag || pendingFocus) { cancelFocus(); render(); }
  else if (!$('phoneTools').hidden) { showTools(false); $('phoneMore').focus(); }
});

let expandedTopics = false, topicGeneration;
function renderTopics() {
  const feedback = boardActive() ? board.review : null;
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
  const active = boardActive();
  const preparing = !board || board.phase === 'preview_ready';
  const waiting = board && ['resuming', 'starting'].includes(board.phase);
  const locked = held() || board?.phase === 'resuming';
  const feedback = active ? board.review : null;
  const complete = feedback?.state === 'complete', collapsed = complete && feedback.collapsed === true;
  const reviewing = reviewBusy(), retry = feedback?.state === 'error';
  const disabled = pending() || !!waiting || !active || !!busy;
  const retake = complete && !collapsed && (typeof feedback.retake === 'boolean' ? feedback.retake :
    feedback.verdict === 'uncertain' && !feedback.points?.length);
  const display = $('displayAction'), review = $('mobileReview'), dismiss = $('dismissReview');
  $('mobileActions').hidden = !active || mediaFailed;
  display.hidden = reviewing;
  display.textContent = waiting ? '正在连接…' : preparing ? '开始展示' : retake ? '重新拍摄' : locked ? '继续展示' : '定格';
  review.hidden = !active || !board.managed || preparing || !!waiting || !!feedback && !retry;
  review.textContent = retry ? '重试点评' : 'AI 点评';
  dismiss.hidden = !complete && !reviewing;
  dismiss.textContent = complete ? (collapsed ? '展开点评' : '收起点评') : '取消点评';
  const primary = reviewing ? dismiss : review.hidden ? display : review;
  for (const control of [display, review, dismiss]) {
    control.disabled = disabled;
    control.classList.toggle('primary', control === primary);
    control.classList.toggle('secondary', control !== primary);
    control.setAttribute('aria-busy', String(pending() || !!waiting));
  }
  $('phoneAudio').hidden = !active || !board.managed || !canListen() || !phoneAudioSupported;
  $('phoneOnBoard').hidden = !active;
  $('phoneOnBoard').toggleAttribute('data-held', locked);
  $('phoneOnBoard').textContent = locked ? '大屏已定格原作业' : preparing ? '仅自己可见' : waiting ? '等待大屏确认' : '白板展示中';
  $('frozenThumb').hidden = !active || !locked || !thumbUrl;
  if (collapsed && $('mobileDetails').contains(document.activeElement)) dismiss.focus({ preventScroll: true });
  $('mobileFeedback').hidden = !feedback || collapsed;
  $('mobileDetails').hidden = collapsed;
  const heading = hasTools() && board.comparing === true ? '对比点评' : 'AI 点评';
  $('mobileVerdict').textContent = !feedback || collapsed ? '' : feedback.title || (retry ? '点评未完成' : heading);
  $('mobileText').textContent = !feedback || collapsed ? '' : feedback.message || (reviewing ? '正在准备点评…' : '');
  renderTopics();
  if (complete) {
    dismiss.setAttribute('aria-controls', 'mobileDetails');
    dismiss.setAttribute('aria-expanded', String(!collapsed));
  } else {
    dismiss.removeAttribute('aria-controls'); dismiss.removeAttribute('aria-expanded');
  }
  $('selectQuestion').hidden = !canSelectQuestion();
  $('selectQuestion').disabled = disabled;
  if (feedback?.state === 'awaiting_selection') $('mobileText').textContent = canSelectQuestion() ?
    '请框选本次课件题目。' : '请在白板上框选本题。';
  renderTools(disabled);
  if (active && !waiting && !mediaFailed) connection(locked ? '大屏已定格' : preparing ? '取景准备' : '正在展示', locked || !preparing ? 'live' : 'connected');
}
function renderTools(disabled) {
  const tools = hasTools(), selectable = canFocus(), focus = selectedFocus();
  const heldImage = held() && !!thumbUrl;
  video.parentElement.toggleAttribute('data-selectable', selectable && !held() && !disabled);
  $('frozenThumb').toggleAttribute('data-selectable', selectable && heldImage && !disabled);
  $('frozenThumb').setAttribute('aria-label', selectable && heldImage ? '放大并框选定格作业' : '放大查看大屏定格画面');
  $('focusStatus').hidden = !focus && !selectable;
  $('focusHint').textContent = pendingFocus ? '正在核对定格画面…' : focus ? '只评框内，参考全图。' :
    !held() ? '长按画面拖动框选作业。' : heldImage ? '点开定格图框选作业，点评时会参考整张图。' : '等待定格图，也可在白板上框选。';
  $('clearFocus').hidden = !focus || !selectable;
  $('clearFocus').disabled = disabled;
  $('chooseFocus').hidden = !selectable;
  $('chooseFocus').disabled = disabled || held() && !heldImage;
  $('phonePpt').hidden = !tools || board.canPpt !== true || board.review?.state !== 'complete' || !held();
  $('exitReview').hidden = !tools || board.canDismiss !== true || !held() || !['complete', 'error'].includes(board.review?.state);
  $('exitReview').disabled = $('phonePpt').disabled = disabled;
  $('reviewTools').hidden = $('chooseFocus').hidden && $('phonePpt').hidden && $('exitReview').hidden;
  const count = board?.sampleCount;
  const samples = tools && Number.isInteger(count) && count >= 0 && count <= 3 &&
    (canListen() || held() && board.review?.state === 'complete');
  $('phoneSamples').hidden = !samples;
  $('sampleCount').textContent = samples ? count + ' / 3' : '';
  $('sampleSave').disabled = !samples || disabled || board.canSave !== true || count === 3;
  $('sampleCompare').disabled = !samples || disabled || board.canCompare !== true || !count;
  $('sampleClear').disabled = !samples || disabled || !count;
  renderThumbFocus();
}
for (const [id, action] of Object.entries({ sampleSave: 'sample_save', sampleClear: 'samples_clear',
  sampleCompare: 'samples_compare', exitReview: 'review_dismiss', phonePpt: 'review_ppt' })) {
  $(id).onclick = () => {
    if (hasTools() && !$(id).disabled && !$(id).closest('[hidden]')) sendControl(action);
  };
}
function discardEarly(kind) {
  clearTimeout(earlyPictures.get(kind)?.timer);
  earlyPictures.delete(kind);
}
function clearEarlyPictures() {
  for (const kind of earlyPictures.keys()) discardEarly(kind);
}
function clearPictures(all = true) {
  if (all) { clearEarlyPictures(); cancelBoardHQ(); withdrawnReviewId = null; }
  if (all && thumbUrl) { URL.revokeObjectURL(thumbUrl); thumbUrl = ''; $('thumbImage').removeAttribute('src'); }
  if (questionUrl) URL.revokeObjectURL(questionUrl);
  questionUrl = ''; question = null;
  if (all || pictureMode === 'question') closePicture();
}
function currentPicture(header) {
  return boardActive() && header.workItemId === board.workItemId && ['live', 'frozen'].includes(board.phase);
}
function canReceiveQuestion(header) {
  if (!canShareQuestion()) return false;
  if (board.review?.reviewId) return invited(header);
  // Without a separate grant flag, a late packet for a withdrawn ID must
  // wait for a fresh invitation and a new copy, even if that ID is reused.
  return board.allowPhoneQuestion === true || header.reviewId !== withdrawnReviewId;
}
function receivePicture(header, blob) {
  if (!currentPicture(header)) return;
  const slide = header.kind === 'question_preview';
  if (slide && (!canReceiveQuestion(header) || typeof header.reviewId !== 'string' || !header.reviewId ||
      ![header.width, header.height].every(n => Number.isInteger(n) && n > 0 && n <= 1920))) return;
  discardEarly(header.kind);
  if (!held() || slide && !invited(header)) {
    // A board action needs no phone command. A JPEG may beat the state or the
    // invitation. Keep one per kind briefly, without decoding or exposing a URL.
    const timer = setTimeout(() => discardEarly(header.kind), 2500);
    earlyPictures.set(header.kind, { header, blob, timer, until: performance.now() + 2500 });
    return;
  }
  displayPicture(header, blob);
  renderBoard();
}
function acceptEarlyPictures(old) {
  const reviewEnded = old?.review && !board.review || ['complete', 'error', 'analysing_selection'].includes(board.review?.state);
  for (const [kind, { header, blob, until }] of earlyPictures) {
    const slide = kind === 'question_preview';
    if (!currentPicture(header) || performance.now() > until || slide && (reviewEnded || !canReceiveQuestion(header))) {
      discardEarly(kind);
    } else if (held() && (!slide || invited(header))) {
      discardEarly(kind);
      // The board may have frozen first. Its thumbnail belongs to the work,
      // while only our own accepted command can apply a drag or send its HQ.
      displayPicture(header, blob);
    }
  }
}
function displayPicture(header, blob) {
  if (header.kind === 'freeze_thumb') {
    if (pictureMode === 'focus' || pictureMode === 'view') closePicture();
    if (focusDrag && !focusDrag.live) cancelFocus();
    if (thumbUrl) URL.revokeObjectURL(thumbUrl);
    thumbUrl = URL.createObjectURL(blob); $('thumbImage').src = thumbUrl;
  } else if (invited(header)) {
    clearPictures(false);
    questionUrl = URL.createObjectURL(blob); question = header;
  }
}
function clearCommand() {
  clearTimeout(command?.timer);
  command = null;
}
function restoreControl(target, interim) {
  if (!target || !boardActive() || document.activeElement !== document.body && document.activeElement !== interim) return;
  if (target.disabled || !target.getClientRects().length)
    target = document.querySelector('#mobileActions:not([hidden]) .primary:enabled:not([hidden])') || $('phoneMore');
  target.focus({ preventScroll: true });
}
function captureHQ() {
  // Legacy boards echo hqId but cannot reliably reject a different sheet.
  if (!upload || !hasTools()) return null;
  return { channel: upload, epoch, workItemId: board.workItemId, photo: snapshot(video, 'freeze_hq_frame').catch(() => null) };
}
function cancelBoardHQ() {
  clearTimeout(boardHQ?.timer);
  boardHQ = null;
}
function captureBoardHQ() {
  // A board invitation reaches the phone after the public frame was held.
  // Older boards do not supply a reliable orientation for matching that frame.
  if (!canFocus() || !board.hqId || board.focus || ![0, 90, 180, 270].includes(board.angle) ||
      typeof board.mirror !== 'boolean' || !video.videoWidth || !video.videoHeight) return;
  const still = captureHQ();
  if (!still) return;
  boardHQ = { ...still, cmdId: board.hqId, angle: board.angle, mirror: board.mirror,
    until: performance.now() + 3000, timer: setTimeout(cancelBoardHQ, 3000) };
}
function sendHQ(still, cmdId) {
  if (!still) return;
  const valid = () => hasTools() && held() && !board.review && !board.focus && board.hqId === cmdId &&
    board.workItemId === still.workItemId && epoch === still.epoch && upload === still.channel &&
    (!still.thumb || canFocus() && thumbUrl === still.thumb && performance.now() < still.until &&
      board.angle === still.angle && board.mirror === still.mirror);
  void still.photo.then(async blob => {
    if (!blob || !valid()) return;
    if (still.thumb) {
      let bitmap;
      try {
        bitmap = await createImageBitmap(blob);
        if (!valid() || !sameSheet({ ...still, width: bitmap.width, height: bitmap.height,
          reference: sheetPreview(bitmap, still.angle, still.mirror) })) return;
      } catch { return; } finally { bitmap?.close(); }
    }
    if (valid()) still.channel({ kind: 'freeze_hq_frame', workItemId: still.workItemId, cmdId }, blob, valid);
  });
}
function transmitControl(action, { workItemId, stateVersion: baseStateVersion }, payload) {
  if (!approved || !ready || !signal?.connected || disposed) return null;
  const cmdId = crypto.randomUUID?.() || Array.from(crypto.getRandomValues(new Uint32Array(4))).join('-');
  const request = { cmdId, action, workItemId, baseStateVersion, payload };
  return signal.send('control_cmd', request) ? request : null;
}
function sendControl(action, payload) {
  if (!board || command || stoppedManually || pendingFocus && action !== 'freeze') return false;
  const request = transmitControl(action, board, payload);
  if (!request) return false;
  const { cmdId, baseStateVersion } = request;
  // Freeze and copy the same instant, but never race the control message with a peer upload.
  // Save/compare/review are atomic board actions. They never take another phone picture.
  const takesStill = board.phase === 'live' && ['freeze', 'review_start', 'sample_save', 'samples_compare'].includes(action);
  const still = takesStill && action === 'freeze' ? captureHQ() : null;
  const origin = pictureOrigin || (document.activeElement?.matches('.phone-controls button:focus-visible') ? document.activeElement : null);
  command = { cmdId, action, baseStateVersion, takesStill, still, origin, timer: setTimeout(() => {
    const interim = command?.interim;
    clearCommand(); cancelFocus();
    if (action === 'audio_start') stopMicrophone(false);
    status('未收到白板确认，请重试。', true); render(); restoreControl(origin, interim);
  }, 6000) };
  render(); return true;
}
// Stop can race a freeze, or a resume that falls back to the old still.
// Wait out resuming and use the newest frozen version of this work only.
function retryFrozenStop() {
  if (!stopRequest?.rejectedVersion || stopRequest.phase !== 'frozen' ||
      stopRequest.stateVersion < stopRequest.rejectedVersion) return;
  const { workItemId, stateVersion, until, retries } = stopRequest;
  stopRequest = null;
  if (performance.now() > until || !retries) {
    status('未收到停止确认，请在白板上停止展示。', true);
    return;
  }
  const next = transmitControl('stop_display', { workItemId, stateVersion });
  if (next) stopRequest = { ...next, retries: retries - 1, until };
}
function finishCommand(ack) {
  if (stopRequest && stopRequest.cmdId === ack?.cmdId) {
    if (ack.ok === false && Number.isSafeInteger(ack.stateVersion) && ack.stateVersion > stopRequest.baseStateVersion) {
      stopRequest.rejectedVersion = ack.stateVersion;
      retryFrozenStop();
    } else if (ack.ok === true) stopRequest = null;
    return;
  }
  if (!command || command.cmdId !== ack?.cmdId || typeof ack.ok !== 'boolean') return;
  if (ack.stateVersion !== undefined && (!Number.isSafeInteger(ack.stateVersion) || ack.stateVersion < command.baseStateVersion)) return;
  const { action, still, origin, interim } = command;
  if (ack.ok && (ack.stateVersion > board.stateVersion || action === 'freeze' && !held())) {
    command.ack = ack;
    return;
  }
  clearCommand();
  if (!ack.ok) {
    cancelFocus();
    if (action === 'audio_start') stopMicrophone(false);
    status('白板状态已变化，请再点一次。', true);
  } else if (action === 'freeze') {
    sendHQ(still, ack.cmdId);
    if (pendingFocus) {
      pendingFocus.accepted = true;
      finishFocus();
    }
  }
  render();
  restoreControl(origin, interim);
}
function acceptBoard(value) {
  if (!approved || disposed || !Number.isSafeInteger(value?.stateVersion) || !Number.isSafeInteger(value.workItemId) ||
      !['preview_ready', 'starting', 'live', 'frozen', 'resuming'].includes(value.phase) || value.stateVersion < (board?.stateVersion ?? 0)) return;
  if (stopRequest && value.stateVersion < (stopRequest.stateVersion ?? stopRequest.baseStateVersion)) return;
  if ((waitingForPreview || stoppedManually) && value.phase !== 'preview_ready') {
    if (stopRequest && value.workItemId !== stopRequest.workItemId) stopRequest = null;
    if (stopRequest) {
      stopRequest.phase = value.phase;
      stopRequest.stateVersion = value.stateVersion;
      retryFrozenStop();
    }
    return;
  }
  waitingForPreview = false; stopRequest = null;
  // Even a legacy board can briefly pair a new work ID with the old review.
  if (value.phase !== 'frozen' && value.phase !== 'resuming') value = { ...value, review: null };
  else if (value.review?.collapsed === true) value = { ...value, review: { state: value.review.state, collapsed: true } };
  const old = board; board = value;
  const changedWork = old && old.workItemId !== board.workItemId;
  if (changedWork) { clearCommand(); cancelFocus(); expandedTopics = false; }
  if (!canFocus() || pendingFocus && (held() && (board.hqId !== pendingFocus.cmdId || board.focus) ||
      old?.phase === 'frozen' && (!held() || old.angle !== board.angle || old.mirror !== board.mirror))) cancelFocus();
  if (changedWork || (!held() && board.phase !== 'resuming' && !(old?.phase === 'live' && board.phase === 'live')) ||
      old?.hqId && board.hqId && old.hqId !== board.hqId) clearPictures();
  else if (!canSelectQuestion()) {
    if (old?.review?.reviewId && !board.review?.reviewId) withdrawnReviewId = old.review.reviewId;
    clearPictures(false);
  }
  if (!held() || !canFocus() || board.focus || boardHQ?.cmdId !== board.hqId) cancelBoardHQ();
  if (pictureMode === 'focus' && (!canFocus() || !held() || JSON.stringify(old?.focus) !== JSON.stringify(board.focus))) closePicture();
  acceptEarlyPictures(old);
  if (board.review || board.phase === 'resuming' || old?.workItemId !== board.workItemId ||
      (!board.audio?.enabled && command?.action !== 'audio_start')) stopMicrophone(false);
  const changed = old?.phase !== board.phase;
  previewOnly = board.phase === 'preview_ready';
  if (held() && changed) {
    if (old?.phase === 'live' && !changedWork && !command?.takesStill) captureBoardHQ();
    if (media?.peer) void media.suspendVideo();
    if (old?.phase === 'live') navigator.vibrate?.(25);
    status('可移动手机，白板画面不变。');
  } else if (changed && (board.phase === 'starting' || board.phase === 'resuming') && stream) {
    void offer();
  } else if (changed && board.phase === 'live') status('');
  if (previewOnly && changed && old && media.peer) media.close();
  if (previewOnly && stream) status('对准作业后点「开始展示」。');
  if (command?.ack) finishCommand(command.ack);
  render();
}
// The preview is a transformed video; the thumbnail is already upright and letterboxed.
// Work in the displayed content box, never in the surrounding padding or in IPC pixels.
const thumb = $('thumbImage'), dragStill = $('dragStill');
function contentBox(liveView) {
  const element = liveView ? video : thumb;
  const { left, top, width, height } = element.getBoundingClientRect();
  const size = liveView ? orientation.dimensions() : { width: thumb.naturalWidth, height: thumb.naturalHeight };
  if (!width || !height || !size.width || !size.height) return null;
  const scale = Math.min(width / size.width, height / size.height);
  const w = size.width * scale, h = size.height * scale;
  return { left: left + (width - w) / 2, top: top + (height - h) / 2, width: w, height: h };
}
function showArea(element, box, area) {
  element.hidden = !area || !box;
  if (element.hidden) return;
  const parent = element.parentElement, origin = parent.getBoundingClientRect();
  element.style.left = box.left - origin.left - parent.clientLeft + area.x * box.width / 10000 + 'px';
  element.style.top = box.top - origin.top - parent.clientTop + area.y * box.height / 10000 + 'px';
  element.style.width = area.width * box.width / 10000 + 'px';
  element.style.height = area.height * box.height / 10000 + 'px';
}
function renderThumbFocus() {
  showArea($('thumbFocus'), thumbUrl && thumb.complete && contentBox(false), selectedFocus());
}
function toUnits(value) { return Math.max(0, Math.min(10000, Math.round(value * 10000))); }
function dragPoint(box, event) {
  return { x: toUnits((event.clientX - box.left) / box.width), y: toUnits((event.clientY - box.top) / box.height) };
}
function rectangle(a, b) {
  return { x: Math.min(a.x, b.x), y: Math.min(a.y, b.y), width: Math.abs(a.x - b.x), height: Math.abs(a.y - b.y) };
}
function turn({ x, y }, angle) {
  if (angle === 90) return { x: 10000 - y, y: x };
  if (angle === 180) return { x: 10000 - x, y: 10000 - y };
  if (angle === 270) return { x: y, y: 10000 - x };
  return { x, y };
}
function boardPoint(point, request) {
  const raw = turn(point, (360 - request.phoneAngle) % 360);
  if (request.phoneMirror !== board.mirror) raw.x = 10000 - raw.x;
  return turn(raw, board.angle);
}
// Compare only a small transient sample taken before freeze. A different sheet or uncertain
// alignment requires a new selection on the actual board still, never on the private camera.
function drawOriented(target, source, angle, mirror, quality = 'high') {
  const ctx = target.getContext('2d');
  const width = angle % 180 ? target.height : target.width;
  const height = angle % 180 ? target.width : target.height;
  ctx.imageSmoothingQuality = quality;
  ctx.translate(target.width / 2, target.height / 2);
  ctx.rotate(angle * Math.PI / 180);
  if (mirror) ctx.scale(-1, 1);
  ctx.drawImage(source, -width / 2, -height / 2, width, height);
  return ctx;
}
const sampleEdge = 192;
function sheetPreview(source, angle, mirror) {
  // Match the board's freeze_thumb dimensions and default drawImage filter
  // before comparing. Thin strokes can otherwise alias into different cells.
  const width = source.videoWidth || source.width, height = source.videoHeight || source.height;
  const scale = Math.min(1, 480 / Math.max(width, height));
  const preview = document.createElement('canvas');
  preview.width = Math.max(1, Math.round((angle % 180 ? height : width) * scale));
  preview.height = Math.max(1, Math.round((angle % 180 ? width : height) * scale));
  drawOriented(preview, source, angle, mirror, 'low');
  return preview;
}
function samplePixels(source) {
  const buffer = document.createElement('canvas');
  buffer.width = buffer.height = sampleEdge * 4;
  drawOriented(buffer, source, 0, false);
  const sample = document.createElement('canvas');
  sample.width = sample.height = sampleEdge;
  return drawOriented(sample, buffer, 0, false).getImageData(0, 0, sampleEdge, sampleEdge).data;
}
function sameInk(preview) {
  // A decimal point can disappear at 192px. On the thumbnail grid, allow a
  // one-pixel codec edge shift but reject isolated added or missing strokes.
  const { width, height } = preview;
  const image = document.createElement('canvas');
  image.width = width; image.height = height;
  const ctx = image.getContext('2d');
  ctx.drawImage(thumb, 0, 0, width, height);
  const a = preview.getContext('2d').getImageData(0, 0, width, height).data;
  const b = ctx.getImageData(0, 0, width, height).data;
  const light = (pixels, i) => (pixels[i] + 2 * pixels[i + 1] + pixels[i + 2]) >> 2;
  const tolerance = 90;
  for (let y = 0; y < height; ++y) for (let x = 0; x < width; ++x) {
    const i = 4 * (y * width + x);
    const before = light(a, i), after = light(b, i);
    if (Math.abs(before - after) <= tolerance) continue;
    const other = before < after ? b : a, limit = Math.min(before, after) + tolerance;
    let nearby = false;
    for (let row = Math.max(0, y - 1); row <= Math.min(height - 1, y + 1) && !nearby; ++row)
      for (let col = Math.max(0, x - 1); col <= Math.min(width - 1, x + 1); ++col)
        if (light(other, 4 * (row * width + col)) <= limit) { nearby = true; break; }
    if (!nearby) return false;
  }
  return true;
}
function sameSheet(request, focus) {
  if (!request.reference || board.angle !== request.angle || board.mirror !== request.mirror) return false;
  const aspect = board.angle % 180 ? request.height / request.width : request.width / request.height;
  if (Math.abs(thumb.naturalWidth / thumb.naturalHeight / aspect - 1) > .025) return false;
  const pixels = samplePixels(thumb), reference = samplePixels(request.reference);
  function matches(left, top, right, bottom, maxChanges = Infinity) {
    let difference = 0, changed = 0;
    const count = (right - left) * (bottom - top);
    for (let y = top; y < bottom; ++y) for (let x = left; x < right; ++x) {
      const i = (y * sampleEdge + x) * 4;
      const delta = (Math.abs(pixels[i] - reference[i]) + Math.abs(pixels[i + 1] - reference[i + 1]) +
        Math.abs(pixels[i + 2] - reference[i + 2])) / 3;
      if (delta > 90 || (delta > 40 && ++changed > maxChanges)) return false;
      difference += delta;
    }
    return difference <= 10 * count && changed < .04 * count;
  }
  // Large selections may be mostly blank paper. Check each part of the sheet
  // as well as the exact selection so margins can't mask displaced writing.
  const tile = 12;
  for (let y = 0; y < sampleEdge; y += tile) for (let x = 0; x < sampleEdge; x += tile) {
    if (!matches(x, y, x + tile, y + tile, 4)) return false;
  }
  if (!sameInk(request.reference)) return false;
  if (!focus) return true;
  const scale = sampleEdge / 10000;
  return matches(Math.floor(focus.x * scale), Math.floor(focus.y * scale),
    Math.ceil((focus.x + focus.width) * scale), Math.ceil((focus.y + focus.height) * scale));
}
function releaseDrag() {
  clearTimeout(focusDrag?.timer);
  focusDrag = null;
  $('dragFocus').hidden = dragStill.hidden = true;
  if (dragStill.width > 1 || dragStill.height > 1) dragStill.width = dragStill.height = 1;
}
function cancelFocus() {
  releaseDrag();
  clearTimeout(pendingFocus?.timer);
  pendingFocus = null;
}
function freezeForFocus(drag) {
  const request = { workItemId: board.workItemId, manual: !drag, angle: board.angle, mirror: board.mirror,
    phoneAngle: orientation.angle, phoneMirror: orientation.mirror, width: video.videoWidth, height: video.videoHeight };
  if (!sendControl('freeze')) { cancelFocus(); return; }
  if (drag && [0, 90, 180, 270].includes(board.angle) && typeof board.mirror === 'boolean') {
    try {
      // Hold the image under the finger. The private camera continues behind it until release.
      const { width, height } = orientation.dimensions(), scale = Math.min(1, 800 / Math.max(width, height));
      dragStill.width = Math.round(width * scale); dragStill.height = Math.round(height * scale);
      drawOriented(dragStill, video, request.phoneAngle, request.phoneMirror);
      dragStill.hidden = false;
      request.reference = sheetPreview(video, board.angle, board.mirror);
    } catch { /* Use the still editor. */ }
  }
  pendingFocus = request;
  request.cmdId = command.cmdId;
  request.timer = setTimeout(() => {
    cancelFocus(); render();
    status('未收到定格图，请在白板上框选，或继续展示后重试。', true);
  }, 6500);
  renderBoard();
}
function finishFocus() {
  const request = pendingFocus;
  if (!request?.accepted || !held() || !canFocus() || !thumbUrl || !thumb.complete || !thumb.naturalWidth ||
      !request.manual && !request.end) return;
  cancelFocus();
  if (request.workItemId !== board.workItemId || board.hqId !== request.cmdId || board.focus) { render(); return; }
  if (request.manual) { render(); void openPicture('focus', $('chooseFocus')); return; }
  const focus = rectangle(boardPoint(request.start, request), boardPoint(request.end, request));
  let matches = false;
  try { matches = sameSheet(request, focus); } catch { /* Do not guess a region. */ }
  if (!matches) {
    status('取景与白板画面不同，请在定格图上重新框选。', true);
    render(); return;
  }
  if (!sendControl('focus_set', { focus })) render();
}
thumb.onload = () => {
  if (boardHQ && thumbUrl && thumb.naturalWidth) {
    const still = boardHQ;
    cancelBoardHQ();
    sendHQ({ ...still, thumb: thumbUrl }, still.cmdId);
  }
  renderThumbFocus(); finishFocus();
};
thumb.onerror = () => {
  if (!thumbUrl) return;
  cancelFocus(); clearPictures(); render();
  status('未能显示定格图，请在白板上框选。', true);
};
new ResizeObserver(renderThumbFocus).observe(thumb);
window.addEventListener('resize', () => {
  if (focusDrag || pendingFocus) { cancelFocus(); render(); }
});
let suppressThumbClick = false;
function startDrag(event) {
  const liveView = event.currentTarget === video;
  if (!liveView) suppressThumbClick = false;
  if (!event.isPrimary || event.button !== 0 || !canFocus() || pending() || liveView === held() ||
      !liveView && (!thumbUrl || !thumb.complete)) return;
  const box = contentBox(liveView);
  if (!box || event.clientX < box.left || event.clientX > box.left + box.width ||
      event.clientY < box.top || event.clientY > box.top + box.height) return;
  const drag = focusDrag = { box, live: liveView, start: dragPoint(box, event), pointer: event.pointerId,
    x: event.clientX, y: event.clientY, version: board.stateVersion };
  event.currentTarget.setPointerCapture(event.pointerId);
  drag.timer = setTimeout(() => {
    if (focusDrag !== drag || !canFocus() || pending() || board.stateVersion !== drag.version) return cancelFocus();
    drag.armed = true;
    if (liveView) freezeForFocus(drag);
    else { suppressThumbClick = true; navigator.vibrate?.(20); }
  }, 450);
}
function moveDrag(event, done) {
  const drag = focusDrag;
  if (!drag || event.pointerId !== drag.pointer) return;
  if (!drag.armed) {
    if (done || Math.hypot(event.clientX - drag.x, event.clientY - drag.y) > 10) cancelFocus();
    return;
  }
  const end = dragPoint(drag.box, event), area = rectangle(drag.start, end);
  if (!done) { showArea($('dragFocus'), drag.box, area); return; }
  releaseDrag();
  if (area.width * drag.box.width / 10000 < 5 || area.height * drag.box.height / 10000 < 5) {
    if (drag.live && pendingFocus) { pendingFocus.manual = true; finishFocus(); }
    else void openPicture('focus');
  } else if (drag.live && pendingFocus) {
    Object.assign(pendingFocus, { start: drag.start, end }); finishFocus();
  } else if (!drag.live && canFocus() && held() && board.stateVersion === drag.version) {
    sendControl('focus_set', { focus: area });
  }
}
for (const target of [video, $('frozenThumb')]) {
  target.onpointerdown = startDrag;
  target.onpointermove = e => moveDrag(e, false);
  target.onpointerup = e => moveDrag(e, true);
  target.onpointercancel = target.onlostpointercapture = e => {
    if (focusDrag?.pointer === e.pointerId) { cancelFocus(); render(); }
  };
  target.oncontextmenu = e => { if (focusDrag || pendingFocus) e.preventDefault(); };
}
$('chooseFocus').onclick = () => {
  if (!canFocus() || pending()) return;
  if (held()) void openPicture('focus');
  else freezeForFocus();
};
$('clearFocus').onclick = () => {
  if (canFocus() && selectedFocus() && !pending()) sendControl('focus_set', { focus: null });
};

const canvas = $('questionCanvas');
function drawQuestion() {
  const ctx = canvas.getContext('2d');
  ctx.drawImage(picture, 0, 0, canvas.width, canvas.height);
  if (!crop) return;
  const { x, y, width, height } = crop;
  if (!anchor) {
    const percent = (n, size) => Math.round(n * 100 / size) + '%';
    $('pictureRange').textContent = '左 ' + percent(x, canvas.width) + '，上 ' + percent(y, canvas.height) +
      '，宽 ' + percent(width, canvas.width) + '，高 ' + percent(height, canvas.height);
  }
  ctx.fillStyle = 'rgba(10, 35, 60, .36)';
  ctx.beginPath(); ctx.rect(0, 0, canvas.width, canvas.height); ctx.rect(x, y, width, height); ctx.fill('evenodd');
  ctx.strokeStyle = '#0876de'; ctx.lineWidth = Math.max(3, canvas.width / 160); ctx.strokeRect(x, y, width, height);
}
async function openPicture(mode, origin = document.activeElement?.closest('button')) {
  const select = mode === 'question', edit = mode === 'focus';
  const url = select ? questionUrl : thumbUrl;
  if (!url || !boardActive() || !held() || pending() || select && !canSelectQuestion() || edit && !canFocus()) return;
  pictureMode = mode;
  pictureOrigin = origin;
  const image = new Image(); image.src = url;
  try { await image.decode(); } catch {
    if (pictureMode === mode && url === (select ? questionUrl : thumbUrl)) {
      closePicture(); status('无法打开图片，请在白板上查看。', true);
    }
    return;
  }
  if (url !== (select ? questionUrl : thumbUrl) || mode !== pictureMode || pending() || !held() ||
      select && !canSelectQuestion() || edit && !canFocus()) return;
  picture = image;
  canvas.width = select ? question.width : image.naturalWidth;
  canvas.height = select ? question.height : image.naturalHeight;
  const focus = selectedFocus() || (edit ? { x: 2500, y: 2500, width: 5000, height: 5000 } : null);
  crop = select ? { x: 0, y: 0, width: canvas.width, height: canvas.height } : focus ? {
    x: focus.x * canvas.width / 10000, y: focus.y * canvas.height / 10000,
    width: focus.width * canvas.width / 10000, height: focus.height * canvas.height / 10000
  } : null;
  const title = select ? '框选课件题目' : edit ? '框选定格作业' : '大屏已定格';
  $('pictureTitle').textContent = title;
  canvas.setAttribute('aria-label', title);
  $('pictureDialog').toggleAttribute('data-editing', edit || select);
  $('pictureHelp').hidden = $('submitQuestion').hidden = !select && !edit;
  $('submitQuestion').textContent = select ? '确认题目' : '确认选区';
  drawQuestion(); $('pictureDialog').showModal(); canvas.focus();
}
function closePicture() {
  const origin = pictureOrigin, dialog = $('pictureDialog'), wasOpen = dialog.open;
  pictureMode = ''; pictureOrigin = null;
  $('pictureRange').textContent = '';
  picture = crop = anchor = null; canvas.width = canvas.height = 1;
  if (wasOpen) dialog.close();
  // The dialog may have opened after a freeze acknowledgement, by which time
  // its trigger had lost focus. Keep a usable control focused while submitting.
  if (origin && command?.origin === origin && origin.disabled && boardActive()) {
    command.interim = $('phoneMore');
    command.interim.focus({ preventScroll: true });
  } else if (origin) {
    // A board update can hide the trigger immediately after closing the dialog.
    // Resolve its replacement after rendering, without stealing a moved focus.
    const restored = wasOpen ? document.activeElement : origin;
    queueMicrotask(() => restoreControl(origin, restored));
  }
}
function point(e) {
  const r = canvas.getBoundingClientRect();
  return { x: Math.max(0, Math.min(canvas.width - 1, Math.floor((e.clientX - r.left) * canvas.width / r.width))),
    y: Math.max(0, Math.min(canvas.height - 1, Math.floor((e.clientY - r.top) * canvas.height / r.height))) };
}
canvas.onpointerdown = e => {
  if (!anchor && crop && pictureMode !== 'view' && e.isPrimary && e.button === 0) {
    anchor = { ...point(e), pointer: e.pointerId, previous: crop };
    canvas.setPointerCapture(e.pointerId);
  }
};
canvas.onpointermove = canvas.onpointerup = e => {
  if (anchor?.pointer !== e.pointerId) return;
  const end = point(e);
  crop = { x: Math.min(anchor.x, end.x), y: Math.min(anchor.y, end.y),
    width: Math.abs(anchor.x - end.x) + 1, height: Math.abs(anchor.y - end.y) + 1 };
  if (e.type === 'pointerup') anchor = null;
  drawQuestion();
};
canvas.onpointercancel = canvas.onlostpointercapture = e => {
  if (anchor?.pointer !== e.pointerId) return;
  crop = anchor.previous;
  anchor = null;
  drawQuestion();
};
canvas.onkeydown = e => {
  if (!crop || anchor || pictureMode === 'view') return;
  if (e.key === 'Enter') { e.preventDefault(); $('submitQuestion').click(); return; }
  if (!['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(e.key)) return;
  e.preventDefault();
  const horizontal = ['ArrowLeft', 'ArrowRight'].includes(e.key), pos = horizontal ? 'x' : 'y', size = horizontal ? 'width' : 'height';
  const key = e.shiftKey ? size : pos, max = canvas[size] - crop[e.shiftKey ? pos : size];
  crop[key] = Math.min(max, Math.max(e.shiftKey ? 1 : 0, crop[key] + (['ArrowLeft', 'ArrowUp'].includes(e.key) ? -8 : 8)));
  drawQuestion();
};
$('closePicture').onclick = $('pictureDialog').oncancel = closePicture;
$('submitQuestion').onclick = () => {
  if (!crop || anchor || pending()) return;
  if (pictureMode === 'question' && canSelectQuestion()) {
    if (sendControl('select_question', { ...crop, reviewId: question.reviewId })) closePicture();
  } else if (pictureMode === 'focus' && canFocus() && held()) {
    const { x, y, width, height } = crop;
    const focus = rectangle({ x: toUnits(x / canvas.width), y: toUnits(y / canvas.height) },
      { x: toUnits((x + width) / canvas.width), y: toUnits((y + height) / canvas.height) });
    if (focus.width && focus.height && sendControl('focus_set', { focus })) closePicture();
  }
};
$('selectQuestion').onclick = () => openPicture('question');
$('frozenThumb').onclick = e => {
  if (e.detail && suppressThumbClick) { suppressThumbClick = false; return; }
  void openPicture(canFocus() ? 'focus' : 'view');
};
$('dismissReview').onclick = () => {
  const feedback = board?.review;
  if (feedback?.state === 'complete') sendControl('review_collapse', { collapsed: !feedback.collapsed });
  else if (reviewBusy()) sendControl('review_cancel');
};
$('displayAction').onclick = () => {
  if (boardActive() && !reviewBusy()) sendControl(held() ? 'resume_live' : board.phase === 'live' ? 'freeze' : 'start_display');
};
$('mobileReview').onclick = () => {
  if (boardActive() && board.managed && !$('mobileReview').hidden) sendControl(board.review?.state === 'error' ? 'review_retry' : 'review_start');
};

function release(retryPending = false) {
  ++epoch;
  cancelFocus(); clearCommand(); clearPictures();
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
  if (config.requireApproval && (!board || previewOnly)) {
    status(waitingForPreview ? '等待白板恢复取景，请稍后。' : '对准作业后点「开始展示」。'); return;
  }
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
  ready = false; board = stopRequest = null; release(); status(message); render();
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
        if (message.type === 'cmd_ack') { finishCommand(message.payload); return; }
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
      replaced(code) {
        if (code !== 4001) { try { sessionStorage.removeItem(storageKey); } catch { /* no storage */ } }
        endPair(code === 4004 ? '本次授权已结束' : code === 4003 ? '未获控制授权' : '此连接已结束');
        if (code === 4003) phoneNotice('白板已有老师连接或未批准本次控制。');
      }
    });
    media = new MediaPeer(config, signal, {
      channel: config.requireApproval ? (channel, peer) => {
        clearEarlyPictures(); cancelBoardHQ();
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
  board = stopRequest = null; approved = false;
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
  clearCommand(); cancelFocus();
  if (approved && board) {
    stopRequest = transmitControl('stop_display', board);
    if (stopRequest) Object.assign(stopRequest, { until: performance.now() + 6000, retries: 2 });
    waitingForPreview = !previewOnly;
    if (waitingForPreview) board = null;
  }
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
