'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test, before, after } = require('node:test');
const { gzipSync } = require('node:zlib');
const { chromium } = require('playwright');

const site = path.resolve(__dirname, '../plugins/VideoBooth/Site');
const portrait = path.resolve(__dirname, '../web_controller/assets/banban/portrait.webp');
const origin = 'http://127.0.0.1';
const prefix = '/videobooth-connect';
const onlineAssets = [
  'banban-portrait.webp', 'booth-media.js', 'control-focus.css', 'orientation.js', 'phone-camera.js',
  'phone.js', 'shared.js', 'styles.css'
];
let browser;
before(async () => { browser = await chromium.launch({ channel: 'msedge', headless: true }); });
after(async () => { await browser?.close(); });

async function phonePage(t, { portal = false, blank = false, online = false, query = '?room=room&join=join',
  phoneStatuses = [200], legacyTimeout = false, userAgent, wakeMode = 'native', narrow = false } = {}) {
  const base = online ? prefix : '';
  const pageOrigin = online ? 'https://videobooth.example.test' : origin;
  const signalUrl = pageOrigin.replace(/^http/, 'ws') + base + '/signal';
  // Match the online response policy in server/videobooth_connect.py.
  const headers = online ? {
    'Content-Security-Policy': "default-src 'none'; script-src 'self'; style-src 'self'; " +
      "img-src 'self' blob:; media-src 'self' blob:; connect-src 'self' " + new URL(signalUrl).origin + '; ' +
      "object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'",
    'Permissions-Policy': 'camera=(self), microphone=(self)',
    'X-Content-Type-Options': 'nosniff',
    'Referrer-Policy': 'no-referrer',
    'Cache-Control': 'no-store'
  } : {};
  const viewport = online ? { width: narrow ? 320 : 390, height: 844 } : { width: 360, height: 760 };
  const page = await browser.newPage({ viewport, hasTouch: online, isMobile: online, reducedMotion: 'reduce', userAgent });
  t.after(() => page.close());
  const errors = [], requests = [], responses = [];
  let phoneCalls = 0;
  page.on('pageerror', error => errors.push(error.message));
  page.on('response', response => responses.push([new URL(response.url()).pathname, response.status()]));
  t.after(() => assert.deepEqual(errors, []));
  await page.route('**/*', route => {
    const url = new URL(route.request().url());
    assert.equal(url.origin, pageOrigin);
    requests.push(url.pathname);
    if (!url.pathname.startsWith(base + '/')) return route.fulfill({ status: 404 });
    const pathname = url.pathname.slice(base.length);
    if (pathname === '/blank') return route.fulfill({ contentType: 'text/html', body: '<!doctype html>' });
    if (pathname === '/api/phone') {
      const status = phoneStatuses[Math.min(phoneCalls++, phoneStatuses.length - 1)];
      return route.fulfill({ status, json: status === 200 ? {
        room: url.searchParams.get('room'), key: url.searchParams.get('join'), signalUrl, online,
        ...(online ? { iceRefreshUrl: 'api/phone' + url.search } : {})
      } : {} });
    }
    if (pathname === '/api/phone-status') return route.fulfill({ status: 204 });
    if (pathname === '/api/phone-preparation/request') return route.fulfill({ status: 404 });
    const name = pathname === '/phone' ? 'phone.html' : pathname.split('/').at(-1);
    if (online && pathname !== '/phone' && (!onlineAssets.includes(name) || pathname !== '/assets/' + name)) return route.fulfill({ status: 404 });
    const file = name === 'banban-portrait.webp' ? portrait : path.join(site, name);
    if (!fs.existsSync(file) || !fs.statSync(file).isFile()) return route.fulfill({ status: 404 });
    const contentType = name === 'banban-portrait.webp' ? 'image/webp'
      : name.endsWith('.js') ? 'text/javascript' : name.endsWith('.css') ? 'text/css' : 'text/html';
    return route.fulfill({ path: file, contentType, headers });
  });
  await page.clock.install();
  const candidate = 'a=candidate:1 1 udp 2122260223 192.168.0.2 12345 typ host\r\n';
  await page.addInitScript(({ candidate, online, legacyTimeout, wakeMode }) => {
    window.captures = []; window.peers = []; window.wire = []; window.constraints = []; window.hardwareChanges = [];
    window.audioConstraints = []; window.audioCaptures = [];
    window.cspViolations = [];
    document.addEventListener('securitypolicyviolation', event => cspViolations.push([event.violatedDirective, event.blockedURI]));
    if (legacyTimeout) {
      AbortSignal.timeout = undefined;
      const fetch = window.fetch.bind(window);
      window.phoneSignals = [];
      window.fetch = (url, options) => {
        if (typeof url === 'string' && url.startsWith('api/phone?')) phoneSignals.push(options.signal);
        return fetch(url, options);
      };
    }
    const wakeFixture = window.wakeFixture = { denied: wakeMode !== 'native', blockNextPlay: false, locks: [], created: [], revoked: [] };
    const realPlay = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function () {
      if (this.matches('.phone-wake-video') && (wakeMode === 'blocked' || wakeFixture.blockNextPlay)) {
        wakeFixture.blockNextPlay = false;
        return Promise.reject(new DOMException('', 'NotAllowedError'));
      }
      return online ? realPlay.call(this) : Promise.resolve();
    };
    Object.defineProperty(navigator, 'wakeLock', { configurable: true, value: wakeMode === 'missing' ? undefined : {
      async request() {
        if (wakeFixture.denied) throw new DOMException('', 'NotAllowedError');
        const lock = Object.assign(new EventTarget(), { released: false, async release() {
          this.released = true;
          this.dispatchEvent(new Event('release'));
        } });
        wakeFixture.locks.push(lock);
        return lock;
      }
    } });
    const createUrl = URL.createObjectURL.bind(URL), revokeUrl = URL.revokeObjectURL.bind(URL);
    URL.createObjectURL = blob => {
      const url = createUrl(blob);
      if (blob.type === 'video/mp4') wakeFixture.created.push({ url, type: blob.type, size: blob.size });
      return url;
    };
    URL.revokeObjectURL = url => { wakeFixture.revoked.push(url); revokeUrl(url); };
    document.addEventListener('click', event => {
      if (event.target.closest('#startPhone')) window.cameraClicked = true;
    }, true);
    navigator.mediaDevices.getUserMedia = async ({ video, audio }) => {
      if (audio) {
        audioConstraints.push({ video, audio });
        if (window.denyMicrophone) throw new DOMException('', 'NotAllowedError');
        const source = new AudioContext();
        const stream = source.createMediaStreamDestination().stream;
        const track = stream.getAudioTracks()[0], stop = track.stop.bind(track);
        track.stop = () => { stop(); void source.close().catch(() => {}); };
        audioCaptures.push(track);
        if (window.deferMicrophone) await new Promise(resolve => { window.finishMicrophone = resolve; });
        return stream;
      }
      window.constraints.push(video);
      if (window.requireCameraClick && !window.cameraClicked) throw new DOMException('', 'NotAllowedError');
      if (window.pendingGrants) await new Promise(resolve => window.pendingGrants.push(resolve));
      if (window.deferFirstCamera && constraints.length === 1) {
        await new Promise(resolve => { window.allowCamera = resolve; });
      }
      if (window.overconstrained && video.width) throw new DOMException('', 'OverconstrainedError');
      const canvas = document.createElement('canvas');
      canvas.width = 640; canvas.height = 480;
      const stream = canvas.captureStream();
      canvas.getContext('2d').fillRect(0, 0, canvas.width, canvas.height);
      const track = stream.getVideoTracks()[0];
      const settings = { facingMode: video.facingMode.ideal };
      track.getSettings = () => ({ ...settings });
      if (window.supportsFocus) {
        track.getCapabilities = () => ({ focusMode: ['manual', 'continuous'] });
        track.getConstraints = () => video;
        track.applyConstraints = async value => {
          hardwareChanges.push(value);
          throw new DOMException('', 'OverconstrainedError');
        };
      }
      if (window.supportsHardware && settings.facingMode === 'environment') {
        Object.assign(settings, { torch: false, zoom: 1 });
        track.getCapabilities = () => ({ torch: true, zoom: { min: 1, max: 3, step: 0.1 } });
        track.getConstraints = () => video;
        track.applyConstraints = async constraints => {
          hardwareChanges.push(constraints);
          if (window.rejectHardware) throw new DOMException('', 'OverconstrainedError');
          for (const advanced of constraints.advanced) Object.assign(settings, advanced);
        };
      }
      window.captures.push(track);
      return stream;
    };
    class Socket {
      static OPEN = 1;
      readyState = 1;
      constructor(url) {
        this.url = url;
        window.socket = this;
        queueMicrotask(() => this.onopen?.());
      }
      send(text) { window.wire.push(JSON.parse(text)); }
      close() { this.readyState = 3; }
      receive(message) { this.onmessage({ data: JSON.stringify(message) }); }
    }
    window.WebSocket = Socket;
    window.RTCPeerConnection = class extends EventTarget {
      connectionState = 'new';
      iceGatheringState = 'complete';
      constructor(config) { super(); this.config = config; window.peers.push(this); }
      addTrack(track) {
        return this.sender = { track, async replaceTrack(next) {
          if (next && window.rejectReplace) throw new DOMException('', 'InvalidModificationError');
          if (next && window.deferReplace) await new Promise(resolve => { window.finishReplace = resolve; });
          this.track = next;
        }, getParameters() { return { encodings: [{}] }; }, async setParameters(parameters) {
          this.parameterChanges = (this.parameterChanges || 0) + 1;
          this.parameters = parameters;
        } };
      }
      getSenders() { return [this.audio?.sender, this.sender].filter(Boolean); }
      getTransceivers() { return this.audio ? [this.audio] : []; }
      async getStats() { return new Map(typeof window.rtcStats === 'function' ? window.rtcStats(this) : window.rtcStats || []); }
      getConfiguration() { return this.config; }
      addTransceiver(kind, options) {
        if (kind !== 'audio') return {};
        return this.audio = { direction: options.direction, encodings: options.sendEncodings,
          receiver: { track: { kind } }, sender: { track: null, async replaceTrack(track) { this.track = track; } } };
      }
      createDataChannel() { return { readyState: 'connecting' }; }
      async createOffer() { return { type: 'offer', sdp: 'v=0\r\n' + candidate }; }
      async createAnswer() { return { type: 'answer', sdp: 'v=0\r\n' + candidate }; }
      async setLocalDescription(value) { this.localDescription = value; }
      async setRemoteDescription(value) { this.remoteDescription = value; }
      get currentRemoteDescription() { return this.remoteDescription; }
      close() { this.connectionState = 'closed'; }
    };
  }, { candidate, online, legacyTimeout, wakeMode });
  const pair = gzipSync(JSON.stringify({ v: 1, nonce: 'a'.repeat(48), key: Buffer.alloc(32, 1).toString('base64url'),
    endpoint: 'http://192.168.0.2/pair-phone', offer: { type: 'offer', sdp: 'v=0\r\n' + candidate } })).toString('base64url');
  await page.goto(pageOrigin + base + (blank ? '/blank' : portal ? '/portal.html#pair=' + pair : '/phone' + query));
  if (!blank) await page.waitForFunction(() => window.phoneBooth);
  return { page, requests, responses };
}

