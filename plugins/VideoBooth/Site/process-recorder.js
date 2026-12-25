import { drawOrientedFrame, imageBytes } from './managed-review.js';

const windowMs = 300_000, pauseMs = 8000;
const width = 160, height = 90, pixels = width * height;
const maxNodes = 12;
const jpegPrefix = 'data:image/jpeg;base64,';
export const processSampleMs = 500;

function compare(previous, current, tiles) {
  let shift = 0;
  for (let i = 0; i < pixels; i++) shift += current[i] - previous[i];
  shift /= pixels;
  let mean = 0, marks = 0, ink = 0;
  tiles.fill(0);
  for (let y = 0, i = 0; y < height; y++) {
    for (let x = 0; x < width; x++, i++) {
      const delta = Math.abs(current[i] - previous[i] - shift);
      mean += delta;
      if (delta < 23) continue;
      marks++;
      tiles[Math.floor(y / 10) * 16 + Math.floor(x / 10)]++;
      // A narrow dark mark with light paper nearby is more likely ink than a
      // broad shadow or a hand. Count removals as well as additions.
      const dark = current[i] < previous[i] + shift ? current : previous;
      if ((x >= 2 && dark[i - 2] - dark[i] > 26) || (x < width - 2 && dark[i + 2] - dark[i] > 26) ||
          (y >= 2 && dark[i - 2 * width] - dark[i] > 26) || (y < height - 2 && dark[i + 2 * width] - dark[i] > 26)) ink++;
    }
  }
  const affected = tiles.filter(count => count >= 7).length;
  const dense = tiles.filter(count => count >= 40).length;
  // Spatial coverage tolerates exposure changes. Dense local changes need a
  // higher proportion of edges to distinguish multiple strokes from a hand.
  const scene = affected >= 62 && (dense >= 24 || marks >= 2500) || affected >= 38 && Math.abs(shift) > 30;
  const hasInk = dense >= 8 ? ink >= marks * .40 : marks < 100 || ink >= marks * .35;
  return {
    mean: mean / pixels, marks, ink, scene,
    advance: !scene && ink >= 13 && marks >= 18 && dense < 36 && hasInk
  };
}

export class WritingTimeline {
  constructor(onReset) {
    this.onReset = onReset;
    this.tiles = new Uint8Array(16 * 9);
    this.reset();
  }
  pause() { this.previous = null; this.stableSince = 0; }
  reset() {
    this.pause();
    this.reference = null;
    this.nodes = [];
    this.changes = [];
  }
  trim(at) {
    const earliest = at - windowMs;
    this.nodes = this.nodes.filter(node => node.at >= earliest);
    this.changes = this.changes.filter(change => change.from >= earliest);
  }
  sample(at, gray, encode) {
    this.trim(at);
    if (!this.previous || at <= this.previous.at || at - this.previous.at > 1500) this.stableSince = at;
    else {
      const motion = compare(this.previous.gray, gray, this.tiles);
      if (motion.mean > 2.6 || motion.marks > 110) this.stableSince = at;
    }
    this.previous = { at, gray };
    if (at - this.stableSince < 1000) return;
    const delta = this.reference && compare(this.reference.gray, gray, this.tiles);
    if (delta?.scene) {
      // A broad obstruction or page turn must settle before replacing the sheet.
      if (at - this.stableSince < 1500) return;
      this.reset();
      this.onReset?.();
    } else if (delta && !delta.advance && this.nodes.length) return;
    const frame = encode(at);
    if (!frame) return;
    const from = this.nodes.at(-1)?.at ?? at;
    const ink = delta?.scene ? 0 : delta?.ink ?? 0;
    if (from < at && ink) this.changes.push({ from, at });
    this.reference = { gray };
    this.nodes.push({ at, frame, ink, gap: at - from });
    if (this.nodes.length > maxNodes) {
      const interior = this.nodes.slice(1, -1);
      const lowest = interior.reduce((first, node) => this.importance(node) < this.importance(first) ? node : first);
      this.nodes.splice(this.nodes.indexOf(lowest), 1);
    }
  }
  importance(node) { return Math.min(300, node.ink) + (node.gap >= pauseMs ? 160 : 0); }
  evaluate(at, terminal = null) {
    const earliest = at - windowMs;
    const nodes = this.nodes.filter(node => node.at >= earliest);
    const changes = this.changes.filter(change => change.from >= earliest);
    const effectiveChanges = changes.length + (terminal?.advance ? 1 : 0);
    if (!Number.isFinite(at) || terminal?.scene || nodes.length < 2 || effectiveChanges < 2 || !changes.length) {
      return { nodes, changes, ready: false, start: 0, durationMs: 0, history: [] };
    }
    const start = Math.min(nodes[0].at, changes[0].from);
    const durationMs = at - start;
    if (durationMs < pauseMs || durationMs > windowMs) {
      return { nodes, changes, ready: false, start, durationMs, history: [] };
    }
    if (!terminal?.advance && changes.at(-1).at - changes[0].from < pauseMs) {
      return { nodes, changes, ready: false, start, durationMs, history: [] };
    }
    const history = nodes.filter(node => node.at < at);
    if (history.length > 1 && terminal && !terminal.advance && terminal.marks < 110) history.pop();
    return { nodes, changes, ready: history.length > 0, start, durationMs, history };
  }
  status(at = Date.now()) {
    const plan = this.evaluate(at);
    const spanMs = plan.changes.length ? Math.max(0, plan.changes.at(-1).at - plan.changes[0].from) : 0;
    return { nodes: plan.nodes.length, changes: plan.changes.length, durationMs: plan.ready ? plan.durationMs : spanMs, ready: plan.ready };
  }
  snapshot(at, finalGray) {
    this.trim(at);
    const terminal = finalGray && this.reference && compare(this.reference.gray, finalGray, this.tiles);
    // A fresh page can reach the freeze button before the next stable sample.
    if (terminal?.scene) { this.reset(); this.onReset?.(); return undefined; }
    const plan = this.evaluate(at, terminal);
    if (!plan.ready) return undefined;
    const { start, durationMs, history, changes } = plan;
    const first = history.shift();
    const frames = [first, ...history.sort((a, b) => this.importance(b) - this.importance(a)).slice(0, 4)]
      .sort((a, b) => a.at - b.at).map(node => node.frame);
    const intervals = [];
    let previous = start;
    for (const end of [...changes.map(change => change.at), at]) {
      if (end - previous >= pauseMs) intervals.push({ startMs: previous - start, endMs: end - start });
      previous = end;
    }
    const pauses = intervals.sort((a, b) => (b.endMs - b.startMs) - (a.endMs - a.startMs)).slice(0, 5)
      .sort((a, b) => a.startMs - b.startMs);
    return { durationMs, frames, pauses };
  }
}

