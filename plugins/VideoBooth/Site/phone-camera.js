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
export function wakeLockHint() {
  return typeof navigator.wakeLock?.request === 'function' ? '' : '请保持屏幕常亮，或改用系统浏览器打开。';
}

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

export function screenWakeLock() {
  let wanted = false, pending = false, lock, retry, generation = 0;
  function schedule() {
    if (wanted && !document.hidden) retry ??= setTimeout(() => { retry = undefined; void request(); }, 3000);
  }
  async function request() {
    if (lock?.released) lock = null;
    if (!wanted || document.hidden || pending || lock || typeof navigator.wakeLock?.request !== 'function') return;
    const current = generation;
    pending = true;
    try {
      const result = await navigator.wakeLock.request('screen');
      if (current !== generation || !wanted || document.hidden) { await result.release(); return; }
      if (result.released) { schedule(); return; }
      lock = result;
      lock.addEventListener('release', () => {
        if (lock !== result) return;
        lock = null; schedule();
      }, { once: true });
    } catch { if (current === generation) schedule(); }
    finally { if (current === generation) pending = false; }
  }
  return active => {
    wanted = active;
    if (active) { void request(); return; }
    ++generation; pending = false;
    clearTimeout(retry); retry = undefined;
    const previous = lock;
    lock = null;
    if (previous) previous.release().catch(() => {});
  };
}
