const rescan = '请在电脑端视频展台点「连接手机」，扫新码连接。';
const byId = id => document.getElementById(id);

export function phoneNotice(message, kind = '', retry) {
  const notice = byId('phoneNotice');
  notice.textContent = message;
  notice.dataset.kind = kind;
  byId('retryPhone').hidden = !retry;
  byId('retryPhone').onclick = retry || null;
}

export function invalidPair() { phoneNotice(rescan); }

export function cameraHardware() {
  const controls = byId('phoneHardware'), torch = byId('phoneTorch'), label = byId('phoneZoomLabel');
  const zoom = byId('phoneZoom'), value = byId('phoneZoomValue'), status = byId('phoneHardwareStatus');
  const fraction = new Intl.NumberFormat('zh-CN', { minimumFractionDigits: 1, maximumFractionDigits: 2 });
  let camera, timer;

  function readout(multiplier) {
    const text = fraction.format(multiplier);
    value.value = text + '×';
    zoom.setAttribute('aria-valuetext', text + ' 倍');
  }

  async function apply(current, changes) {
    if (!current || document.hidden) return;
    current.desired = { ...current.desired, ...changes };
    if (current.pending) return;
    current.pending = true;
    try {
      while (camera === current) {
        const desired = current.desired;
        let failed = false;
        try {
          await current.track.applyConstraints({ ...current.constraints, advanced: [
            ...(current.constraints.advanced || []), ...Object.entries(desired).map(([name, setting]) => ({ [name]: setting }))
          ] });
        } catch { failed = true; }
        if (camera !== current) return;
        const settings = current.track.getSettings?.() || {};
        for (const name of Object.keys(desired)) {
          const reported = settings[name];
          if (reported !== undefined && reported !== desired[name] &&
              (name !== 'zoom' || Math.abs(reported - desired[name]) > .01)) failed = true;
          current.actual[name] = reported ?? (failed ? current.actual[name] : desired[name]);
        }
        if (current.desired !== desired) continue;
        current.desired = { ...current.actual };
        torch.setAttribute('aria-pressed', String(current.actual.torch ?? false));
        if (!label.hidden && timer === undefined) { zoom.value = current.actual.zoom; readout(Number(zoom.value)); }
        status.textContent = failed ? '摄像头设置未应用，请重试。' : '';
        return;
      }
    } finally { current.pending = false; }
  }

  torch.onclick = () => { if (camera && !torch.disabled) void apply(camera, { torch: !camera.desired.torch }); };
  zoom.oninput = () => {
    if (!camera || zoom.disabled) return;
    readout(Number(zoom.value));
    timer ??= setTimeout(flushZoom, 100);
  };
  function flushZoom() {
    clearTimeout(timer); timer = undefined;
    if (camera && !zoom.disabled) void apply(camera, { zoom: Number(zoom.value) });
  }
  zoom.onchange = flushZoom;

  return (track, disabled) => {
    torch.disabled = zoom.disabled = !!disabled;
    if (camera?.track === track && camera) return;
    clearTimeout(timer); timer = undefined;
    camera = null;
    controls.hidden = torch.hidden = label.hidden = true;
    status.textContent = '';
    if (!track?.getCapabilities || !track.applyConstraints) return;
    try {
      const options = track.getCapabilities(), settings = track.getSettings?.() || {};
      const hasTorch = options.torch === true || options.torch?.includes?.(true);
      const range = options.zoom;
      const hasZoom = Number.isFinite(range?.min) && Number.isFinite(range?.max) && range.max > range.min;
      if (!hasTorch && !hasZoom) return;
      const actual = {};
      if (hasTorch) {
        actual.torch = settings.torch === true;
        torch.setAttribute('aria-pressed', String(actual.torch));
      }
      if (hasZoom) {
        zoom.min = range.min; zoom.max = range.max; zoom.step = range.step > 0 ? range.step : 'any';
        zoom.value = settings.zoom ?? range.min;
        actual.zoom = Number(zoom.value);
        readout(actual.zoom);
      }
      camera = { track, constraints: track.getConstraints?.() || {}, actual, desired: { ...actual } };
      torch.hidden = !hasTorch; label.hidden = !hasZoom; controls.hidden = false;
    } catch { /* The stream can still be displayed without hardware controls. */ }
  };
}

