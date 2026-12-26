import { imageBytes } from './managed-review.js';

const jpegPrefix = 'data:image/jpeg;base64,';
const maxBytes = 128 * 1024;
const radians = Math.PI / 180;
const strongContrast = 76;

function surface(width, height, canvas = document.createElement('canvas')) {
  canvas.width = width;
  canvas.height = height;
  const ctx = canvas.getContext('2d', { alpha: false, willReadFrequently: true });
  ctx.fillStyle = '#fff';
  ctx.fillRect(0, 0, width, height);
  return ctx;
}

function readPixels(ctx) {
  const image = ctx.getImageData(0, 0, ctx.canvas.width, ctx.canvas.height);
  const pixels = image.data;
  const gray = new Uint8Array(pixels.length / 4);
  for (let i = 0, p = 0; i < gray.length; i++, p += 4)
    gray[i] = (77 * pixels[p] + 150 * pixels[p + 1] + 29 * pixels[p + 2]) >> 8;
  return { image, gray };
}

// A table crossing interrupts the side contrast of a vertical rule, but the
// line itself stays dark. Exclude the entire run (including its endpoints)
// from the evidence count, before comparing pencil with stronger strokes.
function stripGridLines(ink, gray, w, h) {
  let removed = 0;
  // At a subpixel edge the intersection can itself have side contrast.
  // Look one row either way for a horizontal arm on at least one side.
  function meetsBorder(i, ceiling) {
    for (let j = i - w; j <= i + w; j += w) {
      if (gray[j] <= ceiling && (Math.max(gray[j - 3], gray[j - 7]) <= ceiling ||
          Math.max(gray[j + 3], gray[j + 7]) <= ceiling)) return true;
    }
    return false;
  }
  for (let x = 7; x < w - 7; x++) {
    for (let y = 1; y < h - 1; y++) {
      const first = y * w + x;
      if (!ink[first]) continue;
      let ceiling = gray[first] + Math.min(24, ink[first] / 2);
      let last = y, hits = 1;
      for (let row = y + 1; row < h - 1 && row - last <= 6; row++) {
        const i = row * w + x;
        if (ink[i]) {
          if (gray[i] > ceiling) ceiling = gray[i] + Math.min(24, ink[i] / 2);
          last = row;
          hits++;
        } else if (gray[i] > ceiling) break;
      }
      const length = last - y + 1;
      // Require both borders, even on a single-row table. An interior
      // crossing alone could be a plus sign or a stroke on ruled paper.
      if (length >= 8 && hits >= length * .65 && meetsBorder(first, ceiling) && meetsBorder(last * w + x, ceiling)) {
        for (let row = y; row <= last; row++) ink[row * w + x] = 0;
        removed += hits;
      }
      y = last;
    }
  }
  return removed;
}

// A binding often has short creases with weak pencil-like contrast. Only
// ignore them when the two surfaces stay different well beyond the stroke.
function atBinding(gray, w, h, i) {
  const x = i % w;
  if (x < 11 || x >= w - 11 || h < 129) return false;
  const step = gray[i + 11] - gray[i - 11];
  if (Math.abs(step) < 22 || Math.min(gray[i - 11], gray[i + 11]) - gray[i] > 60) return false;
  const direction = Math.sign(step);
  // A few short lines of pencil beside a shadow also look like a groove.
  // Require the trough to extend well beyond those lines on the probe.
  let firstCrease = h, lastCrease = 0, creases = 0;
  const first = Math.max(0, Math.min(h - 129, Math.floor(i / w) - 64));
  for (let row = first; row <= first + 128; row += 8) {
    const p = row * w + x;
    if ((gray[p + 11] - gray[p - 11]) * direction < 20) continue;
    const dimmer = Math.min(gray[p - 11], gray[p + 11]);
    for (let j = p - 8; j <= p + 8; j++) {
      if (dimmer - gray[j] < 7) continue;
      if (!creases) firstCrease = row;
      lastCrease = row;
      creases++;
      break;
    }
  }
  return creases >= 10 && lastCrease - firstCrease >= 88;
}

