'use strict';
const assert = require('node:assert/strict');
const { test, before, after } = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const { createServer } = require('node:http');
const { once } = require('node:events');
const { chromium } = require('playwright');
const root = path.resolve(__dirname, '../plugins/VideoBooth/Site');
const shots = process.env.BOOTH_SCREENSHOTS_DIR || path.resolve(__dirname, '../output/playwright/video-booth-workbench');
let browser;
before(async () => {
  browser = await chromium.launch({ channel: 'msedge', headless: true });
  if (process.env.BOOTH_SCREENSHOTS === '1') fs.mkdirSync(shots, { recursive: true });
});
after(async () => { await browser?.close(); });
function initialConfig() {
  return { room: 'synthetic-room', key: 'synthetic-key', signalUrl: 'ws://127.0.0.1/signal', iceServers: [], joinUrl: 'http://127.0.0.1/phone?room=synthetic-room&join=synthetic-join', qrUrl: '/api/qr', wifiQrUrl: '/api/wifi-qr', networkAvailable: true, localOnly: true, equipment: { certificateReady: false }, publicPhone: { enabled: false, generation: 'first', ready: false }, connection: { ready: true } };
}
async function environment(t, { width = 580, height = 440, managed = true, forcedColors = 'none', hasTouch = false, deviceScaleFactor = 1, preparedFloat = false, desktopConfig = initialConfig(), observeMedia = false, origin = 'http://127.0.0.1' } = {}) {
  const context = await browser.newContext({ viewport: { width, height }, reducedMotion: 'reduce', forcedColors, hasTouch, deviceScaleFactor });
  t.after(() => context.close());
  let config = desktopConfig, configError = false, publicAnswer = null;
  const requests = [], sockets = new Map(), errors = [], signalMessages = [];
  await context.route('**/*', async route => {
    const url = new URL(route.request().url());
    assert.equal(url.hostname, '127.0.0.1', 'test must not contact external services');
    requests.push(url.pathname);
    if (url.pathname === '/api/desktop') return route.fulfill({ status: configError ? 503 : 200, json: configError ? { error: '连接配置暂不可用' } : config });
    if (url.pathname === '/api/phone') return route.fulfill({ json: config });
    if (url.pathname === '/api/public-phone/offer') { config.publicPhone.ready = true; return route.fulfill({ json: config }); }
    if (url.pathname === '/api/public-phone/answer') return publicAnswer ? route.fulfill({ json: publicAnswer }) : route.fulfill({ status: 204 });
    if (url.pathname === '/api/desktop-ice') return route.fulfill({ json: { iceServers: [] } });
    if (url.pathname === '/api/setup') return route.fulfill({ json: { phoneUrl: 'http://127.0.0.1/phone', certificateName: '视频展台' } });
    if (url.pathname === '/api/browser-ready') return route.fulfill({ json: { ready: false } });
    if (url.pathname === '/api/connect-info') return route.fulfill({ json: { ready: false, message: '合成测试：等待连接', phoneUrl: '/phone' } });
    if (url.pathname.startsWith('/api/')) {
      if (url.pathname.endsWith('qr')) return route.fulfill({ contentType: 'image/svg+xml', body: '<svg xmlns="http://www.w3.org/2000/svg" width="152" height="152"><rect width="152" height="152" fill="white"/><text x="12" y="78">合成二维码</text></svg>' });
      return route.fulfill({ json: {} });
    }
    if (url.pathname === '/assets/banban-portrait.webp') return route.fulfill({ contentType: 'image/webp',
      path: path.resolve(__dirname, '../web_controller/assets/banban/portrait.webp') });
    const entryPages = {
      '/desktop': 'desktop.html', '/phone': 'phone.html', '/setup': 'setup.html', '/connect': 'connect.html',
      '/phone-preparation/return': 'phone-preparation-return.html'
    };
    const filename = entryPages[url.pathname] ?? url.pathname.replace(/^\/(?:assets\/)?/, '');
    const file = path.resolve(root, filename);
    assert.ok(file.startsWith(root + path.sep));
    if (!fs.existsSync(file)) return route.fulfill({ status: 404 });
    let body = fs.readFileSync(file);
    if (filename === 'preparation-phone.html') body = body.toString().replace('__RELAY_JSON__', '{}');
    return route.fulfill({ contentType: filename.endsWith('.js') ? 'text/javascript' : filename.endsWith('.css') ? 'text/css' : filename.endsWith('.png') ? 'image/png' : 'text/html', body });
  });
  await context.routeWebSocket('**/signal?**', socket => {
    const role = new URL(socket.url()).searchParams.get('role');
    sockets.set(role, socket);
    const other = () => sockets.get(role === 'viewer' ? 'sender' : 'viewer');
    socket.onMessage(message => {
      const payload = JSON.parse(message);
      if (observeMedia) signalMessages.push(payload);
      if (payload.type === 'ping') return socket.send(JSON.stringify({ type: 'pong' }));
      if (config.requireApproval && payload.type === 'auth_request') {
        if (payload.payload.controllerToken === 'a'.repeat(43)) {
          socket.send(JSON.stringify({ type: 'auth_granted', payload: { controllerToken: 'a'.repeat(43), iceServers: [] } }));
          other()?.send(JSON.stringify({ type: 'auth_active' }));
          for (const peer of sockets.values()) peer.send(JSON.stringify({ type: 'peer', present: true }));
          return;
        }
        const candidate = { candidateId: 'v'.repeat(43), code: '1085' };
        socket.send(JSON.stringify({ type: 'auth_pending', payload: candidate }));
        other()?.send(JSON.stringify({ type: 'auth_request', payload: [candidate] })); return;
      }
      if (config.requireApproval && payload.type === 'auth_approve') {
        socket.send(JSON.stringify({ type: 'auth_active' }));
        other()?.send(JSON.stringify({ type: 'auth_granted', payload: { controllerToken: 'a'.repeat(43), iceServers: [] } }));
        for (const peer of sockets.values()) peer.send(JSON.stringify({ type: 'peer', present: true }));
        return;
      }
      other()?.send(message);
    });
    if (!config.requireApproval && other()) { socket.send(JSON.stringify({ type: 'peer', present: true })); other().send(JSON.stringify({ type: 'peer', present: true })); }
    socket.onClose(() => { if (sockets.get(role) === socket) { sockets.delete(role); other()?.send(JSON.stringify({ type: 'peer', present: false })); } });
  });
  await context.addInitScript(({ preparedFloat, observeMedia }) => {
    if (preparedFloat) window.nativeBooth = { hostCamera: true };
    if (observeMedia) {
      window.__mediaPeers = [];
      window.__audioContexts = [];
      window.__workletLoads = [];
      const addModule = Worklet.prototype.addModule;
      Worklet.prototype.addModule = async function (...args) {
        try { await addModule.apply(this, args); window.__workletLoads.push('loaded'); }
        catch (error) { window.__workletLoads.push(error.message); throw error; }
      };
      window.RTCPeerConnection = class extends RTCPeerConnection {
        constructor(config) { super(config); window.__mediaPeers.push(this); }
      };
      window.AudioContext = class extends AudioContext {
        constructor() { super(); window.__audioContexts.push(this); }
      };
    }
    window.__messages = []; window.__captures = []; window.__cameraCalls = 0; window.__cameraEnumerations = 0;
    window.__synthRunning = true; window.__cameraLabel = '合成摄像头'; window.__cameraError = null; window.__delayCamera = false;
    window.chrome ||= {};
    window.chrome.webview = { postMessage(message) { window.__messages.push(message); } };
    Object.defineProperty(navigator.mediaDevices, 'enumerateDevices', { value: async () => {
      ++window.__cameraEnumerations;
      return [{ kind: 'videoinput', deviceId: 'synthetic-camera', label: '合成摄像头' }];
    } });
    window.__microphoneCalls = [];
    Object.defineProperty(navigator.mediaDevices, 'getUserMedia', { value: async constraints => {
      if (constraints.audio) {
        window.__microphoneCalls.push(constraints);
        if (window.__denyMicrophone) throw new DOMException('测试拒绝麦克风', 'NotAllowedError');
        const context = new AudioContext();
        const remote = context.createMediaStreamDestination();
        const oscillator = context.createOscillator();
        oscillator.connect(remote); oscillator.start();
        await context.resume();
        const track = remote.stream.getAudioTracks()[0], stop = track.stop.bind(track);
        track.stop = () => { stop(); void context.close(); };
        return remote.stream;
      }
      ++window.__cameraCalls;
      if (window.__cameraError) throw new DOMException('合成摄像头错误', window.__cameraError);
      const canvas = document.createElement('canvas');
      [canvas.width, canvas.height] = window.__cameraSize || [640, 480];
      window.__cameraCanvas = canvas;
      const ctx = canvas.getContext('2d'); let counter = 0;
      const draw = () => {
        if (!window.__synthRunning) return;
        const w = canvas.width, h = canvas.height;
        ctx.fillStyle = '#fffefa'; ctx.fillRect(0, 0, w, h);
        const sheet = window.__writingSheet;
        if (sheet !== undefined) {
          if (sheet === 'mixed') {
            ctx.fillStyle = '#27486c';
            ctx.font = 'italic 38px "Segoe Print", cursive';
            ctx.fillText('good morning', 98, 154);
            ctx.font = '44px "Segoe Print", cursive';
            ctx.fillText('3 + 2 = 5', 98, 286);
            return;
          }
          if (sheet >= 10) {
            ctx.fillStyle = '#1f2833'; ctx.font = 'bold 28px "Microsoft YaHei UI", sans-serif';
            ctx.fillText('解不等式：-2x + 6 > 0', 64, 88);
            ctx.font = '28px "Microsoft YaHei UI", sans-serif';
            if (sheet >= 11) ctx.fillText('解：-2x + 6 > 0', 64, 152);
            if (sheet >= 12) ctx.fillText('移项：-2x > -6', 64, 212);
            if (sheet >= 13) ctx.fillText('两边同除以 -2：', 64, 272);
            if (sheet >= 14) ctx.fillText('得：x > 3', 64, 332);
            if (sheet >= 15) ctx.fillText('答：不等式的解集为 x > 3', 64, 396);
            return;
          }
          ctx.fillStyle = '#252b34'; ctx.font = '30px sans-serif';
          ctx.fillText('x² - 5x + 6 = 0', 90, 95);
          if (sheet >= 1) ctx.fillText('(x - 2)(x - 3) = 0', 90, 155);
          if (sheet >= 2) ctx.fillText('x = 2 或 x = 3', 90, 215);
          if (sheet === 3) for (let y = 0; y < 480; y += 48) for (let x = 0; x < 640; x += 80) {
            if ((x / 80 + y / 48) % 2) ctx.fillRect(x, y, 80, 48);
          }
          return;
        }
        ctx.fillStyle = '#be2736'; ctx.fillRect(0, 0, 200, 130); ctx.fillStyle = '#194f91'; ctx.font = '30px sans-serif';
        ctx.fillText('合成视频 · 非真实学生作答', 40, 200); ctx.fillText('x² - 5x + 6 = 0', 90, 285);
        ctx.fillText('x = 2 或 x = 3', 90, 345); ctx.fillText(String(counter++), 520, 440);
      };
      draw(); const timer = setInterval(draw, 40), stream = canvas.captureStream(24);
      const track = stream.getVideoTracks()[0], stop = track.stop.bind(track);
      Object.defineProperty(track, 'label', { value: window.__cameraLabel });
      const settings = track.getSettings.bind(track);
      track.getSettings = () => ({ ...settings(), deviceId: 'synthetic-camera' });
      track.stop = () => { clearInterval(timer); stop(); };
      window.__captures.push(stream);
      if (window.__delayCamera) await new Promise(resolve => { window.__resolveCamera = resolve; });
      return stream;
    } });
  }, { preparedFloat, observeMedia });
  const page = await context.newPage(); page.on('pageerror', error => errors.push(error.message));
  t.after(() => assert.deepEqual(errors, [], 'uncaught browser errors'));
  await page.goto(`${origin}/desktop?key=test${managed ? '&managed=1' : ''}`);
  await page.waitForFunction(() => window.booth?.ready, null, { timeout: 5000 }).catch(async error => { throw new Error(`Page readiness: ${errors.join('; ')}; ${await page.locator('#status').textContent()}; ${error.message}`); });
  return { context, page, requests, sockets, signalMessages, setConfig(value) { config = value; }, getConfig() { return config; }, failConfig(value) { configError = value; }, setAnswer(value) { publicAnswer = value; } };
}
test('writing timeline waits out a hand, keeps local ink and resets an entirely new sheet', async t => {
  const { page } = await environment(t);
  const result = await page.evaluate(async () => {
    const { WritingTimeline } = await import('/assets/process-recorder.js');
    const origin = Date.now();
    let resets = 0;
    const timeline = new WritingTimeline(() => resets++);
    const base = new Uint8Array(160 * 90).fill(234), mark = base.slice(), next = mark.slice();
    for (let i = 23 * 160 + 25; i < 23 * 160 + 52; i++) { mark[i] = 35; next[i] = 35; next[i + 1600] = 50; }
    const hand = base.slice(), newPage = base.slice();
    for (let y = 20; y < 65; y++) hand.fill(100, y * 160 + 40, y * 160 + 110);
    for (let y = 0; y < 90; y++) for (let x = 0; x < 160; x++) if ((Math.floor(x / 10) + Math.floor(y / 10)) % 2) newPage[y * 160 + x] = 90;
    const sample = (time, gray) => timeline.sample(origin + time, gray, at => ({ capturedAt: at }));
    const steady = (from, gray, count = 4) => { for (let i = 0; i < count; i++) sample(from + i * 500, gray); };
    steady(0, base);
    steady(2000, hand, 2);
    steady(3000, base);
    const before = timeline.snapshot(origin + 4600, base);
    steady(5000, mark);
    steady(14000, next);
    const after = timeline.snapshot(origin + 16000, next);
    steady(17000, newPage);
    const afterTurn = timeline.snapshot(origin + 19000, newPage);
    // Many real changes keep the first node and bounded highlights.
    const writing = newPage.slice();
    for (let row = 0; row < 17; row++) {
      const y = 12 + row * 4;
      writing.set(new Uint8Array(30).fill(10), y * 160 + 25);
      steady(20000 + row * 3000, writing.slice());
    }
    const capped = timeline.snapshot(origin + 71000, writing);
    const candidateCount = timeline.nodes.length;
    const expired = timeline.snapshot(origin + 390000, writing);
    return { before: !!before, after, afterTurn: !!afterTurn, resets, capped, candidateCount, expired: !!expired };
  });
  assert.equal(result.before, false);
  assert.equal(result.after.frames.length, 2);
  assert.deepEqual(result.after.pauses, [{ startMs: 4000, endMs: 14000 }]);
  assert.equal(result.afterTurn, false);
  assert.equal(result.resets, 1);
  assert.equal(result.capped.frames.length, 5);
  assert.equal(result.candidateCount, 12);
  assert.equal(result.expired, false);
});

test('dense handwriting is recorded and a stable solid hand is ignored', async t => {
  const { page } = await environment(t);
  const result = await page.evaluate(async () => {
    const { WritingTimeline } = await import('/assets/process-recorder.js');
    let resets = 0;
    const timeline = new WritingTimeline(() => resets++);
    const base = new Uint8Array(160 * 90).fill(234), writing = base.slice();
    for (const top of [22, 42, 62]) {
      for (let y = top; y < top + 4; y++) writing.fill(35, y * 160 + 20, y * 160 + 120);
    }
    const hand = writing.slice();
    for (let y = 20; y < 60; y++) hand.fill(112, y * 160 + 40, y * 160 + 110);
    const steady = (from, gray) => {
      for (let i = 0; i < 3; i++) timeline.sample(from + 500 * i, gray, capturedAt => ({ capturedAt }));
    };
    steady(1000, base);
    steady(5000, writing);
    const dense = timeline.tiles.filter(count => count >= 40).length;
    steady(8000, hand);
    steady(9500, hand);
    return { dense, resets, captured: timeline.nodes.map(node => node.at) };
  });
  assert.equal(result.dense, 30, 'three rows of heavy strokes cover thirty dense tiles');
  assert.deepEqual(result.captured, [2000, 6000]);
  assert.equal(result.resets, 0);
});

test('an immediate snapshot counts new ink in the final answer and clears a replaced sheet', async t => {
  const { page } = await environment(t);
  const result = await page.evaluate(async () => {
    const { WritingTimeline } = await import('/assets/process-recorder.js');
    let resets = 0;
    const timeline = new WritingTimeline(() => resets++);
    const base = new Uint8Array(160 * 90).fill(234), first = base.slice();
    first.fill(35, 22 * 160 + 25, 22 * 160 + 65);
    const final = first.slice(), replacement = base.slice();
    final.fill(35, 42 * 160 + 25, 42 * 160 + 65);
    for (let y = 0; y < 90; y++) {
      for (let x = 0; x < 160; x++) {
        if ((Math.floor(x / 10) + Math.floor(y / 10)) % 2) replacement[y * 160 + x] = 90;
      }
    }
    for (let i = 0; i < 3; i++) timeline.sample(1000 + i * 500, base, capturedAt => ({ capturedAt }));
    for (let i = 0; i < 3; i++) timeline.sample(5000 + i * 500, first, capturedAt => ({ capturedAt }));
    const unchanged = timeline.snapshot(11000, first);
    const finalStep = timeline.snapshot(11000, final);
    const changedSheet = timeline.snapshot(11000, replacement);
    return { unchanged: !!unchanged, finalStep, changedSheet: !!changedSheet, resets };
  });
  assert.equal(result.unchanged, false);
  assert.equal(result.finalStep.durationMs, 9000);
  assert.deepEqual(result.finalStep.frames.map(frame => frame.capturedAt), [2000, 6000]);
  assert.equal(result.changedSheet, false);
  assert.equal(result.resets, 1);
});

async function observeWritingScene(page) {
  await page.evaluate(async () => {
    const { WritingTimeline } = await import('/assets/process-recorder.js');
    const { sample, reset } = WritingTimeline.prototype;
    window.__writingSamples = window.__sceneResets = 0;
    WritingTimeline.prototype.sample = function (...args) {
      sample.apply(this, args);
      if (this.reference) window.__writingSamples++;
    };
    WritingTimeline.prototype.reset = function () {
      if (this.reference) window.__sceneResets++;
      reset.call(this);
    };
  });
}

test('a scene change at the instant of freeze keeps the live lesson and its transcript epoch', async t => {
  const { page } = await environment(t);
  await observeWritingScene(page);
  await page.evaluate(() => { window.__writingSheet = 0; });
  await start(page);
  await page.locator('#listenLesson').press('Space');
  const audio = () => page.evaluate(() => window.__messages.filter(m => m.type === 'lesson_audio_state').map(m => m.payload));
  const before = await audio();
  assert.equal(before.at(-1).source, 'local');
  await page.waitForFunction(() => window.__writingSamples > 0, null, { timeout: 6000 });
  await page.evaluate(() => { window.__writingSheet = 3; });
  await page.waitForFunction(() => {
    const ctx = document.createElement('canvas').getContext('2d');
    ctx.drawImage(document.querySelector('#video'), 100, 25, 1, 1, 0, 0, 1, 1);
    return ctx.getImageData(0, 0, 1, 1).data[0] < 100;
  }, null, { timeout: 1200 });
  await page.locator('#pauseVideo').press('Enter');
  assert.equal(await page.evaluate(() => window.__sceneResets), 1, 'terminal.scene actually reset the timeline');
  assert.equal(await page.locator('#listenLesson').getAttribute('aria-pressed'), 'true');
  assert.deepEqual((await audio()).slice(before.length), [{ epoch: before.at(-1).epoch, source: 'local', frozen: true }]);
  const frame = await freeze(page, await request(page), true);
  assert.equal(frame.processEpoch, before.at(-1).epoch);
  assert.equal(frame.process, undefined);
});

test('writing on live video attaches valid historical JPEGs after 定格 and AI 点评', async t => {
  const { page } = await environment(t);
  const showSheet = phase => page.evaluate(value => { window.__writingSheet = value; }, phase);
  await showSheet(0); await start(page);
  await page.waitForTimeout(2400);
  await showSheet(1);
  await page.waitForTimeout(8200);
  await showSheet(2);
  await page.waitForTimeout(2300);
  await showTools(page); await page.locator('#pauseVideo').press('Enter');
  const paused = await page.locator('#frozenFrame').getAttribute('src');
  const generation = await request(page), frame = await freeze(page, generation, true);
  assert.equal(frame.dataUrl, paused);
  assert.ok(frame.process.durationMs >= 8000);
  assert.equal(frame.process.frames.length, 2);
  for (const node of frame.process.frames) {
    assert.match(node.dataUrl, /^data:image\/jpeg;base64,/);
    const bytes = Buffer.from(node.dataUrl.split(',')[1], 'base64');
    assert.ok(bytes.length <= 220 * 1024 && bytes.readUInt16BE() === 0xffd8);
    assert.equal(node.width, 640); assert.equal(node.height, 480);
    assert.ok(node.capturedAt < frame.capturedAt);
  }
  assert.ok(frame.process.frames[0].capturedAt < frame.process.frames[1].capturedAt);
  await completeReview(page, generation);
  await page.locator('#resumeReview').press('Enter');
  await showSheet(3); await page.waitForTimeout(2200);
  const next = await freeze(page, await request(page));
  assert.equal(next.process, undefined);
});

for (const deviceScaleFactor of [1, 1.5]) test(`lesson controls and compact process verdict at DPR ${deviceScaleFactor}`, async t => {
  const { page } = await environment(t, { width: 360, height: 280, deviceScaleFactor });
  await start(page, { clean: true });
  const listen = page.locator('#listenLesson');
  assert.equal(await listen.isVisible(), true);
  await showTools(page);
  const box = await listen.boundingBox();
  assert.ok(box.width >= 44 && box.height >= 44 && box.x >= 0 && box.x + box.width <= 360);
  assert.equal(await listen.getAttribute('aria-pressed'), 'false');
  await page.locator('#pauseVideo').focus(); await page.keyboard.press('Tab');
  assert.equal(await page.evaluate(() => document.activeElement.id), 'requestReview');
  await page.keyboard.press('Tab');
  assert.equal(await listen.evaluate(button => button === document.activeElement && button.matches(':focus-visible')), true);
  await page.keyboard.press('Space');
  assert.equal(await listen.getAttribute('aria-pressed'), 'true');
  const source = () => page.evaluate(() => window.__messages.findLast(msg => msg.type === 'lesson_audio_state')?.payload);
  const enabled = await source(); assert.equal(enabled.source, 'local');
  await page.locator('#moreButton').press('Enter');
  await page.getByRole('button', { name: '重新记录过程', exact: true }).press('Enter');
  assert.ok((await source()).epoch > enabled.epoch);
  assert.equal(await page.locator('#morePanel').isVisible(), false);
  const generation = await request(page);
  assert.equal((await source()).source, 'hold');
  assert.equal((await freeze(page, generation)).process, undefined, 'a result-only sheet needs no timeline');
  await page.evaluate(generation => window.booth.setReviewState({
    generation, state: 'complete', verdict: 'correct', strength: '过程清晰。', nextStep: '最后可加一步检验。',
    hasQuestion: false, knowledgePoints: ['等价变形'], processDurationMs: 90000, hasTranscript: false
  }), generation);
  assert.equal(await page.locator('#reviewPhase').textContent(), '全程 · 1分30秒');
  assert.equal(await page.locator('#reviewTitle').textContent(), '作答正确');
  assert.ok(await page.locator('#reviewCopy').evaluate(copy => copy.scrollWidth <= copy.clientWidth));
  await page.locator('#toggleReview').press('Enter');
  assert.equal(await page.locator('#reviewDetails').isVisible(), false);
  await page.locator('#resumeReview').press('Enter');
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  await showTools(page);
  assert.equal(await listen.getAttribute('aria-pressed'), 'false', 'a new sheet must not silently restart audio');
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, `lesson-tools-${deviceScaleFactor}.png`) });
});