// A 1 s, 16×16 H.264 MP4 with an AAC track that decodes to digital silence.
// Chromium's media wake lock needs an audio track with the element unmuted.
const wakeVideoBytes =
  'AAAAIGZ0eXBpc29tAAACAGlzb21pc28yYXZjMW1wNDEAAAWzbW9vdgAAAGxtdmhkAAAAAAAAAAAAAAAAAAAD6AAAA+gAAQAAAQAA' +
  'AAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAwAA' +
  'Aml0cmFrAAAAXHRraGQAAAADAAAAAAAAAAAAAAABAAAAAAAAA+gAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAA' +
  'AAAAAAAAAAAAAABAAAAAABAAAAAQAAAAAAAkZWR0cwAAABxlbHN0AAAAAAAAAAEAAAPoAAAAAAABAAAAAAHhbWRpYQAAACBtZGhk' +
  'AAAAAAAAAAAAAAAAAABAAAAAQABVxAAAAAAALWhkbHIAAAAAAAAAAHZpZGUAAAAAAAAAAAAAAABWaWRlb0hhbmRsZXIAAAABjG1p' +
  'bmYAAAAUdm1oZAAAAAEAAAAAAAAAAAAAACRkaW5mAAAAHGRyZWYAAAAAAAAAAQAAAAx1cmwgAAAAAQAAAUxzdGJsAAAAuHN0c2QA' +
  'AAAAAAAAAQAAAKhhdmMxAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAABAAEABIAAAASAAAAAAAAAABDExhdmMgbGlieDI2NAAAAAAA' +
  'AAAAAAAAAAAAAAAAAAAAGP//AAAALmF2Y0MBQsAK/+EAFmdCwArZHsBEAAADAAQAAAMAIDxImSABAAVoy4PLIAAAABBwYXNwAAAA' +
  'AQAAAAEAAAAUYnRydAAAAAAAAAFgAAAAAAAAABhzdHRzAAAAAAAAAAEAAAAEAAAQAAAAABRzdHNzAAAAAAAAAAEAAAABAAAAHHN0' +
  'c2MAAAAAAAAAAQAAAAEAAAABAAAAAQAAACRzdHN6AAAAAAAAAAAAAAAEAAAADwAAAAoAAAAKAAAACQAAACBzdGNvAAAAAAAAAAQA' +
  'AAX4AAAGFwAABjEAAAZLAAACmXRyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAIAAAAAAAAD6AAAAAAAAAAAAAAAAQEAAAAAAQAA' +
  'AAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAACRlZHRzAAAAHGVsc3QAAAAAAAAAAQAAA+gAAAQAAAEA' +
  'AAAAAhFtZGlhAAAAIG1kaGQAAAAAAAAAAAAAAAAAAD6AAABCgFXEAAAAAAAtaGRscgAAAAAAAAAAc291bgAAAAAAAAAAAAAAAFNv' +
  'dW5kSGFuZGxlcgAAAAG8bWluZgAAABBzbWhkAAAAAAAAAAAAAAAkZGluZgAAABxkcmVmAAAAAAAAAAEAAAAMdXJsIAAAAAEAAAGA' +
  'c3RibAAAAH5zdHNkAAAAAAAAAAEAAABubXA0YQAAAAAAAAABAAAAAAAAAAAAAQAQAAAAAD6AAAAAAAA2ZXNkcwAAAAADgICAJQAC' +
  'AASAgIAXQBUAAAAAAC7gAAACfwWAgIAFFAhW5QAGgICAAQIAAAAUYnRydAAAAAAAAC7gAAACfwAAACBzdHRzAAAAAAAAAAIAAAAQ' +
  'AAAEAAAAAAEAAAKAAAAAKHN0c2MAAAAAAAAAAgAAAAEAAAABAAAAAQAAAAIAAAAEAAAAAQAAAFhzdHN6AAAAAAAAAAAAAAARAAAA' +
  'FQAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAEAAAABAAAAAQAAAAkc3RjbwAA' +
  'AAAAAAAFAAAF4wAABgcAAAYhAAAGOwAABlQAAAAac2dwZAEAAAByb2xsAAAAAgAAAAH//wAAABxzYmdwAAAAAHJvbGwAAAABAAAA' +
  'EQAAAAEAAAA9dWR0YQAAADVtZXRhAAAAAAAAACFoZGxyAAAAAAAAAABtZGlyYXBwbAAAAAAAAAAAAAAAAAhpbHN0AAAACGZyZWUA' +
  'AACJbWRhdN4CAExhdmM2Mi4yMy4xMDIAAjBADgAAAAtliIQEvJigADijgAEYIAcBGCAHARggBwEYIAcAAAAGQZo4CXqAARggBwEY' +
  'IAcBGCAHARggBwAAAAZBmlQCPqABGCAHARggBwEYIAcBGCAHAAAABUGaYBD1ARggBwEYIAcBGCAHARggBw==';

