import { drawOrientedFrame, frozenCanvas, imageBytes } from './managed-review.js';
import { createAnswerDetail } from './answer-detail.js';

// The phone, keyboard and pointer all address the same upright image, independent of DPI,
// picture viewport and an optional higher-resolution replacement of that exact still.
export const units = 10000;
const clamp = (value, low, high) => Math.max(low, Math.min(value, high));

export function validFocus(rect) {
  if (!rect || typeof rect !== 'object' || Object.keys(rect).length !== 4) return false;
  const { x, y, width, height } = rect;
  return [x, y, width, height].every(Number.isSafeInteger) && x >= 0 && y >= 0 &&
    width > 0 && height > 0 && width <= units - x && height <= units - y;
}

export function pixelFocus(frame, area) {
  if (!area) return null;
  if (!validFocus(area)) throw new Error('请重新框选要点评的地方。');
  const px = n => Math.round(frame.width * n / units);
  const py = n => Math.round(frame.height * n / units);
  const x = Math.min(frame.width - 1, px(area.x)), y = Math.min(frame.height - 1, py(area.y));
  return { x, y, width: Math.max(1, px(area.x + area.width) - x), height: Math.max(1, py(area.y + area.height) - y) };
}

export function pictureRect(plane, size, fills) {
  const box = plane.getBoundingClientRect();
  if (!size.width || !size.height || !box.width || !box.height) return null;
  const scale = Math.min(box.width / size.width, box.height / size.height);
  const width = fills ? box.width : size.width * scale, height = fills ? box.height : size.height * scale;
  return { left: box.left + (box.width - width) / 2, top: box.top + (box.height - height) / 2, width, height };
}

export function picturePoint(box, clientX, clientY, clip = false) {
  if (!box) return null;
  const x = Math.round((clientX - box.left) * units / box.width);
  const y = Math.round((clientY - box.top) * units / box.height);
  if (!clip && (x < 0 || x > units || y < 0 || y > units)) return null;
  return { x: clamp(x, 0, units), y: clamp(y, 0, units) };
}

export function changeArea(area, dx, dy, resize) {
  const { x, y, width, height } = area;
  return resize
    ? { x, y, width: clamp(width + dx, Math.min(400, width), units - x), height: clamp(height + dy, Math.min(400, height), units - y) }
    : { x: clamp(x + dx, 0, units - width), y: clamp(y + dy, 0, units - height), width, height };
}