for (const localMic of [false, true]) test(`phone microphone sends muted WebRTC audio and restores the whiteboard preference (local mic: ${localMic})`, async t => {
  // Chromium can load an AudioWorklet outside the page's network interception.
  const server = createServer((request, response) => {
    if (request.url !== '/assets/lesson-audio-worklet.js') { response.writeHead(404).end(); return; }
    response.writeHead(200, { 'Content-Type': 'text/javascript' })
      .end(fs.readFileSync(path.join(root, 'lesson-audio-worklet.js')));
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => server.close());
  const origin = `http://127.0.0.1:${server.address().port}`;
  const config = { ...initialConfig(), online: true, relayUrl: 'https://videobooth.example.test/videobooth-connect',
    onlineServiceConfigured: true, iceRefreshUrl: '/api/desktop-ice' };
  const { page, context, signalMessages } = await environment(t, { desktopConfig: config, observeMedia: true, origin });
  await page.locator('#choosePhone').click();
  const phone = await context.newPage();
  // The phone stays in the foreground on a separate device while the teacher uses the whiteboard.
  await phone.addInitScript(() => Object.defineProperty(document, 'hidden', { get: () => false }));
  await phone.goto(`${origin}/phone?room=synthetic-room&join=synthetic-join`);
  await phone.getByText('白板展示中 · 仅画面静音').waitFor();
  assert.deepEqual(await phone.evaluate(() => window.__microphoneCalls), []);
  await page.bringToFront();
  const listen = page.locator('#listenLesson');
  const readPreference = () => page.evaluate(() => localStorage.getItem('iceclass.video-booth.listen-lesson'));
  if (localMic) {
    await showTools(page);
    await listen.click();
  }
  assert.equal(await readPreference(), null);
  const lastSource = source => page.waitForFunction(value => window.__messages.findLast(item =>
    item.type === 'lesson_audio_state')?.payload.source === value, source, { timeout: 7000 });
  if (localMic) await lastSource('local');
  await phone.bringToFront();
  await phone.evaluate(() => { window.__denyMicrophone = true; });
  await phone.locator('#phoneAudio').click();
  await phone.getByText('手机未能开启收音，画面继续展示。').waitFor();
  await phone.evaluate(() => { window.__denyMicrophone = false; });
  await phone.locator('#phoneAudio').click();
  await phone.getByText('白板展示中 · 手机收音中（不外放）').waitFor();
  await page.bringToFront();
  const explainMediaFailure = async error => {
    const media = side => side.evaluate(async () => ({
      hidden: document.hidden,
      audio: window.__audioContexts.map(context => context.state),
      worklets: window.__workletLoads,
      peers: await Promise.all(window.__mediaPeers.map(async peer => ({
        state: peer.connectionState,
        tracks: peer.getTransceivers().map(item => [item.receiver.track.kind, item.currentDirection,
          item.receiver.track.muted, item.sender.track?.readyState]),
        audioPackets: [...(await peer.getStats()).values()].filter(item => item.kind === 'audio')
          .map(item => [item.type, item.packetsSent ?? item.packetsReceived, item.totalAudioEnergy])
      })))
    }));
    const flags = signalMessages.map(item => item.payload).filter(payload => payload?.stage === 'phone-audio');
    throw new Error(`${error.message}\n${JSON.stringify(await Promise.all([media(page), media(phone)]))}\n${JSON.stringify(flags)}`);
  };
  await lastSource('phone').catch(explainMediaFailure);
  await page.waitForFunction(() => window.__messages.some(item =>
    item.type === 'lesson_audio_pcm' && atob(item.payload.pcm).length === 8000), null, { timeout: 7000 }).catch(explainMediaFailure);
  assert.equal(await page.locator('#video').evaluate(video => video.muted && video.srcObject.getVideoTracks().length === 1), true);
  assert.equal(await listen.getAttribute('aria-pressed'), 'true');
  assert.equal(await listen.getAttribute('aria-disabled'), 'true');
  assert.match(await listen.getAttribute('title'), /在手机上关闭/);
  assert.equal(await readPreference(), null);
  await phone.bringToFront();
  await phone.locator('#phoneAudio').click();
  await page.bringToFront();
  await lastSource(localMic ? 'local' : 'paused');
  assert.equal(await listen.getAttribute('aria-pressed'), String(localMic));
  assert.equal(await listen.getAttribute('aria-disabled'), 'false');
  assert.equal(await readPreference(), null);
  if (!localMic) assert.equal(await page.evaluate(() => window.__messages.some(item =>
    item.type === 'lesson_audio_state' && item.payload.source === 'local')), false);
  assert.equal(await page.locator('#stage.has-video').count(), 1);
  assert.deepEqual(await phone.evaluate(() => window.__microphoneCalls.at(-1)), {
    video: false, audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true }
  });
});
async function showTools(page) {
  const show = page.getByRole('button', { name: '显示展台工具栏' });
  if (await show.isVisible()) await show.press('Enter');
}
async function start(page, { clean = false } = {}) {
  await page.locator('#startCamera').click();
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  if (!clean) await showTools(page);
}
async function request(page) {
  await showTools(page);
  await page.locator('#requestReview').click();
  return page.evaluate(() => window.__messages.findLast(message => message.type === 'review_requested').payload.generation);
}
async function completeReview(page, generation) {
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete',
    verdict: 'correct', strength: '算式正确。', hasQuestion: false, knowledgePoints: [] }), generation);
}
async function freeze(page, generation, acceptHeldFrame = true) {
  return page.evaluate(payload => window.booth.freezeFrame(payload), { generation, acceptHeldFrame });
}
async function freezeWithTools(page, generation) {
  return page.evaluate(generation => window.booth.freezeFrame({
    generation, acceptHeldFrame: true, supportsReviewContext: true
  }), generation);
}
async function moreAction(page, id) {
  await showTools(page);
  await page.locator('#moreButton').click();
  if (id.startsWith('sample')) await page.locator('#comparisonTools').click();
  await page.locator('#' + id).click();
}
async function selectArea(page, from, to) {
  await page.mouse.move(...from);
  await page.mouse.down();
  await page.waitForTimeout(560);
  await page.mouse.move(...to, { steps: 5 });
  await page.mouse.up();
}
test('teacher mixed-subject example has one visible action, no PPT interruption and one screen of grounded feedback', async t => {
  const { page } = await environment(t, { width: 580, height: 440 });
  page.setDefaultTimeout(4000);
  await page.evaluate(() => { window.__writingSheet = 'mixed'; });
  await start(page, { clean: true });
  const buttons = () => page.locator('#toolbar button:visible').evaluateAll(nodes => nodes.map(n => n.id));
  assert.deepEqual(await buttons(), ['pauseVideo', 'requestReview', 'listenLesson', 'moreButton', 'stopVideo']);
  const capture = async name => {
    if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, name + '.png') });
  };
  await capture('demo-live');
  await page.locator('#requestReview').click();
  assert.deepEqual(await buttons(), ['moreButton', 'resumeReview', 'stopVideo']);
  const request = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload);
  const answer = await freezeWithTools(page, request.generation);
  assert.equal(answer.capturedAt, request.heldAnswer.capturedAt);
  assert.ok(answer.detail?.dataUrl.startsWith('data:image/jpeg;base64,'), 'the mixed sheet sends an actual local detail');
  assert.equal((await freeze(page, request.generation)).detail, undefined, 'legacy callers get only the original');
  await page.setViewportSize({ width: 1366, height: 768 });
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete',
    verdict: 'correct', strength: '3＋2＝5，计算正确。good 和 morning 的拼写也正确。',
    nextStep: '把问候语单独写成一句话，开头和结尾各要注意什么？',
    hasQuestion: false, knowledgePoints: ['整数加法', '英语问候语', '大小写与标点'] }), request.generation);
  assert.equal(await page.locator('#reviewCompare').isVisible(), false);
  assert.equal(await page.locator('#reviewCopy').evaluate(el => el.scrollHeight <= el.clientHeight + 1), true);
  assert.equal(await page.locator('#reviewKnowledge li:visible').count(), 3);
  assert.deepEqual(await buttons(), ['moreButton', 'resumeReview', 'stopVideo']);
  await capture('demo-feedback');
  await page.locator('#toggleReview').click();
  assert.equal(await page.locator('#reviewVerdict').isVisible(), false);
  await capture('demo-collapsed');
  await page.locator('#resumeReview').click();
  assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'review_requested').length), 1);
});
test('teacher controls keep a single-tap entry, cancel holds work, and dismissal is deliberate', async t => {
  const { page } = await environment(t, { width: 580, height: 440 });
  page.setDefaultTimeout(3500);
  await start(page, { clean: true });
  const direct = page.getByRole('button', { name: 'AI 点评', exact: true });
  assert.ok(await direct.isVisible(), 'review must be reachable without revealing controls');
  await direct.click();
  const generation = await page.evaluate(() => window.__messages.findLast(i => i.type === 'review_requested').payload.generation);
  const frame = await freezeWithTools(page, generation);
  assert.equal(await page.locator('#resumeReview').innerText(), '取消点评');
  assert.equal(await page.locator('#pauseVideo').isVisible(), false);
  await page.locator('#resumeReview').click();
  await rejectOld(page, generation);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
  const next = await request(page);
  await freezeWithTools(page, next);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete',
    verdict: 'uncertain', nextStep: '请靠近一些，让数字更清楚。', hasQuestion: false, knowledgePoints: [] }), next);
  assert.equal(await page.locator('#resumeReview').innerText(), '重新拍摄');
  assert.equal(await page.locator('#reviewCompare').isVisible(), false, 'blur is not a missing PPT');
  await page.locator('#toggleReview').click();
  assert.equal(await page.getByText('暂无法判断').isVisible(), false);
  assert.equal(await page.getByText('请靠近一些，让数字更清楚。').isVisible(), false);
  await moreAction(page, 'dismissReview');
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
  assert.equal(await page.evaluate(() => window.__messages.filter(i => i.type === 'review_requested').length), 2);
});
test('late acknowledgements of continue cannot release the next held work', async t => {
  const { page } = await environment(t);
  await start(page);
  const gen = await request(page);
  await freezeWithTools(page, gen);
  await completeReview(page, gen);
  await page.locator('#resumeReview').click();
  await page.locator('#pauseVideo').click();
  const nextPage = await page.locator('#frozenFrame').getAttribute('src');
  assert.ok(nextPage);
  const releases = () => page.evaluate(() => window.__messages.filter(i => i.type === 'frame_released').length);
  const before = await releases();
  await page.evaluate(() => {
    const payload = window.__messages.findLast(i => i.type === 'resume_requested').payload;
    window.booth.resumeReview(payload);
    window.booth.resumeReview(payload);
  });
  assert.equal(await releases(), before);
  assert.ok(await page.locator('#frozenFrame').getAttribute('src') === nextPage);
});
test('teacher can stop after losing the camera and cancelling a review of a held page', async t => {
  const { page } = await environment(t);
  await start(page);
  const frame = await freezeWithTools(page, await request(page));
  await page.evaluate(() => window.__captures.at(-1).getVideoTracks()[0].dispatchEvent(new Event('ended')));
  await page.locator('#resumeReview').click();
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
  assert.ok(await page.locator('#stopVideo').isEnabled());
  await page.locator('#stopVideo').click();
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), null);
});
test('Escape during a new drag keeps the previous confirmed crop instead of minimizing the workbench', async t => {
  const { page } = await environment(t, { width: 640, height: 480 });
  await start(page);
  await moreAction(page, 'selectFocus');
  const before = await page.locator('#focusBox').boundingBox();
  await page.mouse.move(106, 101); await page.mouse.down();
  await page.waitForTimeout(500); await page.mouse.move(350, 200);
  await page.keyboard.press('Escape'); await page.mouse.up();
  assert.ok(!await page.evaluate(() => window.__messages.some(i => i.type === 'window' && i.payload.action === 'minimize')));
  assert.deepEqual(await page.locator('#focusBox').boundingBox(), before);
});
test('teacher long press sets an upright bounded focus without losing the full frozen PNG or spending a review', async t => {
  const { page } = await environment(t, { width: 800, height: 480 });
  page.setDefaultTimeout(4000);
  await start(page, { clean: true });
  // The 640x480 source has an 80px margin on each side in this window.
  await selectArea(page, [240, 120], [560, 360]);
  assert.ok(await page.locator('#frozenFrame').isVisible(), 'a long press freezes in place');
  assert.ok(await page.locator('#focusBox').isVisible());
  assert.equal(await page.evaluate(() => window.__messages.some(m => m.type === 'review_requested')), false);
  const original = await page.locator('#frozenFrame').getAttribute('src');
  const generation = await request(page);
  await assert.rejects(freeze(page, generation, true), /更新教室端/);
  const answer = await freezeWithTools(page, generation);
  assert.equal(answer.dataUrl, original);
  assert.deepEqual(answer.focus, { x: 160, y: 120, width: 320, height: 240 });
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete', verdict: 'correct',
    strength: '这一步成立。', hasQuestion: false, knowledgePoints: ['加法'] }), generation);
  await moreAction(page, 'dismissReview');
  await page.mouse.click(160, 200);
  assert.equal(await page.locator('#focusBox').isVisible(), false);
  const second = await request(page);
  assert.equal((await freezeWithTools(page, second)).focus, undefined);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), original);
});
test('teacher focus follows viewport zoom, is keyboard accessible and cannot survive a new sheet', async t => {
  const { page } = await environment(t, { width: 640, height: 480 });
  page.setDefaultTimeout(3500);
  await start(page);
  await page.locator('#stage').press('+');
  await selectArea(page, [160, 120], [480, 360]);
  assert.ok(await page.locator('#focusBox').isVisible());
  const frame = await freezeWithTools(page, await request(page));
  assert.deepEqual(frame.focus, { x: 192, y: 144, width: 256, height: 192 });
  await page.locator('#resumeReview').click();
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('#focusBox').isVisible(), false);
  await moreAction(page, 'selectFocus');
  const box = page.locator('#focusBox');
  const before = await box.boundingBox();
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('Shift+ArrowDown');
  const after = await box.boundingBox();
  assert.ok(after.x > before.x && after.height > before.height);
  await page.keyboard.press('Enter');
  assert.ok(await box.isVisible());
  await page.locator('#pauseVideo').click();
  assert.equal(await box.isVisible(), false);
});
test('teacher comparison is explicit, cropped when selected, absent on normal reviews and erased on stop', async t => {
  const { page } = await environment(t, { width: 640, height: 480 });
  page.setDefaultTimeout(4000);
  await start(page);
  await selectArea(page, [80, 80], [400, 240]);
  assert.ok(await page.locator('#focusBox').isVisible());
  await moreAction(page, 'sampleSave');
  assert.equal(await page.evaluate(() => window.__messages.some(i => i.type === 'review_requested')), false);
  await page.locator('#pauseVideo').click();
  await showTools(page);
  await page.locator('#pauseVideo').click();
  const normal = await freezeWithTools(page, await request(page));
  assert.equal(normal.comparisons, undefined);
  await page.locator('#resumeReview').click();
  await moreAction(page, 'sampleCompare');
  const gen = await page.evaluate(() => window.__messages.findLast(i => i.type === 'review_requested').payload.generation);
  const comparison = await freezeWithTools(page, gen);
  assert.equal(comparison.comparisons.length, 1);
  assert.equal(comparison.comparisons[0].width, 320);
  assert.equal(comparison.comparisons[0].height, 160);
  assert.match(comparison.comparisons[0].dataUrl, /^data:image\/jpeg;base64,/);
  assert.ok(Buffer.from(comparison.comparisons[0].dataUrl.split(',')[1], 'base64').length <= 128 * 1024);
  assert.equal(comparison.dataUrl, normal.dataUrl);
  await assert.rejects(freeze(page, gen), /更新教室端/, 'a second request cannot retrieve context as a legacy host');
  assert.equal(await page.evaluate(() => JSON.stringify([localStorage, sessionStorage, window.__messages]).includes('data:image/')), false);
  await page.locator('#stopVideo').click();
  await start(page);
  await page.locator('#moreButton').click();
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, 'more-controls.png') });
  await page.locator('#comparisonTools').click();
  assert.ok(await page.locator('#sampleCompare').isDisabled());
  assert.ok(await page.locator('#sampleClear').isDisabled());
});
test('three saved samples leave the fourth sheet available for comparison and expire without interrupting review', async t => {
  const { page } = await environment(t, { width: 640, height: 480 });
  page.setDefaultTimeout(5000);
  await page.clock.install();
  await page.evaluate(() => { window.__writingSheet = 11; });
  await start(page);
  for (let i = 1; i <= 3; ++i) {
    await moreAction(page, 'sampleSave');
    assert.match(await page.locator('#sampleBack').textContent(), new RegExp(i + ' / 3'));
    assert.ok(await page.locator('#sampleSave').isDisabled());
    // Wait for the new sheet's ink in the video, independent of the host's frame rate.
    await page.evaluate(step => { window.__writingSheet = step; }, 11 + i);
    await page.locator('#pauseVideo').click();
    await page.locator('#frozenFrame').waitFor({ state: 'hidden' });
    await page.waitForFunction(y => {
      const line = document.createElement('canvas');
      line.width = 116; line.height = 40;
      const ctx = line.getContext('2d');
      ctx.drawImage(document.getElementById('video'), 60, y - 32, 116, 40, 0, 0, 116, 40);
      return ctx.getImageData(0, 0, 116, 40).data.some((v, n) => n % 4 === 0 && v < 100);
    }, [212, 272, 332][i - 1]);
  }
  await showTools(page);
  await page.locator('#pauseVideo').click();
  await page.locator('#moreButton').click();
  await page.locator('#comparisonTools').click();
  assert.ok(await page.locator('#sampleSave').isDisabled(), 'the fourth sheet stays current');
  assert.ok(await page.locator('#sampleCompare').isEnabled());
  assert.equal(await page.evaluate(() => window.__messages.some(m => m.type === 'review_requested')), false);
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, 'comparison-full.png') });
  await page.locator('#sampleCompare').click();
  const gen = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload.generation);
  const frame = await freezeWithTools(page, gen);
  assert.equal(frame.comparisons.length, 3);
  assert.equal(new Set(frame.comparisons.map(item => item.dataUrl)).size, 3);
  assert.match(frame.dataUrl, /^data:image\/png;base64,/);
  await page.clock.fastForward('44:00');
  assert.match(await page.locator('#sampleBack').textContent(), /3 \/ 3/);
  await page.clock.fastForward('01:01');
  assert.match(await page.locator('#sampleBack').textContent(), /3 \/ 3/, 'do not discard an in-flight review');
  await completeReview(page, gen);
  await page.clock.fastForward('00:31');
  assert.match(await page.locator('#sampleBack').textContent(), /0 \/ 3/);
  assert.ok(await page.locator('#sampleClear').isDisabled());
  assert.ok(await page.locator('#sampleCompare').isDisabled());
  assert.ok(await page.locator('#frozenFrame').isVisible(), 'expiry keeps the current sheet frozen');
  assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'review_requested').length), 1);
});
async function rejectOld(page, generation) {
  assert.deepEqual(await page.evaluate(generation => ['freezeFrame', 'resumeReview', 'setReviewState'].map(name => {
    try { window.booth[name]({ generation, state: 'complete', verdict: 'correct', strength: '旧结论', knowledgePoints: ['因式分解'] }); return false; }
    catch (error) { return /失效/.test(error.message); }
  }), generation), [true, true, true]);
}
test('opt-in capture, synchronous bridge, frozen image, manual continuation and stale generations', async t => {
  const { page, requests } = await environment(t);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  assert.equal(requests.filter(url => url.includes('preparation')).length, 0);
  assert.equal(await page.locator('video').count(), 1);
  assert.equal(await page.locator('#empty').isVisible(), true);
  await start(page); const generation = await request(page);
  await assert.rejects(freeze(page, generation, false), /确认当前定格作答/);
  const frame = await freeze(page, generation);
  assert.equal(await page.locator('#stage.is-frozen').count(), 1);
  assert.equal(await page.locator('#reviewPhase').textContent(), '分析中…');
  assert.equal(frame.width, 640); assert.equal(frame.height, 480); assert.equal(frame.generation, generation);
  assert.ok(Number.isSafeInteger(frame.capturedAt)); assert.ok(Buffer.from(frame.dataUrl.split(',')[1], 'base64').length <= 2 * 1024 * 1024);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete', verdict: 'correct', strength: '因式分解正确。', nextStep: '继续保持清晰的步骤。', knowledgePoints: ['因式分解'] }), generation);
  assert.equal(await page.locator('#reviewTitle').textContent(), '作答正确');
  assert.equal(await page.locator('#reviewVerdict').getAttribute('data-tone'), 'correct');
  assert.equal(await page.locator('#reviewVerdict use').getAttribute('href'), '#i-check');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
  assert.equal(await page.locator('#resumeReview').isVisible(), true);
  await page.locator('#resumeReview').click(); await rejectOld(page, generation);
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  await page.evaluate(() => window.booth.stop());
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended');
});
test('pause and review use identical transformed pixels, no transformed frozen image twice', async t => {
  const { page } = await environment(t); await start(page);
  await page.locator('#moreButton').click(); await page.locator('#rotateVideo').click();
  await page.locator('#moreButton').click(); await page.locator('#mirrorVideo').click();
  await page.locator('#pauseVideo').click(); const paused = await page.locator('#frozenFrame').getAttribute('src');
  await page.evaluate(() => { window.__synthRunning = false; });
  await page.waitForFunction(() => document.getElementById('status').textContent.includes('画面已中断'));
  const generation = await request(page), frame = await freeze(page, generation, true);
  const { heldAnswer } = await page.evaluate(() => window.__messages.findLast(message => message.type === 'review_requested').payload);
  assert.equal(frame.capturedAt, heldAnswer.capturedAt);
  assert.ok(heldAnswer.selectedAt - heldAnswer.capturedAt > 2000);
  assert.equal(frame.dataUrl, paused); assert.equal(frame.width, 480); assert.equal(frame.height, 640); assert.equal(frame.rotation, 90); assert.equal(frame.mirrored, true);
  assert.equal(await page.locator('#frozenFrame').evaluate(node => getComputedStyle(node).transform), 'none');
  assert.equal(await page.locator('#rotateVideo').isDisabled(), true);
  await completeReview(page, generation);
  await page.locator('#resumeReview').click(); await rejectOld(page, generation);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), paused, 'a stalled local camera retains the last work');
  await page.evaluate(() => { window.__synthRunning = true; });
  await page.waitForFunction(() => !document.getElementById('rotateVideo').disabled);
  assert.equal(await page.locator('#frozenFrame').isVisible(), false, 'a single tap resumes when the local camera recovers');
  await showTools(page); await page.locator('#moreButton').click(); await page.locator('#rotateVideo').click();
});
test('managed camera handoff ignores a cancelled grant and releases only the shared camera', async t => {
  const { page } = await environment(t);
  await page.evaluate(() => { window.nativeBooth = { cameraHandoff: true }; });
  const requestAt = index => page.waitForFunction(index => window.__messages.filter(m => m.type === 'camera_requested')[index]?.payload, index)
    .then(handle => handle.jsonValue());
  const settled = id => page.waitForFunction(id => window.__messages.some(m => m.type === 'camera_settled' && m.payload.id === id), id);
  await page.locator('#startCamera').click();
  const first = await requestAt(0);
  assert.equal(first.label, '合成摄像头');
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  await page.evaluate(() => window.booth.stop());
  await settled(first.id);
  await page.evaluate(({ id }) => window.booth.cameraAccess({ id, released: true }), first);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);

  await page.locator('#startCamera').click();
  const second = await requestAt(1);
  await page.evaluate(({ id }) => window.booth.cameraAccess({ id, released: true }), second);
  await settled(second.id);
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  assert.deepEqual(await page.evaluate(() => window.booth.releaseLocalCamera({ label: '另一台 USB' })), { released: false });
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'live');
  assert.deepEqual(await page.evaluate(() => window.booth.releaseLocalCamera({ label: '合成摄像头' })), { released: true });
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended');
});
const onboard = { id: 'onboard-webview-id', label: '内置摄像头' };
const usb = { id: 'usb-webview-id', label: 'USB 高拍仪' };
async function hostedMessage(page, type, index) {
  const handle = await page.waitForFunction(({ type, index }) => window.__messages.filter(m => m.type === type)[index]?.payload, { type, index });
  return handle.jsonValue();
}
async function replyWithDevices(page, id, devices, error) {
  await page.evaluate(reply => window.booth.cameraDevices(reply), { id, devices, error });
}
test('host camera discovery keeps selection by ID and reports refresh, unplug and empty states without capture', async t => {
  const { page } = await environment(t, { width: 360, height: 280 });
  await page.evaluate(() => { window.nativeBooth = { hostCamera: true }; });
  await page.locator('#chooseCamera').press('Enter');
  const first = await hostedMessage(page, 'list_cameras', 0);
  assert.equal(await page.locator('#localSource').evaluate(el => el === document.activeElement), true);
  assert.equal(await page.locator('#cameraStatus').textContent(), '正在查找摄像头…');
  const picker = page.locator('#cameraSelect');
  const refresh = page.locator('#refreshDevices');
  const longLabel = '教室后排外接超高清实物展示专用摄像头'.repeat(4);
  await replyWithDevices(page, first.id, [onboard, usb, { id: 'long-camera-id', label: longLabel }]);
  await picker.selectOption('long-camera-id');
  const connect = page.getByRole('button', { name: '开始展示 ' + longLabel, exact: true });
  assert.equal(await connect.getAttribute('title'), '开始展示 ' + longLabel);
  assert.equal(await connect.locator('#connectCameraCaption').evaluate(caption => {
    const { whiteSpace, textOverflow, overflow } = getComputedStyle(caption);
    return whiteSpace === 'nowrap' && textOverflow === 'ellipsis' && overflow === 'hidden' && caption.scrollWidth > caption.clientWidth;
  }), true, 'long camera name uses visual ellipsis and retains its full accessible name');
  await picker.selectOption({ label: usb.label });
  assert.equal(await page.locator('#connectCamera').textContent(), '开始展示 USB 高拍仪');
  assert.equal(await page.locator('#startCamera').getAttribute('aria-label'), '打开 USB 高拍仪');
  await refresh.press('Enter');
  const second = await hostedMessage(page, 'list_cameras', 1);
  await replyWithDevices(page, first.id, []);
  assert.equal(await picker.inputValue(), usb.id);
  assert.equal(await refresh.getAttribute('aria-disabled'), 'true');
  await replyWithDevices(page, second.id, [usb, onboard]);
  assert.equal(await picker.inputValue(), usb.id);
  assert.equal(await refresh.evaluate(el => el === document.activeElement), true);

  await refresh.press('Enter');
  const failed = await hostedMessage(page, 'list_cameras', 2);
  await replyWithDevices(page, failed.id, null, '无法读取摄像头名称，请检查摄像头权限后刷新。');
  assert.match(await page.locator('#cameraStatus.error').textContent(), /摄像头权限/);
  assert.equal(await picker.inputValue(), usb.id);
  await refresh.press('Enter');
  const unplugged = await hostedMessage(page, 'list_cameras', 3);
  await replyWithDevices(page, unplugged.id, [onboard]);
  assert.match(await page.locator('#cameraStatus.error').textContent(), /所选摄像头已不可用/);
  assert.equal(await picker.inputValue(), '');
  assert.equal(await page.locator('#connectCamera').textContent(), '开始展示');
  assert.equal(await page.locator('#startCamera').textContent(), '打开摄像头');
  await refresh.press('Enter');
  const empty = await hostedMessage(page, 'list_cameras', 4);
  await replyWithDevices(page, empty.id, []);
  assert.match(await page.locator('#cameraStatus.error').textContent(), /未找到可用摄像头/);
  assert.equal(await picker.locator('option').count(), 1);

  await page.locator('#phoneSource').click();
  await page.locator('#localSource').click();
  const back = await hostedMessage(page, 'list_cameras', 5);
  await replyWithDevices(page, back.id, [onboard, usb]);
  assert.equal(await page.locator('#cameraStatus.error').count(), 0);
  assert.deepEqual(await page.evaluate(() => [
    window.__cameraCalls, window.__cameraEnumerations, document.getElementById('video').srcObject,
    window.__messages.filter(m => /^camera_(requested|settled|stopped)$/.test(m.type)).length
  ]), [0, 0, null, 0]);
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, 'hosted-camera-picker-360x280.png') });
});
test('a placed booth restores its saved USB choice without requesting capture', async t => {
  const { page } = await environment(t, { preparedFloat: true });
  await page.evaluate(camera => localStorage.setItem('iceclass.video-booth.camera-preferences',
    JSON.stringify([{ ...camera, rotation: 90, mirrored: true }])), usb);
  await page.reload();
  await page.waitForFunction(() => window.booth?.ready);
  await page.evaluate(() => { window.booth.restoreCameraPreference(); window.booth.restoreCameraPreference(); });
  const list = await hostedMessage(page, 'list_cameras', 0);
  const renamed = { ...usb, label: '教室 USB 高拍仪' };
  await replyWithDevices(page, list.id, [onboard, { id: 'another-usb', label: usb.label }, renamed]);
  assert.equal(await page.locator('#startCamera').getAttribute('aria-label'), '打开 ' + renamed.label);
  assert.deepEqual(await page.evaluate(() => [
    window.__messages.filter(m => m.type === 'list_cameras').length,
    window.__messages.filter(m => m.type === 'camera_requested').length, window.__cameraCalls, document.activeElement?.id
  ]), [1, 0, 0, 'startCamera']);
  await page.evaluate(() => {
    document.getElementById('startCamera').addEventListener('click', () => performance.mark('test-camera-start'), { capture: true, once: true });
    const bridge = window.chrome.webview, post = bridge.postMessage;
    bridge.postMessage = message => {
      if (message.type === 'camera_requested') performance.measure('test-hosted-offer', 'test-camera-start');
      post.call(bridge, message);
    };
  });
  await page.keyboard.press('Enter');
  assert.equal((await hostedMessage(page, 'camera_requested', 0)).deviceId, renamed.id);
  t.diagnostic('Local SDP offer after click: ' + await page.evaluate(() => Math.round(performance.getEntriesByName('test-hosted-offer')[0].duration)) + ' ms');
});
test('placement waits for a manual camera start, supports a refreshed USB selection and releases a disconnected stream', async t => {
  const { page } = await environment(t, { preparedFloat: true });
  assert.deepEqual(await page.evaluate(() => [
    document.body.classList.contains('floating'), window.__messages.some(m => m.type === 'camera_requested'), window.__cameraCalls,
    document.activeElement?.id
  ]), [true, false, 0, 'startCamera']);
  await page.keyboard.press('Enter');
  const first = await hostedMessage(page, 'camera_requested', 0);
  assert.match(first.offer, /a=recvonly/);
  assert.equal(first.deviceId, '');
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  const assertCameraError = async message => {
    await page.waitForFunction(message => document.querySelector('#status.error')?.textContent === message, message);
    assert.equal(await page.locator('#status').evaluate(node => getComputedStyle(node).clipPath), 'none');
    assert.equal(await page.locator('#startCamera').isEnabled(), true);
  };
  const denied = 'Windows 未允许教室端使用摄像头。';
  await page.evaluate(({ id, error }) => window.booth.cameraAccess({ id, error }), { id: first.id, error: denied });
  await assertCameraError(denied);
  await page.locator('#startCamera').click();
  const missing = await hostedMessage(page, 'camera_requested', 1);
  const noCamera = '没有找到摄像头。接入摄像头后重试。';
  await page.evaluate(({ id, error }) => window.booth.cameraAccess({ id, error }), { id: missing.id, error: noCamera });
  await assertCameraError(noCamera);
  await page.locator('#chooseCamera').click();
  const list = await hostedMessage(page, 'list_cameras', 0);
  await replyWithDevices(page, list.id, [onboard, usb]);
  await page.locator('#refreshDevices').click();
  const refreshed = await hostedMessage(page, 'list_cameras', 1);
  await replyWithDevices(page, refreshed.id, [usb, onboard]);
  await page.locator('#cameraSelect').selectOption({ label: usb.label });
  assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'camera_requested').length), 2);
  await page.locator('#connectCamera').click();
  const second = await hostedMessage(page, 'camera_requested', 2);
  assert.equal(second.deviceId, usb.id);
  assert.equal(second.label, usb.label);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  await page.evaluate(async ({ id, offer }) => {
    const peer = window.__hostPeer = new RTCPeerConnection();
    const stream = await navigator.mediaDevices.getUserMedia({ video: true });
    await peer.setRemoteDescription({ type: 'offer', sdp: offer });
    peer.addTrack(stream.getVideoTracks()[0], stream);
    await peer.setLocalDescription(await peer.createAnswer());
    if (peer.iceGatheringState !== 'complete') await new Promise(resolve => {
      const timer = setTimeout(finish, 2000);
      function finish() { clearTimeout(timer); peer.removeEventListener('icegatheringstatechange', check); resolve(); }
      function check() { if (peer.iceGatheringState === 'complete') finish(); }
      peer.addEventListener('icegatheringstatechange', check);
    });
    window.booth.cameraAccess({ id, capture: { sdp: peer.localDescription.sdp, label: 'USB 高拍仪', canSample: true } });
  }, second);
  await page.waitForFunction(() => !document.getElementById('pauseVideo').disabled);
  assert.equal(await page.locator('#sourceName').textContent(), usb.label);
  await page.evaluate(() => { window.__hostDiagnostics = window.booth.diagnostics(); });
  const sample = await hostedMessage(page, 'camera_stats', 0);
  assert.equal(sample.id, second.id);
  const stats = await page.evaluate(sample => {
    window.booth.cameraStats({ ...sample, sampleId: 'old', stats: { qualityLimitationReason: 'cpu' } });
    window.booth.cameraStats({ ...sample, stats: { qualityLimitationReason: 'none', implementation: 'fixture encoder',
      frameWidth: 640, frameHeight: 480, h264ProfileLevelId: '42E01F', fps: '192.0.2.10', nackCount: -1 } });
    return window.__hostDiagnostics;
  }, sample);
  assert.equal(stats.source, 'host-camera');
  assert.equal(stats.qualityLimitationReason, 'none');
  assert.equal(stats.encoderImplementation, 'fixture encoder');
  assert.deepEqual([stats.senderFrameWidth, stats.senderFrameHeight, stats.senderH264ProfileLevelId, stats.senderFps, stats.senderNackCount],
    [640, 480, '42e01f', null, null]);
  await page.evaluate(id => window.booth.cameraAccess({ id, error: '过期错误' }), first.id);
  assert.equal(await page.locator('#pauseVideo').isEnabled(), true);
  await page.evaluate(() => { window.__liveHostedStream = document.getElementById('video').srcObject; });
  await page.waitForFunction(() => document.getElementById('sourcePanel').hidden);
  await page.getByRole('button', { name: '显示展台工具栏' }).click();
  await moreAction(page, 'sourceButton');
  const whileLive = await hostedMessage(page, 'list_cameras', 2);
  await replyWithDevices(page, whileLive.id, [usb, onboard]);
  const settledBeforeRefresh = await page.evaluate(() => window.__messages.filter(m => /^camera_(requested|settled|stopped)$/.test(m.type)).length);
  await page.locator('#refreshDevices').click();
  const refresh = await hostedMessage(page, 'list_cameras', 3);
  await replyWithDevices(page, refresh.id, [onboard, usb]);
  assert.equal(await page.locator('#cameraSelect').inputValue(), usb.id);
  assert.deepEqual(await page.evaluate(() => [
    window.__liveHostedStream === document.getElementById('video').srcObject, window.__cameraCalls, window.__cameraEnumerations,
    window.__messages.filter(m => /^camera_(requested|settled|stopped)$/.test(m.type)).length
  ]), [true, 1, 0, settledBeforeRefresh]);
  await page.evaluate(id => {
    window.__captures.at(-1).getTracks().forEach(track => track.stop());
    window.__hostPeer.close();
    window.booth.cameraAccess({ id, error: '教室端摄像头已断开，请重试。' });
  }, second.id);
  await page.waitForFunction(id => !document.getElementById('video').srcObject &&
    window.__messages.some(m => m.type === 'camera_stopped' && m.payload.id === id), second.id);
  await assertCameraError('教室端摄像头已断开，请重试。');
});
test('two seconds without decoded frames preserves held work, cancels explicitly, and invalidates unheld live video once', async t => {
  const { page } = await environment(t); await start(page); const generation = await request(page); const held = await freeze(page, generation);
  const ratios = () => page.evaluate(() => window.__messages.filter(message =>
    message.type === 'window' && message.payload.action === 'picture_aspect').map(message => message.payload.ratio));
  const before = await ratios();
  await page.evaluate(() => { window.__synthRunning = false; });
  await page.waitForFunction(() => document.getElementById('status').textContent.includes('画面已中断'));
  assert.equal((await freeze(page, generation)).dataUrl, held.dataUrl);
  await page.locator('#resumeReview').click();
  await rejectOld(page, generation);
  await page.evaluate(() => { window.__synthRunning = true; });
  await page.waitForFunction(() => document.getElementById('video').getVideoPlaybackQuality().totalVideoFrames > 0);
  await page.locator('#pauseVideo').click();
  await page.waitForFunction(() => document.getElementById('frozenFrame').hidden);
  const count = await page.evaluate(() => window.__messages.filter(message => message.type === 'review_invalidated').length + 1);
  await page.evaluate(() => { window.__synthRunning = false; });
  await page.waitForFunction(() => document.getElementById('status').textContent.includes('画面已中断'));
  await page.evaluate(() => { window.__synthRunning = true; });
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'review_invalidated').length), count);
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  assert.deepEqual(await ratios(), before);
  await page.evaluate(() => window.booth.stop());
  assert.equal((await ratios()).at(-1), 0);
});
test('permissions, no devices, track end and canceled pending camera remain recoverable', async t => {
  const { page } = await environment(t);
  for (const [name, text] of [['NotAllowedError', '权限未获允许'], ['NotFoundError', '没有找到摄像头']]) {
    await page.evaluate(name => { window.__cameraError = name; }, name);
    await page.locator('#startCamera').click(); await page.waitForFunction(text => document.getElementById('status').textContent.includes(text), text);
    assert.equal(await page.locator('#startCamera').isEnabled(), true);
  }
  await page.evaluate(() => { window.__cameraError = null; window.__delayCamera = true; });
  await page.locator('#startCamera').click(); await page.waitForFunction(() => !!window.__resolveCamera);
  await page.evaluate(() => { window.booth.stop(); window.__resolveCamera(); });
  await page.waitForFunction(() => window.__captures.at(-1).getVideoTracks()[0].readyState === 'ended');
  await page.evaluate(() => { window.__delayCamera = false; }); await start(page);
  const generation = await request(page); const saved = await freeze(page, generation);
  await page.evaluate(() => window.__captures.at(-1).getVideoTracks()[0].dispatchEvent(new Event('ended')));
  assert.match(await page.locator('#status').textContent(), /已断开/);
  assert.equal((await freeze(page, generation)).dataUrl, saved.dataUrl);
  await page.locator('#stopVideo').click();
  await rejectOld(page, generation);
});
function preparationAttempts(page) {
  return page.evaluate(() => window.__messages.filter(message => message.type === 'prepare_phone').length);
}
test('phone selection releases the local camera and allows manual retry after auto preparation fails', async t => {
  const env = await environment(t), { page } = env; await start(page);
  const generation = await request(page); await freeze(page, generation);
  assert.equal(await preparationAttempts(page), 0);
  await moreAction(page, 'sourceButton'); await page.locator('#phoneSource').click();
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended'); await rejectOld(page, generation);
  assert.equal(await page.getByRole('button', { name: '正在准备…' }).isDisabled(), true);
  assert.equal(await preparationAttempts(page), 1);
  await page.evaluate(() => window.booth.setNativeStatus('手机连接准备失败：合成网络错误'));
  const retry = page.getByRole('button', { name: '重试', exact: true });
  assert.equal(await retry.isEnabled(), true);
  assert.match(await page.locator('#phoneStatus').textContent(), /准备失败.*合成网络错误/);
  assert.equal(await page.locator('#cameraFigure').isVisible(), false);
  // Revisiting the phone tab after a failure leaves retry in the teacher's control.
  await page.locator('#localSource').click();
  await page.locator('#phoneSource').click();
  assert.equal(await retry.isEnabled(), true);
  assert.equal(await preparationAttempts(page), 1);
  await retry.click();
  assert.equal(await preparationAttempts(page), 2);
  assert.equal(await page.getByRole('button', { name: '正在准备…' }).isDisabled(), true);
  env.setConfig({ ...env.getConfig(), equipment: { certificateReady: true }, joinUrl: 'http://127.0.0.1/phone?room=second', room: 'second' });
  await page.evaluate(() => window.booth.setNativeStatus('手机连接已准备，请扫码。'));
  await page.waitForFunction(() => document.getElementById('phoneQr').naturalWidth > 0);
  const image = new URL(await page.locator('#phoneQr').getAttribute('src'));
  assert.match(image.searchParams.get('revision'), /^\d+$/);
  assert.equal(image.searchParams.has('join'), false);
  env.failConfig(true); await page.waitForFunction(() => document.getElementById('phoneStatus').textContent.includes('未能更新'));
  assert.equal(await page.locator('#cameraFigure').isVisible(), false);
});
test('the phone tab automatically prepares one online QR with Wi-Fi and 5G copy', async t => {
  const desktopConfig = { ...initialConfig(), onlineServiceConfigured: true,
    equipment: { certificateReady: true }, connection: { ready: true, ssid: '测试 Wi-Fi' } };
  const env = await environment(t, { desktopConfig }), { page, requests, sockets } = env;
  await page.clock.install();
  assert.equal(await preparationAttempts(page), 0);
  await page.locator('#choosePhone').press('Enter');
  assert.equal(await preparationAttempts(page), 1);
  assert.equal(await page.locator('#phoneStatus').textContent(), '正在生成二维码…');
  assert.equal(await page.locator('#cameraFigure').isVisible(), false);
  await page.clock.runFor(4300);
  assert.equal(await preparationAttempts(page), 1);
  const error = '手机连接准备失败：当前电脑无法连接在线展台服务。请检查网络后点重试。本地 USB 摄像头仍可使用。';
  await page.evaluate(message => window.booth.setNativeStatus(message), error);
  assert.equal(await page.locator('#phoneStatus').textContent(), error);
  assert.equal(await page.locator('#phoneStatus').getAttribute('role'), 'status');
  assert.equal(await page.locator('#status.error').count(), 0);
  await page.locator('#localSource').press('Enter');
  assert.equal(await page.locator('#phoneStatus').isVisible(), false);
  assert.equal(await page.locator('#status.error').count(), 0);
  await page.locator('#phoneSource').press('Enter');
  assert.equal(await page.locator('#phoneStatus').textContent(), error);
  assert.equal(requests.includes('/api/qr') || requests.includes('/api/wifi-qr'), false);
  await page.getByRole('button', { name: '重试', exact: true }).press('Enter');
  assert.equal(await preparationAttempts(page), 2);
  const relayUrl = 'https://videobooth.example.test/videobooth-connect';
  const next = { ...desktopConfig, relayUrl, localOnly: false, room: 'online-room',
    joinUrl: relayUrl + '/phone?room=online-room&join=online-key' };
  env.setConfig(next);
  await page.evaluate(next => window.booth.setNativeStatus('手机连接已准备，请扫码。', next), next);
  await page.waitForFunction(() => document.getElementById('phoneQr').naturalWidth > 0);
  await page.waitForFunction(() => document.getElementById('status').textContent.includes('等待手机扫码'));
  sockets.get('viewer').send(JSON.stringify({ type: 'peer', present: false }));
  await page.clock.runFor(100);
  assert.equal(await page.locator('#status.error').count(), 0);
  const refresh = page.getByRole('button', { name: '刷新二维码', exact: true });
  assert.equal(await refresh.evaluate(button => button.classList.contains('secondary') && !button.classList.contains('primary') && !button.classList.contains('wide')), true);
  assert.equal(await page.locator('#phoneStatus').textContent(), '微信或相机扫码，手机可用 Wi-Fi 或 5G。');
  assert.equal(await page.locator('#phonePanel figure:visible').count(), 1);
  assert.equal(await page.locator('#cameraFigure figcaption').isVisible(), false);
  assert.equal(await page.locator('#qrSteps').isVisible(), false);
  assert.equal(await page.locator('#wifiFigure').isVisible(), false);
  assert.equal(requests.includes('/api/wifi-qr'), false);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  await page.keyboard.press('Escape');
  await page.locator('#choosePhone').press('Enter');
  assert.equal(await page.locator('#cameraFigure').isVisible(), true);
  assert.equal(await preparationAttempts(page), 2);
  await page.setViewportSize({ width: 360, height: 280 });
  if (!(await refresh.isVisible())) await page.locator('#choosePhone').press('Enter');
  assert.ok(await inFirstView(page, 'preparePhone'));
  assert.ok(await inFirstView(page, 'phoneQr', 152));
  await refresh.press('Enter');
  assert.equal(await preparationAttempts(page), 3);
  assert.equal(await page.locator('#cameraFigure').isVisible(), false);
});
test('a broken QR stays hidden until the connection changes, with a short cache revision', async t => {
  const config = { ...initialConfig(), equipment: { certificateReady: true }, joinUrl: 'http://127.0.0.1/setup?value=' + 'a'.repeat(2300),
    connection: { ready: true, ssid: '测试 Wi-Fi' } };
  const env = await environment(t, { desktopConfig: config }), { page, context } = env;
  const primaryRequests = [];
  let fail = true;
  await context.route(url => url.pathname === '/api/qr', async route => {
    primaryRequests.push(route.request().url());
    if (fail) await route.fulfill({ status: 404 });
    else await route.fallback();
  });
  await page.locator('#choosePhone').click();
  await page.locator('#phoneStatus').filter({ hasText: '二维码未能加载' }).waitFor();
  assert.equal(await page.locator('#phoneQr').getAttribute('src'), null);
  for (let count = 0; count < 2; count++) {
    const polled = page.waitForResponse(response => new URL(response.url()).pathname === '/api/desktop');
    if (!count) await page.evaluate(() => window.booth.setNativeStatus('无法读取其他摄像头。'));
    await polled;
  }
  assert.equal(primaryRequests.length, 1, primaryRequests.join('\n'));
  fail = false;
  env.setConfig({ ...config, connection: { ...config.connection, ssid: '教师 Wi-Fi' } });
  await page.waitForFunction(() => document.getElementById('phoneQr').naturalWidth > 0 && !document.getElementById('cameraFigure').hidden);
  const revision = new URL(await page.locator('#phoneQr').getAttribute('src')).searchParams.get('revision');
  assert.match(revision, /^\d{1,4}$/);
  assert.equal(primaryRequests.length, 2, primaryRequests.join('\n'));
});
test('online QR stays open until a presented frame and a delayed frame clears the timeout', async t => {
  const env = await environment(t, { width: 360, height: 280, desktopConfig: {
    ...initialConfig(), online: true, relayUrl: 'https://videobooth.example.test/videobooth-connect',
    onlineServiceConfigured: true, iceRefreshUrl: '/api/desktop-ice'
  } });
  const { page, context, requests } = env;
  await page.clock.install();
  await page.evaluate(() => {
    const requestFrame = HTMLVideoElement.prototype.requestVideoFrameCallback;
    HTMLVideoElement.prototype.requestVideoFrameCallback = function(callback) {
      if (this.id !== 'video' || window.__presentFrame) return requestFrame.call(this, callback);
      window.__releaseFrame = () => { window.__presentFrame = true; requestFrame.call(this, callback); };
      return -1;
    };
  });
  await page.locator('#choosePhone').click();
  await page.locator('#cameraFigure').waitFor();
  const phone = await context.newPage();
  await phone.goto('http://127.0.0.1/phone?room=synthetic-room&join=synthetic-join');
  await page.waitForFunction(() => document.getElementById('video').currentTime > 0);
  assert.equal(await page.locator('#cameraFigure').isVisible(), true, 'track and playback are not the first presented frame');
  assert.equal(await phone.locator('#phoneOnBoard').isVisible(), false);
  await page.clock.fastForward(11500);
  await page.locator('#status.error').waitFor();
  assert.match(await page.locator('#phoneStatus').textContent(), /收不到手机画面.*系统相机/);
  assert.equal(await page.locator('#cameraFigure').isVisible(), true);
  await page.waitForFunction(() => window.__releaseFrame);
  await page.evaluate(() => window.__releaseFrame());
  await page.waitForFunction(() => document.body.classList.contains('controls-collapsed'));
  assert.equal(await page.locator('#sourcePanel').isVisible(), false);
  assert.equal(await page.locator('#status.error').count(), 0);
  await phone.getByText('正在展示', { exact: true }).waitFor();
  const polls = () => requests.filter(path => path === '/api/desktop').length;
  await page.bringToFront();
  await page.waitForTimeout(600);
  const settled = polls();
  await page.waitForTimeout(4200);
  assert.equal(await page.locator('#stage.has-video').count(), 1, 'steady playback is present throughout the polling check');
  assert.equal(polls(), settled, 'stable display does not poll the desktop config');
  await showTools(page);
  await moreAction(page, 'sourceButton');
  await page.clock.runFor(2300);
  assert.ok(polls() > settled, 'opening sources refreshes the desktop config');
});