export function screenWakeLock(onChange) {
  let wanted = false, pending = false, lock, retry, generation = 0;
  let state = 'idle', fallback, nativeFailed = false, mediaFailed = false, played = false, tapped = false;
  const eligible = () => wanted && !document.hidden;
  function publish(next) {
    if (state !== next) { state = next; onChange?.(state); }
  }
  function stopFallback() {
    if (!fallback) return;
    const { video, url } = fallback;
    fallback = null;
    video.pause(); video.removeAttribute('src'); video.load(); video.remove();
    URL.revokeObjectURL(url);
  }
  function startFallback(fromGesture) {
    if (!onChange || !eligible() || lock || !nativeFailed || fallback || mediaFailed) return;
    function failed(error) {
      if (fallback?.video !== video) return;
      mediaFailed = fromGesture || error?.name !== 'NotAllowedError';
      if (!mediaFailed) played = false;
      stopFallback();
      publish(mediaFailed ? 'unavailable' : 'needs-tap');
    }
    const video = document.createElement('video');
    video.className = 'phone-wake-video';
    video.loop = video.playsInline = true;
    video.setAttribute('aria-hidden', 'true');
    video.addEventListener('playing', () => {
      if (fallback?.video !== video || !eligible()) return;
      played = true; publish('fallback');
    });
    video.addEventListener('error', failed);
    video.addEventListener('pause', failed);
    try {
      const bytes = Uint8Array.from(atob(wakeVideoBytes), char => char.charCodeAt(0));
      const url = URL.createObjectURL(new Blob([bytes], { type: 'video/mp4' }));
      fallback = { video, url };
      video.src = url;
      document.body.append(video);
      video.play()?.catch(failed);
    } catch {
      if (fallback) failed();
      else { mediaFailed = true; publish('unavailable'); }
    }
  }
  function schedule() {
    if (eligible() && typeof navigator.wakeLock?.request === 'function')
      retry ??= setTimeout(() => { retry = undefined; void request(); }, 3000);
  }
  function noNativeLock(fromGesture = false) {
    nativeFailed = true;
    if (!fallback) {
      publish(mediaFailed ? 'unavailable' : 'needs-tap');
      const activeTap = tapped && navigator.userActivation?.isActive;
      if (played || activeTap) startFallback(fromGesture || activeTap);
    }
    schedule();
  }

  async function request(fromGesture = false) {
    if (lock?.released) lock = null;
    if (!eligible() || pending || lock) return;
    if (typeof navigator.wakeLock?.request !== 'function') { noNativeLock(fromGesture); return; }
    const current = generation;
    pending = true;
    try {
      const result = await navigator.wakeLock.request('screen');
      if (current !== generation || !eligible()) { if (!result.released) await result.release(); return; }
      if (result.released) { noNativeLock(); return; }
      lock = result;
      lock.addEventListener('release', () => {
        if (lock !== result) return;
        lock = null; if (eligible()) noNativeLock();
      }, { once: true });
      nativeFailed = mediaFailed = false;
      clearTimeout(retry); retry = undefined;
      stopFallback();
      publish('active');
    } catch { if (current === generation && eligible()) noNativeLock(); }
    finally { if (current === generation) pending = false; }
  }

  function gesture(event) {
    if (!event.isTrusted || !eligible() || lock && !lock.released) return;
    if (event.type === 'pointerdown' && navigator.userActivation?.isActive === false) return;
    if (event.type === 'pointerdown') { void request(true); return; }
    tapped = true;
    // Do both calls within the gesture when a prior native request was rejected.
    // If the native request wins, its result immediately disposes the video.
    if (!fallback) mediaFailed = false;
    void request(true);
    startFallback(true);
  }
  if (onChange) {
    document.addEventListener('pointerdown', gesture, { passive: true });
    document.addEventListener('click', gesture, { passive: true });
  }
  return active => {
    active = !!active && !document.hidden;
    if (active === wanted) return;
    wanted = active;
    if (active) { void request(); return; }
    ++generation; pending = false;
    nativeFailed = mediaFailed = tapped = false;
    clearTimeout(retry); retry = undefined;
    const previous = lock;
    lock = null;
    if (previous && !previous.released) previous.release().catch(() => {});
    stopFallback();
    publish('idle');
  };
}
