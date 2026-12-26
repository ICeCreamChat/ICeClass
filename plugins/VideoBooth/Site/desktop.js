import { readJson, cameraError, stopTracks, requireCamera, Signal, MediaPeer, RECOVERY_FRAME_TIMEOUT_MS, preferVideoCodecs, tuneVideoReceiver, videoStats } from '/assets/shared.js';
import { PublicReceiver } from '/assets/public-peer.js';
import { PictureViewport, VideoOrientation, orientationState } from '/assets/orientation.js';
import { mediaChannel, snapshot } from '/assets/booth-media.js';
import { captureFrame, encodeFramePng, formatDurationText, ManagedReview } from '/assets/managed-review.js';
import { ProcessRecorder, processSampleMs } from '/assets/process-recorder.js';
import { PhoneLessonAudio } from '/assets/lesson-audio.js';
import { changeArea, picturePoint, pictureRect, reviewAnswer, sameHeldPage, sampleImage, units, validFocus } from '/assets/answer-tools.js';

const $ = id => document.getElementById(id);
const query = new URLSearchParams(location.search), managed = query.get('managed') === '1';
const api = path => path + (path.includes('?') ? '&' : '?') + 'key=' + encodeURIComponent(query.get('key') || '');
let video = $('video');
const stage = $('stage'), mediaFrame = $('mediaFrame'), mediaPlane = $('mediaPlane');
const sourceStats = $('sourceStats');
const view = new PictureViewport(mediaPlane);
let config, selected = 'local', stream = null, signal = null, remote = null, operation = 0, connecting = false;
let lastFrameAt = -Infinity, frameCallback = null, framesReady = false, previousFrames = 0, pausedFrame = null;
let visibleSince = performance.now();
let phoneArmed = false, phonePreparing = false, configPending = false, transportKey = '', transportEpoch = 0, publicStreaming = false;
let phoneFrameId = null, phoneFrameTimer = null, phoneMediaError = '', phoneRecovery = null;
let phoneAutoAttempted = false, configRevision = 0;
let phonePreparationError = '', qrIdentity, qrRevision = 0;
const failedQr = new Set();
let reviewView = { active: false, frame: null, title: '', message: '', strength: '', nextStep: '', knowledgePoints: [] };
let reviewStageExpanded = false, reviewStageSent = false;
let previewProcessIndex = null, processPlayTimer = null, processPlaybackToken = 0, processTimelineKey = '';
let timelineViewMode = 'line', lastLiveProcessText = '', lastTimelineHeight = -1;
let lastMediaBoxWidth = -1, lastMediaBoxHeight = -1;
let disposed = false;
let localCameraAccess;
let hostedCamera, preparedHostedPeer, hostedDevices = [], hostedDeviceList;
let sourceTrigger = null, controlsTimer = null, hintTimer = null, windowPointer = null;
const picturePointers = new Map();
let frameTimer = null, configTimer = null;
let pictureAspect = 0, pictureAngle = 0;
let phoneStatsRequest, phoneStatsId = 0;
let mediaStatsTimer = null, mediaStatsPending = false, phoneSession = null;
const mediaStatsInterval = 2000, phoneReportInterval = 60000;
const phoneLinkNames = { lan: '局域网直连', wan: '跨网直连', relay: '上海中转' };
const phoneLimitNames = { bandwidth: '网络受限', cpu: '手机性能受限' };
const videoCodecPattern = /^video\/(H264|H265|VP8|VP9|AV1)$/i;
const phoneEncoderNames = /^(?:D3D(?:11|12)VideoEncodeAccelerator|MediaFoundationVideoEncodeAccelerator|VaapiVideoEncodeAccelerator|VideoToolbox(?:VideoEncodeAccelerator)?|MediaCodec|OpenH264|libvpx|libaom(?:-av1)?)$/i;
const cameraPreferencesKey = 'iceclass.video-booth.camera-preferences';
let savedCameras = readCameraPreferences(), activeLocalCamera = null, explicitCameraChoice = false;
const controlsDelay = 3500;
const reviewPhases = { preparing: '准备中…', analysing: '分析中…', awaiting_selection: '待框选' };
const reviewIcons = { correct: '#i-check', incorrect: '#i-alert', incomplete: '#i-alert', uncertain: '#i-question' };
const phoneFailureStages = new Set(['camera-error', 'transport-error', 'error']);
let listenLesson = false, phoneAudioEnabled = false, audioStatus = null, audioNotice = false;
let processTimer = null, processEpoch = Date.now(), lessonState = '';
let controller = false, controlConnected = false, displayRequested = false, pendingResume = null;
let phoneShare = false, questionPreview = null, sendPicture = null, highQuality = null;
let revokedRoom = '';
let stateVersion = Date.now(), lastState = '', pendingPhones = [], commands = new Map();
let focusArea = null, marking = null, comparing = false, sampleTimer = null;
const samples = [];
const lastSourceKey = 'iceclass.video-booth.last-source';
const maxSamples = 3;
document.body.classList.toggle('managed', managed);
const phoneAudioTracks = new WeakMap();
// A scene change discards only the writing timeline, not this work item's audio.
const recorder = new ProcessRecorder();
const phoneAudio = new PhoneLessonAudio(syncLessonAudio, (pcm, endedAt) => {
  if (lessonState.startsWith(processEpoch + ':phone:')) send('lesson_audio_pcm', { epoch: processEpoch, endedAt, pcm });
});

