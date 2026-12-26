const verdicts = { correct: '作答正确', incorrect: '有需修正的地方', incomplete: '还差一步', uncertain: '暂无法判断' };
const states = { awaiting_selection: '请框选本次题目', error: '点评未完成，请重试。' };
// The synchronous native bridge can only use pixels already decoded when it asks for a frame.
// Keep the canvas local and release it with its exact PNG, including when a better still replaces it.
const sources = new WeakMap();
export function frozenCanvas(frame) { return sources.get(frame); }

export function formatDurationText(ms) {
  const total = Math.max(0, Math.floor(ms / 1000));
  const minutes = Math.floor(total / 60), seconds = total % 60;
  return `${minutes ? `${minutes}分` : ''}${seconds || !minutes ? `${seconds}秒` : ''}`;
}

export function drawOrientedFrame(context, canvas, video, rotation, mirrored) {
  context.setTransform(1, 0, 0, 1, 0, 0);
  context.translate(canvas.width / 2, canvas.height / 2);
  context.rotate(rotation * Math.PI / 180);
  context.scale(mirrored ? -1 : 1, 1);
  const targetWidth = rotation % 180 ? canvas.height : canvas.width;
  const targetHeight = rotation % 180 ? canvas.width : canvas.height;
  context.drawImage(video, -targetWidth / 2, -targetHeight / 2, targetWidth, targetHeight);
}
export function imageBytes(dataUrl, prefix) {
  const padding = dataUrl.endsWith('==') ? 2 : dataUrl.endsWith('=') ? 1 : 0;
  return (dataUrl.length - prefix.length) * 3 / 4 - padding;
}

// Copy from the single existing video element. Never capture a window or acquire another stream.
export function captureFrame(video, { rotation = 0, mirrored = false, lastFrameAt, now = performance.now(), createCanvas = () => document.createElement('canvas') }) {
  if (!video.videoWidth || !video.videoHeight || !Number.isFinite(lastFrameAt) || now - lastFrameAt > 2000 || now < lastFrameAt)
    throw new Error('当前没有新鲜画面，请等待摄像头恢复后重试。');
  if (![0, 90, 180, 270].includes(rotation)) throw new Error('画面方向无效。');
  const rawWidth = video.videoWidth, rawHeight = video.videoHeight;
  const width = rotation % 180 ? rawHeight : rawWidth, height = rotation % 180 ? rawWidth : rawHeight;
  const capturedAt = Date.now();
  const png = encodeFramePng(video, width, height, rotation, mirrored, createCanvas());
  if (!png) throw new Error('画面未能保存为 2 MiB 以内的 PNG，请调整镜头后重试。');
  return Object.assign(png, { capturedAt, rotation, mirrored });
}

// Width and height are already oriented. A supplemental still must never shrink the held work.
export function encodeFramePng(source, width, height, rotation, mirrored, canvas, held = null) {
  const longest = Math.min(1920, Math.max(width, height));
  const prefix = 'data:image/png;base64,';
  const steps = held ? [1600, 1280, 960] : [1600, 1280, 960, 720];
  for (const limit of [longest, ...steps.filter(edge => edge < longest)]) {
    const scale = limit / Math.max(width, height);
    canvas.width = Math.max(1, Math.floor(width * scale));
    canvas.height = Math.max(1, Math.floor(height * scale));
    if (held && (canvas.width < held.width || canvas.height < held.height)) break;
    const context = canvas.getContext('2d', { alpha: false });
    // Match the live picture's orientation. Presentation zoom leaves the full answer available.
    drawOrientedFrame(context, canvas, source, rotation, mirrored);
    const dataUrl = canvas.toDataURL('image/png');
    if (!dataUrl.startsWith(prefix)) break;
    if (imageBytes(dataUrl, prefix) <= 2 * 1024 * 1024) {
      const frame = { dataUrl, width: canvas.width, height: canvas.height };
      sources.set(frame, canvas);
      return frame;
    }
  }
  return null;
}