test('390x844 online phone loads every asset below the prefix with the strict CSP', async t => {
  const { page, requests, responses } = await phonePage(t, { online: true });
  await page.getByText('等待电脑连接', { exact: true }).waitFor();
  if (!responses.some(([pathname, status]) => pathname === prefix + '/api/phone-status' && status === 204)) {
    await page.waitForResponse(response => new URL(response.url()).pathname === prefix + '/api/phone-status' && response.status() === 204);
  }
  const assets = responses.filter(([pathname]) => pathname.startsWith(prefix + '/assets/'));
  assert.deepEqual(assets.map(([pathname, status]) => [pathname.slice((prefix + '/assets/').length), status]).sort(),
    onlineAssets.map(name => [name, 200]));
  assert.ok(requests.every(pathname => pathname.startsWith(prefix + '/')), requests.join('\n'));
  assert.ok(responses.every(([, status]) => status < 400), JSON.stringify(responses));
  assert.equal(await page.locator('.masthead h1').textContent(), '视频展台');
  assert.deepEqual(await page.locator('.masthead img').evaluate(image => [image.naturalWidth > 0, image.width, image.height]), [true, 44, 44]);
  assert.equal(await page.locator('.relay-shell').evaluate(node => getComputedStyle(node).maxWidth), '528px');
  assert.equal(await page.locator('.sheet').evaluate(node => getComputedStyle(node).borderRadius), '22px');
  assert.equal(await page.locator('.viewfinder .sight-marks i').count(), 4);
  assert.match(await page.locator('body').evaluate(node => getComputedStyle(node).backgroundImage), /rgb\(228, 242, 252\).*rgb\(245, 249, 252\)/);
  assert.ok(await page.evaluate(() => innerWidth === 390 && innerHeight === 844 && document.documentElement.scrollWidth <= innerWidth));
  assert.equal(await page.evaluate(() => captures.length), 0);
  assert.deepEqual(await page.evaluate(() => cspViolations), []);
  const signaling = new URL(await page.evaluate(() => socket.url));
  assert.equal(signaling.href, 'wss://videobooth.example.test/videobooth-connect/signal?room=room&role=sender&key=join');
});

test('390x844 online phone keeps the idle viewfinder legible and restores the live palette', async t => {
  const { page } = await phonePage(t, { online: true });
  const stage = page.locator('.phone-stage');
  const empty = page.locator('#phoneEmpty');
  const palette = () => stage.evaluate(node => ({
    background: getComputedStyle(node).backgroundColor,
    image: getComputedStyle(node).backgroundImage,
    shadow: getComputedStyle(node).boxShadow,
    title: getComputedStyle(node.querySelector('#phoneEmptyTitle')).color,
    description: getComputedStyle(node.querySelector('#phoneEmptyMessage')).color,
    icon: getComputedStyle(node.querySelector('.phone-camera-icon rect')).stroke,
    corners: getComputedStyle(node.querySelector('.sight-marks i')).borderTopColor
  }));
  await page.locator('#phoneConnection[data-state=waiting]').waitFor();
  await page.getByRole('button', { name: '开启摄像头' }).press('Enter');
  await page.locator('#phoneEmptyMessage').waitFor();
  const idlePalette = {
    background: 'rgb(231, 242, 250)', image: 'none', shadow: 'none', title: 'rgb(25, 60, 89)',
    description: 'rgb(67, 107, 136)', icon: 'rgb(67, 107, 136)', corners: 'rgb(105, 149, 182)'
  };
  assert.deepEqual(await palette(), idlePalette);
  await page.evaluate(() => socket.receive({ type: 'ready' }));
  await stage.and(page.locator('.has-video')).waitFor();
  assert.equal(await empty.isVisible(), false);
  const livePalette = await palette();
  assert.equal(livePalette.background, 'rgb(22, 45, 64)');
  assert.equal(livePalette.corners, 'rgba(255, 255, 255, 0.69)');
  await page.emulateMedia({ forcedColors: 'active' });
  const highContrast = await palette();
  assert.notEqual(highContrast.background, livePalette.background);
  assert.notEqual(highContrast.corners, livePalette.corners);
  await page.evaluate(() => socket.receive({ type: 'peer', present: false }));
  await empty.waitFor();
  assert.equal(await page.locator('#phoneStatus').textContent(), '电脑已断开，恢复连接后会继续展示。');
  assert.equal((await palette()).background, highContrast.background);
  await page.emulateMedia({ forcedColors: 'none' });
  assert.deepEqual(await palette(), idlePalette);
});

test('online phone distinguishes the first wait from a disconnected computer', async t => {
  const { page } = await phonePage(t, { online: true });
  const badge = page.locator('#phoneConnection');
  const status = page.locator('#phoneStatus');
  const peer = present => page.evaluate(present => socket.receive({ type: 'peer', present }), present);
  await page.locator('#phoneConnection[data-state=waiting]').waitFor();
  await peer(false);
  assert.equal(await badge.textContent(), '等待电脑连接');
  assert.equal(await badge.getAttribute('data-state'), 'waiting');
  assert.equal(await status.textContent(), '等待电脑端连接，请保持此页打开。');
  await peer(true);
  assert.equal(await badge.textContent(), '电脑已连接');
  await peer(false);
  assert.equal(await badge.textContent(), '等待电脑连接');
  assert.equal(await badge.getAttribute('data-state'), 'waiting');
  assert.equal(await status.textContent(), '电脑已断开，恢复连接后会继续展示。');
  assert.equal(await page.evaluate(() => captures.length), 0);
});

test('online phone pairs and revalidates without AbortSignal.timeout and clears completed timers', async t => {
  const { page, requests } = await phonePage(t, { online: true, legacyTimeout: true });
  const pairingCalls = () => requests.filter(pathname => pathname === prefix + '/api/phone').length;
  assert.equal(await page.evaluate(() => typeof AbortSignal.timeout), 'undefined');
  await page.locator('#phoneConnection[data-state=waiting]').waitFor({ timeout: 5000 });
  assert.equal(pairingCalls(), 1);
  await page.evaluate(async () => {
    window.previousSocket = socket;
    await socket.onclose({ code: 1006 });
  });
  assert.equal(pairingCalls(), 2);
  await page.clock.runFor(5100);
  assert.deepEqual(await page.evaluate(() => ({
    reconnected: socket !== previousSocket, aborted: phoneSignals.map(signal => signal.aborted), captures: captures.length
  })), { reconnected: true, aborted: [false, false], captures: 0 });
  await page.evaluate(() => {
    window.fetch = (_, { signal }) => new Promise((resolve, reject) => {
      window.hungPairingSignal = signal;
      signal.addEventListener('abort', () => reject(signal.reason), { once: true });
    });
    void socket.onclose({ code: 1006 });
  });
  await page.clock.runFor(5000);
  assert.equal(await page.evaluate(() => hungPairingSignal.aborted), true);
});

for (const [label, query, status, connection] of [
  ['no room', '', 200, '未连接'],
  ['no join key', '?room=room', 200, '未连接'],
  ['invalid join key', '?room=room&join=invalid', 401, '配对已失效']
]) test(`online phone shows only rescan guidance with ${label}`, async t => {
  const { page, requests } = await phonePage(t, { online: true, query, phoneStatuses: [status] });
  await page.getByText('请在电脑端视频展台点「连接手机」，扫新码连接。', { exact: true }).waitFor();
  assert.equal(await page.locator('#phoneConnection').textContent(), connection);
  assert.equal(await page.getByRole('region', { name: '手机展示' }).count(), 0);
  assert.equal(await page.getByRole('button').count(), 0);
  assert.equal(await page.evaluate(() => captures.length), 0);
  assert.equal(requests.filter(pathname => pathname === prefix + '/api/phone').length, status === 401 ? 1 : 0);
  assert.deepEqual(await page.evaluate(() => cspViolations), []);
});

test('online phone retries an unavailable room without starting the camera', async t => {
  const { page, requests } = await phonePage(t, { online: true, phoneStatuses: [503, 200] });
  await page.getByText('连接暂时不可用。请重试，或在电脑端点「刷新二维码」后扫新码。', { exact: true }).waitFor();
  assert.equal(await page.getByRole('region', { name: '手机展示' }).count(), 0);
  await page.getByRole('button', { name: '重试连接' }).press('Enter');
  await page.getByRole('button', { name: '开启摄像头' }).waitFor();
  assert.equal(await page.getByRole('button', { name: '重试连接' }).count(), 0);
  assert.equal(await page.locator('#phoneNotice').isVisible(), false);
  assert.equal(requests.filter(pathname => pathname === prefix + '/api/phone').length, 2);
  assert.equal(await page.evaluate(() => captures.length), 0);
});

async function startOnlineDisplay(page) {
  await page.getByText('等待电脑连接', { exact: true }).waitFor();
  await page.evaluate(() => socket.receive({ type: 'ready' }));
  await page.waitForFunction(() => wire.some(message => message.type === 'offer'));
  await page.evaluate(() => {
    peers[0].connectionState = 'connected';
    peers[0].onconnectionstatechange();
  });
  await page.getByText('白板展示中 · 仅画面静音', { exact: true }).waitFor();
}

const keepAwakeHint = '轻点屏幕任意位置，保持常亮不黑屏';
test('the native screen lock is retained while the phone reconnects and released on stop', async t => {
  const { page } = await phonePage(t, { online: true });
  await startOnlineDisplay(page);
  await page.locator('#phoneVideo').tap();
  assert.deepEqual(await page.evaluate(() => [wakeFixture.locks.length, wakeFixture.created.length]), [1, 0]);
  await page.evaluate(() => socket.onclose({ code: 1006 }));
  assert.equal(await page.evaluate(() => wakeFixture.locks[0].released), false);
  await page.getByRole('button', { name: '停止展示' }).press('Enter');
  assert.equal(await page.evaluate(() => wakeFixture.locks[0].released), true);
});