for (const deviceScaleFactor of [1, 1.5]) {
  test(`picture aspect follows the first frame, resize and rotation and preserves the frozen edges at DPR ${deviceScaleFactor}`, async t => {
    const { page } = await environment(t, { deviceScaleFactor });
    const aspect = value => page.waitForFunction(ratio => window.__messages.findLast(message =>
      message.type === 'window' && message.payload.action === 'picture_aspect')?.payload.ratio === ratio, value);
    const fill = selector => page.locator(selector).evaluate(node => {
      const rect = node.getBoundingClientRect();
      return getComputedStyle(node).objectFit === 'fill' &&
        [rect.left, rect.top, rect.right - innerWidth, rect.bottom - innerHeight].every(value => Math.abs(value) < 0.1);
    });
    await start(page, { clean: true });
    await aspect(4 / 3);
    await page.setViewportSize({ width: 501, height: 376 });
    await page.locator('#stage.fills-picture').waitFor();
    assert.equal(await fill('#video'), true);
    assert.equal(await page.locator('#video').evaluate(node => getComputedStyle(node).transform), 'none');
    await page.evaluate(() => { __cameraCanvas.width = 642; });
    await page.waitForFunction(() => document.getElementById('video').videoWidth === 642);
    assert.equal(await page.evaluate(() => window.__messages.filter(message =>
      message.type === 'window' && message.payload.action === 'picture_aspect').length), 1);
    await page.evaluate(() => { __cameraCanvas.width = 640; });
    await page.waitForFunction(() => document.getElementById('video').videoWidth === 640);
    await showTools(page);
    await page.locator('#moreButton').click();
    await page.locator('#rotateVideo').click();
    await aspect(3 / 4);
    await page.setViewportSize({ width: 360, height: 481 });
    await page.locator('#stage.fills-picture').waitFor();
    assert.equal(await fill('#video'), true);
    await page.evaluate(() => { __cameraCanvas.width = 480; __cameraCanvas.height = 640; });
    await aspect(4 / 3);
    await page.setViewportSize({ width: 451, height: 338 });
    await page.locator('#stage.fills-picture').waitFor();
    assert.equal(await fill('#video'), true);
    await showTools(page);
    await page.locator('#pauseVideo').click();
    await page.locator('#frozenFrame').waitFor();
    assert.equal(await fill('#frozenFrame'), true);
    assert.deepEqual(await page.locator('#frozenFrame').evaluate(node => [node.naturalWidth, node.naturalHeight]), [640, 480]);
    await page.locator('#stopVideo').click();
    await aspect(0);
  });
}

test('LAN WebRTC camera replacement keeps live status off the picture and reports camera errors', async t => {
  const env = await environment(t), { page, context } = env;
  await page.locator('#choosePhone').click();
  assert.equal(await preparationAttempts(page), 1);
  env.setConfig({ ...env.getConfig(), equipment: { certificateReady: true } });
  await page.evaluate(() => window.booth.setNativeStatus('手机连接已准备，请扫码。'));
  await page.locator('#cameraFigure').waitFor();
  const phone = await context.newPage(); await phone.goto('http://127.0.0.1/phone?room=synthetic-room&join=synthetic-join');
  await phone.waitForFunction(() => window.phoneBooth?.diagnostics().ready);
  assert.equal(await phone.evaluate(() => window.__cameraCalls), 0);
  await phone.locator('#startPhone').click();
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  const video = page.locator('#video'), streamId = await video.evaluate(node => node.srcObject.id);
  await showTools(page);
  await page.locator('#moreButton').click();
  await page.locator('#rotateVideo').click();
  await phone.waitForFunction(() => document.querySelector('video').style.getPropertyValue('--video-angle') === '90deg');
  await page.waitForFunction(() => document.getElementById('video').style.getPropertyValue('--video-angle') === '90deg');
  const generation = await request(page); await freeze(page, generation);
  await phone.locator('#phoneMore').click();
  await phone.locator('#frontCamera').click();
  await phone.waitForFunction(() => window.__cameraCalls >= 2);
  await page.waitForFunction(() => document.getElementById('status').textContent === '手机正在展示。');
  assert.equal(await page.locator('#reviewPanel').isVisible(), true);
  await completeReview(page, generation);
  await page.locator('#resumeReview').click();
  await rejectOld(page, generation);
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  assert.equal(await video.evaluate(node => node.srcObject.id), streamId);
  const routine = async message => {
    await page.waitForFunction(message => document.getElementById('status').textContent === message, message);
    assert.equal(await page.locator('#status').evaluate(node => getComputedStyle(node).clipPath), 'inset(50%)');
  };
  await routine('正在展示');
  const report = payload => env.sockets.get('viewer').send(JSON.stringify({ type: 'state', payload }));
  report({ streaming: true, message: '手机画面连接已建立。' });
  await routine('手机画面连接已建立。');
  report({ stage: 'camera-error', streaming: false, message: '手机摄像头权限未获允许。' });
  await page.locator('#status.error').waitFor();
  assert.equal(await page.locator('#status').textContent(), '手机摄像头权限未获允许。');
  assert.equal(await page.locator('#status').evaluate(node => getComputedStyle(node).clipPath), 'none');
  await page.locator('#stopVideo').click(); await phone.waitForFunction(() => !window.phoneBooth.diagnostics().live);
});
async function openStatsPhone(t, options = {}) {
  const env = await environment(t, { ...options, desktopConfig: { ...initialConfig(), equipment: { certificateReady: true } } });
  await env.page.locator('#choosePhone').click();
  const phone = await env.context.newPage();
  await phone.goto('http://127.0.0.1/phone?room=synthetic-room&join=synthetic-join');
  await phone.waitForFunction(() => window.phoneBooth?.diagnostics().ready);
  return { ...env, phone };
}
test('phone stats show the selected route and report sanitized rates even with the panel closed', async t => {
  const { page, phone } = await openStatsPhone(t, { width: 360, height: 280, deviceScaleFactor: 1.5 });
  await page.evaluate(() => {
    const now = performance.now.bind(performance);
    window.__statsTimeAdvance = 0;
    Object.defineProperty(performance, 'now', { value: () => now() + window.__statsTimeAdvance });
    window.__linkStats = { type: 'host', fps: 24, freezeCount: 4, totalFreezesDuration: 1 };
    let timestamp = 0, framesDecoded = 0;
    RTCPeerConnection.prototype.getStats = async () => {
      const { type, fps, freezeCount, totalFreezesDuration } = window.__linkStats;
      timestamp += 500; framesDecoded += fps / 2;
      return new Map([
        ['transport', { type: 'transport', selectedCandidatePairId: 'pair' }],
        ['pair', { type: 'candidate-pair', localCandidateId: 'local', remoteCandidateId: 'remote' }],
        ['local', { candidateType: 'host', address: '192.0.2.100' }], ['remote', { candidateType: type }],
        ['codec', { mimeType: 'video/H264', sdpFmtpLine: 'packetization-mode=1; profile-level-id=640028' }],
        ['inbound', { id: 'inbound', type: 'inbound-rtp', kind: 'video', transportId: 'transport', codecId: 'codec',
          timestamp, bytesReceived: timestamp * 1000, framesDecoded, framesPerSecond: fps, frameWidth: 1920, frameHeight: 1080,
          framesDropped: 3, freezeCount, totalFreezesDuration, jitterBufferDelay: 8, jitterBufferEmittedCount: 100,
          packetsLost: 2, nackCount: 5, pliCount: 1 }]
      ]);
    };
  });
  await phone.evaluate(() => {
    window.__sendLimit = 'bandwidth';
    RTCPeerConnection.prototype.getStats = async () => new Map([
      ['transport', { type: 'transport', selectedCandidatePairId: 'pair' }],
      ['pair', { type: 'candidate-pair', localCandidateId: 'local', remoteCandidateId: 'remote' }],
      ['local', { candidateType: 'relay', relayProtocol: 'udp', address: '192.0.2.101' }], ['remote', { candidateType: 'host' }],
      ['codec', { mimeType: 'video/H264', sdpFmtpLine: 'profile-level-id=42E01F' }],
      ['receiving', { type: 'remote-inbound-rtp', localId: 'outbound', packetsLost: -1 }],
      ['source', { type: 'media-source', kind: 'video', width: 1920, height: 1080, framesPerSecond: 30 }],
      ['outbound', { id: 'outbound', type: 'outbound-rtp', kind: 'video', transportId: 'transport', codecId: 'codec',
        mediaSourceId: 'source', frameWidth: 1920, frameHeight: 1080, framesPerSecond: 28, bytesSent: 2000000, framesEncoded: 720,
        framesDropped: 0, freezeCount: 2, totalFreezesDuration: 0.5, jitterBufferDelay: 1, jitterBufferEmittedCount: 20,
        nackCount: 3, pliCount: 1, qualityLimitationReason: window.__sendLimit, encoderImplementation: 'private candidate 192.0.2.101' }]
    ]);
  });
  await phone.locator('#startPhone').click();
  await page.waitForFunction(() => document.getElementById('stage').classList.contains('has-video') && document.getElementById('sourcePanel').hidden);
  const line = page.locator('#sourceStats');
  assert.equal(await line.isVisible(), false);
  await showTools(page);
  await page.locator('#moreButton').press('Enter');
  await page.locator('#sourceButton').press('Enter');
  await line.filter({ hasText: '局域网直连 · 1920×1080 · 24 fps · 8 Mbps · H.264 · 网络受限' }).waitFor();
  assert.ok(await inFirstView(page, 'sourceStats', 12), 'stats visible in the narrow phone panel');
  assert.equal(await page.locator('#sourcePanel').evaluate(node => node.scrollWidth <= node.clientWidth), true);
  await page.evaluate(() => { window.__linkStats.type = 'srflx'; });
  await line.filter({ hasText: '跨网直连' }).waitFor();
  await phone.evaluate(() => { window.__sendLimit = 'cpu'; });
  await page.evaluate(() => { window.__linkStats.type = 'relay'; });
  await line.filter({ hasText: '上海中转 · 1920×1080 · 24 fps · 8 Mbps · H.264 · 手机性能受限' }).waitFor();
  const stats = await page.evaluate(() => window.booth.diagnostics());
  assert.deepEqual([
    stats.frameWidth, stats.frameHeight, stats.senderFrameWidth, stats.senderFrameHeight,
    stats.framesDropped, stats.freezeCount, stats.totalFreezesDuration, stats.jitterBufferDelayMs, stats.packetsLost,
    stats.nackCount, stats.pliCount, stats.relayProtocol, stats.h264ProfileLevelId, stats.senderH264ProfileLevelId
  ], [1920, 1080, 1920, 1080, 3, 4, 1, 80, 2, 5, 1, 'udp', '640028', '42e01f']);
  assert.deepEqual([
    stats.senderRoute, stats.senderRelayProtocol, stats.senderCodec, stats.senderFps, stats.senderBytes, stats.senderFrames,
    stats.senderFramesDropped, stats.senderFreezeCount, stats.senderTotalFreezesDuration, stats.senderJitterBufferDelayMs,
    stats.senderPacketsLost, stats.senderNackCount, stats.senderPliCount
  ], ['relay', 'udp', 'video/H264', 28, 2000000, 720, 0, 2, 0.5, 50, -1, 3, 1]);
  assert.deepEqual([stats.sourceFps, stats.sourceWidth, stats.sourceHeight, stats.senderFramesEncoded], [30, 1920, 1080, 720]);
  assert.deepEqual([stats.width, stats.height], await page.locator('#video').evaluate(video => [video.videoWidth, video.videoHeight]));
  await page.setViewportSize({ width: 275, height: 280 });
  await page.waitForFunction(() => document.getElementById('sourceStats').tabIndex === 0);
  assert.equal(await line.getAttribute('title'), await line.textContent());
  const getTextStyle = () => line.evaluate(node => {
    const css = getComputedStyle(node);
    return [css.fontFamily === getComputedStyle(document.documentElement).fontFamily, css.fontWeight, css.fontSize, css.whiteSpace, css.textOverflow];
  });
  assert.deepEqual(await getTextStyle(), [true, '400', '12px', 'nowrap', 'ellipsis']);
  await page.locator('#preparePhone').focus();
  await page.keyboard.press('Tab');
  await page.locator('#sourceStats:focus-visible').waitFor();
  assert.equal((await getTextStyle()).at(-1), 'clip');
  await page.keyboard.press('ArrowRight');
  await page.waitForFunction(() => document.getElementById('sourceStats').scrollLeft > 0);
  await page.keyboard.press('Escape');
  await page.locator('#moreButton:focus').waitFor();
  assert.equal(await line.isVisible(), false);
  assert.equal(await page.evaluate(() => window.__messages.some(m => m.type === 'report_status')), false);
  await page.evaluate(() => {
    Object.assign(window.__linkStats, { fps: 0, freezeCount: 6, totalFreezesDuration: 2.5 });
    window.__statsTimeAdvance = 60001;
  });
  const report = await page.waitForFunction(() => window.__messages.find(m => m.type === 'report_status')?.payload).then(result => result.jsonValue());
  assert.ok(report.averageFps > 0 && report.averageFps < 24);
  const { recoveries, ...legacyFields } = report;
  assert.ok(recoveries === undefined || recoveries === 0);
  assert.deepEqual({ ...legacyFields, averageFps: 0 }, {
    event: 'periodic', route: 'relay', width: 1920, height: 1080, averageFps: 0, minimumFps: 0,
    sourceFps: 30, senderFps: 28, mbps: 8, freezeCount: 2, totalFreezesDuration: 1.5, qualityLimitationReason: 'cpu'
  });
  assert.equal(await line.isVisible(), false);
  const [close, repeated, reports] = await page.evaluate(() => [
    window.booth.stop({ reason: 'close', returnPhoneSummary: true }), window.booth.stop({ reason: 'close', returnPhoneSummary: true }),
    window.__messages.filter(m => m.type === 'report_status').length
  ]);
  assert.deepEqual(close.phoneSummary, { ...report, event: 'close' });
  assert.deepEqual(repeated, {});
  assert.equal(reports, 1, 'native stop returns the final summary without relying on another posted message');
});
async function openRecoveryPhone(t, { autoSwitch = true } = {}) {
  const { page, requests } = await environment(t, { desktopConfig: {
    ...initialConfig(), online: true, localOnly: false, relayUrl: 'https://videobooth.example.test/videobooth-connect',
    iceRefreshUrl: '/api/desktop-ice'
  } });
  await page.locator('#choosePhone').click();
  await page.evaluate(async autoSwitch => {
    const stream = await navigator.mediaDevices.getUserMedia({ video: true });
    const socket = new WebSocket('ws://127.0.0.1/signal?role=sender');
    const peers = new Map();
    const send = (type, payload) => socket.send(JSON.stringify({ type, payload }));
    const fixture = window.__r2 = {
      send, acks: [], answers: [], recoveryFrames: [], rejections: [], ready: null, readyCount: 0, clockOffset: 0,
      firstFreezeCount: 7, firstReads: 0,
      stats: { availableOutgoingBitrate: 320000, recoveries: 0, implementation: 'fixture-private-room' },
      async offer(id, recovery = true) {
        const peer = new RTCPeerConnection();
        const { sender } = peer.addTransceiver(stream.getVideoTracks()[0], {
          direction: 'sendonly', streams: [stream], sendEncodings: [{ active: !recovery }]
        });
        peers.set(id, { peer, sender, candidates: [] });
        peer.onicecandidate = ({ candidate }) => { if (candidate) send('candidate', { id, candidate }); };
        await peer.setLocalDescription(await peer.createOffer());
        send('offer', { id, description: peer.localDescription, recovery });
      },
      async startFrames(id) {
        const { sender } = peers.get(id);
        const parameters = sender.getParameters();
        parameters.encodings[0].active = true;
        await sender.setParameters(parameters);
      },
      retire(id) { peers.get(id).peer.close(); }
    };
    socket.onmessage = async ({ data }) => {
      const { type, payload } = JSON.parse(data);
      if (type === 'ready') {
        fixture.ready = payload;
        ++fixture.readyCount;
      }
      if (type === 'state' && payload.stage === 'recovery-frame') {
        fixture.recoveryFrames.push(payload.id);
        if (autoSwitch) send('state', { stage: 'recovery-switch', id: payload.id });
      }
      if (type === 'state' && payload.stage === 'frame-received') fixture.acks.push(payload.id);
      if (type === 'state' && payload.stage === 'recovery-rejected') fixture.rejections.push(payload);
      if (type === 'orientation' && payload.action === 'rotate') {
        send('orientation', { state: { locked: false, rotation: 90, baseAngle: 0, sourceAngle: 0 } });
      }
      if (type === 'media-stats' && payload.request) send('media-stats', { id: payload.id, stats: fixture.stats });
      if (type === 'answer' || type === 'candidate') {
        const offer = peers.get(payload.id);
        if (type === 'answer') {
          await offer.peer.setRemoteDescription(payload.description);
          for (const candidate of offer.candidates.splice(0)) await offer.peer.addIceCandidate(candidate);
          fixture.answers.push(payload.id);
        } else if (offer.peer.remoteDescription) await offer.peer.addIceCandidate(payload.candidate);
        else offer.candidates.push(payload.candidate);
      }
    };
    const now = performance.now.bind(performance);
    Object.defineProperty(performance, 'now', { value: () => now() + fixture.clockOffset });
    const originalStats = RTCPeerConnection.prototype.getStats, samples = new WeakMap();
    let nextReceiver = 0;
    RTCPeerConnection.prototype.getStats = async function (...args) {
      if (this.remoteDescription?.type !== 'offer') return originalStats.apply(this, args);
      if (!samples.has(this)) samples.set(this, { index: nextReceiver++, time: 0 });
      const sample = samples.get(this);
      sample.time += 500;
      const initial = sample.index === 0;
      if (initial) ++fixture.firstReads;
      const freezeCount = initial ? fixture.firstFreezeCount : 50;
      return new Map([['video', { id: 'video', type: 'inbound-rtp', kind: 'video',
        timestamp: sample.time, bytesReceived: sample.time * 100, framesDecoded: sample.time * 24 / 1000,
        freezeCount, totalFreezesDuration: freezeCount / 2 }]]);
    };
  }, autoSwitch);
  await page.waitForFunction(() => window.__r2.ready);
  assert.deepEqual(await page.evaluate(() => window.__r2.ready), { frameAck: true, softRecovery: true, phoneAudio: true });
  await page.evaluate(() => window.__r2.offer('original', false));
  await page.waitForFunction(() => window.__r2.acks.includes('original'));
  return { page, requests };
}

async function flushRecoverySignals(page, state) {
  const previous = await page.evaluate(state => {
    const { send, readyCount } = window.__r2;
    if (state) send('state', state);
    // The ready reply arrives after the desktop's earlier messages on the same socket.
    send('state', { requestStart: true });
    return readyCount;
  }, state);
  await page.waitForFunction(previous => window.__r2.readyCount > previous, previous);
}

function visiblePhonePixels(page) {
  return page.locator('#video').evaluate(node => {
    const ctx = document.createElement('canvas').getContext('2d');
    ctx.drawImage(node, 64, 64, 1, 1, 0, 0, 1, 1);
    const [red, green] = ctx.getImageData(0, 0, 1, 1).data;
    return getComputedStyle(node).visibility === 'visible' && red > 100 && green < red / 2;
  });
}

test('R2 waits for the new frame and switch, keeping the picture, transforms, held review and periodic summary', async t => {
  const { page, requests } = await openRecoveryPhone(t, { autoSwitch: false });
  await page.waitForFunction(() => window.__r2.firstReads >= 2);
  await page.evaluate(() => { window.__r2.firstFreezeCount = 9; window.__r2.clockOffset += 60001; });
  const first = await page.waitForFunction(() => window.__messages.find(message =>
    message.type === 'report_status' && message.payload.event === 'periodic')?.payload).then(handle => handle.jsonValue());
  assert.deepEqual([first.freezeCount, first.totalFreezesDuration, first.availKbps, first.recoveries], [2, 1, 320, 0]);
  assert.equal((await page.evaluate(() => window.booth.diagnostics())).encoderImplementation, null);
  assert.equal(await page.evaluate(async () => {
    window.__r2.stats.recoveries = 1;
    return (await window.booth.diagnostics()).recoveries;
  }), 1, 'the sender can report the attempt before its offer arrives');
  await showTools(page);
  await page.locator('#moreButton').click();
  await page.locator('#rotateVideo').click();
  await page.waitForFunction(() => document.getElementById('video').style.getPropertyValue('--video-angle') === '90deg');
  await page.locator('#moreButton').click();
  await page.locator('#mirrorVideo').click();
  const stage = page.locator('#stage');
  for (let i = 0; i < 4; i++) await stage.press('=');
  await stage.press('ArrowRight');
  const [transform, panned] = await page.locator('#mediaPlane').evaluate(layer => {
    const matrix = new DOMMatrix(layer.style.transform);
    return [layer.style.transform, matrix.a > 1 && matrix.e !== 0];
  });
  assert.ok(panned, 'the starting picture has zoom and pan applied');
  await page.evaluate(async () => {
    window.__originalVideo = document.getElementById('video');
    const requestFrame = HTMLVideoElement.prototype.requestVideoFrameCallback;
    if (!requestFrame || !Function.prototype.toString.call(requestFrame).includes('[native code]'))
      throw new Error('The R2 fixture needs the native Chromium video frame callback');
    HTMLVideoElement.prototype.requestVideoFrameCallback = function (callback) {
      if (this.isConnected) return requestFrame.call(this, callback);
      return requestFrame.call(this, (now, metadata) => {
        window.__r2.detachedFrame = { video: this, detached: !this.isConnected, presentedFrames: metadata.presentedFrames };
        callback(now, metadata);
      });
    };
    window.__handoffProblems = [];
    const stage = document.getElementById('stage'), empty = document.getElementById('empty'), status = document.getElementById('status');
    const observer = new MutationObserver(() => {
      if (!empty.hidden || !stage.matches('.has-video, .is-frozen')) window.__handoffProblems.push('blank');
      if (status.textContent.includes('正在连接')) window.__handoffProblems.push('connecting');
    });
    observer.observe(empty, { attributes: true });
    observer.observe(stage, { attributes: true });
    observer.observe(status, { childList: true });
    window.__r2.send('state', { streaming: true, stage: 'connecting', message: '正在连接手机画面…' });
    await window.__r2.offer('recovery');
  });
  await page.waitForFunction(() => window.__r2.answers.includes('recovery'));
  assert.equal(await page.locator('#video').evaluate(node => node === window.__originalVideo && getComputedStyle(node).visibility === 'visible'), true);
  assert.equal(await visiblePhonePixels(page), true, 'the original video still presents its pixels while waiting for the replacement');
  assert.equal(requests.filter(path => path === '/api/desktop-ice').length, 1, 'R2 reuses the recently refreshed ICE credentials');
  assert.deepEqual(await page.evaluate(() => window.__r2.acks), ['original']);
  await showTools(page);
  await page.locator('#pauseVideo').click();
  const generation = await request(page);
  const held = await freeze(page, generation, true);
  assert.deepEqual([held.rotation, held.mirrored], [90, true]);
  await page.evaluate(() => {
    window.__synthRunning = false;
    window.__r2.clockOffset += 2200;
  });
  await page.waitForTimeout(350); // Exercise the frame watchdog while both connections have no fresh frames.
  await page.locator('#reviewPanel').waitFor();
  await page.evaluate(async () => {
    Object.assign(window.__r2.stats, { availableOutgoingBitrate: 1888125, recoveries: 0, implementation: 'D3D12VideoEncodeAccelerator' });
    await window.__r2.startFrames('recovery');
    window.__synthRunning = true;
  });
  await page.waitForFunction(() => window.__r2.recoveryFrames.includes('recovery'));
  await flushRecoverySignals(page);
  assert.equal(await page.locator('#video').evaluate(node => node === window.__originalVideo), true,
    'decoding the candidate leaves the original video on the stage until the switch');
  assert.deepEqual(await page.evaluate(() => window.__r2.acks), ['original']);
  await page.evaluate(() => window.__r2.send('state', { stage: 'recovery-switch', id: 'recovery' }));
  await page.waitForFunction(() => window.__r2.acks.includes('recovery'));
  assert.equal(await page.locator('#video').evaluate(node => {
    const frame = window.__r2.detachedFrame;
    return frame?.video === node && frame.detached && frame.presentedFrames > 0;
  }), true, 'the native callback presents a frame while detached and that video takes over the stage');
  assert.deepEqual(await page.locator('#video').evaluate(node => [
    node === window.__originalVideo, node.style.getPropertyValue('--video-angle'), node.style.getPropertyValue('--video-mirror')
  ]), [false, '90deg', '-1']);
  assert.equal(await page.locator('#mediaPlane').evaluate(layer => layer.style.transform), transform);
  assert.ok((await freeze(page, generation, true)).dataUrl === held.dataUrl, 'the frozen review is still the same answer');
  assert.deepEqual(await page.evaluate(() => window.__handoffProblems), []);
  await flushRecoverySignals(page, { stage: 'recovery-cancel', id: 'recovery' });
  assert.deepEqual(await page.evaluate(() => [window.__r2.acks, window.__r2.rejections]),
    [['original', 'recovery', 'recovery'], []], 'cancelling an already presented candidate repeats its frame ACK');
  await page.evaluate(() => { window.__r2.clockOffset += 60001; });
  const reports = await page.waitForFunction(() => {
    const reports = window.__messages.filter(message => message.type === 'report_status').map(message => message.payload);
    return reports.length >= 2 && reports;
  }).then(handle => handle.jsonValue());
  assert.deepEqual(reports.map(report => report.event), ['periodic', 'periodic']);
  assert.deepEqual([reports[1].freezeCount, reports[1].totalFreezesDuration, reports[1].availKbps, reports[1].recoveries], [2, 1, 1888.125, 1]);
  const latest = await page.evaluate(() => window.booth.diagnostics());
  assert.deepEqual([latest.availKbps, latest.recoveries, latest.encoderImplementation], [1888.125, 1, 'D3D12VideoEncodeAccelerator']);
  await completeReview(page, generation);
  await page.locator('#resumeReview').click();
  assert.equal(await visiblePhonePixels(page), true, 'resuming review shows actual pixels from the replacement stream');
});