export class ManagedReview {
  constructor(send, render, generation = 0) { this.send = send; this.render = render; this.generation = generation; this.clear(); }
  advance() { if (!Number.isSafeInteger(this.generation) || this.generation >= Number.MAX_SAFE_INTEGER) throw new Error('点评代次无效，请重新打开展台。'); this.generation++; }
  requireCurrent(payload, requireActive = true) {
    if (!Number.isSafeInteger(payload?.generation) || payload.generation < 0 || payload.generation !== this.generation || requireActive && !this.active)
      throw new Error('本次点评已失效，请重新点击AI 点评。');
  }
  clear() { this.active = false; this.state = null; this.hasQuestion = false; this.frame = null; this.render({ frame: null, title: '', message: '', strength: '', nextStep: '', knowledgePoints: [], busy: false, active: false }); }
  request(heldAnswer, replaceCompleted = false) {
    if (this.active) {
      if (!replaceCompleted || this.state !== 'complete') return;
      // A comparison is a new request on the same held work, not a retry of the ordinary result.
      this.frame = null;
    }
    this.begin(heldAnswer);
  }
  retry(heldAnswer) {
    if (this.state !== 'error') return;
    this.begin(this.frame ? { capturedAt: this.frame.capturedAt, selectedAt: Date.now() } : heldAnswer);
  }
  begin(heldAnswer) {
    this.advance();
    if (this.frame) this.frame = { ...this.frame, generation: this.generation };
    this.active = true;
    this.state = 'preparing';
    this.hasQuestion = false;
    this.render({ frame: this.frame, state: 'preparing', title: '', message: '', strength: '', nextStep: '', knowledgePoints: [], busy: true, active: true });
    this.send('review_requested', { generation: this.generation, reviewFormat: 2, ...(heldAnswer ? { heldAnswer } : {}) });
  }
  freeze(frame, payload) { this.requireCurrent(payload); this.frame = { ...frame, generation: this.generation }; this.render({ frame: this.frame, state: 'analysing', title: '', message: '', strength: '', nextStep: '', knowledgePoints: [], busy: true, active: true }); return this.frame; }
  invalidate(reason) { this.advance(); this.clear(); this.send('review_invalidated', { reason, generation: this.generation }); }
  resume() { this.advance(); this.clear(); this.send('resume_requested', { generation: this.generation }); }
  hostResume(payload) {
    this.requireCurrent(payload, false);
    if (!this.active) return false; // A late acknowledgement can arrive after the next freeze.
    this.advance();
    this.clear();
    return true;
  }
  question() { if (this.state === 'complete' && this.hasQuestion) this.send('question_requested', { generation: this.generation }); }
  compare() {
    if (this.state === 'complete' && !this.hasQuestion && this.frame)
      this.send('compare_review_requested', { generation: this.generation });
  }
  update(payload) {
    if (payload?.state === 'cancelled') { this.requireCurrent(payload); this.clear(); return; }
    if (!payload || !['preparing', 'analysing', 'awaiting_selection', 'complete', 'error'].includes(payload.state)) throw new Error('点评状态无效。');
    this.requireCurrent(payload);
    let title = '', message = payload.message || states[payload.state] || '', strength = '', nextStep = '', knowledgePoints = [];
    let processLabel = '';
    if (typeof message !== 'string' || [...message].length > 120) throw new Error('点评正文不能超过120字。');
    if (payload.state === 'complete') {
      if (!this.frame) throw new Error('本次作答尚未固定，不能显示点评。');
      if (Object.hasOwn(payload, 'hasQuestion') && typeof payload.hasQuestion !== 'boolean') throw new Error('点评题图标记无效。');
      if (!Object.hasOwn(verdicts, payload.verdict)) throw new Error('点评结论无效。');
      title = verdicts[payload.verdict];
      if (![payload.strength, payload.nextStep].every(value => value == null || typeof value === 'string')) throw new Error('点评正文无效。');
      strength = payload.strength || '';
      nextStep = payload.nextStep || '';
      message = [strength, nextStep].filter(Boolean).join('');
      if (payload.hasTranscript === true) processLabel = '含讲题';
      if (payload.processDurationMs !== undefined) {
        if (!Number.isInteger(payload.processDurationMs) || payload.processDurationMs < 8000 || payload.processDurationMs > 300000 ||
            typeof payload.hasTranscript !== 'boolean') throw new Error('点评过程标记无效。');
        processLabel = payload.hasTranscript ? '全程含讲题' : `全程 · ${formatDurationText(payload.processDurationMs)}`;
      }
      if ([...message].length > (processLabel ? 200 : 160)) throw new Error('点评正文过长。');
      knowledgePoints = payload.knowledgePoints;
      if (!Array.isArray(knowledgePoints) || knowledgePoints.length > 12
          || knowledgePoints.some(point => typeof point !== 'string' || !point.trim() || [...point].length > 24)) throw new Error('点评知识点无效。');
    }
    this.state = payload.state;
    this.hasQuestion = this.state === 'complete' && payload.hasQuestion !== false;
    this.render({ frame: this.frame, state: this.state, verdict: title ? payload.verdict : undefined, title, message, strength, nextStep, knowledgePoints, processLabel,
      hasQuestion: this.hasQuestion, busy: this.state !== 'complete' && this.state !== 'error', active: true });
  }
}