for (const wakeMode of ['missing', 'denied']) test('one tap starts the silent MP4 under the phone CSP (' + wakeMode + ')', async t => {
  const { page } = await phonePage(t, { online: true, wakeMode, narrow: true });
  await startOnlineDisplay(page);
  await page.getByText(keepAwakeHint, { exact: true }).waitFor();
  assert.equal(await page.evaluate(() => wakeFixture.created.length), 0);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page.locator('#phoneVideo').tap();
  await page.waitForFunction(() => {
    const video = document.querySelector('.phone-wake-video');
    return video?.currentTime > 0 && !document.getElementById('phoneStatus').textContent;
  });
  assert.deepEqual(await page.evaluate(() => {
    const video = document.querySelector('.phone-wake-video');
    return [wakeFixture.created.length, wakeFixture.created[0].size, video.currentSrc.startsWith('blob:'),
      video.muted, video.loop, video.playsInline, video.getAttribute('aria-hidden'), cspViolations];
  }), [1, 1636, true, false, true, true, 'true', []]);
  await page.evaluate(() => socket.onclose({ code: 1006 }));
  assert.equal(await page.evaluate(() => wakeFixture.revoked.length), 0);
  if (wakeMode === 'denied') {
    await page.evaluate(() => { wakeFixture.denied = false; });
    await page.locator('#phoneConnection').tap();
    await page.waitForFunction(() => wakeFixture.locks.length === 1 && wakeFixture.revoked.length === 1);
  }
  await page.evaluate(() => {
    Object.defineProperty(document, 'hidden', { value: true, configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
  });
  assert.equal(await page.locator('.phone-wake-video').count(), 0);
  assert.deepEqual(await page.evaluate(() => [
    wakeFixture.locks.every(lock => lock.released),
    wakeFixture.revoked[0] === wakeFixture.created[0].url
  ]), [true, true]);
});

test('a blocked foreground replay asks for another tap', async t => {
  const { page } = await phonePage(t, { online: true, wakeMode: 'missing' });
  await startOnlineDisplay(page);
  await page.locator('#phoneVideo').tap();
  await page.waitForFunction(() => document.querySelector('.phone-wake-video')?.currentTime > 0);

  await page.evaluate(() => {
    Object.defineProperty(document, 'hidden', { value: true, configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
  });
  assert.equal(await page.locator('.phone-wake-video').count(), 0);
  assert.equal(await page.evaluate(() => wakeFixture.revoked[0] === wakeFixture.created[0].url), true);

  await page.evaluate(() => {
    wakeFixture.blockNextPlay = true;
    delete document.hidden;
    document.dispatchEvent(new Event('visibilitychange'));
    socket.receive({ type: 'pong' });
  });
  await page.waitForFunction(() => wakeFixture.revoked.length === 2);
  assert.equal(await page.locator('.phone-wake-video').count(), 0);
  assert.equal(await page.evaluate(() => wakeFixture.revoked[1] === wakeFixture.created[1].url), true);
  await page.waitForFunction(() => wire.filter(message => message.type === 'offer').length === 2);
  await page.evaluate(() => {
    const peer = peers.at(-1);
    peer.connectionState = 'connected';
    peer.onconnectionstatechange();
  });
  assert.equal(await page.locator('#phoneStatus').textContent(), keepAwakeHint);

  await page.locator('#phoneVideo').tap();
  await page.waitForFunction(() => {
    const video = document.querySelector('.phone-wake-video');
    return video?.currentTime > 0 && video.currentSrc === wakeFixture.created[2]?.url && !document.getElementById('phoneStatus').textContent;
  });
});

for (const weChat of [false, true]) test('blocked screen protection reports a browser-specific hint (' + weChat + ')', async t => {
  const { page } = await phonePage(t, { online: true, wakeMode: 'blocked', userAgent: weChat ? 'Android MicroMessenger' : undefined });
  await startOnlineDisplay(page);
  await page.getByText(keepAwakeHint, { exact: true }).waitFor();
  await page.locator('#phoneVideo').tap();
  await page.getByText(weChat ? /用浏览器打开以保持屏幕常亮/ : /关闭省电模式或调长手机自动息屏时间/).waitFor();
  assert.equal(await page.locator('.phone-wake-video').count(), 0);
  assert.deepEqual(await page.evaluate(() => [wakeFixture.created.length, wakeFixture.revoked.length]), [1, 1]);
});

test('first online ready requests the rear camera once and displays after permission is granted', async t => {
  const { page, requests } = await phonePage(t, { online: true });
  await page.locator('#phoneConnection[data-state=waiting]').waitFor();
  await page.evaluate(() => {
    window.deferFirstCamera = true;
    socket.receive({ type: 'peer', present: true });
  });
  assert.equal(await page.evaluate(() => constraints.length), 0);
  await page.evaluate(() => {
    socket.receive({ type: 'ready' });
    socket.receive({ type: 'ready' });
  });
  await page.waitForFunction(() => window.allowCamera);
  assert.deepEqual(await page.evaluate(() => [constraints.map(item => item.facingMode.ideal), captures.length]), [['environment'], 0]);
  await page.clock.runFor(2600);
  await page.getByRole('button', { name: '开启摄像头' }).waitFor();
  await page.evaluate(() => allowCamera());
  await page.waitForFunction(() => wire.some(message => message.type === 'offer'));
  assert.deepEqual(await page.evaluate(() => [constraints.length, captures.length, phoneBooth.diagnostics().facing]), [1, 1, 'environment']);
  assert.deepEqual(await page.evaluate(() => [constraints[0], captures[0].contentHint]),
    [{ facingMode: { ideal: 'environment' }, width: { ideal: 1920 }, height: { ideal: 1080 }, frameRate: { min: 24, ideal: 30, max: 30 } }, '']);
  await page.clock.runFor(61000);
  assert.ok(!requests.some(path => path.includes('preparation') || path.includes('certificate')));
});

test('direct, TCP relay and unknown routes keep adaptive video buffering', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const results = await page.evaluate(async () => {
    const { MediaPeer, tuneVideoReceiver } = await import('/videobooth-connect/assets/shared.js');
    const receivers = [{}, { online: true }, { relayUrl: 'https://relay.example' }, { iceTransportPolicy: 'relay' }].map(config => {
      const receiver = { track: { kind: 'video' }, jitterBufferTarget: null, playoutDelayHint: null };
      const peer = new MediaPeer(config, {}, {}).make('test');
      peer.ontrack({ receiver, track: receiver.track, streams: [] });
      return [receiver.jitterBufferTarget, receiver.playoutDelayHint];
    });
    const receiver = { track: { kind: 'video' }, jitterBufferTarget: 180, playoutDelayHint: .18 };
    const routed = [{ route: 'relay', relayProtocol: 'tcp' },
      { route: 'relay' }, { route: 'direct' }].map(stats => {
      tuneVideoReceiver(receiver, stats);
      return [receiver.jitterBufferTarget, receiver.playoutDelayHint];
    });
    return { receivers, routed };
  });
  assert.deepEqual(results, { receivers: [[null, null], [null, null], [null, null], [null, null]],
    routed: [[null, null], [null, null], [null, null]] });
});

test('online sender follows the selected ICE pair and applies the same profile to replacement tracks', async t => {
  const { page } = await phonePage(t, { online: true });
  await startOnlineDisplay(page);
  await page.evaluate(() => {
    const { id } = wire.find(message => message.type === 'offer').payload;
    socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
  });
  await page.waitForFunction(() => peers.at(-1).remoteDescription);
  const profile = () => page.evaluate(() => peers.at(-1).sender.parameters);
  const initial = await profile();
  const relayCap = initial.encodings[0].maxBitrate;
  assert.equal(relayCap, 2800000);
  assert.equal(initial.degradationPreference, 'balanced');
  assert.equal(initial.encodings[0].maxFramerate, 30);
  const route = async (local, remote, expected) => {
    await page.evaluate(({ local, remote }) => {
      window.rtcStats = [
        ['transport', { type: 'transport', selectedCandidatePairId: 'selected' }],
        ['other', { type: 'candidate-pair', localCandidateId: 'host', remoteCandidateId: 'host', nominated: true, state: 'succeeded' }],
        ['host', { candidateType: 'host' }],
        ['selected', { type: 'candidate-pair', localCandidateId: 'local', remoteCandidateId: 'remote' }],
        ['local', { candidateType: local }], ['remote', { candidateType: remote }]
      ];
    }, { local, remote });
    await page.clock.runFor(3100);
    await page.waitForFunction(value => peers.at(-1).sender.parameters.encodings[0].maxBitrate === value, expected);
  };
  await route('host', 'host', 8000000);
  assert.equal((await profile()).degradationPreference, 'balanced');
  await route('srflx', 'prflx', 5000000);
  assert.equal((await profile()).degradationPreference, 'balanced');
  await route('host', 'relay', relayCap);
  const changes = await page.evaluate(() => peers.at(-1).sender.parameterChanges);
  await page.clock.runFor(6500);
  await page.locator('#frontCamera').click();
  await page.waitForFunction(() => phoneBooth.diagnostics().facing === 'user');
  assert.deepEqual(await profile(), initial);
  assert.equal(await page.evaluate(() => captures.at(-1).contentHint), '');
  assert.equal(await page.evaluate(() => peers.at(-1).sender.parameterChanges), changes);
});

test('a browser rejecting one optional sender parameter keeps the other option and the bitrate cap', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const values = await page.evaluate(async () => {
    const { tuneVideoSender } = await import('/videobooth-connect/assets/shared.js');
    return Promise.all([['degradationPreference'], ['maxFramerate'], ['degradationPreference', 'maxFramerate']].map(async rejected => {
      const track = { kind: 'video', contentHint: 'detail' };
      const sender = { track, getParameters: () => ({ encodings: [{}] }),
        async setParameters(parameters) {
          if (rejected.some(name => name in parameters || name in parameters.encodings[0])) throw new DOMException('', 'InvalidModificationError');
          this.parameters = parameters;
        } };
      await tuneVideoSender(sender, 2500000);
      const { degradationPreference, encodings: [{ maxBitrate, maxFramerate }] } = sender.parameters;
      return [track.contentHint, maxBitrate, degradationPreference ?? null, maxFramerate ?? null];
    }));
  });
  assert.deepEqual(values, [['', 2500000, null, 30], ['', 2500000, 'balanced', null], ['', 2500000, null, null]]);
});

test('ICE signalling drops only prohibited host candidates, including those already in SDP', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const result = await page.evaluate(async () => {
    const { filterIceDescription, MediaPeer } = await import('/videobooth-connect/assets/shared.js');
    const candidates = [
      ['198.18.2.1', 'host'], ['198.19.2.1', 'host'], ['169.254.0.7', 'host'], ['192.168.0.2', 'host'],
      ['198.18.2.1', 'srflx'], ['169.254.0.7', 'relay'], ['1c0a.local', 'host'], ['fd00::abcd', 'host']
    ].map(([address, type], index) => `candidate:${index} 1 udp 100 ${address} 12345 typ ${type}`);
    const sent = [];
    const peer = new MediaPeer({}, { send(type, payload) { sent.push(Number(payload.candidate.candidate.split(':')[1].split(' ')[0])); } }, {}).make('one');
    for (const candidate of candidates) peer.onicecandidate({ candidate: { candidate } });
    const description = filterIceDescription({ type: 'offer', sdp: 'v=0\r\n' + candidates.map(line => 'a=' + line).join('\r\n') + '\r\n' });
    return { sent, inSdp: [...description.sdp.matchAll(/a=candidate:(\d+)/g)].map(match => Number(match[1])), type: description.type };
  });
  assert.deepEqual(result, { sent: [3, 4, 5, 6, 7], inSdp: [3, 4, 5, 6, 7], type: 'offer' });
});

test('video diagnostics derive selected transport, H.264 profile, frame size and loss without addresses', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const result = await page.evaluate(async () => {
    const { videoStats } = await import('/videobooth-connect/assets/shared.js');
    const report = new Map(Object.entries({
      v: { id: 'v', type: 'inbound-rtp', kind: 'video', codecId: 'h264', transportId: 'transport', frameWidth: 1920, frameHeight: 1080,
        freezeCount: 3, totalFreezesDuration: .4, jitterBufferDelay: 1.5, jitterBufferEmittedCount: 30, framesDropped: 4, packetsLost: 5, nackCount: 6, pliCount: 2 },
      s: { id: 's', type: 'outbound-rtp', kind: 'video', codecId: 'h264', transportId: 'transport', remoteId: 'remoteMedia',
        frameWidth: 1280, frameHeight: 720, qualityLimitationReason: 'bandwidth' },
      h264: { mimeType: 'video/H264', sdpFmtpLine: 'packetization-mode=1; profile-level-id=42e01f;level-asymmetry-allowed=1' },
      transport: { type: 'transport', selectedCandidatePairId: 'ab' }, ab: { localCandidateId: 'a', remoteCandidateId: 'b' },
      a: { candidateType: 'relay', relayProtocol: 'tcp', address: '198.51.100.2' }, b: { candidateType: 'host', address: '192.168.0.2' },
      remoteMedia: { type: 'remote-inbound-rtp', packetsLost: 9 }
    }));
    const peer = { getStats: async () => report };
    const incoming = await videoStats(peer), outgoing = await videoStats(peer, true);
    report.set('h264', { mimeType: 'video/H264', payloadType: 102 });
    peer.remoteDescription = { type: 'answer', sdp: 'a=fmtp:102 packetization-mode=1;profile-level-id=640C28\r\n' };
    return [incoming, outgoing, (await videoStats(peer)).h264ProfileLevelId];
  });
  const [incoming, outgoing, answerProfile] = result;
  assert.deepEqual([incoming.route, incoming.relayProtocol, incoming.h264ProfileLevelId, incoming.frameWidth, incoming.frameHeight], ['relay', 'tcp', '42e01f', 1920, 1080]);
  assert.deepEqual([incoming.framesDropped, incoming.freezeCount, incoming.totalFreezesDuration, incoming.jitterBufferDelayMs,
    incoming.packetsLost, incoming.nackCount, incoming.pliCount], [4, 3, .4, 50, 5, 6, 2]);
  assert.deepEqual([outgoing.frameWidth, outgoing.frameHeight, outgoing.packetsLost, outgoing.qualityLimitationReason], [1280, 720, 9, 'bandwidth']);
  assert.equal(answerProfile, '640c28');
  assert.doesNotMatch(JSON.stringify(result), /192\.168\.|198\.51\./);
});