test('R2 keeps the last visible frame after the sender retires its original peer on answer', async t => {
  const { page, requests } = await openRecoveryPhone(t);
  await page.evaluate(() => {
    const now = Date.now.bind(Date);
    Date.now = () => now() + 3601000;
    return window.__r2.offer('replacement');
  });
  await page.waitForFunction(() => window.__r2.answers.includes('replacement'));
  assert.equal(requests.filter(path => path === '/api/desktop-ice').length, 2, 'R2 refreshes ICE credentials older than one hour');
  await page.evaluate(() => window.__r2.retire('original'));
  await page.waitForTimeout(2300); // The last-frame watchdog must run while neither peer sends frames.
  assert.equal(await visiblePhonePixels(page), true);
  assert.equal(await page.locator('#empty').isVisible(), false);
  assert.deepEqual(await page.evaluate(() => window.__r2.acks), ['original']);
  await page.evaluate(() => window.__r2.startFrames('replacement'));
  await page.waitForFunction(() => window.__r2.acks.includes('replacement'));
  assert.equal(await visiblePhonePixels(page), true);
});

test('R2 exit summary counts the accepted offer before the next sender sample', async t => {
  const { page } = await openRecoveryPhone(t);
  await page.evaluate(() => {
    // The next sender snapshot is unavailable while the teacher exits.
    window.__r2.stats = null;
    return window.__r2.offer('close-during-recovery');
  });
  await page.waitForFunction(() => window.__r2.answers.includes('close-during-recovery'));
  const { phoneSummary } = await page.evaluate(() => window.booth.stop({ reason: 'close', returnPhoneSummary: true }));
  assert.equal(phoneSummary?.event, 'close');
  assert.equal(phoneSummary?.recoveries, 1);
});

test('R2 failure keeps active video and phone stop cancels a pending handoff', async t => {
  const { page } = await openRecoveryPhone(t, { autoSwitch: false });
  const assertOriginalVideo = async () => {
    assert.equal(await page.locator('#video').evaluate(video => video === window.__originalVideo), true);
    assert.equal(await visiblePhonePixels(page), true);
  };
  await page.evaluate(() => {
    window.__originalVideo = document.getElementById('video');
    window.__r2.send('offer', { id: 'broken', recovery: true, description: { type: 'offer', sdp: 'invalid' } });
  });
  await page.locator('#status.error').filter({ hasText: '仍在展示原画面' }).waitFor();
  await page.waitForFunction(() => window.__r2.rejections.length > 0);
  assert.deepEqual(await page.evaluate(() => window.__r2.rejections), [{ stage: 'recovery-rejected', id: 'broken' }]);
  await assertOriginalVideo();

  await page.evaluate(() => window.__r2.offer('cancelled'));
  await page.waitForFunction(() => window.__r2.answers.includes('cancelled'));
  await page.evaluate(() => window.__r2.startFrames('cancelled'));
  await page.waitForFunction(() => window.__r2.recoveryFrames.includes('cancelled'));
  await flushRecoverySignals(page, { stage: 'recovery-cancel', id: 'cancelled' });
  assert.deepEqual(await page.evaluate(() => window.__r2.rejections.at(-1)), { stage: 'recovery-rejected', id: 'cancelled' });
  await flushRecoverySignals(page, { stage: 'recovery-switch', id: 'cancelled' });
  assert.deepEqual(await page.evaluate(() => window.__r2.acks), ['original']);
  await assertOriginalVideo();

  const timeout = await page.evaluate(async () => (await import('/assets/shared.js')).RECOVERY_FRAME_TIMEOUT_MS);
  assert.equal(timeout, 4500);
  for (const [id, decode] of [['no-first-frame', false], ['no-switch', true]]) {
    await page.evaluate(id => window.__r2.offer(id), id);
    await page.waitForFunction(id => window.__r2.answers.includes(id), id);
    if (decode) {
      await page.evaluate(id => window.__r2.startFrames(id), id);
      await page.waitForFunction(id => window.__r2.recoveryFrames.includes(id), id);
    }
    await page.waitForFunction(id => window.__r2.rejections.some(rejection => rejection.id === id), id, { timeout: timeout + 1000 });
    await flushRecoverySignals(page, { stage: 'recovery-switch', id });
    assert.equal(await page.evaluate(id => window.__r2.recoveryFrames.includes(id), id), decode);
    assert.deepEqual(await page.evaluate(() => window.__r2.acks), ['original']);
    await assertOriginalVideo();
  }

  await page.evaluate(() => {
    const requestFrame = HTMLVideoElement.prototype.requestVideoFrameCallback;
    HTMLVideoElement.prototype.requestVideoFrameCallback = function (callback) {
      if (this.id || this.isConnected) return requestFrame.call(this, callback);
      return requestFrame.call(this, (...args) => { window.__deliverReplacementFrame = () => callback(...args); });
    };
    return window.__r2.offer('late');
  });
  await page.waitForFunction(() => window.__r2.answers.includes('late'));
  await page.evaluate(() => window.__r2.startFrames('late'));
  await page.waitForFunction(() => window.__deliverReplacementFrame);
  await page.evaluate(() => window.__r2.send('state', { stage: 'stopped', streaming: false }));
  await page.locator('#empty').waitFor();
  await page.evaluate(() => window.__deliverReplacementFrame());
  await flushRecoverySignals(page);
  const summary = await page.waitForFunction(() => window.__messages.find(message => message.type === 'report_status')?.payload).then(handle => handle.jsonValue());
  assert.equal(summary.event, 'phone-off');
  assert.deepEqual(await page.evaluate(() => [
    document.getElementById('video').srcObject, window.__r2.acks,
    window.__r2.recoveryFrames.includes('late'), window.__r2.rejections.some(({ id }) => id === 'late'),
    window.__messages.filter(message => message.type === 'report_status').length
  ]), [null, ['original'], false, false, 1]);
});
for (const ending of ['stop', 'phone-off', 'source-switch', 'disconnect']) test(`phone summary ends once on ${ending}`, async t => {
  const { page, phone, sockets } = await openStatsPhone(t);
  await phone.locator('#startPhone').click();
  await page.waitForFunction(() => document.getElementById('stage').classList.contains('has-video') && document.getElementById('sourcePanel').hidden);
  const resolution = await page.locator('#video').evaluate(video => [video.videoWidth, video.videoHeight]);
  if (ending === 'stop') { await showTools(page); await page.locator('#stopVideo').click(); }
  if (ending === 'phone-off') await phone.locator('#stopPhone').click();
  if (ending === 'source-switch') {
    await moreAction(page, 'sourceButton'); await page.locator('#localSource').click();
  }
  if (ending === 'disconnect') sockets.get('viewer').send(JSON.stringify({ type: 'peer', present: false }));
  const summary = await page.waitForFunction(() => window.__messages.find(m => m.type === 'report_status')?.payload).then(result => result.jsonValue());
  assert.equal(summary.event, ending);
  assert.deepEqual([summary.width, summary.height], resolution);
  assert.equal(await page.evaluate(() => {
    window.booth.stop();
    return window.__messages.filter(m => m.type === 'report_status').length;
  }), 1);
});
test('independent preview explains managed AI rather than fabricating results', async t => {
  const { page } = await environment(t, { managed: false }); await start(page); await page.locator('#requestReview').click();
  assert.match(await page.locator('#status').textContent(), /创意工坊/); assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  assert.equal(await page.evaluate(() => window.__messages.some(message => message.type === 'review_requested')), false);
});
test('public receiver keeps same stream and frozen review across replaceTrack', async t => {
  const env = await environment(t), { page } = env;
  await page.locator('#choosePhone').click();
  assert.equal(await preparationAttempts(page), 1);
  const published = page.waitForResponse(response => response.ok() && response.request().method() === 'POST' &&
    new URL(response.url()).pathname === '/api/public-phone/offer', { timeout: 5000 });
  env.setConfig({ ...env.getConfig(), publicPhone: { enabled: true, generation: 'public-first', ready: false } });
  const [response] = await Promise.all([published, page.evaluate(() => window.booth.setNativeStatus('手机连接已准备，请扫码。'))]);
  const { offer } = response.request().postDataJSON();
  assert.ok(offer, 'public receiver created an actual WebRTC offer');
  const answer = await page.evaluate(async offer => {
    const peer = window.__publicSender = new RTCPeerConnection({ iceServers: [] });
    peer.ondatachannel = event => { window.__publicControl = event.channel; event.channel.onopen = () => event.channel.send(JSON.stringify({ type: 'state', payload: { streaming: true } })); };
    await peer.setRemoteDescription(offer);
    const media = await navigator.mediaDevices.getUserMedia({ video: true });
    window.__publicVideoSender = peer.addTrack(media.getVideoTracks()[0], media);
    await peer.setLocalDescription(await peer.createAnswer());
    if (peer.iceGatheringState !== 'complete') await new Promise(resolve => peer.addEventListener('icegatheringstatechange', () => { if (peer.iceGatheringState === 'complete') resolve(); }));
    return peer.localDescription.toJSON();
  }, offer);
  env.setAnswer(answer);
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  const streamId = await page.locator('#video').evaluate(video => video.srcObject.id);
  const generation = await request(page); await freeze(page, generation);
  await page.evaluate(async () => {
    window.__publicControl.send(JSON.stringify({ type: 'state', payload: { stage: 'switching', streaming: true, message: '正在切换手机摄像头…' } }));
    const next = await navigator.mediaDevices.getUserMedia({ video: true });
    await window.__publicVideoSender.replaceTrack(next.getVideoTracks()[0]);
    window.__publicControl.send(JSON.stringify({ type: 'state', payload: { stage: 'live', streaming: true, message: '手机摄像头已打开。' } }));
  });
  assert.equal(await page.locator('#video').evaluate(video => video.srcObject.id), streamId);
  await page.waitForFunction(() => document.getElementById('status').textContent === '手机摄像头已打开。');
  assert.equal(await page.locator('#reviewPanel').isVisible(), true);
  await completeReview(page, generation);
  await page.locator('#resumeReview').click(); await rejectOld(page, generation);
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  assert.equal(await page.locator('#status').evaluate(node => getComputedStyle(node).clipPath), 'inset(50%)');
  await page.evaluate(() => window.__publicControl.send(JSON.stringify({ type: 'state', payload: {
    stage: 'camera-error', streaming: false, message: '手机摄像头权限未获允许。'
  } })));
  await page.locator('#status.error').waitFor();
  const lateReport = page.waitForRequest(request => new URL(request.url()).pathname === '/api/public-phone/state');
  await page.evaluate(() => window.__publicControl.send(JSON.stringify({ type: 'state', payload: {
    streaming: false, message: '手机已连接，等待画面…', report: { stage: 'ready' }
  } })));
  await lateReport;
  assert.equal(await page.locator('#status.error').textContent(), '手机摄像头权限未获允许。');
  await page.evaluate(() => { window.__publicSender.close(); window.__captures.forEach(stream => stream.getTracks().forEach(track => track.stop())); });
});
async function openPortalForStartup(t) {
  const { page } = await environment(t, { width: 390, height: 844 });
  const offer = await page.evaluate(async () => {
    const { gatherIce } = await import('/assets/public-peer.js');
    const receiver = new RTCPeerConnection({ iceServers: [] });
    receiver.addTransceiver('video', { direction: 'recvonly' });
    await receiver.setLocalDescription(await receiver.createOffer()); await gatherIce(receiver);
    const offer = receiver.localDescription.toJSON(); receiver.close(); return offer;
  });
  const pair = require('node:zlib').gzipSync(JSON.stringify({ v: 1, nonce: 'a'.repeat(48), key: Buffer.alloc(32, 1).toString('base64url'), endpoint: 'http://192.168.1.2/pair-phone', offer })).toString('base64url');
  await page.goto('http://127.0.0.1/portal.html#pair=' + pair);
  await page.waitForFunction(() => window.phoneBooth && !window.phoneBooth.diagnostics().fatal);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  return page;
}
test('public portal startup can stop during delayed getUserMedia and releases late stream', async t => {
  const page = await openPortalForStartup(t);
  await page.evaluate(() => { window.__delayCamera = true; });
  await page.locator('#startPhone').click(); await page.waitForFunction(() => !!window.__resolveCamera);
  assert.equal(await page.locator('#startPhone').isVisible(), false);
  assert.equal(await page.locator('#stopPhone').isEnabled(), true);
  await page.locator('#stopPhone').click();
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().wanted), false);
  await page.evaluate(() => window.__resolveCamera());
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended');
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().live), false);
  assert.equal(await page.locator('#stopPhone').isDisabled(), true);
  assert.equal(await page.locator('#startPhone').isEnabled(), true);
  assert.match(await page.locator('#phoneStatus').textContent(), /已停止展示/);
});
test('public portal startup can stop during delayed transport preparation without late success', async t => {
  const page = await openPortalForStartup(t);
  await page.evaluate(() => {
    const original = RTCPeerConnection.prototype.setRemoteDescription;
    RTCPeerConnection.prototype.setRemoteDescription = async function(description) {
      RTCPeerConnection.prototype.setRemoteDescription = original;
      await new Promise(resolve => { window.__resolveTransport = resolve; });
      return original.call(this, description);
    };
  });
  await page.locator('#startPhone').click();
  await page.waitForFunction(() => !!window.__resolveTransport && window.phoneBooth.diagnostics().live);
  assert.equal(await page.locator('#startPhone').isVisible(), false);
  assert.equal(await page.locator('#stopPhone').isEnabled(), true);
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'live');
  await page.locator('#stopPhone').click();
  assert.equal(await page.evaluate(() => window.__captures[0].getVideoTracks()[0].readyState), 'ended');
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().live), false);
  await page.evaluate(() => window.__resolveTransport());
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().wanted), false);
  assert.equal(await page.locator('#connectComputer').isDisabled(), true);
  assert.equal(await page.locator('#startPhone').isEnabled(), true);
  assert.match(await page.locator('#phoneStatus').textContent(), /已停止展示/);
  await page.locator('#startPhone').click();
  await page.waitForFunction(() => !document.getElementById('connectComputer').disabled);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 2);
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().live), true);
  await page.locator('#stopPhone').click();
  assert.equal(await page.evaluate(() => window.__captures.every(stream => stream.getVideoTracks()[0].readyState === 'ended')), true);
});
async function portalWithFailureEvents(t, { delayWake = false, delayTransport = false } = {}) {
  const page = await openPortalForStartup(t);
  await page.evaluate(({ delayWake, delayTransport }) => {
    window.__wakeRequests = 0; window.__wakeReleases = 0; window.__trackStops = 0;
    Object.defineProperty(navigator, 'wakeLock', { configurable: true, value: { async request() {
      ++window.__wakeRequests;
      if (delayWake) await new Promise(resolve => { window.__resolveWake = resolve; });
      const lock = new EventTarget();
      lock.release = async () => { ++window.__wakeReleases; lock.dispatchEvent(new Event('release')); };
      return lock;
    } } });
    const NativePeer = RTCPeerConnection;
    window.RTCPeerConnection = function(config) {
      const peer = new NativePeer(config); window.__portalPeer = peer;
      if (delayTransport) {
        const original = peer.setRemoteDescription.bind(peer);
        peer.setRemoteDescription = async description => {
          await new Promise(resolve => { window.__resolveTransport = resolve; });
          return original(description);
        };
      }
      return peer;
    };
    window.__installControl = () => {
      // Real WebRTC prepares the offer/answer; terminal transport events and this
      // data-channel boundary are synthetic, without a real phone/network failure.
      const channel = { readyState: 'open', send() {}, close() { this.readyState = 'closed'; ++this.closeCalls; this.onclose?.(); }, closeCalls: 0 };
      window.__portalPeer.ondatachannel({ channel }); window.__portalControl = channel;
      channel.onopen?.();
      window.__lateControlOpen = channel.onopen; window.__lateControlMessage = channel.onmessage;
      window.__lateControlClose = channel.onclose; window.__lateControlError = channel.onerror;
    };
    window.__failPeer = state => {
      Object.defineProperty(window.__portalPeer, 'connectionState', { configurable: true, value: state });
      window.__portalPeer.dispatchEvent(new Event('connectionstatechange'));
    };
  }, { delayWake, delayTransport });
  await page.locator('#startPhone').click();
  await page.waitForFunction(() => window.__portalPeer && window.phoneBooth.diagnostics().live);
  await page.evaluate(() => {
    const track = window.__captures[0].getVideoTracks()[0], stop = track.stop.bind(track);
    track.stop = () => { ++window.__trackStops; stop(); };
  });
  if (delayTransport) await page.waitForFunction(() => !!window.__resolveTransport);
  else if (delayWake) await page.waitForFunction(() => !!window.__resolveWake);
  else await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  return page;
}
async function assertPortalTerminated(page) {
  assert.deepEqual(await page.evaluate(() => {
    const state = window.phoneBooth.diagnostics();
    return { live: state.live, wanted: state.wanted, paired: state.viewer, allowed: state.ready, fatal: state.fatal };
  }), { live: false, wanted: false, paired: false, allowed: false, fatal: true });
  assert.equal(await page.evaluate(() => window.__captures.every(stream => stream.getTracks().every(track => track.readyState === 'ended'))), true);
  assert.equal(await page.locator('#phoneVideo').evaluate(video => video.srcObject), null);
  assert.equal(await page.locator('#connectComputer').isDisabled(), true);
  assert.equal(await page.locator('#stopPhone').isDisabled(), true);
  assert.equal(await page.locator('#startPhone').isVisible(), false);
  assert.equal(await page.locator('#phoneStatus').textContent(), '请在电脑上点“停止”，再点“连接手机”并重新扫码。');
  assert.doesNotMatch(await page.locator('#phoneStatus').textContent(), /更换配对/);
}
test('public portal keeps capture on brief disconnection and releases it after a sustained outage', async t => {
  const page = await portalWithFailureEvents(t);
  await page.evaluate(() => {
    window.__installControl();
    window.__failPeer('connected');
    window.__failPeer('disconnected');
  });
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().live), true);
  await page.waitForTimeout(250);
  await page.evaluate(() => window.__failPeer('connected'));
  await page.waitForTimeout(5100);
  assert.deepEqual(await page.evaluate(() => [window.phoneBooth.diagnostics().live, window.__trackStops, window.__wakeReleases]), [true, 0, 0]);
  await page.evaluate(() => window.__failPeer('disconnected'));
  await page.waitForFunction(() => window.phoneBooth.diagnostics().fatal, null, { timeout: 7000 });
  await assertPortalTerminated(page);
  assert.deepEqual(await page.evaluate(() => [window.__trackStops, window.__wakeReleases]), [1, 1]);
});
for (const state of ['failed', 'closed']) {
  test(`public portal terminal peer ${state} releases capture and wake lock idempotently`, async t => {
    const page = await portalWithFailureEvents(t);
    await page.evaluate(() => { window.__installControl(); window.__latePeerState = window.__portalPeer.onconnectionstatechange; window.__failPeer('connected'); });
    assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().viewer), true);
    await page.evaluate(state => window.__failPeer(state), state);
    await assertPortalTerminated(page);
    await page.evaluate(async () => {
      window.__latePeerState(); window.__lateControlClose?.(); window.__lateControlError?.(); window.__lateControlOpen();
      await window.__lateControlMessage({ data: JSON.stringify({ type: 'ready' }) });
      document.dispatchEvent(new Event('visibilitychange'));
    });
    await assertPortalTerminated(page);
    assert.deepEqual(await page.evaluate(() => [window.__trackStops, window.__wakeReleases, window.__cameraCalls, window.__portalControl.closeCalls, window.__portalPeer.signalingState]), [1, 1, 1, 1, 'closed']);
  });
}
for (const event of ['close', 'error']) {
  test(`public portal terminal control ${event} releases capture without pause delivery`, async t => {
    const page = await portalWithFailureEvents(t);
    await page.evaluate(event => { window.__installControl(); window.__portalControl['on' + event]?.(); }, event);
    await assertPortalTerminated(page);
    assert.deepEqual(await page.evaluate(() => [window.__trackStops, window.__wakeReleases, window.__portalPeer.signalingState]), [1, 1, 'closed']);
  });
}
test('public portal terminal failure releases late wake lock and ignores late completion', async t => {
  const page = await portalWithFailureEvents(t, { delayWake: true });
  await page.evaluate(() => window.__failPeer('failed'));
  await assertPortalTerminated(page);
  await page.evaluate(() => window.__resolveWake());
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  await assertPortalTerminated(page);
  assert.deepEqual(await page.evaluate(() => [window.__trackStops, window.__wakeReleases, window.__cameraCalls]), [1, 1, 1]);
});
test('public portal terminal control loss rejects late getUserMedia and stale ready callbacks', async t => {
  const page = await portalWithFailureEvents(t);
  await page.evaluate(() => window.__installControl());
  await page.locator('#stopPhone').click();
  await page.evaluate(() => { window.__delayCamera = true; });
  await page.locator('#startPhone').click(); await page.waitForFunction(() => !!window.__resolveCamera);
  await page.evaluate(() => window.__lateControlError?.());
  // The pending permission result is not owned by the page until it resolves.
  assert.equal(await page.evaluate(() => window.phoneBooth.diagnostics().wanted), false);
  await page.evaluate(async () => { window.__resolveCamera(); window.__lateControlOpen(); await window.__lateControlMessage({ data: JSON.stringify({ type: 'ready' }) }); });
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  await assertPortalTerminated(page);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 2);
});
test('public portal terminal failure during transport preparation rejects late answer', async t => {
  const page = await portalWithFailureEvents(t, { delayTransport: true });
  await page.evaluate(() => window.__failPeer('failed'));
  await assertPortalTerminated(page);
  await page.evaluate(() => window.__resolveTransport());
  await page.waitForFunction(() => !window.phoneBooth.diagnostics().busy);
  await assertPortalTerminated(page);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 1);
});
test('review question label names the existing read-only question action', async t => {
  const { page } = await environment(t); await start(page);
  const generation = await request(page); await freeze(page, generation);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete', verdict: 'correct', strength: '正确', knowledgePoints: ['因式分解'] }), generation);
  const question = page.getByRole('button', { name: '本次题目', exact: true });
  assert.equal(await question.textContent(), '题目');
  assert.equal(await question.locator('use').getAttribute('href'), '#i-question');
  await page.locator('#reviewQuestion').focus(); await page.keyboard.press('Enter');
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'question_requested').length), 1);
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'review_requested').length), 1);
});

test('review retry keeps the current frozen frame and rejects replies from the failed attempt', async t => {
  const { page } = await environment(t, { width: 360, height: 280 });
  await start(page);
  const generation = await request(page), frame = await freeze(page, generation);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'error', message: '学校服务暂时不可用。' }), generation);
  const retry = page.getByRole('button', { name: '重试', exact: true });
  assert.equal(await retry.isVisible(), true);
  assert.ok((await retry.boundingBox()).height >= 44);
  assert.equal(await page.locator('#reviewQuestion').isVisible(), false);
  await retry.press('Enter');
  const payload = await page.evaluate(() => window.__messages.findLast(message => message.type === 'review_requested').payload);
  assert.equal(payload.generation, generation + 1);
  assert.equal(payload.heldAnswer.capturedAt, frame.capturedAt);
  assert.equal(await retry.isVisible(), false);
  assert.equal(await page.locator('#toggleReview').evaluate(button => button === document.activeElement), true);
  const retried = await freeze(page, payload.generation, true);
  assert.deepEqual(retried, { ...frame, generation: payload.generation });
  await rejectOld(page, generation);
  assert.equal(await page.evaluate(() => window.__messages.some(message => message.type === 'resume_requested')), false);
});

test('multiple knowledge points unfold locally without another request, losing focus or changing the frozen frame', async t => {
  for (const [width, height] of [[1200, 700], [580, 440], [360, 200]]) {
    const { page } = await environment(t, { width, height });
    await start(page);
    const generation = await request(page);
    const frame = await freeze(page, generation);
    const complete = (points, strength = '代入正确。') => page.evaluate(payload => window.booth.setReviewState(payload),
      { generation, state: 'complete', verdict: 'correct', strength, nextStep: '', knowledgePoints: points });
    const topics = ['集合', '全称量词', '分式不等式', '函数求值', '<b>去括号</b>'];
    await complete(topics);
    assert.equal(await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload.reviewFormat), 2);
    const button = page.locator('#toggleKnowledge');
    const visible = page.locator('#reviewKnowledge li:not([role="presentation"]):visible');
    assert.deepEqual(await visible.allTextContents(), topics.slice(0, 3));
    assert.equal(await button.textContent(), '+2');
    assert.equal(await button.getAttribute('aria-expanded'), 'false');
    await button.focus();
    await button.press('Enter');
    assert.deepEqual(await visible.allTextContents(), topics);
    assert.equal(await page.locator('#reviewKnowledge b').count(), 0);
    assert.equal(await button.getAttribute('aria-expanded'), 'true');
    assert.equal(await page.locator('#toggleKnowledge:focus').count(), 1);
    const box = await button.boundingBox();
    assert.ok(box.width >= 44 && box.height >= 44);
    assert.equal(await page.locator('#reviewCopy').evaluate(el => el.scrollWidth <= el.clientWidth + 1), true);
    await button.click();
    assert.equal(await visible.count(), 3);
    assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
    assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'review_requested').length), 1);
    await complete(topics.slice(0, 3));
    assert.equal(await button.isVisible(), false);
    assert.equal(await visible.count(), 3);
    await complete([], '字'.repeat(160));
    assert.equal(await visible.count(), 0);
    assert.equal(await page.locator('#reviewMessage').textContent(), '字'.repeat(160));
    await assert.rejects(complete(Array(13).fill('集合')), /知识点/);
    await assert.rejects(complete(['集合', '函数', '量词', '字'.repeat(25)]), /知识点/);
  }
});

test('single-image review hides the question and sends an explicit PPT comparison for the current generation', async t => {
  const { page } = await environment(t, { width: 360, height: 280 });
  await start(page);
  const generation = await request(page);
  await freeze(page, generation);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete', hasQuestion: false,
    verdict: 'uncertain', nextStep: '请将完整题目拍进画面，或点「对照 PPT 题目点评」。', knowledgePoints: [] }), generation);
  const compare = page.getByRole('button', { name: '对照 PPT 题目点评', exact: true });
  assert.equal(await page.locator('#reviewQuestion').isVisible(), false);
  assert.equal(await compare.isVisible(), true);
  const bounds = await compare.boundingBox();
  assert.ok(bounds.width >= 44 && bounds.height >= 44 && bounds.x + bounds.width <= 360 && bounds.y + bounds.height <= 280);
  assert.equal(await page.evaluate(() => window.__messages.some(message => message.type === 'compare_review_requested')), false);
  await page.locator('#toggleReview').press('Enter');
  assert.equal(await compare.isVisible(), false);
  await page.locator('#toggleReview').press('Enter');
  await compare.press('Enter');
  assert.deepEqual(await page.evaluate(() => window.__messages.filter(message => message.type === 'compare_review_requested')), [
    { type: 'compare_review_requested', payload: { generation } }
  ]);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete', hasQuestion: true,
    verdict: 'correct', strength: '等价变形正确。', knowledgePoints: ['等价变形'] }), generation);
  assert.equal(await page.locator('#reviewQuestion').isVisible(), true);
  assert.equal(await compare.isVisible(), false);
});

test('capture keeps the 2 MiB PNG and freshness limits with adaptive downscaling', async t => {
  const { page } = await environment(t); await start(page);
  const results = await page.evaluate(async () => {
    const { captureFrame } = await import('/assets/managed-review.js'); const now = performance.now(), source = document.getElementById('video');
    let stale = '', large = '';
    try { captureFrame(source, { lastFrameAt: now - 2001, now }); } catch (error) { stale = error.message; }
    const fake = () => ({ width: 0, height: 0, getContext: () => ({ setTransform() {}, translate() {}, rotate() {}, scale() {}, drawImage() {} }), toDataURL: () => 'data:image/png;base64,' + 'A'.repeat(3 * 1024 * 1024) });
    try { captureFrame(source, { lastFrameAt: now, now, createCanvas: fake }); } catch (error) { large = error.message; }
    const minimal = () => ({ ...fake(), toDataURL: () => 'data:image/png;base64,AA==' });
    const scaled = captureFrame({ videoWidth: 4000, videoHeight: 3000 }, { lastFrameAt: now, now, createCanvas: minimal });
    const attempts = [];
    const adaptive = () => ({ ...fake(), toDataURL() {
      attempts.push(this.height);
      return 'data:image/png;base64,' + (this.height > 1280 ? 'A'.repeat(3 * 1024 * 1024) : 'AA==');
    } });
    const rotated = captureFrame({ videoWidth: 1920, videoHeight: 1080 }, { rotation: 90, mirrored: true, lastFrameAt: now, now, createCanvas: adaptive });
    const detailed = document.createElement('canvas');
    detailed.width = detailed.videoWidth = 1920; detailed.height = detailed.videoHeight = 1080;
    const context = detailed.getContext('2d', { alpha: false });
    const pixels = context.createImageData(detailed.width, detailed.height);
    let noise = 123456789;
    for (let index = 0; index < pixels.data.length; index += 4) {
      noise ^= noise << 13; noise ^= noise >>> 17; noise ^= noise << 5;
      pixels.data[index] = noise >>> 24; pixels.data[index + 1] = noise >>> 16 & 255;
      pixels.data[index + 2] = noise >>> 8 & 255; pixels.data[index + 3] = 255;
    }
    context.putImageData(pixels, 0, 0);
    const started = performance.now(), actual = captureFrame(detailed, { lastFrameAt: started, now: started });
    const encodeMs = Math.round(performance.now() - started);
    const size = dataUrl => atob(dataUrl.split(',')[1]).length;
    const actualPng = { before: size(detailed.toDataURL()), after: size(actual.dataUrl), width: actual.width, height: actual.height, encodeMs };
    return { stale, large, width: scaled.width, height: scaled.height, attempts, output: [rotated.width, rotated.height, rotated.rotation, rotated.mirrored], actualPng };
  });
  assert.match(results.stale, /新鲜画面/); assert.match(results.large, /2 MiB/); assert.equal(results.width, 1920); assert.equal(results.height, 1440);
  assert.deepEqual(results.attempts, [1920, 1600, 1280]);
  assert.deepEqual(results.output, [720, 1280, 90, true]);
  assert.ok(results.actualPng.before > 2 * 1024 * 1024 && results.actualPng.after <= 2 * 1024 * 1024 && results.actualPng.width < 1920);
  t.diagnostic('1080p detail-stress PNG: ' + JSON.stringify(results.actualPng));
});

test('a successful USB selection and its orientation are preselected on reload without opening the camera', async t => {
  const { page } = await environment(t);
  await page.locator('#chooseCamera').click();
  await page.locator('#cameraSelect').selectOption('synthetic-camera');
  await page.locator('#connectCamera').click();
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
  await showTools(page);
  await page.locator('#moreButton').click();
  await page.locator('#rotateVideo').click();
  await page.locator('#moreButton').click();
  await page.locator('#mirrorVideo').click();
  await page.evaluate(() => {
    const key = 'iceclass.video-booth.camera-preferences';
    const saved = JSON.parse(localStorage.getItem(key));
    saved[0].id = 'old-device-id';
    localStorage.setItem(key, JSON.stringify(saved));
  });
  await page.reload();
  await page.getByRole('button', { name: '打开 合成摄像头' }).waitFor();
  assert.deepEqual(await page.evaluate(() => [window.__cameraCalls, document.getElementById('cameraSelect').value]), [0, 'synthetic-camera']);
  await start(page);
  assert.deepEqual(await page.locator('#video').evaluate(node => {
    const { a, b, c, d } = new DOMMatrix(getComputedStyle(node).transform);
    return [a, b, c, d];
  }), [0, -1, -1, 0]);
});