export class ProcessRecorder {
  constructor(onReset) { this.timeline = new WritingTimeline(onReset); }
  gray(video, rotation, mirrored) {
    this.small ??= document.createElement('canvas');
    if (this.small.width !== width || this.small.height !== height) {
      this.small.width = width; this.small.height = height;
    }
    const ctx = this.small.getContext('2d', { alpha: false, willReadFrequently: true });
    drawOrientedFrame(ctx, this.small, video, rotation, mirrored);
    const rgba = ctx.getImageData(0, 0, width, height).data;
    const gray = new Uint8Array(pixels);
    for (let i = 0; i < pixels; i++) gray[i] = (54 * rgba[4 * i] + 183 * rgba[4 * i + 1] + 19 * rgba[4 * i + 2]) >> 8;
    return gray;
  }
  sample(video, rotation, mirrored) {
    try {
      this.timeline.sample(Date.now(), this.gray(video, rotation, mirrored),
        at => this.encode(video, rotation, mirrored, at));
    } catch { this.timeline.pause(); }
  }
  encode(video, rotation, mirrored, capturedAt) {
    this.large ??= document.createElement('canvas');
    const canvas = this.large;
    const sourceWidth = rotation % 180 ? video.videoHeight : video.videoWidth;
    const sourceHeight = rotation % 180 ? video.videoWidth : video.videoHeight;
    const longest = Math.max(sourceWidth, sourceHeight);
    if (!longest) return undefined;
    try {
      for (const [limit, quality] of [[1280, .8], [1024, .8], [960, .76], [800, .7]]) {
        const scale = Math.min(1, limit / longest);
        canvas.width = Math.max(1, Math.floor(sourceWidth * scale));
        canvas.height = Math.max(1, Math.floor(sourceHeight * scale));
        const ctx = canvas.getContext('2d', { alpha: false });
        drawOrientedFrame(ctx, canvas, video, rotation, mirrored);
        const dataUrl = canvas.toDataURL('image/jpeg', quality);
        if (!dataUrl.startsWith(jpegPrefix)) break;
        if (imageBytes(dataUrl, jpegPrefix) <= 220 * 1024)
          return { dataUrl, width: canvas.width, height: canvas.height, capturedAt };
      }
      return undefined;
    } finally {
      // Keep compressed nodes only, not a full-resolution canvas backing store.
      canvas.width = canvas.height = 1;
    }
  }
  reset() { this.timeline.reset(); }
  pause() { this.timeline.pause(); }
  status(at = Date.now()) { return this.timeline.status(at); }
  snapshot(video, frame) {
    try { return this.timeline.snapshot(frame.capturedAt, this.gray(video, frame.rotation, frame.mirrored)); }
    catch { return undefined; }
  }
}