test('codec preferences put constrained baseline H.264 first and keep RTX and FEC', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const codecs = await page.evaluate(async () => {
    const { preferVideoCodecs } = await import('/videobooth-connect/assets/shared.js');
    const list = [
      { mimeType: 'video/VP8' }, { mimeType: 'video/rtx', sdpFmtpLine: 'apt=101' },
      { mimeType: 'video/H264', sdpFmtpLine: 'packetization-mode=0' }, { mimeType: 'video/AV1' },
      { mimeType: 'video/VP9' }, { mimeType: 'video/H264', sdpFmtpLine: 'profile-level-id=42001f; packetization-mode=1' },
      { mimeType: 'video/H264', sdpFmtpLine: 'packetization-mode=1;PROFILE-LEVEL-ID=42E01F' },
      { mimeType: 'video/H264', sdpFmtpLine: 'profile-level-id=64001f;packetization-mode=1' },
      { mimeType: 'video/H264', sdpFmtpLine: 'profile-level-id=42e01f' },
      { mimeType: 'video/red' }, { mimeType: 'video/ulpfec' }
    ];
    Object.defineProperty(RTCRtpReceiver, 'getCapabilities', { configurable: true, value: () => ({ codecs: list }) });
    const video = { receiver: { track: { kind: 'video' } } };
    let ordered;
    preferVideoCodecs({ ...video, setCodecPreferences(value) { ordered = value.map(codec => list.indexOf(codec)); } });
    preferVideoCodecs({ ...video, setCodecPreferences() { throw new DOMException('', 'InvalidModificationError'); } });
    return ordered;
  });
  assert.deepEqual(codecs, [6, 5, 7, 2, 8, 4, 0, 1, 3, 9, 10]);
});

test('a continuous-focus failure leaves the 1080p camera usable', async t => {
  const { page } = await phonePage(t, { online: true });
  await page.evaluate(() => { window.supportsFocus = true; });
  await startOnlineDisplay(page);
  assert.deepEqual(await page.evaluate(() => hardwareChanges.map(value => [value.width.ideal, value.advanced])),
    [[1920, [{ focusMode: 'continuous' }]]]);
});

test('an unsupported frame-rate floor falls back without losing the camera direction', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const attempts = await page.evaluate(async () => {
    window.overconstrained = true;
    const { capturePhoneCamera, stopTracks } = await import('/videobooth-connect/assets/shared.js');
    const stream = await capturePhoneCamera('environment', null, () => true);
    stopTracks(stream);
    return constraints.map(video => [video.width?.ideal ?? null, video.height?.ideal ?? null,
      video.frameRate?.min ?? null, video.frameRate?.ideal ?? null, video.frameRate?.max ?? null, video.facingMode.ideal]);
  });
  assert.deepEqual(attempts, [
    [1920, 1080, 24, 30, 30, 'environment'], [1920, 1080, null, 30, 30, 'environment'],
    [1280, 720, 24, 30, 30, 'environment'], [1280, 720, null, 30, 30, 'environment'],
    [null, null, null, null, null, 'environment']
  ]);
});

test('the sender only augments existing main video fmtp in the remote answer', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const input = [
    'v=0', 'm=audio 9 UDP/TLS/RTP/SAVPF 96', 'a=rtpmap:96 opus/48000/2', 'a=fmtp:96 stereo=1',
    'm=video 9 UDP/TLS/RTP/SAVPF 96 97 98 99 100 101 102 103 104 105', 'a=rtpmap:96 H264/90000',
    'a=fmtp:96 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f',
    'a=rtpmap:97 rtx/90000', 'a=fmtp:97 apt=96', 'a=rtpmap:98 red/90000', 'a=fmtp:98 96/99',
    'a=rtpmap:99 ulpfec/90000', 'a=rtpmap:100 flexfec-03/90000', 'a=fmtp:100 repair-window=10000000',
    'a=rtpmap:101 VP8/90000', 'a=rtpmap:102 VP9/90000', 'a=fmtp:102 profile-id=0',
    'a=rtpmap:103 H264/90000', 'a=fmtp:103 profile-level-id=42001f; x-google-start-bitrate=1700',
    'a=rtpmap:104 AV1/90000', 'a=fmtp:104 profile=0; x-google-min-bitrate=200',
    'a=rtpmap:105 H265/90000', 'a=fmtp:105 profile-id=1',
    'a=rtcp-fb:96 nack pli', 'a=ssrc-group:FID 12345 67890', ''
  ].join('\r\n');
  const descriptions = await page.evaluate(async input => {
    const { MediaPeer } = await import('/videobooth-connect/assets/shared.js');
    const peer = new MediaPeer({ online: true }, { send() { return true; } }, {});
    const stream = document.createElement('canvas').captureStream();
    await peer.offer(stream);
    const answer = { type: 'answer', sdp: input };
    await peer.acceptAnswer({ id: peer.id, description: answer });
    const descriptions = [peer.peer.remoteDescription.sdp, answer.sdp, peer.peer.localDescription.sdp];
    peer.close();
    stream.getTracks().forEach(track => track.stop());
    return descriptions;
  }, input);
  const hints = 'x-google-start-bitrate=1500;x-google-min-bitrate=300';
  const expected = input.replace('profile-level-id=42e01f', `profile-level-id=42e01f;${hints}`)
    .replace('a=fmtp:102 profile-id=0', `a=fmtp:102 profile-id=0;${hints}`)
    .replace('x-google-start-bitrate=1700', 'x-google-start-bitrate=1700;x-google-min-bitrate=300')
    .replace('x-google-min-bitrate=200', 'x-google-min-bitrate=200;x-google-start-bitrate=1500');
  assert.deepEqual(descriptions.slice(0, 2), [expected, input]);
  assert.doesNotMatch(descriptions[2], /x-google-(?:start|min)-bitrate/);
});

test('LAN uses only a start hint, online adds a minimum and TCP-only TURN keeps native startup', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const { results, statsReads } = await page.evaluate(async () => {
    const { MediaPeer } = await import('/videobooth-connect/assets/shared.js');
    const configs = [
      {},
      { online: true },
      { online: true, iceServers: [{ urls: ['stun:relay.test', 'turn:relay.test?transport=tcp'] }], iceTransportPolicy: 'relay' },
      { online: true, iceServers: [{ urls: 'turns:relay.test' }] },
      { online: true, iceServers: [{ urls: ['turn:relay.test?transport=udp', 'turn:relay.test?transport=tcp'] }] }
    ];
    const sdp = 'v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 102\r\na=rtpmap:102 H264/90000\r\na=fmtp:102 packetization-mode=1;profile-level-id=42001f\r\n';
    const results = [], statsReads = [];
    const stream = document.createElement('canvas').captureStream();
    for (const [index, config] of [...configs, configs.at(-1)].entries()) {
      const peer = new MediaPeer(config, { send() { return true; } }, {});
      await peer.offer(stream);
      let reads = 0;
      const nativeStats = peer.peer.getStats.bind(peer.peer);
      peer.peer.getStats = () => { reads++; return nativeStats(); };
      const answer = { id: peer.id, description: { type: 'answer', sdp } };
      await peer.acceptAnswer(answer);
      statsReads.push(reads);
      if (index === configs.length) {
        window.rtcStats = [
          ['transport', { type: 'transport', selectedCandidatePairId: 'pair' }],
          ['pair', { type: 'candidate-pair', localCandidateId: 'local', remoteCandidateId: 'remote' }],
          ['local', { type: 'local-candidate', candidateType: 'relay', relayProtocol: 'tcp' }],
          ['remote', { type: 'remote-candidate', candidateType: 'host' }]
        ];
        await peer.acceptAnswer(answer);
        statsReads.push(reads);
      }
      const { degradationPreference, encodings } = peer.peer.sender.parameters;
      const hint = peer.peer.remoteDescription.sdp.match(/x-google-start-bitrate=(\d+)/)?.[1] ?? null;
      const floor = peer.peer.remoteDescription.sdp.match(/x-google-min-bitrate=(\d+)/)?.[1] ?? null;
      results.push([hint, floor, degradationPreference, encodings[0].maxBitrate]);
      peer.close();
    }
    stream.getTracks().forEach(track => track.stop());
    return { results, statsReads };
  });
  assert.deepEqual(results, [
    ['2500', null, 'balanced', 8000000], ['1500', '300', 'balanced', 2800000], [null, null, 'balanced', 2800000],
    [null, null, 'balanced', 2800000], ['1500', '300', 'balanced', 2800000], [null, null, 'balanced', 2800000]
  ]);
  assert.deepEqual(statsReads, [0, 0, 0, 0, 0, 0, 1]);
});