test('restoring a minimized window keeps live state and still rejects stale snapshots', async t => {
  const { page } = await environment(t); await start(page);
  await page.evaluate(() => {
    window.__synthRunning = false;
    Object.defineProperty(document, 'hidden', { configurable: true, value: true });
    document.dispatchEvent(new Event('visibilitychange'));
  });
  await page.waitForTimeout(2100);
  await page.evaluate(() => {
    Object.defineProperty(document, 'hidden', { configurable: true, value: false });
    document.dispatchEvent(new Event('visibilitychange'));
  });
  assert.equal(await page.locator('#empty').isVisible(), false);
  await page.evaluate(() => document.getElementById('requestReview').click());
  assert.match(await page.locator('#status').textContent(), /新鲜画面|恢复|中断/);
  assert.equal(await page.evaluate(() => window.__messages.some(message => message.type === 'review_requested')), false,
    'stale pixels are rejected before any billable request');
  await page.evaluate(() => { window.__synthRunning = true; });
  await page.waitForFunction(() => document.getElementById('stage').classList.contains('has-video'));
});

function windowMoves(page) {
  return page.evaluate(() => window.__messages
    .filter(({ type, payload }) => type === 'window' && ['drag', 'move'].includes(payload.action))
    .map(({ payload }) => payload));
}
function touchInput(cdp, type, ...points) {
  return cdp.send('Input.dispatchTouchEvent', { type, touchPoints: points.map(([id, x, y]) => ({ id, x, y })) });
}
function assertWindowMove(messages, dx, dy) {
  assert.deepEqual(messages[0], { action: 'move', phase: 'start', dx: 0, dy: 0 });
  assert.ok(messages.slice(1, -1).every(message => message.action === 'move' && message.phase === 'move'));
  assert.deepEqual(messages.at(-1), { action: 'move', phase: 'end', dx, dy });
}

test('a second touch ends the window drag before pinching, and a zoomed picture pans without moving the window', async t => {
  const { page, context } = await environment(t, { width: 360, height: 280, hasTouch: true });
  await start(page, { clean: true });
  const cdp = await context.newCDPSession(page);
  const input = (type, ...points) => touchInput(cdp, type, ...points);
  await input('touchStart', [1, 120, 125]);
  await input('touchMove', [1, 145, 140]);
  await page.waitForFunction(() => window.__messages.some(({ payload }) => payload.action === 'move' && payload.phase === 'move'));
  await input('touchStart', [2, 215, 140]);
  const drag = await windowMoves(page);
  assertWindowMove(drag, 25, 15);
  await input('touchMove', [1, 90, 140], [2, 270, 140]);
  await input('touchEnd');
  const transform = () => page.locator('#mediaPlane').evaluate(node => {
    const matrix = new DOMMatrix(getComputedStyle(node).transform);
    return [matrix.a, matrix.e];
  });
  const zoomed = await transform();
  assert.ok(zoomed[0] > 2 && zoomed[0] < 4, `pinch scale ${zoomed[0]}`);
  await input('touchStart', [3, 180, 140]);
  await input('touchMove', [3, 215, 140]);
  await input('touchEnd');
  const panned = await transform();
  assert.equal(panned[0], zoomed[0]);
  assert.ok(panned[1] > zoomed[1]);
  assert.equal(await page.locator('#stopVideo').isVisible(), true);
  assert.equal(await page.locator('#moreButton').isVisible(), true);
  assert.equal(await page.locator('#sourceButton').isVisible(), false);
  assert.deepEqual(await windowMoves(page), drag);
});

test('touch and pen drag the handle while zoomed, with capture, cancellation and a full hide delay after release', async t => {
  const { page, context } = await environment(t, { width: 360, height: 280, hasTouch: true, deviceScaleFactor: 1.5 });
  const cdp = await context.newCDPSession(page);
  await start(page, { clean: true });
  await page.locator('#toggleControls').tap();
  await page.mouse.move(180, 140);
  await page.mouse.wheel(0, -180);
  await page.locator('#zoomBadge').waitFor();
  const layer = page.locator('#mediaPlane'), transform = await layer.evaluate(node => node.style.transform);
  // The native viewport would follow the pointer. Move outside the handle to check that capture keeps routing input.
  await touchInput(cdp, 'touchStart', [1, 28, 28]);
  await touchInput(cdp, 'touchMove', [1, 98, 63]);
  await page.waitForFunction(() => window.__messages.some(({ payload }) => payload.action === 'move' && payload.phase === 'move'));
  await new Promise(resolve => setTimeout(resolve, 3650));
  assert.equal(await page.locator('#toggleControls').getAttribute('aria-expanded'), 'true');
  await touchInput(cdp, 'touchCancel');
  const touch = await windowMoves(page);
  assertWindowMove(touch, 70, 35);
  assert.equal(await page.locator('#toggleControls').getAttribute('aria-expanded'), 'true');

  const pen = (type, x, y, buttons) => cdp.send('Input.dispatchMouseEvent', { type, x, y, button: buttons || type === 'mouseReleased' ? 'left' : 'none', buttons, pointerType: 'pen' });
  await pen('mousePressed', 28, 28, 1);
  await pen('mouseMoved', 84, 110, 1);
  await pen('mouseReleased', 90, 115, 0);
  const stylus = (await windowMoves(page)).slice(touch.length);
  assertWindowMove(stylus, 62, 87);
  await page.waitForFunction(() => document.getElementById('toggleControls').getAttribute('aria-expanded') === 'false', null, { timeout: 5500 });
  assert.equal(await layer.evaluate(node => node.style.transform), transform);
});

test('touch at 100% moves the window with clean or expanded tools, while a short tap still toggles or dismisses', async t => {
  const { page, context } = await environment(t, { width: 360, height: 280, hasTouch: true });
  const cdp = await context.newCDPSession(page);
  await start(page, { clean: true });
  const expanded = () => page.locator('#toggleControls').getAttribute('aria-expanded');
  await page.touchscreen.tap(180, 128);
  assert.equal(await expanded(), 'true');
  await page.touchscreen.tap(180, 128);
  assert.equal(await expanded(), 'false');
  for (const [id, initial] of [[1, 'false'], [2, 'true']]) {
    if (initial === 'true') await showTools(page);
    assert.equal(await expanded(), initial);
    const count = (await windowMoves(page)).length;
    await touchInput(cdp, 'touchStart', [id, 180, 128]);
    await touchInput(cdp, 'touchMove', [id, 187, 128]);
    assert.equal((await windowMoves(page)).length, count);
    await touchInput(cdp, 'touchMove', [id, 225, 150]);
    await touchInput(cdp, 'touchEnd');
    assertWindowMove((await windowMoves(page)).slice(count), 45, 22);
    assert.equal(await expanded(), initial);
  }
  await page.locator('#moreButton').click();
  await page.mouse.click(35, 115);
  assert.equal(await page.locator('#morePanel').isVisible(), false);
  assert.equal(await expanded(), 'true');
});

test('the idle canvas moves independently of camera and source controls', async t => {
  const { page, context } = await environment(t, { width: 360, height: 280, hasTouch: true });
  const cdp = await context.newCDPSession(page);
  await page.locator('#chooseCamera').tap();
  await page.locator('#closeSource').tap();
  await touchInput(cdp, 'touchStart', [1, 30, 120]);
  await touchInput(cdp, 'touchMove', [1, 75, 153]);
  await touchInput(cdp, 'touchEnd');
  const drag = await windowMoves(page);
  assertWindowMove(drag, 45, 33);
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  await page.locator('#chooseCamera').click();
  await page.locator('#closeSource').click();
  await page.locator('#startCamera').click();
  await page.waitForFunction(() => window.__cameraCalls === 1 && document.getElementById('empty').hidden);
  assert.deepEqual(await windowMoves(page), drag);
});

test('narrow floating picture supports wheel, Ctrl+wheel, and viewport arrow steps through freeze', async t => {
  const { page } = await environment(t, { width: 360, height: 280, deviceScaleFactor: 1.5 });
  await start(page, { clean: true });
  const layer = page.locator('#mediaPlane');
  const viewport = () => layer.evaluate(node => {
    const matrix = new DOMMatrix(getComputedStyle(node).transform);
    return [matrix.a, matrix.e, matrix.f];
  });
  await page.mouse.move(180, 140);
  await page.mouse.wheel(0, -180);
  await page.waitForFunction(() => new DOMMatrix(getComputedStyle(document.getElementById('mediaPlane')).transform).a > 1);
  for (const delta of [-120, -6]) {
    const [wheelScale] = await viewport();
    await page.keyboard.down('Control');
    await page.mouse.wheel(0, delta);
    await page.keyboard.up('Control');
    await page.waitForFunction(scale => new DOMMatrix(getComputedStyle(document.getElementById('mediaPlane')).transform).a > scale, wheelScale);
  }
  assert.deepEqual(await page.evaluate(() => [innerWidth, innerHeight, visualViewport.scale]), [360, 280, 1]);
  await page.getByRole('button', { name: '显示展台工具栏' }).press('Enter');
  await page.locator('#stage').focus();
  for (let counter = 0; counter < 4; counter++) await page.keyboard.press('=');
  const [scale] = await viewport();
  assert.deepEqual((await viewport()).slice(1), [0, 0]);
  for (const [key, x, y] of [['ArrowLeft', 24, 0], ['ArrowRight', 0, 0], ['ArrowUp', 0, 24], ['ArrowDown', 0, 0]]) {
    await page.keyboard.press(key);
    assert.deepEqual(await viewport(), [scale, x, y], key);
  }
  await page.mouse.move(180, 140);
  await page.mouse.down();
  await page.mouse.move(212, 163);
  await page.mouse.up();
  const panned = [scale, 32, 23];
  assert.deepEqual(await viewport(), panned);
  await page.locator('#pauseVideo').click();
  assert.deepEqual(await viewport(), panned);
  assert.equal(await page.locator('#frozenFrame').isVisible(), true);
  const frozen = await page.locator('#frozenFrame').getAttribute('src');
  await page.setViewportSize({ width: 580, height: 440 });
  assert.deepEqual(await viewport(), panned);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frozen);
  assert.deepEqual(await layer.evaluate(node => [node.clientWidth, node.clientHeight]), [580, 440]);
  await page.setViewportSize({ width: 360, height: 280 });
  await page.locator('#stage').focus();
  await page.keyboard.press('0');
  assert.equal(await layer.evaluate(node => node.style.transform), '');
});
test('pixel, line and page wheels remain proportional and the toolbar zoom badge resets the view', async t => {
  const { page } = await environment(t, { width: 360, height: 280, deviceScaleFactor: 1.5, forcedColors: 'active' });
  await start(page);
  const badge = page.locator('#zoomBadge');
  const scale = () => page.locator('#mediaPlane').evaluate(node => new DOMMatrix(node.style.transform).a);
  const wheel = (deltaY, deltaMode) => page.locator('#stage').dispatchEvent('wheel', {
    deltaY, deltaMode, clientX: 180, clientY: 140, bubbles: true, cancelable: true,
  });
  assert.equal(await badge.isVisible(), false);
  await wheel(-4, 0);
  await badge.waitFor();
  const smallStep = await scale();
  assert.ok(smallStep > 1.01 && smallStep < 1.02, `one -4 CSS-pixel step gave ${smallStep}×`);
  assert.equal(await badge.textContent(), '101%');
  assert.ok(await inFirstView(page, 'zoomBadge'));
  assert.ok(await inFirstView(page, 'moreButton'));
  await badge.press('Enter');
  assert.equal(await scale(), 1);
  assert.equal(await badge.isVisible(), false);
  assert.equal(await page.locator('#stage').evaluate(node => node === document.activeElement), true);
  for (const mode of [1, 2]) {
    await wheel(-1, mode);
    assert.ok(await scale() > 1.10 && await scale() < 1.12);
    await badge.click();
  }
  await wheel(-2000, 0);
  assert.equal(await scale(), 1.25);
  await page.locator('#toggleControls').click();
  assert.equal(await badge.isVisible(), false);
  await showTools(page);
  assert.equal(await badge.textContent(), '125%');
});
test('picture drags at 100% leave tools alone and double-click resets zoom in pure view', async t => {
  const { page } = await environment(t, { width: 360, height: 280 });
  await start(page, { clean: true });
  const toggle = page.locator('#toggleControls'), layer = page.locator('#mediaPlane');
  const drag = async () => {
    await page.mouse.move(180, 140);
    await page.mouse.down();
    await page.mouse.move(212, 163, { steps: 4 });
    await page.mouse.up();
  };
  await drag();
  assert.equal(await toggle.getAttribute('aria-expanded'), 'false');
  assert.equal(await layer.evaluate(node => node.style.transform), '');
  assertWindowMove(await windowMoves(page), 32, 23);
  await page.mouse.click(180, 140);
  assert.equal(await toggle.getAttribute('aria-expanded'), 'true');
  await drag();
  assert.equal(await toggle.getAttribute('aria-expanded'), 'true');
  await page.mouse.click(180, 140);
  assert.equal(await toggle.getAttribute('aria-expanded'), 'false');
  await page.mouse.wheel(0, -180);
  await page.locator('#mediaPlane.zoomed').waitFor();
  await page.mouse.dblclick(180, 140);
  assert.equal(await layer.evaluate(node => node.style.transform), '');
  assert.equal(await toggle.getAttribute('aria-expanded'), 'false');

  await page.mouse.wheel(0, -180);
  await page.locator('#mediaPlane.zoomed').waitFor();
  await page.mouse.click(180, 140);
  assert.equal(await toggle.getAttribute('aria-expanded'), 'true');
  await page.mouse.click(180, 140);
  assert.equal(await toggle.getAttribute('aria-expanded'), 'false');
  await page.mouse.click(180, 140);
  assert.equal(await toggle.getAttribute('aria-expanded'), 'true');
  await page.locator('#moreButton').click();
  const reset = page.locator('#zoomReset');
  assert.equal(await reset.isEnabled(), true);
  await reset.press('Enter');
  assert.equal(await reset.isEnabled(), false);
  assert.equal(await reset.textContent(), '100%');
  assert.equal(await layer.evaluate(node => node.style.transform), '');
  await page.locator('#zoomIn:focus-visible').waitFor();
});
function inFirstView(page, id, size = 44) {
  return page.locator('#' + id).evaluate((node, minimum) => {
    const r = node.getBoundingClientRect();
    const panel = node.closest('.popover')?.getBoundingClientRect();
    if (r.width < minimum || r.height < minimum || r.left < 0 || r.right > innerWidth || r.top < 0 || r.bottom > innerHeight) return false;
    if (panel && (r.left < panel.left || r.right > panel.right || r.top < panel.top || r.bottom > panel.bottom)) return false;
    const x = r.x + r.width / 2, y = r.y + r.height / 2;
    const points = [[x, y], [x, r.top + 1], [x, r.bottom - 1], [r.left + 1, y], [r.right - 1, y]];
    return points.every(([px, py]) => node.contains(document.elementFromPoint(px, py)));
  }, size);
}
async function assertPicturePanelFits(page) {
  for (const id of ['selectFocus', 'comparisonTools', 'rotateVideo', 'mirrorVideo', 'sourceButton', 'zoomOut', 'zoomReset', 'zoomIn', 'resetProcess', 'openWorkshop']) {
    assert.ok(await inFirstView(page, id), `${id} has a fully reachable 44px target`);
  }
  const layout = await page.locator('#morePanel').evaluate(panel => {
    const bounds = panel.getBoundingClientRect();
    const top = document.querySelector('.topbar').getBoundingClientRect();
    const bottom = document.querySelector('.display-tools').getBoundingClientRect();
    return {
      fits: bounds.top >= top.bottom && bounds.bottom <= bottom.top,
      height: panel.clientHeight, contentHeight: panel.scrollHeight,
      width: panel.clientWidth, contentWidth: panel.scrollWidth
    };
  });
  assert.equal(layout.fits, true, 'panel is between the two docks');
  assert.equal(layout.contentHeight, layout.height, 'panel fits without a vertical scrollbar');
  assert.equal(layout.contentWidth, layout.width, 'panel fits without a horizontal scrollbar');
}

for (const [width, height] of [[360, 280], [580, 440]]) test(`floating source first view and QR access ${width}x${height}`, async t => {
  const env = await environment(t, { width, height });
  const { page } = env;
  await page.locator('#chooseCamera').focus();
  await page.keyboard.press('Enter');
  await page.locator('#localSource:focus').waitFor();
  for (const id of ['localSource', 'phoneSource', 'closeSource', 'cameraSelect', 'refreshDevices', 'connectCamera']) {
    assert.ok(await inFirstView(page, id), id);
  }
  await page.keyboard.press('Escape');
  await page.locator('#chooseCamera:focus').waitFor();

  await page.locator('#choosePhone').focus();
  await page.keyboard.press('Enter');
  await page.locator('#phoneSource:focus').waitFor();
  assert.equal(await page.getByRole('button', { name: '正在准备…' }).isDisabled(), true);
  assert.equal(await preparationAttempts(page), 1);
  env.setConfig({ ...env.getConfig(), equipment: { certificateReady: true }, connection: { ready: true, ssid: 'SyntheticClassroomAccessPoint_01' } });
  await page.evaluate(() => window.booth.setNativeStatus('手机连接已准备，请扫码。'));
  await page.locator('#wifiQr').waitFor();
  await page.waitForFunction(() => ['wifiQr', 'phoneQr'].every(id => document.getElementById(id).naturalWidth > 0));
  assert.ok(await inFirstView(page, 'wifiQr', 152), 'Wi-Fi QR');
  assert.ok(await inFirstView(page, 'preparePhone'), 'reprepare button with QR');
  if (width === 360) {
    assert.equal(await page.locator('#phoneQr').isVisible(), false);
    assert.equal(await page.locator('#wifiStep').getAttribute('aria-pressed'), 'true');
    for (const id of ['wifiStep', 'cameraStep']) assert.ok(await inFirstView(page, id), id);
    await page.locator('#wifiStep').focus();
    await page.keyboard.press('Tab');
    await page.locator('#cameraStep:focus').waitFor();
    await page.keyboard.press('Enter');
    assert.equal(await page.locator('#cameraStep').getAttribute('aria-pressed'), 'true');
    assert.equal(await page.locator('#wifiQr').isVisible(), false);
  } else {
    assert.equal(await page.locator('#qrSteps').isVisible(), false);
  }
  assert.ok(await inFirstView(page, 'phoneQr', 152), 'camera QR');
  assert.ok(await inFirstView(page, 'preparePhone'), 'reprepare button with camera QR');
  assert.equal(await page.locator('#sourcePanel').evaluate(node => node.scrollTop), 0);
  await page.keyboard.press('Escape');
  await page.locator('#choosePhone:focus').waitFor();

  await page.locator('#chooseCamera').click();
  await page.locator('#connectCamera').click();
  await page.locator('#sourcePanel').waitFor({ state: 'hidden' });
  await page.waitForFunction(() => !document.getElementById('requestReview').disabled);
});

for (const [width, height, deviceScaleFactor] of [[580, 440, 1], [360, 280, 1], [580, 440, 1.5], [360, 280, 1.5]]) test(`local camera stats stay in the source panel at ${width}x${height} DPR ${deviceScaleFactor}`, async t => {
  const { page } = await environment(t, { width, height, deviceScaleFactor });
  const stats = page.locator('#sourceStats');
  await page.locator('#chooseCamera').click();
  assert.equal(await stats.isVisible(), false);
  await page.locator('#connectCamera').click();
  await page.locator('#sourcePanel').waitFor({ state: 'hidden' });
  await page.getByRole('button', { name: '显示展台工具栏' }).press('Enter');
  await moreAction(page, 'sourceButton');
  await stats.filter({ hasText: /电脑 \/ USB · 640×480 · [\d.]+\s+fps/ }).waitFor({ timeout: 5000 });
  assert.ok(await inFirstView(page, 'sourceStats', 12));
  assert.equal(await stats.getAttribute('tabindex'), null);
  assert.equal(await page.locator('#sourcePanel').evaluate(node => node.scrollHeight <= node.clientHeight), true);
  await page.locator('#closeSource').press('Enter');
  assert.equal(await stats.isVisible(), false);
});

test('floating resize grip uses one native mouse request and keeps touch deltas and keyboard steps', async t => {
  const { page, context } = await environment(t, { width: 360, height: 280, deviceScaleFactor: 1.5, hasTouch: true });
  const grip = page.getByRole('button', { name: '调整浮窗大小' });
  assert.ok(await inFirstView(page, 'resizeGrip', 48));
  const { x, y, width, height } = await grip.boundingBox();
  assert.deepEqual([width, height], [48, 48]);
  const cx = x + width / 2, cy = y + height / 2;
  const messages = () => page.evaluate(() => window.__messages.filter(message => message.type === 'window' && message.payload.action.startsWith('resize')).map(message => message.payload));

  await page.mouse.click(cx, cy, { button: 'right' });
  assert.deepEqual(await messages(), []);
  await page.mouse.move(cx, cy);
  await page.mouse.down();
  await page.mouse.move(cx - 24, cy - 16);
  await page.mouse.move(cx - 60, cy - 39);
  await page.mouse.up();
  assert.deepEqual(await messages(), [{ action: 'resize_mouse', hit: 17 }]);

  const cdp = await context.newCDPSession(page);
  const touch = (type, ...points) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints: points.map(([x, y]) => ({ x, y })) });
  await touch('touchStart', [cx, cy]);
  await touch('touchMove', [cx - 24, cy - 16]);
  await touch('touchMove', [cx - 60, cy - 39]);
  await touch('touchEnd');
  const dragMessages = (await messages()).slice(1);
  assert.deepEqual(dragMessages[0], { action: 'resize', phase: 'start', dx: 0, dy: 0 });
  assert.deepEqual(dragMessages.at(-1), { action: 'resize', phase: 'end', dx: -60, dy: -39 });
  assert.ok(dragMessages.slice(1, -1).every(message => message.phase === 'move'));
  assert.ok(dragMessages.length <= 4);
  await page.locator('#chooseCamera').focus();
  await page.keyboard.press('Tab');
  await page.locator('#resizeGrip:focus-visible').waitFor();
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowUp');
  assert.deepEqual((await messages()).slice(1 + dragMessages.length), [
    { action: 'resize', phase: 'step', dx: 16, dy: 0 },
    { action: 'resize', phase: 'step', dx: 0, dy: -16 }
  ]);
  await page.mouse.move(1, 120);
  assert.equal(await page.locator('#stage').evaluate(node => getComputedStyle(node).cursor), 'ew-resize');
  await page.mouse.click(1, 120);
  assert.deepEqual((await messages()).at(-1), { action: 'resize_mouse', hit: 10 });

  await page.locator('#chooseCamera').click();
  assert.ok(await inFirstView(page, 'closeSource'));
  await page.keyboard.press('Escape');
  await page.locator('#chooseCamera:focus').waitFor();
  assert.deepEqual(await page.evaluate(() => window.__messages
    .filter(message => message.type === 'window' && message.payload.action === 'source_panel')
    .map(message => message.payload.open)), [true, false]);
});