// A late still is optional. Compare small regions rather than averaging a few
// changed digits into a large area of white paper. Keep the original on doubt.
export function sameHeldPage(frame, bitmap) {
  const source = frozenCanvas(frame);
  if (!source) return false;
  const side = 192, tile = 12;
  const buffer = document.createElement('canvas');
  buffer.width = buffer.height = side * 4;
  const draw = buffer.getContext('2d');
  draw.imageSmoothingQuality = 'high';
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = side;
  const context = canvas.getContext('2d', { willReadFrequently: true });
  context.imageSmoothingQuality = 'high';
  const sample = (image, angle, mirror) => {
    // Identical resampling for the WebRTC still and the JPEG avoids aliasing thin strokes.
    drawOrientedFrame(draw, buffer, image, angle, mirror);
    context.drawImage(buffer, 0, 0, side, side);
    return context.getImageData(0, 0, side, side).data;
  };
  const a = sample(source, 0, false);
  const b = sample(bitmap, frame.rotation, frame.mirrored);
  for (let top = 0; top < side; top += tile) for (let left = 0; left < side; left += tile) {
    let total = 0, changed = 0;
    for (let y = top; y < top + tile; ++y) for (let x = left; x < left + tile; ++x) {
      const i = (y * side + x) * 4;
      const delta = (Math.abs(a[i] - b[i]) + Math.abs(a[i + 1] - b[i + 1]) + Math.abs(a[i + 2] - b[i + 2])) / 3;
      if (delta > 86 || (delta > 55 && ++changed > 3)) return false;
      total += delta;
    }
    if (total > 10 * tile * tile) return false;
  }
  // A one-pixel stroke (minus to plus) or a decimal point can disappear in
  // the thumbnail. Never shrink the candidate for this second check. Reducing
  // a 1080p still to 360p can erase the very stroke we need to reject.
  const width = frame.rotation % 180 ? bitmap.height : bitmap.width;
  const height = frame.rotation % 180 ? bitmap.width : bitmap.height;
  canvas.width = width;
  canvas.height = height;
  context.imageSmoothingQuality = 'high';
  context.drawImage(source, 0, 0, width, height);
  buffer.width = width;
  buffer.height = height;
  draw.imageSmoothingQuality = 'high';
  drawOrientedFrame(draw, buffer, bitmap, frame.rotation, frame.mirrored);
  const oldPixels = context.getImageData(0, 0, width, height).data;
  const newPixels = draw.getImageData(0, 0, width, height).data;
  const light = (p, i) => (p[i] + p[i + 1] * 2 + p[i + 2]) >> 2;
  const tolerance = 72;
  const radius = Math.min(3, Math.max(1, Math.round(Math.max(width / source.width, height / source.height))));
  for (let y = 0; y < height; ++y) for (let x = 0; x < width; ++x) {
    const i = 4 * (y * width + x);
    const before = light(oldPixels, i), after = light(newPixels, i);
    if (Math.abs(before - after) <= tolerance) continue;
    const other = before > after ? oldPixels : newPixels;
    const limit = Math.min(before, after) + tolerance;
    let found = false;
    for (let row = Math.max(0, y - radius); row <= Math.min(height - 1, y + radius) && !found; ++row)
      for (let col = Math.max(0, x - radius); col <= Math.min(width - 1, x + radius); ++col)
        if (light(other, 4 * (row * width + col)) <= limit) { found = true; break; }
    if (!found) return false;
  }
  return true;
}

// Never keep the source PNG, timeline, microphone epoch or EXIF in the comparison list.
export function sampleImage(frame, area) {
  const source = frozenCanvas(frame);
  if (!source) throw new Error('请重新定格后再加入对比。');
  const { x, y, width, height } = pixelFocus(frame, area) || { x: 0, y: 0, width: frame.width, height: frame.height };
  const canvas = document.createElement('canvas'), prefix = 'data:image/jpeg;base64,';
  const ctx = canvas.getContext('2d', { alpha: false });
  for (let edge = Math.min(1280, Math.max(width, height)); edge >= 1; edge = Math.floor(edge * .72)) {
    const scale = edge / Math.max(width, height);
    canvas.width = Math.max(1, Math.round(width * scale));
    canvas.height = Math.max(1, Math.round(height * scale));
    ctx.imageSmoothingQuality = 'high';
    ctx.drawImage(source, x, y, width, height, 0, 0, canvas.width, canvas.height);
    for (const quality of [.88, .74, .6]) {
      const dataUrl = canvas.toDataURL('image/jpeg', quality);
      if (dataUrl.startsWith(prefix) && imageBytes(dataUrl, prefix) <= 128 * 1024)
        return { dataUrl, width: canvas.width, height: canvas.height };
    }
    if (edge <= 480) break;
  }
  throw new Error('这张作业未能加入对比，请框选需要的部分再试。');
}

export function reviewAnswer(frame, supportsContext, area, comparisons) {
  if (!supportsContext) {
    if (area || comparisons.length) throw new Error('请更新教室端后再使用框选或对比点评。');
    return frame;
  }
  const answer = { ...frame }, focus = pixelFocus(frame, area);
  if (focus) answer.focus = focus;
  if (comparisons.length) answer.comparisons = comparisons.slice();
  try {
    const detail = createAnswerDetail(frozenCanvas(frame), focus);
    if (detail) answer.detail = detail;
  } catch { /* An optional local enhancement must never block review of the original. */ }
  return answer;
}