// A slanted margin leaves occasional isolated points. A compact group of
// weaker strokes outside the pen bounds may instead be a second answer.
function hasOutsideInk(points, w, h, left, top, right, bottom) {
  const columns = Math.ceil(w / 16);
  const tiles = new Uint8Array(columns * Math.ceil(h / 16));
  for (const i of points) {
    const x = i % w, y = Math.floor(i / w);
    if (x >= left - 10 && x <= right + 10 && y >= top - 10 && y <= bottom + 10) continue;
    if (++tiles[(y >> 4) * columns + (x >> 4)] >= 8) return true;
  }
  return false;
}

// On a small probe, look for narrow strokes with lighter paper on BOTH
// sides. Horizontal ruling and broad shadow edges are poor crop anchors.
function findInk({ image, gray }) {
  const { width: w, height: h } = image;
  const ink = new Uint8Array(w * h);
  let candidates = 0, rough = 0;
  for (let y = 1; y < h - 1; y++) {
    for (let x = 7, i = y * w + x; x < w - 7; x++, i++) {
      const value = gray[i];
      if (Math.abs(value - gray[i - 1]) > 15 && Math.abs(value - gray[i - w]) > 15) rough++;
      const paper = Math.max(Math.min(gray[i - 3], gray[i + 3]), Math.min(gray[i - 7], gray[i + 7]));
      if (paper - value >= 13) {
        ink[i] = paper - value;
        candidates++;
      }
    }
  }
  if (candidates < 20 || rough > w * h * .32 || candidates > w * h * .28) return null;
  candidates -= stripGridLines(ink, gray, w, h);
  if (candidates < 20) return null;

  // Keep strokes supported by neighbouring rows, including slanted strokes.
  // Use the union, never just the largest component (exponents, minus signs).
  const points = new Uint32Array(candidates);
  let count = 0, strong = 0;
  for (let y = 4; y < h - 4; y++) {
    for (let x = 7, i = y * w + x; x < w - 7; x++, i++) {
      if (!ink[i] || !(ink[i - w - 1] || ink[i - w] || ink[i - w + 1]) ||
          !(ink[i + w - 1] || ink[i + w] || ink[i + w + 1])) continue;
      // A continuous page margin or grid line stays dark in both directions,
      // allowing for a small horizontal shift on tilted paper.
      const above = i - 4 * w, below = i + 4 * w;
      if (Math.min(gray[above - 1], gray[above], gray[above + 1]) <= gray[i] + 12 &&
          Math.min(gray[below - 1], gray[below], gray[below + 1]) <= gray[i] + 12) continue;
      if (ink[i] < strongContrast && atBinding(gray, w, h, i)) continue;
      points[count++] = i;
      if (ink[i] >= strongContrast) strong++;
    }
  }
  if (count < 18) return null;
  // On heavily ruled paper the weak responses can vastly outnumber the
  // writing. Require a distinct pen signal to locate it in that case.
  const ruled = count < candidates * .14;
  if (ruled && strong < 18) return null;
  const all = points.subarray(0, count);
  const selected = ruled ? all.filter(i => ink[i] >= strongContrast) : all;
  let left = w, top = h, right = 0, bottom = 0;
  for (let k = 0; k < selected.length; k++) {
    const i = selected[k];
    const x = i % w, y = Math.floor(i / w);
    left = Math.min(left, x);
    right = Math.max(right, x);
    top = Math.min(top, y);
    bottom = Math.max(bottom, y);
  }
  if (right - left < 12 || bottom - top < 3) return null;
  if (ruled && hasOutsideInk(all, w, h, left, top, right, bottom)) return null;
  return { left, top, right, bottom, faint: strong < selected.length * .16, points: selected };
}