for (const [width, height] of [[580, 440], [360, 280]]) test(`layout, keyboard and visible actions ${width}x${height}`, async t => {
  const { page } = await environment(t, { width, height, hasTouch: true, deviceScaleFactor: 1.5 });
  const reachable = id => inFirstView(page, id);
  const assertBorderless = async () => {
    const layout = await page.locator('#stage').evaluate(stage => {
      const r = stage.getBoundingClientRect(), style = getComputedStyle(stage);
      const corners = [[0, 0], [innerWidth - 1, 0], [0, innerHeight - 1], [innerWidth - 1, innerHeight - 1]];
      return { bounds: [r.x, r.y, r.width, r.height], border: style.borderWidth, radius: style.borderRadius,
        stageAtEdges: corners.every(([x, y]) => stage.contains(document.elementFromPoint(x, y))) };
    });
    assert.deepEqual(layout, { bounds: [0, 0, width, height], border: '0px', radius: '0px', stageAtEdges: true });
  };
  assert.equal(await page.locator('#restoreWindow, #floatWindow, .workbench-illustration').count(), 0);
  assert.equal(await page.evaluate(() => typeof window.booth.setFloating), 'undefined');
  await assertBorderless();
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
  assert.equal(await page.locator('#startCamera').evaluate(node => node === document.activeElement), true);
  for (const id of ['startCamera', 'choosePhone', 'chooseCamera', 'minimizeWindow', 'closeWindow', 'openWorkshopEmpty', 'resizeGrip']) {
    assert.ok(await reachable(id), id);
  }
  assert.equal(await page.locator('#moreButton').isVisible(), false);
  await page.locator('#openWorkshopEmpty').click();
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'open_workshop').length), 1);
  assert.equal(await page.locator('#requestReview').isVisible(), false);
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, `floating-ready-${width}x${height}.png`) });
  await page.locator('#chooseCamera').focus();
  await page.keyboard.press('Enter');
  assert.ok(await reachable('closeSource'));
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('#chooseCamera').evaluate(node => node === document.activeElement), true);

  await page.evaluate(() => { window.__cameraError = 'NotAllowedError'; });
  await page.locator('#startCamera').click();
  await page.locator('#status.error').waitFor();
  assert.match(await page.locator('#status').textContent(), /摄像头权限/);
  const error = await page.locator('#status').boundingBox(), retry = await page.locator('#startCamera').boundingBox();
  assert.ok(error.y + error.height <= retry.y);
  await page.evaluate(() => { window.__cameraError = null; });
  await start(page, { clean: true });
  await assertBorderless();
  const show = page.getByRole('button', { name: '显示展台工具栏' });
  await show.waitFor();
  for (const id of ['pauseVideo', 'requestReview', 'listenLesson', 'moreButton', 'stopVideo']) assert.ok(await reachable(id), id);
  assert.equal(await page.locator('#sourceButton').isVisible(), false);
  assert.ok(await reachable('resizeGrip'));
  assert.ok(await reachable('toggleControls'));
  assert.equal(await show.getAttribute('aria-expanded'), 'false');
  assert.deepEqual(await show.evaluate(node => {
    const rect = node.getBoundingClientRect(), hint = getComputedStyle(node, '::before');
    return [rect.left + rect.width / 2, hint.width, hint.height, hint.opacity];
  }), [width / 2, '36px', '4px', '0']);
  assert.equal(await page.locator('#resizeGrip svg').evaluate(node => getComputedStyle(node).visibility), 'hidden');
  assert.equal(await page.locator('#stage').evaluate(node => getComputedStyle(node, '::after').content), 'none');
  await page.touchscreen.tap(width / 2, height / 2);
  for (const group of ['.movement-tools', '.source-and-window', '.display-tools', '.primary-tools']) {
    assert.equal(await page.locator(group).evaluate(node => {
      const glass = getComputedStyle(node, '::before');
      return glass.borderWidth === '1px' && glass.backdropFilter === 'none';
    }), true, group);
  }
  for (const id of ['dragHandle', 'toggleControls', 'minimizeWindow', 'closeWindow', 'pauseVideo', 'moreButton', 'requestReview', 'stopVideo', 'resizeGrip']) {
    assert.ok(await reachable(id), id);
    assert.equal(await page.locator('#' + id).evaluate(node => getComputedStyle(node).borderWidth), '0px', id);
  }
  assert.equal(await page.locator('#stopVideo span').isVisible(), true);
  assert.equal(await page.getByRole('button', { name: '停止展示' }).count(), 1);
  await page.touchscreen.tap(width / 2, height / 2);
  assert.equal(await page.locator('#stopVideo').isVisible(), true);
  await page.locator('#resizeGrip').focus();
  for (const id of ['stopVideo', 'moreButton', 'listenLesson', 'requestReview', 'pauseVideo', 'toggleControls']) {
    await page.keyboard.press('Shift+Tab');
    assert.equal(await page.evaluate(() => document.activeElement.id), id);
  }
  await page.locator('#toggleControls:focus-visible').waitFor();
  assert.equal(await show.evaluate(node => getComputedStyle(node, '::before').opacity), '1');
  await page.keyboard.press('Enter');
  assert.ok(await reachable('stopVideo'));
  assert.ok(await reachable('requestReview')); assert.ok(await reachable('stopVideo'));
  const generation = await request(page); await freeze(page, generation);
  assert.ok(await reachable('resumeReview')); assert.ok(await reachable('stopVideo'));
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete',
    verdict: 'correct', strength: '写出两个根，再逐一代回原式检验。'.repeat(7), knowledgePoints: ['一元二次不等式求解', '代入原式检验方程的根'] }), generation);
  assert.ok(await reachable('reviewQuestion'));
  assert.ok(await reachable('toggleReview'));
  const review = await page.locator('#reviewPanel').boundingBox(), resume = await page.locator('#resumeReview').boundingBox();
  assert.ok(review.y + review.height <= resume.y);
  const tools = await page.locator('.primary-tools').boundingBox();
  assert.equal(review.x + review.width, tools.x + tools.width, 'review card aligns with the primary controls');
  assert.ok(await reachable('resumeReview'));
  assert.equal(await page.locator('#status').evaluate(node => getComputedStyle(node).clipPath), 'inset(50%)');
  if (width === 360) {
    await page.locator('#reviewDetails.has-more').waitFor();
    assert.equal(await page.locator('#reviewCopy').getAttribute('tabindex'), '0');
    await page.locator('#reviewCopy').focus();
    await page.keyboard.press('End');
    await page.locator('#reviewDetails.has-more').waitFor({ state: 'detached' });
    assert.equal(await page.locator('#reviewKnowledge li').last().evaluate(node => {
      const text = node.getBoundingClientRect(), scroll = node.closest('#reviewCopy').getBoundingClientRect();
      return text.bottom <= scroll.bottom && text.top >= scroll.top;
    }), true);
  }
  const frozen = await page.locator('#frozenFrame').getAttribute('src');
  const collapse = page.getByRole('button', { name: '收起点评' });
  await collapse.focus(); await page.keyboard.press('Enter');
  await page.locator('#toggleReview:focus').waitFor();
  assert.equal(await page.locator('#reviewCopy').isVisible(), false);
  assert.equal(await page.locator('#reviewQuestion').isVisible(), false);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frozen);
  assert.equal(await page.evaluate(() => window.__messages.some(message => message.type === 'resume_requested')), false);
  assert.ok(await reachable('resumeReview'));
  await page.getByRole('button', { name: '展开点评' }).click();
  assert.ok(await reachable('reviewQuestion'));
  if (process.env.BOOTH_SCREENSHOTS === '1' && width === 360) await page.screenshot({ path: path.join(shots, 'workbench-review-360.png') });
  await page.locator('#resumeReview').focus(); await page.keyboard.press('Enter');
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  await page.getByRole('button', { name: '显示展台工具栏' }).press('Enter');
  await page.locator('#moreButton').focus(); await page.keyboard.press('Enter');
  await assertPicturePanelFits(page);
  await page.locator('#openWorkshop').focus();
  assert.notEqual(await page.locator('#openWorkshop').evaluate(node => getComputedStyle(node).outlineWidth), '0px');
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('#moreButton').evaluate(node => node === document.activeElement), true);
  const ring = await page.locator('#moreButton').evaluate(node => getComputedStyle(node).outlineWidth); assert.notEqual(ring, '0px');
  await page.keyboard.press('Enter');
  await page.locator('#openWorkshop').click();
  assert.equal(await page.evaluate(() => window.__messages.filter(message => message.type === 'open_workshop').length), 2);
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth && document.documentElement.scrollHeight <= innerHeight));
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, `workbench-${width}x${height}.png`) });
});
test('floating controls time out only on an unobstructed live picture', async t => {
  const { page } = await environment(t, { width: 580, height: 440 });
  await start(page, { clean: true });
  const show = page.getByRole('button', { name: '显示展台工具栏' });
  const tapPaper = () => page.mouse.click(110, 215);
  const afterHideDelay = () => new Promise(resolve => setTimeout(resolve, 3700));
  await show.waitFor();
  await tapPaper();
  await page.locator('#windowControls').waitFor();
  await show.waitFor({ timeout: 5200 });

  await tapPaper();
  await moreAction(page, 'sourceButton');
  await page.locator('#localSource:focus').waitFor();
  await afterHideDelay();
  assert.equal(await page.locator('#sourcePanel').isVisible(), true);
  assert.equal(await show.count(), 0);
  await tapPaper();
  assert.equal(await page.locator('#sourcePanel').isVisible(), false);

  await page.locator('#pauseVideo').click();
  await afterHideDelay();
  assert.equal(await page.locator('#frozenFrame').isVisible(), true);
  assert.equal(await show.count(), 0);
  await page.getByRole('button', { name: '继续展示' }).click();
  await show.waitFor();
  assert.equal(await page.locator('#toggleControls:focus-visible').count(), 0);
  await page.evaluate(() => window.booth.setNativeStatus('无法连接摄像头，请重试。'));
  await afterHideDelay();
  assert.equal(await page.locator('#status.error').isVisible(), true);
  assert.equal(await show.count(), 0);
});
test('touch and mouse tool actions still time out while keyboard navigation holds the tools open', { timeout: 40000 }, async t => {
  const { page } = await environment(t, { width: 360, height: 280, hasTouch: true, deviceScaleFactor: 1.5 });
  page.setDefaultTimeout(5500);
  await start(page, { clean: true });
  const show = page.getByRole('button', { name: '显示展台工具栏' });
  const hide = page.getByRole('button', { name: '隐藏工具栏' });
  const control = id => page.locator('#' + id);
  const open = async () => { await page.touchscreen.tap(135, 135); await hide.waitFor(); };
  async function timesOut(id) {
    assert.equal(await control(id).evaluate(node => node.matches(':focus-visible')), false, id);
    await hide.waitFor();
    await show.waitFor({ timeout: 5100 });
    assert.equal(await page.locator('#toggleControls:focus-visible').count(), 0);
  }

  await show.tap();
  await timesOut('toggleControls');
  for (const action of ['rotateVideo', 'mirrorVideo']) {
    await open();
    await control('moreButton').click();
    await control(action).click();
    await page.locator('#moreButton:focus').waitFor();
    await timesOut('moreButton');
  }
  for (const closer of ['closeSource', 'moreButton']) {
    await open();
    await moreAction(page, 'sourceButton');
    assert.ok(await inFirstView(page, 'stopVideo'), 'source chooser never covers Stop');
    assert.ok(await inFirstView(page, 'moreButton'), 'the same button can dismiss the chooser');
    await control(closer).click();
    await page.locator('#moreButton:focus').waitFor();
    await timesOut('moreButton');
  }
  await open();
  const grip = await control('resizeGrip').boundingBox();
  await page.mouse.move(grip.x + 22, grip.y + 22);
  await page.mouse.down();
  await page.mouse.move(grip.x + 39, grip.y + 38);
  await page.mouse.up();
  assert.deepEqual(await page.evaluate(() => window.__messages.filter(message => message.payload.action?.startsWith('resize')).map(message => message.payload.action)), ['resize_mouse']);
  await timesOut('resizeGrip');

  // Walk through every direct action before returning to the wake target.
  for (const id of ['stopVideo', 'moreButton', 'listenLesson', 'requestReview', 'pauseVideo', 'toggleControls']) {
    await page.keyboard.press('Shift+Tab');
    assert.equal(await page.evaluate(() => document.activeElement.id), id);
  }
  await page.locator('#toggleControls:focus-visible').waitFor();
  await page.keyboard.press('Enter');
  await hide.waitFor();
  await page.keyboard.press('Tab');
  await page.locator('#minimizeWindow:focus-visible').waitFor();
  await new Promise(resolve => setTimeout(resolve, 3700));
  assert.equal(await hide.isVisible(), true);
  await page.keyboard.press('Shift+Tab');
  await page.locator('#toggleControls:focus-visible').waitFor();
});
test('high contrast, untrusted review text and error are readable', async t => {
  const { page } = await environment(t, { forcedColors: 'active' }); await start(page); const generation = await request(page); await freeze(page, generation);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'error', message: '<img src=x onerror=alert(1)> 无法看清作答，请调整镜头。' }), generation);
  assert.equal(await page.locator('#reviewMessage img').count(), 0); assert.match(await page.locator('#reviewMessage').textContent(), /无法看清/);
  assert.equal(await page.locator('#reviewTitle').textContent(), ''); assert.equal(await page.locator('#resumeReview').isEnabled(), true);
});
test('narrow float keeps the USB camera label and inset keyboard outline within their targets', async t => {
  const { page } = await environment(t, { width: 360, height: 280, deviceScaleFactor: 1.5 });
  for (const [label, truncated] of [[usb.label, false], ['USB 高拍仪 · 教室后排外接超高清实物展示专用摄像头', true]]) {
    await page.evaluate(value => { window.__cameraLabel = value; }, label);
    await start(page, { clean: true });
    const wake = page.getByRole('button', { name: '显示展台工具栏' });
    await wake.click();
    await page.locator('#moreButton').press('Enter');
    const source = page.locator('#sourceButton');
    assert.equal(await source.getAttribute('title'), '切换设备，当前为' + label);
    assert.equal(await source.getAttribute('aria-label'), '切换设备，当前为' + label);
    assert.equal(await source.locator('#sourceName').evaluate(name => name.scrollWidth > name.clientWidth), truncated);
    await page.locator('#mirrorVideo').focus(); await page.keyboard.press('Tab');
    await page.locator('#sourceButton:focus-visible').waitFor();
    assert.deepEqual(await source.evaluate(button => {
      const style = getComputedStyle(button);
      return [style.outlineOffset, style.outlineWidth !== '0px'];
    }), ['-4px', true]);
    const [left, right] = await Promise.all([page.locator('.movement-tools').boundingBox(), page.locator('.source-and-window').boundingBox()]);
    assert.ok(left.x + left.width + 7 <= right.x && right.x + right.width <= 360 - 8, 'top groups fit without collision');
    assert.ok(await inFirstView(page, 'sourceButton'));
    await page.locator('#stopVideo').click();
  }
});
test('narrow forced-color float keeps its borderless stage and keyboard targets', async t => {
  const { page } = await environment(t, { width: 360, height: 280, deviceScaleFactor: 1.5, forcedColors: 'active' });
  await page.evaluate(label => { window.__cameraLabel = label; }, usb.label);
  await start(page, { clean: true });
  const wake = await page.locator('#toggleControls').evaluate(node => {
    const bar = getComputedStyle(node, '::before');
    return [getComputedStyle(node).borderTopWidth, bar.width, bar.height, bar.display];
  });
  assert.deepEqual(wake, ['0px', '36px', '4px', 'block']);
  await page.getByRole('button', { name: '显示展台工具栏' }).press('Enter');
  assert.deepEqual(await page.locator('.movement-tools, .source-and-window, .display-tools, .primary-tools, .window-controls')
    .evaluateAll(groups => groups.map(group => getComputedStyle(group, '::before').display)), Array(5).fill('none'));
  await page.locator('#moreButton').press('Enter');
  assert.equal(await page.locator('#sourceButton').evaluate(node => getComputedStyle(node).borderTopWidth), '1px');
  assert.equal(await page.locator('#sourceName').evaluate(name => name.scrollWidth > name.clientWidth), false);
  await assertPicturePanelFits(page);
  await page.keyboard.press('Escape');
  const generation = await request(page);
  await freeze(page, generation);
  const bounds = await page.locator('#stage').evaluate(node => {
    const r = node.getBoundingClientRect(), style = getComputedStyle(node);
    return [r.left, r.top, r.width, r.height, style.borderWidth, style.borderRadius];
  });
  assert.deepEqual(bounds, [0, 0, 360, 280, '0px', '0px']);
  for (const id of ['resumeReview', 'stopVideo', 'resizeGrip', 'closeWindow']) {
    assert.ok(await inFirstView(page, id), id);
    await page.locator('#' + id).focus();
    await page.keyboard.press('Shift');
    assert.notEqual(await page.locator('#' + id).evaluate(node => getComputedStyle(node).outlineWidth), '0px', id);
  }
});
test('phone entry pages and module graph load locally with new brand and no camera on open', async t => {
  const { context } = await environment(t, { width: 390, height: 844 });
  const ready = {
    phone: '#phoneConnection:text-is("未连接")',
    'portal.html': '#phoneConnection:text-is("未连接")',
    setup: '#certificateSetup',
    connect: '#retryConnect',
    'preparation-phone.html': '#preparationRetry',
    'phone-preparation/return': '#preparationRetry'
  };
  for (const [route, initialized] of Object.entries(ready)) {
    const page = await context.newPage(), errors = [], missing = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('response', response => {
      if (!response.ok() && new URL(response.url()).pathname.includes('/assets/')) missing.push(response.url());
    });
    await page.goto('http://127.0.0.1/' + route);
    await page.locator(initialized).waitFor({ timeout: 5000 });
    assert.match(await page.title(), /视频展台/); assert.doesNotMatch(await page.locator('body').textContent(), /善忠/);
    assert.equal(await page.evaluate(() => window.__cameraCalls), 0); assert.deepEqual(errors, [], route);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), route);
    assert.equal(await page.locator('.masthead img').evaluate(image => image.naturalWidth > 0), true, route);
    assert.deepEqual(missing, [], route);
    assert.equal(await page.locator('meta[name="theme-color"]').getAttribute('content'), '#e4f2fc');
    if (route === 'phone' || route === 'portal.html') {
      assert.equal(await page.locator('#phoneConnection').getAttribute('data-state'), 'waiting');
      assert.equal(await page.locator('.phone-notice').isVisible(), true);
      assert.equal(await page.locator('#phoneVideo').isVisible(), false);
      assert.equal(await page.getByRole('button').count(), 0);
    } else if (route === 'setup') {
      await page.locator('#appleTab').press('Enter');
      assert.equal(await page.locator('#appleTab').getAttribute('aria-pressed'), 'true');
      assert.match(await page.locator('#appleSteps').textContent(), /VPN 与设备管理[\s\S]*证书信任设置/);
      assert.equal(await page.locator('#androidSteps').isVisible(), false);
    }
    if (process.env.BOOTH_SCREENSHOTS === '1' && route === 'phone') await page.screenshot({ path: path.join(shots, 'phone-390.png') });
    await page.close();
  }
  for (const file of fs.readdirSync(root).filter(file => file.endsWith('.js'))) {
    const source = fs.readFileSync(path.join(root, file), 'utf8');
    for (const match of source.matchAll(/(?:from\s*|import\s*)['"](?:\.\/|\/assets\/)([^'"]+)['"]/g)) assert.ok(fs.existsSync(path.join(root, match[1])), `${file}: ${match[1]}`);
  }
});

async function approvedPhone(t, { share = false } = {}) {
  const server = createServer((req, res) => {
    if (req.url !== '/assets/lesson-audio-worklet.js') return res.writeHead(404).end();
    res.writeHead(200, { 'Content-Type': 'text/javascript' }).end(fs.readFileSync(path.join(root, 'lesson-audio-worklet.js')));
  });
  server.listen(0, '127.0.0.1'); await once(server, 'listening'); t.after(() => server.close());
  const origin = `http://127.0.0.1:${server.address().port}`;
  const config = { ...initialConfig(), online: true, relayUrl: 'https://videobooth.example.test/videobooth-connect',
    requireApproval: true, onlineServiceConfigured: true, iceRefreshUrl: '/api/desktop-ice' };
  const { context, page, signalMessages, sockets } = await environment(t, { desktopConfig: config, observeMedia: true, origin });
  await page.evaluate(() => Object.defineProperty(document, 'hidden', { get: () => false }));
  await page.locator('#choosePhone').click();
  const phone = await context.newPage();
  phone.setDefaultTimeout(8000); page.setDefaultTimeout(8000);
  await phone.setViewportSize({ width: 390, height: 844 });
  await phone.addInitScript(() => Object.defineProperty(document, 'hidden', { get: () => false }));
  const errors = []; phone.on('pageerror', e => errors.push(e.message));
  await phone.goto(`${origin}/phone?room=synthetic-room&join=synthetic-join`);
  await phone.getByText(/核对码 1085/).waitFor();
  assert.equal(await phone.evaluate(() => window.__cameraCalls), 0);
  assert.equal(await page.locator('#shareQuestion').isChecked(), false);
  if (share) await page.locator('#shareQuestion').check();
  await page.getByRole('button', { name: '允许 1085 本次控制' }).press('Enter');
  await phone.getByText('仅自己可见').waitFor();
  assert.equal(signalMessages.some(msg => msg.type === 'offer'), false);
  assert.equal(await page.locator('#stage.has-video').count(), 0);
  t.after(() => assert.deepEqual(errors, []));
  return { page, phone, sockets, signalMessages };
}

test('teacher last successful phone use wins on reopen without automatically turning on any sensor', async t => {
  const { page, phone } = await approvedPhone(t);
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await page.locator('#stopVideo').click();
  await page.reload();
  await page.waitForFunction(() => window.booth?.ready);
  assert.equal(await page.evaluate(() => document.querySelector('.empty-actions button:first-child').id), 'choosePhone');
  assert.equal(await page.evaluate(() => document.activeElement.id), 'choosePhone');
  assert.deepEqual(await page.evaluate(() => [window.__cameraCalls, window.__microphoneCalls.length]), [0, 0]);
  await start(page);
  await page.locator('#stopVideo').click();
  await page.reload();
  await page.waitForFunction(() => window.booth?.ready);
  assert.equal(await page.evaluate(() => document.querySelector('.empty-actions button:first-child').id), 'startCamera');
  assert.equal(await page.evaluate(() => window.__cameraCalls), 0);
});
test('identity labels are rejected before the board or the paired phone can publish them', async t => {
  const { page, phone, signalMessages } = await approvedPhone(t);
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await phone.locator('#mobileReview').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'review_requested'));
  const generation = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload.generation);
  await freeze(page, generation);
  const deliver = fields => page.evaluate(({ generation, fields }) => window.booth.setReviewState({
    generation, state: 'complete', verdict: 'correct', strength: '等式成立。', nextStep: '', knowledgePoints: [], ...fields
  }), { generation, fields });
  for (const fields of [
    { strength: '姓名 虚构甲，学号 0001，3+2=5 成立。' }, { nextStep: '学号０００１。' },
    { strength: '姓名虚构甲，3+2=5 成立。' }, { nextStep: '请检查，姓名Alex。' },
    { knowledgePoints: ['姓名虚构甲'] }, { strength: '等式成立，姓', nextStep: '名虚构甲。' },
    { strength: '姓名', nextStep: '虚构甲。' }, { knowledgePoints: ['姓名 虚构甲'] },
    { knowledgePoints: ['学', '号', '0001'] }, { nextStep: '学号', knowledgePoints: ['A0001'] },
    { knowledgePoints: ['姓', '名', '虚', '构甲'] }, { strength: '等式成立，姓', nextStep: '名 虚 构 甲。' }
  ]) {
    await assert.rejects(deliver(fields), /点评结果.*无效/);
    assert.doesNotMatch(await page.locator('#reviewPanel').textContent(), /虚构甲|0001|０００１/);
  }
  await deliver({ strength: '学号是否属于定量数据？', knowledgePoints: ['姓名的拼写', '姓名书写规范', '姓名首字母'] });
  await phone.getByText('学号是否属于定量数据？').waitFor();
  assert.doesNotMatch(JSON.stringify(signalMessages.filter(m => m.type === 'board_state').map(m => m.payload.review)), /虚构甲|0001|０００１/);
});

test('orientation lock and rotation preserve the selected sample across live phone work', async t => {
  const { page, phone, signalMessages, sockets } = await approvedPhone(t);
  const state = () => signalMessages.findLast(m => m.type === 'board_state').payload;
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await moreAction(page, 'sampleSave');
  await phone.getByRole('button', { name: '继续展示', exact: true }).click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  assert.equal(state().sampleCount, 1);
  for (const [id, angle] of [['lockOrientation', 0], ['rotateVideo', 90]]) {
    const count = signalMessages.filter(m => m.type === 'orientation').length;
    if (!await phone.locator('#phoneTools').isVisible()) await phone.locator('#phoneMore').click();
    await phone.locator('#' + id).click();
    for (let i = 0; i < 50 && signalMessages.filter(m => m.type === 'orientation').length === count; ++i) await phone.waitForTimeout(20);
    assert.ok(signalMessages.filter(m => m.type === 'orientation').length > count);
    // A stale command after the orientation message requests the board's authoritative state without changing it.
    sockets.get('viewer').send(JSON.stringify({ type: 'control_cmd', payload: { cmdId: id, action: 'sample_save', workItemId: -1 } }));
    const ack = () => signalMessages.find(m => m.type === 'cmd_ack' && m.payload.cmdId === id);
    for (let i = 0; i < 50 && !ack(); ++i) await phone.waitForTimeout(20);
    assert.equal(ack()?.payload.ok, false);
    assert.equal(state().angle, angle);
    assert.equal(state().sampleCount, 1, id);
    assert.equal(state().canCompare, true);
  }
  await moreAction(page, 'sampleCompare');
  const generation = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload.generation);
  const frame = await freezeWithTools(page, generation);
  assert.equal(frame.comparisons.length, 1);
  assert.equal(frame.rotation, 90);
});

test('local rotation and mirror keep saved upright work until the source changes', async t => {
  const { page } = await environment(t);
  page.setDefaultTimeout(4000);
  await start(page);
  await moreAction(page, 'sampleSave');
  await page.locator('#pauseVideo').click();
  for (const id of ['rotateVideo', 'mirrorVideo']) {
    await moreAction(page, id);
    assert.match(await page.locator('#comparisonTools').textContent(), /1/, id);
  }
  await moreAction(page, 'sourceButton');
  await page.locator('#phoneSource').click();
  assert.doesNotMatch(await page.locator('#comparisonTools').textContent(), /1/);
});

test('teacher phone and board agree on a real WebRTC selection, explicit sample comparison, privacy and work boundaries', async t => {
  const { page, phone, signalMessages, sockets } = await approvedPhone(t);
  const lastBoard = () => signalMessages.findLast(m => m.type === 'board_state')?.payload;
  const reviews = () => page.evaluate(() => window.__messages.filter(m => m.type === 'review_requested').map(m => m.payload));
  const menu = async id => {
    if (!await phone.locator('#phoneTools').isVisible()) await phone.locator('#phoneMore').click();
    await phone.locator('#' + id).click();
  };
  await phone.evaluate(() => { window.__writingSheet = 2; });
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await phone.waitForFunction(() => window.__mediaPeers.at(-1)?.sctp?.state === 'connected');
  assert.equal(lastBoard().boothTools, 1);
  assert.equal(lastBoard().sampleCount, 0);
  const video = await phone.locator('#phoneVideo').boundingBox();
  const at = (x, y) => [video.x + x * video.width, video.y + y * video.height];
  await selectArea(phone, at(.1, .1), at(.8, .57));
  try {
    await page.locator('#focusBox').waitFor();
  } catch (error) {
    t.diagnostic(JSON.stringify({ video, messages: signalMessages.filter(m => m.type === 'control_cmd' || m.type === 'cmd_ack'),
      lastBoard: lastBoard(), phone: await phone.locator('body').innerText() }));
    throw error;
  }
  await phone.locator('#thumbFocus').waitFor();
  const first = lastBoard(), focus = first.focus;
  assert.ok(Math.abs(focus.x - 1000) < 65 && Math.abs(focus.width - 7000) < 65, JSON.stringify(focus));
  assert.equal(first.canSave, true);
  assert.equal(first.canCompare, false);
  assert.deepEqual(await reviews(), []);
  const hint = await page.locator('#status').boundingBox(), mark = await page.locator('#focusBox').boundingBox();
  assert.ok(hint.y > mark.y + mark.height || hint.y + hint.height < mark.y, 'the hint stays clear of the selected formula');
  if (process.env.BOOTH_SCREENSHOTS === '1') {
    await page.screenshot({ path: path.join(shots, 'board-focus.png') });
    await phone.screenshot({ path: path.join(shots, 'phone-focus.png') });
  }
  await menu('sampleSave');
  await phone.getByText('1 / 3', { exact: true }).waitFor();
  assert.equal(lastBoard().canSave, false);
  assert.equal(lastBoard().canCompare, false);
  assert.deepEqual(await reviews(), []);
  const previous = signalMessages.find(m => m.type === 'control_cmd' && m.payload.action === 'focus_set');
  if (await phone.locator('#phoneTools').isVisible()) await phone.locator('#phoneMore').click();
  await phone.evaluate(() => { window.__writingSheet = 1; });
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  assert.notEqual(lastBoard().workItemId, first.workItemId);
  assert.equal(lastBoard().focus, null);
  assert.equal(lastBoard().sampleCount, 1);
  assert.equal(lastBoard().canCompare, true);
  assert.equal(await page.locator('#focusBox').isVisible(), false);
  await phone.locator('#mobileReview').click();
  await page.locator('#reviewPanel').waitFor();
  const normal = (await reviews()).at(-1).generation;
  const work = await freezeWithTools(page, normal);
  assert.ok(!work.comparisons && !work.focus);
  await completeReview(page, normal);
  await phone.getByText('算式正确。').waitFor();
  assert.equal(lastBoard().canCompare, true, 'a completed ordinary review can be compared without dismissal');
  await menu('sampleCompare');
  await page.waitForFunction(() => window.__messages.filter(m => m.type === 'review_requested').length === 2);
  const current = (await reviews()).at(-1).generation;
  await rejectOld(page, normal);
  const comparison = await freezeWithTools(page, current);
  assert.equal(comparison.dataUrl, work.dataUrl);
  assert.equal(comparison.comparisons.length, 1);
  assert.ok(Math.abs(comparison.comparisons[0].width / work.width - .7) < .02);
  assert.equal(lastBoard().comparing, true);
  await completeReview(page, current);
  await phone.getByText('算式正确。').waitFor();
  await menu('sampleClear');
  await page.locator('#reviewPanel').waitFor({ state: 'hidden' });
  await rejectOld(page, current);
  const after = lastBoard();
  assert.equal(after.phase, 'frozen');
  assert.equal(after.comparing, false);
  assert.equal(after.sampleCount, 0);
  assert.equal(after.focus, null);
  sockets.get('viewer').send(JSON.stringify({ ...previous, payload: { ...previous.payload, cmdId: 'late-focus' } }));
  sockets.get('viewer').send(JSON.stringify({ type: 'control_cmd', payload: { action: 'focus_set', cmdId: 'bad-area',
    baseStateVersion: after.stateVersion, workItemId: after.workItemId, payload: { focus: { ...focus, width: 10001 } } } }));
  await page.waitForTimeout(250);
  for (const cmdId of ['late-focus', 'bad-area'])
    assert.equal(signalMessages.find(m => m.type === 'cmd_ack' && m.payload.cmdId === cmdId)?.payload.ok, false);
  assert.equal(lastBoard().focus, null);
  assert.equal((await reviews()).length, 2);
  assert.ok(!JSON.stringify(signalMessages).includes('data:image/'), 'pictures stay off the signaling socket');
  assert.ok(!JSON.stringify(await reviews()).includes('data:image/'), 'review events contain only small metadata');
});

test('a stable live scene change resets only the writing history, not the phone microphone', async t => {
  const { page, phone, signalMessages } = await approvedPhone(t);
  await observeWritingScene(page);
  await phone.evaluate(() => { window.__writingSheet = 0; });
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await phone.locator('#phoneAudio').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'lesson_audio_pcm') && window.__writingSamples);
  const epoch = signalMessages.findLast(m => m.type === 'board_state').payload.workItemId;
  const from = await page.evaluate(() => window.__messages.length);
  await phone.evaluate(() => { window.__writingSheet = 3; });
  await page.waitForFunction(() => window.__sceneResets === 1);
  assert.equal(await phone.locator('#phoneAudio').getAttribute('aria-pressed'), 'true');
  const board = signalMessages.findLast(m => m.type === 'board_state').payload;
  assert.equal(board.workItemId, epoch); assert.equal(board.audio.enabled, true);
  assert.equal(await page.evaluate(from => window.__messages.slice(from).some(m => m.type === 'lesson_audio_state' && m.payload.source === 'reset'), from), false);
  const after = await page.evaluate(() => window.__messages.length);
  await page.waitForFunction(({ after, epoch }) => window.__messages.slice(after).some(m => m.type === 'lesson_audio_pcm' && m.payload.epoch === epoch), { after, epoch });
  await showTools(page); await page.locator('#moreButton').press('Enter'); await page.locator('#resetProcess').press('Enter');
  await phone.locator('#phoneAudio[aria-pressed="false"]').waitFor();
  assert.ok(signalMessages.findLast(m => m.type === 'board_state').payload.workItemId > epoch);
});

test('stopping a phone before its first frame cancels the missing video warning', async t => {
  const { page, sockets } = await approvedPhone(t);
  await page.evaluate(() => {
    const schedule = window.setTimeout.bind(window);
    window.setTimeout = (fn, delay, ...rest) => {
      if (delay === 11000) window.__waitingForFirst = true;
      return schedule(fn, delay === 11000 ? 500 : delay, ...rest);
    };
  });
  const viewer = sockets.get('viewer');
  viewer.send(JSON.stringify({ type: 'state', payload: { stage: 'connecting', streaming: true } }));
  await page.waitForFunction(() => window.__waitingForFirst);
  viewer.send(JSON.stringify({ type: 'state', payload: { stage: 'stopped', streaming: false } }));
  await page.waitForTimeout(640);
  assert.doesNotMatch(await page.locator('#status').textContent(), /收不到手机画面/);
});
test('a phone cannot save the whole sheet mid-drag, and an explicit stopped report releases a held comparison', async t => {
  const { page, phone, signalMessages, sockets } = await approvedPhone(t);
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  const state = () => signalMessages.findLast(m => m.type === 'board_state').payload;
  await page.mouse.move(110, 118); await page.mouse.down();
  await page.waitForTimeout(540); await page.mouse.move(410, 238);
  await page.locator('#focusBox').waitFor();
  const during = state();
  assert.equal(during.phase, 'frozen');
  assert.equal(during.canSave, false);
  sockets.get('viewer').send(JSON.stringify({ type: 'control_cmd', payload: { cmdId: 'mid-drag-save',
    action: 'sample_save', workItemId: during.workItemId, baseStateVersion: during.stateVersion } }));
  await page.waitForTimeout(200);
  assert.equal(signalMessages.find(m => m.type === 'cmd_ack' && m.payload.cmdId === 'mid-drag-save')?.payload.ok, false);
  await page.mouse.up();
  await page.waitForTimeout(120);
  assert.equal(state().canSave, true);
  assert.ok(state().focus);
  await moreAction(page, 'sampleSave');
  await phone.getByText('1 / 3', { exact: true }).waitFor({ state: 'attached' });
  assert.equal(state().sampleCount, 1);
  const stopped = JSON.stringify({ type: 'state', payload: { stage: 'stopped', streaming: false } });
  sockets.get('viewer').send(stopped);
  await page.waitForTimeout(200);
  assert.equal(state().sampleCount, 0);
  assert.equal(state().phase, 'preview_ready');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), null);
  const released = state().workItemId;
  sockets.get('viewer').send(stopped);
  await page.waitForTimeout(150);
  assert.equal(state().workItemId, released, 'redundant stop is idempotent');
});
test('stopping on the whiteboard never publishes one review under another work item', async t => {
  const { page, phone, signalMessages } = await approvedPhone(t);
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  const generation = await request(page);
  await freezeWithTools(page, generation);
  await completeReview(page, generation);
  await phone.getByText('算式正确。').waitFor();
  const item = signalMessages.findLast(m => m.type === 'board_state').payload.workItemId;
  await page.locator('#stopVideo').click();
  await page.waitForTimeout(200);
  for (const { type, payload } of signalMessages) {
    if (type === 'board_state' && payload.review) {
      assert.equal(payload.workItemId, item);
      assert.equal(payload.phase, 'frozen');
    }
  }
});
test('permanent phone pairing loss clears the held sheet, samples and permission to share a question', async t => {
  const { page, phone, sockets } = await approvedPhone(t, { share: true });
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await moreAction(page, 'sampleSave');
  assert.ok(await page.locator('#frozenFrame').isVisible());
  await sockets.get('viewer').close({ code: 4001 });
  await page.waitForFunction(() => document.querySelector('#frozenFrame').hidden, null, { timeout: 2500 });
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), null);
  assert.ok(await page.locator('#sampleClear').isDisabled());
  assert.equal(await page.locator('#sessionShareQuestion').isChecked(), false);
});
test('tiny minus-to-plus and decimal changes reject late full-resolution stills', async t => {
  const { page } = await environment(t);
  const matches = await page.evaluate(async () => {
    const { sameHeldPage } = await import('/assets/answer-tools.js');
    const { encodeFramePng } = await import('/assets/managed-review.js');
    const canvas = document.createElement('canvas');
    canvas.width = 1920; canvas.height = 1080;
    const ctx = canvas.getContext('2d');
    ctx.fillStyle = 'white'; ctx.fillRect(0, 0, 1920, 1080);
    ctx.fillStyle = '#173349'; ctx.font = '56px sans-serif';
    ctx.fillText('3', 415, 500); ctx.fillText('2 = 1', 530, 500); ctx.fillRect(463, 482, 39, 3);
    const frame = Object.assign(encodeFramePng(canvas, 1920, 1080, 0, false, document.createElement('canvas')),
      { rotation: 0, mirrored: false });
    const smaller = Object.assign(encodeFramePng(canvas, 640, 360, 0, false, document.createElement('canvas')),
      { rotation: 0, mirrored: false });
    const match = async () => {
      const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', .93));
      const bitmap = await createImageBitmap(blob);
      try { return [sameHeldPage(frame, bitmap), sameHeldPage(smaller, bitmap)]; } finally { bitmap.close(); }
    };
    const result = [await match()];
    for (const width of [1, 2, 4]) {
      ctx.fillRect(482, 468, width, 32);
      result.push(await match());
    }
    ctx.fillStyle = 'white'; ctx.fillRect(480, 460, 8, 51);
    ctx.fillStyle = '#173349'; ctx.fillRect(463, 482, 39, 3); ctx.fillRect(454, 498, 3, 3);
    result.push(await match());
    return result;
  });
  assert.deepEqual(matches, [[true, true], [false, false], [false, false], [false, false], [false, false]]);
});
for (const changed of ['3 + 2 = 5', 'x² - 5x + 8 = 0']) test('a different formula on otherwise identical paper must never replace the held page via a phone still: ' + changed, async t => {
  const { page, phone } = await approvedPhone(t);
  await phone.evaluate(() => { window.__writingSheet = 0; });
  await phone.waitForTimeout(150);
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await phone.waitForFunction(() => window.__mediaPeers.at(-1)?.sctp?.state === 'connected');
  await phone.evaluate(async changed => {
    const paper = document.createElement('canvas');
    paper.width = 960; paper.height = 720;
    const ctx = paper.getContext('2d');
    ctx.drawImage(window.__cameraCanvas, 0, 0, 960, 720);
    ctx.fillStyle = '#fffefa'; ctx.fillRect(110, 80, 440, 90);
    ctx.fillStyle = '#252b34'; ctx.font = '45px sans-serif'; ctx.fillText(changed, 135, 143);
    const jpeg = await new Promise(done => paper.toBlob(done, 'image/jpeg', .98));
    const toBlob = HTMLCanvasElement.prototype.toBlob;
    HTMLCanvasElement.prototype.toBlob = function (done, type, ...rest) {
      if (type === 'image/jpeg') { window.__sentOther = true; return setTimeout(() => done(jpeg), 300); }
      return toBlob.call(this, done, type, ...rest);
    };
  }, changed);
  await phone.locator('#displayAction').click();
  await phone.waitForFunction(() => window.__sentOther);
  const image = page.locator('#frozenFrame');
  await image.waitFor();
  await image.evaluate(img => img.decode());
  const held = await image.getAttribute('src');
  await page.waitForTimeout(3100);
  assert.equal(await image.evaluate(img => img.naturalWidth), 640);
  assert.ok(await image.getAttribute('src') === held, 'unrelated text must not replace even a small area of the held page');
});
test('a detailed 1080p phone still upgrades a downscaled live freeze within the PNG limit', async t => {
  const { page, phone, signalMessages } = await approvedPhone(t);
  const sizes = await phone.evaluate(async () => {
    // A 660p video stream and the corresponding full-resolution still use the real ordered channel.
    window.__synthRunning = false;
    const camera = window.__cameraCanvas;
    camera.width = 1174; camera.height = 660;
    const ctx = camera.getContext('2d');
    const draw = () => {
      ctx.fillStyle = '#ddd'; ctx.fillRect(0, 0, camera.width, camera.height);
      ctx.fillStyle = '#282828'; ctx.font = '56px sans-serif'; ctx.fillText('x² - 5x + 6 = 0', 120, 200);
    };
    draw(); setInterval(draw, 40);
    const detail = document.createElement('canvas'); detail.width = 1920; detail.height = 1080;
    const paper = detail.getContext('2d'); paper.drawImage(camera, 0, 0, 1920, 1080);
    const pixels = paper.getImageData(0, 0, 1920, 1080);
    let seed = 42;
    for (let i = 0; i < pixels.data.length; i += 4) {
      seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
      const tone = pixels.data[i] + (seed >>> 27) - 16;
      pixels.data[i] = pixels.data[i + 1] = pixels.data[i + 2] = tone;
    }
    paper.putImageData(pixels, 0, 0);
    const jpeg = await new Promise(done => detail.toBlob(done, 'image/jpeg', .9));
    const decoded = await createImageBitmap(jpeg);
    paper.drawImage(decoded, 0, 0); decoded.close();
    const png = await new Promise(done => detail.toBlob(done, 'image/png'));
    const toBlob = HTMLCanvasElement.prototype.toBlob;
    HTMLCanvasElement.prototype.toBlob = function (done, type, ...rest) {
      if (type === 'image/jpeg') return setTimeout(() => done(jpeg), 1600);
      return toBlob.call(this, done, type, ...rest);
    };
    return { jpeg: jpeg.size, png: png.size };
  });
  assert.ok(sizes.jpeg <= 1536 * 1024 && sizes.png > 2 * 1024 * 1024, JSON.stringify(sizes));
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await page.waitForFunction(() => document.querySelector('#video').videoWidth === 1174);
  await phone.locator('#displayAction').click();
  await phone.getByText('大屏已定格原作业').waitFor();
  const image = page.locator('#frozenFrame');
  await image.evaluate(img => img.decode());
  const liveWidth = await image.evaluate(img => img.naturalWidth);
  assert.equal(liveWidth, 1174);
  const held = await page.evaluate(() => window.__messages.findLast(m => m.type === 'frame_held').payload);
  // A tap already in flight must still address this same frozen sheet after the HQ replacement.
  const beforeHQ = signalMessages.findLast(m => m.type === 'board_state').payload;
  assert.equal(beforeHQ.phase, 'frozen');
  assert.ok(beforeHQ.hqId);
  await page.waitForFunction(w => document.querySelector('#frozenFrame').naturalWidth > w, liveWidth, { timeout: 4500 });
  assert.equal(signalMessages.findLast(m => m.type === 'board_state').payload.stateVersion, beforeHQ.stateVersion,
    'upgrading the same held frame must not invalidate the pending AI review command');
  await phone.locator('#mobileReview').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'review_requested'));
  const frame = await freeze(page, signalMessages.findLast(m => m.type === 'board_state').payload.generation, true);
  const pngBytes = Buffer.from(frame.dataUrl.split(',')[1], 'base64').length;
  assert.ok([1600, 1280].includes(frame.width) && pngBytes <= 2 * 1024 * 1024);
  assert.equal(frame.capturedAt, held.capturedAt); assert.equal(frame.processEpoch, held.workItemId);
  assert.equal(frame.dataUrl, await image.getAttribute('src'));
  t.diagnostic(`Phone still: ${sizes.png} byte PNG at 1920 → ${pngBytes} at ${frame.width}, replacing ${liveWidth}`);
});

