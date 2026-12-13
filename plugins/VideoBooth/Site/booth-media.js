// Ordered, peer-only JPEGs. Keep each transfer bounded and independent of signaling.
const limits = { freeze_thumb: 40 * 1024, question_preview: 250 * 1024, freeze_hq_frame: 1536 * 1024 };
export function mediaChannel(channel, onPhone, current, received, ready) {
  channel.binaryType = 'arraybuffer';
  let frame = null, timer;
  const clear = () => { frame = null; clearTimeout(timer); };
  channel.onclose = clear;
  channel.onopen = () => { if (current()) ready?.(); };
  channel.onmessage = ({ data }) => {
    if (!current()) return clear();
    if (typeof data === 'string') {
      clear();
      if (data.length > 512) return;
      let header;
      try { header = JSON.parse(data); } catch { return; }
      if (!header || !Object.hasOwn(limits, header.kind) || onPhone === (header.kind === 'freeze_hq_frame') ||
          !Number.isSafeInteger(header.workItemId) || !Number.isSafeInteger(header.size) || header.size < 4 || header.size > limits[header.kind]) return;
      frame = { header, chunks: [], size: 0 };
      timer = setTimeout(clear, 5000);
      return;
    }
    if (!frame || !(data instanceof ArrayBuffer) || !data.byteLength || data.byteLength > 16384 ||
        frame.size + data.byteLength > frame.header.size || frame.chunks.length >= 96) return clear();
    frame.size += data.byteLength;
    frame.chunks.push(data);
    if (frame.size !== frame.header.size) return;
    const { header, chunks } = frame;
    clear();
    const bytes = new Uint8Array(chunks[0]);
    if (bytes[0] !== 255 || bytes[1] !== 216) return;
    void Promise.resolve(received(header, new Blob(chunks, { type: 'image/jpeg' }))).catch(() => {});
  };
  let queue = Promise.resolve();
  return (header, blob, valid = () => true) => {
    if (!blob || blob.size > limits[header.kind] || channel.readyState !== 'open') return;
    queue = queue.then(async () => {
      const bytes = await blob.arrayBuffer();
      if (!current() || !valid() || channel.readyState !== 'open') return;
      channel.send(JSON.stringify({ ...header, size: bytes.byteLength }));
      const deadline = performance.now() + 4000;
      for (let start = 0; start < bytes.byteLength; start += 16384) {
        while (channel.bufferedAmount > 256 * 1024) {
          if (!current() || !valid() || performance.now() > deadline) return;
          await new Promise(resolve => setTimeout(resolve, 20));
        }
        if (!current() || !valid() || channel.readyState !== 'open') return;
        channel.send(bytes.slice(start, start + 16384));
      }
    }).catch(() => {});
  };
}

export async function snapshot(source, kind) {
  const image = typeof source === 'string' ? new Image() : source;
  if (image !== source) { image.src = source; await image.decode(); }
  const w = image.videoWidth || image.naturalWidth, h = image.videoHeight || image.naturalHeight;
  if (!w || !h) return null;
  const canvas = document.createElement('canvas');
  const limit = { freeze_thumb: 480, question_preview: 1280, freeze_hq_frame: 1920 }[kind];
  const scale = Math.min(1, limit / Math.max(w, h));
  canvas.width = Math.max(1, Math.round(w * scale)); canvas.height = Math.max(1, Math.round(h * scale));
  canvas.getContext('2d').drawImage(image, 0, 0, canvas.width, canvas.height);
  for (const quality of [.9, .72, .52]) {
    const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', quality));
    if (blob && blob.size <= limits[kind]) return blob;
  }
  return null;
}