// Project candidate pixels onto rows at each plausible angle. Only rotate
// for a distinct peak that improves substantially on the unrotated image.
function skew(ink, w, h) {
  const { points, left, right } = ink;
  if (right - left < 70 || points.length < 90) return 0;
  const step = Math.ceil(points.length / 6000);
  const bins = new Uint16Array(h + w);
  const scores = [];
  let best = 0;
  for (let degrees = -13; degrees <= 13; degrees++) {
    const slope = Math.tan(degrees * radians);
    bins.fill(0);
    let score = 0;
    for (let k = 0; k < points.length; k += step) {
      const i = points[k];
      const row = Math.round(Math.floor(i / w) - slope * (i % w) + w / 2);
      score += bins[row]++;
    }
    scores.push(score);
    if (score > scores[best]) best = scores.length - 1;
  }
  const angle = best - 13;
  if (Math.abs(angle) < 2 || Math.abs(angle) > 12 || scores[best] < scores[13] * 1.17) return 0;
  // Judge competing directions by the gain over horizontal, so opposing
  // blocks of work cannot vote to straighten one at the expense of the other.
  const gain = scores[best] - scores[13];
  if (scores.some((score, i) => Math.abs(i - best) >= 3 && score - scores[13] >= gain * .6)) return 0;
  return angle * radians;
}

// Horizontal operators do not look like the vertical/curved anchors above.
// Retain nearby runs with paper above and below without letting a full-width
// rule set the crop. Measure proximity against the original anchors only.
function includeOperators(ink, { image, gray }) {
  const { width: w, height: h } = image;
  const { left, top, right, bottom } = ink;
  const reach = Math.min(40, Math.max(16, bottom - top));
  const bounds = { left, top, right, bottom };
  // A slanted rule continues on the neighbouring row. At least one end of
  // a detached sign must instead terminate against visibly lighter paper.
  function endsAtPaper(i, step) {
    const j = i + step;
    return Math.min(gray[j - w], gray[j], gray[j + w]) - gray[i] >= 13;
  }
  for (let y = Math.max(4, top - reach); y <= Math.min(h - 5, bottom + reach); y++) {
    const far = Math.min(8, y, h - 1 - y) * w;
    let start = -1;
    for (let x = 0; x <= w; x++) {
      const i = y * w + x;
      // One distance may land on the other bar of an equals sign or
      // still be inside a thick marker stroke.
      if (x < w && gray[i] <= 242 && Math.max(gray[i - 2 * w], gray[i - 4 * w], gray[i - far]) - gray[i] >= 13 &&
          Math.max(gray[i + 2 * w], gray[i + 4 * w], gray[i + far]) - gray[i] >= 13) {
        if (start < 0) start = x;
        continue;
      }
      if (start < 0) continue;
      if (x - start >= 3 && x - start < w * .7 && start <= right + reach && x >= left - reach &&
          ((start > 0 && endsAtPaper(y * w + start, -1)) || (x < w && endsAtPaper(i - 1, 1)))) {
        bounds.left = Math.min(bounds.left, start);
        bounds.right = Math.max(bounds.right, x - 1);
        bounds.top = Math.min(bounds.top, y);
        bounds.bottom = Math.max(bounds.bottom, y);
      }
      start = -1;
    }
  }
  return bounds;
}

function paddedBounds(ink, w, h, canvas) {
  const mx = Math.max(11, (ink.right - ink.left) * .11);
  const my = Math.max(11, (ink.bottom - ink.top) * .18, mx * .5);
  const x = Math.max(0, Math.floor((ink.left - mx) * canvas.width / w));
  const y = Math.max(0, Math.floor((ink.top - my) * canvas.height / h));
  const endX = Math.min(canvas.width, Math.ceil((ink.right + 1 + mx) * canvas.width / w));
  const endY = Math.min(canvas.height, Math.ceil((ink.bottom + 1 + my) * canvas.height / h));
  return { x, y, width: endX - x, height: endY - y };
}

// Strengthen only existing local differences, keeping colour, smooth paper
// and the dark end of the tonal range. No thresholding or stroke synthesis.
function enhance(ctx, { image, gray }) {
  const { width: w, height: h } = image;
  const pixels = image.data;
  for (let y = 5; y < h - 5; y++) {
    for (let x = 5, i = y * w + x; x < w - 5; x++, i++) {
      const value = gray[i];
      if (value < 12 || value >= 250) continue;
      const local = Math.max(Math.min(gray[i - 5], gray[i + 5]), Math.min(gray[i - 5 * w], gray[i + 5 * w]));
      if (local - value <= 5) continue;
      const delta = Math.min(32, value * .24, (local - value - 4) * 1.08);
      pixels[4 * i] -= delta;
      pixels[4 * i + 1] -= delta;
      pixels[4 * i + 2] -= delta;
    }
  }
  ctx.putImageData(image, 0, 0);
}