test('returning from writing history restores an authorized phone crop after the host rechecks the original', async t => {
  const { page, phone, signalMessages } = await approvedPhone(t, { share: true });
  await page.setViewportSize({ width: 1200, height: 700 });
  await phone.evaluate(() => { window.__writingSheet = 0; });
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await page.waitForTimeout(1800);
  await phone.evaluate(() => { window.__writingSheet = 1; });
  await page.waitForTimeout(8200);
  await phone.evaluate(() => { window.__writingSheet = 2; });
  await showTools(page);
  await page.waitForFunction(() => document.getElementById('liveProcess').dataset.ready === 'true', null, { timeout: 6000 });
  await phone.locator('#mobileReview').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'review_requested'));
  const state = () => signalMessages.findLast(m => m.type === 'board_state').payload;
  const generation = state().generation, reviewId = 'timeline-slide';
  const frozen = await freeze(page, generation, true);
  assert.ok(frozen.process?.frames?.length >= 2);
  const invite = workItemId => page.evaluate(({ generation, reviewId, workItemId, dataUrl }) =>
    window.booth.setReviewState({ generation, state: 'awaiting_selection', reviewId, workItemId,
      preview: { width: 640, height: 480, dataUrl } }),
  { generation, reviewId, workItemId, dataUrl: frozen.dataUrl });
  const shares = () => page.evaluate(() => window.__messages.filter(m => m.type === 'phone_question_share').map(m => m.payload));
  const select = phone.locator('#selectQuestion');
  const history = async () => {
    await page.locator('#processFrames button').first().click();
    await select.waitFor({ state: 'hidden', timeout: 3000 });
    assert.equal(state().review.reviewId, undefined);
  };
  // A legacy host can restore its locally checked question after playback.
  await invite(undefined);
  await select.waitFor();
  await history();
  await page.locator('#processFrames button').last().click();
  await select.waitFor();
  assert.equal((await shares()).length, 0);
  await invite(frozen.processEpoch);
  await select.waitFor();
  await history();
  // A late answer to the previous invitation must not jump back to the
  // final page or show a question while a historical frame is on screen.
  await invite(frozen.processEpoch);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frozen.process.frames[0].dataUrl);
  assert.equal(await select.isVisible(), false);
  await page.locator('#processReturnFinal').click();
  assert.deepEqual(await shares(), [{ generation, reviewId, workItemId: frozen.processEpoch }]);
  assert.equal(await select.isVisible(), false, 'cached page cannot appear before the native grant');
  await invite(undefined);
  await page.waitForTimeout(200);
  assert.equal(state().review.reviewId, undefined, 'a late invitation cannot remove the work identity requirement');
  assert.equal(await select.isVisible(), false);
  await invite(frozen.processEpoch);
  await select.waitFor();
  assert.equal(state().review.reviewId, reviewId, 'the work-bound grant must publish the original invitation');
  await history();
  await page.locator('#toggleReview').click();
  assert.equal((await shares()).length, 1, 'collapsing while on a historical node does not resend the invitation');
  await page.locator('#toggleReview').click();
  assert.equal((await shares()).length, 2);
  await invite(frozen.processEpoch);
  await select.waitFor();
  await history();
  await moreAction(page, 'sourceButton');
  await page.locator('#sessionShareQuestion').uncheck();
  await page.keyboard.press('Escape');
  await page.locator('#processReturnFinal').click();
  await page.waitForTimeout(200);
  assert.equal((await shares()).filter(m => m.reviewId).length, 2, 'withdrawal blocks history refresh');
  assert.equal(await select.isVisible(), false);
  assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'review_requested').length), 1);
});

test('expanding a pending question restores only the authorized original on the held work', async t => {
  const { page, phone, signalMessages, sockets } = await approvedPhone(t, { share: true });
  const state = () => signalMessages.findLast(m => m.type === 'board_state').payload;
  const transfers = () => page.evaluate(() => window.__questionTransfers);
  await page.evaluate(() => {
    window.__questionTransfers = [];
    const send = RTCDataChannel.prototype.send;
    RTCDataChannel.prototype.send = function (data) {
      if (typeof data === 'string' && data.includes('question_preview')) window.__questionTransfers.push(JSON.parse(data));
      return send.call(this, data);
    };
  });
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await phone.waitForFunction(() => window.__mediaPeers.at(-1)?.sctp?.state === 'connected');
  await phone.locator('#mobileReview').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'review_requested'));
  const generation = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload.generation);
  const { processEpoch } = await freeze(page, generation);
  const reviewId = 'pending-slide';
  const preview = () => page.evaluate(({ generation, reviewId }) => window.booth.setReviewState({
    generation, state: 'awaiting_selection', reviewId,
    preview: { width: 640, height: 480, dataUrl: document.querySelector('#frozenFrame').src }
  }), { generation, reviewId });
  const toggle = () => page.locator('#toggleReview').press('Enter');
  const select = phone.locator('#selectQuestion');
  await preview();
  await select.click();
  await phone.locator('#pictureDialog[open]').waitFor();
  await toggle();
  await phone.locator('#pictureDialog[open]').waitFor({ state: 'detached' });
  assert.deepEqual(state().review, { state: 'awaiting_selection', collapsed: true });
  assert.equal(await select.isVisible(), false);
  const forged = { cmdId: 'hidden-selection', action: 'select_question', workItemId: processEpoch,
    baseStateVersion: state().stateVersion, payload: { x: 0, y: 0, width: 2, height: 2, reviewId } };
  await toggle();
  await select.waitFor({ timeout: 3000 });
  const [first, second, ...extra] = await transfers();
  assert.equal(first.workItemId, processEpoch);
  assert.equal(first.reviewId, reviewId);
  assert.deepEqual(second, first);
  assert.deepEqual(extra, []);
  // A host that binds its invitation to the work can recheck the native
  // window grant. The previous preview cannot be sent before it replies.
  const invite = (workItemId, id = reviewId) => page.evaluate(({ generation, reviewId, workItemId }) =>
    window.booth.setReviewState({ generation, state: 'awaiting_selection', reviewId, workItemId,
      preview: { width: 640, height: 480, dataUrl: document.querySelector('#frozenFrame').src } }),
  { generation, reviewId: id, workItemId });
  await assert.rejects(invite(processEpoch + 1), /失效/);
  await assert.rejects(invite(processEpoch, 'different-id'), /失效/);
  await toggle();
  await select.waitFor({ state: 'hidden' });
  await invite(processEpoch);
  await toggle();
  const refresh = await page.evaluate(() => window.__messages.findLast(m => m.type === 'phone_question_share')?.payload);
  assert.deepEqual(refresh, { generation, reviewId, workItemId: processEpoch });
  assert.equal(state().review.reviewId, undefined);
  assert.equal((await transfers()).length, 2);
  await invite(processEpoch);
  await select.waitFor();
  assert.equal((await transfers()).length, 3);
  await toggle();
  await select.waitFor({ state: 'hidden' });
  forged.baseStateVersion = state().stateVersion;
  sockets.get('viewer').send(JSON.stringify({ type: 'control_cmd', payload: forged }));
  await preview();
  await page.waitForTimeout(200);
  assert.equal(signalMessages.find(m => m.type === 'cmd_ack' && m.payload.cmdId === forged.cmdId)?.payload.ok, false);
  assert.equal((await transfers()).length, 3, 'neither a repeated preview nor a hidden crop may share the question');
  await moreAction(page, 'sourceButton');
  await page.locator('#sessionShareQuestion').uncheck();
  await page.keyboard.press('Escape');
  await toggle();
  await phone.getByText('请在白板上框选本题。').waitFor();
  assert.equal(state().review.reviewId, undefined);
  assert.equal(await select.isVisible(), false);
  assert.equal((await transfers()).length, 3);
  assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'review_requested').length), 1);
  assert.equal(await page.evaluate(() => window.__messages.some(m => m.type === 'remote_selection')), false);
  assert.doesNotMatch(JSON.stringify(signalMessages), /data:image|question_preview/);
});

test('session question sharing can be granted after approval, withdrawn during selection and cleared on revoke', async t => {
  const { page, phone, signalMessages } = await approvedPhone(t);
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await showTools(page); await page.locator('#moreButton').press('Enter'); await page.locator('#sourceButton').press('Enter');
  const share = page.locator('#phonePanel').getByRole('checkbox', { name: '本次允许手机查看并框选课件题图' });
  await share.waitFor(); assert.equal(await share.isChecked(), false);
  const boardConsent = () => signalMessages.findLast(m => m.type === 'board_state').payload.allowPhoneQuestion;
  assert.equal(boardConsent(), false);
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, 'session-share-580.png') });
  await page.setViewportSize({ width: 360, height: 280 });
  await share.press('Space'); assert.equal(await share.isChecked(), true);
  assert.equal(boardConsent(), true);
  if (process.env.BOOTH_SCREENSHOTS === '1') await page.screenshot({ path: path.join(shots, 'session-share-360.png') });
  assert.ok(await share.evaluate(input => input.parentElement.scrollWidth <= input.parentElement.clientWidth && input.parentElement.clientHeight >= 44));
  await page.keyboard.press('Escape');
  await phone.locator('#mobileReview').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'review_requested'));
  const request = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload);
  assert.equal(request.allowPhoneQuestion, true);
  const { generation } = request;
  await freeze(page, generation, true);
  const preview = () => page.evaluate(generation => window.booth.setReviewState({ generation, state: 'awaiting_selection', reviewId: 'sample',
    preview: { width: 640, height: 480, dataUrl: document.querySelector('#frozenFrame').src } }), generation);
  await preview(); await phone.locator('#selectQuestion').click(); await phone.locator('#pictureDialog[open]').waitFor();
  await page.locator('#moreButton').press('Enter'); await page.locator('#sourceButton').press('Enter'); await share.uncheck();
  await phone.locator('#pictureDialog[open]').waitFor({ state: 'detached' });
  await phone.getByText('请在白板上框选本题。').waitFor();
  assert.equal(boardConsent(), false);
  await preview();
  assert.equal(await phone.locator('#selectQuestion').isVisible(), false);
  assert.equal(signalMessages.findLast(m => m.type === 'board_state').payload.review.reviewId, undefined);
  await share.check();
  assert.equal(boardConsent(), true);
  assert.deepEqual(await page.evaluate(() => window.__messages.filter(m => m.type === 'phone_question_share').map(m => m.payload)),
    [{ generation, allowed: false }, { generation, allowed: true }]);
  await preview(); await phone.locator('#selectQuestion').waitFor();
  await phone.getByRole('button', { name: '取消点评' }).click();
  await page.locator('#reviewPanel').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#frozenFrame').isVisible(), true);
  assert.equal(signalMessages.filter(m => m.type === 'auth_approve').length, 1);
  await page.locator('#revokePhone').click();
  assert.equal(await page.locator('#sessionShareQuestion').isChecked(), false); assert.equal(await share.isVisible(), false);
  assert.equal(await page.locator('#shareQuestion').isChecked(), false);
});

test('approved teacher previews privately, freezes, explains, selects a PPT question and resumes only on a fresh frame', async t => {
  const { page, phone, signalMessages, sockets } = await approvedPhone(t, { share: true });
  // A matching still has static writing. The default fixture contains a changing frame counter.
  await phone.evaluate(() => { window.__writingSheet = 2; });
  await phone.waitForTimeout(150);
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await phone.waitForFunction(() => window.__mediaPeers.at(-1)?.sctp?.state === 'connected');
  await page.evaluate(() => {
    const img = document.querySelector('#frozenFrame');
    window.__freezeSizes = [];
    img.addEventListener('load', () => window.__freezeSizes.push([img.naturalWidth, img.naturalHeight]));
  });
  await phone.locator('#displayAction').click();
  await phone.getByText('大屏已定格原作业').waitFor();
  await page.waitForFunction(() => window.__freezeSizes.length === 2);
  const [liveSize, stillSize] = await page.evaluate(() => window.__freezeSizes);
  assert.deepEqual(stillSize, liveSize, 'a matching same-size still also replaces the compressed live frame');
  const held = await page.locator('#frozenFrame').getAttribute('src');
  assert.ok(held.startsWith('data:image/png'));
  await phone.locator('#frozenThumb').waitFor();
  await phone.locator('#frozenThumb').click(); await phone.locator('#closePicture').click();
  const freezeCmd = signalMessages.find(msg => msg.type === 'control_cmd' && msg.payload.action === 'freeze');
  sockets.get('viewer').send(JSON.stringify(freezeCmd));
  await phone.locator('#phoneMore').click();
  await phone.locator('#rotateVideo').click();
  if (!await phone.locator('#frontCamera').isVisible()) await phone.locator('#phoneMore').click();
  await phone.locator('#frontCamera').click();
  await phone.waitForFunction(() => window.__cameraCalls >= 2);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), held);
  await sockets.get('sender').close({ code: 1001 });
  await phone.waitForFunction(() => window.__mediaPeers.length > 1 && window.__mediaPeers.at(-1).connectionState === 'connected');
  await phone.getByText('大屏已定格原作业').waitFor();
  assert.equal(await phone.evaluate(() => window.__mediaPeers.at(-1).getSenders().some(s => s.track?.kind === 'video')), false);
  assert.equal(signalMessages.filter(m => m.type === 'auth_approve').length, 1);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), held);
  await phone.setViewportSize({ width: 740, height: 360 });
  assert.equal(await phone.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await phone.setViewportSize({ width: 390, height: 844 });
  await phone.locator('#phoneAudio').click();
  await page.waitForFunction(() => window.__messages.some(msg => msg.type === 'lesson_audio_pcm'));
  await phone.locator('#phoneAudio').click();
  await page.waitForFunction(() => window.__messages.findLast(m => m.type === 'lesson_audio_state')?.payload.source === 'paused');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), held);
  await phone.locator('#mobileReview').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'review_requested'));
  const request = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload);
  assert.equal(request.allowPhoneQuestion, true);
  const generation = request.generation;
  const frozen = await freeze(page, generation, true);
  assert.equal(frozen.processEpoch, freezeCmd.payload.workItemId);
  assert.equal(frozen.process, undefined);
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'awaiting_selection', reviewId: 'synthetic-review',
    preview: { width: 640, height: 480, dataUrl: document.querySelector('#frozenFrame').src } }), generation);
  await phone.locator('#selectQuestion').click();
  await phone.locator('#pictureDialog[open]').waitFor();
  await phone.waitForFunction(() => {
    const canvas = document.querySelector('#questionCanvas');
    return canvas === document.activeElement && canvas.width === 640 && canvas.height === 480;
  });
  await phone.locator('#questionCanvas').press('Shift+ArrowLeft');
  await phone.locator('#submitQuestion').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'remote_selection'));
  const choice = await page.evaluate(() => window.__messages.findLast(m => m.type === 'remote_selection').payload);
  assert.deepEqual(choice, { generation, reviewId: 'synthetic-review', x: 0, y: 0, width: 632, height: 480 });
  await page.evaluate(generation => window.booth.setReviewState({ generation, state: 'complete', verdict: 'correct',
    strength: '讲解清楚。', nextStep: '', knowledgePoints: ['等价变形', '移项', '合并同类项', '分配律'], hasTranscript: true }), generation);
  await phone.getByText('讲解清楚。').waitFor();
  const beforeFold = await page.evaluate(() => window.__messages.length);
  const topicsToggle = phone.locator('#mobileTopicsToggle');
  assert.equal(await phone.locator('#mobileTopics').textContent(), '含讲题 · 等价变形 · 移项 · 合并同类项');
  assert.equal(await topicsToggle.textContent(), '+1');
  await topicsToggle.press('Enter');
  assert.equal(await topicsToggle.getAttribute('aria-expanded'), 'true');
  assert.match(await phone.locator('#mobileTopics').textContent(), /合并同类项 · 分配律$/);
  await topicsToggle.press('Space');
  assert.equal(await topicsToggle.getAttribute('aria-expanded'), 'false');
  const toggle = phone.locator('#dismissReview');
  await toggle.press('Enter');
  await page.locator('#reviewDetails').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#reviewMessage').textContent(), '讲解清楚。');
  await phone.getByRole('button', { name: '展开点评' }).waitFor();
  assert.equal(await toggle.getAttribute('aria-expanded'), 'false');
  assert.equal(await phone.locator('#mobileText').isVisible(), false);
  assert.ok(!(await phone.locator('#mobileText').textContent()).includes('讲解清楚。'));
  assert.equal(await phone.locator('#mobileTopics').isVisible(), false);
  if (process.env.BOOTH_SCREENSHOTS === '1') await phone.screenshot({ path: path.join(shots, 'phone-review-folded.png') });
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), held);
  const folded = signalMessages.findLast(m => m.type === 'board_state').payload;
  assert.deepEqual(folded.review, { state: 'complete', collapsed: true });
  const again = { action: 'review_collapse', cmdId: 'repeat-fold', payload: { collapsed: true },
    baseStateVersion: folded.stateVersion, workItemId: frozen.processEpoch };
  sockets.get('viewer').send(JSON.stringify({ type: 'control_cmd', payload: again }));
  sockets.get('viewer').send(JSON.stringify({ type: 'control_cmd', payload: { ...again, cmdId: 'wrong-cancel', action: 'review_cancel' } }));
  await toggle.press('Space');
  await phone.getByText('讲解清楚。').waitFor(); await page.locator('#reviewDetails').waitFor();
  assert.equal(await toggle.getAttribute('aria-expanded'), 'true');
  assert.match(await phone.locator('#mobileTopics').textContent(), /含讲题.*等价变形/);
  if (process.env.BOOTH_SCREENSHOTS === '1') await phone.screenshot({ path: path.join(shots, 'phone-review-open.png') });
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), held);
  assert.equal(signalMessages.find(m => m.type === 'cmd_ack' && m.payload.cmdId === 'repeat-fold').payload.ok, true);
  assert.equal(signalMessages.find(m => m.type === 'cmd_ack' && m.payload.cmdId === 'wrong-cancel').payload.ok, false);
  await page.locator('#toggleReview').press('Enter'); await phone.getByRole('button', { name: '展开点评' }).waitFor();
  await page.locator('#toggleReview').press('Enter'); await phone.getByText('讲解清楚。').waitFor();
  assert.equal(await page.evaluate(index => window.__messages.slice(index).some(m => ['review_invalidated', 'review_requested'].includes(m.type)), beforeFold), false);
  // Drop one resume request at the media boundary; the board must not clear the last pupil's work.
  await phone.evaluate(() => {
    const send = WebSocket.prototype.send;
    WebSocket.prototype.send = function (value) {
      const packet = JSON.parse(value);
      if (packet.type === 'offer' && packet.payload.resumeId) { window.__lostOffer = value; return; }
      return send.call(this, value);
    };
    window.__restoreOffers = () => { WebSocket.prototype.send = send; };
  });
  await phone.locator('#displayAction').click();
  await phone.waitForFunction(() => !!window.__lostOffer);
  await page.getByText(/未收到新画面，已保留原作业/).waitFor({ timeout: 14000 });
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), held);
  assert.equal(await page.locator('#reviewMessage').textContent(), '讲解清楚。');
  assert.equal(signalMessages.findLast(m => m.type === 'board_state').payload.workItemId, frozen.processEpoch);
  await phone.evaluate(() => window.__restoreOffers());
  sockets.get('viewer').send(await phone.evaluate(() => window.__lostOffer));
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  assert.equal(await page.locator('#frozenFrame').isVisible(), false);
  assert.notEqual(signalMessages.findLast(m => m.type === 'board_state').payload.workItemId, frozen.processEpoch);
  assert.ok(!signalMessages.some(msg => JSON.stringify(msg).includes('data:image/')));
});

test('wide classroom review stage displays live writing status, process timeline dual views, unobstructed answer and Design D feedback', async t => {
  const { page } = await environment(t, { width: 1200, height: 700 });
  const showSheet = phase => page.evaluate(value => { window.__writingSheet = value; }, phase);
  await showSheet(10);
  await start(page);
  await page.waitForTimeout(2200);
  await showSheet(11);
  await page.waitForFunction(() => !document.getElementById('liveProcess').hidden &&
    /记录笔迹/.test(document.getElementById('liveProcessText').textContent), null, { timeout: 6000 });
  await page.waitForTimeout(3000);
  await showSheet(12);
  await page.waitForTimeout(5400);
  await showSheet(14);
  await page.waitForFunction(() => document.getElementById('liveProcess').dataset.ready === 'true' &&
    /过程已记录/.test(document.getElementById('liveProcessText').textContent), null, { timeout: 6000 });

  const generation = await request(page);
  assert.equal(await page.evaluate(() => window.__messages.findLast(
    m => m.type === 'window' && m.payload.action === 'review_stage')?.payload.open), true);
  const frame = await freeze(page, generation);
  assert.ok(frame.process?.frames?.length >= 2);
  assert.equal(await page.evaluate(() =>
    document.body.classList.contains('review-stage') &&
    document.body.classList.contains('review-stage-split') &&
    document.body.classList.contains('has-process-timeline')), true);
  assert.equal(await page.locator('#reviewProgress').isVisible(), true);
  assert.equal(await page.locator('#processTimeline').isVisible(), true);
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'line');
  assert.equal(await page.locator('#processFrames button').count(), frame.process.frames.length + 1);
  const mediaBox = await page.locator('#mediaFrame').boundingBox();
  const panelBox = await page.locator('#reviewPanel').boundingBox();
  const timelineBox = await page.locator('#processTimeline').boundingBox();
  const toolbarBox = await page.locator('#toolbar').boundingBox();
  const leftRatio = mediaBox.width / (mediaBox.width + panelBox.width);
  assert.ok(leftRatio >= 0.62 && leftRatio <= 0.66, `expected Design D ~62-66% left column, got ${(leftRatio * 100).toFixed(1)}%`);
  assert.ok(Math.abs(mediaBox.y - panelBox.y) <= 2 && Math.abs((mediaBox.y + mediaBox.height) - (panelBox.y + panelBox.height)) <= 2,
    'left answer frame and right review sheet align top and bottom');
  assert.ok(mediaBox.x + mediaBox.width <= panelBox.x + 1, 'review panel must not occlude student work');
  assert.ok(mediaBox.y + mediaBox.height <= timelineBox.y + 1, 'process timeline must sit below student work');
  assert.ok(panelBox.y + panelBox.height <= toolbarBox.y + 1, 'bottom action bar sits cleanly below review sheet');
  if (process.env.BOOTH_SCREENSHOTS === '1') {
    await page.screenshot({ path: path.join(shots, 'classroom-stage-analysing.png') });
  }

  const strength = '你已经正确移项并将常数项整理到不等式右侧。';
  const nextStep = '两边同除以 −2 时不等号要变向，结果应为 x < 3。';
  await page.evaluate(({ generation, durationMs, strength, nextStep }) => window.booth.setReviewState({
    generation, state: 'complete', verdict: 'incorrect', strength, nextStep,
    hasQuestion: true, knowledgePoints: ['不等式基本性质', '一元一次不等式'],
    processDurationMs: durationMs, hasTranscript: true
  }), { generation, durationMs: frame.process.durationMs, strength, nextStep });

  assert.equal(await page.locator('#reviewProgress').isVisible(), false);
  assert.equal(await page.locator('#reviewTitle').textContent(), '有需修正的地方');
  assert.equal(await page.locator('#reviewPhase').textContent(), '全程含讲题');
  assert.equal(await page.locator('#reviewMessage').textContent(), strength + nextStep);
  assert.equal(await page.locator('#reviewMessage .review-block[data-kind="strength"]').textContent(), strength);
  assert.equal(await page.locator('#reviewMessage .review-block[data-kind="next-step"][data-verdict="incorrect"]').textContent(), nextStep);
  assert.equal(await page.locator('#reviewMessage .review-block[data-kind="next-step"]').getAttribute('data-length'), 'short');
  assert.equal(await page.locator('#toggleReviewStage').getAttribute('aria-pressed'), 'true');
  assert.equal(await page.locator('#toggleReviewStage span').textContent(), '缩回浮窗');
  const typography = await page.evaluate(() => ({
    title: parseFloat(getComputedStyle(document.getElementById('reviewTitle')).fontSize),
    body: parseFloat(getComputedStyle(document.querySelector('#reviewMessage .review-block[data-kind="strength"]')).fontSize),
    hero: parseFloat(getComputedStyle(document.querySelector('#reviewMessage .review-block[data-kind="next-step"]')).fontSize),
    overflowX: document.documentElement.scrollWidth > innerWidth
  }));
  assert.ok(typography.title >= 19, `expected large verdict heading, got ${typography.title}`);
  assert.ok(typography.body >= 18, `expected back-row readable copy, got ${typography.body}`);
  assert.ok(typography.hero >= 28, `expected Design D hero nextStep >= 28px, got ${typography.hero}`);
  assert.equal(typography.overflowX, false);
  if (process.env.BOOTH_SCREENSHOTS === '1') {
    await page.screenshot({ path: path.join(shots, 'classroom-stage-review.png') });
  }

  // Click historical node -> verify preview tools inside timeline and accurate img alt
  assert.ok(await page.locator('#sampleSave').isEnabled());
  await page.locator('#processFrames button').first().click();
  assert.ok(await page.locator('#sampleSave').isDisabled(), 'cannot add a historical writing step to comparisons');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.process.frames[0].dataUrl);
  assert.match(await page.locator('#frozenFrame').getAttribute('alt'), /做题过程预览：节点 1/);
  assert.equal(await page.locator('#processPreviewTools').isVisible(), true);
  if (process.env.BOOTH_SCREENSHOTS === '1') {
    await page.screenshot({ path: path.join(shots, 'classroom-stage-step.png') });
  }

  // Toggle four-square grid via keyboard (Enter / Space) while previewing a node -> preserves focus & selected node
  const gridToggle = page.locator('#toggleTimelineGrid');
  await gridToggle.focus();
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'thumbs');
  assert.equal(await gridToggle.getAttribute('aria-expanded'), 'true');
  assert.equal(await gridToggle.getAttribute('aria-pressed'), 'true');
  assert.equal(await gridToggle.evaluate(el => el === document.activeElement), true, 'toggling to thumbs keeps focus on grid button');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.process.frames[0].dataUrl, 'toggling view preserves preview node');
  assert.equal(await page.locator('#processFrames .process-frame-thumb img').first().isVisible(), true);
  if (process.env.BOOTH_SCREENSHOTS === '1') {
    await page.screenshot({ path: path.join(shots, 'classroom-stage-thumbs.png') });
  }
  await page.keyboard.press('Space');
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'line');
  assert.equal(await gridToggle.getAttribute('aria-expanded'), 'false');
  assert.equal(await gridToggle.evaluate(el => el === document.activeElement), true);

  await page.locator('#processReturnFinal').click();
  assert.ok(await page.locator('#sampleSave').isEnabled(), 'can save the actual final work again');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
  assert.equal(await page.locator('#frozenFrame').getAttribute('alt'), '已固定的本次作答');
  assert.equal(await page.locator('#processPreviewTools').isVisible(), false);

  // Playback + mid-playback toggle to thumbs must not stop playback or lose progress
  await page.locator('#playProcess').click();
  assert.equal(await page.locator('#playProcess').getAttribute('aria-pressed'), 'true');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.process.frames[0].dataUrl);
  await gridToggle.click();
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'thumbs');
  assert.equal(await page.locator('#playProcess').getAttribute('aria-pressed'), 'true', 'switching to thumbs mid-playback keeps playback running');
  await page.waitForFunction(expected => document.getElementById('frozenFrame').getAttribute('src') === expected &&
    document.getElementById('playProcess').getAttribute('aria-pressed') === 'false', frame.dataUrl, { timeout: 8000 });
  await gridToggle.click();
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'line');

  await page.locator('#toggleReview').click();
  assert.equal(await page.locator('#reviewDetails').isVisible(), false);
  const expandedMedia = await page.locator('#mediaFrame').boundingBox();
  assert.ok(expandedMedia.width > mediaBox.width + 250, 'collapsing review widens the unobstructed answer canvas');
  assert.ok(expandedMedia.height >= mediaBox.height - 1, 'collapse cannot shrink a height-limited answer');
  assert.equal(await page.locator('#toggleReview:focus').count(), 1);
  if (process.env.BOOTH_SCREENSHOTS === '1') {
    await page.screenshot({ path: path.join(shots, 'classroom-stage-collapsed.png') });
  }
  await page.locator('#toggleReview').click();
  assert.equal(await page.locator('#reviewDetails').isVisible(), true);

  await page.locator('#toggleReviewStage').click();
  assert.equal(await page.evaluate(() => window.__messages.findLast(
    m => m.type === 'window' && m.payload.action === 'review_stage')?.payload.open), false);
  assert.equal(await page.evaluate(() => document.body.classList.contains('review-stage')), false);
  assert.equal(await page.locator('#processTimeline').isVisible(), false);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);

  await page.locator('#toggleReviewStage').click();
  assert.equal(await page.evaluate(() => window.__messages.findLast(
    m => m.type === 'window' && m.payload.action === 'review_stage')?.payload.open), true);
  assert.equal(await page.evaluate(() => document.body.classList.contains('review-stage-split')), true);

  // Switch to thumbs then start a new question -> new question must restore default line mode
  await gridToggle.click();
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'thumbs');
  await page.locator('#resumeReview').click();
  assert.equal(await page.locator('#reviewPanel').isVisible(), false);
  assert.equal(await page.locator('#processTimeline').isVisible(), false);
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'line');
  assert.equal(await page.evaluate(() => window.__messages.findLast(
    m => m.type === 'window' && m.payload.action === 'review_stage')?.payload.open), false);
});

