const quarter = value => Number.isInteger(value) && value % 90 === 0 ? ((value % 360) + 360) % 360 : 0;
export function screenAngle() {
  const angle = window.screen.orientation?.angle ?? window.orientation;
  return quarter(angle);
}
export function orientationState(value) {
  if (!value || typeof value.locked !== 'boolean'
    || !['rotation', 'baseAngle', 'sourceAngle'].every(key => Number.isInteger(value[key]) && value[key] >= 0 && value[key] < 360 && value[key] % 90 === 0)) return null;
  return { locked: value.locked, rotation: value.rotation, baseAngle: value.baseAngle, sourceAngle: value.sourceAngle };
}
export function renderOrientationControls(state, live, locks = ['lockOrientation'], rotations = ['rotateVideo']) {
  for (const id of locks) {
    const button = document.getElementById(id); if (!button) continue;
    button.disabled = !live; button.setAttribute('aria-pressed', String(state.locked));
    button.textContent = state.locked ? '解除锁定' : '锁定方向';
    button.title = state.locked ? '解除画面方向锁定' : '保持当前画面方向';
  }
  for (const id of rotations) { const button = document.getElementById(id); if (button) button.disabled = !live; }
}

// Rotate the rendered video rather than restarting its camera or changing the phone's system settings.
export class VideoOrientation {
  constructor(video, onChange, followScreen = false) {
    this.video = video; this.onChange = onChange; this.followScreen = followScreen; this.mirror = false;
    this.state = { locked: false, rotation: 0, baseAngle: 0, sourceAngle: followScreen ? screenAngle() : 0 };
    this.resize = () => this.refresh();
    this.turn = () => {
      if (!this.followScreen) return;
      const angle = screenAngle();
      if (angle === this.state.sourceAngle) return;
      this.state.sourceAngle = angle; this.refresh(true);
    };
    video.addEventListener('resize', this.resize);
    video.addEventListener('loadedmetadata', this.resize);
    this.observer = new ResizeObserver(this.resize); this.observer.observe(video.parentElement);
    if (followScreen) {
      window.screen.orientation?.addEventListener('change', this.turn);
      window.addEventListener('orientationchange', this.turn);
      window.addEventListener('resize', this.turn);
    }
  }
  get angle() { return quarter(this.state.rotation + (this.state.locked ? this.state.sourceAngle - this.state.baseAngle : 0)); }
  dimensions() {
    const { videoWidth: width, videoHeight: height } = this.video;
    return this.angle % 180 ? { width: height, height: width } : { width, height };
  }
  set(value) {
    const state = orientationState(value); if (!state) return false;
    this.state = state; this.refresh(); return true;
  }
  toggle() {
    // Keep the current view when unlocking, and start the next lock from that view.
    this.state.rotation = this.angle;
    this.state.locked = !this.state.locked; this.state.baseAngle = this.state.sourceAngle;
    this.refresh(true);
  }
  rotate() { this.state.rotation = quarter(this.state.rotation + 90); this.refresh(true); }
  refresh(changed = false) {
    const width = this.video.videoWidth, height = this.video.videoHeight;
    if (width && height) {
      const size = this.dimensions(), bounds = this.video.parentElement;
      const scale = Math.min(bounds.clientWidth / size.width, bounds.clientHeight / size.height);
      const angle = this.angle;
      const layout = [width * scale, height * scale, angle, this.mirror];
      if (scale > 0 && !layout.every((value, i) => value === this.layout?.[i])) {
        this.layout = layout;
        this.video.style.setProperty('--video-width', layout[0] + 'px');
        this.video.style.setProperty('--video-height', layout[1] + 'px');
        this.video.style.setProperty('--video-angle', angle + 'deg');
        this.video.style.setProperty('--video-mirror', this.mirror ? '-1' : '1');
        this.video.toggleAttribute('data-quarter-turn', angle % 180 !== 0);
        this.video.toggleAttribute('data-oriented', angle !== 0 || this.mirror);
      }
    }
    this.onChange?.({ ...this.state }, changed);
  }
  dispose() {
    this.observer.disconnect(); this.video.removeEventListener('resize', this.resize); this.video.removeEventListener('loadedmetadata', this.resize);
    window.screen.orientation?.removeEventListener('change', this.turn);
    window.removeEventListener('orientationchange', this.turn); window.removeEventListener('resize', this.turn);
  }
}

export class PictureViewport {
  constructor(element) {
    this.element = element;
    this.scale = 1;
    this.x = this.y = 0;
  }
  update(scale, x, y, size) {
    const width = this.element.clientWidth, height = this.element.clientHeight;
    const fit = size.width && size.height ? Math.min(width / size.width, height / size.height) : 0;
    this.scale = Math.max(1, Math.min(4, scale));
    const limit = (image, view) => Math.max(0, (image * fit * this.scale - view) / 2);
    const clamp = (value, bound) => Math.min(bound, Math.max(-bound, value));
    this.x = clamp(x, limit(size.width, width));
    this.y = clamp(y, limit(size.height, height));
    this.element.style.transform = this.scale === 1 ? '' : `translate(${this.x}px, ${this.y}px) scale(${this.scale})`;
    // The native window rounds to whole physical pixels. Fill that last pixel without cropping.
    const rounding = 2 / window.devicePixelRatio;
    return fit > 0 && width - size.width * fit <= rounding && height - size.height * fit <= rounding;
  }
}