function send(type, payload = {}) { window.chrome?.webview?.postMessage({ type, payload }); }
function phoneLessonEnabled() { return selected === 'phone' && phoneAudioEnabled; }
function syncLessonAudio() {
  if (!managed) return;
  const live = hasVideo(), phoneEnabled = phoneLessonEnabled();
  const recording = !disposed && !document.hidden && !reviewView.active && !pendingResume && (pausedFrame || live);
  const track = recording && phoneEnabled && remote?.peer?.connectionState === 'connected'
    ? phoneAudioTracks.get(remote.peer) : null;
  phoneAudio.use(track?.readyState === 'live' && !track.muted ? track : null);
  const listen = $('listenLesson');
  listen.hidden = (!live && !pausedFrame) || reviewView.active;
  listen.setAttribute('aria-pressed', String(listenLesson || phoneEnabled));
  listen.setAttribute('aria-disabled', String(phoneEnabled));
  listen.title = phoneEnabled ? '手机收音已开启，请在手机上关闭' : listenLesson ? '结束收音' : '听讲题';
  listen.setAttribute('aria-label', listen.title);
  const source = disposed ? 'reset' : reviewView.active ? 'hold' : !recording ? 'paused'
    : phoneEnabled ? (phoneAudio.active ? 'phone' : 'paused') : listenLesson ? 'local' : 'paused';
  if (!lessonState && source === 'paused' && !window.booth?.ready) return;
  const key = `${processEpoch}:${source}:${!!pausedFrame}`;
  if (key === lessonState) { renderLiveProcess(); publishBoard(); return; }
  lessonState = key;
  audioStatus = null;
  clearAudioNotice();
  renderLiveProcess();
  send('lesson_audio_state', { epoch: processEpoch, source, frozen: !!pausedFrame });
  publishBoard();
}
function resetProcess() {
  cancelMarking();
  focusArea = null;
  comparing = false;
  if (managed) send('frame_released', { generation: review.generation });
  clearWorkProcessUI();
  questionPreview = highQuality = null;
  recorder.reset();
  listenLesson = phoneAudioEnabled = false;
  processEpoch = Math.max(processEpoch + 1, Date.now());
  audioStatus = null;
  if (managed) send('lesson_audio_state', { epoch: processEpoch, source: 'reset' });
  syncLessonAudio();
  renderLiveProcess();
}
function syncProcess() {
  if (managed && !disposed && !document.hidden && hasVideo() && !pausedFrame && !reviewView.active) {
    processTimer ??= setInterval(() => {
      if (hasVideo()) {
        recorder.sample(video, orientation.angle, orientation.mirror);
        renderLiveProcess();
      } else recorder.pause();
    }, processSampleMs);
  } else if (processTimer !== null) {
    clearInterval(processTimer); processTimer = null; recorder.pause();
  }
  syncLessonAudio();
  renderLiveProcess();
}
function desktopCameraError(error) {
  if (error?.name === 'NotAllowedError' || error?.name === 'SecurityError')
    return '摄像头权限未获允许。请在 Windows 隐私设置的“摄像头”中允许桌面应用访问。';
  if (error?.name === 'CameraUnavailableError' || error?.name === 'InsecureContextError')
    return '当前视频展台无法调用摄像头，请重新打开视频展台后重试。';
  return cameraError(error);
}
function clearAudioNotice() {
  if (audioNotice) status(pausedFrame ? '画面已定格' : hasVideo() ? '正在展示' : '', 'routine');
}
function status(message, kind = '', fromAudio = false) {
  clearTimeout(hintTimer);
  audioNotice = fromAudio;
  const label = $('status');
  label.classList.remove('below-focus');
  label.textContent = message;
  label.classList.toggle('error', kind === 'error');
  label.classList.toggle('routine', kind === 'routine');
  if (kind === 'error' && document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  else scheduleControlsHide();
  renderLiveProcess();
}
function hint(message) {
  status(message);
  const focus = $('focusBox'), label = $('status');
  if (!focus.hidden) {
    const area = focus.getBoundingClientRect(), line = label.getBoundingClientRect();
    if (area.top < line.bottom + 4 && area.bottom < innerHeight - line.bottom - 8) label.classList.add('below-focus');
  }
  hintTimer = setTimeout(() => label.classList.add('routine'), 3000);
}
function formatClock(ms) {
  const total = Math.max(0, Math.floor(ms / 1000));
  return `${String(Math.floor(total / 60)).padStart(2, '0')}:${String(total % 60).padStart(2, '0')}`;
}
function isLessonAudioActive() {
  if (!managed || disposed || document.hidden || !hasVideo() || pausedFrame || reviewView.active || pendingResume) return false;
  if (!audioStatus || audioStatus.epoch !== processEpoch) return false;
  if (audioStatus.state !== 'recording' && audioStatus.state !== 'partial') return false;
  return phoneLessonEnabled() ? phoneAudio.active : listenLesson;
}
function renderLiveProcess() {
  const pill = $('liveProcess');
  if (!pill) return;
  const visible = managed && !disposed && hasVideo() && !pausedFrame && !reviewView.active && !pendingResume &&
    $('status').classList.contains('routine') && !document.body.classList.contains('controls-collapsed');
  if (!visible) {
    pill.hidden = true;
    lastLiveProcessText = '';
    return;
  }
  const info = recorder.status(), listening = isLessonAudioActive();
  const parts = [];
  if (info.ready) parts.push(`过程已记录 · ${info.nodes} 节点`);
  else if (info.changes >= 1) parts.push(`记录笔迹 · ${info.nodes} 节点`);
  if (listening) parts.push('听讲题中 · 说“班班”指定重点');
  pill.hidden = !parts.length;
  if (!parts.length) { lastLiveProcessText = ''; return; }
  pill.dataset.ready = String(info.ready);
  const text = parts.join(' · ');
  if (text !== lastLiveProcessText) {
    lastLiveProcessText = text;
    const textNode = $('liveProcessText');
    if (textNode.textContent !== text) textNode.textContent = text;
  }
}
function hasVideo() { return !!(stream && framesReady && performance.now() - Math.max(lastFrameAt, visibleSince) <= 2000 && video.videoWidth && stream.getVideoTracks().some(track => track.readyState === 'live')); }
function retainsPhonePicture() {
  return phoneFrameId !== null && Number.isFinite(lastFrameAt) && video.videoWidth &&
    (phoneRecovery || stream?.getVideoTracks().some(track => track.readyState === 'live'));
}
function preferSource(source) {
  const phoneFirst = source === 'phone';
  for (const id of ['startCamera', 'choosePhone']) {
    const primary = (id === 'choosePhone') === phoneFirst;
    $(id).classList.toggle('primary', primary);
    $(id).classList.toggle('secondary', !primary);
  }
  const first = $(phoneFirst ? 'choosePhone' : 'startCamera');
  if (first.previousElementSibling) first.parentElement.prepend(first);
}
function readCameraPreferences() {
  try {
    const value = JSON.parse(localStorage.getItem(cameraPreferencesKey));
    return Array.isArray(value) ? value.filter(camera => camera && typeof camera.id === 'string' && typeof camera.label === 'string'
      && (camera.id || camera.label) && [0, 90, 180, 270].includes(camera.rotation) && typeof camera.mirrored === 'boolean').slice(0, 8) : [];
  } catch { return []; }
}
function matchingCamera(cameras, { id, label }) {
  const exact = id && cameras.find(camera => camera.id === id);
  if (exact) return exact;
  if (!label) return undefined;
  const matches = cameras.filter(camera => camera.label === label);
  return matches.length === 1 ? matches[0] : undefined;
}
function rememberCamera() {
  if (selected !== 'local' || !activeLocalCamera || !framesReady) return;
  const previous = matchingCamera(savedCameras, activeLocalCamera);
  savedCameras = [{ ...activeLocalCamera, rotation: orientation.angle, mirrored: orientation.mirror }, ...savedCameras.filter(camera => camera !== previous)].slice(0, 8);
  try { localStorage.setItem(cameraPreferencesKey, JSON.stringify(savedCameras)); } catch { /* The current camera still works. */ }
}
function useLocalCamera(id, label) {
  activeLocalCamera = id || label ? { id, label } : null;
  const preference = activeLocalCamera && matchingCamera(savedCameras, activeLocalCamera);
  orientation.mirror = preference?.mirrored ?? false;
  orientation.set({ locked: false, rotation: preference?.rotation ?? 0, baseAngle: 0, sourceAngle: 0 });
  $('mirrorVideo').setAttribute('aria-pressed', String(orientation.mirror));
}
function activeFrozenFrame() { return reviewView.frame || pausedFrame; }
function activeProcess() {
  const frozen = activeFrozenFrame();
  return reviewView.active && frozen?.process?.frames?.length ? frozen.process : null;
}
function processNodes() {
  const frozen = activeFrozenFrame(), process = activeProcess();
  if (!frozen || !process) return [];
  const start = frozen.capturedAt - process.durationMs;
  const nodes = process.frames.map((item, index) => ({
    dataUrl: item.dataUrl, width: item.width, height: item.height,
    label: `节点 ${index + 1}`, relMs: Math.max(0, item.capturedAt - start),
    time: formatClock(item.capturedAt - start), pauseMs: 0, pauseDetail: '', isFinal: false
  }));
  nodes.push({
    dataUrl: frozen.dataUrl, width: frozen.width, height: frozen.height,
    label: '终稿', relMs: process.durationMs, time: formatClock(process.durationMs),
    pauseMs: 0, pauseDetail: '', isFinal: true
  });
  for (const pause of process.pauses || []) {
    const duration = pause.endMs - pause.startMs;
    const target = nodes.find(node => node.relMs >= pause.endMs - 500) || nodes.at(-1);
    if (target && duration > target.pauseMs) {
      target.pauseMs = duration;
      target.pauseDetail = `${formatClock(pause.startMs)}–${formatClock(pause.endMs)} 停顿 ${formatDurationText(duration)}`;
    }
  }
  return nodes;
}
function restoreFocusFrom(container) {
  const active = document.activeElement;
  if (!active || !container?.contains(active)) return;
  const timeline = $('processTimeline');
  const target = [
    $('processFrames').querySelector('button[data-final="true"]'), $('playProcess'),
    $('toggleReviewStage'), $('toggleReview'), $('resumeReview'), $('stopVideo'), $('startCamera')
  ].find(el => el && !container.contains(el) && !el.disabled && el.getClientRects().length);
  target?.focus({ preventScroll: true });
}
function stopProcessPlayback() {
  ++processPlaybackToken;
  if (processPlayTimer !== null) { clearInterval(processPlayTimer); processPlayTimer = null; }
  const button = $('playProcess');
  if (button) {
    button.setAttribute('aria-pressed', 'false');
    button.title = '回放做题过程';
    button.setAttribute('aria-label', button.title);
    button.querySelector('.play-process-label').textContent = '回放过程';
    button.querySelector('use').setAttribute('href', '#i-play');
  }
}
function setProcessPreview(index) {
  if (index === previewProcessIndex) return;
  const wasFinal = previewProcessIndex === null;
  previewProcessIndex = index;
  if (wasFinal !== (index === null)) {
    renderAnswerTools();
    // The phone releases the question image while the board shows history.
    // Wait for a synchronous collapse, source switch or cancellation to finish.
    const invitation = index === null ? reviewView : null;
    if (reviewView.workItemId != null) questionPreview = null;
    queueMicrotask(() => {
      if (invitation === reviewView && canShareQuestion()) refreshQuestionPreview();
      else publishBoard();
    });
  }
}
function clearProcessPreview({ restoreFocus = false } = {}) {
  const hadPreview = previewProcessIndex !== null;
  const wasPlaying = processPlayTimer !== null;
  stopProcessPlayback();
  setProcessPreview(null);
  if (restoreFocus || $('processPreviewTools').contains(document.activeElement)) {
    restoreFocusFrom($('processPreviewTools'));
  }
  renderFrozenImage();
  syncProcessTimelineSelection(true);
  if (hadPreview || wasPlaying) updatePicture();
}
function applyTimelineViewMode(mode, { preserveFocus = false } = {}) {
  timelineViewMode = mode === 'thumbs' ? 'thumbs' : 'line';
  const timeline = $('processTimeline');
  const gridBtn = $('toggleTimelineGrid');
  const meta = $('processTimelineMeta');
  const isThumbs = timelineViewMode === 'thumbs';
  timeline.dataset.view = timelineViewMode;
  gridBtn.setAttribute('aria-expanded', String(isThumbs));
  gridBtn.setAttribute('aria-pressed', String(isThumbs));
  const label = isThumbs ? '切换到时间线视图' : '切换到缩略图视图';
  gridBtn.title = label;
  gridBtn.setAttribute('aria-label', label);
  const process = activeProcess();
  const hasDensePauses = (process?.pauses?.length || 0) > 2;
  meta.hidden = !process || (!isThumbs && !hasDensePauses);
  syncProcessTimelineSelection(true);
  syncTimelineHeight();
  if (preserveFocus && !gridBtn.hidden) gridBtn.focus({ preventScroll: true });
}
function clearWorkProcessUI() {
  restoreFocusFrom($('processTimeline'));
  clearProcessPreview();
  processTimelineKey = '';
  timelineViewMode = 'line';
  const timeline = $('processTimeline');
  timeline.hidden = true;
  timeline.dataset.view = 'line';
  const gridBtn = $('toggleTimelineGrid');
  gridBtn.setAttribute('aria-expanded', 'false');
  gridBtn.setAttribute('aria-pressed', 'false');
  gridBtn.title = '切换到缩略图视图';
  gridBtn.setAttribute('aria-label', '切换到缩略图视图');
  $('processTimelineMeta').hidden = true;
  $('processTimelineDuration').textContent = '';
  $('processFrames').replaceChildren();
  $('processPauses').replaceChildren();
  if (lastTimelineHeight !== 0) {
    lastTimelineHeight = 0;
    stage.style.setProperty('--timeline-height', '0px');
  }
}
function selectProcessNode(index, { keepVisible = true } = {}) {
  if (pendingResume || disposed || !canUseReviewStageLayout()) {
    setProcessPreview(null);
    renderFrozenImage();
    syncProcessTimelineSelection();
    return;
  }
  const nodes = processNodes();
  const nextIndex = index !== null && index >= 0 && index < nodes.length - 1 ? index : null;
  if (nextIndex === null && $('processPreviewTools').contains(document.activeElement)) {
    restoreFocusFrom($('processPreviewTools'));
  }
  setProcessPreview(nextIndex);
  renderFrozenImage();
  syncProcessTimelineSelection(keepVisible);
  updatePicture();
}
function toggleProcessPlayback() {
  if (processPlayTimer !== null) { stopProcessPlayback(); return; }
  if (pendingResume || disposed || !canUseReviewStageLayout()) return;
  const nodes = processNodes();
  if (nodes.length < 2) return;
  const token = ++processPlaybackToken;
  const button = $('playProcess');
  button.setAttribute('aria-pressed', 'true');
  button.title = '停止回放';
  button.setAttribute('aria-label', button.title);
  button.querySelector('.play-process-label').textContent = '停止回放';
  button.querySelector('use').setAttribute('href', '#i-pause');
  let step = 0;
  selectProcessNode(step);
  processPlayTimer = setInterval(() => {
    if (token !== processPlaybackToken || pendingResume || disposed || !canUseReviewStageLayout()) {
      clearProcessPreview();
      return;
    }
    const currentNodes = processNodes();
    step++;
    if (step >= currentNodes.length - 1) {
      clearProcessPreview();
      return;
    }
    selectProcessNode(step);
  }, 1300);
}
function canUseReviewStageLayout() {
  return reviewView.active && reviewStageExpanded && innerWidth >= 780 && innerHeight >= 460;
}
function syncReviewStageWindow() {
  const open = reviewView.active && reviewStageExpanded;
  if (open !== reviewStageSent) {
    reviewStageSent = open;
    send('window', { action: 'review_stage', open });
  }
}
function syncProcessTimelineSelection(keepVisible = false) {
  const nodes = processNodes();
  const activeIndex = previewProcessIndex === null ? nodes.length - 1 : previewProcessIndex;
  const waiting = !!pendingResume;
  $('playProcess').disabled = waiting || nodes.length < 2;
  $('processReturnFinal').disabled = waiting;
  for (const button of $('processFrames').querySelectorAll('button[data-node-index]')) {
    const active = Number(button.dataset.nodeIndex) === activeIndex;
    button.disabled = waiting;
    button.setAttribute('aria-pressed', String(active));
    if (active && keepVisible) button.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
  }
}
function renderProcessTimeline(showTimeline) {
  const timeline = $('processTimeline');
  const process = showTimeline ? activeProcess() : null;
  if (!process) {
    const wasVisible = !timeline.hidden;
    if (wasVisible) restoreFocusFrom(timeline);
    timeline.hidden = true;
    if (previewProcessIndex !== null || processPlayTimer !== null) {
      clearProcessPreview();
    }
    if (processTimelineKey) {
      processTimelineKey = '';
      $('processFrames').replaceChildren();
      $('processPauses').replaceChildren();
      $('processTimelineMeta').hidden = true;
    }
    if (lastTimelineHeight !== 0) {
      lastTimelineHeight = 0;
      stage.style.setProperty('--timeline-height', '0px');
    }
    return;
  }
  timeline.hidden = false;
  const nodes = processNodes();
  const frozen = activeFrozenFrame();
  const key = `${frozen.capturedAt}:${process.durationMs}:${nodes.length}:${(process.pauses || []).map(p => `${p.startMs}-${p.endMs}`).join(',')}`;
  const rebuilt = key !== processTimelineKey;
  if (rebuilt) {
    processTimelineKey = key;
    stopProcessPlayback();
    setProcessPreview(null);
    $('processTimelineDuration').textContent = `总用时 ${formatDurationText(process.durationMs)}`;
    $('processPauses').replaceChildren(...(process.pauses || []).map(pause => {
      const item = document.createElement('li');
      item.textContent = `${formatClock(pause.startMs)}–${formatClock(pause.endMs)} 停顿 ${formatDurationText(pause.endMs - pause.startMs)}`;
      return item;
    }));
    $('processFrames').replaceChildren(...nodes.map((node, index) => {
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'process-frame-btn';
      button.dataset.nodeIndex = String(index);
      button.dataset.final = String(node.isFinal);
      button.setAttribute('aria-pressed', String(node.isFinal));
      const fullLabel = node.pauseDetail ? `${node.label} ${node.time}（${node.pauseDetail}）` : `${node.label} ${node.time}`;
      button.title = fullLabel;
      button.setAttribute('aria-label', fullLabel);
      const pauseNote = document.createElement('span');
      pauseNote.className = 'process-frame-pause-note';
      pauseNote.textContent = node.pauseMs ? `停顿 ${formatDurationText(node.pauseMs)}` : '';
      const dot = document.createElement('span');
      dot.className = 'process-frame-dot';
      dot.setAttribute('aria-hidden', 'true');
      const thumb = document.createElement('span');
      thumb.className = 'process-frame-thumb';
      const img = document.createElement('img');
      img.src = node.dataUrl;
      img.alt = '';
      img.draggable = false;
      thumb.appendChild(img);
      const meta = document.createElement('span');
      meta.className = 'process-frame-meta';
      const label = document.createElement('span');
      label.className = 'process-frame-label';
      label.textContent = node.label;
      const time = document.createElement('span');
      time.className = 'process-frame-time';
      time.textContent = node.time;
      meta.append(label, time);
      button.append(pauseNote, dot, thumb, meta);
      button.onclick = () => {
        if (pendingResume) return;
        stopProcessPlayback();
        selectProcessNode(index);
      };
      button.onkeydown = event => {
        if (event.altKey || event.ctrlKey || event.metaKey) return;
        const buttons = [...$('processFrames').querySelectorAll('button[data-node-index]:not(:disabled)')];
        const current = buttons.indexOf(button);
        if (current < 0) return;
        let targetIndex = -1;
        if (event.key === 'ArrowRight') targetIndex = Math.min(buttons.length - 1, current + 1);
        else if (event.key === 'ArrowLeft') targetIndex = Math.max(0, current - 1);
        else if (event.key === 'Home') targetIndex = 0;
        else if (event.key === 'End') targetIndex = buttons.length - 1;
        if (targetIndex < 0) return;
        event.preventDefault();
        event.stopPropagation();
        buttons[targetIndex].focus();
      };
      return button;
    }));
    applyTimelineViewMode(timelineViewMode);
  } else syncProcessTimelineSelection();
}
function renderFrozenImage() {
  const frozen = activeFrozenFrame();
  const img = $('frozenFrame'), tools = $('processPreviewTools');
  if (!frozen) {
    img.hidden = true;
    img.removeAttribute('src');
    img.alt = '已固定的本次作答';
    tools.hidden = true;
    return;
  }
  const nodes = canUseReviewStageLayout() ? processNodes() : [];
  const selectedNode = previewProcessIndex !== null ? nodes[previewProcessIndex] : null;
  const src = selectedNode ? selectedNode.dataUrl : frozen.dataUrl;
  img.hidden = false;
  if (img.getAttribute('src') !== src) img.src = src;
  if (selectedNode) {
    const caption = `${selectedNode.label} · ${selectedNode.time}${selectedNode.pauseMs ? ` · 停顿 ${formatDurationText(selectedNode.pauseMs)}` : ''}`;
    $('processFrameCaption').textContent = caption;
    img.alt = `做题过程预览：${caption}`;
    tools.hidden = false;
  } else {
    img.alt = '已固定的本次作答';
    tools.hidden = true;
  }
}
function updateReviewStageLayout() {
  const collapsed = $('reviewPanel').classList.contains('is-collapsed');
  const inStage = canUseReviewStageLayout();
  const split = inStage && !collapsed;
  const showTimeline = inStage && !!activeProcess();
  const changed = document.body.classList.contains('review-stage') !== inStage ||
    document.body.classList.contains('review-stage-split') !== split ||
    document.body.classList.contains('has-process-timeline') !== showTimeline;
  document.body.classList.toggle('review-stage', inStage);
  document.body.classList.toggle('review-stage-split', split);
  document.body.classList.toggle('has-process-timeline', showTimeline);
  const stageToggle = $('toggleReviewStage');
  // Keep the same toggle (and keyboard focus) when the full-width picture takes its row.
  const panel = $('reviewPanel');
  const dock = inStage && collapsed ? stageToggle.parentElement : stage;
  if (panel.parentElement !== dock) {
    const focused = document.activeElement;
    dock.insertBefore(panel, dock === stage ? null : stageToggle);
    if (panel.contains(focused)) focused.focus({ preventScroll: true });
  }
  const expanded = reviewView.active && reviewStageExpanded;
  stageToggle.hidden = !reviewView.active;
  stageToggle.setAttribute('aria-pressed', String(expanded));
  const stageLabel = expanded ? '缩回浮窗' : '展开讲评';
  stageToggle.title = expanded ? '缩回浮窗' : '展开讲评视图';
  stageToggle.setAttribute('aria-label', stageToggle.title);
  stageToggle.querySelector('span').textContent = stageLabel;
  stageToggle.querySelector('use').setAttribute('href', expanded ? '#i-shrink' : '#i-expand');
  renderProcessTimeline(showTimeline);
  syncTimelineHeight();
  renderFrozenImage();
  if (changed) {
    updatePicture();
    updateReviewScroll();
  }
}
function syncTimelineHeight() {
  const timeline = $('processTimeline');
  const height = !timeline.hidden ? Math.ceil(timeline.getBoundingClientRect().height) : 0;
  if (height === lastTimelineHeight) return;
  lastTimelineHeight = height;
  stage.style.setProperty('--timeline-height', height + 'px');
  updatePicture();
}
function updateReviewScroll() {
  const copy = $('reviewCopy');
  const end = copy.scrollHeight - copy.clientHeight;
  const scrollable = copy.clientHeight > 0 && end > 1;
  copy.tabIndex = scrollable ? 0 : -1;
  $('reviewDetails').classList.toggle('has-more', scrollable && copy.scrollTop < end - 1);
}
function setReviewCollapsed(collapsed) {
  if (collapsed) clearProcessPreview();
  const toggle = $('toggleReview');
  const focused = document.activeElement;
  if (collapsed && $('reviewDetails').contains(focused)) toggle.focus({ preventScroll: true });
  $('reviewPanel').classList.toggle('is-collapsed', collapsed);
  $('reviewDetails').hidden = collapsed;
  $('reviewQuestion').hidden = collapsed || !reviewView.hasQuestion;
  $('reviewRetry').hidden = collapsed || reviewView.state !== 'error';
  $('reviewCompare').hidden = collapsed || !needsQuestion();
  if (reviewView.active && focused?.hidden && focused.closest('.review-actions')) toggle.focus();
  toggle.setAttribute('aria-expanded', String(!collapsed));
  toggle.title = collapsed ? '展开点评' : '收起点评';
  toggle.setAttribute('aria-label', toggle.title);
  toggle.querySelector('span').textContent = collapsed ? '展开' : '收起';
  toggle.querySelector('use').setAttribute('href', collapsed ? '#i-up' : '#i-down');
  updateReviewAction();
  renderAnswerTools();
  updateReviewStageLayout();
  updateReviewScroll();
}
function renderKnowledge(points) {
  const list = $('reviewKnowledge');
  if (list.contains(document.activeElement)) $('toggleReview').focus({ preventScroll: true });
  const items = points.map(point => {
    const item = document.createElement('li');
    item.textContent = point;
    return item;
  });
  list.replaceChildren(...items);
  const extra = items.slice(3);
  if (!extra.length) return;
  const control = document.createElement('li');
  control.className = 'knowledge-more';
  control.setAttribute('role', 'presentation');
  const toggle = document.createElement('button');
  toggle.type = 'button';
  toggle.id = 'toggleKnowledge';
  toggle.setAttribute('aria-controls', list.id);
  function showAll(expanded) {
    for (const item of extra) item.hidden = !expanded;
    toggle.setAttribute('aria-expanded', String(expanded));
    toggle.setAttribute('aria-label', expanded ? '收起更多知识点' : `展开其余 ${extra.length} 个知识点`);
    toggle.textContent = expanded ? '收起' : `+${extra.length}`;
  }
  showAll(false);
  toggle.onclick = () => {
    showAll(toggle.getAttribute('aria-expanded') !== 'true');
    updateReviewScroll();
  };
  control.append(toggle);
  // Keep the focused control in place when the remaining tags appear below it.
  list.insertBefore(control, extra[0]);
}
function needsQuestion() {
  return reviewView.state === 'complete' && !reviewView.hasQuestion &&
    /(?:补充|缺少|出示|提供|对照|拍到|看不到|没拍到|看不见|未见|需要|请拍|补拍).{0,10}(?:题干|原题|题目|题图|课件|PPT)|(?:原题|题干|题目).{0,6}(?:缺失|不全|缺少|未拍到)/i.test(reviewView.message);
}
function needsRetake() {
  return reviewView.verdict === 'uncertain' && !reviewView.strength && !needsQuestion() &&
    /模糊|反光|遮挡|看不清|拍清|靠近|对焦|更清楚|重新拍|未能识别|辨认|拍到作答|拍到作业|拍到笔迹|空白|看不到作答/.test(reviewView.message);
}
// Older school services may pass a labeled name or ID through. Reject the
// complete reply before either the review panel or board_state receives it.
function containsIdentity({ strength, nextStep, knowledgePoints }) {
  const fields = [strength, nextStep, ...(Array.isArray(knowledgePoints) ? knowledgePoints : [])];
  const text = fields.filter(field => typeof field === 'string').join(' ').normalize('NFKC');
  const compact = text.replace(/\s/g, '');
  return /(?:姓名|学号|手机号(?:码)?|电话(?:号码)?|身份证号(?:码)?)(?:[:=为]|是(?!否))/.test(compact) ||
    /姓名(?!拼写|书写|读音|格式|顺序|首字母|是否|的)(?:[\u3400-\u9fff]{2}|[A-Za-z]{2}|\p{Nd})/u.test(compact) ||
    /(?:学号|手机号(?:码)?|电话(?:号码)?|身份证号(?:码)?)\+?(?:[A-Za-z]{1,8}[-_]?)?\p{Nd}/u.test(compact);
}
function renderReview(view) {
  const wasActive = reviewView.active;
  const wasSelecting = reviewView.state === 'awaiting_selection';
  questionPreview = null;
  reviewView = view;
  if (!wasActive && view.active) {
    reviewStageExpanded = true;
    timelineViewMode = 'line';
  } else if (wasActive && !view.active) {
    comparing = false;
    if (document.activeElement?.closest('#reviewPanel, #processTimeline, #toggleReviewStage, #resumeReview'))
      $('stopVideo').focus({ preventScroll: true });
    reviewStageExpanded = false;
    clearWorkProcessUI();
  }
  if (view.active && (view.state === 'preparing' || view.state === 'analysing' ||
      (view.state === 'awaiting_selection' && !wasSelecting))) {
    clearProcessPreview();
  }
  syncReviewStageWindow();
  $('reviewPanel').hidden = !view.active;
  const verdict = $('reviewVerdict'), phase = view.processLabel || reviewPhases[view.state] || '';
  verdict.hidden = !view.title && !phase;
  verdict.dataset.tone = view.verdict || 'working';
  verdict.querySelector('use').setAttribute('href', reviewIcons[view.verdict] || '#i-clock');
  $('reviewTitle').textContent = view.title;
  $('reviewTitle').hidden = !view.title;
  $('reviewPhase').textContent = phase;
  $('reviewPhase').hidden = !phase;
  const busy = view.state === 'preparing' || view.state === 'analysing';
  $('reviewProgress').hidden = !busy;
  const messageNode = $('reviewMessage');
  if (view.state === 'complete' && (view.strength || view.nextStep)) {
    const blocks = [];
    if (view.strength) {
      const block = document.createElement('p');
      block.className = 'review-block';
      block.dataset.kind = 'strength';
      block.textContent = view.strength;
      blocks.push(block);
    }
    if (view.nextStep) {
      const block = document.createElement('p');
      block.className = 'review-block';
      block.dataset.kind = 'next-step';
      const chars = [...view.nextStep].length;
      block.dataset.length = chars <= 28 ? 'short' : chars <= 64 ? 'medium' : 'long';
      if (view.verdict) block.dataset.verdict = view.verdict;
      block.textContent = view.nextStep;
      blocks.push(block);
    }
    messageNode.replaceChildren(...blocks);
  } else {
    const process = activeProcess();
    messageNode.textContent = view.message || (busy && process ? `已固定终稿与 ${process.frames.length} 个过程节点。` : '');
  }
  renderKnowledge(view.knowledgePoints);
  $('reviewCopy').scrollTop = 0;
  setReviewCollapsed(wasActive && view.active && view.state !== 'preparing' && $('reviewPanel').classList.contains('is-collapsed'));
  if (view.active) status(view.frame ? '画面已固定' : '正在准备点评…', 'routine');
  else if (wasActive && pausedFrame) status('画面已定格', 'routine');
  else if (wasActive && hasVideo()) status('正在展示', 'routine');
  render();
}
function pictureChanged() { updatePicture(); syncPictureAspect(); }
let orientation = new VideoOrientation(video, pictureChanged);
const review = new ManagedReview((type, payload) => {
  if (type === 'review_requested' && controller && phoneShare) payload.allowPhoneQuestion = true;
  if (managed) send(type, payload);
}, renderReview, Date.now());
function render() {
  const live = hasVideo(), picture = live || !!retainsPhonePicture(), frozen = reviewView.frame || pausedFrame;
  const hadPicture = stage.matches('.has-video, .is-frozen');
  stage.classList.toggle('has-video', picture);
  stage.classList.toggle('is-frozen', !!frozen);
  updateReviewStageLayout();
  $('empty').hidden = picture || !!frozen;
  $('requestReview').hidden = reviewView.active;
  $('requestReview').disabled = !!pendingResume || !live && !pausedFrame;
  $('resumeReview').hidden = !reviewView.active;
  $('resumeReview').disabled = !!pendingResume;
  $('reviewQuestion').disabled = !!pendingResume || !reviewView.hasQuestion;
  $('reviewRetry').disabled = $('reviewCompare').disabled = !!pendingResume;
  updateReviewAction();
  const pauseLabel = pausedFrame ? '继续展示' : '定格画面';
  $('pauseVideo').hidden = reviewView.active;
  $('pauseVideo').disabled = !!pendingResume || (!live && !pausedFrame) || reviewView.active;
  $('pauseVideo').querySelector('span').textContent = pausedFrame ? '继续展示' : '定格';
  $('pauseVideo').setAttribute('aria-label', pauseLabel);
  $('pauseVideo').title = pauseLabel;
  $('pauseVideo').querySelector('use').setAttribute('href', pausedFrame ? '#i-play' : '#i-pause');
  renderAnswerTools();
  $('resetProcess').hidden = !managed || !!frozen || reviewView.active;
  $('resetProcess').disabled = !live || !!pausedFrame || reviewView.active;
  for (const id of ['rotateVideo', 'mirrorVideo']) {
    $(id).disabled = !live || !!pausedFrame || reviewView.active;
    $(id).hidden = !!pausedFrame || reviewView.active;
  }
  $('stopVideo').disabled = !stream && !connecting && selected !== 'phone' && !reviewView.active && !pausedFrame;
  $('startCamera').disabled = connecting;
  $('connectCamera').disabled = connecting;
  const visible = picture || !!frozen;
  updatePicture();
  syncPictureAspect();
  syncTimers();
  const workshopOnly = !visible && !reviewView.active;
  $('moreButton').hidden = workshopOnly;
  $('openWorkshopEmpty').hidden = !workshopOnly;
  $('sourceButton').hidden = !visible;
  if (workshopOnly) closePanel('more');
  const canHideControls = visible && !reviewView.active;
  $('toggleControls').hidden = !canHideControls;
  if (!canHideControls && document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  else if (!hadPicture && visible) showCleanPicture();
  else scheduleControlsHide();
  renderLiveProcess();
  syncStageFocus();
  publishBoard();
}
function invalidate(reason) {
  forgetSamples();
  invalidateWork(reason);
}
function invalidateWork(reason) {
  clearTimeout(pendingResume?.timer); pendingResume = null;
  pausedFrame = null; resetProcess(); review.invalidate(reason);
}
function publishBoard(force = false) {
  if (!controller || !controlConnected || !signal?.connected || selected !== 'phone' || pendingResume?.committing) return;
  // During release, audio and process bookkeeping run before the review has
  // finished clearing. Never attach its content to a new work item.
  if (reviewView.active && !pausedFrame) return;
  const phase = pendingResume ? 'resuming' : pausedFrame ? 'frozen' : !displayRequested ? 'preview_ready' : hasVideo() ? 'live' : 'starting';
  const collapsed = $('reviewPanel').classList.contains('is-collapsed');
  const state = { workItemId: processEpoch, phase, managed, resumeId: pendingResume?.id, hqId: highQuality?.id, generation: review.generation,
    ...(managed ? { boothTools: 1, allowPhoneQuestion: phoneShare, ...answerCapabilities(), focus: focusArea, sampleCount: samples.length, comparing,
      angle: pausedFrame?.rotation ?? orientation.angle, mirror: pausedFrame?.mirrored ?? orientation.mirror } : {}),
    audio: { enabled: phoneAudioEnabled, status: phoneAudioEnabled ? audioStatus?.state || 'waiting' : 'paused',
      notice: phoneAudioEnabled ? audioStatus?.message || (phoneAudio.context?.state === 'suspended' ? '请轻点白板展台以启用收音' : phoneAudio.active ? '等待本机识别' : '等待手机声音，请检查麦克风') : '' },
    review: reviewView.active ? { state: reviewView.state, collapsed,
      ...(!collapsed ? { title: reviewView.title, message: reviewView.message, verdict: reviewView.verdict, retake: needsRetake(),
        points: reviewView.knowledgePoints, label: reviewView.processLabel, reviewId: sharedQuestion()?.reviewId } : {}) } : null };
  const encoded = JSON.stringify(state);
  if (!force && lastState === encoded) return;
  if (lastState !== encoded) { lastState = encoded; ++stateVersion; }
  signal.send('board_state', { ...state, stateVersion });
}
function pairingList(items) {
  const dialog = $('approvePhone');
  pendingPhones = Array.isArray(items) ? items.filter(item => /^\d{4}$/.test(item.code) && /^[\w-]{43}$/.test(item.candidateId)).slice(0, 2) : [];
  $('pendingPhones').replaceChildren();
  if (!pendingPhones.length || controller || selected !== 'phone') { dialog.close(); return; }
  for (const { code, candidateId } of pendingPhones) {
    const row = document.createElement('div'), number = document.createElement('strong'), allow = document.createElement('button');
    number.textContent = code; allow.className = 'primary'; allow.type = 'button'; allow.textContent = '允许本次控制';
    allow.setAttribute('aria-label', `允许 ${code} 本次控制`);
    allow.onclick = () => {
      phoneShare = managed && $('shareQuestion').checked;
      if (signal?.send('auth_approve', { candidateId })) {
        if (managed) phoneAudio.resume();
        for (const button of $('pendingPhones').querySelectorAll('button')) button.disabled = true;
      }
    };
    row.append(number, allow); $('pendingPhones').append(row);
  }
  $('authorizePpt').hidden = $('questionConsent').hidden = !managed;
  if (!dialog.open) { dialog.showModal(); $('rejectPhones').focus(); }
}
function rejectPhones() {
  for (const { candidateId } of pendingPhones) signal?.send('auth_reject', { candidateId });
  $('shareQuestion').checked = phoneShare = false;
  pairingList([]);
}
$('approvePhone').oncancel = rejectPhones;
$('rejectPhones').onclick = rejectPhones;
$('authorizePpt').onclick = () => send('ppt_authorize', { generation: review.generation });
$('sessionShareQuestion').onchange = () => {
  if (!managed || !controller) return;
  phoneShare = $('sessionShareQuestion').checked;
  if (!phoneShare) questionPreview = null;
  publishBoard();
  if (reviewView.active) send('phone_question_share', { generation: review.generation, allowed: phoneShare });
};
$('revokePhone').onclick = () => {
  disconnectPhone('source-switch'); invalidate('已撤销手机控制'); clearStream();
  phoneArmed = false; preparePhone();
};
function canShareQuestion() {
  return managed && controller && controlConnected && phoneShare && selected === 'phone' &&
    displayRequested && !pendingResume && previewProcessIndex === null && !$('reviewPanel').classList.contains('is-collapsed') &&
    reviewView.state === 'awaiting_selection' && !!reviewView.reviewId &&
    pausedFrame?.processEpoch === processEpoch && reviewView.frame?.processEpoch === processEpoch;
}
function sharedQuestion() {
  const q = questionPreview;
  if (!q || !canShareQuestion() || q.reviewId !== reviewView.reviewId ||
      q.generation !== review.generation || q.workItemId !== processEpoch) return null;
  return q;
}
function refreshQuestionPreview() {
  // Only older hosts without work-bound invitations reuse the cached preview.
  if (reviewView.workItemId != null) questionPreview = null;
  publishBoard();
  if (!canShareQuestion()) return;
  if (reviewView.workItemId === processEpoch) {
    send('phone_question_share', { generation: review.generation, reviewId: reviewView.reviewId, workItemId: processEpoch });
  } else if (reviewView.workItemId == null) void sendPreview('question_preview', sharedQuestion());
}
async function sendPreview(kind, value) {
  const channel = sendPicture, workItemId = processEpoch;
  if (!channel || !value || !controller || !controlConnected) return;
  const question = kind === 'question_preview';
  const valid = () => channel === sendPicture && workItemId === processEpoch && controlConnected &&
    (question ? sharedQuestion() === value : value === pausedFrame);
  if (!valid()) return;
  const header = { kind, workItemId, ...(question ? { reviewId: value.reviewId, width: value.width, height: value.height } : {}) };
  try { const blob = await snapshot(value.dataUrl, kind); if (valid()) channel(header, blob, valid); } catch { /* Keep board controls. */ }
}
async function receiveHQ(header, blob) {
  const target = pausedFrame, request = highQuality;
  const valid = () => request && !request.completed && controller && controlConnected && pausedFrame === target && target && !reviewView.active &&
    !focusArea && !marking?.start &&
    header.workItemId === processEpoch && header.cmdId === request.id && highQuality === request && performance.now() <= request.until;
  if (!valid()) return;
  const bitmap = await createImageBitmap(blob);
  try {
    const { rotation, mirrored } = target;
    const w = rotation % 180 ? bitmap.height : bitmap.width, h = rotation % 180 ? bitmap.width : bitmap.height;
    if (!valid() || w > 1920 || h > 1920 || w < target.width || h < target.height || Math.abs(w / h - target.width / target.height) > .04) return;
    if (!sameHeldPage(target, bitmap) || !valid()) return;
    const png = encodeFramePng(bitmap, w, h, rotation, mirrored, document.createElement('canvas'), target);
    if (!png || !valid()) return;
    // This is still the same freeze. Keep its hqId stable for an in-flight review tap,
    // but never apply a second still to it.
    pausedFrame = Object.assign(png, { capturedAt: target.capturedAt, rotation, mirrored,
      processEpoch: target.processEpoch, ...(target.process ? { process: target.process } : {}) });
    request.completed = true;
    render(); void sendPreview('freeze_thumb', pausedFrame);
  } finally { bitmap.close(); }
}
function updateReviewAction() {
  const retake = !$('reviewDetails').hidden && needsRetake();
  const action = pendingResume ? '切换中…' : reviewView.busy ? '取消点评' : retake ? '重新拍摄' : '继续展示';
  $('resumeReview').querySelector('span').textContent = action;
  $('resumeReview').querySelector('use').setAttribute('href', reviewView.busy ? '#i-close' : retake ? '#i-camera' : '#i-play');
  $('resumeReview').title = reviewView.busy ? '取消点评，保留定格' : action;
}
function answerCapabilities() {
  const available = managed && !pendingResume && !marking?.start && !!(pausedFrame || hasVideo());
  const saved = samples.some(item => item.epoch === processEpoch);
  return {
    canFocus: available && !reviewView.active,
    canSave: available && !reviewView.busy && !comparing && !saved && samples.length < maxSamples && previewProcessIndex === null,
    canCompare: available && (!reviewView.active || reviewView.state === 'complete' && !comparing) &&
      !saved && samples.length > 0 && previewProcessIndex === null,
    canDismiss: available && !!pausedFrame && reviewView.active && !reviewView.busy,
    canPpt: available && reviewView.state === 'complete' && !reviewView.hasQuestion
  };
}
function renderAnswerTools() {
  const { canFocus, canSave, canCompare, canDismiss, canPpt } = answerCapabilities();
  $('selectFocus').hidden = !canFocus;
  $('selectFocus').querySelector('span').textContent = focusArea ? '取消框选' : '框选重点';
  $('dismissReview').hidden = !canDismiss;
  $('pptReview').hidden = !canPpt || !$('reviewCompare').hidden;
  $('comparisonTools').hidden = !managed || !!pendingResume || !!reviewView.busy;
  $('comparisonTools').querySelector('span').textContent = samples.length ? '作业对比 · ' + samples.length : '作业对比';
  $('sampleSave').disabled = !canSave;
  $('sampleSave').textContent = samples.some(item => item.epoch === processEpoch) ? '本份已加入' : '加入对比';
  $('sampleCompare').disabled = !canCompare;
  $('sampleClear').disabled = !samples.length || !!pendingResume || !!reviewView.busy;
  $('sampleBack').querySelector('span').textContent = '作业对比 ' + samples.length + ' / ' + maxSamples;
  $('sampleHint').textContent = samples.some(item => item.epoch === processEpoch)
    ? '点「继续展示」换下一份，再点「对比点评」。停止展示后清空。'
    : '请遮住姓名，只选同一道题。框选后只保留框内，停止展示后清空。';
  if ($('comparisonTools').hidden && !$('sampleTools').hidden) closePanel('more');
}
function displaySampleTools(open) {
  $('pictureTools').hidden = open;
  $('sampleTools').hidden = !open;
  $('comparisonTools').setAttribute('aria-expanded', String(open));
  $('morePanel').scrollTop = 0;
}
function forgetSamples() {
  clearTimeout(sampleTimer);
  sampleTimer = null;
  samples.length = 0;
}
function saveSample() {
  if (!answerCapabilities().canSave || (!pausedFrame && !freezeDisplay())) return false;
  const image = sampleImage(pausedFrame, focusArea);
  if (samples.some(item => item.image.dataUrl === image.dataUrl)) throw new Error('这份作业已加入，请换下一份。');
  highQuality = null;
  samples.push({ epoch: processEpoch, image });
  clearTimeout(sampleTimer);
  sampleTimer = setTimeout(expireSamples, 45 * 60 * 1000);
  render();
  hint('已加入对比。继续展示下一份作业后，可点「对比点评」。');
  return true;
}
function expireSamples() {
  if (pendingResume || reviewView.busy) {
    sampleTimer = setTimeout(expireSamples, 30000);
    return;
  }
  clearSamples();
}
function clearSamples() {
  if (!managed || pendingResume || reviewView.busy || !samples.length) return false;
  forgetSamples();
  if (comparing) review.invalidate('清空对比');
  render();
  hint('已清空对比作业。');
  return true;
}
function dismissReview() {
  if (!answerCapabilities().canDismiss) return false;
  review.invalidate('关闭点评');
  return true;
}
function comparePpt() {
  if (!answerCapabilities().canPpt) return false;
  clearProcessPreview();
  review.compare();
  return true;
}
function freezeDisplay(cmdId) {
  if (pausedFrame || reviewView.active || !hasVideo()) return false;
  pausedFrame = captureAnswer();
  if (managed) send('frame_held', { generation: review.generation, capturedAt: pausedFrame.capturedAt, workItemId: processEpoch });
  if (controller) {
    highQuality = { id: cmdId || crypto.randomUUID(), until: performance.now() + 3000 };
    clearPhoneFrameWait(); void sendPreview('freeze_thumb', pausedFrame);
  }
  render(); hint('画面已定格');
  if (managed && document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  return true;
}
function requestReview(withSamples = false) {
  if (!managed || pendingResume || marking?.start) return false;
  if (withSamples ? !answerCapabilities().canCompare : reviewView.active) return false;
  if (!pausedFrame && !freezeDisplay()) return false;
  cancelMarking();
  comparing = withSamples;
  highQuality = null; listenLesson = phoneAudioEnabled = false;
  review.request({ capturedAt: pausedFrame.capturedAt, selectedAt: Date.now() }, withSamples);
  return true;
}
function control(command) {
  if (!controller || !controlConnected || typeof command?.cmdId !== 'string' || !/^[\w-]{8,64}$/.test(command.cmdId)) return;
  const { cmdId, action, workItemId, baseStateVersion, payload } = command;
  if (commands.has(cmdId)) { signal.send('cmd_ack', commands.get(cmdId)); publishBoard(true); return; }
  let ok = false;
  if (workItemId === processEpoch && baseStateVersion === stateVersion && (!pendingResume || action === 'stop_display')) {
    try {
      switch (action) {
        case 'start_display': if (!displayRequested && !pausedFrame) { displayRequested = true; ok = true; } break;
        case 'freeze': ok = freezeDisplay(cmdId); break;
        case 'resume_live': if (pausedFrame && !pendingResume && !reviewView.busy) { resume(); ok = true; } break;
        case 'review_start': ok = requestReview(); break;
        case 'review_retry': if (reviewView.state === 'error' && pausedFrame) { $('reviewRetry').click(); ok = true; } break;
        case 'review_cancel': if (reviewView.busy) { review.invalidate('取消点评'); ok = true; } break;
        case 'focus_set':
          if (pausedFrame && !marking && answerCapabilities().canFocus && (payload?.focus === null || validFocus(payload?.focus))) {
            setFocusArea(payload.focus); ok = true;
          } break;
        case 'sample_save': ok = saveSample(); break;
        case 'samples_clear': ok = clearSamples(); break;
        case 'samples_compare': ok = requestReview(true); break;
        case 'review_dismiss': ok = dismissReview(); break;
        case 'review_ppt': ok = comparePpt(); break;
        case 'review_collapse':
          if (reviewView.state === 'complete' && typeof payload?.collapsed === 'boolean') {
            setReviewCollapsed(payload.collapsed); ok = true;
          } break;
        case 'audio_start': case 'audio_stop':
          if (managed && !reviewView.active && !pendingResume && (pausedFrame || hasVideo())) {
            listenLesson = false; phoneAudioEnabled = action === 'audio_start'; syncLessonAudio(); ok = true;
          } break;
        case 'select_question': {
          const q = sharedQuestion();
          if (!q || payload?.reviewId !== q.reviewId) break;
          const { x, y, width, height } = payload;
          if (![x, y, width, height].every(Number.isSafeInteger) || x < 0 || y < 0 || width <= 0 || height <= 0 || width > q.width - x || height > q.height - y) break;
          send('remote_selection', { generation: review.generation, reviewId: q.reviewId, x, y, width, height });
          questionPreview = null; reviewView.reviewId = null; ok = true; break;
        }
        case 'stop_display': phoneStopped(); ok = true; break;
      }
    } catch (error) { status(error.message, 'error'); }
  }
  publishBoard(true);
  const ack = { cmdId, ok, stateVersion };
  commands.set(cmdId, ack);
  if (commands.size > 64) commands.delete(commands.keys().next().value);
  signal.send('cmd_ack', ack);
}
function receivedFrame(recovered = false) {
  if (!video.videoWidth || !video.videoHeight) return;
  if (pendingResume && (!pendingResume.stream || pendingResume.stream !== stream)) return;
  const first = !framesReady;
  lastFrameAt = performance.now();
  framesReady = true;
  if (pendingResume) {
    // Publish only the finished swap, never an intermediate old-work/live or starting state.
    clearTimeout(pendingResume.timer); pendingResume.committing = true;
    pausedFrame = null;
    if (reviewView.active) review.invalidate('继续展示');
    resetProcess(); pendingResume = null;
  }
  if (managed && selected === 'phone' && !phoneSession &&
      !['disconnected', 'failed', 'closed'].includes(remote?.peer?.connectionState)) {
    phoneSession = {
      nextReportAt: lastFrameAt + phoneReportInterval, link: null, resolution: videoResolution(),
      fpsSamples: 0, fpsTotal: 0, minimumFps: null, bitrateSamples: 0, bitrateTotal: 0,
      sourceFps: null, senderFps: null, recoveryOffers: 0, recoveries: null,
      inbound: null, freezeCount: null, totalFreezesDuration: null, qualityLimitationReason: null, latest: null
    };
    if (!first) syncTimers();
  }
  if (first && selected === 'phone') {
    if (phoneRecovery) { render(); return; }
    clearPhoneFrameWait();
    if (!recovered && phoneFrameId !== null) signal?.send('state', { stage: 'frame-received', id: phoneFrameId });
  } else if (first) rememberCamera();
  if (first) {
    preferSource(selected);
    try { localStorage.setItem(lastSourceKey, selected); } catch { /* The current choice still works. */ }
    if (!pausedFrame && !reviewView.active) status('正在展示', 'routine');
    else if (recovered && $('status').classList.contains('error')) {
      status(reviewView.active ? (reviewView.frame ? '画面已固定' : '正在准备点评…') : '画面已定格', 'routine');
    }
    render();
    if (selected === 'phone' && !recovered) finishSourceStart();
  }
}
function stopWatchingFrames() {
  if (frameCallback !== null) video.cancelVideoFrameCallback?.(frameCallback);
  frameCallback = null;
}
function watchFrames(next) {
  stopWatchingFrames();
  framesReady = false; lastFrameAt = -Infinity;
  previousFrames = decodedFrames();
  if (video.requestVideoFrameCallback) {
    const received = () => {
      if (stream !== next) return;
      receivedFrame();
      frameCallback = video.requestVideoFrameCallback(received);
    };
    frameCallback = video.requestVideoFrameCallback(received);
  }
}
function clearStream(reason = 'disconnect') {
  cancelPhoneRecovery();
  finishPhoneSession(reason);
  stopWatchingFrames();
  framesReady = false; lastFrameAt = -Infinity;
  const previous = stream; stream = null; video.srcObject = null; phoneFrameId = null;
  activeLocalCamera = null;
  if (!pausedFrame && !reviewView.frame) updatePicture(1, 0, 0);
  // A remote replaceTrack reuses its receiving track; stopping it would prevent recovery.
  if (selected === 'local') stopTracks(previous);
  render();
}
function disconnectPhone(reason = 'disconnect', returnPhoneSummary = false) {
  const summary = finishPhoneSession(reason, returnPhoneSummary);
  ++transportEpoch;
  cancelPhoneRecovery();
  clearPhoneFrameWait();
  phoneStatsRequest?.finish(null);
  if (controller && reason !== 'disconnect') { revokedRoom = config?.room; signal?.send('auth_revoke'); }
  controller = controlConnected = displayRequested = phoneShare = false;
  lastState = ''; commands.clear(); sendPicture = questionPreview = highQuality = null;
  pairingList([]); $('shareQuestion').checked = $('sessionShareQuestion').checked = false;
  $('sessionConsent').hidden = $('revokePhone').hidden = true;
  signal?.send('pause', { resume: false });
  signal?.stop?.(); remote?.dispose?.(); remote?.close?.();
  signal = remote = null; transportKey = ''; publicStreaming = false;
  phoneAudioEnabled = false; syncLessonAudio();
  return summary;
}
function watchTrackEnd(next) {
  next.getVideoTracks().forEach(track => track.addEventListener('ended', () => {
    if (stream !== next || phoneRecovery) return;
    if (hostedCamera) { failHostedCamera(hostedCamera, '摄像头已断开，请重新连接。'); return; }
    if (!pausedFrame) invalidate('摄像头已断开');
    clearStream(); status('摄像头已断开，请重新连接。', 'error');
  }, { once: true }));
}
async function attach(next, epoch) {
  if (epoch !== operation || disposed) { stopTracks(next); return; }
  if (stream === next) return;
  if (stream) { if (!pausedFrame) invalidate('采集画面已改变'); clearStream(); }
  stream = next; video.srcObject = next; watchFrames(next); watchTrackEnd(next);
  try { await video.play(); }
  catch (error) { if (stream === next) { if (!pausedFrame) invalidate('画面播放失败'); clearStream(); } throw error; }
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
  const missing = current && current !== $('cameraSelect').value;
  feedback.classList.toggle('error', !devices.length || !!missing);
  feedback.textContent = !devices.length ? '未找到可用摄像头，接入后请刷新。' :
    missing ? '所选摄像头已不可用，请重新选择。' : '';
}
function showDevices(devices) {
  const select = $('cameraSelect'), current = select.value;
  select.replaceChildren(new Option('默认摄像头', ''), ...devices.map((device, index) => new Option(device.label || `摄像头 ${index + 1}`, device.id)));
  const preferred = !explicitCameraChoice && savedCameras[0] && matchingCamera(devices, savedCameras[0]);
  if (current && devices.some(device => device.id === current)) select.value = current;
  else if (preferred) select.value = preferred.id;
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
  button.title = name ? '切换设备，当前为' + name : '切换设备';
  button.setAttribute('aria-label', button.title);
  const icon = button.querySelector('.source-kind-icon use');
  if (icon) icon.setAttribute('href', selected === 'phone' ? '#i-phone' : '#i-camera');
}
function selectLocal() {
  if (selected !== 'local') {
    ++operation; invalidate('切换画面来源'); disconnectPhone('source-switch'); clearStream(); selected = 'local'; connecting = false;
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
  if (!pausedFrame) invalidate('摄像头已断开');
  clearStream();
  $('emptyTitle').textContent = '摄像头已断开';
  status(message, 'error');
}
async function prepareHostedOffer(peer) {
  try {
    preferVideoCodecs(peer.addTransceiver('video', { direction: 'recvonly' }));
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
    peer.ontrack = event => {
      if (event.receiver) tuneVideoReceiver(event.receiver);
      resolve(event.streams[0] || new MediaStream([event.track]));
    };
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
    capture.canSample = result.canSample === true;
    setSourceName(capture.label || '电脑 / USB');
    const reported = matchingCamera(hostedDevices, { id: result.deviceId || deviceId, label: capture.label });
    useLocalCamera(result.deviceId || reported?.id || deviceId, capture.label || reported?.label || '');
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
    const device = id ? { deviceId: { exact: id } } : {};
    let next;
    try {
      next = await navigator.mediaDevices.getUserMedia({ audio: false, video: { ...device, width: { ideal: 1920 }, height: { ideal: 1080 }, frameRate: { ideal: 24, max: 30 } } });
    } catch (error) {
      if (error.name !== 'OverconstrainedError' || epoch !== operation) throw error;
      next = await navigator.mediaDevices.getUserMedia({ audio: false, video: id ? device : true });
    }
    if (epoch !== operation) { stopTracks(next); return; }
    const track = next.getVideoTracks()[0];
    setSourceName(track?.label || '电脑 / USB');
    useLocalCamera(track?.getSettings?.().deviceId || id, track?.label || '');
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
    status('');
  }
  setSourceName('手机'); $('emptyTitle').textContent = '连接手机摄像头';
  $('localPanel').hidden = true; $('phonePanel').hidden = false;
  $('localSource').setAttribute('aria-pressed', 'false'); $('phoneSource').setAttribute('aria-pressed', 'true');
  if (config) applyConfig(config); refreshConfig(); render();
}
function clearPhoneFrameWait() {
  clearTimeout(phoneFrameTimer); phoneFrameTimer = null;
  if (phoneMediaError) {
    phoneMediaError = '';
    if (config && selected === 'phone') renderPhoneConfig(config);
  }
}
function showPhoneFrameError() {
  clearTimeout(phoneFrameTimer); phoneFrameTimer = null;
  if (phoneMediaError) return;
  phoneMediaError = '收不到手机画面。请检查网络，或改用手机系统相机扫码。';
  status(phoneMediaError, 'error');
  if (config) renderPhoneConfig(config);
}
function waitForPhoneFrame() {
  if (phoneFrameTimer !== null || phoneMediaError || hasVideo()) return;
  phoneFrameTimer = setTimeout(() => {
    phoneFrameTimer = null;
    if (selected === 'phone' && !hasVideo()) showPhoneFrameError();
  }, 11000);
}
function phoneProgress(message, live = false) {
  if ($('status').classList.contains('error')) return;
  status(message, live || stage.classList.contains('has-video') ? 'routine' : '');
}
function phoneStopped(message = '手机已停止展示。') {
  clearPhoneFrameWait();
  // A deliberate stop and the following track-end report can both arrive.
  // Brief signal loss follows phoneLost() instead and can retain the held page.
  const active = displayRequested || stream || pausedFrame || reviewView.active || samples.length || pendingResume;
  displayRequested = false;
  if (active) {
    invalidate('手机已停止展示');
    remote?.close();
    clearStream('phone-off');
  }
  status(message);
}
function phoneLost(message, reason = 'disconnect') {
  if (selected !== 'phone') return;
  clearPhoneFrameWait();
  phoneAudioEnabled = false;
  if (pendingResume) {
    clearTimeout(pendingResume.timer);
    pendingResume = null;
  }
  if (!pausedFrame && !reviewView.frame) invalidate('手机画面已中断');
  clearStream(reason); status(message, 'error');
}
function expirePhonePairing(message) {
  revokedRoom = config?.room;
  phoneArmed = false;
  phonePreparationError = message;
  disconnectPhone();
  invalidate(message);
  clearStream();
  renderPhoneConfig(config || {});
  status(message, 'error');
}
function receiveOrientation(payload) {
  const state = orientationState(payload?.state);
  if (!state || selected !== 'phone') return;
  const angle = orientation.angle;
  orientation.set(state);
  if (angle !== orientation.angle && !pausedFrame && !reviewView.frame) invalidateWork('手机画面方向改变');
}
function clearPhoneRecovery() {
  const recovery = phoneRecovery;
  phoneRecovery = null;
  clearTimeout(recovery?.timer);
  return recovery;
}
function cancelPhoneRecovery() {
  const recovery = clearPhoneRecovery();
  if (!recovery) return;
  recovery.video.onloadeddata = null;
  if (recovery.callback != null) recovery.video.cancelVideoFrameCallback(recovery.callback);
  recovery.video.srcObject = null;
  recovery.media.close();
}
function failPhoneRecovery() {
  const id = phoneRecovery?.id;
  if (id === undefined) return;
  cancelPhoneRecovery();
  signal?.send('state', { stage: 'recovery-rejected', id });
  if (hasVideo()) status('手机连接恢复失败，仍在展示原画面。', 'error');
  else if (retainsPhonePicture()) {
    framesReady = false;
    render();
    status('手机画面恢复失败，请检查网络或重新扫码。', 'error');
  } else {
    remote?.close();
    phoneLost('手机画面恢复失败，请检查网络或重新扫码。');
  }
}
function presentPhoneRecovery(recovery, nextStream) {
  const previousRemote = remote, previousVideo = video;
  const { state, mirror } = orientation;
  clearPhoneRecovery();
  recovery.video.onloadeddata = null;
  stopWatchingFrames();
  orientation.dispose();
  remote = recovery.media;
  video = recovery.video;
  video.id = previousVideo.id;
  previousVideo.replaceWith(video);
  stream = nextStream;
  phoneFrameId = recovery.id;
  phoneStatsRequest?.finish(null);
  if (phoneSession) phoneSession.inbound = null;
  orientation = new VideoOrientation(video, pictureChanged);
  orientation.mirror = mirror;
  orientation.set(state);
  watchFrames(nextStream);
  watchTrackEnd(nextStream);
  receivedFrame(true);
  previousVideo.srcObject = null;
  previousRemote.close();
}
function connectPhone(next) {
  disconnectPhone(); const token = transportEpoch, epoch = operation;
  const current = () => token === transportEpoch && selected === 'phone' && !disposed;
  const online = !!next.relayUrl;
  const receive = (nextStream, id = null) => {
    if (!current()) { stopTracks(nextStream); return; }
    if (pendingResume && id === pendingResume.offerId) pendingResume.stream = nextStream;
    const attached = attach(nextStream, epoch);
    if (stream === nextStream) phoneFrameId = online ? id : null;
    if (online && !pausedFrame) waitForPhoneFrame();
    attached.catch(error => {
      if (!current()) return;
      if (online) showPhoneFrameError();
      else status(error.message, 'error');
    });
  };
  const onState = state => { if (current() && ['failed', 'disconnected', 'closed'].includes(state)) phoneLost('手机连接中断，请保持手机页面打开。'); };
  if (next.publicPhone?.enabled) {
    remote = new PublicReceiver(next, api, {
      prepared(value) { if (current()) { config = value; renderPhoneConfig(value); } },
      open() { if (current()) { signal.send('ready'); phoneProgress('手机已连接，等待画面…'); } },
      stream(value) { if (current() && publicStreaming) receive(value); },
      message(message) {
        if (!current()) return;
        if (message.type === 'media-stats') return receivePhoneStats(message.payload);
        if (message.type === 'orientation') return receiveOrientation(message.payload);
        if (message.type !== 'state' || !message.payload) return;
        const value = message.payload;
        if (value.requestStart) { signal.send('ready'); return; }
        const phase = value.report?.stage || value.stage;
        const failed = phoneFailureStages.has(phase);
        if (phase === 'switching') {
          if (!pausedFrame && !reviewView.frame) invalidate('手机摄像头已切换');
        }
        else {
          const wasStreaming = publicStreaming;
          publicStreaming = !failed && !!value.streaming;
          if (failed) phoneLost(value.message || '手机未能展示，请检查摄像头权限。');
          else if (!publicStreaming && wasStreaming) { if (!pausedFrame || phase === 'stopped') invalidate('手机画面已停止'); clearStream('phone-off'); status(value.message || '手机已停止展示。'); }
          else {
            if (publicStreaming && remote.stream) receive(remote.stream);
            if (value.message) phoneProgress(value.message, phase === 'live');
          }
        }
        if (value.report) fetch(api('/api/public-phone/state?generation=' + encodeURIComponent(next.publicPhone.generation)), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(value.report) }).catch(() => {});
      }, state: onState, error(error) { if (current()) { phoneLost(error.message); $('phoneStatus').textContent = error.message; } }
    });
    signal = { send(type, payload) { return remote?.send(type, payload); }, stop() {} };
  } else {
    let paired = false;
    const ready = () => signal.send('ready', { ...(online ? { frameAck: true, softRecovery: true } : {}), phoneAudio: managed });
    const makePeer = onStream => {
      const media = new MediaPeer(next, signal, {
        stream: onStream,
        channel(channel, peer) {
          const valid = () => current() && controller && peer === remote?.peer;
          const transfer = mediaChannel(channel, false, valid, receiveHQ, () => {
            sendPicture = transfer;
            void sendPreview('freeze_thumb', pausedFrame);
            if (phoneShare) void sendPreview('question_preview', questionPreview);
          });
        },
        audio(track, peer) {
          if (!current() || !managed) return;
          phoneAudioTracks.set(peer, track);
          for (const event of ['mute', 'unmute', 'ended']) track.addEventListener(event, syncLessonAudio);
          syncLessonAudio();
        },
        state(state) {
          if (!current()) return;
          if (remote !== media) {
            if (phoneRecovery?.media === media && ['failed', 'closed'].includes(state)) failPhoneRecovery();
            return;
          }
          if (!online) onState(state);
          else {
            if (!phoneRecovery && ['disconnected', 'failed', 'closed'].includes(state)) finishPhoneSession('disconnect');
            if (!document.hidden && ['connected', 'disconnected', 'failed'].includes(state)) refreshConfig();
          }
          syncLessonAudio();
        }
      });
      return media;
    };
    async function recover(payload) {
      const { id, description } = payload;
      if (typeof id !== 'string' || id === remote.id || id === phoneRecovery?.id) return;
      if (!description || !retainsPhonePicture() || phoneRecovery) {
        signal.send('state', { stage: 'recovery-rejected', id });
        return;
      }
      if (phoneSession) {
        ++phoneSession.recoveryOffers;
        phoneSession.recoveries = Math.max(phoneSession.recoveryOffers, phoneSession.recoveries ?? 0);
      }
      const replacement = document.createElement('video');
      replacement.autoplay = replacement.muted = replacement.playsInline = true;
      const recovery = { id, video: replacement, deadline: Date.now() + RECOVERY_FRAME_TIMEOUT_MS };
      const pending = () => current() && phoneRecovery === recovery;
      const media = recovery.media = makePeer((nextStream, streamId) => {
        if (remote === media) { receive(nextStream, streamId); return; }
        if (!pending() || streamId !== id || replacement.srcObject ||
            !nextStream.getVideoTracks().some(track => track.readyState === 'live')) return;
        const present = () => {
          if (!pending() || recovery.stream || !replacement.videoWidth ||
              !nextStream.getVideoTracks().some(track => track.readyState === 'live')) return;
          if (Date.now() >= recovery.deadline) { failPhoneRecovery(); return; }
          recovery.stream = nextStream;
          if (!signal.send('state', { stage: 'recovery-frame', id })) failPhoneRecovery();
        };
        if (replacement.requestVideoFrameCallback) recovery.callback = replacement.requestVideoFrameCallback(present);
        else replacement.onloadeddata = present;
        replacement.srcObject = nextStream;
        replacement.play().catch(() => { if (pending()) failPhoneRecovery(); });
      });
      media.iceRefreshedAt = remote.iceRefreshedAt;
      // The sender can gather ICE before sending its offer. Move only this offer's queued candidates.
      if (remote.pending.has(id)) {
        media.pending.set(id, remote.pending.get(id));
        remote.pending.delete(id);
      }
      phoneRecovery = recovery;
      recovery.timer = setTimeout(() => { if (pending()) failPhoneRecovery(); }, RECOVERY_FRAME_TIMEOUT_MS);
      try { await media.acceptOffer(payload); }
      catch { if (pending()) failPhoneRecovery(); }
    }
    function decideRecovery(phase, id) {
      if (typeof id !== 'string') return;
      if (phoneFrameId === id && remote.id === id) {
        signal.send('state', { stage: 'frame-received', id });
        return;
      }
      const recovery = phoneRecovery;
      if (recovery?.id !== id) { signal.send('state', { stage: 'recovery-rejected', id }); return; }
      if (phase !== 'recovery-switch' || Date.now() >= recovery.deadline ||
          !recovery.stream?.getVideoTracks().some(track => track.readyState === 'live') ||
          !signal.send('state', { stage: 'frame-received', id })) {
        failPhoneRecovery();
        return;
      }
      presentPhoneRecovery(recovery, recovery.stream);
    }
    signal = new Signal(next, 'viewer', {
      open() { if (current()) phoneProgress('等待手机扫码连接。'); },
      async message(message) {
        if (!current()) return;
        if (message.type === 'auth_request') { pairingList(message.payload); return; }
        if (message.type === 'auth_active') {
          controller = true; pairingList([]);
          if (message.payload?.iceServers) next.iceServers = message.payload.iceServers;
          $('revokePhone').hidden = false; renderPhoneConfig(next); closePanel('source');
          if (!pausedFrame) status('手机已连接，请在手机上点「开始展示」。');
          return;
        }
        if (message.type === 'control_cmd') { control(message.payload); return; }
        if (message.type === 'peer') {
          controlConnected = controller && !!message.present;
          if (message.present) { paired = true; ready(); publishBoard(true); }
          else if (paired) { remote.close(); phoneLost('等待手机重新连接。'); }
        }
        else if (message.type === 'offer') {
          if (next.requireApproval && (!controller || !displayRequested)) return;
          if (controller) {
            if (pendingResume) {
              if (message.payload?.resumeId !== pendingResume.id) return;
              pendingResume.offerId = message.payload.id;
            } else if (message.payload?.resumeId || !!pausedFrame !== !!message.payload?.suspended) return;
          }
          if (online && message.payload?.recovery === true) { await recover(message.payload); return; }
          cancelPhoneRecovery();
          if (online && !pausedFrame) {
            phoneProgress('正在连接手机画面…');
            waitForPhoneFrame();
          }
          const media = remote;
          try { await media.acceptOffer(message.payload); }
          catch (error) { if (current() && remote === media && media.id === message.payload?.id) throw error; }
        }
        else if (message.type === 'candidate') {
          const media = phoneRecovery && message.payload?.id === phoneRecovery.id ? phoneRecovery.media : remote;
          await media.candidate(message.payload);
        }
        else if (message.type === 'orientation') receiveOrientation(message.payload);
        else if (message.type === 'media-stats') receivePhoneStats(message.payload);
        else if (message.type === 'state' && message.payload) {
          const { requestStart, stage: phase, streaming, message: caption, id } = message.payload;
          if (requestStart) ready();
          else if (phase === 'phone-audio' && !controller) { phoneAudioEnabled = message.payload.enabled === true; syncLessonAudio(); }
          else if (online && (phase === 'recovery-switch' || phase === 'recovery-cancel')) decideRecovery(phase, id);
          else if (phase === 'switching') { cancelPhoneRecovery(); if (!pausedFrame && !reviewView.frame) invalidate('手机摄像头已切换'); }
          else if (online && phase === 'transport-error') {
            if (phoneRecovery) failPhoneRecovery();
            else if (!hasVideo()) { finishPhoneSession('disconnect'); showPhoneFrameError(); }
          }
          else if (controller && phase === 'stopped' && streaming === false) phoneStopped(caption || '手机已停止展示。');
          else if (phoneFailureStages.has(phase) || streaming === false) {
            remote.close(); phoneLost(caption || '手机已停止展示。', phoneFailureStages.has(phase) ? 'disconnect' : 'phone-off');
          }
          else if (!phoneRecovery && !(online && phase === 'connecting' && retainsPhonePicture())) {
            if (online && !pausedFrame && streaming === true && phase === 'connecting') waitForPhoneFrame();
            if (caption && !(controller && pausedFrame) && !(online && phase === 'live' && (pausedFrame || reviewView.active))) phoneProgress(caption, phase === 'live');
          }
        }
      },
      validate: next.iceRefreshUrl ? () => readJson(next.iceRefreshUrl, { cache: 'no-store', signal: AbortSignal.timeout(5000) }) : undefined,
      lost() { if (current()) { controlConnected = false; pairingList([]); remote.close(); phoneLost('手机连接中断，正在重连…'); } },
      replaced() { if (current()) expirePhonePairing('本次配对已结束，请重新连接手机。'); },
      error(error) {
        if (!current()) return;
        if (error.status === 401) expirePhonePairing('本次配对已失效，请重新扫码。');
        else { remote.close(); phoneLost(error.message); }
      }
    });
    remote = makePeer(receive);
  }
}
function configIdentity(value) { return JSON.stringify([value.room, value.key, value.signalUrl, value.iceRefreshUrl ? null : value.iceServers,
  value.iceRefreshUrl, value.publicPhone?.enabled, value.publicPhone?.generation]); }
function applyConfig(next) {
  config = next;
  if (selected !== 'phone') return;
  if (revokedRoom && next.room === revokedRoom) {
    if (!phonePreparing && !phonePreparationError) { phoneArmed = false; preparePhone(); }
    return;
  }
  if (!phoneArmed && !phonePreparing && !phoneAutoAttempted) {
    phoneArmed = !!(next.relayUrl || (!next.onlineServiceConfigured &&
      (next.equipment?.certificateReady || next.equipment?.phonePreparation || next.publicPhone?.enabled)));
    if (!phoneArmed) { preparePhone(); return; }
  }
  const identity = configIdentity(next);
  if (phoneArmed && !phonePreparing && !phonePreparationError &&
      (!next.onlineServiceConfigured || next.relayUrl) && identity !== transportKey) {
    if (transportKey) { invalidate('手机配对已更新'); clearStream(); }
    connectPhone(next); transportKey = identity;
  }
  renderPhoneConfig(next);
}
function qr(id, figure, url, revision, visible) {
  visible = visible && !failedQr.has(id);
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
  const online = !!next.relayUrl, legacy = !online && !next.onlineServiceConfigured;
  $('phonePanel').toggleAttribute('data-online', !legacy);
  const error = phonePreparationError || (legacy && (next.publicPhone?.error || connection.error || (preparation?.status === 'failed' ? preparation.message : '')));
  const available = phoneArmed && !phonePreparing && !!next.networkAvailable && (online || legacy) && !next.connectionAssessment?.switching && !error;
  const cameraReady = available && (!next.publicPhone?.enabled || !!next.publicPhone.ready);
  const identity = JSON.stringify([next.joinUrl, next.qrUrl, next.wifiQrUrl, next.publicPhone?.generation, next.equipment?.cameraHost, connection.ssid]);
  if (identity !== qrIdentity) { qrIdentity = identity; qrRevision++; failedQr.clear(); }
  qr('phoneQr', 'cameraFigure', next.qrUrl, qrRevision, !controller && cameraReady && !!next.qrUrl);
  qr('wifiQr', 'wifiFigure', next.wifiQrUrl, qrRevision, !controller && legacy && available && !!connection.ssid && !!connection.ready && !!next.wifiQrUrl);
  const qrError = failedQr.size && '二维码未能加载，请点重试。';
  const phoneStatus = $('phoneStatus');
  const message = error || qrError || phoneMediaError || (phonePreparing ? '正在生成二维码…' : cameraReady ?
    (online ? '微信或相机扫码，手机可用 Wi-Fi 或 5G。' : connection.ssid ? `Wi-Fi · ${connection.ssid}` : '连接同一网络后扫码。') : legacy && preparation?.message || '');
  if (phoneStatus.textContent !== message) phoneStatus.textContent = message;
  phoneStatus.classList.toggle('error', !!(error || qrError || phoneMediaError));
  const prepare = $('preparePhone'), readyCode = cameraReady && !!next.qrUrl && !qrError;
  $('revokePhone').hidden = !controller;
  $('sessionConsent').hidden = !managed || !controller;
  $('sessionShareQuestion').checked = phoneShare;
  prepare.hidden = controller;
  if (controller) phoneStatus.textContent = controlConnected ? '本次手机已授权' : '等待原手机重新连接';
  prepare.disabled = phonePreparing;
  prepare.classList.toggle('primary', !readyCode);
  prepare.classList.toggle('secondary', readyCode);
  prepare.classList.toggle('wide', !readyCode);
  prepare.textContent = phonePreparing ? '正在准备…' : readyCode ? '刷新二维码' : error || qrError ? '重试' : '获取二维码';
  updateQrSteps();
}
async function refreshConfig() {
  if (configPending || disposed) return;
  configPending = true;
  const revision = configRevision;
  try {
    const next = await readJson(api('/api/desktop'), { cache: 'no-store', signal: AbortSignal.timeout(5000) });
    if (revision === configRevision) applyConfig(next);
    if (!window.booth.ready) {
      window.booth.ready = true;
      send('ready');
    }
  } catch (error) {
    if (revision !== configRevision) return;
    if (!config && selected !== 'phone') status(error.message, 'error');
    if (selected === 'phone' && !phonePreparing) {
      $('cameraFigure').hidden = true; $('wifiFigure').hidden = true;
      if (!phonePreparationError) {
        $('phoneStatus').textContent = '连接信息未能更新，请点重试。';
        $('phoneStatus').classList.add('error');
        $('preparePhone').textContent = '重试';
      }
      updateQrSteps();
    }
  } finally { configPending = false; }
}
function captureAnswer() {
  const frame = captureFrame(video, { rotation: orientation.angle, mirrored: orientation.mirror, lastFrameAt });
  const process = managed && recorder.snapshot(video, frame);
  if (managed) frame.processEpoch = processEpoch;
  if (process) frame.process = process;
  return frame;
}
function freezeFrame(payload) {
  if (!managed) throw new Error('请从创意工坊启动 AI 点评。');
  if (pendingResume) throw new Error('正在换作业，原点评已失效。');
  review.requireCurrent(payload);
  if (review.frame) {
    if (payload.supportsReviewContext === true) return review.frame;
    if (review.frame.focus || review.frame.comparisons) throw new Error('请更新教室端后再使用框选或对比点评。');
    const legacy = { ...review.frame };
    delete legacy.detail;
    return legacy;
  }
  if (payload.acceptHeldFrame === true) {
    if (!pausedFrame) throw new Error('定格画面已变化，请重新定格后点评。');
    return review.freeze(reviewAnswer(pausedFrame, payload.supportsReviewContext === true, focusArea,
      comparing ? samples.map(item => item.image) : []), payload);
  }
  if (pausedFrame) throw new Error('请重新点击 AI 点评，确认当前定格作答。');
  if (!hasVideo()) throw new Error('当前没有新鲜画面，请等待摄像头恢复后重试。');
  return review.freeze(reviewAnswer(captureAnswer(), payload.supportsReviewContext === true, null, []), payload);
}
function resume() {
  clearProcessPreview();
  if (pausedFrame && (controller || !hasVideo())) {
    if (pendingResume) return;
    if (!controller && !stream) { status('还没有新画面，已保留原作业。请检查摄像头。', 'error'); return; }
    if (controller && !controlConnected) { status('手机已断开，重连后可继续展示。', 'error'); return; }
    listenLesson = phoneAudioEnabled = false;
    highQuality = null;
    pendingResume = { id: crypto.randomUUID(), stream: controller ? null : stream, timer: setTimeout(() => {
      pendingResume = null; render(); status('未收到新画面，已保留原作业。请重试。', 'error');
    }, 10000) };
    if (reviewView.busy) review.invalidate('继续展示');
    framesReady = false; render(); status('正在切换下一份作业…'); publishBoard(true);
    return;
  }
  pausedFrame = null;
  resetProcess();
  if (reviewView.active) review.resume();
  render();
  if (hasVideo()) status('正在展示', 'routine');
  else status('等待新画面。');
  showCleanPicture();
}
function stop(options) {
  const { reason = 'stop', returnPhoneSummary = false } = options ?? {};
  finishLocalCameraAccess(null); closeHostedCamera();
  ++operation; connecting = false; invalidate('停止展示');
  const phoneSummary = disconnectPhone(reason, returnPhoneSummary);
  clearStream();
  selected = 'local'; phoneArmed = false; phonePreparing = false; phoneAutoAttempted = false; phonePreparationError = '';
  setSourceName(); $('emptyTitle').textContent = '选择画面来源';
  $('cameraFigure').hidden = $('wifiFigure').hidden = true;
  updateQrSteps();
  closePanel('source'); closePanel('more'); status('展示已停止，摄像头已释放。'); render();
  return returnPhoneSummary && phoneSummary ? { phoneSummary } : {};
}
function openPanel(name, trigger = $(name + 'Button')) {
  if (document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  closePanel(name === 'source' ? 'more' : 'source');
  $(name + 'Panel').hidden = false; $(name + 'Button').setAttribute('aria-expanded', 'true');
  if (name === 'source') {
    send('window', { action: 'source_panel', open: true });
    sourceTrigger = trigger;
    for (const id of ['choosePhone', 'chooseCamera']) $(id).setAttribute('aria-expanded', 'true');
    $(selected + 'Source').focus();
    if (selected === 'phone') refreshConfig();
    syncTimers();
  } else {
    displaySampleTools(false);
    $('pictureTools').querySelector('button:not(:disabled, [hidden])')?.focus();
  }
  scheduleControlsHide();
}
function closePanel(name, focus = false) {
  const panel = $(name + 'Panel'), trigger = $(name + 'Button');
  if (panel.hidden) return;
  panel.hidden = true;
  trigger.setAttribute('aria-expanded', 'false');
  if (name === 'source') {
    send('window', { action: 'source_panel', open: false });
    for (const id of ['choosePhone', 'chooseCamera']) $(id).setAttribute('aria-expanded', 'false');
    if (focus) (sourceTrigger && !sourceTrigger.closest('[hidden]') ? sourceTrigger : trigger.hidden ? $('chooseCamera') : $('moreButton')).focus();
    sourceTrigger = null;
    syncTimers();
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
  return !!(focused?.matches(':focus-visible') && (focused === stage || focused.closest('.topbar, #toolbar, #resizeGrip')));
}
function syncStageFocus() {
  stage.tabIndex = stage.matches('.has-video, .is-frozen') && !document.body.classList.contains('controls-collapsed') ? 0 : -1;
}
function scheduleControlsHide() {
  clearTimeout(controlsTimer);
  if (document.body.classList.contains('controls-collapsed') || !canHideControls() ||
      pausedFrame || windowPointer || picturePointers.size || hasControlFocus()) return;
  controlsTimer = setTimeout(() => setControlsCollapsed(true), controlsDelay);
}
function showCleanPicture() {
  if (canHideControls() && !pausedFrame && !windowPointer && !picturePointers.size) setControlsCollapsed(true);
}
function setControlsCollapsed(collapsed) {
  const toggle = $('toggleControls');
  const focusedTool = document.activeElement?.closest('.topbar, .toolbar');
  document.body.classList.toggle('controls-collapsed', collapsed);
  document.querySelector('.source-and-window').inert = collapsed;
  $('toolbar').inert = collapsed && !managed;
  syncStageFocus();
  const label = collapsed ? '显示展台工具栏' : '隐藏工具栏';
  toggle.title = label;
  toggle.setAttribute('aria-label', label);
  toggle.setAttribute('aria-expanded', String(!collapsed));
  toggle.querySelector('use').setAttribute('href', collapsed ? '#i-show-tools' : '#i-hide-tools');
  if (collapsed && focusedTool) toggle.focus();
  renderLiveProcess();
  scheduleControlsHide();
}
$('sourceButton').onclick = () => {
  if (!$('sourcePanel').hidden) { closePanel('source', true); return; }
  selected === 'phone' ? selectPhone() : selectLocal();
  openPanel('source', $('moreButton'));
  if (selected === 'local') listDevices();
};
$('closeSource').onclick = () => closePanel('source', true);
$('localSource').onclick = () => { selectLocal(); listDevices(); };
$('phoneSource').onclick = selectPhone;
$('choosePhone').onclick = () => { selectPhone(); openPanel('source', $('choosePhone')); };
$('chooseCamera').onclick = () => { selectLocal(); openPanel('source', $('chooseCamera')); listDevices(); };
$('startCamera').onclick = $('connectCamera').onclick = startCamera;
$('cameraSelect').onchange = () => { explicitCameraChoice = true; updateCameraCaption(); };
$('refreshDevices').onclick = listDevices;
function preparePhone() {
  if (phonePreparing) return;
  if (phoneMediaError) status('');
  clearPhoneFrameWait();
  phoneAutoAttempted = true;
  if (!window.chrome?.webview) { phonePreparationError = '请从视频展台窗口准备手机连接。'; renderPhoneConfig(config || {}); return; }
  phonePreparing = true; phonePreparationError = ''; qrIdentity = undefined; renderPhoneConfig(config || {}); send('prepare_phone');
}
$('preparePhone').onclick = preparePhone;
for (const id of ['phoneQr', 'wifiQr']) $(id).onerror = () => {
  if (!$(id).hasAttribute('src')) return;
  failedQr.add(id);
  renderPhoneConfig(config || {});
};
$('wifiStep').onclick = () => showQrStep('wifi');
$('cameraStep').onclick = () => showQrStep('camera');
$('moreButton').onclick = () => {
  if (!$('sourcePanel').hidden) closePanel('source', true);
  else if ($('morePanel').hidden) openPanel('more');
  else closePanel('more', true);
};
$('comparisonTools').onclick = () => { displaySampleTools(true); $('sampleBack').focus(); };
$('sampleBack').onclick = () => { displaySampleTools(false); $('comparisonTools').focus(); };
for (const [id, action] of Object.entries({
  sampleSave: saveSample, sampleCompare: () => requestReview(true), sampleClear: clearSamples,
  dismissReview, pptReview: comparePpt
})) $(id).onclick = () => {
  closePanel('more', true);
  try { action(); } catch (error) { status(error.message, 'error'); }
};
$('selectFocus').onclick = () => {
  closePanel('more', true);
  if (!answerCapabilities().canFocus) return;
  if (focusArea) { setFocusArea(null); return; }
  try {
    if (!pausedFrame && !freezeDisplay()) return;
    updatePicture(1, 0, 0);
    setFocusArea({ x: 2500, y: 2500, width: 5000, height: 5000 });
    $('focusBox').focus({ preventScroll: true });
    hint('方向键移动，Shift + 方向键调整大小，回车确认。也可长按拖动重画。');
  } catch (error) { status(error.message, 'error'); }
};
$('pauseVideo').onclick = () => {
  try {
    if (reviewView.active || pendingResume) return;
    if (pausedFrame) resume();
    else freezeDisplay();
  }
  catch (error) { status(error.message, 'error'); }
};
$('resetProcess').onclick = () => { resetProcess(); closePanel('more', true); };
$('listenLesson').onclick = () => {
  if (phoneLessonEnabled()) return;
  listenLesson = !listenLesson;
  render();
};
document.addEventListener('click', () => {
  if (managed && selected === 'phone') phoneAudio.resume();
});
$('rotateVideo').onclick = () => {
  if (selected !== 'phone' || !signal?.send('orientation', { action: 'rotate' })) {
    orientation.rotate(); invalidateWork('画面方向改变'); rememberCamera();
  }
  closePanel('more', true);
};
$('mirrorVideo').onclick = () => {
  orientation.mirror = !orientation.mirror;
  orientation.refresh(); invalidateWork('画面镜像改变');
  $('mirrorVideo').setAttribute('aria-pressed', String(orientation.mirror));
  rememberCamera(); closePanel('more', true);
};
$('requestReview').onclick = () => {
  if (!managed) { status('请从创意工坊启动 AI 点评。'); return; }
  try { if (!requestReview()) status('等待摄像头恢复后再点评。', 'error'); } catch (error) { status(error.message, 'error'); }
};
$('resumeReview').onclick = () => {
  if (pendingResume || !reviewView.active) return;
  if (reviewView.busy) review.invalidate('取消点评');
  else resume();
};
$('reviewQuestion').onclick = () => { if (!pendingResume) review.question(); };
$('reviewRetry').onclick = () => {
  if (pendingResume) return;
  clearProcessPreview();
  review.retry(pausedFrame ? { capturedAt: pausedFrame.capturedAt, selectedAt: Date.now() } : undefined);
};
$('reviewCompare').onclick = comparePpt;
$('toggleReview').onclick = () => {
  setReviewCollapsed(!$('reviewPanel').classList.contains('is-collapsed'));
  refreshQuestionPreview();
};
$('toggleReviewStage').onclick = () => {
  if (!reviewView.active) return;
  const next = !reviewStageExpanded;
  reviewStageExpanded = next;
  reviewStageSent = next;
  if (!next) clearProcessPreview();
  send('window', { action: 'review_stage', open: next });
  updateReviewStageLayout();
};
$('playProcess').onclick = toggleProcessPlayback;
$('processReturnFinal').onclick = () => clearProcessPreview({ restoreFocus: true });
$('toggleTimelineGrid').onclick = () => {
  if ($('processTimeline').hidden) return;
  applyTimelineViewMode(timelineViewMode === 'line' ? 'thumbs' : 'line', { preserveFocus: true });
};
const onWindowResize = () => {
  if (reviewView.active) {
    updateReviewStageLayout();
    if (!$('processTimeline').hidden) syncProcessTimelineSelection(true);
  }
};
window.addEventListener('resize', onWindowResize);
$('reviewCopy').addEventListener('scroll', updateReviewScroll);
const reviewObserver = new ResizeObserver(updateReviewScroll);
reviewObserver.observe($('reviewCopy'));
const timelineObserver = new ResizeObserver(syncTimelineHeight);
timelineObserver.observe($('processTimeline'));
const mediaFrameObserver = new ResizeObserver(entries => {
  const rect = entries[0]?.contentRect;
  if (!rect) return;
  const w = Math.round(rect.width), h = Math.round(rect.height);
  if (w === lastMediaBoxWidth && h === lastMediaBoxHeight) return;
  lastMediaBoxWidth = w;
  lastMediaBoxHeight = h;
  updatePicture();
});
mediaFrameObserver.observe(mediaFrame);
$('stopVideo').onclick = () => { stop(); $('startCamera').focus(); };
$('openWorkshop').onclick = $('openWorkshopEmpty').onclick = () => { send('open_workshop'); closePanel('more', true); };
$('toggleControls').onclick = () => {
  if (document.body.classList.contains('controls-collapsed')) setControlsCollapsed(false);
  else if (canHideControls()) setControlsCollapsed(true);
};
function updatePicture(scale = view.scale, x = view.x, y = view.y) {
  const available = stage.matches('.has-video, .is-frozen');
  const size = displayedPictureSize();
  const fills = view.update(available ? scale : 1, available ? x : 0, available ? y : 0, size);
  stage.classList.toggle('fills-picture', available && fills && !document.body.classList.contains('review-stage'));
  drawFocus();
  const zoomed = view.scale > 1;
  mediaPlane.classList.toggle('zoomed', zoomed);
  $('pictureZoom').hidden = !available;
  const reset = $('zoomReset');
  const resetFocused = reset === document.activeElement;
  reset.disabled = !zoomed;
  if (resetFocused && reset.disabled) $('zoomIn').focus();
  const badge = $('zoomBadge');
  if (!zoomed && badge === document.activeElement) (available ? stage : $('startCamera')).focus({ preventScroll: true });
  badge.hidden = !zoomed;
  const percent = Math.round(view.scale * 100) + '%';
  for (const control of [reset, badge]) {
    if (control.textContent === percent) continue;
    control.textContent = percent;
    control.setAttribute('aria-label', '还原画面，当前 ' + percent);
  }
}
function sourcePictureSize() { return reviewView.frame || pausedFrame || orientation.dimensions(); }
function displayedPictureSize() {
  if (previewProcessIndex !== null && canUseReviewStageLayout()) {
    const node = processNodes()[previewProcessIndex];
    if (node?.width && node?.height) return { width: node.width, height: node.height };
  }
  return sourcePictureSize();
}
function syncPictureAspect() {
  const size = sourcePictureSize();
  const ratio = size.width && size.height && stage.matches('.has-video, .is-frozen') ? size.width / size.height : 0;
  // A live connection can briefly stop presenting frames. Keep its last window size until the source changes.
  if (!ratio && pictureAspect && stream?.getVideoTracks().some(track => track.readyState === 'live')) return;
  const angle = orientation.angle, lastAngle = pictureAngle;
  pictureAngle = angle;
  if (ratio === pictureAspect) return;
  if (ratio && pictureAspect && stage.classList.contains('has-video') && !reviewView.frame && !pausedFrame &&
    angle === lastAngle && (ratio < 1) === (pictureAspect < 1) && Math.abs(ratio - pictureAspect) < 0.015) return;
  pictureAspect = ratio;
  send('window', { action: 'picture_aspect', ratio });
}
function focusStart() {
  const start = document.querySelector('.empty-actions .primary');
  if (!$('empty').hidden && $('sourcePanel').hidden && !start.disabled) start.focus({ preventScroll: true });
  return {};
}
function zoomAt(scale, x = 0, y = 0, fromX = x, fromY = y) {
  const next = Math.max(1, Math.min(4, scale)), factor = next / view.scale;
  updatePicture(next, x - (fromX - view.x) * factor, y - (fromY - view.y) * factor);
}
$('zoomIn').onclick = () => zoomAt(view.scale * 1.25);
$('zoomOut').onclick = () => zoomAt(view.scale / 1.25);
$('zoomReset').onclick = $('zoomBadge').onclick = () => updatePicture(1, 0, 0);
function isPictureTarget(target) {
  return (target === stage || mediaFrame.contains(target)) && !target.closest('.process-timeline, .review-panel');
}
function isCanvasTarget(target) {
  return isPictureTarget(target) || ($('empty').contains(target) &&
    !target.closest('button, select, input, textarea, a, label, [contenteditable], .popover'));
}
let pictureDragged = false, pictureClickCollapsed = null, canMovePicture = false;
// The form moves under the pointer. Client coordinates would feed that motion back into the drag.
function screenPoint(event) { return { x: event.screenX, y: event.screenY }; }
function directPointer(event) { return event.pointerType === 'touch' || event.pointerType === 'pen'; }
function physicalScreenPoint(event) {
  // Windowed WebView2 reports client coordinates as screen coordinates for Win32 touch.
  return directPointer(event) && window.nativeBooth && event.screenX === event.clientX && event.screenY === event.clientY
    ? { x: window.screenX + event.clientX, y: window.screenY + event.clientY } : screenPoint(event);
}
function sendWindowPointer(action, phase, dx = 0, dy = 0) { send('window', { action, phase, dx, dy }); }
function beginWindowPointer(action, target, event, origin) {
  windowPointer = { action, target, id: event.pointerId, origin, dx: 0, dy: 0, frame: null };
  send('window', { action, phase: 'start', dx: 0, dy: 0, ...(window.nativeBooth && directPointer(event) ? { direct: true } : {}) });
  scheduleControlsHide();
}
function updateWindowPointer(event) {
  const drag = windowPointer;
  const point = physicalScreenPoint(event);
  const dx = point.x - drag.origin.x, dy = point.y - drag.origin.y;
  if (dx === drag.dx && dy === drag.dy) return;
  Object.assign(drag, { dx, dy });
  if (drag.frame === null) drag.frame = requestAnimationFrame(() => {
    drag.frame = null;
    sendWindowPointer(drag.action, 'move', drag.dx, drag.dy);
  });
}
function endWindowPointer() {
  const { action, frame, dx, dy } = windowPointer;
  windowPointer = null;
  if (frame !== null) cancelAnimationFrame(frame);
  sendWindowPointer(action, 'end', dx, dy);
  scheduleControlsHide();
}
function pinch() {
  const [first, second] = picturePointers.values();
  return { x: (first.x + second.x) / 2, y: (first.y + second.y) / 2, distance: Math.hypot(first.x - second.x, first.y - second.y) };
}
function imageBounds() {
  return pictureRect(mediaPlane, sourcePictureSize(), stage.classList.contains('fills-picture'));
}
function drawFocus(area = focusArea) {
  const box = $('focusBox');
  const image = area && pausedFrame && previewProcessIndex === null && imageBounds();
  box.hidden = !image;
  if (!image) return;
  const parent = mediaFrame.getBoundingClientRect();
  const left = image.left - parent.left - mediaFrame.clientLeft + area.x * image.width / units;
  const top = image.top - parent.top - mediaFrame.clientTop + area.y * image.height / units;
  Object.assign(box.style, {
    left: left + 'px', top: top + 'px',
    width: area.width * image.width / units + 'px', height: area.height * image.height / units + 'px'
  });
  box.tabIndex = reviewView.active || pendingResume ? -1 : 0;
}
function setFocusArea(area) {
  if (area) highQuality = null;
  focusArea = area;
  drawFocus();
  renderAnswerTools();
  hint(area ? '只点评框内，整张作业作为参考。点框外取消。' : '已取消框选，将点评整张作业。');
  publishBoard();
}
function cancelMarking() {
  if (!marking) return;
  clearTimeout(marking.timer);
  const selecting = !!marking.start;
  marking = null;
  drawFocus();
  if (selecting) {
    renderAnswerTools();
    // A pointerup commits the new crop in this turn. Publish that, never an intermediate whole page.
    queueMicrotask(() => publishBoard());
  }
}
function armMarking(event) {
  if (!answerCapabilities().canFocus || !$('sourcePanel').hidden || !$('morePanel').hidden) return;
  const { clientX, clientY, pointerId } = event;
  if (!picturePoint(imageBounds(), clientX, clientY)) return;
  const gesture = { pointerId, clientX, clientY };
  marking = gesture;
  gesture.timer = setTimeout(() => {
    if (marking !== gesture || !picturePointers.has(pointerId) || picturePointers.size !== 1 ||
        pictureDragged || windowPointer || !answerCapabilities().canFocus) return cancelMarking();
    try {
      if (!pausedFrame && !freezeDisplay()) return cancelMarking();
      gesture.start = picturePoint(imageBounds(), clientX, clientY);
      if (!gesture.start) return cancelMarking();
      highQuality = null;
      renderAnswerTools();
      publishBoard();
      pictureDragged = true;
      hint('拖动框选要点评的地方。');
    } catch (error) { cancelMarking(); status(error.message, 'error'); }
  }, 450);
}
function markArea(event) {
  const point = picturePoint(imageBounds(), event.clientX, event.clientY, true);
  const start = marking.start;
  if (!point || !start) return null;
  const width = Math.abs(point.x - start.x), height = Math.abs(point.y - start.y);
  if (width < 40 || height < 40) return null;
  return { x: Math.min(start.x, point.x), y: Math.min(start.y, point.y), width, height };
}
$('focusBox').addEventListener('keydown', event => {
  if (!focusArea || !answerCapabilities().canFocus || event.ctrlKey || event.altKey || event.metaKey) return;
  if (event.key === 'Enter') {
    stage.focus({ preventScroll: true });
    setFocusArea(focusArea);
  } else if (Object.hasOwn(pictureSteps, event.key)) {
    const [x, y] = pictureSteps[event.key];
    setFocusArea(changeArea(focusArea, -x * 8, -y * 8, event.shiftKey));
  } else return;
  event.preventDefault();
});
window.addEventListener('blur', cancelMarking);
stage.addEventListener('contextmenu', event => {
  if (managed && isPictureTarget(event.target) && (marking || pictureDragged)) event.preventDefault();
});
stage.addEventListener('pointerdown', event => {
  if (event.button !== 0 || !isCanvasTarget(event.target) || picturePointers.size >= 2 ||
      (windowPointer && windowPointer.target !== stage)) return;
  if (picturePointers.size) {
    cancelMarking();
    if ($('pictureZoom').hidden) return;
    if (windowPointer) endWindowPointer();
    pictureDragged = true;
    canMovePicture = false;
  } else {
    pictureDragged = false;
    canMovePicture = view.scale === 1;
    armMarking(event);
  }
  picturePointers.set(event.pointerId, physicalScreenPoint(event));
  stage.setPointerCapture(event.pointerId);
  scheduleControlsHide();
});
stage.addEventListener('pointermove', event => {
  const previous = picturePointers.get(event.pointerId);
  if (!previous) return;
  if (marking?.pointerId === event.pointerId) {
    if (marking.start) { drawFocus(markArea(event)); return; }
    if (Math.hypot(event.clientX - marking.clientX, event.clientY - marking.clientY) >= (view.scale === 1 ? 8 : 4)) cancelMarking();
  }
  if (windowPointer?.id === event.pointerId) {
    updateWindowPointer(event);
    picturePointers.set(event.pointerId, physicalScreenPoint(event));
    return;
  }
  const next = physicalScreenPoint(event);
  if (picturePointers.size === 2) {
    const before = pinch();
    picturePointers.set(event.pointerId, next);
    const after = pinch(), bounds = mediaFrame.getBoundingClientRect();
    const x = next.x - event.clientX + bounds.left + mediaFrame.clientLeft + mediaFrame.clientWidth / 2;
    const y = next.y - event.clientY + bounds.top + mediaFrame.clientTop + mediaFrame.clientHeight / 2;
    if (before.distance >= 1) zoomAt(view.scale * after.distance / before.distance, after.x - x, after.y - y, before.x - x, before.y - y);
  } else if (canMovePicture && view.scale === 1) {
    if (Math.hypot(next.x - previous.x, next.y - previous.y) < 8) return;
    pictureDragged = true;
    beginWindowPointer('move', stage, event, previous);
    updateWindowPointer(event);
    picturePointers.set(event.pointerId, next);
  } else if (pictureDragged || Math.hypot(next.x - previous.x, next.y - previous.y) >= 4) {
    picturePointers.set(event.pointerId, next);
    if (view.scale > 1) updatePicture(view.scale, view.x + next.x - previous.x, view.y + next.y - previous.y);
    pictureDragged = true;
  }
});
for (const type of ['pointerup', 'pointercancel', 'lostpointercapture']) stage.addEventListener(type, event => {
  if (!picturePointers.delete(event.pointerId)) return;
  if (marking?.pointerId === event.pointerId) {
    const started = !!marking.start;
    const area = type === 'pointerup' && started ? markArea(event) : null;
    cancelMarking();
    if (area && pausedFrame && answerCapabilities().canFocus) setFocusArea(area);
    else if (started) hint(focusArea ? '已保留原选区。' : '画面已定格，长按拖动可框选重点。');
  }
  if (windowPointer?.id === event.pointerId) {
    if (type === 'pointerup') updateWindowPointer(event);
    endWindowPointer();
  } else scheduleControlsHide();
});
stage.addEventListener('wheel', event => {
  if (!isPictureTarget(event.target) || $('pictureZoom').hidden || event.metaKey) return;
  const { deltaMode, deltaY } = event;
  if (!deltaY) return;
  event.preventDefault();
  const bounds = mediaFrame.getBoundingClientRect();
  const magnitude = Math.abs(deltaY);
  const step = Math.min(Math.log(1.25), deltaMode === WheelEvent.DOM_DELTA_PIXEL
    ? magnitude / (event.ctrlKey ? 120 : 280) : magnitude * Math.log(1.11));
  zoomAt(view.scale * Math.exp(-Math.sign(deltaY) * step),
    event.clientX - bounds.left - mediaFrame.clientLeft - mediaFrame.clientWidth / 2,
    event.clientY - bounds.top - mediaFrame.clientTop - mediaFrame.clientHeight / 2);
}, { passive: false });
const pictureSteps = { ArrowLeft: [24, 0], ArrowRight: [-24, 0], ArrowUp: [0, 24], ArrowDown: [0, -24] };
stage.addEventListener('keydown', event => {
  if (event.target !== stage || $('pictureZoom').hidden || event.ctrlKey || event.altKey || event.metaKey) return;
  if (event.key === '+' || event.key === '=') zoomAt(view.scale * 1.25);
  else if (event.key === '-') zoomAt(view.scale / 1.25);
  else if (event.key === '0') updatePicture(1, 0, 0);
  else if (view.scale > 1 && Object.hasOwn(pictureSteps, event.key)) {
    const [x, y] = pictureSteps[event.key];
    updatePicture(view.scale, view.x + x, view.y + y);
  } else return;
  event.preventDefault();
});
stage.addEventListener('click', event => {
  if (!isCanvasTarget(event.target) || (pictureDragged && event.detail)) return;
  if (view.scale > 1 && event.detail > 1) return;
  if (event.detail === 1) pictureClickCollapsed = document.body.classList.contains('controls-collapsed');
  if (!$('sourcePanel').hidden) closePanel('source');
  else if (!$('morePanel').hidden) closePanel('more');
  else if (focusArea && answerCapabilities().canFocus) {
    const point = picturePoint(imageBounds(), event.clientX, event.clientY);
    const { x, y, width, height } = focusArea;
    if (!point || point.x < x || point.y < y || point.x > x + width || point.y > y + height) setFocusArea(null);
    else $('focusBox').focus({ preventScroll: true });
  }
  else $('toggleControls').click();
});
stage.addEventListener('dblclick', event => {
  if (!isPictureTarget(event.target) || pictureDragged || view.scale === 1) return;
  updatePicture(1, 0, 0);
  const collapsed = document.body.classList.contains('controls-collapsed');
  if (pictureClickCollapsed !== null && collapsed !== pictureClickCollapsed && (!pictureClickCollapsed || canHideControls())) {
    setControlsCollapsed(pictureClickCollapsed);
  }
});
for (const [id, action] of [['minimizeWindow', 'minimize'], ['closeWindow', 'close']]) $(id).onclick = () => send('window', { action });
const dragHandle = $('dragHandle'), resizeGrip = $('resizeGrip');
const resizeCursor = { 10: 'ew-resize', 11: 'ew-resize', 12: 'ns-resize', 13: 'nwse-resize',
  14: 'nesw-resize', 15: 'ns-resize', 16: 'nesw-resize', 17: 'nwse-resize' };
function edgeHit(event) {
  if (!window.chrome?.webview || event.target.closest('button, select, input, .popover, .process-timeline')) return 0;
  const { clientX: x, clientY: y } = event, edge = 6;
  const left = x < edge, right = x >= innerWidth - edge;
  if (y < edge) return left ? 13 : right ? 14 : 12;
  if (y >= innerHeight - edge) return left ? 16 : right ? 17 : 15;
  return left ? 10 : right ? 11 : 0;
}
let edgeCursor = '';
function setEdgeCursor(cursor) {
  if (cursor === edgeCursor) return;
  stage.style.setProperty('--edge-cursor', cursor);
  edgeCursor = cursor;
}
document.addEventListener('pointermove', event => {
  if (event.pointerType === 'mouse') setEdgeCursor(event.buttons ? '' : resizeCursor[edgeHit(event)] || '');
}, { passive: true });
document.documentElement.addEventListener('pointerleave', () => setEdgeCursor(''));
document.addEventListener('pointerdown', event => {
  // The WebView child can receive input inside the form's non-client sizing band.
  if (event.pointerType !== 'mouse' || event.button !== 0) return;
  const hit = edgeHit(event);
  if (!hit) return;
  event.preventDefault();
  event.stopPropagation();
  send('window', { action: 'resize_mouse', hit });
}, true);
const topbar = document.querySelector('.topbar');
for (const [handle, action] of [[dragHandle, 'move'], [topbar, 'move'], [resizeGrip, 'resize']]) {
  handle.addEventListener('pointerdown', event => {
    if (!event.isPrimary || event.button !== 0 || windowPointer || picturePointers.size) return;
    if (handle === topbar && (!document.body.classList.contains('review-stage') || event.target.closest('button, select, input, #dragHandle'))) return;
    if (event.pointerType === 'mouse') {
      if (action === 'move') send('window', { action: 'drag' });
      else {
        event.preventDefault();
        resizeGrip.focus({ preventScroll: true });
        send('window', { action: 'resize_mouse', hit: 17 });
      }
      return;
    }
    handle.setPointerCapture(event.pointerId);
    beginWindowPointer(action, handle, event, physicalScreenPoint(event));
  });
  handle.addEventListener('pointermove', event => {
    if (windowPointer?.target === handle && windowPointer.id === event.pointerId) updateWindowPointer(event);
  });
  for (const type of ['pointerup', 'pointercancel', 'lostpointercapture']) handle.addEventListener(type, event => {
    if (windowPointer?.target !== handle || windowPointer.id !== event.pointerId) return;
    if (type === 'pointerup') updateWindowPointer(event);
    endWindowPointer();
  });
}
const resizeSteps = { ArrowLeft: [-16, 0], ArrowRight: [16, 0], ArrowUp: [0, -16], ArrowDown: [0, 16] };
resizeGrip.addEventListener('keydown', event => {
  if (windowPointer || event.altKey || event.ctrlKey || event.metaKey || !Object.hasOwn(resizeSteps, event.key)) return;
  event.preventDefault();
  sendWindowPointer('resize', 'step', ...resizeSteps[event.key]);
});
document.addEventListener('keydown', event => {
  if (event.key !== 'Escape' || event.defaultPrevented) return;
  if (!$('sourcePanel').hidden) closePanel('source', true);
  else if (!$('morePanel').hidden && !$('sampleTools').hidden) $('sampleBack').click();
  else if (!$('morePanel').hidden) closePanel('more', true);
  else if (marking?.start) {
    cancelMarking();
    hint(focusArea ? '已保留原选区。' : '已取消框选。');
    stage.focus({ preventScroll: true });
  }
  else if ((focusArea || marking) && answerCapabilities().canFocus) {
    cancelMarking();
    setFocusArea(null);
    stage.focus({ preventScroll: true });
  }
  else send('window', { action: 'minimize' });
});
function dismissPanels(event) {
  if (isCanvasTarget(event.target) || event.target.closest('#dragHandle, #resizeGrip')) return;
  if (!event.target.closest('#sourcePanel, #sourceButton, #chooseCamera, #choosePhone, #moreButton')) closePanel('source');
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
  if (!document.hidden) {
    visibleSince = performance.now(); render();
    if (selected === 'phone') refreshConfig();
  } else {
    cancelMarking();
    picturePointers.clear();
    if (windowPointer) endWindowPointer();
    syncTimers();
  }
});
function decodedFrames() {
  const quality = video.getVideoPlaybackQuality?.();
  return quality ? quality.totalVideoFrames - quality.droppedVideoFrames : 0;
}
function receivePhoneStats(payload) {
  if (!phoneStatsRequest || payload?.id !== phoneStatsRequest.id) return;
  const recoveries = counter(payload.stats?.recoveries);
  if (phoneSession && recoveries !== null && recoveries <= 2147483647)
    phoneSession.recoveries = Math.max(phoneSession.recoveries ?? 0, recoveries);
  phoneStatsRequest.finish(payload.stats);
}
function requestPhoneStats() {
  if (!signal) return Promise.resolve(null);
  if (phoneStatsRequest) return phoneStatsRequest.promise;
  const id = String(++phoneStatsId);
  let finish;
  const promise = new Promise(resolve => {
    const timeout = setTimeout(() => finish(null), 600);
    finish = stats => { clearTimeout(timeout); phoneStatsRequest = null; resolve(stats || null); };
  });
  phoneStatsRequest = { id, promise, finish };
  if (!signal.send('media-stats', { request: true, id })) finish(null);
  return promise;
}
function requestHostStats(capture) {
  if (!capture?.canSample) return null;
  if (capture.sample) return capture.sample.promise;
  const sampleId = crypto.randomUUID().replaceAll('-', '');
  let finish;
  const promise = new Promise(resolve => {
    const timer = setTimeout(() => finish(null), 750);
    finish = stats => { clearTimeout(timer); capture.sample = null; resolve(stats); };
  });
  capture.sample = { sampleId, finish, promise };
  send('camera_stats', { id: capture.id, sampleId });
  return promise;
}
function phoneLink(stats) {
  if (stats?.route === 'relay') return 'relay';
  if (stats?.route === 'direct') return stats.localType === 'host' && stats.remoteType === 'host' ? 'lan' : 'wan';
  return null;
}
function frameDimension(value) { return Number.isInteger(value) && value > 0 && value <= 16384 ? value : null; }
function profileLevelId(value) { return typeof value === 'string' && value.length === 6 && /^[\da-f]{6}$/i.test(value) ? value.toLowerCase() : null; }
function relayProtocol(value) { return ['udp', 'tcp', 'tls'].includes(value) ? value : null; }
function metric(value) { return Number.isFinite(value) && value >= 0 ? value : null; }
function counter(value) { return Number.isSafeInteger(value) && value >= 0 ? value : null; }
async function readVideoDiagnostics(session) {
  const current = stream, epoch = operation, hosted = hostedCamera;
  const source = !current ? null : selected === 'phone' ? 'phone' : hosted ? 'host-camera' : 'camera';
  const peer = source === 'phone' ? remote?.peer : hosted?.peer;
  const before = await videoStats(peer);
  if (stream !== current || operation !== epoch) return null;
  if (session && session === phoneSession) session.link ??= phoneLink(before);
  const localFrames = decodedFrames(), time = performance.now();
  const [sender] = await Promise.all([
    source === 'phone' ? requestPhoneStats() : requestHostStats(hosted),
    current ? new Promise(resolve => setTimeout(resolve, 500)) : null
  ]);
  const inbound = await videoStats(peer);
  if (stream !== current || operation !== epoch || (source === 'phone' && remote?.peer !== peer)) return null;
  const seconds = inbound?.streamId && before?.streamId === inbound.streamId ? (inbound.timestamp - before.timestamp) / 1000 : 0;
  const rate = (end, start) => seconds > 0 && Number.isFinite(end) && Number.isFinite(start) && end >= start
    ? (end - start) / seconds : null;
  const bytesPerSecond = rate(inbound?.bytes, before?.bytes);
  const decodedFps = rate(inbound?.frames, before?.frames);
  const link = source === 'phone' ? phoneLink(inbound) ?? phoneLink(sender) : null;
  const senderRelayProtocol = relayProtocol(sender?.relayProtocol);
  const availableOutgoingBitrate = metric(sender?.availableOutgoingBitrate);
  const encoder = sender?.implementation;
  const details = {
    source, route: inbound?.route ?? (source === 'camera' ? 'local' : null),
    codec: inbound?.codec ?? null, width: video.videoWidth, height: video.videoHeight,
    fps: inbound?.fps ?? decodedFps ?? (source === 'camera' ? (decodedFrames() - localFrames) * 1000 / (performance.now() - time) : null),
    mbps: bytesPerSecond === null ? null : bytesPerSecond * 8 / 1_000_000,
    frameWidth: frameDimension(inbound?.frameWidth), frameHeight: frameDimension(inbound?.frameHeight),
    framesDropped: inbound?.framesDropped ?? null, freezeCount: inbound?.freezeCount ?? null,
    totalFreezesDuration: inbound?.totalFreezesDuration ?? null, jitterBufferDelayMs: inbound?.jitterBufferDelayMs ?? null,
    packetsLost: inbound?.packetsLost ?? null, nackCount: inbound?.nackCount ?? null, pliCount: inbound?.pliCount ?? null,
    relayProtocol: relayProtocol(inbound?.relayProtocol) ?? (link === 'relay' ? senderRelayProtocol : null),
    h264ProfileLevelId: profileLevelId(inbound?.h264ProfileLevelId),
    senderRoute: ['direct', 'relay'].includes(sender?.route) ? sender.route : null, senderRelayProtocol,
    senderCodec: typeof sender?.codec === 'string' ? videoCodecPattern.exec(sender.codec)?.[0] ?? null : null,
    senderFrameWidth: frameDimension(sender?.frameWidth), senderFrameHeight: frameDimension(sender?.frameHeight),
    senderH264ProfileLevelId: profileLevelId(sender?.h264ProfileLevelId), senderFps: metric(sender?.fps),
    sourceFps: metric(sender?.sourceFps), sourceWidth: frameDimension(sender?.sourceWidth), sourceHeight: frameDimension(sender?.sourceHeight),
    senderFramesEncoded: counter(sender?.framesEncoded),
    senderBytes: counter(sender?.bytes), senderFrames: counter(sender?.frames),
    senderFramesDropped: counter(sender?.framesDropped), senderFreezeCount: counter(sender?.freezeCount),
    senderTotalFreezesDuration: metric(sender?.totalFreezesDuration), senderJitterBufferDelayMs: metric(sender?.jitterBufferDelayMs),
    senderPacketsLost: Number.isSafeInteger(sender?.packetsLost) ? sender.packetsLost : null,
    senderNackCount: counter(sender?.nackCount), senderPliCount: counter(sender?.pliCount),
    availKbps: availableOutgoingBitrate === null ? null : availableOutgoingBitrate / 1000,
    recoveries: (source === 'phone' ? phoneSession?.recoveries : null) ?? counter(sender?.recoveries),
    qualityLimitationReason: ['none', 'bandwidth', 'cpu', 'other'].includes(sender?.qualityLimitationReason) ? sender.qualityLimitationReason : null,
    decoderImplementation: inbound?.implementation ?? null, powerEfficientDecoder: inbound?.powerEfficient ?? null,
    encoderImplementation: typeof encoder === 'string' && (source !== 'phone' || phoneEncoderNames.test(encoder)) ? encoder.slice(0, 128) : null,
    powerEfficientEncoder: typeof sender?.powerEfficient === 'boolean' ? sender.powerEfficient : null
  };
  return { details, before, inbound, decodedFps, link };
}
async function diagnostics() { return (await readVideoDiagnostics())?.details ?? null; }

function videoResolution(stats) {
  if (stats?.frameWidth && stats?.frameHeight) return { width: stats.frameWidth, height: stats.frameHeight };
  return { width: frameDimension(video.videoWidth), height: frameDimension(video.videoHeight) };
}
function phoneSummary(session, event) {
  return {
    event, route: session.link, ...session.resolution,
    averageFps: session.fpsSamples ? session.fpsTotal / session.fpsSamples : null, minimumFps: session.minimumFps,
    sourceFps: session.sourceFps, senderFps: session.senderFps,
    mbps: session.bitrateSamples ? session.bitrateTotal / session.bitrateSamples : null,
    freezeCount: session.freezeCount, totalFreezesDuration: session.totalFreezesDuration,
    qualityLimitationReason: session.qualityLimitationReason,
    ...(session.availKbps == null ? {} : { availKbps: session.availKbps }),
    ...(session.recoveries == null ? {} : { recoveries: session.recoveries })
  };
}
function finishPhoneSession(reason, returnPhoneSummary) {
  if (!phoneSession) return null;
  const summary = phoneSummary(phoneSession, reason);
  phoneSession = null;
  if (!returnPhoneSummary) send('report_status', summary);
  return summary;
}
function addCounterDelta(total, value, previous) {
  if (!Number.isFinite(value) || value < 0) return total;
  const delta = Number.isFinite(previous) && previous >= 0 && value >= previous ? value - previous : 0;
  return (total ?? 0) + delta;
}
function samplePhoneSession(session, sample) {
  const { details, before, inbound, decodedFps, link } = sample;
  session.latest = sample;
  session.link = link ?? session.link;
  const resolution = videoResolution(details);
  if (resolution.width && resolution.height) session.resolution = resolution;
  session.qualityLimitationReason = details.qualityLimitationReason ?? session.qualityLimitationReason;
  session.sourceFps = details.sourceFps ?? session.sourceFps;
  session.senderFps = details.senderFps ?? session.senderFps;
  session.availKbps = details.availKbps ?? session.availKbps;
  const fps = decodedFps ?? details.fps;
  if (Number.isFinite(fps) && fps >= 0) {
    ++session.fpsSamples; session.fpsTotal += fps;
    session.minimumFps = Math.min(session.minimumFps ?? fps, fps);
  }
  if (Number.isFinite(details.mbps) && details.mbps >= 0) {
    ++session.bitrateSamples; session.bitrateTotal += details.mbps;
  }
  if (inbound?.streamId) {
    const previous = session.inbound?.streamId === inbound.streamId ? session.inbound
      : before?.streamId === inbound.streamId ? before : null;
    session.freezeCount = addCounterDelta(session.freezeCount, inbound.freezeCount, previous?.freezeCount);
    session.totalFreezesDuration = addCounterDelta(session.totalFreezesDuration, inbound.totalFreezesDuration, previous?.totalFreezesDuration);
    session.inbound = inbound;
  }
  const now = performance.now();
  if (now >= session.nextReportAt && !document.hidden) {
    send('report_status', phoneSummary(session, 'periodic'));
    session.nextReportAt += (Math.floor((now - session.nextReportAt) / phoneReportInterval) + 1) * phoneReportInterval;
  }
}
const statNumber = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 1, useGrouping: false });
function updateSourceStatsFocus() {
  const clipped = !sourceStats.hidden && sourceStats.scrollWidth > sourceStats.clientWidth;
  if (clipped) { sourceStats.tabIndex = 0; sourceStats.title = sourceStats.textContent; }
  else { sourceStats.removeAttribute('tabindex'); sourceStats.removeAttribute('title'); }
}
function updateSourceStats(sample) {
  const stats = sample?.details, phone = selected === 'phone';
  const { width, height } = videoResolution(stats);
  const codec = videoCodecPattern.exec(stats?.codec || '')?.[1].toUpperCase().replace(/^H/, 'H.');
  const text = [
    phone ? phoneLinkNames[sample?.link] || '手机' : '电脑 / USB',
    width && height ? `${width}×${height}` : null,
    Number.isFinite(stats?.fps) ? `${statNumber.format(stats.fps)}\u00a0fps` : null,
    Number.isFinite(stats?.mbps) ? `${statNumber.format(stats.mbps)}\u00a0Mbps` : null,
    codec, phone ? phoneLimitNames[stats?.qualityLimitationReason] : null
  ].filter(Boolean).join(' · ');
  if (sourceStats.textContent !== text) sourceStats.textContent = text;
  updateSourceStatsFocus();
}
function showSourceStats() { return !disposed && !document.hidden && !$('sourcePanel').hidden && hasVideo(); }
function hideSourceStats() {
  const focused = document.activeElement === sourceStats;
  sourceStats.hidden = true;
  if (focused && !$('sourcePanel').hidden && !document.hidden) $(selected + 'Source').focus();
}
async function sampleMediaStats() {
  const session = phoneSession;
  const show = showSourceStats();
  if (!show) hideSourceStats();
  if (!show && (!session || document.hidden)) { syncMediaStats(); return; }
  if (mediaStatsPending) return;
  mediaStatsPending = true;
  try {
    const sample = await readVideoDiagnostics(session);
    if (!sample || disposed || document.hidden) return;
    if (session && session === phoneSession) samplePhoneSession(session, sample);
    if (showSourceStats()) {
      sourceStats.hidden = false;
      updateSourceStats(sample);
    } else hideSourceStats();
  } finally { mediaStatsPending = false; }
}
function syncMediaStats() {
  const show = showSourceStats();
  if (!show) hideSourceStats();
  else if (sourceStats.hidden) {
    sourceStats.hidden = false;
    updateSourceStats(phoneSession?.latest);
  }
  if (show || (phoneSession && !disposed && !document.hidden)) {
    if (mediaStatsTimer !== null) return;
    mediaStatsTimer = setInterval(sampleMediaStats, mediaStatsInterval);
    void sampleMediaStats();
  } else if (mediaStatsTimer !== null) {
    clearInterval(mediaStatsTimer); mediaStatsTimer = null;
  }
}
const sourceStatsObserver = new ResizeObserver(updateSourceStatsFocus);
sourceStatsObserver.observe(sourceStats);
function checkFrames() {
  // A minimized WebView can stop presenting frames while the camera is still live.
  if (!stream || document.hidden || (controller && pausedFrame && !pendingResume)) return;
  if (!video.requestVideoFrameCallback) {
    const count = decodedFrames();
    if (count > previousFrames) receivedFrame();
    previousFrames = count;
  }
  if (framesReady && performance.now() - Math.max(lastFrameAt, visibleSince) > 2000) {
    if (phoneRecovery) return;
    framesReady = false;
    if (!retainsPhonePicture() && !pausedFrame) invalidate('超过两秒未收到新画面');
    render();
    if (!retainsPhonePicture() || (!pausedFrame && !reviewView.active)) status('画面已中断，等待摄像头恢复。', 'error');
  }
}
function syncTimers() {
  const visible = !disposed && !document.hidden;
  if (visible && stream) frameTimer ??= setInterval(checkFrames, 300);
  else if (frameTimer !== null) { clearInterval(frameTimer); frameTimer = null; }
  const settledOnlinePicture = config?.relayUrl && stage.classList.contains('has-video') && $('sourcePanel').hidden;
  if (visible && selected === 'phone' && !settledOnlinePicture) configTimer ??= setInterval(refreshConfig, 2000);
  else if (configTimer !== null) { clearInterval(configTimer); configTimer = null; }
  syncMediaStats();
  syncProcess();
}
window.booth = {
  ready: false, freezeFrame, focusStart, diagnostics,
  resumeReview(payload) {
    if (pendingResume) throw new Error('正在换作业，原点评已失效。');
    if (review.hostResume(payload) && (!controller || pausedFrame)) resume();
    return {};
  },
  audioStatus(payload) {
    if (payload.epoch !== processEpoch) return {};
    audioStatus = payload;
    if ((listenLesson || phoneAudioEnabled) && payload.message) {
      if (audioNotice || !$('status').classList.contains('error'))
        status(payload.message, payload.state === 'unavailable' ? 'error' : '', true);
    } else clearAudioNotice();
    renderLiveProcess();
    publishBoard(); return {};
  },
  setReviewStage(open) {
    const requested = open === true;
    if (requested && !reviewView.active) {
      reviewStageExpanded = false;
      reviewStageSent = false;
      send('window', { action: 'review_stage', open: false });
      updateReviewStageLayout();
      return {};
    }
    reviewStageExpanded = requested;
    reviewStageSent = requested;
    if (!requested) clearProcessPreview();
    updateReviewStageLayout();
    return {};
  },
  setReviewState(payload) {
    if (pendingResume) throw new Error('正在换作业，原点评已失效。');
    if (payload?.state === 'complete') {
      review.requireCurrent(payload);
      if (containsIdentity(payload)) throw new Error('点评结果格式无效，请重试。');
    }
    if (payload?.state === 'awaiting_selection') {
      review.requireCurrent(payload);
      if ((payload.workItemId != null && (payload.workItemId !== processEpoch ||
          pausedFrame?.processEpoch !== processEpoch || reviewView.frame?.processEpoch !== processEpoch)) ||
          (reviewView.state === 'awaiting_selection' && reviewView.reviewId && payload.reviewId !== reviewView.reviewId))
        throw new Error('本次选题已失效。');
      // A delayed legacy invitation may not weaken an existing work-bound
      // grant or reopen the crop after the phone has already submitted it.
      if (reviewView.state === 'awaiting_selection' && reviewView.workItemId != null &&
          (payload.workItemId == null || !reviewView.reviewId)) return {};
    }
    review.update(payload);
    if (payload.state === 'awaiting_selection') {
      reviewView.reviewId = payload.reviewId;
      reviewView.workItemId = payload.workItemId;
      if (!payload.preview || !controller || !phoneShare) return {};
      questionPreview = { ...payload.preview, reviewId: payload.reviewId, generation: payload.generation, workItemId: processEpoch };
      publishBoard(); void sendPreview('question_preview', questionPreview);
    }
    return {};
  }, stop,
  restoreCameraPreference() {
    if (window.nativeBooth?.hostCamera && savedCameras.length && !hostedDeviceList && !hostedDevices.length &&
      !disposed && selected === 'local' && !explicitCameraChoice && !connecting && !stream) void listDevices();
    return {};
  },
  cameraAccess({ id, released, error, capture }) {
    const failure = typeof error === 'string' && error ? new Error(error) : null;
    if (localCameraAccess?.id === id) finishLocalCameraAccess({ released, capture }, failure);
    else if (failure && hostedCamera?.id === id) failHostedCamera(hostedCamera, failure.message);
    return {};
  },
  cameraDevices(payload) { finishHostedDeviceList(payload); return {}; },
  cameraStats({ id, sampleId, stats }) {
    if (hostedCamera?.id === id && hostedCamera?.sample?.sampleId === sampleId) hostedCamera.sample.finish(stats);
    return {};
  },
  releaseLocalCamera({ label }) {
    const track = selected === 'local' && stream?.getVideoTracks().find(item => item.readyState === 'live');
    const activeLabel = (hostedCamera?.label || track?.label)?.trim().toLowerCase();
    if (!track || (activeLabel && label && activeLabel !== label.toLowerCase())) return { released: false };
    stop();
    status('已为纸卡收答释放本机摄像头。');
    return { released: true };
  },
  setNativeStatus(message, next) {
    if (typeof message !== 'string') throw new Error('窗口状态文字无效。');
    const preparing = message.startsWith('正在准备手机连接');
    const prepared = /^(手机连接准备失败|手机连接已准备)/.test(message);
    if (!preparing && !prepared) status(message, /失败|错误|无法/.test(message) ? 'error' : '');
    if (preparing) phonePreparing = true;
    else if (prepared) {
      phonePreparing = false;
      phonePreparationError = message.startsWith('手机连接准备失败') ? message : '';
      phoneArmed = !phonePreparationError;
    }
    if (next) { ++configRevision; applyConfig(next); }
    else if (selected === 'phone') {
      renderPhoneConfig(config || {});
      if (!phonePreparing) refreshConfig();
    }
    return {};
  }
};
const onDeviceChange = () => {
  if (!window.nativeBooth?.hostCamera) listDevices();
};
window.addEventListener('pagehide', () => {
  disposed = true;
  preparedHostedPeer?.close();
  picturePointers.clear();
  if (windowPointer) endWindowPointer();
  stop({ reason: 'close' });
  clearWorkProcessUI();
  syncTimers();
  orientation.dispose();
  window.removeEventListener('resize', onWindowResize);
  navigator.mediaDevices?.removeEventListener?.('devicechange', onDeviceChange);
  reviewObserver.disconnect();
  timelineObserver.disconnect();
  mediaFrameObserver.disconnect();
  sourceStatsObserver.disconnect();
  phoneAudio.dispose();
  clearTimeout(controlsTimer);
  clearTimeout(hintTimer);
});
navigator.mediaDevices?.addEventListener?.('devicechange', onDeviceChange);
try { preferSource(localStorage.getItem(lastSourceKey)); } catch { /* Camera first. */ }
render();
focusStart();
refreshConfig();
if (!window.nativeBooth?.hostCamera && savedCameras.length) listDevices();
if (window.nativeBooth?.hostCamera) setTimeout(() => {
  if (disposed || hostedCamera) return;
  // Initialize the browser's WebRTC engine during placement. SDP and capture wait for Start.
  try { preparedHostedPeer = new RTCPeerConnection(); } catch { /* Allow the manual start path to report the error. */ }
}, 0);