test('P1-6: WritingTimeline status() and snapshot() share identical eligibility for short bursts followed by idle wait', async () => {
  const { WritingTimeline } = await import('../plugins/VideoBooth/Site/process-recorder.js');
  const makeSheet = strokes => {
    const data = new Uint8Array(160 * 90);
    data.fill(245);
    for (let s = 0; s < strokes; s++) {
      const y = 14 + s * 16;
      for (let x = 20; x < 90; x += 2) data[y * 160 + x] = 20;
    }
    return data;
  };
  let captures = 0;
  const encode = at => {
    captures++;
    return { dataUrl: `data:image/jpeg;base64,fake${captures}`, width: 640, height: 480, capturedAt: at };
  };
  const timeline = new WritingTimeline();
  const base = makeSheet(1);
  const stroke1 = makeSheet(2);
  const stroke2 = makeSheet(3);
  const stroke3 = makeSheet(4);

  // Settle initial base frame at t=0..1000, stroke1 at t=2000..3000, stroke2 at t=3500..4500, then idle to 12000
  timeline.sample(0, base, encode);
  timeline.sample(500, base, encode);
  timeline.sample(1000, base, encode);
  timeline.sample(1500, stroke1, encode);
  timeline.sample(2000, stroke1, encode);
  timeline.sample(2500, stroke1, encode);
  timeline.sample(3000, stroke2, encode);
  timeline.sample(3500, stroke2, encode);
  timeline.sample(4000, stroke2, encode);
  for (let at = 4500; at <= 12000; at += 500) timeline.sample(at, stroke2, encode);

  const capturesBeforeStatus = captures;
  const st12 = timeline.status(12000);
  assert.equal(captures, capturesBeforeStatus, 'status() must remain read-only and never encode frames');
  assert.equal(st12.ready, false, 'idle waiting cannot satisfy minimum writing span');
  assert.equal(timeline.snapshot(12000, stroke2), undefined, 'snapshot() matches status().ready === false');

  // Terminal-only new stroke at 14000 qualifies for snapshot while status() before sampling stays not ready
  assert.equal(timeline.status(14000).ready, false, 'before sampling stroke3, status still reports not ready');
  const snapTerminalOnly = timeline.snapshot(14000, stroke3);
  assert.ok(snapTerminalOnly && snapTerminalOnly.frames.length >= 2, 'terminal-only new stroke at 14s qualifies for snapshot');

  // After sampling stroke3 and letting it settle, both status() and snapshot() agree ready === true
  timeline.sample(13000, stroke3, encode);
  timeline.sample(13500, stroke3, encode);
  timeline.sample(14000, stroke3, encode);
  const st14 = timeline.status(14000);
  const snap14 = timeline.snapshot(14000, stroke3);
  assert.equal(st14.ready, true);
  assert.ok(snap14 && snap14.frames.length >= 2 && snap14.durationMs >= 8000);
  assert.equal(st14.nodes, snap14.frames.length + 1);

  // History older than 5-minute window expires cleanly
  assert.equal(timeline.status(14000 + 305000).ready, false);
  assert.equal(timeline.snapshot(14000 + 305000, stroke3), undefined);
});

test('P1-1: small-screen expanded review keeps shrink-to-float reachable and threshold resizes emit no review_stage loop', async t => {
  for (const [width, height] of [[771, 534], [863, 437]]) {
    const { page } = await environment(t, { width, height });
    await start(page);
    const generation = await request(page);
    await freeze(page, generation);
    await page.evaluate(g => window.booth.setReviewState({
      generation: g, state: 'complete', verdict: 'incorrect',
      strength: '已移项整理。', nextStep: '除以负数需变号。',
      knowledgePoints: ['不等式性质'], hasQuestion: true
    }), generation);

    assert.equal(await page.evaluate(() => document.body.classList.contains('review-stage')), false, `${width}x${height} uses compact layout`);
    const stageBtn = page.locator('#toggleReviewStage');
    assert.equal(await stageBtn.isVisible(), true);
    assert.equal(await stageBtn.getAttribute('aria-pressed'), 'true');
    assert.equal(await stageBtn.getAttribute('aria-label'), '缩回浮窗');
    assert.ok(await inFirstView(page, 'toggleReviewStage'), `${width}x${height} shrink button directly hittable`);

    const countBefore = await page.evaluate(() => window.__messages.filter(m => m.type === 'window' && m.payload.action === 'review_stage').length);
    await stageBtn.click();
    const afterShrink = await page.evaluate(() => window.__messages.filter(m => m.type === 'window' && m.payload.action === 'review_stage'));
    assert.equal(afterShrink.length, countBefore + 1);
    assert.equal(afterShrink.at(-1).payload.open, false, `${width}x${height} clicking shrink sends open: false`);
    assert.equal(await stageBtn.getAttribute('aria-pressed'), 'false');
    assert.equal(await stageBtn.getAttribute('aria-label'), '展开讲评视图');

    await stageBtn.click();
    const afterReopen = await page.evaluate(() => window.__messages.filter(m => m.type === 'window' && m.payload.action === 'review_stage'));
    assert.equal(afterReopen.length, countBefore + 2);
    assert.equal(afterReopen.at(-1).payload.open, true);

    // Resizing across 780x460 threshold changes layout ONLY and must never emit review_stage messages
    const beforeResize = afterReopen.length;
    for (const [rw, rh, expectStage] of [[779, 460, false], [780, 459, false], [780, 460, true], [779, 460, false]]) {
      await page.setViewportSize({ width: rw, height: rh });
      await page.waitForFunction(({ rw, rh, expectStage }) =>
        innerWidth === rw && innerHeight === rh && document.body.classList.contains('review-stage') === expectStage,
      { rw, rh, expectStage }, { timeout: 3000 });
    }
    const afterResize = await page.evaluate(() => window.__messages.filter(m => m.type === 'window' && m.payload.action === 'review_stage').length);
    assert.equal(afterResize, beforeResize, 'threshold resizes must not send review_stage');

    // Host sync must not echo back review_stage
    await page.evaluate(() => window.booth.setReviewStage(false));
    await page.evaluate(() => window.booth.setReviewStage(true));
    assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'window' && m.payload.action === 'review_stage').length), beforeResize);
  }
});

test('P1-3: collapsed review with recorded process keeps every control unobstructed and hittable', async t => {
  for (const [width, height] of [[1200, 700], [780, 460]]) {
    const { page } = await environment(t, { width, height });
    await page.evaluate(() => { window.__writingSheet = 10; });
    await start(page);
    await page.waitForTimeout(2000);
    await page.evaluate(() => { window.__writingSheet = 11; });
    await page.waitForTimeout(2600);
    await page.evaluate(() => { window.__writingSheet = 12; });
    await page.waitForTimeout(6000);
    await page.evaluate(() => { window.__writingSheet = 13; });
    await showTools(page);
    await page.waitForFunction(() => document.getElementById('liveProcess').dataset.ready === 'true', null, { timeout: 6000 });
    const g2 = await request(page);
    const f2 = await freeze(page, g2);
    await page.evaluate(({ g2, d }) => window.booth.setReviewState({
      generation: g2, state: 'complete', verdict: 'incorrect',
      strength: '步骤一正确移项。', nextStep: '注意不等式两边除以负数要改变不等号方向。',
      knowledgePoints: ['不等式性质', '符号法则'], processDurationMs: d, hasTranscript: false
    }), { g2, d: f2.process.durationMs });

    // Start playback, then collapse review -> must stop playback and return to final PNG
    await page.locator('#playProcess').click();
    assert.equal(await page.locator('#frozenFrame').getAttribute('src'), f2.process.frames[0].dataUrl);
    await page.locator('#toggleReview').click();
    assert.equal(await page.locator('#playProcess').getAttribute('aria-pressed'), 'false', 'collapse stops playback');
    assert.equal(await page.locator('#frozenFrame').getAttribute('src'), f2.dataUrl, 'collapse restores final PNG');
    assert.equal(await page.locator('#processPreviewTools').isVisible(), false);

    // Re-select a historical node while collapsed -> preview tools sit cleanly in timeline, zero overlap anywhere
    await page.locator('#processFrames button').first().click();
    assert.equal(await page.locator('#frozenFrame').getAttribute('src'), f2.process.frames[0].dataUrl);
    assert.equal(await page.locator('#processPreviewTools').isVisible(), true);
    for (const id of ['toggleReview', 'playProcess', 'processReturnFinal', 'toggleTimelineGrid', 'resumeReview', 'stopVideo', 'toggleReviewStage', 'minimizeWindow', 'closeWindow', 'resizeGrip']) {
      assert.ok(await inFirstView(page, id, id === 'resizeGrip' ? 48 : 44), `${width}x${height} collapsed preview: ${id} unobstructed`);
    }
    const lastNodeOk = await page.locator('#processFrames button').last().evaluate(node => {
      const r = node.getBoundingClientRect();
      const hit = document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2);
      return r.width >= 44 && r.height >= 44 && node.contains(hit);
    });
    assert.equal(lastNodeOk, true, `${width}x${height} last timeline node directly hittable`);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);

    // Keyboard navigation across timeline nodes does not zoom/pan stage
    await page.locator('#processFrames button').first().focus();
    await page.keyboard.press('ArrowRight');
    assert.equal(await page.locator('#processFrames button').nth(1).evaluate(el => el === document.activeElement), true);
  }
});

test('P1-4: minimum live heights 360x200 and 360x203 keep 44px controls and 48px grip unobstructed', async t => {
  for (const [width, height] of [[360, 200], [360, 203], [360, 280], [580, 440]]) {
    const { page } = await environment(t, { width, height });
    await start(page);
    await page.locator('#pauseVideo').click();
    const generation = await request(page);
    await freeze(page, generation, true);
    // Test complete with question, complete without question (对照 PPT), error (重试), and zoomed badge
    for (const payload of [
      { state: 'complete', verdict: 'incorrect', strength: '列式正确。', nextStep: '除以负数需变号。', knowledgePoints: ['一元一次不等式'], hasQuestion: true },
      { state: 'complete', verdict: 'uncertain', strength: '', nextStep: '请补充原题。', knowledgePoints: [], hasQuestion: false },
      { state: 'awaiting_selection' },
      { state: 'error', message: '网络暂时不可用，请重试。' }
    ]) {
      await page.evaluate(({ generation, payload }) => window.booth.setReviewState({ generation, ...payload }), { generation, payload });
      const required = ['toggleReview', 'toggleReviewStage', 'minimizeWindow', 'closeWindow', 'resumeReview', 'stopVideo', 'resizeGrip'];
      if (payload.state === 'complete' && payload.hasQuestion) required.push('reviewQuestion');
      if (payload.state === 'complete' && !payload.hasQuestion) required.push('reviewCompare');
      if (payload.state === 'error') {
        required.push('reviewRetry');
        assert.equal(await page.getByRole('button', { name: '重试', exact: true }).isVisible(), true);
      }
      assert.equal(await page.locator('#pauseVideo').isVisible(), false);
      required.push('moreButton');
      for (const id of required) {
        assert.ok(await inFirstView(page, id, id === 'resizeGrip' ? 48 : 44), `${width}x${height} ${payload.state}: ${id} >= 44px & unobstructed`);
      }
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, `${width}x${height} no horizontal scroll`);
      const layout = await page.evaluate(() => {
        const top = document.querySelector('.topbar').getBoundingClientRect();
        const panel = document.getElementById('reviewPanel').getBoundingClientRect();
        const bar = document.getElementById('toolbar').getBoundingClientRect();
        return { aboveBar: panel.bottom <= bar.top + 1, belowTop: panel.top >= top.bottom - 1 };
      });
      assert.equal(layout.aboveBar, true, `${width}x${height} reviewPanel stays above toolbar`);
      assert.equal(layout.belowTop, true, `${width}x${height} reviewPanel stays below topbar`);
      if (process.env.BOOTH_SCREENSHOTS === '1' && payload.state === 'complete' && payload.hasQuestion &&
          ((width === 360 && height === 200) || (width === 580 && height === 440))) {
        await page.screenshot({ path: path.join(shots, `classroom-review-${width}x${height}.png`) });
      }
    }
    // Collapse review -> wheel zoom on canvas -> expand review -> zoomed topbar still fits without collision
    await page.locator('#toggleReview').click();
    await page.mouse.move(width / 2, height / 2);
    await page.mouse.wheel(0, -180);
    await page.locator('#zoomBadge').waitFor();
    await page.locator('#toggleReview').click();
    for (const id of ['zoomBadge', 'toggleReviewStage', 'minimizeWindow', 'closeWindow', 'reviewRetry', 'resumeReview', 'moreButton']) {
      assert.ok(await inFirstView(page, id), `${width}x${height} zoomed topbar: ${id}`);
    }
  }
});

test('P1-5: interrupting playback/preview via retry, compare, shrink, phone collapse, and delayed resume never leaves stale JPEG', async t => {
  const { page, phone, signalMessages } = await approvedPhone(t);
  await page.setViewportSize({ width: 1200, height: 700 });
  await phone.evaluate(() => { window.__writingSheet = 0; });
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await page.waitForTimeout(1800);
  await phone.evaluate(() => { window.__writingSheet = 1; });
  await page.waitForTimeout(8200);
  await phone.evaluate(() => { window.__writingSheet = 2; });
  await showTools(page);
  await page.waitForFunction(() => document.getElementById('liveProcess').dataset.ready === 'true', null, { timeout: 6000 });

  await phone.locator('#displayAction').click();
  await phone.getByText('大屏已定格原作业').waitFor();
  await phone.locator('#mobileReview').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'review_requested'));
  let generation = signalMessages.findLast(m => m.type === 'board_state').payload.generation;
  const frozen = await freeze(page, generation, true);
  assert.ok(frozen.process?.frames?.length >= 2);
  const origPng = frozen.dataUrl;
  const origCapturedAt = frozen.capturedAt;

  // 1) Error state -> preview historical node -> retry -> immediately restores final PNG & preserves capturedAt
  await page.evaluate(g => window.booth.setReviewState({ generation: g, state: 'error', message: '点评超时，请重试。' }), generation);
  await page.locator('#processFrames button').first().click();
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frozen.process.frames[0].dataUrl);
  await page.locator('#reviewRetry').click();
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), origPng, 'retry immediately returns to final PNG');
  assert.equal(await page.locator('#processPreviewTools').isVisible(), false);
  const retryReq = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload);
  assert.equal(retryReq.heldAnswer.capturedAt, origCapturedAt, 'retry preserves original capturedAt');
  generation = retryReq.generation;
  await freeze(page, generation, true);

  // 2) Complete single-image -> start playback -> compare PPT -> immediately stops playback & restores PNG
  await page.evaluate(({ g, d }) => window.booth.setReviewState({
    generation: g, state: 'complete', verdict: 'incorrect',
    strength: '列式清晰。', nextStep: '注意符号变化。', knowledgePoints: ['不等式'],
    hasQuestion: false, processDurationMs: d, hasTranscript: false
  }), { g: generation, d: frozen.process.durationMs });
  await page.locator('#playProcess').click();
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frozen.process.frames[0].dataUrl);
  assert.equal(await page.locator('#reviewCompare').isVisible(), false, 'an already justified result needs no inline PPT action');
  await moreAction(page, 'pptReview');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), origPng, 'compare PPT immediately restores final PNG');
  assert.equal(await page.locator('#playProcess').getAttribute('aria-pressed'), 'false');
  await page.waitForTimeout(1500);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), origPng, 'stale playback timer cannot flip back to JPEG after compare');

  // 3) Start playback -> phone collapses review -> desktop stops playback & restores final PNG
  await page.locator('#playProcess').click();
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frozen.process.frames[0].dataUrl);
  await phone.locator('#dismissReview').click();
  await page.locator('#reviewDetails').waitFor({ state: 'hidden' });
  assert.equal(await page.locator('#playProcess').getAttribute('aria-pressed'), 'false');
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), origPng, 'phone collapse restores final PNG');
  await phone.locator('#dismissReview').click();
  await page.locator('#reviewDetails').waitFor();

  // 4) Start playback -> click Continue while phone offer is dropped -> immediately exits playback, disables timeline during wait, timeout preserves work
  await phone.evaluate(() => {
    const send = WebSocket.prototype.send;
    window.__dropOffer = true;
    WebSocket.prototype.send = function (value) {
      const packet = JSON.parse(value);
      if (window.__dropOffer && packet.type === 'offer' && packet.payload.resumeId) return;
      return send.call(this, value);
    };
  });
  await page.locator('#playProcess').click();
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frozen.process.frames[0].dataUrl);
  await page.locator('#resumeReview').click();
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), origPng, 'resume click exits playback immediately');
  assert.equal(await page.locator('#playProcess').isDisabled(), true, 'playback disabled while waiting for new frame');
  assert.equal(await page.locator('#reviewCompare').isDisabled(), true);
  const compareCount = () => page.evaluate(() => window.__messages.filter(m => m.type === 'compare_review_requested').length);
  const sent = await compareCount();
  await page.locator('#reviewCompare').dispatchEvent('click');
  assert.equal(await compareCount(), sent, 'a queued comparison cannot submit the previous work');
  await page.waitForTimeout(1500);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), origPng, 'old timer cannot re-enter playback while waiting');
  await page.getByText(/未收到新画面，已保留原作业/).waitFor({ timeout: 13000 });
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), origPng, 'timeout preserves original PNG');
  assert.equal(await page.locator('#reviewMessage').textContent(), '列式清晰。注意符号变化。');
  assert.equal(await page.locator('#playProcess').isDisabled(), false, 'timeline re-enabled after timeout');
  assert.equal(await page.locator('#reviewCompare').isDisabled(), false);

  // 5) Restore offer -> complete next-question swap -> timeline cleared and default line view restored
  await phone.evaluate(() => { window.__dropOffer = false; });
  await page.locator('#toggleTimelineGrid').click();
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'thumbs');
  await page.locator('#resumeReview').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  assert.equal(await page.locator('#frozenFrame').isVisible(), false);
  assert.equal(await page.locator('#processTimeline').isVisible(), false);
  assert.equal(await page.locator('#processFrames button').count(), 0);
  assert.equal(await page.locator('#processTimeline').getAttribute('data-view'), 'line');
});

test('switching work rejects local and phone retry until the new frame or disconnect', async t => {
  const { page, phone, signalMessages, sockets } = await approvedPhone(t);
  await phone.locator('#displayAction').click();
  await phone.getByRole('button', { name: '定格', exact: true }).waitFor();
  await phone.locator('#displayAction').click();
  await phone.getByText('大屏已定格原作业').waitFor();
  await phone.locator('#mobileReview').click();
  await page.waitForFunction(() => window.__messages.some(m => m.type === 'review_requested'));
  const generation = await page.evaluate(() => window.__messages.findLast(m => m.type === 'review_requested').payload.generation);
  const frame = await freeze(page, generation, true);
  await page.evaluate(g => window.booth.setReviewState({ generation: g, state: 'error', message: '上次点评失败' }), generation);
  await phone.evaluate(() => {
    const send = WebSocket.prototype.send;
    WebSocket.prototype.send = function (value) {
      const packet = JSON.parse(value);
      if (packet.type === 'offer' && packet.payload.resumeId) { window.__lostOffer = true; return; }
      return send.call(this, value);
    };
  });
  await page.locator('#resumeReview').click();
  await phone.waitForFunction(() => window.__lostOffer);
  assert.equal(await page.locator('#reviewRetry').isDisabled(), true);
  await page.locator('#reviewRetry').dispatchEvent('click');
  const board = signalMessages.findLast(m => m.type === 'board_state').payload;
  assert.equal(board.phase, 'resuming');
  const cmdId = 'retry-pending';
  sockets.get('viewer').send(JSON.stringify({ type: 'control_cmd', payload: { action: 'review_retry',
    cmdId, baseStateVersion: board.stateVersion, workItemId: board.workItemId } }));
  const ack = () => signalMessages.find(m => m.type === 'cmd_ack' && m.payload.cmdId === cmdId);
  const deadline = Date.now() + 2500;
  while (!ack() && Date.now() < deadline) await page.waitForTimeout(20);
  assert.equal(ack()?.payload.ok, false);
  assert.equal(await page.evaluate(() => window.__messages.filter(m => m.type === 'review_requested').length), 1);
  sockets.get('viewer').send(JSON.stringify({ type: 'peer', present: false }));
  await page.locator('#status.error').waitFor();
  assert.equal(await page.locator('#reviewRetry').isDisabled(), false);
  assert.equal(await page.locator('#frozenFrame').getAttribute('src'), frame.dataUrl);
});

test('Design D 1920x1080, all 4 verdicts, max 160-char scroll, no-process reclaim, truthful audio status, forced-colors', async t => {
  const { page } = await environment(t, { width: 1920, height: 1080 });
  await page.evaluate(() => { window.__writingSheet = 15; });
  await start(page);

  // P2-4: Truthful audio status — clicking listenLesson without host confirmation must NOT show 听讲题中
  await page.locator('#listenLesson').click();
  assert.equal(await page.locator('#liveProcess').isVisible(), false, 'intent alone must not display 听讲题中');
  const audioReq = await page.evaluate(() => window.__messages.findLast(m => m.type === 'lesson_audio_state').payload);
  await page.evaluate(epoch => window.booth.audioStatus({ epoch, state: 'waiting', message: '等待手机声音' }), audioReq.epoch);
  assert.equal(await page.locator('#liveProcess').isVisible(), false, 'waiting state must not display 听讲题中');
  await page.evaluate(epoch => window.booth.audioStatus({ epoch: epoch - 1, state: 'recording' }), audioReq.epoch);
  assert.equal(await page.locator('#liveProcess').isVisible(), false, 'stale epoch must not display 听讲题中');
  await page.evaluate(epoch => window.booth.audioStatus({ epoch, state: 'recording' }), audioReq.epoch);
  assert.equal(await page.locator('#status').textContent(), '正在展示');
  assert.equal(await page.locator('#liveProcess').isVisible(), true);
  assert.match(await page.locator('#liveProcessText').textContent(), /听讲题中/);
  await page.evaluate(epoch => window.booth.audioStatus({ epoch, state: 'unavailable', message: '未检测到麦克风' }), audioReq.epoch);
  assert.equal(await page.locator('#liveProcess').isVisible(), false, 'unavailable state hides 听讲题中');

  // No-process review: timeline hidden, mediaFrame reclaims full left column height
  const generation = await request(page);
  const frame = await freeze(page, generation);
  assert.equal(frame.process, undefined);
  assert.equal(await page.locator('#processTimeline').isVisible(), false);
  const noProcMedia = await page.locator('#mediaFrame').boundingBox();
  const noProcBar = await page.locator('#toolbar').boundingBox();
  assert.ok(noProcMedia.y + noProcMedia.height >= noProcBar.y + noProcBar.height - 4,
    'without process timeline, mediaFrame reclaims bottom-left space down to toolbar bottom');

  // All 4 verdicts & empty-slot collapse + 160-char max copy + 2x24-char knowledge points
  const maxStrength = '你已经把原不等式正确化简为一次不等式并清楚写出了移项和合并同类项的每一步，字迹工整、思路连贯、条理清楚，前半段代数变形完全准确，值得保持。';
  const maxNext = '最后一步两边同时除以负数系数负二时，不等号方向没有同步翻转，请改为小于号并重新写出最终解集，再代回原式检验端点与区间内特值。';
  const longNext = maxNext + '还可以把各项运算逐行对齐，方便同学们核对每一步的符号变化。';
  assert.equal([...(maxStrength + longNext)].length, 160);
  const kp1 = '一元一次不等式两边同乘除负数的变号规律与应用总结';
  const kp2 = '不等式解集的区间表示与代入特值检验结果的正确方法';
  assert.deepEqual([[...kp1].length, [...kp2].length], [24, 24]);

  const cases = [
    { verdict: 'correct', strength: '推导完整准确。', nextStep: '', knowledgePoints: ['等价变形'], title: '作答正确' },
    { verdict: 'incomplete', strength: '', nextStep: '请补充最终解集的集合或区间写法。', knowledgePoints: ['解集表达'], title: '还差一步' },
    { verdict: 'uncertain', strength: '', nextStep: '题目条件未拍全，请调整镜头露出题干。', knowledgePoints: [], title: '暂无法判断' },
    { verdict: 'incorrect', strength: maxStrength, nextStep: longNext, knowledgePoints: [kp1, kp2], hasTranscript: true, title: '有需修正的地方' }
  ];
  for (const c of cases) {
    await page.evaluate(({ generation, c }) => window.booth.setReviewState({
      generation, state: 'complete', verdict: c.verdict, strength: c.strength, nextStep: c.nextStep,
      knowledgePoints: c.knowledgePoints, hasQuestion: true,
      hasTranscript: c.hasTranscript
    }), { generation, c });
    assert.equal(await page.locator('#reviewTitle').textContent(), c.title);
    assert.equal(await page.locator('#reviewMessage').textContent(), (c.strength || '') + (c.nextStep || ''));
    assert.equal(await page.locator('#reviewMessage .review-block[data-kind="strength"]').count(), c.strength ? 1 : 0);
    assert.equal(await page.locator('#reviewMessage .review-block[data-kind="next-step"]').count(), c.nextStep ? 1 : 0);
    assert.equal(await page.locator('#reviewKnowledge li').count(), c.knowledgePoints.length);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  }
  if (process.env.BOOTH_SCREENSHOTS === '1') {
    await page.screenshot({ path: path.join(shots, 'classroom-stage-1920x1080.png') });
  }

  // Zoom clips only inside #mediaFrame and does not overlap right review panel
  await page.mouse.move(noProcMedia.x + noProcMedia.width / 2, noProcMedia.y + noProcMedia.height / 2);
  await page.mouse.wheel(0, -240);
  await page.locator('#zoomBadge').waitFor();
  assert.ok(await inFirstView(page, 'resumeReview'), 'zoomed canvas never blocks bottom actions');
  assert.ok(await inFirstView(page, 'toggleReview'), 'zoomed canvas never blocks right review panel');
  await page.locator('#zoomBadge').click();
  assert.equal(await page.locator('#zoomBadge').isVisible(), false);

  // Forced-colors wide stage check
  const hc = await environment(t, { width: 1200, height: 700, forcedColors: 'active' });
  await start(hc.page);
  const hg = await request(hc.page);
  await freeze(hc.page, hg);
  await hc.page.evaluate(g => window.booth.setReviewState({
    generation: g, state: 'complete', verdict: 'incorrect',
    strength: '移项正确。', nextStep: '除以负数需变号。', knowledgePoints: ['不等式性质'], hasQuestion: true
  }), hg);
  assert.equal(await hc.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  assert.notEqual(await hc.page.locator('#reviewPanel').evaluate(el => getComputedStyle(el).borderTopWidth), '0px');
  for (const id of ['toggleReview', 'toggleReviewStage', 'resumeReview', 'stopVideo']) {
    assert.ok(await inFirstView(hc.page, id), `forced-colors 1200x700: ${id}`);
  }
});

test('5 historical frames + final + 5 pauses, portrait aspect, awaiting_selection and dense-pause accessibility', async t => {
  const { page } = await environment(t, { width: 1200, height: 700 });
  await page.addInitScript(() => {
    const realNow = Date.now.bind(Date);
    window.__shiftMs = 0;
    Date.now = () => realNow() + window.__shiftMs;
  });
  await page.reload();
  await page.waitForFunction(() => window.booth?.ready);
  // Start the synthetic camera directly in portrait (480x640) so portrait 100% framing & 5-step recording are clean
  await page.evaluate(() => { window.__cameraSize = [480, 640]; window.__writingSheet = 10; });
  await start(page);
  await page.waitForTimeout(2000);
  for (let step = 11; step <= 15; step++) {
    const expectedNodes = step - 9;
    await page.evaluate(s => { window.__shiftMs += 9000; window.__writingSheet = s; }, step);
    await showTools(page);
    await page.waitForFunction(n => {
      const text = document.getElementById('liveProcessText').textContent || '';
      const match = text.match(/(\d+)\s*节点/);
      return match && Number(match[1]) >= n;
    }, expectedNodes, { timeout: 6000 });
  }
  await showTools(page);
  await page.waitForFunction(() => document.getElementById('liveProcess').dataset.ready === 'true', null, { timeout: 6000 });

  await page.locator('#pauseVideo').click();
  const generation = await request(page);
  const frame = await freeze(page, generation, true);
  assert.equal(frame.width < frame.height, true, 'portrait frame captured intact');
  assert.equal(frame.process.frames.length, 5, 'capped at 5 historical JPEG frames');
  assert.equal(frame.process.pauses.length, 5, '5 real pauses preserved');

  // Verify awaiting_selection state cleanly before completion
  await page.evaluate(g => window.booth.setReviewState({ generation: g, state: 'awaiting_selection' }), generation);
  assert.equal(await page.locator('#reviewPhase').textContent(), '待框选');
  assert.equal(await page.locator('#reviewMessage').textContent(), '请框选本次题目');

  await page.evaluate(({ g, d }) => window.booth.setReviewState({
    generation: g, state: 'complete', verdict: 'incorrect',
    strength: '已正确写出移项后的不等式。', nextStep: '两边同除以 −2 时不等号要变向，结果应为 x < 3。',
    knowledgePoints: ['不等式性质', '符号法则'], hasQuestion: true, processDurationMs: d, hasTranscript: false
  }), { g: generation, d: frame.process.durationMs });

  assert.equal(await page.locator('#processFrames button').count(), 6, '5 historical + 1 final node');
  assert.equal(await page.locator('#processPauses li').count(), 5, '5 pause chips rendered');
  assert.equal(await page.locator('#processTimelineMeta').isVisible(), true, 'dense pauses expose readable summary row');
  const firstLabel = await page.locator('#processFrames button').nth(1).getAttribute('aria-label');
  assert.match(firstLabel, /停顿/, 'focusable node carries full pause detail in accessible name');

  // Verify portrait image is fully contained inside #mediaFrame at 100% without cropping
  const portraitCheck = await page.evaluate(() => {
    const frameRect = document.getElementById('mediaFrame').getBoundingClientRect();
    const img = document.getElementById('frozenFrame');
    const imgRect = img.getBoundingClientRect();
    return {
      fit: getComputedStyle(img).objectFit,
      inside: imgRect.left >= frameRect.left - 1 && imgRect.right <= frameRect.right + 1 &&
        imgRect.top >= frameRect.top - 1 && imgRect.bottom <= frameRect.bottom + 1,
      overflowX: document.documentElement.scrollWidth > innerWidth
    };
  });
  assert.equal(portraitCheck.fit, 'contain');
  assert.equal(portraitCheck.inside, true);
  assert.equal(portraitCheck.overflowX, false);

  // Previewing a historical node must NOT emit a new picture_aspect message
  const aspectsBefore = await page.evaluate(() => window.__messages.filter(m => m.type === 'window' && m.payload.action === 'picture_aspect').length);
  await page.locator('#processFrames button').first().click();
  await page.locator('#toggleTimelineGrid').click();
  const aspectsAfter = await page.evaluate(() => window.__messages.filter(m => m.type === 'window' && m.payload.action === 'picture_aspect').length);
  assert.equal(aspectsAfter, aspectsBefore, 'previewing process nodes never alters native picture_aspect');
  if (process.env.BOOTH_SCREENSHOTS === '1') {
    await page.screenshot({ path: path.join(shots, 'classroom-portrait-5pauses-thumbs.png') });
  }
  const duration = await page.locator('#processTimelineDuration').textContent();
  assert.equal(await page.locator('#reviewPhase').textContent(), duration.replace('总用时 ', '全程 · '));
  const assertTargets = async () => {
    const nodes = await page.locator('#processFrames button').evaluateAll(buttons => buttons.map(node => {
      const r = node.getBoundingClientRect();
      const x = r.x + r.width / 2, y = r.y + r.height / 2;
      return r.width >= 44 && r.height >= 44 && [x, r.left + 1, r.right - 1].every(px => node.contains(document.elementFromPoint(px, y)));
    }));
    assert.deepEqual(nodes, Array(6).fill(true), JSON.stringify(page.viewportSize()));
    for (const id of ['toggleReview', 'toggleTimelineGrid', 'moreButton', 'stopVideo', 'resumeReview', 'playProcess', 'resizeGrip']) {
      assert.ok(await inFirstView(page, id, id === 'resizeGrip' ? 48 : 44), id);
    }
    assert.ok((await page.locator('#mediaFrame').boundingBox()).height >= 200);
  };
  for (const [width, height] of [[780, 460], [960, 540], [1060, 600], [1200, 700], [1920, 1080]]) {
    await page.setViewportSize({ width, height });
    await page.locator('#processFrames button').first().click();
    await assertTargets();
    assert.ok(await inFirstView(page, 'processReturnFinal'));
    await page.locator('#toggleReview').click();
    await assertTargets();
    await page.locator('#processFrames button').first().click();
    await page.locator('#processReturnFinal').click();
    assert.equal(await page.locator('#processFrames button[data-final="true"]:focus').count(), 1);
    await page.locator('#toggleReview').click();
    await page.locator('#toggleTimelineGrid').click();
    await assertTargets();
    await page.locator('#toggleTimelineGrid').click();
  }
  await page.locator('#processFrames button').first().focus();
  await page.setViewportSize({ width: 779, height: 460 });
  await page.locator('#toggleReviewStage:focus').waitFor();
  await page.setViewportSize({ width: 1200, height: 700 });
  await page.locator('#processFrames button').first().focus();
  await page.evaluate(() => window.booth.setReviewStage(false));
  assert.equal(await page.locator('#toggleReviewStage:focus').count(), 1);
});