test('a rejected remote answer with a startup hint is retried unchanged', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  const sdp = 'v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 102\r\na=rtpmap:102 H264/90000\r\na=fmtp:102 profile-level-id=42e01f\r\n';
  const results = await page.evaluate(async sdp => {
    const { MediaPeer } = await import('/videobooth-connect/assets/shared.js');
    const peer = new MediaPeer({ online: true }, { send() { return true; } }, {});
    const stream = document.createElement('canvas').captureStream();
    await peer.offer(stream);
    const native = peer.peer.setRemoteDescription.bind(peer.peer), attempted = [];
    peer.peer.setRemoteDescription = async description => {
      attempted.push(description.sdp);
      if (description.sdp.includes('x-google-start-bitrate')) throw new DOMException('', 'OperationError');
      await native(description);
    };
    await peer.acceptAnswer({ id: peer.id, description: { type: 'answer', sdp } });
    const result = [attempted, peer.peer.remoteDescription.sdp];
    peer.close();
    stream.getTracks().forEach(track => track.stop());
    return result;
  }, sdp);
  assert.deepEqual(results, [[sdp.replace('42e01f', '42e01f;x-google-start-bitrate=1500;x-google-min-bitrate=300'), sdp], sdp]);
});

test('Signal probes for fresh traffic, replaces a half-open socket, and ignores the retired socket', async t => {
  const { page } = await phonePage(t, { online: true, blank: true });
  assert.deepEqual(await page.evaluate(async () => {
    const { Signal } = await import('/videobooth-connect/assets/shared.js');
    window.events = [];
    window.link = new Signal({ signalUrl: 'wss://videobooth.example.test/videobooth-connect/signal', room: 'room', key: 'join' }, 'sender', {
      open() { events.push('open'); },
      lost() { events.push('lost'); },
      message(value) { events.push(value.type); }
    });
    const first = link.probe();
    const shared = link.probe() === first;
    socket.receive({ type: 'pong' });
    const pong = await first;
    const second = link.probe();
    socket.receive({ type: 'ready' });
    return [shared, pong, await second, link.lastReceivedAt > 0];
  }), [true, true, true, true]);
  await page.evaluate(() => { window.oldSocket = socket; window.timedProbe = link.probe(); });
  await page.clock.runFor(1200);
  assert.equal(await page.evaluate(() => socket === oldSocket), true);
  await page.clock.runFor(400);
  assert.deepEqual(await page.evaluate(async () => {
    oldSocket.receive({ type: 'late-ready' });
    await oldSocket.onclose({ code: 4001 });
    return [await timedProbe, oldSocket.readyState, socket !== oldSocket, events, wire.filter(x => x.type === 'ping').length];
  }), [false, 3, true, ['open', 'ready', 'lost', 'open'], 3]);
  await page.evaluate(() => { window.stoppedProbe = link.probe(); link.stop(); });
  await page.clock.runFor(1800);
  assert.deepEqual(await page.evaluate(async () => [await stoppedProbe, events.length, link.connected]), [false, 4, false]);
});