function encode(canvas, quality, canShrink = true) {
  const dataUrl = canvas.toDataURL('image/jpeg', quality);
  // Require the JPEG signature (FF D8 FF) as well as the MIME type.
  if (!dataUrl.startsWith(jpegPrefix + '/9j/')) return null;
  const bytes = imageBytes(dataUrl, jpegPrefix);
  if (bytes <= maxBytes) return { dataUrl, width: canvas.width, height: canvas.height };
  if (!canShrink) return null;

  // One proportional retry, with no extra readback or repeated enhancement.
  const factor = Math.sqrt(maxBytes / bytes) * .94;
  const reduced = surface(Math.ceil(canvas.width * factor), Math.ceil(canvas.height * factor));
  try {
    reduced.imageSmoothingQuality = 'medium';
    reduced.scale(factor, factor);
    reduced.drawImage(canvas, 0, 0);
    return encode(reduced.canvas, Math.min(quality, .66), false);
  } finally { reduced.canvas.width = 0; }
}

function render(canvas, region, angle, dense, probe, sample) {
  const { x, y, width, height } = region;
  const c = Math.cos(angle), s = Math.abs(Math.sin(angle));
  const spanX = width * c + height * s, spanY = height * c + width * s;
  // A dense page would exceed the budget at 1280 square. Bound the first
  // readback by area as well as edge length before paying for JPEG encoding.
  const scale = Math.min(1, 1280 / Math.max(spanX, spanY), (dense ? 640 : 960) / Math.sqrt(spanX * spanY));
  const w = Math.min(1280, Math.ceil(spanX * scale)), h = Math.min(1280, Math.ceil(spanY * scale));
  const quality = dense && w * h >= 400000 ? .61 : .84;
  // If the probe already contains the exact requested pixels, avoid a second
  // resample and GPU readback. Never use a probe of a different crop.
  if (sample && !angle && w === sample.image.width && h === sample.image.height && w * height === h * width) {
    enhance(probe, sample);
    return encode(probe.canvas, quality);
  }
  const ctx = surface(w, h, probe.canvas);
  ctx.translate(w / 2, h / 2);
  ctx.rotate(-angle);
  ctx.scale(scale, scale);
  ctx.imageSmoothingQuality = 'medium';
  ctx.drawImage(canvas, x, y, width, height, -width / 2, -height / 2, width, height);
  enhance(ctx, readPixels(ctx));
  return encode(ctx.canvas, quality);
}

// Synchronous freeze_frame helper. The caller owns the upright original;
// use only detached canvases and never substitute a detail for the PNG.
export function createAnswerDetail(canvas, focus = null) {
  let probe;
  try {
    if (!(canvas instanceof HTMLCanvasElement) || canvas.width > 1920 || canvas.height > 1920) return null;
    const source = focus ?? { x: 0, y: 0, width: canvas.width, height: canvas.height };
    const { x, y, width, height } = source;
    if (![x, y, width, height].every(Number.isInteger) || x < 0 || y < 0 || width < 24 || height < 12 ||
        x + width > canvas.width || y + height > canvas.height) return null;
    const scale = Math.min(1, 640 / Math.max(width, height));
    const w = Math.round(width * scale), h = Math.round(height * scale);
    if (w < 24 || h < 12) return null;
    probe = surface(w, h);
    probe.imageSmoothingQuality = 'medium';
    probe.drawImage(canvas, x, y, width, height, 0, 0, w, h);
    const sample = readPixels(probe);
    const ink = findInk(sample);
    if (!ink) return null;
    const angle = skew(ink, w, h);
    let region = source;
    if (!focus) {
      const bounds = paddedBounds(includeOperators(ink, sample), w, h, canvas);
      if (bounds.width * bounds.height < canvas.width * canvas.height * .65) region = bounds;
      else if (!ink.faint && !angle) return null;
    }
    const dense = ink.points.length > w * h * .055;
    return render(canvas, region, angle, dense, probe, region === source ? sample : null);
  } catch {
    // A failed readback or encode must not abort a review.
    return null;
  } finally { if (probe) probe.canvas.width = 0; }
}