for (const endedFirst of [false, true]) test(`foreground waits for one healthy signal and one camera open (ended first: ${endedFirst})`, async t => {
  const { page } = await phonePage(t, { online: true });
  await page.evaluate(() => {
    window.wakeRequests = 0;
    Object.defineProperty(navigator, 'wakeLock', { value: { async request() {
      ++wakeRequests;
      return Object.assign(new EventTarget(), { released: false, async release() { this.released = true; } });
    } } });
  });
  await startOnlineDisplay(page);
  await page.evaluate(endedFirst => {
    if (endedFirst) {
      captures[0].stop();
      captures[0].dispatchEvent(new Event('ended'));
    }
    Object.defineProperty(document, 'hidden', { value: true, configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
  }, endedFirst);
  assert.deepEqual(await page.evaluate(() => [captures[0].readyState, phoneBooth.diagnostics().wanted]), ['ended', true]);
  await page.clock.runFor(5000);
  await page.evaluate(() => {
    window.sleepingSocket = socket;
    delete document.hidden;
    document.dispatchEvent(new Event('visibilitychange'));
  });
  assert.deepEqual(await page.evaluate(() => [wire.at(-1).type, wakeRequests, constraints.length]), ['ping', 2, 1]);
  if (!endedFirst) {
    await page.evaluate(() => socket.receive({ type: 'pong' }));
    await page.clock.runFor(150);
    assert.equal(await page.evaluate(() => constraints.length), 1);
    await page.clock.runFor(200);
    assert.equal(await page.evaluate(() => socket === sleepingSocket), true);
  } else {
    await page.clock.runFor(1200);
    assert.deepEqual(await page.evaluate(() => [socket === sleepingSocket, constraints.length]), [true, 1]);
    await page.clock.runFor(400);
    assert.deepEqual(await page.evaluate(() => [socket === sleepingSocket, constraints.length]), [false, 1]);
    await page.evaluate(() => {
      sleepingSocket.receive({ type: 'ready' });
      socket.receive({ type: 'ready' });
      socket.receive({ type: 'ready' });
    });
  }
  await page.waitForFunction(() => wire.filter(value => value.type === 'offer').length === 2);
  assert.deepEqual(await page.evaluate(() => [constraints.length, captures.map(track => track.readyState)]), [2, ['ended', 'live']]);
});

test('a permission request still pending after unlock does not race the new camera', async t => {
  const { page } = await phonePage(t, { online: true });
  await page.locator('#phoneConnection[data-state=waiting]').waitFor();
  await page.evaluate(() => { window.deferFirstCamera = true; socket.receive({ type: 'ready' }); });
  await page.waitForFunction(() => window.allowCamera);
  await page.evaluate(() => {
    const hide = () => Object.defineProperty(document, 'hidden', { value: true, configurable: true });
    hide();
    document.dispatchEvent(new Event('visibilitychange'));
    delete document.hidden;
    document.dispatchEvent(new Event('visibilitychange'));
    socket.receive({ type: 'pong' });
  });
  await page.clock.runFor(400);
  assert.equal(await page.evaluate(() => constraints.length), 1);
  await page.evaluate(() => allowCamera());
  await page.waitForFunction(() => wire.some(message => message.type === 'offer'));
  assert.deepEqual(await page.evaluate(() => [constraints.length, captures.map(track => track.readyState)]), [2, ['ended', 'live']]);
});

test('low source FPS needs three non-bandwidth samples and recovers at most twice with a minute between opens', async t => {
  const { page } = await phonePage(t, { online: true });
  await startOnlineDisplay(page);
  await page.evaluate(() => {
    const { id } = wire.find(message => message.type === 'offer').payload;
    socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
    window.setCameraStats = (sourceFps, reason) => {
      window.rtcStats = [
        ['video', { id: 'video', type: 'outbound-rtp', kind: 'video', mediaSourceId: 'source',
          framesPerSecond: 14, qualityLimitationReason: reason }],
        ['source', { type: 'media-source', kind: 'video', framesPerSecond: sourceFps }]
      ];
    };
  });
  await page.waitForFunction(() => peers[0].remoteDescription);
  const advance = async (fps, reason, ms, opens) => {
    await page.evaluate(([fps, reason]) => setCameraStats(fps, reason), [fps, reason]);
    await page.clock.runFor(ms);
    assert.equal(await page.evaluate(() => constraints.length), opens);
  };
  await advance(16, 'bandwidth', 12000, 1);
  await advance(null, null, 12000, 1);
  await advance(29, 'none', 12000, 1);
  await advance(16, 'none', 6000, 1);
  await advance(29, 'none', 3000, 1);
  await advance(16, null, 6000, 1);
  await advance(16, null, 3000, 2);
  await page.waitForFunction(() => !phoneBooth.diagnostics().busy);
  await advance(16, 'none', 54000, 2);
  await advance(16, 'none', 9000, 3);
  await advance(16, 'none', 66000, 3);
  assert.deepEqual(await page.evaluate(() => [peers.length, peers[0].sender.track === captures.at(-1),
    captures.map(track => track.readyState), wire.filter(message => message.payload?.stage === 'switching').length]),
  [1, true, ['ended', 'ended', 'live'], 0]);
});

test('relay bandwidth recovery waits for light, tolerates missing estimates, and bounds recovery on weak links', async t => {
  const { page } = await phonePage(t, { blank: true, online: true });
  const result = await page.evaluate(async () => {
    const { RelayBandwidthRecovery } = await import('/videobooth-connect/assets/shared.js');
    function trace() {
      const watchdog = new RelayBandwidthRecovery();
      let at = 0, bytes = 0, sent = 0, lost = 0, retransmitted = 0;
      const step = ({ bps = 120000, avail = 30000, width = 586, mode = 'bandwidth', loss = 0, retx = 0,
        sourceFps = 30, relayProtocol = 'udp' } = {}) => {
        at += 1250; bytes += bps * 1.25 / 8; sent += 30; lost += loss; retransmitted += retx;
        return watchdog.sample({ route: 'relay', relayProtocol, sourceFps, streamId: 'video', timestamp: at,
          bytes, packetsSent: sent, packetsLost: lost, retransmittedPacketsSent: retransmitted, remoteTimestamp: at,
          availableOutgoingBitrate: avail, frameWidth: width, frameHeight: Math.round(width * 9 / 16), qualityLimitationReason: mode }, at);
      };
      return { watchdog, step, times: (count, values) => Array.from({ length: count }, () => step(values)),
        untilRecovery(count) { for (let n = 0; n < count; n++) if (step()) return 1; return 0; } };
    }
    const dark = trace();
    const darkBase = { bps: 2400, width: 1920, mode: 'none' };
    const darkTriggers = [dark.step({ ...darkBase, avail: 1600000 }), ...dark.times(3, { ...darkBase, avail: 1600000 }), ...dark.times(7, darkBase)];
    const lit = dark.times(2);
    const fallback = trace();
    const noBandwidthEstimate = { avail: null, sourceFps: null };
    const generic = fallback.times(4, noBandwidthEstimate);
    const weak = trace(), retransmitted = trace(), lowCamera = trace(), tcp = trace();
    const blocked = [...weak.times(6, { loss: 2 }), ...retransmitted.times(6, { retx: 2 }),
      ...lowCamera.times(6, { sourceFps: 15 }), ...tcp.times(6, { relayProtocol: 'tcp' })];
    const faded = trace();
    faded.times(4); faded.watchdog.interrupt();
    const badAfterRestart = [...faded.times(3, { loss: 2 }), ...faded.times(30)];
    const bounded = trace();
    const healthy = { bps: 1800000, avail: 2100000, width: 1920, mode: 'none' };
    const almostHealthy = { ...healthy, width: 1280 };
    const cooling = trace();
    cooling.untilRecovery(4);
    cooling.watchdog.interrupt();
    cooling.times(7, healthy);
    const duringCooldown = cooling.times(15).filter(Boolean).length;
    const afterCooldown = cooling.untilRecovery(4);
    const cycles = [];
    for (let n = 0; n < 3; n++) {
      cycles.push(bounded.untilRecovery(5));
      bounded.watchdog.interrupt();
      cycles.push(bounded.times(25, almostHealthy).filter(Boolean).length);
    }
    const capped = bounded.times(6).filter(Boolean).length;
    bounded.times(26, healthy);
    const renewed = bounded.untilRecovery(5);
    return { darkTriggers: darkTriggers.filter(Boolean).length, lit, generic, blocked: blocked.filter(Boolean).length,
      weakFused: faded.watchdog.fused, badAfterRestart: badAfterRestart.filter(Boolean).length,
      duringCooldown, afterCooldown, cycles, capped, renewed, total: bounded.watchdog.recoveries };
  });
  assert.deepEqual(result, { darkTriggers: 0, lit: [false, true], generic: [false, false, false, true], blocked: 0,
    weakFused: true, badAfterRestart: 0, duringCooldown: 0, afterCooldown: 1,
    cycles: [1, 0, 1, 0, 1, 0], capped: 0, renewed: 1, total: 4 });
});

async function startConstrainedRelay(page, beforeRecovery) {
  await page.evaluate(phoneAudio => {
    window.originalSocket = socket;
    window.rtcStats = () => {
      const now = performance.now();
      return [
        ['video', { id: 'video', type: 'outbound-rtp', kind: 'video', timestamp: now, remoteId: 'remote-video',
          mediaSourceId: 'source', transportId: 'transport', frameWidth: 586, frameHeight: 330, bytesSent: Math.floor(now * 40),
          framesPerSecond: 30, packetsSent: Math.floor(now / 10), retransmittedPacketsSent: 0, qualityLimitationReason: 'bandwidth' }],
        ['remote-video', { id: 'remote-video', timestamp: now, type: 'remote-inbound-rtp', packetsLost: 0 }],
        ['source', { type: 'media-source', kind: 'video', framesPerSecond: window.relayCameraFps ?? 30 }],
        ['transport', { type: 'transport', selectedCandidatePairId: 'pair' }],
        ['pair', { type: 'candidate-pair', localCandidateId: 'local', remoteCandidateId: 'remote', availableOutgoingBitrate: 30000 }],
        ['local', { candidateType: 'relay', relayProtocol: 'udp' }], ['remote', { candidateType: 'relay' }]
      ];
    };
    socket.receive({ type: 'ready', payload: { frameAck: true, softRecovery: true, phoneAudio } });
  }, !!beforeRecovery);
  await page.waitForFunction(() => wire.some(message => message.type === 'offer'));
  await page.evaluate(() => {
    const { id } = wire.find(message => message.type === 'offer').payload;
    socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
    peers[0].connectionState = 'connected'; peers[0].onconnectionstatechange();
    socket.receive({ type: 'state', payload: { stage: 'frame-received', id } });
  });
  if (beforeRecovery) await beforeRecovery();
  await page.clock.runFor(5200);
  await page.waitForFunction(() => wire.some(message => message.type === 'offer' && message.payload.recovery === true));
}

test('phone mic toggle preserves video, wake lock and the active track across a relay handoff', async t => {
  const { page } = await phonePage(t, { online: true });
  const mic = page.getByRole('button', { name: '手机收音', exact: true });
  await startConstrainedRelay(page, async () => {
    await page.getByText('白板展示中 · 仅画面静音').waitFor();
    assert.deepEqual(await page.evaluate(() => [constraints.length, audioConstraints.length, peers[0].audio.sender.track]), [1, 0, null]);
    await mic.press('Enter');
    await page.getByText('白板展示中 · 手机收音中（不外放）').waitFor();
    assert.equal(await mic.getAttribute('aria-pressed'), 'true');
    await page.locator('#frontCamera').press('Enter');
    await page.waitForFunction(() => phoneBooth.diagnostics().facing === 'user' && !phoneBooth.diagnostics().busy);
    assert.deepEqual(await page.evaluate(() => [peers.length, peers[0].sender.track === captures[1],
      peers[0].audio.sender.track === audioCaptures[0], peers[0].audio.encodings, wakeFixture.locks.at(-1).released]),
    [1, true, true, [{ maxBitrate: 24000 }], false]);
  });
  assert.deepEqual(await page.evaluate(() => [peers[0].audio.sender.track === audioCaptures[0],
    peers[1].audio.sender.track === audioCaptures[0], peers[1].sender.track === captures[1],
    ['offer', 'candidate', 'state'].includes(wire.find(item => item.payload?.stage === 'phone-audio').type)]), [true, true, true, true]);
  await mic.press('Space');
  await page.getByText('白板展示中 · 仅画面静音').waitFor();
  assert.deepEqual(await page.evaluate(() => [peers.map(peer => peer.audio.sender.track), audioCaptures[0].readyState,
    wire.filter(item => item.payload?.stage === 'phone-audio').map(item => item.payload), wakeFixture.locks.at(-1).released]),
  [[null, null], 'ended', [{ stage: 'phone-audio', enabled: true }, { stage: 'phone-audio', enabled: false }], false]);
});

test('an older viewer does not request a mic and a disconnected phone discards a late grant', async t => {
  const { page } = await phonePage(t, { online: true });
  const mic = page.getByRole('button', { name: '手机收音', exact: true });
  await page.evaluate(() => socket.receive({ type: 'ready' }));
  await page.waitForFunction(() => wire.some(item => item.type === 'offer'));
  await page.evaluate(() => {
    const { id } = wire.find(item => item.type === 'offer').payload;
    socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
    peers[0].connectionState = 'connected'; peers[0].onconnectionstatechange();
  });
  await mic.press('Enter');
  await page.getByText('当前白板连接仅支持画面。').waitFor();
  assert.equal(await page.evaluate(() => audioConstraints.length), 0);
  await page.evaluate(() => {
    socket.receive({ type: 'ready', payload: { phoneAudio: true } });
    window.deferMicrophone = true;
  });
  await mic.press('Enter');
  await page.waitForFunction(() => window.finishMicrophone);
  await page.evaluate(() => { socket.receive({ type: 'peer', present: false }); window.finishMicrophone(); });
  await page.waitForFunction(() => audioCaptures[0].readyState === 'ended');
  assert.equal(await page.evaluate(() => wire.some(item => item.payload?.stage === 'phone-audio')), false);
});

test('relay recovery reuses the camera and socket and manual stop wins over a late answer', async t => {
  const { page } = await phonePage(t, { online: true });
  await startConstrainedRelay(page);
  assert.deepEqual(await page.evaluate(() => [peers.length, peers[0].connectionState, peers[1].sender.track === captures[0],
    captures.length, socket === originalSocket, document.querySelector('#phoneConnection').dataset.state,
    document.querySelector('#frontCamera').disabled]), [2, 'connected', true, 1, true, 'live', true]);
  await page.locator('#stopPhone').click();
  await page.evaluate(() => {
    const { id } = wire.find(message => message.payload?.recovery === true).payload;
    socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
    socket.receive({ type: 'state', payload: { stage: 'recovery-frame', id } });
    socket.receive({ type: 'state', payload: { stage: 'frame-received', id } });
  });
  await page.clock.runFor(10000);
  assert.deepEqual(await page.evaluate(() => [peers.map(peer => peer.connectionState), captures.map(track => track.readyState),
    wire.filter(message => message.type === 'offer').length, socket === originalSocket]), [['closed', 'closed'], ['ended'], 2, true]);
});

test('relay recovery keeps sending on the old peer until the replacement is presented', async t => {
  const { page } = await phonePage(t, { online: true });
  await startConstrainedRelay(page);
  await page.evaluate(() => {
    const { id } = wire.find(message => message.payload?.recovery === true).payload;
    socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
    peers[1].connectionState = 'connected'; peers[1].onconnectionstatechange();
    socket.receive({ type: 'state', payload: { stage: 'frame-received', id } });
    socket.receive({ type: 'state', payload: { stage: 'recovery-rejected', id: 'stale-id' } });
  });
  assert.equal(await page.evaluate(() => peers[0].connectionState), 'connected');
  await page.evaluate(() => {
    const { id } = wire.find(message => message.payload?.recovery === true).payload;
    socket.receive({ type: 'state', payload: { stage: 'recovery-frame', id } });
  });
  assert.deepEqual(await page.evaluate(() => [peers[0].connectionState,
    wire.filter(message => message.payload?.stage === 'recovery-switch').length]), ['connected', 1]);
  await page.evaluate(() => {
    const { id } = wire.find(message => message.payload?.recovery === true).payload;
    socket.receive({ type: 'state', payload: { stage: 'frame-received', id } });
  });
  assert.deepEqual(await page.evaluate(() => [peers[0].connectionState, peers[1].connectionState, captures.length,
    captures[0].readyState, document.querySelector('#frontCamera').disabled]), ['closed', 'connected', 1, 'live', false]);
});

for (const cause of ['viewer-rejected', 'frame-timeout']) test(`relay recovery restores the old peer after ${cause}`, async t => {
  const { page } = await phonePage(t, { online: true });
  await startConstrainedRelay(page);
  const id = await page.evaluate(() => wire.find(message => message.payload?.recovery === true).payload.id);
  if (cause === 'frame-timeout') {
    await page.clock.runFor(4600);
    assert.deepEqual(await page.evaluate(() => wire.filter(message => message.payload?.stage === 'recovery-cancel')
      .map(message => message.payload.id)), [id]);
  } else await page.evaluate(id => socket.receive({ type: 'state', payload: { stage: 'recovery-rejected', id } }), id);
  await page.evaluate(id => {
    socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
    socket.receive({ type: 'state', payload: { stage: 'recovery-frame', id } });
    socket.receive({ type: 'state', payload: { stage: 'frame-received', id } });
    socket.receive({ type: 'media-stats', payload: { id: 'old-peer-stats', request: true } });
  }, id);
  await page.waitForFunction(() => wire.some(message => message.payload?.id === 'old-peer-stats' && message.payload.stats));
  await page.clock.runFor(35000);
  assert.deepEqual(await page.evaluate(() => [peers.map(peer => peer.connectionState), captures.map(track => track.readyState),
    socket === originalSocket, document.querySelector('#phoneConnection').dataset.state, document.querySelector('#frontCamera').disabled,
    window.phoneBooth.diagnostics().bandwidthRecoveryFused, wire.filter(message => message.type === 'offer').length,
    wire.filter(message => message.payload?.stage === 'recovery-switch').length]),
  [['connected', 'closed'], ['live'], true, 'live', false, true, 2, 0]);
});

test('relay recovery keeps both peers until the viewer confirms a switch already in flight', async t => {
  const { page } = await phonePage(t, { online: true });
  await startConstrainedRelay(page);
  const id = await page.evaluate(() => {
    const { id } = wire.find(message => message.payload?.recovery === true).payload;
    peers[1].connectionState = 'connected'; peers[1].onconnectionstatechange();
    socket.receive({ type: 'state', payload: { stage: 'recovery-frame', id } });
    return id;
  });
  await page.clock.runFor(4600);
  assert.deepEqual(await page.evaluate(() => [peers.map(peer => peer.connectionState),
    wire.filter(message => message.payload?.stage === 'recovery-cancel').map(message => message.payload.id)]),
  [['connected', 'connected'], [id]]);
  await page.evaluate(id => socket.receive({ type: 'state', payload: { stage: 'frame-received', id } }), id);
  await page.clock.runFor(1600);
  assert.deepEqual(await page.evaluate(() => [peers.map(peer => peer.connectionState), captures[0].readyState,
    socket === originalSocket, document.querySelector('#frontCamera').disabled]), [['closed', 'connected'], 'live', true, false]);
});

test('background cancels relay recovery and wake opens just one camera without low-FPS replacement during handoff', async t => {
  const { page } = await phonePage(t, { online: true });
  await startConstrainedRelay(page);
  await page.evaluate(() => { window.relayCameraFps = 15; });
  await page.clock.runFor(3000);
  assert.equal(await page.evaluate(() => constraints.length), 1);
  await page.evaluate(() => {
    Object.defineProperty(document, 'hidden', { value: true, configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
    const { id } = wire.find(message => message.payload?.recovery === true).payload;
    socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
    socket.receive({ type: 'state', payload: { stage: 'frame-received', id } });
  });
  await page.clock.runFor(5000);
  assert.deepEqual(await page.evaluate(() => [peers.map(peer => peer.connectionState), captures.map(track => track.readyState)]),
    [['closed', 'closed'], ['ended']]);
  await page.evaluate(() => {
    window.relayCameraFps = 30;
    delete document.hidden;
    document.dispatchEvent(new Event('visibilitychange'));
    socket.receive({ type: 'pong' });
  });
  await page.clock.runFor(400);
  await page.waitForFunction(() => wire.filter(message => message.type === 'offer').length === 3);
  assert.deepEqual(await page.evaluate(() => [captures.map(track => track.readyState), socket === originalSocket,
    wire.filter(message => message.payload?.recovery === true).length]), [['ended', 'live'], true, 1]);
});

test('online phone times out while connecting, refreshes ICE once, and offers a manual WeChat retry', async t => {
  const { page, requests } = await phonePage(t, { online: true, userAgent: 'iPhone MicroMessenger' });
  await page.evaluate(() => socket.receive({ type: 'ready', payload: { frameAck: true } }));
  async function answer(index, state) {
    await page.waitForFunction(index => wire.filter(message => message.type === 'offer').length > index, index);
    await page.evaluate(({ index, state }) => {
      const { id } = wire.filter(message => message.type === 'offer')[index].payload;
      socket.receive({ type: 'answer', payload: { id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
      peers[index].connectionState = state;
      peers[index].onconnectionstatechange();
    }, { index, state });
  }
  await answer(0, 'connecting');
  assert.match(await page.locator('#phoneConnection').textContent(), /正在连接电脑画面/);
  assert.equal(await page.locator('#phoneOnBoard').isVisible(), false);
  const iceRequests = () => requests.filter(path => path === prefix + '/api/phone').length;
  const beforeRetry = iceRequests();
  await page.clock.fastForward(9300);
  await answer(1, 'connecting');
  assert.equal(iceRequests(), beforeRetry + 1, 'retry refreshes ICE inside the usual 60-second cache window');
  assert.match(await page.locator('#phoneConnection').textContent(), /正在重连画面/);
  await page.clock.fastForward(9300);
  const retry = page.getByRole('button', { name: '重试画面' });
  await retry.waitFor();
  assert.ok((await retry.boundingBox()).height >= 44);
  assert.match(await page.locator('#phoneStatus').textContent(), /微信右上角.*浏览器打开/);
  await page.clock.fastForward(20000);
  assert.equal(await page.evaluate(() => peers.length), 2, 'automatic retry is bounded');
  assert.equal(iceRequests(), beforeRetry + 1);
  await retry.press('Enter');
  await answer(2, 'connected');
  assert.equal(await page.locator('#phoneOnBoard').isVisible(), false, 'ICE connected alone does not imply a displayed frame');
  await page.evaluate(() => {
    const offers = wire.filter(message => message.type === 'offer');
    socket.receive({ type: 'state', payload: { stage: 'frame-received', id: offers[1].payload.id } });
  });
  assert.equal(await page.locator('#phoneOnBoard').isVisible(), false, 'old frame acknowledgement is ignored');
  await page.evaluate(() => {
    const { id } = wire.findLast(message => message.type === 'offer').payload;
    socket.receive({ type: 'state', payload: { stage: 'frame-received', id } });
  });
  await page.getByText('正在展示', { exact: true }).waitFor();
  assert.equal(await page.locator('#phoneStatus').textContent(), '', 'a working screen lock needs no hint after reconnect');
  assert.equal(await retry.isVisible(), false);
  assert.equal(await page.evaluate(() => captures.length), 1, 'reconnecting keeps the current camera');
});

test('a gesture requirement leaves a blue keyboard-accessible start button without a red warning', async t => {
  const { page } = await phonePage(t, { online: true });
  await page.locator('#phoneConnection[data-state=waiting]').waitFor();
  await page.evaluate(() => {
    window.requireCameraClick = true;
    socket.receive({ type: 'ready' });
  });
  const start = page.getByRole('button', { name: '开启摄像头' });
  await page.getByText('点击下方按钮开启摄像头', { exact: true }).waitFor();
  assert.equal(await page.locator('.phone-status.error:not(:empty)').count(), 0);
  assert.equal(await start.evaluate(button => button.classList.contains('primary') && !button.disabled), true);
  assert.equal(await page.locator('.phone-stage.has-video').count(), 0);
  await page.evaluate(() => socket.receive({ type: 'ready' }));
  assert.equal(await page.evaluate(() => constraints.length), 1);
  await start.press('Enter');
  await page.waitForFunction(() => wire.some(message => message.type === 'offer'));
  assert.deepEqual(await page.evaluate(() => [constraints.length, captures.length]), [2, 1]);
});

test('after manual stop, repeated ready, reconnect and returning to the tab leave the camera off', async t => {
  const { page } = await phonePage(t, { online: true });
  await startOnlineDisplay(page);
  await page.getByRole('button', { name: '停止展示' }).press('Enter');
  await page.getByText('画面已停止，摄像头已释放。', { exact: true }).waitFor();
  await page.evaluate(async () => {
    socket.receive({ type: 'ready' });
    window.socketBeforeStop = socket;
    await socket.onclose({ code: 1006 });
  });
  await page.clock.runFor(5100);
  await page.waitForFunction(() => socket !== socketBeforeStop);
  await page.evaluate(() => {
    socket.receive({ type: 'peer', present: true });
    socket.receive({ type: 'ready' });
    Object.defineProperty(document, 'hidden', { value: true, configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
    delete document.hidden;
    document.dispatchEvent(new Event('visibilitychange'));
  });
  assert.deepEqual(await page.evaluate(() => [constraints.length, captures[0].readyState, phoneBooth.diagnostics().wanted]), [1, 'ended', false]);
  await page.getByRole('button', { name: '开启摄像头' }).waitFor();
});

test('stopping a pending manual start releases the controls and every late track', async t => {
  const { page } = await phonePage(t, { online: true });
  await page.locator('#phoneConnection[data-state=waiting]').waitFor();
  await page.evaluate(() => { window.pendingGrants = []; socket.receive({ type: 'ready' }); });
  for (let i = 1; i <= 3; i++) {
    await page.waitForFunction(count => window.pendingGrants.length === count, i);
    await page.locator('#stopPhone').click();
    assert.equal(await page.evaluate(() => phoneBooth.diagnostics().busy), false);
    if (i < 3) await page.locator('#startPhone').click();
  }
  await page.evaluate(() => window.pendingGrants.forEach(resolve => resolve()));
  await page.waitForFunction(() => captures.length === 3 && captures.every(t => t.readyState === 'ended'));
  assert.equal(await page.locator('#startPhone').isEnabled(), true);
});

test('manual start can replace a silent request and a late automatic grant releases its own track', async t => {
  const { page } = await phonePage(t, { online: true });
  await page.locator('#phoneConnection[data-state=waiting]').waitFor();
  await page.evaluate(() => { window.deferFirstCamera = true; socket.receive({ type: 'ready' }); });
  await page.waitForFunction(() => window.allowCamera);
  await page.clock.runFor(2600);
  await page.getByRole('button', { name: '开启摄像头' }).press('Enter');
  await page.waitForFunction(() => wire.some(message => message.type === 'offer'));
  await page.evaluate(() => allowCamera());
  await page.waitForFunction(() => captures[1]?.readyState === 'ended');
  assert.deepEqual(await page.evaluate(() => [constraints.length, captures[0].readyState, phoneBooth.diagnostics().live]), [2, 'live', true]);
});

test('online phone exposes torch and throttled zoom only on a supported camera', async t => {
  const { page } = await phonePage(t, { online: true });
  const torch = page.getByRole('button', { name: '补光灯' });
  const zoom = page.getByRole('slider', { name: '变焦' });
  const readout = page.locator('#phoneZoomValue');
  assert.equal(await torch.count(), 0);
  assert.equal(await zoom.count(), 0);
  await page.evaluate(() => { window.supportsHardware = true; });
  await startOnlineDisplay(page);
  await torch.waitFor();
  await zoom.waitFor();
  assert.equal(await torch.getAttribute('aria-pressed'), 'false');
  assert.equal(await readout.textContent(), '1.0×');
  assert.equal(await zoom.getAttribute('aria-valuetext'), '1.0 倍');
  for (const button of await page.getByRole('region', { name: '手机展示' }).getByRole('button').all()) {
    const target = await button.boundingBox();
    assert.ok(target.width >= 44 && target.height >= 44, await button.textContent());
  }
  assert.ok((await zoom.boundingBox()).height >= 44);
  await torch.press('Enter');
  assert.equal(await torch.getAttribute('aria-pressed'), 'true');
  const inputs = await zoom.evaluate(slider => {
    for (const value of ['1.5', '1.8', '2']) {
      slider.value = value;
      slider.dispatchEvent(new Event('input', { bubbles: true }));
    }
    return { calls: hardwareChanges.length, readout: document.getElementById('phoneZoomValue').value };
  });
  assert.deepEqual(inputs, { calls: 1, readout: '2.0×' });
  await page.clock.runFor(110);
  const changes = await page.evaluate(() => hardwareChanges);
  assert.equal(changes.length, 2);
  assert.deepEqual(changes[0].advanced, [{ torch: true }, { zoom: 1 }]);
  assert.deepEqual(changes[1].advanced, [{ torch: true }, { zoom: 2 }]);
  assert.deepEqual(changes[1].facingMode, { ideal: 'environment' });
  assert.equal(await zoom.getAttribute('aria-valuetext'), '2.0 倍');

  await page.evaluate(() => { window.rejectHardware = true; });
  await zoom.press('ArrowRight');
  await page.getByText('摄像头设置未应用，请重试。', { exact: true }).waitFor();
  assert.equal(await zoom.inputValue(), '2');
  assert.equal(await readout.textContent(), '2.0×');
  assert.equal(await torch.getAttribute('aria-pressed'), 'true');
  await page.getByRole('button', { name: '前置摄像头' }).press('Enter');
  await page.locator('#frontCamera[aria-pressed=true]').waitFor();
  assert.equal(await torch.count(), 0);
  assert.equal(await zoom.count(), 0);
  assert.deepEqual(await page.evaluate(() => cspViolations), []);
});

test('online phone syncs locked portrait and landscape orientation with the whiteboard under CSP', async t => {
  const { page } = await phonePage(t, { online: true });
  await startOnlineDisplay(page);
  const video = page.locator('#phoneVideo');
  const lock = page.getByRole('button', { name: '锁定方向', exact: true });
  await lock.press('Enter');
  assert.equal(await page.getByRole('button', { name: '解除锁定' }).getAttribute('aria-pressed'), 'true');
  await page.setViewportSize({ width: 844, height: 390 });
  await page.waitForFunction(() => wire.findLast(message => message.type === 'orientation')?.payload.state.sourceAngle === 90);
  assert.deepEqual(await page.evaluate(() => wire.findLast(message => message.type === 'orientation').payload.state),
    { locked: true, rotation: 0, baseAngle: 0, sourceAngle: 90 });
  assert.equal(await video.evaluate(node => node.style.getPropertyValue('--video-angle')), '90deg');
  assert.notEqual(await video.evaluate(node => getComputedStyle(node).transform), 'none');
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));

  await page.evaluate(() => socket.receive({ type: 'orientation', payload: { action: 'rotate' } }));
  assert.equal(await video.evaluate(node => node.style.getPropertyValue('--video-angle')), '180deg');
  await page.setViewportSize({ width: 390, height: 844 });
  await page.waitForFunction(() => wire.findLast(message => message.type === 'orientation')?.payload.state.sourceAngle === 0);
  assert.deepEqual(await page.evaluate(() => wire.findLast(message => message.type === 'orientation').payload.state),
    { locked: true, rotation: 90, baseAngle: 0, sourceAngle: 0 });
  assert.equal(await video.evaluate(node => new DOMMatrix(getComputedStyle(node).transform).b), 1);
  await page.getByRole('button', { name: '旋转 90°' }).press('Enter');
  assert.equal(await video.evaluate(node => new DOMMatrix(getComputedStyle(node).transform).a), -1);
  assert.deepEqual(await page.evaluate(() => [captures.length, peers.length, cspViolations]), [1, 1, []]);
});

test('LAN camera replacement keeps the old track and signals a streaming switch', async t => {
  const { page } = await phonePage(t);
  await page.waitForFunction(() => window.socket);
  assert.equal(await page.evaluate(() => captures.length), 0);
  await page.evaluate(() => { window.overconstrained = true; socket.receive({ type: 'ready' }); });
  await page.locator('#startPhone').press('Enter');
  await page.waitForFunction(() => wire.some(message => message.type === 'offer'));
  await page.evaluate(() => {
    const payload = wire.find(message => message.type === 'offer').payload;
    socket.receive({ type: 'answer', payload: { id: payload.id, description: { type: 'answer', sdp: 'v=0\r\n' } } });
    peers[0].connectionState = 'connected'; peers[0].onconnectionstatechange();
    window.deferReplace = true;
  });
  await page.locator('#frontCamera').press('Enter');
  await page.waitForFunction(() => window.finishReplace);
  assert.deepEqual(await page.evaluate(() => [captures[0].readyState, wire.find(message => message.payload?.stage === 'switching').payload.streaming]), ['live', true]);
  await page.evaluate(() => window.finishReplace());
  await page.waitForFunction(() => phoneBooth.diagnostics().facing === 'user' && !phoneBooth.diagnostics().busy);
  assert.deepEqual(await page.evaluate(() => ({ tracks: captures.map(track => track.readyState), peers: peers.length,
    offers: wire.filter(message => message.type === 'offer').length, requestedWidths: constraints.map(video => video.width?.ideal ?? null) })),
  { tracks: ['ended', 'live'], peers: 1, offers: 1, requestedWidths: [1920, 1920, 1280, 1280, null, 1920, 1920, 1280, 1280, null] });
});

test('public camera survives rejected replacement and discards a late replacement on stop', async t => {
  const { page } = await phonePage(t, { portal: true });
  await page.locator('#startPhone').press('Enter');
  await page.waitForFunction(() => !document.getElementById('connectComputer').disabled && !phoneBooth.diagnostics().busy);
  await page.evaluate(() => {
    const channel = { readyState: 'open', send(text) { wire.push(JSON.parse(text)); }, close() { this.readyState = 'closed'; } };
    peers[0].ondatachannel({ channel }); channel.onopen();
    window.rejectReplace = true;
  });
  await page.locator('#frontCamera').press('Enter');
  await page.waitForFunction(() => captures.length === 2 && !phoneBooth.diagnostics().busy);
  assert.match(await page.locator('#phoneStatus').textContent(), /仍在使用原摄像头/);
  assert.deepEqual(await page.evaluate(() => [captures[0].readyState, captures[1].readyState, peers[0].sender.track === captures[0],
    wire.find(message => message.payload?.stage === 'switching').payload.streaming]), ['live', 'ended', true, true]);
  await page.evaluate(() => { window.rejectReplace = false; window.deferReplace = true; });
  await page.locator('#frontCamera').press('Enter');
  await page.waitForFunction(() => window.finishReplace);
  await page.locator('#stopPhone').press('Enter');
  assert.deepEqual(await page.evaluate(() => captures.map(track => track.readyState)), ['ended', 'ended', 'ended']);
  await page.evaluate(() => window.finishReplace());
  await page.waitForFunction(() => !phoneBooth.diagnostics().busy);
  assert.equal(await page.evaluate(() => phoneBooth.diagnostics().live), false);
  assert.match(await page.locator('#phoneStatus').textContent(), /已停止展示/);
});

test('LAN certificate maintenance stops on 404 and remains stopped after visibility changes', async t => {
  const { page, requests } = await phonePage(t);
  await page.waitForFunction(() => window.socket);
  const count = () => requests.filter(url => url === '/api/phone-preparation/request').length;
  assert.equal(count(), 0);
  await Promise.all([
    page.waitForResponse(response => response.url().includes('/api/phone-preparation/request') && response.status() === 404),
    page.clock.runFor(61000)
  ]);
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  await page.clock.runFor(185000);
  assert.equal(count(), 1);
  assert.equal(await page.evaluate(() => captures.length), 0);
});

test('preparation parses HTTP-date Retry-After and cancels a hanging sibling request', async t => {
  const { page } = await phonePage(t, { blank: true });
  const result = await page.evaluate(async () => {
    const { prepare, seal, encode } = await import('/assets/preparation-client.js');
    const bootstrap = { sessionId: 'a'.repeat(32), key: encode(new Uint8Array(32)) };
    const id = 'b'.repeat(32);
    const payload = await seal(bootstrap, 'request', { serviceUrl: location.origin, id, token: 'c'.repeat(64),
      cameraHost: `device-${id}.example.invalid`, publicKeyPem: 'test', csrPem: 'test', address: '192.168.0.2', registered: true });
    const retryAt = new Date(Date.now() + 900000);
    let siblingSignal;
    window.fetch = async (url, { signal }) => {
      if (url.pathname.endsWith('/connection')) { siblingSignal = signal; return new Promise(() => {}); }
      return new Response('', { status: 429, headers: { 'Retry-After': retryAt.toUTCString() } });
    };
    try { await prepare(bootstrap, payload); }
    catch (error) { return { status: error.status, retryAfter: error.retryAfter, siblingAborted: siblingSignal?.aborted }; }
  });
  assert.equal(result.status, 429);
  assert.ok(result.retryAfter > 895000 && result.retryAfter <= 900000);
  assert.equal(result.siblingAborted, true);
});

test('LAN ICE gathering settles early while TURN waits for a usable relay candidate', async t => {
  const { page } = await phonePage(t, { blank: true });
  await page.evaluate(async () => {
    const { gatherIce, watchConnection } = await import('/assets/public-peer.js');
    const make = config => Object.assign(new RTCPeerConnection(config), { iceGatheringState: 'gathering',
      localDescription: { sdp: 'a=candidate:1 1 udp 100 192.168.0.2 12345 typ host\r\n' } });
    window.localIce = make({ iceServers: [] });
    window.turnIce = make({ iceServers: [{ urls: 'turn:example.invalid' }], iceTransportPolicy: 'relay' });
    window.ice = [];
    gatherIce(localIce, { localOnly: true }).then(() => ice.push('lan'));
    gatherIce(turnIce, { localOnly: true }).then(() => ice.push('turn'), () => ice.push('missing relay'));
    window.link = [];
    watchConnection(localIce, state => link.push(state));
    localIce.connectionState = 'disconnected'; localIce.onconnectionstatechange();
  });
  await page.clock.runFor(250);
  assert.deepEqual(await page.evaluate(() => [ice, link]), [['lan'], []]);
  await page.evaluate(() => { localIce.connectionState = 'connected'; localIce.onconnectionstatechange(); });
  await page.clock.runFor(5100);
  assert.deepEqual(await page.evaluate(() => [ice, link]), [['lan'], ['connected']]);
  await page.evaluate(() => { localIce.connectionState = 'disconnected'; localIce.onconnectionstatechange(); });
  await page.clock.runFor(5100);
  assert.deepEqual(await page.evaluate(() => [ice, link]), [['lan'], ['connected', 'disconnected']]);
  await page.clock.runFor(2000);
  assert.deepEqual(await page.evaluate(() => ice), ['lan', 'missing relay']);
});

test('public receiver times out hung polling and stops on revoked or invalid SDP', async t => {
  const { page } = await phonePage(t, { blank: true });
  await page.evaluate(async () => {
    const { PublicReceiver } = await import('/assets/public-peer.js');
    window.receiverErrors = []; window.answerCalls = 0;
    window.startReceiver = () => new PublicReceiver({ publicPhone: { generation: 'one' } }, path => path, {
      prepared() {}, error(error) { receiverErrors.push(error.message); }
    });
    window.fetch = async url => {
      if (url.endsWith('/offer')) return Response.json({});
      ++answerCalls;
      if (!window.answer) return new Promise(() => {});
      return window.answer === 401 ? new Response(null, { status: 401 }) : Response.json({ type: 'answer', sdp: null });
    };
    window.receiver = startReceiver();
  });
  await page.clock.runFor(1000);
  assert.equal(await page.evaluate(() => answerCalls), 1);
  await page.evaluate(() => { window.answer = 401; });
  await page.clock.runFor(6000);
  assert.deepEqual(await page.evaluate(() => [answerCalls, receiver.disposed, receiverErrors.length]), [2, true, 1]);
  await page.evaluate(() => { window.answer = 200; window.receiver = startReceiver(); });
  await page.clock.runFor(2000);
  assert.deepEqual(await page.evaluate(() => [answerCalls, receiver.disposed, receiverErrors.length]), [3, true, 2]);
});
